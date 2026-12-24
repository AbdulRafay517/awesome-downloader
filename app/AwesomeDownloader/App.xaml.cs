using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using AwesomeDownloader.Core;
using AwesomeDownloader.Core.Backend;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;

namespace AwesomeDownloader;

public partial class App : Application
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DiscardTimeout = TimeSpan.FromSeconds(1);
    private const long MaxLogBytes = 1024 * 1024;
    private static readonly string LogPath = Path.Combine(AppPaths.DataDir, "logs", "app.log");
    private static readonly object LogGate = new();

    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    // Backend errors can arrive before the main window exists (e.g. the bridge port is taken).
    private readonly TaskCompletionSource _mainCreated = new();
    private readonly Dictionary<string, ProgressWindow> _progress = [];
    private readonly Dictionary<string, AddTorrentWindow> _addTorrents = [];
    private AddWindow? _add;
    private OptionsWindow? _options;
    private SchedulerWindow? _scheduler;
    private IntegrationWindow? _integration;
    private UpdateService? _updates;
    private BackendOptions? _backendOptions;
    private MainWindow? _main;
    private TrayService? _tray;
    private bool _quitting, _showWhenCreated;

    public static new App Current => (App)Application.Current;
    public static string Version { get; } =
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    public BackendHost Backend { get; private set; } = null!;
    public Snapshot? Snapshot { get; private set; }
    public event EventHandler<Snapshot>? SnapshotChanged;

    public App()
    {
        InitializeComponent();
        // Start over once the log passes 1 MiB.
        try { if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes) File.Delete(LogPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Trace.Listeners.Add(new AppLogListener());
        // A UI-thread exception would otherwise end the process with nothing in logs\.
        UnhandledException += (_, e) =>
        {
            Log("Unhandled UI exception: " + e.Message, e.Exception);
            e.Handled = true;
        };
        // Raised on a background thread when a second launch redirects here.
        AppInstance.GetCurrent().Activated += (_, activation) =>
        {
            var (args, raw) = (ActivationArgs.From(activation), ActivationArgs.Raw(activation));
            Post(() => HandleActivation(args, raw));
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var argv = Environment.GetCommandLineArgs();
        try
        {
            await StartBackendAsync();
            _updates = new UpdateService(_backendOptions!.Packaged, Version);
            _tray = new TrayService(AppPaths.IconPath, ShowMain, () => _ = QuitAsync());
            try { Notifications.Register(_ui, AppPaths.IconPath); }
            catch (Exception e) { Trace.TraceError("Notifications unavailable: " + e); }
            _main = CreateMain();
            _mainCreated.TrySetResult();
            if (_showWhenCreated) ShowMain();
            HandleActivation(argv, Environment.CommandLine);
            SyncStartup(Snapshot!.Settings.StartWithWindows);
            // No settings means torrents.json could not be read, not that the option is off: the registration stays as it is.
            if (Snapshot.TorrentSettings is { } torrents) SyncTorrentRegistration(torrents.HandleLinks);
            await Backend.CallAsync("uiReady");
            _ = RunUpdateTimerAsync();
        }
        catch (Exception e)
        {
            // Set first: the message box pumps messages, and a window closed meanwhile must quit rather than hide.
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
        if (_backendOptions?.Packaged == true) StartupRegistration.Sync(enabled, _backendOptions.AppExe);
    }

    // Magnet links and .torrent files; like the Run key, never from a development build.
    public void SyncTorrentRegistration(bool enabled)
    {
        if (_backendOptions?.Packaged != true) return;
        try
        {
            TorrentRegistration.Sync(enabled, _backendOptions.AppExe);
            SHChangeNotify(ShcneAssocChanged, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception e) { Log("Torrent link registration failed", e); }
    }

    // main.cjs openIntegrationWindow.
    public void OpenIntegration()
    {
        _integration ??= Track(new IntegrationWindow(), () => _integration = null);
        BringToFront(_integration);
    }

    // One window per magnet link or .torrent path. Windows can hand one over before the backend and the main window are up.
    public async void OpenAddTorrent(string source)
    {
        await _mainCreated.Task;
        if (_quitting) return;
        if (!_addTorrents.TryGetValue(source, out var window))
            _addTorrents[source] = window = Track(new AddTorrentWindow(source), () => _addTorrents.Remove(source));
        BringToFront(window);
    }

    // Another address of a torrent that a window has open already. False when that window cannot be found.
    internal bool SwitchToOpenTorrent(string token, AddTorrentWindow duplicate)
    {
        if (_addTorrents.Values.FirstOrDefault(w => w.Token == token) is not { } window) return false;
        duplicate.Close();
        BringToFront(window);
        return true;
    }

    internal void ShowTorrent(string id)
    {
        ShowMain();
        _main?.SelectWhenListed(id);
    }

    // Help → Check for updates… (updateController.check({ manual: true })).
    public Task CheckForUpdatesAsync() => _updates?.CheckAsync(manual: true) ?? Task.CompletedTask;

    // With an installer path this is updater installUpdate: stop the backend, start the installer, exit.
    public async Task QuitAsync(string? installer = null)
    {
        _quitting = true;
        try
        {
            // Unconfirmed torrents go first, while the backend still answers; a stuck one must not hold up the shutdown.
            await Task.WhenAny(Task.WhenAll(_addTorrents.Values.Select(w => w.DiscardAsync())), Task.Delay(DiscardTimeout));
            if (Backend is not null) await Backend.ShutdownAsync(ShutdownTimeout);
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

    private void HandleActivation(IReadOnlyList<string> args, string raw)
    {
        // First, so nothing inside a link can pass for another flag.
        if (TorrentRegistration.SourceFrom(raw) is { } source) OpenAddTorrent(source);
        else if (ActivationArgs.Has(args, ActivationArgs.BrowserSetup)) OpenIntegration();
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

    private async Task StartBackendAsync()
    {
        _backendOptions ??= AppPaths.BackendOptions();
        var backend = await BackendHost.StartAsync(_backendOptions);
        Backend = backend;
        backend.Changed += snapshot => Post(() => SetSnapshot(snapshot));
        backend.Completed += done => Post(() => OnCompleted(done));
        backend.OpenProgressRequested += id => Post(() => _ = OpenProgressAsync(id));
        backend.ErrorReported += error => Post(() => _ = ShowDialogAsync(error.Title, error.Message, "OK"));
        SetSnapshot(await backend.CallAsync<Snapshot>("snapshot"));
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
        // By id, not by name: torrents complete here too, and one may itself be called something.torrent.
        var opensTorrent = ProgressPolicy.OpensAsTorrent(done.Filename, File.Exists(done.Path), Snapshot.TorrentSettings?.OpenDownloadedTorrents == true,
            Snapshot.Downloads.Any(d => d.Id == done.Id));
        if (_progress.TryGetValue(done.Id, out var progress))
        {
            if (settings.HideCompletionDialog || opensTorrent) progress.CloseNow();
            else progress.ShowComplete();
        }
        if (settings.NotifyOnComplete) Notifications.Show("Download complete", done.Filename ?? "");
        if (opensTorrent) OpenAddTorrent(done.Path!);
        else if (settings.RevealOnComplete && done.Path is { } path)
        {
            try { Shell.Reveal(path, Path.GetDirectoryName(path) ?? ""); }
            catch (Exception e) { Log("Reveal on complete failed", e); }
        }
    }

    // An exception thrown inside a DispatcherQueue callback fails fast in CoreMessagingXP without raising
    // Application.UnhandledException, so every callback queued from a backend thread is contained here.
    private void Post(Action work) => _ui.TryEnqueue(() =>
    {
        try { work(); }
        catch (Exception e) { Log("UI callback failed", e); }
    });

    // logs\app.log, the one writer for UI errors and backend Trace output. Logging must never throw; the lock keeps
    // concurrent writers (UI thread, backend threads) from losing lines to a sharing violation.
    internal static void Log(string context, Exception? e)
    {
        try
        {
            lock (LogGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, $"{DateTimeOffset.Now:O} {context}{Environment.NewLine}{(e is null ? "" : e + Environment.NewLine)}");
            }
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
    }

    // Routes Trace.TraceError/TraceWarning from Core (BackendHost, DownloadEngine) into app.log; that used to be sidecar.log.
    private sealed class AppLogListener : TraceListener
    {
        public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id, string? message) =>
            Log($"{type}: {message}", null);

        public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id, string? format, params object?[]? args) =>
            Log($"{type}: {(args is null ? format : string.Format(System.Globalization.CultureInfo.InvariantCulture, format ?? "", args))}", null);

        public override void Write(string? message) => Log(message ?? "", null);
        public override void WriteLine(string? message) => Log(message ?? "", null);
    }

    // Every dialog in the app goes through this gate: WinUI allows only one open ContentDialog per XamlRoot.
    // ponytail: one global gate, so a progress window's dialog waits while another window's is open.
    internal async Task<ContentDialogResult> ShowDialogAsync(string? title, object content, string close, string? primary = null,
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
                Title = title, Content = content, CloseButtonText = close, PrimaryButtonText = primary ?? "", SecondaryButtonText = secondary ?? "",
                DefaultButton = defaultButton ?? (primary is null ? ContentDialogButton.Close : ContentDialogButton.Primary), XamlRoot = root.XamlRoot,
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
    private const int ShcneAssocChanged = 0x08000000;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);
}
