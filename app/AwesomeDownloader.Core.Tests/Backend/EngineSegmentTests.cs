using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using AwesomeDownloader.Core.Backend;
using static AwesomeDownloader.Core.Tests.Backend.EngineFixture;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class EngineSegmentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DownloadState Find(EngineFixture f, string id) => f.Engine.Downloads.First(d => d.Id == id);
    private static bool Finished(DownloadState d) => d.Status is "complete" or "error";
    private static string[] Outputs(EngineFixture f) => Directory.Exists(f.DownloadsDir) ? Directory.GetFileSystemEntries(f.DownloadsDir) : [];
    private static int SegmentCount(EngineFixture f) => (int)Math.Min(f.Engine.Settings.Connections, Math.Ceiling(f.Data.Length / (512.0 * 1024)));

    private static (long Start, long End) Range(TestRequest req)
    {
        var parts = req.Headers["range"]["bytes=".Length..].Split('-');
        return (long.Parse(parts[0]), long.Parse(parts[1]));
    }

    private static Dictionary<string, string> Partial(long start, long end, long total) => new()
    {
        ["accept-ranges"] = "bytes", ["content-range"] = $"bytes {start}-{end}/{total}", ["content-length"] = (end - start + 1).ToString(),
    };

    private static Dictionary<string, string> Empty(Dictionary<string, string>? extra = null)
    {
        var h = extra ?? [];
        h["content-length"] = "0";
        return h;
    }

    private static async Task Trickle(TestResponse res, byte[] data, long start, long end, int chunk, int delayMs)
    {
        for (var offset = start; offset <= end; offset += chunk)
        {
            await res.WriteAsync(data.AsMemory((int)offset, (int)Math.Min(chunk, end + 1 - offset)));
            await Task.Delay(delayMs);
        }
    }

    private static async Task<DownloadState> AddAndFinish(EngineFixture f, string path, int timeoutMs = 15000)
    {
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + path })))[0]);
        await Until(() => Finished(d), timeoutMs);
        return d;
    }

    [Fact]
    public async Task ParallelRangedTransfersReconstructExactBytes()
    {
        await using var f = await StartAsync();
        var d = await AddAndFinish(f, "/redirect");
        Assert.True(d.Status == "complete", d.Error);
        Assert.True(f.Ranges.Count > 1);
        Assert.Equal(SegmentCount(f), d.Connections);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
    }

    [Fact]
    public async Task PauseThenResumeFromSavedPartialBytes()
    {
        await using var f = await StartAsync(slow: true);
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0];
        var d = Find(f, id);
        await Until(() => d.Downloaded > 150000);
        await f.Engine.ActionAsync(id, "pause");
        Assert.Equal("paused", d.Status);
        Assert.InRange(d.Downloaded, 1, f.Data.Length - 1);
        var prior = f.Ranges.Count;
        await f.Engine.ActionAsync(id, "resume");
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
        Assert.Null(d.Notice);
        Assert.Contains(f.Ranges.Skip(prior), r => r.Start % (f.Data.Length / d.Segments.Count) != 0);
    }

    [Fact]
    public async Task RestartRecoversPausedOffsetsFromDiskFiles()
    {
        await using var f = await StartAsync(slow: true);
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0];
        await Until(() => f.Engine.Downloads[0].Downloaded > 100000);
        await f.Engine.DisposeAsync();
        await using var restored = await DownloadEngine.StartAsync(f.StateDir, f.DownloadsDir, Tools, Tick);
        Assert.Equal("paused", restored.Downloads[0].Status);
        await restored.ActionAsync(id, "resume");
        await Until(() => Finished(restored.Downloads[0]));
        var d = restored.Downloads[0];
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
    }

    [Fact]
    public async Task ResumeExplainsRestartWhenFileChanged()
    {
        await using var f = await StartAsync(slow: true);
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0];
        var d = Find(f, id);
        await Until(() => d.Downloaded > 150000);
        await f.Engine.ActionAsync(id, "pause");
        f.Etag = "\"fixture-2\"";
        await f.Engine.ActionAsync(id, "resume");
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal("The file changed on the server; restarted from the beginning.", d.Notice);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
        Assert.Contains("changed on the server", f.Engine.Snapshot().GetProperty("downloads")[0].GetProperty("notice").GetString());
    }

    [Fact]
    public async Task ResumeExplainsRestartWhenServerDoesNotSupportRanges()
    {
        await using var f = await StartAsync(slow: true);
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/plain" })))[0];
        var d = Find(f, id);
        await Until(() => d.Downloaded > 150000);
        await f.Engine.ActionAsync(id, "pause");
        await f.Engine.ActionAsync(id, "resume");
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal("The server does not support resuming; restarted from the beginning.", d.Notice);
    }

    [Fact]
    public async Task ServerIgnoringRangesFallsBackToFullResponse()
    {
        await using var f = await StartAsync();
        var d = await AddAndFinish(f, "/ignore-range");
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal(1, d.Connections);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
    }

    [Fact]
    public async Task Http416OnRangedRequestRetriesAsOnePlainGet()
    {
        int ranged = 0, plain = 0;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET") return false;
            if (req.Headers.ContainsKey("range"))
            {
                Interlocked.Increment(ref ranged);
                await res.WriteHeadAsync(416, Empty());
                return true;
            }
            Interlocked.Increment(ref plain);
            return false;
        });
        var d = await AddAndFinish(f, "/file.bin");
        Assert.True(d.Status == "complete", d.Error);
        Assert.True(ranged > 0);
        Assert.Equal(1, plain);
        Assert.Equal(1, d.Connections);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
    }

    [Fact]
    public async Task ConnectionLimitedHostsRestartOnceAndRememberOneConnection()
    {
        var sync = new object();
        int active = 0, rejected = 0, fullRangeRestarts = 0;
        var firstComplete = false;
        var rangesByPath = new ConcurrentDictionary<string, ConcurrentQueue<(long, long)>>();
        byte[] data = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            var (start, end) = Range(req);
            rangesByPath.GetOrAdd(req.Path, _ => new()).Enqueue((start, end));
            bool reject, limited;
            lock (sync)
            {
                limited = !firstComplete && req.Path == "/file.bin";
                reject = limited && active >= 2;
                if (reject) rejected++;
                else
                {
                    if (limited && start == 0 && end == data.Length - 1) fullRangeRestarts++;
                    active++;
                }
            }
            if (reject) { await res.WriteHeadAsync(403, Empty()); return true; }
            var released = false;
            try
            {
                await res.WriteHeadAsync(206, Partial(start, end, data.Length));
                if (!limited) { await res.WriteAsync(data.AsMemory((int)start, (int)(end - start + 1))); return true; }
                // Free the slot before the last chunk, so the client cannot finish before the server counts it free.
                var last = Math.Max(start, end - 16383);
                await Trickle(res, data, start, last - 1, 16384, 5);
                lock (sync) { active--; released = true; }
                await res.WriteAsync(data.AsMemory((int)last, (int)(end - last + 1)));
                return true;
            }
            finally { if (!released) lock (sync) active--; }
        });
        data = f.Data;

        var first = await AddAndFinish(f, "/file.bin");
        Assert.True(first.Status == "complete", first.Error);
        Assert.True(rejected > 0, "fixture must reject excess parallel connections");
        Assert.Equal(1, fullRangeRestarts);
        Assert.Equal(1, first.Connections);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(first.Path!, Ct)));

        lock (sync) firstComplete = true;
        var second = await AddAndFinish(f, "/second.bin");
        Assert.True(second.Status == "complete", second.Error);
        Assert.Equal(1, second.Connections);
        Assert.Equal(new[] { (0L, (long)f.Data.Length - 1) }, rangesByPath["/second.bin"].ToArray());
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(second.Path!, Ct)));

        var otherRanges = new ConcurrentQueue<(long, long)>();
        await using var other = TestServer.Start(async (req, res) =>
        {
            try
            {
                if (req.Method == "HEAD")
                {
                    await res.WriteHeadAsync(200, new Dictionary<string, string> { ["accept-ranges"] = "bytes", ["content-length"] = data.Length.ToString() });
                    return;
                }
                var (start, end) = Range(req);
                otherRanges.Enqueue((start, end));
                await res.WriteHeadAsync(206, Partial(start, end, data.Length));
                await res.WriteAsync(data.AsMemory((int)start, (int)(end - start + 1)));
            }
            catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException) { }
        });
        var third = Find(f, (await f.Engine.AddAsync(Json(new { url = other.Url + "/third.bin" })))[0]);
        await Until(() => Finished(third));
        Assert.True(third.Status == "complete", third.Error);
        Assert.True(third.Connections > 1);
        Assert.True(otherRanges.Count > 1, "a different origin must keep configured concurrency");
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(third.Path!, Ct)));
    }

    [Fact]
    public async Task AdaptiveRestartHonoursFinalRetryAfter()
    {
        var sync = new object();
        var statuses = new HashSet<int>();
        var statusByRange = new Dictionary<string, int>();
        long lastRejectedAt = 0, fullRangeStartedAt = 0;
        var clock = Stopwatch.StartNew();
        byte[] data = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            var (start, end) = Range(req);
            if (start == 0 && end == data.Length - 1)
            {
                lock (sync) fullRangeStartedAt = clock.ElapsedMilliseconds;
                await res.WriteHeadAsync(206, Partial(start, end, data.Length));
                await res.WriteAsync(data);
                return true;
            }
            if (start != 0)
            {
                int status;
                lock (sync)
                {
                    if (!statusByRange.TryGetValue(req.Headers["range"], out status))
                        statusByRange[req.Headers["range"]] = status = statusByRange.Count % 2 == 1 ? 429 : 503;
                    statuses.Add(status);
                    lastRejectedAt = clock.ElapsedMilliseconds;
                }
                await res.WriteHeadAsync(status, Empty(new() { ["retry-after"] = "1" }));
                return true;
            }
            await res.WriteHeadAsync(206, Partial(start, end, data.Length));
            await Trickle(res, data, start, end, 8192, 60);
            return true;
        });
        data = f.Data;
        var d = await AddAndFinish(f, "/file.bin", 20000);
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal(new[] { 429, 503 }, statuses.Order().ToArray());
        Assert.True(fullRangeStartedAt - lastRejectedAt >= 900, $"adaptive retry waited {fullRangeStartedAt - lastRejectedAt}ms");
        Assert.Equal(1, d.Connections);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
    }

    [Fact]
    public async Task RangesOnlyFromByteZeroRestartAsOneFullRequest()
    {
        int fullRangeRestarts = 0, plain = 0, rejected = 0;
        byte[] data = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET") return false;
            if (!req.Headers.ContainsKey("range")) { Interlocked.Increment(ref plain); return false; }
            var (start, end) = Range(req);
            if (start != 0) { Interlocked.Increment(ref rejected); await res.WriteHeadAsync(403, Empty()); return true; }
            if (end == data.Length - 1) Interlocked.Increment(ref fullRangeRestarts);
            await res.WriteHeadAsync(206, Partial(start, end, data.Length));
            await res.WriteAsync(data.AsMemory((int)start, (int)(end - start + 1)));
            return true;
        });
        data = f.Data;
        var d = await AddAndFinish(f, "/file.bin");
        Assert.True(d.Status == "complete", d.Error);
        Assert.True(rejected > 0);
        Assert.Equal(1, fullRangeRestarts);
        Assert.Equal(0, plain);
        Assert.Equal(1, d.Connections);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
    }

    [Fact]
    public async Task RangeRequiredServerRejectsNonzeroStartWith416()
    {
        int fullRangeRestarts = 0, plain = 0;
        byte[] data = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET") return false;
            if (!req.Headers.ContainsKey("range")) { Interlocked.Increment(ref plain); await res.WriteHeadAsync(403, Empty()); return true; }
            var (start, end) = Range(req);
            if (start != 0) { await res.WriteHeadAsync(416, Empty(new() { ["content-range"] = $"bytes */{data.Length}" })); return true; }
            if (end == data.Length - 1) Interlocked.Increment(ref fullRangeRestarts);
            await res.WriteHeadAsync(206, Partial(start, end, data.Length));
            await res.WriteAsync(data.AsMemory((int)start, (int)(end - start + 1)));
            return true;
        });
        data = f.Data;
        var d = await AddAndFinish(f, "/file.bin");
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal(1, fullRangeRestarts);
        Assert.Equal(0, plain);
        Assert.Equal(1, d.Connections);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
    }

    [Fact]
    public async Task FailedOneConnectionRestartSurfacesHttpError()
    {
        var fullRangeAttempts = 0;
        byte[] data = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            var (start, end) = Range(req);
            if (start == 0 && end != data.Length - 1)
            {
                await res.WriteHeadAsync(206, Partial(start, end, data.Length));
                await res.WriteAsync(data.AsMemory((int)start, (int)(end - start + 1)));
                return true;
            }
            if (start == 0) Interlocked.Increment(ref fullRangeAttempts);
            await res.WriteHeadAsync(403, Empty());
            return true;
        });
        data = f.Data;
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0]);
        await Until(() => d.Status == "error");
        Assert.Contains("HTTP 403", d.Error);
        Assert.Equal(1, fullRangeAttempts);
        Assert.Null(d.Path);
        Assert.Empty(Outputs(f));
    }

    [Fact]
    public async Task CancellingAdaptiveRestartRemovesPartialOutput()
    {
        var fullRangeStarted = false;
        byte[] data = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            var (start, end) = Range(req);
            if (start != 0) { await res.WriteHeadAsync(403, Empty()); return true; }
            await res.WriteHeadAsync(206, Partial(start, end, data.Length));
            if (end != data.Length - 1) { await res.WriteAsync(data.AsMemory((int)start, (int)(end - start + 1))); return true; }
            Volatile.Write(ref fullRangeStarted, true);
            await Trickle(res, data, 0, end, 16384, 5);
            return true;
        });
        data = f.Data;
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0];
        var d = Find(f, id);
        await Until(() => Volatile.Read(ref fullRangeStarted) && d.Segments.Count == 1 && d.Downloaded > 100000);
        await f.Engine.ActionAsync(id, "cancel");
        Assert.Equal("cancelled", d.Status);
        Assert.Null(d.Path);
        Assert.False(Directory.Exists(Path.Combine(f.StateDir, "parts", id)));
        Assert.Empty(Outputs(f));
    }

    [Fact]
    public async Task PermanentHttpFailuresOnRangesDoNotRetry()
    {
        var requests = new ConcurrentDictionary<string, int>();
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            requests.AddOrUpdate(req.Headers["range"], 1, (_, n) => n + 1);
            await res.WriteHeadAsync(403, Empty());
            return true;
        });
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0]);
        await Until(() => d.Status == "error");
        Assert.Contains("HTTP 403", d.Error);
        Assert.Equal(SegmentCount(f), requests.Count);
        Assert.All(requests.Values, n => Assert.Equal(1, n));
        Assert.False(requests.ContainsKey($"bytes=0-{f.Data.Length - 1}"), "all-403 failures must not be mistaken for a connection limit");
    }

    [Fact]
    public async Task Status503WithRetryAfterWaitsThenCompletes()
    {
        var sync = new object();
        string? failed = null;
        long failedAt = 0, retriedAt = 0;
        var clock = Stopwatch.StartNew();
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            bool fail;
            lock (sync)
            {
                fail = failed is null;
                if (fail) { failed = req.Headers["range"]; failedAt = clock.ElapsedMilliseconds; }
                else if (req.Headers["range"] == failed && retriedAt == 0) retriedAt = clock.ElapsedMilliseconds;
            }
            if (!fail) return false;
            await res.WriteHeadAsync(503, Empty(new() { ["retry-after"] = "1" }));
            return true;
        });
        var d = await AddAndFinish(f, "/file.bin");
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
        Assert.True(retriedAt - failedAt >= 900, $"retried after {retriedAt - failedAt}ms");
    }

    [Fact]
    public async Task LongServerCooldownStopsWithoutEarlyRetry()
    {
        var requests = new ConcurrentDictionary<string, int>();
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            requests.AddOrUpdate(req.Headers["range"], 1, (_, n) => n + 1);
            await res.WriteHeadAsync(429, Empty(new() { ["retry-after"] = "120" }));
            return true;
        });
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0]);
        await Until(() => d.Status == "error");
        Assert.Equal("The server requested a longer cooldown. Retry after 120 seconds. Partial data has been kept.", d.Error);
        Assert.NotEmpty(requests);
        Assert.All(requests.Values, n => Assert.Equal(1, n));
        Assert.Null(d.Path);
    }

    [Fact]
    public async Task CancelInterruptsRetryAfterWait()
    {
        var throttled = false;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            Volatile.Write(ref throttled, true);
            await res.WriteHeadAsync(429, Empty(new() { ["retry-after"] = "30" }));
            return true;
        });
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0];
        var d = Find(f, id);
        await Until(() => Volatile.Read(ref throttled) && d.Status == "downloading");
        await Task.Delay(100, Ct);
        var watch = Stopwatch.StartNew();
        await f.Engine.ActionAsync(id, "cancel");
        Assert.Equal("cancelled", d.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"cancel took {watch.Elapsed}");
    }

    // Port of heldFallbackBody: hold the full 200 response until every sibling range worker has been
    // served its 403, so a mixed-outcome test cannot pass on siblings aborted before requesting. On the
    // deadline the headers go out and the connection is cut instead of the body being released.
    private sealed class Barrier { public int SiblingsForbidden; public int ExpectedSiblings; }

    private static async Task HeldFallbackBody(byte[] data, TestResponse res, Barrier state)
    {
        var deadline = Stopwatch.StartNew();
        while (Volatile.Read(ref state.SiblingsForbidden) < state.ExpectedSiblings)
        {
            if (deadline.ElapsedMilliseconds > 2000)
            {
                await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = data.Length.ToString() });
                await Task.Delay(100);
                res.Abort();
                return;
            }
            await Task.Delay(5);
        }
        await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = data.Length.ToString() });
        await res.WriteAsync(data);
    }

    private static Func<TestRequest, TestResponse, Task<bool>> FallbackServer(Func<byte[]> data, Barrier state, Action onFull) => async (req, res) =>
    {
        if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
        if (Range(req).Start == 0) { onFull(); await HeldFallbackBody(data(), res, state); return true; }
        Interlocked.Increment(ref state.SiblingsForbidden);
        await res.WriteHeadAsync(403, Empty());
        return true;
    };

    [Fact]
    public async Task FullResponseFallbackCompletesWhenSiblingsFail()
    {
        var state = new Barrier();
        var fullResponses = 0;
        byte[] data = null!;
        await using var f = await StartAsync(intercept: FallbackServer(() => data, state, () => Interlocked.Increment(ref fullResponses)));
        data = f.Data;
        state.ExpectedSiblings = SegmentCount(f) - 1;
        Assert.True(state.ExpectedSiblings > 0);
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0];
        var d = Find(f, id);
        await Until(() => Finished(d));
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal(1, fullResponses);
        Assert.Equal(state.ExpectedSiblings, state.SiblingsForbidden);
        Assert.Equal(1, d.Connections);
        Assert.Null(d.Error);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
        await Until(() => !Directory.Exists(Path.Combine(f.StateDir, "parts", id)));
    }

    [Fact]
    public async Task FallbackBodyHeldForMissingSiblingIsDestroyedOnDeadline()
    {
        var state = new Barrier();
        var fullResponses = 0;
        byte[] data = null!;
        await using var f = await StartAsync(intercept: FallbackServer(() => data, state, () => Interlocked.Increment(ref fullResponses)));
        data = f.Data;
        // One more sibling failure than the segments can produce: the barrier must time out and cut the response.
        state.ExpectedSiblings = SegmentCount(f);
        var watch = Stopwatch.StartNew();
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0]);
        await Until(() => d.Status == "error");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), $"held fallback took {watch.Elapsed} to fail");
        Assert.Contains("aborted", d.Error);
        Assert.Equal(1, fullResponses);
        Assert.Equal(state.ExpectedSiblings - 1, state.SiblingsForbidden);
        Assert.Null(d.Path);
        Assert.Empty(Outputs(f));
    }

    [Fact]
    public async Task CancellingWhileFallbackStreamsLeavesNoCompletedFile()
    {
        byte[] data = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            if (Range(req).Start != 0) { await res.WriteHeadAsync(403, Empty()); return true; }
            await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = data.Length.ToString() });
            await Trickle(res, data, 0, data.Length - 1, 16384, 5);
            return true;
        });
        data = f.Data;
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0];
        var d = Find(f, id);
        await Until(() => d.Downloaded > 100000);
        await f.Engine.ActionAsync(id, "cancel");
        Assert.Equal("cancelled", d.Status);
        Assert.Null(d.Path);
        Assert.False(Directory.Exists(Path.Combine(f.StateDir, "parts", id)));
        Assert.Empty(Outputs(f));
    }

    [Fact]
    public async Task TruncatedFullResponseFallbackFails()
    {
        byte[] data = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET") return false;
            if (req.Headers.ContainsKey("range")) { await res.WriteHeadAsync(416, Empty()); return true; }
            // Advertise the full length, then close the connection halfway through.
            await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = data.Length.ToString() });
            await res.WriteAsync(data.AsMemory(0, data.Length >> 1));
            return true;
        });
        data = f.Data;
        var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0]);
        await Until(() => d.Status == "error");
        Assert.Contains("aborted", d.Error);
        Assert.Null(d.Path);
        Assert.Empty(Outputs(f));
    }

    [Fact]
    public async Task RestartingMidFallbackDiscardsPartialBody()
    {
        var slow = true;
        byte[] data = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET") return false;
            if (req.Headers.ContainsKey("range")) { await res.WriteHeadAsync(416, Empty()); return true; }
            await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = data.Length.ToString() });
            if (!Volatile.Read(ref slow)) await res.WriteAsync(data);
            else await Trickle(res, data, 0, data.Length - 1, 16384, 5);
            return true;
        });
        data = f.Data;
        var id = (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0];
        await Until(() => f.Engine.Downloads[0].Downloaded > 100000);
        await f.Engine.ActionAsync(id, "pause");
        Assert.Equal("paused", f.Engine.Downloads[0].Status);
        Assert.InRange(f.Engine.Downloads[0].Downloaded, 1, f.Data.Length - 1);
        await f.Engine.DisposeAsync();
        Volatile.Write(ref slow, false);
        await using var restored = await DownloadEngine.StartAsync(f.StateDir, f.DownloadsDir, Tools, Tick);
        Assert.Equal("paused", restored.Downloads[0].Status);
        await restored.ActionAsync(id, "resume");
        await Until(() => Finished(restored.Downloads[0]));
        var d = restored.Downloads[0];
        Assert.True(d.Status == "complete", d.Error);
        Assert.Equal("The file changed on the server; restarted from the beginning.", d.Notice);
        Assert.Equal(Digest(f.Data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
    }

    [Fact]
    public async Task PlainFallbackAfterCrossOriginRedirectNeverForwardsCredentials()
    {
        var data = System.Security.Cryptography.RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 37);
        var credentials = new Dictionary<string, string>
        {
            ["cookie"] = "session=synthetic-fixture", ["authorization"] = "Bearer synthetic-fixture",
            ["origin"] = "https://origin-a.example", ["referer"] = "https://origin-a.example/private?page=1",
        };
        var seen = new ConcurrentDictionary<string, IReadOnlyDictionary<string, string>>();
        var plain = 0;
        await using var target = TestServer.Start(async (req, res) =>
        {
            try
            {
                if (req.Method == "HEAD")
                {
                    seen["head"] = req.Headers;
                    await res.WriteHeadAsync(200, new Dictionary<string, string> { ["accept-ranges"] = "bytes", ["content-length"] = data.Length.ToString(), ["etag"] = "\"two-origin-1\"" });
                    return;
                }
                if (req.Headers.ContainsKey("range")) { seen["ranged"] = req.Headers; await res.WriteHeadAsync(416, Empty()); return; }
                Interlocked.Increment(ref plain);
                seen["plain"] = req.Headers;
                await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = data.Length.ToString() });
                await res.WriteAsync(data);
            }
            catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException) { }
        });
        var atRedirector = new ConcurrentQueue<IReadOnlyDictionary<string, string>>();
        await using var redirector = TestServer.Start(async (req, res) =>
        {
            atRedirector.Enqueue(req.Headers);
            await res.WriteHeadAsync(302, new Dictionary<string, string> { ["location"] = target.Url + "/file.bin", ["content-length"] = "0" });
        });
        var root = Directory.CreateTempSubdirectory("awesome-download-two-origin-test-").FullName;
        try
        {
            await using (var engine = await DownloadEngine.StartAsync(Path.Combine(root, "state"), Path.Combine(root, "downloads"), Tools, Tick))
            {
                await engine.AddAsync(Json(new { url = redirector.Url + "/file.bin", headers = credentials }));
                var d = engine.Downloads[0];
                await Until(() => Finished(d));
                Assert.True(d.Status == "complete", d.Error);
                Assert.Equal(Digest(data), Digest(await File.ReadAllBytesAsync(d.Path!, Ct)));
            }
            Assert.NotEmpty(atRedirector);
            Assert.All(atRedirector, h => { Assert.Equal(credentials["authorization"], h["authorization"]); Assert.Equal(credentials["cookie"], h["cookie"]); });
            Assert.Equal(1, plain);
            foreach (var phase in new[] { "head", "ranged", "plain" })
                foreach (var key in new[] { "authorization", "cookie", "origin", "referer" })
                    Assert.False(seen[phase].ContainsKey(key), $"{phase} request leaked {key} to the redirected origin");
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task FallbackResponseDisposedWhenResettingPartsDirFails()
    {
        FileStream? held = null;
        var closed = false;
        string partsRoot = null!;
        await using var f = await StartAsync(intercept: async (req, res) =>
        {
            if (req.Method != "GET" || !req.Headers.ContainsKey("range")) return false;
            if (Range(req).Start != 0) { await res.WriteHeadAsync(403, Empty()); return true; }
            // A file held open without delete sharing makes the fallback's parts-directory reset fail.
            var dir = Directory.GetDirectories(partsRoot).Single();
            held = new FileStream(Path.Combine(dir, "held.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            await res.WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = (1L << 30).ToString() });
            var chunk = new byte[65536];
            var watch = Stopwatch.StartNew();
            try
            {
                while (watch.Elapsed < TimeSpan.FromSeconds(10)) { await res.WriteAsync(chunk); await Task.Delay(2); }
            }
            catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException) { Volatile.Write(ref closed, true); }
            return true;
        });
        partsRoot = Path.Combine(f.StateDir, "parts");
        try
        {
            var d = Find(f, (await f.Engine.AddAsync(Json(new { url = f.Url + "/file.bin" })))[0]);
            await Until(() => d.Status == "error");
            Assert.Contains("held.lock", d.Error);
            await Until(() => Volatile.Read(ref closed), 8000);
        }
        finally { held?.Dispose(); }
    }
}
