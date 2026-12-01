using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed partial class BridgeTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("awesome-bridge-test-").FullName;
    private readonly List<JsonElement> _payloads = [];
    private readonly YouTubeService _youtube = new(EngineFixture.Tools);

    private string DataDir => Path.Combine(_root, "state");
    private string ConfigPath => Path.Combine(DataDir, "bridge.json");

    private Task<Bridge> Start(Func<JsonElement, Task<string[]>>? onDownload = null, int port = 0) =>
        Bridge.StartAsync(DataDir, port, onDownload ?? (p => { lock (_payloads) _payloads.Add(p.Clone()); return Task.FromResult(new[] { "id-1" }); }), _youtube);

    private string Token => JsonNode.Parse(File.ReadAllText(ConfigPath))!["token"]!.GetValue<string>();

    private static async Task<(int Status, string Head, string Body)> Raw(int port, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, Ct);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(request), Ct);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, Ct);
        var text = Encoding.UTF8.GetString(ms.ToArray());
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(split > 0, $"No HTTP response: '{text}'");
        return (int.Parse(text.Split(' ')[1]), text[..split], text[(split + 4)..]);
    }

    private string Post(int port, string path, string body, string? extra = null, string? host = null, bool auth = true, string contentType = "application/json") =>
        $"POST {path} HTTP/1.1\r\nHost: {host ?? $"127.0.0.1:{port}"}\r\n" +
        (auth ? $"Authorization: Bearer {Token}\r\n" : "") +
        $"Content-Type: {contentType}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{extra}\r\n{body}";

    [Fact]
    public async Task BridgeRequiresTokenAndRejectsWebOrigins()
    {
        await using var bridge = await Start();
        var p = bridge.Port;
        const string body = """{"url":"https://example.com/file.bin","directory":"C:\\x","startNow":true,"filename":"a.bin","scheduledAt":1}""";
        Assert.Equal(401, (await Raw(p, Post(p, "/downloads", body, auth: false))).Status);
        Assert.Equal(401, (await Raw(p, Post(p, "/downloads", body).Replace(Token, new string('0', 64)))).Status);
        var origin = await Raw(p, Post(p, "/downloads", body, extra: "Origin: https://evil\r\n"));
        Assert.Equal(403, origin.Status);
        Assert.Equal("""{"error":"Forbidden origin or host."}""", origin.Body);
        Assert.Equal(403, (await Raw(p, Post(p, "/downloads", body, extra: "Origin:\r\n"))).Status);
        Assert.Equal(403, (await Raw(p, Post(p, "/downloads", body, host: "localhost:" + p))).Status);
        Assert.Equal(403, (await Raw(p, Post(p, "/downloads", body, host: "evil.test"))).Status);
        Assert.Empty(_payloads);

        var ok = await Raw(p, Post(p, "/downloads", body));
        Assert.Equal(201, ok.Status);
        Assert.Contains("content-type: application/json", ok.Head, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cache-control: no-store", ok.Head, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("connection: close", ok.Head, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("""{"ok":true,"ids":["id-1"]}""", ok.Body);
        var payload = Assert.Single(_payloads);
        Assert.Equal(["filename", "startNow", "url"], payload.EnumerateObject().Select(x => x.Name).Order());
        Assert.True(payload.GetProperty("startNow").GetBoolean());

        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{p}/downloads")
        {
            Content = new StringContent("""{"url":"https://example.com/b","startNow":"yes"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", Token);
        using var response = await http.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.False(_payloads[1].GetProperty("startNow").GetBoolean());
    }

    [Fact]
    public async Task RoutesAndContentTypeAreChecked()
    {
        await using var bridge = await Start();
        var p = bridge.Port;
        var health = await Raw(p, $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\nAuthorization: Bearer {Token}\r\n\r\n");
        Assert.Equal((200, """{"ok":true,"version":"0.1.0"}"""), (health.Status, health.Body));
        Assert.Equal(404, (await Raw(p, Post(p, "/downloads?x=1", "{}"))).Status);
        Assert.Equal(404, (await Raw(p, $"GET /downloads HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\nAuthorization: Bearer {Token}\r\n\r\n")).Status);
        var json = await Raw(p, Post(p, "/downloads", "{}", contentType: "text/plain"));
        Assert.Equal((415, """{"error":"JSON required."}"""), (json.Status, json.Body));
        Assert.Equal(400, (await Raw(p, Post(p, "/downloads", "{not json"))).Status);
        var formats = await Raw(p, Post(p, "/formats", """{"url":"https://example.com/x"}"""));
        Assert.Equal((400, """{"error":"A valid YouTube video URL is required."}"""), (formats.Status, formats.Body));
        Assert.Equal(400, (await Raw(p, "garbage\r\n\r\n")).Status);
        Assert.Equal(400, (await Raw(p, $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\nHost: 127.0.0.1:{p}\r\n\r\n")).Status);
        Assert.Equal(200, (await Raw(p, $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\nAuthorization: Bearer {Token}\r\n\r\n")).Status);
        Assert.Empty(_payloads);
    }

    [Fact]
    public async Task BridgeJsonHasPortAndHexToken()
    {
        await using var bridge = await Start();
        var saved = JsonNode.Parse(File.ReadAllText(ConfigPath))!;
        Assert.True(saved["port"]!.GetValue<int>() > 0);
        Assert.Equal(bridge.Port, saved["port"]!.GetValue<int>());
        Assert.Matches(HexToken(), saved["token"]!.GetValue<string>());
    }

    [Fact]
    public async Task BridgeJsonIsReplacedWholeOverStaleFiles()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(ConfigPath, """{"port":1,"token":"stale"}""");
        File.WriteAllText(ConfigPath + ".tmp", """{"port":""");
        // A native host reading the old file at that moment only delays the replace (Windows refuses to replace an open file).
        var reader = new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        _ = Task.Delay(100, Ct).ContinueWith(_ => reader.Dispose(), Ct);
        await using (var bridge = await Start())
        {
            Assert.Equal(bridge.Port, JsonNode.Parse(File.ReadAllText(ConfigPath))!["port"]!.GetValue<int>());
            Assert.False(File.Exists(ConfigPath + ".tmp"));
        }
        Assert.False(File.Exists(ConfigPath));
    }

    [Fact]
    public async Task DisposeRemovesOnlyOwnBridgeJson()
    {
        await (await Start()).DisposeAsync();
        Assert.False(File.Exists(ConfigPath));
        var bridge = await Start();
        File.WriteAllText(ConfigPath, """{"port":1,"token":"other"}""");
        await bridge.DisposeAsync();
        Assert.True(File.Exists(ConfigPath));
    }

    [Fact]
    public async Task OversizeBodyRejected()
    {
        await using var bridge = await Start();
        var p = bridge.Port;
        var big = await Raw(p, $"POST /downloads HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\nAuthorization: Bearer {Token}\r\nContent-Type: application/json\r\nContent-Length: 1048577\r\n\r\n{{");
        Assert.Equal((413, """{"error":"Request too large."}"""), (big.Status, big.Body));
        Assert.Equal(431, (await Raw(p, $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\nX: {new string('a', 17000)}\r\n\r\n")).Status);
        Assert.Empty(_payloads);
    }

    [Fact]
    public async Task MissingContentLengthRejected()
    {
        await using var bridge = await Start();
        var p = bridge.Port;
        var res = await Raw(p, $"POST /downloads HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\nAuthorization: Bearer {Token}\r\nContent-Type: application/json\r\n\r\n{{}}");
        Assert.Equal((411, """{"error":"Length required."}"""), (res.Status, res.Body));
        Assert.Equal(400, (await Raw(p, Post(p, "/downloads", "{}", extra: "Transfer-Encoding: chunked\r\n"))).Status);
        Assert.Empty(_payloads);
    }

    [Fact]
    public async Task PortInUseReportsErrorAndContinues()
    {
        var held = new TcpListener(IPAddress.Loopback, 0);
        held.Start();
        try
        {
            await Assert.ThrowsAsync<SocketException>(() => Start(port: ((IPEndPoint)held.LocalEndpoint).Port));
            Assert.False(File.Exists(ConfigPath));
        }
        finally { held.Stop(); }
    }

    [Fact]
    public async Task DisposeReleasesPendingRequests()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = new TaskCompletionSource<string[]>();
        var bridge = await Start(_ => { reached.TrySetResult(); return parked.Task; });
        var p = bridge.Port;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, p, Ct);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(Post(p, "/downloads", """{"url":"https://example.com/a"}""")), Ct);
        using var idle = new TcpClient();
        await idle.ConnectAsync(IPAddress.Loopback, p, Ct);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        var received = Task.Run(async () =>
        {
            var total = 0;
            var buf = new byte[1024];
            try { int n; while ((n = await stream.ReadAsync(buf, Ct)) > 0) total += n; }
            catch (IOException) { }
            return total;
        }, Ct);
        await bridge.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3), Ct);
        Assert.Same(received, await Task.WhenAny(received, Task.Delay(TimeSpan.FromSeconds(3), Ct)));
        Assert.Equal(0, await received);
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex HexToken();
}
