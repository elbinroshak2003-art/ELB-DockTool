using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using NAudio.Wave;

namespace ELB_DockTool;

/// <summary>
/// Local JARVIS speech-to-text adapter backed by whisper.cpp.
/// No Python, Conda, faster-whisper or cloud API is used for voice recognition.
/// Microphone audio is captured in C# with NAudio, written to a temporary WAV,
/// and transcribed by the bundled/installed whisper-cli executable.
/// </summary>
public sealed class JarvisVoiceService : IDisposable
{
    static int ReadIntSetting(string name, int fallback, int min, int max)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out int value)
            ? Math.Clamp(value, min, max) : fallback;

    static float ReadFloatSetting(string name, float fallback, float min, float max)
        => float.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float value)
            ? Math.Clamp(value, min, max) : fallback;
    readonly string engineDirectory;
    readonly string engineExe;
    readonly string modelsDirectory;
    readonly string voiceRoot;
    readonly string securityRoot;
    readonly string wakeWordRoot;
    readonly string vadModelPath;
    readonly SileroVadService vadService;
    readonly WakeWordService wakeWordService;
    readonly object listenLock = new();
    readonly object speechLock = new();
    Process? speechProcess;
    WaveInEvent? waveIn;
    WaveFileWriter? waveWriter;
    TaskCompletionSource<bool>? recordingStopped;
    string? activeWavPath;
    bool voiceRecording;
    bool disposed;
    bool activeStreamingVad;
    int recordingFinalized;
    int stopRequested;
    DateTime readyCheckedUtc = DateTime.MinValue;
    bool cachedReady;
    string cachedReadyMessage = "";
    readonly object readyLock = new();
    public int EndOfSpeechSilenceMs { get; set; } = ReadIntSetting("ELB_JARVIS_END_SILENCE_MS", 850, 450, 1800);
    /// <summary>
    /// "auto" lets Whisper detect the spoken language. Set to "en", "ta", etc. to force one language.
    /// Can be overridden with ELB_JARVIS_WHISPER_LANGUAGE.
    /// </summary>
    public string WhisperLanguage { get; set; } =
        Environment.GetEnvironmentVariable("ELB_JARVIS_WHISPER_LANGUAGE")?.Trim() is { Length: > 0 } lang
            ? lang : "auto";
    public int WhisperBeamSize { get; set; } = ReadIntSetting("ELB_JARVIS_BEAM_SIZE", 5, 1, 8);
    public int WhisperBestOf { get; set; } = ReadIntSetting("ELB_JARVIS_BEST_OF", 5, 1, 8);
    public int VadPaddingMs { get; set; } = ReadIntSetting("ELB_JARVIS_VAD_PADDING_MS", 220, 80, 500);
    public float VadThreshold { get; set; } = ReadFloatSetting("ELB_JARVIS_VAD_THRESHOLD", 0.45f, 0.25f, 0.8f);

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };

    const string WhisperVersion = "v1.9.2";
    // v1.9.3 currently provides source archives for the tagged release rather than the Windows x64 binary asset required here.
    // v1.9.2 provides the official Windows x64 whisper-bin asset used by this installer.
    const string WhisperBinaryUrl = "https://github.com/ggml-org/whisper.cpp/releases/download/v1.9.2/whisper-bin-x64.zip";
    const string ModelBaseUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/";
    const string SileroVadUrl = "https://raw.githubusercontent.com/snakers4/silero-vad/master/src/silero_vad/data/silero_vad.onnx";
    const string OpenWakeMelUrl = "https://github.com/dscripka/openWakeWord/releases/download/v0.5.1/melspectrogram.onnx";
    const string OpenWakeEmbeddingUrl = "https://github.com/dscripka/openWakeWord/releases/download/v0.5.1/embedding_model.onnx";
    const string OpenWakeJarvisUrl = "https://github.com/dscripka/openWakeWord/releases/download/v0.5.1/hey_jarvis_v0.1.onnx";

    public JarvisVoiceService()
    {
        // Keep downloaded voice runtime outside the application/publish directory.
        // This avoids Program Files/write-permission failures and keeps the application payload clean.
        voiceRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ELB-DockTool", "JARVIS", "Voice", "whisper_cpp");
        engineDirectory = Path.Combine(voiceRoot, "bin");
        engineExe = Path.Combine(engineDirectory, "whisper-cli.exe");
        modelsDirectory = Path.Combine(voiceRoot, "models");
        securityRoot = Path.Combine(voiceRoot, "security");
        wakeWordRoot = Path.Combine(voiceRoot, "wakeword");
        vadModelPath = Path.Combine(securityRoot, "silero_vad.onnx");
        Directory.CreateDirectory(engineDirectory);
        Directory.CreateDirectory(modelsDirectory);
        Directory.CreateDirectory(securityRoot);
        Directory.CreateDirectory(wakeWordRoot);
        vadService = new SileroVadService(vadModelPath);
        wakeWordService = new WakeWordService(wakeWordRoot);
    }

    public bool IsInstalled => File.Exists(engineExe) && Directory.Exists(modelsDirectory) &&
        Directory.EnumerateFiles(modelsDirectory, "ggml-*.bin", SearchOption.TopDirectoryOnly).Any();
    public bool IsVoiceSecurityInstalled => vadService.IsInstalled;
    public bool IsWakeWordInstalled => wakeWordService.IsInstalled;
    public string WakeWordInstallLocation => wakeWordRoot;

    public string InstallLocation => voiceRoot;

    public async Task WarmAsync(CancellationToken cancellationToken = default)
    {
        await CheckReadyAsync(cancellationToken);
    }

    public async Task<(bool Success, string Message)> CheckReadyAsync(CancellationToken cancellationToken = default, Action<string>? progress = null)
    {
        if (disposed) return (false, "Voice service is closed.");
        lock (readyLock)
        {
            if ((DateTime.UtcNow - readyCheckedUtc) < TimeSpan.FromSeconds(20))
                return (cachedReady, cachedReadyMessage);
        }
        if (!File.Exists(engineExe)) return CacheReady(false, "VOICE_NOT_INSTALLED: whisper.cpp is not installed. Click VOICE SETUP.");
        string? model = GetAnyModel();
        if (model is null) return CacheReady(false, "VOICE_NOT_INSTALLED: no Whisper model is installed. Click VOICE SETUP.");
        var probe = await RunWhisperAsync("--version", cancellationToken, progress);
        if (probe.ExitCode != 0)
            return CacheReady(false, "whisper.cpp could not start. " + UsefulError(probe.Stderr, probe.Stdout));
        return CacheReady(true, $"JARVIS Voice is ready — whisper.cpp {WhisperVersion}, model {Path.GetFileName(model)}.");
    }

    (bool Success, string Message) CacheReady(bool success, string message)
    {
        lock (readyLock)
        {
            cachedReady = success; cachedReadyMessage = message; readyCheckedUtc = DateTime.UtcNow;
        }
        return (success, message);
    }

    public async Task<(bool Success, string Message)> InstallAsync(
        CancellationToken cancellationToken = default,
        Action<string>? progress = null,
        bool dependenciesOnly = false,
        bool gpuRuntime = false,
        string? model = null,
        string? device = null,
        string? computeType = null)
    {
        if (disposed) return (false, "Voice service is closed.");
        if (gpuRuntime)
            return (false, "JARVIS Voice uses the free local whisper.cpp CPU engine in this build. No Python, CUDA or cloud service is required.");

        try
        {
            if (!File.Exists(engineExe))
            {
                progress?.Invoke("VOICE_STAGE:ENGINE_DOWNLOAD");
                progress?.Invoke($"Downloading official whisper.cpp {WhisperVersion} Windows x64 engine…");
                await DownloadAndExtractEngineAsync(cancellationToken, progress);
            }

            if (!vadService.IsInstalled)
            {
                progress?.Invoke("VOICE_STAGE:VAD_DOWNLOAD");
                progress?.Invoke("Downloading official Silero VAD ONNX model…");
                await DownloadFileAsync(SileroVadUrl, vadModelPath, progress, cancellationToken);
            }
            if (!wakeWordService.IsInstalled)
            {
                progress?.Invoke("VOICE_STAGE:WAKEWORD_DOWNLOAD");
                progress?.Invoke("Downloading offline openWakeWord Hey Jarvis models…");
                await DownloadFileAsync(OpenWakeMelUrl, Path.Combine(wakeWordRoot, "melspectrogram.onnx"), progress, cancellationToken);
                await DownloadFileAsync(OpenWakeEmbeddingUrl, Path.Combine(wakeWordRoot, "embedding_model.onnx"), progress, cancellationToken);
                await DownloadFileAsync(OpenWakeJarvisUrl, Path.Combine(wakeWordRoot, "hey_jarvis_v0.1.onnx"), progress, cancellationToken);
            }

            if (dependenciesOnly)
            {
                progress?.Invoke("VOICE_STAGE:ENGINE_READY");
                return (true, $"whisper.cpp {WhisperVersion}, Silero VAD and Hey Jarvis wake-word runtime are installed.");
            }

            if (!string.IsNullOrWhiteSpace(model))
                return await ConfigureModelAsync(model, device ?? "cpu", computeType ?? "int8", cancellationToken, progress);

            return (true, "whisper.cpp voice engine is ready.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, "Could not install whisper.cpp Voice: " + ex.Message);
        }
    }

    public Task<(bool Success, string Device, string ComputeType, string Message)> DetectBestDeviceAsync(
        CancellationToken cancellationToken = default, Action<string>? progress = null)
    {
        // This build deliberately selects the CPU whisper.cpp package. It is fully local
        // and avoids the CUDA/Python dependency that caused the previous voice setup to fail.
        return Task.FromResult((true, "cpu", "int8", "whisper.cpp local CPU engine selected."));
    }

    public Task<(bool Success, string Message)> PrepareGpuRuntimeAsync(
        CancellationToken cancellationToken = default, Action<string>? progress = null)
        => Task.FromResult((false, "JARVIS Voice uses the free local whisper.cpp CPU engine. GPU setup is not part of this voice installer."));

    public Task<(bool Success, string Message)> CheckGpuRuntimeAsync(
        CancellationToken cancellationToken = default, Action<string>? progress = null)
        => Task.FromResult((false, "JARVIS Voice uses the free local whisper.cpp CPU engine; no GPU runtime is required."));

    public async Task<(bool Success, string Message)> ConfigureModelAsync(
        string model, string device, string computeType,
        CancellationToken cancellationToken = default, Action<string>? progress = null)
    {
        if (disposed) return (false, "Voice service is closed.");
        if (model is not ("auto" or "base" or "small" or "medium" or "large-v3"))
            return (false, "Invalid JARVIS Voice model. Choose auto, base, small, medium, or large-v3.");
        if (!File.Exists(engineExe))
        {
            var engine = await InstallAsync(cancellationToken, progress, dependenciesOnly: true);
            if (!engine.Success) return engine;
        }

        string selected = model == "auto"
            ? (Directory.EnumerateFiles(modelsDirectory, "ggml-small.bin", SearchOption.TopDirectoryOnly).Any() ? "small"
                : Directory.EnumerateFiles(modelsDirectory, "ggml-base.bin", SearchOption.TopDirectoryOnly).Any() ? "base"
                : "small")
            : model;
        string filename = selected switch
        {
            "large-v3" => "ggml-large-v3.bin",
            "medium" => "ggml-medium.bin",
            "small" => "ggml-small.bin",
            _ => "ggml-base.bin"
        };
        string target = Path.Combine(modelsDirectory, filename);
        if (File.Exists(target) && new FileInfo(target).Length > 10_000_000)
            return (true, $"whisper.cpp model {selected} is ready.");

        string url = ModelBaseUrl + filename + "?download=true";
        progress?.Invoke("VOICE_STAGE:MODEL_DOWNLOAD");
        progress?.Invoke($"Downloading multilingual Whisper {selected} model…");
        await DownloadFileAsync(url, target, progress, cancellationToken);
        if (!File.Exists(target) || new FileInfo(target).Length <= 10_000_000)
            return (false, $"The Whisper model download completed but the model file is incomplete: {target}");
        progress?.Invoke("VOICE_STAGE:MODEL_READY");
        return (true, $"Whisper model {selected} downloaded and ready.");
    }

    public async Task<(bool Success, string Transcript, string Error, double Confidence, string Language)> ListenAsync(
        CancellationToken cancellationToken = default, Action<string>? progress = null,
        bool autoStopOnSilence = false, Action<double>? onLevel = null)
    {
        if (disposed) return (false, "", "Voice service is closed.", 0d, "");
        var ready = await CheckReadyAsync(cancellationToken, progress);
        if (!ready.Success) return (false, "", ready.Message, 0d, "");
        if (!vadService.IsInstalled)
            return (false, "", "Silero VAD is not installed. Run VOICE SETUP again.", 0d, "");

        activeStreamingVad = autoStopOnSilence;
        string wav = Path.Combine(Path.GetTempPath(), "ELB_JARVIS_" + Guid.NewGuid().ToString("N") + ".wav");
        TaskCompletionSource<bool> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref recordingFinalized, 0);
        lock (listenLock)
        {
            if (voiceRecording) return (false, "", "JARVIS Voice is already listening.", 0d, "");
            voiceRecording = true;
            recordingStopped = stopped;
            activeWavPath = wav;
        }

        try
        {
            progress?.Invoke("VOICE_STAGE:RECORDING");
            progress?.Invoke(activeStreamingVad
                ? "LISTENING — speak now; JARVIS will stop automatically after you finish."
                : "LISTENING — speak now; click STOP to finish.");

            if (activeStreamingVad) vadService.StartStreaming();
        Interlocked.Exchange(ref stopRequested, 0);

            waveIn = new WaveInEvent
            {
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 30,
                NumberOfBuffers = 3
            };
            waveWriter = new WaveFileWriter(wav, waveIn.WaveFormat);

            waveIn.DataAvailable += (_, e) =>
            {
                try
                {
                    waveWriter?.Write(e.Buffer, 0, e.BytesRecorded);
                    double rms = RmsLevel(e.Buffer, e.BytesRecorded);
                    onLevel?.Invoke(Math.Clamp(rms * 9.0, 0, 1));

                    if (activeStreamingVad)
                    {
                        bool wasStarted = vadService.StreamingSpeechStarted;
                        bool endOfSpeech = vadService.ProcessStreamingPcm16(
                            e.Buffer, 0, e.BytesRecorded, VadThreshold, 250, EndOfSpeechSilenceMs);
                        bool isStarted = vadService.StreamingSpeechStarted;

                        if (!wasStarted && isStarted)
                            progress?.Invoke("VOICE_SPEECH_STARTED");

                        if (endOfSpeech && Interlocked.Exchange(ref stopRequested, 1) == 0)
                        {
                            progress?.Invoke("VOICE_AUTO_STOP: end of speech detected");
                            // Never call StopRecording() re-entrantly from the
                            // DataAvailable callback. Some Windows audio drivers
                            // otherwise fail to deliver RecordingStopped.
                            _ = Task.Run(() => RequestStopRecording());
                        }
                    }
                }
                catch (Exception ex)
                {
                    progress?.Invoke("VOICE_CAPTURE_ERROR: " + ex.Message);
                }
            };

            waveIn.RecordingStopped += (_, _) => CompleteRecording(stopped);
            waveIn.StartRecording();

            using var ctr = cancellationToken.Register(StopListening);

            // Manual STOP and live-VAD STOP both end through RecordingStopped. The
            // short watchdog below prevents a stuck native waveIn callback from
            // leaving the UI in the recording state forever.
            var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(60), cancellationToken));
            if (completed != stopped.Task)
            {
                progress?.Invoke("VOICE_STOPPING: safety timeout reached");
                RequestStopRecording();
                try { await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken); }
                catch { CompleteRecording(stopped); }
            }

            try { waveIn?.Dispose(); } catch { }
            waveIn = null;
            lock (listenLock)
            {
                voiceRecording = false;
                recordingStopped = null;
                activeWavPath = null;
            }
            activeStreamingVad = false;
            onLevel?.Invoke(0);

            if (!File.Exists(wav) || new FileInfo(wav).Length < 1000)
                return (false, "", "No microphone audio was captured. Check your Windows microphone permission/device.", 0d, "");
        }
        catch (OperationCanceledException)
        {
            RequestStopRecording();
            activeStreamingVad = false;
            return (false, "", "VOICE_CANCELLED", 0d, "");
        }
        catch (Exception ex)
        {
            RequestStopRecording();
            activeStreamingVad = false;
            return (false, "", "JARVIS Voice recording error: " + ex.Message, 0d, "");
        }

        var segments = vadService.GetSpeechSegments(wav, threshold: VadThreshold, minSpeechMs: 250,
            minSilenceMs: 450, padMs: VadPaddingMs);
        if (segments.Count == 0)
        {
            TryDelete(wav);
            return (false, "", "No clear speech was detected. Please speak closer to the microphone.", 0d, "");
        }

        progress?.Invoke("VOICE_STAGE:TRANSCRIBING");
        try
        {
            // Without speaker verification, keep all speech in one continuous WAV.
            // Trim only the leading/trailing non-speech around the first/last VAD
            // segment so pauses inside a sentence are preserved for Whisper.
            string speechWav = Path.Combine(Path.GetTempPath(), "ELB_JARVIS_SPEECH_" + Guid.NewGuid().ToString("N") + ".wav");
            ExtractSegmentWav(wav, segments[0].Start, segments[^1].End, speechWav);
            var model = GetPreferredModel()!;
            string outputPrefix = Path.Combine(Path.GetTempPath(), "ELB_JARVIS_TXT_" + Guid.NewGuid().ToString("N"));
            var args = new[]
            {
                "-m", model, "-f", speechWav, "-l", WhisperLanguage,
                "-otxt", "-of", outputPrefix, "-nt", "-np",
                // CPU-only, bounded parallelism: avoid oversubscribing low-core laptops.
                "-t", Math.Clamp(Environment.ProcessorCount - 1, 2, 6).ToString(System.Globalization.CultureInfo.InvariantCulture),
                // Beam search + best-of improve decoding over greedy bs=1 at a modest CPU cost.
                "-bs", WhisperBeamSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-bo", WhisperBestOf.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--temperature", "0",
                "--prompt", BuildDomainPrompt()
            };
            var result = await RunWhisperAsync(args, cancellationToken, progress);
            string txt = outputPrefix + ".txt";
            string transcript = File.Exists(txt) ? File.ReadAllText(txt).Trim() : result.Stdout.Trim();
            TryDelete(txt);
            TryDelete(speechWav);

            if (result.ExitCode != 0)
                return (false, "", "Whisper transcription failed: " + UsefulError(result.Stderr, result.Stdout), 0d, "");

            transcript = CleanWhisperTranscript(transcript);
            if (transcript.Length == 0)
                return (false, "", "Whisper detected no usable speech. Please speak clearly and try again.", 0d, "");

            // whisper.cpp CLI does not expose a calibrated utterance confidence in this output mode.
            // Zero means "not provided"; never report a fabricated 1.0 confidence.
            return (true, transcript, "", 0.0, WhisperLanguage);
        }
        finally
        {
            TryDelete(wav);
        }
    }

    static string BuildDomainPrompt()
    {
        // Keep the prompt concise: very long prompts can bias ordinary dictation.
        const string core = "JARVIS, ELB DockTool, AutoDock Vina, molecular docking, " +
            "PDB, protein, ligand, binding affinity, RMSD, RMSF, MM-PBSA, MM-GBSA, " +
            "GROMACS, CHARMM-GUI, SwissADME, PubChem, UniProt, ChEMBL, RDKit, " +
            "AutoDockTools, Meeko, Vina, ADMET, pharmacoinformatics";
        string extra = Environment.GetEnvironmentVariable("ELB_JARVIS_STT_HOTWORDS")?.Trim() ?? "";
        if (extra.Length > 300) extra = extra[..300];
        return string.IsNullOrWhiteSpace(extra) ? core : core + ", " + extra;
    }

    static string CleanWhisperTranscript(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string s = text.Replace("\uFEFF", "").Trim();
        s = Regex.Replace(s, @"\[(?:BLANK_AUDIO|blank_audio|BLANK AUDIO)\]", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^(?:\[?\s*BLANK_AUDIO\s*\]?)$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    static double RmsLevel(byte[] buffer, int bytesRecorded)
    {
        int samples = bytesRecorded / 2;
        if (samples <= 0) return 0;
        double sum = 0;
        for (int i = 0; i < samples; i++)
        {
            short sample = BitConverter.ToInt16(buffer, i * 2);
            double x = sample / 32768.0;
            sum += x * x;
        }
        return Math.Sqrt(sum / samples);
    }

    void RequestStopRecording()
    {
        WaveInEvent? wave = waveIn;
        if (wave is null)
        {
            CompleteRecording(recordingStopped);
            return;
        }
        try { wave.StopRecording(); }
        catch { CompleteRecording(recordingStopped); }
    }

    void CompleteRecording(TaskCompletionSource<bool>? stopped)
    {
        if (Interlocked.Exchange(ref recordingFinalized, 1) != 0) return;
        try { waveWriter?.Flush(); } catch { }
        try { waveWriter?.Dispose(); } catch { }
        waveWriter = null;
        stopped?.TrySetResult(true);
    }

    public async Task StartWakeWordMonitoringAsync(Func<double, Task> onWake, Action<double>? onLevel = null, CancellationToken cancellationToken = default)
    {
        if (disposed) throw new ObjectDisposedException(nameof(JarvisVoiceService));
        if (!wakeWordService.IsInstalled)
            throw new InvalidOperationException("Hey Jarvis wake-word models are not installed. Run VOICE SETUP again.");
        await wakeWordService.StartAsync(onWake, onLevel, cancellationToken, threshold: 0.50);
    }

    public void StopWakeWordMonitoring() => wakeWordService.Stop();

    public bool IsWakeWordMonitoring => wakeWordService.IsRunning;

    public async Task<string> RecordSampleAsync(int maxSeconds, CancellationToken cancellationToken = default, Action<string>? progress = null)
    {
        string wav = Path.Combine(Path.GetTempPath(), "ELB_JARVIS_CAPTURE_" + Guid.NewGuid().ToString("N") + ".wav");
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wave = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 30 };
        using var writer = new WaveFileWriter(wav, wave.WaveFormat);
        wave.DataAvailable += (_, e) => { try { writer.Write(e.Buffer, 0, e.BytesRecorded); } catch { } };
        wave.RecordingStopped += (_, _) => tcs.TrySetResult(true);
        progress?.Invoke("VOICE_STAGE:RECORDING");
        wave.StartRecording();
        try
        {
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(maxSeconds), cancellationToken));
            if (completed != tcs.Task) { try { wave.StopRecording(); } catch { } await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        }
        catch { try { wave.StopRecording(); } catch { } throw; }
        finally { try { wave.StopRecording(); } catch { } }
        return wav;
    }

    static void ExtractSegmentWav(string source, double startSeconds, double endSeconds, string destination)
    {
        using var reader = new WaveFileReader(source);
        var fmt = reader.WaveFormat;
        long startByte = (long)(startSeconds * fmt.AverageBytesPerSecond);
        long endByte = (long)(endSeconds * fmt.AverageBytesPerSecond);
        startByte = Math.Max(0, Math.Min(startByte, reader.Length));
        endByte = Math.Max(startByte, Math.Min(endByte, reader.Length));
        startByte -= startByte % fmt.BlockAlign;
        endByte -= endByte % fmt.BlockAlign;
        reader.Position = startByte;
        using var writer = new WaveFileWriter(destination, fmt);
        byte[] buffer = new byte[8192]; long remaining = endByte - startByte;
        while (remaining > 0)
        {
            int n = reader.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (n <= 0) break; writer.Write(buffer, 0, n); remaining -= n;
        }
    }

    static void TryDelete(string? path) { try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); } catch { } }

    public Task<(bool Success, string Error)> WarmUpAsync(Action<string>? progress = null, CancellationToken cancellationToken = default)
        => CheckReadyAsync(cancellationToken, progress).ContinueWith(t => (t.Result.Success, t.Result.Success ? "" : t.Result.Message), cancellationToken);

    public void StopListening()
    {
        TaskCompletionSource<bool>? stopped;
        lock (listenLock)
        {
            if (!voiceRecording) return;
            stopped = recordingStopped;
        }

        if (Interlocked.Exchange(ref stopRequested, 1) == 0)
            _ = Task.Run(RequestStopRecording);

        // Defensive fallback for a native capture device that does not raise
        // RecordingStopped promptly. This keeps the STOP button recoverable.
        _ = Task.Run(async () =>
        {
            await Task.Delay(1200);
            if (voiceRecording) CompleteRecording(stopped);
        });
    }

    public async Task StopWakeWordMonitoringAsync()
    {
        await wakeWordService.StopAsync();
    }

    public void ResetListenServerForSetup() => StopListening();

    public async Task SpeakAsync(string text, CancellationToken cancellationToken = default)
    {
        if (disposed || string.IsNullOrWhiteSpace(text)) return;
        string clean = RegexSanitizeForSpeech(text);
        if (clean.Length == 0) return;
        if (clean.Length > 2500) clean = clean[..2500] + ".";
        string script = "Add-Type -AssemblyName System.Speech; " +
                        "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
                        "$s.Rate = 0; $s.Volume = 100; " +
                        "$s.Speak(" + ToPowerShellSingleQuoted(clean) + "); $s.Dispose();";
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo { FileName = "powershell.exe", UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-NonInteractive"); psi.ArgumentList.Add("-EncodedCommand"); psi.ArgumentList.Add(encoded);
        try
        {
            using var process = new Process { StartInfo = psi };
            lock (speechLock) speechProcess = process;
            if (!process.Start()) return;
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch { }
        finally { lock (speechLock) speechProcess = null; }
    }

    public void StopSpeaking()
    {
        lock (speechLock)
        {
            try { if (speechProcess is { HasExited: false }) speechProcess.Kill(true); } catch { }
            speechProcess = null;
        }
    }

    async Task DownloadAndExtractEngineAsync(CancellationToken cancellationToken, Action<string>? progress)
    {
        string zip = Path.Combine(Path.GetTempPath(), "whisper_cpp_" + Guid.NewGuid().ToString("N") + ".zip");
        string extract = Path.Combine(Path.GetTempPath(), "whisper_cpp_extract_" + Guid.NewGuid().ToString("N"));
        try
        {
            await DownloadFileAsync(WhisperBinaryUrl, zip, progress, cancellationToken);
            System.IO.Compression.ZipFile.ExtractToDirectory(zip, extract, true);
            string? exe = Directory.EnumerateFiles(extract, "whisper-cli.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (exe is null) throw new FileNotFoundException("The downloaded whisper.cpp package did not contain whisper-cli.exe.");
            Directory.CreateDirectory(engineDirectory);
            string sourceDir = Path.GetDirectoryName(exe)!;
            foreach (string file in Directory.EnumerateFiles(sourceDir))
                File.Copy(file, Path.Combine(engineDirectory, Path.GetFileName(file)), true);
            if (!File.Exists(engineExe)) throw new FileNotFoundException("whisper-cli.exe was not installed.");
        }
        finally
        {
            try { if (File.Exists(zip)) File.Delete(zip); } catch { }
            try { if (Directory.Exists(extract)) Directory.Delete(extract, true); } catch { }
        }
    }

    static async Task DownloadFileAsync(string url, string destination, Action<string>? progress, CancellationToken cancellationToken)
    {
        string tmp = destination + ".download";
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = File.Create(tmp);
        byte[] buffer = new byte[1024 * 1024];
        long readTotal = 0;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            readTotal += read;
            if (total.HasValue && total.Value > 0)
                progress?.Invoke($"VOICE_DOWNLOAD:{readTotal * 100.0 / total.Value:0.0}%");
        }
        output.Close();
        File.Move(tmp, destination, true);
    }

    string? GetAnyModel() => Directory.Exists(modelsDirectory)
        ? Directory.EnumerateFiles(modelsDirectory, "ggml-*.bin").OrderBy(x => x.Length).FirstOrDefault()
        : null;

    string? GetPreferredModel() => Directory.Exists(modelsDirectory)
        ? Directory.EnumerateFiles(modelsDirectory, "ggml-*.bin").OrderBy(ModelRank).ThenBy(x => new FileInfo(x).Length).FirstOrDefault()
        : null;

    static int ModelRank(string path)
    {
        string n = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (n.Contains("small")) return 1;
        if (n.Contains("base")) return 2;
        if (n.Contains("medium")) return 3;
        if (n.Contains("large-v3")) return 4;
        return 5;
    }

    async Task<(int ExitCode, string Stdout, string Stderr)> RunWhisperAsync(string arg, CancellationToken ct, Action<string>? progress)
        => await RunWhisperAsync(new[] { arg }, ct, progress);

    async Task<(int ExitCode, string Stdout, string Stderr)> RunWhisperAsync(IEnumerable<string> args, CancellationToken ct, Action<string>? progress)
    {
        var psi = new ProcessStartInfo { FileName = engineExe, WorkingDirectory = engineDirectory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = psi };
        if (!process.Start()) return (-1, "", "Could not start whisper-cli.exe.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        string so = await stdout, se = await stderr;
        if (!string.IsNullOrWhiteSpace(se)) progress?.Invoke(se.Trim());
        return (process.ExitCode, so, se);
    }

    static string UsefulError(string stderr, string stdout)
    {
        string s = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        s = s.Trim();
        return s.Length > 1800 ? s[^1800..] : s;
    }

    static string RegexSanitizeForSpeech(string text)
    {
        string s = text.Replace("###", "").Replace("**", "").Replace("`", "");
        s = Regex.Replace(s, @"https?://\S+", "");
        s = Regex.Replace(s, @"\[[^\]]*\]\([^)]*\)", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    static string ToPowerShellSingleQuoted(string text) => "'" + text.Replace("'", "''") + "'";

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopListening();
        StopSpeaking();
        try { waveWriter?.Dispose(); } catch { }
        try { waveIn?.Dispose(); } catch { }
        waveWriter = null; waveIn = null;
        try { wakeWordService.Dispose(); } catch { }
        try { vadService.Dispose(); } catch { }
    }
}
