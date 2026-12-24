namespace AwesomeDownloader.Core;

// What the Options window sends to torrentSettings. Numbers stay doubles so the backend's range check reports a fraction or an empty field.
public sealed record TorrentSettingsPatch
{
    // The order of the Options drop-down.
    private static readonly string[] Encryptions = ["prefer", "require", "disable"];

    public required double MaxActive { get; init => field = Number(value); }
    public required double DownloadLimitKbps { get; init => field = Number(value); }
    public required double UploadLimitKbps { get; init => field = Number(value); }
    public required double StopRatio { get; init => field = Number(value); }
    public required double StopMinutes { get; init => field = Number(value); }
    public required double Port { get; init => field = Number(value); }
    public bool PortForwarding { get; init; }
    public bool Dht { get; init; }
    public bool PeerExchange { get; init; }
    public bool LocalDiscovery { get; init; }
    public required string Encryption { get; init; }
    public required string BlocklistPath { get; init; }
    public bool HandleLinks { get; init; }
    public bool OpenDownloadedTorrents { get; init; }

    // An unknown value shows as the default, and no choice counts as it, so that saving always sends a valid value.
    public static int EncryptionIndex(string encryption) => Math.Max(0, Array.IndexOf(Encryptions, encryption));
    public static string EncryptionAt(int index) => Encryptions[Math.Max(0, index)];

    // An empty NumberBox is NaN, which JSON cannot carry.
    private static double Number(double value) => double.IsNaN(value) ? 0 : value;
}
