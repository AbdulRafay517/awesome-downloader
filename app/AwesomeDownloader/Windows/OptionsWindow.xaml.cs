using System.Text.Json;
using AwesomeDownloader.Core;
using AwesomeDownloader.Core.Backend;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using Windows.Globalization.NumberFormatting;

namespace AwesomeDownloader;

// main.cjs openOptionsWindow + renderer openSettings / #settings-form.
public sealed partial class OptionsWindow : Window
{
    private bool _closed;
    private string _loadedBlocklist = "";

    public OptionsWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(AppPaths.IconPath);
        WindowChrome.Apply(this);
        WindowSizing.Apply(this, 540, 650, 500, 500);
        Closed += (_, _) => _closed = true;
        LoadTorrents(App.Current.Snapshot?.TorrentSettings);
        if (App.Current.Snapshot?.Settings is not { } settings) return;
        StartWithWindows.IsChecked = settings.StartWithWindows;
        DefaultDirectory.Text = settings.DefaultDirectory ?? "";
        MaxConcurrent.Value = settings.MaxConcurrent is > 0 and var m ? m : 3;
        Connections.Value = settings.Connections is > 0 and var c ? c : 8;
        SpeedLimit.Value = settings.SpeedLimitKbps;
    }

    private void LoadTorrents(TorrentSettings? torrents)
    {
        if (torrents is null)
        {
            TorrentSection.IsEnabled = false;
            TorrentsUnavailable.Visibility = Visibility.Visible;
            return;
        }
        MaxActive.Value = torrents.MaxActive;
        DownloadLimit.Value = torrents.DownloadLimitKbps;
        UploadLimit.Value = torrents.UploadLimitKbps;
        // Explicit, so a ratio such as 1.25 shows and re-parses exactly.
        StopRatio.NumberFormatter = new DecimalFormatter { IntegerDigits = 1, FractionDigits = 1, NumberRounder = new IncrementNumberRounder { Increment = 0.01 } };
        StopRatio.Value = torrents.StopRatio;
        StopMinutes.Value = torrents.StopMinutes;
        ListeningPort.Value = torrents.Port;
        PortForwarding.IsChecked = torrents.PortForwarding;
        Dht.IsChecked = torrents.Dht;
        PeerExchange.IsChecked = torrents.PeerExchange;
        LocalDiscovery.IsChecked = torrents.LocalDiscovery;
        Encryption.SelectedIndex = TorrentSettingsPatch.EncryptionIndex(torrents.Encryption);
        BlocklistPath.Text = _loadedBlocklist = torrents.BlocklistPath;
        if (torrents.MissingBlocklist is { } missing) ShowMissingBlocklist(missing);
        HandleLinks.IsChecked = torrents.HandleLinks;
        OpenDownloadedTorrents.IsChecked = torrents.OpenDownloadedTorrents;
    }

    private void ShowMissingBlocklist(string path)
    {
        BlocklistMissing.Text = $"The blocklist file {path} is missing, so the option was cleared and nothing is blocked.";
        BlocklistMissing.Visibility = Visibility.Visible;
    }

    private TorrentSettingsPatch TorrentPatch() => new()
    {
        MaxActive = MaxActive.Value, DownloadLimitKbps = DownloadLimit.Value, UploadLimitKbps = UploadLimit.Value,
        StopRatio = StopRatio.Value, StopMinutes = StopMinutes.Value, Port = ListeningPort.Value,
        PortForwarding = PortForwarding.IsChecked == true, Dht = Dht.IsChecked == true, PeerExchange = PeerExchange.IsChecked == true,
        LocalDiscovery = LocalDiscovery.IsChecked == true, Encryption = TorrentSettingsPatch.EncryptionAt(Encryption.SelectedIndex),
        BlocklistPath = BlocklistPath.Text.Trim(), HandleLinks = HandleLinks.IsChecked == true, OpenDownloadedTorrents = OpenDownloadedTorrents.IsChecked == true,
    };

    private void OnBrowse(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        if (await DownloadForm.PickFolderAsync(this) is { } path) DefaultDirectory.Text = path;
    });

    private void OnBrowseBlocklist(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        var picker = new FileOpenPicker(AppWindow.Id);
        picker.FileTypeFilter.Add("*");
        if (await picker.PickSingleFileAsync() is { } file) BlocklistPath.Text = file.Path;
    });

    private void OnClearBlocklist(object sender, RoutedEventArgs e) => BlocklistPath.Text = "";

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnOk(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        Error.Visibility = Visibility.Collapsed;
        // Deleted since it was chosen. Said before anything is saved, so that nobody loses the blocklist without knowing.
        if (TorrentSection.IsEnabled && _loadedBlocklist.Length > 0 && BlocklistPath.Text.Trim() == _loadedBlocklist && !File.Exists(_loadedBlocklist))
        {
            BlocklistPath.Text = "";
            throw new InvalidOperationException($"The blocklist file {_loadedBlocklist} is missing, so the option was cleared. Select OK to save without a blocklist, or choose another file.");
        }
        Ok.IsEnabled = false;
        try
        {
            // Read before the first save, so closing the window meanwhile cannot lose the torrent options.
            var torrents = TorrentSection.IsEnabled ? TorrentPatch() : null;
            // An empty field is Number('') = 0 in the renderer; the engine's range check reports it.
            static double Number(double value) => double.IsNaN(value) ? 0 : value;
            var general = new
            {
                startWithWindows = StartWithWindows.IsChecked == true, defaultDirectory = DefaultDirectory.Text.Trim(),
                maxConcurrent = Number(MaxConcurrent.Value), connections = Number(Connections.Value), speedLimitKbps = Number(SpeedLimit.Value),
            };
            // Either call can refuse a value. The general options are checked before the torrent options are saved, so that an
            // invalid field anywhere saves nothing.
            EngineSettings.Validate(new(), JsonSerializer.SerializeToElement(general));
            if (torrents is not null)
            {
                var saved = await App.Current.Backend.CallAsync<TorrentSettings>("torrentSettings", torrents);
                App.Current.SyncTorrentRegistration(saved.HandleLinks);
            }
            var settings = await App.Current.Backend.UpdateSettingsAsync(general);
            App.Current.SyncStartup(settings.StartWithWindows);
            Close();
        }
        finally { Ok.IsEnabled = true; }
    });

    // renderer #settings-error; an exception escaping async void would end the process.
    private async void Guard(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e)
        {
            if (_closed) return;
            Error.Text = e.Message;
            Error.Visibility = Visibility.Visible;
            // The text sits below the torrent options, out of view when the window is scrolled up.
            Error.UpdateLayout();
            Error.StartBringIntoView();
        }
    }
}
