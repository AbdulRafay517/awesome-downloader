using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

namespace AwesomeDownloader;

// Shared by the Add window and the review form (renderer #add-dialog serves both).
internal static class DownloadForm
{
    public static async Task<string?> PickFolderAsync(Window owner) =>
        (await new FolderPicker(owner.AppWindow.Id).PickSingleFolderAsync())?.Path;

    // renderer #download-category change: a remembered category folder replaces Save to.
    public static string? CategoryFolder(string? category) =>
        category is not null && App.Current.Snapshot?.Settings.CategoryDirectories.GetValueOrDefault(category) is { Length: > 0 } folder ? folder : null;

    public static async Task RememberFolderAsync(bool remember, string? category, string directory)
    {
        if (!remember || category is null || directory.Length == 0 || App.Current.Snapshot?.Settings is not { } settings) return;
        await App.Current.Sidecar.CallAsync("settings", new { categoryDirectories = new Dictionary<string, string>(settings.CategoryDirectories) { [category] = directory } });
    }

    // The engine rejects null directory/category, so absent fields are left out, as the renderer does.
    public static Dictionary<string, object> Payload(string filename, string directory, string? category, string description, bool queueOnly)
    {
        var data = new Dictionary<string, object> { ["description"] = description, ["queueOnly"] = queueOnly };
        if (filename.Length > 0) data["filename"] = filename;
        if (directory.Length > 0) data["directory"] = directory;
        if (category is not null) data["category"] = category;
        return data;
    }
}
