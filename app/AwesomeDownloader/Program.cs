using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace AwesomeDownloader;

public static class Program
{
    [STAThread]
    private static int Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var main = AppInstance.FindOrRegisterForKey("AwesomeDownloader.Main");
        if (!main.IsCurrent)
        {
            // Let the running instance take the foreground when it shows its window.
            AllowSetForegroundWindow(main.ProcessId);
            var args = AppInstance.GetCurrent().GetActivatedEventArgs();
            // Blocking on the STA thread would deadlock the COM call, so redirect from a worker thread.
            Task.Run(() => main.RedirectActivationToAsync(args).AsTask()).Wait();
            return 0;
        }
        Application.Start(p =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        return 0;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}

public static class ActivationArgs
{
    public const string BrowserSetup = "--browser-setup";
    public const string BrowserDownload = "--browser-download";
    public const string Background = "--background";

    public static IReadOnlyList<string> From(AppActivationArguments activation)
        => activation.Kind == ExtendedActivationKind.Launch && activation.Data is ILaunchActivatedEventArgs launch
            ? launch.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

    public static bool Has(IEnumerable<string> args, string flag) => args.Contains(flag, StringComparer.OrdinalIgnoreCase);

    // Same rule as main.cjs second-instance: browser and login launches stay in the tray.
    public static bool ShowsMain(IReadOnlyList<string> args) => !Has(args, BrowserDownload) && !Has(args, Background);
}
