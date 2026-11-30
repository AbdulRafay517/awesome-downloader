using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using AwesomeDownloader.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;

namespace AwesomeDownloader;

public partial class App : Application
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
    private const long MaxLogBytes = 1024 * 1024;
    private static readonly string LogPath = Path.Combine(AppPaths.DataDir, "logs", "app.log");

    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    // Sidecar errors can arrive before the main window exists (e.g. the bridge port is taken).
    private readonly TaskCompletionSource _mainCreated = new();
    private readonly Dictionary<string, ProgressWindow> _progress = [];
    private AddWindow? _add;
    private OptionsWindow? _options;
    private SchedulerWindow? _scheduler;
    private IntegrationWindow? _integration;
    private UpdateService? _updates;
    private SidecarLaunch? _launch;
    private MainWindow? _main;
    private TrayService? _tray;
    private bool _started, _quitting, _showWhenCreated;

    public static new App Current => (App)Application.Current;
    public static string Version { get; } =
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    public SidecarClient Sidecar { get; private set; } = null!;
    public Snapshot? Snapshot { get; private set; }
    public event EventHandler<Snapshot>? SnapshotChanged;

    public App()
    {
        InitializeComponent();
        // Same rule as sidecar.log: start over once the log passes 1 MiB.
        try { if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes) File.Delete(LogPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // A UI-thread exception would otherwise end the process with nothing in logs\.
        UnhandledException += (_, e) =>
        {
            Log("Unhandled UI exception: " + e.Message, e.Exception);
            e.Handled = true;
        };
        // Raised on a background thread when a second launch redirects here.
        AppInstance.GetCurrent().Activated += (_, activation) =>
        {
            var args = ActivationArgs.From(activation);
            Post(() => HandleActivation(args));
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var argv = Environment.GetCommandLineArgs();
        try
        {
            await StartSidecarAsync();
            _updates = new UpdateService(_launch!.Packaged, Version);
            _tray = new TrayService(AppPaths.IconPath, ShowMain, () => _ = QuitAsync());
            try { Notifications.Register(_ui, AppPaths.IconPath); }
            catch (Exception e) { Trace.TraceError("Notifications unavailable: " + e); }
            _main = CreateMain();
            _mainCreated.TrySetResult();
            if (_showWhenCreated) ShowMain();
            HandleActivation(argv);
            SyncStartup(Snapshot!.Settings.StartWithWindows);
            await Sidecar.CallAsync("uiReady");
            _started = true;
            _ = RunUpdateTimerAsync();
        }
        catch (Exception e)
        {
            // Set first: the message box pumps messages, and a queued Exited must not open a second dialog.
            _quitting = true;
            MessageBox(IntPtr.Zero, e.Message, "Awesome Downloader could not start", MbIconError);
            await QuitAsync();
        }
    }

    public void ShowMain()
    {
        if (_main is null) { _showWhenCreated = true; return; }
        if (_main.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        _main.AppWindow.Show();
        _main.Activate();
    }

    // main.cjs openProgress: one window per download; reopening brings the existing one to front.
    public Task OpenProgressAsync(string id)
    {
        var d = Snapshot?.Downloads.FirstOrDefault(x => x.Id == id);
        if (d is null) return Task.FromException(new InvalidOperationException("Download not found."));
        if (!_progress.TryGetValue(id, out var window))
        {
            window = new ProgressWindow(id, d);
            _progress[id] = window;
            window.Closed += (_, _) => _progress.Remove(id);
        }
        else if (!d.NeedsReview && Format.StatusOf(d) != "completed" && WindowSizing.SizeDip(window).Height < 440)
        {
            WindowSizing.Apply(window, 565, 485, 540, 440);
        }
        BringToFront(window);
        return Task.CompletedTask;
    }

    // progress-window.cjs showProgress: the topmost pulse raises the window even when Windows declines a focus request.
    private static void BringToFront(Window window)
    {
        var presenter = window.AppWindow.Presenter as OverlappedPresenter;
        if (presenter?.State == OverlappedPresenterState.Minimized) presenter.Restore();
        window.Activate();
        if (presenter is null) return;
        presenter.IsAlwaysOnTop = true;
        presenter.IsAlwaysOnTop = false;
    }

    // main.cjs openAddWindow / openOptionsWindow / openSchedulerWindow: one window per kind, re-shown if open.
    public void OpenAdd(string? query = null, DateTime? scheduled = null)
    {
        _scheduler?.Close();
        _add ??= Track(new AddWindow(query == "paste", scheduled), () => _add = null);
        BringToFront(_add);
    }

    public void OpenOptions()
    {
        _options ??= Track(new OptionsWindow(), () => _options = null);
        BringToFront(_options);
    }

    public void OpenScheduler()
    {
        _scheduler ??= Track(new SchedulerWindow(), () => _scheduler = null);
        BringToFront(_scheduler);
    }

    private static T Track<T>(T window, Action closed) where T : Window
    {
        window.Closed += (_, _) => closed();
        return window;
    }

    // Development builds never write the Run key; only the installed app registers itself.
    internal void SyncStartup(bool enabled)
    {
        if (_launch?.Packaged == true) StartupRegistration.Sync(enabled, _launch.AppExe);
    }

    // main.cjs openIntegrationWindow.
    public void OpenIntegration()
    {
        _integration ??= Track(new IntegrationWindow(), () => _integration = null);
        BringToFront(_integration);
    }

    // Help → Check for updates… (updateController.check({ manual: true })).
    public Task CheckForUpdatesAsync() => _updates?.CheckAsync(manual: true) ?? Task.CompletedTask;

    // With an installer path this is updater installUpdate: stop the sidecar, start the installer, exit.
    public async Task QuitAsync(string? installer = null)
    {
        _quitting = true;
        try
        {
            if (Sidecar is not null) await Sidecar.ShutdownAsync(ShutdownTimeout);
            if (installer is not null)
            {
                // e.g. antivirus quarantined the unsigned installer: say so instead of exiting silently.
                try { Process.Start(new ProcessStartInfo(installer, "--updated") { UseShellExecute = true })?.Dispose(); }
                catch (Exception e)
                {
                    Log("Update installer start failed", e);
                    MessageBox(IntPtr.Zero, "Awesome Downloader could not start the update installer. " + e.Message +
                        " Download the update from GitHub Releases and run it manually.", "Could not install update", MbIconError);
                }
            }
        }
        finally
        {
            try { _tray?.Dispose(); }
            finally
            {
                try { Notifications.Unregister(); }
                finally { Exit(); }
            }
        }
    }

    private void HandleActivation(IReadOnlyList<string> args)
    {
        if (ActivationArgs.Has(args, ActivationArgs.BrowserSetup)) OpenIntegration();
        else if (ActivationArgs.ShowsMain(args)) ShowMain();
    }

    private MainWindow CreateMain()
    {
        var window = new MainWindow();
        // main.cjs:336-338: minimizing or closing the main window dismisses Browser integration.
        window.AppWindow.Changed += (sender, _) =>
        {
            if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) _integration?.Close();
        };
        // Closing only hides the window; Quit is the way out (main.cjs close handler).
        window.AppWindow.Closing += (sender, e) =>
        {
            if (_quitting) return;
            e.Cancel = true;
            _integration?.Close();
            sender.Hide();
        };
        return window;
    }

    private async Task StartSidecarAsync()
    {
        _launch ??= AppPaths.SidecarLaunch();
        var client = SidecarClient.Start(_launch);
        Sidecar = client;
        client.Changed += snapshot => Post(() => SetSnapshot(snapshot));
        client.Completed += done => Post(() => OnCompleted(done));
        client.OpenProgressRequested += id => Post(() => _ = OpenProgressAsync(id));
        client.ErrorReported += error => Post(() => _ = ShowDialogAsync(error.Title, error.Message, "OK"));
        client.Exited += _ => Post(() => OnSidecarExited(client));
        await client.Ready.WaitAsync(ReadyTimeout);
        SetSnapshot(await client.CallAsync<Snapshot>("snapshot"));
    }

    private void SetSnapshot(Snapshot snapshot)
    {
        Snapshot = snapshot;
        // One failing window must not keep the others from seeing the update.
        foreach (var handler in SnapshotChanged?.GetInvocationList().Cast<EventHandler<Snapshot>>() ?? [])
        {
            try { handler(this, snapshot); }
            catch (Exception e) { Log("Snapshot subscriber failed", e); }
        }
    }

    private void OnCompleted(CompletedDownload done)
    {
        if (Snapshot?.Settings is not { } settings) return;
        if (_progress.TryGetValue(done.Id, out var progress))
        {
            if (settings.HideCompletionDialog) progress.CloseNow();
            else progress.ShowComplete();
        }
        if (settings.NotifyOnComplete) Notifications.Show("Download complete", done.Filename ?? "");
        if (settings.RevealOnComplete && done.Path is { } path)
        {
            try { Shell.Reveal(path, Path.GetDirectoryName(path) ?? ""); }
            catch (Exception e) { Log("Reveal on complete failed", e); }
        }
    }

    // async void: anything escaping here would end the process, so the whole body is contained.
    private async void OnSidecarExited(SidecarClient client)
    {
        try
        {
            if (_quitting || !_started || client != Sidecar) return;
            var choice = await ShowDialogAsync("Awesome Downloader could not continue",
                @"The download service stopped unexpectedly. Details are in logs\sidecar.log.", "Quit", "Restart service");
            if (choice != ContentDialogResult.Primary) { await QuitAsync(); return; }
            try
            {
                await client.DisposeAsync();
                await StartSidecarAsync();
                await Sidecar.CallAsync("uiReady");
            }
            catch (Exception e)
            {
                _quitting = true;
                MessageBox(IntPtr.Zero, e.Message, "Awesome Downloader could not start", MbIconError);
                await QuitAsync();
            }
        }
        catch (Exception e) { Log("Sidecar exit handling failed", e); }
    }

    // An exception thrown inside a DispatcherQueue callback fails fast in CoreMessagingXP without raising
    // Application.UnhandledException, so every callback queued from a sidecar thread is contained here.
    private void Post(Action work) => _ui.TryEnqueue(() =>
    {
        try { work(); }
        catch (Exception e) { Log("UI callback failed", e); }
    });

    // logs\app.log, beside sidecar.log. Logging must never throw.
    internal static void Log(string context, Exception? e)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTimeOffset.Now:O} {context}{Environment.NewLine}{e}{Environment.NewLine}");
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
    }

    // Every dialog in the app goes through this gate: WinUI allows only one open ContentDialog per XamlRoot.
    // ponytail: one global gate, so a progress window's dialog waits while another window's is open.
    internal async Task<ContentDialogResult> ShowDialogAsync(string? title, string message, string close, string? primary = null,
        string? secondary = null, Window? owner = null, ContentDialogButton? defaultButton = null)
    {
        if (owner is null)
        {
            await _mainCreated.Task;
            ShowMain();
        }
        // An owner can close while its call waits on the gate or while its dialog is open; either way the gate must not stay held.
        var ownerClosed = false;
        ContentDialog? dialog = null;
        void OnOwnerClosed(object sender, WindowEventArgs e)
        {
            ownerClosed = true;
            dialog?.Hide();
        }
        if (owner is not null) owner.Closed += OnOwnerClosed;
        await _dialogGate.WaitAsync();
        try
        {
            if (ownerClosed) return ContentDialogResult.None;
            var root = (FrameworkElement)(owner ?? _main!).Content;
            if (root.XamlRoot is null)
            {
                // A secondary window is loaded by the time it prompts; a null root means it is gone.
                if (owner is not null) return ContentDialogResult.None;
                var loaded = new TaskCompletionSource();
                root.Loaded += (_, _) => loaded.TrySetResult();
                await loaded.Task;
            }
            dialog = new ContentDialog
            {
                Title = title, Content = message, CloseButtonText = close, PrimaryButtonText = primary ?? "", SecondaryButtonText = secondary ?? "",
                DefaultButton = defaultButton ?? (primary is null ? ContentDialogButton.Close : ContentDialogButton.Primary), XamlRoot = root.XamlRoot, RequestedTheme = root.RequestedTheme,
            };
            return await dialog.ShowAsync();
        }
        finally
        {
            if (owner is not null) owner.Closed -= OnOwnerClosed;
            _dialogGate.Release();
        }
    }

    // updater.cjs start(): background checks every 6 h; one failed tick must not end the loop.
    private async Task RunUpdateTimerAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(UpdateChecker.CheckIntervalHours));
        while (await timer.WaitForNextTickAsync())
        {
            try { await CheckForUpdatesInBackgroundAsync(); }
            catch (Exception e) { Trace.TraceError("Background update check failed: " + e); }
        }
    }

    private Task CheckForUpdatesInBackgroundAsync() => _updates?.CheckAsync(manual: false) ?? Task.CompletedTask;

    private const uint MbIconError = 0x10;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);
}
