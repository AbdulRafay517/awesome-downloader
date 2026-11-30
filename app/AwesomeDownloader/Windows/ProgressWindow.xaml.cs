using System.Globalization;
using AwesomeDownloader.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Windows.Storage.Pickers;

namespace AwesomeDownloader;

public sealed record SegmentRow(string Number, string Downloaded, string Info);

// One download's progress, review and completion window (main.cjs openProgress + renderer #details-dialog / openReview).
public sealed partial class ProgressWindow : Window
{
    private enum Mode { None, Review, Details, Complete }

    private static readonly Dictionary<string, string> StatusNames = new()
    {
        ["completed"] = "Complete", ["downloading"] = "Receiving data…", ["connecting"] = "Connecting…", ["paused"] = "Stopped",
        ["queued"] = "Queued", ["scheduled"] = "Scheduled", ["failed"] = "Error", ["cancelled"] = "Cancelled", ["assembling"] = "Finalizing…",
    };

    private readonly string _id;
    private readonly DispatcherQueueTimer _toastTimer;
    private Mode _mode;
    private bool _closing, _closed, _prompting, _busy;
    private (double Width, double Height) _expanded = (565, 485);
    private List<(double Weight, double Percent)> _segments = [];

    public ProgressWindow(string id, Download d)
    {
        _id = id;
        InitializeComponent();
        AppWindow.SetIcon(AppPaths.IconPath);
        _toastTimer = DispatcherQueue.CreateTimer();
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) => Toast.IsOpen = false;
        if (d.NeedsReview) WindowSizing.Apply(this, 565, 365, 540, 330);
        else if (Format.StatusOf(d) == "completed") WindowSizing.Apply(this, 480, 280, 470, 270);
        else WindowSizing.Apply(this, 565, 485, 540, 440);
        AppWindow.Closing += OnClosing;
        App.Current.SnapshotChanged += OnSnapshot;
        Closed += (_, _) =>
        {
            _closed = true;
            _toastTimer.Stop();
            App.Current.SnapshotChanged -= OnSnapshot;
        };
        Render(d);
    }

    private Download? Latest => App.Current.Snapshot?.Downloads.FirstOrDefault(x => x.Id == _id);
    private Settings? Settings => App.Current.Snapshot?.Settings;

    public void ShowComplete() => WindowSizing.Apply(this, 480, 280, 470, 270);

    // Closes without asking; the closing flag lets the AppWindow.Closing handler through.
    public void CloseNow()
    {
        if (_closed) return;
        _closing = true;
        // An open ContentDialog would otherwise hold App's dialog gate forever.
        if (Root.XamlRoot is { } xamlRoot)
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
                if (popup.Child is ContentDialog dialog) dialog.Hide();
        Close();
    }

    private void OnSnapshot(object? sender, Snapshot snapshot)
    {
        var d = snapshot.Downloads.FirstOrDefault(x => x.Id == _id);
        if (ProgressPolicy.ShouldCloseForCancelled(d)) { CloseNow(); return; }
        Render(d!);
    }

    private void Render(Download d)
    {
        var status = Format.StatusOf(d);
        Title = d.NeedsReview ? "Download File Info" : status == "completed" ? "Download complete"
            : (d.Total is > 0 ? $"{Math.Floor((double)(d.Downloaded ?? 0) / d.Total.Value * 100).ToString(CultureInfo.InvariantCulture)}% " : "") + d.Filename;
        var mode = d.NeedsReview ? Mode.Review : status == "completed" ? Mode.Complete : Mode.Details;
        if (mode != _mode)
        {
            if (_mode == Mode.Review && mode == Mode.Details) WindowSizing.Apply(this, 565, 485, 540, 440);
            if (mode == Mode.Review) FillReview(d);
            if (mode == Mode.Details) FillDetailForms();
            _mode = mode;
            ReviewPanel.Visibility = mode == Mode.Review ? Visibility.Visible : Visibility.Collapsed;
            DetailsPanel.Visibility = mode == Mode.Details ? Visibility.Visible : Visibility.Collapsed;
            CompletePanel.Visibility = mode == Mode.Complete ? Visibility.Visible : Visibility.Collapsed;
        }
        if (mode == Mode.Details) RenderDetails(d, status);
        if (mode == Mode.Complete) RenderComplete(d);
    }

    // renderer showDetails: the form fields are filled once, not on every snapshot.
    private void FillDetailForms()
    {
        var settings = Settings;
        SpeedLimit.Value = settings?.SpeedLimitKbps ?? 0;
        NotifyComplete.IsChecked = settings?.NotifyOnComplete ?? true;
        RevealComplete.IsChecked = settings?.RevealOnComplete == true;
        CompletionResult.Text = "";
    }

    // renderer renderDetails.
    private void RenderDetails(Download d, string status)
    {
        var percent = Format.Percentage(d);
        TransferSource.Text = d.Url ?? "";
        ToolTipService.SetToolTip(TransferSource, d.Url);
        var rows = new List<(string, string)>
        {
            ("Status", StatusNames.GetValueOrDefault(status, status)),
            ("File size", Format.SizeLabel(d)),
            ("Downloaded", Format.Bytes(d.Downloaded ?? 0) + (percent is { } p ? $" ({p.ToString("0.00", CultureInfo.InvariantCulture)}%)" : "")),
            ("Transfer rate", status == "downloading" ? Format.Bytes(d.Speed ?? 0) + "/sec" : "0 B/sec"),
            ("Time left", status == "downloading" ? (Format.TimeLeft(d) is { Length: > 0 } left ? left : "Estimating…") : "—"),
            ("Resume capability", d.Resumable switch { true => "Yes", false => "No", null => "Checking…" }),
        };
        if (d.Duration is { } duration && duration > 0) rows.Insert(1, ("Video duration", $"{Math.Floor(duration / 60)} min {Math.Floor(duration % 60)} sec"));
        if (d.StreamProgress is { Total: > 0 } sp && status != "completed") rows.Add(("Segments", $"{sp.Completed} / {sp.Total}"));
        if (d.ScheduledAt is { } at && status == "scheduled") rows.Add(("Start at", at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
        if (!string.IsNullOrEmpty(d.Notice)) rows.Add(("Note", d.Notice));
        RenderRows(rows);

        DetailProgress.IsIndeterminate = percent is null && status is "downloading" or "connecting";
        DetailProgress.Value = percent ?? 0;

        var segments = d.ConnectionsProgress ?? [];
        SegmentRows.ItemsSource = segments.Select((s, i) => new SegmentRow((i + 1).ToString(CultureInfo.InvariantCulture), Format.Bytes(s.Downloaded),
            s.Status is "complete" or "completed" ? "Completed." : string.IsNullOrEmpty(s.Status) ? (status == "downloading" ? "Receiving data…" : StatusNames.GetValueOrDefault(status, status)) : s.Status)).ToList();
        RenderSegmentMap(segments);
        SegmentNote.Text = segments.Count > 0 ? $"{segments.Count} connection(s)" : status == "completed" ? "Download completed." : "Connection progress appears when the transfer starts.";

        DetailError.Text = d.Error ?? "";
        DetailError.Visibility = string.IsNullOrEmpty(d.Error) ? Visibility.Collapsed : Visibility.Visible;
        DetailOpen.IsEnabled = status == "completed";
        DetailResume.IsEnabled = Format.CanResume(d) && !_busy;
        DetailStop.IsEnabled = Format.CanPause(d) && !_busy;
        DetailCancel.IsEnabled = status is not ("completed" or "cancelled") && !_busy;
    }

    private void RenderRows(List<(string Label, string Value)> rows)
    {
        StatusPanel.Children.Clear();
        StatusPanel.RowDefinitions.Clear();
        for (var i = 0; i < rows.Count; i++)
        {
            StatusPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = rows[i].Label + ":" };
            var value = new TextBlock { Text = rows[i].Value, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            StatusPanel.Children.Add(label);
            StatusPanel.Children.Add(value);
        }
    }

    // Each connection's cell is as wide as its byte range, filled by how much of that range has arrived.
    private void RenderSegmentMap(IReadOnlyList<ConnectionProgress> segments)
    {
        List<(double Weight, double Percent)> next = segments.Select(s =>
        {
            var length = s.Total ?? (s.End is { } end ? end - s.Start + 1 : 0);
            return ((double)Math.Max(1, length), length > 0 ? Math.Min(100, (double)s.Downloaded / length * 100) : 0);
        }).ToList<(double, double)>();
        if (next.SequenceEqual(_segments)) return;
        _segments = next;
        SegmentMap.Children.Clear();
        SegmentMap.ColumnDefinitions.Clear();
        var fill = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
        fill.GradientStops.Add(new GradientStop { Color = global::Windows.UI.Color.FromArgb(255, 0x54, 0xCB, 0xCD), Offset = 0 });
        fill.GradientStops.Add(new GradientStop { Color = global::Windows.UI.Color.FromArgb(255, 0x29, 0x4E, 0xA2), Offset = 0.5 });
        fill.GradientStops.Add(new GradientStop { Color = global::Windows.UI.Color.FromArgb(255, 0x4D, 0xC0, 0xD5), Offset = 1 });
        var divider = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0xB2, 0xC6, 0xDD));
        for (var i = 0; i < next.Count; i++)
        {
            SegmentMap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(next[i].Weight, GridUnitType.Star) });
            var cell = new Grid { BorderBrush = divider, BorderThickness = new Thickness(0, 0, 1, 0) };
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(next[i].Percent, GridUnitType.Star) });
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - next[i].Percent, GridUnitType.Star) });
            cell.Children.Add(new Rectangle { Fill = fill });
            Grid.SetColumn(cell, i);
            SegmentMap.Children.Add(cell);
        }
    }

    private void RenderComplete(Download d)
    {
        var size = d.Total is > 0 ? d.Total.Value : d.Downloaded ?? 0;
        CompleteSummary.Text = $"Download complete\nDownloaded {Format.Bytes(size)} ({size.ToString(CultureInfo.InvariantCulture)} Bytes)";
        CompleteUrl.Text = d.Url ?? "";
        CompletePath.Text = d.Path ?? "";
        SuppressCompletion.IsChecked = Settings?.HideCompletionDialog == true;
    }

    // renderer openReview.
    private void FillReview(Download d)
    {
        ReviewUrl.Text = d.Url ?? "";
        ReviewFilename.Text = d.Filename ?? "";
        ReviewDescription.Text = d.Description ?? "";
        ReviewCategory.SelectedIndex = Math.Max(0, ReviewCategory.Items.IndexOf(d.Category ?? ""));
        RememberCategory.IsEnabled = ReviewCategory.SelectedIndex > 0;
        ReviewDirectory.Text = string.IsNullOrEmpty(d.Directory) ? Settings?.DefaultDirectory ?? "" : d.Directory;
    }

    private string? SelectedCategory => ReviewCategory.SelectedIndex > 0 ? (string)ReviewCategory.SelectedItem : null;

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedCategory is { } category && Settings?.CategoryDirectories.GetValueOrDefault(category) is { Length: > 0 } folder) ReviewDirectory.Text = folder;
        RememberCategory.IsEnabled = SelectedCategory is not null;
        if (!RememberCategory.IsEnabled) RememberCategory.IsChecked = false;
    }

    private void OnBrowse(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        try
        {
            var result = await new FolderPicker(AppWindow.Id).PickSingleFolderAsync();
            if (result is not null) ReviewDirectory.Text = result.Path;
        }
        catch (Exception ex) { ShowReviewError(ex.Message); }
    });

    private void OnReviewLater(object sender, RoutedEventArgs e) => Guard(() => SubmitReviewAsync(true));
    private void OnReviewStart(object sender, RoutedEventArgs e) => Guard(() => SubmitReviewAsync(false));

    // renderer add-form submit, review branch.
    private async Task SubmitReviewAsync(bool queueOnly)
    {
        ReviewError.Visibility = Visibility.Collapsed;
        ReviewStart.IsEnabled = ReviewLater.IsEnabled = false;
        try
        {
            var directory = ReviewDirectory.Text;
            var category = SelectedCategory;
            var filename = ReviewFilename.Text.Trim();
            if (RememberCategory.IsChecked == true && category is not null && directory.Length > 0 && Settings is { } settings)
                await App.Current.Sidecar.CallAsync("settings", new { categoryDirectories = new Dictionary<string, string>(settings.CategoryDirectories) { [category] = directory } });
            // reviewDownload rejects null directory/category, so absent fields are left out, as the renderer does.
            var data = new Dictionary<string, object> { ["id"] = _id, ["description"] = ReviewDescription.Text.Trim(), ["queueOnly"] = queueOnly };
            if (filename.Length > 0) data["filename"] = filename;
            if (directory.Length > 0) data["directory"] = directory;
            if (category is not null) data["category"] = category;
            await App.Current.Sidecar.CallAsync("review", data);
            // Start Download continues in this window as the transfer view (Render switches on the snapshot); Download Later closes it.
            if (queueOnly) CloseNow();
        }
        catch (Exception ex) { ShowReviewError(ex.Message); }
        finally { ReviewStart.IsEnabled = ReviewLater.IsEnabled = true; }
    }

    private void ShowReviewError(string message)
    {
        ReviewError.Text = message;
        ReviewError.Visibility = Visibility.Visible;
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        StatusPanel.Visibility = sender.SelectedItem == StatusTab ? Visibility.Visible : Visibility.Collapsed;
        SpeedPanel.Visibility = sender.SelectedItem == SpeedTab ? Visibility.Visible : Visibility.Collapsed;
        CompletionPanel.Visibility = sender.SelectedItem == CompletionTab ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnApplySpeed(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        SpeedError.Visibility = Visibility.Collapsed;
        try
        {
            if (double.IsNaN(SpeedLimit.Value)) throw new InvalidOperationException("Enter a speed limit.");
            await App.Current.Sidecar.CallAsync("settings", new { speedLimitKbps = SpeedLimit.Value });
            Notify("Global speed limit saved.");
        }
        catch (Exception ex)
        {
            SpeedError.Text = ex.Message;
            SpeedError.Visibility = Visibility.Visible;
        }
    });

    private void OnApplyCompletion(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        try
        {
            await App.Current.Sidecar.CallAsync("settings", new { notifyOnComplete = NotifyComplete.IsChecked == true, revealOnComplete = RevealComplete.IsChecked == true });
            CompletionResult.Text = " Saved.";
        }
        catch (Exception ex) { CompletionResult.Text = " " + ex.Message; }
    });

    private void OnSuppressCompletion(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        var hide = SuppressCompletion.IsChecked == true;
        try { await App.Current.Sidecar.CallAsync("settings", new { hideCompletionDialog = hide }); }
        catch
        {
            SuppressCompletion.IsChecked = !hide;
            throw;
        }
    });

    private void OnToggleDetails(object sender, RoutedEventArgs e)
    {
        var collapse = ConnectionDetails.Visibility == Visibility.Visible;
        ConnectionDetails.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        ToggleDetails.Content = collapse ? ">> Show details" : "<< Hide details";
        // main.cjs resizeProgress.
        var (width, height) = WindowSizing.SizeDip(this);
        if (!collapse)
        {
            WindowSizing.Apply(this, (int)Math.Max(540, _expanded.Width), (int)Math.Max(440, _expanded.Height), 540, 440);
            return;
        }
        if (height > 360) _expanded = (width, height);
        WindowSizing.Apply(this, (int)Math.Max(540, width), 340, 540, 325);
    }

    private void OnResume(object sender, RoutedEventArgs e) =>
        Act(d => Format.StatusOf(d) is "failed" or "cancelled" ? "retry" : "resume");

    private void OnPause(object sender, RoutedEventArgs e) => Act(_ => "pause");
    private void OnOpen(object sender, RoutedEventArgs e) => Act(_ => "open");
    private void OnOpenWith(object sender, RoutedEventArgs e) => Act(_ => "openWith");
    private void OnReveal(object sender, RoutedEventArgs e) => Act(_ => "reveal");

    // renderer performAction, without the remove confirm (this window never removes through it).
    private void Act(Func<Download, string> action) => Guard(async () =>
    {
        if (_busy || Latest is not { } d) return;
        _busy = true;
        try { await MainWindow.RunAction(d, action(d)); }
        finally
        {
            _busy = false;
            if (Latest is { } latest && _mode == Mode.Details) RenderDetails(latest, Format.StatusOf(latest));
        }
    });

    private void OnCloseRequested(object sender, RoutedEventArgs e) => Guard(RequestCloseAsync);

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closing) return;
        args.Cancel = true;
        Guard(RequestCloseAsync);
    }

    // main.cjs progress 'close' handler.
    private async Task RequestCloseAsync()
    {
        if (_closing || _prompting) return;
        var current = Latest;
        if (ProgressPolicy.ShouldCancelReviewOnClose(current))
        {
            _closing = true;
            try
            {
                await App.Current.Sidecar.CallAsync("action", new { id = _id, action = "remove" });
                CloseNow();
            }
            catch (Exception e)
            {
                _closing = false;
                await App.Current.ShowDialogAsync("Could not close confirmation",
                    "Awesome Downloader could not cancel this pending download.\n\n" + e.Message, "Close", owner: this);
            }
            return;
        }
        if (!ProgressPolicy.NeedsCloseChoice(current)) { CloseNow(); return; }
        _prompting = true;
        try
        {
            // Minimize is the primary (default) button and the Escape result, matching defaultId/cancelId 0.
            var choice = await App.Current.ShowDialogAsync("Close download window",
                "What would you like to do?\n\nMinimize keeps the download running. Cancel download stops it and closes this window.",
                "", "Minimize", "Cancel download", this);
            // None also means the owner closed before or while the dialog showed: do nothing then.
            if (_closed || _closing) return;
            if (choice != ContentDialogResult.Secondary)
            {
                (AppWindow.Presenter as OverlappedPresenter)?.Minimize();
                return;
            }
            var latest = Latest;
            _closing = true;
            if (ProgressPolicy.NeedsCloseChoice(latest))
                await App.Current.Sidecar.CallAsync("action", new { id = _id, action = latest!.NeedsReview ? "remove" : "cancel" });
            CloseNow();
        }
        catch (Exception e)
        {
            _closing = false;
            if (!_closed) await App.Current.ShowDialogAsync("Could not close download",
                "Awesome Downloader could not cancel this download.\n\n" + e.Message, "Close", owner: this);
        }
        finally { _prompting = false; }
    }

    private void Notify(string message, bool error = false)
    {
        Toast.Message = message;
        Toast.Severity = error ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
        Toast.IsOpen = true;
        _toastTimer.Interval = TimeSpan.FromSeconds(error ? 14 : 7);
        _toastTimer.Start();
    }

    // An exception escaping async void would end the process.
    private async void Guard(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e)
        {
            if (!_closed) Notify(e.Message, true);
        }
    }
}
