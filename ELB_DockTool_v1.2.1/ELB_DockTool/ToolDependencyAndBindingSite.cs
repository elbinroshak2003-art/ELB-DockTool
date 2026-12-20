using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using Microsoft.Win32;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ELB_DockTool;

public sealed record ToolSetupStatus(string Name, string State, string Detail, string Path = "");

public sealed record BindingSitePocket(
    string Name, int Rank, double Score, double Probability,
    double CenterX, double CenterY, double CenterZ, string Residues);

public sealed class P2RankService
{
    static readonly HttpClient Http = CreateHttpClient();
    public static string DependenciesRoot => Path.Combine(AppServices.ConfigDir, "Dependencies");
    public static string Root => Path.Combine(DependenciesRoot, "P2Rank");
    public static string OutputRoot => Path.Combine(AppServices.ConfigDir, "workspace", "binding_site_prediction");
    public static string JavaRoot => Path.Combine(DependenciesRoot, "Java17");
    public static string JavaExe => Path.Combine(JavaRoot, "bin", "java.exe");

    static HttpClient CreateHttpClient()
    {
        var c = new HttpClient();
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ELB-DockTool", Program.AppVersion));
        c.Timeout = TimeSpan.FromMinutes(30);
        return c;
    }

    public static string FindBundledJava()
    {
        foreach (var candidate in new[]
        {
            JavaExe,
            Environment.GetEnvironmentVariable("JAVA_HOME") is string jh && !string.IsNullOrWhiteSpace(jh) ? Path.Combine(jh, "bin", "java.exe") : ""
        })
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate)) return candidate;

        try
        {
            var psi = new ProcessStartInfo("java", "-version") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            p.WaitForExit(5000);
            if (p.ExitCode == 0) return "java";
        }
        catch { }
        return "";
    }

    public static async Task<(bool ok, string detail, string javaPath)> EnsureJavaAsync(IProgress<string>? progress, CancellationToken token)
    {
        string found = FindBundledJava();
        if (!string.IsNullOrWhiteSpace(found))
        {
            var v = await RunAsync(found, "-version", AppServices.BaseDir, token);
            if (v.ExitCode == 0 && TryJavaMajor(v.Stdout + "\n" + v.Stderr, out int major) && major >= 17)
                return (true, $"Java {major} is ready.", found);
        }

        Directory.CreateDirectory(JavaRoot);
        progress?.Report("No usable Java 17 runtime found. Downloading a private Java runtime into the ELB application data folder…");
        try
        {
            using var resp = await Http.GetAsync("https://api.adoptium.net/v3/assets/latest/17/hotspot?architecture=x64&image_type=jre&os=windows&heap_size=normal&vendor=eclipse", token);
            resp.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(token), cancellationToken: token);
            string? url = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                url = doc.RootElement[0].GetProperty("binary").GetProperty("package").GetProperty("link").GetString();
            if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("The Java runtime download URL could not be resolved.");
            string archive = Path.Combine(DependenciesRoot, "java17-jre.zip");
            await DownloadFileAsync(url, archive, progress, "Java runtime", token);
            string temp = Path.Combine(DependenciesRoot, "java17_extract_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            ZipFile.ExtractToDirectory(archive, temp, true);
            string? bin = Directory.EnumerateFiles(temp, "java.exe", SearchOption.AllDirectories).FirstOrDefault(x => File.Exists(x));
            if (string.IsNullOrWhiteSpace(bin)) throw new InvalidOperationException("The downloaded Java runtime did not contain java.exe.");
            string sourceRoot = Directory.GetParent(Path.GetDirectoryName(bin)!)!.FullName;
            if (Directory.Exists(JavaRoot)) Directory.Delete(JavaRoot, true);
            Directory.Move(sourceRoot, JavaRoot);
            try { Directory.Delete(temp, true); } catch { }
            try { File.Delete(archive); } catch { }
            if (!File.Exists(JavaExe)) throw new InvalidOperationException("Private Java extraction completed but java.exe is missing.");
            return (true, "Private Java 17 runtime is ready.", JavaExe);
        }
        catch (Exception ex)
        {
            return (false, "Java 17 could not be prepared safely: " + ex.Message, "");
        }
    }

    public static async Task<(bool ok, string detail, string root)> EnsureInstalledAsync(IProgress<string>? progress, CancellationToken token)
    {
        var java = await EnsureJavaAsync(progress, token);
        if (!java.ok) return (false, java.detail, "");
        if (HasP2Rank()) return (true, "P2Rank is already installed.", Root);

        Directory.CreateDirectory(DependenciesRoot);
        progress?.Report("Checking the official P2Rank release…");
        try
        {
            using var resp = await Http.GetAsync("https://api.github.com/repos/rdk/p2rank/releases/latest", token);
            resp.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(token), cancellationToken: token);
            string? url = null;
            string tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "latest" : "latest";
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                string name = asset.GetProperty("name").GetString() ?? "";
                if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    url = asset.GetProperty("browser_download_url").GetString();
                    if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)) break;
                }
            }
            if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("No binary P2Rank archive was published in the latest release.");
            string archive = Path.Combine(DependenciesRoot, "p2rank_download" + (url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".tar.gz"));
            await DownloadFileAsync(url, archive, progress, $"P2Rank {tag}", token);
            string temp = Path.Combine(DependenciesRoot, "p2rank_extract_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                ZipFile.ExtractToDirectory(archive, temp, true);
            else
            {
                var tar = await RunAsync("tar", $"-xzf {Quote(archive)} -C {Quote(temp)}", AppServices.BaseDir, token);
                if (tar.ExitCode != 0) throw new InvalidOperationException("Windows tar could not extract P2Rank: " + OutputOf(tar));
            }
            string? jar = Directory.EnumerateFiles(temp, "p2rank.jar", SearchOption.AllDirectories).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(jar)) throw new InvalidOperationException("The downloaded P2Rank archive did not contain p2rank.jar.");
            string distro = Directory.GetParent(Path.GetDirectoryName(jar)!)!.FullName;
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
            Directory.Move(distro, Root);
            try { Directory.Delete(temp, true); } catch { }
            try { File.Delete(archive); } catch { }
            return HasP2Rank() ? (true, $"P2Rank {tag} is ready.", Root) : (false, "P2Rank extraction completed but the launcher files could not be verified.", "");
        }
        catch (Exception ex)
        {
            return (false, "P2Rank setup failed: " + ex.Message, "");
        }
    }

    public static bool HasP2Rank() => File.Exists(Path.Combine(Root, "bin", "p2rank.jar"));

    public static async Task<(bool ok, string detail, string outputDir, List<BindingSitePocket> pockets)> PredictAsync(string receptorPath, string profile, IProgress<string>? progress, CancellationToken token)
    {
        if (!File.Exists(receptorPath)) return (false, "The selected receptor file does not exist.", "", new());
        if (!HasP2Rank()) return (false, "P2Rank is not installed. Open Tool Setup first.", "", new());
        string java = FindBundledJava();
        if (string.IsNullOrWhiteSpace(java)) return (false, "Java 17+ is required for P2Rank. Open Tool Setup first.", "", new());
        Directory.CreateDirectory(OutputRoot);
        string safe = Path.GetFileNameWithoutExtension(receptorPath).Replace(" ", "_");
        string runDir = Path.Combine(OutputRoot, DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(runDir);

        string cp = Path.Combine(Root, "bin", "p2rank.jar") + ";" + Path.Combine(Root, "bin", "lib", "*");
        string args = $"-cp {Quote(cp)} cz.siret.prank.program.Main predict -f {Quote(Path.GetFullPath(receptorPath))} -o {Quote(runDir)}";
        if (!string.IsNullOrWhiteSpace(profile) && !profile.Equals("default", StringComparison.OrdinalIgnoreCase)) args += $" -c {Quote(profile)}";
        progress?.Report("Running P2Rank prediction…");
        var result = await RunAsync(java, args, runDir, token);
        string predictions = Directory.EnumerateFiles(runDir, "*_predictions.csv", SearchOption.AllDirectories).FirstOrDefault() ?? "";
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(predictions))
            return (false, "P2Rank did not produce a prediction file.\n\n" + OutputOf(result), runDir, new());
        var pockets = ParsePredictions(predictions);
        return (true, pockets.Count == 0 ? "P2Rank completed; no pockets were returned for this structure." : $"P2Rank completed; {pockets.Count} pocket(s) found.", runDir, pockets);
    }

    static List<BindingSitePocket> ParsePredictions(string path)
    {
        var lines = File.ReadAllLines(path);
        if (lines.Length < 2) return new();
        var headers = SplitCsv(lines[0]);
        var index = headers.Select((h, i) => (h.Trim().Trim('"'), i)).ToDictionary(x => x.Item1, x => x.i, StringComparer.OrdinalIgnoreCase);
        var list = new List<BindingSitePocket>();
        for (int r = 1; r < lines.Length; r++)
        {
            var c = SplitCsv(lines[r]);
            string Get(string name) => index.TryGetValue(name, out int i) && i < c.Count ? c[i].Trim().Trim('"') : "";
            if (!int.TryParse(Get("rank"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int rank)) rank = list.Count + 1;
            if (!double.TryParse(Get("score"), NumberStyles.Float, CultureInfo.InvariantCulture, out double score) || !double.IsFinite(score)) score = 0;
            if (!double.TryParse(Get("probability"), NumberStyles.Float, CultureInfo.InvariantCulture, out double prob) || !double.IsFinite(prob)) prob = double.NaN;
            if (!double.TryParse(Get("center_x"), NumberStyles.Float, CultureInfo.InvariantCulture, out double x) || !double.IsFinite(x)) continue;
            if (!double.TryParse(Get("center_y"), NumberStyles.Float, CultureInfo.InvariantCulture, out double y) || !double.IsFinite(y)) continue;
            if (!double.TryParse(Get("center_z"), NumberStyles.Float, CultureInfo.InvariantCulture, out double z) || !double.IsFinite(z)) continue;
            list.Add(new BindingSitePocket(Get("name"), rank, score, prob, x, y, z, Get("residue_ids")));
        }
        return list.OrderBy(p => p.Rank).ToList();
    }

    static List<string> SplitCsv(string line)
    {
        var result = new List<string>(); bool quoted = false; var sb = new System.Text.StringBuilder();
        foreach (char ch in line)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (ch == ',' && !quoted) { result.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        result.Add(sb.ToString()); return result;
    }

    static bool TryJavaMajor(string text, out int major)
    {
        major = 0;
        var m = System.Text.RegularExpressions.Regex.Match(text, "version \\\"([0-9]+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out major);
    }

    static async Task DownloadFileAsync(string url, string path, IProgress<string>? progress, string label, CancellationToken token)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? -1;
        await using var input = await resp.Content.ReadAsStreamAsync(token);
        await using var output = File.Create(path);
        byte[] buffer = new byte[1024 * 128]; long done = 0; int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), token); done += read;
            if (total > 0) progress?.Report($"Downloading {label}: {done * 100.0 / total:0}%");
            else progress?.Report($"Downloading {label}: {done / 1048576.0:0.0} MB");
        }
    }

    static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string file, string args, string cwd, CancellationToken token)
    {
        var psi = new ProcessStartInfo(file, args) { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}.");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync();
        Task<string> stderr = p.StandardError.ReadToEndAsync();
        using var killOnCancel = token.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        });
        await Task.WhenAll(stdout, stderr, p.WaitForExitAsync());
        token.ThrowIfCancellationRequested();
        return (p.ExitCode, await stdout, await stderr);
    }

    static string OutputOf((int ExitCode, string Stdout, string Stderr) r) => string.IsNullOrWhiteSpace(r.Stderr) ? r.Stdout.Trim() : (r.Stdout + "\n" + r.Stderr).Trim();
    static string Quote(string p) => "\"" + p.Replace("\"", "\\\"") + "\"";
}

public sealed class ToolDependencySetupForm : Form
{
    readonly Color bg, panelBg, panel2, border, purple, text, muted, green, red;
    readonly bool focusP2Rank;
    readonly TableLayoutPanel rows = new();
    readonly TextBox log = new();
    readonly ProgressBar progress = new();
    readonly Label current = new();
    readonly Button close;
    readonly Button start;
    readonly Button uninstall;
    readonly List<(Label status, Label detail)> rowLabels = new();
    CancellationTokenSource cts = new();
    public event Func<Task>? SetupCompleted;

    public ToolDependencySetupForm(Color bg, Color panelBg, Color panel2, Color border, Color purple, Color text, Color muted, Color green, Color red, bool focusP2Rank = false)
    {
        this.bg = bg; this.panelBg = panelBg; this.panel2 = panel2; this.border = border; this.purple = purple; this.text = text; this.muted = muted; this.green = green; this.red = red; this.focusP2Rank = focusP2Rank;

        Text = "ELB DockTool — Tool Setup";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1180, 820);
        MinimumSize = new Size(980, 720);
        WindowState = FormWindowState.Maximized;
        BackColor = bg;
        ForeColor = text;
        Font = new Font("Segoe UI", 10F);
        ShowInTaskbar = true;

        FormClosed += (_, _) => { try { cts.Cancel(); cts.Dispose(); } catch { } };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 7,
            Padding = new Padding(18),
            BackColor = bg
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        Controls.Add(root);

        var header = new Panel { Dock = DockStyle.Fill, BackColor = panelBg, Padding = new Padding(24, 14, 24, 10) };
        var title = new Label
        {
            Text = focusP2Rank ? "BINDING SITE SETUP" : "TOOL DEPENDENCY SETUP",
            AutoSize = true,
            Font = new Font("Segoe UI Semibold", 20F, FontStyle.Bold),
            ForeColor = text,
            Location = new Point(24, 12)
        };
        var sub = new Label
        {
            Text = focusP2Rank
                ? "Preparing P2Rank and its private Java runtime only."
                : "Safe app-managed setup • Voice setup is intentionally excluded",
            AutoSize = true,
            Font = new Font("Segoe UI", 10F),
            ForeColor = muted,
            Location = new Point(26, 50)
        };
        header.Controls.AddRange(new Control[] { title, sub });
        root.Controls.Add(header, 0, 0);

        rows.Dock = DockStyle.Fill;
        rows.ColumnCount = 3;
        rows.RowCount = 10;
        rows.Padding = new Padding(8, 8, 8, 4);
        rows.BackColor = bg;
        rows.ColumnStyles.Clear();
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 215));
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 10; i++) rows.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        AddRow(0, "Python", "Waiting", "Existing Windows Python is checked; ELB does not install system Python.");
        AddRow(1, "NumPy", "Waiting", "Installed and tested inside the ELB Meeko environment.");
        AddRow(2, "SciPy", "Waiting", "Installed and tested inside the ELB Meeko environment.");
        AddRow(3, "RDKit", "Waiting", "Required for physicochemical properties; installed and tested inside the ELB Meeko environment.");
        AddRow(4, "Gemmi", "Waiting", "Installed and tested inside the ELB Meeko environment.");
        AddRow(5, "TQDM", "Waiting", "Installed and tested inside the ELB Meeko environment.");
        AddRow(6, "Meeko", "Waiting", "Private ELB Python environment under AppData.");
        AddRow(7, "PDBFixer / OpenMM", "Waiting", "Private ELB Python environment under AppData.");
        AddRow(8, "Open Babel", "Waiting", "Verified without silently changing Windows.");
        AddRow(9, "P2Rank", "Waiting", "Standalone P2Rank with private Java when required.");
        root.Controls.Add(rows, 0, 1);

        current.Dock = DockStyle.Fill;
        current.TextAlign = ContentAlignment.MiddleLeft;
        current.ForeColor = text;
        current.Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold);
        root.Controls.Add(current, 0, 3);

        progress.Dock = DockStyle.Fill;
        progress.Style = ProgressBarStyle.Blocks;
        progress.Minimum = 0;
        progress.Maximum = 100;
        progress.Value = 0;
        progress.Margin = new Padding(0, 2, 0, 2);
        root.Controls.Add(progress, 0, 4);

        log.Dock = DockStyle.Fill;
        log.Multiline = true;
        log.ReadOnly = true;
        log.ScrollBars = ScrollBars.Vertical;
        log.Font = new Font("Consolas", 10F);
        log.BackColor = darkSafe(panel2);
        log.ForeColor = text;
        root.Controls.Add(log, 0, 5);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 6, 0, 0),
            BackColor = Color.Transparent
        };

        start = new Button { Text = "START SETUP", Size = new Size(132, 38), BackColor = purple, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Margin = new Padding(8, 0, 0, 0) };
        close = new Button { Text = "CLOSE", Size = new Size(96, 38), BackColor = panel2, ForeColor = text, FlatStyle = FlatStyle.Flat, Margin = new Padding(8, 0, 0, 0) };
        uninstall = new Button { Text = "UNINSTALL APP", Size = new Size(138, 38), BackColor = Color.FromArgb(122, 34, 48), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Margin = new Padding(8, 0, 0, 0) };
        uninstall.FlatAppearance.BorderColor = Color.FromArgb(155, 54, 70);

        close.Click += (_, _) => Close();
        uninstall.Click += (_, _) => AppUninstaller.ConfirmAndSchedule(this);

        start.Click += async (_, _) => await RunSetupAsync();
        footer.Controls.Add(close);
        footer.Controls.Add(uninstall);
        footer.Controls.Add(start);
        root.Controls.Add(footer, 0, 6);

        current.Text = "Ready. Click START SETUP to check and install tools.";
        Shown += (_, _) =>
        {
            try { Activate(); } catch { }
        };
    }

    Color darkSafe(Color c) => c;
    void AddRow(int row, string name, string initial, string detail)
    {
        var n = new Label { Text = name, AutoSize = true, Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold), ForeColor = text, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 7, 0, 7) };
        var s = new Label { Text = initial, AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), ForeColor = Color.Goldenrod, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 7, 0, 7) };
        var d = new Label { Text = detail, AutoSize = false, Height = 32, ForeColor = muted, Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 3) };
        rows.Controls.Add(n, 0, row); rows.Controls.Add(s, 1, row); rows.Controls.Add(d, 2, row); rowLabels.Add((s, d));
    }

    void SetRow(int i, string state, string detail, bool ok)
    {
        if (InvokeRequired) { BeginInvoke(new Action(() => SetRow(i, state, detail, ok))); return; }
        rowLabels[i].status.Text = state; rowLabels[i].status.ForeColor = ok ? green : (state.Contains("REQUIRED", StringComparison.OrdinalIgnoreCase) || state.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ? red : Color.Goldenrod); rowLabels[i].detail.Text = detail;
    }


    
    async Task RunSetupAsync()
    {
        if (!IsHandleCreated || !start.Enabled) return;
        start.Enabled = false;
        close.Enabled = false;
        log.Clear();
        progress.Style = ProgressBarStyle.Blocks;
        progress.Value = 0;
        current.Text = "Preparing setup…";
        try
        {
            var reporter = new Progress<string>(s => { current.Text = s; log.AppendText(s + Environment.NewLine); });
            var token = cts.Token;

            if (focusP2Rank)
            {
                // Binding Site Prediction has its own safe setup action: only P2Rank
                // and its private Java runtime are prepared. It must not install or
                // modify Python, Meeko, PDBFixer, or Open Babel just to run P2Rank.
                SetRow(0, "SKIPPED", "Binding Site setup does not require Python.", true);
                for (int i = 1; i <= 9; i++) SetRow(i, "SKIPPED", "Not required for Binding Site Prediction setup.", true);
                var p2Only = await P2RankService.EnsureInstalledAsync(reporter, token);
                var cfgOnly = AppServices.LoadConfig();
                if (p2Only.ok)
                {
                    cfgOnly.P2RankRoot = p2Only.root;
                    cfgOnly.P2RankJavaPath = P2RankService.FindBundledJava();
                    AppServices.SaveConfig(cfgOnly);
                }
                SetRow(9, p2Only.ok ? "READY" : "ERROR", p2Only.detail, p2Only.ok);
                current.Text = p2Only.ok ? "Binding Site tools are ready." : "Binding Site setup stopped.";
                return;
            }

            var pythonCheck = await DependencySetupCore.FindCompatiblePythonForSetupAsync(reporter, token, log);
            string py = pythonCheck.python;
            if (string.IsNullOrWhiteSpace(py))
            {
                SetRow(0, "REQUIRED", pythonCheck.detail, false);
                log.AppendText(pythonCheck.detail + "\r\n");
                return;
            }
            SetRow(0, "READY", pythonCheck.detail + "\r\n" + py, true);

            await DependencySetupCore.PrepareMeekoEnvironmentAsync(py, reporter, token, log);

            string[] packages = { "numpy", "scipy", "rdkit", "gemmi", "tqdm", "meeko" };
            string[] tests = {
                "import numpy; print(numpy.__version__)",
                "import scipy; print(scipy.__version__)",
                "import rdkit; print(rdkit.__version__)",
                "import gemmi; print(gemmi.__version__)",
                "import tqdm; print(tqdm.__version__)",
                "import meeko; print(getattr(meeko, '__version__', 'installed'))"
            };
            for (int i = 0; i < packages.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                bool ok = await DependencySetupCore.EnsurePackageInMeekoEnvAsync(py, packages[i], tests[i], reporter, token, log);
                SetRow(i + 1, ok ? "READY" : "ERROR", ok ? "Installed and verified in the ELB private environment." : packages[i] + " installation or verification failed.", ok);
                if (!ok)
                {
                    current.Text = $"Setup stopped: {packages[i]} failed verification.";
                    log.AppendText($"SETUP FAILED: {packages[i]} was not installed and verified.\r\n");
                    return;
                }
            }

            // Persist the exact private interpreter immediately after Meeko passes.
            // The dashboard, receptor preparation and Settings page all read this path.
            var cfg = AppServices.LoadConfig();
            cfg.MeekoPythonPath = DependencySetupCore.PrivateMeekoPython;
            AppServices.SaveConfig(cfg);

            await DependencySetupCore.EnsurePdbFixerAsync(py, reporter, token, log);
            string pdbPy = DependencySetupCore.PrivatePdbFixerPython;
            var pdbVerify = await DependencySetupCore.VerifyPdbFixerAsync(pdbPy, token);
            if (!pdbVerify.ok)
            {
                SetRow(7, "ERROR", pdbVerify.detail, false);
                throw new InvalidOperationException("PDBFixer/OpenMM did not pass its final import verification.\r\n" + pdbVerify.detail);
            }
            cfg.PdbFixerManagedEnvironment = DependencySetupCore.PrivatePdbFixerEnv;
            cfg.MeekoPythonPath = DependencySetupCore.PrivateMeekoPython;
            AppServices.SaveConfig(cfg);
            SetRow(7, "READY", $"{pdbPy} — PDBFixer {pdbVerify.pdbfixer}; OpenMM {pdbVerify.openmm}", true);

            string babel = AppServices.Exists(cfg.OpenBabelPath) ? AppServices.Resolve(cfg.OpenBabelPath) : AppServices.DetectExecutable("obabel.exe");
            if (!string.IsNullOrWhiteSpace(babel))
            {
                var bv = await DependencySetupCore.VerifyOpenBabelAsync(babel, token);
                if (bv.ok) { cfg.OpenBabelPath = babel; AppServices.SaveConfig(cfg); }
                SetRow(8, bv.ok ? "READY" : "ERROR", bv.ok ? $"{babel} — {bv.version}" : bv.detail, bv.ok);
            }
            else
                SetRow(8, "MANUAL", "Open Babel was not found. Install the official Windows package, then run Tool Setup again.", false);

            var p2 = await P2RankService.EnsureInstalledAsync(reporter, token);
            if (p2.ok) { cfg.P2RankRoot = p2.root; cfg.P2RankJavaPath = P2RankService.FindBundledJava(); AppServices.SaveConfig(cfg); }
            SetRow(9, p2.ok ? "READY" : "ERROR", p2.detail, p2.ok);

            bool coreReady = rowLabels[1].status.Text == "READY" && rowLabels[2].status.Text == "READY" &&
                rowLabels[3].status.Text == "READY" && rowLabels[4].status.Text == "READY" &&
                rowLabels[5].status.Text == "READY" && rowLabels[6].status.Text == "READY" &&
                rowLabels[7].status.Text == "READY";
            current.Text = coreReady ? "Setup completed successfully. Meeko and PDBFixer/OpenMM are verified." : "Setup finished with required components missing.";
            log.AppendText(current.Text + Environment.NewLine);
        }
        catch (OperationCanceledException) { log.AppendText("Setup cancelled.\r\n"); current.Text = "Setup cancelled."; }
        catch (Exception ex) { log.AppendText("ERROR: " + ex.Message + "\r\n"); current.Text = "Setup stopped — see the error details above."; }
        finally
        {
            close.Enabled = true; start.Enabled = true; progress.Style = ProgressBarStyle.Blocks; progress.Value = 100;
            try { if (SetupCompleted != null) await SetupCompleted.Invoke(); } catch (Exception refreshError) { log.AppendText("Status refresh warning: " + refreshError.Message + Environment.NewLine); }
        }
    }
}

public static class DependencySetupCore
{
    public static string Root => Path.Combine(AppServices.ConfigDir, "Dependencies", "Python");
    public static string PrivateMeekoEnv => Path.Combine(Root, "Meeko");
    public static string PrivateMeekoPython => Path.Combine(PrivateMeekoEnv, "Scripts", "python.exe");
    public static string PrivatePdbFixerEnv => Path.Combine(Root, "PDBFixer");
    public static string PrivatePdbFixerPython => Path.Combine(PrivatePdbFixerEnv, "Scripts", "python.exe");

    private sealed record PythonCandidate(string File, string Args = "");
    private sealed record PythonInfo(string Executable, int Major, int Minor, int Patch, string Implementation, int Bits, string Platform)
    {
        public string Display => $"{Implementation} {Major}.{Minor}.{Patch} ({Bits}-bit, {Platform})";
        public bool MeetsMinimum => Major == 3 && Minor >= 10 && Bits == 64 &&
            Implementation.Equals("CPython", StringComparison.OrdinalIgnoreCase);
    }

    // Fast, offline interpreter discovery used by the rest of the application.
    // Full native-wheel compatibility is checked by FindCompatiblePythonForSetupAsync
    // when the user runs TOOL SETUP. The UI and its existing status rows are unchanged.
    public static string FindCompatiblePython()
    {
        // Keep the already-installed ELB runtime as the preferred offline choice.
        if (File.Exists(PrivateMeekoPython))
        {
            var installed = Run(PrivateMeekoPython, "-c \"import numpy, scipy, rdkit, gemmi, tqdm, meeko; print('ready')\"");
            if (installed.exit == 0) return PrivateMeekoPython;
        }

        var found = new List<PythonInfo>();
        foreach (var candidate in DiscoverPythonCandidates())
        {
            try
            {
                var r = Run(candidate.File, BuildPythonInfoArguments(candidate.Args));
                var info = ParsePythonInfo(r.stdout, r.exit);
                if (info is not null && info.MeetsMinimum && File.Exists(info.Executable))
                    found.Add(info);
            }
            catch { }
        }

        return found
            .OrderByDescending(x => x.Major)
            .ThenByDescending(x => x.Minor)
            .ThenByDescending(x => x.Patch)
            .Select(x => x.Executable)
            .FirstOrDefault() ?? "";
    }

    /// <summary>
    /// Chooses an installed interpreter only after asking pip's resolver whether
    /// the complete Windows scientific stack has compatible distributions for it.
    /// Probes use temporary virtual environments and never install into the user's
    /// global Python or alter the existing ELB environment.
    /// </summary>
    public static async Task<(string python, string detail)> FindCompatiblePythonForSetupAsync(
        IProgress<string> progress, CancellationToken token, TextBox log)
    {
        // Fast path: a fully working ELB-managed setup must remain usable offline.
        if (File.Exists(PrivateMeekoPython) && File.Exists(PrivatePdbFixerPython))
        {
            var meekoReady = await RunAsync(PrivateMeekoPython,
                "-c \"import numpy, scipy, rdkit, gemmi, tqdm, meeko; print('ready')\"", token);
            var fixerReady = await RunAsync(PrivatePdbFixerPython,
                "-c \"import pdbfixer, openmm; print('ready')\"", token);
            if (meekoReady.exit == 0 && fixerReady.exit == 0)
            {
                progress.Report("Existing ELB Python environments are already verified; reusing them.");
                return (PrivateMeekoPython, "Existing ELB Python environments verified (offline reuse).");
            }
        }

        var candidates = new List<(PythonCandidate candidate, PythonInfo info)>();
        foreach (var candidate in DiscoverPythonCandidates())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var probe = await RunAsync(candidate.File, BuildPythonInfoArguments(candidate.Args), token, TimeSpan.FromSeconds(15));
                var info = ParsePythonInfo(probe.text, probe.exit);
                if (info is null || !info.MeetsMinimum || !File.Exists(info.Executable)) continue;
                if (!candidates.Any(x => x.info.Executable.Equals(info.Executable, StringComparison.OrdinalIgnoreCase)))
                    candidates.Add((candidate, info));
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // Reuse a previously selected ELB interpreter before considering newer
        // system installs. This avoids needless environment churn on upgrades.
        string[] existingFirst = { PrivateMeekoPython, PrivatePdbFixerPython };
        candidates = candidates
            .OrderBy(x =>
            {
                int existingIndex = Array.FindIndex(existingFirst, e => e.Equals(x.info.Executable, StringComparison.OrdinalIgnoreCase));
                return existingIndex >= 0 ? existingIndex : 100;
            })
            .ThenByDescending(x => x.info.Major)
            .ThenByDescending(x => x.info.Minor)
            .ThenByDescending(x => x.info.Patch)
            .ToList();

        if (candidates.Count == 0)
            return ("", "No usable 64-bit CPython 3.10+ interpreter was found. Install 64-bit Python for Windows, then reopen TOOL SETUP.");

        var failures = new List<string>();
        foreach (var item in candidates)
        {
            token.ThrowIfCancellationRequested();
            progress.Report($"Checking {item.info.Display} against the ELB scientific package requirements…");
            string probeRoot = Path.Combine(Path.GetTempPath(), "ELB-DockTool", "PythonCompatibility", Guid.NewGuid().ToString("N"));
            string probePython = Path.Combine(probeRoot, "Scripts", "python.exe");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(probeRoot)!);
                var create = await RunAsync(item.info.Executable, $"-m venv \"{probeRoot}\"", token);
                if (create.exit != 0 || !File.Exists(probePython))
                {
                    failures.Add($"{item.info.Display}: could not create a temporary virtual environment. {create.text}");
                    continue;
                }

                var pip = await RunAsync(probePython,
                    "-m pip install --disable-pip-version-check --retries 5 --timeout 60 --upgrade pip setuptools wheel", token);
                if (pip.exit != 0)
                {
                    failures.Add($"{item.info.Display}: pip bootstrap failed. {pip.text}");
                    continue;
                }

                // These packages contain native extensions. Binary-only resolution
                // prevents accidental C/C++ compilation on machines without build tools.
                var native = await RunAsync(probePython,
                    "-m pip install --disable-pip-version-check --retries 5 --timeout 60 --dry-run --only-binary=:all: --upgrade numpy scipy rdkit gemmi openmm", token);
                if (native.exit != 0)
                {
                    failures.Add($"{item.info.Display}: no complete compatible native-wheel set was resolved. {native.text}");
                    continue;
                }

                // Pure Python packages can be installed from wheels or source, but
                // pip must still be able to resolve their dependency graph.
                var pythonOnly = await RunAsync(probePython,
                    "-m pip install --disable-pip-version-check --retries 5 --timeout 60 --dry-run --upgrade tqdm meeko pdbfixer", token);
                if (pythonOnly.exit != 0)
                {
                    failures.Add($"{item.info.Display}: Python-package dependency resolution failed. {pythonOnly.text}");
                    continue;
                }

                log.AppendText($"Compatible interpreter selected: {item.info.Display}\r\n");
                return (item.info.Executable, $"{item.info.Display} — dependency compatibility checked with pip.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failures.Add($"{item.info.Display}: {ex.Message}");
            }
            finally
            {
                try { if (Directory.Exists(probeRoot)) Directory.Delete(probeRoot, true); } catch { }
            }
        }

        string detail = "Python was detected, but pip could not resolve compatible packages for the complete ELB scientific stack on any installed interpreter. " +
            "Install a supported 64-bit CPython version, check internet access/proxy settings, and run TOOL SETUP again.";
        if (failures.Count > 0)
        {
            detail += "\r\n\r\nCompatibility checks:\r\n" + string.Join("\r\n\r\n", failures.Take(3));
            log.AppendText(string.Join("\r\n", failures) + "\r\n");
        }
        return ("", detail);
    }

    private static List<PythonCandidate> DiscoverPythonCandidates()
    {
        var candidates = new List<PythonCandidate>();
        void Add(string file, string args = "")
        {
            if (string.IsNullOrWhiteSpace(file)) return;
            if (!candidates.Any(x => x.File.Equals(file, StringComparison.OrdinalIgnoreCase) && x.Args.Equals(args, StringComparison.Ordinal)))
                candidates.Add(new PythonCandidate(file, args));
        }

        // Existing isolated ELB interpreters are candidates too. They are preferred
        // when already working so upgrades do not replace a functional environment.
        Add(PrivateMeekoPython);
        Add(PrivatePdbFixerPython);
        Add("python");
        Add("py");

        // `py -0p` lists all interpreters registered with the Windows launcher,
        // including versions newer than those known when this application was built.
        try
        {
            var launcher = Run("py", "-0p");
            foreach (var line in launcher.stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int drive = line.IndexOf(":\\", StringComparison.Ordinal);
                if (drive >= 1)
                {
                    string executable = line[(drive - 1)..].Trim().Trim('"', '\'');
                    int quote = executable.IndexOf('"');
                    if (quote >= 0) executable = executable[..quote];
                    if (File.Exists(executable)) Add(executable);
                }
            }
        }
        catch { }

        try
        {
            foreach (var f in new[] { "python.exe", "py.exe" })
            {
                var where = Run("where.exe", f);
                foreach (var path in where.stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim()).Where(File.Exists)) Add(path);
            }
        }
        catch { }

        foreach (var root in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Python"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Python"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Python")
        })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var exe in Directory.EnumerateFiles(root, "python.exe", SearchOption.AllDirectories))
                    if (!exe.Contains("Scripts", StringComparison.OrdinalIgnoreCase)) Add(exe);
            }
            catch { }
        }

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey("Software\\Python\\PythonCore");
                if (root == null) continue;
                foreach (var versionName in root.GetSubKeyNames())
                {
                    using var versionKey = root.OpenSubKey(versionName);
                    var installPath = versionKey?.GetValue("InstallPath") as string;
                    if (string.IsNullOrWhiteSpace(installPath)) continue;
                    var exe = Path.Combine(installPath, "python.exe");
                    if (File.Exists(exe)) Add(exe);
                }
            }
            catch { }
        }

        return candidates;
    }

    private static string BuildPythonInfoArguments(string prefix)
    {
        const string code = "import sys,platform,struct,json,sysconfig; print(json.dumps({'executable':sys.executable,'major':sys.version_info.major,'minor':sys.version_info.minor,'patch':sys.version_info.micro,'implementation':platform.python_implementation(),'bits':struct.calcsize('P')*8,'platform':sysconfig.get_platform()}))";
        return string.IsNullOrWhiteSpace(prefix) ? $"-c \"{code}\"" : $"{prefix} -c \"{code}\"";
    }

    private static PythonInfo? ParsePythonInfo(string output, int exitCode)
    {
        if (exitCode != 0 || string.IsNullOrWhiteSpace(output)) return null;
        foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            try
            {
                using var doc = JsonDocument.Parse(line.Trim());
                var root = doc.RootElement;
                string executable = root.GetProperty("executable").GetString() ?? "";
                string implementation = root.GetProperty("implementation").GetString() ?? "";
                string platform = root.GetProperty("platform").GetString() ?? "";
                int major = root.GetProperty("major").GetInt32();
                int minor = root.GetProperty("minor").GetInt32();
                int patch = root.GetProperty("patch").GetInt32();
                int bits = root.GetProperty("bits").GetInt32();
                if (!Path.IsPathRooted(executable)) continue;
                return new PythonInfo(executable, major, minor, patch, implementation, bits, platform);
            }
            catch { }
        }
        return null;
    }

    public static async Task PrepareMeekoEnvironmentAsync(string python, IProgress<string> progress, CancellationToken token, TextBox log)
    {
        Directory.CreateDirectory(Root);
        await EnsureEnvironmentInterpreterAsync(python, PrivateMeekoEnv, PrivateMeekoPython, token, log);
        if (!File.Exists(PrivateMeekoPython))
        {
            progress.Report("Creating the private ELB Python environment…");
            var env = await RunAsync(python, $"-m venv \"{PrivateMeekoEnv}\"", token);
            log.AppendText(env.text + Environment.NewLine);
            if (env.exit != 0 || !File.Exists(PrivateMeekoPython))
                throw new InvalidOperationException("Private ELB Python environment could not be created.\r\n" + env.text);
        }

        // Do not force a pip upgrade on every run. This lets already-verified
        // environments remain usable when a laptop is temporarily offline.
        progress.Report("Checking pip in the private ELB Python environment…");
        var pipCheck = await RunAsync(PrivateMeekoPython, "-m pip --version", token);
        if (pipCheck.exit != 0)
        {
            var ensurePip = await RunAsync(PrivateMeekoPython, "-m ensurepip --upgrade", token);
            log.AppendText(ensurePip.text + Environment.NewLine);
            if (ensurePip.exit != 0)
                throw new InvalidOperationException("pip is unavailable and could not be bootstrapped in the private ELB Python environment.\r\n" + ensurePip.text);
        }
    }

    private static async Task EnsureEnvironmentInterpreterAsync(string selectedPython, string environmentDirectory,
        string environmentPython, CancellationToken token, TextBox log)
    {
        if (!Directory.Exists(environmentDirectory)) return;
        if (!File.Exists(environmentPython))
        {
            ArchiveManagedEnvironment(environmentDirectory, log, "incomplete environment");
            return;
        }

        var selectedInfo = await GetPythonInfoAsync(selectedPython, token);
        var currentInfo = await GetPythonInfoAsync(environmentPython, token);
        if (selectedInfo is null) return;
        if (currentInfo is null || !SamePythonRuntime(selectedInfo, currentInfo))
        {
            string previousRuntime = currentInfo is null ? "unreadable interpreter" : $"{currentInfo.Major}.{currentInfo.Minor} ({currentInfo.Platform})";
            ArchiveManagedEnvironment(environmentDirectory, log,
                $"environment interpreter {previousRuntime} does not match selected {selectedInfo.Major}.{selectedInfo.Minor} ({selectedInfo.Platform})");
        }
    }

    private static bool SamePythonRuntime(PythonInfo a, PythonInfo b) =>
        a.Major == b.Major && a.Minor == b.Minor && a.Bits == b.Bits &&
        a.Implementation.Equals(b.Implementation, StringComparison.OrdinalIgnoreCase) &&
        a.Platform.Equals(b.Platform, StringComparison.OrdinalIgnoreCase);

    private static void ArchiveManagedEnvironment(string environmentDirectory, TextBox log, string reason)
    {
        if (!Directory.Exists(environmentDirectory)) return;
        string backup = environmentDirectory + ".backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
        Directory.Move(environmentDirectory, backup);
        log.AppendText($"Existing ELB-managed Python environment was preserved at {backup} ({reason}). A compatible environment will be created.\r\n");
    }

    private static async Task<PythonInfo?> GetPythonInfoAsync(string python, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(python) || !File.Exists(python)) return null;
        var result = await RunAsync(python, BuildPythonInfoArguments(""), token, TimeSpan.FromSeconds(15));
        return ParsePythonInfo(result.text, result.exit);
    }

    public static async Task<bool> EnsurePackageInMeekoEnvAsync(string python, string package, string testCode, IProgress<string> progress, CancellationToken token, TextBox log)
    {
        Directory.CreateDirectory(Root);
        if (!File.Exists(PrivateMeekoPython))
        {
            progress.Report("Creating the private ELB Python environment…");
            var env = await RunAsync(python, $"-m venv \"{PrivateMeekoEnv}\"", token);
            log.AppendText(env.text + Environment.NewLine);
            if (env.exit != 0) return false;
        }

        progress.Report($"Checking {package}…");
        string checkCode = testCode.Replace("\"", "\\\"");
        var check = await RunAsync(PrivateMeekoPython, $"-c \"{checkCode}\"", token);
        if (check.exit != 0)
        {
            progress.Report($"Downloading {package}…");
            string installArgs = package.Equals("gemmi", StringComparison.OrdinalIgnoreCase)
                || package.Equals("rdkit", StringComparison.OrdinalIgnoreCase)
                || package.Equals("numpy", StringComparison.OrdinalIgnoreCase)
                || package.Equals("scipy", StringComparison.OrdinalIgnoreCase)
                ? $"-m pip install --disable-pip-version-check --retries 5 --timeout 60 --only-binary=:all: --upgrade {package}"
                : $"-m pip install --disable-pip-version-check --retries 5 --timeout 60 --prefer-binary --upgrade {package}";
            var install = await RunAsync(PrivateMeekoPython, installArgs, token);
            log.AppendText(install.text + Environment.NewLine);
            if (install.exit != 0) return false;
        }

        progress.Report($"Testing {package}…");
        var verify = await RunAsync(PrivateMeekoPython, $"-c \"{checkCode}\"", token);
        if (verify.exit != 0)
        {
            log.AppendText(verify.text + Environment.NewLine);
            return false;
        }
        return true;
    }

    public static async Task EnsurePdbFixerAsync(string python, IProgress<string> progress, CancellationToken token, TextBox log)
    {
        Directory.CreateDirectory(Root);
        if (Directory.Exists(PrivatePdbFixerEnv) && !File.Exists(PrivatePdbFixerPython))
            ArchiveManagedEnvironment(PrivatePdbFixerEnv, log, "incomplete PDBFixer environment");

        progress.Report("Checking PDBFixer / OpenMM in the private environment…");
        var check = File.Exists(PrivatePdbFixerPython)
            ? await RunAsync(PrivatePdbFixerPython, "-c \"import pdbfixer, openmm; print('ready')\"", token)
            : (exit: -1, text: "PDBFixer environment is not created.");

        if (check.exit != 0 && Directory.Exists(PrivatePdbFixerEnv))
        {
            // A previous environment may have been created with a Python version
            // whose OpenMM wheels are unavailable. Preserve it before rebuilding.
            var currentInfo = File.Exists(PrivatePdbFixerPython) ? await GetPythonInfoAsync(PrivatePdbFixerPython, token) : null;
            var selectedInfo = await GetPythonInfoAsync(python, token);
            if (selectedInfo is not null && (currentInfo is null || !SamePythonRuntime(currentInfo, selectedInfo)))
            {
                ArchiveManagedEnvironment(PrivatePdbFixerEnv, log, "PDBFixer/OpenMM runtime is incompatible with the selected interpreter");
                check = (-1, "Previous environment preserved; a new compatible environment will be created.");
            }
        }

        if (!File.Exists(PrivatePdbFixerPython))
        {
            progress.Report("Creating a private PDBFixer / OpenMM Python environment…");
            var env = await RunAsync(python, $"-m venv \"{PrivatePdbFixerEnv}\"", token);
            log.AppendText(env.text + Environment.NewLine);
            if (env.exit != 0 || !File.Exists(PrivatePdbFixerPython))
                throw new InvalidOperationException("Could not create the isolated PDBFixer environment.\r\n" + env.text);
        }

        if (check.exit != 0)
        {
            progress.Report("Preparing pip and installing PDBFixer / OpenMM…");
            var pipCheck = await RunAsync(PrivatePdbFixerPython, "-m pip --version", token);
            if (pipCheck.exit != 0)
            {
                var ensurePip = await RunAsync(PrivatePdbFixerPython, "-m ensurepip --upgrade", token);
                log.AppendText(ensurePip.text + Environment.NewLine);
                if (ensurePip.exit != 0) throw new InvalidOperationException("pip could not be bootstrapped in the private PDBFixer environment.\r\n" + ensurePip.text);
            }

            // OpenMM contains native binaries: never let pip attempt an unsupported source build.
            var openmm = await RunAsync(PrivatePdbFixerPython,
                "-m pip install --disable-pip-version-check --retries 5 --timeout 60 --only-binary=:all: --upgrade openmm", token);
            log.AppendText(openmm.text + Environment.NewLine);
            if (openmm.exit != 0)
                throw new InvalidOperationException("No compatible OpenMM wheel was found for this Python/Windows architecture. The compatibility pre-check should normally catch this; review the Python and pip output below.\r\n" + openmm.text);

            var fixer = await RunAsync(PrivatePdbFixerPython,
                "-m pip install --disable-pip-version-check --retries 5 --timeout 60 --prefer-binary --upgrade pdbfixer", token);
            log.AppendText(fixer.text + Environment.NewLine);
            if (fixer.exit != 0) throw new InvalidOperationException("PDBFixer installation failed.\r\n" + fixer.text);
        }

        var verify = await RunAsync(PrivatePdbFixerPython, "-c \"import pdbfixer, openmm; print('ready')\"", token);
        if (verify.exit != 0) throw new InvalidOperationException("PDBFixer/OpenMM verification failed.\r\n" + verify.text);
        try { var c = AppServices.LoadConfig(); c.PdbFixerManagedEnvironment = PrivatePdbFixerEnv; c.MeekoPythonPath = PrivateMeekoPython; AppServices.SaveConfig(c); } catch { }
    }

    public static async Task<(bool ok, string pdbfixer, string openmm, string detail)> VerifyPdbFixerAsync(string python, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(python) || !File.Exists(python))
            return (false, "", "", "Private PDBFixer Python interpreter is missing: " + python);
        var r = await RunAsync(python,
            "-c \"import importlib.metadata as m; import pdbfixer, openmm; print(m.version('pdbfixer')); print(openmm.version.version)\"", token);
        if (r.exit != 0) return (false, "", "", r.text);
        var lines = r.text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        return lines.Length >= 2 ? (true, lines[0].Trim(), lines[1].Trim(), "") : (false, "", "", "Version verification returned incomplete output: " + r.text);
    }

    public static async Task<(bool ok, string version, string detail)> VerifyOpenBabelAsync(string exe, CancellationToken token)
    {
        var r = await RunAsync(exe, "--version", token);
        if (r.exit != 0) return (false, "", "Open Babel was found but could not be started.\r\n" + r.text);
        string line = r.text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(x => x.Contains("Open Babel", StringComparison.OrdinalIgnoreCase)) ?? r.text;
        return (true, line.Trim(), "");
    }

    static async Task<(int exit, string text)> RunAsync(string file, string args, CancellationToken token, TimeSpan? timeoutDuration = null)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = AppServices.BaseDir
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + file);
        Task<string> so = p.StandardOutput.ReadToEndAsync();
        Task<string> se = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(timeoutDuration ?? TimeSpan.FromMinutes(20));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try
        {
            await Task.WhenAll(so, se, p.WaitForExitAsync(linked.Token));
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { await p.WaitForExitAsync(); } catch { }
            try { await Task.WhenAll(so, se); } catch { }
            if (token.IsCancellationRequested) throw;
            throw new TimeoutException($"The dependency process '{Path.GetFileName(file)}' exceeded its {timeoutDuration ?? TimeSpan.FromMinutes(20)} time limit.");
        }
        return (p.ExitCode, (so.Result + "\n" + se.Result).Trim());
    }

    static (int exit, string stdout) Run(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = AppServices.BaseDir
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "");
            Task<string> stdout = p.StandardOutput.ReadToEndAsync();
            Task<string> stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(8000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.WaitForExit(2000); } catch { }
                return (-1, "Process timed out: " + file);
            }
            Task.WaitAll(new Task[] { stdout, stderr }, 2000);
            return (p.ExitCode, stdout.IsCompletedSuccessfully ? stdout.Result : "");
        }
        catch { return (-1, ""); }
    }
}


internal static class AppUninstaller
{
    public static void ConfirmAndSchedule(Form owner)
    {
        string baseDir = Path.GetFullPath(AppServices.BaseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string appData = Path.GetFullPath(AppServices.ConfigDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string localData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ELB-DockTool").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Safety guard: never allow the self-removal routine to target a drive root.
        if (string.IsNullOrWhiteSpace(baseDir) || string.Equals(baseDir, Path.GetPathRoot(baseDir)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(owner, "ELB DockTool could not safely determine its application folder, so uninstall was cancelled.", "ELB DockTool — Uninstall", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        DialogResult answer = MessageBox.Show(
            owner,
            "Uninstall ELB DockTool completely?\r\n\r\n" +
            "This removes the ELB application folder and ELB-managed data, including:\r\n" +
            "• downloaded/created project data\r\n" +
            "• private Python environments\r\n" +
            "• P2Rank and private Java files\r\n" +
            "• ELB settings, caches, logs, and voice data\r\n\r\n" +
            "It does NOT uninstall Python, Java, or Open Babel that you installed separately in Windows.\r\n\r\n" +
            "This action cannot be undone.",
            "ELB DockTool — Uninstall",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (answer != DialogResult.Yes) return;

        try
        {
            string script = Path.Combine(Path.GetTempPath(), "ELB_DockTool_Uninstall_" + Guid.NewGuid().ToString("N") + ".bat");
            int pid = Environment.ProcessId;
            static string Q(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
            var lines = new List<string>
            {
                "@echo off",
                "setlocal",
                "timeout /t 2 /nobreak >nul",
                $"taskkill /PID {pid} /T /F >nul 2>&1",
                "timeout /t 2 /nobreak >nul",
                $"for /L %%N in (1,1,12) do (rmdir /s /q {Q(baseDir)} >nul 2>&1 & if not exist {Q(baseDir)} goto BASE_DONE & timeout /t 1 /nobreak >nul)",
                ":BASE_DONE",
                $"rmdir /s /q {Q(appData)} >nul 2>&1",
                $"rmdir /s /q {Q(localData)} >nul 2>&1",
                "del \"%~f0\" >nul 2>&1"
            };
            File.WriteAllLines(script, lines, new System.Text.UTF8Encoding(false));
            var psi = new ProcessStartInfo("cmd.exe", $"/c start \"\" /min \"{script}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath()
            };
            Process.Start(psi);
            Application.Exit();
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, "Uninstall could not be started safely.\r\n\r\n" + ex.Message, "ELB DockTool — Uninstall", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
