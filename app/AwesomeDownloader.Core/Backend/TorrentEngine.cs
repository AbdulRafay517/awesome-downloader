using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.PiecePicking;
using MonoTorrent.Trackers;
using ReusableTasks;

namespace AwesomeDownloader.Core.Backend;

// Concurrency rule: every write to the records, _entries, _failures and the flags below happens under _gate. I/O, event
// handlers and MonoTorrent calls that do work never run under it. A record's status says what should be happening; Tick
// starts or stops the torrent to match, one job per torrent at a time. Actions change the status while no job is running.
internal sealed partial class TorrentEngine : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Downloading = ["metadata", "checking", "downloading"];
    // How long a stop may wait for trackers to answer the final announce.
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private sealed class Entry(TorrentRecord record)
    {
        public TorrentRecord Record { get; } = record;
        public IReadOnlyList<TorrentFileInfo> Files { get; set; } = [];
        public TorrentManager? Manager { get; set; }
        public Task? Job { get; set; }
        // How much of Manager.Monitor.DataBytesSent is already in Record.Uploaded.
        public long Sent { get; set; }

        // Only while the inspection is pending. Ready means the metadata is here.
        public byte[]? Metadata { get; set; }
        public CancellationTokenSource? Fetch { get; set; }

        public bool ShouldRun => Record.Status == "seeding" || Downloading.Contains(Record.Status);
        public bool IsRunning => Manager is { State: not (TorrentState.Stopped or TorrentState.Stopping) };
    }

    private readonly object _gate = new();
    private readonly object _createGate = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly SemaphoreSlim _resumeLock = new(1, 1);
    private readonly SemaphoreSlim _portLock = new(1, 1);
    private readonly string _dataDirectory;
    private readonly IPAddress _listenAddress;
    private readonly Timer _timer;
    private readonly List<Entry> _entries;
    // Inspections that failed after InspectAsync returned, reported by the next poll.
    private readonly Dictionary<string, string> _failures = [];
    private ClientEngine? _engine;
    private PeerConnectionListener? _listener;
    private long _lastTick = Environment.TickCount64;
    private long _lastCheckpoint = Environment.TickCount64;
    private Task _background = Task.CompletedTask;
    private bool _unsaved;
    private bool _closing;
    private Task? _closeTask;

    public event Action? Changed;
    public event Action<TorrentRecord>? Completed;

    public TorrentOptions Options { get; private set; }
    public bool IsRunning => _engine is not null;
    public int? ListenPort => _listener?.LocalEndPoint?.Port;

    internal TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(60);

    private string StatePath => Path.Combine(_dataDirectory, "torrents.json");

    private TorrentEngine(string dataDirectory, TimeSpan tick, IPAddress listenAddress, TorrentOptions options, List<Entry> entries)
    {
        _dataDirectory = dataDirectory;
        _listenAddress = listenAddress;
        Options = options;
        _entries = entries;
        _timer = new Timer(_ => Tick(), null, tick, tick);
    }

    // Tests pass a loopback listenAddress.
    public static async Task<TorrentEngine> StartAsync(string dataDirectory, TimeSpan? tick = null, IPAddress? listenAddress = null)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = Path.Combine(dataDirectory, "torrents.json");
        var isNew = !File.Exists(path);
        var (saved, records) = await TorrentStore.LoadAsync(path);
        var options = TorrentOptions.Defaults();
        try { if (saved is { } s) options = TorrentOptions.Validate(options, WithoutMissingBlocklist(s)); }
        catch (InvalidOperationException e) { throw new InvalidOperationException($"Could not load torrents: {e.Message}", e); }
        // The port is chosen once, so it has to be on disk before anything uses it.
        if (isNew) await TorrentStore.SaveAsync(path, options, records);
        var entries = records.Select(r => new Entry(r)).ToList();
        foreach (var e in entries)
        {
            try { e.Files = TorrentSource.Files(await File.ReadAllBytesAsync(TorrentStore.MetadataPath(dataDirectory, e.Record.InfoHash))); }
            // Starting the torrent reports this; until then only its path is unknown.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                Trace.TraceWarning($"Torrent {e.Record.Id} has no usable metadata: {ex.Message}");
            }
        }
        var engine = new TorrentEngine(dataDirectory, tick ?? TimeSpan.FromSeconds(1), listenAddress ?? IPAddress.Any, options, entries);
        engine.Tick();
        return engine;
    }

    private static JsonElement WithoutMissingBlocklist(JsonElement saved)
    {
        if (Str(saved, "blocklistPath") is not { Length: > 0 } path || File.Exists(path)) return saved;
        var node = JsonObject.Create(saved)!;
        node["blocklistPath"] = "";
        return JsonSerializer.SerializeToElement(node);
    }

    public IReadOnlyList<TorrentInfo> Snapshot()
    {
        lock (_gate) return [.. _entries.Where(e => !e.Record.Pending).Select(Info)];
    }

    private static TorrentInfo Info(Entry e)
    {
        var r = e.Record;
        var live = e.IsRunning ? e.Manager : null;
        return new(r.Id, r.Name, r.Magnet, r.Directory, DataPath(e), r.Category, r.Status, r.Size, r.Downloaded, r.Uploaded,
            live?.Monitor.DownloadRate ?? 0, live?.Monitor.UploadRate ?? 0, live?.Peers.Seeds ?? 0, live?.Peers.Leechs ?? 0, Ratio(r),
            r.Sequential, r.Error, ParseDate(r.CreatedAt), ParseDate(r.CompletedAt), ParseDate(r.ScheduledAt));
    }

    private static double Ratio(TorrentRecord r) => r.Size > 0 ? (double)r.Uploaded / r.Size : 0;

    // The file of a single-file torrent, otherwise its folder, with invalid characters replaced the way MonoTorrent does.
    private static string? DataPath(Entry e)
    {
        static string Escape(string text, char[] invalid, Func<char, string> replacement) =>
            string.Concat(text.Select(c => invalid.Contains(c) ? replacement(c) : c.ToString()));
        static string Folder(string path) => Escape(path, Path.GetInvalidPathChars(), c => $"{(int)c:x}");
        if (e.Files is not [var first, ..]) return null;
        if (e.Files.Count > 1) return Path.Combine(e.Record.Directory, Folder(e.Record.Name));
        return Path.Combine(e.Record.Directory, Folder(Path.GetDirectoryName(first.Path) ?? ""),
            Escape(Path.GetFileName(first.Path), Path.GetInvalidFileNameChars(), c => $"_{(int)c:x}_"));
    }

    private static TorrentRecord Clone(TorrentRecord r) => JsonSerializer.Deserialize<TorrentRecord>(JsonSerializer.SerializeToUtf8Bytes(r, Json), Json)!;

    private async Task PersistAsync()
    {
        // Copy inside the save lock so the last writer always saves the freshest state.
        await _saveLock.WaitAsync();
        try
        {
            TorrentOptions options;
            List<TorrentRecord> copy;
            lock (_gate)
            {
                _unsaved = false;
                options = Options;
                copy = [.. _entries.Where(e => !e.Record.Pending).Select(e => Clone(e.Record))];
            }
            try { await TorrentStore.SaveAsync(StatePath, options, copy); }
            catch { lock (_gate) _unsaved = true; throw; }
        }
        finally { _saveLock.Release(); }
    }

    private void RaiseChanged()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
            try { ((Action)handler)(); }
            catch (Exception e) { Trace.TraceError($"TorrentEngine Changed handler failed: {e}"); }
    }

    private void RaiseCompleted(TorrentRecord r)
    {
        foreach (var handler in Completed?.GetInvocationList() ?? [])
            try { ((Action<TorrentRecord>)handler)(r); }
            catch (Exception e) { Trace.TraceError($"TorrentEngine Completed handler failed: {e}"); }
    }

    // On a worker thread: a .torrent can be on a slow drive.
    public Task<TorrentInspection> InspectAsync(JsonElement p) =>
        Task.Run(() => Str(p, "token") is { Length: > 0 } token ? Poll(token) : Inspect(Str(p, "source") ?? ""));

    private TorrentInspection Poll(string token)
    {
        lock (_gate)
        {
            if (_failures.Remove(token, out var failure)) throw new InvalidOperationException(failure);
            return Inspection(FindPending(token));
        }
    }

    private TorrentInspection Inspect(string address)
    {
        TorrentSource source;
        try { source = TorrentSource.Parse(address); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidOperationException("This is not a valid torrent file.", e); }
        var entry = new Entry(new()
        {
            Id = Guid.NewGuid().ToString(), InfoHash = source.InfoHash, Name = source.Name, Magnet = source.Magnet, Status = "metadata", Pending = true
        });
        if (source.Metadata is { } metadata) SetMetadata(entry, metadata, TorrentSource.Files(metadata));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            RejectDuplicate(entry);
            _entries.Add(entry);
            if (source.Metadata is null)
            {
                entry.Fetch = new CancellationTokenSource();
                entry.Job = Task.Run(() => FetchMetadataAsync(entry, source.Magnet!, entry.Fetch.Token));
            }
            return Inspection(entry);
        }
    }

    private Entry FindPending(string? token) =>
        _entries.Find(e => e.Record.Pending && e.Record.Id == token) ?? throw new InvalidOperationException("This torrent is no longer available.");

    private void RejectDuplicate(Entry entry)
    {
        if (_entries.Exists(e => e != entry && e.Record.InfoHash == entry.Record.InfoHash)) throw new InvalidOperationException("This torrent is already in the list.");
    }

    private static TorrentInspection Inspection(Entry e) =>
        new(e.Record.Id, e.Record.Name, e.Metadata is not null, e.Record.Category, e.Files);

    private static void SetMetadata(Entry e, byte[] metadata, IReadOnlyList<TorrentFileInfo> files)
    {
        e.Files = files;
        e.Record.Category = CategoryFor(files);
        e.Metadata = metadata;
    }

    private static string CategoryFor(IEnumerable<TorrentFileInfo> files) => files.MaxBy(f => f.Size) is { } largest ? Names.CategoryFor(largest.Path) : "Other";

    private async Task FetchMetadataAsync(Entry e, string magnet, CancellationToken ct)
    {
        try
        {
            var metadata = (await Engine().DownloadMetadataAsync(MagnetLink.Parse(magnet), ct)).ToArray();
            // Peers sent this: Files refuses paths that would leave the save folder.
            var files = TorrentSource.Files(metadata);
            var torrent = Torrent.Load(metadata);
            lock (_gate)
            {
                e.Record.Name = torrent.Name;
                // A link can name a hybrid torrent by its v2 hash only; MonoTorrent and the .torrent file go by the v1 hash.
                e.Record.InfoHash = torrent.InfoHashes.V1OrV2.ToHex().ToLowerInvariant();
                RejectDuplicate(e);
                SetMetadata(e, metadata, files);
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                // An inspection that was cancelled is already gone, and nobody will ask about it.
                if (_entries.Remove(e) && !ct.IsCancellationRequested) _failures[e.Record.Id] = ex.Message;
            }
        }
        lock (_gate) e.Job = null;
        RaiseChanged();
    }

    public async Task<string> AddAsync(JsonElement p)
    {
        var token = Str(p, "token");
        Entry e;
        byte[]? metadata;
        lock (_gate) { e = FindPending(token); metadata = e.Metadata; }
        if (metadata is null) throw new InvalidOperationException("This torrent's file list is not ready yet.");
        var directory = Str(p, "directory") is { } d && Path.IsPathFullyQualified(d) ? Path.GetFullPath(d) : throw new InvalidOperationException("Choose an absolute save folder.");
        var priorities = Prop(p, "priorities") is { } list ? ParsePriorities(list, e.Files.Count) : [];
        List<TorrentFileInfo> wanted = [.. e.Files.Where(f => !IsSkipped(priorities, f.Index))];
        var category = Prop(p, "category") is null ? CategoryFor(wanted)
            : Str(p, "category") is { } c && Names.Categories.Contains(c) ? c : throw new InvalidOperationException("Invalid category.");
        DateTimeOffset? when = Prop(p, "scheduledAt") is null ? null : ParseDate(Str(p, "scheduledAt")) ?? throw new InvalidOperationException("Invalid scheduled time.");

        var path = TorrentStore.MetadataPath(_dataDirectory, e.Record.InfoHash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, metadata);
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            // Re-check: another confirmation or a removal may have won since the first check.
            FindPending(token);
            var r = e.Record;
            r.Directory = directory;
            r.Category = category;
            r.Priorities = priorities;
            r.Size = wanted.Sum(f => f.Size);
            r.Sequential = Prop(p, "sequential") is { ValueKind: JsonValueKind.True };
            r.ScheduledAt = when is { } w ? Iso(w) : null;
            r.CreatedAt = Iso(now);
            r.Status = Prop(p, "queueOnly") is { ValueKind: JsonValueKind.True } ? "paused" : when > now ? "scheduled" : "queued";
            r.Pending = false;
            e.Metadata = null;
        }
        await CarryOutAsync(e);
        return e.Record.Id;
    }

    private static List<string> ParsePriorities(JsonElement list, int count)
    {
        List<string?> values = list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : null)] : [];
        if (values.Count != count || values.Exists(v => v is not ("skip" or "normal" or "high"))) throw new InvalidOperationException("Invalid priorities.");
        return [.. values.OfType<string>()];
    }

    private static bool IsSkipped(List<string> priorities, int index) => priorities.ElementAtOrDefault(index) == "skip";

    public async Task ActionAsync(string id, string action, JsonElement p)
    {
        // The last tick can be a second old: a torrent that finished since then must be paused as a finished one.
        Tick();
        Entry? e;
        lock (_gate) e = _entries.Find(x => x.Record.Id == id);
        if (e is null) throw new InvalidOperationException("Torrent not found.");
        switch (action)
        {
            case "resume": await ChangeAsync(e, Resume); break;
            case "pause": await ChangeAsync(e, Pause); break;
            default: throw new InvalidOperationException("Unknown action.");
        }
    }

    private static void Resume(TorrentRecord r)
    {
        if (r.Status == "completed")
        {
            r.Status = "seeding";
            r.ForcedSeed = true;
        }
        else if (r.Status is "paused" or "error" or "scheduled")
        {
            r.Status = "queued";
            r.ScheduledAt = null;
        }
        else return;
        r.Error = null;
    }

    private static void Pause(TorrentRecord r)
    {
        if (r.Status == "completed") return;
        r.Status = r.Status == "seeding" || (r.Size > 0 && r.Downloaded >= r.Size) ? "completed" : "paused";
        r.Error = null;
    }

    // Applies a change to a confirmed torrent between jobs, then waits until the torrent runs or has stopped as its new status asks.
    private async Task ChangeAsync(Entry e, Action<TorrentRecord> change)
    {
        while (true)
        {
            Task? job;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closing, this);
                if (e.Record.Pending || !_entries.Contains(e)) throw new InvalidOperationException("Torrent not found.");
                job = e.Job;
                if (job is null) { change(e.Record); break; }
            }
            await job;
        }
        await CarryOutAsync(e);
    }

    private async Task CarryOutAsync(Entry e)
    {
        await PersistAsync();
        Tick();
        Task? job;
        lock (_gate) job = e.Job;
        if (job is not null) await job;
        RaiseChanged();
    }

    private void SetStatus(Entry e, string status)
    {
        if (e.Record.Status == status) return;
        e.Record.Status = status;
        _unsaved = true;
    }

    private void Fail(Entry e, string error)
    {
        e.Record.Error = error;
        SetStatus(e, "error");
    }

    private void Tick()
    {
        var changed = false;
        List<TorrentRecord> completed = [];
        lock (_gate)
        {
            if (_closing) return;
            var now = DateTimeOffset.UtcNow;
            var ms = Environment.TickCount64;
            // The clock keeps running while the PC sleeps; that is not seeding time.
            var seconds = Math.Min(ms - _lastTick, 10_000) / 1000.0;
            _lastTick = ms;
            var torrents = _entries.Where(e => !e.Record.Pending).ToList();
            foreach (var e in torrents.Where(e => e.Job is null))
            {
                if (e.Record.Status == "scheduled" && (e.Record.ScheduledAt is null || ParseDate(e.Record.ScheduledAt) <= now)) SetStatus(e, "queued");
                if (!e.ShouldRun || !e.IsRunning) continue;
                changed = true;
                try { if (Refresh(e, seconds, now)) completed.Add(Clone(e.Record)); }
                catch (Exception ex) { Fail(e, ex.Message); }
            }
            var active = torrents.Count(e => Downloading.Contains(e.Record.Status));
            foreach (var e in torrents.Where(e => e.Job is null))
            {
                if (e.Record.Status == "queued" && active < Options.MaxActive)
                {
                    SetStatus(e, "checking");
                    active++;
                }
                if (e.ShouldRun != e.IsRunning) Begin(e, e.ShouldRun ? StartTorrentAsync : StopTorrentAsync);
            }
            changed |= _unsaved;
            var isDue = ms - _lastCheckpoint >= CheckpointInterval.TotalMilliseconds && torrents.Exists(e => e.IsRunning);
            if ((_unsaved || isDue) && _background.IsCompleted)
            {
                if (isDue) _lastCheckpoint = ms;
                _background = Task.Run(() => CheckpointAsync(isDue));
            }
        }
        if (changed) RaiseChanged();
        foreach (var r in completed) RaiseCompleted(r);
    }

    // Brings a running torrent's record up to date. True when its download has just finished.
    private bool Refresh(Entry e, double seconds, DateTimeOffset now)
    {
        var r = e.Record;
        var manager = e.Manager!;
        CountUploaded(e);
        r.ActiveSeconds += seconds;
        switch (manager.State)
        {
            case TorrentState.Error:
                Fail(e, manager.Error?.Exception.Message ?? "The torrent stopped unexpectedly.");
                return false;
            case TorrentState.Hashing or TorrentState.HashingPaused:
                SetStatus(e, "checking");
                r.Downloaded = BytesDone(e);
                return false;
            case TorrentState.Downloading or TorrentState.FetchingHashes:
                SetStatus(e, "downloading");
                r.Downloaded = BytesDone(e);
                return false;
            case TorrentState.Seeding:
                // A small torrent can go from its check to finished between two ticks; what it received tells that from one that was complete already.
                var finished = r.Status == "downloading" || (r.Status == "checking" && manager.Monitor.DataBytesReceived > 0);
                if (r.Status == "seeding") r.SeedingSeconds += seconds;
                r.Downloaded = r.Size;
                r.CompletedAt ??= Iso(now);
                SetStatus(e, "seeding");
                if (!r.ForcedSeed && ((Options.StopRatio > 0 && Ratio(r) >= Options.StopRatio) || (Options.StopMinutes > 0 && r.SeedingSeconds >= Options.StopMinutes * 60)))
                    SetStatus(e, "completed");
                return finished;
            default:
                return false;
        }
    }

    // MonoTorrent starts its totals from zero at every stop and error.
    private static void CountUploaded(Entry e)
    {
        var sent = e.Manager!.Monitor.DataBytesSent;
        e.Record.Uploaded += sent >= e.Sent ? sent - e.Sent : sent;
        e.Sent = sent;
    }

    private static long BytesDone(Entry e) =>
        Math.Min(e.Record.Size, e.Manager!.Files.Where(f => f.Priority != Priority.DoNotDownload).Sum(f => f.BytesDownloaded()));

    // Called under _gate for a torrent with no job.
    private void Begin(Entry e, Func<Entry, Task> work) => e.Job = Task.Run(async () =>
    {
        try { await work(e); }
        catch (Exception ex) { lock (_gate) Fail(e, ex.Message); }
        lock (_gate) e.Job = null;
        RaiseChanged();
    });

    private async Task StartTorrentAsync(Entry e)
    {
        var r = e.Record;
        // MonoTorrent would begin an empty download in place of data that is on an unplugged drive.
        if (r.Downloaded > 0 && !Directory.Exists(r.Directory)) throw new InvalidOperationException($"The save folder is missing: {r.Directory}");
        Directory.CreateDirectory(r.Directory);
        var engine = Engine();
        var manager = e.Manager ?? await RegisterAsync(e, engine);
        await manager.StartAsync();
        await LeaveTakenPortAsync(engine);
    }

    private async Task<TorrentManager> RegisterAsync(Entry e, ClientEngine engine)
    {
        var r = e.Record;
        var path = TorrentStore.MetadataPath(_dataDirectory, r.InfoHash);
        if (!File.Exists(path)) throw new InvalidOperationException("The saved copy of this torrent is missing. Remove it and add it again.");
        var metadata = await File.ReadAllBytesAsync(path);
        var files = TorrentSource.Files(metadata);
        var torrent = Torrent.Load(metadata);
        var manager = await engine.AddAsync(torrent, r.Directory, ManagerSettings(Options, torrent.IsPrivate));
        lock (_gate) { e.Files = files; e.Manager = manager; }
        for (var i = 0; i < manager.Files.Count && i < r.Priorities.Count; i++)
            await manager.SetFilePriorityAsync(manager.Files[i], r.Priorities[i] switch { "skip" => Priority.DoNotDownload, "high" => Priority.High, _ => Priority.Normal });
        if (r.Sequential) await manager.ChangePickerAsync(new StandardPieceRequester(new PieceRequesterSettings(allowPrioritisation: true, allowRandomised: false, allowRarestFirst: false)));
        await LoadFastResumeAsync(engine, manager);
        return manager;
    }

    private async Task StopTorrentAsync(Entry e)
    {
        var manager = e.Manager!;
        var hasFailed = manager.State == TorrentState.Error;
        bool isLast;
        lock (_gate) isLast = !_entries.Exists(x => x != e && x.IsRunning);
        var engine = Engine();
        // MonoTorrent stops its own clock with the last torrent, and with it the queue below.
        var hasLifted = isLast && await LiftRateLimitsAsync(engine);
        try
        {
            lock (_gate) CountUploaded(e);
            await manager.StopAsync(StopTimeout);
        }
        finally
        {
            if (hasLifted) await engine.UpdateSettingsAsync(new EngineSettingsBuilder(engine.Settings) { MaximumDownloadRate = Options.DownloadLimitKbps * 1024, MaximumUploadRate = Options.UploadLimitKbps * 1024 }.ToSettings());
        }
        lock (_gate)
        {
            e.Sent = 0;
            if (manager.HashChecked) e.Record.Downloaded = BytesDone(e);
            _unsaved = true;
        }
        // After a read or write error the files are checked in full, so what was known about them must go.
        if (hasFailed) File.Delete(engine.Settings.GetFastResumePath(manager.InfoHashes));
        else await SaveFastResumeAsync(e);
    }

    // Transfers waiting on a limit sit in a queue shared by the whole process. Left there, they block every engine that has limits
    // of its own, so they need the time to drain (about a second) before this one stops. False when there was nothing to lift.
    private static async Task<bool> LiftRateLimitsAsync(ClientEngine engine)
    {
        if (!engine.IsRunning || engine.Settings is { MaximumDownloadRate: 0, MaximumUploadRate: 0 }) return false;
        await engine.UpdateSettingsAsync(new EngineSettingsBuilder(engine.Settings) { MaximumDownloadRate = 0, MaximumUploadRate = 0 }.ToSettings());
        await Task.Delay(1500);
        return true;
    }

    private ClientEngine Engine()
    {
        lock (_createGate)
        {
            if (_engine is null) ObjectDisposedException.ThrowIf(_closing, this);
            return _engine ??= new ClientEngine(new EngineSettingsBuilder
            {
                CacheDirectory = Path.Combine(_dataDirectory, "torrent-cache"),
                // MonoTorrent's own saving collides with a stop and throws, so this class loads and saves the data.
                AutoSaveLoadFastResume = false,
                AllowLocalPeerDiscovery = Options.LocalDiscovery,
                AllowPortForwarding = Options.PortForwarding,
                AllowedEncryption = Options.Encryption switch
                {
                    "require" => [EncryptionType.RC4Full, EncryptionType.RC4Header],
                    "disable" => [EncryptionType.PlainText],
                    _ => [EncryptionType.RC4Full, EncryptionType.RC4Header, EncryptionType.PlainText]
                },
                MaximumDownloadRate = Options.DownloadLimitKbps * 1024,
                MaximumUploadRate = Options.UploadLimitKbps * 1024,
                ListenEndPoints = new() { ["ipv4"] = new(_listenAddress, Options.Port) },
                DhtEndPoint = Options.Dht ? new(_listenAddress, Options.Port) : null
            }.ToSettings(), Factories.Default
                .WithPeerConnectionListenerCreator(endPoint => _listener = new PeerConnectionListener(endPoint))
                .WithTrackerCreator("http", HttpTracker).WithTrackerCreator("https", HttpTracker).WithTrackerCreator("udp", UdpTracker));
        }
    }

    // MonoTorrent says nothing when its port is taken; it just stops accepting connections.
    private async Task LeaveTakenPortAsync(ClientEngine engine)
    {
        await _portLock.WaitAsync();
        try
        {
            if (_listener?.Status != ListenerStatus.PortNotFree) return;
            await engine.UpdateSettingsAsync(new EngineSettingsBuilder(engine.Settings)
            {
                ListenEndPoints = new() { ["ipv4"] = new(_listenAddress, 0) },
                DhtEndPoint = engine.Settings.DhtEndPoint is null ? null : new(_listenAddress, 0)
            }.ToSettings());
        }
        finally { _portLock.Release(); }
    }

    // MonoTorrent ignores peer exchange on a private torrent but still reports it as allowed.
    internal static MonoTorrent.Client.TorrentSettings ManagerSettings(TorrentOptions options, bool isPrivate) =>
        new TorrentSettingsBuilder { AllowDht = options.Dht && !isPrivate, AllowPeerExchange = options.PeerExchange && !isPrivate }.ToSettings();

    private static async Task LoadFastResumeAsync(ClientEngine engine, TorrentManager manager)
    {
        var path = engine.Settings.GetFastResumePath(manager.InfoHashes);
        if (!FastResume.TryLoad(path, out var data)) return;
        // MonoTorrent trusts old data and downloads whatever it does not list again. Data written since means the app did not
        // close cleanly, and a full check finds it all.
        var savedAt = File.GetLastWriteTimeUtc(path);
        if (manager.Files.Any(f => File.GetLastWriteTimeUtc(f.FullPath) > savedAt)) return;
        // The file holds one hash, so for a hybrid torrent MonoTorrent would not accept it as it is.
        try { await manager.LoadFastResumeAsync(new FastResume(manager.InfoHashes, data.Bitfield, data.UnhashedPieces)); }
        catch (ArgumentException e) { Trace.TraceWarning($"Unusable fast-resume data for {manager.Name}: {e.Message}"); }
    }

    // Without this file the next start checks the data in full, so failing to write it is no reason to fail the torrent.
    private async Task SaveFastResumeAsync(Entry e)
    {
        await _resumeLock.WaitAsync();
        try
        {
            TorrentManager? manager;
            lock (_gate) manager = _entries.Contains(e) ? e.Manager : null;
            if (manager is not { HashChecked: true }) return;
            // Dated before it is collected: a piece that arrives meanwhile is newer, see LoadFastResumeAsync.
            var collectedAt = DateTime.UtcNow;
            var data = await manager.SaveFastResumeAsync();
            var engine = Engine();
            await engine.DiskManager.FlushAsync(manager);
            var path = engine.Settings.GetFastResumePath(manager.InfoHashes);
            await File.WriteAllBytesAsync(path + ".tmp", data.Encode());
            File.SetLastWriteTimeUtc(path + ".tmp", collectedAt);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) { Trace.TraceWarning($"Fast-resume data for {e.Record.Name} was not saved: {ex.Message}"); }
        finally { _resumeLock.Release(); }
    }

    private async Task CheckpointAsync(bool includeFastResume)
    {
        List<Entry> running;
        lock (_gate) running = includeFastResume ? [.. _entries.Where(e => e.IsRunning)] : [];
        foreach (var e in running) await SaveFastResumeAsync(e);
        // _unsaved stays set, so the next tick tries again.
        try { await PersistAsync(); }
        catch (Exception ex) { Trace.TraceError($"Torrents were not saved: {ex}"); }
    }

    internal TorrentManager? ManagerOf(string id) { lock (_gate) return _entries.Find(e => e.Record.Id == id)?.Manager; }

    internal async Task ConnectPeerAsync(string id, IPEndPoint peer) =>
        await (ManagerOf(id) ?? throw new InvalidOperationException("This torrent is not running.")).AddPeerAsync(new PeerInfo(new Uri($"ipv4://{peer}")));

    public ValueTask DisposeAsync()
    {
        lock (_gate) _closeTask ??= Task.Run(ShutdownAsync);
        return new ValueTask(_closeTask);
    }

    private async Task ShutdownAsync()
    {
        List<Task> jobs, fetches;
        lock (_gate)
        {
            _closing = true;
            var pending = _entries.Where(e => e.Record.Pending).ToList();
            foreach (var e in pending) e.Fetch?.Cancel();
            fetches = [.. pending.Select(e => e.Job).OfType<Task>()];
            jobs = [.. _entries.Except(pending).Select(e => e.Job).OfType<Task>()];
        }
        await _timer.DisposeAsync();
        await Task.WhenAll([.. jobs, _background]);
        ClientEngine? engine;
        // From here on Engine() refuses to create one.
        lock (_createGate) engine = _engine;
        if (engine is not null)
        {
            // The app may be killed before the stops finish, so save what there is first.
            await CheckpointAsync(true);
            // A cancelled fetch still announces to its trackers, for up to a minute.
            await Task.WhenAll(StopAllAsync(engine), Task.WhenAny(Task.WhenAll(fetches), Task.Delay(StopTimeout)));
            engine.Dispose();
        }
        await PersistAsync();
    }

    private async Task StopAllAsync(ClientEngine engine)
    {
        await LiftRateLimitsAsync(engine);
        List<Entry> running;
        lock (_gate) running = [.. _entries.Where(e => e.IsRunning)];
        await Task.WhenAll(running.Select(async e =>
        {
            try { await StopTorrentAsync(e); }
            catch (Exception ex) { Trace.TraceWarning($"{e.Record.Name} did not stop cleanly: {ex.Message}"); }
        }));
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseDate(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static JsonElement? Prop(JsonElement p, string key) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private static string? Str(JsonElement p, string key) => Prop(p, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    // MonoTorrent leaves out a tracker whose creation throws.
    private static ITracker HttpTracker(Uri uri) => new HonestTracker(Factories.Default.CreateTracker(uri) ?? throw new NotSupportedException());

    // Three tries of 4 seconds instead of 15 before a silent tracker counts as dead, over IPv4 and IPv6 as by default.
    private static ITracker UdpTracker(Uri uri) => new HonestTracker(new Tracker(
        new UdpTrackerConnection(uri, AddressFamily.InterNetwork) { RetryDelay = TimeSpan.FromSeconds(4) },
        new UdpTrackerConnection(uri, AddressFamily.InterNetworkV6) { RetryDelay = TimeSpan.FromSeconds(4) }));

    // MonoTorrent asks the trackers of a magnet link one after another until one answers, but its trackers return a failure as
    // if it were an answer, so one dead tracker hides all the others. Only an exception makes it try the next.
    private sealed class HonestTracker(ITracker inner) : ITracker
    {
        public bool CanScrape => inner.CanScrape;
        public TimeSpan MinUpdateInterval => inner.MinUpdateInterval;
        public TimeSpan UpdateInterval => inner.UpdateInterval;
        public TimeSpan TimeSinceLastAnnounce => inner.TimeSinceLastAnnounce;
        public TrackerState Status => inner.Status;
        public Uri Uri => inner.Uri;
        public string WarningMessage => inner.WarningMessage;
        public string FailureMessage => inner.FailureMessage;

        public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest request, CancellationToken token)
        {
            var response = await inner.AnnounceAsync(request, token);
            return response.State == TrackerState.Ok ? response : throw new TorrentException(response.FailureMessage);
        }

        public ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest request, CancellationToken token) => inner.ScrapeAsync(request, token);
    }
}
