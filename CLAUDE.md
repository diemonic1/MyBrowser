# MyBrowser

A WinUI 3 (.NET 9) + WebView2 browser with pinned site apps.

## Vocabulary

The user and the code use the same words; the full vocabulary is in the comment at the start of `src/Core/Models.cs`. Briefly:

- **App** (приложение): a pinned site (`PinnedSite`). Main ones are shown on the panels, extra ones (`IsExtra`) are behind the "⋯" button.
- **Sidebar** (боковая панель), the sidebar in the browser: the strip with apps on the left of the browser window (`MainWindow`, `Sidebar`).
- **Edge panel** (всплывающая панель): a panel with apps at the screen edge (`EdgePanel`, managed by `EdgeController`).
- **App popup** (попап приложения): the window in which an app opens (`ServicePopup`); size and position are remembered separately for opening from the sidebar and from the edge panel (`PopupSource`).
- **Separate window** (отдельное окно): the "Separate window" popup layout (`AppWindow`), remembers its own position (`PinnedSite.Window`).
- **Tab** (вкладка): an ordinary browser tab (`BrowserTab`); the start tab is not drawn as a tab.
- **Tablo** (табло): the built-in start page (`TabloPage`, `src/Assets/tablo`): clock, search, tiles, wallpaper. Shown if no other address is set in settings; its settings are stored in the profile.
- **Notification** (уведомление): a Windows popup window from a site (`ToastWindow`, `Notifier`).
- **Profile** (профиль): its own set of apps, tabs, bookmarks, history, notifications and its own browser engine (`ProfileInfo`, `MainWindow.Profiles.cs`). Interface and panel settings are shared. Each has its own color: chosen or computed from the id (`ProfileColor`). A password-protected profile is stored only encrypted (`ProfileVault`), and while open it lives in the work folder `Profiles\w-*`.
- **Profile color** (цвет профиля): chosen with the palette or, until chosen, a constant one from a set by profile id; it is synced (`pcolor/<id>`).
- **Incognito** (инкогнито): a mode that leaves nothing behind: one session for all windows and tabs (`IncognitoSession`), when the last one is closed the engine folder is deleted. The icon is a smiling mask (`IncognitoMask`), tab outline `#554AD9`, badge circle `#422FCB`. Extensions only with the "Allow in Incognito mode" checkbox.
- **Page owner** (владелец страницы): the open profile, another profile or incognito (`TabContext`, `PageStore`): that is where the page writes history, icons and downloads.
- **Special tab** (особая вкладка): a tab whose owner is not the window's owner: incognito or another profile in an ordinary window. A mask or an avatar peeks out from behind the site icon, with an outline around or a stripe below (`src/Core/SpecialTab.cs`, `TabOwnerFrame`).
- **Other profile's window** (окно другого профиля): a separate window where everything belongs to a profile that is not currently open in the program (`MainWindow.ProfileWindow.cs`, `OtherProfile`).
- **History** (история): visited pages of the profile (`BrowsingHistory`), the button under notifications on the sidebar.
- **Extension** (расширение): a Chrome extension (the `src/Extensions` and `src/Core/Extensions` folders). Files are shared by all profiles (the library `Store.Dir\extensions`, `ExtensionLibrary`), while on/off, pinned and extension data are per profile (`ProfileData.Extensions`). APIs missing in WebView2 (tabs, icon, popups, downloads, notifications) are provided by the `src/Core/Extensions/Bridge` bridge and `ExtensionRuntime`.
- **Page translation** (перевод страницы): the "Translate" button between the address bar and the extensions (`PageTranslation`, `src/Core/Translation`); visible if the page is not in the system language, the arrow chooses the target language.
- **Side panel** (панель справа): a panel on the right of the page that makes the page narrower: Google Lens (`LensPanel`) or an extension's `chrome.sidePanel` (`ExtensionPage`); one per window (`MainWindow.SidePanel.cs`). Not the sidebar.
- **Ask Google Lens** (спросить Google Lens): a page menu item: select an area with the mouse (`AreaPicker`), its shot (`AreaShot`) opens in Google Lens in the side panel.
- **Download audio and video** (скачать аудио и видео): a page menu item with a list of whole media files and online radio found on the page (`PageMedia`, `PageMediaMenu`): a file is downloaded, a radio's link is copied. Nothing for particular sites, YouTube is deliberately not supported.
- **Extension manager** (менеджер расширений): the built-in extension list behind the button to the right of the address bar (`ExtensionsManagerPopup`); it is not an extension itself. "Professional" and "Compact" views. The switch in the header temporarily disables all extensions and restores them as they were (`ProfileData.ExtensionsPaused`).
- **Pinned extensions** (закреплённые расширения): icons to the left of the manager button (up to 10, order by dragging).
- **Power saving mode** (экономичный режим): one switch that saves battery and memory (`EcoMode`): hidden tabs fall asleep and are unloaded, background work is rarer. Each device has its own. The icon is a leaf, green when on.
- **Sync** (синхронизация): the same profiles, apps, bookmarks, history and settings on all devices through the user's S3 storage (`src/Core/Sync`, `SyncHub`, the "Sync" settings section, the icon on the sidebar). Each device writes only its own folder in the cloud and reads the others'; data is encrypted with the sync password before sending. The protocol for all clients (and the future Android one) is `docs/SYNC.md`, the implementation in this program is in `docs/ARCHITECTURE.md`. The former bookmark sync through an extension has been removed, import from a browser remains.

## Repository layout

- The root holds only the scripts, the agents' rules and folders: the program is in `src/`, the tests in `tests/`. Do not add source files to the root.
- `src/` is the **WinUI 3** program (`src/MyBrowser.csproj`, Windows App SDK, without MSIX). Its files are in folders by topic (`MainWindow`, `Tabs`, `Pages`, `Apps`…; what is where: `docs/ARCHITECTURE.md`, "Folders").
  Put a new file into the fitting folder; the namespace stays `MyBrowser.Next` whatever the folder. How the program is built, interface rules and what experiments revealed: `docs/ARCHITECTURE.md`.
- `src/Core/` (`MyBrowser.Core.csproj`): everything without an interface (models, settings, profiles, bookmarks, history, data transfer, extension library).
  `Core` must not reference WPF, WinUI or WebView2; whatever depends on the interface goes through `src/Core/Platform.cs`.
- `Legacy/`: the old WPF version: kept in git for comparison ("how it used to be"), not part of the build (see `Legacy/README.md`). Do not add anything new there.
- `run-tests.ps1`, `tests/UnitTests/`: ordinary logic tests (no network, on temporary folders, ~20 s). For a change in `Core`, run them before `release.ps1`; for new logic, add a check.
- `check-services.ps1`, `tests/Services/`: a live check of external services (translation, suggestions, weather…): what broke and why. For a new binding to a service, add it to `tests/Services/Checks.cs`.
- `tools/screenshots/make-screenshots.bat`, `src/Demo/`: takes the pictures of `screenshots/` by itself, on invented data and in English (`docs/ARCHITECTURE.md`, "Screenshots"). After a visible change of the screens shown there, run it again.
- `src/Locales/`: the program's texts by language. **No text for humans in code, only a key** (`L.T("…")`); the rules are in `docs/LOCALIZATION.md`.
- `docs/LAUNCH.md`: `MyBrowser.exe` launch commands with examples (window layout across monitors).
- `src/Assets/`: pictures and sounds, shared.

## Work

- **After any change run `release.ps1` at once**: it closes the program the regular way, builds a release into `publish` and launches it on the user's real data. Details are in `AGENTS.md` (must read).
- Do not drive the live app with the cursor and screenshots; in the reply, list what to check.
- All apps and tabs of one profile use one WebView2 profile (`main`) in its folder, so that sign-in works everywhere. Each browser profile has its own engine folder (`ProfileStore.PlainWebDir`).
- Keep all user data only in `Store.Dir` (%APPDATA%\MyBrowser: shared settings; profile data is in `profiles\<id>`) or `Store.WebDataDir` (%LOCALAPPDATA%\MyBrowser: the WebView2 profile). Then it gets into export/import by itself (`DataTransfer`). Caches go into the exclusion list `DataTransfer.SkipDirs`.
- Do not launch the program directly from your own shell and do not close it forcibly: only through `release.ps1` / `--exit` (reasons are in `AGENTS.md`).
- Having finished a change, commit and push, together with the built `publish/MyBrowser.exe` (rules are in `AGENTS.md`). Add anything new about how the program is built or what experiments revealed to `docs/ARCHITECTURE.md`: the user clears the context between sessions.
- Publishing a release for self-update (`publish-release.ps1`): only at the user's direct request, with `-Notes` if the user wants a description (always in English); rules and how updating works: `docs/RELEASE.md`.

@AGENTS.md
