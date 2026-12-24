using AwesomeDownloader.Core;

namespace AwesomeDownloader.Core.Tests;

public class TorrentViewTests
{
    private static readonly string[] Unfinished = ["scheduled", "queued", "metadata", "checking", "downloading", "paused", "error"];
    private static readonly string[] Statuses = [.. Unfinished, "seeding", "completed"];

    private static TorrentInfo T(string status = "downloading", long size = 100, long downloaded = 62, string? error = null) =>
        new("t1", "Some.Torrent", "magnet:?xt=urn:btih:" + new string('a', 40), @"C:\Downloads", @"C:\Downloads\Some.Torrent", "Video", status,
            size, downloaded, 31, 4 * 1024 * 1024, 200 * 1024, 12, 34, 0.5, false, error,
            DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch.AddDays(1));

    private static Download Torrent(string status) => TorrentView.AsDownload(T(status));

    private static Download File(string status) => Torrent(status) with { Kind = "file", Torrent = null };

    private static string[] Where(Func<Download, bool> test) => [.. Statuses.Where(s => test(Torrent(s)))];

    [Fact]
    public void ProjectsOntoADownload()
    {
        var t = T("error", error: "Disk full");
        var d = TorrentView.AsDownload(t);
        Assert.Equal(new Download(t.Id, t.Magnet, t.Name, t.Directory, t.Path, t.Category, null, "error", t.Downloaded, t.Size,
            t.DownSpeed, "Disk full", t.CreatedAt, t.ScheduledAt, false, false, "torrent", null, null, Torrent: t), d);
        Assert.True(Format.IsTorrent(d));
        Assert.Equal("failed", Format.StatusOf(d));
    }

    [Fact]
    public void MergeListsDownloadsThenTorrents()
    {
        var file = File("paused");
        var snapshot = new Snapshot([file], null!, null!, [T()]);
        Assert.Equal([file, TorrentView.AsDownload(T())], TorrentView.Merge(snapshot));
        Assert.Equal([file], TorrentView.Merge(snapshot with { Torrents = null }));
    }

    [Fact]
    public void ActiveCountIncludesDownloadingTorrentsButNotSeeding()
    {
        string[] files = ["connecting", "downloading", "assembling", "queued", "completed"];
        var snapshot = new Snapshot([.. files.Select(File)], null!, null!, [.. Statuses.Select(s => T(s))]);
        Assert.Equal(6, TorrentView.ActiveCount(snapshot));
        Assert.Equal(3, TorrentView.ActiveCount(snapshot with { Torrents = null }));
        Assert.Equal(["metadata", "checking", "downloading"],
            Statuses.Where(s => TorrentView.ActiveCount(new([], null!, null!, [T(s)])) == 1));
    }

    [Fact]
    public void SeedingCountsAsFinished()
    {
        Assert.Equal(["seeding", "completed"], Where(Format.IsFinished));
        Assert.Equal(["seeding", "completed"], Where(d => Format.Matches(d, "completed", null, "")));
        Assert.Equal(Unfinished, Where(d => Format.Matches(d, "unfinished", null, "")));
        Assert.True(Format.IsFinished(File("completed")));
        Assert.False(Format.IsFinished(File("seeding")));
    }

    [Fact]
    public void TorrentFilters()
    {
        Assert.Equal(Statuses, Where(d => Format.Matches(d, "torrents", null, "")));
        Assert.Equal(Unfinished, Where(d => Format.Matches(d, "torrentsDownloading", null, "")));
        Assert.Equal(["seeding"], Where(d => Format.Matches(d, "torrentsSeeding", null, "")));
        foreach (var filter in new[] { "torrents", "torrentsDownloading", "torrentsSeeding" })
            Assert.DoesNotContain(Statuses, s => Format.Matches(File(s), filter, null, ""));
    }

    [Fact]
    public void SharedControlsTreatTorrentsCorrectly()
    {
        Assert.Equal(["scheduled", "queued", "metadata", "checking", "downloading", "seeding"], Where(Format.CanPause));
        Assert.Equal(["scheduled", "queued", "paused", "error"], Where(Format.CanResume));
        Assert.Equal(["completed"], Where(Format.CanSeedAgain));
        Assert.False(Format.CanSeedAgain(File("completed")));
    }

    [Theory]
    [InlineData("metadata", "Retrieving file list…")]
    [InlineData("checking", "Checking…")]
    [InlineData("seeding", "Seeding")]
    [InlineData("completed", "Complete")]
    [InlineData("downloading", "62.00%")]
    [InlineData("paused", "Stopped")]
    [InlineData("queued", "Queued")]
    [InlineData("scheduled", "Scheduled")]
    [InlineData("error", "Error")]
    public void StatusLabels(string status, string label) => Assert.Equal(label, TorrentView.StatusLabel(Torrent(status)));

    [Fact]
    public void Labels()
    {
        Assert.Equal("Receiving data…", TorrentView.StatusLabel(TorrentView.AsDownload(T(size: 0, downloaded: 0))));
        Assert.Equal("↓ 4.00 MB/sec ↑ 200.00 KB/sec", TorrentView.Rate(T()));
        Assert.Equal("12 / 34", TorrentView.Swarm(T()));
        Assert.Equal("0.50", TorrentView.RatioLabel(T()));
    }

    [Fact]
    public void SizeIsEmptyUntilTheFileListArrives()
    {
        Assert.Equal("", TorrentView.SizeLabel(TorrentView.AsDownload(T("metadata", size: 0, downloaded: 0))));
        Assert.Equal("100 B", TorrentView.SizeLabel(Torrent("paused")));
    }

    [Theory]
    [InlineData(@"C:\Downloads\ubuntu.iso", ".iso")]
    [InlineData(@"C:\Downloads\Some Folder", "")]
    [InlineData(null, "")]
    public void IconComesFromThePathNotTheName(string? path, string extension) =>
        Assert.Equal(extension, TorrentView.IconExtension(TorrentView.AsDownload(T() with { Name = "Show.v1.exe", Path = path })));

    [Fact]
    public void AFolderHasNoIconExtension() =>
        Assert.Equal("", TorrentView.IconExtension(TorrentView.AsDownload(T() with { Path = @"C:\Downloads\Show.S01.1080p", FileCount = 2 })));
}
