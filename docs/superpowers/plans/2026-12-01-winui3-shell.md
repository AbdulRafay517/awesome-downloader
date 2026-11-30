# WinUI 3 Desktop Shell Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace the Electron shell (`desktop/main.cjs`, `desktop/preload.cjs`, `renderer/`, electron-builder, electron-updater) with a WinUI 3 (C#) desktop app. The existing Node download core keeps running as a child process ("the sidecar").

**Architecture:** `AwesomeDownloader.exe` (WinUI 3, unpackaged, self-contained) starts a bundled `node.exe` running `sidecar/host.mjs`. They exchange JSON lines over stdio. The sidecar owns everything that is Node today: `DownloadEngine`, the loopback bridge, browser registration and the native host. The WinUI app owns everything Electron did: windows, tray, notifications, dialogs, shell actions, start-at-login, updates and the installer. `core/`, `extension/` and `integration/native-host.cjs` stay unchanged.

**Tech Stack:** .NET 10 (LTS), Windows App SDK / WinUI 3 (latest stable, pinned at Task 4), H.NotifyIcon.WinUI (tray), xUnit, Node 22 LTS (bundled runtime and tests), NSIS 3 (installer).

**Spec:** There is no separate spec. This plan follows the user's request ("refactor this application to use the WinUI 3 framework") and two decisions made in this session: (1) keep the Node core as a sidecar, not a C# port; (2) write all code in WSL and run every build and Windows test on the Windows side. The Electron sources are the **behavioral reference** until Task 13 deletes them. "Parity with X" in a task means "behave like X in the files named".

## Global Constraints

- Code is edited in WSL (`/home/rafay/Code/personal/awesome-downloader`). Every `dotnet`, `makensis` and Windows-only command runs through `scripts/win.sh` (Task 1). Never run `dotnet.exe` against a `\\wsl$` path: XAML compilation and NuGet are unreliable on UNC paths.
- Target framework `net10.0-windows10.0.19041.0`, `TargetPlatformMinVersion` `10.0.17763.0`, `RuntimeIdentifier` `win-x64`, x64 only.
- WinUI app: `WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, `SelfContained=true`, `PublishTrimmed=false` (System.Text.Json reflection must keep working).
- NuGet versions: use the latest **stable** version at execution time and pin it exactly in the csproj. No floating versions.
- Node runtime: the latest Node **22.x** at execution time, pinned in `scripts/fetch-node.ps1` with its SHA-256 from nodejs.org `SHASUMS256.txt`.
- The data directory stays `%USERPROFILE%\.awesome-downloader` (history, `bridge.json`, `BrowserIntegration\`). Existing users keep their history.
- Bridge port stays `17843`, with loopback-only and token auth unchanged (`core/bridge.mjs` is not modified).
- The sidecar's stdout carries protocol lines only. All diagnostics go to stderr. The app appends stderr to `%USERPROFILE%\.awesome-downloader\logs\sidecar.log` and truncates the file on startup when it exceeds 1 MiB.
- Window titles, button labels and dialog copy are copied verbatim from `desktop/main.cjs`, `desktop/updater.cjs` and `renderer/index.html`.
- `package.json` `version` is the single source of the app version. Packaging passes it to `dotnet publish -p:Version=…`.
- Work on branch `feat/winui3-shell`, not `main`. Commit at the end of each task.
- SonarQube (user rule): before Task 1, check `search_my_sonarqube_projects` for this repo. If a project exists, take the issue baseline and re-scan and diff before the final commit. If none exists, tell the user once and continue.
- Intentionally dropped Electron behaviors (the user approves these when reviewing this plan): drag-marquee row selection (ListView Ctrl/Shift extended selection replaces it), resizable list columns, View → zoom and fullscreen menu items.

## Review Focus

1. **Existing v0.1.2 users must receive the first WinUI build.** Their electron-updater reads `latest.yml` from the GitHub release and runs `Awesome-Downloader-Setup.exe --updated`. The release must publish a valid `latest.yml`. The new installer must uninstall the Electron copy in `%LOCALAPPDATA%\Programs\awesome-downloader` and keep `AutomaticBrowserSetup` registration. Covered by Task 12 tests.
2. **An orphaned or stray-writing sidecar breaks the browser.** A Node child that outlives the app keeps port 17843, and one stray `console.log` corrupts the protocol. The sidecar must exit on stdin EOF, and console output must be routed to stderr. Covered by Task 3 tests.
3. **Browser-initiated cold start must finish within the native host's 10 s retry window** (`integration/native-host.cjs`: 40 × 250 ms). Launch with `--browser-download` → sidecar `ready` → bridge listening. Task 7 measures this.
4. **The tray icon must not put the app into Efficiency Mode.** `H.NotifyIcon`'s `ForceCreate()` defaults to `enablesEfficiencyMode: true`, which throttles a download manager. Call `ForceCreate(false)`. Task 7 checklist.
5. **Start-at-login after migration.** The old Electron Run-key entry must be removed, otherwise Windows starts the deleted Electron exe or a duplicate instance. Task 5 tests the cleanup rule.

---

## File Structure

```
scripts/win.sh                      WSL → Windows sync-and-run bridge
scripts/setup-windows.ps1           one-time winget install of .NET 10 SDK + NSIS
scripts/fetch-node.ps1              pinned Node 22 win-x64 → build/runtime/
scripts/package.ps1                 publish + stage + npm ci + makensis + latest.yml
sidecar/protocol.mjs                JSON-lines framing + request dispatcher (pure)
sidecar/host.mjs                    sidecar entry: engine, bridge, browser scan, methods, events
app/AwesomeDownloader.slnx
app/AwesomeDownloader.Core/         net10.0-windows class library, no WinUI references
  Protocol.cs                       JSON records for snapshot/download/settings/integration
  SidecarClient.cs                  process + JSON-lines RPC client
  Format.cs                         byte/duration/percentage/status/category formatting
  ProgressPolicy.cs                 progress-window close rules
  SemVer.cs                         version compare
  StartupRegistration.cs            HKCU Run key
  UpdateChecker.cs                  GitHub Releases check, download, SHA-256 verify
app/AwesomeDownloader.Core.Tests/   xUnit
app/AwesomeDownloader/              WinUI 3 app
  Program.cs                        custom Main, single instance, activation args
  App.xaml(.cs)                     owns SidecarClient, tray, windows, update service
  Services/TrayService.cs  Services/Notifications.cs  Services/IconService.cs  Services/Shell.cs
  Windows/MainWindow.xaml(.cs)      download list, menu, toolbar, categories
  Windows/ProgressWindow.xaml(.cs)  per-download progress / review / completion
  Windows/AddWindow.xaml(.cs)  Windows/OptionsWindow.xaml(.cs)  Windows/SchedulerWindow.xaml(.cs)
  Windows/IntegrationWindow.xaml(.cs)
  WindowSizing.cs                   DIP-based Resize/min-size helper for AppWindow
build/installer.nsi                 standalone NSIS script (replaces electron-builder's)
build/installer.nsh                 kept; electron-builder-only macros are provided by installer.nsi
tests/sidecar-protocol.test.mjs  tests/sidecar-host.test.mjs  tests/release-metadata.test.mjs
```

Deleted in Task 13: `desktop/main.cjs`, `desktop/preload.cjs`, `desktop/progress-window.cjs`, `desktop/updater.cjs`, `desktop/file-icons.cjs`, `renderer/`, `integration/updater.test.cjs`, `tests/progress-window.test.mjs`, `tests/file-icons.test.mjs`. Kept and used by the sidecar: `desktop/browser-registration.cjs`, `browser-setup.cjs`, `browser-extension-state.cjs`, `extension-store.cjs`, `resource-copy.cjs`.

## Sidecar protocol (shared contract for Tasks 2–4, 7–11)

Each message is one UTF-8 JSON object per line (`\n`).

- App → sidecar request: `{"id": <int>, "method": "<name>", "params": <object|null>}`
- Sidecar → app response: `{"id": <int>, "result": <any>}` or `{"id": <int>, "error": {"message": "<text>"}}`
- Sidecar → app event: `{"event": "<name>", "data": <any>}`

| Method | Params | Result |
|---|---|---|
| `snapshot` | — | `Snapshot` = `{downloads, settings, integration}` |
| `add` | engine `add()` payload | `string[]` ids |
| `review` | engine `reviewDownload()` payload | engine result |
| `action` | `{id, action}`; action ∈ pause/resume/retry/cancel/remove | `null`. `open`/`openWith`/`reveal` → error `This action is handled by the desktop app.` |
| `settings` | settings patch | snapshot `{downloads, settings}` (no `integration`); read `.settings` (`SidecarClient.UpdateSettingsAsync`) |
| `integration` | — | runs `connectBrowsers()`, returns `integrationInfo` |
| `registerBrowser` | `{browser, extensionId}` | as `browser-registration.registerBrowser` |
| `browserSetup` | `{action: store\|open\|prepare\|folder, browser}` | `store`/`open`: as today. `prepare`/`folder`: `{extensionPath}` after ensuring Firefox registration |
| `uiReady` | — | `null`. Releases bridge downloads waiting on the UI |
| `shutdown` | — | `null`, then the process exits 0 |

Events: `ready` (after engine init and bridge start), `change` (Snapshot), `complete` (`{id, filename, path}`), `openProgress` (`{id}`), `error` (`{title, message}`; non-fatal, e.g. bridge failed to start).

`integrationInfo` is the same shape as in `desktop/main.cjs:126`, except each browser carries `executable` (absolute path or `null`) **instead of** `icon`. The app resolves icons itself. `fileIcons` is no longer in the snapshot.

---

### Task 1: Windows toolchain and WSL bridge

**Files:**
- Create: `scripts/win.sh`, `scripts/setup-windows.ps1`, `scripts/fetch-node.ps1`
- Modify: `.gitignore` (add `app/**/bin/`, `app/**/obj/`, `build/runtime/`, `staging/`, `release/`), `.gitattributes` (add `*.sh text eol=lf`, `*.cs text eol=crlf`, `*.xaml text eol=crlf`, `*.csproj text eol=crlf`, `*.nsi text eol=crlf`)

**Interfaces:**
- Produces: `scripts/win.sh <powershell command...>`. Mirrors the repo to the Windows mirror, runs the command there with that directory as cwd, and exits with the command's exit code. `WIN_ROOT` env overrides the mirror (default `%USERPROFILE%\dev\awesome-downloader`).
- Produces: `build/runtime/node.exe` (+ `npm.cmd`, `node_modules/npm`) on the Windows mirror, after `scripts/win.sh ./scripts/fetch-node.ps1`.

- [ ] **Step 1: Write `scripts/win.sh`**

Find the Windows profile with `cmd.exe /c 'echo %USERPROFILE%' | tr -d '\r'`, then `wslpath`. Run `rsync -a --delete` with excludes `.git/ node_modules/ bin/ obj/ build/runtime/ staging/ release/`. Without `--delete-excluded`, Windows-side `node_modules`/`obj` survive between runs. Then `powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Set-Location '<win path>'; <args>; exit \$LASTEXITCODE"`. Use `set -euo pipefail`.

- [ ] **Step 2: Write `scripts/setup-windows.ps1`**

`winget install --exact --id Microsoft.DotNet.SDK.10 --accept-source-agreements --accept-package-agreements` and `winget install --exact --id NSIS.NSIS`. Both are idempotent: treat winget's "already installed" exit code as success.

- [ ] **Step 3: Write `scripts/fetch-node.ps1`**

Download `https://nodejs.org/dist/v<VERSION>/node-v<VERSION>-win-x64.zip` into `build/runtime.zip`. Check `Get-FileHash -Algorithm SHA256` against the pinned constant and fail with a non-zero exit on mismatch. Expand it, then flatten into `build/runtime/`. Skip the download when `build/runtime/node.exe --version` already equals `v<VERSION>`.

- [ ] **Step 4: Verify**

Run: `scripts/win.sh ./scripts/setup-windows.ps1; scripts/win.sh 'dotnet --list-sdks'`
Expected: a `10.0.x` line.
Run: `scripts/win.sh ./scripts/fetch-node.ps1; scripts/win.sh './build/runtime/node.exe --version'`
Expected: `v22.<pinned>`.
Run: `scripts/win.sh 'exit 3'; echo $?`
Expected: `3`.
Run: `scripts/win.sh '$env:PATH = "$PWD\build\runtime;$env:PATH"; npm ci'`
Expected: success. The Windows mirror now has its own win32 `node_modules` (ffmpeg-static ships `ffmpeg.exe`), which every later Windows-side Node or sidecar test needs. Re-run it whenever `package-lock.json` changes.

- [ ] **Step 5: Commit** — `chore(build): add WSL-to-Windows build bridge and pinned toolchain`

---

### Task 2: Sidecar protocol module

**Files:**
- Create: `sidecar/protocol.mjs`
- Test: `tests/sidecar-protocol.test.mjs`

**Interfaces:**
- Produces: `encodeLine(value: object): string`, which is the JSON plus `'\n'`.
- Produces: `createLineReader(onMessage: (obj) => void, onInvalid: (error: Error) => void): (chunk: string|Buffer) => void`
- Produces: `createDispatcher({ handlers: Record<string, (params) => any|Promise<any>>, send: (obj) => void }): (message: object) => Promise<void>`

- [ ] **Step 1: Write the failing tests**

```js
test('encodeLine terminates one JSON object with a newline', () => {
  assert.equal(encodeLine({event:'ready'}), '{"event":"ready"}\n');
});
test('line reader reassembles split chunks and skips invalid lines', () => {
  const got = [], bad = [];
  const read = createLineReader(m => got.push(m), e => bad.push(e));
  read('{"id":1,"meth'); read('od":"a"}\n{oops}\n{"id":2,"method":"b"}\n');
  assert.deepEqual(got, [{id:1,method:'a'},{id:2,method:'b'}]);
  assert.equal(bad.length, 1);
});
test('dispatcher maps results, errors and unknown methods to responses', async () => {
  const sent = [];
  const dispatch = createDispatcher({ handlers: { ok: p => p.x * 2, none: () => undefined, boom: async () => { throw new Error('nope'); } }, send: m => sent.push(m) });
  await dispatch({id:1, method:'ok', params:{x:2}});
  await dispatch({id:2, method:'none'});
  await dispatch({id:3, method:'boom'});
  await dispatch({id:4, method:'missing'});
  assert.deepEqual(sent, [{id:1,result:4},{id:2,result:null},{id:3,error:{message:'nope'}},{id:4,error:{message:'Unknown method: missing'}}]);
});
test('dispatcher ignores messages without an integer id', async () => {
  const sent = [];
  await createDispatcher({ handlers: { ok: () => 1 }, send: m => sent.push(m) })({method:'ok'});
  assert.deepEqual(sent, []);
});
```

- [ ] **Step 2: Run** `node --test tests/sidecar-protocol.test.mjs`. Expected: FAIL (module not found).
- [ ] **Step 3: Implement `sidecar/protocol.mjs`.** Handlers must not be looked up on the prototype: use `Object.hasOwn(handlers, method)`, so `toString` is not callable.
- [ ] **Step 4: Run** `node --test tests/sidecar-protocol.test.mjs`. Expected: PASS.
- [ ] **Step 5: Commit** — `feat(sidecar): add JSON-lines protocol`

---

### Task 3: Sidecar host

**Files:**
- Create: `sidecar/host.mjs`
- Test: `tests/sidecar-host.test.mjs`
- Modify: `package.json` `scripts.test` to include `tests/sidecar-*.test.mjs` (already matched by `tests/*.test.mjs`; confirm only)

**Interfaces:**
- Consumes: Task 2 exports; `DownloadEngine` (`core/engine.mjs`); `startBridge` (`core/bridge.mjs`); `desktop/browser-registration.cjs`, `browser-setup.cjs`, `extension-store.cjs`, `resource-copy.cjs`.
- Produces CLI: `node sidecar/host.mjs --data-dir <dir> --download-dir <dir> --app-exe <path> [--packaged] [--bridge-port <n>]` (default port 17843). Methods and events follow the protocol table above.

Port of `desktop/main.cjs` lines 29–127 (history migration from `%APPDATA%\Awesome Downloader\downloads.json`, engine init, bridge with `onDownload`, integration root preparation, `connectBrowsers`, 15 s scan, `integrationInfo`) and of the non-UI handlers at lines 170–270. Differences from the Electron code:
- Before any import that might log, replace `console.log/info/debug/warn` with writers to stderr. The protocol writes go through `process.stdout.write` only.
- `native-host.cmd` content is `@echo off\r\n"<process.execPath>" "%~dp0native-host.cjs"\r\n` (with `%` → `%%`). Drop `ELECTRON_RUN_AS_NODE`. `prepareNativeHost(integrationRoot, process.execPath)`.
- `desktop-launch.json` is `{executable: <--app-exe>, args: ['--browser-download']}` in dev and packaged mode alike.
- Packaged mode copies `<root>/extension` and `<root>/integration` into `<data-dir>/BrowserIntegration` exactly as `main.cjs:62-76` does, with `root = path.join(import.meta.dirname, '..')`.
- `onDownload` awaits the `uiReady` promise, adds with `reviewOnly`/`reuseActive` as in `main.cjs:50-55`, emits `openProgress {id: ids[0]}` and returns ids.
- If bridge start fails, emit `error {title:'Browser connection unavailable', message}` and keep running.
- Shut down on the `shutdown` method or stdin `end`: `bridge.close()`, then `engine.close()`, then `process.exit(0)`. Concurrent triggers share one promise.

- [ ] **Step 1: Write the failing tests** (spawn `process.execPath sidecar/host.mjs` with temp `--data-dir`/`--download-dir`, `--bridge-port 0`, `--app-exe process.execPath`; parse stdout via `createLineReader`)

```js
test('host emits ready, answers snapshot, and rejects shell actions', async () => {
  // first event is ready; snapshot.result.downloads deepEqual []; settings.maxConcurrent === 3;
  // integration.port is an integer > 0
  // action {id:'x', action:'open'} -> error.message === 'This action is handled by the desktop app.'
  // method 'nope' -> error.message === 'Unknown method: nope'
});
test('bridge downloads wait for uiReady, then emit openProgress', async () => {
  // read bridge.json {port, token}; POST /downloads {url:'http://127.0.0.1:<local server>/f.bin', startNow:true}
  // assert no response within 500 ms; send {method:'uiReady'};
  // response is 201 with ids[0]; an openProgress event with data.id === ids[0] was emitted
});
test('download completes, every stdout line is protocol JSON', async () => {
  // local http server serving 64 KiB with Content-Length; add {url, startNow:true} via 'add'
  // wait for complete event with data.id === returned id; assert no stdout line failed JSON.parse
});
test('closing stdin shuts down and removes bridge.json', async () => {
  // child.stdin.end(); exit code === 0 within 5000 ms; bridge.json no longer exists
});
```

- [ ] **Step 2: Run** `node --test tests/sidecar-host.test.mjs`. Expected: FAIL.
- [ ] **Step 3: Implement `sidecar/host.mjs`**
- [ ] **Step 4: Run** `npm test`. Expected: all PASS (in WSL). Then `scripts/win.sh './build/runtime/node.exe --test tests/sidecar-host.test.mjs tests/sidecar-protocol.test.mjs'`. Expected: PASS on Windows.
- [ ] **Step 5: Commit** — `feat(sidecar): run engine and bridge as a stdio child process`

---

### Task 4: C# solution, protocol models and `SidecarClient`

**Files:**
- Create: `app/AwesomeDownloader.slnx`, `app/AwesomeDownloader.Core/AwesomeDownloader.Core.csproj`, `Protocol.cs`, `SidecarClient.cs`
- Create: `app/AwesomeDownloader.Core.Tests/AwesomeDownloader.Core.Tests.csproj`, `SidecarClientTests.cs`
- Create: `app/Directory.Build.props` (shared `TargetFramework`, `Nullable=enable`, `ImplicitUsings=enable`, `RuntimeIdentifier=win-x64`, `TreatWarningsAsErrors=true`)

**Interfaces:**
- Produces (`Protocol.cs`, records deserialized with `JsonSerializerDefaults.Web`; unknown fields ignored):
  - `Snapshot(IReadOnlyList<Download> Downloads, Settings Settings, Integration Integration)`
  - `Download(string Id, string? Url, string? Filename, string? Directory, string? Path, string? Category, string? Description, string? Status, long? Downloaded, long? Total, double? Speed, string? Error, DateTimeOffset? CreatedAt, DateTimeOffset? ScheduledAt, bool NeedsReview, bool Estimated, string? Kind, StreamProgress? StreamProgress, IReadOnlyList<ConnectionProgress>? ConnectionsProgress)`
  - `StreamProgress(long Completed, long Total, double? EstimatedBytes)`; `ConnectionProgress(long Start, long? End, long Downloaded, long? Total, string Status)`
  - `Settings(string DefaultDirectory, int MaxConcurrent, int Connections, int SpeedLimitKbps, IReadOnlyDictionary<string,string> CategoryDirectories, bool NotifyOnComplete, bool RevealOnComplete, bool ConfirmBrowserDownloads, bool StartWithWindows, bool HideCompletionDialog)`
  - `Integration(int? Port, IReadOnlyList<BrowserInfo> Browsers, string? ConnectionError, string ExtensionPath, string IntegrationPath, bool Packaged, string Executable)`; `BrowserInfo(string Name, bool Installed, bool Connected, string SetupState, int Profiles, string? Executable, string? ExtensionPage, string? StoreUrl, string ExtensionPath)`
  - `CompletedDownload(string Id, string? Filename, string? Path)`; `SidecarError(string Title, string Message)`
- Produces (`SidecarClient.cs`):
  - `sealed record SidecarLaunch(string NodeExe, string HostScript, string DataDir, string DownloadDir, string AppExe, bool Packaged, string LogPath, int? BridgePort = null)`
  - `sealed class SidecarException(string message) : Exception(message)`
  - `sealed class SidecarClient : IAsyncDisposable` with `SidecarClient(Stream toSidecar, Stream fromSidecar)`, `static SidecarClient Start(SidecarLaunch launch)`, `Task Ready`, `Task<JsonElement> CallAsync(string method, object? parameters = null, CancellationToken ct = default)`, `Task<T> CallAsync<T>(…)`, events `Changed (Snapshot)`, `Completed (CompletedDownload)`, `OpenProgressRequested (string id)`, `ErrorReported (SidecarError)`, `Exited (int exitCode)`, and `Task ShutdownAsync(TimeSpan timeout)`.
  - Events are raised on the reader thread. Callers marshal to the UI. A pending call fails with `SidecarException("The download service stopped.")` when the stream ends.

- [ ] **Step 1: Scaffold.** `scripts/win.sh 'dotnet new classlib -o app/AwesomeDownloader.Core; dotnet new xunit -o app/AwesomeDownloader.Core.Tests; dotnet new sln --format slnx -o app -n AwesomeDownloader'` and add the projects. Adjust the csprojs to Directory.Build.props. Copy the generated files back into WSL with `rsync` from the mirror, or write them directly in WSL. The repo in WSL is the source of truth.
- [ ] **Step 2: Write the failing tests** (in-memory `Pipe`s stand in for the process)

```csharp
[Fact] public async Task CallAsync_matches_responses_by_id_out_of_order()
// two concurrent calls; fake sidecar answers id 2 then id 1; both tasks get their own result
[Fact] public async Task CallAsync_throws_SidecarException_with_sidecar_message()
// response {"id":1,"error":{"message":"Download not found."}} -> SidecarException.Message == "Download not found."
[Fact] public async Task Change_event_deserializes_snapshot()
// {"event":"change","data":{"downloads":[{"id":"a","status":"downloading","total":10,"downloaded":5,"createdAt":"2026-01-01T00:00:00.000Z","needsReview":false}],"settings":{...},"integration":{...}}}
// -> Changed raised; Downloads[0].Total == 10; CreatedAt.Year == 2026
[Fact] public async Task Ready_completes_on_ready_event()
[Fact] public async Task Pending_calls_fail_when_stream_ends()
// close fromSidecar -> pending CallAsync throws SidecarException("The download service stopped.")
[Fact] public async Task Invalid_line_is_ignored_and_reading_continues()
[Fact] public async Task Start_runs_real_sidecar_and_shuts_down()
// SidecarLaunch with build/runtime/node.exe and sidecar/host.mjs (repo-relative from test assembly), temp dirs, BridgePort 0;
// await Ready; CallAsync<Snapshot>("snapshot").Downloads is empty; ShutdownAsync(5s); Exited raised with 0
```

- [ ] **Step 3: Run** `scripts/win.sh 'dotnet test app/AwesomeDownloader.slnx'`. Expected: FAIL (types missing).
- [ ] **Step 4: Implement.** `Start` uses `ProcessStartInfo` with `UseShellExecute=false`, `CreateNoWindow=true`, all three streams redirected and UTF-8 encodings. Stderr is appended to `LogPath`. Requests are written under a `SemaphoreSlim`. Pending calls live in a `ConcurrentDictionary<int, TaskCompletionSource<JsonElement>>`.
- [ ] **Step 5: Run** the same command. Expected: PASS.
- [ ] **Step 6: Commit** — `feat(app): add sidecar client and protocol models`

---

### Task 5: Core display and policy logic

**Files:**
- Create: `app/AwesomeDownloader.Core/Format.cs`, `ProgressPolicy.cs`, `SemVer.cs`, `StartupRegistration.cs`
- Test: `app/AwesomeDownloader.Core.Tests/FormatTests.cs`, `ProgressPolicyTests.cs`, `SemVerTests.cs`, `StartupRegistrationTests.cs`

**Interfaces** (all static; ports of the named JS, with invariant culture):
- `Format.Bytes(double value) : string`: `renderer/app.js` `bytes`
- `Format.Duration(double seconds) : string`: `duration`
- `Format.TimeLeft(Download d) : string`, `Format.SizeLabel(Download d) : string`, `Format.Percentage(Download d) : double?`
- `Format.StatusOf(Download d) : string`, `Format.CategoryOf(Download d) : string`, `Format.CanResume(Download d) : bool`, `Format.CanPause(Download d) : bool`
- `Format.Matches(Download d, string filter, string? category, string search) : bool` (filter ∈ `all|completed|unfinished|queued`)
- `ProgressPolicy.NeedsCloseChoice(Download? d)`, `ShouldCancelReviewOnClose(Download? d)`, `ShouldCloseForCancelled(Download? d)`: `desktop/progress-window.cjs`
- `SemVer.Compare(string a, string b) : int` accepts an optional leading `v`. Prerelease ranks below release. Numeric prerelease identifiers compare numerically.
- `StartupRegistration.Sync(bool enabled, string exePath, string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run")`. When enabled, writes value `Awesome Downloader` = `"<exePath>" --background`; otherwise deletes it. Either way, it deletes every other value in that key whose data contains `Awesome Downloader.exe` (the Electron exe name).

- [ ] **Step 1: Write the failing tests** with these exact values:

```csharp
Assert.Equal("0 B", Format.Bytes(0)); Assert.Equal("1023 B", Format.Bytes(1023));
Assert.Equal("1.50 KB", Format.Bytes(1536)); Assert.Equal("5120.00 TB", Format.Bytes(5 * Math.Pow(1024, 5)));
Assert.Equal("59 sec", Format.Duration(59)); Assert.Equal("1 min", Format.Duration(60));
Assert.Equal("60 min", Format.Duration(3599)); Assert.Equal("1 hr 1 min", Format.Duration(3661));
// TimeLeft: total 1000, downloaded 400, speed 100 -> "6 sec"; Estimated=true -> "≈ 6 sec"; speed 0 -> ""
// SizeLabel: total null, kind "hls", no stream progress -> "Calculating from segments…"; total null otherwise -> "Not supplied by server"
// Percentage: status "complete" -> 100; total 0 and no stream -> null; downloaded 50 total 200 -> 25
// StatusOf: "active"->"downloading", "probing"->"connecting", "canceled"->"cancelled", null->"queued"
// CategoryOf: "Compressed"->"Archives", "Music"->"Audio", "" -> "Other"
// Matches: filter "queued" accepts status "paused"; search is case-insensitive over filename + url
// ProgressPolicy: NeedsCloseChoice(downloading)=true, (complete)=false, (needsReview)=false, (null)=false;
//   ShouldCloseForCancelled(null)=true, (cancelled)=true, (downloading)=false
// SemVer: Compare("0.1.3","0.1.2")>0; ("0.1.2","0.1.2-preview.4")>0; ("0.1.0-preview.10","0.1.0-preview.4")>0; ("v0.2.0","0.2.0")==0
// StartupRegistration against HKCU\Software\AwesomeDownloaderTests\<guid>\Run (deleted in Dispose):
//   pre-seed "com.awesomedownloader.desktop" = "C:\\old\\Awesome Downloader.exe --background" and "Other" = "x.exe";
//   Sync(true, @"C:\new\AwesomeDownloader.exe", key) -> value "Awesome Downloader" == "\"C:\\new\\AwesomeDownloader.exe\" --background", the old value is gone, "Other" is kept;
//   Sync(false, …) -> "Awesome Downloader" is gone
```

- [ ] **Step 2: Run** `scripts/win.sh 'dotnet test app/AwesomeDownloader.slnx'`. Expected: FAIL.
- [ ] **Step 3: Implement the four files**
- [ ] **Step 4: Run** the same command. Expected: PASS.
- [ ] **Step 5: Commit** — `feat(app): port formatting, close policy, semver and startup registration`

---

### Task 6: Update checker

**Files:**
- Create: `app/AwesomeDownloader.Core/UpdateChecker.cs`
- Test: `app/AwesomeDownloader.Core.Tests/UpdateCheckerTests.cs`

**Interfaces:**
- Produces: `sealed record AvailableUpdate(string Version, Uri InstallerUrl, string Sha256)`
- Produces: `abstract record UpdateResult`, with cases `UpToDate`, `Available(AvailableUpdate Update)` and `Failed(string FriendlyMessage)`
- Produces: `sealed class UpdateChecker(HttpClient http, string currentVersion, string repo = "Ahmadkhattak1/awesome-downloader")`:
  - `Task<UpdateResult> CheckAsync(CancellationToken ct)`. `GET https://api.github.com/repos/{repo}/releases?per_page=20` with a generic `User-Agent: AwesomeDownloader-Updater`. Skip drafts, and skip prereleases unless `currentVersion` contains `-`. Pick the highest `SemVer` tag above the current version that has the assets `Awesome-Downloader-Setup.exe` and `SHA256SUMS.txt`. Read the hash from the SHA256SUMS line ending in `  Awesome-Downloader-Setup.exe`.
  - `Task<string> DownloadAsync(AvailableUpdate u, string directory, IProgress<double>? progress, CancellationToken ct)`. Saves `Awesome-Downloader-Setup.exe` to `directory` and returns its path. Throws `InvalidDataException("The downloaded update failed verification.")` and deletes the file on SHA-256 mismatch.
  - `static string FriendlyError(Exception e)`. Same two messages as `desktop/updater.cjs` `friendlyUpdateError`.
  - `const int CheckIntervalHours = 6`.
- An empty release list or HTTP 404 → `UpToDate` (parity with `noPublishedRelease`).

- [ ] **Step 1: Write the failing tests** with a stub `HttpMessageHandler`:

```csharp
// newer stable release with both assets -> Available("0.2.0", …, "<hash from SHA256SUMS>")
// newer release missing SHA256SUMS.txt -> UpToDate (never offer an unverifiable installer)
// prerelease 0.2.0-preview.1 with current "0.1.2" -> UpToDate; with current "0.1.2-preview.4" -> Available
// draft newer release -> ignored
// 404 -> UpToDate;  HttpRequestException(SocketException) -> Failed("Could not reach GitHub Releases. Check your internet connection and try again.")
// DownloadAsync with wrong bytes -> InvalidDataException and the file does not exist afterwards
```

- [ ] **Step 2: Run** `scripts/win.sh 'dotnet test app/AwesomeDownloader.slnx'`. Expected: FAIL.
- [ ] **Step 3: Implement `UpdateChecker`**
- [ ] **Step 4: Run** the same command. Expected: PASS.
- [ ] **Step 5: Commit** — `feat(app): add verified GitHub Releases update checker`

---

### Task 7: WinUI app shell (lifecycle, single instance, sidecar, tray, notifications)

**Files:**
- Create: `app/AwesomeDownloader/` from the template: `scripts/win.sh 'dotnet new install Microsoft.WindowsAppSDK.WinUI.CSharp.Templates; dotnet new winui -o app/AwesomeDownloader'` (choose the unpackaged option the template offers; if the template has no such flag, apply the Global Constraints csproj properties by hand). Add it to the slnx and reference Core.
- Create: `Program.cs`, `App.xaml(.cs)`, `Services/TrayService.cs`, `Services/Notifications.cs`, `Services/Shell.cs`, `WindowSizing.cs`, `Windows/MainWindow.xaml(.cs)` (placeholder content: a `TextBlock` with the download count)
- Copy: `build/icon.ico` → `app/AwesomeDownloader/Assets/AppIcon.ico`

**Interfaces:**
- Consumes: `SidecarClient`, `SidecarLaunch` (Task 4); `StartupRegistration` (Task 5).
- Produces (on `App`, used by every window task):
  - `static App Current`, `SidecarClient Sidecar`, `Snapshot? Snapshot` (latest), `event EventHandler<Snapshot>? SnapshotChanged` (raised on the UI thread)
  - `void ShowMain()`, `Task OpenProgressAsync(string id)` (Task 9 fills it in; until then it calls `ShowMain`), `void OpenAdd(string? query = null)`, `void OpenOptions()`, `void OpenScheduler()`, `void OpenIntegration()` (stubs until Tasks 10–11)
  - `Task QuitAsync()`: `Sidecar.ShutdownAsync(5 s)`, dispose the tray, `Exit()`
- Produces: `Shell.Open(string path)`, `Shell.OpenWith(string path)` (`%SystemRoot%\System32\OpenWith.exe`), `Shell.Reveal(string? path, string directory)` (`explorer.exe /select,"<path>"`), `Shell.OpenUrl(string url)`. All use `ProcessStartInfo` with `UseShellExecute=true`; arguments are never concatenated into a command line.
- Produces: `WindowSizing.Apply(Window w, int widthDip, int heightDip, int minWidthDip, int minHeightDip)`. Converts DIPs to physical pixels with `GetDpiForWindow(hwnd)/96`, then `AppWindow.Resize` and `OverlappedPresenter.PreferredMinimumWidth/Height`.
- Produces: `Notifications.Show(string title, string body, Action? onClick = null)`. `AppNotificationManager.Default.Register("Awesome Downloader", <icon file Uri>)` is called once at startup; clicks are routed through `NotificationInvoked`.

Decisions:
- `Program.Main` with `DISABLE_XAML_GENERATED_MAIN`: call `AppInstance.FindOrRegisterForKey("AwesomeDownloader.Main")`. If it is not current, `RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs())` and exit. The current instance handles `Activated` with the same rules as `main.cjs:24-28`: `--browser-setup` → `OpenIntegration`; neither `--browser-download` nor `--background` → `ShowMain`.
- Paths: data dir `Path.Combine(Environment.GetFolderPath(UserProfile), ".awesome-downloader")`. Download dir from `SHGetKnownFolderPath(FOLDERID_Downloads)`. Packaged means `<AppContext.BaseDirectory>\runtime\node.exe` exists. Then node = that file and host = `<base>\app\sidecar\host.mjs`. Otherwise (dev) node = `<repo>\build\runtime\node.exe` and host = `<repo>\sidecar\host.mjs`, with `<repo>` found by walking up from the base directory to the folder that contains `package.json`.
- Startup order: start sidecar → await `Ready` → `snapshot` → create tray → create `MainWindow` (shown unless `--background`/`--browser-download`) → `StartupRegistration.Sync` (packaged only) → `uiReady`. Then start a 6 h `PeriodicTimer` for background update checks (UI for results lands in Task 11).
- Main window close → `Cancel=true` and hide (`AppWindow.Closing`), parity with `main.cjs:337`. Tray: tooltip `Awesome Downloader`; menu `Show downloads` / `Quit`; left-click and double-click show main. Use `ForceCreate(false)`.
- `complete` event: show the notification `Download complete` / filename when `NotifyOnComplete`, and `Shell.Reveal` when `RevealOnComplete`.
- `error` event from the sidecar: show a `ContentDialog` with its title and message.
- Unexpected sidecar exit (`Exited` while not quitting): show a `ContentDialog` "Awesome Downloader could not continue" / "The download service stopped unexpectedly. Details are in logs\sidecar.log." with buttons `Restart service` (start a new `SidecarClient` and rewire events) and `Quit`.
- Startup failure (sidecar never sends `ready` within 30 s, or `node.exe` is missing): show the dialog `Awesome Downloader could not start` with the exception message, then quit (parity with `main.cjs:360`).

- [ ] **Step 1: Build.** `scripts/win.sh 'dotnet build app/AwesomeDownloader.slnx -c Debug'`. Expected: 0 errors, 0 warnings.
- [ ] **Step 2: Manual check on Windows.** Launch `scripts/win.sh 'Start-Process app\AwesomeDownloader\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\AwesomeDownloader.exe'` (adjust to the actual output path) and confirm each item:
  - The main window shows "0 downloads" (or the real count from existing history).
  - A second launch focuses the existing window, and only one `node.exe` child exists (`Get-CimInstance Win32_Process -Filter "name='node.exe'"`).
  - Closing the main window hides it, and the tray `Show downloads` brings it back. Task Manager does **not** show the app as "Efficiency mode".
  - Tray `Quit` exits, both processes are gone, and `%USERPROFILE%\.awesome-downloader\bridge.json` is deleted.
  - Killing `AwesomeDownloader.exe` in Task Manager → `node.exe` exits by itself within 5 s.
  - Cold-start timing: with the app closed, run `Measure-Command { Start-Process <exe> -ArgumentList '--browser-download'; while (-not (Test-Path "$env:USERPROFILE\.awesome-downloader\bridge.json")) { Start-Sleep -Milliseconds 100 } }` and confirm it takes **< 6 s**.
- [ ] **Step 3: Commit** — `feat(app): WinUI shell with single instance, sidecar lifecycle and tray`

---

### Task 8: Main window

**Files:**
- Modify: `app/AwesomeDownloader/Windows/MainWindow.xaml(.cs)`
- Create: `app/AwesomeDownloader/DownloadRow.cs`. An `INotifyPropertyChanged` row keyed by `Id`, with display properties computed by `Format.*`.

**Interfaces:**
- Consumes: `App` members (Task 7), `Format` (Task 5), `Shell` (Task 7).

Parity with `renderer/index.html` main pane and `renderer/app.js` (`render`, `updateControls`, `performAction`, `bulkAction`, `removeCompleted`, `matches`, category tree), and with the `Menu.buildFromTemplate` block at `desktop/main.cjs:285-303` (minus the View zoom/fullscreen items):
- Size 805×465 DIP, min 760×450, title `Awesome Downloader`, icon `Assets/AppIcon.ico`.
- `MenuBar` with Tasks / File / Downloads / View / Help. `Ctrl+N` → add, `Delete` → remove selected (`KeyboardAccelerator`). Export writes URLs joined with `\r\n` through `FileSavePicker`. Import uses `FileOpenPicker`, rejects files over 2 MiB with `URL list must be smaller than 2 MiB.`, then calls `add {urls, queueOnly:true}` and shows `Imported N downloads.` with the same detail text.
- Toolbar `CommandBar` with the renderer's buttons (Add URL, Resume, Stop, Stop all, Delete, Delete completed, Options, Scheduler, Start queue, Stop queue, Browser integration). They are enabled exactly as `updateControls` decides, via `Format.CanResume/CanPause`.
- Left `TreeView` categories (All downloads → Video/Audio/Documents/Archives/Programs/Other, plus Unfinished/Finished/Queues). `AutoSuggestBox` search. `ListView` with `SelectionMode=Extended`, columns File name / Size / Status / Time left / Transfer rate / Last try. Click a column header to sort, using the same sort keys as `render`. Double-click a row → `OpenProgressAsync(id)`.
- Rows are reconciled by id on every `SnapshotChanged`: update existing `DownloadRow`s in place, insert new ones and remove missing ones. Never clear and re-add the whole collection, because that loses selection and scroll position.
- An `InfoBar` replaces the toast (7 s, or 14 s for errors). Its status-bar text matches the renderer's `#status-summary` and `#list-count`.
- `open`/`openWith`/`reveal` go through `Shell` and require `status complete` and a non-empty path, with the error text from `main.cjs:220-226`. All other actions call sidecar `action`.

- [ ] **Step 1: Build** with `scripts/win.sh 'dotnet build app/AwesomeDownloader.slnx'`. Expected: 0 warnings.
- [ ] **Step 2: Manual parity check** (run the old Electron app side by side with `npm start` on Windows for comparison):
  - Add two URLs (one large, one small) → both rows appear and update every ~0.5 s with selection kept.
  - Pause/resume one row, then multi-select two rows → Stop pauses both.
  - Category "Video" and search filter the list. A header click sorts it and a second click reverses it.
  - Export, then delete all, then import the exported file → the imported rows are paused, and the dialog text matches.
- [ ] **Step 3: Commit** — `feat(app): main download window`

---

### Task 9: Progress window

**Files:**
- Create: `app/AwesomeDownloader/Windows/ProgressWindow.xaml(.cs)`
- Modify: `App.xaml.cs`. `OpenProgressAsync` keeps a `Dictionary<string, ProgressWindow>` and is wired to `Sidecar.OpenProgressRequested`.

**Interfaces:**
- Consumes: `ProgressPolicy` (Task 5), `WindowSizing` (Task 7), `Format` (Task 5).

Parity with `desktop/main.cjs:171-213` (window creation, close handling) plus the `SnapshotChanged` handling at lines 314-321, and with the renderer's `#details-dialog` (`showDetails`, `renderDetails`, `setDetailTab`, `resizeProgress`, review mode = `openReview`/`dismissReview`):
- Sizes: normal 565×485 min 540×440; review 565×365 min 540×330; complete 480×280 min 470×270; collapsed details are handled the way the `resizeProgress` handler does it.
- Title: `Download File Info` (review), `Download complete` (complete), otherwise `"{floor(pct)}% {filename}"` or `filename`.
- Tabs Download status / Speed limiter / Options on completion (`TabView` or `SelectorBar`). Show the segment map as a row of `Rectangle`s sized by `ConnectionProgress`.
- Closing:
  - If `ShouldCancelReviewOnClose`, call `remove`, then close.
  - Else if `NeedsCloseChoice`, show a `ContentDialog` with the text and buttons from `main.cjs:191` (`Minimize` / `Cancel download`). Minimize calls `OverlappedPresenter.Minimize()`.
  - On sidecar errors, show the error dialogs at lines 187 and 201.
  - Re-entrancy guard: a second close while the dialog is open is ignored.
- On each snapshot: if `ShouldCloseForCancelled`, close the window. On `complete`, close it when `HideCompletionDialog`, otherwise switch to the complete layout.
- Bringing an existing window to front copies `showProgress`: restore, `Activate()`, then set `OverlappedPresenter.IsAlwaysOnTop` true and immediately false.

- [ ] **Step 1: Build.** Expected: 0 warnings.
- [ ] **Step 2: Manual check:**
  - Double-click an active row → a progress window opens, and its title percentage climbs.
  - Close it mid-download → the dialog appears; Minimize keeps the download going; Cancel download stops it and closes the window.
  - Browser download with `confirmBrowserDownloads` on (POST to the bridge as in the Task 3 test, or use the extension) → a review window titled `Download File Info` opens. Closing it removes the pending row.
  - Let a download complete → the window switches to `Download complete` at 480×280.
- [ ] **Step 3: Commit** — `feat(app): progress, review and completion window`

---

### Task 10: Add, Options and Scheduler windows

**Files:**
- Create: `app/AwesomeDownloader/Windows/AddWindow.xaml(.cs)`, `OptionsWindow.xaml(.cs)`, `SchedulerWindow.xaml(.cs)`
- Modify: `App.xaml.cs` (`OpenAdd`, `OpenOptions`, `OpenScheduler`; each keeps one instance per kind and re-activates it)

Parity with renderer `#add-dialog` (`openAdd`, `openAddFromClipboard`, remember-category-path checkbox, `add-later`, schedule), `#settings-dialog` (`openSettings`) and `#scheduler-dialog` (`renderScheduler`), and with `main.cjs` window sizes: Add 565×430 min 520×390 `Download File Info`; Options 540×650 min 500×500 `Options`; Scheduler 550×430 min 500×360 `Scheduler`.
- The directory picker is `FolderPicker` with `WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd)` (required unpackaged).
- Clipboard paste uses `Clipboard.GetContent().GetTextAsync()` when `OpenAdd("paste")` is requested.
- Options `Save` calls sidecar `settings`. Then, when packaged, `StartupRegistration.Sync(settings.StartWithWindows, exe)`. Validation errors from the sidecar show in the form's error `TextBlock` (`settings-error`).
- Schedules use `CalendarDatePicker` + `TimePicker` and send `scheduledAt` as an ISO-8601 UTC string.

- [ ] **Step 1: Build.** Expected: 0 warnings.
- [ ] **Step 2: Manual check:**
  - Add with a custom folder, category and description → the row has those values (inspect `downloads.json`).
  - `Download later` creates a paused row.
  - A schedule 2 minutes ahead starts on time.
  - Options: change connections to 4 and save → the reopened Options shows 4.
  - Toggle Start with Windows → `HKCU\…\Run\Awesome Downloader` appears or disappears (packaged build only; skip in dev).
- [ ] **Step 3: Commit** — `feat(app): add, options and scheduler windows`

---

### Task 11: Browser integration window, icons and update UI

**Files:**
- Create: `app/AwesomeDownloader/Windows/IntegrationWindow.xaml(.cs)`, `Services/IconService.cs`, `Services/UpdateService.cs`
- Modify: `DownloadRow.cs` (file icon), `MainWindow` Help → `Check for updates…`

**Interfaces:**
- Produces: `IconService.ForExtensionAsync(string extension) : Task<ImageSource?>` (cached per extension; `SHGetFileInfo` with `SHGFI_ICON|SHGFI_SMALLICON|SHGFI_USEFILEATTRIBUTES` and no probe file). `IconService.ForFileAsync(string exePath) : Task<ImageSource?>` (large icon). Convert the HICON through `System.Drawing.Icon.FromHandle(...).ToBitmap()` → PNG `MemoryStream` → `BitmapImage.SetSourceAsync`. Destroy the HICON afterwards. Return `null` on failure (the UI shows the monogram, parity with `browserIcon`).
- Produces: `UpdateService.CheckAsync(bool manual)`. Wraps `UpdateChecker` with the same state machine as `desktop/updater.cjs` `createUpdateController`: `checking`, `promptOpen`, a cached `available`, and the dev-mode message `Updates are unavailable in development`. Prompts, notification and dialog copy are verbatim from `updater.cjs` (`Update available`, `Update ready`, `Restart and install`, active-download wording). Installing does: `QuitAsync` work up to sidecar shutdown → `Process.Start(setupPath, "--updated")` → `Exit()`.

Parity with renderer `#integration-dialog` (`renderBrowserGrid`, `showBrowserDetail`, `runBrowserSetup`, `refreshIntegrationInfo`, `browserStatus`) and the `browserSetup` handler at `main.cjs:248-270`:
- Size 700×620 min 620×480, title `Browser integration`. Grid of browser cards; detail view with steps and primary action; `Install from Web Store`. `Copy` puts `extensionPath` on the clipboard. `Show folder` calls sidecar `browserSetup {action:'folder'}` and then `Shell.Open(extensionPath)`.
- While the window is open, poll `integration` every 3 s, as `refreshIntegrationInfo` does. Minimizing the main window closes the integration window (`main.cjs:336`).

- [ ] **Step 1: Build.** Expected: 0 warnings.
- [ ] **Step 2: Manual check:**
  - Integration window lists the installed browsers with their real icons and statuses.
  - Chrome → `Load unpacked` steps → `Show folder` opens Explorer at the extension folder.
  - Rows show the file-type icons for `.zip`/`.mp4`.
  - Help → Check for updates in a dev build shows `Updates are unavailable in development`.
  - Temporarily point `UpdateChecker` at a fork with a newer test release → the prompt, download and `Update ready` dialogs appear with the right text. Revert afterwards.
- [ ] **Step 3: Commit** — `feat(app): browser integration window, file icons and updates`

---

### Task 12: Packaging and installer

**Files:**
- Create: `scripts/package.ps1`, `build/installer.nsi`, `tests/release-metadata.test.mjs`, `scripts/release-metadata.mjs`
- Modify: `build/installer.nsh` (only if a macro name collides), `tests/installer-arguments.test.mjs` (compiler lookup: `NSIS_HOME\makensis.exe`, then `${env:ProgramFiles(x86)}\NSIS\makensis.exe`, then `PATH`, instead of the electron-builder cache)

**Interfaces:**
- Produces: `scripts/package.ps1 [-Version <semver>]` (default: `package.json` version) → `release/Awesome-Downloader-Setup.exe`, `release/SHA256SUMS.txt`, `release/latest.yml`.
- Produces: `scripts/release-metadata.mjs <setupExePath> <version>`, which writes `latest.yml` and `SHA256SUMS.txt` next to the exe. `latest.yml` is electron-updater's format: `version`, `files[0].{url: Awesome-Downloader-Setup.exe, sha512: <base64>, size}`, `path`, `sha512`, `releaseDate` (ISO).

Staging layout (`staging/`, then compiled into the installer):
```
AwesomeDownloader.exe + WinUI self-contained publish output   (dotnet publish -c Release -r win-x64 -p:Version=<v>)
runtime\node.exe                                              (build/runtime/node.exe only; no npm)
app\{core,sidecar,desktop,integration,extension,package.json,package-lock.json}
app\node_modules\                                             (runtime\npm ci --omit=dev on Windows, so ffmpeg-static fetches the win32 ffmpeg.exe)
app\vendor\yt-dlp.exe + *.txt                                 (only if present; core/youtube.mjs resolves ../vendor/yt-dlp.exe)
licenses\  THIRD-PARTY.md  LICENSE                            (same license files as package.json build.extraResources)
```
Exclude `*.test.cjs`/`*.test.mjs`, `desktop/main.cjs`, `desktop/preload.cjs` and `renderer/` once Task 13 has run.

`build/installer.nsi` decisions:
- MUI2, `RequestExecutionLevel user`, `InstallDir "$LOCALAPPDATA\Programs\awesome-downloader"` (the electron-builder per-user default, so upgrades land in the same place), `Name "Awesome Downloader"`.
- It defines what `installer.nsh` expects from electron-builder: `BUILD_RESOURCES_DIR` (= `build`), `APP_EXECUTABLE_FILENAME` (= `AwesomeDownloader.exe`), `INSTALL_REGISTRY_KEY` (= `Software\AwesomeDownloader`), `${isUpdated}` (true when the command line contains `--updated`), the `StdUtils.ExecShellAsUser` call replaced by a plain `Exec` (the installer is never elevated), and it inserts `customPageAfterChangeDir`, `customFinishPage`, `customInstall`, `customUnInstall` at the matching points.
- `.onInit`: when `tasklist` (via `nsExec::ExecToStack`) shows `AwesomeDownloader.exe` or `Awesome Downloader.exe` running, a non-silent install asks "Awesome Downloader is running. Setup will close it; active downloads pause and can be resumed." (OK/Cancel), then runs `taskkill /F /T` on both.
- Electron migration: if `$INSTDIR\resources\app.asar` exists, run `"$INSTDIR\Uninstall Awesome Downloader.exe" /S --updated _?=$INSTDIR` (`--updated` makes the old `customUnInstall` keep the browser registration), then delete `$INSTDIR\resources` and `$INSTDIR\locales`.
- Writes uninstaller `Uninstall Awesome Downloader.exe`, HKCU uninstall key `Software\Microsoft\Windows\CurrentVersion\Uninstall\AwesomeDownloader` (DisplayName, DisplayVersion, Publisher `Awesome Downloader contributors`, UninstallString, QuietUninstallString, InstallLocation, DisplayIcon), Start-menu and desktop shortcuts `Awesome Downloader.lnk`. The uninstaller also deletes the `HKCU\…\Run` value `Awesome Downloader`. It never touches `%USERPROFILE%\.awesome-downloader`.
- Unknown switches such as `--force-run` (sent by electron-updater) are ignored.

- [ ] **Step 1: Write the failing test** `tests/release-metadata.test.mjs`:

```js
// writes a 3-byte fixture exe to a temp dir; runs release-metadata.mjs <exe> 9.9.9
// latest.yml: version: 9.9.9 ; path: Awesome-Downloader-Setup.exe ; size: 3 ;
// sha512 equals createHash('sha512').update(bytes).digest('base64') in both files[0] and top-level
// SHA256SUMS.txt === `${sha256hex}  Awesome-Downloader-Setup.exe\n`
```

- [ ] **Step 2: Run** `node --test tests/release-metadata.test.mjs`. Expected: FAIL.
- [ ] **Step 3: Implement** `scripts/release-metadata.mjs` (stdlib only), `scripts/package.ps1` and `build/installer.nsi`.
- [ ] **Step 4: Run** `node --test tests/release-metadata.test.mjs`. Expected: PASS. Then `scripts/win.sh './scripts/package.ps1'`. Expected: the three release files exist. Then `scripts/win.sh '$env:AWESOME_REQUIRE_NSIS=1; ./build/runtime/node.exe --test tests/installer-arguments.test.mjs'`. Expected: PASS (not skipped).
- [ ] **Step 5: Manual migration check on Windows** (VM or spare user account recommended):
  1. Install the published v0.1.2 Electron `Awesome-Downloader-Setup.exe`. Complete one download, enable browser setup, and confirm `HKCU\…\Run` has the Electron entry.
  2. Run the new `release\Awesome-Downloader-Setup.exe --updated`. Expected: the old files are gone from `%LOCALAPPDATA%\Programs\awesome-downloader\resources`, `AwesomeDownloader.exe` launches, the old download is in the list, and the browser extension still sends downloads.
  3. Sign out and back in: exactly one instance starts (in the tray), and the old Run value is gone.
  4. Uninstall from Settings → Apps: shortcuts and Run value removed; `%USERPROFILE%\.awesome-downloader` still present.
- [ ] **Step 6: Commit** — `build: package WinUI app, Node runtime and sidecar with NSIS`

---

### Task 13: Remove Electron, update CI and docs

**Files:**
- Delete: the Electron files listed under File Structure.
- Modify: `package.json`. Remove `main`, the `start`/`package`/`dist`/`dist:portable` scripts, `electron`, `electron-builder`, `electron-updater`, the `build` block and the `overrides.app-builder-lib` override. Add `"package": "powershell -File scripts/package.ps1"`. Then run `npm install` so `package-lock.json` is regenerated.
- Modify: `.github/workflows/test.yml`. Add a `dotnet` job on `windows-latest`: `actions/setup-dotnet` (pinned by SHA, like the existing actions, `dotnet-version: 10.0.x`), run `./scripts/fetch-node.ps1`, `dotnet test app/AwesomeDownloader.slnx -c Release`. The `installer` job runs `./scripts/package.ps1` instead of `npm run dist` and installs NSIS with `choco install nsis -y` (preinstalled on windows-latest images; keep the install step for determinism).
- Modify: `.github/workflows/release.yml`. Replace `npm run dist` and the SHA step with `./scripts/package.ps1`. Upload `Awesome-Downloader-Setup.exe`, `SHA256SUMS.txt` and `latest.yml`.
- Modify: `README.md` "Develop" section, `docs/RELEASING.md` (all three files must be attached to every GitHub release, otherwise updates are not offered), `CONTRIBUTING.md` if it mentions Electron, `THIRD-PARTY.md` (Node.js runtime license, Windows App SDK, H.NotifyIcon; drop Electron).

- [ ] **Step 1: Confirm nothing references removed files.** Run `git grep -nE "electron|renderer/|preload|progress-window|updater\.cjs|file-icons"`. Expected: matches only in `CHANGELOG`-style history text, `integration/NativeHostLauncher.cs` (`ELECTRON_RUN_AS_NODE`, harmless and left alone) and `integration/native-host.cjs` (left alone).
- [ ] **Step 2: Run** `npm test` (WSL) and `scripts/win.sh 'dotnet test app/AwesomeDownloader.slnx -c Release; ./scripts/package.ps1'`. Expected: all pass, installer built.
- [ ] **Step 3: Push the branch and confirm** both workflows go green on GitHub.
- [ ] **Step 4: Commit** — `chore: remove Electron shell`
