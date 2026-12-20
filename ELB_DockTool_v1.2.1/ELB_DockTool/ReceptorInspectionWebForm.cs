using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Text.Json;
using System.Threading;

namespace ELB_DockTool;

internal sealed class ReceptorInspectionWebForm : Form
{
    readonly string receptorPath;
    readonly WebView2 web = new() { Dock = DockStyle.Fill };
    readonly CancellationTokenSource lifetimeCts = new();
    string? sessionDir;
    Task initializationTask = Task.CompletedTask;
    public Task CleanupTask { get; private set; } = Task.CompletedTask;

    public ReceptorInspectionWebForm(string receptorFile)
    {
        receptorPath = receptorFile;
        Text = $"ELB DockTool {Program.AppVersion} — Receptor Inspection View";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1250, 820);
        MinimumSize = new Size(900, 650);
        MaximizeBox = true;
        MinimizeBox = true;
        FormBorderStyle = FormBorderStyle.Sizable;
        BackColor = Color.White;
        Controls.Add(web);
        Shown += (_, _) => initializationTask = InitializeAsync();
        FormClosed += (_, _) =>
        {
            try { lifetimeCts.Cancel(); } catch { }
            CleanupTask = ShutdownAsync();
        };
    }


    public async Task ReloadFromFileAsync(string path)
    {
        if (IsDisposed || !File.Exists(path)) return;
        string pdb = await File.ReadAllTextAsync(path);
        string js = "reloadPdb(" + JsonSerializer.Serialize(pdb) + ");";
        if (web.CoreWebView2 == null) return;
        if (web.InvokeRequired)
        {
            var tcs = new TaskCompletionSource<bool>();
            web.BeginInvoke(new Action(async () => { try { await web.ExecuteScriptAsync(js); tcs.SetResult(true); } catch (Exception ex) { tcs.SetException(ex); } }));
            await tcs.Task;
            return;
        }
        await web.ExecuteScriptAsync(js);
    }

    public async Task RunJarvisCommandAsync(string command)
    {
        if (IsDisposed) return;
        string js = command switch
        {
            "zoom_in" => "zoomIn()",
            "zoom_out" => "zoomOut()",
            "focus_ligand" => "focusLigand()",
            "fit" => "fit()",
            "reset" => "resetView()",
            "rotate_left" => "rotateLeft()",
            "rotate_right" => "rotateRight()",
            "rotate_up" => "rotateUp()",
            "rotate_down" => "rotateDown()",
            "pan_left" => "panLeft()",
            "pan_right" => "panRight()",
            "pan_up" => "panUp()",
            "pan_down" => "panDown()",
            "move_up_start" => "startMotion('up')",
            "move_down_start" => "startMotion('down')",
            "move_left_start" => "startMotion('left')",
            "move_right_start" => "startMotion('right')",
            "zoom_in_start" => "startMotion('zoom_in')",
            "zoom_out_start" => "startMotion('zoom_out')",
            "motion_stop" => "stopMotion()",
            "rotate_start" => "startMotion('rotate')",
            "close_viewer" => "window.close()",
            _ when command.StartsWith("hide_chain:", StringComparison.OrdinalIgnoreCase) => $"hideChain({JsonSerializer.Serialize(command.Substring(11).Trim())})",
            _ when command.StartsWith("show_chain:", StringComparison.OrdinalIgnoreCase) => $"showChain({JsonSerializer.Serialize(command.Substring(11).Trim())})",
            _ => ""
        };
        if (string.IsNullOrWhiteSpace(js) || web.CoreWebView2 == null) return;
        if (web.InvokeRequired)
        {
            var tcs = new TaskCompletionSource<bool>();
            web.BeginInvoke(new Action(async () => { try { await web.ExecuteScriptAsync(js); tcs.SetResult(true); } catch (Exception ex) { tcs.SetException(ex); } }));
            await tcs.Task;
            return;
        }
        await web.ExecuteScriptAsync(js);
    }

    async Task InitializeAsync()
    {
        try
        {
            CancellationToken token = lifetimeCts.Token;
            if (!File.Exists(receptorPath))
                throw new FileNotFoundException("The current inspected receptor file could not be found.", receptorPath);

            string ext = Path.GetExtension(receptorPath);
            if (!(ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ent", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The receptor inspection viewer currently requires the inspected structure to be in PDB format.");

            sessionDir = Path.Combine(AppServices.BaseDir, "workspace", "receptor_preparation", "inspector_view", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sessionDir);
            token.ThrowIfCancellationRequested();
            string pdb = await File.ReadAllTextAsync(receptorPath, token);
            token.ThrowIfCancellationRequested();
            if (IsDisposed) return;
            string json = JsonSerializer.Serialize(pdb);
            await File.WriteAllTextAsync(Path.Combine(sessionDir, "session-data.js"), "window.ELB_RECEPTOR_PDB=" + json + ";", token);
            token.ThrowIfCancellationRequested();
            await File.WriteAllTextAsync(Path.Combine(sessionDir, "index.html"), BuildHtml(), token);

            await web.EnsureCoreWebView2Async();
            token.ThrowIfCancellationRequested();
            if (IsDisposed) return;
            web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            web.CoreWebView2.Settings.AreDevToolsEnabled = false;
            web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "receptor-inspection.elb-docktool",
                sessionDir,
                CoreWebView2HostResourceAccessKind.Allow);
            web.Source = new Uri("https://receptor-inspection.elb-docktool/index.html");
        }
        catch (OperationCanceledException)
        {
            // the previous global cleanup operation closed the viewer while its WebView session was initializing.
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                MessageBox.Show(this, ex.Message, "Receptor Inspection View", MessageBoxButtons.OK, MessageBoxIcon.Error);
            if (!IsDisposed) Close();
        }
    }

    static string BuildHtml() => @"<!doctype html>
<html><head><meta charset='utf-8'>
<script src='https://3Dmol.org/build/3Dmol-min.js' onload='window.ELB_3DMOL_READY=true' onerror='window.ELB_3DMOL_ERROR=true'></script>
<style>
html,body,#viewer{margin:0;width:100%;height:100%;overflow:hidden;background:#ffffff}
#toolbar{position:fixed;z-index:5;top:14px;left:14px;display:flex;gap:8px;align-items:center;background:rgba(8,16,28,.92);padding:9px 11px;border-radius:8px;color:#fff;font:14px Segoe UI,sans-serif;box-shadow:0 4px 18px rgba(0,0,0,.22)}
button{border:1px solid #46546a;background:#182437;color:#fff;padding:7px 12px;border-radius:6px;font-weight:600;cursor:pointer}button:hover{background:#263650}
select{background:#182437;color:#fff;border:1px solid #46546a;padding:7px;border-radius:6px}
#status{position:fixed;z-index:5;right:14px;top:14px;background:rgba(8,16,28,.88);color:#79f2b2;padding:7px 10px;border-radius:6px;font:13px Segoe UI,sans-serif}
</style></head><body>
<div id='viewer'></div>
<div id='toolbar'>
<button onclick='fit()'>FIT</button>
<label>Colour <select onchange='setColour(this.value)'><option value='spectrum'>Spectrum</option><option value='uniform'>Uniform</option></select></label>
<button onclick='toggleBg()'>WHITE BG</button>
</div><div id='status'>Loading inspected receptor…</div>
<script src='session-data.js'></script>
<script>
let viewer, bgWhite=true;
function init(){
 if(window.ELB_3DMOL_ERROR || typeof $3Dmol==='undefined'){ document.getElementById('status').textContent='3D viewer could not be loaded. Check internet access and reopen View Protein.'; return; }
 viewer=$3Dmol.createViewer(document.getElementById('viewer'),{backgroundColor:'white',antialias:true});
 const pdb=window.ELB_RECEPTOR_PDB || '';
 const model=viewer.addModel(pdb,'pdb');
 if(!model || !model.selectedAtoms || model.selectedAtoms({}).length===0){ document.getElementById('status').textContent='No atoms found in the current inspected PDB.'; return; }
 viewer.setProjection('orthographic');
 applyProteinStyle();
 fit();
 viewer.render();
 document.getElementById('status').textContent='Current inspected structure';
}
function spectrumColor(atom){
 // Explicit residue-order rainbow; this avoids 3Dmol builds that treat the
 // built-in 'spectrum' alias as a single/default colour for cartoon style.
 const model=(viewer&&viewer.getModel)?viewer.getModel(0):null;
 const atoms=model&&model.selectedAtoms?model.selectedAtoms({hetflag:false}):[];
 const r=Number(atom&&atom.resi);
 if(!Number.isFinite(r)||!atoms.length) return '#2b83ba';
 let min=Infinity,max=-Infinity;
 for(const x of atoms){const n=Number(x.resi);if(Number.isFinite(n)){if(n<min)min=n;if(n>max)max=n;}}
 const t=max>min?Math.max(0,Math.min(1,(r-min)/(max-min))):0.5;
 const hue=(240-240*t)/360, h=hue*6, i=Math.floor(h), f=h-i;
 const c1=[[0,1,1],[0,0,1],[1,0,1],[1,0,0],[1,1,0],[0,1,0]][i%6];
 const c2=[[0,1,0],[0,1,1],[0,0,1],[1,0,1],[1,0,0],[1,1,0]][i%6];
 const rgb=c1.map((v,j)=>Math.round((v*(1-f)+c2[j]*f)*255));
 return '#'+rgb.map(x=>x.toString(16).padStart(2,'0')).join('');
}
function proteinCartoonStyle(spectrum){
 return spectrum
  ? {cartoon:{colorfunc:spectrumColor,thickness:0.28,opacity:1}}
  : {cartoon:{color:'#6f7f91',thickness:0.28,opacity:1}};
}
function applyProteinStyle(){
 if(!viewer) return;
 viewer.setStyle({}, {cartoon:{hidden:true},stick:{hidden:true},sphere:{hidden:true},line:{hidden:true}});
 viewer.setStyle({hetflag:false}, proteinCartoonStyle(true));
 viewer.setStyle({hetflag:true}, {stick:{radius:0.16,colorscheme:'Jmol',opacity:1}});
 viewer.render();
}
function setColour(v){
 if(!viewer) return;
 viewer.setStyle({hetflag:false}, proteinCartoonStyle(v==='spectrum'));
 viewer.setStyle({hetflag:true}, {stick:{radius:0.16,colorscheme:'Jmol',opacity:1}});
 viewer.render();
}
function fit(){
 if(!viewer) return;
 const model=viewer.getModel?viewer.getModel(0):null;
 const atoms=model&&model.selectedAtoms?model.selectedAtoms({}):[];
 const proteinAtoms=atoms.filter(a=>a.hetflag===false);
 viewer.center({});
 // Validation eye buttons also open ligand-only PDB files. Those files have no
 // hetflag:false protein atoms, so fit the complete ligand instead of an empty
 // protein selection (which otherwise leaves a poor / off-screen initial view).
 if(proteinAtoms.length>0) viewer.zoomTo({hetflag:false});
 else viewer.zoomTo({});
 viewer.zoom(0.88);
 viewer.render();
}
function zoomIn(){if(!viewer)return;viewer.zoom(1.35);viewer.render();}
function zoomOut(){if(!viewer)return;viewer.zoom(0.74);viewer.render();}
function focusLigand(){if(!viewer)return;viewer.zoomTo({hetflag:true});viewer.zoom(1.65);viewer.render();}
function resetView(){fit();}
function rotateLeft(){if(!viewer)return;viewer.rotate(-12,'y');viewer.render();}
function rotateRight(){if(!viewer)return;viewer.rotate(12,'y');viewer.render();}
function rotateUp(){if(!viewer)return;viewer.rotate(-12,'x');viewer.render();}
function rotateDown(){if(!viewer)return;viewer.rotate(12,'x');viewer.render();}
function panLeft(){if(!viewer)return;viewer.translate(-10,0);viewer.render();}
function panRight(){if(!viewer)return;viewer.translate(10,0);viewer.render();}
function panUp(){if(!viewer)return;viewer.translate(0,-10);viewer.render();}
function panDown(){if(!viewer)return;viewer.translate(0,10);viewer.render();}
let motionTimer=null;
function stopMotion(){if(motionTimer){clearInterval(motionTimer);motionTimer=null;} if(viewer)viewer.render();}
function startMotion(dir){stopMotion(); const step=()=>{if(!viewer)return; if(dir==='up')viewer.translate(0,-1.5); else if(dir==='down')viewer.translate(0,1.5); else if(dir==='left')viewer.translate(-1.5,0); else if(dir==='right')viewer.translate(1.5,0); else if(dir==='zoom_in')viewer.zoom(1.04); else if(dir==='zoom_out')viewer.zoom(0.96); else if(dir==='rotate')viewer.rotate(2,'y'); viewer.render();}; step(); motionTimer=setInterval(step,220);}
function reloadPdb(pdb){stopMotion(); if(!viewer)return; viewer.removeAllModels(); const model=viewer.addModel(pdb,'pdb'); if(!model || !model.selectedAtoms || model.selectedAtoms({}).length===0){document.getElementById('status').textContent='No atoms found in the edited receptor.'; return;} applyProteinStyle(); fit(); viewer.render(); document.getElementById('status').textContent='Edited receptor — synchronized with Receptor Inspector';}
function hideChain(chain){if(!viewer)return; viewer.setStyle({chain:chain},{cartoon:{hidden:true},stick:{hidden:true},sphere:{hidden:true},line:{hidden:true}}); viewer.render();}
function showChain(chain){if(!viewer)return; viewer.setStyle({chain:chain},proteinCartoonStyle(true)); viewer.render();}
function toggleBg(){bgWhite=!bgWhite;viewer.setBackgroundColor(bgWhite?'white':'#07101c');document.querySelector('#toolbar > button:last-of-type').textContent=bgWhite?'DARK BG':'WHITE BG';viewer.render();}
window.addEventListener('load',init);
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
