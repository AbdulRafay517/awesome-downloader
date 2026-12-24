using System.Text.Json;
using AwesomeDownloader.Core.Backend;
using static AwesomeDownloader.Core.Tests.Backend.TorrentFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

// One collection for every class that runs MonoTorrent: its rate limiter queue is shared by the whole process.
[Collection("TorrentEngine")]
public abstract class TorrentTestBase : IAsyncLifetime
{
    private protected const int MiB = 1024 * 1024;
    private readonly string _root = Directory.CreateTempSubdirectory("ad-torrent-engine-").FullName;
    private protected readonly List<TorrentEngine> _engines = [];

    public ValueTask InitializeAsync() => default;

    public async ValueTask DisposeAsync()
    {
        // An engine left running would disturb the tests that follow.
        List<Exception> failures = [];
        foreach (var engine in _engines)
            try { await engine.DisposeAsync(); }
            catch (Exception e) { failures.Add(e); }
        if (failures.Count > 0) throw new AggregateException(failures);
        Directory.Delete(_root, true);
    }

    private protected string Dir(string name) => Path.Combine(_root, name);

    private protected async Task<TorrentEngine> Start(string name, object? options = null)
    {
        var engine = await StartEngine(Dir(name), options);
        _engines.Add(engine);
        return engine;
    }

    // Keeps seeding whatever it has sent, so a test only stops it on purpose.
    private protected Task<TorrentEngine> StartSeeder(int uploadLimitKbps = 0) => Start("seeder", new { stopRatio = 0, uploadLimitKbps });

    private protected static JsonElement Json(object value) => EngineFixture.Json(value);
    private protected static Task Act(TorrentEngine engine, string id, string action) => engine.ActionAsync(id, action, Json(new { }));
    private protected static TorrentInfo Get(TorrentEngine engine, string id) => engine.Snapshot().Single(t => t.Id == id);
    private protected static TorrentDetails Details(TorrentEngine engine, string id) => engine.DetailsAsync(id).GetAwaiter().GetResult();
    private protected static async Task<string> Message(Func<Task> action) => (await Assert.ThrowsAnyAsync<InvalidOperationException>(action)).Message;

    private protected static void AssertSameFiles(string expected, string actual)
    {
        var files = Directory.GetFiles(expected, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(expected, f)).Order().ToList();
        Assert.Equal(files, Directory.GetFiles(actual, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(actual, f)).Order());
        foreach (var file in files) Assert.Equal(EngineFixture.Digest(Read(Path.Combine(expected, file))), EngineFixture.Digest(Read(Path.Combine(actual, file))));
    }

    private static byte[] Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
