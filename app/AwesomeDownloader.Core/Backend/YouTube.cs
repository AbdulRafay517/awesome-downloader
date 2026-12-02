using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;

namespace AwesomeDownloader.Core.Backend;

// A refusal the bridge maps to an HTTP status (JS `{code, statusCode}`).
public sealed class YouTubeException(string message, string code, int statusCode) : InvalidOperationException(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public sealed record YoutubeProgress(long Downloaded, long? Total, double Speed, string Status);

public sealed record YoutubeResult(string Output, long Size, JsonObject Choice);

// Port of core/youtube.mjs.
public static partial class YouTube
{
    private static readonly string[] Hosts = ["youtube.com", "www.youtube.com", "m.youtube.com"];
    private static readonly string[] Protocols = ["https", "http", "m3u8_native", "m3u8"];

    public static string? YoutubeUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var u) || u.Scheme != "https" || u.UserInfo.Length > 0) return null;
        var host = u.Host.ToLowerInvariant();
        var id = host == "youtu.be" ? u.AbsolutePath[1..]
            : !Hosts.Contains(host) ? null
            : u.AbsolutePath == "/watch" ? HttpUtility.ParseQueryString(u.Query)["v"]
            : ShortOrEmbed().Match(u.AbsolutePath) is { Success: true } m ? m.Groups[2].Value : null;
        return VideoId().IsMatch(id ?? "") ? "https://www.youtube.com/watch?v=" + id : null;
    }

    public static IReadOnlyList<JsonObject> ChoicesFromInfo(JsonElement info, string url)
    {
        if (Truthy(info, "is_live") || Text(info, "live_status") == "is_live") throw new InvalidOperationException("Live YouTube streams are not supported yet.");
        List<JsonElement> formats = [.. (Get(info, "formats") is { ValueKind: JsonValueKind.Array } all ? all.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Where(f => !Truthy(f, "has_drm") && Text(f, "url") is { Length: > 0 } && Protocols.Contains(Text(f, "protocol")))];
        var audio = formats.Where(f => Text(f, "vcodec") == "none" && Text(f, "acodec") != "none" && Text(f, "ext") == "m4a" && !(Text(f, "format_id") ?? "").Contains("drc"))
            .OrderByDescending(f => Num(f, "abr")).Cast<JsonElement?>().FirstOrDefault();
        var groups = new Dictionary<double, JsonElement>();
        foreach (var f in formats.Where(f => Text(f, "vcodec") is { Length: > 0 } and not "none" && Text(f, "ext") == "mp4" && Num(f, "height") != 0))
        {
            if (Text(f, "acodec") == "none" && audio is null) continue;
            // Prefer a direct H.264 stream at each height for Windows compatibility.
            if (!groups.TryGetValue(Num(f, "height"), out var old) || Score(f) > Score(old)) groups[Num(f, "height")] = f;
        }
        var title = Text(info, "title") is { Length: > 0 } t ? t[..Math.Min(t.Length, 180)] : "YouTube video";
        var duration = Num(info, "duration");
        List<JsonObject> result = [.. groups.Values.OrderByDescending(f => Num(f, "height")).Select(f =>
        {
            var paired = Text(f, "acodec") == "none";
            return new JsonObject
            {
                ["url"] = url, ["provider"] = "youtube", ["youtubeFormat"] = Text(f, "format_id") + (paired ? "+" + Text(audio!.Value, "format_id") : ""),
                ["format"] = "MP4", ["quality"] = Num(f, "height").ToString(CultureInfo.InvariantCulture) + "p", ["fps"] = Num(f, "fps"), ["audioState"] = "Video + audio",
                ["title"] = title, ["outputFormat"] = "mp4", ["estimatedSize"] = (long)(Size(f) + (paired ? Size(audio!.Value) : 0)), ["duration"] = duration,
            };
        })];
        if (audio is { } a)
            result.Add(new JsonObject
            {
                ["url"] = url, ["provider"] = "youtube", ["youtubeFormat"] = "audio:" + Text(a, "format_id"), ["format"] = "MP3", ["quality"] = "",
                ["audioState"] = "Audio only", ["title"] = title, ["outputFormat"] = "mp3", ["duration"] = duration,
            });
        if (result.Count == 0) throw new InvalidOperationException("No downloadable video/audio formats were found. This video may require sign-in or may be unavailable.");
        return result;
    }

    public static Exception YoutubeError(string raw)
    {
        if (RateLimitRe().IsMatch(raw))
            return new YouTubeException("YouTube is temporarily refusing requests (too many requests). Wait before trying again. Repeated clicks will not help; this app does not currently support YouTube sign-in verification.", "YOUTUBE_RATE_LIMIT", 429);
        if (VerificationRe().IsMatch(raw))
            return new YouTubeException("YouTube requires sign-in or browser verification for this request. The downloader cannot currently complete that verification.", "YOUTUBE_VERIFICATION", 422);
        var line = raw.Split('\n').LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal)) ?? raw;
        var message = UrlRe().Replace(line, "[URL]").Trim();
        return new InvalidOperationException(message.Length > 0 ? message[..Math.Min(message.Length, 700)] : "YouTube download failed.");
    }

    // ponytail: the browser's SABR session becomes a yt-dlp download by itags; the SABR protocol itself is not ported.
    public static (string Url, string YoutubeFormat, string OutputFormat) MapSabr(JsonElement sabr)
    {
        var videoId = Get(sabr, "videoId") is { ValueKind: JsonValueKind.String } v ? v.GetString()! : "";
        var audioItag = Itag(Get(sabr, "audioItag"));
        var hasVideo = Get(sabr, "videoItag") is { ValueKind: not JsonValueKind.Null };
        var videoItag = Itag(Get(sabr, "videoItag"));
        if (!VideoId().IsMatch(videoId) || audioItag is null || hasVideo && videoItag is null) throw new InvalidOperationException("Invalid YouTube SABR session.");
        return ("https://www.youtube.com/watch?v=" + videoId, videoItag is null ? $"audio:{audioItag}" : $"{videoItag}+{audioItag}", videoItag is null ? "mp3" : "mp4");
    }

    private static int? Itag(JsonElement? e) => e is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var i) && i is >= 0 and <= 99999 ? i : null;

    private static double Score(JsonElement v) =>
        (Text(v, "protocol") == "https" ? 100 : 0) + (Text(v, "vcodec")!.StartsWith("avc", StringComparison.Ordinal) ? 50 : 0) + Num(v, "fps") / 100;

    private static double Size(JsonElement f) => Num(f, "filesize") is var n && n != 0 ? n : Num(f, "filesize_approx");

    private static JsonElement? Get(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) ? v : null;

    // JS `String(x)` for the string and number values yt-dlp emits.
    internal static string? Text(JsonElement e, string key) => Get(e, key) switch
    {
        { ValueKind: JsonValueKind.String } v => v.GetString(),
        { ValueKind: JsonValueKind.Number } v => v.GetRawText(),
        _ => null,
    };

    // JS `x || 0` for numbers.
    internal static double Num(JsonElement e, string key) => Get(e, key) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : 0;

    private static bool Truthy(JsonElement e, string key) => Get(e, key) switch
    {
        { ValueKind: JsonValueKind.True or JsonValueKind.Object or JsonValueKind.Array } => true,
        { ValueKind: JsonValueKind.String } v => v.GetString()!.Length > 0,
        { ValueKind: JsonValueKind.Number } v => v.GetDouble() != 0,
        _ => false,
    };

    [GeneratedRegex(@"^/(shorts|embed)/([^/]+)\z")]
    private static partial Regex ShortOrEmbed();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}\z")]
    private static partial Regex VideoId();

    [GeneratedRegex("HTTP Error 429|Too Many Requests", RegexOptions.IgnoreCase)]
    private static partial Regex RateLimitRe();

    [GeneratedRegex("confirm.{0,20}not a bot|Sign in|login required|cookies-from-browser", RegexOptions.IgnoreCase)]
    private static partial Regex VerificationRe();

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex UrlRe();
}

// yt-dlp runner with the JS module-level formats cache, concurrency cap and rate-limit window as instance state.
// The engine and the bridge share one instance (DownloadEngine.YouTube). All state is touched only under _gate.
public sealed class YouTubeService(ToolPaths tools)
{
    private const long WindowMs = 120_000;
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly object _gate = new();
    private readonly OrderedDictionary<string, (Task<IReadOnlyList<JsonObject>> Task, long Expires)> _cache = [];
    private int _active;
    private long _rateLimitUntil;

    internal long RateLimitUntil { get { lock (_gate) return _rateLimitUntil; } }

    // Each caller gets its own copies of the cached choices, free to parent or mutate.
    public async Task<IReadOnlyList<JsonObject>> FormatsAsync(string url, CancellationToken ct)
    {
        var canonical = YouTube.YoutubeUrl(url) ?? throw new InvalidOperationException("A valid YouTube video URL is required.");
        var ytDlp = YtDlp();
        Task<IReadOnlyList<JsonObject>> task;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (_cache.TryGetValue(canonical, out var hit) && hit.Expires > now) task = hit.Task;
            else
            {
                if (now < _rateLimitUntil) throw YouTube.YoutubeError("HTTP Error 429");
                if (_active >= 2) throw new InvalidOperationException("Already checking two videos. Try again shortly.");
                _active++;
                // Concurrent callers share this one run, so it never takes a caller's token; each caller waits with its own.
                var run = new TaskCompletionSource<IReadOnlyList<JsonObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
                task = run.Task;
                _cache[canonical] = (task, now + WindowMs);
                if (_cache.Count > 20) _cache.RemoveAt(0);
                _ = Task.Run(() => ResolveAsync(ytDlp, canonical, run));
            }
        }
        return [.. (await task.WaitAsync(ct)).Select(choice => (JsonObject)choice.DeepClone())];
    }

    public async Task<YoutubeResult> DownloadAsync(string url, string? formatKey, string directory, int speedLimitKbps,
        Action<JsonObject> onMetadata, Action<YoutubeProgress> onProgress, CancellationToken ct)
    {
        var formats = await FormatsAsync(url, ct);
        ct.ThrowIfCancellationRequested();
        // A key outside the choices (a SABR-mapped itag) reaches `-f` unchanged.
        var choice = formatKey is null ? formats.FirstOrDefault(f => (string?)f["format"] == "MP4")
            : formats.FirstOrDefault(f => (string?)f["youtubeFormat"] == formatKey) ?? (formats.Count > 0 ? Passthrough(formats[0], formatKey) : null);
        if (choice is null) throw new InvalidOperationException("This YouTube format is no longer available. Refresh the video menu.");
        onMetadata(choice);
        var key = (string)choice["youtubeFormat"]!;
        var audio = key.StartsWith("audio:", StringComparison.Ordinal);
        List<string> args = ["--newline", "--progress", "--progress-delta", "0.5", "--progress-template", "download:ADPROGRESS:%(progress)j",
            "-f", audio ? key[6..] : key, "-o", Path.Combine(directory, "media.%(ext)s")];
        if (speedLimitKbps > 0) args.AddRange(["--limit-rate", (speedLimitKbps * 1024L).ToString(CultureInfo.InvariantCulture)]);
        args.AddRange(audio ? ["--extract-audio", "--audio-format", "mp3"] : ["--merge-output-format", "mp4"]);
        args.Add(YouTube.YoutubeUrl(url)!);
        var estimated = (long?)choice["estimatedSize"];
        long? total = estimated > 0 ? estimated : null;
        var finished = new HashSet<string>();
        long completed = 0;
        await RunAsync(YtDlp(), args, line =>
        {
            if (!line.StartsWith("ADPROGRESS:", StringComparison.Ordinal)) return;
            try
            {
                using var doc = JsonDocument.Parse(line[11..]);
                var p = doc.RootElement;
                var file = YouTube.Text(p, "filename") is { Length: > 0 } fn ? fn : YouTube.Text(p, "tmpfilename") is { Length: > 0 } tn ? tn : "media";
                var downloaded = (long)YouTube.Num(p, "downloaded_bytes");
                var done = YouTube.Text(p, "status") == "finished";
                if (done && finished.Add(file)) completed += downloaded;
                onProgress(new YoutubeProgress(completed + (finished.Contains(file) ? 0 : downloaded), total, YouTube.Num(p, "speed"), done ? "assembling" : "downloading"));
            }
            // Deliberate swallow, like the JS `catch{}`: a malformed progress line must not fail the download.
            catch (JsonException) { }
        }, null, ct);
        var output = Path.Combine(directory, "media." + (audio ? "mp3" : "mp4"));
        var size = new FileInfo(output).Length;
        if (size == 0) throw new InvalidOperationException("YouTube returned an empty file.");
        return new YoutubeResult(output, size, choice);
    }

    private static JsonObject Passthrough(JsonObject first, string key)
    {
        var audio = key.StartsWith("audio:", StringComparison.Ordinal);
        return new JsonObject
        {
            ["url"] = (string?)first["url"], ["provider"] = "youtube", ["youtubeFormat"] = key, ["format"] = audio ? "MP3" : "MP4",
            ["title"] = (string?)first["title"], ["outputFormat"] = audio ? "mp3" : "mp4", ["estimatedSize"] = null, ["duration"] = (double?)first["duration"],
        };
    }

    private string YtDlp() => tools.YtDlp is { } path && File.Exists(path) ? path : throw new InvalidOperationException("YouTube support is not included in this build.");

    // Only the run itself re-arms the expiry and the rate-limit window, once, before any caller sees the outcome
    // (JS: the caller that started the run); cache hits on a failure never extend them.
    private async Task ResolveAsync(string ytDlp, string url, TaskCompletionSource<IReadOnlyList<JsonObject>> run)
    {
        IReadOnlyList<JsonObject> choices;
        try
        {
            var raw = await RunAsync(ytDlp, ["--skip-download", "--dump-single-json", url], null, TimeSpan.FromSeconds(45), CancellationToken.None);
            using var doc = JsonDocument.Parse(raw);
            choices = YouTube.ChoicesFromInfo(doc.RootElement, url);
        }
        catch (Exception e)
        {
            lock (_gate)
            {
                _active--;
                var now = Environment.TickCount64;
                if (e is YouTubeException { Code: "YOUTUBE_RATE_LIMIT" }) _rateLimitUntil = now + WindowMs;
                // Retain short-lived failures as well as successes so repeated menu clicks do not hammer the same video.
                if (_cache.TryGetValue(url, out var entry) && entry.Task == run.Task) _cache[url] = (run.Task, now + WindowMs);
            }
            run.SetException(e);
            return;
        }
        lock (_gate) _active--;
        run.SetResult(choices);
    }

    private async Task<string> RunAsync(string ytDlp, IEnumerable<string> args, Action<string>? onLine, TimeSpan? timeout, CancellationToken ct)
    {
        var info = new ProcessStartInfo(ytDlp)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8,
        };
        foreach (var arg in (string[])["--ignore-config", "--no-playlist", "--no-colors"]) info.ArgumentList.Add(arg);
        if (tools.Deno is { } deno) { info.ArgumentList.Add("--js-runtimes"); info.ArgumentList.Add("deno:" + deno); }
        foreach (var arg in new[] { "--ffmpeg-location", tools.Ffmpeg }.Concat(args)) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        ChildJob.Shared.Assign(process);
        var stderr = Media.TailAsync(process.StandardError, 4000);
        var stdout = ReadStdoutAsync(process, onLine);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } t) limit.CancelAfter(t);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            await Media.KillAsync(process, stdout, stderr);
            ct.ThrowIfCancellationRequested();
            throw YouTube.YoutubeError("YouTube request timed out.");
        }
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode == 0 && output is not null) return output;
        throw YouTube.YoutubeError(output is null ? "YouTube response exceeded its size limit." : error);
    }

    // Collects stdout (32 MiB cap) or streams it as lines (1 MiB pending cap); returns null after killing an overflowing process.
    private static async Task<string?> ReadStdoutAsync(Process process, Action<string>? onLine)
    {
        var text = new StringBuilder();
        var buffer = new char[81920];
        for (int n; (n = await process.StandardOutput.ReadAsync(buffer)) > 0;)
        {
            text.Append(buffer, 0, n);
            if (onLine is not null)
            {
                var pending = text.ToString();
                var start = 0;
                for (int at; (at = pending.IndexOf('\n', start)) >= 0; start = at + 1) onLine(pending[start..at]);
                text.Remove(0, start);
            }
            if (text.Length > (onLine is null ? 32 * 1024 * 1024 : 1024 * 1024))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* Already exited. */ }
                return null;
            }
        }
        return text.ToString();
    }
}

public sealed partial class DownloadEngine
{
    // Port of the YouTube branch of run (engine.mjs:220-227).
    private async Task RunYoutubeAsync(DownloadState d, CancellationToken ct)
    {
        var dir = Path.Combine(_partsDirectory, d.Id);
        Directory.CreateDirectory(dir);
        lock (_gate) { d.Kind = "youtube"; d.Resumable = true; d.Connections = 1; }
        var result = await YouTube.DownloadAsync(d.Url, d.YoutubeFormat, dir, _settings.SpeedLimitKbps, choice =>
        {
            lock (_gate)
            {
                d.Filename = Names.SafeFilename($"{(string?)choice["title"]}.{(string?)choice["outputFormat"]}");
                d.Duration = (double?)choice["duration"];
            }
            RaiseChanged();
        }, p =>
        {
            lock (_gate)
            {
                d.Downloaded = p.Downloaded;
                d.Total = p.Total;
                d.Speed = p.Speed;
                d.Status = p.Status;
                d.Estimated = true;
                d.Segments = [new SegmentState { Start = 0, End = p.Total - 1, Downloaded = p.Downloaded }];
            }
            RaiseChanged();
        }, ct);
        var format = (string?)result.Choice["outputFormat"];
        lock (_gate)
        {
            d.Filename = Names.SafeFilename($"{(string?)result.Choice["title"]}.{format}");
            d.Duration = (double?)result.Choice["duration"];
            d.Category = format == "mp3" ? "Audio" : "Video";
            d.Total = d.Downloaded = result.Size;
            d.Estimated = false;
            d.Segments = [new SegmentState { Start = 0, End = result.Size - 1, Downloaded = result.Size, Done = true }];
        }
        await AssembleAsync(d, dir, ct, [result.Output], true);
    }
}
