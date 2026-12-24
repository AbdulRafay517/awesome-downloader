using System.Collections.ObjectModel;
using System.Globalization;
using AwesomeDownloader.Core;

namespace AwesomeDownloader.Core.Tests;

public class TorrentDetailRowTests
{
    private static readonly DateTimeOffset Added = new(2026, 12, 24, 9, 30, 0, TimeSpan.Zero);

    private static readonly TorrentInfo Info = new("t1", "Some.Torrent", null, @"C:\Downloads", null, "Video", "downloading",
        1536, 1024, 512, 2048, 100, 12, 34, 0.333, false, null, Added, null, null);

    private static readonly TorrentDetails Details = new("abc123", 3 * 1024 * 1024, 3720, false, [], [], []);

    private static string Local(DateTimeOffset time) => time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    private static TorrentDetailRow Row(string key, params string[] cells) => new(key, cells);

    [Fact]
    public void GeneralListsEveryValueInOrder()
    {
        var rows = TorrentDetailRow.General(Info, Details);
        Assert.Equal(
        [
            ("Save path", @"C:\Downloads"), ("Total size", "3.00 MB"), ("Selected size", "1.50 KB"), ("Info hash", "abc123"),
            ("Downloaded", "1.00 KB"), ("Uploaded", "512 B"), ("Ratio", "0.33"), ("Download speed", "2.00 KB/sec"), ("Upload speed", "100 B/sec"),
            ("Seeds", "12"), ("Peers", "34"), ("Time active", "1 hr 2 min"), ("Added on", Local(Added)), ("Completed on", ""),
        ], rows.Select(r => (r.Key, r.Cells.Single())));
    }

    [Fact]
    public void GeneralShowsTheErrorAndCompletionWhenPresent()
    {
        var rows = TorrentDetailRow.General(Info with { Error = "Disk full", CompletedAt = Added }, Details);
        Assert.Equal(("Error", "Disk full"), (rows[^1].Key, rows[^1].Cells[0]));
        Assert.Equal(("Completed on", Local(Added)), (rows[^2].Key, rows[^2].Cells[0]));
    }

    [Fact]
    public void GeneralLeavesTheDetailsBlankUntilTheyArrive()
    {
        var rows = TorrentDetailRow.General(Info, null);
        Assert.Equal(["Total size", "Info hash", "Time active", "Completed on"], rows.Where(r => r.Cells[0] == "").Select(r => r.Key));
    }

    [Fact]
    public void PeersAreSortedByAddressAndLeaveAnUnknownClientBlank()
    {
        var rows = TorrentDetailRow.Peers([new("9.9.9.9:1", "", 100, 0, 1024, false), new("1.1.1.1:2", "uTorrent", 12.345, 2048, 0, true)]);
        Assert.Equal(["1.1.1.1:2", "9.9.9.9:1"], rows.Select(r => r.Key));
        Assert.Equal(["1.1.1.1:2", "uTorrent", (12.345).ToString("0.0", CultureInfo.InvariantCulture) + "%", "2.00 KB/sec", "0 B/sec", "Yes"], rows[0].Cells);
        Assert.Equal(["9.9.9.9:1", "", "100.0%", "0 B/sec", "1.00 KB/sec", "No"], rows[1].Cells);
    }

    [Fact]
    public void TrackersCountDownToTheNextAnnounce()
    {
        var rows = TorrentDetailRow.Trackers(
            [new("http://a/", "Working", 5, 6, Added.AddMinutes(12), true), new("http://b/", "Stopped", 0, 0, null, true), new("http://c/", "Connecting…", 0, 0, Added.AddSeconds(-3), true),
             new("DHT", "Working", 0, 7, null, false)], Added);
        Assert.Equal(["http://a/", "Working", "5", "6", "12 min"], rows[0].Cells);
        Assert.Equal(["http://b/", "Stopped", "0", "0", ""], rows[1].Cells);
        Assert.Equal("Now", rows[2].Cells[4]);
        Assert.Equal([true, true, true, false], rows.Select(r => r.IsEditable));
    }

    [Fact]
    public void SyncKeepsTheRowsThatStayAndTellsOnlyWhatChanged()
    {
        ObservableCollection<TorrentDetailRow> rows = [Row("a", "1"), Row("b", "1"), Row("c", "1")];
        var (b, c) = (rows[1], rows[2]);
        List<string> told = [];
        b.PropertyChanged += (_, e) => told.Add("b." + e.PropertyName);
        c.PropertyChanged += (_, e) => told.Add("c." + e.PropertyName);
        TorrentDetailRow.Sync(rows, [Row("b", "2"), Row("bb", "1"), Row("c", "1")]);
        Assert.Equal([("b", "2"), ("bb", "1"), ("c", "1")], rows.Select(r => (r.Key, r.Cells[0])));
        Assert.Same(b, rows[0]);
        Assert.Same(c, rows[2]);
        Assert.Equal(["b.Cells"], told);
    }

    [Fact]
    public void SyncFollowsANewOrderAndCopesWithRepeatedKeys()
    {
        ObservableCollection<TorrentDetailRow> rows = [Row("a", "1"), Row("a", "2"), Row("b", "3")];
        TorrentDetailRow.Sync(rows, [Row("b", "3"), Row("a", "4")]);
        Assert.Equal([("b", "3"), ("a", "4")], rows.Select(r => (r.Key, r.Cells[0])));
        TorrentDetailRow.Sync(rows, []);
        Assert.Empty(rows);
    }
}
