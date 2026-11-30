# Third-party media component

This application uses ffmpeg-static 5.3.0 (GPL-3.0-or-later) to supply FFmpeg binary release b6.1.1. FFmpeg remains a separate executable invoked for local media assembly/conversion.

Package source, license and binary provenance: https://github.com/eugeneware/ffmpeg-static

Binary release and associated source/build information: https://github.com/eugeneware/ffmpeg-static/releases/tag/b6.1.1

FFmpeg source and licensing: https://ffmpeg.org/download.html and https://ffmpeg.org/legal.html

Bundled dependency license files retain their upstream notices. The installer
includes FFmpeg's GPL text and build provenance under `licenses`.
Corresponding source/build material for this exact binary and its linked libraries
must be prepared before a public binary release; upstream links here alone are not
a completed redistribution audit. See docs/RELEASING.md.

# YouTube SABR transport

The browser-capture download path uses `googlevideo` 5.0.1, an MIT-licensed library for YouTube's UMP/SABR transport. Awesome Downloader supplies its own browser-session capture, format selection, desktop handoff, file writing, muxing, and user interface.

Source and license: https://github.com/LuanRT/GoogleVideo

# YouTube extraction

The Windows build includes yt-dlp 2026.08.19 from its official GitHub release,
SHA-256 `66674953fe251b89f4d08c5f0e35e0728679bd67ab3d7d05c0562af101dd3e7a`.
Source: https://github.com/yt-dlp/yt-dlp/tree/2026.08.19 . The core is public domain;
the Windows executable includes additional components under their own licenses.
Full upstream notices are included in `vendor/LICENSE.txt` and
`vendor/THIRD_PARTY_LICENSES.txt`, copied to the installed `app\vendor` folder.
This is an independent extractor, not recovered IDM implementation code.

# Node.js runtime

The installer bundles the Node.js 22 runtime (`runtime\node.exe`), pinned and
checksum-verified by `scripts/fetch-node.ps1`. Node.js is MIT-licensed; its license
(which also lists the licenses of its bundled components) ships as
`licenses\Node-LICENSE.txt`.

# .NET runtime

The app is published self-contained, so it carries the .NET runtime (MIT). Its
`LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT`, taken from the
`Microsoft.NETCore.App.Runtime.win-x64` runtime pack the build used, ship as
`licenses\dotnet-runtime-LICENSE.txt` and `licenses\dotnet-runtime-THIRD-PARTY-NOTICES.txt`.

# WinUI 3 shell

The desktop shell is built on the Windows App SDK 2.7.0 (`Microsoft.WindowsAppSDK`),
shipped self-contained. The NuGet package is distributed under the Microsoft Software
License Terms for the Windows App SDK (its `license.txt`), which permit redistributing
the files the package places with the application. The SDK's source is MIT-licensed:
https://github.com/microsoft/WindowsAppSDK . The package's `license.txt` and `NOTICE.txt`
ship as `licenses\WindowsAppSDK-LICENSE.txt` and `licenses\WindowsAppSDK-NOTICE.txt`.

The tray icon uses H.NotifyIcon.WinUI 2.4.1, an MIT-licensed library:
https://github.com/HavenDV/H.NotifyIcon . Its NuGet package carries no license file, so
the upstream `LICENSE.md` is kept in `build\licenses` and ships as
`licenses\H.NotifyIcon-LICENSE.txt`.

# Where the notices ship

Every license file named above is installed in the `licenses` folder next to
`AwesomeDownloader.exe`; `scripts/package.ps1` fails the build if any is missing.
