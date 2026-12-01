using AwesomeDownloader.Core;
using Microsoft.UI.Xaml;

namespace AwesomeDownloader;

// main.cjs openOptionsWindow + renderer openSettings / #settings-form.
public sealed partial class OptionsWindow : Window
{
    private bool _closed;

    public OptionsWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(AppPaths.IconPath);
        WindowChrome.Apply(this);
        WindowSizing.Apply(this, 540, 650, 500, 500);
        Closed += (_, _) => _closed = true;
        if (App.Current.Snapshot?.Settings is not { } settings) return;
        StartWithWindows.IsChecked = settings.StartWithWindows;
        DefaultDirectory.Text = settings.DefaultDirectory ?? "";
        MaxConcurrent.Value = settings.MaxConcurrent is > 0 and var m ? m : 3;
        Connections.Value = settings.Connections is > 0 and var c ? c : 8;
        SpeedLimit.Value = settings.SpeedLimitKbps;
    }

    private void OnBrowse(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        if (await DownloadForm.PickFolderAsync(this) is { } path) DefaultDirectory.Text = path;
    });

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnOk(object sender, RoutedEventArgs e) => Guard(async () =>
    {
        Error.Visibility = Visibility.Collapsed;
        Ok.IsEnabled = false;
        try
        {
            // An empty field is Number('') = 0 in the renderer; the engine's range check reports it.
            static double Number(double value) => double.IsNaN(value) ? 0 : value;
            var settings = await App.Current.Sidecar.UpdateSettingsAsync(new
            {
                startWithWindows = StartWithWindows.IsChecked == true, defaultDirectory = DefaultDirectory.Text.Trim(),
                maxConcurrent = Number(MaxConcurrent.Value), connections = Number(Connections.Value), speedLimitKbps = Number(SpeedLimit.Value),
            });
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
        }
    }
}
