# Lunyx

Controls the user's Android phone from this Windows PC: screen mirroring with mouse and keyboard, file transfers in both directions, phone details and apps. It works over a USB cable, the same Wi-Fi, or any address the PC can reach (for example through a VPN). Nothing is installed on the phone.

It is the sibling of **Sunyx** (`c:\@projects\legion`), which controls the laptop itself, and uses the same stack: one C# / .NET 10 WPF window that hosts WebView2. The user chose the name and the crescent-moon logo on 2026-12-08.

## How it reaches the phone

- **adb**, spoken directly: `native/Adb/AdbClient.cs` talks to the adb server on 127.0.0.1:5037 (host services, shell v2, `exec:`, `sync:`), so no `adb.exe` process is started per command.
  - adb.exe and its two DLLs are built into the exe and unpacked to `%LOCALAPPDATA%\Lunyx\adb\<hash>\`.
  - When an adb server is already running (from `c:\@projects\platform-tools` or Android Studio), Lunyx uses it.
- **Files**: the adb sync protocol (`native/Adb/Sync.cs`) with up to 3 connections per transfer (`Api/Transfers.cs`).
- **Mirror**: scrcpy-server 5.0.1 (`vendor/scrcpy`, Apache 2.0) is pushed to `/data/local/tmp/lunyx-server.jar` and run with `app_process`. The server deletes its jar itself.
  - `Mirror/Mirror.cs` relays video, audio and control over a local WebSocket (`Web/Streams.cs`, 127.0.0.1, random port and key).
  - The page decodes the video with WebCodecs (`renderer/mirror.js`) and plays the sound with an AudioWorklet (`renderer/audio.js`).
- **Gallery** (`Api/GalleryApi.cs`, `renderer/gallery.js`): the list is Android's media index, read with `content query --uri content://media/external/{images,video}/media` (about 2 s for 5,000 items). The columns are `datetaken`, not `date_taken`.
  - Thumbnails are the phone's own cache: `/sdcard/Pictures/.thumbnails/<id>.jpg` and `Movies/.thumbnails/<id>.jpg`, about 300 px, read over pooled sync connections. A missing one is made with `content read --uri …/media/<id>/thumbnail` (about 1.3 s, Android 10+), and the phone keeps it.
  - `Web/Media.cs` serves them to the page at `https://lunyx.local/media/thumb` and `media/file`. A `Range` request (a `<video>`) gets that part of the file through `dd iflag=skip_bytes,count_bytes`, so videos stream and seek without being copied. Requests wait newest-first (`Lifo`), so what is on screen comes first.
  - Deleting is `files.delete` (rm). On Android 11+ the phone's media index and thumbnail cache follow by themselves.
- **Phones** are grouped by `ro.serialno`, so a phone on both USB and Wi-Fi is one phone. USB is preferred because it is faster.
  - Phones switched to Wi-Fi are remembered in settings (`known`) and reconnected every 20 s.
- **Pairing** (Android 11+ Wireless debugging), on the Connect page: by six-digit code, or by a QR code the page draws (`renderer/qr.js`, `WIFI:T:ADB;S:<name>;P:<password>;;`). After the scan, the phone announces `_adb-tls-pairing` under that name. The page sees it in `phone.mdns` (the adb server's `host:mdns:services`) and calls `phone.pair`.
  - adb answers a failed `host:pair:` with `OKAY` and then `FAIL<len><why>`. `ReadHexString` turns that into an `AdbException`.
  - Pairing only exchanges keys; the phone is then connected at a different, random port, which it announces as `_adb-tls-connect`. The moto g35's announcement never reaches this PC (2026-12-13: paired five times, never listed in `adb mdns services`). So `PhoneApi.Joined` also finds the port itself: `native/Adb/WirelessPort.cs` tries 32768–60999 at the phone's address (the moto drops closed ports silently, about 6 s for the range) and takes the one that answers adb's `CNXN` with `STLS`.

- **Messages and Calls** (`Api/MessagesApi.cs`, `renderer/messages.js`): read through `content query` (`native/Adb/Content.cs`, which the gallery uses too). Over adb these can be read but not changed or sent.
  - Texts: `content://sms`, plus `content://mms` with its parts (`content://mms/part`). Conversations and their addresses: `content://mms-sms/conversations?simple=true` and `content://mms-sms/canonical-addresses`. Calls: `content://call_log/calls`. Contacts: `content://com.android.contacts/data`, also saved as one vCard 3.0 file.
  - The page polls every 20 s for messages past the highest ids it has (`since`).
  - Replying opens Google Messages with the text filled in (`SENDTO smsto:` + `sms_body`), and the user taps Send. A call goes to `com.android.server.telecom`: Zoom also takes `CALL`, and a plain request would make Android ask which app to use.
  - RCS chats with people stay inside Google Messages. RCS business messages are MMS with a `application/vnd.gsma.botmessage.v1.0+json` part, which is read one at a time with `content read` (about 1.1 s). Their address, `<base32>=*@bot.rcs.google.com`, decodes to `<agent>_;_<Name>_;_#<colour>`.
- **Controls** on Home (`Api/ControlsApi.cs`): one shell call reads them all, and each change is one command.
  - Media volume: `cmd media_session volume --stream 3 --get/--set`. Brightness: `settings … system screen_brightness(_mode)` (0–255 on the g35). Do Not Disturb: `cmd notification set_dnd priority|off`. Dark mode: `cmd uimode night yes|no`.
  - Wi-Fi and Bluetooth are read from `cmd wifi status` and `dumpsys bluetooth_manager` (`enabled:`), not the settings: `bluetooth_on` stayed 2 on the g35 with Bluetooth off. Wi-Fi can't be turned off from a Wi-Fi-only link.
  - Links: `am start -a VIEW -d` for http(s), mailto, geo and market links only.
- **Find my phone**: the clock app's timer (`SET_TIMER`, 1 s, `SKIP_UI`, which also deletes it afterwards) rings on the alarm stream, which silent mode doesn't mute. The alarm volume is raised to max first and put back on Stop (`DISMISS_TIMER`) or after 5 minutes.
- **Recording** (`Mirror/Recorder.cs`): the phone's H.264 goes into the MP4 untouched; the raw sound is encoded to AAC by Windows' Media Foundation encoder, called through its COM vtable. The MP4 writer is hand-written (moov at the end).
  - Video and sound share the phone's clock (sound started 105 ms after the first frame in a test). A rotation starts a new file, `<name> (2).mp4`. Files go to `Videos\Lunyx`.
- **App windows** (`AppWindow.cs`, `renderer/window.html`): a mirror with `new_display=` and `start_app=<package>`, so the app runs on a virtual display and the phone's own screen stays free. One window per phone and app.
- **Send to › Lunyx** (`Core/SendTo.cs`): a shortcut in the SendTo folder runs `Lunyx.exe --send <files>`, which hands the paths to the running copy over a named pipe. APKs are installed; other files go to `/sdcard/Download`.
- **Battery alerts** (`Core/Alerts.cs`): `dumpsys battery` every 60 s, with a Windows notification at the chosen high and low levels.
- **Photo backup** (`Api/BackupApi.cs`): when a phone connects (and backup is on), new files in `/sdcard/DCIM/Camera` are copied to `Pictures\Lunyx Backup\<phone>`. A list of what was copied is kept in `backup\<phone id>.txt` in the settings folder.
- **Wi-Fi downloads** (`Api/Transfers.cs`): a file of 16 MB or more is read in pieces of 2–16 MB with `exec:dd … iflag=skip_bytes,count_bytes`, on 8 connections, each written at its place in the `.lunyx-part` file. USB still copies whole files over sync.
- **Updates** (`Core/Updates.cs`, Settings › Updates): `api.github.com/repos/umang988/lunyx/releases/latest` (no drafts or pre-releases; a 404 means no release yet) and its `Lunyx.exe` asset. Only `https://github.com/umang988/lunyx/releases/download/…` is downloaded.
  - The version is `<Version>` in `Lunyx.csproj` only (`App.Version` reads it from the assembly). The tag `vX.Y.Z` must match it.
  - Install downloads to `%LOCALAPPDATA%\Lunyx\update`. It then checks the size, the asset's `digest` (SHA-256), and the exe's own ProductName and FileVersion against the tag. A mismatch changes nothing.
  - The running exe is renamed into the update folder, or hidden beside itself as `.Lunyx-old-*.exe` on another drive. The new one takes its path, and is started with `--updated <pid>`, which waits for the old process to exit. The next start deletes the leftovers.
  - Automatic check (`updateCheck`, on by default): 30 s after start, then hourly, asking GitHub at most once per 20 h (`updateChecked`). The tray notifies once per version (`updateSeen`). A development build (Lunyx.dll beside the exe) refuses to install.
- **Releases** (`.github/workflows/release.yml`): pushing a tag `vX.Y.Z` builds on `windows-latest` with Platform-Tools from `dl.google.com`, and runs `gh release create` with the commit subjects since the previous tag as notes. It stops if the tag differs from `<Version>`.
- Notifications can be read with `dumpsys notification --noredact` (not built yet). Sending texts, and anything live on the phone, would need a companion app.

## The user's phone and measured speeds (2026-12-08)

Motorola moto g35 5G (serial ZA222TM7WL), Android 15, Unisoc UMS9620. Its USB port is USB 2.0, and it joins the 5 GHz Wi-Fi at 433 Mbps (one antenna).

| 512 MB file | adb push / pull | Lunyx | direct TCP (nc) |
|---|---|---|---|
| USB, to the phone | 25.4 MB/s | 33.9 MB/s | – |
| USB, from the phone | 36.8 MB/s | 37.6 MB/s | – |
| Wi-Fi, to the phone | 15.2 MB/s | 18.8 MB/s | 20.3 MB/s |
| Wi-Fi, from the phone | 11.1 MB/s | 11.9 MB/s | 18.4 MB/s |

- USB is at the cable's limit.
- Wi-Fi downloads are held back by adb's flow control per stream, and the Wi-Fi itself varies from day to day.
  - On the first day, `adb pull` got 11.1 MB/s, three parallel pulls 15.0 MB/s together, and direct TCP 18.4 MB/s.
  - On 2026-12-08 (a better Wi-Fi day), `adb pull` reached 19.8–20.5 MB/s. One `exec:` stream (cat or dd) got only 9 MB/s, since adbd passes a process's output in smaller packets. Parallel `exec:dd` pieces got 12.5 (2), 16 (4), 18.9 (6), 20.2 (8) and 21.4 MB/s (12).
  - Lunyx now uses 8 pieces: 18.6 MB/s for 256 MB and 16.1 MB/s for 40 MB on that day (16.2 and 13.3 MB/s with 4).
- The mirror runs at about 40 fps and 6–9 Mbit/s at 1080×2400 over USB, and 25–47 fps over Wi-Fi.

## Layout

| Folder | What it is |
|---|---|
| `native/` | The app. `Adb/` is the adb client, sync protocol, server start and the phone list. `Api/*.cs` answers the page: `lh.call(name, args)` reaches `Api.Call`. `Mirror/` runs scrcpy sessions. `Web/` serves the page and the stream WebSocket. `Core/` holds paths, settings, autostart, tray, log, Send To and battery alerts. `AppWindow.cs` is the window for one app. |
| `renderer/` | The UI (HTML, CSS, JS), built into the exe and served at `https://lunyx.local/`. `base.js` is the shared helpers (`h`, `api`, `toast`, `dropZone`), `app.js` the pages, `window.html` / `window.js` an app window, `phone.js` the CSS-3D phone, `mirror.js` the mirror client, `gallery.js` the gallery and its viewer, `messages.js` the Messages and Calls pages, `qr.js` the QR encoder (checked module for module against Nayuki's reference). `native/Web/bridge.js` gives it `window.lh`. |
| `vendor/scrcpy/` | scrcpy-server v5.0.1 and its licence. A newer server needs the version string in `Mirror.cs` changed with it. |
| `brand/` | The Lunyx brand kit (logo, mark, app icon) and `source/BrandKit.cs`, which draws them. `native/Assets/app.ico` and `renderer/logo.png` are copied from `brand/app-icon/`. |
| `.github/workflows/` | `release.yml`: a pushed tag `vX.Y.Z` becomes a GitHub release with `Lunyx.exe`. |

## Build

- `native\build.cmd` (add `q` to skip the pause). From the PowerShell tool: `& cmd.exe /c '"c:\@projects\my-phone\native\build.cmd" q'`.
  - It publishes the app and copies it to **`Desktop\Lunyx.exe`**.
  - This works while the user's copy is running: the running exe is moved aside to `%TEMP%`.
- adb is taken from `c:\@projects\platform-tools` at build time (the `AdbDir` property in `Lunyx.csproj`).
- The .NET SDK is at `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`. It is not on PATH.
- After a change in `native/` or `renderer/`, rebuild, then tell the user to quit from the tray icon and reopen. **Never close their running copy yourself.**

## Data

- `%APPDATA%\Lunyx\settings.json`: settings and remembered Wi-Fi phones. `%APPDATA%\Lunyx\backup\`: what the photo backup has copied, per phone.
- `%LOCALAPPDATA%\Lunyx`: the page engine's cache (`WebView2`), the unpacked adb, files opened from the phone (`open\`), update downloads and the replaced exe (`update\`, emptied at start) and `lunyx.log`.
- Files from the phone go to `Downloads\Lunyx` (changeable in Settings). Screenshots go to `Pictures\Lunyx` and the clipboard. Recordings go to `Videos\Lunyx`, and the photo backup to `Pictures\Lunyx Backup` (changeable).
- The "Send to" shortcut is `%APPDATA%\Microsoft\Windows\SendTo\Lunyx.lnk`, made at start (unless turned off in Settings).

## Testing

- `--profile <scratch dir>`: own data folder, with its own single-instance lock and Send To pipe, so a test copy runs next to the user's. It doesn't touch the Send To shortcut.
- `--send <files…>`: what the Send To shortcut runs. With `--profile`, it goes to that profile's copy.
- `--shots <dir> [--pages a,b] [--wait ms] [--width px] [--eval @file.js]`: renders the pages off-screen to PNG files, plus `stats.txt`.
- `--devtools`: enables F12. `--hidden`: used by start-with-Windows.
- `--eval @file.js` runs inside the page, so a test can call the API the way the buttons do (`api('files.upload', …)`, `mirrorView`, `MSG`). Write test scripts with the Write tool: the Bash tool's heredocs lose doubled backslashes in Windows paths. In Git Bash, set `MSYS_NO_PATHCONV=1` before passing phone paths such as `/sdcard/...` to adb.
- An API call's `phone` can be a phone id or one link's serial (for example `192.168.29.173:5555`), so a test can use the Wi-Fi link while the cable is plugged in.
- **The backend really deletes files on the phone and uninstalls apps.** In tests, only touch files Lunyx made in a scratch folder on the phone (for example `/sdcard/Download/lunyx-test/`), and remove it afterwards. Never delete or uninstall anything of the user's, and never test the delete guard by sending real folders such as `/sdcard`.
- Use a scratch profile with `clipboardSync` off: the mirror otherwise writes the phone's clipboard to the user's real one.
- A gallery test that opens a video should set `video.muted = true` straight after the click: otherwise it plays out of the PC's speakers.
- QR pairing can be tested without the phone's camera. In `--eval`, set `crypto.getRandomValues = (a) => a.fill(0)` and press **New code**: the code is then named `lunyx-aaaaaa`. Announce `_adb-tls-pairing._tcp` under that name from this PC (Python `zeroconf`), as the phone would. adb sees it, and the page goes from waiting to pairing; the pairing then fails, since nothing answers.
- **Messages, Calls and Contacts show the user's private texts, codes and numbers.** A test of them returns counts, never text. Blur the page before any capture with `document.styleSheets[0].insertRule('<selectors>{filter:blur(7px) !important}')`: the page's CSP refuses a `<style>` element. Check that the blur applied before capturing. Never press Call or Send in a test: check the dialog and Cancel it, and check intents with `cmd package resolve-activity`, which opens nothing.
- **Find my phone is loud.** Test it with the alarm volume set to 1 first (`cmd media_session volume --stream 4 --set 1`), dismiss it after a few seconds, and put the volume back. Check the clock intents with `cmd package resolve-activity` first.
- Recordings made in a test land in the real `Videos\Lunyx`: delete them afterwards. An app window opens on the user's real desktop. ffprobe and ffmpeg are in `C:\Program Files\Topaz Labs LLC\Topaz Video AI\` to check an MP4.
- Never start the photo backup on the user's camera roll in a test: it copies thousands of files. Test it on `backup.status` counts, or with a scratch source.
- **Updates replace the exe they run from.** Test them on a copy in a scratch folder, never on `Desktop\Lunyx.exe`, with `--profile` and `--update-feed http://127.0.0.1:<port>/<file>.json`. Serve a fake `releases/latest` answer there, with an exe published with `-p:Version=0.1.1` into a scratch folder.
  - A localhost download finishes in well under a second, so a Cancel test needs a throttled server.
  - A successful install restarts the scratch copy with its window on the real desktop: stop that process afterwards.
  - Never push a `v*` tag or create a GitHub release in a test: it is public at once, and every user's Lunyx offers it.
- After a Wi-Fi test, put the phone back as it was (`adb disconnect <ip>:5555`, then `adb -s <serial> usb`).
- The adb server is shared with the user's other tools. Don't kill it (`adb kill-server`) while they may be using it.
