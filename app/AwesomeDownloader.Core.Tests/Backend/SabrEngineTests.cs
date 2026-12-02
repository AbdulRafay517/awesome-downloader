using System.Text.Json.Nodes;
using AwesomeDownloader.Core.Backend;
using static AwesomeDownloader.Core.Tests.Backend.EngineFixture;
using static AwesomeDownloader.Core.Tests.Backend.SabrStreamTests;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class SabrEngineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Add(JsonObject sabr, bool queueOnly = true) => new { url = SabrSessionTests.StreamUrl, queueOnly, sabr };

    private static async Task<DownloadState> AddPaused(EngineFixture f, string? streamUrl = null)
    {
        var id = (await f.Engine.AddAsync(Json(Add(SabrSessionTests.Payload()))))[0];
        var d = f.Engine.Downloads.First(x => x.Id == id);
        if (streamUrl is not null) d.Sabr = d.Sabr! with { StreamUrl = new Uri(streamUrl) };
        return d;
    }

    [Fact]
    public async Task SabrSessionAttachesOnlyWhenComplete()
    {
        await using var f = await StartAsync();
        var full = await AddPaused(f);
        Assert.NotNull(full.Sabr);
        Assert.Equal("https://www.youtube.com/watch?v=wLdZWyLOJCI", full.Url);
        Assert.Equal("137+140", full.YoutubeFormat);
        Assert.Equal("mp4", full.OutputFormat);

        var minimal = SabrSessionTests.Payload();
        minimal.Remove("serverAbrStreamingUrl");
        var id = (await f.Engine.AddAsync(Json(Add(minimal))))[0];
        Assert.Null(f.Engine.Downloads.First(x => x.Id == id).Sabr);

        var snapshot = f.Engine.Snapshot().GetRawText();
        Assert.DoesNotContain("AQID", snapshot);
        Assert.DoesNotContain("googlevideo", snapshot);
        await f.Engine.DisposeAsync();
        var history = await File.ReadAllTextAsync(Path.Combine(f.StateDir, "downloads.json"), Ct);
        Assert.DoesNotContain("AQID", history);
        Assert.DoesNotContain("googlevideo", history);
    }

    [Fact]
    public async Task UnusableSessionFallsBackToYtDlp()
    {
        await using var f = await StartAsync();
        foreach (var key in new[] { "formats", "videoPlaybackUstreamerConfig" })
        {
            var payload = SabrSessionTests.Payload();
            payload.Remove(key);
            var id = (await f.Engine.AddAsync(Json(Add(payload))))[0];
            var d = f.Engine.Downloads.First(x => x.Id == id);
            Assert.Null(d.Sabr);
            Assert.Equal("137+140", d.YoutubeFormat);
        }
    }

    [Fact]
    public async Task SabrDownloadMuxesNativelyWithoutYtDlp()
    {
        var media = Directory.CreateTempSubdirectory("awesome-sabr-media-").FullName;
        try
        {
            string videoFile = Path.Combine(media, "video.mp4"), audioFile = Path.Combine(media, "audio.m4a");
            await MediaTests.Run("-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc=duration=1:size=128x96:rate=5", "-pix_fmt", "yuv420p", "-c:v", "libx264", videoFile);
            await MediaTests.Run("-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-c:a", "aac", audioFile);
            byte[] video = await File.ReadAllBytesAsync(videoFile, Ct), audio = await File.ReadAllBytesAsync(audioFile, Ct);
            await using var fake = FakeSabr.Ump([
                .. Fim(137, 1, "video/mp4"), .. Fim(140, 1, "audio/mp4"),
                .. Seg(0, 137, 0, 0, video[..64], init: true), .. Seg(1, 137, 1, 0, video[64..]),
                .. Seg(2, 140, 0, 0, audio[..64], init: true), .. Seg(3, 140, 1, 0, audio[64..])]);
            await using var f = await StartAsync(tools: new ToolPaths(MediaTests.Ffmpeg, null, null));
            var d = await AddPaused(f, fake.Url);
            // Pause/resume restarts SABR from scratch: stale part bytes must never reach the output.
            var parts = Directory.CreateDirectory(Path.Combine(f.StateDir, "parts", d.Id)).FullName;
            await File.WriteAllTextAsync(Path.Combine(parts, "0.part"), "stale junk", Ct);
            await f.Engine.ActionAsync(d.Id, "resume");
            await Until(() => d.Status is "complete" or "error", 60000);
            Assert.True(d.Status == "complete", d.Error);
            Assert.Equal("sabr", d.Kind);
            Assert.Equal("wLdZWyLOJCI.mp4", d.Filename);
            Assert.Equal("Video", d.Category);
            Assert.Equal(10, d.Duration);
            Assert.True(File.Exists(d.Path));
            Assert.Equal(d.Total, new FileInfo(d.Path!).Length);
            Assert.Single(fake.All);
        }
        finally { Directory.Delete(media, true); }
    }

    [Fact]
    public async Task SabrFailureFallsBackToYtDlpOnRetry()
    {
        using var ytdlp = new YouTubeTests.FakeYtDlp();
        await using var fake = new FakeSabr((_, _, res) => res.WriteHeadAsync(403, new Dictionary<string, string> { ["content-length"] = "0" }));
        await using var f = await StartAsync(tools: new ToolPaths("ffmpeg.exe", ytdlp.Path, YouTubeTests.Deno));
        var d = await AddPaused(f, fake.Url);
        await f.Engine.ActionAsync(d.Id, "resume");
        await Until(() => d.Status is "complete" or "error");
        Assert.Equal("error", d.Status);
        Assert.Equal("YouTube refused this browser session (HTTP 403).", d.Error);
        Assert.Equal("The browser's YouTube session stopped working; Retry downloads this video with yt-dlp instead.", d.Notice);
        Assert.Null(d.Sabr);

        // "error" is visible before the job's final checkpoint releases it, and a retry in that window is ignored.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (d.Status == "error" && DateTime.UtcNow < deadline)
        {
            await f.Engine.ActionAsync(d.Id, "retry");
            await Task.Delay(15, Ct);
        }
        await Until(() => d.Status is "complete" or "error" && d.Kind == "youtube");
        Assert.True(d.Status == "complete", d.Error);
        Assert.Contains("-f 137+140 -o ", ytdlp.Args());
    }

    [Fact]
    public async Task RestartedSabrDownloadUsesYtDlp()
    {
        using var ytdlp = new YouTubeTests.FakeYtDlp();
        var tools = new ToolPaths("ffmpeg.exe", ytdlp.Path, YouTubeTests.Deno);
        await using var f = await StartAsync(tools: tools);
        var id = (await AddPaused(f)).Id;
        await f.Engine.DisposeAsync();
        await using var restored = await DownloadEngine.StartAsync(f.StateDir, f.DownloadsDir, tools, Tick);
        var d = restored.Downloads.First(x => x.Id == id);
        Assert.Null(d.Sabr);
        await restored.ActionAsync(id, "resume");
        await Until(() => d.Status is "complete" or "error");
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal("youtube", d.Kind);
        Assert.Contains("-f 137+140 -o ", ytdlp.Args());
    }
}
