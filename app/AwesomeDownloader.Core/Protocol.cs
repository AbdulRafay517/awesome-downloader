namespace AwesomeDownloader.Core;

public sealed record Snapshot(IReadOnlyList<Download> Downloads, Settings Settings, Integration Integration,
    IReadOnlyList<TorrentInfo>? Torrents = null, TorrentSettings? TorrentSettings = null);

public sealed record Download(
    string Id, string? Url, string? Filename, string? Directory, string? Path, string? Category,
    string? Description, string? Status, long? Downloaded, long? Total, double? Speed, string? Error,
    DateTimeOffset? CreatedAt, DateTimeOffset? ScheduledAt, bool NeedsReview, bool Estimated, string? Kind,
    StreamProgress? StreamProgress, IReadOnlyList<ConnectionProgress>? ConnectionsProgress,
    bool? Resumable = null, double? Duration = null, string? Notice = null, TorrentInfo? Torrent = null);

public sealed record StreamProgress(long Completed, long Total, double? EstimatedBytes);

public sealed record ConnectionProgress(long Start, long? End, long Downloaded, long? Total, string Status);

public sealed record Settings(
    string DefaultDirectory, int MaxConcurrent, int Connections, int SpeedLimitKbps,
    IReadOnlyDictionary<string, string> CategoryDirectories, bool NotifyOnComplete, bool RevealOnComplete,
    bool ConfirmBrowserDownloads, bool StartWithWindows, bool HideCompletionDialog, bool HideProgressDetails = false);

public sealed record Integration(
    int? Port, IReadOnlyList<BrowserInfo> Browsers, string? ConnectionError, string ExtensionPath,
    string IntegrationPath, bool Packaged, string Executable);

public sealed record BrowserInfo(
    string Name, bool Installed, bool Connected, string SetupState, int Profiles, string? Executable,
    string? ExtensionPage, string? StoreUrl, string ExtensionPath);

public sealed record CompletedDownload(string Id, string? Filename, string? Path);

public sealed record SidecarError(string Title, string Message);

public sealed record TorrentInfo(
    string Id, string Name, string? Magnet, string Directory, string? Path, string Category, string Status,
    long Size, long Downloaded, long Uploaded, double DownSpeed, double UpSpeed, int Seeds, int Peers, double Ratio,
    bool Sequential, string? Error, DateTimeOffset? CreatedAt, DateTimeOffset? CompletedAt, DateTimeOffset? ScheduledAt, int FileCount = 1);

public sealed record TorrentFileInfo(int Index, string Path, long Size, long Downloaded, string Priority);
public sealed record TorrentPeerInfo(string Address, string Client, double Progress, double DownSpeed, double UpSpeed, bool Encrypted);
public sealed record TorrentTrackerInfo(string Url, string Status, int Seeds, int Peers, DateTimeOffset? NextAnnounce, bool Editable);
public sealed record TorrentDetails(string InfoHash, long TotalSize, double ActiveSeconds, bool Private,
    IReadOnlyList<TorrentFileInfo> Files, IReadOnlyList<TorrentPeerInfo> Peers, IReadOnlyList<TorrentTrackerInfo> Trackers);
public sealed record TorrentInspection(string Token, string Name, bool Ready, string Category, IReadOnlyList<TorrentFileInfo> Files);
public sealed record TorrentSettings(
    int MaxActive, int DownloadLimitKbps, int UploadLimitKbps, double StopRatio, int StopMinutes, int Port, bool PortForwarding,
    bool Dht, bool PeerExchange, bool LocalDiscovery, string Encryption, string BlocklistPath, bool HandleLinks, bool OpenDownloadedTorrents,
    string? MissingBlocklist = null);
