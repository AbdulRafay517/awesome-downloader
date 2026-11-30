using H.NotifyIcon;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace AwesomeDownloader;

public sealed class TrayService : IDisposable
{
    private readonly TaskbarIcon _icon;

    public TrayService(string iconPath, Action showDownloads, Action quit)
    {
        var show = Command(showDownloads);
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem { Text = "Show downloads", Command = show });
        menu.Items.Add(new MenuFlyoutItem { Text = "Quit", Command = Command(quit) });
        _icon = new TaskbarIcon
        {
            ToolTipText = "Awesome Downloader",
            Icon = new System.Drawing.Icon(iconPath),
            ContextFlyout = menu,
            LeftClickCommand = show,
            DoubleClickCommand = show,
            NoLeftClickDelay = true,
        };
        // false: the default puts the whole process in Efficiency Mode, which throttles downloads.
        _icon.ForceCreate(false);
    }

    public void Dispose() => _icon.Dispose();

    private static XamlUICommand Command(Action action)
    {
        var command = new XamlUICommand();
        command.ExecuteRequested += (_, _) => action();
        return command;
    }
}
