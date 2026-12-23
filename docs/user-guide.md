# Awesome Downloader user guide

- [Install](#install)
- [Connect your browser](#connect-your-browser)
- [Download a file](#download-a-file)
- [Download a video](#download-a-video)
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

**From the app.** Select **Add URL** or press <kbd>Ctrl</kbd>+<kbd>N</kbd>. Enter one URL per line to add several. To add many at once, use **Tasks → Import → From text file**.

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

## Follow a download

A window for each download shows its status, speed, time left and whether it can resume.

- **Hide details / Show details** folds the list of connections away. The app remembers your choice for every download.
- **Speed Limiter** sets one limit for all downloads.
- **Options on completion** sets the notification and whether the folder opens. These also apply to all downloads.
- **Close** on an unfinished download asks whether to minimize the window or cancel the download.

When the download finishes, the window changes to **Download complete**. **Open**, **Open with…** and **Open folder** do what they say and close it. If the file can't be opened, the window stays open and shows why. Select **Don't show this dialog again** to skip it in future.

## The main window

- **Categories** on the left filter the list. Drag the edge of this sidebar to resize it, or focus the edge with <kbd>Tab</kbd> and press <kbd>←</kbd> or <kbd>→</kbd>. The width returns to normal when you quit the app.
- Select a column heading to sort. Double-click a download to open its window.
- **Delete** removes a download from the list. The downloaded file stays on your PC.

| Shortcut | Action |
| --- | --- |
| <kbd>Ctrl</kbd>+<kbd>N</kbd> | Add a download |
| <kbd>Ctrl</kbd>+<kbd>F</kbd> | Find |
| <kbd>Delete</kbd> | Remove the selected downloads |

Closing the main window keeps the app running in the tray. Select the tray icon to bring it back. Quit from **Tasks → Exit** or the tray icon's menu.

## Schedule and queue

Open **Scheduler** to see what is planned, and choose **Add scheduled download…** to plan another. Scheduled downloads start only while the app is running.

- **Start Queue** starts every paused and scheduled download now.
- **Stop Queue** pauses everything that is running or waiting.

## Options

| Option | What it does |
| --- | --- |
| Start Awesome Downloader with Windows | Starts in the tray when you sign in. |
| Default download folder | Used when a category has no folder of its own. |
| Maximum simultaneous downloads | 1 to 16. Others wait their turn. |
| Maximum connections per file | 1 to 16. The server must support it. |
| Speed limit | In KB/s, for all downloads. 0 means no limit. |

## Updates

The app checks GitHub for a new version every six hours. It asks before downloading an update and again before restarting. If downloads are running, choose **Later** and let them finish. To check now, use **Help → Check for updates…**.

After an update, reload the included extension on your browser's extensions page, then reload your video tabs.

## Uninstall

1. Quit the app from the tray.
2. Open **Settings → Apps → Installed apps**, find **Awesome Downloader**, and choose **Uninstall**.
3. Remove the extension from each browser.

Your downloads stay where they are. History and settings stay in `%USERPROFILE%\.awesome-downloader`; delete that folder to remove them too.

## Troubleshooting

**The browser still asks where to save files.** Check that **Intercept browser downloads** is on in the extension's popup and that **Browser Integration** says **Connected**. If you use the store extension, switch to the [included one](#install-the-included-extension). Some downloads [always stay in the browser](#download-a-file).

**There is no video button.** Reload the page and play the video. If it is still missing, select **Refresh** in **Browser Integration**. Some sites are not supported.

**"Manifest file is missing or unreadable."** You chose the wrong folder. Load the [`extension` folder](#install-the-included-extension) that contains `manifest.json`, not the file itself or the `icons` folder.

**There is no Developer mode or Load unpacked button.** Your workplace or school may restrict extensions. Ask its administrator.

**A paused video won't resume.** Its session has expired. Choose the video again in the browser.

**A download uses one connection.** The server doesn't support splitting the file.

**Something else.** The app writes errors to `%USERPROFILE%\.awesome-downloader\logs\app.log`. When you report a problem, include your Windows, browser and app versions, and leave out cookies and signed media links.

## Privacy

The app has no account and no telemetry. When it takes over a download it uses the cookies and headers your browser sent for that file, keeps them in memory, and never writes them to history. The full details are in the [privacy policy](../PRIVACY.md).
