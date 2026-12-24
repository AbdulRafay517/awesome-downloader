using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AwesomeDownloader.Core.Backend;

internal sealed class TorrentOptions
{
    public int MaxActive { get; set; } = 3;
    public int DownloadLimitKbps { get; set; }
    public int UploadLimitKbps { get; set; }
    public double StopRatio { get; set; } = 1.0;
    public int StopMinutes { get; set; }
    public int Port { get; set; } = Random.Shared.Next(49152, 65536);
    public bool PortForwarding { get; set; } = true;
    public bool Dht { get; set; } = true;
    public bool PeerExchange { get; set; } = true;
    public bool LocalDiscovery { get; set; } = true;
    public string Encryption { get; set; } = "prefer";
    public string BlocklistPath { get; set; } = "";
    public bool HandleLinks { get; set; } = true;
    public bool OpenDownloadedTorrents { get; set; } = true;

    // A blocklist that was gone when the app started. The Options window says so until the options are saved there.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? MissingBlocklist { get; set; }

    public TorrentOptions Clone() => (TorrentOptions)MemberwiseClone();

    public static TorrentOptions Validate(TorrentOptions current, JsonElement patch)
    {
        if (patch.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) throw new InvalidOperationException("Invalid settings.");
        var next = current.Clone();
        if (patch.ValueKind == JsonValueKind.Array) return next;

        next.MaxActive = Integer(patch, "maxActive", 1, 16) ?? next.MaxActive;
        next.DownloadLimitKbps = Integer(patch, "downloadLimitKbps", 0, 1048576) ?? next.DownloadLimitKbps;
        next.UploadLimitKbps = Integer(patch, "uploadLimitKbps", 0, 1048576) ?? next.UploadLimitKbps;
        next.StopRatio = Number(patch, "stopRatio", 0, 100) ?? next.StopRatio;
        next.StopMinutes = Integer(patch, "stopMinutes", 0, 525600) ?? next.StopMinutes;
        next.Port = Integer(patch, "port", 1024, 65535) ?? next.Port;
        next.PortForwarding = Flag(patch, "portForwarding") ?? next.PortForwarding;
        next.Dht = Flag(patch, "dht") ?? next.Dht;
        next.PeerExchange = Flag(patch, "peerExchange") ?? next.PeerExchange;
        next.LocalDiscovery = Flag(patch, "localDiscovery") ?? next.LocalDiscovery;
        if (patch.TryGetProperty("encryption", out var encryption))
        {
            if (encryption.ValueKind != JsonValueKind.String || encryption.GetString() is not ("prefer" or "require" or "disable"))
                throw new InvalidOperationException("Invalid encryption.");
            next.Encryption = encryption.GetString()!;
        }
        if (patch.TryGetProperty("blocklistPath", out var blocklist))
        {
            var path = blocklist.ValueKind == JsonValueKind.String ? blocklist.GetString() : null;
            if (path != "" && (!Path.IsPathFullyQualified(path ?? "") || !File.Exists(path))) throw new InvalidOperationException("Choose an existing blocklist file.");
            next.BlocklistPath = path == "" ? "" : Path.GetFullPath(path!);
            next.MissingBlocklist = patch.TryGetProperty("missingBlocklist", out var missing) && missing.ValueKind == JsonValueKind.String ? missing.GetString() : null;
        }
        next.HandleLinks = Flag(patch, "handleLinks") ?? next.HandleLinks;
        next.OpenDownloadedTorrents = Flag(patch, "openDownloadedTorrents") ?? next.OpenDownloadedTorrents;
        return next;
    }

    private static bool? Flag(JsonElement patch, string key)
    {
        if (!patch.TryGetProperty(key, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidOperationException($"Invalid {key}.")
        };
    }

    private static int? Integer(JsonElement patch, string key, int min, int max)
    {
        var n = Number(patch, key, min, max);
        if (n is { } value && value != Math.Floor(value)) throw new InvalidOperationException($"Invalid {key}.");
        return (int?)n;
    }

    // Same coercion as EngineSettings: numeric strings, booleans and null count as numbers, as in JS Number(x).
    private static double? Number(JsonElement patch, string key, double min, double max)
    {
        if (!patch.TryGetProperty(key, out var v)) return null;
        double n = v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String => double.TryParse(v.GetString()!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? d : v.GetString()!.Trim().Length == 0 ? 0 : double.NaN,
            JsonValueKind.True => 1,
            JsonValueKind.False or JsonValueKind.Null => 0,
            _ => double.NaN
        };
        if (!double.IsFinite(n) || n < min || n > max) throw new InvalidOperationException($"Invalid {key}.");
        return n;
    }
}
