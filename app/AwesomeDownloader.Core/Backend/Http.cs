using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace AwesomeDownloader.Core.Backend;

public sealed record HttpResponse(int Status, IReadOnlyDictionary<string, string> Headers, string FinalUrl, HttpResponseMessage Message) : IDisposable
{
    public void Dispose() => Message.Dispose();
}

public sealed record ProbeInfo(int Status, IReadOnlyDictionary<string, string> Headers, string Url, long? Total, bool Ranges, string? Validator);

public static partial class Http
{
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(30);
    private static readonly HashSet<string> Allowed = ["referer", "cookie", "authorization", "origin", "user-agent", "accept"];
    private static readonly int[] Redirects = [301, 302, 303, 307, 308];

    public static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(30),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public static string ValidUrl(string? value)
    {
        if (value is null || value.Length > 16384 || !Uri.TryCreate(value, UriKind.Absolute, out var url)) throw new InvalidOperationException("Invalid download URL.");
        if (url.Scheme is not ("http" or "https")) throw new InvalidOperationException("Only HTTP and HTTPS downloads are supported.");
        if (url.UserInfo.Length > 0) throw new InvalidOperationException("Use request headers for authentication, not credentials in URLs.");
        return url.AbsoluteUri;
    }

    public static Dictionary<string, string> CleanHeaders(IReadOnlyDictionary<string, string>? input)
    {
        var headers = new Dictionary<string, string> { ["user-agent"] = "AwesomeDownloader/0.1", ["accept-encoding"] = "identity" };
        foreach (var (key, value) in input ?? new Dictionary<string, string>())
        {
            var k = key.ToLowerInvariant();
            if (Allowed.Contains(k) && value.Length <= 32768 && !value.Contains('\r') && !value.Contains('\n')) headers[k] = value;
        }
        return headers;
    }

    public static async Task<HttpResponse> SendAsync(string url, HttpMethod method, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        for (var redirects = 0; ; redirects++)
        {
            url = ValidUrl(url);
            if (redirects > 10) throw new InvalidOperationException("Too many redirects.");
            using var request = new HttpRequestMessage(method, url);
            foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HeaderTimeout);
            HttpResponseMessage message;
            try { message = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("Connection timed out."); }

            var status = (int)message.StatusCode;
            if (Redirects.Contains(status) && message.Headers.Location is { } location)
            {
                message.Dispose();
                var target = ValidUrl(new Uri(new Uri(url), location).AbsoluteUri);
                var forwarded = headers.ToDictionary(h => h.Key, h => h.Value);
                if (new Uri(target).GetLeftPart(UriPartial.Authority) != new Uri(url).GetLeftPart(UriPartial.Authority))
                {
                    // A Referer can carry private page paths or query parameters; never leak it cross-origin.
                    foreach (var k in new[] { "authorization", "cookie", "origin", "referer" }) forwarded.Remove(k);
                }
                headers = forwarded;
                url = target;
                continue;
            }

            // NonValidated keeps the server's raw strings; typed enumeration would reformat dates, which breaks resume validators.
            var responseHeaders = message.Headers.NonValidated.Concat(message.Content.Headers.NonValidated)
                .ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString());
            return new HttpResponse(status, responseHeaders, url, message);
        }
    }

    public static async Task<ProbeInfo> ProbeAsync(string url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var response = await SendWithRetryAsync(url, HttpMethod.Head, headers, ct);
        var headStatus = response.Status;
        var headHeaders = response.Headers;
        var headUrl = response.FinalUrl;
        // Some endpoints (Google Drive) report length 0 for HEAD but serve the real file on GET; verify with a ranged GET.
        var headReportsEmpty = headHeaders.TryGetValue("content-length", out var cl) && long.TryParse(cl, out var n) && n == 0;
        var headHasMetadata = !headReportsEmpty && (headHeaders.ContainsKey("content-length") || headHeaders.ContainsKey("content-range") ||
            headHeaders.GetValueOrDefault("accept-ranges") == "bytes");
        if (headStatus is not (200 or 206) || !headHasMetadata)
        {
            response.Dispose();
            var ranged = headers.ToDictionary(h => h.Key, h => h.Value);
            ranged["range"] = "bytes=0-0";
            response = await SendWithRetryAsync(url, HttpMethod.Get, ranged, ct);
            if (response.Status is < 200 or >= 300)
            {
                var confirmedEmpty = headStatus is 200 or 206 && headReportsEmpty && response.Status == 416 &&
                    response.Headers.GetValueOrDefault("content-range") == "bytes */0";
                var failed = response.Status;
                response.Dispose();
                if (confirmedEmpty) return BuildInfo(headStatus, headHeaders, headUrl, false);
                throw new InvalidOperationException($"Server returned HTTP {(headStatus >= 400 ? headStatus : failed)}.");
            }
        }
        using (response)
        {
            if (response.Status is < 200 or >= 300) throw new InvalidOperationException($"Server returned HTTP {response.Status}.");
            return BuildInfo(response.Status, response.Headers, response.FinalUrl, null);
        }
    }

    private static ProbeInfo BuildInfo(int status, IReadOnlyDictionary<string, string> headers, string url, bool? ranges)
    {
        var range = ContentRange().Match(headers.GetValueOrDefault("content-range") ?? "");
        long? total = range.Success && long.TryParse(range.Groups[1].Value, out var r) ? r
            : long.TryParse(headers.GetValueOrDefault("content-length"), out var l) && l >= 0 ? l : null;
        var etag = headers.GetValueOrDefault("etag");
        return new ProbeInfo(status, headers, url, total,
            ranges ?? (headers.GetValueOrDefault("accept-ranges") == "bytes" || status == 206),
            etag is not null && !etag.StartsWith("W/") ? etag : headers.GetValueOrDefault("last-modified"));
    }

    public static bool TransientStatus(int status) => status is 408 or 429 || (status is >= 500 and <= 599 && status is not (501 or 505));

    public static TimeSpan? RetryAfter(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        TimeSpan span;
        if (v.All(char.IsAsciiDigit)) span = long.TryParse(v, out var s) && s < 1_000_000_000 ? TimeSpan.FromSeconds(s) : TimeSpan.FromDays(365 * 30);
        else if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) span = date - now;
        else return null;
        return span < TimeSpan.Zero ? TimeSpan.Zero : span;
    }

    private static async Task<HttpResponse> SendWithRetryAsync(string url, HttpMethod method, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var response = await SendAsync(url, method, headers, ct);
            if (!TransientStatus(response.Status)) return response;

            var status = response.Status;
            var wait = RetryAfter(response.Headers.GetValueOrDefault("retry-after"), DateTimeOffset.UtcNow);
            response.Dispose();
            if (wait > TimeSpan.FromSeconds(60))
                throw new InvalidOperationException($"The server requested a longer cooldown. Retry after {Math.Ceiling(wait.Value.TotalSeconds)} seconds.");
            if (attempt == 3) throw new InvalidOperationException($"Server returned HTTP {status} after 4 probe attempts.");
            await Task.Delay(wait ?? TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt)), ct);
        }
    }

    public static Stream IdleTimeout(Stream body, TimeSpan idle, CancellationToken ct) => new IdleTimeoutStream(body, idle, ct);

    [GeneratedRegex(@"^bytes \d+-\d+/(\d+)$")]
    private static partial Regex ContentRange();

    private sealed class IdleTimeoutStream(Stream inner, TimeSpan idle, CancellationToken ct) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
            cts.CancelAfter(idle);
            try { return await inner.ReadAsync(buffer, cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { throw new IOException("Connection timed out."); }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
