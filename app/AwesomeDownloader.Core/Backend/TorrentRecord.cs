using System.Text.Json;
using System.Text.Json.Serialization;

namespace AwesomeDownloader.Core.Backend;

internal sealed class TorrentRecord
{
    public string Id { get; set; } = "";
    public string InfoHash { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Magnet { get; set; }
    public string Directory { get; set; } = "";
    // Set while the files are on their way from Directory to here.
    public string? MovingTo { get; set; }
    public string Category { get; set; } = "Other";
    public string Status { get; set; } = "queued";
    public bool Sequential { get; set; }
    public bool ForcedSeed { get; set; }
    public List<string> Priorities { get; set => field = value ?? []; } = [];
    public List<string> AddedTrackers { get; set => field = value ?? []; } = [];
    public List<string> RemovedTrackers { get; set => field = value ?? []; } = [];
    public string? ScheduledAt { get; set; }
    public string? CreatedAt { get; set; }
    public string? CompletedAt { get; set; }
    public long Size { get; set; }
    public long Downloaded { get; set; }
    public long Uploaded { get; set; }
    public double SeedingSeconds { get; set; }
    public double ActiveSeconds { get; set; }
    public string? Error { get; set; }

    // An inspection the user has not confirmed yet.
    [JsonIgnore] public bool Pending { get; set; }
}

internal static class TorrentStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly SemaphoreSlim SaveLock = new(1, 1);

    private sealed class Document
    {
        public int Version { get; set; } = 1;
        public TorrentOptions? Settings { get; set; }
        public List<TorrentRecord>? Torrents { get; set; }
    }

    public static async Task<(JsonElement? Options, List<TorrentRecord> Torrents)> LoadAsync(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            JsonElement? options = null;
            var torrents = new List<TorrentRecord>();
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("settings", out var s) && s.ValueKind == JsonValueKind.Object) options = s.Clone();
                if (doc.RootElement.TryGetProperty("torrents", out var list) && list.ValueKind == JsonValueKind.Array)
                    torrents.AddRange(list.EnumerateArray().Select(item => item.Deserialize<TorrentRecord>(Json)).OfType<TorrentRecord>());
            }
            return (options, torrents);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, []); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException($"Could not load torrents: {e.Message}", e);
        }
    }

    public static async Task SaveAsync(string path, TorrentOptions options, IReadOnlyList<TorrentRecord> torrents)
    {
        await SaveLock.WaitAsync();
        try
        {
            var content = JsonSerializer.Serialize(new Document { Settings = options, Torrents = [.. torrents.Where(t => !t.Pending)] }, Json);
            await HistoryStore.WriteAtomicAsync(path, content);
        }
        finally { SaveLock.Release(); }
    }

    // The hash becomes a file name, so anything but hex could point outside the store.
    public static string MetadataPath(string dataDirectory, string infoHash) =>
        infoHash.Length > 0 && infoHash.All(char.IsAsciiHexDigit)
            ? Path.Combine(dataDirectory, "torrent-cache", "store", infoHash + ".torrent")
            : throw new ArgumentException("Invalid info hash.", nameof(infoHash));
}
