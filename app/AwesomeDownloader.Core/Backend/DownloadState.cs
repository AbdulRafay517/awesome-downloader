using System.Text.Json;
using System.Text.Json.Serialization;

namespace AwesomeDownloader.Core.Backend;

public sealed class SegmentState
{
    public long Start { get; set; }
    public long? End { get; set; }
    public long Downloaded { get; set; }
    public bool Done { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Url { get; set; }
}

public sealed class DownloadState
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AudioUrl { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OutputFormat { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? YoutubeFormat { get; set; }
    public string Filename { get; set; } = "download";
    public bool ExplicitFilename { get; set; }
    public string Category { get; set; } = "Other";
    public bool ExplicitCategory { get; set; }
    public string Description { get; set; } = "";
    public string Status { get; set; } = "queued";
    public bool NeedsReview { get; set; }
    public string? ScheduledAt { get; set; }
    public long Downloaded { get; set; }
    public long? Total { get; set; }
    public double Speed { get; set; }
    public int Connections { get; set; }
    public string? Error { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Notice { get; set; }
    public string? Path { get; set; }
    public string Directory { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CreatedAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CompletedAt { get; set; }
    public List<SegmentState> Segments { get => _segments; set => _segments = value ?? []; }
    private List<SegmentState> _segments = [];
    public string? Validator { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Resumable { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Kind { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Duration { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Estimated { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PlaylistIdentity { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? HlsFilenameResolved { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CleanupError { get; set; }

    [JsonIgnore] public Dictionary<string, string>? Headers { get; set; }
    // In memory only: the browser session carries tokens and expires within hours.
    [JsonIgnore] internal SabrSession? Sabr { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class EngineSettings
{
    public string DefaultDirectory { get; set; } = "";
    public int MaxConcurrent { get; set; } = 3;
    public int Connections { get; set; } = 8;
    public int SpeedLimitKbps { get; set; }
    public Dictionary<string, string> CategoryDirectories { get; set; } = [];
    public bool NotifyOnComplete { get; set; } = true;
    public bool RevealOnComplete { get; set; }
    public bool ConfirmBrowserDownloads { get; set; } = true;
    public bool HideCompletionDialog { get; set; }
    public bool HideProgressDetails { get; set; }
    public bool StartWithWindows { get; set; } = true;

    public static EngineSettings Defaults(string downloadDirectory) => new() { DefaultDirectory = downloadDirectory };

    public EngineSettings Clone() => new()
    {
        DefaultDirectory = DefaultDirectory, MaxConcurrent = MaxConcurrent, Connections = Connections, SpeedLimitKbps = SpeedLimitKbps,
        CategoryDirectories = new(CategoryDirectories), NotifyOnComplete = NotifyOnComplete, RevealOnComplete = RevealOnComplete,
        ConfirmBrowserDownloads = ConfirmBrowserDownloads, HideCompletionDialog = HideCompletionDialog, StartWithWindows = StartWithWindows,
        HideProgressDetails = HideProgressDetails
    };

    public static EngineSettings Validate(EngineSettings current, JsonElement patch)
    {
        if (patch.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) throw new InvalidOperationException("Invalid settings.");
        var next = current.Clone();
        if (patch.ValueKind == JsonValueKind.Array) return next;

        next.MaxConcurrent = (int?)Integer(patch, "maxConcurrent", 1, 16) ?? next.MaxConcurrent;
        next.Connections = (int?)Integer(patch, "connections", 1, 32) ?? next.Connections;
        next.SpeedLimitKbps = (int?)Integer(patch, "speedLimitKbps", 0, 1048576) ?? next.SpeedLimitKbps;

        if (patch.TryGetProperty("defaultDirectory", out var dir))
        {
            if (dir.ValueKind != JsonValueKind.String || !Path.IsPathFullyQualified(dir.GetString()!)) throw new InvalidOperationException("Choose an absolute download folder.");
            next.DefaultDirectory = Path.GetFullPath(dir.GetString()!);
        }
        if (patch.TryGetProperty("categoryDirectories", out var cats))
        {
            if (cats.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Invalid category folders.");
            next.CategoryDirectories = [];
            foreach (var p in cats.EnumerateObject())
            {
                if (!Names.Categories.Contains(p.Name) || p.Value.ValueKind != JsonValueKind.String || !Path.IsPathFullyQualified(p.Value.GetString()!))
                    throw new InvalidOperationException("Invalid category folder.");
                next.CategoryDirectories[p.Name] = Path.GetFullPath(p.Value.GetString()!);
            }
        }
        next.NotifyOnComplete = Flag(patch, "notifyOnComplete") ?? next.NotifyOnComplete;
        next.RevealOnComplete = Flag(patch, "revealOnComplete") ?? next.RevealOnComplete;
        next.ConfirmBrowserDownloads = Flag(patch, "confirmBrowserDownloads") ?? next.ConfirmBrowserDownloads;
        next.HideCompletionDialog = Flag(patch, "hideCompletionDialog") ?? next.HideCompletionDialog;
        next.HideProgressDetails = Flag(patch, "hideProgressDetails") ?? next.HideProgressDetails;
        next.StartWithWindows = Flag(patch, "startWithWindows") ?? next.StartWithWindows;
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

    // Mirrors JS Number(x): numeric strings, booleans and null coerce, then Number.isInteger and range apply.
    private static long? Integer(JsonElement patch, string key, long min, long max)
    {
        if (!patch.TryGetProperty(key, out var v)) return null;
        double n = v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String => double.TryParse(v.GetString()!.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
                ? d : v.GetString()!.Trim().Length == 0 ? 0 : double.NaN,
            JsonValueKind.True => 1,
            JsonValueKind.False or JsonValueKind.Null => 0,
            _ => double.NaN
        };
        if (!double.IsFinite(n) || n != Math.Floor(n) || n < min || n > max) throw new InvalidOperationException($"Invalid {key}.");
        return (long)n;
    }
}

public static class HistoryStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly SemaphoreSlim SaveLock = new(1, 1);
    private static readonly HashSet<string> Transient = ["downloading", "probing", "assembling"];

    private sealed class Document
    {
        public int Version { get; set; } = 1;
        public EngineSettings? Settings { get; set; }
        public List<DownloadState>? Downloads { get; set; }
    }

    public static async Task<(JsonElement? Settings, List<DownloadState> Downloads)> LoadAsync(string path)
    {
        try
        {
            var text = await File.ReadAllTextAsync(path);
            using var doc = JsonDocument.Parse(text);
            JsonElement? settings = null;
            var downloads = new List<DownloadState>();
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("settings", out var s) && s.ValueKind == JsonValueKind.Object) settings = s.Clone();
                if (doc.RootElement.TryGetProperty("downloads", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var item in list.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Null) continue;
                        var d = item.Deserialize<DownloadState>(Json) ?? throw new JsonException("Invalid download entry.");
                        StripHeaders(d);
                        if (Transient.Contains(d.Status)) d.Status = "paused";
                        d.Speed = 0;
                        downloads.Add(d);
                    }
            }
            return (settings, downloads);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, []); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException($"Could not load download history: {e.Message}", e);
        }
    }

    private static void StripHeaders(DownloadState d)
    {
        if (d.Extra is null) return;
        foreach (var key in d.Extra.Keys.Where(k => k.Equals("headers", StringComparison.OrdinalIgnoreCase)).ToList()) d.Extra.Remove(key);
    }

    public static async Task SaveAsync(string path, EngineSettings settings, IReadOnlyList<DownloadState> downloads)
    {
        await SaveLock.WaitAsync();
        try
        {
            foreach (var d in downloads) StripHeaders(d);
            var content = JsonSerializer.Serialize(new Document { Settings = settings, Downloads = [.. downloads] }, Json);
            await WriteAtomicAsync(path, content);
        }
        finally { SaveLock.Release(); }
    }

    // Readers see the old file or the new one, never a half-written one.
    internal static async Task WriteAtomicAsync(string path, string content)
    {
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, content);
        // Defender or the indexer can hold the target for a moment; without retries that surfaces as "History checkpoint failed".
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(temp, path, overwrite: true); break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 4) { await Task.Delay(20 << attempt); }
        }
    }
}
