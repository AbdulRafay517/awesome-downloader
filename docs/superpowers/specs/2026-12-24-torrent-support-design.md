# Torrent support: design

Date: 2026-12-24. Status: awaiting approval.

Lines marked **(call)** are choices the author made, not ones the owner stated. The owner can overrule any of them.

## Intent

The owner uses qBittorrent next to Awesome Downloader and wants to uninstall it. Awesome Downloader must download and seed torrents well enough that nothing sends them back to a separate client.

## Goals

- Add torrents from a magnet link or a `.torrent` file, choose which files to download, and resume after a restart without a full re-check.
- Seed after completion, with an upload limit and a rule for when to stop.
- Show torrents in the same window as file downloads, sharing every control that behaves the same and differing only where torrents behave differently.
- Show a details pane with tabs when a torrent is selected, as qBittorrent and uTorrent do.
- Cover the agreed extras: per-file priority while running, sequential download, tracker editing, force re-check, moving data, an encryption setting, automatic port forwarding and an IP blocklist.

## Non-goals

RSS auto-download, search plugins, a web UI or remote control, creating torrents, proxy or anonymous modes, binding to a VPN adapter (the owner dropped it), tags or labels beyond the existing categories, per-torrent speed limits, a speed graph, an HTTP sources tab.

## Anti-goals

These make the work a failure even if torrents function.

- A file download behaves differently than it does in 0.3.0, or `history.json` changes shape.
- A torrent starts without the user confirming it in the add dialog. This extends the existing rule "a page can't choose a path or an action" to magnet links and `.torrent` files arriving from outside the app.
- The app opens a listening port or talks to the DHT for a user who has never added a torrent.
- A torrent's data is lost or re-downloaded because the app closed while it was running.

## Constraints

- C# on .NET 10, WinUI 3, Windows x64, self-contained publish. Core has no UI and publishes snapshots; windows render from the latest snapshot and send commands through `BackendHost.CallAsync`.
- The installer is per-user. Nothing in this work may need administrator rights.
- New dependencies need a license notice in `THIRD-PARTY.md` and `build/licenses/`.
- Tests run in CI without internet access.

## Approaches

1. **MonoTorrent, a C# library, in process. Chosen.** One MIT-licensed NuGet package and no helper program. Its documentation confirms magnets, DHT, peer exchange, file selection and priority, sequential download, fast resume, rate limits, encryption, UPnP/NAT-PMP port forwarding, hash re-check and IP ban lists. It is less proven than libtorrent and connects over TCP by default, so thin swarms may yield fewer peers.
2. **aria2 as a bundled helper,** driven over JSON-RPC like FFmpeg and yt-dlp. Proven, but it has no port forwarding, no true sequential download and no IP blocklist, and its last release was in 2023.
3. **libtorrent through a C++ wrapper we write.** The engine qBittorrent uses, with the best protocol coverage, but there is no maintained C# binding, so the build and CI would gain a native toolchain.

The owner handed over this choice. Approach 1 was picked because it covers every agreed feature with the smallest change to how the app is built and shipped. The only feature it could not be confirmed to support, VPN adapter binding, is out of scope.

## What the owner decided

- Build the essentials and the extras listed under Goals.
- One blended interface: one list, one toolbar, one set of menus. Torrent-specific parts appear only where torrents differ.
- Torrents keep their own download speed limit and their own maximum-active count, separate from the existing settings.
- Torrents run in their own engine with their own saved-state file.
- A tabbed details pane for the selected torrent.

## Design

### Core

A new `TorrentEngine` lives in `AwesomeDownloader.Core/Backend/` beside `DownloadEngine`. `DownloadEngine`, `DownloadState`, `EngineSettings` and `HistoryStore` are not modified.

- **State.** `torrents.json` in the data folder holds torrent settings and one record per torrent: id, info hash, name, magnet link or path of a stored copy of the `.torrent` file, save folder, category, status, added and completed times, uploaded and downloaded totals, per-file priorities, sequential flag, scheduled start, error. It is written with the existing `HistoryStore.WriteAtomicAsync`. MonoTorrent's fast-resume, metadata and DHT caches go in `torrent-cache/` in the data folder. **(call)**
- **Lazy start.** The MonoTorrent `ClientEngine` is created the first time a torrent exists or is added, never at app start for a user with none. **(call)**
- **Snapshot.** `BackendHost.SnapshotJson` gains two keys, `torrents` and `torrentSettings`. The existing `downloads`, `settings` and `integration` keys are unchanged. Each torrent entry carries what the list needs: name, size of the selected files, bytes done, status, download and upload speed, connected seeds and peers, ratio, time left, category, folder, error.
- **Details on demand.** The file list, peer list and tracker list for one torrent are returned by a separate call that the app polls only while the details pane is open on that torrent. They stay out of the snapshot. **(call)**
- **Commands** added to `BackendHost.DispatchAsync`: inspect a magnet or `.torrent` and return its name and files; add; act on a torrent (resume, pause, remove with or without data, re-check, move, set sequential, set file priorities, add, edit or remove trackers); read details; update torrent settings. Names are the builder's choice.
- **Statuses:** `scheduled`, `queued`, `metadata` (magnet, fetching the file list), `checking`, `downloading`, `seeding`, `paused`, `completed` (finished and no longer seeding), `error`.
- **Queue.** At most `maxActive` torrents are in `metadata`, `checking` or `downloading` at once; the rest wait as `queued`. Seeding torrents do not count and have no cap of their own. **(call)**
- **Seeding rule.** A torrent that reaches 100% raises the same completion event as a file download, then seeds until the stop rule is met and becomes `completed`. The rule is a ratio, a number of minutes, whichever comes first, or neither.
- **Restart.** On launch, including the tray launch at sign-in, each torrent returns to the status it had when the app closed: one that was downloading or seeding carries on without a click. This differs from file downloads, which come back paused, because seeding that stops at every reboot would send the owner back to qBittorrent. The engine therefore starts at launch only when at least one torrent would be active; a user whose torrents are all `paused` or `completed` gets no port and no DHT until they resume one. **(call)**
- **Shutdown and unclean exits.** Closing the backend stops every torrent and saves fast-resume data within the existing shutdown path and its existing 5-second limit, which is not lengthened. Fast-resume data is also checkpointed about once a minute while a torrent runs. After a crash, a Windows sign-out or a quit that timed out, the worst acceptable outcome is a re-check of the affected torrent; verified data is never downloaded again. No session-end hook is added. **(call)**
- **Private torrents** never use DHT, peer exchange or local discovery. MonoTorrent enforces this; a test must confirm it.

### Torrent settings

Stored in `torrents.json`, validated the way `EngineSettings.Validate` validates a patch.

| Setting | Default **(call)** |
| --- | --- |
| Maximum active torrents | 3 |
| Download limit, KB/s (0 = unlimited) | 0 |
| Upload limit, KB/s (0 = unlimited) | 0 |
| Stop seeding at ratio | 1.0 |
| Stop seeding after minutes | off |
| Listening port | chosen at random once, then kept |
| Forward the port automatically (UPnP/NAT-PMP) | on |
| DHT, peer exchange, local discovery | on |
| Encryption: prefer, require or disable | prefer |
| IP blocklist file | none |
| Open magnet links and `.torrent` files with this app | on |
| Open the add dialog when a `.torrent` file finishes downloading | on |

The download folder and the category folders come from the existing settings and are shared.

The blocklist is one local file in the common P2P text format (`name:start-end` per line), loaded when the engine starts and when the setting changes. No download from a URL and no automatic refresh. **(call)**

### Getting a torrent into the app

Every route ends at the same add-torrent dialog. Nothing starts until the user confirms.

- **Add box.** `AddForm.Urls` accepts `magnet:` links as well as `http(s)`. The Add window gains a button to choose a `.torrent` file. HTTP addresses follow today's path untouched.
- **Windows.** The app registers itself in `HKCU\Software\Classes` for the `magnet` protocol and the `.torrent` extension, in the manner of `StartupRegistration`, when the setting is on, and removes the registration when it is off and on uninstall. The link or path arrives as a launch argument and is forwarded to the running instance through the existing single-instance redirect in `Program.cs`. Windows decides the default handler; if qBittorrent is still installed the user picks once.
- **Browser.** A clicked magnet link reaches the app through the Windows registration; the extension is not changed. A `.torrent` file that the extension hands over is downloaded as an ordinary file, as today. When any ordinary download whose file name ends in `.torrent` completes and the setting is on, the app opens the add-torrent dialog for it in place of the completion dialog, whichever route the download came by. This is handled in the app from the existing completion event, so `DownloadEngine` and `DownloadState` stay untouched. The downloaded file and its list row stay; the torrent engine keeps its own copy. **(call)**

The add-torrent dialog shows the name, the save folder, the category, a file tree with sizes and checkboxes, the total selected size, a sequential-download checkbox, and the existing start-now or start-at choice. For a magnet link it opens at once showing "Retrieving file list…" and fills in when the metadata arrives; cancelling discards the torrent.

**(call)** The category defaults to the category of the largest selected file, using `Names.CategoryFor`. A torrent with more than one file is saved in a folder named after the torrent.

### Main window

```
┌ Sidebar ──────────┬───────────────────────────────────────────────────┐
│ All Downloads     │ Name        Size   Status       Speed    Time left │
│   Video, Music…   │ setup.exe   80 MB  Complete                        │
│ Torrents          │ ubuntu.iso  5 GB   62%   ↓4 MB/s ↑200 KB/s   3 min │
│   Downloading     │───────────────────────────────────────────────────│
│   Seeding         │ General │ Files │ Peers │ Trackers                 │
│ Unfinished        │ Save path, size, hash, ratio, added, completed…    │
│ Finished          │                                                    │
└───────────────────┴───────────────────────────────────────────────────┘
```

- **One list.** Torrent rows and file rows share the list and its existing columns. They appear together under All Downloads, the categories, Unfinished and Finished. A seeding torrent counts as finished.
- **Torrents group** in the sidebar with Downloading and Seeding beneath it. In these views the list adds Up speed, Seeds/Peers and Ratio columns. **(call)**
- **Shared controls.** Resume, Stop, Stop all, Delete, Delete Completed, Start Queue, Stop Queue, Find, sorting and the tray act on whatever is selected or listed, file or torrent. Delete on a torrent asks whether to delete the downloaded data too.
- **Finished torrents and the shared controls (call):**
  - Stop on a seeding torrent makes it `completed`. `paused` is only for a torrent that has not finished downloading, and lists under Unfinished.
  - Resume on a `completed` torrent seeds it again, ignoring the stop rule, until the user stops it.
  - Delete Completed and Stop all never touch a seeding torrent's data. Delete Completed removes only `completed` torrents from the list, keeps their data, and leaves seeding ones alone. Stop all stops seeding as well as downloading.
- **Context menu, torrents only.** File rows have no context menu today and get none. A torrent row's menu has Resume, Stop and Delete, then Force re-check, Download in sequential order, Set location…, Open containing folder and Copy magnet link. **(call)**
- **Double-click** on a torrent opens its folder when finished and otherwise focuses the details pane. Torrents do not use `ProgressWindow`. **(call)**
- **Details pane** sits below the list, shows only while a single torrent is selected, and can be collapsed. Tabs **(call)**:
  - **General:** progress bar, save path, total and selected size, info hash, downloaded, uploaded, ratio, speeds, seeds and peers, time active, added and completed dates, error if any.
  - **Files:** tree with size, progress and a priority per file (Skip, Normal, High), editable while the torrent runs.
  - **Peers:** address, client, progress, down and up speed, whether encrypted.
  - **Trackers:** address, status, seeds and peers reported, next announce; add, edit and remove. DHT and peer exchange appear as rows showing their peer counts.
- **Options window** gains a Torrents section with the settings in the table above. Existing options keep their labels and meaning.
- **Notifications** reuse the completion notification. The completion dialog is not shown for torrents. **(call)**

### Network and Windows Firewall

The first time the engine listens, Windows shows its own firewall prompt. Outgoing connections work whichever way the user answers; incoming ones need the user to allow it. The installer adds no firewall rule, because that needs administrator rights. The user guide says this.

### Documentation and release

- `README.md` and `docs/user-guide.md`: torrent features, the firewall prompt, and that peers in a swarm see the user's IP address.
- `PRIVACY.md`: torrents connect to trackers, the DHT and other peers, which is the app's first network traffic beyond the download source and the update check.
- `docs/development.md`: the torrent engine in the architecture section.
- `THIRD-PARTY.md` and `build/licenses/`: MonoTorrent and whatever it brings in.
- `CHANGELOG.md`. This is a new feature, so the next release is 0.4.0.

## Testing

- **Unit, in CI:** settings validation; magnet and `.torrent` parsing and the inspect command; `AddForm` routing of `magnet:` beside `http(s)`; the queue cap; the seeding stop rule; state round-trip through `torrents.json`; snapshot shape, including that the existing keys are byte-for-byte what they were for a user with no torrents.
- **Integration, in CI:** two engines on loopback with DHT off, one seeding a generated torrent and one downloading it, covering completion, pause and resume across an engine restart without a full re-check, file deselection, re-check after corrupting a file, and moving data.
- **By hand on Windows,** stated in the pull request: a public magnet link with real peers, a `.torrent` opened from Explorer and from the browser, seeding to the stop rule, quitting from the tray mid-download and resuming, and a run through the existing file and video flows to confirm nothing changed.

## Order of work

1. **Spike, thrown away:** MonoTorrent on .NET 10 in a self-contained publish; confirm the exact API for sequential download, ban lists, tracker editing and moving files. If any agreed feature turns out to be missing, stop and report before building.
2. Engine, state, commands and tests, with no UI.
3. Add dialog, list rows, sidebar group, shared controls, Options section.
4. Details pane.
5. Windows registration and the browser `.torrent` handoff.
6. Extras not already covered, documentation, license notices.

## Left to the builder

- The MonoTorrent version, and whether its uTP transport is stable enough to turn on.
- Type, method and file names; how `DownloadRow` and the list are generalised to hold both kinds of row.
- How often the details pane polls, and the visual details of the pane and the add dialog within the app's existing WinUI style.
- How the scheduler window lists torrents, provided a scheduled torrent starts at its time.
