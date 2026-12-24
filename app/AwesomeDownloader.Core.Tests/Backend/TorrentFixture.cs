using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeDownloader.Core.Backend;
using MonoTorrent;
using MonoTorrent.BEncoding;

namespace AwesomeDownloader.Core.Tests.Backend;

internal static class TorrentFixture
{
    private static readonly Regex PortRe = new("^/announce.*[?&]port=([0-9]+)");
    public static readonly JsonElement Offline = EngineFixture.Json(new { dht = false, peerExchange = false, localDiscovery = false, portForwarding = false });

    // DataDirectory is the save directory to seed from: the folder itself for one file, its parent for several.
    public static (string TorrentPath, string DataDirectory, string InfoHash) Create(string root, params (string Path, int Bytes)[] files)
    {
        var data = Path.Combine(root, "data");
        var folder = Path.Combine(data, "fixture");
        foreach (var (path, bytes) in files)
        {
            var target = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var content = new byte[bytes];
            new Random(bytes).NextBytes(content);
            File.WriteAllBytes(target, content);
        }
        var torrentPath = Path.Combine(root, "fixture.torrent");
        new TorrentCreator(TorrentType.V1Only) { PieceLength = 32768 }.Create(new TorrentFileSource(folder), torrentPath);
        return (torrentPath, files.Length == 1 ? folder : data, Torrent.Load(torrentPath).InfoHashes.V1OrV2.ToHex().ToLowerInvariant());
    }

    // A complete torrent of zeros that takes seconds to check and no time to make: the file system never writes the zeros.
    public static (string TorrentPath, string DataDirectory) CreateSlowToCheck(string root)
    {
        const int pieceLength = 16384, pieces = 65536;
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        using (var file = File.Create(Path.Combine(data, "zeros.bin"))) file.SetLength((long)pieceLength * pieces);
        var hash = SHA1.HashData(new byte[pieceLength]);
        var torrentPath = Path.Combine(root, "zeros.torrent");
        File.WriteAllBytes(torrentPath, new BEncodedDictionary
        {
            ["info"] = new BEncodedDictionary
            {
                ["length"] = new BEncodedNumber((long)pieceLength * pieces), ["name"] = new BEncodedString("zeros.bin"),
                ["piece length"] = new BEncodedNumber(pieceLength), ["pieces"] = new BEncodedString([.. Enumerable.Repeat(hash, pieces).SelectMany(h => h)])
            }
        }.Encode());
        return (torrentPath, data);
    }

    public static string WithFilePath(string torrentPath, string newRelativePath) => Rewrite(torrentPath, info =>
    {
        if (info.TryGetValue("files", out var files))
            ((BEncodedDictionary)((BEncodedList)files)[0])["path"] = new BEncodedList { new BEncodedString(newRelativePath) };
        else
            info["name"] = new BEncodedString(newRelativePath);
    });

    public static string WithName(string torrentPath, string name) => Rewrite(torrentPath, info => info["name"] = new BEncodedString(name));

    public static string WithPaddingFirst(string torrentPath) => Rewrite(torrentPath, info =>
        ((BEncodedDictionary)((BEncodedList)info["files"])[0])["attr"] = new BEncodedString("p"));

    // Create makes even one file a list of files. In a real single-file torrent the name is that of the file.
    public static string AsSingleFile(string torrentPath, string name) => Rewrite(torrentPath, info =>
    {
        info["length"] = ((BEncodedDictionary)((BEncodedList)info["files"])[0])["length"];
        info["name"] = new BEncodedString(name);
        info.Remove("files");
    });

    public static string AsPrivate(string torrentPath) => Rewrite(torrentPath, info => info["private"] = new BEncodedNumber(1));

    // Several addresses make one group, which MonoTorrent treats as one tracker with stand-ins.
    public static string WithTracker(string torrentPath, params string[] group) => Rewrite(torrentPath, _ => { }, group);

    // Options go in through the state file, so a restart on the same folder keeps them.
    public static async Task<TorrentEngine> StartEngine(string dataDir, object? options = null)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, "torrents.json");
        var (saved, torrents) = await TorrentStore.LoadAsync(path);
        var merged = new TorrentOptions();
        foreach (var patch in new[] { saved, Offline, options is null ? null : EngineFixture.Json(options) })
            if (patch is { } p) merged = TorrentOptions.Validate(merged, p);
        await TorrentStore.SaveAsync(path, merged, torrents);
        return await TorrentEngine.StartAsync(dataDir, TimeSpan.FromMilliseconds(100), IPAddress.Loopback);
    }

    public static async Task<string> Add(TorrentEngine engine, string source, string directory, bool queueOnly = false, string? scheduledAt = null)
    {
        var inspection = await engine.InspectAsync(EngineFixture.Json(new { source }));
        return await engine.AddAsync(EngineFixture.Json(new { token = inspection.Token, directory, queueOnly, scheduledAt }));
    }

    public static async Task<string> Seed(TorrentEngine engine, string torrentPath, string dataDirectory)
    {
        var id = await Add(engine, torrentPath, dataDirectory);
        await WaitFor(engine, id, "seeding");
        return id;
    }

    public static async Task<string> Download(TorrentEngine engine, string torrentPath, string directory, TorrentEngine seeder)
    {
        var id = await Add(engine, torrentPath, directory);
        await Connect(engine, id, seeder);
        return id;
    }

    public static Task Connect(TorrentEngine engine, string id, TorrentEngine seeder) =>
        engine.ConnectPeerAsync(id, new IPEndPoint(IPAddress.Loopback, seeder.ListenPort!.Value));

    public static async Task<TorrentInfo> WaitFor(TorrentEngine engine, string id, string status, double seconds = 30) =>
        await WaitFor(engine, id, t => t.Status == status, status, seconds);

    public static async Task<TorrentInfo> WaitFor(TorrentEngine engine, string id, Func<TorrentInfo, bool> check, string what, double seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var torrent = engine.Snapshot().Single(t => t.Id == id);
            if (check(torrent)) return torrent;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}: {torrent}");
            await Task.Delay(15);
        }
    }

    // A peer cannot be handed to a metadata fetch directly, so magnet tests find the seeder through this. One per torrent.
    // MonoTorrent has a tracker for tests, but it ends the process when a client hangs up on it.
    public sealed class Tracker : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<int, bool> _ports = [];
        private readonly TestServer _server;
        private readonly TaskCompletionSource _answers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        public string Url => _server.Url + "/announce";

        // How many clients have begun to announce.
        public int Started => Volatile.Read(ref _started);

        // A silent tracker takes requests but does not answer before Answer is called.
        public Tracker(bool isSilent = false)
        {
            if (!isSilent) Answer();
            _server = TestServer.Start(Handle);
        }

        public void Answer() => _answers.TrySetResult();

        private async Task Handle(TestRequest request, TestResponse response)
        {
            if (PortRe.Match(request.Path) is not { Success: true } match) return;
            if (request.Path.Contains("event=started")) Interlocked.Increment(ref _started);
            await _answers.Task;
            var port = int.Parse(match.Groups[1].Value);
            byte[] peers = [.. _ports.Keys.Where(p => p != port).SelectMany(p => new byte[] { 127, 0, 0, 1, (byte)(p >> 8), (byte)p })];
            if (request.Path.Contains("event=stopped")) _ports.TryRemove(port, out _);
            else _ports[port] = true;
            var body = new BEncodedDictionary { ["interval"] = new BEncodedNumber(1800), ["peers"] = new BEncodedString(peers) }.Encode();
            try
            {
                await response.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = body.Length.ToString() });
                await response.WriteAsync(body);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }

        public bool IsUsed => !_ports.IsEmpty;

        public Task HasPeer() => EngineFixture.Until(() => IsUsed);

        public string Magnet(string infoHash) => $"magnet:?xt=urn:btih:{infoHash}&dn=From%20the%20link&tr={Uri.EscapeDataString(Url)}";

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }

    private static string Rewrite(string torrentPath, Action<BEncodedDictionary> change, string[]? trackers = null)
    {
        var torrent = BEncodedValue.Decode<BEncodedDictionary>(File.ReadAllBytes(torrentPath));
        change((BEncodedDictionary)torrent["info"]);
        if (trackers is not null) torrent["announce-list"] = new BEncodedList { new BEncodedList(trackers.Select(t => (BEncodedValue)new BEncodedString(t))) };
        var target = Path.Combine(Path.GetDirectoryName(torrentPath)!, Guid.NewGuid().ToString("N") + ".torrent");
        File.WriteAllBytes(target, torrent.Encode());
        return target;
    }
}
