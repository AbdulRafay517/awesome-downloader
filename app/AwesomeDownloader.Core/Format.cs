using System.Globalization;

namespace AwesomeDownloader.Core;

public static class Format
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    private static double Numeric(double? value) => value is { } v && double.IsFinite(v) && v > 0 ? v : 0;

    public static string Bytes(double value)
    {
        var size = Numeric(value);
        if (size == 0) return "0 B";
        var power = (int)Math.Max(0, Math.Min(4, Math.Floor(Math.Log(size) / Math.Log(1024))));
        return (size / Math.Pow(1024, power)).ToString(power > 0 ? "0.00" : "0", Inv) + " " + Units[power];
    }

    public static string Duration(double seconds) =>
        seconds < 60 ? $"{Math.Ceiling(seconds).ToString("0", Inv)} sec"
        : seconds < 3600 ? $"{Math.Ceiling(seconds / 60).ToString("0", Inv)} min"
        : $"{Math.Floor(seconds / 3600).ToString("0", Inv)} hr {Math.Floor(seconds % 3600 / 60).ToString("0", Inv)} min";

    public static string StatusOf(Download d)
    {
        var value = (string.IsNullOrEmpty(d.Status) ? "queued" : d.Status).ToLowerInvariant();
        return value switch
        {
            "active" or "running" => "downloading",
            "probing" => "connecting",
            "complete" or "done" => "completed",
            "error" => "failed",
            "canceled" => "cancelled",
            "pending" => "queued",
            _ => value,
        };
    }

    public static string CategoryOf(Download d)
    {
        var value = (d.Category ?? "").ToLowerInvariant();
        if (value.Contains("video")) return "Video";
        if (value.Contains("audio") || value.Contains("music")) return "Audio";
        if (value.Contains("doc") || value.Contains("text")) return "Documents";
        if (value.Contains("arch") || value.Contains("compress")) return "Archives";
        if (value.Contains("program")) return "Programs";
        return "Other";
    }

    public static string TimeLeft(Download d)
    {
        var total = Numeric(d.Total);
        if (total == 0) total = Numeric(d.StreamProgress?.EstimatedBytes);
        var speed = Numeric(d.Speed);
        if (total == 0 || speed == 0) return "";
        var seconds = Math.Max(0, Math.Ceiling((total - Numeric(d.Downloaded)) / speed));
        return (Numeric(d.Total) == 0 || d.Estimated ? "≈ " : "") + Duration(seconds);
    }

    public static string SizeLabel(Download d)
    {
        if (Numeric(d.Total) > 0) return (d.Estimated ? "≈ " : "") + Bytes(d.Total!.Value);
        if (Numeric(d.StreamProgress?.EstimatedBytes) > 0) return "≈ " + Bytes(d.StreamProgress!.EstimatedBytes!.Value);
        return d.Kind == "hls" ? "Calculating from segments…" : "Not supplied by server";
    }

    public static double? Percentage(Download d)
    {
        if (StatusOf(d) == "completed") return 100;
        if (Numeric(d.Total) > 0) return Math.Min(100, Numeric(d.Downloaded) / Numeric(d.Total) * 100);
        if (d.StreamProgress is { Total: not 0 } sp) return (double)sp.Completed / sp.Total * 100;
        return null;
    }

    public static bool IsTorrent(Download d) => d.Kind == "torrent";

    public static bool IsFinished(Download d) => StatusOf(d) == "completed" || (IsTorrent(d) && StatusOf(d) == "seeding");

    public static bool CanSeedAgain(Download d) => IsTorrent(d) && StatusOf(d) == "completed";

    public static bool CanResume(Download d) =>
        !d.NeedsReview && StatusOf(d) is "paused" or "queued" or "scheduled" or "failed" or "cancelled";

    public static bool CanPause(Download d) =>
        (!d.NeedsReview && StatusOf(d) is "downloading" or "connecting" or "queued" or "scheduled" or "assembling")
        || (IsTorrent(d) && StatusOf(d) is "metadata" or "checking" or "seeding");

    public static bool Matches(Download d, string filter, string? category, string search)
    {
        var status = StatusOf(d);
        if (filter == "completed" && !IsFinished(d)) return false;
        if (filter == "unfinished" && IsFinished(d)) return false;
        if (filter == "queued" && status is not ("queued" or "scheduled" or "paused")) return false;
        if (filter is "torrents" or "torrentsDownloading" or "torrentsSeeding" && !IsTorrent(d)) return false;
        if (filter == "torrentsDownloading" && IsFinished(d)) return false;
        if (filter == "torrentsSeeding" && status != "seeding") return false;
        if (!string.IsNullOrEmpty(category) && CategoryOf(d) != category) return false;
        return string.IsNullOrEmpty(search)
            || $"{d.Filename} {d.Url}".Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    // file-icons.cjs extensionKey: the lowercased extension of filename (else path), or "" when it is not 1-12 alphanumerics.
    public static string ExtensionKey(Download d)
    {
        var extension = System.IO.Path.GetExtension(d.Filename is { Length: > 0 } f ? f : d.Path ?? "").ToLowerInvariant();
        return extension.Length is >= 2 and <= 13 && extension.Skip(1).All(char.IsAsciiLetterOrDigit) ? extension : "";
    }
}
