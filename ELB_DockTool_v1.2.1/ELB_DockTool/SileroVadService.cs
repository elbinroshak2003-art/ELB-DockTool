using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;

namespace ELB_DockTool;

/// <summary>Offline Silero VAD v6 ONNX wrapper for 16 kHz mono PCM.</summary>
public sealed class SileroVadService : IDisposable
{
    readonly string modelPath;
    InferenceSession? session;
    float[] state = new float[2 * 1 * 128];
    float[] context = new float[64];
    bool disposed;
    readonly object streamingLock = new();
    float[] streamingRemainder = Array.Empty<float>();
    bool streamingSpeechStarted;
    double streamingSpeechMs;
    double streamingSilenceMs;

    public SileroVadService(string modelPath) => this.modelPath = modelPath;
    public bool IsInstalled => File.Exists(modelPath) && new FileInfo(modelPath).Length > 500_000;

    public void Load()
    {
        if (disposed) throw new ObjectDisposedException(nameof(SileroVadService));
        if (!IsInstalled) throw new FileNotFoundException("Silero VAD model is not installed.", modelPath);
        session ??= new InferenceSession(modelPath, new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 });
    }


    /// <summary>Starts a stateful streaming VAD pass. Feed 16 kHz mono PCM16 chunks to ProcessStreamingPcm16.</summary>
    public void StartStreaming()
    {
        Load();
        lock (streamingLock)
        {
            Reset();
            streamingRemainder = Array.Empty<float>();
            streamingSpeechStarted = false;
            streamingSpeechMs = 0;
            streamingSilenceMs = 0;
        }
    }

    /// <summary>Processes microphone PCM16 and returns true when speech has started and trailing silence reached the requested duration.</summary>
    public bool ProcessStreamingPcm16(byte[] buffer, int offset, int bytes, float threshold = 0.50f, int minSpeechMs = 250, int endSilenceMs = 700)
    {
        if (bytes <= 0) return false;
        lock (streamingLock)
        {
            int usableBytes = Math.Min(bytes, buffer.Length - offset);
            usableBytes -= usableBytes % 2;
            if (usableBytes <= 0) return false;
            int sampleCount = usableBytes / 2;
            var incoming = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                short sample = BitConverter.ToInt16(buffer, offset + i * 2);
                incoming[i] = sample / 32768f;
            }
            if (streamingRemainder.Length > 0)
            {
                var combined = new float[streamingRemainder.Length + incoming.Length];
                Array.Copy(streamingRemainder, combined, streamingRemainder.Length);
                Array.Copy(incoming, 0, combined, streamingRemainder.Length, incoming.Length);
                incoming = combined;
            }

            const int chunk = 512;
            int usable = incoming.Length - (incoming.Length % chunk);
            for (int pos = 0; pos < usable; pos += chunk)
            {
                var x = new float[chunk];
                Array.Copy(incoming, pos, x, 0, chunk);
                float probability = Predict(x);
                double chunkMs = chunk * 1000.0 / 16000.0;
                if (probability >= threshold)
                {
                    streamingSpeechStarted = true;
                    streamingSpeechMs += chunkMs;
                    streamingSilenceMs = 0;
                }
                else if (streamingSpeechStarted)
                {
                    streamingSilenceMs += chunkMs;
                }
            }
            int leftover = incoming.Length - usable;
            streamingRemainder = leftover > 0 ? incoming[^leftover..] : Array.Empty<float>();
            return streamingSpeechStarted && streamingSpeechMs >= minSpeechMs && streamingSilenceMs >= endSilenceMs;
        }
    }

    public bool StreamingSpeechStarted { get { lock (streamingLock) return streamingSpeechStarted; } }
    public double StreamingSilenceMs { get { lock (streamingLock) return streamingSilenceMs; } }

    public List<(double Start, double End)> GetSpeechSegments(string wavPath, float threshold = 0.5f, int minSpeechMs = 250, int minSilenceMs = 450, int padMs = 180)
    {
        Load(); Reset();
        var samples = ReadPcm16Mono16k(wavPath);
        var probs = new List<float>();
        const int chunk = 512;
        for (int offset = 0; offset < samples.Length; offset += chunk)
        {
            var x = new float[chunk];
            int take = Math.Min(chunk, samples.Length - offset);
            Array.Copy(samples, offset, x, 0, take);
            probs.Add(Predict(x));
        }
        return Decode(probs, threshold, minSpeechMs, minSilenceMs, padMs, samples.Length / 16000.0);
    }

    float Predict(float[] chunk)
    {
        var input = new float[64 + 512];
        Array.Copy(context, 0, input, 0, 64);
        Array.Copy(chunk, 0, input, 64, 512);
        var inputTensor = new DenseTensor<float>(input, new[] { 1, input.Length });
        var stateTensor = new DenseTensor<float>(state, new[] { 2, 1, 128 });
        var srTensor = new DenseTensor<long>(new long[] { 16000 }, Array.Empty<int>());
        using var results = session!.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("input", inputTensor),
            NamedOnnxValue.CreateFromTensor("state", stateTensor),
            NamedOnnxValue.CreateFromTensor("sr", srTensor)
        });
        var arr = results.ToArray();
        float p = arr[0].AsEnumerable<float>().First();
        var nextState = arr[1].AsEnumerable<float>().ToArray();
        Array.Copy(nextState, state, Math.Min(state.Length, nextState.Length));
        Array.Copy(input, input.Length - 64, context, 0, 64);
        return p;
    }

    static List<(double Start, double End)> Decode(List<float> probs, float threshold, int minSpeechMs, int minSilenceMs, int padMs, double duration)
    {
        const double chunkSec = 512.0 / 16000.0;
        var result = new List<(double Start, double End)>();
        double? start = null; double silence = 0;
        for (int i = 0; i < probs.Count; i++)
        {
            bool speech = probs[i] >= threshold;
            double t0 = i * chunkSec, t1 = Math.Min(duration, (i + 1) * chunkSec);
            if (speech)
            {
                if (!start.HasValue) start = t0;
                silence = 0;
            }
            else if (start.HasValue)
            {
                silence += t1 - t0;
                if (silence * 1000 >= minSilenceMs)
                {
                    double end = t1 - silence;
                    if ((end - start.Value) * 1000 >= minSpeechMs)
                        result.Add((Math.Max(0, start.Value - padMs / 1000.0), Math.Min(duration, end + padMs / 1000.0)));
                    start = null; silence = 0;
                }
            }
        }
        if (start.HasValue)
        {
            double end = duration;
            if ((end - start.Value) * 1000 >= minSpeechMs)
                result.Add((Math.Max(0, start.Value - padMs / 1000.0), end));
        }
        return Merge(result);
    }

    static List<(double Start, double End)> Merge(List<(double Start, double End)> input)
    {
        var output = new List<(double Start, double End)>();
        foreach (var s in input.OrderBy(x => x.Start))
        {
            if (output.Count == 0 || s.Start > output[^1].End + 0.12) output.Add(s);
            else output[^1] = (Start: output[^1].Start, End: Math.Max(output[^1].End, s.End));
        }
        return output;
    }

    static float[] ReadPcm16Mono16k(string path)
    {
        using var reader = new WaveFileReader(path);
        if (reader.WaveFormat.SampleRate != 16000 || reader.WaveFormat.Channels != 1)
            throw new InvalidOperationException("Silero VAD requires 16 kHz mono audio.");
        var provider = reader.ToSampleProvider();
        var samples = new float[reader.SampleCount];
        int read = provider.Read(samples, 0, samples.Length);
        return samples[..read];
    }

    void Reset() { Array.Clear(state); Array.Clear(context); }
    public void Dispose() { if (disposed) return; disposed = true; session?.Dispose(); session = null; }
}
