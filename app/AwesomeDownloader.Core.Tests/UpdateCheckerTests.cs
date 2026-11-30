using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeDownloader.Core;

namespace AwesomeDownloader.Core.Tests;

public sealed class UpdateCheckerTests : IDisposable
{
    private const string ReleasesUrl = "https://api.github.com/repos/Ahmadkhattak1/awesome-downloader/releases?per_page=20";
    private const string Exe = "Awesome-Downloader-Setup.exe";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ad-upd-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Text(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8) };

    private static string Release(string tag, bool draft = false, bool prerelease = false, bool exe = true, bool sums = true)
    {
        var assets = new List<object>();
        if (exe) assets.Add(new { name = Exe, browser_download_url = $"https://dl/{tag}/{Exe}" });
        if (sums) assets.Add(new { name = "SHA256SUMS.txt", browser_download_url = $"https://dl/{tag}/SHA256SUMS.txt" });
        return JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease, assets });
    }

    private static string List(params string[] releases) => "[" + string.Join(",", releases) + "]";

    private static string Sums(string tag) => $"{new string('A', 64)}  {Exe}\n{new string('b', 64)}  other.zip\n";

    private static (UpdateChecker Checker, StubHandler Handler) Make(string current, string releasesJson)
    {
        var handler = new StubHandler(req => req.RequestUri!.ToString() switch
        {
            ReleasesUrl => Text(releasesJson),
            var u when u.EndsWith("/SHA256SUMS.txt") => Text(Sums(u)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        return (new UpdateChecker(new HttpClient(handler), current), handler);
    }

    [Fact]
    public async Task NewerStableWithBothAssets_IsAvailable()
    {
        var (checker, handler) = Make("0.1.2", List(Release("v0.2.0"), Release("v0.1.2")));
        var result = await checker.CheckAsync(TestContext.Current.CancellationToken);
        var available = Assert.IsType<UpdateResult.Available>(result);
        Assert.Equal("0.2.0", available.Update.Version);
        Assert.Equal(new Uri($"https://dl/v0.2.0/{Exe}"), available.Update.InstallerUrl);
        Assert.Equal(new string('a', 64), available.Update.Sha256);
        var first = handler.Requests[0];
        Assert.Equal("AwesomeDownloader-Updater", first.Headers.UserAgent.ToString());
        Assert.Contains(first.Headers.Accept, a => a.MediaType == "application/vnd.github+json");
    }

    [Fact]
    public async Task NewerReleaseMissingSums_IsUpToDate()
    {
        var (checker, _) = Make("0.1.2", List(Release("v0.2.0", sums: false)));
        Assert.IsType<UpdateResult.UpToDate>(await checker.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SumsWithoutInstallerLine_FallsBackToOlderCandidate()
    {
        var handler = new StubHandler(req => req.RequestUri!.ToString() switch
        {
            ReleasesUrl => Text(List(Release("v0.3.0"), Release("v0.2.0"))),
            "https://dl/v0.3.0/SHA256SUMS.txt" => Text($"{new string('c', 64)}  other.zip\n"),
            "https://dl/v0.2.0/SHA256SUMS.txt" => Text($"{new string('d', 64)}  {Exe}\n"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var checker = new UpdateChecker(new HttpClient(handler), "0.1.2");
        var available = Assert.IsType<UpdateResult.Available>(await checker.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal("0.2.0", available.Update.Version);
    }

    [Fact]
    public async Task SumsNotFound_FallsBackToOlderCandidate()
    {
        var handler = new StubHandler(req => req.RequestUri!.ToString() switch
        {
            ReleasesUrl => Text(List(Release("v0.3.0"), Release("v0.2.0"))),
            "https://dl/v0.3.0/SHA256SUMS.txt" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "https://dl/v0.2.0/SHA256SUMS.txt" => Text($"{new string('d', 64)}  {Exe}\n"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var checker = new UpdateChecker(new HttpClient(handler), "0.1.2");
        var available = Assert.IsType<UpdateResult.Available>(await checker.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal("0.2.0", available.Update.Version);
    }

    [Fact]
    public async Task PrereleaseIgnoredForStableCurrent()
    {
        var (checker, _) = Make("0.1.2", List(Release("v0.2.0-preview.1", prerelease: true)));
        Assert.IsType<UpdateResult.UpToDate>(await checker.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PrereleaseOfferedForPrereleaseCurrent()
    {
        var (checker, _) = Make("0.1.2-preview.4", List(Release("v0.2.0-preview.1", prerelease: true)));
        Assert.IsType<UpdateResult.Available>(await checker.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DraftIgnored()
    {
        var (checker, _) = Make("0.1.2", List(Release("v0.2.0", draft: true)));
        Assert.IsType<UpdateResult.UpToDate>(await checker.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EmptyListAndNotNewer_AreUpToDate()
    {
        var (empty, _) = Make("0.1.2", "[]");
        Assert.IsType<UpdateResult.UpToDate>(await empty.CheckAsync(TestContext.Current.CancellationToken));
        var (same, _) = Make("0.1.2", List(Release("v0.1.2")));
        Assert.IsType<UpdateResult.UpToDate>(await same.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task NotFound_IsUpToDate()
    {
        var checker = new UpdateChecker(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), "0.1.2");
        Assert.IsType<UpdateResult.UpToDate>(await checker.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ServerError_IsUnexpectedResponse()
    {
        var checker = new UpdateChecker(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))), "0.1.2");
        var failed = Assert.IsType<UpdateResult.Failed>(await checker.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal("GitHub Releases returned an unexpected response. Please try again later.", failed.FriendlyMessage);
    }

    [Fact]
    public async Task SocketFailure_IsFriendlyNetworkMessage()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("boom", new SocketException()));
        var checker = new UpdateChecker(new HttpClient(handler), "0.1.2");
        var failed = Assert.IsType<UpdateResult.Failed>(await checker.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Could not reach GitHub Releases. Check your internet connection and try again.", failed.FriendlyMessage);
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new StubHandler(_ => throw new OperationCanceledException(cts.Token));
        var c = new UpdateChecker(new HttpClient(handler), "0.1.2");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.CheckAsync(cts.Token));
    }

    [Fact]
    public void FriendlyError_MapsMessages()
    {
        Assert.Contains("Could not reach", UpdateChecker.FriendlyError(new Exception("getaddrinfo ENOTFOUND api.github.com")));
        Assert.Contains("unexpected response", UpdateChecker.FriendlyError(new Exception("bad json")));
        Assert.Contains("Could not reach", UpdateChecker.FriendlyError(new TimeoutException()));
    }

    private static (UpdateChecker, AvailableUpdate) DownloadSetup(byte[] served, byte[] expected)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served) });
        var update = new AvailableUpdate("0.2.0", new Uri("https://dl/x.exe"), Convert.ToHexStringLower(SHA256.HashData(expected)));
        return (new UpdateChecker(new HttpClient(handler), "0.1.2"), update);
    }

    [Fact]
    public async Task Download_MatchingHash_SavesFileAndReportsProgress()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('x', 100_000));
        var (checker, update) = DownloadSetup(bytes, bytes);
        double last = -1;
        var progress = new SyncProgress(v => last = v);
        var path = await checker.DownloadAsync(update, _dir, progress, TestContext.Current.CancellationToken);
        Assert.Equal(Path.Combine(_dir, Exe), path);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(path + ".partial"));
        Assert.Equal(1.0, last);
    }

    [Fact]
    public async Task Download_WrongBytes_ThrowsAndLeavesNoFile()
    {
        var (checker, update) = DownloadSetup([1, 2, 3], [9, 9, 9]);
        await Assert.ThrowsAsync<InvalidDataException>(() => checker.DownloadAsync(update, _dir, null, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(_dir, Exe)));
        Assert.False(File.Exists(Path.Combine(_dir, Exe + ".partial")));
    }

    private sealed class SyncProgress(Action<double> onReport) : IProgress<double>
    {
        public void Report(double value) => onReport(value);
    }

    [Fact]
    public void ReadyDetailMatchesUpdaterCopy()
    {
        Assert.Equal("Restart Awesome Downloader to install the update. Your download history and settings will be kept.", UpdateChecker.ReadyDetail(0));
        Assert.Equal("1 download is active. Choose Later to let them finish before restarting.", UpdateChecker.ReadyDetail(1));
        Assert.Equal("3 downloads are active. Choose Later to let them finish before restarting.", UpdateChecker.ReadyDetail(3));
    }
}
