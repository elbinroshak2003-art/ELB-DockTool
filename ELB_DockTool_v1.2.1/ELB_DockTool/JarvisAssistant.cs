using System.Windows.Forms;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

namespace ELB_DockTool;

/// <summary>
/// In-process chat command agent for ELB-DockTool. JARVIS uses the existing chat UI,
/// natural-language planning, application tools, conversation context, optional local
/// Whisper voice input, and optional network AI/web research. Voice reuses the same text engine.
/// </summary>
public sealed class JarvisAssistant : IDisposable
{
    readonly Action<string> showPage;
    readonly Func<string, Task<string>> downloadPdb;
    readonly Func<string?> getCurrentReceptor;
    readonly Action<string> loadReceptor;
    readonly Action openViewer;
    readonly Func<string> getGridState;
    readonly Action<double, double, double, bool> changeGridCenter;
    readonly Action<double, double, double, bool> changeGridSize;
    readonly Func<string> getUiCatalog;
    readonly Func<string, Task<string>> viewerCommand;
    readonly Func<string, Task<string>> analyzeNativeLigand;
    readonly Func<string, string, string>? setControl;
    readonly Func<string, Task<string>>? fetchPubChemSmiles;
    readonly JarvisResearchService researchService;

    readonly Form owner;
    readonly Form popup;
    readonly RichTextBox transcript;
    readonly TextBox input;
    readonly Button powerButton;
    readonly Button normalModeButton;
    readonly Button toolModeButton;
    readonly Label state;
    readonly Button clearChatButton;
    readonly Button voiceSetupButton;
    readonly Button voiceButton;
    readonly Button speechMuteButton;
    readonly ToolTip voiceToolTip;
    readonly ContextMenuStrip voiceModeMenu;
    readonly Panel voiceStatusPanel;
    readonly Label voiceStatusLabel;
    readonly ProgressBar voiceProgressBar;
    readonly VoiceWaveformControl voiceWaveform;
    readonly JarvisVoiceService voiceService = new();
    bool voiceBusy;
    bool voiceListening;
    bool voiceReady;
    bool speechMuted;
    bool voiceAvailabilityChecked;
    long lastWaveUiUpdateTick;
    bool wakeWordEnabled;
    bool wakeWordStarting;
    readonly Func<bool>? isProteinViewerOpen;
    readonly Func<string, string>? phytochemicalPlantBridge;
    readonly Func<string, Task<string>>? searchPhytochemicalPlant;
    readonly Action? openGridSettings;
    bool secondaryOverlayActive;
    bool proteinViewerOverlayActive;
    readonly System.Windows.Forms.Timer overlayKeepOnTopTimer;

    enum JarvisMode { None, NormalResearch, ToolTask }
    JarvisMode mode = JarvisMode.None;

    // Project-data writes (currently JARVIS SMILES archives) are tracked so the
    // Dashboard status controls do not delete project files or databases.
    readonly object projectDataWriteGate = new();
    CancellationTokenSource? projectDataWriteCts;
    Task? projectDataWriteTask;
    bool projectDataWritesPaused;

    public bool IsProjectDataWriteActive
    {
        get
        {
            lock (projectDataWriteGate)
                return projectDataWriteTask is { IsCompleted: false };
        }
    }

    // Standalone JARVIS lock state. A stack makes nested contexts explicit and
    // enforces the required innermost-first exit rule.
    readonly List<string> lockStack = new();
    bool strictDockingLock;
    readonly Dictionary<int, string> lastPhytochemicalResearch = new();

    bool enabled;
    Color currentPanel2 = Panel2Default;
    Color currentText = TextDefault;
    Color currentAccent = AccentDefault;
    Color currentBorder = BorderDefault;
    bool disposed;
    bool closingOwner;
    readonly List<string> conversation = new();

    static readonly Color ReadyGreen = Color.FromArgb(50, 220, 145);
    static readonly Color PanelBgDefault = Color.FromArgb(248, 249, 252);
    static readonly Color Panel2Default = Color.FromArgb(238, 239, 246);
    static readonly Color TextDefault = Color.FromArgb(25, 28, 35);
    static readonly Color MutedDefault = Color.FromArgb(90, 96, 108);
    static readonly Color AccentDefault = Color.FromArgb(183, 122, 255);
    static readonly Color BorderDefault = Color.FromArgb(190, 194, 204);

    public JarvisAssistant(
        Form owner,
        Color panelBg,
        Color panel2,
        Color border,
        Color accent,
        Color text,
        Color muted,
        Action<string> showPage,
        Func<string, Task<string>> downloadPdb,
        Func<string?> getCurrentReceptor,
        Action<string> loadReceptor,
        Action openViewer,
        Func<string> getGridState,
        Action<double, double, double, bool> changeGridCenter,
        Action<double, double, double, bool> changeGridSize,
        Func<string> getUiCatalog,
        Func<string, Task<string>> viewerCommand,
        Func<string, Task<string>> analyzeNativeLigand,
        Func<string, string, string>? setControl = null,
        Func<string>? getPythonInterpreter = null,
        Func<bool>? isProteinViewerOpen = null,
        Func<string, string>? phytochemicalPlantBridge = null,
        Func<string, Task<string>>? fetchPubChemSmiles = null,
        Func<string, Task<string>>? searchPhytochemicalPlant = null,
        Action? openGridSettings = null)
    {
        this.owner = owner;
        this.showPage = showPage;
        this.downloadPdb = downloadPdb;
        this.getCurrentReceptor = getCurrentReceptor;
        this.loadReceptor = loadReceptor;
        this.openViewer = openViewer;
        this.getGridState = getGridState;
        this.changeGridCenter = changeGridCenter;
        this.changeGridSize = changeGridSize;
        this.getUiCatalog = getUiCatalog;
        this.viewerCommand = viewerCommand;
        this.analyzeNativeLigand = analyzeNativeLigand;
        this.setControl = setControl;
        researchService = new JarvisResearchService(getPythonInterpreter);
        this.isProteinViewerOpen = isProteinViewerOpen;
        this.phytochemicalPlantBridge = phytochemicalPlantBridge;
        this.fetchPubChemSmiles = fetchPubChemSmiles;
        this.searchPhytochemicalPlant = searchPhytochemicalPlant;
        this.openGridSettings = openGridSettings;
        voiceToolTip = new ToolTip { AutoPopDelay = 5000, InitialDelay = 250, ReshowDelay = 100, ShowAlways = true };
        voiceModeMenu = new ContextMenuStrip();
        var pttItem = new ToolStripMenuItem("Push-to-Talk") { CheckOnClick = true, Checked = true };
        var wakeItem = new ToolStripMenuItem("Hey Jarvis — Always Listening") { CheckOnClick = true, Checked = false };
        pttItem.Click += (_, _) => SetWakeWordMode(false);
        wakeItem.Click += (_, _) => SetWakeWordMode(true);
        voiceModeMenu.Items.Add(pttItem);
        voiceModeMenu.Items.Add(wakeItem);
        voiceModeMenu.Items.Add(new ToolStripSeparator());
        var languageMenu = new ToolStripMenuItem("Whisper language");
        foreach (var lang in new[] { ("English", "en"), ("Auto-detect", "auto"), ("Tamil", "ta"), ("Hindi", "hi") })
        {
            var item = new ToolStripMenuItem(lang.Item1) { Tag = lang.Item2 };
            item.Click += (_, _) =>
            {
                voiceService.WhisperLanguage = (string)item.Tag!;
                AddJarvisMessage($"Whisper language set to {lang.Item1}.");
            };
            languageMenu.DropDownItems.Add(item);
        }
        voiceModeMenu.Items.Add(languageMenu);
        var wakeInfo = new ToolStripMenuItem("Wake word: Hey Jarvis • local/offline") { Enabled = false };
        voiceModeMenu.Items.Add(wakeInfo);
        voiceModeMenu.Opening += (_, _) =>
        {
            pttItem.Checked = !wakeWordEnabled;
            wakeItem.Checked = wakeWordEnabled;
            foreach (ToolStripMenuItem item in languageMenu.DropDownItems)
                item.Checked = string.Equals((string?)item.Tag, voiceService.WhisperLanguage, StringComparison.OrdinalIgnoreCase);
        };
        currentPanel2 = panel2;
        currentText = text;
        currentAccent = accent;
        currentBorder = border;
        speechMuted = false;

        popup = new Form
        {
            Text = "JARVIS — ELB-DockTool Assistant",
            StartPosition = FormStartPosition.Manual,
            Size = new Size(520, 650),
            MinimumSize = new Size(480, 600),
            BackColor = panelBg,
            ForeColor = text,
            Font = new Font("Segoe UI", 10F),
            ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.SizableToolWindow,
            TopMost = false
        };

        // WebView2-backed secondary windows can occasionally win the native z-order
        // even when a sibling WinForms window is TopMost. Keep the small JARVIS panel
        // above those viewers without stealing keyboard/mouse focus.
        overlayKeepOnTopTimer = new System.Windows.Forms.Timer { Interval = 250 };
        overlayKeepOnTopTimer.Tick += (_, _) =>
        {
            if (disposed) { overlayKeepOnTopTimer.Stop(); return; }
            if (!secondaryOverlayActive && !proteinViewerOverlayActive)
            {
                overlayKeepOnTopTimer.Stop();
                return;
            }
            SetJarvisWindowZOrder(true);
        };

        var avatar = new PictureBox
        {
            Location = new Point(16, 10),
            Size = new Size(64, 64),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Transparent
        };
        try
        {
            string logoPath = Path.Combine(AppContext.BaseDirectory, "assets", "JarvisCenterLogo.png");
            if (File.Exists(logoPath)) avatar.Image = Image.FromFile(logoPath);
        }
        catch { }

        var title = new Label
        {
            Text = "JARVIS",
            ForeColor = text,
            Font = new Font("Segoe UI Semibold", 17F, FontStyle.Bold),
            Location = new Point(92, 13),
            AutoSize = true
        };

        var subtitle = new Label
        {
            Text = "ELB-DockTool AI Assistant",
            ForeColor = muted,
            Font = new Font("Segoe UI", 8.5F),
            Location = new Point(94, 51),
            AutoSize = true
        };

        state = new Label
        {
            Text = "● OFF",
            ForeColor = muted,
            Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold),
            Location = new Point(305, 17),
            Size = new Size(190, 24),
            TextAlign = ContentAlignment.MiddleRight,
            AutoEllipsis = false,
            Anchor = AnchorStyles.Top | AnchorStyles.Right
        };

        normalModeButton = CreateModeButton("NORMAL TASK", new Point(94, 72), panel2, text, border, accent);
        toolModeButton = CreateModeButton("TOOL TASK", new Point(238, 72), panel2, text, border, accent);

        var guideButton = CreateModeButton("GUIDE", new Point(344, 72), panel2, text, border, accent);
        guideButton.Size = new Size(66, 30);
        guideButton.Font = new Font("Segoe UI Semibold", 8F, FontStyle.Bold);
        guideButton.AccessibleName = "JARVIS Guide";
        guideButton.Click += (_, _) => ShowGuideDialog();

        voiceSetupButton = new Button
        {
            Text = "VOICE SETUP",
            Location = new Point(414, 72),
            Size = new Size(87, 30),
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = text,
            BackColor = panel2,
            Font = new Font("Segoe UI Semibold", 7.1F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            AccessibleName = "JARVIS Voice setup"
        };
        voiceSetupButton.FlatAppearance.BorderColor = border;
        voiceSetupButton.FlatAppearance.BorderSize = 1;

        transcript = new RichTextBox
        {
            Location = new Point(18, 112),
            Size = new Size(474, 288),
            ReadOnly = true,
            BackColor = panel2,
            ForeColor = text,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5F),
            DetectUrls = true,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };

        input = new TextBox
        {
            Location = new Point(18, 459),
            Size = new Size(354, 34),
            BackColor = panel2,
            ForeColor = text,
            BorderStyle = BorderStyle.FixedSingle,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };

        voiceStatusPanel = new Panel
        {
            Location = new Point(18, 408),
            Size = new Size(474, 38),
            BackColor = panel2,
            Visible = false,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };
        voiceStatusLabel = new Label
        {
            Text = "Voice setup ready.",
            Location = new Point(8, 4),
            Size = new Size(210, 27),
            ForeColor = muted,
            Font = new Font("Segoe UI Semibold", 8F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        };
        voiceProgressBar = new ProgressBar
        {
            Location = new Point(222, 10),
            Size = new Size(242, 16),
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = 24
        };
        voiceWaveform = new VoiceWaveformControl
        {
            Dock = DockStyle.Fill,
            Visible = false,
            // Custom WinForms controls do not support Transparent BackColor unless
            // they explicitly opt into it. Keep the waveform opaque and themed.
            BackColor = panel2
        };
        voiceStatusPanel.Controls.Add(voiceWaveform);
        voiceStatusPanel.Controls.Add(voiceStatusLabel);
        voiceStatusPanel.Controls.Add(voiceProgressBar);

        var send = new Button
        {
            Text = "SEND",
            Location = new Point(382, 459),
            Size = new Size(110, 34),
            BackColor = accent,
            ForeColor = Color.Black,
            FlatStyle = FlatStyle.Flat,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right
        };
        send.FlatAppearance.BorderSize = 0;
        send.FlatAppearance.MouseOverBackColor = Color.FromArgb(197, 154, 255);
        send.FlatAppearance.MouseDownBackColor = Color.FromArgb(168, 112, 240);
        send.Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold);
        send.Cursor = Cursors.Hand;

        powerButton = new Button
        {
            Text = "JARVIS OFF",
            Location = new Point(18, 509),
            Size = new Size(125, 38),
            BackColor = panel2,
            ForeColor = text,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left
        };
        powerButton.FlatAppearance.BorderColor = border;
        powerButton.FlatAppearance.BorderSize = 1;
        powerButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(226, 228, 234);
        powerButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(215, 218, 226);
        powerButton.Cursor = Cursors.Hand;

        voiceButton = new Button
        {
            Text = "🎤",
            Location = new Point(148, 509),
            Size = new Size(52, 38),
            BackColor = panel2,
            ForeColor = text,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI Emoji", 14F, FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleCenter,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
            Cursor = Cursors.Hand,
            TabStop = false,
            Visible = false,
            Enabled = false,
            AccessibleName = "JARVIS Voice input",
            AccessibleDescription = "Start local Whisper voice input"
        };
        voiceButton.FlatAppearance.BorderColor = border;
        voiceButton.FlatAppearance.BorderSize = 1;

        speechMuteButton = new Button
        {
            Text = "🔊",
            Location = new Point(204, 509),
            Size = new Size(52, 38),
            BackColor = panel2,
            ForeColor = text,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI Emoji", 14F, FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleCenter,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
            Cursor = Cursors.Hand,
            TabStop = false,
            Visible = false,
            Enabled = false,
            AccessibleName = "JARVIS speech output",
            AccessibleDescription = "JARVIS spoken replies are enabled. Click to mute."
        };
        speechMuteButton.FlatAppearance.BorderColor = border;
        speechMuteButton.FlatAppearance.BorderSize = 1;
        voiceButton.ContextMenuStrip = voiceModeMenu;
        voiceToolTip.SetToolTip(voiceButton, "VOICE — Push-to-Talk. Right-click to choose Hey Jarvis wake-word mode.");
        voiceToolTip.SetToolTip(speechMuteButton, "SPEAK — mute or unmute JARVIS voice replies");

        var apiUseButton = new Button
        {
            Text = "API USE",
            Location = new Point(263, 509),
            Size = new Size(80, 38),
            BackColor = panel2,
            ForeColor = text,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
            Cursor = Cursors.Hand,
            TabStop = false,
            AccessibleName = "JARVIS API provider use"
        };
        apiUseButton.FlatAppearance.BorderColor = border;
        apiUseButton.FlatAppearance.BorderSize = 1;
        apiUseButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(226, 228, 234);
        apiUseButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(215, 218, 226);

        clearChatButton = new Button
        {
            Text = "CLEAR CHAT",
            Location = new Point(348, 509),
            Size = new Size(144, 38),
            BackColor = panel2,
            ForeColor = text,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI Semibold", 7.9F, FontStyle.Bold),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            Cursor = Cursors.Hand,
            TabStop = false,
            AccessibleName = "Clear chat",
            AccessibleRole = AccessibleRole.PushButton
        };
        clearChatButton.FlatAppearance.BorderColor = border;
        clearChatButton.FlatAppearance.BorderSize = 1;
        clearChatButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(226, 228, 234);
        clearChatButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(215, 218, 226);

        popup.Controls.AddRange(new Control[] { avatar, title, subtitle, state, normalModeButton, toolModeButton, guideButton, voiceSetupButton, transcript, voiceStatusPanel, input, send, powerButton, voiceButton, speechMuteButton, apiUseButton, clearChatButton });
        UpdateModeButtons();

        normalModeButton.Click += (_, _) => SetMode(JarvisMode.NormalResearch, true);
        toolModeButton.Click += (_, _) => SetMode(JarvisMode.ToolTask, true);

        send.Click += (_, _) => SubmitText();
        input.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                SubmitText();
            }
        };

        powerButton.Click += (_, _) => TogglePower();
        clearChatButton.Click += (_, _) => ClearChat();
        apiUseButton.Click += (_, _) => ShowApiUseDialog();
        voiceSetupButton.Click += async (_, _) => await SetupVoiceAsync();
        voiceButton.Click += async (_, _) => await ToggleVoiceAsync();
        speechMuteButton.Click += (_, _) => ToggleSpeechMute();
        popup.FormClosing += (_, e) =>
        {
            // During a real ELB shutdown the JARVIS window must be allowed to close.
            if (closingOwner)
            {
                e.Cancel = false;
                return;
            }

            // If JARVIS is completely OFF, clicking the JARVIS window X is treated
            // as a request to close the whole ELB application. When JARVIS is ON,
            // the popup X remains a panel-only close/hide action.
            e.Cancel = true;
            popup.Hide();
        };

        AddJarvisMessage("Hi! I'm JARVIS. What can I do for you?");
        popup.Shown += async (_, _) => await RefreshVoiceAvailabilityAsync();
        _ = WarmVoiceWorkerAsync();
    }

    Button CreateModeButton(string label, Point location, Color bg, Color fg, Color border, Color accent)
    {
        var b = new Button
        {
            Text = label,
            Location = location,
            Size = new Size(label.Contains("NORMAL") ? 138 : 102, 30),
            BackColor = bg,
            ForeColor = fg,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold),
            Cursor = Cursors.Hand,
            TabStop = false,
            AccessibleName = label,
            AccessibleRole = AccessibleRole.PushButton
        };
        b.FlatAppearance.BorderColor = border;
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(226, 228, 234);
        b.FlatAppearance.MouseDownBackColor = Color.FromArgb(215, 218, 226);
        return b;
    }

    void SetMode(JarvisMode newMode, bool announce)
    {
        mode = newMode;
        UpdateModeButtons();
        if (enabled) UpdateUiState(GetReadyStateText(), ReadyGreen);
        if (announce)
        {
            string message = mode == JarvisMode.ToolTask
                ? "Tool Task mode active."
                : mode == JarvisMode.NormalResearch
                    ? "Normal / Research mode active."
                    : "Please choose Tool Task or Normal / Research Task.";
            AddJarvisMessage(message);
        }
    }

    void UpdateModeButtons()
    {
        if (disposed) return;
        normalModeButton.BackColor = mode == JarvisMode.NormalResearch ? currentAccent : currentPanel2;
        normalModeButton.ForeColor = mode == JarvisMode.NormalResearch ? Color.White : currentText;
        toolModeButton.BackColor = mode == JarvisMode.ToolTask ? currentAccent : currentPanel2;
        toolModeButton.ForeColor = mode == JarvisMode.ToolTask ? Color.White : currentText;
        normalModeButton.FlatAppearance.BorderColor = currentBorder;
        toolModeButton.FlatAppearance.BorderColor = currentBorder;
    }

    static string NormalizeKnownPdbVoiceCommand(string text)
    {
        string q = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        if (q.Length == 0) return q;

        // Whisper can split a spoken PDB identifier into phonetic words. Only
        // normalize these forms when the sentence is explicitly a PDB/protein
        // download/load/fetch command. This prevents unrelated phrases such as
        // "download phytochemical library" from becoming a fabricated PDB command.
        var m = Regex.Match(q,
            @"(?i)^(?<verb>download|get|fetch|load|take)\s+(?<middle>.+?)\s+(?<context>pdb|protein|structure|receptor)(?<tail>.*)?$");
        if (m.Success)
        {
            string middle = m.Groups["middle"].Value.Trim();
            string spoken5Kir = @"^(?:5\s*(?:k|kay|key)\s*(?:i|eye)?\s*(?:r|are)|five\s+(?:k|kay|key)\s+(?:i|eye)?\s*(?:r|are)|five\s+(?:k|kay|key)\s*ir|(?:phi|phy)\s*(?:k|kay|key)\s*(?:i|eye)?\s*(?:r|are)|(?:phi|phy)\s*(?:k|kay|key)\s*ir|phykir)$";
            if (Regex.IsMatch(middle, spoken5Kir, RegexOptions.IgnoreCase))
            {
                string tail = m.Groups["tail"].Success ? m.Groups["tail"].Value : "";
                return $"{m.Groups["verb"].Value} 5KIR {m.Groups["context"].Value}{tail}".Trim();
            }
        }

        // Whisper sometimes inserts a harmless leading filler/noise word, e.g.
        // "round load 5 K I R protein". Only strip that noise when the remainder is
        // an unmistakable 5KIR PDB command; never apply this globally.
        m = Regex.Match(q,
            @"(?i)^(?:round|ground|brown|around|wrong)\s+(?<verb>download|get|fetch|load|take)\s+(?:pdb\s+)?(?<id>5\s*(?:k|kay|key)\s*(?:i|eye)?\s*(?:r|are))(?:\s+(?:pdb|protein|structure|receptor))?[.!?]*\s*$");
        if (m.Success)
            return $"{m.Groups["verb"].Value} 5KIR protein";

        // Also accept spoken/phonetic 5KIR with no trailing context word.
        // This specifically fixes "Download phi K I R" while leaving
        // "download phytochemical library" untouched.
        m = Regex.Match(q,
            @"(?i)^(?<verb>download|get|fetch|load|take)\s+(?:pdb\s+)?(?:5\s*(?:k|kay|key)\s*(?:i|eye)?\s*(?:r|are)|five\s+(?:k|kay|key)\s+(?:i|eye)?\s*(?:r|are)|(?:phi|phy)\s*(?:k|kay|key)\s*(?:i|eye)?\s*(?:r|are)|phykir)(?:\s+(?:pdb|protein|structure|receptor))?[.!?]*\s*$");
        if (m.Success)
            return $"{m.Groups["verb"].Value} 5KIR protein";

        return q;
    }

    static string NormalizeToolSpeechCommand(string text)
    {
        string q = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        // Whisper often inserts punctuation between command words. For Tool Task
        // commands punctuation is not semantic, so remove it between tokens.
        q = Regex.Replace(q, @"(?<=[A-Za-z0-9])[,;:]+(?=\s|[A-Za-z0-9])", " ");
        q = Regex.Replace(q, @"\s+", " ").Trim();
        return q;
    }

    bool IsHighConfidenceToolCommand(string text)
    {
        string q = NormalizeToolSpeechCommand(NormalizeKnownPdbVoiceCommand(text)).ToLowerInvariant();
        if (IsLockCommand(q, out _) || IsUnlockCommand(q, out _)) return true;
        if (IsClearDataCommand(q) || IsDockingStartCommand(q) || IsCancelDockingCommand(q)) return true;
        if (Regex.IsMatch(q, @"\b(?:remove|delete|hide|restore|show)\s+(?:chain|same)\s+[A-Za-z0-9]\b", RegexOptions.IgnoreCase)) return true;
        if (isProteinViewerOpen?.Invoke() == true && IsViewerContextCommand(NormalizeViewerSpeechCommand(q))) return true;
        if (Regex.IsMatch(q, @"\b(?:zoom|move|pan|rotate|focus|fit|reset|stop|close)\b", RegexOptions.IgnoreCase) &&
            (isProteinViewerOpen?.Invoke() == true || Regex.IsMatch(q, @"\bprotein\s+viewer\b|\bviewer\b", RegexOptions.IgnoreCase))) return true;
        // Known command-memory phrases are deterministic commands. Never send them to
        // the optional LLM planner, because the planner can hallucinate a successful
        // action even when the local control was never touched.
        if (JarvisCommandMemory.MatchesKnownPhrase(q)) return true;
        // Parameterized high-confidence commands are also local (no LLM needed).
        if (ExtractPdbId(q) is not null && Regex.IsMatch(q, @"\b(?:download|get|fetch|load)\b", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(q, @"^(?:enable|disable|tick|untick|turn on|turn off|toggle)\s+.+", RegexOptions.IgnoreCase) &&
            (TryNormalizeLocalToggle(q, out _) ||
             Regex.IsMatch(q, @"(?:missing\s+heavy\s+atoms|missing\s+residues|replace\s+nonstandard\s+residues|missing\s+hydrogens|crystallographic\s+water|polar\s+hydrogens|bad\s+residues|pdbfixer)", RegexOptions.IgnoreCase)))
            return true;
        if (Regex.IsMatch(q, @"\b(?:download|get|fetch)\s+(?:the\s+)?(?:smiles|smiley|smily|smilie)(?:\s+string)?\s+(?:of|for)\s+.+", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(q, @"^\s*(?:input|fill|look up)\s+.+?\s+(?:smiles|smiley|smily|smilie)\s*$", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(q, @"^\s*(?:open|show|view|launch|go\s+to|enter)\s+(?:the\s+)?grid\s+settings\s*$", RegexOptions.IgnoreCase))
            return true;
        return IsDirectPageNavigationCommand(q) || IsExplicitModeCommand(q, out _);
    }

    static bool IsExplicitModeCommand(string text, out JarvisMode requested)
    {
        string q = NormalizeToolSpeechCommand(text).ToLowerInvariant();
        q = Regex.Replace(q, @"[.!?,;:]+$", "").Trim();
        q = Regex.Replace(q, @"\bthe\s+tool\s+task\b", "tool task");
        q = Regex.Replace(q, @"\bthe\s+normal\s+task\b", "normal task");
        requested = JarvisMode.NormalResearch;
        if (q is "tool task" or "tool mode" or "tool" ||
            Regex.IsMatch(q, @"^(?:activate|switch(?: to)?|use|enter|go to|start)\s+(?:tool\s+task|tool\s+mode|tool)$") ||
            Regex.IsMatch(q, @"^(?:tool\s+task|tool\s+mode|tool)\s+(?:activate|on|pannu|pannunga)$"))
        { requested = JarvisMode.ToolTask; return true; }
        if (q is "normal task" or "normal" or "normal research" or "research" or "research mode" ||
            Regex.IsMatch(q, @"^(?:i\s+need|need|please\s+use|use|activate|switch(?: to)?|enter|go to|start)\s+(?:normal(?:\s*/\s*research|\s+research)?|research(?:\s+mode|\s+task)?|normal\s+task)$") ||
            Regex.IsMatch(q, @"^(?:normal(?:\s+task)?|research(?:\s+mode|\s+task)?)\s+(?:activate|on|pannu|pannunga)$"))
        { requested = JarvisMode.NormalResearch; return true; }
        return false;
    }

    bool IsLikelyToolTask(string text)
    {
        string q = Regex.Replace(text ?? "", @"\s+", " ").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(q)) return false;

        if (JarvisAgentBrain.LooksLikeDependencyInstallationTask(q))
            return true;

        // An open Protein Viewer establishes the Tool Task context. Commands such as
        // "zoom continuously" or "remove chain B" are therefore Tool Task commands
        // even when the user does not repeat the word "viewer".
        if (isProteinViewerOpen?.Invoke() == true &&
            Regex.IsMatch(q, @"^(?:zoom(?:\s+(?:in|out))?(?:\s+(?:continuously|continuous))?|remove\s+(?:chain|same)\s+[A-Za-z0-9]|delete\s+(?:chain|same)\s+[A-Za-z0-9]|hide\s+(?:chain|same)\s+[A-Za-z0-9]|restore\s+chain\s+[A-Za-z0-9]|fit|reset\s+view|focus\s+ligand|stop|close\s+(?:viewer|protein\s+viewer))", RegexOptions.IgnoreCase))
            return true;

        // A question can still be an instruction to operate ELB. Examples: 
        // "how do I open molecular docking", "can you prepare aspirin", or
        // "tell jarvis to move to the grid". These must switch to TOOL TASK
        // instead of reaching the generic AI planner.
        if (Regex.IsMatch(q, @"\b(?:open|view|launch|start|close|move|go to|navigate|take me to|take me over to|bring me to|send me to|switch to|prepare|prep|load|download|fetch|select|clear|save|lock|unlock|remove|delete|restore|show|hide|zoom|focus|rotate|stop|set|change|resize|center|centre)\b"))
        {
            if (Regex.IsMatch(q, @"\b(?:molecular docking|docking|ligand|ligands|receptor|receptors|grid|grid box|viewer|protein|pdb|pdb id|module|section|panel|vina|meeko|pdbfixer|open babel|smiles|folder|molecule converter|molecular converter|converter|phytochemical library|phytochemical|binding site|binding pocket|p2rank|results|settings|dashboard)\b"))
                return true;
        }

        return JarvisAgentBrain.LooksLikeToolCommand(q) || JarvisCommandMemory.MatchesKnownPhrase(q);
    }

    string ModeSwitchSuggestion(bool toTool)
    {
        return toTool
            ? "Jarvis: Tool Task required. Switch with `activate tool task`."
            : "Jarvis: Normal / Research Task required. Switch with `activate normal task`.";
    }

    static string AmbiguousModePrompt() => "Do you want Tool Task or Normal Task?";

    string GetReadyStateText() => mode switch
    {
        JarvisMode.ToolTask => "● READY — TOOL TASK",
        JarvisMode.NormalResearch => "● READY — NORMAL TASK",
        _ => "● READY — CHOOSE TASK"
    };

    public string GetModeName() => mode switch
    {
        JarvisMode.ToolTask => "TOOL TASK",
        JarvisMode.NormalResearch => "NORMAL TASK",
        _ => "UNSELECTED"
    };

    public string GetLockName() => lockStack.Count == 0 ? "none" : string.Join(" > ", lockStack);

    public void ApplyTheme(bool dark)
    {
        Color bg = dark ? Color.FromArgb(14, 20, 31) : Color.White;
        Color panelBg = dark ? Color.FromArgb(18, 26, 39) : PanelBgDefault;
        Color panel2 = dark ? Color.FromArgb(25, 34, 50) : Panel2Default;
        Color border = dark ? Color.FromArgb(61, 73, 92) : BorderDefault;
        Color text = dark ? Color.FromArgb(242, 245, 250) : TextDefault;
        Color muted = dark ? Color.FromArgb(164, 174, 190) : MutedDefault;
        Color accent = dark ? Color.FromArgb(176, 102, 255) : AccentDefault;
        currentPanel2 = panel2; currentText = text; currentAccent = accent; currentBorder = border;

        popup.BackColor = bg;
        popup.ForeColor = text;
        transcript.ForeColor = text;
        transcript.SelectionStart = transcript.TextLength;
        transcript.SelectionLength = 0;
        transcript.SelectionColor = text;
        foreach (Control c in popup.Controls) ApplyThemeRecursive(c, dark, panelBg, panel2, border, accent, text, muted);
        UpdateModeButtons();
    }

    void ApplyThemeRecursive(Control c, bool dark, Color panelBg, Color panel2, Color border, Color accent, Color text, Color muted)
    {
        if (c == voiceWaveform) c.BackColor = panel2;
        if (c is Panel) c.BackColor = c == voiceStatusPanel ? panel2 : panelBg;
        if (c is RichTextBox richTextBox)
        {
            richTextBox.BackColor = panel2;
            richTextBox.ForeColor = text;
            richTextBox.SelectionColor = text;
        }
        if (c is TextBoxBase textBox)
        {
            textBox.BackColor = panel2;
            textBox.ForeColor = text;
        }

        if (c is Label label)
        {
            if (label.ForeColor == AccentDefault || label.ForeColor == Color.FromArgb(176, 102, 255)) label.ForeColor = accent;
            else if (label.ForeColor == ReadyGreen) label.ForeColor = ReadyGreen;
            else label.ForeColor = dark ? text : (label == state ? label.ForeColor : muted);
        }
        if (c is Button button)
        {
            if (button == powerButton || button == clearChatButton || button == normalModeButton || button == toolModeButton || button == voiceSetupButton || button == voiceButton || button == speechMuteButton || button.Text == "API USE")
            {
                button.BackColor = panel2; button.ForeColor = text;
            }
            else if (button.Text == "SEND")
            {
                button.BackColor = accent; button.ForeColor = Color.White;
            }
            button.FlatAppearance.BorderColor = border;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(Math.Min(button.BackColor.R + 16,255), Math.Min(button.BackColor.G + 16,255), Math.Min(button.BackColor.B + 16,255));
        }
        foreach (Control child in c.Controls) ApplyThemeRecursive(child, dark, panelBg, panel2, border, accent, text, muted);
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    static readonly IntPtr HWND_TOPMOST = new(-1);
    static readonly IntPtr HWND_NOTOPMOST = new(-2);
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_SHOWWINDOW = 0x0040;

    void SetJarvisWindowZOrder(bool topMost)
    {
        if (disposed || popup.IsDisposed) return;
        try
        {
            popup.TopMost = topMost;
            if (!popup.IsHandleCreated) return;
            SetWindowPos(popup.Handle, topMost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | (popup.Visible ? SWP_SHOWWINDOW : 0));
        }
        catch { }
    }

    public void SetSecondaryToolOverlay(bool active)
    {
        if (disposed) return;
        secondaryOverlayActive = active;
        // Secondary tool windows (Grid Settings / Grid Viewer / Binding Site tools)
        // must NEVER force-open the JARVIS popup. Preserve the user's visibility choice.
        // When JARVIS is already visible, keep it above the modeless tool window.
        if (active)
        {
            if (!popup.Visible)
            {
                overlayKeepOnTopTimer.Stop();
                return;
            }
            PositionPopup();
            SetJarvisWindowZOrder(true);
            popup.BringToFront();
            overlayKeepOnTopTimer.Start();
        }
        else if (!proteinViewerOverlayActive && isProteinViewerOpen?.Invoke() != true)
        {
            SetJarvisWindowZOrder(false);
            overlayKeepOnTopTimer.Stop();
        }
    }

    public void SetProteinViewerOverlay(bool active)
    {
        if (disposed) return;
        proteinViewerOverlayActive = active;
        if (active)
        {
            PositionPopup();
            if (!popup.Visible) popup.Show(owner);
            // Keep JARVIS above WebView2-backed viewers without taking keyboard focus.
            SetJarvisWindowZOrder(true);
            popup.BringToFront();
            overlayKeepOnTopTimer.Start();
        }
        else if (!secondaryOverlayActive && isProteinViewerOpen?.Invoke() != true)
        {
            SetJarvisWindowZOrder(false);
            overlayKeepOnTopTimer.Stop();
        }
    }

    public void BringPanelToFront()
    {
        if (disposed) return;
        PositionPopup();
        if (!popup.Visible) popup.Show(owner);
        popup.BringToFront();
        popup.Activate();
    }

    public void TogglePanel()
    {
        if (disposed) return;
        if (popup.Visible)
        {
            popup.Hide();
            return;
        }
        PositionPopup();
        if (!popup.Visible) popup.Show(owner);
        popup.BringToFront();
    }

    void PositionPopup()
    {
        if (owner.IsDisposed) return;
        var wa = Screen.FromControl(owner).WorkingArea;
        int x = Math.Max(wa.Left, wa.Right - popup.Width - 18);
        int y = Math.Max(wa.Top, wa.Top + 70);
        popup.Location = new Point(x, y);
    }

    void ClearChat()
    {
        if (disposed) return;
        conversation.Clear();
        try
        {
            transcript.Clear();
            input.Clear();
            if (enabled)
                UpdateUiState(GetReadyStateText(), ReadyGreen);
            else
                UpdateUiState("● OFF", MutedDefault);
        }
        catch { }
    }

    // Called by the dashboard-wide CLEAR DATA action after project data has been
    // confirmed for deletion. JARVIS has no persistent transcript file; the
    // conversation list and visible transcript are both in-memory state.
    public void ClearConversationForGlobalDataReset()
    {
        if (disposed) return;
        ClearChat();
        lastPhytochemicalResearch.Clear();
        lockStack.Clear();
        strictDockingLock = false;
        mode = JarvisMode.None;
        secondaryOverlayActive = false;
        proteinViewerOverlayActive = false;
    }

    void TogglePower()
    {
        if (enabled) DisableAssistant();
        else EnableAssistant();
    }

    void EnableAssistant()
    {
        if (disposed || enabled) return;
        enabled = true;
        // JARVIS itself becomes ready and the local Whisper worker starts warming
        // immediately so the first VOICE press does not pay the model startup cost.
        mode = JarvisMode.None;
        UpdateModeButtons();
        powerButton.Text = "JARVIS ON";
        voiceButton.Enabled = voiceButton.Visible && !voiceBusy;
        speechMuteButton.Enabled = speechMuteButton.Visible && !voiceBusy;
        UpdateUiState(GetReadyStateText(), ReadyGreen);
        AddJarvisMessage("JARVIS is ON. Please choose Tool Task or Normal Task.");
        _ = WarmVoiceWorkerAsync();
        if (wakeWordEnabled && voiceReady) _ = StartWakeWordModeAsync();

        // WarmVoiceWorkerAsync() is intentionally fire-and-forget here; it does not
        // block the UI and still keeps text-only operation available if voice setup fails.
    }

    void DisableAssistant()
    {
        if (!enabled) return;
        enabled = false;
        powerButton.Text = "JARVIS OFF";
        voiceButton.Enabled = false;
        speechMuteButton.Enabled = false;
        voiceService.StopListening();
        _ = voiceService.StopWakeWordMonitoringAsync();
        voiceService.StopSpeaking();
        UpdateUiState("● OFF", MutedDefault);
    }

    async Task RefreshVoiceAvailabilityAsync()
    {
        if (disposed || voiceAvailabilityChecked) return;
        voiceAvailabilityChecked = true;
        try
        {
            var result = await voiceService.CheckReadyAsync();
            SetVoiceReady(result.Success);
        }
        catch { SetVoiceReady(false); }
    }

    void SetVoiceReady(bool ready)
    {
        if (disposed) return;
        voiceReady = ready;
        if (owner.InvokeRequired)
        {
            try { owner.BeginInvoke(new Action(() => SetVoiceReady(ready))); } catch { }
            return;
        }

        // Keep both voice controls visible at all times. Previously an unsuccessful
        // model verification set Visible=false, which made the microphone and mute
        // icons disappear completely and made the user think the controls were removed.
        voiceButton.Visible = true;
        speechMuteButton.Visible = true;

        voiceButton.Enabled = enabled && !voiceBusy && (ready || voiceService.IsInstalled);
        speechMuteButton.Enabled = !voiceBusy;

        speechMuteButton.Text = speechMuted ? "🔇" : "🔊";
        voiceButton.Text = voiceListening ? "⏹" : "🎤";

        voiceButton.AccessibleDescription = voiceListening
            ? "Stop JARVIS voice recording and send the captured speech."
            : ready
                ? "Start local Whisper voice input. Click again to stop and send."
                : "JARVIS Voice is not ready. Click VOICE SETUP first.";

        voiceToolTip.SetToolTip(
            voiceButton,
            voiceListening
                ? "VOICE — click to stop and send"
                : ready
                    ? "VOICE — click to start; click again to stop and send"
                    : "VOICE — voice setup required");
        voiceToolTip.SetToolTip(
            speechMuteButton,
            speechMuted ? "SPEAK — muted (click to unmute)" : "SPEAK — enabled (click to mute)");

        voiceSetupButton.Text = "VOICE SETUP";
        voiceSetupButton.AccessibleDescription = ready
            ? "Whisper is ready. Open to check or repair the local voice dependencies."
            : "Install or repair local Whisper voice support.";

        if (ready)
        {
            // Warm the local whisper.cpp executable in the background so the first
            // microphone click does not need to perform an installation check.
            _ = voiceService.WarmUpAsync(progress: HandleVoiceProgress);
        }
    }

    void ShowVoiceSetupPanel(string message, bool indeterminate = true)
    {
        if (disposed) return;
        if (owner.InvokeRequired)
        {
            try { owner.BeginInvoke(new Action(() => ShowVoiceSetupPanel(message, indeterminate))); } catch { }
            return;
        }
        voiceStatusPanel.Visible = true;
        voiceWaveform.Visible = false;
        voiceProgressBar.Visible = true;
        voiceProgressBar.Style = indeterminate ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        voiceStatusLabel.Text = message;
        voiceStatusLabel.ForeColor = currentText;
    }

    void HandleVoiceProgress(string line)
    {
        if (disposed || string.IsNullOrWhiteSpace(line)) return;
        if (line.StartsWith("VOICE_LEVEL:", StringComparison.OrdinalIgnoreCase))
        {
            if (double.TryParse(line["VOICE_LEVEL:".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out double level))
                voiceWaveform.SetLevel(level);
            return;
        }

        if (line.StartsWith("VOICE_PROGRESS:", StringComparison.OrdinalIgnoreCase))
        {
            string progressText = line["VOICE_PROGRESS:".Length..].Trim();
            var match = Regex.Match(progressText, @"(?<p>\d{1,3})%");
            if (match.Success && int.TryParse(match.Groups["p"].Value, out int percent))
            {
                if (owner.InvokeRequired)
                {
                    try { owner.BeginInvoke(new Action(() => HandleVoiceProgress(line))); } catch { }
                    return;
                }
                voiceStatusPanel.Visible = true;
                voiceProgressBar.Visible = true;
                voiceProgressBar.Style = ProgressBarStyle.Continuous;
                voiceProgressBar.Value = Math.Max(0, Math.Min(100, percent));
                voiceStatusLabel.Text = progressText;
                return;
            }
        }

        string message = line switch
        {
            "VOICE_STAGE:ENGINE_DOWNLOAD" => "Downloading the official whisper.cpp Windows x64 engine…",
            "VOICE_STAGE:ENGINE_READY" => "whisper.cpp engine installed.",
            "VOICE_STAGE:MODEL_DOWNLOAD" => "Downloading multilingual Whisper small model… (larger download, better accuracy)",
            "VOICE_STAGE:MODEL_READY" => "Whisper small model downloaded.",
            _ when line.StartsWith("VOICE_SPEAKER_WARNING:", StringComparison.OrdinalIgnoreCase) => "⚠ " + line["VOICE_SPEAKER_WARNING:".Length..].Trim(),
            "VOICE_AUTO_STOP: end of speech detected" => "END OF SPEECH — stopping capture and transcribing…",
            "VOICE_STAGE:VERIFYING" => "Verifying the local whisper.cpp installation…",
            "VOICE_STAGE:COMPLETE" => "Voice setup complete.",
            "VOICE_TRANSCRIBING" => "TRANSCRIBING — whisper.cpp is converting your speech to text…",
            "VOICE_STAGE:TRANSCRIBING" => "TRANSCRIBING — whisper.cpp is converting your speech to text…",
            "VOICE_STAGE:RECORDING" => wakeWordEnabled
                ? "LISTENING — speak naturally; auto-stop after silence"
                : "LISTENING — speak now; click ⏹ to stop",
            "VOICE_SPEECH_STARTED" => "SPEECH DETECTED — keep speaking; JARVIS is listening",
            "VOICE_LISTENING" => "LISTENING — speak now",
            _ when line.StartsWith("VOICE_CAPTURE_ERROR:", StringComparison.OrdinalIgnoreCase) =>
                "VOICE ERROR — " + line["VOICE_CAPTURE_ERROR:".Length..].Trim(),
            "VOICE_STOPPING" => "STOPPING — finishing capture…",
            _ when line.StartsWith("VOICE_MODEL_ACTIVE:", StringComparison.OrdinalIgnoreCase) =>
                "Whisper active model: " + line["VOICE_MODEL_ACTIVE:".Length..].Trim(),
            _ when line.StartsWith("VOICE_PROGRESS:", StringComparison.OrdinalIgnoreCase) => line["VOICE_PROGRESS:".Length..].Trim(),
            _ when line.Contains("%") && line.Length < 220 => line.Trim(),
            _ => ""
        };

        if (!string.IsNullOrWhiteSpace(message))
        {
            if (owner.InvokeRequired)
            {
                try { owner.BeginInvoke(new Action(() => HandleVoiceProgress(line))); } catch { }
                return;
            }

            voiceStatusPanel.Visible = true;
            voiceStatusLabel.Visible = true;
            voiceStatusLabel.Text = message;
            voiceStatusLabel.ForeColor = line.Equals("VOICE_TRANSCRIBING", StringComparison.OrdinalIgnoreCase)
                ? ReadyGreen
                : currentText;

            if (line.Equals("VOICE_LISTENING", StringComparison.OrdinalIgnoreCase))
            {
                voiceProgressBar.Visible = false;
                voiceWaveform.Visible = true;
            }
            else if (line.Equals("VOICE_TRANSCRIBING", StringComparison.OrdinalIgnoreCase))
            {
                voiceWaveform.Stop();
                voiceWaveform.Visible = false;
                voiceProgressBar.Visible = true;
                voiceProgressBar.Style = ProgressBarStyle.Marquee;
                voiceButton.Enabled = false;
            }
        }
    }

    void ToggleSpeechMute()
    {
        if (disposed) return;
        speechMuted = !speechMuted;
        speechMuteButton.Text = speechMuted ? "🔇" : "🔊";
        speechMuteButton.AccessibleDescription = speechMuted
            ? "JARVIS spoken replies are muted. Click to unmute."
            : "JARVIS spoken replies are enabled. Click to mute.";
        voiceToolTip.SetToolTip(speechMuteButton, speechMuted ? "SPEAK — muted (click to unmute)" : "SPEAK — enabled (click to mute)");
        if (speechMuted) voiceService.StopSpeaking();
        AddJarvisMessage(speechMuted ? "Voice output muted. Text replies remain active." : "Voice output unmuted.");
    }

    void ShowVoiceSpeakingState()
    {
        if (disposed) return;
        voiceStatusPanel.Visible = true;
        voiceProgressBar.Visible = false;
        voiceWaveform.Visible = true;
        voiceStatusLabel.Text = "SPEAKING — JARVIS voice output";
        voiceStatusLabel.ForeColor = currentAccent;
        voiceWaveform.Start();
        voiceWaveform.SetLevel(0.55);
        UpdateUiState("● SPEAKING", currentAccent);
    }

    void HideVoiceActivity()
    {
        if (disposed) return;
        voiceWaveform.Stop();
        voiceWaveform.Visible = false;
        voiceProgressBar.Visible = true;
        voiceStatusPanel.Visible = false;
    }

    async Task SetupVoiceAsync()
    {
        if (disposed || voiceBusy) return;
        voiceBusy = true;
        VoiceSetupProgressForm? setupWindow = null;
        bool setupSucceeded = false;
        string terminalMessage = "Voice setup cancelled.";
        try
        {
            setupWindow = new VoiceSetupProgressForm();
            setupWindow.Show(owner);
            Action<string> setupProgress = line => { HandleVoiceProgress(line); setupWindow?.Report(line); };

            ShowVoiceSetupPanel("Preparing free local whisper.cpp voice recognition…", true);
            UpdateUiState("● VOICE SETUP", Color.Gold);
            voiceSetupButton.Enabled = false;
            voiceButton.Enabled = false;

            setupWindow.Report("VOICE_STAGE:ENGINE_DOWNLOAD");
            var engine = await voiceService.InstallAsync(progress: setupProgress, dependenciesOnly: true);
            if (!engine.Success)
            {
                terminalMessage = engine.Message;
                SetVoiceReady(false);
                MessageBox.Show(owner, engine.Message, "JARVIS Voice Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Default to Whisper small: a deliberate accuracy/size tradeoff. Medium/large remain selectable via Voice settings.
            // Small is larger than base, but remains practical for CPU-only transcription.
            const string model = "small";
            voiceService.ResetListenServerForSetup();
            setupWindow.Report("VOICE_STAGE:MODEL_DOWNLOAD");
            ShowVoiceSetupPanel("Downloading Whisper small model — larger download, better accuracy; CPU-only…", true);
            var configured = await voiceService.ConfigureModelAsync(model, "cpu", "int8", progress: setupProgress);
            if (!configured.Success)
            {
                terminalMessage = configured.Message;
                SetVoiceReady(false);
                MessageBox.Show(owner, configured.Message, "JARVIS Voice Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            setupWindow.Report("VOICE_STAGE:VERIFYING");
            ShowVoiceSetupPanel("Verifying whisper.cpp, Silero VAD and the local model…", true);
            var ready = await voiceService.CheckReadyAsync(progress: setupProgress);
            if (!ready.Success)
            {
                terminalMessage = ready.Message;
                SetVoiceReady(false);
                MessageBox.Show(owner, ready.Message, "JARVIS Voice Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            setupSucceeded = true;
            terminalMessage = "JARVIS Voice is ready — Whisper + live Silero VAD + Hey Jarvis wake word, fully local after setup.";
            SetVoiceReady(true);
            voiceStatusPanel.Visible = false;
            AddJarvisMessage(terminalMessage + " Press 🎤 to speak.");
        }
        catch (Exception ex)
        {
            SetVoiceReady(false);
            terminalMessage = "JARVIS Voice setup error: " + ex.Message;
            MessageBox.Show(owner, terminalMessage, "JARVIS Voice Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (setupWindow is not null && !setupWindow.IsDisposed)
            {
                setupWindow.Complete(setupSucceeded, terminalMessage);
                try { await Task.Delay(setupSucceeded ? 850 : 300); } catch { }
                try { setupWindow.Close(); } catch { }
                try { setupWindow.Dispose(); } catch { }
            }
            voiceStatusPanel.Visible = false;
            voiceSetupButton.Enabled = true;
            voiceButton.Enabled = voiceButton.Visible && enabled;
            voiceBusy = false;
            if (!disposed && enabled) UpdateUiState(GetReadyStateText(), ReadyGreen);
        }
    }

    async Task WarmVoiceWorkerAsync()
    {
        try
        {
            if (disposed || !voiceService.IsInstalled) return;
            // Verify the local voice runtime and publish readiness. Without this,
            // selecting Hey Jarvis before the popup's availability check completes
            // can leave the mode selected but never start its background detector.
            var ready = await voiceService.CheckReadyAsync();
            SetVoiceReady(ready.Success);
            if (ready.Success && enabled && wakeWordEnabled)
                await StartWakeWordModeAsync();
        }
        catch (Exception ex)
        {
            if (!disposed)
                AddJarvisMessage("JARVIS Voice warm-up failed: " + ex.Message);
        }
    }

    void SetWakeWordMode(bool enabledMode)
    {
        if (disposed) return;
        wakeWordEnabled = enabledMode;
        if (!wakeWordEnabled)
        {
            _ = voiceService.StopWakeWordMonitoringAsync();
            voiceStatusPanel.Visible = false;
            voiceWaveform.Stop();
            voiceButton.Text = "🎤";
            voiceToolTip.SetToolTip(voiceButton, "VOICE — Push-to-Talk. Right-click for Hey Jarvis mode.");
            if (enabled) UpdateUiState(GetReadyStateText(), ReadyGreen);
            return;
        }

        if (!enabled)
        {
            AddJarvisMessage("Hey Jarvis mode is selected. Turn JARVIS ON to start background wake-word listening.");
            return;
        }
        _ = StartWakeWordModeAsync();
    }

    async Task StartWakeWordModeAsync()
    {
        if (disposed || !enabled || !wakeWordEnabled || wakeWordStarting || voiceBusy || voiceListening) return;
        if (!voiceReady || !voiceService.IsWakeWordInstalled)
        {
            AddJarvisMessage("Hey Jarvis wake-word models are not installed yet. Run VOICE SETUP first.");
            return;
        }
        wakeWordStarting = true;
        try
        {
            await voiceService.StopWakeWordMonitoringAsync();
            voiceStatusPanel.Visible = true;
            voiceProgressBar.Visible = false;
            voiceWaveform.Visible = true;
            voiceWaveform.Start();
            voiceStatusLabel.Text = "HEY JARVIS — listening for wake word";
            voiceStatusLabel.ForeColor = currentAccent;
            voiceButton.Text = "👂";
            voiceToolTip.SetToolTip(voiceButton, "HEY JARVIS — listening. Click to start a manual command. Right-click to change mode.");
            UpdateUiState("● WAKE LISTENING", currentAccent);
            await voiceService.StartWakeWordMonitoringAsync(score =>
            {
                // WakeWordService invokes this callback off the UI thread. Do not await
                // UI work here and do not start Whisper from the detector worker. First
                // marshal the wake event to the WinForms thread; OnWakeWordDetectedAsync
                // then performs the microphone hand-off exactly once.
                if (disposed || !enabled || !wakeWordEnabled) return Task.CompletedTask;
                try
                {
                    owner.BeginInvoke(new Action(() => _ = OnWakeWordDetectedAsync(score)));
                }
                catch { }
                return Task.CompletedTask;
            }, level => SetVoiceWaveLevel(level));
        }
        catch (Exception ex)
        {
            try { await voiceService.StopWakeWordMonitoringAsync(); } catch { }
            voiceStatusLabel.Text = "WAKE WORD ERROR";
            voiceStatusLabel.ForeColor = Color.Gold;
            AddJarvisMessage("Hey Jarvis mode could not start: " + ex.Message);
        }
        finally { wakeWordStarting = false; }
    }

    async Task OnWakeWordDetectedAsync(double score)
    {
        if (disposed || !enabled || !wakeWordEnabled || voiceBusy || voiceListening) return;

        // Stop the wake monitor completely before opening the command recorder.
        // Waiting for RecordingStopped is important: otherwise Windows may reopen
        // the microphone while the previous WaveInEvent still owns the device.
        voiceStatusLabel.Text = $"WAKE DETECTED — {score:0.00} • speak now";
        voiceStatusLabel.ForeColor = ReadyGreen;
        voiceButton.Text = "⏹";
        voiceWaveform.Start();
        await voiceService.StopWakeWordMonitoringAsync();
        await Task.Delay(80);
        if (disposed || !enabled || !wakeWordEnabled) return;
        await ToggleVoiceAsync();
    }

    void SetVoiceWaveLevel(double level)
    {
        if (disposed) return;
        level = Math.Clamp(level, 0, 1);
        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref lastWaveUiUpdateTick);
        if (now - previous < 70) return;
        Interlocked.Exchange(ref lastWaveUiUpdateTick, now);
        if (voiceWaveform.IsDisposed) return;
        try
        {
            if (voiceWaveform.InvokeRequired) voiceWaveform.BeginInvoke(new Action(() => voiceWaveform.SetLevel(level)));
            else voiceWaveform.SetLevel(level);
        }
        catch { }
    }

    async Task ToggleVoiceAsync()
    {
        if (disposed || !enabled) return;
        if (!voiceReady)
        {
            await SetupVoiceAsync();
            return;
        }

        // The microphone button is also the STOP button while recording. Do not
        // disable it during capture: the second click ends capture and the same
        // request continues through Whisper transcription and the normal JARVIS
        // command pipeline.
        if (voiceListening)
        {
            voiceStatusLabel.Text = "STOPPING — finishing capture, then transcribing...";
            voiceStatusLabel.ForeColor = Color.Gold;
            voiceWaveform.Stop();
            voiceWaveform.Visible = false;
            voiceProgressBar.Visible = false;
            // Keep the STOP button enabled while the native capture device is shutting
            // down. A second click is harmless and this avoids a dead-looking mic button.
            voiceButton.Enabled = true;
            voiceService.StopListening();
            return;
        }

        if (voiceBusy) return;
        await voiceService.StopWakeWordMonitoringAsync();
        voiceBusy = true;
        voiceListening = true;
        try
        {
            voiceButton.Enabled = true;
            voiceButton.Text = "⏹";
            voiceSetupButton.Enabled = false;
            voiceStatusPanel.Visible = true;
            voiceProgressBar.Visible = false;
            voiceStatusLabel.Text = wakeWordEnabled ? "LISTENING — speak naturally; JARVIS auto-stops after silence" : "LISTENING — speak now; click ⏹ to stop and send";
            voiceStatusLabel.ForeColor = ReadyGreen;
            voiceWaveform.Visible = true;
            voiceWaveform.Start();
            UpdateUiState("● LISTENING", ReadyGreen);

            var resultListen = await voiceService.ListenAsync(progress: HandleVoiceProgress, autoStopOnSilence: wakeWordEnabled, onLevel: level => SetVoiceWaveLevel(level));
            voiceWaveform.Stop();
            voiceWaveform.Visible = false;
            if (!resultListen.Success)
            {
                if (!string.Equals(resultListen.Error, "VOICE_CANCELLED", StringComparison.OrdinalIgnoreCase))
                    MessageBox.Show(owner, resultListen.Error, "JARVIS Voice", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!string.IsNullOrWhiteSpace(resultListen.Error) && resultListen.Success)
                AddJarvisMessage("⚠ " + resultListen.Error);

            string transcriptText = resultListen.Transcript.Trim();
            if (transcriptText.Length == 0) return;
            voiceStatusPanel.Visible = true;
            voiceProgressBar.Visible = false;
            voiceWaveform.Visible = true;
            voiceStatusLabel.Text = "HEARD: " + transcriptText;

            // whisper.cpp performs multilingual transcription. Infer a narrow language hint
            // from the returned text so the existing Tamil/Tanglish routing can still
            // receive a useful signal without the old Python voice stack.
            transcriptText = Regex.Replace(transcriptText, @"^Detected language\s*:\s*[^\r\n]+[\r\n]+", "", RegexOptions.IgnoreCase).Trim();
            if (transcriptText.Length == 0) return;
            await ProcessAsync(transcriptText, true, true, resultListen.Language);
        }
        catch (Exception ex)
        {
            voiceWaveform.Stop();
            MessageBox.Show(owner, "JARVIS Voice error: " + ex.Message, "JARVIS Voice", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            voiceWaveform.Stop();
            voiceListening = false;
            voiceBusy = false;
            voiceSetupButton.Enabled = true;
            voiceButton.AccessibleDescription = "Start local Whisper voice input. Click again to stop; right-click to select Push-to-Talk or Hey Jarvis mode.";
            voiceButton.Enabled = voiceButton.Visible && enabled;
            speechMuteButton.Enabled = speechMuteButton.Visible && !voiceBusy;
            if (!disposed && enabled && wakeWordEnabled)
            {
                voiceStatusPanel.Visible = true;
                voiceProgressBar.Visible = false;
                voiceWaveform.Visible = true;
                voiceWaveform.Start();
                voiceStatusLabel.Text = "HEY JARVIS — listening for wake word";
                voiceStatusLabel.ForeColor = currentAccent;
                voiceButton.Text = "👂";
                voiceToolTip.SetToolTip(voiceButton, "HEY JARVIS — listening. Click for manual command.");
                UpdateUiState("● WAKE LISTENING", currentAccent);
                _ = StartWakeWordModeAsync();
            }
            else
            {
                voiceStatusPanel.Visible = false;
                voiceProgressBar.Visible = true;
                voiceWaveform.Visible = false;
                voiceButton.Text = "🎤";
                voiceToolTip.SetToolTip(voiceButton, "VOICE — Push-to-Talk. Right-click for Hey Jarvis mode.");
                if (!disposed && enabled) UpdateUiState(GetReadyStateText(), ReadyGreen);
            }
        }
    }

    void SubmitText()
    {
        string text = input.Text.Trim();
        input.Clear();
        if (text.Length > 0)
            _ = ProcessAsync(text, true);
    }

    static bool IsSwissAdmeOpenCommand(string text) =>
        Regex.IsMatch((text ?? string.Empty).Trim(),
            @"^(?:open\s+)?swiss\s*adme[.!]?$", RegexOptions.IgnoreCase);

    async Task ProcessAsync(string text, bool echo, bool speakToolResponse = false, string? voiceLanguage = null)
    {
        // The OFF state is a real execution gate. Previously SubmitText/voice could
        // still reach ExecuteAsync while the UI said OFF, making JARVIS appear to work
        // even though it was disabled.
        if (!enabled)
        {
            if (echo) AddUserMessage(text);
            AddJarvisMessage("JARVIS is OFF. Press `JARVIS ON` to enable the assistant.");
            return;
        }
        if (echo) AddUserMessage(text);
        conversation.Add("User: " + text);
        if (conversation.Count > 20) conversation.RemoveRange(0, conversation.Count - 20);
        UpdateUiState("● WORKING", Color.Gold);
        try
        {
            // JARVIS provides a simple SwissADME portal shortcut only.
            // ADME/SMILES lookup, CSV import and download monitoring are not JARVIS features.
            if (IsSwissAdmeOpenCommand(text))
            {
                Process.Start(new ProcessStartInfo("https://www.swissadme.ch/") { UseShellExecute = true });
                AddJarvisMessage("Opening the official SwissADME website in your default browser.");
                return;
            }
            string answer = await ExecuteAsync(text, voiceLanguage);
            conversation.Add("Jarvis: " + answer);
            if (conversation.Count > 20) conversation.RemoveRange(0, conversation.Count - 20);
            AddJarvisMessage(answer);
            if (speakToolResponse && !speechMuted && voiceService.IsInstalled)
            {
                ShowVoiceSpeakingState();
                await voiceService.SpeakAsync(answer);
                HideVoiceActivity();
            }
        }
        catch (Exception ex)
        {
            string msg = "I could not complete that: " + ex.Message;
            AddJarvisMessage(msg);
        }
        finally
        {
            if (enabled) UpdateUiState(GetReadyStateText(), ReadyGreen);
            else UpdateUiState("● OFF", MutedDefault);
        }
    }

    static bool IsViewerCloseCommand(string q) => Regex.IsMatch(q, @"(?:\b(?:close|exit)\b.*\b(?:viewer|protein viewer|protein inspection)\b)|(?:\bclose\s+(?:the\s+)?viewer\b)", RegexOptions.IgnoreCase);

    static bool LooksLikeViewerControl(string q)
    {
        q = Regex.Replace(q ?? "", @"\s+", " ").Trim().ToLowerInvariant();
        return Regex.IsMatch(q, @"\b(?:view|open|close|exit|zoom|move|pan|rotate|stop|fit|focus|reset|remove|delete|restore|show|hide|clear)\b") &&
               Regex.IsMatch(q, @"\b(?:protein|viewer|chain|hetatm|water|molecule|screen|view|receptor|zoom|rotate|move)\b");
    }

    async Task<string> ExecuteViewerFocusedAsync(string text)
    {
        string lower = text.ToLowerInvariant();
        // English + Tanglish command-order variants are handled deterministically
        // while the viewer session is active. These never go to the generic AI planner.
        // IMPORTANT: structure-edit commands must be checked BEFORE the generic
        // viewer fallback. The previous build normalized "heteroatoms" to
        // "hetero atoms", but ExecuteViewerFocusedAsync only tested "hetatm", so
        // valid commands fell through to the misleading "Viewer control mode is
        // active" response instead of executing.
        if (Regex.IsMatch(lower, @"^\s*(?:delete|remove)\s+all\s+hetero\s*atoms?\s*$|^\s*(?:delete|remove)\s+all\s+heteroatoms?\s*$", RegexOptions.IgnoreCase))
            return await viewerCommand("remove_hetatm");
        if (Regex.IsMatch(lower, @"^\s*(?:delete|remove)\s+(?:all\s+)?hetatm\s*$", RegexOptions.IgnoreCase))
            return await viewerCommand("remove_hetatm");
        if (Regex.IsMatch(lower, @"^\s*(?:delete|remove)\s+all\s+waters?\s*$", RegexOptions.IgnoreCase))
            return await viewerCommand("remove_water");
        if (Regex.IsMatch(lower, @"^\s*(?:restore|bring\s+back)\s+all\s*$", RegexOptions.IgnoreCase))
            return await viewerCommand("restore_all");
        if (Regex.IsMatch(lower, @"^\s*(?:restore|bring\s+back)\s+waters?\s*$", RegexOptions.IgnoreCase))
            return await viewerCommand("restore_water");

        if (Regex.IsMatch(lower, @"\b(?:jarvis\s+)?(?:close|exit)\s+(?:the\s+)?(?:protein\s+)?viewer\b")) return await viewerCommand("close_viewer");
        if (Regex.IsMatch(lower, @"\bviewer\s+(?:close|off)\s+(?:pannu|pannunga)\b")) return await viewerCommand("close_viewer");
        var tanglishChainRemove = Regex.Match(text, @"(?i)\bchain\s+([A-Za-z0-9])\s+(?:remove|delete|hide)\s+(?:pannu|pannunga)\b|\b(?:remove|delete|hide)\s+chain\s+([A-Za-z0-9])\s+(?:pannu|pannunga)\b");
        if (tanglishChainRemove.Success)
        {
            string chain = tanglishChainRemove.Groups[1].Success ? tanglishChainRemove.Groups[1].Value : tanglishChainRemove.Groups[2].Value;
            return await viewerCommand("remove_chain:" + chain);
        }
        var tanglishChainRestore = Regex.Match(text, @"(?i)\bchain\s+([A-Za-z0-9])\s+restore\s+(?:pannu|pannunga)\b");
        if (tanglishChainRestore.Success) return await viewerCommand("restore_chain:" + tanglishChainRestore.Groups[1].Value);
        if (Regex.IsMatch(lower, @"\b(?:water|waters)\s+(?:remove|delete)\s+(?:pannu|pannunga)\b")) return await viewerCommand("remove_water");
        if (Regex.IsMatch(lower, @"\b(?:water|waters)\s+restore\s+(?:pannu|pannunga)\b")) return await viewerCommand("restore_water");
        if (Regex.IsMatch(lower, @"\bhetatm\s+(?:remove|delete)\s+(?:pannu|pannunga)\b")) return await viewerCommand("remove_hetatm");
        if (Regex.IsMatch(lower, @"\b(?:restore|bring\s+back)\s+(?:all|everything)\s+(?:pannu|pannunga)\b")) return await viewerCommand("restore_all");
        if (IsViewerCloseCommand(text)) return await viewerCommand("close_viewer");
        if (Regex.IsMatch(lower, @"\b(?:view|open|show)\b.*\bprotein\b|\bview\s+protein\b"))
            return await viewerCommand("open_viewer");
        if (lower.Contains("clear receptor") || lower.Contains("clear the receptor"))
            return await viewerCommand("clear_receptor");
        if (Regex.IsMatch(lower, @"\bremove\b.*\bhetatm\b|\bdelete\b.*\bhetatm\b"))
            return await viewerCommand("remove_hetatm");
        if (Regex.IsMatch(lower, @"\bremove\b.*\b(?:water|waters)\b|\bdelete\b.*\b(?:water|waters)\b"))
            return await viewerCommand("remove_water");
        if (Regex.IsMatch(lower, @"\brestore\s+all\b|\brestore\s+everything\b"))
            return await viewerCommand("restore_all");
        var rh = Regex.Match(text, @"(?i)\brestore\s+(?:specific\s+)?hetatm\s+(.+?)\s*$");
        if (rh.Success) return await viewerCommand("restore_hetatm:" + rh.Groups[1].Value.Trim());
        var rc = Regex.Match(text, @"(?i)\brestore\s+chain\s+([A-Za-z0-9])\b");
        if (rc.Success) return await viewerCommand("restore_chain:" + rc.Groups[1].Value);
        var c = Regex.Match(text, @"(?i)\b(?:remove|delete|hide)\s+(?:chain|same)\s+([A-Za-z0-9])\b");
        if (c.Success) return await viewerCommand("remove_chain:" + c.Groups[1].Value);
        if (Regex.IsMatch(lower, @"\brestore\s+water\b|\brestore\s+waters\b")) return await viewerCommand("restore_water");
        if (Regex.IsMatch(lower, @"\bstop\b|\bstop\s+(?:pannu|pannunga)\b")) return await viewerCommand("motion_stop");
        // Common Whisper phonetic variants for viewer commands. These are intentionally
        // limited to the active Protein Viewer context so scientific text is untouched.
        lower = Regex.Replace(lower, @"\broom\s+(in|out)\b", "zoom $1");
        lower = Regex.Replace(lower, @"\bzooming\s+(in|out)\b", "zoom $1");
        if (Regex.IsMatch(lower, @"\brotate\b.*\b(?:continuously|continuous|continuously)\b|\brotate\s+(?:the\s+)?screen\b|\brotate\b$")) return await viewerCommand("rotate_start");
        if (Regex.IsMatch(lower, @"\bzoom\b.*\b(?:continuously|continuous)\b")) return await viewerCommand(lower.Contains("out") ? "zoom_out_start" : "zoom_in_start");
        if (Regex.IsMatch(lower, @"\bmove\b.*\b(right|left|up|down)\b.*\b(?:continuously|continuous)\b"))
        {
            var m = Regex.Match(lower, @"\b(right|left|up|down)\b");
            return await viewerCommand("move_" + m.Groups[1].Value + "_start");
        }
        if (Regex.IsMatch(lower, @"\bzoom\s+(?:in|up)\b")) return await viewerCommand("zoom_in");
        if (Regex.IsMatch(lower, @"\bzoom\s+(?:out|down)\b")) return await viewerCommand("zoom_out");
        if (Regex.IsMatch(lower, @"\bfocus\b.*\bligand\b")) return await viewerCommand("focus_ligand");
        if (Regex.IsMatch(lower, @"\bfit\b")) return await viewerCommand("fit");
        if (Regex.IsMatch(lower, @"\breset\b.*\bview\b")) return await viewerCommand("reset");
        if (Regex.IsMatch(lower, @"\b(?:move|pan)\s+(right|left|up|down)\b"))
        {
            var m = Regex.Match(lower, @"\b(right|left|up|down)\b");
            return await viewerCommand("pan_" + m.Groups[1].Value);
        }
        if (Regex.IsMatch(lower, @"\brotate\s+(left|right|up|down)\b"))
        {
            var m = Regex.Match(lower, @"\b(left|right|up|down)\b");
            return await viewerCommand("rotate_" + m.Groups[1].Value);
        }
        return "Viewer control mode is active. Use a protein-viewer command or say close viewer.";
    }

    bool LooksLikeNormalResearchRequest(string text)
    {
        string q = Regex.Replace(text ?? "", @"\s+", " ").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(q)) return false;

        bool deterministicNormal = JarvisScientificKnowledge.IsDefinitionQuestion(q) ||
                                   IsPhytochemicalResearchRequest(q) ||
                                   Regex.IsMatch(q, @"\b(?:structural|structure)\s+identifiers?\b", RegexOptions.IgnoreCase);
        if (deterministicNormal) return true;

        // Any message that is already an established Tool Task command is not Normal.
        // The turn resolver will ask the user when both interpretations are plausible.
        if (IsLikelyToolTask(q)) return false;

        bool questionShape = q.EndsWith("?") || Regex.IsMatch(q,
            @"^(?:what|why|how|when|where|which|who|whose|whom|can|could|would|should|is|are|do|does|did|tell me|explain|describe|compare|find|show|list|give me|search|research|investigate|look up|lookup|summarize|summarise|analyze|analyse)\b",
            RegexOptions.IgnoreCase);

        bool scientificTopic = Regex.IsMatch(q,
            @"\b(?:compound|compounds|drug|drugs|ligand|ligands|smiles|iupac|formula|molecular weight|molecular mass|synonym|synonyms|properties|pubchem|chemical|chemistry|pdb|pdb id|protein|proteins|receptor|receptors|structure|resolution|native ligand|small molecule|uniprot|gene|target|targets|binding|biology|mechanism|mechanism of action|molecular docking|autodock vina|meeko|pdbfixer|open babel|imppat|phytochemical|plant|plants|pubmed|google scholar|scholar|paper|papers|article|articles|literature|study|studies|research|disease|diabetes|cancer|hypertension|pharmacology|pharmacokinetics|toxicology|bioinformatics)\b",
            RegexOptions.IgnoreCase);

        bool tanglishResearch = Regex.IsMatch(q,
            @"\b(?:oda|ku|pathi|patthi|enna|epdi|eppadi|sollu|sollunga|irukku|irukka)\b.*\b(?:molecular|weight|formula|smiles|protein|pdb|ligand|target|mechanism|plant|compound|drug|research|paper|literature|structure|properties)\b",
            RegexOptions.IgnoreCase)
            || Regex.IsMatch(q,
            @"\b(?:molecular|weight|formula|smiles|protein|pdb|ligand|target|mechanism|plant|compound|drug|research|paper|literature|structure|properties)\b.*\b(?:oda|ku|pathi|patthi|enna|epdi|eppadi|sollu|sollunga)\b",
            RegexOptions.IgnoreCase);

        bool phytochemicalResearch = Regex.IsMatch(q,
            @"\b(?:search|find|show|list|give)\b.*\b(?:diabetic|diabetes|condition|disease|phytochemical|plant|plants)\b"
            + @"|\b(?:diabetic|diabetes|condition|disease|phytochemical|plant|plants)\b.*\b(?:related|containing|contains|associated|plants)\b",
            RegexOptions.IgnoreCase);

        bool scientificLookup = Regex.IsMatch(q,
            @"^(?:pdb\s*)?[0-9][a-z0-9]{3}\b$|^\s*uniprot\s+[a-z0-9-]+\s*$|^\s*[^?]{1,100}\s+(?:molecular weight|molecular formula|smiles|synonyms?|iupac name|properties)\s*$",
            RegexOptions.IgnoreCase);

        // Normal Task is intentionally open-ended: a broad scientific question is enough.
        return (questionShape && (scientificTopic || tanglishResearch || phytochemicalResearch))
            || tanglishResearch
            || phytochemicalResearch
            || scientificLookup;
    }

    bool ShouldAskForMode(string text)
    {
        bool tool = IsLikelyToolTask(text);
        bool normal = LooksLikeNormalResearchRequest(text);
        return tool == normal;
    }

    static string? GetDirectNavigationPage(string text)
    {
        string q = Regex.Replace(text ?? "", @"\s+", " ").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(q)) return null;

        // Navigation is a closed, deterministic command family.  Keep "move" here
        // only when it is immediately followed by a destination so Protein Viewer
        // move/pan commands are not mistaken for page navigation.
        if (!Regex.IsMatch(q, @"^(?:go|move|take|bring|send|navigate|open|show|switch)\b", RegexOptions.IgnoreCase))
            return null;

        // "open grid settings" is a tool window, not the application's generic
        // Settings page. Let ExecuteLocalAsync handle that deterministic action.
        if (Regex.IsMatch(q, @"\bgrid\s+settings\b", RegexOptions.IgnoreCase))
            return null;

        if (Regex.IsMatch(q, @"\b(?:molecular\s+docking|docking)\b", RegexOptions.IgnoreCase))
            return "Molecular Docking";
        if (Regex.IsMatch(q, @"\b(?:molecule\s+converter|molecular\s+converter|converter)\b", RegexOptions.IgnoreCase))
            return "Molecule Converter";
        if (Regex.IsMatch(q, @"\b(?:binding\s+site\s+prediction|binding\s+site|binding\s+pocket|binding\s+pockets)\b", RegexOptions.IgnoreCase))
            return "Binding Site Prediction";
        if (Regex.IsMatch(q, @"\bphytochemical\s+library\b", RegexOptions.IgnoreCase))
            return "Phytochemical Library";
        if (Regex.IsMatch(q, @"\b(?:dashboard|home)\b", RegexOptions.IgnoreCase))
            return "Dashboard";
        if (Regex.IsMatch(q, @"\bresults\b", RegexOptions.IgnoreCase))
            return "Results";
        if (Regex.IsMatch(q, @"\bsettings\b", RegexOptions.IgnoreCase))
            return "Settings";
        return null;
    }

    static bool IsDirectPageNavigationCommand(string text) =>
        GetDirectNavigationPage(text) != null;

    // Execute the navigation on the WinForms UI thread and wait for it to complete.
    // The old BeginInvoke() was fire-and-forget, so JARVIS could reply successfully
    // before the page change was actually posted/executed.  In some UI states this
    // made "move to molecular docking" appear understood but not executed.
    void ShowPageSafe(string page)
    {
        if (disposed || owner.IsDisposed || owner.IsHandleCreated == false) return;
        try
        {
            if (owner.InvokeRequired)
                owner.Invoke(new Action(() => showPage(page)));
            else
                showPage(page);
        }
        catch (ObjectDisposedException) { }
        catch { }
    }

    async Task<string> ExecuteAsync(string raw, string? voiceLanguage = null)
    {
        string originalText = (raw ?? "").Trim();
        if (originalText.Length == 0) return "Tell me what you want me to do.";

        // Mode commands are deterministic control commands, not ambiguous chat.
        // Resolve them before normalization/routing so voice and typed input are identical.
        if (IsExplicitModeCommand(originalText, out var directRequestedMode))
        {
            SetMode(directRequestedMode, false);
            return directRequestedMode == JarvisMode.ToolTask
                ? "I have activated Tool Task mode."
                : "I have activated Normal Task mode.";
        }

        string rawNormalized = JarvisAgentBrain.Normalize(originalText);
        if (rawNormalized.Length == 0) return "Tell me what you want me to do.";

        // Tool Task is a closed command language. Before the generic word-level
        // normalizer runs, conservatively snap the whole transcript to a single
        // literal command-memory phrase. Normal Task never uses this so free-form
        // scientific questions cannot be rewritten into commands.
        string text;
        if (mode == JarvisMode.ToolTask &&
            JarvisCommandMemory.TrySnapPhrase(rawNormalized, out string snappedPhrase, out _))
        {
            text = snappedPhrase;
        }
        else
        {
            text = JarvisLanguageUnderstanding.NormalizeForJARVIS(rawNormalized);
        }

        if (text.Length == 0) return "Tell me what you want me to do.";
        string toolText = NormalizeToolSpeechCommand(NormalizeKnownPdbVoiceCommand(text));

        // Explicit page navigation always wins over Protein Viewer context.
        // Resolve the destination deterministically and execute it on the UI thread.
        // This guarantees that "move to molecular docking" changes the actual page
        // before JARVIS reports success.
        string? directNavigationPage = GetDirectNavigationPage(toolText);
        if (directNavigationPage != null)
        {
            ShowPageSafe(directNavigationPage);
            return EnsureFirstPersonCompletion($"Opening {directNavigationPage}.");
        }

        // Re-check mode commands after language cleanup so Whisper variants such as
        // "activte tool task" are corrected before normal/tool routing.
        if (IsExplicitModeCommand(toolText, out var normalizedRequestedMode))
        {
            SetMode(normalizedRequestedMode, false);
            return normalizedRequestedMode == JarvisMode.ToolTask
                ? "I have activated Tool Task mode."
                : "I have activated Normal Task mode.";
        }

        string greetingText = Regex.Replace(text, @"[.!?,;:]+$", "").Trim().ToLowerInvariant();
        if (greetingText is "hi" or "hello" or "hey" or "hi jarvis" or "hello jarvis" or "hey jarvis")
            return "Hi! I'm JARVIS. What can I do for you?";
        if (Regex.IsMatch(greetingText, @"\bwho\s+(?:created|made)\s+(?:you|jarvis)\b") ||
            Regex.IsMatch(greetingText, @"\bwho\s+is\s+your\s+creator\b"))
            return "I was created by Elbin Roshak for ELB-DockTool.";
        if (Regex.IsMatch(greetingText, @"\b(?:introduce|tell)\s+(?:yourself|me\s+about\s+yourself)\b"))
            return "I'm JARVIS, the AI assistant built into ELB-DockTool. I can operate the docking workflow through Tool Task, answer scientific questions through Normal Task, and use local Whisper voice input.";

        if (Regex.IsMatch(text, @"\b(?:api|ai)\s*(?:setup|settings?)\b|\b(?:configure|set up|setup)\s+(?:gemini|google\s+gemini)\b", RegexOptions.IgnoreCase))
        {
            if (strictDockingLock)
                return "A docking run is in progress, so Tool Task is strictly locked. Finish or cancel docking before opening API USE.";
            ShowApiUseDialog();
            return "API USE is open. Configure your Gemini API key there for broader Normal Task answers.";
        }

        // A numbered selection is recognized only when it matches the most recent
        // phytochemical research result list. This is the single research-to-tool bridge.
        if (TryGetPhytochemicalSelection(originalText, out string? earlySelectedPlant))
        {
            if (phytochemicalPlantBridge == null)
                return "The Phytochemical Library bridge is not available in this build.";
            return EnsureFirstPersonCompletion(phytochemicalPlantBridge(earlySelectedPlant!));
        }

        // A compound-specific lookup such as "what is the SMILES and molecular formula of
        // quercetin" is NOT a definition question. Route it to the authoritative PubChem
        // handler instead of returning the local definition of the word SMILES.
        bool compoundLookup = Regex.IsMatch(originalText,
            @"\b(?:smiles?|inchi|inchi ?key|molecular\s+(?:formula|weight|mass)|chemical\s+formula|properties?)\b.*\b(?:of|for)\b|\b(?:of|for)\b.*\b(?:smiles?|inchi|inchi ?key|molecular\s+(?:formula|weight|mass)|chemical\s+formula|properties?)\b",
            RegexOptions.IgnoreCase);
        bool normalDefinition = JarvisScientificKnowledge.IsDefinitionQuestion(originalText) && !compoundLookup;
        bool phytochemicalResearch = IsPhytochemicalResearchRequest(originalText);
        bool structuralIdentifierLookup = Regex.IsMatch(originalText, @"\b(?:structural|structure)\s+identifiers?\b|\b(?:SMILES|InChI|InChIKey)\b", RegexOptions.IgnoreCase) &&
                                          Regex.IsMatch(originalText, @"\b(?:of|for)\b|\b(?:find|show|give|what are|list)\b", RegexOptions.IgnoreCase);
        bool authoritativeResearch = researchService.ShouldResearch(originalText);
        bool authoritativeScientificFact = researchService.RequiresAuthoritativeScientificSource(originalText);

        // CATEGORY-FIRST ROUTING:
        // Scientific/research requests are Normal Task even if the previous turn was
        // Tool Task. Application navigation/operations are Tool Task even if Advanced
        // AI is enabled. The current mode is only a tie-breaker for true ambiguity.
        bool normalIntent = normalDefinition || phytochemicalResearch || structuralIdentifierLookup ||
                            compoundLookup || authoritativeResearch || authoritativeScientificFact ||
                            LooksLikeNormalResearchRequest(originalText);
        bool toolIntent = IsLikelyToolTask(text);

        // jarvis_stt reports Tamil separately from the transcript. Use that signal as
        // a narrow Normal Task hint for question-shaped Tanglish utterances, but never
        // override an established deterministic Tool Task command.
        if (!toolIntent &&
            string.Equals(voiceLanguage, "ta", StringComparison.OrdinalIgnoreCase) &&
            (text.EndsWith("?") || Regex.IsMatch(text,
                @"^(?:enna|epdi|eppadi|sollu|sollunga|irukka|irukku|yen|ethukku|eppadi)\b",
                RegexOptions.IgnoreCase)))
        {
            normalIntent = true;
        }

        // A manually selected mode is authoritative. Do not silently switch the UI
        // because a fuzzy classifier guessed a different category. This fixes the
        // Tool Task -> Normal Task flip seen with commands such as "enable missing
        // heavy atoms". Explicit mode commands above remain the only mode switch.
        if (mode == JarvisMode.ToolTask && !IsApplicationKnowledgeQuestion(text) && normalIntent && !toolIntent)
            return ModeSwitchSuggestion(false);
        if (mode == JarvisMode.NormalResearch && toolIntent && !normalIntent)
            return ModeSwitchSuggestion(true);

        if (mode == JarvisMode.ToolTask) toolIntent = true;
        else if (mode == JarvisMode.NormalResearch) normalIntent = true;

        if (!toolIntent && !normalIntent)
            return AmbiguousModePrompt();

        JarvisMode turnMode = toolIntent && !normalIntent ? JarvisMode.ToolTask :
                              normalIntent && !toolIntent ? JarvisMode.NormalResearch : mode;
        if (turnMode == JarvisMode.None) return AmbiguousModePrompt();
        mode = turnMode;
        UpdateModeButtons();

        // Universal explanation queries are allowed from any Tool Task lock state.
        if (turnMode == JarvisMode.ToolTask && IsApplicationKnowledgeQuestion(text))
            return await AnswerApplicationExplanationLocal(originalText).ConfigureAwait(false);

        if (turnMode == JarvisMode.NormalResearch)
        {
            // Authoritative live research must run BEFORE the local glossary.
            // Previously "what is PDB 6LU7..." was intercepted by the generic
            // glossary entry for "PDB" and never reached RCSB.
            if (researchService.ShouldResearch(originalText) ||
                researchService.RequiresAuthoritativeScientificSource(originalText))
            {
                string researchAnswer = await researchService.ResearchAsync(originalText).ConfigureAwait(false);
                if (IsPhytochemicalResearchRequest(originalText) ||
                    researchAnswer.Contains("IMPPAT medicinal plants", StringComparison.OrdinalIgnoreCase) ||
                    researchAnswer.Contains("IMPPAT phytochemicals associated", StringComparison.OrdinalIgnoreCase) ||
                    researchAnswer.Contains("plants containing", StringComparison.OrdinalIgnoreCase))
                    RememberPhytochemicalResults(researchAnswer);
                return researchAnswer;
            }

            if (JarvisScientificKnowledge.TryAnswer(originalText, out string localDefinition))
                return localDefinition;

            if (IsPhytochemicalResearchRequest(originalText))
            {
                string phytochemicalAnswer = await researchService.ResearchPhytochemicalPlantsAsync(originalText);
                RememberPhytochemicalResults(phytochemicalAnswer);
                return phytochemicalAnswer;
            }

            // Offline Normal Task knowledge comes before the optional API layer. This
            // keeps common ELB-DockTool procedures, troubleshooting, project identity,
            // and ordinary conversation available even when no API key is configured.
            if (JarvisOfflineKnowledge.TryAnswer(originalText, out string offlineAnswer))
                return offlineAnswer;

            // Normal Task is an open answering layer. At this point any
            // authoritative scientific lookup has already been handled above.
            // DEFAULT mode never requires an API. Keep deterministic knowledge/research
            // authoritative; open-ended answers are delegated only in ADVANCED mode.
            string groundingContext = FindUiCatalogGrounding(originalText);
            if (string.IsNullOrWhiteSpace(groundingContext))
                groundingContext = BuildApplicationWorkflowGrounding(originalText);

            if (!researchService.IsAdvancedMode)
            {
                if (!string.IsNullOrWhiteSpace(groundingContext))
                    return "You are asking about an ELB-DockTool control/workflow detail. DEFAULT mode does not call an external AI service, so I cannot generate an open-ended explanation here. Configure and verify an API key to use ADVANCED mode.";
                return BuildDefaultNormalAnswer(originalText);
            }

            return await researchService.AnswerGeneralAsync(
                originalText,
                JarvisAgentBrain.BuildBoundedConversation(conversation),
                groundingContext);
        }

        // Strict docking state takes precedence over every normal section lock.
        if (strictDockingLock)
        {
            if (IsCancelDockingCommand(toolText))
            {
                string result = await ExecuteLocalAsync("cancel docking");
                return EnsureFirstPersonCompletion(result);
            }
            if (IsStrictUnlockCommand(toolText))
            {
                strictDockingLock = false;
                return "I have exited the strict docking lock. Tool Task commands are available again.";
            }
            return "A docking run is in progress, so Tool Task is strictly locked. Say `cancel docking` to stop it, or `unlock docking` to leave the strict lock.";
        }

        // Tool Task: enforce the local lock state before allowing the agent planner to
        // touch the application. This is intentionally outside the LLM so the model can
        // never bypass a lock by producing a clever paraphrase.
        // Protein Viewer is an AI-only command context. Route valid viewer commands
        // before the generic section-lock gate. This lock must never block valid viewer
        // commands and must never disable manual GUI controls.
        if (isProteinViewerOpen?.Invoke() == true)
        {
            string viewerText = NormalizeViewerSpeechCommand(toolText);
            if (IsViewerContextCommand(viewerText))
                return await ExecuteViewerFocusedAsync(viewerText);
            toolText = viewerText;
        }

        string? lockReply = CheckToolLock(toolText);
        if (lockReply != null) return lockReply;

        if (IsClearDataCommand(toolText))
        {
            return "To erase ELB DockTool project data across the application, use Dashboard → CLEAR DATA. The button asks for confirmation and clears ELB-managed receptors, ligands, docking/workspace outputs, binding-site outputs, imported SwissADME results, caches, current module selections, results and JARVIS chat. It preserves the application, bundled reference datasets, installed dependencies and saved tool configuration. This chat command did not delete anything.";
        }

        if (IsDockingStartCommand(toolText) && lockStack.Any(x => x.Equals("Ligands", StringComparison.OrdinalIgnoreCase)))
            return "I cannot start docking while the Ligands section is locked. Please say `unlock ligands` first.";

        if (IsLockCommand(toolText, out string? lockName))
        {
            EnterLock(lockName!);
            return $"I have locked JARVIS to {lockName}. Say `{UnlockPhrase(lockName!)}` to leave this lock.";
        }
        if (IsUnlockCommand(toolText, out string? unlockName))
        {
            return ExitLock(unlockName);
        }

        // TOOL TASK is a closed, deterministic command system. It never calls
        // Gemini or any other external AI service.
        // Known commands use the canonical text; unrecognized commands are executed
        // locally and return a clear failure instead of being guessed by an API.
        string answer = await ExecuteLocalAsync(IsHighConfidenceToolCommand(toolText) ? toolText : text);

        if (IsDockingStartCommand(originalText) && !answer.Contains("failed", StringComparison.OrdinalIgnoreCase) &&
            !answer.Contains("could not", StringComparison.OrdinalIgnoreCase) &&
            !answer.Contains("cannot", StringComparison.OrdinalIgnoreCase))
        {
            strictDockingLock = true;
            return EnsureFirstPersonCompletion(answer) + " I have entered the strict docking lock. Say `cancel docking` to stop the run or `unlock docking` to leave the strict lock.";
        }

        return EnsureFirstPersonCompletion(answer);
    }

    static string EnsureFirstPersonCompletion(string? answer)
    {
        string s = (answer ?? "").Trim();
        if (s.Length == 0) return "I could not complete that request.";
        // Keep existing detailed responses intact. Only normalize common planner
        // fragments that otherwise read like detached system output.
        s = Regex.Replace(s, @"^(?:Done|Completed successfully)\s*[:.!-]?\s*", "I have completed that request. ", RegexOptions.IgnoreCase);
        return s.Trim();
    }

    static string BuildApplicationWorkflowGrounding(string question)
    {
        string q = (question ?? "").ToLowerInvariant();
        if (q.Contains("workflow") || q.Contains("sequence"))
            return "### ELB-DockTool workflow\n\nReceptor → PDBFixer/cleanup → Meeko receptor preparation → ligand preparation → docking grid → AutoDock Vina → result review.\n\nThis is information only; JARVIS will not operate the tool while NORMAL TASK is active.";
        if (q.Contains("module") || q.Contains("section") || q.Contains("panel"))
            return "ELB-DockTool contains receptor preparation, receptor management, ligand preparation, docking/grid, converter, results and settings areas. Use TOOL TASK when you want JARVIS to operate one of them.";
        return "";
    }

    async Task<string> AnswerApplicationExplanationLocal(string question)
    {
        string grounding = FindUiCatalogGrounding(question);
        if (!string.IsNullOrWhiteSpace(grounding))
        {
            if (!researchService.IsAdvancedMode)
                return "I found the matching control in the live UI catalog, but explaining its role is an open-ended answer. Configure and verify an API key to use ADVANCED mode.";

            string answer = await researchService.AnswerGeneralAsync(
                question,
                JarvisAgentBrain.BuildBoundedConversation(conversation),
                grounding).ConfigureAwait(false);
            return answer;
        }

        if (!researchService.IsAdvancedMode)
            return "I can only explain a control when its exact name is present in the live UI catalog. DEFAULT mode also does not call an external AI service. Configure and verify an API key for ADVANCED open-ended answers.";

        return await researchService.AnswerGeneralAsync(
            question,
            JarvisAgentBrain.BuildBoundedConversation(conversation),
            "").ConfigureAwait(false);
    }

    string FindUiCatalogGrounding(string question)
    {
        string catalog = getUiCatalog?.Invoke() ?? "";
        if (string.IsNullOrWhiteSpace(catalog)) return "";
        if (catalog.Length > 16000) catalog = catalog[..16000];

        string normalizedQuestion = NormalizeCatalogText(question);
        if (normalizedQuestion.Length == 0) return "";

        var matches = new List<(int Score, string Line)>();
        foreach (string rawLine in catalog.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            string name = ExtractCatalogName(line);
            string normalizedName = NormalizeCatalogText(name);
            if (normalizedName.Length == 0) continue;

            string[] nameWords = normalizedName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Do not let broad words such as "button", "settings", "receptor", or
            // "viewer" classify an arbitrary question. A catalog match is valid only
            // when the actual control/field name appears verbatim in the question.
            bool strongName = nameWords.Length >= 2 || normalizedName.Length >= 8;
            if (!strongName) continue;
            if (!Regex.IsMatch(normalizedQuestion, $@"(?<![a-z0-9]){Regex.Escape(normalizedName)}(?![a-z0-9])", RegexOptions.IgnoreCase))
                continue;

            int score = normalizedName.Length * 10 + nameWords.Length;
            matches.Add((score, line));
        }

        return string.Join("\n", matches
            .OrderByDescending(x => x.Score)
            .Select(x => x.Line)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5));
    }

    static string ExtractCatalogName(string line)
    {
        int close = line.IndexOf("] ", StringComparison.Ordinal);
        string value = close >= 0 ? line[(close + 2)..] : line;
        int equals = value.IndexOf(" =", StringComparison.Ordinal);
        if (equals >= 0) value = value[..equals];

        if (value.Contains("text=", StringComparison.OrdinalIgnoreCase))
        {
            var m = Regex.Match(value, @"(?:^|\|)text=([^|]+)", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value.Trim();
        }
        return value.Trim();
    }

    static string NormalizeCatalogText(string text)
    {
        return Regex.Replace((text ?? "").ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
    }

    static bool IsConfirmationYes(string text) => Regex.IsMatch(text.Trim(), @"^(?:ok|okay|yes|confirm|confirmed|sari|seringa|seri|aama|amam|do it|proceed)$", RegexOptions.IgnoreCase);
    static bool IsConfirmationNo(string text) => Regex.IsMatch(text.Trim(), @"^(?:cancel|no|stop|don't|dont|venam|vendam|illai|illa|cancel pannunga)$", RegexOptions.IgnoreCase);
    static bool IsClearDataCommand(string text) => Regex.IsMatch(text, @"\b(?:clear data|clear all data|clear overall data|delete all data|erase all data)\b", RegexOptions.IgnoreCase);
    static bool IsDockingStartCommand(string text) => Regex.IsMatch(text, @"\b(?:start docking|execute docking|run docking|begin docking)\b", RegexOptions.IgnoreCase);
    static bool IsCancelDockingCommand(string text) => Regex.IsMatch(text, @"\b(?:cancel docking|stop docking|dock(?:ing)? cancel)\b", RegexOptions.IgnoreCase);
    static bool IsStrictUnlockCommand(string text) => Regex.IsMatch(text.Trim(), @"^(?:unlock|unlock docking|unlock tool task)$", RegexOptions.IgnoreCase);

    static string NormalizeLockName(string name)
    {
        string n = Regex.Replace(name.Trim(), @"\s+", " ");
        return n switch
        {
            var x when x.Equals("receptor preparation", StringComparison.OrdinalIgnoreCase) ||
                       x.Equals("receptor prep", StringComparison.OrdinalIgnoreCase) => "Receptor Preparation",
            var x when x.Equals("receptors", StringComparison.OrdinalIgnoreCase) => "Receptors",
            var x when x.Equals("receptor", StringComparison.OrdinalIgnoreCase) => "Receptors",
            var x when x.Equals("ligands", StringComparison.OrdinalIgnoreCase) => "Ligands",
            var x when x.Equals("ligand", StringComparison.OrdinalIgnoreCase) => "Ligands",
            var x when x.Equals("energy", StringComparison.OrdinalIgnoreCase) => "Energy",
            var x when x.Contains("smiles") => "SMILES-to-PDBQT",
            var x when x.Contains("grid settings") => "Grid Settings",
            var x when x.Contains("grid viewer") => "Grid Viewer",
            var x when x.Contains("protein viewer") || x.Equals("viewer", StringComparison.OrdinalIgnoreCase) => "Protein Viewer",
            _ => n
        };
    }

    static bool IsLockCommand(string text, out string? lockName)
    {
        lockName = null;
        Match m = Regex.Match(NormalizeToolSpeechCommand(text), @"^(?:lock|enter lock|lock into)\s+(.+?)\s*$", RegexOptions.IgnoreCase);
        if (!m.Success)
            m = Regex.Match(NormalizeToolSpeechCommand(text), @"^(.+?)\s+(?:lock|lock pannu|lock pannunga)$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        string n = NormalizeLockName(m.Groups[1].Value);
        string[] allowed = { "Receptor Preparation", "Receptors", "Ligands", "Energy", "SMILES-to-PDBQT", "Grid Settings", "Grid Viewer", "Protein Viewer" };
        lockName = allowed.FirstOrDefault(x => x.Equals(n, StringComparison.OrdinalIgnoreCase));
        return lockName != null;
    }

    static bool IsUnlockCommand(string text, out string? unlockName)
    {
        unlockName = null;
        Match m = Regex.Match(NormalizeToolSpeechCommand(text), @"^(?:unlock|exit lock|leave)\s+(.+?)\s*$", RegexOptions.IgnoreCase);
        if (!m.Success)
            m = Regex.Match(NormalizeToolSpeechCommand(text), @"^(.+?)\s+(?:unlock|unlock pannu|unlock pannunga)$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        string n = NormalizeLockName(m.Groups[1].Value);
        string[] allowed = { "Receptor Preparation", "Receptors", "Ligands", "Energy", "SMILES-to-PDBQT", "Grid Settings", "Grid Viewer", "Protein Viewer" };
        unlockName = allowed.FirstOrDefault(x => x.Equals(n, StringComparison.OrdinalIgnoreCase));
        return unlockName != null;
    }

    void EnterLock(string lockName)
    {
        if (lockStack.Count > 0 && lockStack[^1].Equals(lockName, StringComparison.OrdinalIgnoreCase)) return;
        lockStack.Add(lockName);
    }

    string ExitLock(string? requested)
    {
        if (lockStack.Count == 0) return "No JARVIS section is currently locked.";
        string current = lockStack[^1];
        if (!string.IsNullOrWhiteSpace(requested) && !current.Equals(requested, StringComparison.OrdinalIgnoreCase))
            return LockedResponse(current, UnlockPhrase(current));
        lockStack.RemoveAt(lockStack.Count - 1);
        return lockStack.Count == 0
            ? $"I have unlocked {current}. JARVIS is back to the module-level Tool Task scope."
            : $"I have unlocked {current}. The outer {lockStack[^1]} lock is still active.";
    }

    static string UnlockPhrase(string lockName) => lockName switch
    {
        "Protein Viewer" => "viewer close",
        "Grid Viewer" => "close grid viewer",
        "Grid Settings" => "close grid settings",
        "SMILES-to-PDBQT" => "close smiles to pdbqt",
        "Energy" => "close energy",
        _ => "unlock " + lockName.ToLowerInvariant()
    };

    string? CheckToolLock(string text)
    {
        if (lockStack.Count == 0) return null;
        if (IsUniversalExplanation(text)) return null;
        if (IsUnlockCommand(text, out string? requested)) return ExitLock(requested);
        if (IsStrictUnlockCommand(text)) return null;
        string current = lockStack[^1];
        if (IsContextCommand(text, current)) return null;
        return LockedResponse(current, UnlockPhrase(current));
    }

    static bool IsUniversalExplanation(string text) => Regex.IsMatch(text.Trim(), @"^(?:what is|explain|tell me about)\b", RegexOptions.IgnoreCase);

    static string LockedResponse(string current, string phrase) => $"I am locked to {current}. That command is outside this lock. Say `{phrase}` to unlock this section.";

    static bool IsContextCommand(string text, string context)
    {
        string q = text.ToLowerInvariant();
        return context switch
        {
            "Receptor Preparation" => Regex.IsMatch(q, @"\b(?:pdb|receptor|pdbfixer|heavy atoms|missing residues|nonstandard|hydrogens|water|hetatm|chain|prepare|charge|ph|output|protein viewer|viewer|restore|delete|remove|select|save|open)\b"),
            "Receptors" => Regex.IsMatch(q, @"\b(?:receptor|grid|folder|select|save|clear|viewer|center|centre|size|box|move|resize|open|close)\b"),
            "Ligands" => Regex.IsMatch(q, @"\b(?:ligand|load|clear|save|open|direct|energy|smiles|pdbqt|hydrogen|gasteiger|3d|minimi|force field|algorithm|steps)\b"),
            "Energy" => Regex.IsMatch(q, @"\b(?:energy|force field|algorithm|steps|minimi|hydrogen|gasteiger|3d|convert|cancel|close|open)\b"),
            "SMILES-to-PDBQT" => Regex.IsMatch(q, @"\b(?:smiles|compound|name|pdbqt|hydrogen|ph|minimi|force field|algorithm|steps|close|clear)\b"),
            "Grid Settings" => Regex.IsMatch(q, @"\b(?:grid|center|centre|size|x|y|z|viewer|close|save|box)\b"),
            "Grid Viewer" => Regex.IsMatch(q, @"\b(?:grid|box|move|resize|increase|decrease|center|centre|residue|screen|scroll|save|close|up|down|left|right)\b"),
            "Protein Viewer" => Regex.IsMatch(q, @"\b(?:viewer|zoom|move|pan|rotate|focus|fit|reset|stop|close|chain|water|hetatm|restore|delete|remove)\b"),
            _ => false
        };
    }

    static string NormalizeViewerSpeechCommand(string text)
    {
        string q = NormalizeToolSpeechCommand(text).ToLowerInvariant();
        q = Regex.Replace(q, @"[.!?,;:]+", " ");
        q = Regex.Replace(q, @"\s+", " ").Trim();

        // Whisper phonetic variants heard for "hetero atoms/HETATM".
        bool heteroVariant = Regex.IsMatch(q,
            @"\b(?:hitro|hittro|hittiro|hetro|htero|hetra|heteroatom|heteroatoms|hetatm)\b",
            RegexOptions.IgnoreCase);
        bool rowVariant = Regex.IsMatch(q,
            @"\b(?:row\s+atoms?|at\s+them|hit\s+the\s+row\s+atoms?)\b",
            RegexOptions.IgnoreCase);

        // In the active Protein Viewer these variants are unambiguous structure-edit
        // requests. Accept common Whisper verb substitutions too.
        if ((heteroVariant || rowVariant) &&
            Regex.IsMatch(q, @"\b(?:delete|remove|relate|build|clear)\b", RegexOptions.IgnoreCase))
            return "delete all hetero atoms";

        q = Regex.Replace(q,
            @"\b(?:hitro|hittro|hittiro|hetro|htero|hetra|heteroatom|heteroatoms|hetatm)\b",
            "hetero atoms", RegexOptions.IgnoreCase);
        q = Regex.Replace(q, @"\b(?:row\s+atoms?|at\s+them)\b", "hetero atoms", RegexOptions.IgnoreCase);

        if (Regex.IsMatch(q, @"^(?:delete|remove)\s+(?:all\s+)?hetero\s+atoms?$", RegexOptions.IgnoreCase))
            return "delete all hetero atoms";
        if (Regex.IsMatch(q, @"^(?:delete|remove)\s+(?:all\s+)?hetatm$", RegexOptions.IgnoreCase))
            return "delete all hetero atoms";
        if (Regex.IsMatch(q, @"^(?:remove|delete)\s+all\s+(?:water|waters)$", RegexOptions.IgnoreCase))
            return "remove all water";
        if (Regex.IsMatch(q, @"^(?:restore|bring back)\s+(?:all|everything)$", RegexOptions.IgnoreCase))
            return "restore all";
        if (Regex.IsMatch(q, @"^(?:restore|bring back)\s+(?:water|waters)$", RegexOptions.IgnoreCase))
            return "restore water";

        return q;
    }

    static bool IsViewerContextCommand(string text)
    {
        if (IsUniversalExplanation(text)) return true;
        string q = NormalizeToolSpeechCommand(text).ToLowerInvariant();
        // Once the Protein Viewer is open, viewer actions are self-contextual.
        // The user should not have to repeat the word "viewer" on every command.
        if (Regex.IsMatch(q, @"^(?:zoom|zoom in|zoom out|zoom continuously|zoom in continuously|zoom out continuously|move(?: viewer)? (?:up|down|left|right)(?: continuously)?|pan (?:up|down|left|right)|rotate(?: (?:up|down|left|right))?(?: continuously)?|fit|reset view|focus ligand|stop|stop moving|stop viewer motion|stop rotating|stop zooming|close viewer|viewer close|viewer off|(?:delete|remove) (?:all )?(?:hetero atoms?|hetatm)|remove all water|restore all|restore water|restore chain [A-Za-z0-9]|delete chain [A-Za-z0-9])$", RegexOptions.IgnoreCase))
            return true;
        return IsContextCommand(q, "Protein Viewer");
    }

    static bool IsPhytochemicalResearchRequest(string text) => Regex.IsMatch(text,
        @"(?:\b(?:search|find|show|list|give(?:\s+me)?|tell(?:\s+me)?|research|investigate|look\s+up|lookup)\b.*\b(?:diabetic|diabetes|condition|disease|phytochemical|plant|plants)\b|\b(?:tell\s+me\s+about|what\s+are|which|describe)\b.*\b(?:medicinal\s+plants?|plants?)\b.*\b(?:diabetic|diabetes|condition|disease|phytochemical|plants?)\b|\b(?:diabetic|diabetes|condition|disease)\b.*\b(?:medicinal\s+plants?|plants?|phytochemicals?)\b|\b(?:plant[- ]phytochemical|phytochemical[- ]plant)\s+(?:relationships?|associations?)\b)",
        RegexOptions.IgnoreCase);

    bool TryGetPhytochemicalSelection(string text, out string? plant)
    {
        plant = null;
        if (lastPhytochemicalResearch.Count == 0) return false;
        string q = Regex.Replace(text ?? string.Empty, @"[.!?]+$", "").Trim();
        Match m = Regex.Match(q, @"^(?:select|choose|pick|take|use)(?:\s+(?:option|number|item|plant))?\s*(\d+)\s*$", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int n) && lastPhytochemicalResearch.TryGetValue(n, out string? found)) { plant = found; return true; }
        Match byName = Regex.Match(q, @"^(?:select|choose|pick|take|use)\s+(?:the\s+)?(?:plant\s+)?(.+?)\s*$", RegexOptions.IgnoreCase);
        if (byName.Success)
        {
            string candidate = CleanSelectionName(byName.Groups[1].Value);
            foreach (string value in lastPhytochemicalResearch.Values)
                if (string.Equals(CleanSelectionName(value), candidate, StringComparison.OrdinalIgnoreCase)) { plant = value; return true; }
        }
        return false;
    }

    static string CleanSelectionName(string value)
    {
        string s = Regex.Replace(value ?? string.Empty, @"[\*_`]+", "");
        s = Regex.Replace(s, @"\s+", " ").Trim().Trim('.', ':', '-', '—');
        return s;
    }

    void RememberPhytochemicalResults(string answer)
    {
        lastPhytochemicalResearch.Clear();
        foreach (Match m in Regex.Matches(answer ?? "", @"(?m)^\s*(\d+)\.\s*(?:\*\*)?(.+?)(?:\*\*)?\s*$"))
        {
            if (!int.TryParse(m.Groups[1].Value, out int n)) continue;
            string value = CleanSelectionName(m.Groups[2].Value);
            int dash = value.IndexOf('—');
            if (dash < 0) dash = value.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) value = value[..dash].Trim();
            if (!string.IsNullOrWhiteSpace(value)) lastPhytochemicalResearch[n] = value;
        }
    }

    bool IsApplicationKnowledgeQuestion(string text)
    {
        string catalog = getUiCatalog?.Invoke() ?? "";
        return JarvisAgentBrain.LooksLikeApplicationKnowledge(text, catalog);
    }

    static string ApiKeyFingerprint(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key ?? ""));
        return Convert.ToHexString(hash);
    }

    static bool IsGeminiKeyVerified(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return string.Equals(Environment.GetEnvironmentVariable("JARVIS_GEMINI_KEY_VERIFIED_SHA256"), ApiKeyFingerprint(key), StringComparison.OrdinalIgnoreCase);
    }

    static void SetGeminiKeyVerified(string key, bool verified)
    {
        string? value = verified && !string.IsNullOrWhiteSpace(key) ? ApiKeyFingerprint(key) : null;
        Environment.SetEnvironmentVariable("JARVIS_GEMINI_KEY_VERIFIED_SHA256", value, EnvironmentVariableTarget.User);
        Environment.SetEnvironmentVariable("JARVIS_GEMINI_KEY_VERIFIED_SHA256", value, EnvironmentVariableTarget.Process);
    }

    static async Task<(bool Ok, string Detail)> ValidateGeminiApiKeyAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return (false, "No Gemini API key was entered.");
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.Add("x-goog-api-key", key.Trim());
            using var response = await client.GetAsync("https://generativelanguage.googleapis.com/v1beta/models?pageSize=1");
            if (response.IsSuccessStatusCode) return (true, "Gemini API key authenticated successfully.");
            if ((int)response.StatusCode is 400 or 401 or 403) return (false, "Google Gemini rejected this API key.");
            return (false, $"Gemini key check returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            return (false, "Gemini key could not be verified because the network check failed: " + ex.Message);
        }
    }

    void ShowApiUseDialog()
    {
        using var dialog = new Form
        {
            Text = "JARVIS — GEMINI API USE",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(540, 350),
            MinimumSize = new Size(520, 330),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = popup.BackColor,
            ForeColor = currentText,
            Font = new Font("Segoe UI", 9F),
            ShowInTaskbar = false
        };

        var heading = new Label { Text = "JARVIS — GOOGLE GEMINI", Location = new Point(20, 16), AutoSize = true, Font = new Font("Segoe UI Semibold", 14F, FontStyle.Bold), ForeColor = currentText };
        var info = new Label
        {
            Text = "Gemini is the only cloud AI provider used by this ELB DockTool build. Tool Task and supported live database routes do not require a Gemini key.",
            Location = new Point(20, 48), Size = new Size(490, 46), ForeColor = currentText
        };
        string gem = Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY") ?? "";
        var gemLabel = new Label { Text = "Gemini API key", Location = new Point(20, 112), AutoSize = true };
        var gemKey = new TextBox
        {
            Location = new Point(150, 108), Size = new Size(340, 28), UseSystemPasswordChar = true,
            PlaceholderText = string.IsNullOrWhiteSpace(gem) ? "Paste Google AI Studio key" : "Configured — leave blank to keep"
        };
        var status = new Label
        {
            Location = new Point(20, 154), Size = new Size(470, 70), ForeColor = currentText,
            Text = "Gemini: " + (IsGeminiKeyVerified(gem) ? "CONFIGURED" : "NOT CONFIGURED") + "\nOnly a successfully authenticated key is marked CONFIGURED."
        };
        var save = new Button { Text = "SAVE & USE", Location = new Point(20, 250), Size = new Size(120, 36), BackColor = currentAccent, ForeColor = Color.Black, FlatStyle = FlatStyle.Flat };
        var check = new Button { Text = "CHECK KEY", Location = new Point(150, 250), Size = new Size(110, 36), BackColor = currentPanel2, ForeColor = currentText, FlatStyle = FlatStyle.Flat };
        var clear = new Button { Text = "CLEAR KEY", Location = new Point(270, 250), Size = new Size(100, 36), BackColor = currentPanel2, ForeColor = currentText, FlatStyle = FlatStyle.Flat };
        var close = new Button { Text = "CLOSE", Location = new Point(390, 250), Size = new Size(100, 36), BackColor = currentPanel2, ForeColor = currentText, FlatStyle = FlatStyle.Flat };

        save.Click += async (_, _) =>
        {
            save.Enabled = false;
            try
            {
                string newGem = string.IsNullOrWhiteSpace(gemKey.Text) ? gem : gemKey.Text.Trim();
                if (string.IsNullOrWhiteSpace(newGem))
                {
                    status.Text = "Gemini: NOT CONFIGURED\nEnter a Gemini API key first.";
                    return;
                }
                if (!string.IsNullOrWhiteSpace(gemKey.Text))
                {
                    var validation = await ValidateGeminiApiKeyAsync(newGem);
                    if (!validation.Ok) { status.Text = "Gemini: INVALID / NOT CONFIGURED\n" + validation.Detail; return; }
                    Environment.SetEnvironmentVariable("GEMINI_API_KEY", newGem, EnvironmentVariableTarget.User);
                    Environment.SetEnvironmentVariable("GEMINI_API_KEY", newGem, EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("GOOGLE_API_KEY", null, EnvironmentVariableTarget.User);
                    Environment.SetEnvironmentVariable("GOOGLE_API_KEY", null, EnvironmentVariableTarget.Process);
                    gem = newGem;
                    SetGeminiKeyVerified(gem, true);
                }
                Environment.SetEnvironmentVariable("JARVIS_AI_PROVIDER", "gemini", EnvironmentVariableTarget.User);
                Environment.SetEnvironmentVariable("JARVIS_AI_PROVIDER", "gemini", EnvironmentVariableTarget.Process);
                // Remove any legacy OpenAI credentials from previous builds; this build never reads or uses them.
                Environment.SetEnvironmentVariable("OPENAI_API_KEY", null, EnvironmentVariableTarget.User);
                Environment.SetEnvironmentVariable("OPENAI_API_KEY", null, EnvironmentVariableTarget.Process);
                Environment.SetEnvironmentVariable("JARVIS_OPENAI_KEY_VERIFIED_SHA256", null, EnvironmentVariableTarget.User);
                Environment.SetEnvironmentVariable("JARVIS_OPENAI_KEY_VERIFIED_SHA256", null, EnvironmentVariableTarget.Process);
                gemKey.Clear();
                status.Text = "Provider: GEMINI\nGemini: " + (IsGeminiKeyVerified(gem) ? "CONFIGURED" : "NOT CONFIGURED");
            }
            catch (Exception ex) { status.Text = "Could not save Gemini settings: " + ex.Message; }
            finally { save.Enabled = true; }
        };

        check.Click += async (_, _) =>
        {
            check.Enabled = false;
            try
            {
                string candidate = string.IsNullOrWhiteSpace(gemKey.Text) ? gem : gemKey.Text.Trim();
                var validation = await ValidateGeminiApiKeyAsync(candidate);
                if (validation.Ok) SetGeminiKeyVerified(candidate, true);
                else SetGeminiKeyVerified(candidate, false);
                status.Text = "Gemini: " + (validation.Ok ? "CONFIGURED" : "INVALID / NOT CONFIGURED") + "\n" + validation.Detail;
            }
            finally { check.Enabled = true; }
        };

        clear.Click += (_, _) =>
        {
            foreach (string key in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY", "JARVIS_GEMINI_KEY_VERIFIED_SHA256", "JARVIS_AI_PROVIDER", "OPENAI_API_KEY", "JARVIS_OPENAI_KEY_VERIFIED_SHA256" })
            {
                Environment.SetEnvironmentVariable(key, null, EnvironmentVariableTarget.User);
                Environment.SetEnvironmentVariable(key, null, EnvironmentVariableTarget.Process);
            }
            gem = "";
            gemKey.Clear();
            status.Text = "Gemini: NOT CONFIGURED\nGemini key and legacy provider credentials were cleared.";
        };
        close.Click += (_, _) => dialog.Close();
        dialog.Controls.AddRange(new Control[] { heading, info, gemLabel, gemKey, status, save, check, clear, close });
        dialog.AcceptButton = save;
        dialog.CancelButton = close;
        dialog.ShowDialog(popup);
    }

    void ShowApiSetupDialog() => ShowApiUseDialog();
    void ShowGuideDialog()
    {
        if (disposed) return;
        if (mode == JarvisMode.None)
        {
            MessageBox.Show(owner, "Select NORMAL TASK or TOOL TASK first, then click GUIDE.", "JARVIS GUIDE", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string content;
        string guideFile = mode == JarvisMode.NormalResearch
            ? "JARVIS_NORMAL_TASK_GUIDE.txt"
            : "JARVIS_TOOL_TASK_GUIDE.txt";
        try
        {
            string guidePath = Path.Combine(AppContext.BaseDirectory, guideFile);
            content = File.Exists(guidePath) ? File.ReadAllText(guidePath) : BuildEmbeddedGuideFallback();
        }
        catch { content = BuildEmbeddedGuideFallback(); }

        using var guide = new Form
        {
            Text = mode == JarvisMode.NormalResearch ? "JARVIS GUIDE — NORMAL TASK" : "JARVIS GUIDE — TOOL TASK",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(820, 720),
            MinimumSize = new Size(680, 580),
            BackColor = PanelBgDefault,
            ForeColor = TextDefault,
            Font = new Font("Segoe UI", 9.5F),
            ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.SizableToolWindow
        };
        var box = new RichTextBox
        {
            Dock = DockStyle.Fill,
            BackColor = Panel2Default,
            ForeColor = TextDefault,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9F),
            ReadOnly = true,
            WordWrap = true,
            DetectUrls = true,
            Text = content
        };
        var close = new Button
        { Text = "CLOSE", Dock = DockStyle.Bottom, Height = 42, BackColor = AccentDefault,
          ForeColor = Color.Black, FlatStyle = FlatStyle.Flat };
        close.FlatAppearance.BorderSize = 0;
        close.Click += (_, _) => guide.Close();
        guide.Controls.Add(box);
        guide.Controls.Add(close);
        guide.ShowDialog(owner);
    }

    static string BuildEmbeddedGuideFallback() =>
        "JARVIS is the standalone AI assistant for ELB-DockTool. Optional local Whisper voice input is available from the VOICE button. " +
        "Use NORMAL TASK for research and TOOL TASK for application control. Locked sections accept only their own commands, " +
        "the exact unlock phrase, and What-is explanations.";

    bool TryNormalizeLocalToggle(string target, out string canonical)
    {
        string q = Regex.Replace(target ?? "", @"[^a-z0-9]+", " ").Trim().ToLowerInvariant();

        if (q.Contains("lipinski") && (q.Contains("filter") || q == "lipinski")) { canonical = "lipinski filter"; return true; }
        if (q.Contains("ghose") && (q.Contains("filter") || q == "ghose")) { canonical = "ghose filter"; return true; }
        if (q.Contains("veber") && (q.Contains("filter") || q == "veber")) { canonical = "veber filter"; return true; }
        if (q.Contains("egan") && (q.Contains("filter") || q == "egan")) { canonical = "egan filter"; return true; }
        if (q.Contains("gsk") && (q.Contains("filter") || q == "gsk")) { canonical = "gsk filter"; return true; }
        if (q.Contains("pfizer") && (q.Contains("filter") || q == "pfizer")) { canonical = "pfizer filter"; return true; }

        if (q.Contains("gasteiger")) { canonical = "energy gasteiger charges"; return true; }
        if ((q.Contains("generate") && q.Contains("3d")) || q == "3d") { canonical = "energy generate 3d"; return true; }
        if (q.Contains("auto") && q.Contains("convert") && q.Contains("pdbqt")) { canonical = "energy auto convert minimized pdbqt"; return true; }
        if (q.Contains("smiles") && q.Contains("energy") && q.Contains("minimiz")) { canonical = "smiles energy minimization"; return true; }
        if (q.Contains("add hydrogens")) { canonical = "energy add hydrogens"; return true; }

        canonical = "";
        return false;
    }

    async Task<string> ExecuteLocalAsync(string raw)
    {
        string text = Regex.Replace(raw.Trim(), @"^\s*jarvis[,:]?\s*", "", RegexOptions.IgnoreCase);
        text = NormalizeKnownPdbVoiceCommand(text);
        string lower = text.ToLowerInvariant();

        // Never interpret a download request for the Phytochemical Library as a
        // navigation request. If the user actually wants the library, they should
        // say "open phytochemical library". A download command must not silently
        // open a page or be reported as completed.
        if (Regex.IsMatch(text, @"(?i)^\s*(?:download|get|fetch|load)\b.*\bphytochemical\s+library\b"))
            return "I heard a request to download the Phytochemical Library, but that is not a supported download command. I did not open the library or download anything.";

        // A protein/PDB download without a verified identifier is never sent to
        // navigation or the AI planner. Ask instead of guessing or claiming success.
        if (Regex.IsMatch(text, @"(?i)^\s*(?:download|get|fetch|load)\b.*\b(?:pdb|protein|structure|receptor)\b") &&
            ExtractPdbId(text) == null)
            return "I heard a protein/PDB download request, but I could not identify a valid four-character PDB ID. No download was started.";

        // Dependency installation/help is a deterministic Tool Task. It is handled
        // here before generic application commands so JARVIS never invents a UI
        // operation for an installation question.
        if (JarvisAgentBrain.LooksLikeDependencyInstallationTask(text))
            return BuildDependencyInstallationAnswer(text);

        if (lower.Contains("close the tool") || lower.Contains("close tool") || lower.Contains("close the app") ||
            lower.Contains("close app") || lower.Contains("close elb") || lower.Contains("close elb dock") ||
            lower.Contains("close elb docktool") || lower.Contains("close the elb") || lower.Contains("close the window") ||
            lower.Contains("close window") || lower.Contains("close windows") || lower.Contains("close all windows") ||
            lower.Contains("close all the windows") || lower.Contains("exit the tool") || lower.Contains("exit elb") ||
            lower.Contains("exit elb docktool") || lower.Contains("quit the tool") || lower.Contains("quit app") ||
            lower.Contains("quit elb") || lower.Contains("shut down the tool") || lower.Contains("shut down elb") ||
            lower.Contains("close completely") || lower.Contains("completely close") ||
            lower == "exit" || lower == "quit")
        {
            try { owner.BeginInvoke(new Action(() => (owner as MainForm)?.ShutdownApplicationNow())); } catch { }
            return "Closing ELB DockTool completely.";
        }
        if (lower.Contains("close jarvis") || lower.Contains("hide jarvis") || lower.Contains("close ai panel") || lower.Contains("hide ai panel"))
        { popup.Hide(); return "I closed the JARVIS panel."; }
        if (lower.Contains("close the viewer") || lower.Contains("close viewer") || lower.Contains("close protein viewer") || lower.Contains("close protein inspection"))
            return await viewerCommand("close_viewer");

        var chainMatch = Regex.Match(text, @"(?i)\b(?:remove|hide|delete)\s+(?:chain|same)\s+([A-Za-z0-9])\b");
        if (chainMatch.Success)
            return await viewerCommand("remove_chain:" + chainMatch.Groups[1].Value);
        var restoreChain = Regex.Match(text, @"(?i)\b(?:restore|show|bring back)\s+chain\s+([A-Za-z0-9])\b");
        if (restoreChain.Success)
            return await viewerCommand("restore_chain:" + restoreChain.Groups[1].Value);

        if (lower is "help" or "what can you do" or "commands")
            return "I work in two modes: NORMAL / RESEARCH for general/scientific/network questions, and TOOL TASK for ELB-DockTool operations. Switch with `activate normal task` or `activate tool task`. I understand English, Tamil, Tanglish and common spelling mistakes.";

        // Viewer aliases are intentionally strict here. Generic substring matching
        // such as lower.Contains("closer") used to turn ordinary sentences like
        // "look closer at the results" into a zoom command. Active Protein Viewer
        // commands have already been routed deterministically above.
        if (isProteinViewerOpen?.Invoke() == true)
        {
            if (Regex.IsMatch(lower, @"^\s*zoom\s+(?:in|out)\s*$", RegexOptions.IgnoreCase))
                return await viewerCommand(lower.Contains("out") ? "zoom_out" : "zoom_in");
            if (Regex.IsMatch(lower, @"^\s*(?:close\s+look|look\s+closer)\s+(?:at\s+)?(?:the\s+)?(?:ligand|binding\s+site)\s*$", RegexOptions.IgnoreCase))
                return await viewerCommand("focus_ligand");
        }

        // SMILES/SMILEY download is an explicit chemistry command. "smiley" is
        // intentionally accepted only here; the general language normalizer does not
        // rewrite it to "smiles", preventing accidental fuzzy substitutions.
        var smilesDownload = Regex.Match(text, @"(?i)^\s*(?:download|get|fetch|save)\s+(?:the\s+)?(?:smiles|smiley|smily|smilie)(?:\s+string)?\s+(?:of|for)\s+(.+?)\s*[.!?]*\s*$");
        if (smilesDownload.Success)
            return await DownloadSmilesArchiveAsync(smilesDownload.Groups[1].Value.Trim());

        var smilesInput = Regex.Match(text, @"(?i)^\s*(?:input|fill|look up)\s+(.+?)\s+(?:smiles|smiley|smily|smilie)\s*$");
        if (smilesInput.Success)
        {
            if (fetchPubChemSmiles == null)
                return "PubChem SMILES lookup is not available in this build.";
            return await fetchPubChemSmiles(smilesInput.Groups[1].Value.Trim());
        }

        // Specific IMPPAT plant search is deterministic and local: put the spoken
        // plant name into the real Plant Search field and execute the real SEARCH PLANT
        // operation. No AI planner/API key is required.
        var plantSearch = Regex.Match(text,
            @"(?i)^\s*(?:search|find|look\s+up)\s+(?:for\s+)?plant\s+(.+?)\s*[.!?]*\s*$");
        if (plantSearch.Success && searchPhytochemicalPlant != null)
            return await searchPhytochemicalPlant(plantSearch.Groups[1].Value.Trim());

        // Deterministic checkbox settings. This is intentionally available in Tool Task
        // without an API. The AI planner is not needed to flip a real WinForms checkbox.
        var toggle = Regex.Match(text, @"(?i)^\s*(?:enable|disable|tick|untick|turn on|turn off|toggle)\s+(.+?)\s*$");
        if (toggle.Success && setControl != null)
        {
            string target = toggle.Groups[1].Value.Trim().TrimEnd('.', '!', '?');
            string normalizedTarget = target.ToLowerInvariant();
            string? controlTarget = null;
            if (TryNormalizeLocalToggle(target, out string localCanonical))
                controlTarget = localCanonical;
            else if (normalizedTarget.Contains("missing heavy atom")) controlTarget = "missing heavy atoms";
            else if (normalizedTarget.Contains("missing residue")) controlTarget = "missing residues";
            else if (normalizedTarget.Contains("nonstandard") && normalizedTarget.Contains("residue")) controlTarget = "replace nonstandard residues";
            else if (normalizedTarget.Contains("missing hydrogen")) controlTarget = "missing hydrogens";
            else if (normalizedTarget.Contains("crystallographic") && normalizedTarget.Contains("water")) controlTarget = "crystallographic water";
            else if (normalizedTarget.Contains("polar hydrogen")) controlTarget = "polar hydrogens";
            else if (normalizedTarget.Contains("bad residue")) controlTarget = "bad residues";
            else if (normalizedTarget == "pdbfixer") controlTarget = "PDBFixer";
            if (controlTarget != null)
            {
                bool on = Regex.IsMatch(text, @"(?i)^\s*(?:enable|tick|turn on)\b") ||
                          Regex.IsMatch(text, @"(?i)\b(?:on)\s*$");
                if (Regex.IsMatch(text, @"(?i)^\s*(?:disable|untick|turn off)\b") || Regex.IsMatch(text, @"(?i)\boff\s*$")) on = false;
                string result = setControl(controlTarget, on ? "on" : "off");
                return result;
            }
        }

        string? id = ExtractPdbId(text);
        if (id == null && Regex.IsMatch(text, @"(?i)\bphykir\b")) id = "5KIR";
        if ((lower.Contains("download") || lower.Contains("get ") || lower.Contains("fetch") || lower.Contains("take ") || lower.Contains("load ")) && id != null)
        {
            string path = await downloadPdb(id);
            loadReceptor(path);
            return $"Done. I downloaded PDB {id} and loaded it into the main receptor workspace.";
        }

        if (lower.Contains("find") && (lower.Contains("structure") || lower.Contains("pdb")) || lower.Contains("good structure") || lower.Contains("best structure"))
        {
            string query = Regex.Replace(text, @"(?i).*?\bfor\s+", "");
            if (string.Equals(query, text, StringComparison.OrdinalIgnoreCase))
                query = Regex.Replace(text, @"(?i).*?(structures?|pdb)\s+(of|for)?\s*", "");
            query = query.Trim(' ', '?', '.');
            if (query.Length == 0) return "Tell me the target, disease, protein, or gene.";
            return await SearchRcsbAsync(query);
        }

        if (lower.Contains("native ligand") || lower.Contains("what ligand") || lower.Contains("bound ligand") || lower.Contains("co crystallized ligand"))
        {
            string? receptor = getCurrentReceptor();
            if (string.IsNullOrWhiteSpace(receptor) || !File.Exists(receptor)) return "No receptor is currently loaded.";
            if (lower.Contains("centroid") || lower.Contains("center") || lower.Contains("centre") || lower.Contains("site") || lower.Contains("where") || lower.Contains("agonist") || lower.Contains("antagonist") || lower.Contains("pharmacology"))
                return await analyzeNativeLigand(receptor);
            return FindLigandsInPdb(receptor);
        }

        if ((lower.Contains("open") || lower.Contains("view") || lower.Contains("show")) && lower.Contains("protein") && lower.Contains("viewer"))
        {
            openViewer();
            return "Opening the current protein viewer.";
        }
        if (lower is "view protein" or "view the protein" or "show protein")
        {
            openViewer();
            return "Opening the current protein viewer.";
        }

        // Grid Settings is a real tool action, not the generic Settings module.
        // Resolve it before the broad page-name matcher so "open grid settings" can
        // never be hijacked by the word "settings".
        if (Regex.IsMatch(lower, @"^\s*(?:open|show|view|launch|go\s+to|enter)\s+(?:the\s+)?grid\s+settings\s*$", RegexOptions.IgnoreCase))
        {
            if (openGridSettings == null) return "Grid Settings is not available in this build.";
            openGridSettings();
            return "Opening Grid Settings.";
        }

        foreach (var page in new[] { "Dashboard", "Molecular Docking", "Binding Site Prediction", "Molecule Converter", "Phytochemical Library", "Results", "Settings" })
        {
            if (lower.Contains(page.ToLowerInvariant()) || (page == "Molecular Docking" && lower.Contains("docking")))
            {
                ShowPageSafe(page);
                return $"Opening {page}.";
            }
        }

        if (lower.Contains("grid") || lower.Contains("move right") || lower.Contains("move left") || lower.Contains("move up") || lower.Contains("move down") || lower.Contains("make the box") || lower.Contains("box bigger") || lower.Contains("box smaller") || lower.Contains("center the box"))
            return ExecuteGrid(text, lower);

        return await viewerCommand("button:" + text);
    }

    static string? ExtractPdbId(string text)
    {
        // Prefer an explicit four-character token. Ignore common English words.
        if (Regex.IsMatch(text ?? "", @"(?i)\bphy\s*kir\b")) return "5KIR";
        var matches = Regex.Matches(text, @"(?<![A-Za-z0-9])([A-Za-z0-9]{4})(?![A-Za-z0-9])");
        foreach (Match m in matches)
        {
            string v = m.Groups[1].Value.ToUpperInvariant();
            if (v is "THIS" or "THAT" or "WITH" or "FROM" or "DOWN" or "OPEN" or "VIEW" or "HELP" or "MAKE" or "MOVE") continue;
            return v;
        }
        return null;
    }

    async Task<string> DownloadSmilesArchiveAsync(string compound)
    {
        var cts = new CancellationTokenSource();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (projectDataWriteGate)
        {
            if (projectDataWritesPaused)
            {
                cts.Dispose();
                return "JARVIS project-data writing is temporarily paused while CLEAR DATA is running. Try again after it finishes.";
            }
            if (projectDataWriteTask is { IsCompleted: false })
            {
                cts.Dispose();
                return "A JARVIS SMILES archive operation is already running.";
            }
            projectDataWriteCts = cts;
            // Publish a waitable task before starting I/O. Window shutdown can therefore
            // cancel and await this write even if it is requested at the same moment.
            projectDataWriteTask = completion.Task;
        }

        try
        {
            string result = await DownloadSmilesArchiveCoreAsync(compound, cts.Token);
            completion.TrySetResult(true);
            return result;
        }
        catch
        {
            // The published task is a completion signal only; callers receive the
            // actual exception from this method, while shutdown can still await it.
            completion.TrySetResult(true);
            throw;
        }
        finally
        {
            lock (projectDataWriteGate)
            {
                if (ReferenceEquals(projectDataWriteTask, completion.Task))
                {
                    projectDataWriteTask = null;
                    projectDataWriteCts = null;
                }
            }
            cts.Dispose();
        }
    }

    async Task<string> DownloadSmilesArchiveCoreAsync(string compound, CancellationToken cancellationToken)
    {
        compound = Regex.Replace((compound ?? "").Trim(), @"[.!?]+$", "").Trim();
        if (string.IsNullOrWhiteSpace(compound)) return "Tell me the compound name.";

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ELB-DockTool-Jarvis/1.4");
        string encoded = Uri.EscapeDataString(compound);
        string url = $"https://pubchem.ncbi.nlm.nih.gov/rest/pug/compound/name/{encoded}/property/CanonicalSMILES,IsomericSMILES,IUPACName/JSON";
        using var response = await client.GetAsync(url, cancellationToken);
        string raw = await response.Content.ReadAsStringAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!response.IsSuccessStatusCode) return $"PubChem could not find '{compound}', so I did not create a SMILES ZIP.";

        using var doc = JsonDocument.Parse(raw);
        var props = doc.RootElement.GetProperty("PropertyTable").GetProperty("Properties")[0];
        string smiles = props.TryGetProperty("SMILES", out var sm) ? sm.GetString() ?? "" :
                        props.TryGetProperty("ConnectivitySMILES", out var cs) ? cs.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(smiles)) return $"PubChem returned no usable SMILES for {compound}.";
        string iupac = props.TryGetProperty("IUPACName", out var iu) ? iu.GetString() ?? compound : compound;

        string safe = Regex.Replace(compound, @"[^A-Za-z0-9._-]+", "_").Trim('_');
        if (string.IsNullOrWhiteSpace(safe)) safe = "compound";
        string folder = Path.Combine(AppServices.BaseDir, "workspace", "jarvis_smiles");
        Directory.CreateDirectory(folder);
        string runFolder = Path.Combine(folder, safe + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(runFolder);
        string txt = Path.Combine(runFolder, safe + "_SMILES.txt");
        await File.WriteAllTextAsync(txt,
            $"Compound: {compound}{Environment.NewLine}IUPAC: {iupac}{Environment.NewLine}SMILES: {smiles}{Environment.NewLine}Source: PubChem{Environment.NewLine}{url}{Environment.NewLine}",
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        string zip = Path.Combine(folder, safe + "_SMILES.zip");
        if (File.Exists(zip)) File.Delete(zip);
        ZipFile.CreateFromDirectory(runFolder, zip, CompressionLevel.Optimal, false);
        cancellationToken.ThrowIfCancellationRequested();
        try { Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true }); } catch { }
        return $"I downloaded the SMILES for {compound} from PubChem and created the ZIP archive: {zip}";
    }

    public async Task PauseAndCancelProjectDataWritesAsync()
    {
        Task? task;
        lock (projectDataWriteGate)
        {
            projectDataWritesPaused = true;
            try { projectDataWriteCts?.Cancel(); } catch { }
            task = projectDataWriteTask;
        }
        if (task != null)
        {
            try { await task; }
            catch (OperationCanceledException) { }
            catch { /* A failed JARVIS task must not block cleanup of unrelated data. */ }
        }
    }

    public void ResumeProjectDataWrites()
    {
        lock (projectDataWriteGate)
            projectDataWritesPaused = false;
    }

    string ExecuteGrid(string text, string lower)
    {
        if (lower.Contains("current") || lower.Contains("show") || lower.Contains("what are"))
            return getGridState();

        var nums = Regex.Matches(text, @"[-+]?\d+(?:\.\d+)?")
            .Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture))
            .ToList();

        if (lower.Contains("box") || lower.Contains("size") || lower.Contains("bigger") || lower.Contains("smaller"))
        {
            if (nums.Count >= 3)
            {
                changeGridSize(nums[0], nums[1], nums[2], false);
                return $"Grid box set to {nums[0]:0.##} by {nums[1]:0.##} by {nums[2]:0.##} angstroms.";
            }

            if (nums.Count == 1)
            {
                double d = Math.Abs(nums[0]);
                changeGridSize(d, d, d, true);
                return $"Grid box changed by {d:0.##} angstroms on all three axes.";
            }

            if (lower.Contains("bigger"))
            {
                changeGridSize(5, 5, 5, true);
                return "Grid box enlarged by 5 angstroms on each axis.";
            }

            if (lower.Contains("smaller"))
            {
                changeGridSize(-5, -5, -5, true);
                return "Grid box reduced by 5 angstroms on each axis.";
            }
        }

        if ((lower.Contains("center") || lower.Contains("centre")) && nums.Count >= 3)
        {
            changeGridCenter(nums[0], nums[1], nums[2], false);
            return $"Grid center set to X {nums[0]:0.##}, Y {nums[1]:0.##}, Z {nums[2]:0.##}.";
        }

        double delta = nums.Count > 0 ? nums[0] : 1;
        if (lower.Contains("right") || lower.Contains("left") || lower.Contains("up") ||
            lower.Contains("down") || lower.Contains("forward") || lower.Contains("back"))
        {
            double dx = 0, dy = 0, dz = 0;
            if (lower.Contains("right")) dx = Math.Abs(delta);
            if (lower.Contains("left")) dx = -Math.Abs(delta);
            if (lower.Contains("up")) dy = Math.Abs(delta);
            if (lower.Contains("down")) dy = -Math.Abs(delta);
            if (lower.Contains("forward")) dz = Math.Abs(delta);
            if (lower.Contains("back")) dz = -Math.Abs(delta);

            changeGridCenter(dx, dy, dz, true);
            return $"Grid moved by X {dx:0.##}, Y {dy:0.##}, Z {dz:0.##} angstroms.";
        }

        return "For grid control say: move right 3, move left 2, center 10 12 -4, make the box 25 25 25, make the box bigger, or show grid coordinates.";
    }

    async Task<string> SearchRcsbAsync(string query)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ELB-DockTool-Jarvis/1.1");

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
        var ids = doc.RootElement.GetProperty("result_set")
            .EnumerateArray()
            .Select(x => x.GetProperty("identifier").GetString() ?? "")
            .Where(x => x.Length == 4)
            .Take(6)
            .ToList();

        if (ids.Count == 0)
            return $"I could not find RCSB structures for {query}.";

        var results = new List<(string pdb, double? resolution, string title)>();
        foreach (string pdb in ids)
        {
            try
            {
                using var e = await client.GetAsync($"https://data.rcsb.org/rest/v1/core/entry/{pdb}");
                e.EnsureSuccessStatusCode();
                using var ed = JsonDocument.Parse(await e.Content.ReadAsStringAsync());

                double? resolution = null;
                if (ed.RootElement.TryGetProperty("rcsb_entry_info", out var info) &&
                    info.TryGetProperty("resolution_combined", out var rr) &&
                    rr.ValueKind == JsonValueKind.Array &&
                    rr.GetArrayLength() > 0)
                    resolution = rr[0].GetDouble();

                string title = "structure";
                if (ed.RootElement.TryGetProperty("struct", out var st) &&
                    st.TryGetProperty("title", out var tt))
                    title = tt.GetString() ?? title;

                results.Add((pdb, resolution, title));
            }
            catch { results.Add((pdb, null, "metadata unavailable")); }
        }
        results = results.OrderBy(x => x.resolution ?? double.MaxValue).ToList();
        string formatted = string.Join("; ", results.Select(x => $"{x.pdb} — {(x.resolution.HasValue ? x.resolution.Value.ToString("0.0", CultureInfo.InvariantCulture) + " angstrom" : "resolution unavailable")} — {x.title}"));
        string recommendation = results.FirstOrDefault().pdb ?? "";
        return $"I found {results.Count} candidate RCSB structures for {query}. My first recommendation is {recommendation} because it has the best reported resolution among these candidates. " + formatted + ". Tell me which PDB ID you want me to download.";
    }

    static string FindLigandsInPdb(string path)
    {
        var groups = File.ReadLines(path)
            .Where(l => l.StartsWith("HETATM", StringComparison.Ordinal))
            .Select(l => new
            {
                Code = l.Length >= 20 ? l.Substring(17, 3).Trim() : "",
                Chain = l.Length >= 22 ? l.Substring(21, 1).Trim() : "",
                Res = l.Length >= 26 ? l.Substring(22, 4).Trim() : ""
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Code) &&
                        x.Code is not "HOH" and not "WAT" and not "DOD")
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(8)
            .Select(g => $"{g.Key} ({g.Count()} atoms)")
            .ToList();

        return groups.Count == 0
            ? "I found no obvious non-water HETATM ligand in the current PDB. The structure may be apo or may represent ligands differently."
            : "The structure contains these bound non-water components: " +
              string.Join(", ", groups) +
              ". I treat these as bound-ligand candidates; I will not call an arbitrary HETATM the native ligand without structural evidence.";
    }

    static string BuildDependencyInstallationAnswer(string text)
    {
        string lower = text.ToLowerInvariant();

        bool wantsOpenBabel = Regex.IsMatch(lower, @"\b(?:open\s*babel|obabel)\b", RegexOptions.IgnoreCase);
        bool wantsPdbFixer = Regex.IsMatch(lower, @"\b(?:pdbfixer|pdb fixer|openmm)\b", RegexOptions.IgnoreCase);
        bool wantsMeeko = Regex.IsMatch(lower, @"\b(?:meeko|mk_prepare_receptor)\b", RegexOptions.IgnoreCase);
        bool wantsPython = Regex.IsMatch(lower, @"\bpython(?:\s+3(?:\.\d+)?)?\b", RegexOptions.IgnoreCase);

        if (wantsOpenBabel && !wantsPdbFixer && !wantsMeeko)
        {
            return "INSTALL OPEN BABEL\n" +
                   "------------------\n" +
                   "Official Open Babel installation page:\n\n" +
                   "https://openbabel.org/docs/Installation/install.html\n\n" +
                   "For Windows, use the official Open Babel binary installer (64-bit preferred).\n" +
                   "After installation, verify in a NEW Command Prompt:\n\n" +
                   "    obabel -V";
        }

        if (wantsPdbFixer)
        {
            return "INSTALL PDBFIXER + OPENMM\n" +
                   "--------------------------\n" +
                   "Recommended command (use the detected interpreter):\n\n" +
                   "    \"python\" -m pip install pdbfixer openmm\n\n" +
                   "Verify without requiring pdbfixer.exe on PATH:\n\n" +
                   "    \"python\" -c \"import pdbfixer, openmm; print('PDBFixer installed'); print(openmm.version.version)\"";
        }

        if (wantsMeeko)
        {
            return "2. INSTALL PYTHON IF NECESSARY\n" +
                   "------------------------------\n" +
                   "Download Python from the official Python website:\n\n" +
                   "https://www.python.org/downloads/windows/\n\n" +
                   "Install Python 3.14 (64-bit).\n\n" +
                   "During installation, enable:\n" +
                   "    [x] Add python.exe to PATH\n\n" +
                   "Then open a NEW Command Prompt and verify:\n\n" +
                   "    py -3.14 --version\n\n" +
                   "3. UPGRADE PIP\n" +
                   "-------------\n" +
                   "Run:\n\n" +
                   "    py -3.14 -m pip install --upgrade pip\n\n" +
                   "Test:\n\n" +
                   "    py -3.14 -m pip --version\n\n" +
                   "4. INSTALL AND TEST REQUIRED PACKAGES\n" +
                   "--------------------------------------\n" +
                   "Install and test each package one at a time.\n\n" +
                   "NumPy:\n" +
                   "    py -3.14 -m pip install numpy\n" +
                   "    Test: py -3.14 -c \"import numpy; print(numpy.__version__)\"\n\n" +
                   "SciPy:\n" +
                   "    py -3.14 -m pip install scipy\n" +
                   "    Test: py -3.14 -c \"import scipy; print(scipy.__version__)\"\n\n" +
                   "RDKit:\n" +
                   "    py -3.14 -m pip install rdkit\n" +
                   "    Test: py -3.14 -c \"import rdkit; print(rdkit.__version__)\"\n\n" +
                   "Gemmi:\n" +
                   "    py -3.14 -m pip install gemmi\n" +
                   "    Test: py -3.14 -c \"import gemmi; print(gemmi.__version__)\"\n\n" +
                   "TQDM:\n" +
                   "    py -3.14 -m pip install tqdm\n" +
                   "    Test: py -3.14 -c \"import tqdm; print(tqdm.__version__)\"\n\n" +
                   "5. INSTALL AND TEST MEEKO\n" +
                   "-------------------------\n" +
                   "Install Meeko:\n\n" +
                   "    py -3.14 -m pip install meeko\n\n" +
                   "Test the Python package:\n\n" +
                   "    py -3.14 -c \"import meeko; print(meeko.__version__)\"\n\n" +
                   "6. VERIFY THE MEEKO RECEPTOR CLI\n" +
                   "--------------------------------\n" +
                   "Run:\n\n" +
                   "    py -3.14 -m meeko.cli.mk_prepare_receptor --help";
        }

        if (wantsPython)
        {
            return "INSTALL / VERIFY PYTHON\n" +
                   "-----------------------\n" +
                   "Official Windows downloads:\n\n" +
                   "https://www.python.org/downloads/windows/\n\n" +
                   "For ELB-DockTool, use Python 3.14 (64-bit). Enable:\n" +
                   "    [x] Add python.exe to PATH\n\n" +
                   "Verify in a NEW Command Prompt:\n\n" +
                   "    py -3.14 --version";
        }

        if (Regex.IsMatch(lower, @"\b(?:rdkit|numpy|scipy|gemmi|tqdm)\b", RegexOptions.IgnoreCase))
        {
            string package = Regex.Match(lower, @"\b(rdkit|numpy|scipy|gemmi|tqdm)\b", RegexOptions.IgnoreCase).Groups[1].Value;
            string test = package switch
            {
                "rdkit" => "import rdkit; print(rdkit.__version__)",
                "numpy" => "import numpy; print(numpy.__version__)",
                "scipy" => "import scipy; print(scipy.__version__)",
                "gemmi" => "import gemmi; print(gemmi.__version__)",
                "tqdm" => "import tqdm; print(tqdm.__version__)",
                _ => ""
            };
            return $"INSTALL / VERIFY {package.ToUpperInvariant()}\n\n    py -3.14 -m pip install {package}\n\nVerify:\n\n    py -3.14 -c \"{test}\"";
        }

        return "Dependency installation is a Tool Task. Tell me the dependency, for example: Meeko, Open Babel, PDBFixer, OpenMM, Python, RDKit, NumPy, SciPy, Gemmi, TQDM,.";
    }

    void UpdateUiState(string text, Color color)
    {
        if (disposed) return;
        if (owner.InvokeRequired)
        {
            try { owner.BeginInvoke(new Action(() => UpdateUiState(text, color))); } catch { }
            return;
        }

        try
        {
            if (!state.IsDisposed)
            {
                state.Text = text;
                state.ForeColor = color;
            }
        }
        catch { }
    }

    public void ClosePanelOnly()
    {
        if (disposed) return;
        try { popup.Hide(); } catch { }
    }

    public void ShutdownForOwner()
    {
        if (disposed) return;
        closingOwner = true;
        DisableAssistant();
        try { overlayKeepOnTopTimer.Stop(); } catch { }
        try { popup.Hide(); } catch { }
    }

    void AddUserMessage(string text)
    {
        if (transcript.IsDisposed) return;
        if (transcript.InvokeRequired)
        {
            try { transcript.BeginInvoke(new Action(() => AddUserMessage(text))); } catch { }
            return;
        }

        transcript.SelectionStart = transcript.TextLength;
        transcript.SelectionLength = 0;
        transcript.SelectionColor = currentText;
        transcript.AppendText("You: " + text + Environment.NewLine);
        transcript.ScrollToCaret();
    }

    void AddJarvisMessage(string text)
    {
        if (transcript.IsDisposed) return;
        if (transcript.InvokeRequired)
        {
            try { transcript.BeginInvoke(new Action(() => AddJarvisMessage(text))); } catch { }
            return;
        }

        transcript.SelectionStart = transcript.TextLength;
        transcript.SelectionLength = 0;
        transcript.SelectionColor = currentText;
        transcript.AppendText("Jarvis: " + text + Environment.NewLine + Environment.NewLine);
        transcript.ScrollToCaret();
    }

    static string BuildDefaultNormalAnswer(string question)
    {
        string q = Regex.Replace(question ?? "", @"\\s+", " ").Trim();
        string lower = q.ToLowerInvariant();
        if (Regex.IsMatch(lower, @"\\b(?:why|how|what|which|where|when|who|can|could|would|should|explain|tell me|describe|compare)\\b"))
            return "I do not have a verified local answer for that request yet. I do not want to guess or invent a fact. Please rephrase it with more context, or configure a verified API key if you want broader open-ended Normal Task answers.";
        return "I do not have a verified local answer for that request yet. I do not want to guess or invent a fact. Please rephrase it with more context, or configure a verified API key for broader open-ended answers.";
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        closingOwner = true;
        enabled = false;
        try { lock (projectDataWriteGate) projectDataWriteCts?.Cancel(); } catch { }

        // Never block the WinForms UI thread on the Whisper/native voice worker.
        try { voiceWaveform.Stop(); } catch { }
        try { overlayKeepOnTopTimer.Stop(); overlayKeepOnTopTimer.Dispose(); } catch { }
        try { _ = Task.Run(() => { try { voiceService.Dispose(); } catch { } }); } catch { }
        try { researchService.Dispose(); } catch { }
        try { voiceModeMenu.Dispose(); } catch { }
        try { popup.Dispose(); } catch { }
    }


}


/// <summary>
/// Lightweight animated microphone/speech waveform used only as a visual activity
/// indicator. It does not perform audio processing and never replaces Whisper.
/// </summary>
public sealed class VoiceWaveformControl : Control
{
    readonly System.Windows.Forms.Timer timer = new() { Interval = 55 };
    double level;
    double phase;
    bool running;

    public VoiceWaveformControl()
    {
        // This is a painted WinForms control. Use an opaque background so the
        // BackColor setter never receives Color.Transparent on classic WinForms.
        SetStyle(ControlStyles.SupportsTransparentBackColor, false);
        DoubleBuffered = true;
        ResizeRedraw = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        ForeColor = Color.FromArgb(183, 122, 255);
        timer.Tick += (_, _) =>
        {
            phase += 0.34;
            if (running) level = Math.Max(level * 0.88, 0.05);
            else level *= 0.72;
            Invalidate();
        };
    }

    public void Start()
    {
        if (InvokeRequired) { try { BeginInvoke(new Action(Start)); } catch { } return; }
        running = true;
        timer.Start();
        Invalidate();
    }

    public void Stop()
    {
        if (InvokeRequired) { try { BeginInvoke(new Action(Stop)); } catch { } return; }
        running = false;
        timer.Stop();
        level = 0;
        Invalidate();
    }

    public void SetLevel(double value)
    {
        value = Math.Max(0, Math.Min(1, value));
        if (InvokeRequired) { try { BeginInvoke(new Action(() => SetLevel(value))); } catch { } return; }
        level = Math.Max(level, value);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int bars = Math.Max(12, Width / 13);
        float center = Height / 2f;
        float spacing = Width / (float)(bars + 1);
        using var brush = new SolidBrush(ForeColor);
        for (int i = 0; i < bars; i++)
        {
            double envelope = 0.28 + 0.72 * Math.Abs(Math.Sin(phase + i * 0.55));
            double h = Math.Max(2.0, (Height * 0.72) * envelope * Math.Max(0.18, level));
            float x = spacing * (i + 1);
            e.Graphics.FillRoundedRectangle(brush, x - 2.2f, center - (float)h / 2f, 4.4f, (float)h, 2.2f);
        }
    }
}

internal static class GraphicsExtensions
{
    public static void FillRoundedRectangle(this Graphics graphics, Brush brush, float x, float y, float width, float height, float radius)
    {
        using var path = new System.Drawing.Drawing2D.GraphicsPath();
        float d = radius * 2f;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        graphics.FillPath(brush, path);
    }
}
