using System.Text.RegularExpressions;
using System.Web;

namespace AwesomeDownloader.Core.Backend;

public static partial class YouTube
{
    private static readonly string[] Hosts = ["youtube.com", "www.youtube.com", "m.youtube.com"];

    public static string? YoutubeUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var u) || u.Scheme != "https" || u.UserInfo.Length > 0) return null;
        var host = u.Host.ToLowerInvariant();
        var id = host == "youtu.be" ? u.AbsolutePath[1..]
            : !Hosts.Contains(host) ? null
            : u.AbsolutePath == "/watch" ? HttpUtility.ParseQueryString(u.Query)["v"]
            : ShortOrEmbed().Match(u.AbsolutePath) is { Success: true } m ? m.Groups[2].Value : null;
        return VideoId().IsMatch(id ?? "") ? "https://www.youtube.com/watch?v=" + id : null;
    }

    [GeneratedRegex(@"^/(shorts|embed)/([^/]+)\z")]
    private static partial Regex ShortOrEmbed();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}\z")]
    private static partial Regex VideoId();
}
