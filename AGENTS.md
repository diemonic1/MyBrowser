# Rules for agents (MyBrowser)

## Language: English only

- **All code, comments, names, tests, scripts, project files, docs, log lines and exception texts are written in English only.** The user speaks Russian, and you answer
  in Russian, but nothing of that goes into the files.
- **Russian, like any other language except English, may appear only in the translation files** (`src/Locales/<code>.json`).
- Any text a person sees, **error messages included**, goes through the localization system: `L.T("key")`, the text itself in the translation file. An exception or a log line
  stays in English; if an error has to be shown, show a localized text and write the English one to the log.
- **Every new or changed text is translated at once into all languages the app supports**: the key goes into every `src/Locales/<code>.json` (now `ru`, `en`, `tr`), with the number forms of each language.
  Deleted a key: delete it in every file. Then `python tools/locales.py` must show every language complete and without errors.
- The only exceptions are data, not text: words people type (service search, keyboard layouts), words in saved files and in the sync protocol, test samples that are about
  non-English text, the user's own terms in the vocabulary. Each such string in the code is in the list with its reason in `tests/UnitTests/LocaleFilesTests.cs`; do not add a log line or an error there.

## After any change: release and launch at once

When the user has asked for changes and they are done, **immediately** build a release into the `publish` folder and launch **exactly that build**: the user tests on their own real data. In one command:

```powershell
powershell -ExecutionPolicy Bypass -File release.ps1
```

The `release.ps1` script:

1. Closes the running program the regular way (`publish\MyBrowser.exe --exit`) and waits until the browser engine has finished writing its data.
2. Bumps the last number of `<Version>` in `src/MyBrowser.csproj` and builds a release into `src\obj\publish-new`; if the build succeeds, replaces `publish\MyBrowser.exe` and `publish\app` with it (`publish` holds only these, the layout is in `src/Layout.targets`).
3. Launches `publish\MyBrowser.exe` through `explorer.exe`.

If the script reported an error (the program did not close, the build failed, the program did not start), tell the user instead of working around it.
After changes in `Core` everything rebuilds by itself (the project references the core). If the old WPF version (`Legacy`) is running, the script closes it too: both versions have the same exe name and the same mutex/event names.

**Documentation: `docs/ARCHITECTURE.md`.** The user clears the agent's context between sessions, therefore:

- at the start of a new session, if the task concerns how the program is built, read `docs/ARCHITECTURE.md`;
- if experiments revealed something non-obvious, or you added a notable part or file, add it there and commit it together with the change;
- write so that a new session can continue without the conversation history.

## Copying to the work folder: only with permission

The user's work folder of the program is `S:\Programs\14_Browsers\MyBrowser`. `release.ps1` does not touch it: it launches the version for checking from `publish`.

1. When the user has checked the new version and said everything is fine, **ask whether it may be copied to the work folder**, naming the version number.
   "Everything works" is not yet permission to copy: an answer to exactly this question is needed, anew for each version.
2. Once they agree, copy `MyBrowser.exe` and the `app` folder from `publish`, replacing the old ones:

```powershell
Copy-Item publish\MyBrowser.exe, publish\app -Destination S:\Programs\14_Browsers\MyBrowser -Recurse -Force -ErrorAction Stop
```

3. Everything else in the work folder (`MyBrowser.lnk`, `desktop.ini`, `folder.ico`) belongs to the user: do not delete or change it.
4. Verify that the version of `MyBrowser.exe` in the work folder matches `publish`, and tell the user. If the files are in use (the program is running from the work
   folder), do not close it forcibly; say so instead.

## Commit and push regularly

Save changes to git constantly, do not let them pile up: after every finished change (it builds, `release.ps1` passed),
commit to the current branch and `git push` to `origin`. The commit message is in Russian, briefly about what changed for
the user (as in the repository history). Every such commit
must also include the built `publish/MyBrowser.exe` (it is in git, `git add publish/MyBrowser.exe`): commit after `release.ps1`,
so that the exe is from the same version. Do not commit `bin/`, `obj/`, the rest of `publish/` (the `app` folder) and files with secrets.
If the push failed (no access, conflict), tell the user instead of forcing your way (do not use `--force`).

## What never to do

- **Do not launch the program directly** from your own shell (`./MyBrowser.exe`, `Start-Process MyBrowser.exe`, `dotnet run`). Claude Desktop runs in a Windows sandbox (MSIX): a process launched directly from it sees not the real `%APPDATA%\MyBrowser` and `%LOCALAPPDATA%\MyBrowser` but their copy in `%LOCALAPPDATA%\Packages\Claude_*\LocalCache\...`. Then the user's settings "reset", apps and account sign-ins disappear, and changes are not saved. Launching through `explorer.exe` (as in `release.ps1`) hands the launch to the Windows shell, and the program works on real data.
- **Do not close the program forcibly** (`taskkill /F`, `Stop-Process`). The browser engine keeps part of the site data in memory and writes it to disk only on a normal exit: after a forced close the user gets signed out of accounts. Close only through `--exit` or ask the user to press "Exit" in the tray.
- **Do not drive the interface with the cursor and screenshots**: the user does the live checking. In the reply, list what to check.
- **Do not carry over the WPF version's anti-flicker hacks** (a page snapshot on the `PageView` backing, `TabParking`, separate windows instead of popups over the page, `ShadowWindow`, `ResizeGrips`). In WinUI 3 the page is an ordinary element, and this must work without them. If something flickers and you feel like bolting on a snapshot, a backing or a separate window, stop and discuss: the wrong approach was chosen.

## Where the user data lives

- `%APPDATA%\MyBrowser` (`Store.Dir`): settings `config.json` (+ backup `config.json.bak`), icons, error log `errors.log`, profiles `profiles\<id>`.
- `%LOCALAPPDATA%\MyBrowser` (`Store.WebDataDir`): the WebView2 browser profile: sign-ins, cookies, site data.
- A backup taken at the time of the move from WPF: `MyBrowser.backup-wpf` next to each of these folders (made once at the first launch: `NextStore.cs`, marker `winui3-backup.txt`).

Keep everything new that concerns the user only there: then it gets into export/import by itself (`DataTransfer`).

If you need to read these files, first make sure there are no sandbox copies in `%LOCALAPPDATA%\Packages\Claude_*\LocalCache\Roaming\MyBrowser` and `...\Local\MyBrowser`: otherwise you will see the copy instead of the real files. Old copies are set aside as `MyBrowser.sandbox-copy`.

## Terms

The vocabulary (app, sidebar, edge panel, app popup, separate window) is in `CLAUDE.md` and at the start of `src/Core/Models.cs`.
