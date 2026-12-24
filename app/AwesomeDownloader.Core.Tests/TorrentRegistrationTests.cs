using AwesomeDownloader.Core;
using Microsoft.Win32;

namespace AwesomeDownloader.Core.Tests;

public sealed class TorrentRegistrationTests : IDisposable
{
    private const string Exe = @"C:\A\app.exe";
    private const string Command = "\"C:\\A\\app.exe\" --torrent \"%1\"";
    private const string ForeignCommand = "\"C:\\Program Files\\qBittorrent\\qbittorrent.exe\" \"%1\"";
    private readonly string _root = $@"Software\AwesomeDownloaderTests\{Guid.NewGuid():N}";

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);

    private object? Read(string path, string name = "")
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{path}");
        return key?.GetValue(name);
    }

    private void Write(string path, string name, object value, RegistryValueKind kind = RegistryValueKind.String)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"{_root}\{path}");
        key.SetValue(name, value, kind);
    }

    private void WriteForeignMagnet()
    {
        Write("magnet", "", "URL:qBittorrent magnet");
        Write("magnet", "URL Protocol", "");
        Write(@"magnet\DefaultIcon", "", "%ProgramFiles%\\qBittorrent\\qbittorrent.exe,1", RegistryValueKind.ExpandString);
        Write(@"magnet\shell\open\command", "", ForeignCommand);
    }

    // Every key and value below path, with kinds and unexpanded data.
    private List<string> Dump(string path = "")
    {
        var lines = new List<string>();
        void Walk(string at)
        {
            using var key = Registry.CurrentUser.OpenSubKey(at);
            if (key is null) return;
            lines.Add(at);
            foreach (var name in key.GetValueNames().Order())
                lines.Add($"{at}|{name}|{key.GetValueKind(name)}|{key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)}");
            foreach (var child in key.GetSubKeyNames().Order()) Walk($@"{at}\{child}");
        }
        Walk($@"{_root}\{path}".TrimEnd('\\'));
        return lines;
    }

    [Fact]
    public void EnablingWritesTheHandlerKeys()
    {
        TorrentRegistration.Sync(true, Exe, _root);

        Assert.Equal(Command, Read(@"AwesomeDownloader.Torrent\shell\open\command"));
        Assert.Equal("", Read(@".torrent\OpenWithProgids", "AwesomeDownloader.Torrent"));
        Assert.Equal("URL:Magnet link", Read("magnet"));
        Assert.Equal("", Read("magnet", "URL Protocol"));
        Assert.Equal(Command, Read(@"magnet\shell\open\command"));
    }

    [Fact]
    public void DisablingRemovesOnlyOurKeys()
    {
        Write(".torrent", "", "qBittorrent.File.Torrent");
        Write(@".torrent\OpenWithProgids", "qBittorrent.File.Torrent", "");
        TorrentRegistration.Sync(true, Exe, _root);

        TorrentRegistration.Sync(false, Exe.ToUpperInvariant(), _root);

        Assert.Empty(Dump("AwesomeDownloader.Torrent"));
        Assert.Empty(Dump("magnet"));
        Assert.Null(Read(@".torrent\OpenWithProgids", "AwesomeDownloader.Torrent"));
        Assert.Equal("qBittorrent.File.Torrent", Read(".torrent"));
        Assert.Equal("", Read(@".torrent\OpenWithProgids", "qBittorrent.File.Torrent"));
    }

    [Fact]
    public void DisablingLeavesAnotherClientsMagnet()
    {
        WriteForeignMagnet();
        var before = Dump();

        TorrentRegistration.Sync(false, Exe, _root);

        Assert.Equal(before, Dump());
    }

    [Fact]
    public void DisablingWithNothingRegisteredCreatesNothing()
    {
        TorrentRegistration.Sync(false, Exe, _root);
        Assert.Empty(Dump());
    }

    [Fact]
    public void EnablingOverAnotherClientTakesMagnet()
    {
        WriteForeignMagnet();

        TorrentRegistration.Sync(true, Exe, _root);

        Assert.Equal("URL:Magnet link", Read("magnet"));
        Assert.Equal(Command, Read(@"magnet\shell\open\command"));
    }

    [Fact]
    public void SyncIsIdempotent()
    {
        TorrentRegistration.Sync(true, Exe, _root);
        var first = Dump();

        TorrentRegistration.Sync(true, Exe, _root);

        Assert.Equal(first, Dump());
    }

    [Theory]
    [InlineData("--torrent \"magnet:?xt=urn:btih:abc&dn=a b\"", "magnet:?xt=urn:btih:abc&dn=a b")]
    [InlineData("--torrent \"C:\\My Files\\a b.torrent\"", "C:\\My Files\\a b.torrent")]
    [InlineData("--torrent magnet:?xt=urn:btih:abc", "magnet:?xt=urn:btih:abc")]
    [InlineData("--background", null)]
    [InlineData("--torrent", null)]
    [InlineData("--torrent \"https://evil/x.exe\"", null)]
    [InlineData("--torrent \"C:\\a.txt\"", null)]
    [InlineData("--torrent \"relative.torrent\"", null)]
    // What Windows really passes: the whole command line, executable included.
    [InlineData("\"C:\\Awesome Downloader\\app.exe\" --torrent \"magnet:?xt=urn:btih:abc&dn=50%25+a%20b&tr=udp%3A%2F%2Ft\"", "magnet:?xt=urn:btih:abc&dn=50%25+a%20b&tr=udp%3A%2F%2Ft")]
    [InlineData("\"C:\\Awesome Downloader\\app.exe\" --torrent C:\\a.TORRENT", "C:\\a.TORRENT")]
    [InlineData("--torrent \"MAGNET:?xt=urn:btih:abc\"", "MAGNET:?xt=urn:btih:abc")]
    [InlineData("\"C:\\Awesome Downloader\\app.exe\"", null)]
    [InlineData("", null)]
    [InlineData("magnet:?xt=urn:btih:abc", null)]
    [InlineData("\"C:\\x --torrent magnet:?a\\app.exe\" --background", null)]
    [InlineData("--torrent \"\"", null)]
    [InlineData("--torrent \"C:a.torrent\"", null)]
    [InlineData("--torrent \"\\a.torrent\"", null)]
    // Opening these would read from a place, or through a device, that whoever made the link chose.
    [InlineData("--torrent \"\\\\server\\share\\x.torrent\"", null)]
    [InlineData("--torrent \"//server/share/x.torrent\"", null)]
    [InlineData("--torrent \"\\\\?\\UNC\\server\\share\\x.torrent\"", null)]
    [InlineData("--torrent \"\\\\?\\C:\\x.torrent\"", null)]
    [InlineData("--torrent \"file://server/share/x.torrent\"", null)]
    // A quote inside the link ends it; what follows is not read as another source.
    [InlineData("--torrent \"https://evil/\" --torrent \"magnet:?xt=urn:btih:abc\"", null)]
    public void SourceFromParsesOnlyTorrentSources(string raw, string? expected) => Assert.Equal(expected, TorrentRegistration.SourceFrom(raw));
}
