using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class EngineFixture : IAsyncDisposable
{
    public static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(30);
    public static readonly ToolPaths Tools = new("ffmpeg.exe", null, null);

    public byte[] Data { get; } = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 37);
    public ConcurrentQueue<(long Start, long End)> Ranges { get; } = new();
    public string Root { get; } = Directory.CreateTempSubdirectory("awesome-download-test-").FullName;
    public string StateDir => Path.Combine(Root, "state");
    public string DownloadsDir => Path.Combine(Root, "downloads");
    public DownloadEngine Engine { get; private set; } = null!;
    public string Url => _server.Url;
    public string Etag { get; set; } = "\"fixture-1\"";

    private readonly TestServer _server;
    private readonly bool _slow;
    private readonly Func<TestRequest, TestResponse, Task<bool>>? _intercept;

    private EngineFixture(bool slow, Func<TestRequest, TestResponse, Task<bool>>? intercept)
    {
        _slow = slow;
        _intercept = intercept;
        _server = TestServer.Start(Handle);
    }

    public static async Task<EngineFixture> StartAsync(bool slow = false, Func<TestRequest, TestResponse, Task<bool>>? intercept = null, ToolPaths? tools = null)
    {
        var f = new EngineFixture(slow, intercept);
        f.Engine = await DownloadEngine.StartAsync(f.StateDir, f.DownloadsDir, tools ?? Tools, Tick);
        return f;
    }

    public static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static async Task Until(Func<bool> check, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!check())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for download state.");
            await Task.Delay(15);
        }
    }

    public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private async Task Handle(TestRequest req, TestResponse res)
    {
        // The client may drop the connection mid-body (cancel, dispose); that is not a handler failure.
        try { await Serve(req, res); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException) { }
    }

    private async Task Serve(TestRequest req, TestResponse res)
    {
        if (_intercept is not null && await _intercept(req, res)) return;
        if (req.Path == "/redirect") { await res.WriteHeadAsync(302, new Dictionary<string, string> { ["location"] = "/file.bin" }); return; }
        if (req.Path == "/missing") { await res.WriteHeadAsync(404, new Dictionary<string, string> { ["content-length"] = "0" }); return; }

        var noRange = req.Path == "/plain";
        var headers = new Dictionary<string, string> { ["etag"] = Etag };
        if (!noRange) headers["accept-ranges"] = "bytes";
        long start = 0, end = Data.Length - 1;
        var status = 200;
        if (req.Headers.ContainsKey("range") && req.Path == "/ignore-range")
        {
            headers["content-length"] = Data.Length.ToString();
            await res.WriteHeadAsync(200, headers);
            await res.WriteAsync(Data);
            return;
        }
        if (req.Headers.TryGetValue("range", out var range) && !noRange)
        {
            var parts = range["bytes=".Length..].Split('-');
            start = long.Parse(parts[0]);
            end = long.Parse(parts[1]);
            Ranges.Enqueue((start, end));
            status = 206;
            headers["content-range"] = $"bytes {start}-{end}/{Data.Length}";
        }
        headers["content-length"] = (end - start + 1).ToString();
        await res.WriteHeadAsync(status, headers);
        if (req.Method == "HEAD") return;
        if (!_slow) { await res.WriteAsync(Data.AsMemory((int)start, (int)(end - start + 1))); return; }
        for (var offset = start; offset <= end; offset += 16384)
        {
            await res.WriteAsync(Data.AsMemory((int)offset, (int)Math.Min(16384, end + 1 - offset)));
            await Task.Delay(5);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Engine is not null) await Engine.DisposeAsync();
        await _server.DisposeAsync();
        try { Directory.Delete(Root, true); } catch (IOException) { }
    }
}
