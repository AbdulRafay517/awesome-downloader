using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeDownloader.Core.Backend;
using Microsoft.Win32;
using static AwesomeDownloader.Core.Tests.Backend.EngineFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

// Ports of tests/sidecar-host.test.mjs. Each host gets temp AppData roots and a throwaway HKCU key, so neither the
// developer's browser profiles nor their real native-messaging registrations are ever read or written.
public sealed class BackendTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("awesome-backend-test-").FullName;
    private readonly string _registryRoot = $@"Software\AwesomeDownloaderTests\{Guid.NewGuid():N}";
    private readonly List<IAsyncDisposable> _cleanup = [];

    private string DataDir => Path.Combine(_root, "data");
    private string Roaming => Path.Combine(_root, "roaming");
    private string BridgeJson => Path.Combine(DataDir, "bridge.json");

    public async ValueTask DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(_cleanup)) await item.DisposeAsync();
        Registry.CurrentUser.DeleteSubKeyTree(_registryRoot, throwOnMissingSubKey: false);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private async Task<BackendHost> Start(bool importLegacy = false, int port = 0, ToolPaths? tools = null, bool packaged = false)
    {
        var resources = Path.Combine(_root, "resources");
        Directory.CreateDirectory(Path.Combine(resources, "extension"));
        Directory.CreateDirectory(Path.Combine(resources, "integration"));
        var host = await BackendHost.StartAsync(new BackendOptions(DataDir, Path.Combine(_root, "dl"), @"C:\Apps\AwesomeDownloader.exe", packaged,
            resources, tools ?? Tools, port, importLegacy, Path.Combine(_root, "local"), Roaming) { RegistryRoot = _registryRoot });
        _cleanup.Add(host);
        return host;
    }

    private async Task<string> Serve(byte[] body)
    {
        var server = TestServer.Start(async (_, res) =>
        {
            await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = body.Length.ToString(), ["content-type"] = "application/octet-stream" });
            await res.WriteAsync(body);
        });
        _cleanup.Add(server);
        return server.Url + "/f.bin";
    }

    private Task<HttpResponseMessage> PostBridge(string path, object body)
    {
        var config = JsonNode.Parse(File.ReadAllText(BridgeJson))!;
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{config["port"]}{path}")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", config["token"]!.GetValue<string>());
        return http.SendAsync(request, Ct);
    }

    private static string History(string id) => JsonSerializer.Serialize(new
    {
        version = 1, downloads = new[] { new { id, url = "http://127.0.0.1:1/f.bin", filename = id + ".bin", status = "complete" } },
    });

    private void SeedLegacy()
    {
        var legacy = Path.Combine(Roaming, "Awesome Downloader");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "downloads.json"), History("legacy"));
    }

    private static async Task<string[]> Ids(BackendHost host) => [.. (await host.CallAsync<Snapshot>("snapshot", null, Ct)).Downloads.Select(d => d.Id)];

    [Fact]
    public async Task SnapshotAnswersAndShellActionsRejected()
    {
        var host = await Start();
        var snapshot = await host.CallAsync<Snapshot>("snapshot", null, Ct);
        Assert.Empty(snapshot.Downloads);
        Assert.Equal(3, snapshot.Settings.MaxConcurrent);
        Assert.True(snapshot.Integration.Port > 0);
        Assert.Equal("This action is handled by the desktop app.",
            (await Assert.ThrowsAsync<BackendException>(() => host.CallAsync("action", new { id = "x", action = "open" }, Ct))).Message);
        Assert.Equal("Unknown method: nope", (await Assert.ThrowsAsync<BackendException>(() => host.CallAsync("nope", null, Ct))).Message);
    }

    [Fact]
    public async Task LegacyHistoryIgnoredWithoutFlag()
    {
        SeedLegacy();
        Assert.Empty(await Ids(await Start()));
    }

    [Fact]
    public async Task LegacyHistoryImportedWithFlag()
    {
        SeedLegacy();
        Assert.Equal(["legacy"], await Ids(await Start(importLegacy: true)));
    }

    [Fact]
    public async Task LegacyHistoryNeverOverwritesExisting()
    {
        SeedLegacy();
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(Path.Combine(DataDir, "downloads.json"), History("current"));
        Assert.Equal(["current"], await Ids(await Start(importLegacy: true)));
    }

    [Fact]
    public async Task BridgeDownloadsWaitForUiReadyThenOpenProgress()
    {
        var host = await Start();
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OpenProgressRequested += id => opened.TrySetResult(id);
        var url = await Serve(new byte[1024]);

        var posted = PostBridge("/downloads", new { url, startNow = true });
        await Task.Delay(500, Ct);
        Assert.False(posted.IsCompleted);
        await host.CallAsync("uiReady", null, Ct);
        using var response = await posted;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["ids"]![0]!.GetValue<string>();
        Assert.Equal(id, await opened.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task DownloadCompletesAndRaisesCompleted()
    {
        var host = await Start();
        var completed = new TaskCompletionSource<CompletedDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Completed += done => completed.TrySetResult(done);
        var url = await Serve(new byte[64 * 1024]);

        var ids = await host.CallAsync<string[]>("add", new { url, startNow = true }, Ct);
        var done = await completed.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(ids[0], done.Id);
        Assert.False(string.IsNullOrEmpty(done.Filename));
        Assert.Equal(64 * 1024, new FileInfo(done.Path!).Length);
    }

    [Fact]
    public async Task ShutdownRemovesBridgeJson()
    {
        var host = await Start();
        Assert.True(File.Exists(BridgeJson));
        await host.ShutdownAsync(TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(BridgeJson));
    }

    [Fact]
    public async Task ShutdownWithPendingBridgeDownloadRejectsIt()
    {
        var host = await Start();
        var opened = false;
        host.OpenProgressRequested += _ => opened = true;
        var url = await Serve(new byte[1024]);
        var posted = PostBridge("/downloads", new { url, startNow = true });
        await Task.Delay(300, Ct);

        var clock = Stopwatch.StartNew();
        await host.ShutdownAsync(TimeSpan.FromSeconds(5));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"shutdown took {clock.Elapsed}");

        try
        {
            using var response = await posted.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.True((int)response.StatusCode >= 400, $"unexpected status {response.StatusCode}");
        }
        catch (HttpRequestException) { }
        Assert.False(opened);
    }

    [Fact]
    public async Task ShutdownDoesNotWaitForSlowBridgeRequest()
    {
        var tools = Path.Combine(_root, "tools");
        Directory.CreateDirectory(tools);
        var hold = Path.Combine(tools, "hold");
        File.WriteAllText(hold, "");
        var ytDlp = Path.Combine(tools, "yt-dlp.cmd");
        // Blocks (up to ~45 s) until the hold file is removed in the finally below.
        File.WriteAllText(ytDlp, "@echo off\r\nfor /l %%i in (1,1,45) do (if not exist \"%~dp0hold\" exit /b 1\r\nping -n 2 127.0.0.1 >nul)\r\nexit /b 1\r\n");
        try
        {
            var host = await Start(tools: Tools with { YtDlp = ytDlp });
            var posted = PostBridge("/formats", new { url = "https://www.youtube.com/watch?v=wLdZWyLOJCI" });
            await Task.Delay(500, Ct);
            Assert.False(posted.IsCompleted);
            var history = Path.Combine(DataDir, "downloads.json");
            File.Delete(history);

            var clock = Stopwatch.StartNew();
            await host.ShutdownAsync(TimeSpan.FromSeconds(5));

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), $"shutdown took {clock.Elapsed}");
            Assert.True(File.Exists(history));
            try { (await posted.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Dispose(); } catch (HttpRequestException) { }
        }
        finally { File.Delete(hold); }
    }

    [Fact]
    public async Task ChangedSubscriberExceptionDoesNotStopOthers()
    {
        var host = await Start();
        var seen = new TaskCompletionSource<Snapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Changed += _ => throw new InvalidOperationException("subscriber failure");
        host.Changed += snapshot => { if (snapshot.Settings.MaxConcurrent == 2) seen.TrySetResult(snapshot); };

        await host.CallAsync("settings", new { maxConcurrent = 2 }, Ct);

        var snapshot = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotNull(snapshot.Integration);
        Assert.True(snapshot.Integration.Port > 0);
    }

    [Fact]
    public async Task ConcurrentChangesDeliverTheFinalSnapshotLast()
    {
        var host = await Start();
        Snapshot? last = null;
        // A slow first subscriber widens the window in which an older snapshot could overtake a newer one.
        host.Changed += _ => Thread.Sleep(Random.Shared.Next(2) * 20);
        host.Changed += snapshot => Volatile.Write(ref last, snapshot);

        for (var round = 0; round < 5; round++)
        {
            await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Run(async () =>
            {
                for (var j = 0; j < 4; j++) await host.CallAsync("settings", new { speedLimitKbps = round * 100 + i * 10 + j }, Ct);
            }, Ct)));
            var final = await host.CallAsync<Snapshot>("snapshot", null, Ct);
            Assert.Equal(final.Settings.SpeedLimitKbps, Volatile.Read(ref last)!.Settings.SpeedLimitKbps);
        }
    }

    [Fact]
    public async Task StartsWhenARunningConnectorLocksNativeHost()
    {
        var installed = Path.Combine(DataDir, "BrowserIntegration", "integration");
        Directory.CreateDirectory(installed);
        File.WriteAllText(Path.Combine(installed, "native-host.exe"), "old");
        File.WriteAllText(Path.Combine(installed, "other.txt"), "old");
        Directory.CreateDirectory(Path.Combine(_root, "resources", "integration"));
        File.WriteAllText(Path.Combine(_root, "resources", "integration", "native-host.exe"), "new");
        File.WriteAllText(Path.Combine(_root, "resources", "integration", "other.txt"), "new");

        // Like a running executable: readable, but not writable or deletable.
        using (new FileStream(Path.Combine(installed, "native-host.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var host = await Start(packaged: true);
            Assert.NotNull((await host.CallAsync<Snapshot>("snapshot", null, Ct)).Integration);
        }
        Assert.Equal("new", File.ReadAllText(Path.Combine(installed, "other.txt")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(installed, "native-host.exe")));
    }

    [Fact]
    public async Task PortInUseReportsErrorAndContinues()
    {
        var held = new TcpListener(IPAddress.Loopback, 0);
        held.Start();
        try
        {
            var host = await Start(port: ((IPEndPoint)held.LocalEndpoint).Port);
            var errors = new List<SidecarError>();
            host.ErrorReported += errors.Add;
            Assert.Empty(errors);

            await host.CallAsync("uiReady", null, Ct);

            var error = Assert.Single(errors);
            Assert.Equal("Browser connection unavailable", error.Title);
            Assert.False(string.IsNullOrEmpty(error.Message));
            Assert.Null((await host.CallAsync<Snapshot>("snapshot", null, Ct)).Integration.Port);
            var url = await Serve(new byte[16]);
            Assert.Single(await host.CallAsync<string[]>("add", new { url, queueOnly = true }, Ct));
        }
        finally { held.Stop(); }
    }
}
