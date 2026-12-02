using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeDownloader.Core.Backend;
using static AwesomeDownloader.Core.Tests.Backend.EngineFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class MediaTests
{
    internal static string Ffmpeg
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "package.json"))) dir = dir.Parent;
            var path = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("package.json not found above test assembly"), "build", "runtime", "ffmpeg.exe");
            return File.Exists(path) ? path : throw new InvalidOperationException($"ffmpeg not found at {path}. Run scripts/fetch-tools.ps1 first.");
        }
    }

    private static ToolPaths Tools => new(Ffmpeg, null, null);

    internal static async Task<string> Run(params string[] args)
    {
        var info = new ProcessStartInfo(Ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var stderr = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, stderr);
        return stderr;
    }

    // ffprobe is not shipped; `ffmpeg -i` lists the streams on stderr (and exits 1 for the missing output).
    private static async Task<string[]> Streams(string path)
    {
        var info = new ProcessStartInfo(Ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-i", path }) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var stderr = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return [.. Regex.Matches(stderr, @"Stream #\d+:\d+.*?: (Video|Audio): (\w+)").Select(m => $"{m.Groups[1].Value}:{m.Groups[2].Value}")];
    }

    private static async Task Serve(TestResponse res, byte[] body, string method)
    {
        await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = body.Length.ToString() });
        if (method != "HEAD") await res.WriteAsync(body);
    }

    private static async Task<DownloadState> AddAndFinish(EngineFixture f, object request)
    {
        var id = (await f.Engine.AddAsync(Json(request)))[0];
        var d = f.Engine.Downloads.First(x => x.Id == id);
        await Until(() => d.Status is "complete" or "error", 30000);
        return d;
    }

    [Fact]
    public async Task DirectAdaptiveTracksCompleteAsAudibleMp4()
    {
        var media = Directory.CreateTempSubdirectory("awesome-direct-pair-").FullName;
        try
        {
            await Run("-v", "error", "-f", "lavfi", "-i", "color=c=blue:s=160x90:r=10", "-t", "1", "-an", "-c:v", "libx264", Path.Combine(media, "video.mp4"));
            await Run("-v", "error", "-f", "lavfi", "-i", "sine=frequency=440", "-t", "1", "-c:a", "aac", Path.Combine(media, "audio.m4a"));
            var files = new[] { "video.mp4", "audio.m4a" }.ToDictionary(n => "/" + n, n => File.ReadAllBytes(Path.Combine(media, n)));
            await using var f = await StartAsync(tools: Tools, intercept: async (req, res) =>
            {
                if (!files.TryGetValue(req.Path, out var body)) return false;
                await Serve(res, body, req.Method);
                return true;
            });
            var d = await AddAndFinish(f, new { url = f.Url + "/video.mp4", audioUrl = f.Url + "/audio.m4a", filename = "Captured.mp4", outputFormat = "mp4" });
            Assert.True(d.Status == "complete", d.Error);
            Assert.Equal("paired", d.Kind);
            Assert.Equal(new FileInfo(d.Path!).Length, d.Total);
            await Run("-v", "error", "-i", d.Path!, "-map", "0:v:0", "-map", "0:a:0", "-f", "null", "-");
            Assert.Equal(["Video:h264", "Audio:aac"], await Streams(d.Path!));
        }
        finally { Directory.Delete(media, true); }
    }

    [Fact]
    public async Task PairedHlsProducesMp4OrAudioOnlyMp3()
    {
        var media = Directory.CreateTempSubdirectory("awesome-mux-").FullName;
        try
        {
            await Run("-v", "error", "-f", "lavfi", "-i", "color=c=blue:s=160x90:r=10", "-t", "1", "-an", "-c:v", "libx264", "-f", "mpegts", Path.Combine(media, "video.ts"));
            await Run("-v", "error", "-f", "lavfi", "-i", "sine=frequency=440", "-t", "1", "-c:a", "aac", "-f", "adts", Path.Combine(media, "audio.aac"));
            var files = new[] { "video.ts", "audio.aac" }.ToDictionary(n => "/" + n, n => File.ReadAllBytes(Path.Combine(media, n)));
            await using var f = await StartAsync(tools: Tools, intercept: async (req, res) =>
            {
                if (req.Path == "/master.m3u8")
                    await Serve(res, Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",URI=\"audio.m3u8\"\n#EXT-X-STREAM-INF:BANDWIDTH=100000,AUDIO=\"audio\"\nvideo.m3u8"), req.Method);
                else if (req.Path.EndsWith(".m3u8"))
                    await Serve(res, Encoding.UTF8.GetBytes($"#EXTM3U\n#EXTINF:1,\n{(req.Path.StartsWith("/audio") ? "audio.aac" : "video.ts")}\n#EXT-X-ENDLIST"), req.Method);
                else if (files.TryGetValue(req.Path, out var body)) await Serve(res, body, req.Method);
                else return false;
                return true;
            });
            var muxed = await AddAndFinish(f, new { url = f.Url + "/master.m3u8", outputFormat = "mp4" });
            Assert.True(muxed.Status == "complete", muxed.Error);
            Assert.EndsWith(".mp4", muxed.Filename);
            await Run("-v", "error", "-i", muxed.Path!, "-map", "0:v:0", "-map", "0:a:0", "-f", "null", "-");
            Assert.Equal(["Video:h264", "Audio:aac"], await Streams(muxed.Path!));

            var audio = await AddAndFinish(f, new { url = f.Url + "/audio.m3u8", outputFormat = "mp3" });
            Assert.True(audio.Status == "complete", audio.Error);
            Assert.EndsWith(".mp3", audio.Filename);
            Assert.Equal(["Audio:mp3"], await Streams(audio.Path!));

            // An already muxed MP4 must still be converted when the requested format is MP3.
            var extracted = await AddAndFinish(f, new { url = f.Url + "/master.m3u8", outputFormat = "mp3" });
            Assert.True(extracted.Status == "complete", extracted.Error);
            Assert.EndsWith(".mp3", extracted.Filename);
            Assert.Equal(["Audio:mp3"], await Streams(extracted.Path!));
        }
        finally { Directory.Delete(media, true); }
    }

    [Fact]
    public async Task PairedTracksKeepRangedTransfersAndSkipUnrangedFallback()
    {
        var requests = new ConcurrentQueue<TestRequest>();
        // /ignore-range answers ranged GETs with a full 200: a direct file would fall back to it, paired tracks must not.
        await using var f = await StartAsync(intercept: (req, _) => { requests.Enqueue(req); return Task.FromResult(false); });
        var d = await AddAndFinish(f, new { url = f.Url + "/ignore-range", audioUrl = f.Url + "/ignore-range" });
        Assert.Equal("error", d.Status);
        Assert.Equal("Server returned HTTP 200 instead of a byte range.", d.Error);
        Assert.DoesNotContain(requests, r => r.Method == "GET" && !r.Headers.ContainsKey("range"));
        Assert.Contains(requests, r => r.Method == "GET" && r.Headers.ContainsKey("range"));
    }

    [Fact]
    public async Task PairedTracksMuxFromRangeOnlyServer()
    {
        var media = Directory.CreateTempSubdirectory("awesome-download-media-").FullName;
        try
        {
            await Run("-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc=duration=1:size=128x96:rate=5", "-pix_fmt", "yuv420p", "-c:v", "libx264", Path.Combine(media, "video.mp4"));
            await Run("-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-c:a", "aac", Path.Combine(media, "audio.m4a"));
            var files = new[] { "video.mp4", "audio.m4a" }.ToDictionary(n => "/" + n, n => File.ReadAllBytes(Path.Combine(media, n)));
            var ranged = new ConcurrentDictionary<string, int>();
            // Range-only tracks: a valid 206 for the requested range, HTTP 403 without one.
            await using var f = await StartAsync(tools: Tools, intercept: async (req, res) =>
            {
                if (!files.TryGetValue(req.Path, out var body)) return false;
                var headers = new Dictionary<string, string> { ["etag"] = $"\"pair{req.Path.Replace('/', '-')}\"", ["accept-ranges"] = "bytes" };
                if (req.Method == "HEAD") { headers["content-length"] = body.Length.ToString(); await res.WriteHeadAsync(200, headers); return true; }
                var m = Regex.Match(req.Headers.GetValueOrDefault("range") ?? "", @"^bytes=(\d+)-(\d+)$");
                if (!m.Success) { headers["content-length"] = "0"; await res.WriteHeadAsync(403, headers); return true; }
                int start = int.Parse(m.Groups[1].Value), end = int.Parse(m.Groups[2].Value);
                ranged.AddOrUpdate(req.Path, 1, (_, n) => n + 1);
                headers["content-range"] = $"bytes {start}-{end}/{body.Length}";
                headers["content-length"] = (end - start + 1).ToString();
                await res.WriteHeadAsync(206, headers);
                await res.WriteAsync(body.AsMemory(start, end - start + 1));
                return true;
            });
            var d = await AddAndFinish(f, new { url = f.Url + "/video.mp4", audioUrl = f.Url + "/audio.m4a" });
            Assert.True(d.Status == "complete", d.Error);
            Assert.True(ranged.GetValueOrDefault("/video.mp4") > 0, "video track must use a ranged request");
            Assert.True(ranged.GetValueOrDefault("/audio.m4a") > 0, "audio track must use a ranged request");
            Assert.Equal(files["/video.mp4"].Length, d.Segments[0].Downloaded);
            Assert.Equal(files["/audio.m4a"].Length, d.Segments[1].Downloaded);
            await Run("-nostdin", "-v", "error", "-i", d.Path!, "-f", "null", "-");
        }
        finally { Directory.Delete(media, true); }
    }

    [Fact]
    public async Task MissingFfmpegReportsReadableError()
    {
        await using var f = await StartAsync(tools: new ToolPaths(Path.Combine(Path.GetTempPath(), "awesome-missing-" + Guid.NewGuid().ToString("N"), "ffmpeg.exe"), null, null));
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/video.bin", audioUrl = f.Url + "/audio.bin" })))[0];
        var d = f.Engine.Downloads.First(x => x.Id == id);
        await Until(() => d.Status is "complete" or "error");
        Assert.Equal("error", d.Status);
        Assert.Contains("Could not combine video and audio", d.Error);
    }

    [Fact]
    public async Task CancellationKillsFfmpeg()
    {
        using var cts = new CancellationTokenSource();
        var pid = 0;
        // An endless real-time source: ffmpeg only stops when the wrapper kills it.
        var run = Media.RunFfmpegAsync(Ffmpeg, ["-nostdin", "-v", "error", "-re", "-f", "lavfi", "-i", "sine", "-f", "null", "-"], "Could not run", cts.Token,
            id => Volatile.Write(ref pid, id));
        try
        {
            await Until(() => Volatile.Read(ref pid) != 0, 5000);
            using var process = Process.GetProcessById(pid);
            Assert.False(process.HasExited);
            var watch = Stopwatch.StartNew();
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
            Assert.True(process.HasExited);
        }
        finally
        {
            // Never leak the endless ffmpeg when an assertion above fails.
            await cts.CancelAsync();
            try { await run; }
            catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void ClosingTheJobKillsItsChildren()
    {
        var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in (string[])["/c", "ping", "-n", "30", "127.0.0.1"]) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        try
        {
            var job = new ChildJob();
            job.Assign(process);
            job.Dispose();
            Assert.True(process.WaitForExit(5000), "process should die when the job handle closes");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
