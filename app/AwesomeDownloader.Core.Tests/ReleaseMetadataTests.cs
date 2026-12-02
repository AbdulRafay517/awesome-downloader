using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AwesomeDownloader.Core.Tests;

// scripts/release-metadata.ps1 writes electron-updater's latest.yml and SHA256SUMS.txt for the installer.
public sealed class ReleaseMetadataTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "package.json"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("package.json not found above test assembly");
        }
    }

    [Fact]
    public async Task MetadataMatchesLatestYmlAndSha256SumsFormats()
    {
        var dir = Directory.CreateTempSubdirectory("awesome-release-metadata-").FullName;
        try
        {
            byte[] bytes = [1, 2, 3];
            var exe = Path.Combine(dir, "Awesome-Downloader-Setup.exe");
            await File.WriteAllBytesAsync(exe, bytes, Ct);
            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(RepoRoot, "scripts", "release-metadata.ps1"), "-Setup", exe, "-Version", "9.9.9" })
                info.ArgumentList.Add(arg);
            using (var process = Process.Start(info)!)
            {
                var stderr = await process.StandardError.ReadToEndAsync(Ct);
                await process.WaitForExitAsync(Ct);
                Assert.True(process.ExitCode == 0, stderr);
            }

            var sha512 = Convert.ToBase64String(SHA512.HashData(bytes));
            var latestBytes = await File.ReadAllBytesAsync(Path.Combine(dir, "latest.yml"), Ct);
            Assert.False(latestBytes is [0xEF, 0xBB, 0xBF, ..], "no UTF-8 BOM");
            var latest = System.Text.Encoding.UTF8.GetString(latestBytes);
            Assert.DoesNotContain("\r", latest);
            Assert.Matches(new Regex("^version: 9\\.9\\.9$", RegexOptions.Multiline), latest);
            Assert.Matches(new Regex("^path: Awesome-Downloader-Setup\\.exe$", RegexOptions.Multiline), latest);
            Assert.Matches(new Regex("^files:\n  - url: Awesome-Downloader-Setup\\.exe\n    sha512: (\\S+)\n    size: 3$", RegexOptions.Multiline), latest);
            Assert.Equal(sha512, Regex.Match(latest, "^ {4}sha512: (\\S+)$", RegexOptions.Multiline).Groups[1].Value);
            Assert.Equal(sha512, Regex.Match(latest, "^sha512: (\\S+)$", RegexOptions.Multiline).Groups[1].Value);
            var releaseDate = Regex.Match(latest, "^releaseDate: '([^']+)'$", RegexOptions.Multiline).Groups[1].Value;
            var parsed = DateTime.ParseExact(releaseDate, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            Assert.True(Math.Abs((DateTime.UtcNow - parsed).TotalMinutes) < 5, releaseDate);

            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Assert.Equal($"{sha256}  Awesome-Downloader-Setup.exe\n", await File.ReadAllTextAsync(Path.Combine(dir, "SHA256SUMS.txt"), Ct));
        }
        finally { Directory.Delete(dir, true); }
    }
}
