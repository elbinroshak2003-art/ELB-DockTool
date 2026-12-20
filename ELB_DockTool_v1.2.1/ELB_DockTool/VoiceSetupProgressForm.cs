namespace ELB_DockTool;

/// <summary>
/// First-run setup window for the local whisper.cpp JARVIS voice engine.
/// This panel intentionally contains no Python, pip, Conda or NVIDIA setup steps.
/// </summary>
public sealed class VoiceSetupProgressForm : Form
{
    readonly Label titleLabel = new();
    readonly Label subtitleLabel = new();
    readonly Label currentStageLabel = new();
    readonly Label detailLabel = new();
    readonly ProgressBar progressBar = new();
    readonly TableLayoutPanel stageTable = new();
    readonly TextBox logBox = new();
    readonly Button closeButton = new();
    readonly Label[] stageLabels = new Label[5];
    bool setupFinished;

    static readonly Color Accent = Color.FromArgb(119, 72, 190);
    static readonly Color TextPrimary = Color.FromArgb(24, 28, 36);
    static readonly Color TextSecondary = Color.FromArgb(82, 88, 101);
    static readonly Color Success = Color.FromArgb(24, 156, 98);
    static readonly Color Surface = Color.FromArgb(250, 250, 252);
    static readonly Color White = Color.White;
    static readonly Color ActiveSurface = Color.FromArgb(244, 237, 252);
    static readonly Color Border = Color.FromArgb(210, 213, 221);

    public VoiceSetupProgressForm()
    {
        Text = "JARVIS Voice Setup — whisper.cpp";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(780, 650);
        MinimumSize = new Size(720, 590);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Surface;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
        Padding = new Padding(0);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 8,
            Padding = new Padding(28, 22, 28, 20),
            BackColor = Surface,
            Margin = new Padding(0)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 170));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        Controls.Add(root);

        titleLabel.Text = "JARVIS Voice Setup";
        titleLabel.Dock = DockStyle.Fill;
        titleLabel.TextAlign = ContentAlignment.MiddleLeft;
        titleLabel.Font = new Font("Segoe UI Semibold", 20F, FontStyle.Bold);
        titleLabel.ForeColor = TextPrimary;
        root.Controls.Add(titleLabel, 0, 0);

        subtitleLabel.Text = "Free local speech recognition • whisper.cpp v1.9.2 • installed locally";
        subtitleLabel.Dock = DockStyle.Fill;
        subtitleLabel.TextAlign = ContentAlignment.MiddleLeft;
        subtitleLabel.ForeColor = TextSecondary;
        root.Controls.Add(subtitleLabel, 0, 1);

        var badges = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Surface,
            Margin = new Padding(0, 2, 0, 4)
        };
        badges.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
        badges.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
        badges.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34F));
        badges.Controls.Add(CreateBadge("FREE / OPEN SOURCE", Success), 0, 0);
        badges.Controls.Add(CreateBadge("LOCAL / OFFLINE", Accent), 1, 0);
        badges.Controls.Add(CreateBadge("NO PYTHON / API", TextSecondary), 2, 0);
        root.Controls.Add(badges, 0, 2);

        var progressPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Surface,
            Margin = new Padding(0)
        };
        progressPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        progressPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        currentStageLabel.Text = "Starting voice setup…";
        currentStageLabel.Dock = DockStyle.Fill;
        currentStageLabel.TextAlign = ContentAlignment.MiddleLeft;
        currentStageLabel.Font = new Font("Segoe UI Semibold", 10.5F, FontStyle.Bold);
        currentStageLabel.ForeColor = Accent;
        progressPanel.Controls.Add(currentStageLabel, 0, 0);

        progressBar.Dock = DockStyle.Fill;
        progressBar.Minimum = 0;
        progressBar.Maximum = 100;
        progressBar.Value = 0;
        progressBar.Margin = new Padding(0, 4, 0, 0);
        progressPanel.Controls.Add(progressBar, 0, 1);
        root.Controls.Add(progressPanel, 0, 3);

        stageTable.Dock = DockStyle.Fill;
        stageTable.ColumnCount = 1;
        stageTable.RowCount = stageLabels.Length;
        stageTable.CellBorderStyle = TableLayoutPanelCellBorderStyle.Single;
        stageTable.BackColor = White;
        stageTable.Margin = new Padding(0, 4, 0, 6);

        for (int i = 0; i < stageLabels.Length; i++)
        {
            stageTable.RowStyles.Add(new RowStyle(SizeType.Percent, 100F / stageLabels.Length));
            var row = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = false,
                Padding = new Padding(14, 0, 10, 0),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = TextSecondary,
                BackColor = White,
                Font = new Font("Segoe UI", 9.5F),
                Text = $"○  {StageName(i)}"
            };
            stageLabels[i] = row;
            stageTable.Controls.Add(row, 0, i);
        }
        root.Controls.Add(stageTable, 0, 4);

        var logPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = White,
            Margin = new Padding(0, 0, 0, 4),
            Padding = new Padding(0)
        };
        logBox.Dock = DockStyle.Fill;
        logBox.Multiline = true;
        logBox.ReadOnly = true;
        logBox.ScrollBars = ScrollBars.Vertical;
        logBox.BorderStyle = BorderStyle.FixedSingle;
        logBox.BackColor = White;
        logBox.ForeColor = Color.FromArgb(48, 52, 61);
        logBox.Font = new Font("Consolas", 8.8F);
        logBox.WordWrap = false;
        logPanel.Controls.Add(logBox);
        root.Controls.Add(logPanel, 0, 5);

        detailLabel.Text = "One-time setup: download the official whisper.cpp engine + Whisper base model. After that, speech recognition is fully local.";
        detailLabel.Dock = DockStyle.Fill;
        detailLabel.TextAlign = ContentAlignment.MiddleLeft;
        detailLabel.ForeColor = TextSecondary;
        detailLabel.Font = new Font("Segoe UI", 8.8F);
        root.Controls.Add(detailLabel, 0, 6);

        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Surface,
            Margin = new Padding(0)
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));

        var footerText = new Label
        {
            Dock = DockStyle.Fill,
            Text = "Engine: whisper.cpp v1.9.2 Windows x64  •  Model: multilingual ggml-base.bin  •  Runtime: %LOCALAPPDATA%\\ELB-DockTool\\JARVIS\\Voice",
            ForeColor = TextSecondary,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI", 8.8F),
            Padding = new Padding(0, 0, 8, 0)
        };
        footer.Controls.Add(footerText, 0, 0);

        closeButton.Text = "CLOSE";
        closeButton.Dock = DockStyle.Fill;
        closeButton.Enabled = false;
        closeButton.Margin = new Padding(8, 3, 0, 3);
        closeButton.Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold);
        closeButton.BackColor = Color.FromArgb(238, 239, 245);
        closeButton.ForeColor = TextPrimary;
        closeButton.FlatStyle = FlatStyle.Flat;
        closeButton.FlatAppearance.BorderColor = Border;
        closeButton.FlatAppearance.BorderSize = 1;
        closeButton.Click += (_, _) => Close();
        footer.Controls.Add(closeButton, 1, 0);
        root.Controls.Add(footer, 0, 7);

        Shown += (_, _) => Activate();
        FormClosing += (_, e) =>
        {
            if (!setupFinished)
            {
                e.Cancel = true;
                System.Media.SystemSounds.Beep.Play();
            }
        };
    }

    static Label CreateBadge(string text, Color color) => new()
    {
        Dock = DockStyle.Fill,
        Text = text,
        TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = color,
        BackColor = White,
        BorderStyle = BorderStyle.FixedSingle,
        Font = new Font("Segoe UI Semibold", 8F, FontStyle.Bold),
        Margin = new Padding(4, 2, 4, 2)
    };

    static string StageName(int index) => index switch
    {
        0 => "Download whisper.cpp small + Silero VAD + Hey Jarvis",
        1 => "Install local voice engines",
        2 => "Download Whisper model",
        3 => "Verify local voice recognition",
        _ => "Finish JARVIS Voice setup"
    };

    public void Report(string rawLine)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(rawLine)) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => Report(rawLine))); } catch { }
            return;
        }

        string line = rawLine.Trim();
        if (line.StartsWith("VOICE_STAGE:", StringComparison.OrdinalIgnoreCase))
        {
            string key = line["VOICE_STAGE:".Length..].Trim().ToUpperInvariant();
            switch (key)
            {
                case "ENGINE_DOWNLOAD": SetStage(0, "Downloading local voice engines…", 8, false, true); break;
                case "VAD_DOWNLOAD": SetStage(0, "Downloading Silero VAD…", 22, false, true); break;
                case "WAKEWORD_DOWNLOAD": SetStage(0, "Downloading Hey Jarvis wake-word models…", 40, false, true); break;
                case "ENGINE_READY": SetStage(1, "Local voice engines installed", 42, true); break;
                case "MODEL_DOWNLOAD": SetStage(2, "Downloading Whisper small model…", 48, false, true); break;
                case "MODEL_READY": SetStage(2, "Whisper model installed", 70, true); break;
                case "TRANSCRIBING": SetStage(3, "Transcribing speech…", 94, false, true); break;
                case "VERIFYING": SetStage(3, "Verifying Whisper + Silero VAD + wake word…", 96, false, true); break;
                case "COMPLETE": SetStage(4, "JARVIS Voice setup complete", 100, true); break;
            }
            AppendLog(line);
            return;
        }

        if (line.StartsWith("VOICE_DOWNLOAD:", StringComparison.OrdinalIgnoreCase))
        {
            string value = line["VOICE_DOWNLOAD:".Length..].Trim().TrimEnd('%');
            if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double p))
            {
                int percent = Math.Max(0, Math.Min(100, (int)Math.Round(p)));
                int mapped = progressBar.Value < 45 ? 8 + (int)(percent * 0.32) : 48 + (int)(percent * 0.32);
                progressBar.Style = ProgressBarStyle.Continuous;
                progressBar.Value = Math.Max(0, Math.Min(99, mapped));
                detailLabel.Text = $"Downloading… {percent}%";
            }
            return;
        }

        if (line.StartsWith("VOICE_PROGRESS:", StringComparison.OrdinalIgnoreCase))
        {
            detailLabel.Text = line["VOICE_PROGRESS:".Length..].Trim();
            AppendLog(line);
            return;
        }

        if (line.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Downloading ", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Successfully", StringComparison.OrdinalIgnoreCase))
            AppendLog(line);
    }

    public void ReportStatus(string status, bool indeterminate = false)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => ReportStatus(status, indeterminate))); } catch { }
            return;
        }
        detailLabel.Text = status ?? string.Empty;
        progressBar.Style = indeterminate ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
    }

    public void Complete(bool success, string message)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => Complete(success, message))); } catch { }
            return;
        }

        setupFinished = true;
        progressBar.Style = ProgressBarStyle.Continuous;
        progressBar.Value = success ? 100 : Math.Min(progressBar.Value, 99);
        currentStageLabel.Text = success ? "Setup complete" : "Setup stopped";
        currentStageLabel.ForeColor = success ? Success : Color.Firebrick;
        detailLabel.Text = message ?? string.Empty;
        closeButton.Enabled = true;
        if (success) SetStage(4, "JARVIS Voice ready", 100, true);
        AppendLog((success ? "SUCCESS: " : "ERROR: ") + (message ?? string.Empty));
    }

    void SetStage(int index, string status, int percent, bool complete, bool marquee = false)
    {
        index = Math.Max(0, Math.Min(stageLabels.Length - 1, index));
        for (int i = 0; i < stageLabels.Length; i++)
        {
            bool done = i < index || (i == index && complete);
            bool active = i == index && !complete;
            stageLabels[i].Text = $"{(done ? "✓" : active ? "●" : "○")}  {StageName(i)}";
            stageLabels[i].ForeColor = done ? Success : active ? Accent : TextSecondary;
            stageLabels[i].Font = new Font("Segoe UI", 9.5F, active ? FontStyle.Bold : FontStyle.Regular);
            stageLabels[i].BackColor = active ? ActiveSurface : White;
        }
        currentStageLabel.Text = status;
        currentStageLabel.ForeColor = complete ? Success : Accent;
        detailLabel.Text = status;
        progressBar.Style = marquee ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        if (!marquee) progressBar.Value = Math.Max(0, Math.Min(100, percent));
    }

    void AppendLog(string text)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(text)) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => AppendLog(text))); } catch { }
            return;
        }
        string cleaned = text.Replace("\r", " ").Replace("\n", " ").Trim();
        if (cleaned.Length > 220) cleaned = cleaned[..217] + "…";
        logBox.AppendText(cleaned + Environment.NewLine);
        logBox.SelectionStart = logBox.TextLength;
        logBox.ScrollToCaret();
    }
}
