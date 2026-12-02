using System.Text.Json;
using AwesomeDownloader.Core.Backend;
using static AwesomeDownloader.Core.Tests.Backend.EngineFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class YouTubeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Watch = "https://www.youtube.com/watch?v=wLdZWyLOJCI";
    internal const string Deno = @"C:\tools\deno.exe";

    private static readonly object[] Formats =
    [
        new { format_id = "140", ext = "m4a", vcodec = "none", acodec = "mp4a", abr = 128, url = "https://cdn/audio", protocol = "https", filesize = 20 },
        new { format_id = "137", ext = "mp4", vcodec = "avc1", acodec = "none", height = 1080, url = "https://cdn/video", protocol = "https", filesize = 100 },
        new { format_id = "270", ext = "mp4", vcodec = "avc1", acodec = "none", height = 1080, url = "https://cdn/hls", protocol = "m3u8" },
        new { format_id = "secret", ext = "mp4", vcodec = "avc1", acodec = "none", height = 2160, url = "https://cdn/drm", protocol = "https", has_drm = true },
        new { format_id = "sb0", ext = "mhtml", vcodec = "images", url = "https://cdn/images", protocol = "mhtml" },
    ];

    [Fact]
    public void RefusalsExplainRateLimitAndVerification()
    {
        var rate = Assert.IsType<YouTubeException>(YouTube.YoutubeError("Deprecated Feature: Python\nHTTP Error 429: Too Many Requests\nSign in to confirm you are not a bot"));
        Assert.Equal(429, rate.StatusCode);
        Assert.Equal("YOUTUBE_RATE_LIMIT", rate.Code);
        Assert.DoesNotContain("Python", rate.Message);
        var verify = Assert.IsType<YouTubeException>(YouTube.YoutubeError("Sign in to confirm you are not a bot"));
        Assert.Equal(422, verify.StatusCode);
        Assert.Equal("YOUTUBE_VERIFICATION", verify.Code);
        Assert.Equal("ERROR: failed [URL]", YouTube.YoutubeError("WARNING: old runtime\nERROR: failed https://secret.test/?token=secret").Message);
    }

    [Fact]
    public void ResolverAcceptsOnlyCanonicalShapes()
    {
        Assert.Equal(Watch, YouTube.YoutubeUrl("https://youtu.be/wLdZWyLOJCI"));
        foreach (var url in new[] { "https://youtube.com.evil.test/watch?v=wLdZWyLOJCI", "file:///secret", "https://youtube.com/s/search/audio/no_input.mp3", "https://user:secret@youtube.com/watch?v=wLdZWyLOJCI" })
            Assert.Null(YouTube.YoutubeUrl(url));
    }

    [Fact]
    public void FormatsPairAudioCollapseDuplicatesOmitStoryboards()
    {
        var choices = YouTube.ChoicesFromInfo(Json(new { title = "Test", formats = Formats }), Watch);
        Assert.Equal(2, choices.Count);
        Assert.Equal("137+140", (string?)choices[0]["youtubeFormat"]);
        Assert.Equal(120, (long)choices[0]["estimatedSize"]!);
        Assert.Equal("MP3", (string?)choices[1]["format"]);
        Assert.Contains("Live", Assert.ThrowsAny<Exception>(() => YouTube.ChoicesFromInfo(Json(new { formats = Array.Empty<object>(), is_live = true }), "")).Message);
    }

    [Fact]
    public void StreamProgressUsesMeasuredSegments()
    {
        Assert.Null(DownloadEngine.StreamProgressOf([new SegmentState { Done = true, Downloaded = 10 }]).EstimatedBytes);
        Assert.Equal(new StreamProgress(2, 3, 60), DownloadEngine.StreamProgressOf([
            new SegmentState { Done = true, Downloaded = 10 }, new SegmentState { Done = true, Downloaded = 30 }, new SegmentState { Downloaded = 2 }]));
    }

    [Fact]
    public async Task SabrPayloadMapsToYtDlpItags()
    {
        await using var f = await StartAsync();
        var formats = new object[] { new { itag = 137, mimeType = "video/mp4" }, new { itag = 140, mimeType = "audio/mp4" } };
        const string stream = "https://rr1---sn.googlevideo.com/videoplayback?sabr=1";
        var videoId = (await f.Engine.AddAsync(Json(new { url = stream, queueOnly = true, sabr = new { videoId = "dQw4w9WgXcQ", videoItag = 137, audioItag = 140, formats } })))[0];
        var video = f.Engine.Downloads.First(d => d.Id == videoId);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", video.Url);
        Assert.Equal("137+140", video.YoutubeFormat);
        Assert.Equal("mp4", video.OutputFormat);
        var audioId = (await f.Engine.AddAsync(Json(new { url = stream, queueOnly = true, sabr = new { videoId = "dQw4w9WgXcQ", audioItag = 140, formats } })))[0];
        var audio = f.Engine.Downloads.First(d => d.Id == audioId);
        Assert.Equal("audio:140", audio.YoutubeFormat);
        Assert.Equal("mp3", audio.OutputFormat);
        foreach (var bad in new object[] { new { videoId = "short", audioItag = 140 }, new { videoId = "dQw4w9WgXcQ" }, new { videoId = "dQw4w9WgXcQ", audioItag = 100000 }, new { videoId = "dQw4w9WgXcQ", audioItag = 140, videoItag = "x" } })
            Assert.Equal("Invalid YouTube SABR session.", (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Engine.AddAsync(Json(new { url = stream, sabr = bad })))).Message);
    }

    [Fact]
    public async Task BrowserSabrReuseIdentifiesVideoAndQuality()
    {
        await using var f = await StartAsync();
        const string stream = "https://r1.googlevideo.com/videoplayback?sabr=1";
        // A full browser session (stream URL + config + formats) now downloads natively; reuse still keys on video and itags.
        var formats = new object[] { new { itag = 137, mimeType = "video/mp4" }, new { itag = 136, mimeType = "video/mp4" }, new { itag = 140, mimeType = "audio/mp4" } };
        object Request(string url, int videoItag) => new
        {
            url, outputFormat = "mp4", queueOnly = true, reuseActive = true,
            sabr = new { videoId = "wLdZWyLOJCI", serverAbrStreamingUrl = url, videoPlaybackUstreamerConfig = "AQID", audioItag = 140, videoItag, formats },
        };
        var first = await f.Engine.AddAsync(Json(Request(stream, 137)));
        Assert.Equal(first, await f.Engine.AddAsync(Json(Request(stream + "&new=1", 137))));
        Assert.NotEqual(first, await f.Engine.AddAsync(Json(Request(stream, 136))));
    }

    [Fact]
    public async Task YtDlpArgumentsUseDenoRuntime()
    {
        using var fake = new FakeYtDlp();
        var choices = await new YouTubeService(new ToolPaths("ffmpeg.exe", fake.Path, Deno)).FormatsAsync("https://youtu.be/wLdZWyLOJCI", Ct);
        Assert.Equal("137+140", (string?)choices[0]["youtubeFormat"]);
        var args = fake.Args();
        Assert.Contains("--ignore-config --no-playlist --no-colors --js-runtimes deno:" + Deno + " --ffmpeg-location ffmpeg.exe", args);
        Assert.Contains("--dump-single-json " + Watch, args);

        using var noDeno = new FakeYtDlp();
        await new YouTubeService(new ToolPaths("ffmpeg.exe", noDeno.Path, null)).FormatsAsync(Watch, Ct);
        Assert.DoesNotContain("--js-runtimes", noDeno.Args());
    }

    [Fact]
    public async Task MissingYtDlpIsExplained()
    {
        foreach (var path in new[] { null, Path.Combine(Path.GetTempPath(), "awesome-missing-" + Guid.NewGuid().ToString("N"), "yt-dlp.exe") })
            Assert.Equal("YouTube support is not included in this build.",
                (await Assert.ThrowsAsync<InvalidOperationException>(() => new YouTubeService(new ToolPaths("ffmpeg.exe", path, Deno)).FormatsAsync(Watch, Ct))).Message);
    }

    [Fact]
    public async Task SabrDownloadCompletesThroughYtDlp()
    {
        using var fake = new FakeYtDlp();
        await using var f = await StartAsync(tools: new ToolPaths("ffmpeg.exe", fake.Path, Deno));
        // Itag 299 is not among yt-dlp's choices; it still reaches `-f` unchanged.
        var id = (await f.Engine.AddAsync(Json(new { url = "https://rr1---sn.googlevideo.com/videoplayback?sabr=1", sabr = new { videoId = "wLdZWyLOJCI", videoItag = 299, audioItag = 140 } })))[0];
        var d = f.Engine.Downloads.First(x => x.Id == id);
        await Until(() => d.Status is "complete" or "error");
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal("youtube", d.Kind);
        Assert.Equal("Test.mp4", d.Filename);
        Assert.Equal("Video", d.Category);
        Assert.Equal(10, d.Duration);
        Assert.True(File.Exists(Path.Combine(f.DownloadsDir, "Test.mp4")));
        Assert.Equal(d.Total, new FileInfo(d.Path!).Length);
        Assert.Contains("-f 299+140 -o ", fake.Args());
        Assert.Contains("--merge-output-format mp4 " + Watch, fake.Args());
    }

    [Fact]
    public async Task ConcurrentCallersForOneVideoShareOneRunAndGetTheirOwnCopies()
    {
        using var fake = new FakeYtDlp();
        fake.Hold();
        var service = new YouTubeService(new ToolPaths("ffmpeg.exe", fake.Path, Deno));
        var first = service.FormatsAsync(Watch, Ct);
        await Until(() => fake.Spawns() == 1);
        var second = service.FormatsAsync("https://youtu.be/wLdZWyLOJCI", Ct);
        fake.Release();
        var (a, b) = (await first, await second);
        Assert.Equal(1, fake.Spawns());
        Assert.Equal((string?)a[0]["youtubeFormat"], (string?)b[0]["youtubeFormat"]);
        Assert.NotSame(a[0], b[0]);
        // Each caller may parent or mutate its copy without affecting later cache hits.
        _ = new System.Text.Json.Nodes.JsonArray(a[0]);
        a[1]["title"] = "changed";
        var again = await service.FormatsAsync(Watch, Ct);
        _ = new System.Text.Json.Nodes.JsonArray(again[0]);
        Assert.Equal("Test", (string?)again[1]["title"]);
        Assert.Equal(1, fake.Spawns());
    }

    [Fact]
    public async Task ThirdConcurrentVideoIsRefused()
    {
        using var fake = new FakeYtDlp();
        fake.Hold();
        var service = new YouTubeService(new ToolPaths("ffmpeg.exe", fake.Path, Deno));
        var first = service.FormatsAsync(Watch, Ct);
        var second = service.FormatsAsync("https://www.youtube.com/watch?v=aaaaaaaaaaa", Ct);
        await Until(() => fake.Spawns() == 2);
        Assert.Equal("Already checking two videos. Try again shortly.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => service.FormatsAsync("https://www.youtube.com/watch?v=bbbbbbbbbbb", Ct))).Message);
        fake.Release();
        await first;
        await second;
        Assert.Equal(2, fake.Spawns());
    }

    [Fact]
    public async Task FailuresAreCachedAndRateLimitIsNotExtendedByRetries()
    {
        using var fake = new FakeYtDlp();
        fake.Fail("ERROR: boom");
        var service = new YouTubeService(new ToolPaths("ffmpeg.exe", fake.Path, Deno));
        Assert.Equal("ERROR: boom", (await Assert.ThrowsAsync<InvalidOperationException>(() => service.FormatsAsync(Watch, Ct))).Message);
        Assert.Equal("ERROR: boom", (await Assert.ThrowsAsync<InvalidOperationException>(() => service.FormatsAsync(Watch, Ct))).Message);
        Assert.Equal(1, fake.Spawns());

        using var limited = new FakeYtDlp();
        limited.Fail("ERROR: HTTP Error 429: Too Many Requests");
        service = new YouTubeService(new ToolPaths("ffmpeg.exe", limited.Path, Deno));
        Assert.Equal(429, (await Assert.ThrowsAsync<YouTubeException>(() => service.FormatsAsync(Watch, Ct))).StatusCode);
        var until = service.RateLimitUntil;
        Assert.True(until > Environment.TickCount64);
        await Task.Delay(30, Ct);
        // A cache hit on the failure and a refused other video neither spawn nor re-arm the window.
        Assert.Equal(429, (await Assert.ThrowsAsync<YouTubeException>(() => service.FormatsAsync(Watch, Ct))).StatusCode);
        Assert.Equal(429, (await Assert.ThrowsAsync<YouTubeException>(() => service.FormatsAsync("https://www.youtube.com/watch?v=aaaaaaaaaaa", Ct))).StatusCode);
        Assert.Equal(until, service.RateLimitUntil);
        Assert.Equal(1, limited.Spawns());
    }

    [Fact]
    public async Task SabrRefusesSeveralUrls()
    {
        await using var f = await StartAsync();
        Assert.Equal("A SABR session requires exactly one YouTube stream.", (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Engine.AddAsync(Json(new
        {
            urls = new[] { "https://r1.googlevideo.com/a", "https://r1.googlevideo.com/b" }, queueOnly = true,
            sabr = new { videoId = "wLdZWyLOJCI", audioItag = 140 },
        })))).Message);
    }

    // A stand-in yt-dlp: logs each run's arguments, prints canned JSON, and writes media.mp4 next to `-o`.
    internal sealed class FakeYtDlp : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("awesome-ytdlp-").FullName;
        public string Path => System.IO.Path.Combine(_dir, "yt-dlp.cmd");

        public FakeYtDlp()
        {
            File.WriteAllText(System.IO.Path.Combine(_dir, "info.json"), JsonSerializer.Serialize(new { title = "Test", duration = 10, formats = Formats }));
            File.WriteAllText(Path, """
                @echo off
                set "HERE=%~dp0"
                rem Concurrent runs share args.txt; retry an append that loses the race for the file. No parentheses around
                rem `echo %*`: the arguments contain `)`.
                :log
                >>"%HERE%args.txt" echo %* || (ping -n 1 127.0.0.1 >nul & goto log)
                :hold
                if exist "%HERE%hold" (ping -n 1 127.0.0.1 >nul & goto hold)
                if exist "%HERE%stderr.txt" (type "%HERE%stderr.txt" 1>&2 & exit /b 1)
                :loop
                if "%~1"=="" exit /b 1
                if "%~1"=="--dump-single-json" (type "%HERE%info.json" & exit /b 0)
                if "%~1"=="-o" goto download
                shift
                goto loop
                :download
                echo video>"%~dp2media.mp4"
                echo ADPROGRESS:{"status":"finished","downloaded_bytes":7}
                exit /b 0
                """.ReplaceLineEndings("\r\n"));
        }

        public string Args() => File.ReadAllText(System.IO.Path.Combine(_dir, "args.txt"));
        public int Spawns()
        {
            // A run may be appending right now; report "not yet" rather than failing the poll.
            try { return File.Exists(System.IO.Path.Combine(_dir, "args.txt")) ? File.ReadAllLines(System.IO.Path.Combine(_dir, "args.txt")).Length : 0; }
            catch (IOException) { return -1; }
        }
        // Every run blocks (after logging its arguments) until Release().
        public void Hold() => File.WriteAllText(System.IO.Path.Combine(_dir, "hold"), "");
        public void Release() => File.Delete(System.IO.Path.Combine(_dir, "hold"));
        public void Fail(string stderr) => File.WriteAllText(System.IO.Path.Combine(_dir, "stderr.txt"), stderr);

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch (IOException) { }
        }
    }
}
