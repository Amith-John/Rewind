# Test results

Last updated 24 December 2026.

## Proven

- 364 automated tests pass. They cover interrupted, cancelled and full-drive backups, damage detection, history clean-up, restoring, undo, app matching and the window's behaviour.
- A real Documents folder (6,345 files, about 7 GB) was backed up, restored to another folder and compared: every file was identical.
- Scanning a real user profile of about 265,000 files took 6 seconds.
- Registry settings were read from a real profile, restored to a throwaway key and compared: every value matched.
- An independent code review found 12 problems. All have been changed, nearly all with a new test. The fixes themselves have not had a second review.

## Not proven yet

- A full restore onto a fresh Windows, including reinstalling apps and signing in again.
- Anything that needs administrator rights: Windows shadow copies, the daily scheduled task and the protected settings folder.
- Backing up to a real USB drive or network folder.
- Taskbar pins and theme colours after a restore.

Until these are checked, keep a second copy of anything important.
