using System.Text.Json;
using AwesomeDownloader.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace AwesomeDownloader;

// main.cjs openIntegrationWindow + renderer renderBrowserGrid / showBrowserDetail / runBrowserSetup / refreshIntegrationInfo.
public sealed partial class IntegrationWindow : Window
{
    private readonly DispatcherQueueTimer _poll;
    private List<BrowserInfo> _browsers = [];
    private string? _connectionError;
    private string? _selected;
    private bool _closed, _polling, _rendered;

    public IntegrationWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(AppPaths.IconPath);
        WindowChrome.Apply(this);
        WindowSizing.Apply(this, 700, 620, 620, 480);
        // renderer setupPoll: refresh every 3 s while the window is open.
        _poll = DispatcherQueue.CreateTimer();
        _poll.Interval = TimeSpan.FromSeconds(3);
        _poll.Tick += (_, _) => Guard(() => RefreshAsync(false));
        Closed += (_, _) =>
        {
            _closed = true;
            _poll.Stop();
        };
        if (App.Current.Snapshot?.Integration is { } info) Render(info);
        _poll.Start();
        Guard(() => RefreshAsync(true));
    }

    private static (string Label, string Tone) StatusOf(BrowserInfo b) =>
        b.Connected ? ("Connected", "connected")
        : !b.Installed ? ("Not installed", "missing")
        : b.SetupState switch
        {
            "approval" => ("Enable extension", "setup"),
            "disabled" => ("Disabled", "setup"),
            "removed" => ("Reinstall needed", "setup"),
            _ => ("Setup needed", "setup"),
        };

    private async Task RefreshAsync(bool showErrors)
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var info = await App.Current.Sidecar.CallAsync<Integration?>("integration") ?? App.Current.Snapshot?.Integration;
            if (!_closed && info is not null) Render(info);
        }
        catch (Exception e) when (!showErrors) { System.Diagnostics.Trace.TraceWarning("Integration poll failed: " + e.Message); }
        finally { _polling = false; }
    }

    private void Render(Integration info)
    {
        var browsers = info.Browsers.Where(b => b.Installed || b.Connected).ToList();
        // Rebuild only on change so a 3 s poll does not steal focus from a card or reset the detail view.
        if (_rendered && browsers.SequenceEqual(_browsers) && info.ConnectionError == _connectionError) return;
        _rendered = true;
        _browsers = browsers;
        _connectionError = info.ConnectionError;
        BrowserGrid.Children.Clear();
        foreach (var b in browsers) BrowserGrid.Children.Add(Card(b));
        var connected = browsers.Count(b => b.Connected);
        Summary.Text = !string.IsNullOrEmpty(info.ConnectionError) ? $"Setup check failed: {info.ConnectionError}"
            : $"{connected} browser{(connected == 1 ? "" : "s")} connected";
        if (_selected is { } name && browsers.Any(b => b.Name == name)) ShowDetail(name);
    }

    private Button Card(BrowserInfo b)
    {
        var (label, tone) = StatusOf(b);
        var subtitle = b.Connected ? $"Connected in {(b.Profiles == 0 ? 1 : b.Profiles)} profile{(b.Profiles == 1 ? "" : "s")}"
            : b.SetupState switch
            {
                "approval" => "Downloaded; waiting for your approval",
                "disabled" => "Enable it in your browser",
                "removed" => "Previously removed from this browser",
                _ => "Extension not detected",
            };
        var copy = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(new TextBlock { Text = b.Name, FontSize = 13, FontWeight = FontWeights.SemiBold });
        copy.Children.Add(new TextBlock { Text = subtitle, Foreground = Brush("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
        var status = Pill(label, tone);
        status.VerticalAlignment = VerticalAlignment.Center;
        var content = new Grid { ColumnSpacing = 11 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.Children.Add(Icon(b));
        Grid.SetColumn(copy, 1);
        content.Children.Add(copy);
        Grid.SetColumn(status, 2);
        content.Children.Add(status);
        var card = new Button
        {
            Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MinHeight = 68, Padding = new Thickness(12, 11, 12, 11), Background = Brush("CardBackgroundFillColorDefaultBrush"), BorderBrush = Brush("CardStrokeColorDefaultBrush"), CornerRadius = new CornerRadius(6),
        };
        AutomationProperties.SetName(card, $"{b.Name}, {label}");
        card.Click += (_, _) => ShowDetail(b.Name);
        return card;
    }

    // renderer browserIcon: the executable's icon, else a monogram.
    private Grid Icon(BrowserInfo b)
    {
        var frame = new Grid { Width = 38, Height = 38 };
        var monogram = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17), Background = Brush("ControlFillColorSecondaryBrush"),
            Child = new TextBlock
            {
                Text = b.Name[..1], FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextFillColorSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        frame.Children.Add(monogram);
        if (b.Executable is { Length: > 0 } exe)
            Guard(async () =>
            {
                if (await IconService.ForFileAsync(exe) is not { } source) return;
                frame.Children.Add(new Image { Source = source, Width = 36, Height = 36 });
                monogram.Visibility = Visibility.Collapsed;
            });
        return frame;
    }

    private static Border Pill(string label, string tone)
    {
        var (fg, bg) = tone switch
        {
            "connected" => ("SystemFillColorSuccessBrush", "SystemFillColorSuccessBackgroundBrush"),
            "setup" => ("SystemFillColorCautionBrush", "SystemFillColorCautionBackgroundBrush"),
            _ => ("TextFillColorSecondaryBrush", "SystemFillColorSolidNeutralBackgroundBrush"),
        };
        return new Border
        {
            CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(7, 2, 7, 2),
            Background = Brush(bg), BorderBrush = Brush("CardStrokeColorDefaultBrush"),
            Child = new TextBlock { Text = label, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Brush(fg) },
        };
    }

    private static Brush Brush(string key) => WindowChrome.Brush(key);

    private void ShowDetail(string name)
    {
        if (_browsers.FirstOrDefault(x => x.Name == name) is not { } b) return;
        _selected = name;
        BrowserGrid.Visibility = Visibility.Collapsed;
        Detail.Visibility = Visibility.Visible;
        DetailIcon.Content = Icon(b);
        DetailName.Text = b.Name;
        var (label, tone) = StatusOf(b);
        var pill = Pill(label, tone);
        DetailStatus.Text = label;
        DetailStatus.Foreground = ((TextBlock)pill.Child).Foreground;
        DetailStatusPill.Background = pill.Background;
        DetailStatusPill.BorderBrush = pill.BorderBrush;
        ExtensionPath.Text = b.ExtensionPath;

        var store = b.StoreUrl is { Length: > 0 };
        var enableExisting = b.SetupState is "approval" or "disabled";
        var action = store && !enableExisting && !b.Connected ? "store" : b.Name == "Firefox" ? "prepare" : "open";
        PrimaryAction.IsEnabled = b.Installed;
        PrimaryAction.Tag = action;
        PrimaryAction.Content = action == "store" ? (b.SetupState == "removed" ? "Reinstall extension" : "Install browser extension") : $"Open {b.Name}";
        StoreAction.Visibility = store && action != "store" ? Visibility.Visible : Visibility.Collapsed;

        DetailSummary.Text = b.Connected ? "The extension and desktop connector are ready. Refresh an existing video tab if its download button is missing."
            : b.SetupState == "removed" ? $"{b.Name} remembers an earlier removal and will not add this extension automatically. Reinstall it from the official store to reconnect."
            : b.SetupState == "approval" ? $"{b.Name} has downloaded the extension. Enable it in the browser to finish setup."
            : b.SetupState == "disabled" ? $"The extension is installed but disabled. Enable it in {b.Name} to reconnect."
            : "Complete this one-time setup for this browser. If you just installed the app, fully close and reopen this browser to see its extension approval prompt.";

        string[] texts = store && (enableExisting || b.Connected) ? [
            $"Click Open {b.Name}. Use the browser's Action required menu to enable Awesome Downloader Integration if that prompt is shown.",
            $"Otherwise, enter {b.ExtensionPage} in the address bar and enable Awesome Downloader Integration.",
            "Return here and click Refresh, then reload your video page. If the extension is missing, use Install from Web Store.",
        ] : store ? [
            $"Click {(b.SetupState == "removed" ? "Reinstall extension" : "Install browser extension")} to open the official Chrome Web Store listing in this browser.",
            "Click Add to Chrome (or the equivalent button in your browser), then confirm the installation.",
            "The desktop connector is prepared automatically. Return here and click Refresh, then reload your video page.",
        ] : b.Name == "Firefox" ? [
            "Click Open Firefox. Awesome Downloader prepares the Firefox extension, registers its local connector, and opens Firefox.",
            $"Enter {b.ExtensionPage} in Firefox's address bar.",
            "On the Firefox page, select This Firefox, then Load Temporary Add-on.",
            "Choose manifest.json inside the extension folder shown below.",
            "Return here, click Refresh, then reload your video page.",
        ] : [
            $"Click Open {b.Name}.",
            $"Enter {b.ExtensionPage} in {b.Name}'s address bar.",
            "Turn on Developer mode on the Extensions page.",
            "Choose Load unpacked. In the Windows folder picker, paste the extension folder path shown below into the address bar.",
            "Select the extension folder itself, then return here and click Refresh.",
            "Reload your video page. The Download this video button should appear when playable media is detected.",
        ];
        Steps.Children.Clear();
        for (var i = 0; i < texts.Length; i++) Steps.Children.Add(new TextBlock { Text = $"{i + 1}. {texts[i]}", TextWrapping = TextWrapping.Wrap });
        PathSection.Visibility = store ? Visibility.Collapsed : Visibility.Visible;
        AutomaticCopy.Text = store ? "Awesome Downloader prepares its connector automatically. Your browser asks you to confirm adding the published extension."
            : b.Name == "Firefox" ? "Firefox requires a signed add-on for permanent installation. Until the add-on is published, Firefox asks you to load the included extension again after restarting the browser."
            : "Use the included extension folder for this browser.";
    }

    // renderer runBrowserSetup; copy and folder are the desktop app's half of main.cjs browserSetup.
    private async Task RunSetupAsync(string action)
    {
        Toast.IsOpen = false;
        try
        {
            if (_selected is not { } browser) throw new InvalidOperationException("Choose a browser first.");
            switch (action)
            {
                case "prepare":
                    if (PathOf(await Setup("prepare", browser)) is { } prepared) ExtensionPath.Text = prepared;
                    await Setup("open", browser);
                    break;
                case "copy":
                    var package = new DataPackage();
                    package.SetText(_browsers.First(b => b.Name == browser).ExtensionPath);
                    Clipboard.SetContent(package);
                    Show("Extension folder path copied.", InfoBarSeverity.Informational);
                    break;
                case "folder":
                    Shell.Open(PathOf(await Setup("folder", browser)) ?? throw new InvalidOperationException("The extension folder is unavailable."));
                    break;
                default:
                    await Setup(action, browser);
                    break;
            }
        }
        catch (Exception e) { Show(e.Message, InfoBarSeverity.Error); }
    }

    private static Task<JsonElement> Setup(string action, string browser) => App.Current.Sidecar.CallAsync("browserSetup", new { action, browser });

    private static string? PathOf(JsonElement result)
        => result.ValueKind == JsonValueKind.Object && result.TryGetProperty("extensionPath", out var p) ? p.GetString() : null;

    private void Show(string message, InfoBarSeverity severity)
    {
        if (_closed) return;
        Toast.Message = message;
        Toast.Severity = severity;
        Toast.IsOpen = true;
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => Guard(() => RefreshAsync(true));
    private void OnPrimary(object sender, RoutedEventArgs e) => Guard(() => RunSetupAsync((string)PrimaryAction.Tag));
    private void OnStore(object sender, RoutedEventArgs e) => Guard(() => RunSetupAsync("store"));
    private void OnCopy(object sender, RoutedEventArgs e) => Guard(() => RunSetupAsync("copy"));
    private void OnFolder(object sender, RoutedEventArgs e) => Guard(() => RunSetupAsync("folder"));
    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnBack(object sender, RoutedEventArgs e)
    {
        _selected = null;
        Detail.Visibility = Visibility.Collapsed;
        BrowserGrid.Visibility = Visibility.Visible;
    }

    // An exception escaping async void would end the process.
    private async void Guard(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) { Show(e.Message, InfoBarSeverity.Error); }
    }
}
