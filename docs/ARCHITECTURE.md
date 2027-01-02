# How MyBrowser is built (WinUI 3)

The program is WinUI 3 (Windows App SDK 1.8, .NET 9, no MSIX) + WebView2. The port from WPF was finished in December 2026 (version 2.0.47),
the `winui3` branch is merged into `main`. The old WPF version lives in `Legacy/` only for comparison ("how it used to be") and is not part of the build.
The port journal, the recovery plan and the line-by-line comparison with the old version have been removed from `docs/`; they are in git history
(the last commit that has them is "Этап 20: …", files `docs/WINUI3_PLAN.md`, `WINUI3_PROGRESS.md`, `RESTORE_PLAN.md`, `WPF_PARITY.md`).
Also there are the plan and journal of the large work on incognito, fast opening and other profiles' tabs (December 2026, completed in full):
`git show e9e026a:docs/incognito/PROGRESS.md` (measurements, probes, decisions by stage), with `PLAN.md` and `CHECK.md` next to it. "Stage N" in items 60–80 means its stages.

The glossary of terms is in `CLAUDE.md` and at the start of `src/Core/Models.cs`. The agent's working rules are in `AGENTS.md`.

## Main rules

### WPF crutches are not carried over

Everything in the WPF version that hid flicker and worked around "the page is a separate window" is not needed here: a WebView2 page is an ordinary element in the XAML tree.

| Crutch in WPF | What replaces it |
|---|---|
| A snapshot of the page on a backdrop (`PageView`: `FreezeAsync` / `UnfreezeLater`) | Nothing: the ordinary WinUI `WebView2` |
| A hidden window beyond the screen edge for background tabs (`TabParking`) | A background tab's page lives in the tree, hidden |
| Separate borderless windows instead of panels over the page (history, suggestions, link address) | Ordinary elements over the page inside the window |
| Shadow window (`ShadowWindow`), handle windows (`ResizeGrips`) | Composition shadow (`PanelShadow`), handles inside the window |

If something flickers and you are tempted to bolt on a snapshot, a backdrop or a separate window, stop and discuss: the wrong approach has been chosen.

### A lively and fast interface

- Every action gets a visible reaction (hover, press, opening, dragging).
- Animations are fast: hover 60–100 ms, appearance 120–180 ms, disappearance 80–120 ms, nothing longer than 250 ms; curve "quick start, soft end".
  The exception is the background wave of the address bar (`FocusWave`, at the user's request): it is not a reaction and nothing waits for it.
- Animations go through composition (`Motion.cs`) so they do not stutter when the UI thread is busy; do not block the UI thread (files, network, icons are asynchronous).
- An animation can be interrupted and reversed from where it currently is.

### Question windows: our own only

A site's permission request is not a dialog but a card in the corner of the page (`SitePermissionCard`): it must not get in the way of the page.
No `MessageBox` and no system question dialogs: `DialogHost` (`Info`, `Choose`, `Custom`) styled like the program, stacked, above the window where the question was asked.

## Build and data

- `src/MyBrowser.csproj` references the core `src/Core/MyBrowser.Core.csproj`. Build only with `-r win-x64` (otherwise `WMC9999` because of Win2D);
  release and launch: `release.ps1` (rules in `AGENTS.md`).
- Data: `Store.Dir` (`%APPDATA%\MyBrowser`: `config.json`, profiles `profiles\<id>`, `errors.log`) and `Store.WebDataDir`
  (`%LOCALAPPDATA%\MyBrowser`: the WebView2 engine). Store everything new only there, so that it gets into export/import (`DataTransfer`); caches go into `DataTransfer.SkipDirs`.
- `src/Core/OpenTrace.cs` is a log of opening steps `Store.Dir\open-trace.log`: startup, profile switch, first show of windows from the tray and frame changes with the reason, 60 s from the beginning.
  `Begin` starts the record, `Step` is a step, `Once` only the first such step. Only step names and numbers may be written there: no names, addresses, titles or dates.
  It is not part of export. The file's own timestamp is always 01.01.2000: a real one would reveal when a password-protected profile was opened. The detailed frame records are temporary
  (remove once the user says the opening and the window frame are fine).
- `NextStore.cs` makes a one-time backup of the WPF version's data on first launch (`MyBrowser.backup-wpf`, marker `winui3-backup.txt`).

### Layout of the program files (`src/Layout.targets`)

`publish` contains only `MyBrowser.exe` and the `app` folder with everything else (about 100 files instead of 350). There is no second launcher exe: one process,
the exe path is unchanged (`Environment.ProcessPath` is the root) and `AppContext.BaseDirectory` is the `app` folder, so `Assets` are looked up from it.

- **exe → dll.** The .NET exe stub has room for the path to the main dll; after publishing, `app\MyBrowser.dll` is written there (task `LayoutPatchExe`).
- **Windows App SDK libraries.** Windows looks for them next to the exe, so in the manifest each has `loadFrom="%MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY%…"`
  (`LayoutRedirectManifest`). The SDK itself sets the variable before `Main`; it does the same for single-file builds. The manifest must list **all** its dlls, not only those with WinRT classes.
- **Window markup** outside the exe folder is found only under the name `resources.pri` (not `MyBrowser.pri`), otherwise WinUI crashes on startup with `0xc000027b`.
- **Left out of the build:** `.winmd`, languages other than `en-us` and `ru-RU` (`LayoutLanguages`), neural networks, widgets, installers (`LayoutUnused`; managed parts via `ExcludeAssets="all"` in the csproj).
  Files listed in `MyBrowser.deps.json` cannot be removed this way: .NET will refuse to start the program. When Windows App SDK is updated, update the versions of the three excluded packages in the csproj
  and check that the program starts. If something excluded is needed (e.g. DWriteCore), remove it from `LayoutUnused`.
- `release.ps1` builds into `src\obj\publish-new` and replaces `publish\app` and the exe only after a successful build, so old files do not pile up.

## Core (`Core`, namespace `MyBrowser`)

No WPF, WinUI or WebView2. `Models.cs` (glossary, settings, `Store`, `SaveQueue`, `UrlUtil`, `BadgeParser`), `Profiles.cs`, `ProfileFiles.cs`,
`ProfileVault.cs`, `WorkFolder.cs` (work folder of a password-protected profile), `UnpackProgress.cs` (progress of unpacking it), `ProfileRecovery.cs`, `Bookmarks.cs`, `BrowsingHistory.cs`, `DataTransfer.cs`, `Sync/` (sync, section below),
`Catalog.cs`, `KeyboardLayout.cs`, `OpenTrace.cs`, `Extensions/` (extension library and package). `Platform.cs` holds what depends on the interface:
`Journal` (errors.log), `Images`, `UiTimer`. Pictures in models are of type `object`.

## Error reports (BugSnag)

`src/Core/ErrorReports.cs` does the sending, `src/Core/ErrorReportsKey.cs` is the project key (send-only, nothing can be read with it),
`ErrorConsent.cs` is the question on first launch and the switch (Settings → General).

- **Consent** is `AppConfig.ErrorReports`: `null` means not asked yet (asks once the window is on screen; Esc means ask again at the next launch), a refusal
  is confirmed by a second question. Not synced. Without consent nothing is collected; on refusal the queue is deleted.
- **What is sent:** errors nobody expected (`UnhandledException`, background threads, forgotten tasks), startup failure, engine crash
  (`EngineDied`). Not all of `Journal.Log`: it has many notes, and the plan limits the number of events. No more than 20 per launch, identical ones once,
  cancellation and network errors never. For a new important spot, put `ErrorReports.Report(ex)` next to `Journal.Log(ex)`.
- **Hard crashes** (`ucrtbase`, `coreclr`, WinUI) are not caught by .NET. At the next launch they are taken from the Windows log (Application Error, 1000):
  library, code and offset → `NativeCrash c0000409`. Code `e0434352` is skipped: it is a .NET exception, already reported.
- **Privacy.** `Clean` strips addresses, paths, everything in quotes, emails, IPs, site, user and computer names from the text. While a password-protected profile is open
  (`Paused`), nothing is sent, including a crash at that time (marker `private.txt`). When adding a field to the report, check it against the text of `ErrorConsent.What`.
- **Why not the `Bugsnag` package:** it adds the computer name by itself and decides by itself what to send. The request to `https://notify.bugsnag.com` is simple (payload version 5).
- **Queue**: `Store.WebDataDir\ErrorReports`, a file is deleted after the server replies; not part of export.
- **Android** (will be in Kotlin) sends to the same project with its own SDK: same key and `appType = "android"`; Windows uses `app.type = windows`, filter by that.

## Ordinary tests (`run-tests.ps1`, `tests/UnitTests/`)

`powershell -ExecutionPolicy Bypass -File run-tests.ps1` runs logic without network or windows; `run-tests.ps1 Bookmark` runs only classes containing that word.
Exit code: 0 passed, 1 some failed, 3 did not build, did not start or hung (limit 2 minutes per test). xUnit, so they also show in Visual Studio's "Tests".

- **User data is not touched:** `TestData` sets `Store.TestRoot` (internal) when the assembly loads, so both data folders go to a temporary one;
  `SafetyTests` checks this. Do not write tests with real paths or with `ProfileVault.UnsealFolder` (EFS would create a certificate for the user); without EFS use `UnpackInto` and `WorkFolder.Open(protect:)`.
- Classes run one after another (`xunit.runner.json`): they share one storage per process. Test names are English phrases joined with `_`, and the report shows them.
- `SyncVectorsTests`: `docs/sync-vectors.json`, shared with Android: a failure means the protocol changed, both programs have to be fixed.
- `SyncDevicesTests` runs the real `SyncEngine` on several devices with an in-memory cloud; `S3ClientTests` uses a fake server.
- `Core` and the linked `SiteSuggest.cs`, `ServiceList.cs` are tested. Everything depending on WinUI and WebView2 is **not tested**:
  windows, tabs, menus, `SyncHub`, page scripts.

## Checking external services (`check-services.ps1`, `tests/Services/`)

`powershell -ExecutionPolicy Bypass -File check-services.ps1` checks with real requests all services the program depends on, and
prints what broke, why, what the user will lack and where it is in the code. It does not touch the program or user data.

- `tests/Services/Checks.cs` is the list of checks (**a new dependency on a service: add it here**), `Reason.cs` puts reasons into words, `Program.cs` does the output.
- The program's own code is tested: `Core` and the linked `OpenMeteo.cs`, `SiteSuggest.cs`, `ServiceList.cs` (so they must not depend
  on WinUI or a profile; icons that need a profile are in `SiteSuggest.Icons.cs`). Tablo addresses are taken from `tablo.js`.
- `Fetch…` methods throw an exception, while the wrappers for the interface swallow it: otherwise the cause of a failure cannot be learned.
- Not checked: pasting a picture into Yandex and the "Install" button in the store (needs the engine), report acceptance and the BugSnag key (a report is deliberately not sent).
- 2026-12-25: `notify.bugsnag.com` drops TLS from the developer's computer although `www.bugsnag.com` opens; looks like blocking in the network.
- For Android there is the same kind of `check-services.ps1` in its folder.

## Screenshots (`tools/screenshots`, `src/Demo`, `screenshots/`)

`tools\screenshots\make-screenshots.bat` (or `shoot.ps1 [-Out folder] [-NoBuild]`) replaces `screenshots/SK1.png`–`SK6.png`: the start page, Telegram opened from the sidebar, the edge panel over the
desktop, Telegram opened from the edge panel, the notifications with Liquid Glass (and the capsule with the device name, `DemoDevice`), the profile menu with tabs of other profiles and incognito in one window. The interface is English, everything shown is invented. About 40 s with the build; do not click meanwhile.

- The configuration `Demo` of `src/MyBrowser.csproj` builds a separate `MyBrowserDemo.exe` into `src/obj/publish-demo` with the constant `DEMO`. `src/Demo` and the `#if DEMO` lines are not in the other builds.
  Its mutex, events, pipe and `AppId` have their own names, so it runs beside the real program.
- `DemoMode.Prepare` points `Store.TestRoot` at a temporary folder and writes invented settings, apps and bookmarks there; `DemoPages` answers every request of every page, nothing goes to the network, and
  fixes the time and the weather; `DemoShots` goes through the screens and saves the pictures. No cursor or keys are used.
- Each window of the program is captured by itself (Windows.Graphics.Capture) and they are laid over each other in the order of the screen, so other open programs never get into a picture. The desktop under
  the edge panel is a page of ours (`src/Demo/pages/desktop.html`).
- SK1 waits until the frame has taken its color from the start page (`DemoFrameReady`), that takes up to 12 s. The sites are blurred on purpose (`article.html`): they are only a background.
- A WebView2 page is drawn only inside a window that is on screen: `CapturePreviewAsync` of a page whose parent is a hidden window never ends.
- For Android there is the same kind of script in its repository, over adb.

## Program files

### Folders

The repository root holds only the scripts, the agents' rules and folders. The program is `src/`; its own root has the project, `Layout.targets`, `app.manifest`, `Program.cs`, `App.xaml` and `MainWindow.xaml`
with their code. The `.xaml` files stay there: their resource paths in the build depend on the folder. Folders do not affect namespaces: everything except `Core` is `MyBrowser.Next`.

| Folder in `src/` | What is there |
|---|---|
| `MainWindow` | Parts of the browser window (`MainWindow.*.cs`), the history panel, the opening progress bar, the picture for tinting the frame |
| `Tabs` | Tab strip, dragged tab, tab preview, look of special tabs, emoji reactions |
| `Pages` | Browser engine and pages: engines, the page element, page menu, translation, zoom, scrolling, dragging, windows opened by a page, site data |
| `StartPage` | Tablo with weather, popular services for suggestions |
| `Apps` | Apps and their panels: app list, tiles, edge panel, app popup and separate window |
| `Dialogs` | The program's own question windows (`DialogHost`), the error report consent |
| `Settings` | The "Settings" tab |
| `Extensions` | Chrome extensions: environment, list, manager, pages and windows |
| `Downloads` | Download manager and its panel |
| `Notifications` | Site notifications: queue, windows, bell, page script, screen sharing detection |
| `Profiles` | Whose data it is: the open profile, other profiles, passwords, incognito, page owner, sync between devices |
| `Icons` | Icons of sites and pictures from files |
| `System` | Windows integration: system functions, tray, launch arguments, default browser, media panel, sound, self-update |
| `Look` | Shared look: buttons, menus, animations, tooltips, shadow |
| `Demo` | The screenshots build: invented data and pages, the shooting (section "Screenshots") |
| `Core` | The core without an interface, a project of its own (section above) |
| `Assets`, `Locales` | Pictures, sounds and page scripts; interface texts |

`tests/UnitTests` has ordinary tests, `tests/Services` the check of external services. Elsewhere in this document files are named without a folder: names in the program are unique, the folder is in the table below.

### Files

| File | What it does |
|---|---|
| `src/Program.cs` | Own `Main`: single instance (mutex `Local\MyBrowser.SingleInstance`, shared with the old version), `--exit` switch (event), XAML startup |
| `src/Downloads/Downloads.cs` | Download manager (`DownloadRecord`, `DownloadList` is one owner's list, `Downloads`): hooking `DownloadStarting`, speed once a second, saving to the profile's `downloads.json` |
| `src/MainWindow/LoadBar.cs` | Progress bar of profile and incognito opening under the caption (item 73), steps in `src/Core/OpenProgress.cs` |
| `src/Core/DownloadWatch.cs` | What a download the engine fell silent about looks like by its file (item 83) |
| `src/Downloads/DownloadsPanel.cs` | Downloads list card on a layer over the page; `FileIcons` are file type icons from Windows |
| `src/MainWindow/MainWindow.Downloads.cs` | Button with a counter on the navigation bar, "Downloading/Downloaded" message, `WireDownloads`, "Download again" via a background tab |
| `src/Notifications/Notifier.cs` | Notification queue (stack of up to 4), history of 10, sound via winmm (`src/Assets/notify.wav`), "Do not disturb", quiet mode during screen sharing |
| `src/Notifications/ToastWindow.cs` | Window of one notification (no focus, on top of everything); the gear opens the "Do not disturb" menu (`Look.Menu`, a popup window; items and value shared with settings, `SetDnd`): while the menu is open the notification does not go away; the window is not active, so a click outside is caught by polling the mouse button (`OnOutsideTick`, `Native.BelongsTo`) and removes the notification at once |
| `src/Notifications/NotifyPanel.cs` | Bell card: "Do not disturb" status, buttons, history |
| `src/System/TrayIcon.cs` | Tray icon on Shell_NotifyIcon and an invisible window (no WinForms); the menu is the system `TrackPopupMenu`; the red dot is drawn in pixels |
| `src/Notifications/NotifyScripts.cs`, `src/Notifications/ScreenShare.cs` | Script replacing the Notification API for apps (copy of the WPF version); detection of screen sharing |
| `src/Notifications/NotifyPermission.cs`, `src/Pages/SiteSignIn.cs`, `src/Dialogs/DialogHost.SignIn.cs`, `src/Pages/SitePermission.cs`, `src/Pages/SitePermissionCard.cs` | Our questions instead of the engine's: may a site send notifications, use the location, microphone, camera…, name and password by HTTP (item 85) |
| `src/MainWindow/MainWindow.Notifications.cs` | Bell, "Do not disturb", handling notifications of apps and tabs, counter-based notification, closing to tray |
| `src/App.xaml(.cs)` | Palette of the WPF version, tooltip style; startup (copying data → `Session` → window → panel → profile), `SwitchProfileAsync`, `ExitApp` |
| `src/System/NextStore.cs` | One-time backup of the WPF version's data on the first launch of the new one (`MyBrowser.backup-wpf`) |
| `src/Profiles/Session.cs` | The open `config.json` and profile; saving at most once per half second (`SaveSoon`), asks the window for tabs |
| `src/MainWindow/MainWindow.Session.cs` | Window placement, tab restoration (a page loads on first opening, `PendingUrl`), closed tabs, tab menu, profile menu |
| `src/Icons/TabIcons.cs` | Site icons of tabs in the profile's files (`tab-icons/`) |
| `src/Profiles/ProfileBadge.cs`, `src/Look/ColorText.cs` | Profile avatar; colors from settings and the letter color |
| `src/Profiles/OtherProfiles.cs`, `src/MainWindow/MainWindow.OtherProfiles.cs`, `src/Core/OtherProfileTabs.cs` | Another profile's tabs in the window of the open one (item 72) |
| `src/MainWindow/MainWindow.ProfileWindow.cs`, `src/Core/ProfileWindows.cs` | Other profile's window and its handover when that profile is made the main one (item 77) |
| `src/Profiles/IncognitoSession.cs`, `src/MainWindow/MainWindow.Incognito.cs`, `src/Core/IncognitoFolders.cs` | Incognito window and session (item 69) |
| `src/Profiles/IncognitoMask.cs`, `src/Assets/licenses` | Incognito icon (a smiling mask, chosen by the user): `Line`, `ForTab` (gray, behind the site icon), `Badge` (white on a circle); colors are there too. Tuning stand: `development materials/incognito-color.html`. Licenses of third-party material included in the program |
| `src/Tabs/TabOwnerFrame.cs`, `src/Settings/SpecialTabSample.cs`, `src/Core/SpecialTab.cs` | Look of a special tab (incognito, another profile), its sizes and the preview in settings, item 67 |
| `src/Apps/Site.cs` | `Site` is an app on top of `SiteConfig`: icon, letter, page, counter from the title `(N)` |
| `src/Pages/EngineHost.cs` | `EngineHosts` is the registry of engines by folder; `EngineHost` is one engine (environment, process, connecting pages, shutdown, crash; WebView2 profile **`main`**); `Engine` is the engine of the open profile (item 66) |
| `src/Profiles/TabContext.cs`, `src/Core/PageStore.cs` | Page owner: which engine opens it and where history, icons, downloads and site sound are written (item 66) |
| `src/System/Native.cs` | `MakeOverlay` (borderless "popup" window + layered + DWM without border/shadow), `SetClickThrough`, `Cloak`, monitors, cursor, fullscreen window, `MouseWatcher` (mouse hook on its own thread) |
| `src/Apps/NotchShape.cs` | The "notch" outline (like `NotchGeometry`) with a single structure for path animation; polyline for hit testing |
| `src/Apps/EdgePanelWindow.cs` | Edge panel: a window the size of the open panel + room for the shadow; composition animates the outline (`PathKeyFrameAnimation`); shadow, light, icons as in `EdgePanel.xaml` |
| `src/Apps/EdgeController.cs` | When the panel slides out/hides (like the old `EdgeController`), popup layouts and placement, a click outside hides the popup. A popup opens from an "anchor" `PopupAnchor` (edge panel or the window's sidebar: `SidebarAnchor`, `OpenFromSidebar`); the placement is remembered separately for each |
| `src/Apps/AppTile.cs` | App icon (highlight, press, "loaded", "open", counter), shared by the edge panel and the sidebar; `TileLook.ForSidebar` |
| `src/MainWindow.xaml(.cs)` | Browser window: own title bar (`SetBorderAndTitleBar(true,false)`; the caption is `InputNonClientPointerSource` regions, `UpdateCaption`), window buttons, address bar (TextBox without WinUI styling), start page (not a tab), a page for each tab, link address, sidebar, hotkeys |
| `src/Tabs/TabStrip.cs` | Tab strip on a canvas: width as in the old one (44–220), appearing/closing/shifting/dragging are composition animations. Tab height is the `TabHeight` setting (26–41, default 28). Paddings are constant: `TabTop` (5) at the top, the same at the bottom is provided by the address bar (field 32 in a row of 42). Title bar height (`RowHeight`) = tab + 5, and the title bar buttons are fitted to it (`MainWindow.SizeTitleButtons`) |
| `src/Core/Localization/`, `src/Locales/` | Interface texts by language, language selection, dates and numbers: `docs/LOCALIZATION.md`, item 75 |
| `src/Tabs/EmojiPicker.cs`, `src/Core/Emoji/` | Emoji reactions on tabs (`UiSettings.TabReactions`): a row in the tab menu and a window with all emoji. The list and search words are `src/Locales/emoji/<language>.txt`, recently chosen ones are `AppConfig.RecentEmoji`. An emoji is stored in `TabState.Reaction` only inside `ProfileData.Windows`; it is not written into the shared tab list (`CollectAllTabs`, which goes into sync). It hangs from the tab onto the address bar, so in `Root` the title bar comes after the address bar |
| `src/Apps/Apps.cs`, `src/Icons/IconFetch.cs` | The profile's app list (`Apps.All`, shared by both panels), add/remove/behind "⋯", the `Changed` event rebuilds the panels; looking for the icon at the site itself (WinRT decoder, PNG up to 128 px) |
| `src/Icons/BookmarkIconFetch.cs` | Background loading of missing bookmark icons: after the profile opens and after bookmark edits, 4 sites at a time. Only the site root is requested, not the bookmark address (a GET to the address was firing the user's webhooks); local networks are skipped, both by address and by DNS reply. Failures go to the profile's `bookmark-icon-misses.json`, retried after 3 days |
| `src/Apps/AppMenu.cs`, `src/Apps/MoreTile.cs`, `src/Apps/ExtraFlyout.cs` | App menu (right button); the "⋯" button; the card of extra apps is its own window on top of everything (the edge panel's window is small), opened and closed by `EdgeController.FlyoutTick` |
| `src/Apps/FileDropHint.cs`, `src/MainWindow/MainWindow.Apps.cs`, `src/Dialogs/DialogHost.AddSite.cs` | The "Open in …" hint (a click-through window at the cursor); sidebar: rebuild, "⋯", file drag targets, "Add app"; the "Add site" window with the catalog |
| `src/Extensions/ExtensionRuntime.cs`, `src/Extensions/ExtensionBookmarks.cs`, `src/System/UiThread.cs` | Extension environment of the profile (moved from WPF almost unchanged: hidden bridge page, requests from shim.js, chrome.tabs/bookmarks/downloads/notifications); `UiThread.Post` goes to the UI thread from the background |
| `src/Extensions/ExtensionsHub.cs`, `src/Extensions/ExtensionMenus.cs` | List, on/off, pinned, install/update/remove, icons; chrome.contextMenus items for the icon menu and the page menu |
| `src/Extensions/ExtensionsPanel.cs`, `src/Extensions/ExtensionPages.cs`, `src/Dialogs/DialogHost.Extensions.cs` | Manager (both views) as a layer over the page; an extension's popup/side panel as a layer; the "About extension" card, the import window and the install-from-list window |
| `src/MainWindow/MainWindow.Extensions.cs` | Buttons by the address bar, pinned ones (dragging, badges), the profile's extension engine, the `ExtensionBridge` bridge window, `IExtensionUi` |
| `src/Extensions/ProfileExtensions.cs`, `src/Core/Extensions/SyncedExtensions.cs` | Extensions of one profile: on/off, hidden, pinned, its environment; the open profile's is `ExtensionsHub.Open`, another profile's is `OtherProfile.Extensions` (item 77) |
| `src/Extensions/SessionExtensions.cs`, `src/Core/IncognitoExtensions.cs`, `src/Profiles/IncognitoCheck.cs`, `src/Core/ZoneMark.cs` | Extensions of an incognito session: its own bridge and `ExtensionRuntime`, a copy of data; which ones may work; a checkbox with an explanation; the mark on a downloaded file without addresses |
| `src/MainWindow/MainWindow.WebStore.cs`, `src/Core/Extensions/Bridge/webstore.js`, `src/Core/Extensions/PermissionText.cs` | Native "Install" button in the Chrome Web Store: replacing `chrome.webstorePrivate`, a question listing permissions, installation (item 26) |
| `src/Core/Extensions/ExtensionListFile.cs` | List of extensions in a text file: "name \| version | enabled | Web Store address or folder". A hand-typed one is read too: only the address or id is required. Network folders are not accepted. Extension data and settings are not part of the file. Saved straight into the downloads folder: WinRT `FileSavePicker` crashed here for the user with `InvalidCastException` in `PickSaveFileAsync`, a separate probe (WinUI window) did not reproduce it, cause not found |
| `src/Pages/VideoWindow.cs`, `src/Assets/video-window.js` | Video from a page in a separate window: a button over the video, a placeholder in its place, a window with controls (item 57) |
| `src/Pages/PageWindow.cs`, `src/MainWindow/MainWindow.PageWindows.cs` | A window opened by a site (Google sign-in, a call's "picture in picture"): a title bar with the site, size from the site; what to open as a window and what as a tab (`TryOpenPageWindow`), and what gets connected to the window's page. See item 43 |
| `src/Apps/SiteWindow.cs` | Separate window of an app (the "Separate window" layout, like WPF's `AppWindow`): own title bar 34 with a caption region, placement and size in `Site.Window`, `ShowOn(monitor)` (cloak until the first frame, placement recalculated for another monitor), the page is an ordinary element in `Host`. Right click on the title bar and Alt+Space show our own menu (`ShowCaptionMenu`, `CaptionMenuHook`) instead of the system one; it contains auto-refresh (item shared with tabs, `MainWindow.AutoReloadMenuItem`), the countdown is next to the name, cut out of the caption region in `UpdateCaption`; lives while the window is open. `Site.MoveTo(Panel)` moves the page between popup and window |
| `src/Apps/AppPopupWindow.cs` | App popup (like `ServicePopup`): title bar, buttons, layout menu, shadow, resize handles; the pages of all open apps live in the window |
| `src/Apps/PopupGuests.cs` | Other programs' windows that opened over the popup (ShareX screenshot editor): the popup goes under them, clicks on them do not close it (item 29) |
| `src/Pages/SpellSuggestions.cs` | Correction options for a word from Windows spell checking for the page menu (item 28) |
| `src/Look/Look.cs` | Icon buttons and menus styled like the WPF version; `HandGrid` is the hand cursor; `BareTextBox` is a field without WinUI styling |
| `src/MainWindow/MainWindow.Suggest.cs`, `src/Core/SearchSuggest.cs` (request) | Address bar suggestions (bookmarks + search engine) as an ordinary element over the page, search buttons in the bar (they unfold like those of the tablo, `ShowSearchButtons`; they lie over the bar, the text gives way by its margin, so the centred title does not jump) |
| `src/StartPage/TabloPage.cs`, `src/Assets/tablo` | Built-in start page: serves its files from memory, keeps its settings in the profile, bookmarks for its search (item 44) |
| `src/System/AppLinks.cs` | Links to computer applications (`tg:`, `mailto:`, `videoplayer:`): launch without a tab or a question over the page, "site – link kind" permissions (`UiSettings.AppLinks`); the permission list is its own settings section |
| `src/StartPage/OpenMeteo.cs` | Weather and city search for the tablo (Open-Meteo.com, no key, non-commercial use) |
| `src/StartPage/SiteSuggest.cs`, `src/StartPage/SiteSuggest.Icons.cs` | Popular services ("вк" → vk.ru) for the address bar and tablo search: links to site home pages from Google (`client=chrome`) and Yandex (`suggest-browser`) suggestions. The method is unofficial: if it stops answering, those rows just disappear. Icons come from `favicon.yandex.net`, the site itself is not requested |
| `src/StartPage/ServiceList.cs` | A small own list for `SiteSuggest`: only services that search engines give no link to or give someone else's (Google Drive, Yandex Mail, Steam). Ranks above what search engines found. A new service is one line: name, address, how people type it |
| `src/Pages/FileDrop.cs` | Files dragged over a page: the page receives them through DevTools, not through the engine (item 54) |
| `src/Pages/WheelGlide.cs` | Smooth wheel scrolling: a notch is replaced with small wheel steps on every frame (item 55) |
| `src/Pages/ZoomPopup.cs`, `src/Pages/PageView.Zoom.cs`, `src/Pages/ControllerCatch.cs` | Zoom badge at the top right over the page: percentage, slider, reset (item 59) |
| `src/Pages/ImageDrag.cs` | A picture from a page is dragged into another program as a file: script in the page → picture from the engine → Windows drag and drop (item 53) |
| `src/MainWindow/MainWindow.ImageSearch.cs`, `src/Core/ImageSearch.cs` (addresses and form) | Search by picture: pasting on the start page (script in the page → message), picture menu items, Google Lens/Yandex |
| `src/Pages/PageMenu.cs`, `src/Pages/PageShare.cs`, `src/Pages/QrHighlight.cs`, `src/Core/QrReader.cs` | Right-click menu on a page (drawn by the program), looking for QR codes on the visible part of the page, a frame around the code; the Windows "Share" window |
| `src/Pages/PageMedia.cs`, `src/Pages/PageMediaMenu.cs`, `src/Downloads/MediaDownloads.cs`, `src/Core/Media/` | "Download audio and video" in the page menu: finding whole files and online radio, the rows, downloading through a hidden page (item 87) |
| `src/MainWindow/MainWindow.History.cs`, `src/MainWindow/HistoryPanel.cs` | History button and panel over the page (search, calendar, trash, clearing), loading in portions. Fast deletion: WinUI reports the cursor over a row only when the mouse moves, so after a deletion `KeepUnderCursor` itself puts the next row in the place of the deleted one (scroll plus temporary empty space below, `_tail`) and shows its trash can (`SetHot`) |
| `src/Dialogs/DialogHost.History.cs` | "Clear history" dialog: period and number of records; the last choice is `AppConfig.ClearHistoryPeriod`, not synced |
| `src/Look/Glass.cs` | Glass popups ("Liquid Glass" in Appearance, off by default): fill and blur of cards, menus and see-through windows (item 82) |
| `src/Pages/PageGlass.cs` | Blur of a web page under a card: panes in the page's own composition tree (item 82) |
| `src/Look/PanelShadow.cs` | Shadow of panels inside the window, done the same way as for the edge panel (sprite with a mask) |
| `src/Icons/TabIcons.cs` (`Icons`) | Site icons in the profile's files (`tab-icons/<host>.png`); `Icons` is the cache for lists (suggestions, history) |
| `src/MainWindow/MainWindow.Bookmarks.cs` | Bookmarks bar (buttons are not recreated, the overflow goes into "»"), the star (for a saved page: a menu "add once more / remove", removing takes all bookmarks with this address; editing is Ctrl+D), menu, editing/adding, dragging an address from outside, auto-import on schedule, import/export (WinRT file windows `FileOpenPicker`/`FileSavePicker` via `InitializeWithWindow`) |
| `src/MainWindow/MainWindow.BookmarkPanels.cs` | Folder windows are cards on the `_folderLayer` layer over the page (not separate windows); dragging bookmarks by pointer with capture, a copy on `_dragLayer`; `BuildTopLayers` (the copy layer and `DialogHost`) |
| `src/Profiles/SyncHub.cs`, `src/MainWindow/MainWindow.SyncStatus.cs`, `src/MainWindow/MainWindow.DeviceTabs.cs`, `src/Settings/SettingsPage.Sync.cs` | Sync between devices: rhythm and access to program data (`SyncHost`), the icon with a window on the sidebar, tabs of other devices, settings section |
| `src/Pages/EngineWindows.cs` | Guard against windows the engine opens by itself (`about:blank` on the taskbar): hides empty ones, logs the culprit (item 33) |
| `src/Apps/LoadGuard.cs` | Guard of app page loading: reloads a hung or empty page (item 24) |
| `src/Pages/ErrorPage.cs`, `src/Assets/error-page.js` | Own error page instead of the Microsoft Edge page (item 56) |
| `src/Settings/SettingsPage.Features.cs` | The "Browser features" section: launch commands with a copy button, gestures and hidden menus, described only. **A new feature that is hard to notice in the interface: add it there** (`settings.features.*`: name, `_text` what it is, optional `_how` how to use it) |
| `src/Dialogs/DialogHost.cs` | Own question windows (dimming + card): `Info`, `Choose`, `Bookmark`, `Custom`, instead of MessageBox |
| `src/Look/Hint.cs` | Own tooltips: a separate click-through window |
| `src/Look/Motion.cs` | Fast composition animations (hover, press, appearance) |
| `src/System/EcoMode.cs`, `src/Core/TabSleep.cs`, `src/MainWindow/MainWindow.Sleep.cs` | Power saving mode: on or off, the leaf, sleep and unloading of tabs (item 88) |
| `src/Look/FocusWave.cs` | A barely visible light wave along the address bar while the cursor is in it; stands still when the window is not in front or "Animation effects" is off in Windows |
| `src/MainWindow/MainWindow.Screenshot.cs`, `src/Core/PageShot.cs`, `src/Dialogs/DialogHost.Screenshot.cs` | Screenshot of the whole page without scrolling: page menu item, capture of the whole page and stitching, window with the shot (item 58) |
| `src/MainWindow/MainWindow.SidePanel.cs`, `src/Pages/SidePanel.cs`, `src/Core/SidePanelLayout.cs` | The panel on the right (Google Lens or an extension's): its place, width, the room it takes from the page (item 86) |
| `src/Pages/LensPanel.cs`, `src/Pages/AreaPicker.cs`, `src/Core/AreaShot.cs` | "Ask Google Lens": selecting an area, its shot, Lens in the panel on the right (item 86) |
| `src/MainWindow/MainWindow.Translate.cs`, `src/Pages/PageTranslation.cs` | Page translation: the "pill" button between the address bar and extensions; state and translation work of one tab (`BrowserTab.Translation`) |
| `src/Core/Translation/` | `PageLanguage` is the text language via Windows (elscore.dll, no network); `GoogleTranslator` (`IPageTranslator`) is Google without a key; `page-translate.js` is the page script (embedded resource) |

Added later (by name): `src/MainWindow/MainWindow.Windows.cs` (several browser windows, tearing off a tab), `src/System/LaunchOptions.cs` (launch arguments; for the user see `docs/LAUNCH.md`),
`src/Profiles/BackgroundProfiles.cs` (profiles' notifications while another is open), `src/Dialogs/DialogHost.BookmarkIcon.cs` (choosing a bookmark icon), `src/Icons/DomainIcon.cs` (fallback site icon),
`src/Pages/ScriptDialogs.cs` (page dialogs), `src/Profiles/ProfilePasswords.cs` / `src/Core/ProfileSealing.cs` (profile password and encryption), `src/System/DpiGuard.cs` (windows when a monitor's scale changes),
`src/Pages/LinkStatus.cs` (address of the link under the cursor), `src/Settings/SettingsPage*.cs` (the "Settings" tab; "Site data" shows only already saved icons, `SiteIcons`: asking the sites would contact trackers), `src/System/CaptionMenuHook.cs` (title bar menu).

**Window layout from the launch command** (`--window N address…`, `MainWindow.OpenLayout`). The first window of the layout with addresses
becomes the main one (`LaunchOptions.MainWindow`), empty ones stay empty. When launched with arguments previous tabs are not restored
(`LaunchOptions.RestoresSession`), their addresses go into the Ctrl+Shift+T list.
`--on-monitor N address…` is the same layout with `LaunchWindow.Existing`: tabs go into the window already on the monitor (`WindowOn`, minimized ones
count too), a new one opens only if there is none; the main window moves only when all windows are in the tray.

**Windows between launches.** `ProfileData.Windows` (`WindowState`): placement, tabs in order, the open tab; the first is the main one. `MainWindow.CollectWindows`
collects them at every `Session.Save`; `RestoreSession` (main) and `RestoreWindows` (the others) bring them back, after startup, a profile
switch and an engine crash. `ProfileData.Tabs` is the same tabs as one list: for sync and data of earlier versions (if `Windows` is empty, everything goes to the main one).
- The main window is placed before the profile opens, so what it needs is in the common `config.json`: `MainWindow`, `SeveralWindows` (there were several
  windows, so the "Where to open the browser window" setting does not apply), `MainWindowAway` (the main one was closed with the cross, others remain).
- Launch into the tray: additional windows also wait in the tray (`_inTray`, `_maximizeOnShow`) and are shown together with the main one.
- "--open link" from Windows and "New window" from the taskbar do not count as user arguments: windows come back.
- Profile switch: the window is the main one and shared by all profiles, so `CloseSecondaries(monitor)` moves it to the monitor of the window from which
  the profile was chosen (`SwitchMonitor`). If the profile being opened had several windows and one of them lands on that monitor, the main one
  returns to its saved place (`ReturnToPlace`), otherwise two windows would end up on one monitor.
- Tinting the frame (`ShowFramePicture`, design in item 62): `Motion.SetOpacity` breaks off a running fade-in, and its "done" still arrives. So the handler
  checks the show number (`_frameShow`): before, two pictures in a row faster than 280 ms hid each other and the frame stayed untinted.
- Windows must be saved before they are closed: `Session.Close()` always comes before `CloseSecondaries` / `ShutdownAll`.

All color choices in settings are one function, `SettingsPage.ColorRow`: preset colors, a "custom color" cell (rainbow, and when the color is not among
the presets, the color itself in an accent frame) and a #RRGGBB field. The cell opens `ShowPalette`, a WinUI `ColorPicker` in its own small window (dark theme
is set on the content, `RequestedTheme = Dark`); the color is applied while dragging, no more often than every 60 ms, "Cancel" restores the previous one.
Opacity on the palette appears only if the preset colors of the row include #AARRGGBB. Add a new color choice through `ColorRow`.

## Sync between devices

**Cloud data format, encryption and merge rules: `docs/SYNC.md`** (other clients, including Android, are written from it), test
examples: `docs/sync-vectors.json`. When the protocol changes, change them too. Here: how it is built into the Windows program.

Through the user's S3 storage (verified on Cloud.ru: `https://s3.cloud.ru`, region `ru-central-1`, path-style; the access key there is `<tenant ID>:<Key ID>`,
other S3 services have no tenant ID). The former bookmark sync via an extension has been removed.

- **Core in `src/Core/Sync`**: `S3Client` (`IObjectStore`, SigV4 signing without libraries), `SyncCrypto` (AES-256-GCM, key from the sync password),
  `SyncState` (records, `Diff`, `Merge`), `SyncProfile` (profile data ↔ records), `SyncEngine` (a pass), `SyncSettings` (connection; secrets under DPAPI).
- **Each device writes only to `<folder>/devices/<id>`** and keeps a full copy there; others' folders it only reads. Files: `manifest` (versions, written last),
  `c` is common, `p-/h-/t-/b-<profile>` are data, history, tabs, picture index, `k-*` are immutable picture batches, `x-*` is extension data.
- Everything is split into records "key → value, time, device"; the later one wins. **Only a tombstone deletes**, files disappearing from the cloud
  delete nothing here. Tombstones live 180 days: a device silent longer may bring deleted things back.
- `L`/`P` in a record is local: how the local value differs from the shared one and whether it waits to be applied. Order: apply → save data → write state
  (`sync-p.json`, `sync-h.json` in the profile's files, `sync\common.json` in `Store.Dir`).
- First sync with a filled cloud: the cloud wins, identical apps and bookmarks take the cloud Ids (`AdoptIds`), otherwise they would double.
- If 20 or more and at least half of bookmarks and apps vanished at once, the user is asked, nothing is sent until answered. A profile deleted on another device is also a question.
- **Extensions**: from the store only Id, name and icon (installed anew), unpacked ones also as an archive. They arrive turned off; on/off is not synced. Extension data
  is carried over once at first installation (LevelDB is not merged).
- **A password-protected profile** is synced only while open; its files are additionally encrypted with the profile key. Before closing, encrypting and deleting a profile,
  `SyncHub.PauseAsync()` is mandatory, otherwise the pass would add a file to an already sealed folder.
- **Former files of a profile that was given a password** (here it has not been entered yet or the profile is closed) are encrypted with the profile key by `SyncEngine.SealOwnAsync`, without opening the profile, in the same pass. Which files are known
  to be encrypted is `Sealed` in `published.json`; what is not there is downloaded once and checked. Rules: `docs/SYNC.md`, 5.1; tests: `SealOwnSyncTests`.
- Settings that stay a device's own are `SyncHost.OwnSettings`. A new `UiSettings` setting syncs by itself; if it depends on the computer, add it there.
- Cloud.ru: after account roles change, the same requests randomly get 403 AccessDenied for some time (the rights do not reach all servers at once;
  one connection check passes while dozens of writes do not). `S3Client` retries such a refusal up to 6 times. Details of a refusal (file, size, reply) are in `errors.log`.
- Rhythm: 5 s after an edit, a check once a minute, the folder list once every 15 minutes; after an error less often, up to 10 minutes. History and tabs (`Outgoing.Quiet`) go out 5 minutes
  after a change and not piggybacked on others; immediately when the sync window is opened (`Call`) here or on another device, the last window is hidden to tray (`Leave`), or the program is exiting (`FinishAsync`:
  windows are already hidden, we wait up to 6 s). Windows shutdown is not intercepted.
- **Call** (`SyncHub.Call`, `SyncEngine.Call`, the `Call` field in `manifest`): when the window is opened, other devices send tabs and history too at their next check. While the window is open (no longer than two minutes),
  passes run every 5 s; the window is then not redrawn as a whole, only "Last checked" changes (`SyncShown`), otherwise the journal would jump.
- **Color**: white means `_dirty` (an edit of bookmarks, apps, settings…) or a pass is running; history and tabs do not change it. Whether a save is not only because of tabs is seen from
  `SyncHost.Stamp()`; others' changes are applied inside `SyncHub.Applying`, otherwise they would look like a local edit.
- **Tabs of other devices** (`MainWindow.DeviceTabs.cs`): a capsule in the title bar on the right (first in `_windowButtons`, left of the buttons and the profile avatar) and a `DeviceTabStrip` over the dimmed own strip. A tab's id is `BrowserTab.Id`, stored in
  `TabState`. Closing there is a request in the profile's `sync-q.json` (`src/Core/Sync/TabRequests.cs`) → file `q-<profile>`; when we are asked, `MainWindow.CloseAsked`.
- **Journal**: `SyncEngine.Report` → `SyncJournal` (`sync\journal.json`, 50 entries, counts only).
- **Removing another device** (`SyncHub.RemoveDeviceAsync`, the "Devices" list in settings): deletes its folder in the cloud, only by hand (`docs/SYNC.md`, 9). A removed device that is alive finds its files missing (`SyncEngine.ForgetLost`) and sends them again.
- **Statistics**: `src/Core/Sync/RequestStats.cs` (`sync\requests.json`): storage requests per month, every attempt (`S3Client`, `onRequest`), from zero on the 1st. Devices' numbers travel
  inside `manifest` (`Requests`), nothing is sent for their sake alone; so others' numbers are as of their last upload.

## What probes showed (do not step on it again)

Probes were done in a separate project in a temporary folder (a WinUI window over a red window, pixel color from the screen); write it again if needed, it takes 5 minutes.

1. **Transparent window:** `TransparentTintBackdrop` (WinUIEx) gives a transparent background. WinUI settings
   (`OverlappedPresenter.SetBorderAndTitleBar`, `IsResizable`…) leave the window a resize frame, which Windows draws
   as a **white strip** along the edge. The only cure is removing the window styles (`WS_POPUP` instead of caption/thickframe/sysmenu) +
   `SWP_FRAMECHANGED`, **after** the presenter settings (`Native.MakeOverlay`).
2. **Click-through margins under the shadow:** `WS_EX_LAYERED` + `SetLayeredWindowAttributes(255, LWA_ALPHA)` + a toggled
   `WS_EX_TRANSPARENT` (by cursor position from the mouse hook). Transparency, shadow and WebView2 in such a window render correctly.
3. **Shadow is not a `LayerVisual` with `DropShadow`!** On partial redraw (only the rectangle around a hover
   animation) the content of such a layer in that rectangle disappears entirely (a hole/light squares). The working way is
   a `SpriteVisual` with a `DropShadow` whose `Mask` is a brush from a `CompositionVisualSurface` of the shape; the shape itself is a separate
   visual on top.
4. **Light under the cursor** is a `ShapeVisual` fill of the same shape (radial gradient), not a sprite with a geometric clip
   (the clip did not work, light fell on the shadow).
5. **The standard WinUI tooltip** (`ToolTipService`) in such windows is sometimes an empty white plate that swallows clicks.
   We use our own (`Hint`).
6. Rounding a WebView2 page is the container's ordinary `CornerRadius` (a geometric composition clip also works).
7. The account sign-ins of the old version are in the engine profile `main` (`EBWebView\WV2Profile_main`): you need
   `CoreWebView2ControllerOptions.ProfileName = "main"`.
8. `WindowFromPoint` returns child windows; take `GetAncestor(GA_ROOT)`.
9. **Dragging the window by the title bar**: not with our own `DragMove` from `PointerPressed` (WinUI had already taken the press, and Windows
   entered the "window follows the mouse until the next click" mode), but with caption regions
   `InputNonClientPointerSource.SetRegionRects(Caption, …)`: then Windows does dragging, snapping, double click and the window
   menu. A `Passthrough` region **does not work** in a window without a title bar (buttons inside a caption region
   remained caption), so the caption is set only as the gaps between tabs and buttons and
   recalculated at every tab relayout. Check without a mouse: `WM_NCHITTEST` to the child window
   `InputNonClientPointerSource` (2 is caption, 1 is clickable).
10. A `dotnet build` without `-r win-x64` fails with `WMC9999` (because of Win2D under AnyCPU); build with `-r win-x64`, like `release.ps1`.

12. Check tab saving without a mouse: `--exit`, write `Tabs` into the profile's `profile.json`, launch
    via `explorer.exe`, `--exit` again: the tabs and the number of the open one must be preserved, the open one must have a real title.

13. **The WinUI projection of `CoreWebView2`** (Windows App SDK) is not WPF's .NET wrapper: async methods (`ExecuteScriptAsync`,
    `AddScriptToExecuteOnDocumentCreatedAsync`…) return `IAsyncOperation` (can be awaited with `await`, for task lists use `.AsTask()`),
    `CreateWebResourceRequest` takes an `IRandomAccessStream`, not a `Stream`. A lambda `(_, e) =>` declares a parameter `_`:
    inside it `_ = Task…` is an assignment to the parameter, not a discard.
14. **Key presses in a page** are not given by WinUI `WebView2`, but its caught controller (`ControllerCatch`) has `AcceleratorKeyPressed`: F1…F12, Esc and combinations with Ctrl or Alt arrive before the page,
    also from frames, PDF and `edge://` pages (`PageView.PlainKey`, used for F11 and Esc). The other shortcuts still go through the page script. Pasting a picture on the
    start page is caught by a script in the page (`paste`, `postMessage` → `WebMessageReceived`), not by a hotkey.
15. **Panels over the page and the title bar**: the window's caption regions (`InputNonClientPointerSource`, height 38) are handled by Windows
    before XAML, so buttons in a panel that crept onto the title bar would not be pressable. That is why history and suggestions start below the title bar
    (the address bar stays visible; in the WPF version the popup started 8 below the top of the window).

17. **Windows we place in pixels ourselves, and scale changes.** When a window moves to a monitor with a different scale, WinUI resizes the window itself on `WM_DPICHANGED`
    (by the ratio of the scales), and `XamlRoot.RasterizationScale` comes later. Hook such windows to `DpiGuard.Attach` (restore the computed rectangle), lay out constant-size
    content via `PixelFit`, not a `ScaleTransform` with a single "panel size".

18. **Resizing a visible WinUI window lags in content.** Windows applies the new window rectangle at once, WinUI redraws later: for several frames
    the previous content is visible, clipped by the new window. If the window's look changes completely (panel at another edge), prepare it under cloak and show it after
    two `CompositionTarget.Rendering` and `Compositor.RequestCommitAsync()` (`EdgePanelWindow.RelayoutHidden`). The root of such windows is a `Canvas`, not a `Grid`.

16. **Opacity only through `Motion`.** `Motion.Fade` changes composition opacity (`Visual.Opacity`), while markup `Opacity` (XAML) is a different value;
    they multiply. An element hidden with markup `Opacity = 0` stays invisible after `Motion.Fade(…, 1)` (that is how extension popups and button feedback vanished).
    Hide before an animation with `Motion.SetOpacity(e, 0)`.

19. **Background tabs load at once but stay silent until shown.** Middle button / Ctrl+click on a link, middle button on a bookmark or folder,
    a window the page opened without a click: `OpenTab(..., hold: true)`: the page is created hidden (`Visibility.Collapsed` →
    `document.visibilityState === 'hidden'`) and loads the address at once. Before navigation `HoldMediaScript` is added (in all frames):
    `play()` waits, autoplay is paused, an `AudioContext` is created suspended, `resume()` waits. Showing the tab
    (`visibilitychange`, plus `ReleaseHold` in `Activate` calls `__mbReleaseHold`) starts what was deferred, the script for new documents is removed.
    The tab's sound (`IsMuted`) is not touched, otherwise a crossed-out speaker would be drawn on a background tab. Tabs restored
    at startup are still lazy (`PendingUrl`): they load on first opening.

20. **Separate window: the page comes after the window loads; closing is not only `AppWindow.Closing`.** A WebView2 cannot be added to a just created, not yet shown
    `Window` (`0x800F1000`, "no installed components were found"): `SiteWindow.Adopt` moves the page after
    `ShowOn`, on the root's `Loaded`, and makes it visible itself (`Visibility`, `Motion.SetOpacity`): the page arrives collapsed (a new one from `EnsureView`,
    one from a popup after the popup closes); without this the window shows a dark screen. `Window.Close()` (our own cross in the title bar) **does not raise** `AppWindow.Closing`: then `EdgeController` did not learn of
    the closing: the tile stayed "open", the next press crashed on the closed window (`AppWindow` already null). The cross goes through
    `CloseByUser`, the fallback path is `Window.Closed`; a closed window (`IsClosed`) is replaced with a new one on opening.

21. **Page translation.** WebView2 has no built-in translation; the engine has a `Translator` API, but for en→ru it answers `unavailable` (checked on 157).
    We translate ourselves: the text goes to `translate.googleapis.com/translate_a/t?client=gtx&format=html` (POST, many `q` at once; unofficial, may be closed,
    then replace the `IPageTranslator` implementation). Rules:
    - the button is visible only if the page language differs from the system language (`PageLanguage.Own` is `CurrentUICulture`); no text goes anywhere before the press;
      we do not trust the `lang` attribute (often wrong), "votes" of the longest lines decide; Ukrainian/Belarusian are told by their own letters, Windows confuses them with Russian;
    - the same in the right-click menu on a tab's page (`AddTranslateItems`). Translation is always there: if the language is undetermined, `From` is empty and the translator detects it itself (`sl=auto`);
    - the script lives in `Page.createIsolatedWorld` (the site does not see it), the program pulls the phrases itself: `Runtime.evaluate` with `awaitPromise` waits for `next()`,
      `apply()` puts the answer in. On leaving the page the wait ends with an error; this is the normal end of the loop;
    - only the `nodeValue` of text nodes changes (React and site handlers do not break), a paragraph with links is one phrase with `<a i=N>` markers;
      Google reorders the markers; laying them back onto nodes is done by `GoogleTranslator.Decode`;
    - the visible part and nearby is translated (`IntersectionObserver`), page changes are caught by `MutationObserver`; frames (iframes) are not translated.
    - drop-down lists (`pick`): items (`option`, `label`s of items and groups) wait for the `<select>` itself to be shown: items of a closed list have no place on the page. An item without `value`
      sends its text to the site, so for the time of translation it gets a `value` with the original text (`pin`), "Original" removes it.
    Check without the program: Edge `--headless=new --remote-debugging-port=0` with its own profile and the same DevTools commands from node (the port is in the `DevToolsActivePort` file).

22. **The page menu is drawn by the program (`PageMenu`), QR codes.** No item can be added to the engine's open menu, so we handle `ContextMenuRequested`
    ourselves: items of the engine, ours and extensions' are collected into `e.MenuItems` as before, `PageMenu` moves them into a `MenuFlyout`,
    and the chosen one is given to the engine via `SelectedCommandId` (our own items included: their `CustomItemSelected` fires). If the menu could not
    be shown, `Handled` is not set and the engine draws the menu. New items should still be added to `e.MenuItems`.
    - The icon of our own item (profile avatar, extension icon) is the `badge` parameter of `PageMenu.Item`: stored by `CommandId`. Probe: each created item has its own
      number, submenu ones too. For an extension the icon stands on the top item or on the submenu with its name, not inside.
    - The "Translate page" and "Take scrolling screenshot" icons are white pictures `src/Assets/menu-*.png` (`PageMenu.Picture`), also through `badge`.
    - `PageMenu.TuckRare` changes the order in the finished `MenuFlyout`: the engine's "More tools" (probe: name `moreTools`, `share` inside) goes above "Inspect"
      (`inspectElement`), with "Save as" (`saveAs`) and "Print" (`print`) inside. We do not change `e.MenuItems`: the engine runs a command by number, the item's place does not matter.
    - Engine items come with the engine's own labels, they are not in `src/Locales`. `PageMenu.Fill` replaces two by name: `inspectElement` and `openLinkInNewWindow`
      (the engine says "in new window", but the program opens a tab).
    - "Share" (`share`) is not given to the engine: the user reported that its command does nothing here. `PageShare` opens the Windows "Share" window itself
      (`DataTransferManagerInterop` for the window the page is in) with the page's link and title.
    - QR codes are searched only on right click: a shot (`CapturePreviewAsync`, PNG) is taken at once, the menu does not wait for it; zxing-cpp
      (NuGet `ZXingCpp`) searches in two passes: as is and enlarged twice (small codes). In probes: Full HD about 0.2 s, 1440p 0.4 s,
      4K 0.9 s (without the shot). The text is read as UTF-8 if the bytes allow; links are not opened or checked by themselves.
    - The frame is a XAML element next to the page, not a script: it works over embedded players too.
    - A site with its own menu (YouTube player) sends no event: the browser menu there opens on the second right click.

23. **A path (`Path`) animation cannot be broken off.** `StopAnimation("Path")` on a `CompositionPathGeometry` freezes an intermediate outline, and a `Path`
    assigned right after is not applied (probe: 0–100 ms after the closing started the panel stayed on screen open by 100–2 %). That is how the edge panel got stuck
    without icons: a screenshot program covers the screen → `FullscreenOn` → `HideNow` in the middle of closing. An outline without animation is set only with a new
    geometry (`EdgePanelWindow.SetContour`). A new animation over a running one works fine.

24. **An empty dark screen in an app after the computer is turned on is a hung load (`LoadGuard`).** The program from autostart opens "load
    right away" apps while DNS/VPN is not working yet; the request hangs, `NavigationCompleted` never comes, `Site.LoadFailed` is not set, `RetryFailedApps` stays silent.
    A guard on every app page: loading longer than 15 s (then 30, 45, 60) with an empty page means reload; "loaded", open on screen and empty for
    8 s: up to 3 reloads. Each is written to `errors.log`. How to tell from a screenshot: background `#161616` means the page is not shown (`Visibility`, `Opacity`, item 20),
    `#121212` means shown but the document is empty (Chromium's dark background).

25. **A hidden edge panel remembers the old edge (`EdgePanelWindow.Stale`).** There are several panel windows (one per monitor plus a spare), their settings are shared: when
    moved by the handle, `UiSettings.EdgeSide` changes at once, but `MoveTo` rebuilds only visible panels. A hidden one (something fullscreen on the monitor, a screen
    shot) stayed built for the former edge and came out cut off: the outline new, but the drawing area (`ShapeVisual.Size`) and the icon row old, ~38 px of the shape visible
    without icons. `EnsurePanel` takes any free window, so the cut panel "moved" from monitor to monitor. Now `EnsurePanel` rebuilds
    a panel with the old layout before showing it. A sign for the future: the shape cut off exactly at "depth + shadow" from the window edge means the layout is for the wrong edge.

26. **Native Chrome Web Store button.** The store installs extensions through `chrome.webstorePrivate`. In WebView2 this API exists on the store page and the button
    is active, but pressing it installs nothing. Before the page loads, `webstore.js` replaces the installation methods and `chrome.management` (`chrome` properties
    are overwritable), the rest it takes from the engine. Call order (probe in a separate WebView2 program): `management.getAll` → `getExtensionStatus`
    (`installable` / `enabled` / `disabled`) → on press `beginInstallWithManifest3` (our question) → `completeInstall` (download and install) → again
    `getAll` and `getExtensionStatus`; "Remove from Chrome" is `management.uninstall`. Every request needs a reply, otherwise the button stays inactive.
    - The "switch to the Chrome browser" banner is shown by the store's server based on the `Sec-CH-UA` header ("Microsoft Edge WebView2"); replacing
      `navigator.userAgentData` and `getFullChromeVersion` does not affect it. The header is changed only for store pages (`AttachStore`).
    - If the button stops working, compare the methods with the open implementation for Electron: `samuelmaddock/electron-browser-shell`, `electron-chrome-web-store`.

27. **"Turn off all extensions"** (a switch in the manager header) is a separate layer: `ProfileData.ExtensionsPaused`, per profile, survives restart.
    `ExtensionProfileState.Enabled` does not change, so turning back on restores the same ones. `IsEnabled` means working now (for icons, menus, popups),
    `IsOn` means turned on by the user (for switches and list order).

28. **Spelling corrections in the page menu.** In `ContextMenuRequested` the engine gives up to three `spellcheck` items with an empty label and never fills them
    later (probe: waited more than a second); in our menu that was an empty space. The item name is `spellcheck`, not `spellCheck` as in the documentation.
    The options are taken from Windows (`ISpellChecker`, about 30 ms), the engine has already selected the word, replacement is `Input.insertText` (DevTools): it works both in the page
    and in an embedded frame of another origin. The engine checks only the languages in the WebView2 profile's `spellcheck.dictionaries` (for the user, `ru`).
    - The probe must be launched through `explorer.exe`: from the Claude sandbox Windows spell checking does not work, errors are not underlined.

29. **Other programs' windows over the popup (`PopupGuests`).** The popup is topmost, so a newly opened window (ShareX editor) ended up under it.
    When the popup opens, the windows on screen are remembered; if a new window of another program became active, the popup and the edge panel go right under it
    (`SetWindowPos` under an ordinary window removes topmost by itself), if anything else became active they return to the top. We do not set topmost
    on others' windows. A window that opened without activation is not raised. A click on windows of such a program does not close the popup, on others it does.

30. **An extension thinks the previous tab is open (Bitwarden: "No items to show" in the field although the popup has a login).** Bitwarden keeps the list for the field menu
    in its service worker's memory and recalculates it only on tab and window events, asking `tabs.query({active, windowId: CURRENT})`;
    the popup asks by itself on opening. `shim.js` memorizes the tab state for 50 ms (`stateMemo`): if any tab event came before the switch,
    on `tabActivated` the extension got the previous tab (probe: 14 of 28 switches, 0 after the fix). Now any event from MyBrowser
    resets the memorized state, and an event about an unknown tab asks for the state again.
    - Order on tab close is like Chrome: first `onRemoved` (at once, without asking for state), then `onActivated` (`_closingTab` in `CloseTab`).
      Otherwise Bitwarden asks `tabs.get` for the closed tab; judging by its code, one such error stops list updates until the service worker restarts.
    - A new tab gets its engine window number later than it opens, so `RegisterExtHostAsync` itself sends `TabActivated` for the open tab.

31. **The window number from `sender.tab` is the engine's number, not MyBrowser's.** The shim fixes tabs from `tabs.query`, but not `sender.tab` in messages and ports
    (it arrives synchronously, the state does not). On the padlock icon in a field Bitwarden calls `windows.get(sender.tab.windowId)`, got an error and did not
    open the unlock window. So all methods with a window number in `shim.js` translate it through `realWindow`.
    - The page of an extension's separate window (`ExtensionWindow`) is a tab of that window in `BuildState`: Bitwarden looks for it via `tabs.query({url})` so as
      not to open a second one and to close it after unlocking. The window placement is `left`/`top` from `windows.create`, clamped to the monitor.
    - The window takes focus itself (`ForceForeground` in `Start`), and its page after connecting to the engine (`ExtensionPage.Attached` → `FocusPage`).
      The program does not choose an input field inside the page: the extension is expected to do that itself.
32. **While a bookmark is being carried, the folder window it was taken from must not be removed from the tree.** The row itself holds the mouse capture (`AttachNodeInput`): remove it
    or hide the layer (`Collapsed`) and `PointerCaptureLost` arrives and the drag is cancelled. Opening another folder closes the previous one, so
    `ClosePanelsFrom` does not remove such a window but makes it invisible (`_parkedHost`, already removed from `_panels`), and `DropParked` removes it when the bookmark
    is dropped or the move is cancelled. If the bookmark was taken outside the program window, after the Windows drag ends: it starts from the same row.
33. **An `about:blank` window on the taskbar and gray pages after closing it.** The engine opens this window itself, bypassing the program. Probes (separate engine,
    version 157): a Chromium window of its own appears if `window.open` was called by a hidden (offscreen) extension page (`about:blank`), if a page has no
    `NewWindowRequested` handler (`about:blank`), on `identity.launchWebAuthFlow` and when an extension with `setUninstallURL` is removed (the farewell page address; traces of two such
    windows are in `WV2Profile_main\Sessions`). `browser.*` and `chrome.*` are the same objects, calls through `browser` do not bypass the shim.
    - On 23.12.2026, after closing such a window via the taskbar, the engine process crashed (`CHECK` in `msedge.dll`, dump in `EBWebView\Crashpad\reports`), all pages turned
      gray. In probes closing did not crash the engine; who opened the window that time is not established. So `EngineWindows` hides an empty window instead of closing it, and writes
      to `errors.log` "The engine opened a window itself…" with the list of pages and who opened them; look for the culprit by that entry.
    - While the engine has its own window (even hidden), it does not exit after pages close and holds the profile folder: `EngineHost.Release` on profile
      close and exit.
    - Engine crashed: `Engine.Died` (`BrowserProcessExited` with an open profile): `App.RecoverEngineAsync` opens the profile again, as on a profile switch
      (additional windows close, their tabs remain). More than three crashes in 5 minutes: a message instead of retries.
34. **Default browser** (`DefaultBrowser.cs`). The program only registers itself in the user's registry (`StartMenuInternet`, `RegisteredApplications`, its own
    ProgIds) by a button in "General" and opens `ms-settings:defaultapps?registeredAppUser=MyBrowser`: the choice itself (`UserChoice`) is signed with a hash, Windows does not let
    programs change it; do not forge the hash. At startup the registration is only updated if the exe moved.
    - Windows launches `MyBrowser.exe --open "%1"`: `LaunchOptions.Clean` takes one argument and drops the rest (a link with a quote cannot slip in `--exit`).
    - A link was opened from an MSIX program (Claude Desktop) while MyBrowser is not running: the process would inherit its sandbox (substituted AppData). `Native.InsidePackage` →
      `Program.RelaunchOutside`: Explorer launches the program, the link goes through the pipe. Links that arrived before the profile is ready wait in `_earlyLaunches`.
    - A file path in the address bar (`S:/…`, `C:\…`, `\\server\…`, in quotes) is `UrlUtil.FilePathUrl`: opened as `file://`, not sent to search engines for suggestions.
      From the tablo search the program also opens a path (message `file`), but only from a disk (`UrlUtil.DiskFileUrl`): we do not open a network address at a page's request.
    - `file:` tabs are remembered between launches but do not go to the cloud (other devices' tabs) or history.
    The icon of `.html` and `.htm` files is its own, `src/Assets/html.ico` (links and the program itself use `app.ico`); at startup `Refresh` rewrites the registration if its path in the registry differs.
35. **Hidden sidebar** (`UiSettings.ShowSidebarPanel`; `ShowSidebar` is only the apps on it). `MainWindow.PlaceSideButtons` moves the same buttons
    between the sidebar and the title bar (`_titleButtons` inside `_windowButtons`, so `UpdateCaption` accounts for them itself) and removes the page rounding. History, notifications
    and the sync window then open on the right (`AtRight`).
    `UiSettings.ShowQuickButtons` removes the sync, settings, notification and history buttons in both places; the profile menu (`ShowProfileMenu`) always has them,
    and the sync state is then shown by a ring around the profile icon (`_syncRing`). Sync turned off: no button, no item, no ring.
36. **Focus into a page of a disabled window crashes the program** (`ucrtbase.dll`, `c0000409`, offset `a527e`; nothing in `errors.log`). While a system
    dialog is open, Windows disables the owner window (`EnableWindow(false)`). If focus is moved to a WebView2 at that time, the engine's `MoveFocus` answers `E_INVALIDARG`,
    and WinUI does not catch that error. A probe reproduces the crash exactly; `GettingFocus` + `TryCancel` removes it (`PageView.OnGettingFocus`).
    Safe: the window is hidden; the window was disabled and activated when the page already had focus.
    - **On 24.12.2026 it crashed again** (2.0.112, two apps were opened in separate windows one after another), although the disabled window check already existed. A probe calling
      `MoveFocus` directly: `E_INVALIDARG` happens when the window holding the page's **engine window** (`Chrome_WidgetWin_0`, item 42) is disabled **or minimized**; hidden,
      inactive and another program's are safe, a destroyed one gives another error, which WinUI catches. So `PageHost.CanFocus` checks both the page's window and the window holding
      its engine window. Which case the user had, the dump does not show.
    - `GotFocus` comes later than `GettingFocus`: in that time the window may be disabled, and the transition can no longer be cancelled (probe: the old code crashes). `PageHost.Shelter` in our
      `GotFocus` (it runs before the WebView2 handler) temporarily moves the engine window into an internal one (`Native.HiddenOwner`) and returns it on the next queue step.
    - Which engine window belongs to whom is learned right at connection (`PageHost.Claim` in `EngineHost.AttachAsync`), not at first focus.
    - **A system dialog from a popup** ("Save as") is opened from the page's window or the open popup (`Downloads.PickPathAsync`, `Downloads.OpenPopup`): the popup is on top of
      everything, and a dialog from the browser window ended up under it. While the dialog is open, a click outside does not close the popup; the owner window must not be hidden (cloak), the dialog would vanish too.
    - Run focus probes one at a time and check that the window is in the foreground: an inactive XAML window does not pass focus to the engine, and the probe shows nothing.
    - **The mouse lags system-wide while the program is crashing.** Windows freezes the process and writes a dump (`%LOCALAPPDATA%\CrashDumps`, 50 seconds on 23.12.2026),
      and the process hosts a system mouse hook (`Native.MouseWatcher`, `WH_MOUSE_LL`): every movement waits for a reply from the frozen thread.
37. **Hide an element with focus and WinUI gives the focus to a neighbor**, for us that was the address bar: on tab switch the full address flashed in it,
    and the deferred `SelectAll` left a selection. So `MainWindow.Activate` moves focus to the invisible `_focusHolder` before swapping pages, and then to the new page.
    A page still connecting to the engine does not take focus; it waits there, `FocusAttachedPage` hands it over after connection.
    At window startup WinUI also gives focus to the first suitable element. So the address bar takes it only from a person (`GuardAddressFocus`):
    click, Tab, keyboard shortcut, "+". To put the cursor there from code, only via `TakeAddressFocus`; an ordinary `_address.Focus` will be rejected.
38. **The hand cursor (`ProtectedCursor`) does not work in popups with their own window** (`ShouldConstrainToRootBounds = false`): the arrow remains. Probe: in a window and in a popup
    inside a window the hand is there, in a separate one it is not; `SetCursor` from `PointerMoved` and intercepting `WM_SETCURSOR` do not help. So the profile menu opens inside
    the window (`Look.Menu(…, inside: true)`); other menus are still separate windows, with the arrow.
39. **A small picture made from a large one comes out ragged**: the video card scales down by several times without smoothing. Decode straight to the visible size in pixels
    (`DecodePixelWidth` × monitor scale), see `ProfileBadge`.
40. **The taskbar label is shorter than the window title.** Windows 11 cuts off everything after the last " - " (and " — ") in the title, taking it for the program name:
    "geisha - slowed • 9T4" became "geisha". So the title of a window with an open tab ends with " - MyBrowser" (`MainWindow.TitleOf`), the start page's is just "MyBrowser".
    No Windows setting that turns this off was found.
41. **One Notion page, different addresses.** `www.notion.so/team/Name-number` redirects to `app.notion.com/p/team/Name-number?__dm_a=1`, so by address
    a bookmark was not recognized in the tab and its icon was not saved. For icons pages are compared by number (`UrlUtil.NotionPageId`, `BookmarkStore.SamePage`).
    Without sign-in Notion gives only a generic icon; the page's own icon appears once it has been opened in a tab.
42. **A moved tab raised the former window.** A page has an engine window `Chrome_WidgetWin_0` inside a program window (in `DesktopChildSiteBridge`), and the engine
    gives focus to it. WinUI's WebView2 puts it there once, at creation: the page was moved to another window, but it stayed in the old one. A click on the page activated
    the old window, and the two windows stole activation from each other several times. A probe reproduces this exactly, `SetParent` cures it. So after every move of a
    page between windows (tab, popup ↔ separate window): `PageHost.MoveTo`, before passing focus.
    - WebView2 does not say which window this is (page visibility does not reflect on it). `PageHost` remembers it at the page's first focus (`WH_CBT` hook of its own thread).
      If the page was moved before its first focus, the window is re-parented 0.3 s after it, once the windows have had time to switch.
    - In the hook itself you can neither cancel the focus transition nor call `SetParent`: the engine and the program hang.
    - **A drop-down list (`<select>`) opened over the former window.** The engine computes the place of lists, date pickers and tooltips from the page controller's `ParentWindow`, and WinUI's WebView2
      changes it only for pages created before showing. So `PageHost.MoveTo` sets it itself (`PageView.SetParentWindow`, the controller from `ControllerCatch`, item 59); the engine
      window moves along. A probe with two windows: before, the list at the former window's coordinates; after, in place, both when the window is moved and when the former one is closed.
43. **Windows opened by sites, and screen sharing.** A popup window (`window.open` with a size or `popup`: Google sign-in, payment) and "picture in picture"
    open as a `PageWindow`, ordinary links as a tab. Probes (engine 157):
    - a popup window is recognized by `WindowFeatures.ShouldDisplayToolbar == false`; `HasSize` may be `false` (`popup` without a size);
    - `documentPictureInPicture.requestWindow` (Google Meet opens it when sharing) arrives in `NewWindowRequested` as an empty tab: `about:blank`, no name or size.
      The `PictureHint` script sends `pip|width|height` in advance, but **Google Meet calls the function bypassing it** (checked in a real call: the script is on the page,
      the message does not arrive; on test pages it does). So any empty tab without a name is opened by `OpenBlankAsync`: the page is created hidden and
      given to the engine, and right after that the opener page answers whether it has `documentPictureInPicture.window`: if so, the page moves to a `PageWindow`,
      if not, it becomes a tab. Asking earlier is impossible: while the `NewWindowRequested` deferral is not completed, the opener's scripts stand still;
    - a repeated `EnsureCoreWebView2Async` with new options throws `already initialized with different CoreWebView2ControllerOptions`; `EngineHost.AttachAsync` skips a connected page;
    - the page moves before its first focus, so its engine window is learned right at creation (`PageHost.HostsIn` before, `PageHost.Claim` after);
    - closing the `WebView2` of such a window is seen by the page as ordinary (`pagehide`, `closed === true`). When the opener page goes away, the engine does not report the closing:
      `PageWindow.ClosePictureOf` (on `ContentLoading`, tab close and app unload);
    - `window.close()` arrives in `WindowCloseRequested`, without a handler nothing happens (tabs stayed open after sign-in).
    - The "Choose what to share" list is built by the engine: it includes all visible top-level windows without an owner, even with `WS_EX_TOOLWINDOW`. So for internal windows
      `Native.MakeOverlay(noActivate: true)` gives an invisible owner (`HiddenOwner`), and `Native.BelongsTo` walks the owner chain. Other programs' windows
      (the transparent Slack notification window is a black strip) and the engine's own windows (borderless pages, `MyBrowser extensions`) cannot be removed from the list.
    - The engine's windows on the taskbar ("…is sharing your screen", developer tools) get the program icon in `EngineWindows` (`WM_SETICON` + AppUserModelID).
    - **Taskbar icon.** The pinned shortcut and the Start shortcut have AppUserModelID `MyBrowser.Browser`, so the same one is set for the whole process before the first window
      (`AppIdentity.ApplyToProcess`). Before, windows had no ID, Windows picked it by the exe path and sometimes failed to: a spare pinned icon remained next to the window.
44. **Built-in tablo.** The default start page is `src/Assets/tablo`, but its address is the former one (`UiSettings.DefaultStartUrl`, github.io): requests to `…/TabloPage/*` in tabs and on the start page
    are intercepted by `WebResourceRequested`, no network is needed. Do not change the address: the user's old settings are kept under it (localStorage), and `StartUrl` is synced. The copy on the site
    lives separately: edits in `src/Assets/tablo` do not reach it and vice versa.
    - Settings and wallpaper are profile files `tablo/settings.json`, `tablo/wallpaper` (they get into export by themselves, in sync they are `f/tablo/…` records). The page moves them from localStorage
      once (`moveOldSettings`), the old data is not erased. A record appearing for the first time gets `s = 0`: otherwise the PC updated last would overwrite the others' settings.
    - The data is written into the HTML (`<!--mb-data-->`), not as a separate script: a script at a known address could be included and read by any site.
    - The program opens a bookmark address (message `open`, only addresses from bookmarks; a path from search is message `file`): an https page cannot navigate to `file://`.
    - The tablo's search engine, search buttons and search suggestions are not its own but from browser settings (`SearchJson`, `SearchChanged`): the page only shows them. Old `search.engine` and `search.buttons` from its settings are thrown away.
    - **Weather under the date** (tablo settings → "Weather", off by default) is Open-Meteo: the page asks (`weather`, `cities`), the program requests (`OpenMeteo.cs`), once per 30 minutes and only while the weather is visible.
      City and view are in `tablo/settings.json` (`weather`), so shared between PCs with sync; the last reply is in localStorage so a new tab shows it at once. Open-Meteo requires a link to itself and
      to its license; they are on the same tab. Search and tiles do not shift as long as the weather fits in the free space under the date (`renderWeather`). Press: `weatherPage`. The same on the phone: `MyBrowserAndroid/docs/agents/WEATHER.md`.
    - **Tablo settings are changed in two places:** under the gear on it and in browser settings ("Start page", `SettingsPage.Start.cs`). Strings, limits, options, fonts, defaults and
      standard tiles are described once, `src/Assets/tablo/panel.js` (strict JSON inside, the program reads it too: `TabloPage.Panel`). Add a new setting there; what cannot be described by a line is `custom`, each
      side draws it itself (`CUSTOM` in `tablo.js`, `BuildTabloCustom`). Change from the program only via `TabloPage.Edit`: it writes and notifies open pages. The "Tile appearance" window exists only on the tablo, settings open it (`TabloPage.Show`).
    - **The default clock font is Special Sans Digits** (`src/Assets/tablo/fonts`): it has only digits and the colon, a single style, so it can be chosen only for the clock: the third element
      of the line in `fonts` in `panel.js`. The former Special Sans and Tablo Sans (it was Yandex Sans, a commercial font that must not be published) are removed; where they are saved in settings, the standard font is substituted (`loadSettings` in `tablo.js`, `TabloPage.FixFonts`).
    - **The tablo has no scrollbars** (`scrollbar-width:none` on `<html>`): when it appeared, it shifted the page. Tiles that do not fit the window are scrolled with the wheel. The suggestion list does not go
      beyond the bottom edge of the window and scrolls inside itself (`fitSuggestions`). This does not concern custom start pages given by address.
45. **Application links (`videoplayer://…`).** `window.open` with such a link arrives in `NewWindowRequested`: no tab may be created, it would stay empty. Other navigations
    (`location.href`, link, frame) arrive in `LaunchingExternalUriScheme`: `Cancel = true`, otherwise the engine shows its own window; `NavigationCompleted` then arrives with the `ConnectionAborted` error.
    A new place where a page is created must call `AppLinks.Attach` and check `AppLinks.Is` in `NewWindowRequested`. Do not pass the link through `Uri` before launching: it changes
    (`download?url=` → `download/?url=`).

46. **Fullscreen is our own, not `FullScreenPresenter`.** On the second monitor (Windows 11 build 26300) it left a frame and twice reset the window to the
    standard 1440×753: the taskbar is visible, the video jerks. `FullScreenGuard` removes `WS_CAPTION | WS_THICKFRAME`, places the window on the monitor once,
    on `WM_NCCALCSIZE` gives the whole window to the content and marks the window for the taskbar (`ITaskbarList2.MarkFullscreenWindow`). The presenter does not change.
    `WS_MAXIMIZE` is removed too: a maximized window had its size returned to the work area at once (1936×1048), and the taskbar stayed visible.
    The size is verified after the transition (at once, after 50 and 300 ms) and, if the window does not cover the whole monitor, corrected.
    If another tab is opened (including by a link from another program), `Activate` leaves fullscreen itself (`LeavePageFullScreen`): the page that
    asked for it is hidden, Esc will not reach it, and the new one would stay on the whole monitor without panels.
    **F11** (`ToggleFullScreen`, `_browserFullScreen`) uses the same layout but belongs to the window: it stays when tabs are switched and after a video leaves its own full screen. `_pageFullScreen` means "panels are
    hidden" for either reason. Esc first closes the video, a dialog or a bookmark folder, and only then F11 mode (`EscapeFullScreen`). The label "how to leave" shows for 2 seconds on F11 only (`MainWindow.FullScreen.cs`).
    **The panel at the top edge** (same file, `ShowPeek`, `HidePeek`, `HoldsPeek`): the window's own bars, slid out over the page on an opaque backing (`_peekBack`); the page keeps its size. That is why the page is added to `Root` before the bars.
    The cursor is polled every 50 ms, as a page gives no mouse events. Anything new that opens from the bars must be known to `HoldsPeek`, or the panel leaves while it is in use. A glass card that shifts while appearing may keep its blur
    beside itself if nothing is laid out afterwards (it was so with the label): such a card only fades. Site and app windows do not have F11.
    **Careful with probes:** on 2026-12-23, shortly after running a probe with fullscreen windows (both methods, two monitors), Windows crashed into a blue screen
    (0x139, parameter 0xA). The link is not proven (crashes happened before too), the dump was not analyzed. Do not repeat such a probe without the user's consent.

47. **Window frame untinted after a slow start.** The start page shot was taken while the wallpaper had not arrived yet (almost solid gray), and stayed so until
    restart. The tablo sends `shown` when the wallpaper is decoded, and the shot is retaken (`RetakeFrame`).

48. **Media keys from extensions.** An extension script calls `navigator.mediaSession.setActionHandler` in its own world, while `MediaControls` intercepts it
    in the page's world, so seeking from "YouTube UI Improvements" did not work. `Bridge/media.js` is added first to extension scripts that use
    `mediaSession` (`ExtensionPackage.HookMedia`) and passes handlers as `mb-media-set` / `mb-media-run` events. Whoever set the handler last is right, as in Chrome.

49. **Black page after moving a tab to another window.** The cause was found in the WebView2 sources (`WebView2.cpp`, WinAppSDK 1.8), not by a probe: an element's
    "hide" is passed to the engine after 200 ms (`UpdateCoreWebViewVisibility`), and it is the state at that moment. On a move the page was
    shown again right away: the engine never learned it had been hidden, although the output target (`RootVisualTarget`) was already new, and drew nothing there. Switching tabs
    helped because the pause there is longer. So `DetachTab` sets `BrowserTab.Settling`, `Activate` does not show such a page, and `SettleAsync`
    shows it after 260 ms, when it is already in the new window. Apps (`Site.MoveTo`: popup ↔ separate window) have no such pause.

50. **Tab card on hover (`TabPreview.cs`).** The shot is `Page.captureScreenshot` (JPEG, quality 20) without `clip`: with it the engine resizes
    the page itself. Hidden pages are not drawn, so the open one is shot: 1.5 s after loading, when the cursor comes onto the tab strip and on leaving
    the tab. The shot is scaled to 360 px and lives only in memory. A tab not yet shown may have no shot, then only labels.
    Memory is the sum of `PrivateMemorySize64` of the renderer processes where the tab's frames live: `GetProcessExtendedInfosAsync`, from each frame up via
    `ParentFrameInfo` to the main one and comparison with `CoreWebView2.FrameId`. A process shared by several tabs is counted in full for each. While the card is open, a measurement every 2 s.

51. **Right button on the tablo** (`TryShowTabloMenu`): instead of the page menu, the profile menu items (`ProfileMenuItems`, shared with the profile button) and the version.
    In an input field, on selected text and a link, the usual menu; tiles and folders of the tablo have their own menu (`tablo.js`), the event does not reach the program.

52. **Own items in the page menu only via `PageMenu.Item`.** A `CreateContextMenuItem` item that nothing in the program references is removed by the garbage collector
    together with `CustomItemSelected`, although it stays in the menu: "Open image in new tab" worked every other time. Probe: garbage collection while the menu is open: 0 of 15 presses;
    without it: 15 of 15, with a reference: always. `PageMenu` holds items until the next menu of the same page;
    it forgets the previous ones in `PageMenu.Attach`: attach it first, before extensions; in tabs the cleanup ran after them and erased their icons and items. Likewise hold a `CoreWebView2Frame` whose events were subscribed to.

53. **A picture from a page into another program (`ImageDrag.cs`).** WinUI's `WebView2` does not drag outward and does not give out the `CompositionController`. A script catches `dragstart` on `<img>`,
    cancels it and sends the address (`blob:` means the content right away); if the site moves the picture itself (`draggable="true"`, own data, cancelled the event), it does not interfere. The content is `Page.getResourceContent`
    (without a new request); if that fails, we download. Then `StartDragAsync` from the point of the pressed button (`PointerPoint` is remembered on the page). The file type is by content, WebP and AVIF become PNG.
    Files are in `%TEMP%\MyBrowser-drag`, deleted after an hour on the next drag and at startup. A picture is not dropped on the same page (`PageView.DragSource`): the engine would open the file instead of the site.
    After the drag a button release is sent to the engine, and the script suppresses the resulting click.
    Panels with apps learn about such a drag from `ImageDrag.Active` (`EdgeController.Tick`), not from the cursor, and behave as with files from Explorer. Probe: a `DataPackage` in the same process
    has an `IDataObject` with `CF_HDROP`, i.e. the receiving page gets an ordinary file. The page being dragged from is not hidden or moved until the drag ends (`ImageDrag.WhenFree`): a precaution, not a probe.

54. **A file over a page: two pictures at the cursor and jerks (`FileDrop.cs`).** Measurements on a stand of windows with different receive methods, dragging with the mouse:
    - WinUI accepts a drag not through `RegisterDragDrop` (there is no drop target on its windows) but through a system service: `DataExchangeHost.exe` opens a transparent window `DragVisualWindow`
      over all monitors and draws a picture with the "Copy" label. Entering a WinUI window takes 0.27–0.33 s even if `AllowDrop` is nowhere; `DragUIOverride.Is…Visible = false` does not remove the window.
    - If the event reached WebView2, the engine draws one more picture of its own (`SysDragImage`, process `msedgewebview2`). That one lagged. Also without our 20-per-second limit.
    - An own `IDropTarget` on the window: entry 0.01 s, no `DragVisualWindow`. The user liked the look of WinUI without the second picture better, so the program has that; the method is kept in reserve in case the entry delay becomes a nuisance.

    So files from disk (`CF_HDROP`) do not reach the engine (`Handled`), `Input.dispatchDragEvent` passes them to the page: the events are real, files and folders are read, frames from other sites and `<input type=file>` work,
    a call takes about 1 ms. Subtleties: `dragCancel` does nothing (no `dragleave`, the next `dragenter` is lost), so the drag is finished with a `drop` with all modifier keys, the script hides it from the site
    and sends `dragleave`; coordinates are in page units, on a zoomed page divide by the zoom; whether the page will take the file is reported by the script (`yes`/`no`/`open`); on `open` the file opens instead of the page.
    Text, links and files not from disk go through the engine as before.
    On the start page, instead of `open`, search by picture (`FileDrop.Unwanted`, `SearchDroppedImage`): the program itself drops the file into Yandex Images (`FileDrop.GiveAsync`), the clipboard is not touched; in Google, the Lens form.

55. **Smooth wheel scrolling (`WheelGlide.cs`).** The variant was chosen by the user out of ~40 on a stand; evenness was measured by reading a marker pixel from the screen on every frame (165 and 120 Hz monitors).
    - A script in the page (the former `SmoothScroll`) waits for the page's code: on a heavy page stalls of ~36 ms and jumps of 60–110 px; also scrolling gets stuck in blocks passing under the cursor.
    - Jitter is steps that vary from frame to frame ("7 9 7 8 6") and a long one-pixel tail. So the deceleration has an end (quadratic, not exponential and not a spring), and time is counted in whole frames.
    - Small wheel steps (`SendInput`, not multiples of 120) the engine **smooths itself**, and this removes the jitter. With `--disable-smooth-scrolling` the same steps jitter: do not turn it off. If "Animation effects" is off in Windows,
      the engine probably does not smooth then either (not checked).
    - `Input.dispatchMouseEvent` (DevTools) is unsuitable: each step is a new scroll, it gets stuck in nested blocks. The `--cc-scroll-animation-duration-in-seconds` switch does not affect the wheel.
    - Our own steps come back to us through `PointerWheelChanged`, may merge with each other and with a real notch, and occasionally get lost. They are recognized by value: real ones are multiples of 120, ours never
      (`Recognizable`). Relying only on the order of what was sent is impossible: one lost step and our steps were taken for notches, scrolling spun itself up (`Split`). The doubtful is considered ours.
    - A free-spinning wheel (Razer Basilisk, Logitech) gives 100–300 notches a second. From 30 a second (`_spin`) there is no own deceleration or per-frame limit, everything goes to the engine at once: before, the page
      covered a third of the way and kept moving for a second after the wheel stopped.
    - Maps and editors take the wheel themselves (`preventDefault`): the script reports `mb:wheel:own|free` and remembers the places, notches there go as usual. The very first notch in a new place may come out weaker.
    - The remaining scroll is dropped if the cursor left the page (the steps would go to another window) or Ctrl, Shift or Alt was pressed.

    Settings are `UiSettings.WheelGlide*`; the names are new on purpose: the old "off" must not arrive from a file or sync.

56. **Error page (`ErrorPage.cs`, `src/Assets/error-page.js`).** The script runs at every document creation but works only on `chrome-error:`: it hides the engine's page
    before parsing (`adoptedStyleSheets`: a style on `<html>` still gets lost at that moment) and puts ours on top. Rules:
    - `IsBuiltInErrorPageEnabled = false` is unsuitable: the page becomes empty and there is no exact code; `WebErrorStatus` for proxy, connection refused and SSL equals `Unknown`;
      the code is read from `.error-code` of the hidden page (after the DNS check it changes, a `MutationObserver` watches);
    - `certificateErrorPageController` exists on all error pages; a certificate warning is recognized by `body.ssl`. "Open anyway" is the engine's standard `proceed()`,
      the button exists only if the engine itself offers it (`#proceed-link`; HSTS sites do not have it);
    - if no code is found within a second (dangerous site warning), the engine's page is shown as is. A 4xx/5xx code with the site's own page does not get here;
    - the page sends no messages to the program: `WebMessageReceived` sees the site's address for it, and it cannot be told from the site itself;
    - a crashed page process is not covered by this: scripts do not run there.

57. **Video in a separate window (`VideoWindow.cs`, `src/Assets/video-window.js`).** The script is in every document, including nested frames. On a button it opens `window.open('about:blank', 'mbvideo-<token>')`;
    the program recognizes the window by name (`VideoWindow.TryOpen`, before the other windows are sorted out), and all content is made by the page's script: a window of the same site, direct access to it. Probes (engines 157 and 159):
    - **The `<video>` itself moves into the window** (since 2.0.222), through `documentPictureInPicture.requestWindow`: only there it moves without a reset (MSE included), and the engine shows it
      without the page's scripts. Before, its frames were drawn on a `canvas` from the page's main thread, and a busy page made the picture stutter: a page busy 30 ms of every 100 lost 28 % of 60 fps
      in the window and nothing in the tab; on YouTube 0–6 stalls a second depending on the load, now 0–0.7, as in the tab (engine 159, real screen updates counted through desktop duplication).
      In an ordinary `window.open` window the player moves with a reset, MSE does not play after that.
    - **Nothing may load in this window** (since 2.0.233, `NavigationStarting` is cancelled). A "picture in picture" window lives only as long as its first document: a second `about:blank` closes it within 100 ms,
      the video returns to the page and goes to the stuttering `canvas` (the log: "the window was closed at once"). In the user's program this happened every time from 2.0.222 on, so moving never worked there,
      while every probe was fine: YouTube's page, all the user's extensions, a clean profile. What loads it there is not found out (see the page replacement below); a forced second load in the real code
      gives the same log line and is cured by the cancellation. If the window still closes at once, the log says who closed it and what tried to load.
    - How to check the real code: build a copy of `src` in configuration "Demo" with a driver instead of `DemoShots` (temporary data, `--mute-audio`, a local clip with a frame number drawn in it) and count pictures
      through desktop duplication. YouTube itself asks an empty profile to sign in and gives no video; a clip can be put on its page by script.
    - The engine reports this window without a name or size, so the script sends `mbvideo-open|token|width|height` beforehand (`VideoWindow.TakePromise`).
    - **The moved video still belongs to its page's player**: with the tab hidden or the browser minimized the picture froze. So while the window is open the page is kept visible for the engine
      with `Emulation.setFocusEmulationEnabled` (`KeepShown`). Sound also stays with the page (`IsDocumentPlayingAudio`, muting the tab).
    - In the player an empty `<video>` of the same style (`here`) stands in place of the moved one, the placeholder follows it. On closing, the video goes back on `pagehide` at once: later the window's document is gone.
      Scripts that look for a page's videos must also look into `documentPictureInPicture.window` (`MediaControls`, `MediaFinder`).
    - "Picture in picture" may not go full screen (`requestFullscreen`): the program stretches the window itself (`full|1`, `StretchMoved`).
    - **The former way, a `canvas`, remains as a fallback** (`popCanvas`): nested frames (the API is only for the top page), a page with its own "picture" open, a refused or at once closed window. On every screen refresh
      the current frame is drawn there (`drawImage`). The points below about frames are about it.
    - **Not `captureStream()`** (that was so until 2.0.185): it takes frames on its own timer and loses some: 40 of 60 fps on screen, 20 of 25, and 28 of 60 with the tab hidden. Besides, the `<video>` layer
      in a new window stayed 480×270 in the corner for a second or two. The engine's counters (`requestVideoFrameCallback`) showed almost no losses: you have to count distinct pictures on screen.
    - **Always draw the frame, without checking the frame counter.** While the tab is hidden or the window minimized, the engine changes the frame only when it is taken, and no more often than 60 times a second: with a "new frame?" check
      it gave 39 of 60 fps. On a 60 Hz monitor, for the same reason, the frame is taken twice per refresh (`draw`). Result: 55–58 fps of 60 (the measurement limit) with the tab visible, hidden and in a minimized window, 4K included.
    - Files from another site and streams (`srcObject`) are drawn the same way. Protected video (`mediaKeys`) would come out black; for it, and when the frame is forbidden windows, the engine's own `requestPictureInPicture`,
      with its buttons (this fallback path was not checked by a probe).
    - On pause we draw only after events (pause, seek, new video, window size): `refresh`.
    - A failed pop-out looks from outside only as an empty white window that closes itself after 6 s. So the script sends the reason to the program (`mbvideo-log|`, `report`), it goes to `errors.log`; no addresses there (incognito).
      In the real program the engine **every time** replaces the page of a just opened window (2.0.186 log): the drawing was erased, the window stayed white (2.0.185). So `fill` draws it again,
      only a repeated replacement is logged. Why it happens is not found out: the probe does not have it, changing the User-Agent (`FixUserAgent`) is not the reason. While there is no drawing, a dark background shows (`PageView.AlwaysDark`).
    - `chrome.webview` does not appear in a new window at once, messages wait in a queue until then (`post`, `link`).
    - YouTube stays empty between sources for a few seconds: the window closes only if empty for about 20 s or the video was removed from the page.
    - Button presses are caught on `window` before the site; the placeholder button also by position: a transparent player layer can be on top of it.
    - The window is moved and resized by a timer following the cursor (`Drag`), not `SC_MOVE`: that takes the mouse, and the page would not learn the button was released. Proportions are kept by `Fit` (and for the Windows frame, `WM_SIZING`).

58. **Screenshot of the whole page (`src/Core/PageShot.cs`).** `Page.captureScreenshot` with `captureBeyondViewport` and `clip` shoots what is below the window too; `100vh` does not stretch.
    Checked by a probe on WebView2 (pieces, page zoom 150 %, stitching).
    - **The page is not scrolled** (user's decision, 25.12.2026): before, it was scrolled to the bottom for lazy images, and an infinite feed never ended. Only what is loaded is shot,
      the height is taken once; pictures the site has not loaded yet stay empty. 6000 px: about 0.15 s.
    - The shot is taken from where the page is, so a stuck header and fixed buttons would end up in the middle of it: for the time of the shot `shot.flat()` puts `sticky` in its place,
      `fixed` to the top or bottom of the page, then the styles return. It does not search inside shadow DOM.
    - Scrollbars are hidden, but their space is not included in `cssContentSize`: the width is taken no less than `innerWidth`, otherwise 15 px are cut off on the right.
    - The video card draws no more than 16384 points at once: the page is shot in pieces of 8000 and stitched into one PNG; a piece boundary is on a whole point.
    - `clip` is in CSS pixels × page zoom (`cssVisualViewport.zoom`), the screen scale is not part of it.
    - The document is no longer than the window but a block inside scrolls (mail, chats): for the time of the shot `Emulation.setDeviceMetricsOverride` makes the page window so tall that the block
      fits entirely (once; the feed may load one portion meanwhile, it is not in the shot). A block whose height does not depend on the window is shot only in its visible part.
    - Limits: 50,000 CSS pixels of length, 100 million points and 65,000 points of height; beyond that the shot is made smaller.
    - A hidden page does not answer capture at all, so every command has a 20 s limit.

59. **Zoom badge (`ZoomPopup.cs`, `PageView.Zoom.cs`, `ControllerCatch.cs`).** Visible while the zoom is not 100 %; the slider walks the engine's steps (25…500 %).
    - `ZoomFactor` exists only on `CoreWebView2Controller`, and WinUI's `WebView2` does not give it out. `ControllerCatch` replaces one function on our environment object:
      controller creation (the function table is copied, only this object changes), and remembers what it returned. Whose controller it is, by `CoreWebView2.FrameId`: the `CoreWebView2`
      objects themselves are new every time. After a Windows App SDK update check: if not caught, `errors.log` has "Page controller not caught", there is no badge, the rest works.
    - Unsuitable: `Input.dispatchMouseEvent` and `dispatchKeyEvent` do not change the zoom (probe, engine 157); pressing Ctrl+plus/0 via `SendInput` worked every other time.
    - `ZoomFactorChanged` arrives for the wheel and for a reset on navigation, not for our own setting.
    - The engine resets wheel zoom on navigation, but not zoom set via `ZoomFactor`, and Ctrl+0 returns to the latter. So we reset our own ourselves and intercept Ctrl+0.

60. **EFS, private mode and two WebView2 environments** (probes 26.12.2026, engine 157; numbers are in the deleted journal, see the start of the file).
    - In an EFS folder **creating** a file is expensive: about 8 ms each at any size, the data itself is encrypted almost for free. The unpack time of a password-protected profile is set by the
      number of files; writing in 8 threads is 5–6 times faster, in 16 7 times. Encrypting ready files (`File.Encrypt`) takes twice as long as creating them in such a folder right away.
    - `IsInPrivateModeEnabled`: the data is shared by all private pages of the profile and disappears when the last one closes, even if the engine is alive because of ordinary pages.
      No addresses or page contents were found on disk by search; the engine's service files remain in the folder.
    - **Extensions do not work in a private profile**, although `AddBrowserExtensionAsync` succeeds and the extension is listed as enabled. Editing `Secure Preferences` removes them.
    - Two `CoreWebView2Environment`s in one folder with identical options share one process, data and extensions; with different options, `0x8007139F`.

61. **Password-protected profile: opening and closing** (`WorkFolder`, `ProfileSealing`, `App.SwitchAsync`, `Engine.Open(ready)`).
    - Opening: `data.vault` is decrypted while the previous profile is still on screen → the previous one closes → the new one's interface → the engine is unpacked in the background
      (`WorkFolder.Unpacked`). Pages wait in `EngineHost.AttachAsync`. A profile or tab closed earlier gives `OperationCanceledException`, not an error: do not log it and do not touch the tab.
    - A work folder is marked with `unpacking.flag` until unpacking ends (put down before the first file). `SealFolder` on such a folder throws an exception, `SealOrphans` and the watchdog delete it.
      Order at the end: `*.recovery.vault` becomes the main one → `owner.json` → the mark is removed. Do not change: after a crash it decides whether to rescue the folder or throw it away.
    - Closing: `App.CloseNow` takes the profile in one piece without `await` (a second caller, e.g. exit, sees there is nothing to close), the rest is in the background:
      engine has exited → `VaultFiles.Close` → sealing. A new opening of the same profile: the interface waits for the data to be written, unpacking also waits for sealing (`EnsureAsync`).
    - Before closing, `Engine.SettleAsync` waits for pages that are just connecting: otherwise the engine could start after sealing had already begun.
      Own `EnsureCoreWebView2Async` calls in the open profile's engine only through `AttachAsync` or `EngineHost.TrackAsync`.
    - A work folder of the previous run left unsealed is newer than the archive. So `UnpackAsync` and password removal first seal it (`ProfileRecovery.SealLeftovers`);
      if the engine holds it, `PreviousSessionException`, the profile does not open. If there are several folders, the freshest by creation and last write time goes into `*.recovery.vault`
      (last, so that an interruption spoils nothing), the old ones are deleted; if the order is unclear, the second remains as a file `<id>.<folder>.old.vault`, which does not open by itself.
      The watchdog does not touch a profile if there is a folder newer than it: a new program may already have opened it.
    - If the engine holds `EBWebView\lockfile` longer than 30 s, the folder is not sealed but stays until a retry (new opening, watchdog, next launch).
    - Errors: `PrivateJournal`. While a password-protected profile is open or closing, into its encrypted journal; about the sealing itself, into the common one, only type and code (`LogGeneral`):
      engine paths may contain site addresses.
    - Unpacking progress bar: `LoadBar` under the profile preparation caption, computed by `src/Core/UnpackProgress.cs`: the share of the archive read × the share written of what was read
      (reading runs tens of MB ahead of writing, and how many bytes are inside is not known in advance). The random tail of the archive is not counted: the end of data is found by the block
      headers. The window itself asks for the share 14 times a second, unpacking does not call it. `null` means still waiting for the previous sealing, no bar.
    - Unpacking 561 files (84 MB) into EFS takes 1.2–1.5 s instead of 8; of it ~0.2 s is writing through to the disk, in case power is lost.

62. **Startup and profile switch order, flicker-free frame** (`App.OnLaunched`, `App.SwitchAsync`, `MainWindow.LoadRestAsync`, `FramePicture.cs`).
    - **A profile switch is one frame.** The window is redrawn only when the UI thread is free. So everything that must be waited for is done while the previous profile is on screen
      (`Session.PrepareAsync` reads the new one's data, `PrepareCloseAsync` stops sync), and `CloseNow` and `OpenProfile` run back to back **without a single `await`**. Insert a wait between
      them and an empty gray window returns. `Motion.Instantly()` turns animations off meanwhile (tabs do not disappear and appear one by one).
    - Deferred actions (`TryEnqueue`) of closed pages may run already in the new profile: check `_home == home` or `tab.Removed` in them.
    - **The window appears on screen already drawn:** `CloakUntilDrawn` (DWM cloak) before `Maximize`, which itself shows the window, and `RevealWhenDrawn` on the third `CompositionTarget.Rendering`. Fallback
      timers of 1 and 5 s so that the window does not stay invisible.
    - **Startup order:** window look, frame, bookmarks, tabs: first frame → first page → edge panel (`EdgeController`, up to 0.9 s on the UI thread) → start page if a tab is open
      → "load right away" apps → extensions → background profiles. Each step waits for the previous one, but with a limit. `_edge` is null in the first seconds: wait via `EdgeReadyAsync`.
    - `TaskCompletionSource`s that the startup order waits for are created with `RunContinuationsAsynchronously`: otherwise the continuation runs inside `TrySetResult`, and a heavy step holds up the page's handler.
    - Extensions already installed in the engine act before the bridge too: the content script and `declarativeNetRequest` fired on the very first page in 5 runs of 5 (separate probe,
      engine 157). Only the extension's background and its icon wait for the bridge; a click on the icon before readiness is remembered (`_clickWhenReady`).
    - **Frame:** the picture from `frame.png` is set before the first frame without a fade-in. A shot of the start page replaces it only when the page has finished drawing (2.5 s after load or show, 1.5 s after wallpaper),
      two shots in a row are identical and at the visible edges it differs (`FramePicture.Same`: average up to 4, maximum up to 32 of 255). An additional window of another size
      does not overwrite the main one's picture.
    - There are two frame pictures: `frame.png` for the maximized window, `frame-window.png` for a normal-size one (`SavedFrames`). The start page really differs between them: the wallpaper is cropped to the window's
      proportions. With one picture for all, the frame changed on the 5th second every time the profile was opened in a window of another kind (average difference 9.6, maximum 111; in a window of the same kind 0.0–0.8).
    - The caption with a bar (`UpdateLoading`) is only while a profile or incognito is opening (item 73). During page loading, in new tabs and in another window of the same profile nothing is shown in the center:
      the tab icon says it. It lies **over** the page: a connected but empty page would cover it.

63. **Profile color** (`src/Core/ProfileColor.cs`; computation and exchange: `docs/SYNC.md`, 5.1). `ProfileInfo.Color` is only the hand-picked one; always show `ProfileColor.Of(p)`.
    - Visible on the letter avatar (`ProfileBadge`) and in the "Settings → Profiles" cell. Stored in the open in `config.json`, like the name, for password-protected profiles too.
    - The set is chosen so that any two colors are distinguishable (ΔE2000 about 18 and more), more than 20 from the incognito color, contrast with white and with the dark frame no lower than 2.5. It must not be changed: it is protocol.
    - "Cancel" in the palette returns the shown color; if it was computed, `Color` stays null, otherwise a spare record would appear.
    - **An earlier version on the same data** (the user's working folder is sometimes older than `publish`) rewrites `config.json` without the color. So that this does not become a deletion on all devices:
      the record lies in `common.json` disguised as unknown (`SyncState.ForDisk`), and when there is no `AppConfig.KnowsProfileColors` mark, colors are restored from the state (`ProfileColor.Restore`).
      Without sync such a launch loses the colors. A new record in section `c` needs protection, but **without `own`** (as with `pname`, below); `ui/` settings have none.
    - **Main profile name** (`src/Core/MainName.cs`; rules: `docs/SYNC.md`, 5.1). `config.json` holds the word the profile was created with (`ProfileInfo.StoredName`), `ProfileInfo.Name` is shown: untouched, it is `profiles.default_name` in the interface
      language. Rename only via `MainName.Rename`: a typed word «Основной» / "Main" is marked in `TypedName` (record `pname/default`). There is no data conversion on update.
      `MainName.Words` is part of the protocol, do not add new languages there.
    - `pname/default` lies in `common.json` as unknown without `own` marks: versions 2.0.151–2.0.181 understand `own` on any record, would consider it applied and delete it on all devices. Found by a run with the real 2.0.181 code;
      a fake "old device" in tests did not show it. When changing the protocol, check with the real former code of both programs (`git worktree`, a shared folder instead of the cloud).

64. **Taskbar window button without a label** (seen once, 2.0.150, first show from the tray; **cause not found, the bug not reproduced**).
    - In the picture the button is cut exactly to the width of a pinned icon (44 px): the label exists, but the button did not widen.
    - The assumption "the covered (cloaked) window is to blame" **was not confirmed**: probes on 26.12.2026 (separate program, about 200 random orders of cloak / show / hide / empty title / move / second
      window and 8 scenarios on WinUI) gave the correct width, for a cloaked window too. Once the button was not found at the moment of checking, why is unknown. Probe windows did not get focus, the real one does;
      in most probes the neighboring button was not compared. Judging by the log, the main window that time apparently was not cloaked at all: it was of normal size.
    - The fix is a safety net: 1.2 s after the window appears on screen the title gets a non-breaking space longer for 0.3 s (`MainWindow.RefreshTaskbarButton`). A title change makes
      the taskbar recalculate the width (checked on a healthy button; there was no stuck one to check on). Removing and re-adding the button (`ITaskbarList`) was not done: it would blink, change place and might not come back.
    - If it recurs, look in `open-trace.log` for the "window button" lines: whether cloaked, whether shown, window kind, title length.
    - **Do not run probes with taskbar windows on the user's computer:** they made his Explorer and the whole interface hang.

65. **Changing a profile password and exiting** (`src/Core/PasswordChange.cs`, `ProfilePasswords`, `App.RunAloneAsync`).
    - The valid copy is determined by the profile keys in `config.json`. Next to it, the mark `Profiles\<id>.change.json`: appears before the first file of the change, goes away last; it holds SHA-256 fingerprints of the archives verified with the key
      and the verification time. At startup there is no key, and an archive's integrity is checked only by the fingerprint.
    - `PasswordChange.SettleAll` at startup (after `ProfileRecovery.SealOrphans`, before `Session.Load`) completes or rolls back an interrupted change. Plaintext is deleted only if the archive's fingerprint matched and the plaintext files are not newer than the verification.
      In doubt (broken archive, other keys, settings from `.bak`, plaintext files without a mark) nothing is deleted, the reason goes to `errors.log` without names.
    - If the archive is rewritten while the mark is alive, `ProfileVault.WriteVault` adds the new one's fingerprint (`Replacing`) before replacing the file. A new way of writing the archive must do the same.
    - Setting and removing a password and deleting a profile go through `App.RunAloneAsync`: another profile will not open, exit waits up to 10 minutes. Do not ask questions inside: exit would wait for the answer.
    - If the last session was not written (no space), on exit our own window "Retry / Exit anyway" (`App.AskUnsavedAsync`); without an answer for 3 minutes, exit. We do not hold up Windows shutdown: there are no `WM_QUERYENDSESSION` handlers.
    - Sync records belonging to a profile are in `src/Core/Sync/ProfileRecords.cs`; add a new one there (`docs/SYNC.md`, 7.5).
66. **Page owner and engines by folder** (`TabContext`, `PageStore`, `EngineHost`).
    - Every `PageView` has a `Context`, set at creation and never changed. For a tab it is `BrowserTab.Context`, for an app `Site.Context`, for a site window `PageWindow.View.Context`.
      A tab moved to another window takes its owner with it.
    - Which one to pass: a page opened **from a page** (link, `window.open`, copy, search) gets its owner; opened by **the window itself** ("+", address bar, bookmarks, history, extensions) gets `WindowContext`.
      There is deliberately no default value: a forgotten call in incognito would silently write history into the profile.
    - From a page do not write into `Session.History`, `Session.Files`, `Session.Bookmarks`, `Downloads.Open`: only `Context.Store` and `Context.Downloads`. `Session.History` and `Session.Bookmarks` are single objects
      for the program, after a profile switch they hold another's data; so a closed `PageStore` discards writes, and writes icons (`Store.Files`) into its own profile. Ask for `Store.Files` right before writing, after all waits.
    - After an `await` check `Context.IsClosed`: `TabContext.Open` may already be different by then. Between closing and opening a profile, `Open` still holds the closed one.
    - `EngineHosts.Open(folder, isPrivate, …)` returns the folder's running engine or starts a new one; each `Open` needs its own `Release`. A closed, crashed or failed-to-start one is not reused: the new one waits for the former to exit
      up to 15 s. If it did not, it starts with the former's arguments: engines of one folder must have matching ones (0x8007139F). Create the environment only here.
    - The process of a closed engine is remembered right at `Release` (the number could go to another program); wait for it with `ExitedAsync`.
    - `ControllerCatch` tells pages apart by number **and process**: numbers of different engines coincide. For the same reason a page is registered only with its owner's extensions
      (`RegisterExtHostAsync`, `TabContext.Extensions`). The same for site and app windows.
    - The engine crashed but the environment is alive: a new page starts a new process. `PageCreated` sees another process number and considers the host alive again, otherwise a second crash would not be noticed.
    - Before deleting an engine folder: `EngineHosts.ExitedAsync(folder, seconds)`.
    - `Engine` is only the open profile's; pages are not connected through it.

67. **Look of special tabs** (`SpecialTabLook` in `src/Core/SpecialTab.cs`, `TabOwnerFrame`, `TabStrip.SpecialOwner`).
    - Special is a tab whose owner is not the window's owner (`SpecialTabLook.IsSpecial`): in an incognito window its own tabs are ordinary. "Settings" never is.
    - One `TabOwnerFrame` layer draws the look in the strip, on the copy under the cursor (`TabGhost`) and in the settings preview. Whose look it is: `TabOwner` (name, color, `Badge(size)`); it is in `TabContext.Owner`.
    - The icon peeks out **on the left**, at mid-height: on the right are the title, speaker, cross and emoji, and above and below on a low tab with a big icon there are only 2 px. The site icon shifts right by 0–5 px.
    - The badge is cut out under the icon (`CompositionGeometricClip`, gap 1.5): icons may be transparent, the tab background is semi-transparent, a backing cannot hide it. With no site icon the badge is fully visible.
    - The mask is filled with color, the eyes white: as an outline, half covered, it is not recognizable. The avatar letter stands in the middle of the visible part of the circle.
    - All sizes are in `SpecialTabLook`, held by `SpecialTabTests`: width 44–400, height 26–41, rounding 0–14, icon 12–22. If you change paddings, run them.
    - The separator line next to an outlined tab is not drawn. The hover card has a line with the owner's name.
    - If the color, name or avatar of any profile changed, call `MainWindow.RefreshTabOwners()`.
    - The `UiSettings.SpecialTabs` setting is `null` until chosen (outline). Why it is not a default value: `docs/SYNC.md`, 6.6; "Reset" writes the outline explicitly.
68. **Profile deletion and late files.** `ProfileStore.DeleteAll` puts the mark `Profiles\<id>.deleted`; it goes away when everything is deleted, otherwise startup finishes it (`FinishDeleted` from `PasswordChange.SettleAll`).
    Without the mark, never delete the folder of a profile missing from the list: the list could be lost along with settings, and this is the only copy.
    While a profile is closed for a password change (`CloseForEdit`) or a change is unfinished, `Store.Files` is null at once: a file newer than the verified copies would prevent deleting the plaintext.

69. **Incognito window** (`IncognitoSession`, `MainWindow.Incognito.cs`, `src/Core/IncognitoFolders.cs`).
    - There is one session: the page owner (`TabContext`), engine and download list are shared by all windows. Every user (window or tab in an ordinary window, item 70) does `Enter(who)` and `Leave(who)`, repeats do not count; when the last one left, pages are closed and the folder is deleted
      after the engine exits. If there was no time (exit waits up to 5 s), the next launch deletes the folder. Folders are `Store.WebDataDir\Incognito\i-…`; cleanup does not touch others' names and links, they are not part of export. Next to them are templates (item 71).
    - The storage method (`IncognitoStorage`) is chosen when the session starts. No extensions turned on and allowed in incognito: WebView2 private mode, pages only in memory, the folder keeps service files without addresses.
      If there is at least one, `TempFolder`: an ordinary profile under EFS, private mode does not run extensions (item 71).
    - **Two window selections.** `Focused`, `Regular`, `RegularHidden` are only ordinary windows: links from other programs, apps, extensions and tab saving go there. `FocusedAny` is any: program questions,
      the place of a new window. `HostFor(owner)` is the window for a page without its own window. Do not use `All` for extensions and saving.
    - The window title is set only by `SetTitle`: incognito has a single one. Page windows (`PageWindow`, `VideoWindow`) and the Windows media panel check the owner themselves.
    - A profile switch does not close the window. `ProfileChangedInIncognito` changes bookmarks, apps, frame and tablo; there are no waits in it: closing and opening a profile happen in one frame.
    - While the session or its engine lives, `PrivateJournal.Incognito`: error reports are not sent, addresses, paths and names are removed from messages in `errors.log`.
    - Engine crashed: a new session, tabs open in it again, sign-ins are lost. A fourth crash in 5 minutes: a message, no restart.
    - Unfinished download: the last window or tab, a profile switch from the menu and exit from the menu or tray ask. `--exit` does not ask: `release.ps1` calls it.
70. **Incognito tab in an ordinary window and the link menu** (`MainWindow.Incognito.cs`, `src/Core/IncognitoRules.cs`).
    - A tab in an ordinary window holds the session itself: `Enter(tab)` in `OpenTab` and `AdoptTab`, `Leave(tab)` in `RemoveTab`. In an incognito window the window holds it. On a move the new one enters before the former leaves, otherwise the session would break off.
    - `WindowContext` is the window's owner ("+" button, Ctrl+T, history, a bookmark in a new tab). `ActiveContext` is the owner of the open page: address bar, suggestions, downloads, application links. For a new place in the window, choose explicitly between the two.
    - When an incognito tab is open: window title "Incognito - MyBrowser", by the address bar only extensions allowed in incognito (item 71), the downloads button and panel show the session's downloads (`ShowOwnerParts` at every `Activate`).
    - If the session could not start, a message. Never open in the profile instead of incognito. Search for an already open tab by address (`OpenUrls`, `RestoredStart`) looks only at tabs of the window's owner.
    - An ordinary tab is not moved into an incognito window (`TabMoves`). If two windows' strips overlap, the upper one decides (`Native.Highest`).
    - Link items are `AddLinkItems`, one handler for all pages. `file:` only from a page that itself is from a file: otherwise the menu would bypass the engine's ban, and `file://server/…` would give another server the Windows sign-in data.
    - The profile's engine crashed: its windows close and reopen, incognito tabs in them are lost, as on a profile switch. The incognito engine crashed: `MoveTabsToSession`, tabs go to the same places in a new session.
    - The "from the internet" mark of a downloaded file (`Zone.Identifier`): in private mode the engine writes `ZoneId=3` and `HostUrl=about:internet`, without addresses. An ordinary profile, hence `IncognitoStorage.TempFolder` too,
      writes full `HostUrl` and `ReferrerUrl`: `ZoneMark` removes the addresses from incognito files (item 71).
71. **Extensions in incognito** (`SessionExtensions`, `src/Core/IncognitoExtensions.cs`).
    - The checkbox is `ExtensionProfileState.Incognito`, per profile, off by default, not sent to the cloud. An extension works if enabled, allowed and not forbidden by the manifest (`"incognito": "not_allowed"`).
    - The storage method does not change until the session ends: a checkbox set with an open private session takes effect from the next one (`ExtensionsHub.IncognitoNote`). Unchecking and turning off act at once.
    - **Tab and window numbers of two engines coincide.** Take the environment only from the page owner, `TabContext.Extensions`; `ExtensionsHub.Runtime` is the profile's environment. `ExtUi` is created for an owner and sees only its pages;
      there are no own "number → tab" dictionaries, a tab is looked up in the strips by owner and number. The icon cache tells engines apart (`IconKey`).
    - An extension's data is copied from the profile folder before installation into the session's engine (`ExtensionImport.CopyData`: read only, does not disturb a running engine). Nothing is written back. A password-protected profile only if the session folder
      is encrypted with EFS. On a profile switch the former extensions are removed with their data, then the ones allowed in the new profile are installed.
    - Library extension folders are shared: delete old ones (`CleanupFolders`) only after `ExtensionsHub.SyncAsync`: it brings all running engines up to date (the open profile's, other profiles', incognito's).
    - The session's first page waits for extensions up to 3 s (`ReadyAsync`), otherwise a blocker would miss it.
    - **Template** (`src/Core/IncognitoTemplate.cs`, `IncognitoTemplates`): an engine folder `Incognito\t-<profile id>` where the allowed extensions are already installed and no sites were opened. A session takes a copy of it and deletes it
      entirely afterwards; nothing goes back into the template. A spare copy `s-<id>` is prepared in advance: taking it is a folder move, ~0.05 s, while copying 470 files into EFS is ~1.8 s. Without a template 15 extensions took 14–18 s to install
      (AdBlock alone 8–9 s) each session, with a template they are ready in ~1.2 s.
    - Why not one permanent folder with cleanup: AdBlock itself writes visited site addresses into `Local Extension Settings`. Keeping extension data between sessions means keeping traces of sites.
    - The template is built in the background without windows: 30 s after startup, 15 s after checkboxes or extension copies change, after incognito closes. Rebuilt if the set, copies or engine version changed. It is not built while
      incognito is open. Extensions run idle in it for 15 s so that the first run is not repeated. Only for a profile without a password; deleting the profile, setting a password and unchecking the boxes delete it, leftovers are removed at startup.
    - If the template has an extension that is not allowed now, the session does not take it and installs extensions from scratch.
    - The new folder's `Local State` contains `background_mode.enabled=false` from the start: otherwise an extension with the `background` permission (Steam Inventory Helper) keeps the engine from exiting and the folder cannot be deleted. The `--disable-background-mode` switch does not help.
    - An extension installed in the session itself gets `onInstalled` with `install`. Tabs it opens by itself in the first minute are not opened (`IsWelcome`; 8 s was not enough: AdBlock opens one 9–11 s after installation starts).
    - `setUninstallURL` does not reach the engine (item 33). A service worker from the template starts before the bridge, so `shim.js` holds the address until it learns whether it is incognito: otherwise on extension removal the engine opened
      its own visible window and did not exit.
    - Bookmarks are read only. Not supported: `chrome.commands` (nowhere in WebView2), `sender.tab.incognito` stays `false`.
    - The engine turns on form autofill itself in both storage methods, password saving not; `EngineHost.PageCreated` turns both off explicitly.
    - Ctrl+C copying is done by the engine: in `TempFolder` the copied text gets into the Windows clipboard history if it is on. Our "Copy" buttons do not (`CopyBuffer`).
72. **Another profile's tabs in the window of the open one** (`OtherProfiles.cs`, `MainWindow.OtherProfiles.cs`, `src/Core/OtherProfileTabs.cs`).
    - `OtherProfile` is one per profile and lives while it has tabs: each enters `Hold` (`OpenTab`, `RestoreTabs`, `MoveTabsToSession`) and leaves in `RemoveTab`. Moves do not change holders. Such a page is told by `TabContext.Other != null`.
    - The engine and file reading start at the first access to `TabContext.Engine`, i.e. with the first shown tab: a restored but unopened one starts nothing. So do not ask for `Engine` "just in case"
      (`IsNone` is for "no owner"). Files are read in the background in parallel with the engine start, `LoadTabAsync` waits for both (`ReadyAsync`).
    - **Who writes the profile's files.** `history.json` and `downloads.json`: the open profile, `Session`; there are tabs and data is read, `OtherProfile`; otherwise sync directly on disk. While `OtherProfile` is reading (`IsLoading`),
      sync skips this profile, and takes and changes live history and bookmarks through `LiveHistory` and `LiveBookmarks` (`bookmarks.json` has the same owner as `history.json`). Of `profile.json` `OtherProfile` keeps only the extensions part (`ProfileExtensions.Save` replaces just it); only "read and write at once" on the UI thread writes them.
      Notifications of both tabs and background apps go through `ClosedNotifications`: `BackgroundProfiles` no longer has its own list.
    - **Handing over files.** The profile is made the main one: `OtherProfiles.Release` before `Session.PrepareAsync`: everything is written, tabs are still on screen but write nowhere any more; they close in `CloseNow`, having managed to be saved in the former profile. So
      `CollectWindows` looks at `Context.Other`, not at `IsClosed`. Deletion and password: `OtherProfiles.CloseAsync`: tabs close in all windows, the engine releases the folder. A deletion arriving from another device goes
      through the same `DeleteProfileAsync`. Export and import run as a separate launch after exit; exit writes everything in `CloseAll`.
    - Sync checks a closed profile once, as long as the cloud has nothing new: a tab's change to history is marked by `SyncHub.OtherChanged`, the mark is removed right before the pass.
    - **Saving.** Only in `WindowState.Tabs`: `Url` is empty, the address is in `OtherUrl`, the id in `ProfileId`. An earlier version skips such a tab; if the address were in `Url`, it would open it in the current profile. It does not get into `Data.Tabs` or the cloud
      (`IsSaved(tab)` is only the open profile). "Closed tabs" remember the profile, not the context: the context ends with the last tab.
    - The last tab is closed while a file is downloading: an invisible page holds the engine (`KeepAsync`) until the file is downloaded. Switching to that profile and exit interrupt the download, as for the open one.
    - Engine crashed: `OnDied`: data written, this profile's tabs reopen in their places, its background apps are started again. More than three times in 5 minutes: a message.
    - A tab's notification is not shown if a running background app of the same profile notifies about the same site (`BackgroundProfiles.Notifies`).
    - The profile's extensions work on the page by themselves; there are no buttons, and the bridge runs only if the profile has had a window of its own (item 77) or its tab opened the Chrome Web Store. The menu is `OtherProfilesItem`; `PageMenu.SetBadge` puts the avatar into the item: a WinUI item's `Icon` accepts only glyphs and pictures, so the content of `IconContent` is changed.
    - **A password-protected profile in a tab** (`src/Core/OpenedVault.cs`). A decrypted profile is one `OpenedVault` object (files, work folder, key), whoever opened it: the window (`App._sealed`) or tabs (`OtherProfile.Vault`).
      A second one for the same profile is not created (exception, `OpenFilesAsync` gives null). The end is always the same, `ProfileSealing.Start`: whoever calls first seals, a repeated call does nothing. So exit simply
      goes over `OpenedVault.All` and waits for `PendingIds`. Tabs have no separate order or marks: folder, watchdog and recovery are the same as in item 61, each folder has its own watchdog.
      - Opening: `OtherProfiles.UnlockAsync`: password, decryption inside `RunAloneAsync`, the engine immediately waits for unpacking. `Enter` lets into a password-protected profile only while it is decrypted.
      - Tab → window: `OtherProfiles.Take` hands over the whole `OpenedVault`, the password is not asked, unpacking is not repeated; the old engine exits with the tabs, the new one in the same folder waits for it. Until handover to the window,
        `SwitchAsync` is responsible for the profile (finally closes the tabs and seals).
      - Window → tab and "closed, opened again": ordinary password opening, the data waits for the previous session to be written, unpacking for sealing.
      - Engine crashed: a new `OtherProfile` takes the `OpenedVault` from the former; more than three times: tabs are closed, the profile is sealed.
      - A file is downloading: the profile stays decrypted until the download ends, although there are no tabs.
      - Nothing is written outside: `OtherProfileTabs.CanRemember` covers neither `WindowState` nor "closed tabs"; site sound lives in memory (`ProfilePageStore._muted`); "Always open" for application links is not offered; notifications only into its files,
        after sealing they are dropped; the log is `PrivateJournal.OpenedInTab`, and if there are several password-protected profiles, without details. A star bookmark is written into the window's profile, as for other foreign tabs: the person does it himself.
73. **Connecting a page, opening progress and engine background work** (`EngineHost.AttachAsync`, `src/Core/OpenProgress.cs`, `src/Core/EngineSettings.cs`; probes 26.12.2026).
    - **`Parent` of a just added page is null** until the window is laid out for the first time (`Loaded` arrives ~5 ms after showing). Before, it was taken to mean the page was closed, and the connection was silently cancelled: if the engine
      environment was ready before the first layout (fast incognito since 2.0.160), the start page stayed black and the log had nothing. Now a closed page says so itself (`PageView.Gone`; `PageView.Close` hides
      `WebView2.Close`, so keep pages in variables of type `PageView`), and connection waits for `Loaded`. It arrives for a `Collapsed` one too, and in a window never shown. `EnsureCoreWebView2Async` itself works before `Loaded` too.
    - If it did not connect within 20 s or failed with an error: a log entry and a second attempt, then an exception and text in place of the page. A cancellation on a live page (`LeftAlone`) is an error too and is logged.
    - The extension bridge is sometimes the engine's only page, so the process number is taken from it too (`TrackAsync`). Without it `ExitedAsync` did not wait for the engine ("exited" in 9–12 ms); the incognito folder was still saved by `lockfile`: its deletion waits for it separately.
    - **Opening progress** (`MainWindow.StartOpening`): data, engine, extensions (incognito only, the start page waits for them), page. The bar stands on completed steps, within a step only unpacking moves. The caption appears 0.3 s after the start
      (unpacking: at once) and is removed when the window's first page has something to show.
    - **The `background` extension permission** turns on Chromium's "background mode": the engine lives after all pages and the program itself are closed (probe: more than 35 s; the next launch connects to the same one), and Windows shows "A new background
      app was added". This concerned the ordinary and password-protected profile just like incognito: a password folder could not be sealed. So the permission is removed from the copy (`ExtensionPackage.DropBackground`: at installation, for previously installed ones
      in `UpgradeShims`, only such a copy is rewritten, id and data stay), and `background_mode.enabled=false` is appended to each folder's `Local State` before the engine starts (`EngineSettings`; the rest does not change: the cookie key is there).
      The engine exits in ~0.3 s, what was written right before closing is in place.

74. **The background under a page is white, as in Chrome (`EngineHost.AttachAsync`).** A site that sets no background (Avito, krepcom.ru) counts on white:
    with a dark `DefaultBackgroundColor` it has dark text on dark. The base is dark only until the site's data arrives, and under the error page; in `ContentLoading` it
    becomes white. Probe (engine 157, dark theme, screen point color every ~2 ms): until the page's first frame Chromium holds `#121212`, so dark sites
    do not flash white, even with slow styles; to a page with `color-scheme: dark` it gives `#121212` itself. No need to bring back a dark base "against flashes".

75. **Translations** (`src/Core/Localization`, `src/Locales/`; rules: `docs/LOCALIZATION.md`).
    - The language is read at the first access to `L` and does not change until restart: texts in `static readonly`, the tablo description (`TabloPage.Panel`) and page scripts rely on it.
    - The choice is in `Store.Dir\language.txt`, not in `config.json`: needed before settings are read and must not sync.
    - `Program.Restart` starts a new copy with `--restart`: it waits for the former's mutex (up to 60 s) and its engine, and the former closes by the usual `ExitApp`.
    - Settings sections and the parts of "Start page" open by identifiers (`OpenSettings("site_data")`, `id` in `panel.js`), kinds in the sync journal and reasons of download
      errors are stored as identifiers; old entries with Russian names are read (`SyncReport.OldKinds`, `DownloadRecord.ErrorText`).
    - WinUI's own standard labels (input field menus) ship only in Russian and English (`LayoutLanguages` in `src/Layout.targets`) and follow the Windows language.
76. **A hung WebView2 and an "ownerless" engine folder** (`src/Core/EngineFolders.cs`, `EngineHost`, 2.0.178). The cases were found by reading code, not observed live.
    - While a page is connecting there is no engine process or `lockfile` yet, and by the disk the folder looks free. `EngineHost.Opening()` marks such a folder in `EngineFolders`, and before sealing, encryption,
      deletion ask only `EngineFolders.WaitReleased`, not `lockfile` directly. If not resolved in the allotted time, the folder is not sealed (`ProfileSealing.Failed`), the archive stays the former one, the profile cannot be opened;
      if WebView2 answered, it is sealed by itself (`SealLaterAsync`); if the program closed, by the watchdog.
    - Creating an environment takes no more than 30 s (`StartLimit`; unpacking and waiting for the former engine are not counted): a log entry, an error on the tab, once the window "The browser engine isn’t working".
    - A page is configured by `SetUp` inside the connection itself, not after the wait: one connected after timeouts also gets an engine window owner, the error page and crash tracking.
    - `BackgroundProfiles.StopAsync` waits 10 s for a starting page; a late one closes itself.
    - The watchdog reads the list of work folders once, before waiting (`ProfileRecovery.SealThese`), and takes it only if the freshest is its own. It handles older ones together with it:
      left alone, an old one would be put over the fresh one at the next launch.
    - `RemoveTab` goes through `Steps.Each`: an error of one step goes to the log, the others are done. The tab's departure comes last, sealing of a password-protected profile depends on it.
77. **Another profile's window** (`MainWindow.ProfileWindow.cs`, `src/Core/ProfileWindows.cs`, 2.0.179).
    - Whose window it is: `_owner`: null is ordinary (`IsRegular`), otherwise incognito (`IsIncognito`) or another profile (`IsOther`). What belongs to the open profile (saving, apps, frame) asks
      `IsRegular`, not `!IsIncognito`. The window's apps are `AppsHere`, not `Apps.All`.
    - `_seat` is the window's own place with the owner: the window holds the profile even without tabs. `OnSecondaryClosed` releases it through `Steps.Each`, whatever failed before. After an engine crash the window enters the new owner before leaving the former (`MoveToSession`).
    - A foreign tab does not get here: `TabMoves.CanJoin` and `Accepts` (also the same `TabContext`). Asked to open a foreign one, it opens in an ordinary window (`OpenInOtherProfile`, `OpenInIncognitoTab`).
    - The profile is made the main one: `OpenAnyAsync` after `Release` calls `HandOverWindows`: windows close, tabs and placements wait in memory (`WindowHandover`), `RestoreWindows` opens them as ordinary ones. They are not given to another profile;
      the remainder of a profile without a password goes into Ctrl+Shift+T, with a password it is dropped.
    - `CloseTabsOf` closes the owner's windows first, then tabs. `CloseWindows` first shows the main window hidden by the cross: otherwise the program would close along with the last visible one.
    - Tablo edits are saved only by a page of the open profile (`TabloPage.Attach(keeps:)`): another profile's engine has its former tiles in `localStorage`, and the page would carry them into a foreign profile.
    - **Bookmarks** are `MainWindow.BookmarksHere`, icons come from that profile's files without a shared cache (`TabContext.IconForAsync`). Tablo search looks in the bookmarks of its page's profile. Import from a browser stays in the settings,
      about the open profile. After an engine crash the store is a new one: `WatchBookmarks`.
    - **Extensions** are `MainWindow.ExtensionsHere`: buttons, the manager, the "About" card and the Chrome Web Store act on that profile. Its environment (`ProfileExtensions.Start`) starts once, after the first start page, and stops first in
      `OtherProfile.CloseData`: the bridge page would hold the engine, and a password folder could not be sealed. Pinned icons show earlier, from `profile.json`. No incognito checkbox: incognito takes extensions from the open profile.
    - **Notifications**: the bell shows `OtherProfile.Notifications`, the history of that profile. While its data is read, that list is the whole history and `ClosedNotifications` writes it whole; while it is being read, nothing is written
      (new ones wait and join after). "Do not disturb" is shared. A click on an app's entry opens its site in a tab: that profile's apps do not run here.
    - **Sync** is one for all profiles: the button, the ring around the avatar and the menu item are the same as in an ordinary window (`!IsIncognito`, not `IsRegular`).
    - History is `OtherProfile.History`; until it is read the panel waits (`WhenReadAsync`). Closed tabs of a password-protected profile are remembered only by its window, in memory.
    - A profile's own menu is `Look.MenuItem.Context` (`WireContext`): by a right click or when the mouse stays on the item for a second, pressed or not. The profile menu stays open: the second one is
      shown like a submenu (`ShowNext`: `Transient`, the parent let through its click layer), otherwise WinUI closes the first. The release after a long press does not choose the item.

78. **Search for incognito traces** (stage 16; numbers and conditions are in the deleted journal, see the start of the file).
    - The probe is a windowless program with its own data folder: a WebView2 page with parent `HWND_MESSAGE`; folders, template and cleanup are real (`IncognitoFolders`, `IncognitoTemplate`, `ZoneMark` from `Core`; an assembly named
      `MyBrowser.Tests` sees `Store.TestRoot`). The site is `../MyBrowserAndroid/tools/incognito_check/server.py`, with a random mark in the address. Next to it an ordinary profile with its own mark: if that is not found, the search itself does not work.
    - Search for the whole mark and its halves (LevelDB compression cuts repeats), in UTF-8, UTF-16 and base64, inside gzip and zlib, in file names and the `Zone.Identifier` stream. Files held by the engine are read only after it exits.
    - Private mode does not write the mark to disk during operation either, except downloaded files. A temporary folder does (under EFS) and is deleted with the session; if the engine crashed, `CleanUp` removes it at startup.
    - The temporary log `debug-input.log` no longer exists (2.0.180); a file from earlier versions may lie in `Store.Dir`, it is not part of export.

79. **Additional fixes of the incognito plan** (stage 17, 2.0.181).
    - **Tablo starter set** is `src/Core/TabloDefaults.cs`, the sets are `sets` in `src/Assets/tablo/panel.js`: `ru` has its own, `*` is for all other languages; a new language needs no code. It is written into `tablo/settings.json` at profile creation if the language is not Russian
      (`TabloPage.Start`). **No file means the Russian set**, in any language: this way a language change does not change an existing profile's tiles and sends nothing to the cloud. An untouched set (no `clock` key) at the first sync with a cloud
      where this profile already exists is deleted before reconciliation (`SyncEngine`), otherwise it would overwrite the tiles of other devices.
    - **Clock**: `L.Is24Hour`: Russian is always 24, others follow Windows; the page gets `data-clock` on `#mb-texts`. In the 12-hour form there is no AM/PM: the clock font has only digits.
    - **A page connected after a timeout**: `PageView.Connected` (at the end of `EngineHost.SetUp`) and `PageView.LoadWhenLate` (`src/Core/LatePage.cs` decides): the address opens, tabs and the start page have the error removed (`MainWindow.LoadWhenLate`),
      for an app (`Site.LoadAsync`, 2.0.183) the site appears instead of an empty page, in a popup, a separate window or a hidden popup, wherever the page is by then. Only if we were waiting for the connection and nothing was subscribed to the page yet.
      It does not open a closed, unloaded page or a page of a closed profile, and does not hold the engine folder by waiting. Site windows, video and extension pages: item 80; background apps (`BackgroundProfiles`) wait without limit.
    - **A page closed before connection** (probe, 2.0.183): WinUI's `WebView2.Close()` on a not yet connected page tells the engine nothing; it creates it anyway, and it holds the process and folder although all other pages are closed. So
      `EngineHost.CreateCoreAsync` closes it a second time when it connects. Close only via `PageView`: `WebView2`'s `Close` is different, without `Gone`.
    - **Profile deletion**: the `<id>.deleted` mark stays while `EngineFolders.IsOpening`: a late engine would create the folder again, the next launch removes it.
    - **Profile files**: `FolderFiles.WriteChecked` takes a lock on the path (`JsonFiles.LockOf`) and retries up to 5 times if the file is busy.
    - **`Runtime.evaluate` in a departed page** gives `ArgumentException` (0x80070057), **before** `ContentLoading`. So `PageTranslation.Fail` waits a second: if a reset came, it is a cancellation; if not, the error goes to the log.
    - **Clipboard.** Our own items in incognito use `CopyBuffer.Set(…, incognito: true)`. Ctrl+C on a page is marked by WebView2 itself (`CanIncludeInClipboardHistory = 0`, `CanUploadToCloudClipboard = 0`), but only in an InPrivate profile; in `TempFolder` mode (extensions
      allowed in incognito) it is not. Checked by a probe. We do not intercept: we would have to repeat the engine's copying.
    - **Search** is `src/Core/SearchText.cs`: case, «ё» and the kind of apostrophe do not matter.

80. **Rare cases** (stage 18, 2.0.184).
    - **A site window whose page was late** (`MainWindow.OpenWhenLate`): the opener page was already told there is no window, the link (`window.opener`) cannot be restored. If the address is known, the window stays, says so and opens the address itself when the engine answers.
      Sign-in through such a window will not return to the site, and the window itself says so. There is no repeated request: the address had not been requested before the connection.
      An empty window, "picture in picture" and video are filled by the opener page: they close, and the browser window reports it (`SayNotOpened`).
    - **Extension windows and side panel** (`ExtensionPage.StartAsync`) wait and open by themselves: the address is enough for them. An icon popup closes: while not loaded it is invisible.
    - **Profile name and notifications** are merged separately: `ProfileRecords.Before` / `Edits` / `MergeFields`, `MainName.Retype`; rules: `docs/SYNC.md`, 5.1.
    - **Ctrl+C in incognito with extensions (`TempFolder`) is not marked, and this is left so.** The `copy` event on a page can be intercepted, but then we would have to write the clipboard ourselves: formatting and pictures would be lost, and for sites with their own
      format (Google Docs, Figma) their data; `navigator.clipboard` gives no event at all. Adding the mark to what is already copied is a race with the Windows history, which learns of new content by the same message.

81. **Self-update** (2.0.197): `src/Core/AppUpdates.cs` (finding, downloading, replacing), `Updater.cs` (when and with which windows), `DialogHost.Update.cs`; rules: `docs/RELEASE.md`.
    - The replacing is done by the new exe, started from its own unpacked folder: the running program cannot replace itself, and a separate updater would be a second exe.
    - A loaded library cannot be deleted but can be renamed on the same disk, so old files are moved into the working folder next to the exe.

82. **Glass** (`Glass.cs`, `PageGlass.cs`; settings `GlassPopups`, `GlassStrength`). No single backdrop sees everything, so there are three ways:
    - **A card inside the window** has two layers. The WinUI `CompositionBackdropBrush` blurs our interface but sees **black** instead of a WebView2 page. The page is blurred by a pane in the page's own tree, `Windows.UI.Composition`.
      `RootVisualTarget` of the composition controller is not a visual but a `ContentExternalOutputLink`, which is an `ICompositionTarget`. The order matters: first our container becomes the engine's target, then our root goes into the link;
      the other way round gives `UnauthorizedAccessException`. `ControllerCatch` catches the controller only if options are passed. Right after a page is created the engine leaves its place with a delay, and the second step gives the same exception:
      it is repeated (`Settle`), and if it never works the target is returned to the engine, otherwise the page stays empty. A page is wired only when the first popup opens over it (no frame is lost), and stays so: the way back blinks.
      **Before a page leaves its window** call `PageGlass.Leave`: while our root is in the link, WinUI cannot give the page a place in another window ("access is denied", "class not registered") and it stays empty. On failure the page goes into `Failed`, one log line, the card works without the page blur.
      A page must be closed through `PageView.Close`, not through a `WebView2` variable: the base method does not tell `PageGlass`, and it logged 0x8007139F (the engine side is already closed) for the start page at every exit or replacement.
    - **Menus and flyouts** (`Glass.Dress`) are separate windows: a `SystemBackdrop` with `CreateBackdropBrush()` sees the page, other windows and the desktop. `CreateHostBackdropBrush` gives black, Acrylic turns solid when transparency is off in Windows.
    - **Our see-through windows** (`WindowGlass`: notifications): a WinUIEx backdrop with a mask of the card's shape.
    - **Opacity on a group** with a backdrop sprite breaks the blur: opacity goes on the sprite, only the offset on the group. So cards are animated through `Motion`, which passes both on (`FollowOpacity`, `FollowShift`).
    - **The shadow must be hollow**, otherwise it darkens the glass. The clip with a hole sits on a container around the shadow sprite: on the sprite itself it removes the shadow altogether.
    - **No border** while the setting is on (`Glass.Edge`): the background must fill its place (`BackgroundSizing.OuterBorderEdge` or zero thickness), or a light line of bare blur stays.
    - **A card over another card** becomes solid, or the text of the lower one shows through. Tooltips, the edge panel (own transparency) and popups that are web pages are not glass.
    - A new popup over the interface: `Glass.Attach` for a card, `Glass.Dress` for a flyout, colors through `Glass.Veil` and `Look.PopupMuted`. Tablo gets `glass` from `TabloPage` and uses `backdrop-filter`.
    - Checked at 100 % scale only: the panes take physical pixels, multiplied by `RasterizationScale`.

83. **Downloads without a "completed" event** (`Downloads.LookAsync`, `src/Core/DownloadWatch.cs`, `ExtensionRuntime.ReceiveAsync`).
    - **`chrome.downloads.download` returns the number at once**, as in Chrome, and the file is downloaded in the background into `<name>.part`; `search` and `onChanged` tell the state. When the number came only at the end,
      VKSaver on audiovk.com gave up after 15 seconds and the site slipped in a short "how to install the extension" video instead, while the real file was downloading invisibly.
      Such a download is an ordinary row in the list, but cannot be paused (`CanPause`); `Stop` cancels it, `Restart` repeats it with the same headers and name.
    - **A page closed during its download**: the engine downloads the file to the end, but `DownloadOperation` sends no more events and throws on `Cancel` (checked with a separate probe). "Download again" closes its tab at once, so this is common.
      After 3 seconds of silence the size is taken from the file. The end is the `Zone.Identifier` mark: the engine puts it only when it has finished with the file.
    - **All bytes are there, but the engine never finishes** (seen with that short video; the cause in the engine is not found, the probe did not reproduce it): no mark, the state stays `InProgress`, and cancelling deletes the file.
      A media file is taken over after 8 seconds (`TakeOverAsync`). Other types only show "finishing…": the engine may be waiting for a security check, and that must not be skipped.

84. **Engine flags** (`browser://flags`, `chrome://flags` → `edge://flags`, `UrlUtil.IsFlags`; probe on a separate folder, engine 157).
    - The page works in WebView2, the choice is saved in the folder's `Local State` (`browser.enabled_labs_experiments`) and works from the next engine start. So flags are per profile and are not kept in incognito.
    - **Its "Restart" button does nothing**, so settings have our own ("Browser features", `FlagsRow`). `edge://version` does not open at all.
    - `chrome.webview` does not exist on this page: our page scripts and script shortcuts do not work there.

85. **Every notification goes through `Notifier`; the engine's questions are ours.**
    - Tabs, page windows and extension pages: `OnPageNotification` → `PostNotification` picks the history (the open profile's, another profile's, none for incognito). Extension notifications go there too; an update replaces the previous one by `NotificationRecord.Key`.
    - The engine's `NotificationReceived` covers only ordinary notifications. `registration.showNotification` called by a page is turned into an ordinary one (`NotifyScripts.Persistent`); what a service worker shows by itself cannot be caught.
    - `UiSettings.NotifyHistory` off: `Notifier.Show` and `ClosedNotifications.Add` do not remember.
    - **Permission** (`NotifyPermission`): the engine acts by the answer in its own profile. Its own question saved "Block" forever and there was no place to change it (`edge://settings` opens our settings), so Google Calendar said "notifications are blocked by your browser".
      A question closed without an answer is `Deny` with `SavesInProfile = false`; `Default` would show the engine's question. Settings read and change the list through `CoreWebView2Profile`.
    - **The answers are synced** (2.0.213, `src/Core/NotifySites.cs`, records `ns/`, `docs/SYNC.md` 5.2). The engine's copy cannot be synced, so `ProfileData.NotifySites` is the main one and `NotifyPermission.ApplyAsync` brings the engine to it:
      once per `TabContext` when its first page connects, and when answers arrive. What only the engine has is added to the data (answers from before 2.0.213).
    - **Location, microphone, camera and the like** (`SitePermission`) are asked about by a small card in the top left corner of the page (`SitePermissionCard`), not by a dialog: the user wants to keep using the page meanwhile.
      The card is a neighbor of the page in its panel, so code that goes through the children of a page container must not take it for a page. "Allow" and "Block" are saved only by the engine (`SavesInProfile`), they belong to the device and are not synced (the user's decision). The "Site permissions" settings section (`SettingsPage.SitePermissions.cs`) lists them together with
      the answers about notifications; setting `Default` makes the engine forget an answer and ask again. Notification answers are only changed there, not reset: in sync they are never deleted. "Only this time" and a closed question
      are remembered by us, per page. Autoplay and motion sensors are left to the engine: it decides without a question.
    - **Sign-in by HTTP** (`SiteSignIn`, 401/407): with neither name nor password in `Response` the engine shows its own window, so an empty form is not sent.
    - **`alert()` stays a dialog** (the user's decision): it stops the page until answered, and turning it into a notification could lose an important message. Google Calendar reminds by `alert()` when "Alerts" is chosen in its settings, and by a notification with "Desktop notifications".

86. **"Ask Google Lens" and the panel on the right** (`MainWindow.SidePanel.cs`).
    - Lens has no public API. The shot is sent with the form Chrome uses (`ImageSearch.GoogleUpload`, the same as image search) as a navigation of the panel's page, so Google's cookies and sign-in work.
      The answer is `google.com/search?vsrid=…&udm=26&lns_mode=un`: the picture is already attached to the question field. From a clean engine folder Google may ask for a captcha first.
    - Tried and put aside (the user's decision, 31.12.2026): AI Mode (`google.com/search?udm=50`) takes a picture by a synthetic `paste` event with a `File` in `DataTransfer` on its `textarea`, without the clipboard and
      without a sign-in, and waits for the question instead of answering at once.
    - `AreaPicker` lies over the page in the same `Panel` (like `QrHighlight`), so it is not in the shot. The shot is taken when the mouse is released, of the visible part and without `clip` (item 50), and is cut by fractions of the page size:
      neither the screen scale nor the page zoom matters.
    - A found site opens in a tab (`ImageSearch.LeavesLens`). Everything during a sign-in stays in the panel: `accounts.youtube.com`, a company's sign-in site.
    - One panel per window, `ShowSide` closes the previous one. It takes room by the right margin of `_content`, not by a grid column: many layers span the two existing columns. It lies right above `_content`,
      so toolbar windows and dialogs open over it. Extensions' `chrome.sidePanel` used to cover the page, now it is placed the same way. The width is shared (`ExtSidePanelWidth`).
    - It looks like a second page, not a window: no frame, up to the window edge. Lens has no title (the user's decision), its strip with the cross is painted with the background of the Google page (`PageBackground`); the cross is not put
      over the page, the account picture is there. An extension's panel keeps its icon and name.

87. **"Download audio and video" in the page menu** (`src/Core/Media`, `PageMedia`, `PageMediaMenu`, `MediaDownloads`).
    - **Deliberately a minimum** (the user's decision, 01.01.2027): whole files and links of online radio. YouTube, HLS/DASH recordings, yt-dlp, ffmpeg and code for particular sites were discussed and rejected:
      it would have to be repaired all the time. Do not add code for a site here.
    - **How a file is told from a piece of a stream:** by `Sec-Fetch-Dest` of the request. A player asking by itself sends `audio` / `video` and gets a whole file or a radio; pieces for MSE are fetched by a script (`empty`).
      `WebResourceResponseReceived` gives these headers, also for `new Audio()` outside the page, for frames of other sites and for an endless answer at once (probe, engine 159; 500 answers cost 16 ms).
      Radio: sound without a length and without ranges, `icy-*` headers, or a live HLS playlist without a picture (only its link is copied).
      `icy-*` outweighs everything: Radio Paradise answers a request for one byte as a file of 1 GB.
    - The page is asked only when the menu opens (`MediaFinder.Script`, reads only): length, name, cover. A video frame of another site is not given to a canvas, so it is cut out of a page shot (`AreaShot`).
    - An answer from the engine's cache comes to `WebResourceResponseReceived` **without headers** (neither type nor size): on a second visit to YouTube its interface sounds of 6 KB looked like files.
      Therefore rows without a size and a length are asked from the server before they are shown (`MediaFinder.Unknown` / `Learn`).
    - HLS radio: the codecs in the list of qualities tell that there is no picture. Often they are not named (or there is no such list): then it is a radio if no player of the page shows a stream with a picture (`MediaFrame.Picture`).
      The text of a playlist is taken from the engine, and if it did not keep it, asked from the server.
    - **`WebResourceResponseReceived` is silent in a page opened by a link.** If the subscription is made before the page is given to `e.NewWindow` (that is how our tabs are made), the event never comes in it, later navigations included, and there is no error.
      Found by bisection (engine 159): 0 answers against 146; subscribing again in `NavigationStarting` brings it back (`PageMedia.Attach`). `WebResourceRequested` with a filter is not affected. Radios of four sites were missed because of this,
      while a probe that opened the address itself saw them: **check a page event also in a page opened through `window.open`.**
    - In case the event is silent for another reason, there are two more sources, asked when the menu opens: what the page remembers as loaded (`performance`, `MediaFrame.Loaded`, `MediaFinder.Missed`)
      and, if there is a sound and nothing explains it, players outside the page (`Runtime.queryObjects`, `PageMedia.OutsideAsync`). Check changes here with the event switched off.
    - A server of HLS radio refuses the address of a quality given to another listener: take it from the list we have asked ourselves (`PageMedia.ReadMissedAsync`).
      A playlist may be moved (302): addresses inside it are counted from the final address, otherwise 404 (radiopotok.online/record).
    - A miss is recorded: the page sounds but nothing is found → a line in `errors.log` with counts, without addresses (`PageMedia.FindAsync`). Look there first. Before changing anything, check the site in a separate engine window:
      on 01.01.2027 two radios that the user did not see were recognized there at once.
    - A radio is known only after it was switched on: until then the page requests nothing, and links in the page's own text are not guessed (radiopotok.ru has a dozen of other stations there).
    - **The engine downloads, not `HttpClient`.** Cloudflare refuses (403) a program that calls itself Chrome, while the engine gets the same file. A hidden page of the same owner opens the address, and
      `Fetch.continueResponse` adds `Content-Disposition: attachment` with our name: an ordinary download starts (pause, "Save as", the incognito mark). One page per download: after an endless answer the same page opens nothing more.
      The page lives until the download ends (`DownloadRecord.Release`), otherwise the engine goes silent (item 83).
    - The small request for a size or a cover (`MediaRequest`) is ours and does not call itself a browser: then it is not refused.
    - **Rows that do not close the menu:** `MenuFlyoutItem` closes it on any press, so a row lives in a `MenuFlyoutSeparator` with an empty template. Scrolling works, arrow keys do not reach the rows.
    - "Download again" after a restart of the program opens the file in a tab: the hidden page's way is remembered only while the program runs.

88. **Power saving mode** (`EcoMode`, `UiSettings.EcoMode`; section "eco" in settings, an item of the profile and tablo menus). One switch for battery and memory (the user's decision, 02.01.2027), not synced.
    The leaf is green when the mode is on and like the other icons when it is off, in the settings list and in the menu; the list also says on or off.
    - Rules are in `Core/TabSleep.cs`, the work in `MainWindow.Sleep.cs` (a timer of 30 s, runs only while the mode is on). Hidden for 5 min: `TrySuspendAsync` and `MemoryUsageTargetLevel.Low`; 30 min (or 6 when the memory
      is 88% full): unloaded, the tab becomes like a restored one (`PendingUrl`, a new empty `PageView`).
    - WebView2 cannot hand over the history and `sessionStorage` of a page: after unloading, "Back" starts over.
    - A tab is unloaded only if the engine has put it to sleep: it refuses for calls and recording. Typed text (`__mbTyped`, a script in every tab, as the mode may be turned on later) and `window.opener` forbid unloading.
      Only tabs of the open profile are unloaded: the engine of incognito or of another profile ends with its last page, and incognito sign-ins with it.
    - Awake: sound, a window opened by the page, `EcoExcept`, sites allowed to notify. In apps the permission is always "granted", so an app counts as notifying once its page asks about the permission (`notifies`, `NotifyScripts`).
      Apps with "stay in memory" or "load right away" never sleep; apps are not unloaded.
    - The active tab of a minimized window does not sleep. Scripts are not asked of a sleeping page: it does not answer. Showing a page wakes it (`Activate` → `Wake`).
    - Besides: sync every 10 min (`SyncHub.EveryEco`, own changes at once), `BackgroundProfiles` stopped, auto-reload only in the open tab, the edge panel looks for the cursor 4 times a second instead of 10, no glass and no `FocusWave`.
    - The engine arguments (`--disable-background-timer-throttling`…) are left alone: they would need a restart, and a sleeping page does not run anyway.

## What remains different from the WPF version

The comparison with the old version is closed. Small things deliberately left as they are (can be revisited if they start to bother):

- The wait cursor is not shown when switching and encrypting a profile.
- Address bar suggestions slide out with a 10 px shift, not the full height from under the bar.
- Keyboard shortcuts do not work when focus is in an embedded frame (iframe), in a PDF or on an error page: keys are caught by a script of the top page only.
- The icon of a history entry is by site, not by the page itself; icons from apps are not saved into history.
- The gear on a notification expands "Do not disturb" inside the window, not as a drop-down menu; a notification history row is one picture on the left.
- The edge panel animation uses a composition curve, not a spring (if the cursor leaves and returns, the motion may jerk slightly).
- A popup placement from very old versions (in pixels) is not read: the popup is placed by layout.
- A question window over an open bookmarks folder: the folder stays under the dimming rather than being hidden.
