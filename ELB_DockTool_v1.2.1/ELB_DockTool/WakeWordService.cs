using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using System.Collections.Concurrent;

namespace ELB_DockTool;

/// <summary>
/// Offline openWakeWord ONNX detector for "Hey Jarvis". It owns a low-cost
/// microphone monitor only while Wake Word mode is enabled. It never invokes
/// Whisper. Audio is 16 kHz mono PCM16 and is consumed in 80 ms frames.
/// </summary>
public sealed class WakeWordService : IDisposable
{
    const int SampleRate = 16000;
    const int FrameSamples = 1280; // 80 ms — the native openWakeWord streaming quantum.
    const int MelWindowSamples = FrameSamples + 480; // 1760 samples, matching openWakeWord's streaming preprocessor.
    const int FeatureWindowFrames = 16;
    const int EmbeddingWindowMelFrames = 76;
    const int EmbeddingStepMelFrames = 8;
    const int MaxRawSamples = SampleRate * 10;
    const int MaxMelFrames = 970; // ~10 seconds at ~97 mel frames/sec.
    const int MaxFeatureFrames = 120;
    const float DefaultThreshold = 0.50f;

    readonly string root;
    readonly string melPath;
    readonly string embeddingPath;
    readonly string wakePath;
    InferenceSession? melSession;
    InferenceSession? embeddingSession;
    InferenceSession? wakeSession;
    readonly object sync = new();
    WaveInEvent? waveIn;
    readonly BlockingCollection<byte[]> audioQueue = new(new ConcurrentQueue<byte[]>(), 32);
    CancellationTokenSource? monitorCts;
    Task? monitorTask;
    TaskCompletionSource<bool>? waveStoppedTcs;
    bool disposed;
    DateTime lastLevel = DateTime.MinValue;
    DateTime lastWake = DateTime.MinValue;
    int predictionWarmupFrames;

    // These buffers intentionally mirror the openWakeWord streaming algorithm:
    // raw PCM -> incremental mel frames -> 96-D embeddings -> wake classifier.
    readonly Queue<short> rawDataBuffer = new();
    readonly List<float[]> melSpectrogramBuffer = new();
    readonly Queue<float[]> featureBuffer = new();
    float[][]? featureSeed;
    readonly List<short> pendingSamples = new();

    public WakeWordService(string root)
    {
        this.root = root;
        Directory.CreateDirectory(root);
        melPath = Path.Combine(root, "melspectrogram.onnx");
        embeddingPath = Path.Combine(root, "embedding_model.onnx");
        wakePath = Path.Combine(root, "hey_jarvis_v0.1.onnx");
    }

    public string Root => root;
    public string ModelPath => wakePath;
    public bool IsInstalled => File.Exists(melPath) && File.Exists(embeddingPath) && File.Exists(wakePath)
        && new FileInfo(wakePath).Length > 100_000;
    public bool IsRunning => monitorTask is { IsCompleted: false };

    public void Load()
    {
        if (disposed) throw new ObjectDisposedException(nameof(WakeWordService));
        if (!IsInstalled) throw new FileNotFoundException("openWakeWord models are not installed.", wakePath);
        lock (sync)
        {
            melSession ??= NewSession(melPath);
            embeddingSession ??= NewSession(embeddingPath);
            wakeSession ??= NewSession(wakePath);
            featureSeed ??= BuildFeatureSeed();
        }
    }

    static InferenceSession NewSession(string path)
    {
        var opt = new SessionOptions
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        return new InferenceSession(path, opt);
    }

    public async Task StartAsync(Func<double, Task> onWake, Action<double>? onLevel = null,
        CancellationToken cancellationToken = default, double threshold = DefaultThreshold)
    {
        if (disposed) throw new ObjectDisposedException(nameof(WakeWordService));
        if (IsRunning) return;
        // ONNX session creation + the one-time wake-feature seed can be relatively
        // expensive, so never perform that work synchronously on the WinForms UI thread.
        await Task.Run(Load, cancellationToken).ConfigureAwait(true);
        await StopAsync();
        Reset();

        monitorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = monitorCts.Token;
        while (audioQueue.TryTake(out _)) { }

        waveIn = new WaveInEvent
        {
            WaveFormat = new WaveFormat(SampleRate, 16, 1),
            BufferMilliseconds = 80,
            NumberOfBuffers = 3
        };
        waveStoppedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        waveIn.DataAvailable += OnData;
        waveIn.RecordingStopped += (_, _) => waveStoppedTcs?.TrySetResult(true);
        waveIn.StartRecording();

        monitorTask = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    byte[] packet;
                    try { packet = audioQueue.Take(ct); }
                    catch (OperationCanceledException) { break; }
                    ProcessPacket(packet, onLevel, threshold, onWake, ct);
                    // ProcessPacket deliberately does not await the UI callback from
                    // inside the audio loop. This keeps microphone ingestion alive and
                    // prevents a slow UI/LLM operation from blocking wake detection.
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);

        await Task.Yield();
    }

    void ProcessPacket(byte[] packet, Action<double>? onLevel, double threshold,
        Func<double, Task> onWake, CancellationToken ct)
    {
        int usable = packet.Length - (packet.Length % 2);
        if (usable < 2) return;
        var samples = new short[usable / 2];
        Buffer.BlockCopy(packet, 0, samples, 0, usable);

        double rms = Rms(samples);
        if (DateTime.UtcNow - lastLevel >= TimeSpan.FromMilliseconds(100))
        {
            lastLevel = DateTime.UtcNow;
            try { onLevel?.Invoke(Math.Clamp(rms * 7.0, 0, 1)); } catch { }
        }

        lock (sync)
        {
            pendingSamples.AddRange(samples);
            while (pendingSamples.Count >= FrameSamples)
            {
                var frame = pendingSamples.GetRange(0, FrameSamples).ToArray();
                pendingSamples.RemoveRange(0, FrameSamples);
                double score = PredictStreamingFrame(frame);
                // Do not add an aggressive amplitude gate here. Laptop microphones
                // can deliver perfectly intelligible speech at low RMS levels, and
                // a hard gate can prevent the pretrained wake model from ever firing.
                if (score >= threshold && DateTime.UtcNow - lastWake > TimeSpan.FromSeconds(2.5))
                {
                    lastWake = DateTime.UtcNow;
                    // Reset the feature state immediately so the same audio cannot
                    // fire repeatedly while the UI changes microphone ownership.
                    ResetUnsafe();
                    _ = DispatchWakeAsync(score, onWake, ct);
                    return;
                }
            }
        }
    }

    async Task DispatchWakeAsync(double score, Func<double, Task> onWake, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || disposed) return;
        try { await onWake(score); } catch { }
    }

    double PredictStreamingFrame(short[] frame)
    {
        // openWakeWord's reference streaming preprocessor advances the feature
        // timeline by exactly 80 ms per 1280 samples. The previous ELB implementation
        // recomputed an overlapping 1760-sample mel clip every 320 ms and appended all
        // of its mel frames, which distorted the temporal spacing expected by the
        // embedding/classifier model. That is the main reason the wake word was deaf.
        foreach (short s in frame) rawDataBuffer.Enqueue(s);
        while (rawDataBuffer.Count > MaxRawSamples) rawDataBuffer.Dequeue();

        var recent = rawDataBuffer.Skip(Math.Max(0, rawDataBuffer.Count - MelWindowSamples)).ToArray();
        if (recent.Length < 400) return 0;

        var mel = RunMel(recent);
        foreach (var row in mel)
            melSpectrogramBuffer.Add(row);
        while (melSpectrogramBuffer.Count > MaxMelFrames)
            melSpectrogramBuffer.RemoveAt(0);

        // The official implementation advances the embedding window by 8 mel frames
        // for each 80 ms audio update. For normal 1280-sample input this produces one
        // new 96-D embedding per frame.
        if (melSpectrogramBuffer.Count < EmbeddingWindowMelFrames) return 0;

        int start = melSpectrogramBuffer.Count - EmbeddingWindowMelFrames;
        var window = new float[EmbeddingWindowMelFrames][];
        for (int i = 0; i < EmbeddingWindowMelFrames; i++)
            window[i] = melSpectrogramBuffer[start + i];

        var embedding = RunEmbedding(window);
        if (embedding.Length < 96) return 0;
        featureBuffer.Enqueue(embedding);
        while (featureBuffer.Count > MaxFeatureFrames) featureBuffer.Dequeue();

        if (featureBuffer.Count < FeatureWindowFrames) return 0;
        var last = featureBuffer.Skip(featureBuffer.Count - FeatureWindowFrames).ToArray();
        double score = RunWake(last);
        if (predictionWarmupFrames > 0)
        {
            predictionWarmupFrames--;
            return 0;
        }
        return score;
    }

    float[][] RunMel(short[] samples)
    {
        string inputName = melSession!.InputMetadata.Keys.First();
        var input = new DenseTensor<float>(samples.Select(x => (float)x).ToArray(), new[] { 1, samples.Length });
        using var result = melSession.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, input) });
        var data = result.First().AsEnumerable<float>().ToArray();
        int bins = 32;
        int frames = data.Length / bins;
        var rows = new float[frames][];
        for (int i = 0; i < frames; i++)
        {
            rows[i] = new float[bins];
            for (int j = 0; j < bins; j++)
                rows[i][j] = data[i * bins + j] / 10f + 2f;
        }
        return rows;
    }

    float[] RunEmbedding(float[][] rows)
    {
        var data = new float[EmbeddingWindowMelFrames * 32];
        for (int i = 0; i < EmbeddingWindowMelFrames; i++)
            Array.Copy(rows[i], 0, data, i * 32, 32);
        var tensor = new DenseTensor<float>(data, new[] { 1, EmbeddingWindowMelFrames, 32, 1 });
        string inputName = embeddingSession!.InputMetadata.Keys.First();
        using var result = embeddingSession.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
        var output = result.First().AsEnumerable<float>().ToArray();
        if (output.Length < 96) return Array.Empty<float>();
        return output.Take(96).ToArray();
    }

    double RunWake(float[][] frames)
    {
        if (frames.Length < FeatureWindowFrames || frames.Any(f => f.Length < 96)) return 0;
        var data = new float[FeatureWindowFrames * 96];
        for (int i = 0; i < FeatureWindowFrames; i++)
            Array.Copy(frames[i], 0, data, i * 96, 96);
        var tensor = new DenseTensor<float>(data, new[] { 1, FeatureWindowFrames, 96 });
        string inputName = wakeSession!.InputMetadata.Keys.First();
        using var result = wakeSession.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
        return Math.Clamp(result.First().AsEnumerable<float>().FirstOrDefault(), 0, 1);
    }

    static double Rms(short[] samples)
    {
        if (samples.Length == 0) return 0;
        double sum = 0;
        foreach (var s in samples)
        {
            double x = s / 32768.0;
            sum += x * x;
        }
        return Math.Sqrt(sum / samples.Length);
    }

    void OnData(object? sender, WaveInEventArgs e)
    {
        if (disposed || monitorCts?.IsCancellationRequested == true) return;
        var copy = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
        audioQueue.TryAdd(copy);
    }

    public async Task StopAsync()
    {
        Task? oldTask = monitorTask;
        WaveInEvent? oldWave = waveIn;
        TaskCompletionSource<bool>? stopped = waveStoppedTcs;

        try { monitorCts?.Cancel(); } catch { }
        try { oldWave?.StopRecording(); } catch { stopped?.TrySetResult(true); }

        // Do not dispose a WaveInEvent while Windows is still delivering its
        // callbacks. Re-opening the microphone before RecordingStopped is the
        // classic cause of the next capture receiving silence or stale data.
        if (stopped is not null && !stopped.Task.IsCompleted)
        {
            try { await stopped.Task.WaitAsync(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false); } catch { }
        }

        try { oldWave?.Dispose(); } catch { }
        if (ReferenceEquals(waveIn, oldWave)) waveIn = null;
        waveStoppedTcs = null;
        while (audioQueue.TryTake(out _)) { }

        if (oldTask is not null && Task.CurrentId != oldTask.Id)
        {
            try { await oldTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        }
        if (oldTask is null || oldTask.IsCompleted || Task.CurrentId != oldTask.Id)
            monitorTask = null;

        try { monitorCts?.Dispose(); } catch { }
        monitorCts = null;
        Reset();
    }

    public void Stop()
    {
        // Synchronous compatibility path for shutdown/menu actions. Normal
        // wake->command handoff uses StopAsync() so the UI can wait for the
        // microphone driver to finish cleanly.
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
    }

    float[][] BuildFeatureSeed()
    {
        // openWakeWord initializes its feature history from roughly four seconds
        // of low-level random PCM. This prevents the first real command from
        // spending ~1.3 s waiting for 16 live embeddings before the classifier has
        // a complete time window. We generate the seed once after model loading
        // and clone it on every reset, avoiding repeated expensive initialization.
        const int seedSamples = SampleRate * 4;
        var rng = new Random(0x4A525653);
        var audio = new short[seedSamples];
        for (int i = 0; i < audio.Length; i++)
            audio[i] = (short)rng.Next(-1000, 1001);

        var spec = RunMel(audio);
        var seeds = new List<float[]>();
        for (int i = 0; i < spec.Length; i += EmbeddingStepMelFrames)
        {
            if (i + EmbeddingWindowMelFrames > spec.Length) break;
            var window = new float[EmbeddingWindowMelFrames][];
            for (int j = 0; j < EmbeddingWindowMelFrames; j++)
                window[j] = spec[i + j];
            var embedding = RunEmbedding(window);
            if (embedding.Length >= 96) seeds.Add(embedding);
        }
        return seeds.ToArray();
    }

    void ResetUnsafe()
    {
        rawDataBuffer.Clear();
        melSpectrogramBuffer.Clear();
        featureBuffer.Clear();
        if (featureSeed is not null)
        {
            foreach (var embedding in featureSeed)
                featureBuffer.Enqueue((float[])embedding.Clone());
        }
        pendingSamples.Clear();
        predictionWarmupFrames = 5;
        // Match openWakeWord's initial mel history. The upstream preprocessor
        // starts the 76-frame history at 1.0 before appending transformed mel
        // frames (the ONNX output is transformed with x/10 + 2).
        for (int i = 0; i < EmbeddingWindowMelFrames; i++)
            melSpectrogramBuffer.Add(Enumerable.Repeat(1f, 32).ToArray());
    }

    void Reset()
    {
        lock (sync)
        {
            ResetUnsafe();
            lastLevel = DateTime.MinValue;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
        lock (sync)
        {
            melSession?.Dispose();
            embeddingSession?.Dispose();
            wakeSession?.Dispose();
            melSession = null;
            embeddingSession = null;
            wakeSession = null;
        }
        audioQueue.Dispose();
    }
}
