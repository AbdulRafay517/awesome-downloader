# Third-party media component

This application bundles the FFmpeg binary from the ffmpeg-static b6.1.1 release (GPL-3.0-or-later), downloaded and checksum-verified by `scripts/fetch-tools.ps1`. FFmpeg remains a separate executable (`runtime\ffmpeg.exe`) invoked for local media assembly/conversion.

Binary provenance: https://github.com/eugeneware/ffmpeg-static

Binary release and associated source/build information: https://github.com/eugeneware/ffmpeg-static/releases/tag/b6.1.1

FFmpeg source and licensing: https://ffmpeg.org/download.html and https://ffmpeg.org/legal.html

Bundled dependency license files retain their upstream notices. The installer
includes FFmpeg's GPL text and build provenance under `licenses`.
Corresponding source/build material for this exact binary and its linked libraries
must be prepared before a public binary release; upstream links here alone are not
a completed redistribution audit. See docs/RELEASING.md.

# YouTube extraction

The Windows build includes yt-dlp 2026.08.19 (`app\vendor\yt-dlp.exe`) from its official
GitHub release, pinned and checksum-verified by `scripts/fetch-tools.ps1`, SHA-256 `66674953fe251b89f4d08c5f0e35e0728679bd67ab3d7d05c0562af101dd3e7a`.
Source: https://github.com/yt-dlp/yt-dlp/tree/2026.08.19 . The core is public domain;
the Windows executable includes additional components under their own licenses.
Full upstream notices are included in `vendor/LICENSE.txt` and
`vendor/THIRD_PARTY_LICENSES.txt`, copied to the installed `app\vendor` folder.
This is an independent extractor, not recovered IDM implementation code.

# Deno runtime

The installer bundles Deno v2.9.8 (`runtime\deno.exe`), pinned and checksum-verified by
`scripts/fetch-tools.ps1`. yt-dlp uses it as its JavaScript runtime. Deno is MIT-licensed;
its license ships as `licenses\Deno-LICENSE.txt`.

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

# YouTube SABR transport

Browser YouTube picks download natively over SABR. The protocol definitions in
`app/AwesomeDownloader.Core/Protos` are vendored unmodified from googlevideo v5.0.1
(https://github.com/LuanRT/googlevideo/tree/googlevideo-v5.0.1/protos, MIT, LuanRT) and
compiled into the app; the transport itself is a C# port of the same library's logic. Its
license ships as `licenses\googlevideo-protos-LICENSE.txt`.

The generated code runs on Google.Protobuf 3.36.2 (BSD-3-Clause):
https://github.com/protocolbuffers/protobuf . Its NuGet package carries no license file, so
the upstream `LICENSE` (tag v36.2) is kept in `build\licenses` and ships as
`licenses\Google.Protobuf-LICENSE.txt`.

# Torrents

Torrents download and seed through MonoTorrent 3.0.2, an MIT-licensed library compiled
into the app: https://github.com/alanmcgovern/monotorrent . It brings in two more
MIT-licensed libraries and nothing else:

- Mono.Nat 3.0.0, for automatic port forwarding: https://github.com/mono/Mono.Nat
- ReusableTasks 4.0.0: https://github.com/alanmcgovern/ReusableTasks

Their license texts, copied from the NuGet packages, are kept in `build\licenses` and ship as
`licenses\MonoTorrent-LICENSE.txt`, `licenses\Mono.Nat-LICENSE.txt` and
`licenses\ReusableTasks-LICENSE.txt`.

# Where the notices ship

Every license file named above is installed in the `licenses` folder next to
`AwesomeDownloader.exe`; `scripts/package.ps1` fails the build if any is missing.
