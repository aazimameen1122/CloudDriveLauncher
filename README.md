# Cloud Drive Launcher

**Google Drive, as a drive on this PC.**

Cloud Drive Launcher mounts your cloud storage as normal Windows drive
letters (for example `X:`, `Y:`, `Z:`) so they show up in This PC and
work in every app — no syncing everything to your disk. It is a clean,
small front-end for [rclone](https://rclone.org) with the
[WinFsp](https://winfsp.dev) driver doing the mounting.

By **Aazim Ameen**. Version 4.0 adds a **Telegram drive** — a private channel in your own
account mounted as a drive letter, with optional AES-256 encryption —
on top of 3.0 multiple accounts and clouds (Google Drive, OneDrive,
Dropbox, MEGA), system tray, storage bars, auto-reconnect, dark mode,
an automatic backup folder and a proper installer.

## Features

- **Multiple drives at once** — several accounts, each with its own letter
- **Google Drive, OneDrive, Dropbox, MEGA and Telegram** — Telegram uses
  your own api_id/api_hash from my.telegram.org, files live in a private
  channel, big files split automatically, optional AES-256 encryption.
  Telegram is a messenger, not storage: keep another copy of anything
  important, heavy use can hit account limits
- One-click mount / unmount, live status, storage bar, account shown
- **System tray** — closing the window keeps drives mounted; a warning
  stops you closing mid-upload
- **Auto-reconnect** if a mount drops, Windows notifications when sync ends
- Mount a single folder, **read-only mode**, upload/download **speed limit**
- Cache folder, size limit (default 20 GB), current cache use, clear button
- **Backup folder** mirrored to the cloud on a schedule
- Optional custom Google API client ID/secret for your own quota
- Auto-mount, start with Windows, **dark mode**, update checker
- Installer or portable zip; clean English UI, log tucked away

## Safety, by design

This rewrite fixes problems found in an earlier build that circulated
under someone else's branding:

- **No license-key secret in the code.** The app is open source (MIT);
  there is nothing to extract and no keys to forge.
- **Your client secret is never stored in plain text.** It is encrypted
  with Windows DPAPI for your user account, and passed to rclone via
  environment variables — never on the command line.
- **Unmount stops only this app's own rclone process.** It does not
  kill Explorer, does not kill every rclone on the machine, and does
  not run `net use * /delete` to wipe all your network drives.
- **Deleted files go to Google Drive trash.** No permanent-delete flag.
- **The WinFsp driver is not silently downloaded and installed.** If it
  is missing, the app says so and links you to the official release page.

## Download

Grab `CloudDriveLauncher-4.0.0-Setup.exe` from
[Releases](https://github.com/aazimameen1122/CloudDriveLauncher/releases)
and run it — or take the zip, unzip it, and open
`CloudDriveLauncher.exe`. The release build is
self-contained (.NET bundled) and includes the official rclone binary
in `tools/`, checksum-verified during the build — see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

The only separate install is the free [WinFsp](https://winfsp.dev/rel/)
driver; the app tells you if it is missing and links to the official
page. Windows may show a SmartScreen warning because the exe is not
code-signed yet: **More info → Run anyway**.

## Requirements (building from source)

- Windows 10/11 (64-bit)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) to build
- [WinFsp](https://winfsp.dev/rel/) — free, signed driver, install once
- [rclone](https://rclone.org/downloads/) — put `rclone.exe` in a
  `tools` folder beside `CloudDriveLauncher.exe`, or install it and add
  it to your PATH

## Build

```powershell
dotnet build src/CloudDriveLauncher -c Release
```

Every push is also built on GitHub Actions (Windows) — see the
**Actions** tab for a downloadable build artifact.

## How it works

1. **Connect** creates an rclone remote for that account, opening
   sign-in in your browser for OAuth providers. Tokens stay in
   `%AppData%\CloudDriveLauncher\rclone.conf` on your PC.
2. **Mount** runs `rclone mount <remote>: X:` with a full VFS cache, so
   files open like local files and uploads finish in the background.
3. **Unmount** stops that one rclone process. Nothing else is touched.

Settings live in `%AppData%\CloudDriveLauncher\settings.json`.

## License

MIT — see [LICENSE](LICENSE). rclone and WinFsp are separate projects
with their own licenses; this app only calls them.

## VirusTotal

The v2.0.0 release zip was scanned on VirusTotal on 2026-12-11:
**0/64 security vendors flagged it.**
Report: https://www.virustotal.com/gui/file/2c9644ccf9f8bcd79f84cc4876e7d7e06fed32b8421235e690836a75098409b4/detection
