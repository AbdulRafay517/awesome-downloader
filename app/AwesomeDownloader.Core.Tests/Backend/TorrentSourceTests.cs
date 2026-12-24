using System.Net;
using System.Text;
using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class TorrentSourceTests : IDisposable
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private const string NotATorrent = "This is not a valid torrent file.";
    private const string Unsafe = "This torrent contains unsafe file paths.";
    private const string BadFolder = "This torrent has a folder name that Windows does not allow.";

    private readonly string _root = Directory.CreateTempSubdirectory("ad-torrent-source-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string TwoFiles() => TorrentFixture.Create(_root, ("a.bin", 40000), (@"sub\b.bin", 1000)).TorrentPath;

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string Message(Action action) => Assert.Throws<InvalidOperationException>(action).Message;

    [Fact]
    public void ParsesATorrentFile()
    {
        var (path, _, hash) = TorrentFixture.Create(_root, ("a.bin", 40000), ("b.bin", 1000));
        var source = TorrentSource.Parse(path);
        Assert.Equal("fixture", source.Name);
        Assert.Matches("^[0-9a-f]{40}$", source.InfoHash);
        Assert.Equal(hash, source.InfoHash);
        Assert.Equal(File.ReadAllBytes(path), source.Metadata);
        Assert.Null(source.Magnet);
    }

    [Fact]
    public void ParsesAMagnetLink()
    {
        var link = $"magnet:?xt=urn:btih:{Hash.ToUpperInvariant()}&dn=My%20File";
        Assert.Equal(new TorrentSource(Hash, "My File", link, null), TorrentSource.Parse(link));
    }

    [Theory]
    [InlineData("")]
    [InlineData("&dn=")]
    public void MagnetWithoutANameUsesTheHash(string suffix) =>
        Assert.Equal(Hash, TorrentSource.Parse($"magnet:?xt=urn:btih:{Hash}{suffix}").Name);

    [Theory]
    [InlineData("magnet:?dn=nohash", "This is not a valid magnet link.")]
    [InlineData("magnet:?xt=urn:btih:zzzz", "This is not a valid magnet link.")]
    [InlineData("magnet:", "This is not a valid magnet link.")]
    [InlineData("", NotATorrent)]
    [InlineData("relative.torrent", NotATorrent)]
    public void InvalidSourcesAreRejected(string source, string message) =>
        Assert.Equal(message, Message(() => TorrentSource.Parse(source)));

    [Fact]
    public void InvalidFilesAreRejected()
    {
        Assert.Equal(NotATorrent, Message(() => TorrentSource.Parse(Write("empty.torrent", []))));
        Assert.Equal(NotATorrent, Message(() => TorrentSource.Parse(Write("photo.torrent", [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 0x4A, 0x46, 0x49, 0x46]))));
        Assert.Equal(NotATorrent, Message(() => TorrentSource.Parse(Path.Combine(_root, "missing.torrent"))));
    }

    [Fact]
    public void ATorrentThatMonoTorrentRefusesForAnotherReasonHasNoUnsafePaths() =>
        Assert.Equal(NotATorrent, Message(() => TorrentSource.Parse(TorrentFixture.WithPaddingFirst(TwoFiles()))));

    [Fact]
    public void ALockedFileIsReportedAsUnreadable()
    {
        var path = TwoFiles();
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.StartsWith("The torrent file could not be read: ", Message(() => TorrentSource.Parse(path)));
    }

    [Fact]
    public void FilesOverTenMebibytesAreRejected()
    {
        // Bytes after the metadata are ignored, so only the size makes this one invalid.
        var path = TwoFiles();
        using (var file = File.OpenWrite(path)) file.SetLength(10 * 1024 * 1024);
        Assert.Equal("fixture", TorrentSource.Parse(path).Name);
        using (var file = File.OpenWrite(path)) file.SetLength(10 * 1024 * 1024 + 1);
        Assert.Equal(NotATorrent, Message(() => TorrentSource.Parse(path)));
    }

    // MonoTorrent decodes recursively: without a depth check these overflow the stack and kill the process.
    [Theory]
    [InlineData("d1:a")]
    [InlineData("d4294967297:a")]
    public void DeeplyNestedFilesAreRejected(string start) =>
        Assert.Equal(NotATorrent, Message(() => TorrentSource.Parse(Write("deep.torrent", Encoding.ASCII.GetBytes(start + new string('l', 1_000_000))))));

    [Theory]
    [InlineData(@"..\..\Startup\x.exe")]
    [InlineData(@"C:\Windows\x.exe")]
    [InlineData(@"\\server\share\x.exe")]
    [InlineData("ok/../../x.exe")]
    [InlineData(@"\Windows\x.exe")]
    [InlineData(@"ok\..")]
    [InlineData("C:x")]
    [InlineData(@"..\Season: 01\x.mkv")]
    [InlineData("COM\u0001\\x.bin")] // MonoTorrent turns the control character into a digit.
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData(@"sub\Lpt1.tar.gz")]
    [InlineData(@"AUX\x.bin")]
    [InlineData("sub/prn /x.bin")]
    [InlineData("LPT\u00B2.txt")]
    [InlineData(@"SUB\B.BIN")] // The other file is sub\b.bin, which is the same file on disk.
    public void UnsafeFilePathsAreRejected(string path)
    {
        var torrent = TorrentFixture.WithFilePath(TwoFiles(), path);
        Assert.Equal(Unsafe, Message(() => TorrentSource.Files(File.ReadAllBytes(torrent))));
        Assert.Equal(Unsafe, Message(() => TorrentSource.Parse(torrent)));
    }

    // The name becomes the folder of a multi-file torrent and the file of a single-file one.
    [Theory]
    [InlineData("..")]
    [InlineData(@"..\Startup")]
    [InlineData(@"C:\Windows")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("com1")]
    [InlineData("NUL.S01")]
    public void UnsafeNamesAreRejected(string name)
    {
        var several = TorrentFixture.WithName(TwoFiles(), name);
        Assert.Equal(Unsafe, Message(() => TorrentSource.Files(File.ReadAllBytes(several))));
        if (name.Length == 0) return; // MonoTorrent does not load a single file without a name.
        var single = TorrentFixture.AsSingleFile(TorrentFixture.Create(Path.Combine(_root, "single"), ("a.bin", 1000)).TorrentPath, name);
        Assert.Equal(Unsafe, Message(() => TorrentSource.Files(File.ReadAllBytes(single))));
    }

    // MonoTorrent uses these characters as they are in a folder name, but replaces them in a file name.
    [Theory]
    [InlineData("Star Trek: Picard S01", "episode.mkv")]
    [InlineData("What If?", "episode.mkv")]
    [InlineData("a*b", "episode.mkv")]
    [InlineData("a<b", "episode.mkv")]
    [InlineData("a>b", "episode.mkv")]
    [InlineData("a\"b", "episode.mkv")]
    [InlineData("Show", @"Season: 01\episode.mkv")]
    [InlineData("Show", @"Season 01\Part?\episode.mkv")]
    [InlineData("Show", @"Season 1 \episode.mkv")]
    [InlineData("Show", @"Vol..\episode.mkv")]
    [InlineData("Show", @"Vol. .\episode.mkv")]
    public void FolderNamesThatWindowsForbidsAreRejected(string name, string path)
    {
        var torrent = TorrentFixture.WithName(TorrentFixture.WithFilePath(TwoFiles(), path), name);
        Assert.Equal(BadFolder, Message(() => TorrentSource.Files(File.ReadAllBytes(torrent))));
        Assert.Equal(BadFolder, Message(() => TorrentSource.Parse(torrent)));
    }

    [Theory]
    [InlineData(@"console\null.txt")]
    [InlineData(@"COM10\my con.txt")]
    public void NamesThatOnlyResembleADeviceAreAccepted(string path) =>
        Assert.Equal(path, TorrentSource.Files(File.ReadAllBytes(TorrentFixture.WithFilePath(TwoFiles(), path)))[0].Path);

    [Fact]
    public void FilesListsEveryFileWithItsSize() =>
        Assert.Equal(
            [new TorrentFileInfo(0, "a.bin", 40000, 0, "normal"), new TorrentFileInfo(1, @"sub\b.bin", 1000, 0, "normal")],
            TorrentSource.Files(File.ReadAllBytes(TwoFiles())));

    [Fact]
    public void BlocklistParsesRangesAndSkipsJunk()
    {
        string[] lines = ["Bad guys:1.2.3.0-1.2.3.255", "# comment", "", "nonsense", "x:9.9.9.9-9.9.9.1", "v6:::1-::2", "short:1-2", "big:1.2.3.4-1.2.3.256"];
        Assert.Equal([(IPAddress.Parse("1.2.3.0"), IPAddress.Parse("1.2.3.255"))], Blocklist.Parse(lines));
    }

    [Fact]
    public void BlocklistReadsPaddedNumbersAsDecimalAndNamesWithColons() =>
        Assert.Equal(
            [(IPAddress.Parse("10.0.0.8"), IPAddress.Parse("200.0.0.1"))],
            Blocklist.Parse(["a:b - c: 010.000.000.008 - 200.000.000.001 "]));
}
