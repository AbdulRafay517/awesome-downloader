using AwesomeDownloader.Core;
using AwesomeDownloader.Core.Backend;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AwesomeDownloader;

// The one place where a torrent is confirmed. Until then the backend only holds an inspection of it, known by its token.
public sealed partial class AddTorrentWindow : Window
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly string _source;
    // The inspection this window must still confirm or discard: null before it exists, while it is being added and after either.
    private string? _token;
    private TorrentFileTree? _files;
    private bool _ended, _closed, _browsed;

    internal string? Token => _token;

    public AddTorrentWindow(string source)
    {
        _source = source;
        InitializeComponent();
        AppWindow.SetIcon(AppPaths.IconPath);
        WindowChrome.Apply(this);
        WindowSizing.Apply(this, 600, 560, 520, 460);
        Closed += (_, _) =>
        {
            _closed = true;
            _ = DiscardAsync();
        };
        SaveTo.Text = App.Current.Snapshot?.Settings.DefaultDirectory ?? "";
        Root.Loaded += OnLoaded;
    }

    // Not from the constructor: a dialog for a failed inspection needs the window loaded.
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        Guard(InspectAsync);
    }

    private async Task InspectAsync()
    {
        try
        {
            var torrent = await App.Current.Backend.CallAsync<TorrentInspection>("torrentInspect", new { source = _source });
            _token = torrent.Token;
            while (!_ended)
            {
                Show(torrent);
                if (torrent.Ready) return;
                await Task.Delay(PollInterval);
                if (!_ended) torrent = await App.Current.Backend.CallAsync<TorrentInspection>("torrentInspect", new { token = torrent.Token });
            }
            // Closed before the first answer: only now is there something to discard.
            await DiscardAsync();
        }
        catch (Exception e)
        {
            if (_ended) return;
            if (e.InnerException is TorrentAlreadyOpenException open && App.Current.SwitchToOpenTorrent(open.Token, this)) return;
            await App.Current.ShowDialogAsync("Could not add torrent", e.Message, "OK", owner: this);
            if (!_ended) Close();
        }
    }

    private void Show(TorrentInspection torrent)
    {
        TorrentName.Text = torrent.Name;
        ToolTipService.SetToolTip(TorrentName, torrent.Name);
        if (!torrent.Ready) return;
        _files = TorrentFileTree.Build(torrent.Files);
        _files.PropertyChanged += (_, _) => UpdateSelection();
        FileTree.ItemsSource = _files.Children;
        Waiting.Visibility = Visibility.Collapsed;
        // What was chosen while the file list was on its way stays.
        if (Category.SelectedIndex < 0)
        {
            var folder = SaveTo.Text;
            Category.SelectedIndex = Category.Items.IndexOf(torrent.Category);
            if (_browsed) SaveTo.Text = folder;
        }
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (_ended || _files is null) return;
        Selection.Text = _files.SelectionLabel;
        Later.IsEnabled = Start.IsEnabled = _token is not null && _files.SelectedCount > 0;
    }

    private string? SelectedCategory => Category.SelectedItem as string;

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DownloadForm.CategoryFolder(SelectedCategory) is { } folder) SaveTo.Text = folder;
    }

    private void OnBrowse(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        if (await DownloadForm.PickFolderAsync(this) is not { } path) return;
        SaveTo.Text = path;
        _browsed = true;
    });

    private void OnClearSchedule(object sender, RoutedEventArgs e)
    {
        ScheduleDate.Date = null;
        ScheduleTime.SelectedTime = null;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
    private void OnLater(object sender, RoutedEventArgs e) => Guard(() => SubmitAsync(true));
    private void OnStart(object sender, RoutedEventArgs e) => Guard(() => SubmitAsync(false));

    private async Task SubmitAsync(bool queueOnly)
    {
        if (_token is not { } token || _files is not { } files) return;
        Error.Visibility = Visibility.Collapsed;
        var scheduledAt = AddForm.ScheduledAt(ScheduleDate.Date?.DateTime, ScheduleTime.SelectedTime, DateTimeOffset.Now);
        var data = new Dictionary<string, object>
        {
            ["token"] = token, ["directory"] = SaveTo.Text, ["priorities"] = files.Priorities(), ["sequential"] = Sequential.IsChecked == true, ["queueOnly"] = queueOnly,
        };
        if (SelectedCategory is { } category) data["category"] = category;
        if (scheduledAt is not null) data["scheduledAt"] = scheduledAt;
        // Confirmed: from here closing the window does not take that back, unless adding the torrent fails.
        _token = null;
        UpdateSelection();
        string id;
        try { id = await App.Current.Backend.CallAsync<string>("torrentAdd", data); }
        catch (Exception e)
        {
            _token = token;
            if (_ended) await DiscardAsync();
            UpdateSelection();
            if (!_closed) throw;
            await App.Current.ShowDialogAsync("Could not add torrent", e.Message, "OK");
            return;
        }
        App.Current.ShowTorrent(id);
        if (!_ended) Close();
    }

    // Every way out without a confirmation ends here: Cancel, the title bar and quitting the app.
    internal async Task DiscardAsync()
    {
        _ended = true;
        if (_token is not { } id) return;
        _token = null;
        // Never "remove": this leaves a confirmed torrent and its files alone, whatever happened to the add.
        try { await App.Current.Backend.CallAsync("torrentAction", new { id, action = "discard" }); }
        catch (Exception e) { App.Log("Discarding an unconfirmed torrent failed", e); }
    }

    // An exception escaping async void would end the process.
    private async void Guard(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e)
        {
            if (_ended) return;
            Error.Text = e.Message;
            Error.Visibility = Visibility.Visible;
        }
    }
}
