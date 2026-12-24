using System.Text.Json;
using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader.Core.Tests;

public class TorrentSettingsPatchTests
{
    private static JsonElement Sent(TorrentSettingsPatch patch) => JsonSerializer.SerializeToElement(patch, JsonSerializerOptions.Web);

    [Fact]
    public void SendsEveryKeyTheBackendKnows()
    {
        var file = Path.GetFullPath(Path.GetTempFileName());
        try
        {
            // Every value differs from its default, so a missing or misspelt key shows up.
            var sent = Sent(new TorrentSettingsPatch
            {
                MaxActive = 5, DownloadLimitKbps = 10, UploadLimitKbps = 20, StopRatio = 1.5, StopMinutes = 30, Port = 2000,
                PortForwarding = false, Dht = false, PeerExchange = false, LocalDiscovery = false, Encryption = "require",
                BlocklistPath = file, HandleLinks = false, OpenDownloadedTorrents = false,
            });
            var saved = TorrentOptions.Validate(new TorrentOptions(), sent);
            Assert.Equal(sent.GetRawText(), JsonSerializer.Serialize(saved, JsonSerializerOptions.Web));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void EmptyNumbersAreSentAsZero()
    {
        var sent = Sent(new TorrentSettingsPatch
        {
            MaxActive = double.NaN, DownloadLimitKbps = double.NaN, UploadLimitKbps = double.NaN, StopRatio = double.NaN, StopMinutes = double.NaN,
            Port = double.NaN, Encryption = "prefer", BlocklistPath = "",
        });
        foreach (var key in new[] { "maxActive", "downloadLimitKbps", "uploadLimitKbps", "stopRatio", "stopMinutes", "port" })
            Assert.Equal(0, sent.GetProperty(key).GetDouble());
        Assert.Equal("Invalid maxActive.", Assert.Throws<InvalidOperationException>(() => TorrentOptions.Validate(new TorrentOptions(), sent)).Message);
    }

    [Theory]
    [InlineData("prefer", 0)]
    [InlineData("require", 1)]
    [InlineData("disable", 2)]
    public void EncryptionMapsToTheDropDownOrder(string encryption, int index)
    {
        Assert.Equal(index, TorrentSettingsPatch.EncryptionIndex(encryption));
        Assert.Equal(encryption, TorrentSettingsPatch.EncryptionAt(index));
    }

    [Fact]
    public void AnUnknownEncryptionBecomesTheDefault()
    {
        Assert.Equal("prefer", TorrentSettingsPatch.EncryptionAt(TorrentSettingsPatch.EncryptionIndex("newer")));
        Assert.Equal("prefer", TorrentSettingsPatch.EncryptionAt(-1));
    }
}
