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

        Assert.Equal(3, settings!.Value.GetProperty("maxConcurrent").GetInt32());
        var loaded = EngineSettings.Defaults(_dir);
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
        await HistoryStore.SaveAsync(copy, loaded, downloads);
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
        var patch = JsonDocument.Parse($"{{\"maxConcurrent\":5.0,\"hideCompletionDialog\":true,\"hideProgressDetails\":true,\"categoryDirectories\":{{\"Video\":{JsonSerializer.Serialize(_dir)}}}}}").RootElement;
        var next = EngineSettings.Validate(current, patch);
        Assert.Equal(5, next.MaxConcurrent);
        Assert.True(next.HideCompletionDialog);
        Assert.True(next.Clone().HideProgressDetails);
        Assert.Equal(_dir, next.CategoryDirectories["Video"]);
        Assert.Equal(3, current.MaxConcurrent);
        Assert.Empty(current.CategoryDirectories);
    }

    private async Task<(JsonElement? Settings, List<DownloadState> Downloads)> LoadText(string json)
    {
        var path = Path.Combine(_dir, "in.json");
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);
        return await HistoryStore.LoadAsync(path);
    }

    [Fact]
    public async Task EmptySettingsKeepConstructorDefaults()
    {
        var (settings, _) = await LoadText("{\"version\":1,\"settings\":{},\"downloads\":[]}");
        Assert.Equal(_dir, EngineSettings.Validate(EngineSettings.Defaults(_dir), settings!.Value).DefaultDirectory);
    }

    [Fact]
    public async Task NullSegmentsAndNullEntriesAreTolerated()
    {
        var (_, downloads) = await LoadText("{\"downloads\":[null,{\"id\":\"a\",\"segments\":null}]}");
        Assert.Equal("a", Assert.Single(downloads).Id);
        Assert.Empty(downloads[0].Segments);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"downloads\":[{\"downloaded\":\"x\"}]}")]
    public async Task CorruptHistoryIsWrapped(string json)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => LoadText(json));
        Assert.StartsWith("Could not load download history: ", ex.Message);
    }

    [Fact]
    public async Task UnreadablePathIsWrapped()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => HistoryStore.LoadAsync(_dir));
        Assert.StartsWith("Could not load download history: ", ex.Message);
    }

    [Fact]
    public async Task HeadersInHistoryFileNeverRoundTrip()
    {
        var (_, downloads) = await LoadText("{\"version\":1,\"settings\":{},\"downloads\":[{\"id\":\"a\",\"headers\":{\"cookie\":\"zq-secret-77\"}}]}");
        var path = Path.Combine(_dir, "out.json");
        await HistoryStore.SaveAsync(path, EngineSettings.Defaults(_dir), downloads);
        var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("zq-secret-77", text);
        Assert.DoesNotContain("headers", text);
    }

    [Fact]
    public async Task ConcurrentSavesLeaveLastRequestedStateOnDisk()
    {
        var path = Path.Combine(_dir, "race.json");
        var tasks = new List<Task>();
        for (var i = 0; i < 50; i++)
        {
            var state = new DownloadState { Id = "1", Url = "http://h/x", Downloaded = i };
            tasks.Add(HistoryStore.SaveAsync(path, EngineSettings.Defaults(_dir), [state]));
        }
        await Task.WhenAll(tasks);
        var (_, downloads) = await HistoryStore.LoadAsync(path);
        Assert.Equal(49, Assert.Single(downloads).Downloaded);
    }

    [Fact]
    public async Task SaveSurvivesBrieflyLockedTarget()
    {
        var path = Path.Combine(_dir, "locked.json");
        await HistoryStore.SaveAsync(path, EngineSettings.Defaults(_dir), [new DownloadState { Id = "1", Url = "http://h/x", Downloaded = 1 }]);
        Task save;
        // Like Defender or the indexer, a reader without delete sharing makes the replace fail for a moment.
        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            save = Task.Run(() => HistoryStore.SaveAsync(path, EngineSettings.Defaults(_dir), [new DownloadState { Id = "1", Url = "http://h/x", Downloaded = 2 }]), TestContext.Current.CancellationToken);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        await save;
        var (_, downloads) = await HistoryStore.LoadAsync(path);
        Assert.Equal(2, Assert.Single(downloads).Downloaded);
    }
}
