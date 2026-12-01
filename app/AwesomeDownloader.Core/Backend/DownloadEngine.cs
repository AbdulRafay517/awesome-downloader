using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AwesomeDownloader.Core.Backend;

// A transfer failure; Retryable=false means another attempt cannot fix it (JS `failure()`).
public sealed class TransferException(string message, bool retryable = false, TimeSpan? retryDelay = null, int? httpStatus = null) : Exception(message)
{
    public bool Retryable { get; } = retryable;
    public TimeSpan? RetryDelay { get; } = retryDelay;
    public int? HttpStatus { get; } = httpStatus;
}

// .NET `$` also matches before a trailing newline; validation regexes use `\z` to match JS `$`.
// Concurrency rule: every write to DownloadState/SegmentState, _downloads, _settings, _jobs and the rate
// limiter happens under _gate. Snapshot() and persistence copy the state under _gate and serialize the copy.
// A job's worker is the only writer of its own counters, so it may read them without the lock. I/O and event
// handlers never run under _gate.
public sealed partial class DownloadEngine : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();
    private static readonly TimeSpan BodyIdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly string[] Actions = ["pause", "resume", "retry", "cancel", "remove"];
    private static readonly string[] Finished = ["complete", "cancelled", "error"];

    private readonly object _gate = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly string _statePath;
    private readonly string _partsDirectory;
    private readonly Timer _timer;
    private readonly List<DownloadState> _downloads;
    private readonly Dictionary<string, (CancellationTokenSource Cts, Task Task)> _jobs = [];
    private readonly Dictionary<string, (long Bytes, long At)> _speedSamples = [];
    private EngineSettings _settings;
    private double _rateNext;
    private bool _closing;
    private Task? _closeTask;

    public event Action? Changed;
    public event Action<DownloadState>? Completed;

    public ToolPaths Tools { get; }
    public EngineSettings Settings => _settings;
    public IReadOnlyList<DownloadState> Downloads { get { lock (_gate) return [.. _downloads]; } }

    private DownloadEngine(string dataDirectory, ToolPaths tools, TimeSpan tick, EngineSettings settings, List<DownloadState> downloads)
    {
        _statePath = Path.Combine(dataDirectory, "downloads.json");
        _partsDirectory = Path.Combine(dataDirectory, "parts");
        Tools = tools;
        _settings = settings;
        _downloads = downloads;
        _timer = new Timer(_ => Tick(), null, tick, tick);
    }

    public static async Task<DownloadEngine> StartAsync(string dataDirectory, string downloadDirectory, ToolPaths tools, TimeSpan? tick = null)
    {
        Directory.CreateDirectory(Path.Combine(dataDirectory, "parts"));
        var (settings, downloads) = await HistoryStore.LoadAsync(Path.Combine(dataDirectory, "downloads.json"));
        EngineSettings validated;
        try { validated = EngineSettings.Validate(EngineSettings.Defaults(downloadDirectory), settings ?? EmptyObject); }
        catch (InvalidOperationException e) { throw new InvalidOperationException($"Could not load download history: {e.Message}", e); }
        var engine = new DownloadEngine(dataDirectory, tools, tick ?? TimeSpan.FromMilliseconds(500), validated, downloads);
        engine.Tick();
        return engine;
    }

    public static StreamProgress StreamProgressOf(IReadOnlyList<SegmentState> segments)
    {
        var complete = segments.Where(s => s.Done).ToList();
        var downloaded = segments.Sum(s => s.Downloaded);
        var completedBytes = complete.Sum(s => s.Downloaded);
        return new StreamProgress(complete.Count, segments.Count, complete.Count >= 2 && complete.Count < segments.Count
            ? Math.Max(downloaded, (double)completedBytes / complete.Count * segments.Count) : null);
    }

    public JsonElement Snapshot()
    {
        lock (_gate)
        {
            var downloads = new JsonArray();
            foreach (var d in _downloads)
            {
                var o = JsonSerializer.SerializeToNode(d, Json)!.AsObject();
                foreach (var key in new[] { "segments", "headers", "validator", "sabr" }) o.Remove(key);
                if (d.Kind == "hls") o["streamProgress"] = JsonSerializer.SerializeToNode(StreamProgressOf(d.Segments), Json);
                o["connectionsProgress"] = new JsonArray([.. d.Segments.Select(s => (JsonNode)new JsonObject
                {
                    ["start"] = s.Start, ["end"] = s.End, ["downloaded"] = s.Downloaded,
                    ["total"] = s.End is null ? null : s.End - s.Start + 1,
                    ["status"] = s.Done || (s.End is not null && s.Downloaded == s.End - s.Start + 1) ? "complete" : d.Status,
                })]);
                downloads.Add(o);
            }
            return JsonSerializer.SerializeToElement(new JsonObject { ["downloads"] = downloads, ["settings"] = JsonSerializer.SerializeToNode(_settings, Json) }, Json);
        }
    }

    private static DownloadState Clone(DownloadState d) => JsonSerializer.Deserialize<DownloadState>(JsonSerializer.SerializeToUtf8Bytes(d, Json), Json)!;

    private async Task PersistAsync()
    {
        // Copy inside the save lock so the last writer always saves the freshest state.
        await _saveLock.WaitAsync();
        try
        {
            EngineSettings settings;
            List<DownloadState> copy;
            lock (_gate) { settings = _settings; copy = [.. _downloads.Select(Clone)]; }
            await HistoryStore.SaveAsync(_statePath, settings, copy);
        }
        finally { _saveLock.Release(); }
    }

    private void RaiseChanged()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
            try { ((Action)handler)(); }
            catch (Exception e) { Trace.TraceError($"DownloadEngine Changed handler failed: {e}"); }
    }

    private void RaiseCompleted(DownloadState d)
    {
        foreach (var handler in Completed?.GetInvocationList() ?? [])
            try { ((Action<DownloadState>)handler)(d); }
            catch (Exception e) { Trace.TraceError($"DownloadEngine Completed handler failed: {e}"); }
    }

    public async Task<JsonElement> UpdateSettingsAsync(JsonElement patch)
    {
        lock (_gate)
        {
            var next = EngineSettings.Validate(_settings, patch);
            if (next.SpeedLimitKbps != _settings.SpeedLimitKbps) _rateNext = 0;
            _settings = next;
        }
        await PersistAsync();
        RaiseChanged();
        Tick();
        return Snapshot();
    }

    public async Task<string[]> AddAsync(JsonElement p)
    {
        List<string?>? source = Prop(p, "urls") is { } urls
            ? urls.ValueKind == JsonValueKind.Array ? [.. urls.EnumerateArray().Select(u => u.ValueKind == JsonValueKind.String ? u.GetString() : null)] : null
            : Str(p, "url") is { Length: > 0 } url ? [url] : [];
        if (source is null || source.Count is 0 or > 500) throw new InvalidOperationException("Add between 1 and 500 download URLs.");
        var normalized = source.Select(Http.ValidUrl).ToList();
        var youtubeFormat = Prop(p, "youtubeFormat") is { } yf
            ? yf.ValueKind == JsonValueKind.String && yf.GetString() is { Length: <= 80 } f && YoutubeFormatRe().IsMatch(f) && normalized.All(u => YouTube.YoutubeUrl(u) is not null)
                ? f : throw new InvalidOperationException("Invalid YouTube format.")
            : null;
        var outputFormat = Prop(p, "outputFormat") is { } of
            ? of.ValueKind == JsonValueKind.String && of.GetString() is "mp4" or "mp3" ? of.GetString() : throw new InvalidOperationException("Invalid output format.")
            : null;
        // ponytail: `sabr` is ignored until Task 6 ports SABR sessions.
        var audio = Str(p, "audioUrl") is { Length: > 0 } a ? Http.ValidUrl(a) : null;
        if (audio is not null && normalized.Count != 1) throw new InvalidOperationException("A separate audio track requires exactly one video.");
        var when = ParseWhen(Prop(p, "scheduledAt"));
        if (normalized.Any(u => MpdRe().IsMatch(u))) throw new InvalidOperationException("DASH streams need a muxing engine; direct files and non-encrypted HLS VOD are supported.");
        var directory = OptionalDirectory(p, "Choose an absolute save folder.");
        var category = OptionalCategory(p);
        var description = Prop(p, "description") is { } desc
            ? desc.ValueKind == JsonValueKind.String && desc.GetString() is { Length: <= 4096 } s ? s : throw new InvalidOperationException("Description is too long.")
            : "";
        var filename = Str(p, "filename") is { Length: > 0 } fn ? fn : null;
        bool queueOnly = Flag(p, "queueOnly"), reviewOnly = Flag(p, "reviewOnly");
        var headers = new Dictionary<string, string>();
        if (Prop(p, "headers") is { ValueKind: JsonValueKind.Object } h)
            foreach (var header in h.EnumerateObject().Where(x => x.Value.ValueKind == JsonValueKind.String)) headers[header.Name] = header.Value.GetString()!;
        if (Str(p, "referer") is { Length: > 0 } referer) headers["referer"] = referer;

        List<DownloadState> added;
        lock (_gate)
        {
            if (Flag(p, "reuseActive") && normalized.Count == 1)
            {
                var existing = _downloads.Find(d => !Finished.Contains(d.Status) && d.OutputFormat == outputFormat &&
                    d.Url == normalized[0] && d.AudioUrl == audio && d.YoutubeFormat == youtubeFormat);
                if (existing is not null) return [existing.Id];
            }
            var now = DateTimeOffset.UtcNow;
            added = [.. normalized.Select(u =>
            {
                var name = Names.SafeFilename(filename ?? Names.SuggestedName(u, null));
                var selected = category ?? Names.CategoryFor(name);
                return new DownloadState
                {
                    Id = Guid.NewGuid().ToString(), Url = u, AudioUrl = audio, OutputFormat = outputFormat, YoutubeFormat = youtubeFormat,
                    Filename = name, ExplicitFilename = filename is not null, Category = selected, ExplicitCategory = category is not null, Description = description,
                    Status = queueOnly || reviewOnly ? "paused" : when > now.ToUnixTimeMilliseconds() ? "scheduled" : "queued",
                    NeedsReview = reviewOnly, ScheduledAt = when is { } w ? Iso(DateTimeOffset.FromUnixTimeMilliseconds(w)) : null,
                    Directory = directory ?? _settings.CategoryDirectories.GetValueOrDefault(selected) ?? _settings.DefaultDirectory,
                    CreatedAt = Iso(now), Headers = Http.CleanHeaders(headers),
                };
            })];
            _downloads.AddRange(added);
        }
        await PersistAsync();
        RaiseChanged();
        Tick();
        return [.. added.Select(d => d.Id)];
    }

    public async Task<string[]> ReviewAsync(JsonElement p)
    {
        var id = Str(p, "id");
        DownloadState? d;
        lock (_gate) d = _downloads.Find(x => x.Id == id);
        if (d is not { NeedsReview: true } || IsRunning(d.Id)) throw new InvalidOperationException("This download is not waiting for confirmation.");
        var directory = OptionalDirectory(p, "Choose an absolute save folder.");
        var category = OptionalCategory(p);
        var description = Prop(p, "description") is { } desc
            ? desc.ValueKind == JsonValueKind.String && desc.GetString() is { Length: <= 4096 } s ? s : throw new InvalidOperationException("Description is too long.")
            : "";
        var when = ParseWhen(Prop(p, "scheduledAt"));
        lock (_gate)
        {
            // Re-check: a concurrent cancel or confirmation may have won since the first check.
            if (!d.NeedsReview || _jobs.ContainsKey(d.Id)) throw new InvalidOperationException("This download is not waiting for confirmation.");
            if (Str(p, "filename") is { Length: > 0 } filename)
            {
                d.ExplicitFilename |= filename != d.Filename;
                d.Filename = Names.SafeFilename(filename);
            }
            if (category is not null) { d.Category = category; d.ExplicitCategory = true; }
            if (directory is not null) d.Directory = Path.GetFullPath(directory);
            d.Description = description;
            d.NeedsReview = false;
            d.ScheduledAt = when is { } w ? Iso(DateTimeOffset.FromUnixTimeMilliseconds(w)) : null;
            d.Status = Flag(p, "queueOnly") ? "paused" : when > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ? "scheduled" : "queued";
        }
        await PersistAsync();
        RaiseChanged();
        Tick();
        return [d.Id];
    }

    public async Task ActionAsync(string id, string action)
    {
        DownloadState? d;
        lock (_gate) d = _downloads.Find(x => x.Id == id);
        if (d is null) throw new InvalidOperationException("Download not found.");
        if (!Actions.Contains(action)) throw new InvalidOperationException("Unknown download action.");
        if (action is "pause" or "cancel" or "remove")
        {
            // Stop any job, then mutate under the same lock that proves no job exists, so Tick cannot start one in between.
            while (true)
            {
                (CancellationTokenSource Cts, Task Task) job;
                lock (_gate)
                {
                    if (!_jobs.TryGetValue(id, out job))
                    {
                        if (action == "pause" && d.Status != "complete") d.Status = "paused";
                        if (action == "cancel" && d.Status != "complete") { d.Status = "cancelled"; d.NeedsReview = false; }
                        if (action == "remove") _downloads.Remove(d);
                        break;
                    }
                }
                await StopAsync(job);
            }
            if (action != "pause")
            {
                DeleteDirectory(Path.Combine(_partsDirectory, id));
                lock (_gate) { d.Segments = []; if (d.Status != "complete") d.Downloaded = 0; }
            }
        }
        else
        {
            lock (_gate)
            {
                if (d.NeedsReview) throw new InvalidOperationException("Confirm this browser download in Download File Info first.");
                if (_jobs.ContainsKey(id) || d.Status == "complete") return;
                d.Error = null;
                d.Status = "queued";
                d.ScheduledAt = null;
            }
        }
        lock (_gate) d.Speed = 0;
        await PersistAsync();
        RaiseChanged();
        Tick();
    }

    private bool IsRunning(string id) { lock (_gate) return _jobs.ContainsKey(id); }

    private static async Task StopAsync((CancellationTokenSource Cts, Task Task) job)
    {
        try { await job.Cts.CancelAsync(); }
        catch (ObjectDisposedException) { /* The job already finished and disposed its token source. */ }
        await job.Task;
    }

    private void Tick()
    {
        var changed = false;
        lock (_gate)
        {
            if (_closing) return;
            var now = DateTimeOffset.UtcNow;
            var nowMs = Environment.TickCount64;
            foreach (var d in _downloads)
            {
                if (d.Status == "scheduled" && (d.ScheduledAt is null ||
                    DateTimeOffset.TryParse(d.ScheduledAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at <= now))
                {
                    d.Status = "queued";
                    changed = true;
                }
                if (d.Status == "queued" && !_jobs.ContainsKey(d.Id) && _jobs.Count < _settings.MaxConcurrent)
                {
                    var cts = new CancellationTokenSource();
                    _jobs[d.Id] = (cts, Task.Run(() => JobAsync(d, cts)));
                }
                if (d.Status == "downloading" && _jobs.ContainsKey(d.Id))
                {
                    if (_speedSamples.TryGetValue(d.Id, out var last) && nowMs > last.At)
                        d.Speed = Math.Max(0, (d.Downloaded - last.Bytes) * 1000.0 / (nowMs - last.At));
                    _speedSamples[d.Id] = (d.Downloaded, nowMs);
                    changed = true;
                }
            }
        }
        if (changed) RaiseChanged();
    }

    private async Task JobAsync(DownloadState d, CancellationTokenSource cts)
    {
        try { await RunAsync(d, cts.Token); }
        catch (Exception e)
        {
            lock (_gate)
            {
                d.Status = cts.IsCancellationRequested ? "paused" : "error";
                d.Error = cts.IsCancellationRequested ? null : e.Message;
            }
        }
        lock (_gate) d.Speed = 0;
        // Keep the job owned until its final checkpoint finishes.
        try { await PersistAsync(); }
        catch (Exception e) { lock (_gate) { d.Status = "error"; d.Error = $"History checkpoint failed: {e.Message}"; } }
        lock (_gate)
        {
            _jobs.Remove(d.Id);
            _speedSamples.Remove(d.Id);
            if (_jobs.Count == 0) _rateNext = 0;
            cts.Dispose();
        }
        RaiseChanged();
        Tick();
    }

    private async Task ThrottleAsync(int bytes, CancellationToken ct)
    {
        double wait;
        lock (_gate)
        {
            if (_settings.SpeedLimitKbps == 0) return;
            double now = Environment.TickCount64;
            wait = Math.Max(0, _rateNext - now);
            _rateNext = Math.Max(now, _rateNext) + bytes * 1000.0 / (_settings.SpeedLimitKbps * 1024.0);
        }
        if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct);
    }

    private async Task RunAsync(DownloadState d, CancellationToken ct)
    {
        lock (_gate) { d.Status = "probing"; d.Error = null; d.Notice = null; }
        RaiseChanged();
        // Dispatch point: Task 5 adds HLS and paired tracks, Task 6 adds YouTube and SABR.
        if (YouTube.YoutubeUrl(d.Url) is not null || HlsRe().IsMatch(d.Url) || d.AudioUrl is not null) throw NotYetSupported();
        var headers = Http.CleanHeaders(d.Headers);
        var info = await Http.ProbeAsync(d.Url, headers, ct);
        var mime = info.Headers.GetValueOrDefault("content-type") ?? "";
        if (mime.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)) throw NotYetSupported();
        if (mime.Contains("dash+xml", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("DASH streams need a muxing engine, which is not included yet.");
        var dir = Path.Combine(_partsDirectory, d.Id);
        bool reset;
        lock (_gate)
        {
            if (!d.ExplicitFilename)
            {
                d.Filename = Names.SuggestedName(info.Url, info.Headers.GetValueOrDefault("content-disposition"));
                if (!d.ExplicitCategory) d.Category = Names.CategoryFor(d.Filename);
            }
            // Resume only when both resource identity and range support can be established.
            reset = !info.Ranges || info.Validator is null || d.Validator != info.Validator || d.Total != info.Total;
            if (reset)
            {
                if (d.Segments.Any(s => s.Downloaded > 0))
                    d.Notice = (!info.Ranges ? "The server does not support resuming" : info.Validator is null ? "The server does not identify the file version"
                        : "The file changed on the server") + "; restarted from the beginning.";
                d.Segments = [];
            }
            d.Total = info.Total;
            d.Validator = info.Validator;
            d.Resumable = info.Ranges && info.Validator is not null;
        }
        if (reset) DeleteDirectory(dir);
        Directory.CreateDirectory(dir);
        if (!info.Ranges) await DownloadUnrangedAsync(d, dir, headers, null, d.Url, ct);
        else await DownloadSequentialAsync(d, info, dir, headers, ct);
        await AssembleAsync(d, dir, ct);
    }

    // ponytail: one connection at a time; Task 4 replaces this with the multi-connection coordinator.
    private async Task DownloadSequentialAsync(DownloadState d, ProbeInfo info, string dir, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        lock (_gate) if (d.Segments.Count == 0) d.Segments = [new SegmentState { Start = 0, End = info.Total - 1 }];
        for (var i = 0; i < d.Segments.Count; i++)
        {
            var file = Path.Combine(dir, $"{i}.part");
            var size = File.Exists(file) ? new FileInfo(file).Length : 0;
            var s = d.Segments[i];
            if (s.End is not null && size > s.End - s.Start + 1) throw new InvalidOperationException("Partial file is larger than its segment. Remove and re-add this download.");
            lock (_gate) s.Downloaded = size;
        }
        lock (_gate)
        {
            d.Downloaded = d.Segments.Sum(s => s.Downloaded);
            d.Connections = 1;
            d.Status = "downloading";
        }
        await PersistAsync();
        RaiseChanged();
        for (var i = 0; i < d.Segments.Count; i++) await TransferAsync(d, info, d.Segments[i], Path.Combine(dir, $"{i}.part"), headers, d.Url, ct);
    }

    private async Task TransferAsync(DownloadState d, ProbeInfo info, SegmentState segment, string file, IReadOnlyDictionary<string, string> headers, string url, CancellationToken ct)
    {
        var expected = segment.End - segment.Start + 1;
        if (expected is not null && segment.Downloaded == expected) { await using (new FileStream(file, FileMode.Append)) { } return; }
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var ranged = info.Ranges && info.Total is not null;
                if (!ranged && segment.Downloaded > 0)
                {
                    lock (_gate) { d.Downloaded -= segment.Downloaded; segment.Downloaded = 0; }
                    await File.WriteAllBytesAsync(file, [], ct);
                }
                var start = segment.Start + segment.Downloaded;
                var h = new Dictionary<string, string>(headers);
                if (ranged)
                {
                    h["range"] = $"bytes={start}-{segment.End}";
                    if (info.Validator is not null) h["if-range"] = info.Validator;
                }
                using var response = await Http.SendAsync(url, HttpMethod.Get, h, ct);
                if ((ranged && response.Status != 206) || (!ranged && response.Status != 200))
                {
                    var status = response.Status;
                    throw new TransferException($"Server returned HTTP {status}{(ranged ? " instead of a byte range" : "")}.", Http.TransientStatus(status),
                        status is 429 or 503 ? Http.RetryAfter(response.Headers.GetValueOrDefault("retry-after"), DateTimeOffset.UtcNow) : null, status);
                }
                if (ranged)
                {
                    var m = ContentRangeRe().Match(response.Headers.GetValueOrDefault("content-range") ?? "");
                    if (!m.Success || long.Parse(m.Groups[1].Value) != start || long.Parse(m.Groups[2].Value) != segment.End || long.Parse(m.Groups[3].Value) != info.Total)
                        throw new TransferException("Server returned an inconsistent byte range.");
                }
                if (response.Headers.GetValueOrDefault("content-encoding") is { } encoding && encoding != "identity")
                    throw new TransferException("Server ignored identity encoding; refusing to save corrupt ranges.");
                await using (var output = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read, 81920, true))
                    await CopyBodyAsync(d, segment, response, output, expected, "Server sent more bytes than requested.", ct);
                if (expected is not null && segment.Downloaded != expected) throw new IOException("Connection ended before the segment finished.");
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is not TransferException { Retryable: false })
            {
                var requested = (e as TransferException)?.RetryDelay;
                // Never shorten the server's requested cooldown; long waits release the job slot instead.
                if (requested > TimeSpan.FromSeconds(60))
                    throw new TransferException($"The server requested a longer cooldown. Retry after {Math.Ceiling(requested.Value.TotalSeconds)} seconds. Partial data has been kept.");
                if (attempt == 3) throw;
                await Task.Delay(requested ?? TimeSpan.FromMilliseconds(250 * (1 << attempt)), ct);
            }
        }
    }

    private async Task DownloadUnrangedAsync(DownloadState d, string dir, IReadOnlyDictionary<string, string> headers, HttpResponse? response, string url, CancellationToken ct)
    {
        response ??= await Http.SendAsync(url, HttpMethod.Get, headers, ct);
        var segment = new SegmentState();
        using (response)
        {
            if (response.Status != 200) throw new TransferException($"Server returned HTTP {response.Status} when retrying without byte ranges.");
            if (response.Headers.GetValueOrDefault("content-encoding") is { } encoding && encoding != "identity")
                throw new TransferException("Server ignored identity encoding; refusing to save a potentially corrupt file.");
            long? expected = response.Headers.GetValueOrDefault("content-length") is { } raw && DigitsRe().IsMatch(raw) && long.TryParse(raw, out var n) ? n : null;
            segment.End = expected > 0 ? expected - 1 : null;
            // A full response replaces every partial range; never concatenate stale segments.
            DeleteDirectory(dir);
            Directory.CreateDirectory(dir);
            lock (_gate)
            {
                d.Segments = [segment];
                d.Connections = 1;
                d.Total = expected;
                d.Downloaded = 0;
                d.Validator = null;
                d.Resumable = false;
                d.Status = "downloading";
            }
            await using var output = new FileStream(Path.Combine(dir, "0.part"), FileMode.Create, FileAccess.Write, FileShare.Read, 81920, true);
            await PersistAsync();
            RaiseChanged();
            await CopyBodyAsync(d, segment, response, output, expected, "Server sent more bytes than advertised.", ct);
            if (expected is not null && segment.Downloaded != expected) throw new TransferException("Connection ended before the full file finished.");
        }
        lock (_gate)
        {
            d.Total = segment.Downloaded;
            segment.End = segment.Downloaded > 0 ? segment.Downloaded - 1 : null;
        }
        await PersistAsync();
        RaiseChanged();
    }

    private async Task CopyBodyAsync(DownloadState d, SegmentState segment, HttpResponse response, FileStream output, long? expected, string overflow, CancellationToken ct)
    {
        await using var body = Http.IdleTimeout(await response.Message.Content.ReadAsStreamAsync(ct), BodyIdleTimeout, ct);
        var buffer = new byte[81920];
        for (int n; (n = await body.ReadAsync(buffer, ct)) > 0;)
        {
            ct.ThrowIfCancellationRequested();
            if (segment.Downloaded + n > expected) throw new IOException(overflow);
            await ThrottleAsync(n, ct);
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            lock (_gate) { segment.Downloaded += n; d.Downloaded += n; }
        }
        await output.FlushAsync(ct);
        output.Flush(true);
    }

    private async Task AssembleAsync(DownloadState d, string dir, CancellationToken ct, IReadOnlyList<string>? files = null, bool converted = false)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            d.Status = "assembling";
            d.Speed = 0;
            files ??= [.. d.Segments.Select((_, i) => Path.Combine(dir, $"{i}.part"))];
        }
        RaiseChanged();
        // ponytail: Task 5 adds output conversion (mux.mjs convertMedia).
        if (d.OutputFormat is not null && !converted) throw NotYetSupported();
        Directory.CreateDirectory(d.Directory);
        // Exclusive creation prevents collision with user files or another download.
        FileStream? output = null;
        var destination = "";
        var ext = Path.GetExtension(d.Filename);
        var stem = Path.GetFileNameWithoutExtension(d.Filename);
        for (var n = 0; n < 10000 && output is null; n++)
        {
            destination = Path.Combine(d.Directory, n == 0 ? d.Filename : $"{stem} ({n}){ext}");
            try { output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true); }
            // A file or a directory at the candidate name means it is taken (JS EEXIST); Windows reports a directory as access denied.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && Path.Exists(destination)) { }
        }
        if (output is null) throw new InvalidOperationException("Could not choose a free output filename.");
        var complete = false;
        try
        {
            await using (output)
            {
                foreach (var file in files)
                {
                    await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                    await input.CopyToAsync(output, ct);
                }
                await output.FlushAsync(ct);
                output.Flush(true);
                complete = true;
            }
        }
        finally { if (!complete) File.Delete(destination); }
        lock (_gate)
        {
            d.Path = destination;
            d.Filename = Path.GetFileName(destination);
            d.Status = "complete";
            d.CompletedAt = Iso(DateTimeOffset.UtcNow);
        }
        await PersistAsync();
        try { DeleteDirectory(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lock (_gate) d.CleanupError = $"Downloaded file is complete; temporary segments could not be removed: {e.Message}";
        }
        DownloadState copy;
        lock (_gate) copy = Clone(d);
        RaiseCompleted(copy);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) _closeTask ??= Task.Run(ShutdownAsync);
        return new ValueTask(_closeTask);
    }

    private async Task ShutdownAsync()
    {
        List<(CancellationTokenSource Cts, Task Task)> jobs;
        lock (_gate) { _closing = true; jobs = [.. _jobs.Values]; }
        await _timer.DisposeAsync();
        await Task.WhenAll(jobs.Select(StopAsync));
        await PersistAsync();
    }

    // ponytail: placeholder until Tasks 5/6 port HLS, paired tracks, conversion and YouTube.
    private static InvalidOperationException NotYetSupported() => new("This download type is not supported yet.");

    private static void DeleteDirectory(string dir) { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static JsonElement? Prop(JsonElement p, string key) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private static string? Str(JsonElement p, string key) => Prop(p, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static bool Flag(JsonElement p, string key) => Prop(p, key) is { ValueKind: JsonValueKind.True };

    private static string? OptionalDirectory(JsonElement p, string error) => Prop(p, "directory") is { } v
        ? v.ValueKind == JsonValueKind.String && Path.IsPathFullyQualified(v.GetString()!) ? v.GetString() : throw new InvalidOperationException(error)
        : null;

    private static string? OptionalCategory(JsonElement p) => Prop(p, "category") is { } v
        ? v.ValueKind == JsonValueKind.String && Names.Categories.Contains(v.GetString()!) ? v.GetString() : throw new InvalidOperationException("Invalid category.")
        : null;

    // Port of `scheduledAt ? new Date(scheduledAt).getTime() : null`, in Unix milliseconds.
    private static long? ParseWhen(JsonElement? value) => value switch
    {
        null => null,
        { ValueKind: JsonValueKind.String } s when s.GetString() is "" => null,
        { ValueKind: JsonValueKind.String } s when DateTimeOffset.TryParse(s.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) => t.ToUnixTimeMilliseconds(),
        { ValueKind: JsonValueKind.Number } n when n.TryGetDouble(out var ms) && double.IsFinite(ms) && Math.Abs(ms) <= 8.64e15 => ms == 0 ? null : (long)ms,
        _ => throw new InvalidOperationException("Invalid scheduled time."),
    };

    [GeneratedRegex(@"\.m3u8(?:[?#]|\z)", RegexOptions.IgnoreCase)]
    private static partial Regex HlsRe();

    [GeneratedRegex(@"\.mpd(?:[?#]|\z)", RegexOptions.IgnoreCase)]
    private static partial Regex MpdRe();

    [GeneratedRegex(@"^(?:audio:)?[A-Za-z0-9_-]+(?:\+[A-Za-z0-9_-]+)?\z")]
    private static partial Regex YoutubeFormatRe();

    [GeneratedRegex(@"^bytes ([0-9]+)-([0-9]+)/([0-9]+)\z")]
    private static partial Regex ContentRangeRe();

    [GeneratedRegex(@"^[0-9]+\z")]
    private static partial Regex DigitsRe();
}
