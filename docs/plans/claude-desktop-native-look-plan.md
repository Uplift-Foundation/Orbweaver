# Claude Desktop native account look: plan (CB-580, from the CB-581 spike)

Status: **approach approved by the requester on 24 Dec 2026; Stage 0 run on the MacBook the same day.** It is written against `docs/claude-desktop-theming-findings.md`. The link the plan rested on is measured: a session Claude Desktop started loaded the mod from the app's launch environment and a desktop client attached and reported the whole look drawn. What it looks like on screen has not been captured, and Windows has not run a signed-in session; both are carried by the first stories' real-machine checks.

## What the spike changes about the epic

CB-580 pictured a theme file installed into a profile. There is no such thing. What Claude shipped is narrower and, for this purpose, better in two ways and worse in one:

- A look belongs to a **session**, is set by a **mod** each time the session starts, and is stored nowhere in the profile. So there is nothing to migrate inside userData, nothing an app update can delete, and nothing to undo: stop setting it and it is gone.
- The same look is drawn by the **phone** when that session is opened there. Per-account identity on the phone comes with it instead of being a separate build.
- It reaches **Code tab sessions only**. The Chat tab is the claude.ai web app and Cowork sessions are deliberately kept from local mod folders. A profile sitting on Chat shows no look, so the overlay cannot simply be deleted (see the fork below).

And one design is closed: a mod cannot ask which account it is running as (`$.session.identity()` is refused to an ordinary mod), so the look has to be handed to the mod from outside.

## The design

**One mod, `orbweaver-account-look`, shipped with Orbweaver, and one file per profile that says what the look is.**

1. **One identity source.** A pure `AccountLookSource` gives, for a Claude Desktop profile, the same name, colour, initials and logo the usage orb for that account already wears (CB-287's `AccountOrbOverride`, falling back to today's `ClaudeDesktopColors` choice). The tray swatch, the Dock icon, the overlay, the look and the frames the phone gets all read it, and the hand-copied palette in `ClaudeDesktopColors` goes.
2. **The palette is derived in C#, and checked by Anthropic's generator in the mod.** `AccountLookPalette` (pure) turns one colour into the six anchors per mode the findings measured as safe for all nine colours. Orbweaver writes them, with the name, initials and logo, to `<data dir>/desktop-look/<profile>.json`, plus an `index.json` listing each profile's userData root and its file. The mod passes the anchors to `makeColors`, and sets the look only if no line says Desktop won't paint it. The rule that decides colours is therefore C# under the 100% rule, and the mod stays a thin reader.
3. **The mod is told its profile by the launch environment.** Orbweaver sets `ORBWEAVER_DESKTOP_LOOK`, naming the profile's look file, on the app it launches, beside `CLAUDE_CODE_PLUGIN_DIRS`; Stage 0 measured both kinds of variable arriving in every session. Nothing else tells it: `CLAUDE_USER_DATA_DIR` does not reach a session, the app's own profile-path variable is hidden from a mod, and the account's identity is refused. On Windows this needs a different launch call: `LaunchWindows` activates the package by AUMID, which carries no environment, where the `claude-desktop.exe` execution alias was measured to. For an instance Orbweaver did not launch (the Dock, the Start menu, Claude's own relaunch) the fallback is the mod installed at user scope plus a lookup of the per-chat record `claude-code-sessions/*/*/<CLAUDE_CODE_HOST_SESSION_ID>.json` through `index.json`. That record lands about four seconds after the session starts, so the mod retries, and on that path the look arrives a few seconds late. The fallback is not yet run end to end and is its own acceptance criterion in the delivery story. The app warms a spare session before anyone opens one and fires `session.start` twice, so the mod sets the look on every `session.start` and `session.attach`.
4. **It shows who, not only a colour.** A `BesidePrompt` cell (and `AbovePrompt` where there is no Code tab cell) with the account's initials or logo and name, drawn as SVG.
5. **It reports back.** At every `session.start` and `session.attach` the mod writes `<data dir>/desktop-look/state/<profile>.json`: app version, engine version, whether a drawing client is attached, and any won't-paint line. Settings reads it. This is the probe's own mechanism, already run on both machines.
6. **Delivery to the session** is the launch environment first: `CLAUDE_CODE_PLUGIN_DIRS` on the app Orbweaver launches, which Stage 0 confirmed and which touches nothing outside Orbweaver's own data directory. The fallback, for instances Orbweaver did not launch, is a user-scope install into the Claude Code config directory. Desktop sessions were measured running in the default `~/.claude` whatever the profile, so that install is one per machine, not one per profile, and it is the profile lookup above that keeps the looks apart.

Nothing in any of this is inside `Claude.app` or the MSIX package.

## Decisions, made by the requester on 24 Dec 2026

1. **The overlay is a fallback only.** Off wherever the native look draws; on for a profile whose app is too old for mods or has no mod installed. A per-profile setting offers fallback, always and off. CB-580's "no topmost overlay" is therefore true by default and stays overridable.
2. **The full custom look, not colours alone.** A per-account backdrop scene under the app's panels, restyled message bubbles and type, and optional sound, beside the palette and the identity badge. It is built in layers so each can fail alone: palette and badge, then backdrop, then bubble and type style, then sound (off by default, one switch). A person's accessibility settings win over the style, and permission prompts, code blocks and the message box stay the app's own, by Claude's design. Each layer reports into the state file, and a layer the app refuses after an update drops out without taking the palette with it.
3. **Stage 0 is closed by one sign-in from the account's owner** on a throwaway profile, before any story is built.

## Scope, per CB-435

- **Local:** as above, macOS and Windows.
- **Remote machine:** each machine's Orbweaver themes its own profiles from its own settings, and the peer link carries nothing for this, as a decision (CB-592). An earlier draft of this line said CB-340 already carries the identity across the peer link; it does not. CB-340 carries a usage account's look to the phone over the relay (frames-v12), and the peer link carries no usage-orb identity at all. A Claude Desktop profile is a window of Claude Desktop on the machine it runs on, and the peer link neither shows nor launches another machine's profiles. A session opened from another desk is drawn by Claude's own app there, from the look the mod set.
- **Phone:** a themed session opened in Claude's mobile app is drawn by that app from the same `$.theme.set`. In Orbweaver-Mobile, the account's colour and logo come from the same identity source through the relay. If a frame field is missing for colour, that is a contract change with a paired PR in `Orbweaver-Mobile`, staffed from the start.
- **Cannot exist:** a taskbar or Dock icon on the phone.

## Stages and stories

**Stage 0. Finish the spike (this ticket, CB-581). Done on the MacBook, 24 Dec 2026.** One throwaway profile, signed in once by the owner: five sessions loaded the mod from the launch environment, a desktop client attached to each, and the full look (palette, scene, style, sound cue) was accepted and reported drawn; the same profile relaunched without the variables loaded nothing. The findings have the detail. Not done: a capture of the screen, and the same run on the Windows PC, which needs a sign-in there. Story 3's real-machine check carries both.

Then the ten stories, each a `Story` under CB-580. Every one ships unit, integration and UI tests covering 100% of the lines it adds, a `tests/UiScreenshots` capture for each visible surface, and the real-machine check named.

| # | Story | Acceptance | Real-machine check |
| --- | --- | --- | --- |
| 1 | **One account identity source.** `AccountLookSource` replaces the palette copy; tray, Dock icon, overlay and usage orb read it; the account's colour crosses the relay (CB-592, frames-v32). | A profile and its usage orb show the same name, colour, initials and logo. Changing one changes all. Existing profiles keep their colour with no action. A profile with no usage account still gets its folder colour. | Two profiles on the MacBook: change a colour in Settings, read the tray swatch and Dock icon back; the phone's account card wears the same colour. |
| 2 | **Palette and look file.** `AccountLookPalette` (pure) and the writer for `<profile>.json` and `index.json`. | Every colour a profile can have, and an arbitrary picked one, yields anchors with no won't-paint line under the pinned generator. A colour that cannot (pure grey, near-white) falls back to the neutral look and says so. Files are written atomically and rewritten only on change. | The probe's generator run over the written files on both machines. |
| 3 | **The mod: palette and badge.** `orbweaver-account-look`: reads its file, finds its profile, sets the palette, draws the badge, writes state. Packaged by `build-macos-app.sh`, the dmg and `Orbweaver.iss`. | With a look file, a session gets the look and badge. With none, or for a profile not in the index, the mod sets nothing and writes nothing. It never clears another mod's theme. `claude plugin validate` passes in CI. | Two signed-in profiles side by side on the MacBook and the Windows PC, different colours, a third on Default with no look. |
| 4 | **Backdrop scene.** A per-account vector scene under the app's panels, generated from the account colour and logo, with a still resting state. | The scene draws on desktop and mobile, stays inside the engine's length and structure limits for every colour, and looks finished with motion removed. A scene the app leaves blank is reported in the state file and the palette still stands. | Two signed-in profiles side by side, one with reduced motion on. |
| 5 | **Bubble, type and sound style.** Message bubbles, headings and tool rows restyled per account; optional cues and ambience, off by default. | Every style value is inside the documented ranges. A build that refuses `style` or `sound` gets the look without that layer, and the state file names the layer dropped. Sound never plays unless the user turned it on in Orbweaver and in the session. | One profile on each machine; the sound layer is listened to on the Windows PC. |
| 6 | **Delivery.** Install, update and removal of the mod into the config directories Orbweaver manages, by the route Stage 0 picked. `tools/install-hooks.sh` and `.ps1` parity. | A fresh install themes the next session with no prompt beyond the ones Claude itself shows. Uninstall removes it. An existing `CLAUDE_CODE_PLUGIN_DIRS` or plugin of the user's is preserved. An instance started from the Dock, or relaunched by the updater, is themed as its own profile. | Install on all three machines; on the MacBook start a profile from the tray and the same one from the Dock. |
| 7 | **Settings.** Per profile: preview, colour, logo, "re-apply", and the state ("applied", "waiting for a session", "app updated, re-checking", "not supported on this version"). | Each state is reachable from a state file fixture. The preview is drawn from the same anchors the look file holds. | Screenshots on both rids; one real profile walked through the four states. |
| 8 | **Overlay to fallback, and migration.** Per the decision above. First run after upgrade writes looks and installs the mod without asking; the old overlay setting maps to the new one. | A profile whose state says the look is drawn gets no overlay by default. A profile on an app without mods keeps it. No setting is lost. | Upgrade the MacBook from the released build with two profiles and read the overlay window list before and after. |
| 9 | **Updates.** Re-validate when the app or engine version in a state file changes; refresh of the vendored generator is a release step. | A state file from a newer engine with a won't-paint line turns the profile to "not supported on this version" and the overlay fallback on, with no user action, and back when it clears. | Fixture-driven; the real check is the next Claude Desktop release. |
| 10 | **Windows identity outside the window.** Measure whether a profile's taskbar button can carry its own icon or overlay badge without touching the package; ship it or record the gap. | Either a per-profile taskbar identity on Windows, or a paragraph in the findings saying why not, with the measurement. | The Windows PC, two profiles. |

Stage 0 is done, so nothing waits on it. Stories 1 and 2 go first because 3 to 9 read what they produce; 10 is independent.

## Models

Stage 0 and the architect pass on stories 3 to 6 (a contract someone else reads: the mod API and the look file) on `fable`. Stories 1, 2, 7, 8, 9 on `sonnet`, 3 to 6 on `opus`.

## Risks, plainly

- **Drawn is not the same as seen.** Stage 0 has the engine's word that a drawing client is attached, not a pixel. Story 3 does not close without a capture.
- **Harness sessions are real sessions.** They run on the owner's account, turn Remote Control on and leave transcripts in the shared config directory, so every real-machine check uses a throwaway profile and removes what it made.
- **Managed settings.** An organisation can restrict which mods load. This user's accounts are in an organisation with policy set. Stage 0 runs under that policy, on purpose.
- **Silent non-paint.** A palette that fails contrast paints nothing and reports nothing to the mod's caller. The mod's own check and the state file are the mitigation, and they are why the derivation is pinned by tests against the generator.
- **The generator is Anthropic's file.** Its header says to copy it into a mod's `hooks/` folder and leave it as it is, which is what shipping it in the mod does. It is vendored with its two hashes recorded and refreshed at release.
- **Three app versions on one Mac.** Every decision is per profile, read from that profile's state file, never from `/Applications`.
