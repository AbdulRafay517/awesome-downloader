using System.Runtime.InteropServices;
using AwesomeDownloader.Core;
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
            SynchronizationContext.SetSynchronizationContext(new GuardedSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread())));
            _ = new App();
        });
        return 0;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}

// An exception escaping an async void method is re-thrown through Post. Inside a DispatcherQueue callback that
// fails fast in CoreMessagingXP without raising Application.UnhandledException, so log it and keep running.
internal sealed class GuardedSynchronizationContext(SynchronizationContext inner) : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state) => inner.Post(s =>
    {
        try { d(s); }
        catch (Exception e) { App.Log("UI callback failed", e); }
    }, state);

    public override void Send(SendOrPostCallback d, object? state) => inner.Send(d, state);
    public override SynchronizationContext CreateCopy() => this;
}

public static class ActivationArgs
{
    public const string BrowserSetup = "--browser-setup";
    public const string BrowserDownload = "--browser-download";
    public const string Background = "--background";
    public const string Torrent = TorrentRegistration.Flag;

    // The whole command line of the launch, executable included.
    public static string Raw(AppActivationArguments activation)
        => activation.Kind == ExtendedActivationKind.Launch && activation.Data is ILaunchActivatedEventArgs launch ? launch.Arguments : "";

    public static IReadOnlyList<string> From(AppActivationArguments activation)
        => Raw(activation).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static bool Has(IEnumerable<string> args, string flag) => args.Contains(flag, StringComparer.OrdinalIgnoreCase);

    // Same rule as main.cjs second-instance: browser and login launches stay in the tray.
    public static bool ShowsMain(IReadOnlyList<string> args) => !Has(args, BrowserDownload) && !Has(args, Background);
}
