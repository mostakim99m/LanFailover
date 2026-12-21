# LAN Failover

Automatic LAN-to-backup internet failover for Windows — switches to a USB modem, cellular or Wi-Fi link when the LAN loses internet, and back when it recovers.

<p align="center"><img src="docs/screenshot.png" alt="LAN Failover" width="600"></p>

## Features

- Checks real internet through the LAN every few seconds (TCP 443 or ICMP, bound to the LAN adapter).
- Switches by changing IPv4 interface metrics — no adapter is ever disabled.
- Fails back to the LAN automatically after it has been healthy for a while.
- Flushes DNS and resets old connections after a switch, so open sites move to the new path.
- Automatic, Force LAN and Force Backup modes; pause from the tray.
- Dashboard with latency graph, log, tray notifications and light/dark theme.

## Download

Get the latest version from **[Releases](https://github.com/mostakim99m/LanFailover/releases/latest)**:

| File | Description |
|---|---|
| `LanFailover-Setup-x.y.z.exe` | Installer |
| `LanFailover-Portable-x.y.z.zip` | Portable — unzip to a permanent folder and run `LanFailover.exe` |

Requires Windows 10 or 11 and administrator rights (needed to change interface metrics).

> Windows SmartScreen may warn on first run because the app is not code-signed: choose **More info › Run anyway**.

## Getting started

1. Start LAN Failover and accept the administrator prompt.
2. Open **Settings**, choose the LAN adapter and the backup adapter, then **Save & Apply**.
3. Tick **Start with Windows** to start it at sign-in without a UAC prompt.

Settings and the log are kept in `%AppData%\LanFailover`.

## Building

Run **Actions › Build Windows › Run workflow** (version from the `VERSION` file). To build locally, run `build.bat` — it uses the C# compiler built into Windows.

You can also upload a `.zip` of the updated source to the repo root (**Add file › Upload files**): it is unpacked into the repo, built and released automatically. Bump the version first.

---

Developed by **Mostakim Alam**
