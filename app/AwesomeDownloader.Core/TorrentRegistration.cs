using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AwesomeDownloader.Core;

public static partial class TorrentRegistration
{
    public const string Flag = "--torrent";
    private const string ProgId = "AwesomeDownloader.Torrent";
    private const string MagnetProgId = "AwesomeDownloader.Magnet";
    private const string AppName = "Awesome Downloader";
    private const string CommandKey = @"\shell\open\command";

    public static void Sync(bool enabled, string exePath, string softwareRoot = "Software")
    {
        var classesRoot = $@"{softwareRoot}\Classes";
        var magnetProgId = $@"{classesRoot}\{MagnetProgId}";
        var capabilities = $@"{softwareRoot}\AwesomeDownloader\Capabilities";
        var registered = $@"{softwareRoot}\RegisteredApplications";
        var progId = $@"{classesRoot}\{ProgId}";
        var openWith = $@"{classesRoot}\.torrent\OpenWithProgids";
        var magnet = $@"{classesRoot}\magnet";
        if (enabled)
        {
            var command = $"\"{exePath}\" {Flag} \"%1\"";
            Set(progId + CommandKey, "", command);
            Set(openWith, ProgId, "");
            // Another client's leftovers, such as a default verb or DelegateExecute, would make Windows ignore our command.
            if (Command(magnet) != command) Registry.CurrentUser.DeleteSubKeyTree(magnet, throwOnMissingSubKey: false);
            Set(magnet, "", "URL:Magnet link");
            Set(magnet, "URL Protocol", "");
            Set(magnet + CommandKey, "", command);
            // Settings > Default apps offers only registered applications. Without this another client keeps magnet links.
            Set(magnetProgId, "", "URL:Magnet link");
            Set(magnetProgId, "URL Protocol", "");
            Set(magnetProgId + CommandKey, "", command);
            Set(capabilities, "ApplicationName", AppName);
            Set(capabilities, "ApplicationDescription", "Downloads files and torrents.");
            Set($@"{capabilities}\URLAssociations", "magnet", MagnetProgId);
            Set($@"{capabilities}\FileAssociations", ".torrent", ProgId);
            Set(registered, AppName, capabilities);
            return;
        }
        Registry.CurrentUser.DeleteSubKeyTree(magnetProgId, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(capabilities, throwOnMissingSubKey: false);
        using (var key = Registry.CurrentUser.OpenSubKey(registered, writable: true)) key?.DeleteValue(AppName, throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree(progId, throwOnMissingSubKey: false);
        using (var key = Registry.CurrentUser.OpenSubKey(openWith, writable: true)) key?.DeleteValue(ProgId, throwOnMissingValue: false);
        // Another client may have taken magnet links since; its key stays.
        if (Command(magnet)?.Contains(exePath, StringComparison.OrdinalIgnoreCase) == true)
            Registry.CurrentUser.DeleteSubKeyTree(magnet, throwOnMissingSubKey: false);
    }

    // The only gate for a launch argument, which any web page can cause: a magnet link or a .torrent on a local drive, nothing else.
    public static string? SourceFrom(string rawArguments)
    {
        var source = Tokens().Matches(rawArguments).Select(m => m.Groups["quoted"].Success ? m.Groups["quoted"].Value : m.Value)
            .SkipWhile(t => !t.Equals(Flag, StringComparison.OrdinalIgnoreCase)).ElementAtOrDefault(1);
        if (source is null) return null;
        if (AddForm.IsMagnet(source)) return source;
        // A path starting with a separator is a network share or a device: reading it would contact a server the sender chose.
        // A second colon names an alternate data stream; a legacy device name such as COM1 can hang the read.
        return Path.IsPathFullyQualified(source) && source[0] is not ('\\' or '/') && source.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
            && source.IndexOf(':', 2) < 0 && !HasDeviceName(source) ? source : null;
    }

    internal static bool HasDeviceName(string path) => DeviceName().IsMatch(path);

    private static void Set(string path, string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true);
        key.SetValue(name, value);
    }

    private static string? Command(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path + CommandKey);
        return key?.GetValue("") as string;
    }

    // Quoted text is one token, spaces included.
    [GeneratedRegex("\"(?<quoted>[^\"]*)\"|[^\\s\"]+")]
    private static partial Regex Tokens();

    // A whole path segment, up to its first dot; Windows ignores the spaces before that dot.
    [GeneratedRegex(@"[\\/](CON|PRN|AUX|NUL|(COM|LPT)[0-9¹²³]|CON(IN|OUT)\$) *([.\\/]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();
}
