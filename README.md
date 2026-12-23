# Rewind

A Time Machine-style backup app for Windows. It keeps dated copies of your apps, settings and files on an external drive, and brings them back after a fresh Windows install.

![Rewind showing a stack of dated backups, with a ruler of dates down the right side](docs/images/timeline.png)

The picture shows made-up demo data.

## What it does

- **Backs up** your files, app settings, Windows preferences and the list of installed apps to a USB drive or network folder. Only changes are stored after the first backup.
- **Keeps history:** every backup for 30 days, then one a week. The oldest go first when the drive fills up.
- **Restores** a single file, one app or everything. Apps are reinstalled with winget, then their settings are put back.
- **Can undo** a restore. Whatever it replaces is saved first.

## What it doesn't do

- It doesn't back up Windows itself or drivers.
- Backups are **not encrypted**. Anyone with the drive can read them.
- Logins that Windows ties to the old installation don't come back, and neither do passwords saved only in Chrome. You will need to sign in to many apps again.
- Some apps can't be reinstalled automatically. Rewind lists them for you.

## Status

Early version. See [test results](docs/test-results.md) for what has and hasn't been proven. Keep a second copy of important files until you have tried a restore yourself.

## Build

Needs Windows 11 and the .NET 10 SDK.

```powershell
dotnet publish src/Rewind.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

Run `publish\Rewind.exe`. To try the window with made-up data, add `--demo`. Run the tests with `bash scripts/test.sh`.
