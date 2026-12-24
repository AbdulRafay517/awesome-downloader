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

    public static TorrentSource Parse(string source)
    {
        if (source.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            if (!MagnetLink.TryParse(source, out var link)) throw new InvalidOperationException("This is not a valid magnet link.");
            var hash = Hex(link.InfoHashes);
            return new(hash, string.IsNullOrWhiteSpace(link.Name) ? hash : link.Name, source, null);
        }
        if (!Path.IsPathFullyQualified(source) || !File.Exists(source) || new FileInfo(source).Length > MaxFileBytes)
            throw new InvalidOperationException(NotATorrent);
        var metadata = File.ReadAllBytes(source);
        var torrent = Load(metadata);
        return new(Hex(torrent.InfoHashes), torrent.Name, null, metadata);
    }

    public static IReadOnlyList<TorrentFileInfo> Files(byte[] metadata) =>
        [.. Load(metadata).Files.Select((f, i) => new TorrentFileInfo(i, f.Path, f.Length, 0, "normal"))];

    private static string Hex(InfoHashes hashes) => hashes.V1OrV2.ToHex().ToLowerInvariant();

    private static Torrent Load(byte[] metadata)
    {
        if (!CanDecode(metadata)) throw new InvalidOperationException(NotATorrent);
        Torrent torrent;
        try { torrent = Torrent.Load(metadata); }
        // MonoTorrent refuses some unsafe paths itself, with a bare ArgumentException.
        catch (ArgumentException e) when (e.GetType() == typeof(ArgumentException) && e.ParamName is null) { throw new InvalidOperationException(UnsafePaths, e); }
        catch (Exception e) { throw new InvalidOperationException(NotATorrent, e); }
        // The name is the folder of a multi-file torrent.
        if (torrent.Files.Select(f => f.Path).Append(torrent.Name).Any(IsUnsafe)) throw new InvalidOperationException(UnsafePaths);
        return torrent;
    }

    // Windows drops trailing dots and spaces, so a segment of only those is empty, "." or "..". A leading separator makes an empty one.
    private static bool IsUnsafe(string path) =>
        path.Contains(':') || TorrentRegistration.HasDeviceName('\\' + path) || path.Replace('/', '\\').Split('\\').Any(segment => segment.TrimEnd('.', ' ').Length == 0);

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
