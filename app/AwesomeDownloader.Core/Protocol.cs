namespace AwesomeDownloader.Core;

public sealed record Snapshot(IReadOnlyList<Download> Downloads, Settings Settings, Integration Integration);

public sealed record Download(
    string Id, string? Url, string? Filename, string? Directory, string? Path, string? Category,
    string? Description, string? Status, long? Downloaded, long? Total, double? Speed, string? Error,
    DateTimeOffset? CreatedAt, DateTimeOffset? ScheduledAt, bool NeedsReview, bool Estimated, string? Kind,
    StreamProgress? StreamProgress, IReadOnlyList<ConnectionProgress>? ConnectionsProgress,
    bool? Resumable = null, double? Duration = null, string? Notice = null);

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
