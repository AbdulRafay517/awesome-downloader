using System.Text.Json;
using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class TorrentStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ad-torrents-").FullName;
    private string StatePath => Path.Combine(_dir, "torrents.json");

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task RoundTripsOptionsAndRecords()
    {
        // Every value differs from its default, so a property that is not saved shows up.
        var options = new TorrentOptions
        {
            MaxActive = 5, DownloadLimitKbps = 100, UploadLimitKbps = 50, StopRatio = 2.5, StopMinutes = 90, Port = 50000,
            PortForwarding = false, Dht = false, PeerExchange = false, LocalDiscovery = false, Encryption = "require",
            BlocklistPath = @"C:\lists\block.p2p", HandleLinks = false, OpenDownloadedTorrents = false
        };
        var record = new TorrentRecord
        {
            Id = "t1", InfoHash = new string('a', 40), Name = "Ünïcode name", Magnet = "magnet:?xt=urn:btih:x&dn=y", Directory = @"C:\Downloads",
            Category = "Video", Status = "paused", Sequential = true, ForcedSeed = true, Priorities = ["normal", "skip", "high"],
            AddedTrackers = ["udp://a:1/announce"], RemovedTrackers = ["http://b/announce"], ScheduledAt = "2026-12-24T10:00:00.000Z",
            CreatedAt = "2026-12-23T10:00:00.000Z", CompletedAt = "2026-12-23T11:00:00.000Z", Size = 5_000_000_000, Downloaded = 4_000_000_000,
            Uploaded = 6_000_000_000, SeedingSeconds = 12.5, ActiveSeconds = 99.25, Error = "Disk full"
        };
        await TorrentStore.SaveAsync(StatePath, options, [record]);

        var (saved, torrents) = await TorrentStore.LoadAsync(StatePath);
        Assert.Equivalent(options, saved!.Value.Deserialize<TorrentOptions>(JsonSerializerOptions.Web), strict: true);
        Assert.Equivalent(record, Assert.Single(torrents), strict: true);

        var text = await File.ReadAllTextAsync(StatePath, TestContext.Current.CancellationToken);
        Assert.Contains("\"version\": 1", text);
        Assert.DoesNotContain("pending", text, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(StatePath + ".tmp"));
    }

    [Fact]
    public async Task MissingFileLoadsEmpty()
    {
        var (options, torrents) = await TorrentStore.LoadAsync(StatePath);
        Assert.Null(options);
        Assert.Empty(torrents);
    }

    [Fact]
    public async Task StatusesSurviveALoadUnchanged()
    {
        await TorrentStore.SaveAsync(StatePath, new(), [new() { Id = "1", Status = "downloading" }, new() { Id = "2", Status = "seeding" }]);
        var (_, torrents) = await TorrentStore.LoadAsync(StatePath);
        Assert.Equal(["downloading", "seeding"], torrents.Select(t => t.Status));
    }

    [Fact]
    public async Task PendingRecordsAreNeverSaved()
    {
        await TorrentStore.SaveAsync(StatePath, new(), [new() { Id = "waiting", Pending = true }, new() { Id = "confirmed" }]);
        var (_, torrents) = await TorrentStore.LoadAsync(StatePath);
        Assert.Equal("confirmed", Assert.Single(torrents).Id);
        Assert.DoesNotContain("waiting", await File.ReadAllTextAsync(StatePath, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"torrents\":[{\"size\":\"x\"}]}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"torrents\":{}}")]
    [InlineData("{\"settings\":[]}")]
    public async Task CorruptFileThrowsAndIsLeftAlone(string content)
    {
        await File.WriteAllTextAsync(StatePath, content, TestContext.Current.CancellationToken);
        var before = await File.ReadAllBytesAsync(StatePath, TestContext.Current.CancellationToken);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TorrentStore.LoadAsync(StatePath));
        Assert.StartsWith("Could not load torrents: ", ex.Message);
        Assert.Equal(before, await File.ReadAllBytesAsync(StatePath, TestContext.Current.CancellationToken));
    }

    // The engine validates them, and says what is wrong.
    [Fact]
    public async Task InvalidOptionsAreReturnedAsTheyAre()
    {
        await File.WriteAllTextAsync(StatePath, """{"settings":{"port":1,"encryption":"maybe","other":true}}""", TestContext.Current.CancellationToken);
        var (options, torrents) = await TorrentStore.LoadAsync(StatePath);
        Assert.Equal("""{"port":1,"encryption":"maybe","other":true}""", options!.Value.GetRawText());
        Assert.Empty(torrents);
    }

    [Fact]
    public async Task NullListsAndNullEntriesAreTolerated()
    {
        await File.WriteAllTextAsync(StatePath, "{\"torrents\":[null,{\"id\":\"a\",\"priorities\":null,\"addedTrackers\":null,\"removedTrackers\":null}]}",
            TestContext.Current.CancellationToken);
        var (_, torrents) = await TorrentStore.LoadAsync(StatePath);
        var t = Assert.Single(torrents);
        Assert.Equal(("a", "Other", "queued"), (t.Id, t.Category, t.Status));
        Assert.Empty(t.Priorities.Concat(t.AddedTrackers).Concat(t.RemovedTrackers));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(64)]
    public void MetadataPathIsNamedAfterTheInfoHash(int length)
    {
        var hash = string.Concat(Enumerable.Repeat("aB09", length / 4));
        Assert.Equal(Path.Combine(_dir, "torrent-cache", "store", hash + ".torrent"), TorrentStore.MetadataPath(_dir, hash));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..\\..\\evil")]
    [InlineData("../evil")]
    [InlineData("C:\\evil")]
    [InlineData("abc123:stream")]
    [InlineData("abc123\n")]
    [InlineData("abcdefg")]
    [InlineData("١٢٣")]
    public void MetadataPathRejectsAnythingButHex(string hash) => Assert.Throws<ArgumentException>(() => TorrentStore.MetadataPath(_dir, hash));
}
