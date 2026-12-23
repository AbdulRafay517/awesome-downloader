# Awesome Downloader development guide

- [Architecture](#architecture)
- [Repository layout](#repository-layout)
- [Set up a development environment](#set-up-a-development-environment)
- [Run tests](#run-tests)
- [Build the installer](#build-the-installer)
- [Versioning and releases](#versioning-and-releases)

## Architecture

Three programs work together.

```
Browser extension (JavaScript, MV3)
  detects media, intercepts downloads
        │ native messaging (JSON on stdin/stdout)
        ▼
native-host.exe (C#, NativeAOT)
  checks each message, starts the app if it is closed
        │ HTTP on 127.0.0.1 with a bearer token
        ▼
AwesomeDownloader.exe (C#, WinUI 3)
  windows, tray, updates
  AwesomeDownloader.Core, in the same process:
    download engine, HLS, YouTube, history, browser registration
        │
        ▼
  FFmpeg (join tracks) · yt-dlp and Deno (YouTube fallback)
```

- **Extension** (`extension/`). `background.js` is the service worker; `content.js` draws the button over videos in every frame; the `youtube-*.js` files read YouTube's player data. The same code runs in Chromium and Firefox with separate manifests.
- **Native host** (`app/AwesomeDownloader.NativeHost`). Reads the port and token from `bridge.json` in the data folder and forwards the request.
- **Core** (`app/AwesomeDownloader.Core`). Has no UI. It publishes snapshots of its state; the app sends it commands through `BackendHost.CallAsync`.
- **App** (`app/AwesomeDownloader`). Every window renders from the latest snapshot.

User data lives in `%USERPROFILE%\.awesome-downloader`. Set `AWESOME_DOWNLOADER_DATA_DIR` to use another folder.

### How interception avoids two prompts

Chromium asks extensions for a file name (`downloads.onDeterminingFilename`) before it opens its own save prompt, and waits for the answer. The extension holds that answer while it hands the download to the app:

- The app accepts: the extension cancels the browser's download, and the browser's prompt never opens.
- The app declines or can't start: the extension answers, and the browser carries on as if nothing happened.

Pausing the download from `downloads.onCreated` is not enough, because the prompt opens anyway. Firefox has only that event, so both prompts can appear there.

### Rules to keep

1. **Never lose a download.** If the handoff fails, the browser must finish the job.
2. **The bridge stays local and authenticated.** It listens on loopback only and checks the token, the host and the origin of each request.
3. **Credentials stay in memory.** Cookies, authorization headers and streaming sessions are never written to history or logs.
4. **A page can't choose a path or an action.** Browser requests carry download data only.

## Repository layout

| Path | Contents |
| --- | --- |
| `app/AwesomeDownloader/` | WinUI 3 app: windows, tray, notifications, updates |
| `app/AwesomeDownloader.Core/` | Download backend and shared logic |
| `app/AwesomeDownloader.NativeHost/` | Native messaging host |
| `app/AwesomeDownloader.Core.Tests/` | xUnit tests for the backend and native host |
| `extension/` | Browser extension and its tests (`*.test.cjs`) |
| `integration/` | Scripts that package the extension and register the host by hand |
| `build/` | NSIS installer sources and license notices |
| `scripts/` | Setup, tool download, packaging, WSL helper |
| `tests/` | Node tests for manifests and the installer |
| `docs/` | User and developer documentation |

## Set up a development environment

Develop on Windows x64 with:

- .NET 10 SDK and NSIS (`scripts/setup-windows.ps1` installs both)
- Node.js 22 or newer, for the extension tests
- Visual Studio Build Tools with the C++ workload, for the NativeAOT host

```powershell
git clone https://github.com/AbdulRafay517/awesome-downloader.git
cd awesome-downloader
npm ci
./scripts/fetch-tools.ps1
dotnet publish app/AwesomeDownloader.NativeHost -c Release -o integration
dotnet run --project app/AwesomeDownloader
```

`fetch-tools.ps1` downloads the pinned FFmpeg, Deno and yt-dlp builds and checks their hashes. Don't commit them.

To test the extension, load the `extension/` folder with **Load unpacked** on the browser's extensions page. After you change it, reload the extension there and reload open video tabs.

> A development build registers itself as your browser's native host and uses your real data folder. If you also use the installed app, close it first, and start it again when you finish so that it registers itself again.

### Work from WSL

`scripts/win.sh` copies the checkout to a Windows folder and runs a PowerShell command there:

```bash
scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release"
```

It mirrors to `%USERPROFILE%\dev\awesome-downloader` and deletes files there that are not in the checkout. Set `WIN_ROOT` to give each worktree its own folder.

## Run tests

```powershell
npm test                                    # extension, manifests, installer
dotnet test app/AwesomeDownloader.slnx      # backend and native host
dotnet build app/AwesomeDownloader          # the app itself
```

`dotnet test` does not build the WinUI app, so build it as well after changing `app/AwesomeDownloader`. CI runs the tests and builds the installer, which includes the app, on every push and pull request.

The tests use local servers and fake browser APIs. Check changes to interception, the video button or a window by hand in a real browser and the running app, and say in the pull request what you checked.

## Build the installer

```powershell
npm run package
```

This runs `scripts/package.ps1`, which publishes the app and native host, adds the tools, extension and license notices, and builds the installer. Nothing is published.

| File in `release/` | Purpose |
| --- | --- |
| `Awesome-Downloader-Setup.exe` | Installer for users |
| `latest.yml` | Update feed that installed apps read |
| `SHA256SUMS.txt` | Checksum of the installer |

Set `SIGNING_CERT_PFX` to a `.pfx` path and `SIGNING_CERT_PASSWORD` to its password to sign the build.

## Versioning and releases

Awesome Downloader follows [Semantic Versioning](https://semver.org).

- **Major** for changes that break saved settings or history, or remove features.
- **Minor** for new features.
- **Patch** for fixes.

While the version is below 1.0.0, a breaking change raises the minor version.

The version lives in four files, which must agree:

- `package.json` (`version`), the source of truth: the app, installer and `latest.yml` take their version from it
- `package-lock.json`, in two places; `npm version` updates it
- `extension/manifest.json` and `extension/manifest.firefox.json` (`version`); `npm test` fails if they differ from `package.json`

### Changelog

Every user-visible change gets a line under `## [Unreleased]` in [CHANGELOG.md](../CHANGELOG.md), in the same pull request. The format follows [Keep a Changelog](https://keepachangelog.com).

### Publish a release

1. Set the version:

   ```bash
   npm version X.Y.Z --no-git-tag-version
   ```

   Then set the same version in both extension manifests.
2. In `CHANGELOG.md`, rename `## [Unreleased]` to `## [X.Y.Z] - YYYY-MM-DD`, add an empty `## [Unreleased]` above it, and update the links at the bottom.
3. Commit as `release: vX.Y.Z` and merge to `main`.
4. Go through the [release checklist](RELEASING.md).
5. Run the release workflow on `main`:

   ```bash
   gh workflow run release.yml --ref main -f publish=true
   ```

The workflow tests, builds and signs the installer, then creates the `vX.Y.Z` tag and a GitHub release with that version's changelog section as its notes. Don't push the tag yourself: the workflow stops if it already exists. Leave out `-f publish=true` to get a test build as a workflow artifact.

Installed apps offer the update at their next check. They ignore pre-releases.
