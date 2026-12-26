# Rewind

A Time Machine-style backup app for Windows. It keeps dated copies of your apps, settings and files on an external drive, and brings them back after a fresh Windows install.

![Rewind's home page: drive space, the last backup, twelve weeks of activity, and the apps in the chosen backup](docs/images/timeline.png)

The picture shows made-up demo data.

## What it does

- **Backs up** your files, app settings, Windows preferences and the list of installed apps to a USB drive or network folder. Only changes are stored after the first backup.
- **Backs up by itself** every hour, 6 hours, 12 hours, day or week, or at your own interval. Rewind starts with Windows, waits near the clock, and shows a small box before each backup so you can put it off for an hour. If you don't answer within a minute, the backup starts.
- **Saves everything as one `.rewind` file** when you want a copy to move or keep elsewhere. Save to the same file again and only the changes are added, with the history kept. Double-click it to restore. On FAT32 drives it is split into parts of 4 GB; keep them together.
- **Can encrypt** backup folders and `.rewind` files with a password (AES-256). You also get a recovery key. If you lose both, nobody can open the backup.
- **Keeps history:** every backup for a day, one a day for 30 days, then one a week. The oldest go first when the drive fills up.
- **Restores** a single file, one app or everything. Apps are reinstalled with winget, then their settings are put back.
- **Copies whole apps** that can't be reinstalled automatically, with the system settings they need. Rewind picks suitable ones by itself, including apps you install later, and you can leave any out. A copy may not work for every app, so keep its installer.
- **Can undo** a restore. Whatever it replaces is saved first.
- **Opens without the Windows administrator prompt.** Windows asks when you restore, undo, save settings or save a `.rewind` file, and for a backup only when Rewind isn't running near the clock. Those buttons have a small shield. With encrypted backups it also asks when Rewind opens.

## What it doesn't do

- It doesn't back up Windows itself or drivers.
- Backups are **not encrypted unless you turn it on**. An existing unencrypted backup can't be converted; start a new one in another folder.
- Encryption hides contents and file names. The dates of a backup folder, the PC's name, and the number and sizes of files can still be seen.
- `.rewind` files are left out of backups, because they already hold copies of the same files.
- Logins that Windows ties to the old installation don't come back, and neither do passwords saved only in Chrome. You will need to sign in to many apps again.
- **Older versions of Rewind can't open backups made by this one** (storage format 3). This version still opens older backups.
- Some apps can't be reinstalled automatically. Rewind lists them for you.

## Status

Early version. See [test results](docs/test-results.md) for what has and hasn't been proven. Keep a second copy of important files until you have tried a restore yourself.

## Build

Needs Windows 11 and the .NET 10 SDK.

```powershell
dotnet publish src/Rewind.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

Run `publish\Rewind.exe`. It and the five DLLs beside it belong together, so always move all six files. They are never unpacked to a temporary folder, because Rewind's backups run as administrator. To try the window with made-up data, add `--demo`. Run the tests with `bash scripts/test.sh`.
