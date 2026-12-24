# Test results

Last updated 24 December 2026.

## Proven

- 498 automated tests pass. They cover interrupted, cancelled and full-drive backups, damage detection, history clean-up, restoring, undo, app matching and the window's behaviour.
- A real Documents folder (6,345 files, about 7 GB) was backed up, restored to another folder and compared: every file was identical.
- A real Ansys folder (341,301 files, 85.4 GB) was backed up, restored to another folder and compared: every file was identical and none was skipped. The backup took 9.5 minutes and used 26.9 GB, a second backup with nothing changed took a few seconds, and the restore took 40 minutes. All of this was on one internal drive; a USB drive will be slower. This checked the files only, not whether Ansys starts from the copy.
- A real Documents folder (7,396 files, 8 GB) was backed up to an encrypted folder, saved as an encrypted `.rewind` file in 8 parts, restored from that file and compared: every file was identical. The first save made a 7 GB file in 30 seconds. Each later save with a small change added about 0.6 MB.
- Tests cut a `.rewind` save short in 40 random ways, damage it in 400 places, and remove its parts. The last finished save always opened, and damage was always noticed.
- The background app starts once, closes when asked, and its box appears just above the taskbar without taking the keyboard.
- Scanning a real user profile of about 265,000 files took 6 seconds.
- Registry settings were read from a real profile, restored to a throwaway key and compared: every value matched.
- Three rounds of independent code review found 32 problems. All have been changed, nearly all with a new test. The last two rounds of fixes have not been reviewed again.
- As administrator on a real PC: a file locked by another program was backed up through a Windows shadow copy, the protected settings folder was accepted, and Windows accepted the daily task (it was removed again).

## Not proven yet

- A full restore onto a fresh Windows, including reinstalling apps and signing in again.
- Rewind being started by Windows at sign-in, and an automatic backup made that way.
- A `.rewind` file on a real FAT32 or USB drive. Its parts were only tested on the internal drive.
- Whether a large app such as Ansys starts after being copied back to a fresh Windows.
- Backing up to a real USB drive or network folder.
- Taskbar pins and theme colours after a restore.

Until these are checked, keep a second copy of anything important.
