# Changelog

All notable changes to this fork are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/).

## [0.2.3] - 2026-12-05

### Fixed
- **Save image as...** and **Save page as...** no longer trigger both the
  browser downloader and Awesome Downloader; images can still be sent explicitly
  via the right-click **Download with Awesome Downloader** menu.
- Small or cached browser downloads that finish before the extension can pause
  them no longer trigger a duplicate download in Awesome Downloader.

## [0.2.2] - 2026-12-05

### Added
- The browser extension now automatically intercepts HTTP(S) browser downloads and
  forwards them to Awesome Downloader (with captured cookies/headers and automatic
  fallback to the browser if the desktop app is unavailable).
- Added an **Intercept browser downloads** toggle in the extension popup so you
  can pause automatic interception anytime.

## [0.2.1] - 2026-12-05

### Changed
- The browser extension popup and video download bar now adapt to your Windows
  accent color (using Windows 11's light/dark Fluent accent palette and
  contrast-aware button text), updating live when you change your accent color.

## [0.2.0] - 2026-12-03

First release of this fork (AbdulRafay517/awesome-downloader). It was forked from
upstream Ahmadkhattak1/awesome-downloader at v0.1.2 (commit 7c4fcff).

The installer is signed with a **self-signed** certificate. Windows will still
show "Unknown publisher", and SmartScreen may warn on first run.

### Changed
- The desktop app is now a native WinUI 3 app and replaces the Electron shell (#1).
  It follows the system light/dark theme and uses a Mica backdrop (#3).
- The download backend now runs in-process in C# instead of a Node.js sidecar (#4).
  Node.js is no longer shipped or needed at runtime.
- The browser native-messaging host is now a NativeAOT `native-host.exe`. It
  replaces the Node relay (#4).
- YouTube streams that the browser plays over SABR are now downloaded natively.
  yt-dlp is the fallback (#5).
- The extension popup and video bar were restyled to match Windows 11 (#6).
- Update checks and release links now point to this fork.

### Added
- The installer ships a pinned, hash-verified yt-dlp, plus ffmpeg and deno (#4, #5).
- License notices for the .NET runtime, Windows App SDK, H.NotifyIcon,
  Google.Protobuf, FFmpeg and Deno are now included in the installer.
- The release workflow can now sign the app, native host and installer, and can
  publish a GitHub Release (#9).

### Fixed
- Installed builds can load their XAML; the app's PRI index is now generated (#7).
- Brave's native host is registered under Chrome's registry key, so Brave can reach the app (#8).
- Cancel and remove still work when a part file is locked. yt-dlp and ffmpeg now exit together with the app.
- The backend starts even when a running browser connector holds `native-host.exe` open.
- The native host survives malformed input and a partially written `bridge.json`.
- Fixes from a high-severity review of the WinUI port (#2): UI-thread exceptions are logged and contained,
  a failed update-installer start is explained, and the install-folder guard also applies to upgrades.
- Fixed a timing race in the scheduled-download test (#9).

[0.2.3]: https://github.com/AbdulRafay517/awesome-downloader/releases/tag/v0.2.3
[0.2.2]: https://github.com/AbdulRafay517/awesome-downloader/releases/tag/v0.2.2
[0.2.1]: https://github.com/AbdulRafay517/awesome-downloader/releases/tag/v0.2.1
[0.2.0]: https://github.com/AbdulRafay517/awesome-downloader/releases/tag/v0.2.0
