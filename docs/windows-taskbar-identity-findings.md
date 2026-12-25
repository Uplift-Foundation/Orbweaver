# Windows taskbar identity per Claude Desktop profile: findings (CB-601)

The question: Orbweaver runs several Claude Desktop profiles at once. On macOS each wears a tinted Dock icon. On Windows they are one packaged app, so they share one taskbar button and one icon. What can Orbweaver do about that from outside the app, without touching the package?

Measured on a Windows PC on 24 Dec 2026, Claude Desktop 20.3155.1 (MSIX), in a disconnected desktop session, two and three scratch profiles at the sign-in screen. Nothing was signed in and the package was not modified.

## Answer

**Setting a per-window AppUserModelID from another process works, and is what the service in this change does.** An overlay badge works too but cannot tell two profiles apart on one button, and a per-profile shortcut does not work for a packaged app.

| Route | Result |
| --- | --- |
| `ITaskbarList3::SetOverlayIcon` from another process | Draws (hr 0, red dot on the button). Survives minimise, restore, a resize and 60 s idle. A grouped button shows one badge only: with red on one profile and blue on the other it showed red, and clearing it showed blue. Once the profiles have their own buttons each carries its own badge. |
| `SHGetPropertyStoreForWindow`, write `System.AppUserModel.ID` | Accepted for a packaged app's window (hr 0, reads back). The group splits: the taskbar's automation tree went from one "Claude - 2 running windows" button to two, with ids `Orbweaver.Claude.A` and `Orbweaver.Claude.B`. The control window was untouched and stayed on the package button. |
| `RelaunchDisplayNameResource`, `RelaunchIconResource`, `RelaunchCommand` | Accepted and read back. Applied to a button's name and icon when written in the same breath as the id; not applied when written about 30 s after the button existed. This is an observation, not a proven mechanism, which is why the service writes all of them in one commit. |
| `WM_SETICON` (big and small) sent from another process | Changed the button's icon every time, whenever it was sent. Survived minimise, restore, resize and idle. This is the dependable route for the icon. |
| App restart | A relaunched window has a new handle and all of the properties are empty; its button falls back to the package group and icon until they are written again. The service therefore re-checks every window every two seconds. |
| `.lnk` with its own id and icon targeting the execution alias | The window it started grouped under the package id with the stock icon; the shortcut's id and icon were ignored. The control: a classic Win32 app (`charmap.exe`) started through the same kind of shortcut took the shortcut's id. So a shortcut cannot split a packaged app. |

## How the evidence was read

- **Taskbar buttons:** UI Automation on the taskbar window. Each button's name and its `AutomationId` (`Appid: <AppUserModelID>`) are readable, which is how "one button" became "two buttons".
- **Pixels:** `Graphics.CopyFromScreen` fails in a disconnected session ("The handle is invalid"). `PrintWindow(hwnd, PW_RENDERFULLCONTENT)` on the taskbar window (`Shell_TrayWnd`) works and returns the real strip with icons and clock, and a captured Claude window (`Chrome_WidgetWin_1`) came back rendered too. Both run from a scheduled task with `/IT` in the interactive session.

## Not measured

Pinning (it would change the real taskbar's pinned set), Claude while signed in, Windows 10, display scales other than the disconnected session's, high contrast.

## What the change does

`TaskbarIdentityService` runs a watcher on its own STA thread on Windows. For every visible Claude Desktop window it reads the profile from the owning process's `--user-data-dir` and, if the window does not already read back that profile's id, writes the id, relaunch command, relaunch name and icon in one property-store commit, then sends `WM_SETICON`. The icon is Claude's own package artwork (`assets\Square44x44Logo.targetsize-N.png`) tinted with `ClaudeDesktopBundles.WriteTinted`, the same maths as the Dock icon, in the profile's colour. The default profile is left on the package's own button so a pin the user already has keeps working. `ORBWEAVER_TASKBAR_IDENTITY=0` turns it off.

## What the installed build showed on the PC (24 Dec 2026, abe5def97)

Two things the unit fakes could not show, both found by running the installed build against scratch profiles and both fixed in the next push.

**A profile folder not named `Claude-*` threw on every tick.** `SettingsProfileLook` fell back to `ClaudeDesktopManager.DisplayNameFor`, which cuts the `Claude-` prefix without checking it is there. Scratch profiles in folders `P1` and `P2` logged `ArgumentOutOfRangeException: startIndex cannot be larger than length of string` each tick and never got an identity. Orbweaver's own profiles are all `Claude-*`, which is why nothing earlier noticed. The look source now uses the folder name when there is no prefix.

**A changed colour does not repaint a button that already exists.** With two split windows open, a new colour for one built a new `.ico` and called WM_SETICON, and the button stayed the old colour; two strip captures taken before the change were identical to each other and to the one after, so the comparison is sound. WM_SETICON sent by hand (big, small, small2) did not repaint it either, and `WM_GETICON` returned the new handle, so the window had the icon and the button did not redraw. `ITaskbarList::DeleteTab` then `AddTab` did repaint it, and moved the button to the end of its group. First application works because the id write builds a new button that reads the window's icon fresh; a colour change keeps the id, so the button keeps its cached icon. The watcher now rebuilds the button only when a window that already carries our id is given a different icon file, read from the window's own `RelaunchIconResource` so it also holds after Orbweaver restarts. First sight, a steady window and a name-only change never rebuild it. The button moving to the end of its group is accepted.
