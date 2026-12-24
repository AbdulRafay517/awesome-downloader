using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;

namespace AwesomeDownloader.Core;

// A row of the details pane, as text: a value of the General tab, a peer or a tracker.
public sealed class TorrentDetailRow(string key, string[] cells, bool isEditable = false) : INotifyPropertyChanged
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public event PropertyChangedEventHandler? PropertyChanged;

    // The label, the peer's address or the tracker's.
    public string Key { get; } = key;
    public string[] Cells { get; private set; } = cells;
    public bool IsEditable { get; } = isEditable;

    // Details are null until the first poll answers.
    public static List<TorrentDetailRow> General(TorrentInfo t, TorrentDetails? details)
    {
        List<TorrentDetailRow> rows = [];
        void Add(string label, string value) => rows.Add(new(label, [value]));
        Add("Save path", t.Directory);
        Add("Total size", details is null ? "" : Format.Bytes(details.TotalSize));
        Add("Selected size", Format.Bytes(t.Size));
        Add("Info hash", details?.InfoHash ?? "");
        Add("Downloaded", Format.Bytes(t.Downloaded));
        Add("Uploaded", Format.Bytes(t.Uploaded));
        Add("Ratio", TorrentView.RatioLabel(t));
        Add("Download speed", Speed(t.DownSpeed));
        Add("Upload speed", Speed(t.UpSpeed));
        Add("Seeds", t.Seeds.ToString(Inv));
        Add("Peers", t.Peers.ToString(Inv));
        Add("Time active", details is null ? "" : Format.Duration(details.ActiveSeconds));
        Add("Added on", Date(t.CreatedAt));
        Add("Completed on", Date(t.CompletedAt));
        if (!string.IsNullOrEmpty(t.Error)) Add("Error", t.Error);
        return rows;
    }

    // Sorted, because the engine lists them in no lasting order and rows that move lose their selection.
    public static List<TorrentDetailRow> Peers(IEnumerable<TorrentPeerInfo> peers) =>
        [.. peers.OrderBy(p => p.Address, StringComparer.Ordinal).Select(p => new TorrentDetailRow(p.Address,
            [p.Address, p.Client, p.Progress.ToString("0.0", Inv) + "%", Speed(p.DownSpeed), Speed(p.UpSpeed), p.Encrypted ? "Yes" : "No"]))];

    public static List<TorrentDetailRow> Trackers(IEnumerable<TorrentTrackerInfo> trackers, DateTimeOffset now) =>
        [.. trackers.Select(t => new TorrentDetailRow(t.Url,
            [t.Url, t.Status, t.Seeds.ToString(Inv), t.Peers.ToString(Inv), t.NextAnnounce is not { } next ? "" : next > now ? Format.Duration((next - now).TotalSeconds) : "Now"], t.Editable))];

    // Makes rows equal to next with the row objects that are there already, so that a list keeps its scroll position and selection.
    public static void Sync(ObservableCollection<TorrentDetailRow> rows, IReadOnlyList<TorrentDetailRow> next)
    {
        var keys = next.Select(r => r.Key).ToHashSet();
        for (var i = rows.Count - 1; i >= 0; i--)
            if (!keys.Contains(rows[i].Key)) rows.RemoveAt(i);
        for (var i = 0; i < next.Count; i++)
        {
            var at = i; // ponytail: linear scan per row, fine for the few hundred peers a torrent has.
            while (at < rows.Count && rows[at].Key != next[i].Key) at++;
            if (at == rows.Count) { rows.Insert(i, next[i]); continue; }
            if (at != i) rows.Move(at, i);
            rows[i].Update(next[i].Cells);
        }
        while (rows.Count > next.Count) rows.RemoveAt(rows.Count - 1);
    }

    private void Update(string[] cells)
    {
        if (Cells.SequenceEqual(cells)) return;
        Cells = cells;
        PropertyChanged?.Invoke(this, new(nameof(Cells)));
    }

    private static string Speed(double bytesPerSecond) => Format.Bytes(bytesPerSecond) + "/sec";

    private static string Date(DateTimeOffset? time) => time?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "";
}
