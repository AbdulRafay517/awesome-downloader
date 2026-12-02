using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwesomeDownloader.Core.Backend;
using Google.Protobuf;
using VideoStreaming;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class SabrStreamTests
{
    internal const string VideoId = "wLdZWyLOJCI";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    internal static SabrSession Session(string url, bool video = false) => new(VideoId, new Uri(url), ByteString.CopyFrom(1, 2, 3),
        new StreamerContext.Types.ClientInfo { ClientName = 1, ClientVersion = "2.0" }, null,
        video ? new SabrFormat(137, 1, null, "video/mp4", 1920, 1080, 30, 3000000, 0, null, 0, 10000, null, false, false, false, "h") : null,
        new SabrFormat(140, 1, null, "audio/mp4", 0, 0, 0, 128000, 2, null, 0, 10000, null, false, false, false, "a"));

    internal static byte[] Fim(int itag, int endSegment, string mime, string videoId = VideoId) =>
        UmpTests.Part((int)UMPPartId.FormatInitializationMetadata, new FormatInitializationMetadata
        {
            VideoId = videoId, FormatId = new Misc.FormatId { Itag = itag, LastModified = 1 }, EndSegmentNum = endSegment, MimeType = mime,
        }.ToByteArray());

    internal static byte[] Seg(int headerId, int itag, int num, long startMs, byte[] data, bool init = false, string videoId = VideoId, long? length = null) =>
    [
        .. UmpTests.Part((int)UMPPartId.MediaHeader, new MediaHeader
        {
            HeaderId = (uint)headerId, VideoId = videoId, Itag = itag, Lmt = 1, IsInitializationSegment = init, SegmentNum = init ? 0 : num,
            StartMs = init ? 0 : startMs, DurationMs = init ? 0 : 5000, SegmentLengthBytes = length ?? data.Length,
        }.ToByteArray()),
        .. UmpTests.Part((int)UMPPartId.Media, [(byte)headerId, .. data]),
        .. UmpTests.Part((int)UMPPartId.MediaEnd, [(byte)headerId]),
    ];

    internal static byte[] Seg(int headerId, int itag, int num, long startMs, string data, bool init = false, string videoId = VideoId, long? length = null) =>
        Seg(headerId, itag, num, startMs, Encoding.ASCII.GetBytes(data), init, videoId, length);

    internal static byte[] Policy(byte[]? cookie = null, int backoffMs = 0)
    {
        var policy = new NextRequestPolicy();
        if (cookie is not null) policy.PlaybackCookie = ByteString.CopyFrom(cookie);
        if (backoffMs > 0) policy.BackoffTimeMs = backoffMs;
        return UmpTests.Part((int)UMPPartId.NextRequestPolicy, policy.ToByteArray());
    }

    internal static async Task WriteUmp(TestResponse res, byte[] body)
    {
        await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-type"] = "application/vnd.yt-ump", ["content-length"] = body.Length.ToString() });
        await res.WriteAsync(body);
    }

    internal sealed class FakeSabr : IAsyncDisposable
    {
        private readonly TestServer _server;
        public ConcurrentQueue<TestRequest> Requests { get; } = new();

        public FakeSabr(Func<int, TestRequest, TestResponse, Task> respond)
        {
            var count = 0;
            _server = TestServer.Start(async (req, res) =>
            {
                Requests.Enqueue(req);
                await respond(Interlocked.Increment(ref count), req, res);
            });
        }

        public static FakeSabr Ump(params byte[][] bodies) => new((n, _, res) => WriteUmp(res, bodies[Math.Min(n, bodies.Length) - 1]));

        public string Root => _server.Url;
        public string Url => _server.Url + "/videoplayback?sabr=1";
        public TestRequest[] All => [.. Requests];
        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }

    private sealed record Run(double Duration, byte[] Audio, byte[]? Video, int Reported);

    private static async Task<Run> Download(SabrSession session, TimeSpan? stallAfter = null, CancellationToken? ct = null)
    {
        var dir = Directory.CreateTempSubdirectory("awesome-sabr-test-").FullName;
        try
        {
            string audio = Path.Combine(dir, "a.part"), video = Path.Combine(dir, "v.part");
            var reported = 0;
            var duration = await SabrStream.DownloadAsync(session, NoHeaders, session.Video is null ? null : video, audio,
                (_, bytes, _) => { Interlocked.Add(ref reported, bytes); return ValueTask.CompletedTask; }, ct ?? Ct, stallAfter);
            return new Run(duration, await File.ReadAllBytesAsync(audio, Ct), session.Video is null ? null : await File.ReadAllBytesAsync(video, Ct), reported);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task AudioOnlyStreamWritesSegmentsInOrderAndStops()
    {
        await using var fake = FakeSabr.Ump(
            [.. Fim(140, 2, "audio/mp4"), .. Seg(0, 140, 0, 0, "INIT", init: true), .. Seg(1, 140, 1, 0, "aaa"), .. Policy([9])],
            Seg(1, 140, 2, 5000, "bbb"));
        var run = await Download(Session(fake.Url));
        Assert.Equal("INITaaabbb", Encoding.ASCII.GetString(run.Audio));
        Assert.Equal(10, run.Reported);
        Assert.Equal(10.0, run.Duration);
        var requests = fake.All;
        Assert.Equal(2, requests.Length);
        Assert.Contains("rn=0", requests[0].Path);
        Assert.Contains("rn=1", requests[1].Path);
        Assert.Equal("POST", requests[0].Method);
        Assert.Equal("application/x-protobuf", requests[0].Headers["content-type"]);
        Assert.Equal("application/vnd.yt-ump", requests[0].Headers["accept"]);

        var first = VideoPlaybackAbrRequest.Parser.ParseFrom(requests[0].Body);
        Assert.Equal(1, first.ClientAbrState.EnabledTrackTypesBitfield);
        Assert.Empty(first.SelectedVideoFormatIds);
        Assert.Equal(140, Assert.Single(first.SelectedAudioFormatIds).Itag);
        Assert.Equal(0, first.ClientAbrState.PlayerTimeMs);
        Assert.Equal([1, 2, 3], first.VideoPlaybackUstreamerConfig.ToByteArray());
        Assert.Equal("2.0", first.StreamerContext.ClientInfo.ClientVersion);
        Assert.Single(first.ClientAbrState.MediaCapabilities.AudioFormatCapabilities);

        var second = VideoPlaybackAbrRequest.Parser.ParseFrom(requests[1].Body);
        Assert.Equal(5000, second.ClientAbrState.PlayerTimeMs);
        Assert.Equal([9], second.StreamerContext.PlaybackCookie.ToByteArray());
        var range = Assert.Single(second.BufferedRanges);
        Assert.Equal(140, range.FormatId.Itag);
        Assert.Equal(1, range.StartSegmentIndex);
        Assert.Equal(1, range.EndSegmentIndex);
        Assert.Equal(5000, range.DurationMs);
        Assert.Equal(140, Assert.Single(second.InitializationFormatIds).Itag);
    }

    [Fact]
    public async Task VideoAndAudioFillSeparateFiles()
    {
        await using var fake = FakeSabr.Ump([
            .. Fim(137, 1, "video/mp4"), .. Fim(140, 1, "audio/mp4"),
            .. Seg(0, 137, 0, 0, "VI", init: true), .. Seg(1, 137, 1, 0, "vv"),
            .. Seg(2, 140, 0, 0, "AI", init: true), .. Seg(3, 140, 1, 0, "aa")]);
        var run = await Download(Session(fake.Url, video: true));
        Assert.Equal("VIvv", Encoding.ASCII.GetString(run.Video!));
        Assert.Equal("AIaa", Encoding.ASCII.GetString(run.Audio));
        var request = VideoPlaybackAbrRequest.Parser.ParseFrom(Assert.Single(fake.All).Body);
        Assert.Equal(0, request.ClientAbrState.EnabledTrackTypesBitfield);
        Assert.Equal(137, Assert.Single(request.SelectedVideoFormatIds).Itag);
        Assert.Equal(1080, request.ClientAbrState.StickyResolution);
    }

    [Fact]
    public async Task ForeignDuplicateAndShortSegmentsAreDropped()
    {
        await using var fake = FakeSabr.Ump(
            [
                .. Fim(140, 2, "audio/mp4"), .. Fim(251, 2, "audio/webm"),
                .. Seg(0, 140, 0, 0, "INIT", init: true), .. Seg(1, 140, 1, 0, "aaa"), .. Seg(2, 140, 1, 0, "zzz"),
                .. Seg(3, 251, 1, 0, "xxx"), .. Seg(4, 140, 2, 5000, "yyy", videoId: "otherVideo1"), .. Seg(5, 140, 2, 5000, "qqq", length: 5),
            ],
            Seg(1, 140, 2, 5000, "bbb"));
        Assert.Equal("INITaaabbb", Encoding.ASCII.GetString((await Download(Session(fake.Url))).Audio));
    }

    [Fact]
    public async Task ForbiddenAndSabrErrorFailWithoutRetry()
    {
        await using (var forbidden = new FakeSabr((_, _, res) => res.WriteHeadAsync(403, new Dictionary<string, string> { ["content-length"] = "0" })))
        {
            Assert.Equal("YouTube refused this browser session (HTTP 403).",
                (await Assert.ThrowsAsync<SabrFatalException>(() => Download(Session(forbidden.Url)))).Message);
            Assert.Single(forbidden.All);
        }
        await using var error = FakeSabr.Ump(UmpTests.Part((int)UMPPartId.SabrError, new SabrError { Type = "sabr.malformed_config", Code = 1 }.ToByteArray()));
        Assert.Equal("YouTube refused the stream (sabr.malformed_config 1).",
            (await Assert.ThrowsAsync<SabrFatalException>(() => Download(Session(error.Url)))).Message);
        Assert.Single(error.All);
    }

    [Fact]
    public async Task TransientFailureRetries()
    {
        await using var fake = new FakeSabr((n, _, res) => n == 1
            ? res.WriteHeadAsync(503, new Dictionary<string, string> { ["content-length"] = "0" })
            : WriteUmp(res, [.. Fim(140, 1, "audio/mp4"), .. Seg(0, 140, 0, 0, "I", init: true), .. Seg(1, 140, 1, 0, "a")]));
        Assert.Equal("Ia", Encoding.ASCII.GetString((await Download(Session(fake.Url))).Audio));
        Assert.Equal(2, fake.All.Length);
    }

    [Fact]
    public async Task RedirectSwitchesUrl()
    {
        FakeSabr? fake = null;
        fake = new FakeSabr((n, _, res) => WriteUmp(res, n == 1
            ? [.. Fim(140, 2, "audio/mp4"), .. Seg(0, 140, 0, 0, "I", init: true), .. Seg(1, 140, 1, 0, "a"),
               .. UmpTests.Part((int)UMPPartId.SabrRedirect, new SabrRedirect { Url = fake!.Root + "/moved?sabr=1" }.ToByteArray())]
            : Seg(1, 140, 2, 5000, "b")));
        await using (fake)
        {
            Assert.Equal("Iab", Encoding.ASCII.GetString((await Download(Session(fake.Url))).Audio));
            var second = fake.All[1];
            Assert.StartsWith("/moved?", second.Path);
            Assert.Contains("rn=1", second.Path);
        }
    }

    [Fact]
    public async Task AttestationRejectionAndReloadAreFatal()
    {
        await using (var rejected = FakeSabr.Ump(UmpTests.Part((int)UMPPartId.StreamProtectionStatus, new StreamProtectionStatus { Status = 3, MaxRetries = 2 }.ToByteArray())))
        {
            Assert.Equal("YouTube rejected this browser session. Play the video in the browser for a moment, then download again.",
                (await Assert.ThrowsAsync<SabrFatalException>(() => Download(Session(rejected.Url)))).Message);
            Assert.Equal(2, rejected.All.Length);
        }
        await using var reload = FakeSabr.Ump(UmpTests.Part((int)UMPPartId.ReloadPlayerResponse, new ReloadPlaybackContext().ToByteArray()));
        Assert.Equal("YouTube asked for a fresh session. Reopen the video in the browser and download again.",
            (await Assert.ThrowsAsync<SabrFatalException>(() => Download(Session(reload.Url)))).Message);
    }

    [Fact]
    public async Task StallFails()
    {
        await using var fake = FakeSabr.Ump(Policy(backoffMs: 20));
        Assert.Equal("The YouTube stream stopped making progress.",
            (await Assert.ThrowsAsync<SabrFatalException>(() => Download(Session(fake.Url), TimeSpan.FromMilliseconds(50)))).Message);
    }

    [Fact]
    public async Task OutOfOrderSegmentsAreNotWrittenAhead()
    {
        await using var fake = FakeSabr.Ump(
            [.. Fim(140, 3, "audio/mp4"), .. Seg(1, 140, 1, 0, "aaa"), .. Seg(0, 140, 0, 0, "INIT", init: true), .. Seg(2, 140, 1, 0, "aaa"), .. Seg(3, 140, 3, 10000, "ccc")],
            Seg(1, 140, 2, 5000, "bbb"),
            Seg(1, 140, 3, 10000, "ccc"));
        Assert.Equal("INITaaabbbccc", Encoding.ASCII.GetString((await Download(Session(fake.Url))).Audio));
    }

    [Fact]
    public async Task RedirectToForeignHostIsFatal()
    {
        await using var fake = FakeSabr.Ump([
            .. Fim(140, 2, "audio/mp4"), .. Seg(0, 140, 0, 0, "I", init: true), .. Seg(1, 140, 1, 0, "a"),
            .. UmpTests.Part((int)UMPPartId.SabrRedirect, new SabrRedirect { Url = "https://evil.example/videoplayback?sabr=1" }.ToByteArray())]);
        Assert.Equal("YouTube redirected the stream to an unexpected address.",
            (await Assert.ThrowsAsync<SabrFatalException>(() => Download(Session(fake.Url)))).Message);
        Assert.Single(fake.All);
    }

    [Fact]
    public async Task HttpRedirectIsFollowed()
    {
        await using var fake = new FakeSabr((_, req, res) => req.Path.StartsWith("/moved?", StringComparison.Ordinal)
            ? WriteUmp(res, [.. Fim(140, 1, "audio/mp4"), .. Seg(0, 140, 0, 0, "I", init: true), .. Seg(1, 140, 1, 0, "a")])
            : res.WriteHeadAsync(307, new Dictionary<string, string> { ["location"] = "/moved?sabr=1", ["content-length"] = "0" }));
        Assert.Equal("Ia", Encoding.ASCII.GetString((await Download(Session(fake.Url))).Audio));
        Assert.Equal(2, fake.All.Length);
        Assert.StartsWith("/moved?", fake.All[1].Path);
    }

    [Fact]
    public async Task OneTimeBackoffIsNotRepeated()
    {
        var times = new ConcurrentQueue<long>();
        var bodies = new[]
        {
            [.. Fim(140, 3, "audio/mp4"), .. Seg(0, 140, 0, 0, "I", init: true), .. Seg(1, 140, 1, 0, "a"), .. Policy(backoffMs: 700)],
            Seg(1, 140, 2, 5000, "b"),
            Seg(1, 140, 3, 10000, "c"),
        };
        await using var fake = new FakeSabr((n, _, res) =>
        {
            times.Enqueue(Stopwatch.GetTimestamp());
            return WriteUmp(res, bodies[n - 1]);
        });
        Assert.Equal("Iabc", Encoding.ASCII.GetString((await Download(Session(fake.Url))).Audio));
        var t = times.ToArray();
        Assert.True(Stopwatch.GetElapsedTime(t[0], t[1]) >= TimeSpan.FromMilliseconds(650), "the backoff is honored once");
        Assert.True(Stopwatch.GetElapsedTime(t[1], t[2]) < TimeSpan.FromMilliseconds(600), "and not repeated");
    }

    [Fact]
    public async Task StalePartialSegmentIsDiscardedOnRetry()
    {
        byte[] partial =
        [
            .. Fim(140, 2, "audio/mp4"), .. Seg(0, 140, 0, 0, "INIT", init: true), .. Seg(1, 140, 1, 0, "aaa"),
            .. UmpTests.Part((int)UMPPartId.MediaHeader, new MediaHeader { HeaderId = 2, VideoId = VideoId, Itag = 140, Lmt = 1, SegmentNum = 2, StartMs = 5000, DurationMs = 5000, SegmentLengthBytes = 3 }.ToByteArray()),
            .. UmpTests.Part((int)UMPPartId.Media, [2, (byte)'b', (byte)'b']),
        ];
        await using var fake = new FakeSabr(async (n, _, res) =>
        {
            if (n == 1)
            {
                await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-type"] = "application/vnd.yt-ump" });
                await res.WriteAsync(partial);
                await Task.Delay(100);
                res.Abort();
                return;
            }
            // Header id 2 is reused for an already-finished segment, so its header is skipped but its bytes still arrive.
            await WriteUmp(res, [.. Seg(2, 140, 1, 0, "z"), .. Seg(3, 140, 2, 5000, "bbb")]);
        });
        Assert.Equal("INITaaabbb", Encoding.ASCII.GetString((await Download(Session(fake.Url))).Audio));
    }

    [Fact]
    public void FallbackWalksTheMnHostList()
    {
        var next = SabrStream.NextFallback(new Uri("https://rr3---sn-abc.googlevideo.com/videoplayback?fvip=3&mn=sn-abc%2Csn-def&sabr=1"))!;
        Assert.Equal("rr3---sn-def.googlevideo.com", next.Host);
        Assert.Contains("fallback_count=1", next.Query);
        Assert.Contains("sabr=1", next.Query);
        Assert.Null(SabrStream.NextFallback(next));
        Assert.Null(SabrStream.NextFallback(new Uri("https://r1.googlevideo.com/videoplayback?sabr=1")));
    }

    [Fact]
    public async Task CancellationStopsPromptly()
    {
        await using var fake = new FakeSabr(async (_, _, res) =>
        {
            await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-type"] = "application/vnd.yt-ump" });
            await Task.Delay(TimeSpan.FromSeconds(30));
        });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(200);
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Download(Session(fake.Url), ct: cts.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }
}
