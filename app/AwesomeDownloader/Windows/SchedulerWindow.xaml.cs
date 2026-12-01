using System.Globalization;
using AwesomeDownloader.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AwesomeDownloader;

public sealed record ScheduledRow(string Filename, string At);

// main.cjs openSchedulerWindow + renderer renderScheduler / #scheduler-dialog.
public sealed partial class SchedulerWindow : Window
{
    private bool _closed;
    private List<ScheduledRow> _rows = [];

    public SchedulerWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(AppPaths.IconPath);
        WindowChrome.Apply(this);
        WindowSizing.Apply(this, 550, 430, 500, 360);
        App.Current.SnapshotChanged += OnSnapshot;
        Closed += (_, _) =>
        {
            _closed = true;
            App.Current.SnapshotChanged -= OnSnapshot;
        };
        Render();
    }

    private void OnSnapshot(object? sender, Snapshot snapshot) => Render();

    private void Render()
    {
        var all = App.Current.Snapshot?.Downloads ?? [];
        var rows = all.Where(d => Format.StatusOf(d) == "scheduled").OrderBy(d => d.ScheduledAt ?? DateTimeOffset.MinValue)
            .Select(d => new ScheduledRow(d.Filename ?? "", d.ScheduledAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "")).ToList();
        // Rebuilding the list only on change keeps its scroll position across progress snapshots.
        if (!rows.SequenceEqual(_rows))
        {
            _rows = rows;
            Scheduled.ItemsSource = rows;
        }
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StartQueue.IsEnabled = all.Any(Format.CanResume);
        StopQueue.IsEnabled = all.Any(Format.CanPause);
    }

    // renderer #schedule-new: an hour from now (the Add window keeps the minute); main.cjs openAddWindow closes this window.
    private void OnNew(object sender, RoutedEventArgs e) => App.Current.OpenAdd(scheduled: DateTime.Now.AddHours(1));

    private void OnStart(object sender, RoutedEventArgs e) => Guard(() => MainWindow.BulkAction("resume"));
    private void OnStop(object sender, RoutedEventArgs e) => Guard(() => MainWindow.BulkAction("pause"));
    private void OnClose(object sender, RoutedEventArgs e) => Close();

    // An exception escaping async void would end the process.
    private async void Guard(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e)
        {
            if (_closed) return;
            Toast.Message = e.Message;
            Toast.Severity = InfoBarSeverity.Error;
            Toast.IsOpen = true;
        }
    }
}
