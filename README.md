# Awesome Downloader

A Windows download manager with a compact desktop interface and browser video
buttons. Original open-source implementation; not affiliated with Internet
Download Manager and not a complete feature-for-feature replacement.

**Early preview:** Private/sign-in-required, DRM and live media are unsupported. Please report bugs
without sharing session tokens or signed media links.

## Just want to use it?

Download **Awesome-Downloader-Setup.exe** from the project's
[latest release](https://github.com/AbdulRafay517/awesome-downloader/releases/latest),
then see the [installation and usage guide](docs/INSTALL.md). It is a normal
Windows installer with Start-menu and
desktop shortcuts. No GitHub account, Node.js, or developer tools are needed for
the desktop app.

The installer is currently an unsigned preview (code signing via the
[SignPath Foundation](https://signpath.org/) is pending approval; see
[Code signing policy](#code-signing-policy) below). Browser video buttons require
one manual "Load unpacked" setup; browser-store listings are not available.

## Features

- HTTP(S) downloads with parallel ranges where the server supports them.
- Pause/resume for supported transfers, history, scheduling and speed limits.
- Chrome, Edge, Brave, and Opera media detection and quality selection; selected video/audio tracks
  are combined locally with FFmpeg.
- Download File Info with save location, category, Download Later, Start and Cancel.
- Separate progress and completion windows, duplicate-active-download prevention.

YouTube picks from the browser extension download natively over SABR, reusing the browser's
session; when that session is missing or stops working, the same quality is downloaded with
yt-dlp instead. This is not a promise of universal site support or
DRM circumvention. The legacy manual watch-URL resolver also uses yt-dlp. Firefox YouTube capture has not reached parity.

## Develop

On Windows x64 with the .NET 10 SDK, NSIS and Node.js 22+ (`scripts/setup-windows.ps1`
installs the SDK and NSIS). Node.js is only needed for `npm test` (the extension and
repository tests); the app and `scripts/package.ps1` do not use it:

```powershell
./scripts/fetch-tools.ps1
dotnet test app/AwesomeDownloader.slnx
npm ci
npm test
dotnet run --project app/AwesomeDownloader
```

The app is a WinUI 3 app (`app/`) whose download backend (`app/AwesomeDownloader.Core`)
runs in-process in C#. `fetch-tools.ps1` downloads the pinned FFmpeg and Deno binaries into
`build\runtime` and yt-dlp into `vendor`; run it once before launching from source.
Browser registration from source also needs `integration\native-host.exe`; build it with
`dotnet publish app/AwesomeDownloader.NativeHost -c Release -o integration` (NativeAOT:
needs the Visual Studio C++ build tools). `npm test` covers the browser
extension. When working from WSL, `scripts/win.sh` mirrors the checkout to a Windows folder
and runs a PowerShell command there.

`npm run package` (`scripts/package.ps1`) builds the NSIS installer, `latest.yml` and
`SHA256SUMS.txt` in `release/`, without publishing. See
[release requirements](docs/RELEASING.md) before distributing. Current builds are
unsigned. Version 0.1.1 and later can check GitHub Releases for updates and always
ask before downloading or restarting.

yt-dlp is a required, hash-pinned tool fetched by `scripts/fetch-tools.ps1`; see
[THIRD-PARTY.md](THIRD-PARTY.md). Do not commit its executable.

## Contribute

**New contributor? Start with the [contributor guide and roadmap](docs/CONTRIBUTOR-START-HERE.md).**
It explains the current project stage, issue labels, dependency order and how
to agree on a task before coding. Major goals are delivered through focused,
reviewed PRs; planned platform support is not yet released support.

Bug reports, tests, documentation and pull requests are welcome. See
[CONTRIBUTING.md](CONTRIBUTING.md) and [SECURITY.md](SECURITY.md).
You can fork the project and submit a pull request without repository write access.

High-priority work: YouTube throughput and session refresh, clean-machine
installer testing, browser-store packaging, and accessibility.

## Privacy and licensing

Media request credentials are held in memory, not stored in download history.
History and browser-integration configuration are stored locally in
`%USERPROFILE%\.awesome-downloader`. The bridge is authenticated and loopback-only.
Do not publish this directory or browser profiles in issues.

Original project code is [MIT licensed](LICENSE). Third-party components retain
their own licenses, including GPL-covered FFmpeg components; see
[THIRD-PARTY.md](THIRD-PARTY.md). Proprietary binaries, extracted evidence, local
research and test screenshots are not part of the public source.
Only download content you are permitted to save.

## Code signing policy

Free code signing is provided by [SignPath.io](https://signpath.io/), with a
certificate by the [SignPath Foundation](https://signpath.org/).

- **Committers and reviewers**: Project maintainers (`AbdulRafay517`).
- **Approvers**: Project maintainers (`AbdulRafay517`).
- **Privacy**: This software does not collect or transmit personal data or
  telemetry; see [PRIVACY.md](PRIVACY.md).
