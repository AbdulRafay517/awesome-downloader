using System.Globalization;
using System.Net;
using MonoTorrent;

namespace AwesomeDownloader.Core.Backend;

internal sealed record TorrentSource(string InfoHash, string Name, string? Magnet, byte[]? Metadata)
{
    private const int MaxFileBytes = 10 * 1024 * 1024;
    private const int MaxDepth = 200;
    private const string NotATorrent = "This is not a valid torrent file.";
    private const string UnsafePaths = "This torrent contains unsafe file paths.";
    private const string BadFolder = "This torrent has a folder name that Windows does not allow.";
    // MonoTorrent replaces the other characters that Windows forbids, and in a file name these too.
    private static readonly char[] NotInFolders = [':', '?', '*', '<', '>', '"'];

    public static TorrentSource Parse(string source)
    {
        if (source.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            if (!MagnetLink.TryParse(source, out var link)) throw new InvalidOperationException("This is not a valid magnet link.");
            var hash = Hex(link.InfoHashes);
            return new(hash, string.IsNullOrWhiteSpace(link.Name) ? hash : link.Name, source, null);
        }
        if (!Path.IsPathFullyQualified(source) || !File.Exists(source)) throw new InvalidOperationException(NotATorrent);
        byte[] metadata;
        try { metadata = Read(source); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidOperationException($"The torrent file could not be read: {e.Message}", e); }
        var torrent = Load(metadata);
        return new(Hex(torrent.InfoHashes), torrent.Name, null, metadata);
    }

    // Never more than the size that was checked, also when the file grows meanwhile.
    private static byte[] Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > MaxFileBytes) throw new InvalidOperationException(NotATorrent);
        var bytes = new byte[file.Length];
        return bytes[..file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)];
    }

    public static IReadOnlyList<TorrentFileInfo> Files(byte[] metadata) =>
        [.. Load(metadata).Files.Select((f, i) => new TorrentFileInfo(i, f.Path, f.Length, 0, "normal"))];

    private static string Hex(InfoHashes hashes) => hashes.V1OrV2.ToHex().ToLowerInvariant();

    private static Torrent Load(byte[] metadata)
    {
        if (!CanDecode(metadata)) throw new InvalidOperationException(NotATorrent);
        Torrent torrent;
        try { torrent = Torrent.Load(metadata); }
        // MonoTorrent refuses some unsafe paths itself. Only the text tells that from its other reasons for this exception.
        catch (ArgumentException e) when (e.Message.StartsWith("The path '", StringComparison.Ordinal)) { throw new InvalidOperationException(UnsafePaths, e); }
        catch (Exception e) { throw new InvalidOperationException(NotATorrent, e); }
        List<string> paths = [.. torrent.Files.Select(f => f.Path)];
        // Also as they will be on disk: replacing a character can make a device name.
        if (paths.Append(torrent.Name).Concat(paths.Select(EscapeFile)).Append(EscapeFolder(torrent.Name)).Any(IsUnsafe)) throw new InvalidOperationException(UnsafePaths);
        // The name is the folder of a multi-file torrent.
        var folders = paths.Select(p => p[..(p.LastIndexOf('\\') + 1)]);
        if (paths.Count > 1) folders = folders.Append(torrent.Name);
        if (folders.Any(f => f.IndexOfAny(NotInFolders) >= 0)) throw new InvalidOperationException(BadFolder);
        // Windows drops one dot at the end of a folder inside the torrent, but nothing more: the folder it makes would have another name.
        if (paths.SelectMany(p => p.Split('\\')[..^1]).Any(s => (s.EndsWith('.') ? s[..^1] : s) is [.., '.' or ' '])) throw new InvalidOperationException(BadFolder);
        // Two files with one name on disk would overwrite each other for ever.
        if (paths.Select(p => FileOnDisk(@"C:\", p)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Count) throw new InvalidOperationException(UnsafePaths);
        return torrent;
    }

    // Windows drops trailing dots and spaces, so a segment of only those is empty, "." or "..". A leading separator makes an empty one.
    private static bool IsUnsafe(string path) =>
        (path.Length > 1 && char.IsAsciiLetter(path[0]) && path[1] == ':') || TorrentRegistration.HasDeviceName('\\' + path)
        || path.Replace('/', '\\').Split('\\').Any(segment => segment.TrimEnd('.', ' ').Length == 0);

    // Where MonoTorrent puts a torrent saved in directory. A full path, because MonoTorrent makes it one: that drops a dot at the end of the name.
    public static string FolderOnDisk(string directory, string name) => Path.GetFullPath(Path.Combine(directory, EscapeFolder(name)));

    // The same for a file in that folder, or in directory itself for a single-file torrent.
    public static string FileOnDisk(string folder, string path) => Path.GetFullPath(Path.Combine(folder, EscapeFile(path)));

    // These replace characters the way MonoTorrent does; its own functions are internal.
    private static string EscapeFolder(string path) => Escape(path, Path.GetInvalidPathChars(), c => $"{(int)c:x}");

    // Only a backslash separates here: a slash is one more character that MonoTorrent replaces.
    private static string EscapeFile(string path)
    {
        var start = path.LastIndexOf('\\') + 1;
        return EscapeFolder(path[..start]) + Escape(path[start..], Path.GetInvalidFileNameChars(), c => $"_{(int)c:x}_");
    }

    private static string Escape(string text, char[] invalid, Func<char, string> replacement) =>
        string.Concat(text.Select(c => invalid.Contains(c) ? replacement(c) : c.ToString()));

    // MonoTorrent decodes nested lists recursively with no limit, and a stack overflow cannot be caught: it would end the app.
    private static bool CanDecode(ReadOnlySpan<byte> data)
    {
        var depth = 0;
        for (var i = 0; i < data.Length; i++)
        {
            switch (data[i])
            {
                case (byte)'d' or (byte)'l':
                    if (++depth > MaxDepth) return false;
                    break;
                case (byte)'e':
                    if (--depth <= 0) return true;
                    break;
                case (byte)'i':
                    while (i < data.Length && data[i] != 'e') i++;
                    break;
                case >= (byte)'0' and <= (byte)'9':
                    long length = 0;
                    for (; i < data.Length && char.IsAsciiDigit((char)data[i]); i++)
                    {
                        length = length * 10 + data[i] - '0';
                        if (length > data.Length) return false;
                    }
                    if (i >= data.Length || data[i] != ':') return false;
                    i += (int)length;
                    break;
                default:
                    return false;
            }
        }
        return false;
    }
}

internal static class Blocklist
{
    public static List<(IPAddress Start, IPAddress End)> Parse(IEnumerable<string> lines)
    {
        var ranges = new List<(IPAddress, IPAddress)>();
        foreach (var line in lines)
        {
            if (line.StartsWith('#')) continue;
            var ends = line[(line.LastIndexOf(':') + 1)..].Split('-');
            if (ends.Length == 2 && Address(ends[0]) is { } start && Address(ends[1]) is { } end && start.AsSpan().SequenceCompareTo(end) <= 0)
                ranges.Add((new(start), new(end)));
        }
        return ranges;
    }

    // Not IPAddress.TryParse: it reads the zero-padded numbers some lists use as octal, and accepts "1" as an address.
    private static byte[]? Address(string text)
    {
        var parts = text.Trim().Split('.');
        var bytes = new byte[4];
        if (parts.Length != 4) return null;
        for (var i = 0; i < 4; i++)
            if (!byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i])) return null;
        return bytes;
    }
}
