using System.Text.RegularExpressions;

namespace ELB_DockTool;

/// <summary>
/// Fast local scientific definitions. These are intentionally short and are used
/// before any network provider for common CADD/scientific concepts.
/// </summary>
public static class JarvisScientificKnowledge
{
    static readonly Dictionary<string, string> Definitions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["molecular docking"] = "Molecular docking predicts how a ligand may bind to a receptor and ranks possible binding poses with a scoring function.",
        ["molecular docking methods"] = "Common docking approaches include rigid-receptor, flexible-ligand, semi-flexible, covalent, and ensemble docking. Different methods allow different amounts of molecular flexibility.",
        ["autodock vina"] = "AutoDock Vina is a molecular-docking program that searches ligand poses and ranks them with a scoring function; it is widely used for docking and virtual screening.",
        ["pdb"] = "PDB (Protein Data Bank) is a database and file format used for experimentally determined three-dimensional biological structures.",
        ["pdbqt"] = "PDBQT is a docking-oriented molecular structure format that stores coordinates together with atom types and partial charges used by tools such as AutoDock Vina.",
        ["smiles"] = "SMILES (Simplified Molecular Input Line Entry System) is a text notation for representing molecular structures using atoms, bonds, branches, rings, and stereochemistry.",
        ["docking score"] = "A docking score is a numerical value used to rank predicted ligand poses. With AutoDock Vina, more negative scores generally indicate more favorable predicted binding than less negative scores.",
        ["binding affinity"] = "Binding affinity describes how strongly a ligand and receptor tend to associate. A higher affinity generally corresponds to a lower dissociation constant (Kd).",
        ["ligand"] = "A ligand is a molecule that binds to a receptor, protein, enzyme, or other molecular target.",
        ["receptor"] = "A receptor is a biological macromolecule, usually a protein, that can bind a ligand and participate in a biological process or signaling pathway.",
        ["pdbfixer"] = "PDBFixer is a tool for repairing and preparing molecular structures, including handling missing atoms, missing residues, nonstandard residues, and hydrogens.",
        ["meeko"] = "Meeko is a toolkit used in the AutoDock ecosystem to prepare molecules for docking, including assigning docking atom types and generating PDBQT files.",
        ["rdkit"] = "RDKit is an open-source cheminformatics toolkit for working with molecular structures, descriptors, fingerprints, formats, and chemical calculations.",
        ["open babel"] = "Open Babel is an open-source chemistry toolkit for converting molecular file formats and performing common structure-processing tasks.",
        ["gasteiger charge"] = "A Gasteiger charge is an estimated partial atomic charge calculated from molecular connectivity and electronegativity-related rules; docking programs can use these charges in electrostatic scoring.",
        ["gasteiger partial charge"] = "A Gasteiger partial charge is an estimated partial charge assigned to an atom using the Gasteiger-Marsili charge-equilibration method.",
        ["lipinski rule of five"] = "Lipinski's Rule of Five is a drug-likeness guideline based mainly on molecular weight, lipophilicity, hydrogen-bond donors, and hydrogen-bond acceptors; it is commonly used as an early screening rule.",
        ["ghose filter"] = "The Ghose filter is a drug-likeness filter that evaluates compounds using physicochemical ranges such as molecular weight, logP, molar refractivity, and atom count.",
        ["veber rule"] = "The Veber rule is a drug-likeness guideline that emphasizes rotatable bonds and polar surface area when estimating oral bioavailability potential.",
        ["egan filter"] = "The Egan filter is a drug-likeness/ADME filter that uses properties such as lipophilicity and polar surface area to flag compounds with potentially poor oral absorption.",
        ["gsk filter"] = "The GSK filter is a medicinal-chemistry screening rule used to flag compounds with physicochemical characteristics that may be undesirable for development.",
        ["pfizer rule"] = "The Pfizer rule is a medicinal-chemistry filter used to identify compounds with combinations of physicochemical properties associated with higher toxicity or development risk.",
        ["hydrogen bonding"] = "Hydrogen bonding is a directional noncovalent interaction involving a hydrogen attached to an electronegative atom and an electronegative acceptor atom.",
        ["hydrophobic interaction"] = "A hydrophobic interaction is the tendency of nonpolar groups to associate away from water, often contributing to ligand binding inside nonpolar regions of a protein pocket.",
        ["rmsd"] = "RMSD (root-mean-square deviation) measures the average positional difference between corresponding atoms in two molecular conformations or structures.",
        ["grid box"] = "A docking grid box defines the three-dimensional region of the receptor in which the docking program searches for ligand binding poses.",
        ["molecular dynamics"] = "Molecular dynamics is a computational simulation method that follows atomic motion over time using a force field and numerical integration of the equations of motion.",
        ["virtual screening"] = "Virtual screening computationally evaluates many compounds against a target to prioritize molecules for experimental testing.",
        ["receptor preparation"] = "Receptor preparation converts a protein structure into a docking-ready form by cleaning the structure, handling missing atoms or residues, adding appropriate hydrogens, assigning charges, and generating the required format.",
        ["ligand preparation"] = "Ligand preparation converts a small molecule into a docking-ready representation by selecting a structure, generating appropriate protonation and hydrogens, assigning charges, generating 3D coordinates when needed, and minimizing the structure.",
        ["pdb versus pdbqt"] = "PDB is a general structural format containing coordinates and structural records. PDBQT extends the docking representation with atom types and partial charges used by AutoDock-family tools.",
        ["sdf versus pdbqt"] = "SDF is a general chemical structure format that can store molecules and associated data. PDBQT is specialized for AutoDock-style docking and includes docking atom types and partial charges.",
        ["force field"] = "A force field is a mathematical model that estimates molecular energy from bonded and nonbonded interactions and is used for structure optimization or molecular simulation.",
        ["energy minimization"] = "Energy minimization adjusts atomic coordinates to reduce the calculated molecular energy and usually removes unfavorable local contacts or strain.",
        ["docking exhaustiveness"] = "Docking exhaustiveness controls how much search effort AutoDock Vina spends exploring ligand poses. Higher values generally increase search effort and computation time.",
        ["docking modes"] = "Docking modes are the alternative ligand poses predicted by the docking search and ranked by the docking score.",
        ["energy range in docking"] = "The docking energy range specifies how far a predicted pose score may be from the best-scoring pose while still being retained among reported modes.",
        ["docking pose"] = "A docking pose is one predicted orientation and conformation of a ligand inside a receptor binding region.",
        ["binding site"] = "A binding site is the region of a receptor or protein where a ligand or other molecule binds.",
        ["binding pocket"] = "A binding pocket is the three-dimensional cavity or collection of residues that accommodates a bound ligand.",
        ["native ligand"] = "A native ligand is a ligand that is experimentally associated with a receptor structure, commonly the ligand observed in a co-crystal or experimental complex.",
        ["co-crystal ligand"] = "A co-crystal ligand is a ligand whose bound structure has been experimentally determined together with the receptor in a crystal structure.",
        ["hetatm"] = "HETATM is a PDB record type used for non-standard residues and other non-polymer or hetero components such as ligands, ions, and waters.",
        ["water molecule in pdb"] = "A water molecule in a PDB structure is usually represented as a solvent HETATM record and may be retained or removed depending on the preparation and docking protocol.",
        ["protein chain"] = "A protein chain is one continuous polypeptide component identified by a chain identifier in a structural model.",
        ["nonstandard residue"] = "A nonstandard residue is a residue that is not represented by the standard amino-acid or nucleotide residue set expected by a particular structure-preparation workflow.",
        ["missing residue"] = "A missing residue is a residue absent from the experimentally modeled structure, often because its coordinates could not be resolved.",
        ["missing atom"] = "A missing atom is an expected atom absent from the structural coordinates, often because it was unresolved experimentally or needs to be reconstructed during preparation.",
        ["molecular descriptor"] = "A molecular descriptor is a numerical or categorical representation of a molecular property, such as molecular weight, polarity, hydrogen-bond counts, or topological features.",
        ["molecular descriptors"] = "Molecular descriptors are numerical or categorical representations of molecular properties used for screening, QSAR, clustering, and structure-property analysis.",
        ["qsar"] = "QSAR (quantitative structure-activity relationship) models relate molecular structure or descriptors to a measured biological or chemical endpoint.",
        ["flexible ligand docking"] = "Flexible-ligand docking allows ligand internal torsions or conformations to change during the search while the receptor is commonly kept fixed.",
        ["rigid receptor docking"] = "Rigid-receptor docking treats receptor coordinates as fixed during the docking search and is computationally simpler than approaches that model receptor flexibility.",
        ["semi-flexible docking"] = "Semi-flexible docking allows selected receptor-side flexibility together with ligand flexibility, providing a compromise between rigid-receptor and fully flexible modeling.",
        ["covalent docking"] = "Covalent docking models a ligand forming a specified covalent bond with a reactive residue and requires an appropriate covalent docking protocol.",
        ["ensemble docking"] = "Ensemble docking docks against multiple receptor conformations to account for some protein conformational variability.",
        ["pdb vs pdbqt"] = "PDB and PDBQT serve different purposes: PDB is a general structural representation, while PDBQT adds docking atom types and partial charges used by AutoDock-family workflows.",
        ["sdf vs pdbqt"] = "SDF can store one or many chemical structures with associated data, while PDBQT is specialized for AutoDock-style docking and stores docking atom types and partial charges.",
        ["small molecule"] = "A small molecule is a relatively low-molecular-mass chemical entity that can interact with biological macromolecules; the term is contextual rather than a single strict size cutoff.",
        ["partial charge"] = "A partial charge is an estimated non-integer charge assigned to an atom to represent an approximate electronic distribution in a molecular model.",
        ["binding site vs pocket"] = "A binding site is the functional region where a ligand binds; a binding pocket emphasizes the three-dimensional cavity or residue environment that accommodates the ligand.",
    };

    public static bool IsDefinitionQuestion(string text)
    {
        string q = Normalize(text);
        if (q.Length == 0) return false;
        bool englishShape = Regex.IsMatch(q,
            @"^(?:what\s+(?:is|are)|explain|describe|define|how\s+(?:does|do)|why\s+is|why\s+do)\b",
            RegexOptions.IgnoreCase);
        bool indianTanglishShape = Regex.IsMatch(q,
            @"(?:\b(?:na|nu)\s+enna\b|\benna\s+(?:meaning|artham|meaning enna)\b|\b(?:pathi|patthi)\s+(?:sollu|sollunga)\b|\bepdi\s+(?:work|works|use|used)\b)",
            RegexOptions.IgnoreCase);
        return (englishShape || indianTanglishShape)
            && Definitions.Keys.Any(k => q.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    public static bool TryAnswer(string text, out string answer)
    {
        answer = "";
        string q = Normalize(text);
        if (!IsDefinitionQuestion(q)) return false;

        string? key = Definitions.Keys
            .OrderByDescending(k => k.Length)
            .FirstOrDefault(k => q.Contains(k, StringComparison.OrdinalIgnoreCase));
        if (key == null) return false;

        answer = Definitions[key] +
            "\n\n**Source:** JARVIS local CADD glossary (deterministic; no live database lookup required for this concept definition).";
        return true;
    }

    static string Normalize(string text)
        => Regex.Replace(text ?? "", @"\s+", " ").Trim().TrimEnd('?', '.', ':');
}
