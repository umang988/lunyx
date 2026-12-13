<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="brand/logo/lunyx-logo-on-dark.svg">
    <img src="brand/logo/lunyx-logo-on-light.svg" alt="Lunyx" width="260">
  </picture>
</p>

<p align="center"><b>Your Android phone on your Windows PC.</b> Nothing to install on the phone.</p>

Lunyx lets you see and control your phone's screen, copy files both ways at full speed, check its battery and storage, and manage its apps. It works over a USB cable, the same Wi-Fi, or any address the PC can reach (for example through a VPN).

## What it does

- **Mirror** the screen with mouse, keyboard and sound. **Record** it to an MP4 (in `Videos\Lunyx`). Drop files on it to send them: an APK installs itself, and anything else goes to the phone's Download folder.
- **Apps in their own windows**: the Window button on the Apps page opens an app on a second, hidden screen of the phone, so the phone stays free.
- **Gallery**, **Messages**, **Calls** and **Contacts**, read from the phone. Videos stream and seek without being copied first. Contacts can be saved as one vCard file.
- **Files** both ways. Large files from the phone over Wi-Fi are read in parallel pieces.
- **Controls** on the Home page: volume, brightness, Wi-Fi, Bluetooth, Do Not Disturb, dark mode, music keys, open a link on the phone, and **Find my phone**, which rings it at full volume even on silent.
- **Battery alerts** on the PC when the phone is charged to your limit or runs low.
- **Send to › Lunyx** when you right-click files in File Explorer.
- **Photo backup**: new camera photos and videos are copied to `Pictures\Lunyx Backup` whenever the phone connects (turn it on in Settings).
- **Wireless pairing** (Android 11 and later) with a six-digit code or a QR code shown on the Connect page.
- **Updates** from this repository's GitHub releases: Settings › Updates says when a new version is out, shows what changed, and installs it with **Install and restart**.

## Requirements

- Windows 10 or 11, 64-bit.
- The [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). Windows points you to it on first start if it's missing.
- The WebView2 Runtime, which comes with Windows 11 and current Windows 10.
- An Android phone with USB debugging on. Mirroring works from Android 5.0. Its sound needs Android 11, app windows need Android 10, and wireless pairing needs Android 11.

Lunyx is developed and tested on a Motorola moto g35 5G with Android 15.

## Set up the phone once

1. Settings › About phone: tap **Build number** seven times (on realme: About device › Version).
2. Developer options: turn on **USB debugging**.
3. Plug the phone in and tap **Allow** ("Always allow from this computer").

To go cable-free, press **Switch to Wi-Fi** on the Connect page while the phone is plugged in, then unplug it. Lunyx remembers the phone and reconnects to it. On Android 11 and later you can also pair with **Wireless debugging** and a code or a QR code.

## Build

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
2. Download [Android SDK Platform-Tools](https://developer.android.com/tools/releases/platform-tools) for Windows and unzip it next to this repository's folder, so that it sits at `..\platform-tools` from the repository root. To keep it somewhere else, set `AdbDir` first:
   ```bat
   set AdbDir=C:\path\to\platform-tools
   ```
3. Run `native\build.cmd`. It publishes one exe to `native\publish\Lunyx.exe` and copies it to your desktop.

adb is built into the exe and unpacked to `%LOCALAPPDATA%\Lunyx\adb\` on first use. If the build can't find Platform-Tools, the exe is built without it and uses an adb on `PATH`, in `ANDROID_HOME` / `ANDROID_SDK_ROOT`, or in `%LOCALAPPDATA%\Android\Sdk`.

You can rebuild while Lunyx is running: the running exe is moved aside. Quit Lunyx from its tray icon and open it again to get the new build.

## Releases and updates

Lunyx updates itself from this repository's [releases](https://github.com/umang988/lunyx/releases). To publish one:

1. Set `<Version>` in `native/Lunyx.csproj` (for example `0.2.0`) and commit it.
2. Tag the commit and push the tag:
   ```bat
   git tag v0.2.0
   git push origin v0.2.0
   ```

The [Release workflow](.github/workflows/release.yml) then builds `Lunyx.exe` on GitHub (with Platform-Tools downloaded from Google) and publishes it as release `v0.2.0`, with the commits since the previous release as its notes. The tag must match `<Version>`, or the workflow stops. A release can also be made by hand on GitHub, as long as it has a `Lunyx.exe` built with the same version attached.

In Lunyx, **Settings › Updates** checks GitHub once a day (this can be turned off) and on **Check now**. **Install and restart** downloads the new exe, checks it against the release (its size, its SHA-256 checksum, and the name and version built into it), puts it in place of the running one, and opens it again. If anything doesn't match, nothing is changed. Drafts and pre-releases are never offered.

## How it works

- **One window, a web page inside.** Lunyx is a C# / .NET 10 WPF window hosting WebView2. The interface (`renderer/`, HTML, CSS and JavaScript) is built into the exe and served to the page at `https://lunyx.local/`.
- **adb, spoken directly.** Lunyx talks to the adb server on `127.0.0.1:5037` itself (host services, shell, `exec:` and the `sync:` file protocol), so no `adb.exe` is started per command. If an adb server is already running (from Android Studio, scrcpy or a terminal), Lunyx uses it.
- **Mirroring.** [scrcpy](https://github.com/Genymobile/scrcpy)'s server is pushed to the phone and run there with `app_process`. Lunyx relays its video, sound and input over a local WebSocket (127.0.0.1, random port and key). The page decodes the H.264 video with WebCodecs and plays the sound with an AudioWorklet.
- **Recording.** The phone's H.264 goes into the MP4 untouched. The sound is encoded to AAC with Windows' Media Foundation encoder.
- **Files.** The adb sync protocol, with up to 3 connections per transfer. Over Wi-Fi, a file of 16 MB or more is read from the phone in 2–16 MB pieces on 8 connections at once, because adb's flow control holds back each single stream.
- **Gallery, Messages, Calls and Contacts** are read from Android's own content providers (`content query`). Gallery thumbnails come from the phone's thumbnail cache.
- **One phone, two links.** A phone on both USB and Wi-Fi is shown once, and USB is used because it's faster.

## Speed

Copying a 512 MB file with a moto g35 5G (USB 2.0 port, 5 GHz Wi-Fi at 433 Mbps):

| | `adb push` / `adb pull` | Lunyx |
|---|---|---|
| USB, to the phone | 25.4 MB/s | 33.9 MB/s |
| USB, from the phone | 36.8 MB/s | 37.6 MB/s |
| Wi-Fi, to the phone | 15.2 MB/s | 18.8 MB/s |
| Wi-Fi, from the phone | 11.1 MB/s | 11.9 MB/s |

USB runs at the cable's limit. Wi-Fi speeds vary from day to day: on a better day, Lunyx read a 256 MB file from the phone at 18.6 MB/s. The mirror runs at about 40 fps at 1080×2400 over USB, and 25–47 fps over Wi-Fi.

## What it can't do yet

- Messages, calls and contacts can be read but not changed over adb. **Reply** opens Google Messages on the phone with your text filled in, and you tap Send there. RCS chats with people stay inside Google Messages.
- The phone's notifications are not shown on the PC yet.
- Wi-Fi can't be turned off from the phone's Wi-Fi link, since that would cut the link itself.

## Privacy and safety

- Lunyx talks to the phone only through adb on this PC. Its one internet connection is to GitHub: once a day it looks for a new version (Settings › Updates, can be turned off), and it downloads one only when you press Install. Nothing about you or the phone is sent.
- USB debugging gives a PC full access to the phone. Only allow PCs you trust.
- Lunyx really deletes files and uninstalls apps when you ask it to.

## Where things go

| What | Where |
|---|---|
| Files from the phone | `Downloads\Lunyx` (changeable in Settings) |
| Screenshots | `Pictures\Lunyx`, and the clipboard |
| Recordings | `Videos\Lunyx` |
| Photo backup | `Pictures\Lunyx Backup\<phone>` (changeable) |
| Settings and remembered Wi-Fi phones | `%APPDATA%\Lunyx\settings.json` |
| Log, unpacked adb, page cache, update downloads | `%LOCALAPPDATA%\Lunyx` |
| The Send To shortcut | `%APPDATA%\Microsoft\Windows\SendTo\Lunyx.lnk` (can be turned off in Settings) |

## Project layout

| Folder | What it is |
|---|---|
| `native/` | The app. `Adb/` is the adb client, the sync protocol and the phone list. `Api/` answers the page. `Mirror/` runs mirroring and recording. `Web/` serves the page and the stream WebSocket. `Core/` holds settings, the tray icon, autostart, Send To, battery alerts and updates. |
| `.github/workflows/` | `release.yml`: builds and publishes a release when a version tag is pushed. |
| `renderer/` | The interface: `app.js` (the pages), `mirror.js`, `audio.js`, `gallery.js`, `messages.js`, `phone.js` (the 3D phone), `qr.js` (the QR encoder). |
| `vendor/scrcpy/` | scrcpy-server v5.0.1 and its licence. |
| `brand/` | The logo, mark and app icon, and `source/BrandKit.cs`, which draws them. |

## Command line

| Option | What it does |
|---|---|
| `--profile <dir>` | Uses its own data folder, so a test copy runs next to your own. |
| `--send <files…>` | Sends files to the phone through the running copy (what Send To runs). |
| `--hidden` | Starts in the tray (used by start with Windows). |
| `--devtools` | Turns on F12 developer tools. |
| `--shots <dir>` | Renders the pages to PNG files (`--pages a,b`, `--wait ms`, `--width px`, `--eval @file.js`). |
| `--update-feed <url>` | Looks for new versions at this address on this PC instead of GitHub (for testing updates). |

## Credits

- Screen mirroring uses the server part of [scrcpy](https://github.com/Genymobile/scrcpy) by Genymobile (Apache License 2.0, see `vendor/scrcpy/LICENSE`).
- adb is from the [Android SDK Platform-Tools](https://developer.android.com/tools/releases/platform-tools). It isn't kept in this repository and is built into the exe at build time.
- The logo is set in [Space Grotesk](https://github.com/floriankarsten/space-grotesk) (SIL Open Font License, see `brand/fonts/OFL.txt`).
