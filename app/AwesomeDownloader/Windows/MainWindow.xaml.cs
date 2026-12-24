using System.Collections.ObjectModel;
using AwesomeDownloader.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace AwesomeDownloader;

// ProtectedCursor can be set only from a subclass, and Thumb is sealed.
public sealed partial class ResizeCursorPanel : Grid
{
    public ResizeCursorPanel() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
}

public sealed partial class MainWindow : Window
{
    private readonly HashSet<string> _pending = [];
    private readonly DispatcherQueueTimer _toastTimer;
    private readonly TorrentDetailsPane _details;
    private string _filter = "all", _search = "", _sort = "createdAt";
    private string? _category, _selectWhenListed;
    private TreeViewNode? _viewNode;
    private bool _ascending, _reconciling;
    private Download? _torrent;

    public ObservableCollection<DownloadRow> Rows { get; } = [];

    // The torrent that is the whole selection, again whenever its data changes; null for any other selection.
    public event Action<Download?>? PrimaryChanged;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(AppPaths.IconPath);
        WindowChrome.Apply(this);
        WindowSizing.Apply(this, 805, 465, 760, 450);
        _toastTimer = DispatcherQueue.CreateTimer();
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) => Toast.IsOpen = false;
        DetailsHost.Children.Add(_details = new TorrentDetailsPane(Guard));
        PrimaryChanged += _details.Show;
        AppWindow.Changed += (sender, e) => { if (e.DidVisibilityChange) _details.SetWindowVisible(sender.IsVisible); };
        _details.SetWindowVisible(AppWindow.IsVisible);
        // In case the first show raises no visibility change.
        Activated += (_, e) => { if (e.WindowActivationState != WindowActivationState.Deactivated) _details.SetWindowVisible(true); };
        Closed += (_, _) => _details.SetWindowVisible(false);
        Tree.SelectedNode = _viewNode = AllNode;
        App.Current.SnapshotChanged += (_, _) => Render();
        Render();
    }

    // Merged once per snapshot; several places ask for it on each.
    internal static IReadOnlyList<Download> All
    {
        get
        {
            if (App.Current.Snapshot is not { } snapshot) return [];
            if (!ReferenceEquals(snapshot, _merged.Snapshot)) _merged = (snapshot, TorrentView.Merge(snapshot));
            return _merged.All;
        }
    }
    private static (Snapshot? Snapshot, IReadOnlyList<Download> All) _merged = (null, []);
    private List<Download> Selected => List.SelectedItems.Cast<DownloadRow>().Select(r => r.Data).ToList();
    private Download? Primary => (List.SelectedItem as DownloadRow)?.Data;

    // Same keys and direction rules as renderer render(); applied with a stable sort like Array.prototype.sort.
    internal static int Compare(Download a, Download b, string sort, bool ascending)
    {
        var result = sort switch
        {
            "total" => Math.Max(0, a.Total ?? 0).CompareTo(Math.Max(0, b.Total ?? 0)),
            "createdAt" => (a.CreatedAt ?? DateTimeOffset.UnixEpoch).CompareTo(b.CreatedAt ?? DateTimeOffset.UnixEpoch),
            "filename" => string.Compare(a.Filename ?? "", b.Filename ?? "", StringComparison.CurrentCulture),
            _ => string.Compare(a.Status ?? "", b.Status ?? "", StringComparison.CurrentCulture),
        };
        return ascending ? result : -result;
    }

    private void Render()
    {
        if (App.Current.Snapshot is not { } snapshot) return;
        var all = All;
        var visible = all.Where(d => Format.Matches(d, _filter, _category, _search))
            .Order(Comparer<Download>.Create((a, b) => Compare(a, b, _sort, _ascending))).ToList();
        _reconciling = true;
        try { Reconcile(visible); }
        finally { _reconciling = false; }
        EmptyState.Visibility = visible.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyMessage.Text = _search.Length > 0 ? "No downloads match your search." : "No downloads to display.";
        var complete = all.Count(Format.IsFinished);
        ListCount.Text = $"{visible.Count} {(visible.Count == 1 ? "download" : "downloads")}"
            + (all.Count != visible.Count ? $" of {all.Count}" : "") + $" ({complete} completed)";
        StatusSummary.Text = Format.Bytes(all.Sum(d => d.Speed ?? 0)) + "/sec";
        var needsBrowser = snapshot.Integration.Packaged && !snapshot.Integration.Browsers.Any(b => b.Connected);
        ToolTipService.SetToolTip(IntegrationButton, needsBrowser ? "No browser integration is connected. Click to set it up." : "Browser Integration");
        UpdateControls();
        RaisePrimary();
        if (_selectWhenListed is { } id && all.Any(d => d.Id == id))
        {
            _selectWhenListed = null;
            SelectListed(id);
        }
    }

    // A torrent that was just added arrives with the next snapshot, or came with the last one.
    internal void SelectWhenListed(string id)
    {
        _selectWhenListed = id;
        Render();
    }

    private void SelectListed(string id)
    {
        if (IndexOf(id, 0) < 0)
        {
            // The current view or search hides it.
            Search.Text = _search = "";
            Tree.SelectedNode = _viewNode = AllNode;
            SetView("all", null);
        }
        var row = Rows[IndexOf(id, 0)];
        List.SelectedItems.Clear();
        List.SelectedItem = row;
        List.ScrollIntoView(row);
    }

    private void RaisePrimary()
    {
        // Reconcile drops and restores the selection of a row that moves.
        if (_reconciling) return;
        var torrent = List.SelectedItems.Count == 1 && Primary is { } d && Format.IsTorrent(d) ? d : null;
        if (torrent == _torrent) return;
        _torrent = torrent;
        PrimaryChanged?.Invoke(torrent);
    }

    // Update rows in place so selection and scroll position survive every snapshot.
    private void Reconcile(List<Download> visible)
    {
        var ids = visible.Select(d => d.Id).ToHashSet();
        var selected = List.SelectedItems.Cast<DownloadRow>().ToList();
        for (var i = Rows.Count - 1; i >= 0; i--)
            if (!ids.Contains(Rows[i].Id)) Rows.RemoveAt(i);
        for (var i = 0; i < visible.Count; i++)
        {
            var d = visible[i];
            var at = IndexOf(d.Id, i); // ponytail: linear scan per row, fine for hundreds of downloads.
            if (at < 0) { Rows.Insert(i, new DownloadRow(d)); continue; }
            if (at != i) Rows.Move(at, i);
            Rows[i].Update(d);
        }
        // ListView drops selection on a moved item (Move is remove + insert); put it back.
        foreach (var row in selected)
            if (ids.Contains(row.Id) && !List.SelectedItems.Contains(row)) List.SelectedItems.Add(row);
    }

    private int IndexOf(string id, int from)
    {
        for (var i = from; i < Rows.Count; i++) if (Rows[i].Id == id) return i;
        return -1;
    }

    private void UpdateControls()
    {
        var selected = Selected.Where(d => !_pending.Contains(d.Id)).ToList();
        var d = Primary;
        var all = All;
        ResumeButton.IsEnabled = selected.Any(x => Format.CanResume(x) || x.NeedsReview || Format.CanSeedAgain(x));
        StopButton.IsEnabled = selected.Any(Format.CanPause);
        RemoveButton.IsEnabled = selected.Count > 0;
        OpenButton.IsEnabled = d is not null && Format.IsFinished(d);
        RevealButton.IsEnabled = DetailsButton.IsEnabled = d is not null;
        PauseAllButton.IsEnabled = StopQueueButton.IsEnabled = all.Any(Format.CanPause);
        ResumeAllButton.IsEnabled = all.Any(Format.CanResume);
        RemoveCompletedButton.IsEnabled = all.Any(x => Format.StatusOf(x) == "completed");
    }

    private void Notify(string message, bool error = false)
    {
        Toast.Message = message;
        Toast.Severity = error ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
        Toast.IsOpen = true;
        _toastTimer.Interval = TimeSpan.FromSeconds(error ? 14 : 7);
        _toastTimer.Start();
    }

    private Task PerformAction(Download d, string action) => PerformAction(d, () => RunAction(d, action));

    private async Task PerformAction(Download d, Func<Task> work)
    {
        if (!_pending.Add(d.Id)) return;
        UpdateControls();
        try { await work(); }
        catch (Exception e) { Notify(e.Message, true); }
        finally
        {
            _pending.Remove(d.Id);
            UpdateControls();
        }
    }

    // open/openWith/reveal run here (main.cjs:220-226); everything else is the engine's.
    internal static async Task RunAction(Download d, string action)
    {
        switch (action)
        {
            case "open" or "openWith":
                if (!Format.IsFinished(d) || string.IsNullOrEmpty(d.Path)) throw new InvalidOperationException("This download has not finished.");
                if (action == "open") Shell.Open(d.Path); else Shell.OpenWith(d.Path);
                break;
            // A torrent with several files is a folder, which is what opens then.
            case "reveal" when Format.IsTorrent(d) && Directory.Exists(d.Path):
                Shell.Open(d.Path);
                break;
            case "reveal":
                Shell.Reveal(d.Path, d.Directory ?? "");
                break;
            default:
                if (Format.IsTorrent(d)) await TorrentAction(new { id = d.Id, action = action == "retry" ? "resume" : action });
                else await App.Current.Backend.CallAsync("action", new { id = d.Id, action });
                break;
        }
    }

    private static Task TorrentAction(object parameters) => App.Current.Backend.CallAsync("torrentAction", parameters);

    // Also the Scheduler's Start Queue / Stop Queue (renderer commands.resumeAll / pauseAll).
    internal static async Task BulkAction(string action)
    {
        var targets = All.Where(action == "pause" ? Format.CanPause : Format.CanResume).ToList();
        var failures = await RunEach(targets, d => action == "resume" && Format.StatusOf(d) is "failed" or "cancelled" ? "retry" : action);
        if (failures.Count > 0) throw new InvalidOperationException($"{failures.Count} operation(s) failed: {failures[0].Message}");
    }

    private static async Task<List<Exception>> RunEach(IEnumerable<Download> downloads, Func<Download, string> action)
    {
        var failures = new List<Exception>();
        await Task.WhenAll(downloads.Select(async d =>
        {
            try { await RunAction(d, action(d)); }
            catch (Exception e) { failures.Add(e); } // Continuations resume on the UI thread, so the list is not shared across threads.
        }));
        return failures;
    }

    private static async Task<bool> ConfirmAsync(string message)
        => await App.Current.ShowDialogAsync(null, message, "Cancel", "OK") == ContentDialogResult.Primary;

    // Every async event handler runs through here: an exception escaping async void would end the process.
    private async void Guard(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) { Notify(e.Message, true); }
    }

    private void SetView(string filter, string? category)
    {
        _filter = filter;
        _category = category;
        TorrentColumns.Shared.Show(filter.StartsWith("torrents", StringComparison.Ordinal));
        Render();
    }

    private void OnSidebarDrag(object sender, DragDeltaEventArgs e) => ResizeSidebar(e.HorizontalChange);

    private void OnSidebarKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (global::Windows.System.VirtualKey.Left or global::Windows.System.VirtualKey.Right)) return;
        ResizeSidebar(e.Key == global::Windows.System.VirtualKey.Left ? -10 : 10);
        e.Handled = true;
    }

    // ponytail: the width lasts until the app exits (closing only hides this window); add a setting if it must survive a restart.
    private void ResizeSidebar(double change) =>
        SidebarColumn.Width = new GridLength(Math.Clamp(SidebarColumn.ActualWidth + change, SidebarColumn.MinWidth, SidebarColumn.MaxWidth));

    // The details pane shrinks before the list goes below its minimum; by itself an Auto row would push the find bar out of the window.
    private void OnBodySizeChanged(object sender, SizeChangedEventArgs e) =>
        _details.MaxHeight = Math.Max(0, Body.ActualHeight - Body.BorderThickness.Top - Body.BorderThickness.Bottom - FindBar.ActualHeight - ListRow.MinHeight);

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateControls();
        RaisePrimary();
    }

    private void OnRowDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is DownloadRow row) OpenRow(row);
    }

    // Torrents have no progress window: a finished one opens its folder, any other shows in the details pane.
    private void OpenRow(DownloadRow row)
    {
        if (!Format.IsTorrent(row.Data)) Guard(() => OpenProgress(row.Id));
        else if (Format.IsFinished(row.Data)) Guard(() => PerformAction(row.Data, "reveal"));
        else
        {
            if (List.SelectedItems.Count > 1) List.SelectedItems.Clear();
            List.SelectedItem = row;
            _details.Reveal();
        }
    }

    // Raised for a right-click, a long press and the menu key; the last has the ListViewItem itself as its source.
    private void OnRowContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (((e.OriginalSource as FrameworkElement)?.DataContext ?? (e.OriginalSource as ListViewItem)?.Content) is not DownloadRow row) return;
        if (row.Data.Torrent is null) return;
        e.Handled = true;
        if (!List.SelectedItems.Contains(row))
        {
            List.SelectedItems.Clear();
            List.SelectedItem = row;
        }
        UpdateControls();
        var menu = TorrentMenu(row.Data, row.Data.Torrent);
        if (e.TryGetPosition(List, out var point)) menu.ShowAt(List, point);
        else menu.ShowAt((FrameworkElement)e.OriginalSource);
    }

    // The first three are the toolbar's and act on the whole selection; the rest are for the torrent that was clicked.
    private MenuFlyout TorrentMenu(Download d, TorrentInfo torrent)
    {
        var menu = new MenuFlyout();
        void Add(MenuFlyoutItem item, bool enabled, RoutedEventHandler click)
        {
            item.IsEnabled = enabled;
            item.Click += click;
            menu.Items.Add(item);
        }
        var idle = !_pending.Contains(d.Id);
        Add(new() { Text = "Resume" }, ResumeButton.IsEnabled, OnResume);
        Add(new() { Text = "Stop" }, StopButton.IsEnabled, OnStop);
        // Not sent by the menu item: OnRemove takes that for the Delete key.
        Add(new() { Text = "Delete" }, RemoveButton.IsEnabled, (_, e) => OnRemove(RemoveButton, e));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(new() { Text = "Force re-check" }, idle, (_, _) => Guard(() => PerformAction(d, "recheck")));
        var sequential = new ToggleMenuFlyoutItem { Text = "Download in sequential order", IsChecked = torrent.Sequential };
        Add(sequential, idle, (_, _) => Guard(() => PerformAction(d, () => TorrentAction(new { id = d.Id, action = "sequential", enabled = !torrent.Sequential }))));
        Add(new() { Text = "Set location…" }, idle, (_, _) => Guard(async () =>
        {
            if (await DownloadForm.PickFolderAsync(this) is { } directory) await PerformAction(d, () => TorrentAction(new { id = d.Id, action = "move", directory }));
        }));
        Add(new() { Text = "Open containing folder" }, idle, (_, _) => Guard(() => PerformAction(d, "reveal")));
        Add(new() { Text = "Copy magnet link" }, torrent.Magnet is not null, (_, _) => Guard(() =>
        {
            var package = new DataPackage();
            package.SetText(torrent.Magnet);
            Clipboard.SetContent(package);
            return Task.CompletedTask;
        }));
        return menu;
    }

    private async Task OpenProgress(string id)
    {
        try { await App.Current.OpenProgressAsync(id); }
        catch (Exception e) { Notify(e.Message, true); }
    }

    private void OnSort(object sender, RoutedEventArgs e)
    {
        var next = (string)((Button)sender).Tag;
        _ascending = _sort != next || !_ascending;
        _sort = next;
        Render();
    }

    private void OnSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        _search = sender.Text.Trim();
        Render();
    }

    private void OnTreeInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        var node = args.InvokedItem as TreeViewNode;
        if (node?.Content as string != "Grabber projects") _viewNode = node;
        switch (node?.Content as string)
        {
            case "All Downloads": SetView("all", null); break;
            case "Compressed": SetView("all", "Archives"); break;
            case "Documents": SetView("all", "Documents"); break;
            case "Music": SetView("all", "Audio"); break;
            case "Programs": SetView("all", "Programs"); break;
            case "Video": SetView("all", "Video"); break;
            case "Other": SetView("all", "Other"); break;
            case "Torrents": SetView("torrents", null); break;
            case "Downloading": SetView("torrentsDownloading", null); break;
            case "Seeding": SetView("torrentsSeeding", null); break;
            case "Unfinished": SetView("unfinished", null); break;
            case "Finished": SetView("completed", null); break;
            case "Queues": SetView("queued", null); break;
            case "Grabber projects":
                DispatcherQueue.TryEnqueue(() => Tree.SelectedNode = _viewNode);
                Notify("Website grabber projects are not available in this build. Use Add URL to add direct download links.");
                break;
        }
    }

    // Menu and toolbar handlers (desktop/main.cjs menu template, renderer commands).
    private const long MaxImportBytes = 2 * 1024 * 1024;

    private void OnAdd(object sender, RoutedEventArgs e) => Open(() => App.Current.OpenAdd());
    private void OnPaste(object sender, RoutedEventArgs e) => Open(() => App.Current.OpenAdd("paste"));
    private void OnOptions(object sender, RoutedEventArgs e) => Open(App.Current.OpenOptions);
    private void OnScheduler(object sender, RoutedEventArgs e) => Open(App.Current.OpenScheduler);
    private void OnIntegration(object sender, RoutedEventArgs e) => Open(App.Current.OpenIntegration);
    private void Open(Action open) => Guard(() => { open(); return Task.CompletedTask; });
    private void OnCheckUpdates(object sender, RoutedEventArgs e) => Guard(App.Current.CheckForUpdatesAsync);
    private void OnExit(object sender, RoutedEventArgs e) => Guard(() => App.Current.QuitAsync());
    private void OnFind(object sender, RoutedEventArgs e) => Search.Focus(FocusState.Programmatic);
    private void OnPauseAll(object sender, RoutedEventArgs e) => Guard(() => BulkAction("pause"));
    private void OnResumeAll(object sender, RoutedEventArgs e) => Guard(() => BulkAction("resume"));

    private void OnAllDownloads(object sender, RoutedEventArgs e)
    {
        Tree.SelectedNode = _viewNode = AllNode;
        SetView("all", null);
    }

    private void OnDetails(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is DownloadRow row) OpenRow(row);
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        if (Primary is { } d) Guard(() => PerformAction(d, "open"));
    }

    private void OnReveal(object sender, RoutedEventArgs e)
    {
        if (Primary is { } d) Guard(() => PerformAction(d, "reveal"));
    }

    private void OnResume(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        if (Primary is { NeedsReview: true } review) { await OpenProgress(review.Id); return; }
        await Task.WhenAll(Selected.Where(d => Format.CanResume(d) || Format.CanSeedAgain(d))
            .Select(d => PerformAction(d, Format.StatusOf(d) is "failed" or "cancelled" ? "retry" : "resume")));
    });

    private void OnStop(object sender, RoutedEventArgs e)
        => Guard(() => Task.WhenAll(Selected.Where(Format.CanPause).Select(d => PerformAction(d, "pause"))));

    // The content of an open drop-down is outside the pane's visual tree, but its popup is in it. In a dialog Delete must not reach the list either.
    private bool IsInDetailsOrDialog(DependencyObject? element)
    {
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot);
        for (; element is not null; element = popups.FirstOrDefault(p => p.Child == element) ?? VisualTreeHelper.GetParent(element))
            if (element == _details || element is ContentDialog) return true;
        return false;
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        // The Delete accelerator is window-wide: in a text box Delete edits text, and in the details pane it must not reach the list.
        if (sender is MenuFlyoutItem && FocusManager.GetFocusedElement(Root.XamlRoot) is var focused && (focused is TextBox || IsInDetailsOrDialog(focused as DependencyObject))) return;
        Guard(async () =>
        {
            var targets = Selected.Where(d => !_pending.Contains(d.Id)).ToList();
            if (targets.Count == 0) return;
            if (targets.Exists(Format.IsTorrent))
            {
                var answer = await App.Current.ShowDialogAsync(null, $"Delete {targets.Count} item(s) from the list?", "Cancel", "OK", "Delete with files");
                if (answer == ContentDialogResult.None) return;
                await Task.WhenAll(targets.Select(d => answer == ContentDialogResult.Secondary && Format.IsTorrent(d)
                    ? PerformAction(d, () => TorrentAction(new { id = d.Id, action = "remove", deleteData = true }))
                    : PerformAction(d, "remove")));
                return;
            }
            // Single-row copy is renderer performAction's; the multi-row copy adapts removeCompleted's.
            var message = targets.Count == 1
                ? $"Delete “{targets[0].Filename ?? "this download"}” from the download list?\n\nThe downloaded file will remain on your PC."
                : $"Delete {targets.Count} download(s) from the list?\n\nThe downloaded files will remain on your PC.";
            if (!await ConfirmAsync(message)) return;
            await Task.WhenAll(targets.Select(d => PerformAction(d, "remove")));
        });
    }

    private void OnRemoveCompleted(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        var targets = All.Where(d => Format.StatusOf(d) == "completed").ToList();
        if (targets.Count == 0 || !await ConfirmAsync($"Delete {targets.Count} completed download(s) from the list?\n\nThe downloaded files will remain on your PC.")) return;
        var failures = await RunEach(targets, _ => "remove");
        if (failures.Count > 0) Notify(failures[0].Message, true);
    });

    private void OnExport(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        try
        {
            var picker = new FileSavePicker(AppWindow.Id) { SuggestedFileName = "downloads" };
            picker.FileTypeChoices.Add("URL list", [".txt"]);
            var result = await picker.PickSaveFileAsync();
            if (result is null) return;
            // Import takes only HTTP(S) addresses, so a magnet link would make it refuse the whole list.
            var urls = All.Where(d => !Format.IsTorrent(d) && !string.IsNullOrEmpty(d.Url)).Select(d => d.Url);
            await File.WriteAllTextAsync(result.Path, string.Join("\r\n", urls));
        }
        catch (Exception ex) { await App.Current.ShowDialogAsync("Could not export downloads", ex.Message, "OK"); }
    });

    private void OnImport(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add(".txt");
            var result = await picker.PickSingleFileAsync();
            if (result is null) return;
            if (new FileInfo(result.Path).Length > MaxImportBytes) throw new InvalidOperationException("URL list must be smaller than 2 MiB.");
            var urls = (await File.ReadAllTextAsync(result.Path)).Split('\n').Select(u => u.Trim()).Where(u => u.Length > 0).ToList();
            await App.Current.Backend.CallAsync("add", new { urls, queueOnly = true });
            await App.Current.ShowDialogAsync($"Imported {urls.Count} downloads.", "The imported downloads are paused. Select Start Queue to begin.", "OK");
        }
        catch (Exception ex) { await App.Current.ShowDialogAsync("Could not import downloads", ex.Message, "OK"); }
    });

    private void OnAbout(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        await App.Current.ShowDialogAsync("About Awesome Downloader",
            $"Awesome Downloader {App.Version}\n\nDownload manager with browser integration. Original implementation inspired by IDM. Full IDM feature parity is in development.", "OK");
    });
}
