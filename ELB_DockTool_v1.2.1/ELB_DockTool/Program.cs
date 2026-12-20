using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.IO;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;
using System.Threading;
using System.Text.RegularExpressions;
using System.ComponentModel;
using System.Drawing;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ELB_DockTool;

internal static class Program
{
    public const string AppVersion = "v1.2.1";
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => MessageBox.Show(
            e.Exception.Message + "\n\n" + e.Exception.StackTrace,
            "ELB DockTool — Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                MessageBox.Show(ex.Message + "\n\n" + ex.StackTrace, "ELB DockTool — Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };

        // Verify the password first. Show the original ELB-DOCK welcome intro only after successful verification.
        using var login = new LoginForm();
        if (login.ShowDialog() != DialogResult.OK) return;

        using var intro = new WelcomeForm();
        intro.ShowDialog();

        Application.Run(new MainForm());
    }
}

public sealed class AppConfig
{
    public string VinaPath { get; set; } = "vina.exe";
    public string VinaSplitPath { get; set; } = "vina_split.exe";
    public string OpenBabelPath { get; set; } = "";
    // Meeko is used for modern Vina-compatible receptor parameterization.
    // The Python interpreter is kept external so the separately licensed Meeko component
    // remains an independent third-party dependency.
    public string MeekoPythonPath { get; set; } = "";
    // Separate Python interpreter used only by PaDELPy; does not alter Meeko configuration.
    public string PaDEL_PythonPath { get; set; } = "";
    // This is only set when ELB creates its own isolated PDBFixer environment.
    // A global/user Python installation is never marked as ELB-owned.
    public string PdbFixerManagedEnvironment { get; set; } = "";
    public string P2RankRoot { get; set; } = "";
    public string P2RankJavaPath { get; set; } = "";
    public string OutputFolder { get; set; } = "output";
    public bool ThemeDark { get; set; } = false;
}

public static class AppServices
{
    public static readonly string BaseDir = AppContext.BaseDirectory;
    public static readonly string ConfigDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ELB_DockTool");
    public static readonly string ConfigFile = Path.Combine(ConfigDir, "settings.json");

    public static AppConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigFile))
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigFile)) ?? new AppConfig();
        }
        catch { }
        return new AppConfig();
    }

    public static void SaveConfig(AppConfig c)
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(ConfigFile, JsonSerializer.Serialize(c, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(BaseDir, path));
    }

    public static bool Exists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(Resolve(path));

    public static string DetectExecutable(string fileName)
    {
        string[] roots =
        {
            BaseDir,
            Path.Combine(BaseDir, "dist"),
            Path.Combine(BaseDir, "tools"),
            Path.Combine(BaseDir, "bin")
        };

        foreach (var root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                string direct = Path.Combine(root, fileName);
                if (File.Exists(direct)) return direct;
                var found = Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
            catch { }
        }

        try
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), fileName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        catch { }

        return "";
    }
}

public sealed record PdbFixerStatus(
    string State, string Detail, string Python, string PythonVersion,
    string PdbFixerVersion, string OpenMmVersion, bool IsManaged, bool IsUsable)
{
    public static PdbFixerStatus NotInstalled(string detail) =>
        new("NOT INSTALLED", detail, "", "", "", "", false, false);
}

public sealed class GridSpec
{
    public decimal CenterX { get; set; }
    public decimal CenterY { get; set; }
    public decimal CenterZ { get; set; }
    public decimal SizeX { get; set; } = 20;
    public decimal SizeY { get; set; } = 20;
    public decimal SizeZ { get; set; } = 20;
}


public readonly record struct AtomPoint(double X, double Y, double Z, string Element, bool IsBackbone);
public readonly record struct BackbonePoint(double X, double Y, double Z, string Chain, int ResidueNumber, string ResidueName);

public sealed class Grid3DViewerForm : Form
{
    readonly GridSpec grid;
    readonly ProteinGrid3DView view;
    public Task CleanupTask => view.CleanupTask;
    readonly Color bg, panelBg, panel2, border, purple, textColor, muted;
    readonly Label values;
    NumericUpDown? centerXInput, centerYInput, centerZInput;
    NumericUpDown? sizeXInput, sizeYInput, sizeZInput;
    bool updatingGridInputs;
    bool gridWhiteBackground = true;
    string gridOpacityMode = "Transparent";
    string gridColourMode = "Purple";
    bool gridMoveEnabled;

    public Grid3DViewerForm(string receptorPath, GridSpec grid, Color bg, Color panelBg, Color panel2, Color border, Color purple, Color textColor, Color muted)
    {
        this.grid = grid; this.bg = bg; this.panelBg = panelBg; this.panel2 = panel2;
        this.border = border; this.purple = purple; this.textColor = textColor; this.muted = muted;

        Text = $"ELB DockTool {Program.AppVersion} — 3D Grid Viewer";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1220, 800);
        MinimumSize = new Size(980, 680);
        BackColor = bg;
        ForeColor = textColor;
        Font = new Font("Segoe UI", 9.5F);

        var header = new Panel { Dock = DockStyle.Top, Height = 92, BackColor = panelBg, Padding = new Padding(18, 12, 18, 10) };
        var title = new Label { Text = "3D Grid Visualization", Font = new Font("Segoe UI", 16F, FontStyle.Bold), ForeColor = textColor, AutoSize = true, Location = new Point(18, 10) };
        var file = new Label { Text = Path.GetFileName(receptorPath), Font = new Font("Segoe UI", 9.5F), ForeColor = muted, AutoEllipsis = true, Location = new Point(19, 43), Size = new Size(430, 25) };
        values = new Label { Text = GridText(), Font = new Font("Consolas", 9F), ForeColor = textColor, AutoEllipsis = true, Location = new Point(455, 45), Size = new Size(700, 25) };
        header.Controls.Add(title); header.Controls.Add(file); header.Controls.Add(values);

        view = new ProteinGrid3DView(receptorPath, grid, bg, panel2, border, purple, textColor, muted) { Dock = DockStyle.Fill };
        view.GridMoved += OnGridMoved;

        var controls = BuildGridControls(receptorPath);
        // Grid edits are committed continuously. Closing the viewer (X or CLOSE)
        // must never require APPLY / FIT GRID to preserve the final coordinates.
        FormClosing += (_, _) => RefreshGrid();
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 50, BackColor = panelBg, Padding = new Padding(14, 8, 14, 8) };
        var hint = new Label { Text = "Drag = rotate   •   Shift + drag = pan   •   Wheel = zoom   •   R = reset   •   F = fit", AutoSize = true, ForeColor = muted, Location = new Point(16, 15) };
        var close = new Button { Text = "CLOSE", Size = new Size(95, 30), Anchor = AnchorStyles.Top | AnchorStyles.Right, Location = new Point(990, 9), FlatStyle = FlatStyle.Flat, BackColor = panel2, ForeColor = textColor };
        close.FlatAppearance.BorderColor = border; close.Click += (_, _) => Close();
        footer.Controls.Add(hint); footer.Controls.Add(close);
        footer.Resize += (_, _) => close.Left = footer.ClientSize.Width - close.Width - 14;

        Controls.Add(view); Controls.Add(controls); Controls.Add(footer); Controls.Add(header);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.R) view.ResetView(); else if (e.KeyCode == Keys.F) view.FitView(); };
        Resize += (_, _) => { if (ClientSize.Width > 1100) values.Width = ClientSize.Width - values.Left - 30; };
    }

    string GridText() =>
        $"Center  X {grid.CenterX:0.00}   Y {grid.CenterY:0.00}   Z {grid.CenterZ:0.00}     |     Size  X {grid.SizeX:0.00}   Y {grid.SizeY:0.00}   Z {grid.SizeZ:0.00} Å";

    Panel BuildGridControls(string receptorPath)
    {
        var panel = new Panel
        {
            Dock = DockStyle.Right, Width = 330, BackColor = panelBg,
            Padding = new Padding(16, 14, 16, 10)
        };
        panel.Paint += (_, e) => { using var p = new Pen(border); e.Graphics.DrawLine(p, 0, 0, 0, panel.Height); };

        var heading = new Label
        {
            Text = "GRID CONTROL", ForeColor = textColor,
            Font = new Font("Segoe UI", 11F, FontStyle.Bold),
            Location = new Point(16, 12), Size = new Size(295, 28)
        };
        panel.Controls.Add(heading);

        var centerBox = new GroupBox
        {
            Text = "Grid center (Å)", ForeColor = textColor,
            Location = new Point(12, 54), Size = new Size(302, 112)
        };
        centerXInput = AddGridNumber(centerBox, "X", grid.CenterX, 10, 24, v => { grid.CenterX = v; RefreshGrid(); });
        centerYInput = AddGridNumber(centerBox, "Y", grid.CenterY, 96, 24, v => { grid.CenterY = v; RefreshGrid(); });
        centerZInput = AddGridNumber(centerBox, "Z", grid.CenterZ, 182, 24, v => { grid.CenterZ = v; RefreshGrid(); });
        panel.Controls.Add(centerBox);

        var sizeBox = new GroupBox
        {
            Text = "Grid box size (Å)", ForeColor = textColor,
            Location = new Point(12, 174), Size = new Size(302, 112)
        };
        sizeXInput = AddGridNumber(sizeBox, "X", grid.SizeX, 10, 24, v => { if (v > 0) { grid.SizeX = v; RefreshGrid(); } });
        sizeYInput = AddGridNumber(sizeBox, "Y", grid.SizeY, 96, 24, v => { if (v > 0) { grid.SizeY = v; RefreshGrid(); } });
        sizeZInput = AddGridNumber(sizeBox, "Z", grid.SizeZ, 182, 24, v => { if (v > 0) { grid.SizeZ = v; RefreshGrid(); } });
        panel.Controls.Add(sizeBox);

        var manual = MakeViewerButton("FIT VIEW", 260);
        manual.Location = new Point(24, 296);
        manual.Click += (_, _) => { RefreshGrid(); view.FitView(); };
        panel.Controls.Add(manual);

        var styleLabel = new Label { Text = "Protein representation", ForeColor = textColor, Location = new Point(24, 340), Size = new Size(290, 22) };
        panel.Controls.Add(styleLabel);
        var style = new ComboBox { Location = new Point(24, 364), Size = new Size(290, 31), DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.White, ForeColor = textColor, FlatStyle = FlatStyle.Flat };
        style.Items.AddRange(new object[] { "Ribbon", "Backbone Trace", "Atoms" });
        style.SelectedIndex = 0;
        style.SelectedIndexChanged += (_, _) =>
        {
            var selectedStyle = style.SelectedIndex switch
            {
                1 => "Backbone",
                2 => "Atoms",
                _ => "Ribbon"
            };
            view.SetProteinStyle(selectedStyle);
        };
        panel.Controls.Add(style);

        var colourLabel = new Label { Text = "Colour", ForeColor = textColor, Location = new Point(24, 400), Size = new Size(65, 22) };
        panel.Controls.Add(colourLabel);
        var colour = new ComboBox { Location = new Point(88, 396), Size = new Size(226, 31), DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.White, ForeColor = textColor, FlatStyle = FlatStyle.Flat };
        colour.Items.AddRange(new object[] { "Spectrum", "Uniform" });
        colour.SelectedIndex = 0;
        colour.SelectedIndexChanged += (_, _) => view.SetProteinColourMode(colour.SelectedIndex == 0 ? "Spectrum" : "Uniform");
        panel.Controls.Add(colour);

        var background = MakeViewerButton("DARK BG", 140);
        background.Location = new Point(24, 434);
        background.ForeColor = textColor;
        background.Click += (_, _) =>
        {
            gridWhiteBackground = !gridWhiteBackground;
            Color next = gridWhiteBackground ? Color.White : Color.FromArgb(7, 11, 19);
            view.SetBackground(next);
            background.Text = gridWhiteBackground ? "DARK BG" : "WHITE BG";
            background.ForeColor = gridWhiteBackground ? textColor : Color.White;
            background.BackColor = panel2;
        };
        panel.Controls.Add(background);

        var gridStyleLabel = new Label { Text = "Grid box appearance", ForeColor = textColor, Location = new Point(24, 476), Size = new Size(290, 22) };
        panel.Controls.Add(gridStyleLabel);

        var gridColour = new ComboBox { Location = new Point(24, 500), Size = new Size(136, 30), DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.White, ForeColor = textColor, FlatStyle = FlatStyle.Flat };
        gridColour.Items.AddRange(new object[] { "Purple", "Cyan", "Gold", "Green", "Red", "White" });
        gridColour.SelectedItem = gridColourMode;
        gridColour.SelectedIndexChanged += (_, _) => { gridColourMode = gridColour.SelectedItem?.ToString() ?? "Purple"; view.SetGridAppearance(gridColourMode, gridOpacityMode); };
        panel.Controls.Add(gridColour);

        var gridOpacity = new ComboBox { Location = new Point(178, 500), Size = new Size(136, 30), DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.White, ForeColor = textColor, FlatStyle = FlatStyle.Flat };
        gridOpacity.Items.AddRange(new object[] { "Opaque", "Transparent" });
        gridOpacity.SelectedItem = gridOpacityMode;
        gridOpacity.SelectedIndexChanged += (_, _) => { gridOpacityMode = gridOpacity.SelectedItem?.ToString() ?? "Transparent"; view.SetGridAppearance(gridColourMode, gridOpacityMode); };
        panel.Controls.Add(gridOpacity);

        var moveGrid = MakeViewerButton("MOVE GRID: OFF", 290);
        moveGrid.Location = new Point(24, 536);
        moveGrid.Click += (_, _) =>
        {
            gridMoveEnabled = !gridMoveEnabled;
            moveGrid.Text = gridMoveEnabled ? "MOVE GRID: ON" : "MOVE GRID: OFF";
            moveGrid.BackColor = gridMoveEnabled ? Color.FromArgb(45, 32, 70) : panel2;
            moveGrid.ForeColor = gridMoveEnabled ? Color.White : textColor;
            view.SetGridMoveMode(gridMoveEnabled);
        };
        panel.Controls.Add(moveGrid);

        var auto = MakeViewerButton("AUTO-GRID FROM NATIVE LIGAND", 290);
        auto.Location = new Point(24, 578);
        auto.Click += (_, _) => AutoGridFromLigand();
        panel.Controls.Add(auto);

        var residueLabel = new Label { Text = "Select amino acid / residue", ForeColor = textColor, Location = new Point(24, 622), Size = new Size(290, 24) };
        panel.Controls.Add(residueLabel);

        var residues = new ComboBox
        {
            Location = new Point(24, 648), Size = new Size(290, 32),
            DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.White,
            ForeColor = textColor, FlatStyle = FlatStyle.Flat
        };
        // Keep the viewer completely unchanged while the dropdown is being used.
        // Choosing a residue only records the pending selection; the grid and
        // highlight are changed only when the explicit button below is clicked.
        residues.Items.Add("None");
        foreach (var r in ProteinGrid3DView.ReadResidueCenters(receptorPath))
            residues.Items.Add(r);
        residues.SelectedIndex = 0;
        panel.Controls.Add(residues);
        residues.SelectedIndexChanged += (_, _) =>
        {
            // Intentionally no viewer/grid update here. Selection is a pending
            // choice until the user presses CENTER + HIGHLIGHT SELECTED.
        };

        var centerResidue = MakeViewerButton("CENTER + HIGHLIGHT SELECTED", 260);
        centerResidue.Location = new Point(24, 722);
        centerResidue.Click += (_, _) =>
        {
            if (residues.SelectedItem is ProteinGrid3DView.ResidueCenter r)
            {
                view.SetSelectedResidue(r);
                grid.CenterX = (decimal)r.X;
                grid.CenterY = (decimal)r.Y;
                grid.CenterZ = (decimal)r.Z;
                RefreshGrid();
                view.FitView();
            }
            else
            {
                // None is also an explicit action: clear the highlight without
                // changing the current grid coordinates.
                view.SetSelectedResidue(null);
                RefreshGrid();
            }
        };
        panel.Controls.Add(centerResidue);

        var note = new Label
        {
            Text = "Choose a residue first. Nothing moves or highlights until you click CENTER + HIGHLIGHT SELECTED. MOVE GRID ON: drag = move grid X/Y, Shift + drag = move grid Z. MOVE GRID OFF: drag = rotate, Shift + drag = pan, wheel = zoom.",
            ForeColor = muted, Location = new Point(24, 766), Size = new Size(290, 72)
        };
        panel.Controls.Add(note);
        return panel;
    }

    Button MakeViewerButton(string text, int width)
    {
        var b = new Button
        {
            Text = text, Size = new Size(width, 36), FlatStyle = FlatStyle.Flat,
            BackColor = panel2, ForeColor = textColor, Font = new Font("Segoe UI", 8.5F, FontStyle.Bold)
        };
        b.FlatAppearance.BorderColor = border;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(226, 228, 234);
        return b;
    }

    NumericUpDown AddGridNumber(Control parent, string label, decimal value, int x, int y, Action<decimal> changed)
    {
        var l = new Label { Text = label, ForeColor = muted, Location = new Point(x, y), Size = new Size(72, 20) };
        var n = new NumericUpDown
        {
            Value = Math.Max(-10000, Math.Min(10000, value)),
            Minimum = -10000, Maximum = 10000, DecimalPlaces = 2, Increment = 0.5M,
            Size = new Size(78, 27), Location = new Point(x, y + 22),
            BackColor = Color.White, ForeColor = textColor,
            BorderStyle = BorderStyle.FixedSingle
        };
        n.ValueChanged += (_, _) => { if (!updatingGridInputs) changed(n.Value); };
        parent.Controls.Add(l); parent.Controls.Add(n);
        return n;
    }

    void OnGridMoved(decimal x, decimal y, decimal z)
    {
        if (IsDisposed || Disposing) return;
        grid.CenterX = x;
        grid.CenterY = y;
        grid.CenterZ = z;
        RefreshGrid(false);
    }

    void RefreshGrid(bool syncViewer = true)
    {
        values.Text = GridText();
        if (!updatingGridInputs)
        {
            updatingGridInputs = true;
            try
            {
                if (centerXInput != null) centerXInput.Value = Math.Max(centerXInput.Minimum, Math.Min(centerXInput.Maximum, grid.CenterX));
                if (centerYInput != null) centerYInput.Value = Math.Max(centerYInput.Minimum, Math.Min(centerYInput.Maximum, grid.CenterY));
                if (centerZInput != null) centerZInput.Value = Math.Max(centerZInput.Minimum, Math.Min(centerZInput.Maximum, grid.CenterZ));
                if (sizeXInput != null) sizeXInput.Value = Math.Max(sizeXInput.Minimum, Math.Min(sizeXInput.Maximum, grid.SizeX));
                if (sizeYInput != null) sizeYInput.Value = Math.Max(sizeYInput.Minimum, Math.Min(sizeYInput.Maximum, grid.SizeY));
                if (sizeZInput != null) sizeZInput.Value = Math.Max(sizeZInput.Minimum, Math.Min(sizeZInput.Maximum, grid.SizeZ));
            }
            finally { updatingGridInputs = false; }
        }
        if (syncViewer) view.SyncGrid();
    }

    void AutoGridFromLigand()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Select native ligand for automatic grid",
            Filter = "Molecule files|*.pdb;*.pdbqt;*.mol2;*.sdf;*.mol;*.xyz|All files|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var coords = ProteinGrid3DView.ReadCoordinates(dlg.FileName);
            if (coords.Count == 0) throw new Exception("No atom coordinates were found in the selected ligand.");

            double minX = coords.Min(a => a.X), maxX = coords.Max(a => a.X);
            double minY = coords.Min(a => a.Y), maxY = coords.Max(a => a.Y);
            double minZ = coords.Min(a => a.Z), maxZ = coords.Max(a => a.Z);
            const double padding = 4.0;

            grid.CenterX = (decimal)((minX + maxX) / 2.0);
            grid.CenterY = (decimal)((minY + maxY) / 2.0);
            grid.CenterZ = (decimal)((minZ + maxZ) / 2.0);
            grid.SizeX = (decimal)Math.Max(8, (maxX - minX) + padding);
            grid.SizeY = (decimal)Math.Max(8, (maxY - minY) + padding);
            grid.SizeZ = (decimal)Math.Max(8, (maxZ - minZ) + padding);

            RefreshGrid();
            view.FitView();
            MessageBox.Show(
                $"Automatic grid created from:\n{Path.GetFileName(dlg.FileName)}\n\n" +
                $"Center: {grid.CenterX:0.00}, {grid.CenterY:0.00}, {grid.CenterZ:0.00} Å\n" +
                $"Size:   {grid.SizeX:0.00}, {grid.SizeY:0.00}, {grid.SizeZ:0.00} Å\n\n" +
                "A 4 Å padding was added around the ligand bounds.",
                "ELB DockTool — Auto Grid", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not calculate the ligand grid:\n\n" + ex.Message,
                "ELB DockTool — Auto Grid", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
public sealed class ProteinGrid3DView : UserControl
{
    readonly string receptorPath;
    readonly GridSpec grid;
    readonly Color initialBackground;
    readonly Color panelColor, borderColor, purpleColor, textColor, mutedColor;
    readonly WebView2 web = new() { Dock = DockStyle.Fill };
    readonly CancellationTokenSource lifetimeCts = new();
    string? sessionDir;
    Task initializationTask = Task.CompletedTask;
    public Task CleanupTask { get; private set; } = Task.CompletedTask;
    bool ready;
    Color currentBackground;
    string proteinStyle = "Ribbon";
    string proteinColourMode = "Spectrum";
    // Viewer-local grid appearance state. Keep this inside the WebView control
    // so ApplyStateAsync never depends on Grid3DViewerForm implementation details.
    string gridColourMode = "Purple";
    string gridOpacityMode = "Transparent";
    bool gridMoveEnabled;
    ResidueCenter? selectedResidue;
    public event Action<decimal, decimal, decimal>? GridMoved;

    public ProteinGrid3DView(string receptorPath, GridSpec grid, Color bg, Color panel, Color border, Color purple, Color textColor, Color muted)
    {
        this.receptorPath = receptorPath;
        this.grid = grid;
        initialBackground = bg;
        currentBackground = bg;
        panelColor = panel;
        borderColor = border;
        purpleColor = purple;
        this.textColor = textColor;
        mutedColor = muted;

        Dock = DockStyle.Fill;
        BackColor = bg;
        Controls.Add(web);
        HandleDestroyed += (_, _) =>
        {
            try { lifetimeCts.Cancel(); } catch { }
            CleanupTask = ShutdownAsync();
        };
        HandleCreated += (_, _) => initializationTask = InitializeAfterHandleAsync();
    }

    public readonly record struct ResidueCenter(string Name, string Chain, int Number, double X, double Y, double Z)
    {
        public override string ToString() => string.IsNullOrWhiteSpace(Chain) ? $"{Name} {Number}" : $"{Chain}: {Name} {Number}";
    }

    bool initializationStarted;
    async Task InitializeAfterHandleAsync()
    {
        if (initializationStarted || IsDisposed) return;
        initializationStarted = true;
        try
        {
            await InitializeAsync(lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            // The parent operation closed this grid viewer while its WebView session was initializing.
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                MessageBox.Show(FindForm(), "The 3Dmol.js grid viewer could not be initialized.\n\n" + ex.Message,
                    "3D Grid Viewer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    async Task InitializeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(receptorPath))
            throw new FileNotFoundException("The selected receptor file could not be found.", receptorPath);

        string ext = Path.GetExtension(receptorPath);
        if (!ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".ent", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".pdbqt", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected receptor must be a PDB, ENT, or PDBQT structure file.");

        sessionDir = Path.Combine(AppServices.BaseDir, "workspace", "grid_viewer", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionDir);

        // IMPORTANT: never modify the user's prepared receptor on disk.
        // 3Dmol.js is a visualization layer only. PDBQT is converted in-memory
        // to a temporary PDB representation that contains the same atom/residue
        // coordinates. The original PDBQT remains untouched and is still used
        // by the docking workflow.
        string sourceText = await File.ReadAllTextAsync(receptorPath, token);
        token.ThrowIfCancellationRequested();
        string pdb;
        if (ext.Equals(".pdbqt", StringComparison.OrdinalIgnoreCase))
        {
            // Prepared receptors created by ELB/Meeko already have a matching
            // visualization PDB beside the docking PDBQT (the same PDB that the
            // existing Receptor Inspection viewer uses). Prefer that exact PDB
            // for visualization so 3Dmol.js receives the full receptor structure
            // instead of a lossy PDBQT text conversion. The docking PDBQT is never
            // changed or replaced.
            string siblingPdb = Path.ChangeExtension(receptorPath, ".pdb");
            if (File.Exists(siblingPdb))
            {
                pdb = await File.ReadAllTextAsync(siblingPdb, token);
                token.ThrowIfCancellationRequested();
                if (!Regex.IsMatch(pdb, @"(?m)^(ATOM  |HETATM)", RegexOptions.CultureInvariant))
                    pdb = ConvertPdbqtToPdbForViewer(sourceText);
            }
            else
            {
                pdb = ConvertPdbqtToPdbForViewer(sourceText);
            }
        }
        else
        {
            pdb = sourceText;
        }
        if (string.IsNullOrWhiteSpace(pdb) ||
            !Regex.IsMatch(pdb, @"(?m)^(ATOM  |HETATM)", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("No ATOM/HETATM coordinates were found in the prepared receptor.");
        token.ThrowIfCancellationRequested();
        await File.WriteAllTextAsync(
            Path.Combine(sessionDir, "session-data.js"),
            "window.ELB_GRID_PDB=" + JsonSerializer.Serialize(pdb) + ";", token);
        await File.WriteAllTextAsync(Path.Combine(sessionDir, "index.html"), BuildHtml(), token);

        token.ThrowIfCancellationRequested();
        await web.EnsureCoreWebView2Async();
        token.ThrowIfCancellationRequested();
        if (IsDisposed) return;
        web.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        web.CoreWebView2.Settings.AreDevToolsEnabled = false;
        web.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "grid-viewer.elb-docktool", sessionDir,
            CoreWebView2HostResourceAccessKind.Allow);
        web.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
        web.Source = new Uri("https://grid-viewer.elb-docktool/index.html");
    }

    static string ConvertPdbqtToPdbForViewer(string text)
    {
        var output = new StringBuilder();
        int written = 0;

        foreach (string raw in text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            if (raw.Length < 54) continue;
            string record = Slice(raw, 0, 6).Trim().ToUpperInvariant();
            if (record != "ATOM" && record != "HETATM") continue;

            if (!double.TryParse(Slice(raw, 30, 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                !double.TryParse(Slice(raw, 38, 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
                !double.TryParse(Slice(raw, 46, 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
                continue;

            string atomName = Slice(raw, 12, 4).Trim();
            string altLoc = Slice(raw, 16, 1);
            string resName = Slice(raw, 17, 3).Trim();
            string chain = Slice(raw, 21, 1);
            string resSeq = Slice(raw, 22, 4).Trim();
            string iCode = Slice(raw, 26, 1);
            string element = Slice(raw, 76, 2).Trim();

            // PDBQT atom type is commonly the final token (e.g. C, N, OA).
            // Use it only when the normal PDB element column is absent.
            if (string.IsNullOrWhiteSpace(element))
            {
                string[] tokens = Regex.Split(raw.Trim(), @"\s+");
                if (tokens.Length > 0)
                {
                    string candidate = tokens[^1];
                    candidate = new string(candidate.Where(char.IsLetter).ToArray());
                    if (!string.IsNullOrWhiteSpace(candidate))
                        element = candidate.Length >= 2 &&
                                  (candidate.StartsWith("Cl", StringComparison.OrdinalIgnoreCase) ||
                                   candidate.StartsWith("Br", StringComparison.OrdinalIgnoreCase))
                            ? candidate[..2]
                            : candidate[..1];
                }
            }
            if (string.IsNullOrWhiteSpace(element))
                element = "C";
            element = element.Length > 2 ? element[..2] : element;

            int serial = written + 1;
            if (int.TryParse(Slice(raw, 6, 5).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSerial))
                serial = Math.Max(1, parsedSerial);

            string serialText = Math.Min(serial, 99999).ToString(CultureInfo.InvariantCulture).PadLeft(5);
            string atomText = atomName.Length > 4 ? atomName[..4] : atomName.PadLeft(4);
            string resText = (resName.Length > 3 ? resName[..3] : resName).PadLeft(3);
            string chainText = string.IsNullOrEmpty(chain) ? " " : chain[..1];
            string resNoText = (resSeq.Length > 4 ? resSeq[^4..] : resSeq).PadLeft(4);
            string iCodeText = string.IsNullOrEmpty(iCode) ? " " : iCode[..1];
            string elementText = element.ToUpperInvariant().PadLeft(2);

            output.Append(record.PadRight(6));
            output.Append(serialText);
            output.Append("  ");
            output.Append(atomText);
            output.Append(altLoc.Length > 0 ? altLoc[..1] : " ");
            output.Append(resText);
            output.Append(' ');
            output.Append(chainText);
            output.Append(resNoText);
            output.Append(iCodeText);
            output.Append("   ");
            output.Append(x.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(8));
            output.Append(y.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(8));
            output.Append(z.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(8));
            output.Append("  1.00  0.00          ");
            output.Append(elementText);
            output.AppendLine();
            written++;
        }

        if (written == 0)
            throw new InvalidOperationException("The prepared PDBQT file contains no readable atom coordinates.");

        output.AppendLine("END");
        return output.ToString();
    }

    void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "gridMoved") return;
            if (!root.TryGetProperty("x", out var x) || !root.TryGetProperty("y", out var y) || !root.TryGetProperty("z", out var z)) return;
            if (!x.TryGetDouble(out var dx) || !y.TryGetDouble(out var dy) || !z.TryGetDouble(out var dz)) return;
            GridMoved?.Invoke((decimal)dx, (decimal)dy, (decimal)dz);
        }
        catch { }
    }

    async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess || web.CoreWebView2 == null) return;
        ready = true;
        await ApplyStateAsync();
    }

    async Task ApplyStateAsync()
    {
        if (!ready || web.CoreWebView2 == null || IsDisposed) return;
        await ExecuteAsync($"setProteinStyle({JsonSerializer.Serialize(proteinStyle)});");
        await ExecuteAsync($"setProteinColour({JsonSerializer.Serialize(proteinColourMode)});");
        await ExecuteAsync($"setBackground({JsonSerializer.Serialize(ToCss(currentBackground))});");
        await ExecuteAsync($"setGridAppearance({JsonSerializer.Serialize(gridColourMode)},{JsonSerializer.Serialize(gridOpacityMode)});");
        await ExecuteAsync($"setGridMoveMode({(gridMoveEnabled ? "true" : "false")});");
        await ExecuteAsync(GridScript());
        if (selectedResidue is ResidueCenter r)
            await ExecuteAsync($"highlightResidue({r.X.ToString(CultureInfo.InvariantCulture)},{r.Y.ToString(CultureInfo.InvariantCulture)},{r.Z.ToString(CultureInfo.InvariantCulture)},{JsonSerializer.Serialize($"{(string.IsNullOrWhiteSpace(r.Chain) ? "" : $"Chain {r.Chain}  ")}{r.Name} {r.Number}")});");
        else
            await ExecuteAsync("clearResidueHighlight();");
    }

    string GridScript() =>
        $"setGrid({((double)grid.CenterX).ToString(CultureInfo.InvariantCulture)},{((double)grid.CenterY).ToString(CultureInfo.InvariantCulture)},{((double)grid.CenterZ).ToString(CultureInfo.InvariantCulture)},{((double)grid.SizeX).ToString(CultureInfo.InvariantCulture)},{((double)grid.SizeY).ToString(CultureInfo.InvariantCulture)},{((double)grid.SizeZ).ToString(CultureInfo.InvariantCulture)});";

    static string ToCss(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    async Task ExecuteAsync(string js)
    {
        if (!ready || web.CoreWebView2 == null || IsDisposed) return;
        try { await web.ExecuteScriptAsync(js); } catch { }
    }

    public void SetProteinStyle(string style)
    {
        proteinStyle = style;
        _ = ExecuteAsync($"setProteinStyle({JsonSerializer.Serialize(style)});");
    }

    public void SetProteinColourMode(string mode)
    {
        proteinColourMode = mode;
        _ = ExecuteAsync($"setProteinColour({JsonSerializer.Serialize(mode)});");
    }

    public void SetBackground(Color color)
    {
        currentBackground = color;
        BackColor = color;
        _ = ExecuteAsync($"setBackground({JsonSerializer.Serialize(ToCss(color))});");
    }

    public void SetGridAppearance(string colour, string opacity)
    {
        gridColourMode = string.IsNullOrWhiteSpace(colour) ? "Purple" : colour;
        gridOpacityMode = string.IsNullOrWhiteSpace(opacity) ? "Transparent" : opacity;
        _ = ExecuteAsync($"setGridAppearance({JsonSerializer.Serialize(gridColourMode)},{JsonSerializer.Serialize(gridOpacityMode)});");
    }

    public void SetGridMoveMode(bool enabled)
    {
        gridMoveEnabled = enabled;
        _ = ExecuteAsync($"setGridMoveMode({(enabled ? "true" : "false")});");
    }

    public void SetSelectedResidue(ResidueCenter? residue)
    {
        selectedResidue = residue;
        if (residue is ResidueCenter r)
        {
            string label = $"{(string.IsNullOrWhiteSpace(r.Chain) ? "" : $"Chain {r.Chain}  ")}{r.Name} {r.Number}";
            _ = ExecuteAsync($"highlightResidue({r.X.ToString(CultureInfo.InvariantCulture)},{r.Y.ToString(CultureInfo.InvariantCulture)},{r.Z.ToString(CultureInfo.InvariantCulture)},{JsonSerializer.Serialize(label)});");
        }
        else
        {
            _ = ExecuteAsync("clearResidueHighlight();");
        }
    }

    public void FitView() => _ = ExecuteAsync("fitProtein();");
    public void ResetView() => _ = ExecuteAsync("resetView();");

    public void SyncGrid() => _ = ExecuteAsync(GridScript());

    public static List<AtomPoint> ReadCoordinates(string path)
    {
        var result = new List<AtomPoint>();
        string ext = Path.GetExtension(path).ToLowerInvariant();

        if (ext == ".mol2")
        {
            bool inAtoms = false;
            foreach (var line in File.ReadLines(path))
            {
                if (line.StartsWith("@<TRIPOS>ATOM", StringComparison.OrdinalIgnoreCase)) { inAtoms = true; continue; }
                if (line.StartsWith("@<TRIPOS>", StringComparison.OrdinalIgnoreCase)) { inAtoms = false; continue; }
                if (!inAtoms || string.IsNullOrWhiteSpace(line)) continue;
                var p = Regex.Split(line.Trim(), @"\s+");
                if (p.Length >= 5 &&
                    double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                    double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                    double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                    result.Add(new AtomPoint(x, y, z, "C", false));
            }
            return result;
        }

        if (ext == ".sdf" || ext == ".mol")
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length >= 4)
            {
                int atomCount = 0;
                var counts = lines[3];
                if (counts.Length >= 3) int.TryParse(counts.Substring(0, 3).Trim(), out atomCount);
                for (int i = 4; i < lines.Length && i < 4 + atomCount; i++)
                {
                    var p = Regex.Split(lines[i].Trim(), @"\s+");
                    if (p.Length >= 4 &&
                        double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                        double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                        double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                        result.Add(new AtomPoint(x, y, z, p[3], false));
                }
            }
            return result;
        }

        if (ext == ".xyz")
        {
            var lines = File.ReadAllLines(path);
            for (int i = 2; i < lines.Length; i++)
            {
                var p = Regex.Split(lines[i].Trim(), @"\s+");
                if (p.Length >= 4 &&
                    double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                    double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                    double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                    result.Add(new AtomPoint(x, y, z, p[0], false));
            }
            return result;
        }

        foreach (var line in File.ReadLines(path))
        {
            if (!(line.StartsWith("ATOM") || line.StartsWith("HETATM"))) continue;
            if (line.Length < 54) continue;
            if (!double.TryParse(Slice(line, 30, 8), NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) continue;
            if (!double.TryParse(Slice(line, 38, 8), NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) continue;
            if (!double.TryParse(Slice(line, 46, 8), NumberStyles.Float, CultureInfo.InvariantCulture, out var z)) continue;
            string atomName = Slice(line, 12, 4).Trim();
            string element = line.Length >= 78 ? Slice(line, 76, 2).Trim() : "";
            if (string.IsNullOrWhiteSpace(element)) element = Regex.Match(atomName, @"[A-Za-z]+").Value;
            element = element.Length > 0 ? element.Substring(0, 1).ToUpperInvariant() : "C";
            result.Add(new AtomPoint(x, y, z, element, string.Equals(atomName, "CA", StringComparison.OrdinalIgnoreCase)));
        }
        return result;
    }

    public static List<ResidueCenter> ReadResidueCenters(string path)
    {
        var groups = new Dictionary<string, List<AtomPoint>>(StringComparer.OrdinalIgnoreCase);
        var labels = new Dictionary<string, (string Name, string Chain, int Number)>(StringComparer.OrdinalIgnoreCase);
        var aminoAcids = new HashSet<string>(new[]
        {
            "ALA","ARG","ASN","ASP","CYS","GLN","GLU","GLY","HIS","ILE",
            "LEU","LYS","MET","PHE","PRO","SER","THR","TRP","TYR","VAL","MSE"
        }, StringComparer.OrdinalIgnoreCase);

        foreach (var line in File.ReadLines(path))
        {
            if (!line.StartsWith("ATOM")) continue;
            if (line.Length < 54) continue;
            string resName = Slice(line, 17, 3).Trim().ToUpperInvariant();
            if (!aminoAcids.Contains(resName)) continue;
            int.TryParse(Slice(line, 22, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var resNo);
            string chain = Slice(line, 21, 1).Trim();
            string key = resName + "|" + chain + "|" + resNo;
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<AtomPoint>();
            if (double.TryParse(Slice(line, 30, 8), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                double.TryParse(Slice(line, 38, 8), NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                double.TryParse(Slice(line, 46, 8), NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
            {
                list.Add(new AtomPoint(x, y, z, "C", false));
                labels[key] = (resName, chain, resNo);
            }
        }

        return groups
            .Where(kv => kv.Value.Count > 0)
            .Select(kv =>
            {
                var c = kv.Value;
                return new ResidueCenter(labels[kv.Key].Name, labels[kv.Key].Chain, labels[kv.Key].Number,
                    c.Average(a => a.X), c.Average(a => a.Y), c.Average(a => a.Z));
            })
            .OrderBy(r => r.Number).ThenBy(r => r.Name)
            .ToList();
    }

    static string Slice(string s, int start, int length) => start >= s.Length ? "" : s.Substring(start, Math.Min(length, s.Length - start));

    static string BuildHtml() => @"<!doctype html>
<html><head><meta charset='utf-8'>
<script src='https://3Dmol.org/build/3Dmol-min.js' onload='window.ELB_3DMOL_READY=true' onerror='window.ELB_3DMOL_ERROR=true'></script>
<style>
html,body,#viewer{margin:0;width:100%;height:100%;overflow:hidden;background:#070b13}
#viewer{position:fixed;inset:0}
#status{position:fixed;z-index:5;right:14px;top:14px;background:rgba(5,9,16,.88);color:#79f2b2;padding:8px 11px;border:1px solid rgba(157,92,255,.35);border-radius:7px;font:13px Segoe UI,sans-serif;box-shadow:0 5px 20px rgba(0,0,0,.32)}
#status.warn{color:#ffd45e}
</style></head><body>
<div id='viewer'></div><div id='status'>GRID READY</div>
<script src='session-data.js'></script>
<script>
let viewer=null, gridShapes=[], residueShapes=[], currentBg='#070b13';
let gridMoveEnabled=false, gridState={x:0,y:0,z:0,sx:20,sy:20,sz:20}, gridColourMode='Purple', gridOpacityMode='Transparent';
let gridDragging=false, lastMX=0, lastMY=0;
const GRID_COLORS={Purple:{edge:0xa96cff,glow:0x5c2aa8,accent:0xd9b6ff},Cyan:{edge:0x28e0ff,glow:0x087d99,accent:0xa9f7ff},Gold:{edge:0xffd34d,glow:0x9b6500,accent:0xfff0a0},Green:{edge:0x54f28a,glow:0x1b7f42,accent:0xb7ffd0},Red:{edge:0xff5c7a,glow:0x8f1832,accent:0xffc0cb},White:{edge:0xffffff,glow:0x9aa4b2,accent:0xffffff}};
function gridStyle(){return GRID_COLORS[gridColourMode]||GRID_COLORS.Purple;}
function opacityValues(){return gridOpacityMode==='Opaque'?{fill:0.78,glow:0.62,edge:1}:{fill:0,glow:0.18,edge:1};}
function init(){
 if(window.ELB_3DMOL_ERROR || typeof $3Dmol==='undefined'){status('Grid viewer could not be loaded. Check internet access and reopen Grid Viewer.',true);return;}
 viewer=$3Dmol.createViewer(document.getElementById('viewer'),{backgroundColor:currentBg,antialias:true,disableFog:true});
 const pdb=window.ELB_GRID_PDB||'';
 const model=viewer.addModel(pdb,'pdb');
 if(!model||!model.selectedAtoms||model.selectedAtoms({}).length===0){status('No atoms found in the prepared receptor.',true);return;}
 viewer.setProjection('orthographic');
 try{viewer.setBackgroundColor(currentBg);}catch(e){}
 setProteinStyle('Ribbon'); setProteinColour('Spectrum'); setGrid(0,0,0,20,20,20); installGridMouse(); fitProtein();
 status('GRID READY');
}
function status(t,w){const s=document.getElementById('status');s.textContent=t;s.className=w?'warn':'';}
function proteinStyleSpec(style,color){
 const c=color||'spectrum';
 if(style==='Atoms') return {stick:{radius:0.13,colorscheme:'Jmol',opacity:0.96},sphere:{scale:0.22,colorscheme:'Jmol',opacity:0.96}};
 if(style==='Backbone') return {cartoon:{style:'trace',color:c,thickness:0.34,opacity:1}};
 return {cartoon:{color:c,thickness:0.34,opacity:1}};
}
function clearProteinStyles(){
 if(!viewer)return;
 try{viewer.setStyle({},{});}catch(e){}
}
function setProteinStyle(style){
 if(!viewer)return;
 window._gridStyle=style||'Ribbon';
 const color=(window._gridColour==='Uniform')?'#6f7f91':'spectrum';
 clearProteinStyles();
 viewer.setStyle({hetflag:false},proteinStyleSpec(style,color));
 // Keep non-protein HETATM components visible as sticks, matching the
 // existing Receptor Inspection viewer.
 try{viewer.setStyle({hetflag:true},{stick:{radius:0.16,colorscheme:'Jmol',opacity:1}});}catch(e){}
 viewer.render();
}
function setProteinColour(mode){
 if(!viewer)return;
 window._gridColour=mode||'Spectrum';
 setProteinStyle(window._gridStyle||'Ribbon');
}
function clearGrid(){if(!viewer)return;for(const s of gridShapes){try{viewer.removeShape(s)}catch(e){}}gridShapes=[];}
function addGridLine(a,b,color,radius,opacity){
  try{
    gridShapes.push(viewer.addCylinder({
      start:a,end:b,
      color:color,
      radius:radius,
      opacity:opacity,
      fromCap:'round',
      toCap:'round'
    }));
  }catch(e){
    try{
      gridShapes.push(viewer.addLine({
        start:a,end:b,
        color:color,
        linewidth:Math.max(1,radius*8),
        opacity:opacity
      }));
    }catch(_){}
  }
}
function setGrid(cx,cy,cz,sx,sy,sz){
 if(!viewer)return;
 gridState={x:Number(cx)||0,y:Number(cy)||0,z:Number(cz)||0,sx:Number(sx)||20,sy:Number(sy)||20,sz:Number(sz)||20};
 clearGrid();
 const hx=gridState.sx/2,hy=gridState.sy/2,hz=gridState.sz/2;
 const c=[
  {x:gridState.x-hx,y:gridState.y-hy,z:gridState.z-hz},
  {x:gridState.x+hx,y:gridState.y-hy,z:gridState.z-hz},
  {x:gridState.x-hx,y:gridState.y+hy,z:gridState.z-hz},
  {x:gridState.x+hx,y:gridState.y+hy,z:gridState.z-hz},
  {x:gridState.x-hx,y:gridState.y-hy,z:gridState.z+hz},
  {x:gridState.x+hx,y:gridState.y-hy,z:gridState.z+hz},
  {x:gridState.x-hx,y:gridState.y+hy,z:gridState.z+hz},
  {x:gridState.x+hx,y:gridState.y+hy,z:gridState.z+hz}
 ];
 const col=gridStyle(), op=opacityValues();

 // A restrained translucent volume makes the search space readable while
 // leaving the protein unobstructed.
 if(op.fill>0){
   try{
     gridShapes.push(viewer.addBox({
       center:{x:gridState.x,y:gridState.y,z:gridState.z},
       dimensions:{w:gridState.sx,h:gridState.sy,d:gridState.sz},
       color:col.edge,opacity:op.fill,wireframe:false
     }));
   }catch(e){}
 }

 // Double-pass luminous edges: dark outer glow + crisp coloured core.
 const edges=[[0,1],[0,2],[0,4],[1,3],[1,5],[2,3],[2,6],[3,7],[4,5],[4,6],[5,7],[6,7]];
 for(const e of edges){
   addGridLine(c[e[0]],c[e[1]],col.glow,0.75,Math.min(0.70,Math.max(0.35,op.glow)));
   addGridLine(c[e[0]],c[e[1]],col.edge,0.34,op.edge);
 }
 // Bright center diagonals help identify the active volume.
 addGridLine(c[0],c[7],col.accent,0.20,Math.min(0.95,op.edge));
 addGridLine(c[1],c[6],col.accent,0.20,Math.min(0.95,op.edge));

 try{
   for(const pt of c){
     gridShapes.push(viewer.addSphere({
       center:pt,radius:0.34,color:col.accent,opacity:Math.min(1,Math.max(0.75,op.edge))
     }));
   }
 }catch(e){}
 viewer.render();
}
function setGridAppearance(colour,opacity){
 gridColourMode=colour||'Purple';
 gridOpacityMode=opacity||'Transparent';
 status('GRID • '+gridColourMode+' • '+gridOpacityMode);
 setGrid(gridState.x,gridState.y,gridState.z,gridState.sx,gridState.sy,gridState.sz);
}
function setGridMoveMode(enabled){
 gridMoveEnabled=!!enabled;
 gridDragging=false;
 status('GRID READY');
}
function moveGridBy(dx,dy,dz){
 gridState.x+=dx;gridState.y+=dy;gridState.z+=dz;
 setGrid(gridState.x,gridState.y,gridState.z,gridState.sx,gridState.sy,gridState.sz);
}
let lastGridMessageAt=0, pendingGridMessage=false;
function postGridMovedThrottled(){
 const now=performance.now();
 if(now-lastGridMessageAt<32){ pendingGridMessage=true; return; }
 lastGridMessageAt=now; pendingGridMessage=false;
 try{window.chrome.webview.postMessage({type:'gridMoved',x:gridState.x,y:gridState.y,z:gridState.z});}catch(e){}
}
setInterval(()=>{if(pendingGridMessage){pendingGridMessage=false;lastGridMessageAt=performance.now();try{window.chrome.webview.postMessage({type:'gridMoved',x:gridState.x,y:gridState.y,z:gridState.z});}catch(e){}}},32);
function installGridMouse(){
 const host=document.getElementById('viewer');
 let pointerId=null;

 // In MOVE GRID mode we temporarily take over the primary drag so 3Dmol's
 // normal rotate handler cannot compete with grid movement. The actual
 // screen-to-model conversion is delegated to 3Dmol's own API so movement
 // follows the current camera orientation correctly.
 host.addEventListener('pointerdown',e=>{
   if(!gridMoveEnabled)return;
   if(e.button!==0)return;
   gridDragging=true; pointerId=e.pointerId; lastMX=e.clientX; lastMY=e.clientY;
   try{host.setPointerCapture?.(e.pointerId);}catch(_){ }
   e.preventDefault(); e.stopImmediatePropagation();
 },true);

 host.addEventListener('pointermove',e=>{
   if(!gridDragging || (pointerId!==null && e.pointerId!==pointerId))return;
   const dx=e.clientX-lastMX, dy=e.clientY-lastMY;
   if(dx===0 && dy===0)return;
   lastMX=e.clientX; lastMY=e.clientY;

   try{
     if(e.shiftKey){
       // Shift drag = depth (Z) movement. Keep this independent of camera
       // orientation so it remains predictable after protein rotation.
       const scale=Math.max(gridState.sx,gridState.sy,gridState.sz)/420.0;
       moveGridBy(0,0,-dy*scale);
     } else {
       // 3Dmol's documented screenOffsetToModel() converts a screen delta
       // into a model-space delta using the current camera and rotation.
       const ratioX=(viewer.getRenderer?.().getXRatio?.()||1);
       const ratioY=(viewer.getRenderer?.().getYRatio?.()||1);
       const delta=viewer.screenOffsetToModel(dx*ratioX,dy*ratioY);
       if(delta && Number.isFinite(delta.x) && Number.isFinite(delta.y) && Number.isFinite(delta.z)){
         moveGridBy(delta.x,delta.y,delta.z);
       }
     }
     postGridMovedThrottled();
   }catch(err){
     // Conservative fallback if a particular 3Dmol build does not expose
     // screenOffsetToModel().
     const scale=Math.max(gridState.sx,gridState.sy,gridState.sz)/420.0;
     moveGridBy(dx*scale,-dy*scale,0);
     postGridMovedThrottled();
   }
   e.preventDefault(); e.stopImmediatePropagation();
 },true);

 const endDrag=e=>{
   if(pointerId!==null && e?.pointerId!=null && e.pointerId!==pointerId)return;
   gridDragging=false; pointerId=null;
 };
 host.addEventListener('pointerup',endDrag,true);
 host.addEventListener('pointercancel',endDrag,true);
 window.addEventListener('blur',()=>{gridDragging=false;pointerId=null;});
}
function fitProtein(){if(!viewer)return; try{viewer.resize();viewer.center({hetflag:false});viewer.zoomTo({hetflag:false});viewer.zoom(0.88);}catch(e){try{viewer.center();viewer.zoomTo();viewer.zoom(0.88);}catch(_){}} viewer.render();}
function resetView(){fitProtein();}
function setBackground(css){if(!viewer)return;currentBg=css;viewer.setBackgroundColor(css);viewer.render();}
function clearResidueHighlight(){if(!viewer)return;for(const s of residueShapes){try{viewer.removeShape(s)}catch(e){}}residueShapes=[];viewer.render();}
function highlightResidue(x,y,z,label){
 if(!viewer)return;clearResidueHighlight();
 try{residueShapes.push(viewer.addSphere({center:{x:x,y:y,z:z},radius:2.1,color:'#ffd34f',opacity:0.20}));residueShapes.push(viewer.addSphere({center:{x:x,y:y,z:z},radius:0.70,color:'#ffe26b',opacity:0.98}));residueShapes.push(viewer.addLabel(label,{position:{x:x,y:y,z:z},backgroundColor:'#0b111c',backgroundOpacity:0.88,fontColor:'#ffe26b',fontSize:12,borderColor:'#ffd34f',borderThickness:1,padding:4}));}catch(e){}
 viewer.center({x:x,y:y,z:z});viewer.render();
}
window.addEventListener('load',init);
window.addEventListener('resize',()=>{if(viewer){try{viewer.resize();viewer.render();}catch(e){}}});
</script></body></html>";

    async Task ShutdownAsync()
    {
        try { await initializationTask; } catch { }
        try
        {
            if (web.CoreWebView2 != null)
            {
                web.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
                web.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
            }
        }
        catch { }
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


public sealed class ReceptorAtomRecord
{
    public string RecordType { get; init; } = "";
    public int Serial { get; init; }
    public string AtomName { get; init; } = "";
    public string ResidueName { get; init; } = "";
    public string Chain { get; init; } = "";
    public string ResidueNumber { get; init; } = "";
    public string InsertionCode { get; init; } = "";
    public string AltLoc { get; init; } = "";
    public double X { get; init; }
    public double Y { get; init; }
    public double Z { get; init; }
    public int LineIndex { get; init; }
    public string Element { get; init; } = "";
    public bool IsWater { get; init; }
    public bool IsHetAtom => string.Equals(RecordType, "HETATM", StringComparison.OrdinalIgnoreCase);
    public string ResidueKey => $"{Chain}|{ResidueName}|{ResidueNumber}|{InsertionCode}";
    public string DisplayResidueKey => string.IsNullOrWhiteSpace(Chain)
        ? $"{ResidueName} {ResidueNumber}{InsertionCode}"
        : $"Chain {Chain}  {ResidueName} {ResidueNumber}{InsertionCode}";
    public string DisplayAtom => $"{Serial,5}  {AtomName,-4}  {ResidueName,3} {Chain,1}{ResidueNumber,4}{InsertionCode,1}  {X,8:0.000} {Y,8:0.000} {Z,8:0.000}";
    public string DisplayWater => $"{DisplayResidueKey}  ({(RecordType == "HETATM" ? "HETATM" : "ATOM")})";
}

public static class ReceptorStructureInspector
{
    static readonly HashSet<string> WaterResidues = new(StringComparer.OrdinalIgnoreCase)
        { "HOH", "WAT", "DOD", "H2O" };

    public static List<ReceptorAtomRecord> ReadPdb(string path)
    {
        var atoms = new List<ReceptorAtomRecord>();
        int lineIndex = 0;
        foreach (string raw in File.ReadLines(path))
        {
            string record = raw.Length >= 6 ? raw[..6].Trim().ToUpperInvariant() : "";
            if (record != "ATOM" && record != "HETATM") { lineIndex++; continue; }
            if (raw.Length < 54) { lineIndex++; continue; }
            if (!double.TryParse(raw.Substring(30, 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                !double.TryParse(raw.Substring(38, 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
                !double.TryParse(raw.Substring(46, 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
            { lineIndex++; continue; }

            int.TryParse(raw.Substring(6, 5).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int serial);
            string atomName = raw.Substring(12, 4).Trim();
            string altLoc = raw.Length > 16 ? raw[16].ToString().Trim() : "";
            string residue = raw.Substring(17, 3).Trim().ToUpperInvariant();
            string chain = raw.Length > 21 ? raw[21].ToString().Trim() : "";
            string resSeq = raw.Substring(22, 4).Trim();
            string iCode = raw.Length > 26 ? raw[26].ToString().Trim() : "";
            string element = raw.Length >= 78 ? raw.Substring(76, 2).Trim() : "";
            if (string.IsNullOrWhiteSpace(element))
                element = InferElement(atomName);

            atoms.Add(new ReceptorAtomRecord
            {
                RecordType = record,
                Serial = serial,
                AtomName = atomName,
                ResidueName = residue,
                Chain = chain,
                ResidueNumber = resSeq,
                InsertionCode = iCode,
                AltLoc = altLoc,
                X = x, Y = y, Z = z,
                LineIndex = lineIndex,
                Element = element,
                IsWater = WaterResidues.Contains(residue)
            });
            lineIndex++;
        }
        return atoms;
    }

    static string InferElement(string atomName)
    {
        string s = new string(atomName.Where(char.IsLetter).ToArray()).ToUpperInvariant();
        if (s.Length >= 2 && (s.StartsWith("CL") || s.StartsWith("BR"))) return s[..2];
        return s.Length > 0 ? s[..1] : "?";
    }

    public static bool FilterPdb(string input, string output, Func<ReceptorAtomRecord, bool> shouldDelete)
    {
        var lines = File.ReadAllLines(input).ToList();
        var atoms = ReadPdb(input);
        var atomByLine = atoms.ToDictionary(a => a.LineIndex);
        var deletedSerials = new HashSet<int>(atoms.Where(shouldDelete).Select(a => a.Serial));
        if (deletedSerials.Count == 0)
        {
            File.Copy(input, output, true);
            return false;
        }

        using var writer = new StreamWriter(output, false, new UTF8Encoding(false));
        for (int i = 0; i < lines.Count; i++)
        {
            string record = lines[i].Length >= 6 ? lines[i][..6].Trim().ToUpperInvariant() : "";
            if (record == "CONECT" && deletedSerials.Count > 0)
            {
                bool referencesDeleted = false;
                if (lines[i].Length >= 11 && int.TryParse(lines[i].Substring(6, 5).Trim(), out int c0) && deletedSerials.Contains(c0)) referencesDeleted = true;
                for (int pos = 11; !referencesDeleted && pos + 5 <= lines[i].Length; pos += 5)
                    if (int.TryParse(lines[i].Substring(pos, 5).Trim(), out int ci) && deletedSerials.Contains(ci)) referencesDeleted = true;
                if (referencesDeleted) continue;
            }
            if (atomByLine.TryGetValue(i, out var atom) && shouldDelete(atom)) continue;
            writer.WriteLine(lines[i]);
        }
        return true;
    }

    public static bool DeleteSelectedFromPdb(string input, string output,
        IEnumerable<ReceptorAtomRecord> residues,
        IEnumerable<ReceptorAtomRecord> hetAtoms,
        IEnumerable<ReceptorAtomRecord> waters,
        IEnumerable<string>? chains = null)
    {
        var residueKeys = new HashSet<string>(residues.Select(a => a.ResidueKey), StringComparer.OrdinalIgnoreCase);
        var hetLineIndexes = new HashSet<int>(hetAtoms.Select(a => a.LineIndex));
        var waterKeys = new HashSet<string>(waters.Select(a => a.ResidueKey), StringComparer.OrdinalIgnoreCase);
        var chainSet = new HashSet<string>((chains ?? Enumerable.Empty<string>()).Select(c => c ?? ""), StringComparer.OrdinalIgnoreCase);
        if (residueKeys.Count == 0 && hetLineIndexes.Count == 0 && waterKeys.Count == 0 && chainSet.Count == 0) return false;

        var lines = File.ReadAllLines(input).ToList();
        var atoms = ReadPdb(input);
        var atomByLine = atoms.ToDictionary(a => a.LineIndex);
        var deletedSerials = new HashSet<int>(atoms.Where(a =>
            (a.IsWater && waterKeys.Contains(a.ResidueKey)) ||
            (a.RecordType == "ATOM" && !a.IsWater && residueKeys.Contains(a.ResidueKey)) ||
            (a.IsHetAtom && !a.IsWater && hetLineIndexes.Contains(a.LineIndex)) ||
            (a.RecordType == "ATOM" && !a.IsWater && chainSet.Contains(string.IsNullOrWhiteSpace(a.Chain) ? "" : a.Chain.Trim())))
            .Select(a => a.Serial));
        using var writer = new StreamWriter(output, false, new UTF8Encoding(false));
        for (int i = 0; i < lines.Count; i++)
        {
            string record = lines[i].Length >= 6 ? lines[i][..6].Trim().ToUpperInvariant() : "";
            if (record == "CONECT" && deletedSerials.Count > 0)
            {
                bool referencesDeleted = false;
                if (lines[i].Length >= 11 && int.TryParse(lines[i].Substring(6, 5).Trim(), out int c0) && deletedSerials.Contains(c0)) referencesDeleted = true;
                for (int pos = 11; !referencesDeleted && pos + 5 <= lines[i].Length; pos += 5)
                    if (int.TryParse(lines[i].Substring(pos, 5).Trim(), out int ci) && deletedSerials.Contains(ci)) referencesDeleted = true;
                if (referencesDeleted) continue;
            }
            if (!atomByLine.TryGetValue(i, out var atom)) { writer.WriteLine(lines[i]); continue; }
            bool delete = (atom.IsWater && waterKeys.Contains(atom.ResidueKey)) ||
                          (atom.RecordType == "ATOM" && !atom.IsWater && residueKeys.Contains(atom.ResidueKey)) ||
                          (atom.IsHetAtom && !atom.IsWater && hetLineIndexes.Contains(atom.LineIndex)) ||
                          (atom.RecordType == "ATOM" && !atom.IsWater && chainSet.Contains(string.IsNullOrWhiteSpace(atom.Chain) ? "" : atom.Chain.Trim()));
            if (!delete) writer.WriteLine(lines[i]);
        }
        return true;
    }

    public static string Describe(ReceptorAtomRecord a) =>
        $"Atom {a.Serial}  {a.AtomName}   {a.ResidueName} {a.ResidueNumber}{a.InsertionCode}  " +
        $"Chain {(string.IsNullOrWhiteSpace(a.Chain) ? "—" : a.Chain)}\r\n" +
        $"Element: {a.Element}\r\n" +
        $"X = {a.X.ToString("0.000", CultureInfo.InvariantCulture)} Å    " +
        $"Y = {a.Y.ToString("0.000", CultureInfo.InvariantCulture)} Å    " +
        $"Z = {a.Z.ToString("0.000", CultureInfo.InvariantCulture)} Å";

    public static string DescribeGroup(ReceptorHetGroup group)
    {
        var atoms = group.Atoms;
        var first = atoms[0];
        double cx = atoms.Average(a => a.X), cy = atoms.Average(a => a.Y), cz = atoms.Average(a => a.Z);
        var sb = new StringBuilder();
        sb.AppendLine($"HETATM group: {first.ResidueName} {first.ResidueNumber}   Chain {(string.IsNullOrWhiteSpace(first.Chain) ? "—" : first.Chain)}");
        sb.AppendLine($"Atoms: {atoms.Count}");
        sb.AppendLine($"Centroid (mean of atom coordinates): X {cx.ToString("0.000", CultureInfo.InvariantCulture)}  Y {cy.ToString("0.000", CultureInfo.InvariantCulture)}  Z {cz.ToString("0.000", CultureInfo.InvariantCulture)} Å");
        sb.AppendLine("Atom coordinates from PDB columns 31–54 (Å):");
        foreach (var a in atoms.OrderBy(a => a.Serial))
            sb.AppendLine($"{a.Serial,5} {a.AtomName,-4} {a.Element,2}  X {a.X,8:0.000}  Y {a.Y,8:0.000}  Z {a.Z,8:0.000}");
        return sb.ToString();
    }

    public static string DescribeResidue(string type, IEnumerable<ReceptorAtomRecord> sourceAtoms)
    {
        var atoms = sourceAtoms.OrderBy(a => a.Serial).ToList();
        if (atoms.Count == 0) return "No structure records selected.";
        var first = atoms[0];
        double cx = atoms.Average(a => a.X), cy = atoms.Average(a => a.Y), cz = atoms.Average(a => a.Z);
        var sb = new StringBuilder();
        sb.AppendLine($"{type}: {first.ResidueName} {first.ResidueNumber}{first.InsertionCode}   Chain {(string.IsNullOrWhiteSpace(first.Chain) ? "—" : first.Chain)}");
        sb.AppendLine($"Atoms: {atoms.Count}");
        sb.AppendLine($"Centroid (mean of atom coordinates): X {cx.ToString("0.000", CultureInfo.InvariantCulture)}  Y {cy.ToString("0.000", CultureInfo.InvariantCulture)}  Z {cz.ToString("0.000", CultureInfo.InvariantCulture)} Å");
        sb.AppendLine("Exact atom coordinates from PDB fixed-width X/Y/Z columns (Å):");
        foreach (var a in atoms)
            sb.AppendLine($"{a.RecordType,-6} {a.Serial,5} {a.AtomName,-4} {a.Element,2}  X {a.X,8:0.000}  Y {a.Y,8:0.000}  Z {a.Z,8:0.000}");
        return sb.ToString();
    }
}

public sealed class ReceptorHetGroup
{
    public string ResidueKey { get; }
    public List<ReceptorAtomRecord> Atoms { get; }
    public string AlternateLocation { get; }
    public string DisplayName
    {
        get
        {
            var first = Atoms[0];
            string chain = string.IsNullOrWhiteSpace(first.Chain) ? "—" : first.Chain;
            string insertion = string.IsNullOrWhiteSpace(first.InsertionCode) ? "" : first.InsertionCode;
            string altLoc = string.IsNullOrWhiteSpace(AlternateLocation) ? "" : $"  AltLoc {AlternateLocation}";
            return $"{first.ResidueName} {first.ResidueNumber}{insertion}  Chain {chain}{altLoc}  ({Atoms.Count} atom{(Atoms.Count == 1 ? "" : "s")})";
        }
    }
    public ReceptorHetGroup(string residueKey, List<ReceptorAtomRecord> atoms, string alternateLocation = "")
    {
        ResidueKey = residueKey;
        Atoms = atoms;
        AlternateLocation = alternateLocation;
    }
}

public sealed partial class MainForm : Form
{
    // Explicitly request the native Windows caption controls. This guarantees the
    // standard Minimize / Maximize-Restore / Close buttons and lets Windows handle
    // the middle button using the current monitor work area and saved window bounds.
    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_MINIMIZEBOX = 0x00020000;
            const int WS_MAXIMIZEBOX = 0x00010000;
            const int WS_SYSMENU = 0x00080000;
            const int WS_THICKFRAME = 0x00040000;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_APPWINDOW = 0x00040000;

            CreateParams cp = base.CreateParams;
            cp.Style |= WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU | WS_THICKFRAME;
            cp.ExStyle &= ~WS_EX_TOOLWINDOW;
            cp.ExStyle |= WS_EX_APPWINDOW;
            return cp;
        }
    }
    static readonly SemaphoreSlim PaDELInstallGate = new(1, 1);
    static readonly HashSet<string> PaDELInstallAttempts = new(StringComparer.OrdinalIgnoreCase);
    static readonly object PaDELInstallAttemptsLock = new();
    // Molecule Converter preparation controls are kept on the converter page so
    // docking remains focused on docking parameters only.
    CheckBox? converterCanonical;
    CheckBox? converterGen3d;
    CheckBox? converterAddH;
    CheckBox? converterRemoveH;
    CheckBox? converterPh;
    NumericUpDown? converterPhValue;
    CheckBox? converterMinimize;
    ComboBox? converterFf;
    ComboBox? converterAlgorithm;
    NumericUpDown? converterSteps;
    Color Bg = Color.White;
    Color PanelBg = Color.FromArgb(248, 249, 252);
    Color Panel2 = Color.FromArgb(238, 239, 246);
    Color Border = Color.FromArgb(190, 194, 204);
    Color Purple = Color.FromArgb(183, 122, 255);
    Color TextColor = Color.FromArgb(25, 28, 35);
    Color Muted = Color.FromArgb(90, 96, 108);
    Color Green = Color.FromArgb(50, 220, 145);
    Color Red = Color.FromArgb(255, 92, 108);
    bool darkTheme;

    AppConfig Config;
    TextBox? settingsMeekoPythonBox;
    Panel contentHost = null!;
    Panel navDrawer = null!;
    Panel header = null!;
    Button menuButton = null!;
    Button jarvisButton = null!;
    Button themeToggleButton = null!;
    Button toolSetupButton = null!;
    LogoPanel headerLogo = null!;
    LogoPanel navLogo = null!;
    JarvisAssistant? jarvis;
    Label pageTitle = null!;
    Label readyLabel = null!;
    Label? receptorPreparationStatusLabel;
    Label? pdbFixerStatusValue;
    Label? pdbFixerPythonValue;
    Label? pdbFixerVersionsValue;
    Label? pdbFixerOwnershipValue;
    CheckBox? addMissingResiduesControl;
    CheckBox? addHeavyAtomsControl;
    CheckBox? enablePdbFixerControl;
    CheckBox? deleteBadResiduesControl;
    bool meekoAvailable;
    string meekoPythonDisplay = "";
    PdbFixerStatus pdbFixerStatus = new("CHECKING", "Checking PDBFixer/OpenMM installation…", "", "", "", "", false, false);
    FlowLayoutPanel? dashboardStatusFlow;
    Label? vinaMonitorStatus;
    Label? vinaMonitorJobs;
    TextBox? vinaMonitorLog;
    System.Windows.Forms.Timer? toolStatusTimer;
    readonly Dictionary<string, Panel> pages = new();
    ListBox? dockingReceptorList;
    ListBox? dockingLigandList;
    DataGridView? phytochemicalGrid;
    CancellationTokenSource? phytochemicalFilterCts;
    CancellationTokenSource? phytochemicalSendAllCts;
    CancellationTokenSource? phytochemicalDownloadCts;
    CancellationTokenSource? bindingSiteRunCts;
    CancellationTokenSource? vinaRunCts;
    CancellationTokenSource? converterRunCts;
    CancellationTokenSource? resultsRunCts;
    ProgressForm? activeVinaProgress;
    Action? clearPhytochemicalModuleData;
    Action? clearConverterModuleData;
    Action? clearDockingModuleData;
    Action? clearBindingSiteModuleData;
    ImppatDownloader? imppat;
    readonly List<ImppatDownloader.Compound> phytochemicalCompounds = new();
    TextBox? phytochemicalPlantInput;
    string? jarvisLastPlant;
    bool navOpen;
    readonly Dictionary<string, GridSpec> receptorGrids = new(StringComparer.OrdinalIgnoreCase);
    TextBox? receptorInputControl;
    TextBox? bindingSiteReceptorInputControl;
    string? inspectorWorkingPath;
    Action<string>? jarvisRefreshInspector;
    ReceptorInspectionWebForm? activeProteinViewer;
    Form? activeGridSettingsForm;
    Grid3DViewerForm? activeGrid3DViewer;
    readonly Dictionary<Form, Task> bindingSiteViewerCleanupTasks = new();
    string? proteinViewerBaselinePath;
    readonly HashSet<string> proteinViewerRemovedHet = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> proteinViewerRemovedWater = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> proteinViewerRemovedChains = new(StringComparer.OrdinalIgnoreCase);
    Action? jarvisClearInspector;
    bool shutdownRequested;

    public MainForm()
    {
        Config = AppServices.LoadConfig();
        // The published application owns Vina binaries directly beside the EXE.
        // Keep legacy/dist settings compatible, but prefer the application-owned
        // publish\vina.exe and publish\vina_split.exe whenever those files exist.
        if (File.Exists(Path.Combine(AppServices.BaseDir, "vina.exe")) &&
            (string.IsNullOrWhiteSpace(Config.VinaPath) ||
             Config.VinaPath.Equals("dist\\vina.exe", StringComparison.OrdinalIgnoreCase) ||
             !AppServices.Exists(Config.VinaPath)))
        {
            Config.VinaPath = "vina.exe";
        }
        if (File.Exists(Path.Combine(AppServices.BaseDir, "vina_split.exe")) &&
            (string.IsNullOrWhiteSpace(Config.VinaSplitPath) ||
             Config.VinaSplitPath.Equals("dist\\vina_split.exe", StringComparison.OrdinalIgnoreCase) ||
             !AppServices.Exists(Config.VinaSplitPath)))
        {
            Config.VinaSplitPath = "vina_split.exe";
        }
        darkTheme = Config.ThemeDark;
        SetThemePalette(darkTheme);

        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            var detectedBabel = AppServices.DetectExecutable("obabel.exe");
            if (!string.IsNullOrWhiteSpace(detectedBabel))
                Config.OpenBabelPath = detectedBabel;
        }

        Text = $"ELB DockTool {Program.AppVersion} — CADD Suite";
        // Keep the standard Windows non-client title bar. Windows draws and manages
        // the native Minimize, Maximize/Restore and Close buttons; the middle button
        // automatically toggles between the saved window size and the current screen.
        FormBorderStyle = FormBorderStyle.Sizable;
        ControlBox = true;
        MinimizeBox = true;
        MaximizeBox = true;
        ShowIcon = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Normal;
        Rectangle displayArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 820);
        MinimumSize = new Size(Math.Min(1050, Math.Max(720, displayArea.Width)), Math.Min(720, Math.Max(560, displayArea.Height)));
        Size = new Size(Math.Min(1280, displayArea.Width), Math.Min(820, displayArea.Height));
        BackColor = Bg;
        Font = new Font("Segoe UI", 10F);
        DoubleBuffered = true;
        TrySetApplicationIcon();
        BuildShell();
        BuildPages();
        jarvis = new JarvisAssistant(this, PanelBg, Panel2, Border, Purple, TextColor, Muted, ShowPage, JarvisDownloadPdbAsync, GetCurrentReceptorForJarvis, LoadReceptorForJarvis, OpenProteinForJarvis, GetGridStateForJarvis, ChangeGridCenterForJarvis, ChangeGridSizeForJarvis, GetJarvisUiCatalog, JarvisViewerCommandAsync, AnalyzeNativeLigandAsync, SetJarvisControl, () => Config.MeekoPythonPath, () => activeProteinViewer != null && !activeProteinViewer.IsDisposed, TransferPhytochemicalPlantForJarvis, FetchPubChemSmilesAsync, SearchPhytochemicalPlantForJarvisAsync,
            () => EditReceptorGrids(dockingReceptorList!));
        jarvisButton.Click += (_, _) => jarvis.TogglePanel();
        themeToggleButton.Click += (_, _) => ToggleTheme();
        ApplyThemeToExistingControls();
        try { jarvis?.ApplyTheme(darkTheme); } catch { }

        toolStatusTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        toolStatusTimer.Tick += (_, _) => RefreshDashboardStatus();
        toolStatusTimer.Start();

        FormClosing += (_, e) =>
        {
            // REAL application shutdown. This handler must remain non-blocking:
            // never close WebView2 or wait for Whisper/process teardown from the
            // WinForms UI thread. Doing so can make the title-bar X appear frozen.
            if (!shutdownRequested)
            {
                shutdownRequested = true;
                try { toolStatusTimer?.Stop(); } catch { }
                try { jarvis?.ShutdownForOwner(); } catch { }
                // Protein Viewer is intentionally NOT closed synchronously here.
                // The process-level exit below terminates the child window safely.
            }
            e.Cancel = false;
        };
        FormClosed += (_, _) =>
        {
            // Main window is already closed. Do lightweight cleanup only; never
            // synchronously wait on WebView2/Whisper native resources here.
            try { jarvis?.Dispose(); } catch { }
            activeProteinViewer = null;
            proteinViewerBaselinePath = null;
            try { Environment.Exit(0); } catch { }
        };
        ShowPage("Dashboard");
        _ = RefreshToolStatusAsync();
    }

    internal void ShutdownApplicationNow()
    {
        if (shutdownRequested) return;

        // Use exactly the same non-blocking shutdown path as the main title-bar X.
        // Do NOT synchronously close WebView2/Protein Viewer or enumerate/close
        // every Form here; those operations were the source of the UI hang.
        try { Close(); } catch { }
    }

    void TrySetApplicationIcon()
    {
        try
        {
            string iconPath = Path.Combine(AppServices.BaseDir, "assets", "ELB_DockTool.ico");
            if (File.Exists(iconPath)) Icon = new Icon(iconPath);
        }
        catch { }
    }

    void BuildShell()
    {
        header = new Panel { Dock = DockStyle.Top, Height = 128, BackColor = PanelBg, Padding = new Padding(44, 14, 44, 14) };
        header.Paint += (_, e) => { using var p = new Pen(Border); e.Graphics.DrawLine(p, 0, header.Height - 1, header.Width, header.Height - 1); };

        headerLogo = new LogoPanel { Dock = DockStyle.Right, Width = 76, Margin = new Padding(0, 0, 10, 0), DarkTheme = darkTheme };
        pageTitle = new Label { AutoSize = true, Text = "ELB DockTool", Font = new Font("Segoe UI", 25, FontStyle.Bold), ForeColor = TextColor, Location = new Point(44, 7) };
        readyLabel = new Label { AutoSize = true, Text = "● READY", Font = new Font("Segoe UI", 10, FontStyle.Bold), ForeColor = Green, Anchor = AnchorStyles.Top | AnchorStyles.Right, Location = new Point(0, 28) };
        jarvisButton = MakeButton("🤖 JARVIS", 118, 36, Purple, Color.White);
        jarvisButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        jarvisButton.Location = new Point(0, 72);
        themeToggleButton = MakeButton(GetThemeButtonText(), 104, 32, Panel2, TextColor);
        themeToggleButton.Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold);
        themeToggleButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        themeToggleButton.AccessibleName = "Toggle light and dark theme";
        themeToggleButton.Location = new Point(0, 74);
        toolSetupButton = MakeButton("⚙ TOOL SETUP", 132, 32, Panel2, TextColor);
        toolSetupButton.Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold);
        toolSetupButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        toolSetupButton.Location = new Point(0, 74);
        toolSetupButton.Click += (_, _) => OpenOverallToolSetup();
        header.Resize += (_, _) =>
        {
            readyLabel.Left = header.ClientSize.Width - readyLabel.Width - headerLogo.Width - 65;
            jarvisButton.Left = header.ClientSize.Width - jarvisButton.Width - headerLogo.Width - 48;
            themeToggleButton.Left = jarvisButton.Left - themeToggleButton.Width - 10;
            toolSetupButton.Left = Math.Max(20, themeToggleButton.Left - toolSetupButton.Width - 10);
            headerLogo.Invalidate();
        };
        header.Controls.Add(headerLogo); header.Controls.Add(toolSetupButton); header.Controls.Add(themeToggleButton); header.Controls.Add(jarvisButton); header.Controls.Add(readyLabel); header.Controls.Add(pageTitle);

        contentHost = new Panel { Dock = DockStyle.Fill, BackColor = Bg, Padding = new Padding(34, 28, 34, 34), AutoScroll = true };
        menuButton = MakeButton("☰", 44, 44, Purple, TextColor);
        menuButton.FlatStyle = FlatStyle.Flat; menuButton.FlatAppearance.BorderSize = 0; menuButton.Font = new Font("Segoe UI Symbol", 16); menuButton.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        menuButton.Location = new Point(18, ClientSize.Height - 62); menuButton.BringToFront(); menuButton.Click += (_, _) => ToggleNav();
        Controls.Add(contentHost); Controls.Add(header); Controls.Add(menuButton);
        Resize += (_, _) => menuButton.Location = new Point(18, ClientSize.Height - 62);

        navDrawer = new Panel { Width = 270, Height = ClientSize.Height, BackColor = Panel2, Visible = false, Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Bottom };
        navDrawer.Paint += (_, e) => { using var p = new Pen(Border); e.Graphics.DrawLine(p, navDrawer.Width - 1, 0, navDrawer.Width - 1, navDrawer.Height); };
        BuildNav(); Controls.Add(navDrawer); navDrawer.BringToFront(); menuButton.BringToFront();
    }

    string GetThemeButtonText() => darkTheme ? "☀ LIGHT" : "☾ DARK";

    void SetThemePalette(bool dark)
    {
        if (dark)
        {
            Bg = Color.FromArgb(14, 20, 31);
            PanelBg = Color.FromArgb(18, 26, 39);
            Panel2 = Color.FromArgb(25, 34, 50);
            Border = Color.FromArgb(61, 73, 92);
            Purple = Color.FromArgb(176, 102, 255);
            TextColor = Color.FromArgb(242, 245, 250);
            Muted = Color.FromArgb(164, 174, 190);
            Green = Color.FromArgb(50, 220, 145);
            Red = Color.FromArgb(255, 92, 108);
        }
        else
        {
            Bg = Color.White;
            PanelBg = Color.FromArgb(248, 249, 252);
            Panel2 = Color.FromArgb(238, 239, 246);
            Border = Color.FromArgb(190, 194, 204);
            Purple = Color.FromArgb(183, 122, 255);
            TextColor = Color.FromArgb(25, 28, 35);
            Muted = Color.FromArgb(90, 96, 108);
            Green = Color.FromArgb(50, 220, 145);
            Red = Color.FromArgb(255, 92, 108);
        }
    }

    void ToggleTheme()
    {
        darkTheme = !darkTheme;
        Config.ThemeDark = darkTheme;
        try { AppServices.SaveConfig(Config); } catch { }
        SetThemePalette(darkTheme);
        if (headerLogo != null) { headerLogo.DarkTheme = darkTheme; headerLogo.Invalidate(); }
        if (navLogo != null) { navLogo.DarkTheme = darkTheme; navLogo.Invalidate(); }
        ApplyThemeToExistingControls();
        themeToggleButton.Text = GetThemeButtonText();
        try { jarvis?.ApplyTheme(darkTheme); } catch { }
        RefreshDashboardStatus();
    }

    void ApplyThemeToExistingControls()
    {
        BackColor = Bg;
        ForeColor = TextColor;
        if (header != null)
        {
            header.BackColor = PanelBg;
            pageTitle.ForeColor = TextColor;
            themeToggleButton.BackColor = Panel2;
            themeToggleButton.ForeColor = TextColor;
            themeToggleButton.FlatAppearance.BorderColor = Border;
            themeToggleButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(
                Math.Min(Panel2.R + 16, 255), Math.Min(Panel2.G + 16, 255), Math.Min(Panel2.B + 16, 255));
            if (jarvisButton != null) { jarvisButton.BackColor = Purple; jarvisButton.ForeColor = Color.White; }
        }
        if (contentHost != null) contentHost.BackColor = Bg;
        if (navDrawer != null) navDrawer.BackColor = Panel2;
        if (menuButton != null) { menuButton.BackColor = Purple; menuButton.ForeColor = Color.White; menuButton.FlatAppearance.BorderColor = Purple; }
        foreach (Control c in Controls) ApplyThemeRecursive(c);
    }

    void ApplyThemeRecursive(Control c)
    {
        bool isStatusChip = string.Equals(c.Tag?.ToString(), "StatusChip", StringComparison.Ordinal);
        bool isStatusChipChild = string.Equals(c.Parent?.Tag?.ToString(), "StatusChip", StringComparison.Ordinal);

        if (isStatusChipChild)
        {
            // Keep semantic status-chip indicator/background/text colors intact.
            return;
        }

        if (c is LogoPanel logoControl)
        {
            logoControl.DarkTheme = darkTheme;
            logoControl.BackColor = Color.Transparent;
            logoControl.Invalidate();
        }
        else if (isStatusChip)
        {
            // StatusChip has its own semantic green/red palette. Its children are
            // protected by the parent check above.
        }
        else if (c is DataGridView dgv)
        {
            ApplyDataGridTheme(dgv);
        }
        else if (c is GroupBox groupBox)
        {
            groupBox.BackColor = PanelBg;
            groupBox.ForeColor = Purple;
        }
        else if (c is Panel panel)
        {
            if (ReferenceEquals(panel, contentHost)) panel.BackColor = Bg;
            else if (ReferenceEquals(panel, header)) panel.BackColor = PanelBg;
            else if (ReferenceEquals(panel, navDrawer)) panel.BackColor = Panel2;
            else panel.BackColor = PanelBg;
        }
        else if (c is Form)
        {
            c.BackColor = Bg;
            c.ForeColor = TextColor;
        }
        else if (c is RichTextBox)
        {
            c.BackColor = Panel2;
            c.ForeColor = TextColor;
        }
        else if (c is TextBoxBase || c is ListBox || c is ComboBox || c is NumericUpDown)
        {
            c.BackColor = darkTheme ? Color.FromArgb(27, 37, 55) : Color.White;
            c.ForeColor = TextColor;
        }
        else if (c is CheckBox checkBox)
        {
            c.BackColor = PanelBg;
            c.ForeColor = checkBox.Text.Contains("mandatory", StringComparison.OrdinalIgnoreCase) ? Green : TextColor;
        }
        else if (c is Label label)
        {
            if (label.ForeColor == Color.FromArgb(183, 122, 255) || label.ForeColor == Color.FromArgb(176, 102, 255)) label.ForeColor = Purple;
            else if (label.ForeColor == Color.FromArgb(50, 220, 145)) label.ForeColor = Green;
            else if (label.ForeColor == Color.FromArgb(255, 92, 108)) label.ForeColor = Red;
            else if (label.Text.Contains("AVAILABLE", StringComparison.OrdinalIgnoreCase)) label.ForeColor = Green;
            else if (label.Text.Contains("MISSING", StringComparison.OrdinalIgnoreCase)) label.ForeColor = Red;
            else if (label.ForeColor == Color.FromArgb(90, 96, 108) || label.ForeColor == Color.FromArgb(164, 174, 190)) label.ForeColor = Muted;
            else label.ForeColor = TextColor;
        }
        else if (c is Button button)
        {
            if (button.Text.Contains("JARVIS", StringComparison.OrdinalIgnoreCase) && ReferenceEquals(button, jarvisButton))
            {
                button.BackColor = Purple; button.ForeColor = Color.White;
            }
            else if (button.Text.Contains("START", StringComparison.OrdinalIgnoreCase) ||
                     button.Text.Contains("PREPARE", StringComparison.OrdinalIgnoreCase) ||
                     button.Text == "SEND" ||
                     button.Text.StartsWith("VIEW", StringComparison.OrdinalIgnoreCase))
            {
                button.BackColor = Purple; button.ForeColor = Color.White;
            }
            else
            {
                button.BackColor = Panel2;
                button.ForeColor = TextColor;
            }
            button.FlatAppearance.BorderColor = Border;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(
                Math.Min(button.BackColor.R + 16,255),
                Math.Min(button.BackColor.G + 16,255),
                Math.Min(button.BackColor.B + 16,255));
        }
        else
        {
            c.ForeColor = TextColor;
        }

        foreach (Control child in c.Controls) ApplyThemeRecursive(child);
    }

    void ApplyDataGridTheme(DataGridView grid)
    {
        Color gridBack = darkTheme ? Color.FromArgb(22, 30, 44) : Color.White;
        Color altBack = darkTheme ? Color.FromArgb(28, 38, 55) : Color.FromArgb(246, 247, 250);
        Color headerBack = darkTheme ? Color.FromArgb(25, 34, 50) : Color.FromArgb(232, 234, 240);
        Color selectedBack = darkTheme ? Color.FromArgb(82, 43, 130) : Color.FromArgb(220, 205, 245);
        Color selectedText = darkTheme ? Color.White : Color.FromArgb(30, 20, 45);

        grid.BackgroundColor = gridBack;
        grid.ForeColor = TextColor;
        grid.GridColor = Border;
        grid.EnableHeadersVisualStyles = false;
        grid.DefaultCellStyle.BackColor = gridBack;
        grid.DefaultCellStyle.ForeColor = TextColor;
        grid.DefaultCellStyle.SelectionBackColor = selectedBack;
        grid.DefaultCellStyle.SelectionForeColor = selectedText;
        grid.DefaultCellStyle.Font = new Font("Segoe UI", 9.5F);
        grid.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;

        grid.AlternatingRowsDefaultCellStyle.BackColor = altBack;
        grid.AlternatingRowsDefaultCellStyle.ForeColor = TextColor;
        grid.AlternatingRowsDefaultCellStyle.SelectionBackColor = selectedBack;
        grid.AlternatingRowsDefaultCellStyle.SelectionForeColor = selectedText;

        grid.ColumnHeadersDefaultCellStyle.BackColor = headerBack;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = TextColor;
        grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = headerBack;
        grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = TextColor;
        grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);

        foreach (DataGridViewColumn column in grid.Columns)
        {
            var style = column.DefaultCellStyle;
            style.BackColor = column is DataGridViewButtonColumn ? Panel2 : gridBack;
            style.ForeColor = TextColor;
            style.SelectionBackColor = selectedBack;
            style.SelectionForeColor = selectedText;
        }

        grid.Invalidate();
    }

    void BuildNav()
    {
        // Compact navigation header with the product name and logo.
        navLogo = new LogoPanel { Location = new Point(186, 6), Size = new Size(76, 76), BackColor = Color.Transparent, DarkTheme = darkTheme };
        var title = new Label { Text = "ELB DOCKTOOL", ForeColor = TextColor, Font = new Font("Segoe UI", 12.5F, FontStyle.Bold), AutoSize = false, Size = new Size(150, 25), Location = new Point(24, 24), TextAlign = ContentAlignment.MiddleLeft };
        navDrawer.Controls.Add(navLogo); navDrawer.Controls.Add(title);
        int y = 98;
        foreach (var item in new[] { "Dashboard", "Molecular Docking", "Binding Site Prediction", "Phytochemical Library", "Results", "Molecule Converter", "Settings", "About" })
        {
            var b = new Button { Text = item, Tag = item, Location = new Point(18, y), Size = new Size(234, 46), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(16, 0, 0, 0), Font = new Font("Segoe UI", 10, FontStyle.Bold), ForeColor = TextColor, BackColor = Panel2, FlatStyle = FlatStyle.Flat };
            b.FlatAppearance.BorderColor = Border; b.FlatAppearance.MouseOverBackColor = Color.FromArgb(228, 230, 236);
            b.Click += (_, _) => { ShowPage(item); ToggleNav(false); };
            navDrawer.Controls.Add(b); y += 54;
        }
        var close = MakeButton("Close menu", 234, 40, PanelBg, Muted); close.Location = new Point(18, y + 10); close.Click += (_, _) => ToggleNav(false); navDrawer.Controls.Add(close);
    }

    void ToggleNav(bool? open = null)
    {
        navOpen = open ?? !navOpen; navDrawer.Visible = navOpen; navDrawer.BringToFront(); menuButton.BringToFront();
        menuButton.Text = navOpen ? "×" : "☰";
    }

    void BuildPages()
    {
        pages["Dashboard"] = BuildDashboard();
        pages["Molecular Docking"] = BuildDocking();
        pages["Binding Site Prediction"] = BuildBindingSitePrediction();
        pages["Molecule Converter"] = BuildConverter();
        pages["Phytochemical Library"] = BuildPhytochemicalLibrary();
        pages["Results"] = BuildResults();
        pages["Settings"] = BuildSettings();
        pages["About"] = BuildAbout();

        // Keep pages detached from the scroll host until they are selected.
        // Multiple hidden Dock=Top pages inside an AutoScroll panel can leave
        // stale layout/scroll extents in WinForms and produce the blank viewport.
        foreach (var page in pages.Values)
        {
            page.Dock = DockStyle.None;
            page.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            page.Visible = false;
            page.AutoSize = false;
        }

        contentHost.Resize += (_, _) => ResizeScrollablePages();
        ShowPage("Dashboard");
    }

    int CalculateDirectPageHeight(Panel page)
    {
        if (page == null) return 100;

        int bottom = page.Padding.Top;
        foreach (Control child in page.Controls)
        {
            if (string.Equals(child.Name, "PageBottomRule", StringComparison.Ordinal)) continue;
            bottom = Math.Max(bottom, child.Bottom + child.Margin.Bottom);
        }
        return Math.Max(100, bottom + page.Padding.Bottom + 20);
    }

    void StackPageSections(Panel page)
    {
        int y = page.Padding.Top;
        // Every module uses the full available page width.
        int width = Math.Max(760, page.ClientSize.Width);
        foreach (Control child in page.Controls.Cast<Control>()
                     .Where(c => !string.Equals(c.Name, "PageBottomRule", StringComparison.Ordinal))
                     .OrderBy(c => c.TabIndex))
        {
            // Top-level page sections are explicitly positioned. Keeping their
            // AutoSize/Dock state from the original builder can cause WinForms to
            // recalculate a zero/old height when the module is reattached.
            child.Dock = DockStyle.None;
            child.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            child.AutoSize = false;
            child.Location = new Point(page.Padding.Left, y);
            if (child.Margin.Left == 0 && child.Margin.Right == 0)
                child.Width = Math.Max(0, width - page.Padding.Horizontal);
            y = child.Bottom + child.Margin.Bottom + child.Margin.Top;
        }
    }

    void LayoutActivePage(Panel page)
    {
        if (contentHost == null || contentHost.IsDisposed || page == null) return;

        int availableWidth = Math.Max(760, contentHost.ClientSize.Width - contentHost.Padding.Horizontal);
        // Every module uses the same page-width behavior.
        int leftOffset = 12;
        int targetWidth = Math.Max(760, availableWidth - leftOffset);

        // The page is a fixed-position content surface inside the scroll host.
        // Do not dock it: Dock=Top combined with AutoScroll can preserve a stale
        // layout position after a module switch and leave a blank viewport.
        page.Dock = DockStyle.None;
        page.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        page.Location = new Point(leftOffset, 0);
        page.Width = targetWidth;
        page.AutoSize = false;

        // All top-level module sections are laid out once, deterministically.
        // Do not use the page height as a temporary measurement surface; that was
        // the source of the large startup/switching gaps and scroll lag.
        StackPageSections(page);
        int contentHeight = CalculateDirectPageHeight(page);
        page.Height = Math.Max(contentHeight, 100);

        var bottomRule = page.Controls.Cast<Control>()
            .FirstOrDefault(c => string.Equals(c.Name, "PageBottomRule", StringComparison.Ordinal));
        if (bottomRule != null)
        {
            bottomRule.Dock = DockStyle.None;
            bottomRule.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            bottomRule.Location = new Point(0, Math.Max(0, page.ClientSize.Height - bottomRule.Height));
            bottomRule.Width = page.ClientSize.Width;
        }

        contentHost.AutoScrollMinSize = new Size(availableWidth, Math.Max(page.Height, contentHost.ClientSize.Height));
    }

    void ResizeScrollablePages()
    {
        if (contentHost == null || contentHost.IsDisposed) return;

        var active = pages.FirstOrDefault(x => x.Value.Visible).Value;
        if (active == null) return;

        contentHost.SuspendLayout();
        try
        {
            LayoutActivePage(active);
            contentHost.PerformLayout();
        }
        finally
        {
            contentHost.ResumeLayout(true);
        }
    }

    void ShowPage(string name)
    {
        if (!pages.TryGetValue(name, out var page))
            return;
        if (name == "Settings")
        {
            Config = AppServices.LoadConfig();
            if (settingsMeekoPythonBox != null && !settingsMeekoPythonBox.IsDisposed)
                settingsMeekoPythonBox.Text = string.IsNullOrWhiteSpace(Config.MeekoPythonPath) ? (meekoPythonDisplay ?? "") : Config.MeekoPythonPath;
        }

        contentHost.SuspendLayout();
        try
        {
            // Only the selected page is ever hosted/scrolled.
            contentHost.Controls.Clear();

            foreach (var kv in pages)
                kv.Value.Visible = false;

            page.Visible = true;
            page.Dock = DockStyle.None;
            page.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            page.AutoSize = false;
            page.Tag = name;
            int hostWidth = Math.Max(760, contentHost.ClientSize.Width - contentHost.Padding.Horizontal);
            int initialLeft = 12;
            int initialWidth = Math.Max(760, hostWidth - initialLeft);
            page.Location = new Point(initialLeft, 0);
            page.Size = new Size(initialWidth, Math.Max(100, page.Height));
            contentHost.AutoScrollPosition = Point.Empty;
            contentHost.AutoScrollMinSize = Size.Empty;
            contentHost.Controls.Add(page);

            // Apply the current palette when a page is attached. Hidden pages do
            // not receive theme recursion while detached from the host.
            ApplyThemeRecursive(page);

            pageTitle.Text = name == "Dashboard" ? "ELB DockTool" : name;

            LayoutActivePage(page);

            if (name == "Results") RefreshResults();
            if (name == "Molecular Docking") _ = RefreshToolStatusAsync();
            if (name == "Settings") _ = RefreshToolStatusAsync();

            contentHost.PerformLayout();
            contentHost.AutoScrollPosition = Point.Empty;
            if (contentHost.VerticalScroll.Visible) contentHost.VerticalScroll.Value = contentHost.VerticalScroll.Minimum;
            if (contentHost.HorizontalScroll.Visible) contentHost.HorizontalScroll.Value = contentHost.HorizontalScroll.Minimum;
            contentHost.AutoScrollPosition = Point.Empty;
            contentHost.PerformLayout();
        }
        finally
        {
            contentHost.ResumeLayout(true);
            if (!contentHost.IsDisposed)
            {
                contentHost.AutoScrollPosition = Point.Empty;
                if (contentHost.VerticalScroll.Visible) contentHost.VerticalScroll.Value = contentHost.VerticalScroll.Minimum;
                if (contentHost.HorizontalScroll.Visible) contentHost.HorizontalScroll.Value = contentHost.HorizontalScroll.Minimum;
                contentHost.AutoScrollPosition = Point.Empty;
                contentHost.PerformLayout();
                var activePage = pages.FirstOrDefault(x => x.Value.Visible).Value;
                if (activePage != null)
                {
                    activePage.Dock = DockStyle.None;
                    int hostWidth = Math.Max(760, contentHost.ClientSize.Width - contentHost.Padding.Horizontal);
                    int leftInset = 12;
                    activePage.Left = leftInset;
                    activePage.Width = Math.Max(760, hostWidth - leftInset);
                    activePage.Top = 0;
                }
            }
        }
    }

    Panel PageBase()
    {
        var p = new Panel
        {
            BackColor = Bg,
            Padding = new Padding(0),
            AutoSize = false,
            MinimumSize = new Size(760, 100),
            Dock = DockStyle.Top
        };

        // Every module gets the same real bottom boundary. The boundary is part
        // of the scrollable page content and therefore becomes visible only when
        // the user reaches the actual end of that module.
        var bottomRule = new Panel
        {
            Name = "PageBottomRule",
            Height = 1,
            Dock = DockStyle.Bottom,
            BackColor = Border
        };
        p.Controls.Add(bottomRule);
        return p;
    }

    Panel Card(string title)
    {
        var p = new Panel { BackColor = PanelBg, BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(22), AutoSize = true, Dock = DockStyle.Top, MinimumSize = new Size(0, 100), Margin = new Padding(0, 0, 0, 18) };
        var t = new Label { Text = title, AutoSize = true, ForeColor = Purple, Font = new Font("Segoe UI", 13, FontStyle.Bold), Location = new Point(22, 18) };
        p.Controls.Add(t);
        return p;
    }

    Button MakeButton(string text, int w, int h, Color back, Color fore)
    {
        var b = new Button { Text = text, Size = new Size(w, h), BackColor = back, ForeColor = fore, Font = new Font("Segoe UI", 9F, FontStyle.Bold), FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, TextAlign = ContentAlignment.MiddleCenter, AutoEllipsis = false, UseCompatibleTextRendering = false };
        b.FlatAppearance.BorderColor = Border; b.FlatAppearance.BorderSize = 1; b.FlatAppearance.MouseOverBackColor = Color.FromArgb(Math.Min(back.R + 18, 255), Math.Min(back.G + 18, 255), Math.Min(back.B + 18, 255));
        return b;
    }

    Label MutedLabel(string s) => new() { Text = s, AutoSize = true, ForeColor = Muted, Font = new Font("Segoe UI", 9.5F) };
    TextBox Box(int width = 320) => new() { Width = width, Height = 32, BackColor = Color.White, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 10F) };
    ListBox StyledListBox(Point location, Size size) => new()
    {
        Location = location,
        Size = size,
        BackColor = Color.White,
        ForeColor = TextColor,
        BorderStyle = BorderStyle.FixedSingle,
        Font = new Font("Segoe UI", 9.5F),
        IntegralHeight = false,
        ItemHeight = 22,
        HorizontalScrollbar = true,
        ScrollAlwaysVisible = false
    };

    Panel BuildDashboard()
    {
        var p = PageBase();

        // Dashboard is intentionally restored as the full workflow dashboard:
        // 1. Daily CADD Insight
        // 2. Workflow
        // 3. Tool Status
        // 4. A clean docking workspace
        // All sections use the full available application width.

        // 1. Daily CADD Insight
        var quoteCard = Card("Daily CADD Insight");
        quoteCard.Height = 270;

        var quoteCategory = new Label
        {
            AutoSize = true,
            ForeColor = Green,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            Location = new Point(22, 76)
        };

        var quoteText = new Label
        {
            AutoSize = false,
            ForeColor = TextColor,
            Font = new Font("Segoe UI", 14F, FontStyle.Italic),
            Location = new Point(22, 102),
            Size = new Size(Math.Max(500, quoteCard.ClientSize.Width - 44), 105),
            MaximumSize = new Size(Math.Max(500, quoteCard.ClientSize.Width - 44), 105),
            AutoEllipsis = false
        };

        var nextQuote = MakeButton("NEW QUOTE", 135, 36, Panel2, TextColor);
        nextQuote.Location = new Point(22, 218);

        void ShowRandomQuote()
        {
            bool cadd = Random.Shared.Next(2) == 0;
            var q = QuoteBank.GetRandom(cadd);
            quoteCategory.Text = cadd ? "CADD / MOLECULAR DOCKING" : "PHARMACEUTICAL SCIENCES / DRUG DISCOVERY";
            quoteText.Text = "“" + q + "”";
        }

        nextQuote.Click += (_, _) => ShowRandomQuote();
        quoteCard.Resize += (_, _) =>
        {
            int width = Math.Max(500, quoteCard.ClientSize.Width - 44);
            quoteText.Width = width;
            quoteText.MaximumSize = new Size(width, 105);
        };
        ShowRandomQuote();
        quoteCard.Controls.AddRange(new Control[] { quoteCategory, quoteText, nextQuote });
        p.Controls.Add(quoteCard);

        // 2. Workflow
        var workflow = Card("Workflow");
        workflow.Height = 205;
        var workflowText = new Label
        {
            Text = "1   Choose a protein: enter a PDB ID or open a local PDB file.\n" +
                   "2   Prepare the protein: check the structure and repair missing atoms if needed.\n" +
                   "3   Add a ligand: open a structure file or enter a SMILES string.\n" +
                   "4   Set the binding site and adjust the docking box.\n" +
                   "5   Run AutoDock Vina.\n" +
                   "6   Review the binding poses and protein–ligand interactions.",
            AutoSize = true,
            ForeColor = TextColor,
            Font = new Font("Segoe UI", 10.5F),
            Location = new Point(22, 62)
        };
        workflow.Controls.Add(workflowText);
        p.Controls.Add(workflow);

        // 3. Tool Status
        var status = Card("Tool Status");
        status.Height = 180;
        var statusFlow = new FlowLayoutPanel
        {
            Location = new Point(22, 78),
            Size = new Size(Math.Max(300, status.ClientSize.Width - 44), 70),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            AutoScroll = true,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            BackColor = Color.Transparent,
            Padding = Padding.Empty,
            Margin = Padding.Empty
        };
        dashboardStatusFlow = statusFlow;
        status.Resize += (_, _) =>
        {
            statusFlow.Width = Math.Max(300, status.ClientSize.Width - 44);
        };
        status.Controls.Add(statusFlow);
        p.Controls.Add(status);
        RefreshDashboardStatus();

        // 4. A clean docking workspace — requested button order.
        var hero = Card("Docking Workspace");
        hero.Height = 180;

        var actionFlow = new FlowLayoutPanel
        {
            Location = new Point(22, 88),
            Size = new Size(Math.Max(600, hero.ClientSize.Width - 44), 52),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            AutoScroll = true,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            BackColor = Color.Transparent,
            Padding = Padding.Empty,
            Margin = Padding.Empty
        };
        hero.Resize += (_, _) => actionFlow.Width = Math.Max(600, hero.ClientSize.Width - 44);

        var start = MakeButton("START MOLECULAR DOCKING", 300, 44, Purple, Color.White);
        start.Click += (_, _) => ShowPage("Molecular Docking");

        var conv = MakeButton("OPEN CONVERTER", 185, 44, Panel2, TextColor);
        conv.Click += (_, _) => ShowPage("Molecule Converter");

        var phyto = MakeButton("PHYTOCHEMICAL LIBRARY", 260, 44, Panel2, TextColor);
        phyto.Click += (_, _) => ShowPage("Phytochemical Library");

        var binding = MakeButton("BINDING SITE PREDICTION", 225, 44, Panel2, TextColor);
        binding.Click += (_, _) => ShowPage("Binding Site Prediction");

        var clearData = MakeButton("CLEAR DATA", 190, 44, Panel2, TextColor);
        clearData.Click += async (_, _) => await ClearAllToolDataAsync();

        actionFlow.Controls.AddRange(new Control[] { start, conv, phyto, binding, clearData });
        hero.Controls.Add(actionFlow);
        p.Controls.Add(hero);

        return p;
    }

    Control StatusChip(string name, bool ok)
    {
        // Make availability obvious in both themes with a restrained status color.
        Color state = ok ? Green : Red;
        Color chipBack = darkTheme
            ? (ok ? Color.FromArgb(18, 43, 36) : Color.FromArgb(46, 29, 34))
            : (ok ? Color.FromArgb(232, 249, 241) : Color.FromArgb(255, 237, 240));
        Color chipText = darkTheme ? TextColor : Color.FromArgb(25, 28, 35);

        var panel = new Panel
        {
            Width = 270,
            Height = 52,
            BackColor = chipBack,
            Margin = new Padding(0, 0, 12, 0),
            BorderStyle = BorderStyle.FixedSingle,
            Tag = "StatusChip"
        };

        var indicator = new Panel
        {
            Width = 6,
            Height = panel.Height - 2,
            Location = new Point(0, 0),
            BackColor = state
        };

        var label = new Label
        {
            Text = name,
            ForeColor = chipText,
            AutoSize = false,
            Size = new Size(panel.Width - 72, 24),
            Location = new Point(20, 7),
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        };

        var status = new Label
        {
            Text = ok ? "AVAILABLE" : "MISSING",
            ForeColor = state,
            AutoSize = false,
            Size = new Size(panel.Width - 72, 16),
            Location = new Point(20, 30),
            Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        };

        panel.Controls.Add(indicator);
        panel.Controls.Add(label);
        panel.Controls.Add(status);
        return panel;
    }

    string EffectiveVinaPath()
    {
        string bundled = Path.Combine(AppServices.BaseDir, "vina.exe");
        return File.Exists(bundled) ? bundled : AppServices.Resolve(Config.VinaPath);
    }

    string EffectiveVinaSplitPath()
    {
        string bundled = Path.Combine(AppServices.BaseDir, "vina_split.exe");
        return File.Exists(bundled) ? bundled : AppServices.Resolve(Config.VinaSplitPath);
    }

    IEnumerable<(string name, bool ok)> ToolEntries() => new[]
    {
        ("AutoDock Vina", File.Exists(EffectiveVinaPath())),
        ("vina_split", File.Exists(EffectiveVinaSplitPath())),
        ("Open Babel", AppServices.Exists(Config.OpenBabelPath)),
        ("Meeko", meekoAvailable),
        ($"PDBFixer — {pdbFixerStatus.State}" + (string.IsNullOrWhiteSpace(pdbFixerStatus.PdbFixerVersion) ? "" : $" ({pdbFixerStatus.PdbFixerVersion})"), pdbFixerStatus.IsUsable),
    };

    string ProjectFolder(string name)
    {
        string folder = Path.Combine(AppServices.BaseDir, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    string ReceptorsFolder() => ProjectFolder("receptors");
    string LigandsFolder() => ProjectFolder("ligands");
    string ConvertFolder() => ProjectFolder(Path.Combine("ligands", "convert"));

    // If the active ligands came from one minimization run, conversions are kept
    // beside that run. Otherwise they use the normal ligands\convert location.
    string ConversionBaseFolderForInputs(IEnumerable<string> inputs)
    {
        var paths = inputs.Where(File.Exists)
            .Select(Path.GetFullPath)
            .ToList();

        if (paths.Count == 0)
            return ConvertFolder();

        string? runFolder = null;
        foreach (var path in paths)
        {
            string normalized = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string marker = Path.DirectorySeparatorChar + "minimized" + Path.DirectorySeparatorChar;
            int markerIndex = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
                return ConvertFolder();

            int runStart = markerIndex + marker.Length;
            int nextSep = normalized.IndexOf(Path.DirectorySeparatorChar, runStart);
            if (nextSep < 0)
                return ConvertFolder();

            string candidate = normalized.Substring(0, nextSep);
            runFolder = runFolder == null ? candidate
                : string.Equals(runFolder, candidate, StringComparison.OrdinalIgnoreCase) ? runFolder : null;

            if (runFolder == null)
                return ConvertFolder();
        }

        return runFolder != null && Directory.Exists(runFolder)
            ? Path.Combine(runFolder, "convert")
            : ConvertFolder();
    }

    string CopyIntoProjectFolder(string source, string folder)
    {
        Directory.CreateDirectory(folder);
        string baseName = SafeName(Path.GetFileNameWithoutExtension(source));
        string ext = Path.GetExtension(source);
        string destination = Path.Combine(folder, baseName + ext);
        int n = 2;
        while (File.Exists(destination) && !string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
        {
            destination = Path.Combine(folder, $"{baseName}_{n}{ext}");
            n++;
        }
        if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            File.Copy(source, destination, false);
        return destination;
    }

    void AddStoredFiles(ListBox list, string folder, string role)
    {
        // LOAD SAVED has intentionally different storage rules by role:
        //   • Receptors: only publish\receptors\*.pdbqt
        //   • Ligands: only publish\ligands\convert\*.pdbqt
        // Minimization runs are NEVER searched by LOAD SAVED. Their PDBQT files
        // remain available only through the minimization workflow/list that created them.
        string sourceFolder = role.Equals("receptor", StringComparison.OrdinalIgnoreCase)
            ? ReceptorsFolder()
            : ConvertFolder();

        Directory.CreateDirectory(sourceFolder);

        var files = Directory.EnumerateFiles(
                sourceFolder,
                "*.pdbqt",
                SearchOption.AllDirectories)
            .Where(f => string.Equals(Path.GetExtension(f), ".pdbqt", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        int added = 0;
        foreach (var file in files)
        {
            if (role.Equals("receptor", StringComparison.OrdinalIgnoreCase))
            {
                if (!ValidateMoleculeFile(file, "receptor").Ok) continue;
            }
            else
            {
                if (!ValidateMoleculeFile(file, "ligand").Ok) continue;
            }

            if (!list.Items.Contains(file))
            {
                list.Items.Add(file);
                added++;
            }
        }

        MessageBox.Show(
            added > 0 ? $"Loaded {added} saved {role}(s) from:\n{sourceFolder}" : $"No saved {role} files were found in:\n{sourceFolder}",
            "ELB DockTool — Load Saved",
            MessageBoxButtons.OK,
            added > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Information);
    }

    Panel BuildPhytochemicalLibrary()
    {
        var p = PageBase();
        imppat ??= new ImppatDownloader();
        // Phytochemical UI state is kept at form level for the library workflow.
        DataGridView? compoundGrid = null;

        // The preview is kept on the right side of the compound list.
        var structureCache = new Dictionary<string, Image?>(StringComparer.OrdinalIgnoreCase);
        int previewRequest = 0;
        var previewTitle = MutedLabel("2D Structure Preview");
        previewTitle.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
        var previewId = MutedLabel("");
        previewId.AutoSize = false;
        previewId.Size = new Size(285, 22);
        previewId.AutoEllipsis = true;
        var previewBox = new PictureBox
        {
            Size = new Size(300, 220),
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            SizeMode = PictureBoxSizeMode.Zoom
        };
        var previewPanel = new Panel
        {
            Location = new Point(805, 58),
            Size = new Size(315, 332),
            BackColor = Panel2,
            BorderStyle = BorderStyle.FixedSingle
        };
        previewTitle.Location = new Point(10, 10);
        previewId.Location = new Point(10, 34);
        previewBox.Location = new Point(7, 62);
        previewPanel.Controls.AddRange(new Control[] { previewTitle, previewId, previewBox });

        int bundledPlantCount = ImppatLocalDatabase.GetPlantCount();
        int localAssociationCount = ImppatLocalDatabase.GetAssociationCount();
        // Compact plant search row.
        var searchCard = Card("1. Plant Search");
        searchCard.Height = 124;
        var plantBox = Box(520); plantBox.Location = new Point(22, 54); plantBox.Text = "Ocimum tenuiflorum";
        phytochemicalPlantInput = plantBox;
        var search = MakeButton("SEARCH PLANT", 160, 32, Purple, Color.White); search.Location = new Point(555, 54);
        var plantInfoButton = MakeButton("PLANT INFO", 145, 32, Panel2, TextColor); plantInfoButton.Location = new Point(730, 54);
        var bundleReady = ImppatLocalDatabase.IsBundleAvailable && bundledPlantCount > 0 && localAssociationCount > 0;
        var searchStatus = MutedLabel(bundleReady ? "" : "Plant data unavailable");
        searchStatus.Location = new Point(22, 91);
        searchStatus.ForeColor = bundleReady ? Color.FromArgb(28, 145, 95) : Color.FromArgb(170, 95, 25);
        var plantInfoTip = new ToolTip();
        plantInfoTip.SetToolTip(plantInfoButton, "Show plant profile, synonyms, therapeutic uses, herbal formulations and associated phytochemicals.");
        plantInfoButton.Click += (_, _) =>
        {
            try
            {
                var profile = ImppatLocalDatabase.FindPlantProfile(plantBox.Text);
                if (profile == null)
                {
                    MessageBox.Show("No plant profile matched this name. Try its scientific name, common name or a listed synonym.",
                        "Plant Information", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                using var info = new ImppatPlantInformationForm(profile);
                info.ShowDialog(this);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Plant Information", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        int searchGeneration = 0;
        search.Click += async (_, _) =>
        {
            int requestGeneration = ++searchGeneration;
            string plant = plantBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(plant)) { MessageBox.Show("Enter a plant species name.", "IMPPAT"); return; }
            search.Enabled = false;
            try
            {
                jarvisLastPlant = plant;
                searchStatus.Text = "Searching included IMPPAT data...";
                var found = await imppat.FetchPhytochemicalIdsAsync(plant);
                if (requestGeneration != searchGeneration) return;
                phytochemicalCompounds.Clear(); phytochemicalCompounds.AddRange(found);
                PopulatePhytochemicalGrid(compoundGrid!, phytochemicalCompounds);
                var profile = ImppatLocalDatabase.FindPlantProfile(plant);
                searchStatus.Text = found.Count > 0
                    ? $"{profile?.PlantName ?? plant} • {found.Count:N0} compounds"
                    : "No compounds found";
                searchStatus.ForeColor = found.Count > 0 ? Color.FromArgb(28, 145, 95) : Color.FromArgb(170, 95, 25);
                previewId.Text = "";
                if (previewBox.Image != null) previewBox.Image = null;
            }
            catch (Exception ex)
            {
                if (requestGeneration == searchGeneration)
                {
                    searchStatus.Text = "Search failed";
                    MessageBox.Show(ex.Message, "IMPPAT — Plant Search", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            finally
            {
                if (requestGeneration == searchGeneration) search.Enabled = true;
            }
        };
        searchCard.Controls.AddRange(new Control[] { plantBox, search, plantInfoButton, searchStatus });

        var listCard = Card("2. Compound List");
        listCard.Height = 420;
        // Align the compound grid and structure preview at the top of the card.

        compoundGrid = new DataGridView
        {
            Location = new Point(22, 58),
            Size = new Size(760, 257),
            BackgroundColor = Color.White,
            ForeColor = TextColor,
            GridColor = Border,
            BorderStyle = BorderStyle.FixedSingle,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            ReadOnly = true,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoGenerateColumns = false,
            RowHeadersVisible = false,
            EnableHeadersVisualStyles = false,
            ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = Panel2, ForeColor = TextColor, Font = new Font("Segoe UI", 9, FontStyle.Bold)
            },
            DefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = Color.White, ForeColor = TextColor,
                SelectionBackColor = Color.FromArgb(220, 205, 245), SelectionForeColor = Color.Black
            }
        };
        phytochemicalGrid = compoundGrid;
        compoundGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "id", HeaderText = "IMPPAT ID", DataPropertyName = "Id", Width = 145 });
        compoundGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = "Compound reference", DataPropertyName = "Name", Width = 570 });

        compoundGrid.CellMouseEnter += async (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= compoundGrid.Rows.Count) return;
            if (compoundGrid.Rows[e.RowIndex].DataBoundItem is not ImppatDownloader.Compound c) return;

            int request = ++previewRequest;
            previewId.Text = $"{c.Id}  •  {c.Name}";
            previewBox.Image = null;

            if (structureCache.TryGetValue(c.Id, out var cached))
            {
                previewBox.Image = cached;
                return;
            }

            previewId.Text = $"{c.Id}  •  Loading structure...";
            try
            {
                Bitmap? bmp = null;
                string? localImagePath = ImppatLocalDatabase.GetLocal2DImagePath(c.Id);
                if (!string.IsNullOrWhiteSpace(localImagePath))
                {
                    byte[] bytes = await File.ReadAllBytesAsync(localImagePath);
                    using var ms = new MemoryStream(bytes);
                    using var tmp = Image.FromStream(ms);
                    bmp = new Bitmap(tmp);
                }
                else
                {
                    string? localSdfPath = ImppatLocalDatabase.GetLocal2DSdfPath(c.Id);
                    if (!string.IsNullOrWhiteSpace(localSdfPath))
                        bmp = await Task.Run(() => ImppatStructureRenderer.RenderSdf(localSdfPath));

                    // Render the exact x/y coordinates from the dedicated 2D SDF archive.
                    // Do not project a 3D conformer or fetch structures from the website.
                    if (bmp == null)
                        throw new InvalidDataException("No bundled SDF structure is available for this phytochemical, or the local SDF could not be rendered.");
                }
                if (bmp == null) throw new InvalidDataException("No compatible local 2D structure was found.");
                if (request != previewRequest || previewPanel.IsDisposed)
                {
                    bmp.Dispose();
                    return;
                }
                structureCache[c.Id] = bmp;
                previewId.Text = $"{c.Id}  •  {c.Name}";
                previewBox.Image = bmp;
            }
            catch
            {
                if (request == previewRequest && !previewPanel.IsDisposed)
                {
                    structureCache[c.Id] = null;
                    previewId.Text = $"{c.Id}  •  Structure unavailable";
                }
            }
        };

        listCard.Controls.Add(compoundGrid);
        listCard.Controls.Add(previewPanel);

        var filterChecks = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
        string[] filterNames = { "lipinski", "ghose", "veber", "egan", "gsk", "pfizer" };
        int fx = 22;
        foreach (string name in filterNames)
        {
            var cb = new CheckBox
            {
                Text = CultureInfo.CurrentCulture.TextInfo.ToTitleCase(name),
                AutoSize = true,
                ForeColor = TextColor,
                Location = new Point(fx, 323),
                BackColor = Color.Transparent
            };
            filterChecks[name] = cb;
            listCard.Controls.Add(cb);
            fx += 88;
        }

        var apply = MakeButton("APPLY FILTERS", 135, 34, Panel2, TextColor); apply.Location = new Point(22, 360);
        var clearFilter = MakeButton("CLEAR FILTERS", 135, 34, Panel2, TextColor); clearFilter.Location = new Point(165, 360);
        var stopFilter = MakeButton("STOP FILTER", 125, 34, Panel2, TextColor); stopFilter.Location = new Point(308, 360);
        stopFilter.Enabled = false;
        var filterStatus = MutedLabel(""); filterStatus.Location = new Point(445, 368);

        apply.Click += async (_, _) =>
        {
            var active = filterChecks.Where(kv => kv.Value.Checked).Select(kv => kv.Key).ToList();
            if (active.Count == 0)
            {
                PopulatePhytochemicalGrid(compoundGrid!, phytochemicalCompounds);
                filterStatus.Text = "No rules selected — all compounds shown";
                return;
            }
            if (phytochemicalCompounds.Count == 0)
            {
                filterStatus.Text = "Search for a plant first";
                return;
            }
            if (phytochemicalFilterCts != null) return;

            phytochemicalFilterCts = new CancellationTokenSource();
            CancellationToken token = phytochemicalFilterCts.Token;
            apply.Enabled = false;
            clearFilter.Enabled = false;
            stopFilter.Enabled = true;
            filterStatus.Text = "Applying local structure-based rules...";

            try
            {
                var source = phytochemicalCompounds.ToList();
                var result = await Task.Run(
                    () => ImppatLocalDatabase.FilterCompoundsByRules(source, active, token), token);
                token.ThrowIfCancellationRequested();

                PopulatePhytochemicalGrid(compoundGrid!, result.FilteredCompounds);
                string ruleText = string.Join(" + ", active.Select(x => x.ToUpperInvariant()));
                filterStatus.Text = $"Showing {result.FilteredCompounds.Count} of {source.Count} compounds that pass ALL selected rules ({ruleText}; AND)." +
                    (result.MissingPropertyCount > 0 ? $" {result.MissingPropertyCount} compounds lacked a bundled 2D descriptor and were excluded." : "");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                PopulatePhytochemicalGrid(compoundGrid!, phytochemicalCompounds);
                filterStatus.Text = "Filtering stopped — full compound list restored";
            }
            catch (Exception ex)
            {
                PopulatePhytochemicalGrid(compoundGrid!, phytochemicalCompounds);
                filterStatus.Text = "Filter failed: " + ex.Message;
                MessageBox.Show(
                    "The local drug-likeness filter could not be completed.\r\n\r\n" + ex.Message,
                    "IMPPAT — Drug-likeness Filters", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                phytochemicalFilterCts?.Dispose();
                phytochemicalFilterCts = null;
                apply.Enabled = true;
                clearFilter.Enabled = true;
                stopFilter.Enabled = false;
            }
        };

        stopFilter.Click += (_, _) =>
        {
            if (phytochemicalFilterCts != null)
            {
                phytochemicalFilterCts.Cancel();
                filterStatus.Text = "Stopping filter...";
            }
        };

        clearFilter.Click += (_, _) =>
        {
            if (phytochemicalFilterCts != null) return;
            foreach (var cb in filterChecks.Values) cb.Checked = false;
            PopulatePhytochemicalGrid(compoundGrid!, phytochemicalCompounds);
            filterStatus.Text = "All compounds";
        };
        listCard.Controls.AddRange(new Control[] { apply, clearFilter, stopFilter, filterStatus });

        var actionCard = Card("3. Properties & Structure");
        actionCard.Height = 195;

        // Use a fixed two-row table with generous column widths so every action label remains fully visible at normal Windows DPI.
        // This avoids FlowLayoutPanel clipping/wrapping that previously reduced labels such as
        // "DOWNLOAD PDBQT" and "SEND ALL AS PDBQT" to just "DOWNLOAD"/partial text.
        var actionButtons = new TableLayoutPanel
        {
            Location = new Point(22, 50),
            Size = new Size(920, 86),
            ColumnCount = 4,
            RowCount = 2,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
            Padding = new Padding(0),
            GrowStyle = TableLayoutPanelGrowStyle.FixedSize
        };
        actionButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 135));
        actionButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        actionButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        actionButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
        actionButtons.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        actionButtons.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

        var props = MakeButton("PROPERTIES", 129, 36, Panel2, TextColor);
        var send = MakeButton("SEND TO LIGANDS (PDBQT)", 224, 36, Purple, Color.White);
        var sdf = MakeButton("DOWNLOAD SDF", 174, 36, Panel2, TextColor);
        var pdbqt = MakeButton("DOWNLOAD PDBQT", 220, 36, Panel2, TextColor);
        var openFolder = MakeButton("OPEN LIBRARY FOLDER", 224, 36, Panel2, TextColor);
        var sendAllPdbqt = MakeButton("SEND ALL AS PDBQT", 220, 36, Purple, Color.White);
        var sendAllSdf = MakeButton("SEND ALL AS SDF", 174, 36, Purple, Color.White);
        var stopSendAll = MakeButton("STOP SEND ALL", 184, 36, Panel2, TextColor);
        stopSendAll.Enabled = false;

        actionButtons.Controls.Add(props, 0, 0);
        actionButtons.Controls.Add(send, 1, 0);
        actionButtons.Controls.Add(sdf, 2, 0);
        actionButtons.Controls.Add(pdbqt, 3, 0);
        actionButtons.Controls.Add(openFolder, 0, 1);
        actionButtons.Controls.Add(sendAllPdbqt, 1, 1);
        actionButtons.Controls.Add(sendAllSdf, 2, 1);
        actionButtons.Controls.Add(stopSendAll, 3, 1);

        var actionStatus = MutedLabel(""); actionStatus.Location = new Point(22, 150);

        actionCard.Controls.Add(actionButtons);
        actionCard.Controls.Add(actionStatus);

        ImppatDownloader.Compound? SelectedCompound()
        {
            if (compoundGrid?.CurrentRow?.DataBoundItem is ImppatDownloader.Compound c) return c;
            if (compoundGrid != null && compoundGrid.SelectedRows.Count > 0 &&
                compoundGrid.SelectedRows[0].DataBoundItem is ImppatDownloader.Compound c2) return c2;
            return null;
        }

        props.Click += async (_, _) =>
        {
            var c = SelectedCompound();
            if (c == null) { MessageBox.Show("Select a compound first.", "IMPPAT"); return; }

            using var dlg = new Form
            {
                Text = $"{c.Id} — IMPPAT Detailed Properties",
                StartPosition = FormStartPosition.CenterParent,
                Size = new Size(1120, 760),
                MinimumSize = new Size(980, 650),
                BackColor = Bg,
                ForeColor = TextColor,
                Font = Font
            };

            var header = new Label
            {
                Text = $"{c.Name}  •  {c.Id}",
                AutoSize = true,
                ForeColor = TextColor,
                Font = new Font("Segoe UI", 12F, FontStyle.Bold),
                Location = new Point(18, 12)
            };


            var tabs = new TabControl
            {
                Location = new Point(12, 42),
                Size = new Size(1090, 679),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };

            DataGridView MakeDetailGrid(bool descriptor = false)
            {
                var grid = new DataGridView
                {
                    Dock = DockStyle.Fill,
                    ReadOnly = true,
                    AllowUserToAddRows = false,
                    AllowUserToDeleteRows = false,
                    RowHeadersVisible = false,
                    AutoGenerateColumns = false,
                    BackgroundColor = Color.White,
                    ForeColor = TextColor,
                    GridColor = Border,
                    BorderStyle = BorderStyle.FixedSingle,
                    EnableHeadersVisualStyles = false,
                    SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                    AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders,
                    ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
                    {
                        BackColor = Panel2,
                        ForeColor = TextColor,
                        Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                        Padding = new Padding(6, 4, 6, 4)
                    },
                    DefaultCellStyle = new DataGridViewCellStyle
                    {
                        BackColor = Color.White,
                        ForeColor = TextColor,
                        SelectionBackColor = Color.FromArgb(220, 205, 245),
                        SelectionForeColor = Color.Black,
                        Padding = new Padding(6, 4, 6, 4),
                        WrapMode = DataGridViewTriState.True
                    }
                };

                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    HeaderText = descriptor ? "Descriptor" : "Property",
                    Name = "topic",
                    Width = descriptor ? 180 : 405
                });
                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    HeaderText = "Value",
                    Name = "value",
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                });
                return grid;
            }

            // Physicochemical is the only Properties tab that uses the explicit
            // Property name / Tool / Property value layout. All other tabs keep
            // their existing two-column layout and behavior.
            DataGridView MakePhysicochemicalGrid()
            {
                var grid = MakeDetailGrid();
                grid.Columns.Remove("value");
                grid.Columns["topic"].HeaderText = "Property name";
                grid.Columns["topic"].Width = 350;
                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    HeaderText = "Tool",
                    Name = "tool",
                    Width = 130
                });
                grid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    HeaderText = "Property value",
                    Name = "value",
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                });
                return grid;
            }

            DataGridView summaryGrid = MakeDetailGrid();
            DataGridView physchemGrid = MakePhysicochemicalGrid();
            DataGridView druglikeGrid = MakeDetailGrid();
            DataGridView admetGrid = MakeDetailGrid();
            DataGridView padelGrid = MakeDetailGrid(true);
            DataGridView targetsGrid = MakeDetailGrid();
            DataGridView bioactivityGrid = MakeDetailGrid();

            // ADMET is a clean, read-only property table. The user asked for the
            // three action buttons to be removed; result retrieval is handled by
            // the shared PK_ADME store and JARVIS command workflow.
            admetGrid.Dock = DockStyle.Fill;

            var padelHost = new Panel { Dock = DockStyle.Fill, BackColor = Bg };
            padelGrid.Dock = DockStyle.Fill;
            padelHost.Controls.Add(padelGrid);

            TabPage AddTab(string title, Control control)
            {
                var page = new TabPage(title)
                {
                    BackColor = Bg,
                    ForeColor = TextColor,
                    Padding = new Padding(4)
                };
                control.Dock = DockStyle.Fill;
                page.Controls.Add(control);
                tabs.TabPages.Add(page);
                return page;
            }

            AddTab("Summary", summaryGrid);
            AddTab("Physicochemical", physchemGrid);
            AddTab("Drug-likeness", druglikeGrid);
            AddTab("ADMET", admetGrid);
            AddTab("PaDEL", padelHost);
            druglikeGrid.Columns["topic"].Width = 205;
            druglikeGrid.Columns["value"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            druglikeGrid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            druglikeGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders;
            druglikeGrid.CellFormatting += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex != druglikeGrid.Columns["value"].Index) return;
                string value = Convert.ToString(e.Value) ?? string.Empty;
                if (value.StartsWith("PASS", StringComparison.OrdinalIgnoreCase) ||
                    value.StartsWith("NO ALERT", StringComparison.OrdinalIgnoreCase))
                    e.CellStyle.ForeColor = Color.FromArgb(24, 125, 70);
                else if (value.StartsWith("FAIL", StringComparison.OrdinalIgnoreCase) ||
                         value.StartsWith("ALERT", StringComparison.OrdinalIgnoreCase))
                    e.CellStyle.ForeColor = Color.FromArgb(180, 55, 55);
            };
            admetGrid.Columns["topic"].Width = 255;
            admetGrid.Columns["value"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            admetGrid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            admetGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders;
            padelGrid.Columns["topic"].Width = 255;
            padelGrid.Columns["value"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            padelGrid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            padelGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders;
            AddTab("Human Targets", targetsGrid);
            AddTab("Bioactivity", bioactivityGrid);
            bioactivityGrid.Columns["topic"].Width = 300;
            bioactivityGrid.Columns["value"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            bioactivityGrid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            bioactivityGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders;

            dlg.Controls.Add(header);
            dlg.Controls.Add(tabs);

            ImppatDownloader.DetailedCompoundInfo? activeDetails = null;
            string activeCanonicalSmiles = string.Empty;

            void RefreshAdmetGrid()
            {
                admetGrid.Rows.Clear();
                var rows = SwissAdmeResultStore.GetRowsForCompound(c.Id, activeCanonicalSmiles);
                if (rows.Count == 0)
                {
                    admetGrid.Rows.Add("Status", "No structure-matched SwissADME reference result is available for this compound.");
                    return;
                }
                foreach (var row in rows)
                    admetGrid.Rows.Add(row.Key, row.Value);
            }

            dlg.Shown += async (_, _) =>
            {
                padelGrid.Rows.Clear();
                padelGrid.Rows.Add("Status", "Calculating descriptors...");
                ImppatDownloader.DetailedCompoundInfo? details = null;
                try
                {
                    details = await imppat!.FetchDetailedCompoundInfoAsync(c.Id);
                }
                catch (Exception ex)
                {
                    summaryGrid.Rows.Clear();
                    summaryGrid.Rows.Add("Status", ex.Message);
                    physchemGrid.Rows.Clear();
                    physchemGrid.Rows.Add("Status", "RDKit", "Physicochemical properties unavailable because the IMPPAT record could not be loaded.");
                    druglikeGrid.Rows.Clear();
                    druglikeGrid.Rows.Add("Status", "No data available");
                    admetGrid.Rows.Clear();
                    admetGrid.Rows.Add("Status", "No data available");
                    padelGrid.Rows.Clear();
                    padelGrid.Rows.Add("Status", "No PaDEL descriptors available");
                    targetsGrid.Rows.Clear();
                    targetsGrid.Rows.Add("Status", "No target records available for this identifier");
                    bioactivityGrid.Rows.Clear();
                    bioactivityGrid.Rows.Add("Status", "No bioactivity records available for this identifier");
                    return;
                }

                // RDKit is isolated to the Physicochemical tab. A missing SMILES or
                // broken local RDKit installation must not disable the other tabs.
                await TryCompletePhysicochemicalWithRdKitAsync(details, c.Id);
                activeDetails = details;
                activeCanonicalSmiles = details.Summary
                    .FirstOrDefault(x => x.Key.Equals("Canonical SMILES (RDKit)", StringComparison.OrdinalIgnoreCase))
                    .Value ?? string.Empty;

                FillGrid(summaryGrid, details.Summary);
                FillGrid(physchemGrid, details.Physicochemical);
                FillGrid(druglikeGrid, details.DrugLikeness);

                RefreshAdmetGrid();

                padelGrid.Rows.Clear();
                foreach (var row in details.PaDEL)
                    padelGrid.Rows.Add(row.Topic, row.Value);
                if (padelGrid.Rows.Count == 0)
                    padelGrid.Rows.Add("Status", "PaDEL descriptors were not returned. They are not included in the supplied IMPPAT data files; install/configure PaDEL-Descriptor to calculate them locally.");

                targetsGrid.Rows.Clear();
                foreach (var row in details.Targets)
                    targetsGrid.Rows.Add(row.Topic, row.Value);
                if (targetsGrid.Rows.Count == 0)
                    targetsGrid.Rows.Add("Status", "No target records available for this identifier");

                bioactivityGrid.Rows.Clear();
                foreach (var row in details.Bioactivity)
                    bioactivityGrid.Rows.Add(row.Topic, row.Value);
                if (bioactivityGrid.Rows.Count == 0)
                    bioactivityGrid.Rows.Add("Status", "No bioactivity records available for this identifier");
            };

            dlg.ShowDialog(this);
        };

        sdf.Click += async (_, _) => await DownloadSelectedPhytochemical(SelectedCompound(), "sdf", actionStatus, false);
        pdbqt.Click += async (_, _) => await DownloadSelectedPhytochemical(SelectedCompound(), "pdbqt", actionStatus, false);
        send.Click += async (_, _) => await DownloadSelectedPhytochemical(SelectedCompound(), "pdbqt", actionStatus, true);

        async Task SendAllVisibleAsync(string format)
        {
            var visible = compoundGrid!.Rows
                .Cast<DataGridViewRow>()
                .Select(r => r.DataBoundItem as ImppatDownloader.Compound)
                .Where(c => c != null)
                .Cast<ImppatDownloader.Compound>()
                .ToList();

            if (visible.Count == 0)
            {
                MessageBox.Show("There are no compounds in the current list.", "IMPPAT", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string fmt = format.ToLowerInvariant();
            string label = fmt == "sdf" ? "SDF" : "PDBQT";
            var confirm = MessageBox.Show(
                $"Send all {visible.Count} visible compounds to Docking → Ligands as {label} files?",
                $"IMPPAT — Send All {label}", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes || phytochemicalSendAllCts != null) return;

            phytochemicalSendAllCts = new CancellationTokenSource();
            var token = phytochemicalSendAllCts.Token;
            sendAllPdbqt.Enabled = false;
            sendAllSdf.Enabled = false;
            stopSendAll.Enabled = true;
            apply.Enabled = false;

            try
            {
                int added = 0, failed = 0;
                for (int i = 0; i < visible.Count; i++)
                {
                    if (token.IsCancellationRequested) break;
                    actionStatus.Text = $"Sending {i + 1}/{visible.Count} as {label}: {visible[i].Id}...";
                    try
                    {
                        string folder = LigandsFolder();
                        Directory.CreateDirectory(folder);
                        string dest = Path.Combine(folder, $"{visible[i].Id}.{fmt}");
                        string result = await DownloadStructureWithBundledFallbackAsync(visible[i], fmt, dest, token);
                        token.ThrowIfCancellationRequested();

                        if (result is "ok" or "skip")
                        {
                            if (dockingLigandList != null &&
                                !dockingLigandList.Items.Cast<string>().Any(x => string.Equals(x, dest, StringComparison.OrdinalIgnoreCase)))
                                dockingLigandList.Items.Add(dest);
                            added++;
                        }
                        else failed++;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch { failed++; }

                    if (token.IsCancellationRequested) break;
                    await Task.Delay(150);
                }

                actionStatus.Text = token.IsCancellationRequested
                    ? $"Stopped: sent {added}/{visible.Count} as {label}" + (failed > 0 ? $" • {failed} failed/missing" : "")
                    : $"Sent {added}/{visible.Count} to Ligands as {label}" + (failed > 0 ? $" • {failed} failed/missing" : "");
            }
            finally
            {
                phytochemicalSendAllCts?.Dispose();
                phytochemicalSendAllCts = null;
                sendAllPdbqt.Enabled = true;
                sendAllSdf.Enabled = true;
                stopSendAll.Enabled = false;
                apply.Enabled = true;
            }
        }

        sendAllPdbqt.Click += async (_, _) => await SendAllVisibleAsync("pdbqt");
        sendAllSdf.Click += async (_, _) => await SendAllVisibleAsync("sdf");

        stopSendAll.Click += (_, _) =>
        {
            if (phytochemicalSendAllCts != null)
            {
                stopSendAll.Enabled = false;
                actionStatus.Text = "Stopping send-all...";
                phytochemicalSendAllCts.Cancel();
            }
        };

        openFolder.Click += (_, _) =>
        {
            string folder = ProjectFolder("phytochemical_library");
            Directory.CreateDirectory(folder);
            OpenFolder(folder);
        };

        // Preserve the intended Phytochemical Library order explicitly.
        // StackPageSections uses TabIndex for deterministic top-to-bottom layout.
        searchCard.TabIndex = 0;
        listCard.TabIndex = 1;
        actionCard.TabIndex = 2;
        p.Controls.Add(searchCard);
        p.Controls.Add(listCard);
        p.Controls.Add(actionCard);

        clearPhytochemicalModuleData = () =>
        {
            // Invalidate in-flight plant and hover-preview responses first.
            searchGeneration++;
            previewRequest++;
            try { phytochemicalFilterCts?.Cancel(); } catch { }
            try { phytochemicalSendAllCts?.Cancel(); } catch { }
            try { phytochemicalDownloadCts?.Cancel(); } catch { }
            var activePreview = previewBox.Image;
            previewBox.Image = null;
            foreach (var image in structureCache.Values.Distinct())
            {
                try { image?.Dispose(); } catch { }
            }
            if (activePreview != null && !structureCache.Values.Any(x => ReferenceEquals(x, activePreview)))
            {
                try { activePreview.Dispose(); } catch { }
            }
            structureCache.Clear();
            previewId.Text = "";
            phytochemicalCompounds.Clear();
            compoundGrid.DataSource = null;
            compoundGrid.Rows.Clear();
            plantBox.Clear();
            searchStatus.Text = "Ready";
            filterStatus.Text = "";
            actionStatus.Text = string.Empty;
            foreach (var check in filterChecks.Values) check.Checked = false;
            search.Enabled = true;
            apply.Enabled = true;
            clearFilter.Enabled = true;
            stopFilter.Enabled = false;
            sendAllPdbqt.Enabled = true;
            sendAllSdf.Enabled = true;
            stopSendAll.Enabled = false;
        };
        return p;
    }

    static async Task TryCompletePhysicochemicalWithRdKitAsync(
        ImppatDownloader.DetailedCompoundInfo details, string imphyId)
    {
        // Prefer local RDKit recalculation for the detailed view. Preserve the
        // precomputed local cache as a reliable fallback if the configured Python
        // environment is unavailable on the user's machine.
        var fallbackPhysicochemical = details.Physicochemical.ToList();
        var fallbackDrugLikeness = details.DrugLikeness.ToList();
        var fallbackAdme = details.ADMET.ToList();
        details.Physicochemical.Clear();

        string id = (imphyId ?? "").Trim().ToUpperInvariant();
        string? smiles = details.Summary
            .FirstOrDefault(x =>
                x.Key.Trim().Equals("SMILES", StringComparison.OrdinalIgnoreCase) ||
                x.Key.Trim().Equals("Canonical SMILES (RDKit)", StringComparison.OrdinalIgnoreCase))
            .Value?.Trim();

        // IMPPAT provides downloadable 2D/3D SDF structures. Prefer 2D SDF,
        // then 3D SDF, then the SMILES extracted from the detailed record.
        string? sdfPath = null;

        try
        {
            string? local2DSdf = ImppatLocalDatabase.GetLocal2DSdfPath(id);
            if (!string.IsNullOrWhiteSpace(local2DSdf))
            {
                sdfPath = local2DSdf;
            }
            else if (ImppatLocalDatabase.TryGetLocalStructureFile(id, "sdf", out string local3DSdf))
            {
                sdfPath = local3DSdf;
            }


        }
        catch
        {
            // SDF acquisition is optional; SMILES remains a valid fallback.
        }

        var candidates = new List<(string File, string Args)>();

        void AddCandidate(string? file, string args = "")
        {
            if (string.IsNullOrWhiteSpace(file))
                return;

            string path = file.Trim().Trim('"');

            if (!Path.IsPathRooted(path))
            {
                try { path = AppServices.Resolve(path); } catch { }
            }

            bool launcher =
                !Path.IsPathRooted(path) &&
                (path.Equals("python", StringComparison.OrdinalIgnoreCase) ||
                 path.Equals("python.exe", StringComparison.OrdinalIgnoreCase) ||
                 path.Equals("py", StringComparison.OrdinalIgnoreCase) ||
                 path.Equals("py.exe", StringComparison.OrdinalIgnoreCase));

            if (!launcher && !File.Exists(path))
                return;

            if (!candidates.Any(x =>
                x.File.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                x.Args == args))
                candidates.Add((path, args));
        }

        try
        {
            var cfg = AppServices.LoadConfig();
            AddCandidate(cfg.MeekoPythonPath);
            AddCandidate(DependencySetupCore.PrivateMeekoPython);
            try { AddCandidate(DependencySetupCore.FindCompatiblePython()); } catch { }
        }
        catch { }

        // PATH fallback. Does not modify ELB configuration.
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "where.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("python.exe");

            using var wp = Process.Start(psi);
            if (wp != null)
            {
                string output = await wp.StandardOutput.ReadToEndAsync();
                await wp.WaitForExitAsync();

                foreach (string line in output.Split(
                    new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries))
                    AddCandidate(line.Trim());
            }
        }
        catch { }

        if (candidates.Count == 0)
        {
            CleanupTempStructure(sdfPath);
            details.Physicochemical.AddRange(fallbackPhysicochemical);
            details.DrugLikeness.Clear();
            details.DrugLikeness.AddRange(fallbackDrugLikeness);
            details.ADMET.Clear();
            details.ADMET.AddRange(fallbackAdme);
            if (details.Physicochemical.Count == 0)
                details.Physicochemical.Add(new KeyValuePair<string, string>(
                    "Status", "RDKit was not found and no precomputed descriptor record is available."));
            if (details.DrugLikeness.Count == 0)
                details.DrugLikeness.Add(new KeyValuePair<string, string>(
                    "Status", "Drug-likeness rules are unavailable because no valid 2D structure descriptor record exists."));
            string cachedSmiles = details.Summary.FirstOrDefault(x => x.Key.Equals("Canonical SMILES (RDKit)", StringComparison.OrdinalIgnoreCase)).Value ?? "";
            await TryCompletePaDELWithPythonAsync(details, cachedSmiles);
            return;
        }

        // The Python side returns an explicit ordered array of 28 records rather
        // than relying on JSON object-key matching. This prevents one descriptor
        // from disappearing because of a key/encoding mismatch.
        const string code = @"import os,json
from rdkit import Chem
from rdkit.Chem import Descriptors,Crippen,Lipinski,rdMolDescriptors

s=os.environ.get('ELB_SMILES','').strip()
sdf=os.environ.get('ELB_SDF','').strip()
m=None

if sdf:
    try:
        supplier=Chem.SDMolSupplier(sdf,removeHs=False,sanitize=True)
        for candidate in supplier:
            if candidate is not None:
                m=candidate
                break
    except Exception:
        m=None
if m is None and s:
    m=Chem.MolFromSmiles(s)
if m is None:
    raise RuntimeError('RDKit could not read the supplied 2D SDF or a verified SMILES')
# The bundled SDF records may contain explicit hydrogen atoms. Remove them before
# calculating standard medicinal-chemistry descriptors so the result agrees with
# the precomputed local cache and standard RDKit conventions.
m=Chem.RemoveHs(m, sanitize=True)
if m is None:
    raise RuntimeError('RDKit could not remove explicit hydrogens from the supplied structure')

atoms=list(m.GetAtoms())
carbon=[a for a in atoms if a.GetAtomicNum()==6]
ncarbon=len(carbon)
nsp=sum(1 for a in carbon if a.GetHybridization()==Chem.HybridizationType.SP)
nsp2=sum(1 for a in carbon if a.GetHybridization()==Chem.HybridizationType.SP2)
nsp3=sum(1 for a in carbon if a.GetHybridization()==Chem.HybridizationType.SP3)
centers=Chem.FindMolChiralCenters(m,includeUnassigned=False)
chiral_carbon=sum(1 for idx,_ in centers if m.GetAtomWithIdx(idx).GetAtomicNum()==6)
stereo=(chiral_carbon/ncarbon) if ncarbon else 0.0
shape=(nsp3/(nsp2+nsp3)) if (nsp2+nsp3) else 0.0
rings=list(m.GetRingInfo().AtomRings())
def aromatic(r): return all(m.GetAtomWithIdx(i).GetIsAromatic() for i in r)
def carbocycle(r): return all(m.GetAtomWithIdx(i).GetAtomicNum()==6 for i in r)
def saturated(r): return all(m.GetAtomWithIdx(i).GetHybridization()==Chem.HybridizationType.SP3 for i in r)
def safe(fn):
    try:
        value=fn()
        return 'N/A' if value is None else str(value)
    except Exception:
        return 'N/A'

mw=float(Descriptors.MolWt(m))
logp=float(Crippen.MolLogP(m))
mr=float(Crippen.MolMR(m))
tpsa=float(rdMolDescriptors.CalcTPSA(m))
hba=int(Lipinski.NumHAcceptors(m))
hbd=int(Lipinski.NumHDonors(m))
rot=int(Lipinski.NumRotatableBonds(m))
heavy=int(m.GetNumHeavyAtoms())
lipinski_checks=[mw>500.0,logp>5.0,hbd>5,hba>10]
lipinski_violations=sum(1 for x in lipinski_checks if x)
lipinski_text=(f'{lipinski_violations} violation(s) of 4 cut-offs; MW={mw:.2f} (limit 500), cLogP={logp:.2f} (limit 5), HBD={hbd} (limit 5), HBA={hba} (limit 10)')
ghose_ok=(160.0<=mw<=480.0 and -0.4<=logp<=5.6 and 40.0<=mr<=130.0 and 20<=heavy<=70)
veber_ok=(rot<=10 and tpsa<=140.0)
egan_ok=(-1.0<=logp<=5.88 and tpsa<=131.6)
gsk_ok=(mw<=400.0 and logp<=4.0)
pfizer_alert=(logp>3.0 and tpsa<75.0)

def criterion(ok): return 'Meets the stated criteria' if ok else 'Outside the stated criteria'
physchem=[
 ('Molecular weight (g/mol)',safe(lambda:f'{mw:.2f}')),
 ('Log P',safe(lambda:f'{logp:.2f}')),
 ('Topological polar surface area (A^2)',safe(lambda:f'{tpsa:.2f}')),
 ('Number of hydrogen bond acceptors',safe(lambda:str(hba))),
 ('Number of hydrogen bond donors',safe(lambda:str(hbd))),
 ('Number of carbon atoms',safe(lambda:str(ncarbon))),
 ('Number of heavy atoms',safe(lambda:str(heavy))),
 ('Number of heteroatoms',safe(lambda:str(sum(1 for a in atoms if a.GetAtomicNum() not in (1,6))))),
 ('Number of nitrogen atoms',safe(lambda:str(sum(1 for a in atoms if a.GetAtomicNum()==7))),),
 ('Number of sulfur atoms',safe(lambda:str(sum(1 for a in atoms if a.GetAtomicNum()==16))),),
 ('Number of chiral carbon atoms',safe(lambda:str(chiral_carbon))),
 ('Stereochemical complexity',safe(lambda:f'{stereo:.2f}')),
 ('Number of sp hybridized carbon atoms',safe(lambda:str(nsp))),
 ('Number of sp2 hybridized carbon atoms',safe(lambda:str(nsp2))),
 ('Number of sp3 hybridized carbon atoms',safe(lambda:str(nsp3))),
 ('Shape complexity',safe(lambda:f'{shape:.2f}')),
 ('Number of rotatable bonds',safe(lambda:str(rot))),
 ('Number of aliphatic carbocycles',safe(lambda:str(sum(1 for r in rings if not aromatic(r) and carbocycle(r))))),
 ('Number of aliphatic heterocycles',safe(lambda:str(sum(1 for r in rings if not aromatic(r) and not carbocycle(r))))),
 ('Number of aliphatic rings',safe(lambda:str(sum(1 for r in rings if not aromatic(r))))),
 ('Number of aromatic carbocycles',safe(lambda:str(sum(1 for r in rings if aromatic(r) and carbocycle(r))))),
 ('Number of aromatic heterocycles',safe(lambda:str(sum(1 for r in rings if aromatic(r) and not carbocycle(r))))),
 ('Number of aromatic rings',safe(lambda:str(sum(1 for r in rings if aromatic(r))))),
 ('Total number of rings',safe(lambda:str(len(rings)))),
 ('Number of saturated carbocycles',safe(lambda:str(sum(1 for r in rings if saturated(r) and carbocycle(r))))),
 ('Number of saturated heterocycles',safe(lambda:str(sum(1 for r in rings if saturated(r) and not carbocycle(r))))),
 ('Number of saturated rings',safe(lambda:str(sum(1 for r in rings if saturated(r))))),
 ('Number of Smallest Set of Smallest Rings (SSSR)',safe(lambda:str(rdMolDescriptors.CalcNumRings(m))))
]
druglike=[
 ('Lipinski Rule of Five',('PASS' if lipinski_violations==0 else 'FAIL') + f' - {lipinski_violations} of 4 violations. Actual: MW {mw:.2f} g/mol (limit <= 500); cLogP {logp:.2f} (<= 5); HBD {hbd} (<= 5); HBA {hba} (<= 10).'),
 ('Ghose filter',('PASS' if ghose_ok else 'FAIL') + f' - Actual: MW {mw:.2f} g/mol; cLogP {logp:.2f}; molar refractivity {mr:.2f}; heavy atoms {heavy}. Required: MW 160-480; cLogP -0.4 to 5.6; refractivity 40-130; heavy atoms 20-70.'),
 ('Veber filter',('PASS' if veber_ok else 'FAIL') + f' - Actual: {rot} rotatable bonds and TPSA {tpsa:.2f} A^2. Required: rotatable bonds <= 10 and TPSA <= 140 A^2.'),
 ('Egan filter',('PASS' if egan_ok else 'FAIL') + f' - Actual: cLogP {logp:.2f} and TPSA {tpsa:.2f} A^2. Required: cLogP -1.0 to 5.88 and TPSA <= 131.6 A^2.'),
 ('GSK 4/400 rule',('PASS' if gsk_ok else 'FAIL') + f' - Actual: MW {mw:.2f} g/mol and cLogP {logp:.2f}. Required: MW <= 400 g/mol and cLogP <= 4.'),
 ('Pfizer 3/75 alert',('NO ALERT - PASS' if not pfizer_alert else 'ALERT - FAIL') + f' - Actual: cLogP {logp:.2f}; TPSA {tpsa:.2f} A^2. Alert is triggered only when cLogP > 3 AND TPSA < 75 A^2.')
]
aromatic_fraction=(sum(1 for a in atoms if a.GetIsAromatic())/heavy) if heavy else 0.0
# SwissADME values are not generated by these local descriptor calculations.
adme=[]
result={
 'physicochemical':physchem,
 'drug_likeness':druglike,
 'adme':adme,
 'canonical_smiles':Chem.MolToSmiles(m,isomericSmiles=True)
}
print(json.dumps(result,separators=(',',':'),ensure_ascii=False))";

        string scriptPath = Path.Combine(
            Path.GetTempPath(), $"elb_rdkit_props_{Guid.NewGuid():N}.py");

        try
        {
            await File.WriteAllTextAsync(
                scriptPath, code, new UTF8Encoding(false));

            List<KeyValuePair<string, string>>? calculatedRows = null;
            List<KeyValuePair<string, string>>? calculatedDrugRows = null;
            List<KeyValuePair<string, string>>? calculatedAdmeRows = null;
            string canonicalSmiles = "";

            foreach (var candidate in candidates)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = candidate.File,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory =
                            Path.GetDirectoryName(candidate.File) ?? AppContext.BaseDirectory
                    };

                    if (!string.IsNullOrWhiteSpace(candidate.Args))
                    {
                        foreach (string arg in candidate.Args.Split(
                            ' ', StringSplitOptions.RemoveEmptyEntries))
                            psi.ArgumentList.Add(arg);
                    }

                    psi.ArgumentList.Add(scriptPath);
                    psi.Environment["ELB_SMILES"] = smiles ?? "";
                    psi.Environment["ELB_SDF"] = sdfPath ?? "";
                    psi.Environment["PYTHONIOENCODING"] = "utf-8";

                    using var process = Process.Start(psi);
                    if (process == null)
                        continue;

                    Task<string> stdoutTask =
                        process.StandardOutput.ReadToEndAsync();
                    Task<string> stderrTask =
                        process.StandardError.ReadToEndAsync();

                    await Task.WhenAll(
                        stdoutTask,
                        stderrTask,
                        process.WaitForExitAsync());

                    if (process.ExitCode != 0)
                        continue;

                    foreach (string line in stdoutTask.Result.Split(
                        new[] { '\r', '\n' },
                        StringSplitOptions.RemoveEmptyEntries).Reverse())
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(line.Trim());
                            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                                continue;

                            static List<KeyValuePair<string, string>> ReadPairs(JsonElement array)
                            {
                                var output = new List<KeyValuePair<string, string>>();
                                if (array.ValueKind != JsonValueKind.Array) return output;
                                foreach (JsonElement item in array.EnumerateArray())
                                {
                                    if (item.ValueKind != JsonValueKind.Array) continue;
                                    var parts = item.EnumerateArray().ToArray();
                                    if (parts.Length != 2) continue;
                                    string key = parts[0].GetString() ?? "";
                                    string value = parts[1].GetString() ?? "";
                                    if (!string.IsNullOrWhiteSpace(key))
                                        output.Add(new KeyValuePair<string, string>(key, value));
                                }
                                return output;
                            }

                            calculatedRows = doc.RootElement.TryGetProperty("physicochemical", out JsonElement physchemArray)
                                ? ReadPairs(physchemArray) : null;
                            calculatedDrugRows = doc.RootElement.TryGetProperty("drug_likeness", out JsonElement drugArray)
                                ? ReadPairs(drugArray) : null;
                            calculatedAdmeRows = doc.RootElement.TryGetProperty("adme", out JsonElement admeArray)
                                ? ReadPairs(admeArray) : null;
                            canonicalSmiles = doc.RootElement.TryGetProperty("canonical_smiles", out JsonElement smilesElement)
                                ? smilesElement.GetString() ?? "" : "";

                            if (calculatedRows != null && calculatedRows.Count > 0)
                                break;
                            calculatedRows = null;
                        }
                        catch (JsonException)
                        {
                            // Try another stdout line.
                        }
                    }

                    if (calculatedRows != null)
                        break;
                }
                catch
                {
                    // Try the next Python candidate.
                }
            }

            if (calculatedRows == null)
            {
                details.Physicochemical.AddRange(fallbackPhysicochemical);
                details.DrugLikeness.Clear();
                details.DrugLikeness.AddRange(fallbackDrugLikeness);
                details.ADMET.Clear();
                details.ADMET.AddRange(fallbackAdme);
                if (details.Physicochemical.Count == 0)
                    details.Physicochemical.Add(new KeyValuePair<string, string>(
                        "Status", "RDKit could not read the bundled structure and no cached properties were available."));
                if (details.DrugLikeness.Count == 0)
                    details.DrugLikeness.Add(new KeyValuePair<string, string>(
                        "Status", "No drug-likeness result is available for this compound."));
                string cachedSmiles = details.Summary.FirstOrDefault(x => x.Key.Equals("Canonical SMILES (RDKit)", StringComparison.OrdinalIgnoreCase)).Value ?? "";
                await TryCompletePaDELWithPythonAsync(details, cachedSmiles);
                return;
            }

            // Preserve the exact requested 28-row order. If an individual
            // descriptor is unavailable, show N/A rather than deleting the row.
            string[] order =
            {
                "Molecular weight (g/mol)",
                "Log P",
                "Topological polar surface area (A^2)",
                "Number of hydrogen bond acceptors",
                "Number of hydrogen bond donors",
                "Number of carbon atoms",
                "Number of heavy atoms",
                "Number of heteroatoms",
                "Number of nitrogen atoms",
                "Number of sulfur atoms",
                "Number of chiral carbon atoms",
                "Stereochemical complexity",
                "Number of sp hybridized carbon atoms",
                "Number of sp2 hybridized carbon atoms",
                "Number of sp3 hybridized carbon atoms",
                "Shape complexity",
                "Number of rotatable bonds",
                "Number of aliphatic carbocycles",
                "Number of aliphatic heterocycles",
                "Number of aliphatic rings",
                "Number of aromatic carbocycles",
                "Number of aromatic heterocycles",
                "Number of aromatic rings",
                "Total number of rings",
                "Number of saturated carbocycles",
                "Number of saturated heterocycles",
                "Number of saturated rings",
                "Number of Smallest Set of Smallest Rings (SSSR)"
            };

            var calculated = new Dictionary<string, string>(
                calculatedRows, StringComparer.OrdinalIgnoreCase);

            foreach (string key in order)
            {
                if (!calculated.TryGetValue(key, out string? value) ||
                    string.IsNullOrWhiteSpace(value))
                    value = "N/A";

                details.Physicochemical.Add(
                    new KeyValuePair<string, string>(key, value));
            }

            // Use explicitly stated RDKit cut-offs for the offline rule screen.
            // These are not presented as IMPPAT experimental values or ADMET results.
            details.DrugLikeness.Clear();
            if (calculatedDrugRows != null && calculatedDrugRows.Count > 0)
                details.DrugLikeness.AddRange(calculatedDrugRows);
            else
                details.DrugLikeness.AddRange(fallbackDrugLikeness);

            details.ADMET.Clear();
            if (calculatedAdmeRows != null && calculatedAdmeRows.Count > 0)
                details.ADMET.AddRange(calculatedAdmeRows);
            else
                details.ADMET.AddRange(fallbackAdme);

            if (!string.IsNullOrWhiteSpace(canonicalSmiles) &&
                !details.Summary.Any(x => x.Key.Equals("Canonical SMILES (RDKit)", StringComparison.OrdinalIgnoreCase)))
                details.Summary.Add(new KeyValuePair<string, string>("Canonical SMILES (RDKit)", canonicalSmiles));

            await TryCompletePaDELWithPythonAsync(details, canonicalSmiles);
        }
        catch (Exception ex)
        {
            // Never let a Physicochemical calculation error disable other tabs.
            details.Physicochemical.Clear();
            details.Physicochemical.AddRange(fallbackPhysicochemical);
            details.DrugLikeness.Clear();
            details.DrugLikeness.AddRange(fallbackDrugLikeness);
            details.ADMET.Clear();
            details.ADMET.AddRange(fallbackAdme);
            if (details.Physicochemical.Count == 0)
                details.Physicochemical.Add(new KeyValuePair<string, string>(
                    "Status", $"RDKit physicochemical calculation failed: {ex.Message}"));
            string cachedSmiles = details.Summary.FirstOrDefault(x => x.Key.Equals("Canonical SMILES (RDKit)", StringComparison.OrdinalIgnoreCase)).Value ?? "";
            try { await TryCompletePaDELWithPythonAsync(details, cachedSmiles); } catch { }
        }
        finally
        {
            try { File.Delete(scriptPath); } catch { }
            CleanupTempStructure(sdfPath);
        }
    }

    static async Task TryCompletePaDELWithPythonAsync(
        ImppatDownloader.DetailedCompoundInfo details, string canonicalSmiles)
    {
        if (details.PaDEL.Count > 0) return;
        if (string.IsNullOrWhiteSpace(canonicalSmiles))
        {
            details.PaDEL.Add(new ImppatDownloader.DetailRow("Status",
                "PaDEL was not run because a canonical SMILES could not be obtained from the bundled 2D structure."));
            return;
        }

        string runner = Path.Combine(AppContext.BaseDirectory, "JARVIS", "Research", "padel_runner.py");
        if (!File.Exists(runner))
        {
            details.PaDEL.Add(new ImppatDownloader.DetailRow("Status",
                "The PaDEL runner file is missing. Restore JARVIS/Research/padel_runner.py from the complete application package."));
            return;
        }

        var candidates = await DiscoverPaDELInterpretersAsync();
        if (candidates.Count == 0)
        {
            details.PaDEL.Add(new ImppatDownloader.DetailRow("Status",
                "PaDEL needs a real 64-bit Python 3.10+ installation and Java 8+. No compatible Python installation was detected."));
            return;
        }

        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(canonicalSmiles));
        string lastError = "No compatible Python interpreter completed PaDEL.";
        string? missingPackageInterpreter = null;
        bool javaMissing = false;

        foreach (string python in candidates)
        {
            var run = await RunPaDELRunnerAsync(python, runner, encoded);
            string parseError = string.Empty;
            if (run.ExitCode == 0 && TryReadPaDELResult(run.Stdout, out var rows, out parseError))
            {
                SavePaDELInterpreter(python);
                details.PaDEL.AddRange(rows);
                details.PaDEL.Insert(0, new ImppatDownloader.DetailRow(
                    "Calculation", $"PaDEL-Descriptor completed successfully ({rows.Count:N0} descriptors)."));
                return;
            }

            string combined = (run.Stdout + Environment.NewLine + run.Stderr).Trim();
            string code = ExtractPaDELErrorCode(run.Stdout);
            if (code.Equals("JAVA_MISSING", StringComparison.OrdinalIgnoreCase))
            {
                javaMissing = true;
                lastError = "Java 8 or newer is not available. Install a 64-bit Java runtime (Temurin 17 is recommended), ensure java.exe is on PATH or configure the Java path in TOOL SETUP, then restart ELB DockTool.";
                break;
            }
            if (code.Equals("JAVA_TOO_OLD", StringComparison.OrdinalIgnoreCase))
            {
                javaMissing = true;
                lastError = "The detected Java version is older than Java 8. Install Java 8+ (Temurin 17 is recommended) and restart ELB DockTool.";
                break;
            }
            if (code.Equals("PYTHON_UNSUPPORTED", StringComparison.OrdinalIgnoreCase) ||
                code.Equals("PYTHON_TOO_OLD", StringComparison.OrdinalIgnoreCase))
            {
                lastError = "PaDELPy 0.1.17 declares Python 3.10+ support. Select a 64-bit Python 3.10 or newer interpreter; versions newer than the published classifiers should be tested with a real molecule.";
                continue;
            }
            if (code.Equals("PADELPY_MISSING", StringComparison.OrdinalIgnoreCase))
            {
                missingPackageInterpreter ??= python;
                lastError = "PaDELPy is not installed in " + python;
                continue;
            }
            lastError = !string.IsNullOrWhiteSpace(parseError) ? parseError :
                        !string.IsNullOrWhiteSpace(combined) ? combined :
                        $"PaDEL runner exited with code {run.ExitCode}.";
        }

        if (!javaMissing && missingPackageInterpreter != null)
        {
            bool shouldAttempt;
            lock (PaDELInstallAttemptsLock)
                shouldAttempt = PaDELInstallAttempts.Add(missingPackageInterpreter);

            if (shouldAttempt)
            {
                await PaDELInstallGate.WaitAsync();
                try
                {
                    details.PaDEL.Clear();
                    details.PaDEL.Add(new ImppatDownloader.DetailRow("Status", "Setting up PaDEL..."));
                    var install = await InstallPaDELPackageAsync(missingPackageInterpreter);
                    if (install.ExitCode == 0)
                    {
                        SavePaDELInterpreter(missingPackageInterpreter);
                        var rerun = await RunPaDELRunnerAsync(missingPackageInterpreter, runner, encoded);
                        string installedParseError = string.Empty;
                        if (rerun.ExitCode == 0 && TryReadPaDELResult(rerun.Stdout, out var installedRows, out installedParseError))
                        {
                            details.PaDEL.Clear();
                            details.PaDEL.AddRange(installedRows);
                            details.PaDEL.Insert(0, new ImppatDownloader.DetailRow(
                                "Calculation", $"PaDEL-Descriptor completed successfully ({installedRows.Count:N0} descriptors)."));
                            return;
                        }
                        lastError = (rerun.Stdout + Environment.NewLine + rerun.Stderr + Environment.NewLine + installedParseError).Trim();
                    }
                    else
                    {
                        lastError = (install.Stdout + Environment.NewLine + install.Stderr).Trim();
                    }
                }
                finally
                {
                    PaDELInstallGate.Release();
                }
            }
            else
            {
                lastError = "PaDEL setup was already attempted for this Python installation during this session.";
            }
        }

        details.PaDEL.Add(new ImppatDownloader.DetailRow("Status", javaMissing
            ? lastError
            : "PaDEL descriptors were not calculated. " + lastError));
    }

    static void SavePaDELInterpreter(string python)
    {
        try
        {
            var config = AppServices.LoadConfig();
            if (!string.Equals(config.PaDEL_PythonPath, python, StringComparison.OrdinalIgnoreCase))
            {
                config.PaDEL_PythonPath = python;
                AppServices.SaveConfig(config);
            }
        }
        catch { }
    }

    static async Task<List<string>> DiscoverPaDELInterpretersAsync()
    {
        var rawCandidates = new List<string>();
        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            string path = candidate.Trim().Trim('"');
            if (!Path.IsPathRooted(path) || !File.Exists(path)) return;
            if (path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return;
            if (!Path.GetFileName(path).Equals("python.exe", StringComparison.OrdinalIgnoreCase)) return;
            if (!rawCandidates.Any(x => x.Equals(path, StringComparison.OrdinalIgnoreCase)))
                rawCandidates.Add(path);
        }

        try
        {
            var cfg = AppServices.LoadConfig();
            Add(cfg.PaDEL_PythonPath);
            Add(cfg.MeekoPythonPath);
        }
        catch { }

        Add(Environment.GetEnvironmentVariable("ELB_PADEL_PYTHON"));
        Add(Environment.GetEnvironmentVariable("ELB_JARVIS_PYTHON"));
        try { Add(DependencySetupCore.PrivateMeekoPython); } catch { }
        try { Add(DependencySetupCore.FindCompatiblePython()); } catch { }

        // Prefer explicitly supported Python versions through the Windows py launcher.
        // Resolve to sys.executable so the app never invokes the Microsoft Store alias.
        foreach (string version in new[] { "3.15", "3.14", "3.13", "3.12", "3.11", "3.10" })
        {
            string? resolved = await ResolvePythonLauncherAsync("-" + version);
            Add(resolved);
        }

        // Add actual python.exe paths from PATH, excluding WindowsApps execution aliases.
        try
        {
            var where = new ProcessStartInfo
            {
                FileName = "where.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            where.ArgumentList.Add("python.exe");
            using var process = Process.Start(where);
            if (process != null)
            {
                string output = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    Add(line.Trim());
            }
        }
        catch { }

        // Common per-user and machine-wide Python installation roots.
        foreach (string root in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Python"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Python"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Python")
        })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (string exe in Directory.EnumerateFiles(root, "python.exe", SearchOption.AllDirectories))
                    if (!exe.Contains(@"\Scripts\", StringComparison.OrdinalIgnoreCase))
                        Add(exe);
            }
            catch { }
        }

        var compatible = new List<(string Path, Version Version)>();
        foreach (string candidate in rawCandidates)
        {
            var probe = await ProbePaDELInterpreterAsync(candidate);
            if (!probe.Compatible || string.IsNullOrWhiteSpace(probe.Executable)) continue;
            if (!compatible.Any(x => x.Path.Equals(probe.Executable, StringComparison.OrdinalIgnoreCase)))
                compatible.Add((probe.Executable, probe.Version));
        }

        return compatible
            .OrderByDescending(x => x.Version)
            .Select(x => x.Path)
            .ToList();
    }

    private sealed record PythonProbe(bool Compatible, string Executable, Version Version, string Message);

    static async Task<string?> ResolvePythonLauncherAsync(string selector)
    {
        foreach (string launcher in new[] { "py.exe", "py" })
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = launcher, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                psi.ArgumentList.Add(selector);
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("import sys; print(sys.executable)");
                using var process = Process.Start(psi);
                if (process == null) continue;
                string output = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                string path = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim()).FirstOrDefault() ?? "";
                if (process.ExitCode == 0 && Path.IsPathRooted(path) && File.Exists(path) &&
                    !path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase))
                    return path;
            }
            catch { }
        }
        return null;
    }

    static async Task<PythonProbe> ProbePaDELInterpreterAsync(string candidate)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = candidate, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import sys,struct; print(sys.executable); print('%d.%d' % (sys.version_info.major, sys.version_info.minor)); print(struct.calcsize('P')*8)");
            using var process = Process.Start(psi);
            if (process == null) return new(false, "", new Version(0, 0), "Could not start Python.");
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0) return new(false, "", new Version(0, 0), stderrTask.Result);
            string[] lines = stdoutTask.Result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 3 || !Version.TryParse(lines[1], out var version) ||
                !int.TryParse(lines[2], out int bits))
                return new(false, "", new Version(0, 0), "Python version probe did not return expected output.");
            bool supported = version.Major == 3 && version.Minor >= 10 && bits == 64;
            string executable = lines[0].Trim();
            return new(supported && File.Exists(executable), executable, version,
                supported ? "Compatible Python" : "PaDEL requires 64-bit Python 3.10 or newer.");
        }
        catch (OperationCanceledException)
        {
            return new(false, "", new Version(0, 0), "Python version probe timed out.");
        }
        catch (Exception ex)
        {
            return new(false, "", new Version(0, 0), ex.Message);
        }
    }

    private sealed record PaDELProcessResult(int ExitCode, string Stdout, string Stderr);

    static async Task<PaDELProcessResult> RunPaDELRunnerAsync(string python, string runner, string encodedSmiles)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = python, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(runner) ?? AppContext.BaseDirectory
            };
            psi.ArgumentList.Add(runner);
            psi.ArgumentList.Add(encodedSmiles);
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            try
            {
                string javaPath = AppServices.LoadConfig().P2RankJavaPath;
                if (string.IsNullOrWhiteSpace(javaPath) || (!File.Exists(javaPath) && !javaPath.Equals("java", StringComparison.OrdinalIgnoreCase)))
                    javaPath = P2RankService.FindBundledJava();
                if (!string.IsNullOrWhiteSpace(javaPath) && File.Exists(javaPath))
                {
                    string javaDir = Path.GetDirectoryName(javaPath) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(javaDir))
                        psi.Environment["PATH"] = javaDir + Path.PathSeparator + (psi.Environment["PATH"] ?? Environment.GetEnvironmentVariable("PATH") ?? "");
                }
            }
            catch { }

            using var process = Process.Start(psi);
            if (process == null) return new PaDELProcessResult(-1, "", "Python process could not be started.");
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(timeout.Token));
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new PaDELProcessResult(-1, stdoutTask.IsCompleted ? stdoutTask.Result : "", "PaDEL exceeded the 180-second time limit.");
            }
            return new PaDELProcessResult(process.ExitCode, stdoutTask.Result, stderrTask.Result);
        }
        catch (Exception ex)
        {
            return new PaDELProcessResult(-1, "", ex.Message);
        }
    }

    static async Task<PaDELProcessResult> InstallPaDELPackageAsync(string python)
    {
        async Task<PaDELProcessResult> RunInstallAsync(bool userInstall)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = python, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                psi.ArgumentList.Add("-m");
                psi.ArgumentList.Add("pip");
                psi.ArgumentList.Add("install");
                psi.ArgumentList.Add("--upgrade");
                psi.ArgumentList.Add("--disable-pip-version-check");
                psi.ArgumentList.Add("--no-input");
                if (userInstall) psi.ArgumentList.Add("--user");
                psi.ArgumentList.Add("padelpy==0.1.17");

                using var process = Process.Start(psi);
                if (process == null)
                    return new PaDELProcessResult(-1, "", "Could not start pip for the selected Python interpreter.");

                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(timeout.Token));
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return new PaDELProcessResult(-1,
                        stdoutTask.IsCompleted ? stdoutTask.Result : "",
                        "PaDELPy installation timed out after five minutes.");
                }
                return new PaDELProcessResult(process.ExitCode, stdoutTask.Result, stderrTask.Result);
            }
            catch (Exception ex)
            {
                return new PaDELProcessResult(-1, "", ex.Message);
            }
        }

        var regular = await RunInstallAsync(userInstall: false);
        if (regular.ExitCode == 0) return regular;

        // If the interpreter is installed machine-wide and the app lacks write
        // access to its site-packages, retry using the user's site-packages.
        var perUser = await RunInstallAsync(userInstall: true);
        if (perUser.ExitCode == 0) return perUser;

        return new PaDELProcessResult(perUser.ExitCode,
            regular.Stdout + Environment.NewLine + perUser.Stdout,
            regular.Stderr + Environment.NewLine + perUser.Stderr);
    }

    static string ExtractPaDELErrorCode(string output)
    {
        foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            try
            {
                using var doc = JsonDocument.Parse(line.Trim());
                if (doc.RootElement.TryGetProperty("code", out JsonElement code))
                    return code.GetString() ?? string.Empty;
            }
            catch { }
        }
        return string.Empty;
    }

    static bool TryReadPaDELResult(string output, out List<ImppatDownloader.DetailRow> rows, out string error)
    {
        rows = new List<ImppatDownloader.DetailRow>();
        error = string.Empty;
        foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            try
            {
                using var doc = JsonDocument.Parse(line.Trim());
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (doc.RootElement.TryGetProperty("error", out JsonElement errorElement))
                {
                    error = errorElement.GetString() ?? "PaDEL returned an unspecified error.";
                    continue;
                }
                foreach (JsonProperty property in doc.RootElement.EnumerateObject().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (property.Name is "engine" or "version" or "molecule") continue;
                    string value = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString() ?? "",
                        JsonValueKind.Number => property.Value.ToString(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        _ => ""
                    };
                    if (!string.IsNullOrWhiteSpace(property.Name) && !string.IsNullOrWhiteSpace(value))
                        rows.Add(new ImppatDownloader.DetailRow(property.Name, value));
                }
                if (rows.Count > 0) return true;
            }
            catch (JsonException) { }
        }
        if (string.IsNullOrWhiteSpace(error)) error = "PaDEL runner returned no descriptor values.";
        return false;
    }

    static void CleanupTempStructure(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            string fullPath = Path.GetFullPath(path);
            string tempRoot = Path.GetFullPath(Path.GetTempPath());
            bool isAppTempFile = fullPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) &&
                                 Path.GetFileName(fullPath).StartsWith("elb_imppat_", StringComparison.OrdinalIgnoreCase);
            if (isAppTempFile) File.Delete(fullPath);
        }
        catch { }
    }


    static void FillGrid(DataGridView grid, IEnumerable<KeyValuePair<string, string>> rows)
    {
        grid.Rows.Clear();
        bool isPhyschem = grid.Columns.Contains("tool");
        foreach (var row in rows)
        {
            string topic = row.Key?.Trim() ?? "";
            string value = row.Value?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(topic) && !string.IsNullOrWhiteSpace(value))
            {
                if (isPhyschem)
                    grid.Rows.Add(topic, "RDKit", value);
                else
                    grid.Rows.Add(topic, value);
            }
        }
        if (grid.Rows.Count == 0)
        {
            if (isPhyschem)
                grid.Rows.Add("Status", "RDKit", "No physicochemical properties available");
            else
                grid.Rows.Add("Status", "No data available");
        }
    }

    static string ShowTabTitle(string tab) => tab switch
    {
        "physchem" => "Physicochemical",
        "druglike" => "Drug-likeness",
        "admet" => "ADMET",
        _ => tab
    };

    void PopulatePhytochemicalGrid(DataGridView grid, IEnumerable<ImppatDownloader.Compound> compounds)
    {
        grid.DataSource = null;
        grid.DataSource = compounds.ToList();
    }

    static bool PropertyContainsAny(string key, params string[] terms)
    {
        string k = key.ToLowerInvariant();
        return terms.Any(t => k.Contains(t.ToLowerInvariant()));
    }

    static Dictionary<string, string> ImportantProperties(Dictionary<string, string> data, string tab)
    {
        var output = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in data)
        {
            string key = kv.Key.Trim();
            string value = kv.Value?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value)) continue;
            if (Regex.IsMatch(key, @"ENSP\d+", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(value, @"ENSP\d+", RegexOptions.IgnoreCase)) continue;

            bool keep = tab switch
            {
                "physchem" => PropertyContainsAny(key,
                    "molecular weight",
                    "log p",
                    "topological polar surface area",
                    "hydrogen bond acceptors",
                    "hydrogen bond donors",
                    "heavy atoms",
                    "heteroatoms",
                    "nitrogen atoms",
                    "sulfur atoms",
                    "rotatable bonds",
                    "aromatic rings",
                    "total number of rings"),

                "druglike" => PropertyContainsAny(key,
                    "lipinski", "ghose", "veber", "egan", "gsk", "pfizer", "qed"),

                "admet" => PropertyContainsAny(key,
                    "bioavailability score",
                    "solubility class [esol]",
                    "solubility class [silicos-it]",
                    "blood brain barrier",
                    "gastrointestinal absorption",
                    "log k",
                    "pains structural alerts",
                    "brenk structural alerts",
                    "cyp1a2 inhibitor",
                    "cyp2c19 inhibitor",
                    "cyp2c9 inhibitor",
                    "cyp2d6 inhibitor",
                    "cyp3a4 inhibitor",
                    "p-glycoprotein substrate"),

                _ => false
            };

            if (keep)
                output[key] = value;
        }

        return output;
    }

    async Task LoadImportantPropertyGridAsync(DataGridView grid, string imphyId, string tab)
    {
        try
        {
            string template = tab switch
            {
                "physchem" => "https://cb.imsc.res.in/imppat/physicochemicalproperties/{0}",
                "druglike" => "https://cb.imsc.res.in/imppat/druglikeproperties/{0}",
                "admet" => "https://cb.imsc.res.in/imppat/admetproperties/{0}",
                _ => ""
            };

            var data = await imppat!.ParsePropertyTableAsync(
                string.Format(template, Uri.EscapeDataString(imphyId)));

            grid.Rows.Clear();

            if (data == null || data.Count == 0)
            {
                grid.Rows.Add("Status", "No data available");
                return;
            }

            var important = ImportantProperties(data, tab);
            foreach (var kv in important)
                grid.Rows.Add(kv.Key, kv.Value);

            if (grid.Rows.Count == 0)
                grid.Rows.Add("Status", "No key properties available for this compound");
        }
        catch (Exception ex)
        {
            grid.Rows.Clear();
            grid.Rows.Add("Status", ex.Message);
        }
    }

    async Task<string> DownloadStructureWithBundledFallbackAsync(
        ImppatDownloader.Compound compound, string format, string destination, CancellationToken token)
    {
        string url = ImppatDownloader.BuildDownloadUrl(compound.Id, format);
        string result = await imppat!.DownloadFileAsync(url, destination, format, token);
        if (result is "ok" or "skip" || !format.Equals("pdbqt", StringComparison.OrdinalIgnoreCase))
            return result;

        // The supplied archive contains 3D SDF records, not PDBQT. If the live
        // PDBQT endpoint is unavailable, convert the included SDF locally with
        // the user's configured Open Babel installation.
        if (!ImppatLocalDatabase.TryGetLocalStructureFile(compound.Id, "sdf", out string localSdf))
            return result;

        string openBabel = AppServices.Resolve(Config.OpenBabelPath);
        if (string.IsNullOrWhiteSpace(openBabel) || !File.Exists(openBabel))
            throw new InvalidOperationException(
                "The bundled IMPPAT dataset has a 3D SDF for this compound but not a PDBQT file. Configure Open Babel in Tool Setup to convert the local SDF to PDBQT, or use DOWNLOAD SDF.");

        string outputFolder = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        Directory.CreateDirectory(outputFolder);
        if (File.Exists(destination)) File.Delete(destination);
        var conversion = await RunProcess(openBabel,
            $"{Q(localSdf)} -o pdbqt -O {Q(destination)} -h", outputFolder, token);
        if (conversion.ExitCode != 0 || !File.Exists(destination) || new FileInfo(destination).Length == 0)
        {
            string detail = string.IsNullOrWhiteSpace(conversion.Stderr) ? conversion.Stdout : conversion.Stderr;
            throw new InvalidOperationException("Local SDF-to-PDBQT conversion failed.\n" + detail.Trim());
        }
        return "ok";
    }

    async Task DownloadSelectedPhytochemical(ImppatDownloader.Compound? compound, string format, Label status, bool sendToLigands)
    {
        if (compound == null) { MessageBox.Show("Select a compound first.", "IMPPAT"); return; }
        if (phytochemicalDownloadCts != null) return;

        phytochemicalDownloadCts = new CancellationTokenSource();
        var token = phytochemicalDownloadCts.Token;
        try
        {
            string folder = sendToLigands ? LigandsFolder() : ProjectFolder("phytochemical_library");
            Directory.CreateDirectory(folder);

            string dest = Path.Combine(folder, $"{compound.Id}.{format}");
            string result = await DownloadStructureWithBundledFallbackAsync(compound, format, dest, token);
            token.ThrowIfCancellationRequested();

            if (sendToLigands && format.Equals("pdbqt", StringComparison.OrdinalIgnoreCase))
            {
                if (dockingLigandList != null &&
                    !dockingLigandList.Items.Cast<string>().Any(x =>
                        string.Equals(x, dest, StringComparison.OrdinalIgnoreCase)))
                    dockingLigandList.Items.Add(dest);

                status.Text = $"Sent to Ligands: {Path.GetFileName(dest)}";
            }
            else
            {
                status.Text = $"{format.ToUpperInvariant()}: {result} — {Path.GetFileName(dest)}";
            }
        }
        catch (OperationCanceledException)
        {
            status.Text = "Download cancelled.";
        }
        catch (Exception ex)
        {
            status.Text = "Failed";
            MessageBox.Show(ex.Message, "IMPPAT — Download", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            phytochemicalDownloadCts?.Dispose();
            phytochemicalDownloadCts = null;
        }
    }

    Panel BuildDocking()
    {
        Directory.CreateDirectory(ReceptorsFolder());
        Directory.CreateDirectory(LigandsFolder());
        Directory.CreateDirectory(ConvertFolder());

        var p = PageBase();
        var row = new TableLayoutPanel { Dock = DockStyle.None, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, ColumnCount = 2, RowCount = 5, AutoSize = false, Height = 1765, Padding = new Padding(0), BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 18) };
        row.RowStyles.Add(new RowStyle(SizeType.Absolute, 708));
        row.RowStyles.Add(new RowStyle(SizeType.Absolute, 348));
        row.RowStyles.Add(new RowStyle(SizeType.Absolute, 303));
        row.RowStyles.Add(new RowStyle(SizeType.Absolute, 253));
        row.RowStyles.Add(new RowStyle(SizeType.Absolute, 153));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        // Receptor-preparation stage. The existing Receptors panel remains the
        // docking hand-off point; this inspector only edits a working PDB copy.
        var prep = Card("1. Receptor Preparation");
        prep.Height = 690;

        var prepInputLabel = MutedLabel("Input receptor");
        prepInputLabel.Location = new Point(22, 72);
        var prepInput = Box(400);
        prepInput.Location = new Point(22, 94);
        receptorInputControl = prepInput;
        var prepBrowse = MakeButton("OPEN PDB", 145, 32, Panel2, TextColor);
        prepBrowse.Location = new Point(430, 94);
        var rcsbPdbLabel = MutedLabel("RCSB Protein Data Bank ID");
        rcsbPdbLabel.Location = new Point(22, 130);
        var rcsbPdbId = Box(150);
        rcsbPdbId.Location = new Point(22, 152);
        rcsbPdbId.MaxLength = 4;
        rcsbPdbId.CharacterCasing = CharacterCasing.Upper;
        var rcsbDownload = MakeButton("DOWNLOAD PDB", 155, 32, Panel2, TextColor);
        rcsbDownload.Location = new Point(182, 152);

        // Right-side structure inspector: the inspector is a separate docking-stage
        // column so it never overlaps the receptor-preparation controls. HETATM
        // entries are grouped by PDB residue/molecule rather than shown atom-by-atom.
        var inspector = new Panel { BackColor = Color.FromArgb(248, 249, 252), BorderStyle = BorderStyle.FixedSingle, Dock = DockStyle.Fill, Margin = new Padding(8, 0, 0, 0), Padding = new Padding(12) };
        var inspectorTitle = new Label { Text = "RECEPTOR STRUCTURE INSPECTOR", Location = new Point(12, 10), AutoSize = true, ForeColor = TextColor, Font = new Font("Segoe UI", 10F, FontStyle.Bold) };
        var atomDetails = new TextBox { Location = new Point(12, 38), Size = new Size(420, 120), Multiline = true, ReadOnly = true, BackColor = Color.White, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 8.5F), ScrollBars = ScrollBars.Both, WordWrap = false, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Text = "" };
        inspector.Controls.Add(inspectorTitle); inspector.Controls.Add(atomDetails);

        var residueLabel = new Label { Text = "RESIDUES", Location = new Point(12, 166), AutoSize = true, ForeColor = Purple, Font = new Font("Segoe UI", 8.5F, FontStyle.Bold) };
        var residueList = StyledListBox(new Point(12, 189), new Size(420, 78)); residueList.SelectionMode = SelectionMode.MultiSimple;
        var hetLabel = new Label { Text = "HETATM GROUPS", Location = new Point(12, 273), AutoSize = true, ForeColor = Color.FromArgb(255, 174, 82), Font = new Font("Segoe UI", 8.5F, FontStyle.Bold) };
        var hetList = StyledListBox(new Point(12, 296), new Size(420, 82)); hetList.SelectionMode = SelectionMode.MultiSimple;
        var waterLabel = new Label { Text = "WATER MOLECULES", Location = new Point(12, 384), AutoSize = true, ForeColor = Green, Font = new Font("Segoe UI", 8.5F, FontStyle.Bold) };
        var waterList = StyledListBox(new Point(12, 407), new Size(420, 62)); waterList.SelectionMode = SelectionMode.MultiSimple;
        var chainLabel = new Label { Text = "CHAINS", Location = new Point(12, 475), AutoSize = true, ForeColor = Color.FromArgb(80, 200, 255), Font = new Font("Segoe UI", 8.5F, FontStyle.Bold) };
        var chainList = StyledListBox(new Point(12, 498), new Size(420, 58)); chainList.SelectionMode = SelectionMode.MultiSimple;
        inspector.Controls.AddRange(new Control[] { residueLabel, residueList, hetLabel, hetList, waterLabel, waterList, chainLabel, chainList });

        var inspectorActions = new FlowLayoutPanel { Location = new Point(12, 568), Size = new Size(645, 76), WrapContents = true, FlowDirection = FlowDirection.LeftToRight, AutoScroll = false, BackColor = Color.Transparent, Padding = new Padding(0), Margin = new Padding(0) };
        var selectAllInspector = MakeButton("SELECT ALL", 150, 34, Panel2, TextColor);
        var deleteSelected = MakeButton("DELETE SELECTED", 150, 34, Color.FromArgb(92, 34, 45), Color.White);
        var restoreOriginal = MakeButton("RESTORE ORIGINAL", 150, 34, Panel2, TextColor);
        var viewInspected = MakeButton("VIEW PROTEIN", 150, 34, Purple, Color.White);
        var saveInspected = MakeButton("SAVE PROTEIN", 150, 34, Panel2, TextColor);
        var bindingSiteButton = MakeButton("BINDING SITE PREDICTION", 185, 34, Panel2, TextColor);
        inspectorActions.Controls.AddRange(new Control[] { selectAllInspector, deleteSelected, restoreOriginal, viewInspected, saveInspected, bindingSiteButton });
        inspector.Controls.Add(inspectorActions);

        List<ReceptorAtomRecord> inspectorAtoms = new();
        List<ReceptorHetGroup> inspectorHetGroups = new();
        inspectorWorkingPath = null;
        string? inspectorOriginalPath = null;

        void RefreshInspector(string path, bool resetOriginal = true)
        {
            residueList.Items.Clear(); hetList.Items.Clear(); waterList.Items.Clear(); chainList.Items.Clear();
            atomDetails.Text = "";
            inspectorAtoms = new List<ReceptorAtomRecord>();
            inspectorHetGroups = new List<ReceptorHetGroup>();
            if (resetOriginal || string.IsNullOrWhiteSpace(inspectorOriginalPath)) inspectorOriginalPath = path;
            inspectorWorkingPath = path;
            string ext = Path.GetExtension(path);
            if (!(ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ent", StringComparison.OrdinalIgnoreCase)) || !File.Exists(path))
            {
                atomDetails.Text = "Detailed inspector currently requires a PDB-format receptor.";
                return;
            }
            try
            {
                inspectorAtoms = ReceptorStructureInspector.ReadPdb(path);
                foreach (var chain in inspectorAtoms
                    .Where(a => a.RecordType == "ATOM" && !a.IsWater)
                    .Select(a => string.IsNullOrWhiteSpace(a.Chain) ? "(blank)" : a.Chain.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    chainList.Items.Add(chain);

                var residueEntries = inspectorAtoms.Where(a => a.RecordType == "ATOM" && !a.IsWater)
                    .GroupBy(a => a.ResidueKey, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
                foreach (var a in residueEntries) residueList.Items.Add(a);
                residueList.DisplayMember = nameof(ReceptorAtomRecord.DisplayResidueKey);

                inspectorHetGroups = inspectorAtoms.Where(a => a.IsHetAtom && !a.IsWater)
                    .GroupBy(a => a.ResidueKey, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new ReceptorHetGroup(g.Key, g.ToList())).ToList();
                foreach (var g in inspectorHetGroups) hetList.Items.Add(g);
                hetList.DisplayMember = nameof(ReceptorHetGroup.DisplayName);

                foreach (var waterGroup in inspectorAtoms.Where(a => a.IsWater)
                    .GroupBy(a => a.ResidueKey, StringComparer.OrdinalIgnoreCase).Select(g => new ReceptorHetGroup(g.Key, g.ToList()))) waterList.Items.Add(waterGroup);
                waterList.DisplayMember = nameof(ReceptorHetGroup.DisplayName);
                atomDetails.Text = $"Atoms: {inspectorAtoms.Count}\r\nResidues: {residueEntries.Count}\r\nHETATM groups: {hetList.Items.Count}\r\nWater molecules: {waterList.Items.Count}\r\n\r\nHETATM coordinates are read directly from PDB columns 31–54 (X/Y/Z, Å).";
            }
            catch (Exception ex) { atomDetails.Text = "Inspector error: " + ex.Message; }
        }

        jarvisClearInspector = () =>
        {
            try
            {
                inspectorOriginalPath = null;
                inspectorWorkingPath = null;
                prepInput.Text = "";
                rcsbPdbId.Clear();
                RefreshInspector("");
                dockingReceptorList?.ClearSelected();
            }
            catch { }
        };

        ListBox? activeInspectorList = null;
        void SetActiveInspectorList(ListBox list)
        {
            activeInspectorList = list;
        }

        residueList.Enter += (_, _) => SetActiveInspectorList(residueList);
        hetList.Enter += (_, _) => SetActiveInspectorList(hetList);
        waterList.Enter += (_, _) => SetActiveInspectorList(waterList);
        chainList.Enter += (_, _) => SetActiveInspectorList(chainList);
        residueList.MouseDown += (_, _) => SetActiveInspectorList(residueList);
        hetList.MouseDown += (_, _) => SetActiveInspectorList(hetList);
        waterList.MouseDown += (_, _) => SetActiveInspectorList(waterList);
        chainList.MouseDown += (_, _) => SetActiveInspectorList(chainList);

        void UpdateStructureDetails()
        {
            var selectedResidues = residueList.SelectedItems.Cast<ReceptorAtomRecord>().ToList();
            var selectedHet = hetList.SelectedItems.Cast<ReceptorHetGroup>().ToList();
            var selectedWater = waterList.SelectedItems.Cast<ReceptorHetGroup>().ToList();

            if (selectedResidues.Count > 0 && selectedHet.Count == 0 && selectedWater.Count == 0)
            {
                if (selectedResidues.Count == 1)
                {
                    var key = selectedResidues[0].ResidueKey;
                    var atoms = inspectorAtoms.Where(a => a.RecordType == "ATOM" && !a.IsWater && a.ResidueKey.Equals(key, StringComparison.OrdinalIgnoreCase));
                    atomDetails.Text = ReceptorStructureInspector.DescribeResidue("RESIDUE", atoms);
                }
                else
                {
                    atomDetails.Text = $"{selectedResidues.Count} residues selected.\r\nSelect exactly one residue to inspect its atom coordinates.\r\nNo arbitrary residue or atom is chosen.";
                }
                return;
            }

            if (selectedHet.Count > 0 && selectedResidues.Count == 0 && selectedWater.Count == 0)
            {
                if (selectedHet.Count == 1) atomDetails.Text = ReceptorStructureInspector.DescribeGroup(selectedHet[0]);
                else atomDetails.Text = $"{selectedHet.Count} HETATM groups selected.\r\nSelect exactly one group to inspect its exact atom coordinates.\r\nNo arbitrary atom is chosen.";
                return;
            }

            if (selectedWater.Count > 0 && selectedResidues.Count == 0 && selectedHet.Count == 0)
            {
                if (selectedWater.Count == 1) atomDetails.Text = ReceptorStructureInspector.DescribeResidue("WATER MOLECULE", selectedWater[0].Atoms);
                else atomDetails.Text = $"{selectedWater.Count} water molecules selected.\r\nSelect exactly one water molecule to inspect its coordinates.";
                return;
            }

            int groups = selectedResidues.Count + selectedHet.Count + selectedWater.Count;
            atomDetails.Text = groups == 0
                ? "Select a residue, HETATM group, or water molecule to inspect exact structure information."
                : "Selections span multiple structure categories. Select items from one category to inspect their details.";
        }
        residueList.SelectedIndexChanged += (_, _) => UpdateStructureDetails();
        hetList.SelectedIndexChanged += (_, _) => UpdateStructureDetails();
        waterList.SelectedIndexChanged += (_, _) => UpdateStructureDetails();
        chainList.SelectedIndexChanged += (_, _) =>
        {
            if (chainList.SelectedItems.Count == 0) { UpdateStructureDetails(); return; }
            var chains = chainList.SelectedItems.Cast<object>().Select(x => x?.ToString() ?? "").ToList();
            var normalized = chains.Select(x => x == "(blank)" ? "" : x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var atoms = inspectorAtoms.Where(a => a.RecordType == "ATOM" && !a.IsWater &&
                normalized.Contains(string.IsNullOrWhiteSpace(a.Chain) ? "" : a.Chain.Trim())).ToList();
            int residues = atoms.Select(a => a.ResidueKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            atomDetails.Text = $"CHAIN{(chains.Count > 1 ? "S" : "")}: {string.Join(", ", chains)}\r\nAtoms: {atoms.Count}\r\nResidues: {residues}\r\n\r\nSelect one or more chains, then click DELETE SELECTED to remove them from the working receptor.";
        };
        // MultiSimple makes a normal left mouse click toggle an item, so a user
        // can select one item and click it again to deselect it without Ctrl.
        // SELECT ALL acts on the last inspector category the user clicked.
        selectAllInspector.Click += (_, _) =>
        {
            if (activeInspectorList == null)
            {
                MessageBox.Show(
                    "Select RESIDUES, HETATM GROUPS, WATER MOLECULES, or CHAINS first, then click SELECT ALL.",
                    "Receptor Structure Inspector",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            foreach (var list in new[] { residueList, hetList, waterList, chainList })
            {
                if (!ReferenceEquals(list, activeInspectorList))
                    list.ClearSelected();
            }

            activeInspectorList.BeginUpdate();
            try
            {
                activeInspectorList.ClearSelected();
                for (int i = 0; i < activeInspectorList.Items.Count; i++)
                    activeInspectorList.SetSelected(i, true);
            }
            finally
            {
                activeInspectorList.EndUpdate();
            }

            UpdateStructureDetails();
        };
        jarvisRefreshInspector = path => RefreshInspector(path);
        prepBrowse.Click += (_, _) =>
        {
            using var d = new OpenFileDialog
            {
                Title = "Select receptor structure",
                Filter = "PDB structures|*.pdb;*.ent|PDB files|*.pdb;*.ent|All files|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (d.ShowDialog() == DialogResult.OK)
            {
                prepInput.Text = d.FileName;
                RefreshInspector(d.FileName);
            }
        };

        rcsbDownload.Click += async (_, _) =>
        {
            string pdbId = rcsbPdbId.Text.Trim().ToUpperInvariant();
            if (!Regex.IsMatch(pdbId, "^[A-Z0-9]{4}$"))
            {
                MessageBox.Show("Enter a valid 4-character RCSB PDB ID, for example 5KIR or 1HSG.", "ELB DockTool — RCSB PDB", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            rcsbDownload.Enabled = false;
            try
            {
                string folder = Path.Combine(AppServices.BaseDir, "workspace", "receptor_preparation", "downloads");
                Directory.CreateDirectory(folder);
                string destination = Path.Combine(folder, pdbId + ".pdb");
                using var client = new System.Net.Http.HttpClient();
                client.DefaultRequestHeaders.UserAgent.ParseAdd("ELB-DockTool/1.2");
                byte[] bytes = await client.GetByteArrayAsync($"https://files.rcsb.org/download/{pdbId}.pdb");
                if (bytes.Length == 0) throw new InvalidOperationException("RCSB returned an empty file.");
                await File.WriteAllBytesAsync(destination, bytes);
                prepInput.Text = destination;
                RefreshInspector(destination);
                MessageBox.Show($"Downloaded {pdbId}.pdb and loaded it into the Structure Inspector.", "ELB DockTool — RCSB PDB Download", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not download PDB ID {pdbId} from RCSB. Check your internet connection and the PDB ID.\n\n{ex.Message}", "ELB DockTool — RCSB PDB Download", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { rcsbDownload.Enabled = true; }
        };

        var repairGroup = new GroupBox { Text = "PDBFIXER STRUCTURE REPAIR", Location = new Point(22, 203), Size = new Size(690, 132), ForeColor = Purple, BackColor = PanelBg, Font = new Font("Segoe UI", 9F, FontStyle.Bold), Padding = new Padding(8, 20, 8, 6) };
        var enablePdbFixer = new CheckBox { Text = "Enable PDBFixer repair", Checked = true, AutoSize = true, ForeColor = TextColor, Location = new Point(12, 24) };
        enablePdbFixerControl = enablePdbFixer;
        var addHeavyAtoms = new CheckBox { Text = "Add missing heavy atoms", Checked = true, AutoSize = true, ForeColor = TextColor, Location = new Point(12, 51) };
        addHeavyAtomsControl = addHeavyAtoms;
        var addMissingResidues = new CheckBox { Text = "Add missing residues", Checked = true, AutoSize = true, ForeColor = TextColor, Location = new Point(222, 51) };
        addMissingResiduesControl = addMissingResidues;
        var replaceNonstandard = new CheckBox { Text = "Replace nonstandard residues", Checked = false, AutoSize = true, ForeColor = TextColor, Location = new Point(410, 51) };
        var addPdbFixerHydrogens = new CheckBox { Text = "Add missing hydrogens", Checked = true, AutoSize = true, ForeColor = TextColor, Location = new Point(12, 78) };
        var pdbFixerPhLabel = new Label { Text = "pH", Location = new Point(260, 80), AutoSize = true, ForeColor = TextColor, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
        var pdbFixerPh = new NumericUpDown { Location = new Point(290, 76), Size = new Size(78, 26), DecimalPlaces = 1, Minimum = 0, Maximum = 14, Increment = 0.5M, Value = 7.4M, BackColor = Color.White, ForeColor = TextColor };
        repairGroup.Controls.AddRange(new Control[] { enablePdbFixer, addHeavyAtoms, addMissingResidues, replaceNonstandard, addPdbFixerHydrogens, pdbFixerPhLabel, pdbFixerPh });

        var removeWater = new CheckBox { Text = "Remove crystallographic water (mandatory)", Checked = true, AutoCheck = false, AutoSize = true, ForeColor = Green, Location = new Point(22, 352), Enabled = true };
        var removeHet = new CheckBox { Text = "Remove non-protein HETATM (mandatory)", Checked = true, AutoCheck = false, AutoSize = true, ForeColor = Green, Location = new Point(300, 352), Enabled = true };
        var addPolarHydrogens = new CheckBox { Text = "Add polar hydrogens (Open Babel)", Checked = false, AutoSize = true, ForeColor = TextColor, Location = new Point(22, 381) };
        var deleteBadResidues = new CheckBox { Text = "Delete bad residues (Meeko)", Checked = false, AutoSize = true, ForeColor = TextColor, Location = new Point(355, 381) };
        deleteBadResiduesControl = deleteBadResidues;
        var keepHetHint = MutedLabel("Water and non-protein HETATM removal are mandatory receptor-cleanup steps. If PDBFixer adds hydrogens, Open Babel polar-H is skipped to avoid duplicate hydrogen handling.");
        keepHetHint.Location = new Point(22, 407);

        var chargeLabel = MutedLabel("Charge assignment"); chargeLabel.Location = new Point(22, 434);
        var charge = new ComboBox { Location = new Point(22, 456), Size = new Size(300, 31), DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.White, ForeColor = TextColor, FlatStyle = FlatStyle.Flat };
        charge.Items.Add("Gasteiger — recommended for Vina"); charge.SelectedIndex = 0; charge.Enabled = false;

        // Declare the preparation status label before wiring any button handlers
        // that update it. This keeps the source valid for C# definite-assignment rules.
        var prepStatus = new Label { Text = "SETUP NEEDED — Meeko required", ForeColor = Color.Gold, AutoSize = false, Location = new Point(395, 507), Size = new Size(300, 38), TextAlign = ContentAlignment.MiddleLeft };
        receptorPreparationStatusLabel = prepStatus;

        // Redocking validation is a separate, auditable workflow. The old
        // one-click PDBFixer toggle is removed; the PDBFixer checkbox remains
        // available for ordinary receptor preparation.
        var validationButton = MakeButton("REDOCKING VALIDATION", 190, 31, Purple, Color.White);
        validationButton.Location = new Point(340, 456);

        var prepButton = MakeButton("PREPARE RECEPTOR", 210, 40, Purple, Color.White); prepButton.Location = new Point(22, 506);
        var prepOpen = MakeButton("OPEN OUTPUT", 135, 40, Panel2, TextColor); prepOpen.Location = new Point(244, 506);

        viewInspected.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(inspectorWorkingPath) || !File.Exists(inspectorWorkingPath))
            {
                MessageBox.Show("Load a PDB receptor into the Structure Inspector first.", "Receptor Inspector", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // IMPORTANT: Protein Viewer must be modeless. ShowDialog(this) starts a
            // WinForms modal loop and disables the rest of the application's windows,
            // including the JARVIS AI panel. That was the reason JARVIS could be moved
            // but its controls could not be operated while the viewer was open.
            //
            // Use the same modeless path as the JARVIS "open protein viewer" command.
            // This keeps the viewer interactive while the AI panel remains clickable.
            try
            {
                // Manual VIEW PROTEIN must not launch or manipulate the JARVIS panel.
                // Only the JARVIS Tool Task "open/view protein" path keeps JARVIS over
                // the modeless Protein Viewer.
                OpenProteinViewer(keepJarvisVisible: false);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Receptor Inspector", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };

        bindingSiteButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(inspectorWorkingPath) || !File.Exists(inspectorWorkingPath))
            {
                MessageBox.Show("Load a receptor into the Structure Inspector first.", "Binding Site Prediction", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (receptorInputControl != null) receptorInputControl.Text = inspectorWorkingPath;
            if (bindingSiteReceptorInputControl != null) bindingSiteReceptorInputControl.Text = inspectorWorkingPath;
            ShowPage("Binding Site Prediction");
        };

        saveInspected.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(inspectorWorkingPath) || !File.Exists(inspectorWorkingPath))
            {
                MessageBox.Show("Load a receptor into the Structure Inspector first.", "Receptor Inspector", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using var dlg = new SaveFileDialog
            {
                Title = "Save inspected receptor protein",
                Filter = "PDB structure (*.pdb)|*.pdb|All files (*.*)|*.*",
                FileName = SafeName(Path.GetFileNameWithoutExtension(inspectorWorkingPath)) + "_inspected.pdb",
                AddExtension = true,
                DefaultExt = "pdb",
                OverwritePrompt = true
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                File.Copy(inspectorWorkingPath, dlg.FileName, true);
                prepInput.Text = dlg.FileName;
                MessageBox.Show($"Current inspected receptor saved to:\n{dlg.FileName}", "ELB DockTool — Save Protein", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "ELB DockTool — Save Protein", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };

        deleteSelected.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(inspectorWorkingPath) || !File.Exists(inspectorWorkingPath)) return;
            var residues = residueList.SelectedItems.Cast<ReceptorAtomRecord>().ToList();
            var hetGroups = hetList.SelectedItems.Cast<ReceptorHetGroup>().ToList();
            var hets = hetGroups.SelectMany(g => g.Atoms).ToList();
            var waters = waterList.SelectedItems.Cast<ReceptorHetGroup>().ToList();
            var waterAtoms = waters.SelectMany(g => g.Atoms).ToList();
            var selectedChains = chainList.SelectedItems.Cast<object>()
                .Select(x => x?.ToString() ?? "")
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x == "(blank)" ? "" : x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (residues.Count == 0 && hets.Count == 0 && waterAtoms.Count == 0 && selectedChains.Count == 0)
            {
                MessageBox.Show("Select one or more residues, HETATM groups, water molecules, or chains first.", "Receptor Inspector", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                string workDir = Path.Combine(AppServices.BaseDir, "workspace", "receptor_preparation", "inspector");
                Directory.CreateDirectory(workDir);
                string outPath = Path.Combine(workDir, SafeName(Path.GetFileNameWithoutExtension(inspectorOriginalPath ?? inspectorWorkingPath)) + "_edited.pdb");
                ReceptorStructureInspector.DeleteSelectedFromPdb(inspectorWorkingPath, outPath, residues, hets, waterAtoms, selectedChains);
                inspectorWorkingPath = outPath;
                prepInput.Text = outPath;
                RefreshInspector(outPath, resetOriginal: false);
                prepStatus.Text = "Selected structure records deleted from working copy.";
                prepStatus.ForeColor = Green;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Receptor Inspector", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };

        restoreOriginal.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(inspectorOriginalPath) && File.Exists(inspectorOriginalPath))
            {
                prepInput.Text = inspectorOriginalPath;
                RefreshInspector(inspectorOriginalPath);
                prepStatus.Text = "Original receptor restored for preparation.";
                prepStatus.ForeColor = Green;
            }
        };

        prepButton.Click += async (_, _) =>
        {
            prepButton.Enabled = false;
            string preparationSource = prepInput.Text.Trim();
            try
            {
                string? prepared = await PrepareReceptorAsync(preparationSource, enablePdbFixer.Checked, addHeavyAtoms.Checked, addMissingResidues.Checked, replaceNonstandard.Checked, addPdbFixerHydrogens.Checked, pdbFixerPh.Value, true, true, addPolarHydrogens.Checked, deleteBadResidues.Checked, prepStatus);
                if (!string.IsNullOrWhiteSpace(prepared) && dockingReceptorList != null)
                {
                    // If a binding-site center was already defined for the preparation
                    // copy, transfer that grid to the final docking-ready PDBQT.
                    if (!string.IsNullOrWhiteSpace(preparationSource) && receptorGrids.TryGetValue(preparationSource, out var preparedGrid))
                        receptorGrids[prepared] = preparedGrid;

                    if (!dockingReceptorList.Items.Cast<object>().Any(x => string.Equals(x?.ToString(), prepared, StringComparison.OrdinalIgnoreCase))) dockingReceptorList.Items.Add(prepared);
                    dockingReceptorList.SelectedIndex = dockingReceptorList.Items.Count - 1;
                    prepStatus.Text = $"Prepared and added to Receptors: {Path.GetFileName(prepared)}";
                    prepStatus.ForeColor = Green;
                }
            }
            finally { prepButton.Enabled = true; }
        };
        prepOpen.Click += (_, _) => { string folder = ReceptorsFolder(); if (Directory.Exists(folder)) OpenFolder(folder); };

        prep.Controls.AddRange(new Control[] { prepInputLabel, prepInput, prepBrowse, rcsbPdbLabel, rcsbPdbId, rcsbDownload, repairGroup, removeWater, removeHet, addPolarHydrogens, deleteBadResidues, keepHetHint, chargeLabel, charge, validationButton, prepButton, prepOpen, prepStatus });
        RefreshInspector(prepInput.Text.Trim());

        var topStage = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 690, ColumnCount = 2, RowCount = 1,
            BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 18), Padding = new Padding(0)
        };
        topStage.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58F));
        topStage.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42F));
        prep.Dock = DockStyle.Fill; prep.Margin = new Padding(0, 0, 8, 0); prep.AutoSize = false;
        inspector.Margin = new Padding(8, 0, 0, 0);
        topStage.Controls.Add(prep, 0, 0);
        topStage.Controls.Add(inspector, 1, 0);

        var receptor = Card("2. Receptors");
        receptor.Height = 330;
        var recList = StyledListBox(new Point(22, 94), new Size(520, 140)); recList.SelectionMode = SelectionMode.MultiExtended;
        dockingReceptorList = recList;
        var recAdd = MakeButton("SELECT RECEPTOR(S)", 205, 38, Purple, Color.White);
        recAdd.Location = new Point(22, 246);
        recAdd.Click += (_, _) => SelectValidatedFiles(recList, "receptor", "Receptor files|*.pdbqt");
        var recClear = MakeButton("CLEAR", 100, 38, Panel2, TextColor);
        recClear.Location = new Point(235, 246);
        recClear.Click += (_, _) => { recList.Items.Clear(); receptorGrids.Clear(); };
        var recFolder = MakeButton("OPEN FOLDER", 130, 38, Panel2, TextColor);
        recFolder.Location = new Point(345, 246);
        recFolder.Click += (_, _) => OpenFolder(ReceptorsFolder());
        var recSave = MakeButton("SAVE RECEPTOR", 145, 38, Panel2, TextColor);
        recSave.Location = new Point(182, 288);
        recSave.Click += (_, _) => SaveSelectedReceptors(recList);
        var gridEdit = MakeButton("GRID SETTINGS", 145, 38, Panel2, TextColor);
        gridEdit.Location = new Point(335, 288);
        gridEdit.Click += (_, _) => EditReceptorGrids(recList);
        receptor.Controls.Add(recList); receptor.Controls.Add(recAdd); receptor.Controls.Add(recClear); receptor.Controls.Add(recFolder); receptor.Controls.Add(recSave); receptor.Controls.Add(gridEdit);

        var ligand = Card("3. Ligands");
        ligand.Height = 425;
        var ligList = StyledListBox(new Point(22, 94), new Size(520, 140)); ligList.SelectionMode = SelectionMode.MultiExtended;
        dockingLigandList = ligList;
        var ligAdd = MakeButton("SELECT LIGAND(S)", 190, 38, Purple, Color.White);
        ligAdd.Location = new Point(22, 246);
        ligAdd.Click += (_, _) => SelectValidatedFiles(ligList, "ligand", "All files supported by Open Babel|*.*|Molecule files|*.pdbqt;*.sdf;*.mol2;*.pdb;*.mol;*.xyz|All files|*.*");
        var ligClear = MakeButton("CLEAR", 90, 38, Panel2, TextColor);
        ligClear.Location = new Point(220, 246);
        ligClear.Click += (_, _) =>
        {
            // CLEAR removes only the currently selected ligand(s). Keep every
            // unselected ligand in the active list unchanged.
            var selected = ligList.SelectedIndices.Cast<int>().OrderByDescending(i => i).ToList();
            foreach (int index in selected)
                if (index >= 0 && index < ligList.Items.Count)
                    ligList.Items.RemoveAt(index);
        };
        var ligClearAll = MakeButton("CLEAR ALL", 105, 38, Panel2, TextColor);
        ligClearAll.Location = new Point(318, 246);
        ligClearAll.Click += (_, _) => ligList.Items.Clear();
        var ligLoad = MakeButton("LOAD SAVED", 110, 38, Panel2, TextColor);
        ligLoad.Location = new Point(431, 246);
        ligLoad.Click += (_, _) => AddStoredFiles(ligList, LigandsFolder(), "ligand");
        // Keep the complete Ligands control row inside the panel at normal and reduced window widths.
        // The buttons are intentionally sized for their full captions rather than relying on clipping.
        // Second row: give each caption enough room at the normal 100% UI scale.
        var ligAuto = MakeButton("DIRECT", 108, 38, Panel2, TextColor);
        ligAuto.Location = new Point(22, 290);
        ligAuto.Click += async (_, _) => await AutoConvertLigands(ligList);
        var ligMin = MakeButton("ENERGY MINIMIZATION", 176, 38, Panel2, TextColor);
        ligMin.Location = new Point(136, 290);
        ligMin.Click += async (_, _) => await EnergyMinimizeLigands(ligList);
        var ligSmiles = MakeButton("SMILES → PDBQT", 158, 38, Purple, Color.White);
        ligSmiles.Location = new Point(318, 290);
        ligSmiles.Click += (_, _) => ShowLigandSmilesPdbqtPanel(ligList);
        var ligSave = MakeButton("SAVE LIGANDS", 126, 38, Panel2, TextColor);
        ligSave.Location = new Point(482, 290);
        ligSave.Click += (_, _) => SaveLigandPanel(ligList);
        var ligOpenFolder = MakeButton("OPEN FOLDER", 130, 38, Panel2, TextColor);
        ligOpenFolder.Location = new Point(614, 290);
        ligOpenFolder.Click += (_, _) => OpenFolder(LigandsFolder());
        ligand.Controls.AddRange(new Control[] { ligList, ligAdd, ligClear, ligClearAll, ligLoad, ligAuto, ligMin, ligSmiles, ligSave, ligOpenFolder });

        var settings = Card("4. Vina Search");
        settings.Height = 285;
        var setGrid = new TableLayoutPanel { Location = new Point(22, 72), Width = 520, Height = 220, ColumnCount = 2, RowCount = 5, AutoSize = false };
        setGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        setGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (int r = 0; r < 5; r++) setGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        var exhaust = Num(8);
        var modes = Num(9);
        var energy = Num(3);
        var cpu = Num(10);
        cpu.Minimum = 1; cpu.Maximum = 256; cpu.DecimalPlaces = 0; cpu.Increment = 1;
        var seed = Num(0);
        seed.Minimum = -2147483648; seed.Maximum = 2147483647; seed.DecimalPlaces = 0; seed.Increment = 1;
        validationButton.Click += async (_, _) =>
        {
            if (activeValidationTask != null) return;
            Task run = RunDockingValidationAsync(prepInput.Text.Trim(), exhaust, modes, energy, cpu, seed, validationButton);
            activeValidationTask = run;
            try { await run; }
            finally { if (ReferenceEquals(activeValidationTask, run)) activeValidationTask = null; }
        };
        AddNum(setGrid, "Exhaustiveness", exhaust, 0, 0);
        AddNum(setGrid, "Num modes", modes, 1, 0);
        AddNum(setGrid, "Energy range", energy, 0, 1);
        AddNum(setGrid, "CPU", cpu, 1, 1);
        AddNum(setGrid, "Seed (optional)", seed, 0, 2);
        settings.Controls.Add(setGrid);

        var monitor = Card("5. Vina Execution Monitor");
        monitor.Height = 235;
        vinaMonitorStatus = new Label { AutoSize = true, Text = "● READY — Vina has not been started", ForeColor = Green, Font = new Font("Segoe UI", 10, FontStyle.Bold), Location = new Point(22, 78) };
        vinaMonitorJobs = new Label { AutoSize = true, Text = "Jobs: 0 / 0", ForeColor = Muted, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Location = new Point(22, 105) };
        vinaMonitorLog = new TextBox { Location = new Point(22, 132), Size = new Size(1090, 82), Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, BackColor = Color.White, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 9F), WordWrap = false };
        vinaMonitorLog.Clear();
        monitor.Controls.AddRange(new Control[] { vinaMonitorStatus, vinaMonitorJobs, vinaMonitorLog });

        var action = Card("6. Run");
        action.Height = 150;
        var outLabel = MutedLabel("Output folder");
        outLabel.Location = new Point(22, 66);
        var outBox = Box(390);
        outBox.Text = AppServices.Resolve(Config.OutputFolder);
        outBox.Location = new Point(22, 91);
        var browse = MakeButton("BROWSE", 90, 32, Panel2, TextColor);
        browse.Location = new Point(420, 91);
        browse.Click += (_, _) => { using var d = new FolderBrowserDialog(); if (d.ShowDialog() == DialogResult.OK) outBox.Text = d.SelectedPath; };
        var run = MakeButton("START DOCKING", 190, 42, Purple, Color.White);
        run.Location = new Point(525, 86);
        run.Click += async (_, _) => await RunDocking(recList, ligList, exhaust, modes, energy, cpu, seed, outBox.Text);
        action.Controls.AddRange(new Control[] { outLabel, outBox, browse, run });

        row.Controls.Add(topStage, 0, 0);
        row.SetColumnSpan(topStage, 2);
        row.Controls.Add(receptor, 0, 1);
        row.Controls.Add(ligand, 1, 1);
        row.Controls.Add(settings, 0, 2);
        row.SetColumnSpan(settings, 2);
        row.Controls.Add(monitor, 0, 3);
        row.SetColumnSpan(monitor, 2);
        row.Controls.Add(action, 0, 4);
        row.SetColumnSpan(action, 2);

        // The global CLEAR DATA action must clear the controls owned locally by this page,
        // not only the form-level receptor/ligand ListBox references. This includes
        // the receptor inspector, RCSB ID and the run-specific output path.
        clearDockingModuleData = () =>
        {
            recList.Items.Clear();
            recList.ClearSelected();
            ligList.Items.Clear();
            ligList.ClearSelected();
            activeInspectorList = null;
            try { jarvisClearInspector?.Invoke(); } catch { }
            atomDetails.Text = "";
            prepStatus.Text = meekoAvailable ? "READY — Meeko detected" : "SETUP NEEDED — Meeko required";
            prepStatus.ForeColor = meekoAvailable ? Green : Color.Gold;
            outBox.Text = AppServices.Resolve(Config.OutputFolder);
        };

        p.Controls.Add(row);
        row.Location = new Point(0, 0);
        row.Width = Math.Max(760, p.ClientSize.Width);
        p.Resize += (_, _) =>
        {
            row.Left = 0;
            row.Top = 0;
            row.Width = Math.Max(760, p.ClientSize.Width);
        };
        return p;
    }


    static string OutputOf((int ExitCode, string Stdout, string Stderr) r) =>
        string.IsNullOrWhiteSpace(r.Stdout) ? r.Stderr.Trim() : r.Stdout.Trim();

    static bool TryParsePythonVersion(string text, out int major, out int minor)
    {
        major = minor = 0;
        var m = Regex.Match(text ?? "", @"Python\s+(\d+)\.(\d+)", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out major) && int.TryParse(m.Groups[2].Value, out minor);
    }

    async Task<(string Python, string Version, string InstallPrefix, bool HasMeeko)> ResolveMeekoPythonAsync()
    {
        var candidates = new List<(string File, string ArgsPrefix, string InstallPrefix)>();
        string configured = (Config.MeekoPythonPath ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(configured) && !configured.Equals("auto", StringComparison.OrdinalIgnoreCase))
            candidates.Add((configured, "", configured));
        if (!candidates.Any(c => c.File.Equals("python", StringComparison.OrdinalIgnoreCase)))
            candidates.Add(("python", "", "python"));

        // Prefer a modern Python exposed by the Windows py launcher. This avoids
        // accidentally selecting legacy Python 2.7 when `python` is on PATH.
        foreach (int minor in new[] { 12, 11, 13, 14, 10 })
        {
            string spec = $"-3.{minor}";
            var v = await RunProcess("py", $"{spec} --version", AppServices.BaseDir);
            if (v.ExitCode != 0) continue;
            var exe = await RunProcess("py", $"{spec} -c \"import sys; print(sys.executable)\"", AppServices.BaseDir);
            string exePath = OutputOf(exe).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                candidates.Add((exePath, "", $"py {spec}"));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string fallbackPython = "";
        string fallbackVersion = "";
        string fallbackInstall = "";

        foreach (var candidate in candidates)
        {
            string key = candidate.File + "|" + candidate.ArgsPrefix;
            if (!seen.Add(key)) continue;
            var version = await RunProcess(candidate.File, candidate.ArgsPrefix + (string.IsNullOrEmpty(candidate.ArgsPrefix) ? "" : " ") + "--version", AppServices.BaseDir);
            string versionText = OutputOf(version);
            if (!TryParsePythonVersion(versionText, out int major, out int minor) || major < 3 || (major == 3 && minor < 10))
                continue;

            if (string.IsNullOrWhiteSpace(fallbackPython))
            {
                fallbackPython = candidate.File;
                fallbackVersion = versionText;
                fallbackInstall = candidate.InstallPrefix;
            }

            var meeko = await RunProcess(candidate.File,
                candidate.ArgsPrefix + (string.IsNullOrEmpty(candidate.ArgsPrefix) ? "" : " ") + "-c \"import meeko; print(getattr(meeko, '__version__', 'installed'))\"",
                AppServices.BaseDir);
            if (meeko.ExitCode == 0)
                return (candidate.File, versionText, candidate.InstallPrefix, true);
        }

        return (fallbackPython, fallbackVersion, fallbackInstall, false);
    }

    string DefaultPdbFixerEnvironment() => Path.Combine(AppServices.ConfigDir, "PDBFixerEnv");
    string PdbFixerEnvironmentPython(string environment) => Path.Combine(environment, "Scripts", "python.exe");

    void UpdatePdbFixerStatusControls()
    {
        if (pdbFixerStatusValue != null)
        {
            pdbFixerStatusValue.Text = pdbFixerStatus.State + " — " + pdbFixerStatus.Detail;
            pdbFixerStatusValue.ForeColor = pdbFixerStatus.IsUsable ? Green : (pdbFixerStatus.State == "ERROR" ? Red : Color.Gold);
        }
        if (pdbFixerPythonValue != null)
            pdbFixerPythonValue.Text = string.IsNullOrWhiteSpace(pdbFixerStatus.Python) ? (pdbFixerStatus.State == "CHECKING" ? "Checking…" : "Not detected") : pdbFixerStatus.Python + "  " + pdbFixerStatus.PythonVersion;
        if (pdbFixerVersionsValue != null)
            pdbFixerVersionsValue.Text = pdbFixerStatus.IsUsable ? $"PDBFixer {pdbFixerStatus.PdbFixerVersion}   •   OpenMM {pdbFixerStatus.OpenMmVersion}" : (pdbFixerStatus.State == "CHECKING" ? "Checking PDBFixer/OpenMM…" : "PDBFixer/OpenMM not detected");
        if (pdbFixerOwnershipValue != null)
            pdbFixerOwnershipValue.Text = pdbFixerStatus.IsManaged ? "ELB-managed isolated environment (safe to remove here)" : "External/global Python environment (protected from deletion)";
    }

    async Task RefreshPdbFixerStatusAsync()
    {
        pdbFixerStatus = new PdbFixerStatus("CHECKING", "Checking PDBFixer/OpenMM installation…", "", "", "", "", false, false);
        UpdatePdbFixerStatusControls();
        try
        {
            string managed = (Config.PdbFixerManagedEnvironment ?? "").Trim();
            string managedPython = string.IsNullOrWhiteSpace(managed) ? "" : PdbFixerEnvironmentPython(managed);
            string python = File.Exists(managedPython) ? managedPython : "";
            bool isManaged = !string.IsNullOrWhiteSpace(python);

            if (string.IsNullOrWhiteSpace(python))
            {
                var candidate = await ResolveMeekoPythonAsync();
                python = candidate.Python;
            }
            if (string.IsNullOrWhiteSpace(python))
            {
                pdbFixerStatus = PdbFixerStatus.NotInstalled("No compatible Python interpreter was detected. Install Python 3.10+ or select it in Settings.");
                UpdatePdbFixerStatusControls();
                return;
            }

            var version = await RunProcess(python, "--version", AppServices.BaseDir);
            var probe = await RunProcess(python,
                "-c \"import sys; import importlib.metadata as m; import pdbfixer, openmm; print(m.version('pdbfixer')); print(openmm.version.version)\"", AppServices.BaseDir);
            if (probe.ExitCode == 0)
            {
                var lines = OutputOf(probe).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                pdbFixerStatus = new PdbFixerStatus("INSTALLED", isManaged ? "Installed in ELB-managed isolated environment." : "Installed in a Python environment not managed by ELB.",
                    python, OutputOf(version), lines.ElementAtOrDefault(0) ?? "installed", lines.ElementAtOrDefault(1) ?? "installed", isManaged, true);
                UpdatePdbFixerStatusControls();
            }
            else
            {
                string detail = OutputOf(probe);
                pdbFixerStatus = new PdbFixerStatus("NOT INSTALLED", string.IsNullOrWhiteSpace(detail) ? "PDBFixer and/or OpenMM could not be imported." : detail,
                    python, OutputOf(version), "", "", isManaged, false);
                UpdatePdbFixerStatusControls();
            }
        }
        catch (Exception ex)
        {
            pdbFixerStatus = new PdbFixerStatus("ERROR", ex.Message, "", "", "", "", false, false);
            UpdatePdbFixerStatusControls();
        }
    }

    void ShowPdbFixerDetails(string title, string text, MessageBoxIcon icon = MessageBoxIcon.Information)
    {
        using var form = new Form { Text = title, StartPosition = FormStartPosition.CenterParent, Size = new Size(850, 570), MinimumSize = new Size(680, 420), BackColor = Bg, ForeColor = TextColor };
        var output = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, BackColor = Color.White, ForeColor = TextColor, Font = new Font("Consolas", 9F), Text = text };
        var copy = MakeButton("COPY", 100, 36, Panel2, TextColor); copy.Location = new Point(22, 485); copy.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        copy.Click += (_, _) => { Clipboard.SetText(output.Text); };
        var close = MakeButton("CLOSE", 100, 36, Purple, Color.White); close.Location = new Point(132, 485); close.Anchor = AnchorStyles.Left | AnchorStyles.Bottom; close.Click += (_, _) => form.Close();
        form.Controls.Add(output); form.Controls.Add(copy); form.Controls.Add(close); form.ShowDialog(this);
    }

    string PdbFixerManualInstructions(PdbFixerStatus s) =>
        "PDBFixer / OpenMM manual setup\r\n\r\n" +
        "Detected Python: " + (string.IsNullOrWhiteSpace(s.Python) ? "not found" : s.Python) + "\r\n" +
        "Detected version: " + (string.IsNullOrWhiteSpace(s.PythonVersion) ? "unknown" : s.PythonVersion) + "\r\n\r\n" +
        "Recommended command (use the detected interpreter):\r\n" +
        (string.IsNullOrWhiteSpace(s.Python) ? "py -3.12 -m pip install --upgrade pip setuptools wheel\r\npy -3.12 -m pip install --only-binary=:all: openmm\r\npy -3.12 -m pip install pdbfixer" : Q(s.Python) + " -m pip install --upgrade pip setuptools wheel\r\n" + Q(s.Python) + " -m pip install --only-binary=:all: openmm\r\n" + Q(s.Python) + " -m pip install pdbfixer") + "\r\n\r\n" +
        "Verify without requiring pdbfixer.exe on PATH:\r\n" +
        (string.IsNullOrWhiteSpace(s.Python) ? "py -3.12 -c \"import pdbfixer, openmm; print('PDBFixer installed'); print(openmm.version.version)\"" : Q(s.Python) + " -c \"import pdbfixer, openmm; print('PDBFixer installed'); print(openmm.version.version)\"") + "\r\n\r\n" +
        "PATH note: a warning that pdbfixer.exe is not on PATH does not mean installation failed. ELB calls Python directly, so PATH is not required.\r\n\r\n" +
        "Current diagnostic:\r\n" + s.Detail;

    async Task InstallPdbFixerAsync()
    {
        var basePython = await ResolveMeekoPythonAsync();
        if (string.IsNullOrWhiteSpace(basePython.Python))
        {
            await RefreshPdbFixerStatusAsync();
            ShowPdbFixerDetails("ELB DockTool — Python required", PdbFixerManualInstructions(pdbFixerStatus), MessageBoxIcon.Warning);
            return;
        }
        string environment = DefaultPdbFixerEnvironment();
        string envPython = PdbFixerEnvironmentPython(environment);
        var progress = new StringBuilder($"ELB-managed PDBFixer installation\r\nBase Python: {basePython.Python}\r\nEnvironment: {environment}\r\n\r\n");
        try
        {
            if (!File.Exists(envPython))
            {
                progress.AppendLine("Creating isolated virtual environment...");
                var venv = await RunProcess(basePython.Python, $"-m venv {Q(environment)}", AppServices.BaseDir);
                progress.AppendLine(OutputOf(venv));
                if (venv.ExitCode != 0 || !File.Exists(envPython)) throw new InvalidOperationException("Virtual-environment creation failed.\r\n" + OutputOf(venv));
            }
            progress.AppendLine("Installing PDBFixer and OpenMM...");
            var install = await RunProcess(envPython, "-m pip install pdbfixer openmm", AppServices.BaseDir);
            progress.AppendLine(install.Stdout); progress.AppendLine(install.Stderr);
            if (install.ExitCode != 0) throw new InvalidOperationException("Package installation failed.\r\n" + OutputOf(install));
            Config.PdbFixerManagedEnvironment = environment;
            AppServices.SaveConfig(Config);
            await RefreshPdbFixerStatusAsync();
            progress.AppendLine().AppendLine("Result: " + pdbFixerStatus.State + " — " + pdbFixerStatus.Detail);
            ShowPdbFixerDetails("ELB DockTool — PDBFixer install result", progress.ToString());
        }
        catch (Exception ex)
        {
            progress.AppendLine().AppendLine("FAILED: " + ex.Message).AppendLine().Append(PdbFixerManualInstructions(pdbFixerStatus));
            ShowPdbFixerDetails("ELB DockTool — PDBFixer installation failed", progress.ToString(), MessageBoxIcon.Warning);
        }
        await RefreshToolStatusAsync();
        ShowPage("Settings");
    }

    async Task DeleteManagedPdbFixerAsync()
    {
        await RefreshPdbFixerStatusAsync();
        string environment = (Config.PdbFixerManagedEnvironment ?? "").Trim();
        string trustedRoot = Path.GetFullPath(AppServices.ConfigDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool owned = !string.IsNullOrWhiteSpace(environment) && Path.GetFullPath(environment).StartsWith(trustedRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(environment);
        if (!owned)
        {
            ShowPdbFixerDetails("ELB DockTool — deletion is protected",
                "ELB did not create and does not own the detected PDBFixer installation. No files were removed.\r\n\r\n" +
                "To remove a global/user installation yourself, use its exact interpreter:\r\n" + (string.IsNullOrWhiteSpace(pdbFixerStatus.Python) ? "py -3.12 -m pip uninstall pdbfixer openmm" : Q(pdbFixerStatus.Python) + " -m pip uninstall pdbfixer openmm") +
                "\r\n\r\nThis does not delete Python itself.", MessageBoxIcon.Warning);
            return;
        }
        if (MessageBox.Show($"Remove only the ELB-managed PDBFixer environment?\n\n{environment}\n\nYour global Python installations will not be changed.", "ELB DockTool — Remove managed PDBFixer", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try
        {
            Directory.Delete(environment, true);
            Config.PdbFixerManagedEnvironment = ""; AppServices.SaveConfig(Config);
            await RefreshToolStatusAsync();
            MessageBox.Show("The ELB-managed PDBFixer environment was removed. No global Python installation was changed.", "ELB DockTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { MessageBox.Show("Could not remove the ELB-managed environment.\n\n" + ex.Message, "ELB DockTool", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        ShowPage("Settings");
    }


    sealed class MissingResidueWarning
    {
        public bool HasLongGap { get; init; }
        public string Detail { get; init; } = "";
    }

    async Task<MissingResidueWarning> DetectPdbFixerMissingResiduesAsync(string normalizedInput, string runDir)
    {
        try
        {
            string script = Path.Combine(runDir, "elb_pdbfixer_missing_residues.py");
            File.WriteAllText(script, @"import sys
from pdbfixer import PDBFixer
source = sys.argv[1]
fixer = PDBFixer(filename=source)
fixer.findMissingResidues()
chains = list(fixer.topology.chains())
total = 0
segments = []
for key, residues in fixer.missingResidues.items():
    chain_index, residue_index = key
    chain = chains[chain_index]
    count = len(residues)
    total += count
    names = [getattr(r, 'name', '?') for r in residues]
    name_text = ','.join(names)
    chain_id = chain.id if chain.id else '(blank)'
    segments.append(f'{chain_id}|{residue_index}|{count}|{name_text}')
print('TOTAL|' + str(total))
for s in segments:
    print('SEG|' + s)
");
            var result = await RunProcess(pdbFixerStatus.Python, $"{Q(script)} {Q(normalizedInput)}", AppServices.BaseDir);
            if (result.ExitCode != 0) return new MissingResidueWarning();

            var segments = new List<string>();
            int total = 0;
            foreach (var line in (result.Stdout ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("TOTAL|", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(line.Substring(6).Trim(), out total);
                }
                else if (line.StartsWith("SEG|", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = line.Split('|');
                    if (parts.Length >= 5 && int.TryParse(parts[3], out var count))
                    {
                        segments.Add($"Chain {parts[1]}: {count} consecutive missing residues");
                    }
                }
            }

            // Interrupt only for a genuinely long gap (>=3 consecutive residues).
            bool longGap = segments.Count > 0 && segments.Any(s =>
            {
                var m = Regex.Match(s, @"(\d+)\s+consecutive");
                return m.Success && int.TryParse(m.Groups[1].Value, out var n) && n >= 3;
            });

            if (!longGap) return new MissingResidueWarning();

            return new MissingResidueWarning
            {
                HasLongGap = true,
                Detail = $"Detected missing residues: {total} total across {segments.Count} segment(s).\r\n" +
                         string.Join("\r\n", segments)
            };
        }
        catch
        {
            // Validation is advisory; never block the normal workflow if the preflight itself fails.
            return new MissingResidueWarning();
        }
    }

    async Task<string?> RunPdbFixerRepairAsync(string inputPath, string runDir, bool addHeavyAtoms, bool addResidues, bool replaceNonstandard, bool addHydrogens, decimal ph, Label status)
    {
        await RefreshPdbFixerStatusAsync();
        if (!pdbFixerStatus.IsUsable || string.IsNullOrWhiteSpace(pdbFixerStatus.Python))
        {
            MessageBox.Show("PDBFixer repair was enabled, but PDBFixer/OpenMM is not available. Install or test it in Settings first.\n\n" + pdbFixerStatus.Detail,
                "ELB DockTool — PDBFixer required", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
        string ext = Path.GetExtension(inputPath);
        if (!(ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ent", StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show("PDBFixer repair in this workflow requires a PDB/ENT working copy.",
                "ELB DockTool — PDBFixer input", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }
        // PDBFixer/OpenMM is deliberately not given the raw PDB. Some legacy or
        // malformed PDB files contain TER/chain-transition records that OpenMM's
        // PDB parser cannot consume (for example, a TER encountered before an
        // active chain exists). Normalize the temporary copy first. The user's
        // original and inspector-edited files are never modified.
        string normalizedInput = Path.Combine(runDir, SafeName(Path.GetFileNameWithoutExtension(inputPath)) + "_sanitized.pdb");
        string normalizationReport = Path.Combine(runDir, "pdb_sanity_report.txt");
        status.Text = "PDB sanity/normalization: checking and normalizing the working copy...";
        status.ForeColor = Color.Gold;
        try
        {
            NormalizePdbForPdbFixer(inputPath, normalizedInput, normalizationReport);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "PDB sanity/normalization failed. The original and inspector-edited copies were not changed.\n\n" + ex.Message,
                "ELB DockTool — PDB sanity check", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }


        // Warn only when the user has asked PDBFixer to reconstruct missing residues
        // and the normalized structure actually contains a multi-residue missing segment.
        // Short/isolated gaps do not interrupt the normal workflow.
        if (addResidues)
        {
            var missingWarning = await DetectPdbFixerMissingResiduesAsync(normalizedInput, runDir);
            if (missingWarning.HasLongGap)
            {
                var warningResult = ShowReceptorRemedyPopup(
                    "MISSING RESIDUE WARNING",
                    "PDBFixer found a long missing segment and “Add missing residues” is enabled.",
                    missingWarning.Detail,
                    "Reconstructing a long missing segment can sometimes cause later Meeko/RDKit validation problems. Recommended: disable missing-residue reconstruction and prepare the receptor again.",
                    () =>
                    {
                        addResidues = false;
                        if (addMissingResiduesControl != null)
                            addMissingResiduesControl.Checked = false;
                        status.Text = "Add missing residues disabled — click PREPARE RECEPTOR again.";
                        status.ForeColor = Color.Gold;
                    },
                    this);

                if (warningResult == DialogResult.Cancel)
                {
                    status.Text = "Cancelled after receptor validation warning";
                    status.ForeColor = Color.Gold;
                    return null;
                }
                if (warningResult == DialogResult.OK)
                {
                    status.Text = "Add missing residues disabled — click PREPARE RECEPTOR again.";
                    status.ForeColor = Color.Gold;
                    return null;
                }
                // DialogResult.Yes means DISABLE & CONTINUE: the setting was changed and
                // this preparation run may continue with the disabled option.
            }
        }

        string script = Path.Combine(runDir, "elb_pdbfixer_repair.py");
        string output = Path.Combine(runDir, SafeName(Path.GetFileNameWithoutExtension(inputPath)) + "_pdbfixer_repaired.pdb");
        File.WriteAllText(script, @"import sys
from pdbfixer import PDBFixer
from openmm.app import PDBFile
source, target = sys.argv[1], sys.argv[2]
add_heavy = sys.argv[3] == '1'
add_residues = sys.argv[4] == '1'
replace_nonstandard = sys.argv[5] == '1'
add_hydrogens = sys.argv[6] == '1'
ph = float(sys.argv[7])
fixer = PDBFixer(filename=source)
fixer.findMissingResidues()
if not add_residues:
    fixer.missingResidues = {}
fixer.findNonstandardResidues()
if replace_nonstandard:
    fixer.replaceNonstandardResidues()
if add_heavy:
    fixer.findMissingAtoms()
    fixer.addMissingAtoms()
if add_hydrogens:
    fixer.addMissingHydrogens(ph)
with open(target, 'w') as handle:
    PDBFile.writeFile(fixer.topology, fixer.positions, handle, keepIds=True)
print('PDBFixer repair completed')
");
        string flags = string.Join(" ", new[] { addHeavyAtoms, addResidues, replaceNonstandard, addHydrogens }.Select(x => x ? "1" : "0"));
        status.Text = "PDBFixer: repairing the normalized working copy...";
        status.ForeColor = Color.Gold;
        var result = await RunProcess(pdbFixerStatus.Python, $"{Q(script)} {Q(normalizedInput)} {Q(output)} {flags} {ph.ToString(CultureInfo.InvariantCulture)}", AppServices.BaseDir);
        File.WriteAllText(Path.Combine(runDir, "pdbfixer_repair.log"), $"Original input: {inputPath}\r\nSanitized input: {normalizedInput}\r\nOutput: {output}\r\nAdd heavy atoms: {addHeavyAtoms}\r\nAdd residues: {addResidues}\r\nReplace nonstandard residues: {replaceNonstandard}\r\nAdd hydrogens: {addHydrogens}\r\npH: {ph.ToString(CultureInfo.InvariantCulture)}\r\n\r\n{result.Stdout}\r\n{result.Stderr}");
        if (result.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
        {
            string details = (result.Stderr + "\n" + result.Stdout).Trim();
            MessageBox.Show("PDBFixer could not repair the working copy. The original and inspector-edited copies were not changed.\n\n" + details,
                "ELB DockTool — PDBFixer repair", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }
        return output;
    }

    async Task<string?> PrepareReceptorAsync(string inputPath, bool usePdbFixer, bool addHeavyAtoms, bool addMissingResidues, bool replaceNonstandard, bool addPdbFixerHydrogens, decimal pdbFixerPh, bool removeWater, bool removeNonProteinHet, bool addPolarHydrogens, bool deleteBadResidues, Label status)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            MessageBox.Show("Select a valid PDB receptor structure first.",
                "ELB DockTool — Receptor Preparation", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }

        status.Text = "Detecting a compatible Python and Meeko...";
        status.ForeColor = Color.Gold;

        var resolved = await ResolveMeekoPythonAsync();
        if (string.IsNullOrWhiteSpace(resolved.Python))
        {
            MessageBox.Show(
                "ELB could not find a compatible Python 3.10+ interpreter.\n\n" +
                "STEP 1 — VERIFY PYTHON\n" +
                "python --version\n" +
                "py --version\n" +
                "py -0p\n\n" +
                "STEP 2 — INSTALL PYTHON\n" +
                "Install Python 3.12 (64-bit, CPython) from python.org, then open a NEW Command Prompt. Python 3.12 is the preferred compatibility baseline for this release.\n\n" +
                "STEP 3 — VERIFY PYTHON 3.14\n" +
                "py -3.12 --version\n\n" +
                "STEP 4 — UPGRADE PIP\n" +
                "py -3.12 -m pip install --upgrade pip\n" +
                "Test: py -3.12 -m pip --version\n\n" +
                "STEP 5 — INSTALL REQUIRED PACKAGES\n" +
                "py -3.12 -m pip install --only-binary=:all: numpy\n" +
                "Test: py -3.12 -c \"import numpy; print(numpy.__version__)\"\n\n" +
                "py -3.12 -m pip install --only-binary=:all: scipy\n" +
                "Test: py -3.12 -c \"import scipy; print(scipy.__version__)\"\n\n" +
                "py -3.12 -m pip install --only-binary=:all: rdkit\n" +
                "Test: py -3.12 -c \"import rdkit; print(rdkit.__version__)\"\n\n" +
                "py -3.12 -m pip install --only-binary=:all: gemmi\n" +
                "Test: py -3.12 -c \"import gemmi; print(gemmi.__version__)\"\n\n" +
                "py -3.12 -m pip install tqdm\n" +
                "Test: py -3.12 -c \"import tqdm; print(tqdm.__version__)\"\n\n" +
                "py -3.12 -m pip install meeko\n" +
                "Test: py -3.12 -c \"import meeko; print(meeko.__version__)\"\n\n" +
                "STEP 6 — VERIFY MEEKO RECEPTOR CLI\n" +
                "py -3.12 -m meeko.cli.mk_prepare_receptor --help\n\n" +
                "The Meeko help page should appear. Then restart ELB DockTool and click VERIFY PYTHON / MEEKO.",
                "ELB DockTool — Python / Meeko Setup Required",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            status.Text = "Compatible Python not found";
            status.ForeColor = Red;
            return null;
        }

        string python = resolved.Python;
        Config.MeekoPythonPath = python;
        AppServices.SaveConfig(Config);

        if (!resolved.HasMeeko)
        {
            string installTarget = string.IsNullOrWhiteSpace(resolved.InstallPrefix) ? "py -3.12" : resolved.InstallPrefix;
            string target = installTarget.StartsWith("py ", StringComparison.OrdinalIgnoreCase) || installTarget.Equals("python", StringComparison.OrdinalIgnoreCase)
                ? installTarget
                : Q(installTarget);
            MessageBox.Show(
                "A compatible Python was found, but Meeko is not installed in that Python environment.\n\n" +
                $"Python: {python}\n" +
                $"Version: {resolved.Version}\n\n" +
                "Use the following procedure in a NEW Command Prompt. The commands below use the detected Python environment.\n\n" +
                "STEP 1 — VERIFY PYTHON\n" +
                $"{target} --version\n\n" +
                "STEP 2 — UPGRADE PIP\n" +
                $"{target} -m pip install --upgrade pip\n" +
                $"Test: {target} -m pip --version\n\n" +
                "STEP 3 — INSTALL REQUIRED PACKAGES\n" +
                $"{target} -m pip install numpy\n" +
                $"Test: {target} -c \"import numpy; print(numpy.__version__)\"\n\n" +
                $"{target} -m pip install scipy\n" +
                $"Test: {target} -c \"import scipy; print(scipy.__version__)\"\n\n" +
                $"{target} -m pip install rdkit\n" +
                $"Test: {target} -c \"import rdkit; print(rdkit.__version__)\"\n\n" +
                $"{target} -m pip install gemmi\n" +
                $"Test: {target} -c \"import gemmi; print(gemmi.__version__)\"\n\n" +
                $"{target} -m pip install tqdm\n" +
                $"Test: {target} -c \"import tqdm; print(tqdm.__version__)\"\n\n" +
                $"{target} -m pip install meeko\n" +
                $"Test: {target} -c \"import meeko; print(meeko.__version__)\"\n\n" +
                "STEP 4 — VERIFY MEEKO RECEPTOR CLI\n" +
                $"{target} -m meeko.cli.mk_prepare_receptor --help\n\n" +
                "The Meeko help page should appear. Then click VERIFY PYTHON / MEEKO again.",
                "ELB DockTool — Meeko Setup Required",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            status.Text = "Meeko not installed — follow setup instructions";
            status.ForeColor = Red;
            return null;
        }

        string workDir = Path.Combine(AppServices.BaseDir, "workspace", "receptor_preparation");
        Directory.CreateDirectory(workDir);

        string baseName = SafeName(Path.GetFileNameWithoutExtension(inputPath));
        string runDir = Path.Combine(workDir, baseName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(runDir);

        string meekoInput = inputPath;
        string ext = Path.GetExtension(inputPath);

        try
        {
            // The Inspector may already have replaced inputPath with a manually
            // edited working copy. PDBFixer therefore always receives exactly
            // what the user chose to retain, never the untouched original.
            if (usePdbFixer)
            {
                string? repaired = await RunPdbFixerRepairAsync(inputPath, runDir, addHeavyAtoms, addMissingResidues, replaceNonstandard, addPdbFixerHydrogens, pdbFixerPh, status);
                if (string.IsNullOrWhiteSpace(repaired))
                {
                    status.Text = "PDBFixer repair failed or was not available";
                    status.ForeColor = Red;
                    return null;
                }
                meekoInput = repaired;
                ext = ".pdb";
            }

            // CLEANUP is intentionally after PDBFixer and before Meeko. This
            // removes problematic protein CONECT records that can make Meeko
            // interpret ordinary peptide bonds as excess inter-residue bonds.
            // The original input is never modified.
            if (!(ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) ||
                  ext.Equals(".ent", StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show("This workflow accepts PDB/ENT receptor structures.",
                    "ELB DockTool — PDB input required", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }
            string cleanupSource = meekoInput;
            meekoInput = Path.Combine(runDir, baseName + "_cleaned.pdb");
            CleanPdbForReceptorPreparation(cleanupSource, meekoInput, removeWater, removeNonProteinHet);

            // Optional explicit Open Babel polar-H preparation occurs only after
            // PDBFixer + cleanup and immediately before Meeko. The default is OFF.
            // The original input is
            // never modified. This uses Open Babel's documented --addpolarh option.
            if (addPolarHydrogens && !(usePdbFixer && addPdbFixerHydrogens) &&
                (ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) ||
                 ext.Equals(".ent", StringComparison.OrdinalIgnoreCase)))
            {
                if (!AppServices.Exists(Config.OpenBabelPath))
                {
                    var detectedBabel = AppServices.DetectExecutable("obabel.exe");
                    if (!string.IsNullOrWhiteSpace(detectedBabel))
                    {
                        Config.OpenBabelPath = detectedBabel;
                        try { AppServices.SaveConfig(Config); } catch { }
                    }
                }

                if (!AppServices.Exists(Config.OpenBabelPath))
                {
                    MessageBox.Show(
                        "Add polar hydrogens is enabled, but Open Babel (obabel.exe) was not found. " +
                        "Install Open Babel or set its path in Settings, then try again.",
                        "ELB DockTool — Open Babel Required",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    status.Text = "Setup needed — Open Babel required for polar H";
                    status.ForeColor = Red;
                    return null;
                }

                string polarPdb = Path.Combine(runDir, baseName + "_polarH.pdb");
                status.Text = "Open Babel: adding polar hydrogens to preparation copy...";
                status.ForeColor = Color.Gold;
                var polarResult = await RunProcess(
                    AppServices.Resolve(Config.OpenBabelPath),
                    $"{Q(meekoInput)} -O {Q(polarPdb)} --addpolarh",
                    AppServices.BaseDir);

                if (polarResult.ExitCode != 0 || !File.Exists(polarPdb) || new FileInfo(polarPdb).Length == 0)
                {
                    string details = string.IsNullOrWhiteSpace(polarResult.Stderr) ? polarResult.Stdout : polarResult.Stderr;
                    if (details.Length > 4000) details = details[^4000..];
                    MessageBox.Show(
                        "Open Babel could not add polar hydrogens to the receptor preparation copy.\n\n" +
                        details.Trim(),
                        "ELB DockTool — Polar Hydrogen Preparation",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    status.Text = "Polar hydrogen preparation failed";
                    status.ForeColor = Red;
                    return null;
                }

                string normalizedPolarPdb = Path.Combine(runDir, baseName + "_polarH_normalized.pdb");
                NormalizePdbResidueBlocks(polarPdb, normalizedPolarPdb);
                meekoInput = normalizedPolarPdb;
            }
            else if (addPolarHydrogens && usePdbFixer && addPdbFixerHydrogens)
            {
                status.Text = "PDBFixer added hydrogens; skipping Open Babel polar-H to avoid duplicate hydrogen handling.";
                status.ForeColor = Color.Gold;
            }

            string outputBase = Path.Combine(ReceptorsFolder(), baseName + "_prepared");
            string tempBase = Path.Combine(runDir, baseName + "_prepared");

            status.Text = deleteBadResidues
                ? "Meeko: parameterizing receptor, computing Gasteiger charges, and allowing bad-residue deletion..."
                : "Meeko: parameterizing receptor and computing Gasteiger charges...";
            status.ForeColor = Color.Gold;
            string readFlag = "--read_pdb ";

            string args =
                "-m meeko.cli.mk_prepare_receptor " +
                readFlag + Q(meekoInput) +
                " --output_basename " + Q(tempBase) +
                " --write_pdbqt " + Q(tempBase + ".pdbqt") +
                " --write_json " + Q(tempBase + ".json") +
                " --write_pdb " + Q(tempBase + ".pdb") +
                " --compute_charges --charge_model gasteiger" +
                (deleteBadResidues ? " --delete_bad_res" : "");

            var result = await RunProcess(python, args, AppServices.BaseDir);

            string generated = tempBase + ".pdbqt";
            if (result.ExitCode != 0 || !File.Exists(generated))
            {
                string details = (result.Stderr + "\n" + result.Stdout).Trim();
                if (details.Length > 7000) details = details[^7000..];
                File.WriteAllText(Path.Combine(runDir, "preparation.log"), details);

                if (IsMeekoTemplateMatchingFailure(details) && !deleteBadResidues)
                {
                    string friendly = BuildMeekoTemplateFailureMessage(details);
                    var choice = ShowReceptorRemedyPopup(
                        "MEEKO RESIDUE TEMPLATE WARNING",
                        "Meeko could not match one or more receptor residues to a supported template.",
                        friendly,
                        "Recommended: enable “Delete bad residues (Meeko)” and prepare the receptor again. If the affected residues are biologically important, inspect/fix the structure instead of deleting them.",
                        () =>
                        {
                            deleteBadResidues = true;
                            if (deleteBadResiduesControl != null)
                                deleteBadResiduesControl.Checked = true;
                            status.Text = "Delete bad residues (Meeko) enabled — continuing receptor preparation...";
                            status.ForeColor = Color.Gold;
                        },
                        this,
                        "ENABLE & CONTINUE");
                    if (choice == DialogResult.OK || choice == DialogResult.Cancel)
                        return null;
                    if (choice == DialogResult.Yes)
                    {
                        // ENABLE & CONTINUE must actually restart the preparation
                        // with the remedial setting applied. The previous Meeko run
                        // has already failed, so simply falling through cannot
                        // produce a valid PDBQT.
                        return await PrepareReceptorAsync(inputPath, usePdbFixer, addHeavyAtoms, addMissingResidues, replaceNonstandard, addPdbFixerHydrogens, pdbFixerPh, removeWater, removeNonProteinHet, addPolarHydrogens, deleteBadResidues, status);
                    }
                }
                else if (usePdbFixer && !addHeavyAtoms && IsMeekoRdkitValenceFailure(details))
                {
                    string friendly = BuildMeekoPdbFixerValenceMessage(details);
                    var choice = ShowReceptorRemedyPopup(
                        "PDBFIXER COMPATIBILITY WARNING",
                        "Meeko/RDKit could not safely interpret the receptor while PDBFixer repair was enabled.",
                        friendly,
                        "Recommended: disable “Enable PDBFixer repair” and prepare the receptor again. ELB will still perform its normal PDB normalization and cleanup before Meeko.",
                        () =>
                        {
                            usePdbFixer = false;
                            if (enablePdbFixerControl != null)
                                enablePdbFixerControl.Checked = false;
                            status.Text = "PDBFixer repair disabled — continuing receptor preparation...";
                            status.ForeColor = Color.Gold;
                        },
                        this);
                    if (choice == DialogResult.OK || choice == DialogResult.Cancel)
                        return null;
                    if (choice == DialogResult.Yes)
                    {
                        // Re-run the complete workflow with PDBFixer disabled.
                        return await PrepareReceptorAsync(inputPath, usePdbFixer, addHeavyAtoms, addMissingResidues, replaceNonstandard, addPdbFixerHydrogens, pdbFixerPh, removeWater, removeNonProteinHet, addPolarHydrogens, deleteBadResidues, status);
                    }
                }
                else if (addHeavyAtoms && IsMeekoRdkitValenceFailure(details))
                {
                    string friendly = BuildMeekoRdkitValenceMessage(details);
                    var choice = ShowReceptorRemedyPopup(
                        "RECEPTOR PREPARATION WARNING",
                        "Meeko/RDKit found an invalid valence while interpreting the prepared receptor.",
                        friendly,
                        "Recommended: disable “Add missing heavy atoms” and prepare the receptor again. The original receptor is not modified.",
                        () =>
                        {
                            addHeavyAtoms = false;
                            if (addHeavyAtomsControl != null)
                                addHeavyAtomsControl.Checked = false;
                            status.Text = "Add missing heavy atoms disabled — continuing receptor preparation...";
                            status.ForeColor = Color.Gold;
                        },
                        this);
                    if (choice == DialogResult.OK || choice == DialogResult.Cancel)
                        return null;
                    if (choice == DialogResult.Yes)
                    {
                        // Re-run the complete workflow with heavy-atom reconstruction disabled.
                        return await PrepareReceptorAsync(inputPath, usePdbFixer, addHeavyAtoms, addMissingResidues, replaceNonstandard, addPdbFixerHydrogens, pdbFixerPh, removeWater, removeNonProteinHet, addPolarHydrogens, deleteBadResidues, status);
                    }
                }
                else
                {
                    MessageBox.Show(
                        "Receptor preparation failed. ELB did not add the receptor to the docking list.\n\n" +
                        details,
                        "ELB DockTool — Receptor Preparation",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    status.Text = "Preparation failed";
                    status.ForeColor = Red;
                }
                return null;
            }

            Directory.CreateDirectory(ReceptorsFolder());
            string finalPdbqt = outputBase + ".pdbqt";
            string finalJson = outputBase + ".json";
            string finalPdb = outputBase + ".pdb";
            string finalLog = outputBase + "_preparation.log";

            int polarHydrogenCount;

            File.Copy(generated, finalPdbqt, true);
            if (File.Exists(tempBase + ".json")) File.Copy(tempBase + ".json", finalJson, true);
            if (File.Exists(tempBase + ".pdb")) File.Copy(tempBase + ".pdb", finalPdb, true);

            polarHydrogenCount = CountPdbqtPolarHydrogens(finalPdbqt);

            string logText = "ELB DockTool receptor preparation\n" +
                             $"Input: {inputPath}\n" +
                             $"PDBFixer: enabled={usePdbFixer}; heavy atoms={addHeavyAtoms}; residues={addMissingResidues}; replace nonstandard={replaceNonstandard}; hydrogens={addPdbFixerHydrogens}; pH={pdbFixerPh.ToString(CultureInfo.InvariantCulture)}\n" +
                             $"Cleanup: remove water={removeWater}; remove non-protein HETATM={removeNonProteinHet}\n" +
                             "Charge model: Gasteiger\n" +
                             $"Polar hydrogens (PDBQT HD atom type): {polarHydrogenCount}\n" +
                             "Meeko receptor parameterization/atom typing completed before PDBQT validation.\n\n" +
                             result.Stdout + "\n" + result.Stderr;
            File.WriteAllText(finalLog, logText);

            var validation = ValidateMoleculeFile(finalPdbqt, "receptor");
            if (!validation.Ok)
            {
                try { File.Delete(finalPdbqt); } catch { }
                MessageBox.Show(
                    "Meeko completed, but ELB's receptor PDBQT validation failed:\n\n" + validation.Message +
                    "\n\nThe file was not added to the docking list.",
                    "ELB DockTool — Receptor Validation",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                status.Text = "Validation failed";
                status.ForeColor = Red;
                return null;
            }

            // Keep the preparation workspace for reproducibility/debugging. The final
            // receptor files are published into the same receptors folder used by the
            // existing SAVE/LOAD/GRID workflow.
            status.Text = "Receptor prepared successfully";
            status.ForeColor = Green;
            return finalPdbqt;
        }
        catch (Exception ex)
        {
            status.Text = "Preparation failed";
            status.ForeColor = Red;
            MessageBox.Show(ex.Message, "ELB DockTool — Receptor Preparation", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }
    }

    DialogResult ShowReceptorRemedyPopup(string heading, string summary, string detail, string recommendation, Action applyRemedy, IWin32Window owner, string actionButtonText = "DISABLE & CONTINUE")
    {
        using var form = new Form
        {
            Text = "ELB DockTool — Receptor Preparation",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(720, 455),
            MinimumSize = new Size(680, 430),
            BackColor = Bg,
            ForeColor = TextColor,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false
        };

        var title = new Label
        {
            Text = heading,
            AutoSize = true,
            ForeColor = Color.Gold,
            Font = new Font("Segoe UI", 15F, FontStyle.Bold),
            Location = new Point(24, 20)
        };
        var summaryLabel = new Label
        {
            Text = summary,
            AutoSize = false,
            Size = new Size(650, 42),
            ForeColor = TextColor,
            Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
            Location = new Point(24, 58)
        };
        var detailBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Panel2,
            ForeColor = TextColor,
            Font = new Font("Consolas", 9.5F),
            Location = new Point(24, 102),
            Size = new Size(650, 135),
            Text = detail.Length > 5000 ? detail[^5000..] : detail
        };
        var remedyLabel = new Label
        {
            Text = "Recommended action\r\n\r\n" + recommendation,
            AutoSize = false,
            Size = new Size(650, 92),
            ForeColor = TextColor,
            Font = new Font("Segoe UI", 10F),
            Location = new Point(24, 248)
        };
        var cancel = MakeButton("CANCEL", 120, 42, Panel2, TextColor);
        cancel.Location = new Point(24, 355);
        cancel.Click += (_, _) => form.DialogResult = DialogResult.Cancel;

        var disableContinue = MakeButton(actionButtonText, 250, 42, Purple, Color.White);
        disableContinue.Location = new Point(170, 355);
        disableContinue.Click += (_, _) =>
        {
            applyRemedy();
            form.DialogResult = DialogResult.Yes;
        };

        var ok = MakeButton("OK", 150, 42, Panel2, TextColor);
        ok.Location = new Point(438, 355);
        ok.Click += (_, _) =>
        {
            applyRemedy();
            form.DialogResult = DialogResult.OK;
        };

        form.Controls.AddRange(new Control[] { title, summaryLabel, detailBox, remedyLabel, cancel, disableContinue, ok });
        return form.ShowDialog(owner);
    }

    static bool IsMeekoRdkitValenceFailure(string details)
    {
        if (string.IsNullOrWhiteSpace(details)) return false;
        string d = details.ToLowerInvariant();
        return d.Contains("explicit valence") &&
               (d.Contains("rdkit") || d.Contains("sanitize") || d.Contains("sanitizemol")) &&
               d.Contains("unable to build rdkit mol");
    }

    static string BuildMeekoRdkitValenceMessage(string details)
    {
        string affected = "the affected residue";
        var m = Regex.Match(details, @"unable to build rdkit mol for residue\s+([A-Za-z0-9_\-]+)\s+corresponding to key\s+([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase);
        if (m.Success) affected = $"residue {m.Groups[1].Value} ({m.Groups[2].Value})";

        var v = Regex.Match(details, @"Explicit valence for atom #\s*([0-9]+)", RegexOptions.IgnoreCase);
        string valence = v.Success
            ? $"RDKit detected an invalid valence while interpreting {affected} (atom #{v.Groups[1].Value})."
            : $"RDKit detected an invalid valence while interpreting {affected}.";

        return "ELB could not safely convert the repaired receptor to a docking-ready PDBQT file.\n\n" +
               valence + "\n" +
               "This can occur when PDBFixer reconstructs missing heavy atoms and Meeko/RDKit cannot interpret the resulting local geometry.\n\n" +
               "Recommended action: disable \"Add missing heavy atoms\" and prepare the receptor again.\n" +
               "The original receptor is not modified. The full technical details remain in the preparation workspace log.";
    }

    static string BuildMeekoPdbFixerValenceMessage(string details)
    {
        string affected = "the affected residue";
        var m = Regex.Match(details, @"unable to build rdkit mol for residue\\s+([A-Za-z0-9_\\-]+)\\s+corresponding to key\\s+([A-Za-z0-9_\\-]+)", RegexOptions.IgnoreCase);
        if (m.Success) affected = $"residue {m.Groups[1].Value} ({m.Groups[2].Value})";

        var v = Regex.Match(details, @"Explicit valence for atom #\\s*([0-9]+)", RegexOptions.IgnoreCase);
        string valence = v.Success
            ? $"Meeko/RDKit detected an invalid valence while interpreting {affected} (atom #{v.Groups[1].Value})."
            : $"Meeko/RDKit detected an invalid valence while interpreting {affected}.";

        return "ELB could not safely prepare this receptor while PDBFixer repair was enabled.\\n\\n" +
               valence + "\\n" +
               "This can occur for complex multi-chain structures when PDBFixer-adjusted coordinates are interpreted by Meeko/RDKit.\\n\\n" +
               "Recommended action: disable \"Enable PDBFixer repair\" and prepare the receptor again. " +
               "ELB will still perform its normal PDB normalization/cleanup before Meeko.\\n\\n" +
               "The original receptor is not modified. The full technical details remain in the preparation workspace log.";
    }

    static bool IsMeekoTemplateMatchingFailure(string details)
    {
        if (string.IsNullOrWhiteSpace(details)) return false;
        string d = details.ToLowerInvariant();
        return d.Contains("no template matched for residue_key") &&
               (d.Contains("template matching failed") || d.Contains("creation of data structure for receptor failed"));
    }

    static string BuildMeekoTemplateFailureMessage(string details)
    {
        var matches = Regex.Matches(details, @"residue_key[=:]\s*['""]?([A-Za-z0-9_\-]+:[0-9]+)", RegexOptions.IgnoreCase);
        var residues = matches.Cast<Match>().Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
        string affected = residues.Count > 0 ? string.Join(", ", residues) : "one or more residues";
        return "Meeko could not recognize the receptor residue template(s) needed for PDBQT preparation.\n\n" +
               $"Affected residue(s): {affected}\n\n" +
               "Recommended action: enable \"Delete bad residues (Meeko)\" and prepare the receptor again. " +
               "Only residues that Meeko cannot parameterize will be removed.\n\n" +
               "If these residues are biologically important, inspect/fix the input structure instead of deleting them. " +
               "The full technical Meeko output remains in the preparation log.";
    }

    static int CountPdbqtPolarHydrogens(string pdbqtPath)
    {
        if (!File.Exists(pdbqtPath)) return 0;
        int count = 0;
        foreach (string line in File.ReadLines(pdbqtPath))
        {
            if (!line.StartsWith("ATOM", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("HETATM", StringComparison.OrdinalIgnoreCase)) continue;
            // AutoDock PDBQT uses the atom-type field at the end; HD denotes a polar hydrogen.
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 0 && string.Equals(fields[^1], "HD", StringComparison.OrdinalIgnoreCase)) count++;
        }
        return count;
    }

    static void NormalizePdbForPdbFixer(string input, string output, string reportPath)
    {
        if (!File.Exists(input))
            throw new FileNotFoundException("Input PDB was not found.", input);

        string[] lines = File.ReadAllLines(input);
        int atomCount = 0;
        int terInput = 0;
        int terIgnored = 0;
        int terKept = 0;
        int terInserted = 0;
        int malformedAtomLines = 0;
        int blankLines = 0;
        int chains = 0;
        string? previousChain = null;
        bool haveAtom = false;
        bool lastWasTer = false;
        var seenChains = new HashSet<string>(StringComparer.Ordinal);
        var atomBlock = new List<string>();
        var headerLines = new List<string>();
        var tailLines = new List<string>();
        bool inAtomBlock = false;

        // Normalize only the parser-sensitive structure syntax. Valid TER records
        // are retained when they occur after a real coordinate record; stray,
        // leading, duplicate, or otherwise empty-chain TER records are removed.
        // If the chain changes without a TER, ELB inserts one between the two
        // coordinate blocks. This prevents OpenMM/PDBFixer from seeing a TER while
        // no active chain exists, without destroying legitimate chain breaks.
        foreach (string raw in lines)
        {
            string record = raw.Length >= 6 ? raw.Substring(0, 6).Trim().ToUpperInvariant() : "";
            if (string.IsNullOrWhiteSpace(raw))
            {
                blankLines++;
                continue;
            }

            if (record == "TER")
            {
                terInput++;
                if (haveAtom && !lastWasTer)
                {
                    atomBlock.Add("TER");
                    terKept++;
                    lastWasTer = true;
                }
                else
                {
                    terIgnored++;
                }
                continue;
            }

            if (record == "ATOM" || record == "HETATM")
            {
                if (raw.Length < 54)
                {
                    malformedAtomLines++;
                    throw new InvalidDataException($"An {record} record is shorter than the required PDB coordinate fields (54 characters). Check the source PDB formatting near: {raw.Trim()}");
                }

                string chain = raw.Length >= 22 ? raw.Substring(21, 1) : "";
                if (seenChains.Add(chain)) chains++;

                if (haveAtom && !lastWasTer && previousChain != null && !string.Equals(previousChain, chain, StringComparison.Ordinal))
                {
                    atomBlock.Add("TER");
                    terInserted++;
                }

                atomBlock.Add(raw.TrimEnd());
                atomCount++;
                haveAtom = true;
                inAtomBlock = true;
                previousChain = chain;
                lastWasTer = false;
                continue;
            }

            if (record == "END")
                continue;

            if (!inAtomBlock)
                headerLines.Add(raw.TrimEnd());
            else
                tailLines.Add(raw.TrimEnd());
        }

        if (atomCount == 0)
            throw new InvalidDataException("No ATOM/HETATM coordinate records were found in the selected PDB.");

        using (var writer = new StreamWriter(output, false, new UTF8Encoding(false)))
        {
            foreach (string line in headerLines) writer.WriteLine(line);
            foreach (string line in atomBlock) writer.WriteLine(line);
            foreach (string line in tailLines)
            {
                string record = line.Length >= 6 ? line.Substring(0, 6).Trim().ToUpperInvariant() : "";
                if (record == "ENDMDL" || record == "CONECT" || record == "MASTER")
                    writer.WriteLine(line);
            }
            writer.WriteLine("END");
        }

        string pdbId = SafeName(Path.GetFileNameWithoutExtension(input)).ToUpperInvariant();
        string obsoleteNote = pdbId == "1FB4"
            ? "WARNING: 1FB4 is an obsolete PDB entry and has been superseded by 2FB4. Use the current entry when possible.\r\n"
            : "";

        File.WriteAllText(reportPath,
            "ELB DockTool PDB sanity/normalization report\r\n" +
            "===========================================\r\n" +
            $"Input: {input}\r\n" +
            $"Output: {output}\r\n" +
            $"ATOM/HETATM records: {atomCount}\r\n" +
            $"Input TER records: {terInput}\r\n" +
            $"Valid TER records retained: {terKept}\r\n" +
            $"Stray/duplicate TER records ignored: {terIgnored}\r\n" +
            $"TER records inserted at chain transitions: {terInserted}\r\n" +
            $"Detected chains: {chains}\r\n" +
            $"Blank lines ignored: {blankLines}\r\n" +
            $"Short/malformed atom records: {malformedAtomLines}\r\n" +
            obsoleteNote +
            "Normalization actions:\r\n" +
            "- Removed blank lines.\r\n" +
            "- Retained TER only when it followed a real coordinate block and was not a duplicate.\r\n" +
            "- Inserted TER when the chain identifier changed without a separator.\r\n" +
            "- Preserved ATOM/HETATM coordinate records verbatim.\r\n" +
            "- Preserved header metadata where possible.\r\n" +
            "- Preserved CONECT records for the later cleanup stage.\r\n" +
            "- Wrote a clean terminal END record.\r\n");
    }

    static void NormalizePdbResidueBlocks(string input, string output)
    {
        // Open Babel can append newly added hydrogens away from their parent
        // residues. Meeko expects atoms belonging to a residue to be contiguous.
        // Reorder only the temporary PDB produced for the polar-H path; the
        // user's original receptor is never modified.
        var lines = File.ReadAllLines(input);
        var atomLines = new List<string>();
        var otherLines = new List<string>();
        var residueOrder = new List<string>();
        var residueAtoms = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (string line in lines)
        {
            string record = line.Length >= 6 ? line[..6].Trim() : string.Empty;
            if (record.Equals("ATOM", StringComparison.OrdinalIgnoreCase) ||
                record.Equals("HETATM", StringComparison.OrdinalIgnoreCase))
            {
                atomLines.Add(line);

                // PDB fixed-width residue identity: columns 18-27
                // (residue name, chain, residue number, insertion code).
                string key = line.Length >= 27 ? line.Substring(17, 10) : line;
                if (!residueAtoms.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    residueAtoms[key] = list;
                    residueOrder.Add(key);
                }
                list.Add(line);
            }
            else
            {
                otherLines.Add(line);
            }
        }

        if (atomLines.Count == 0)
        {
            File.Copy(input, output, true);
            return;
        }

        using var writer = new StreamWriter(output, false);
        // Keep header/title information before the atom block where possible.
        foreach (string line in otherLines)
        {
            string record = line.Length >= 6 ? line[..6].Trim() : string.Empty;
            if (record.Equals("HEADER", StringComparison.OrdinalIgnoreCase) ||
                record.Equals("TITLE", StringComparison.OrdinalIgnoreCase) ||
                record.Equals("REMARK", StringComparison.OrdinalIgnoreCase) ||
                record.Equals("CRYST1", StringComparison.OrdinalIgnoreCase) ||
                record.Equals("MODEL", StringComparison.OrdinalIgnoreCase))
            {
                writer.WriteLine(line);
            }
        }

        string? previousChain = null;
        foreach (string key in residueOrder)
        {
            string chain = key.Length >= 5 ? key.Substring(4, 1) : string.Empty;
            if (previousChain != null && !string.Equals(previousChain, chain, StringComparison.Ordinal))
            {
                writer.WriteLine("TER");
            }

            foreach (string atom in residueAtoms[key])
                writer.WriteLine(atom);

            previousChain = chain;
        }

        // Preserve connectivity and final records after the normalized atom block.
        foreach (string line in otherLines)
        {
            string record = line.Length >= 6 ? line[..6].Trim() : string.Empty;
            if (record.Equals("CONECT", StringComparison.OrdinalIgnoreCase) ||
                record.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                writer.WriteLine(line);
            }
        }
    }

    static void CleanPdbForReceptorPreparation(string input, string output, bool removeWater, bool removeNonProteinHet)
    {
        string[] waterNames = { "HOH", "WAT", "DOD", "H2O" };
        var lines = File.ReadAllLines(input);
        var atomRecordBySerial = new Dictionary<int, string>();

        // Build a serial-number map first so CONECT records can be filtered
        // without guessing from atom names.
        foreach (string raw in lines)
        {
            string record = raw.Length >= 6 ? raw.Substring(0, 6).Trim().ToUpperInvariant() : "";
            if ((record == "ATOM" || record == "HETATM") && raw.Length >= 11 &&
                int.TryParse(raw.Substring(6, 5).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int serial))
                atomRecordBySerial[serial] = record;
        }

        using var writer = new StreamWriter(output, false, new UTF8Encoding(false));
        foreach (string raw in lines)
        {
            string record = raw.Length >= 6 ? raw.Substring(0, 6).Trim().ToUpperInvariant() : "";

            if (record == "CONECT")
            {
                var serials = new List<int>();
                for (int pos = 6; pos + 5 <= raw.Length; pos += 5)
                    if (int.TryParse(raw.Substring(pos, 5).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int serial))
                        serials.Add(serial);

                // Protein ATOM connectivity is intentionally omitted. Meeko's
                // receptor perception should infer the standard residue bonds;
                // retaining stale/over-specified protein CONECT records can cause
                // errors such as "excess inter-residue bonds". Preserve CONECT
                // records that involve only HETATM atoms.
                if (serials.Any(x => atomRecordBySerial.TryGetValue(x, out string? type) && type == "ATOM"))
                    continue;

                writer.WriteLine(raw);
                continue;
            }

            bool atom = record == "ATOM";
            bool het = record == "HETATM";
            if (!atom && !het)
            {
                writer.WriteLine(raw);
                continue;
            }

            string residue = raw.Length >= 20 ? raw.Substring(17, 3).Trim().ToUpperInvariant() : "";
            if (removeWater && waterNames.Contains(residue, StringComparer.OrdinalIgnoreCase))
                continue;

            if (het && removeNonProteinHet)
                continue;

            writer.WriteLine(raw);
        }
    }

    async Task<string> JarvisDownloadPdbAsync(string pdbId)
    {
        pdbId = Regex.Replace(pdbId ?? "", "[^A-Za-z0-9]", "").ToUpperInvariant();
        if (!Regex.IsMatch(pdbId, "^[A-Z0-9]{4}$")) throw new InvalidOperationException("PDB ID must contain exactly four letters or digits.");
        string folder = Path.Combine(AppServices.BaseDir, "workspace", "receptor_preparation", "downloads");
        Directory.CreateDirectory(folder);
        string destination = Path.Combine(folder, pdbId + ".pdb");
        using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ELB-DockTool-Jarvis/1.2");
        var urls = new[] {
            $"https://files.rcsb.org/download/{pdbId}.pdb",
            $"https://www.rcsb.org/pdb/files/{pdbId}.pdb"
        };
        Exception? last = null;
        foreach (var url in urls)
        {
            try
            {
                using var response = await client.GetAsync(url);
                if (!response.IsSuccessStatusCode) { last = new HttpRequestException($"RCSB returned {(int)response.StatusCode} for {pdbId}."); continue; }
                byte[] bytes = await response.Content.ReadAsByteArrayAsync();
                if (bytes.Length == 0) { last = new InvalidOperationException("RCSB returned an empty structure file."); continue; }
                await File.WriteAllBytesAsync(destination, bytes);
                return destination;
            }
            catch (Exception ex) { last = ex; }
        }
        throw new InvalidOperationException($"I could not download PDB {pdbId} from RCSB. Check the PDB ID and internet connection. {last?.Message}");
    }

    async Task<string> SearchRcsbAsync(string query)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) return "Tell me the target, protein, gene, or disease you want me to search for.";

        using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ELB-DockTool-Jarvis/1.2");
        var payload = new
        {
            query = new
            {
                type = "terminal",
                service = "full_text",
                parameters = new { value = query }
            },
            return_type = "entry",
            request_options = new
            {
                paginate = new { start = 0, rows = 8 },
                results_content_type = new[] { "experimental" }
            }
        };

        using var response = await client.PostAsJsonAsync("https://search.rcsb.org/rcsbsearch/v2/query", payload);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!doc.RootElement.TryGetProperty("result_set", out var resultSet) || resultSet.ValueKind != JsonValueKind.Array)
            return $"I could not find RCSB structures for {query}.";

        var ids = resultSet.EnumerateArray()
            .Select(x => x.TryGetProperty("identifier", out var id) ? id.GetString() ?? "" : "")
            .Where(x => x.Length == 4)
            .Take(8)
            .ToList();
        if (ids.Count == 0) return $"I could not find RCSB structures for {query}.";

        var results = new List<(string pdb, double? resolution, string title)>();
        foreach (var pdb in ids)
        {
            try
            {
                using var e = await client.GetAsync($"https://data.rcsb.org/rest/v1/core/entry/{pdb}");
                e.EnsureSuccessStatusCode();
                using var ed = JsonDocument.Parse(await e.Content.ReadAsStringAsync());
                double? resolution = null;
                if (ed.RootElement.TryGetProperty("rcsb_entry_info", out var info) &&
                    info.TryGetProperty("resolution_combined", out var rr) &&
                    rr.ValueKind == JsonValueKind.Array && rr.GetArrayLength() > 0 &&
                    rr[0].TryGetDouble(out var rv)) resolution = rv;
                string title = "structure";
                if (ed.RootElement.TryGetProperty("struct", out var st) && st.TryGetProperty("title", out var tt))
                    title = tt.GetString() ?? title;
                results.Add((pdb, resolution, title));
            }
            catch { results.Add((pdb, null, "metadata unavailable")); }
        }

        results = results.OrderBy(x => x.resolution ?? double.MaxValue).ToList();
        string formatted = string.Join("; ", results.Select(x =>
            $"{x.pdb} — {(x.resolution.HasValue ? x.resolution.Value.ToString("0.0", CultureInfo.InvariantCulture) + " angstrom" : "resolution unavailable")} — {x.title}"));
        string recommendation = results[0].pdb;
        return $"I found {results.Count} candidate RCSB structures for {query}. My first recommendation is {recommendation} because it has the best reported resolution among these candidates. {formatted}. Tell me which PDB ID you want me to download.";
    }

    static string GetStructureSummary(string path)
    {
        var chains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var residues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int atoms = 0, het = 0, water = 0;
        foreach (string line in File.ReadLines(path))
        {
            if (line.StartsWith("ATOM  ", StringComparison.Ordinal) || line.StartsWith("HETATM", StringComparison.Ordinal))
            {
                atoms++;
                string chain = line.Length >= 22 ? line.Substring(21, 1).Trim() : "";
                if (!string.IsNullOrWhiteSpace(chain)) chains.Add(chain);
                string resName = line.Length >= 20 ? line.Substring(17, 3).Trim() : "";
                string resSeq = line.Length >= 26 ? line.Substring(22, 4).Trim() : "";
                if (!string.IsNullOrWhiteSpace(chain) || !string.IsNullOrWhiteSpace(resSeq)) residues.Add($"{chain}:{resName}:{resSeq}");
                if (line.StartsWith("HETATM", StringComparison.Ordinal))
                {
                    het++;
                    if (resName is "HOH" or "WAT" or "DOD") water++;
                }
            }
        }
        return $"The loaded structure has {chains.Count} chain{(chains.Count == 1 ? "" : "s")}, {residues.Count} residue records, {atoms} coordinate records, and {het} HETATM records including {water} water records. Chains: {(chains.Count == 0 ? "none" : string.Join(", ", chains.OrderBy(x => x)))}.";
    }

    async Task<string> AnalyzeNativeLigandAsync(string path)
    {
        var atoms = new List<(string Code, string Chain, string ResSeq, double X, double Y, double Z, string Element)>();
        foreach (string line in File.ReadLines(path))
        {
            if (!line.StartsWith("HETATM", StringComparison.Ordinal)) continue;
            if (line.Length < 54) continue;
            string code = line.Substring(17, 3).Trim();
            string chain = line.Substring(21, 1).Trim();
            string res = line.Substring(22, 4).Trim();
            if (string.IsNullOrWhiteSpace(code) || code is "HOH" or "WAT" or "DOD") continue;
            if (!double.TryParse(line.Substring(30, 8), NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) continue;
            if (!double.TryParse(line.Substring(38, 8), NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) continue;
            if (!double.TryParse(line.Substring(46, 8), NumberStyles.Float, CultureInfo.InvariantCulture, out var z)) continue;
            string element = line.Length >= 78 ? line.Substring(76, 2).Trim() : "";
            atoms.Add((code, chain, res, x, y, z, element));
        }
        if (atoms.Count == 0)
            return "I found no non-water HETATM component in the loaded structure, so I cannot identify a bound native ligand or calculate a ligand centroid.";

        var groups = atoms.GroupBy(a => new { a.Code, a.Chain, a.ResSeq })
            .Select(g => new
            {
                g.Key.Code,
                g.Key.Chain,
                g.Key.ResSeq,
                Count = g.Count(),
                X = g.Average(a => a.X), Y = g.Average(a => a.Y), Z = g.Average(a => a.Z),
                Heavy = g.Count(a => !string.Equals(a.Element, "H", StringComparison.OrdinalIgnoreCase))
            })
            .Where(g => g.Count >= 3)
            .OrderByDescending(g => g.Heavy)
            .ThenByDescending(g => g.Count)
            .ToList();

        if (groups.Count == 0)
            return "I found HETATM records, but no multi-atom non-water component that can be analyzed as a ligand.";

        var candidate = groups.First();
        string name = candidate.Code;
        string? chemblAction = null;
        string? pubchemName = null;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ELB-DockTool-Jarvis/1.2");
            using var cc = await client.GetAsync($"https://data.rcsb.org/rest/v1/core/chemcomp/{Uri.EscapeDataString(candidate.Code)}");
            if (cc.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await cc.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("chem_comp", out var comp) && comp.TryGetProperty("name", out var nm))
                    name = nm.GetString() ?? name;
            }

            string q = Uri.EscapeDataString(name);
            using var pc = await client.GetAsync($"https://pubchem.ncbi.nlm.nih.gov/rest/pug/compound/name/{q}/property/Title,IUPACName/JSON");
            if (pc.IsSuccessStatusCode)
            {
                using var pd = JsonDocument.Parse(await pc.Content.ReadAsStringAsync());
                if (pd.RootElement.TryGetProperty("PropertyTable", out var pt) && pt.TryGetProperty("Properties", out var props) && props.ValueKind == JsonValueKind.Array && props.GetArrayLength() > 0)
                {
                    var first = props[0];
                    if (first.TryGetProperty("Title", out var ttl)) pubchemName = ttl.GetString();
                }
            }

            // ChEMBL is used only as a pharmacology cross-check; absence of a match is not proof of absence in biology.
            string searchName = Uri.EscapeDataString(pubchemName ?? name);
            using var mc = await client.GetAsync($"https://www.ebi.ac.uk/chembl/api/data/molecule/search.json?q={searchName}&limit=5");
            if (mc.IsSuccessStatusCode)
            {
                using var md = JsonDocument.Parse(await mc.Content.ReadAsStringAsync());
                if (md.RootElement.TryGetProperty("molecules", out var mols) && mols.ValueKind == JsonValueKind.Array)
                {
                    foreach (var mol in mols.EnumerateArray())
                    {
                        if (!mol.TryGetProperty("molecule_chembl_id", out var mid)) continue;
                        string? chemblId = mid.GetString();
                        if (string.IsNullOrWhiteSpace(chemblId)) continue;
                        using var mech = await client.GetAsync($"https://www.ebi.ac.uk/chembl/api/data/mechanism.json?molecule_chembl_id={Uri.EscapeDataString(chemblId)}&limit=50");
                        if (!mech.IsSuccessStatusCode) continue;
                        using var mechDoc = JsonDocument.Parse(await mech.Content.ReadAsStringAsync());
                        if (!mechDoc.RootElement.TryGetProperty("mechanisms", out var mechanisms) || mechanisms.ValueKind != JsonValueKind.Array) continue;
                        foreach (var m in mechanisms.EnumerateArray())
                        {
                            if (m.TryGetProperty("action_type", out var at))
                            {
                                string a = at.GetString() ?? "";
                                if (a.Contains("AGONIST", StringComparison.OrdinalIgnoreCase) || a.Contains("ANTAGONIST", StringComparison.OrdinalIgnoreCase))
                                {
                                    chemblAction = a;
                                    break;
                                }
                            }
                        }
                        if (chemblAction != null) break;
                    }
                }
            }
        }
        catch { }

        string pharmacology = chemblAction != null
            ? $"Internet pharmacology cross-check: ChEMBL reports an {chemblAction.ToLowerInvariant()} relationship for a matching compound record."
            : "Internet pharmacology cross-check: I could not verify an agonist or antagonist relationship for this bound component from the checked ChEMBL records. That is not proof that no such activity exists.";

        string extra = groups.Count > 1
            ? $" Other non-water components include {string.Join(", ", groups.Skip(1).Take(5).Select(g => $"{g.Code} (chain {g.Chain}, residue {g.ResSeq})"))}."
            : "";
        return $"Bound-ligand analysis: the leading non-water multi-atom component is {candidate.Code} ({name}) on chain {candidate.Chain}, residue {candidate.ResSeq}. Its atom centroid is X {candidate.X:0.000}, Y {candidate.Y:0.000}, Z {candidate.Z:0.000} angstroms. This centroid is the geometric centroid of the deposited ligand atoms, not a docking-box center. PubChem name: {pubchemName ?? "no matching PubChem title returned"}. {pharmacology}{extra}";
    }

    static string FindLigandsInPdb(string path)
    {
        var groups = File.ReadLines(path)
            .Where(l => l.StartsWith("HETATM", StringComparison.Ordinal))
            .Select(l => new
            {
                Code = l.Length >= 20 ? l.Substring(17, 3).Trim().ToUpperInvariant() : "",
                Chain = l.Length >= 22 ? l.Substring(21, 1).Trim() : "",
                Res = l.Length >= 26 ? l.Substring(22, 4).Trim() : ""
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Code) && x.Code is not "HOH" and not "WAT" and not "DOD")
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(8)
            .Select(g => $"{g.Key} ({g.Count()} atoms)")
            .ToList();

        return groups.Count == 0
            ? "I found no obvious non-water HETATM ligand in the current PDB. The structure may be apo or may represent ligands differently."
            : "The structure contains these bound non-water components: " + string.Join(", ", groups) + ". I treat these as bound-ligand candidates; I will not call an arbitrary HETATM the native ligand without structural evidence.";
    }

    string? GetCurrentReceptorForJarvis()
    {
        if (!string.IsNullOrWhiteSpace(inspectorWorkingPath) && File.Exists(inspectorWorkingPath)) return inspectorWorkingPath;
        if (dockingReceptorList?.SelectedItem is string selected && File.Exists(selected)) return selected;
        return dockingReceptorList?.Items.Cast<object>().Select(x => x?.ToString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x) && File.Exists(x));
    }

    void LoadReceptorForJarvis(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The downloaded receptor could not be found.", path);
        if (receptorInputControl != null) receptorInputControl.Text = path;
        inspectorWorkingPath = path;
        ShowPage("Molecular Docking");
        jarvisRefreshInspector?.Invoke(path);
        if (receptorInputControl != null) receptorInputControl.Focus();
    }

    void OpenProteinForJarvis()
    {
        OpenProteinViewer(keepJarvisVisible: true);
    }

    void OpenProteinViewer(bool keepJarvisVisible)
    {
        string? path = GetCurrentReceptorForJarvis();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new InvalidOperationException("Load a receptor first.");

        if (activeProteinViewer != null && !activeProteinViewer.IsDisposed)
        {
            activeProteinViewer.BringToFront();
            if (keepJarvisVisible)
            {
                try { jarvis?.SetProteinViewerOverlay(true); } catch { }
                try { jarvis?.BringPanelToFront(); } catch { }
            }
            return;
        }

        proteinViewerBaselinePath = path;
        proteinViewerRemovedHet.Clear();
        proteinViewerRemovedWater.Clear();
        proteinViewerRemovedChains.Clear();

        activeProteinViewer = new ReceptorInspectionWebForm(path);
        activeProteinViewer.FormClosed += (_, _) =>
        {
            // Only the JARVIS-driven viewer session owns the JARVIS overlay state.
            // A manually opened Protein Viewer must never open, hide, or otherwise
            // change the JARVIS panel.
            if (keepJarvisVisible)
            {
                try { jarvis?.SetProteinViewerOverlay(false); } catch { }
            }

            activeProteinViewer = null;
            proteinViewerBaselinePath = null;
            proteinViewerRemovedHet.Clear();
            proteinViewerRemovedWater.Clear();
            proteinViewerRemovedChains.Clear();
        };

        // Always modeless: the viewer must not disable the main application or JARVIS.
        activeProteinViewer.Show(this);

        if (keepJarvisVisible)
        {
            try { jarvis?.SetProteinViewerOverlay(true); } catch { }
            try { jarvis?.BringPanelToFront(); } catch { }
        }
    }

    bool IsProteinViewerOpenForJarvis() => activeProteinViewer != null && !activeProteinViewer.IsDisposed;

    async Task<string> ApplyProteinViewerStructureCommandAsync(string command)
    {
        if (!IsProteinViewerOpenForJarvis()) return "The protein viewer is not open.";
        if (string.IsNullOrWhiteSpace(proteinViewerBaselinePath) || !File.Exists(proteinViewerBaselinePath))
            return "The viewer source receptor is no longer available.";

        string workDir = Path.Combine(AppServices.BaseDir, "workspace", "receptor_preparation", "inspector");
        Directory.CreateDirectory(workDir);
        string stem = SafeName(Path.GetFileNameWithoutExtension(proteinViewerBaselinePath));
        string output = Path.Combine(workDir, stem + "_viewer_edited.pdb");
        string c = command.ToLowerInvariant();

        if (c == "remove_hetatm")
        {
            foreach (var a in ReceptorStructureInspector.ReadPdb(proteinViewerBaselinePath).Where(a => a.IsHetAtom && !a.IsWater))
                proteinViewerRemovedHet.Add(a.ResidueKey);
        }
        else if (c == "remove_water")
        {
            foreach (var a in ReceptorStructureInspector.ReadPdb(proteinViewerBaselinePath).Where(a => a.IsWater))
                proteinViewerRemovedWater.Add(a.ResidueKey);
        }
        else if (c.StartsWith("remove_chain:", StringComparison.OrdinalIgnoreCase))
        {
            proteinViewerRemovedChains.Add(c.Substring(13).Trim());
        }
        else if (c == "restore_all")
        {
            proteinViewerRemovedHet.Clear();
            proteinViewerRemovedWater.Clear();
            proteinViewerRemovedChains.Clear();
        }
        else if (c.StartsWith("restore_hetatm:", StringComparison.OrdinalIgnoreCase))
        {
            string spec = c.Substring(15).Trim();
            var matches = ReceptorStructureInspector.ReadPdb(proteinViewerBaselinePath)
                .Where(a => a.IsHetAtom && !a.IsWater &&
                    (string.Equals(a.ResidueKey, spec, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a.ResidueName, spec, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals($"{a.ResidueName} {a.ResidueNumber}", spec, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals($"{a.ResidueName} {a.ResidueNumber} {a.Chain}".Trim(), spec, StringComparison.OrdinalIgnoreCase)))
                .Select(a => a.ResidueKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (matches.Count == 0) return $"I could not find HETATM {spec} in the viewer source.";
            foreach (var key in matches) proteinViewerRemovedHet.Remove(key);
        }
        else if (c.StartsWith("restore_chain:", StringComparison.OrdinalIgnoreCase))
        {
            proteinViewerRemovedChains.Remove(c.Substring(14).Trim());
        }
        else if (c == "restore_water")
        {
            proteinViewerRemovedWater.Clear();
        }
        else
        {
            return "Unsupported protein-structure edit.";
        }

        ReceptorStructureInspector.FilterPdb(proteinViewerBaselinePath, output, a =>
        {
            string chain = string.IsNullOrWhiteSpace(a.Chain) ? "" : a.Chain.Trim();
            if (proteinViewerRemovedChains.Contains(chain)) return true;
            if (a.IsWater && proteinViewerRemovedWater.Contains(a.ResidueKey)) return true;
            if (a.IsHetAtom && !a.IsWater && proteinViewerRemovedHet.Contains(a.ResidueKey)) return true;
            return false;
        });

        inspectorWorkingPath = output;
        if (receptorInputControl != null) receptorInputControl.Text = output;
        jarvisRefreshInspector?.Invoke(output);
        if (activeProteinViewer != null) await activeProteinViewer.ReloadFromFileAsync(output);

        return command switch
        {
            "remove_hetatm" => "Removed non-water HETATM groups from the viewer and receptor inspector.",
            "remove_water" => "Removed water molecules from the viewer and receptor inspector.",
            "restore_all" => "Restored all viewer structure edits.",
            "restore_water" => "Restored water molecules.",
            _ when command.StartsWith("remove_chain:", StringComparison.OrdinalIgnoreCase) => $"Removed chain {command.Substring(13).Trim()} from the viewer and receptor inspector.",
            _ when command.StartsWith("restore_chain:", StringComparison.OrdinalIgnoreCase) => $"Restored chain {command.Substring(14).Trim()}.",
            _ when command.StartsWith("restore_hetatm:", StringComparison.OrdinalIgnoreCase) => $"Restored HETATM {command.Substring(15).Trim()}.",
            _ => "Done."
        };
    }

    void ClearCurrentReceptorForJarvis()
    {
        try { activeProteinViewer?.Close(); } catch { }
        try { jarvisClearInspector?.Invoke(); } catch { }
    }

    string GetJarvisUiCatalog()
    {
        // The live catalog is the single source of truth for conversational control
        // grounding. Include buttons, checkboxes, fields, numbers and combos so the
        // classifier can require an exact control/field name instead of broad topic words.
        return GetJarvisControlCatalogDetailed();
    }

    static IEnumerable<Control> EnumerateControls(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (var child in EnumerateControls(c)) yield return child;
        }
    }

    static string CleanUiText(string text) => Regex.Replace(text, @"[\r\n]+", " ").Trim();

    string? FindButtonTarget(string request)
    {
        string normalized = Regex.Replace(request.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
        string[] words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Include buttons on hidden pages too. JARVIS can navigate to the owning page
        // before invoking the real WinForms control.
        var buttons = EnumerateControls(this).OfType<Button>()
            .Where(b => !string.IsNullOrWhiteSpace(b.Text) && b != jarvisButton && b != null).ToList();
        Button? best = null; int bestScore = 0;
        foreach (var b in buttons)
        {
            string bt = Regex.Replace(b.Text.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
            string context = string.Join(" ", ParentText(b, 4)).ToLowerInvariant();
            int score = words.Count(w => w.Length > 2 && bt.Contains(w, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(normalized) && bt.Contains(normalized, StringComparison.OrdinalIgnoreCase)) score += 10;
            if (normalized.Contains("receptor") && context.Contains("receptor")) score += 12;
            if (normalized.Contains("ligand") && context.Contains("ligand")) score += 12;
            if (normalized.Contains("filter") && context.Contains("filter")) score += 12;
            if (normalized.Contains("data") && context.Contains("data")) score += 12;
            if (normalized.Contains("all") && (bt.Contains("all") || context.Contains("all"))) score += 6;
            if ((normalized.Contains("ligand") && normalized.Contains("pdbqt")) && (bt.Contains("pdbqt") || context.Contains("pdbqt"))) score += 15;
            if ((normalized.Contains("convert") || normalized.Contains("prepare")) && (bt.Contains("convert") || bt.Contains("prepare"))) score += 8;
            if ((normalized.Contains("open") || normalized.Contains("go") || normalized.Contains("show")) && bt.Contains("open")) score += 4;
            if (normalized.Contains("clear") && bt.Contains("clear")) score += 10;
            if (score > bestScore) { bestScore = score; best = b; }
        }
        return bestScore > 0 ? best!.Text : null;
    }

    static IEnumerable<string> ParentText(Control c, int levels)
    {
        Control? p = c;
        for (int i = 0; i < levels && p != null; i++, p = p.Parent)
            if (!string.IsNullOrWhiteSpace(p.Text)) yield return p.Text;
    }

    string ClickJarvisButton(string request)
    {
        string? target = FindButtonTarget(request);
        if (target == null) return "I could not find a matching button. Tell me what you want the tool to do instead.";
        Button? button = null;
        string? owningPage = null;
        foreach (var kv in pages)
        {
            button = EnumerateControls(kv.Value).OfType<Button>().FirstOrDefault(b => string.Equals(CleanUiText(b.Text), CleanUiText(target), StringComparison.OrdinalIgnoreCase));
            if (button != null) { owningPage = kv.Key; break; }
        }
        button ??= EnumerateControls(this).OfType<Button>().FirstOrDefault(b => string.Equals(CleanUiText(b.Text), CleanUiText(target), StringComparison.OrdinalIgnoreCase));
        if (button == null) return "That control is not available in this build.";
        if (!string.IsNullOrWhiteSpace(owningPage)) ShowPage(owningPage);
        if (button.InvokeRequired) button.BeginInvoke(new Action(() => button.PerformClick()));
        else button.PerformClick();
        return $"Done — I used the {CleanUiText(target)} control.";
    }

    async Task<string> JarvisViewerCommandAsync(string command)
    {
        if (command.StartsWith("button:", StringComparison.OrdinalIgnoreCase))
            return ClickJarvisButton(command[7..]);
        if (command is "remove_hetatm" or "remove_water" or "restore_all" or "restore_water" ||
            command.StartsWith("remove_chain:", StringComparison.OrdinalIgnoreCase) ||
            command.StartsWith("restore_chain:", StringComparison.OrdinalIgnoreCase) ||
            command.StartsWith("restore_hetatm:", StringComparison.OrdinalIgnoreCase))
            return await ApplyProteinViewerStructureCommandAsync(command);
        if (command == "clear_receptor")
        {
            ClearCurrentReceptorForJarvis();
            return "Cleared the current receptor from the viewer and receptor inspector. Existing files were not deleted.";
        }
        if (command == "open_viewer")
        {
            OpenProteinForJarvis();
            return "Opening the current protein viewer.";
        }
        if (activeProteinViewer == null || activeProteinViewer.IsDisposed)
        {
            if (command.Contains("open") || command.Contains("viewer")) { OpenProteinForJarvis(); return "Opening the protein viewer."; }
            return "The protein viewer is not open.";
        }
        await activeProteinViewer.RunJarvisCommandAsync(command);
        if (command == "close_viewer")
        {
            try { activeProteinViewer.Close(); } catch { }
            return "I closed the protein viewer.";
        }
        return command switch
        {
            "zoom_in" => "Zoomed in.",
            "zoom_out" => "Zoomed out.",
            "focus_ligand" => "I focused closely on the ligand.",
            "fit" => "I fitted the structure to the viewer.",
            "rotate_left" => "Rotated left.",
            "rotate_right" => "Rotated right.",
            "rotate_up" => "Rotated up.",
            "rotate_down" => "Rotated down.",
            "pan_left" => "Moved the view left.",
            "pan_right" => "Moved the view right.",
            "pan_up" => "Moved the view up.",
            "pan_down" => "Moved the view down.",
            "move_up_start" => "I am moving the view up until you tell me to stop.",
            "move_down_start" => "I am moving the view down until you tell me to stop.",
            "move_left_start" => "I am moving the view left until you tell me to stop.",
            "move_right_start" => "I am moving the view right until you tell me to stop.",
            "zoom_in_start" => "I am zooming in until you tell me to stop.",
            "zoom_out_start" => "I am zooming out until you tell me to stop.",
            "motion_stop" => "I stopped the viewer movement.",
            "rotate_start" => "I am rotating the protein viewer until you tell me to stop.",
            _ when command.StartsWith("hide_chain:", StringComparison.OrdinalIgnoreCase) => $"I hid chain {command.Substring(11).Trim()} in the viewer.",
            _ when command.StartsWith("show_chain:", StringComparison.OrdinalIgnoreCase) => $"I restored chain {command.Substring(11).Trim()} in the viewer.",
            _ => "Done."
        };
    }

    string GetJarvisControlCatalogDetailed()
    {
        var lines = new List<string>();
        foreach (var kv in pages)
        {
            lines.Add("PAGE: " + kv.Key);
            foreach (var c in EnumerateControls(kv.Value))
            {
                if (c is Button b && !string.IsNullOrWhiteSpace(b.Text))
                    lines.Add($"BUTTON: [{kv.Key}] {CleanUiText(b.Text)}");
                else if (c is CheckBox cb && !string.IsNullOrWhiteSpace(cb.Text))
                    lines.Add($"CHECKBOX: [{kv.Key}] {CleanUiText(cb.Text)} = {cb.Checked}");
                else if (c is NumericUpDown n)
                    lines.Add($"NUMBER: [{kv.Key}] {ControlDescriptor(n)} = {n.Value.ToString(CultureInfo.InvariantCulture)}");
                else if (c is TextBox tb && !string.IsNullOrWhiteSpace(tb.Name))
                    lines.Add($"TEXTBOX: [{kv.Key}] {ControlDescriptor(tb)}");
                else if (c is ComboBox combo && !string.IsNullOrWhiteSpace(combo.Name))
                    lines.Add($"COMBO: [{kv.Key}] {ControlDescriptor(combo)} = {combo.Text}");
            }
        }
        return string.Join("\n", lines.Distinct(StringComparer.OrdinalIgnoreCase).Take(700));
    }

    static string ControlDescriptor(Control c)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(c.Name)) parts.Add("name=" + c.Name);
        if (!string.IsNullOrWhiteSpace(c.Text)) parts.Add("text=" + CleanUiText(c.Text));
        foreach (var p in ParentText(c, 5)) parts.Add("context=" + CleanUiText(p));
        if (c.Parent != null)
            foreach (var sibling in c.Parent.Controls.Cast<Control>())
                if (sibling != c && sibling is Label l && !string.IsNullOrWhiteSpace(l.Text)) parts.Add("label=" + CleanUiText(l.Text));
        return string.Join(" | ", parts.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    string SetJarvisControl(string target, string value)
    {
        if (string.IsNullOrWhiteSpace(target)) return "Tell me which setting or field you want changed.";
        string normalized = Regex.Replace(target.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
        string[] words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Control? best = null; int bestScore = 0; string? owningPage = null;
        foreach (var kv in pages)
        foreach (var c in EnumerateControls(kv.Value))
        {
            if (c is not NumericUpDown && c is not TextBox && c is not ComboBox && c is not CheckBox) continue;
            string desc = ControlDescriptor(c).ToLowerInvariant();
            string controlText = CleanUiText(c.Text).ToLowerInvariant();
            int score = words.Count(w => w.Length > 2 && desc.Contains(w, StringComparison.OrdinalIgnoreCase));

            // Exact checkbox text is authoritative for simple local toggles.
            if (c is CheckBox && string.Equals(controlText, normalized, StringComparison.OrdinalIgnoreCase))
                score += 100;
            else if (c is CheckBox && controlText.Contains(normalized, StringComparison.OrdinalIgnoreCase))
                score += 35;

            // Context-specific aliases prevent duplicate labels such as "Add hydrogens"
            // and "Energy minimize" from selecting the wrong page.
            if (normalized.Contains("energy") && desc.Contains("energy minimization")) score += 30;
            if (normalized.Contains("smiles") && desc.Contains("smiles")) score += 30;
            if (normalized.Contains("filter") && desc.Contains("drug-likeness")) score += 30;
            if (normalized.Contains("lipinski") || normalized.Contains("ghose") || normalized.Contains("veber") ||
                normalized.Contains("egan") || normalized.Contains("gsk") || normalized.Contains("pfizer"))
                if (desc.Contains("plant search") || desc.Contains("drug-likeness")) score += 20;

            if (normalized.Contains("ph") && desc.Contains("pdbfixer")) score += 8;
            if (normalized.Contains("pdb") && desc.Contains("pdb")) score += 4;
            if (normalized.Contains("ligand") && desc.Contains("ligand")) score += 4;
            if (score > bestScore) { bestScore = score; best = c; owningPage = kv.Key; }
        }
        if (best == null || bestScore < 1) return $"I could not find a setting matching '{target}'.";
        if (!string.IsNullOrWhiteSpace(owningPage)) ShowPage(owningPage);

        try
        {
            if (best is NumericUpDown n)
            {
                if (!decimal.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    return $"'{value}' is not a valid numeric value for {target}.";
                if (d < n.Minimum) d = n.Minimum;
                if (d > n.Maximum) d = n.Maximum;
                n.Value = d;
                return $"Done — set {target} to {n.Value.ToString(CultureInfo.InvariantCulture)}.";
            }
            if (best is TextBox tb)
            {
                tb.Text = value;
                return $"Done — set {target}.";
            }
            if (best is ComboBox cb)
            {
                int idx = cb.FindStringExact(value);
                cb.SelectedIndex = idx >= 0 ? idx : Math.Max(0, cb.FindString(value));
                if (cb.SelectedIndex < 0) cb.Text = value;
                return $"Done — set {target} to {cb.Text}.";
            }
                if (best is CheckBox check)
            {
                string v = value.ToLowerInvariant();
                bool on = v is "true" or "on" or "yes" or "enable" or "enabled" or "1";
                if (!on && normalized.Contains("crystallographic") && normalized.Contains("water"))
                    return "I cannot disable Remove crystallographic water because this cleanup step is mandatory in ELB-DockTool.";
                check.Checked = on;
                return $"I have set {target} {(on ? "on" : "off")}.";
            }
        }
        catch (Exception ex) { return $"I found {target}, but could not change it: {ex.Message}"; }
        return "I could not change that control.";
    }

    async Task<string> SearchLocalFilesForJarvisAsync(string query, bool loadAsLigand)
    {
        if (string.IsNullOrWhiteSpace(query)) return "Tell me the file name or part of the name.";
        string q = query.Trim().Trim('"', '\'');
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var extensions = loadAsLigand ? new HashSet<string>(new[] { ".pdbqt", ".sdf", ".mol2", ".pdb", ".mol", ".xyz" }, StringComparer.OrdinalIgnoreCase) : null;
        var matches = new List<string>();
        foreach (var root in roots)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    if (extensions != null && !extensions.Contains(Path.GetExtension(file))) continue;
                    if (Path.GetFileName(file).Contains(q, StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(file).Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(file);
                        if (matches.Count >= 25) break;
                    }
                }
            }
            catch { }
            if (matches.Count >= 25) break;
        }
        if (matches.Count == 0) return $"I could not find a file matching '{q}' in your common folders, including Downloads.";
        if (matches.Count > 1)
        {
            var preview = string.Join("; ", matches.Take(8).Select(Path.GetFileName));
            return $"I found {matches.Count} matching files: {preview}. Tell me the exact file name if you want a specific one.";
        }
        string filePath = matches[0];
        if (!loadAsLigand) { OpenPath(filePath); return $"Opened {Path.GetFileName(filePath)}."; }
        var check = ValidateMoleculeFile(filePath, "ligand");
        if (!check.Ok) return $"I found {Path.GetFileName(filePath)}, but ligand verification failed: {check.Message}";
        string dest = CopyIntoProjectFolder(filePath, LigandsFolder());
        if (dockingLigandList != null && !dockingLigandList.Items.Cast<object>().Any(x => string.Equals(x?.ToString(), dest, StringComparison.OrdinalIgnoreCase)))
            dockingLigandList.Items.Add(dest);
        ShowPage("Molecular Docking");
        if (dockingLigandList != null)
        {
            dockingLigandList.ClearSelected();
            int idx = dockingLigandList.Items.Cast<object>().ToList().FindIndex(x => string.Equals(x?.ToString(), dest, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) dockingLigandList.SetSelected(idx, true);
        }
        return $"Done. I found {Path.GetFileName(filePath)}, verified it as a ligand, copied it into the ELB Ligands folder, added it to the Ligands list, and opened the Ligands section with it selected.";
    }

    async Task<string> FetchPubChemSmilesAsync(string compound)
    {
        if (string.IsNullOrWhiteSpace(compound)) return "Tell me the compound name.";
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ELB-DockTool-Jarvis/1.3");
        string encoded = Uri.EscapeDataString(compound.Trim());
        string url = $"https://pubchem.ncbi.nlm.nih.gov/rest/pug/compound/name/{encoded}/property/CanonicalSMILES,IsomericSMILES,IUPACName/JSON";
        using var response = await client.GetAsync(url);
        string raw = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) return $"PubChem could not find '{compound}'.";
        using var doc = JsonDocument.Parse(raw);
        var props = doc.RootElement.GetProperty("PropertyTable").GetProperty("Properties")[0];
        string smiles = props.TryGetProperty("SMILES", out var sm) ? sm.GetString() ?? "" :
                        props.TryGetProperty("ConnectivitySMILES", out var cs) ? cs.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(smiles)) return $"PubChem returned no SMILES for {compound}.";
        string name = props.TryGetProperty("IUPACName", out var iu) ? iu.GetString() ?? compound : compound;

        // IMPORTANT: a named ligand requested from the Ligands workflow must stay in
        // Molecular Docking -> Ligands. It must never be routed to Molecule Converter.
        ShowPage("Molecular Docking");
        if (dockingLigandList != null)
            ShowLigandSmilesPdbqtPanel(dockingLigandList, compound.Trim(), smiles);

        return $"Found {compound} on PubChem.{Environment.NewLine}SMILES: {smiles}{Environment.NewLine}IUPAC: {name}{Environment.NewLine}I opened the Ligands → SMILES → PDBQT workflow with the name and SMILES filled in. I did not send it to Molecule Converter.";
    }

    void SetPhytochemicalPlantForJarvis(string plant, bool searchNow)
    {
        if (string.IsNullOrWhiteSpace(plant)) throw new InvalidOperationException("Tell me the plant name first.");
        ShowPage("Phytochemical Library");
        if (phytochemicalPlantInput != null) phytochemicalPlantInput.Text = plant.Trim();
        jarvisLastPlant = plant.Trim();
        if (searchNow)
            _ = SearchPhytochemicalPlantForJarvisAsync(plant.Trim());
    }

    string TransferPhytochemicalPlantForJarvis(string plant)
    {
        SetPhytochemicalPlantForJarvis(plant, false);
        return $"Transferred {plant} into the Phytochemical Library plant field.";
    }

    async Task<string> SearchPhytochemicalPlantForJarvisAsync(string plant)
    {
        SetPhytochemicalPlantForJarvis(plant, false);
        imppat ??= new ImppatDownloader();
        var found = await imppat.FetchPhytochemicalIdsAsync(plant);
        phytochemicalCompounds.Clear();
        phytochemicalCompounds.AddRange(found);
        if (phytochemicalGrid != null) PopulatePhytochemicalGrid(phytochemicalGrid, phytochemicalCompounds);
        if (found.Count == 0)
            return $"No phytochemical associations for {plant} were found in the bundled IMPPAT dataset. Try a scientific name, common name or synonym.";
        var listed = string.Join(Environment.NewLine, found.Take(100).Select((compound, index) =>
            $"{index + 1}. {compound.Name} ({compound.Id})"));
        string suffix = found.Count > 100 ? $"{Environment.NewLine}Showing the first 100 of {found.Count} compounds." : "";
        return $"Local IMPPAT search for {plant}: {found.Count} compounds loaded into the Phytochemical Library.{Environment.NewLine}{Environment.NewLine}{listed}{suffix}";
    }

    async Task<string> PrepareNamedLigandPipelineAsync(string compound, bool? addHydrogens, double? ph, bool minimize, int steps, string forceField, bool loadToLigands)
    {
        if (string.IsNullOrWhiteSpace(compound)) return "Tell me the ligand name.";
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        string encoded = Uri.EscapeDataString(compound.Trim());
        using var response = await client.GetAsync($"https://pubchem.ncbi.nlm.nih.gov/rest/pug/compound/name/{encoded}/property/CanonicalSMILES,IsomericSMILES/JSON");
        string raw = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) return $"I could not find {compound} on PubChem, so I stopped before changing the Ligands panel.";
        using var doc = JsonDocument.Parse(raw);
        var props = doc.RootElement.GetProperty("PropertyTable").GetProperty("Properties")[0];
        string smiles = props.TryGetProperty("SMILES", out var sm) ? sm.GetString() ?? "" : props.TryGetProperty("ConnectivitySMILES", out var cs) ? cs.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(smiles)) return $"PubChem returned no usable SMILES for {compound}.";

        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            var detected = AppServices.DetectExecutable("obabel.exe");
            if (!string.IsNullOrWhiteSpace(detected)) { Config.OpenBabelPath = detected; try { AppServices.SaveConfig(Config); } catch { } }
        }
        if (!AppServices.Exists(Config.OpenBabelPath)) return "Open Babel is not configured, so I found the SMILES but stopped before generating the ligand files.";

        string safe = SafeName(compound.Trim());
        string runDir = Path.Combine(ConvertFolder(), "Jarvis_" + safe + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(runDir);
        string sdf = Path.Combine(runDir, safe + ".sdf");
        string pdbqt = Path.Combine(runDir, safe + ".pdbqt");
        string ops = " --gen3d";
        if (ph.HasValue) ops += " -p " + ph.Value.ToString("0.0", CultureInfo.InvariantCulture);
        else if (addHydrogens == true) ops += " -h";
        if (minimize) ops += " --minimize --ff " + Q(string.IsNullOrWhiteSpace(forceField) ? "MMFF94" : forceField) + " --steps " + Math.Max(1, steps);
        string smiArg = "-:\"" + smiles.Replace("\"", "\\\"") + "\"";
        var toSdf = await RunProcess(AppServices.Resolve(Config.OpenBabelPath), smiArg + " -O " + Q(sdf) + ops, AppServices.BaseDir);
        if (toSdf.ExitCode != 0 || !File.Exists(sdf) || new FileInfo(sdf).Length == 0)
            return "I found the SMILES, but 3D SDF generation failed: " + (string.IsNullOrWhiteSpace(toSdf.Stderr) ? toSdf.Stdout : toSdf.Stderr).Trim();
        var toPdbqt = await RunProcess(AppServices.Resolve(Config.OpenBabelPath), Q(sdf) + " -o pdbqt -O " + Q(pdbqt), AppServices.BaseDir);
        if (toPdbqt.ExitCode != 0 || !File.Exists(pdbqt) || new FileInfo(pdbqt).Length == 0 || !ValidateMoleculeFile(pdbqt, "ligand").Ok)
            return "3D SDF was created, but PDBQT conversion failed: " + (string.IsNullOrWhiteSpace(toPdbqt.Stderr) ? toPdbqt.Stdout : toPdbqt.Stderr).Trim();
        if (loadToLigands && dockingLigandList != null)
        {
            ShowPage("Molecular Docking");
            if (!dockingLigandList.Items.Cast<object>().Any(x => string.Equals(x?.ToString(), pdbqt, StringComparison.OrdinalIgnoreCase))) dockingLigandList.Items.Add(pdbqt);
            dockingLigandList.ClearSelected();
            int idx = dockingLigandList.Items.Cast<object>().ToList().FindIndex(x => string.Equals(x?.ToString(), pdbqt, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) dockingLigandList.SetSelected(idx, true);
        }
        File.WriteAllText(Path.Combine(runDir, safe + "_jarvis_preparation.log"), $"Compound: {compound}{Environment.NewLine}SMILES: {smiles}{Environment.NewLine}3D SDF: {sdf}{Environment.NewLine}PDBQT: {pdbqt}{Environment.NewLine}Add hydrogens: {addHydrogens}{Environment.NewLine}pH: {(ph.HasValue ? ph.Value.ToString("0.0", CultureInfo.InvariantCulture) : "off")}{Environment.NewLine}Minimize: {minimize}{Environment.NewLine}Steps: {steps}{Environment.NewLine}Force field: {forceField}");
        return $"Prepared {compound} successfully.{Environment.NewLine}SMILES: {smiles}{Environment.NewLine}3D SDF: {sdf}{Environment.NewLine}PDBQT: {pdbqt}{Environment.NewLine}" + (loadToLigands ? "Loaded the verified PDBQT into Molecular Docking → Ligands." : "The verified PDBQT was created but not loaded into the Ligands panel.");
    }

    async Task<string> PrepareNamedLigandPipelinesAsync(string compoundsText, bool? addHydrogens, double? ph, bool minimize, int steps, string forceField, bool loadToLigands)
    {
        if (string.IsNullOrWhiteSpace(compoundsText)) return "Tell me the ligand name(s).";
        var normalized = Regex.Replace(compoundsText.Trim(), @"\s+and\s+", ",", RegexOptions.IgnoreCase);
        var compounds = normalized.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().Trim('"', '\'')).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(25).ToList();
        if (compounds.Count == 0) return "Tell me the ligand name(s).";
        var results = new List<string>();
        foreach (var compound in compounds)
        {
            try
            {
                results.Add(await PrepareNamedLigandPipelineAsync(compound, addHydrogens, ph, minimize, steps, forceField, loadToLigands));
            }
            catch (Exception ex)
            {
                results.Add($"{compound}: preparation failed — {ex.Message}");
            }
        }
        var ok = results.Count(r => r.StartsWith("Prepared ", StringComparison.OrdinalIgnoreCase));
        return $"Prepared {ok} of {compounds.Count} ligand(s) using the same preparation options for the whole batch." + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine + Environment.NewLine, results);
    }

    string ExecuteJarvisModuleCommand(string command, string target)
    {
        string t = (target ?? "").Trim().ToLowerInvariant();
        string cmd = Regex.Replace((command ?? "").Trim().ToLowerInvariant(), @"\s+", " ");

        if (cmd is "scroll up" or "mela scroll pannu")
        {
            if (contentHost.VerticalScroll.Visible) contentHost.VerticalScroll.Value = Math.Max(contentHost.VerticalScroll.Minimum, contentHost.VerticalScroll.Value - Math.Max(1, contentHost.VerticalScroll.LargeChange));
            return "I have scrolled up in the active module.";
        }
        if (cmd is "scroll down" or "keez scroll pannu")
        {
            if (contentHost.VerticalScroll.Visible) contentHost.VerticalScroll.Value = Math.Min(contentHost.VerticalScroll.Maximum, contentHost.VerticalScroll.Value + Math.Max(1, contentHost.VerticalScroll.LargeChange));
            return "I have scrolled down in the active module.";
        }

        string module = pageTitle.Text ?? "";
        bool lig = module.Contains("ligand", StringComparison.OrdinalIgnoreCase);
        bool rec = module.Contains("receptor", StringComparison.OrdinalIgnoreCase);
        if (cmd is "clear all" or "clearall")
        {
            if (lig && dockingLigandList != null) { dockingLigandList.Items.Clear(); return "I have cleared all ligands."; }
            if (rec && dockingReceptorList != null) { dockingReceptorList.Items.Clear(); receptorGrids.Clear(); return "I have cleared all receptors."; }
        }
        if (cmd == "clear")
        {
            if (lig && dockingLigandList != null) { var idx=dockingLigandList.SelectedIndices.Cast<int>().OrderByDescending(i=>i).ToList(); foreach(var i in idx) dockingLigandList.Items.RemoveAt(i); return idx.Count>0 ? $"I have cleared {idx.Count} selected ligand(s)." : "No ligand was selected to clear."; }
            if (rec && dockingReceptorList != null) { var idx=dockingReceptorList.SelectedIndices.Cast<int>().OrderByDescending(i=>i).ToList(); foreach(var i in idx) { receptorGrids.Remove(dockingReceptorList.Items[i]?.ToString() ?? ""); dockingReceptorList.Items.RemoveAt(i); } return idx.Count>0 ? $"I have cleared {idx.Count} selected receptor(s)." : "No receptor was selected to clear."; }
        }
        if (cmd is "save" or "save ligands")
        {
            if (lig && dockingLigandList != null) { SaveLigandPanel(dockingLigandList); return "I have saved the Ligands panel."; }
            if (rec && dockingReceptorList != null) { SaveSelectedReceptors(dockingReceptorList); return "I have saved the Receptors panel."; }
        }
        if (cmd.Contains("open folder") || cmd.Contains("folder open") || cmd == "folder")
        {
            if (lig) { ShowPage("Molecular Docking"); OpenFolder(LigandsFolder()); return "I have opened the Ligands folder."; }
            if (rec) { ShowPage("Molecular Docking"); OpenFolder(ReceptorsFolder()); return "I have opened the Receptor folder."; }
            if (module.Contains("converter", StringComparison.OrdinalIgnoreCase)) { ShowPage("Molecule Converter"); OpenFolder(ConvertFolder()); return "I have opened the Molecule Converter folder."; }
        }
        return $"I understood the command, but there is no existing {module} action matching '{command}'.";
    }

    string? GetActiveReceptorForJarvis()
    {
        if (dockingReceptorList?.SelectedItem is string selected && File.Exists(selected)) return selected;
        return dockingReceptorList?.Items.Cast<object>().Select(x => x?.ToString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x) && File.Exists(x));
    }

    string GetGridStateForJarvis()
    {
        string? receptor = GetActiveReceptorForJarvis();
        if (string.IsNullOrWhiteSpace(receptor)) return "No receptor is selected. Load a receptor first.";
        SyncReceptorGrids(dockingReceptorList!);
        var g = receptorGrids[receptor];
        return $"Current grid for {Path.GetFileName(receptor)}: center X {g.CenterX:0.00}, Y {g.CenterY:0.00}, Z {g.CenterZ:0.00} angstroms; size X {g.SizeX:0.00}, Y {g.SizeY:0.00}, Z {g.SizeZ:0.00} angstroms.";
    }

    void ChangeGridCenterForJarvis(double x, double y, double z, bool relative)
    {
        string? receptor = GetActiveReceptorForJarvis();
        if (string.IsNullOrWhiteSpace(receptor)) throw new InvalidOperationException("Select or load a receptor before changing the grid.");
        SyncReceptorGrids(dockingReceptorList!);
        var g = receptorGrids[receptor];
        if (relative) { g.CenterX += (decimal)x; g.CenterY += (decimal)y; g.CenterZ += (decimal)z; }
        else { g.CenterX = (decimal)x; g.CenterY = (decimal)y; g.CenterZ = (decimal)z; }
        receptorGrids[receptor] = g;
    }

    void ChangeGridSizeForJarvis(double x, double y, double z, bool relative)
    {
        string? receptor = GetActiveReceptorForJarvis();
        if (string.IsNullOrWhiteSpace(receptor)) throw new InvalidOperationException("Select or load a receptor before changing the grid.");
        SyncReceptorGrids(dockingReceptorList!);
        var g = receptorGrids[receptor];
        if (relative) { g.SizeX = Math.Max(1, g.SizeX + (decimal)x); g.SizeY = Math.Max(1, g.SizeY + (decimal)y); g.SizeZ = Math.Max(1, g.SizeZ + (decimal)z); }
        else { g.SizeX = Math.Max(1, (decimal)x); g.SizeY = Math.Max(1, (decimal)y); g.SizeZ = Math.Max(1, (decimal)z); }
        receptorGrids[receptor] = g;
    }

    void SaveSelectedReceptors(ListBox recList)
    {
        if (recList.Items.Count == 0)
        {
            MessageBox.Show("Select at least one receptor first.", "Save Receptor", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        int saved = 0;
        var errors = new List<string>();
        foreach (string source in recList.SelectedItems.Cast<string>().ToList())
        {
            try
            {
                var check = ValidateMoleculeFile(source, "receptor");
                if (!check.Ok)
                {
                    errors.Add($"{Path.GetFileName(source)} — {check.Message}");
                    continue;
                }
                string savedPath = CopyIntoProjectFolder(source, ReceptorsFolder());
                if (!recList.Items.Contains(savedPath)) recList.Items.Add(savedPath);
                saved++;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(source)} — {ex.Message}");
            }
        }

        if (saved == 0 && recList.SelectedItems.Count == 0)
        {
            MessageBox.Show("Select the receptor file(s) in the list, then click SAVE RECEPTOR.", "Save Receptor", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string message = $"Saved {saved} receptor file(s) in:\n{ReceptorsFolder()}";
        if (errors.Count > 0) message += "\n\nProblems:\n" + string.Join("\n", errors.Take(8));
        MessageBox.Show(message, "ELB DockTool — Save Receptor", MessageBoxButtons.OK, errors.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    void SyncReceptorGrids(ListBox recList)
    {
        foreach (string receptor in recList.Items)
            if (!receptorGrids.ContainsKey(receptor)) receptorGrids[receptor] = new GridSpec();
        var active = new HashSet<string>(recList.Items.Cast<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var key in receptorGrids.Keys.Where(k => !active.Contains(k)).ToList()) receptorGrids.Remove(key);
    }

    void EditReceptorGrids(ListBox recList)
    {
        if (recList.Items.Count == 0) { MessageBox.Show("Select at least one receptor first.", "Grid Settings", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        if (activeGridSettingsForm != null && !activeGridSettingsForm.IsDisposed)
        {
            activeGridSettingsForm.BringToFront();
            activeGridSettingsForm.Activate();
            return;
        }

        SyncReceptorGrids(recList);
        var f = new Form { Text = "Per-Receptor Docking Grid", StartPosition = FormStartPosition.CenterParent, Size = new Size(980, 560), MinimumSize = new Size(900, 500), BackColor = Bg, ForeColor = TextColor, Font = new Font("Segoe UI", 9.5F), ShowInTaskbar = false };
        activeGridSettingsForm = f;
        f.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(activeGridSettingsForm, f)) activeGridSettingsForm = null;
            // Keep JARVIS pinned above the modeless 3D Grid Viewer when that
            // viewer is still open. The old code disabled the overlay as soon as
            // Grid Settings closed, leaving the WebView2 window able to cover JARVIS.
            try
            {
                if (activeGrid3DViewer == null || activeGrid3DViewer.IsDisposed)
                    jarvis?.SetSecondaryToolOverlay(false);
            }
            catch { }
        };
        var grid = new DataGridView { Location = new Point(22, 52), Size = new Size(914, 360), BackgroundColor = Color.White, ForeColor = TextColor, GridColor = Border, BorderStyle = BorderStyle.FixedSingle, AllowUserToAddRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect, EnableHeadersVisualStyles = false, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal, MultiSelect = false };
        grid.DefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.White, ForeColor = TextColor, SelectionBackColor = Color.FromArgb(58, 30, 100), SelectionForeColor = Color.Black, Font = new Font("Segoe UI", 9.5F), Alignment = DataGridViewContentAlignment.MiddleLeft };
        grid.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(245, 246, 249), ForeColor = TextColor, SelectionBackColor = Color.FromArgb(220, 205, 245), SelectionForeColor = Color.Black };
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(232, 234, 240), ForeColor = TextColor, SelectionBackColor = Color.FromArgb(232, 234, 240), SelectionForeColor = TextColor, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold) };

        grid.Columns.Add("Receptor", "Receptor");
        grid.Columns.Add("Center X", "Center X");
        grid.Columns.Add("Center Y", "Center Y");
        grid.Columns.Add("Center Z", "Center Z");
        grid.Columns.Add("Size X", "Size X");
        grid.Columns.Add("Size Y", "Size Y");
        grid.Columns.Add("Size Z", "Size Z");
        var viewColumn = new DataGridViewButtonColumn { Name = "View3D", HeaderText = "3D", Text = "👁", UseColumnTextForButtonValue = true, Width = 58, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, FlatStyle = FlatStyle.Flat };
        grid.Columns.Add(viewColumn);

        foreach (string receptor in recList.Items)
        {
            if (!receptorGrids.TryGetValue(receptor, out var g))
            {
                g = new GridSpec();
                receptorGrids[receptor] = g;
            }
            grid.Rows.Add(Path.GetFileName(receptor), g.CenterX, g.CenterY, g.CenterZ, g.SizeX, g.SizeY, g.SizeZ);
        }

        grid.CellContentClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != grid.Columns["View3D"].Index) return;
            try
            {
                string receptor = recList.Items[e.RowIndex]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(receptor) || !File.Exists(receptor))
                {
                    MessageBox.Show("The selected receptor file could not be found. Reload/save the receptor and try again.", "3D Grid Viewer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                var g = ReadGridFromRow(grid.Rows[e.RowIndex]);

                // The 3D grid viewer is MODELLESS. ShowDialog() used to disable the
                // JARVIS assistant and make the whole app feel locked. Keep the viewer
                // alive until it closes, then commit the edited GridSpec.
                activeGrid3DViewer?.Close();
                activeGrid3DViewer = new Grid3DViewerForm(receptor, g, Bg, PanelBg, Panel2, Border, Purple, TextColor, Muted);
                var senderViewer = activeGrid3DViewer;
                senderViewer.FormClosed += (_, _) =>
                {
                    if (ReferenceEquals(activeGrid3DViewer, senderViewer))
                        activeGrid3DViewer = null;
                    receptorGrids[receptor] = g;
                    try
                    {
                        if (activeGridSettingsForm == null || activeGridSettingsForm.IsDisposed)
                            jarvis?.SetSecondaryToolOverlay(false);
                    }
                    catch { }
                    if (e.RowIndex >= 0 && e.RowIndex < grid.Rows.Count)
                    {
                        grid.Rows[e.RowIndex].Cells[1].Value = g.CenterX.ToString("0.00", CultureInfo.InvariantCulture);
                        grid.Rows[e.RowIndex].Cells[2].Value = g.CenterY.ToString("0.00", CultureInfo.InvariantCulture);
                        grid.Rows[e.RowIndex].Cells[3].Value = g.CenterZ.ToString("0.00", CultureInfo.InvariantCulture);
                        grid.Rows[e.RowIndex].Cells[4].Value = g.SizeX.ToString("0.00", CultureInfo.InvariantCulture);
                        grid.Rows[e.RowIndex].Cells[5].Value = g.SizeY.ToString("0.00", CultureInfo.InvariantCulture);
                        grid.Rows[e.RowIndex].Cells[6].Value = g.SizeZ.ToString("0.00", CultureInfo.InvariantCulture);
                    }
                };
                senderViewer.Show(this);
                senderViewer.BringToFront();
                try { jarvis?.SetSecondaryToolOverlay(true); } catch { }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Unable to open the 3D view. " + ex.Message, "3D Grid Viewer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };

        f.Controls.Add(grid);
        var save = MakeButton("SAVE GRID SETTINGS", 190, 42, Purple, Color.White); save.Location = new Point(22, 430); save.Click += (_, _) =>
        {
            try
            {
                int rowCount = Math.Min(recList.Items.Count, grid.Rows.Count);
                for (int i = 0; i < rowCount; i++)
                {
                    string receptor = recList.Items[i]?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(receptor)) continue;
                    receptorGrids[receptor] = ReadGridFromRow(grid.Rows[i]);
                }
                f.Close();
            }
            catch (Exception ex) { MessageBox.Show("Invalid grid value. " + ex.Message, "Grid Settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        var cancel = MakeButton("CANCEL", 100, 42, Panel2, TextColor); cancel.Location = new Point(224, 430); cancel.Click += (_, _) => f.Close(); f.Controls.Add(save); f.Controls.Add(cancel);
        // MODELLESS: JARVIS and the main ELB window remain interactive.
        f.Show(this);
        f.BringToFront();
        try { jarvis?.SetSecondaryToolOverlay(true); } catch { }
    }

    GridSpec ReadGridFromRow(DataGridViewRow row)
    {
        var g = new GridSpec
        {
            CenterX = decimal.Parse(row.Cells[1].Value?.ToString() ?? "0", CultureInfo.InvariantCulture),
            CenterY = decimal.Parse(row.Cells[2].Value?.ToString() ?? "0", CultureInfo.InvariantCulture),
            CenterZ = decimal.Parse(row.Cells[3].Value?.ToString() ?? "0", CultureInfo.InvariantCulture),
            SizeX = decimal.Parse(row.Cells[4].Value?.ToString() ?? "20", CultureInfo.InvariantCulture),
            SizeY = decimal.Parse(row.Cells[5].Value?.ToString() ?? "20", CultureInfo.InvariantCulture),
            SizeZ = decimal.Parse(row.Cells[6].Value?.ToString() ?? "20", CultureInfo.InvariantCulture)
        };
        if (g.SizeX <= 0 || g.SizeY <= 0 || g.SizeZ <= 0) throw new Exception("Grid sizes must be greater than zero.");
        return g;
    }

    NumericUpDown Num(decimal v) => new() { Value = v, Minimum = -10000, Maximum = 10000, DecimalPlaces = 2, Increment = 0.5M, Width = 120, Height = 30, BackColor = Color.White, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 10F) };
    void AddNum(TableLayoutPanel g, string label, NumericUpDown n, int col, int row) { var f = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Color.Transparent }; f.Controls.Add(MutedLabel(label)); f.Controls.Add(n); g.Controls.Add(f, col, row); }

    async Task AutoConvertLigands(ListBox list)
    {
        // Convert the ligand files already selected in the ligand list.
        // All generated files are kept inside the tool's convert folder.
        if (list.Items.Count == 0)
        {
            MessageBox.Show(
                "Select one or more ligand files first, then click DIRECT CONVERT PDBQT.",
                "ELB DockTool — Direct Convert",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        var inputsForRun = list.Items.Cast<object>()
            .Select(x => x?.ToString())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Cast<string>()
            .ToList();

        string conversionBase = ConversionBaseFolderForInputs(inputsForRun);
        string? runDir = CreateConversionRunFolder("AutoConvert", conversionBase);
        if (runDir == null) return;

        var result = await ConvertLigandListToPdbqt(list, runDir, copyExistingPdbqt: true);
        string summary = $"Converted: {result.Converted}\nAlready PDBQT: {result.AlreadyPdbqt}\nFailed: {result.Failed}" +
                         $"\n\nSaved in:\n{runDir}";
        if (result.Problems.Count > 0)
            summary += "\n\nProblems:\n" + string.Join("\n", result.Problems.Take(8));

        MessageBox.Show(
            summary,
            "ELB DockTool — Direct Convert",
            MessageBoxButtons.OK,
            result.Failed == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    string? CreateConversionRunFolder(string stage, string? baseFolder = null)
    {
        string root = Path.Combine(baseFolder ?? ConvertFolder(), stage + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        try
        {
            Directory.CreateDirectory(root);
            return root;
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not create the convert folder:\n\n" + ex.Message,
                "ELB DockTool — Convert", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }
    }

    async Task<(int Converted, int AlreadyPdbqt, int Failed, List<string> Problems)> ConvertLigandListToPdbqt(
        ListBox list, string outputDir, bool copyExistingPdbqt, CancellationToken token = default)
    {
        int converted = 0, alreadyPdbqt = 0, failed = 0;
        var problems = new List<string>();
        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            var detected = AppServices.DetectExecutable("obabel.exe");
            if (!string.IsNullOrWhiteSpace(detected))
            {
                Config.OpenBabelPath = detected;
                try { AppServices.SaveConfig(Config); } catch { }
            }
        }

        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            MessageBox.Show(
                "Open Babel (obabel.exe) was not found. Install Open Babel or set its path in Settings, then try again.",
                "ELB DockTool — Open Babel",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return (0, 0, list.Items.Count, new List<string> { "Open Babel was not found." });
        }

        var inputs = list.Items.Cast<object>()
            .Select(x => x?.ToString())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Cast<string>()
            .ToList();

        foreach (var input in inputs)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(input))
                {
                    failed++;
                    problems.Add($"{Path.GetFileName(input)} — file does not exist.");
                    continue;
                }

                string ext = Path.GetExtension(input);
                string name = SafeName(Path.GetFileNameWithoutExtension(input));
                string outFile = Path.Combine(outputDir, name + "_converted.pdbqt");

                if (string.Equals(ext, ".pdbqt", StringComparison.OrdinalIgnoreCase))
                {
                    var check = ValidateMoleculeFile(input, "ligand");
                    if (!check.Ok)
                    {
                        failed++;
                        problems.Add($"{Path.GetFileName(input)} — {check.Message}");
                        continue;
                    }

                    if (copyExistingPdbqt)
                    {
                        File.Copy(input, outFile, true);
                        replacements[input] = outFile;
                    }
                    else
                    {
                        replacements[input] = input;
                    }

                    alreadyPdbqt++;
                    continue;
                }

                // Use an explicit input format and a short temporary output path.
                // Open Babel can report "Cannot write to ... 0 molecules converted"
                // when a nested/long destination path is rejected. Writing to a
                // short temp file first avoids that Windows path/permission edge case;
                // the finished PDBQT is then copied into the requested run folder.
                string inputFormat = ext.TrimStart('.');
                string tempOut = Path.Combine(Path.GetTempPath(), "ELB_DockTool_" + Guid.NewGuid().ToString("N") + ".pdbqt");
                (int ExitCode, string Stdout, string Stderr) r = (-1, "", "");
                try
                {
                    r = await RunProcess(
                        AppServices.Resolve(Config.OpenBabelPath),
                        $"-i {inputFormat} {Q(input)} -o pdbqt -O {Q(tempOut)}",
                        AppServices.BaseDir,
                        token);

                    if (r.ExitCode == 0 && File.Exists(tempOut) && new FileInfo(tempOut).Length > 0)
                    {
                        Directory.CreateDirectory(outputDir);
                        File.Copy(tempOut, outFile, true);
                    }
                }
                finally
                {
                    try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                }

                var checkOut = File.Exists(outFile)
                    ? ValidateMoleculeFile(outFile, "ligand")
                    : (Ok: false, Message: "no valid PDBQT output was created");

                if (r.ExitCode == 0 && checkOut.Ok)
                {
                    replacements[input] = outFile;
                    converted++;
                }
                else
                {
                    failed++;
                    string detail = string.IsNullOrWhiteSpace(r.Stderr) ? r.Stdout : r.Stderr;
                    if (string.IsNullOrWhiteSpace(detail)) detail = checkOut.Message;
                    problems.Add($"{Path.GetFileName(input)} — {detail.Trim()}");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                problems.Add($"{Path.GetFileName(input)} — {ex.Message}");
            }
        }

        // Replace the selected source paths with the generated PDBQT paths.
        foreach (var pair in replacements)
        {
            int index = list.Items.IndexOf(pair.Key);
            if (index >= 0) list.Items[index] = pair.Value;
        }

        return (converted, alreadyPdbqt, failed, problems);
    }

    async Task<bool> EnsureLigandsPdbqt(ListBox list, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        bool allPdbqt = list.Items.Cast<string>().All(p =>
            string.Equals(Path.GetExtension(p), ".pdbqt", StringComparison.OrdinalIgnoreCase));

        if (allPdbqt)
            return true;

        var inputsForRun = list.Items.Cast<object>()
            .Select(x => x?.ToString())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Cast<string>()
            .ToList();

        string conversionBase = ConversionBaseFolderForInputs(inputsForRun);
        string? runDir = CreateConversionRunFolder("AutoConvert", conversionBase);
        if (runDir == null) return false;

        var result = await ConvertLigandListToPdbqt(list, runDir, copyExistingPdbqt: true, token: token);
        token.ThrowIfCancellationRequested();
        if (result.Failed > 0)
        {
            MessageBox.Show(
                $"AutoDock preparation could not convert all ligands.\n\n" +
                $"Converted: {result.Converted}\nAlready PDBQT: {result.AlreadyPdbqt}\nFailed: {result.Failed}\n\n" +
                string.Join("\n", result.Problems.Take(8)),
                "ELB DockTool — Ligand Preparation",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return false;
        }

        return list.Items.Cast<string>().All(p =>
            string.Equals(Path.GetExtension(p), ".pdbqt", StringComparison.OrdinalIgnoreCase));
    }

    async Task EnergyMinimizeLigands(ListBox list)
    {
        if (list.Items.Count == 0)
        {
            MessageBox.Show(
                "Select one or more ligand files first.",
                "ELB DockTool — Energy Minimization",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        using var f = new Form
        {
            Text = "ELB DockTool — Energy Minimization",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(540, 555),
            MinimumSize = new Size(540, 555),
            BackColor = Bg,
            ForeColor = TextColor,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false
        };

        var title = new Label
        {
            Text = "ENERGY MINIMIZATION",
            AutoSize = true,
            ForeColor = Purple,
            Font = new Font("Segoe UI", 16, FontStyle.Bold),
            Location = new Point(24, 20)
        };

        var ffLabel = L("FORCE FIELD", 24, 65);
        var ff = new ComboBox
        {
            Location = new Point(24, 88),
            Width = 220,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Color.White,
            ForeColor = TextColor
        };
        ff.Items.AddRange(new object[] { "MMFF94", "MMFF94s", "UFF", "GAFF", "Ghemical" });
        ff.SelectedIndex = 0;

        var stepsLabel = L("MAX STEPS", 275, 65);
        var steps = new NumericUpDown
        {
            Location = new Point(275, 88),
            Width = 150,
            Minimum = 1,
            Maximum = 1000000,
            Value = 2500,
            Increment = 100,
            DecimalPlaces = 0,
            BackColor = Color.White,
            ForeColor = TextColor
        };

        var algoLabel = L("ALGORITHM", 24, 138);
        var algo = new ComboBox
        {
            Location = new Point(24, 161),
            Width = 220,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Color.White,
            ForeColor = TextColor
        };
        algo.Items.AddRange(new object[] { "Conjugate Gradient", "Steepest Descent" });
        algo.SelectedIndex = 0;

        var addHydrogens = new CheckBox
        {
            Text = "Add hydrogens",
            AutoSize = true,
            Location = new Point(24, 202),
            ForeColor = TextColor,
            BackColor = Color.Transparent,
            Checked = true
        };

        var gasteiger = new CheckBox
        {
            Text = "Gasteiger charges",
            AutoSize = true,
            Location = new Point(170, 202),
            ForeColor = TextColor,
            BackColor = Color.Transparent,
            Checked = false
        };

        var generate3D = new CheckBox
        {
            Text = "Generate 3D",
            AutoSize = true,
            Location = new Point(340, 202),
            ForeColor = TextColor,
            BackColor = Color.Transparent,
            Checked = false
        };

        var autoConvert = new CheckBox
        {
            Text = "AUTO-CONVERT MINIMIZED → PDBQT",
            AutoSize = true,
            Location = new Point(24, 240),
            ForeColor = TextColor,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Checked = false
        };

        var autoConvertHint = new Label
        {
            Text = "OFF = keep minimized files in their original format.  ON = also create PDBQT in this minimization run.",
            AutoSize = true,
            Location = new Point(24, 263),
            ForeColor = Muted,
            Font = new Font("Segoe UI", 8.5F)
        };

        var minimize = MakeButton("MINIMIZE", 145, 44, Purple, Color.White);
        minimize.Location = new Point(24, 298);

        var cancel = MakeButton("CANCEL", 100, 44, Panel2, TextColor);
        cancel.Location = new Point(185, 298);

        f.Controls.AddRange(new Control[] { title, ffLabel, ff, stepsLabel, steps, algoLabel, algo,
            addHydrogens, gasteiger, generate3D, autoConvert, autoConvertHint, minimize, cancel });

        cancel.Click += (_, _) => f.Close();
        minimize.Click += async (_, _) =>
        {
            minimize.Enabled = false;
            cancel.Enabled = false;

            try
            {
                string? runDir = CreateMinimizationRunFolder(
                    "EnergyMinimization_" + SafeName(ff.Text) + "_" + Decimal.ToInt32(steps.Value));
                if (runDir == null) return;

                int done = 0, failed = 0;
                var problems = new List<string>();
                var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                int stepValue = Decimal.ToInt32(steps.Value);
                string ffValue = ff.Text;
                string algorithmArg = algo.SelectedIndex == 1 ? " --sd" : "";

                foreach (string input in list.Items.Cast<string>().ToList())
                {
                    string name = SafeName(Path.GetFileNameWithoutExtension(input));
                    string originalExt = Path.GetExtension(input).ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(originalExt))
                        originalExt = ".sdf";

                    string outFile = Path.Combine(
                        runDir,
                        name + "_minimized_" + SafeName(ffValue) + "_" + stepValue + originalExt);

                    string intermediate = Path.Combine(runDir, name + "_minimize_input.sdf");
                    string prepared = Path.Combine(runDir, name + "_minimize_prepared.sdf");
                    string minSdf = Path.Combine(runDir, name + "_minimized_work.sdf");

                    (int ExitCode, string Stdout, string Stderr) r;
                    bool ok = false;

                    try
                    {
                        // Never convert the active ligand list to PDBQT here.
                        // Open Babel uses SDF only as an internal working format,
                        // then writes the minimized structure back to the original
                        // input extension.
                        var toSdf = await RunProcess(
                            AppServices.Resolve(Config.OpenBabelPath),
                            $"{Q(input)} -O {Q(intermediate)}",
                            AppServices.BaseDir);
                        r = toSdf;

                        if (toSdf.ExitCode == 0 && File.Exists(intermediate) && new FileInfo(intermediate).Length > 0)
                        {
                            // Optional ligand-preparation operations are applied before
                            // minimization. They are deliberately independent checkboxes.
                            // The defaults preserve the previous behavior: add hydrogens ON,
                            // Gasteiger charges OFF, generate 3D OFF.
                            string prepOps = "";
                            if (addHydrogens.Checked) prepOps += " -h";
                            if (generate3D.Checked) prepOps += " --gen3d";
                            if (gasteiger.Checked) prepOps += " --partialcharge gasteiger";

                            string minInput = intermediate;
                            if (!string.IsNullOrWhiteSpace(prepOps))
                            {
                                var prep = await RunProcess(
                                    AppServices.Resolve(Config.OpenBabelPath),
                                    $"{Q(intermediate)} -O {Q(prepared)}{prepOps}",
                                    AppServices.BaseDir);

                                if (prep.ExitCode == 0 && File.Exists(prepared) && new FileInfo(prepared).Length > 0)
                                    minInput = prepared;
                                else
                                    r = prep;
                            }

                            var min = await RunProcess(
                                AppServices.Resolve(Config.OpenBabelPath),
                                $"{Q(minInput)} -O {Q(minSdf)} --minimize --ff {Q(ffValue)} --steps {stepValue}{algorithmArg}",
                                AppServices.BaseDir);
                            r = min;

                            if (min.ExitCode == 0 && File.Exists(minSdf) && new FileInfo(minSdf).Length > 0)
                            {
                                var back = await RunProcess(
                                    AppServices.Resolve(Config.OpenBabelPath),
                                    $"{Q(minSdf)} -O {Q(outFile)}",
                                    AppServices.BaseDir);
                                r = back;

                                ok = back.ExitCode == 0 &&
                                     File.Exists(outFile) &&
                                     new FileInfo(outFile).Length > 0 &&
                                     ValidateMoleculeFile(outFile, "ligand").Ok;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        r = (-1, "", ex.Message);
                    }

                    try
                    {
                        string logText =
                            $"ELB DockTool — Energy Minimization{Environment.NewLine}" +
                            $"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
                            $"Input: {input}{Environment.NewLine}" +
                            $"Original format: {originalExt}{Environment.NewLine}" +
                            $"Force field: {ffValue}{Environment.NewLine}" +
                            $"Steps: {stepValue}{Environment.NewLine}" +
                            $"Algorithm: {(algo.SelectedIndex == 1 ? "Steepest Descent" : "Conjugate Gradient")}{Environment.NewLine}" +
                            $"Add hydrogens: {addHydrogens.Checked}{Environment.NewLine}" +
                            $"Gasteiger charges: {gasteiger.Checked}{Environment.NewLine}" +
                            $"Generate 3D: {generate3D.Checked}{Environment.NewLine}" +
                            $"Output: {outFile}{Environment.NewLine}" +
                            $"Exit code: {r.ExitCode}{Environment.NewLine}{Environment.NewLine}" +
                            "----- STDOUT -----" + Environment.NewLine + r.Stdout + Environment.NewLine +
                            "----- STDERR -----" + Environment.NewLine + r.Stderr + Environment.NewLine;
                        File.WriteAllText(Path.Combine(runDir, name + "_minimization.log"), logText);
                    }
                    catch { }

                    if (ok)
                    {
                        replacements[input] = outFile;
                        done++;
                    }
                    else
                    {
                        failed++;
                        string detail = string.IsNullOrWhiteSpace(r.Stderr) ? r.Stdout : r.Stderr;
                        if (string.IsNullOrWhiteSpace(detail))
                            detail = "Open Babel did not create a valid minimized structure in the original format.";
                        problems.Add($"{Path.GetFileName(input)} — {detail.Trim()}");
                    }
                }

                // The minimized structures become the active ligand inputs first.
                // IMPORTANT: minimization itself never changes them to PDBQT.
                foreach (var pair in replacements)
                {
                    int index = list.Items.IndexOf(pair.Key);
                    if (index >= 0) list.Items[index] = pair.Value;
                }

                int autoConverted = 0;
                int autoConvertFailed = 0;
                var autoConvertProblems = new List<string>();

                // Optional one-click conversion. It is deliberately nested inside
                // this minimization run so the provenance is obvious.
                // IMPORTANT: this PDBQT conversion intentionally does NOT add
                // --partialcharge gasteiger again. If Gasteiger was selected above,
                // it was already applied to the minimized SDF before minimization.
                // ligands\minimized\<run>\convert\AutoConvert_<time>
                if (autoConvert.Checked && replacements.Count > 0)
                {
                    using var minimizedList = new ListBox();
                    foreach (var minimizedPath in replacements.Values)
                        minimizedList.Items.Add(minimizedPath);

                    string nestedConvertBase = Path.Combine(runDir, "convert");
                    string? nestedRunDir = CreateConversionRunFolder("AutoConvert", nestedConvertBase);
                    if (nestedRunDir != null)
                    {
                        var convertedResult = await ConvertLigandListToPdbqt(
                            minimizedList, nestedRunDir, copyExistingPdbqt: true);

                        autoConverted = convertedResult.Converted + convertedResult.AlreadyPdbqt;
                        autoConvertFailed = convertedResult.Failed;
                        autoConvertProblems.AddRange(convertedResult.Problems);

                        // Replace only the minimized paths that successfully became PDBQT.
                        foreach (string originalMinimized in replacements.Values.ToList())
                        {
                            int pos = minimizedList.Items.IndexOf(originalMinimized);
                            if (pos >= 0)
                            {
                                string pdbqt = minimizedList.Items[pos]?.ToString() ?? "";
                                if (string.Equals(Path.GetExtension(pdbqt), ".pdbqt", StringComparison.OrdinalIgnoreCase))
                                {
                                    int index = list.Items.IndexOf(originalMinimized);
                                    if (index >= 0) list.Items[index] = pdbqt;
                                }
                            }
                        }
                    }
                }

                string message =
                    $"Minimized: {done}\nFailed: {failed}\n\n" +
                    $"Force field: {ffValue}\nSteps: {stepValue}\n" +
                    $"Add hydrogens: {addHydrogens.Checked}\n" +
                    $"Gasteiger charges: {gasteiger.Checked}\n" +
                    $"Generate 3D: {generate3D.Checked}\n\n" +
                    $"Minimized structures saved in:\n{runDir}\n\n";

                if (autoConvert.Checked)
                {
                    message += $"Auto-converted to PDBQT: {autoConverted}\n" +
                               $"Auto-convert failed: {autoConvertFailed}\n\n" +
                               "PDBQT files are saved inside the convert folder of this minimization run.";
                    if (autoConvertProblems.Count > 0)
                        message += "\n\nConversion problems:\n" + string.Join("\n", autoConvertProblems.Take(8));
                }
                else
                {
                    message += "PDBQT conversion was NOT performed. The minimized structures remain in their original formats. " +
                               "Use AUTO-CONVERT later when you are ready for docking.";
                }

                if (problems.Count > 0)
                    message += "\n\nMinimization problems:\n" + string.Join("\n", problems.Take(8));

                MessageBox.Show(
                    message,
                    "ELB DockTool — Energy Minimization",
                    MessageBoxButtons.OK,
                    failed == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);

                if (done > 0)
                    f.DialogResult = DialogResult.OK;
            }
            finally
            {
                minimize.Enabled = true;
                cancel.Enabled = true;
            }
        };

        f.ShowDialog(this);
    }

    string? CreateMinimizationRunFolder(string stage)
    {
        string root = Path.Combine(LigandsFolder(), "minimized", stage + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        try
        {
            Directory.CreateDirectory(root);
            return root;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Could not create the minimization folder:\n\n" + ex.Message,
                "ELB DockTool — Energy Minimization",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return null;
        }
    }

    void SaveLigandPanel(ListBox list)
    {
        if (list.Items.Count == 0)
        {
            MessageBox.Show("There are no ligands in the panel to save.", "ELB DockTool — Save Ligands", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            string folder = LigandsFolder();
            string manifest = Path.Combine(folder, "ligands_panel.saved.txt");
            var savedLines = new List<string>();
            var errors = new List<string>();

            for (int i = 0; i < list.Items.Count; i++)
            {
                string source = list.Items[i]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(source)) continue;

                try
                {
                    if (!File.Exists(source))
                    {
                        errors.Add($"{Path.GetFileName(source)} — file not found");
                        continue;
                    }

                    // Files already inside the project ligands folder are persistent.
                    // External files are copied into the project folder so LOAD SAVED
                    // can restore the panel even after the original source is moved.
                    string fullSource = Path.GetFullPath(source);
                    string fullLigands = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    string persistent = fullSource.StartsWith(fullLigands, StringComparison.OrdinalIgnoreCase)
                        ? fullSource
                        : CopyIntoProjectFolder(fullSource, folder);

                    bool selected = list.SelectedIndices.Contains(i);
                    savedLines.Add((selected ? "1" : "0") + "\t" + persistent);
                }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(source)} — {ex.Message}");
                }
            }

            File.WriteAllLines(manifest, savedLines, Encoding.UTF8);

            string message = $"Saved {savedLines.Count} ligand(s) and the current Ligands panel state.\n\n{manifest}";
            if (errors.Count > 0) message += "\n\nProblems:\n" + string.Join("\n", errors.Take(8));
            MessageBox.Show(message, "ELB DockTool — Save Ligands", MessageBoxButtons.OK,
                errors.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "ELB DockTool — Save Ligands", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void LoadSavedLigandPanel(ListBox list)
    {
        string folder = LigandsFolder();
        string manifest = Path.Combine(folder, "ligands_panel.saved.txt");

        if (!File.Exists(manifest))
        {
            // Backward-compatible fallback: load saved PDBQT files from the main ligands folder.
            AddStoredFiles(list, folder, "ligand");
            return;
        }

        int added = 0;
        int missing = 0;
        foreach (string raw in File.ReadAllLines(manifest, Encoding.UTF8))
        {
            string line = raw.TrimEnd();
            if (string.IsNullOrWhiteSpace(line)) continue;

            bool selected = false;
            string file = line;
            int tab = line.IndexOf('\t');
            if (tab > 0 && (line[0] == '0' || line[0] == '1'))
            {
                selected = line[0] == '1';
                file = line[(tab + 1)..].Trim();
            }

            if (!File.Exists(file)) { missing++; continue; }
            if (!ValidateMoleculeFile(file, "ligand").Ok) continue;

            int existingIndex = list.Items.Cast<string>().ToList().FindIndex(x =>
                string.Equals(x, file, StringComparison.OrdinalIgnoreCase));

            if (existingIndex < 0)
            {
                list.Items.Add(file);
                existingIndex = list.Items.Count - 1;
                added++;
            }

            if (selected && existingIndex >= 0)
                list.SetSelected(existingIndex, true);
        }

        MessageBox.Show(
            $"Loaded {added} saved ligand(s) and restored the saved selection." + (missing > 0 ? $"\nMissing files: {missing}" : ""),
            "ELB DockTool — Load Saved", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    void SelectFiles(ListBox list, string filter)
    {
        using var d = new OpenFileDialog { Multiselect = true, Filter = filter };
        if (d.ShowDialog() == DialogResult.OK) foreach (var f in d.FileNames) if (!list.Items.Contains(f)) list.Items.Add(f);
    }

    void SelectValidatedFiles(ListBox list, string role, string filter)
    {
        using var d = new OpenFileDialog { Multiselect = true, Filter = filter };
        if (d.ShowDialog() != DialogResult.OK) return;

        var accepted = new List<string>();
        var rejected = new List<string>();

        foreach (var file in d.FileNames)
        {
            var check = ValidateMoleculeFile(file, role);
            if (check.Ok)
            {
                string stored = role.Equals("receptor", StringComparison.OrdinalIgnoreCase)
                    ? CopyIntoProjectFolder(file, ReceptorsFolder())
                    : CopyIntoProjectFolder(file, LigandsFolder());

                if (!list.Items.Contains(stored))
                {
                    list.Items.Add(stored);
                    accepted.Add(Path.GetFileName(stored));
                }
            }
            else
            {
                rejected.Add($"• {Path.GetFileName(file)} — {check.Message}");
            }
        }

        if (rejected.Count > 0)
        {
            string roleName = role.Equals("receptor", StringComparison.OrdinalIgnoreCase) ? "receptor" : "ligand";
            MessageBox.Show(
                $"These files were not added as {roleName}(s):\n\n{string.Join("\n", rejected)}\n\n" +
                "The file selector now checks the molecular file contents instead of trusting only the filename extension.",
                "ELB DockTool — File Validation",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    (bool Ok, string Message) ValidateMoleculeFile(string file, string role)
    {
        if (!File.Exists(file))
            return (false, "file does not exist.");

        string ext = Path.GetExtension(file).ToLowerInvariant();
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception ex)
        {
            return (false, "could not read file: " + ex.Message);
        }

        if (string.IsNullOrWhiteSpace(text))
            return (false, "file is empty.");

        if (role.Equals("receptor", StringComparison.OrdinalIgnoreCase))
        {
            if (ext != ".pdbqt")
                return (false, "receptors must be PDBQT files.");

            int atoms = CountPdbqtAtoms(text);
            bool hasLigandTree = Regex.IsMatch(text, @"(?m)^\s*(ROOT|BRANCH|TORSDOF)\b", RegexOptions.IgnoreCase);

            if (atoms == 0)
                return (false, "no PDBQT ATOM/HETATM records were found.");
            if (hasLigandTree)
                return (false, "this PDBQT contains ligand-style ROOT/BRANCH/TORSDOF records, so it looks like a ligand, not a receptor.");

            return (true, "");
        }

        // Ligand validation. PDBQT has enough structure to distinguish a normal
        // AutoDock ligand from a protein/receptor PDBQT.
        if (ext == ".pdbqt")
        {
            int atoms = CountPdbqtAtoms(text);
            bool hasLigandTree = Regex.IsMatch(text, @"(?m)^\s*(ROOT|BRANCH|TORSDOF)\b", RegexOptions.IgnoreCase);

            if (atoms == 0)
                return (false, "no PDBQT ATOM/HETATM records were found.");
            if (!hasLigandTree)
                return (false, "this PDBQT looks like a receptor/protein (no ROOT/BRANCH/TORSDOF ligand structure was found).");

            return (true, "");
        }

        // PDB is ambiguous, so detect an obvious protein/receptor rather than
        // rejecting every PDB ligand.
        if (ext == ".pdb")
        {
            var proteinResidues = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "ALA","ARG","ASN","ASP","CYS","GLN","GLU","GLY","HIS","ILE",
                "LEU","LYS","MET","PHE","PRO","SER","THR","TRP","TYR","VAL",
                "HID","HIE","HIP","CYX","ASH","GLH","LYN"
            };

            var residues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int atomLines = 0;
            foreach (var line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                if (!(line.StartsWith("ATOM", StringComparison.OrdinalIgnoreCase) ||
                      line.StartsWith("HETATM", StringComparison.OrdinalIgnoreCase))) continue;

                atomLines++;
                if (line.Length >= 20)
                {
                    string res = line.Substring(17, Math.Min(3, line.Length - 17)).Trim();
                    if (proteinResidues.Contains(res)) residues.Add(res);
                }
            }

            if (atomLines >= 20 && residues.Count >= 3)
                return (false, "this PDB looks like a protein/receptor (multiple amino-acid residues were detected).");

            return (true, "");
        }

        // SDF/MOL2/MOL/SMI/XYZ are treated as ligand inputs and are converted
        // when necessary. They are not silently accepted as receptors.
        return (true, "");
    }

    static int CountPdbqtAtoms(string text)
    {
        int count = 0;
        foreach (var line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            if (line.StartsWith("ATOM", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("HETATM", StringComparison.OrdinalIgnoreCase))
                count++;
        }
        return count;
    }

    async Task RunDocking(ListBox recList, ListBox ligList, NumericUpDown ex, NumericUpDown modes, NumericUpDown energy, NumericUpDown cpu, NumericUpDown seed, string output)
    {
        if (vinaRunCts != null) return;
        var cts = new CancellationTokenSource();
        vinaRunCts = cts;
        try
        {
            await RunDockingCore(recList, ligList, ex, modes, energy, cpu, seed, output, cts.Token);
        }
        catch (OperationCanceledException)
        {
            SetVinaMonitor("⚠ CANCELLED — docking stopped", Color.Goldenrod, "The active Vina/preparation process was cancelled by its progress Cancel control.", "Docking cancelled");
        }
        finally
        {
            if (ReferenceEquals(vinaRunCts, cts)) vinaRunCts = null;
            cts.Dispose();
            activeVinaProgress = null;
        }
    }

    async Task RunDockingCore(ListBox recList, ListBox ligList, NumericUpDown ex, NumericUpDown modes, NumericUpDown energy, NumericUpDown cpu, NumericUpDown seed, string output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SetVinaMonitor("● CHECKING — validating Vina and selected inputs", Muted, "Preparing docking validation…", "Jobs: 0 / 0");
        if (!File.Exists(EffectiveVinaPath()))
        {
            SetVinaMonitor("✕ ERROR — Vina executable not found", Red, "Set the correct vina.exe path in Settings.", "Jobs: 0 / 0");
            MessageBox.Show("AutoDock Vina is not found. Set the correct vina.exe path in Settings.", "Docking", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (recList.Items.Count == 0 || ligList.Items.Count == 0)
        {
            SetVinaMonitor("✕ ERROR — missing docking inputs", Red, "Select at least one receptor and one ligand.", "Jobs: 0 / 0");
            MessageBox.Show("Select at least one receptor and one ligand.", "Docking", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // AutoDock always runs on PDBQT. If the user has not pressed
        // AUTO-CONVERT yet, prepare every selected ligand automatically and
        // keep the generated PDBQT in the tool's convert folder.
        SetVinaMonitor("● PREPARING — converting ligands to PDBQT", Muted, "Preparing selected ligands with Open Babel…", "Jobs: 0 / 0");
        if (!await EnsureLigandsPdbqt(ligList, token))
        {
            SetVinaMonitor("✕ ERROR — ligand preparation failed", Red, "One or more ligands could not be converted to PDBQT.", "Jobs: 0 / 0");
            return;
        }

        var invalidReceptors = recList.Items.Cast<string>()
            .Select(p => (Path: p, Check: ValidateMoleculeFile(p, "receptor")))
            .Where(x => !x.Check.Ok).ToList();
        var invalidLigands = ligList.Items.Cast<string>()
            .Select(p => (Path: p, Check: ValidateMoleculeFile(p, "ligand")))
            .Where(x => !x.Check.Ok).ToList();

        if (invalidReceptors.Count > 0 || invalidLigands.Count > 0)
        {
            var problems = new List<string>();
            foreach (var x in invalidReceptors) problems.Add($"RECEPTOR: {Path.GetFileName(x.Path)} — {x.Check.Message}");
            foreach (var x in invalidLigands) problems.Add($"LIGAND: {Path.GetFileName(x.Path)} — {x.Check.Message}");
            SetVinaMonitor("✕ ERROR — invalid docking inputs", Red, string.Join(Environment.NewLine, problems), "Jobs: 0 / 0");
            MessageBox.Show(
                "Docking was not started because the selected files do not match their roles:\n\n" +
                string.Join("\n", problems) +
                "\n\nSelect the correct receptor and ligand files and try again.",
                "ELB DockTool — Invalid Docking Inputs", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        SyncReceptorGrids(recList);
        foreach (string receptor in recList.Items)
        {
            if (!receptorGrids.TryGetValue(receptor, out var grid))
                grid = receptorGrids[receptor] = new GridSpec();
            if (grid.SizeX <= 0 || grid.SizeY <= 0 || grid.SizeZ <= 0)
            {
                SetVinaMonitor("✕ ERROR — invalid search grid", Red, $"Grid sizes for {Path.GetFileName(receptor)} must be greater than zero.", "Jobs: 0 / 0");
                MessageBox.Show($"Grid sizes for {Path.GetFileName(receptor)} must be greater than zero. Open GRID SETTINGS and correct them.", "Docking", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        Directory.CreateDirectory(output);
        var vina = EffectiveVinaPath();
        int total = recList.Items.Count * ligList.Items.Count, done = 0, failed = 0;
        SetVinaMonitor("● READY — starting AutoDock Vina", Green, $"Executable: {vina}", $"Jobs: 0 / {total}");
        using var progress = new ProgressForm(total, () => { try { vinaRunCts?.Cancel(); } catch { } });
        activeVinaProgress = progress;
        progress.Show(this);
        var failures = new List<string>();
        try
        {
            foreach (string receptor in recList.Items)
            foreach (string ligand in ligList.Items)
            {
                token.ThrowIfCancellationRequested();
                if (progress.Cancelled)
                {
                    SetVinaMonitor("⚠ CANCELLED — docking stopped by user", Muted, $"Completed: {done}; Failed: {failed}; Remaining: {total - done - failed}", $"Jobs: {done + failed} / {total}");
                    return;
                }

                string receptorName = Path.GetFileNameWithoutExtension(receptor);
                string ligandName = Path.GetFileNameWithoutExtension(ligand);
                string dir = Path.Combine(output, SafeName(receptorName));
                Directory.CreateDirectory(dir);
                string ligandPdbqt = ligand;

                SetVinaMonitor("● PREPARING — " + ligandName, Muted, $"Receptor: {receptorName}{Environment.NewLine}Ligand: {ligandName}", $"Jobs: {done + failed} / {total}");
                if (!string.Equals(Path.GetExtension(ligand), ".pdbqt", StringComparison.OrdinalIgnoreCase))
                {
                    ligandPdbqt = await ConvertToPdbqt(ligand, dir, token);
                    if (string.IsNullOrWhiteSpace(ligandPdbqt))
                    {
                        failed++;
                        string msg = $"{receptorName} + {ligandName}: ligand conversion to PDBQT failed.";
                        failures.Add(msg);
                        progress.Step("FAILED: " + msg);
                        SetVinaMonitor("✕ FAILED — ligand preparation", Red, msg, $"Jobs: {done + failed} / {total}");
                        continue;
                    }
                }

                string outFile = Path.Combine(dir, SafeName(ligandName) + "_out.pdbqt");
                string logFile = Path.Combine(dir, SafeName(ligandName) + "_docking.log");
                string executionLog = Path.Combine(dir, SafeName(ligandName) + "_execution.log");
                if (!receptorGrids.TryGetValue(receptor, out var grid))
                    grid = receptorGrids[receptor] = new GridSpec();
                string seedArg = seed.Value != 0 ? $" --seed {Decimal.ToInt32(seed.Value)}" : "";
                int cpuValue = Decimal.ToInt32(cpu.Value);
                int exhaustivenessValue = Math.Max(1, Decimal.ToInt32(ex.Value));
                int modesValue = Math.Max(1, Decimal.ToInt32(modes.Value));
                decimal energyValue = energy.Value;
                string args = $"--receptor {Q(receptor)} --ligand {Q(ligandPdbqt)} --center_x {grid.CenterX.ToString(CultureInfo.InvariantCulture)} --center_y {grid.CenterY.ToString(CultureInfo.InvariantCulture)} --center_z {grid.CenterZ.ToString(CultureInfo.InvariantCulture)} --size_x {grid.SizeX.ToString(CultureInfo.InvariantCulture)} --size_y {grid.SizeY.ToString(CultureInfo.InvariantCulture)} --size_z {grid.SizeZ.ToString(CultureInfo.InvariantCulture)} --cpu {cpuValue} --exhaustiveness {exhaustivenessValue} --num_modes {modesValue} --energy_range {energyValue.ToString(CultureInfo.InvariantCulture)}{seedArg} --out {Q(outFile)} --log {Q(logFile)}";
                SetVinaMonitor("● RUNNING VINA", Green, $"Receptor: {receptorName}{Environment.NewLine}Ligand: {ligandName}{Environment.NewLine}Command: vina.exe {args}", $"Jobs: {done + failed} / {total}");
                var result = await RunProcess(vina, args, AppServices.BaseDir, token);
                string combined = (string.IsNullOrWhiteSpace(result.Stderr) ? result.Stdout : result.Stderr).Trim();
                string execText = $"ELB DockTool — AutoDock Vina execution log{Environment.NewLine}" +
                                  $"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
                                  $"Receptor: {receptor}{Environment.NewLine}" +
                                  $"Ligand: {ligand}{Environment.NewLine}" +
                                  $"Command: \"{vina}\" {args}{Environment.NewLine}" +
                                  $"Exit code: {result.ExitCode}{Environment.NewLine}{Environment.NewLine}" +
                                  "----- STDOUT -----" + Environment.NewLine + result.Stdout + Environment.NewLine +
                                  "----- STDERR -----" + Environment.NewLine + result.Stderr + Environment.NewLine;
                try { File.WriteAllText(executionLog, execText); } catch { }

                bool outputOk = result.ExitCode == 0 && File.Exists(outFile) && new FileInfo(outFile).Length > 0 && HasVinaPoses(outFile);
                if (outputOk)
                {
                    done++;
                    progress.Step($"SUCCESS: {ligandName} × {receptorName}");
                    SetVinaMonitor("✓ SUCCESS — Vina completed", Green, $"{receptorName} + {ligandName}{Environment.NewLine}Output: {outFile}{Environment.NewLine}Exit code: 0", $"Jobs: {done + failed} / {total}");
                }
                else
                {
                    failed++;
                    string error = string.IsNullOrWhiteSpace(combined)
                        ? $"Vina exited with code {result.ExitCode} and did not produce a valid docking result."
                        : combined;
                    if (error.Length > 5000) error = error[^5000..];
                    string msg = $"{receptorName} + {ligandName}: Vina failed (exit code {result.ExitCode}).{Environment.NewLine}{error}";
                    failures.Add(msg);
                    progress.Step($"FAILED: {ligandName} × {receptorName}");
                    SetVinaMonitor("✕ FAILED — AutoDock Vina error", Red, msg + Environment.NewLine + $"Execution log: {executionLog}", $"Jobs: {done + failed} / {total}");
                }
            }
        }
        finally
        {
            progress.Close();
            if (ReferenceEquals(activeVinaProgress, progress)) activeVinaProgress = null;
        }

        token.ThrowIfCancellationRequested();
        RefreshResults();
        if (failed == 0 && done == total)
        {
            SetVinaMonitor("✓ ALL JOBS COMPLETED", Green, $"{done} of {total} docking jobs produced valid Vina output.", $"Jobs: {done} / {total}");
            MessageBox.Show($"Docking completed successfully. {done} of {total} job(s) produced valid output.\nOutput: {output}", "ELB DockTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else if (done > 0)
        {
            SetVinaMonitor("⚠ PARTIALLY COMPLETED", Color.Goldenrod, $"Successful: {done}{Environment.NewLine}Failed: {failed}{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(2))}", $"Jobs: {done + failed} / {total}");
            MessageBox.Show($"Docking partially completed.\nSuccessful: {done}\nFailed: {failed}\n\nSee the Vina Execution Monitor and *_execution.log files for the exact Vina errors.\nOutput: {output}", "ELB DockTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else
        {
            SetVinaMonitor("✕ ALL JOBS FAILED", Red, string.Join(Environment.NewLine + Environment.NewLine, failures.Take(3)), $"Jobs: {failed} / {total}");
            MessageBox.Show($"Docking failed. 0 of {total} job(s) produced valid output.\n\nThe exact AutoDock Vina error is shown in the Vina Execution Monitor and saved as *_execution.log inside each receptor folder.\nOutput: {output}", "ELB DockTool — Vina Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void SetVinaMonitor(string status, Color color, string log, string jobs)
    {
        if (InvokeRequired) { BeginInvoke(new Action(() => SetVinaMonitor(status, color, log, jobs))); return; }
        if (vinaMonitorStatus != null) { vinaMonitorStatus.Text = status; vinaMonitorStatus.ForeColor = color; }
        if (vinaMonitorJobs != null) vinaMonitorJobs.Text = jobs;
        if (vinaMonitorLog != null) { vinaMonitorLog.Text = log; vinaMonitorLog.SelectionStart = vinaMonitorLog.TextLength; vinaMonitorLog.ScrollToCaret(); }
    }

    static bool HasVinaPoses(string file)
    {
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length == 0) return false;
            string text = File.ReadAllText(file);
            return Regex.IsMatch(text, @"(?m)^MODEL\s+1\s*$") || text.Contains("REMARK VINA RESULT", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    async Task<string?> ConvertToPdbqt(string input, string outputDir, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!AppServices.Exists(Config.OpenBabelPath)) return null;
        string outFile = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(input) + "_converted.pdbqt");
        var r = await RunProcess(AppServices.Resolve(Config.OpenBabelPath), $"-i {Path.GetExtension(input).TrimStart('.')} {Q(input)} -o pdbqt -O {Q(outFile)}", AppServices.BaseDir, token);
        return r.ExitCode == 0 && File.Exists(outFile) ? outFile : null;
    }

    static string SafeName(string s) { foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_'); return string.IsNullOrWhiteSpace(s) ? "item" : s; }
    static string Q(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";
    static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcess(string file, string args, string work, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo(file, args) { WorkingDirectory = work, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using var p = new Process { StartInfo = psi };
        p.Start();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var killOnCancel = token.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        });
        await p.WaitForExitAsync();
        token.ThrowIfCancellationRequested();
        return (p.ExitCode, await stdout, await stderr);
    }

    Panel BuildConverter()
    {
        var p = PageBase();
        var card = Card("Molecule Converter");
        card.Height = 755;

        var inputList = StyledListBox(new Point(22, 94), new Size(720, 150)); inputList.Name = "smilesConverterInputList"; inputList.SelectionMode = SelectionMode.MultiExtended;
        var upload = MakeButton("UPLOAD LIGANDS", 190, 40, Purple, Color.White); upload.Location = new Point(22, 258); upload.Click += (_, _) => SelectFiles(inputList, "Molecule files|*.pdbqt;*.sdf;*.mol2;*.pdb;*.mol;*.xyz");
        var clear = MakeButton("CLEAR", 100, 40, Panel2, TextColor); clear.Location = new Point(224, 258); clear.Click += (_, _) => inputList.Items.Clear();
        var smiles = MakeButton("SMILES INPUT", 145, 40, Panel2, TextColor); smiles.Location = new Point(338, 258); smiles.Click += (_, _) => ShowSmilesInputPanel();

        var inFmt = new ComboBox { Location = new Point(22, 332), Width = 220, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.White, ForeColor = TextColor };
        inFmt.Items.AddRange(new object[] { "Auto-detect", "pdbqt", "sdf", "mol2", "pdb", "mol", "xyz" }); inFmt.SelectedIndex = 0;
        var outFmt = new ComboBox { Location = new Point(280, 332), Width = 220, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.White, ForeColor = TextColor };
        outFmt.Items.AddRange(new object[] { "pdbqt", "sdf", "mol2", "pdb", "mol", "xyz" }); outFmt.SelectedIndex = 0;
        var outDir = Box(360); outDir.Location = new Point(22, 402); outDir.Text = Path.Combine(AppServices.BaseDir, "output", "converted");
        var browse = MakeButton("BROWSE", 90, 32, Panel2, TextColor); browse.Location = new Point(392, 402); browse.Click += (_, _) => { using var d = new FolderBrowserDialog(); if (d.ShowDialog() == DialogResult.OK) outDir.Text = d.SelectedPath; };
        var openFolder = MakeButton("OPEN FOLDER", 130, 32, Panel2, TextColor); openFolder.Location = new Point(490, 402); openFolder.Click += (_, _) =>
        {
            var folder = outDir.Text.Trim();
            if (string.IsNullOrWhiteSpace(folder)) { MessageBox.Show("Please choose an output folder first.", "Converter", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            try { Directory.CreateDirectory(folder); OpenFolder(folder); }
            catch (Exception ex) { MessageBox.Show("Could not open the output folder:\n\n" + ex.Message, "Converter", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };

        // Open Babel preparation — clean two-row layout.
        // Row 1: structure preparation options.
        // Row 2: optional energy minimization settings.
        var options = new GroupBox
        {
            Text = "Open Babel preparation (used for file conversion and SMILES)",
            ForeColor = TextColor,
            Location = new Point(22, 455),
            Size = new Size(1250, 180),
            Font = new Font("Segoe UI", 9F, FontStyle.Bold)
        };

        converterCanonical = new CheckBox
        { Text = "Canonicalize atom order", Checked = true, AutoSize = true,
          ForeColor = TextColor, Location = new Point(22, 30) };
        converterGen3d = new CheckBox
        { Text = "Generate 3D coordinates", Checked = true, AutoSize = true,
          ForeColor = TextColor, Location = new Point(280, 30) };
        converterAddH = new CheckBox
        { Text = "Add hydrogens", AutoSize = true, ForeColor = TextColor,
          Location = new Point(550, 30) };
        converterRemoveH = new CheckBox
        { Text = "Remove hydrogens", AutoSize = true, ForeColor = TextColor,
          Location = new Point(760, 30) };
        converterPh = new CheckBox
        { Text = "Add H for pH", AutoSize = true, ForeColor = TextColor,
          Location = new Point(980, 30) };
        converterPhValue = new NumericUpDown
        { Minimum = 0, Maximum = 14, DecimalPlaces = 1, Increment = 0.1M, Value = 7.4M,
          Width = 72, Location = new Point(1110, 27), Enabled = false,
          BackColor = Color.White, ForeColor = TextColor };

        converterPh.CheckedChanged += (_, _) => converterPhValue.Enabled = converterPh.Checked;
        converterAddH.CheckedChanged += (_, _) => { if (converterAddH.Checked) converterRemoveH.Checked = false; };
        converterRemoveH.CheckedChanged += (_, _) => { if (converterRemoveH.Checked) converterAddH.Checked = false; };

        converterMinimize = new CheckBox
        { Text = "Energy minimize", AutoSize = true, ForeColor = TextColor,
          Location = new Point(22, 78) };

        var ffLabel = new Label
        { Text = "Force field", AutoSize = true, ForeColor = Muted,
          Location = new Point(250, 81), TextAlign = ContentAlignment.MiddleLeft };
        converterFf = new ComboBox
        { Location = new Point(330, 77), Width = 145, Height = 27,
          DropDownStyle = ComboBoxStyle.DropDownList,
          BackColor = Color.White, ForeColor = TextColor, Enabled = false };
        converterFf.Items.AddRange(new object[] { "MMFF94", "MMFF94s", "UFF", "GAFF", "Ghemical" });
        converterFf.SelectedIndex = 0;

        var stepLabel = new Label
        { Text = "Minimization steps", AutoSize = true, ForeColor = Muted,
          Location = new Point(545, 81), TextAlign = ContentAlignment.MiddleLeft };
        converterSteps = new NumericUpDown
        { Minimum = 1, Maximum = 10000, Value = 2500, Width = 90, Height = 27,
          Location = new Point(685, 77), BackColor = Color.White,
          ForeColor = TextColor, Enabled = false };

        var algorithmLabel = new Label
        { Text = "Algorithm", AutoSize = true, ForeColor = Muted,
          Location = new Point(820, 81), TextAlign = ContentAlignment.MiddleLeft };
        var algorithmSpacer = new Label
        { Text = "", AutoSize = false, Width = 14, Height = 1, Location = new Point(888, 81) };
        converterAlgorithm = new ComboBox
        { Location = new Point(900, 77), Width = 210, Height = 27,
          DropDownStyle = ComboBoxStyle.DropDownList,
          BackColor = Color.White, ForeColor = TextColor, Enabled = false };
        converterAlgorithm.Items.AddRange(new object[] { "Conjugate Gradient", "Steepest Descent" });
        converterAlgorithm.SelectedIndex = 0;

        converterMinimize.CheckedChanged += (_, _) =>
        {
            converterFf.Enabled = converterMinimize.Checked;
            converterSteps.Enabled = converterMinimize.Checked;
            if (converterAlgorithm != null) converterAlgorithm.Enabled = converterMinimize.Checked;
        };

        options.Controls.AddRange(new Control[]
        {
            converterCanonical, converterGen3d, converterAddH, converterRemoveH, converterPh, converterPhValue,
            converterMinimize, ffLabel, converterFf, stepLabel, converterSteps, algorithmLabel, algorithmSpacer, converterAlgorithm
        });

        var convert = MakeButton("CONVERT ALL", 180, 42, Purple, Color.White); convert.Location = new Point(525, 650); convert.Click += async (_, _) => await ConvertAll(inputList, inFmt, outFmt, outDir.Text);
        card.Controls.AddRange(new Control[] { inputList, upload, clear, smiles, L("INPUT FORMAT", 22, 306), inFmt, L("OUTPUT FORMAT", 280, 306), outFmt, L("OUTPUT FOLDER", 22, 376), outDir, browse, openFolder, options, convert });
        clearConverterModuleData = () =>
        {
            inputList.Items.Clear();
            outDir.Text = Path.Combine(AppServices.BaseDir, "output", "converted");
        };
        p.Controls.Add(card); return p;
    }

    sealed class SmilesEntry
    {
        public string Name = "";
        public string Smiles = "";
    }

    void ShowSmilesInputPanel()
    {
        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            var detected = AppServices.DetectExecutable("obabel.exe");
            if (!string.IsNullOrWhiteSpace(detected))
            {
                Config.OpenBabelPath = detected;
                try { AppServices.SaveConfig(Config); } catch { }
            }
        }
        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            MessageBox.Show("Open Babel (obabel.exe) was not found. Install Open Babel or set its path in Settings first.", "ELB DockTool — SMILES", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var f = new Form
        {
            Text = "ELB DockTool — SMILES Input",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(1040, 650),
            MinimumSize = new Size(920, 560),
            BackColor = Bg,
            ForeColor = TextColor
        };

        var title = new Label { Text = "SMILES INPUT", AutoSize = true, ForeColor = Purple, Font = new Font("Segoe UI", 16, FontStyle.Bold), Location = new Point(24, 18) };
        var rows = new Panel { Location = new Point(24, 54), Size = new Size(970, 400), AutoScroll = true, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
        var header = new Label { Text = "ADD   NAME                                      SMILES", AutoSize = true, ForeColor = Muted, Font = new Font("Segoe UI", 8.5F, FontStyle.Bold), Location = new Point(10, 8) };
        rows.Controls.Add(header);
        var entries = new List<(CheckBox Add, TextBox Name, TextBox Smiles, Button Remove)>();
        int rowY = 36;
        Action addRow = null!;
        addRow = () =>
        {
            var add = new CheckBox { Checked = true, AutoSize = true, Location = new Point(12, rowY + 7), ForeColor = TextColor };
            var name = new TextBox { Location = new Point(42, rowY), Width = 220, Height = 30, BackColor = Color.White, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle, PlaceholderText = "e.g. celecoxib" };
            var smi = new TextBox { Location = new Point(278, rowY), Width = 550, Height = 30, BackColor = Color.White, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle, PlaceholderText = "Paste SMILES here" };
            var remove = MakeButton("REMOVE", 90, 30, Panel2, TextColor); remove.Location = new Point(842, rowY);
            remove.Click += (_, _) =>
            {
                rows.Controls.Remove(add);
                rows.Controls.Remove(name);
                rows.Controls.Remove(smi);
                rows.Controls.Remove(remove);
                entries.RemoveAll(e => ReferenceEquals(e.Name, name));
                ReflowSmilesRows(rows, entries);
            };
            rows.Controls.AddRange(new Control[] { add, name, smi, remove });
            entries.Add((add, name, smi, remove));
            ReflowSmilesRows(rows, entries);
            rows.ScrollControlIntoView(remove);
        };
        addRow();

        var addMore = MakeButton("+ ADD SMILES", 130, 38, Panel2, TextColor); addMore.Location = new Point(24, 470); addMore.Click += (_, _) => addRow();
        var clear = MakeButton("CLEAR ROWS", 120, 38, Panel2, TextColor); clear.Location = new Point(166, 470); clear.Click += (_, _) =>
        {
            foreach (Control c in rows.Controls.Cast<Control>().ToList())
                if (c != header) rows.Controls.Remove(c);
            entries.Clear();
            rowY = 36;
            addRow();
        };
        var addToConverter = MakeButton("ADD SELECTED TO CONVERTER", 230, 42, Purple, Color.White); addToConverter.Location = new Point(740, 468);
        addToConverter.Click += (_, _) =>
        {
            if (!pages.TryGetValue("Molecule Converter", out var page))
            {
                MessageBox.Show("Molecule Converter page is not available.", "SMILES Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var list = page.Controls.Find("smilesConverterInputList", true).FirstOrDefault() as ListBox;
            if (list == null) { MessageBox.Show("Converter input list is not available.", "SMILES Input", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            string staging = Path.Combine(ConvertFolder(), "SMILES_INPUT");
            Directory.CreateDirectory(staging);
            int added = 0;
            foreach (var e in entries.Where(e => e.Add.Checked && !string.IsNullOrWhiteSpace(e.Name.Text) && !string.IsNullOrWhiteSpace(e.Smiles.Text)))
            {
                string name = SafeName(e.Name.Text.Trim());
                string file = Path.Combine(staging, name + ".smi");
                File.WriteAllText(file, e.Smiles.Text.Trim() + " " + name + Environment.NewLine);
                if (!list.Items.Contains(file)) { list.Items.Add(file); added++; }
            }
            MessageBox.Show(added == 0 ? "No new named SMILES were added." : $"Added {added} SMILES entry/entries to the Molecule Converter.\n\nChoose the output format and preparation options there, then click CONVERT ALL.", "SMILES Input", MessageBoxButtons.OK, MessageBoxIcon.Information);
            f.Close();
        };
        var close = MakeButton("CLOSE", 100, 42, Panel2, TextColor); close.Location = new Point(630, 468); close.Click += (_, _) => f.Close();
        f.Controls.AddRange(new Control[] { title, rows, addMore, clear, close, addToConverter });
        f.ShowDialog(this);
    }

    void ShowLigandSmilesPdbqtPanel(ListBox ligandList, string? prefillName = null, string? prefillSmiles = null)
    {
        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            var detected = AppServices.DetectExecutable("obabel.exe");
            if (!string.IsNullOrWhiteSpace(detected)) { Config.OpenBabelPath = detected; try { AppServices.SaveConfig(Config); } catch { } }
        }
        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            MessageBox.Show("Open Babel (obabel.exe) was not found. Install Open Babel or set its path in Settings first.", "ELB DockTool — Ligand SMILES", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var f = new Form { Text = "ELB DockTool — Ligand SMILES → PDBQT", StartPosition = FormStartPosition.CenterParent, Size = new Size(1120, 760), MinimumSize = new Size(1000, 680), BackColor = Bg, ForeColor = TextColor };
        var title = new Label { Text = "LIGAND SMILES → PDBQT", AutoSize = true, ForeColor = Purple, Font = new Font("Segoe UI", 16, FontStyle.Bold), Location = new Point(24, 18) };
        var nameLabel = L("LIGAND NAME", 24, 62); var name = Box(300); name.Location = new Point(24, 88); name.PlaceholderText = "e.g. celecoxib";
        var smilesLabel = L("SMILES", 390, 62); var smi = Box(570); smi.Location = new Point(390, 88); smi.PlaceholderText = "Paste SMILES here";
        if (!string.IsNullOrWhiteSpace(prefillName)) name.Text = prefillName;
        if (!string.IsNullOrWhiteSpace(prefillSmiles)) smi.Text = prefillSmiles;
        var prep = new GroupBox { Text = "Docking ligand preparation", ForeColor = TextColor, Location = new Point(24, 145), Size = new Size(1060, 255), Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
        var threeD = new Label { Text = "✓ 3D SDF generation is compulsory", AutoSize = true, ForeColor = Green, Location = new Point(22, 30), Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
        var addH = new CheckBox { Text = "Add hydrogens", AutoSize = true, ForeColor = TextColor, Location = new Point(22, 78) };
        var ph = new CheckBox { Text = "Add H for pH", AutoSize = true, ForeColor = TextColor, Location = new Point(220, 78) };
        var phValue = new NumericUpDown { Minimum = 0, Maximum = 14, DecimalPlaces = 1, Increment = 0.1M, Value = 7.4M, Width = 70, Location = new Point(345, 75), Enabled = false, BackColor = Color.White, ForeColor = TextColor };
        ph.CheckedChanged += (_, _) => phValue.Enabled = ph.Checked;
        addH.CheckedChanged += (_, _) => { if (addH.Checked) ph.Checked = false; };
        ph.CheckedChanged += (_, _) => { if (ph.Checked) addH.Checked = false; };
        var canonical = new CheckBox { Text = "Canonicalize atom order", AutoSize = true, ForeColor = TextColor, Location = new Point(500, 78), Checked = true };
        // Keep the minimization controls on one clean grid-like row.
        // The previous positions left a large dead gap after the checkbox and
        // squeezed the Algorithm label against its ComboBox, causing the text
        // to visually collide on smaller Windows font metrics.
        var minimize = new CheckBox { Text = "Energy minimization", AutoSize = true, ForeColor = TextColor, Location = new Point(22, 130) };

        var ffLabel = L("Force field", 205, 133);
        var ff = new ComboBox
        {
            Location = new Point(285, 128),
            Width = 145,
            Height = 27,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Color.White,
            ForeColor = TextColor,
            Enabled = false
        };
        ff.Items.AddRange(new object[] { "MMFF94", "MMFF94s", "UFF", "GAFF", "Ghemical" });
        ff.SelectedIndex = 0;

        // Keep the numeric field completely clear of the label.  NumericUpDown
        // renders its text area immediately next to the spinner, so a tight
        // label/control boundary can clip the first digit on some Windows DPI
        // and font metrics.
        var stepsLabel = L("Minimization steps", 440, 133);
        var steps = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 10000,
            Value = 2500,
            Width = 115,
            Height = 27,
            Location = new Point(590, 128),
            BackColor = Color.White,
            ForeColor = TextColor,
            Enabled = false,
            TextAlign = HorizontalAlignment.Center,
            ThousandsSeparator = false
        };

        // Give the Algorithm label its own gap and keep the dropdown wide
        // enough for both algorithm names without touching the label.
        var algorithmLabel = L("Algorithm", 730, 133);
        var algorithm = new ComboBox
        {
            Location = new Point(805, 128),
            Width = 235,
            Height = 27,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Color.White,
            ForeColor = TextColor,
            Enabled = false,
            DropDownWidth = 235
        };
        algorithm.Items.AddRange(new object[] { "Conjugate Gradient", "Steepest Descent" });
        algorithm.SelectedIndex = 0;
        minimize.CheckedChanged += (_, _) =>
        {
            ff.Enabled = minimize.Checked;
            steps.Enabled = minimize.Checked;
            algorithm.Enabled = minimize.Checked;
        };
        prep.Controls.AddRange(new Control[] { threeD, addH, ph, phValue, canonical, minimize, ffLabel, ff, stepsLabel, steps, algorithmLabel, algorithm });
        var status = new TextBox { Location = new Point(24, 450), Size = new Size(1060, 130), Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, BackColor = Color.White, ForeColor = TextColor, Font = new Font("Consolas", 9F), WordWrap = false, Text = "Ready. Enter a ligand name and SMILES." };
        string? lastRunDir = null;
        var load = MakeButton("LOAD GENERATED PDBQT(S)", 240, 42, Panel2, TextColor); load.Location = new Point(24, 610); load.Enabled = false;
        load.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(lastRunDir) || !Directory.Exists(lastRunDir)) return;
            int added = 0;
            foreach (var file in Directory.EnumerateFiles(lastRunDir, "*.pdbqt", SearchOption.TopDirectoryOnly).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (!ValidateMoleculeFile(file, "ligand").Ok) continue;
                if (!ligandList.Items.Contains(file)) { ligandList.Items.Add(file); added++; }
            }
            status.Text += Environment.NewLine + $"Loaded {added} PDBQT file(s) into the Ligands panel.";
        };
        var close = MakeButton("CLOSE", 100, 42, Panel2, TextColor); close.Location = new Point(730, 610); close.Click += (_, _) => f.Close();
        var generate = MakeButton("GENERATE 3D SDF → PDBQT", 270, 42, Purple, Color.White); generate.Location = new Point(840, 610);
        generate.Click += async (_, _) =>
        {
            string ligandName = SafeName(name.Text.Trim()); string smilesText = smi.Text.Trim();
            if (string.IsNullOrWhiteSpace(name.Text.Trim())) { MessageBox.Show("Enter a ligand name.", "Ligand SMILES", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (string.IsNullOrWhiteSpace(smilesText)) { MessageBox.Show("Paste a SMILES string.", "Ligand SMILES", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            generate.Enabled = false; load.Enabled = false;
            try
            {
                string runDir = Path.Combine(ConvertFolder(), "Ligand_SMILES_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")); Directory.CreateDirectory(runDir); lastRunDir = runDir;
                string sdf = Path.Combine(runDir, ligandName + ".sdf"); string pdbqt = Path.Combine(runDir, ligandName + ".pdbqt");
                string ops = " --gen3d";
                if (canonical.Checked) ops += " --canonical";
                if (ph.Checked) ops += " -p " + phValue.Value.ToString("0.0", CultureInfo.InvariantCulture); else if (addH.Checked) ops += " -h";
                if (minimize.Checked)
                {
                    string algorithmArg = algorithm.SelectedIndex == 1 ? " --sd" : "";
                    ops += " --minimize --ff " + Q(ff.Text) + " --steps " + Decimal.ToInt32(steps.Value) + algorithmArg;
                }
                status.Text = "Generating compulsory 3D SDF...";
                string smiInput = "-:\"" + smilesText.Replace("\"", "\\\"") + "\"";
                var toSdf = await RunProcess(AppServices.Resolve(Config.OpenBabelPath), $"{smiInput} -O {Q(sdf)}{ops}", AppServices.BaseDir);
                if (toSdf.ExitCode != 0 || !File.Exists(sdf) || new FileInfo(sdf).Length == 0) { string d = string.IsNullOrWhiteSpace(toSdf.Stderr) ? toSdf.Stdout : toSdf.Stderr; status.Text = "3D SDF generation failed." + Environment.NewLine + d.Trim(); return; }
                status.Text = "3D SDF created. Converting to PDBQT...";
                var toPdbqt = await RunProcess(AppServices.Resolve(Config.OpenBabelPath), $"{Q(sdf)} -o pdbqt -O {Q(pdbqt)}", AppServices.BaseDir);
                if (toPdbqt.ExitCode != 0 || !File.Exists(pdbqt) || new FileInfo(pdbqt).Length == 0 || !ValidateMoleculeFile(pdbqt, "ligand").Ok) { string d = string.IsNullOrWhiteSpace(toPdbqt.Stderr) ? toPdbqt.Stdout : toPdbqt.Stderr; status.Text = "PDBQT conversion failed." + Environment.NewLine + d.Trim(); return; }
                File.WriteAllText(Path.Combine(runDir, ligandName + "_preparation.log"), $"Name: {ligandName}{Environment.NewLine}SMILES: {smilesText}{Environment.NewLine}3D SDF: {sdf}{Environment.NewLine}PDBQT: {pdbqt}{Environment.NewLine}Canonicalize: {canonical.Checked}{Environment.NewLine}Add H: {addH.Checked}{Environment.NewLine}pH H: {(ph.Checked ? phValue.Value.ToString("0.0", CultureInfo.InvariantCulture) : "off")}{Environment.NewLine}Minimize: {minimize.Checked}{Environment.NewLine}Force field: {ff.Text}{Environment.NewLine}Steps: {steps.Value}{Environment.NewLine}Algorithm: {algorithm.Text}");
                status.Text = $"Finished successfully.{Environment.NewLine}{Environment.NewLine}3D SDF: {sdf}{Environment.NewLine}PDBQT: {pdbqt}{Environment.NewLine}Minimization: {(minimize.Checked ? ff.Text + " / " + algorithm.Text + " / " + steps.Value + " steps" : "off")}{Environment.NewLine}{Environment.NewLine}Click LOAD GENERATED PDBQT(S) to add it to the Ligands panel."; load.Enabled = true;
                MessageBox.Show("Ligand preparation finished. Click LOAD GENERATED PDBQT(S) to add it to the Ligands panel for docking.", "ELB DockTool — Ligand SMILES", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { status.Text = "Preparation failed: " + ex.Message; MessageBox.Show(status.Text, "ELB DockTool — Ligand SMILES", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { generate.Enabled = true; }
        };
        f.Controls.AddRange(new Control[] { title, nameLabel, name, smilesLabel, smi, prep, status, load, close, generate });
        // This dialog is a separate Form, so the main form theme walker does not reach it.
        // Apply the currently selected ELB theme explicitly before showing it.
        ApplyThemeRecursive(f);
        f.ShowDialog(this);
    }

    void ReflowSmilesRows(Panel rows, List<(CheckBox Add, TextBox Name, TextBox Smiles, Button Remove)> entries)
    {
        const int startY = 36;
        const int rowHeight = 44;
        const int buttonX = 842;
        int y = startY;
        foreach (var e in entries)
        {
            e.Add.Location = new Point(12, y + 7);
            e.Name.Location = new Point(42, y);
            e.Smiles.Location = new Point(270, y);
            e.Remove.Location = new Point(buttonX, y);
            y += rowHeight;
        }

        int contentHeight = Math.Max(rows.ClientSize.Height - 2, y + 12);
        rows.AutoScrollMinSize = new Size(0, contentHeight);
    }

    Label L(string text, int x, int y) => new() { Text = text, AutoSize = true, ForeColor = Muted, Font = new Font("Segoe UI", 9F, FontStyle.Bold), Location = new Point(x, y) };

    async Task ConvertAll(ListBox list, ComboBox inputFmt, ComboBox outputFmt, string outDir)
    {
        if (converterRunCts != null) return;
        var cts = new CancellationTokenSource();
        converterRunCts = cts;
        try
        {
            if (!AppServices.Exists(Config.OpenBabelPath)) { MessageBox.Show("Open Babel is not configured. Set obabel.exe in Settings.", "Converter", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (list.Items.Count == 0) { MessageBox.Show("Upload at least one molecule file.", "Converter", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            Directory.CreateDirectory(outDir);
            int done = 0;
            var inputs = list.Items.Cast<object>().Select(x => x?.ToString()).Where(x => !string.IsNullOrWhiteSpace(x)).Cast<string>().ToList();
            foreach (string input in inputs)
            {
                cts.Token.ThrowIfCancellationRequested();
                string inf = inputFmt.SelectedIndex == 0 ? Path.GetExtension(input).TrimStart('.') : inputFmt.Text;
                string outf = outputFmt.Text; string outFile = Path.Combine(outDir, Path.GetFileNameWithoutExtension(input) + "." + outf);
                string ops = "";
                if (converterGen3d?.Checked == true) ops += " --gen3d";
                if (converterCanonical?.Checked == true) ops += " --canonical";
                if (converterRemoveH?.Checked == true) ops += " -d";
                else if (converterPh?.Checked == true && converterPhValue != null) ops += " -p " + converterPhValue.Value.ToString("0.0", CultureInfo.InvariantCulture);
                else if (converterAddH?.Checked == true) ops += " -h";
                if (converterMinimize?.Checked == true && converterFf != null && converterSteps != null)
                {
                    string algorithmArg = converterAlgorithm?.SelectedIndex == 1 ? " --sd" : "";
                    ops += " --minimize --ff " + Q(converterFf.Text) + " --steps " + Decimal.ToInt32(converterSteps.Value) + algorithmArg;
                }
                var r = await RunProcess(AppServices.Resolve(Config.OpenBabelPath), $"-i {inf} {Q(input)} -o {outf} -O {Q(outFile)}{ops}", AppServices.BaseDir, cts.Token);
                if (r.ExitCode == 0 && File.Exists(outFile)) done++;
            }
            cts.Token.ThrowIfCancellationRequested();
            MessageBox.Show($"Converted {done} of {inputs.Count} file(s).\nOutput: {outDir}", "Converter", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (OperationCanceledException)
        {
            // The operation was cancelled; do not show a stale completion dialog.
        }
        finally
        {
            if (ReferenceEquals(converterRunCts, cts)) converterRunCts = null;
            cts.Dispose();
        }
    }



    Panel BuildResults()
    {
        var p = PageBase();
        var card = Card("Docking Results");
        card.Height = 700;
        var actions = new FlowLayoutPanel { Location = new Point(22, 86), Size = new Size(1500, 82), AutoSize = false, WrapContents = true, FlowDirection = FlowDirection.LeftToRight, BackColor = Color.Transparent, Padding = new Padding(0), Margin = new Padding(0) };
        var refresh = MakeButton("REFRESH RESULTS", 150, 38, Purple, Color.White); refresh.Click += (_, _) => RefreshResults();
        var open = MakeButton("OPEN OUTPUT FOLDER", 180, 38, Panel2, TextColor); open.Click += (_, _) => OpenFolder(AppServices.Resolve(Config.OutputFolder));
        var openLog = MakeButton("OPEN SELECTED LOG", 170, 38, Panel2, TextColor);
        var viewComplex = MakeButton("VIEW COMPLEX", 150, 38, Purple, Color.White);
        // wired after grid is created
        var splitAll = MakeButton("AUTO SPLIT ALL", 160, 38, Panel2, TextColor); splitAll.Click += async (_, _) => await AutoSplitAllResults();
        var toPdb = MakeButton("CONVERT ALL → PDB", 180, 38, Panel2, TextColor); toPdb.Click += async (_, _) => await ConvertResultsFormat("pdb");
        var toMol2 = MakeButton("CONVERT ALL → MOL2", 205, 38, Panel2, TextColor); toMol2.Click += async (_, _) => await ConvertResultsFormat("mol2");
        actions.Controls.AddRange(new Control[] { refresh, open, openLog, viewComplex, splitAll, toPdb, toMol2 });
        var grid = new DataGridView { Name = "resultsGrid", Location = new Point(22, 176), Size = new Size(1500, 430), BackgroundColor = Color.White, ForeColor = TextColor, GridColor = Border, BorderStyle = BorderStyle.FixedSingle, AllowUserToAddRows = false, ReadOnly = true, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false, EnableHeadersVisualStyles = false, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal };
        grid.DefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.White, ForeColor = TextColor, SelectionBackColor = Color.FromArgb(58, 30, 100), SelectionForeColor = Color.Black, Font = new Font("Segoe UI", 9.5F), Alignment = DataGridViewContentAlignment.MiddleLeft };
        grid.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(245, 246, 249), ForeColor = TextColor, SelectionBackColor = Color.FromArgb(220, 205, 245), SelectionForeColor = Color.Black };
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(232, 234, 240), ForeColor = TextColor, SelectionBackColor = Color.FromArgb(232, 234, 240), SelectionForeColor = TextColor, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold) };
        grid.Columns.Add("Receptor", "Receptor"); grid.Columns.Add("Ligand", "Ligand"); grid.Columns.Add("Best Score", "Best Score (kcal/mol)"); grid.Columns.Add("Output", "Output File"); grid.Columns.Add("Log", "Log");
        viewComplex.Click += (_, _) => OpenSelectedDockingComplex(grid);
        openLog.Click += (_, _) =>
        {
            if (grid.SelectedRows.Count == 0) { MessageBox.Show("Select a docking result row first.", "Open Log", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (grid.SelectedRows[0].Cells.Count <= 4) { MessageBox.Show("The selected result row is incomplete.", "Open Log", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            OpenPath(grid.SelectedRows[0].Cells[4].Value?.ToString() ?? "");
        };
        grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < grid.Rows.Count && grid.Rows[e.RowIndex].Cells.Count > 4)
                OpenPath(grid.Rows[e.RowIndex].Cells[4].Value?.ToString() ?? "");
        };
        card.Controls.AddRange(new Control[] { actions, grid }); p.Controls.Add(card); return p;
    }

    void OpenSelectedDockingComplex(DataGridView grid)
    {
        if (grid.SelectedRows.Count == 0)
        {
            MessageBox.Show("Select a docking result row first.", "Docking Interpretation", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var row = grid.SelectedRows[0];
        string output = row.Cells[3].Value?.ToString() ?? "";
        string receptorName = row.Cells[0].Value?.ToString() ?? "";
        if (!File.Exists(output))
        {
            MessageBox.Show("The selected docking output file could not be found.", "Docking Interpretation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Prefer the original/prepared receptor PDB for interpretation because it
        // contains normal protein coordinates and preserves a clean cartoon/surface
        // representation. The corresponding PDBQT remains the docking input.
        string receptor = Directory.EnumerateFiles(ReceptorsFolder(), "*.pdb", SearchOption.AllDirectories)
            .FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), receptorName, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(Path.GetFileNameWithoutExtension(f), receptorName + "_prepared", StringComparison.OrdinalIgnoreCase)) ?? "";
        if (string.IsNullOrWhiteSpace(receptor))
            receptor = Directory.EnumerateFiles(ReceptorsFolder(), receptorName + "*.pdb", SearchOption.AllDirectories).FirstOrDefault() ?? "";

        // If no PDB is available, use the receptor PDBQT and let the interpretation
        // form convert it to a display PDB automatically with Open Babel.
        if (string.IsNullOrWhiteSpace(receptor))
            receptor = Directory.EnumerateFiles(ReceptorsFolder(), "*.pdbqt", SearchOption.AllDirectories)
                .FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), receptorName, StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(Path.GetFileNameWithoutExtension(f), receptorName + "_prepared", StringComparison.OrdinalIgnoreCase)) ?? "";
        if (string.IsNullOrWhiteSpace(receptor))
            receptor = Directory.EnumerateFiles(ReceptorsFolder(), "*.pdbqt", SearchOption.AllDirectories).FirstOrDefault(f =>
                string.Equals(Path.GetFileNameWithoutExtension(f), receptorName, StringComparison.OrdinalIgnoreCase)) ?? "";
        if (!File.Exists(receptor))
        {
            MessageBox.Show($"Could not locate the receptor structure for '{receptorName}' in the project receptors folder.", "Docking Interpretation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var form = new DockingInterpretationWebForm(receptor, output);
        form.ShowDialog(this);
    }

    void RefreshResults()
    {
        if (!pages.TryGetValue("Results", out var page)) return;
        var grid = page.Controls.Find("resultsGrid", true).FirstOrDefault() as DataGridView; if (grid == null) return;
        grid.Rows.Clear();
        string root = AppServices.Resolve(Config.OutputFolder); if (!Directory.Exists(root)) return;
        foreach (var log in Directory.EnumerateFiles(root, "*_docking.log", SearchOption.AllDirectories))
        {
            if (log.Split(Path.DirectorySeparatorChar).Any(x => x.Equals("split", StringComparison.OrdinalIgnoreCase))) continue;
            string ligand = Path.GetFileNameWithoutExtension(log).Replace("_docking", "");
            string receptor = new DirectoryInfo(Path.GetDirectoryName(log)!).Name;
            string score = "—";
            try { var m = Regex.Match(File.ReadAllText(log), @"(?m)^\s*1\s+(-?\d+(?:\.\d+)?)"); if (m.Success) score = m.Groups[1].Value; } catch { }
            string output = Path.Combine(Path.GetDirectoryName(log)!, ligand + "_out.pdbqt");
            if (File.Exists(output) && HasVinaPoses(output)) grid.Rows.Add(receptor, ligand, score, output, log);
        }
    }

    async Task AutoSplitAllResults()
    {
        if (resultsRunCts != null) return;
        var cts = new CancellationTokenSource();
        resultsRunCts = cts;
        try { await AutoSplitAllResultsCore(cts.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(resultsRunCts, cts)) resultsRunCts = null;
            cts.Dispose();
        }
    }

    async Task AutoSplitAllResultsCore(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(EffectiveVinaSplitPath()))
        {
            MessageBox.Show("vina_split.exe is not configured or was not found. Set it in Settings first.", "Split Results", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string root = AppServices.Resolve(Config.OutputFolder);
        if (!Directory.Exists(root)) { MessageBox.Show("No output folder exists yet.", "Split Results", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        var files = Directory.EnumerateFiles(root, "*_out.pdbqt", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(x => x.Equals("split", StringComparison.OrdinalIgnoreCase)))
            .Where(HasVinaPoses).ToList();
        if (files.Count == 0) { MessageBox.Show("No valid docking PDBQT result files were found.", "Split Results", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        int done = 0;
        var errors = new List<string>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(file)!;
            var dir = Path.Combine(parent, "split");
            Directory.CreateDirectory(dir);
            foreach (var stale in Directory.EnumerateFiles(dir, "*_ligand_*.pdbqt")) { try { File.Delete(stale); } catch { } }
            var r = await RunProcess(EffectiveVinaSplitPath(), $"--input {Q(file)}", dir, token);

            // Some vina_split builds honor the working directory; others write beside the input.
            // Normalize both behaviours into the requested split folder.
            var generated = Directory.EnumerateFiles(dir, "*_ligand_*.pdbqt").ToList();
            if (generated.Count == 0)
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                generated = Directory.EnumerateFiles(parent, stem + "_ligand_*.pdbqt").ToList();
                foreach (var g in generated)
                {
                    string target = Path.Combine(dir, Path.GetFileName(g));
                    try { if (File.Exists(target)) File.Delete(target); File.Move(g, target); } catch { }
                }
                generated = Directory.EnumerateFiles(dir, "*_ligand_*.pdbqt").ToList();
            }
            string splitLog = Path.Combine(dir, Path.GetFileNameWithoutExtension(file) + "_split.log");
            try { File.WriteAllText(splitLog, $"Exit code: {r.ExitCode}{Environment.NewLine}STDOUT:{Environment.NewLine}{r.Stdout}{Environment.NewLine}STDERR:{Environment.NewLine}{r.Stderr}"); } catch { }
            if (r.ExitCode == 0 && generated.Count > 0) done++;
            else errors.Add($"{Path.GetFileName(file)} — exit code {r.ExitCode}: {(string.IsNullOrWhiteSpace(r.Stderr) ? r.Stdout : r.Stderr).Trim()}");
        }
        token.ThrowIfCancellationRequested();
        RefreshResults();
        if (errors.Count == 0)
            MessageBox.Show($"Split completed successfully for {done} of {files.Count} result file(s).\nSplit poses are inside each receptor's split folder.", "Split Results", MessageBoxButtons.OK, MessageBoxIcon.Information);
        else
            MessageBox.Show($"Split completed for {done} of {files.Count} result file(s).\n\n{string.Join("\n", errors.Take(5))}", "Split Results — Check Errors", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    static bool IsDockingResultPdbqt(string file, string root)
    {
        if (!File.Exists(file) || !string.Equals(Path.GetExtension(file), ".pdbqt", StringComparison.OrdinalIgnoreCase))
            return false;

        // Main Vina outputs contain MODEL/REMARK VINA RESULT records.
        if (HasVinaPoses(file)) return true;

        // vina_split creates individual pose files such as AAF_out_ligand_1.pdbqt.
        // These may not contain the original MODEL wrapper, so recognize them by
        // their split naming/location and require actual PDBQT atom records.
        string name = Path.GetFileName(file);
        bool isSplitPose =
            name.Contains("_out_ligand_", StringComparison.OrdinalIgnoreCase) ||
            file.Split(Path.DirectorySeparatorChar).Any(x => x.Equals("split", StringComparison.OrdinalIgnoreCase));

        if (!isSplitPose) return false;

        try
        {
            string text = File.ReadAllText(file);
            return CountPdbqtAtoms(text) > 0;
        }
        catch { return false; }
    }

    List<string> GetAllDockingResultPdbqtFiles(string root)
    {
        return Directory.EnumerateFiles(root, "*.pdbqt", SearchOption.AllDirectories)
            .Where(f => IsDockingResultPdbqt(f, root))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    async Task ConvertResultsFormat(string format)
    {
        if (resultsRunCts != null) return;
        var cts = new CancellationTokenSource();
        resultsRunCts = cts;
        try { await ConvertResultsFormatCore(format, cts.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(resultsRunCts, cts)) resultsRunCts = null;
            cts.Dispose();
        }
    }

    async Task ConvertResultsFormatCore(string format, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AppServices.Exists(Config.OpenBabelPath))
        {
            MessageBox.Show("Open Babel is not configured or was not found. Set/detect obabel.exe in Settings.", "Convert Results", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (!string.Equals(format, "pdb", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(format, "mol2", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("Unsupported conversion format.", "Convert Results", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string root = AppServices.Resolve(Config.OutputFolder);
        if (!Directory.Exists(root))
        {
            MessageBox.Show("No output folder exists yet.", "Convert Results", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // IMPORTANT: scan recursively. This includes the receptor's split folder
        // and any deeper subfolders. Only genuine docking-result PDBQT files are
        // sent to Open Babel; logs and unrelated PDBQT files are ignored.
        var files = GetAllDockingResultPdbqtFiles(root);
        if (files.Count == 0)
        {
            MessageBox.Show(
                "No valid docking PDBQT result files were found.\n\n" +
                "The scan includes both normal *_out.pdbqt files and poses created inside split folders.",
                "Convert Results",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        int done = 0;
        var errors = new List<string>();
        string target = format.ToUpperInvariant();

        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            string outFile = Path.Combine(
                Path.GetDirectoryName(file)!,
                Path.GetFileNameWithoutExtension(file) + "." + format);

            var r = await RunProcess(
                AppServices.Resolve(Config.OpenBabelPath),
                $"-ipdbqt {Q(file)} -o{format} -O {Q(outFile)}",
                AppServices.BaseDir,
                token);

            if (r.ExitCode == 0 && File.Exists(outFile) && new FileInfo(outFile).Length > 0)
            {
                done++;
            }
            else
            {
                string detail = (string.IsNullOrWhiteSpace(r.Stderr) ? r.Stdout : r.Stderr).Trim();
                errors.Add($"{file} — exit code {r.ExitCode}: {detail}");
            }
        }

        token.ThrowIfCancellationRequested();
        if (errors.Count == 0)
        {
            MessageBox.Show(
                $"Converted {done} of {files.Count} docking PDBQT file(s) to {target}.\n\n" +
                "This includes files inside split folders and any deeper subfolders.",
                "Convert Results",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        else
        {
            MessageBox.Show(
                $"Converted {done} of {files.Count} file(s) to {target}.\n" +
                $"Failed: {errors.Count}\n\n" +
                string.Join("\n", errors.Take(8)),
                "Convert Results — Check Errors",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

        void AddNumTriple(Control parent, string label, NumericUpDown box, int x, int y)
    {
        var l = MutedLabel(label); l.Location = new Point(x, y); l.AutoSize = true; parent.Controls.Add(l);
        box.Location = new Point(x, y + 25); parent.Controls.Add(box);
    }

    Panel BuildBindingSitePrediction()
    {
        var p = PageBase();
        p.Height = 760;
        var card = Card("Binding Site Prediction");
        card.Height = 720;

        var receptorLabel = MutedLabel("Prepared receptor"); receptorLabel.Location = new Point(22, 72);
        var receptorBox = Box(780); receptorBox.Location = new Point(22, 94);
        bindingSiteReceptorInputControl = receptorBox;
        var browseBtn = MakeButton("BROWSE", 120, 32, Panel2, TextColor); browseBtn.Location = new Point(818, 94);
        var profileLabel = MutedLabel("P2Rank profile"); profileLabel.Location = new Point(22, 136);
        var profile = new ComboBox { Location = new Point(22, 158), Size = new Size(190, 32), DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.White, ForeColor = TextColor, Font = new Font("Segoe UI", 9.5F) };
        profile.Items.AddRange(new object[] { "default", "alphafold" }); profile.SelectedIndex = 0;
        var setup = MakeButton("SETUP", 105, 32, Panel2, TextColor); setup.Location = new Point(224, 158);
        var run = MakeButton("RUN P2RANK", 155, 38, Purple, Color.White); run.Location = new Point(343, 154);
        var view = MakeButton("OPEN 3D SITES", 150, 38, Panel2, TextColor); view.Location = new Point(508, 154);
        var gridBtn = MakeButton("USE SITE FOR GRID", 165, 38, Panel2, TextColor); gridBtn.Location = new Point(668, 154);
        var status = new Label { Location = new Point(22, 205), Size = new Size(1020, 30), ForeColor = P2RankService.HasP2Rank() ? Green : Color.Goldenrod, Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold), Text = P2RankService.HasP2Rank() ? "P2Rank ready." : "P2Rank setup required." };
        var resultGrid = new DataGridView { Location = new Point(22, 245), Size = new Size(1030, 255), ReadOnly = true, AllowUserToAddRows = false, RowHeadersVisible = false, AutoGenerateColumns = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, BackgroundColor = Color.White, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle };
        resultGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Rank", DataPropertyName = "Rank", Width = 58 });
        resultGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Pocket", DataPropertyName = "Name", Width = 110 });
        resultGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Score", DataPropertyName = "Score", Width = 90 });
        resultGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Probability", DataPropertyName = "Probability", Width = 100 });
        resultGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "X", DataPropertyName = "CenterX", Width = 85 });
        resultGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Y", DataPropertyName = "CenterY", Width = 85 });
        resultGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Z", DataPropertyName = "CenterZ", Width = 85 });
        resultGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Pocket residues", DataPropertyName = "Residues", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        var detail = new TextBox { Location = new Point(22, 520), Size = new Size(1030, 105), Multiline = true, ReadOnly = true, BackColor = Color.White, ForeColor = TextColor, Font = new Font("Consolas", 9F), ScrollBars = ScrollBars.Vertical };
        var openFolder = MakeButton("OPEN RESULT FOLDER", 180, 34, Panel2, TextColor); openFolder.Location = new Point(22, 650);
        card.Controls.AddRange(new Control[] { receptorLabel, receptorBox, browseBtn, profileLabel, profile, setup, run, view, gridBtn, status, resultGrid, detail, openFolder });
        p.Controls.Add(card);

        List<BindingSitePocket> pockets = new(); string output = "";
        clearBindingSiteModuleData = () =>
        {
            try { bindingSiteRunCts?.Cancel(); } catch { }
            pockets.Clear();
            output = "";
            receptorBox.Clear();
            resultGrid.DataSource = null;
            resultGrid.Rows.Clear();
            detail.Clear();
            status.Text = bindingSiteRunCts == null
                ? (P2RankService.HasP2Rank() ? "P2Rank ready. No prediction loaded." : "P2Rank setup required.")
                : "Cancellation requested…";
            status.ForeColor = P2RankService.HasP2Rank() ? Green : Color.Goldenrod;
            run.Enabled = bindingSiteRunCts == null;
            view.Enabled = gridBtn.Enabled = false;
        };
        view.Enabled = gridBtn.Enabled = false;
        void SetCurrent() { var r = GetCurrentReceptorForJarvis(); if (!string.IsNullOrWhiteSpace(r)) { receptorBox.Text = r; if (receptorInputControl != null) receptorInputControl.Text = r; } }
        browseBtn.Click += (_, _) => { using var d = new OpenFileDialog { Filter = "Protein structure|*.pdb;*.ent;*.PDB;*.PDB|All files|*.*", Title = "Select prepared receptor" }; if (d.ShowDialog(this) == DialogResult.OK) { receptorBox.Text = d.FileName; if (receptorInputControl != null) receptorInputControl.Text = d.FileName; jarvisRefreshInspector?.Invoke(d.FileName); } };
        setup.Click += (_, _) => OpenOverallToolSetup(true);
        resultGrid.SelectionChanged += (_, _) =>
        {
            if (resultGrid.CurrentRow?.DataBoundItem is BindingSitePocket x)
                detail.Text = $"Pocket {x.Rank}   Score {x.Score:0.000}   Probability {(double.IsFinite(x.Probability) ? x.Probability.ToString("0.000", CultureInfo.InvariantCulture) : "—")}\r\nCenter (Å): X {x.CenterX:0.000}  Y {x.CenterY:0.000}  Z {x.CenterZ:0.000}\r\nResidues: {x.Residues}";
        };
        BindingSitePocket? SelectedPocket() => resultGrid.CurrentRow?.DataBoundItem as BindingSitePocket ?? pockets.FirstOrDefault();
        gridBtn.Click += (_, _) => { var x = SelectedPocket(); if (x == null) { MessageBox.Show(this, "Run P2Rank first.", "Binding Site Prediction", MessageBoxButtons.OK, MessageBoxIcon.Information); return; } ApplyBindingSitePocketToGrid(receptorBox.Text.Trim(), x); };
        view.Click += (_, _) => { var x = SelectedPocket(); if (x == null || pockets.Count == 0) { MessageBox.Show(this, "Run P2Rank first.", "Binding Site Prediction", MessageBoxButtons.OK, MessageBoxIcon.Information); return; } OpenBindingSiteViewer(receptorBox.Text.Trim(), pockets, x.Rank); };
        openFolder.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(output) && Directory.Exists(output)) OpenFolder(output); };
        run.Click += async (_, _) =>
        {
            string receptor = receptorBox.Text.Trim();
            if (!File.Exists(receptor)) { MessageBox.Show(this, "Select a prepared receptor first.", "Binding Site Prediction", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (receptorInputControl != null) receptorInputControl.Text = receptor;
            jarvisRefreshInspector?.Invoke(receptor);
            run.Enabled = false; view.Enabled = gridBtn.Enabled = false; status.Text = "Running P2Rank…";
            bindingSiteRunCts?.Dispose();
            bindingSiteRunCts = new CancellationTokenSource();
            var token = bindingSiteRunCts.Token;
            try
            {
                var r = await P2RankService.PredictAsync(receptor, profile.SelectedItem?.ToString() ?? "default", new Progress<string>(m => { if (!token.IsCancellationRequested) status.Text = m; }), token);
                token.ThrowIfCancellationRequested();
                pockets = r.pockets; output = r.outputDir; status.Text = r.detail; resultGrid.DataSource = null; resultGrid.DataSource = pockets;
                view.Enabled = gridBtn.Enabled = pockets.Count > 0;
                if (resultGrid.Rows.Count > 0) resultGrid.Rows[0].Selected = true;
            }
            catch (OperationCanceledException)
            {
                status.Text = "Prediction cancelled.";
                pockets.Clear(); output = ""; resultGrid.DataSource = null; resultGrid.Rows.Clear(); detail.Clear();
            }
            catch (Exception ex) { status.Text = "Prediction failed."; MessageBox.Show(this, ex.Message, "P2Rank", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally
            {
                bindingSiteRunCts?.Dispose();
                bindingSiteRunCts = null;
                run.Enabled = true;
            }
        };
        SetCurrent();
        card.Resize += (_, _) => { resultGrid.Width = Math.Max(500, card.ClientSize.Width - 44); detail.Width = resultGrid.Width; };
        return p;
    }

    void ApplyBindingSitePocketToGrid(string receptor, BindingSitePocket pocket)
    {
        if (string.IsNullOrWhiteSpace(receptor) || !File.Exists(receptor))
        {
            MessageBox.Show(this, "Select a valid receptor first.", "Binding Site Prediction", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // Binding-site prediction works from the current receptor-preparation copy.
        // Keep that PDB in Receptor Preparation only; do NOT insert it into the
        // downstream Receptors list, which is reserved for docking-ready PDBQT files.
        if (receptorInputControl != null) receptorInputControl.Text = receptor;
        if (bindingSiteReceptorInputControl != null) bindingSiteReceptorInputControl.Text = receptor;
        jarvisRefreshInspector?.Invoke(receptor);

        receptorGrids[receptor] = new GridSpec
        {
            CenterX = (decimal)pocket.CenterX,
            CenterY = (decimal)pocket.CenterY,
            CenterZ = (decimal)pocket.CenterZ,
            SizeX = 20,
            SizeY = 20,
            SizeZ = 20
        };

        // Open the same Grid Settings editor without adding the preparation-stage
        // PDB to the Receptors list. The row is backed by the private grid map only.
        var tempGridTargets = new ListBox();
        tempGridTargets.Items.Add(receptor);
        ShowPage("Molecular Docking");
        BeginInvoke(new Action(() => EditReceptorGrids(tempGridTargets)));
    }

    void OpenBindingSiteViewer(string receptor, IReadOnlyList<BindingSitePocket> pockets, int selectedRank)
    {
        if (!File.Exists(receptor) || pockets == null || pockets.Count == 0) return;

        string dir = Path.Combine(AppServices.ConfigDir, "workspace", "binding_site_viewer", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        var siteData = JsonSerializer.Serialize(new
        {
            pdb = File.ReadAllText(receptor),
            selectedRank,
            pockets = pockets.Select(p => new
            {
                name = string.IsNullOrWhiteSpace(p.Name) ? $"Pocket {p.Rank}" : p.Name,
                rank = p.Rank,
                score = double.IsFinite(p.Score) ? p.Score : 0.0,
                probability = double.IsFinite(p.Probability) ? p.Probability : (double?)null,
                x = double.IsFinite(p.CenterX) ? p.CenterX : (double?)null,
                y = double.IsFinite(p.CenterY) ? p.CenterY : (double?)null,
                z = double.IsFinite(p.CenterZ) ? p.CenterZ : (double?)null,
                residues = p.Residues ?? ""
            }).ToList()
        });

        // IMPORTANT: keep the surface as ONE protein molecular surface.
        // Pocket colours are assigned at atom level via surfaceColor before the
        // single surface is generated. This avoids the 100% opacity bug caused by
        // overlapping transparent/opaque surfaces and keeps the surface continuous.
        string html = """
<!doctype html>
<html>
<head>
<meta charset="utf-8">
<meta http-equiv="X-UA-Compatible" content="IE=edge">
<script src="https://3dmol.org/build/3Dmol-min.js" onload="window.ELB_3DMOL_READY=true" onerror="window.ELB_3DMOL_ERROR=true"></script>
<style>
html,body,#v{margin:0;width:100%;height:100%;overflow:hidden;background:#f7f9fc}
#v{position:absolute;inset:0}
#topbar{position:fixed;left:18px;right:18px;top:16px;z-index:20;display:flex;align-items:center;justify-content:space-between;pointer-events:none}
.brand,.ready{background:rgba(12,20,32,.96);color:#fff;border-radius:10px;padding:10px 14px;font:600 14px Segoe UI,sans-serif;box-shadow:0 4px 18px rgba(0,0,0,.16)}
.ready{color:#72efb0;font:700 12px Segoe UI,sans-serif;letter-spacing:.35px}
#panel{pointer-events:auto;touch-action:auto;position:fixed;left:18px;top:72px;bottom:18px;width:350px;z-index:20;background:rgba(255,255,255,.975);border:1px solid #d8dee8;border-radius:14px;box-shadow:0 12px 34px rgba(15,23,42,.14);font-family:Segoe UI,sans-serif;overflow:auto;display:block}
#panelHeader{padding:16px 16px 12px;border-bottom:1px solid #e6eaf0}
#title{font-size:17px;font-weight:700;color:#132033}
#subtitle{margin-top:4px;color:#68758a;font-size:11.5px;line-height:1.42}
#siteList{padding:10px 10px 8px;overflow:auto;height:220px;box-sizing:border-box}
.site{width:100%;box-sizing:border-box;border:1px solid #e0e5ec;background:#fff;border-radius:10px;padding:10px 11px;margin:0 0 8px;text-align:left;cursor:pointer;font-family:Segoe UI,sans-serif;transition:border-color .12s ease,box-shadow .12s ease,transform .12s ease}
.site:hover{border-color:#aeb8c8;transform:translateY(-1px)}
.site.active{border-color:#6676ff;box-shadow:0 0 0 2px rgba(102,118,255,.12);background:#f7f8ff}
.siteTop{display:flex;align-items:center;gap:8px;min-width:0}.swatch{width:10px;height:10px;border-radius:50%;flex:0 0 10px;box-shadow:0 0 0 2px rgba(0,0,0,.08)}
.siteName{font-size:12.5px;font-weight:700;color:#172235;flex:1;min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.siteRank{font-size:10px;color:#7a8798;flex:0 0 auto}
.siteMeta{margin-top:6px;display:flex;gap:14px;color:#566477;font-size:10.5px;flex-wrap:wrap}
#allBtn{margin:10px 10px 6px;width:calc(100% - 20px);height:38px;border:1px solid #b9c2d1;border-radius:9px;background:#111c2b;color:#fff;font:700 11.5px Segoe UI,sans-serif;cursor:pointer;letter-spacing:.1px}
#allBtn.active{background:#6676ff;border-color:#6676ff}
.controls{padding:11px 12px 12px;border-top:1px solid #e6eaf0;background:#fbfcfe;display:grid;grid-template-columns:1fr 1fr;gap:9px;box-sizing:border-box}
.sectionLabel{grid-column:1/-1;font:700 10px Segoe UI,sans-serif;color:#7a8798;letter-spacing:.65px;text-transform:uppercase;margin:2px 0 0}
.checkRow{grid-column:1/-1;display:grid;grid-template-columns:1fr 1fr;gap:9px}
.checkCard{display:flex;align-items:center;gap:8px;min-height:36px;padding:0 10px;border:1px solid #cfd7e2;border-radius:9px;background:#fff;color:#172235;font:700 10.5px Segoe UI,sans-serif;cursor:pointer;box-sizing:border-box}
.checkCard input{width:15px;height:15px;margin:0;accent-color:#6676ff;cursor:pointer}.checkCard.disabled{opacity:.5;cursor:not-allowed}
.controlBtn{height:34px;border:1px solid #c8d0dc;border-radius:8px;background:#fff;color:#172235;font:700 10px Segoe UI,sans-serif;cursor:pointer;line-height:1.15;padding:4px 7px}.controlBtn.active{background:#111c2b;color:#fff;border-color:#111c2b}
.controlBtn:disabled{opacity:.45;cursor:not-allowed}
.rangeRow{grid-column:1/-1;display:grid;grid-template-columns:minmax(0,1fr) 56px;gap:10px;align-items:center;color:#566477;font-size:10.5px}
.rangeLabel{display:flex;flex-direction:column;gap:4px;min-width:0}.rangeLabel span{white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.rangeRow input{width:100%;accent-color:#6676ff}.rangeRow output{font-weight:700;color:#172235;min-width:56px;text-align:right}
.exportRow{grid-column:1/-1;display:grid;grid-template-columns:1fr 1fr;gap:8px}.exportRow select{width:100%;height:32px;border:1px solid #c8d0dc;border-radius:7px;background:#fff;font:600 10.5px Segoe UI,sans-serif;color:#172235;padding:0 7px}
#exportBtn{grid-column:1/-1}
#info{padding:10px 13px;border-top:1px solid #e6eaf0;color:#566477;font-size:10px;line-height:1.48;min-height:80px;background:#fff}
#status{position:fixed;right:18px;bottom:18px;z-index:20;background:rgba(12,20,32,.94);color:#72efb0;padding:9px 12px;border-radius:9px;font:700 11px Segoe UI,sans-serif;letter-spacing:.25px;box-shadow:0 4px 18px rgba(0,0,0,.16)}
</style>
</head>
<body>
<div id="v"></div>
<div id="topbar"><div class="brand">Binding Sites · 3D Surface Viewer</div><div class="ready" id="ready">LOADING</div></div>
<div id="panel">
  <div id="panelHeader">
    <div id="title">P2Rank binding pockets</div>
    <div id="subtitle">All predicted sites are loaded. Select a pocket to highlight its contact residues. Use the toggle to show every predicted site together.</div>
  </div>
  <button id="allBtn" type="button">SHOW ALL POCKETS</button>
  <div id="siteList"></div>
  <div class="controls">
    <div class="sectionLabel">3D representation</div>
    <div class="checkRow">
      <label class="checkCard" id="surfaceCard"><input id="surfaceModel" type="checkbox" checked> <span>Protein surface model</span></label>
      <label class="checkCard" id="ribbonCard"><input id="ribbonModel" type="checkbox"> <span>Protein ribbon (uniform)</span></label>
    </div>
    <div class="sectionLabel">P2Rank</div>
    <button class="controlBtn active" id="surfaceColorBtn" type="button">POCKET SURFACE COLOUR: ON</button>
    <button class="controlBtn active" id="circleBtn" type="button">POCKET CIRCLES: ON</button>
    <div class="sectionLabel">Surface controls</div>
    <div class="rangeRow"><div class="rangeLabel"><span>Protein surface opacity</span><input id="surfaceOpacity" type="range" min="0.10" max="1" step="0.05" value="1"></div><output id="surfaceOpacityValue">100%</output></div>
    <div class="sectionLabel">Pocket circle controls</div>
    <div class="rangeRow"><div class="rangeLabel"><span>Pocket circle opacity</span><input id="circleOpacity" type="range" min="0.00" max="1" step="0.05" value="1"></div><output id="circleOpacityValue">100%</output></div>
    <div class="rangeRow"><div class="rangeLabel"><span>Pocket circle size</span><input id="circleSize" type="range" min="0.70" max="1.80" step="0.05" value="1.00"></div><output id="circleSizeValue">100%</output></div>
    <div class="sectionLabel">Image export</div>
    <div class="exportRow"><select id="imageFormat" aria-label="Image format"><option value="png">PNG</option><option value="jpeg">JPEG</option><option value="webp">WebP</option></select><select id="imageDpi" aria-label="Image DPI"><option value="150">150 DPI</option><option value="300" selected>300 DPI</option><option value="600">600 DPI</option><option value="1200">1200 DPI</option><option value="2400">2400 DPI</option></select></div>
    <button id="exportBtn" class="controlBtn" type="button">SAVE IMAGE</button>
  </div>
  <div id="info">Protein surface and ribbon are independent. P2Rank pocket colouring affects only the predicted contact-residue surface patches. Surface controls are available when the protein surface model is enabled.</div>
</div>
<div id="status">INITIALIZING 3D VIEW</div>
<script>
window.ELB_SITE=__SITE_DATA__;
let viewer=null;
let model=null;
let activeMode="single";
let surfaceEnabled=true;
let ribbonEnabled=false;
let surfaceOpacity=1.0;
let circleOpacity=1.0;
let circleSize=1.0;
let pocketColors=true;
let showCircles=true;
let rebuildToken=0;
const palette=["#e5484d","#f08c2e","#3b82f6","#18a56b","#a855f7","#e11d8d","#0891b2","#ca8a04"];
const BASE_SURFACE="#d7dbe1";
const RIBBON_COLOR="#7f8ea3";
function $(id){return document.getElementById(id)}
function isolateViewerFromPanel(){
  // The panel is above the 3Dmol canvas and must receive its own pointer/click events.
}
function esc(v){return String(v??"").replace(/[&<>\"']/g,c=>({"&":"&amp;","<":"&lt;",">":"&gt;",'\"':"&quot;","'":"&#39;"})[c])}
function fmt(v,n){return Number.isFinite(Number(v))?Number(v).toFixed(n):"—"}
function siteColor(rank){return palette[(Math.max(1,Number(rank))-1)%palette.length]}
function siteByRank(rank){return (ELB_SITE.pockets||[]).find(p=>Number(p.rank)===Number(rank))||null}
function residueSpecs(text){return String(text||"").split(/\s+/).filter(Boolean).map(s=>{const i=s.lastIndexOf("_");if(i>0){const chain=s.slice(0,i);const resi=Number.parseInt(s.slice(i+1),10);return Number.isFinite(resi)?{chain,resi}:null}const resi=Number.parseInt(s,10);return Number.isFinite(resi)?{resi}:null}).filter(Boolean)}
function groupedResidues(text){const m=new Map();residueSpecs(text).forEach(q=>{const c=q.chain||"";if(!m.has(c))m.set(c,[]);m.get(c).push(q.resi)});return m}
function selectionForGroup(chain,resis){return chain?{chain,resi:[...new Set(resis)],hetflag:false}:{resi:[...new Set(resis)],hetflag:false}}
function proteinSelection(){return {hetflag:false}}
function removeVisualOverlays(){if(!viewer)return;viewer.removeAllShapes();viewer.removeAllLabels()}
function resetSurfaceColours(){
  if(!model)return;
  model.selectedAtoms(proteinSelection()).forEach(a=>{
    a.color=BASE_SURFACE;
    a.surfaceColor=BASE_SURFACE;
  });
}
function pocketSelectionsForVisible(){
  const out=[];
  const visibleAll=activeMode==="all",selected=Number(ELB_SITE.selectedRank);
  (ELB_SITE.pockets||[]).forEach(p=>{
    if(!visibleAll&&Number(p.rank)!==selected)return;
    const col=siteColor(p.rank);
    groupedResidues(p.residues).forEach((resis,chain)=>{
      const sel=selectionForGroup(chain,resis);
      out.push({sel,col});
    });
  });
  return out;
}
function applyRibbon(){
  if(!model)return;
  model.setStyle(proteinSelection(),{cartoon:{hidden:!ribbonEnabled,color:RIBBON_COLOR,opacity:1,quality:12,ribbon:false,arrows:true,width:1.0,thickness:0.65}});
}
function pocketRadius(p){
  if(!model)return 7.0*circleSize;
  const c={x:Number(p.x),y:Number(p.y),z:Number(p.z)};let maxd=0;
  groupedResidues(p.residues).forEach((resis,chain)=>model.selectedAtoms(selectionForGroup(chain,resis)).forEach(a=>{
    if(Number.isFinite(Number(a.x)))maxd=Math.max(maxd,Math.hypot(a.x-c.x,a.y-c.y,a.z-c.z));
  }));
  return Math.max(5.5,Math.min(16.0,maxd+2.5))*circleSize;
}
function addPocketCircles(){
  if(!showCircles)return;
  const visibleAll=activeMode==="all",selected=Number(ELB_SITE.selectedRank);
  (ELB_SITE.pockets||[]).forEach(p=>{
    if(!visibleAll&&Number(p.rank)!==selected)return;
    const c={x:Number(p.x),y:Number(p.y),z:Number(p.z)},col=siteColor(p.rank),r=pocketRadius(p),isActive=visibleAll||Number(p.rank)===selected;
    const alpha=isActive?circleOpacity:Math.max(0,circleOpacity*0.35);
    viewer.addSphere({center:c,radius:r,color:col,opacity:alpha,wireframe:false});
    viewer.addSphere({center:c,radius:r,color:col,opacity:alpha,wireframe:true,lineWidth:1.5});
    if(isActive)viewer.addLabel("Pocket "+p.rank,{position:c,backgroundColor:col,fontColor:"white",fontSize:12,borderThickness:0,inFront:true});
  });
}
function updateSurfaceControlState(){
  const disabled=!surfaceEnabled;
  $("surfaceColorBtn").disabled=disabled;
  $("surfaceOpacity").disabled=disabled;
  $("surfaceCard").classList.toggle("disabled",false);
  $("surfaceColorBtn").title=disabled?"Enable Protein surface model first":"Toggle P2Rank contact-residue surface colours";
  $("surfaceOpacity").title=disabled?"Enable Protein surface model first":"Protein molecular-surface opacity";
}
function updateUI(){
  document.querySelectorAll('.site').forEach(el=>el.classList.toggle('active',activeMode!=="all"&&Number(el.dataset.rank)===Number(ELB_SITE.selectedRank)));
  $('allBtn').classList.toggle('active',activeMode==="all");
  $('allBtn').textContent=activeMode==="all"?"SHOW SELECTED POCKET":"SHOW ALL POCKETS";
  $('surfaceModel').checked=surfaceEnabled;
  $('ribbonModel').checked=ribbonEnabled;
  $('surfaceColorBtn').textContent="POCKET SURFACE COLOUR: "+(pocketColors?"ON":"OFF");
  $('surfaceColorBtn').classList.toggle('active',pocketColors);
  $('circleBtn').textContent="POCKET CIRCLES: "+(showCircles?"ON":"OFF");
  $('circleBtn').classList.toggle('active',showCircles);
  $('surfaceOpacityValue').textContent=Math.round(surfaceOpacity*100)+"%";
  $('circleOpacityValue').textContent=Math.round(circleOpacity*100)+"%";
  $('circleSizeValue').textContent=Math.round(circleSize*100)+"%";
  updateSurfaceControlState();
  $('status').textContent=activeMode==="all"?"ALL BINDING SITES READY":"POCKET "+ELB_SITE.selectedRank+" READY";
}
function renderScene(fit){
  if(!viewer||!model)return;
  const token=++rebuildToken;
  const savedView=(!fit&&viewer.getView)?viewer.getView():null;
  removeVisualOverlays();
  viewer.removeAllSurfaces();
  resetSurfaceColours();
  applyRibbon();
  if(surfaceEnabled){
    viewer.addSurface($3Dmol.SurfaceType.MS,{opacity:surfaceOpacity,wireframe:false,onesided:false,probeRadius:1.4,color:BASE_SURFACE},proteinSelection(),proteinSelection());
    if(pocketColors){
      pocketSelectionsForVisible().forEach(({sel,col})=>viewer.addSurface($3Dmol.SurfaceType.MS,{opacity:surfaceOpacity,wireframe:false,onesided:false,probeRadius:1.4,color:col},sel,proteinSelection()));
    }
  }
  addPocketCircles();
  updateUI();
  setTimeout(()=>{
    if(token!==rebuildToken)return;
    if(savedView&&viewer.setView) viewer.setView(savedView);
    else if(fit&&activeMode!=="all"){
      const p=siteByRank(ELB_SITE.selectedRank);
      if(p){viewer.center({x:Number(p.x),y:Number(p.y),z:Number(p.z)});viewer.zoom(1.45);}
    }else viewer.zoomTo(proteinSelection());
    viewer.render();
  },220);
}
function selectPocket(rank){activeMode="single";ELB_SITE.selectedRank=Number(rank);renderScene(true)}
function toggleAll(){activeMode=activeMode==="all"?"single":"all";renderScene(activeMode!=="all")}
function buildPanel(){
  const list=$('siteList');list.innerHTML="";
  (ELB_SITE.pockets||[]).forEach(p=>{
    const b=document.createElement('button');b.type='button';b.className='site';b.dataset.rank=p.rank;
    b.innerHTML="<div class='siteTop'><span class='swatch' style='background:"+siteColor(p.rank)+"'></span><span class='siteName'>"+esc(p.name||('Pocket '+p.rank))+"</span><span class='siteRank'>#"+esc(p.rank)+"</span></div><div class='siteMeta'><span>Score <b>"+fmt(p.score,3)+"</b></span><span>Prob. <b>"+(p.probability==null?'—':fmt(p.probability,3))+"</b></span></div>";
    b.onclick=e=>{e.preventDefault();e.stopPropagation();selectPocket(p.rank)};list.appendChild(b);
  });
  $('allBtn').onclick=e=>{e.preventDefault();e.stopPropagation();toggleAll();};
  $('surfaceModel').onchange=e=>{surfaceEnabled=!!e.target.checked;renderScene(false)};
  $('ribbonModel').onchange=e=>{ribbonEnabled=!!e.target.checked;renderScene(false)};
  $('surfaceColorBtn').onclick=e=>{e.preventDefault();e.stopPropagation();if(!surfaceEnabled)return;pocketColors=!pocketColors;renderScene(false)};
  $('circleBtn').onclick=e=>{e.preventDefault();e.stopPropagation();showCircles=!showCircles;renderScene(false)};
  let surfaceTimer=null;
  $('surfaceOpacity').oninput=e=>{if(!surfaceEnabled)return;surfaceOpacity=Math.max(.10,Math.min(1,Number(e.target.value)));$('surfaceOpacityValue').textContent=Math.round(surfaceOpacity*100)+"%";clearTimeout(surfaceTimer);surfaceTimer=setTimeout(()=>renderScene(false),100)};
  $('surfaceOpacity').onchange=()=>{if(surfaceEnabled)renderScene(false)};
  $('circleOpacity').oninput=e=>{circleOpacity=Math.max(0,Math.min(1,Number(e.target.value)));$('circleOpacityValue').textContent=Math.round(circleOpacity*100)+"%";if(viewer)renderScene(false)};
  $('circleSize').oninput=e=>{circleSize=Math.max(.70,Math.min(1.80,Number(e.target.value)));$('circleSizeValue').textContent=Math.round(circleSize*100)+"%";if(viewer)renderScene(false)};
  $('exportBtn').onclick=exportImage;
}
function crc32(bytes){let c=0xffffffff;for(const b of bytes){c^=b;for(let k=0;k<8;k++)c=(c>>>1)^((c&1)?0xedb88320:0);}return(c^0xffffffff)>>>0}
function pngWithDpi(dataUrl,dpi){
  if(!/^data:image\/png;base64,/i.test(dataUrl))return dataUrl;
  const raw=atob(dataUrl.split(',')[1]),bytes=new Uint8Array(raw.length);for(let i=0;i<raw.length;i++)bytes[i]=raw.charCodeAt(i);
  const ppm=Math.max(1,Math.round(dpi/0.0254)),chunks=[bytes.slice(0,8)];let off=8,inserted=false;
  while(off+8<=bytes.length){const len=new DataView(bytes.buffer).getUint32(off),end=off+12+len,type=String.fromCharCode(...bytes.slice(off+4,off+8));
    if(!inserted&&type==='IDAT'){const data=new Uint8Array(9),dv=new DataView(data.buffer);dv.setUint32(0,ppm);dv.setUint32(4,ppm);data[8]=1;const t=new TextEncoder().encode('pHYs'),body=new Uint8Array(13);body.set(t);body.set(data,4);const chunk=new Uint8Array(21),cv=new DataView(chunk.buffer);cv.setUint32(0,9);chunk.set(body,4);cv.setUint32(17,crc32(body));chunks.push(chunk);inserted=true;}
    chunks.push(bytes.slice(off,end));off=end;}
  let total=0;chunks.forEach(c=>total+=c.length);const out=new Uint8Array(total);let pos=0;chunks.forEach(c=>{out.set(c,pos);pos+=c.length});let str='';for(let i=0;i<out.length;i+=0x8000)str+=String.fromCharCode(...out.subarray(i,Math.min(i+0x8000,out.length)));return'data:image/png;base64,'+btoa(str);
}
function addPocketCirclesTo(ev,radiusModel){
  if(!showCircles)return;
  const visibleAll=activeMode==="all",selected=Number(ELB_SITE.selectedRank);
  (ELB_SITE.pockets||[]).forEach(p=>{
    if(!visibleAll&&Number(p.rank)!==selected)return;
    const c={x:Number(p.x),y:Number(p.y),z:Number(p.z)},col=siteColor(p.rank);
    let r=7.0*circleSize;
    if(radiusModel){let maxd=0;groupedResidues(p.residues).forEach((resis,chain)=>radiusModel.selectedAtoms(selectionForGroup(chain,resis)).forEach(a=>{if(Number.isFinite(Number(a.x)))maxd=Math.max(maxd,Math.hypot(a.x-c.x,a.y-c.y,a.z-c.z));}));r=Math.max(5.5,Math.min(16.0,maxd+2.5))*circleSize;}
    const alpha=visibleAll||Number(p.rank)===selected?circleOpacity:Math.max(0,circleOpacity*0.35);
    ev.addSphere({center:c,radius:r,color:col,opacity:alpha,wireframe:false});
    ev.addSphere({center:c,radius:r,color:col,opacity:alpha,wireframe:true,lineWidth:1.5});
    if(visibleAll||Number(p.rank)===selected)ev.addLabel("Pocket "+p.rank,{position:c,backgroundColor:col,fontColor:"white",fontSize:12,borderThickness:0,inFront:true});
  });
}
function buildExportScene(ev,savedView){
  const em=ev.addModel(ELB_SITE.pdb,'pdb');
  em.setStyle({hetflag:true},{line:{hidden:true},stick:{hidden:true},sphere:{hidden:true},cartoon:{hidden:true}});
  em.setStyle({hetflag:false},{line:{hidden:true},stick:{hidden:true},sphere:{hidden:true},cartoon:{hidden:true}});
  if(surfaceEnabled){
    ev.addSurface($3Dmol.SurfaceType.MS,{opacity:surfaceOpacity,wireframe:false,onesided:false,probeRadius:1.4,color:BASE_SURFACE},{model:0,hetflag:false},{model:0,hetflag:false});
    if(pocketColors)pocketSelectionsForVisible().forEach(({sel,col})=>ev.addSurface($3Dmol.SurfaceType.MS,{opacity:surfaceOpacity,wireframe:false,onesided:false,probeRadius:1.4,color:col},sel,{model:0,hetflag:false}));
  }
  if(ribbonEnabled)em.setStyle(proteinSelection(),{cartoon:{hidden:false,color:RIBBON_COLOR,opacity:1,quality:12,ribbon:false,arrows:true,width:1.0,thickness:0.65}});
  addPocketCirclesTo(ev,model);
  if(savedView&&ev.setView)ev.setView(savedView);else ev.zoomTo(proteinSelection());
  ev.render();
  return em;
}
async function exportImage(){
  if(!viewer||!model)return;
  const format=$('imageFormat').value,dpi=Number($('imageDpi').value||300);
  if(!Number.isFinite(dpi)||dpi<72||dpi>2400){alert('Enter a PNG DPI between 72 and 2400.');return}
  const baseW=Math.max(1000,$('v').clientWidth||1200),baseH=Math.max(700,$('v').clientHeight||800),scale=dpi/96,maxPixels=120000000;
  let w=Math.round(baseW*scale),h=Math.round(baseH*scale);if(w*h>maxPixels){const limiter=Math.sqrt(maxPixels/(w*h));w=Math.max(1,Math.floor(w*limiter));h=Math.max(1,Math.floor(h*limiter));}
  $('status').textContent=`RENDERING ${dpi} DPI — ${w}×${h}px…`;
  const savedView=viewer.getView?viewer.getView():null,holder=document.createElement('div');
  holder.style.cssText=`position:fixed;left:-20000px;top:0;width:${w}px;height:${h}px;background:#f7f9fc`;document.body.appendChild(holder);
  try{
    const ev=$3Dmol.createViewer(holder,{backgroundColor:'#f7f9fc',backgroundAlpha:1,antialias:true,preserveDrawingBuffer:true,disableFog:true,orthographic:true,ambientOcclusion:{strength:1.6,radius:5.5}});
    if(ev.setDefaultCartoonQuality)ev.setDefaultCartoonQuality(12);if(ev.setSyncSurface)ev.setSyncSurface(false);
    buildExportScene(ev,savedView);await new Promise(r=>setTimeout(r,700));
    const uri=ev.pngURI?ev.pngURI():null;if(!uri)throw new Error('The 3D viewer did not provide an image.');
    const img=new Image();img.src=uri;await new Promise((res,rej)=>{img.onload=res;img.onerror=()=>rej(new Error('Rendered image could not be read.'))});
    const c=document.createElement('canvas');c.width=w;c.height=h;const ctx=c.getContext('2d',{alpha:false});ctx.imageSmoothingEnabled=true;ctx.imageSmoothingQuality='high';ctx.fillStyle='#f7f9fc';ctx.fillRect(0,0,w,h);ctx.drawImage(img,0,0,w,h);
    let data;if(format==='png')data=pngWithDpi(c.toDataURL('image/png'),dpi);else data=c.toDataURL(format==='jpeg'?'image/jpeg':'image/webp',.97);
    const ext=format==='jpeg'?'jpg':format,a=document.createElement('a');a.href=data;a.download=`ELB_Binding_Sites_${dpi}dpi.${ext}`;document.body.appendChild(a);a.click();a.remove();
    $('status').textContent=`IMAGE SAVED — ${dpi} DPI (${w}×${h}px)`;ev.clear();
  }catch(e){console.error(e);$('status').textContent='IMAGE EXPORT ERROR';alert('Image export failed: '+e.message)}finally{holder.remove();}
}
function init(){
  try{
    if(window.ELB_3DMOL_ERROR||typeof $3Dmol==='undefined')throw new Error('3Dmol.js could not be loaded. Check internet access and reopen the viewer.');
    viewer=$3Dmol.createViewer($('v'),{backgroundColor:'#f7f9fc',backgroundAlpha:1,antialias:true,preserveDrawingBuffer:true,disableFog:true,orthographic:true,ambientOcclusion:{strength:1.6,radius:5.5}});
    viewer.setDefaultCartoonQuality(12);if(viewer.setSyncSurface)viewer.setSyncSurface(false);if(viewer.setViewStyle)viewer.setViewStyle({style:'ambientOcclusion',strength:1.6,radius:5.5});
    model=viewer.addModel(ELB_SITE.pdb,'pdb');
    if(!model||!model.selectedAtoms||model.selectedAtoms({}).length===0)throw new Error('No atoms found in the prepared receptor.');
    model.setStyle({hetflag:true},{line:{hidden:true},stick:{hidden:true},sphere:{hidden:true},cartoon:{hidden:true}});
    model.setStyle({hetflag:false},{line:{hidden:true},stick:{hidden:true},sphere:{hidden:true},cartoon:{hidden:true}});
    $('surfaceOpacity').value='1';surfaceOpacity=1.0;
    $('circleOpacity').value='1';circleOpacity=1.0;
    buildPanel();
    renderScene(false);$('ready').textContent='BINDING SITES READY';
  }catch(e){console.error(e);$('status').textContent='VIEWER ERROR';$('ready').textContent='ERROR';alert(e.message)}
}
function waitFor3Dmol(){if(window.ELB_3DMOL_READY&&typeof $3Dmol!=='undefined'){init();return}if(window.ELB_3DMOL_ERROR){init();return}setTimeout(waitFor3Dmol,100)}
waitFor3Dmol();
</script>
</body>
</html>

""";

        html = html.Replace("__SITE_DATA__", siteData, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(dir, "index.html"), html, Encoding.UTF8);

        var f = new Form
        {
            Text = $"ELB DockTool {Program.AppVersion} — Binding Site Viewer",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(1450, 900),
            MinimumSize = new Size(1100, 700),
            BackColor = Bg
        };
        var web = new WebView2 { Dock = DockStyle.Fill };
        f.Controls.Add(web);
        f.Tag = "ELB_BINDING_SITE_VIEWER_SESSION";
        Task initializationTask = Task.CompletedTask;
        Task cleanupTask = Task.CompletedTask;
        bool formClosed = false;

        f.FormClosed += (_, _) =>
        {
            formClosed = true;
            cleanupTask = CleanupViewerSessionAsync();
            bindingSiteViewerCleanupTasks[f] = cleanupTask;
        };
        f.Shown += (_, _) => { initializationTask = InitializeViewerAsync(); };
        f.Show(this);

        async Task InitializeViewerAsync()
        {
            try
            {
                await web.EnsureCoreWebView2Async();
                if (formClosed || f.IsDisposed) return;
                web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                web.CoreWebView2.Settings.AreDevToolsEnabled = false;

                // Do NOT use NavigateToString here. WebView2 limits NavigateToString
                // HTML content to 2 MB, and this viewer embeds the complete prepared
                // receptor PDB in the page data. Larger PDB files therefore throw:
                // "Value does not fall within the expected range."
                // Serve the generated viewer directory through a local virtual host
                // instead. This also lets the page load its external 3Dmol.js script.
                const string viewerHost = "binding-site-viewer.elb-docktool";
                web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    viewerHost,
                    dir,
                    CoreWebView2HostResourceAccessKind.Allow);
                web.CoreWebView2.Navigate($"https://{viewerHost}/index.html");
            }
            catch (Exception ex)
            {
                if (!formClosed && !f.IsDisposed)
                    MessageBox.Show(f, ex.Message, "Binding Site Viewer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        async Task CleanupViewerSessionAsync()
        {
            try
            {
                // Ensure WebView2 initialization has stopped before deleting its backing files.
                try { await initializationTask; } catch { }
                try { web.Dispose(); } catch { }
                try
                {
                    if (Directory.Exists(dir))
                        await Task.Run(() => Directory.Delete(dir, true));
                }
                catch { }
            }
            finally
            {
                bindingSiteViewerCleanupTasks.Remove(f);
            }
        }
    }

    void OpenOverallToolSetup(bool bindingSiteFocus = false)
    {
        foreach (Form f in Application.OpenForms) if (f is ToolDependencySetupForm e && !e.IsDisposed) { e.BringToFront(); e.Activate(); return; }
        var setup = new ToolDependencySetupForm(Bg, PanelBg, Panel2, Border, Purple, TextColor, Muted, Green, Red, bindingSiteFocus);
        setup.SetupCompleted += async () =>
        {
            Config = AppServices.LoadConfig();
            await RefreshMeekoAvailabilityAsync();
            await RefreshPdbFixerStatusAsync();
            await RefreshToolStatusAsync();
            if (settingsMeekoPythonBox != null && !settingsMeekoPythonBox.IsDisposed)
                settingsMeekoPythonBox.Text = Config.MeekoPythonPath;
        };
        setup.Show(this);
    }

    Panel BuildSettings()
    {
        var p = PageBase();
        var card = Card("Settings");
        card.Height = 780;

        var vina = Box(900);
        var split = Box(900);
        var babel = Box(900);
        var meekoPython = Box(900);
        var p2rankRoot = Box(900);
        var p2rankJava = Box(900);
        var output = Box(900);

        vina.Text = EffectiveVinaPath();
        split.Text = EffectiveVinaSplitPath();
        babel.Text = string.IsNullOrWhiteSpace(Config.OpenBabelPath) ? AppServices.DetectExecutable("obabel.exe") : Config.OpenBabelPath;
        meekoPython.Text = string.IsNullOrWhiteSpace(Config.MeekoPythonPath) ? (meekoPythonDisplay ?? "") : Config.MeekoPythonPath;
        settingsMeekoPythonBox = meekoPython;
        p2rankRoot.Text = string.IsNullOrWhiteSpace(Config.P2RankRoot) ? P2RankService.Root : Config.P2RankRoot;
        p2rankJava.Text = string.IsNullOrWhiteSpace(Config.P2RankJavaPath) ? P2RankService.FindBundledJava() : Config.P2RankJavaPath;
        output.Text = Config.OutputFolder;

        var boxes = new[] { vina, split, babel, meekoPython, p2rankRoot, p2rankJava, output };
        var labels = new[] {
            "AutoDock Vina (vina.exe)",
            "vina_split.exe",
            "Open Babel (obabel.exe)",
            "Python interpreter for Meeko (python.exe)",
            "P2Rank installation path",
            "P2Rank Java runtime",
            "Default output folder"
        };

        // Build each settings row as a stable label + input + action + clear group.
        // The previous implementation positioned buttons from card.ClientSize before
        // the card had been laid out, which produced negative/off-screen locations.
        int y = 50;
        var actionButtons = new List<Button>();
        var clearButtons = new List<Button>();
        for (int i = 0; i < boxes.Length; i++)
        {
            var label = L(labels[i], 22, y);
            label.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card.Controls.Add(label);

            boxes[i].Location = new Point(22, y + 23);
            boxes[i].Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            boxes[i].Width = 820;
            card.Controls.Add(boxes[i]);

            int index = i;
            var actionText = index switch
            {
                4 => "BROWSE",
                5 => "BROWSE",
                6 => "BROWSE",
                _ => "BROWSE"
            };
            var action = MakeButton(actionText, 105, 32, Panel2, TextColor);
            action.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            card.Controls.Add(action);
            actionButtons.Add(action);

            var clear = MakeButton("CLEAR", 80, 32, Panel2, TextColor);
            clear.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            card.Controls.Add(clear);
            clearButtons.Add(clear);

            if (index == 4 || index == 5)
            {
                boxes[index].ReadOnly = true;
                boxes[index].BackColor = Panel2;
            }

            action.Click += async (_, _) =>
            {
                if (index == 0 || index == 1 || index == 2 || index == 3 || index == 5)
                {
                    string fileName = index switch
                    {
                        0 => "vina.exe",
                        1 => "vina_split.exe",
                        2 => "obabel.exe",
                        3 => "python.exe",
                        _ => "java.exe"
                    };
                    string title = $"Select {fileName}";
                    string filter = $"{fileName}|{fileName}|Executable|*.exe|All files|*.*";
                    using var d = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true, Multiselect = false };
                    if (d.ShowDialog() == DialogResult.OK)
                        boxes[index].Text = Path.GetFullPath(d.FileName);
                }
                else if (index == 4)
                {
                    using var d = new FolderBrowserDialog
                    {
                        Description = "Select the P2Rank installation folder.",
                        UseDescriptionForTitle = true
                    };
                    if (d.ShowDialog() == DialogResult.OK)
                        boxes[index].Text = d.SelectedPath;
                }
                else if (index == 6)
                {
                    using var d = new FolderBrowserDialog
                    {
                        Description = "Select the default output folder.",
                        UseDescriptionForTitle = true
                    };
                    if (d.ShowDialog() == DialogResult.OK)
                        boxes[index].Text = d.SelectedPath;
                }
            };

            clear.Click += (_, _) =>
            {
                boxes[index].Clear();
                if (index == 0) Config.VinaPath = File.Exists(Path.Combine(AppServices.BaseDir, "vina.exe")) ? "vina.exe" : "";
                else if (index == 1) Config.VinaSplitPath = File.Exists(Path.Combine(AppServices.BaseDir, "vina_split.exe")) ? "vina_split.exe" : "";
                else if (index == 2) Config.OpenBabelPath = "";
                else if (index == 3) Config.MeekoPythonPath = "";
                else if (index == 4) Config.P2RankRoot = "";
                else if (index == 5) Config.P2RankJavaPath = "";
                else if (index == 6) Config.OutputFolder = "";
                AppServices.SaveConfig(Config);
                _ = RefreshToolStatusAsync();
            };

            y += 72;
        }

        void LayoutSettingsRows()
        {
            int right = Math.Max(760, card.ClientSize.Width - 22);
            int clearRight = right;
            int actionRight = clearRight - 88;
            int inputRight = actionRight - 112;

            for (int i = 0; i < boxes.Length; i++)
            {
                int rowY = 50 + (i * 72);
                boxes[i].Width = Math.Max(420, inputRight - 22);
                boxes[i].Left = 22;
                boxes[i].Top = rowY + 23;

                actionButtons[i].Left = inputRight + 8;
                actionButtons[i].Top = rowY + 19;
                actionButtons[i].Width = 105;
                actionButtons[i].Height = 32;

                clearButtons[i].Left = actionRight + 8;
                clearButtons[i].Top = rowY + 19;
                clearButtons[i].Width = 80;
                clearButtons[i].Height = 32;
            }
        }

        card.Resize += (_, _) => LayoutSettingsRows();
        card.PerformLayout();
        LayoutSettingsRows();

        var save = MakeButton("SAVE SETTINGS", 180, 42, Purple, Color.White);
        save.Location = new Point(22, y + 4);
        save.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        save.Click += (_, _) =>
        {
            Config.VinaPath = boxes[0].Text.Trim();
            Config.VinaSplitPath = boxes[1].Text.Trim();
            Config.OpenBabelPath = boxes[2].Text.Trim();
            Config.MeekoPythonPath = boxes[3].Text.Trim();
            Config.P2RankRoot = boxes[4].Text.Trim();
            Config.P2RankJavaPath = boxes[5].Text.Trim();
            Config.OutputFolder = boxes[6].Text.Trim();
            AppServices.SaveConfig(Config);
            _ = RefreshToolStatusAsync();
            MessageBox.Show("Settings saved.", "ELB DockTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        card.Controls.Add(save);

        p.Controls.Add(card);
        return p;
    }

    Panel BuildAbout()
    {
        var p = PageBase();
        var card = Card("About ELB-DockTool");
        card.Height = 760;

        var about = new RichTextBox
        {
            Location = new Point(24, 68),
            Size = new Size(Math.Max(700, card.ClientSize.Width - 48), 660),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom,
            ReadOnly = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.White,
            ForeColor = TextColor,
            Font = new Font("Segoe UI", 10.5F),
            DetectUrls = true,
            ScrollBars = RichTextBoxScrollBars.Vertical
        };

        about.Text = "About ELB-DockTool\r\n\r\n" +
            "ELB-DockTool is a Windows workstation for molecular docking and computer-aided drug discovery.\r\n\r\n" +
            "CORE CAPABILITIES\r\n\r\n" +
            "• Receptor inspection and preparation (PDB fixing, binding-site and grid setup)\r\n" +
            "• Binding-site prediction via P2Rank\r\n" +
            "• Ligand preparation and docking with AutoDock Vina and integrated tools\r\n" +
            "• 3D pose visualization and protein–ligand interaction analysis\r\n" +
            "• Phytochemical and compound research using the bundled IMPPAT collection and supported scientific databases\r\n\r\n" +
            "Version: v1.2.1\r\n\r\n" +
            "LICENSE NOTICE\r\n\r\n" +
            "Third-party scientific/docking components (AutoDock Vina, P2Rank, 3Dmol.js, etc.) remain under their own licenses; ELB-DockTool does not relicense them.";

        card.Controls.Add(about);
        p.Controls.Add(card);
        return p;
    }

    async Task RefreshMeekoAvailabilityAsync()
    {
        try
        {
            var resolved = await ResolveMeekoPythonAsync();
            meekoAvailable = resolved.HasMeeko && !string.IsNullOrWhiteSpace(resolved.Python);
            meekoPythonDisplay = resolved.Python ?? "";
            if (meekoAvailable)
            {
                Config.MeekoPythonPath = resolved.Python;
                AppServices.SaveConfig(Config);
                if (receptorPreparationStatusLabel != null)
                {
                    receptorPreparationStatusLabel.Text = "READY — Meeko available";
                    receptorPreparationStatusLabel.ForeColor = Green;
                }
            }
            else
            {
                if (receptorPreparationStatusLabel != null)
                {
                    receptorPreparationStatusLabel.Text = "SETUP NEEDED — Meeko unavailable";
                    receptorPreparationStatusLabel.ForeColor = Color.Gold;
                }
            }
        }
        catch
        {
            meekoAvailable = false;
            meekoPythonDisplay = "";
            if (receptorPreparationStatusLabel != null)
            {
                receptorPreparationStatusLabel.Text = "SETUP NEEDED — Meeko unavailable";
                receptorPreparationStatusLabel.ForeColor = Color.Gold;
            }
        }
    }

    async Task RefreshToolStatusAsync()
    {
        await RefreshMeekoAvailabilityAsync();
        await RefreshPdbFixerStatusAsync();
        RefreshDashboardStatus();
        // PDBFixer is an optional repair stage; its absence must not block normal docking.
        bool all = ToolEntries().Where(x => !x.name.StartsWith("PDBFixer", StringComparison.OrdinalIgnoreCase) && !x.name.Contains("optional", StringComparison.OrdinalIgnoreCase)).All(x => x.ok);
        readyLabel.Text = all ? "● READY" : "● SETUP NEEDED";
        readyLabel.ForeColor = all ? Green : Color.Gold;
    }

    void RefreshDashboardStatus()
    {
        if (dashboardStatusFlow == null) return;
        dashboardStatusFlow.Controls.Clear();
        foreach (var (name, ok) in ToolEntries()) dashboardStatusFlow.Controls.Add(StatusChip(name, ok));
    }

    void ClearResultsGrid()
    {
        if (!pages.TryGetValue("Results", out var page)) return;
        var grid = page.Controls.Find("resultsGrid", true).FirstOrDefault() as DataGridView;
        if (grid == null) return;
        grid.DataSource = null;
        grid.Rows.Clear();
    }

    async Task ClearAllToolDataAsync()
    {
        bool taskRunning = vinaRunCts != null || bindingSiteRunCts != null || converterRunCts != null ||
                           resultsRunCts != null || phytochemicalFilterCts != null ||
                           phytochemicalSendAllCts != null || phytochemicalDownloadCts != null ||
                           validationRunCts != null || activeValidationTask != null ||
                           jarvis?.IsProjectDataWriteActive == true;
        if (taskRunning)
        {
            MessageBox.Show(
                this,
                "A docking, conversion, validation, binding-site, phytochemical, or JARVIS file-writing task is still running.\n\nStop or allow the active task to finish, then use CLEAR DATA again. No files were deleted.",
                "CLEAR DATA", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string baseDir = Path.GetFullPath(AppServices.BaseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string configuredOutput = AppServices.Resolve(Config.OutputFolder);
        bool externalOutput = !string.IsNullOrWhiteSpace(configuredOutput) &&
            !IsPathInsideDirectory(configuredOutput, baseDir);
        string externalOutputNote = externalOutput
            ? "\n\nYour configured docking output folder is outside the ELB DockTool installation and will be left untouched:\n" + configuredOutput
            : string.Empty;

        DialogResult answer = MessageBox.Show(
            this,
            "CLEAR ALL ELB DOCKTOOL PROJECT DATA?\n\n" +
            "This permanently deletes ELB-managed project files and saved results from:\n" +
            "• Receptors, ligands, phytochemical-library downloads and docking output\n" +
            "• Receptor preparation, docking, validation, converter and JARVIS workspaces\n" +
            "• Binding-site prediction output and temporary viewer sessions\n" +
            "• Locally imported SwissADME reports and IMPPAT structure cache\n" +
            "• Current module selections, displayed results and JARVIS chat history\n\n" +
            "The application, bundled IMPPAT/PK_ADME reference datasets, installed tools and Python environments, saved tool paths, theme, and login password will be preserved so the software remains configured. Original files outside ELB-managed folders are not deleted. Files in custom converter destinations are also left untouched." +
            externalOutputNote +
            "\n\nThis cannot be undone. Continue?",
            "ELB DockTool — Clear Data",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;

        // Pause JARVIS project writes and lock the dashboard so no new operation can
        // recreate files while the global clear operation is running.
        bool wasEnabled = Enabled;
        bool jarvisWritesPaused = false;
        DataClearSummary result = new();
        string failure = "";
        Enabled = false;
        try
        {
            if (jarvis != null)
            {
                await jarvis.PauseAndCancelProjectDataWritesAsync();
                jarvisWritesPaused = true;
            }

        // Close app-owned viewers before clearing their backing workspace files.
        var cleanupTasks = new List<Task>();
        try
        {
            var proteinViewer = activeProteinViewer;
            if (proteinViewer != null && !proteinViewer.IsDisposed)
            {
                try { proteinViewer.Close(); } catch { }
                cleanupTasks.Add(proteinViewer.CleanupTask);
            }
        }
        catch { }

        try
        {
            var gridViewer = activeGrid3DViewer;
            if (gridViewer != null && !gridViewer.IsDisposed)
            {
                try { gridViewer.Close(); } catch { }
                cleanupTasks.Add(gridViewer.CleanupTask);
            }
        }
        catch { }

        try { activeGridSettingsForm?.Close(); } catch { }

        try
        {
            foreach (Form viewer in Application.OpenForms.Cast<Form>()
                .Where(f => string.Equals(f.Tag?.ToString(), "ELB_BINDING_SITE_VIEWER_SESSION", StringComparison.Ordinal))
                .ToList())
            {
                try { viewer.Close(); } catch { }
            }
            cleanupTasks.AddRange(bindingSiteViewerCleanupTasks.Values.ToList());
        }
        catch { }

        try
        {
            foreach (var overlay in Application.OpenForms.OfType<LigandPoseOverlayForm>().ToList())
            {
                try { overlay.Close(); } catch { }
                cleanupTasks.Add(overlay.CleanupTask);
            }
        }
        catch { }

        if (cleanupTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(cleanupTasks.Select(async task =>
                {
                    try { await task.ConfigureAwait(true); } catch { }
                }));
            }
            catch { }
        }

        // Reset every live module state before deleting the persisted files.
        try { clearDockingModuleData?.Invoke(); } catch { }
        try { clearPhytochemicalModuleData?.Invoke(); } catch { }
        try { clearConverterModuleData?.Invoke(); } catch { }
        try { clearBindingSiteModuleData?.Invoke(); } catch { }
        ClearResultsGrid();

        receptorGrids.Clear();
        try { receptorInputControl?.Clear(); } catch { }
        try { bindingSiteReceptorInputControl?.Clear(); } catch { }
        inspectorWorkingPath = null;
        proteinViewerBaselinePath = null;
        proteinViewerRemovedHet.Clear();
        proteinViewerRemovedWater.Clear();
        proteinViewerRemovedChains.Clear();
        jarvisLastPlant = null;
        try { jarvisClearInspector?.Invoke(); } catch { }

        if (vinaMonitorStatus != null)
        {
            vinaMonitorStatus.Text = "● READY — No active docking task";
            vinaMonitorStatus.ForeColor = Green;
        }
        if (vinaMonitorJobs != null) vinaMonitorJobs.Text = "Jobs: 0 / 0";
        if (vinaMonitorLog != null) vinaMonitorLog.Clear();

        try { jarvis?.ClearConversationForGlobalDataReset(); } catch { }

        result = AppDataCleaner.ClearGeneratedData();
        RefreshDashboardStatus();
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        finally
        {
            if (jarvisWritesPaused)
            {
                try { jarvis?.ResumeProjectDataWrites(); } catch { }
            }
            Enabled = wasEnabled;
        }

        if (!string.IsNullOrWhiteSpace(failure))
        {
            MessageBox.Show(this,
                "The CLEAR DATA operation did not finish cleanly. Some locations may already have been cleared.\n\n" + failure,
                "ELB DockTool — Clear Data", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string summary =
            "ELB DockTool project data clear completed.\n\n" +
            $"Removed {result.DeletedDirectories} managed folder(s) and {result.DeletedFiles} temporary file(s).\n\n" +
            "Cleared: saved receptor/ligand files, docking and validation workspaces, converter and phytochemical outputs, binding-site results, imported SwissADME reports, structure cache, live module selections, results table and JARVIS conversation.\n\n" +
            "Preserved: the application, bundled reference databases, installed dependencies, saved tool configuration, theme and login password. Original source files and custom external output destinations were not touched.";

        if (result.Warnings.Count > 0)
        {
            summary += "\n\nSome locations could not be completely cleared:\n• " + string.Join("\n• ", result.Warnings.Take(8));
            if (result.Warnings.Count > 8) summary += $"\n• ...and {result.Warnings.Count - 8} more.";
        }

        MessageBox.Show(this, summary, "ELB DockTool — Clear Data", MessageBoxButtons.OK,
            result.Warnings.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    static bool IsPathInsideDirectory(string candidatePath, string directory)
    {
        try
        {
            string candidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return candidate.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                   candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static void OpenPath(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, Arguments = Q(path) });
                return;
            }
            MessageBox.Show("The selected file or folder does not exist:\n\n" + path, "ELB DockTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex) { MessageBox.Show("Could not open:\n\n" + path + "\n\n" + ex.Message, "ELB DockTool", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    static void OpenFolder(string path) => OpenPath(path);
}

public sealed class LogoPanel : Panel
{
    public bool DarkTheme { get; set; } = false;

    public LogoPanel()
    {
        DoubleBuffered = true;
        BackColor = Color.Transparent;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var c = new Point(38, 37);
        using var p = new Pen(Color.FromArgb(145, 74, 255), 4);
        using var p2 = new Pen(Color.FromArgb(74, 205, 255), 2);
        var pts = new PointF[6];

        for (int i = 0; i < 6; i++)
        {
            double a = Math.PI / 3 * i - Math.PI / 6;
            pts[i] = new PointF(
                c.X + (float)Math.Cos(a) * 27,
                c.Y + (float)Math.Sin(a) * 27);
        }

        e.Graphics.DrawPolygon(p, pts);

        using var dotBrush = new SolidBrush(
            DarkTheme ? Color.White : Color.FromArgb(35, 35, 45));

        for (int i = 0; i < 6; i++)
            e.Graphics.FillEllipse(dotBrush, pts[i].X - 3, pts[i].Y - 3, 6, 6);

        e.Graphics.DrawLine(p2, pts[0], pts[2]);
        e.Graphics.DrawLine(p2, pts[2], pts[4]);
        e.Graphics.DrawLine(p2, pts[4], pts[0]);
    }
}

public sealed class ProgressForm : Form
{
    readonly Label status = new();
    readonly ProgressBar bar = new();
    readonly Action? onCancel;
    public bool Cancelled { get; private set; }
    public ProgressForm(int total, Action? onCancel = null)
    {
        this.onCancel = onCancel;
        Text = "Docking in progress"; StartPosition = FormStartPosition.CenterParent; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false; ClientSize = new Size(520, 150); BackColor = Color.White; ForeColor = Color.Black;
        status.Text = "Preparing…"; status.Location = new Point(22,20); status.AutoSize = true; status.ForeColor = Color.Black; bar.Location = new Point(22,58); bar.Size = new Size(476,22); bar.Maximum = Math.Max(1,total);
        var cancel = new Button { Text="Cancel", Location=new Point(400,98), Size=new Size(98,32) };
        cancel.Click += (_,_) => RequestCancel();
        Controls.AddRange(new Control[]{status,bar,cancel});
    }
    public void RequestCancel()
    {
        if (Cancelled) return;
        Cancelled = true;
        try { onCancel?.Invoke(); } catch { }
    }
    public void Step(string s) { if (InvokeRequired) { BeginInvoke(new Action(()=>Step(s))); return; } status.Text=s; if (bar.Value<bar.Maximum) bar.Value++; }
}



public static class PasswordService
{
    private static string FilePath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ELB_DockTool");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "password.hash");
        }
    }

    // Preserves the existing v1.2.1 password on first run, then stores only a hash.
    public static bool Verify(string password)
    {
        try
        {
            if (!File.Exists(FilePath))
                return password == "ELBIN2026";

            byte[] stored = Convert.FromBase64String(File.ReadAllText(FilePath).Trim());
            byte[] actual = Hash(password);
            return CryptographicOperations.FixedTimeEquals(stored, actual);
        }
        catch { return false; }
    }

    public static void Set(string password)
    {
        File.WriteAllText(FilePath, Convert.ToBase64String(Hash(password)));
    }

    private static byte[] Hash(string password)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(Encoding.UTF8.GetBytes(password ?? ""));
    }
}

public sealed class LoginForm : Form
{
    Color Bg = Color.White;
    Color PanelBg = Color.FromArgb(248, 249, 252);
    Color Panel2 = Color.FromArgb(238, 239, 246);
    Color Border = Color.FromArgb(190, 194, 204);
    Color Purple = Color.FromArgb(145, 74, 255);
    Color TextColor = Color.FromArgb(25, 28, 35);
    Color Muted = Color.FromArgb(90, 96, 108);
    Color Green = Color.FromArgb(50, 220, 145);
    Color Red = Color.FromArgb(255, 92, 108);
    readonly bool darkTheme;
    readonly TextBox password = new();
    readonly PictureBox photo = new();
    readonly Label state = new();

    public LoginForm()
    {
        darkTheme = AppServices.LoadConfig().ThemeDark;
        ApplyLoginPalette();
        Text = $"ELB DockTool {Program.AppVersion} — Secure Access";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(860, 500);
        BackColor = Bg;
        Font = new Font("Segoe UI", 10F);
        DoubleBuffered = true;
        TrySetApplicationIcon();

        var left = new Panel { Location = new Point(30, 30), Size = new Size(350, 440), BackColor = PanelBg };
        left.Paint += (_, e) => DrawMoleculeBackground(e.Graphics, left.ClientRectangle);

        photo.Size = new Size(250, 315);
        photo.Location = new Point(50, 45);
        photo.SizeMode = PictureBoxSizeMode.Zoom;
        photo.BackColor = Bg;
        var photoPath = Path.Combine(AppServices.BaseDir, "assets", "profile.jpg");
        try { if (File.Exists(photoPath)) using (var img = Image.FromFile(photoPath)) photo.Image = new Bitmap(img); } catch { }

        var loginLogo = new LogoPanel { Location = new Point(730, 45), Size = new Size(76, 76), BackColor = Color.Transparent, DarkTheme = darkTheme };
        Controls.Add(loginLogo);

        var title = new Label { Text = "ELB DOCKTOOL", AutoSize = true, ForeColor = Purple,
            Font = new Font("Segoe UI", 21, FontStyle.Bold), Location = new Point(425, 62) };
        var sub = new Label { Text = "Computer-Aided Drug Design",
            AutoSize = true, ForeColor = TextColor, Font = new Font("Segoe UI", 10.5F),
            Location = new Point(427, 108) };

        var creator = new Label { Text = "Created by ELBIN ROSHAK R", AutoSize = false,
            Size = new Size(250, 30), TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Muted, Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            Location = new Point(50, 375) };

        var passLabel = new Label { Text = "Password", AutoSize = true, ForeColor = Muted,
            Location = new Point(427, 180), Font = new Font("Segoe UI", 9.5F, FontStyle.Bold) };
        password.Location = new Point(427, 207);
        password.Size = new Size(365, 36);
        password.BackColor = Color.White;
        password.ForeColor = TextColor;
        password.BorderStyle = BorderStyle.FixedSingle;
        password.UseSystemPasswordChar = true;
        password.Font = new Font("Segoe UI", 11F);
        password.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) Access(); };

        var access = new Button { Text = "ACCESS DOCKTOOL", Location = new Point(427, 260),
            Size = new Size(365, 46), BackColor = Purple, ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            Cursor = Cursors.Hand };

        var changePassword = new Button
        {
            Text = "CHANGE PASSWORD",
            Location = new Point(427, 360),
            Size = new Size(175, 34),
            BackColor = PanelBg,
            ForeColor = TextColor,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        changePassword.Click += (_, _) => ChangePassword();

        var support = new Button
        {
            Text = "CONTACT SUPPORT",
            Location = new Point(617, 360),
            Size = new Size(175, 34),
            BackColor = PanelBg,
            ForeColor = TextColor,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        support.Click += (_, _) => OpenSupportEmail();
        access.FlatAppearance.BorderSize = 0;
        access.Click += (_, _) => Access();

        state.Text = "Make your workflow easy";
        state.AutoSize = true;
        state.ForeColor = Purple;
        state.Location = new Point(427, 320);

        Controls.Add(left);
        left.Controls.Add(photo);
        left.Controls.Add(creator);
        Controls.Add(title);
        Controls.Add(sub);
        Controls.Add(passLabel);
        Controls.Add(password);
        Controls.Add(access);
        Controls.Add(changePassword);
        Controls.Add(support);
        Controls.Add(state);
        ApplyLoginThemeRecursive(this);
        password.Select();
    }

    void ApplyLoginPalette()
    {
        if (darkTheme)
        {
            Bg = Color.FromArgb(14, 20, 31);
            PanelBg = Color.FromArgb(18, 26, 39);
            Panel2 = Color.FromArgb(25, 34, 50);
            Border = Color.FromArgb(61, 73, 92);
            Purple = Color.FromArgb(176, 102, 255);
            TextColor = Color.FromArgb(242, 245, 250);
            Muted = Color.FromArgb(164, 174, 190);
            Green = Color.FromArgb(50, 220, 145);
            Red = Color.FromArgb(255, 92, 108);
        }
        else
        {
            Bg = Color.White;
            PanelBg = Color.FromArgb(248, 249, 252);
            Panel2 = Color.FromArgb(238, 239, 246);
            Border = Color.FromArgb(190, 194, 204);
            Purple = Color.FromArgb(145, 74, 255);
            TextColor = Color.FromArgb(25, 28, 35);
            Muted = Color.FromArgb(90, 96, 108);
            Green = Color.FromArgb(50, 220, 145);
            Red = Color.FromArgb(255, 92, 108);
        }
    }

    void ApplyLoginThemeRecursive(Control c)
    {
        if (c is LogoPanel logo)
        {
            logo.DarkTheme = darkTheme;
            logo.BackColor = Color.Transparent;
            logo.Invalidate();
        }
        else if (c is Panel panel)
        {
            panel.BackColor = PanelBg;
        }
        else if (c is TextBoxBase)
        {
            c.BackColor = darkTheme ? Color.FromArgb(27, 37, 55) : Color.White;
            c.ForeColor = TextColor;
        }
        else if (c is Button button)
        {
            if (button.Text.Contains("ACCESS DOCKTOOL", StringComparison.OrdinalIgnoreCase))
            {
                button.BackColor = Purple;
                button.ForeColor = Color.White;
            }
            else
            {
                button.BackColor = Panel2;
                button.ForeColor = TextColor;
            }
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Border;
        }
        else if (c is Label label)
        {
            if (label.Text == "Make your workflow easy") label.ForeColor = Purple;
            else if (label.Text == "ACCESS GRANTED") label.ForeColor = Green;
            else if (label.Text == "Incorrect password") label.ForeColor = Red;
            else if (label.ForeColor == Color.FromArgb(90, 96, 108)) label.ForeColor = Muted;
            else label.ForeColor = TextColor;
        }
        foreach (Control child in c.Controls) ApplyLoginThemeRecursive(child);
    }

    void TrySetApplicationIcon()
    {
        try
        {
            string iconPath = Path.Combine(AppServices.BaseDir, "assets", "ELB_DockTool.ico");
            if (File.Exists(iconPath)) Icon = new Icon(iconPath);
        }
        catch { }
    }

    void Access()
    {
        if (!PasswordService.Verify(password.Text))
        {
            state.Text = "Incorrect password";
            state.ForeColor = Red;
            password.SelectAll();
            password.Focus();
            return;
        }

        state.Text = "ACCESS GRANTED";
        state.ForeColor = Green;
        DialogResult = DialogResult.OK;
        Close();
    }

    void ChangePassword()
    {
        using var dlg = new Form
        {
            Text = "Change Password",
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ClientSize = new Size(430, 275),
            BackColor = PanelBg,
            Font = new Font("Segoe UI", 10F)
        };

        var currentLabel = new Label { Text = "Current password", AutoSize = true, ForeColor = Muted, Location = new Point(25, 25) };
        var current = new TextBox { Location = new Point(25, 50), Size = new Size(375, 34), UseSystemPasswordChar = true, BackColor = Bg, ForeColor = TextColor };

        var newLabel = new Label { Text = "New password", AutoSize = true, ForeColor = Muted, Location = new Point(25, 92) };
        var next = new TextBox { Location = new Point(25, 117), Size = new Size(375, 34), UseSystemPasswordChar = true, BackColor = Bg, ForeColor = TextColor };

        var confirmLabel = new Label { Text = "Confirm new password", AutoSize = true, ForeColor = Muted, Location = new Point(25, 159) };
        var confirm = new TextBox { Location = new Point(25, 184), Size = new Size(375, 34), UseSystemPasswordChar = true, BackColor = Bg, ForeColor = TextColor };

        var change = new Button { Text = "CHANGE PASSWORD", Location = new Point(210, 228), Size = new Size(190, 34), BackColor = Purple, ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        var cancel = new Button { Text = "CANCEL", Location = new Point(25, 228), Size = new Size(100, 34), BackColor = PanelBg, ForeColor = TextColor, FlatStyle = FlatStyle.Flat };

        change.Click += (_, _) =>
        {
            if (!PasswordService.Verify(current.Text))
            {
                MessageBox.Show(dlg, "Current password is incorrect.", "Password Change", MessageBoxButtons.OK, MessageBoxIcon.Error);
                current.Clear(); current.Focus(); return;
            }
            if (next.Text.Length < 6)
            {
                MessageBox.Show(dlg, "New password must contain at least 6 characters.", "Password Change", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                next.Focus(); return;
            }
            if (next.Text != confirm.Text)
            {
                MessageBox.Show(dlg, "New password and confirmation do not match.", "Password Change", MessageBoxButtons.OK, MessageBoxIcon.Error);
                confirm.Clear(); confirm.Focus(); return;
            }

            PasswordService.Set(next.Text);
            MessageBox.Show(dlg, "Password changed successfully.", "Password Change", MessageBoxButtons.OK, MessageBoxIcon.Information);
            dlg.Close();
        };

        cancel.Click += (_, _) => dlg.Close();
        dlg.Controls.AddRange(new Control[] { currentLabel, current, newLabel, next, confirmLabel, confirm, cancel, change });
        dlg.AcceptButton = change;
        dlg.CancelButton = cancel;
        dlg.ShowDialog(this);
    }


    void OpenSupportEmail()
    {
        const string supportEmail = "elbinroshak2003@gmail.com";

        using var dlg = new Form
        {
            Text = "ELB-DockTool Support",
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ClientSize = new Size(560, 430),
            BackColor = PanelBg,
            ForeColor = TextColor,
            Font = new Font("Segoe UI", 10F)
        };

        var title = new Label
        {
            Text = "Contact Support",
            AutoSize = true,
            Location = new Point(28, 24),
            ForeColor = TextColor,
            Font = new Font("Segoe UI Semibold", 16F)
        };

        var info = new Label
        {
            Text = "Write your problem, purchase/licensing question, or feature request below.",
            AutoSize = false,
            Location = new Point(28, 60),
            Size = new Size(500, 42),
            ForeColor = Muted
        };

        var toLabel = new Label
        {
            Text = "To",
            AutoSize = true,
            Location = new Point(28, 112),
            ForeColor = Muted
        };

        var emailBox = new TextBox
        {
            Text = supportEmail,
            ReadOnly = true,
            Location = new Point(28, 136),
            Size = new Size(500, 32),
            BackColor = Bg,
            ForeColor = TextColor,
            BorderStyle = BorderStyle.FixedSingle
        };

        var messageLabel = new Label
        {
            Text = "Message",
            AutoSize = true,
            Location = new Point(28, 180),
            ForeColor = Muted
        };

        var messageBox = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            AcceptsReturn = true,
            Location = new Point(28, 204),
            Size = new Size(500, 135),
            BackColor = Bg,
            ForeColor = TextColor,
            BorderStyle = BorderStyle.FixedSingle
        };

        var send = new Button
        {
            Text = "SEND",
            Location = new Point(388, 360),
            Size = new Size(140, 38),
            BackColor = Purple,
            ForeColor = Color.Black,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };

        var cancel = new Button
        {
            Text = "CANCEL",
            Location = new Point(278, 360),
            Size = new Size(100, 38),
            BackColor = PanelBg,
            ForeColor = TextColor,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };

        send.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(messageBox.Text))
            {
                MessageBox.Show(
                    dlg,
                    "Please write your message before sending.",
                    "Support",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                messageBox.Focus();
                return;
            }

            string subjectText = $"ELB-DockTool Support - {Program.AppVersion}";
            string bodyText =
                $"ELB-DockTool Support Request\r\n\r\n" +
                $"Version: {Program.AppVersion}\r\n" +
                $"OS: {Environment.OSVersion}\r\n\r\n" +
                $"Message:\r\n{messageBox.Text}";

            string subject = Uri.EscapeDataString(subjectText);
            string body = Uri.EscapeDataString(bodyText);

            // Gmail web compose is used first because it works even when
            // Windows has no default desktop mail application configured.
            string gmailUrl =
                $"https://mail.google.com/mail/?view=cm&fs=1&to={supportEmail}" +
                $"&su={subject}&body={body}";

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = gmailUrl,
                    UseShellExecute = true
                });
                dlg.Close();
            }
            catch
            {
                // Fallback to the Windows default mail client.
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = $"mailto:{supportEmail}?subject={subject}&body={body}",
                        UseShellExecute = true
                    });
                    dlg.Close();
                }
                catch
                {
                    MessageBox.Show(
                        dlg,
                        "Could not open Gmail or the default email application.",
                        "Support",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
        };

        cancel.Click += (_, _) => dlg.Close();

        dlg.Controls.AddRange(new Control[]
        {
            title, info, toLabel, emailBox, messageLabel, messageBox, cancel, send
        });

        dlg.AcceptButton = send;
        dlg.CancelButton = cancel;
        dlg.ShowDialog(this);
    }


    static void DrawMoleculeBackground(Graphics g, Rectangle r)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Color.FromArgb(72, 34, 126), 1.3f);
        for (int row = -1; row < 8; row++)
        {
            for (int col = -1; col < 7; col++)
            {
                float x = 25 + col * 62 + ((row & 1) == 0 ? 0 : 30);
                float y = 15 + row * 54;
                var pts = new PointF[6];
                for (int i = 0; i < 6; i++)
                {
                    double a = Math.PI / 3 * i;
                    pts[i] = new PointF(x + (float)Math.Cos(a) * 24, y + (float)Math.Sin(a) * 24);
                }
                g.DrawPolygon(pen, pts);
            }
        }
    }
}

public sealed class WelcomeForm : Form
{
    readonly AnimationCanvas canvas;
    readonly System.Windows.Forms.Timer timer = new();
    readonly Stopwatch watch = Stopwatch.StartNew();

    public WelcomeForm()
    {
        Text = $"ELB DockTool {Program.AppVersion}";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.None;
        ClientSize = new Size(1100, 650);
        BackColor = Color.FromArgb(2, 5, 15);
        DoubleBuffered = true;
        ShowInTaskbar = false;
        try
        {
            string iconPath = Path.Combine(AppServices.BaseDir, "assets", "ELB_DockTool.ico");
            if (File.Exists(iconPath)) Icon = new Icon(iconPath);
        }
        catch { }

        canvas = new AnimationCanvas();
        canvas.Dock = DockStyle.Fill;
        Controls.Add(canvas);

        timer.Interval = 16;
        timer.Tick += (_, _) =>
        {
            canvas.Time = watch.Elapsed.TotalSeconds;
            canvas.Invalidate();

            if (watch.Elapsed.TotalMilliseconds >= 5200)
            {
                timer.Stop();
                DialogResult = DialogResult.OK;
                Close();
            }
        };

        Shown += (_, _) => { watch.Restart(); timer.Start(); };
    }
}


public sealed class AnimationCanvas : Panel
{
    public double Time { get; set; }

    // Intro specification:
    // Background #05020D, purple/cyan holographic emitter, 70 particles,
    // 800 ms entrance, 0.92 -> 1.0 scale, 4 px float, 3 s float cycle.
    readonly Random random = new(2026);
    readonly Particle[] particles = new Particle[70];

    struct Particle
    {
        public float X, Y, Size, SpeedY, SpeedX, Life, Phase;
        public int ColorIndex;
    }

    public AnimationCanvas()
    {
        BackColor = Color.FromArgb(5, 2, 13);
        DoubleBuffered = true;

        for (int i = 0; i < particles.Length; i++)
        {
            particles[i] = new Particle
            {
                X = (float)random.NextDouble(),
                Y = (float)random.NextDouble(),
                Size = 1.5f + (float)random.NextDouble() * 2.0f,
                SpeedY = -15f - (float)random.NextDouble() * 25f,
                SpeedX = -5f + (float)random.NextDouble() * 10f,
                Life = 2.5f + (float)random.NextDouble() * 1.5f,
                Phase = (float)random.NextDouble() * 6.28318f,
                ColorIndex = random.Next(3)
            };
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        float w = Math.Max(1, ClientSize.Width);
        float h = Math.Max(1, ClientSize.Height);
        float cx = w / 2f;
        float emitterY = h * 0.79f;

        // Exact background: #05020D.
        using (var bg = new SolidBrush(Color.FromArgb(5, 2, 13)))
            g.FillRectangle(bg, ClientRectangle);

        // Subtle radial purple atmosphere.
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(cx - 390, emitterY - 260, 780, 430);
            using var glow = new PathGradientBrush(path)
            {
                CenterColor = Color.FromArgb(68, 139, 92, 246),
                SurroundColors = new[] { Color.FromArgb(0, 5, 2, 13) }
            };
            g.FillPath(glow, path);
        }

        // Molecular/hexagonal background structure.
        using (var hexPen = new Pen(Color.FromArgb(24, 139, 92, 246), 1f))
        {
            for (int row = -1; row < 14; row++)
            for (int col = -1; col < 19; col++)
            {
                float x = 14 + col * 74 + ((row & 1) == 0 ? 0 : 37);
                float y = 12 + row * 50;
                var pts = new PointF[6];
                for (int k = 0; k < 6; k++)
                {
                    double a = Math.PI / 3 * k;
                    pts[k] = new PointF(
                        x + (float)Math.Cos(a) * 27,
                        y + (float)Math.Sin(a) * 27);
                }
                g.DrawPolygon(hexPen, pts);
            }
        }

        // 70 particles. Source colors: #8B5CF6, #38BDF8, #FFFFFF.
        Color[] particleColors =
        {
            Color.FromArgb(139, 92, 246),
            Color.FromArgb(56, 189, 248),
            Color.White
        };

        for (int i = 0; i < particles.Length; i++)
        {
            var p = particles[i];

            // Convert JSON px/sec speeds to normalized screen movement.
            float x = p.X * w + (float)(Time * p.SpeedX);
            float y = p.Y * h + (float)(Time * p.SpeedY);

            x %= w; if (x < 0) x += w;
            y %= h; if (y < 0) y += h;

            float particlePulse = 0.45f + 0.55f *
                (float)(0.5 + 0.5 * Math.Sin(Time * 2.2 + p.Phase));
            int alpha = Math.Clamp((int)(70 + 175 * particlePulse), 0, 255);

            using var b = new SolidBrush(Color.FromArgb(alpha, particleColors[p.ColorIndex]));
            g.FillEllipse(b, x, y, p.Size, p.Size);
        }

        // 220 px high light beam, 260 px at top -> 50 px at bottom.
        float beamTop = emitterY - 220;
        using (var beamPath = new GraphicsPath())
        {
            beamPath.AddPolygon(new[]
            {
                new PointF(cx - 130, beamTop),
                new PointF(cx + 130, beamTop),
                new PointF(cx + 25, emitterY),
                new PointF(cx - 25, emitterY)
            });

            using var beamBrush = new LinearGradientBrush(
                new PointF(cx, beamTop),
                new PointF(cx, emitterY),
                Color.FromArgb(0, 168, 85, 247),
                Color.FromArgb(46, 168, 85, 247));

            g.FillPath(beamBrush, beamPath);
        }

        // Hologram emitter rings. Exact radii from the supplied specification.
        double pulse = 0.5 + 0.5 * Math.Sin(Time * Math.PI * 2 * 1.2);
        float pulseScale = 0.98f + 0.08f * (float)pulse;

        DrawGlowEllipse(g, cx, emitterY, 45 * pulseScale, 15 * pulseScale,
            Color.White, 3f, 12f);

        DrawGlowEllipse(g, cx, emitterY, 90 * pulseScale, 28 * pulseScale,
            Color.FromArgb(192, 132, 252), 2f, 8f);

        DrawGlowEllipse(g, cx, emitterY, 140 * pulseScale, 42 * pulseScale,
            Color.FromArgb(126, 34, 206), 2f, 6f);

        // Rotating dashed outer ring, 0.25 rotations/sec.
        float rotation = (float)(Time * 360.0 * 0.25);
        DrawRotatedDashedEllipse(g, cx, emitterY, 210 * pulseScale, 65 * pulseScale,
            Color.FromArgb(56, 189, 248), 1.5f, rotation);

        // Inner bright source / hotspot.
        float hotspotPulse = 1f + 0.08f * (float)Math.Sin(Time * Math.PI * 2 * 1.2);
        using (var hotGlow = new SolidBrush(Color.FromArgb(42, 168, 85, 247)))
            g.FillEllipse(hotGlow, cx - 34 * hotspotPulse, emitterY - 15 * hotspotPulse,
                68 * hotspotPulse, 30 * hotspotPulse);

        using (var hotCore = new SolidBrush(Color.FromArgb(245, 237, 233, 254)))
            g.FillEllipse(hotCore, cx - 6, emitterY - 6, 12, 12);

        // Entrance animation: 800 ms, scale 0.92 -> 1.0, cubic-bezier-like ease-out.
        double reveal = Math.Clamp(Time / 0.8, 0, 1);
        float eased = (float)(1 - Math.Pow(1 - reveal, 3));
        float entranceScale = 0.92f + 0.08f * eased;

        // 4 px vertical float over 3000 ms.
        float floatY = 4f * (float)Math.Sin(Time * Math.PI * 2 / 3.0);

        // Keep the three intro lines clearly separated vertically.
        // WELCOMES must sit below ELB-DOCK rather than overlapping it.
        float titleY = h * 0.14f + floatY;
        float subtitleY = h * 0.34f + floatY;
        float youY = h * 0.46f + floatY;

        // Scale text around its center.
        var state = g.Save();
        g.TranslateTransform(cx, h * 0.30f);
        g.ScaleTransform(entranceScale, entranceScale);
        g.TranslateTransform(-cx, -h * 0.30f);

        DrawGradientGlowText(g, "ELB-DOCK",
            GetIntroFont("Montserrat", 64f, FontStyle.Bold),
            cx, titleY, new[]
            {
                Color.White,
                Color.FromArgb(192, 132, 252),
                Color.FromArgb(126, 34, 206)
            },
            new[]
            {
                (10f, Color.FromArgb(204, 168, 85, 247)),
                (25f, Color.FromArgb(153, 147, 51, 234)),
                (50f, Color.FromArgb(102, 126, 34, 206))
            },
            eased);

        using (var subtitleFont = GetIntroFont("Montserrat", 20f, FontStyle.Bold))
        {
            DrawLetterSpacedGlowText(g, "WELCOMES", subtitleFont, cx, subtitleY,
                8f, Color.FromArgb(230, 233, 213, 255), 0.9f * eased);
        }

        DrawGlowText(g, "YOU",
            GetIntroFont("Montserrat", 72f, FontStyle.Bold),
            cx, youY, Color.White,
            new[]
            {
                (15f, Color.FromArgb(230, 255, 255, 255)),
                (35f, Color.FromArgb(230, 168, 85, 247)),
                (70f, Color.FromArgb(179, 126, 34, 206))
            }, eased);

        g.Restore(state);
    }

    static Font GetIntroFont(string preferred, float size, FontStyle style)
    {
        try
        {
            if (FontFamily.Families.Any(f =>
                string.Equals(f.Name, preferred, StringComparison.OrdinalIgnoreCase)))
                return new Font(preferred, size, style);
        }
        catch { }

        // Montserrat is used whenever installed; fallback keeps the intro from crashing.
        return new Font("Segoe UI", size, style);
    }

    static void DrawGlowEllipse(Graphics g, float cx, float cy,
        float rx, float ry, Color color, float lineWidth, float blur)
    {
        // Layered strokes approximate the requested CSS-style blur while staying
        // native WinForms and requiring no external assets.
        int layers = Math.Max(2, (int)(blur / 2));
        for (int i = layers; i >= 1; i--)
        {
            float expand = i * 1.5f;
            int alpha = Math.Clamp((int)(color.A * (0.08 + 0.10 * (layers - i))), 0, 255);
            using var pen = new Pen(Color.FromArgb(alpha, color), lineWidth + i * 0.65f);
            g.DrawEllipse(pen, cx - rx - expand, cy - ry - expand * 0.35f,
                2 * (rx + expand), 2 * (ry + expand * 0.35f));
        }

        using var core = new Pen(Color.FromArgb(220, color), lineWidth);
        g.DrawEllipse(core, cx - rx, cy - ry, 2 * rx, 2 * ry);
    }

    static void DrawRotatedDashedEllipse(Graphics g, float cx, float cy,
        float rx, float ry, Color color, float lineWidth, float rotation)
    {
        using var pen = new Pen(Color.FromArgb(215, color), lineWidth)
        {
            DashStyle = DashStyle.Custom,
            DashPattern = new[] { 10f, 15f }
        };

        var state = g.Save();
        g.TranslateTransform(cx, cy);
        g.RotateTransform(rotation);
        g.DrawEllipse(pen, -rx, -ry, 2 * rx, 2 * ry);
        g.Restore(state);
    }

    static void DrawGradientGlowText(Graphics g, string text, Font font, float cx,
        float y, Color[] gradientColors,
        (float blur, Color color)[] shadows, float opacity)
    {
        var size = g.MeasureString(text, font);
        float x = cx - size.Width / 2;

        foreach (var shadow in shadows)
        {
            int layers = Math.Max(2, (int)(shadow.blur / 3));
            for (int i = layers; i >= 1; i--)
            {
                float spread = i * 0.45f;
                int a = Math.Clamp((int)(shadow.color.A * opacity / (layers + 1)), 0, 255);
                using var b = new SolidBrush(Color.FromArgb(a, shadow.color));
                g.DrawString(text, font, b, x - spread, y - spread);
                g.DrawString(text, font, b, x + spread, y + spread);
            }
        }

        using var path = new GraphicsPath();
        path.AddString(text, font.FontFamily, (int)font.Style,
            g.DpiY * font.Size / 72f, new PointF(x, y), StringFormat.GenericDefault);

        if (gradientColors == null || gradientColors.Length == 0)
            gradientColors = new[] { Color.White, Color.White };
        else if (gradientColors.Length == 1)
            gradientColors = new[] { gradientColors[0], gradientColors[0] };

        using var brush = new LinearGradientBrush(
            new PointF(x, y),
            new PointF(x + size.Width, y + size.Height),
            gradientColors[0], gradientColors[^1]);

        var blend = new ColorBlend
        {
            Colors = gradientColors,
            Positions = gradientColors.Length == 3 ? new[] { 0f, 0.5f, 1f } :
                Enumerable.Range(0, gradientColors.Length)
                    .Select(i => (float)i / (gradientColors.Length - 1)).ToArray()
        };
        brush.InterpolationColors = blend;

        using var finalBrush = new SolidBrush(Color.FromArgb(
            Math.Clamp((int)(255 * opacity), 0, 255), Color.White));
        g.FillPath(brush, path);
    }

    static void DrawGlowText(Graphics g, string text, Font font, float cx, float y,
        Color color, (float blur, Color color)[] shadows, float opacity)
    {
        var size = g.MeasureString(text, font);
        float x = cx - size.Width / 2;

        foreach (var shadow in shadows)
        {
            int layers = Math.Max(2, (int)(shadow.blur / 3));
            for (int i = layers; i >= 1; i--)
            {
                float spread = i * 0.35f;
                int a = Math.Clamp((int)(shadow.color.A * opacity / (layers + 1)), 0, 255);
                using var b = new SolidBrush(Color.FromArgb(a, shadow.color));
                g.DrawString(text, font, b, x - spread, y - spread);
                g.DrawString(text, font, b, x + spread, y + spread);
            }
        }

        using var brush = new SolidBrush(Color.FromArgb(
            Math.Clamp((int)(255 * opacity), 0, 255), color));
        g.DrawString(text, font, brush, x, y);
    }

    static void DrawLetterSpacedGlowText(Graphics g, string text, Font font,
        float cx, float y, float letterSpacing, Color color, float opacity)
    {
        var widths = text.Select(c => g.MeasureString(c.ToString(), font).Width).ToArray();
        float total = widths.Sum() + letterSpacing * Math.Max(0, text.Length - 1);
        float x = cx - total / 2;

        using var brush = new SolidBrush(Color.FromArgb(
            Math.Clamp((int)(255 * opacity), 0, 255), color));

        for (int i = 0; i < text.Length; i++)
        {
            g.DrawString(text[i].ToString(), font, brush, x, y);
            x += widths[i] + letterSpacing;
        }
    }
}
