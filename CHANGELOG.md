# Changelog

All notable changes to this fork are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.4.0] - 2026-12-24

### Added
- Torrents: download and seed from magnet links and `.torrent` files, in the same
  list as file downloads. Nothing downloads until you press **Start** in the
  add-torrent window, where you choose the files, folder and category.
- Magnet links and `.torrent` files can be opened from Windows and the browser, and
  a `.torrent` file that finishes downloading opens the add-torrent window. The
  installed app registers for them while **Open magnet links and .torrent files with
  Awesome Downloader** is on, which is the default. If another torrent client is
  registered too, choose Awesome Downloader once under **Settings → Apps → Default apps**.
- **Add URL** accepts magnet links and has an **Open torrent file…** button.
- **Torrents**, **Downloading** and **Seeding** views in the sidebar, with upload
  speed, seeds and peers, and ratio columns.
- A details pane for the selected torrent, with General, Files, Peers and Trackers
  tabs. File priorities and trackers can be changed while the torrent runs.
- A right-click menu for torrents: force a re-check, download in sequential order,
  move the files, open the folder and copy the magnet link.
- Seeding stops at a ratio (1.0 by default) or after a number of minutes.
- Torrents that were downloading or seeding carry on when the app starts again.
- Torrent options: active torrents, speed limits, listening port and automatic port
  forwarding, DHT, peer exchange, local discovery, encryption and an IP blocklist.

### Changed
- The Add URL window is slightly larger, to fit the new button.
- The privacy policy now covers torrents, which connect to trackers and other peers.

### Known limitations
- The torrent library decodes file lists received from other peers before the app
  can check them, so a magnet link made for a deliberately malformed torrent could
  crash the app. `.torrent` files are checked first and are not affected.
- **Export → To text file** leaves torrents out.

## [0.3.0] - 2026-12-23

### Added
- The category sidebar in the main window can be resized by dragging its edge or
  with the arrow keys.

### Fixed
- Intercepted downloads no longer also open the browser's own save prompt in
  Chrome, Edge, Brave and Opera. The prompt appears only when the browser keeps
  the download.
- The in-page video bar is hidden while a video or player is fullscreen. A
  fullscreen (F11) browser window still shows it.
- The download progress window remembers whether details are shown or hidden.
- **Open**, **Open with…** and **Open folder** now close the download complete
  dialog.

### Changed
- The privacy policy now covers automatic interception, which has sent file
  downloads from the browser to the app by default since 0.2.2.
- New user and development guides replace the installation guide.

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

[Unreleased]: https://github.com/AbdulRafay517/awesome-downloader/compare/v0.4.0...HEAD
[0.4.0]: https://github.com/AbdulRafay517/awesome-downloader/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/AbdulRafay517/awesome-downloader/compare/v0.2.3...v0.3.0
[0.2.3]: https://github.com/AbdulRafay517/awesome-downloader/compare/v0.2.2...v0.2.3
[0.2.2]: https://github.com/AbdulRafay517/awesome-downloader/compare/v0.2.1...v0.2.2
[0.2.1]: https://github.com/AbdulRafay517/awesome-downloader/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/AbdulRafay517/awesome-downloader/releases/tag/v0.2.0
