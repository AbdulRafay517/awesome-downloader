using AwesomeDownloader.Core;
using Microsoft.Win32;

namespace AwesomeDownloader.Core.Tests;

public sealed class TorrentRegistrationTests : IDisposable
{
    private const string Exe = @"C:\A\app.exe";
    private const string Command = "\"C:\\A\\app.exe\" --torrent \"%1\"";
    private const string ForeignCommand = "\"C:\\Program Files\\qBittorrent\\qbittorrent.exe\" \"%1\"";
    // Stands in for HKCU\Software; the file associations below it are under Classes.
    private readonly string _software = $@"Software\AwesomeDownloaderTests\{Guid.NewGuid():N}";
    private string _root => $@"{_software}\Classes";

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_software, throwOnMissingSubKey: false);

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
        TorrentRegistration.Sync(true, Exe, _software);

        Assert.Equal(Command, Read(@"AwesomeDownloader.Torrent\shell\open\command"));
        Assert.Equal("", Read(@".torrent\OpenWithProgids", "AwesomeDownloader.Torrent"));
        Assert.Equal("URL:Magnet link", Read("magnet"));
        Assert.Equal("", Read("magnet", "URL Protocol"));
        Assert.Equal(Command, Read(@"magnet\shell\open\command"));
    }

    private object? ReadSoftware(string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{_software}\{path}");
        return key?.GetValue(name);
    }

    // Without this, Settings > Default apps does not offer the app, so another client keeps magnet links.
    [Fact]
    public void EnablingOffersTheAppInDefaultApps()
    {
        TorrentRegistration.Sync(true, Exe, _software);

        var capabilities = @"AwesomeDownloader\Capabilities";
        Assert.Equal($@"{_software}\{capabilities}", ReadSoftware("RegisteredApplications", "Awesome Downloader"));
        Assert.Equal("Awesome Downloader", ReadSoftware(capabilities, "ApplicationName"));
        Assert.NotNull(ReadSoftware(capabilities, "ApplicationDescription"));
        Assert.Equal("AwesomeDownloader.Magnet", ReadSoftware($@"{capabilities}\URLAssociations", "magnet"));
        Assert.Equal("AwesomeDownloader.Torrent", ReadSoftware($@"{capabilities}\FileAssociations", ".torrent"));
        Assert.Equal("URL:Magnet link", Read("AwesomeDownloader.Magnet"));
        Assert.Equal("", Read("AwesomeDownloader.Magnet", "URL Protocol"));
        Assert.Equal(Command, Read(@"AwesomeDownloader.Magnet\shell\open\command"));
    }

    [Fact]
    public void DisablingWithdrawsTheAppFromDefaultApps()
    {
        // Other applications register in the same key, and the installer keeps its own values beside ours.
        using (var key = Registry.CurrentUser.CreateSubKey($@"{_software}\RegisteredApplications")) key.SetValue("qBittorrent", "x");
        using (var key = Registry.CurrentUser.CreateSubKey($@"{_software}\AwesomeDownloader")) key.SetValue("InstallLocation", "x");
        TorrentRegistration.Sync(true, Exe, _software);

        TorrentRegistration.Sync(false, Exe, _software);

        Assert.Null(ReadSoftware("RegisteredApplications", "Awesome Downloader"));
        Assert.Equal("x", ReadSoftware("RegisteredApplications", "qBittorrent"));
        Assert.Equal("x", ReadSoftware("AwesomeDownloader", "InstallLocation"));
        Assert.Null(Registry.CurrentUser.OpenSubKey($@"{_software}\AwesomeDownloader\Capabilities"));
        Assert.Empty(Dump("AwesomeDownloader.Magnet"));
    }

    [Fact]
    public void DisablingRemovesOnlyOurKeys()
    {
        Write(".torrent", "", "qBittorrent.File.Torrent");
        Write(@".torrent\OpenWithProgids", "qBittorrent.File.Torrent", "");
        TorrentRegistration.Sync(true, Exe, _software);

        TorrentRegistration.Sync(false, Exe.ToUpperInvariant(), _software);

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

        TorrentRegistration.Sync(false, Exe, _software);

        Assert.Equal(before, Dump());
    }

    [Fact]
    public void DisablingWithNothingRegisteredCreatesNothing()
    {
        TorrentRegistration.Sync(false, Exe, _software);
        Assert.Empty(Dump());
        Assert.Null(Registry.CurrentUser.OpenSubKey(_software));
    }

    [Fact]
    public void EnablingOverAnotherClientTakesMagnet()
    {
        WriteForeignMagnet();

        TorrentRegistration.Sync(true, Exe, _software);

        Assert.Equal("URL:Magnet link", Read("magnet"));
        Assert.Equal(Command, Read(@"magnet\shell\open\command"));
    }

    // A leftover default verb or DelegateExecute would make Windows ignore our command.
    [Fact]
    public void EnablingOverAnotherClientLeavesNothingOfItsMagnet()
    {
        WriteForeignMagnet();
        Write(@"magnet\shell", "", "other");
        Write(@"magnet\shell\other\command", "", ForeignCommand);
        Write(@"magnet\shell\open\command", "DelegateExecute", "{00000000-0000-0000-0000-000000000001}");

        TorrentRegistration.Sync(true, Exe, _software);

        var magnet = $@"{_root}\magnet";
        Assert.Equal(
        [
            magnet,
            $"{magnet}||String|URL:Magnet link",
            $"{magnet}|URL Protocol|String|",
            $@"{magnet}\shell",
            $@"{magnet}\shell\open",
            $@"{magnet}\shell\open\command",
            $@"{magnet}\shell\open\command||String|{Command}",
        ], Dump("magnet"));
    }

    [Fact]
    public void SyncIsIdempotent()
    {
        TorrentRegistration.Sync(true, Exe, _software);
        var first = Dump();

        TorrentRegistration.Sync(true, Exe, _software);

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
    // An alternate data stream of another file.
    [InlineData("--torrent \"C:\\x:evil.torrent\"", null)]
    [InlineData("--torrent \"C:\\x.torrent:evil.torrent\"", null)]
    [InlineData("--torrent \"C:\\dir:s\\a.torrent\"", null)]
    [InlineData("--torrent \"C:\\x.txt::$DATA.torrent\"", null)]
    // A legacy device name, in any segment and with any extension: reading COM1 can hang.
    [InlineData("--torrent \"C:\\x\\CON.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\PRN.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\AUX.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\NUL.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\COM0.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\COM1.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\COM9.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\LPT0.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\LPT1.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\LPT9.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\COM\u00B9.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\com\u00B2.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\LPT\u00B3.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\CONIN$.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\CONOUT$.torrent\"", null)]
    [InlineData("--torrent \"C:\\nul.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\Com1.a.torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\NUL .torrent\"", null)]
    [InlineData("--torrent \"C:\\x\\NUL. .torrent\"", null)]
    [InlineData("--torrent \"C:\\NUL\\a.torrent\"", null)]
    [InlineData("--torrent \"C:\\aux.dir\\a.torrent\"", null)]
    [InlineData("--torrent \"C:\\NUL \\a.torrent\"", null)]
    [InlineData("--torrent \"C:/x/COM1.torrent\"", null)]
    // Names that only contain one are ordinary files.
    [InlineData("--torrent \"C:\\console.torrent\"", "C:\\console.torrent")]
    [InlineData("--torrent \"C:\\com10.torrent\"", "C:\\com10.torrent")]
    [InlineData("--torrent \"C:\\com.torrent\"", "C:\\com.torrent")]
    [InlineData("--torrent \"C:\\my nul.torrent\"", "C:\\my nul.torrent")]
    [InlineData("--torrent \"C:\\a.nul.torrent\"", "C:\\a.nul.torrent")]
    [InlineData("--torrent \"C:\\nullable\\a.torrent\"", "C:\\nullable\\a.torrent")]
    // A quote inside the link ends it; what follows is not read as another source.
    [InlineData("--torrent \"https://evil/\" --torrent \"magnet:?xt=urn:btih:abc\"", null)]
    public void SourceFromParsesOnlyTorrentSources(string raw, string? expected) => Assert.Equal(expected, TorrentRegistration.SourceFrom(raw));
}
