using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Win32;

namespace AwesomeDownloader.NativeMessaging;

public sealed record BridgeConfig(int Port, string Token);

// Port of integration/native-host.cjs. Browser messages are untrusted (page data via the extension): only the
// sanitized fields below ever reach the desktop bridge, and stdout carries nothing but framed messages.
// Regexes are JS-equivalent: ASCII classes (JS \w, \d) and \z (JS $ never matches before a trailing \n).
public static partial class NativeHost
{
    private const int MaxMessage = 1024 * 1024;
    private const int MaxQueue = 32;
    private static readonly string[] AllowedHeaders = ["cookie", "authorization", "user-agent", "origin", "referer"];
    private static readonly string[] YouTubeHosts = ["www.youtube.com", "youtube.com", "m.youtube.com"];
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    // Same data-dir override as the app (AppPaths.DataDir), so a dev/smoke instance and its connector agree.
    public static string DefaultBridgePath => BridgePath(Environment.GetEnvironmentVariable("AWESOME_DOWNLOADER_DATA_DIR"));

    public static string BridgePath(string? dataDirOverride) => Path.Combine(
        dataDirOverride is { Length: > 0 } dir ? dir : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".awesome-downloader"),
        "bridge.json");

    public static IEnumerable<JsonObject> Decode(Stream input)
    {
        var header = new byte[4];
        while (true)
        {
            var read = input.ReadAtLeast(header, 4, throwOnEndOfStream: false);
            if (read == 0) yield break;
            if (read < 4) throw new InvalidDataException("Truncated native message.");
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length is 0 or > MaxMessage) throw new InvalidDataException("Native message size is invalid.");
            var body = new byte[length];
            if (input.ReadAtLeast(body, body.Length, throwOnEndOfStream: false) < body.Length) throw new InvalidDataException("Truncated native message.");
            yield return JsonNode.Parse(body, documentOptions: Strict) as JsonObject ?? throw new InvalidDataException("Native message must be an object.");
        }
    }

    public static byte[] Encode(JsonNode value)
    {
        var body = Encoding.UTF8.GetBytes(value.ToJsonString());
        if (body.Length > MaxMessage) throw new InvalidDataException("Response is too large.");
        var frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    public static JsonObject SanitizeRequest(JsonObject message)
    {
        var action = AsString(Get(message, "action"));
        if (action == "accent") return new JsonObject { ["action"] = "accent" };
        if (action is not ("download" or "formats")) throw Invalid("Unsupported native action.");
        var url = ValidateUrl(Get(message, "url"));
        if (action == "formats")
        {
            var u = new Uri(url);
            var v = Query(u, "v") ?? "";
            if (u.Scheme != "https" || !YouTubeHosts.Contains(u.IdnHost) || u.AbsolutePath != "/watch" || !YouTubeId().IsMatch(v))
                throw Invalid("A YouTube watch URL is required.");
            return new JsonObject { ["action"] = "formats", ["url"] = "https://www.youtube.com/watch?v=" + v };
        }

        var result = new JsonObject { ["url"] = url };
        if (Has(message, "youtubeFormat"))
        {
            if (AsString(Get(message, "youtubeFormat")) is not { Length: <= 80 } format || !YouTubeFormat().IsMatch(format)) throw Invalid("Invalid YouTube format.");
            result["youtubeFormat"] = format;
        }
        if (Has(message, "sabr")) result["sabr"] = SanitizeSabr(Get(message, "sabr"), url);
        if (Get(message, "startNow")?.GetValueKind() == JsonValueKind.True) result["startNow"] = true;
        if (Truthy(message, "audioUrl")) result["audioUrl"] = ValidateUrl(Get(message, "audioUrl"));
        if (Has(message, "outputFormat"))
        {
            if (AsString(Get(message, "outputFormat")) is not { } output || output is not ("mp4" or "mp3")) throw Invalid("Invalid output format.");
            result["outputFormat"] = output;
        }
        if (Mpd().IsMatch(url)) throw Invalid("DASH manifests are not supported.");
        if (Truthy(message, "filename"))
        {
            if (AsString(Get(message, "filename")) is not { Length: <= 255 } filename || BadFilename().IsMatch(filename) || filename is "." or "..")
                throw Invalid("Invalid filename.");
            result["filename"] = filename;
        }
        if (Truthy(message, "referer")) result["referer"] = ValidateUrl(Get(message, "referer"));
        if (Get(message, "requestHeaders") is JsonObject requestHeaders)
        {
            var headers = new JsonObject();
            foreach (var name in AllowedHeaders)
                if (AsString(Get(requestHeaders, name)) is { Length: <= 16384 } value && value.AsSpan().IndexOfAny("\r\n\0") < 0) headers[name] = value;
            result["headers"] = headers;
        }
        // Unknown headers and filesystem paths are never forwarded.
        return result;
    }

    private static JsonObject SanitizeSabr(JsonNode? value, string downloadUrl)
    {
        if (value is not JsonObject sabr) throw Invalid("Invalid SABR session.");
        var streamUrl = ValidateUrl(Get(sabr, "serverAbrStreamingUrl"));
        var stream = new Uri(streamUrl);
        if (streamUrl != downloadUrl || !(stream.IdnHost == "googlevideo.com" || stream.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal))
            || stream.AbsolutePath != "/videoplayback" || Query(stream, "sabr") != "1")
            throw Invalid("Invalid SABR stream URL.");
        var videoId = BoundedText(AsString(Get(sabr, "videoId")), 11, YouTubeId());
        var ustreamerConfig = BoundedText(AsString(Get(sabr, "videoPlaybackUstreamerConfig")), 131072, UstreamerConfig());
        if (Get(sabr, "formats") is not JsonArray { Count: > 0 and <= 150 } rawFormats) throw Invalid("Invalid SABR formats.");
        var formats = new JsonArray();
        var available = new List<(long Itag, string Mime)>();
        foreach (var raw in rawFormats)
        {
            if (raw is not JsonObject r) throw Invalid("Invalid SABR format.");
            var itag = BoundedInteger(Num(r, "itag"), 99999);
            var mime = BoundedText(AsString(Get(r, "mimeType")), 200, MimeType());
            var format = new JsonObject { ["itag"] = itag, ["mimeType"] = mime, ["bitrate"] = BoundedInteger(Truthy(r, "bitrate") ? Number(Get(r, "bitrate")) : 0) };
            foreach (var key in (string[])["width", "height", "fps", "averageBitrate", "audioChannels"])
                if (Has(r, key)) format[key] = BoundedInteger(Num(r, key), 1000000000);
            foreach (var (key, max, pattern) in TextFields)
                if (Has(r, key)) format[key] = BoundedText(JsString(Get(r, key)), max, pattern);
            if (Has(r, "targetDurationSec"))
            {
                var n = Num(r, "targetDurationSec");
                if (!double.IsFinite(n) || n < 0 || n > 86400) throw Invalid("Invalid SABR duration.");
                format["targetDurationSec"] = n;
            }
            if (Truthy(r, "audioTrack"))
            {
                var track = Get(r, "audioTrack");
                format["audioTrack"] = new JsonObject
                {
                    ["id"] = BoundedText(Truthy(track, "id") ? JsString(Get(track, "id")) : "", 100, NoLineBreaks()),
                    ["audioIsDefault"] = Get(track, "audioIsDefault")?.GetValueKind() == JsonValueKind.True,
                };
            }
            if (Truthy(Get(r, "colorInfo"), "transferCharacteristics"))
                format["colorInfo"] = new JsonObject { ["transferCharacteristics"] = BoundedText(JsString(Get(Get(r, "colorInfo"), "transferCharacteristics")), 80, Transfer()) };
            format["isDrc"] = Get(r, "isDrc")?.GetValueKind() == JsonValueKind.True;
            format["isVb"] = Get(r, "isVb")?.GetValueKind() == JsonValueKind.True;
            available.Add((itag, mime));
            formats.Add((JsonNode)format);
        }
        var audioItag = BoundedInteger(Num(sabr, "audioItag"), 99999);
        long? videoItag = Has(sabr, "videoItag") ? BoundedInteger(Num(sabr, "videoItag"), 99999) : null;
        if (!available.Any(f => f.Itag == audioItag && f.Mime.StartsWith("audio/mp4", StringComparison.OrdinalIgnoreCase))
            || videoItag is { } video && !available.Any(f => f.Itag == video && f.Mime.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase)))
            throw Invalid("Selected SABR format is unavailable.");
        var client = Truthy(sabr, "clientInfo") ? Get(sabr, "clientInfo") : new JsonObject();
        var clientInfo = new JsonObject
        {
            ["clientName"] = BoundedInteger(Truthy(client, "clientName") ? Number(Get(client, "clientName")) : 1, 10000),
            ["clientVersion"] = BoundedText(Truthy(client, "clientVersion") ? JsString(Get(client, "clientVersion")) : "", 80, ClientVersion()),
        };
        var result = new JsonObject
        {
            ["videoId"] = videoId, ["serverAbrStreamingUrl"] = streamUrl, ["videoPlaybackUstreamerConfig"] = ustreamerConfig,
            ["clientInfo"] = clientInfo, ["formats"] = formats,
        };
        if (videoItag is { } v) result["videoItag"] = v;
        result["audioItag"] = audioItag;
        if (Has(sabr, "requestBody"))
        {
            var body = BoundedText(AsString(Get(sabr, "requestBody")), 350000, Base64());
            if (!IsCanonicalBase64(body)) throw Invalid("Invalid SABR request body.");
            result["requestBody"] = body;
        }
        return result;
    }

    private static readonly (string Key, int Max, Regex Pattern)[] TextFields =
    [
        ("lastModified", 32, Digits()), ("contentLength", 32, Digits()), ("approxDurationMs", 32, Digits()), ("xtags", 2048, NoLineBreaks()),
        ("audioQuality", 80, AudioQuality()), ("quality", 80, Quality()), ("qualityLabel", 80, Quality()),
    ];

    // Same acceptance as Node's Buffer.from(b64,'base64') + re-encode comparison: 1..256 KiB, canonical bits.
    private static bool IsCanonicalBase64(string value)
    {
        var bare = value.TrimEnd('=');
        if (bare.Length % 4 == 1) return false;
        byte[] decoded;
        try { decoded = Convert.FromBase64String(bare.PadRight((bare.Length + 3) / 4 * 4, '=')); }
        catch (FormatException) { return false; }
        return decoded.Length is > 0 and <= 262144 && Convert.ToBase64String(decoded).TrimEnd('=') == bare;
    }

    public static BridgeConfig ReadBridge(string? configPath)
    {
        // The app replaces bridge.json while running; sharing write and delete never blocks it or this read.
        using var file = new FileStream(configPath ?? DefaultBridgePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var config = JsonNode.Parse(file, documentOptions: Strict);
        var port = Get(config, "port");
        var token = AsString(Get(config, "token"));
        var p = port?.GetValueKind() == JsonValueKind.Number ? Double(port) : double.NaN;
        if (p != Math.Floor(p) || p < 1024 || p > 65535 || token is null || !Token().IsMatch(token))
            throw Invalid("Desktop bridge configuration is invalid.");
        return new BridgeConfig((int)p, token);
    }

    public static async Task<JsonObject> SubmitAsync(JsonObject payload, BridgeConfig config, CancellationToken ct)
    {
        var formats = AsString(Get(payload, "action")) == "formats";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(formats ? 55 : 15));
        // ByteArrayContent sends Content-Length (the bridge refuses chunked bodies).
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{config.Port}{(formats ? "/formats" : "/downloads")}")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload.ToJsonString())) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } },
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);
        int status;
        string text;
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            status = (int)response.StatusCode;
            text = await ReadBoundedAsync(response, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Desktop connection timed out."); }

        if (status is < 200 or >= 300)
        {
            var reason = "";
            try
            {
                if (AsString(Get(JsonNode.Parse(text), "error")) is { } error)
                {
                    reason = ControlChars().Replace(Urls().Replace(error, "[URL]"), " ");
                    if (reason.Length > 700) reason = reason[..700];
                }
            }
            catch (JsonException) { }
            throw new InvalidOperationException(reason.Length > 0 ? $"{reason} ({status})" : $"Desktop request failed ({status}).");
        }
        try
        {
            var data = JsonNode.Parse(text);
            if (data is null or JsonValue || Get(data, "ok")?.GetValueKind() == JsonValueKind.False)
                throw Invalid(Truthy(data, "error") ? JsString(Get(data, "error")) : "Desktop rejected download.");
            if (formats)
            {
                var ok = new JsonObject { ["ok"] = true };
                if (Has(data, "items")) ok["items"] = Get(data, "items")?.DeepClone();
                return ok;
            }
            var ids = Get(data, "ids") as JsonArray;
            var id = new[] { Get(data, "id"), Get(Get(data, "download"), "id"), ids is { Count: > 0 } ? ids[0] : null }.FirstOrDefault(Truthy);
            var accepted = new JsonObject { ["ok"] = true };
            if (id is not null) accepted["id"] = id.DeepClone();
            return accepted;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException) { throw new InvalidDataException($"Invalid desktop response: {e.Message}"); }
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int n;
        while ((n = await body.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, n);
            if (buffer.Length > MaxMessage) throw new InvalidDataException("Desktop response too large.");
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public static async Task RunAsync(Stream input, Stream output, string? configPath, string launchConfigDir)
    {
        using var gate = new SemaphoreSlim(1, 1);
        async Task Write(byte[] frame)
        {
            await gate.WaitAsync();
            try { await output.WriteAsync(frame); await output.FlushAsync(); }
            finally { gate.Release(); }
        }

        var queue = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var pending = 0;
        var worker = Task.Run(async () =>
        {
            await foreach (var message in queue.Reader.ReadAllAsync())
            {
                try { await Write(await HandleAsync(message, configPath, launchConfigDir)); }
                finally { Interlocked.Decrement(ref pending); }
            }
        });
        try
        {
            await Task.Run(async () =>
            {
                try
                {
                    foreach (var message in Decode(input))
                    {
                        if (Volatile.Read(ref pending) >= MaxQueue) { await Write(Encode(Failure("Native bridge queue is full. Try again."))); continue; }
                        Interlocked.Increment(ref pending);
                        queue.Writer.TryWrite(message);
                    }
                }
                // Bad framing ends intake (the stream position is lost); queued messages still complete.
                // Any failure on hostile input lands here (I/O boundary): one framed error, never a crashed host.
                catch (Exception e) { await Write(Encode(Failure(e.Message))); }
            });
        }
        finally { queue.Writer.Complete(); }
        await worker;
    }

    // WinUI 3 Fluent accent tokens: AccentDark1 (palette index 4) for light mode, AccentLight2 (index 1) for dark mode.
    public static (string Light, string Dark)? ReadWindowsAccent(string softwareRoot = "Software")
    {
        try
        {
            using var accentKey = Registry.CurrentUser.OpenSubKey($@"{softwareRoot}\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (accentKey?.GetValue("AccentPalette") is byte[] { Length: >= 20 } palette)
                return ($"#{palette[16]:x2}{palette[17]:x2}{palette[18]:x2}", $"#{palette[4]:x2}{palette[5]:x2}{palette[6]:x2}");
            using var dwmKey = Registry.CurrentUser.OpenSubKey($@"{softwareRoot}\Microsoft\Windows\DWM");
            if (dwmKey?.GetValue("AccentColor") is int abgr)
            {
                var u = unchecked((uint)abgr);
                var hex = $"#{u & 0xff:x2}{(u >> 8) & 0xff:x2}{(u >> 16) & 0xff:x2}";
                return (hex, hex);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return null;
    }

    private static async Task<byte[]> HandleAsync(JsonObject message, string? configPath, string launchConfigDir)
    {
        try
        {
            var payload = SanitizeRequest(message);
            if (AsString(Get(payload, "action")) == "accent")
            {
                var reply = new JsonObject { ["ok"] = true };
                if (ReadWindowsAccent() is { } accent)
                {
                    reply["light"] = accent.Light;
                    reply["dark"] = accent.Dark;
                }
                return Encode(reply);
            }
            var result = await TrySubmitAsync(payload, configPath);
            if (result is null)
            {
                Launch(launchConfigDir);
                for (var i = 0; i < 40 && result is null; i++)
                {
                    await Task.Delay(250);
                    result = await TrySubmitAsync(payload, configPath);
                }
                if (result is null) throw new InvalidOperationException("The download manager could not start. Open it once and try again.");
            }
            return Encode(result);
        }
        // Top of one message: every failure becomes a framed reply, never stdout noise or a dead host. File errors name local
        // paths (the user's profile), which the extension must not see.
        catch (Exception e)
        {
            return Encode(Failure(IsUnavailable(e) ? "Start Awesome Downloader before sending downloads."
                : e is IOException or UnauthorizedAccessException ? "The download manager could not be reached. Open it once and try again." : e.Message));
        }
    }

    // null: the app is not (yet) reachable. A missing, locked, half-written or stale bridge.json means the same while it starts.
    private static async Task<JsonObject?> TrySubmitAsync(JsonObject payload, string? configPath)
    {
        BridgeConfig config;
        try { config = ReadBridge(configPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return null; }
        try { return await SubmitAsync(payload, config, CancellationToken.None); }
        catch (Exception e) when (IsUnavailable(e)) { return null; }
    }

    // ENOENT (no bridge.json / desktop-launch.json) or ECONNREFUSED (app not listening).
    private static bool IsUnavailable(Exception e) =>
        e is FileNotFoundException or DirectoryNotFoundException
        || e is HttpRequestException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused } };

    private static void Launch(string launchConfigDir)
    {
        var launch = JsonNode.Parse(File.ReadAllText(Path.Combine(launchConfigDir, "desktop-launch.json")), documentOptions: Strict);
        if (AsString(Get(launch, "executable")) is not { } executable || !Path.IsPathFullyQualified(executable)
            || Get(launch, "args") is not JsonArray rawArgs || rawArgs.Any(a => AsString(a) is null))
            throw Invalid("Desktop launch configuration is invalid.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in rawArgs) info.ArgumentList.Add(AsString(arg)!);
        if (!info.ArgumentList.Contains("--browser-download")) info.ArgumentList.Add("--browser-download");
        info.Environment.Remove("ELECTRON_RUN_AS_NODE");
        // The app outlives this host: it must not hold the browser's native-messaging pipes, or the browser never
        // sees the port close. CreateProcess inherits every inheritable handle, so un-inherit ours, and give the
        // child its own std pipes, closed at once (stdin reads EOF; its writes go nowhere).
        foreach (var std in (int[])[-10, -11, -12]) SetHandleInformation(GetStdHandle(std), HandleFlagInherit, 0);
        try
        {
            using var child = Process.Start(info);
            if (child is null) return;
            child.StandardInput.Close();
            child.StandardOutput.Close();
            child.StandardError.Close();
        }
        // Like the JS spawn 'error' handler: the retry loop reports the failure.
        catch (Exception e) when (e is Win32Exception or IOException) { Console.Error.WriteLine($"Desktop launch failed: {e.Message}"); }
    }

    private const uint HandleFlagInherit = 1;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    private static extern int SetHandleInformation(IntPtr handle, uint mask, uint flags);

    private static JsonObject Failure(string error) => new() { ["ok"] = false, ["error"] = error };
    private static InvalidDataException Invalid(string message) => new(message);

    private static string ValidateUrl(JsonNode? value)
    {
        if (AsString(value) is not { Length: <= 16384 } text) throw Invalid("Invalid download URL.");
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.IdnHost.Length == 0 && url.Scheme is "http" or "https") throw Invalid("Invalid URL");
        if (url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0) throw Invalid("Only HTTP(S) URLs without embedded credentials are supported.");
        return url.AbsoluteUri;
    }

    // URLSearchParams.get: first match, '+' is a space, percent-decoded.
    private static string? Query(Uri url, string name)
    {
        foreach (var pair in url.Query.TrimStart('?').Split('&'))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            if (key == name) return eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }
        return null;
    }

    private static long BoundedInteger(double value, long max = 9007199254740991)
    {
        if (!double.IsFinite(value) || value != Math.Floor(value) || value < 0 || value > max || value > 9007199254740991) throw Invalid("Invalid SABR number.");
        return (long)value;
    }

    private static string BoundedText(string? value, int max, Regex pattern)
    {
        if (value is null || value.Length > max || !pattern.IsMatch(value)) throw Invalid("Invalid SABR text.");
        return value;
    }

    // JS semantics: absent ≙ undefined, JSON null ≙ null. Property access on a non-object yields undefined.
    private static JsonNode? Get(JsonNode? node, string key) => node is JsonObject o && o.TryGetPropertyValue(key, out var v) ? v : null;
    private static bool Has(JsonNode? node, string key) => node is JsonObject o && o.ContainsKey(key);
    private static bool Truthy(JsonNode? node, string key) => Truthy(Get(node, key));
    private static double Num(JsonNode? node, string key) => Has(node, key) ? Number(Get(node, key)) : double.NaN;
    private static string? AsString(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    private static bool Truthy(JsonNode? node) => node?.GetValueKind() switch
    {
        null or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.String => node.GetValue<string>().Length > 0,
        JsonValueKind.Number => Double(node) is var d && d != 0 && !double.IsNaN(d),
        _ => true,
    };

    // Via JSON text: GetValue<double>() only works for values parsed from JSON, not ones built from an int/long.
    private static double Double(JsonNode node) => double.Parse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    // Number(x)
    private static double Number(JsonNode? node) => node?.GetValueKind() switch
    {
        null or JsonValueKind.Null or JsonValueKind.False => 0,
        JsonValueKind.True => 1,
        JsonValueKind.Number => Double(node),
        _ => StringToNumber(JsString(node)),
    };

    // ponytail: decimal and Infinity forms only; JS also accepts 0x/0o/0b, which are rejected here (stricter).
    private static double StringToNumber(string text)
    {
        var s = text.Trim();
        if (s.Length == 0) return 0;
        if (s.TrimStart('+', '-') == "Infinity") return s[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
        return DecimalLiteral().IsMatch(s) ? double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture) : double.NaN;
    }

    // String(x)
    private static string JsString(JsonNode? node) => node?.GetValueKind() switch
    {
        null or JsonValueKind.Null => "null",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.String => node.GetValue<string>(),
        JsonValueKind.Number => Double(node) is var d && d == Math.Floor(d) && Math.Abs(d) < 1e21
            ? d.ToString("F0", CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture),
        JsonValueKind.Array => string.Join(",", node.AsArray().Select(e => e is null || e.GetValueKind() == JsonValueKind.Null ? "" : JsString(e))),
        _ => "[object Object]",
    };

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}\z")] private static partial Regex YouTubeId();
    [GeneratedRegex(@"^(?:audio:)?[A-Za-z0-9_-]+(?:\+[A-Za-z0-9_-]+)?\z")] private static partial Regex YouTubeFormat();
    [GeneratedRegex(@"\.mpd(?:[?#]|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Mpd();
    [GeneratedRegex(@"[\x00-\x1f<>:""/\\|?*]")] private static partial Regex BadFilename();
    [GeneratedRegex(@"^[A-Za-z0-9_+/=.-]+\z")] private static partial Regex UstreamerConfig();
    [GeneratedRegex(@"^(?:audio|video)/(?:mp4|webm)(?:;[^\r\n\x00]*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex MimeType();
    [GeneratedRegex(@"^[0-9]*\z")] private static partial Regex Digits();
    [GeneratedRegex(@"^[^\r\n\x00]*\z")] private static partial Regex NoLineBreaks();
    [GeneratedRegex(@"^[A-Za-z0-9_.-]*\z")] private static partial Regex AudioQuality();
    [GeneratedRegex(@"^[A-Za-z0-9_ .-]*\z")] private static partial Regex Quality();
    [GeneratedRegex(@"^[A-Za-z0-9_ .-]+\z")] private static partial Regex Transfer();
    [GeneratedRegex(@"^[A-Za-z0-9_.-]*\z")] private static partial Regex ClientVersion();
    [GeneratedRegex(@"^[A-Za-z0-9+/]*={0,2}\z")] private static partial Regex Base64();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{20,256}\z")] private static partial Regex Token();
    [GeneratedRegex(@"https?://\S+")] private static partial Regex Urls();
    [GeneratedRegex(@"[\x00-\x1f\x7f]")] private static partial Regex ControlChars();
    [GeneratedRegex(@"^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?\z")] private static partial Regex DecimalLiteral();
}
