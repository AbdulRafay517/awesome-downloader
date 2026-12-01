using System.Runtime.InteropServices;
using AwesomeDownloader.Core;

namespace AwesomeDownloader;

public static class AppPaths
{
    private static readonly Guid DownloadsFolder = new("374DE290-123F-4565-9164-39C4925E467B");

    // Override for smoke runs so they never touch the user's real history.
    private static readonly string? DataDirOverride = Environment.GetEnvironmentVariable("AWESOME_DOWNLOADER_DATA_DIR") is { Length: > 0 } dir ? dir : null;
    public static string DataDir { get; } = DataDirOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".awesome-downloader");
    public static string IconPath { get; } = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");

    public static SidecarLaunch SidecarLaunch()
    {
        var baseDir = AppContext.BaseDirectory;
        var bundledNode = Path.Combine(baseDir, "runtime", "node.exe");
        var packaged = File.Exists(bundledNode);
        var repo = packaged ? null : RepoRoot(baseDir);
        var node = packaged ? bundledNode : Path.Combine(repo!, "build", "runtime", "node.exe");
        var host = packaged ? Path.Combine(baseDir, "app", "sidecar", "host.mjs") : Path.Combine(repo!, "sidecar", "host.mjs");
        if (!File.Exists(node)) throw new FileNotFoundException($"The Node runtime is missing: {node}");
        return new SidecarLaunch(node, host, DataDir, SHGetKnownFolderPath(DownloadsFolder, 0, IntPtr.Zero),
            Environment.ProcessPath!, packaged, Path.Combine(DataDir, "logs", "sidecar.log"), ImportLegacyHistory: DataDirOverride is null);
    }

    private static string RepoRoot(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "package.json"))) return dir.FullName;
        throw new DirectoryNotFoundException($"No package.json above {start}; cannot locate the sidecar in a development build.");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern string SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token);
}
