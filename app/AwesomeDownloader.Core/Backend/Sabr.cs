using System.Diagnostics;
using System.Net.Http.Headers;
using System.Web;
using Google.Protobuf;
using VideoStreaming;

namespace AwesomeDownloader.Core.Backend;

// Not retried: the session itself is unusable, so the engine falls back to yt-dlp instead.
internal sealed class SabrFatalException(string message) : InvalidOperationException(message);

// Port of googlevideo's SabrStream (VOD only): POST a VideoPlaybackAbrRequest, read UMP parts,
// append finished segments to each track's file, and repeat until every track reaches its last segment.
internal static class SabrStream
{
    private const int MaxRetries = 10;
    private const int MaxStalls = 3;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultStall = TimeSpan.FromSeconds(30);

    public static async Task<double> DownloadAsync(SabrSession session, IReadOnlyDictionary<string, string> headers, string? videoPath, string audioPath,
        Func<int, int, CancellationToken, ValueTask> onSegment, CancellationToken ct, TimeSpan? stallAfter = null)
    {
        await using var audioFile = Open(audioPath);
        await using var videoFile = videoPath is null || session.Video is null ? null : Open(videoPath);
        List<Track> tracks = [];
        if (videoFile is not null) tracks.Add(new Track(session.Video!, videoFile));
        tracks.Add(new Track(session.Audio, audioFile));
        await new Run(session, headers, tracks, onSegment, stallAfter ?? DefaultStall).ExecuteAsync(ct);
        foreach (var track in tracks) await track.File.FlushAsync(ct);
        return Math.Max(session.Video?.ApproxDurationMs ?? 0, session.Audio.ApproxDurationMs) / 1000.0;
    }

    private static FileStream Open(string path) => new(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

    private sealed class Track(SabrFormat format, FileStream file)
    {
        public SabrFormat Format { get; } = format;
        public FileStream File { get; } = file;
        public Misc.FormatId? FormatId { get; set; }
        public long EndSegment { get; set; }
        public HashSet<int> Done { get; } = [];
        public int FirstNum { get; set; } = -1;
        public int LastNum { get; set; } = -1;
        public long FirstStart { get; set; }
        public long LastEnd { get; set; }
        // Segments are written strictly in order, so reaching the last number means none is missing.
        public bool Finished => EndSegment > 0 && LastNum >= EndSegment;
        public int Next => !Done.Contains(0) ? 0 : LastNum < 0 ? 1 : LastNum + 1;
    }

    private sealed record Pending(Track Track, int Number, bool Init, long StartMs, long DurationMs, long Expected, MemoryStream Data);

    private sealed class Run(SabrSession session, IReadOnlyDictionary<string, string> headers, List<Track> tracks,
        Func<int, int, CancellationToken, ValueTask> onSegment, TimeSpan stallAfter)
    {
        private readonly Stopwatch _started = Stopwatch.StartNew();
        private readonly Dictionary<int, SabrContextUpdate> _contexts = [];
        private readonly HashSet<int> _active = [];
        private readonly Dictionary<uint, Pending> _pending = [];
        private Uri _url = session.StreamUrl;
        private NextRequestPolicy? _policy;
        private long _playerTimeMs;
        private int _requestNumber;
        private double _bandwidth;
        private int _rejections;
        private int _stalls;
        private long _lastProgress = Stopwatch.GetTimestamp();

        public async Task ExecuteAsync(CancellationToken ct)
        {
            while (!tracks.All(t => t.Finished))
            {
                if (Stopwatch.GetElapsedTime(_lastProgress) > stallAfter)
                {
                    if (++_stalls >= MaxStalls) throw new SabrFatalException("The YouTube stream stopped making progress.");
                    _lastProgress = Stopwatch.GetTimestamp();
                }
                if (_policy is { BackoffTimeMs: > 0 } policy)
                {
                    await Task.Delay(policy.BackoffTimeMs, ct);
                    policy.ClearBackoffTimeMs(); // a backoff applies to the next request only; the cookie stays
                }
                await WithRetryAsync(ct);
            }
        }

        private async Task WithRetryAsync(CancellationToken ct)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await FetchAsync(ct);
                    return;
                }
                catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or TimeoutException && !ct.IsCancellationRequested)
                {
                    if (attempt > MaxRetries) throw;
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(500 * Math.Pow(2, attempt - 1), 5000)), ct);
                }
            }
        }

        private async Task FetchAsync(CancellationToken ct)
        {
            // Header ids restart with every response; a partial segment from a failed one must not collect new bytes.
            _pending.Clear();
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(IdleTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, WithParam(_url, "rn", (_requestNumber++).ToString()))
            {
                Content = new ByteArrayContent(BuildRequest().ToByteArray()),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            foreach (var (k, v) in headers)
                if (k is not ("accept" or "accept-encoding")) request.Headers.TryAddWithoutValidation(k, v);
            request.Headers.TryAddWithoutValidation("accept", "application/vnd.yt-ump");
            request.Headers.TryAddWithoutValidation("accept-encoding", "identity");

            HttpResponseMessage response;
            try { response = await Http.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token); }
            catch (HttpRequestException)
            {
                if (NextFallback(_url) is { } fallback) _url = fallback;
                throw;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The YouTube stream timed out."); }
            using (response)
            {
                var status = (int)response.StatusCode;
                if (status is 401 or 403 or 404 or 410) throw new SabrFatalException($"YouTube refused this browser session (HTTP {status}).");
                if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    _url = Trusted(location.OriginalString);
                    throw new IOException("YouTube moved the stream.");
                }
                if (status is < 200 or > 299) throw new IOException($"YouTube answered HTTP {status}.");
                if (response.Content.Headers.ContentType?.MediaType != "application/vnd.yt-ump") throw new IOException("YouTube sent an unexpected response.");
                await using var body = new MeteredStream(await response.Content.ReadAsStreamAsync(idle.Token), idle);
                try
                {
                    await foreach (var (type, payload) in Ump.ReadPartsAsync(body, idle.Token)) await HandleAsync(type, payload, idle, ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The YouTube stream timed out."); }
                if (body.BytesPerSecond is { } rate) _bandwidth = rate * 0.9;
            }
            var initialized = tracks.Where(t => t.FormatId is not null).ToList();
            if (initialized.Count > 0) _playerTimeMs = initialized.All(t => t.FirstNum >= 0) ? initialized.Min(t => t.LastEnd) : 0;
        }

        private VideoPlaybackAbrRequest BuildRequest()
        {
            var elapsed = (long)_started.Elapsed.TotalMilliseconds;
            var audio = session.Audio;
            var abr = new ClientAbrState
            {
                PlayerTimeMs = _playerTimeMs, ElapsedWallTimeMs = elapsed, TimeSinceLastSeek = elapsed, TimeSinceLastActionMs = elapsed,
                BandwidthEstimate = (long)Math.Round(_bandwidth), DrcEnabled = !audio.IsVb && audio.IsDrc, EnableVoiceBoost = audio.IsVb,
                Visibility = 2, EnableSabrHostFallback = true, ClientViewportIsFlexible = false, SupportsChangeType = false,
                EnabledTrackTypesBitfield = session.EnabledTrackTypes,
            };
            if (audio.AudioTrackId is { } trackId) abr.AudioTrackId = trackId;
            if (SabrCapabilities.Build(session.Video, audio) is { } caps) abr.MediaCapabilities = caps;
            if (session.Video is { } video) abr.StickyResolution = video.Height;

            var context = new StreamerContext { ClientInfo = session.Client };
            if (session.PoToken is { } token) context.PoToken = token;
            if (_policy is { HasPlaybackCookie: true } policy) context.PlaybackCookie = policy.PlaybackCookie;
            foreach (var (type, update) in _contexts)
            {
                if (_active.Contains(type)) context.SabrContexts.Add(new StreamerContext.Types.SabrContext { Type = type, Value = update.Value });
                else context.UnsentSabrContexts.Add(type);
            }

            var request = new VideoPlaybackAbrRequest { ClientAbrState = abr, VideoPlaybackUstreamerConfig = session.UstreamerConfig, StreamerContext = context };
            foreach (var track in tracks)
            {
                if (track.FormatId is not { } id) continue;
                request.InitializationFormatIds.Add(id);
                if (track.FirstNum < 0) continue;
                var duration = track.LastEnd - track.FirstStart;
                request.BufferedRanges.Add(new BufferedRange
                {
                    FormatId = id, StartTimeMs = track.FirstStart, DurationMs = duration, StartSegmentIndex = track.FirstNum, EndSegmentIndex = track.LastNum,
                    TimeRange = new TimeRange { StartTicks = track.FirstStart, DurationTicks = duration, Timescale = 1000 },
                });
            }
            request.SelectedAudioFormatIds.Add(audio.FormatId);
            if (session.Video is { } selected) request.SelectedVideoFormatIds.Add(selected.FormatId);
            return request;
        }

        private async Task HandleAsync(int type, byte[] payload, CancellationTokenSource idle, CancellationToken ct)
        {
            switch ((UMPPartId)type)
            {
                case UMPPartId.SabrError when Decode(SabrError.Parser, payload) is { } error:
                    throw new SabrFatalException($"YouTube refused the stream ({error.Type} {error.Code}).");
                case UMPPartId.FormatInitializationMetadata when Decode(FormatInitializationMetadata.Parser, payload) is { } fim
                    && fim.VideoId == session.VideoId && fim.FormatId is { } formatId && Find(Key(formatId.Itag, formatId.Xtags)) is { FormatId: null } track:
                    track.FormatId = formatId;
                    track.EndSegment = fim.EndSegmentNum;
                    break;
                case UMPPartId.MediaHeader when Decode(MediaHeader.Parser, payload) is { } header && header.VideoId == session.VideoId:
                    QueueSegment(header);
                    break;
                case UMPPartId.Media when payload.Length > 0 && _pending.TryGetValue(payload[0], out var pending):
                    pending.Data.Write(payload, 1, payload.Length - 1);
                    break;
                case UMPPartId.MediaEnd when payload.Length > 0 && _pending.Remove(payload[0], out var finished):
                    await FinishSegmentAsync(finished, idle, ct);
                    break;
                case UMPPartId.NextRequestPolicy:
                    _policy = Decode(NextRequestPolicy.Parser, payload);
                    break;
                case UMPPartId.SabrRedirect when Decode(SabrRedirect.Parser, payload) is { Url.Length: > 0 } redirect:
                    _url = Trusted(redirect.Url);
                    break;
                case UMPPartId.SabrContextUpdate when Decode(SabrContextUpdate.Parser, payload) is { HasType: true, Value.Length: > 0 } update:
                    if (update.WritePolicy == SabrContextUpdate.Types.SabrContextWritePolicy.KeepExisting && _contexts.ContainsKey(update.Type)) break;
                    _contexts[update.Type] = update;
                    if (update.SendByDefault) _active.Add(update.Type);
                    break;
                case UMPPartId.SabrContextSendingPolicy when Decode(SabrContextSendingPolicy.Parser, payload) is { } sending:
                    _active.UnionWith(sending.StartPolicy);
                    _active.ExceptWith(sending.StopPolicy);
                    foreach (var discard in sending.DiscardPolicy) _contexts.Remove(discard);
                    break;
                case UMPPartId.StreamProtectionStatus when Decode(StreamProtectionStatus.Parser, payload) is { Status: 3 } protection:
                    if (++_rejections >= (protection.MaxRetries > 0 ? protection.MaxRetries : 5))
                        throw new SabrFatalException("YouTube rejected this browser session. Play the video in the browser for a moment, then download again.");
                    break;
                case UMPPartId.ReloadPlayerResponse:
                    // Reloading needs a fresh player response, which only the browser can provide.
                    throw new SabrFatalException("YouTube asked for a fresh session. Reopen the video in the browser and download again.");
            }
        }

        private void QueueSegment(MediaHeader header)
        {
            var key = header.FormatId is { HasItag: true } id ? Key(id.Itag, id.Xtags) : Key(header.Itag, header.Xtags);
            if (Find(key) is not { FormatId: not null } track) return;
            var init = header.IsInitializationSegment;
            var number = init ? 0 : header.SegmentNum;
            if (track.Done.Contains(number)) return;
            var start = header.StartMs > 0 ? header.StartMs
                : header.TimeRange is { StartTicks: > 0, Timescale: > 0 } s ? (long)Math.Floor(s.StartTicks * 1000.0 / s.Timescale) : 0;
            var duration = header.DurationMs > 0 ? header.DurationMs
                : header.TimeRange is { DurationTicks: > 0, Timescale: > 0 } d ? (long)Math.Ceiling(d.DurationTicks * 1000.0 / d.Timescale)
                : !init && track.Format.TargetDurationSec is > 0 and var target ? (long)(target * 1000) : 0;
            _pending[header.HeaderId] = new Pending(track, number, init, start, duration, header.SegmentLengthBytes, new MemoryStream());
        }

        private async Task FinishSegmentAsync(Pending segment, CancellationTokenSource idle, CancellationToken ct)
        {
            var track = segment.Track;
            // Short or out-of-order segments are not written: the buffered range stops before them, so the server sends them again.
            if (segment.Expected > 0 && segment.Data.Length != segment.Expected || segment.Number != track.Next) return;
            if (!segment.Init && segment.DurationMs <= 0) throw new SabrFatalException("YouTube sent a segment without a duration.");
            segment.Data.Position = 0;
            await segment.Data.CopyToAsync(track.File, ct);
            track.Done.Add(segment.Number);
            if (!segment.Init)
            {
                if (track.FirstNum < 0) (track.FirstNum, track.FirstStart) = (segment.Number, segment.StartMs);
                (track.LastNum, track.LastEnd) = (segment.Number, segment.StartMs + segment.DurationMs);
                _lastProgress = Stopwatch.GetTimestamp();
                _stalls = 0;
            }
            // A throttled callback is not a stalled server: the body read resets the idle timer.
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            await onSegment(track.Format.Itag, (int)segment.Data.Length, ct);
        }

        private Track? Find(string key) => tracks.FirstOrDefault(t => t.Format.Key == key);

        // Requests carry the browser's cookies, so the stream may only move to googlevideo over https or stay on its current host.
        private Uri Trusted(string location)
        {
            if (!Uri.TryCreate(_url, location, out var next) || next.UserInfo.Length > 0
                || !(next.Scheme == Uri.UriSchemeHttps && (next.IdnHost == "googlevideo.com" || next.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal))
                    || next.Scheme == _url.Scheme && next.Authority == _url.Authority))
                throw new SabrFatalException("YouTube redirected the stream to an unexpected address.");
            return next;
        }
    }

    private static string Key(int itag, string? xtags) => $"{itag}:{xtags}";

    private static T? Decode<T>(MessageParser<T> parser, byte[] payload) where T : class, IMessage<T>
    {
        if (payload.Length == 0) return null;
        try { return parser.ParseFrom(payload); }
        catch (InvalidProtocolBufferException) { return null; }
    }

    // Replaces one query parameter and leaves the rest byte-for-byte (googlevideo URLs are signed).
    private static Uri WithParam(Uri url, string name, string value)
    {
        var query = url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Where(p => !p.StartsWith(name + "=", StringComparison.Ordinal));
        return new UriBuilder(url) { Query = string.Join('&', query.Append($"{name}={Uri.EscapeDataString(value)}")) }.Uri;
    }

    // Port of urlUtils.getNextFallbackUrl: the next host in the `mn` list.
    internal static Uri? NextFallback(Uri url)
    {
        var query = HttpUtility.ParseQueryString(url.Query);
        if (query["fvip"] is not { Length: > 0 } fvip || query["mn"] is not { Length: > 0 } mn) return null;
        var nodes = mn.Split(',');
        var next = (int.TryParse(query["fallback_count"], out var count) ? count : 0) + 1;
        if (next >= nodes.Length || nodes[next].Length == 0) return null;
        var dot = url.Host.IndexOf('.');
        var host = $"{(url.Host.StartsWith("rr", StringComparison.Ordinal) ? "rr" : "r")}{fvip}---{nodes[next]}{(dot < 0 ? "" : url.Host[dot..])}";
        return WithParam(new UriBuilder(url) { Host = host }.Uri, "fallback_count", next.ToString());
    }

    // Resets the idle timer before every read and measures throughput, excluding the first read (it carries TTFB).
    private sealed class MeteredStream(Stream inner, CancellationTokenSource idle) : Stream
    {
        private long _bytes;
        private TimeSpan _time;
        private bool _first = true;

        public double? BytesPerSecond => _time > TimeSpan.Zero ? _bytes / _time.TotalSeconds : null;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            idle.CancelAfter(IdleTimeout);
            var start = Stopwatch.GetTimestamp();
            var n = await inner.ReadAsync(buffer, cancellationToken);
            if (!_first && n > 0)
            {
                _bytes += n;
                _time += Stopwatch.GetElapsedTime(start);
            }
            _first = false;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

public sealed partial class DownloadEngine
{
    // Port of runSabr (engine.mjs:538-561). Not resumable: every run starts clean.
    private async Task RunSabrAsync(DownloadState d, SabrSession session, CancellationToken ct)
    {
        var dir = Path.Combine(_partsDirectory, d.Id);
        DeleteDirectory(dir);
        Directory.CreateDirectory(dir);
        SabrFormat[] picked = session.Video is { } video ? [video, session.Audio] : [session.Audio];
        List<SegmentState> segments = [.. picked.Select(f => new SegmentState { Start = 0, End = f.ContentLength > 0 ? f.ContentLength - 1 : null })];
        lock (_gate)
        {
            d.Kind = "sabr";
            d.Resumable = false;
            d.Downloaded = 0;
            d.Total = picked.All(f => f.ContentLength > 0) ? picked.Sum(f => f.ContentLength) : null;
            d.Segments = segments;
            d.Connections = picked.Length;
            d.Status = "downloading";
        }
        RaiseChanged();
        double duration;
        try
        {
            duration = await SabrStream.DownloadAsync(session, Http.CleanHeaders(d.Headers),
                session.Video is null ? null : Path.Combine(dir, "0.part"), Path.Combine(dir, session.Video is null ? "0.part" : "1.part"),
                async (itag, bytes, token) =>
                {
                    await ThrottleAsync(bytes, token);
                    lock (_gate)
                    {
                        d.Downloaded += bytes;
                        segments[Array.FindIndex(picked, f => f.Itag == itag)].Downloaded += bytes;
                    }
                }, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // An expired or rejected session will not recover; Retry goes through yt-dlp at the same itags.
            lock (_gate)
            {
                d.Sabr = null;
                d.Notice = "The browser's YouTube session stopped working; Retry downloads this video with yt-dlp instead.";
            }
            throw;
        }
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            d.Status = "assembling";
            d.Speed = 0;
            d.Duration = duration > 0 ? duration : null;
            if (!d.ExplicitFilename) d.Filename = Names.SafeFilename($"{session.VideoId}.{d.OutputFormat}");
            if (!d.ExplicitCategory) d.Category = session.Video is null ? "Audio" : "Video";
        }
        RaiseChanged();
        var output = session.Video is null
            ? await Media.ConvertMediaAsync(Tools.Ffmpeg, dir, [Path.Combine(dir, "0.part")], "mp3", ct)
            : await Media.MuxTracksAsync(Tools.Ffmpeg, dir, 1, 2, ct);
        lock (_gate)
        {
            d.Total = d.Downloaded = new FileInfo(output).Length;
            d.Segments = [new SegmentState { Start = 0, End = d.Total - 1, Downloaded = d.Downloaded, Done = true }];
        }
        await AssembleAsync(d, dir, ct, [output], true);
    }
}
