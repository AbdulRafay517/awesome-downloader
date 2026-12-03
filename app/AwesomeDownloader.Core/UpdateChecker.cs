using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AwesomeDownloader.Core;

public sealed record AvailableUpdate(string Version, Uri InstallerUrl, string Sha256);

public abstract record UpdateResult
{
    private UpdateResult() { }

    public sealed record UpToDate : UpdateResult;

    public sealed record Available(AvailableUpdate Update) : UpdateResult;

    public sealed record Failed(string FriendlyMessage) : UpdateResult;
}

public sealed partial class UpdateChecker(HttpClient http, string currentVersion, string repo = "AbdulRafay517/awesome-downloader")
{
    public const int CheckIntervalHours = 6;
    private const string InstallerName = "Awesome-Downloader-Setup.exe";
    private const string SumsName = "SHA256SUMS.txt";

    public async Task<UpdateResult> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync($"https://api.github.com/repos/{repo}/releases?per_page=20", ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return new UpdateResult.UpToDate();
            response.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

            var allowPrerelease = currentVersion.Contains('-');
            var candidates = doc.RootElement.EnumerateArray()
                .Where(r => !Flag(r, "draft") && (allowPrerelease || !Flag(r, "prerelease")))
                .Select(r => (Release: r, Tag: r.GetProperty("tag_name").GetString() ?? ""))
                .Where(c => c.Tag.Length > 0 && SemVer.Compare(c.Tag, currentVersion) > 0)
                .OrderBy(c => c.Tag, Comparer<string>.Create(SemVer.Compare))
                .Reverse();

            foreach (var (release, tag) in candidates)
            {
                var installer = AssetUrl(release, InstallerName);
                var sums = AssetUrl(release, SumsName);
                if (installer is null || sums is null) continue;
                var hash = await FetchHashAsync(sums, ct);
                if (hash is null) continue;
                return new UpdateResult.Available(new AvailableUpdate(tag.TrimStart('v', 'V'), installer, hash));
            }
            return new UpdateResult.UpToDate();
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return new UpdateResult.UpToDate();
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
                                      || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new UpdateResult.Failed(FriendlyError(e));
        }
    }

    public async Task<string> DownloadAsync(AvailableUpdate u, string directory, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var final = Path.Combine(directory, InstallerName);
        var partial = final + ".partial";
        try
        {
            using var response = await http.GetAsync(u.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long done = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, ct)) > 0)
                {
                    hasher.AppendData(buffer, 0, n);
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    done += n;
                    if (total is > 0) progress?.Report(Math.Min(1.0, (double)done / total.Value));
                }
            }
            if (!string.Equals(Convert.ToHexStringLower(hasher.GetHashAndReset()), u.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded update failed verification.");
            File.Move(partial, final, overwrite: true);
            return final;
        }
        catch
        {
            File.Delete(partial);
            throw;
        }
    }

    // updater.cjs update-downloaded detail.
    public static string ReadyDetail(int activeDownloads) => activeDownloads > 0
        ? $"{activeDownloads} download{(activeDownloads == 1 ? " is" : "s are")} active. Choose Later to let them finish before restarting."
        : "Restart Awesome Downloader to install the update. Your download history and settings will be kept.";

    public static string FriendlyError(Exception e)
    {
        var networkish = e is TimeoutException or TaskCanceledException or SocketException
            || e is HttpRequestException { InnerException: SocketException }
            || e is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError }
            || e.InnerException is TimeoutException or SocketException
            || NetworkMessage().IsMatch(e.Message);
        return networkish
            ? "Could not reach GitHub Releases. Check your internet connection and try again."
            : "GitHub Releases returned an unexpected response. Please try again later.";
    }

    [GeneratedRegex("ENOTFOUND|EAI_AGAIN|ECONNREFUSED|ETIMEDOUT|network|offline", RegexOptions.IgnoreCase)]
    private static partial Regex NetworkMessage();

    private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("AwesomeDownloader-Updater");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return await http.SendAsync(request, ct);
    }

    private async Task<string?> FetchHashAsync(Uri sums, CancellationToken ct)
    {
        using var response = await SendAsync(sums.ToString(), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        foreach (var line in (await response.Content.ReadAsStringAsync(ct)).Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == InstallerName) return parts[0].ToLowerInvariant();
        }
        return null;
    }

    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static Uri? AssetUrl(JsonElement release, string name) =>
        release.TryGetProperty("assets", out var assets)
            ? assets.EnumerateArray()
                .Where(a => a.GetProperty("name").GetString() == name)
                .Select(a => Uri.TryCreate(a.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var uri) ? uri : null)
                .FirstOrDefault()
            : null;
}
