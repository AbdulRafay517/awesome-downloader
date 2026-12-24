namespace AwesomeDownloader.Core;

public static class ProgressPolicy
{
    public static bool NeedsCloseChoice(Download? d) =>
        d is { NeedsReview: false }
        && (d.Status ?? "").ToLowerInvariant() is not ("complete" or "completed" or "cancelled" or "canceled");

    public static bool ShouldCancelReviewOnClose(Download? d) => d?.NeedsReview == true;

    public static bool ShouldCloseForCancelled(Download? d) =>
        d is null || string.Equals(d.Status, "cancelled", StringComparison.OrdinalIgnoreCase);

    // A downloaded .torrent opens the add-torrent window instead of the completion dialog. A torrent of that name never does.
    public static bool OpensAsTorrent(string? filename, bool exists, bool enabled, bool isFileDownload) =>
        isFileDownload && enabled && exists && filename?.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) == true;
}
