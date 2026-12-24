using AwesomeDownloader.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace AwesomeDownloader;

// main.cjs openAddWindow + renderer openAdd / #add-form.
public sealed partial class AddWindow : Window
{
    private bool _closed;

    public AddWindow(bool paste, DateTime? scheduled)
    {
        InitializeComponent();
        AppWindow.SetIcon(AppPaths.IconPath);
        WindowChrome.Apply(this);
        WindowSizing.Apply(this, 620, 430, 600, 390);
        Closed += (_, _) => _closed = true;
        SaveTo.Text = App.Current.Snapshot?.Settings.DefaultDirectory ?? "";
        Category.SelectedIndex = 0; // Set here, not in XAML: the handler needs every named field connected.
        if (scheduled is { } at)
        {
            ScheduleDate.Date = at.Date;
            ScheduleTime.SelectedTime = new TimeSpan(at.Hour, at.Minute, 0);
        }
        if (paste) Guard(async () => Urls.Text = await ReadClipboardAsync());
        Urls.Loaded += (_, _) => Urls.Focus(FocusState.Programmatic);
    }

    // Electron clipboard.readText() returns "" when the clipboard holds no text.
    private static async Task<string> ReadClipboardAsync()
    {
        var content = Clipboard.GetContent();
        return content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : "";
    }

    private string? SelectedCategory => Category.SelectedIndex > 0 ? (string)Category.SelectedItem : null;

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DownloadForm.CategoryFolder(SelectedCategory) is { } folder) SaveTo.Text = folder;
        RememberCategory.IsEnabled = SelectedCategory is not null;
        if (!RememberCategory.IsEnabled) RememberCategory.IsChecked = false;
    }

    private void OnBrowse(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        if (await DownloadForm.PickFolderAsync(this) is { } path) SaveTo.Text = path;
    });

    private void OnPaste(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        Urls.Text = await ReadClipboardAsync();
        Urls.Focus(FocusState.Programmatic);
    });

    private void OnOpenTorrent(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        var picker = new FileOpenPicker(AppWindow.Id);
        picker.FileTypeFilter.Add(".torrent");
        if (await picker.PickSingleFileAsync() is not { } file) return;
        App.Current.OpenAddTorrent(file.Path);
        Close();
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
        Error.Visibility = Visibility.Collapsed;
        var filename = Filename.Text.Trim();
        var addresses = AddForm.Urls(Urls.Text, filename);
        var urls = addresses.Where(a => !AddForm.IsMagnet(a)).ToList();
        if (urls.Count > 0) await AddAsync(urls, filename, queueOnly);
        foreach (var magnet in addresses.Where(AddForm.IsMagnet)) App.Current.OpenAddTorrent(magnet);
        Close();
    }

    private async Task AddAsync(List<string> urls, string filename, bool queueOnly)
    {
        var scheduledAt = AddForm.ScheduledAt(ScheduleDate.Date?.DateTime, ScheduleTime.SelectedTime, DateTimeOffset.Now);
        Start.IsEnabled = Later.IsEnabled = false;
        try
        {
            var directory = SaveTo.Text;
            var category = SelectedCategory;
            await DownloadForm.RememberFolderAsync(RememberCategory.IsChecked == true, category, directory);
            var data = DownloadForm.Payload(filename, directory, category, Description.Text.Trim(), queueOnly);
            data["urls"] = urls;
            if (scheduledAt is not null) data["scheduledAt"] = scheduledAt;
            var ids = await App.Current.Backend.CallAsync<string[]>("add", data);
            // A single download that starts now continues in its progress window.
            if (!queueOnly && scheduledAt is null && ids.Length == 1) await App.Current.OpenProgressAsync(ids[0]);
        }
        finally { Start.IsEnabled = Later.IsEnabled = true; }
    }

    // renderer #add-error; an exception escaping async void would end the process.
    private async void Guard(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e)
        {
            if (_closed) return;
            Error.Text = e.Message;
            Error.Visibility = Visibility.Visible;
        }
    }
}
