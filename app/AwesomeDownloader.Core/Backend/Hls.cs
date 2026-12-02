using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AwesomeDownloader.Core.Backend;

public sealed record HlsVariant(string Url, double Bandwidth, string? Resolution, string? AudioGroup, string? AudioUrl);

public abstract record HlsPlan
{
    private HlsPlan() { }
    public sealed record Variants(IReadOnlyList<HlsVariant> Items) : HlsPlan;
    public sealed record Media(IReadOnlyList<string> Urls, double Duration, string Extension) : HlsPlan;
}

public sealed record ResolvedHls(IReadOnlyList<string> Urls, double Duration, string Extension, string Source, string Identity, ResolvedHls? Audio = null);

// Port of core/hls.mjs.
public static partial class Hls
{
    // JSON.stringify does not escape HTML-sensitive characters such as `&`; the relaxed encoder matches it for ASCII URLs.
    private static readonly JsonSerializerOptions IdentityJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Identity(IReadOnlyList<string> urls) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(urls, IdentityJson)));

    private static string Origin(string url) => new Uri(url).GetLeftPart(UriPartial.Authority);

    public static Dictionary<string, string> ScopedHeaders(IReadOnlyDictionary<string, string> headers, string sourceUrl, string targetUrl)
    {
        var next = headers.ToDictionary(h => h.Key, h => h.Value);
        if (Origin(sourceUrl) != Origin(targetUrl)) foreach (var k in new[] { "cookie", "authorization", "origin" }) next.Remove(k);
        return next;
    }

    private static Dictionary<string, string> Attrs(string line)
    {
        var fields = new Dictionary<string, string>();
        foreach (Match m in AttrRe().Matches(line)) fields[m.Groups[1].Value] = QuoteRe().Replace(m.Groups[2].Value, "");
        return fields;
    }

    private static string Resolve(string? relative, string baseUrl) => Http.ValidUrl(new Uri(new Uri(baseUrl), relative ?? "").AbsoluteUri);

    // Number.parseFloat: the longest numeric prefix, NaN (here 0) when there is none.
    private static double ParseFloatPrefix(string s) =>
        FloatRe().Match(JsTrim(s)) is { Success: true } m && double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    // JS trim()/trimStart() also strip U+FEFF (a UTF-8 BOM decodes to it); .NET Trim() does not.
    private static string JsTrim(string s) => JsTrimRe().Replace(s, "");

    public static HlsPlan Parse(string text, string baseUrl)
    {
        if (!JsTrim(text).StartsWith("#EXTM3U", StringComparison.Ordinal)) throw new InvalidOperationException("The server did not return an HLS playlist.");
        var lines = LineRe().Split(text).Select(JsTrim).Where(l => l.Length > 0).ToList();
        var variants = new List<HlsVariant>();
        var segments = new List<string>();
        Dictionary<string, string>? variant = null;
        double duration = 0;
        string? map = null;
        var encrypted = false;
        var audio = new Dictionary<string, string>();
        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var a = Attrs(line);
                if (a.GetValueOrDefault("TYPE") == "AUDIO" && a.GetValueOrDefault("URI") is { Length: > 0 } uri && a.GetValueOrDefault("GROUP-ID") is { Length: > 0 } group &&
                    (!audio.ContainsKey(group) || a.GetValueOrDefault("DEFAULT") == "YES"))
                    audio[group] = Resolve(uri, baseUrl);
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) variant = Attrs(line);
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal)) { if (Attrs(line).GetValueOrDefault("METHOD") != "NONE") encrypted = true; }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal)) throw new InvalidOperationException("HLS byte-range playlists are not supported yet.");
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var a = Attrs(line);
                if (a.GetValueOrDefault("BYTERANGE") is { Length: > 0 }) throw new InvalidOperationException("HLS byte-range initialization is not supported yet.");
                var next = Resolve(a.GetValueOrDefault("URI"), baseUrl);
                if (map is not null && map != next) throw new InvalidOperationException("HLS streams with changing initialization maps are not supported yet.");
                map = next;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal)) duration += ParseFloatPrefix(line[8..]);
            else if (!line.StartsWith('#'))
            {
                var url = Resolve(line, baseUrl);
                if (variant is null) { segments.Add(url); continue; }
                variants.Add(new HlsVariant(url,
                    double.TryParse(variant.GetValueOrDefault("BANDWIDTH"), NumberStyles.Float, CultureInfo.InvariantCulture, out var bw) && double.IsFinite(bw) ? bw : 0,
                    variant.GetValueOrDefault("RESOLUTION") is { Length: > 0 } r ? r : null, variant.GetValueOrDefault("AUDIO"), null));
                variant = null;
            }
        }
        if (encrypted) throw new InvalidOperationException("Encrypted HLS is not supported by this build.");
        if (variants.Count > 0)
            return new HlsPlan.Variants([.. variants.Select(v => v with { AudioUrl = v.AudioGroup is null ? null : audio.GetValueOrDefault(v.AudioGroup) })
                .OrderByDescending(v => v.Bandwidth)]);
        if (!lines.Contains("#EXT-X-ENDLIST")) throw new InvalidOperationException("Live HLS streams are not supported yet. Choose an on-demand video.");
        if (segments.Count is 0 or > 20000) throw new InvalidOperationException("HLS playlist has no segments or exceeds the 20,000 segment limit.");
        return new HlsPlan.Media(map is null ? segments : [map, .. segments], duration, map is null ? ".ts" : ".mp4");
    }

    private static async Task<(string Text, string Url)> FetchPlaylistAsync(string url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var response = await Http.SendAsync(url, HttpMethod.Get, headers, ct);
        if (response.Status != 200) throw new InvalidOperationException($"Playlist returned HTTP {response.Status}.");
        await using var body = Http.IdleTimeout(await response.Message.Content.ReadAsStreamAsync(ct), TimeSpan.FromSeconds(30), ct);
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        for (int n; (n = await body.ReadAsync(chunk, ct)) > 0;)
        {
            if (buffer.Length + n > 2 * 1024 * 1024) throw new InvalidOperationException("HLS playlist exceeds 2 MiB.");
            buffer.Write(chunk, 0, n);
        }
        return (Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), response.FinalUrl);
    }

    public static Task<ResolvedHls> ResolveAsync(string url, IReadOnlyDictionary<string, string> headers, CancellationToken ct) => ResolveAsync(url, headers, ct, 0, url);

    private static async Task<ResolvedHls> ResolveAsync(string url, IReadOnlyDictionary<string, string> headers, CancellationToken ct, int depth, string source)
    {
        if (depth > 3) throw new InvalidOperationException("Too many nested HLS playlists.");
        var (text, finalUrl) = await FetchPlaylistAsync(url, ScopedHeaders(headers, source, url), ct);
        switch (Parse(text, finalUrl))
        {
            case HlsPlan.Variants { Items: [var chosen, ..] }:
                var video = await ResolveAsync(chosen.Url, headers, ct, depth + 1, source);
                return chosen.AudioUrl is null ? video : video with { Audio = await ResolveAsync(chosen.AudioUrl, headers, ct, depth + 1, source) };
            case HlsPlan.Media m:
                return new ResolvedHls(m.Urls, m.Duration, m.Extension, source, Identity(m.Urls));
            default:
                throw new UnreachableException();
        }
    }

    [GeneratedRegex(@"([A-Z0-9-]+)=(""[^""]*""|[^,]*)")]
    private static partial Regex AttrRe();

    [GeneratedRegex(@"^""|""\z")]
    private static partial Regex QuoteRe();

    [GeneratedRegex(@"^[\s\uFEFF]+|[\s\uFEFF]+\z")]
    private static partial Regex JsTrimRe();

    [GeneratedRegex(@"\r?\n")]
    private static partial Regex LineRe();

    [GeneratedRegex(@"^[+-]?(?:Infinity|(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)")]
    private static partial Regex FloatRe();
}

public sealed partial class DownloadEngine
{
    // Port of runHls (engine.mjs:446-510).
    private async Task RunHlsAsync(DownloadState d, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = await Hls.ResolveAsync(d.Url, headers, ct);
        if (d.AudioUrl is not null) plan = plan with { Audio = await Hls.ResolveAsync(d.AudioUrl, Hls.ScopedHeaders(headers, d.Url, d.AudioUrl), ct) };
        var videoCount = plan.Urls.Count;
        List<string> urls = [.. plan.Urls, .. plan.Audio?.Urls ?? []];
        var identity = plan.Audio is null ? plan.Identity : plan.Identity + ":" + plan.Audio.Identity;
        var extension = plan.Audio is null ? plan.Extension : ".mp4";
        var dir = Path.Combine(_partsDirectory, d.Id);
        if (d.PlaylistIdentity != identity)
        {
            DeleteDirectory(dir);
            lock (_gate) d.Segments = [];
        }
        Directory.CreateDirectory(dir);
        var segments = urls.Select((url, i) =>
        {
            var file = new FileInfo(Path.Combine(dir, $"{i}.part"));
            return new SegmentState { Url = url, Start = 0, End = null, Downloaded = file.Exists ? file.Length : 0, Done = file.Exists };
        }).ToList();
        int connections;
        lock (_gate)
        {
            d.PlaylistIdentity = identity;
            d.Duration = plan.Duration;
            d.Resumable = true;
            d.Kind = "hls";
            if (!d.ExplicitFilename && d.HlsFilenameResolved != true)
            {
                d.Filename = Names.SafeFilename(PlaylistExtRe().Replace(d.Filename, "") + extension);
                d.HlsFilenameResolved = true;
            }
            if (!d.ExplicitCategory) d.Category = "Video";
            d.Total = null;
            d.Segments = segments;
            d.Downloaded = segments.Sum(s => s.Downloaded);
            connections = d.Connections = Math.Min(_settings.Connections, segments.Count);
            d.Status = "downloading";
        }
        await PersistAsync();
        RaiseChanged();

        using var group = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var next = -1;
        async Task Worker()
        {
            try
            {
                for (int i; (i = Interlocked.Increment(ref next)) < segments.Count;)
                {
                    group.Token.ThrowIfCancellationRequested();
                    if (!segments[i].Done) await DownloadHlsSegmentAsync(d, segments[i], dir, i, Hls.ScopedHeaders(headers, plan.Source, segments[i].Url!), group.Token);
                }
            }
            catch
            {
                await group.CancelAsync();
                throw;
            }
        }
        await FirstFailureAsync([.. Enumerable.Range(0, connections).Select(_ => Worker())]);

        lock (_gate) d.Total = d.Downloaded;
        if (plan.Audio is null) { await AssembleAsync(d, dir, ct); return; }
        lock (_gate) { d.Status = "assembling"; d.Speed = 0; }
        RaiseChanged();
        var combined = await Media.MuxTracksAsync(Tools.Ffmpeg, dir, videoCount, urls.Count, ct);
        lock (_gate) d.Filename = Names.SafeFilename(ExtensionRe().Replace(d.Filename, "") + ".mp4");
        await AssembleAsync(d, dir, ct, [combined], d.OutputFormat == "mp4");
    }

    private async Task DownloadHlsSegmentAsync(DownloadState d, SegmentState segment, string dir, int i, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var temp = Path.Combine(dir, $"{i}.receiving");
        for (var attempt = 0; ; attempt++)
        {
            lock (_gate) { d.Downloaded -= segment.Downloaded; segment.Downloaded = 0; }
            try
            {
                await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.Read, 81920, true))
                using (var response = await Http.SendAsync(segment.Url!, HttpMethod.Get, headers, ct))
                {
                    if (response.Status != 200) throw new InvalidOperationException($"HLS segment returned HTTP {response.Status}.");
                    long? expected = long.TryParse(response.Headers.GetValueOrDefault("content-length"), out var n) ? n : null;
                    await CopyBodyAsync(d, segment, response, output, null, "", ct);
                    if (expected is not null && expected != segment.Downloaded) throw new IOException("Incomplete HLS segment.");
                }
                File.Move(temp, Path.Combine(dir, $"{i}.part"), true);
                lock (_gate) segment.Done = true;
                await PersistAsync();
                return;
            }
            catch (Exception) when (!ct.IsCancellationRequested && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << attempt)), ct);
            }
        }
    }

    [GeneratedRegex(@"\.(m3u8|mpd)\z", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistExtRe();

    [GeneratedRegex(@"\.[^.]+\z")]
    private static partial Regex ExtensionRe();
}
