using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AwesomeDownloader.Core.Backend;
using MonoTorrent;
using MonoTorrent.Client;
using static AwesomeDownloader.Core.Tests.Backend.TorrentFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class TorrentEngineTests : TorrentTestBase
{
    [Fact]
    public async Task EngineStaysOffUntilATorrentIsActive()
    {
        var fresh = await Start("fresh");
        Assert.False(fresh.IsRunning);
        Assert.Null(fresh.ListenPort);

        Directory.CreateDirectory(Dir("idle"));
        await TorrentStore.SaveAsync(Path.Combine(Dir("idle"), "torrents.json"), new TorrentOptions(),
        [
            new() { Id = "1", InfoHash = new('1', 40), Status = "paused" },
            new() { Id = "2", InfoHash = new('2', 40), Status = "completed" },
            new() { Id = "3", InfoHash = new('3', 40), Status = "error", Error = "Disk full" },
            new() { Id = "4", InfoHash = new('4', 40), Status = "scheduled", ScheduledAt = DateTimeOffset.UtcNow.AddHours(1).ToString("O") }
        ]);
        var idle = await Start("idle");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(idle.IsRunning);
        Assert.Null(idle.ListenPort);
        Assert.False(Directory.Exists(Path.Combine(Dir("idle"), "torrent-cache")));
        Assert.Equal(["paused", "completed", "error", "scheduled"], idle.Snapshot().Select(t => t.Status));
    }

    [Fact]
    public async Task FirstStartFixesThePort()
    {
        var first = await TorrentEngine.StartAsync(Dir("data"));
        _engines.Add(first);
        Assert.InRange(first.Options.Port, 49152, 65535);
        await first.DisposeAsync();
        var second = await TorrentEngine.StartAsync(Dir("data"));
        _engines.Add(second);
        Assert.Equal(first.Options.Port, second.Options.Port);
    }

    [Fact]
    public async Task UnreadableStateIsReportedAndLeftAlone()
    {
        Directory.CreateDirectory(Dir("data"));
        var path = Path.Combine(Dir("data"), "torrents.json");
        foreach (var content in new[] { "{not json", "{\"settings\":{\"port\":1}}", "[]" })
        {
            await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);
            Assert.StartsWith("Could not load torrents: ", await Message(() => TorrentEngine.StartAsync(Dir("data"))));
            Assert.Equal(content, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task MissingBlocklistFileIsClearedOnLoad()
    {
        Directory.CreateDirectory(Dir("data"));
        var options = new TorrentOptions();
        options.BlocklistPath = Dir("gone.p2p");
        options.MaxActive = 7;
        await TorrentStore.SaveAsync(Path.Combine(Dir("data"), "torrents.json"), options, []);
        var engine = await TorrentEngine.StartAsync(Dir("data"));
        _engines.Add(engine);
        Assert.Equal(("", 7, Dir("gone.p2p")), (engine.Options.BlocklistPath, engine.Options.MaxActive, engine.Options.MissingBlocklist));
        // Still known after a restart, until someone saves the option.
        await engine.UpdateOptionsAsync(Json(new { maxActive = 8 }));
        await engine.DisposeAsync();
        engine = await TorrentEngine.StartAsync(Dir("data"));
        _engines.Add(engine);
        Assert.Equal((8, Dir("gone.p2p")), (engine.Options.MaxActive, engine.Options.MissingBlocklist));
        await engine.UpdateOptionsAsync(Json(new { blocklistPath = "" }));
        Assert.Null(engine.Options.MissingBlocklist);
    }

    [Fact]
    public async Task AFirstSaveThatFailsSaysSo()
    {
        Directory.CreateDirectory(Path.Combine(Dir("data"), "torrents.json.tmp"));
        Assert.StartsWith("Could not save torrents: ", await Message(() => TorrentEngine.StartAsync(Dir("data"))));
    }

    [Fact]
    public async Task EngineIsReleasedWhenNothingNeedsIt()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 64 * MiB));
        var seeder = await StartSeeder(uploadLimitKbps: 8192);
        await Seed(seeder, torrent, data);
        var engine = await Start("downloader");
        var id = await Download(engine, torrent, Dir("saved"), seeder);
        await WaitFor(engine, id, t => t.Downloaded > 4 * MiB, "some progress");
        await Act(engine, id, "pause");
        await EngineFixture.Until(() => !engine.IsRunning);
        Assert.Null(engine.ListenPort);
        Assert.Null(engine.ManagerOf(id));
        // Nothing listens any more.
        var probe = new TcpListener(IPAddress.Loopback, engine.Options.Port);
        probe.Start();
        probe.Stop();
        var paused = Get(engine, id);
        Assert.Equal(paused.Downloaded, Details(engine, id).Files.Sum(f => f.Downloaded));

        var history = new ConcurrentQueue<long>();
        engine.Changed += () => history.Enqueue(Get(engine, id).Downloaded);
        await Act(engine, id, "resume");
        Assert.Equal(engine.Options.Port, engine.ListenPort);
        await WaitFor(engine, id, "downloading", 2);
        await Connect(engine, id, seeder);
        await WaitFor(engine, id, t => t.Downloaded > paused.Downloaded, "more progress");
        // A full check would have begun from zero.
        Assert.Equal(paused.Downloaded, history.Min());
    }

    [Fact]
    public async Task EngineStaysWhileAnInspectionIsOpen()
    {
        await using var tracker = new Tracker();
        var engine = await Start("engine");
        // The tracker answers, so the cancelled fetch ends at once.
        var token = (await engine.InspectAsync(Json(new { source = tracker.Magnet(new string('1', 40)) }))).Token;
        await tracker.HasPeer();
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.True(engine.IsRunning);
        await Act(engine, token, "discard");
        await EngineFixture.Until(() => !engine.IsRunning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAddThatLosesToADiscardOrTheCloseLeavesNoCopyBehind(bool isClosing)
    {
        var (torrent, _, hash) = Create(Dir("source"), ("a.bin", 1000));
        var engine = await Start("engine");
        var token = (await engine.InspectAsync(Json(new { source = torrent }))).Token;
        var copy = TorrentStore.MetadataPath(Dir("engine"), hash);
        var wasWritten = false;
        engine.Confirming = async () =>
        {
            wasWritten = File.Exists(copy);
            await (isClosing ? engine.DisposeAsync().AsTask() : Act(engine, token, "discard"));
        };
        Assert.IsAssignableFrom<InvalidOperationException>(await Record.ExceptionAsync(() => engine.AddAsync(Json(new { token, directory = Dir("saved") }))));
        Assert.True(wasWritten);
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public async Task AnAddThatCannotBeStoredSaysSoAndKeepsTheInspection()
    {
        var engine = await Start("engine");
        var token = (await engine.InspectAsync(Json(new { source = Create(Dir("source"), ("a.bin", 1000)).TorrentPath }))).Token;
        var obstacle = Path.Combine(Dir("engine"), "torrent-cache");
        await File.WriteAllTextAsync(obstacle, "", TestContext.Current.CancellationToken);
        Assert.StartsWith("The torrent could not be saved: ", await Message(() => engine.AddAsync(Json(new { token, directory = Dir("saved") }))));
        File.Delete(obstacle);
        Assert.Equal(token, await engine.AddAsync(Json(new { token, directory = Dir("saved"), queueOnly = true })));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadsATorrentFromALoopbackSeeder(bool singleFile)
    {
        var (torrent, data, _) = singleFile ? Create(Dir("source"), ("a.bin", 3 * MiB)) : Create(Dir("source"), ("a.bin", 3 * MiB), (@"sub\b.bin", 70001), ("empty.txt", 0));
        var seeder = await StartSeeder();
        var downloader = await Start("downloader", new { stopRatio = 0 });
        int seederCompleted = 0, downloaderCompleted = 0;
        seeder.Completed += _ => Interlocked.Increment(ref seederCompleted);
        TorrentRecord? completed = null;
        downloader.Completed += r => { completed = r; Interlocked.Increment(ref downloaderCompleted); };

        var seedId = await Seed(seeder, torrent, data);
        var id = await Download(downloader, torrent, Dir("saved"), seeder);
        var done = await WaitFor(downloader, id, "seeding");
        AssertSameFiles(data, Dir("saved"));
        Assert.Equal((done.Size, 0L), (done.Downloaded, done.Uploaded));
        Assert.NotNull(done.CompletedAt);
        Assert.Equal(singleFile ? 1 : 3, done.FileCount);
        Assert.Equal(singleFile, File.Exists(done.Path));
        Assert.Equal(!singleFile, Directory.Exists(done.Path));
        await WaitFor(seeder, seedId, t => t.Uploaded >= t.Size, "the upload total");

        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Equal((0, 1), (seederCompleted, downloaderCompleted));
        Assert.Equal((id, "seeding"), (completed!.Id, completed.Status));
    }

    [Fact]
    public async Task MagnetInspectionBecomesReadyFromAPeer()
    {
        await using var tracker = new Tracker();
        var (plain, data, hash) = Create(Dir("source"), ("small.txt", 1000), ("movie.mkv", 300000));
        var seeder = await StartSeeder();
        var downloader = await Start("downloader");

        var first = await downloader.InspectAsync(Json(new { source = tracker.Magnet(hash) }));
        Assert.Equal(("From the link", false, 0), (first.Name, first.Ready, first.Files.Count));
        Assert.Equal("This torrent's file list is not ready yet.", await Message(() => downloader.AddAsync(Json(new { token = first.Token, directory = Dir("saved") }))));

        await Seed(seeder, WithTracker(plain, tracker.Url), data);
        await tracker.HasPeer();
        // The fetch announced before the seeder did and MonoTorrent waits minutes to announce again, so look at a fresh one.
        var fresh = await Start("fresh");
        var token = (await fresh.InspectAsync(Json(new { source = tracker.Magnet(hash) }))).Token;
        var ready = first;
        await EngineFixture.Until(() => (ready = fresh.InspectAsync(Json(new { token })).Result).Ready, 30000);
        Assert.Equal(("fixture", "Video"), (ready.Name, ready.Category));
        Assert.Equal([("movie.mkv", 300000L), ("small.txt", 1000L)], ready.Files.Select(f => (f.Path, f.Size)).Order());
        Assert.Empty(fresh.Snapshot());

        await fresh.AddAsync(Json(new { token, directory = Dir("saved") }));
        Assert.Equal(tracker.Magnet(hash), Get(fresh, token).Magnet);
        await WaitFor(fresh, token, "seeding");
        AssertSameFiles(data, Dir("saved"));
        Assert.Equal("This torrent is no longer available.", await Message(() => fresh.InspectAsync(Json(new { token }))));
    }

    [Fact]
    public async Task ADeadTrackerDoesNotBlockAMagnetLink()
    {
        await using var tracker = new Tracker();
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var (plain, data, hash) = Create(Dir("source"), ("a.bin", 1000), ("b.bin", 1000));
        await Seed(await StartSeeder(), WithTracker(plain, tracker.Url), data);
        await tracker.HasPeer();
        var source = $"{tracker.Magnet(hash)}&tr={Uri.EscapeDataString($"udp://{silent.Client.LocalEndPoint}/announce")}";
        // MonoTorrent shuffles the trackers, so one try could put the working one first by luck.
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
        {
            await using var engine = await StartEngine(Dir("engine" + i));
            var token = (await engine.InspectAsync(Json(new { source }))).Token;
            await EngineFixture.Until(() => engine.InspectAsync(Json(new { token })).GetAwaiter().GetResult().Ready, 30000);
        }));
    }

    [Fact]
    public async Task MagnetWithUnsafePathsFailsItsInspection()
    {
        await using var tracker = new Tracker();
        var bad = WithTracker(WithFilePath(Create(Dir("source"), ("a.bin", 1000), ("b.bin", 1000)).TorrentPath, @"Season: 01\x.mkv"), tracker.Url);
        var torrent = Torrent.Load(bad);
        // Our own engine refuses this torrent, so the peer that offers it is a bare MonoTorrent one.
        using var peer = new ClientEngine(new EngineSettingsBuilder
        {
            CacheDirectory = Dir("peer"), DhtEndPoint = null, AllowLocalPeerDiscovery = false, AllowPortForwarding = false, AutoSaveLoadFastResume = false,
            ListenEndPoints = new() { ["ipv4"] = new(IPAddress.Loopback, 0) }
        }.ToSettings());
        var manager = await peer.AddAsync(torrent, Dir("peer-data"));
        await manager.StartAsync();
        await tracker.HasPeer();

        var engine = await Start("engine");
        var magnet = tracker.Magnet(torrent.InfoHashes.V1OrV2.ToHex());
        var token = (await engine.InspectAsync(Json(new { source = magnet }))).Token;
        string? message = null;
        await EngineFixture.Until(() =>
        {
            try { Assert.False(engine.InspectAsync(Json(new { token })).GetAwaiter().GetResult().Ready); }
            catch (InvalidOperationException e) { message = e.Message; }
            return message is not null;
        }, 30000);
        Assert.Equal("This torrent has a folder name that Windows does not allow.", message);
        Assert.Equal("This torrent is no longer available.", await Message(() => engine.InspectAsync(Json(new { token }))));
        // No record is left to clash with.
        Assert.False((await engine.InspectAsync(Json(new { source = magnet }))).Ready);
        await manager.StopAsync();
    }

    [Fact]
    public async Task UnreadableTorrentFilesAreReported()
    {
        var torrent = Create(Dir("source"), ("a.bin", 1000)).TorrentPath;
        var engine = await Start("engine");
        using (File.Open(torrent, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.StartsWith("The torrent file could not be read: ", await Message(() => engine.InspectAsync(Json(new { source = torrent }))));
        Assert.Equal("This is not a valid torrent file.", await Message(() => engine.InspectAsync(Json(new { }))));
        Assert.True((await engine.InspectAsync(Json(new { source = torrent }))).Ready);
    }

    [Fact]
    public async Task NothingStartsBeforeAdd()
    {
        var torrent = Create(Dir("source"), ("a.bin", 50000), ("empty.txt", 0)).TorrentPath;
        var engine = await Start("engine");
        var inspection = await engine.InspectAsync(Json(new { source = torrent }));
        Assert.True(inspection.Ready);
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        Assert.Empty(engine.Snapshot());
        Assert.False(engine.IsRunning);
        Assert.Equal(["torrents.json"], Directory.GetFiles(Dir("engine"), "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        await engine.DisposeAsync();
        Assert.Empty((await Start("engine")).Snapshot());
    }

    [Fact]
    public async Task AddingTheSameTorrentTwiceIsRejected()
    {
        const string duplicate = "This torrent is already in the list.", open = "This torrent is already open in another window.";
        var (torrent, _, hash) = Create(Dir("source"), ("a.bin", 1000));
        var engine = await Start("engine");
        var pending = await engine.InspectAsync(Json(new { source = torrent }));
        Assert.Equal(pending.Token, (await Assert.ThrowsAsync<TorrentAlreadyOpenException>(() => engine.InspectAsync(Json(new { source = torrent })))).Token);
        Assert.Equal(open, await Message(() => engine.InspectAsync(Json(new { source = torrent }))));
        Assert.Equal(open, await Message(() => engine.InspectAsync(Json(new { source = $"magnet:?xt=urn:btih:{hash.ToUpperInvariant()}" }))));

        await engine.AddAsync(Json(new { token = pending.Token, directory = Dir("saved"), queueOnly = true }));
        Assert.Equal(duplicate, await Message(() => engine.InspectAsync(Json(new { source = torrent }))));
        Assert.Equal("This torrent is no longer available.", await Message(() => engine.AddAsync(Json(new { token = pending.Token, directory = Dir("saved") }))));
        Assert.Single(engine.Snapshot());
    }

    [Fact]
    public async Task AddRejectsBadInputAndKeepsTheInspection()
    {
        var torrent = Create(Dir("source"), ("small.pdf", 1000), ("big.mp3", 90000)).TorrentPath;
        var engine = await Start("engine");
        var token = (await engine.InspectAsync(Json(new { source = torrent }))).Token;
        var directory = Dir("saved");
        Assert.Equal("This torrent is no longer available.", await Message(() => engine.AddAsync(Json(new { token = "nope", directory }))));
        Assert.Equal("Choose an absolute save folder.", await Message(() => engine.AddAsync(Json(new { token }))));
        Assert.Equal("Choose an absolute save folder.", await Message(() => engine.AddAsync(Json(new { token, directory = "relative" }))));
        Assert.Equal("Invalid category.", await Message(() => engine.AddAsync(Json(new { token, directory, category = "Nope" }))));
        Assert.Equal("Invalid priorities.", await Message(() => engine.AddAsync(Json(new { token, directory, priorities = new[] { "skip" } }))));
        Assert.Equal("Invalid priorities.", await Message(() => engine.AddAsync(Json(new { token, directory, priorities = new[] { "skip", "low" } }))));
        Assert.Equal("Choose at least one file.", await Message(() => engine.AddAsync(Json(new { token, directory, priorities = new[] { "skip", "skip" } }))));
        Assert.Equal("Invalid scheduled time.", await Message(() => engine.AddAsync(Json(new { token, directory, scheduledAt = "soon" }))));

        var files = (await engine.InspectAsync(Json(new { token }))).Files;
        var priorities = files.Select(f => f.Path == "big.mp3" ? "skip" : "high").ToArray();
        await engine.AddAsync(Json(new { token, directory, priorities, sequential = true, queueOnly = true }));
        var added = Get(engine, token);
        Assert.Equal((1000L, "Documents", true, "paused"), (added.Size, added.Category, added.Sequential, added.Status));
        Assert.Equal("Unknown action.", await Message(() => Act(engine, token, "explode")));
        Assert.Equal("Torrent not found.", await Message(() => Act(engine, "nope", "pause")));
    }

    [Fact]
    public async Task AddSucceedsWhenTheStateCannotBeSavedYet()
    {
        var engine = await Start("engine");
        var token = (await engine.InspectAsync(Json(new { source = Create(Dir("source"), ("a.bin", 1000)).TorrentPath }))).Token;
        var isListed = false;
        engine.Changed += () => isListed |= engine.Snapshot().Any(t => t.Id == token);
        var state = Path.Combine(Dir("engine"), "torrents.json");
        using (var held = new StreamReader(File.Open(state, FileMode.Open, FileAccess.Read, FileShare.None)))
        {
            Assert.Equal(token, await engine.AddAsync(Json(new { token, directory = Dir("saved"), queueOnly = true })));
            Assert.True(isListed);
            Assert.Equal("paused", Get(engine, token).Status);
            Assert.DoesNotContain(token, await held.ReadToEndAsync(TestContext.Current.CancellationToken));
        }
        bool IsSaved()
        {
            try { return File.ReadAllText(state).Contains(token); }
            // A tick is replacing the file right now.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        await EngineFixture.Until(IsSaved);
    }

    [Fact]
    public async Task QueueOnlyAndScheduledDoNotStart()
    {
        var engine = await Start("engine");
        var queued = await Add(engine, Create(Dir("1"), ("a.bin", 1000)).TorrentPath, Dir("saved"), queueOnly: true);
        var later = await Add(engine, Create(Dir("2"), ("b.bin", 2000)).TorrentPath, Dir("saved"), scheduledAt: DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        Assert.Equal(("paused", "scheduled"), (Get(engine, queued).Status, Get(engine, later).Status));
        Assert.NotNull(Get(engine, later).ScheduledAt);
        Assert.False(engine.IsRunning);

        var soon = await Add(engine, Create(Dir("3"), ("c.bin", 3000)).TorrentPath, Dir("saved"), scheduledAt: DateTimeOffset.UtcNow.AddMilliseconds(300).ToString("O"));
        await WaitFor(engine, soon, t => t.Status != "scheduled", "the scheduled start", 2);
        await WaitFor(engine, soon, "downloading");
        Assert.Equal(("paused", "scheduled"), (Get(engine, queued).Status, Get(engine, later).Status));
    }

    [Fact]
    public async Task MaxActiveCapsDownloadsButNotSeeding()
    {
        var engine = await Start("engine", new { maxActive = 1 });
        var (torrent, data, _) = Create(Dir("1"), ("a.bin", 50000));
        var seeding = await Seed(engine, torrent, data);
        var first = await Add(engine, Create(Dir("2"), ("b.bin", 60000)).TorrentPath, Dir("saved"));
        var second = await Add(engine, Create(Dir("3"), ("c.bin", 70000)).TorrentPath, Dir("saved"));
        await WaitFor(engine, first, "downloading");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Equal(("seeding", "downloading", "queued"), (Get(engine, seeding).Status, Get(engine, first).Status, Get(engine, second).Status));

        await Act(engine, first, "pause");
        await WaitFor(engine, second, "downloading");
        await Act(engine, first, "resume");
        Assert.Equal("queued", Get(engine, first).Status);
    }

    [Fact]
    public async Task StopsSeedingAtTheRatio()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 2 * MiB));
        var seeder = await Start("seeder", new { stopRatio = 1.0 });
        var downloader = await Start("downloader");
        var id = await Seed(seeder, torrent, data);
        var downloaded = await Download(downloader, torrent, Dir("saved"), seeder);
        await WaitFor(downloader, downloaded, "seeding");
        var stopped = await WaitFor(seeder, id, "completed");
        Assert.InRange(stopped.Ratio, 1.0, 1.5);
        Assert.Equal((0.0, 0.0), (stopped.UpSpeed, stopped.DownSpeed));
        // Nothing else is active, so the port closes too.
        await EngineFixture.Until(() => seeder.ListenPort is null);
    }

    [Fact]
    public async Task StopsSeedingAfterTheTimeLimit()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 50000));
        var engine = await Start("engine", new { stopRatio = 0, stopMinutes = 1 });
        var id = await Seed(engine, torrent, data);
        await engine.DisposeAsync();
        var state = Path.Combine(Dir("engine"), "torrents.json");
        var (_, records) = await TorrentStore.LoadAsync(state);
        records[0].SeedingSeconds = 59.5;
        await TorrentStore.SaveAsync(state, engine.Options, records);
        await WaitFor(await Start("engine"), id, "completed", 3);
    }

    [Fact]
    public async Task PauseAndResumeFollowTheRules()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", MiB));
        var seeder = await Start("seeder", new { stopRatio = 1.0, maxActive = 1 });
        var id = await Seed(seeder, torrent, data);
        await Act(seeder, id, "pause");
        Assert.Equal("completed", Get(seeder, id).Status);
        await Act(seeder, id, "resume");
        await WaitFor(seeder, id, "seeding", 5);

        var downloader = await Start("downloader");
        var downloaded = await Download(downloader, torrent, Dir("saved"), seeder);
        await WaitFor(downloader, downloaded, "seeding");
        await WaitFor(seeder, id, t => t.Ratio >= 1, "the ratio to be reached");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Equal("seeding", Get(seeder, id).Status);
        await Act(seeder, id, "pause");
        Assert.Equal("completed", Get(seeder, id).Status);

        var first = await Add(seeder, Create(Dir("2"), ("b.bin", 60000)).TorrentPath, Dir("saved2"));
        await WaitFor(seeder, first, "downloading");
        await Act(seeder, first, "pause");
        Assert.Equal("paused", Get(seeder, first).Status);
        var blocker = await Add(seeder, Create(Dir("3"), ("c.bin", 70000)).TorrentPath, Dir("saved2"));
        await Act(seeder, first, "resume");
        Assert.Equal("queued", Get(seeder, first).Status);
        await Act(seeder, blocker, "pause");
        await WaitFor(seeder, first, "downloading");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseAndDisposeDoNotWaitForAHashCheck(bool dispose)
    {
        var (torrent, data) = CreateSlowToCheck(Dir("source"));
        var engine = await Start("engine");
        var id = await Add(engine, torrent, data);
        await WaitFor(engine, id, t => t is { Status: "checking", Downloaded: > 0 }, "the check to begin");

        var watch = Stopwatch.StartNew();
        await (dispose ? engine.DisposeAsync().AsTask() : Act(engine, id, "pause"));
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 4);
        var stopped = Get(engine, id);
        // Proof that the check was cut short, not that it was quick.
        Assert.InRange(stopped.Downloaded, 1, stopped.Size / 2);
        Assert.Equal(dispose ? "checking" : "paused", stopped.Status);

        if (dispose) engine = await Start("engine");
        else await Act(engine, id, "resume");
        Assert.Equal(stopped.Size, (await WaitFor(engine, id, "seeding", 60)).Downloaded);
    }

    [Fact]
    public async Task ResumesAfterRestartWithoutAFullRecheck()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 64 * MiB));
        var seeder = await StartSeeder(uploadLimitKbps: 8192);
        await Seed(seeder, torrent, data);
        var first = await Start("downloader");
        var id = await Download(first, torrent, Dir("saved"), seeder);
        await WaitFor(first, id, t => t.Downloaded > 4 * MiB, "some progress");
        await Act(first, id, "pause");
        var paused = Get(first, id);
        Assert.Equal("paused", paused.Status);
        Assert.InRange(paused.Downloaded, 4 * MiB, 60 * MiB);
        await first.DisposeAsync();

        var second = await Start("downloader");
        Assert.Equal(paused.Downloaded, Get(second, id).Downloaded);
        var history = new ConcurrentQueue<long>();
        second.Changed += () => history.Enqueue(Get(second, id).Downloaded);
        await Act(second, id, "resume");
        await WaitFor(second, id, "downloading", 2);
        await Connect(second, id, seeder);
        await WaitFor(second, id, t => t.Downloaded > paused.Downloaded, "more progress");
        Assert.Equal(paused.Downloaded, history.Min());
    }

    [Fact]
    public async Task ActiveTorrentsCarryOnAfterRestart()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 50000));
        var first = await Start("engine");
        var seeding = await Seed(first, torrent, data);
        var downloading = await Add(first, Create(Dir("2"), ("b.bin", 60000)).TorrentPath, Dir("saved"));
        await WaitFor(first, downloading, "downloading");
        await first.DisposeAsync();

        var second = await Start("engine");
        var completed = 0;
        second.Completed += _ => Interlocked.Increment(ref completed);
        Assert.Equal(("seeding", "downloading"), (Get(second, seeding).Status, Get(second, downloading).Status));
        await EngineFixture.Until(() => second.IsRunning && second.ListenPort is not null, 5000);
        await EngineFixture.Until(() => second.ManagerOf(seeding)?.State == TorrentState.Seeding && second.ManagerOf(downloading)?.State == TorrentState.Downloading, 5000);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(("seeding", "downloading"), (Get(second, seeding).Status, Get(second, downloading).Status));
        Assert.Equal(0, completed);
    }

    [Fact]
    public async Task RunningTorrentsAreCheckpointed()
    {
        var (torrent, data, hash) = Create(Dir("source"), ("a.bin", 50000));
        var engine = await Start("engine");
        await Seed(engine, torrent, data);
        var resume = Path.Combine(Dir("engine"), "torrent-cache", "fastresume", hash.ToUpperInvariant() + ".fresume");
        Assert.False(File.Exists(resume));
        engine.CheckpointInterval = TimeSpan.FromMilliseconds(300);
        await EngineFixture.Until(() => File.Exists(resume));
        await EngineFixture.Until(() => TorrentStore.LoadAsync(Path.Combine(Dir("engine"), "torrents.json")).GetAwaiter().GetResult().Torrents[0].SeedingSeconds > 0.3);
    }

    [Fact]
    public async Task UncleanExitCostsAtMostARecheck()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 24 * MiB));
        var seeder = await StartSeeder(uploadLimitKbps: 1024);
        await Seed(seeder, torrent, data);
        var first = await Start("downloader");
        var id = await Download(first, torrent, Dir("saved"), seeder);
        // The pause leaves fast-resume data behind, which the rest of the download then outdates.
        await WaitFor(first, id, t => t.Downloaded > 2 * MiB, "some progress");
        await Act(first, id, "pause");
        var saved = Get(first, id).Downloaded;
        await Act(first, id, "resume");
        await Connect(first, id, seeder);
        var before = await WaitFor(first, id, t => t.Downloaded > saved + 4 * MiB, "more progress");
        Assert.Equal("downloading", before.Status);

        foreach (var file in Directory.GetFiles(Dir("downloader"), "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".tmp")))
        {
            var target = Path.Combine(Dir("copy"), Path.GetRelativePath(Dir("downloader"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        await first.DisposeAsync();

        var second = await Start("copy");
        await EngineFixture.Until(() => second.ManagerOf(id) is not null);
        await Connect(second, id, seeder);
        var done = await WaitFor(second, id, "seeding", 60);
        AssertSameFiles(data, Dir("saved"));
        Assert.InRange(second.ManagerOf(id)!.Monitor.DataBytesReceived, 1, done.Size - before.Downloaded);
    }

    [Fact]
    public async Task MissingSaveFolderFailsOnlyThatTorrent()
    {
        var (torrent, data, _) = Create(Dir("1"), ("a.bin", 50000));
        var (other, otherData, _) = Create(Dir("2"), ("b.bin", 60000));
        var seeder = await StartSeeder();
        await Seed(seeder, torrent, data);
        await Seed(seeder, other, otherData);
        var engine = await Start("engine");
        var broken = await Add(engine, torrent, Dir("broken"), queueOnly: true);
        await File.WriteAllTextAsync(Dir("broken"), "in the way", TestContext.Current.CancellationToken);
        await Act(engine, broken, "resume");
        Assert.False(string.IsNullOrEmpty((await WaitFor(engine, broken, "error")).Error));

        await WaitFor(engine, await Download(engine, other, Dir("saved"), seeder), "seeding");
        Assert.Equal("error", Get(engine, broken).Status);

        File.Delete(Dir("broken"));
        await Act(engine, broken, "resume");
        Assert.Null(Get(engine, broken).Error);
        await Connect(engine, broken, seeder);
        await WaitFor(engine, broken, "seeding");
        AssertSameFiles(data, Dir("broken"));
    }

    [Fact]
    public async Task UnpluggedDataIsNotDownloadedAgain()
    {
        var (torrent, data, _) = Create(Dir("source"), ("a.bin", 50000));
        var engine = await Start("engine");
        var id = await Seed(engine, torrent, data);
        await Act(engine, id, "pause");
        Directory.Move(data, data + "-away");
        await Act(engine, id, "resume");
        Assert.Equal($"The save folder is missing: {data}", (await WaitFor(engine, id, "error")).Error);
        Assert.False(Directory.Exists(data));

        Directory.Move(data + "-away", data);
        await Act(engine, id, "resume");
        Assert.Null((await WaitFor(engine, id, "seeding")).Error);
    }

    [Fact]
    public async Task TakenPortFallsBackToAnother()
    {
        var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        try
        {
            var port = ((IPEndPoint)taken.LocalEndpoint).Port;
            var engine = await Start("engine", new { port });
            var id = await Add(engine, Create(Dir("source"), ("a.bin", 50000)).TorrentPath, Dir("saved"));
            await WaitFor(engine, id, "downloading");
            Assert.True(engine.IsRunning);
            Assert.NotNull(engine.ListenPort);
            Assert.NotEqual(port, engine.ListenPort);
            Assert.Equal(port, engine.Options.Port);
        }
        finally { taken.Stop(); }
    }

    [Fact]
    public async Task PrivateTorrentsDoNotUseDhtOrPeerExchange()
    {
        var open = Create(Dir("1"), ("a.bin", 50000)).TorrentPath;
        var closed = AsPrivate(Create(Dir("2"), ("b.bin", 60000)).TorrentPath);

        // Peer exchange never leaves loopback, so the real engine can run with it on.
        var engine = await Start("engine", new { peerExchange = true });
        var openId = await Add(engine, open, Dir("saved"));
        var closedId = await Add(engine, closed, Dir("saved"));
        Assert.True(engine.ManagerOf(openId)!.Settings.AllowPeerExchange);
        Assert.False(engine.ManagerOf(closedId)!.Settings.AllowPeerExchange);

        // MonoTorrent refuses a private torrent these by itself, also when its settings allow everything. A running DHT would
        // contact the internet, so this uses managers that are never started.
        using var idle = new ClientEngine(new EngineSettingsBuilder { CacheDirectory = Dir("idle"), DhtEndPoint = null, AllowLocalPeerDiscovery = false, AllowPortForwarding = false }.ToSettings());
        async Task<(bool, bool, bool)> Usable(string path)
        {
            var manager = await idle.AddAsync(Torrent.Load(path), Dir("saved"), new TorrentSettingsBuilder { AllowDht = true, AllowPeerExchange = true }.ToSettings());
            return (manager.CanUseDht, manager.CanUseLocalPeerDiscovery, !manager.TrackerManager.Private);
        }
        Assert.Equal((true, true, true), await Usable(open));
        Assert.Equal((false, false, false), await Usable(closed));
        // For peer exchange it only checks when it runs, so there our own setting is what can be seen.
        var options = new TorrentOptions { Dht = true, PeerExchange = true };
        var (forOpen, forClosed) = (TorrentEngine.ManagerSettings(options, isPrivate: false), TorrentEngine.ManagerSettings(options, isPrivate: true));
        Assert.Equal((true, true, false, false), (forOpen.AllowDht, forOpen.AllowPeerExchange, forClosed.AllowDht, forClosed.AllowPeerExchange));
    }
}
