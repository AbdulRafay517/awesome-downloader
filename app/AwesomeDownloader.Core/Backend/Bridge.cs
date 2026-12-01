using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwesomeDownloader.Core.Backend;

// Loopback HTTP/1.1 subset for the browser native host. Any local process (and, via DNS rebinding, a web page)
// can reach 127.0.0.1, so every request needs the exact Host, no Origin, and the bearer token from bridge.json.
public sealed class Bridge : IAsyncDisposable
{
    private const int MaxHead = 16 * 1024;
    private const int MaxBody = 1024 * 1024;
    private const int MaxConnections = 16;
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LingerTimeout = TimeSpan.FromSeconds(1);
    private static readonly byte[] HeadEnd = "\r\n\r\n"u8.ToArray();
    // Browser callers cannot select filesystem destinations or arbitrary app actions (bridge.mjs payload).
    private static readonly string[] Forwarded = ["url", "youtubeFormat", "sabr", "audioUrl", "outputFormat", "urls", "filename", "referer", "headers"];

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private readonly string _configPath;
    private readonly string _token;
    private readonly byte[] _expectedAuth;
    private readonly string _expectedHost;
    private readonly Func<JsonElement, Task<string[]>> _onDownload;
    private readonly YouTubeService _youtube;
    private Task _loop = Task.CompletedTask;
    private int _disposed;

    public int Port { get; }

    private Bridge(TcpListener listener, string configPath, Func<JsonElement, Task<string[]>> onDownload, YouTubeService youtube)
    {
        _listener = listener;
        _configPath = configPath;
        _onDownload = onDownload;
        _youtube = youtube;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _expectedAuth = Encoding.Latin1.GetBytes($"Bearer {_token}");
        _expectedHost = $"127.0.0.1:{Port}";
    }

    public static async Task<Bridge> StartAsync(string dataDirectory, int port, Func<JsonElement, Task<string[]>> onDownload, YouTubeService youtube)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var bridge = new Bridge(listener, Path.Combine(dataDirectory, "bridge.json"), onDownload, youtube);
        try
        {
            Directory.CreateDirectory(dataDirectory);
            // ponytail: no 0600 equivalent on Windows; the data dir lives under the user profile.
            // Atomic: the native host polls this file while the app starts.
            await HistoryStore.WriteAtomicAsync(bridge._configPath, new JsonObject { ["port"] = bridge.Port, ["token"] = bridge._token }.ToJsonString());
        }
        catch
        {
            listener.Stop();
            throw;
        }
        bridge._loop = Task.Run(bridge.AcceptLoop);
        return bridge;
    }

    private async Task AcceptLoop()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await _listener.AcceptSocketAsync(ct); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException)
            {
                // A persistently failing accept would otherwise spin.
                await Task.Delay(100, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }
            // ponytail: global cap, excess connections are dropped rather than queued.
            if (_connections.Count >= MaxConnections) { socket.Dispose(); continue; }
            var task = Task.Run(() => ServeAsync(socket));
            _connections.TryAdd(task, 0);
            _ = task.ContinueWith(t => { _ = t.Exception; _connections.TryRemove(t, out _); }, TaskScheduler.Default);
        }
    }

    private async Task ServeAsync(Socket socket)
    {
        using var _ = socket;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        read.CancelAfter(HeadersTimeout);
        var started = Environment.TickCount64;
        try
        {
            var (status, data) = await HandleAsync(socket, read, started);
            var body = Encoding.UTF8.GetBytes(data.ToJsonString());
            var head = $"HTTP/1.1 {status} {Reason(status)}\r\ncontent-type: application/json\r\ncache-control: no-store\r\ncontent-length: {body.Length}\r\nconnection: close\r\n\r\n";
            await socket.SendAsync(Encoding.ASCII.GetBytes(head), _cts.Token);
            await socket.SendAsync(body, _cts.Token);
            socket.Shutdown(SocketShutdown.Send);
            // Drain what the client still sends so closing does not reset the connection before it reads the response.
            using var linger = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            linger.CancelAfter(LingerTimeout);
            var sink = new byte[4096];
            while (await socket.ReceiveAsync(sink, linger.Token) > 0) { }
        }
        // A timed-out, aborted or disconnected client, or shutdown: just close.
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException or IOException) { }
    }

    private async Task<(int, JsonObject)> HandleAsync(Socket socket, CancellationTokenSource read, long started)
    {
        var buffer = new byte[MaxHead];
        var length = 0;
        int end;
        while ((end = buffer.AsSpan(0, length).IndexOf(HeadEnd)) < 0)
        {
            if (length == buffer.Length) return Error(431, "Request too large.");
            var n = await socket.ReceiveAsync(buffer.AsMemory(length), read.Token);
            if (n == 0) throw new IOException("Client closed the connection.");
            length += n;
        }
        if (ParseHead(Encoding.Latin1.GetString(buffer, 0, end)) is not var (method, target, headers)) return Error(400, "Bad request.");

        // Browser pages cannot submit requests: no CORS and explicit origin rejection.
        if (headers.ContainsKey("origin") || headers.GetValueOrDefault("host") != _expectedHost) return Error(403, "Forbidden origin or host.");
        if (!CryptographicOperations.FixedTimeEquals(Encoding.Latin1.GetBytes(headers.GetValueOrDefault("authorization", "")), _expectedAuth)) return Error(401, "Unauthorized.");
        if (method == "GET" && target == "/health") return (200, new JsonObject { ["ok"] = true, ["version"] = "0.1.0" });
        if (method != "POST" || target is not ("/downloads" or "/formats")) return Error(404, "Not found.");
        if (!headers.GetValueOrDefault("content-type", "").StartsWith("application/json", StringComparison.Ordinal)) return Error(415, "JSON required.");
        if (!headers.TryGetValue("content-length", out var declared)) return Error(411, "Length required.");
        if (headers.ContainsKey("transfer-encoding") || declared.Length is 0 or > 10 || !declared.All(char.IsAsciiDigit)) return Error(400, "Bad request.");
        var size = long.Parse(declared);
        if (size > MaxBody) return Error(413, "Request too large.");

        var body = new byte[size];
        var have = (int)Math.Min(size, length - end - HeadEnd.Length);
        buffer.AsSpan(end + HeadEnd.Length, have).CopyTo(body);
        read.CancelAfter(RequestTimeout - TimeSpan.FromMilliseconds(Environment.TickCount64 - started));
        while (have < size)
        {
            var n = await socket.ReceiveAsync(body.AsMemory(have), read.Token);
            if (n == 0) throw new IOException("Client closed the connection.");
            have += n;
        }

        try
        {
            var parsed = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
            if (target == "/formats")
            {
                var url = parsed["url"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
                var items = await _youtube.FormatsAsync(url, _cts.Token);
                return (200, new JsonObject { ["ok"] = true, ["items"] = new JsonArray([.. items]) });
            }
            var payload = new JsonObject();
            foreach (var name in Forwarded)
                if (parsed.TryGetPropertyValue(name, out var value)) payload[name] = value?.DeepClone();
            payload["startNow"] = parsed["startNow"]?.GetValueKind() == JsonValueKind.True;
            var ids = await _onDownload(JsonSerializer.SerializeToElement(payload)).WaitAsync(_cts.Token);
            return (201, new JsonObject { ["ok"] = true, ["ids"] = new JsonArray([.. ids.Select(id => (JsonNode?)id)]) });
        }
        catch (Exception e) when (!(e is OperationCanceledException && _cts.IsCancellationRequested))
        {
            return Error(e is YouTubeException { StatusCode: 429 or 422 } y ? y.StatusCode : 400, e.Message);
        }
    }

    private static (string Method, string Target, Dictionary<string, string> Headers)? ParseHead(string head)
    {
        var lines = head.Split("\r\n");
        // Bare CR/LF and other controls are how request smuggling starts; only tabs are allowed (as whitespace).
        if (lines.Any(line => line.Any(c => char.IsControl(c) && c != '\t'))) return null;
        var start = lines[0].Split(' ');
        if (start.Length != 3 || start[0].Length == 0 || !start[1].StartsWith('/') || start[2] is not ("HTTP/1.1" or "HTTP/1.0")) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || line.AsSpan(0, colon).ContainsAny(" \t")) return null;
            // Duplicates (two Hosts, two Content-Lengths) are ambiguous; refuse them all.
            if (!headers.TryAdd(line[..colon], line[(colon + 1)..].Trim(' ', '\t'))) return null;
        }
        return (start[0], start[1], headers);
    }

    private static (int, JsonObject) Error(int status, string message) => (status, new JsonObject { ["error"] = message });

    private static string Reason(int status) => status switch
    {
        200 => "OK", 201 => "Created", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found",
        411 => "Length Required", 413 => "Content Too Large", 415 => "Unsupported Media Type", 422 => "Unprocessable Content",
        429 => "Too Many Requests", 431 => "Request Header Fields Too Large", _ => "",
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await _cts.CancelAsync();
        _listener.Stop();
        await _loop;
        // Cleanup below must run even if a connection task faulted (each fault is observed by its continuation).
        await Task.WhenAll(_connections.Keys).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _cts.Dispose();
        try
        {
            if (JsonNode.Parse(await File.ReadAllTextAsync(_configPath))?["token"]?.GetValue<string>() == _token) File.Delete(_configPath);
        }
        // Missing or replaced by someone else's (possibly unreadable) file: not ours to delete.
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException or InvalidOperationException) { }
    }
}
