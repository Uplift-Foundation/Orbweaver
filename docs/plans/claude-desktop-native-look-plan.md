# Claude Desktop native account look: plan (CB-580, from the CB-581 spike)

Status: **approach approved by the requester on 24 Dec 2026, Stage 0 pending.** It is written against `docs/claude-desktop-theming-findings.md`, and one link in it is still unmeasured: a look drawn by a session that a signed-in Claude Desktop profile started. Stage 0 below closes that. No story is built before it does, and the stories are not filed on the board until then, because the delivery story changes shape with the answer.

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
3. **The mod finds its own profile, in this order:** a launch variable naming the look file (`ORBWEAVER_DESKTOP_LOOK`) if Orbweaver started the app and the variable arrived; otherwise the profile whose `claude-code-sessions/*/*/<CLAUDE_CODE_HOST_SESSION_ID>.json` exists, from `index.json`; otherwise nothing, and it sets no look. The second step is what makes it work for an instance started from the Dock, the Start menu or Claude's own updater, none of which Orbweaver launched. It deliberately does not read `CLAUDE_USER_DATA_DIR`: on Windows that variable was not in the running app's environment even when set at launch. On Windows the first step also needs a different launch call: `LaunchWindows` activates the package by AUMID, which carries no environment, where the `claude-desktop.exe` execution alias was measured to.
4. **It shows who, not only a colour.** A `BesidePrompt` cell (and `AbovePrompt` where there is no Code tab cell) with the account's initials or logo and name, drawn as SVG.
5. **It reports back.** At every `session.start` and `session.attach` the mod writes `<data dir>/desktop-look/state/<profile>.json`: app version, engine version, whether a drawing client is attached, and any won't-paint line. Settings reads it. This is the probe's own mechanism, already run on both machines.
6. **Delivery to the session** is one of three, to be fixed by Stage 0, in this order of preference: a local-folder marketplace installed at user scope into each Claude Code config directory Orbweaver already installs hooks into; `CLAUDE_CODE_PLUGIN_DIRS` in the `env` block of that directory's `settings.json`, which the hook installer already edits; the launch environment alone. The first is the route Claude documents for desktop sessions and survives managed-settings policy best. The last is the least footprint and misses every instance Orbweaver did not start.

Nothing in any of this is inside `Claude.app` or the MSIX package.

## Decisions, made by the requester on 24 Dec 2026

1. **The overlay is a fallback only.** Off wherever the native look draws; on for a profile whose app is too old for mods or has no mod installed. A per-profile setting offers fallback, always and off. CB-580's "no topmost overlay" is therefore true by default and stays overridable.
2. **The full custom look, not colours alone.** A per-account backdrop scene under the app's panels, restyled message bubbles and type, and optional sound, beside the palette and the identity badge. It is built in layers so each can fail alone: palette and badge, then backdrop, then bubble and type style, then sound (off by default, one switch). A person's accessibility settings win over the style, and permission prompts, code blocks and the message box stay the app's own, by Claude's design. Each layer reports into the state file, and a layer the app refuses after an update drops out without taking the palette with it.
3. **Stage 0 is closed by one sign-in from the account's owner** on a throwaway profile, before any story is built.

## Scope, per CB-435

- **Local:** as above, macOS and Windows.
- **Remote machine:** each machine's Orbweaver themes its own profiles. What crosses the peer link is the identity (name, colour, initials, logo stamp), which CB-340 already carries for usage orbs, so a profile wears the same look on both desks. Named in the identity story, not a follow-up.
- **Phone:** a themed session opened in Claude's mobile app is drawn by that app from the same `$.theme.set`. In Orbweaver-Mobile, the account's colour and logo come from the same identity source through the relay. If a frame field is missing for colour, that is a contract change with a paired PR in `Orbweaver-Mobile`, staffed from the start.
- **Cannot exist:** a taskbar or Dock icon on the phone.

## Stages and stories

**Stage 0. Finish the spike (this ticket, CB-581).** One signed-in scratch profile on the MacBook: the probe records the session's surfaces, what `$.theme.set` answered, and which variables arrived; the same profile relaunched without the mod is the negative control; one capture from a shell that can see the screen shows what the palette actually covers. Then the same on the Windows PC. It decides delivery (design point 6) and confirms or kills the profile lookup (point 3). If Desktop does not paint a mod's look in a Code tab session at all, the epic stops here and goes back to the requester.

Then the ten stories, each a `Story` under CB-580. Every one ships unit, integration and UI tests covering 100% of the lines it adds, a `tests/UiScreenshots` capture for each visible surface, and the real-machine check named.

| # | Story | Acceptance | Real-machine check |
| --- | --- | --- | --- |
| 1 | **One account identity source.** `AccountLookSource` replaces the palette copy; tray, Dock icon, overlay and usage orb read it; identity crosses the peer link and relay. | A profile and its usage orb show the same name, colour, initials and logo. Changing one changes all. Existing profiles keep their colour with no action. A profile with no usage account still gets its folder colour. | Two profiles on the MacBook: change a colour in Settings, read the tray swatch and Dock icon back; the mini and the phone show the same identity. |
| 2 | **Palette and look file.** `AccountLookPalette` (pure) and the writer for `<profile>.json` and `index.json`. | Every colour a profile can have, and an arbitrary picked one, yields anchors with no won't-paint line under the pinned generator. A colour that cannot (pure grey, near-white) falls back to the neutral look and says so. Files are written atomically and rewritten only on change. | The probe's generator run over the written files on both machines. |
| 3 | **The mod: palette and badge.** `orbweaver-account-look`: reads its file, finds its profile, sets the palette, draws the badge, writes state. Packaged by `build-macos-app.sh`, the dmg and `Orbweaver.iss`. | With a look file, a session gets the look and badge. With none, or for a profile not in the index, the mod sets nothing and writes nothing. It never clears another mod's theme. `claude plugin validate` passes in CI. | Two signed-in profiles side by side on the MacBook and the Windows PC, different colours, a third on Default with no look. |
| 4 | **Backdrop scene.** A per-account vector scene under the app's panels, generated from the account colour and logo, with a still resting state. | The scene draws on desktop and mobile, stays inside the engine's length and structure limits for every colour, and looks finished with motion removed. A scene the app leaves blank is reported in the state file and the palette still stands. | Two signed-in profiles side by side, one with reduced motion on. |
| 5 | **Bubble, type and sound style.** Message bubbles, headings and tool rows restyled per account; optional cues and ambience, off by default. | Every style value is inside the documented ranges. A build that refuses `style` or `sound` gets the look without that layer, and the state file names the layer dropped. Sound never plays unless the user turned it on in Orbweaver and in the session. | One profile on each machine; the sound layer is listened to on the Windows PC. |
| 6 | **Delivery.** Install, update and removal of the mod into the config directories Orbweaver manages, by the route Stage 0 picked. `tools/install-hooks.sh` and `.ps1` parity. | A fresh install themes the next session with no prompt beyond the ones Claude itself shows. Uninstall removes it. An existing `CLAUDE_CODE_PLUGIN_DIRS` or plugin of the user's is preserved. An instance started from the Dock, or relaunched by the updater, is themed as its own profile. | Install on all three machines; on the MacBook start a profile from the tray and the same one from the Dock. |
| 7 | **Settings.** Per profile: preview, colour, logo, "re-apply", and the state ("applied", "waiting for a session", "app updated, re-checking", "not supported on this version"). | Each state is reachable from a state file fixture. The preview is drawn from the same anchors the look file holds. | Screenshots on both rids; one real profile walked through the four states. |
| 8 | **Overlay to fallback, and migration.** Per the decision above. First run after upgrade writes looks and installs the mod without asking; the old overlay setting maps to the new one. | A profile whose state says the look is drawn gets no overlay by default. A profile on an app without mods keeps it. No setting is lost. | Upgrade the MacBook from the released build with two profiles and read the overlay window list before and after. |
| 9 | **Updates.** Re-validate when the app or engine version in a state file changes; refresh of the vendored generator is a release step. | A state file from a newer engine with a won't-paint line turns the profile to "not supported on this version" and the overlay fallback on, with no user action, and back when it clears. | Fixture-driven; the real check is the next Claude Desktop release. |
| 10 | **Windows identity outside the window.** Measure whether a profile's taskbar button can carry its own icon or overlay badge without touching the package; ship it or record the gap. | Either a per-profile taskbar identity on Windows, or a paragraph in the findings saying why not, with the measurement. | The Windows PC, two profiles. |

Stories 1 and 2 have no dependency on Stage 0's answer and could start first. 3 to 6 wait for it. 10 is independent.

## Models

Stage 0 and the architect pass on stories 3 to 6 (a contract someone else reads: the mod API and the look file) on `fable`. Stories 1, 2, 7, 8, 9 on `sonnet`, 3 to 6 on `opus`.

## Risks, plainly

- **The premise is documented, not seen.** Covered by Stage 0 being a gate.
- **Managed settings.** An organisation can restrict which mods load. This user's accounts are in an organisation with policy set. Stage 0 runs under that policy, on purpose.
- **Silent non-paint.** A palette that fails contrast paints nothing and reports nothing to the mod's caller. The mod's own check and the state file are the mitigation, and they are why the derivation is pinned by tests against the generator.
- **The generator is Anthropic's file.** Its header says to copy it into a mod's `hooks/` folder and leave it as it is, which is what shipping it in the mod does. It is vendored with its two hashes recorded and refreshed at release.
- **Three app versions on one Mac.** Every decision is per profile, read from that profile's state file, never from `/Applications`.
