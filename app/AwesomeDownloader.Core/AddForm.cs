using System.Globalization;

namespace AwesomeDownloader.Core;

// renderer #add-form submit validation; messages are verbatim.
public static class AddForm
{
    public static bool IsMagnet(string address) => address.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase);

    public static List<string> Urls(string text, string filename)
    {
        // A WinUI TextBox separates lines with a bare \r.
        var urls = text.Split(['\r', '\n']).Select(u => u.Trim()).Where(u => u.Length > 0).ToList();
        if (urls.Count == 0) throw new ArgumentException("Enter at least one download address.");
        foreach (var url in urls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) throw new ArgumentException($"Invalid address: {url}");
            if (parsed.Scheme is not ("http" or "https") && !IsMagnet(url)) throw new ArgumentException("Download addresses must begin with http://, https:// or magnet:.");
        }
        if (filename.Length > 0 && urls.Exists(IsMagnet)) throw new ArgumentException("A custom file name cannot be used with a magnet link.");
        if (filename.Length > 0 && urls.Count != 1) throw new ArgumentException("A custom file name can only be used for a single address.");
        return urls;
    }

    // Local date + time → UTC in Date.toISOString() form, which the engine parses with new Date().
    public static string? ScheduledAt(DateTime? localDate, TimeSpan? time, DateTimeOffset now)
    {
        if (localDate is null && time is null) return null;
        var local = DateTime.SpecifyKind((localDate ?? now.LocalDateTime).Date + (time ?? TimeSpan.Zero), DateTimeKind.Local);
        var at = new DateTimeOffset(local);
        if (at <= now) throw new ArgumentException("Choose a future start time or leave Start at empty.");
        return at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }
}
