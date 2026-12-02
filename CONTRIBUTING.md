# Contributing

Issues and pull requests are welcome. This is an early Windows preview, not a
finished replacement for every commercial downloader feature.

Read the [contributor start guide](docs/CONTRIBUTOR-START-HERE.md) before choosing
work. It explains our roadmap, labels and implementation order. For new feature
work, pick an approved issue and agree your approach and ownership with the
maintainer before coding. Propose features outside the backlog for approval first.

## Development

Use Windows x64 with the .NET 10 SDK, NSIS and Node.js 22 or newer with npm
(`scripts/setup-windows.ps1` installs the SDK and NSIS). Fork this repository, clone
your fork, and create a branch for one focused change.

```powershell
npm ci
npm test
dotnet test app/AwesomeDownloader.slnx
./scripts/fetch-tools.ps1
dotnet publish app/AwesomeDownloader.NativeHost -c Release -o integration
dotnet run --project app/AwesomeDownloader
```

`fetch-tools.ps1` downloads the pinned FFmpeg, Deno and yt-dlp builds (yt-dlp handles
every YouTube download). The `dotnet publish` line builds `integration\native-host.exe`,
which browser registration needs; it is a NativeAOT build, so it needs the Visual Studio
C++ build tools.

Run `npm run package` for a local Windows installer. It does not publish a release.
Review [release requirements](docs/RELEASING.md) before distributing binaries.

## Pull requests

- Link the implementation issue and its parent goal, and identify prerequisites.
- Use `Closes #...` only for an issue fully completed by the PR; use `Refs #...`
  for partial work and parent goals. Keep each PR focused and wait for prerequisite
  changes to merge and pass validation before merging dependent work.
- Explain the problem, the change, and how you tested it.
- Add regressions for parsing, transfers, authentication, and lifecycle changes.
- Preserve the compact Windows layout and keyboard accessibility.
- Distinguish local fixture tests from live-browser verification.
- Keep captured URLs, cookies, tokens, browser profiles, and downloads out of Git.
- Do not include proprietary IDM code, extracted binaries, or DRM bypasses.
- Do not use `pull_request_target` to run untrusted contributor code with secrets.

By contributing, you agree to license your original contributions under the MIT
license. Third-party materials must retain compatible upstream notices.

Please be respectful. Do not post private media or session data in bug reports.
