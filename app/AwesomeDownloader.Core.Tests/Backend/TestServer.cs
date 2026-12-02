using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed record TestRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body);

public sealed class TestResponse(Socket socket)
{
    private bool _headWritten;

    public async Task WriteHeadAsync(int status, IDictionary<string, string>? headers = null)
    {
        var sb = new StringBuilder($"HTTP/1.1 {status} X\r\n");
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) sb.Append(k).Append(": ").Append(v).Append("\r\n");
        sb.Append("connection: close\r\n\r\n");
        _headWritten = true;
        await socket.SendAsync(Encoding.ASCII.GetBytes(sb.ToString()));
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data) => await socket.SendAsync(data);

    public void Abort()
    {
        socket.LingerState = new LingerOption(true, 0);
        socket.Close();
    }

    internal Task EnsureHeadAsync() => _headWritten ? Task.CompletedTask : WriteHeadAsync(200, new Dictionary<string, string> { ["content-length"] = "0" });
}

public sealed class TestServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<TestRequest, TestResponse, Task> _handler;
    private readonly Task _loop;
    private Exception? _handlerError;

    private TestServer(Func<TestRequest, TestResponse, Task> handler)
    {
        _handler = handler;
        _listener.Start();
        _loop = Task.Run(AcceptLoop);
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public static TestServer Start(Func<TestRequest, TestResponse, Task> handler) => new(handler);

    private async Task AcceptLoop()
    {
        try
        {
            while (true)
            {
                var socket = await _listener.AcceptSocketAsync(_cts.Token);
                _ = Task.Run(() => Serve(socket));
            }
        }
        catch { }
    }

    private async Task Serve(Socket socket)
    {
        try
        {
            var buf = new byte[16384];
            var len = 0;
            while (!Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n"))
            {
                var n = await socket.ReceiveAsync(buf.AsMemory(len), _cts.Token);
                if (n == 0) return;
                len += n;
            }
            var lines = Encoding.ASCII.GetString(buf, 0, len).Split("\r\n");
            var first = lines[0].Split(' ');
            var headers = new Dictionary<string, string>();
            foreach (var line in lines.Skip(1).TakeWhile(l => l.Length > 0))
            {
                var i = line.IndexOf(':');
                headers[line[..i].ToLowerInvariant()] = line[(i + 1)..].Trim();
            }
            var headerEnd = buf.AsSpan(0, len).IndexOf("\r\n\r\n"u8) + 4;
            var body = new byte[headers.TryGetValue("content-length", out var cl) ? int.Parse(cl) : 0];
            var have = Math.Min(len - headerEnd, body.Length);
            buf.AsSpan(headerEnd, have).CopyTo(body);
            while (have < body.Length)
            {
                var n = await socket.ReceiveAsync(body.AsMemory(have), _cts.Token);
                if (n == 0) return;
                have += n;
            }
            var res = new TestResponse(socket);
            try { await _handler(new TestRequest(first[0], first[1], headers, body), res); }
            catch (Exception e)
            {
                Interlocked.CompareExchange(ref _handlerError, e, null);
                throw;
            }
            await res.EnsureHeadAsync();
            socket.Shutdown(SocketShutdown.Both);
        }
        catch { }
        finally { socket.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        await _loop;
        if (_handlerError is { } e) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw();
    }
}
