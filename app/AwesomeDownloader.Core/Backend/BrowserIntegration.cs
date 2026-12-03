using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AwesomeDownloader.Core.Backend;

// Register is the test seam that browser-registration.cjs took as `register`.
public sealed record IntegrationContext(string DataDirectory, string IntegrationRoot, string? LocalAppData, string? RoamingAppData,
    Func<string, string, IntegrationContext, Task>? Register = null)
{
    // HKCU subkey that native-messaging registrations go under; tests point it at a throwaway key.
    internal string RegistryRoot { get; init; } = "Software";
}

public sealed record BrowserScan(string Browser, bool Connected, int Profiles, string? SetupState = null);

public sealed record ProfileState(JsonObject Settings, string State);

public sealed record Registration(bool Ok, string ManifestPath, string ExtensionPath);

// Port of desktop/browser-registration.cjs, browser-setup.cjs, browser-extension-state.cjs, extension-store.cjs and resource-copy.cjs.
public static partial class BrowserIntegration
{
    public const string ExtensionId = "dnolinbkicmedadaigcedkmndcpahmml";
    public const string StoreUrl = "https://chromewebstore.google.com/detail/" + ExtensionId;
    public const string FirefoxId = "awesome-downloader@morluto.local";
    private const string Host = "com.awesome.downloader";

    private sealed record Spec(string Registry, string Data, bool Roaming, string Page, string[] Candidates, bool RootProfile = false, bool Firefox = false);

    // Opera documents that its Windows native host is registered under Chrome; Brave reads only Chrome's key too
    // (its own BraveSoftware key is ignored, verified on Brave 1.100 / Chromium 158).
    private static readonly (string Name, Spec Spec)[] Browsers =
    [
        ("Chrome", new(@"Google\Chrome", @"Google\Chrome\User Data", false, "chrome://extensions/",
            [@"LOCALAPPDATA|Google\Chrome\Application\chrome.exe", @"ProgramFiles|Google\Chrome\Application\chrome.exe", @"ProgramFiles(x86)|Google\Chrome\Application\chrome.exe"])),
        ("Edge", new(@"Microsoft\Edge", @"Microsoft\Edge\User Data", false, "edge://extensions/",
            [@"ProgramFiles(x86)|Microsoft\Edge\Application\msedge.exe", @"ProgramFiles|Microsoft\Edge\Application\msedge.exe", @"LOCALAPPDATA|Microsoft\Edge\Application\msedge.exe"])),
        ("Brave", new(@"Google\Chrome", @"BraveSoftware\Brave-Browser\User Data", false, "brave://extensions/",
            [@"LOCALAPPDATA|BraveSoftware\Brave-Browser\Application\brave.exe", @"ProgramFiles|BraveSoftware\Brave-Browser\Application\brave.exe", @"ProgramFiles(x86)|BraveSoftware\Brave-Browser\Application\brave.exe"])),
        ("Opera", new(@"Google\Chrome", @"Opera Software\Opera Stable", true, "opera://extensions/",
            [@"LOCALAPPDATA|Programs\Opera\launcher.exe", @"LOCALAPPDATA|Programs\Opera GX\launcher.exe", @"ProgramFiles|Opera\launcher.exe", @"ProgramFiles(x86)|Opera\launcher.exe"], RootProfile: true)),
        ("Firefox", new("Mozilla", @"Mozilla\Firefox\Profiles", true, "about:debugging#/runtime/this-firefox",
            [@"ProgramFiles|Mozilla Firefox\firefox.exe", @"ProgramFiles(x86)|Mozilla Firefox\firefox.exe", @"LOCALAPPDATA|Mozilla Firefox\firefox.exe"], Firefox: true)),
    ];

    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IEnumerable<string> Names => Browsers.Select(b => b.Name);

    private static Spec SpecFor(string? browser) =>
        Browsers.FirstOrDefault(b => b.Name == browser).Spec ?? throw new InvalidOperationException("Choose Chrome, Edge, Brave, Opera, or Firefox.");

    public static string RegistryKey(string browser) => SpecFor(browser).Registry;
    public static string ExtensionPage(string browser) => SpecFor(browser).Page;
    public static bool StoreBrowser(string? browser) => browser is "Chrome" or "Edge" or "Brave";

    public static async Task<Registration> RegisterBrowserAsync(string browser, string extensionId, IntegrationContext ctx)
    {
        var spec = SpecFor(browser);
        if (!(spec.Firefox ? FirefoxIdRe() : ChromiumIdRe()).IsMatch(extensionId)) throw new InvalidOperationException("Copy the extension ID from your browser’s extensions page.");
        var keyPath = $@"{ctx.RegistryRoot}\{spec.Registry}\NativeMessagingHosts\{Host}";
        var folder = Path.Combine(ctx.DataDirectory, "NativeMessaging");
        // Browsers sharing the Chrome registry location share one allow-list manifest, or each would overwrite the other's.
        var manifestPath = Path.Combine(folder, $"{(spec.Registry == @"Google\Chrome" ? "Chrome" : browser)}.json");
        var connector = Path.Combine(ctx.IntegrationRoot, "integration", "native-host.exe");
        var manifest = new JsonObject { ["name"] = Host, ["description"] = "Awesome Downloader browser bridge", ["path"] = connector, ["type"] = "stdio" };
        List<string> origins = [$"chrome-extension://{extensionId}/"];
        if (spec.Firefox) manifest["allowed_extensions"] = new JsonArray(extensionId);
        if (!File.Exists(connector)) throw new FileNotFoundException($"The browser connector is missing: {connector}", connector);
        Directory.CreateDirectory(folder);
        string? previous = null;
        try { previous = await File.ReadAllTextAsync(manifestPath); } catch (FileNotFoundException) { }
        if (previous is not null && !spec.Firefox)
        {
            try
            {
                if (Get(JsonNode.Parse(previous), "allowed_origins") is JsonArray old)
                    origins = [.. old.Select(o => o?.GetValueKind() == JsonValueKind.String ? o.GetValue<string>() : "").Concat(origins).Distinct().Where(o => OriginRe().IsMatch(o))];
            }
            catch (JsonException) { /* The invalid file is backed up and replaced below. */ }
        }
        if (!spec.Firefox) manifest["allowed_origins"] = new JsonArray([.. origins.Select(o => (JsonNode)o)]);
        var content = manifest.ToJsonString(ManifestJson);
        var stamp = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH-mm-ss-fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        if (previous is not null && previous != content) await File.WriteAllTextAsync($"{manifestPath}.{stamp}.bak", previous);

        using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
        var previousPath = key.GetValue("") as string;
        if (previousPath is not null && previousPath != manifestPath)
            await File.WriteAllTextAsync(Path.Combine(folder, $"{browser}.{stamp}.registry-backup.txt"),
                $"HKEY_CURRENT_USER\\{keyPath}\r\n    (Default)    REG_SZ    {previousPath}\r\n");
        if (previous != content) await File.WriteAllTextAsync(manifestPath, content);
        if (previousPath != manifestPath) key.SetValue("", manifestPath, RegistryValueKind.String);

        var extensionPath = Path.Combine(ctx.IntegrationRoot, "extension");
        if (spec.Firefox)
        {
            extensionPath = Path.Combine(folder, "firefox-extension");
            CopyTree(Path.Combine(ctx.IntegrationRoot, "extension"), extensionPath);
            File.Copy(Path.Combine(extensionPath, "manifest.firefox.json"), Path.Combine(extensionPath, "manifest.json"), overwrite: true);
        }
        return new Registration(true, manifestPath, extensionPath);
    }

    // Reads only extension registrations, never browser history, cookies, or page data.
    public static async Task<List<BrowserScan>> ConnectInstalledBrowsersAsync(IntegrationContext ctx, bool includeSetupState)
    {
        var register = ctx.Register ?? ((browser, id, c) => RegisterBrowserAsync(browser, id, c));
        var results = new List<BrowserScan>();
        var expected = Path.Combine(ctx.IntegrationRoot, "extension");
        if (!Directory.Exists(expected)) throw new DirectoryNotFoundException($"The browser extension folder is missing: {expected}");
        expected = Path.GetFullPath(expected);
        foreach (var (browser, spec) in Browsers.Where(b => !b.Spec.Firefox))
        {
            var baseDir = spec.Roaming ? ctx.RoamingAppData : ctx.LocalAppData;
            if (baseDir is null) continue;
            var root = Path.Combine(baseDir, spec.Data);
            List<string> profiles;
            try { profiles = [.. Directory.GetDirectories(root).Select(p => Path.GetFileName(p)!).Where(name => ProfileRe().IsMatch(name))]; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (spec.RootProfile) profiles.Insert(0, ".");
            var ids = new List<string>();
            var matched = new HashSet<string>();
            var setupStates = new List<string>();
            foreach (var profile in profiles)
            {
                var inspected = await ReadProfileAsync(Path.Combine(root, profile));
                setupStates.Add(inspected.State);
                try
                {
                    foreach (var (id, entry) in inspected.Settings)
                    {
                        if (id == ExtensionId)
                        {
                            if (inspected.State == "connected") { if (!ids.Contains(id)) ids.Add(id); matched.Add(profile); }
                            continue;
                        }
                        if (Disabled(entry)) continue;
                        if (!ChromiumIdRe().IsMatch(id) || Text(Get(entry, "path")) is not { Length: > 0 } entryPath || !Path.IsPathFullyQualified(entryPath)) continue;
                        // ponytail: GetFullPath, not a symlink-resolving realpath; add link resolution if a junctioned profile ever needs it.
                        var installed = Directory.Exists(entryPath) ? Path.GetFullPath(entryPath) : null;
                        var own = installed is not null && string.Equals(installed, expected, StringComparison.OrdinalIgnoreCase);
                        if (installed is not null && !own)
                        {
                            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(installed, "manifest.json")));
                            var background = await File.ReadAllTextAsync(Path.Combine(installed, "background.js"));
                            own = Text(Get(manifest, "name")) == "Awesome Downloader Integration" && Text(Get(Get(manifest, "background"), "service_worker")) == "background.js"
                                && background.Contains("const HOST = 'com.awesome.downloader'", StringComparison.Ordinal);
                        }
                        if (own) { if (!ids.Contains(id)) ids.Add(id); matched.Add(profile); }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    /* A running browser can temporarily replace a preference file. */
                }
            }
            if (ids.Count > 0)
            {
                foreach (var id in ids) await register(browser, id, ctx);
                results.Add(new BrowserScan(browser, true, matched.Count));
            }
            else if (includeSetupState)
            {
                results.Add(new BrowserScan(browser, false, 0, new[] { "approval", "disabled", "removed" }.FirstOrDefault(setupStates.Contains) ?? "missing"));
            }
        }

        if (ctx.RoamingAppData is null) return results;
        var firefoxRoot = Path.Combine(ctx.RoamingAppData, SpecFor("Firefox").Data);
        string[] firefoxProfiles = [];
        try { firefoxProfiles = Directory.GetDirectories(firefoxRoot); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Firefox is not installed or has no profile yet. */ }
        var matchedFirefox = 0;
        foreach (var profile in firefoxProfiles)
        {
            try
            {
                var addons = Get(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(profile, "extensions.json"))), "addons") as JsonArray ?? [];
                if (addons.Any(a => Text(Get(a, "id")) == FirefoxId && Get(a, "active")?.GetValueKind() != JsonValueKind.False && Get(a, "appDisabled")?.GetValueKind() != JsonValueKind.True))
                    matchedFirefox++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { /* A running browser can temporarily replace its add-on database. */ }
        }
        if (matchedFirefox > 0)
        {
            await register("Firefox", FirefoxId, ctx);
            results.Add(new BrowserScan("Firefox", true, matchedFirefox));
        }
        return results;
    }

    public static async Task<ProfileState> ReadProfileAsync(string profileDir)
    {
        var settings = new JsonObject();
        var removed = new List<string>();
        foreach (var file in new[] { "Preferences", "Secure Preferences" })
        {
            try
            {
                var extensions = Get(JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(profileDir, file))), "extensions");
                // Secure Preferences takes precedence, including empty removal tombstones.
                if (Get(extensions, "settings") is JsonObject s)
                    foreach (var (id, entry) in s) settings[id] = entry?.DeepClone();
                if (Get(extensions, "external_uninstalls") is JsonArray uninstalls) removed.AddRange(uninstalls.Select(Text).OfType<string>());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                /* A running browser can replace its preference files between reads. */
            }
        }
        return new ProfileState(settings, PublishedState(settings, removed));
    }

    private static bool Disabled(JsonNode? entry) =>
        Number(Get(entry, "state")) == 0 || Get(entry, "disable_reasons") switch
        {
            JsonArray reasons => reasons.Count > 0,
            var reasons => Number(reasons) is { } n && n != 0,
        };

    private static string PublishedState(JsonObject settings, List<string> removed)
    {
        var entry = settings[ExtensionId];
        var approval = Get(entry, "disable_reasons") switch
        {
            JsonArray reasons => reasons.Any(r => ((long)(Number(r) ?? 0) & 8192) != 0),
            var reasons => ((long)(Number(reasons) ?? 0) & 8192) != 0,
        };
        if (approval) return "approval";
        var version = Text(Get(Get(entry, "manifest"), "version")) is { Length: > 0 };
        if (Text(Get(entry, "path")) is { Length: > 0 } || version)
        {
            if (Disabled(entry)) return "disabled";
            // Current Chromium versions can omit the legacy state field entirely.
            if (Number(Get(entry, "state")) == 1 || (Get(entry, "state") is null && version)) return "connected";
        }
        return removed.Contains(ExtensionId) ? "removed" : "missing";
    }

    public static string? FindBrowserExecutable(string browser, Func<string, string?> env)
    {
        foreach (var candidate in SpecFor(browser).Candidates)
        {
            var (rootName, relative) = (candidate[..candidate.IndexOf('|')], candidate[(candidate.IndexOf('|') + 1)..]);
            if (env(rootName) is not { Length: > 0 } root) continue;
            var executable = Path.Combine(root, relative);
            if (File.Exists(executable)) return executable;
        }
        return null;
    }

    public static object OpenBrowser(string browser, Func<string, string?> env)
    {
        SpecFor(browser);
        Launch(FindBrowserExecutable(browser, env) ?? throw new InvalidOperationException($"{browser} was not found."));
        return new { browser };
    }

    public static object OpenExtensionStore(string browser, Func<string, string?> env)
    {
        if (!StoreBrowser(browser)) throw new InvalidOperationException("No published store extension is configured for this browser.");
        Launch(FindBrowserExecutable(browser, env) ?? throw new InvalidOperationException($"{browser} was not found."), StoreUrl);
        return new { browser };
    }

    private static void Launch(string executable, params string[] args)
    {
        var psi = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        Process.Start(psi)?.Dispose();
    }

    // Copy filter: true when the destination should be (re)written. Windows locks a running connector, so an identical one is left alone.
    public static bool CopyIfChanged(string src, string dst)
    {
        if (!File.Exists(src)) return true;
        try { return !File.ReadAllBytes(src).AsSpan().SequenceEqual(File.ReadAllBytes(dst)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
    }

    // bestEffort: a file that cannot be written (e.g. a running native-host.exe) is traced and skipped; the next start retries.
    internal static void CopyTree(string src, string dst, Func<string, string, bool>? filter = null, bool bestEffort = false)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
        {
            var target = Path.Combine(dst, Path.GetFileName(file));
            try { if (filter?.Invoke(file, target) ?? true) File.Copy(file, target, overwrite: true); }
            catch (Exception e) when (bestEffort && e is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Could not update {target}; keeping the existing file: {e.Message}");
            }
        }
        foreach (var dir in Directory.GetDirectories(src)) CopyTree(dir, Path.Combine(dst, Path.GetFileName(dir)), filter, bestEffort);
    }

    private static JsonNode? Get(JsonNode? node, string key) => node is JsonObject o ? o[key] : null;
    private static string? Text(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;
    private static double? Number(JsonNode? node) => node?.GetValueKind() == JsonValueKind.Number ? node.GetValue<double>() : null;

    [GeneratedRegex(@"^[a-p]{32}\z")]
    private static partial Regex ChromiumIdRe();

    [GeneratedRegex(@"^[A-Za-z0-9@._{}-]{1,128}\z")]
    private static partial Regex FirefoxIdRe();

    [GeneratedRegex(@"^chrome-extension://[a-p]{32}/\z")]
    private static partial Regex OriginRe();

    [GeneratedRegex(@"^(Default|Profile [0-9]+)\z")]
    private static partial Regex ProfileRe();
}
