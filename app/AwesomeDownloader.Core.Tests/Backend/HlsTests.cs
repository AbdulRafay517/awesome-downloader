using System.Text;
using AwesomeDownloader.Core.Backend;
using static AwesomeDownloader.Core.Tests.Backend.EngineFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class HlsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void ParserResolvesVariantsAndSegmentUrls()
    {
        var master = Assert.IsType<HlsPlan.Variants>(Hls.Parse("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=100000,RESOLUTION=640x360\nlow/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=1920x1080\nhigh/index.m3u8", "https://example.com/master.m3u8"));
        Assert.Equal("1920x1080", master.Items[0].Resolution);
        Assert.Equal("https://example.com/high/index.m3u8", master.Items[0].Url);
        var media = Assert.IsType<HlsPlan.Media>(Hls.Parse("#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:4,\na.m4s\n#EXTINF:5,\nb.m4s\n#EXT-X-ENDLIST", "https://example.com/v/index.m3u8"));
        Assert.Equal(9, media.Duration);
        Assert.Equal(".mp4", media.Extension);
        Assert.Equal(["https://example.com/v/init.mp4", "https://example.com/v/a.m4s", "https://example.com/v/b.m4s"], media.Urls);
        // A UTF-8 BOM decodes to U+FEFF; JS trimStart() strips it, so the playlist is still accepted.
        var bom = Assert.IsType<HlsPlan.Media>(Hls.Parse("\uFEFF#EXTM3U\n#EXTINF:3,\na.ts\n#EXT-X-ENDLIST", "https://example.com/v/index.m3u8"));
        Assert.Equal(["https://example.com/v/a.ts"], bom.Urls);
    }

    [Fact]
    public void ParserRejectsUnsupportedAndSelectsAudioGroup()
    {
        Assert.Equal("Encrypted HLS is not supported by this build.",
            Assert.ThrowsAny<Exception>(() => Hls.Parse("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:3,\na.ts\n#EXT-X-ENDLIST", "https://example.com/a")).Message);
        Assert.Equal("Live HLS streams are not supported yet. Choose an on-demand video.",
            Assert.ThrowsAny<Exception>(() => Hls.Parse("#EXTM3U\n#EXTINF:3,\na.ts", "https://example.com/a")).Message);
        Assert.Equal("HLS byte-range playlists are not supported yet.",
            Assert.ThrowsAny<Exception>(() => Hls.Parse("#EXTM3U\n#EXT-X-BYTERANGE:100@0\na.ts\n#EXT-X-ENDLIST", "https://example.com/a")).Message);
        var paired = Assert.IsType<HlsPlan.Variants>(Hls.Parse("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"sound\",URI=\"audio.m3u8\"\n#EXT-X-STREAM-INF:BANDWIDTH=3,AUDIO=\"sound\"\nv.m3u8", "https://example.com/a"));
        Assert.Equal("https://example.com/audio.m3u8", paired.Items[0].AudioUrl);
        var scoped = Hls.ScopedHeaders(new Dictionary<string, string> { ["cookie"] = "private", ["authorization"] = "Bearer private", ["referer"] = "https://page.test" },
            "https://a.test/a", "https://b.test/b");
        Assert.Equal(new Dictionary<string, string> { ["referer"] = "https://page.test" }, scoped);
    }

    [Fact]
    public void HlsIdentityMatchesNode()
    {
        // Literals from Node: createHash('sha256').update(JSON.stringify(urls)).digest('hex').
        Assert.Equal("4fca9042f191611ccee3b2da728b8c8ff949cd27bc4ad61f0734ef71d27992b2", Hls.Identity(["http://a/1.ts", "http://a/2.ts"]));
        Assert.Equal("4fa7bb57de970563cec36bb50ecb258aa2b3d678a208719c7bac4fa3fae85e6b",
            Hls.Identity(["https://cdn.test/v/1.ts?token=a&sig=b+c", "https://cdn.test/v/2.ts?x=<y>"]));
    }

    [Fact]
    public async Task HlsVodDownloadsInParallelResumesAndAssembles()
    {
        var pieces = Enumerable.Range(0, 6).Select(i => Enumerable.Repeat((byte)(i + 1), 256 * 1024).ToArray()).ToArray();
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Path == "/master.m3u8") await Text(res, "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=1280x720\n/video.m3u8");
            else if (req.Path == "/video.m3u8") await Text(res, "#EXTM3U\n" + string.Join("\n", pieces.Select((_, i) => $"#EXTINF:5,\n/{i}.ts")) + "\n#EXT-X-ENDLIST");
            else if (int.TryParse(req.Path[1..].Replace(".ts", ""), out var i) && i < pieces.Length)
            {
                await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = pieces[i].Length.ToString() });
                for (var pos = 0; pos < pieces[i].Length; pos += 16384)
                {
                    await res.WriteAsync(pieces[i].AsMemory(pos, 16384));
                    await Task.Delay(10);
                }
            }
            else await res.WriteHeadAsync(404, new Dictionary<string, string> { ["content-length"] = "0" });
            return true;
        });
        await f.Engine.UpdateSettingsAsync(Json(new { connections = 2 }));
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/master.m3u8" })))[0];
        var d = f.Engine.Downloads.First(x => x.Id == id);
        await Until(() => d.Downloaded > 600000 || d.Status == "error");
        Assert.True(d.Status != "error", d.Error);
        await f.Engine.ActionAsync(id, "pause");
        Assert.Equal("paused", d.Status);
        Assert.Contains(d.Segments, s => s.Done);
        await f.Engine.ActionAsync(id, "resume");
        await Until(() => d.Status is "complete" or "error");
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal("master.ts", d.Filename);
        Assert.Equal(pieces.SelectMany(p => p).ToArray(), await File.ReadAllBytesAsync(d.Path!, Ct));
        Assert.Equal(30, d.Duration);
    }

    private static async Task Text(TestResponse res, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = bytes.Length.ToString() });
        await res.WriteAsync(bytes);
    }
}
