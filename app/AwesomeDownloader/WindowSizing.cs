using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace AwesomeDownloader;

public static class WindowSizing
{
    public static void Apply(Window w, int widthDip, int heightDip, int minWidthDip, int minHeightDip)
    {
        var scale = GetDpiForWindow(WindowNative.GetWindowHandle(w)) / 96.0;
        int Px(int dip) => (int)Math.Round(dip * scale);
        // Minimum first: shrinking below the old minimum would otherwise be clamped.
        if (w.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Px(minWidthDip);
            presenter.PreferredMinimumHeight = Px(minHeightDip);
        }
        w.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(Px(widthDip), Px(heightDip)));
    }

    public static (double Width, double Height) SizeDip(Window w)
    {
        var scale = GetDpiForWindow(WindowNative.GetWindowHandle(w)) / 96.0;
        return (w.AppWindow.Size.Width / scale, w.AppWindow.Size.Height / scale);
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
