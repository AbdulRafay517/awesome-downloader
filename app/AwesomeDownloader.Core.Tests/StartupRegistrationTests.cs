using AwesomeDownloader.Core;
using Microsoft.Win32;

namespace AwesomeDownloader.Core.Tests;

public sealed class StartupRegistrationTests : IDisposable
{
    private readonly string _root = $@"Software\AwesomeDownloaderTests\{Guid.NewGuid():N}";
    private string RunKey => _root + @"\Run";

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);

    private object? Read(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(name);
    }

    [Fact]
    public void SyncWritesValueAndRemovesElectronEntries()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            key.SetValue("com.awesomedownloader.desktop", @"C:\old\Awesome Downloader.exe --background");
            key.SetValue("Other", "x.exe");
        }

        StartupRegistration.Sync(true, @"C:\new\AwesomeDownloader.exe", RunKey);

        Assert.Equal("\"C:\\new\\AwesomeDownloader.exe\" --background", Read("Awesome Downloader"));
        Assert.Null(Read("com.awesomedownloader.desktop"));
        Assert.Equal("x.exe", Read("Other"));

        StartupRegistration.Sync(false, @"C:\new\AwesomeDownloader.exe", RunKey);

        Assert.Null(Read("Awesome Downloader"));
        Assert.Equal("x.exe", Read("Other"));
    }
}
