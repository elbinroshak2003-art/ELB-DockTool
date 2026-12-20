using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ELB_DockTool;

public sealed partial class MainForm
{
    CancellationTokenSource? validationRunCts;
    Task? activeValidationTask;
    DockingValidationProgressForm? activeValidationProgress;
    const double ValidationGridSizeAngstrom = 25.0;

    async Task RunDockingValidationAsync(
        string inputPath,
        NumericUpDown exhaustiveness,
        NumericUpDown numModes,
        NumericUpDown energyRange,
        NumericUpDown cpu,
        NumericUpDown seed,
        Button? triggerButton = null)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            MessageBox.Show(this, "Load a PDB structure in Receptor Preparation before starting redocking validation.",
                "Redocking Validation", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string ext = Path.GetExtension(inputPath);
        if (!ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".ent", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "Redocking validation requires a PDB or ENT structure containing the native HETATM ligand.",
                "Redocking Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        List<ReceptorHetGroup> nativeGroups;
        try
        {
            var firstModelLines = GetFirstModelLineIndexes(inputPath);
            nativeGroups = ReceptorStructureInspector.ReadPdb(inputPath)
                .Where(a => a.IsHetAtom && !a.IsWater && (firstModelLines == null || firstModelLines.Contains(a.LineIndex)))
                .GroupBy(a => a.ResidueKey, StringComparer.OrdinalIgnoreCase)
                .SelectMany(g =>
                {
                    var altLocs = g.Select(a => a.AltLoc).Where(a => !string.IsNullOrWhiteSpace(a))
                        .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();
                    if (altLocs.Count == 0)
                        return Enumerable.Repeat(new ReceptorHetGroup(g.Key, g.ToList()), 1);

                    // PDB alternate conformations must be validated one at a time.
                    // Blank-altLoc atoms are shared by every conformer.
                    return altLocs.Select(alt => new ReceptorHetGroup(
                        g.Key + "|ALTLOC=" + alt,
                        g.Where(a => string.IsNullOrWhiteSpace(a.AltLoc) || a.AltLoc.Equals(alt, StringComparison.OrdinalIgnoreCase)).ToList(),
                        alt));
                })
                .Where(g => g.Atoms.Count > 0)
                .OrderBy(g => g.Atoms[0].ResidueName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Atoms[0].Chain, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Atoms[0].ResidueNumber, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.AlternateLocation, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "The loaded PDB could not be read.\n\n" + ex.Message,
                "Redocking Validation", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        if (nativeGroups.Count == 0)
        {
            MessageBox.Show(this, "No non-water HETATM groups were found in the loaded PDB. Redocking validation needs the co-crystallized native ligand.",
                "Redocking Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        List<ValidationChainOption> proteinChains;
        try
        {
            proteinChains = ReadAvailableProteinChains(inputPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "The protein chains could not be read from the loaded PDB.\n\n" + ex.Message,
                "Redocking Validation", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        if (proteinChains.Count == 0)
        {
            MessageBox.Show(this, "No protein ATOM chains were found in the first PDB model. Redocking validation needs at least one protein chain.",
                "Redocking Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using (var picker = new NativeLigandSelectionForm(nativeGroups, proteinChains))
        {
            if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedGroup == null)
                return;

            await RunSelectedNativeLigandValidationAsync(
                inputPath, picker.SelectedGroup, picker.SelectedProteinChains, exhaustiveness, numModes, energyRange, cpu, seed, triggerButton);
        }
    }

    async Task RunSelectedNativeLigandValidationAsync(
        string inputPath,
        ReceptorHetGroup nativeGroup,
        IReadOnlyList<string> selectedProteinChains,
        NumericUpDown exhaustiveness,
        NumericUpDown numModes,
        NumericUpDown energyRange,
        NumericUpDown cpu,
        NumericUpDown seed,
        Button? triggerButton)
    {
        if (validationRunCts != null)
        {
            MessageBox.Show(this, "A redocking validation is already running.", "Redocking Validation",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string pdbBase = Path.GetFileNameWithoutExtension(inputPath);
        string pdbId = Regex.IsMatch(pdbBase, "^[A-Za-z0-9]{4}$")
            ? pdbBase.ToUpperInvariant()
            : SafeName(pdbBase);
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        string validationRoot;
        string[] stepFolders =
        {
            "00_input", "01_native_ligand", "02_protein_prep", "03_ligand_prep",
            "04_grid", "05_docking", "06_poses_pdb", "07_canonical", "08_rmsd", "09_pose_overlays"
        };
        try
        {
            validationRoot = Path.Combine(ProjectFolder("validation"), $"{pdbId}_validation_{timestamp}");
            foreach (string folder in stepFolders)
                Directory.CreateDirectory(Path.Combine(validationRoot, folder));
        }
        catch (Exception ex)
        {
            if (triggerButton != null && !triggerButton.IsDisposed) triggerButton.Enabled = true;
            MessageBox.Show(this, "The validation output folder could not be created.\n\n" + ex.Message,
                "Redocking Validation", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        string inputFolder = Path.Combine(validationRoot, "00_input");
        string nativeFolder = Path.Combine(validationRoot, "01_native_ligand");
        string proteinFolder = Path.Combine(validationRoot, "02_protein_prep");
        string ligandFolder = Path.Combine(validationRoot, "03_ligand_prep");
        string gridFolder = Path.Combine(validationRoot, "04_grid");
        string dockingFolder = Path.Combine(validationRoot, "05_docking");
        string posesFolder = Path.Combine(validationRoot, "06_poses_pdb");
        string canonicalFolder = Path.Combine(validationRoot, "07_canonical");
        string rmsdFolder = Path.Combine(validationRoot, "08_rmsd");
        string overlayFolder = Path.Combine(validationRoot, "09_pose_overlays");
        string validationLog = Path.Combine(validationRoot, "validation_log.txt");
        // One progress row per user-visible substage. Multiple rows can point to
        // the same folder because PDBFixer and Meeko logs live together in 02_protein_prep.
        string[] validationStepOutputFolders =
        {
            inputFolder, nativeFolder, proteinFolder, proteinFolder, proteinFolder,
            ligandFolder, gridFolder, dockingFolder, posesFolder, canonicalFolder, overlayFolder, rmsdFolder
        };

        string nativeFileName = $"{pdbId}_native_lig_original.pdb";
        string nativeOriginal = Path.Combine(nativeFolder, nativeFileName);
        string nativeCanonicalPdb = Path.Combine(nativeFolder, "native_ligand_canonical.pdb");
        string nativeCanonicalSdf = Path.Combine(nativeFolder, "native_ligand_canonical.sdf"); // heavy-atom-only graph/order master
        string nativeReferencePH74Sdf = Path.Combine(nativeFolder, "native_ligand_reference_pH7.4.sdf"); // added H; heavy XYZ unchanged
        string nativeReferencePH74Pdb = Path.Combine(nativeFolder, "native_ligand_reference_pH7.4.pdb");
        string nativeAtomMapCsv = Path.Combine(nativeFolder, "native_original_to_canonical_atom_map.csv");
        string ligandPreparedRawSdf = Path.Combine(ligandFolder, "ligand_prepared_raw_openbabel.sdf");
        string ligandPreparedSdf = Path.Combine(ligandFolder, "ligand_prepared_for_docking.sdf");
        string ligandPreparedPdb = Path.Combine(ligandFolder, "ligand_prepared_for_docking.pdb");
        string ligandPrepScript = Path.Combine(ligandFolder, "prepare_ligand_meeko.py");
        string ligandPdbqt = Path.Combine(ligandFolder, "ligand.pdbqt");
        string proteinClean = Path.Combine(proteinFolder, "protein_clean.pdb");
        string receptorPdbqt = Path.Combine(proteinFolder, "receptor.pdbqt");
        string proteinPreparedPdb = Path.Combine(proteinFolder, "receptor.pdb");
        string gridConfig = Path.Combine(gridFolder, "grid_config.txt");
        string posesPdbqt = Path.Combine(dockingFolder, "poses.pdbqt");
        string dockLog = Path.Combine(dockingFolder, "dock_log.txt");
        string nativeCanonPdb = Path.Combine(canonicalFolder, "native_canon_pH7.4.pdb"); // all-atom display/reference copy
        string nativeCanonSdf = Path.Combine(canonicalFolder, "native_canon_pH7.4.sdf"); // pH 7.4; RMSD script strips H
        string nativeCanonHeavyPdb = Path.Combine(canonicalFolder, "native_canon_heavy.pdb");
        string nativeCanonHeavySdf = Path.Combine(canonicalFolder, "native_canon_heavy.sdf");
        string rmsdJson = Path.Combine(rmsdFolder, "rmsd_results_python.json");
        string rmsdCsv = Path.Combine(rmsdFolder, "rmsd_results.csv");
        string rmsdReport = Path.Combine(rmsdFolder, "rmsd_report.txt");

        var cts = new CancellationTokenSource();
        validationRunCts = cts;
        if (triggerButton != null) triggerButton.Enabled = false;

        var progress = new DockingValidationProgressForm(() =>
        {
            try { cts.Cancel(); } catch { }
        });
        activeValidationProgress = progress;
        progress.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(activeValidationProgress, progress)) activeValidationProgress = null;
        };
        progress.SetOutputFolder(validationRoot);
        string obabel = ResolveOpenBabelExecutable();
        var poseOverlayFiles = new Dictionary<int, string>();
        progress.SetPoseOverlayAction(poseNo =>
        {
            if (!poseOverlayFiles.TryGetValue(poseNo, out string? overlayPath) || !File.Exists(overlayPath))
            {
                MessageBox.Show(progress, $"The native-versus-pose overlay for Pose {poseNo} is not available.",
                    "Pose Overlay", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var overlayViewer = new LigandPoseOverlayForm(overlayPath, poseNo);
            overlayViewer.Show(this);
            overlayViewer.BringToFront();
        });
        progress.SetAtomMappingAction(poseNo =>
        {
            string mappingPath = Path.Combine(rmsdFolder, "atom_mappings", $"pose_{poseNo}_atom_mapping.csv");
            if (File.Exists(mappingPath)) OpenValidationArtifact(mappingPath);
            else MessageBox.Show(progress, $"The heavy-atom mapping file for Pose {poseNo} has not been created.",
                "Atom Mapping", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
        progress.Show(this);

        int activeStep = 0;
        void Log(string message)
        {
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
            try { File.AppendAllText(validationLog, entry, new UTF8Encoding(false)); } catch { }
            progress.SetCurrent(message);
            // Match the green running-state treatment used by the existing
            // receptor-preparation / Vina monitor while the pipeline is active.
            SetVinaMonitor("● REDOCKING VALIDATION RUNNING", Green,
                message + Environment.NewLine + $"Output: {validationRoot}", "Validation workflow");
        }

        void StartStep(int index, string message)
        {
            activeStep = index;
            progress.SetStepRunning(index, message);
            Log($"STEP {index:00} STARTED — {message}");
        }

        void CompleteStep(int index, string message, Action? openAction)
        {
            progress.SetStepComplete(index, message, openAction);
            Log($"STEP {index:00} COMPLETED — {message}");
        }

        try
        {
            Log("REDOCKING VALIDATION STARTED");
            Log($"Input PDB: {inputPath}");
            Log($"Selected native ligand: {nativeGroup.DisplayName}; residue key={nativeGroup.ResidueKey}; atom records={nativeGroup.Atoms.Count}");
            string selectedChainText = string.Join(", ", selectedProteinChains.Select(FormatChainId));
            Log("Protein chains included in receptor: " + selectedChainText);
            Log("Coordinate model: first MODEL block when the input PDB contains an NMR / multi-model ensemble; selected alternate-location conformer only.");
            Log("Protein preparation order: selected-chain cleanup -> PDBFixer missing-atom repair + hydrogens at pH 7.4 -> Meeko standard input; if needed retry from the same heavy atoms without explicit H/D atoms, then use the bad-residue option supported by the installed Meeko version.");
            Log("Ligand workflow: preserve the untouched crystal ligand PDB; create one canonical heavy-atom graph/order master; create a separate native pH 7.4 hydrogenated reference copy without minimizing its heavy-atom coordinates; prepare the docking copy from the same canonical master using pH 7.4 hydrogens and MMFF94 minimization; Meeko assigns Gasteiger charges and embeds SMILES/index-map metadata in ligand.pdbqt. PDB is used for inspection; SDF is retained for chemistry and atom identity.");
            Log("Docked-pose workflow: split Vina poses; reconstruct molecular chemistry/explicit hydrogens from Meeko SMILES/index-map metadata; graph-map each pose's heavy atoms to the single native canonical heavy-atom order; export an all-atom pH 7.4 PDB inspection copy. Hydrogens are excluded from atom-count matching, atom labeling and RMSD.");
            Log("RMSD definition: heavy atoms only after explicit hydrogen removal from both native pH 7.4 reference and docked pose; element/connectivity graph mapping plus symmetry-aware atom mapping; standard sqrt(sum squared pair distances / Nheavy) formula; no centering, rotation, translation or coordinate re-alignment; top-ranked pose threshold <= 2.0 Å.");
            Log($"Grid definition: native-ligand centroid; box dimensions {ValidationGridSizeAngstrom:0.0} x {ValidationGridSizeAngstrom:0.0} x {ValidationGridSizeAngstrom:0.0} Å.");

            cts.Token.ThrowIfCancellationRequested();
            StartStep(0, "Copying the original input PDB into the validation folder");
            string inputCopy = Path.Combine(inputFolder, Path.GetFileName(inputPath));
            File.Copy(inputPath, inputCopy, true);
            await File.WriteAllTextAsync(Path.Combine(inputFolder, "input_info.txt"),
                $"Original source: {inputPath}{Environment.NewLine}PDB ID / structure label: {pdbId}{Environment.NewLine}Run timestamp: {timestamp}{Environment.NewLine}Selected native group: {nativeGroup.DisplayName}{Environment.NewLine}Residue key: {nativeGroup.ResidueKey}{Environment.NewLine}Protein chains included: {selectedChainText}{Environment.NewLine}",
                cts.Token);
            CompleteStep(0, "Original PDB and input metadata saved", () => OpenValidationArtifact(inputFolder));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(1, "Extracting the native ligand, preserving its crystal coordinates, and creating a canonical atom-order reference");
            ExtractNativeHetGroup(inputPath, nativeGroup, nativeOriginal);
            if (string.IsNullOrWhiteSpace(obabel) || !File.Exists(obabel))
                throw new FileNotFoundException("Open Babel (obabel.exe) was not found. Configure its path in Settings before running ligand canonicalization.");
            var obabelVersion = await RunProcess(obabel, "-V", AppServices.BaseDir, cts.Token);
            await File.WriteAllTextAsync(Path.Combine(nativeFolder, "openbabel_version.txt"),
                (obabelVersion.Stdout + Environment.NewLine + obabelVersion.Stderr).Trim() + Environment.NewLine,
                new UTF8Encoding(false), cts.Token);
            await RunOpenBabelStageAsync(obabel, Q(nativeOriginal) + " -O " + Q(nativeCanonicalSdf) + " -d --canonical",
                nativeFolder, "01_native_canonicalize_SDF.log", cts.Token);
            EnsureNonEmptyFile(nativeCanonicalSdf, "Open Babel did not create the canonical native-ligand chemistry template.");
            await RunOpenBabelStageAsync(obabel, Q(nativeCanonicalSdf) + " -O " + Q(nativeCanonicalPdb),
                nativeFolder, "02_native_canonical_SDF_to_PDB.log", cts.Token);
            EnsureNonEmptyFile(nativeCanonicalPdb, "Open Babel did not create the canonical native-ligand PDB.");
            StampCanonicalPdbAtomNames(nativeCanonicalPdb, nativeCanonicalSdf);
            ValidateCoordinateSetPreserved(nativeOriginal, nativeCanonicalSdf, 0.03);
            WriteNativeAtomMapCsv(nativeOriginal, nativeCanonicalSdf, nativeAtomMapCsv, 0.03);

            // Make a separate all-atom reference copy at pH 7.4 for visualization and
            // like-for-like chemistry inspection. Do NOT minimize it: the native
            // crystallographic heavy-atom XYZ coordinates must remain unchanged.
            await RunOpenBabelStageAsync(obabel,
                Q(nativeCanonicalSdf) + " -O " + Q(nativeReferencePH74Sdf) + " -h -p 7.4",
                nativeFolder, "03_native_reference_add_H_pH7.4.log", cts.Token);
            EnsureNonEmptyFile(nativeReferencePH74Sdf, "Open Babel did not create the hydrogenated native reference at pH 7.4.");
            ValidateCoordinateSetPreserved(nativeOriginal, nativeReferencePH74Sdf, 0.03);
            await RunOpenBabelStageAsync(obabel, Q(nativeReferencePH74Sdf) + " -O " + Q(nativeReferencePH74Pdb),
                nativeFolder, "04_native_reference_pH7.4_SDF_to_PDB.log", cts.Token);
            EnsureNonEmptyFile(nativeReferencePH74Pdb, "Open Babel did not create the all-atom pH 7.4 native reference PDB.");
            StampCanonicalPdbAtomNames(nativeReferencePH74Pdb, nativeReferencePH74Sdf);

            await File.WriteAllTextAsync(Path.Combine(nativeFolder, "native_ligand_reference_readme.txt"),
                "native_lig_original.pdb is the untouched crystallographic reference and is never modified.\r\n" +
                "native_ligand_canonical.pdb and native_ligand_canonical.sdf are the canonical heavy-atom master. They preserve native heavy-atom XYZ coordinates and define the single atom order used for every pose.\r\n" +
                "native_ligand_reference_pH7.4.sdf/.pdb are separate hydrogenated copies for like-for-like visualization/chemistry inspection. Hydrogens are added at pH 7.4 without energy minimization; heavy-atom coordinates are checked against the crystal reference.\r\n" +
                "The RMSD calculation strips hydrogen/deuterium atoms from BOTH the pH 7.4 native reference and every docked pose, then calculates heavy-atom RMSD only.\r\n" +
                "native_original_to_canonical_atom_map.csv maps original PDB serial/name records to the canonical heavy-atom index/label.\r\n",
                new UTF8Encoding(false), cts.Token);
            CompleteStep(1, "Untouched native reference, canonical heavy-atom master, pH 7.4 hydrogenated native copy and atom map saved; heavy-atom XYZ verified",
                () => OpenValidationArtifact(nativeFolder));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(2, "Filtering the receptor to the selected chains; removing HETATM, waters and duplicate alternate conformers");
            WriteProteinOnlyPdb(inputPath, proteinClean, selectedProteinChains);
            if (!File.Exists(proteinClean) || new FileInfo(proteinClean).Length == 0)
                throw new InvalidDataException("Protein cleanup did not produce protein_clean.pdb.");
            await File.WriteAllTextAsync(Path.Combine(proteinFolder, "selected_chains.txt"),
                "Protein chains included in the redocking receptor:" + Environment.NewLine +
                string.Join(Environment.NewLine, selectedProteinChains.Select(FormatChainId)) + Environment.NewLine +
                "All other protein chains were excluded. HETATM records and water were removed. For alternate locations, blank records and the preferred A conformer (or the first available conformer) were retained." + Environment.NewLine,
                cts.Token);
            CompleteStep(2, $"Protein-only PDB created for {selectedProteinChains.Count} selected chain(s)", () => OpenValidationArtifact(proteinClean));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(3, "PDBFixer: adding missing heavy atoms and hydrogens using pH 7.4");
            await RefreshPdbFixerStatusAsync();
            if (!pdbFixerStatus.IsUsable || string.IsNullOrWhiteSpace(pdbFixerStatus.Python))
                throw new InvalidOperationException("PDBFixer/OpenMM is required before Meeko receptor preparation, but it is not available. Open Settings, install/test PDBFixer, and run validation again.\n\n" + pdbFixerStatus.Detail);

            string pdbfixerPrepared = Path.Combine(proteinFolder, "protein_pdbfixer_pH7.4.pdb");
            string pdbfixerScript = Path.Combine(proteinFolder, "run_pdbfixer_prepare.py");
            string pdbfixerLog = Path.Combine(proteinFolder, "pdbfixer_prepare.log");
            string pdbfixerScriptText = @"import sys, traceback
from pdbfixer import PDBFixer
from openmm.app import PDBFile
source, target = sys.argv[1], sys.argv[2]
try:
    fixer = PDBFixer(filename=source)
    fixer.findMissingResidues()
    # Do not invent unresolved loop segments during a docking validation.
    fixer.missingResidues = {}
    fixer.findNonstandardResidues()
    nonstandard = list(fixer.nonstandardResidues)
    fixer.findMissingAtoms()
    missing_atoms = dict(fixer.missingAtoms)
    missing_terminals = dict(fixer.missingTerminals)
    fixer.addMissingAtoms()
    fixer.addMissingHydrogens(7.4)
    with open(target, 'w') as output:
        PDBFile.writeFile(fixer.topology, fixer.positions, output, keepIds=True)
    print('PDBFIXER_OK')
    print('Hydrogen addition pH: 7.4')
    print('Missing-atom residue groups before repair: ' + str(len(missing_atoms)))
    print('Missing terminal-atom residue groups before repair: ' + str(len(missing_terminals)))
    print('Nonstandard residues left unchanged: ' + str(len(nonstandard)))
    for residue, replacement in nonstandard:
        print('NONSTANDARD|%s|%s' % (residue, replacement))
except Exception:
    traceback.print_exc()
    raise
";
            await File.WriteAllTextAsync(pdbfixerScript, pdbfixerScriptText, new UTF8Encoding(false), cts.Token);
            string pdbfixerArgs = Q(pdbfixerScript) + " " + Q(proteinClean) + " " + Q(pdbfixerPrepared);
            await File.WriteAllTextAsync(Path.Combine(proteinFolder, "pdbfixer_command.txt"),
                Q(pdbFixerStatus.Python) + " " + pdbfixerArgs + Environment.NewLine, cts.Token);
            var pdbfixerResult = await RunProcess(pdbFixerStatus.Python, pdbfixerArgs, AppServices.BaseDir, cts.Token);
            string pdbfixerText = "Python: " + pdbFixerStatus.Python + Environment.NewLine +
                "Input: " + proteinClean + Environment.NewLine + "Output: " + pdbfixerPrepared + Environment.NewLine +
                "Operation: add missing heavy atoms + add missing hydrogens at pH 7.4; do not reconstruct missing residue loops; do not replace nonstandard residues." + Environment.NewLine +
                $"Exit code: {pdbfixerResult.ExitCode}{Environment.NewLine}{Environment.NewLine}" +
                "----- STDOUT -----" + Environment.NewLine + pdbfixerResult.Stdout + Environment.NewLine +
                "----- STDERR -----" + Environment.NewLine + pdbfixerResult.Stderr;
            await File.WriteAllTextAsync(pdbfixerLog, pdbfixerText, new UTF8Encoding(false), cts.Token);
            if (pdbfixerResult.ExitCode != 0 || !File.Exists(pdbfixerPrepared) || new FileInfo(pdbfixerPrepared).Length == 0 ||
                !pdbfixerResult.Stdout.Contains("PDBFIXER_OK", StringComparison.Ordinal))
            {
                string details = (pdbfixerResult.Stderr + Environment.NewLine + pdbfixerResult.Stdout).Trim();
                if (details.Length > 6000) details = details[^6000..];
                throw new InvalidOperationException("PDBFixer could not prepare the selected protein chains. Its log and input PDB have been retained.\n\n" + details);
            }
            CompleteStep(3, "PDBFixer completed; missing atoms repaired and hydrogens added at pH 7.4", () => OpenValidationArtifact(pdbfixerPrepared));

            // Keep the full PDBFixer pH 7.4 structure as the primary Meeko input and
            // audit/inspection output. Also create a heavy-atom-only diagnostic retry.
            // Meeko documents receptor hydrogens as optional and adds template-based
            // hydrogens itself. If its parser rejects or mis-associates PDBFixer's H
            // atoms (the repeated LYS HZ1/HZ2 warnings shown by the user), retry from
            // identical heavy-atom coordinates without explicit H/D records. The
            // original PDBFixer pH 7.4 file is never overwritten.
            string meekoHeavyOnlyPdb = Path.Combine(proteinFolder, "protein_meeko_heavy_atoms_only.pdb");
            var meekoInputStats = WriteHeavyAtomOnlyPdb(pdbfixerPrepared, meekoHeavyOnlyPdb);
            await File.WriteAllTextAsync(
                Path.Combine(proteinFolder, "meeko_input_sanitization.txt"),
                "Meeko receptor input sanitization" + Environment.NewLine +
                "Source retained unchanged: " + pdbfixerPrepared + Environment.NewLine +
                "Fallback Meeko input: " + meekoHeavyOnlyPdb + Environment.NewLine +
                "Protein heavy-atom records retained: " + meekoInputStats.HeavyAtoms + Environment.NewLine +
                "Hydrogen/deuterium atom records removed from fallback copy: " + meekoInputStats.HydrogensRemoved + Environment.NewLine +
                "Heavy-atom XYZ coordinates and residue/chain identifiers were copied verbatim." + Environment.NewLine +
                "Use only if the primary PDBFixer pH 7.4 input fails; Meeko will add template hydrogens to this fallback copy. The full PDBFixer file remains unchanged.",
                new UTF8Encoding(false), cts.Token);
            Log($"Created Meeko heavy-atom-only input: retained {meekoInputStats.HeavyAtoms} heavy atoms; omitted {meekoInputStats.HydrogensRemoved} PDBFixer H/D atoms from the Meeko copy. The full PDBFixer pH 7.4 file is unchanged.");

            cts.Token.ThrowIfCancellationRequested();
            StartStep(4, "Meeko: primary preparation from PDBFixer pH 7.4 output; heavy-atom-only retry and version-aware bad-residue fallback enabled");
            var meeko = await ResolveMeekoPythonAsync();
            if (string.IsNullOrWhiteSpace(meeko.Python) || !meeko.HasMeeko)
                throw new InvalidOperationException("Meeko was not detected in the configured Python environment. Configure Meeko in Settings and verify the Python/Meeko setup before running validation.");

            string meekoBase = Path.Combine(proteinFolder, "receptor_meeko");
            string receptorJson = Path.Combine(proteinFolder, "receptor.json");
            string BuildMeekoCommonArgs(string receptorInputPdb) =>
                "-m meeko.cli.mk_prepare_receptor --read_pdb " + Q(receptorInputPdb) +
                " --output_basename " + Q(meekoBase) +
                " --write_pdbqt " + Q(receptorPdbqt) +
                " --write_json " + Q(receptorJson) +
                " --write_pdb " + Q(proteinPreparedPdb) +
                " --compute_charges --charge_model gasteiger";

            void DeletePartialMeekoOutputs()
            {
                foreach (string partial in new[] { receptorPdbqt, receptorJson, proteinPreparedPdb })
                {
                    try { if (File.Exists(partial)) File.Delete(partial); } catch { }
                }
            }
            async Task<(int ExitCode, string Stdout, string Stderr)> RunMeekoAttemptAsync(string modeName, string receptorInputPdb, string extraArgs)
            {
                DeletePartialMeekoOutputs();
                string args = BuildMeekoCommonArgs(receptorInputPdb) + (string.IsNullOrWhiteSpace(extraArgs) ? "" : " " + extraArgs);
                await File.WriteAllTextAsync(Path.Combine(proteinFolder, "meeko_" + modeName + "_command.txt"),
                    Q(meeko.Python) + " " + args + Environment.NewLine, new UTF8Encoding(false), cts.Token);
                var result = await RunProcess(meeko.Python, args, AppServices.BaseDir, cts.Token);
                await File.WriteAllTextAsync(Path.Combine(proteinFolder, "meeko_" + modeName + "_stdout.txt"), result.Stdout, new UTF8Encoding(false), cts.Token);
                await File.WriteAllTextAsync(Path.Combine(proteinFolder, "meeko_" + modeName + "_stderr.txt"), result.Stderr, new UTF8Encoding(false), cts.Token);
                return result;
            }
            bool MeekoOutputExists() => File.Exists(receptorPdbqt) && new FileInfo(receptorPdbqt).Length > 0;

            // First keep and use the complete PDBFixer pH 7.4 structure. This preserves
            // protonation information where Meeko can associate the explicit hydrogens.
            var meekoResult = await RunMeekoAttemptAsync("primary_pdbfixer_ph74", pdbfixerPrepared, "");
            string meekoMode = "standard receptor preparation from PDBFixer pH 7.4 structure";
            bool meekoOk = meekoResult.ExitCode == 0 && MeekoOutputExists();
            string firstMeekoError = (meekoResult.Stderr + Environment.NewLine + meekoResult.Stdout).Trim();
            string heavyOnlyRetryError = "";
            var fallbackAttemptSummaries = new List<string>();

            // The screenshot shows repeated LYS HZ1/HZ2 "Lone hydrogen is ignored"
            // warnings. They are parser warnings, not necessarily the final exception.
            // If the full PDBFixer-H input fails, retry with identical heavy-atom
            // coordinates and no explicit H/D records. Meeko documents hydrogens as
            // optional and adds template-consistent hydrogens itself in this mode.
            if (!meekoOk)
            {
                progress.SetStepRunning(4, "PDBFixer-H input failed; retrying Meeko with the same heavy atoms and no explicit H/D atoms");
                Log("Retrying Meeko from protein_meeko_heavy_atoms_only.pdb. The full PDBFixer pH 7.4 structure is retained unchanged for audit; Meeko adds template hydrogens to this retry input.");
                var retryHeavy = await RunMeekoAttemptAsync("heavy_atom_only_retry", meekoHeavyOnlyPdb, "");
                heavyOnlyRetryError = (retryHeavy.Stderr + Environment.NewLine + retryHeavy.Stdout).Trim();
                meekoResult = retryHeavy;
                meekoMode = "heavy-atom-only retry (Meeko template hydrogens; PDBFixer pH 7.4 file retained separately)";
                meekoOk = retryHeavy.ExitCode == 0 && MeekoOutputExists();
            }

            if (!meekoOk)
            {
                // Current Meeko documents -x/--delete_bad_res. Older builds may use
                // -a/--allow_bad_res. Probe this exact installation; don't guess flags.
                progress.SetStepRunning(4, "Both standard inputs failed; detecting the installed Meeko bad-residue option");
                var helpResult = await RunProcess(meeko.Python, "-m meeko.cli.mk_prepare_receptor --help", AppServices.BaseDir, cts.Token);
                string helpText = helpResult.Stdout + Environment.NewLine + helpResult.Stderr;
                await File.WriteAllTextAsync(Path.Combine(proteinFolder, "meeko_receptor_cli_help.txt"), helpText, new UTF8Encoding(false), cts.Token);
                var supportedFallbacks = new List<(string Name, string Flag, string Args)>();
                if (helpText.Contains("--delete_bad_res_from_box_radius", StringComparison.OrdinalIgnoreCase))
                {
                    // Prefer the pocket-protecting option: Meeko may omit unmatched
                    // residues only when they are outside the 25 Å docking box. Any
                    // unmatched residue inside/near the binding-site box still causes
                    // a hard failure instead of silently deleting a pocket residue.
                    double boxCx = nativeGroup.Atoms.Average(a => a.X);
                    double boxCy = nativeGroup.Atoms.Average(a => a.Y);
                    double boxCz = nativeGroup.Atoms.Average(a => a.Z);
                    string radiusArgs = "--delete_bad_res_from_box_radius 0" +
                        " --box_center " + boxCx.ToString("0.000", CultureInfo.InvariantCulture) +
                        " " + boxCy.ToString("0.000", CultureInfo.InvariantCulture) +
                        " " + boxCz.ToString("0.000", CultureInfo.InvariantCulture) +
                        " --box_size " + ValidationGridSizeAngstrom.ToString("0.0", CultureInfo.InvariantCulture) +
                        " " + ValidationGridSizeAngstrom.ToString("0.0", CultureInfo.InvariantCulture) +
                        " " + ValidationGridSizeAngstrom.ToString("0.0", CultureInfo.InvariantCulture);
                    supportedFallbacks.Add(("delete_bad_res_outside_validation_box", "--delete_bad_res_from_box_radius 0", radiusArgs));
                }
                else if (helpText.Contains("--delete_bad_res", StringComparison.OrdinalIgnoreCase))
                {
                    supportedFallbacks.Add(("delete_bad_res", "--delete_bad_res", "--delete_bad_res"));
                }
                else if (helpText.Contains("--allow_bad_res", StringComparison.OrdinalIgnoreCase))
                {
                    supportedFallbacks.Add(("allow_bad_res", "--allow_bad_res", "--allow_bad_res"));
                }
                else if (Regex.IsMatch(helpText, @"(?m)(^|\s)-a([,\s]|$)"))
                {
                    supportedFallbacks.Add(("allow_bad_res_short", "-a", "-a"));
                }

                foreach (var fallback in supportedFallbacks)
                {
                    if (meekoOk) break;
                    progress.SetStepRunning(4, "Retrying heavy-atom receptor with supported Meeko option " + fallback.Flag);
                    Log("Meeko retry: " + fallback.Args + " (confirmed by the installed Meeko --help output).");
                    var retry = await RunMeekoAttemptAsync(fallback.Name, meekoHeavyOnlyPdb, fallback.Args);
                    string retryText = (retry.Stderr + Environment.NewLine + retry.Stdout).Trim();
                    fallbackAttemptSummaries.Add(fallback.Args + ": exit=" + retry.ExitCode + "; receptor output=" + MeekoOutputExists() + Environment.NewLine + SummarizeMeekoFailure(retryText));
                    meekoResult = retry;
                    meekoMode = "automatic fallback " + fallback.Flag + " on heavy-atom-only input";
                    meekoOk = retry.ExitCode == 0 && MeekoOutputExists();
                }

                string fallbackReport =
                    "Primary attempt from PDBFixer pH 7.4 structure:" + Environment.NewLine + SummarizeMeekoFailure(firstMeekoError) + Environment.NewLine + Environment.NewLine +
                    "Heavy-atom-only retry:" + Environment.NewLine + SummarizeMeekoFailure(heavyOnlyRetryError) + Environment.NewLine + Environment.NewLine +
                    "Fallback options advertised by this Meeko installation: " + (supportedFallbacks.Count == 0 ? "none" : string.Join(", ", supportedFallbacks.Select(x => x.Flag))) + Environment.NewLine +
                    "Bad-residue fallback attempts:" + Environment.NewLine + (fallbackAttemptSummaries.Count == 0 ? "No supported bad-residue option was detected." : string.Join(Environment.NewLine + Environment.NewLine, fallbackAttemptSummaries)) + Environment.NewLine + Environment.NewLine +
                    "Preferred current-Meeko fallback deletes unmatched residues only outside the 25 Å validation box; unmatched residues in/near the box remain a hard error. Older Meeko versions may require a global bad-residue option, which can remove pocket residues. Inspect the final receptor and meeko_removed_residues.csv before interpreting docking results." + Environment.NewLine;
                await File.WriteAllTextAsync(Path.Combine(proteinFolder, "meeko_fallback_report.txt"), fallbackReport, new UTF8Encoding(false), cts.Token);
            }
            else
            {
                string priorFailureSummary = meekoMode.StartsWith("standard receptor preparation from PDBFixer", StringComparison.Ordinal)
                    ? "No retry was required; the full PDBFixer pH 7.4 input succeeded."
                    : "The primary attempt did not complete. Primary diagnostics after filtering repeated lone-hydrogen warnings:" + Environment.NewLine + SummarizeMeekoFailure(firstMeekoError);
                await File.WriteAllTextAsync(Path.Combine(proteinFolder, "meeko_fallback_report.txt"),
                    "Meeko receptor preparation succeeded using: " + meekoMode + Environment.NewLine +
                    "Both the full PDBFixer pH 7.4 structure and the heavy-atom-only diagnostic copy were retained. See meeko_selected_mode.txt for the exact input used." + Environment.NewLine + Environment.NewLine +
                    priorFailureSummary + Environment.NewLine,
                    new UTF8Encoding(false), cts.Token);
            }

            if (!meekoOk)
            {
                string rawDetails = (meekoResult.Stderr + Environment.NewLine + meekoResult.Stdout).Trim();
                string details = SummarizeMeekoFailure(rawDetails);
                await File.WriteAllTextAsync(Path.Combine(proteinFolder, "meeko_failure_summary.txt"),
                    "Meeko receptor preparation failed." + Environment.NewLine +
                    "Full stdout/stderr are preserved in meeko_*_stdout.txt and meeko_*_stderr.txt." + Environment.NewLine + Environment.NewLine + details,
                    new UTF8Encoding(false), cts.Token);
                throw new InvalidOperationException(
                    "Meeko receptor preparation failed after the PDBFixer-H attempt, the heavy-atom-only retry and the pocket-protecting Meeko fallback supported by the installed version. " +
                    "PDBFixer's full pH 7.4 structure, the Meeko heavy-atom-only input, CLI help and complete attempt logs were retained. " +
                    "Open 02_protein_prep/meeko_failure_summary.txt for the actual exception; repeated lone-hydrogen warnings have been filtered from this summary.\n\n" + details);
            }
            string actualMeekoInput = meekoMode.StartsWith("standard receptor preparation from PDBFixer", StringComparison.Ordinal)
                ? pdbfixerPrepared : meekoHeavyOnlyPdb;
            if (!File.Exists(proteinPreparedPdb) || new FileInfo(proteinPreparedPdb).Length == 0)
                throw new InvalidDataException("Meeko created receptor.pdbqt but did not write the requested prepared receptor PDB. The receptor-preparation output is incomplete; inspect the Meeko logs.");
            var inputResidues = ReadPdbResidueKeys(actualMeekoInput);
            var preparedResidues = ReadPdbResidueKeys(proteinPreparedPdb);
            var removedResidues = inputResidues.Except(preparedResidues, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var residueDiff = new StringBuilder();
            residueDiff.AppendLine("Residues present in Meeko input but absent from the Meeko-prepared PDB.");
            residueDiff.AppendLine("Input: " + actualMeekoInput);
            residueDiff.AppendLine("Prepared: " + proteinPreparedPdb);
            residueDiff.AppendLine("Removed residue count: " + removedResidues.Count);
            residueDiff.AppendLine("ResidueKey");
            foreach (string residue in removedResidues) residueDiff.AppendLine(CsvEscape(residue));
            if (removedResidues.Count == 0) residueDiff.AppendLine("None");
            await File.WriteAllTextAsync(Path.Combine(proteinFolder, "meeko_removed_residues.csv"), residueDiff.ToString(), new UTF8Encoding(false), cts.Token);

            await File.WriteAllTextAsync(Path.Combine(proteinFolder, "meeko_selected_mode.txt"),
                "Successful receptor preparation mode: " + meekoMode + Environment.NewLine +
                "Full PDBFixer audit/inspection source: " + pdbfixerPrepared + Environment.NewLine +
                "Meeko heavy-atom-only diagnostic/retry input: " + meekoHeavyOnlyPdb + Environment.NewLine +
                "Actual input used: " + actualMeekoInput + Environment.NewLine +
                "Residues absent after Meeko preparation: " + removedResidues.Count + " (see meeko_removed_residues.csv)." + Environment.NewLine +
                "When the heavy-atom-only retry is used, Meeko adds template-consistent hydrogens; heavy-atom coordinates remain unchanged." + Environment.NewLine +
                "Receptor output: " + receptorPdbqt + Environment.NewLine,
                new UTF8Encoding(false), cts.Token);
            var receptorCheck = ValidateMoleculeFile(receptorPdbqt, "receptor");
            if (!receptorCheck.Ok)
                throw new InvalidDataException("Meeko produced receptor.pdbqt, but ELB validation rejected it: " + receptorCheck.Message + "\n\nSee the Meeko and PDBFixer logs in 02_protein_prep.");
            CompleteStep(4, "Meeko receptor PDBQT prepared and validated; mode: " + meekoMode,
                () => OpenValidationArtifact(File.Exists(proteinPreparedPdb) ? proteinPreparedPdb : proteinFolder));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(5, "Preparing from the one canonical native ligand template: pH 7.4 hydrogens + MMFF94, then Meeko Gasteiger PDBQT");
            if (string.IsNullOrWhiteSpace(obabel) || !File.Exists(obabel))
                throw new FileNotFoundException("Open Babel (obabel.exe) was not found. Set its path in Settings before running ligand preparation.");

            // One chemistry-preserving SDF is used internally. PDB is retained as the
            // human-inspection format, but repeated PDB<->SDF round-trips are avoided
            // because PDB does not encode bond orders as robustly as SDF.
            await RunOpenBabelStageAsync(obabel,
                Q(nativeCanonicalSdf) + " -O " + Q(ligandPreparedRawSdf) + " -h -p 7.4 --minimize --ff MMFF94 --steps 1000",
                ligandFolder, "01_openbabel_H_pH7.4_MMFF94_minimization.log", cts.Token);
            EnsureNonEmptyFile(ligandPreparedRawSdf, "Open Babel did not produce the pH 7.4/MMFF94 prepared ligand chemistry file.");

            // RDKit maps the processed heavy-atom graph back to the canonical native
            // graph and reorders the prepared molecule so its heavy atoms follow the
            // exact native canonical index order. Meeko then writes that index map to
            // PDBQT for lossless Vina pose reconstruction.
            await File.WriteAllTextAsync(ligandPrepScript, BuildMeekoLigandPrepareScript(), new UTF8Encoding(false), cts.Token);
            string ligandPrepArgs = Q(ligandPrepScript) + " " + Q(nativeCanonicalSdf) + " " + Q(ligandPreparedRawSdf) + " " + Q(ligandPreparedSdf) + " " + Q(ligandPdbqt);
            await File.WriteAllTextAsync(Path.Combine(ligandFolder, "02_meeko_ligand_prepare_command.txt"),
                Q(meeko.Python) + " " + ligandPrepArgs + Environment.NewLine, new UTF8Encoding(false), cts.Token);
            var ligandPrepResult = await RunProcess(meeko.Python, ligandPrepArgs, ligandFolder, cts.Token);
            await File.WriteAllTextAsync(Path.Combine(ligandFolder, "02_meeko_ligand_prepare_stdout.txt"), ligandPrepResult.Stdout, new UTF8Encoding(false), cts.Token);
            await File.WriteAllTextAsync(Path.Combine(ligandFolder, "02_meeko_ligand_prepare_stderr.txt"), ligandPrepResult.Stderr, new UTF8Encoding(false), cts.Token);
            if (ligandPrepResult.ExitCode != 0 || !File.Exists(ligandPdbqt) || new FileInfo(ligandPdbqt).Length == 0 || !File.Exists(ligandPreparedSdf) || new FileInfo(ligandPreparedSdf).Length == 0)
            {
                string details = (ligandPrepResult.Stderr + Environment.NewLine + ligandPrepResult.Stdout).Trim();
                if (details.Length > 5000) details = details[^5000..];
                throw new InvalidOperationException("Canonical heavy-atom mapping or Meeko ligand preparation failed. The raw Open Babel-prepared SDF and logs were retained. Check ligand connectivity, protonation, MMFF94 and Meeko setup.\n\n" + details);
            }
            await RunOpenBabelStageAsync(obabel, Q(ligandPreparedSdf) + " -O " + Q(ligandPreparedPdb),
                ligandFolder, "03_prepared_SDF_to_inspection_PDB.log", cts.Token);
            EnsureNonEmptyFile(ligandPreparedPdb, "Open Babel did not produce the inspection PDB for the prepared ligand.");
            StampCanonicalPdbAtomNames(ligandPreparedPdb, ligandPreparedSdf);
            var ligandCheck = ValidateMoleculeFile(ligandPdbqt, "ligand");
            if (!ligandCheck.Ok)
                throw new InvalidDataException("The Meeko-prepared ligand PDBQT did not pass ELB input validation: " + ligandCheck.Message);
            await File.WriteAllTextAsync(Path.Combine(ligandFolder, "ligand_preparation_summary.txt"),
                "Source atom order: native_ligand_canonical.sdf (canonical Open Babel order); prepared heavy atoms are explicitly remapped into this native order before Meeko.\r\n" +
                "Open Babel operations: add explicit hydrogens at pH 7.4; MMFF94 minimization for 1000 steps.\r\n" +
                "Meeko operations: AutoDock atom typing; Gasteiger partial charges; SMILES + atom-index mapping REMARKs embedded in ligand.pdbqt.\r\n" +
                "No intermediate PDB-to-SDF-to-PDB loops were used. ligand_prepared_for_docking.pdb is for visual inspection; the final SDF is the chemistry-preserving Meeko input. ligand_prepared_raw_openbabel.sdf records the direct Open Babel preparation result before canonical atom reordering.\r\n" +
                "The untouched crystal reference is not minimized or otherwise changed.\r\n",
                new UTF8Encoding(false), cts.Token);
            CompleteStep(5, "Canonical atom order retained; pH 7.4 hydrogens/MMFF94 prepared once; Meeko Gasteiger PDBQT + index-map metadata created",
                () => OpenValidationArtifact(ligandPreparedPdb));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(6, $"Calculating the grid center from native-ligand coordinates and setting a {ValidationGridSizeAngstrom:0.0} Å cube");
            double centerX = nativeGroup.Atoms.Average(a => a.X);
            double centerY = nativeGroup.Atoms.Average(a => a.Y);
            double centerZ = nativeGroup.Atoms.Average(a => a.Z);
            string gridText =
                "ELB DockTool redocking validation grid" + Environment.NewLine +
                $"Native ligand: {nativeGroup.DisplayName}{Environment.NewLine}" +
                $"center_x = {centerX.ToString("0.000", CultureInfo.InvariantCulture)}{Environment.NewLine}" +
                $"center_y = {centerY.ToString("0.000", CultureInfo.InvariantCulture)}{Environment.NewLine}" +
                $"center_z = {centerZ.ToString("0.000", CultureInfo.InvariantCulture)}{Environment.NewLine}" +
                $"size_x = {ValidationGridSizeAngstrom.ToString("0.000", CultureInfo.InvariantCulture)}" + Environment.NewLine +
                $"size_y = {ValidationGridSizeAngstrom.ToString("0.000", CultureInfo.InvariantCulture)}" + Environment.NewLine +
                $"size_z = {ValidationGridSizeAngstrom.ToString("0.000", CultureInfo.InvariantCulture)}" + Environment.NewLine +
                "Units: Å" + Environment.NewLine;
            await File.WriteAllTextAsync(gridConfig, gridText, cts.Token);
            CompleteStep(6, $"Grid configuration saved ({ValidationGridSizeAngstrom:0.0} x {ValidationGridSizeAngstrom:0.0} x {ValidationGridSizeAngstrom:0.0} Å, native-ligand centroid)", () => OpenValidationArtifact(gridConfig));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(7, "Docking the prepared native ligand back into the prepared protein with AutoDock Vina");
            string vina = EffectiveVinaPath();
            if (string.IsNullOrWhiteSpace(vina) || !File.Exists(vina))
                throw new FileNotFoundException("AutoDock Vina was not found. Configure vina.exe in Settings before running validation.");

            int cpuValue = Math.Max(1, Decimal.ToInt32(cpu.Value));
            int exhaustivenessValue = Math.Max(1, Decimal.ToInt32(exhaustiveness.Value));
            int modesValue = Math.Max(1, Decimal.ToInt32(numModes.Value));
            string seedArg = seed.Value != 0 ? " --seed " + Decimal.ToInt32(seed.Value).ToString(CultureInfo.InvariantCulture) : "";
            string vinaArgs = "--receptor " + Q(receptorPdbqt) +
                " --ligand " + Q(ligandPdbqt) +
                " --center_x " + centerX.ToString(CultureInfo.InvariantCulture) +
                " --center_y " + centerY.ToString(CultureInfo.InvariantCulture) +
                " --center_z " + centerZ.ToString(CultureInfo.InvariantCulture) +
                " --size_x " + ValidationGridSizeAngstrom.ToString("0.000", CultureInfo.InvariantCulture) +
                " --size_y " + ValidationGridSizeAngstrom.ToString("0.000", CultureInfo.InvariantCulture) +
                " --size_z " + ValidationGridSizeAngstrom.ToString("0.000", CultureInfo.InvariantCulture) +
                " --cpu " + cpuValue.ToString(CultureInfo.InvariantCulture) +
                " --exhaustiveness " + exhaustivenessValue.ToString(CultureInfo.InvariantCulture) +
                " --num_modes " + modesValue.ToString(CultureInfo.InvariantCulture) +
                " --energy_range " + energyRange.Value.ToString(CultureInfo.InvariantCulture) +
                seedArg + " --out " + Q(posesPdbqt) + " --log " + Q(dockLog);
            await File.WriteAllTextAsync(Path.Combine(dockingFolder, "vina_command.txt"), Q(vina) + " " + vinaArgs + Environment.NewLine, cts.Token);
            var vinaResult = await RunProcess(vina, vinaArgs, AppServices.BaseDir, cts.Token);
            string vinaExecutionLog = "ELB DockTool redocking validation — AutoDock Vina" + Environment.NewLine +
                $"Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
                $"Executable: {vina}{Environment.NewLine}Arguments: {vinaArgs}{Environment.NewLine}" +
                $"Exit code: {vinaResult.ExitCode}{Environment.NewLine}{Environment.NewLine}" +
                "----- STDOUT -----" + Environment.NewLine + vinaResult.Stdout + Environment.NewLine +
                "----- STDERR -----" + Environment.NewLine + vinaResult.Stderr;
            await File.WriteAllTextAsync(Path.Combine(dockingFolder, "vina_execution.log"), vinaExecutionLog, cts.Token);
            if (vinaResult.ExitCode != 0 || !File.Exists(posesPdbqt) || !HasVinaPoses(posesPdbqt))
            {
                string details = (vinaResult.Stderr + Environment.NewLine + vinaResult.Stdout).Trim();
                if (details.Length > 6000) details = details[^6000..];
                throw new InvalidOperationException("AutoDock Vina failed or did not produce a valid multi-pose PDBQT output.\n\n" + details);
            }
            CompleteStep(7, "Vina redocking completed; multi-pose PDBQT and docking logs saved", () => OpenValidationArtifact(dockingFolder));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(8, "Splitting Vina poses and restoring chemical identity from Meeko SMILES / atom-index metadata");
            List<string> posePdbqtFiles = SplitVinaPoseModels(posesPdbqt, dockingFolder);
            if (posePdbqtFiles.Count == 0)
                throw new InvalidDataException("No poses could be extracted from the Vina output.");
            var poseExportSdfFiles = new List<string>();
            var posePdbFiles = new List<string>();
            var canonicalPoseSdfs = new List<string>();
            var canonicalPosePdbs = new List<string>();
            var poseAffinities = new Dictionary<int, double?>();
            string poseExportScript = Path.Combine(posesFolder, "export_vina_pose_with_meeko.py");
            await File.WriteAllTextAsync(poseExportScript, BuildMeekoPoseExportScript(), new UTF8Encoding(false), cts.Token);
            for (int i = 0; i < posePdbqtFiles.Count; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                int poseNo = i + 1;
                string exportedSdf = Path.Combine(canonicalFolder, $"pose_{poseNo}_meeko_export_raw.sdf");
                string exportArgs = Q(poseExportScript) + " " + Q(posePdbqtFiles[i]) + " " + Q(exportedSdf);
                var exportResult = await RunProcess(meeko.Python, exportArgs, posesFolder, cts.Token);
                await File.WriteAllTextAsync(Path.Combine(posesFolder, $"pose_{poseNo}_meeko_export_stdout.txt"), exportResult.Stdout, new UTF8Encoding(false), cts.Token);
                await File.WriteAllTextAsync(Path.Combine(posesFolder, $"pose_{poseNo}_meeko_export_stderr.txt"), exportResult.Stderr, new UTF8Encoding(false), cts.Token);
                if (exportResult.ExitCode != 0 || !File.Exists(exportedSdf) || new FileInfo(exportedSdf).Length == 0)
                {
                    string details = (exportResult.Stderr + Environment.NewLine + exportResult.Stdout).Trim();
                    if (details.Length > 4500) details = details[^4500..];
                    throw new InvalidDataException($"Meeko could not reconstruct Pose {poseNo} from the Vina PDBQT. This normally means the required REMARK SMILES / INDEX MAP metadata was not preserved. Open Babel PDBQT-to-PDB conversion is deliberately not used because PDBQT lacks reliable bond orders.\n\n{details}");
                }
                poseExportSdfFiles.Add(exportedSdf);
                poseAffinities[poseNo] = ReadVinaAffinity(posePdbqtFiles[i]);
            }
            CompleteStep(8, $"{poseExportSdfFiles.Count} pose(s) reconstructed with Meeko metadata; raw chemistry-preserving SDF exports retained",
                () => OpenValidationArtifact(canonicalFolder));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(9, "Mapping every docked pose into the native canonical atom order; exporting PDB inspection copies");
            // Copy the canonical reference products; never re-canonicalize the native
            // ligand or independently reorder its atoms. Keep the heavy-only master
            // for mapping/audit and the pH 7.4 all-atom reference for RMSD input and
            // overlay inspection. The RMSD script removes H/D before calculation.
            File.Copy(nativeCanonicalSdf, nativeCanonHeavySdf, true);
            File.Copy(nativeCanonicalPdb, nativeCanonHeavyPdb, true);
            File.Copy(nativeReferencePH74Sdf, nativeCanonSdf, true);
            File.Copy(nativeReferencePH74Pdb, nativeCanonPdb, true);
            ValidateCoordinateSetPreserved(nativeOriginal, nativeCanonSdf, 0.03);

            string poseMapScript = Path.Combine(canonicalFolder, "map_pose_to_native_atom_order.py");
            await File.WriteAllTextAsync(poseMapScript, BuildPoseToNativeOrderScript(), new UTF8Encoding(false), cts.Token);
            for (int i = 0; i < poseExportSdfFiles.Count; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                int poseNo = i + 1;
                string outSdf = Path.Combine(canonicalFolder, $"pose_{poseNo}_canon.sdf");
                string outPdb = Path.Combine(canonicalFolder, $"pose_{poseNo}_canon.pdb");
                string mappingReport = Path.Combine(canonicalFolder, $"pose_{poseNo}_native_atom_order_mapping.csv");
                string mapArgs = Q(poseMapScript) + " " + Q(nativeCanonicalSdf) + " " + Q(poseExportSdfFiles[i]) + " " + Q(outSdf) + " " + Q(mappingReport);
                await File.WriteAllTextAsync(Path.Combine(canonicalFolder, $"pose_{poseNo}_native_order_command.txt"),
                    Q(meeko.Python) + " " + mapArgs + Environment.NewLine, new UTF8Encoding(false), cts.Token);
                var mapResult = await RunProcess(meeko.Python, mapArgs, canonicalFolder, cts.Token);
                await File.WriteAllTextAsync(Path.Combine(canonicalFolder, $"pose_{poseNo}_native_order_stdout.txt"), mapResult.Stdout, new UTF8Encoding(false), cts.Token);
                await File.WriteAllTextAsync(Path.Combine(canonicalFolder, $"pose_{poseNo}_native_order_stderr.txt"), mapResult.Stderr, new UTF8Encoding(false), cts.Token);
                if (mapResult.ExitCode != 0 || !File.Exists(outSdf) || new FileInfo(outSdf).Length == 0 ||
                    !File.Exists(mappingReport) || new FileInfo(mappingReport).Length == 0)
                {
                    string details = (mapResult.Stderr + Environment.NewLine + mapResult.Stdout).Trim();
                    if (details.Length > 4500) details = details[^4500..];
                    throw new InvalidDataException($"Pose {poseNo} could not be mapped completely to the native canonical heavy-atom order. No guessed atom correspondence was accepted.\n\n{details}");
                }

                // The SDF stays as the chemistry/RMSD master. A single PDB copy is
                // exported for viewing; that PDB is never converted back to SDF.
                // Keep explicit hydrogens in the pose PDB for all-atom inspection.
                // Atom labeling and RMSD below use heavy atoms only, so H count is
                // allowed to differ without causing a false atom-count mismatch.
                await RunOpenBabelStageAsync(obabel, Q(outSdf) + " -O " + Q(outPdb),
                    canonicalFolder, $"pose_{poseNo}_canonical_SDF_to_PDB.log", cts.Token);
                EnsureNonEmptyFile(outPdb, $"Open Babel did not create the native-order PDB for Pose {poseNo}.");
                StampCanonicalPdbAtomNames(outPdb, outSdf);
                string posePdb = Path.Combine(posesFolder, $"pose_{poseNo}.pdb");
                File.Copy(outPdb, posePdb, true);
                canonicalPoseSdfs.Add(outSdf);
                canonicalPosePdbs.Add(outPdb);
                posePdbFiles.Add(posePdb);
            }
            CompleteStep(9, $"Native pH 7.4 reference and {canonicalPoseSdfs.Count} all-atom pose(s) retained; every pose heavy-atom graph-mapped into the same native canonical order; heavy-atom labels verified",
                () => OpenValidationArtifact(canonicalFolder));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(10, "Building per-pose overlays from canonical-name PDBs as separate models in the original protein XYZ frame");
            for (int i = 0; i < posePdbFiles.Count; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                int poseNo = i + 1;
                string overlayPath = Path.Combine(overlayFolder, $"pose_{poseNo}_native_vs_docked.pdb");
                try
                {
                    string overlayProteinPdb = File.Exists(proteinPreparedPdb) && new FileInfo(proteinPreparedPdb).Length > 0
                        ? proteinPreparedPdb : pdbfixerPrepared;
                    BuildPoseOverlayPdb(overlayProteinPdb, nativeCanonPdb, canonicalPosePdbs[i], overlayPath, poseNo);
                    EnsureNonEmptyFile(overlayPath, $"Could not create the native-versus-pose overlay for Pose {poseNo}.");
                    poseOverlayFiles[poseNo] = overlayPath;
                }
                catch (Exception overlayError)
                {
                    await File.WriteAllTextAsync(Path.Combine(overlayFolder, $"pose_{poseNo}_overlay_error.txt"), overlayError.ToString(), new UTF8Encoding(false), cts.Token);
                    Log($"WARNING — overlay for Pose {poseNo} could not be created: {overlayError.Message}. RMSD processing will continue.");
                }
            }
            CompleteStep(10, $"Created {poseOverlayFiles.Count} of {posePdbFiles.Count} overlays with isolated ligand bond graphs and unchanged XYZ coordinates",
                () => OpenValidationArtifact(overlayFolder));

            cts.Token.ThrowIfCancellationRequested();
            StartStep(11, "Matching heavy atoms by molecular graph and calculating symmetry-corrected no-fit RMSD");
            string rdkitProbeArgs = "-c \"from rdkit import Chem; from rdkit.Chem import rdMolAlign; print('RDKit_OK')\"";
            var rdkitProbe = await RunProcess(meeko.Python, rdkitProbeArgs, AppServices.BaseDir, cts.Token);
            if (rdkitProbe.ExitCode != 0 || !rdkitProbe.Stdout.Contains("RDKit_OK", StringComparison.Ordinal))
                throw new InvalidOperationException("The Meeko Python environment does not expose RDKit, which is required for symmetry-aware, no-realignment RMSD.\n\n" +
                    (rdkitProbe.Stderr + Environment.NewLine + rdkitProbe.Stdout).Trim());

            string rmsdScript = Path.Combine(rmsdFolder, "calculate_rmsd.py");
            await File.WriteAllTextAsync(rmsdScript, BuildRmsdPythonScript(), new UTF8Encoding(false), cts.Token);
            string rmsdArgs = Q(rmsdScript) + " " + Q(nativeCanonSdf) + " " + Q(rmsdJson) + " " +
                string.Join(" ", canonicalPoseSdfs.Select(Q));
            await File.WriteAllTextAsync(Path.Combine(rmsdFolder, "rmsd_command.txt"), Q(meeko.Python) + " " + rmsdArgs + Environment.NewLine, cts.Token);
            var rmsdProcess = await RunProcess(meeko.Python, rmsdArgs, AppServices.BaseDir, cts.Token);
            await File.WriteAllTextAsync(Path.Combine(rmsdFolder, "rmsd_stdout.txt"), rmsdProcess.Stdout, cts.Token);
            await File.WriteAllTextAsync(Path.Combine(rmsdFolder, "rmsd_stderr.txt"), rmsdProcess.Stderr, cts.Token);
            if (rmsdProcess.ExitCode != 0 || !File.Exists(rmsdJson))
            {
                string details = (rmsdProcess.Stderr + Environment.NewLine + rmsdProcess.Stdout).Trim();
                if (details.Length > 5000) details = details[^5000..];
                throw new InvalidOperationException("The RDKit RMSD calculation failed. The canonicalized structures and Python script were retained.\n\n" + details);
            }

            var rmsdResults = ReadRmsdResults(rmsdJson, poseAffinities);
            string csv = BuildRmsdCsv(rmsdResults);
            await File.WriteAllTextAsync(rmsdCsv, csv, new UTF8Encoding(false), cts.Token);
            DockingValidationRmsdResult? topPose = rmsdResults.OrderBy(x => x.PoseNumber).FirstOrDefault(x => x.PoseNumber == 1);
            bool passed = topPose?.RmsdAngstrom is double topRmsd && topRmsd <= 2.0;
            string resultText = passed ? "PASSED" : "FAILED";
            string report = BuildRmsdReport(pdbId, nativeGroup, rmsdResults, passed);
            await File.WriteAllTextAsync(rmsdReport, report, new UTF8Encoding(false), cts.Token);
            CompleteStep(11, "Heavy-atom RMSD table, explicit atom mappings and report saved", () => OpenValidationArtifact(rmsdFolder));
            progress.SetRmsdResults(rmsdResults, poseOverlayFiles.Keys.ToHashSet());
            progress.Finish(passed
                ? $"VALIDATION PASSED — top-ranked pose RMSD = {topPose!.RmsdAngstrom:0.000} Å (≤ 2.0 Å)."
                : topPose?.RmsdAngstrom is double failedRmsd
                    ? $"VALIDATION FAILED — top-ranked pose RMSD = {failedRmsd:0.000} Å (> 2.0 Å)."
                    : "VALIDATION FAILED — top-ranked pose RMSD could not be calculated.", passed);
            Log($"VALIDATION {resultText} — top-ranked pose RMSD={topPose?.RmsdAngstrom?.ToString("0.000", CultureInfo.InvariantCulture) ?? "NOT CALCULATED"} Å; threshold=2.000 Å.");
            SetVinaMonitor(passed ? "✓ REDOCKING VALIDATION PASSED" : "✕ REDOCKING VALIDATION FAILED",
                passed ? Green : Red,
                $"{resultText}{Environment.NewLine}Top-ranked pose RMSD: {topPose?.RmsdAngstrom?.ToString("0.000", CultureInfo.InvariantCulture) ?? "not calculated"} Å{Environment.NewLine}Threshold: 2.0 Å{Environment.NewLine}Results: {rmsdCsv}{Environment.NewLine}Validation folder: {validationRoot}",
                $"Poses: {rmsdResults.Count}");
        }
        catch (OperationCanceledException)
        {
            string message = "Validation cancelled by the user or the previous global cleanup operation. All files created so far have been retained.";
            Action? openPartial = Directory.Exists(validationStepOutputFolders[activeStep])
                ? () => OpenValidationArtifact(validationStepOutputFolders[activeStep]) : null;
            progress.SetStepFailed(activeStep, "CANCELLED — " + message, openPartial);
            progress.Finish("VALIDATION CANCELLED — intermediate files were retained.", false);
            Log($"STEP {activeStep:00} CANCELLED — intermediate files retained.");
            Log("VALIDATION CANCELLED — intermediate files retained.");
            SetVinaMonitor("⚠ REDOCKING VALIDATION CANCELLED", Color.Goldenrod, message + Environment.NewLine + validationRoot, "Cancelled");
        }
        catch (Exception ex)
        {
            string safeMessage = ex.Message ?? "Unknown validation error.";
            Action? openPartial = Directory.Exists(validationStepOutputFolders[activeStep])
                ? () => OpenValidationArtifact(validationStepOutputFolders[activeStep]) : null;
            progress.SetStepFailed(activeStep, safeMessage, openPartial);
            progress.Finish("VALIDATION STOPPED — " + safeMessage, false);
            Log($"STEP {activeStep:00} FAILED — {safeMessage}");
            Log($"VALIDATION FAILED AT STEP {activeStep:00} — {safeMessage}");
            Log("All output files created before the failure were retained.");
            SetVinaMonitor("✕ REDOCKING VALIDATION FAILED", Red,
                $"Failed at step {activeStep:00}:{Environment.NewLine}{safeMessage}{Environment.NewLine}{Environment.NewLine}Intermediate files retained in:{Environment.NewLine}{validationRoot}",
                "Validation failed");
            MessageBox.Show(this,
                $"Redocking validation stopped at step {activeStep:00}.\n\n{safeMessage}\n\nAll files created so far were retained here:\n{validationRoot}",
                "ELB DockTool — Redocking Validation", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (ReferenceEquals(validationRunCts, cts)) validationRunCts = null;
            cts.Dispose();
            if (triggerButton != null && !triggerButton.IsDisposed) triggerButton.Enabled = true;
        }
    }

    static HashSet<int>? GetFirstModelLineIndexes(string pdbPath)
    {
        // PDB files with MODEL/ENDMDL blocks (for example NMR ensembles) contain
        // several coordinate copies. Redocking uses the first model consistently
        // for both the selected native ligand and the protein receptor.
        var lines = File.ReadAllLines(pdbPath);
        bool hasModelRecords = lines.Any(line => line.Length >= 6 &&
            line[..6].Trim().Equals("MODEL", StringComparison.OrdinalIgnoreCase));
        if (!hasModelRecords) return null;

        var indexes = new HashSet<int>();
        int modelNumber = 0;
        bool inFirstModel = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string record = lines[i].Length >= 6 ? lines[i][..6].Trim().ToUpperInvariant() : "";
            if (record == "MODEL")
            {
                modelNumber++;
                inFirstModel = modelNumber == 1;
                continue;
            }
            if (record == "ENDMDL")
            {
                inFirstModel = false;
                continue;
            }
            if (inFirstModel) indexes.Add(i);
        }
        return indexes;
    }

    static string FormatChainId(string chainId) => string.IsNullOrWhiteSpace(chainId) ? "(blank chain)" : chainId;

    static List<ValidationChainOption> ReadAvailableProteinChains(string pdbPath)
    {
        var lines = File.ReadAllLines(pdbPath);
        var firstModel = GetFirstModelLineIndexes(pdbPath);
        var residuesByChain = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        for (int i = 0; i < lines.Length; i++)
        {
            if (firstModel != null && !firstModel.Contains(i)) continue;
            string line = lines[i];
            if (line.Length < 54 || !line.StartsWith("ATOM  ", StringComparison.OrdinalIgnoreCase)) continue;
            string residue = line.Substring(17, 3).Trim().ToUpperInvariant();
            if (new[] { "HOH", "WAT", "DOD", "H2O" }.Contains(residue, StringComparer.OrdinalIgnoreCase)) continue;
            string chain = line.Length > 21 ? line.Substring(21, 1).Trim() : "";
            string residueId = line.Substring(17, Math.Min(10, line.Length - 17));
            if (!residuesByChain.TryGetValue(chain, out var residues))
                residuesByChain[chain] = residues = new HashSet<string>(StringComparer.Ordinal);
            residues.Add(residueId);
        }
        return residuesByChain
            .Select(kv => new ValidationChainOption(kv.Key, kv.Value.Count))
            .OrderBy(x => x.ChainId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    static (int HeavyAtoms, int HydrogensRemoved) WriteHeavyAtomOnlyPdb(string sourcePath, string targetPath)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("PDBFixer output was not found.", sourcePath);
        var output = new List<string>();
        int heavy = 0;
        int hydrogens = 0;
        foreach (string line in File.ReadLines(sourcePath))
        {
            bool atomRecord = line.StartsWith("ATOM  ", StringComparison.Ordinal) ||
                              line.StartsWith("HETATM", StringComparison.Ordinal);
            if (!atomRecord)
            {
                output.Add(line);
                continue;
            }

            string element = line.Length >= 78 ? line.Substring(76, 2).Trim().ToUpperInvariant() : "";
            bool isHydrogen = element == "H" || element == "D";
            if (string.IsNullOrWhiteSpace(element) && line.Length >= 16)
            {
                string atomName = line.Substring(12, 4).Trim().ToUpperInvariant();
                atomName = Regex.Replace(atomName, @"^\d+", "");
                if (atomName.StartsWith("H", StringComparison.Ordinal) || atomName.StartsWith("D", StringComparison.Ordinal))
                    isHydrogen = true;
            }

            if (isHydrogen)
            {
                hydrogens++;
                continue;
            }

            heavy++;
            output.Add(line);
        }

        if (heavy == 0)
            throw new InvalidDataException("The Meeko heavy-atom-only receptor copy contains no ATOM/HETATM heavy-atom records.");

        if (!output.Any(line => line.StartsWith("END", StringComparison.Ordinal)))
            output.Add("END");
        File.WriteAllLines(targetPath, output, new UTF8Encoding(false));

        // Verify that no explicit H/D atoms remain in the Meeko-specific input.
        foreach (string line in File.ReadLines(targetPath))
        {
            if (!(line.StartsWith("ATOM  ", StringComparison.Ordinal) || line.StartsWith("HETATM", StringComparison.Ordinal))) continue;
            string element = line.Length >= 78 ? line.Substring(76, 2).Trim().ToUpperInvariant() : "";
            if (element == "H" || element == "D")
                throw new InvalidDataException("Hydrogen/deuterium atom remained in the Meeko heavy-atom-only input: " + line);
        }
        return (heavy, hydrogens);
    }

    static HashSet<string> ReadPdbResidueKeys(string pdbPath)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(pdbPath)) return result;
        foreach (string line in File.ReadLines(pdbPath))
        {
            if (!line.StartsWith("ATOM  ", StringComparison.Ordinal) && !line.StartsWith("HETATM", StringComparison.Ordinal)) continue;
            if (line.Length < 27) continue;
            string chain = line.Substring(21, 1).Trim();
            string residueNumber = line.Substring(22, 4).Trim();
            string insertionCode = line.Substring(26, 1).Trim();
            // Compare residue locations, not names: Meeko may normalize a protonation
            // label (for example HIS -> HID/HIE) without deleting that residue.
            result.Add((chain.Length == 0 ? "_" : chain) + ":" + residueNumber + insertionCode);
        }
        return result;
    }

    static string SummarizeMeekoFailure(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(Meeko returned no diagnostic text.)";
        var lines = text.Replace("\r", "").Split('\n');
        var useful = lines
            .Where(line => !line.Contains("Lone hydrogen is ignored", StringComparison.OrdinalIgnoreCase))
            .Where(line => !line.Contains("PDBAtomInfo(", StringComparison.OrdinalIgnoreCase))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();
        // Keep the true exception / template-matching tail visible rather than filling
        // the dialog with hundreds of repetitive hydrogen warnings.
        if (useful.Count > 45) useful = useful.Take(12).Concat(new[] { "... repetitive/earlier diagnostic lines omitted; see full stderr log ..." }).Concat(useful.TakeLast(32)).ToList();
        string summary = string.Join(Environment.NewLine, useful);
        if (summary.Length > 8000) summary = summary[^8000..];
        return summary;
    }

    static bool IsMeekoOptionNotRecognized(string text)
    {
        string value = text ?? "";
        return Regex.IsMatch(value,
            @"unrecognized arguments?|unrecognized option|no such option|unknown option|not a valid option|invalid choice",
            RegexOptions.IgnoreCase);
    }

    string ResolveOpenBabelExecutable()
    {
        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            string detected = AppServices.DetectExecutable("obabel.exe");
            if (!string.IsNullOrWhiteSpace(detected))
            {
                Config.OpenBabelPath = detected;
                try { AppServices.SaveConfig(Config); } catch { }
            }
        }
        return AppServices.Exists(Config.OpenBabelPath) ? AppServices.Resolve(Config.OpenBabelPath) : "";
    }

    async Task RunOpenBabelStageAsync(string obabel, string args, string workDir, string logName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = await RunProcess(obabel, args, workDir, token);
        string text = "Open Babel command: " + Q(obabel) + " " + args + Environment.NewLine +
            $"Exit code: {result.ExitCode}{Environment.NewLine}{Environment.NewLine}" +
            "----- STDOUT -----" + Environment.NewLine + result.Stdout + Environment.NewLine +
            "----- STDERR -----" + Environment.NewLine + result.Stderr;
        await File.WriteAllTextAsync(Path.Combine(workDir, logName), text, new UTF8Encoding(false), token);
        if (result.ExitCode != 0)
        {
            string details = (result.Stderr + Environment.NewLine + result.Stdout).Trim();
            if (details.Length > 4500) details = details[^4500..];
            throw new InvalidOperationException($"Open Babel command failed ({logName}).\n\n{details}");
        }
    }

    static string BuildMeekoLigandPrepareScript() => @"import sys
from rdkit import Chem
from rdkit.Chem import rdFMCS
from meeko import MoleculePreparation, PDBQTWriterLegacy

native_sdf, raw_prepared_sdf, ordered_prepared_sdf, out_pdbqt = sys.argv[1:5]
def read_one(path, remove_hs):
    supplier = Chem.SDMolSupplier(path, removeHs=remove_hs, sanitize=True)
    mol = next((m for m in supplier if m is not None), None)
    if mol is None:
        raise RuntimeError('RDKit could not read a valid SDF: ' + path)
    if mol.GetNumConformers() == 0:
        raise RuntimeError('SDF has no 3D coordinates: ' + path)
    return mol

native = read_one(native_sdf, True)
raw = read_one(raw_prepared_sdf, False)
raw_heavy = Chem.RemoveHs(raw)
if native.GetNumAtoms() != raw_heavy.GetNumAtoms():
    raise RuntimeError('Heavy-atom count changed during ligand preparation: native=%d, prepared=%d' % (native.GetNumAtoms(), raw_heavy.GetNumAtoms()))
if sorted(a.GetAtomicNum() for a in native.GetAtoms()) != sorted(a.GetAtomicNum() for a in raw_heavy.GetAtoms()):
    raise RuntimeError('Element composition changed during ligand preparation.')

# Map the processed ligand to the canonical native atom order. Prefer exact graph
# identity; if pH protonation/tautomerization changes bond orders, allow a complete
# element/connectivity match while still requiring every heavy atom to map.
matches = raw_heavy.GetSubstructMatches(native, uniquify=False, useChirality=False, maxMatches=100000)
method = 'exact graph mapping'
if not matches:
    mcs = rdFMCS.FindMCS(
        [native, raw_heavy],
        atomCompare=rdFMCS.AtomCompare.CompareElements,
        bondCompare=rdFMCS.BondCompare.CompareAny,
        ringMatchesRingOnly=True,
        completeRingsOnly=True,
        timeout=20,
    )
    if mcs.numAtoms != native.GetNumAtoms() or mcs.numBonds != native.GetNumBonds() or mcs.numBonds != raw_heavy.GetNumBonds():
        raise RuntimeError('Prepared ligand does not have a complete heavy-atom connectivity mapping to the native ligand. Native atoms/bonds=%d/%d; prepared=%d/%d; MCS=%d/%d.' % (native.GetNumAtoms(), native.GetNumBonds(), raw_heavy.GetNumAtoms(), raw_heavy.GetNumBonds(), mcs.numAtoms, mcs.numBonds))
    query = Chem.MolFromSmarts(mcs.smartsString)
    ref_matches = native.GetSubstructMatches(query, uniquify=False, useChirality=False, maxMatches=100000)
    prep_matches = raw_heavy.GetSubstructMatches(query, uniquify=False, useChirality=False, maxMatches=100000)
    if not ref_matches or not prep_matches or len(ref_matches) * len(prep_matches) > 1000000:
        raise RuntimeError('Could not construct a safe complete heavy-atom mapping after protonation/tautomerization.')
    for rm in ref_matches:
        for pm in prep_matches:
            mapping = [-1] * native.GetNumAtoms()
            for qidx, ref_idx in enumerate(rm):
                mapping[ref_idx] = pm[qidx]
            if all(v >= 0 for v in mapping):
                matches = matches + (tuple(mapping),)
    method = 'complete element/connectivity mapping (bond-order relaxed)'
if not matches:
    raise RuntimeError('No complete heavy-atom mapping was found.')

# Use the mapping that best preserves the current order; then move hydrogens behind
# the native-order heavy-atom block. This makes the PDBQT input atom identity traceable.
heavy_full_indices = [i for i, atom in enumerate(raw.GetAtoms()) if atom.GetAtomicNum() > 1]
scored = []
for mapping in matches:
    if len(mapping) != native.GetNumAtoms():
        continue
    score = sum(abs(int(mapping[i]) - i) for i in range(len(mapping)))
    scored.append((score, tuple(int(v) for v in mapping)))
if not scored:
    raise RuntimeError('All candidate atom mappings were incomplete.')
_, best_mapping = min(scored, key=lambda item: item[0])
heavy_in_native_order = [heavy_full_indices[best_mapping[i]] for i in range(len(best_mapping))]
heavy_set = set(heavy_in_native_order)
new_order = heavy_in_native_order + [i for i in range(raw.GetNumAtoms()) if i not in heavy_set]
ordered = Chem.RenumberAtoms(raw, new_order)
ordered_heavy = Chem.RemoveHs(ordered)
if ordered_heavy.GetNumAtoms() != native.GetNumAtoms():
    raise RuntimeError('Internal atom reorder validation failed: heavy atom count changed.')
if [a.GetAtomicNum() for a in ordered_heavy.GetAtoms()] != [a.GetAtomicNum() for a in native.GetAtoms()]:
    raise RuntimeError('Internal atom reorder validation failed: heavy atom element order does not match the native canonical template.')
Chem.MolToMolFile(ordered, ordered_prepared_sdf)

if not any(atom.GetAtomicNum() == 1 for atom in ordered.GetAtoms()):
    raise RuntimeError('Meeko requires explicit hydrogens. Open Babel pH 7.4 preparation did not produce explicit H atoms.')
preparator = MoleculePreparation(charge_model='gasteiger')
setups = preparator.prepare(ordered)
if not setups:
    raise RuntimeError('Meeko returned no ligand setup.')
if len(setups) != 1:
    raise RuntimeError('Unexpected multiple Meeko ligand setups for one ligand: %d' % len(setups))
pdbqt_text, success, error_msg = PDBQTWriterLegacy.write_string(setups[0], add_index_map=True)
if not success:
    raise RuntimeError('Meeko PDBQT writer failed: ' + str(error_msg))
with open(out_pdbqt, 'w', encoding='utf-8', newline='\n') as handle:
    handle.write(pdbqt_text)
print('MEEKO_LIGAND_OK')
print('Heavy atoms: %d' % ordered_heavy.GetNumAtoms())
print('Total atoms including H: %d' % ordered.GetNumAtoms())
print('Atom mapping: %s' % method)
print('Heavy atoms reordered to native canonical atom-index order: yes')
print('Charge model: Gasteiger')
print('SMILES and atom-index map REMARKs: enabled')
";

    static string BuildMeekoPoseExportScript() => @"import sys
from rdkit import Chem
from meeko import PDBQTMolecule, RDKitMolCreate

in_pdbqt, out_sdf = sys.argv[1:3]
pdbqt = PDBQTMolecule.from_file(in_pdbqt, skip_typing=True)
molecules = RDKitMolCreate.from_pdbqt_mol(pdbqt, only_cluster_leads=False, keep_flexres=False)
valid = [m for m in molecules if m is not None and m.GetNumConformers() > 0]
if len(valid) != 1:
    raise RuntimeError('Expected exactly one ligand in this split Vina pose; reconstructed %d molecule(s).' % len(valid))
mol = valid[0]
if mol.GetNumConformers() != 1:
    raise RuntimeError('Expected one conformer in a single-pose PDBQT file; found %d.' % mol.GetNumConformers())
writer = Chem.SDWriter(out_sdf)
writer.write(mol, confId=0)
writer.close()
print('MEEKO_POSE_EXPORT_OK')
print('Atoms: %d' % mol.GetNumAtoms())
print('Conformers: %d' % mol.GetNumConformers())
print('Bond orders restored from the Meeko SMILES/index-map REMARK metadata.')
";

    static string BuildPoseToNativeOrderScript() => @"import sys, csv
from rdkit import Chem
from rdkit.Chem import rdFMCS

native_path, pose_path, out_path, map_csv = sys.argv[1:5]
def read_one(path, remove_hs):
    supplier = Chem.SDMolSupplier(path, removeHs=remove_hs, sanitize=True)
    mol = next((m for m in supplier if m is not None), None)
    if mol is None:
        raise RuntimeError('RDKit could not read a valid molecule: ' + path)
    if mol.GetNumConformers() != 1:
        raise RuntimeError('Expected exactly one 3D conformer in ' + path)
    return mol

native = read_one(native_path, True)
pose = read_one(pose_path, False)
pose_heavy = Chem.RemoveHs(pose)
if native.GetNumAtoms() != pose_heavy.GetNumAtoms():
    raise RuntimeError('Heavy-atom count mismatch: native=%d, docked=%d' % (native.GetNumAtoms(), pose_heavy.GetNumAtoms()))
if sorted(a.GetAtomicNum() for a in native.GetAtoms()) != sorted(a.GetAtomicNum() for a in pose_heavy.GetAtoms()):
    raise RuntimeError('Element composition mismatch; refusing to create a guessed atom ordering.')

# Map each native canonical atom to the corresponding docked heavy atom.
# Exact bond-graph isomorphism is preferred; bond-order-relaxed full-graph
# matching is only a fallback for tautomer/aromaticity perception differences.
matches = pose_heavy.GetSubstructMatches(native, uniquify=False, useChirality=False, maxMatches=100000)
method = 'exact molecular graph isomorphism'
if not matches:
    mcs = rdFMCS.FindMCS(
        [native, pose_heavy],
        atomCompare=rdFMCS.AtomCompare.CompareElements,
        bondCompare=rdFMCS.BondCompare.CompareAny,
        ringMatchesRingOnly=True,
        completeRingsOnly=True,
        matchValences=False,
        timeout=30,
    )
    if mcs.canceled or mcs.numAtoms != native.GetNumAtoms() or mcs.numAtoms != pose_heavy.GetNumAtoms():
        raise RuntimeError('No complete heavy-atom graph mapping exists; MCS mapped %d of %d atoms.' % (mcs.numAtoms, native.GetNumAtoms()))
    query = Chem.MolFromSmarts(mcs.smartsString)
    native_matches = native.GetSubstructMatches(query, uniquify=False, useChirality=False, maxMatches=100000)
    pose_matches = pose_heavy.GetSubstructMatches(query, uniquify=False, useChirality=False, maxMatches=100000)
    if not native_matches or not pose_matches or len(native_matches) * len(pose_matches) > 1000000:
        raise RuntimeError('Could not safely enumerate complete heavy-atom mappings.')
    expanded = []
    for nm in native_matches:
        for pm in pose_matches:
            mapping = [-1] * native.GetNumAtoms()
            for query_index, native_index in enumerate(nm):
                mapping[native_index] = pm[query_index]
            if all(index >= 0 for index in mapping):
                expanded.append(tuple(mapping))
    matches = tuple(expanded)
    method = 'complete element/connectivity mapping (bond-order relaxed)'
if not matches:
    raise RuntimeError('No complete heavy-atom mapping was found.')

# Stable deterministic label mapping: choose the complete mapping closest to
# the pose's existing Meeko atom order. Symmetry-corrected RMSD later evaluates
# all valid symmetric mappings and independently takes the minimum distance.
pose_heavy_full_indices = [i for i, atom in enumerate(pose.GetAtoms()) if atom.GetAtomicNum() > 1]
scored = []
for mapping in matches:
    if len(mapping) != native.GetNumAtoms():
        continue
    score = sum(abs(int(mapping[i]) - i) for i in range(len(mapping)))
    scored.append((score, tuple(int(v) for v in mapping)))
if not scored:
    raise RuntimeError('All candidate atom mappings were incomplete.')
_, chosen_mapping = min(scored, key=lambda item: item[0])
heavy_in_native_order = [pose_heavy_full_indices[chosen_mapping[i]] for i in range(len(chosen_mapping))]
heavy_set = set(heavy_in_native_order)
new_order = heavy_in_native_order + [i for i in range(pose.GetNumAtoms()) if i not in heavy_set]
ordered = Chem.RenumberAtoms(pose, new_order)
ordered_heavy = Chem.RemoveHs(ordered)
if [a.GetAtomicNum() for a in ordered_heavy.GetAtoms()] != [a.GetAtomicNum() for a in native.GetAtoms()]:
    raise RuntimeError('Post-reorder heavy-atom element sequence does not match the native canonical template.')

# Verify that atom reordering changed indices only, never any XYZ coordinates.
conf_before = pose.GetConformer()
conf_after = ordered.GetConformer()
for native_index, original_pose_index in enumerate(heavy_in_native_order):
    before = conf_before.GetAtomPosition(original_pose_index)
    after = conf_after.GetAtomPosition(native_index)
    if max(abs(before.x-after.x), abs(before.y-after.y), abs(before.z-after.z)) > 1e-6:
        raise RuntimeError('Coordinates changed during atom reordering at canonical atom %d.' % (native_index+1))

writer = Chem.SDWriter(out_path)
writer.write(ordered, confId=0)
writer.close()

# PDB labels are assigned later from this native canonical order. This table
# records the actual original-pose atom index selected for each native atom.
element_counts = {}
with open(map_csv, 'w', newline='', encoding='utf-8') as handle:
    out = csv.writer(handle)
    out.writerow(['native_canonical_heavy_atom_index','canonical_atom_name','element','meeko_pose_heavy_atom_index','mapping_method'])
    for native_index, pose_index in enumerate(chosen_mapping):
        element = native.GetAtomWithIdx(native_index).GetSymbol().upper()
        element_counts[element] = element_counts.get(element, 0) + 1
        count = element_counts[element]
        label = (element + ('%03d' % count if len(element)==1 else '%02d' % count))[-4:]
        out.writerow([native_index+1, label, element, int(pose_index)+1, method])
print('POSE_MAPPED_TO_NATIVE_CANONICAL_ORDER_OK')
print('Heavy atoms: %d' % ordered_heavy.GetNumAtoms())
print('Mapping: %s' % method)
print('Native order applied: yes')
print('Coordinates modified: no')
print('Symmetry alternatives are all reconsidered during the RMSD calculation.')
";

    static void StampCanonicalPdbAtomNames(string pdbPath, string canonicalSdfPath)
    {
        // PDB exports may intentionally contain only heavy atoms (-d), while the
        // paired SDF may contain explicit hydrogens (for example 22 heavy + 14 H =
        // 36 total). Comparing total atom counts was the cause of the Step 09 error.
        // The universal atom-order contract is a HEAVY-ATOM contract: hydrogens are
        // ignored for counting/labeling, retained in all-atom inspection files, and
        // removed from both structures immediately before RMSD calculation.
        var sdfAll = ReadSdfAtomRecords(canonicalSdfPath);
        var expectedHeavy = sdfAll.Where(a => !IsHydrogenElement(a.Element)).ToList();
        var lines = File.ReadAllLines(pdbPath).ToList();
        var allPdbAtomIndexes = lines.Select((line, index) => (line, index))
            .Where(x => x.line.StartsWith("ATOM  ", StringComparison.OrdinalIgnoreCase) || x.line.StartsWith("HETATM", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.index).ToList();
        var heavyPdbAtomIndexes = allPdbAtomIndexes
            .Where(index => !IsHydrogenElement(ReadPdbElement(lines[index])))
            .ToList();
        int pdbHydrogenCount = allPdbAtomIndexes.Count - heavyPdbAtomIndexes.Count;
        int sdfHydrogenCount = sdfAll.Count - expectedHeavy.Count;

        if (heavyPdbAtomIndexes.Count != expectedHeavy.Count)
        {
            throw new InvalidDataException(
                $"Heavy-atom count mismatch while applying canonical PDB labels for {Path.GetFileName(pdbPath)}. " +
                $"PDB total={allPdbAtomIndexes.Count}, PDB heavy={heavyPdbAtomIndexes.Count}, PDB H/D={pdbHydrogenCount}; " +
                $"SDF total={sdfAll.Count}, SDF heavy={expectedHeavy.Count}, SDF H/D={sdfHydrogenCount}. " +
                "Hydrogens are intentionally excluded from atom-order matching; check heavy-atom extraction and element fields.");
        }

        var elementCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        double maxCoordinateDifference = 0.0;
        for (int i = 0; i < heavyPdbAtomIndexes.Count; i++)
        {
            int lineIndex = heavyPdbAtomIndexes[i];
            char[] chars = lines[lineIndex].PadRight(80).ToCharArray();
            string element = expectedHeavy[i].Element.ToUpperInvariant();
            string pdbElement = ReadPdbElement(new string(chars));
            if (!pdbElement.Equals(element, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Canonical PDB/SDF HEAVY-ATOM element order mismatch at heavy atom {i + 1}: PDB={pdbElement}, SDF={element}. " +
                    "Atom labels were not rewritten; no guessed atom correspondence was accepted.");

            // Verify sequence as well as element identity. This catches a same-element
            // atom permutation (for example C<->C) that a simple element-count check
            // could miss. PDB coordinates are commonly rounded to 0.001 Å.
            double px = double.Parse(new string(chars, 30, 8).Trim(), CultureInfo.InvariantCulture);
            double py = double.Parse(new string(chars, 38, 8).Trim(), CultureInfo.InvariantCulture);
            double pz = double.Parse(new string(chars, 46, 8).Trim(), CultureInfo.InvariantCulture);
            double dx = px - expectedHeavy[i].X;
            double dy = py - expectedHeavy[i].Y;
            double dz = pz - expectedHeavy[i].Z;
            double coordinateDifference = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (coordinateDifference > 0.03)
                throw new InvalidDataException(
                    $"Canonical PDB/SDF heavy-atom order or coordinate mismatch at atom {i + 1} ({element}). " +
                    $"PDB/SDF coordinate difference={coordinateDifference:0.000} Å (maximum allowed 0.030 Å). " +
                    "The software will not rename atoms based on element identity alone.");
            if (coordinateDifference > maxCoordinateDifference) maxCoordinateDifference = coordinateDifference;

            elementCounters.TryGetValue(element, out int count);
            count++;
            elementCounters[element] = count;
            string atomName = element.Length == 1
                ? element + count.ToString("000", CultureInfo.InvariantCulture)
                : element + count.ToString("00", CultureInfo.InvariantCulture);
            if (atomName.Length > 4) atomName = atomName[^4..];
            string field = atomName.PadRight(4);
            for (int j = 0; j < 4; j++) chars[12 + j] = field[j];
            string elementField = element.Length > 2 ? element[..2] : element;
            for (int j = 0; j < 2; j++) chars[76 + j] = j < elementField.Length ? elementField[j] : ' ';
            lines[lineIndex] = new string(chars).TrimEnd();
        }
        File.WriteAllLines(pdbPath, lines, new UTF8Encoding(false));

        string reportPath = Path.Combine(Path.GetDirectoryName(pdbPath)!, Path.GetFileNameWithoutExtension(pdbPath) + "_atom_count_check.txt");
        File.WriteAllText(reportPath,
            $"PDB: {Path.GetFileName(pdbPath)}{Environment.NewLine}" +
            $"SDF: {Path.GetFileName(canonicalSdfPath)}{Environment.NewLine}" +
            $"PDB total atoms: {allPdbAtomIndexes.Count}{Environment.NewLine}" +
            $"PDB heavy atoms used for canonical labels: {heavyPdbAtomIndexes.Count}{Environment.NewLine}" +
            $"PDB H/D atoms ignored for atom-order labels: {pdbHydrogenCount}{Environment.NewLine}" +
            $"SDF total atoms: {sdfAll.Count}{Environment.NewLine}" +
            $"SDF heavy atoms used for canonical labels: {expectedHeavy.Count}{Environment.NewLine}" +
            $"SDF H/D atoms ignored for atom-order labels: {sdfHydrogenCount}{Environment.NewLine}" +
            $"Maximum sequence-wise heavy-atom PDB/SDF coordinate difference: {maxCoordinateDifference:0.000000} Å{Environment.NewLine}" +
            "Result: PASS — heavy-atom count, element sequence and coordinate sequence match; hydrogen counts do not participate in heavy-atom matching." + Environment.NewLine,
            new UTF8Encoding(false));
    }

    static bool IsHydrogenElement(string element)
    {
        string normalized = (element ?? "").Trim().ToUpperInvariant();
        return normalized == "H" || normalized == "D" || normalized == "T";
    }

    static void ValidateCoordinateSetPreserved(string originalPdb, string canonicalSdf, double toleranceAngstrom)
    {
        var original = ReadPdbAtomRecords(originalPdb);
        var canonical = ReadSdfAtomRecords(canonicalSdf).Where(a => !IsHydrogenElement(a.Element)).ToList();
        if (original.Count != canonical.Count)
            throw new InvalidDataException($"Canonicalization changed the native heavy-atom count: original={original.Count}, canonical={canonical.Count}.");
        var unused = new HashSet<int>(Enumerable.Range(0, canonical.Count));
        double max = 0.0;
        foreach (var atom in original)
        {
            int bestIndex = -1;
            double bestDistance = double.MaxValue;
            foreach (int index in unused)
            {
                var candidate = canonical[index];
                if (!candidate.Element.Equals(atom.Element, StringComparison.OrdinalIgnoreCase)) continue;
                double dx = candidate.X - atom.X, dy = candidate.Y - atom.Y, dz = candidate.Z - atom.Z;
                double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (distance < bestDistance) { bestDistance = distance; bestIndex = index; }
            }
            if (bestIndex < 0 || bestDistance > toleranceAngstrom)
                throw new InvalidDataException($"Open Babel canonicalization did not preserve the native crystal XYZ coordinates within {toleranceAngstrom:0.000} Å. Best atom match distance: {(bestIndex < 0 ? double.NaN : bestDistance):0.000} Å. The native file was retained and validation stopped.");
            unused.Remove(bestIndex);
            if (bestDistance > max) max = bestDistance;
        }
        if (unused.Count != 0)
            throw new InvalidDataException("Canonicalization produced unmatched native ligand atoms; atom mapping cannot be trusted.");
        // A small non-zero difference is expected from PDB/SDF decimal precision.
        File.AppendAllText(Path.Combine(Path.GetDirectoryName(canonicalSdf)!, "native_coordinate_preservation_check.txt"),
            $"Original PDB: {originalPdb}{Environment.NewLine}Canonical SDF: {canonicalSdf}{Environment.NewLine}Max matched heavy-atom coordinate difference: {max:0.000000} Å{Environment.NewLine}Tolerance: {toleranceAngstrom:0.000} Å{Environment.NewLine}Result: PASS{Environment.NewLine}{Environment.NewLine}",
            new UTF8Encoding(false));
    }

    static void WriteNativeAtomMapCsv(string originalPdb, string canonicalSdf, string outputCsv, double toleranceAngstrom)
    {
        var original = ReadPdbAtomRecords(originalPdb);
        var canonical = ReadSdfAtomRecords(canonicalSdf).Where(a => !IsHydrogenElement(a.Element)).ToList();
        if (original.Count != canonical.Count)
            throw new InvalidDataException("Cannot write native atom map: original and canonical heavy-atom counts differ.");
        var unused = new HashSet<int>(Enumerable.Range(0, canonical.Count));
        var elementCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string[] canonicalNames = new string[canonical.Count];
        for (int i = 0; i < canonical.Count; i++)
        {
            string element = canonical[i].Element.ToUpperInvariant();
            elementCounters.TryGetValue(element, out int count); count++; elementCounters[element] = count;
            canonicalNames[i] = element.Length == 1 ? element + count.ToString("000", CultureInfo.InvariantCulture) : element + count.ToString("00", CultureInfo.InvariantCulture);
        }
        var rows = new List<string> { "OriginalPDBSerial,OriginalPDBAtomName,Element,CanonicalAtomIndex,CanonicalAtomName,OriginalX_A,OriginalY_A,OriginalZ_A,CanonicalX_A,CanonicalY_A,CanonicalZ_A,CoordinateDifference_A" };
        foreach (var atom in original)
        {
            int bestIndex = -1; double bestDistance = double.MaxValue;
            foreach (int index in unused)
            {
                var candidate = canonical[index];
                if (!candidate.Element.Equals(atom.Element, StringComparison.OrdinalIgnoreCase)) continue;
                double dx = candidate.X - atom.X, dy = candidate.Y - atom.Y, dz = candidate.Z - atom.Z;
                double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (distance < bestDistance) { bestDistance = distance; bestIndex = index; }
            }
            if (bestIndex < 0 || bestDistance > toleranceAngstrom)
                throw new InvalidDataException("Could not map original native atom " + atom.AtomName + " to a canonical atom by element and preserved XYZ coordinates.");
            unused.Remove(bestIndex);
            var mapped = canonical[bestIndex];
            rows.Add(string.Join(",", CsvEscape(atom.Serial), CsvEscape(atom.AtomName), CsvEscape(atom.Element),
                (bestIndex + 1).ToString(CultureInfo.InvariantCulture), CsvEscape(canonicalNames[bestIndex]),
                atom.X.ToString("0.000000", CultureInfo.InvariantCulture), atom.Y.ToString("0.000000", CultureInfo.InvariantCulture), atom.Z.ToString("0.000000", CultureInfo.InvariantCulture),
                mapped.X.ToString("0.000000", CultureInfo.InvariantCulture), mapped.Y.ToString("0.000000", CultureInfo.InvariantCulture), mapped.Z.ToString("0.000000", CultureInfo.InvariantCulture),
                bestDistance.ToString("0.000000", CultureInfo.InvariantCulture)));
        }
        File.WriteAllLines(outputCsv, rows, new UTF8Encoding(false));
    }

    static List<(string Serial, string AtomName, string Element, double X, double Y, double Z)> ReadPdbAtomRecords(string path)
    {
        var result = new List<(string, string, string, double, double, double)>();
        foreach (string line in File.ReadLines(path))
        {
            if (!(line.StartsWith("ATOM  ", StringComparison.OrdinalIgnoreCase) || line.StartsWith("HETATM", StringComparison.OrdinalIgnoreCase)) || line.Length < 54) continue;
            string element = ReadPdbElement(line);
            if (element == "H" || element == "D") continue;
            string serial = line.Length >= 11 ? line.Substring(6, 5).Trim() : "";
            string atomName = line.Length >= 16 ? line.Substring(12, 4).Trim() : "";
            double x = double.Parse(line.Substring(30, 8), CultureInfo.InvariantCulture);
            double y = double.Parse(line.Substring(38, 8), CultureInfo.InvariantCulture);
            double z = double.Parse(line.Substring(46, 8), CultureInfo.InvariantCulture);
            result.Add((serial, atomName, element, x, y, z));
        }
        return result;
    }

    static string ReadPdbElement(string line)
    {
        string element = line.Length >= 78 ? line.Substring(76, 2).Trim().ToUpperInvariant() : "";
        if (element.Length > 0) return element;
        string atomName = line.Length >= 16 ? line.Substring(12, 4).Trim().TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9') : "";
        if (atomName.Length == 0) return "";
        return atomName.Length >= 2 && char.IsLower(atomName[1]) ? atomName[..2].ToUpperInvariant() : atomName[..1].ToUpperInvariant();
    }

    static List<(string Element, double X, double Y, double Z)> ReadSdfAtomRecords(string path)
    {
        string[] lines = File.ReadAllLines(path);
        if (lines.Length < 5) throw new InvalidDataException("SDF is incomplete: " + path);
        int atomCount;
        try { atomCount = int.Parse(lines[3].Substring(0, 3).Trim(), CultureInfo.InvariantCulture); }
        catch
        {
            var countFields = lines[3].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (countFields.Length < 1 || !int.TryParse(countFields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out atomCount))
                throw new InvalidDataException("Could not read SDF atom count: " + path);
        }
        var result = new List<(string, double, double, double)>();
        for (int i = 0; i < atomCount; i++)
        {
            string line = lines[4 + i];
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4) throw new InvalidDataException("Malformed SDF atom line " + (i + 1) + " in " + path);
            double x = double.Parse(fields[0], CultureInfo.InvariantCulture);
            double y = double.Parse(fields[1], CultureInfo.InvariantCulture);
            double z = double.Parse(fields[2], CultureInfo.InvariantCulture);
            string element = fields[3].ToUpperInvariant();
            result.Add((element, x, y, z));
        }
        return result;
    }

    static void EnsureNonEmptyFile(string path, string message)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new InvalidDataException(message + " Expected output: " + path);
    }

    static void BuildPoseOverlayPdb(string preparedProteinPdb, string untouchedNativePdb, string dockedPosePdb, string outputPath, int poseNo)
    {
        if (!File.Exists(preparedProteinPdb)) throw new FileNotFoundException("PDBFixer-prepared protein is required for the pose overlay.", preparedProteinPdb);
        if (!File.Exists(untouchedNativePdb)) throw new FileNotFoundException("Untouched native ligand reference is missing.", untouchedNativePdb);
        if (!File.Exists(dockedPosePdb)) throw new FileNotFoundException("Docked pose PDB is missing.", dockedPosePdb);

        var output = new List<string>
        {
            "REMARK 900 ELB DockTool native-versus-docked pose overlay",
            $"REMARK 900 Pose number: {poseNo}",
            "REMARK 900 Native ligand: original HETATM XYZ fields preserved from input PDB; chain X / residue NAT",
            "REMARK 900 Docked ligand: Vina pose XYZ fields preserved; chain Y / residue DCK",
            "REMARK 900 Native and docked ligand coordinates are NOT translated, rotated or fitted.",
            "REMARK 900 Separate CONECT sections are preserved where present; viewer parses each component as its own model."
        };

        int maxSerial = 0;
        var proteinAtoms = new List<string>();
        foreach (string line in File.ReadLines(preparedProteinPdb))
        {
            string record = line.Length >= 6 ? line[..6].Trim().ToUpperInvariant() : "";
            if (record == "ATOM" || record == "HETATM")
            {
                proteinAtoms.Add(line);
                if (line.Length >= 11 && int.TryParse(line.Substring(6, 5).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int serial))
                    maxSerial = Math.Max(maxSerial, serial);
            }
        }
        output.AddRange(proteinAtoms);

        int nextSerial = maxSerial + 1;
        int nativeAtoms = 0;
        var nativeXYZ = new List<string>();
        var nativeSerialMap = new Dictionary<int, int>();
        var nativeOverlayAtoms = new List<string>();
        foreach (string line in File.ReadLines(untouchedNativePdb))
        {
            if (!IsCoordinateAtomRecord(line)) continue;
            int oldSerial = ParsePdbSerial(line);
            string rewritten = RewriteOverlayLigandRecord(line, nextSerial, "NAT", 'X', 9001);
            nativeSerialMap[oldSerial] = nextSerial;
            nextSerial++;
            nativeOverlayAtoms.Add(rewritten);
            output.Add(rewritten);
            nativeXYZ.Add(line.Substring(30, 24));
            if (!string.Equals(rewritten.Substring(30, 24), line.Substring(30, 24), StringComparison.Ordinal))
                throw new InvalidDataException("The native ligand XYZ fields changed while building the overlay.");
            nativeAtoms++;
        }
        if (nativeAtoms == 0) throw new InvalidDataException("The untouched native reference contains no coordinate atom records.");

        int dockedAtoms = 0;
        var dockedXYZ = new List<string>();
        var dockedSerialMap = new Dictionary<int, int>();
        var dockedOverlayAtoms = new List<string>();
        foreach (string line in File.ReadLines(dockedPosePdb))
        {
            if (!IsCoordinateAtomRecord(line)) continue;
            int oldSerial = ParsePdbSerial(line);
            string rewritten = RewriteOverlayLigandRecord(line, nextSerial, "DCK", 'Y', 9002);
            dockedSerialMap[oldSerial] = nextSerial;
            nextSerial++;
            dockedOverlayAtoms.Add(rewritten);
            output.Add(rewritten);
            dockedXYZ.Add(line.Substring(30, 24));
            if (!string.Equals(rewritten.Substring(30, 24), line.Substring(30, 24), StringComparison.Ordinal))
                throw new InvalidDataException("The docked pose XYZ fields changed while building the overlay.");
            dockedAtoms++;
        }
        if (dockedAtoms == 0) throw new InvalidDataException("The docked pose contains no coordinate atom records.");

        // PDB CONECT entries carry ligand connectivity. Remap their atom serials
        // after rewriting serial numbers, and keep native and docked connectivity
        // records distinct. If a source lacks CONECT, 3Dmol infers bonds within
        // that ligand's isolated model only (never between the two ligands).
        var nativeConect = ReadRemappedConectRecords(untouchedNativePdb, nativeSerialMap);
        var dockedConect = ReadRemappedConectRecords(dockedPosePdb, dockedSerialMap);
        output.AddRange(nativeConect);
        output.AddRange(dockedConect);
        output.Add("TER");
        output.Add("END");
        File.WriteAllLines(outputPath, output, new UTF8Encoding(false));

        // Save separate component files so users can inspect exactly what each
        // viewer model received. These keep the original coordinate columns.
        string stem = Path.Combine(Path.GetDirectoryName(outputPath)!, Path.GetFileNameWithoutExtension(outputPath));
        string proteinPath = stem + "_protein.pdb";
        string nativePath = stem + "_native.pdb";
        string dockedPath = stem + "_docked.pdb";
        File.WriteAllLines(proteinPath, proteinAtoms.Append("END"), new UTF8Encoding(false));
        File.WriteAllLines(nativePath, nativeOverlayAtoms.Concat(nativeConect).Append("END"), new UTF8Encoding(false));
        File.WriteAllLines(dockedPath, dockedOverlayAtoms.Concat(dockedConect).Append("END"), new UTF8Encoding(false));

        // Re-open and verify the coordinate columns are byte-for-byte identical
        // to the native and docked source files. Only serial and visual residue/chain
        // identifiers are changed, never XYZ fields.
        var overlayAtoms = File.ReadLines(outputPath).Where(IsCoordinateAtomRecord).ToList();
        var overlayNativeXYZ = overlayAtoms.Where(l => l.Length > 21 && l[21] == 'X' && l.Length >= 20 && l.Substring(17, 3) == "NAT").Select(l => l.Substring(30, 24)).ToList();
        var overlayDockedXYZ = overlayAtoms.Where(l => l.Length > 21 && l[21] == 'Y' && l.Length >= 20 && l.Substring(17, 3) == "DCK").Select(l => l.Substring(30, 24)).ToList();
        if (!nativeXYZ.SequenceEqual(overlayNativeXYZ) || !dockedXYZ.SequenceEqual(overlayDockedXYZ))
            throw new InvalidDataException("Overlay verification failed: ligand XYZ coordinate fields were not preserved exactly.");

        static int ParsePdbSerial(string line)
        {
            if (line.Length < 11 || !int.TryParse(line.Substring(6, 5).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int serial))
                throw new InvalidDataException("An atom record contains an invalid PDB serial number.");
            return serial;
        }
    }

    static List<string> ReadRemappedConectRecords(string sourcePath, IReadOnlyDictionary<int, int> serialMap)
    {
        var mappedRecords = new List<string>();
        foreach (string line in File.ReadLines(sourcePath))
        {
            if (line.Length < 11 || !line.StartsWith("CONECT", StringComparison.OrdinalIgnoreCase)) continue;
            var sourceSerials = new List<int>();
            for (int pos = 6; pos + 5 <= line.Length; pos += 5)
            {
                string field = line.Substring(pos, 5).Trim();
                if (field.Length == 0) continue;
                if (int.TryParse(field, NumberStyles.Integer, CultureInfo.InvariantCulture, out int serial))
                    sourceSerials.Add(serial);
            }
            if (sourceSerials.Count < 2 || sourceSerials.Any(serial => !serialMap.ContainsKey(serial))) continue;
            mappedRecords.Add("CONECT" + string.Concat(sourceSerials.Select(serial => serialMap[serial].ToString("00000", CultureInfo.InvariantCulture))));
        }
        return mappedRecords;
    }

    static bool IsCoordinateAtomRecord(string line)
    {
        if (line.Length < 54) return false;
        string rec = line[..6].Trim().ToUpperInvariant();
        return (rec == "ATOM" || rec == "HETATM") &&
            double.TryParse(line.Substring(30, 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _) &&
            double.TryParse(line.Substring(38, 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _) &&
            double.TryParse(line.Substring(46, 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    static string RewriteOverlayLigandRecord(string source, int serial, string residueName, char chain, int residueNumber)
    {
        char[] chars = source.PadRight(80).ToCharArray();
        void Put(int start, int length, string value, bool right = false)
        {
            string field = right ? value.PadLeft(length) : value.PadRight(length);
            for (int i = 0; i < length; i++) chars[start + i] = i < field.Length ? field[i] : ' ';
        }
        Put(0, 6, "HETATM");
        Put(6, 5, serial.ToString(CultureInfo.InvariantCulture), true);
        chars[16] = ' '; // selected conformer only; no alternate-location code in overlay
        Put(17, 3, residueName);
        chars[20] = ' ';
        chars[21] = chain;
        Put(22, 4, residueNumber.ToString(CultureInfo.InvariantCulture), true);
        chars[26] = ' ';
        // Columns 31-54 (XYZ) are intentionally not rewritten.
        return new string(chars).TrimEnd();
    }

    static void ExtractNativeHetGroup(string sourcePath, ReceptorHetGroup group, string outputPath)
    {
        var lines = File.ReadAllLines(sourcePath);
        var selectedLineIndexes = new HashSet<int>(group.Atoms.Select(a => a.LineIndex));
        var selectedSerials = new HashSet<int>(group.Atoms.Select(a => a.Serial));
        using var writer = new StreamWriter(outputPath, false, new UTF8Encoding(false));

        // Preserve the exact coordinate/atom-name records for the selected HETATM
        // residue. No hydrogen addition, charge assignment, or minimization occurs
        // in this reference branch.
        foreach (int index in selectedLineIndexes.OrderBy(x => x))
            if (index >= 0 && index < lines.Length)
                writer.WriteLine(lines[index]);

        // Keep only CONECT references whose atoms belong to this ligand, so the
        // reference retains available crystal connectivity without carrying bonds
        // to unrelated cofactors or protein atoms.
        foreach (string raw in lines)
        {
            if (raw.Length < 6 || !raw[..6].Trim().Equals("CONECT", StringComparison.OrdinalIgnoreCase))
                continue;
            var serials = new List<int>();
            for (int pos = 6; pos + 5 <= raw.Length; pos += 5)
                if (int.TryParse(raw.Substring(pos, 5).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int serial))
                    serials.Add(serial);
            if (serials.Count < 2 || !selectedSerials.Contains(serials[0])) continue;
            var retained = serials.Where(selectedSerials.Contains).ToList();
            if (retained.Count < 2) continue;
            writer.Write("CONECT");
            foreach (int serial in retained) writer.Write(serial.ToString("00000", CultureInfo.InvariantCulture));
            writer.WriteLine();
        }
        writer.WriteLine("END");
    }

    static void WriteProteinOnlyPdb(string sourcePath, string outputPath, IReadOnlyList<string> selectedChains)
    {
        string[] waterResidues = { "HOH", "WAT", "DOD", "H2O" };
        var chainSet = new HashSet<string>(selectedChains ?? Array.Empty<string>(), StringComparer.Ordinal);
        if (chainSet.Count == 0)
            throw new InvalidDataException("No protein chains were selected for redocking.");

        string[] lines = File.ReadAllLines(sourcePath);
        var firstModel = GetFirstModelLineIndexes(sourcePath);
        var preferredAltLoc = new Dictionary<string, string>(StringComparer.Ordinal);
        static string ResidueKey(string line)
        {
            string chain = line.Length > 21 ? line.Substring(21, 1) : " ";
            string residue = line.Length >= 27 ? line.Substring(17, 10) : line.Substring(17);
            return chain + "|" + residue;
        }

        // Prefer altLoc A when present; otherwise retain the first alternate
        // conformer found for that residue. Blank-altLoc atoms are shared.
        for (int i = 0; i < lines.Length; i++)
        {
            if (firstModel != null && !firstModel.Contains(i)) continue;
            string raw = lines[i];
            if (!raw.StartsWith("ATOM  ", StringComparison.OrdinalIgnoreCase) || raw.Length < 54) continue;
            string chain = raw.Length > 21 ? raw.Substring(21, 1).Trim() : "";
            if (!chainSet.Contains(chain)) continue;
            string residue = raw.Substring(17, 3).Trim().ToUpperInvariant();
            if (waterResidues.Contains(residue, StringComparer.OrdinalIgnoreCase)) continue;
            string altLoc = raw.Length > 16 ? raw.Substring(16, 1).Trim() : "";
            if (string.IsNullOrWhiteSpace(altLoc)) continue;
            string key = ResidueKey(raw);
            if (!preferredAltLoc.ContainsKey(key) || altLoc.Equals("A", StringComparison.OrdinalIgnoreCase))
                preferredAltLoc[key] = altLoc;
        }

        var output = new List<string>();
        int coordinateCount = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (firstModel != null && !firstModel.Contains(i)) continue;
            string raw = lines[i];
            string record = raw.Length >= 6 ? raw[..6].Trim().ToUpperInvariant() : "";
            if (record == "MODEL" || record == "ENDMDL" || record == "HETATM" || record == "CONECT" || record == "MASTER" || record == "END" || record == "TER")
                continue;
            if (record == "ATOM")
            {
                if (raw.Length < 54) continue;
                string chain = raw.Length > 21 ? raw.Substring(21, 1).Trim() : "";
                if (!chainSet.Contains(chain)) continue;
                string residue = raw.Substring(17, 3).Trim().ToUpperInvariant();
                if (waterResidues.Contains(residue, StringComparer.OrdinalIgnoreCase)) continue;
                string altLoc = raw.Length > 16 ? raw.Substring(16, 1).Trim() : "";
                if (!string.IsNullOrWhiteSpace(altLoc))
                {
                    string key = ResidueKey(raw);
                    if (!preferredAltLoc.TryGetValue(key, out string? chosen) || !altLoc.Equals(chosen, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                output.Add(raw);
                coordinateCount++;
                continue;
            }
            if (record == "HEADER" || record == "TITLE" || record == "COMPND" || record == "SOURCE" ||
                record == "KEYWDS" || record == "EXPDTA" || record == "AUTHOR" || record == "REMARK" ||
                record == "CRYST1" || string.IsNullOrWhiteSpace(record))
                output.Add(raw);
        }
        if (coordinateCount == 0)
            throw new InvalidDataException("No protein ATOM records remained after applying the selected chain filter and removing HETATM/water. Select one or more protein chains present in the PDB.");
        output.Add("END");
        File.WriteAllLines(outputPath, output, new UTF8Encoding(false));
    }

    static List<string> SplitVinaPoseModels(string multiPosePath, string outputFolder)
    {
        var lines = File.ReadAllLines(multiPosePath);
        var results = new List<string>();
        var current = new List<string>();
        bool insideModel = false;
        bool sawModel = false;
        // Vina versions can place Meeko's SMILES/index-map remarks either inside
        // MODEL blocks or in the file header. Preserve header metadata in every
        // split pose so Meeko can restore exact bond orders and atom identities.
        string[] meekoRemarkPrefixes = { "REMARK SMILES", "REMARK INDEX MAP", "REMARK H PARENT" };
        var headerMetadata = lines.Where(l => meekoRemarkPrefixes.Any(prefix => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.Ordinal).ToList();

        void SaveCurrent()
        {
            var clean = current.Where(l =>
                !l.StartsWith("MODEL", StringComparison.OrdinalIgnoreCase) &&
                !l.StartsWith("ENDMDL", StringComparison.OrdinalIgnoreCase)).ToList();
            if (!clean.Any(l => l.StartsWith("ATOM", StringComparison.OrdinalIgnoreCase) || l.StartsWith("HETATM", StringComparison.OrdinalIgnoreCase)))
            {
                current.Clear();
                return;
            }
            var missingMetadata = headerMetadata.Where(metadataLine =>
                !clean.Any(existing => existing.Trim().Equals(metadataLine.Trim(), StringComparison.Ordinal))).ToList();
            if (missingMetadata.Count > 0)
                clean.InsertRange(0, missingMetadata);
            int poseNo = results.Count + 1;
            string path = Path.Combine(outputFolder, $"pose_{poseNo}.pdbqt");
            clean.Add("END");
            File.WriteAllLines(path, clean, new UTF8Encoding(false));
            results.Add(path);
            current.Clear();
        }

        foreach (string line in lines)
        {
            if (line.StartsWith("MODEL", StringComparison.OrdinalIgnoreCase))
            {
                if (insideModel && current.Count > 0) SaveCurrent();
                sawModel = true;
                insideModel = true;
                current.Clear();
                continue;
            }
            if (line.StartsWith("ENDMDL", StringComparison.OrdinalIgnoreCase))
            {
                if (insideModel) SaveCurrent();
                insideModel = false;
                continue;
            }
            if (sawModel)
            {
                if (insideModel) current.Add(line);
            }
            else
            {
                current.Add(line);
            }
        }
        if (current.Count > 0) SaveCurrent();
        return results;
    }

    static double? ReadVinaAffinity(string posePdbqt)
    {
        try
        {
            foreach (string line in File.ReadLines(posePdbqt))
            {
                var match = Regex.Match(line, @"REMARK\s+VINA\s+RESULT:\s*(-?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
                if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    return value;
            }
        }
        catch { }
        return null;
    }

    static string BuildRmsdPythonScript() => @"import csv, json, math, os, sys
from rdkit import Chem
from rdkit.Chem import rdMolAlign, rdFMCS

reference_path = sys.argv[1]
output_path = sys.argv[2]
pose_paths = sys.argv[3:]
MAX_MATCHES = 100000


def load_heavy(path):
    supplier = Chem.SDMolSupplier(path, removeHs=True, sanitize=True)
    mol = next((m for m in supplier if m is not None), None)
    if mol is None:
        raise ValueError('RDKit could not read a valid molecule from ' + path)
    mol = Chem.RemoveHs(mol)
    if mol.GetNumConformers() == 0:
        raise ValueError('No 3D coordinates found in ' + path)
    if any(atom.GetAtomicNum() == 1 for atom in mol.GetAtoms()):
        raise ValueError('Hydrogen atoms remained after heavy-atom filtering in ' + path)
    return mol


def xyz(mol):
    conf = mol.GetConformer()
    return [(conf.GetAtomPosition(i).x, conf.GetAtomPosition(i).y, conf.GetAtomPosition(i).z)
            for i in range(mol.GetNumAtoms())]


def centroid(coords):
    if not coords:
        raise ValueError('Cannot calculate centroid for an empty molecule')
    n = len(coords)
    return [sum(p[k] for p in coords) / n for k in range(3)]


def element_signature(mol):
    return sorted(atom.GetAtomicNum() for atom in mol.GetAtoms())


def build_graph_mappings(reference, pose):
    nref = reference.GetNumAtoms()
    npose = pose.GetNumAtoms()
    if nref != npose:
        raise ValueError('Heavy-atom count mismatch: native=' + str(nref) + ', pose=' + str(npose))
    if element_signature(reference) != element_signature(pose):
        raise ValueError('Heavy-atom element composition mismatch between native and docked pose.')
    if reference.GetNumBonds() != pose.GetNumBonds():
        raise ValueError('Heavy-atom bond-count mismatch: native=' + str(reference.GetNumBonds()) + ', pose=' + str(pose.GetNumBonds()) + '. The PDB-to-SDF bond perception must be corrected before RMSD.')

    # Each tuple returned by pose.GetSubstructMatches(reference) maps reference
    # atom index -> pose atom index. This explicitly handles different atom orders.
    exact = pose.GetSubstructMatches(reference, uniquify=False, useChirality=False, maxMatches=MAX_MATCHES)
    if exact:
        maps = []
        for match in exact:
            pairs = [(int(pose_idx), int(ref_idx)) for ref_idx, pose_idx in enumerate(match)]
            if len(pairs) == nref:
                maps.append(pairs)
        if maps:
            return maps, 'RDKit exact element-and-bond graph isomorphism (atom-order independent)'

    # Fallback for a common PDB/SDF issue: the same ligand graph is inferred
    # with different single/double/aromatic bond typing. Connectivity, element
    # identity, total atom count and total bond count must still match exactly.
    mcs = rdFMCS.FindMCS(
        [reference, pose],
        atomCompare=rdFMCS.AtomCompare.CompareElements,
        bondCompare=rdFMCS.BondCompare.CompareAny,
        ringMatchesRingOnly=True,
        completeRingsOnly=True,
        timeout=10,
    )
    if mcs.numAtoms != nref or mcs.numBonds != reference.GetNumBonds() or mcs.numBonds != pose.GetNumBonds():
        raise ValueError('No complete heavy-atom graph isomorphism exists. Atom order is not the only issue: native and docked connectivity differs. Native atoms/bonds=' + str(nref) + '/' + str(reference.GetNumBonds()) + '; pose atoms/bonds=' + str(npose) + '/' + str(pose.GetNumBonds()) + '; maximum common graph=' + str(mcs.numAtoms) + ' atoms/' + str(mcs.numBonds) + ' bonds.')

    query = Chem.MolFromSmarts(mcs.smartsString)
    if query is None:
        raise ValueError('RDKit could not build the bond-order-relaxed graph query.')
    ref_matches = reference.GetSubstructMatches(query, uniquify=False, useChirality=False, maxMatches=MAX_MATCHES)
    pose_matches = pose.GetSubstructMatches(query, uniquify=False, useChirality=False, maxMatches=MAX_MATCHES)
    total = len(ref_matches) * len(pose_matches)
    if not ref_matches or not pose_matches or total > 1000000:
        raise ValueError('Bond-order-relaxed atom mapping is unavailable or ambiguous beyond the safe limit. Native mappings=' + str(len(ref_matches)) + '; pose mappings=' + str(len(pose_matches)) + '.')

    maps = []
    seen = set()
    for ref_match in ref_matches:
        for pose_match in pose_matches:
            pairs = tuple((int(pose_match[q]), int(ref_match[q])) for q in range(nref))
            if pairs not in seen:
                seen.add(pairs)
                maps.append(list(pairs))
    if not maps:
        raise ValueError('No full heavy-atom mapping could be generated.')
    return maps, 'RDKit connectivity graph isomorphism (bond-order-insensitive fallback; atom-order independent)'


def rmsd_for_mapping(reference_xyz, pose_xyz, pairs):
    n = len(pairs)
    if n == 0:
        raise ValueError('Empty atom mapping')
    sum_squared = 0.0
    for pose_index, reference_index in pairs:
        dx = pose_xyz[pose_index][0] - reference_xyz[reference_index][0]
        dy = pose_xyz[pose_index][1] - reference_xyz[reference_index][1]
        dz = pose_xyz[pose_index][2] - reference_xyz[reference_index][2]
        sum_squared += dx * dx + dy * dy + dz * dz
    return math.sqrt(sum_squared / n)


reference = load_heavy(reference_path)
reference_count = reference.GetNumAtoms()
reference_xyz = xyz(reference)
reference_centroid = centroid(reference_xyz)
mapping_dir = os.path.join(os.path.dirname(output_path), 'atom_mappings')
os.makedirs(mapping_dir, exist_ok=True)
results = []

for pose_path in pose_paths:
    base = os.path.basename(pose_path)
    import re
    match = re.search(r'pose_(\d+)', base, re.IGNORECASE)
    pose_no = int(match.group(1)) if match else len(results) + 1
    mapping_file = os.path.join(mapping_dir, 'pose_' + str(pose_no) + '_atom_mapping.csv')
    entry = {
        'pose': pose_path,
        'heavy_atom_count': None,
        'rmsd_angstrom': None,
        'centroid_distance_angstrom': None,
        'mapping_count': 0,
        'mapping_method': None,
        'mapping_file': None,
        'error': None,
    }
    try:
        pose = load_heavy(pose_path)
        entry['heavy_atom_count'] = pose.GetNumAtoms()
        pose_xyz = xyz(pose)
        pose_centroid = centroid(pose_xyz)
        entry['centroid_distance_angstrom'] = math.sqrt(sum((pose_centroid[k] - reference_centroid[k]) ** 2 for k in range(3)))

        mappings, mapping_method = build_graph_mappings(reference, pose)
        scored = [(rmsd_for_mapping(reference_xyz, pose_xyz, mapping), mapping) for mapping in mappings]
        best_rmsd, best_pairs = min(scored, key=lambda item: item[0])

        # Validate the manually evaluated standard formula with RDKit CalcRMS,
        # which is designed for in-place docking-pose vs crystal-ligand RMSD.
        # The explicit atom map prevents any dependence on input atom order.
        rdkit_value = rdMolAlign.CalcRMS(pose, reference, map=[best_pairs], maxMatches=MAX_MATCHES)
        if not math.isfinite(best_rmsd) or not math.isfinite(rdkit_value):
            raise ValueError('RMSD calculation produced a non-finite value')
        if abs(float(rdkit_value) - float(best_rmsd)) > 1e-5:
            raise ValueError('RDKit CalcRMS cross-check does not agree with explicit heavy-atom formula: manual=' + str(best_rmsd) + '; RDKit=' + str(rdkit_value))

        entry['rmsd_angstrom'] = float(best_rmsd)
        entry['mapping_count'] = len(mappings)
        entry['mapping_method'] = mapping_method
        entry['mapping_file'] = mapping_file
        with open(mapping_file, 'w', newline='', encoding='utf-8') as handle:
            writer = csv.writer(handle)
            writer.writerow([
                'NativeCanonicalSDFAtomIndex_1based', 'PoseCanonicalSDFAtomIndex_1based',
                'NativeElement', 'PoseElement', 'NativeX_A', 'NativeY_A', 'NativeZ_A',
                'PoseX_A', 'PoseY_A', 'PoseZ_A', 'PairDistance_A'
            ])
            for pose_index, reference_index in best_pairs:
                ref_atom = reference.GetAtomWithIdx(reference_index)
                pose_atom = pose.GetAtomWithIdx(pose_index)
                a = reference_xyz[reference_index]
                b = pose_xyz[pose_index]
                distance = math.sqrt(sum((a[k] - b[k]) ** 2 for k in range(3)))
                writer.writerow([
                    reference_index + 1, pose_index + 1,
                    ref_atom.GetSymbol(), pose_atom.GetSymbol(),
                    '%.6f' % a[0], '%.6f' % a[1], '%.6f' % a[2],
                    '%.6f' % b[0], '%.6f' % b[1], '%.6f' % b[2],
                    '%.6f' % distance
                ])
    except Exception as exc:
        entry['error'] = str(exc)
    results.append(entry)

with open(output_path, 'w', encoding='utf-8') as handle:
    json.dump({
        'native_heavy_atom_count': reference_count,
        'native_centroid': reference_centroid,
        'rmsd_formula': 'sqrt(sum_i(||r_pose,map(i)-r_native,i||^2)/N_heavy)',
        'atom_mapping': 'Complete heavy-atom graph isomorphism; all symmetry-equivalent mappings are tested and the minimum no-fit RMSD is selected.',
        'coordinate_comparison': 'Original shared protein XYZ frame; no centering, translation, rotation, Kabsch fit or coordinate superposition.',
        'results': results,
    }, handle, indent=2)
";

    static List<DockingValidationRmsdResult> ReadRmsdResults(string jsonPath, Dictionary<int, double?> affinities)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var root = document.RootElement;
        int nativeCount = root.TryGetProperty("native_heavy_atom_count", out var nativeElement) ? nativeElement.GetInt32() : 0;
        var output = new List<DockingValidationRmsdResult>();
        foreach (var item in root.GetProperty("results").EnumerateArray())
        {
            string posePath = item.GetProperty("pose").GetString() ?? "";
            var match = Regex.Match(Path.GetFileNameWithoutExtension(posePath), @"pose_(\d+)_canon", RegexOptions.IgnoreCase);
            if (!match.Success) match = Regex.Match(Path.GetFileNameWithoutExtension(posePath), @"pose_(\d+)", RegexOptions.IgnoreCase);
            int poseNo = match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : output.Count + 1;
            int atoms = item.TryGetProperty("heavy_atom_count", out var atomElement) && atomElement.ValueKind == JsonValueKind.Number
                ? atomElement.GetInt32() : nativeCount;
            double? rmsd = item.TryGetProperty("rmsd_angstrom", out var rmsdElement) && rmsdElement.ValueKind == JsonValueKind.Number
                ? rmsdElement.GetDouble() : null;
            string error = item.TryGetProperty("error", out var errorElement) && errorElement.ValueKind == JsonValueKind.String
                ? errorElement.GetString() ?? "" : "";
            double? centroidDistance = item.TryGetProperty("centroid_distance_angstrom", out var centroidElement) && centroidElement.ValueKind == JsonValueKind.Number
                ? centroidElement.GetDouble() : null;
            int mappingCount = item.TryGetProperty("mapping_count", out var mappingCountElement) && mappingCountElement.ValueKind == JsonValueKind.Number
                ? mappingCountElement.GetInt32() : 0;
            string mappingMethod = item.TryGetProperty("mapping_method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String
                ? methodElement.GetString() ?? "" : "";
            string mappingFile = item.TryGetProperty("mapping_file", out var mappingFileElement) && mappingFileElement.ValueKind == JsonValueKind.String
                ? mappingFileElement.GetString() ?? "" : "";
            string status = rmsd is double value && value <= 2.0 ? "≤ 2.0 Å" : rmsd is double ? "> 2.0 Å" : "NOT CALCULATED";
            if (!string.IsNullOrWhiteSpace(error)) status = "ERROR";
            output.Add(new DockingValidationRmsdResult(
                poseNo,
                affinities.TryGetValue(poseNo, out var score) ? score : null,
                atoms,
                rmsd,
                centroidDistance,
                mappingCount,
                mappingMethod,
                mappingFile,
                status,
                error));
        }
        return output.OrderBy(x => x.PoseNumber).ToList();
    }

    static string BuildRmsdCsv(IEnumerable<DockingValidationRmsdResult> results)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Pose,VinaAffinity_kcal_per_mol,HeavyAtomCount,SymmetryCorrectedNoFitHeavyAtomRMSD_Angstrom,CentroidDisplacement_Angstrom,GraphMappingCount,MappingMethod,AtomMappingCSV,PoseThresholdResult,Error");
        foreach (var row in results.OrderBy(x => x.PoseNumber))
        {
            sb.Append(row.PoseNumber.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(row.VinaAffinity?.ToString("0.000", CultureInfo.InvariantCulture) ?? "").Append(',')
                .Append(row.HeavyAtomCount.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(row.RmsdAngstrom?.ToString("0.000", CultureInfo.InvariantCulture) ?? "").Append(',')
                .Append(row.CentroidDistanceAngstrom?.ToString("0.000", CultureInfo.InvariantCulture) ?? "").Append(',')
                .Append(row.MappingCount.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(CsvEscape(row.MappingMethod)).Append(',')
                .Append(CsvEscape(row.MappingFile)).Append(',')
                .Append(CsvEscape(row.Status)).Append(',')
                .Append(CsvEscape(row.Error)).AppendLine();
        }
        return sb.ToString();
    }

    static string BuildRmsdReport(string pdbId, ReceptorHetGroup group, List<DockingValidationRmsdResult> results, bool passed)
    {
        var topPose = results.FirstOrDefault(r => r.PoseNumber == 1);
        var sb = new StringBuilder();
        sb.AppendLine("ELB DockTool — Redocking Validation Report");
        sb.AppendLine("==========================================");
        sb.AppendLine($"PDB / structure: {pdbId}");
        sb.AppendLine($"Native ligand: {group.DisplayName}");
        sb.AppendLine($"Residue key: {group.ResidueKey}");
        sb.AppendLine($"Run date: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("Reference: untouched extracted co-crystal HETATM ligand.");
        sb.AppendLine("Atoms: heavy atoms only; all hydrogen atoms are removed before matching and RMSD calculation.");
        sb.AppendLine("Atom correspondence: explicit RDKit molecular-graph isomorphism; all symmetry-equivalent full heavy-atom mappings are evaluated. Input atom order and PDB atom names are not assumed to match.");
        sb.AppendLine("Formula: RMSD = sqrt[(1/N_heavy) * Σ_i || r_pose,π(i) - r_native,i ||²], where π is the best valid graph/symmetry atom mapping.");
        sb.AppendLine("Coordinate fitting: none. Coordinates are compared in the original shared protein frame; no centering, translation, rotation, Kabsch fitting or superposition is performed.");
        sb.AppendLine("RDKit CalcRMS is used as an independent check of the explicitly mapped no-fit heavy-atom formula.");
        sb.AppendLine("The native ligand was canonicalized once from the untouched extracted PDB; its original-to-canonical atom map is retained. Docked poses are reconstructed with Meeko from Vina PDBQT REMARK SMILES/index-map metadata before canonicalization, preventing bond-order guesses from PDBQT. Canonical PDB atom names are stable element-based labels derived from canonical atom order; the raw native PDB names remain unchanged in the original reference file.");
        sb.AppendLine("SDF is retained only as the internal chemistry-preserving representation required for bond orders, Meeko preparation/export and graph-based RMSD. PDB files are the human-inspection copies; no repeated PDB/SDF round-trips are used.");
        sb.AppendLine("Pass rule: RMSD of top-ranked Vina pose (pose 1) <= 2.0 Å.");
        sb.AppendLine();
        sb.AppendLine($"Overall result: {(passed ? "PASSED" : "FAILED")}");
        sb.AppendLine($"Top-ranked pose heavy-atom RMSD: {topPose?.RmsdAngstrom?.ToString("0.000", CultureInfo.InvariantCulture) ?? "not calculated"} Å");
        sb.AppendLine();
        sb.AppendLine("Pose\tVina affinity (kcal/mol)\tHeavy atoms\tSymmetry-corrected no-fit RMSD (Å)\tCentroid displacement (Å)\tGraph mappings tested\tMapping method\tPose threshold\tError");
        foreach (var row in results)
            sb.AppendLine($"{row.PoseNumber}\t{row.VinaAffinity?.ToString("0.000", CultureInfo.InvariantCulture) ?? "—"}\t{row.HeavyAtomCount}\t{row.RmsdAngstrom?.ToString("0.000", CultureInfo.InvariantCulture) ?? "—"}\t{row.CentroidDistanceAngstrom?.ToString("0.000", CultureInfo.InvariantCulture) ?? "—"}\t{row.MappingCount}\t{row.MappingMethod}\t{row.Status}\t{row.Error}");
        return sb.ToString();
    }

    static string CsvEscape(string value)
    {
        value ??= "";
        return value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    void OpenValidationArtifact(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Directory.Exists(path))
            {
                OpenFolder(path);
                return;
            }
            if (!File.Exists(path))
            {
                MessageBox.Show(this, "The validation output is not available yet:\n" + path, "Validation Output",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string ext = Path.GetExtension(path);
            if (ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ent", StringComparison.OrdinalIgnoreCase))
            {
                var viewer = new ReceptorInspectionWebForm(path)
                {
                    Text = "ELB DockTool — Validation Structure: " + Path.GetFileName(path)
                };
                viewer.Show(this);
                viewer.BringToFront();
                return;
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not open this validation output.\n\n" + ex.Message,
                "Validation Output", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}

public sealed record DockingValidationRmsdResult(
    int PoseNumber,
    double? VinaAffinity,
    int HeavyAtomCount,
    double? RmsdAngstrom,
    double? CentroidDistanceAngstrom,
    int MappingCount,
    string MappingMethod,
    string MappingFile,
    string Status,
    string Error);

internal sealed class ValidationChainOption
{
    public string ChainId { get; }
    public int ResidueCount { get; }
    public ValidationChainOption(string chainId, int residueCount)
    {
        ChainId = chainId ?? "";
        ResidueCount = residueCount;
    }
    public override string ToString() => $"Chain { (string.IsNullOrWhiteSpace(ChainId) ? "(blank)" : ChainId) }  —  {ResidueCount} residue(s)";
}

internal sealed class NativeLigandSelectionForm : Form
{
    readonly ListBox groups = new();
    readonly TextBox details = new();
    readonly CheckedListBox chains = new();
    public ReceptorHetGroup? SelectedGroup => groups.SelectedItem as ReceptorHetGroup;
    public IReadOnlyList<string> SelectedProteinChains => chains.CheckedItems
        .Cast<ValidationChainOption>().Select(x => x.ChainId).ToList();

    public NativeLigandSelectionForm(IReadOnlyList<ReceptorHetGroup> availableGroups, IReadOnlyList<ValidationChainOption> availableChains)
    {
        Text = "Select Native Ligand and Protein Chains";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(760, 625);
        BackColor = Color.White;
        Font = new Font("Segoe UI", 9.5F);

        var heading = new Label
        {
            Text = "1. Select the native co-crystallized ligand",
            Location = new Point(22, 18),
            Size = new Size(710, 28),
            Font = new Font("Segoe UI", 13F, FontStyle.Bold),
            ForeColor = Color.FromArgb(25, 28, 35)
        };
        var hint = new Label
        {
            Text = "Choose the exact HETATM ligand to redock. Do not select water, ions, buffer molecules or unrelated cofactors unless one is the validation ligand.",
            Location = new Point(22, 52),
            Size = new Size(710, 42),
            ForeColor = Color.FromArgb(90, 96, 108)
        };
        groups.Location = new Point(22, 98);
        groups.Size = new Size(710, 132);
        groups.Font = new Font("Segoe UI", 10F);
        groups.DisplayMember = nameof(ReceptorHetGroup.DisplayName);
        groups.Items.AddRange(availableGroups.Cast<object>().ToArray());
        groups.SelectedIndex = -1;
        groups.SelectedIndexChanged += (_, _) => UpdateDetails();
        details.Location = new Point(22, 237);
        details.Size = new Size(710, 58);
        details.ReadOnly = true;
        details.Multiline = true;
        details.BackColor = Color.FromArgb(248, 249, 252);
        details.ForeColor = Color.FromArgb(45, 50, 60);
        details.BorderStyle = BorderStyle.FixedSingle;
        details.Text = "No native ligand selected.";

        var chainHeading = new Label
        {
            Text = "2. Select which protein chains to include in the redocking receptor",
            Location = new Point(22, 311),
            Size = new Size(710, 25),
            Font = new Font("Segoe UI", 11F, FontStyle.Bold),
            ForeColor = Color.FromArgb(25, 28, 35)
        };
        var chainHint = new Label
        {
            Text = "All detected protein chains are selected by default. Untick chains you do not want included. The selected chains are filtered before PDBFixer and Meeko.",
            Location = new Point(22, 340),
            Size = new Size(710, 38),
            ForeColor = Color.FromArgb(90, 96, 108)
        };
        chains.Location = new Point(22, 382);
        chains.Size = new Size(710, 145);
        chains.CheckOnClick = true;
        chains.Font = new Font("Segoe UI", 10F);
        chains.Items.AddRange(availableChains.Cast<object>().ToArray());
        for (int i = 0; i < chains.Items.Count; i++) chains.SetItemChecked(i, true);

        var selected = new Label
        {
            Text = $"{availableChains.Count} protein chain(s) detected — all selected by default",
            Location = new Point(335, 541), Size = new Size(390, 22),
            ForeColor = Color.FromArgb(80, 85, 95), TextAlign = ContentAlignment.MiddleRight
        };
        var all = new Button { Text = "SELECT ALL CHAINS", Location = new Point(22, 536), Size = new Size(145, 31), BackColor = Color.FromArgb(238, 239, 246), FlatStyle = FlatStyle.Flat };
        all.Click += (_, _) => { for (int i = 0; i < chains.Items.Count; i++) chains.SetItemChecked(i, true); };
        var none = new Button { Text = "CLEAR SELECTION", Location = new Point(175, 536), Size = new Size(145, 31), BackColor = Color.FromArgb(238, 239, 246), FlatStyle = FlatStyle.Flat };
        none.Click += (_, _) => { for (int i = 0; i < chains.Items.Count; i++) chains.SetItemChecked(i, false); };
        chains.ItemCheck += (_, e) =>
        {
            BeginInvoke(new Action(() => selected.Text = $"{chains.CheckedItems.Count} of {availableChains.Count} protein chain(s) selected"));
        };

        var cancel = new Button { Text = "CANCEL", Location = new Point(502, 578), Size = new Size(105, 34), DialogResult = DialogResult.Cancel, BackColor = Color.FromArgb(238, 239, 246), FlatStyle = FlatStyle.Flat };
        var ok = new Button { Text = "START VALIDATION", Location = new Point(615, 578), Size = new Size(117, 34), BackColor = Color.FromArgb(145, 74, 255), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        ok.Click += (_, _) =>
        {
            if (SelectedGroup == null)
            {
                MessageBox.Show(this, "Select exactly one native HETATM group first.", "Native Ligand Required",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (SelectedProteinChains.Count == 0)
            {
                MessageBox.Show(this, "Select at least one protein chain to include in the redocking receptor.", "Protein Chain Required",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };
        AcceptButton = ok;
        CancelButton = cancel;
        Controls.AddRange(new Control[] { heading, hint, groups, details, chainHeading, chainHint, chains, all, none, selected, cancel, ok });
    }

    void UpdateDetails()
    {
        if (SelectedGroup == null)
        {
            details.Text = "No native ligand selected.";
            return;
        }
        var atoms = SelectedGroup.Atoms;
        double x = atoms.Average(a => a.X), y = atoms.Average(a => a.Y), z = atoms.Average(a => a.Z);
        details.Text = $"Residue: {atoms[0].ResidueName} {atoms[0].ResidueNumber}    Chain: {(string.IsNullOrWhiteSpace(atoms[0].Chain) ? "(blank)" : atoms[0].Chain)}    Atom records: {atoms.Count}{Environment.NewLine}" +
            $"Centroid: X {x:0.000}, Y {y:0.000}, Z {z:0.000} Å. The untouched coordinates of this ligand will be the RMSD reference.";
    }
}

internal sealed class DockingValidationProgressForm : Form
{
    static readonly string[] StepNames =
    {
        "00  Input PDB", "01  Native ligand reference", "02  Protein chain filtering",
        "03  PDBFixer (missing atoms + pH 7.4 hydrogens)", "04  Meeko receptor preparation / bad-residue retry",
        "05  Ligand preparation", "06  Grid configuration", "07  AutoDock Vina",
        "08  Meeko pose export", "09  Apply native canonical atom order", "10  Native-versus-pose overlays", "11  Heavy-atom RMSD"
    };

    readonly Label[] stepLabels = new Label[12];
    readonly Button[] eyeButtons = new Button[12];
    readonly Action?[] eyeActions = new Action?[12];
    Action<int>? poseOverlayAction;
    Action<int>? atomMappingAction;
    readonly Label currentStatus = new();
    readonly Label finalStatus = new();
    readonly ProgressBar progressBar = new();
    readonly DataGridView rmsdGrid = new();
    readonly Button cancelClose = new();
    readonly Button openFolderButton = new();
    readonly ToolTip toolTips = new();
    readonly Action cancelAction;
    readonly string[] stepState = new string[12];
    bool finished;
    int completedCount;
    string outputFolder = "";

    public DockingValidationProgressForm(Action cancelAction)
    {
        this.cancelAction = cancelAction;
        Text = "ELB DockTool — Redocking Validation Monitor";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = true;
        MaximizeBox = true;
        MinimumSize = new Size(980, 860);
        ClientSize = new Size(940, 820);
        BackColor = Color.White;
        Font = new Font("Segoe UI", 9F);

        var title = new Label
        {
            Text = "REDOCKING VALIDATION",
            Location = new Point(22, 16),
            Size = new Size(560, 28),
            Font = new Font("Segoe UI", 15F, FontStyle.Bold),
            ForeColor = Color.FromArgb(45, 35, 70)
        };
        openFolderButton.Text = "OPEN RUN FOLDER";
        openFolderButton.Location = new Point(755, 13);
        openFolderButton.Size = new Size(145, 30);
        openFolderButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        openFolderButton.Enabled = false;
        openFolderButton.FlatStyle = FlatStyle.Flat;
        openFolderButton.BackColor = Color.FromArgb(238, 239, 246);
        openFolderButton.ForeColor = Color.FromArgb(55, 48, 75);
        openFolderButton.Click += (_, _) =>
        {
            try
            {
                if (Directory.Exists(outputFolder))
                    Process.Start(new ProcessStartInfo(outputFolder) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not open the validation run folder.\n\n" + ex.Message,
                    "Validation Output", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };

        currentStatus.Location = new Point(24, 48);
        currentStatus.Size = new Size(875, 24);
        currentStatus.Text = "Preparing validation workflow…";
        currentStatus.ForeColor = Color.FromArgb(90, 96, 108);
        progressBar.Location = new Point(24, 78);
        progressBar.Size = new Size(875, 18);
        progressBar.Minimum = 0;
        progressBar.Maximum = StepNames.Length;
        progressBar.Value = 0;

        var stepPanel = new Panel
        {
            Location = new Point(22, 110),
            Size = new Size(877, 370),
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(248, 249, 252),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        for (int i = 0; i < StepNames.Length; i++)
        {
            int y = 7 + i * 30;
            stepLabels[i] = new Label
            {
                Text = "○  " + StepNames[i] + " — WAITING",
                Location = new Point(12, y),
                Size = new Size(770, 25),
                Font = new Font("Segoe UI", 8.8F),
                ForeColor = Color.FromArgb(115, 120, 130),
                AutoEllipsis = true
            };
            eyeButtons[i] = new Button
            {
                Text = "◉",
                Location = new Point(800, y - 1),
                Size = new Size(54, 25),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(232, 234, 240),
                ForeColor = Color.FromArgb(95, 100, 110),
                Enabled = false,
                Tag = i,
                Font = new Font("Segoe UI Symbol", 10F)
            };
            eyeButtons[i].FlatAppearance.BorderColor = Color.FromArgb(205, 208, 216);
            eyeButtons[i].Click += (sender, args) =>
            {
                int index = sender is Button source ? (int)source.Tag! : -1;
                if (index < 0 || index >= eyeActions.Length) return;
                try { eyeActions[index]?.Invoke(); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "Open Validation Output", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            toolTips.SetToolTip(eyeButtons[i], "View or open this step's saved output");
            stepPanel.Controls.Add(stepLabels[i]);
            stepPanel.Controls.Add(eyeButtons[i]);
            stepState[i] = "WAITING";
        }

        var resultsTitle = new Label
        {
            Text = "HEAVY-ATOM RMSD RESULTS",
            Location = new Point(24, 486),
            Size = new Size(500, 24),
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            ForeColor = Color.FromArgb(45, 35, 70)
        };
        rmsdGrid.Location = new Point(22, 512);
        rmsdGrid.Size = new Size(877, 245);
        rmsdGrid.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        rmsdGrid.AllowUserToAddRows = false;
        rmsdGrid.AllowUserToDeleteRows = false;
        rmsdGrid.ReadOnly = true;
        rmsdGrid.RowHeadersVisible = false;
        rmsdGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        rmsdGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        rmsdGrid.BackgroundColor = Color.White;
        rmsdGrid.BorderStyle = BorderStyle.FixedSingle;
        rmsdGrid.Columns.Add("Pose", "Pose");
        rmsdGrid.Columns.Add("Affinity", "Vina affinity (kcal/mol)");
        rmsdGrid.Columns.Add("Atoms", "Heavy atoms");
        rmsdGrid.Columns.Add("RMSD", "RMSD (Å)");
        rmsdGrid.Columns.Add("Centroid", "Centroid Δ (Å)");
        rmsdGrid.Columns.Add("Mappings", "Mappings");
        rmsdGrid.Columns.Add("Status", "Pose result");
        rmsdGrid.Columns.Add("Error", "Error / note");
        var mappingColumn = new DataGridViewButtonColumn
        {
            Name = "Mapping",
            HeaderText = "Atom map",
            Text = "CSV",
            UseColumnTextForButtonValue = true,
            FlatStyle = FlatStyle.Flat
        };
        rmsdGrid.Columns.Add(mappingColumn);
        mappingColumn.FillWeight = 45;
        var overlayColumn = new DataGridViewButtonColumn
        {
            Name = "Overlay",
            HeaderText = "View overlay",
            Text = "◉",
            UseColumnTextForButtonValue = false,
            FlatStyle = FlatStyle.Flat
        };
        rmsdGrid.Columns.Add(overlayColumn);
        overlayColumn.FillWeight = 55;
        rmsdGrid.Columns[0].FillWeight = 42;
        rmsdGrid.Columns[1].FillWeight = 85;
        rmsdGrid.Columns[2].FillWeight = 55;
        rmsdGrid.Columns[3].FillWeight = 65;
        rmsdGrid.Columns[4].FillWeight = 65;
        rmsdGrid.Columns[5].FillWeight = 60;
        rmsdGrid.Columns[6].FillWeight = 65;
        rmsdGrid.Columns[7].FillWeight = 130;
        rmsdGrid.CellToolTipTextNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            if (rmsdGrid.Columns[e.ColumnIndex].Name == "Mappings")
            {
                e.ToolTipText = "Number of atom-graph/symmetry mappings evaluated. See 08_rmsd\\atom_mappings for the best atom-by-atom correspondence.";
            }
        };
        rmsdGrid.CellContentClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            if (!int.TryParse(Convert.ToString(rmsdGrid.Rows[e.RowIndex].Cells[0].Value)?.Replace("Pose", "").Trim(), out int poseNo)) return;
            string columnName = rmsdGrid.Columns[e.ColumnIndex].Name;
            if (columnName == "Overlay") poseOverlayAction?.Invoke(poseNo);
            else if (columnName == "Mapping") atomMappingAction?.Invoke(poseNo);
        };

        finalStatus.Location = new Point(24, 766);
        finalStatus.Size = new Size(720, 30);
        finalStatus.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
        finalStatus.ForeColor = Color.FromArgb(90, 96, 108);
        finalStatus.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        finalStatus.Text = "Waiting for workflow results…";
        cancelClose.Text = "CANCEL";
        cancelClose.Location = new Point(790, 763);
        cancelClose.Size = new Size(110, 34);
        cancelClose.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        cancelClose.FlatStyle = FlatStyle.Flat;
        cancelClose.BackColor = Color.FromArgb(238, 239, 246);
        cancelClose.Click += (_, _) =>
        {
            if (finished) Close();
            else RequestCancel();
        };

        Controls.AddRange(new Control[] { title, openFolderButton, currentStatus, progressBar, stepPanel, resultsTitle, rmsdGrid, finalStatus, cancelClose });
        FormClosing += (_, _) => { if (!finished) RequestCancel(); };
    }

    public void SetOutputFolder(string folder)
    {
        outputFolder = folder;
        openFolderButton.Enabled = Directory.Exists(outputFolder);
        toolTips.SetToolTip(openFolderButton, outputFolder);
        toolTips.SetToolTip(finalStatus, outputFolder);
    }

    public void SetCurrent(string message)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => SetCurrent(message))); return; }
        currentStatus.Text = message;
    }

    public void SetStepRunning(int index, string message)
    {
        if (IsDisposed || index < 0 || index >= stepLabels.Length) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => SetStepRunning(index, message))); return; }
        stepState[index] = "RUNNING";
        stepLabels[index].Text = "◌  " + StepNames[index] + " — RUNNING: " + message;
        stepLabels[index].ForeColor = Color.FromArgb(185, 125, 20);
        finalStatus.Text = message;
        finalStatus.ForeColor = Color.FromArgb(185, 125, 20);
    }

    public void SetStepComplete(int index, string message, Action? openAction)
    {
        if (IsDisposed || index < 0 || index >= stepLabels.Length) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => SetStepComplete(index, message, openAction))); return; }
        bool wasComplete = stepState[index] == "COMPLETE";
        stepState[index] = "COMPLETE";
        stepLabels[index].Text = "✓  " + StepNames[index] + " — COMPLETED: " + message;
        stepLabels[index].ForeColor = Color.FromArgb(30, 150, 95);
        eyeActions[index] = openAction;
        eyeButtons[index].Enabled = openAction != null;
        eyeButtons[index].BackColor = Color.FromArgb(218, 248, 234);
        eyeButtons[index].ForeColor = Color.FromArgb(20, 125, 78);
        if (!wasComplete) completedCount++;
        progressBar.Value = Math.Min(progressBar.Maximum, completedCount);
        currentStatus.Text = "Completed " + completedCount + " of " + StepNames.Length + " workflow steps.";
    }

    public void SetStepFailed(int index, string message, Action? openAction = null)
    {
        if (IsDisposed || index < 0 || index >= stepLabels.Length) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => SetStepFailed(index, message, openAction))); return; }
        stepState[index] = "FAILED";
        stepLabels[index].Text = "✗  " + StepNames[index] + " — FAILED: " + message;
        stepLabels[index].ForeColor = Color.FromArgb(205, 55, 70);
        stepLabels[index].AutoEllipsis = true;
        toolTips.SetToolTip(stepLabels[index], message);
        eyeActions[index] = openAction;
        eyeButtons[index].Enabled = openAction != null;
        eyeButtons[index].BackColor = Color.FromArgb(252, 230, 232);
        eyeButtons[index].ForeColor = Color.FromArgb(170, 45, 55);
        finalStatus.Text = "Stopped at " + StepNames[index] + ". Intermediate files remain saved.";
        finalStatus.ForeColor = Color.FromArgb(205, 55, 70);
    }

    public void SetPoseOverlayAction(Action<int> action)
    {
        poseOverlayAction = action;
    }

    public void SetAtomMappingAction(Action<int> action)
    {
        atomMappingAction = action;
    }

    public void SetRmsdResults(IEnumerable<DockingValidationRmsdResult> results, IReadOnlyCollection<int>? overlayPoseNumbers = null)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => SetRmsdResults(results.ToList(), overlayPoseNumbers))); return; }
        rmsdGrid.Rows.Clear();
        foreach (var row in results.OrderBy(x => x.PoseNumber))
        {
            int index = rmsdGrid.Rows.Add(
                "Pose " + row.PoseNumber,
                row.VinaAffinity?.ToString("0.000", CultureInfo.InvariantCulture) ?? "—",
                row.HeavyAtomCount.ToString(CultureInfo.InvariantCulture),
                row.RmsdAngstrom?.ToString("0.000", CultureInfo.InvariantCulture) ?? "—",
                row.CentroidDistanceAngstrom?.ToString("0.000", CultureInfo.InvariantCulture) ?? "—",
                row.MappingCount.ToString(CultureInfo.InvariantCulture),
                row.Status,
                string.IsNullOrWhiteSpace(row.Error) ? row.MappingMethod : row.Error,
                File.Exists(row.MappingFile) ? "CSV" : "—",
                overlayPoseNumbers != null && overlayPoseNumbers.Contains(row.PoseNumber) ? "◉" : "—");
            if (!File.Exists(row.MappingFile))
            {
                rmsdGrid.Rows[index].Cells["Mapping"].ReadOnly = true;
                rmsdGrid.Rows[index].Cells["Mapping"].Style.ForeColor = Color.FromArgb(150, 150, 150);
            }
            if (overlayPoseNumbers == null || !overlayPoseNumbers.Contains(row.PoseNumber))
            {
                rmsdGrid.Rows[index].Cells["Overlay"].ReadOnly = true;
                rmsdGrid.Rows[index].Cells["Overlay"].Style.ForeColor = Color.FromArgb(150, 150, 150);
            }
            if (row.RmsdAngstrom is double rmsd && rmsd <= 2.0)
                rmsdGrid.Rows[index].DefaultCellStyle.ForeColor = Color.FromArgb(25, 135, 85);
            else
                rmsdGrid.Rows[index].DefaultCellStyle.ForeColor = row.RmsdAngstrom.HasValue ? Color.FromArgb(190, 55, 65) : Color.FromArgb(110, 110, 110);
        }
    }

    public void Finish(string message, bool passed)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => Finish(message, passed))); return; }
        finished = true;
        finalStatus.Text = message;
        finalStatus.ForeColor = passed ? Color.FromArgb(25, 145, 90) : Color.FromArgb(200, 50, 65);
        currentStatus.Text = passed ? "All validation steps completed." : "Validation workflow finished with a failed / cancelled outcome.";
        cancelClose.Text = "CLOSE";
        cancelClose.BackColor = passed ? Color.FromArgb(218, 248, 234) : Color.FromArgb(252, 230, 232);
    }

    public void RequestCancel()
    {
        if (finished) return;
        cancelClose.Enabled = false;
        currentStatus.Text = "Cancellation requested. Waiting for the active process to stop…";
        try { cancelAction(); } catch { }
    }
}
