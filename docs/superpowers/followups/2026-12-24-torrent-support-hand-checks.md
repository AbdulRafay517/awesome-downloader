# Torrent support: hand checks

**None of the window code for torrents has ever been run, and the installer has not been built.** The torrent engine has automated tests, which use two engines on one PC and no internet. Everything about windows, menus, focus, Windows registration, real swarms and uninstalling has only been compiled and read. Expect to find problems.

Do the checks in order; later ones use torrents added earlier. Tick each one, and note what you saw where it differs. Say in the pull request which ones you did.

## 0. Prepare

- [ ] **Back up your data.** Quit Awesome Downloader from the tray, then in PowerShell:

  ```powershell
  Copy-Item -Recurse "$env:USERPROFILE\.awesome-downloader" "$env:USERPROFILE\.awesome-downloader-backup"
  ```

- [ ] **Note who owns magnet links now.** The app takes them over at its first start and does not give them back.

  ```powershell
  reg query HKCU\Software\Classes\magnet /s
  ```

- [ ] **Collect test material.** You need:
  - **A**, a legal `.torrent` with several files in nested folders, a few hundred MB, with seeds. Many archive.org items offer one.
  - **B**, a legal public magnet link that contains `&dn=` and `&tr=`, 1 GB or more, such as a current Linux ISO.
  - **C**, a second, small `.torrent`.
  - **D**, a web page that links to a `.torrent` file.
  - A copy of A at a path with a space, for example `C:\My Files\a b.torrent`.
  - Two empty folders, `C:\Temp\ad-files` and `C:\Temp\ad-moved`.

Below, "the data folder" is `%USERPROFILE%\.awesome-downloader`.

## 1. Install the build

- [ ] **Build.** From WSL, in this worktree:

  ```bash
  WIN_ROOT='C:\Users\abdul\dev\ad-torrents' scripts/win.sh "./scripts/package.ps1"
  ```

  Expect: it ends without an error and lists `Awesome-Downloader-Setup.exe`. In `C:\Users\abdul\dev\ad-torrents\staging\licenses` there are `MonoTorrent-LICENSE.txt`, `Mono.Nat-LICENSE.txt` and `ReusableTasks-LICENSE.txt`.
- [ ] **Install.** Run `C:\Users\abdul\dev\ad-torrents\release\Awesome-Downloader-Setup.exe`. Expect: it installs over the current version, and your old downloads are still in the list.

Use this installed build for everything below. Don't use `dotnet run`: a development build registers itself as the browser's native host and does not register magnet links.

## 2. First launch, no torrents

- [ ] **No torrent port.** With the app running and no torrent added:

  ```powershell
  $id = (Get-Process AwesomeDownloader).Id
  (Get-Content "$env:USERPROFILE\.awesome-downloader\torrents.json" | ConvertFrom-Json).settings.port
  netstat -ano | Select-String "\s$id$"
  ```

  Expect: `torrents.json` exists and names a port, but that port is not in the `netstat` list. One listener on `127.0.0.1` is normal; it is the browser bridge. There is no firewall prompt and no `torrent-cache` folder.
- [ ] **Main window.** Expect: the sidebar has **Torrents** with **Downloading** and **Seeding** under it. **All Downloads** looks as it did in 0.3.0, with no new columns.

## 3. Add a .torrent file

- [ ] **Window layout.** **Add URL** → **Open torrent file…** → A. Expect: the Add URL window closes and the Add torrent window shows the name, category, folder and files. Shrink both windows to their minimum. Expect: no button is cut off, and long names are trimmed before the size.
- [ ] **File tree.** Expand and collapse folders, scroll, and click a file, a full folder and a half-selected folder. Expect: every checkbox and "Selected: X of Y" stay right. With nothing checked, **Start** and **Download later** are disabled.
- [ ] **Same file twice.** With the window open, open A again. Expect: the existing window comes to the front.
- [ ] **Cancel leaves nothing.** First copy some file of the same name into the chosen folder. Select **Cancel**. Expect: no row, no torrent in `torrents.json`, and the copied file is untouched. Repeat with the title bar's ×, and by quitting from the tray while the window is open.
- [ ] **Skip a file and start.** Remove the copied file. Open A, save to `C:\Temp\ad-files`, clear one large file, select **Start**. Expect: the row appears and is selected, and the download runs. The cleared file is not created, or stays incomplete if it shares a part with its neighbour.
- [ ] **Firewall.** Expect: Windows asks about the firewall when this first torrent starts. Choose **Cancel** or don't allow. The torrent still downloads.
- [ ] **Already in the list.** Open A again. Expect: "This torrent is already in the list.", then the window closes and the row is unchanged.
- [ ] **Hidden row.** Select **Finished**, type something in Find, then add C with **Download later**. Expect: the list switches to **All Downloads** with C selected, shown as **Stopped**.
- [ ] **Schedule.** Delete C from the list. Add it again with **Start at** two minutes from now and select **Start**. Expect: it shows **Scheduled**, appears in **Scheduler**, and starts at that time.

## 4. Add a magnet link

- [ ] **File name.** Paste B in **Add URL**, enter a name in **Save As**, select **Start Download**. Expect: "A custom file name cannot be used with a magnet link."
- [ ] **Cancel early.** Clear the name and select **Start Download**. Expect: the Add torrent window shows "Retrieving file list…" with **Start** and **Download later** disabled. Cancel before it fills in. Expect: nothing left in the list or in `torrents.json`.
- [ ] **Link and file together.** Enter B and an ordinary `https://` file address, one per line, and select **Start Download**. Expect: the file downloads with its progress window as usual, and the Add torrent window opens for B.
- [ ] **Start it.** Wait for the file list. Expect: the name and files appear. Select **Start**. Expect: the download runs.

## 5. List, columns and menu

- [ ] **Views.** Expect: torrents appear in **All Downloads**, their category, and **Unfinished** or **Finished**. **Torrents**, **Downloading** and **Seeding** show torrents only.
- [ ] **Columns.** At the default window size, open the three torrent views. Expect: **Up**, **Seeds / Peers** and **Ratio** are visible, and headers line up with rows. By calculation, Ratio may be cut by about 5 pixels. In **All Downloads**, those columns are gone and **Last Try** is back with nothing drawn over it. Switch back and forth after scrolling a long list.
- [ ] **Right-click.** Right-click a torrent that isn't selected. Expect: only that row becomes selected and the menu opens at the pointer. <kbd>Shift</kbd>+<kbd>F10</kbd> opens it too. Right-click a file download. Expect: no menu, and the selection stays.
- [ ] **Copy magnet link.** Expect: enabled for B, disabled for A.
- [ ] **Sequential.** Choose **Download in sequential order** for B, twice. Expect: a short pause, then it carries on; the tick in the menu follows.
- [ ] **Set location.** Choose **Set location…** for A and pick `C:\Temp\ad-moved`. Expect: the files move, the old folder of the torrent is gone, and it carries on without downloading anything again. If you have a second drive, repeat to a folder there.
- [ ] **Force re-check.** Stop A, then choose **Force re-check**. Expect: **Checking…**, then it downloads or seeds by itself.
- [ ] **Repair.** After A finishes, stop it, overwrite some bytes in one of its files, and re-check. Expect: only the damaged part is downloaded again.
- [ ] **Double-click.** On finished A: its folder opens. On unfinished B: the details pane shows.
- [ ] **Delete, and cancel.** Select a file download and a torrent together and press <kbd>Delete</kbd>. Expect: "Delete 2 item(s) from the list?" with **OK**, **Delete with files** and **Cancel**. Cancel changes nothing.
- [ ] **Delete, keep files.** Delete C with **OK**. Expect: the row goes, the files stay.
- [ ] **Delete with files.** Add C again and let it finish. If it has its own folder, put a file of your own there. Choose **Delete with files**. Expect: C's files are gone, your file and its folder stay.
- [ ] **Export.** **Tasks → Export → To text file**. Expect: file addresses only, no magnet links. **Import** accepts that file.

## 6. Details pane

Use B while it downloads. If it finishes too soon, set a low download limit in Options.

- [ ] **Tabs.** Open **General**, **Files**, **Peers** and **Trackers**. Expect: each fills in and changes about once a second. Scroll and select a row; both hold.
- [ ] **When it shows.** Select a file download, then two rows. Expect: the pane hides. Select one torrent. Expect: it returns.
- [ ] **Priority.** In **Files** on A (unfinished), set a file to **Skip**. Expect: its progress stops, **General → Selected size** drops, and the choice doesn't flip back. Set another to **High**.
- [ ] **Un-skip.** On a finished A, set the skipped file to **Normal**. Expect: the torrent downloads that file, becomes unfinished meanwhile, and notifies again when done. If A was stopped, select **Resume** first.
- [ ] **Trackers.** On B: **Add…** → `udp://tracker.example.org:1337/announce`. Expect: a new row within about a second. **Edit…** and **Remove** work on it, and are disabled for DHT and Peer exchange. Enter `abc`. Expect: "Invalid tracker address." Enter only spaces. Expect: nothing happens. If you can get a private torrent, its trackers can't be changed.
- [ ] **Delete key inside the pane.** Press <kbd>Delete</kbd> with focus on a tracker row, a file row, a closed priority list and an open one. Expect: no question each time.
- [ ] **Delete elsewhere.** Press <kbd>Delete</kbd> with focus in the list, in the sidebar and on a toolbar button; then use the toolbar's **Delete**, the right-click menu and **File → Remove selected** while a tracker row has focus. Expect: each asks. Cancel.
- [ ] **Size.** Drag the pane's top edge, collapse and expand it, and shrink the window to its minimum. Expect: the list keeps some rows and the Find bar stays visible. Judge whether the pane is tall enough at the default window size; by calculation it gets about 130 pixels.
- [ ] **Double-click expands it.** Collapse the pane and double-click B. Expect: it opens, the numbers move, and <kbd>←</kbd>/<kbd>→</kbd> switches tabs at once. Repeat when it is already open, and with a file download selected first.
- [ ] **In the tray.** Note the size of `logs\app.log` in the data folder, close the window for a minute, and compare. Expect: no new lines from the pane. Open the window. Expect: the numbers move again.

## 7. Seeding

- [ ] **Finish.** Let B finish. Expect: a notification, no **Download complete** window, status **Seeding**, listed under **Finished** and **Seeding**.
- [ ] **Delete Completed.** While B seeds, use **Delete Completed**. Expect: only complete items go, their files stay, and B stays.
- [ ] **Stop and resume.** **Stop** B. Expect: **Complete**. **Resume**. Expect: **Seeding** again, whatever its ratio.
- [ ] **Stop rule.** Set **Stop seeding at ratio** to a value slightly above the current ratio of a torrent that finished and is seeding by itself (not one you resumed). Expect: it becomes **Complete** when it gets there. If you have the time, leave one at 1.0.
- [ ] **Upload limit.** While a torrent uploads faster than 10 KB/s, set **Upload limit** to 10. Expect: it falls to about 10 KB/s within several seconds and rises again at 0.

## 8. Options

- [ ] **Everything is kept.** Change all six numbers (use 1.25 for the ratio), all six checkboxes and the encryption, and choose a text file as the blocklist. **OK**, reopen. Expect: every value is as you left it, and the ratio shows 1.25. Try 1.5 too. **Clear** the blocklist, **OK**, reopen. Expect: empty. Restore the values, and turn **Open magnet links…** back on.
- [ ] **Restart of running torrents.** Change **Encryption** while a torrent runs. Expect: it drops its peers for a few seconds and carries on by itself.
- [ ] **Existing options.** Change the folder, both connection numbers and the speed limit. Expect: kept. The speed limit slows file downloads only.
- [ ] **Errors can be seen.** Empty **Listening port**, scroll to the top, **OK**. Expect: the window stays open and scrolls to "Invalid port."

## 9. Windows and the browser

- [ ] **Open a file.** Quit from the tray, then double-click `C:\My Files\a b.torrent` (use **Open with** the first time). Expect: the Add torrent window opens without the main window. If A is still in the list you get the "already in the list" message instead; remove it first. Cancel, leave the app running, and repeat. Expect: the same.
- [ ] **Magnet link.** Click B in the browser, once with the app running and once after quitting it. Expect: the window opens and shows the name from the link. If Windows opens another app, note what **Settings → Apps → Default apps** offers for magnet links; the user guide sends people there.
- [ ] **`.torrent` through the extension.** Download D's file. Expect: its progress window closes when it finishes, the notification shows, and the Add torrent window opens. There is no **Download complete** window and no Explorer window.
- [ ] **Nothing starts by itself.** In each case above, before you press **Start**: no row in the main list. After **Cancel**: still none.
- [ ] **Network share.** Double-click a `.torrent` at a `\\server\share` path. Expect: the main window opens instead. **Add URL → Open torrent file…** accepts the same file.
- [ ] **Turn it off.** Clear **Open magnet links and .torrent files with Awesome Downloader**, **OK**. Expect: a magnet link no longer opens the app, and `reg query HKCU\Software\Classes\magnet` finds nothing. Turn it back on. Expect: the key returns.

## 10. Quit, resume and crash

- [ ] **Quit mid-download.** Quit from the tray while a large torrent downloads and another seeds. Start the app. Expect: both carry on without a click and without a full **Checking…**. In **General**, **Time active** moves without reopening the window. Repeat with the app starting hidden in the tray, if you use **Start with Windows**.
- [ ] **Stopped stays stopped.** Stop a torrent, quit and start. Expect: still **Stopped**.
- [ ] **Kill it.** End `AwesomeDownloader.exe` in Task Manager mid-download and start it again. Expect: it may show **Checking…**, then finishes. Compare the finished file's hash with the publisher's.
- [ ] **Missing folder.** Stop a half-finished torrent, quit, and rename its save folder. Start the app and select **Resume**. Expect: **Error**, with "The save folder is missing: …" as the tooltip and under **General**. Rename the folder back and **Resume**. Expect: it carries on.
- [ ] **Unreadable state.** Quit, copy `torrents.json` elsewhere, and replace its content with `not json`. Start the app. Expect: "Torrents unavailable"; file downloads work; the Torrents section in Options is disabled with a note, and **OK** still saves the other options; `reg query HKCU\Software\Classes\magnet` still shows the app. Quit and put the file back.

## 11. Two rare cases (optional)

These check that cancelling can never delete files. Use a small torrent whose files are already in the chosen folder.

- [ ] **Slow add.** Hold the state file, so that saving fails:

  ```powershell
  $f = [IO.File]::Open("$env:USERPROFILE\.awesome-downloader\torrents.json", 'Open', 'Read', 'None')
  ```

  Select **Start**, then **Cancel** at once. Expect: the window closes, the torrent is in the list, no error shows, your files are all there, and `logs\app.log` says "Torrents were not saved". Run `$f.Dispose()`. Expect: within seconds `torrents.json` contains the torrent. Remove it with **OK**, and repeat with the title bar's ×.
- [ ] **Failed add.** In the data folder, rename `torrent-cache\store` to `store-off` and create an empty file named `store` beside it. Select **Start**. Expect: an error in the window, and **Start** enabled again. **Cancel**. Expect: no row, no files deleted. Delete the `store` file and rename `store-off` back.

## 12. Ordinary downloads still work

Compare with 0.3.0.

- [ ] **File from the browser.** Expect: Download File Info opens, then the progress window, then **Download complete**. Pause, resume, **Open** and **Open folder** work.
- [ ] **Video.** Download a video with **Download this video**. Expect: it finishes with sound.
- [ ] **Scheduled file.** Add one two minutes ahead. Expect: it starts on time.
- [ ] **Restart.** Quit while a file downloads. Expect: it comes back **Stopped**, not running.
- [ ] **Row, double-click and delete.** Expect: a file's double-click opens its progress window, and **Delete** shows the old question, without **Delete with files**.
- [ ] **Queue.** **Stop all** and **Start Queue** act on files and torrents. A torrent that was seeding becomes **Complete** and is not started again by **Start Queue**.
- [ ] **Update prompt.** At the next real update, while a torrent downloads: it counts as active, and **Later** is the default button. With torrents only seeding, it doesn't count.

## 13. Uninstall

- [ ] **Uninstall** from Windows Settings, with the option from step 9 on. Expect: these find nothing of ours, and downloaded files stay.

  ```powershell
  reg query HKCU\Software\Classes\AwesomeDownloader.Torrent
  reg query HKCU\Software\Classes\magnet
  reg query HKCU\Software\Classes\.torrent\OpenWithProgids
  ```

- [ ] **Another client's magnet key stays** (optional). Install and start the app, let the other client take magnet links, then uninstall without starting the app again. Expect: the other client's `magnet` key is still there.

Afterwards, reinstall the version you want to use. If you want the old list back, quit the app and restore the data folder from the backup. If you want another client to handle magnet links again, set that in the client.
