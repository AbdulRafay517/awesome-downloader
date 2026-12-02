using System.Runtime.InteropServices;
using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader;

public static class AppPaths
{
    private static readonly Guid DownloadsFolder = new("374DE290-123F-4565-9164-39C4925E467B");

    // Override for smoke runs so they never touch the user's real history.
    private static readonly string? DataDirOverride = Environment.GetEnvironmentVariable("AWESOME_DOWNLOADER_DATA_DIR") is { Length: > 0 } dir ? dir : null;
    public static string DataDir { get; } = DataDirOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".awesome-downloader");
    public static string IconPath { get; } = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");

    // Packaged layout: {base}/runtime/{ffmpeg,deno}.exe and {base}/app/{extension,integration,vendor}. Development builds use the repo.
    public static BackendOptions BackendOptions()
    {
        var baseDir = AppContext.BaseDirectory;
        var packaged = File.Exists(Path.Combine(baseDir, "runtime", "ffmpeg.exe"));
        var resources = packaged ? Path.Combine(baseDir, "app") : RepoRoot(baseDir);
        var runtime = packaged ? Path.Combine(baseDir, "runtime") : Path.Combine(resources, "build", "runtime");
        var tools = new ToolPaths(Path.Combine(runtime, "ffmpeg.exe"), Existing(Path.Combine(resources, "vendor", "yt-dlp.exe")), Existing(Path.Combine(runtime, "deno.exe")));
        return new BackendOptions(DataDir, SHGetKnownFolderPath(DownloadsFolder, 0, IntPtr.Zero), Environment.ProcessPath!, packaged, resources, tools,
            ImportLegacyHistory: DataDirOverride is null);
    }

    private static string? Existing(string path) => File.Exists(path) ? path : null;

    private static string RepoRoot(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "package.json"))) return dir.FullName;
        throw new DirectoryNotFoundException($"No package.json above {start}; cannot locate the app resources in a development build.");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern string SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token);
}
