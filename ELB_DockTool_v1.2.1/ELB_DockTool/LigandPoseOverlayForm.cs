using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ELB_DockTool;

/// <summary>
/// Displays the protein, untouched crystallographic ligand and one docked pose
/// as three independent 3Dmol models. Keeping the ligand models separate prevents
/// proximity-based bond inference from connecting atoms across two overlapping
/// copies of the same ligand.
/// </summary>
internal sealed class LigandPoseOverlayForm : Form
{
    readonly string overlayPdbPath;
    readonly int poseNumber;
    readonly WebView2 web = new() { Dock = DockStyle.Fill };
    readonly CancellationTokenSource lifetimeCts = new();
    string? sessionDir;
    Task initializationTask = Task.CompletedTask;
    public Task CleanupTask { get; private set; } = Task.CompletedTask;

    public LigandPoseOverlayForm(string overlayPdbPath, int poseNumber)
    {
        this.overlayPdbPath = overlayPdbPath;
        this.poseNumber = poseNumber;
        Text = $"ELB DockTool — Native ligand vs Docked Pose {poseNumber}";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1320, 860);
        MinimumSize = new Size(980, 680);
        BackColor = Color.White;
        Controls.Add(web);
        Shown += (_, _) => initializationTask = InitializeAsync();
        FormClosed += (_, _) =>
        {
            try { lifetimeCts.Cancel(); } catch { }
            CleanupTask = ShutdownAsync();
        };
    }

    async Task InitializeAsync()
    {
        try
        {
            if (!File.Exists(overlayPdbPath))
                throw new FileNotFoundException("The saved native-versus-docked overlay PDB could not be found.", overlayPdbPath);

            CancellationToken token = lifetimeCts.Token;
            string overlayText = await File.ReadAllTextAsync(overlayPdbPath, token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed) return;
            var parts = SplitOverlayPdb(overlayText);
            if (parts.ProteinAtomCount == 0 || parts.NativeAtomCount == 0 || parts.DockedAtomCount == 0)
                throw new InvalidDataException($"Overlay is incomplete. Protein atoms={parts.ProteinAtomCount}; native atoms={parts.NativeAtomCount}; docked atoms={parts.DockedAtomCount}.");

            sessionDir = Path.Combine(AppServices.BaseDir, "workspace", "redocking_validation", "overlay_viewer", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sessionDir);
            string json = JsonSerializer.Serialize(new
            {
                proteinPdb = parts.ProteinPdb,
                nativePdb = parts.NativePdb,
                dockedPdb = parts.DockedPdb,
                proteinAtomCount = parts.ProteinAtomCount,
                nativeAtomCount = parts.NativeAtomCount,
                dockedAtomCount = parts.DockedAtomCount
            });
            await File.WriteAllTextAsync(Path.Combine(sessionDir, "session-data.js"), "window.ELB_POSE_OVERLAY=" + json + ";", token);
            token.ThrowIfCancellationRequested();
            await File.WriteAllTextAsync(Path.Combine(sessionDir, "index.html"), BuildHtml(poseNumber), token);

            await web.EnsureCoreWebView2Async();
            token.ThrowIfCancellationRequested();
            if (IsDisposed) return;
            web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            web.CoreWebView2.Settings.AreDevToolsEnabled = false;
            web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "pose-overlay.elb-docktool",
                sessionDir,
                CoreWebView2HostResourceAccessKind.Allow);
            web.Source = new Uri("https://pose-overlay.elb-docktool/index.html");
        }
        catch (OperationCanceledException)
        {
            // the previous global cleanup operation closed this viewer while its temporary WebView session was initializing.
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                MessageBox.Show(this, ex.Message, "Native-versus-Pose Overlay", MessageBoxButtons.OK, MessageBoxIcon.Error);
            if (!IsDisposed) Close();
        }
    }

    static (string ProteinPdb, string NativePdb, string DockedPdb, int ProteinAtomCount, int NativeAtomCount, int DockedAtomCount)
        SplitOverlayPdb(string pdb)
    {
        var protein = new List<string> { "REMARK 900 Protein receptor — independent model" };
        var native = new List<string> { "REMARK 900 Native crystal ligand — independent model" };
        var docked = new List<string> { "REMARK 900 Docked ligand pose — independent model" };
        var proteinSerials = new HashSet<int>();
        var nativeSerials = new HashSet<int>();
        var dockedSerials = new HashSet<int>();
        int proteinCount = 0, nativeCount = 0, dockedCount = 0;

        foreach (string line in pdb.Replace("\r", "").Split('\n'))
        {
            if (line.Length >= 6 && (line.StartsWith("ATOM  ", StringComparison.Ordinal) || line.StartsWith("HETATM", StringComparison.Ordinal)))
            {
                string residue = line.Length >= 20 ? line.Substring(17, 3) : "";
                char chain = line.Length > 21 ? line[21] : ' ';
                int serial = 0;
                if (line.Length >= 11) int.TryParse(line.Substring(6, 5).Trim(), out serial);

                if (chain == 'X' && residue.Equals("NAT", StringComparison.OrdinalIgnoreCase))
                {
                    native.Add(line);
                    if (serial > 0) nativeSerials.Add(serial);
                    nativeCount++;
                }
                else if (chain == 'Y' && residue.Equals("DCK", StringComparison.OrdinalIgnoreCase))
                {
                    docked.Add(line);
                    if (serial > 0) dockedSerials.Add(serial);
                    dockedCount++;
                }
                else
                {
                    protein.Add(line);
                    if (serial > 0) proteinSerials.Add(serial);
                    proteinCount++;
                }
                continue;
            }

            // Keep each CONECT record with the one component whose atom serials
            // it references. This preserves explicit ligand connectivity while
            // avoiding any cross-model bond creation.
            if (line.StartsWith("CONECT", StringComparison.OrdinalIgnoreCase))
            {
                var refs = ParseConectSerials(line);
                if (refs.Count >= 2 && refs.All(nativeSerials.Contains)) native.Add(line);
                else if (refs.Count >= 2 && refs.All(dockedSerials.Contains)) docked.Add(line);
                else if (refs.Count >= 2 && refs.All(proteinSerials.Contains)) protein.Add(line);
            }
        }

        protein.Add("END");
        native.Add("END");
        docked.Add("END");
        return (string.Join("\n", protein), string.Join("\n", native), string.Join("\n", docked),
            proteinCount, nativeCount, dockedCount);
    }

    static List<int> ParseConectSerials(string line)
    {
        var serials = new List<int>();
        for (int pos = 6; pos + 5 <= line.Length; pos += 5)
        {
            string field = line.Substring(pos, 5).Trim();
            if (field.Length > 0 && int.TryParse(field, out int serial)) serials.Add(serial);
        }
        return serials;
    }

    static string BuildHtml(int poseNumber) => $@"<!doctype html>
<html><head><meta charset='utf-8'>
<script src='https://3Dmol.org/build/3Dmol-min.js' onload='window.ELB_3DMOL_READY=true' onerror='window.ELB_3DMOL_ERROR=true'></script>
<style>
html,body,#viewer{{margin:0;width:100%;height:100%;overflow:hidden;background:#fbfcfe}}
#toolbar{{position:fixed;z-index:5;top:14px;left:14px;right:14px;display:flex;gap:7px;align-items:center;flex-wrap:wrap;background:rgba(12,20,34,.95);padding:10px 12px;border-radius:9px;color:#fff;font:13px Segoe UI,sans-serif;box-shadow:0 4px 18px rgba(0,0,0,.22)}}
button{{border:1px solid #526078;background:#1c2a40;color:#fff;padding:7px 10px;border-radius:6px;font-weight:600;cursor:pointer}}button:hover{{background:#2a3d58}}
#legend{{position:fixed;z-index:5;left:14px;bottom:14px;background:rgba(12,20,34,.94);color:white;padding:11px 14px;border-radius:8px;font:13px Segoe UI,sans-serif;line-height:1.65}}
.swatch{{display:inline-block;width:13px;height:13px;border-radius:3px;margin-right:7px;vertical-align:-2px}}
#status{{position:fixed;z-index:5;right:14px;top:72px;background:rgba(12,20,34,.91);color:#9cf3c5;padding:8px 11px;border-radius:7px;font:12px Segoe UI,sans-serif;max-width:44%;}}
#help{{position:fixed;right:14px;bottom:14px;background:rgba(255,255,255,.93);color:#344054;padding:8px 11px;border-radius:7px;font:12px Segoe UI,sans-serif}}
</style></head><body>
<div id='viewer'></div>
<div id='toolbar'>
 <strong>POSE {poseNumber} OVERLAY</strong>
 <button onclick='fitLigands()'>FIT LIGANDS</button>
 <button onclick='showBoth()'>SHOW BOTH</button>
 <button onclick='showNativeOnly()'>NATIVE ONLY</button>
 <button onclick='showDockedOnly()'>DOCKED ONLY</button>
 <button onclick='toggleProtein()'>TOGGLE PROTEIN</button>
 <button onclick='resetView()'>RESET VIEW</button>
</div>
<div id='legend'>
 <div><span class='swatch' style='background:#ff7a24'></span><b>Native crystal ligand</b> — original HETATM XYZ + connectivity</div>
 <div><span class='swatch' style='background:#13a6d8'></span><b>Docked pose {poseNumber}</b> — Vina XYZ + connectivity</div>
 <div><span class='swatch' style='background:#aeb9c8'></span>Protein receptor (PDBFixer prepared)</div>
 <div style='color:#c8d2df;margin-top:4px'>Three isolated molecular models; no bonds are inferred between the native and docked copies.</div>
</div>
<div id='help'>Rotate: drag · Zoom: wheel · Pan: right-drag</div>
<div id='status'>Loading independent molecular models…</div>
<script src='session-data.js'></script>
<script>
let viewer, proteinModel, nativeModel, dockedModel;
let proteinVisible=true, nativeVisible=true, dockedVisible=true;
function applyModelStyles(){{
 if(!viewer) return;
 if(proteinModel) proteinModel.setStyle({{}}, proteinVisible ? {{cartoon:{{color:'#aeb9c8',opacity:0.34}}}} : {{}});
 // Thin bonds and small atom spheres make the two coordinate sets easier to distinguish.
 if(nativeModel) nativeModel.setStyle({{}}, nativeVisible ? {{stick:{{color:'#ff7a24',radius:0.13}},sphere:{{color:'#ff7a24',radius:0.105,opacity:0.9}}}} : {{}});
 if(dockedModel) dockedModel.setStyle({{}}, dockedVisible ? {{stick:{{color:'#13a6d8',radius:0.13}},sphere:{{color:'#13a6d8',radius:0.105,opacity:0.9}}}} : {{}});
 viewer.render();
}}
function fitLigands(){{if(!viewer)return;viewer.zoomTo({{hetflag:true}});viewer.zoom(1.18);viewer.render();}}
function resetView(){{fitLigands();}}
function showBoth(){{nativeVisible=true;dockedVisible=true;applyModelStyles();}}
function showNativeOnly(){{nativeVisible=true;dockedVisible=false;applyModelStyles();}}
function showDockedOnly(){{nativeVisible=false;dockedVisible=true;applyModelStyles();}}
function toggleProtein(){{proteinVisible=!proteinVisible;applyModelStyles();}}
function init(){{
 if(window.ELB_3DMOL_ERROR || typeof $3Dmol==='undefined'){{document.getElementById('status').textContent='3Dmol.js could not be loaded. Check internet access and reopen this overlay.';return;}}
 const d=window.ELB_POSE_OVERLAY||{{}};
 if(!d.proteinPdb||!d.nativePdb||!d.dockedPdb){{document.getElementById('status').textContent='The saved overlay is missing one or more component structures.';return;}}
 viewer=$3Dmol.createViewer(document.getElementById('viewer'),{{backgroundColor:'#fbfcfe',antialias:true}});
 // Critical: add each PDB as a separate GLModel. When both ligands are stored
 // in one PDB model, distance-based bond perception can connect nearby atoms
 // from the native ligand to atoms in the docked copy, producing false bonds.
 proteinModel=viewer.addModel(d.proteinPdb,'pdb');
 nativeModel=viewer.addModel(d.nativePdb,'pdb');
 dockedModel=viewer.addModel(d.dockedPdb,'pdb');
 if(!proteinModel||!nativeModel||!dockedModel){{document.getElementById('status').textContent='3Dmol.js could not parse all three component models.';return;}}
 viewer.setProjection('orthographic');
 applyModelStyles();
 fitLigands();
 document.getElementById('status').textContent=`Separate models loaded: protein ${{d.proteinAtomCount}} atoms · native ${{d.nativeAtomCount}} atoms · docked ${{d.dockedAtomCount}} atoms. XYZ unchanged.`;
}}
window.addEventListener('load',()=>setTimeout(init,120));
</script></body></html>";

    async Task ShutdownAsync()
    {
        try { await initializationTask; } catch { }
        string? dir = sessionDir;
        sessionDir = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                await Task.Run(() => Directory.Delete(dir, true));
        }
        catch { }
        try { lifetimeCts.Dispose(); } catch { }
    }
}
