<p align="center">
  <img src="assets/app-icon.png" width="96" height="96" alt="Awesome Downloader icon">
</p>

<h1 align="center">Awesome Downloader</h1>

<p align="center">
  A Windows download manager that takes over browser downloads and saves web videos.
</p>

<p align="center">
  <a href="https://github.com/AbdulRafay517/awesome-downloader/actions/workflows/test.yml"><img src="https://github.com/AbdulRafay517/awesome-downloader/actions/workflows/test.yml/badge.svg" alt="Windows tests"></a>
  <a href="https://github.com/AbdulRafay517/awesome-downloader/releases/latest"><img src="https://img.shields.io/github/v/release/AbdulRafay517/awesome-downloader" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/AbdulRafay517/awesome-downloader" alt="MIT license"></a>
  <img src="https://img.shields.io/badge/platform-Windows%20x64-0078D4" alt="Windows x64">
</p>

---

Start a download in your browser and Awesome Downloader picks it up: it splits the file across several connections, lets you pause and resume, and files it by category. Play a video and a **Download this video** button appears above the player.

It is an original open-source project, inspired by Internet Download Manager but not affiliated with it, and not a feature-for-feature replacement. It is an early preview.

## Features

- **Faster transfers.** Downloads use several connections at once when the server allows it, with pause, resume and a speed limit.
- **Takes over browser downloads.** The extension hands file downloads to the app. If the app can't take one, your browser downloads it as usual.
- **Saves web videos.** Choose a quality in Chrome, Edge, Brave or Opera. Separate video and audio tracks are joined on your PC with FFmpeg.
- **Downloads and seeds torrents.** Open a magnet link or a `.torrent` file, choose the files you want, and follow the torrent in the same list as your other downloads. Seeding stops at a ratio or time you set.
- **Asks before it saves.** Set the name, folder and category, then start now or later.
- **Schedules and queues.** Start a download at a set time, or run everything that is waiting.
- **Feels native.** A WinUI 3 app that follows your Windows theme and stays in the tray.
- **Local and private.** No account, no telemetry. History and settings stay on your PC.

DRM-protected, private and live media are not supported, and not every site works. Only download content you are permitted to save.

## Install

1. Download **`Awesome-Downloader-Setup.exe`** from the [latest release](https://github.com/AbdulRafay517/awesome-downloader/releases/latest).
2. Run it. The app installs for your account only. Optional browser setup asks for administrator permission.
   The installer is signed with a self-signed certificate, so Windows may show an unknown-publisher or SmartScreen warning.
3. Open **Browser Integration** in the app, choose your browser and follow the steps. See [Connect your browser](docs/user-guide.md#connect-your-browser).

**Requirements:** Windows 10 or 11 on a 64-bit Intel or AMD PC.

## Use it

| Do this | To |
| --- | --- |
| Download a file in your browser | Send it to Awesome Downloader |
| Play a video, then **Download this video** | Choose a quality and save it |
| Right-click a link → **Download with Awesome Downloader** | Send one link, image, video or audio file |
| Click a magnet link, or open a `.torrent` file | Choose a torrent's files, then start it |
| <kbd>Ctrl</kbd>+<kbd>N</kbd> | Add one or more URLs or magnet links, or choose a `.torrent` file |
| <kbd>Ctrl</kbd>+<kbd>F</kbd> | Search your downloads |
| Close the main window | Keep downloading in the tray |
| **Tasks → Exit** | Quit |

To keep downloads in the browser for a while, turn off **Intercept browser downloads** in the extension's popup.

## Documentation

- [User guide](docs/user-guide.md): install, browser setup, everyday use, torrents, options, updates and troubleshooting
- [Development guide](docs/development.md): architecture, building from source, tests, versioning and releases
- [Changelog](CHANGELOG.md)
- [Privacy policy](PRIVACY.md)

## Contributing

Bug reports, tests, documentation and pull requests are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) to get started, and follow the [Code of Conduct](CODE_OF_CONDUCT.md). Report security issues privately as described in [SECURITY.md](SECURITY.md).

## License

Awesome Downloader is released under the [MIT License](LICENSE). Bundled components keep their own licenses, including the GPL-covered FFmpeg build; see [THIRD-PARTY.md](THIRD-PARTY.md).

This is a fork of [Ahmadkhattak1/awesome-downloader](https://github.com/Ahmadkhattak1/awesome-downloader).
