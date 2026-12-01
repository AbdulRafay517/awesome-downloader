using Microsoft.Win32;

namespace AwesomeDownloader.Core;

public static class StartupRegistration
{
    private const string ValueName = "Awesome Downloader";
    private const string ElectronExe = "Awesome Downloader.exe";

    public static void Sync(bool enabled, string exePath, string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run")
    {
        using var key = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true);
        foreach (var name in key.GetValueNames())
        {
            if (name == ValueName) continue;
            if (key.GetValue(name) is string data && data.Contains(ElectronExe, StringComparison.OrdinalIgnoreCase))
                key.DeleteValue(name, throwOnMissingValue: false);
        }
        if (enabled) key.SetValue(ValueName, $"\"{exePath}\" --background");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
