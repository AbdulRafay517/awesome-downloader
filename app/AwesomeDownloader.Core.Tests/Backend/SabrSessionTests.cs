using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeDownloader.Core.Backend;
using Google.Protobuf;
using VideoStreaming;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class SabrSessionTests
{
    internal const string StreamUrl = "https://r1.googlevideo.com/videoplayback?id=asset&sabr=1";

    internal static JsonObject Payload() => new()
    {
        ["videoId"] = "wLdZWyLOJCI",
        ["serverAbrStreamingUrl"] = StreamUrl,
        ["videoPlaybackUstreamerConfig"] = "AQID",
        ["clientInfo"] = new JsonObject { ["clientName"] = 1, ["clientVersion"] = "" },
        ["videoItag"] = 137,
        ["audioItag"] = 140,
        ["formats"] = new JsonArray(
            new JsonObject
            {
                ["itag"] = 137, ["mimeType"] = "video/mp4; codecs=\"avc1\"", ["height"] = 1080, ["width"] = 1920, ["fps"] = 30,
                ["qualityLabel"] = "1080p", ["bitrate"] = 3000000, ["lastModified"] = "1", ["approxDurationMs"] = "10000",
            },
            new JsonObject
            {
                ["itag"] = 140, ["mimeType"] = "audio/mp4; codecs=\"mp4a.40.2\"", ["audioQuality"] = "AUDIO_QUALITY_MEDIUM", ["bitrate"] = 128000,
                ["audioChannels"] = 2, ["lastModified"] = "1", ["approxDurationMs"] = "10000",
            }),
    };

    private static SabrSession? Parse(JsonNode payload) => SabrSession.Parse(JsonSerializer.SerializeToElement(payload));

    [Fact]
    public void CapturedRequestSuppliesClientIdentityAndPoToken()
    {
        var seed = new VideoPlaybackAbrRequest
        {
            StreamerContext = new()
            {
                ClientInfo = new() { ClientName = 1, ClientVersion = "2.20261022.00.00" },
                PoToken = ByteString.CopyFrom(7, 8, 9),
            },
        };
        var payload = Payload();
        payload["requestBody"] = Convert.ToBase64String(seed.ToByteArray());
        var session = Parse(payload)!;
        Assert.Equal("2.20261022.00.00", session.Client.ClientVersion);
        Assert.Equal(1, session.Client.ClientName);
        Assert.Equal([7, 8, 9], session.PoToken!.ToByteArray());
        Assert.Equal(140, session.Audio.Itag);
        Assert.Equal(137, session.Video!.Itag);
        Assert.Equal([1, 2, 3], session.UstreamerConfig.ToByteArray());
        Assert.Equal(new Uri(StreamUrl), session.StreamUrl);
        Assert.Equal(0, session.EnabledTrackTypes);
    }

    [Fact]
    public void WithoutCapturedRequestThePayloadClientIsUsed()
    {
        var payload = Payload();
        payload["clientInfo"] = new JsonObject { ["clientName"] = 7, ["clientVersion"] = "1.2" };
        var session = Parse(payload)!;
        Assert.Equal(7, session.Client.ClientName);
        Assert.Equal("1.2", session.Client.ClientVersion);
        Assert.Null(session.PoToken);
        payload.Remove("clientInfo");
        Assert.Equal(1, Parse(payload)!.Client.ClientName);
    }

    [Fact]
    public void OneDefaultAudioVariantAndOneVideoSurvive()
    {
        JsonObject Audio(string trackId, bool isDefault, string length = "100") => new()
        {
            ["itag"] = 140, ["mimeType"] = "audio/mp4", ["audioQuality"] = "AUDIO_QUALITY_MEDIUM", ["contentLength"] = length, ["lastModified"] = "1",
            ["audioTrack"] = new JsonObject { ["id"] = trackId, ["audioIsDefault"] = isDefault },
        };
        var drcByXtags = Convert.ToBase64String(new Misc.FormatXTags { Xtags = { new Misc.KeyValuePair { Key = "drc", Value = "1" } } }.ToByteArray())
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var drcFlag = Audio("default", true, "999");
        drcFlag["isDrc"] = true;
        var drcTag = Audio("default", true, "999");
        drcTag["xtags"] = drcByXtags;
        var payload = Payload();
        payload["formats"] = new JsonArray(
            Audio("dubbed", false, "999"), drcFlag, drcTag, Audio("default", true),
            new JsonObject { ["itag"] = 137, ["mimeType"] = "video/mp4", ["qualityLabel"] = "1080p", ["contentLength"] = "900", ["lastModified"] = "1" });
        var session = Parse(payload)!;
        Assert.Equal("default", session.Audio.AudioTrackId);
        Assert.False(session.Audio.IsDrc);
        Assert.Null(session.Audio.Xtags);
        Assert.Equal(1000, session.Audio.ContentLength + session.Video!.ContentLength);
        Assert.Equal("140:", session.Audio.Key);
        Assert.Equal(1UL, session.Audio.FormatId.LastModified);
        Assert.False(session.Audio.FormatId.HasXtags);
    }

    [Fact]
    public void XtagsCarryIntoTheFormatId()
    {
        var payload = Payload();
        var tags = Convert.ToBase64String(new Misc.FormatXTags { Xtags = { new Misc.KeyValuePair { Key = "lang", Value = "en" } } }.ToByteArray());
        payload["formats"]![1]!["xtags"] = Uri.EscapeDataString(tags);
        var audio = Parse(payload)!.Audio;
        Assert.Equal(tags, audio.Xtags);
        Assert.Equal(tags, audio.FormatId.Xtags);
        Assert.Equal("140:" + tags, audio.Key);
    }

    [Fact]
    public void AudioOnlySessionsSelectNoVideo()
    {
        var payload = Payload();
        payload.Remove("videoItag");
        var session = Parse(payload)!;
        Assert.Null(session.Video);
        Assert.Equal(1, session.EnabledTrackTypes);
    }

    [Fact]
    public void MissingStreamUrlMeansNoSession() =>
        Assert.Null(Parse(new JsonObject { ["videoId"] = "wLdZWyLOJCI", ["audioItag"] = 140 }));

    public static TheoryData<string, string?, string> InvalidCases => new()
    {
        { "videoId", "\"short\"", "Invalid YouTube SABR session." },
        { "serverAbrStreamingUrl", "\"http://r1.googlevideo.com/videoplayback?sabr=1\"", "Invalid YouTube SABR URL." },
        { "serverAbrStreamingUrl", "\"https://evil.com/videoplayback?sabr=1\"", "Invalid YouTube SABR URL." },
        { "serverAbrStreamingUrl", "\"https://googlevideo.com.evil.com/videoplayback?sabr=1\"", "Invalid YouTube SABR URL." },
        { "serverAbrStreamingUrl", "\"https://r1.googlevideo.com/other?sabr=1\"", "Invalid YouTube SABR URL." },
        { "serverAbrStreamingUrl", "\"https://r1.googlevideo.com/videoplayback?sabr=0\"", "Invalid YouTube SABR URL." },
        { "serverAbrStreamingUrl", "\"https://u:p@r1.googlevideo.com/videoplayback?sabr=1\"", "Invalid YouTube SABR URL." },
        { "serverAbrStreamingUrl", "\"not a url\"", "Invalid YouTube SABR URL." },
        { "videoPlaybackUstreamerConfig", "\"\"", "Missing YouTube streaming configuration." },
        { "videoPlaybackUstreamerConfig", null, "Missing YouTube streaming configuration." },
        { "videoPlaybackUstreamerConfig", "\"" + new string('A', 131073) + "\"", "Missing YouTube streaming configuration." },
        { "formats", "[]", "Missing YouTube SABR formats." },
        { "formats", null, "Missing YouTube SABR formats." },
        { "audioItag", "251", "The selected YouTube audio track is unavailable." },
        { "videoItag", "299", "The selected YouTube video track is unavailable." },
        { "requestBody", "\"!!!\"", "Invalid YouTube SABR request context." },
        { "requestBody", "\"\"", "Invalid YouTube SABR request context." },
        { "requestBody", "\"/w==\"", "The captured YouTube SABR request context is unreadable." },
    };

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public void InvalidSessionsExplainWhy(string key, string? json, string message)
    {
        var payload = Payload();
        if (json is null) payload.Remove(key);
        else payload[key] = JsonNode.Parse(json);
        Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => Parse(payload)).Message);
    }

    [Fact]
    public void TooManyFormatsAreRejected()
    {
        var payload = Payload();
        payload["formats"] = new JsonArray([.. Enumerable.Range(0, 151).Select(_ => (JsonNode)new JsonObject { ["itag"] = 140, ["mimeType"] = "audio/mp4" })]);
        Assert.Equal("Missing YouTube SABR formats.", Assert.Throws<InvalidOperationException>(() => Parse(payload)).Message);
    }

    [Fact]
    public void CapabilitiesDescribeSelectedTracks()
    {
        var session = Parse(Payload())!;
        var caps = SabrCapabilities.Build(session.Video, session.Audio)!;
        var video = Assert.Single(caps.VideoFormatCapabilities);
        Assert.Equal(2, video.VideoCodec);
        Assert.Equal(1080, video.MaxHeight);
        Assert.Equal(1920, video.MaxWidth);
        Assert.Equal(30, video.MaxFramerate);
        Assert.Equal(3000000, video.MaxBitrateBps);
        Assert.True(video.Efficient);
        var audio = Assert.Single(caps.AudioFormatCapabilities);
        Assert.Equal(1, audio.AudioCodec);
        Assert.Equal(0, audio.SpatialCapabilityBitmask);
        Assert.Equal(2, audio.NumChannels);
        Assert.Equal(3, caps.HdrModeBitmask);

        var unknown = session.Audio with { CodecCode = null };
        Assert.Empty(SabrCapabilities.Build(session.Video, unknown)!.AudioFormatCapabilities);
        Assert.Null(SabrCapabilities.Build(null, unknown));
        Assert.Null(SabrCapabilities.Build(null, unknown with { CodecCode = "f" }));
    }

    [Fact]
    public void HdrTransferMarksTenBit()
    {
        var payload = Payload();
        payload["formats"]![0]!["colorInfo"] = new JsonObject { ["transferCharacteristics"] = "COLOR_TRANSFER_CHARACTERISTICS_SMPTEST2084" };
        var session = Parse(payload)!;
        Assert.True(session.Video!.IsHdr);
        Assert.True(SabrCapabilities.Build(session.Video, session.Audio)!.VideoFormatCapabilities[0].Is10BitSupported);
    }
}
