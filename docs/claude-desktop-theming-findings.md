# Claude Desktop mods and theming, per profile: findings (CB-581)

CB-580 wants each Claude Desktop account themed natively, from inside the app, instead of tinted from outside by `ClaudeDesktopOverlay`. Its premise is that Claude has released mods and theming since the overlay was written. This is the spike that checks the premise, on Claude Desktop **20.3155.1** (the current release on both machines, 24 Dec 2026), on the MacBook and the Windows PC.

Every statement below belongs to one of three classes, and they are kept apart on purpose:

- **Confirmed on a real machine**: a command was run and its output is what is reported.
- **Read, not run**: taken from Claude's own mod documentation and types (the `plugin-authoring` skill bundled with Claude Code 2.1.353) or from the shipped app's code (`app.asar` of 20.3155.1). Authoritative about intent, not a measurement.
- **Assumed**: neither, with the harness that would close it.

**The spike is not finished.** The one measurement the whole plan rests on, a look drawn by a session that a signed-in Claude Desktop profile started, has not been taken, because it needs a profile signed in to an Anthropic account and no agent should sign in to one (see "Why no agent signed in"). Everything short of that is below.

## The five questions, in brief

| Question | Answer | Class |
| --- | --- | --- |
| 1. What are mods and theming, and where do they live? | A **mod** is a Claude Code plugin with a hooks module. A **look** is a theme that a mod sets for one *session* with `$.theme.set`, and only the desktop and mobile apps draw it. Mods live outside the app: in a Claude Code config directory (installed at user scope), in a folder named by `--plugin-dir` or `CLAUDE_CODE_PLUGIN_DIRS`, or, for account-synced plugins, inside each profile's own userData directory. | What a mod is and that it loads from a folder: confirmed. That the desktop app draws it: read. |
| 2. Can it be scoped to one profile's `--user-data-dir`? | Not by where the mod is stored: a look is per session, not per userData directory. It can be scoped to a profile by which sessions load the mod or by what the mod is told. Two routes exist (launch environment, or one installed mod that looks up its host profile). Neither has been seen end to end. | Mechanisms: read. End to end: assumed. |
| 3. Does it need a change inside the signed bundle? | No. Nothing in either route touches `Contents/`. A scratch profile ran from a byte-identical copy with an unchanged CDHash, and on Windows the package signature and `claude.exe` hash were identical before and after. | Confirmed (for launching; no look was drawn). |
| 4. What can a look change? | About 100 design-system colours per mode, a window backdrop, the conversation's bubbles and type, and sound. A mod can also draw its own rows beside and above the prompt and a pane, with text, SVG and images, which is where an account name and picture would go. It cannot change the title bar text, the app icon, permission prompts, or the Chat and Cowork tabs. | Read. |
| 5. Does it survive an app update? | The mod is outside the bundle, so an update cannot remove it. What an update can do is rename or retire a colour or trip Desktop's contrast check, after which Desktop ignores the whole palette without an error. So it survives on disk and must be re-validated per version. Clones update independently of each other and of `/Applications`. | Mod location and independent updates: confirmed. Colour drift: read. |

The negative controls CB-580 asks for: the Default profile untouched and no modified bundle needed are **confirmed**. "Profile A's theme is not visible in profile B" is **not measured**, because no theme has been drawn in any profile yet.

## Confirmed on a real machine

MacBook, macOS 27.3, 24 Dec 2026, unless a line says Windows. Windows is the PC at the desk, in a disconnected session, measured over SSH the same day.

### Versions, and three app versions on one Mac

The newest Claude Desktop on both machines is 20.3155.1: the MSIX package `Claude_20.3155.1.0_x64__pzs8sxrjxfjjc` on Windows and one of the per-profile clones on the Mac. The Mac holds three versions at once:

```
/Applications/Claude.app                       6.28899.6    signed 20 Nov
bundles/Claude, Claude-Board, Claude-Profile-1 19.39161.4   one CDHash
bundles/Claude-Profile-2                       20.3155.1    another CDHash, app.asar written 24 Dec 13:24
```

That is `claude-desktop-user-data-dir-findings.md`'s "Squirrel updates whichever bundle is running" again, a release later: the clone in use updated itself in place that afternoon and the others did not. Anything that depends on the app version has to be decided **per profile**, not per machine. Each profile also carries its own copy of the Claude Code engine under `<profile>/claude-code/<version>/`, and those differ too (2.1.358 predownloaded in one profile; 2.1.234 in an old Windows profile).

### A mod loads from a folder, and a look "stands" until a client attaches

A probe mod (`tools/desktop-look-probe/` in this change) hooks `session.start` and `session.attach`, sets a look, and writes what the session can see to a file. Run headless from a scratch directory:

```
claude -p "Reply with the single word ok." --model haiku --plugin-dir <probe>
```

it loaded and recorded, on the Mac (engine 2.1.353) and on Windows (engine 2.1.358, and there in a config directory that was not even signed in):

```
"surfaces": [],
"themeSet": { "isDrawn": false, "requestId": "theme",
  "reason": "no attached desktop or mobile client draws themes yet; the theme stands and draws when one attaches" }
```

So `$.theme.set` exists on both platforms' current engines, a terminal session draws no look, and the look is held for a desktop or mobile client. That last clause is the engine's own wording, not an observation of a client drawing it.

The same call carrying the whole of a look, a backdrop scene, a message style and a sound cue beside the palette, was taken by engine 2.1.353 without a refusal (`"layers": "palette+scene+style+sound"`, same answer). A build that does not know a layer refuses the whole set, so this says the engine knows all four. It says nothing about the app drawing them.

### A mod cannot ask who the account is

The obvious design, one mod that asks the session which account it is and themes accordingly, is closed. `$.session.identity()` answered:

```
"$.session.identity answers only a mod that managed settings enable and that is loaded in place from a source they name; cb581-probe is not one"
```

So a look cannot be keyed off the account from inside an ordinary mod. Whatever tells the mod which profile it is in has to come from outside: the environment, or a file Orbweaver writes.

### Every Orbweaver account colour derives a palette Desktop will paint

Desktop ignores a whole palette if any text pair falls under its contrast floor, and says nothing. The first probe, which gave the generator only a page colour and a text colour, produced three such lines ("Desktop won't paint this theme, because this text is under 3:1: text-placeholder on surface-0 …"). Giving it all six anchors per mode, each carrying the account colour's hue, produced **none** for all nine colours a profile can have today (`ClaudeDesktopColors`' eight plus the default slate):

```
light: surface-0/1/2 = hsl(h, 22%, 94/96/98%)   text primary/secondary/muted = hsl(h, 16%, 11/25/28%)
dark:  surface-0/1/2/3 = hsl(h, 14%, 8/11/13/14%) text primary/secondary/muted = hsl(h, 16%, 93/80/72%)
accent role = the account colour itself
```

`won't-paint: 0` for green, blue, magenta, teal, orange, purple, yellow, red and slate, under three different tunings. The 32 to 47 remaining lines per colour are below the design system's own bar and, by its documentation, still paint. This was run through the generator (`make-colors.js` from the 2.1.353 skill) under Node, not seen painted.

### A scratch profile runs from an unmodified copy, with a mod folder in its environment

```
cp -c -R  bundles/Claude-Profile-2/Claude.app  <scratch>/bundles/A/Claude.app     # APFS clone, 0.1 s
codesign -dvvv <scratch copy>   ->  CDHash=46a1e8f8…  TeamIdentifier=Q6L2SF6YDW   # same as the source
env -i HOME=… open -g -j -n -a <scratch copy> \
    --env CLAUDE_USER_DATA_DIR=<scratch>/profiles/Claude-CB581-A \
    --env CLAUDE_CODE_PLUGIN_DIRS=<probe> --env CB_LOOK_PROBE_PROFILE=A \
    --args --user-data-dir=<scratch>/profiles/Claude-CB581-A
```

The instance started on the scratch userData directory (422 files, a fresh profile) and `ps eww` on its main process showed exactly the variables given. Two things worth knowing before repeating it:

- **`open` hands its own environment to the app.** The first launch, from an agent shell, gave the scratch Claude Desktop that shell's `CLAUDE_CODE_*` variables, including a session id and a messaging socket. `env -i` in front of `open` is what makes the launch mean anything. Orbweaver launching a profile has the same exposure in reverse: whatever is in Orbweaver's environment goes to Claude Desktop.
- **`-j` did not hide it.** The sign-in window came up on screen anyway (600 by 600).

Negative controls for the launch, taken after it:

- Zero files written in `Claude`, `Claude-Board` or `Claude-Profile-1` since the launch (`find <profile> -type f -newermt <launch time>`), so the Default profile and the other idle profiles were untouched. `Claude-Profile-2` was in use by its owner and is not a control.
- All four real clones and `/Applications/Claude.app` report the CDHashes they had before.
- The scratch profile has no `plugin-list`, `claude-code` or `local-agent-mode-sessions`: nothing mod-related is created by launching, only by signing in.
- Logs did **not** follow the data, as already recorded for CB-7: the scratch instance wrote into the shared `~/Library/Logs/Claude/main.log`.

**Windows**, same shape, by the Windows owner: a second instance on a scratch `--user-data-dir` under `%TEMP%`, started inside the disconnected desktop session with `schtasks /IT`. The package (`Get-AppxPackage`: 20.3155.1.0, `SignatureKind=Developer`, `Status=Ok`), the Authenticode signature of `claude.exe` and its SHA-256 were identical before and after, and the newest file in each idle real profile (`Claude-Profile-1`, `ClaudeBuddy`, the old `Claude Code` folder) did not move. The environment did reach the app there too; the Windows section below has how.

### Account-synced plugins are already stored per profile

Each signed-in profile keeps the plugins its account has from claude.ai inside its own userData directory, on both platforms:

```
<profile>/plugin-list/<account uuid>/<org uuid>/plugins.json      { plugins: [{ id, name, enabled, installPath }] }
macOS    installPath -> <profile>/local-agent-mode-sessions/<account>/<org>/rpm/plugin_<id>
Windows  installPath -> %APPDATA%\Claude\rpm\<short>\<short>\plugin_<id>
```

`main.log` shows a `RemotePluginManager` syncing them every twenty minutes. This is the only mod storage that is per userData directory by construction. It is per **account**, fed from claude.ai, so using it would mean publishing an Orbweaver mod to each of the user's accounts, which is a different product from "Orbweaver themes the profile". Recorded as a route not taken, not as unusable.

### This shell cannot see the screen

`screencapture -x -o -l <window id>` and plain `screencapture -x` both fail from an agent shell on this Mac ("could not create image from window" / "from display"). The window list is readable (`CGWindowListCopyWindowInfo` returned the scratch instance's windows and bounds), the pixels are not. So no pixel evidence about a look can come from here, whatever is drawn. See the harness section.

## Read, not run

### What a look is (mod documentation, Claude Code 2.1.353)

- "A look changes how a session draws in the desktop and mobile apps. It's data: a mod sends it once with `$.theme.set`, and the app draws it from then on." "The terminal and editors draw no look."
- One call names the whole theme: `colors`, `backdrop`, `overrideColorScheme`, `sound`, `style`. It is "display only: `--resume` brings none back and a plugin that unloads takes its own with it, so set it at `session.start`". Nothing is stored in the profile.
- `colors` is "about 100 colors in each mode, under design-system names you can't guess, and a wrong name paints nothing and says nothing", so the palette is made with the skill's `make-colors.js`, which a mod is told to copy into its own `hooks/` folder. Five roles (accent, danger, success, warning, pro) and six anchors per mode drive it.
- `backdrop` is drawn "full window on desktop under its frosted panels, full screen on mobile". `style` restyles message bubbles, headings and tool rows.
- What stays the app's own: "Permission prompts, questions, code blocks and the message box keep the app's look", and a person's accessibility settings win over a style.
- `isDrawn: true` "says only that a client that draws themes is attached. It says nothing of whether that client paints `colors`". So even a live run that returns `true` is not proof of paint. Only pixels are.
- For an account name and picture inside the app: on the `desktop` surface a mod's `ui.render` hooks can draw a row above the prompt (`AbovePrompt`), a cell beside it in the Code tab (`BesidePrompt`) and a `Pane`, from `Box`, `Text`, `Svg`, `Image`, `Button` and others.

### How a desktop session comes to load a mod (same documentation)

- "`CLAUDE_CODE_PLUGIN_DIRS` names the same folders where no flag can be given (a session the desktop app or an SDK host starts) … taken from the process environment or the `env` block of `~/.claude/settings.json`".
- "A mod installed from a terminal at the user scope loads in that local session too, and its `ui.render` hooks draw for the `desktop` surface." Claude Desktop's Code tab sessions run with `--setting-sources=user,project,local` (confirmed on a Mac in `claude-desktop-sessions-findings.md`), so they read the same `~/.claude` a terminal does, and every profile on a machine shares it unless a profile is given its own `CLAUDE_CONFIG_DIR`.

### How the desktop app builds a session's environment (`app.asar`, 20.3155.1)

The function that prepares it reads, deminified:

```js
let { SSH_AUTH_SOCK, CLAUDE_CONFIG_DIR, ...shell } = await loginShellEnv();
let env = merge(process.env /* PATH possibly replaced */, shell, extra);
```

So the base is Claude Desktop's own process environment, overlaid by the user's login-shell environment ("[CCD] Resolved 69 login-shell env vars" in `main.log`), except that `CLAUDE_CONFIG_DIR` and `SSH_AUTH_SOCK` are never taken from the shell. A variable set on the Claude Desktop process at launch therefore reaches its sessions unless the login shell exports the same name. **Which call sites use this function, and whether anything later strips a variable, was not traced.** The same bundle sets `CLAUDE_CODE_PLUGIN_DIRS` to the empty string on three code paths: plugin worktree hooks run in a mode it calls "managed", the settings it builds for a Cowork guest session (beside `strictPluginOnlyCustomization` and `syncClaudeAiPlugins: false`), and worktree hooks run on an SSH host. That says the variable is live in this app, and that a Cowork session is deliberately kept from local mod folders, which is why the plan does not count on a look there.

### Deep links (`app.asar`)

`claude://code/new?q=<prompt>&folder=<path>` opens a Code tab draft and `claude://resume?session=<id>` imports a CLI session. These matter for a harness, not for the product.

### A per-profile colour cache that is not a setting

`config.json` in each profile has `bootPlaceholderColors` (page, sidebar, seam and line colours per mode). It is the app's own record of what it last painted, used for the frame shown before the page loads. It is rewritten by the app and is not a theme input. Not pursued.

## Assumed, and the harness that would close each

1. **A Code tab session in a signed-in profile loads the mod and Desktop paints the look.** Rests on the documentation quoted above. Harness: the scratch profile A above, signed in once; then `open -a <scratch copy> "claude://code/new?q=hi&folder=<scratch dir>"`, one Return, and the probe writes `surfaces`, `themeSet` and the `CLAUDE_*` variables the session actually has. That one run also settles items 2 and 3.
2. **The launch environment reaches the session** (so `CLAUDE_CODE_PLUGIN_DIRS` on the app is enough, and a variable naming the profile can ride along). Read from the bundle, not seen. The probe records `CLAUDE_USER_DATA_DIR` and its own marker variable from inside the session.
3. **`CLAUDE_CODE_HOST_SESSION_ID` and the per-chat record are there when `session.start` runs**, so an installed mod could find its host profile without any launch variable. The variable and the record are confirmed on a Mac (CB-265, CB-266). Their timing relative to `session.start` is not.
4. **A's look is not visible in B.** Follows from a look being per session and from B's sessions not loading the mod or not being told a look. Harness: after item 1, relaunch the same scratch profile without the two variables. No probe file and no look means the look came from the environment and nothing was left in userData.
5. **What the look covers on screen**: whether the sidebar, the title bar area and the window chrome take the palette, and what the Chat and Cowork tabs show beside a themed Code session. Needs pixels, and this shell cannot take them. Harness: a shell with Screen Recording permission, or a `tests/UiScreenshots`-style capture is not possible for a third-party app, so this one is a capture taken on a machine with a display and that permission.
6. **Windows draws it the same.** Same engine and the same package version, and the probe ran there. No signed-in scratch profile there either, and the session is disconnected, so nothing renders.
7. **The phone draws it.** Documented ("desktop and mobile apps"). Not measured.
8. **An app update leaves the look painting.** The mod survives on disk by construction. Whether a given palette still passes after a design-system change is only known per version, which is why the plan has the mod report its own state.

## Why no agent signed in

A session needs a signed-in profile, and the scratch profile is not. Two routes to sign it in without a person were looked at and deliberately not taken:

- The emailed sign-in link. The mail connector withholds Anthropic's sign-in mail from an agent by design ("automated account e-mails from Anthropic, such as sign-in links or codes … the user can read them in their mail app"). Reading the same mail another way would be going round that.
- Google sign-in, which needs clicks in the app and in the user's browser on a machine in use.

Copying a signed-in profile was ruled out too: two copies of one login can rotate each other's tokens out (the Gmail lesson), and the ticket forbids touching a real profile's data. So sign-in is the one step here that belongs to the account's owner. It is one sign-in, in a throwaway profile, and everything after it is automatic.

## Windows

Measured by the Windows owner on the Windows PC; console session disconnected.

- **Profiles**: `%APPDATA%\Claude` (in use, the only one running, started with no arguments by `sihost.exe`), `Claude-Profile-1` (last written 20 Aug), plus two non-profile folders (`ClaudeBuddy`, `Claude Code`). No Desktop-hosted Claude Code session was live, so no session command line could be read.
- **Layout** matches the Mac for the profile in use, except where the plugin copies sit (see above); it holds engine 2.1.358. The profile not opened since August has no `plugin-list` at all, so that directory arrives with a newer app and a sign-in, not with the profile.
- **The probe** ran under the box's `claude` 2.1.358 with the same result as the Mac.
- **Launching a profile today** (`origin/develop` at f2f8bec34): `LaunchWindows` goes through `WindowsAppActivation.TryActivate` with arguments only. Nothing on Windows sets a per-process environment for Claude Desktop, and `ClaudeDesktopOverlay` and `ClaudeDesktopBundles` are macOS-only. So on Windows today a profile has **no** visible identity at all, not a weaker one.
- **Starting an MSIX app with an environment works, through the execution alias.** The package exposes the AUMID `Claude_pzs8sxrjxfjjc!Claude` and an execution alias, `%LOCALAPPDATA%\Microsoft\WindowsApps\claude-desktop.exe`. A `.cmd` that set four variables and ran `start "" claude-desktop.exe --user-data-dir=<scratch>`, started inside the disconnected desktop session by `schtasks /IT`, produced a main process on the scratch `--user-data-dir` (`Get-CimInstance Win32_Process`). Its environment block, read out of the process with `ReadProcessMemory`, held `CLAUDE_CODE_PLUGIN_DIRS` and both marker variables. The control: the real instance's block, read the same way, held none of them. The AUMID and by-path forms were not tried.
- **`CLAUDE_USER_DATA_DIR` was set on the wrapper and was not in the live process's block.** Not explained. On the Mac the same variable shows in `ps eww`, but that reads the environment the process was started with, and the Windows read is of the block as it is now, so an app that removes the variable from its own environment after start would produce exactly this pair. That is a hypothesis, not a finding. It matters for the plan: a mod cannot count on `CLAUDE_USER_DATA_DIR` to tell it which profile it is in.
- **Not measured on Windows:** anything about a session. No Desktop-hosted Claude Code session was running, and the scratch instance was not signed in.
- The scratch instance was stopped by pid after its command line was checked, and the scratch folder removed. The real instance was still running afterwards.

## Notes for whoever touches this next

- `tools/desktop-look-probe/` is the harness. It needs `make-colors.js` and `make-colors.d.ts` copied in from the `plugin-authoring` skill folder of the Claude Code build under test (they are Anthropic's, and are not committed here). Its README has the commands.
- Run `claude plugin validate <folder>` before blaming the app. It refuses a module that passes `$` to a helper not declared at the top of the file, and one that touches `$.plugin` other than as `.name` or `.root`, and a refused module simply does not load.
- A look is display-only and per session. There is no file to write into a profile that themes it, and looking for one is how an afternoon gets lost.
- Scratch profiles and copies live wherever `ORBWEAVER_PROFILE_ROOT` and `ORBWEAVER_BUNDLE_ROOT` point. Kill a scratch instance by pid after checking its command line carries the scratch `--user-data-dir`; never by name.
