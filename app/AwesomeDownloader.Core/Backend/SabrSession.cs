using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Google.Protobuf;
using VideoStreaming;

namespace AwesomeDownloader.Core.Backend;

// One selected SABR track; a port of googlevideo's buildSabrFormat, keeping only what the request needs.
internal sealed record SabrFormat(int Itag, ulong LastModified, string? Xtags, string MimeType, int Width, int Height, int Fps, int Bitrate,
    int AudioChannels, string? AudioTrackId, long ContentLength, long ApproxDurationMs, double? TargetDurationSec, bool IsDrc, bool IsVb, bool IsHdr, string? CodecCode)
{
    public Misc.FormatId FormatId
    {
        get
        {
            var id = new Misc.FormatId { Itag = Itag, LastModified = LastModified };
            if (Xtags is not null) id.Xtags = Xtags;
            return id;
        }
    }

    public string Key => $"{Itag}:{Xtags}";
}

// The browser-captured session (port of core/sabr.mjs normalizeSabrSession). Never persisted: it carries tokens and expires.
internal sealed partial record SabrSession(string VideoId, Uri StreamUrl, ByteString UstreamerConfig, StreamerContext.Types.ClientInfo Client,
    ByteString? PoToken, SabrFormat? Video, SabrFormat Audio)
{
    public int EnabledTrackTypes => Video is null ? 1 : 0;

    public static SabrSession? Parse(JsonElement sabr)
    {
        if (sabr.ValueKind != JsonValueKind.Object || !sabr.TryGetProperty("serverAbrStreamingUrl", out var rawUrl)) return null;
        if (Text(sabr, "videoId") is not { } videoId || !VideoIdRe().IsMatch(videoId)) throw new InvalidOperationException("Invalid YouTube SABR session.");
        var url = StreamUrlOf(rawUrl.ValueKind == JsonValueKind.String ? rawUrl.GetString() : null) ?? throw new InvalidOperationException("Invalid YouTube SABR URL.");
        if (Text(sabr, "videoPlaybackUstreamerConfig") is not { Length: > 0 and <= 131072 } configText || Base64Url(configText) is not { Length: > 0 } config)
            throw new InvalidOperationException("Missing YouTube streaming configuration.");
        if (!sabr.TryGetProperty("formats", out var rawFormats) || rawFormats.ValueKind != JsonValueKind.Array || rawFormats.GetArrayLength() is 0 or > 150)
            throw new InvalidOperationException("Missing YouTube SABR formats.");
        var formats = rawFormats.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object).Select(f => (Raw: f, Format: Build(f))).ToList();

        var audioItag = Int(sabr, "audioItag");
        // An itag is shared by dubbed languages, DRC and voice-boost variants: keep exactly the default audio.
        var candidates = formats.Where(f => f.Format.Itag == audioItag && f.Format.MimeType.StartsWith("audio/mp4", StringComparison.OrdinalIgnoreCase)
            && !f.Format.IsDrc && !f.Format.IsVb).ToList();
        var audio = (candidates.FirstOrDefault(f => f.Raw.TryGetProperty("audioTrack", out var t) && t.ValueKind == JsonValueKind.Object
                && t.TryGetProperty("audioIsDefault", out var d) && d.ValueKind == JsonValueKind.True)
            .Format ?? candidates.FirstOrDefault(f => !f.Raw.TryGetProperty("audioTrack", out var t) || t.ValueKind != JsonValueKind.Object).Format
            ?? candidates.FirstOrDefault().Format) ?? throw new InvalidOperationException("The selected YouTube audio track is unavailable.");
        SabrFormat? video = null;
        if (sabr.TryGetProperty("videoItag", out var rawVideo) && rawVideo.ValueKind != JsonValueKind.Null)
        {
            var videoItag = Int(sabr, "videoItag");
            video = formats.FirstOrDefault(f => f.Format.Itag == videoItag && f.Format.MimeType.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase)).Format
                ?? throw new InvalidOperationException("The selected YouTube video track is unavailable.");
        }

        VideoPlaybackAbrRequest? seed = null;
        if (sabr.TryGetProperty("requestBody", out var rawBody))
        {
            if (rawBody.ValueKind != JsonValueKind.String || rawBody.GetString() is not { Length: <= 350000 } bodyText || !Base64Re().IsMatch(bodyText)
                || Base64Url(bodyText) is not { Length: > 0 and <= 262144 } body)
                throw new InvalidOperationException("Invalid YouTube SABR request context.");
            try { seed = VideoPlaybackAbrRequest.Parser.ParseFrom(body); }
            catch (InvalidProtocolBufferException) { throw new InvalidOperationException("The captured YouTube SABR request context is unreadable."); }
        }

        var payloadClient = sabr.TryGetProperty("clientInfo", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        var client = new StreamerContext.Types.ClientInfo
        {
            ClientName = payloadClient.ValueKind == JsonValueKind.Object && Int(payloadClient, "clientName") is { } n and not 0 ? n : 1,
            ClientVersion = payloadClient.ValueKind == JsonValueKind.Object ? Text(payloadClient, "clientVersion") ?? "" : "",
        };
        if (seed?.StreamerContext?.ClientInfo is { } captured) client.MergeFrom(captured);
        var poToken = seed?.StreamerContext is { HasPoToken: true, PoToken.Length: > 0 } context ? context.PoToken : null;
        return new SabrSession(videoId, url, ByteString.CopyFrom(config), client, poToken, video, audio);
    }

    private static Uri? StreamUrlOf(string? value)
    {
        if (value is null || !Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length > 0
            || !(url.IdnHost == "googlevideo.com" || url.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal))
            || url.AbsolutePath != "/videoplayback" || HttpUtility.ParseQueryString(url.Query)["sabr"] != "1")
            return null;
        return url;
    }

    private static SabrFormat Build(JsonElement f)
    {
        var xtags = Text(f, "xtags") is { Length: > 0 } rawTags ? Uri.UnescapeDataString(rawTags) : null;
        var tags = xtags is null ? [] : TryParseTags(xtags);
        bool Tag(string key) => tags.Any(t => t.Key == key && t.Value == "1");
        var transfer = f.TryGetProperty("colorInfo", out var color) && color.ValueKind == JsonValueKind.Object ? Text(color, "transferCharacteristics") ?? "" : "";
        var itag = Int(f, "itag") ?? 0;
        return new SabrFormat(itag, (ulong)Long(f, "lastModified"), xtags, Text(f, "mimeType") ?? "", Int(f, "width") ?? 0, Int(f, "height") ?? 0,
            Int(f, "fps") ?? 0, Int(f, "bitrate") ?? 0, Int(f, "audioChannels") ?? 0,
            f.TryGetProperty("audioTrack", out var track) && track.ValueKind == JsonValueKind.Object ? Text(track, "id") : null,
            Long(f, "contentLength"), Long(f, "approxDurationMs"),
            f.TryGetProperty("targetDurationSec", out var target) && target.ValueKind == JsonValueKind.Number ? target.GetDouble() : null,
            Flag(f, "isDrc") || Tag("drc"), Flag(f, "isVb") || Tag("vb"), transfer.Contains("SMPTEST2084") || transfer.Contains("ARIB_STD_B67"),
            CodecCodes.GetValueOrDefault(itag));
    }

    private static IReadOnlyList<Misc.KeyValuePair> TryParseTags(string xtags)
    {
        try { return Base64Url(xtags) is { } bytes ? Misc.FormatXTags.Parser.ParseFrom(bytes).Xtags : []; }
        catch (InvalidProtocolBufferException) { return []; }
    }

    // Port of base64ToU8: accepts base64url and missing padding.
    internal static byte[]? Base64Url(string value)
    {
        var standard = value.Replace('-', '+').Replace('_', '/');
        standard = standard.PadRight(standard.Length + (4 - standard.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(standard); }
        catch (FormatException) { return null; }
    }

    private static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Flag(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static int? Int(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static long Long(JsonElement o, string name) => o.TryGetProperty(name, out var v) ? v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetInt64(out var n) => n,
        JsonValueKind.String when long.TryParse(v.GetString(), out var n) => n,
        _ => 0,
    } : 0;

    [GeneratedRegex(@"^[\w-]{11}$")] private static partial Regex VideoIdRe();
    [GeneratedRegex("^[A-Za-z0-9+/]*={0,2}$")] private static partial Regex Base64Re();

    // Verbatim from googlevideo-v5.0.1 src/utils/mediaCapabilityUtils.ts.
    internal static readonly FrozenDictionary<int, string> CodecCodes = new Dictionary<int, string>
    {
            [0] = "f", [133] = "h", [134] = "h", [135] = "h", [136] = "h", [137] = "h", [138] = "h", [140] = "a", [141] = "a", [142] = "H", [143] = "H",
            [144] = "H", [145] = "H", [146] = "H", [147] = "H", [149] = "A", [160] = "h", [161] = "H", [194] = "*", [195] = "*", [196] = "*", [197] = "*",
            [214] = "h", [216] = "h", [220] = "*", [221] = "*", [222] = "H", [223] = "H", [224] = "H", [225] = "H", [226] = "H", [227] = "H", [242] = "9",
            [243] = "9", [244] = "9", [247] = "9", [248] = "9", [250] = "o", [251] = "o", [258] = "m", [261] = "M", [264] = "h", [266] = "h", [271] = "9",
            [272] = "9", [273] = "(", [274] = "(", [275] = "(", [276] = "(", [277] = "(", [278] = "9", [279] = "(", [280] = "(", [298] = "h", [299] = "h",
            [302] = "9", [303] = "9", [304] = "h", [305] = "h", [308] = "9", [313] = "9", [314] = "(", [315] = "9", [317] = "(", [318] = "(",
            [327] = "sa", [328] = "meac3", [329] = "MEAC3", [330] = "9h", [331] = "9h", [332] = "9h", [333] = "9h", [334] = "9h", [335] = "9h",
            [336] = "9h", [337] = "9h", [338] = "so", [353] = "9", [355] = "9", [356] = "9", [357] = "(", [358] = "(", [359] = "(", [360] = "(",
            [361] = "(h", [362] = "(h", [363] = "(h", [364] = "(h", [365] = "(h", [366] = "(h", [367] = "(h", [368] = "(h", [374] = "h", [375] = "h",
            [376] = "H", [377] = "H", [380] = "mac3", [381] = "MAC3", [384] = "H", [385] = "H", [386] = "3", [387] = "w", [394] = "1", [395] = "1",
            [396] = "1", [397] = "1", [398] = "1", [399] = "1", [400] = "1", [401] = "1", [402] = "1", [406] = "6", [407] = "9", [408] = "9", [409] = "(",
            [410] = "(", [411] = "(", [412] = "(", [548] = "1e", [549] = "1e", [550] = "1e", [551] = "1e", [552] = "1e", [553] = "1e", [554] = "1e",
            [555] = "1e", [556] = "1e", [557] = "(", [558] = "(", [561] = "(", [562] = "(h", [571] = "1", [572] = "1e", [577] = "9", [579] = "9",
            [583] = "(", [584] = "(", [585] = "(", [586] = "(h", [587] = "(h", [588] = "(h", [591] = "(h", [592] = "(h", [598] = "9", [600] = "o",
            [645] = "(", [646] = "(", [647] = "(", [648] = "(", [649] = "(", [650] = "(", [651] = "(", [652] = "(", [653] = "(", [654] = "(", [655] = "(",
            [656] = "(", [657] = "(", [658] = "(", [659] = "(", [660] = "(", [661] = "(", [662] = "(", [663] = "(", [664] = "(", [665] = "(", [666] = "(",
            [667] = "(", [668] = "(", [669] = "(", [670] = "(", [671] = "(", [672] = "(", [673] = "(", [674] = "(h", [675] = "(h", [676] = "(h",
            [677] = "(h", [678] = "(h", [679] = "(h", [680] = "(h", [681] = "(h", [682] = "(h", [683] = "(h", [684] = "(h", [685] = "(h", [686] = "(h",
            [687] = "(h", [688] = "A", [689] = "A", [690] = "A", [691] = "MEAC3", [694] = "1h", [695] = "1h", [696] = "1h", [697] = "1h", [698] = "1h",
            [699] = "1h", [700] = "1h", [701] = "1h", [702] = "1h", [703] = "1h", [716] = "1", [717] = "1", [718] = "1", [719] = "1", [720] = "1",
            [721] = "1", [722] = "1", [723] = "1", [724] = "1", [725] = "1", [773] = "i", [774] = "o", [775] = "9", [776] = "9", [777] = "9", [778] = "9",
            [779] = "9", [780] = "9", [781] = "9", [782] = "9", [783] = "9", [787] = "1", [788] = "1", [805] = "I", [806] = "I", [809] = "1e",
            [810] = "1e", [811] = "1e", [812] = "1e", [813] = "1e", [814] = "1e", [815] = "1e", [816] = "1e", [817] = "1e", [818] = "1e", [829] = "9",
            [830] = "9", [831] = "9", [832] = "9", [833] = "9", [834] = "9", [835] = "9", [836] = "9", [837] = "9", [838] = "9", [839] = "9", [840] = "9",
            [841] = "(", [842] = "(", [843] = "(", [844] = "(", [845] = "(", [846] = "(", [847] = "(", [848] = "(", [849] = "(", [850] = "(", [851] = "(",
            [852] = "(", [865] = "9", [866] = "9", [867] = "9", [868] = "9", [869] = "9", [870] = "9", [871] = "9", [872] = "9", [873] = "9", [874] = "9",
            [875] = "9", [876] = "9", [877] = "(", [878] = "(", [879] = "(", [880] = "(", [881] = "(", [882] = "(", [883] = "(", [884] = "(", [885] = "(",
            [886] = "(", [887] = "(", [888] = "(", [892] = "9", [893] = "9", [894] = "(", [895] = "(", [896] = "9", [897] = "9", [898] = "(", [899] = "(",
            [900] = "2", [901] = "2", [902] = "2", [903] = "2", [904] = "2", [905] = "2", [906] = "2", [907] = "2", [908] = "2", [911] = "9", [912] = "9",
            [913] = "9", [914] = "1", [915] = "1", [916] = "1", [917] = "1", [918] = "1", [919] = "1",
    }.ToFrozenDictionary();
}

// Port of buildMediaCapabilities and its tables (googlevideo-v5.0.1 src/utils/mediaCapabilityUtils.ts), surround supported.
internal static class SabrCapabilities
{
    private static readonly FrozenDictionary<string, int> AudioCodecs = new Dictionary<string, int>
    {
            ["o"] = 3, ["O"] = 3, ["so"] = 3, ["a"] = 1, ["ah"] = 1, ["A"] = 1, ["m"] = 1, ["M"] = 1, ["sa"] = 1, ["mac3"] = 7, ["MAC3"] = 7,
            ["meac3"] = 5, ["MEAC3"] = 5, ["i"] = 13, ["I"] = 13,
    }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, int> SpatialAudioCodecs = new Dictionary<string, int>
    {
            ["o"] = 0, ["O"] = 0, ["a"] = 0, ["ah"] = 0, ["A"] = 0, ["m"] = 1, ["M"] = 1, ["mac3"] = 1, ["MAC3"] = 1, ["meac3"] = 1, ["MEAC3"] = 1,
            ["so"] = 4, ["sa"] = 4, ["i"] = 0, ["I"] = 0,
    }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, int> VideoCodecs = new Dictionary<string, int>
    {
            ["1"] = 8, ["9"] = 4, ["1h"] = 8, ["9h"] = 4, ["("] = 4, ["h"] = 2, ["H"] = 2,
    }.ToFrozenDictionary();

    public static MediaCapabilities? Build(SabrFormat? video, SabrFormat audio)
    {
        var videoCapability = video is { CodecCode: { } vc and not "f" } ? VideoCapability(video, vc) : null;
        var audioCapability = audio.CodecCode is { } ac and not "f" ? AudioCapability(audio, ac) : null;
        if (videoCapability is null && audioCapability is null) return null;
        var caps = new MediaCapabilities { HdrModeBitmask = 3 };
        if (videoCapability is not null) caps.VideoFormatCapabilities.Add(videoCapability);
        if (audioCapability is not null) caps.AudioFormatCapabilities.Add(audioCapability);
        return caps;
    }

    private static MediaCapabilities.Types.VideoFormatCapability VideoCapability(SabrFormat f, string code)
    {
        var capability = new MediaCapabilities.Types.VideoFormatCapability
        {
            MaxWidth = f.Width, MaxHeight = f.Height, MaxFramerate = f.Fps, Is10BitSupported = f.IsHdr, MaxBitrateBps = f.Bitrate, Efficient = true,
        };
        if (VideoCodecs.TryGetValue(code, out var codec)) capability.VideoCodec = codec;
        return capability;
    }

    private static MediaCapabilities.Types.AudioFormatCapability AudioCapability(SabrFormat f, string code)
    {
        var capability = new MediaCapabilities.Types.AudioFormatCapability { NumChannels = f.AudioChannels };
        if (AudioCodecs.TryGetValue(code, out var codec)) capability.AudioCodec = codec;
        if (SpatialAudioCodecs.TryGetValue(code, out var spatial)) capability.SpatialCapabilityBitmask = spatial;
        return capability;
    }
}
