using System.Globalization;

namespace AwesomeDownloader.Core;

public static class TorrentView
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static Download AsDownload(TorrentInfo t) => new(
        t.Id, t.Magnet, t.Name, t.Directory, t.Path, t.Category, null, t.Status, t.Downloaded, t.Size, t.DownSpeed, t.Error,
        t.CreatedAt, t.ScheduledAt, NeedsReview: false, Estimated: false, Kind: "torrent", null, null, Torrent: t);

    public static IReadOnlyList<Download> Merge(Snapshot s) => [.. s.Downloads, .. (s.Torrents ?? []).Select(AsDownload)];

    // What a restart would interrupt. Seeding does not count: it would hold up an update for good.
    public static int ActiveCount(Snapshot s) =>
        s.Downloads.Count(d => d.Status is "connecting" or "downloading" or "assembling")
        + (s.Torrents ?? []).Count(t => t.Status is "metadata" or "checking" or "downloading");

    public static string StatusLabel(Download d) => Format.StatusOf(d) switch
    {
        "metadata" => "Retrieving file list…",
        "checking" => "Checking…",
        "downloading" => Format.Percentage(d) is { } p ? p.ToString("0.00", Inv) + "%" : "Receiving data…",
        "seeding" => "Seeding",
        "completed" => "Complete",
        "paused" => "Stopped",
        "queued" => "Queued",
        "scheduled" => "Scheduled",
        "failed" => "Error",
        var status => status,
    };

    // A magnet link has no size until its file list arrives.
    public static string SizeLabel(Download d) => d.Total > 0 ? Format.SizeLabel(d) : "";

    // From the path, which for a single file is that file. A name like "Show.v1" has no real extension, nor has a folder.
    public static string IconExtension(Download d) => d.Torrent?.FileCount > 1 ? "" : Format.ExtensionKey(d with { Filename = null });

    public static string Rate(TorrentInfo t) => $"↓ {Format.Bytes(t.DownSpeed)}/sec ↑ {Format.Bytes(t.UpSpeed)}/sec";

    public static string Swarm(TorrentInfo t) => $"{t.Seeds} / {t.Peers}";

    public static string RatioLabel(TorrentInfo t) => t.Ratio.ToString("0.00", Inv);
}
