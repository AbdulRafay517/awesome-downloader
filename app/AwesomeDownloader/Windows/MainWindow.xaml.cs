using AwesomeDownloader.Core;
using Microsoft.UI.Xaml;

namespace AwesomeDownloader;

// Placeholder until Task 8 builds the real downloads window.
public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        WindowSizing.Apply(this, 805, 465, 760, 450);
        App.Current.SnapshotChanged += (_, snapshot) => Show(snapshot);
        if (App.Current.Snapshot is { } current) Show(current);
    }

    private void Show(Snapshot snapshot) => CountText.Text = $"{snapshot.Downloads.Count} downloads";
}
