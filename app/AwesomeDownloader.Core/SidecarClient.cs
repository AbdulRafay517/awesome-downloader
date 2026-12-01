using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AwesomeDownloader.Core;

public sealed record SidecarLaunch(
    string NodeExe, string HostScript, string DataDir, string DownloadDir, string AppExe,
    bool Packaged, string LogPath, int? BridgePort = null, bool ImportLegacyHistory = false,
    IReadOnlyDictionary<string, string>? Env = null);

public sealed class SidecarException(string message) : Exception(message);

public sealed class SidecarClient : IAsyncDisposable
{
    private const string StoppedMessage = "The download service stopped.";
    private const long MaxLogBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Stream _to;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _reader;
    private Process? _process;
    private Task _watcher = Task.CompletedTask;
    private int _nextId;
    private volatile bool _closed;

    public Task Ready => _ready.Task;

    // Raised on the reader thread. A throwing subscriber is caught and traced (Trace.TraceError)
    // so it can neither kill the reader loop nor starve the other subscribers.
    public event Action<Snapshot>? Changed;
    public event Action<CompletedDownload>? Completed;
    public event Action<string>? OpenProgressRequested;
    public event Action<SidecarError>? ErrorReported;
    // Only for clients created by Start: fires once, after the process exits and stdout is drained.
    public event Action<int>? Exited;

    public SidecarClient(Stream toSidecar, Stream fromSidecar)
    {
        _to = toSidecar;
        _reader = Task.Run(() => ReadLoopAsync(fromSidecar));
    }

    public static SidecarClient Start(SidecarLaunch launch)
    {
        var psi = new ProcessStartInfo(launch.NodeExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in new[] { launch.HostScript, "--data-dir", launch.DataDir, "--download-dir", launch.DownloadDir, "--app-exe", launch.AppExe })
            psi.ArgumentList.Add(arg);
        if (launch.Packaged) psi.ArgumentList.Add("--packaged");
        if (launch.BridgePort is { } port) { psi.ArgumentList.Add("--bridge-port"); psi.ArgumentList.Add(port.ToString()); }
        if (launch.ImportLegacyHistory) psi.ArgumentList.Add("--import-legacy-history");
        foreach (var (key, value) in launch.Env ?? new Dictionary<string, string>()) psi.Environment[key] = value;

        var process = Process.Start(psi) ?? throw new SidecarException("The download service could not start.");
        var client = new SidecarClient(process.StandardInput.BaseStream, process.StandardOutput.BaseStream) { _process = process };
        var stderr = Task.Run(() => DrainStderrAsync(process.StandardError, launch.LogPath));
        client._watcher = client.WatchExitAsync(process, stderr);
        return client;
    }

    public async Task<JsonElement> CallAsync(string method, object? parameters = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        // The reader sets _closed before it drains _pending, so this check cannot miss a late call.
        if (_closed) { _pending.TryRemove(id, out _); throw new SidecarException(StoppedMessage); }
        using var reg = ct.Register(() => { if (_pending.TryRemove(id, out var p)) p.TrySetCanceled(ct); });
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters }, Json);
            var line = new byte[body.Length + 1];
            body.CopyTo(line, 0);
            line[^1] = (byte)'\n';
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // ct is deliberately not passed here: a cancelled partial write would corrupt the next request line.
                await _to.WriteAsync(line).ConfigureAwait(false);
                await _to.FlushAsync().ConfigureAwait(false);
            }
            finally { _writeLock.Release(); }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            _pending.TryRemove(id, out _);
            throw new SidecarException(StoppedMessage);
        }
        catch { _pending.TryRemove(id, out _); throw; }
        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task<T> CallAsync<T>(string method, object? parameters = null, CancellationToken ct = default)
        => (await CallAsync(method, parameters, ct).ConfigureAwait(false)).Deserialize<T>(Json)!;

    // engine.updateSettings returns the whole snapshot {downloads, settings}, not the settings.
    public async Task<Settings> UpdateSettingsAsync(object patch, CancellationToken ct = default)
        => (await CallAsync("settings", patch, ct).ConfigureAwait(false)).GetProperty("settings").Deserialize<Settings>(Json)!;

    public async Task ShutdownAsync(TimeSpan timeout)
    {
        try { await CallAsync("shutdown").WaitAsync(timeout).ConfigureAwait(false); }
        catch (Exception e) when (e is SidecarException or TimeoutException) { }
        if (_process is not { } p) return;
        try { await p.WaitForExitAsync().WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException) { try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        await _watcher.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try { await _to.DisposeAsync().ConfigureAwait(false); } catch (IOException) { }
        if (_process is { } p)
        {
            try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false); }
            catch (TimeoutException) { try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
            await _watcher.ConfigureAwait(false);
            p.Dispose();
        }
    }

    private async Task ReadLoopAsync(Stream from)
    {
        try
        {
            using var reader = new StreamReader(from, new UTF8Encoding(false));
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                try { Dispatch(line); }
                catch (Exception e) { Trace.TraceError("SidecarClient skipped an unusable line: " + e.Message); }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        finally
        {
            _closed = true;
            var stopped = new SidecarException(StoppedMessage);
            foreach (var id in _pending.Keys)
                if (_pending.TryRemove(id, out var tcs)) tcs.TrySetException(stopped);
            _ready.TrySetException(stopped);
        }
    }

    private void Dispatch(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        if (root.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var id))
        {
            if (!_pending.TryRemove(id, out var tcs)) return;
            if (root.TryGetProperty("error", out var err))
                tcs.TrySetException(new SidecarException(
                    err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString()! : "Request failed."));
            else
                tcs.TrySetResult(root.TryGetProperty("result", out var res) ? res.Clone() : JsonDocument.Parse("null").RootElement);
        }
        else if (root.TryGetProperty("event", out var ev))
        {
            root.TryGetProperty("data", out var data);
            switch (ev.GetString())
            {
                case "ready": _ready.TrySetResult(); break;
                case "change": Raise(Changed, data.Deserialize<Snapshot>(Json)); break;
                case "complete": Raise(Completed, data.Deserialize<CompletedDownload>(Json)); break;
                case "openProgress": Raise(OpenProgressRequested, data.GetProperty("id").GetString()); break;
                case "error": Raise(ErrorReported, data.Deserialize<SidecarError>(Json)); break;
            }
        }
    }

    private static void Raise<T>(Action<T>? handlers, T? arg)
    {
        if (handlers is null || arg is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<T>>())
        {
            try { handler(arg); }
            catch (Exception e) { Trace.TraceError("SidecarClient event subscriber threw: " + e); }
        }
    }

    private async Task WatchExitAsync(Process process, Task stderr)
    {
        await _reader.ConfigureAwait(false);
        await stderr.ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        Raise(Exited, process.ExitCode);
    }

    private static async Task DrainStderrAsync(StreamReader stderr, string logPath)
    {
        StreamWriter? log = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            var mode = File.Exists(logPath) && new FileInfo(logPath).Length > MaxLogBytes ? FileMode.Create : FileMode.Append;
            log = new StreamWriter(new FileStream(logPath, mode, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // Keep draining even if the log is unusable, or a full stderr pipe would stall the child.
        while (await stderr.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            try { if (log is not null) await log.WriteLineAsync(line).ConfigureAwait(false); }
            catch (IOException) { log = null; }
        }
        if (log is not null) await log.DisposeAsync().ConfigureAwait(false);
    }
}
