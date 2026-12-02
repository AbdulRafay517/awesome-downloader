# WinUI 3 port: status and follow-ups

Last updated: 2026-12-01. Plan: `docs/superpowers/plans/2026-12-01-winui3-shell.md`.

## Status

- The WinUI 3 port is **merged into `main`** of `AbdulRafay517/awesome-downloader` (PR #1, merge commit `8def50d`), with all CI checks green.
- Electron is gone. The app is a WinUI 3 app (.NET 10, Windows App SDK 2.7.0, unpackaged and self-contained), and the original Node download code runs as a background Node process (`sidecar/host.mjs`).
- Tests at merge: `dotnet test` 45/45. `npm test` passes except a mux test that fails only under WSL/Linux and also fails on `main`.
- No SonarQube project exists for this repo, so there is no Sonar baseline.

## Update 2026-12-02: backend is now C#

- The Node sidecar is gone. The download backend runs in-process in C# (`app/AwesomeDownloader.Core/Backend/`) and the native host is a NativeAOT exe (`app/AwesomeDownloader.NativeHost`). Node is dev/CI-only (extension tests, `scripts/release-metadata.mjs`).
- **SABR is native as of 2026-12-03** (`docs/superpowers/plans/2026-12-03-sabr-native-csharp.md`): browser sessions download in C#, with yt-dlp by itag as the fallback after a restart or a failed session. Still out of scope: live/premiere broadcasts, SSAP ad cuepoints (add if ad-stitched videos stall), PO-token minting and player-response reload (need a JS runtime), and resumable SABR (pause restarts it).
- The release VM upgrade test (below) must also cover upgrading **from the Node-sidecar build**, not only from the Electron v0.1.2 install.
- The "Node sidecar (`sidecar/`)" findings in section 4 are obsolete: that code was replaced by the C# port.

## 1. Release gates (must happen before the first WinUI release)

The full checklist is in `docs/RELEASING.md`, under "First WinUI release".

- [ ] Bump `package.json` above `0.1.2`. Until then, existing users are never offered the new build.
- [ ] Publish as a **full** release, not a prerelease. Attach `Awesome-Downloader-Setup.exe`, `latest.yml` and `SHA256SUMS.txt`.
- [x] Decide whether to ship yt-dlp: shipped. `fetch-tools.ps1` fetches a pinned, hash-verified `vendor\yt-dlp.exe` and `package.ps1` fails without it.
- [ ] **In a VM or spare Windows account**, upgrade a real v0.1.2 Electron install to the new build:
  - one per-user install and one all-users install;
  - once through electron-updater (`--updated --force-run`) and once by running Setup manually;
  - once with the WinUI app itself updating, where Setup must survive the old app exiting.
  - Never run the new installer on the main dev machine: it uninstalls the real Electron install.
- [ ] Product decision: users of an all-users v0.1.2 install need one admin (UAC) prompt to upgrade. Users without admin rights can't upgrade, and other Windows accounts on the same PC lose the app. Accept this, or change the design.
- [ ] Decide whether this fork publishes its own releases. If it does, repoint the following from `Ahmadkhattak1/awesome-downloader` to `AbdulRafay517`:
  - the `UpdateChecker` repo default;
  - the `package.json` `repository` and `bugs` fields;
  - the README release links.

## 1b. Copilot review on PR #1: 5 high-severity issues, fix first

These were raised by the Copilot reviewer on PR #1 after the internal reviews. Fixed on branch `fix/copilot-review-high`.

- [x] **Tests can break the developer's real browser registrations.**
  - Where: `tests/sidecar-host.test.mjs:17`, `app/AwesomeDownloader.Core.Tests/SidecarClientTests.cs:211` and `:238-241`.
  - What happens: the sidecar tests inherit the user's real `APPDATA` and `LOCALAPPDATA`. On startup the host calls `connectInstalledBrowsers`, which re-registers every enabled Chrome/Edge/Brave extension against native-messaging manifests inside the test's temp data dir. Cleanup deletes those manifests, so the user's native-messaging registry entries point at files that no longer exist.
  - Fix: give each spawned sidecar its own `APPDATA` and `LOCALAPPDATA` (temp dirs) through one shared launch helper, in both the Node and the C# tests. This also stops real history and settings leaking into fixtures.
  - **Check now:** these tests already ran on the dev machine's Windows side. Open the installed app's Browser integration window. If the extension doesn't connect, re-run browser setup to repair the registration.
- [x] **A silent install can delete an existing folder's contents.**
  - Where: `build/installer.nsi:217`.
  - What happens: the directory-name safeguard (`directoryLeave`) runs only when the interactive folder page is left. A silent `/S /D=C:\work\project` install skips it. The install then recursively removes `project\app` and `project\runtime`, and a later uninstall `RMDir /r`s the whole folder.
  - Fix: run the folder normalization unconditionally (in `.onInit`, or before any upgrade or removal), silent installs included.
  - Done: the Install section runs the `directoryLeave` guard on every install, including silent installs and upgrades. Still to do: verify `Setup.exe /S /D=C:\some\folder` in the VM.
- [x] **Isolated runs import real history.**
  - Where: `sidecar/host.mjs:34`.
  - What happens: the old `%APPDATA%\Awesome Downloader\downloads.json` is copied into **every** new `--data-dir`, including a scratch dir set through `AWESOME_DOWNLOADER_DATA_DIR`. The engine then resumes queued or due downloads to their saved destinations, so an "isolated" run can write outside its scratch dir.
  - Fix: run the history import only for the default profile, or make it an explicit opt-in flag that isolated launches don't pass.
  - Done: `--import-legacy-history` opt-in flag. The app passes it only when `AWESOME_DOWNLOADER_DATA_DIR` is unset.
- [x] **Shutdown can skip engine cleanup.**
  - Where: `sidecar/host.mjs:106`.
  - What happens: a browser `/formats` request can take about 45 s. `bridge.close()` waits for active requests, so the 5 s watchdog exits before `engine.close()` runs. Transfers are then not cancelled and the final history save is skipped.
  - Fix: start `bridge.close()` and `engine.close()` concurrently (`Promise.allSettled`), so a browser request can't block engine cleanup.
- [x] **Native-messaging registration in tests (same root cause as the first item).** Isolating `APPDATA` alone still exposes the real `LOCALAPPDATA` browser profiles. Fix this together with the first item.

## 2. Pending manual checks (no automated coverage)

- [ ] Compare the Electron and WinUI windows side by side.
- [ ] Mouse and keyboard input:
  - Ctrl/Shift multi-select;
  - Ctrl+N and Ctrl+F;
  - Delete while typing in the Find box;
  - Enter and Esc in forms.
- [ ] Tray:
  - the menu works;
  - Quit removes `bridge.json`;
  - Task Manager does **not** show "Efficiency mode";
  - a second launch focuses the existing window.
- [ ] Opening a completed file. Open folder (Reveal) on paths containing spaces or commas.
- [ ] Import rejects files over 2 MiB.
- [ ] Progress window:
  - typing a speed limit and clicking Apply saves it;
  - the folder picker and "Remember this folder";
  - error dialogs;
  - hide-completion.
- [ ] Add window:
  - the folder picker is modal;
  - layout with a 12-hour time picker;
  - picking a date from the calendar in a non-UTC time zone.
- [ ] Start with Windows in an **installed** build: the Run value is written, and survives Options → OK.
- [ ] Browser integration: Show folder / Copy path (Brave was the only browser available for testing).
- [ ] Browser extension → native host → app cold start with a real extension. This was only simulated.
- [ ] The update flow against a real release: prompt → download → "Update ready" → install.

## 3. Planned change: follow the system theme with a Mica backdrop

**Current state:** every window forces `RequestedTheme="Light"` on a solid `#F0F0F0` root, copying the old Electron look. No window sets a backdrop. Inner panels hard-code colors (`White`, `#AAAAAA`, `#8999AD`, `#CCCCCC`, `#D4D0D7`, `#E4E4E4`, `#F5FAFF` and others). Dialogs copy the theme of the root they are shown on (`App.xaml.cs` `ShowDialogAsync`).

Files: `app/AwesomeDownloader/Windows/{Main,Progress,Add,Options,Scheduler,Integration}Window.xaml`.

To do:
- [x] Remove `RequestedTheme="Light"` and the root `Background="#F0F0F0"` from all six windows.
- [x] Replace hard-coded colors with WinUI theme resources so dark mode stays readable: `LayerFillColorDefaultBrush`, `CardBackgroundFillColorDefaultBrush`, `CardStrokeColorDefaultBrush`, `ControlStrokeColorDefaultBrush`, `TextFillColorSecondaryBrush`, and an accent brush for the progress and segment bars.
- [x] Set `SystemBackdrop = new MicaBackdrop()` on each window. Extend content into the title bar, or make the title bar area transparent, so Mica shows.
  - Done in `WindowChrome.Apply`: Mica, content extended into the title bar, and the WinUI `TitleBar` control for the icon, title and drag area. Code-built brushes (Integration cards, the segment bar) are looked up at render time, so a live light/dark switch reaches them on their next re-render.
- [x] Make sure dialogs follow the theme. Today `ShowDialogAsync` copies `root.RequestedTheme`; with the system theme it should inherit.
- [ ] On Windows 10, Mica isn't supported and the app falls back to a solid background. That is acceptable, since the app's minimum is 10.0.17763.
- [ ] Verify light and dark mode with screenshots of every window. This was a deliberate departure from the Electron look, so call it out in the PR.

## 4. Known minor issues (deferred during review)

Fix these opportunistically. None of them blocks a merge.

### Installer / packaging (`build/installer.nsi`, `scripts/package.ps1`)
- [x] **Bare install folder:** an install folder inherited from a legacy install skipped the name guard in `directoryLeave`. If that folder had a non-app name, uninstall ran `RMDir /r` on it.
  - Fixed: the guard now runs in the Install section for upgrades too. Legacy v0.1.x used `oneClick: false`, so its default folder is `Awesome Downloader` and is unchanged. A custom-named legacy folder gets an `Awesome Downloader` subfolder, after the old uninstaller has cleared the old folder.
  - VM check: upgrade a v0.1.2 install that was put in a custom folder such as `C:\Tools`.
- [ ] **Sidecar grace period:** Setup waits a fixed 2 s for the sidecar to exit. Poll until `runtime\node.exe` is unlocked instead, because the sidecar's own backstop is 5 s.
- [ ] **Stale Run value after upgrade:** after an upgrade where the user unticks Run on the finish page, the Run value and `runtime-path.txt` point at the old Electron exe until the first WinUI launch. Always launch after an upgrade, or write the Run value from the installer.
- [ ] **App survives the force-kill:** if the app is still running after Setup force-kills it, the install continues. This leads to the NSIS retry dialog or a mixed-version install. Consider aborting.
- [ ] **Failure message wording:**
  - The failure message claims "Nothing was changed", but the HKCU values were already written before the old uninstall ran. Write them after it succeeds.
  - The per-user failure message mentions a permission prompt that never appears.
  - The uninstaller reuses Setup's "Setup will close it" wording.
- [ ] **Running-app detection:** `isRunning` relies on tasklist's CSV output starting with a quote, and has no USERNAME/session filter, so another user's process counts as running.
- [ ] **Stale Settings → Apps entry:** a legacy install with `app.asar` or registry keys but no old uninstaller skips the upgrade and leaves a stale entry in Settings → Apps.
- [ ] **Re-install leftovers:** re-installing wipes only `app\` and `runtime\`, so stale root DLLs remain. The uninstall key lacks `EstimatedSize`, `NoModify` and `NoRepair`.
- [ ] **Program Files path:** a fresh install uses `$LOCALAPPDATA\Programs` rather than `FOLDERID_UserProgramFiles`.
- [ ] **Version drift:** `package.ps1 -Version` can differ from the staged `package.json`.
- [ ] **Packaging comment:** the H.NotifyIcon license comment says "(v2.4.1)", but the text came from the default branch.
- [ ] **Execution policy:** the `package` npm script lacks `-ExecutionPolicy Bypass`.
- [ ] **CsWinRT license:** `WinRT.Runtime.dll` and `Microsoft.Windows.SDK.NET.dll` ship without a license notice in `licenses\`.

### App lifecycle / reliability (`app/AwesomeDownloader`)
- [ ] **Log handler ordering:** `UnhandledException` writes the log before setting `e.Handled`. Set `Handled` first.
- [ ] **Unbounded `app.log`:** it is truncated only at startup, so a subscriber that fails on every tick grows it for the whole session.
- [ ] **Unguarded `TryEnqueue` calls:** two remain, at `MainWindow.xaml.cs:231` and `Notifications.cs:20`. Route them through `App.Post`.
- [ ] **Fire-and-forget tasks:** `_ = OpenProgressAsync(...)` and `_ = ShowDialogAsync(...)` inside `Post` lose their exceptions.
- [ ] **Re-entrant quit:**
  - `QuitAsync` is not memoized. A double Quit, or a Quit during `uiReady`, can show a spurious "could not start".
  - The failed-installer MessageBox pumps messages, so a tray Exit can re-enter `QuitAsync`.
- [ ] **Startup error dialog:** a sidecar `error` dialog forces the main window open even for `--background` / `--browser-download` launches.
- [ ] **Shared dialog gate:** it serializes dialogs across windows. A minimized progress-window dialog delays app-level errors, and clicking X on a progress window does nothing while a main-window dialog is open.
- [ ] **Strict deserialization:** one malformed history record makes startup fail and silently drops `change` events.
- [ ] **Update flow:**
  - a stalled update download keeps `_promptOpen` set, which blocks later prompts;
  - choosing "Later" at "Update ready" forces a re-download;
  - the temp folder is never cleaned.
- [ ] **H.NotifyIcon dependency:** `System.Drawing.Common` comes in only transitively through H.NotifyIcon. Pin it if that changes.

### Windows / UI
- [ ] **Main window:**
  - Resume is enabled if any selected row needs review, but the click routes by the primary row only;
  - the primary row can shift after a sort.
- [ ] **Main window:** an empty filename isn't treated the way JS `||` treats it (use `IsNullOrEmpty`).
- [ ] **Main window:**
  - the tooltip is reset on every 0.5 s tick;
  - TreeView arrow keys don't change the filter;
  - the toolbar clips at the 760 DIP minimum width;
  - Reveal with no folder throws a `Process.Start("")` toast.
- [ ] **Main window:**
  - the Delete guard can't tell an accelerator from a mouse click on the menu item;
  - the About version is blank if `InformationalVersion` is null.
- [ ] **Progress window:**
  - the review-path error dialog has no re-entrancy guard;
  - `RenderRows` / `SegmentRows.ItemsSource` are rebuilt every snapshot, which resets scroll position;
  - NumberBox Enter doesn't apply;
  - fractions aren't rounded.
- [ ] **Options:** NumberBoxes accept fractions and silently clamp. Set `SmallChange=1` and round.
- [ ] **Add:**
  - a half-filled date/time schedule behaves differently from `datetime-local` (untested);
  - `CalendarDatePicker.Date` is read via `.DateTime` (use `.LocalDateTime`).
- [ ] **Add / Options / Scheduler:**
  - Esc doesn't close the window;
  - Enter doesn't submit. In Add, Enter should default to Download Later.
  - The Scheduler error InfoBar never auto-hides.
- [ ] **Integration:**
  - the minimize-closes-integration check fires on every window change, not only on the transition to minimized;
  - Copy path's `First()` throws if a poll dropped the browser;
  - a failed icon load is cached as null;
  - the 32 px icon is upscaled to 36 DIP.
- [ ] **Updater:**
  - a malformed release entry fails the whole check instead of skipping that entry;
  - `File.Delete(partial)` in the catch can mask the original exception;
  - progress never reaches 1.0 without Content-Length;
  - `InstallerUrl` isn't restricted to https;
  - the outer 404 catch is dead code.

### Core library (`app/AwesomeDownloader.Core`)
- [ ] **`SidecarClient` shutdown and errors:**
  - `ShutdownAsync` can wait twice the timeout;
  - a log dir built from a bare filename throws;
  - the drain catch is too narrow.
- [ ] **`SidecarClient` process handling:**
  - a missing `node.exe` throws `Win32Exception` instead of `SidecarException`;
  - a `Kill` `Win32Exception` isn't caught;
  - `DisposeAsync` isn't idempotent.
- [ ] **`SidecarClient` performance and size:**
  - `JsonDocument.Parse("null")` runs on every null result;
  - a blocked stdin write ignores the caller's cancellation token;
  - the file is about 215 lines.
- [ ] **`Format`:**
  - `Bytes` uses `"0.00"`, which rounds near-ties differently from JS `toFixed` (consider `"F2"`);
  - power is clamped for sizes between 0 and 1;
  - Numeric vs JS truthiness differs for negative or NaN values.

### Node sidecar (`sidecar/`)
- [ ] **Shutdown and startup:**
  - no `process.stdout` `'error'` (EPIPE) handler;
  - a request that arrives during shutdown can still call `engine.add`;
  - startup writes (`native-host.cmd`, `desktop-launch.json`, `fs.cp`) are unguarded.
- [ ] **Startup ordering:**
  - `--data-dir` accepts a following flag as its value;
  - `ready` is emitted only after the browser scan.
- [ ] **`protocol.mjs` error handling:**
  - a throw in `onMessage` is reported as an invalid line;
  - the dispatcher sends a double response if `send` throws.

### Dev tooling (`scripts/`)
- [ ] **`win.sh` sync:**
  - rsync excludes aren't anchored;
  - its `--delete` removes generated files on the mirror (`integration/native-host.exe` etc.).
- [ ] **`win.sh` input handling:**
  - no check that the `%USERPROFILE%` lookup returned something;
  - fails on an apostrophe in the path or on empty args.
- [ ] **Setup scripts:**
  - `setup-windows.ps1` exits 0 when winget is missing;
  - 3010 / "already installed" exit codes are treated as failures.
- [ ] **`fetch-node.ps1`:**
  - a partial expand leaves a `build\node-v…` dir behind;
  - `build/runtime.zip` isn't gitignored.
- [x] **CI:**
  - `npm ci` was flaky on the `ffmpeg-static` download (GitHub status 618). It now retries up to 3 times in `test.yml`, `release.yml` and `package.ps1`. An npm cache wouldn't help, because the ffmpeg download happens in the install script, not from the npm registry.
  - The installer job no longer runs the redundant root `npm ci` / setup-node. Its test runs on `build\runtime\node.exe`.

### Test gaps
- [ ] **Sidecar:**
  - the bridge-failure `error` event;
  - the `shutdown` method;
  - history migration;
  - the packaged copy;
  - `native-host.cmd` / `desktop-launch.json` contents;
  - proof that `console.log` goes to stderr.
- [ ] **Protocol:**
  - split UTF-8;
  - blank and non-object lines;
  - `toString` / `__proto__` as method names;
  - a trailing partial line.
- [ ] **Core:**
  - `StartupRegistration` with a missing key, case variants, and the own-value guard;
  - `Matches` "unfinished";
  - the `done` / `error` aliases.
- [ ] **Updater:**
  - timeout → Failed;
  - picking the highest of several releases;
  - skipping non-semver tags;
  - cleanup on a locked rename;
  - a `Show folder` / `Copy path` path test.
- [ ] **Core test cleanup:** catches only `IOException`.

## 5. Housekeeping

- [ ] Delete the gitignored working folder `.superpowers/sdd/2026-12-01-winui3-shell/` (a safety hook blocked automatic deletion).
- [ ] Delete `C:\Users\abdul\dev\ad-scratch` (about 2 MB of smoke-test scratch).
- [ ] Optionally delete the remote branch `feat/winui3-shell`.
