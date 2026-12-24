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
            // Anything but the expected shape is an error: loaded as empty, it would be overwritten by the next save.
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("The file does not hold a list of torrents.");
            var options = Part(doc.RootElement, "settings", JsonValueKind.Object);
            var torrents = Part(doc.RootElement, "torrents", JsonValueKind.Array)?.EnumerateArray().Select(item => item.Deserialize<TorrentRecord>(Json)).OfType<TorrentRecord>();
            return (options?.Clone(), torrents?.ToList() ?? []);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, []); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException($"Could not load torrents: {e.Message}", e);
        }
    }

    private static JsonElement? Part(JsonElement root, string key, JsonValueKind kind)
    {
        if (!root.TryGetProperty(key, out var part) || part.ValueKind == JsonValueKind.Null) return null;
        return part.ValueKind == kind ? part : throw new JsonException($"\"{key}\" is not what it should be.");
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
