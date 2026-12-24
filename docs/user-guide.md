# Awesome Downloader user guide

- [Install](#install)
- [Connect your browser](#connect-your-browser)
- [Download a file](#download-a-file)
- [Download a video](#download-a-video)
- [Torrents](#torrents)
- [Follow a download](#follow-a-download)
- [The main window](#the-main-window)
- [Schedule and queue](#schedule-and-queue)
- [Options](#options)
- [Updates](#updates)
- [Uninstall](#uninstall)
- [Troubleshooting](#troubleshooting)
- [Privacy](#privacy)

## Install

Awesome Downloader runs on Windows 10 and 11 on 64-bit Intel and AMD PCs. There is no ARM build.

1. Download `Awesome-Downloader-Setup.exe` from the [latest release](https://github.com/AbdulRafay517/awesome-downloader/releases/latest). Don't download the "Source code" archives.
2. Run it and follow the wizard. The app installs to `%LOCALAPPDATA%\Programs\Awesome Downloader` unless you choose another folder.
3. Leave **Set up Chrome and Edge download buttons** checked to request the browser extension from the Chrome Web Store. Windows asks for administrator permission for this step only. If you decline, the app still installs.

The installer is signed with a self-signed certificate, so Windows may warn about an unknown publisher. Leave your antivirus on. To check the file, compare its SHA-256 hash with `SHA256SUMS.txt` in the same release:

```powershell
Get-FileHash .\Awesome-Downloader-Setup.exe
```

## Connect your browser

The extension adds the video button, the right-click menu and automatic interception. Open **Browser Integration** from the toolbar to see each browser's status.

| Status | Meaning |
| --- | --- |
| Connected | The extension is installed and can reach the app. |
| Setup needed | The browser is installed but the extension is not. |
| Enable extension | The browser downloaded the extension and waits for your approval. |
| Disabled | The extension is installed but turned off. |
| Reinstall needed | You removed the extension from this browser before. Add it again from the store. |
| Not installed | The app did not find this browser. |

There are two ways to install the extension.

| | Included with the app | Chrome Web Store |
| --- | --- | --- |
| Browsers | Chrome, Edge, Brave, Opera | Chrome, Edge, Brave |
| Version | Always matches your app | Published by the original project; may lack newer features such as automatic interception |
| Setup | Needs Developer mode | One click |

Use the included extension to get everything in this guide. Install only one of the two in each browser profile.

### Install the included extension

1. Copy this path, the folder of the extension that came with the app:

   ```
   %USERPROFILE%\.awesome-downloader\BrowserIntegration\extension
   ```

   Don't move or delete that folder.
2. Open the browser's extensions page: `chrome://extensions`, `edge://extensions`, `brave://extensions` or `opera://extensions`.
3. Turn on **Developer mode**.
4. Select **Load unpacked**. In the folder window press <kbd>Ctrl</kbd>+<kbd>L</kbd>, paste the path, press <kbd>Enter</kbd>, and choose **Select Folder**.
5. Check that **Awesome Downloader Integration** appears and is turned on. Leave Developer mode on.
6. Return to the app, select **Refresh**, and wait for **Connected**.
7. Reload any video tabs that were already open.

### Install from the Chrome Web Store

1. In **Browser Integration**, choose Chrome, Edge or Brave and select **Install browser extension**.
2. Confirm in the browser.
3. Return to the app and select **Refresh**, then reload your video tabs.

If you left browser setup checked in the installer, close and reopen the browser and accept its prompt instead. If there is no prompt, enable the extension on the browser's extensions page.

### Firefox

Firefox support is experimental. Choose Firefox in **Browser Integration** and follow the steps to load the extension as a temporary add-on. Firefox removes it when it restarts. Firefox also shows its own download prompt before the extension hears about the download, so you may see both prompts.

## Download a file

**From the browser.** Start the download as usual. The **Download File Info** window opens in Awesome Downloader, and the browser does not ask where to save it.

Some downloads stay in the browser:

- images, and pages you save with **Save page as**
- files a site sends in reply to a form (POST), and files a page builds itself (`blob:` and `data:` links)
- every download, while **Intercept browser downloads** is off in the extension's popup
- any download the app can't accept, for example because it could not start

**From a link.** Right-click a link, image, video or audio file and choose **Download with Awesome Downloader**. This works for images too.

**From the app.** Select **Add URL** or press <kbd>Ctrl</kbd>+<kbd>N</kbd>. Enter one URL per line to add several. To add many at once, use **Tasks → Import → From text file**. The Add URL window also takes magnet links and `.torrent` files; see [Torrents](#torrents).

### Download File Info

| Field | What it does |
| --- | --- |
| Category | **Automatic** picks one from the file type. |
| Save As | The file name. In **Add URL**, leave it empty to use the original name. |
| Save to | The folder. Select **…** to change it. |
| Remember this folder for the selected category | Uses this folder for that category from now on. |
| Description | A note for yourself. |
| Start at | Only in **Add URL**. Starts the download at that time. |

Choose **Start Download** to begin, **Download Later** to add it to the list without starting, or **Cancel**.

## Download a video

1. Play the video for a few seconds so the extension can detect its formats.
2. Select **Download this video** above the player.
3. Choose a quality, then confirm in **Download File Info**.

The button hides while you scroll and while the video is fullscreen, and comes back afterwards. Select **×** to hide it for the current video. A browser window that is fullscreen (<kbd>F11</kbd>) still shows it.

YouTube videos download through your browser's own streaming session. When that session is missing or expired, the app falls back to yt-dlp for the same quality. DRM-protected, private and live videos are not supported.

## Torrents

A torrent comes from other people's computers, called peers, instead of one server. Together, the peers sharing a torrent are its swarm. While you download you also upload parts you already have, and afterwards you keep sharing, which is called seeding.

> **Everyone in a swarm can see your IP address.** That includes people who only watch. For a magnet link this is already so while the app retrieves its file list. Awesome Downloader has no proxy or anonymous mode.

### Add a torrent

Use any of these. They all open the same **Add torrent** window.

- Click a magnet link in your browser, or open a `.torrent` file in Windows.
- Download a `.torrent` file with the app. When it finishes, the window opens by itself.
- Select **Add URL**, then paste a magnet link or choose **Open torrent file…**. Each magnet link gets its own window. The other fields in **Add URL** don't apply to magnet links, and a custom file name can't be used with one.

**Nothing downloads until you press Start in the Add torrent window.** For a magnet link the window first shows "Retrieving file list…" while the app asks other peers for it. That can take a while, and never ends if nobody is sharing the torrent. Select **Cancel** to drop it.

| Field | What it does |
| --- | --- |
| Category | Chosen from the largest file. You can change it. |
| Save to | The folder. A torrent with several files gets its own folder inside it. |
| Files | Clear the files you don't want. You can change this later. |
| Download in sequential order | Downloads the parts in order, from beginning to end. |
| Start at | Starts the torrent at that time, if the app is running. |

Choose **Start** to begin, **Download later** to add it without starting, or **Cancel** to leave nothing behind.

### Windows Firewall

Windows asks whether to allow Awesome Downloader through the firewall the first time the app listens for peers: when you open a magnet link or start a torrent. Torrents download either way. If you allow it, other peers can also connect to you, which can make downloads faster and helps you seed.

### Follow a torrent

Torrents appear in the same list as other downloads, under their category and under **Unfinished** or **Finished**. A seeding torrent counts as finished. In the sidebar, **Torrents**, **Downloading** and **Seeding** show torrents only and add columns for upload speed, seeds and peers, and ratio. **Downloading** lists every unfinished torrent, including stopped ones. The ratio is the amount you uploaded divided by the size of the files you selected.

Torrents have no progress window and no **Download complete** window. The notification and **Open the download folder on completion** work as for other downloads. Double-click a finished torrent to open its folder, or an unfinished one to see its details.

### Seeding

A finished torrent seeds until it reaches the ratio or the time set in [Options](#torrent-options), and then shows **Complete**. The normal rule is a ratio of 1.0: you have given back as much as you took.

### After a restart

A torrent that was downloading or seeding when the app closed **carries on by itself** the next time the app starts, even when it starts in the tray with Windows. File downloads come back paused. To keep a torrent from carrying on, stop it before you quit.

If the app or the PC crashed, the app may check the torrent's files first. It does not download again what is already complete.

### Stop, resume and delete

- **Stop** on an unfinished torrent pauses it. On a seeding torrent it ends the seeding, and the torrent shows **Complete**.
- **Resume** on a complete torrent seeds it again, now without a limit, until you stop it.
- **Delete** asks what to do. **OK** removes the torrent from the list and keeps its files. **Delete with files** also deletes the files, but only those that belong to the torrent: anything else in its folder stays. If you selected file downloads as well, their files stay too.
- **Delete Completed** removes complete torrents from the list and keeps their files. It never removes a torrent that is still seeding.

Right-click a torrent for more:

| Command | What it does |
| --- | --- |
| Force re-check | Checks all the files again and downloads whatever is damaged or missing. **This also starts a stopped torrent**: afterwards it downloads, or seeds under the rule in Options. |
| Download in sequential order | Turns this on or off. |
| Set location… | Moves the files to another folder. If you already moved them yourself, choose the new folder and the app checks them there. |
| Open containing folder | Opens the folder. |
| Copy magnet link | Only for torrents you added from a magnet link. |

### The details pane

Select one torrent to see its details under the list. Drag the pane's top edge to resize it, or use the arrow button to collapse it.

- **General** shows the folder, sizes, ratio, speeds, dates and any error.
- **Files** shows each file's progress. Set its priority to **Skip**, **Normal** or **High** at any time. Skipping a file does not delete what is already there. At least one file must not be skipped.
- **Peers** lists the computers you are connected to.
- **Trackers** lists the servers that help peers find each other. You can add, edit and remove them, except for private torrents. DHT and peer exchange are listed here too, but can only be changed in [Options](#torrent-options).

### Open torrents from Windows and the browser

While **Open magnet links and .torrent files with Awesome Downloader** is on, which it is unless you turn it off, the installed app registers itself with Windows each time it starts.

- **Magnet links:** the app takes them over from any other torrent client. Turning the option off does not give them back. To return to the other client, turn the option off and then set that client as the handler in its own settings. If another client has registered itself with Windows, links can keep opening there until you choose Awesome Downloader once under **Settings → Apps → Default apps** (search for `magnet`, and `.torrent` for files).
- **`.torrent` files:** the app is added to **Open with**. If Windows opens them with another app, right-click a file, choose **Open with → Choose another app**, and pick Awesome Downloader.
- **`.torrent` files on a network share** (a path that starts with `\\`) can't be opened this way. Add them from inside the app with **Add URL → Open torrent file…**.

## Follow a download

A window for each file or video download shows its status, speed, time left and whether it can resume.

- **Hide details / Show details** folds the list of connections away. The app remembers your choice for every download.
- **Speed Limiter** sets one limit for all file and video downloads. Torrents have [their own limits](#torrent-options).
- **Options on completion** sets the notification and whether the folder opens. These apply to all downloads, torrents included.
- **Close** on an unfinished download asks whether to minimize the window or cancel the download.

When the download finishes, the window changes to **Download complete**. **Open**, **Open with…** and **Open folder** do what they say and close it. If the file can't be opened, the window stays open and shows why. Select **Don't show this dialog again** to skip it in future.

## The main window

- **Categories** on the left filter the list. Drag the edge of this sidebar to resize it, or focus the edge with <kbd>Tab</kbd> and press <kbd>←</kbd> or <kbd>→</kbd>. The width returns to normal when you quit the app.
- Select a column heading to sort. Double-click a download to open its window. A torrent has a [details pane](#the-details-pane) instead.
- **Delete** removes a download from the list. The downloaded file stays on your PC. For a torrent you can choose to [delete its files too](#stop-resume-and-delete).
- **Tasks → Export → To text file** saves the addresses of your file downloads. Torrents are not included.

| Shortcut | Action |
| --- | --- |
| <kbd>Ctrl</kbd>+<kbd>N</kbd> | Add a download |
| <kbd>Ctrl</kbd>+<kbd>F</kbd> | Find |
| <kbd>Delete</kbd> | Remove the selected downloads |

Closing the main window keeps the app running in the tray. Select the tray icon to bring it back. Quit from **Tasks → Exit** or the tray icon's menu.

## Schedule and queue

Open **Scheduler** to see what is planned, and choose **Add scheduled download…** to plan another. Scheduled downloads start only while the app is running.

- **Start Queue** starts every paused and scheduled download now.
- **Stop Queue** pauses everything that is running or waiting. It also stops torrents that are seeding, and **Start Queue** does not start those again.

## Options

| Option | What it does |
| --- | --- |
| Start Awesome Downloader with Windows | Starts in the tray when you sign in. |
| Default download folder | Used when a category has no folder of its own. |
| Maximum simultaneous downloads | 1 to 16. Others wait their turn. Torrents are counted separately. |
| Maximum connections per file | 1 to 16. The server must support it. |
| Speed limit | In KB/s, for all file and video downloads. 0 means no limit. |

### Torrent options

| Option | What it does |
| --- | --- |
| Maximum active torrents | 1 to 16, normally 3. Counts torrents that are being checked or downloaded. Others wait their turn. Seeding torrents don't count. |
| Download limit, Upload limit | In KB/s, for all torrents together. 0 means no limit. |
| Stop seeding at ratio | Stops when you have uploaded this many times the size of the files you selected. Normally 1.0. 0 means never. |
| Stop seeding after minutes | Stops after this much seeding time. Normally 0, which means never. If you set both, whichever comes first applies. |
| Listening port | The port other peers connect to, chosen at random the first time. If another program is using it, the app uses a different one for the time being. |
| Forward the port on my router automatically | Asks your router to let peers in, if it supports UPnP or NAT-PMP. |
| Find peers with DHT | Finds peers without a tracker. Many magnet links need it. |
| Exchange peers with other peers | Learns about more peers from the ones you are connected to. Turning it off does not cover the time a magnet link's file list is retrieved. |
| Find peers on my local network | Looks for peers on your own network. |
| Encryption | **Prefer encryption** uses it when the other side can. **Require encryption** refuses peers that can't. **Disable encryption** never uses it. |
| IP blocklist file | A text file of addresses to refuse, one `name:start-end` range per line, such as `Example:192.0.2.0-192.0.2.255`. IPv4 only. |
| Open magnet links and .torrent files with Awesome Downloader | See [Open torrents from Windows and the browser](#open-torrents-from-windows-and-the-browser). |
| Open the add dialog when a .torrent file finishes downloading | Opens the add-torrent window for a `.torrent` file you downloaded with the app. |

Changing the encryption or the blocklist briefly restarts your running torrents, so that the change also applies to peers already connected. The app reads the blocklist when it first needs it after starting, so restart the app after you edit the file. If the file is missing when the app starts, the option is cleared and nothing is blocked; **Options** then says so.

## Updates

The app checks GitHub for a new version every six hours. It asks before downloading an update and again before restarting. If downloads are running, choose **Later** and let them finish. Seeding torrents can be interrupted safely; they carry on after the restart. To check now, use **Help → Check for updates…**.

After an update, reload the included extension on your browser's extensions page, then reload your video tabs.

## Uninstall

1. Quit the app from the tray.
2. Open **Settings → Apps → Installed apps**, find **Awesome Downloader**, and choose **Uninstall**.
3. Remove the extension from each browser.

Your downloads stay where they are. Uninstalling also removes the app's registration for magnet links and `.torrent` files. History, torrents and settings stay in `%USERPROFILE%\.awesome-downloader`; delete that folder to remove them too.

## Troubleshooting

**The browser still asks where to save files.** Check that **Intercept browser downloads** is on in the extension's popup and that **Browser Integration** says **Connected**. If you use the store extension, switch to the [included one](#install-the-included-extension). Some downloads [always stay in the browser](#download-a-file).

**There is no video button.** Reload the page and play the video. If it is still missing, select **Refresh** in **Browser Integration**. Some sites are not supported.

**"Manifest file is missing or unreadable."** You chose the wrong folder. Load the [`extension` folder](#install-the-included-extension) that contains `manifest.json`, not the file itself or the `icons` folder.

**There is no Developer mode or Load unpacked button.** Your workplace or school may restrict extensions. Ask its administrator.

**A paused video won't resume.** Its session has expired. Choose the video again in the browser.

**A download uses one connection.** The server doesn't support splitting the file.

**A torrent doesn't start or is slow.** Select it and open **Trackers** and **Peers** in the details pane. A torrent with no seeds may not finish until someone who has all the files comes online. Check that DHT and peer exchange are on in **Options**, and allow Awesome Downloader in Windows Firewall so that peers can connect to you.

**"The save folder is missing."** The drive or folder the torrent was saved to is not there. Reconnect the drive and select **Resume**.

**Magnet links or `.torrent` files open another app.** See [Open torrents from Windows and the browser](#open-torrents-from-windows-and-the-browser).

**Something else.** The app writes errors to `%USERPROFILE%\.awesome-downloader\logs\app.log`. When you report a problem, include your Windows, browser and app versions, and leave out cookies and signed media links.

## Privacy

The app has no account and no telemetry. When it takes over a download it uses the cookies and headers your browser sent for that file, keeps them in memory, and never writes them to history. Torrents connect to trackers and other people's computers, who can see your IP address. The full details are in the [privacy policy](../PRIVACY.md).
