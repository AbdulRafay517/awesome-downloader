using System.Collections.ObjectModel;
using AwesomeDownloader.Core;
using AwesomeDownloader.Core.Backend;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace AwesomeDownloader;

public sealed partial class RowResizeCursorPanel : Grid
{
    public RowResizeCursorPanel() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
}

// The tabs under the list for the one selected torrent. The snapshot has its live numbers; the rest is polled while it can be seen.
public sealed partial class TorrentDetailsPane : UserControl
{
    private const double MinPaneHeight = 80;

    private readonly Action<Func<Task>> _guard;
    private readonly DispatcherQueueTimer _timer;
    // The file trees of torrents whose priorities are being changed, by torrent.
    private readonly Dictionary<string, TorrentFileTree> _sending = [];
    private Download? _torrent;
    private TorrentDetails? _details;
    private TorrentFileTree? _files;
    // ponytail: height and collapsed state last until the app exits, like the sidebar's width.
    private double _height = 180;
    private bool _isCollapsed, _isWindowVisible, _isPolling;
    private int _sent;
    private string? _pollFailure;

    public ObservableCollection<TorrentDetailRow> GeneralRows { get; } = [];
    public ObservableCollection<TorrentDetailRow> PeerRows { get; } = [];
    public ObservableCollection<TorrentDetailRow> TrackerRows { get; } = [];

    // guard runs an action and shows its failure.
    public TorrentDetailsPane(Action<Func<Task>> guard)
    {
        _guard = guard;
        InitializeComponent();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => Poll();
        Tabs.SelectionChanged += (_, _) => ShowTab();
        Tabs.SelectedItem = Tabs.Items[0];
        ShowCollapsed();
        Visibility = Visibility.Collapsed;
    }

    // Null hides the pane.
    public void Show(Download? torrent)
    {
        var isOther = torrent?.Id != _torrent?.Id;
        _torrent = torrent;
        Visibility = torrent is null ? Visibility.Collapsed : Visibility.Visible;
        if (isOther)
        {
            _details = null;
            PeerRows.Clear();
            TrackerRows.Clear();
            ShowFiles(torrent is null ? null : _sending.GetValueOrDefault(torrent.Id));
        }
        ShowGeneral();
        if (isOther) UpdatePolling();
    }

    // False while the main window is hidden to the tray, and from when it is closed for good.
    public void SetWindowVisible(bool isVisible)
    {
        if (_isWindowVisible == isVisible) return;
        _isWindowVisible = isVisible;
        UpdatePolling();
    }

    private void UpdatePolling()
    {
        _timer.Stop();
        if (_torrent is null || _isCollapsed || !_isWindowVisible) return;
        _timer.Start();
        Poll();
    }

    private async void Poll()
    {
        if (_isPolling || _torrent is not { Id: var id }) return;
        _isPolling = true;
        var sent = _sent;
        try
        {
            var details = await App.Current.Backend.CallAsync<TorrentDetails>("torrentDetails", new { id });
            _pollFailure = null;
            // Another torrent may be selected by now. And an answer from before a change of priorities still has the old ones.
            if (_torrent?.Id == id) ShowDetails(id, details, withPriorities: sent == _sent && !_sending.ContainsKey(id));
        }
        // The torrent was just removed, or the app is closing. If neither, the next poll may do better.
        catch (Exception e) when (e is BackendException or OperationCanceledException) { }
        // An exception escaping async void would end the process.
        catch (Exception e)
        {
            // The same failure would otherwise fill the log, once a second.
            if (e.Message != _pollFailure) App.Log("Showing torrent details failed", e);
            _pollFailure = e.Message;
        }
        finally { _isPolling = false; }
    }

    private void ShowDetails(string id, TorrentDetails details, bool withPriorities)
    {
        _details = details;
        ShowGeneral();
        if (_files is null)
        {
            var files = TorrentFileTree.Build(details.Files);
            files.PriorityChosen += () => _guard(() => SendPrioritiesAsync(id, files));
            ShowFiles(files);
        }
        else _files.Update(details.Files, withPriorities);
        TorrentDetailRow.Sync(PeerRows, TorrentDetailRow.Peers(details.Peers));
        var selected = TrackersTab.SelectedItem as TorrentDetailRow;
        TorrentDetailRow.Sync(TrackerRows, TorrentDetailRow.Trackers(details.Trackers, DateTimeOffset.UtcNow));
        // A row that moved lost its selection.
        if (selected is not null && TrackerRows.Contains(selected)) TrackersTab.SelectedItem = selected;
    }

    private void ShowGeneral()
    {
        if (_torrent is not { Torrent: { } info } torrent) return;
        Progress.Value = Format.Percentage(torrent) ?? 0;
        TorrentDetailRow.Sync(GeneralRows, TorrentDetailRow.General(info, _details));
    }

    private void ShowFiles(TorrentFileTree? files)
    {
        _files = files;
        FileTree.ItemsSource = files?.Children;
    }

    // One request at a time per torrent, so that the last choice is also the last to be carried out.
    private async Task SendPrioritiesAsync(string id, TorrentFileTree files)
    {
        if (!_sending.TryAdd(id, files)) return; // The loop below sends this choice too.
        try
        {
            string[] priorities;
            do
            {
                priorities = files.Priorities();
                await TorrentAction(new { id, action = "priorities", priorities });
            }
            while (!files.Priorities().SequenceEqual(priorities));
        }
        finally
        {
            _sending.Remove(id);
            _sent++;
        }
    }

    private static Task TorrentAction(object parameters) => App.Current.Backend.CallAsync("torrentAction", parameters);

    private void OnTrackerSelected(object sender, SelectionChangedEventArgs e) =>
        EditTracker.IsEnabled = RemoveTracker.IsEnabled = TrackersTab.SelectedItem is TorrentDetailRow { IsEditable: true };

    private void OnAddTracker(object sender, RoutedEventArgs e) => _guard(async () =>
    {
        if (_torrent is not { Id: var id }) return;
        if (await AskTrackerAsync("Add tracker", "") is { Length: > 0 } url) await TorrentAction(new { id, action = "addTracker", url });
    });

    private void OnEditTracker(object sender, RoutedEventArgs e) => _guard(async () =>
    {
        if (_torrent is not { Id: var id } || TrackersTab.SelectedItem is not TorrentDetailRow { IsEditable: true, Key: var url }) return;
        if (await AskTrackerAsync("Edit tracker", url) is { Length: > 0 } newUrl && newUrl != url) await TorrentAction(new { id, action = "editTracker", url, newUrl });
    });

    private void OnRemoveTracker(object sender, RoutedEventArgs e) => _guard(async () =>
    {
        if (_torrent is not { Id: var id } || TrackersTab.SelectedItem is not TorrentDetailRow { IsEditable: true, Key: var url }) return;
        await TorrentAction(new { id, action = "removeTracker", url });
    });

    private static async Task<string?> AskTrackerAsync(string title, string url)
    {
        var address = new TextBox { Text = url, PlaceholderText = "Tracker address" };
        AutomationProperties.SetName(address, "Tracker address");
        return await App.Current.ShowDialogAsync(title, address, "Cancel", "OK") == ContentDialogResult.Primary ? address.Text.Trim() : null;
    }

    private void ShowTab()
    {
        UIElement[] pages = [GeneralTab, FilesTab, PeersTab, TrackersTab]; // In the order of Tabs.
        // Ctrl+click can leave no tab selected; the page then stays.
        if (Tabs.SelectedItem is { } tab)
            for (var i = 0; i < pages.Length; i++) pages[i].Visibility = Shown(Tabs.Items[i] == tab);
        TrackerButtons.Visibility = Shown(TrackersTab.Visibility == Visibility.Visible && !_isCollapsed);
    }

    // Expands the pane and moves the keyboard focus to its tabs.
    public void Reveal()
    {
        if (_isCollapsed) SetCollapsed(false);
        // After the click that led here, which focuses the row. A tab that was never laid out cannot take the focus.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            UpdateLayout();
            (Tabs.SelectedItem ?? (Control)Tabs).Focus(FocusState.Programmatic);
        });
    }

    private void OnCollapse(object sender, RoutedEventArgs e) => SetCollapsed(!_isCollapsed);

    private void SetCollapsed(bool isCollapsed)
    {
        _isCollapsed = isCollapsed;
        ShowCollapsed();
        UpdatePolling();
    }

    private void ShowCollapsed()
    {
        Height = _isCollapsed ? double.NaN : _height;
        Tabs.Visibility = Body.Visibility = Splitter.Visibility = Shown(!_isCollapsed);
        CollapsedTitle.Visibility = Shown(_isCollapsed);
        CollapseIcon.Glyph = _isCollapsed ? "\uE70E" : "\uE70D"; // ChevronUp, ChevronDown
        var name = _isCollapsed ? "Expand torrent details" : "Collapse torrent details";
        AutomationProperties.SetName(CollapseButton, name);
        ToolTipService.SetToolTip(CollapseButton, name);
        ShowTab();
    }

    private static Visibility Shown(bool isShown) => isShown ? Visibility.Visible : Visibility.Collapsed;

    private void OnSplitterDrag(object sender, DragDeltaEventArgs e) => Resize(-e.VerticalChange);

    private void OnSplitterKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (global::Windows.System.VirtualKey.Up or global::Windows.System.VirtualKey.Down)) return;
        Resize(e.Key == global::Windows.System.VirtualKey.Up ? 10 : -10);
        e.Handled = true;
    }

    // MaxHeight is what the window has room for.
    private void Resize(double change) => Height = _height = Math.Max(MinPaneHeight, Math.Min(ActualHeight + change, MaxHeight));
}
