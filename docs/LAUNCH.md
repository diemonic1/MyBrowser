# MyBrowser launch commands

Commands are appended after the path to `MyBrowser.exe`: in a shortcut (Properties → "Target"), in a `.bat` file, in Task Scheduler or in a terminal.
If the program is already running, the command is passed to it; a second instance does not appear.

Launching without commands restores all windows from last time: on the same monitors and with the same tabs. Launching with `--window`, `--on-monitor`, `--monitor`,
`--window-per-monitor` or addresses opens only what is specified: previous windows and tabs are not restored (the last 25 tabs can be opened
with Ctrl+Shift+T until the program is closed). A link opened from another program and "New window" on the taskbar are an ordinary launch: the windows come back.

## Your own window layout: `--window`

```
MyBrowser.exe --window [monitor] [address] [address…]  --window [monitor] [address…]  …
```

Each `--window` is one browser window. After it come the monitor number and the addresses to open as tabs in that window (the first one will be on screen).
Without addresses the window is empty: with the start page.

A link on monitor 1, an empty window on monitor 2:

```
MyBrowser.exe --window 1 https://ya.ru --window 2
```

An empty window on the primary monitor, a link on the second (if the second is to the left of the primary, use `--window 1`):

```
MyBrowser.exe --window primary --window 2 https://ya.ru
```

Two tabs on the primary monitor, mail on the third:

```
MyBrowser.exe --window primary https://github.com https://ya.ru --window 3 https://mail.google.com
```

**Monitors** are numbered left to right, 1 is the leftmost (the same as in the "Where to open the browser window" setting); `primary` or `0` is the primary one.
If there is no monitor with that number, the window opens on the primary one. If no number is given, in the usual place. Windows with a specified monitor open maximized.

`.html` and `.htm` **files** from disk are specified the same way as addresses: `MyBrowser.exe "C:\My pages\page.html"`.

**Addresses** are `http` and `https`, `https://` may be omitted (`ya.ru`). Put an address with `&` or spaces in quotes: `"https://site.ru/?a=1&b=2"`.
In a `.bat` file the `%` sign in an address is written twice: `%%`.

**What happens to open windows and tabs:**

- Browser windows already on screen stay as they are; the layout opens as new windows.
- If the program is not running or all windows are in the tray, one of the layout windows becomes the main browser window: the first one that has addresses
  (if none has addresses, simply the first). If the program was in the tray, the main window keeps its tabs.

**Incognito and other profiles.** The commands open ordinary windows of the open profile: addresses and links from other programs go neither to incognito nor to another profile's window. There is no command for incognito.
After a launch, incognito windows and separate windows of other profiles are not restored. `--exit` closes them without questions; unfinished incognito downloads are cancelled.

## Tabs in the window on a given monitor: `--on-monitor`

```
MyBrowser.exe --on-monitor 2 https://ya.ru https://github.com
```

If monitor 2 already has a browser window, the addresses open in it as new tabs (a minimized window is restored). If there is no window there, a new one
opens with these addresses; windows on other monitors stay where they are. If there are several windows on the monitor, the one used last is taken.
The tabs are placed in order; the last one given is on screen.

If the program is not running or all windows are in the tray, the main window with these addresses appears on that monitor (from the tray, together with its previous tabs).

Can be repeated and combined with `--window`: `--on-monitor 1 https://ya.ru --on-monitor 2 https://github.com`.
Monitors and addresses are specified the same way as for `--window`.

## A shortcut or a file with your own layout

The "Target" field in shortcut properties holds about 260 characters. Save a longer layout to a file, for example `Work.bat`
(with non-ASCII letters in the path, in an encoding that cmd understands; a path without them is simpler):

```bat
start "" "S:\Programs\MyPrograms\MyBrowser\publish\MyBrowser.exe" --window 1 https://ya.ru --window 2
```

## Other commands

| Command | What it does |
|---|---|
| `address…` | Open the addresses as tabs: `MyBrowser.exe https://ya.ru` |
| `--monitor N` | Browser window on monitor N. If already running, the main window moves there. With addresses, opens them there: `--monitor 2 https://ya.ru` |
| `--new-window` | One more window; together with `--monitor N`, on that monitor; with addresses, with them right away |
| `--window-per-monitor` | A window on every monitor; if already running, only where there are no windows. Together with `--window`, empty windows on the remaining monitors |
| `--exit` | Close the program the regular way (pages get time to save their data) |
| `--restart` | Wait until the running program closes, then start. The program needs this itself: this is how it restarts after a language change |
| `--export path`, `--import path` | Save all data to an archive or load from it. Close the program first; these commands only as the first ones |

`--monitor`, `--window`, `--on-monitor`, `--window-per-monitor` and addresses show the window right away, even if "Start minimized to system tray" is on.
