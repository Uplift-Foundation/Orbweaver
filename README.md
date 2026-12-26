<p align="center"><img src="docs/brand/orbweaver-icon.svg" width="112" alt="The Orbweaver logo: a spiderweb with a violet orb at its hub"></p>

# Orbweaver

**Know which agent needs you.** A small glowing orb for every AI coding session, floating on top of the work you are already doing. The one that needs you turns amber. Agent teams are drawn as teams: a lead, and its members linked to it by arrows.

**[Website](https://orbweaver.uplifttech.org/?utm_source=github&utm_medium=readme&utm_campaign=readme-hero)** · **[Download](https://github.com/Uplift-Foundation/Orbweaver/releases/latest)** · Windows 10/11 and macOS (Apple silicon and Intel)

<p align="center"><img src="docs/brand/readme/readme-hero.png" width="860" alt="Illustration of Orbweaver on a desktop: four orbs float over an editor and a browser, one amber because that session needs the user, the rest violet or slate."></p>

<p align="center"><img src="docs/brand/readme/readme-team.png" width="420" alt="Illustration of an agent team: a lead orb named Planner with three smaller member orbs, MenuUX, Narrative and Tests, each joined to the lead by a dashed arrow."></p>

<p align="center"><sub>Illustrations from <a href="https://orbweaver.uplifttech.org/?utm_source=github&utm_medium=readme&utm_campaign=readme-hero">the website</a>, drawn to illustrate the app. They are not screenshots of the running app.</sub></p>

*Formerly Claude Buddy.* If you are looking for Claude Buddy, this is it: same app, new name.

One tiny always-on-top orb per running Claude Code session, stacked in the
top-right corner of your screen. Runs on **Windows and macOS** (Avalonia,
one codebase). Each orb has three states:
- **Slate-blue, gentle breathing, flat** — truly idle, nothing happening.
- **Violet, medium pulse, glowing** — Claude is actively generating a response
  or running tools.
- **Amber, fast pulse, glowing** — Claude needs something from you specifically:
  a tool-permission approval, or an answer to an interactive question.
  Claude finishing a response and waiting for you to type whatever's next
  does *not* trigger this — that's deliberate, not a bug; see the matcher
  note below if you want it back.

Only the two active states carry the halo. Idle is what most orbs are in most
of the time, so glowing about it spends the screen's attention on the one state
that wants none of it — the slow breath already says the session is there. It
matters more once you've picked your own colours: a dark idle colour renders a
halo as a smudge that darkens what's under it rather than as light.

Each orb shows the first letter of **what the chat is named**, in preference
order: the agent's own name if it's a member of an agent team (see below),
else the name you gave it with `/rename`, else the title Claude Code
generates once there's enough conversation to summarize, else the working
directory's name. A `/rename` wins even if Claude Code has since re-titled
the session, and the letter changes over as soon as a name appears — so two
sessions in one repo stop looking identical. Hover for the name and the full
path; the right-click menu leads with both, then offers to reset that session
to idle, **dismiss the orb** (removes it from screen by deleting its status
file — the session itself carries on, and its next hook event puts the orb
back), **end the session** (sends its `claude` process a polite terminate;
deliberate, irreversible, and never automatic), or exit Orbweaver entirely.
The last two only appear for a session this app can actually act on: a local
CLI session for dismiss, and one whose pid was recorded for end.

Turn on **Two-letter initials** in Settings for a wider glyph: one letter
from each of the first two words of that same name (`Menu UX` → `Mu`), or
the first two letters of it when there's only one word. Off by default, so
existing installs keep looking exactly as they always have.

**Each local CLI orb wears a mark** in the bottom-left so Claude, Codex, Grok
and OpenClaw read apart from across the room: a terracotta spark, a green
star, a black X, a lobster. Remote-control orbs skip it — they are Claude
Code on another machine and already have a kind badge. Usage orbs wear the
same mark.

**Left-click-drag an orb to put it wherever you want**, and it stays there:
it holds that spot as other sessions come and go (the rest of the stack
closes up behind it), and it's remembered across restarts of Orbweaver —
per working directory, since session ids are new every time. Right-click →
**"Reset this orb's position"** to give the placement up and have that
orb rejoin the default top-right column. Two live sessions in the same
directory share one remembered spot: the first orb to appear takes it and
the other stacks normally, so they never land on top of each other. An orb
whose remembered spot is on a monitor you no longer have starts out back in
the stack.

**Orbs come in sizes.** Settings → Orbs → **Size** makes every orb bigger or smaller, live as you drag it, from 60% up to 200% of the shipped orb (70% on Windows — see below). Right-click an orb → **Size** to give just that one its own size: *Default* follows the slider and says what the slider is set to, and the percentages below it pin that orb there whatever the slider does. Those are 60%, 75%, 100%, 125%, 150% and 200%, less any below the platform's smallest size — so macOS offers all six and Windows starts at 75%. An orb resizes around its own centre, so it grows in place rather than out of its corner, and everything placed relative to it follows — the stack or the arranged shape re-lays itself around the new sizes, team arrows re-aim at the rims, the flyout's buttons stay concentric, and an open chat panel keeps its distance.

The slider lives in `orbSize` in `settings.json` as a multiplier over the shipped orb, and each orb's own size in `orbSizes`, keyed by the same per-agent key the right-click **Sound** menu uses, so two teammates in one directory can be sized apart. A hand-edited value outside the range is pinned back into it, the same as `chatTextScale`. An orb that had a size chosen before Claude Code named its session keeps that size when the name arrives.

**Orbs can group themselves.** Settings → **Group outlines** → **Auto-group orbs by** gathers orbs into one group per **Directory** (the git repo a session is working in, so a Claude Code worktree joins its repo), **CLI**, **Claude profile** or **Account**, and keeps regrouping live as sessions start, end and move. It is **Off** by default, and Off sends every orb back to where it was. An orb with no value for the choice (a Codex session has no Claude profile, say) stays ungrouped. A group you make by hand is never touched, and an orb you snap into one stays there. Auto groups are ordinary groups: rename one, restyle it or drag it somewhere and it keeps that when the same value comes back. Turn on **Outline groups** and **Show group names** in the same card to see them. The choice is `autoGroupBy` in `settings.json` (`off`, `directory`, `cli`, `profile`, `account`).

**You can hide an orb without ending its session.** Right-click an orb → **Hide this orb** (a team lead's says **Hide this orb and its team**, and hides its members with it) takes it off the screen and out of the sounds, whichever kind of session it is: a local CLI, a background job, an OpenClaw session or room, a session on another machine, or one in the cloud. The session keeps running and still appears in the tray menu, marked *(hidden)*. This is not the same as **Dismiss until next activity**, which clears the orb only until the session's next event; a hidden orb stays hidden until you bring it back. Settings → **Hidden orbs** lists each one with its title, kind, agent or folder and when it was hidden, and has **Restore** per row and **Restore all**; an orb comes back where it was left. An entry goes by itself once its source reports that the session has ended, but never because a source is off, asleep or unreachable. The list lives in `hiddenOrbs` in `settings.json`, keyed by session id.

When orbs of different sizes are arranged, the shape is laid out for the largest one present and each orb is centred in its slot. Nothing can overlap that way, at the cost of small orbs sitting as far apart as the biggest one does. The size is the orb's alone: team members are still drawn smaller than their lead at every size, and the account usage orbs are not sized by this setting at all.

**Why Windows stops at 70%.** Windows will not let a top-level window be shorter than 39 pixels at 100% scaling, and the strip that floor adds below a smaller orb is not click-through: measured on a real Windows 11 machine, it took clicks, right-clicks and hover itself and passed none of them to whatever was behind it. 70% is the smallest size whose window clears the floor, so the slider and the menu simply do not offer anything below it there.

If you've given a session a color with **`/color`**, that color becomes the
orb's **border and letter**. The fill is left alone deliberately — it's the
state signal, and amber-means-Claude-needs-you only works if it means that on
every orb. So color says *which* session, fill says *what it's doing*.

The three state colors are **yours to pick** — slate, violet and amber are only
the defaults. See **Orb colours** in the settings window; the rest of this file
calls them by their default names, since that's what you'll see until you change
them.

**By default, only colors you set with `/color` show up.** Claude Code also
gives every session an automatic accent (the color of its prompt border and name
chip), but that one is per-process and isn't written to the transcript — or
anywhere else on disk — so the hook has nothing to read and those orbs keep the
plain hairline border. Run `/color` in a session and its orb picks the color up
on the next hook fire, within a couple of seconds.

**Or let it colour them for you.** Settings → Claude Code sessions → **Give each
session a colour** is off by default, and when it's on a session with no colour
gets one. It is not a stand-in the app invented: `/color` persists a colour by
appending a single `{"type":"agent-color",…}` record to the transcript, and
Claude Code reads those records back when a session resumes — so the hook writes
the same record, and the colour survives a resume with the terminal agreeing.
That is the whole reason this is offered at all; a derived colour only this app
could see would disagree with what the terminal shows, and a ring is more useful
when it always means something real.

The colour comes from the working directory, so a project keeps the same one
across sessions and restarts, and `/color` still wins — yours is written later
and the newest record is the one read. It's off by default because it is the one
setting that writes to a file the app doesn't own.

**Codex has no per-session colour to write**, so its colour works the other way
round. Codex's colours live on *sections* — named groups of threads, `/section`
in its TUI — as an `{icon, color}` appearance, and a Codex orb takes its
section's colour when the session is filed under one. That is read and never
written: creating a section to hold a colour would reorganise your own thread
list in Codex's sidebar.

Most sessions are in no section, so with the setting on a Codex orb falls back
to a colour derived from the working directory — the same one the same project
gets under Claude Code, so a project looks the same whichever CLI you opened it
with. That is invented rather than native, and it is the one place this app
invents a colour. It is safe here for the reason it wasn't for Claude Code:
Codex displays no per-session colour anywhere, so there is nothing for a derived
one to disagree with.

**Agent teams get drawn as teams.** Every member of a team is a separate
`claude` process with its own session id, so a team of four arrives as four
unrelated-looking orbs. Instead, each member's orb is drawn **smaller** and
**points a tapered arrow at the orb of the session leading the team**, tinted
with the member's own `/color` so several arrows into one lead stay apart. The
stack gathers each team together — a lead, then its members, then whatever came
next — and **dragging a lead moves its whole team with it**, keeping the shape
you arranged them in. Dragging a *member* moves only that member, which is how
you pull one out to look at it; its arrow stretches to follow. The arrows are
click-through, so they never eat a click meant for the desktop underneath.

**Teams can be drawn as a spiderweb.** Settings → Auto-organize → **Shape → Web**
(the default for a fresh install; a shape you have already chosen is left alone)
puts a team's lead at the hub and its members on the points of a web: up to
eight spokes round the lead, with a new ring out each time the spokes fill. A
lead against a screen edge gets the part of a web that fits, facing the room
there is, rather than a line. Roots gather on a ring, as with the Circle shape.
Settings → Auto-organize → **Threads** chooses how a member is tied to its lead:
**Silk** (the default) draws fine threads — on the Web shape the spokes plus the
sagging threads between neighbouring points, and on any other shape a single
thread per link — and **Arrows** is the original arrowed link. The web is only
ever drawn, and members only ever placed on it, when the shape is Web; every
other shape lays teams out exactly as it always did.

**Threads tug.** While a member is working its thread shivers, in that member's
colour, about every two and a half seconds, and a member that has just started
waiting on you gets one bigger tug. Clicking an agent's orb, opening its chat,
using its flyout's mic or read-aloud buttons, or sending it a message stops the
tugging until its state changes — an agent still working after you have looked
at it stays quiet, and one that finishes and starts again tugs again. Nothing
tugs with Threads set to Arrows or with the OS's reduce-motion setting on.

Each agent orb is lettered and labelled with **the agent's own name** —
`MenuUX`, `Narrative`, `HitReactSpec` — not the team's. Every member inherits
the team session's title, so a team of four otherwise drew the same letter four
times while your terminal had been calling them by name all along. Hover for
the agent and its team; the tray menu lists them by agent name too.

Nothing about this is guessed, and **no hook change is needed** — Claude Code
spawns each member as its own `claude` process and hands it
`--parent-session-id <lead>`, `--agent-name <name>` and `--agent-color <name>`
on the command line, so the app reads all three off the process it is already
tracking. The assigned colour becomes the orb's ring and its arrow when the
agent hasn't run `/color` itself; it is not the automatic accent described
above, which really is nowhere on disk.
**A team running in WSL is drawn as a team too.** A Claude Code inside a WSL
distro has no process this app can read: the hook that reports it is a Windows
process, so its status file records no `session_pid`, and Windows' process list
does not show Linux processes. For those sessions alone the app reads what
Claude Code leaves on disk instead — the member's transcript says which team and
which agent it is, and `teams/<team>/config.json` beside the transcript's
`projects` folder names the lead and the member's colour — through the
`\\wsl.localhost` share. A session that does have a process is still read from
its process, exactly as above, and a session that is not in a team costs one
small read every fifteen seconds at most. Before this, a team started from WSL
drew as unrelated full-size orbs with no arrows.

Sessions that aren't in a team are completely unaffected: no arrow, full-size
orb, nothing read that wasn't already being read.

A team member whose lead has gone is **dimmed** rather than drawn as though it
were still part of something: its arrow has nowhere to point, and a full-bright
orb in a group whose lead has ended says the team is still running. It stays
clickable, and clicking it still goes somewhere — see **Background jobs and
parked sessions** below for what "dimmed" means and what the click does.

Team orbs obey **"Keep orbs for"** like everything else. An agent that has
finished its work goes quiet, and a quiet session fires no hooks, so its file
stops being touched and its orb is pruned on the usual schedule even though the
process is still alive — a team of three that has finished two of them shows
one. That's deliberate: the lifetime setting is yours, and a team isn't special
enough to overrule it. Raise it (or set **Forever**) if you'd rather watch a
whole team sit there.

Names and colors come out of the session's own transcript, where Claude Code
records them as `{"type":"custom-title",...}`, `{"type":"ai-title",...}` and
`{"type":"agent-color","agentColor":"green"}` — the hook reads the newest of
each and the app never has to guess. **Left-click an orb to jump to that
session's terminal**, best-effort:
- macOS: the exact iTerm2 pane or Terminal.app tab when possible,
  otherwise just activating the terminal app. **tmux sessions land on the
  right pane** — see below. The first click asks for macOS Automation
  permission to control your terminal — approve it once.

  **If clicks silently stop working**, that grant has been invalidated —
  macOS ties it to the app's code identity, and re-signing or replacing the
  bundle (any local rebuild, or switching between a locally built copy and an
  installed release) counts as a change. It is easy to misread, because a
  denied click looks exactly like one that landed on a terminal that was
  already frontmost: with a single terminal window you notice nothing until
  you click from *another desktop*, and then it looks like a Spaces bug.
  Worse, System Settings → Privacy & Security → **Automation** won't list an
  app whose consent was invalidated, so there is nothing there to re-tick.
  Force a fresh prompt:

  ```bash
  tccutil reset AppleEvents io.github.wtvamp.claudebuddy
  ```

  Then click an orb and approve. Running an installed copy from
  `/Applications` rather than out of `dist/` avoids this entirely, since its
  Developer ID identity is stable across rebuilds. The app now also logs this
  case explicitly rather than failing silently.

  **Crossing desktops takes two rules to get right**, both of them macOS's
  rather than ours, and both learned the hard way from clicks that appeared to
  do nothing:

  1. *The click has to arrive at all.* macOS spends the click that activates an
     inactive app: the window comes forward, the view never sees it, unless it
     answers `YES` to `acceptsFirstMouse:`. Orbweaver is a background app and
     is essentially never the active one when you're on another desktop, so the
     first click was always the one being eaten — it looked exactly like "single
     click does nothing, double click works". Avalonia's view doesn't implement
     it and exposes no hook, so the answer is installed onto its class through
     the Objective-C runtime (`MacOSWindowExtensions.AcceptFirstClick`).
  2. *Activating is not the same as being taken there.* Activating an app raises
     whichever of its windows are on the desktop you're looking at, and only
     follows it to another one when it has none here. Ordering a specific window
     front does pull you across — but only once the app is **already active**;
     an activation still in flight lands afterwards and raises the local window,
     undoing it. So the scripts activate, wait for that to land, then select.
     Read them in `ITermSelectScript`: the comment there records both readings
     of this, because testing from a desktop with no terminal on it gives the
     opposite answer and looks conclusive.

  A related dead end, recorded so it isn't retried: `[NSApp deactivate]` before
  activating the terminal. Giving up active status hands it to whatever app was
  frontmost on the desktop you were *on*, and macOS follows that app — pulling
  you back where you started.
- Windows: the terminal window the session runs in — verified for Windows
  Terminal, plain `conhost`, and VS Code's integrated terminal, including
  restoring a minimized window. WSL sessions fall back to activating Windows
  Terminal / VS Code, since the Windows-side parent chain can't be traced from
  inside WSL.

  **With more than one Windows Terminal window open, a click may raise the
  wrong one**, and this is a dead end rather than a to-do. WT's
  monarch/peasant model puts every window of a launch context in a *single*
  process, so `Process.MainWindowHandle` — one handle per process — can't name
  the right one, and no WT API answers "which window hosts pid X".
  Enumerating the process's windows and reading their titles does work
  mechanically (both `EnumWindows` and UI Automation, which even exposes
  per-tab names), but Claude Code sets every console title to the same literal
  string `claude`, so there is nothing to match on. The hook could stamp a
  unique marker into the console title, except that the title is shared
  per-conpty and any prompt that rewrites it — oh-my-posh, most bash prompts —
  would erase the marker between the hook write and the click. An unreliable
  fix that also visibly renames your tabs is worse than a click that lands on
  a window of the right process. Selecting the exact *tab* is out for the same
  reason.

Click-to-focus needs the hook script from this version; sessions started
under an older copy just won't respond to clicks until they're restarted.

### tmux (macOS)

A session running inside tmux needs two separate things to happen, and doing
only one of them leaves you looking at the wrong thing:

1. **tmux has to select the pane.** The attached client is probably showing
   some other window, so activating its terminal alone would drop you
   somewhere else entirely. The hook records `$TMUX_PANE` (a server-unique
   pane id like `%3`) plus the socket path from `$TMUX`, and a click runs
   `select-window` + `select-pane` against them. If nothing is attached, the
   pane is still selected, so it's already current next time you attach.
2. **The right terminal window has to come forward.** Which app that is
   *can't* be recorded when the hook runs — you can detach a tmux session and
   reattach it from a different terminal, or from none — so it's resolved on
   every click from the live client's tty, by walking up that tty's process
   tree until it hits an `.app` bundle. That works for any terminal without a
   case per app: iTerm2, Terminal.app, Ghostty, WezTerm, kitty, Alacritty,
   VS Code. iTerm2 and Terminal.app additionally get the *exact tab* selected,
   since they expose a session's tty to AppleScript; everything else gets
   activated and relies on step 1 to have put the right pane on screen.

Details worth knowing:
- If the session is attached from several terminals at once, the most
  recently active client wins. If no client is on that session, the most
  recently active client elsewhere gets switched to it.
- iTerm2's native tmux integration (`tmux -CC`) is handled specially: the
  control client's tty is a hidden control tab, so that case skips exact-tab
  selection and just activates iTerm2, which mirrors tmux windows as native
  tabs and follows the pane selection itself.
- Inside tmux the hook deliberately does **not** record `ITERM_SESSION_ID`.
  It's inherited from whenever the pane was created and is stale as often as
  not; jumping to the wrong pane is worse than not jumping.
- The app can't rely on `PATH` to find `tmux` — launched from Finder or Login
  Items it gets the bare system `PATH`, with no Homebrew in it — so the hook
  records the tmux binary's location, with the usual install paths as
  fallbacks.
- **A session started over ssh needs tmux on its own `PATH`, which `ssh host command`
  does not give it (CB-556).** sshd hands a command with no login shell a bare
  `PATH`, and zsh reads only `~/.zshenv` for a shell that is neither a login nor
  an interactive one, so a `claude` started that way cannot find Homebrew's
  `tmux` and a teammate it spawns fails with "Could not determine current tmux
  pane/window" — after which the model tends to replace the teammate with a
  standalone session. Two things handle it:
  - **The block.** `tools/headless-path.sh add|remove|status` writes one marked
    block at the top of `~/.zshenv` (between `# >>> orbweaver headless-path >>>`
    and `# <<< orbweaver headless-path <<<`) that adds `/opt/homebrew/bin`,
    `/opt/homebrew/sbin`, `/usr/local/bin` and `~/.local/bin` to `PATH` when each
    exists and is not already there. zsh only, and a fixed list: nothing guesses.
    Removing it restores your file byte for byte (it is prepended, so your own
    lines still win and a missing final newline needs no special case); a file
    it had to create is deleted again. A start marker with no end, an end with no
    start, or nesting is refused and nothing is written. A symlinked `~/.zshenv`
    is written at its target and stays a link. It is on by default: **Settings →
    Claude Code → "Let SSH commands find tmux"** (macOS only) turns it off or on
    at once, and the `headlessShellPath` setting is the single truth that
    `install-hooks.sh` reads too, so the app install, an update and the startup
    repair (all `install-hooks.sh --keepalive-only`) bring a machine to it, and
    `--uninstall` takes it out.
  - **The warning.** When the hook runs in a pane and its own `PATH` cannot find
    `tmux`, the status file says `"tmux_missing":true`, and a Claude Code
    `SessionStart` prints one JSON object (the only thing the hook ever prints)
    telling the session so. The orb's tooltip then leads with "Can't find tmux, so
    teammates won't start", and the chat panel shows that and the fix, on the
    machine and on another desk's orb (which names the machine). The peer roster
    carries only the code (`warn: "tmux_unreachable"`), and the phone relay carries
    it as a roster row key (frames-v29), so no free text crosses a wire.
  - **Windows.** There is no switch and no block on Windows: Win32-OpenSSH starts a
    session with the user's registry `PATH`, and tmux is not a native Windows tool,
    so the teammate backend cannot arise. A Windows desktop still shows a remote
    Mac session's warning.
- **The Claude Desktop profile switcher ships on Windows too.** It was macOS-only
  when this file first described it, and two revisions of this bullet have since
  been overtaken — first by the Windows port landing, then by the mechanism
  changing underneath both platforms. What follows is what is true now; the
  measurements below were taken on a real Windows 11 box and still stand. There,
  Claude Desktop installs as an **MSIX package** (`C:\Program
  Files\WindowsApps\Claude_...`, ACL'd so the payload is readable but not
  executable).
  - **The app itself supports profiles**, and the same startup branch is present
    in the Windows bundle with no platform guard:
    ```js
    if (process.env.CLAUDE_USER_DATA_DIR) {
      const A = process.env.CLAUDE_USER_DATA_DIR;
      app.setPath("userData", A); app.setPath("logs", resolve(A, "Logs"));
    }
    ```
    Present is not the same as reached: on the builds measured for the section
    above, setting the variable no longer changes where macOS writes, and this
    app stopped depending on it on either platform. Note what that branch does
    with `logs` — moving them was the *variable's* doing, which is why they stay
    put now.
  - **The environment variable is the wrong lever on Windows.** Package
    activation doesn't inherit the launching process's environment (probe
    directory created, stayed empty), and setting it as a *user* environment
    variable in the registry doesn't reach it either, because the activation
    broker builds its environment at logon. Executing the packaged binary
    directly fails with `Access is denied`.
  - **A command-line argument is the right lever, and it works.** Being Electron,
    the app honors `--user-data-dir=<path>` at the Chromium level, with no
    environment variable involved — verified by launching with the flag alone and
    watching a complete 27-entry Electron userData tree appear in the target
    directory. And a packaged app *can* be handed a command line, unelevated, via
    `IApplicationActivationManager::ActivateApplication` (AUMID
    `Claude_pzs8sxrjxfjjc!Claude`). Verified end to end: `ACTIVATED pid=12604`,
    27 entries in the profile directory, while the already-running packaged
    instance carried on untouched — so the single-instance lock is per profile
    directory here as on macOS.

    The catch that hid this: `ActivateApplication` is a shell API and returns
    `E_ACCESSDENIED` from a non-interactive logon, which is what an SSH session
    gets. So does `Invoke-CommandInDesktopPackage`. Both work from the user's
    interactive session, which is where a tray app already lives. An earlier
    revision of this file concluded from those denials that the whole approach
    was impossible, and then that a 577 MB unpackaged copy was the only way
    through. Neither is true; no copy is needed.

    A bonus over the macOS path: because the argument sits on the main process's
    command line, working out which profile a running instance belongs to is just
    `Win32_Process.CommandLine` — no `KERN_PROCARGS2` equivalent, no memory
    reading.

    Not yet verified: two accounts signed in side by side on Windows. What's
    verified is that the profile directory is honored and a second instance runs
    against it.
  - **Icons can't be tinted.** No Dock, and the taskbar icon comes from the signed
    package, so the APFS-clone trick has no analogue.

  What Windows gets today: session orbs, the tray icon and menu, click-to-focus,
  chat names and colours, the settings window, persisted settings under
  `%APPDATA%\Orbweaver`, **and the profile section** — `LaunchWindows` passes
  `--user-data-dir` through `ActivateApplication`, and `WindowsProcessScan` reads
  it back off `Win32_Process.CommandLine`, the equivalent of `KERN_PROCARGS2` on
  macOS with no memory reading needed. What does *not* port is the tinted Dock
  icon, for the reason above, and the LaunchServices URL routing, which has no
  Windows analogue to work around.
- **WSL + tmux is not covered.** The Windows hook is PowerShell running
  outside the Linux environment, so it never sees `$TMUX`; clicks on those
  orbs behave as they always have (activate the terminal window).

There's also a **status-bar icon** — macOS menu bar, Windows notification
area — that's there whether or not any session is running. Its color tracks
the most urgent session (amber if any session needs you, violet if any is
working, otherwise slate — or whatever you've set those three to, since the
icon is re-tinted to match), and its menu lists the live sessions by chat name
(falling back to folder name, same as the orbs, and truncated if it runs
long) — click one to jump to its terminal, same as clicking its orb. Two
sessions that end up with the same label get a short session-id suffix so you
can tell which is which. The menu is also the app's only permanent control
surface, since with zero sessions there are no orbs to right-click:
- **Show orbs** — hide the orbs and run status-bar-only. Sessions keep being
  tracked, so the icon and menu stay live. Remembered across relaunches, along
  with everything else in the settings window. This means every orb, the
  account usage orbs included.
- **Show usage orbs** — hide or show only the account usage orbs, leaving the
  session orbs where they are. Also remembered across relaunches, as
  `showUsageOrbs` in `settings.json`; until you flip it, it follows **Show
  orbs**, so upgrading with your orbs hidden doesn't bring the usage orbs back.
- **Reset all sessions to idle** — the bulk version of an orb's
  right-click reset, for an orb whose process is alive but whose colour is
  stuck. It used to be the tool for clearing up after Ctrl+C'd sessions as
  well; that part is now largely automatic, because a session whose process
  has gone loses its orb on the next scan and its leftover file a few minutes
  later (rules 3 and 5 under pruning below).
- **Settings…** — a small preferences window, grouped the way macOS groups
  its own: **Orbs** (show them at all, and **"Keep orbs for"** — 1 minute
  through 4 hours, or **Forever**, covered under pruning below), **Orb
  colours** (one colour picker per state, plus a **Reset** that puts the
  shipped three back), **Claude Desktop** (window tinting) and **Profiles**
  (per-profile name, colour and what the colour applies to). Everything applies
  as you change it and is written to disk immediately — the colour pickers wait
  a quarter-second after you stop dragging, since they'd otherwise rewrite the
  file on every pointer move, but the orbs and the menu-bar icon follow the
  spectrum live either way. There's no OK or Cancel, and on macOS no Done
  button either — Escape, Cmd-W or the window's close button, like any other
  Mac window.

  Two things a custom colour doesn't reach. The orb's letter and its plain
  hairline border stay near-white, so a very pale fill makes the letter hard to
  read — the fills are meant to be saturated. And the **app icon** (Dock,
  Finder, the .exe) keeps the defaults permanently: it's baked into the bundle
  at build time, and rewriting an installed app at runtime is exactly the
  privacy wall the Claude Desktop Dock-icon tinting already has to work around.
- **Quit Orbweaver**.

On macOS the menu opens on a left-click of the menu-bar icon. On Windows it's
a **right-click**, and there's one wrinkle worth knowing: Windows 11 does not
put newly registered tray icons on the taskbar. It files them in the hidden
overflow behind the **`^`** chevron, so after the first launch you'll find
Orbweaver there — drag it onto the taskbar once to pin it (that's what
sets `IsPromoted` in `HKCU\Control Panel\NotifyIconSettings`, which Windows
then remembers). Nothing to configure in the app; it's how Windows 11 treats
every new icon.

### Voice dictation (optional, off by default)

Turn on **Enable voice input** in the settings window and hovering an orb
fades in a small mic badge over its corner. Click it, speak, click again (or
wait 30 seconds) to stop. What you said is transcribed **entirely on this
machine** — no cloud speech-to-text service, no Anthropic API call, nothing
sent anywhere — and typed into that session's terminal for you to read over.
**Enter is never pressed for you**; a misheard word is easy to fix or discard
before it becomes a prompt.

That "entirely on this machine" part is the point, not an afterthought: this
has to work on a plain Claude subscription rather than API billing, so the
whole pipeline avoids anything that would need its own separate account or
per-minute charge. Transcription is [Whisper.net](https://github.com/sandrohanea/whisper.net)
against a small English-only model (`ggml-base.en`, downloaded once — about
150MB — the first time you turn the setting on, cached beside `settings.json`
so it isn't fetched again). Typing the result in reuses the exact terminal/
tmux-pane identification click-to-focus already does (see above and
`TerminalFocuser.cs`); dictation just adds a second step after focusing —
typing the words in — rather than a new way of finding the pane.

**None of this has been hand-verified on a real machine yet** — it's new, and
this repository is deliberately careful about that distinction elsewhere (see
`docs/*-findings.md`). What's true by construction versus what still needs a
real run-through:

- **tmux (macOS)**: reuses the pane resolution described above, then runs
  `tmux send-keys -t <pane> -l "<text>"` — literal mode, so tmux won't try to
  interpret the words as key names. Should work wherever click-to-focus
  already does; not yet confirmed against a live session.
- **Non-tmux macOS** (iTerm2, Terminal.app, or just whichever terminal is
  frontmost): after focusing, runs `tell application "System Events" to
  keystroke "<text>"`. This needs **Accessibility** permission — a *different*
  grant from the Automation permission click-to-focus uses, under System
  Settings → Privacy & Security → **Accessibility**. Not yet confirmed whether
  macOS prompts for it automatically the first time or whether it has to be
  added by hand; if dictated text silently doesn't appear, check there first.
  Like the Automation grant, expect it to be tied to the app's code identity —
  a rebuild may invalidate it the same way (`tccutil reset Accessibility
  io.github.wtvamp.claudebuddy` to force a fresh prompt).
- **Windows**: focuses the terminal the same way a click does, then types the
  words via `SendInput` (Unicode key events, not `SendKeys` — dictated text
  isn't written in `SendKeys`'s escaping language). Not yet run against a real
  Windows Terminal session.
- **Microphone capture**: [PvRecorder](https://github.com/Picovoice/pvrecorder)
  opens the input device directly; on macOS this needs the
  `NSMicrophoneUsageDescription` Info.plist key (present in
  `tools/build-macos-app.sh`) and, on a hardened-runtime signed build, the
  `com.apple.security.device.audio-input` entitlement — believed necessary by
  the same reasoning as the Automation entitlement, not separately confirmed.

If you turn this on and something above doesn't work as described, that's the
gap this section is flagging — not a contradiction of it.

### High-quality voice (optional, off by default)

The speaker button on an orb's flyout reads the latest assistant turn aloud. On
macOS that uses `say` with Apple's Enhanced and Premium voices and sounds good.
On Windows the best voice any third-party app can reach is `Microsoft Zira
Desktop`, which is over a decade old and sounds it.

Windows *does* ship better voices, and they are deliberately out of reach.
Narrator's natural/HD voices — the ones you add under Settings → Accessibility →
Narrator → Add natural voices — install as model data that registers no voice
token in either the SAPI5 or `Speech_OneCore` registry hive. They are invisible
to `System.Speech` and to WinRT's `SpeechSynthesizer.AllVoices` alike, and the
only bridge that exists works by extracting encryption keys out of system files.
Microsoft's own on-device neural TTS (Azure Embedded Speech) is available by
application only, to customers with a direct Microsoft account team. So the only
way for this app to sound better on Windows is to bring its own model.

**High-quality voice (experimental)** in the settings window does that. It
downloads a neural speech engine and its model — about 300 MB in total, once —
into `%APPDATA%\Orbweaver\speech-engine` (`~/Library/Application
Support/Orbweaver/speech-engine` on macOS), and speaks entirely on this
machine. No cloud service, no API key, nothing leaves the computer, same as
dictation.

It is offered on macOS too, even though Apple's voices are already decent: some
people prefer Kokoro's, and the engine turned out to be genuinely portable. The
one thing that isn't shared is playback — macOS synthesises to audio and plays it
with `afplay` rather than through KokoroSharp's own OpenAL path, which crashes
before making a sound. `docs/macos-neural-voice-findings.md` has the evidence.

Worth knowing before you turn it on:

- **It takes a few seconds to start talking** — roughly three, against about half
  a second for the built-in voices. Most of that is loading the model and its
  phoneme lexicon. The speaker button turns amber with an hourglass while it
  works and blue with a stop square once audio is playing, so the wait is
  visible rather than mysterious.
- **It costs real CPU**: about one core-second per second of speech, against a
  fifteenth of that for the built-in voices, deliberately capped at two threads
  so a background utility can't commandeer the machine. Nothing is used while
  it's silent.
- **Nothing ships in the installer.** The engine is a separate downloaded
  process, so the app stays the same size and anyone who doesn't enable this pays
  nothing for it — on either platform.

Built on [Kokoro](https://huggingface.co/hexgrad/Kokoro-82M) via
[KokoroSharp](https://github.com/Lyrcaxis/KokoroSharp); the voices are
Apache-2.0 and their licence travels inside the downloaded bundle.

#### Adding voices

Drop `.npy` Kokoro voice files into `%APPDATA%\Orbweaver\voices`
(`~/Library/Application Support/Orbweaver/voices` on macOS) and they
appear in the picker alongside the bundled ones. That directory is deliberately
outside the engine's own folder, which an upgrade replaces wholesale — anything
put beside the bundled voices would be deleted by the next release.

The filename matters more than you'd expect: Kokoro reads the language and
gender from its prefix, so `af_` (American female), `am_` (American male),
`bf_`/`bm_` (British) are what make a voice show up in the picker. A prefix
claiming another language is what hides one — `zf_mine.npy` is filed under
Mandarin and filtered out of an English list. A name with no recognisable prefix
at all is *not* dropped; it falls through to the American English list and
appears like any other voice. Copying the naming of the bundled ones is still
the safe move, since it's the prefix that decides how the voice is treated.
This is also where a blended persona voice is written — see *A voice can be a
blend* — which is why a blend wears the prefix of its first part.

Worth knowing what a Kokoro "voice" is before hunting for more: it's a 510 KB
array of style vectors for that one model, not an engine and not a recording. So
files from other systems — Piper's `.onnx` voices, SAPI voice packs, RVC `.pth`
models — are not interchangeable with it, and the 54 that ship are essentially
the whole published set.

### Speaking with something else entirely

If you want a different engine, a different voice, or a chain of both, point the
app at your own command and it will use that instead of anything built in:

```jsonc
// %APPDATA%\Orbweaver\settings.json  (~/Library/Application Support/… on macOS)
"speakCommand": "C:\\tools\\my-voice.cmd",
"speakCommandArgs": ["--voice", "whatever"]
```

Its voices then appear in the **Speak voice** picker alongside the built-in ones,
marked `(custom)` — the system voices are marked `(system)` and the neural ones
`(Kokoro)`. Picking a voice is what selects the engine, so all three are
available at once rather than one hiding the others.

The play button beside the picker lets you hear a voice before choosing it. It
speaks one fixed sentence in the voice the picker is showing, on that voice's
own engine — and if you haven't opened the list yet, in the voice a real
read-aloud would use. A Kokoro voice takes a few seconds to start, so the button
turns amber with an hourglass until audio begins, then blue with a stop square;
pressing it in either state stops the preview. Choosing a different voice or
closing the window stops it too, and starting a read-aloud from an orb replaces
it, since only one voice ever speaks at a time. With a custom command, the
preview runs your command exactly as a read-aloud would (the voice in
`CLAUDEBUDDY_VOICE`, the sentence on stdin); if it fails the button just goes
back to idle, and no system voice is substituted. The preview uses this global
voice: an orb whose persona sets its own voice speaks that one instead.

The whole contract:

- The text arrives on **stdin as UTF-8**. Not as an argument — an assistant turn
  runs to 1500 characters of quotes, apostrophes, newlines and code punctuation,
  and a pipe has no escaping rules to get wrong.
- **Exit when you've finished speaking.** The app treats your process being alive
  as "speaking", which is what makes the flyout's speaker button show a stop
  square.
- **Being killed means stop.** Pressing the button again kills your process; you
  don't need to handle anything.
- Optionally, print `speaking` on stdout the moment audio actually starts, and
  the button will show an hourglass until then instead. Skip it and the button
  simply shows stop for the whole run.
- Optionally, honour the **Speech volume** slider: the level arrives in the environment variable `CLAUDEBUDDY_SPEECH_VOLUME`, a decimal from `0` (silent) to `1` (full), always written with a dot (`0.5`, never `0,5`) and always set, `1` included. Ignore it and your command speaks exactly as before; the settings row says the level only applies if the command reads it. For a command that ends by playing a file on macOS, that can be as little as `afplay -v "${CLAUDEBUDDY_SPEECH_VOLUME:-1}" "$wav"`.

That's it — no plugin API, no manifest, nothing to compile against. A batch file
that pipes stdin into some other tool is a complete implementation. Arguments go
through `ArgumentList`, so paths with spaces need no quoting of your own.

#### Letting it offer more than one voice

If your command can speak in several voices, tell the app how to list them and
they each get their own entry in the picker:

```jsonc
"speakVoicesCommand": "C:\\tools\\my-voice.cmd",
"speakVoicesCommandArgs": ["--list-voices"]
```

- It should print **one voice name per line** on stdout and exit. Nothing else is
  parsed.
- The chosen name reaches `speakCommand` in the **`CLAUDEBUDDY_VOICE`**
  environment variable. Not as an argument: `speakCommandArgs` is yours, and
  appending a positional argument would break a wrapper that takes fixed ones. A
  command that ignores the variable keeps working.
- `speakVoicesCommandArgs` is deliberately separate from `speakCommandArgs`. One
  script usually serves both roles by branching on a flag, and sharing one list
  would hand `--list-voices` to the speaking call too — which would then list
  voices instead of talking.
- Leave `speakVoicesCommand` unset and the picker shows a single **Custom
  command** entry, meaning "this command picks its own voice".

The listing command is run while the settings window is being built, and is given
ten seconds before it's killed — a wrapper that hangs shouldn't hang the UI with
it. The result is cached until the window is reopened.

Two deliberate consequences. Your command takes precedence over both built-in
engines, and if it fails to start the app **does not** quietly fall back to a
system voice — it reports the failure on stderr and stays silent, because a
silent substitution looks like your engine working badly rather than not running
at all. And whatever is on the other end is yours to choose and yours to license;
the app makes no assumptions about it, exactly as it makes none about the hook
script it asks you to wire into Claude Code.

Settings-file only, with no row in the settings window: a free-text command box
invites pasting something and hoping, and this belongs next to the hook JSON with
the rest of the power-user surface.

### Claude Desktop profiles (macOS)

Unrelated to session monitoring, and sharing nothing with it but the menu:
the status-bar menu can run several copies of the **Claude Desktop** app side
by side, each signed into a different Anthropic account. Claude Desktop signs
into one account at a time and keeps that login in its user-data directory
(`Cookies` → `sessionKey`, `config.json` → `oauth:tokenCache`) rather than the
Keychain, so a second account is a second directory — selected with
Chromium's `--user-data-dir` switch, and it takes no single-instance lock, so
the instances genuinely coexist. (`CLAUDE_USER_DATA_DIR` is passed alongside it
and used to be the whole mechanism; Claude Desktop 1.34493.1 ignores it, which
is why the switch is now what actually decides. See the notes below.)

Profiles are **discovered from disk**, not configured: any directory in
`~/Library/Application Support` named `Claude` or `Claude-<something>` that
looks like a real profile (or is empty). `Claude` shows as **Default**,
`Claude-work` as **work**. Each gets a submenu with launch/bring-to-front,
quit, and reveal logs; a filled dot means it's running. **New profile**
creates `Claude-Profile-N` and launches it — sign in there with the second
account. Renaming one means quitting it and renaming the folder, which is
what **Reveal profiles folder** is for. The section is hidden entirely if
`Claude.app` isn't installed.

Each profile gets a **colour**, derived from its folder name so it survives
restarts and needs no config, and that one colour shows up on four surfaces:

- **The tray menu** — a real swatch beside each row (filled = running, hollow =
  stopped). Colour is identity, fill is state, exactly as with the orbs.
- **The Dock** — each created profile launches from its own APFS clone of
  `Claude.app` whose icon is Claude's mark recoloured. 1.5 MB of real disk for a
  754 MB bundle. Default keeps the bundle you installed, icon and all.
- **The window itself** — the frontmost instance gets a coloured border and a
  faint wash, drawn by a click-through overlay pinned to its frame.
- **Light or dark** — each profile's own `userThemeMode`, set from its submenu
  while it's stopped.

Details worth knowing:

- **Why the Dock clone is safe.** A custom Finder icon lives in an `Icon\r` file
  at the bundle root plus a `com.apple.FinderInfo` xattr — both *outside*
  `Contents/`, which is what the code signature seals. The result: `codesign
  --verify` passes, `spctl` still reports "Notarized Developer ID", and the
  CDHash is byte-identical to Anthropic's. That last part is the point — the
  running code identity is unchanged, so the `Claude Safe Storage` keychain ACL
  still matches (stored logins keep decrypting) and existing TCC grants still
  apply. Renaming the app would mean editing `Info.plist`, which forces a
  re-sign and loses all of it, so every clone still calls itself "Claude".
  Only `codesign --verify --strict` objects, over the xattr.
- **Clones go stale after a Claude update.** Squirrel only updates
  `/Applications/Claude.app`, so **Dock icons → Rebuild after a Claude update**
  re-clones. Bundles live in `~/Library/Application Support/Orbweaver/bundles/`
  and are pure cache — deleting them only costs the colours. Each is named
  exactly `Claude.app` inside a per-profile directory, because the process scan
  matches on the path suffix `/Claude.app/Contents/MacOS/Claude`; naming bundles
  after profiles would silently break running-detection for cloned instances.
- **Why the window tint is an overlay rather than real theming.** There is no way
  in: the app has no accent-colour concept (its theme is a `body` class driven by
  `prefers-color-scheme`), Chromium removed `--user-stylesheet` years ago (0
  occurrences in the shipped Electron binary), and remote debugging — the one
  route that could inject CSS — is refused unless `CLAUDE_CDP_AUTH` carries an
  Ed25519 signature over `timestamp.base64(userDataDir)`, verified against a key
  embedded in `app.asar`, bound to that exact profile path and valid for five
  minutes. So the tint is drawn over the app instead. Frames come from
  `CGWindowListCopyWindowInfo`, which gives bounds and owner pid with **no**
  permission prompt (only titles and images need Screen Recording).
- **The tint only follows the frontmost instance.** The overlay is topmost, so
  showing it for a background window would drop a coloured rectangle on top of
  whatever app you were actually using. Windows on other Spaces are skipped too:
  they still count as "on screen" to CGWindowList but report coordinates in that
  Space's frame, far outside any display. Toggle it under **Dock icons → Tint the
  active window**, or in the settings window; like the orb toggle, it's
  remembered across relaunches. Verified
  pixel-exact against a live window, and click-through, so clicks reach Claude.
  Only tested on a single display.
- **`Claude-3p` and `Claude-dev` are skipped.** `-3p` is Claude Desktop's own
  sidecar config directory (`configLibrary/`, `deploymentMode`) that a normally
  launched instance reads and writes — offering it as a profile would point a
  second Chromium at a directory the running app is already using, and
  concurrent access to one user-data directory corrupts leveldb and SQLite.
- **A profile is selected by two things, and only one of them still works.**
  Every created profile is launched with both `--env
  CLAUDE_USER_DATA_DIR=<dir>` and `--args --user-data-dir=<dir>`. The variable
  is what Claude Desktop's own JavaScript reads, and **1.34493.1 ignores it**:
  an instance launched with it pointed at an empty scratch directory left that
  directory empty and opened 45 files under `~/Library/Application
  Support/Claude` instead. Measured with `lsof`, against the installed bundle
  rather than a tinted clone. That is what "it opens the same profile twice"
  was — every row launched a second Chromium onto Default, which is also the
  concurrent-leveldb hazard this feature exists to prevent.
  `--user-data-dir` is Chromium's own switch, handled inside the Electron
  framework rather than in Claude Desktop's JavaScript, so it still works;
  Windows has passed it since the port. Both are sent, so a build honouring
  either lands in the right place, and `--args` goes last because `open(1)`
  hands everything after it to the application untouched.
- **Default is launched differently, on purpose** — plain `open -n -a <path>`,
  with neither selector. Pointing either at the app's own default directory is
  not the same thing to it as omitting them: it suppresses the app's own
  resolution of that sidecar directory, so a tray launch could re-trigger the
  enterprise deployment-mode chooser on an already-configured profile. (This
  used to add "and it would start a second log history under `Claude/Logs/`",
  which was true while the variable was the mechanism and is not true now —
  see the next bullet.)
- **Reveal logs picks by recency, because no fixed answer is right.** Logs used
  to follow the profile — but only because `CLAUDE_USER_DATA_DIR` moved them by
  hand, in Claude Desktop's own JavaScript. `--user-data-dir` is Chromium's
  switch and sets userData only, so on a current build every profile's logs stay
  at `~/Library/Logs/Claude` while the `<profile>/Logs` directory left over from
  when the variable worked sits there looking correct and weeks stale. Reveal
  logs therefore opens whichever of the two was *written to* most recently,
  which needs no opinion about which Desktop build is installed and is the
  question you were asking anyway.
- **Running instances are detected by scanning processes, not by tracking the
  ones we launched** — `proc_listallpids` + `proc_pidpath` to find Claude
  Desktop main processes, then `sysctl KERN_PROCARGS2` to read
  `--user-data-dir` off each one's command line, falling back to
  `CLAUDE_USER_DATA_DIR` in its environment — which is right on a Claude Desktop
  build that still honours the variable, and a misreport on one that doesn't:
  there, an instance carrying only the variable is really on Default, and
  reading it as the profile's hides a second Chromium on Default rather than
  counting it. Nothing in argv distinguishes the two cases, so this is a known
  cost of keeping the fallback, not an oversight. So an instance you
  started from the Dock shows up too, and the state survives restarting Claude
  Buddy. (Not `ps eww`: it prints the environment space-separated, and every
  profile path contains a space — `Application Support` — so its output can't
  be parsed back into paths.)
- **Quit is a real quit on macOS**, an Apple Event via `NSRunningApplication`,
  so it runs the app's shutdown and can be refused — by an unsaved-work dialog,
  or by a Cowork VM or local-agent session. A refusal shows up as *"allow
  Automation"* if it was a permission problem, and after a timeout the item
  becomes **Force quit**, which needs a second deliberate click. Nothing on
  macOS ever escalates to a kill on its own.
- **On Windows there is no such thing, so Quit asks and then terminates.**
  Measured on a real installed build: `WM_CLOSE` makes Claude Desktop hide to
  the tray and keep running, and `WM_ENDSESSION` — the message Windows' own
  shutdown sequence uses, which Electron is documented to honour where
  `WM_QUERYENDSESSION` is ignored — did nothing across two instances. There is
  no external "please quit" for this app. So Quit posts `WM_CLOSE` to every
  window of the process, waits 2.5s off the UI thread in case a future build
  does honour it, and otherwise ends the process tree. Measured end to end at
  ~2.5–3.2s from click to gone.

  That is safe, and it was measured rather than assumed: three
  kill-and-relaunch cycles on a live profile, `PRAGMA integrity_check` on all
  five of its real SQLite stores (`Network\Cookies`, `DIPS`,
  `Network\Trust Tokens`, `Shared Dictionary\db`, `WebStorage\QuotaManager`),
  15 checks, every one `ok`, and the profile started clean each time. Chromium
  is built to survive abrupt termination — it has to survive power loss. The
  corruption this project is careful about is a *different* failure: two
  instances sharing one userData directory, which is what `LaunchGate` and the
  re-scan inside it exist to prevent. Conflating the two is what kept Quit
  broken longer than it needed to be.

  **Force quit stays in the menu**, now as a fallback rather than the routine
  path. It also can no longer strand an instance: the offer used to expire
  after 60s while the app was still running, and because
  `Process.CloseMainWindow()` only finds *visible* windows, a second Quit on an
  already-hidden instance failed with *"couldn't quit"* and left no route to
  end it from the app at all.
- **The auto-updater is shared.**
  `~/Library/Caches/com.anthropic.claudefordesktop.ShipIt/` is keyed by bundle
  id, not by profile, so two instances updating at once can collide. Nothing
  the app can do about it.
- **Each profile is a separate device** as far as the server is concerned —
  its own `ant-did`.
- `ORBWEAVER_PROFILE_ROOT` (formerly `CLAUDE_BUDDY_PROFILE_ROOT`, which still works) overrides the directory profiles are discovered
  in, which is how to try this out without touching your real one.
- `ORBWEAVER_BUNDLE_ROOT` (formerly `CLAUDE_BUDDY_BUNDLE_ROOT`, which still works) overrides where the cloned, recoloured `Claude.app`
  bundles are cached (normally
  `~/Library/Application Support/Orbweaver/bundles`). Same purpose: the cache
  holds real 753MB clones whose icons you are looking at, so anything poking at
  it — a test, or a manual experiment — should be pointed somewhere else first.
  Deleting either directory costs nothing but the coloured icons, which are
  rebuilt on next launch.

It works by watching a small folder in the OS temp directory
(`%TEMP%\orbweaver\` on Windows, `$(getconf DARWIN_USER_TEMP_DIR)/orbweaver/` on macOS) that
fills up with one JSON status file per session — `<session_id>.txt`,
containing `{"state": "...", "cwd": "...", "title": "...", "color": "...", ...}`
— written by a tiny script that Claude Code hooks invoke:
`OrbweaverHook.ps1` (PowerShell, Windows/WSL) or
`OrbweaverHook.sh` (bash, macOS). No network calls, no polling of Claude
Code itself, no persistent process beyond the hook calls themselves.

An orb goes away when any of six things happens.

1. **Its `SessionEnd` hook fires** — a clean exit like `/exit` — which deletes
   the status file outright.
2. **Another session id from the same process has overtaken it.** A `claude`
   process mints a new session id whenever you `/clear`, resume, or start a new
   conversation, and the hook writes a *new* status file each time — nothing
   deletes the old one, because `SessionEnd` only fires when the process itself
   exits. Within one pid only the most recently written file is the live
   session, so the rest go immediately. Without this they were invisible to
   rules 3 and 4 alike (the pid is live, the file exists) and one terminal
   showed several orbs for a whole lifetime, some of them stuck on a `generating`
   they'd never be told to leave. Sessions running side by side are separate
   processes with separate pids, so this never merges two real ones; files from
   a hook too old to record a pid are left out of it entirely.
3. **Its `claude` process is gone.** Both hooks record that process's pid
   (`session_pid`), and every scan checks whether it still exists; if it
   doesn't, the orb goes regardless of the lifetime below, including under
   Forever, and including a session sitting on `waiting`. This is the Ctrl+C
   case: `SessionEnd` is documented as unreliable on ungraceful termination, so
   the file survives its session, and the pid is what tells "still running"
   from "left behind". A session started under a hook older than this field has
   no pid recorded and falls back to the timer alone.
4. **The lifetime expires** — its file hasn't been touched for however long
   **Settings → Orbs → "Keep orbs for"** says. That's 5 minutes out of the box,
   anything from a minute to four hours, or **Forever**, which never prunes on
   time at all. A session on `waiting` (amber) is exempt from *this* rule
   deliberately: nothing refreshes that file while you're away from an
   unanswered prompt, so timing it out would hide the orb exactly when it's
   trying hardest to get your attention. Rules 2 and 3 still apply to it, which
   is what keeps a Ctrl+C'd prompt — or a `/clear`ed one — from sitting on
   screen forever.

5. **You dismissed it** — right-click → "Dismiss until next activity", which deletes the
   status file the way rule 1 does. Not permanent by nature: the session is
   untouched, so its next hook event writes the file again and the orb comes
   back. That is the point of it being separate from "End this session", which
   stops the process and takes the orb with it through rule 3.

6. **Its turn was backgrounded.** Backgrounding a running turn forks the
   conversation into a background job — the fork takes the title, gets its own
   session id and its own status file, and wears the gear-badged orb — while
   the interactive session it forked from never fires another hook: no `Stop`
   event ends the turn it handed away. Its file freezes on `generating` with a
   live pid and a real terminal, so rules 2, 3 and 4 all wave it through and
   the same conversation draws two orbs, one of them a lie no hook will ever
   correct. Every scan therefore reads the last 32KB of such a session's own
   transcript, and a handoff marker with nothing conversational after it takes
   the leftover orb. It comes straight back the moment anyone types in that
   session again — the transcript grows and the marker stops being the last
   word — and a transcript that can't be read takes nothing, so the failure
   direction is a duplicate orb rather than a hidden session. A session the
   daemon lists as a running job is never asked at all, which is what stops
   the fork (whose transcript inherits the marker) from reading itself as the
   leftover.

   **Such a session also cannot be ended from its orb, and that is deliberate.**
   The leftover is hidden, not gone, and a transcript that could not be read
   leaves it on screen — so it is still possible to right-click one. Its process
   is the window you are reading the background job's conversation in *and* the
   ancestor of the daemon hosting every other job on the machine, which is both
   of the things "End this session" promises never to touch. Right-clicking it
   therefore gets a disabled row naming how many background jobs are at stake
   instead of the ordinary one. On macOS ending it used to kill only that
   window, leaving the job running with its transcript intact; on Windows the
   same gesture kills the whole process tree, so it would have taken the daemon
   and every background job with it. Close the terminal if you want the window
   gone, or end the job from the job's own orb.

**The app also deletes status files it is sure are finished with.** Until
recently nothing did, apart from the `SessionEnd` hook — so a Ctrl+C'd session's
file stayed in the temp directory for good, and a finished background job's
stayed *and could never be caught*, because the pooled worker behind it is kept
alive on purpose and so its pid answers forever. Directories with dozens of them
were normal. Every scan now looks for the three facts that mean a session is
genuinely over — **its process has exited**, **the daemon says its job is
done**, or **its own transcript records the turn being handed to a background
job with nothing having happened since** — and deletes the file about ten
minutes after it first sees one. The third is the only one of them that deletes
a file whose process is still alive, and what makes that safe is particular to
it: the conversation fires its hooks under the fork's session id now, so
nothing will ever write that file again. If the interactive session is used
after all, its next hook event writes it back from scratch, exactly as after a
dismissal.

The ten minutes is a grace period, not a delay for tidiness: the evidence can be
briefly wrong (a pid that could not be read for a moment, a job reported done
just before it is resumed), and the clock restarts the instant the evidence goes
away. Nothing else counts as evidence — not a quiet session, not one whose orb
was pruned by "Keep orbs for", not one nothing could be clicked through to. Those
are statements about what this app can *see*, and a status file is the only place
a live session's terminal coordinates and colour live. If the app does delete one
it should not have, the session's next hook event writes it back.

Right-click → "Reset this session to idle" is still there for a local CLI
session whose process is alive but whose orb is stuck amber. It changes only
Orbweaver's local status record and the next hook event can replace it with
the session's real state. OpenClaw sessions instead say that OpenClaw controls
their state, and remote-control sessions say that their other machine does;
Orbweaver does not offer a reset that cannot change either one.

**Scope**: this only tracks Claude Code sessions that read a `settings.json`
you've wired up per step 2 below. Each Claude Code install — WSL (per Linux
user), native Windows, macOS — has its own, unrelated `settings.json`, so a
session won't show up until you add the matching hooks to *its* config.
The app itself doesn't care where a status file came from. On Windows, both
WSL and native Windows hooks ultimately run `powershell.exe` as a normal
Windows process, so `$env:TEMP` resolves to the same real folder either way
and their orbs happily stack together in one running `Orbweaver.exe`.
This is just a matter of wiring more hook configs, not a hard limitation — the
Windows installer, `install-windows-hooks.ps1 -Wsl`, and the running app's
Settings window (see below) all reach every WSL distro's *default* Linux user
automatically. A second Linux user account inside the same distro is the one
combination left unwired, since that needs hooks added inside *their* account
specifically — the "By hand" section further down still covers that case.

## Claude Desktop sessions

A Claude Code session started from the Code tab of the Claude Desktop app has no terminal at all: no tty, no `TERM_PROGRAM`, no tmux pane. The hook still fires for it, and what it records is the one thing that tells it apart from a terminal session, an `entrypoint` field holding Claude Code's own `CLAUDE_CODE_ENTRYPOINT` (`claude-desktop` for Desktop, `cli` or `sdk-cli` elsewhere). Only a Claude Code file carries it; Codex and Grok files write it empty, and the hook keeps just `A-Z a-z 0-9 _ -` from the value so it can never break the JSON. A file from an older hook has no such key and reads as not Desktop-hosted, which is what it was.

The hook records one more field for such a session, `host_session_id`, written right after `entrypoint`: Claude Desktop's own id for the chat, from `CLAUDE_CODE_HOST_SESSION_ID` (`local_<uuid>`), under the same rules (Claude Code only, empty for Codex and Grok, reduced to `A-Z a-z 0-9 _ -`). Desktop keeps a record per chat at `<profile>/claude-code-sessions/<uuid>/<uuid>/local_<id>.json`, and when Remote Control is on for the chat that record lists the claude.ai session it is bridged to. The app uses the id to open that one record, in whichever Claude Desktop profile folder holds it (`Claude`, or a `Claude-<Name>` clone), and re-reads it only when its modification time changes, so turning Remote Control on or off with `/rc` shows up while the session runs. A status file from an older hook has no such field and the app finds the record by the Claude Code session id instead, refusing the answer if two live records claim it. A chat bridged this way is one orb, not two: the matching cloud-roster row is not given an orb of its own. The record location is measured on macOS and unmeasured on Windows, see `docs/claude-desktop-sessions-findings.md`.

The app uses that field to keep such a session's orb rather than dropping it for having nowhere to focus, and clicking the orb brings Claude Desktop forward instead of trying to find a terminal. It cannot jump to the exact conversation, and typing goes through Claude Desktop, not the orb's chat panel. Updating the app does not rewrite an installed hook; re-run the hook installer (or let the app refresh its copy of the script) so Desktop sessions start recording the field. `docs/claude-desktop-sessions-findings.md` separates what was measured on a Mac from what is assumed for Windows.

## Background jobs and parked sessions

Claude Code can run work with nobody sitting in front of it: a background job
(`claude bg-...`, or one dispatched from `claude agents`) runs inside a pooled
worker with no terminal of its own. Those sessions fire the same hooks as any
other, so they have always had orbs — and until recently they were drawn
identically to a session someone was typing in. Fifteen orbs breathing away on a
machine whose owner considered it idle is what prompted this section.

Three things now say what they are.

- **A gear badge (⚙)**, bottom-right, the same slot the `⇄` badge uses for a
  session on another machine. It marks a background job whether or not anything
  is happening in it: the badge says what a session *is*, and that does not
  change while it runs.
- **Dimming.** A job sitting between turns — its worker alive and resumable,
  nothing in flight — is drawn at reduced opacity and stops breathing. So is a
  team member whose lead has gone. The orb keeps its colour and its letters, so
  you can still find it; it just stops claiming to be busy. Work resuming
  restores it on the next scan, which is about two seconds.
- **Clicking one opens it.** There is no window to jump to, so the click runs
  `claude attach` on that session in a terminal instead. A team member whose
  pane is alive in a tmux server nothing is attached to gets a terminal attached
  to that server, landing on its pane. Both are macOS only for now.

Where "between turns" comes from: `claude agents --json`, which the app already
asks about once per scan at most, and only when something on the machine could
be a background session — a machine running nothing but terminal sessions never
pays for the question. The daemon's answer is cached for about ten seconds, so
an orb can take that long to go dim; going *bright* again is immediate, because
the session's own status file reports the new state instantly and the app
believes the fresher of the two. An orb that is late to dim says nothing is
happening a few seconds after it stopped; an orb that was late to brighten would
be a lie about work you are watching happen.

Nothing here hides an orb. A parked job is real, resumable and worth clicking,
and how long a quiet session stays on screen is what **"Keep orbs for"** is for.

**Messaging one.** A background job or an `--agent` child never has a terminal
to type into or attach to at all, on any machine — the ⚙ badge above is what it
is, not a temporary state. Its chat panel offers a send anyway: the message is
handed to Claude Code's own IPC socket for that session rather than typed
into a pane that doesn't exist, and it reads at the session's next turn, not
immediately — the composer says so ("Message it — it reads this at its next
turn") rather than implying a pane it doesn't have. It arrives as a message
from Orbweaver, not as keystrokes, so **built-in slash commands don't run**
this way, though a project's own custom skill commands do, since those are
just instructions the model reads. This works both for a background job on
this machine and, over the mirror link, for one on a peer machine — the same
mechanism either way, just addressed through the far Buddy instead of straight
to the socket. See `docs/headless-delivery-findings.md` for what was measured.

**A message can be held.** If that session runs without permission prompts, Claude Code keeps a message from another session in a held queue until someone approves it in the session itself, and Orbweaver's "sent" only means the bytes were not refused. Settings → Claude Code has a switch, **Let orbs message sessions directly**, that adds `crossSessionInbound: "accept"` to the account's `settings.json` once you confirm it; see "Letting orbs message sessions that skip permission prompts" under "Wire up your agent CLIs" for exactly what it writes and how to undo it.

## Chatting with a session from its orb

Hover an orb and the flyout has a keyboard button (⌨). It opens a small panel
under the orb with that session's conversation in it — what it said, what it is
thinking, the tools it reached for — and a line to type in.

**It is the same conversation as the terminal's, not a copy.** Claude Code
writes every session's transcript to a file, the hook already tells Orbweaver
where, and the panel reads it. So anything you type in the terminal shows up in
the panel. And sending from the panel types into the session's tmux pane, so
anything you send from the orb shows up in the terminal too, exactly as if you
had typed it there. There is no second conversation to get out of step.

**A conversation on an OpenClaw gateway is live while its panel is open (CB-270).** The app holds that conversation's own message stream for as long as a panel is open on it and lets go when the last one closes, so a run streams into the panel word by word instead of freezing at its first few. The reply is drawn the way history draws it: each tool the agent reached for is one line in the transcript (`· name  argument`, the same idiom Claude Code's own transcripts use), between the part of the reply before it and the part after, and a tool that reported an error turns its line red, with the reason on hover. A tool-using run appears once, not as its steps and then the gateway's rollup of them. This applies to every chat surface, Discord and WhatsApp included, in history as well as live; with no panel open nothing is held, and a gateway that refuses the stream leaves a one-line note in that conversation and carries on without it.

**A conversation an agent answers in place has run controls (CB-270).** A chip below the header names the model, thinking level and (when on) fast mode the conversation is running on, and clicking it opens a flyout to change any of them, with a Default choice for each that sends the setting back to what applies when nobody chose, and a time limit of 2, 10, 30 or 60 minutes on what you send next (never "no limit"; the default is the gateway's own). The changes are the gateway's, so every client sees them. The thinking levels offered are the model's own, shown by their labels and sent by their ids. On an agent's main session the model also changes the model its scheduled reminders and heartbeats run on, which the chip's tooltip says. Pasting a picture into such a conversation sends it with your message. None of this appears on a Discord or WhatsApp conversation, where the model is the channel's configuration and changing it would change how the agent answers everyone else there, or when replying is off.

**The header says which conversation this is, and where it is happening.** The
name and the picture on the first line, the room or the place on the second,
and under those the facts that are true whether or not anybody has named the
session: what Claude Code calls this chat and the directory it is working in,
written `~/Source/Claude-Buddy`, with the whole path in a tooltip when the
panel is too narrow for it — then the machine it is running on, dimmest and on
a row of its own. (Two rows rather than one because a panel opens 340 points
wide and three facts do not fit across it; the portrait beside them is taller
than all three lines together, so the second row costs the header no height.)
The session's own name is left out when the line above already says it, which
is the ordinary case for a local session and stops the header saying one thing
twice; a `CLAUDE.md` persona or an OpenClaw room taking the first line is what
gives it somewhere to go. A conversation in a room has no directory on this
disk, so it shows the machine alone. **The machine is named always, and drawn
in the session's own colour when it is not this machine** — a panel open here
on a session running on the Mac mini says so, rather than leaving you to work
it out.

Two honest limits. The panel updates a **block at a time** rather than a word at
a time — each thinking pass, each tool call and each paragraph appears as it
finishes, a few seconds behind the terminal's own streaming. And a half-typed
draft is not shared: the panel keeps its own, and so does the terminal.

Clicking the orb still goes to the terminal. That is what a click has always
meant here and the panel is a second destination, not a replacement — which is
why it's a separate button rather than a change to the click. (Gateway orbs have
no terminal to go to, so for those the click opens the panel directly.)

**Typing back is a second switch, off by default:** Settings → Claude Code
sessions → **Allow replying to sessions**. With it off the panel is a live view
of what your sessions are doing. With it on you can also type into them, answer
their permission prompts, and interrupt a run. Seeing what a session is doing
and being able to drive it are different powers, so the second one is asked for
separately — the same split the OpenClaw section below makes, for the same
reason.

**A session with no pane stays read-only unless it has a live messaging
socket.** The only way to type into one running under something other than
tmux is to bring its terminal to the front first, which defeats the point of
chatting from an orb; dictation already does that and is welcome to, but a chat
panel that raised a window on every message would not be one. A background job
or an `--agent` child never has a pane to bring forward at all — for those the
panel falls back to messaging instead, per "Messaging one" above, rather than
refusing outright. The input box says which is true rather than being greyed
out either way.

When a session stops for a **permission prompt**, the panel says so and offers
the dialog's own options as buttons. It reads them off the pane with
`tmux capture-pane` rather than assuming what "1" means — the dialog is drawn by
the terminal UI and never reaches the transcript, so the screen is the only
place its wording exists. If it can't read the dialog it says only "answer in
the terminal", because a button labelled "Approve" that sent something else
would be worse than no button. That parsing has a test suite of its own
(`dotnet run --project tests/TranscriptTests`) whose fixtures are transcribed
from real captures.

## Starting a new chat

Start a fresh conversation without opening a terminal by hand first, from the tray's **New chat…** item or an orb's right-click menu.

The **OpenClaw** row has two modes. **New conversation** starts a fresh session with the agent you pick, as before. **Open existing** lists every conversation your gateway has — including ones whose orb has aged out or been hidden — with the agent, a DM / Channel / Main badge and roughly when it was last active, filterable by agent and searchable; choose one (double-click, Enter, or **Open**) and its orb comes back with the chat panel open on its history. A channel several agents share opens as one room. Reopening counts as fresh activity for the usual "Keep orbs for" window only, so the orb ages out again afterwards; it does not pin the conversation or change any setting, apart from un-hiding an orb you had hidden. With "Allow replying to agents" off, only Open existing is available and the panel stays read-only. The list is whatever the last 5-second poll saw, so it shows at most the 100 conversations the gateway returns by default.

**Resume** is the other mode of a local CLI's New chat row (**New chat | Resume**; OpenClaw keeps its own **Open existing**). It lists the chosen account's past Claude Code, Codex or Grok sessions from the transcripts already on disk — title, folder, how long ago, how many messages and the folder's persona picture — filterable by folder and searchable, the last 30 days by default with **Older** to reach further back. Choose one (double-click, Enter, or **Resume**) and the CLI starts in a terminal with its resume flag in the session's own folder, under the same account; a resumed session keeps its id, so the orb comes back where you had left it. A session that is already running does not start a second process: choosing it takes you to its orb. A session whose folder has since been deleted is greyed out and cannot be resumed, rather than being resumed somewhere else, and a CLI too old to have a resume flag says so instead of launching. Codex shows no orb until you send its first message, because it fires no hook before then; the dialog says so. Resume works on this machine only, so it is off while another machine is selected. The dialog remembers the last mode per CLI.

An orb's context menu also offers **Resume a session here…** for a local CLI's orb, which opens New chat on Resume with that orb's CLI, account and folder already chosen.

An orb's context menu offers **New chat here**An orb's context menu offers **New chat here**, shown for a local CLI's orb (Claude Code, Codex or Grok) or an OpenClaw orb, and opens the dialog already pointed at that orb's own conversation: a local CLI's orb pre-fills its CLI and folder, and an OpenClaw orb pre-fills the OpenClaw row with that orb's own agent already selected in the picker. It's hidden for anything else — a remote-control orb's session lives on another machine, so there's nothing local or gateway-side to relaunch it from here.

The dialog lists four entries: Claude Code, Codex, Grok, and OpenClaw.

For the three local CLIs, it checks whichever it can actually find on this machine — fresh every time the dialog opens, so installing one and reopening the dialog picks it up without restarting the app — and pairs each with a folder to start it in, offered as a combo of recently-used folders with a **Browse…** button for anywhere else.

A local CLI shows up disabled, with a reason, when it can't be found on PATH or in its usual install locations — the same install locations `ClaudeBinary`, `CodexBinary` and `GrokBinary` already check for everything else in this app.

A local CLI can also be enabled but carry a warning instead: this means the binary was found but its Orbweaver hook isn't installed, so **Start** will open a real terminal running it, but no orb will appear until the hook is wired up (Settings → the CLI's own section, or `install-hooks.sh`/`.ps1` from a terminal).

That's the same rule every orb in this app already depends on: an orb is drawn from a status file the CLI's own hook writes, so a CLI running with no hook installed is genuinely running and genuinely invisible to Orbweaver at the same time.

**An Account picker appears when the selected CLI has a second account configured** — the additional-accounts list in that CLI's own section of Settings. Each CLI offers only its own list, headed by Default. Claude Code launches the chosen account with `CLAUDE_CONFIG_DIR`, Codex with `CODEX_HOME` and Grok with `GROK_HOME`. Default sets none of them, so the CLI uses its usual `~/.claude`, `~/.codex` or `~/.grok`, or whatever the variable already says if Orbweaver itself was started with one. The dialog remembers the last account per CLI. With no extra accounts configured for a CLI, there is no picker, and the picker never appears for OpenClaw. If the chosen account's folder doesn't exist, a line under the picker says what will happen: Codex refuses to start, Grok creates a fresh, logged-out account there, and Claude Code starts first-run setup. **Start** stays enabled, because a folder you're about to set up on purpose is a fine reason to go ahead.

**OpenClaw is the odd one of the four, because there's no local binary and no terminal to open.** Choosing it replaces the folder combo with a picker over the agents your gateway already knows about, sorted by the name you'd recognise rather than by its config id. **Start** doesn't open a terminal at all — it asks the gateway to create a brand-new conversation with the chosen agent and opens it straight into a chat panel, the same panel every other agent conversation in this app already uses.

OpenClaw shows up disabled, with a reason stated directly under the row rather than only in a tooltip, in the two cases where starting a conversation with it can't work at all: **No gateway configured.**, when there's nothing to ask; and **Turn on "Allow replying to agents" in Settings.**, when there's a gateway but this app isn't allowed to start anything on it. That second reason is the same permission `OpenClawChatSession`'s own reply path already requires — creating a conversation needs the same scope replying to an existing one does, so there is no separate toggle to look for. A local CLI's own disabled/warning text is stated the same way, so all four rows read consistently.

## Global hotkeys

Four system-wide hotkeys, all working whether or not Orbweaver has focus:

| Default | Does | Override key |
| --- | --- | --- |
| **Ctrl+Alt+H** | hides or shows every orb, usage orbs included — the tray menu's "Show orbs" checkbox | `toggleOrbsHotkey` |
| **Ctrl+Alt+N** | opens **New chat**, or brings the one already open to the front — the tray menu's "New chat…" | `newChatHotkey` |
| **Ctrl+Alt+U** | hides or shows only the account usage orbs — the tray menu's "Show usage orbs" checkbox | `toggleUsageOrbsHotkey` |
| **Ctrl+Alt+M** | mutes or unmutes every sound Orbweaver makes — the tray menu's "Mute" checkbox | `toggleMuteHotkey` |

Each is reachable without finding the menu bar icon first. **Ctrl+Alt+N never opens a second New chat window** and never closes the one that's open: pressed again, it un-minimises the dialog if needed and brings it forward, wherever it was opened from.

macOS registers them through Carbon's `RegisterEventHotKey`, which asks the window server for one exact key combination rather than a feed of every keystroke, so — unlike an `NSEvent` global monitor or a `CGEventTap` — it needs no Accessibility or Input Monitoring permission. Windows registers the same combinations with `RegisterHotKey` against a hidden window created for the purpose.

Override any of them in `settings.json`:

```json
{ "toggleOrbsHotkey": "Ctrl+Shift+H", "newChatHotkey": "Ctrl+Shift+N", "toggleUsageOrbsHotkey": "Ctrl+Shift+U", "toggleMuteHotkey": "Ctrl+Shift+M" }
```

Modifiers are `Ctrl`/`Control`, `Alt`/`Option`, `Shift`, and `Cmd`/`Command`/`Win`/`Windows`/`Super`/`Meta` (all four spellings mean the same physical key, whichever platform you're on), joined with `+` and ending in one letter or one digit (`Ctrl+Alt+5` is the 5 key). Other keys — `F5`, `Space`, punctuation, a modifier used as the key — are rejected, because neither platform's hook has a code for them yet, and a rejected value falls back like any other. An unparseable value falls back to that hotkey's built-in default rather than leaving it unregistered, so a typo costs you the override, not the feature. If two overrides resolve to the same combination, however they're spelled, the hotkey listed first in the table above keeps it and the later one falls back to its own default — so if `newChatHotkey` names the orb toggle's combination, New chat falls back to Ctrl+Alt+N, a `toggleUsageOrbsHotkey` that clashes with either of the other two falls back to Ctrl+Alt+U, and a `toggleMuteHotkey` that clashes with any of the three falls back to Ctrl+Alt+M. If that default is taken too — the toggle moved to Ctrl+Alt+N, say — the later hotkey registers nothing at all rather than registering one combination twice. Either way a line saying so goes into `hotkeys.log`, beside `crash.log` in the app's log directory. So does a combination the operating system refuses — usually because another app already holds it — naming the hotkey and the combination it tried, so a hotkey that does nothing always leaves a reason behind. There is no settings-window control for any of them yet — `settings.json` is the only place to change them.

## Personas from CLAUDE.md

An orb is normally named for whatever Claude Code decided the conversation was
about, falling back to the folder. **If a project's `CLAUDE.md` says what the
agent working there is called, the orb wears that instead** — its name, its
picture, and the voice it reads a turn out in.

Nothing is turned on and no new file is introduced. It reads the Markdown that
is already beside the work, and a project that says nothing about a persona is
drawn exactly as it was before.

**The fields, in the grammar the OpenClaw workspace files already use:**

```markdown
- Name: Leota
- Profile picture: leota.png
- Voice: Bella
```

A bullet, with or without a bold label, carries all three fields, and so does
YAML front matter — labels are case-insensitive, and the first valid value for
each field wins. A standalone bold field (`**Name:** Leota`) carries all three
as well, except that a name is read from it only underneath a persona heading
— described below — because `| Name | string |` in an ordinary schema table
must not rename an orb, and `**Name**: the value passed to the constructor` is
exactly as realistic a sentence to write in ordinary prose. A two-cell table
row scopes its name **and its voice and picture** to a persona heading the
same way, which the bold field's voice and picture deliberately do not: a real
IDENTITY.md writes `**Voice:** af_bella (Kokoro TTS)` as a bare bold field with
no heading above it, so scoping that arm would stop it speaking, while no
shipped profile has been found writing a voice or a picture as a table row at
all. `Avatar`, `Profile Picture`, `Profile Pic`, `Profile Image`, `Profile
Photo`, `Picture`, `Portrait`, `Photo`, `Image` and `Image Animated` (or
`image_animated:` in front matter) all name the picture; `Voice`, `Voice
Name`, `Speech Voice` and `TTS Voice` all name the voice; `Name` and `Slug`
both name the agent, with `Name` winning when a file states both.

**Front matter carries all three fields, and its quotes are YAML's rather than
part of the value.** A generator that writes

```yaml
---
name: "Leota"
slug: "leota"
image: "avatars/leota.png"
voice: "af_bella"
---
```

has its quotes stripped before any of the above is asked — `name:` reads as
`Leota`, not `"Leota"` — because a quote there is YAML's own syntax rather
than something the writer meant to name their agent with. A bullet, a bold
field or a table cell get no such strip: a quote written there is Markdown a
person typed, and is read exactly as written. `image_animated:` is a second
label for the picture field, not a second field — writing both `image:` and
`image_animated:` keeps the still, because the first one stated wins.

**A marked persona block carries the same front matter inside a fence.** A
generator embedding a persona in a `CLAUDE.md` that already has content in it
cannot use front matter — there is only one set of `---` rules and they belong
to the top of the file — so it wraps the persona in a pair of HTML comments and
puts the fields in a fenced `yaml` block instead:

````markdown
<!-- persona:start -->
### Leota

![Leota](avatars/leota.png)

```yaml
name: "Leota"
slug: "leota"
image: "avatars/leota.png"
voice: "af_bella"
```
<!-- persona:end -->
````

Between `persona:start` and `persona:end`, a ` ```yaml ` (or ` ```yml `) block
is read exactly as front matter is — same labels, same quote stripping, same
first-value-wins. `profile-gen:start` and `profile-gen:end` are accepted as
alternative spellings of the same markers, because the `profile-gen` skill is
the generator that writes this shape today; the contract is *a marked persona
block*, not any one tool's output, so a second generator — or a person writing
one by hand — need not spell another project's name to be understood.

**Everywhere else, a fenced block is still skipped whole** — that is the entire
point of requiring the markers. A `CLAUDE.md` showing you how to write a config
file is the commonest ` ```yaml ` block there is, and a `name:` inside one is
documentation, not a declaration. It stays documentation even under a
`## Persona` heading; only the markers change what a fence means. The heading
and the Markdown image above the fence carry nothing either, the same as
anywhere else: a heading labels what follows rather than stating it.

**"Skipped whole" means every shape, not just prose.** Inside a fence, a
bullet, a bold field, a two-cell table row, a colon-less `Label Value` line and
a sentence are all examples rather than statements — so `- name: Build the
thing` in a pasted GitHub Actions step names nobody, and neither does
`| Voice | af_bella |` in a table showing you the format. The single exception
is the marked block above. This is stated per shape because it was not always
true of all of them: until CB-144 only the prose arm honoured the fence, and a
workflow pasted into a `CLAUDE.md` renamed the orb after its build step.

**Write the picture path however you would write it in Markdown.** A code span
around it and a note after it are both read straight through, which is how real
profiles are written:

```markdown
- Profile picture: `avatars/annabel-lee.gif` (animated, updated 2026-09-09)
```

**A path may be absolute, and it still cannot leave the Markdown's own
directory.** It is read only if it canonicalises inside the directory of the
file that named it — an absolute path that does is read, which is what a
profile generator needs when its persona file is `@`-imported from an
arbitrary directory and a relative path would not survive that; one that
does not is refused, under **escapes root**. A URL and a `data:` URI are
refused whatever they are wrapped in, absolute or not, under **not a picture
path**.

**A labelled field is one whole value.** `- Profile picture: my pictures/leota.png`
names a file whose directory has a space in it, read exactly as written — only
a *sentence* ("Her picture is the file leota.png") has its last word taken as
the path, because a sentence has other words in it that are not part of the
filename. A sentence carrying an absolute path is read as that whole path
too, provided nothing else in the sentence is itself rooted; where a rooted
*fragment* sits ahead of the sentence's own last word, the value is refused
rather than guessed at.

**A sentence works too, because a `CLAUDE.md` is prose.** These three are read:

```markdown
Her name is Leota.
Her profile picture is leota.png.
Her voice is Bella.
```

**One sentence per line**, which is grammar rather than housekeeping: a line is
what gets read, so two of these sharing one make a value long enough that the
bounds below reject it and neither field is set.

The shape is deliberately narrow: an optional possessive (`her`, `his`,
`their`, `its`, `the`, `my`, `your`, `this agent's`, `the agent's`, `agent`),
one of the field nouns, `is` / `should be` / `will be`, and a value. A name or a
voice must be one to three words and at most 40 characters, of letters, digits,
spaces and `_ - ' ( )` — so **"The name is derived from the folder unless the
user renames it"** names nothing, and neither does "Her voice is lovely and warm
and low". A **voice** has one allowance more, described under *A voice can be a
blend* below: it may be a mixture, up to eleven words and 120 characters, if it
carries a percentage and reads as one. A picture must be a path ending in
`.png`, `.jpg`, `.jpeg`, `.gif` or `.webp`. Anything outside that shape is
left alone as the prose it is.

**Under a persona heading, the colon is optional.** A file whose whole purpose
is to describe the agent tends to be written as a list of attributes rather than
as sentences, so inside such a section a bare `Label Value` line is a field:

```markdown
## Attributes

Name Jennifer
Profile Photo cto.png
```

A **persona section** is a heading at any level whose text mentions `persona`,
`attributes`, `identity`, `character`, `profile`, `about me` or `who i am`
(case-insensitively), and it runs until the next heading of the same level or
higher — so a `### Voice` underneath `## Attributes` is still inside it, and a
second `## Build and run` ends it.

**Outside such a section this form is not read at all**, which is the whole of
why it is safe. "Name resolution is handled by the folder" in an ordinary
paragraph is a sentence about naming, and it stays one. Inside a section the
value still has to pass the same bounds every other shape applies, so that
sentence names nothing there either — it is six words long, and a name is at
most three. Fenced code blocks and YAML front matter are ignored exactly as they
were, including headings written inside them — a persona section does not make a
fence readable, and only the markers described above do.

**Which files, nearest first.** From the session's working directory upwards to
the root, each directory contributes `CLAUDE.md`, `CLAUDE.local.md`,
`.claude/CLAUDE.md` and `AGENTS.md`, in that order; `@path` imports inside them
are followed, five hops deep and twenty files at most. **The nearest file that
names a field wins it**, so a repository can set a name and one subdirectory can
override the picture without restating the rest.

**Then, for Claude Code only, your user-level `~/.claude/CLAUDE.md`** (and any
extra profile directories configured in Settings → Claude Code profiles, plus
`CLAUDE_CONFIG_DIR` if the app was started with one). It is last for a reason
worth knowing before you use it: **a persona there applies to every Claude Code
session on the machine that no project has already named.** That is occasionally
what someone wants and is more often a surprise, so put a persona in the project
unless you mean all of them. Codex and Grok sessions read the directory walk
only — their own user-level conventions are a separate question and this does
not guess at them.

**An agent name still wins.** Every member of an agent team inherits the team
session's directory and so would inherit one persona between them, which is the
collision the agent name exists to break. The order is agent name, then persona,
then the session title, then the folder — and **the tooltip still says the
title**, because "who" replacing "which conversation" would cost more than it
gave.

**The security bounds are the same ones the OpenClaw workspace files get**, and
they are what makes reading files nobody was asked about acceptable at all. A
picture path is local, and cannot leave the directory of the Markdown file
that named it — not through `..`, not through a symlink, not as a URL or a
`data:` URI, and not by being absolute: an absolute path is resolved and then
held to the same containment as a relative one, so it is read when it stays
inside that directory and refused, exactly like any other path that tries to
leave, when it does not. Pictures are capped at 16 MiB and Markdown files at
256 KB; anything larger is skipped rather than truncated. The files are
re-read only when one of them actually changes: the app stats them on its
ordinary two-second poll and opens nothing until a size or a timestamp moves.

**A picture that is skipped says so.** One line goes into `persona.log`, beside
the crash log — `~/Library/Logs/Orbweaver` on macOS,
`%LOCALAPPDATA%\Orbweaver\Logs` on Windows — naming the file, the reason (too
large, escapes root, not a picture path, or unreadable)
and the cap, once per distinct message however many sessions ask. Before that line existed an oversized
portrait was dropped in silence and looked exactly like a persona that had named
no picture at all.

**A voice falls back rather than failing.** The name is matched against the
voices this machine actually has — system voices, Kokoro's if the neural engine
is switched on, and a custom command's — exactly first, then by given name
(`Bella` finds Kokoro's `af_bella`), then by an unambiguous shorthand. A voice
that matches nothing, or matches two things, leaves the session speaking in your
global voice. That is deliberate: a `CLAUDE.md` written on somebody else's
machine, or read with the neural engine off, should sound ordinary rather than
silent. `**Voice:** af_bella (Kokoro TTS, rate 1.3)` sets a speaking rate for
the neural engine the same way an OpenClaw profile does; system voices and
custom commands have no rate.

### A voice can be a blend

A voice may also be written as a **mixture of two to four Kokoro voices**, which
is what you want when no single one sounds like the agent you have in mind:

```markdown
## Attributes

Voice is 50% sky and 50% nicole
```

`and`, `plus`, a comma and `+` all separate the parts, and a percentage may lead
its voice or follow it — `sky 60%, nicole 40%` says the same thing as
`60% sky and 40% nicole`. Leave the percentages out entirely and the parts share
equally: `Voice is sky and nicole` is a 50/50 mixture. Each part is resolved by
the same rules a single voice is, so `sky` finds `af_sky`.

**What happens then**: the app averages the parts' style vectors, weighted, and
writes the result once into the same voices directory *Adding voices* above
describes — `%APPDATA%\Orbweaver\voices`, or
`~/Library/Application Support/Orbweaver/voices` — as a real Kokoro voice
named for the mixture, `af_blend_sky50-nicole50.npy` for the example above. It
is built on the first speak and reused after that, appears in the engine's own
voice list, and survives an engine upgrade like anything else in that directory.
Nothing has to be downloaded and nothing about the engine changes.

**Anything the app cannot read as a mixture leaves you speaking in your global
voice**, never in silence — the same rule a single unmatched voice follows. That
covers a part naming a voice this machine has not got (the whole mixture is
refused, not just that part), stated percentages that do not total 100 give or
take one (`60% and 60%` is somebody who meant something else, while 99 and 101
are rounding and are normalised), a percentage on some parts and not others, and
more than four parts. Blends are Kokoro-only, so a mixture is also ignored
outright when the neural engine is switched off. A mixture that could not be
built says why in `persona.log`.

Two bounds worth knowing, both about prose rather than about blends. A sentence
value carrying a percentage may be up to eleven words, but **the percentage is
what buys those words** — without one, "Her voice is lovely and warm and low" and
"sky, nicole and bella" are the same shape, and nothing can tell them apart. So a
*weightless* mixture of three or four parts has to be written as an explicit
field (`- Voice: sky, nicole and bella`), which has never had a word limit; two
weightless parts fit the ordinary three-word bound and need nothing special.

**Almost nothing is written anywhere** — that log, and a blended voice's own
`.npy` if a persona asked for one. The persona itself lives in memory for as long
as the orb does, is never copied into the status file the hooks write, and never
leaves this machine. The picture's *bytes* are not kept either: the persona
remembers where the file is, and the decoded 144-pixel frames an orb actually
draws are the only copy that stays resident — sized by how many frames a
picture decodes to, not by how many bytes it arrived as, which is what makes
raising the file-size cap to 16 MiB cost nothing extra on a machine running
twenty or thirty agents out of one repository.

## Personas, roles and teams

**Keep a pool of personas, give them jobs, group them into teams, and put a team
on a task.** A *persona* is an individual: a name, a picture, a voice and a
personality (the files profile-gen writes, or anything in
the grammar above). A *role* is a job: `pm`, `architect`, `engineer`, `qa`, or any
you add. A *team* says which personas fill which roles. Say "put Alpha on this" in
Claude Code and each member starts as its own teammate, wearing its own orb.

Nothing here is on until you make a file. A project with no pool behaves exactly as
it did, and a team member whose name matches no persona keeps the main session's
persona, as it always has.

**Where the files live.** Three kinds of file, in the same layout at every level:

```
profiles/<name>/<name>.md     a persona
roles/<role>.md               a role
teams/<team>.md               a team
```

Looked up nearest first, and **a nearer file of the same name replaces a farther
one completely** — fields are never merged between two files, so a file says what
applies and nothing else does:

| Level | Where |
|---|---|
| project | `.orbweaver/` in the nearest ancestor directory that has one (and `profiles/<name>/` in any ancestor, as profile-gen writes it) |
| account | the Claude account's config directory: `~/.claude`, or whatever `CLAUDE_CONFIG_DIR` names |
| pool | the folder named by **`ORBWEAVER_PERSONAS`**, else `personaPoolDir` in `settings.json`, else `~/.orbweaver` |
| built-in | the four default roles that ship with Orbweaver (roles only) |

The pool is one folder for every project and every account, so your personas follow
you rather than a login. Use the environment variable for anything started from a
shell and the setting for the tray app, which is launched by launchd or the Start
menu and never sees a shell's environment; the variable wins when both are set. `~`
works in either; a relative path is refused rather than guessed at. Under WSL the
skill's resolver also looks in each Windows user's `.orbweaver` when nothing is named,
and it reads the same `personaPoolDir` the app does (from `settings.json`, wherever the
app keeps it on that platform), so a pool named only in the setting is the same pool to
the orb and to the resolver.
profile-gen's single-persona `persona/persona.md` is recognised in the account and
the pool as the persona named by its own `slug:`, so an existing setup needs nothing
moved.

**Roles** are Markdown with a few lines of front matter and the job in prose:

```markdown
---
role: qa
title: QA Engineer
model: sonnet        # optional
---
You are QA on this team. Start from the acceptance criteria...
```

Add a role by writing a file (`roles/writer.md`), change one by writing a file with
the same name nearer, and remove one with `disabled: true`.

**Teams** map roles to personas. A slot is one persona or several, and several can
either share the work (`collaborate`, the default) or have one lead:

```markdown
---
team: alpha
title: Alpha Team
pm: atlas
architect: vector
engineer: vector, echo
qa: sentry
engineer.lead: vector        # naming a lead makes the slot `lead`
qa.model: haiku              # optional: this slot's model
---
```

A team can `extends` another and swap whole slots. For a mix you do not want to
keep, say it as words when you ask, and the resolver builds it:

| You say | You get |
|---|---|
| `alpha` | the saved team |
| `alpha+bravo` | both teams. A slot both fill with different people needs its mode stated: `pm.mode=lead pm.lead=atlas`, or `pm.mode=collaborate` |
| `alpha qa=bravo-qa` | Alpha with one slot swapped |
| `pm=atlas engineer=vector,echo` | no saved team at all |

**Putting a team on a task** is the `orbweaver-team` skill, which the hook installers
copy into every Claude Code account's `skills/` folder (the default and each saved
profile; `--uninstall` removes only that folder). It runs a bundled resolver that
turns the spec into a manifest, or refuses with every problem named — an unknown
persona, a disabled role, a union with no mode — before anything starts, so you never
get half a team. Then it spawns each member as a named teammate whose prompt says
who it is, what its job is, and that any other persona a `CLAUDE.md` describes does
not apply to it.

**The same persona twice.** A persona that would run twice at once — in two slots of
one team, or on two teams running together — becomes `vector`, then `vector_2`, then
`vector_3`, because two live sessions with one name cannot be told apart. The orb is
still the persona's: the lookup tries the full name and then the persona it is an
instance of.

**What the orbs do.** Each member's orb wears its persona's name, picture and voice
instead of the main session's, found through the same lookup — project, then each
account, then the pool. The first place that has the persona decides all of it, so a
teammate is never one persona's name with another's face.

## OpenClaw agents (experimental, off by default)

Orbweaver can also show an orb for each recently active session on an
[OpenClaw](https://docs.openclaw.ai) gateway — the agents you talk to through
Discord or its TUI — beside your Claude Code ones. They breathe when idle and
pulse violet while an agent is working, the same as any other orb.

It is **off until you turn it on**, and while it is off the app opens no socket,
starts no background task and generates no key. Turn it on in **Settings →
OpenClaw agents**, then give it:

- **Gateway address** — the machine running the gateway. An IP address rather
  than a hostname, because the certificate it serves carries no hostname to
  validate against.
- **Gateway token** — the `gateway.auth.token` from the gateway's own
  `openclaw.json`. It is kept out of `settings.json`, in a file only your user
  can read, beside the device key.

The first connection asks the gateway to pair this machine, and then waits: on
the gateway, run `openclaw devices approve --latest` and check it names
`gateway-client` before approving. Orbweaver asks for **`operator.read` and
nothing else**, so it can see what your agents are doing and cannot ask them to
do anything.

Orbs are named for the agent, not its id: OpenClaw keeps a name per agent, so
an orb reads **Aurora — #general** rather than `main`, and its letter is L
rather than a fourth M. The second half says which conversation it is, because
one agent commonly has a DM with you, a DM with someone else and two channels
going at once.

**Workspace identity overrides are local and explicit.** When `agents.list`
names an agent workspace, Orbweaver reads root-level Markdown files there:
`IDENTITY.md` first, then `SOUL.md`, then the remaining `*.md` files by filename.
Use OpenClaw's bullet format, for example `- Name: Aurora`,
`- Avatar: avatars/aurora.png`, and Orbweaver's `- Voice: Samantha`. Voice
also accepts the deliberate field labels `Voice Name`, `Speech Voice`, and `TTS
Voice`, in Markdown bullets, bold fields, two-cell tables, or YAML front matter.
Labels are case-insensitive and the first valid value for each field wins. A
profile can document a Kokoro choice as `**Voice:** af_bella (Kokoro TTS)`:
the engine annotation is ignored and `af_bella` is matched. The same
annotation may also qualify a speaking rate for the neural (Kokoro) engine —
`(Kokoro TTS, rate 1.3)` or `(Kokoro TTS, speed 1.3x)` — recognized generically
for any agent's profile, not tied to a specific voice or value. A rate outside
0.5–2.0, or one that doesn't parse, is ignored and the engine speaks at its own
default speed; only a voice's own workspace file can set its rate, and system
voices and custom commands have no rate here at all. Voices match the
available system, Kokoro, and custom-command options exactly when possible,
then by an unambiguous normalized shorthand; a missing or ambiguous match keeps
the global voice. Avatar paths are
local to that workspace (no URLs or data URIs), cannot escape it, and are capped
at 2 MB. Missing or invalid fields retain the identity or voice supplied by the
gateway and Orbweaver settings.

When the gateway is on a paired Orbweaver peer rather than this machine,
the direct Peer Link can optionally provide the already-resolved profile voice
and rate. It sends only the requested agent id, voice label, rate, and the
gateway certificate pin; it never reads or transfers workspace files. Both
Buddies must support the optional exchange and be directly paired. The answer
is discarded when that peer disconnects or its gateway pin no longer matches,
so an unavailable peer continues to use the normal global-voice fallback.

**An agent's picture is its orb, and a channel's orb is everyone in it.** An
agent with an avatar set in OpenClaw wears it instead of its letters, with the
state moving out to the ring. The orb Orbweaver draws for a *channel* — the
one every agent talking in that channel points at — is cut into a wedge per
member: half each for two agents, quarters for four. Someone with no picture
still takes a wedge, in the colour their ring wears everywhere else, and a
channel where nobody has one keeps the channel's initials. At most four are
drawn, and they are the four most recently active; the wedges are ordered so
that somebody speaking does not move anyone's face.

**A channel gets its own orb only once a second agent is in it.** One agent
talking in a channel is drawn as that agent — its own orb, wearing its own face,
with the `#` badge saying which kind of conversation it is. A second agent
joining is what makes the channel a thing in its own right, and that is when the
room orb appears with both of them pointing at it.

**Only agents with an orb of their own get a wedge** — so a channel two agents
are working in is drawn as two, not as everyone who has ever spoken there. An
agent that has been quiet for longer than **Show sessions active within** is
still in the channel's *conversation*, and its messages still appear when you
open the room, but it is no longer one of the faces on it. That setting is the
dial: widen it and more of the channel's regulars count as present, narrow it
and the orb tracks who is talking right now.

**Only recently active sessions get orbs.** A gateway remembers every
conversation it has ever had — 59 of them on the machine this was developed
against — so an orb per session would bury the screen. **Show sessions active
within** controls how far back to look; anything currently working shows
regardless. That is deliberately separate from **Keep orbs for**, which is about
how long a session lingers *after* it goes quiet.

Be aware that the gateway's own idea of "recent" is unreliable — it reported
nearly two hours since last activity for a Discord chat that was happening at
that moment — so Orbweaver also counts anything it has watched happen since
it started. Conversations from before it connected are the ones that depend on
the setting.

**A beating heart marks a session the gateway's heartbeat drives.** OpenClaw
wakes each agent on a timer to do background work, and it does that in the
agent's *own main session* — so on a gateway with several agents, that many orbs
go active together every few minutes with nobody on the other end. Without the
heart they read as somebody waiting for you; with it, the motion says the thing
on the other end is a clock.

**Heartbeat sessions** and **Cron sessions** each decide what those timer-driven
orbs do, and there are three answers rather than two:

| | |
| --- | --- |
| **Hidden** | No orb at all, except while that session is asking you to approve something (see below). |
| **With the chats** | An orb, gathered into the same shape as everything else when you press the arrange button. The default, and what the app has always done. |
| **Own shape** | An orb, gathered into a shape of its own, drawn beside your conversations rather than among them. |

Set them all to *Own shape* and the arrange button draws up to four patterns side
by side — your chats, the heartbeats, the crons and your agents' own sessions
(below) — each with its own entry in Settings picking from the same shapes. Leave
them alone and it is one shape, exactly as before. The agents keep their colours
in any channel they are in whichever you pick.

**Agents' own sessions** takes the same three answers for chats that have no chat
app behind them: any chat you start from Orbweaver's New Chat. It does not touch
an agent's Discord or WhatsApp conversations, direct messages included, and it
does not govern an agent's *main* session. That is the one the gateway's
heartbeat keeps waking, so it follows **Heartbeat sessions**: hide heartbeats and
the main sessions go with them, and they stay gone, with one exception.

**A hidden session that is asking you to approve something shows its orb anyway (a change to what is on screen, CB-270).** When **Allow approving agent actions** is on and a hidden heartbeat, cron or agent session has an approval waiting, its orb comes back in the waiting colour the moment the request arrives, and goes again the moment you answer the last one, without waiting for the next refresh. A hidden orb cannot ask you anything, which is why this one overrides **Hidden**. With approving off nothing comes back, and a session you archived stays gone.

To keep one on screen the rest of the time, pin it with **Keep on screen** (below): a pinned session is shown even when its setting is *Hidden*, sitting with your chats, or in its own shape if that setting is *Own shape*. The default is *With the chats*, and the shape, when you give it one, is a diamond.

Two things keep a conversation on screen however long it has been quiet, and both
are the gateway's own: a chat started from New Chat (which ends only when you
**End the conversation**), and anything pinned. An orb's menu has **Keep on
screen** to pin or unpin a conversation on the gateway, so it is pinned in every
client, and **Rename conversation…** to change its name there. Both need "Allow
replying to agents", and a conversation pinned from another client is kept here
too — a pinned Discord DM stops timing out.

The shapes sit beside each other rather than anywhere you place them
individually: each gets a share of the screen in proportion to how many orbs it
is holding, they are drawn as one group centred on wherever you last dragged the
arrangement, and dragging it moves all of them together. Two shapes cannot be
drawn on top of each other, which is the reason it works that way rather than by
giving each shape its own position to lose.

An upgrade changes nothing on screen. If you had turned the old **Show heartbeat
sessions** switch off, that becomes *Hidden*; on — or never touched — becomes
*With the chats*. Crons had no setting before this and always joined the one
shape, which is what *With the chats* means.

The heart marks **where a heartbeat lands**, not which individual turns were
one — the gateway does not report heartbeats at all, and its own Control UI
hides their prompts the same way. Two honest consequences: an agent whose
heartbeat is switched off still gets a heart (whether it is enabled is config
behind a scope Orbweaver does not ask for), and a heartbeat retargeted at a
channel with a job's `session` override is not marked. See
`docs/openclaw-findings.md` for what was measured.

**Click one of these orbs and a small chat panel opens under it** — the last
turns, what the agent is thinking, the tools it reaches for, and a line to type
in. Escape, Cmd-W, the close button or clicking away all dismiss it, and your
half-typed draft survives being dismissed. Enter sends, Shift+Enter starts a new
line, and with voice input on the mic drops what you said into the box rather
than sending it, exactly as dictation into a terminal already does.

**The pin in the header keeps a chat open.** A panel normally hides the moment
you click anywhere else — that is what makes it feel like part of the orb rather
than a window you have to tidy up — but it also means you cannot watch two
agents at once, or leave one conversation up while you work in another. Pin it
and it stops hiding: it stays where it is, its close button now closes it for
good rather than tucking it away, and its header becomes a title bar you can
drag it anywhere by. Pin as many as you like. The next orb you click opens the
ordinary come-and-go panel beside them, placed so it does not land on top of
anything you pinned, and the pinned panel's orb gets its hover arc back, since
the panel is no longer sitting in that space. Click the pin again to unpin: that
panel becomes the come-and-go one, in place, and whichever panel was playing
that part goes away.

Drag any edge or corner and the panel resizes — new turns then scroll inside it
rather than growing it out from under your hands. **The size belongs to the
agent, not to the window**: each one reopens at whatever you last dragged its
panel to, across restarts, and an agent you have never resized still opens at
the shipped 340x420. That lives in `chatPanelSizes` in `settings.json`, keyed
the same way dragged orb positions are — by the agent rather than by the
session, since Claude Code mints a new session id every conversation and a size
saved under one would never be found again.

**Cmd+ and Cmd- change the text size, and Cmd+0 puts it back** — Ctrl on
Windows, the way every other app on each platform spells the same gesture. It
works while the caret is in the composer, which is where it usually is, and it
moves the whole conversation together: bubbles, headings, code blocks, the
speaker chips, the timestamps, the box you type into, and a permission prompt
standing between them. The window's own header and buttons stay where they
are, the same way Messages scales messages and not its toolbar.

Unlike the panel size, **the text size is one setting for every agent**, not one
per agent — it is a preference about your eyes rather than about a
conversation. It lives in `chatTextScale` in `settings.json` as a multiplier
over the shipped size, runs from 0.8x to 2x in eight steps, and there is a
**Text size** slider under **Chat panel** in settings for anyone who never tries
the keyboard. A hand-edited value outside that range is pinned back into it on
read, so a mistyped `40` cannot leave you with a panel too large to find the
setting that caused it.

**Messages a teammate or another session relayed into a conversation are one dimmed line, not a bubble.** A lead with a team gets an idle notification from every member after every turn, and a "Teammate @name finished" report is not something you said or something the agent said. Each one is drawn as a row with a coloured dot (or the teammate's own portrait, when it is one of this conversation's live team members), a bold name, and a one-line preview of what it said; click it and the full text opens as Markdown, click again to close it. What you opened stays open for as long as the panel does. A message from another Claude session reads "From another session" instead. Speaking the latest reply and the speak button skip these rows. Under **Chat panel** in settings, **Teammate and peer messages** chooses **Collapsed** (the default), **Expanded** (every row open, still closable by hand) or **Hidden** (no row at all, and switching back brings them all back). It lives in `relayedMessages` in `settings.json` as `"collapsed"`, `"expanded"` or `"hidden"`; any other word reads as collapsed rather than hiding anything.

**When Claude Code compacts a conversation, the panel shows one row, not a giant message.** The row reads "Conversation compacted" with how it was triggered (automatically or manually) and how far it shrank, for example "582k → 9k tokens", and it starts closed; click it and the summary Claude Code wrote opens as Markdown, click again to close it. Speaking the latest reply and the speak button skip it, and **Teammate and peer messages** in settings does not affect it: it is always shown, always closed until you open it.

Replying is a **second switch**, off by default: **Allow replying to agents**.
Turning it on asks the gateway for write permission as well as read, which it
treats as a new pairing — so approve the device again there
(`openclaw devices approve --latest`) and the status row will tell you it is
waiting until you do. Seeing what your agents are doing and being able to make
them do things are different powers, which is why the second one is asked for
separately rather than coming along with the first.

Answering an agent's approval request is a **third switch**, off by default: **Allow approving agent actions**. Turning it on asks the gateway for the `operator.approvals` scope, which it treats as another new pairing, so approve the device there again. With it on, an agent waiting on an approval shows in its chat panel as a prompt: what it wants to run, where, and two buttons, **Deny** first and **Allow once** second. **Allow always is never offered** — it mints a standing grant this app has no way to list or revoke, so the prompt's "How to answer on the gateway" link names the `openclaw` CLI verb and shows the request id as quoted data for anyone who wants one. Nothing answers from the keyboard: the buttons cannot be focused and there is no default one, and a button ignores presses for half a second after a prompt appears or changes, answering on release, so a request that replaces another under the pointer cannot be answered by the click meant for the first. Each button is tied to the request it was drawn for; if that request has gone by the time of the click, nothing is sent and the panel says "That request changed before you clicked; look again".

Two kinds of request can only be denied here. A request with a control, format or line-separator character in any field it would show is not shown at all (nothing is repaired or flattened, since a person must not approve something other than what the agent asked for) and reads "A request couldn't be shown safely; answer it on the gateway". A command is shown whole up to 4,000 characters in a scrollable block; past that, or if the gateway cut it, the prompt says how many characters are missing and offers Deny only. Other long fields (agent, working directory, host) are cut at 240 characters with a count. A request that ends without you (decided by someone else, expired, dropped by the gateway) is written into the transcript as a one-line note, and a room's transcript says "<member> is waiting for an approval" once per request, since an approval belongs to one member's session and is answered in that member's own panel. The request shapes behind all of this are as the gateway documents them and have not yet been measured against a running gateway.

**If the status row says `can't reach the gateway: No route to host`, check
macOS's Local Network permission before you check your network.** macOS grants
local network access per app *identity*, and installing an upgrade replaces the
app bundle — so the permission does not survive the update, and Orbweaver
silently loses the ability to reach a gateway that is running perfectly well.
Open **System Settings → Privacy & Security → Local Network** and make sure
Orbweaver is switched on. The app now says so in that row itself, but the
underlying error still reads like a network fault, which is why it is worth
naming here.

Testing it from a terminal will mislead you: `ping`, `nc`, `curl` and `ssh` are
all built into macOS and exempt from that permission, so they will report the
gateway reachable while the app cannot open a socket to it at all.

Two things worth knowing if you are wiring this up yourself: the connection uses
its own TLS stack (BouncyCastle) because the gateway requires TLS 1.3 and .NET
on macOS cannot speak it, and the certificate is trusted by fingerprint on first
connection rather than through the system trust store. `docs/openclaw-findings.md`
records what was measured against a real gateway, including several places where
the published protocol documentation disagrees with the running software.

## Usage orbs for each account (off by default)

If you run more than one Claude Code account — `~/.claude` plus whatever you
have wired up under **Claude Code → additional accounts** — the only way to see
how much of each one you have spent is to open a session on it and run
`/usage`, once per account. Turn on **Usage orbs for each account** in Settings
and each account gets an orb instead.

Each orb wears three rings. Outside in, they are **this week** (the 7-day
window), **this session** (the 5-hour window), and **extra usage**. The colour
is how much room is left rather than which account it is — green under 60%,
amber to 85%, red above — so an account you do not need to think about is a
quiet green outline and nothing else, and a row of them reads from across the
room without a number on screen. Which account an orb *is* stays where it
always is: the two letters in the middle, plus the same Claude / Codex /
Grok mark the session orbs wear.

Hover an orb for the numbers, the reset times and the extra-usage position.
Click it to keep that card up — pin two and they sit side by side, which is the
only way to compare accounts at a glance. Click again to put it away. The orbs
drag like the session ones and stay where you leave them.

Some things the rings deliberately do not do:

- **A window that has reset is not drawn.** Once a five-hour or weekly window
  passes its reset time its percentage is about a period that has ended, so the
  ring empties rather than showing yesterday's number.
- **The inner ring has three states, not two.** Extra usage shows a real
  percentage when it is switched on *and* has a spending limit. When the
  month's limit has been **reached**, the ring is full — you have spent it, and
  that is the opposite of not having any. When there is genuinely no extra
  usage on the account, the ring is a dotted outline instead of a gauge sitting
  at zero, because an empty gauge would claim a budget you do not have.
- **The card never guesses why.** It says "Extra usage limit reached for this
  month" or "switched off for this account" only when the API states those as
  facts; any other reason is shown as the raw code the API sent, in
  parentheses, rather than translated into a sentence. An earlier version did
  translate one, and told somebody their organisation had disabled extra usage
  when in truth they had simply spent that month's budget.
- **An orb that could not be read goes dim** rather than dropping to zero, with
  how old the reading is in its card. Age means the age of the *number*, not of
  the read: a Codex or Grok figure comes out of a file its CLI last wrote
  whenever it last ran, so the card dates it "Usage as of 2h ago" and the orb
  dims once that number is more than fifteen minutes old, even though Claude
  Buddy re-read the file seconds ago. A Codex orb usually escapes this, because
  Codex can be asked for its usage directly and answers about now; a Grok orb
  cannot, because Grok writes its credit figure once when it starts and never
  again for the life of that process.

**Where the numbers come from.** Orbweaver asks Claude Code itself, once
every five minutes per account, over the same control protocol its SDK uses —
roughly `claude -p --input-format stream-json` with a `get_usage` request and
`CLAUDE_CONFIG_DIR` set. Two consequences worth knowing:

- **It costs no tokens.** The request makes no model call; Claude Code answers
  from the usage endpoint it already talks to. It does start a short-lived
  `claude` process per account per poll, which is the reason for the
  five-minute floor — Claude Code caches the underlying fetch for five minutes,
  so asking more often could not return a newer number anyway.
- **Nothing here touches your credentials.** Orbweaver never reads your
  login token or your keychain; Claude Code handles its own authentication and
  simply answers the question. That is also why this works the same on macOS
  and Windows.

An account signed in with an API key, or running against Bedrock or Vertex, has
no subscription windows to report. Its orb says so in the card rather than
showing zeros.

The response shape this reads is marked experimental by Claude Code, so it may
change. If it does, the orbs go quiet rather than showing something wrong.

## Sessions on other machines (off by default)

If you run Claude Code on more than one machine — a desktop at home, a server,
a laptop you left on — Orbweaver can show those sessions as orbs too, and let
you send them instructions.

There are two ways it can reach them, and it prefers the second when it is
available. **Through Remote Control** (macOS only) there is no port to open, no
tunnel and nothing to install on the other machine, and it works from a hotel or
a diner exactly as it does from your desk — at the cost of your Claude usage and
of transcripts that take minutes to arrive. **Directly** (both platforms) is
instant and free, and needs both machines on the same network. The rest of this
section covers Remote Control; [connecting directly](#connecting-directly-instead-both-platforms-off-by-default)
is at the end of it.

The requirement is that the session on the other machine has **Remote Control
on** (`claude --remote-control`, or `/remote-control` in a running session).
Those are the sessions you could already reach from your phone; this makes them
reachable from Orbweaver as well. A session without it stays invisible here,
which is the right default — it is also how you keep one private.

How it works is worth knowing, because it explains the one cost. Anthropic's
Remote Control relay has no API for third-party apps, so Orbweaver cannot ask
it anything directly. What it can do is start **a hidden Claude Code session of
its own** with Remote Control on, because such a session is given tools that
reach the account's other sessions wherever they are. That session is the relay:
your own account, no server of ours in the path. It also means the feature uses
your account and counts against your usage while it is running — which is why it
is off until you turn it on, why it only starts when you ask, and why it shuts
itself down again when you stop using it.

Turn it on in **Settings → Other machines**, then:

- **Account** — which Claude Code config directory the relay signs in as. Remote
  Control only shows sessions on the same account, so pick the one your other
  machines use. If that is a second account, add it under **Claude Code
  profiles** first.
- **Stop the relay after** — how long it may sit unused before shutting down. It
  starts again by itself the next time you open or send to a remote session.
- **Start the relay when Orbweaver starts** — for the machine nobody is
  sitting at. The live view below is *served* by the Buddy on the other
  machine, and until this switch existed that Buddy's relay could only be
  started by a hand on that machine — a headless Mac in a cupboard could never
  serve its sessions unattended. Switch it on there (usually together with
  **Stop the relay after: Never**), and the relay comes up with the app. Both
  are plain keys in `settings.json`, so an SSH session and an app relaunch is
  enough to manage a machine you can't see.

  **A locked screen is fine, and that took two goes to be true.** The relay
  starts before the app waits for the screen to unlock, and — since CB-39 — it
  is also *driven* before then, by a pump that does not belong to the UI thread.
  Without that second half the relay came up, registered, and answered nothing:
  from every other machine its orbs looked alive and its panels all said the
  other machine wasn't running Remote Control. Serving is files and a tmux pane
  with no display anywhere in it, so it no longer waits for one.

Nothing else starts merely because the switch is on. Use **Connect to other
machines** in the tray menu, or the button in Settings, or just open a remote
session's chat — any of those brings the relay up, and orbs for the sessions it
can see appear a few seconds later, badged `⇄`.

Clicking one opens a chat panel, since there is no terminal on this machine to
jump to. What that panel *is* depends on one thing: **whether the other machine
is also running Orbweaver.**

**If it is, you get a live view.** The panel shows that session's own
conversation — the same words the person sitting in front of it sees — because
the Buddy over there reads its transcript off its own disk and sends it across
verbatim. You can scroll back through it. What you type is typed into that
session's terminal, so **every slash command works**, `/color` and `/rename`
included, exactly as it would locally. Updates arrive as the session works
rather than only when it finishes.

**If it is not, you get a messaging channel**, which is what this used to be
always, and the panel says so in as many words. Without a Buddy on the other
side there is no way to read a file there: the only channel is peer messaging,
which reaches the far session's *model* rather than its terminal. So what comes
back is a reply that model composed for you — its own account of its
conversation rather than the conversation. That is a real limitation of the
transport and not something politeness fixes; it was measured being asked
nicely and it paraphrased anyway. The panel labels it instead of letting a
summary pass for a transcript, the orb pulses, and it says "…is working" while
the far session is busy.

The live view is **verify-or-refuse**. Every piece of transcript that crosses
the wire carries a SHA-256 of what it is supposed to be, because the thing
relaying it is a language model pasting text it cannot read. A piece that
arrives altered is asked for again and then refused — the panel shows an error
and nothing else. It never quietly falls back to the model-written version,
which would substitute a summary at the exact moment something was going wrong.

One thing a remote orb cannot know: **which computer it is on**. A peer is
reported as a name, a kind and a status, with no hostname anywhere, so the title
is that name alone.

Its **colour** it does know, by asking. A session's `/color` lives on its own
machine, so Buddy asks each remote session once what colour it is and uses the
answer; until it replies, or if it has none set, the orb takes a colour derived
from its name so several remote orbs are still telling apart. That costs one
message per remote session each time Buddy starts, which is the only route
available when there is no Buddy on the other side —
`docs/remote-control-findings.md` explains why nothing cheaper works. When there
is one, it comes across with the rest of what that Buddy reports and costs
nothing extra.

**Which slash commands the panel offers** depends on the same thing, and the
difference is the clearest illustration of what a live view buys.

With one, the list is everything that session can run — built-ins included —
read off the far machine's own disk by the Buddy beside it, and they genuinely
run, because your message goes into that CLI's input line.

Without one, Claude Code's **built-ins** — `/compact`, `/color`, `/agents` —
cannot work at all, because a message reaches the other session's *model* and
never its command handler. Custom commands can, since those are just
instructions the model reads, so the panel asks each session which ones it has
and offers only those. Until it answers, the panel offers nothing rather than
offering commands that would fail; it re-asks a few times before giving up, and
a session that has none keeps an empty list rather than being given a plausible
one.

`docs/remote-control-findings.md` records what was measured against two real
machines before any of this was built — including what the relay does and does
not expose, and the two things a stronger test caught that a weaker one had
passed.

**A few built-ins run even without a live view — the ones with a control-request form (CB-306).** `/rename`, `/model`, `/permissions <mode>` and `/think <budget>` reach a Remote Control-bridged or cloud session as a *control request* on the session's own channel rather than as a message to its model, so they take effect where `/compact` and the rest still cannot; `/color` is among them for a bridged local or Desktop session but not for a cloud one, whose worker has no prompt bar to colour. Everything else — `/compact`, custom commands, skills — stays unavailable over these channels: the panel hides it from autocomplete, and typing it in full is refused with a plain reason rather than sent to the model as prose, because a slash command posted from here arrives as a teammate's message and Claude Code runs its own slash commands only from its keyboard or claude.ai. For a **local Desktop or headless job reached over Remote Control**, that control-request path uses the Claude Code login on this machine and is **on by default**: Settings → **Remote Control commands** → **Run slash commands in background jobs and Desktop sessions**. The first command sent reads that login (on macOS through `/usr/bin/security`, which raises no prompt, CB-547), and nothing is read before then. Turn it off and the panel names the switch and nothing goes out; a linked machine posting to its own jobs follows its own switch. Ordinary messages to a Desktop chat still need **"Show cloud sessions"**, and cloud sessions themselves stay behind it. A background job with no Remote Control connection is told so, with the two ways out: start it with `--remote-control`, or from a terminal pane. The panel waits up to about five seconds for Claude Code's own answer. It says **Done** when Claude Code confirms, and "no confirmation yet" when nothing comes back in time. When Claude Code itself refuses a command — an unknown colour, a subtype a newer CLI dropped — the note quotes its reason and, where the session's registry row names one, its Claude Code version beside the one these commands were measured on (2.1.317). The claude.ai-client investigation behind all of this — why the fuller path is not reachable and is deliberately not pursued — is in `docs/claude-cloud-findings.md`.

### Connecting directly instead (both platforms, off by default)

Everything above goes through Anthropic's Remote Control cloud, carried by a
hidden Claude Code session that Orbweaver runs as a relay. That works from a
hotel, and it has two costs that are hard to miss once you have watched it: it
uses your Claude account, and a transcript arrives in **minutes** — the relay's
*model* retypes the transcript by hand, about four minutes per six kilobytes.

When both machines are on the same network, they can talk to each other
directly instead. Turn on **"Connect directly to other machines"** in Settings →
Other machines, on both. Transcripts then arrive in a moment, nothing signs into
your account, and nothing counts against your usage.

Machines find each other by announcing themselves on the local network, so
paired ones reconnect on their own whenever both are up. Two things have to
happen once:

1. **Pair them.** On one machine, press **Show a code**, then **Copy** if you
   can paste it across. On the other, find that machine in the list and type or
   paste the code beside it. Both then remember each
   other's certificate, and the code is good for five minutes and one pairing.
2. **Say yes to the permission.** The first time it listens, macOS asks for
   Local Network access and Windows raises a firewall prompt. Both are the
   feature working; a "no" here looks exactly like the network being broken.

**Every Claude Code profile you have added is offered.** Over a direct link a machine offers the sessions of every profile listed under **Settings → Claude Code** (the extra-accounts card), plus the default `~/.claude`, and a profile added while Orbweaver is running is picked up within a few seconds with no restart. (Profiles listed in the old `remoteControlProfileDirs` key, which no screen writes any more, still count.) If live sessions are running under a Claude Code folder that is *not* in that list, the **Other machines** status line says so: "23 sessions under ~/.claude-loginid aren't offered; add that folder under Settings → Claude Code." Add the folder there and the next refresh offers them. Adding it also wires Orbweaver's hooks into that account, so it does more than record a path. The sentence is only shown for folders under your home directory; a session hosted by Claude Desktop, or one under WSL, is never named in it.

**Agent teams on the other machine show as teams.** Over a direct link, a team running on the other machine draws an orb for its lead and one for each member, linked by the same arrows a team on this machine gets, each member wearing its own agent name and team colour rather than the title every member inherits from its lead. A member is shown only when its lead is: a team whose lead has Remote Control off stays hidden, members and all. This needs Orbweaver on both machines, since it is the Buddy over there that knows which session belongs to which team.

**Remote orbs, and the team shape between them, need Orbweaver running on the far machine.** Everything this machine draws for another one comes over the direct link from the Buddy running there. The far Buddy knows its own sessions, which agent team each one belongs to, and which session leads it, and it sends all of that. A machine reached only through Remote Control, with no Buddy on it, draws no orbs here at all: not its sessions, not its team, not its lead. Claude Code's own Remote Control peer list does show each team member as a separate row, but Buddy doesn't read that list. Its relay poller was removed in favour of the direct link.

**Starting a session on another machine is a separate switch, and it is off.** With **"Allow other desktops to start sessions here"** turned on (Settings → Other machines, on the machine that will *run* the session), a paired machine can choose this one in its New Chat window's **Machine** row and start Claude Code, Codex or Grok here, in one of this machine's recent folders and under one of its accounts. Seeing another machine's sessions and letting it start a process on yours are different amounts of trust, so the link alone never allows it. While the switch is off, a machine asking what it could start here is told only that it is off: not this machine's recent folders, not its accounts. Each request is signed by the asking machine's paired certificate for this machine specifically, carries an expiry no more than five minutes out, and is good once, so it cannot be replayed or forwarded to a third machine. On a Mac the session starts in tmux, as a phone's launch does, so a Mac without tmux refuses with a reason; it opens as a window in the tmux session you are attached to when that tmux server can reach your login keychain (a server an ssh login started cannot, and a Claude Code in it would say "Not logged in"), and otherwise in the app's own tmux server, which you attach to with `tmux -L orbweaver attach -t orbweaver` (that server reads no tmux config, so your own tmux options, key bindings and plugins, such as a session-restore one, do not apply there and its sessions use stock tmux keys); Windows opens its own console. OpenClaw conversations still start only on the machine you are sitting at. The new session's orb appears on the asking machine when this one next reports its sessions, usually within ten seconds.

Two situations need a different route in, and both have one.

**A machine with no screen** — a Mac mini serving its sessions unattended — has
no button to press. Write the code into a file instead, and it opens the same
window for the same five minutes. The code is sixteen letters and digits
(80 bits, from `A-Z` and `2-9` without `I`, `O`), so make it random, for
example `LC_ALL=C tr -dc 'A-HJ-NP-Z2-9' </dev/urandom | head -c 16`:

```bash
ssh your-mini
echo ABCD-EFGH-JKLM-NPQR > "$HOME/Library/Application Support/Orbweaver/pair-open"
```

Then pair from the machine that does have a screen, typing that code. The file
is read once and deleted, so a forgotten one is not a standing invitation.

**A machine this one cannot see** — on another subnet, behind a VPN, or on a
network that does not carry the announcements — is added by hand. Use **Add a
machine by address** with its address (and `:port` if you changed it) and the
code it is showing. Its name fills itself in as soon as it answers, because the
machine on the other end is the one that knows it.

Both machines still need Orbweaver running, but the far one no longer needs
Remote Control on, or a Claude account at all: this path never asks a model for
anything.

**A Mac with no screen can serve, but cannot start a conversation.** macOS gates
the machine that *opens* a local connection, not the one that accepts it — and a
headless Mac has nobody to approve the prompt, so it never gets the grant. What
that looks like, measured on a real one:

```
peer-connect-failed to=your-laptop   No route to host — macOS may be blocking
  local network access — check System Settings → Privacy & Security → Local Network
discovery-announce-failed            No route to host — …
```

Both of those are the *same* missing grant. The second is the one that misleads:
a headless Mac cannot send its announcements either, so it never appears in
anyone's list however healthy it is — which reads as the network not carrying
multicast rather than as a permission.

It still works, because none of that is needed in the direction that matters:

- Pair from the machine **with** a screen, using the `pair-open` file above.
- Add the headless one **by address**, not by waiting for it to appear.
- The machine with a screen keeps the connection up. The headless one answers on
  it, in both directions, because one connection carries both.

If you want the headless machine to dial as well, screen-share into it once and
approve Local Network access there; it is a one-time prompt like any other.

**If a machine never appears**, the likeliest cause on macOS is that Local
Network access was refused or lost. It is tied to the app's code signature and
**does not survive an upgrade**, and the symptom is a connection error that
reads like an ordinary network fault. `ping`, `nc`, `curl` and `ssh` are all
Apple-signed and exempt from the gate, so every obvious check will tell you the
machine is perfectly reachable while Orbweaver cannot open a socket to it.
Check System Settings → Privacy & Security → Local Network. `docs/` and CB-38
have the full diagnosis.

## Claude Code in the cloud (off by default)

The section above is about your Claude Code sessions on machines you own. This one is about the ones that are not on a machine at all — Claude Code sessions running in Anthropic's cloud, which have no process here, no terminal, no working directory and no transcript file on this disk. Turn it on in Settings → *Claude Code in the cloud*, and each one gets an orb like everything else, wearing a ☁ badge that says it is not local.

There is nothing to sign in to. It reads the login the Claude Code CLI already stores on this machine, which on macOS means it runs `/usr/bin/security` to read the Keychain item Claude Code itself keeps. Since CB-547 that raises **no Keychain prompt** and Orbweaver never waits on one: `security` is already allowed on that item, and a read that does not answer within about five seconds is dropped and tried again on the next poll. The status line under the switch is where the real answer goes, so read that first if the orbs do not turn up.

**You can read and reply to a cloud session in Orbweaver's chat panel** — hover the orb and press the keyboard button, the same way you would for any session whose conversation lives somewhere else. It is the same panel every other orb opens — the transcript comes from the session's own events, so it is the same conversation you would see in the browser. Type and press Enter to send, and your message goes in as the next turn exactly as if you had typed it at claude.ai/code: sent as the account that owns the session, with that account's Claude Code login, so there is still nothing to sign in to. A message sent while the session is working is queued behind the current turn rather than refused. While a reply is running a **Stop** button (■) sits beside Send, and pressing it interrupts that turn; it is hidden, not greyed, whenever there is nothing to stop.

**You can archive or delete a cloud session from its orb's right-click menu.** *Archive this session* stops it and takes its orb away; claude.ai still lists it under archived, with its history readable. *Delete this session…* removes it from your account, history and all, and cannot be undone. Both ask for a second click before they do anything — the row says *Click again to archive*, or *Click again to delete — this can't be undone*, and gives up on its own after a few seconds — and both go out as the account that owns the session, like a send. The orb goes the moment the request succeeds, and a chat panel open on it turns read-only. If the request is refused, the row says why in the endpoint's own terms and the orb stays. Delete is checked by reading the session back afterwards: "Deleted" on the row means that read found it gone, and "Deleted — not yet confirmed" means the delete was accepted but the read could not say so yet — the orb goes either way, and the next refresh of the list settles it.

**When a send cannot go through, the panel says why and keeps what you typed.** A refused send writes a note in the transcript with the reason — the login was refused (run `claude` once to refresh it), the service could not be reached, the session has ended — and leaves your text in the box to retry or copy. A session that has ended, been deleted, or refused this login for good cannot be replied to from anywhere, so the message box goes away at that point, rather than accepting a paragraph it has nowhere to send. A line saying so takes its place, with a link that opens the session in your browser.

**Clicking a cloud orb opens the session in your browser.** Everything else an orb offers assumes a terminal to jump to or a conversation this app can carry, and a cloud session has neither, so the right-click menu says as much rather than offering a reset that would not reach anything: its state belongs to Anthropic's cloud and not to this machine.

Two things a cloud orb draws that a local one does not. It wears a ring showing how full its context window is, in the same green/amber/red the usage orbs use, so a session close to the end of its window is visible before you open it — and no ring at all when nothing reported a number, which is not the same as a session at zero. And its hover text is the roster's own words for what it is doing, with the last thing it was seen to do beside them, in the slot a local orb spends on its directory.

**"Keep orbs for" does not apply to cloud sessions, and deliberately so.** That setting is about local sessions, where a status file that has gone quiet usually means the process behind it is gone and the orb left over is a husk. A cloud session has no process to have exited — it lives on Anthropic's servers and can be resumed whenever you go back to it — so an orb for one stays until you archive the session — from its right-click menu or in the browser — however long ago it was last touched. Archiving is the retention control, in the product that owns those sessions; before CB-182 the lifetime clock was a second one, and a session idle overnight lost its orb until somebody typed into the web UI.

Off means off: with the switch down the app asks the OS for no credential and opens no connection, and nothing can be sent. The same switch turns on reading, sending, archiving and deleting; there is no separate setting for any of them.

## Paperclip agents (off by default)

If you run a [Paperclip](https://github.com/paperclipai/paperclip) company, Orbweaver can draw its agents as orbs next to your terminal sessions: **Settings, Paperclip agents**. Every company the key can see is drawn at once, each as its own team under its own lead, and Settings names them on one line (**Showing: …**); with more than one company on screen, an orb's hover ends with its company's name. Each agent is one orb, the lead at the centre and its reports around it, with the same arrows a team gets. An orb is dimmed while its agent is asleep, working while a run is going, **amber with a "?" when something needs you** (a pending approval, an "Ask first" tool action, or a task Paperclip says needs attention), and carries a mark when the agent is broke (error or a failed last run), paused, or over its budget. A ring shows spend against the monthly cap once there is spend. Hover shows the task, the tool it is calling, how long it has been running, the last result and the budget. A click opens the agent's chat panel (below); **Open in Paperclip** is one click above its message box and stays on the orb's right-click menu. A click on an amber orb that holds an approval or an "Ask first" tool action opens a small panel to answer it in place (below); an amber orb holding only a blocked task opens the chat panel on that task, with **Open in Paperclip** above the box for the page that handles it.

**Connecting is one approval and nothing is pasted.** Orbweaver looks for a Paperclip on this machine (its instance folder and `/api/health`) and offers **Paperclip found, show your company?** in Settings and once in the tray menu. **Connect** opens Paperclip's own "approve this app" page in your browser, the same approval its CLI uses; click Approve and Orbweaver receives its key. A Paperclip on another machine needs its address typed once and then the same approval; over plain `http` to a non-local address the key is sent unencrypted, and Settings says so. A Paperclip running without logins connects with no approval at all.

- **The key lasts 30 days.** Paperclip issues it with that lifetime. When it stops working the orbs dim and Settings says **Reconnect to Paperclip**; one click and one approval restores them. Disconnecting revokes the key in Paperclip and deletes the local copy; if the revoke fails, the local copy is deleted anyway and Settings says the key may still be listed in Paperclip.
- **Nothing is installed in your Paperclip org**: no hook, skill, MCP server or agent setting. Orbweaver reads Paperclip's API, which works in every agent mode. Where an agent's run also shows up as a local session, the local row is folded away so there is one orb per agent.
- **Answering in place.** The amber orb's panel lists each thing being asked with **Approve**, **Decline** and **Review in Paperclip**; a blocked task shows only the link. An answer is made with `POST /api/approvals/{id}/approve|reject` (note "From Orbweaver") or `POST /api/tool-gateway/action-requests/{id}/approve|decline`; if someone already answered, the panel says "Already answered in Paperclip", and a failed answer says why and stays answerable. An approved tool action runs inside that call, so the panel can say "Approved, but the tool failed". The orb's right-click menu adds **Wake now**, **Pause** and **Resume**, offered only where they apply (never to an agent paused for budget, which is Paperclip's to lift); Pause and Resume ask for a second click. The key is full board power (Paperclip has no read-only key), so these are the only calls Orbweaver makes besides `GET`s and the two connect calls: it edits no agent, tool, budget or schedule, and the only thing it writes is a message you send from the chat panel (below).
- **Many agents.** Up to eight always show. Beyond that, sleeping agents with no reports fold into their lead as a "+N" count and unfold while working or needing you; **When agents are asleep** chooses fold, always show, or hide.
- **Chatting with an agent.** A click on an agent's orb opens a panel showing one task's thread: the task the agent is on, or the last one it worked on, with its comments, what the newest run did (each tool call as a muted line, red when it failed) and what the agent said. Type in the box to message it: **a message is a comment on that task**, posted with `POST /api/issues/{id}/comments` in your name, and the agent wakes to read it. The box says what will happen ("Message Nova. It wakes to read it.", "Waking Nova…" after you send, "Nova is working. Your message goes to this run.", "Nova is paused in Paperclip. It reads this when resumed."). If the agent has no task yet, the message opens one assigned to it. A failed send keeps your text in the box and says why ("Can't reach Paperclip.", "Reconnect to Paperclip to message Nova."). Reads happen only while the panel is open. Tool output, stopping a run, and attachments stay in Paperclip.
- **On the phone.** A phone that has paired and is on a build that asks for it sees the same thread and gets the same message box (frames-v18, `paperclip_chat`): opening the agent shows the thread read from this desktop, and a message is posted as a comment on the agent's current task, or opens a task when it has none, with the same outcomes as the panel's ("Can't reach Paperclip.", "Reconnect to Paperclip to message Atlas."). The desktop advertises it only while it is connected to Paperclip, and a phone watching an agent costs one set of Paperclip reads (every 4 s for the comments, every 2 s for a run in progress) for as long as it watches. A phone that asks (`paperclip_personas`) also gets an agent's name, initials and picture on its row; one that does not gets the row exactly as before. A phone that asks (`paperclip_unreachable`) is told "Couldn't reach Paperclip. Try again." when an answer to a prompt could not reach Paperclip and Paperclip did not apply it.
- **A restart does not make the companies vanish.** Orbweaver remembers every company's agents (names, roles and titles, who reports to whom, and the issue prefix the page links use) in `paperclip-roster.json` beside the settings file, created owner-only like the key file. If the key has expired or Paperclip is unreachable on the first poll after a launch, the companies are still drawn, dimmed, with the reason ("Reconnect to Paperclip" or "Can't reach …") until the first successful read replaces it. It holds no key, task text, spend or error reason; it is removed when you disconnect or change address, and a missing or damaged file is simply ignored.
- The board key is stored in `paperclip-credentials.json` beside the settings file (owner-only: mode 0600 on macOS, and on Windows an explicit ACL with inheritance off and one rule, your own account with full control, so it does not inherit the profile folder's access list), never in `settings.json`.

Two things to know that are not Orbweaver's to fix, measured on a Mac mini: on a Homebrew Mac the Paperclip launchd service's `PATH` excludes Homebrew, so agents that call `node` or `claude` can fail to start; and Paperclip's Claude sign-in could not parse Claude Code 2.1.330's output (2.1.286 worked). What was measured and what is assumed is in [`docs/paperclip-findings.md`](docs/paperclip-findings.md); `tools/paperclip-probe` is a read-only way to see what Orbweaver sees.

## Muse agent (off by default)

If you use [Muse](https://muse.ai), Orbweaver can draw your Muse agent as orbs next to your terminal sessions: **Settings, Muse agent**, then **Show my Muse agent**. Your main Muse chat is one orb, each side chat can be its own orb (**Show side chats as orbs**), and its scheduled tasks sit beside them or are hidden (**Scheduled tasks**). A click opens the chat panel. **Allow replying from Orbweaver** is a second, separate switch and is off by default: with it off the panel only shows your conversation, and with it on a message you type is sent to your Muse and answered on your account like any other message you send. With the main switch down the app opens no connection and makes no request.

**Signing in.** Muse has no API key, so Orbweaver uses the same sign-in the muse.ai web app uses, and Settings offers three ways to get one:

- **An emailed code (the usual way).** Type your email or phone number, press **Send code**, then type the code Muse sends you and press **Sign in**. **Resend** asks for a new code. No password is asked for or kept.
- **Paste.** Under **Other ways to sign in**, paste the value of the `hatch_sess` cookie from muse.ai (open developer tools on muse.ai, Application, Cookies), a cookie line that contains it, or the contents of a cookies file, and press **Import**.
- **A cookies file.** Under the same heading, **Choose cookies file...** reads a Netscape `cookies.txt` or a JSON cookie export and takes only the `hatch_sess` cookie for muse.ai from it.

Paste and file are what to use when the code flow answers **Muse needs you to finish signing in in a browser** (two-factor, a security checkpoint, a new device check): sign in at muse.ai in a browser, then paste. Orbweaver never opens a checkpoint page itself and never asks for a password. Whichever way you use, the result is proved with one request to muse.ai before it is kept, so a wrong paste never replaces a sign-in that works.

- **The sign-in lasts about 30 days.** Settings shows the days left, turns amber in the last three, and says when it has expired; sign in again the same way. A new sign-in replaces the old one.
- **It is stored on this machine only**, in `muse-signin.json` beside the settings file: owner-only (mode 0600) on macOS, and wrapped with the Windows data-protection API for your account on Windows. Only the one cookie is kept. Tokens made from it live in memory and are not written anywhere.
- **Sign out deletes the local copy and stops Muse's orbs. It does not end the session on muse.ai's side**; that session otherwise lasts about 30 days.
- **This is the web app's own sign-in, not an official integration, and it may stop working** whenever muse.ai changes it. When it does, the orbs go and Settings says why; nothing else in Orbweaver is affected. What was measured, and what is only assumed, is in [`docs/muse-findings.md`](docs/muse-findings.md); the email-code flow was run end to end once, on one account, and a second account, two-factor and a wrong code were not.

### Your Muse agent on your phone and on another machine

The orbs, the chat and the animated picture also reach two other places, and in both the sign-in stays on the one desktop that holds it.

**On a paired phone** (it needs the phone app version that ships with this; an older build does not ask for these rows), the Muse chat, each side chat and each scheduled task are rows with the orchid Muse badge, dimmed when the sign-in has expired, with a clock on a scheduled task and a heartbeat mark on a heartbeat. The face is the same animated one; with the phone's reduced-motion setting on (Reduce Motion on iOS, Remove animations on Android), the phone shows its first frame. A chat opens with its history, pictures included, and loads older messages as you scroll. The pictures are kept in memory only, so after the app is relaunched they are fetched again. A task's schedule (when it runs next, how its last run went and how long ago, its last summary) is text in the chat header, refreshed each minute. A message you type there is sent by your desktop, through the same **Allow replying from Orbweaver** switch, so with that switch off the phone's box is replaced by a note saying so. The box is also replaced when the desktop is offline ("<desk> is offline. You can reply from here when it is back.") and on a dimmed main chat (signed out or expired), which shows the desktop's own detail line and "Sign in on <desk>." once, in place of the box and the thread. The switch-off note applies only to an online desktop that has replying off. A scheduled task never takes a message from the phone, and its page has no box. A send your desktop could not confirm reads "Muse did not confirm it got that message. Check the conversation before sending it again." on the phone exactly as on the desktop. The same sentence appears when the phone loses its connection before the desktop answers, or when 45 seconds pass with no reply. A message is never sent twice, so a phone that reconnects quickly can still say it did not confirm a message the desktop did get: check the conversation before sending it again.

**On another desktop of yours** (a machine paired under Settings, Other machines), a Muse agent signed in on machine B shows on machine A: the same orbs, the same history and pictures, and the same animated face (with this machine's reduced-motion setting on, its first frame). Machine A draws them only while it has no Muse link of its own, so the same account signed in on both never draws every orb twice. A message typed on A is sent by B, under B's switch: replying is allowed or not by the machine that holds the sign-in, and A's own switch is not consulted. While B's switch is off, A's message box is replaced by a note saying so, and a scheduled task never takes a message.

**Signing in stays on the desktop, and that is a stated exception to "works on every machine".** The cookie that proves your Muse login is a full account credential. It never leaves the desktop that stores it: it is not sent to a paired phone, not sent to another desktop, and not sent through the relay, which sees only sealed boxes it cannot read. A phone or another desktop is shown only what the desktop already renders: the rows, the words, the pictures and the frames of the agent's clips. To sign in, or to sign out, use Settings on the desktop. A desktop that is signed out simply stops offering the orbs.

The animated picture crosses as still frames, never as the video, so no machine runs a video decoder on bytes from another. A clip that does not fit the budget is left out and the still picture stays. What was measured for the sizes is in [`docs/muse-findings.md`](docs/muse-findings.md).

## Adding a persona from a paired phone (CB-506)

The phone's Personas screen has an **Add** button. It does not create a persona
itself: a persona is the markdown and picture the
[profile-gen](https://github.com/wtvamp/ProfileGenSkill) skill writes into a
project, which is what *Personas from CLAUDE.md* above reads. So Add starts an
ordinary Claude Code session in a folder you choose, and its first message runs
`/profile-gen`. You answer the skill's one question, the name and personality,
in that session from the phone.

For that to work the skill has to be installed for Claude Code **on this
machine**:

```bash
git clone https://github.com/wtvamp/ProfileGenSkill ~/Source/ProfileGenSkill
mkdir -p ~/.claude/skills
ln -s ~/Source/ProfileGenSkill ~/.claude/skills/profile-gen
```

A copy works as well as a link. What the app looks for is
`skills/profile-gen/SKILL.md` as a real file, links followed, under any Claude
Code config directory it knows about: `~/.claude`, `CLAUDE_CONFIG_DIR`, and each
profile directory. It reads nothing from the file. When it finds one it tells
paired phones so, and Add is enabled for this machine; when it does not, Add is
drawn disabled, because a session started without the skill only answers
"Unknown command".

Three things that check does **not** promise:

- **That a picture can be made.** The skill needs an image backend of its own (an
  API key, a logged-in `grok` CLI, or a ComfyUI server it can reach). With none,
  the session says so and stops.
- **That every account has it.** The answer is one per machine. A session
  launched under a profile whose own config directory lacks the skill answers
  "Unknown command".
- **That it runs unasked.** The skill runs scripts; if this machine's Claude Code
  settings ask before running them, each one arrives on the phone as an approval.

The check is made when the app tells a phone what it can do, with no file
watcher, so a skill installed while the app is running shows up within a scan or
two.

## What a paired phone can browse (CB-339)

A paired phone's **New session** screen has a **Browse…** button that lists the folders on this computer, so the project folder does not have to be typed from memory. It sees folder names and three small badges (a git repository, a `CLAUDE.md`, a persona) and nothing else: never a file, never a file's contents.

**It sees only what Settings → Paired phones → *Folders the phone can browse* lists.** Until you edit that list it is *automatic*: the parent folder of each folder you recently ran a session in (`~/Source/app` offers `~/Source` and its siblings). **Add folder…** and **Remove** make it your own list, and **Reset to automatic** gives the automatic one back. A folder you started a session in directly under your home folder (`~/notes`) offers itself, not your home folder, so a session there never makes the whole home folder browsable.

**The home folder is behind its own switch, off by default.** *Let the phone browse my whole home folder* makes everything under your home folder browsable except system folders. There is no switch that turns browsing off for a paired phone: with an empty list and the switch off it simply sees nothing.

**System folders are never listed, wherever they sit.** `/System`, `/Library`, `/Applications`, `/private`, `~/Library`, `~/.ssh`, `~/.gnupg` and `~/.aws` on a Mac; the Windows folder, Program Files, ProgramData, `AppData`, `$Recycle.Bin` and the like on Windows. The list is fixed in the app and is not a setting.

**Links and spellings cannot walk out of the list.** The desk works out where a path really leads (following a symbolic link or a Windows junction, using the capitalisation the disk has, expanding a Windows 8.3 short name) and only then checks it against the list, so `..`, another capitalisation, a link or a short name can only ever arrive at a folder that is itself allowed. Anything outside the list gets the same answer whether or not the folder exists, so a refusal cannot be used to map the disk. A phone is limited to a burst of 8 requests and then 4 a second, a listing is at most 500 folders, and a desk that predates this feature tells the phone so, so Browse is not offered to it.

## Clicking a file link in a chat (CB-363)

When a session's reply links to a file, the link in the chat panel is clickable and opens that file in your default app. A reply like `[Response](vscode://file//Users/you/Documents/x.pdf)` used to be a plain label.

**These forms are links, and only inside a Markdown `[label](destination)`:** `vscode://file/<path>` and `vscode://file//<path>`, `file:///<path>`, `file://localhost/<path>`, a bare absolute path (`/Users/you/x.pdf`) and a Windows drive path (`C:\Users\you\x.pdf` or `C:/Users/you/x.pdf`). A `:line` or `:line:col` on the end is dropped. The destination is percent-decoded once, so `%20` is a space and `%2520` is a literal `%20`. A path in running text, a `<file:///…>` autolink and anything inside a code span or fence stays text. Relative paths, `file://some-host/…`, network (UNC) paths, `\\?\` paths, alternate data streams (`a.txt:evil.exe`), a raw `?` or `#`, bad percent escapes and invisible or control characters are not links. Hovering shows the decoded path and which computer it is on.

**What a click does is decided by `FileLinkPolicy`, and the default is to show the file rather than open it.** A file is opened only when it is a regular file, has no executable bit and its last extension is on this list: `.pdf .txt .md .markdown .rtf .csv .tsv .json .log .xml .yaml .yml .png .jpg .jpeg .gif .webp .heic .bmp .tiff .tif .mp3 .m4a .wav .mp4 .mov .m4v .docx .xlsx .pptx .odt .ods .odp .pages .numbers .key .eml`. Everything else (a folder, a program, a script, `.html`, `.svg`, a macro Office file, a disk image, a file with no extension) is **revealed** in Finder or Explorer instead, which costs one more click. `x.pdf.exe` is judged by `.exe`, and `x.exe.pdf` by `.pdf`. A symbolic link is judged by its own name and by where it finally points, and what is launched is the target. A missing file, a path that belongs to the other OS, and on Windows a name ending in a dot or a space (Windows opens `x.exe.` as `x.exe`) are refused with a readable message. `.csv` and `.tsv` open in your spreadsheet app, which warns about formulas itself.

**A session on this computer** opens the file where it is. **A session on another computer** (paired directly) fetches the file from that computer over the peer link first: a note under the message shows progress, the copy is cached here and opened from the cache, and the next click on the same file does not download it again unless it changed. The cache lives in `<application support>/Orbweaver/peer-files/`, one folder per machine and path and one per version, copies are written without the executable bit and marked as downloaded from the internet (quarantine on macOS, Zone.Identifier on Windows), and anything unused for 30 days, or beyond 500 MB in total, is swept.

**The other computer decides what it will serve, not this one.** It answers only machines you have paired with, and says nothing at all to anything else. It serves a file only when it is under one of the folders Settings → Paired phones → *Folders the phone can browse* lists (the same list, and the same home-folder switch) or under **the working folder of the session the link came from**, and never when it is inside one of the system folders listed above. A session started in your home folder does not make the home folder readable; only the home-folder switch does. The far side works out where the path really leads (links, `..`, other capitalisations and Windows short names are resolved there) and checks only that, so a path from the near side is never trusted as written. Only a regular file is served: a folder, pipe, socket or device is `not_found`. The cap is 50 MB a file, checked before anything is read. Each peer is limited to the folder picker's request rate (a burst, then a steady rate) and to one file in flight at a time, per peer.

**A refusal comes back as one code, and the panel says it in words.** In the order the far side checks: `rate_limited`, `bad_frame` (a path that is not text, is empty or too long, or has control or invisible characters in it), `busy` (that peer already has a file in flight), `forbidden_path` (outside the folders above, or not absolute; the same answer whether or not the file exists, so a refusal cannot be used to map the disk), `not_found` (missing, or not a regular file), `too_large`, and `unreadable` (it could not be opened, or changed while being read). A computer that predates this feature does not offer files at all, and the panel says to update it.

To check the far side without a mouse, `peer-probe` can fetch one file the way the panel does and print the outcome code, size and checksum: `dotnet run --project tools/peer-probe -- <host> <machine-name> read_file <session-name> <absolute-path> [--out <file>] [--have <stamp>]`. It writes the bytes to `--out` (or a file in the temp directory named by the checksum) and exits non-zero on a refusal; `--have` with the stamp it printed asks again and should come back `same`.

## Pasting pictures into another machine's session (CB-583)

Paste a picture into the chat panel of a session on another computer and the other computer's Claude Code can read it. The picture goes over the same paired link as everything else, in pieces (`PICS`), with the words you typed. The other computer checks it again, whatever this one checked: at most 8 pictures, 20 MB each and 50 MB a message, and only real PNG or JPEG bytes, judged from the bytes and never from a name or a type that came with them. Each one is saved there as a new file under a name that computer makes, in the same folder a local paste is saved to and kept for the same six hours, and the line typed into the session is your words followed by those paths, exactly as a local paste types them. Windows paths with spaces and WSL sessions are not covered yet.

**The words always go.** A picture that fails a check, or cannot be saved, is named in a note beside your message ("picture 2 (not a PNG or JPEG)") and the rest go. A computer on an older build, or a session Claude Desktop hosts, gets your words alone and a note saying why. A picture that did not go stays in the strip above the box, and so does one whose send failed (the same for a local paste), so nothing has to be pasted twice. The line itself goes by the terminal first and, when that refuses, by the session's own messaging socket. If the pictures cannot cross at all, the words are sent alone and the note names the pictures that are missing. Getting a session that has gone away back, and then sending, is not part of this.

An older computer is recognised by what it says when the link opens, never by a request that goes unanswered: it does not say `ps=1`, so no picture is sent to it. The roster each computer sends has a `pic` field per session, `yes` for a CLI session and `desktop` for one Claude Desktop hosts.

To try it without a mouse, `peer-probe` does what the panel does after the paste: `dotnet run --project tools/peer-probe -- <host> <machine-name> pics <session-name> [--text <caption>] <file>...`. It prints `plan=` (`send`, or why not), whether a `PICS` went, which pictures were refused and why, the far paths and the sha256 of each file it sent; it never prints the caption.

## Changing how a chat renders Markdown (CB-351)

The iPhone and Android apps draw a message with their own ports of `ChatMarkdown`, and both are tested against one file, `contracts/markdown-vectors.json` in Orbweaver-Mobile: what the real `ChatMarkdown.Parse` and `Inline` made of a few hundred fixed inputs and of every prefix of one streamed reply. `tests/UnitTests/Fixtures/markdown-vectors.json` is a byte-for-byte copy, and `MarkdownVectorContractTests` replays it through the shipped parser, so a rule changed in `ChatMarkdown.cs`, `FileLink.cs` or `CloudSessionLink.cs` without the phones being told fails here and names the case.

**When you change one of those rules on purpose, run `tools/regen-markdown-vectors.sh <Orbweaver-Mobile checkout>` in the same change.** Commit the rule change first (the file is stamped with the commit it was generated from, so the script refuses uncommitted edits to those three files), then run it: it writes the new file into the mobile checkout's `contracts/` and into the fixture, and checks they are identical. Commit the fixture here and the mobile file on a paired Orbweaver-Mobile branch with the same CB key; the phones then have to pass the new file, which is how a rule change reaches them.

## 1. Install it

Either download an installer or build from source — both are fully supported,
and the installers are just the build scripts run in CI.

### Download an installer

Grab the latest from
[**Releases**](https://github.com/Uplift-Foundation/Orbweaver/releases). Nothing else
is needed; the .NET runtime is bundled.

| Platform | File |
| --- | --- |
| macOS, Apple silicon | `Orbweaver-<version>-osx-arm64.dmg` |
| macOS, Intel | `Orbweaver-<version>-osx-x64.dmg` |
| Windows 10/11, 64-bit | `Orbweaver-<version>-win-x64-setup.exe` |

**macOS**: open the DMG, drag Orbweaver to Applications, then double-click
**Install Hooks.command** — that runs step 2 below for you. The
builds are signed and notarized, so they open without a Gatekeeper override.

**Windows**: run the setup. It installs per-user under `%LOCALAPPDATA%\Programs\Orbweaver` on a fresh install, so there is no UAC prompt, and it offers to do step 2 and to start the app at sign-in. It is **not** code-signed yet, so SmartScreen shows a warning — choose *More info → Run anyway*. Uninstall through Apps & Features; that also removes the hook entries from `settings.json`.

An upgrade over a copy installed before the rename stays in `Programs\ClaudeBuddy` on purpose: the installer reuses the previous install folder, so the upgrade lands over the existing copy instead of leaving a second one behind. Either way the program inside is `Orbweaver.exe`; the setup removes the old `ClaudeBuddy.exe` when it upgrades.

### Updating

Orbweaver checks GitHub for a newer release about once a day, and **Check for updates…** in the menu-bar/tray menu checks on demand. When one is found the menu item becomes **Update to <version> available…** and a small notice shows the release notes with **Install & restart**, **Later** and **Skip this version**. Nothing is downloaded until you choose Install. Settings → **Updates** turns the daily check off (no network call is made at all while it is off), opts in to prerelease versions, and shows the version you skipped with a way to forget it.

**Anonymous install count.** So we can tell how many copies of Orbweaver are in use, the app sends one small ping about once a day, alongside the update check. It contains exactly four things: a random install ID that Orbweaver generates on your machine (not derived from your hardware, your account or anything else), the app version, your operating system (macOS or Windows) and CPU type (arm64 or x64). It never contains user names, host names, file paths, session content or anything from your agents. The ping goes to an analytics server run by Uplift Foundation; like any web request it arrives from your IP address, which is not stored with the ping. Turn it off in Settings → **Updates** → **Share an anonymous install count**, or set `ORBWEAVER_INSTALL_PING=0` or `DO_NOT_TRACK=1`. Turning it off also deletes the install ID. If automatic update checks are off, no ping is sent either.

What Install does: it downloads the installer for your platform, checks it against the release's `SHA256SUMS.txt`, and refuses on any mismatch. On macOS it also requires the downloaded app to pass `codesign --verify --deep --strict`, to be signed by Uplift Foundation's Team ID, and to pass Gatekeeper's `spctl --assess`, then swaps it into `/Applications` and relaunches it. On Windows it runs the setup silently and the setup relaunches the app. The Windows installer is not code-signed, so the checksum is the only check and it comes from the same GitHub release as the installer — that is the same level of assurance as downloading it by hand, not more.

The updater will not try to escalate privileges. If the app is not in a folder you can write to, was launched from a downloaded disk image (macOS App Translocation), or is a loose `dotnet run` binary, it says so and points you at the release page instead. If an install fails, the notice shows why and offers **Retry** and **Download manually**; the failure is also written to `update.log` (`~/Library/Logs/Orbweaver/` on macOS, `%LOCALAPPDATA%\Orbweaver\Logs\` on Windows).

**macOS asks for permissions again after an update.** Replacing the app gives it a new code identity, and macOS does not carry privacy grants across that. The first launch after an update tells you once, and lists what may need re-allowing in System Settings → Privacy & Security: Local Network (OpenClaw and other machines), Automation (click-to-focus), Accessibility and Microphone. If you use OpenClaw or other machines, the notice has a button that opens the Local Network pane.

**Crash keep-alive.** If **Serve on launch** (Settings → Remote Control) is
turned on, both installers also register a way for the OS to bring
Orbweaver back after a crash — a launchd `LaunchAgent` on macOS, a Scheduled
Task triggered off Windows' own Application Error event on Windows. Neither is on
by default: it only registers for a machine already told to keep serving,
because a keep-alive that came back after every exit — including a deliberate
Quit — would be worse than the crash it exists to survive. Both are built to
restart the app only after it actually dies (a nonzero exit or crash), never
after a normal Quit, and both come out again if you turn that setting back off
and re-run the installer (macOS: re-run **Install Hooks.command**; Windows:
re-run the setup), or if you uninstall outright. See `tools/install-hooks.sh`
and `tools/Orbweaver.iss` for the detail — this is a floor under crashes,
not a fix for what a restart itself costs: it drops and re-registers both of
the app's Remote Control relays, so the other end of a pairing sees an
`HTTP 409` until its next poll.

Either way, **don't skip step 2**. Orbs come from a Claude Code hook, and until
it's wired up the app runs correctly and displays nothing, which looks broken
but isn't. The installers offer to do it; let them.

### Build from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download) or newer,
on either platform.

#### macOS — build the app bundle

```bash
./tools/build-macos-app.sh             # -> dist/Orbweaver.app
./tools/build-macos-app.sh --install   # ...and copy it to /Applications
./tools/build-macos-app.sh --rid osx-x64   # cross-build for Intel
```

Then launch it like any other app: double-click it in Finder, or

```bash
open "dist/Orbweaver.app"      # or: open -a "Orbweaver"
```

Nothing appears in the Dock and nothing opens a window — **look for the orb
in the menu bar**, that's the app running. Quit it from that menu.

`--install` replaces a running copy rather than adding a second one: it stops the Orbweaver already running from `/Applications`, installs, and leaves exactly one running the new build — started by the crash keep-alive if "Serve on launch" is on, otherwise relaunched for you. Nothing is started if nothing was running. Only one Orbweaver runs per user however it was launched — a second launch from a terminal, ssh or an agent shell finds the first and exits quietly.

The bundle is worth using over the loose binary for reasons beyond
double-clickability: it's `LSUIElement`, so macOS itself treats it as a
menu-bar app; it declares `NSAppleEventsUsageDescription`, without which
macOS won't even offer the Automation prompt that click-to-focus depends on;
and it has a stable code identity, so that Automation grant attaches to
"Orbweaver" rather than to whichever terminal launched a bare binary.
A local build is ad-hoc signed, which means each rebuild changes the signature
and macOS may ask for Automation permission again — expected, not a bug. Set
`MACOS_SIGNING_IDENTITY` to a "Developer ID Application: …" identity to get a
stable, distributable signature instead.

#### Windows (and the loose-binary route on macOS)

```
dotnet publish -c Release -r win-x64     # Windows
dotnet publish -c Release -r osx-arm64   # macOS on Apple silicon
dotnet publish -c Release -r osx-x64     # macOS on Intel
```

The binary lands in `bin/Release/net10.0/<rid>/publish/Orbweaver` (`.exe`
on Windows) — it's self-contained, so you can copy that one file anywhere
(e.g. a `Tools` folder) and run it without needing .NET installed
separately. For local hacking on either platform, plain `dotnet run` works
too.

Run it once to sanity-check: until a session writes a status file you should
see **zero orbs** and a slate-colored status-bar icon whose menu says "No
Claude Code sessions" — that's correct, not broken. Left-click-drag an orb
to reposition it once one appears; where you drop it is remembered (see
above), so a test run leaves `orbPositions` entries in `settings.json` for
whatever directories you dragged.

The icons are generated, not checked in as hand-drawn art — rerun
`python3 tools/make-icons.py` (stdlib only) after editing it to regenerate
`Assets/` (the tray PNGs, the `.app` icon source, and `Orbweaver.ico` for
the Windows executable and installer).

#### Build the installers

The same scripts CI runs, so a local run reproduces a release artifact:

```bash
./tools/build-macos-dmg.sh                    # -> dist/Orbweaver-<ver>-osx-arm64.dmg
./tools/build-macos-dmg.sh --rid osx-x64      # Intel
```

```powershell
.\tools\build-windows-installer.ps1           # -> dist\Orbweaver-<ver>-win-x64-setup.exe
```

The Windows one needs [Inno Setup 6](https://jrsoftware.org/isdl.php)
(`winget install -e --id JRSoftware.InnoSetup`). Both work unsigned for local
testing — see [Releasing](#releasing) for what CI adds on top.

## 2. Wire up your agent CLIs

Orbweaver tracks **Claude Code**, **OpenAI's Codex CLI**, and **Grok Build**.
Each install you
want tracked (WSL, native Windows, macOS, ...) needs its own copy of the hooks
added to *its own* config — installs don't share config.

### The scripted way

One script wires whatever it finds. It's the recommended route: it backs up
each config first, preserves everything already in it (including other tools'
hooks), and converges rather than duplicating, so re-running it repairs a broken
setup — or picks up the second CLI after you install it. Pass `--uninstall` /
`-Uninstall` to remove just our entries, from everything.

```bash
./tools/install-hooks.sh
# installed from a DMG instead of a clone? it ships inside the app:
"/Applications/Orbweaver.app/Contents/Resources/install-hooks.sh"
```

```powershell
.\tools\install-hooks.ps1
# or, installed from the setup (the folder keeps its pre-rename name):
& "$env:LOCALAPPDATA\Programs\ClaudeBuddy\tools\install-hooks.ps1"
```

For Claude Code it also copies the `orbweaver-team` skill into each account it wires
(`<config dir>/skills/orbweaver-team`; see *Personas, roles and teams*), through
`install-skill.sh` on a Mac and the same script on Windows, WSL distros included.
Re-running it refreshes that folder, which is shipped code and not yours: your
personas, roles and teams live in your pool or your project, never in there.

On macOS it also reconciles the `~/.zshenv` block that lets `ssh host command` find
tmux (see *tmux (macOS)*), from the `headlessShellPath` setting: on by default, and
off removes it. It does this on `--keepalive-only` too, which is what the app
install, the updater and the startup repair run, and `--uninstall` removes it.

It also installs one Claude Code plugin, `orbweaver-account-look`, which gives each Claude Desktop profile Orbweaver manages its account's look: the account's colours as the theme, its initials as a badge by the prompt, a backdrop, and a style. It changes only what Claude Desktop's **Code** tab draws for that profile's sessions, and only on screen: it reads no prompt, sends nothing anywhere, and a terminal `claude` session or a profile Orbweaver doesn't manage is left exactly as it was. Sound cues are a layer too, and off unless that profile's look turns them on.

The plugin goes in at user scope, into `~/.claude` and each config directory listed in Orbweaver's settings (the same list the hooks use; nothing is discovered), from a small plugin marketplace that ships inside the app (`Contents/Resources/mods` on a Mac, `mods\` beside the exe on Windows). It goes through Claude Code's own `claude plugin` commands and names nothing but its own marketplace and plugin, so your other plugins and settings are untouched. Every install and update refreshes it, and a directory that already has the current copy is left alone without starting `claude`. If no `claude` binary can be found the plugin is skipped with one line and everything else installs as usual; profiles Orbweaver launches itself still get their look, because it hands them the plugin directly.

What each profile wears comes from Orbweaver: it writes one look file per profile, with a switch for each layer (palette, badge, backdrop, style, sound), and an index of the profiles that have one. Turn a layer off in Orbweaver and that layer goes; turn a profile's look off and the plugin finds nothing for it and draws nothing. `--uninstall` / `-Uninstall` removes the plugin and its marketplace from every directory it was added to, and the Windows uninstaller does the same through `install-hooks.ps1 -Uninstall`.

A CLI you don't have is skipped and said so, not treated as an error. Underneath
it are one installer per CLI — `install-macos-hooks.sh` /
`install-windows-hooks.ps1` for Claude Code, `install-codex-hooks.sh` /
`install-codex-hooks.ps1` for Codex, `install-grok-hooks.sh` /
`install-grok-hooks.ps1` for Grok Build — and those still take the per-CLI options
described below. You only need them if you want one of those options; the
wrapper is what an install runs.

### Grok Build

Grok loads hooks from `$GROK_HOME/hooks/*.json` (`~/.grok/hooks/` by default)
and those files are **always trusted** — there is no Codex-style review step.
`install-hooks.sh` wires them when it finds Grok; `install-grok-hooks.sh` is
the per-CLI script if you only want that.

Two differences from a Claude Code orb, both because Grok works differently:

- **No `/color`.** Grok's `/theme` is TUI-wide. Auto-color derives a ring from
  the working directory and never writes into Grok's `updates.jsonl`.
- **The name comes from `summary.json`**, Grok's own title (and `/rename` when
  that has been used). The conversation in the chat panel is the ACP update
  stream at `updates.jsonl`, not Claude Code JSONL.
- **Usage orbs** (Settings → Grok Build) draw the weekly credit window Grok
  already fetches. Grok has no five-hour cap, so that ring is omitted rather
  than drawn at zero. The figure is as fresh as the last Grok session on this
  machine — Orbweaver does not hold Grok's login token — and the orb says so
  rather than implying otherwise: Grok writes its credit figure once, at
  startup, so a machine that last ran `grok` on Monday shows a dimmed orb and a
  card reading "Usage as of 2d ago".
- **Keep Grok usage fresh automatically** (same section, off by default) starts
  and stops Grok in the background roughly every twenty minutes purely to force
  that number to refresh, since there is no lighter way to ask Grok for it —
  confirmed against `grok models`, `doctor`, `inspect`, `sessions` and `grok
  agent stdio`, none of which trigger it. It runs in a scratch folder rather
  than one of your projects, needs macOS (Windows would need a pty API this
  app does not wrap, so it no-ops there rather than guessing), and is
  deliberately a second switch from the orb itself: reading a log file and
  starting your real terminal app in the background are different classes of
  action.

See `docs/grok-findings.md` for what was measured on a real session.

### Codex

**Codex will not run a hook it has not been told to trust.** A `hooks.json`
written by anything other than Codex starts out untrusted, so after wiring, the
first time you start Codex, accept the hook review it shows you — or run
`/hooks` inside it and trust the Orbweaver entries. Until you do, no hook
fires, no Codex orb appears, and **nothing anywhere tells you why**. Editing
`hooks.json` later, including re-running the installer, changes its hash and
asks you again.

The hooks go in `$CODEX_HOME/hooks.json` (`~/.codex/hooks.json` by default),
which Codex discovers on its own — nothing needs adding to `config.toml`.

Two differences from a Claude Code orb, both because Codex works differently
rather than because the support is unfinished:

- **No `/color`.** Codex has no equivalent, so a Codex orb keeps the plain ring
  and wears the green star instead of a `/color` accent. Its *name* does come
  from Codex — `/rename` if you've set one, otherwise Codex's own title, taken
  from your first message.
- **Usage orbs** (Settings → Codex sessions) draw the five-hour and weekly
  windows, and they are **live**: Orbweaver asks `codex app-server` for them
  directly, which costs no model call, needs no session open, and never touches
  Codex's login token. If Codex cannot be reached that way it falls back to the
  windows Codex writes onto each turn of the rollout — the newest snapshot that
  carries a window, across every rollout, which is not the same as the newest
  line in the newest file: Codex sends a *window-less* snapshot to every live
  session when the workspace runs out of credits, and that one is routinely the
  most recent thing on disk. A fallback figure is only as fresh as the last
  Codex session, and the orb dims and the card dates it when that is what you
  are looking at. See `docs/codex-findings.md`.
- **A Codex orb appears on the session's first message, not when Codex opens.**
  Codex fires no hooks until a thread exists, and a thread is created when you
  first speak to it — so an open-but-untouched session has no orb, and neither
  does a resumed one until you send something. Claude Code fires its
  `SessionStart` on launch, which is why the two feel different for the same
  actions. This is Codex's behaviour and nothing the hook can change.
- **The chat panel works the same way**, with its own pair of switches under
  Settings → **Codex sessions**. It reads the rollout Codex already writes, and
  with replying on it types into the session's tmux pane — including answering
  approval prompts, which are numbered exactly as Claude Code's are.

The Windows installer runs this for you if you leave the checkbox ticked, and
the macOS DMG's **Install Hooks.command** is a wrapper around it.

**WSL** is covered by the same script, opt-in via a couple of extra flags —
native Windows wiring is unaffected either way:

```powershell
.\tools\install-windows-hooks.ps1 -Wsl                       # every WSL distro that has Claude Code
.\tools\install-windows-hooks.ps1 -Wsl -WslDistro Ubuntu      # just one distro
.\tools\install-windows-hooks.ps1 -UninstallWsl -WslDistro Ubuntu   # unwire just that one
```

`-Wsl` skips a distro it doesn't detect `claude` on the PATH of (pass `-Force`
to wire it anyway); `-Uninstall` (the full teardown, as opposed to
`-UninstallWsl`) always sweeps every WSL distro regardless of how it was
originally wired, so an uninstall never leaves a dangling hook pointing at a
deleted script. The Windows installer offers a matching **"Also wire up hooks
for Claude Code running under WSL"** checkbox (shown only when it detects
`wsl.exe`), and once Orbweaver is running, its **Settings window** lists
every WSL distro with a checkbox per distro to wire or unwire it on the spot —
no script or installer re-run needed for that. Both routes only reach each
distro's *default* Linux user (see the Scope note above).

**Multiple accounts** — `CLAUDE_CONFIG_DIR` for Claude Code, `CODEX_HOME` for
Codex, e.g. an alias like `alias kwork="CLAUDE_CONFIG_DIR=~/.claude-work claude"`
— are a separate config file each, invisible to the default wiring above. The
**Settings window** has a "Claude Code profiles" and a "Codex profiles" section
on **both platforms**: add a directory name once and it's wired immediately and
re-applied on every future install, repair and uninstall. The installers read
the same list, so a fresh install picks up whatever is saved there.

macOS can also pass them explicitly:

```bash
./tools/install-macos-hooks.sh --profile-dir .claude-work
./tools/install-codex-hooks.sh --profile-dir .codex-work
```

The Windows-specific parts of this — WSL distros, and the extra flags below —
stay Windows-only, because WSL does. Note that `claude`'s own PATH detection
(the `-Wsl` skip/`-Force` logic just above) tries several shells before
giving up specifically because of this: nvm/pyenv/rustup-style installs put
their PATH line in `~/.bashrc` or `~/.zshrc` depending on which shell you
use, both of which only get read by an *interactive* shell, not the login
shell a fresh `wsl.exe -d <distro> --` invocation starts as — so a
single-shell-mode check would silently and incorrectly report `claude` as
missing for a large share of real setups. Extra accounts aren't
auto-discovered (only `~/.claude` is touched by default), but can be added
explicitly:

```powershell
.\tools\install-windows-hooks.ps1 -ProfileDir .claude-work                    # native, in addition to the default
.\tools\install-windows-hooks.ps1 -Wsl -WslProfileDir .claude-work,.claude-personal
```

or, easier for ongoing use, the **Settings window**'s **"Claude Code
profiles"** section — add a directory name there once, and it's wired on
native Windows immediately and re-applied to every already-wired WSL distro,
with no need to pass either flag by hand again. A repair or reinstall through
the Windows installer also picks up whatever's saved there automatically,
since the script reads the same file the Settings window writes to.

Whichever route you take, **restart any Claude Code sessions you already have
open** — hooks are read once at session start, so existing sessions won't
produce orbs until they're restarted.

### By hand

Pick the snippet that matches where the Claude Code session you're wiring
up actually runs, then open **that install's** `~/.claude/settings.json`
(create it if it doesn't exist) and merge in the snippet's contents:

- **Claude Code on macOS** → `claude-hooks-snippet-macos.json`. First copy
  the hook script into place and make it executable:
  ```bash
  mkdir -p ~/.claude/orbweaver
  cp OrbweaverHook.sh OrbweaverAsk.sh ~/.claude/orbweaver/
  chmod +x ~/.claude/orbweaver/OrbweaverHook.sh ~/.claude/orbweaver/OrbweaverAsk.sh
  ```
  The snippet references them via `$HOME`, so there's no username to replace.
- **Claude Code running inside WSL** → `claude-hooks-snippet-wsl.json`. Only
  needed for a second Linux user account inside a distro — `install-windows-
  hooks.ps1 -Wsl`, the installer checkbox, and the app's Settings window (see
  "The scripted way" above) all handle a distro's *default* user
  automatically, and are the easier route for that case. For a second account:
  copy `OrbweaverHook.ps1` and `OrbweaverAsk.ps1` to a local Windows folder (e.g.
  `%LOCALAPPDATA%\Orbweaver\`) and replace every `<YOUR_USERNAME>` in the
  snippet with your Windows username. `~/.claude/settings.json` here means
  the Linux user's home directory (e.g. `/home/<user>/.claude/settings.json`)
  — a completely separate file from any Windows-side config.
- **Claude Code installed natively on Windows** (not through WSL) →
  `claude-hooks-snippet-windows.json`. Same `OrbweaverHook.ps1` copy and
  `<YOUR_USERNAME>` replacement (and `OrbweaverAsk.ps1` copied beside it);
  `~/.claude/settings.json` here means
  `C:\Users\<YOUR_USERNAME>\.claude\settings.json`. One copy of the .ps1 is
  enough for both Windows-side variants — every install's hooks can point
  at the same file.

All snippets do the same thing and differ only in how they invoke the hook
script (see the platform notes below) — the hook logic, matchers, and
states are identical.

**If you already have a `hooks` block with other events in it**, don't
replace the whole thing — add `SessionStart`, `Notification`,
`UserPromptSubmit`, `PreToolUse`, `Stop`, and `SessionEnd` as sibling keys
inside your existing `hooks` object, and if you already have any of those
six keys, append these entries to their existing arrays instead of
overwriting them.

What each hook does — every one of them invokes the hook script with a
state (`idle`, `generating`, or `waiting`), which reads `session_id` and
`cwd` off the hook's own stdin JSON and writes/updates that session's
status file:
- **`SessionStart`**: fires when a Claude Code session starts (including
  `/clear` and `/compact`, which re-fire it) → `idle`, so the orb appears
  right away instead of waiting for the first prompt or tool call.
- **`UserPromptSubmit`**: fires when you send Claude a message → `generating`.
- **`PreToolUse`** (matcher `.*`, all tools): fires right before any tool
  call, including the moment right after you approve a permission
  prompt → `generating`, keeping the orb violet through multi-step tool use.
- **`Notification`** (matchers `permission_prompt` and
  `elicitation_dialog`): fires when Claude is genuinely blocked on you —
  a tool-approval dialog, or an interactive question tool (like
  `AskUserQuestion`) waiting for your answer → `waiting`. There's also an
  `idle_prompt` matcher (fires whenever Claude finishes a turn and is
  waiting for your *next free-form message*, approval-related or not) —
  deliberately left out here since it fires constantly and isn't a
  reliable "needs you" signal; add it back to the `Notification` array if
  you'd rather have that broader behavior.
- **`Notification`** with matcher `elicitation_complete`: fires right
  after you answer an interactive question → `generating`, so the orb
  doesn't stay stuck amber while Claude processes your answer (there's no
  `PreToolUse` between answering and Claude resuming, so without this the
  gap would show amber even though Claude's already back to work).
- **`Stop`**: fires when Claude's turn is fully done (no more tool calls,
  nothing pending) → `idle`.
- **`SessionEnd`**: invokes the script with `ended`, which **deletes** the
  session's status file (rather than writing to it) so its orb disappears
  immediately on a clean exit. It's a nice-to-have, not the primary cleanup
  mechanism — it's documented as unreliable on ungraceful termination
  (Ctrl+C notably; the hook gets cancelled before it can run), so the app
  still prunes stale files as a fallback (see `StaleAfter` in
  `SessionManager.cs`, which reads the "Keep orbs for" setting, and the
  "waiting is never pruned" note above).

Run `/hooks` inside Claude Code afterward to confirm all six events are
registered — do this separately for each install, since `/hooks` only
shows the config for the session you run it in.

### Answering questions and approvals without the screen (Claude Code only)

Orbweaver used to learn that a session was asking something by reading the
terminal, which fails when the pane is too small to show the whole form. Claude
Code's `PermissionRequest` hook hands the question over directly, so the Claude
Code snippets and installers also wire a second script, `OrbweaverAsk.sh` (macOS)
or `OrbweaverAsk.ps1` (Windows, and WSL through `powershell.exe`), installed
beside the hook script:

- `PermissionRequest` runs `OrbweaverAsk.sh ask 86400`, with a hook timeout of
  86430 s. It hands the question to the running app and waits for the answer.
  Whatever it prints on stdout is Claude Code's decision, so it prints exactly
  one line, and only when Orbweaver answered that exact request. With no answer,
  a bad one, no running Orbweaver, or after 24 hours, it prints nothing and exits
  0, and the terminal form works as it always did. It ends itself when its
  question is withdrawn (for instance because you answered in the terminal), when
  Claude Code goes away, or when Orbweaver has been gone (not running, or not
  responding) for 10 minutes, so an update or a relaunch does not lose an open
  question. If Orbweaver is not running when the question is asked, it exits at
  once. It also ends when the process that started it
  is gone, except under WSL, where that process is a short-lived interop shim and
  the WSL snippet passes `-NoParentCheck` (not yet measured there).
- `SessionStart` and `UserPromptSubmit` run `OrbweaverAsk.sh hello`, which only
  records that the session has the helper. They are `async`, so they never slow a
  prompt.

It is never wired into Codex or Grok Build, and `OrbweaverHook.*` is unchanged:
it still prints nothing. The app refreshes an installed copy of the helper on
startup. On a Mac it also runs the bundled installer's `--upgrade` mode, which
adds only the helper's entries to a `settings.json` that already invokes the
hook (under either its current or its pre-rename name), keeps everything else in
the file, writes the previous file to `settings.json.orbweaver-pre-ask-backup`
first and the new one atomically (and only if nothing else changed the file in the
meantime; a symlinked `settings.json` is written through to its target), leaves a
file it cannot parse exactly as it is, and does each file once (recorded in
`ask-upgraded.txt` in Orbweaver's data folder), so entries you remove are not put
back. It does not run in a copy of the app pointed at its own settings folder
(`ORBWEAVER_SETTINGS_DIR`). On Windows the app does not edit `settings.json`: the
setup's "wire hooks" task re-runs the Windows installer on every update, which is
how the hooks are refreshed there. If you wired Windows or WSL by hand and did not
choose that task, re-run `tools\install-windows-hooks.ps1` once to get the
helper. A running
session reads its hooks at start, so it picks the helper up on its next restart
(**not yet measured:** whether a session that is already running notices a newly
wired hook).

### Letting orbs message sessions that skip permission prompts

A session started with `--permission-mode bypassPermissions` makes Claude Code hold a message from another session until someone approves it in that session, unless that account's `settings.json` says `"crossSessionInbound": "accept"`. Orbweaver's message still reaches Claude Code — the chat panel reports it as sent — but the session does not read it until a person approves it there.

Orbweaver can add that one key for you. The first time you open Settings → Claude Code a card explains this, and the same switch lives under **Allow replying to sessions** as **Let orbs message sessions directly** (one switch per Claude Code config directory when you have more than one). Turning it on does not write anything by itself: it asks first, and says what it costs. **Any Claude session on this computer will then be able to message sessions that run without permission prompts, and those messages go straight in without your approval.** Press **Turn it on** to write it, or **Cancel**.

What it writes: only `crossSessionInbound` in that account's `settings.json` (for example `~/.claude/settings.json`); every other key is left as it was. The previous file is copied to `settings.json.orbweaver-backup` beside it first. A `settings.json` Orbweaver cannot parse (comments, a trailing comma, anything that is not one JSON object) is refused rather than rewritten, and the switch says so. Turning the switch off removes the key again.

To undo it by hand, delete the `"crossSessionInbound"` line from that `settings.json`, or copy `settings.json.orbweaver-backup` back over it. The app does not install this for you and the installers never write it.

**What is and is not confirmed.** Only `bypassPermissions` has been observed to make Claude Code hold a message; whether other modes, or the `--dangerously-skip-permissions` flag, do the same has not been measured. The switch in Settings writes the same file on Windows as on macOS. The offer in the chat panel depends on the session's `messagingSocketPath` being a Unix socket, and whether Claude Code on Windows provides one is unconfirmed, so the panel offer may never appear there.

### Platform notes

**macOS**: the hooks call `bash` with the script's absolute path — nothing
else needed. The script writes to `orbweaver/` under the per-user temp
directory the C library reports (`getconf DARWIN_USER_TEMP_DIR`, the same
`confstr` the app calls), so the app and hooks agree whatever `TMPDIR` the
session was launched with — OpenClaw, for one, gives every session it spawns
a private `TMPDIR`, and the hook used to follow it while the app did not.
`ORBWEAVER_STATUS_ROOT` overrides both halves for a sandbox. No `jq`
dependency; the script extracts
`session_id`/`cwd`/`transcript_path` with `sed`, and the chat name and color
with `grep`.

**WSL, chat names and colors**: the PowerShell hook reads the same transcript
records as the bash one, but a WSL session's `transcript_path` is a Linux path
that `powershell.exe` can't open, so those orbs keep the folder-name fallback
and the plain border. Native Windows sessions get both normally.

**Encoding, on Windows PowerShell 5.1 specifically**: the hook reads the
transcript with `-Encoding UTF8` and writes its status file with
`[System.IO.File]::WriteAllText` and a no-BOM `UTF8Encoding`, rather than
`Get-Content`/`Set-Content` defaults. Both are load-bearing and were caught on
a real Windows box: 5.1 reads UTF-8 as the ANSI codepage (turning `café` into
`cafÃ©`) and writes ANSI on the way out (turning it into `caf?` — actual data
loss, since chat names carry em dashes and accents far more often than paths
do). The BOM matters too: `System.Text.Json` treats a leading BOM as an
invalid start of value, so a BOM would make the app skip the file and drop
that orb entirely. PowerShell 7 defaults are already correct; being explicit
is right on both.

**Codex on Windows** carries one gap worth knowing about: a Codex orb there is
named after your first message, not after `/rename`. Codex keeps both names in a
SQLite database, and macOS can read it because the system ships a `sqlite3`
binary — Windows ships `winsqlite3.dll` but no command-line client, and
PowerShell has no built-in provider, so the hook falls back to the first message
out of the rollout. That is the same message Codex builds its own title from, so
the name is true, just not the one you chose. It matches what a Claude Code
session under WSL already does for the same category of reason.

Windows Codex support is **partly verified**, and the split is worth stating
precisely. CI builds the installer, runs it silently on a Windows runner, and
checks the result — so the setup wiring, `install-hooks.ps1`'s detection and
dispatch, and the "Codex is absent, write nothing for it" path are all exercised
on a real machine every time they change. What is **not** exercised is anything
that needs Codex actually installed: `install-codex-hooks.ps1`'s install path,
and the hook script's own Codex branch. Those are written and reviewed but have
never run. See `docs/codex-findings.md`.

**WSL** (hooks execute via a Linux shell that then calls out to Windows):
`claude-hooks-snippet-wsl.json` uses `powershell.exe`'s full path
(`/mnt/c/WINDOWS/System32/WindowsPowerShell/v1.0/powershell.exe`) plus
`-ExecutionPolicy Bypass` — both load-bearing, not stylistic:
- **Full path, not just `powershell.exe`**: hook commands run in a
  stripped-down environment that doesn't include the Windows PATH
  entries WSL normally injects into interactive shells, so a bare
  `powershell.exe` can't be found.
- **`-ExecutionPolicy Bypass`**: without it, running a `.ps1` file (as
  opposed to an inline `-Command` string) can hit `AuthorizationManager
  check failed` depending on the machine's default execution policy and
  the script's location/zone.

**Native Windows** (hooks execute directly as a Windows process, no Linux
shell in between): `claude-hooks-snippet-windows.json` calls plain
`powershell.exe` — it's already on the native Windows PATH, so no
`/mnt/c/...` prefix is needed or correct here (that path doesn't exist
outside WSL). `-ExecutionPolicy Bypass` is still needed for the same
reason as WSL.

Both Windows-side variants land in the same real `%TEMP%\orbweaver\`
folder, since `powershell.exe` resolves `$env:TEMP` to the actual Windows
temp directory regardless of which shell launched it — so a WSL session
and a native Windows session can run side by side and show up as two
independent orbs in the same `Orbweaver.exe`.

These symptoms (and an earlier WSL-only one from before this script
existed — unescaped `$env:TEMP` getting mangled by the outer Linux shell
before PowerShell ever saw it) all look identical from the outside: the
hook fires, but the status file never updates and the orb never reacts. If
you suspect a hook isn't actually reaching the script, temporarily add a
throwaway sibling hook to confirm the hook itself is firing before
debugging further downstream — `echo fired >> /tmp/some.log` on
WSL/macOS, or `cmd.exe /c echo fired >> %TEMP%\some.log` on native
Windows.

## 3. (Optional) Launch it automatically

- **Windows**: the installer does this if you tick "Start Orbweaver
  automatically when I sign in". By hand: press `Win+R`, type `shell:startup`,
  and drop a shortcut to `Orbweaver.exe` in the folder that opens. A shortcut
  you made by hand to the old `ClaudeBuddy.exe` stops working after the
  rename; delete it and create a new one pointing at `Orbweaver.exe`.
- **macOS**: install the app (from the DMG, or
  `./tools/build-macos-app.sh --install`), then System Settings → General →
  Login Items → **+** → pick **Orbweaver** from /Applications.

It'll then start quietly whenever you log in.

## Releasing

Releases are built by `.github/workflows/release.yml` and triggered by a tag.
`Orbweaver.csproj`'s `<Version>` is the single source of truth — the
packaging scripts and the installer filenames all read it, and CI refuses to
publish if the tag disagrees with it.

```bash
# 1. bump <Version> in Orbweaver.csproj, e.g. to 0.2.0-beta
# 2. write .github/release-notes/v0.2.0-beta.md
# 3. commit, then:
git tag v0.2.0-beta && git push origin v0.2.0-beta
```

CI then builds both DMGs and the Windows setup, signs and notarizes the macOS
ones, generates `SHA256SUMS.txt`, and publishes a release using those notes.
A tag containing a hyphen is marked as a prerelease automatically.

The release also carries `OrbweaverSpeech-<version>-<rid>.zip` for each of
`win-x64`, `osx-arm64` and `osx-x64` — the optional high-quality speech engine.
Those assets are not decoration: the toggle in the settings window downloads the
one matching its own version *and architecture* from this exact release, so a
release published without them hands a 404 to everyone who turns the feature on.

The Windows one is built by `tools/build-speech-engine.ps1` in the Windows job;
the macOS ones by `tools/build-speech-engine.sh` in the macOS job's rid matrix.
They are split that way because an osx-* engine cannot be cross-built — the SDK
ad-hoc signs the apphost with `codesign`, and Apple Silicon will not exec an
arm64 binary that carries no signature at all. Nothing about any of this needs
doing by hand, but a change to either script is a change to the release, which
`workflow_dispatch` is the way to test.

`workflow_dispatch` runs the same build without publishing, which is the way to
test packaging changes. Every push and PR also builds and packages via
`.github/workflows/ci.yml`, unsigned — so a break in the packaging path shows
up before a tag exists rather than halfway through a release.

Signing and notarization are handled by repository secrets, so they happen
automatically for maintainers and need no setup to contribute — a fork or a PR
builds unsigned and that's fine. Maintainer-side certificate setup lives in
[`docs/releasing.md`](docs/releasing.md).

One consequence worth knowing while working on the macOS side: notarization
requires the hardened runtime, and the hardened runtime requires the
entitlements in `tools/Orbweaver.entitlements` — JIT and unsigned executable
memory for CoreCLR, library validation off for the bundled native libs, and
Apple Events for click-to-focus. Removing any of them still notarizes cleanly
but breaks the app at runtime, so they can only be validated by running a
signed build.

## When it crashes

Orbweaver writes unhandled exceptions to a file, on by default and with nothing to
switch on:

| | |
| --- | --- |
| macOS | `~/Library/Logs/Orbweaver/crash.log` |
| Windows | `%LOCALAPPDATA%\Orbweaver\Logs\crash.log` |

One entry per crash, newest last, each starting with `===` and a timestamp, and
naming which of three paths caught it — a throw nothing caught
(`AppDomain.UnhandledException`), a faulted task nobody awaited
(`TaskScheduler.UnobservedTaskException`), or a throw inside a UI callback
(`Dispatcher.UnhandledException`). The file rolls over to `crash.log.1` at
256 KB, and one previous generation is kept.

It exists because the alternative was a macOS `.ips` crash report, whose managed
frames are unsymbolicated addresses: when Buddy aborted twice on an unattended
Mac mini, identifying the exception took two crash reports, a read of Avalonia's
source and a purpose-built probe. It is not telemetry — nothing is sent
anywhere, and deleting the file is always safe.

Two other files live beside it, and neither holds crashes. `persona.log` says
why a persona picture was not drawn. `cloud-chat.log` records what a cloud
session's chat panel decided about each turn: that a message was sent and
whether the live stream or polling is watching it, when the turn started,
whether an early idle reading was ignored, and why the turn was taken to be
over. It holds session ids and durations only, never message text or a login.
It rolls over to `cloud-chat.log.1` at 256 KB. If a reply ever fails to appear
in an open panel, this is the file to attach.

If Buddy vanished and that file is empty, the process did not die of a managed
exception: look at Console.app's crash reports instead, and at whether something
outside the app (a launchd agent, an installer replacing the bundle) stopped it.

## Notes / things you might want to tweak

- **Chat names and colors**: both hook scripts pull the newest
  `custom-title` / `ai-title` / `agent-color` records out of the session's
  transcript (`transcript_path`, straight off the hook payload) and record
  them as `title` and `color`. All three come from one read of the file's
  tail, with a full scan only as a fallback for when a long run of tool output
  has pushed them all out of that window — this runs on every tool call, so it
  stays cheap (~15 ms on a 4 MB transcript). If Claude Code ever changes those
  records' shape, the matches simply fail and everything falls back to folder
  names and the plain orb. Consumers: `OrbWindow.UpdateFrom` (glyph, tooltip,
  context menu), `OrbWindow.ApplyAccent` (border + letter color) and
  `TrayController.DisplayName`.
- **Agent teams**: `AgentTeam.cs` answers "which session leads this one", by
  reading `--parent-session-id` (plus `--agent-name` and `--agent-color`) off
  the member's own process — `KERN_PROCARGS2` on macOS via `MacOSProcessScan.ArgumentValues`,
  WMI on Windows — keyed by the `session_pid` the liveness check already uses,
  cached per pid with a one-minute valve so a recycled pid can't pin a wrong
  answer. These are Claude Code internals rather than an interface; if they
  change, the lookup returns nothing and orbs are drawn the way they were
  before teams existed.

  The first version asked the hooks instead: `teamName` out of the member's
  transcript, then `leadSessionId` out of `~/.claude/teams/<team>/config.json`.
  It worked, and it was still wrong — a hook only learns the answer when one
  next *fires*, so an agent that had gone quiet, or was already running when the
  hook was updated, kept a status file with no team in it and sat there looking
  unrelated. Found exactly that way, with two live agents and no arrows. Reading
  the process is true the moment the orb appears and needs no hook at all, which
  is also why the hook scripts carry nothing about teams.

  **A session with no pid is read from files instead** (`AgentTeamFiles.cs`).
  The hook for a Claude Code in WSL is Windows PowerShell started through WSL's
  interop, so its parent chain ends in the interop bridge and never reaches the
  Linux `claude`: every status file it writes carries `"session_pid":0`, and
  `AgentTeam.Of` answers "no team" for any pid at or below zero. Measured on a
  WSL team of four, the orbs drew alone, each wearing the main-session persona,
  while `ps` inside the distro showed every member's command line carrying the
  right `--parent-session-id`. What such a session does leave is its transcript
  — every entry from the first user entry on carries `"teamName"` and
  `"agentName"` — and `<config>/teams/<team>/config.json`, which holds
  `leadSessionId` and each member's `color`. Only the first 64 KB of the
  transcript is read, because the entry after the first carries the member's
  whole `CLAUDE.md`; the transcript path is a Linux path, so each distro from the
  `Lxss` registry key is tried as `\\wsl.localhost\<distro>\...`. The candidates
  are exactly the Claude Code sessions with no pid and a transcript path
  (`ScanProbePlan.FileTeamCandidates`), read in the scan's background half and
  applied by the UI half through `ScanProbes.TeamOf(sessionId, pid)`, which
  answers from the process whenever there is a pid and from the files only when
  there is none. A found team is kept; "not in a team" is asked again after
  fifteen seconds, because a teammate's config can land after its first status
  file. Not covered: the roster this machine serves a far machine
  (`ApplyTeams`) is still keyed by pid, so a WSL team is not yet sent over the
  direct link.

  Downstream, that one value does three things: `OrbWindow.SetTeamRole` draws a
  member smaller (the *window* keeps the orb's size — 56x56 at the default, or
  whatever the Size setting makes it — so stacking, dragging and remembered
  positions are untouched), `SessionManager.DisplayOrder()` gathers each team
  behind its lead, and `TeamLinks.cs` draws the arrows, one click-through window
  per arrow (or, with the Silk thread style, per thread, plus one per web-shaped
  team for its spokes and rings — `TeamWebGeometry` is the pure frame,
  `OrbArrangement.WebOffsets`/`FanOut` the pure placement, `ThreadTug` the pure
  tug timing), parked and reused rather than closed (see `ClaudeDesktopOverlay`
  for why closing them is unsafe). Arrow geometry measures the screen-coordinate
  units per DIP with `PointToScreen` instead of reading `Scaling`: on macOS
  Avalonia hands out points, not pixels, and assuming otherwise put every arrow
  half an orb off on a Retina display. Dragging a lead moves its members with it
  (`SessionManager.MembersOf`, captured on press in `OrbWindow`); their new spots
  are only *remembered* when their `PositionKey` differs from the lead's, since
  a team usually shares one directory and positions are keyed by directory.
- **Personas, roles and teams (CB-291)**: two halves that share nothing but a file
  layout (`profiles/`, `roles/`, `teams/` under a level), because one runs in the app
  and one runs in a Claude Code session.

  *The app's half* is `PersonaPool.cs` and `LocalPersona.CandidatesBelow`. A team
  member is found by `--agent-name`, and until this its persona was only looked up in
  the working directory and its ancestors, so a pool anywhere else drew every
  teammate in the main session's face. The candidate list is now the walk (each
  directory's `profiles/`, `.profiles-assets/` and `.orbweaver/`, unchanged and in the
  order they always were), then **each config dir's pool immediately before that
  dir's own `CLAUDE.md`**, then the shared pool. That placement is deliberate: a
  member-profile candidate is exclusive once it states any field (`ResolveFrom`,
  CB-191), and the `CLAUDE.md` that follows each account's pool is a non-member
  candidate that ends the run of member candidates, so two accounts' pools are two
  personas and the nearer replaces the farther instead of being blended field by
  field. profile-gen's fixed `persona/persona.md` is offered with a `SlugFilter` and
  only read when its front matter's `slug:` names this agent, because the same path
  is whoever's persona it happens to hold. An instance (`vector_2`) is looked up
  under its own name and then `vector` (`PersonaPool.NamesFor`). Only Claude Code
  members read the pool: agent teams are a Claude Code idea, and a gateway session's
  working directory is somebody else's disk (CB-140). The pool's root is
  `ORBWEAVER_PERSONAS`, then `personaPoolDir`, then `~/.orbweaver`
  (`PersonaPool.SharedRoot`), and the persona signature watches its files, so editing
  a pool persona reaches the orb.

  *The session's half* is `skills/orbweaver-team/`: a skill (`SKILL.md`,
  `FORMATS.md`), the four built-in roles, and `orbweaver-team.sh`, which resolves a
  spec to a manifest. It is a script because the rules (nearest file wins entirely,
  `extends`, unions, instance names) have to come out the same every run, and bash
  because Claude Code already needs one on every platform (Git Bash on Windows).
  That choice has costs worth knowing. macOS ships bash 3.2, so it uses no
  associative arrays; and on Windows a process costs about 0.1 s, so the first
  version, which used awk and sed freely, took 14 s to resolve four slots. It is
  all builtins now (a resolve is about 0.2 s under Git Bash), values come back in
  variables rather than through `$(...)` because each of those is a fork, and the
  one remaining trap is that **every path join strips a trailing slash first**: the
  walk up from `$PWD` reaches `/`, and `/` joined to `/profiles/x` is `//profiles/x`,
  which Git Bash reads as a UNC path to a host called `profiles`, so each `[ -f ]` on
  one waited about 2.7 s for it. Tests are `tools/test-orbweaver-team.py` (the
  resolver, under Git Bash on Windows with Windows-style paths) and
  `tools/test-install-skill.py`, both CI steps.

  *Installing it* is `tools/install-skill.sh` on macOS, called by
  `install-macos-hooks.sh` once per settings file it wires (so each saved profile
  gets its copy by the same path as the default account), and `Set-OrbweaverSkill` in
  `install-windows-hooks.ps1` at each of its four sites (native, a second native
  account, a WSL distro, a distro's second account). The copy is its own script on
  the Mac because `install-macos-hooks.sh` needs osascript and can only run there.
  An install replaces `skills/orbweaver-team` outright and `--uninstall` removes that
  one folder; the app bundle's `Resources/skills` and the Inno Setup `{app}\skills`
  carry the source.

  Findings that shaped it, from spawning real teammates (2026-10-28): a named spawn
  with no `isolation` and no `run_in_background` is a team member process; a
  teammate does not know its own name when it starts, so its prompt must say; a
  `subagent_type` naming a persona the session cannot see **falls back to a generic
  agent without an error**, so the skill never relies on one; and a teammate inherits
  the project's main-session persona from `CLAUDE.md` unless told otherwise. The
  spawn's `model` passes through (`--model haiku` was observed); `effort` produced no
  flag, so it is not offered.
- **Color palette**: `AgentColors` at the top of `OrbWindow.axaml.cs` maps
  `/color` names to hex. Claude Code renders its accents as xterm-256 indices,
  so these are the matching cube values — but only `green` (index 35) and the
  two auto-assigned accents seen in other sessions (37 teal, 175 pink) are
  confirmed; the rest are same-band guesses for their hue. To correct one,
  set that color in a session and read the escape sequence Claude Code emits:
  `tmux capture-pane -p -e | grep -o $'\033\[38;5;[0-9]*m'`. An unrecognized
  name (one added to Claude Code later) falls back to the plain border and
  white letter, so add a line there rather than expecting a crash.
- **Colors and animation**: `OrbColors.cs` is the one place that answers "what
  colour is this state" — `DefaultIdle` / `DefaultGenerating` / `DefaultWaiting`
  are the shipped three, and the live values are a projection over the
  `orbColors` block in `settings.json` (`null` there means "use the default", so
  retuning a shipped colour still reaches anyone who never picked their own).
  Three things read it: `OrbWindow`'s fill and glow, `TrayController.Tinted()`,
  which recolours the baked tray PNGs at runtime, and the settings window's
  pickers. Nothing observes it, so a writer calls
  `SessionManager.ReapplyStateColors()` — needed because `UpdateFrom` only
  re-applies a colour when the *state* changes, so a quiet orb would otherwise
  keep the old fill forever. The breathing/pulse timings stay in `ApplyState()`
  / `StartPulse()`, and `ApplyState`'s switch is now about motion only.

  `tools/make-icons.py` still holds a hand-synced copy of the three defaults,
  but what matters at runtime is the *alpha* channel of `Assets/tray-*.png`:
  each is a single colour over an alpha mask, which is what makes an exact
  re-tint possible — redrawing the ring in C# instead would change its shape.
- **When an orb goes away**: `SessionManager.ScanAndUpdate()` has all five rules
  in order — superseded-session-id (`Superseded()`, newest file wins per
  `session_pid`), then process-gone (`ProcessLiveness.IsRunning`, a
  `kill(pid, 0)` on Unix and `Process.GetProcessById` on Windows), then the
  backgrounded-husk test (`TranscriptHandoff.EndsBackgrounded`, gated by
  `SessionPresence.CouldBeABackgroundedHusk` so only a session the daemon does
  not vouch for pays the stat), then the `waiting` exemption, then the lifetime
  timer. The husk test sits *above* the `waiting` exemption deliberately: a husk
  frozen on `waiting` is not waiting on anyone. The scan reads every status file
  into a `ScanEntry` list *before* judging any of them, because `Superseded`
  needs to compare files against each other; that pre-pass is also where the
  mtime the timer uses comes from, so it's read once per file per scan rather
  than twice. A recycled pid reads as alive, which errs toward keeping an orb
  rather than dropping a live session's, and the timer still catches that unless
  the lifetime is Forever.

  "The daemon does not vouch for" is every ClaudeCode session reading `NotAJob` or `Unknown`, and on a machine with nothing background-ish running that is every ordinary terminal session — the husk test runs, and pays its `FileInfo` stat, for all of them every scan, not only for a real husk. That widened from CB-20's own change and went unmeasured until CB-22's `HuskScanCostTests`: 15 live sessions with transcripts named, one mid-generation so its cached answer can never be reused, scanned 300 times — 1.1664-1.1665ms/scan, against 1.0211-1.0236ms/scan for the same fifteen with no transcript path at all, so roughly 0.14-0.15ms/scan is this check. Negligible against the two-second poll interval, so it stays ungated by status-file state rather than narrowed further.
- **Stacking layout and staleness**: `SessionManager.cs` has the stacking
  math (`ReflowPositions()`, which steps over orbs the user has dragged —
  those live in `orbPositions` in `settings.json`, keyed by the session's
  directory; see `RestoreOrbPosition()`) and `StaleAfter`, which is read from
  the "Keep orbs for" setting rather than hard-coded — it controls how long an
  idle/generating session's orb sticks around before being pruned, and is
  `null` for Forever. `waiting` is exempt either way, see above. The choices
  the settings window offers live in `LifetimeChoices` in
  `SettingsWindow.cs`.
- **Reading `settings.json` by hand**: `OrbweaverSettings.cs` maps every field
  itself rather than deserializing a type, and the whole read sits in one
  `catch` that falls back to *all* defaults — so a wrong-typed value costs you
  the entire file, profile names and dragged orb positions included. The
  `orbColors` block is read through `Text()` for exactly that reason: a
  `"idle": 5` there degrades to the default colour and nothing else. The older
  fields still use `GetValue<T>()` and still have the sharp edge.
- **The settings window**: `SettingsWindow.cs`, built in code rather than
  XAML. `Orbweaver --settings` opens it straight at launch, which beats
  clicking through the status-bar menu when the window itself is what you're
  editing.

  Controls are **not** styled here. On macOS the app loads
  [Devolutions' MIT AppKit theme](https://github.com/Devolutions/avalonia-extensions/tree/master/src/Devolutions.AvaloniaTheme.MacOS)
  (`<DevolutionsMacOsTheme />` in `App.axaml`) and Windows swaps back to
  Fluent in `App.Initialize`. Avalonia draws every control itself — it has no
  native AppKit controls to use — so the alternative was hand-restyling
  switches, pop-ups and checkboxes, which kept landing close-but-wrong because
  AppKit's metrics and states aren't published anywhere to copy from. What
  *is* still hand-built is the layout around them: the grouped cards, the
  hairlines and the window tint, since no control theme has an opinion about
  those. `TransparencyLevelHint` asks for the vibrant material (`AcrylicBlur`
  maps to `NSVisualEffectView`; Windows takes Mica) and the card brushes are
  mixed per theme variant in one place at the top of the "Mac-ish chrome"
  section.

  Two things to know before touching this. The theme must be declared **in
  XAML**: added from code its templates render nothing at all — labels appear
  and every switch, field and pop-up comes out invisible. And its
  `ToggleSwitch` template is broken against Avalonia's control, which demands
  a `Panel` named `PART_MovingKnobs`; the first switch measured throws and
  takes the app down. Confirmed on Avalonia 11.3.7 *and* 12.0.2 with the
  theme's newest build for each, so it isn't a version mismatch.
  `BorrowFluentToggleSwitch()` lends Fluent's switch template to this one
  window as the workaround, and `Switch()` degrades to a checkbox if even that
  stops working. Delete both once upstream fixes it.
- **macOS + Spaces**: orbs follow you across Spaces and show alongside
  full-screen apps. Avalonia doesn't expose `NSWindow.collectionBehavior`,
  so `MacOSWindowExtensions.cs` sets it (`canJoinAllSpaces` +
  `fullScreenAuxiliary`) through the native window handle when each orb
  opens — that's the file to tweak if you'd rather orbs stay put.
- **Status-bar icon and menu**: `TrayController.cs`. Two things there are
  load-bearing rather than stylistic: its single `NativeMenu` is repopulated
  in place (assigning a *new* `NativeMenu` to an already-exported `TrayIcon`
  throws "The menu being updated does not match" on macOS), and the menu is
  only rebuilt when a signature of the session list actually changes —
  otherwise the 2-second poll would dismiss the menu while you're reading
  it. Icon art comes from `Assets/tray-*.png`, drawn by
  `tools/make-icons.py`. The Claude Desktop section folds its own digest into
  that same signature, and additionally holds rebuilds back while the menu is
  open (`NativeMenu.Opening` / `Closed`), since submenus make people linger.
  The tray *icon* is never held back — it's the urgent half.
- **Claude Desktop profiles**: `ClaudeDesktopManager.cs` (discovery, the
  process scan, launch/quit/reveal), `ClaudeDesktopSection.cs` (the menu
  block), `MacOSProcessScan.cs` (libproc + `sysctl`), `MacOSAppActivation.cs`
  (`NSRunningApplication`). `TrayController` calls two methods on the section
  and knows nothing else about it, so removing the feature is a small revert
  plus deleting those four files.
- **Bundle metadata**: `tools/build-macos-app.sh` writes `Info.plist`
  inline — bundle id, version, `LSUIElement`, and the Automation usage
  string all live there.
- **Click-to-focus coverage**: `TerminalFocuser.cs` maps what the hook
  scripts record (`term_program`, iTerm session UUID, tty, tmux socket/pane
  on macOS; `term_pid` on Windows; `session_pid` on both; and `entrypoint`,
  which marks a Claude Desktop-hosted session that has no terminal to focus,
  plus `host_session_id`, which names that chat's Desktop record) to an AppleScript that selects the right
  window, an `open -a` activation, or a `SetForegroundWindow` call. Adding a
  terminal only means adding a case if you want *exact tab* selection for it
  — plain activation already works for anything that lives in an `.app`.
  Focus work runs on a background thread (it shells out and waits), so a
  click can't stall the orb animations.
- **Turn sounds**: a chime on three transitions — `generating → idle` and
  `waiting → idle` (both read as a turn finishing) and any known state
  `→ waiting` (a session needs you) — decided by pure classifiers in
  `TurnSignals.cs` and `TurnSoundPolicy.cs`, so the scan wiring in
  `SessionManager.cs` only has to hand over what happened and never has to
  decide whether to make noise. `waiting → idle` counts because Claude Code
  and Grok wire no `PostToolUse` hook, so approving the last permission
  prompt of a turn never re-asserts `generating` before `Stop` moves the
  status straight from `waiting` to `idle` — without this arm, that turn
  finished with no sound at all. `ChimePlayer.cs` plays the
  actual sound (`afplay` on macOS, `Media.SoundPlayer` via PowerShell on
  Windows), capped at 5 seconds and never sharing a process slot with
  `TextToSpeech`, so a chime can never cancel speech. `SystemSoundCatalog.cs`
  lists and resolves the platform's own sound drawer — no audio ships with
  the app. Settings live under "Sounds" (master switch, plus a picker per
  trigger offering Off, a spoken vibe-code summary (two or three sentences) for the finished trigger
  only, every system sound, or a chosen file); an individual orb can override
  either trigger from its right-click "Sound" submenu, keyed by
  `SessionManager.SoundKeyFor`.
- **Mute** (CB-298): one switch for every sound the app makes, reachable from the tray menu's "Mute" checkbox, the Ctrl+Alt+M hotkey and the speaker button in every chat panel's header, all three the same flag, so flipping one moves the others. Muting stops what is already playing mid-sentence, then keeps speech, chimes and the vibe summary silent — a muted turn does not even pay for the summariser — until unmuted. It is persisted as `muted` in `settings.json` and survives a restart, and it writes that one key: `speechVolume`, `alertVolume`, `turnSoundsEnabled` and every per-orb sound override are left exactly as they were, so unmuting puts back what was there. While it is on, the tray icon wears a slash and its hover text ends in ", muted". The gate is the two places that start a sound process, so the previews in Settings (the voice and chime buttons) are silent while muted too — deliberately. Voice input is not affected.
- **Volume** (CB-200): two independent levels in settings, `speechVolume` and `alertVolume`, each 0 to 1 and defaulting to 1 — at which every backend gets exactly the argv, script and text it got before the sliders existed. `AudioVolume.cs` owns every rule turning a level into a backend's units: `[[volm N]]` embedded in the text for `say` (which has no volume flag), `SpeechSynthesizer.Volume` 0–100 for SAPI, a `CLAUDEBUDDY_SPEECH_VOLUME` environment variable for the Kokoro engine (which hands it to `afplay -v` on macOS and KokoroSharp's own `SetVolume` on Windows), `afplay -v` for macOS chimes, and a sample-scaled cached copy of the WAV for Windows chimes, since `Media.SoundPlayer` has no volume. A custom `speakCommand` gets the same `CLAUDEBUDDY_SPEECH_VOLUME`, always set, and applies it only if it reads it. The slider is never greyed out; a note under it says so whenever the engine that will speak is a custom command — globally, or for any orb whose persona voice resolves to one (`SessionIdentity.OrbEngines`, from the in-memory persona registries and the already-built voice list; if no list has been built yet, the note states both caveats as rules). A `speakEngine` of `custom` with no command configured speaks with a system voice and gets no note; the Alert slider does not depend on the engine.
  - **What the levels do not promise.** A percentage is a position on the slider, not a decibel figure. `say`'s `[[volm]]` is not linear for every voice: measured by rendering to a file, Ava (Premium) scaled linearly, but Samantha, Karen and Susan (Enhanced) at 50% came out at about 25% amplitude. SAPI applies its own curve too. On Windows, a chime is made quieter by scaling a copy of the WAV's samples, which works for uncompressed PCM and 32-bit float only — every sound under `C:\Windows\Media` qualifies, but a compressed WAV you chose yourself (ADPCM, MP3-in-WAV and the like) plays at full volume, and the Alert volume row says so on Windows. A malformed WAV plays unscaled the same way rather than failing.
  - **The high-quality voice needs this version's engine.** Kokoro receives the level through `CLAUDEBUDDY_SPEECH_VOLUME`, which engines from before CB-200 ignore — they speak at full volume. Right after an upgrade, until the new engine finishes downloading (and on a development build whose engine was never published), Buddy speaks through the older engine it already has, and the Speech volume row says "Takes effect once the updated voice engine is installed" beneath a slider that still saves the level for when it arrives — and says the same for orbs whose own voice is Kokoro when the global one is not. Which engine can honour it is judged by what the engine *is*, not where it sits: its build writes `engine-contract.txt` beside the executable (from `SpeechEngineContract.ContractVersion`, currently `1` = honours the volume variable), and an engine folder without one — any engine released before CB-200, including one that shares this build's version number and so its folder — is treated as ignoring the level. The variable's name and the stamp's live in `tools/OrbweaverSpeech/SpeechEngineContract.cs`, the one file compiled into both the app and the engine.
