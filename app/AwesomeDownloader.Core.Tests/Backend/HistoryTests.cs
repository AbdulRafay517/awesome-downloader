using System.Text.Json;
using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class HistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ad-history-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task LoadsNodeWrittenHistory()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Backend", "Fixtures", "node-history.json");
        var (settings, downloads) = await HistoryStore.LoadAsync(path);

        Assert.NotNull(settings);
        Assert.Equal(3, settings.MaxConcurrent);
        Assert.Equal(4, downloads.Count);
        Assert.DoesNotContain(downloads, d => d.Status == "downloading");

        var hls = Assert.Single(downloads, d => d.Kind == "hls");
        Assert.Equal("paused", hls.Status);
        Assert.Equal(0, hls.Speed);
        Assert.Equal(12, hls.Segments.Count);
        Assert.NotNull(hls.PlaylistIdentity);
        Assert.True(hls.Segments[0].Done);
        Assert.StartsWith("http://", hls.Segments[0].Url);

        var segmented = Assert.Single(downloads, d => d.Filename == "big.bin");
        Assert.Equal(8, segmented.Segments.Count);
        Assert.All(segmented.Segments, s => Assert.True(s.Downloaded > 0));
        Assert.Equal(4194304, segmented.Total);
        Assert.Contains(downloads, d => d.Status == "complete");
        Assert.Contains(downloads, d => d.Status == "scheduled");

        hls.Extra = new() { ["futureField"] = JsonDocument.Parse("{\"a\":1}").RootElement.Clone() };
        var copy = Path.Combine(_dir, "downloads.json");
        await HistoryStore.SaveAsync(copy, settings, downloads);
        var (_, again) = await HistoryStore.LoadAsync(copy);
        Assert.Equal(1, Assert.Single(again, d => d.Kind == "hls").Extra!["futureField"].GetProperty("a").GetInt32());
        Assert.Equal(hls.PlaylistIdentity, again.Single(d => d.Kind == "hls").PlaylistIdentity);
        Assert.False(File.Exists(copy + ".tmp"));
    }

    [Fact]
    public async Task HistoryNeverContainsHeaders()
    {
        var path = Path.Combine(_dir, "downloads.json");
        var state = new DownloadState { Id = "1", Url = "http://h/x", Headers = new() { ["cookie"] = "secret" } };
        await HistoryStore.SaveAsync(path, new EngineSettings { DefaultDirectory = _dir }, [state]);
        var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("headers", text);
        Assert.Contains("\"version\": 1", text);
    }

    [Theory]
    [InlineData("{\"maxConcurrent\":0}", "Invalid maxConcurrent.")]
    [InlineData("{\"connections\":33}", "Invalid connections.")]
    [InlineData("{\"defaultDirectory\":\"rel\"}", "Choose an absolute download folder.")]
    [InlineData("{\"startWithWindows\":\"yes\"}", "Invalid startWithWindows.")]
    [InlineData("{\"speedLimitKbps\":1.5}", "Invalid speedLimitKbps.")]
    [InlineData("{\"categoryDirectories\":{\"Bogus\":\"C:\\\\x\"}}", "Invalid category folder.")]
    [InlineData("null", "Invalid settings.")]
    public void SettingsRejectInvalidChanges(string patch, string message)
    {
        var current = new EngineSettings { DefaultDirectory = _dir };
        var ex = Assert.Throws<InvalidOperationException>(() => EngineSettings.Validate(current, JsonDocument.Parse(patch).RootElement));
        Assert.Equal(message, ex.Message);
    }

    [Fact]
    public void SettingsAcceptValidChangesWithoutMutatingCurrent()
    {
        var current = new EngineSettings { DefaultDirectory = _dir };
        var patch = JsonDocument.Parse($"{{\"maxConcurrent\":5.0,\"hideCompletionDialog\":true,\"categoryDirectories\":{{\"Video\":{JsonSerializer.Serialize(_dir)}}}}}").RootElement;
        var next = EngineSettings.Validate(current, patch);
        Assert.Equal(5, next.MaxConcurrent);
        Assert.True(next.HideCompletionDialog);
        Assert.Equal(_dir, next.CategoryDirectories["Video"]);
        Assert.Equal(3, current.MaxConcurrent);
        Assert.Empty(current.CategoryDirectories);
    }
}
