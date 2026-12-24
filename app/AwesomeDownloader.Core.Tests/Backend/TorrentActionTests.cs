using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AwesomeDownloader.Core.Backend;
using MonoTorrent.Client;
using static AwesomeDownloader.Core.Tests.Backend.TorrentFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class TorrentActionTests : TorrentTestBase
{
    private static Task Act(TorrentEngine engine, string id, string action, object parameters) => engine.ActionAsync(id, action, Json(parameters));

    private static async Task<string> AddWith(TorrentEngine engine, string torrent, string directory, Func<string, string> priority, bool queueOnly = false)
    {
        var inspection = await engine.InspectAsync(Json(new { source = torrent }));
        return await engine.AddAsync(Json(new { token = inspection.Token, directory, queueOnly, priorities = inspection.Files.Select(f => priority(f.Path)).ToArray() }));
    }

    private static ConcurrentQueue<TorrentInfo> History(TorrentEngine engine, string id)
    {
        var history = new ConcurrentQueue<TorrentInfo>();
        engine.Changed += () => { if (engine.Snapshot().FirstOrDefault(t => t.Id == id) is { } t) history.Enqueue(t); };
        return history;
    }

    private string[] StateFilesOf(string engine, string hash) =>
        [.. Directory.GetFiles(Dir(engine), "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f).Contains(hash, StringComparison.OrdinalIgnoreCase))];

    private string ResumeFile(string engine, string hash) => Path.Combine(Dir(engine), "torrent-cache", "fastresume", hash.ToUpperInvariant() + ".fresume");

    // The rate limit of a MonoTorrent engine only works from its second tick on; it reports each one.
    private static async Task LimitsApply(TorrentEngine engine, string id)
    {
        var ticks = 0;
        engine.ManagerOf(id)!.Engine!.StatsUpdate += (_, _) => Interlocked.Increment(ref ticks);
        await EngineFixture.Until(() => Volatile.Read(ref ticks) >= 3);
    }

    private static async Task<long> ProgressAfter3Seconds(TorrentEngine engine, string id)
    {
        await Task.Delay(3000, TestContext.Current.CancellationToken);
        return Get(engine, id).Downloaded;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoveKeepsOrDeletesData(bool deleteData)
    {
        var (torrent, data, hash) = Create(Dir("source"), ("a.bin", 50000), (@"sub\deep\b.bin", 60000));
        await File.WriteAllTextAsync(Path.Combine(data, "neighbour.txt"), "keep", TestContext.Current.CancellationToken);
        var engine = await Start("engine");
        var id = await Seed(engine, torrent, data);
        // A stop writes the fast-resume data.
        await Act(engine, id, "pause");
        await Act(engine, id, "resume");
        await WaitFor(engine, id, "seeding");
        Assert.NotEmpty(StateFilesOf("engine", hash));

        await Act(engine, id, "remove", new { deleteData });
        Assert.Empty(engine.Snapshot());
        Assert.Empty(StateFilesOf("engine", hash));
        Assert.Equal(!deleteData, File.Exists(Path.Combine(data, "fixture", "sub", "deep", "b.bin")));
        Assert.Equal(!deleteData, Directory.Exists(Path.Combine(data, "fixture")));
        Assert.True(File.Exists(Path.Combine(data, "neighbour.txt")));
        Assert.Equal("Torrent not found.", await Message(() => Act(engine, id, "remove")));

        await engine.DisposeAsync();
        Assert.Empty((await Start("engine")).Snapshot());
    }

    [Fact]
    public async Task RemoveDeletesNothingButTheTorrentsOwnFiles()
    {
        // Neither has run since the engine started, so there is no MonoTorrent torrent to ask for the files.
        var engine = await Start("engine");
        var (single, folder, _) = Create(Dir("1"), ("a.bin", 1000));
        await Act(engine, await Add(engine, single, folder, queueOnly: true), "remove", new { deleteData = true });
        Assert.Empty(Directory.GetFileSystemEntries(folder));

        var (several, data, _) = Create(Dir("2"), ("a.bin", 1000), (@"sub\b.bin", 2000));
        var extra = Path.Combine(data, "fixture", "sub", "subtitles.srt");
        await File.WriteAllTextAsync(extra, "mine", TestContext.Current.CancellationToken);
        await Act(engine, await Add(engine, several, data, queueOnly: true), "remove", new { deleteData = true });
        Assert.Equal([extra], Directory.GetFiles(data, "*", SearchOption.AllDirectories));
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task RemoveWithDataNeedsTheSaveFolder()
    {
        var (torrent, data, hash) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000));
        var engine = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(engine, torrent, data);
        await Act(engine, id, "pause");
        Directory.Move(data, data + "-away");
        var state = StateFilesOf("engine", hash);
        Assert.Equal("The save folder is not available. Connect the drive, or delete the torrent without its files.",
            await Message(() => Act(engine, id, "remove", new { deleteData = true })));
        Assert.Equal(("completed", data), (Get(engine, id).Status, Get(engine, id).Directory));
        Assert.Equal(state, StateFilesOf("engine", hash));

        await Act(engine, id, "remove", new { deleteData = false });
        Assert.Empty(engine.Snapshot());
        Assert.Equal(2, Directory.GetFiles(data + "-away", "*", SearchOption.AllDirectories).Length);

        // Never started, and its folder was never made.
        await Act(engine, await Add(engine, torrent, Dir("never"), queueOnly: true), "remove", new { deleteData = true });
        Assert.Empty(engine.Snapshot());
        Assert.False(Directory.Exists(Dir("never")));

        // Never started, so there is a folder but no file.
        Directory.CreateDirectory(Dir("saved"));
        await Act(engine, await Add(engine, torrent, Dir("saved"), queueOnly: true), "remove", new { deleteData = true });
        Assert.Empty(engine.Snapshot());
        Assert.True(Directory.Exists(Dir("saved")));
    }

    [Fact]
    public async Task RemoveWithDataNeedsTheFileList()
    {
        var (torrent, data, hash) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000));
        var engine = await Start("engine");
        var id = await Add(engine, torrent, data, queueOnly: true);
        File.Delete(TorrentStore.MetadataPath(Dir("engine"), hash));
        Assert.Equal("This torrent's file list is gone, so it can only be deleted without its files.",
            await Message(() => Act(engine, id, "remove", new { deleteData = true })));
        await Act(engine, id, "remove", new { deleteData = false });
        Assert.Empty(engine.Snapshot());
        Assert.Equal(2, Directory.GetFiles(data, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task RemoveReportsFilesItCouldNotDelete()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000));
        var engine = await Start("engine");
        var id = await Add(engine, torrent, data, queueOnly: true);
        using (File.Open(Path.Combine(data, "fixture", "a.bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.StartsWith("The torrent was removed, but some of its files could not be deleted: ", await Message(() => Act(engine, id, "remove", new { deleteData = true })));
        Assert.Empty(engine.Snapshot());
        Assert.Equal(["a.bin"], Directory.GetFiles(Path.Combine(data, "fixture")).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("discard")]
    public async Task EndingAPendingInspectionLeavesNothingBehind(string action)
    {
        var (torrent, data, hash) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 1000));
        var engine = await Start("engine");
        await using var tracker = new Tracker(isSilent: true);
        var source = tracker.Magnet(hash);
        foreach (var address in new[] { torrent, source })
        {
            var token = (await engine.InspectAsync(Json(new { source = address }))).Token;
            if (address == source) await EngineFixture.Until(() => tracker.Started == 1);
            await Act(engine, token, action, new { deleteData = true });
            Assert.Equal("This torrent is no longer available.", await Message(() => engine.InspectAsync(Json(new { token }))));
        }
        Assert.Empty(engine.Snapshot());
        Assert.Empty(StateFilesOf("engine", hash));
        Assert.Equal(2, Directory.GetFiles(data, "*", SearchOption.AllDirectories).Length);

        // MonoTorrent holds on to the cancelled link until its tracker answers. Looking at it again must wait, not fail.
        var again = (await engine.InspectAsync(Json(new { source }))).Token;
        Assert.False((await engine.InspectAsync(Json(new { token = again }))).Ready);
        tracker.Answer();
        await EngineFixture.Until(() => tracker.Started == 2);
        Assert.False((await engine.InspectAsync(Json(new { token = again }))).Ready);

        // The same goes for adding the torrent from a file instead.
        await Act(engine, again, action);
        var id = await Add(engine, torrent, data);
        Assert.Null(Get(engine, id).Error);
        await WaitFor(engine, id, "seeding", 60);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardLeavesAConfirmedTorrentAlone(bool isRunning)
    {
        (string, int)[] files = [("a.bin", 50000), (@"sub\b.bin", 60000)];
        var (torrent, data, hash) = Create(Dir("source"), files);
        var expected = Create(Dir("copy"), files).DataDirectory;
        var engine = await Start("engine", new { stopRatio = 0 });
        var id = isRunning ? await Seed(engine, torrent, data) : await Add(engine, torrent, data, queueOnly: true);
        var state = StateFilesOf("engine", hash);

        await Act(engine, id, "discard", new { deleteData = true });
        Assert.Equal((isRunning ? "seeding" : "paused", data), (Get(engine, id).Status, Get(engine, id).Directory));
        Assert.Equal(isRunning ? TorrentState.Seeding : null, engine.ManagerOf(id)?.State);
        Assert.Equal(state, StateFilesOf("engine", hash));
        AssertSameFiles(expected, data);
        await engine.DisposeAsync();
        Assert.Equal(id, Assert.Single((await Start("engine")).Snapshot()).Id);
    }

    [Fact]
    public async Task DiscardOfWhatIsAlreadyGoneDoesNothing()
    {
        const string gone = "This torrent is no longer available.";
        var list = Dir("list.p2p");
        await File.WriteAllTextAsync(list, "", TestContext.Current.CancellationToken);
        var engine = await Start("engine", new { blocklistPath = list });
        await Act(engine, "nope", "discard");

        var token = (await engine.InspectAsync(Json(new { source = Create(Dir("source"), ("a.bin", 1000)).TorrentPath }))).Token;
        await Act(engine, token, "discard");
        await Act(engine, token, "discard");

        // Without its blocklist MonoTorrent does not start, which fails the inspection of a link.
        File.Delete(list);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Changed += () => failed.TrySetResult();
        token = (await engine.InspectAsync(Json(new { source = $"magnet:?xt=urn:btih:{new string('1', 40)}" }))).Token;
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await Act(engine, token, "discard");
        Assert.Equal(gone, await Message(() => engine.InspectAsync(Json(new { token }))));
        Assert.Empty(engine.Snapshot());
    }

    [Fact]
    public async Task SkippedFilesAreNotDownloaded()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", MiB), ("b.bin", 2 * MiB));
        var seeder = await StartSeeder();
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader");
        var id = await AddWith(engine, torrent, Dir("saved"), path => path == "a.bin" ? "normal" : "skip");
        await Connect(engine, id, seeder);
        var done = await WaitFor(engine, id, "seeding");
        Assert.Equal((MiB, MiB), (done.Size, done.Downloaded));
        var skipped = new FileInfo(Path.Combine(Dir("saved"), "fixture", "b.bin"));
        Assert.True(!skipped.Exists || skipped.Length == 0);
    }

    [Fact]
    public async Task PrioritiesChangeWhileRunning()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", MiB), ("b.bin", 6 * MiB));
        var seeder = await StartSeeder(uploadLimitKbps: 4096);
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader", new { stopRatio = 0 });
        var completed = 0;
        engine.Completed += _ => Interlocked.Increment(ref completed);
        var id = await AddWith(engine, torrent, Dir("saved"), path => path == "a.bin" ? "normal" : "skip");
        await Connect(engine, id, seeder);
        await WaitFor(engine, id, "seeding");
        await EngineFixture.Until(() => completed == 1);

        var history = History(engine, id);
        await Act(engine, id, "priorities", new { priorities = new[] { "normal", "normal" } });
        Assert.Equal(7 * MiB, Get(engine, id).Size);
        var running = await WaitFor(engine, id, "downloading");
        Assert.Null(running.CompletedAt);
        await WaitFor(engine, id, "seeding");
        AssertSameFiles(data, Dir("saved"));
        await EngineFixture.Until(() => completed == 2);
        // Never shown as finished between the change and the real end.
        Assert.DoesNotContain(history.TakeWhile(t => t.Status != "downloading"), t => t.Size == 7 * MiB && t.Downloaded == t.Size);
    }

    [Fact]
    public async Task PrioritiesOfAStoppedTorrentAreKept()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", MiB), ("b.bin", 2 * MiB), ("empty.txt", 0));
        var first = await Start("engine");
        var id = await Seed(first, torrent, data);
        await Act(first, id, "pause");
        await first.DisposeAsync();
        File.Delete(Path.Combine(data, "fixture", "b.bin"));

        // Nothing runs, so what is on disk comes from the fast-resume data.
        var second = await Start("engine");
        var order = Details(second, id).Files.Select(f => f.Path).ToArray();
        await Act(second, id, "priorities", new { priorities = order.Select(p => p == "a.bin" ? "high" : "skip") });
        var stopped = Get(second, id);
        Assert.Equal(("completed", MiB, MiB), (stopped.Status, stopped.Size, stopped.Downloaded));
        Assert.Equal(["high", "skip", "skip"], Details(second, id).Files.OrderBy(f => f.Path).Select(f => f.Priority));
        Assert.False(second.IsRunning);
    }

    [Fact]
    public async Task SkippingTheRestOfAPausedTorrentCompletesIt()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", MiB), ("b.bin", 2 * MiB));
        File.Delete(Path.Combine(data, "fixture", "b.bin"));
        var engine = await Start("engine");
        var id = await Add(engine, torrent, data);
        await WaitFor(engine, id, t => t is { Status: "downloading", Downloaded: MiB }, "the check to end");
        await Act(engine, id, "pause");
        Assert.Null(Get(engine, id).CompletedAt);
        await Act(engine, id, "priorities", new { priorities = Details(engine, id).Files.Select(f => f.Path == "a.bin" ? "normal" : "skip") });
        Assert.Equal("completed", Get(engine, id).Status);
        Assert.NotNull(Get(engine, id).CompletedAt);
    }

    [Fact]
    public async Task PrioritiesOfTheWrongLengthAreRejected()
    {
        var engine = await Start("engine");
        var id = await Add(engine, Create(Dir("source"), ("a.bin", 1000), ("b.bin", 1000)).TorrentPath, Dir("saved"), queueOnly: true);
        foreach (var bad in new object[] { new { priorities = new[] { "normal" } }, new { priorities = new[] { "normal", "low" } }, new { priorities = "skip" }, new { } })
            Assert.Equal("Invalid priorities.", await Message(() => Act(engine, id, "priorities", bad)));
        Assert.Equal(2000, Get(engine, id).Size);
    }

    [Fact]
    public async Task PrioritiesMustKeepAFile()
    {
        var engine = await Start("engine");
        var id = await Add(engine, Create(Dir("source"), ("a.bin", 1000), ("b.bin", 1000)).TorrentPath, Dir("saved"), queueOnly: true);
        await Act(engine, id, "priorities", new { priorities = new[] { "high", "skip" } });
        Assert.Equal("Choose at least one file.", await Message(() => Act(engine, id, "priorities", new { priorities = new[] { "skip", "skip" } })));
        Assert.Equal((1000L, "paused"), (Get(engine, id).Size, Get(engine, id).Status));
        Assert.Equal(["high", "skip"], Details(engine, id).Files.Select(f => f.Priority));
    }

    [Fact]
    public async Task SequentialCanBeToggled()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 24 * MiB));
        var seeder = await StartSeeder(uploadLimitKbps: 2048);
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader");
        var id = await Download(engine, torrent, Dir("saved"), seeder);
        await WaitFor(engine, id, t => t.Downloaded > MiB, "some progress");

        // The share of pieces that arrive in ascending order; about half do when they are picked at random.
        async Task<double> Ascending()
        {
            var pieces = new ConcurrentQueue<int>();
            void Note(object? sender, PieceHashedEventArgs e) => pieces.Enqueue(e.PieceIndex);
            var manager = engine.ManagerOf(id)!;
            manager.PieceHashed += Note;
            await EngineFixture.Until(() => pieces.Count >= 50, 30000);
            manager.PieceHashed -= Note;
            var order = pieces.ToArray();
            return order.Zip(order.Skip(1)).Average(p => p.First < p.Second ? 1.0 : 0);
        }

        await Act(engine, id, "sequential", new { enabled = true });
        Assert.True(Get(engine, id).Sequential);
        Assert.InRange(await Ascending(), 0.85, 1);
        await Act(engine, id, "sequential", new { enabled = false });
        Assert.False(Get(engine, id).Sequential);
        Assert.InRange(await Ascending(), 0, 0.8);

        await Act(engine, id, "sequential", new { enabled = true });
        await engine.DisposeAsync();
        Assert.True(Get(await Start("downloader"), id).Sequential);
    }

    [Fact]
    public async Task RecheckFindsCorruption()
    {
        var (torrent, data, hash) = Create(Dir("source"), ("a.bin", 8 * MiB));
        var seeder = await StartSeeder();
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader", new { stopRatio = 0 });
        var id = await Download(engine, torrent, Dir("saved"), seeder);
        await WaitFor(engine, id, "seeding");
        // A stop writes the fast-resume data.
        await Act(engine, id, "pause");
        await Act(engine, id, "resume");
        await WaitFor(engine, id, "seeding");

        using (var file = new FileStream(Path.Combine(Dir("saved"), "a.bin"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            file.Position = 3 * MiB;
            file.Write(RandomNumberGenerator.GetBytes(MiB));
        }
        var history = History(engine, id);
        // A restart in the middle of the check would trust old data.
        var isTrusted = false;
        engine.Changed += () => isTrusted |= Get(engine, id).Status == "checking" && File.Exists(ResumeFile("downloader", hash));
        await Act(engine, id, "recheck");
        var damaged = await WaitFor(engine, id, "downloading");
        Assert.InRange(damaged.Downloaded, 6 * MiB, 7 * MiB);
        Assert.Contains(history, t => t.Status == "checking");
        Assert.False(isTrusted);

        await Connect(engine, id, seeder);
        await WaitFor(engine, id, "seeding");
        AssertSameFiles(data, Dir("saved"));
    }

    [Fact]
    public async Task MoveRelocatesDataAndCarriesOn()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", MiB), (@"sub\b.bin", 70001), ("empty.txt", 0));
        var expected = data + "-copy";
        foreach (var file in Directory.GetFiles(data, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(expected, Path.GetRelativePath(data, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
        var engine = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(engine, torrent, data);
        var history = History(engine, id);

        await Act(engine, id, "move", new { directory = Dir("new") });
        await EngineFixture.Until(() => engine.ManagerOf(id)?.State == TorrentState.Seeding);
        var moved = Get(engine, id);
        Assert.Equal(("seeding", Dir("new"), Path.Combine(Dir("new"), "fixture")), (moved.Status, moved.Directory, moved.Path));
        AssertSameFiles(expected, Dir("new"));
        Assert.Empty(Directory.GetFileSystemEntries(data));
        Assert.DoesNotContain(history, t => t.Status == "checking");

        // A stopped torrent stays stopped, and moves without starting MonoTorrent.
        await Act(engine, id, "pause");
        await engine.DisposeAsync();
        engine = await Start("engine");
        await Act(engine, id, "move", new { directory = data });
        Assert.Equal(("completed", data), (Get(engine, id).Status, Get(engine, id).Directory));
        Assert.False(engine.IsRunning);
        AssertSameFiles(expected, data);
        await Act(engine, id, "resume");
        Assert.Equal(moved.Size, (await WaitFor(engine, id, "seeding")).Downloaded);
    }

    [Fact]
    public async Task MoveToARelativePathIsRejected()
    {
        var engine = await Start("engine");
        var id = await Add(engine, Create(Dir("source"), ("a.bin", 1000)).TorrentPath, Dir("saved"), queueOnly: true);
        Assert.Equal("Choose an absolute folder.", await Message(() => Act(engine, id, "move", new { directory = "relative" })));
        Assert.Equal("Choose an absolute folder.", await Message(() => Act(engine, id, "move")));
        Assert.Equal(Dir("saved"), Get(engine, id).Directory);
    }

    [Fact]
    public async Task MoveNeverOverwritesAFile()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000));
        var engine = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(engine, torrent, data);
        var existing = Path.Combine(Dir("new"), "fixture", "b.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        await File.WriteAllTextAsync(existing, "mine", TestContext.Current.CancellationToken);
        Assert.Equal($"There is already a file at {existing}.", await Message(() => Act(engine, id, "move", new { directory = Dir("new") })));
        Assert.Equal("mine", await File.ReadAllTextAsync(existing, TestContext.Current.CancellationToken));
        Assert.Equal(("seeding", data), (Get(engine, id).Status, Get(engine, id).Directory));
        Assert.Equal(TorrentState.Seeding, engine.ManagerOf(id)!.State);
    }

    [Fact]
    public async Task FailedMovePutsTheFilesBack()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000), ("c.bin", 3000));
        var engine = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(engine, torrent, data);
        using (File.Open(Path.Combine(data, "fixture", "b.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            await Act(engine, id, "move", new { directory = Dir("new") });
            var failed = Get(engine, id);
            Assert.Equal(("error", data), (failed.Status, failed.Directory));
            Assert.StartsWith("The files could not be moved: ", failed.Error);
        }
        Assert.Equal(["a.bin", "b.bin", "c.bin"], Directory.GetFiles(Path.Combine(data, "fixture")).Select(Path.GetFileName).Order());
        Assert.Empty(Directory.GetFiles(Dir("new"), "*", SearchOption.AllDirectories));
        await Act(engine, id, "resume");
        Assert.Equal(6000, (await WaitFor(engine, id, "seeding")).Downloaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveThatFailsHalfwayThroughAFileBringsThatFileBack(bool isFile)
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000), ("c.bin", 3000));
        var engine = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(engine, torrent, data);
        // Something takes the name while the file is on its way, so that it cannot get its real name in the new folder.
        var obstacle = Path.Combine(Dir("new"), "fixture", "b.bin");
        engine.MovingFile = async source =>
        {
            if (source != Path.Combine(data, "fixture", "b.bin")) return;
            if (isFile) await File.WriteAllTextAsync(obstacle, "mine");
            else Directory.CreateDirectory(obstacle);
        };
        await Act(engine, id, "move", new { directory = Dir("new") });
        var failed = Get(engine, id);
        Assert.Equal(("error", data), (failed.Status, failed.Directory));
        Assert.StartsWith("The files could not be moved: ", failed.Error);
        Assert.Equal(["a.bin", "b.bin", "c.bin"], Directory.GetFiles(Path.Combine(data, "fixture")).Select(Path.GetFileName).Order());
        Assert.Equal(isFile ? [obstacle] : [], Directory.GetFiles(Dir("new"), "*", SearchOption.AllDirectories));
        if (isFile) Assert.Equal("mine", await File.ReadAllTextAsync(obstacle, TestContext.Current.CancellationToken));
        await Act(engine, id, "resume");
        Assert.Equal(6000, (await WaitFor(engine, id, "seeding")).Downloaded);
    }

    [Fact]
    public async Task MoveThatCannotBeUndoneSaysWhereTheFilesAre()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000));
        var engine = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(engine, torrent, data);
        // "a" has moved when "b" turns out to be in use, and by then "a" is too.
        List<FileStream> held = [];
        engine.MovingFile = source =>
        {
            if (source == Path.Combine(data, "fixture", "b.bin"))
                held.AddRange(new[] { source, Path.Combine(Dir("new"), "fixture", "a.bin") }.Select(f => File.Open(f, FileMode.Open, FileAccess.Read, FileShare.Read)));
            return Task.CompletedTask;
        };
        var expected = $"The files could not be moved, and some could not be put back. They are in {data} and {Dir("new")}. ";
        try
        {
            Assert.StartsWith(expected, await Message(() => Act(engine, id, "move", new { directory = Dir("new") })));
            Assert.Equal("error", Get(engine, id).Status);
            Assert.StartsWith(expected, Get(engine, id).Error);
        }
        finally { held.ForEach(f => f.Dispose()); }
        await Act(engine, id, "resume");
        Assert.Equal((data, 3000L), (Get(engine, id).Directory, (await WaitFor(engine, id, "seeding")).Downloaded));
    }

    [Fact]
    public async Task MoveSucceedsWhenTheStateCannotBeSavedYet()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000));
        var engine = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(engine, torrent, data);
        var state = Path.Combine(Dir("engine"), "torrents.json");
        FileStream? held = null;
        var moves = 0;
        engine.MovingFile = async _ =>
        {
            moves++;
            // A tick may be replacing the file right now.
            while (held is null)
                try { held = File.Open(state, FileMode.Open, FileAccess.Read, FileShare.None); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(15); }
        };
        try
        {
            await Act(engine, id, "move", new { directory = Dir("new") });
            var moved = Get(engine, id);
            Assert.Equal((Dir("new"), null, 2), (moved.Directory, moved.Error, moves));
            Assert.NotEqual("error", moved.Status);
            Assert.Equal(["a.bin", "b.bin"], Directory.GetFiles(Path.Combine(Dir("new"), "fixture")).Select(Path.GetFileName).Order());
            Assert.Empty(Directory.GetFileSystemEntries(data));
        }
        finally { held?.Dispose(); }
        await WaitFor(engine, id, "seeding");
        await engine.DisposeAsync();
        var record = Assert.Single((await TorrentStore.LoadAsync(state)).Torrents);
        Assert.Equal((Dir("new"), null), (record.Directory, record.MovingTo));
    }

    [Fact]
    public async Task InterruptedMoveIsFinishedAtTheNextStart()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000), ("c.bin", 3000));
        var first = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(first, torrent, data);
        await Act(first, id, "pause");
        await first.DisposeAsync();

        // As if the app was killed: "a" has moved, "b" was half copied to the other drive, "c" is still to come.
        string Old(string name) => Path.Combine(data, "fixture", name);
        string New(string name) => Path.Combine(Dir("new"), "fixture", name);
        Directory.CreateDirectory(Path.GetDirectoryName(New("a.bin"))!);
        File.Move(Old("a.bin"), New("a.bin"));
        await File.WriteAllTextAsync(New("b.bin") + ".moving", "half", TestContext.Current.CancellationToken);
        var state = Path.Combine(Dir("engine"), "torrents.json");
        var (_, records) = await TorrentStore.LoadAsync(state);
        records[0].MovingTo = Dir("new");
        await TorrentStore.SaveAsync(state, first.Options, records);

        var second = await Start("engine");
        await WaitFor(second, id, t => t.Directory == Dir("new"), "the move to end");
        Assert.Equal(["a.bin", "b.bin", "c.bin"], Directory.GetFiles(Path.Combine(Dir("new"), "fixture")).Select(Path.GetFileName).Order());
        Assert.False(Directory.Exists(Path.Combine(data, "fixture")));
        Assert.False(second.IsRunning);
        await Act(second, id, "resume");
        Assert.Equal(6000, (await WaitFor(second, id, "seeding")).Downloaded);
    }

    [Fact]
    public async Task InterruptedUndoLeavesAFileInItsWayAlone()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000));
        var first = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(first, torrent, data);
        await Act(first, id, "pause");
        await first.DisposeAsync();

        // As if the app was killed while it put the files back: the record points the other way and someone's file has our name.
        var obstacle = Path.Combine(Dir("new"), "fixture", "b.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(obstacle)!);
        await File.WriteAllTextAsync(obstacle, "mine", TestContext.Current.CancellationToken);
        var state = Path.Combine(Dir("engine"), "torrents.json");
        var (_, records) = await TorrentStore.LoadAsync(state);
        (records[0].Directory, records[0].MovingTo) = (Dir("new"), data);
        await TorrentStore.SaveAsync(state, first.Options, records);

        var second = await Start("engine");
        var failed = await WaitFor(second, id, "error");
        Assert.Equal($"There is already a file at {Path.Combine(data, "fixture", "b.bin")}.", failed.Error);
        Assert.Equal("mine", await File.ReadAllTextAsync(obstacle, TestContext.Current.CancellationToken));
        Assert.Equal(["a.bin", "b.bin"], Directory.GetFiles(Path.Combine(data, "fixture")).Select(Path.GetFileName).Order());
    }

    [Theory]
    [InlineData("move")]
    [InlineData("resume")]
    public async Task MoveCutShortByClosingIsFinishedAtTheNextStart(string action)
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 2000), ("c.bin", 3000));
        var (other, otherData, _) = Create(Dir("other"), ("other.bin", 1000));
        var engine = await Start("engine", new { stopRatio = 0 });
        // Keeps the MonoTorrent engine there, so that nothing but the unfinished move can hold the torrent back.
        var otherId = await Seed(engine, other, otherData);
        var id = await Seed(engine, torrent, data);
        await Act(engine, id, "pause");
        await engine.DisposeAsync();

        var state = Path.Combine(Dir("engine"), "torrents.json");
        async Task<TorrentRecord> Saved() => (await TorrentStore.LoadAsync(state)).Torrents.Single(r => r.Id == id);
        string[] Names(string directory) => [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)!).Order()];
        var (_, records) = await TorrentStore.LoadAsync(state);
        records.Single(r => r.Id == id).MovingTo = Dir("new");
        await TorrentStore.SaveAsync(state, engine.Options, records);

        // The start takes the move up again but gets no further than "a".
        using (File.Open(Path.Combine(data, "fixture", "b.bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            engine = await Start("engine");
            await WaitFor(engine, id, "error");
        }
        await WaitFor(engine, otherId, "seeding");
        Assert.Equal(["a.bin"], Names(Dir("new")).Where(n => !n.EndsWith(".moving")));

        // The next attempt moves "b". The app closes before "c".
        engine.MovingFile = async source =>
        {
            if (Path.GetFileName(source) != "c.bin") return;
            _ = engine.DisposeAsync().AsTask();
            // Refused once the engine is closing.
            while (await Record.ExceptionAsync(() => engine.UpdateOptionsAsync(Json(new { }))) is not ObjectDisposedException) await Task.Delay(15);
        };
        var failure = await Record.ExceptionAsync(() => Act(engine, id, action, new { directory = Dir("elsewhere") }));
        await engine.DisposeAsync();
        var saved = await Saved();
        Assert.Equal("new", Path.GetFileName(saved.MovingTo));
        Assert.Equal(data, saved.Directory);
        Assert.Equal(["a.bin", "b.bin"], Names(Dir("new")));
        Assert.Equal(["c.bin"], Names(data));
        Assert.Null(engine.ManagerOf(id));
        // The caller of a move learns that it did not happen.
        if (action == "move") Assert.IsType<OperationCanceledException>(failure);
        else Assert.Null(failure);

        engine = await Start("engine");
        await WaitFor(engine, id, t => t.Directory == Dir("new"), "the move to end");
        Assert.Equal(["a.bin", "b.bin", "c.bin"], Names(Dir("new")));
        Assert.False(Directory.Exists(Path.Combine(data, "fixture")));
        Assert.False(Directory.Exists(Dir("elsewhere")));
        await Act(engine, id, "resume");
        Assert.Equal(6000, (await WaitFor(engine, id, "seeding")).Downloaded);
        Assert.Null((await Saved()).MovingTo);
    }

    [Fact]
    public async Task TrackersCanBeAddedEditedAndRemoved()
    {
        const string first = "http://127.0.0.1:1/announce", second = "http://127.0.0.1:2/announce";
        await using var own = new Tracker();
        var torrent = WithTracker(Create(Dir("source"), ("a.bin", 50000)).TorrentPath, own.Url);
        var engine = await Start("engine");
        var id = await Add(engine, torrent, Dir("saved"));
        await WaitFor(engine, id, "downloading");
        string[] Urls() => [.. Details(engine, id).Trackers.Select(t => t.Url)];
        async Task Restart()
        {
            await engine.DisposeAsync();
            engine = await Start("engine");
            await WaitFor(engine, id, "downloading");
            await EngineFixture.Until(() => engine.ManagerOf(id)?.State == TorrentState.Downloading);
        }

        Assert.Equal([own.Url], Urls());
        await Act(engine, id, "addTracker", new { url = $" {first} " });
        Assert.True(Details(engine, id).Trackers.Single(t => t.Url == first).Editable);
        Assert.Equal("HonestTracker", engine.ManagerOf(id)!.TrackerManager.Tiers.SelectMany(t => t.Trackers).Single(t => t.Uri.OriginalString == first).GetType().Name);
        await Act(engine, id, "addTracker", new { url = first });
        Assert.Equal([own.Url, first], Urls());
        // It is announced to without being asked.
        await EngineFixture.Until(() => Details(engine, id).Trackers.Single(t => t.Url == first) is { Status: not "Not contacted yet", NextAnnounce: not null });
        await Restart();
        Assert.Equal([own.Url, first], Urls());

        await Act(engine, id, "editTracker", new { url = first, newUrl = second });
        Assert.Equal([own.Url, second], Urls());
        await Act(engine, id, "removeTracker", new { url = own.Url });
        await Restart();
        Assert.Equal([second], Urls());
        await Act(engine, id, "removeTracker", new { url = second });
        Assert.Empty(Urls());

        foreach (var url in new[] { "not a url", "", "ftp://127.0.0.1/announce", @"C:\announce", "http:" })
        {
            Assert.Equal("Invalid tracker address.", await Message(() => Act(engine, id, "addTracker", new { url })));
            Assert.Equal("Invalid tracker address.", await Message(() => Act(engine, id, "editTracker", new { url = own.Url, newUrl = url })));
        }
        Assert.Equal("Tracker not found.", await Message(() => Act(engine, id, "removeTracker", new { url = second })));

        // The same without MonoTorrent.
        await Act(engine, id, "addTracker", new { url = own.Url });
        await Act(engine, id, "pause");
        await engine.DisposeAsync();
        engine = await Start("engine");
        await Act(engine, id, "addTracker", new { url = first });
        Assert.Equal([own.Url, first], Urls());
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task RemovingATrackerPassesTheTorrentToTheNextOne()
    {
        await using var one = new Tracker();
        await using var two = new Tracker();
        var engine = await Start("engine");
        var id = await Add(engine, WithTracker(Create(Dir("source"), ("a.bin", 50000)).TorrentPath, one.Url, two.Url), Dir("saved"));
        await EngineFixture.Until(() => one.IsUsed || two.IsUsed);
        var (used, next) = one.IsUsed ? (one, two) : (two, one);
        Assert.False(next.IsUsed);
        await Act(engine, id, "removeTracker", new { url = used.Url });
        await next.HasPeer();
        Assert.Equal([next.Url], Details(engine, id).Trackers.Select(t => t.Url));
    }

    [Fact]
    public async Task TrackersOfAPrivateTorrentAreFixed()
    {
        await using var tracker = new Tracker();
        var engine = await Start("engine", new { peerExchange = true });
        var id = await Add(engine, AsPrivate(WithTracker(Create(Dir("source"), ("a.bin", 50000)).TorrentPath, tracker.Url)), Dir("saved"));
        await WaitFor(engine, id, "downloading");
        async Task Check()
        {
            const string message = "Trackers of a private torrent cannot be changed.";
            Assert.Equal(message, await Message(() => Act(engine, id, "addTracker", new { url = "http://127.0.0.1:1/announce" })));
            Assert.Equal(message, await Message(() => Act(engine, id, "editTracker", new { url = tracker.Url, newUrl = "http://127.0.0.1:1/announce" })));
            Assert.Equal(message, await Message(() => Act(engine, id, "removeTracker", new { url = tracker.Url })));
            var details = Details(engine, id);
            Assert.True(details.Private);
            Assert.Equal([(tracker.Url, false)], details.Trackers.Select(t => (t.Url, t.Editable)));
        }
        await Check();
        await Act(engine, id, "pause");
        await engine.DisposeAsync();
        engine = await Start("engine");
        await Check();
    }

    [Fact]
    public async Task DetailsListFilesPeersAndTrackers()
    {
        await using var tracker = new Tracker();
        var (plain, data, hash) = Create(Dir("source"), ("a.bin", 8 * MiB), ("b.bin", 8 * MiB));
        var torrent = WithTracker(plain, tracker.Url);
        var seeder = await StartSeeder(uploadLimitKbps: 2048);
        await Seed(seeder, torrent, data);
        await tracker.HasPeer();
        // The tracker tells it about the seeder. Connecting by hand as well could give two connections.
        var engine = await Start("downloader", new { peerExchange = true });
        var id = await Add(engine, torrent, Dir("saved"));
        await WaitFor(engine, id, t => t.Downloaded > 4 * MiB, "some progress");
        await EngineFixture.Until(() => Details(engine, id).Files.All(f => f.Downloaded > 0));

        // The trackers are read where MonoTorrent changes them.
        Assert.Equal("Client Engine Loop", await engine.OnLoopAsync(() => Thread.CurrentThread.Name));
        var details = Details(engine, id);
        Assert.Equal((hash, 16L * MiB, false), (details.InfoHash, details.TotalSize, details.Private));
        Assert.True(details.ActiveSeconds > 0);
        Assert.Equal([("a.bin", 8L * MiB, "normal"), ("b.bin", 8L * MiB, "normal")], details.Files.OrderBy(f => f.Path).Select(f => (f.Path, f.Size, f.Priority)));
        Assert.Equal([0, 1], details.Files.Select(f => f.Index));
        var peer = Assert.Single(details.Peers);
        Assert.Equal(($"127.0.0.1:{seeder.ListenPort}", "MonoTorrent", 100.0, true), (peer.Address, peer.Client, peer.Progress, peer.Encrypted));
        await EngineFixture.Until(() => Details(engine, id).Trackers[0].Status == "Working");
        details = Details(engine, id);
        Assert.Equal([(tracker.Url, true), ("Peer exchange", false)], details.Trackers.Select(t => (t.Url, t.Editable)));
        Assert.InRange(details.Trackers[0].NextAnnounce!.Value, DateTimeOffset.UtcNow.AddMinutes(25), DateTimeOffset.UtcNow.AddMinutes(31));

        // The same torrent, stopped and not yet known to MonoTorrent.
        await Act(engine, id, "pause");
        await engine.DisposeAsync();
        engine = await Start("downloader");
        details = Details(engine, id);
        Assert.False(engine.IsRunning);
        Assert.Equal(Get(engine, id).Downloaded, details.Files.Sum(f => f.Downloaded));
        Assert.Empty(details.Peers);
        Assert.Equal([(tracker.Url, "Stopped", true)], details.Trackers.Select(t => (t.Url, t.Status, t.Editable)));
        Assert.Throws<InvalidOperationException>(() => Details(engine, "nope"));
    }

    [Fact]
    public async Task OptionsApplyToARunningEngine()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 16 * MiB));
        var seeder = await StartSeeder();
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader");
        var id = await Add(engine, torrent, Dir("saved"));
        await WaitFor(engine, id, "downloading");
        Assert.Equal(64, (await engine.UpdateOptionsAsync(Json(new { downloadLimitKbps = 64 }))).DownloadLimitKbps);
        await LimitsApply(engine, id);
        await Connect(engine, id, seeder);
        Assert.InRange(await ProgressAfter3Seconds(engine, id), 1, 512 * 1024);

        await engine.UpdateOptionsAsync(Json(new { downloadLimitKbps = 0 }));
        await WaitFor(engine, id, "seeding");
        AssertSameFiles(data, Dir("saved"));
    }

    [Fact]
    public async Task OptionsAreSavedAndChecked()
    {
        var engine = await Start("engine");
        await engine.UpdateOptionsAsync(Json(new { maxActive = 5, encryption = "require" }));
        // Nothing is active, so there is nothing to start.
        Assert.False(engine.IsRunning);
        Assert.Equal("Invalid encryption.", await Message(() => engine.UpdateOptionsAsync(Json(new { maxActive = 6, encryption = "maybe" }))));
        Assert.Equal(5, engine.Options.MaxActive);
        var list = Dir("list.p2p");
        await File.WriteAllTextAsync(list, "local:127.0.0.1-127.0.0.1", TestContext.Current.CancellationToken);
        using (File.Open(list, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.StartsWith("The IP blocklist could not be read: ", await Message(() => engine.UpdateOptionsAsync(Json(new { blocklistPath = list }))));
        Assert.Equal("", engine.Options.BlocklistPath);
        await engine.DisposeAsync();
        engine = await TorrentEngine.StartAsync(Dir("engine"));
        _engines.Add(engine);
        Assert.Equal((5, "require", ""), (engine.Options.MaxActive, engine.Options.Encryption, engine.Options.BlocklistPath));
    }

    [Fact]
    public async Task BlockedPeersAreRefused()
    {
        var list = Dir("list.p2p");
        await File.WriteAllTextAsync(list, "local:127.0.0.1-127.0.0.1", TestContext.Current.CancellationToken);
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 24 * MiB));
        var seeder = await StartSeeder(uploadLimitKbps: 4096);
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader", new { blocklistPath = list });
        var id = await Download(engine, torrent, Dir("saved"), seeder);
        Assert.Equal(0, await ProgressAfter3Seconds(engine, id));
        Assert.Empty(Details(engine, id).Peers);

        await engine.UpdateOptionsAsync(Json(new { blocklistPath = "" }));
        await Connect(engine, id, seeder);
        await WaitFor(engine, id, t => t.Downloaded > 0, "some progress");

        // A peer that is already connected goes too.
        await engine.UpdateOptionsAsync(Json(new { blocklistPath = list }));
        var stopped = Get(engine, id).Downloaded;
        await Connect(engine, id, seeder);
        Assert.Equal(stopped, await ProgressAfter3Seconds(engine, id));
        Assert.Empty(Details(engine, id).Peers);

        await engine.UpdateOptionsAsync(Json(new { blocklistPath = "" }));
        await Connect(engine, id, seeder);
        await WaitFor(engine, id, "seeding");
    }

    [Fact]
    public async Task BlocklistRangesCoverTheWholeAddressSpace()
    {
        var list = Dir("list.p2p");
        // MonoTorrent compares addresses as signed numbers, so a range across 128.0.0.0 would block nothing.
        await File.WriteAllTextAsync(list, "all:0.0.0.0-255.255.255.255", TestContext.Current.CancellationToken);
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", MiB));
        var seeder = await StartSeeder();
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader", new { blocklistPath = list });
        var id = await Download(engine, torrent, Dir("saved"), seeder);
        Assert.Equal(0, await ProgressAfter3Seconds(engine, id));
    }

    [Fact]
    public async Task RequireEncryptionRefusesPlainPeers()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 4 * MiB));
        var seeder = await Start("seeder", new { stopRatio = 0, encryption = "disable" });
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader", new { encryption = "require" });
        var id = await Download(engine, torrent, Dir("saved"), seeder);
        Assert.Equal(0, await ProgressAfter3Seconds(engine, id));

        await engine.UpdateOptionsAsync(Json(new { encryption = "prefer" }));
        await Connect(engine, id, seeder);
        await WaitFor(engine, id, "seeding");
    }

    [Fact]
    public async Task ChangingThePortRebindsTheListener()
    {
        static int FreePort()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 50000));
        var engine = await Start("engine", new { stopRatio = 0 });
        var id = await Seed(engine, torrent, data);
        var port = FreePort();
        await engine.UpdateOptionsAsync(Json(new { port }));
        Assert.Equal((port, port), (engine.Options.Port, engine.ListenPort));
        Assert.Equal("seeding", Get(engine, id).Status);

        var downloader = await Start("downloader");
        await WaitFor(downloader, await Download(downloader, torrent, Dir("saved"), engine), "seeding");

        // A change made while nothing runs counts from the next start.
        await Act(engine, id, "pause");
        port = FreePort();
        await engine.UpdateOptionsAsync(Json(new { port }));
        Assert.Null(engine.ListenPort);
        await Act(engine, id, "resume");
        Assert.Equal(port, engine.ListenPort);
    }
}
