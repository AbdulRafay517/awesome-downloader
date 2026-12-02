using System.Text;
using System.Text.RegularExpressions;

namespace AwesomeDownloader.Core.Backend;

public static partial class Names
{
    public static readonly string[] Categories = ["Video", "Audio", "Archives", "Documents", "Programs", "Other"];

    private static readonly (string Name, Regex Pattern)[] Patterns =
    [
        ("Video", VideoRe()), ("Audio", AudioRe()), ("Archives", ArchiveRe()), ("Documents", DocumentRe()), ("Programs", ProgramRe())
    ];

    [GeneratedRegex(@"\.(mp4|webm|mkv|mov|avi|m4v)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex VideoRe();
    [GeneratedRegex(@"\.(mp3|m4a|aac|flac|ogg|wav)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex AudioRe();
    [GeneratedRegex(@"\.(zip|7z|rar|tar|gz|iso)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex ArchiveRe();
    [GeneratedRegex(@"\.(pdf|docx?|xlsx?|pptx?|txt|csv|epub)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex DocumentRe();
    [GeneratedRegex(@"\.(exe|msi|msix)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex ProgramRe();
    [GeneratedRegex(@"[<>:""/\\|?*\x00-\x1f]", RegexOptions.CultureInvariant)] private static partial Regex InvalidCharsRe();
    [GeneratedRegex(@"[. ]+$")] private static partial Regex TrailingRe();
    [GeneratedRegex(@"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex ReservedRe();
    [GeneratedRegex(@"filename\*\s*=\s*(?:""([^""]*)""|([^;]*))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex ExtendedRe();
    [GeneratedRegex(@"filename=""([^""]+)""|filename=([^;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex PlainRe();
    [GeneratedRegex(@"^UTF-8'[^']*'(.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)] private static partial Regex Utf8ValueRe();

    public static string SafeFilename(string? value)
    {
        var raw = string.IsNullOrEmpty(value) ? "download" : value;
        if (raw.Length >= 2 && raw[1] == ':' && char.IsAsciiLetter(raw[0])) raw = raw[2..];
        var parts = raw.Split('\\', '/');
        var last = parts.LastOrDefault(p => p.Length > 0) ?? "";
        var name = TrailingRe().Replace(InvalidCharsRe().Replace(last, "_"), "");
        if (name.Length > 180)
        {
            var dot = name.LastIndexOf('.');
            var extension = dot > 0 ? name[dot..] : "";
            if (extension.Length > 0 && extension.Length < 180)
                name = TrailingRe().Replace(name[..(name.Length - extension.Length)][..(180 - extension.Length)], "") + extension;
            else
                name = TrailingRe().Replace(name[..180], "");
        }
        if (name.Length == 0 || ReservedRe().IsMatch(name)) name = $"download_{(name.Length == 0 ? "file" : name)}";
        return name;
    }

    public static string SuggestedName(string url, string? contentDisposition)
    {
        var disposition = contentDisposition ?? "";
        var utf = ExtendedRe().Match(disposition);
        var plain = PlainRe().Match(disposition);
        string? extended = null;
        if (utf.Success)
        {
            var m = Utf8ValueRe().Match((utf.Groups[1].Success ? utf.Groups[1].Value : utf.Groups[2].Value).Trim());
            if (m.Success) extended = m.Groups[1].Value;
        }
        Func<string>?[] candidates =
        [
            extended is null ? null : () => DecodeUriComponent(extended),
            plain.Success ? () => (plain.Groups[1].Success ? plain.Groups[1].Value : plain.Groups[2].Value).Trim() : null,
            () => DecodeUriComponent(new Uri(url).AbsolutePath.Split('/').Last())
        ];
        foreach (var candidate in candidates)
        {
            if (candidate is null) continue;
            try
            {
                var name = candidate();
                if (name.Length > 0) return SafeFilename(name);
            }
            catch (Exception e) when (e is FormatException or UriFormatException or ArgumentException) { /* Try the standard fallback. */ }
        }
        return "download";
    }

    public static string CategoryFor(string filename) =>
        Patterns.FirstOrDefault(p => p.Pattern.IsMatch(filename)).Name ?? "Other";

    private static string DecodeUriComponent(string s)
    {
        var decoded = PercentRunRe().Replace(s, m => new UTF8Encoding(false, true).GetString(
            Convert.FromHexString(m.Value.Replace("%", ""))));
        if (PercentRunRe().Replace(s, "").Contains('%')) throw new FormatException("URI malformed");
        return decoded;
    }

    [GeneratedRegex("(?:%[0-9A-Fa-f]{2})+")] private static partial Regex PercentRunRe();
}
