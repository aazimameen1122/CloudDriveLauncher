# Cloud Drive Launcher

**Google Drive, as a drive on this PC.**

Cloud Drive Launcher mounts your Google Drive as a normal Windows drive
letter (for example `X:`) so it shows up in This PC and works in every
app — no syncing your whole Drive to your disk. It is a clean, small
front-end for [rclone](https://rclone.org) with the
[WinFsp](https://winfsp.dev) driver doing the mounting.

By **Aazim Ameen**. Version 2.0 is a ground-up redesign: one screen,
one job — see the drive status and mount it in one click.

## Features

- One-click mount / unmount, with live status and sync activity
- Google sign-in through your browser (rclone's OAuth flow)
- Optional custom Google API client ID/secret for your own quota
- Choose the drive letter, cache folder, and cache size limit
  (default 20 GB in your local app data — not a surprise 150 GB on `D:`)
- Auto-mount when the app opens, optional start with Windows
- Clean English UI, activity log tucked away until you want it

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

Grab the zip from
[Releases](https://github.com/aazimameen1122/CloudDriveLauncher/releases),
unzip it, and open `CloudDriveLauncher.exe`. The release build is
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

1. **Connect** runs `rclone config create gdrive drive scope drive`,
   which opens Google sign-in in your browser. The token stays in
   `%AppData%\CloudDriveLauncher\rclone.conf` on your PC.
2. **Mount** runs `rclone mount gdrive: X:` with a full VFS cache, so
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
