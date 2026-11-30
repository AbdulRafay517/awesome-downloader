using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using AwesomeDownloader.Core;

namespace AwesomeDownloader.Core.Tests;

public class SidecarClientTests
{
    // Pipes stand in for the child process: the fake sidecar reads requests and writes responses.
    private sealed class Fake : IAsyncDisposable
    {
        private readonly Pipe _requests = new();
        private readonly Pipe _responses = new();
        private readonly StreamReader _requestReader;
        private readonly Stream _responseWriter;

        public SidecarClient Client { get; }

        public Fake()
        {
            _requestReader = new StreamReader(_requests.Reader.AsStream(), Encoding.UTF8);
            _responseWriter = _responses.Writer.AsStream();
            Client = new SidecarClient(_requests.Writer.AsStream(), _responses.Reader.AsStream());
        }

        public async Task<JsonElement> ReadRequestAsync()
        {
            var line = await _requestReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return JsonDocument.Parse(line!).RootElement.Clone();
        }

        public async Task SendAsync(string line)
        {
            await _responseWriter.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
            await _responseWriter.FlushAsync();
        }

        public Task EndAsync() => _responses.Writer.CompleteAsync().AsTask();

        public async ValueTask DisposeAsync()
        {
            await _responses.Writer.CompleteAsync();
            await _requests.Writer.CompleteAsync();
        }
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task CallAsync_matches_responses_by_id_out_of_order()
    {
        await using var fake = new Fake();
        var first = fake.Client.CallAsync("a");
        var r1 = await fake.ReadRequestAsync();
        var second = fake.Client.CallAsync("b");
        var r2 = await fake.ReadRequestAsync();
        Assert.Equal(1, r1.GetProperty("id").GetInt32());
        Assert.Equal(2, r2.GetProperty("id").GetInt32());
        Assert.Equal(JsonValueKind.Null, r1.GetProperty("params").ValueKind);

        await fake.SendAsync("""{"id":2,"result":"two"}""");
        await fake.SendAsync("""{"id":1,"result":"one"}""");

        Assert.Equal("one", (await first.WaitAsync(Wait)).GetString());
        Assert.Equal("two", (await second.WaitAsync(Wait)).GetString());
    }

    [Fact]
    public async Task CallAsync_throws_SidecarException_with_sidecar_message()
    {
        await using var fake = new Fake();
        var call = fake.Client.CallAsync("missing");
        await fake.ReadRequestAsync();
        await fake.SendAsync("""{"id":1,"error":{"message":"Download not found."}}""");

        var ex = await Assert.ThrowsAsync<SidecarException>(() => call.WaitAsync(Wait));
        Assert.Equal("Download not found.", ex.Message);
    }

    [Fact]
    public async Task Change_event_deserializes_snapshot()
    {
        await using var fake = new Fake();
        var got = new TaskCompletionSource<Snapshot>();
        fake.Client.Changed += s => got.TrySetResult(s);

        await fake.SendAsync("""{"event":"change","data":{"downloads":[{"id":"a","status":"downloading","total":10,"downloaded":5,"createdAt":"2026-01-01T00:00:00.000Z","needsReview":false}],"settings":{"defaultDirectory":"C:\\d","maxConcurrent":3},"integration":{"port":null,"browsers":[]}}}""");

        var snap = await got.Task.WaitAsync(Wait);
        Assert.Equal(10, snap.Downloads[0].Total);
        Assert.Equal(2026, snap.Downloads[0].CreatedAt!.Value.Year);
        Assert.Equal(3, snap.Settings.MaxConcurrent);
        Assert.False(snap.Settings.HideCompletionDialog);
    }

    [Fact]
    public async Task Ready_completes_on_ready_event()
    {
        await using var fake = new Fake();
        Assert.False(fake.Client.Ready.IsCompleted);
        await fake.SendAsync("""{"event":"ready"}""");
        await fake.Client.Ready.WaitAsync(Wait);
    }

    [Fact]
    public async Task Pending_calls_fail_when_stream_ends()
    {
        await using var fake = new Fake();
        var call = fake.Client.CallAsync("snapshot");
        await fake.ReadRequestAsync();
        await fake.EndAsync();

        var ex = await Assert.ThrowsAsync<SidecarException>(() => call.WaitAsync(Wait));
        Assert.Equal("The download service stopped.", ex.Message);
    }

    [Fact]
    public async Task Invalid_line_is_ignored_and_reading_continues()
    {
        await using var fake = new Fake();
        var call = fake.Client.CallAsync("x");
        await fake.ReadRequestAsync();
        await fake.SendAsync("not json at all");
        await fake.SendAsync("""{"id":1,"result":7}""");
        Assert.Equal(7, (await call.WaitAsync(Wait)).GetInt32());
    }

    [Fact]
    public async Task Throwing_subscriber_does_not_kill_reader()
    {
        await using var fake = new Fake();
        fake.Client.OpenProgressRequested += _ => throw new InvalidOperationException("boom");
        var call = fake.Client.CallAsync("x");
        await fake.ReadRequestAsync();
        await fake.SendAsync("""{"event":"openProgress","data":{"id":"a"}}""");
        await fake.SendAsync("""{"id":1,"result":1}""");
        Assert.Equal(1, (await call.WaitAsync(Wait)).GetInt32());
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "package.json"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("package.json not found above test assembly");
    }

    [Fact(Timeout = 30000)]
    public async Task Start_runs_real_sidecar_and_shuts_down()
    {
        var root = RepoRoot();
        var node = Path.Combine(root, "build", "runtime", "node.exe");
        var tmp = Path.Combine(Path.GetTempPath(), "ad-sidecar-" + Guid.NewGuid().ToString("N"));
        try
        {
            var launch = new SidecarLaunch(node, Path.Combine(root, "sidecar", "host.mjs"),
                Path.Combine(tmp, "data"), Path.Combine(tmp, "dl"), node, false,
                Path.Combine(tmp, "logs", "sidecar.log"), 0);
            await using var client = SidecarClient.Start(launch);
            var exited = new TaskCompletionSource<int>();
            client.Exited += code => exited.TrySetResult(code);

            await client.Ready.WaitAsync(TimeSpan.FromSeconds(20));
            var snap = await client.CallAsync<Snapshot>("snapshot");
            Assert.Empty(snap.Downloads);

            await client.ShutdownAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, await exited.Task.WaitAsync(Wait));
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch (IOException) { }
        }
    }
}
