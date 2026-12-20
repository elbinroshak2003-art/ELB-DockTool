using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ELB_DockTool;

public sealed class JarvisChatService : IDisposable
{
    readonly string appChatDirectory;
    readonly string chatBridgeScript;
    readonly string voiceRoot;
    readonly string pythonPathFile;
    readonly string legacyVenvPython;
    readonly Func<string>? configuredPython;

    Process? chatServerProcess;
    StreamWriter? chatServerInput;
    readonly object chatLock = new();
    TaskCompletionSource<bool>? chatServerReady;
    TaskCompletionSource<(bool Success, string Answer, string Error)>? pendingRequest;
    bool chatServerStarting;
    string chatServerError = "";
    bool disposed;

    public JarvisChatService(Func<string>? configuredPython = null)
    {
        appChatDirectory = Path.Combine(AppContext.BaseDirectory, "JARVIS", "Chat");
        chatBridgeScript = Path.Combine(appChatDirectory, "chatbot_bridge.py");
        voiceRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ELB-DockTool", "JARVIS", "Voice");
        pythonPathFile = Path.Combine(voiceRoot, "python_path.txt");
        legacyVenvPython = Path.Combine(voiceRoot, "venv", "Scripts", "python.exe");
        this.configuredPython = configuredPython;
    }

    public bool IsInstalled => File.Exists(chatBridgeScript) && !string.IsNullOrWhiteSpace(ReadPythonPath());

    public async Task<(bool Success, string Answer, string Error)> AskAsync(
        string question,
        string conversationContext,
        string geminiKey,
        string geminiModel,
        string groundingContext,
        CancellationToken ct)
    {
        if (disposed) return (false, "", "JARVIS Chat service is closed.");
        if (!File.Exists(chatBridgeScript)) return (false, "", "JARVIS Chat bridge is missing from this build.");

        var ready = await EnsureChatServerAsync(ct).ConfigureAwait(false);
        if (!ready.Success) return (false, "", ready.Error);

        var tcs = new TaskCompletionSource<(bool Success, string Answer, string Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (chatLock)
        {
            if (pendingRequest is not null)
                return (false, "", "JARVIS Chat is already processing another request.");
            pendingRequest = tcs;
        }

        try
        {
            var payload = new
            {
                question = question ?? "",
                conversation_context = conversationContext ?? "",
                api_key_gemini = geminiKey ?? "",
                model_gemini = string.IsNullOrWhiteSpace(geminiModel) ? "gemini-3.8-flash" : geminiModel,
                grounding_context = groundingContext ?? ""
            };
            string json = JsonSerializer.Serialize(payload);
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            lock (chatLock)
            {
                if (chatServerInput is null)
                    return (false, "", "JARVIS Chat worker input is unavailable.");
                chatServerInput.WriteLine("ASK:" + encoded);
                chatServerInput.Flush();
            }
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            lock (chatLock) pendingRequest?.TrySetResult((false, "", "Could not send the JARVIS Chat request: " + ex.Message));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (chatLock)
            {
                if (ReferenceEquals(pendingRequest, tcs)) pendingRequest = null;
            }
        }
    }

    async Task<(bool Success, string Error)> EnsureChatServerAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> ready;
        bool startWorker = false;
        lock (chatLock)
        {
            if (chatServerProcess is { HasExited: false } && chatServerReady is not null)
                ready = chatServerReady;
            else if (chatServerStarting && chatServerReady is not null)
                ready = chatServerReady;
            else
            {
                chatServerStarting = true;
                chatServerError = "";
                chatServerReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                ready = chatServerReady;
                startWorker = true;
            }
        }

        if (!startWorker)
            return await WaitForServerReadyAsync(ready, cancellationToken).ConfigureAwait(false);

        string python = ReadPythonPath();
        if (string.IsNullOrWhiteSpace(python) || !File.Exists(python))
        {
            lock (chatLock) chatServerStarting = false;
            return (false, "JARVIS_PYTHON_PATH_MISSING");
        }

        var psi = new ProcessStartInfo
        {
            FileName = python,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WorkingDirectory = appChatDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add(chatBridgeScript);
        psi.ArgumentList.Add("server");

        try
        {
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!process.Start()) throw new InvalidOperationException("Could not start the JARVIS Chat worker.");
            process.Exited += (_, _) => HandleChatServerExit();
            lock (chatLock)
            {
                chatServerProcess = process;
                chatServerInput = process.StandardInput;
            }
            _ = ReadChatServerOutputAsync(process.StandardOutput);
            _ = ReadChatServerErrorAsync(process.StandardError);
            return await WaitForServerReadyAsync(ready, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (chatLock)
            {
                chatServerStarting = false;
                chatServerReady?.TrySetResult(false);
                try { chatServerProcess?.Dispose(); } catch { }
                chatServerProcess = null;
                chatServerInput = null;
            }
            return (false, "Could not start JARVIS Chat: " + ex.Message);
        }
    }

    async Task<(bool Success, string Error)> WaitForServerReadyAsync(TaskCompletionSource<bool> ready, CancellationToken ct)
    {
        try
        {
            bool ok = await ready.Task.WaitAsync(ct).ConfigureAwait(false);
            if (ok) return (true, "");
            lock (chatLock)
            {
                if (!string.IsNullOrWhiteSpace(chatServerError))
                    return (false, "JARVIS Chat worker could not become ready. " + chatServerError);
            }
            return (false, "JARVIS Chat worker could not become ready.");
        }
        catch (OperationCanceledException) { throw; }
    }

    async Task ReadChatServerOutputAsync(StreamReader reader)
    {
        try
        {
            while (true)
            {
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                line = line.Trim();
                if (string.IsNullOrWhiteSpace(line)) continue;

                if (line.Equals("CHAT_READY", StringComparison.OrdinalIgnoreCase))
                {
                    lock (chatLock)
                    {
                        chatServerStarting = false;
                        chatServerReady?.TrySetResult(true);
                    }
                    continue;
                }
                if (line.StartsWith("CHAT_ANSWER:", StringComparison.OrdinalIgnoreCase))
                {
                    string payload = line["CHAT_ANSWER:".Length..].Trim();
                    try
                    {
                        string answer = Encoding.UTF8.GetString(Convert.FromBase64String(payload)).Trim();
                        lock (chatLock) pendingRequest?.TrySetResult((!string.IsNullOrWhiteSpace(answer), answer, ""));
                    }
                    catch
                    {
                        lock (chatLock) pendingRequest?.TrySetResult((false, "", "JARVIS Chat returned an invalid answer."));
                    }
                    continue;
                }
                if (line.StartsWith("CHAT_ERROR:", StringComparison.OrdinalIgnoreCase))
                {
                    string payload = line["CHAT_ERROR:".Length..].Trim();
                    try
                    {
                        string error = Encoding.UTF8.GetString(Convert.FromBase64String(payload)).Trim();
                        lock (chatLock) pendingRequest?.TrySetResult((false, "", error));
                    }
                    catch
                    {
                        lock (chatLock) pendingRequest?.TrySetResult((false, "", "JARVIS Chat returned an invalid error."));
                    }
                }
            }
        }
        catch { }
        finally { HandleChatServerExit(); }
    }

    async Task ReadChatServerErrorAsync(StreamReader reader)
    {
        try
        {
            while (true)
            {
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                line = line.Trim();
                if (line.StartsWith("CHAT_DEPENDENCY_ERROR:", StringComparison.OrdinalIgnoreCase))
                {
                    lock (chatLock) chatServerError = line;
                }
            }
        }
        catch { }
    }

    void HandleChatServerExit()
    {
        lock (chatLock)
        {
            chatServerStarting = false;
            chatServerReady?.TrySetResult(false);
            string error = string.IsNullOrWhiteSpace(chatServerError)
                ? "JARVIS Chat worker stopped."
                : "JARVIS Chat worker failed to start. " + chatServerError;
            pendingRequest?.TrySetResult((false, "", error));
            try { chatServerInput?.Dispose(); } catch { }
            chatServerInput = null;
            try { chatServerProcess?.Dispose(); } catch { }
            chatServerProcess = null;
        }
    }

    string ReadPythonPath()
    {
        try
        {
            string configured = configuredPython?.Invoke() ?? "";
            configured = configured.Trim().Trim('"');
            if (File.Exists(configured)) return configured;
        }
        catch { }
        try
        {
            string saved = File.ReadAllText(pythonPathFile).Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(saved) && File.Exists(saved)) return saved;
        }
        catch { }
        try
        {
            if (File.Exists(legacyVenvPython)) return legacyVenvPython;
        }
        catch { }
        return "";
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lock (chatLock)
        {
            try { chatServerInput?.WriteLine("EXIT"); chatServerInput?.Flush(); } catch { }
            try { if (chatServerProcess is { HasExited: false }) chatServerProcess.Kill(true); } catch { }
            try { chatServerInput?.Dispose(); } catch { }
            try { chatServerProcess?.Dispose(); } catch { }
            chatServerInput = null;
            chatServerProcess = null;
            pendingRequest?.TrySetResult((false, "", "JARVIS Chat service is closed."));
        }
    }
}
