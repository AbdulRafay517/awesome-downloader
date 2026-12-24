using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwesomeDownloader.Core.Backend;

// LocalAppData/RoamingAppData default to the real folders; tests must always point them at temp dirs.
public sealed record BackendOptions(string DataDir, string DownloadDir, string AppExe, bool Packaged, string ResourcesRoot, ToolPaths Tools,
    int BridgePort = 17843, bool ImportLegacyHistory = false, string? LocalAppData = null, string? RoamingAppData = null)
{
    internal string RegistryRoot { get; init; } = "Software";
    internal IPAddress? TorrentListenAddress { get; init; }
}

public sealed class BackendException(string message, Exception? inner = null) : Exception(message, inner);

// In-process port of sidecar/host.mjs: the engines, the browser bridge and browser integration behind the call/event surface
// SidecarClient used to give the UI.
public sealed class BackendHost : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(15);

    private readonly BackendOptions _o;
    private readonly DownloadEngine _engine;
    private readonly IntegrationContext _ctx;
    private readonly string _integrationRoot;
    private readonly string _firefoxPath;
    private readonly Func<string, string?> _env;
    private readonly TaskCompletionSource _uiReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly object _gate = new();
    // Serializes snapshot build + delivery so an older snapshot can never reach subscribers after a newer one. Taken before
    // the engine's and this host's _gate, never while holding them (the engine raises Changed outside its lock).
    private readonly object _raiseGate = new();
    private Bridge? _bridge;
    // Null when torrents.json could not be loaded; _torrentError says why.
    private TorrentEngine? _torrents;
    private string _torrentError = "";
    private readonly ConcurrentQueue<SidecarError> _pendingErrors = new();
    private readonly ConcurrentQueue<CompletedDownload> _pendingCompleted = new();
    private IReadOnlyList<BrowserInfo> _browsers = [];
    private string _connectionError = "";
    private Timer? _scan;
    private Task? _shutdown;

    public event Action<Snapshot>? Changed;
    public event Action<CompletedDownload>? Completed;
    public event Action<string>? OpenProgressRequested;
    public event Action<SidecarError>? ErrorReported;

    private BackendHost(BackendOptions o, DownloadEngine engine, string integrationRoot)
    {
        _o = o;
        _engine = engine;
        _integrationRoot = integrationRoot;
        _firefoxPath = Path.Combine(o.DataDir, "NativeMessaging", "firefox-extension");
        var local = o.LocalAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _env = name => name == "LOCALAPPDATA" ? local : Environment.GetEnvironmentVariable(name);
        _ctx = new IntegrationContext(o.DataDir, integrationRoot, local, RoamingOf(o)) { RegistryRoot = o.RegistryRoot };
    }

    private static string RoamingOf(BackendOptions o) => o.RoamingAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    public static async Task<BackendHost> StartAsync(BackendOptions o)
    {
        Directory.CreateDirectory(o.DataDir);
        // Opt-in: an isolated data dir must never resume the real profile's downloads.
        if (o.ImportLegacyHistory) ImportLegacyHistory(Path.Combine(RoamingOf(o), "Awesome Downloader", "downloads.json"), Path.Combine(o.DataDir, "downloads.json"));

        var engine = await DownloadEngine.StartAsync(o.DataDir, o.DownloadDir, o.Tools);
        var integrationRoot = o.Packaged ? Path.Combine(o.DataDir, "BrowserIntegration") : o.ResourcesRoot;
        var host = new BackendHost(o, engine, integrationRoot);
        try
        {
            try { host._bridge = await Bridge.StartAsync(o.DataDir, o.BridgePort, host.OnBrowserDownloadAsync, engine.YouTube); }
            // Shown once the UI is ready, so the dialog has a window to land on.
            catch (Exception e) { host._pendingErrors.Enqueue(new SidecarError("Browser connection unavailable", e.Message)); }

            try { host._torrents = await TorrentEngine.StartAsync(o.DataDir, listenAddress: o.TorrentListenAddress); }
            catch (Exception e)
            {
                host._torrentError = e.Message;
                host._pendingErrors.Enqueue(new SidecarError("Torrents unavailable", e.Message));
            }
            // Before the rest of the start: torrents carry on by themselves, so one can finish at any time from here.
            if (host._torrents is { } torrents)
            {
                torrents.Changed += host.RaiseChanged;
                torrents.Completed += r => host.TorrentCompleted(new CompletedDownload(r.Id, r.Name, torrents.Snapshot().FirstOrDefault(t => t.Id == r.Id)?.Path));
            }

            if (o.Packaged)
            {
                BrowserIntegration.CopyTree(Path.Combine(o.ResourcesRoot, "extension"), Path.Combine(integrationRoot, "extension"));
                // Windows locks a running connector: leave an identical one untouched, and keep a locked outdated one until next start.
                BrowserIntegration.CopyTree(Path.Combine(o.ResourcesRoot, "integration"), Path.Combine(integrationRoot, "integration"), BrowserIntegration.CopyIfChanged,
                    bestEffort: true);
            }
            Directory.CreateDirectory(Path.Combine(integrationRoot, "integration"));
            await File.WriteAllTextAsync(Path.Combine(integrationRoot, "integration", "desktop-launch.json"),
                new JsonObject { ["executable"] = o.AppExe, ["args"] = new JsonArray("--browser-download") }.ToJsonString());

            await host.ConnectBrowsersAsync();
            engine.Changed += host.RaiseChanged;
            engine.Completed += d => Raise(host.Completed, new CompletedDownload(d.Id, d.Filename, d.Path));
            host._scan = new Timer(_ => _ = host.RescanAsync(), null, ScanInterval, ScanInterval);
            return host;
        }
        catch
        {
            // Bounded: a hung dispose must not keep the "could not start" message from showing.
            await host.ShutdownAsync(TimeSpan.FromSeconds(5));
            throw;
        }
    }

    private static void ImportLegacyHistory(string source, string target)
    {
        try
        {
            using var from = File.OpenRead(source);
            using var to = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            from.CopyTo(to);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (IOException e) when (e.HResult == unchecked((int)0x80070050)) { /* ERROR_FILE_EXISTS: never overwrite current history. */ }
    }

    private async Task<string[]> OnBrowserDownloadAsync(JsonElement payload)
    {
        await _uiReady.Task;
        var data = JsonNode.Parse(payload.GetRawText())!.AsObject();
        data["reviewOnly"] = data["startNow"]?.GetValueKind() != JsonValueKind.True && _engine.Settings.ConfirmBrowserDownloads;
        data["reuseActive"] = true;
        var ids = await _engine.AddAsync(JsonSerializer.SerializeToElement(data, Json));
        Raise(OpenProgressRequested, ids[0]);
        return ids;
    }

    public async Task<JsonElement> CallAsync(string method, object? parameters = null, CancellationToken ct = default)
    {
        var p = parameters is JsonElement element ? element : JsonSerializer.SerializeToElement(parameters, Json);
        object? result;
        // Off the caller's (UI) thread: browser scans and registry writes are synchronous I/O.
        try { result = await Task.Run(() => DispatchAsync(method, p), ct).WaitAsync(ct); }
        catch (Exception e) when (e is not (BackendException or OperationCanceledException)) { throw new BackendException(e.Message, e); }
        return result is JsonElement json ? json : JsonSerializer.SerializeToElement(result, Json);
    }

    public async Task<T> CallAsync<T>(string method, object? parameters = null, CancellationToken ct = default)
        => (await CallAsync(method, parameters, ct).ConfigureAwait(false)).Deserialize<T>(Json)!;

    // engine.updateSettings returns the whole snapshot {downloads, settings}, not the settings.
    public async Task<Settings> UpdateSettingsAsync(object patch, CancellationToken ct = default)
        => (await CallAsync("settings", patch, ct).ConfigureAwait(false)).GetProperty("settings").Deserialize<Settings>(Json)!;

    private async Task<object?> DispatchAsync(string method, JsonElement p)
    {
        switch (method)
        {
            case "snapshot": return SnapshotJson();
            case "add": return await _engine.AddAsync(p);
            case "review": return await _engine.ReviewAsync(p);
            case "action":
                var (id, action) = (Str(p, "id"), Str(p, "action"));
                if (action is "open" or "openWith" or "reveal") throw new InvalidOperationException("This action is handled by the desktop app.");
                if (!_engine.Downloads.Any(d => d.Id == id)) throw new InvalidOperationException("Download not found.");
                await _engine.ActionAsync(id!, action ?? "");
                return null;
            case "settings": return await _engine.UpdateSettingsAsync(p);
            case "integration":
                await ConnectBrowsersAsync();
                return IntegrationInfo();
            case "registerBrowser": return await Locked(() => BrowserIntegration.RegisterBrowserAsync(Str(p, "browser") ?? "", Str(p, "extensionId") ?? "", _ctx));
            case "browserSetup": return await BrowserSetupAsync(Str(p, "action"), Str(p, "browser"));
            case "uiReady":
                _uiReady.TrySetResult();
                while (_pendingErrors.TryDequeue(out var error)) Raise(ErrorReported, error);
                while (_pendingCompleted.TryDequeue(out var done)) Raise(Completed, done);
                return null;
            case "torrentInspect": return await Torrents().InspectAsync(p);
            case "torrentAdd": return await Torrents().AddAsync(p);
            case "torrentAction":
                await Torrents().ActionAsync(Str(p, "id") ?? "", Str(p, "action") ?? "", p);
                return null;
            case "torrentDetails": return await Torrents().DetailsAsync(Str(p, "id") ?? "");
            case "torrentSettings": return await Torrents().UpdateOptionsAsync(p);
            default: throw new BackendException($"Unknown method: {method}");
        }
    }

    private TorrentEngine Torrents() => _torrents ?? throw new BackendException(_torrentError);

    private async Task<object> BrowserSetupAsync(string? action, string? browser)
    {
        if (action == "store")
        {
            if (!BrowserIntegration.StoreBrowser(browser)) throw new InvalidOperationException("Store setup is unavailable for this browser.");
            await Locked(() => BrowserIntegration.RegisterBrowserAsync(browser!, BrowserIntegration.ExtensionId, _ctx));
            return BrowserIntegration.OpenExtensionStore(browser!, _env);
        }
        if (action == "open") return BrowserIntegration.OpenBrowser(browser ?? "", _env);
        if (action is not ("prepare" or "folder")) throw new InvalidOperationException("Unknown browser setup action.");
        var firefox = browser == "Firefox";
        if (firefox && (action == "prepare" || !Path.Exists(_firefoxPath)))
        {
            await Locked(async () =>
            {
                await BrowserIntegration.RegisterBrowserAsync(browser!, BrowserIntegration.FirefoxId, _ctx);
                if (action == "prepare") await ScanAsync();
                return true;
            });
        }
        return new { extensionPath = firefox ? _firefoxPath : Path.Combine(_integrationRoot, "extension") };
    }

    // ponytail: one semaphore serializes every scan and registration, so the timer and a UI request never race on the same
    // manifest or registry key.
    private async Task<T> Locked<T>(Func<Task<T>> work)
    {
        await _scanLock.WaitAsync();
        try { return await work(); }
        finally { _scanLock.Release(); }
    }

    private Task ConnectBrowsersAsync() => Locked(async () => { await ScanAsync(); return true; });

    // Caller holds _scanLock.
    private async Task ScanAsync()
    {
        try
        {
            var inspected = await BrowserIntegration.ConnectInstalledBrowsersAsync(_ctx, includeSetupState: true);
            var browsers = BrowserIntegration.Names.Select(name =>
            {
                var executable = BrowserIntegration.FindBrowserExecutable(name, _env);
                var scan = inspected.FirstOrDefault(b => b.Browser == name);
                return new BrowserInfo(name, executable is not null, scan?.Connected == true,
                    scan?.Connected == true ? "connected" : scan?.SetupState ?? "missing", scan?.Connected == true ? scan.Profiles : 0, executable,
                    BrowserIntegration.ExtensionPage(name), BrowserIntegration.StoreBrowser(name) ? BrowserIntegration.StoreUrl : null,
                    name == "Firefox" ? _firefoxPath : Path.Combine(_integrationRoot, "extension"));
            }).ToList();
            lock (_gate) { _browsers = browsers; _connectionError = ""; }
        }
        catch (Exception e) { lock (_gate) _connectionError = e.Message; }
    }

    private async Task RescanAsync()
    {
        if (Volatile.Read(ref _shutdown) is not null) return;
        // Timer ticks that arrive while a scan is still running are dropped rather than queued.
        if (!await _scanLock.WaitAsync(0)) return;
        try { await ScanAsync(); }
        finally { _scanLock.Release(); }
        RaiseChanged();
    }

    private Integration IntegrationInfo()
    {
        lock (_gate)
            return new Integration(_bridge?.Port, _browsers, _connectionError, Path.Combine(_integrationRoot, "extension"),
                Path.Combine(_integrationRoot, "integration"), _o.Packaged, _o.AppExe);
    }

    private JsonElement SnapshotJson()
    {
        var snapshot = JsonNode.Parse(_engine.Snapshot().GetRawText())!.AsObject();
        snapshot["integration"] = JsonSerializer.SerializeToNode(IntegrationInfo(), Json);
        snapshot["torrents"] = JsonSerializer.SerializeToNode(_torrents?.Snapshot() ?? [], Json);
        snapshot["torrentSettings"] = JsonSerializer.SerializeToNode(_torrents?.Options, Json);
        return JsonSerializer.SerializeToElement(snapshot, Json);
    }

    // Kept for uiReady while nobody listens yet.
    private void TorrentCompleted(CompletedDownload done)
    {
        if (Completed is null) _pendingCompleted.Enqueue(done);
        else Raise(Completed, done);
    }

    private void RaiseChanged()
    {
        if (Changed is null) return;
        lock (_raiseGate)
        {
            try { Raise(Changed, SnapshotJson().Deserialize<Snapshot>(Json)!); }
            catch (Exception e) { Trace.TraceError("BackendHost could not build a snapshot: " + e); }
        }
    }

    // A throwing subscriber is traced, never propagated, and never starves the others.
    private static void Raise<T>(Action<T>? handlers, T arg)
    {
        foreach (var handler in handlers?.GetInvocationList().Cast<Action<T>>() ?? [])
        {
            try { handler(arg); }
            catch (Exception e) { Trace.TraceError("BackendHost event subscriber threw: " + e); }
        }
    }

    private static string? Str(JsonElement p, string key) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Returns when the bridge and both engines have closed, or when the timeout passes (shutdown keeps going in the background).
    public async Task ShutdownAsync(TimeSpan timeout)
    {
        lock (_gate) _shutdown ??= ShutdownCoreAsync();
        try { await _shutdown.WaitAsync(timeout); }
        catch (TimeoutException) { Trace.TraceError($"BackendHost shutdown did not finish within {timeout}."); }
    }

    private async Task ShutdownCoreAsync()
    {
        if (_scan is not null) await _scan.DisposeAsync();
        // Release bridge requests parked on the UI so the bridge can close.
        _uiReady.TrySetException(new InvalidOperationException("Desktop app is shutting down."));
        _ = _uiReady.Task.Exception;
        // Concurrent: a slow bridge request (e.g. /formats) must not starve engine cleanup.
        var bridge = Task.Run(async () => { if (_bridge is not null) await _bridge.DisposeAsync(); });
        var engine = Task.Run(async () => await _engine.DisposeAsync());
        var torrents = Task.Run(async () => { if (_torrents is not null) await _torrents.DisposeAsync(); });
        await Task.WhenAll(bridge, engine, torrents).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (bridge.Exception is { } b) Trace.TraceError("bridge close failed: " + b.InnerException?.Message);
        if (engine.Exception is { } en) Trace.TraceError("engine close failed: " + en.InnerException?.Message);
        if (torrents.Exception is { } t) Trace.TraceError("torrent engine close failed: " + t.InnerException?.Message);
    }

    public async ValueTask DisposeAsync() => await ShutdownAsync(Timeout.InfiniteTimeSpan);
}
