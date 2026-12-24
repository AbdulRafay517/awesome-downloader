using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeDownloader.Core.Backend;
using Microsoft.Win32;
using static AwesomeDownloader.Core.Tests.Backend.EngineFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

// As in BackendTests, each host gets temp AppData roots and a throwaway HKCU key.
[Collection("TorrentEngine")]
public sealed class TorrentBackendTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("awesome-torrent-backend-test-").FullName;
    private readonly string _registryRoot = $@"Software\AwesomeDownloaderTests\{Guid.NewGuid():N}";
    private readonly List<IAsyncDisposable> _cleanup = [];

    private string Dir(params string[] parts) => Path.Combine([_root, .. parts]);
    private string StateFile(string name = "host") => Dir(name, "data", "torrents.json");

    public async ValueTask DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(_cleanup)) await item.DisposeAsync();
        Registry.CurrentUser.DeleteSubKeyTree(_registryRoot, throwOnMissingSubKey: false);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private async Task<BackendHost> Start(string name = "host", int port = 0)
    {
        Directory.CreateDirectory(Dir(name, "resources", "extension"));
        Directory.CreateDirectory(Dir(name, "resources", "integration"));
        var host = await BackendHost.StartAsync(new BackendOptions(Dir(name, "data"), Dir(name, "dl"), @"C:\Apps\AwesomeDownloader.exe", false,
            Dir(name, "resources"), Tools, port, LocalAppData: Dir(name, "local"), RoamingAppData: Dir(name, "roaming"))
            { RegistryRoot = _registryRoot, TorrentListenAddress = IPAddress.Loopback });
        _cleanup.Add(host);
        return host;
    }

    private async Task<BackendHost> StartOffline(string name = "host")
    {
        var host = await Start(name);
        await host.CallAsync("torrentSettings", TorrentFixture.Offline, Ct);
        return host;
    }

    private static async Task<string> Add(BackendHost host, string source, string directory, bool queueOnly = false)
    {
        var inspection = await host.CallAsync<TorrentInspection>("torrentInspect", new { source }, Ct);
        Assert.True(inspection.Ready);
        return await host.CallAsync<string>("torrentAdd", new { token = inspection.Token, directory, queueOnly }, Ct);
    }

    private static async Task<IReadOnlyList<TorrentInfo>> Torrents(BackendHost host) => (await host.CallAsync<Snapshot>("snapshot", null, Ct)).Torrents!;

    private static async Task WaitForStatus(BackendHost host, string id, string status)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await Torrents(host)).Single(t => t.Id == id) is var torrent && torrent.Status != status)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {status}: {torrent}");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task<string> Error(BackendHost host, string method, object parameters) =>
        (await Assert.ThrowsAsync<BackendException>(() => host.CallAsync(method, parameters, Ct))).Message;

    private static IEnumerable<string> Keys(JsonElement json) => json.EnumerateObject().Select(p => p.Name).Order();

    [Fact]
    public async Task SnapshotKeepsExistingKeysAndAddsTorrentKeys()
    {
        var json = await (await Start()).CallAsync("snapshot", null, Ct);

        Assert.Equal(new[] { "downloads", "integration", "settings", "torrentSettings", "torrents" }.Order(), Keys(json));
        Assert.Equal(0, json.GetProperty("downloads").GetArrayLength());
        string[] settings = ["defaultDirectory", "maxConcurrent", "connections", "speedLimitKbps", "categoryDirectories", "notifyOnComplete",
            "revealOnComplete", "confirmBrowserDownloads", "hideCompletionDialog", "hideProgressDetails", "startWithWindows"];
        Assert.Equal(settings.Order(), Keys(json.GetProperty("settings")));
        string[] integration = ["port", "browsers", "connectionError", "extensionPath", "integrationPath", "packaged", "executable"];
        Assert.Equal(integration.Order(), Keys(json.GetProperty("integration")));
        Assert.Equal(0, json.GetProperty("torrents").GetArrayLength());
        Assert.Equal(3, json.GetProperty("torrentSettings").GetProperty("maxActive").GetInt32());
        Assert.Equal(typeof(TorrentSettings).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Where(name => name != "missingBlocklist").Order(), Keys(json.GetProperty("torrentSettings")));
        Assert.False(Directory.Exists(Dir("host", "data", "torrent-cache")));
    }

    [Fact]
    public async Task TorrentCommandsRoundTrip()
    {
        var host = await StartOffline();
        var (torrentPath, _, infoHash) = TorrentFixture.Create(Dir("fixture"), ("a.bin", 40000), ("b.bin", 50000));

        var id = await Add(host, torrentPath, Dir("save"), queueOnly: true);
        var torrent = Assert.Single(await Torrents(host));
        Assert.Equal((id, "paused", 90000), (torrent.Id, torrent.Status, torrent.Size));

        var details = await host.CallAsync<TorrentDetails>("torrentDetails", new { id }, Ct);
        Assert.Equal(infoHash, details.InfoHash);
        Assert.Equal(2, details.Files.Count);

        // The action's own parameters reach the engine.
        await host.CallAsync("torrentAction", new { id, action = "priorities", priorities = new[] { "normal", "skip" } }, Ct);
        Assert.Equal(40000, Assert.Single(await Torrents(host)).Size);

        Assert.Equal("Unknown action.", await Error(host, "torrentAction", new { id, action = "nope" }));
        Assert.Equal("Torrent not found.", await Error(host, "torrentAction", new { action = "pause" }));
        Assert.Equal("Torrent not found.", await Error(host, "torrentAction", new { id = 5, action = "pause" }));
        Assert.Equal("Torrent not found.", await Error(host, "torrentDetails", new { }));

        await host.CallAsync("torrentAction", new { id, action = "remove", deleteData = false }, Ct);
        Assert.Empty(await Torrents(host));
    }

    [Fact]
    public async Task DiscardKeepsAConfirmedTorrent()
    {
        var host = await StartOffline();
        var (torrentPath, data, _) = TorrentFixture.Create(Dir("fixture"), ("a.bin", 40000));
        var id = await Add(host, torrentPath, data, queueOnly: true);
        await host.CallAsync("torrentAction", new { id, action = "discard" }, Ct);
        Assert.Equal(id, Assert.Single(await Torrents(host)).Id);
        Assert.True(File.Exists(Path.Combine(data, "a.bin")));
    }

    [Fact]
    public async Task TorrentSettingsUpdatePersists()
    {
        var host = await Start();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Changed += s => { if (s.TorrentSettings?.UploadLimitKbps == 50) changed.TrySetResult(); };

        var updated = await host.CallAsync<TorrentSettings>("torrentSettings", new { uploadLimitKbps = 50 }, Ct);
        Assert.Equal(50, updated.UploadLimitKbps);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await host.DisposeAsync();

        Assert.Equal(updated, (await (await Start()).CallAsync<Snapshot>("snapshot", null, Ct)).TorrentSettings);
    }

    [Fact]
    public async Task CompletedIsRaisedForATorrent()
    {
        var tracker = new TorrentFixture.Tracker();
        _cleanup.Add(tracker);
        var (plain, data, _) = TorrentFixture.Create(Dir("fixture"), ("movie.bin", 300000));
        var torrentPath = TorrentFixture.WithTracker(plain, tracker.Url);
        var seeder = await StartOffline("seeder");
        await seeder.CallAsync("torrentSettings", new { stopRatio = 0 }, Ct);
        await WaitForStatus(seeder, await Add(seeder, torrentPath, data), "seeding");
        await tracker.HasPeer();

        var host = await StartOffline();
        var completed = new TaskCompletionSource<CompletedDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Completed += done => completed.TrySetResult(done);
        var id = await Add(host, torrentPath, Dir("save"));
        var done = await completed.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var torrent = Assert.Single(await Torrents(host));
        Assert.Equal(new CompletedDownload(id, torrent.Name, torrent.Path), done);
        Assert.Equal(300000, new FileInfo(done.Path!).Length);
    }

    [Fact]
    public async Task CompletedBeforeAnyoneListensIsRaisedByUiReady()
    {
        var tracker = new TorrentFixture.Tracker();
        _cleanup.Add(tracker);
        var (plain, data, _) = TorrentFixture.Create(Dir("fixture"), ("movie.bin", 300000));
        var torrentPath = TorrentFixture.WithTracker(plain, tracker.Url);
        var seeder = await StartOffline("seeder");
        await seeder.CallAsync("torrentSettings", new { stopRatio = 0 }, Ct);
        await WaitForStatus(seeder, await Add(seeder, torrentPath, data), "seeding");
        await tracker.HasPeer();

        var host = await StartOffline();
        var id = await Add(host, torrentPath, Dir("save"));
        await WaitForStatus(host, id, "seeding");
        await Task.Delay(500, Ct); // The event follows the status.
        var completed = new List<CompletedDownload>();
        host.Completed += completed.Add;
        await host.CallAsync("uiReady", null, Ct);
        await host.CallAsync("uiReady", null, Ct);
        Assert.Equal(id, Assert.Single(completed).Id);
    }

    [Fact]
    public async Task CorruptTorrentStateDoesNotStopFileDownloads()
    {
        Directory.CreateDirectory(Dir("host", "data"));
        File.WriteAllText(StateFile(), "{not json");
        await using (var host = await Start())
        {
            var errors = new List<SidecarError>();
            host.ErrorReported += errors.Add;
            await host.CallAsync("uiReady", null, Ct);
            await host.CallAsync("uiReady", null, Ct);
            var error = Assert.Single(errors);
            Assert.Equal("Torrents unavailable", error.Title);
            Assert.StartsWith("Could not load torrents: ", error.Message);

            foreach (var method in new[] { "torrentInspect", "torrentAdd", "torrentAction", "torrentDetails", "torrentSettings" })
                Assert.Equal(error.Message, await Error(host, method, new { source = "x", id = "x", action = "pause" }));
            var snapshot = await host.CallAsync("snapshot", null, Ct);
            Assert.Equal(0, snapshot.GetProperty("torrents").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, snapshot.GetProperty("torrentSettings").ValueKind);

            var server = TestServer.Start(async (_, res) =>
            {
                await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = "1024" });
                await res.WriteAsync(new byte[1024]);
            });
            _cleanup.Add(server);
            var completed = new TaskCompletionSource<CompletedDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Completed += done => completed.TrySetResult(done);
            await host.CallAsync("add", new { url = server.Url + "/f.bin", startNow = true }, Ct);
            Assert.Equal(1024, new FileInfo((await completed.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct)).Path!).Length);
        }
        Assert.Equal("{not json", File.ReadAllText(StateFile()));
    }

    [Fact]
    public async Task EveryStartupErrorIsReportedInOrder()
    {
        Directory.CreateDirectory(Dir("host", "data"));
        File.WriteAllText(StateFile(), "{not json");
        var held = new TcpListener(IPAddress.Loopback, 0);
        held.Start();
        try
        {
            var host = await Start(port: ((IPEndPoint)held.LocalEndpoint).Port);
            var errors = new List<SidecarError>();
            host.ErrorReported += errors.Add;
            await host.CallAsync("uiReady", null, Ct);
            Assert.Equal(["Browser connection unavailable", "Torrents unavailable"], errors.Select(e => e.Title));
        }
        finally { held.Stop(); }
    }

    [Fact]
    public async Task ShutdownStopsTorrentsAndSavesState()
    {
        var host = await StartOffline();
        var (torrentPath, data, _) = TorrentFixture.Create(Dir("fixture"), ("a.bin", 100000));
        await WaitForStatus(host, await Add(host, torrentPath, data), "seeding");
        var port = JsonNode.Parse(File.ReadAllText(StateFile()))!["settings"]!["port"]!.GetValue<int>();

        await host.DisposeAsync();

        Assert.Equal("seeding", JsonNode.Parse(File.ReadAllText(StateFile()))!["torrents"]![0]!["status"]!.GetValue<string>());
        // Nothing listens any more.
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        listener.Stop();
    }
}
