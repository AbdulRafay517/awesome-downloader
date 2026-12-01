using System.Diagnostics;

namespace AwesomeDownloader;

public static class Shell
{
    public static void Open(string path) => Start(path);

    public static void OpenWith(string path)
        => Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "OpenWith.exe"), path);

    public static void Reveal(string? path, string directory)
    {
        if (path is not null && File.Exists(path))
            Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,", path);
        else
            Start(directory);
    }

    public static void OpenUrl(string url)
    {
        // Only web links: a URL from download data must never launch a local file or protocol handler.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("Only http and https links can be opened.", nameof(url));
        Start(uri.AbsoluteUri);
    }

    private static void Start(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var _ = Process.Start(psi);
    }
}
