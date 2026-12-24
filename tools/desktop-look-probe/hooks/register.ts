import type { Register, ThemeSetArgs } from 'claude-code'

import { makeColors } from './make-colors.js'

const OUT_FALLBACK = '/tmp/desktop-look-probe'
const DEFAULT_ACCENT = '#875FD7'

async function attempt<T>(run: () => Promise<T>): Promise<T | { error: string }> {
  try {
    return await run()
  } catch (error) {
    return { error: String(error) }
  }
}

function hueOf(hex: string): number {
  const n = parseInt(hex.slice(1), 16)
  const r = (n >> 16) / 255
  const g = ((n >> 8) & 255) / 255
  const b = (n & 255) / 255
  const max = Math.max(r, g, b)
  const min = Math.min(r, g, b)

  if (max === min) {
    return 0
  }
  const d = max - min
  const h = max === r ? (g - b) / d + (g < b ? 6 : 0) : max === g ? (b - r) / d + 2 : (r - g) / d + 4

  return h * 60
}

function hsl(h: number, s: number, l: number): string {
  const sat = s / 100
  const lit = l / 100
  const a = sat * Math.min(lit, 1 - lit)
  const f = (n: number) => {
    const k = (n + h / 30) % 12

    return lit - a * Math.max(-1, Math.min(k - 3, Math.min(9 - k, 1)))
  }

  return '#' + [f(0), f(8), f(4)].map(x => Math.round(x * 255).toString(16).padStart(2, '0')).join('')
}

// One account colour in, a whole two-mode palette out: every surface and text
// anchor carries the account's hue, so no anchor is left for makeColors to guess.
function lookFor(accent: string): { look: ThemeSetArgs; problems: readonly string[] } {
  const h = hueOf(accent)
  const look: ThemeSetArgs = { backdrop: { color: 'surface-0' } }

  try {
    const made = makeColors({
      label: 'Desktop look probe',
      roles: { accent },
      light: {
        gray: {
          anchors: {
            'surface-0': hsl(h, 22, 94),
            'surface-1': hsl(h, 22, 96),
            'surface-2': hsl(h, 22, 98),
            'text-primary': hsl(h, 16, 11),
            'text-secondary': hsl(h, 16, 25),
            'text-muted': hsl(h, 16, 28),
          },
        },
      },
      dark: {
        gray: {
          anchors: {
            'surface-0': hsl(h, 14, 8),
            'surface-1': hsl(h, 14, 11),
            'surface-2': hsl(h, 14, 13),
            'surface-3': hsl(h, 14, 14),
            'text-primary': hsl(h, 16, 93),
            'text-secondary': hsl(h, 16, 80),
            'text-muted': hsl(h, 16, 72),
          },
        },
      },
    })

    look.colors = made.theme

    return { look, problems: made.problems }
  } catch (error) {
    return { look, problems: [`makeColors threw: ${String(error)}`] }
  }
}

async function record($: any, event: string, e: unknown): Promise<void> {
  const out = (await attempt(() => $.env.get('CB_LOOK_PROBE_OUT'))) as string | undefined | { error: string }
  const dir = typeof out === 'string' && out !== '' ? out : OUT_FALLBACK
  const accent = await attempt(() => $.env.get('CB_LOOK_PROBE_ACCENT'))
  const hue = typeof accent === 'string' && /^#[0-9a-f]{6}$/i.test(accent) ? accent : DEFAULT_ACCENT
  const { look, problems } = lookFor(hue)
  const identity = (await attempt(() => $.session.identity())) as Record<string, unknown>
  const row = {
    event,
    at: new Date().toISOString(),
    input: e,
    plugin: { name: $.plugin.name, root: $.plugin.root },
    env: {
      CLAUDE_USER_DATA_DIR: await attempt(() => $.env.get('CLAUDE_USER_DATA_DIR')),
      CLAUDE_CONFIG_DIR: await attempt(() => $.env.get('CLAUDE_CONFIG_DIR')),
      CLAUDE_CODE_ENTRYPOINT: await attempt(() => $.env.get('CLAUDE_CODE_ENTRYPOINT')),
      CLAUDE_CODE_PLUGIN_DIRS: await attempt(() => $.env.get('CLAUDE_CODE_PLUGIN_DIRS')),
      CLAUDE_CODE_HOST_SESSION_ID: await attempt(() => $.env.get('CLAUDE_CODE_HOST_SESSION_ID')),
      CLAUDE_CODE_DESKTOP_APP_VERSION: await attempt(() => $.env.get('CLAUDE_CODE_DESKTOP_APP_VERSION')),
      CB_LOOK_PROBE_PROFILE: await attempt(() => $.env.get('CB_LOOK_PROBE_PROFILE')),
      CB_LOOK_PROBE_ACCENT: accent,
    },
    identityKeys: Object.keys(identity ?? {}),
    identityKind: identity?.kind,
    identityDeny: identity?.deny,
    surfaces: await attempt(() => $.session.surfaces()),
    cwd: await attempt(() => $.session.cwd()),
    version: await attempt(() => $.session.version()),
    accentUsed: hue,
    wontPaint: problems.filter(line => line.startsWith("Desktop won't paint")),
    otherProblems: problems.length,
    themeSet: await attempt(() => $.theme.set(look)),
  }
  const name = `${dir}/${Date.now()}-${event}.json`

  await attempt(() => $.fs.write(name, JSON.stringify(row, null, 1)))
}

export const register: Register = on => {
  on('session.start', async ($, e, next) => {
    await record($, 'session.start', e)

    return next(e)
  })
  on('session.attach', async ($, e, next) => {
    await record($, 'session.attach', e)

    return next(e)
  })
}
