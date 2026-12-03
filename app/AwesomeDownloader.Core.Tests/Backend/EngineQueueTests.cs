using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeDownloader.Core.Backend;
using static AwesomeDownloader.Core.Tests.Backend.EngineFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class EngineQueueTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DownloadState Find(EngineFixture f, string id) => f.Engine.Downloads.First(d => d.Id == id);
    private static bool Finished(DownloadState d) => d.Status is "complete" or "error";

    [Fact]
    public async Task TruncatedSequentialResponseNeverPublishesCompletedFile()
    {
        var methods = new ConcurrentQueue<string>();
        byte[]? data = null;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            methods.Enqueue(req.Method);
            await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = data!.Length.ToString(), ["etag"] = "\"fixture-1\"" });
            if (req.Method == "GET")
            {
                await res.WriteAsync(data.AsMemory(0, 1024 * 1024));
                await Task.Delay(20);
                res.Abort();
            }
            return true;
        });
        data = f.Data;
        var ids = await f.Engine.AddAsync(Json(new { url = f.Url + "/plain" }));
        var d = Find(f, ids[0]);
        await Until(() => d.Status == "error");
        Assert.Equal("HEAD", methods.First());
        Assert.Contains("GET", methods);
        Assert.Equal(1, d.Connections);
        Assert.Null(d.Path);
        Assert.Empty(Directory.Exists(f.DownloadsDir) ? Directory.GetFileSystemEntries(f.DownloadsDir) : []);
    }

    [Fact]
    public async Task NonRangeServerDownloadsSequentiallyAndQueueSurvivesRestart()
    {
        await using var f = await StartAsync();
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/plain" })))[0]);
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
        Assert.Equal(1, d.Connections);
        await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin", queueOnly = true }));
        await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin", scheduledAt = DateTimeOffset.UtcNow.AddHours(1).ToString("o") }));
        await f.Engine.DisposeAsync();

        await using var restored = await DownloadEngine.StartAsync(f.StateDir, f.DownloadsDir, Tools);
        Assert.Equal(["complete", "paused", "scheduled"], restored.Downloads.Select(x => x.Status));
    }

    [Fact]
    public async Task InvalidBatchesFailAtomically()
    {
        await using var f = await StartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Engine.AddAsync(Json(new { urls = new[] { "http://ok/a", "ftp://x" } })));
        Assert.Empty(f.Engine.Downloads);
        var many = Enumerable.Range(0, 501).Select(i => $"http://ok/{i}").ToArray();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Engine.AddAsync(Json(new { urls = many })));
        Assert.Equal("Add between 1 and 500 download URLs.", e.Message);
        Assert.Empty(f.Engine.Downloads);
    }

    [Fact]
    public async Task ReviewPromptSupportsLaterAndCancelWithoutTransfer()
    {
        var requests = 0;
        await using var f = await StartAsync(intercept: (_, _) => { Interlocked.Increment(ref requests); return Task.FromResult(false); });
        var request = Json(new { url = f.Url + "/file.bin", reviewOnly = true, reuseActive = true });
        var id = (await f.Engine.AddAsync(request))[0];
        var d = Find(f, id);
        Assert.Equal("paused", d.Status);
        Assert.True(d.NeedsReview);
        Assert.Equal([id], await f.Engine.AddAsync(request));
        await f.Engine.ReviewAsync(Json(new { id, queueOnly = true }));
        await Task.Delay(100, Ct);
        Assert.Equal("paused", d.Status);
        Assert.False(d.NeedsReview);
        Assert.Equal(0, d.Downloaded);
        Assert.Equal(0, requests);
        await f.Engine.ActionAsync(id, "cancel");
        Assert.Equal("cancelled", d.Status);
    }

    [Fact]
    public async Task CancelAndRemoveCompleteWhenAPartFileIsLocked()
    {
        await using var f = await StartAsync();
        var ids = await f.Engine.AddAsync(Json(new { urls = new[] { f.Url + "/a.bin", f.Url + "/b.bin" }, reviewOnly = true }));
        var locks = ids.Select(id =>
        {
            Directory.CreateDirectory(Path.Combine(f.StateDir, "parts", id));
            return new FileStream(Path.Combine(f.StateDir, "parts", id, "0.part"), FileMode.Create, FileAccess.Write, FileShare.None);
        }).ToList();
        try
        {
            await f.Engine.ActionAsync(ids[0], "cancel");
            await f.Engine.ActionAsync(ids[1], "remove");
        }
        finally { locks.ForEach(l => l.Dispose()); }

        var cancelled = Find(f, ids[0]);
        Assert.Equal("cancelled", cancelled.Status);
        Assert.NotNull(cancelled.CleanupError);
        Assert.DoesNotContain(f.Engine.Downloads, d => d.Id == ids[1]);
        var saved = File.ReadAllText(Path.Combine(f.StateDir, "downloads.json"));
        Assert.Contains("cancelled", saved);
        Assert.DoesNotContain(ids[1], saved);
    }

    [Fact]
    public async Task CancelingUnstartedReviewNeverRequestsMedia()
    {
        var requests = 0;
        await using var f = await StartAsync(intercept: (_, _) => { Interlocked.Increment(ref requests); return Task.FromResult(false); });
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin", reviewOnly = true, reuseActive = true })))[0];
        await f.Engine.ActionAsync(id, "cancel");
        await Task.Delay(80, Ct);
        Assert.Equal(0, requests);
        Assert.Equal("cancelled", Find(f, id).Status);
    }

    [Fact]
    public async Task RepeatedBrowserClicksReuseOneActiveDownload()
    {
        await using var f = await StartAsync(slow: true);
        var request = Json(new { url = f.Url + "/file.bin", reuseActive = true });
        var ids = await Task.WhenAll(f.Engine.AddAsync(request), f.Engine.AddAsync(request));
        Assert.Single(ids.SelectMany(x => x).Distinct());
        Assert.Single(f.Engine.Downloads);
        var d = Find(f, ids[0][0]);
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
        var again = await f.Engine.AddAsync(request);
        Assert.NotEqual(ids[0][0], again[0]);
    }

    [Fact]
    public async Task ScheduledDownloadsStartWhenDue()
    {
        await using var f = await StartAsync();
        var before = f.Engine.Settings;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Engine.UpdateSettingsAsync(Json(new { maxConcurrent = 1, connections = -1 })));
        Assert.Same(before, f.Engine.Settings);
        // Far enough ahead that a slow PersistAsync inside AddAsync cannot let a Tick promote it before the assert.
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin", scheduledAt = DateTimeOffset.UtcNow.AddSeconds(2).ToString("o") })))[0];
        var d = Find(f, id);
        Assert.Equal("scheduled", d.Status);
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
    }

    [Fact]
    public async Task CancelReleasesQueueCapacityAndRemovesPartials()
    {
        await using var f = await StartAsync(slow: true);
        await f.Engine.UpdateSettingsAsync(Json(new { maxConcurrent = 1 }));
        var ids = await f.Engine.AddAsync(Json(new { urls = new[] { f.Url + "/a.bin", f.Url + "/b.bin" } }));
        var a = Find(f, ids[0]);
        var b = Find(f, ids[1]);
        await Until(() => a.Downloaded > 80000);
        Assert.Equal("queued", b.Status);
        await f.Engine.ActionAsync(a.Id, "cancel");
        Assert.Equal("cancelled", a.Status);
        Assert.Equal(0, a.Downloaded);
        Assert.False(Directory.Exists(Path.Combine(f.StateDir, "parts", a.Id)));
        await Until(() => Finished(b), 30000);
        Assert.True(b.Status == "complete", b.Error);
    }

    [Fact]
    public async Task GlobalRateCapBoundsThroughput()
    {
        await using var f = await StartAsync();
        await f.Engine.UpdateSettingsAsync(Json(new { speedLimitKbps = 512 }));
        var watch = Stopwatch.StartNew();
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0]);
        await Until(() => Finished(d), 30000);
        Assert.True(d.Status == "complete", d.Error);
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task RequestCredentialsExcludedFromHistoryAndSnapshot()
    {
        await using var f = await StartAsync();
        await f.Engine.AddAsync(Json(new
        {
            url = f.Url + "/file.bin", reviewOnly = true,
            headers = new Dictionary<string, string> { ["cookie"] = "session=private-fixture", ["authorization"] = "Bearer private-fixture" },
        }));
        Assert.DoesNotContain("private-fixture", f.Engine.Snapshot().GetRawText());
        Assert.DoesNotContain("private-fixture", await File.ReadAllTextAsync(Path.Combine(f.StateDir, "downloads.json"), Ct));
    }

    [Fact]
    public async Task CompletedOutputNeverOverwritesExistingFile()
    {
        await using var f = await StartAsync();
        Directory.CreateDirectory(f.DownloadsDir);
        await File.WriteAllTextAsync(Path.Combine(f.DownloadsDir, "file.bin"), "existing", Ct);
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/redirect" })))[0]);
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
        Assert.Equal("existing", await File.ReadAllTextAsync(Path.Combine(f.DownloadsDir, "file.bin"), Ct));
        Assert.Equal("file (1).bin", d.Filename);
    }

    [Fact]
    public async Task CancelRacingQueueNeverResurrectsCancelledDownloads()
    {
        await using var f = await StartAsync();
        await f.Engine.UpdateSettingsAsync(Json(new { maxConcurrent = 1 }));
        var ids = await f.Engine.AddAsync(Json(new { urls = Enumerable.Range(0, 12).Select(i => $"{f.Url}/f{i}.bin").ToArray() }));
        var cancelled = ids.Where((_, i) => i % 2 == 1).ToList();
        // Cancel queued downloads while earlier ones finish and Tick hands out the single slot.
        await Task.WhenAll(cancelled.Select(async (id, i) => { await Task.Delay(i * 25, Ct); await f.Engine.ActionAsync(id, "cancel"); }));
        var kept = ids.Except(cancelled).Select(id => Find(f, id)).ToList();
        await Until(() => kept.All(Finished), 30000);
        await Task.Delay(150, Ct);
        Assert.All(kept, d => Assert.True(d.Status == "complete", d.Error));
        Assert.All(cancelled.Select(id => Find(f, id)), d => { Assert.Equal("cancelled", d.Status); Assert.Null(d.Path); });
        Assert.Equal(kept.Count, Directory.GetFiles(f.DownloadsDir).Length);
    }

    [Fact]
    public async Task YoutubeFormatRejectsTrailingNewline()
    {
        await using var f = await StartAsync();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Engine.AddAsync(Json(new { url = "https://www.youtube.com/watch?v=aaaaaaaaaaa", youtubeFormat = "best\n", queueOnly = true })));
        Assert.Equal("Invalid YouTube format.", e.Message);
        Assert.Empty(f.Engine.Downloads);
    }

    [Fact]
    public async Task OutputSkipsDirectoryWithTheSameName()
    {
        await using var f = await StartAsync();
        Directory.CreateDirectory(Path.Combine(f.DownloadsDir, "file.bin"));
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0]);
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal("file (1).bin", d.Filename);
    }

    [Fact]
    public async Task ThrowingChangedSubscriberDoesNotStopOthersOrEngine()
    {
        await using var f = await StartAsync();
        var calls = 0;
        f.Engine.Changed += () => throw new InvalidOperationException("subscriber bug");
        f.Engine.Changed += () => Interlocked.Increment(ref calls);
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0]);
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
        Assert.True(calls > 0);
    }

    [Fact]
    public async Task InvalidStoredSettingsReportHistoryLoadFailure()
    {
        var root = Directory.CreateTempSubdirectory("awesome-download-test-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "downloads.json"), """{"version":1,"settings":{"maxConcurrent":99},"downloads":[]}""", Ct);
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadEngine.StartAsync(root, Path.Combine(root, "dl"), Tools));
            Assert.Equal("Could not load download history: Invalid maxConcurrent.", e.Message);
        }
        finally { Directory.Delete(root, true); }
    }
}
