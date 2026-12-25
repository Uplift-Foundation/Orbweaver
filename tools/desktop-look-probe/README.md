# desktop-look-probe

The harness behind `docs/claude-desktop-theming-findings.md` (CB-581). It is a Claude Code mod, not part of the app: nothing here is built, shipped or run by a suite.

It hooks `session.start` and `session.attach`, sets a look derived from one account colour (palette, a backdrop scene, a message style and one sound cue, falling back a layer at a time if the engine refuses the set and recording each refusal), draws a row above the prompt, and writes one JSON file per event saying what the session could see: the surfaces attached, what `$.theme.set` answered, the `CLAUDE_*` variables that reached the session, the engine version, and any line that would stop Claude Desktop painting the palette. The first time the app asks it to draw the backdrop or the row above the prompt it writes a `render.<component>.json` too, so a run says which of them a surface actually asked for.

## Setup

The palette is made by Anthropic's `make-colors.js`, which ships inside Claude Code's `plugin-authoring` skill and is deliberately not committed here. Copy it in from the build you are testing, since an old copy falls behind the design system:

```bash
# Loading the plugin-authoring skill in any Claude Code session prints the folder it was unpacked to.
cp <skill folder>/make-colors.js <skill folder>/make-colors.d.ts tools/desktop-look-probe/hooks/
claude plugin validate tools/desktop-look-probe
```

## Knobs

| Variable | Meaning |
| --- | --- |
| `CB_LOOK_PROBE_OUT` | Directory the JSON files go to. Default `/tmp/desktop-look-probe`. It must exist. |
| `CB_LOOK_PROBE_ACCENT` | The account colour, six-digit hex. Default `#875FD7`. |
| `CB_LOOK_PROBE_PROFILE` | A free label, echoed back, so two runs can be told apart. |

## Runs

Terminal control. A terminal draws no look, so this proves only that the mod loads and what the engine answers:

```bash
CB_LOOK_PROBE_OUT=/tmp/desktop-look-probe CB_LOOK_PROBE_PROFILE=cli \
  claude -p "Reply with the single word ok." --model haiku --plugin-dir tools/desktop-look-probe
```

A scratch Claude Desktop profile, from an unmodified copy of the app. `env -i` matters: `open` passes its own environment to the app, and an agent shell's `CLAUDE_CODE_*` variables would go with it.

```bash
cp -c -R "<a current Claude.app>" "$SCRATCH/bundles/A/Claude.app"
env -i HOME="$HOME" USER="$USER" PATH=/usr/bin:/bin TMPDIR="$TMPDIR" \
  open -g -n -a "$SCRATCH/bundles/A/Claude.app" \
  --env CLAUDE_USER_DATA_DIR="$SCRATCH/profiles/Claude-A" \
  --env CLAUDE_CODE_PLUGIN_DIRS="$PWD/tools/desktop-look-probe" \
  --env CB_LOOK_PROBE_OUT=/tmp/desktop-look-probe --env CB_LOOK_PROBE_PROFILE=A \
  --args --user-data-dir="$SCRATCH/profiles/Claude-A"
```

The profile has to be signed in by the account's owner before it can start a session. After that, `open -a "$SCRATCH/bundles/A/Claude.app" "claude://code/new?q=hi&folder=$SCRATCH/work"` opens a draft in the Code tab.

The negative control is the same profile relaunched without `CLAUDE_CODE_PLUGIN_DIRS`: no file is written and no look is drawn.

Never point this at a real profile, and stop a scratch instance by pid after checking its command line carries the scratch `--user-data-dir`.
