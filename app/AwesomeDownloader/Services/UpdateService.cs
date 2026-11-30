using System.Diagnostics;
using AwesomeDownloader.Core;
using Microsoft.UI.Xaml.Controls;

namespace AwesomeDownloader;

// updater.cjs createUpdateController over Core's UpdateChecker. UI thread only. Prompts use the main window (getWindow).
public sealed class UpdateService(bool packaged, string version)
{
    private static readonly string DownloadDirectory = Path.Combine(Path.GetTempPath(), "AwesomeDownloaderUpdate");
    private readonly UpdateChecker _checker = new(new HttpClient(), version);
    private bool _checking, _promptOpen;
    private AvailableUpdate? _available;

    public async Task CheckAsync(bool manual)
    {
        if (!packaged)
        {
            if (manual) await Dialog("Updates are unavailable in development", "Update checks run in installed builds.");
            return;
        }
        if (_available is { } cached)
        {
            if (manual) await PromptAsync(cached);
            return;
        }
        if (_checking) return;
        _checking = true;
        UpdateResult result;
        try { result = await _checker.CheckAsync(CancellationToken.None); }
        finally { _checking = false; }
        switch (result)
        {
            case UpdateResult.Available { Update: var update }:
                _available = update;
                if (manual) await PromptAsync(update);
                else Notifications.Show("Awesome Downloader update available", $"Version {update.Version} is ready to download.", () => Fire(() => PromptAsync(update)));
                break;
            case UpdateResult.UpToDate when manual:
                await Dialog("No updates available", "Awesome Downloader is up to date.", $"You are using version {version}.");
                break;
            case UpdateResult.Failed { FriendlyMessage: var message } when manual:
                await ShowErrorAsync(message);
                break;
        }
    }

    private async Task PromptAsync(AvailableUpdate update)
    {
        if (_promptOpen) return;
        _promptOpen = true;
        try
        {
            var choice = await App.Current.ShowDialogAsync("Update available", $"Awesome Downloader {update.Version} is available.\n\nDownload it now? You can continue using the app while it downloads.",
                "Later", "Download update");
            if (choice != ContentDialogResult.Primary) return;
            string setup;
            try { setup = await _checker.DownloadAsync(update, DownloadDirectory, null, CancellationToken.None); }
            catch (Exception e)
            {
                // No caller token: any cancellation is the HttpClient timeout, which FriendlyError reports as a network failure.
                await ShowErrorAsync(e is InvalidDataException ? e.Message : UpdateChecker.FriendlyError(e));
                return;
            }
            await ReadyAsync(update, setup);
        }
        finally { _promptOpen = false; }
    }

    private static async Task ReadyAsync(AvailableUpdate update, string setup)
    {
        var active = App.Current.Snapshot?.Downloads.Count(d => d.Status is "connecting" or "downloading" or "assembling") ?? 0;
        var choice = await App.Current.ShowDialogAsync("Update ready", $"Awesome Downloader {update.Version} is ready to install.\n\n{UpdateChecker.ReadyDetail(active)}",
            "Later", "Restart and install", defaultButton: active > 0 ? ContentDialogButton.Close : ContentDialogButton.Primary);
        if (choice == ContentDialogResult.Primary) await App.Current.QuitAsync(setup);
    }

    private static Task ShowErrorAsync(string detail)
        => Dialog("Could not check for updates", "Awesome Downloader could not check for updates.", detail);

    // Electron message boxes carry title, message and detail; a ContentDialog has a title and one body.
    private static Task Dialog(string title, string message, string? detail = null)
        => App.Current.ShowDialogAsync(title, detail is null ? message : $"{message}\n\n{detail}", "Close");

    // Notification clicks have no caller to report to; an exception escaping async void would end the process.
    private static async void Fire(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) { Trace.TraceError("Update prompt failed: " + e); }
    }
}
