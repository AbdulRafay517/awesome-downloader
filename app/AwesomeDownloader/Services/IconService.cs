using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace AwesomeDownloader;

// Shell icons for file types (file-icons.cjs) and browser executables (main.cjs app.getFileIcon). Call from the UI thread.
// System.Drawing.Common comes in through H.NotifyIcon.WinUI; no package of its own.
public static class IconService
{
    private const uint ShgfiIcon = 0x100, ShgfiLargeIcon = 0x0, ShgfiSmallIcon = 0x1, ShgfiUseFileAttributes = 0x10;
    private const uint FileAttributeNormal = 0x80;

    // ponytail: unbounded, one entry per extension or browser; a handful per session.
    private static readonly Dictionary<string, Task<ImageSource?>> Cache = new(StringComparer.OrdinalIgnoreCase);

    // No probe file: SHGFI_USEFILEATTRIBUTES resolves the association from the name alone.
    public static Task<ImageSource?> ForExtensionAsync(string extension)
        => Get("ext|" + extension, "file" + extension, ShgfiIcon | ShgfiSmallIcon | ShgfiUseFileAttributes);

    public static Task<ImageSource?> ForFileAsync(string exePath) => Get("file|" + exePath, exePath, ShgfiIcon | ShgfiLargeIcon);

    private static Task<ImageSource?> Get(string key, string path, uint flags)
    {
        if (!Cache.TryGetValue(key, out var task)) Cache[key] = task = LoadAsync(path, flags);
        return task;
    }

    // Never throws: a missing icon falls back to the monogram or the generic file glyph.
    private static async Task<ImageSource?> LoadAsync(string path, uint flags)
    {
        try
        {
            // Thread-pool threads are MTA, which satisfies SHGetFileInfo's COM requirement.
            var png = await Task.Run(() => Png(path, flags));
            if (png is null) return null;
            var image = new BitmapImage();
            using var stream = new MemoryStream(png).AsRandomAccessStream();
            await image.SetSourceAsync(stream);
            return image;
        }
        catch (Exception e)
        {
            Trace.TraceWarning($"Icon for {path} unavailable: {e.Message}");
            return null;
        }
    }

    private static byte[]? Png(string path, uint flags)
    {
        var info = new ShFileInfo();
        if (SHGetFileInfo(path, FileAttributeNormal, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), flags) == IntPtr.Zero || info.hIcon == IntPtr.Zero)
            return null;
        try
        {
            using var icon = System.Drawing.Icon.FromHandle(info.hIcon);
            using var bitmap = icon.ToBitmap();
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
        finally { DestroyIcon(info.hIcon); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint fileAttributes, ref ShFileInfo info, uint size, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
