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
        w.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(Px(widthDip), Px(heightDip)));
        if (w.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Px(minWidthDip);
            presenter.PreferredMinimumHeight = Px(minHeightDip);
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
