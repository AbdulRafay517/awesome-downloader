using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class HttpTests
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private static Task Empty(TestResponse res, int status, params (string, string)[] headers) =>
        res.WriteHeadAsync(status, headers.ToDictionary(h => h.Item1, h => h.Item2));

    [Fact]
    public void ValidUrlRejectsFileJavascriptAndCredentials()
    {
        Assert.Equal("Only HTTP and HTTPS downloads are supported.", Assert.Throws<InvalidOperationException>(() => Http.ValidUrl("file:///c:/x")).Message);
        Assert.Equal("Only HTTP and HTTPS downloads are supported.", Assert.Throws<InvalidOperationException>(() => Http.ValidUrl("javascript:alert(1)")).Message);
        Assert.Equal("Use request headers for authentication, not credentials in URLs.", Assert.Throws<InvalidOperationException>(() => Http.ValidUrl("http://u:p@h/")).Message);
        Assert.Equal("Invalid download URL.", Assert.Throws<InvalidOperationException>(() => Http.ValidUrl("http://h/" + new string('a', 16385))).Message);
        Assert.Equal("http://h/x", Http.ValidUrl("http://h/x"));
    }

    [Fact]
    public void CleanHeadersDropsInjectionAndTransportHeaders()
    {
        var cleaned = Http.CleanHeaders(new Dictionary<string, string>
        {
            ["Cookie"] = "a", ["x-evil"] = "1", ["referer"] = "a\r\nb", ["accept-encoding"] = "gzip",
        });
        Assert.Equal(new Dictionary<string, string>
        {
            ["cookie"] = "a", ["user-agent"] = "AwesomeDownloader/0.1", ["accept-encoding"] = "identity",
        }, cleaned);
    }

    private static readonly Dictionary<string, string> Sensitive = new()
    {
        ["cookie"] = "c", ["authorization"] = "Bearer t", ["origin"] = "http://o", ["referer"] = "http://r/private?q=1",
    };

    [Fact]
    public async Task CrossOriginRedirectStripsRefererAndCredentials()
    {
        TestRequest? seen = null;
        await using var b = TestServer.Start((req, res) => { seen = req; return Empty(res, 200, ("content-length", "0")); });
        await using var a = TestServer.Start((_, res) => Empty(res, 302, ("location", b.Url + "/dest"), ("content-length", "0")));

        using var r = await Http.SendAsync(a.Url + "/start", HttpMethod.Get, Sensitive, CancellationToken.None);

        Assert.Equal(200, r.Status);
        Assert.Equal(b.Url + "/dest", r.FinalUrl);
        foreach (var k in Sensitive.Keys) Assert.DoesNotContain(k, seen!.Headers.Keys);
    }

    [Fact]
    public async Task SameOriginRedirectKeepsCredentials()
    {
        TestRequest? seen = null;
        await using var a = TestServer.Start((req, res) =>
        {
            if (req.Path == "/start") return Empty(res, 302, ("location", "/dest"), ("content-length", "0"));
            seen = req;
            return Empty(res, 200, ("content-length", "0"));
        });

        using var r = await Http.SendAsync(a.Url + "/start", HttpMethod.Get, Sensitive, CancellationToken.None);

        Assert.Equal(a.Url + "/dest", r.FinalUrl);
        foreach (var (k, v) in Sensitive) Assert.Equal(v, seen!.Headers[k]);
    }

    [Fact]
    public async Task RedirectLoopStopsAfterTenHops()
    {
        await using var a = TestServer.Start((_, res) => Empty(res, 302, ("location", "/loop"), ("content-length", "0")));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Http.SendAsync(a.Url + "/loop", HttpMethod.Get, NoHeaders, CancellationToken.None));
        Assert.Equal("Too many redirects.", e.Message);
    }

    [Fact]
    public async Task ProbeRetriesTransientHeadAndHonoursRetryAfter()
    {
        var heads = 0;
        await using var a = TestServer.Start((req, res) =>
        {
            if (req.Method == "HEAD" && Interlocked.Increment(ref heads) <= 2) return Empty(res, 503, ("retry-after", "0"), ("content-length", "0"));
            return Empty(res, 200, ("content-length", "7"), ("accept-ranges", "bytes"), ("etag", "\"e1\""));
        });

        var info = await Http.ProbeAsync(a.Url + "/f", NoHeaders, CancellationToken.None);

        Assert.Equal(3, heads);
        Assert.Equal(7, info.Total);
        Assert.True(info.Ranges);
        Assert.Equal("\"e1\"", info.Validator);
    }

    [Fact]
    public async Task ProbeStopsAfterFourAttempts()
    {
        var heads = 0;
        await using var a = TestServer.Start((_, res) =>
        {
            Interlocked.Increment(ref heads);
            return Empty(res, 503, ("retry-after", "0"), ("content-length", "0"));
        });
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Http.ProbeAsync(a.Url + "/f", NoHeaders, CancellationToken.None));
        Assert.Equal("Server returned HTTP 503 after 4 probe attempts.", e.Message);
        Assert.Equal(4, heads);
    }

    [Fact]
    public async Task ProbeRefusesLongCooldown()
    {
        await using var a = TestServer.Start((_, res) => Empty(res, 429, ("retry-after", "120"), ("content-length", "0")));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Http.ProbeAsync(a.Url + "/f", NoHeaders, CancellationToken.None));
        Assert.StartsWith("The server requested a longer cooldown. Retry after 120 seconds.", e.Message);
    }

    [Fact]
    public async Task ZeroLengthHeadFallsBackToRangedGet()
    {
        await using var a = TestServer.Start(async (req, res) =>
        {
            if (req.Method == "HEAD") { await Empty(res, 200, ("content-length", "0")); return; }
            Assert.Equal("bytes=0-0", req.Headers["range"]);
            await Empty(res, 206, ("content-range", "bytes 0-0/5000"), ("content-length", "1"));
            await res.WriteAsync(new byte[1]);
        });

        var info = await Http.ProbeAsync(a.Url + "/f", NoHeaders, CancellationToken.None);

        Assert.Equal(5000, info.Total);
        Assert.True(info.Ranges);
    }

    [Fact]
    public async Task ZeroLengthHeadConfirmedBy416StaysEmpty()
    {
        await using var a = TestServer.Start((req, res) => req.Method == "HEAD"
            ? Empty(res, 200, ("content-length", "0"))
            : Empty(res, 416, ("content-range", "bytes */0"), ("content-length", "0")));

        var info = await Http.ProbeAsync(a.Url + "/f", NoHeaders, CancellationToken.None);

        Assert.Equal(0, info.Total);
        Assert.False(info.Ranges);
    }

    [Fact]
    public async Task FailedHeadAndRangedGetReportsStatus()
    {
        await using var a = TestServer.Start((req, res) => Empty(res, req.Method == "HEAD" ? 403 : 416, ("content-length", "0")));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Http.ProbeAsync(a.Url + "/f", NoHeaders, CancellationToken.None));
        Assert.Equal("Server returned HTTP 403.", e.Message);
    }

    [Fact]
    public void RetryAfterParsesSecondsAndDates()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(TimeSpan.FromSeconds(5), Http.RetryAfter("5", now));
        var d = Http.RetryAfter(now.AddSeconds(10).ToString("R"), now)!.Value;
        Assert.InRange(d.TotalSeconds, 8, 10);
        Assert.Null(Http.RetryAfter("soon", now));
        Assert.Null(Http.RetryAfter(null, now));
    }

    [Theory]
    [InlineData(408, true), InlineData(429, true), InlineData(500, true), InlineData(503, true)]
    [InlineData(501, false), InlineData(505, false), InlineData(404, false)]
    public void TransientStatusMatchesJs(int status, bool expected) => Assert.Equal(expected, Http.TransientStatus(status));

    [Fact]
    public async Task IdleTimeoutThrowsWhenBodyStalls()
    {
        await using var a = TestServer.Start(async (_, res) =>
        {
            await Empty(res, 200, ("content-length", "10"));
            await res.WriteAsync(new byte[2]);
            await Task.Delay(2000);
        });
        using var r = await Http.SendAsync(a.Url + "/f", HttpMethod.Get, NoHeaders, CancellationToken.None);
        var ct = TestContext.Current.CancellationToken;
        await using var body = Http.IdleTimeout(await r.Message.Content.ReadAsStreamAsync(ct), TimeSpan.FromMilliseconds(300), ct);
        var buf = new byte[10];
        Assert.Equal(2, await body.ReadAsync(buf, ct));
        var e = await Assert.ThrowsAsync<IOException>(async () => _ = await body.ReadAsync(buf, ct));
        Assert.Equal("Connection timed out.", e.Message);
    }

    [Theory]
    [InlineData("Wed, 21 Oct 2015 07:28:00 GMT")]
    [InlineData("Wed,  21 Oct 2015 07:28:00 GMT")]
    [InlineData("wed, 21 oct 2015 07:28:00 gmt")]
    public async Task ValidatorKeepsRawLastModified(string lastModified)
    {
        await using var a = TestServer.Start((_, res) => Empty(res, 200, ("content-length", "7"), ("etag", "W/\"x\""), ("last-modified", lastModified)));
        var info = await Http.ProbeAsync(a.Url + "/f", NoHeaders, CancellationToken.None);
        Assert.Equal(lastModified, info.Validator);
    }

    [Fact]
    public void RetryAfterHugeSecondsDoesNotOverflow() =>
        Assert.True(Http.RetryAfter("99999999999999999999999", DateTimeOffset.UtcNow) > TimeSpan.FromSeconds(60));

    [Fact]
    public async Task ThrowingHandlerFailsAtDispose()
    {
        var server = TestServer.Start((_, _) => throw new InvalidOperationException("boom"));
        try { await Http.SendAsync(server.Url + "/f", HttpMethod.Get, NoHeaders, CancellationToken.None); } catch (HttpRequestException) { }
        var e = await Assert.ThrowsAsync<InvalidOperationException>(async () => await server.DisposeAsync());
        Assert.Equal("boom", e.Message);
    }
}
