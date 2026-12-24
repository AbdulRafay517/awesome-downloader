using System.Text.Json;
using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class TorrentOptionsTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void DefaultsMatchTheSpec()
    {
        var o = new TorrentOptions();
        Assert.Equal((3, 0, 0, 1.0, 0), (o.MaxActive, o.DownloadLimitKbps, o.UploadLimitKbps, o.StopRatio, o.StopMinutes));
        Assert.InRange(o.Port, 49152, 65535);
        Assert.True(o.PortForwarding && o.Dht && o.PeerExchange && o.LocalDiscovery && o.HandleLinks && o.OpenDownloadedTorrents);
        Assert.Equal(("prefer", ""), (o.Encryption, o.BlocklistPath));
    }

    [Fact]
    public void PatchChangesOnlyNamedKeys()
    {
        // Every value differs from its default, so a property missing from Clone shows up.
        var current = new TorrentOptions
        {
            MaxActive = 5, DownloadLimitKbps = 10, UploadLimitKbps = 20, StopRatio = 2.5, StopMinutes = 30, Port = 50000,
            PortForwarding = false, Dht = false, PeerExchange = false, LocalDiscovery = false, Encryption = "require",
            BlocklistPath = @"C:\gone.txt", HandleLinks = false, OpenDownloadedTorrents = false
        };
        var expected = JsonSerializer.SerializeToNode(current)!;
        expected["UploadLimitKbps"] = 50;

        var next = TorrentOptions.Validate(current, Json("""{"uploadLimitKbps":50}"""));

        Assert.Equal(expected.ToJsonString(), JsonSerializer.Serialize(next));
        Assert.Equal(20, current.UploadLimitKbps);
    }

    [Fact]
    public void PatchSetsEveryKey()
    {
        var file = Path.GetFullPath(Path.GetTempFileName());
        try
        {
            var patch = JsonSerializer.SerializeToElement(new
            {
                maxActive = 16, downloadLimitKbps = 1048576, uploadLimitKbps = 1, stopRatio = 0.5, stopMinutes = 525600, port = 1024,
                portForwarding = false, dht = false, peerExchange = false, localDiscovery = false, encryption = "disable",
                blocklistPath = file, handleLinks = false, openDownloadedTorrents = false
            });
            var next = TorrentOptions.Validate(new TorrentOptions(), patch);
            Assert.Equal(patch.GetRawText(), JsonSerializer.Serialize(next, JsonSerializerOptions.Web));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("""{"maxActive":0}""", "Invalid maxActive.")]
    [InlineData("""{"maxActive":17}""", "Invalid maxActive.")]
    [InlineData("""{"uploadLimitKbps":-1}""", "Invalid uploadLimitKbps.")]
    [InlineData("""{"downloadLimitKbps":1048577}""", "Invalid downloadLimitKbps.")]
    [InlineData("""{"stopRatio":-0.1}""", "Invalid stopRatio.")]
    [InlineData("""{"stopRatio":100.1}""", "Invalid stopRatio.")]
    [InlineData("""{"stopMinutes":525601}""", "Invalid stopMinutes.")]
    [InlineData("""{"port":1023}""", "Invalid port.")]
    [InlineData("""{"port":65536}""", "Invalid port.")]
    [InlineData("""{"encryption":"always"}""", "Invalid encryption.")]
    [InlineData("""{"dht":"yes"}""", "Invalid dht.")]
    [InlineData("""{"maxActive":2.5}""", "Invalid maxActive.")]
    [InlineData("""{"maxActive":"2.5"}""", "Invalid maxActive.")]
    [InlineData("""{"maxActive":"three"}""", "Invalid maxActive.")]
    [InlineData("""{"maxActive":""}""", "Invalid maxActive.")]
    [InlineData("""{"maxActive":[3]}""", "Invalid maxActive.")]
    [InlineData("""{"port":null}""", "Invalid port.")]
    [InlineData("3", "Invalid settings.")]
    [InlineData("null", "Invalid settings.")]
    [InlineData("\"maxActive\"", "Invalid settings.")]
    [InlineData("""{"blocklistPath":"relative.txt"}""", "Choose an existing blocklist file.")]
    public void InvalidPatchesThrow(string patch, string message) =>
        Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => TorrentOptions.Validate(new TorrentOptions(), Json(patch))).Message);

    // As in EngineSettings, which follows JavaScript.
    [Fact]
    public void NumbersAreCoercedAndAnArrayChangesNothing()
    {
        var current = new TorrentOptions { MaxActive = 7 };
        var next = TorrentOptions.Validate(current, Json("""{"maxActive":" 4 ","uploadLimitKbps":"1e2","downloadLimitKbps":true,"stopRatio":"0.25","stopMinutes":""}"""));
        Assert.Equal((4, 100, 1, 0.25, 0), (next.MaxActive, next.UploadLimitKbps, next.DownloadLimitKbps, next.StopRatio, next.StopMinutes));
        Assert.Equal(JsonSerializer.Serialize(current), JsonSerializer.Serialize(TorrentOptions.Validate(current, Json("""[{"maxActive":2}]"""))));
    }

    [Fact]
    public void MissingBlocklistFileThrowsAndEmptyClears()
    {
        var current = new TorrentOptions();
        current.BlocklistPath = @"C:\old.txt";
        var missing = JsonSerializer.SerializeToElement(new { blocklistPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".txt") });
        Assert.Equal("Choose an existing blocklist file.", Assert.Throws<InvalidOperationException>(() => TorrentOptions.Validate(current, missing)).Message);
        Assert.Equal("", TorrentOptions.Validate(current, Json("""{"blocklistPath":""}""")).BlocklistPath);
    }
}
