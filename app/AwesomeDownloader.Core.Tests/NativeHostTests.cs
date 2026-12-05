using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeDownloader.Core.Backend;
using AwesomeDownloader.Core.Tests.Backend;
using AwesomeDownloader.NativeMessaging;
using Microsoft.Win32;

namespace AwesomeDownloader.Core.Tests;

public sealed class NativeHostTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("awesome-native-host-test-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();
    private static JsonObject Sanitize(string json) => NativeHost.SanitizeRequest(Obj(json));
    private static JsonObject Sanitize(JsonObject message) => NativeHost.SanitizeRequest(message);
    private static string Rejects(string json) => Assert.ThrowsAny<Exception>(() => Sanitize(json)).Message;
    private static string Rejects(JsonObject message) => Assert.ThrowsAny<Exception>(() => Sanitize(message)).Message;
    private static void Same(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"expected {expected}, got {actual?.ToJsonString()}");

    private static byte[] Frame(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    private static string Decode1(byte[] data) => Assert.ThrowsAny<Exception>(() => NativeHost.Decode(new MemoryStream(data)).ToList()).Message;

    [Fact]
    public void FormatDiscoveryRestrictedToYouTubeWatchPages()
    {
        Same("""{"action":"formats","url":"https://www.youtube.com/watch?v=wLdZWyLOJCI"}""",
            Sanitize("""{"action":"formats","url":"https://m.youtube.com/watch?v=wLdZWyLOJCI&list=x"}"""));
        Assert.Equal("A YouTube watch URL is required.", Rejects("""{"action":"formats","url":"https://example.com"}"""));
        Assert.Equal("A YouTube watch URL is required.", Rejects("""{"action":"formats","url":"http://www.youtube.com/watch?v=wLdZWyLOJCI"}"""));
        Assert.Equal("A YouTube watch URL is required.", Rejects("""{"action":"formats","url":"https://www.youtube.com/watch?v=wLdZWyLOJC%0A"}"""));
        Assert.Equal("Invalid YouTube format.", Rejects("""{"action":"download","url":"https://www.youtube.com/watch?v=wLdZWyLOJCI","youtubeFormat":"--exec evil"}"""));
        Assert.Equal("137+140", (string?)Sanitize("""{"action":"download","url":"https://www.youtube.com/watch?v=wLdZWyLOJCI","youtubeFormat":"137+140"}""")["youtubeFormat"]);
    }

    [Fact]
    public void DefaultBridgeLocationIsUserProfile()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".awesome-downloader", "bridge.json"), NativeHost.BridgePath(null));
        Assert.Equal(Path.Combine(_root, "bridge.json"), NativeHost.BridgePath(_root));
        var path = Path.Combine(_root, "bridge.json");
        File.WriteAllText(path, """{"port":17843,"token":"test-token-with-at-least-twenty-characters"}""");
        Assert.Equal(new BridgeConfig(17843, "test-token-with-at-least-twenty-characters"), NativeHost.ReadBridge(path));
        foreach (var bad in new[] { """{"port":80,"token":"test-token-with-at-least-twenty-characters"}""", """{"port":17843,"token":"short"}""", """{"port":"17843","token":"test-token-with-at-least-twenty-characters"}""" })
        {
            File.WriteAllText(path, bad);
            Assert.Equal("Desktop bridge configuration is invalid.", Assert.ThrowsAny<Exception>(() => NativeHost.ReadBridge(path)).Message);
        }
    }

    [Fact]
    public void OneClickIntentOnlyForExplicitBoolean()
    {
        Assert.True((bool)Sanitize("""{"action":"download","url":"https://example.com/video.mp4","startNow":true}""")["startNow"]!);
        foreach (var value in new[] { "", ""","startNow":false""", ""","startNow":"true" """, ""","startNow":1""" })
            Assert.False(Sanitize($$"""{"action":"download","url":"https://example.com/video.mp4"{{value}}}""").ContainsKey("startNow"));
    }

    private sealed class ChunkedStream(byte[] data, params int[] chunks) : MemoryStream(data)
    {
        private int _next;
        // Stream.Read(Span) on a MemoryStream subclass funnels into this overload.
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, _next < chunks.Length ? chunks[_next++] : int.MaxValue));
    }

    [Fact]
    public void FramingAcceptsFragmentationAndMultipleMessages()
    {
        var data = NativeHost.Encode(new JsonObject { ["text"] = "héllo" }).Concat(NativeHost.Encode(new JsonObject { ["second"] = true })).ToArray();
        var messages = NativeHost.Decode(new ChunkedStream(data, 2, 7)).ToList();
        Assert.Equal(2, messages.Count);
        Same("""{"text":"héllo"}""", messages[0]);
        Same("""{"second":true}""", messages[1]);
    }

    [Fact]
    public void FramingRejectsOversizeAndTruncated()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 1024 * 1024 + 1);
        Assert.Equal("Native message size is invalid.", Decode1(header));
        Assert.Equal("Native message size is invalid.", Decode1(new byte[4]));
        Assert.Equal("Truncated native message.", Decode1([1, 0]));
        Assert.Equal("Truncated native message.", Decode1(Frame("""{"a":1}""")[..^1]));
        Assert.Equal("Response is too large.", Assert.ThrowsAny<Exception>(() => NativeHost.Encode(new JsonObject { ["a"] = new string('x', 1024 * 1024) })).Message);
    }

    [Fact]
    public void FramingRejectsPrimitivesAndArrays()
    {
        foreach (var value in new[] { "null", "42", "\"text\"", "[]" })
            Assert.Equal("Native message must be an object.", Decode1(Frame(value)));
    }

    [Fact]
    public void RequestValidationRestrictsUrlFilenamesActionsFields()
    {
        Same("""{"url":"https://example.com/file"}""", Sanitize("""{"action":"download","url":"https://example.com/file","headers":{"Cookie":"secret"},"command":"bad","directory":"C:\\x"}"""));
        Assert.Equal("Unsupported native action.", Rejects("""{"action":"execute","url":"https://example.com"}"""));
        Assert.Equal("Only HTTP(S) URLs without embedded credentials are supported.", Rejects("""{"action":"download","url":"file:///c:/x"}"""));
        Assert.Equal("Only HTTP(S) URLs without embedded credentials are supported.", Rejects("""{"action":"download","url":"https://user:pass@example.com"}"""));
        Assert.Equal("Invalid download URL.", Rejects("""{"action":"download","url":42}"""));
        Assert.Equal("Invalid filename.", Rejects("""{"action":"download","url":"https://example.com","filename":"../x"}"""));
        Assert.Equal("Invalid filename.", Rejects("""{"action":"download","url":"https://example.com","filename":".."}"""));
        Assert.Equal("Invalid filename.", Rejects("""{"action":"download","url":"https://example.com","filename":"a\u0001b"}"""));
        Assert.Equal("DASH manifests are not supported.", Rejects("""{"action":"download","url":"https://example.com/a.mpd"}"""));
        Assert.Equal("DASH manifests are not supported.", Rejects("""{"action":"download","url":"https://example.com/a.MPD?x=1"}"""));
        Assert.Equal("Invalid output format.", Rejects("""{"action":"download","url":"https://example.com/a","outputFormat":"exe"}"""));
        Assert.Equal("https://example.com/a.m3u8", (string?)Sanitize("""{"action":"download","url":"https://example.com/a.m3u8"}""")["url"]);
        Same("""{"url":"https://example.com/a","outputFormat":"mp3","filename":"song.mp3","referer":"https://example.com/page"}""",
            Sanitize("""{"action":"download","url":"https://example.com/a","outputFormat":"mp3","filename":"song.mp3","referer":"https://example.com/page"}"""));
    }

    [Fact]
    public async Task DesktopHandoffAuthenticatesSendsFieldsRequiresAcceptance()
    {
        var payloads = new List<JsonElement>();
        var reject = false;
        await using var bridge = await Bridge.StartAsync(_root, 0, p =>
        {
            if (reject) throw new InvalidOperationException("busy at https://cdn.test/x?token=1\nnext");
            lock (payloads) payloads.Add(p.Clone());
            return Task.FromResult(new[] { "accepted" });
        }, new YouTubeService(EngineFixture.Tools));
        var config = NativeHost.ReadBridge(Path.Combine(_root, "bridge.json"));
        Assert.Equal(bridge.Port, config.Port);

        Same("""{"ok":true,"id":"accepted"}""", await NativeHost.SubmitAsync(Obj("""{"url":"https://example.com/file"}"""), config, Ct));
        Assert.Equal("https://example.com/file", Assert.Single(payloads).GetProperty("url").GetString());

        reject = true;
        Assert.Equal("busy at [URL] next (400)", (await Assert.ThrowsAnyAsync<Exception>(() => NativeHost.SubmitAsync(Obj("""{"url":"https://example.com/file"}"""), config, Ct))).Message);
        Assert.Equal("Unauthorized. (401)", (await Assert.ThrowsAnyAsync<Exception>(() => NativeHost.SubmitAsync(Obj("""{"url":"https://example.com/file"}"""), config with { Token = new string('0', 64) }, Ct))).Message);
        Assert.Single(payloads);
    }

    [Fact]
    public void CapturedRequestContextAllowsOnlyBoundedHeaders()
    {
        var value = Sanitize("""{"action":"download","url":"https://example.com/video.m3u8","audioUrl":"https://example.com/audio.m3u8","requestHeaders":{"cookie":"session=test","user-agent":"Browser","authorization":"Bearer test","host":"evil.test","origin":"bad\r\nInjected: true","Referer":"https://x"}}""");
        Same("""{"cookie":"session=test","authorization":"Bearer test","user-agent":"Browser"}""", value["headers"]);
        Assert.Equal("https://example.com/audio.m3u8", (string?)value["audioUrl"]);
        Assert.Equal("Only HTTP(S) URLs without embedded credentials are supported.", Rejects("""{"action":"download","url":"https://example.com/a","audioUrl":"file:///secret"}"""));
    }

    [Fact]
    public void SabrHandoffAcceptsOnlyBoundedGoogleVideoSession()
    {
        const string url = "https://r1.googlevideo.com/videoplayback?id=asset&sabr=1";
        var sabr = Obj($$"""
            {"videoId":"wLdZWyLOJCI","serverAbrStreamingUrl":"{{url}}","videoPlaybackUstreamerConfig":"AQID","clientInfo":{"clientName":1,"clientVersion":"2.20261022.00.00"},"requestBody":"AQID","videoItag":137,"audioItag":140,"formats":[
              {"itag":137,"mimeType":"video/mp4; codecs=\"avc1\"","height":1080,"qualityLabel":"1080p","bitrate":3000000,"lastModified":"1","approxDurationMs":"10000"},
              {"itag":140,"mimeType":"audio/mp4; codecs=\"mp4a.40.2\"","audioQuality":"AUDIO_QUALITY_MEDIUM","bitrate":128000,"lastModified":"1","approxDurationMs":"10000"}]}
            """);
        JsonObject Request(Action<JsonObject>? change = null)
        {
            var copy = sabr.DeepClone().AsObject();
            change?.Invoke(copy);
            return new JsonObject { ["action"] = "download", ["url"] = url, ["sabr"] = copy, ["outputFormat"] = "mp4" };
        }

        var value = Sanitize(Request());
        Assert.Equal(137L, (long)value["sabr"]!["videoItag"]!);
        Assert.Equal("AQID", (string?)value["sabr"]!["requestBody"]);
        Same("""{"itag":137,"mimeType":"video/mp4; codecs=\"avc1\"","bitrate":3000000,"height":1080,"lastModified":"1","approxDurationMs":"10000","qualityLabel":"1080p","isDrc":false,"isVb":false}""", value["sabr"]!["formats"]![0]);
        Same("""{"clientName":1,"clientVersion":"2.20261022.00.00"}""", value["sabr"]!["clientInfo"]);

        var mixed = Sanitize(Request(s =>
        {
            s["formats"]!.AsArray().Add(Obj("""{"itag":248,"mimeType":"video/webm; codecs=\"vp9\"","bitrate":2000000,"xtags":"lang=en:acont=original"}"""));
            s["formats"]!.AsArray().Add(Obj("""{"itag":251,"mimeType":"audio/webm; codecs=\"opus\"","bitrate":128000}"""));
        }));
        Assert.Equal(4, mixed["sabr"]!["formats"]!.AsArray().Count);

        Assert.Equal("Invalid SABR text.", Rejects(Request(s => s["formats"]!.AsArray().Add(Obj("""{"itag":999,"mimeType":"text/html","bitrate":1}""")))));
        Assert.Equal("Invalid SABR stream URL.", Rejects(Request(s => s["serverAbrStreamingUrl"] = "https://googlevideo.com.evil.test/videoplayback?sabr=1")));
        Assert.Equal("Selected SABR format is unavailable.", Rejects(Request(s => s["audioItag"] = 999)));
        Assert.Equal("Invalid SABR number.", Rejects(Request(s => s.Remove("audioItag"))));
        Assert.Equal("Invalid SABR request body.", Rejects(Request(s => s["requestBody"] = "AQJ")));
        Assert.Equal("Invalid SABR text.", Rejects(Request(s => s["formats"]![0]!["lastModified"] = "1\n")));
        Assert.Equal("Invalid SABR formats.", Rejects(Request(s => s["formats"] = new JsonArray())));
    }

    [Fact]
    public async Task RunFramesErrorsAndAsksToStartTheApp()
    {
        var input = new MemoryStream([.. Frame("""{"action":"formats","url":"https://example.com"}"""), .. Frame("""{"action":"download","url":"https://example.com/a"}""")]);
        var output = new MemoryStream();
        await NativeHost.RunAsync(input, output, Path.Combine(_root, "missing", "bridge.json"), _root);
        var replies = NativeHost.Decode(new MemoryStream(output.ToArray())).ToList();
        Assert.Equal(2, replies.Count);
        Same("""{"ok":false,"error":"A YouTube watch URL is required."}""", replies[0]);
        Same("""{"ok":false,"error":"Start Awesome Downloader before sending downloads."}""", replies[1]);

        // ECONNREFUSED: bridge.json exists but nothing listens on its port.
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var config = Path.Combine(_root, "bridge.json");
        File.WriteAllText(config, $$"""{"port":{{port}},"token":"test-token-with-at-least-twenty-characters"}""");
        output = new MemoryStream();
        await NativeHost.RunAsync(new MemoryStream(Frame("""{"action":"download","url":"https://example.com/a"}""")), output, config, _root);
        Same("""{"ok":false,"error":"Start Awesome Downloader before sending downloads."}""", Assert.Single(NativeHost.Decode(new MemoryStream(output.ToArray()))));
    }
    private sealed class FailingAfterData(byte[] data) : MemoryStream(data)
    {
        // MemoryStream routes span reads of a subclass through this overload.
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, count) is > 0 and var n ? n : throw new NotSupportedException("stdin broke");
    }

    [Fact]
    public async Task UnexpectedInputFailureIsFramedAndQueuedWorkCompletes()
    {
        var output = new MemoryStream();
        await NativeHost.RunAsync(new FailingAfterData(Frame("""{"action":"formats","url":"https://example.com"}""")), output, Path.Combine(_root, "missing", "bridge.json"), _root);
        var errors = NativeHost.Decode(new MemoryStream(output.ToArray())).Select(r => (string?)r["error"]).Order().ToList();
        Assert.Equal(["A YouTube watch URL is required.", "stdin broke"], errors);
    }

    [Fact]
    public void ReadBridgeWhileTheAppHoldsTheFile()
    {
        var path = Path.Combine(_root, "bridge.json");
        File.WriteAllText(path, """{"port":17843,"token":"test-token-with-at-least-twenty-characters"}""");
        using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(17843, NativeHost.ReadBridge(path).Port);
    }

    [Fact]
    public async Task LaunchRetryWaitsOutAHalfWrittenBridgeJson()
    {
        var config = Path.Combine(_root, "bridge.json");
        File.WriteAllText(config, """{"port":""");
        File.WriteAllText(Path.Combine(_root, "desktop-launch.json"),
            new JsonObject { ["executable"] = Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["args"] = new JsonArray("/c", "exit") }.ToJsonString());
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new MemoryStream();
        var run = NativeHost.RunAsync(new MemoryStream(Frame("""{"action":"download","url":"https://example.com/a"}""")), output, config, _root);
        await Task.Delay(700, Ct);
        Assert.False(run.IsCompleted);
        await using var bridge = await Bridge.StartAsync(_root, 0, p => { received.TrySetResult(p.Clone()); return Task.FromResult(new[] { "accepted" }); },
            new YouTubeService(EngineFixture.Tools));
        await run.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Same("""{"ok":true,"id":"accepted"}""", Assert.Single(NativeHost.Decode(new MemoryStream(output.ToArray()))));
    }

    [Fact]
    public async Task FileErrorsReachTheExtensionWithoutPaths()
    {
        // bridge.json is missing, so the host launches the app, but desktop-launch.json cannot be read.
        var launch = Path.Combine(_root, "desktop-launch.json");
        File.WriteAllText(launch, "{}");
        var output = new MemoryStream();
        using (new FileStream(launch, FileMode.Open, FileAccess.Read, FileShare.None))
            await NativeHost.RunAsync(new MemoryStream(Frame("""{"action":"download","url":"https://example.com/a"}""")), output, Path.Combine(_root, "missing.json"), _root);
        var error = (string?)Assert.Single(NativeHost.Decode(new MemoryStream(output.ToArray())))["error"];
        Assert.DoesNotContain(_root, error);
        Assert.DoesNotContain(":\\", error);
    }

    [Fact]
    public void AccentActionReadsPaletteAndFallsBackToDwm()
    {
        Same("""{"action":"accent"}""", Sanitize("""{"action":"accent","extra":"ignored"}"""));
        var testRoot = $@"Software\AwesomeDownloaderTest-{Guid.NewGuid():N}";
        try
        {
            Assert.Null(NativeHost.ReadWindowsAccent(testRoot));
            using (var dwm = Registry.CurrentUser.CreateSubKey($@"{testRoot}\Microsoft\Windows\DWM"))
                dwm.SetValue("AccentColor", unchecked((int)0xff0000f0), RegistryValueKind.DWord);
            Assert.Equal(("#f00000", "#f00000"), NativeHost.ReadWindowsAccent(testRoot));

            var palette = new byte[32];
            // Index 1 (AccentLight2) = #ff6748, Index 4 (AccentDark1) = #cf0000.
            palette[4] = 0xff; palette[5] = 0x67; palette[6] = 0x48;
            palette[16] = 0xcf; palette[17] = 0x00; palette[18] = 0x00;
            using (var accent = Registry.CurrentUser.CreateSubKey($@"{testRoot}\Microsoft\Windows\CurrentVersion\Explorer\Accent"))
                accent.SetValue("AccentPalette", palette, RegistryValueKind.Binary);
            Assert.Equal(("#cf0000", "#ff6748"), NativeHost.ReadWindowsAccent(testRoot));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false); }
    }

    [Fact]
    public async Task AccentActionSucceedsWithoutBridgeOrDesktopLaunch()
    {
        var output = new MemoryStream();
        await NativeHost.RunAsync(new MemoryStream(Frame("""{"action":"accent"}""")), output, Path.Combine(_root, "missing", "bridge.json"), _root);
        var reply = Assert.Single(NativeHost.Decode(new MemoryStream(output.ToArray())));
        Assert.Equal(true, (bool?)reply["ok"]);
    }
}
