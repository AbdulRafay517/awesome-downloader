using System.Diagnostics;
using System.Collections.Concurrent;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace AwesomeDownloader;

public static class Notifications
{
    private static readonly ConcurrentDictionary<string, Action> ClickHandlers = new();
    private static DispatcherQueue? _ui;

    public static void Register(DispatcherQueue ui, string iconPath)
    {
        // The handler must be attached before Register, or clicks launch a new process.
        AppNotificationManager.Default.NotificationInvoked += (_, args) =>
        {
            if (args.Arguments.TryGetValue("id", out var id) && ClickHandlers.TryRemove(id, out var onClick))
                ui.TryEnqueue(() => onClick());
        };
        AppNotificationManager.Default.Register("Awesome Downloader", new Uri(iconPath));
        // Only a successful Register enables Show and Unregister; otherwise both stay no-ops.
        _ui = ui;
    }

    public static void Unregister()
    {
        if (_ui is not null) AppNotificationManager.Default.Unregister();
    }

    public static void Show(string title, string body, Action? onClick = null)
    {
        if (_ui is null) return;
        var id = Guid.NewGuid().ToString("N");
        // A failed toast must never crash the app or skip what the caller does next (e.g. Reveal on completion).
        try
        {
            // ponytail: handlers of never-clicked notifications stay in memory; a handful per session.
            if (onClick is not null) ClickHandlers[id] = onClick;
            AppNotificationManager.Default.Show(new AppNotificationBuilder().AddArgument("id", id).AddText(title).AddText(body).BuildNotification());
        }
        catch (Exception e)
        {
            ClickHandlers.TryRemove(id, out _);
            Trace.TraceError("Notification failed: " + e);
        }
    }
}
