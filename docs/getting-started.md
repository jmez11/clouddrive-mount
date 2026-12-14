---
layout: page
title: Getting started
---

## Requirements

Use Windows 10 or 11 on x64. The app includes the .NET runtime. Mounting drives requires WinFsp, a filesystem driver. Windows may ask for administrator approval to install the driver.

## Install from GitHub

1. Download `CloudDriveMount-win-x64.zip` from [GitHub Releases](https://github.com/jmez11/clouddrive-mount/releases).
2. Extract it anywhere you like.
3. Run `CloudDriveMount.exe`. If the driver is missing, select **Install Bundled WinFsp Driver**.

## Install with WinGet

The [WinGet submission](https://github.com/microsoft/winget-pkgs/pull/505940) is pending. If WinGet reports no matching package, use the GitHub ZIP above.

Once published, the following command installs the portable app and requests `WinFsp.WinFsp` as a dependency.

```powershell
winget install --id OceansideVR.CloudDriveMount --exact --source winget
```

Open a new terminal and run `CloudDriveMount`. To upgrade, choose **Quit & Unmount All** first, then run the following command.

```powershell
winget upgrade --id OceansideVR.CloudDriveMount --exact --source winget
```

The app lives in the system tray. Open it from the tray icon to manage your drives.

## Add your first drive

1. In the app, add a drive and pick a drive letter (for example `W:`).
2. Pick a protocol — SFTP, FTP, WebDAV, Google Drive, or Cloudflare R2 — and fill in the server details. See [Providers](providers.html) for what each one needs.
3. Click **Connect**. The drive appears in Windows Explorer like any other drive.

## Reconnect at startup

Drives reconnect automatically when Windows starts, unless you turn **Reconnect at start** off for a drive. You can also connect or disconnect all drives at once from the tray menu.

## Portable mode

To keep the app's settings next to the executable instead of in `%ProgramData%`, place a `drives.json` file next to `CloudDriveMount.exe`. The app uses it directly when it finds it there. (The file cache always lives in your Windows temp folder — see [Troubleshooting](troubleshooting.html).)

## Uninstall

Choose **Quit & Unmount All**. For a ZIP installation, back up any portable `drives.json` before deleting the extracted folder. For a WinGet installation, run the following command.

```powershell
winget uninstall --id OceansideVR.CloudDriveMount --exact
```

Other applications may still need WinFsp. Leave it installed if you use it elsewhere. To remove saved settings and cached files, you can also delete the following items.

- `%ProgramData%\CloudDriveMount\drives.json` (your drive configuration)
- `%TEMP%\CloudDriveMountCache` (cached files)
