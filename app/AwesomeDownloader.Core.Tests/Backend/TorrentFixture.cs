using MonoTorrent;
using MonoTorrent.BEncoding;

namespace AwesomeDownloader.Core.Tests.Backend;

internal static class TorrentFixture
{
    // DataDirectory is the save directory to seed from: the folder itself for one file, its parent for several.
    public static (string TorrentPath, string DataDirectory, string InfoHash) Create(string root, params (string Path, int Bytes)[] files)
    {
        var data = Path.Combine(root, "data");
        var folder = Path.Combine(data, "fixture");
        foreach (var (path, bytes) in files)
        {
            var target = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var content = new byte[bytes];
            new Random(bytes).NextBytes(content);
            File.WriteAllBytes(target, content);
        }
        var torrentPath = Path.Combine(root, "fixture.torrent");
        new TorrentCreator(TorrentType.V1Only) { PieceLength = 32768 }.Create(new TorrentFileSource(folder), torrentPath);
        return (torrentPath, files.Length == 1 ? folder : data, Torrent.Load(torrentPath).InfoHashes.V1OrV2.ToHex().ToLowerInvariant());
    }

    public static string WithFilePath(string torrentPath, string newRelativePath) => Rewrite(torrentPath, info =>
    {
        if (info.TryGetValue("files", out var files))
            ((BEncodedDictionary)((BEncodedList)files)[0])["path"] = new BEncodedList { new BEncodedString(newRelativePath) };
        else
            info["name"] = new BEncodedString(newRelativePath);
    });

    public static string WithName(string torrentPath, string name) => Rewrite(torrentPath, info => info["name"] = new BEncodedString(name));

    private static string Rewrite(string torrentPath, Action<BEncodedDictionary> change)
    {
        var torrent = BEncodedValue.Decode<BEncodedDictionary>(File.ReadAllBytes(torrentPath));
        change((BEncodedDictionary)torrent["info"]);
        var target = Path.Combine(Path.GetDirectoryName(torrentPath)!, Guid.NewGuid().ToString("N") + ".torrent");
        File.WriteAllBytes(target, torrent.Encode());
        return target;
    }
}
