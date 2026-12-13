# Third-party notices

Cloud Drive Launcher itself is MIT licensed (see LICENSE).
Release builds bundle these separate projects:

## rclone

`tools/rclone.exe` is the official rclone binary, downloaded from
https://downloads.rclone.org during the release build and verified
against rclone's published SHA256SUMS before packaging.

rclone is Copyright (C) Nick Craig-Wood and contributors, licensed
under the MIT License. Source and license:
https://github.com/rclone/rclone

## WinFsp

WinFsp is **not** bundled. It is a separate driver you install from
https://winfsp.dev — Copyright (C) Bill Zissimopoulos, licensed under
the GPLv3 with a FLOSS exception. Cloud Drive Launcher only checks
whether it is installed and links to the official download page.

- **WTelegramClient** (Telegram MTProto client library) — MIT License,
  https://github.com/wiz0u/WTelegramClient
