using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeDownloader.Core.Backend;
using Microsoft.Win32;

namespace AwesomeDownloader.Core.Tests.Backend;

// Every test works in a temp tree and a throwaway HKCU key; real browser profiles and registry keys are never read or written.
public sealed class BrowserIntegrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("awesome-browsers-").FullName;
    private readonly string _registryRoot = $@"Software\AwesomeDownloaderTests\{Guid.NewGuid():N}";
    private readonly List<(string Browser, string ExtensionId)> _calls = [];

    private string Local => Path.Combine(_root, "local");
    private string Roaming => Path.Combine(_root, "roaming");
    private string IntegrationRoot => Path.Combine(_root, "app");
    private string Extension => Path.Combine(IntegrationRoot, "extension");

    public BrowserIntegrationTests() => Directory.CreateDirectory(Extension);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_registryRoot, throwOnMissingSubKey: false);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private IntegrationContext Context(bool fakeRegister = true, string? roaming = "") => new(
        Path.Combine(_root, "data"), IntegrationRoot, Local, roaming == "" ? Roaming : roaming,
        fakeRegister ? (browser, id, _) => { _calls.Add((browser, id)); return Task.CompletedTask; } : null)
    { RegistryRoot = _registryRoot };

    private static void WriteJson(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value));
    }

    private string ChromiumProfile(string browser, string profile = "Default") => browser switch
    {
        "Chrome" => Path.Combine(Local, "Google", "Chrome", "User Data", profile),
        "Edge" => Path.Combine(Local, "Microsoft", "Edge", "User Data", profile),
        "Brave" => Path.Combine(Local, "BraveSoftware", "Brave-Browser", "User Data", profile),
        _ => throw new ArgumentException(browser),
    };

    private static object Settings(string id, object entry) => new { extensions = new { settings = new Dictionary<string, object> { [id] = entry } } };

    [Fact]
    public void DistinctNativeHostRootsExceptOperaAndBraveShareChrome()
    {
        Assert.Equal(@"Google\Chrome", BrowserIntegration.RegistryKey("Chrome"));
        Assert.Equal(@"Google\Chrome", BrowserIntegration.RegistryKey("Opera"));
        Assert.Equal(@"Microsoft\Edge", BrowserIntegration.RegistryKey("Edge"));
        // Brave on Windows reads Chrome's NativeMessagingHosts key, not its own.
        Assert.Equal(@"Google\Chrome", BrowserIntegration.RegistryKey("Brave"));
        Assert.Equal("Mozilla", BrowserIntegration.RegistryKey("Firefox"));
        Assert.Contains("Choose Chrome, Edge, Brave, Opera, or Firefox", Assert.Throws<InvalidOperationException>(() => BrowserIntegration.RegistryKey("Unknown")).Message);
    }

    [Fact]
    public async Task DiscoveryConnectsEveryChromiumBrowserAndProfile()
    {
        var ids = new Dictionary<string, string> { ["Chrome"] = new('a', 32), ["Edge"] = new('b', 32), ["Brave"] = new('c', 32), ["Opera"] = new('d', 32) };
        foreach (var browser in new[] { "Chrome", "Edge", "Brave" })
            WriteJson(Path.Combine(ChromiumProfile(browser), "Preferences"), Settings(ids[browser], new { path = Extension }));
        WriteJson(Path.Combine(Roaming, "Opera Software", "Opera Stable", "Preferences"), Settings(ids["Opera"], new { path = Extension }));

        var result = await BrowserIntegration.ConnectInstalledBrowsersAsync(Context(), includeSetupState: false);

        Assert.Equal(["Chrome", "Edge", "Brave", "Opera"], result.Select(r => r.Browser));
        Assert.Equal(ids, _calls.ToDictionary(c => c.Browser, c => c.ExtensionId));
    }

    [Fact]
    public async Task PublishedExtensionDiscoveredButDisabledIgnored()
    {
        var prefs = Path.Combine(ChromiumProfile("Chrome"), "Preferences");
        var id = BrowserIntegration.ExtensionId;
        var relative = id + "/0.1.1_0";
        WriteJson(prefs, Settings(id, new { path = relative, state = 1 }));
        Assert.Equal([new BrowserScan("Chrome", true, 1)], await BrowserIntegration.ConnectInstalledBrowsersAsync(Context(roaming: null), false));
        Assert.Equal([("Chrome", id)], _calls);

        foreach (var entry in new object[]
        {
            new { path = relative, state = 0 }, new { path = relative, state = 1, disable_reasons = new[] { 1 } },
            new { path = Extension, state = 0 }, new { path = relative, state = 1, disable_reasons = 1 },
        })
        {
            WriteJson(prefs, Settings(id, entry));
            Assert.Empty(await BrowserIntegration.ConnectInstalledBrowsersAsync(Context(roaming: null), false));
        }
    }

    [Fact]
    public async Task FirefoxAddonRegistersFixedIdentity()
    {
        WriteJson(Path.Combine(Roaming, "Mozilla", "Firefox", "Profiles", "profile.default", "extensions.json"),
            new { addons = new[] { new { id = "awesome-downloader@morluto.local", active = true, appDisabled = false } } });

        Assert.Equal([new BrowserScan("Firefox", true, 1)], await BrowserIntegration.ConnectInstalledBrowsersAsync(Context(), false));
        Assert.Equal([("Firefox", "awesome-downloader@morluto.local")], _calls);
    }

    [Fact]
    public async Task StoreInstallsConnectWithoutLegacyState()
    {
        var id = BrowserIntegration.ExtensionId;
        foreach (var (browser, reasons) in new[] { ("Chrome", Array.Empty<int>()), ("Edge", [8192]), ("Brave", [1]) })
            WriteJson(Path.Combine(ChromiumProfile(browser), "Secure Preferences"),
                Settings(id, new { path = id + "/0.1.1_0", manifest = new { version = "0.1.1" }, disable_reasons = reasons }));

        var result = await BrowserIntegration.ConnectInstalledBrowsersAsync(Context(roaming: null), includeSetupState: true);

        Assert.Equal([new BrowserScan("Chrome", true, 1), new BrowserScan("Edge", false, 0, "approval"), new BrowserScan("Brave", false, 0, "disabled")], result);
        Assert.Equal([("Chrome", id)], _calls);
    }

    [Fact]
    public async Task RemovedTombstoneOverridesStalePreferences()
    {
        var id = BrowserIntegration.ExtensionId;
        var profile = ChromiumProfile("Chrome");
        Directory.CreateDirectory(profile);
        var regular = JsonSerializer.Serialize(new { extensions = new { settings = new Dictionary<string, object> { [id] = new { state = 1, path = id + "/0.1.1_0" } }, external_uninstalls = new[] { id } } });
        var secure = JsonSerializer.Serialize(Settings(id, new { }));
        File.WriteAllText(Path.Combine(profile, "Preferences"), regular);
        File.WriteAllText(Path.Combine(profile, "Secure Preferences"), secure);

        Assert.Equal([new BrowserScan("Chrome", false, 0, "removed")], await BrowserIntegration.ConnectInstalledBrowsersAsync(Context(roaming: null), true));
        Assert.Empty(_calls);
        Assert.Equal(regular, File.ReadAllText(Path.Combine(profile, "Preferences")));
        Assert.Equal(secure, File.ReadAllText(Path.Combine(profile, "Secure Preferences")));
    }

    [Fact]
    public void BrowserSetupUsesInternalExtensionsAddress()
    {
        Assert.Equal("chrome://extensions/", BrowserIntegration.ExtensionPage("Chrome"));
        Assert.Equal("edge://extensions/", BrowserIntegration.ExtensionPage("Edge"));
        Assert.Equal("brave://extensions/", BrowserIntegration.ExtensionPage("Brave"));
        Assert.Equal("opera://extensions/", BrowserIntegration.ExtensionPage("Opera"));
        Assert.Equal("about:debugging#/runtime/this-firefox", BrowserIntegration.ExtensionPage("Firefox"));
    }

    [Fact]
    public void BrowserDiscoveryHandlesPerUserAndSystemLocations()
    {
        var chrome = Path.Combine(_root, "local", "Google", "Chrome", "Application", "chrome.exe");
        var firefox = Path.Combine(_root, "programs", "Mozilla Firefox", "firefox.exe");
        foreach (var file in new[] { chrome, firefox })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "");
        }
        var env = new Dictionary<string, string> { ["LOCALAPPDATA"] = Path.Combine(_root, "local"), ["ProgramFiles"] = Path.Combine(_root, "programs") };
        string? Env(string name) => env.GetValueOrDefault(name);

        Assert.Equal(chrome, BrowserIntegration.FindBrowserExecutable("Chrome", Env));
        Assert.Equal(firefox, BrowserIntegration.FindBrowserExecutable("Firefox", Env));
        Assert.Null(BrowserIntegration.FindBrowserExecutable("Brave", Env));
    }

    [Fact]
    public void ColdStartDoesNotOverwriteIdenticalRunningConnector()
    {
        var source = Path.Combine(_root, "source.exe");
        var target = Path.Combine(_root, "target.exe");
        File.WriteAllText(source, "connector-v1");
        Assert.True(BrowserIntegration.CopyIfChanged(source, target));
        File.WriteAllText(target, "connector-v1");
        Assert.False(BrowserIntegration.CopyIfChanged(source, target));
        File.WriteAllText(source, "connector-v2");
        Assert.True(BrowserIntegration.CopyIfChanged(source, target));
        Assert.True(BrowserIntegration.CopyIfChanged(_root, Path.Combine(_root, "new")));
    }

    [Fact]
    public async Task RegisterWritesManifestAndRegistryUnderTestRoot()
    {
        var ctx = Context(fakeRegister: false);
        var connector = Path.Combine(IntegrationRoot, "integration", "native-host.exe");
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() => BrowserIntegration.RegisterBrowserAsync("Chrome", new string('a', 32), ctx));
        Assert.Equal($"The browser connector is missing: {connector}", missing.Message);
        Assert.Contains("Copy the extension ID", (await Assert.ThrowsAsync<InvalidOperationException>(() => BrowserIntegration.RegisterBrowserAsync("Chrome", "nope", ctx))).Message);

        Directory.CreateDirectory(Path.GetDirectoryName(connector)!);
        File.WriteAllText(connector, "placeholder");
        var first = await BrowserIntegration.RegisterBrowserAsync("Chrome", new string('a', 32), ctx);
        var second = await BrowserIntegration.RegisterBrowserAsync("Opera", new string('b', 32), ctx);
        var third = await BrowserIntegration.RegisterBrowserAsync("Brave", new string('c', 32), ctx);

        Assert.True(first.Ok);
        Assert.Equal(first.ManifestPath, second.ManifestPath);
        Assert.Equal(first.ManifestPath, third.ManifestPath);
        var manifest = JsonNode.Parse(File.ReadAllText(first.ManifestPath))!;
        Assert.Equal("com.awesome.downloader", manifest["name"]!.GetValue<string>());
        Assert.Equal(connector, manifest["path"]!.GetValue<string>());
        Assert.Equal([$"chrome-extension://{new string('a', 32)}/", $"chrome-extension://{new string('b', 32)}/", $"chrome-extension://{new string('c', 32)}/"],
            manifest["allowed_origins"]!.AsArray().Select(o => o!.GetValue<string>()));
        using (var key = Registry.CurrentUser.OpenSubKey($@"{_registryRoot}\Google\Chrome\NativeMessagingHosts\com.awesome.downloader"))
            Assert.Equal(first.ManifestPath, key?.GetValue(""));
        // The changed manifest was backed up before it was replaced.
        Assert.NotEmpty(Directory.GetFiles(Path.GetDirectoryName(first.ManifestPath)!, "Chrome.json.*.bak"));
    }
}
