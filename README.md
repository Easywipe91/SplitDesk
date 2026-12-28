# SplitDesk

🇬🇧 English · 🇩🇪 [Deutsch](README.de.md)

**Splits an ultrawide monitor into two halves in software – as if it were two monitors.**

Many ultrawide monitors can split into two screens with picture-by-picture (PBP), but often lose important features
like HDR, high refresh rates or VRR (FreeSync/G-Sync) in that mode. SplitDesk does the split in Windows instead: the
monitor keeps running over **one cable** with all its features – and windows, games and the taskbar still behave as if
there were two separate screens.

Works with any wide monitor (e.g. 21:9 or 32:9), the split ratio is adjustable. The interface is English, or German on
a German Windows.

## Features

**Windows**
- **Maximize** fills only the half the window is on
- Each half has **two columns** – windows snap side by side like in Windows
- **Win+Arrow keys** like with two monitors, **snapping while dragging** at the edges and at the top (pick whole half / column)
- **Snap Assist**: after snapping into a column the other windows are offered for the free column
- **Fullscreen** (e.g. YouTube) stays on its own half and uses the full height (optionally above the taskbar); if the other half is empty, it turns black
- **Programs remember their place**: a window opens where it was last docked
- **Fixed rules**: e.g. Discord always opens on the right (also in a column) – even after a restart
- **Scenes**: save whole window arrangements and restore them with one key – missing programs are started
- **Restore layout** after standby or when the monitor turns off and on again
- **Mouse battery in the tray** (optional): battery level of wireless Razer mice as an icon or with a number – the Naga Pro is read directly, other mice need Razer Synapse 4

**Games**
- Saved games run **borderless on one half** – or individually across the **whole monitor**
- The taskbar goes behind the game, the mouse can optionally be locked to the game half

**Taskbar (optional)**
- Own **Windows 11 style taskbar** on both halves (or one): transparent, pinned apps, grouping, thumbnails,
  tray icons behind the arrow, clock, context menus, drag & drop sorting
- **Jump lists** in the right-click menu: a program's tasks and recent files, pinned folders for Explorer
- Own **start menu** (classic style: pinned apps, all programs, search, folders, power) – opens above the clicked start button, also with the Win key
- Own **volume** flyout with media controls, per-app volume, network status and output device switch; **calendar** with notifications – right above the clicked bar
- Or keep the normal Windows taskbar

**Other**
- Settings window with all options, autostart in the background
- **Automatic updates** with "What's new", checksum and automatic rollback if a new version isn't stable
- **Crash guard**: restores taskbar and Windows snapping after an error and restarts SplitDesk
- **Back up and load** settings, one-click **error report** ZIP

## Installation

1. Download **`SplitDesk-Setup.exe`** from [Releases](../../releases/latest) and run it (no admin rights needed).
2. If required, install the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) – the installer points this out.
3. Done: Start menu entry, autostart (optional), uninstall via *Settings → Apps* resets the taskbar and Windows snapping.

Without installer: put `SplitDesk.exe` into a folder it can write to (e.g. `C:\Tools\SplitDesk`, **not** under
"Program Files") – otherwise automatic updates won't work.

Open the settings later by double-clicking the tray icon or by starting the .exe again.

**Recommended:**
- Run the monitor in normal mode (no PBP/PIP), full native resolution.
- *Windows Settings → System → Display → Graphics → Default graphics settings* → turn on
  **"Optimizations for windowed games"** (important for HDR and VRR in borderless games).

## Setting up games

1. Start the game and choose **"Borderless" or "Windowed"** – with the resolution of one half
   (e.g. 2560×1440 on a 5120×1440 monitor).
2. Press **Ctrl+Alt+G** – the game is saved and from now on always runs on its half.
3. For a game that should use the whole monitor: *Settings → Games* → select the game → "whole monitor".

## Scenes and Stream Deck

1. Arrange your windows, then *Settings → Scenes → "Save arrangement …"* (or right-click the tray icon → *Scenes*).
2. Open a scene from the tray menu, with a shortcut (**Ctrl+Alt+F1 … F9**, chosen under "Key") or with a Stream Deck.

SplitDesk starts programs of the scene that are not running yet, puts everything in place and can minimize the rest.

**Stream Deck:** *Settings → Scenes → "Install Stream Deck plugin"*, restart Stream Deck once, then drag "SplitDesk → Scene"
onto a key and choose the scene. The key shows the arrangement, the active scene and the progress. The plugin is kept up to date by SplitDesk.

**From other programs** (e.g. Streamer.bot): `SplitDesk.exe --scene "Streaming"`, save with `--save-scene "Streaming"`.

Programs are started without arguments. If OBS is already in the tray, SplitDesk does not bring it back but tells you.

## Shortcuts

| Key | Action |
|---|---|
| Win+← / → | Left/right column of the half, on to the next half and back |
| Win+↑ / ↓ | Whole half / original size or minimize |
| Win+Shift+← / → | To the other half |
| Ctrl+Alt+← / → | Active window to the left/right half |
| Ctrl+Alt+↑ / ↓ | Maximize on the half / original size |
| Ctrl+Alt+G | Save / remove active program as game |
| Ctrl+Alt+C | Lock mouse in game on/off |
| Ctrl+Alt+F1 … F9 | Open a scene (assign it in the settings first) |
| Win+1 … 9 | App at position 1–9 (own taskbar) |

**Dragging with the mouse:** top edge = pick whole half / left / right column ·
left or right screen edge = outer column · pause on the split line = inner column.
While SplitDesk runs, Windows' own snapping is turned off (restored on exit).

## Good to know

- **Exclusive fullscreen** always covers the whole monitor in Windows – set games to "Borderless".
- Some games only offer HDR in exclusive fullscreen; no external program can change that.
- **Firefox:** to keep video fullscreen on its half, set `full-screen-api.ignore-widgets` to `true` in
  `about:config`. Chrome, Edge & co. don't need this.
- Programs that fight fullscreen on a half (e.g. Edge) automatically get the full height.
- Quick settings (Win+A) and the Windows notification center still open where Windows puts them.

## Emergency

The crash guard normally handles this automatically. If the taskbar or Windows snapping is still missing:
`Win+R` → path to `SplitDesk.exe` followed by ` --restore` (or restart Explorer in Task Manager).

Settings and log are in `%APPDATA%\SplitDesk` (`config.json`, `log.txt`).

## Building

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), then:

```
dotnet publish streamdeck/SplitDeskDeck.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out-deck
dotnet publish SplitDesk/SplitDesk.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out
```

Result: `out\SplitDesk.exe`. Every push to `main` also builds via GitHub Actions (including `SplitDesk-Setup.exe`
from `installer/SplitDesk.iss` with Inno Setup) and publishes a release.

## Credits

The tray icons of the own taskbar use [ManagedShell](https://github.com/cairoshell/ManagedShell) (Cairo Shell), licensed under Apache-2.0.
