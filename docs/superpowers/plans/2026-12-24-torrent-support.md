# Torrent Support Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Download and seed torrents inside Awesome Downloader, blended into the existing window, so qBittorrent is no longer needed.

**Architecture:** A new `TorrentEngine` in `AwesomeDownloader.Core` wraps the MonoTorrent library and keeps its own state in `torrents.json`. `BackendHost` owns it beside `DownloadEngine`, adds `torrents` and `torrentSettings` to the snapshot, and dispatches five new commands. The app shows each torrent in the existing list by projecting it onto the existing `Download` record, and adds an add-torrent window, a details pane and an Options section.

**Tech Stack:** .NET 10 (`net10.0-windows10.0.19041.0`), WinUI 3 (Windows App SDK 2.7.0), MonoTorrent (NuGet, version pinned by Task 0), xUnit v3, NSIS.

**Spec:** `docs/superpowers/specs/2026-12-24-torrent-support-design.md`. Read it before any task. Where this plan and the spec disagree, the spec wins; stop and report.

## Global Constraints

- Code is edited in WSL. Every `dotnet` command runs through `scripts/win.sh "<command>"` with `WIN_ROOT` set to a folder of this worktree's own, for example `WIN_ROOT='C:\Users\<you>\dev\ad-torrents'`. The Windows side has no Node; run `npm test` in WSL.
- `app/Directory.Build.props` applies: warnings are errors and nullable is enabled.
- `DownloadEngine*.cs` and `DownloadState.cs` are not modified. `HistoryStore.WriteAtomicAsync` is reused as is. `history.json` keeps its shape.
- The snapshot's existing keys (`downloads`, `settings`, `integration`) keep their exact content. Changes to `Protocol.cs` and `Format.cs` are additive: new optional record parameters go last with a default, and no existing method changes its result for a non-torrent `Download`.
- No torrent starts without the user confirming it in the add-torrent window.
- The MonoTorrent `ClientEngine` is never created while every torrent is `paused`, `completed`, `error` or `scheduled` for the future.
- Nothing may need administrator rights.
- Tests run without internet: DHT, peer exchange, local discovery and port forwarding are off in every test, and peers connect over loopback.
- New Core types are `internal` unless the app needs them; records in `Protocol.cs` are `public`.
- User-facing text is plain English. Status labels and messages in this plan are exact copy.
- SonarQube, as the owner's global instructions require: before Task 1, take the `analyze_code_snippet` baseline for every existing file this plan modifies (find the project key with `search_my_sonarqube_projects`). In Task 13, re-analyse every changed and new file, diff by rule and line, and clear everything new. Never upload a scan.
- Commit after each task with the message the task gives. Do not push.

## Review Focus

1. **The same torrent added twice** (same info hash, by magnet then by file, or re-clicked in the browser). Expected: no second row, and the message "This torrent is already in the list." Test: Task 4 `AddingTheSameTorrentTwiceIsRejected`.
2. **`torrents.json` is corrupt or unreadable at start.** Expected: file downloads work exactly as before, the file is left untouched, torrent commands fail with a clear message, and the user is told once. Test: Task 6 `CorruptTorrentStateDoesNotStopFileDownloads`.
3. **A file that is not a torrent, or a malformed magnet link,** arrives from the browser, Explorer or the add box. Expected: "This is not a valid torrent file." or "This is not a valid magnet link.", and nothing is added. Test: Task 2 `InvalidSourcesAreRejected`.
4. **A torrent whose file paths try to leave the save folder** (`..\..\Startup\x.exe`, an absolute path, a drive letter). Expected: rejected at inspection with "This torrent contains unsafe file paths." Test: Task 2 `UnsafeFilePathsAreRejected`.
5. **The save folder is gone when a torrent starts or resumes** (USB drive unplugged, folder replaced by a file). Expected: that torrent becomes `error` with the reason, the others carry on, and Resume retries it. Test: Task 4 `MissingSaveFolderFailsOnlyThatTorrent`.

---

## File Structure

| File | Responsibility |
| --- | --- |
| `app/AwesomeDownloader.Core/Backend/TorrentOptions.cs` (new) | Torrent settings and patch validation |
| `app/AwesomeDownloader.Core/Backend/TorrentSource.cs` (new) | Parse and vet a magnet link or `.torrent` file; parse a blocklist |
| `app/AwesomeDownloader.Core/Backend/TorrentRecord.cs` (new) | One saved torrent, and `TorrentStore` for `torrents.json` |
| `app/AwesomeDownloader.Core/Backend/TorrentEngine.cs` (new) | Lifecycle, lazy start, queue, seeding rule, snapshot |
| `app/AwesomeDownloader.Core/Backend/TorrentEngine.Actions.cs` (new) | Per-torrent actions, details, applying options |
| `app/AwesomeDownloader.Core/Backend/Backend.cs` | Own the engine, dispatch, snapshot, shutdown |
| `app/AwesomeDownloader.Core/Protocol.cs` | Torrent records; optional additions to `Snapshot` and `Download` |
| `app/AwesomeDownloader.Core/TorrentView.cs` (new) | Project a torrent onto `Download`; list labels |
| `app/AwesomeDownloader.Core/Format.cs`, `AddForm.cs` | Torrent statuses and filters; `magnet:` in the add box |
| `app/AwesomeDownloader.Core/TorrentRegistration.cs` (new) | `magnet:` and `.torrent` registration in HKCU; command-line parsing |
| `app/AwesomeDownloader/Windows/AddTorrentWindow.xaml(.cs)` (new) | The add-torrent window |
| `app/AwesomeDownloader/TorrentDetailsPane.xaml(.cs)` (new) | The tabbed details pane |
| `app/AwesomeDownloader/Windows/MainWindow.xaml(.cs)`, `DownloadRow.cs` | Blended list, sidebar group, columns, context menu |
| `app/AwesomeDownloader/Windows/AddWindow.xaml(.cs)`, `OptionsWindow.xaml(.cs)`, `App.xaml.cs`, `Program.cs` | Routing, settings section, activation, `.torrent` handoff |
| `build/installer.nsi` | Remove the registration on uninstall |
| `app/AwesomeDownloader.Core.Tests/Backend/Torrent*.cs`, `TorrentViewTests.cs`, `TorrentRegistrationTests.cs` (new) | Tests |

## Shared Contracts

Every task uses these names. Task 2 adds these records to `Protocol.cs`; Task 6 adds them to the snapshot.

```csharp
public sealed record TorrentInfo(
    string Id, string Name, string? Magnet, string Directory, string? Path, string Category, string Status,
    long Size, long Downloaded, long Uploaded, double DownSpeed, double UpSpeed, int Seeds, int Peers, double Ratio,
    bool Sequential, string? Error, DateTimeOffset? CreatedAt, DateTimeOffset? CompletedAt, DateTimeOffset? ScheduledAt);

public sealed record TorrentFileInfo(int Index, string Path, long Size, long Downloaded, string Priority);
public sealed record TorrentPeerInfo(string Address, string Client, double Progress, double DownSpeed, double UpSpeed, bool Encrypted);
public sealed record TorrentTrackerInfo(string Url, string Status, int Seeds, int Peers, DateTimeOffset? NextAnnounce, bool Editable);
public sealed record TorrentDetails(string InfoHash, long TotalSize, double ActiveSeconds, bool Private,
    IReadOnlyList<TorrentFileInfo> Files, IReadOnlyList<TorrentPeerInfo> Peers, IReadOnlyList<TorrentTrackerInfo> Trackers);
public sealed record TorrentInspection(string Token, string Name, bool Ready, string Category, IReadOnlyList<TorrentFileInfo> Files);
public sealed record TorrentSettings(
    int MaxActive, int DownloadLimitKbps, int UploadLimitKbps, double StopRatio, int StopMinutes, int Port, bool PortForwarding,
    bool Dht, bool PeerExchange, bool LocalDiscovery, string Encryption, string BlocklistPath, bool HandleLinks, bool OpenDownloadedTorrents);
```

- **Statuses:** `scheduled`, `queued`, `metadata`, `checking`, `downloading`, `seeding`, `paused`, `completed`, `error`.
- **Priorities:** `skip`, `normal`, `high`.
- **Encryption:** `prefer`, `require`, `disable`.
- **`Size`** is the total of files whose priority is not `skip`. **`Ratio`** is `Uploaded / Size`, or 0 when `Size` is 0.
- **Backend commands** (camelCase JSON, like the existing ones):

| Method | Parameters | Returns |
| --- | --- | --- |
| `torrentInspect` | `{ source }` (magnet link or absolute `.torrent` path) or `{ token }` to poll | `TorrentInspection` |
| `torrentAdd` | `{ token, directory, category?, priorities?: string[], sequential?: bool, scheduledAt?: string, queueOnly?: bool }` | the id (equal to the token) |
| `torrentAction` | `{ id, action, ... }` with `action` one of `resume`, `pause`, `discard` (unconfirmed inspections only), `remove` (`deleteData: bool`), `recheck`, `move` (`directory`), `sequential` (`enabled: bool`), `priorities` (`priorities: string[]`), `addTracker` (`url`), `removeTracker` (`url`), `editTracker` (`url`, `newUrl`) | nothing |
| `torrentDetails` | `{ id }` | `TorrentDetails` |
| `torrentSettings` | a patch object | `TorrentSettings` |

---

### Task 0: Spike and gate (thrown away)

**Files:** none committed except the findings block at the end of this plan.

- [ ] **Step 1:** In the scratchpad, create a console project targeting `net10.0-windows10.0.19041.0` that references the latest stable MonoTorrent from NuGet. Run it through `scripts/win.sh`.
- [ ] **Step 2:** Confirm each item by running code, and record the exact type and member names:
  1. Fetch a magnet link's metadata without starting the download (expected `ClientEngine.DownloadMetadataAsync`), and load the result as a `Torrent`.
  2. Create a torrent from a folder with `TorrentCreator`; seed it from one `ClientEngine` and download it with another over loopback by handing the downloader the seeder's endpoint directly, with DHT, peer exchange, local discovery and port forwarding off.
  3. Sequential download on and off for a running torrent.
  4. Per-file priority, including do-not-download, changed while running.
  5. Ban an IPv4 range so a peer inside it is refused.
  6. Add and remove a tracker on a running torrent; read each tracker's status, seed and peer counts and next announce time.
  7. `MoveFilesAsync` to a new folder, then resume.
  8. `HashCheckAsync`.
  9. Save fast-resume data for a running torrent on demand, kill the process, restart, and see no full re-check.
  10. Change the global download and upload rate limits and the allowed encryption on a live engine.
  11. Per-peer client name, progress, speeds and whether the connection is encrypted.
  12. What happens when the listen port is already taken.
  13. `dotnet publish app/AwesomeDownloader -c Release` with the package added to Core still succeeds (ReadyToRun on, trimming off) with zero warnings.
- [ ] **Step 3:** Fill in "Spike findings" at the end of this plan: the pinned version, the member names for items 1 to 12, and the package's license and its dependencies' licenses.
- [ ] **Step 4: Gate.** If any of items 1 to 10 cannot be done, stop and report to the owner. Do not start Task 1. Item 11 fields that are unavailable show as blank; item 12 only informs Task 4.
- [ ] **Step 5:** Delete the spike project. Commit only this plan: `docs: record MonoTorrent spike findings`.

---

### Task 1: Torrent options

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/TorrentOptions.cs`
- Test: `app/AwesomeDownloader.Core.Tests/Backend/TorrentOptionsTests.cs`

**Interfaces:**
- Produces: `internal sealed class TorrentOptions` with settable properties matching `TorrentSettings` in Shared Contracts; `static TorrentOptions Defaults()`; `TorrentOptions Clone()`; `static TorrentOptions Validate(TorrentOptions current, JsonElement patch)`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void DefaultsMatchTheSpec()
{
    var o = TorrentOptions.Defaults();
    Assert.Equal((3, 0, 0, 1.0, 0), (o.MaxActive, o.DownloadLimitKbps, o.UploadLimitKbps, o.StopRatio, o.StopMinutes));
    Assert.InRange(o.Port, 49152, 65535);
    Assert.True(o.PortForwarding && o.Dht && o.PeerExchange && o.LocalDiscovery && o.HandleLinks && o.OpenDownloadedTorrents);
    Assert.Equal(("prefer", ""), (o.Encryption, o.BlocklistPath));
}

[Fact] public void PatchChangesOnlyNamedKeys()   // {"uploadLimitKbps":50} leaves every other property equal to current

[Theory]
[InlineData("""{"maxActive":0}""", "Invalid maxActive.")]
[InlineData("""{"maxActive":17}""", "Invalid maxActive.")]
[InlineData("""{"uploadLimitKbps":-1}""", "Invalid uploadLimitKbps.")]
[InlineData("""{"downloadLimitKbps":1048577}""", "Invalid downloadLimitKbps.")]
[InlineData("""{"stopRatio":-0.1}""", "Invalid stopRatio.")]
[InlineData("""{"stopRatio":100.1}""", "Invalid stopRatio.")]
[InlineData("""{"stopMinutes":525601}""", "Invalid stopMinutes.")]
[InlineData("""{"port":1023}""", "Invalid port.")]
[InlineData("""{"port":65536}""", "Invalid port.")]
[InlineData("""{"encryption":"always"}""", "Invalid encryption.")]
[InlineData("""{"dht":"yes"}""", "Invalid dht.")]
[InlineData("""{"blocklistPath":"relative.txt"}""", "Choose an existing blocklist file.")]
public void InvalidPatchesThrow(string patch, string message)   // InvalidOperationException with exactly this message

[Fact] public void MissingBlocklistFileThrowsAndEmptyClears()   // absolute path that does not exist throws; "" is accepted
```

- [ ] **Step 2:** Run `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release --filter TorrentOptionsTests"`. Expected: compile failure, `TorrentOptions` not found.
- [ ] **Step 3:** Implement. Ranges: `maxActive` 1–16; both limits 0–1048576; `stopRatio` 0–100 (0 = no ratio rule); `stopMinutes` 0–525600 (0 = no time rule); `port` 1024–65535. `Defaults()` picks the port with `Random.Shared.Next(49152, 65536)`. Follow the coercion and error style of `EngineSettings.Validate` in `DownloadState.cs`; copy its two small private helpers rather than changing that file.
- [ ] **Step 4:** Run the same command. Expected: all pass.
- [ ] **Step 5:** `git commit -m "feat(core): add torrent options and validation"`

---

### Task 2: Torrent sources and blocklist parsing

**Files:**
- Modify: `app/AwesomeDownloader.Core/AwesomeDownloader.Core.csproj` (add the MonoTorrent `PackageReference` at the version in Spike findings)
- Modify: `app/AwesomeDownloader.Core/Protocol.cs` (add every record in Shared Contracts; change no existing record)
- Create: `app/AwesomeDownloader.Core/Backend/TorrentSource.cs`
- Create: `app/AwesomeDownloader.Core.Tests/Backend/TorrentFixture.cs`
- Test: `app/AwesomeDownloader.Core.Tests/Backend/TorrentSourceTests.cs`

**Interfaces:**
- Produces:
  - `internal sealed record TorrentSource(string InfoHash, string Name, string? Magnet, byte[]? Metadata)` where `Metadata` is the `.torrent` bytes, null for a magnet link whose metadata is not fetched yet.
  - `internal static TorrentSource TorrentSource.Parse(string source)` for a `magnet:` link or an absolute path.
  - `internal static IReadOnlyList<TorrentFileInfo> TorrentSource.Files(byte[] metadata)` giving index, relative path, size, `Downloaded` 0 and priority `normal`; throws on unsafe paths.
  - `internal static List<(IPAddress Start, IPAddress End)> Blocklist.Parse(IEnumerable<string> lines)`.
  - Test helper `TorrentFixture.Create(string root, params (string Path, int Bytes)[] files)` returning `(string TorrentPath, string DataDirectory, string InfoHash)`, built with the `TorrentCreator` call from Spike findings, with deterministic file content.
  - Test helper `TorrentFixture.WithFilePath(string torrentPath, string newRelativePath)` that rewrites the first file's path in the bencoded metadata and returns the new file's path.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void ParsesATorrentFile()        // Name, 40-hex lower-case InfoHash, Metadata non-null, Magnet null
[Fact] public void ParsesAMagnetLink()         // "magnet:?xt=urn:btih:<40 hex>&dn=My%20File" -> Name "My File", Metadata null, Magnet kept
[Fact] public void MagnetWithoutANameUsesTheHash()   // Name == InfoHash

[Theory]
[InlineData("magnet:?dn=nohash", "This is not a valid magnet link.")]
[InlineData("magnet:?xt=urn:btih:zzzz", "This is not a valid magnet link.")]
public void InvalidSourcesAreRejected(string source, string message)
// plus: a 0-byte file, a JPEG renamed to .torrent, and a missing path each throw
// InvalidOperationException("This is not a valid torrent file.")

[Theory]
[InlineData(@"..\..\Startup\x.exe")]
[InlineData(@"C:\Windows\x.exe")]
[InlineData(@"\\server\share\x.exe")]
[InlineData("ok/../../x.exe")]
public void UnsafeFilePathsAreRejected(string path)
// TorrentSource.Files(File.ReadAllBytes(TorrentFixture.WithFilePath(t, path)))
// throws InvalidOperationException("This torrent contains unsafe file paths.")

[Fact] public void FilesListsEveryFileWithItsSize()   // two files -> indexes 0,1, sizes as created, priority "normal"

[Fact] public void BlocklistParsesRangesAndSkipsJunk()
// lines: "Bad guys:1.2.3.0-1.2.3.255", "# comment", "", "nonsense", "x:9.9.9.9-9.9.9.1" (end before start), "v6:::1-::2"
// -> exactly one range, 1.2.3.0 to 1.2.3.255
```

- [ ] **Step 2:** Run with `--filter TorrentSourceTests`. Expected: compile failure.
- [ ] **Step 3:** Implement. A path is unsafe when it is rooted, contains a `..` segment, or contains `:`. Check after normalising `/` to `\`. A file larger than 10 MiB is rejected as "This is not a valid torrent file." without being parsed. The blocklist is IPv4 only; the name is everything before the last `:`.
- [ ] **Step 4:** Run. Expected: all pass. Also run the whole suite once to confirm the new package breaks nothing: `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release"`.
- [ ] **Step 5:** `git commit -m "feat(core): parse and vet torrent sources and blocklists"`

---

### Task 3: Torrent records and the state file

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/TorrentRecord.cs`
- Test: `app/AwesomeDownloader.Core.Tests/Backend/TorrentStoreTests.cs`

**Interfaces:**
- Produces:
  - `internal sealed class TorrentRecord` with `Id`, `InfoHash`, `Name`, `Magnet`, `Directory`, `Category` (default `"Other"`), `Status` (default `"queued"`), `Sequential`, `ForcedSeed`, `List<string> Priorities`, `List<string> AddedTrackers`, `List<string> RemovedTrackers`, `ScheduledAt`, `CreatedAt`, `CompletedAt` (ISO strings, as `DownloadState` uses), `long Size`, `Downloaded`, `Uploaded`, `double SeedingSeconds`, `ActiveSeconds`, `string? Error`. Not serialised: `bool Pending` (an inspection the user has not confirmed).
  - `internal static class TorrentStore` with `Task<(JsonElement? Options, List<TorrentRecord> Torrents)> LoadAsync(string path)` and `Task SaveAsync(string path, TorrentOptions options, IReadOnlyList<TorrentRecord> torrents)`.
  - The `.torrent` bytes for a record live at `<dataDir>/torrent-cache/store/<InfoHash>.torrent`, exposed as `TorrentStore.MetadataPath(string dataDirectory, string infoHash)`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task RoundTripsOptionsAndRecords()      // every serialised property survives; Pending is absent from the JSON text
[Fact] public async Task MissingFileLoadsEmpty()            // (null, [])
[Fact] public async Task StatusesSurviveALoadUnchanged()    // "downloading" and "seeding" load as "downloading" and "seeding"
[Fact] public async Task PendingRecordsAreNeverSaved()      // a record with Pending = true is not in the file
[Fact] public async Task CorruptFileThrowsAndIsLeftAlone()
// content "{not json" -> InvalidOperationException whose message starts "Could not load torrents: "; file bytes unchanged
```

- [ ] **Step 2:** Run with `--filter TorrentStoreTests`. Expected: compile failure.
- [ ] **Step 3:** Implement. The document is `{ "version": 1, "settings": {...}, "torrents": [...] }`, written with `HistoryStore.WriteAtomicAsync` and web-default, indented JSON. Unlike `HistoryStore`, statuses are not rewritten on load.
- [ ] **Step 4:** Run. Expected: all pass.
- [ ] **Step 5:** `git commit -m "feat(core): persist torrents in torrents.json"`

---

### Task 4: The torrent engine

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/TorrentEngine.cs`
- Modify: `app/AwesomeDownloader.Core.Tests/Backend/TorrentFixture.cs`
- Test: `app/AwesomeDownloader.Core.Tests/Backend/TorrentEngineTests.cs`

**Interfaces:**
- Consumes: `TorrentOptions`, `TorrentSource`, `TorrentRecord`, `TorrentStore`.
- Produces, on `internal sealed partial class TorrentEngine : IAsyncDisposable`:
  - `static Task<TorrentEngine> StartAsync(string dataDirectory, TimeSpan? tick = null)` (tick defaults to 1 second)
  - `event Action? Changed`, `event Action<TorrentRecord>? Completed`
  - `TorrentOptions Options { get; }`, `bool IsRunning { get; }` (the MonoTorrent engine exists), `int? ListenPort { get; }`
  - `IReadOnlyList<TorrentInfo> Snapshot()` (never includes `Pending` records)
  - `Task<TorrentInspection> InspectAsync(JsonElement p)`, `Task<string> AddAsync(JsonElement p)`
  - `Task ActionAsync(string id, string action, JsonElement p)` handling `resume` and `pause` in this task
  - `internal Task ConnectPeerAsync(string id, IPEndPoint peer)` for tests
  - Fixture additions: `TorrentFixture.Offline` (the options patch `{"dht":false,"peerExchange":false,"localDiscovery":false,"portForwarding":false}`), `StartEngine(string dataDir)` (starts with `tick` 100 ms and applies `Offline`), `Seed(engine, torrentPath, dataDirectory)` (inspect, add, wait for `seeding`), `Download(engine, torrentPath, directory, seeder)` (inspect, add, connect to the seeder), and `WaitFor(engine, id, status, seconds = 30)`.

**Behaviour the tests pin (from the spec):**
- **Inspection.** `InspectAsync({source})` creates a `Pending` record and returns its token. A `.torrent` is `Ready` at once. A magnet link returns `Ready: false`, fetches metadata in the background, and `InspectAsync({token})` reports `Ready: true` with the files once it has them. `Category` is `Names.CategoryFor` of the largest file. An unknown token throws "This torrent is no longer available."
- **Add.** `AddAsync` requires a ready token and an absolute `directory`, clears `Pending`, saves, and sets `queued`, or `paused` when `queueOnly`, or `scheduled` when `scheduledAt` is in the future.
- **Tick.** A due `scheduled` torrent becomes `queued`. A `queued` torrent starts while fewer than `MaxActive` are in `metadata`, `checking` or `downloading`. Statistics refresh. A torrent reaching 100% from `downloading` sets `CompletedAt`, raises `Completed` and becomes `seeding`. A torrent already complete after its first check becomes `seeding` with no `Completed` event.
- **Seeding rule.** A `seeding` torrent that is not `ForcedSeed` becomes `completed` when `StopRatio > 0 && Ratio >= StopRatio`, or `StopMinutes > 0 && SeedingSeconds >= StopMinutes * 60`.
- **Pause and resume.** `pause` makes a `seeding` torrent `completed` and any other unfinished one `paused`. `resume` makes a `completed` torrent `seeding` with `ForcedSeed = true`, and a `paused`, `error` or `scheduled` one `queued`.
- **Lazy start.** `IsRunning` is false after `StartAsync` unless a record is `queued`, `metadata`, `checking`, `downloading` or `seeding`. It becomes true at the first inspection or resume.
- **Restart.** Records keep their status across `DisposeAsync` and a new `StartAsync`; active ones are re-registered and carry on.
- **Checkpoint.** Fast-resume data is saved for every running torrent every 60 seconds and on dispose; `torrents.json` is saved on every status change and every 60 seconds.
- **Port.** If the listen port is taken, the engine retries once on a random port and keeps `Options.Port` unchanged.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task EngineStaysOffUntilATorrentIsActive()
// fresh data dir -> IsRunning false, ListenPort null; after loading a state file holding only
// "paused", "completed", "error" and future "scheduled" records -> still false

[Fact] public async Task DownloadsATorrentFromALoopbackSeeder()
// two engines; downloader reaches "seeding"; file bytes equal the seeder's;
// Completed raised exactly once on the downloader and never on the seeder

[Fact] public async Task MagnetInspectionBecomesReadyFromAPeer()
// InspectAsync({source: magnet}) -> Ready false; after ConnectPeerAsync(token, seeder), polling returns Ready true with the files;
// Snapshot() is empty until AddAsync

[Fact] public async Task NothingStartsBeforeAdd()
// after InspectAsync of a .torrent and 1 s of ticks: Snapshot() empty and no file exists under any download folder

[Fact] public async Task AddingTheSameTorrentTwiceIsRejected()
// second InspectAsync of the same info hash throws InvalidOperationException("This torrent is already in the list.")
// both for an added torrent and for a second pending inspection

[Fact] public async Task QueueOnlyAndScheduledDoNotStart()
// queueOnly -> "paused"; scheduledAt one hour ahead -> "scheduled", IsRunning false;
// scheduledAt 300 ms ahead -> leaves "scheduled" within 2 s

[Fact] public async Task MaxActiveCapsDownloadsButNotSeeding()
// maxActive 1, two torrents with no peers plus one seeding: one "downloading", one "queued", one "seeding"

[Fact] public async Task StopsSeedingAtTheRatio()
// stopRatio 1.0 and a second downloader that takes the whole torrent -> first becomes "completed"

[Fact] public async Task StopsSeedingAfterTheTimeLimit()
// record with SeedingSeconds preset to 59.5 and stopMinutes 1, stopRatio 0 -> "completed" within 3 s

[Fact] public async Task PauseAndResumeFollowTheRules()
// seeding --pause--> completed --resume--> seeding with ForcedSeed (ratio rule no longer stops it)
// downloading --pause--> paused --resume--> queued then downloading

[Fact] public async Task ResumesAfterRestartWithoutAFullRecheck()
// pause a download at > 0%, dispose, start a new engine on the same data dir, resume:
// status never equals "checking" for longer than 2 s on a 64 MiB torrent, and Downloaded does not drop

[Fact] public async Task ActiveTorrentsCarryOnAfterRestart()
// dispose while "seeding" -> new engine reports "seeding" and IsRunning true with no call made

[Fact] public async Task UncleanExitCostsAtMostARecheck()
// copy the data dir while downloading (simulating a kill), start an engine on the copy:
// the torrent finishes and the final bytes equal the seeder's

[Fact] public async Task MissingSaveFolderFailsOnlyThatTorrent()
// one torrent's directory is replaced by a file before resume -> it is "error" with a non-empty Error;
// a second torrent still reaches "seeding"; fixing the folder and resuming clears the error

[Fact] public async Task TakenPortFallsBackToAnother()
// hold a TcpListener on Options.Port, then add a torrent: IsRunning true, ListenPort != Options.Port, torrent not "error"

[Fact] public async Task PrivateTorrentsDoNotUseDhtOrPeerExchange()
// a fixture torrent created private, with dht and peerExchange on: the manager reports both unusable
// (use the member names from Spike findings)
```

- [ ] **Step 2:** Run with `--filter TorrentEngineTests`. Expected: compile failure.
- [ ] **Step 3:** Implement `TorrentEngine.cs` using the member names in Spike findings. Mirror `DownloadEngine`'s shape: one `_gate` lock for the record list, a `Timer` tick, `Changed` raised outside the lock, a save lock around `TorrentStore.SaveAsync`. MonoTorrent's cache directory is `<dataDir>/torrent-cache`. A multi-file torrent is saved in a folder named after the torrent (MonoTorrent's containing-directory default); `TorrentInfo.Path` is that folder, or the file for a single-file torrent. Any exception from a single torrent's start or tick sets that record to `error` with the message and never escapes the tick.
- [ ] **Step 4:** Run. Expected: all pass, three times in a row (`--filter TorrentEngineTests` repeated), since these tests use real sockets.
- [ ] **Step 5:** `git commit -m "feat(core): add the torrent engine"`

---

### Task 5: Torrent actions, details and live options

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/TorrentEngine.Actions.cs`
- Test: `app/AwesomeDownloader.Core.Tests/Backend/TorrentActionTests.cs`

**Interfaces:**
- Consumes: Task 4's engine and fixture.
- Produces: the remaining `ActionAsync` actions from Shared Contracts; `TorrentDetails Details(string id)`; `Task<TorrentOptions> UpdateOptionsAsync(JsonElement patch)`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task RemoveKeepsOrDeletesData()
// remove with deleteData false: record gone, files present, fast-resume and stored .torrent gone;
// remove with deleteData true: files and the torrent's own folder gone, the chosen save directory itself still exists

[Fact] public async Task RemoveOfAPendingInspectionLeavesNothingBehind()

[Fact] public async Task SkippedFilesAreNotDownloaded()
// add with priorities ["normal","skip"]: reaches "seeding", second file absent or empty, Size equals the first file's size

[Fact] public async Task PrioritiesChangeWhileRunning()
// start with ["normal","skip"], then priorities ["normal","normal"] -> status returns to "downloading" and the second file completes

[Fact] public async Task PrioritiesOfTheWrongLengthAreRejected()   // "Invalid priorities."

[Fact] public async Task SequentialCanBeToggled()                  // TorrentInfo.Sequential follows; survives a restart

[Fact] public async Task RecheckFindsCorruption()
// overwrite 1 MiB of a completed file, recheck: passes through "checking", Downloaded drops, then re-downloads to "seeding"

[Fact] public async Task MoveRelocatesDataAndCarriesOn()
// move a seeding torrent: files exist under the new directory and not the old, Directory updated, status "seeding" again

[Fact] public async Task MoveToARelativePathIsRejected()           // "Choose an absolute folder."

[Fact] public async Task TrackersCanBeAddedEditedAndRemoved()
// addTracker "http://127.0.0.1:1/announce" appears in Details().Trackers with Editable true and survives a restart;
// editTracker replaces it; removeTracker removes it; "not a url" -> "Invalid tracker address."

[Fact] public async Task DetailsListFilesPeersAndTrackers()
// while downloading from the seeder: Files has per-file Downloaded > 0, Peers has one entry at 127.0.0.1, InfoHash matches

[Fact] public async Task OptionsApplyToARunningEngine()
// downloadLimitKbps 64 on a 16 MiB download: after 3 s Downloaded is under 512 KiB; setting 0 lets it finish

[Fact] public async Task BlockedPeersAreRefused()
// blocklist file "local:127.0.0.1-127.0.0.1": the downloader never gets a peer and stays at 0 bytes for 3 s;
// clearing blocklistPath lets it finish

[Fact] public async Task RequireEncryptionRefusesPlainPeers()
// seeder "disable", downloader "require": no progress in 3 s; downloader "prefer": completes

[Fact] public async Task ChangingThePortRebindsTheListener()       // ListenPort equals the new Options.Port
```

- [ ] **Step 2:** Run with `--filter TorrentActionTests`. Expected: compile failure.
- [ ] **Step 3:** Implement. `move` stops the torrent, moves, and returns it to its previous status. `editTracker` is remove then add. `Details` adds a non-editable row each for DHT and peer exchange showing their peer counts when those are in use. Encryption maps to the allowed list: `prefer` = RC4 full, RC4 header, plain text; `require` = RC4 full, RC4 header; `disable` = plain text. `UpdateOptionsAsync` validates, saves, and applies to a running engine without restarting torrents where MonoTorrent allows it. An action on an unknown id throws "Torrent not found."
- [ ] **Step 4:** Run. Expected: all pass, three times in a row.
- [ ] **Step 5:** `git commit -m "feat(core): add torrent actions, details and live options"`

---

### Task 6: Backend wiring and protocol

**Files:**
- Modify: `app/AwesomeDownloader.Core/Protocol.cs` (append `IReadOnlyList<TorrentInfo>? Torrents = null, TorrentSettings? TorrentSettings = null` to `Snapshot`)
- Modify: `app/AwesomeDownloader.Core/Backend/Backend.cs` (`StartAsync`, `DispatchAsync`, `SnapshotJson`, `ShutdownCoreAsync`)
- Test: `app/AwesomeDownloader.Core.Tests/Backend/TorrentBackendTests.cs`

**Interfaces:**
- Consumes: `TorrentEngine`.
- Produces: the five backend commands; snapshot keys `torrents` and `torrentSettings`; `BackendHost.Completed` raised for torrents as `new CompletedDownload(id, name, path)`.

- [ ] **Step 1: Write the failing tests** (reuse the `Start` helper pattern from `BackendTests.cs`)

```csharp
[Fact] public async Task SnapshotKeepsExistingKeysAndAddsTorrentKeys()
// with no torrents: top-level keys are exactly downloads, settings, integration, torrents, torrentSettings;
// "downloads" is []; the property names of "settings" and of "integration" equal the lists recorded from the commit
// before this task (hard-code both lists in the test); "torrents" is [] and "torrentSettings.maxActive" is 3;
// and no file named torrents.json or folder named torrent-cache exists in the data dir

[Fact] public async Task TorrentCommandsRoundTrip()
// torrentInspect -> torrentAdd (queueOnly) -> snapshot lists it as "paused" -> torrentDetails -> torrentAction remove -> gone

[Fact] public async Task TorrentSettingsUpdatePersists()           // torrentSettings {"uploadLimitKbps":50}; a restarted host reports 50

[Fact] public async Task CompletedIsRaisedForATorrent()            // loopback download through two hosts; CompletedDownload.Path exists on disk

[Fact] public async Task CorruptTorrentStateDoesNotStopFileDownloads()
// write "{not json" to torrents.json, start the host: an HTTP download added with "add" completes;
// "torrentInspect" throws BackendException starting "Could not load torrents: ";
// ErrorReported fires once after "uiReady" with title "Torrents unavailable"; torrents.json bytes are unchanged

[Fact] public async Task ShutdownStopsTorrentsAndSavesState()      // dispose while seeding; torrents.json then holds "seeding"
```

- [ ] **Step 2:** Run with `--filter TorrentBackendTests`. Expected: compile failure.
- [ ] **Step 3:** Implement. `StartAsync` starts the torrent engine after the download engine; a load failure leaves the host's torrent engine null and queues the error the way `_pendingError` is queued for the bridge (extend it to hold more than one error). `ShutdownCoreAsync` disposes the torrent engine concurrently with the bridge and the download engine. `torrentAction` passes the whole parameter object through.
- [ ] **Step 4:** Run the full suite: `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release"`. Expected: all pass, including every pre-existing test.
- [ ] **Step 5:** `git commit -m "feat(core): expose torrents through the backend"`

---

### Task 7: View helpers for the blended list

**Files:**
- Modify: `app/AwesomeDownloader.Core/Protocol.cs` (append `TorrentInfo? Torrent = null` to `Download`)
- Create: `app/AwesomeDownloader.Core/TorrentView.cs`
- Modify: `app/AwesomeDownloader.Core/Format.cs`, `app/AwesomeDownloader.Core/AddForm.cs`
- Test: `app/AwesomeDownloader.Core.Tests/TorrentViewTests.cs`; extend `FormatTests.cs`, `AddFormTests.cs`

**Interfaces:**
- Produces:
  - `public static Download TorrentView.AsDownload(TorrentInfo t)`: `Kind = "torrent"`, `Filename = t.Name`, `Url = t.Magnet`, `Total = t.Size`, `Downloaded`, `Speed = t.DownSpeed`, `Status`, `Category`, `Directory`, `Path`, `Error`, `CreatedAt`, `ScheduledAt`, `Torrent = t`, `NeedsReview = false`, `Estimated = false`.
  - `public static IReadOnlyList<Download> TorrentView.Merge(Snapshot s)`: downloads followed by projected torrents.
  - `public static string TorrentView.StatusLabel(Download d)`, `string TorrentView.Rate(TorrentInfo t)`, `string TorrentView.Swarm(TorrentInfo t)`, `string TorrentView.RatioLabel(TorrentInfo t)`.
  - `public static bool Format.IsTorrent(Download d)`, `Format.IsFinished(Download d)`, `Format.CanSeedAgain(Download d)`.
  - `public static bool AddForm.IsMagnet(string address)`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void SeedingCountsAsFinished()
// Matches(seeding, "completed", null, "") true; Matches(seeding, "unfinished", null, "") false; "completed" torrent likewise;
// a paused torrent is unfinished

[Fact] public void TorrentFilters()
// "torrents" matches every torrent and no file download;
// "torrentsDownloading" matches queued, metadata, checking, downloading, paused, scheduled and error torrents;
// "torrentsSeeding" matches only seeding

[Fact] public void SharedControlsTreatTorrentsCorrectly()
// CanPause true for metadata, checking, downloading, seeding, queued, scheduled; false for paused, completed, error
// CanResume true for paused, queued, scheduled, error; false for completed and seeding
// CanSeedAgain true only for a completed torrent; false for a completed file download

[Fact] public void ExistingFileDownloadResultsAreUnchanged()
// for each status used in FormatTests today, StatusOf, CanResume, CanPause and Matches return what they did before

[Fact] public void Labels()
// StatusLabel: metadata "Retrieving file list…", checking "Checking…", seeding "Seeding", completed "Complete",
//   downloading "62.00%", paused "Stopped", queued "Queued", scheduled "Scheduled", error "Error"
// Rate: "↓ 4.00 MB/sec ↑ 200.00 KB/sec"; Swarm: "12 / 34"; RatioLabel: "0.50"

[Fact] public void MagnetLinksPassTheAddForm()
// AddForm.Urls("magnet:?xt=urn:btih:<40 hex>\nhttps://a/x", "") returns both;
// ftp://a/x throws "Download addresses must begin with http://, https:// or magnet:."
```

- [ ] **Step 2:** Run with `--filter "TorrentViewTests|FormatTests|AddFormTests"`. Expected: failures, and the one existing `AddFormTests` assertion on the old message needs its text updated to the new one.
- [ ] **Step 3:** Implement. `Format.StatusOf` already maps `error` to `failed`; keep that, so torrent errors show through the existing path. `Matches` uses `IsFinished` in place of the two `completed` comparisons. `CanPause` gains `metadata`, `checking` and `seeding`.
- [ ] **Step 4:** Run the full suite. Expected: all pass.
- [ ] **Step 5:** `git commit -m "feat(core): project torrents onto the download list"`

---

### Task 8: Blended main window

**Files:**
- Modify: `app/AwesomeDownloader/Windows/MainWindow.xaml`, `MainWindow.xaml.cs`, `app/AwesomeDownloader/DownloadRow.cs`, `app/AwesomeDownloader/Windows/SchedulerWindow.xaml.cs` (only if it reads `Snapshot.Downloads` directly)

**Interfaces:**
- Consumes: `TorrentView`, `Format` additions, `torrentAction`.
- Produces: `MainWindow.All` returning `TorrentView.Merge(snapshot)`; `internal static Task MainWindow.RunAction(Download d, string action)` routing torrents to `torrentAction`; an empty `Grid x:Name="DetailsHost"` row under the list for Task 10; `event Action<Download?> MainWindow.PrimaryChanged`.

- [ ] **Step 1: List and sidebar.** `Render`, `Selected`, `Primary`, `BulkAction` and the export use `All`. Add a `Torrents` root node to the tree with children `Downloading` and `Seeding`, mapping to filters `torrents`, `torrentsDownloading`, `torrentsSeeding`. The count text keeps saying "downloads".
- [ ] **Step 2: Columns.** Add three columns to the header and the item template: `Up`, `Seeds / Peers`, `Ratio`. Their width is 0 outside the three torrent filters and 80, 90 and 60 inside them. Bind the widths to one observable object so header and rows change together. `DownloadRow` gains `Up`, `Swarm` and `Ratio` strings, empty for file downloads. For torrents, `DownloadRow.Status` uses `TorrentView.StatusLabel`, `Rate` shows the download speed while downloading and is empty otherwise, and the icon comes from the largest file's extension when known.
- [ ] **Step 3: Shared controls.**
  - `RunAction`: for a torrent, `open` and `reveal` use `d.Path` as today; everything else calls `torrentAction` with `{ id, action }`.
  - `ResumeButton` is also enabled when a selected row satisfies `Format.CanSeedAgain`; `OnResume` sends `resume` for those.
  - `OnRemove`: when the selection contains torrents, the dialog reads "Delete N item(s) from the list?" and has a third button, **Delete with files**, which sends `remove` with `deleteData: true` for the torrents only. File downloads in the same selection are removed from the list as today.
  - `OnRemoveCompleted` needs no change: seeding torrents are not `completed`.
  - Double-click on a torrent: `reveal` when `Format.IsFinished`, otherwise select it so the details pane shows. It never calls `OpenProgressAsync`. `OnDetails` (Properties) does the same for a torrent.
- [ ] **Step 4: Context menu, torrent rows only.** Items: Resume, Stop, Delete, separator, Force re-check, Download in sequential order (a toggle reflecting `Torrent.Sequential`), Set location… (folder picker, then `move`), Open containing folder, Copy magnet link (disabled when `Magnet` is null). A right-click on a file row opens nothing, as today.
- [ ] **Step 5: Build.** `scripts/win.sh "dotnet build app/AwesomeDownloader -c Release"`. Expected: 0 warnings, 0 errors.
- [ ] **Step 6: Check by hand in the running app** (`scripts/win.sh "dotnet run --project app/AwesomeDownloader"`, with the installed app closed). Seed `torrents.json` in a scratch data folder (`AWESOME_DOWNLOADER_DATA_DIR`) with one `paused`, one `completed` and one `error` record, and confirm:
  - they appear under All Downloads, their category, and Unfinished or Finished correctly;
  - the three columns appear only in the Torrents views;
  - Delete Completed removes the `completed` torrent only, and its files stay;
  - a file download's row, buttons, double-click and delete dialog are exactly as in 0.3.0.
- [ ] **Step 7:** `git commit -m "feat(app): show torrents in the download list"`

---

### Task 9: Add-torrent window and add-box routing

**Files:**
- Create: `app/AwesomeDownloader/Windows/AddTorrentWindow.xaml`, `AddTorrentWindow.xaml.cs`
- Modify: `app/AwesomeDownloader/Windows/AddWindow.xaml`, `AddWindow.xaml.cs`, `app/AwesomeDownloader/App.xaml.cs`

**Interfaces:**
- Consumes: `torrentInspect`, `torrentAdd`, `torrentAction remove`, `DownloadForm.PickFolderAsync`, `DownloadForm.CategoryFolder`, `AddForm.ScheduledAt`, `AddForm.IsMagnet`.
- Produces: `public void App.OpenAddTorrent(string source)`: one window per source; a second call with the same source brings the existing window to the front.

- [ ] **Step 1: The window.** It calls `torrentInspect {source}` when it opens. On failure it shows the message in a dialog and closes. It shows:
  - the torrent name;
  - **Save to** with Browse, prefilled with the category folder for the suggested category, else the default folder;
  - **Category**, preselected from `TorrentInspection.Category`; changing it updates Save to the way `AddWindow.OnCategoryChanged` does;
  - a file tree with a checkbox, name and size per file and a tri-state checkbox per folder, all checked at first;
  - "Selected: X of Y";
  - **Download in sequential order**;
  - **Start at** date and time, as in `AddWindow`;
  - buttons **Start**, **Download later**, **Cancel**.
- [ ] **Step 2: Magnet links.** While `Ready` is false the tree area shows "Retrieving file list…" with a progress ring, Start and Download later are disabled, and the window polls `torrentInspect {token}` every second.
- [ ] **Step 3: Confirm and cancel.** Start and Download later call `torrentAdd` with the directory, category, priorities (`skip` for unchecked files, `normal` otherwise), sequential flag, schedule and `queueOnly`. Start is disabled while no file is checked. Cancel, the title-bar close button and app quit all send `torrentAction {id: token, action: "discard"}`. `discard` drops only an unconfirmed inspection, does nothing for a confirmed torrent, and never deletes data. (Changed during execution: the original `remove` with `deleteData: true` could delete a user's files in a race.) After a successful add the main window selects the new row.
- [ ] **Step 4: Add box.** `AddWindow.SubmitAsync` splits the validated addresses: HTTP ones go to `add` exactly as today; each magnet link opens `App.Current.OpenAddTorrent`. A custom file name with any magnet link present throws "A custom file name cannot be used with a magnet link." Add a button **Open torrent file…** beside Paste, with a file picker filtered to `.torrent`, that opens the add-torrent window and closes the Add window.
- [ ] **Step 5: Build,** as in Task 8 Step 5.
- [ ] **Step 6: Check by hand.** Create a torrent with the Task 0 method, then:
  - open its file from the Add window, untick one file, Start: the row appears and that file is never created;
  - Cancel on a second torrent: no row, no files, nothing in `torrents.json`;
  - paste a public magnet link (for example a current Ubuntu ISO): the file list fills in, and cancelling before it fills leaves nothing behind;
  - paste one HTTP address and one magnet link together: the HTTP download starts as today and the add-torrent window opens for the magnet.
- [ ] **Step 7:** `git commit -m "feat(app): add torrents from magnet links and torrent files"`

---

### Task 10: Details pane

**Files:**
- Create: `app/AwesomeDownloader/TorrentDetailsPane.xaml`, `TorrentDetailsPane.xaml.cs`
- Modify: `app/AwesomeDownloader/Windows/MainWindow.xaml`, `MainWindow.xaml.cs`

**Interfaces:**
- Consumes: `DetailsHost`, `PrimaryChanged`, `torrentDetails`, `torrentAction` (`priorities`, `addTracker`, `removeTracker`, `editTracker`).
- Produces: `public void TorrentDetailsPane.Show(Download? torrent)`.

- [ ] **Step 1: Visibility.** The pane shows only while exactly one row is selected and it is a torrent. It has a collapse button; the collapsed state lasts until the app exits. It starts at 180 px high, and the list keeps at least 120 px.
- [ ] **Step 2: Tabs,** in this order: General, Files, Peers, Trackers.
  - **General:** a progress bar, then Save path, Total size, Selected size, Info hash, Downloaded, Uploaded, Ratio, Download speed, Upload speed, Seeds, Peers, Time active, Added on, Completed on, and Error when present. Values come from the snapshot's `TorrentInfo` and from `TorrentDetails`.
  - **Files:** a tree with Name, Size, Progress and a Priority drop-down (Skip, Normal, High). A change sends `priorities` with the full list.
  - **Peers:** Address, Client, Progress, Down speed, Up speed, Encrypted (Yes, No). Unknown values are blank.
  - **Trackers:** Address, Status, Seeds, Peers, Next announce; buttons Add…, Edit…, Remove. Edit and Remove are disabled for rows with `Editable` false and for every row of a private torrent.
- [ ] **Step 3: Polling.** While the pane is visible and not collapsed, it calls `torrentDetails` once a second for the selected torrent and updates rows in place, so scroll position and selection hold. It stops when hidden, collapsed, or the main window is hidden to the tray. A failed poll shows nothing and tries again next second.
- [ ] **Step 4: Build,** as in Task 8 Step 5.
- [ ] **Step 5: Check by hand** with the public magnet link from Task 9:
  - all four tabs fill in while it downloads;
  - setting a file to Skip stops it and lowers Selected size;
  - adding a tracker shows a new row;
  - selecting a file download hides the pane, and selecting two rows hides it;
  - with the window hidden to the tray, `logs\app.log` gains no lines over a minute.
- [ ] **Step 6:** `git commit -m "feat(app): add the torrent details pane"`

---

### Task 11: Torrent options

**Files:**
- Modify: `app/AwesomeDownloader/Windows/OptionsWindow.xaml`, `OptionsWindow.xaml.cs`

**Interfaces:**
- Consumes: `Snapshot.TorrentSettings`, `torrentSettings`.
- Produces: `public void App.SyncTorrentRegistration(bool enabled)`, a stub here that Task 12 fills in.

- [ ] **Step 1:** Add a **Torrents** section under Connection, inside the same scroll area, with these controls and labels:
  - "Maximum active torrents:" (1–16)
  - "Download limit (KB/s, 0 = unlimited):" and "Upload limit (KB/s, 0 = unlimited):"
  - "Stop seeding at ratio (0 = never):" and "Stop seeding after minutes (0 = never):"
  - "Listening port:" (1024–65535) and "Forward the port on my router automatically"
  - "Find peers with DHT", "Exchange peers with other peers", "Find peers on my local network"
  - "Encryption:" with Prefer encryption, Require encryption, Disable encryption
  - "IP blocklist file:" with Browse and Clear
  - "Open magnet links and .torrent files with Awesome Downloader"
  - "Open the add dialog when a .torrent file finishes downloading"
- [ ] **Step 2:** OK saves the existing settings first, exactly as today, then sends one `torrentSettings` patch, then calls `App.Current.SyncTorrentRegistration`. If the torrent patch fails, its message shows in the existing error text and the window stays open. When `Snapshot.TorrentSettings` is null (torrents unavailable), the section is disabled with the note "Torrents are unavailable. See logs\app.log."
- [ ] **Step 3: Build,** as in Task 8 Step 5.
- [ ] **Step 4: Check by hand:** change every control, press OK, reopen: every value is kept. Set an upload limit of 10 on a seeding torrent and see its upload speed fall. Existing options save as before.
- [ ] **Step 5:** `git commit -m "feat(app): add torrent options"`

---

### Task 12: Windows registration, activation and the `.torrent` handoff

**Files:**
- Create: `app/AwesomeDownloader.Core/TorrentRegistration.cs`
- Test: `app/AwesomeDownloader.Core.Tests/TorrentRegistrationTests.cs`
- Modify: `app/AwesomeDownloader/Program.cs` (`ActivationArgs`), `app/AwesomeDownloader/App.xaml.cs` (`HandleActivation`, `OnCompleted`, `SyncTorrentRegistration`, `OnLaunched`), `build/installer.nsi` (uninstall section); `tests/installer-arguments.test.mjs` if it asserts on the uninstall section

**Interfaces:**
- Produces:
  - `public static void TorrentRegistration.Sync(bool enabled, string exePath, string classesRoot = @"Software\Classes")`
  - `public static string? TorrentRegistration.SourceFrom(string rawArguments)`
  - `public const string ActivationArgs.Torrent = "--torrent"`

- [ ] **Step 1: Write the failing tests** (throwaway registry root, as `StartupRegistrationTests` does)

```csharp
[Fact] public void EnablingWritesTheHandlerKeys()
// <root>\AwesomeDownloader.Torrent\shell\open\command default == "\"C:\\A\\app.exe\" --torrent \"%1\""
// <root>\.torrent\OpenWithProgids has value "AwesomeDownloader.Torrent"
// <root>\magnet default == "URL:Magnet link", value "URL Protocol" == "",
// <root>\magnet\shell\open\command default == the same command

[Fact] public void DisablingRemovesOnlyOurKeys()
// after enable then disable: the ProgID key and our OpenWithProgids value are gone, and magnet is gone;
// a magnet key whose command names another program (qbittorrent.exe) is left exactly as it was

[Fact] public void EnablingOverAnotherClientTakesMagnet()   // the foreign magnet command is replaced by ours

[Fact] public void SyncIsIdempotent()                       // enabling twice leaves the same keys and values

[Theory]
[InlineData("--torrent \"magnet:?xt=urn:btih:abc&dn=a b\"", "magnet:?xt=urn:btih:abc&dn=a b")]
[InlineData("--torrent \"C:\\My Files\\a b.torrent\"", "C:\\My Files\\a b.torrent")]
[InlineData("--torrent magnet:?xt=urn:btih:abc", "magnet:?xt=urn:btih:abc")]
[InlineData("--background", null)]
[InlineData("--torrent", null)]
[InlineData("--torrent \"https://evil/x.exe\"", null)]
[InlineData("--torrent \"C:\\a.txt\"", null)]
[InlineData("--torrent \"relative.torrent\"", null)]
public void SourceFromParsesOnlyTorrentSources(string raw, string? expected)
```

- [ ] **Step 2:** Run with `--filter TorrentRegistrationTests`. Expected: compile failure.
- [ ] **Step 3:** Implement `TorrentRegistration`. `SourceFrom` accepts only a `magnet:` link or a fully qualified path ending in `.torrent`.
- [ ] **Step 4:** Run. Expected: all pass.
- [ ] **Step 5: Activation.** `HandleActivation` receives the raw argument string as well as the split list (the split breaks paths with spaces). When `SourceFrom` returns a value, call `OpenAddTorrent` and do not show the main window. On first launch, use `Environment.CommandLine` after the executable. A source that arrives before the backend is ready is held until `uiReady`.
- [ ] **Step 6: Registration.** `SyncTorrentRegistration(enabled)` calls `TorrentRegistration.Sync(enabled, exe)` only when `_backendOptions.Packaged` is true, so a development build never takes over the user's links. Call it in `OnLaunched` next to `SyncStartup`, with `Snapshot.TorrentSettings?.HandleLinks ?? false`.
- [ ] **Step 7: Handoff.** In `App.OnCompleted`: when `done.Filename` ends in `.torrent` (ordinal, ignoring case), `done.Path` exists and `TorrentSettings.OpenDownloadedTorrents` is true, close that download's progress window with `CloseNow`, call `OpenAddTorrent(done.Path)`, and skip the completion dialog and the reveal. The notification still shows. Completions that come from the torrent engine never take this path.
- [ ] **Step 8: Uninstall.** In `build/installer.nsi`'s uninstall section, delete `HKCU\Software\Classes\AwesomeDownloader.Torrent` and the `.torrent\OpenWithProgids` value `AwesomeDownloader.Torrent`, and delete `HKCU\Software\Classes\magnet` only when its `shell\open\command` contains `$INSTDIR`. Run `npm test` in WSL. Expected: pass.
- [ ] **Step 9: Build and check by hand on an installed build** (`npm run package` on Windows, then install):
  - double-click a `.torrent` whose path contains a space, with the app closed and with it running;
  - click a magnet link in the browser;
  - download a `.torrent` through the browser extension;
  - in every case the add-torrent window opens and nothing starts until Start is pressed;
  - turn the first option off, and Windows no longer offers the app for magnet links;
  - uninstall, and the keys are gone.
- [ ] **Step 10:** `git commit -m "feat(app): open magnet links and torrent files from Windows and the browser"`

---

### Task 13: Documentation, notices and the quality gate

**Files:**
- Modify: `README.md`, `docs/user-guide.md`, `docs/development.md`, `PRIVACY.md`, `THIRD-PARTY.md`, `CHANGELOG.md`, `scripts/package.ps1`
- Create: `build/licenses/MonoTorrent-LICENSE.txt` and one file per dependency listed in Spike findings

- [ ] **Step 1: Notices.** Add the license files and a "Torrents" section to `THIRD-PARTY.md` naming MonoTorrent, its version, its license and its dependencies. Copy the new files into the installer's `licenses` folder in `scripts/package.ps1`, beside the existing `H.NotifyIcon` line.
- [ ] **Step 2: User documentation.**
  - `README.md`: a Features bullet and rows in the "Use it" table for magnet links and `.torrent` files.
  - `docs/user-guide.md`: a "Torrents" section covering adding, choosing files, seeding and the stop rule, the details pane, each option, the Windows Firewall prompt (downloads work either way; allowing it lets other peers connect to you), and that everyone in a swarm can see your IP address.
  - `PRIVACY.md`: torrents contact trackers, the DHT and other peers; this happens only after you add a torrent. Do not change the effective date without asking the owner.
- [ ] **Step 3: Developer documentation.** `docs/development.md`: add the torrent engine to the architecture diagram and the Core bullet, `torrents.json` and `torrent-cache/` to the user-data paragraph, and a fifth rule to keep: "A torrent never starts unconfirmed."
- [ ] **Step 4: Changelog.** Under `## [Unreleased]`, an `### Added` entry per user-visible feature. Do not bump the version; the release is a separate step (`docs/RELEASING.md`), and it will be 0.4.0.
- [ ] **Step 5: Quality gate.** Re-run `analyze_code_snippet` on every changed and new C# file and diff against the baseline; fix every new issue. Run `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release"`, `scripts/win.sh "dotnet build app/AwesomeDownloader -c Release"` and `npm test`. Expected: all pass with 0 warnings. Run `graphify update .` if `graphify-out/graph.json` exists.
- [ ] **Step 6: Final check by hand, for the pull request description.** With the installed build:
  - a public magnet link downloads, completes with a notification, seeds, and stops at ratio 1.0;
  - quit from the tray mid-download, start again: it carries on with no full re-check;
  - kill the process in Task Manager mid-download, start again: it finishes with correct data;
  - a fresh data folder with no torrents: no listening port (check `netstat -ano` for the process) until a torrent is added;
  - a browser file download, a video download and a scheduled download behave as in 0.3.0.
- [ ] **Step 7:** `git commit -m "docs: document torrent support"`

---

## Out of scope

RSS, search plugins, a web UI, creating torrents, proxy modes, binding to a VPN adapter, tags, per-torrent speed limits, a speed graph, an HTTP sources tab, a firewall rule in the installer, a session-end hook, and changes to the browser extension.

## Spike findings

Filled in by Task 0 on 2026-12-24. Everything below was seen in a real run on Windows (.NET 10, loopback only) unless it is marked *(source)*, which means it was read in the 3.0.2 source and not run.

- **MonoTorrent version:** `3.0.2` (latest stable; everything newer is a pre-release).
- **Licenses:** MonoTorrent 3.0.2, MIT (Alan McGovern, Olivier Dufour). It brings in Mono.Nat 3.0.0, MIT (Alan McGovern, Ben Motmans, Nicholas Terry), and ReusableTasks 4.0.0, MIT (Alan McGovern). Nothing else is added for `net10.0`.
- **Gate:** items 1 to 10 can all be done. Item 3 needs care: MonoTorrent has no built-in way to switch sequential download without stopping the torrent.
- **Item 13:** with the package added to Core, `dotnet build app/AwesomeDownloader -c Release` gave 0 warnings and 0 errors. A full publish (ReadyToRun) was not run.

**Namespaces.** `MonoTorrent`: `Torrent`, `MagnetLink`, `InfoHashes`, `PeerInfo`, `Priority`, `ITorrentManagerFile`, `TorrentCreator`, `TorrentFileSource`, `TorrentType`, `Factories`, `TorrentException`. `MonoTorrent.Client`: `ClientEngine`, `EngineSettings(Builder)`, `TorrentManager`, `TorrentSettings(Builder)`, `TorrentState`, `PeerId`, `BanList`, `AddressRange`, `FastResume`, `RemoveMode`, `ConnectionFailureReason`. `MonoTorrent.Connections`: `EncryptionType`, `ListenerStatus`. `MonoTorrent.Connections.Peer`: `PeerConnectionListener`, `ILocalPeerDiscovery`, `LocalPeerFoundEventArgs`. `MonoTorrent.Trackers`: `ITrackerManager`, `TrackerTier`, `ITracker`, `TrackerState`, `ScrapeInfo`. `MonoTorrent.PiecePicking`: `IPieceRequester`, `StandardPieceRequester`, `PieceRequesterSettings`, and the pickers. Tests only: `MonoTorrent.TrackerServer.TrackerServer`, `MonoTorrent.Connections.TrackerServer.TrackerListenerFactory`.

### Traps that affect later tasks

1. **Disposing a rate-limited engine blocks rate-limited transfers in every later engine in the process.** After one engine was disposed mid-throttle, the next limited engines moved 0 bytes in 4 s; unlimited ones still worked. The throttle queue is static. Before `StopAllAsync` and `Dispose`, set `MaximumDownloadRate` and `MaximumUploadRate` to 0 and keep the engine running for about 1.5 s; that cured it. This matters for lazy start and stop, and for tests that share a process.
2. **Rate limits do not apply for up to 1 s after the engine starts.** A peer added at once downloaded 24 MiB under a 64 KiB/s limit. In limit tests, wait 1.3 s after `StartAsync` before `AddPeerAsync`. Limits are also coarse: 64 KiB/s gave 256 KiB in 3 s.
3. **`TorrentManager.StopAsync` can throw `IOException`** when `AutoSaveLoadFastResume` is true (the default) and the stop comes just after the torrent reaches `Downloading`: 81 of 200 tries. MonoTorrent collides with its own fast-resume write, and `ClientEngine.IsRunning` stays true. With `AutoSaveLoadFastResume = false` it was 0 of 200. Prefer that, and load and save fast-resume yourself (item 9).
4. **`MoveFilesAsync` reports failure without throwing** and drops the torrent's folder unless you pass it (item 7).
5. **An error deletes the fast-resume file** *(source)*, so a torrent that reaches `TorrentState.Error` is fully checked on its next start.
6. **`TorrentManager.Monitor` totals reset to 0 on stop.** Add `DataBytesReceived` and `DataBytesSent` to your own saved totals before calling `StopAsync`.

### Engine set-up used by every item

- Offline settings: `new EngineSettingsBuilder { CacheDirectory = dir, AllowLocalPeerDiscovery = false, AllowPortForwarding = false, DhtEndPoint = null, AutoSaveLoadDhtCache = false, ListenEndPoints = new Dictionary<string, IPEndPoint> { ["ipv4"] = new(IPAddress.Loopback, port) } }.ToSettings()`. `DhtEndPoint = null` turns the DHT off for the engine.
- Per torrent: `new TorrentSettingsBuilder { AllowDht = false, AllowPeerExchange = false }.ToSettings()`, passed to `engine.AddAsync(torrent, saveDirectory, settings)`. Peer exchange has no engine-wide switch; change a live torrent with `manager.UpdateSettingsAsync(settings)` *(source)*.
- `new ClientEngine(settings)` opens no port. The listener opens on the first `manager.StartAsync()` and closes when every torrent is stopped *(source)*.
- States: `Stopped, Paused, Starting, Downloading, Seeding, Hashing, HashingPaused, Stopping, Error, Metadata, FetchingHashes`. The reason for an error is `manager.Error.Reason` and `manager.Error.Exception`.

### Member names for items 1 to 12

1. **Magnet metadata.**
   - `ReadOnlyMemory<byte> bytes = await engine.DownloadMetadataAsync(MagnetLink.Parse(uri), token);` then `Torrent.Load(bytes.Span)`. The bytes are a complete `.torrent`. Cancelling throws `OperationCanceledException`. No data is downloaded and nothing is left registered or on disk.
   - While fetching, the torrent is not in `engine.Torrents`, but `engine.Contains(infoHashes)` is true.
   - **There is no manager to call `AddPeerAsync` on, and incoming connections are refused.** `ConnectPeerAsync(token, peer)` in Task 4 needs one of these, both confirmed: (a) put a loopback tracker in the magnet link's `tr=`, run with `TrackerServer { AllowUnregisteredTorrents = true }`, `RegisterListener(l)` and `l = TrackerListenerFactory.CreateHttp("http://127.0.0.1:<port>/announce/")`, `l.Start()`; or (b) build the engine with `Factories.Default.WithLocalPeerDiscoveryCreator(() => fake)` and `AllowLocalPeerDiscovery = true`, where `fake` is your own `ILocalPeerDiscovery` that raises `PeerFound` with `new LocalPeerFoundEventArgs(infoHash, new Uri("ipv4://127.0.0.1:<port>"))`.
   - Avoid `AddAsync(magnet)` + `WaitForMetadataAsync()` + `StopAsync()` for inspection: it goes on to `Downloading` before the stop lands, and it hit trap 3.
2. **Create, seed, download.**
   - Create: `await new TorrentCreator(TorrentType.V1Only) { PieceLength = 32768, Private = false }.CreateAsync(new TorrentFileSource(folder), torrentPath);` then `await Torrent.LoadAsync(torrentPath)`.
   - **A folder holding one file makes a single-file torrent**, so seed it with `saveDirectory` = that folder. With several files, use the folder's parent; data sits in `manager.ContainingDirectory`.
   - Seed: `AddAsync`, `StartAsync`, wait for `manager.State == TorrentState.Seeding`. Hand over a peer after `StartAsync`: `await manager.AddPeerAsync(new PeerInfo(new Uri("ipv4://127.0.0.1:<port>")))`; it returns false if the peer is already known.
   - `Torrent.Files` can be in a different order from the folder (an empty file came first). Paths use `\`.
   - Adding twice throws `TorrentException`. `engine.RemoveAsync(manager, RemoveMode.CacheDataOnly)` keeps the data; `RemoveMode.CacheDataAndDownloadedData` deletes the files but **leaves the empty folders**. The torrent must be stopped first. v1, hybrid and v2-only torrents all downloaded; for v2-only `InfoHashes.V1` is null, so use `InfoHashes.V1OrV2.ToHex()`, which is upper case.
3. **Sequential download.** `manager.ChangePickerAsync(...)` on a running torrent throws `InvalidOperationException` ("must be set while the TorrentManager is in the Stopped state"). Two ways work, on and off, both ending with correct data:
   - **Stop and start:** `StopAsync()`, `ChangePickerAsync(new StandardPieceRequester(new PieceRequesterSettings(allowPrioritisation: true, allowRandomised: !on, allowRarestFirst: !on)))`, `StartAsync()`. It took 0.4 to 0.5 s on loopback and the peer came back by itself. Peers drop briefly and `Monitor` resets.
   - **No stop:** build the engine with `Factories.Default.WithPieceRequesterCreator(settings => new SwitchableRequester())`, a custom `IPieceRequester` of about 50 lines that swaps between two picker chains over one `StandardPicker`. The creator is not told which torrent it is for. A working copy is in the spike's `Program.cs`.
4. **File priority.** `await manager.SetFilePriorityAsync(manager.Files[i], Priority.DoNotDownload | Priority.Normal | Priority.High)`, before or after start. High was served before Normal. A skipped file was not created on disk; expect it to appear, partly filled, when it shares a piece with a wanted file (not run). With files skipped, the state becomes `Seeding` once the wanted ones are done, while `manager.Complete` stays false and `manager.Progress` stays below 100; use `manager.PartialProgress` for the wanted files. Un-skipping returns the state to `Downloading`, but not instantly. Per file: `file.BytesDownloaded()`, `file.Length`, `file.Path`, `file.FullPath`, `file.Priority`. `BytesDownloaded()` can be one byte low from rounding.
5. **Ban a range.** `var bans = new BanList(); bans.Add(new AddressRange(startIp, endIp));` then `engine.ConnectionManager.BanPeer += (_, e) => { if (IPAddress.TryParse(e.Peer.ConnectionUri.Host, out var ip) && bans.IsBanned(ip)) e.BanPeer = true; };`. It refused both outgoing and incoming peers. **A range that crosses 128.0.0.0 bans nothing** (signed integers), so split it at 127.255.255.255 / 128.0.0.0. A banned peer is forgotten: after clearing the list it must be added again.
6. **Trackers.**
   - `await manager.TrackerManager.AddTrackerAsync(new Uri(url))` and `RemoveTrackerAsync(tracker)`, both on a running torrent. A new tracker is announced to without a further call. Adding the same URL twice gives two entries, so check first. An unsupported scheme throws `NotSupportedException`. `AnnounceAsync(CancellationToken.None)` announces now.
   - Read: `foreach (var tier in manager.TrackerManager.Tiers) foreach (var tracker in tier.Trackers)` giving `tracker.Uri`, `tracker.Status` (`Unknown, Connecting, Ok, Offline, InvalidResponse`), `tracker.FailureMessage`, `tracker.WarningMessage`.
   - Counts: `tier.ScrapeInfo[infoHash].Complete` (seeds) and `.Incomplete` (peers). It is empty until a scrape succeeds: `ScrapeAsync(tracker, token)` when `tracker.CanScrape`. Counts belong to the tier, not to each tracker.
   - Next announce is not exposed. Compute `now + tracker.UpdateInterval - tracker.TimeSinceLastAnnounce`, and show blank when `TimeSinceLastAnnounce == TimeSpan.MaxValue`.
   - **Do not use `tier.LastAnnounceSucceeded`:** it was true for an offline tracker. Use `tracker.Status`.
7. **Move.** `StopAsync()`, then `await manager.MoveFilesAsync(target, overWriteExisting: false)`, then `StartAsync()`; no re-check, no progress lost. On a running torrent it throws `TorrentException`.
   - For a multi-file torrent `target` must be `Path.Combine(newDirectory, torrent.Name)`; passing `newDirectory` spills the files into it directly. For a single-file torrent pass `newDirectory` *(source)*. Afterwards both `SavePath` and `ContainingDirectory` equal `target`, so keep the user's folder in your own record. After a restart, `AddAsync(torrent, newDirectory)` finds the files.
   - **It does not throw on failure.** Check `manager.State == TorrentState.Error` and `manager.Error` afterwards. `overWriteExisting: true` has no effect: an existing file makes the move fail either way, and leaves that file untouched. Empty folders stay behind at the old place.
8. **Re-check.** `await manager.HashCheckAsync(autoStart: false)`, only when stopped (otherwise `TorrentException`). The state goes `Hashing`, then `Stopped`, or on to `Downloading`/`Seeding` with `autoStart: true`. It found 1 MiB of damage and repaired it. Progress: `manager.PieceHashed`.
9. **Fast-resume on demand.** Killed the process, restarted: same pieces, no `Hashing` state, 0 pieces hashed, final bytes correct.
   - Save while running: `FastResume data = await manager.SaveFastResumeAsync(); await engine.DiskManager.FlushAsync(manager);` then write `data.Encode()` to `engine.Settings.GetFastResumePath(manager.InfoHashes)` through a temporary file and a move. Create the folder first. It throws `InvalidOperationException` when `manager.HashChecked` is false.
   - Load with `AutoSaveLoadFastResume = false` (recommended, trap 3): after `AddAsync` and before `StartAsync`, `if (FastResume.TryLoad(path, out var data)) await manager.LoadFastResumeAsync(data);`. With it true, `AddAsync` loads the file itself.
   - An out-of-date file is trusted: pieces finished after the save are downloaded again, not re-checked. With MonoTorrent's own saving, a kill soon after start lost all progress (0 of 432 pieces kept); it saves about every 50 s *(source)*.
10. **Live settings.** `await engine.UpdateSettingsAsync(new EngineSettingsBuilder(engine.Settings) { MaximumDownloadRate = bytesPerSecond, MaximumUploadRate = bytesPerSecond, AllowedEncryption = [...] }.ToSettings())`. 0 means unlimited; a new rate applies within 1 s.
    - `EncryptionType` values: `RC4Full`, `RC4Header`, `PlainText`. Require versus plain-only was refused in both directions; prefer versus plain-only connected as `PlainText`.
    - New encryption settings do **not** close existing connections; stop and start the torrent to enforce them. A peer refused over encryption is dropped, so add it again after relaxing the setting. The reason is in `manager.ConnectionAttemptFailed` (`e.Reason`; the enum member is spelled `EncryptionNegiotiationFailed`).
    - The listen port also changes live, through `ListenEndPoints`.
11. **Peers.** `foreach (PeerId p in await manager.GetPeersAsync())`: address `p.Uri`; client `p.ClientApp.Client` (enum) and `p.ClientApp.ShortId` (for example `MO3002`), with no version text; progress `p.BitField.PercentComplete` (0 to 100); speeds `p.Monitor.DownloadRate` and `p.Monitor.UploadRate` (bytes per second); encrypted `p.EncryptionType != EncryptionType.PlainText`; also `p.IsSeeder`, `p.ConnectionDirection`. All were filled in. Per torrent: `manager.Peers.Seeds`, `manager.Peers.Leechs`, `manager.OpenConnections`, `manager.Monitor`.
    - There is no count of peers by source. For the DHT and peer exchange rows, add up `e.NewPeers` from `manager.PeersFound`, where `e` is `DhtPeersAdded`, `PeerExchangePeersAdded`, `TrackerPeersAdded` or `LocalPeersAdded`. Only `TrackerPeersAdded` was seen in a run; treat its counts as approximate (`ExistingPeers` was -1 once). DHT state: `engine.Dht.State`, `engine.Dht.NodeCount`.
12. **Port already taken.** `StartAsync` does not throw, the torrent does not go to `Error`, and outgoing connections still work; only incoming ones are lost. `ClientEngine` does not expose its listener, so capture it: `new ClientEngine(settings, Factories.Default.WithPeerConnectionListenerCreator(ep => listener = new PeerConnectionListener(ep)))`. Then `listener.Status` is `Listening`, `PortNotFree` or `NotListening`, and `listener.LocalEndPoint?.Port` is the real port (null when not listening). To fall back, call `UpdateSettingsAsync` with port 0 or another port; the creator runs again with a new listener.
    - For `TakenPortFallsBackToAnother`, hold the port on the same address the engine uses. On Windows, binding `0.0.0.0` succeeds while another socket holds `127.0.0.1` on that port.

**Private torrents.** `torrent.IsPrivate` is true, `manager.CanUseDht` is false even with `AllowDht = true`, `manager.CanUseLocalPeerDiscovery` is false and `manager.TrackerManager.Private` is true. **No member reports peer exchange as unusable:** `manager.Settings.AllowPeerExchange` stays true, although MonoTorrent ignores incoming peer exchange messages for a private torrent *(source)*. Compute it as `manager.Settings.AllowPeerExchange && !torrent.IsPrivate`, or set `AllowPeerExchange = false` for private torrents. On a private torrent `AddPeerAsync`, `AddTrackerAsync` and `RemoveTrackerAsync` all throw `InvalidOperationException`, so its trackers are not editable and tests must connect it through a loopback tracker.
