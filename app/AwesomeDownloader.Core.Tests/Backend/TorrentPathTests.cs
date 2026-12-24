using System.Net;
using AwesomeDownloader.Core.Backend;
using MonoTorrent;
using MonoTorrent.Client;
using static AwesomeDownloader.Core.Tests.Backend.TorrentFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

// Torrents may name files in ways that Windows does not allow. MonoTorrent then uses another name on disk.
public sealed class TorrentPathTests : TorrentTestBase
{
    // A null name is a torrent of one file.
    [Theory]
    [InlineData(null, "Star Trek: Picard S01.mkv", "Star Trek_3a_ Picard S01.mkv")]
    [InlineData(null, "1: a?b*c<d>e\"f|g\u0001.mkv", "1_3a_ a_3f_b_2a_c_3c_d_3e_e_22_f_7c_g_1_.mkv")]
    // One file in a list gets no folder, so the torrent's name does not matter.
    [InlineData("Show: 1?", @"Season 01\a:b.mkv", @"Season 01\a_3a_b.mkv", true)]
    [InlineData("Show", "episode?.mkv", @"Show\episode_3f_.mkv")]
    [InlineData("Show", "Episode 1: Pilot.mkv", @"Show\Episode 1_3a_ Pilot.mkv")]
    [InlineData("Show", @"Season 01\C:x.mkv", @"Show\Season 01\C_3a_x.mkv")]
    [InlineData("Show", "ok.txt:stream", @"Show\ok.txt_3a_stream")]
    [InlineData("Show", "sub/a:b.mkv", @"Show\sub_2f_a_3a_b.mkv")]
    [InlineData("Show", "CON:x.mkv", @"Show\CON_3a_x.mkv")]
    [InlineData("Show S01", "episode.mkv", @"Show S01\episode.mkv")]
    [InlineData("Show...", @"Season 1.\episode.mkv", @"Show\Season 1\episode.mkv")]
    // Unlike the other characters, these are replaced in folder names too.
    [InlineData("a|b\u0001", "c|d\u001f\\episode.mkv", @"a7cb1\c7cd1f\episode.mkv")]
    public async Task AcceptedPathsStayInTheSaveFolder(string? name, string path, string onDisk, bool isAlone = false)
    {
        var plain = name is null || isAlone ? Create(Dir("source"), ("a.bin", 1000)) : Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000));
        var torrentPath = name is null ? AsSingleFile(plain.TorrentPath, path) : WithName(WithFilePath(plain.TorrentPath, path), name);
        Assert.Equal(path, TorrentSource.Parse(torrentPath) is { Metadata: { } m } ? TorrentSource.Files(m)[0].Path : null);

        using var engine = new ClientEngine(new EngineSettingsBuilder
        {
            CacheDirectory = Dir("cache"), DhtEndPoint = null, AllowLocalPeerDiscovery = false, AllowPortForwarding = false, AutoSaveLoadFastResume = false,
            ListenEndPoints = new() { ["ipv4"] = new(IPAddress.Loopback, 0) }
        }.ToSettings());
        var manager = await engine.AddAsync(Torrent.Load(torrentPath), Dir("saved"));
        string[] actual = [.. manager.Files.Select(f => Path.GetFullPath(f.FullPath))];
        Assert.Equal(Path.GetFullPath(Path.Combine(Dir("saved"), onDisk)), actual[0]);
        Assert.All(manager.Files, f =>
        {
            Assert.StartsWith(Dir("saved") + Path.DirectorySeparatorChar, f.FullPath);
            Assert.Equal(-1, f.FullPath.IndexOf(':', 2));
            Assert.Equal(-1, f.FullPath.AsSpan().IndexOfAny("?*<>\"|"));
        });
        Assert.Equal(actual, TorrentEngine.DataFiles(File.ReadAllBytes(torrentPath), Dir("saved")));
    }

    [Theory]
    [InlineData(null, "Star Trek: Picard S01.mkv", "Star Trek_3a_ Picard S01.mkv")]
    [InlineData("Show", "Episode 1: Pilot?.mkv", "Episode 1_3a_ Pilot_3f_.mkv")]
    // Windows drops the last dot of a name.
    [InlineData("Mr. & Mrs.", "Episode 1.mkv", "Episode 1.mkv")]
    public async Task ATorrentWithAnotherNameOnDiskIsDownloadedMovedAndDeleted(string? folderName, string name, string onDisk)
    {
        var isSingle = folderName is null;
        var (plain, data, _) = isSingle ? Create(Dir("source"), ("a.bin", 300000)) : Create(Dir("source"), ("a.bin", 300000), ("b.bin", 70001));
        var torrent = isSingle ? AsSingleFile(plain, name) : WithName(WithFilePath(plain, name), folderName!);
        File.Move(Path.Combine(Dir("source"), "data", "fixture", "a.bin"), Path.Combine(Dir("source"), "data", "fixture", onDisk));
        if (!isSingle) Directory.Move(Path.Combine(data, "fixture"), Path.Combine(data, folderName!.TrimEnd('.')));
        var seeder = await StartSeeder();
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader", new { stopRatio = 0 });
        var id = await Download(engine, torrent, Dir("saved"), seeder);
        await WaitFor(engine, id, "seeding");

        void AssertIsIn(string directory)
        {
            AssertSameFiles(data, directory);
            var folder = isSingle ? directory : Path.Combine(directory, folderName!.TrimEnd('.'));
            Assert.Equal(300000, new FileInfo(Path.Combine(folder, onDisk)).Length);
            Assert.Equal(isSingle ? Path.Combine(folder, onDisk) : folder, Get(engine, id).Path);
            // The details show the name as the torrent has it.
            Assert.Equal((name, 300000L), Details(engine, id).Files.Select(f => (f.Path, f.Downloaded)).First());
        }
        AssertIsIn(Dir("saved"));

        await Act(engine, id, "pause");
        await engine.ActionAsync(id, "move", Json(new { directory = Dir("new") }));
        AssertIsIn(Dir("new"));
        Assert.Empty(Directory.GetFileSystemEntries(Dir("saved")));

        var extra = Path.Combine(Dir("new"), "mine.txt");
        await File.WriteAllTextAsync(extra, "keep", TestContext.Current.CancellationToken);
        await engine.ActionAsync(id, "remove", Json(new { deleteData = true }));
        Assert.Equal([extra], Directory.GetFileSystemEntries(Dir("new"), "*", SearchOption.AllDirectories));
    }
}
