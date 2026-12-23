# Release checklist

The steps for setting the version and running the release workflow are in the
[development guide](development.md#versioning-and-releases). This page lists what to
check before you publish.

Public source and public binaries are separate release steps. Do not publish a
download asset just because a local package command succeeds.

1. Run `npm ci` and `npm test` on Windows x64.
2. Review the source diff and export for private data and proprietary material.
3. Verify third-party license notices and provide corresponding source and build
   material for the actual bundled GPL binaries (including their linked components).
   The FFmpeg commit alone is not a complete source bundle for its external libraries.
   Mirror required source archives alongside binary release assets. Record hashes.
   Review the yt-dlp executable's bundled components too.
4. `npm run package` builds a per-user NSIS installer (signed only when a certificate is set), `latest.yml` and
   `SHA256SUMS.txt` in `release/`. Test it on a clean
   Windows machine without Node.js: install, launch, extension setup, native handoff,
   download with audio, completion, update, and uninstall.
5. Bump `package.json` `version` above the latest published release **before**
   building; the installer, `latest.yml` and the app's own version all come from it,
   and an app never offers a release whose version is not higher than its own.
   Publish a **full release, not a prerelease**, whenever installed apps should get
   it: stable versions (no `-` in the version, such as v0.1.2) ignore prereleases,
   both in the old Electron updater and in the WinUI `UpdateChecker`. Use a prerelease
   with a `-` version only for test builds no stable user should receive. Attach all
   three of `Awesome-Downloader-Setup.exe`, `SHA256SUMS.txt` and `latest.yml` to
   every GitHub release (installed apps find updates through `latest.yml`; without
   it, or with a mismatched installer, no update is offered), plus notices and
   required source assets. The first WinUI release has extra gates; see below.
6. Never attach research, browser profiles, diagnostics with media URLs, or user data.
7. Enable repository Issues and private vulnerability reporting. Review incoming
   pull requests; contributors do not need write/admin access to submit them.

The Chrome Web Store listing belongs to the upstream project and may lack this fork's
extension changes. Do not advertise a new extension feature as available there.

Signing: when the `SIGNING_CERT_PFX_BASE64` and `SIGNING_CERT_PASSWORD` repository
secrets are set, the release workflow signs `AwesomeDownloader.exe`, `native-host.exe`
and the installer. It refuses to publish without them. The current certificate is
self-signed ("Awesome Downloader (self-signed)"), so Windows still reports an unknown
publisher; replace the secrets with a trusted certificate to change that. Every
release needs a `## [<version>]` section in `CHANGELOG.md`, which becomes the release body.

## First WinUI release

The first release built from the WinUI 3 app replaces the Electron app for every
v0.1.2 user through the update path, so all of these must hold before publishing:

- [ ] `package.json` `version` is above 0.1.2 (v0.1.2 never offers 0.1.2 or lower).
- [ ] It is published as a **full release (Latest), not a prerelease**. v0.1.2 is a
      stable version and its Electron updater ignores prereleases, so a prerelease
      strands every v0.1.2 user.
- [ ] All three files are attached: `Awesome-Downloader-Setup.exe`, `latest.yml`,
      `SHA256SUMS.txt`.
- [ ] `staging\app\vendor` has `yt-dlp.exe` and its two notices. yt-dlp is required:
      every YouTube pick from the extension downloads through it. `scripts/package.ps1`
      fetches the pinned, hash-verified build via `scripts/fetch-tools.ps1` and fails
      without it.
- [ ] `staging\licenses` has the .NET runtime, Windows App SDK,
      H.NotifyIcon, FFmpeg and Deno notices (`scripts/package.ps1` fails
      without them).
- [ ] The legacy-upgrade checklist below passed for **both** a per-user and an
      all-users v0.1.2 install.

### Legacy-upgrade checklist (VM or spare Windows account; never on a dev machine)

1. Install the published v0.1.2 Electron `Awesome-Downloader-Setup.exe`. Do this
   twice, in two VMs or snapshots: (A) "Only for me" (per-user,
   `%LOCALAPPDATA%\Programs\Awesome Downloader`) and (B) "Anyone who uses this
   computer" (per-machine, `C:\Program Files\Awesome Downloader`). Complete one
   download, enable browser setup, and confirm `HKCU\…\Run` has the Electron entry.
2. Run the new `release\Awesome-Downloader-Setup.exe --updated`. Also test the real
   path: from v0.1.2, use Check for updates against a test release with a higher
   version, which runs `--updated --force-run`. Setup must survive the old app's
   exit and complete. Expected:
   - The old Electron files are gone (`resources\`, `locales\`,
     `Awesome Downloader.exe`). In case B, the Program Files folder and the HKLM
     `Software\ea2b19f8-…` and uninstall keys are gone, after one UAC prompt.
   - The app is installed in `%LOCALAPPDATA%\Programs\Awesome Downloader`.
     `AwesomeDownloader.exe` launches from the finish page, the old download is in
     the list, and the browser extension still sends downloads.
   - `HKCU\Software\AwesomeDownloader` `AutomaticBrowserSetup`=1. In case B it also
     has `LegacyBrowserSetupOwner`=`C:\Program Files\Awesome Downloader`.
   - Settings → Apps shows exactly one "Awesome Downloader".
3. Sign out and back in: exactly one instance starts (in the tray), and the old Run
   value is gone.
4. Uninstall from Settings → Apps:
   - The shortcuts and the Run value are removed, and
     `%USERPROFILE%\.awesome-downloader` is still present.
   - With browser setup on, approve the UAC prompt(s): two in case B, one in case A.
     Then `HKLM\SOFTWARE\WOW6432Node\Google\Chrome\Extensions\dnolinbkicmedadaigcedkmndcpahmml`
     (and the Edge equivalent) and
     `HKLM\SOFTWARE\WOW6432Node\AwesomeDownloader\BrowserSetupOwners` are gone.
5. Extra cases:
   - A fresh install with no Electron.
   - Run Setup with `/S` and with `/S --updated --force-run`. The app should relaunch.
   - Run Setup while the WinUI app is running, non-updated. The OK/Cancel prompt
     should appear and Cancel should abort.
   - Run Setup from the WinUI app's own update path. Setup is that app's child and
     must not kill itself.
   - Decline UAC in case B. Expect the error message and nothing changed.
   - Options → OK with Start with Windows checked keeps the Run value.

Known limits to accept or fix first: a standard user without admin rights cannot
migrate an all-users (B) install (Setup aborts and the old app stays), other Windows
accounts on that PC lose the app because the new install is per-user, and migrated
per-machine users with browser setup see two UAC prompts on uninstall.
