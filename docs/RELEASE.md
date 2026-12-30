# Releases and self-update

The program updates itself from the GitHub releases of `diemonic1/MyBrowser`. The Android version does the same from its own repository; the two are released and updated independently.

## Publishing
Only at the user's direct request. An ordinary change ends with `release.ps1`, commit and push.

1. `release.ps1`, commit, push (`AGENTS.md`). The build being published is the one in `publish`: exactly what was checked.
2. In PowerShell 7: `./publish-release.ps1 -Notes "First change", "Second change"` (or `-NotesFile notes.md`). `-DryRun` checks everything and publishes nothing.

The notes are optional; they are shown in the update window as plain text: write for the user, about what changed for them since the last published release. **The notes are always in English**, whatever language the user speaks. The script needs the GitHub sign-in of `git push` (or a token in `GH_TOKEN`).
It refuses if something is not committed or pushed, if the code changed after the build, if the version is not newer than the last release, or if the repository is private.

What a release looks like (the program relies on it, `src/Core/AppUpdates.cs`):
- tag `windows-v2.0.196`, name "MyBrowser for Windows 2.0.196". Releases with other tags are ignored;
- file `MyBrowser_windows_v2.0.196.zip`, inside it `MyBrowser/MyBrowser.exe` and `MyBrowser/app/`. The checksum is given by GitHub, the program compares it.

A bad release: delete it on GitHub, and it is no longer offered. Those who have updated get only a newer version: the program does not go back.

## How the program updates
- `Updater.cs`: a check soon after the start, if "Check for updates at startup" is on (`AppConfig.CheckUpdates`, per device), and by the button in the settings. A failed check at the start is silent.
- The repository must be public: the request goes without signing in, a private one answers 404.
- After "Update" the archive is unpacked into the hidden folder `.mybrowser-update` next to the exe. The new exe is started with `--apply-update <exe>`, the old program exits the regular way,
  the new one replaces `MyBrowser.exe` and `app` and starts the result. On an error the old files are put back and the program starts with a message. Leftovers are deleted at the next start.
- Data (`%APPDATA%`, `%LOCALAPPDATA%`) is not touched. The program must lie in a folder it may write to.
- Versions before 2.0.197 cannot update themselves: that one is installed by hand.

## If the program is renamed
The name people see can change freely, and so can the release title and the file name. What must stay, or installed copies stop updating or lose data:
- the tag prefix `windows-v`;
- the repository address. After a rename GitHub redirects the old one, as long as nobody creates a repository with the old name; put the new address in `AppUpdates.cs` and `publish-release.ps1`;
- the layout of the archive: an exe and next to it `app/<the same name>.dll`. An installed exe keeps the name it has;
- the data folder `MyBrowser` in AppData, the mutex name in `Program.cs`, `AppIdentity.AppId` and the strings of the sync protocol (`MyBrowser.Sync|1|…` takes part in the encryption key).
