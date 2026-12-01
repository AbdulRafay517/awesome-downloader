using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace AwesomeDownloader;

public static class WindowChrome
{
    // Mica across the whole window, title bar included, in the system light/dark theme.
    // Windows 10 and "transparency effects off" fall back to the solid theme background on their own.
    public static TitleBar Apply(Window w)
    {
        w.SystemBackdrop = new MicaBackdrop();
        w.ExtendsContentIntoTitleBar = true;
        var bar = new TitleBar
        {
            Title = w.Title,
            IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(AppPaths.IconPath)) },
        };
        var content = (UIElement)w.Content;
        w.Content = null;
        var frame = new Grid();
        frame.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        frame.RowDefinitions.Add(new RowDefinition());
        Grid.SetRow((FrameworkElement)content, 1);
        frame.Children.Add(bar);
        frame.Children.Add(content);
        w.Content = frame;
        w.SetTitleBar(bar);
        return bar;
    }

    // ponytail: code-built brushes resolve against the theme at lookup time; a live light/dark switch
    // reaches them on their next re-render (refresh, reopen), XAML {ThemeResource} ones update at once.
    public static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
}
