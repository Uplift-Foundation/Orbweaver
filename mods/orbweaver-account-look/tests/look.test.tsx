import type { On, RenderSurface } from 'claude-code'
import { expect, mock, test } from 'claude-code/testing'

import { PALETTE_ID, checkLook, emptyPaletteFor, isProfileId, isWindowsPath, profileFromLookPath, statePathFor } from '../hooks/register.tsx'
import { NEUTRAL_ACCENT, sceneFor } from '../hooks/scene.ts'
import { makeColors } from '../hooks/make-colors.js'
import { soundFor } from '../hooks/sound.ts'
import { styleFor } from '../hooks/style.ts'
import { dataDirectoryFor, joinPath, parseIndex } from '../hooks/resolve.ts'

// Each test builds the world beneath the mod by hand: the variable, the files
// on disk, and what the engine answers for a theme, the surfaces and the
// version. Nothing beneath a plugin's hooks exists under `claude plugin test`
// unless a test's own hook stands for it.

const LOOK_PATH = '/data/desktop-look/Claude-Profile-2.json'
const STATE_PATH = '/data/desktop-look/state/Claude-Profile-2.json'
const LOGO_PATH = '/data/logos/acme.png'
const LOGO_BASE64 = 'iVBORw0KGgo='

// The measured-safe derivation from the contract, for accent #2E7D32.
const GOOD_LOOK = {
  version: 1,
  profile: 'Claude-Profile-2',
  name: 'Acme Work',
  initials: 'AW',
  logo: null,
  accent: '#2E7D32',
  neutral: false,
  anchors: {
    light: {
      'surface-0': '#ecf3ed',
      'surface-1': '#f3f7f3',
      'surface-2': '#f9fbf9',
      'text-primary': '#182118',
      'text-secondary': '#364a37',
      'text-muted': '#3c533d',
    },
    dark: {
      'surface-0': '#121712',
      'surface-1': '#182019',
      'surface-2': '#1d261d',
      'surface-3': '#1f291f',
      'text-primary': '#eaf0eb',
      'text-secondary': '#c4d4c5',
      'text-muted': '#acc3ad',
    },
  },
  layers: { palette: true, badge: true, backdrop: true, style: true, sound: false },
}

type World = {
  env?: Record<string, string>
  files?: Record<string, string>
  bytes?: Record<string, string>
  surfaces?: readonly RenderSurface[]
  // Theme attributes the engine refuses: a set holding any of them throws.
  refuse?: readonly string[]
  // Renames the engine refuses: every one (true), or only the first N.
  failRename?: boolean | number
  // Writes to the state file itself (the in-place last resort) are refused.
  failInPlace?: boolean
  // Answers `$.clock.sleep` at once and records the waits (a test that uses
  // mock.clock leaves this off, the two would register the same handler).
  recordSleeps?: boolean
  // Files that exist for fs.list and fs.exists (CB-597's lookup); a test may add
  // to it later, to stand for a record that appears after a while.
  records?: Set<string>
  // What `$.theme.clear` does: take the theme down (default), throw, or resolve
  // as if the theme were still drawn.
  clear?: 'ok' | 'refuse' | 'still-drawn'
  // Lets fs.read see what the mod itself wrote, so a second session in one test
  // finds the first one's state file.
  readBack?: boolean
}

type Seen = {
  writes: { path: string; text: string }[]
  renames: { from: string; to: string }[]
  removes: string[]
  themes: unknown[]
  disk: Record<string, string>
  lists: number
  clears: number
  renameAttempts: number
  sleeps: number[]
}

function world(on: On, w: World): Seen {
  const seen: Seen = { writes: [], renames: [], removes: [], themes: [], disk: {}, lists: 0, clears: 0, renameAttempts: 0, sleeps: [] }

  mock.env(on, w.env ?? {})
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  // The roster a real engine keeps: what the world starts with, plus every
  // surface that attaches. Left unsaid, the session is one Desktop is attached
  // to, since a look is applied nowhere else (CB-597).
  const roster = new Set<RenderSurface>(w.surfaces ?? ['desktop'])

  on('session.attach', (_, e) => {
    roster.add(e.surface)
    return { clientId: e.clientId }
  })
  on('session.surfaces', () => ({ value: [...roster] }))
  on('session.version', () => ({ value: { version: '2.1.358', base: '2.1.358' } }))
  on('fs.read', (_, e) => {
    if (e.as === 'bytes') {
      const b64 = w.bytes?.[e.path]

      if (b64 === undefined) {
        throw new Error(`ENOENT: ${e.path}`)
      }

      return { value: { base64: b64 } }
    }
    const text = (w.readBack === true ? seen.disk[e.path] : undefined) ?? w.files?.[e.path]

    if (text === undefined) {
      throw new Error(`ENOENT: ${e.path}`)
    }

    return { value: text }
  })
  if (w.recordSleeps === true) {
    on('clock.sleep', (_, e) => {
      seen.sleeps.push(e.ms)

      return { value: undefined }
    })
  }
  on('fs.write', (_, e) => {
    if (w.failInPlace === true && e.path === STATE_PATH) {
      throw new Error('EBUSY')
    }
    seen.writes.push({ path: e.path, text: e.text })
    seen.disk[e.path] = e.text

    return { value: undefined }
  })
  on('fs.rename', (_, e) => {
    seen.renameAttempts += 1
    if (w.failRename === true || (typeof w.failRename === 'number' && seen.renameAttempts <= w.failRename)) {
      throw new Error('EXDEV')
    }
    seen.renames.push({ from: e.from, to: e.to })
    const text = seen.disk[e.from]

    if (text !== undefined) {
      seen.disk[e.to] = text
      delete seen.disk[e.from]
    }

    return { value: undefined }
  })
  on('fs.list', (_, e) => {
    seen.lists += 1
    const prefix = `${e.path}/`
    const names = new Map<string, 'file' | 'dir'>()

    for (const path of w.records ?? []) {
      if (path.startsWith(prefix)) {
        const rest = path.slice(prefix.length)
        const cut = rest.indexOf('/')

        names.set(cut < 0 ? rest : rest.slice(0, cut), cut < 0 ? 'file' : 'dir')
      }
    }
    if (names.size === 0) {
      throw new Error(`ENOENT: ${e.path}`)
    }

    return { value: [...names].map(([name, kind]) => ({ name, kind, size: 0, mtimeMs: 0, isLink: false })) }
  })
  on('fs.exists', (_, e) => ({ value: (w.records ?? new Set()).has(e.path) }))
  on('fs.remove', (_, e) => {
    seen.removes.push(e.path)

    return { value: undefined }
  })
  on('theme.clear', () => {
    seen.clears += 1
    if (w.clear === 'refuse') {
      throw new Error('this build will not clear a theme')
    }

    return {
      value:
        w.clear === 'still-drawn'
          ? { isDrawn: true, requestId: 'theme' }
          : { isDrawn: false, reason: 'the theme was cleared' },
    }
  })
  on('theme.set', (_, e) => {
    const refused = (w.refuse ?? []).find(key => key in e)

    if (refused !== undefined) {
      throw new Error(`this build does not take ${refused}`)
    }
    seen.themes.push(e)
    const isDrawn = roster.has('desktop')

    return {
      value: isDrawn
        ? { isDrawn: true, requestId: 'theme' }
        : { isDrawn: false, requestId: 'theme', reason: 'no attached desktop or mobile client draws themes yet' },
    }
  })

  return seen
}

// Whether any theme the engine took carried a palette.
function colorsSent(seen: Seen): boolean {
  return seen.themes.some(theme => 'colors' in (theme as object))
}

function stateOf(seen: Seen): Record<string, unknown> {
  const text = seen.disk[STATE_PATH]

  expect(text).toBeDefined()

  return JSON.parse(text as string) as Record<string, unknown>
}

const START = { cwd: '/work', surface: 'desktop', isInteractive: true } as const

const ABOVE = {
  plugin: 'orbweaver-account-look',
  component: 'AbovePrompt',
  requestId: 'orbweaver-account-look',
  props: {
    hasSurvey: false,
    isCollapsed: false,
    isWorking: false,
    maxRows: 4,
    bodyColumns: 60,
    scroll: { offset: 0, bodyRows: 4 },
    view: {},
  },
} as const

function withLook(overrides: Record<string, unknown>): string {
  return JSON.stringify({ ...GOOD_LOOK, ...overrides })
}

test('with no variable the mod sets nothing and writes nothing', async ($, on) => {
  const seen = world(on, { surfaces: ['desktop'] })

  await $.session.start(START)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })

  expect(seen.themes).toHaveLength(0)
  expect(seen.writes).toHaveLength(0)
  expect(seen.renames).toHaveLength(0)
})

test('an empty variable is the same as none', async ($, on) => {
  const seen = world(on, { env: { ORBWEAVER_DESKTOP_LOOK: '' } })

  await $.session.start(START)

  expect(seen.themes).toHaveLength(0)
  expect(seen.writes).toHaveLength(0)
})

test('a look file that is missing sets nothing and writes nothing', async ($, on) => {
  const seen = world(on, { env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH }, surfaces: ['desktop'] })

  await $.session.start(START)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })

  expect(seen.themes).toHaveLength(0)
  expect(seen.writes).toHaveLength(0)
})

// A look file that is there but is not a look sets nothing, and says so in a
// state file named by the look file's own name, every layer unreadable and the
// reason, so Orbweaver does not read "waiting for a session" for ever (CB-597,
// the PC proof's silent BOM run).
const BAD_FILES: readonly [string, string, string][] = [
  ['not JSON', 'not json at all', 'the look file is not readable JSON'],
  ['null', 'null', 'the look file is not a JSON object'],
  ['an array', '[1, 2]', 'the look file is not a JSON object'],
  ['version 2', withLook({ version: 2 }), 'the look file is not look contract version 1'],
  ['an empty profile', withLook({ profile: '' }), 'the look file names no usable profile id'],
  ['a profile that is not a string', withLook({ profile: 7 }), 'the look file names no usable profile id'],
]

for (const [label, text, reason] of BAD_FILES) {
  test(`a look file that is ${label} sets nothing and reports every layer unreadable with the reason`, async ($, on) => {
    const seen = world(on, {
      env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH, CLAUDE_CODE_DESKTOP_APP_VERSION: '20.3155.1' },
      files: { [LOOK_PATH]: text },
      surfaces: ['desktop'],
    })

    await $.session.start(START)

    expect(seen.themes).toHaveLength(0)
    expect(seen.writes).toHaveLength(1)
    const state = stateOf(seen)

    expect(state.profile).toBe('Claude-Profile-2')
    expect(state.layers).toEqual({ palette: 'unreadable', badge: 'unreadable', backdrop: 'unreadable', style: 'unreadable', sound: 'unreadable' })
    expect(state.problems).toEqual([`look file unusable: ${reason}`])
    expect(state.drawn).toBe(true)
    expect(state.appVersion).toBe('20.3155.1')
  })
}

test('an unusable look file reports nothing where Desktop is not attached', async ($, on) => {
  const seen = world(on, { env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH }, files: { [LOOK_PATH]: 'nope' }, surfaces: ['terminal'] })

  await $.session.start(START)

  expect(seen.writes).toHaveLength(0)
})

test('a look file whose name is not a profile id reports nothing, having nowhere to report it', async ($, on) => {
  const seen = world(on, { env: { ORBWEAVER_DESKTOP_LOOK: '/data/desktop-look/look.txt' }, files: { '/data/desktop-look/look.txt': 'nope' } })

  await $.session.start(START)

  expect(seen.writes).toHaveLength(0)
})

// A leading byte order mark: Windows PowerShell 5.1's Set-Content -Encoding
// UTF8 writes one, and the mod went silent on it in the PC proof.
test('a look file with a byte order mark is read as the look it is', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: '\uFEFF' + JSON.stringify(GOOD_LOOK) },
  })

  await $.session.start(START)

  expect(seen.themes).toHaveLength(1)
  expect((stateOf(seen).layers as Record<string, string>).palette).toBe('set')
})

// CB-593's writer emits every switch, palette off included: the file is still
// a look, the layers that are on still apply, and palette reads off.
test('a look with the palette off still applies the layers that are on and reports palette off', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: false, badge: true, backdrop: true, style: true, sound: false } }) },
  })

  await $.session.start(START)

  const layers = stateOf(seen).layers as Record<string, string>

  expect(layers.palette).toBe('off')
  expect(layers.backdrop).toBe('set')
  expect(layers.style).toBe('set')
  expect(seen.themes).toHaveLength(1)
  expect(seen.themes[0]).not.toHaveProperty('colors')
})

test('a good look sets the palette and writes the state file atomically, in the contract shape', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH, CLAUDE_CODE_DESKTOP_APP_VERSION: '20.3155.1' },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    surfaces: ['desktop'],
  })

  await $.session.start(START)

  expect(seen.themes).toHaveLength(1)
  const theme = seen.themes[0] as Record<string, unknown>

  expect(Object.keys(theme)).toEqual(['colors', 'backdrop', 'style'])
  expect(theme.backdrop).toEqual({ scene: 'orbweaver-account' })
  expect(theme.colors).toBeDefined()

  // Written under a temporary name beside the target, then moved over it.
  expect(seen.writes).toHaveLength(1)
  expect(seen.writes[0]?.path.startsWith(`${STATE_PATH}.`)).toBe(true)
  expect(seen.writes[0]?.path.endsWith('.tmp')).toBe(true)
  expect(seen.renames).toEqual([{ from: seen.writes[0]?.path as string, to: STATE_PATH }])

  const state = stateOf(seen)

  expect(Object.keys(state)).toEqual([
    'version',
    'profile',
    'at',
    'appVersion',
    'engineVersion',
    'surfaces',
    'drawn',
    'layers',
    'problems',
  ])
  expect(state.version).toBe(1)
  expect(state.profile).toBe('Claude-Profile-2')
  expect(String(state.at)).toMatch(/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z$/)
  expect(state.appVersion).toBe('20.3155.1')
  expect(state.engineVersion).toBe('2.1.358')
  expect(state.surfaces).toEqual(['desktop'])
  expect(state.drawn).toBe(true)
  expect(state.layers).toEqual({ palette: 'set', badge: 'not-asked', backdrop: 'set', style: 'set', sound: 'off' })
  expect(Object.keys(state.layers as object)).toEqual(['palette', 'badge', 'backdrop', 'style', 'sound'])
  expect(state.problems).toEqual([])
})

test('a session the desktop app did not start reports a null app version', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
  })

  await $.session.start(START)

  const state = stateOf(seen)

  expect(state.appVersion).toBeNull()
  expect((state.layers as Record<string, string>).palette).toBe('set')
})

// CB-597: a named look is applied only where Desktop or the phone is attached.
// A `claude` run inside a Desktop Orbweaver launched inherits
// ORBWEAVER_DESKTOP_LOOK; with nothing attached (a -p run) or only its own
// terminal, it sets nothing and writes no state file at all.
for (const [label, surfaces] of [
  ['no surface (a -p run)', []],
  ['only a terminal', ['terminal']],
] as const) {
  test(`a named look with ${label} sets nothing and writes nothing`, async ($, on) => {
    const clock = mock.clock(on)
    const seen = world(on, {
      env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH, CLAUDE_CODE_DESKTOP_APP_VERSION: '20.3155.1' },
      files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
      surfaces,
    })

    await $.session.start(START)
    await $.session.attach({ surface: 'terminal', clientId: 'tty' })
    await clock.advance(30_000)
    expect(seen.themes).toHaveLength(0)
    expect(seen.writes).toHaveLength(0)
  })
}

test('a named look waits at session.start for Desktop, and the attach that brings it applies it, drawn', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH, CLAUDE_CODE_DESKTOP_APP_VERSION: '20.3155.1' },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    surfaces: [],
  })

  await $.session.start(START)
  expect(seen.themes).toHaveLength(0)
  expect(seen.writes).toHaveLength(0)

  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  expect(seen.writes).toHaveLength(1)
  const state = stateOf(seen)

  // The palette arrives in that one write. Its `drawn` is the engine's own
  // answer at the attach, which this stub cannot give (its roster grows only
  // when the event passes on); on a real Desktop CB-594's live proof read
  // drawn: true from exactly this attach-time write.
  expect((state.layers as Record<string, string>).palette).toBe('set')
  await clock.advance(10_000)
  expect(stateOf(seen).problems).toEqual([NOT_ASKED])
})

test('the state path sits in state/ beside the look file, in the look path\'s own separator', () => {
  expect(statePathFor('/data/desktop-look/Claude.json', 'Claude')).toBe('/data/desktop-look/state/Claude.json')
  expect(statePathFor('C:\\Users\\u\\Orbweaver\\desktop-look\\Claude.json', 'Claude')).toBe(
    'C:\\Users\\u\\Orbweaver\\desktop-look\\state\\Claude.json',
  )
  expect(statePathFor('Claude.json', 'Claude')).toBe('./state/Claude.json')
})

test('a palette Desktop will not paint is withheld and reported won\'t-paint with the line', async ($, on) => {
  // Text the same colour as the page: under every contrast floor.
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: {
      [LOOK_PATH]: withLook({
        anchors: {
          light: { 'surface-0': '#f0f0f0', 'text-primary': '#eeeeee', 'text-muted': '#efefef' },
          dark: { 'surface-0': '#101010', 'text-primary': '#121212', 'text-muted': '#111111' },
        },
      }),
    },
    surfaces: ['desktop'],
  })

  await $.session.start(START)

  expect(colorsSent(seen)).toBe(false)
  const state = stateOf(seen)

  expect((state.layers as Record<string, string>).palette).toBe('wont-paint')
  const problems = state.problems as string[]

  expect(problems.length).toBeGreaterThan(0)
  for (const line of problems) {
    expect(line.startsWith("Desktop won't paint this theme")).toBe(true)
  }
  // No theme was taken, so drawn falls back to whether a drawing surface is attached.
  expect(state.drawn).toBe(true)
})

test('a colour the generator cannot use at all counts as won\'t-paint', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ accent: 'green', anchors: {} }) },
  })

  await $.session.start(START)

  expect(colorsSent(seen)).toBe(false)
  const state = stateOf(seen)

  expect((state.layers as Record<string, string>).palette).toBe('wont-paint')
  expect(String((state.problems as string[])[0])).toMatch(/^Desktop won't paint this theme: makeColors refused it: /)
})

test('an engine refusal is caught, reported refused, and never thrown', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    refuse: ['colors'],
  })

  await expect($.session.start(START)).resolves.toEqual({ cwd: '/work' })

  const state = stateOf(seen)

  // A hook that throws is skipped under the kit, so the call reaches the
  // bottom and rejects there: a rejection from $.theme.set either way.
  expect((state.layers as Record<string, string>).palette).toBe('refused')
  expect((state.layers as Record<string, string>).backdrop).toBe('set')
  expect(state.problems).toHaveLength(1)
  expect(String((state.problems as string[])[0])).toMatch(/^palette refused: /)
  // The look that stands is everything but the palette.
  expect(Object.keys(seen.themes.at(-1) as object)).toEqual(['backdrop', 'style'])
})

test('every layer switched off sets no theme and says off', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: false, badge: false, backdrop: false, style: false } }) },
  })

  await $.session.start(START)

  expect(seen.themes).toHaveLength(0)
  expect(stateOf(seen).layers).toEqual({ palette: 'off', badge: 'off', backdrop: 'off', style: 'off', sound: 'off' })
})

test('layers left out take the contract defaults', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: undefined }) },
  })

  await $.session.start(START)

  expect(seen.themes).toHaveLength(1)
  expect((stateOf(seen).layers as Record<string, string>).badge).toBe('not-asked')
})

test('a failed state write removes its temporary file and the session still starts', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    failRename: true,
    recordSleeps: true,
  })

  await expect($.session.start(START)).resolves.toEqual({ cwd: '/work' })
  expect(seen.removes).toHaveLength(1)
  expect(seen.removes[0]?.endsWith('.tmp')).toBe(true)
})

test('a rename refused once is retried after a wait, and the one state lands with no temp file left', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    failRename: 1,
    recordSleeps: true,
  })

  await $.session.start(START)

  expect(seen.renameAttempts).toBe(2)
  expect(seen.sleeps).toEqual([250])
  expect(seen.renames).toHaveLength(1)
  expect(stateOf(seen).profile).toBe('Claude-Profile-2')
  expect(Object.keys(seen.disk).filter(path => path.endsWith('.tmp'))).toEqual([])
})

test('a rename refused every time waits about a second and a half, then writes the state in place and removes the temp', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    failRename: true,
    recordSleeps: true,
  })

  await $.session.start(START)

  expect(seen.renameAttempts).toBe(4)
  expect(seen.sleeps).toEqual([250, 500, 750])
  expect(stateOf(seen).profile).toBe('Claude-Profile-2')
  expect(seen.removes).toHaveLength(1)
  expect(seen.removes[0]?.endsWith('.tmp')).toBe(true)
})

test('a state that cannot be written in place either is given up without a throw, and the temp is removed', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    failRename: true,
    failInPlace: true,
    recordSleeps: true,
  })

  await expect($.session.start(START)).resolves.toEqual({ cwd: '/work' })

  expect(seen.disk[STATE_PATH]).toBeUndefined()
  expect(seen.removes).toHaveLength(1)
})

test('a rename accepted the first time makes one rename and no wait', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    recordSleeps: true,
  })

  await $.session.start(START)

  expect(seen.renameAttempts).toBe(1)
  expect(seen.sleeps).toEqual([])
})

test('the badge draws initials and name in the accent, and the next state says drawn', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    surfaces: ['desktop'],
  })

  await $.session.start(START)

  for (const surface of ['terminal', 'desktop'] as const) {
    const ui = await $.ui.mount({ ...ABOVE, surface })

    expect((await ui.find({ type: 'Text', text: 'AW' }))?.text).toBe('AW')
    expect((await ui.find({ type: 'Text', text: 'Acme Work' }))?.text).toBe('Acme Work')
    await ui.unmount()
  }

  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })

  expect((stateOf(seen).layers as Record<string, string>).badge).toBe('drawn')
})

test('the first badge draw rewrites the state file to say drawn, once, without waiting for an attach', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    surfaces: ['desktop'],
  })

  await $.session.start(START)
  expect((stateOf(seen).layers as Record<string, string>).badge).toBe('not-asked')
  const before = stateOf(seen)

  for (let draw = 0; draw < 2; draw += 1) {
    const ui = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

    await ui.unmount()
  }

  const after = stateOf(seen)

  // One write from session.start and exactly one from the first draw.
  expect(seen.writes).toHaveLength(2)
  expect(after.layers).toEqual({ ...(before.layers as object), badge: 'drawn' })
  expect({ ...after, at: null, layers: null }).toEqual({ ...before, at: null, layers: null })
})

test('a badge draw with the badge layer off writes nothing more', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: true, badge: false } }) },
  })

  await $.session.start(START)
  const ui = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

  await ui.unmount()
  expect(seen.writes).toHaveLength(1)
})

for (const profile of ['../x', 'a/b', 'a\\b', '.', '..', '', 'a\u0000b', 'a\nb']) {
  test(`a profile of ${JSON.stringify(profile)} is no look: nothing set, and the report lands by the file's own name`, async ($, on) => {
    const seen = world(on, {
      env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
      files: { [LOOK_PATH]: withLook({ profile }) },
    })

    await $.session.start(START)

    expect(seen.themes).toHaveLength(0)
    // Never under the hostile id: only under state/<the look file's name>.
    expect(seen.renames.map(r => r.to)).toEqual([STATE_PATH])
    expect(stateOf(seen).problems).toEqual(['look file unusable: the look file names no usable profile id'])
    expect((stateOf(seen).layers as Record<string, string>).palette).toBe('unreadable')
  })
}

// The same rule as Orbweaver's DesktopLookPaths.IsProfileId; IntegrationTests
// runs this function and that one over one table and wants one verdict.
test('a profile id is refused only where it could leave state/ or name a second file', () => {
  for (const id of ['A', 'Claude', 'Claude-My Work', 'Claude-José', 'Claude-日本語', 'Claude-Bob\u2019s', 'Claude-Wait\u2026', 'Claude-A\u00b7B', 'Claude-No\u00a0Break', '  ', 'Claude-👩‍💻']) {
    expect(isProfileId(id, false)).toBe(true)
    expect(isProfileId(id, true)).toBe(id !== '  ')
  }
  for (const id of ['', '.', '..', 'a/b', 'a\\b', '../x', 'a\u0000b', 'a\tb', 'a\u007fb', 'a\u0085b']) {
    expect(isProfileId(id, false)).toBe(false)
    expect(isProfileId(id, true)).toBe(false)
  }
  // Legal in a macOS folder name, impossible in a Windows one.
  for (const id of ['Claude-Q&A?', 'C:x', 'a*b', 'a"b', 'a<b', 'a>b', 'a|b', 'trailing.', 'trailing ']) {
    expect(isProfileId(id, false)).toBe(true)
    expect(isProfileId(id, true)).toBe(false)
  }
  expect(isProfileId(42, false)).toBe(false)
})

test('a look path says which system its ids answer to', () => {
  expect(isWindowsPath('C:\\Users\\u\\desktop-look\\A.json')).toBe(true)
  expect(isWindowsPath('c:/o/A.json')).toBe(true)
  expect(isWindowsPath('\\\\server\\share\\A.json')).toBe(true)
  expect(isWindowsPath('/data/desktop-look/A.json')).toBe(false)
  expect(isWindowsPath('C:x.json')).toBe(false)
})

// On Windows the same rule reaches the look's own profile and the file's name.
// The test engine treats a drive path as relative on a Mac, so these call the
// functions apply uses rather than running a session over a Windows path.
test('on Windows a profile Windows cannot hold is no look and a file name it cannot hold reports nowhere', () => {
  expect(checkLook(withLook({ profile: 'Claude-Q&A?' }), true)).toEqual({ reason: 'the look file names no usable profile id' })
  expect('look' in checkLook(withLook({ profile: 'Claude-Q&A?' }), false)).toBe(true)
  expect(profileFromLookPath('C:\\o\\desktop-look\\Claude-Q&A?.json')).toBeNull()
  expect(profileFromLookPath('/o/desktop-look/Claude-Q&A?.json')).toBe('Claude-Q&A?')
  expect(profileFromLookPath('C:\\o\\desktop-look\\Claude-Profile-2.json')).toBe('Claude-Profile-2')
})

test('on macOS a profile with a character only Windows refuses is a look', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ profile: 'Claude-Q&A?' }) },
  })

  await $.session.start(START)

  expect(seen.themes.length).toBeGreaterThan(0)
  expect(seen.renames.at(-1)?.to).toBe('/data/desktop-look/state/Claude-Q&A?.json')
})

test('a plain profile name beside those is a look, and its state lands under state/', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ profile: 'Claude-Work' }) },
  })

  await $.session.start(START)

  expect(seen.renames.at(-1)?.to).toBe(LOOK_PATH.replace(/[^/]+$/, 'state/Claude-Work.json'))
})

test('with no initials the badge falls back to the name\'s first letter', async ($, on) => {
  world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ initials: '', name: 'zed' }) },
  })
  await $.session.start(START)
  const ui = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

  expect((await ui.find({ type: 'Text', text: 'Z' }))?.text).toBe('Z')
  await ui.unmount()
})

test('with neither initials nor name the badge shows a question mark and the profile id', async ($, on) => {
  world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ initials: 7, name: '' }) },
  })
  await $.session.start(START)
  const ui = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

  expect((await ui.find({ type: 'Text', text: '?' }))?.text).toBe('?')
  expect((await ui.find({ type: 'Text', text: 'Claude-Profile-2' }))?.text).toBe('Claude-Profile-2')
  await ui.unmount()
})

test('the badge draws the logo on desktop and the initials where a surface cannot draw it', async ($, on) => {
  world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ logo: LOGO_PATH }) },
    bytes: { [LOGO_PATH]: LOGO_BASE64 },
  })

  await $.session.start(START)

  const desktop = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

  expect(await desktop.find({ type: 'Image' })).toBeDefined()
  expect(await desktop.find({ type: 'Text', text: 'AW' })).toBeUndefined()
  await desktop.unmount()

  const terminal = await $.ui.mount({ ...ABOVE, surface: 'terminal' })

  expect((await terminal.find({ type: 'Text', text: 'AW' }))?.text).toBe('AW')
  await terminal.unmount()
})

test('a logo that cannot be read draws the initials', async ($, on) => {
  world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ logo: LOGO_PATH }) },
  })

  await $.session.start(START)
  const ui = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

  expect((await ui.find({ type: 'Text', text: 'AW' }))?.text).toBe('AW')
  await ui.unmount()
})

function engineRow(on: On): void {
  on('ui.render', ($, e) => {
    const { Text } = $.ui.resolve(e)

    return <Text>engine</Text>
  })
}

test('with the badge off the row is left to the engine', async ($, on) => {
  engineRow(on)
  world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: true, badge: false } }) },
  })
  await $.session.start(START)
  const ui = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

  expect((await ui.find({ type: 'Text', text: /engine/ }))?.text).toBe('engine')
  expect(await ui.find({ type: 'Text', text: 'AW' })).toBeUndefined()
  await ui.unmount()
})

test('with no look at all the row is left to the engine', async ($, on) => {
  engineRow(on)
  world(on, {})
  await $.session.start(START)
  const ui = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

  expect((await ui.find({ type: 'Text', text: /engine/ }))?.text).toBe('engine')
  await ui.unmount()
})

test('an accent that is not six-digit hex draws the badge in the default colour', async ($, on) => {
  world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ accent: 'green', layers: { palette: false, badge: true } }) },
  })
  await $.session.start(START)
  const ui = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

  expect((await ui.find({ type: 'Text', text: 'AW' }))?.text).toBe('AW')
  await ui.unmount()
})

test('anchors that are not an object reach the generator as none, and its verdict is reported', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ anchors: { light: ['#ffffff'], dark: 'dark' } }) },
  })

  await $.session.start(START)

  expect(colorsSent(seen)).toBe(false)
  expect((stateOf(seen).layers as Record<string, string>).palette).toBe('wont-paint')
})

test('a logo over the engine\'s picture limit draws the initials instead', async ($, on) => {
  world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ logo: LOGO_PATH }) },
    bytes: { [LOGO_PATH]: 'A'.repeat(2_796_204) },
  })

  await $.session.start(START)
  const ui = await $.ui.mount({ ...ABOVE, surface: 'desktop' })

  expect(await ui.find({ type: 'Image' })).toBeUndefined()
  expect((await ui.find({ type: 'Text', text: 'AW' }))?.text).toBe('AW')
  await ui.unmount()
})

// ---- CB-595: the backdrop layer ----

const BACKDROP = {
  plugin: 'orbweaver-account-look',
  component: 'Backdrop',
  requestId: 'backdrop',
  props: { scene: 'orbweaver-account', plugin: 'orbweaver-account-look', glass: { blur: 16, opacity: 0.6 } },
} as const

const NOT_ASKED = 'backdrop accepted, but Desktop had not asked to draw it 10 s after session.attach'

test('the backdrop alone refused leaves the palette standing and names the backdrop', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    refuse: ['backdrop'],
  })

  await $.session.start(START)

  const state = stateOf(seen)

  expect((state.layers as Record<string, string>).palette).toBe('set')
  expect((state.layers as Record<string, string>).backdrop).toBe('refused')
  expect(state.problems).toHaveLength(1)
  expect(String((state.problems as string[])[0])).toMatch(/^backdrop refused: /)
  expect(Object.keys(seen.themes.at(-1) as object)).toEqual(['colors', 'style'])
})

test('two layers refused are both named, and the third stands alone', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    refuse: ['colors', 'backdrop'],
    surfaces: ['desktop'],
  })

  await $.session.start(START)

  const state = stateOf(seen)

  expect(Object.keys(seen.themes.at(-1) as object)).toEqual(['style'])
  expect((state.layers as Record<string, string>).palette).toBe('refused')
  expect((state.layers as Record<string, string>).backdrop).toBe('refused')
  expect((state.layers as Record<string, string>).style).toBe('set')
  expect((state.problems as string[]).map(line => line.split(':')[0])).toEqual(['palette refused', 'backdrop refused'])
  expect(state.drawn).toBe(true)
})

test('the backdrop switched off is left out of the set and says off', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: true, badge: true, backdrop: false } }) },
  })

  await $.session.start(START)

  expect(seen.themes).toHaveLength(1)
  expect(Object.keys(seen.themes[0] as object)).toEqual(['colors', 'style'])
  expect((stateOf(seen).layers as Record<string, string>).backdrop).toBe('off')
})

test('the Backdrop hook draws the scene on desktop and mobile, and leaves the terminal to the engine', async ($, on) => {
  engineRow(on)
  world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
  })
  await $.session.start(START)

  for (const surface of ['desktop', 'mobile'] as const) {
    const ui = await $.ui.mount({ ...BACKDROP, surface })
    const svg = await ui.find({ type: 'Svg' })

    expect(svg).toBeDefined()
    await ui.unmount()
  }

  const terminal = await $.ui.mount({ ...BACKDROP, surface: 'terminal' })

  expect((await terminal.find({ type: 'Text', text: /engine/ }))?.text).toBe('engine')
  await terminal.unmount()
})

test('another scene name, or no backdrop set, is left to the engine', async ($, on) => {
  engineRow(on)
  world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: true, badge: true, backdrop: false } }) },
  })
  await $.session.start(START)

  let ui = await $.ui.mount({ ...BACKDROP, surface: 'desktop' })

  expect(await ui.find({ type: 'Svg' })).toBeUndefined()
  await ui.unmount()

  ui = await $.ui.mount({ ...BACKDROP, props: { scene: 'someone-else', plugin: 'other', glass: false }, surface: 'desktop' })
  expect(await ui.find({ type: 'Svg' })).toBeUndefined()
  await ui.unmount()
})

test('a scene not asked for 10 s after attach gets the line, and the first draw takes it out', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    surfaces: ['desktop'],
  })

  await $.session.start(START)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  // Nothing at the attach itself: Desktop asks for the scene just after it.
  expect(stateOf(seen).problems).toEqual([])

  await clock.advance(9_999)
  expect(stateOf(seen).problems).toEqual([])
  await clock.advance(1)
  expect(stateOf(seen).problems).toEqual([NOT_ASKED])
  expect((stateOf(seen).layers as Record<string, string>).backdrop).toBe('set')

  const ui = await $.ui.mount({ ...BACKDROP, surface: 'desktop' })

  await ui.unmount()
  expect(stateOf(seen).problems).toEqual([])
})

test('a scene drawn before the 10 s are up never gets the line', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    surfaces: ['desktop'],
  })

  await $.session.start(START)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  const ui = await $.ui.mount({ ...BACKDROP, surface: 'desktop' })

  await ui.unmount()
  const writes = seen.writes.length

  await clock.advance(20_000)
  expect(stateOf(seen).problems).toEqual([])
  // The first draw rewrote the file once; the timer wrote nothing after it.
  expect(seen.writes.length).toBe(writes)
})

test('a second attach replaces the timer, so the line is written once', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    surfaces: ['desktop'],
  })

  await $.session.start(START)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  await clock.advance(5_000)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-2' })
  await clock.advance(5_000)
  expect(stateOf(seen).problems).toEqual([])
  await clock.advance(5_000)
  expect(stateOf(seen).problems).toEqual([NOT_ASKED])
  await clock.advance(30_000)
  expect(stateOf(seen).problems).toEqual([NOT_ASKED])
})

test('with the backdrop off no timer is set and the draw writes nothing more', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: true, badge: false, backdrop: false } }) },
  })

  await $.session.start(START)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  const writes = seen.writes.length

  await clock.advance(20_000)
  expect(seen.writes.length).toBe(writes)
  expect(stateOf(seen).problems).toEqual([])
})

// ---- the scene builder, pure ----

// The nine colours a profile can have today (ClaudeDesktopColors' eight and the
// default slate), plus one arbitrary pick.
const PROFILE_COLOURS = ['#2E7D32', '#1565C0', '#AD1457', '#00838F', '#EF6C00', '#6A1B9A', '#F9A825', '#C62828', '#64748B', '#875FD7']

test('the scene keeps the engine\'s rules for every profile colour', () => {
  for (const accent of PROFILE_COLOURS) {
    const svg = sceneFor(accent, 'AW')

    expect(svg.startsWith('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1600 1000" preserveAspectRatio="xMidYMid slice">')).toBe(true)
    expect(svg.endsWith('</svg>')).toBe(true)
    expect(svg.length).toBeLessThan(5_000)
    expect(svg.includes(accent.toLowerCase())).toBe(true)
    // Pure vector, no comments, no embedded pictures or fonts.
    for (const banned of ['<image', '<!--', 'href', '@font-face', 'url(', 'CDATA', '<pattern', '<mask', '<filter', '<clipPath']) {
      expect(svg.includes(banned)).toBe(false)
    }
    // Every attribute value quoted.
    expect(/\s[a-z-]+=[^"]/i.test(svg)).toBe(false)
    // Every moving disc carries its resting place and opacity in the markup.
    const discs = svg.match(/<circle [^>]*>/g) ?? []

    expect(discs).toHaveLength(3)
    for (const disc of discs) {
      expect(disc).toMatch(/ cx="\d+" cy="\d+" r="\d+" fill="#[0-9a-f]{6}" opacity="0\.\d+"/)
    }
  }
})

test('the scene is the same bytes for the same inputs', () => {
  expect(sceneFor('#2E7D32', 'AW')).toBe(sceneFor('#2e7d32', 'AW'))
})

test('a colour that is not six-digit hex gives the neutral scene', () => {
  expect(sceneFor('green', 'AW')).toBe(sceneFor(NEUTRAL_ACCENT, 'AW'))
  expect(sceneFor('', 'AW').includes(NEUTRAL_ACCENT.toLowerCase())).toBe(true)
})

test('the monogram is the initials verbatim, escaped, and absent when empty or too long', () => {
  expect(sceneFor('#2E7D32', 'Q')).toContain('>Q</text>')
  expect(sceneFor('#2E7D32', '👩🏽A')).toContain('>👩🏽A</text>')
  expect(sceneFor('#2E7D32', '<&')).toContain('>&lt;&amp;</text>')
  expect(sceneFor('#2E7D32', `'">`)).toContain('>&apos;&quot;&gt;</text>')
  // Eight UTF-16 units is the most drawn; nine, or none, draws no monogram.
  expect(sceneFor('#2E7D32', 'ABCDEFGH')).toContain('>ABCDEFGH</text>')
  expect(sceneFor('#2E7D32', 'ABCDEFGHI')).not.toContain('<text')
  expect(sceneFor('#2E7D32', '')).not.toContain('<text')
})

// ---- CB-596: the style layer ----

test('the style alone refused leaves the palette and backdrop standing and names the style', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    refuse: ['style'],
  })

  await $.session.start(START)

  const state = stateOf(seen)

  expect(state.layers).toEqual({ palette: 'set', badge: 'not-asked', backdrop: 'set', style: 'refused', sound: 'off' })
  expect(state.problems).toHaveLength(1)
  expect(String((state.problems as string[])[0])).toMatch(/^style refused: /)
  expect(Object.keys(seen.themes.at(-1) as object)).toEqual(['colors', 'backdrop'])
})

test('the style switched off is left out of the set and says off', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: true, badge: true, backdrop: true, style: false } }) },
  })

  await $.session.start(START)

  expect(Object.keys(seen.themes[0] as object)).toEqual(['colors', 'backdrop'])
  expect((stateOf(seen).layers as Record<string, string>).style).toBe('off')
})

test('the style sent is the one style.ts builds for the accent', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
  })

  await $.session.start(START)

  expect((seen.themes[0] as Record<string, unknown>).style).toEqual(styleFor('#2E7D32'))
})

function inRange(value: number | undefined, low: number, high: number): boolean {
  return value === undefined || (value >= low && value <= high)
}

test('every style value is inside the documented ranges, for every profile colour', () => {
  for (const accent of [...PROFILE_COLOURS, 'green']) {
    const style = styleFor(accent)

    for (const rule of [style.Text, style.Heading]) {
      expect(rule).toBeDefined()
      expect(inRange(rule?.fontSize, 11, 28)).toBe(true)
      expect(inRange(rule?.letterSpacing, -1, 4)).toBe(true)
      expect(inRange(rule?.lineHeight, 12, 48)).toBe(true)
      expect((rule?.lineHeight ?? 99) >= (rule?.fontSize ?? 0)).toBe(true)
      // The person's font and the palette's colour decide these.
      expect(rule?.fontFamily).toBeUndefined()
      expect(rule?.color).toBeUndefined()
    }

    const boxes = [style.UserMessage, style.AssistantMessage, style.ToolUse] as Record<string, unknown>[]

    for (const box of boxes) {
      // A solid fill under the words, so a row over the scene keeps its rule.
      expect(typeof box.backgroundColor).toBe('string')
      expect(box.backgroundColor).not.toBe('transparent')
      expect(inRange(box.radius as number | undefined, 0, 64)).toBe(true)
      expect(inRange(box.borderWidth as number | undefined, 0, 8)).toBe(true)
      for (const key of ['padding', 'paddingX', 'paddingY']) {
        expect(inRange(box[key] as number | undefined, 0, 48)).toBe(true)
      }
      expect(box.rotate).toBeUndefined()
    }
  }
})

test('the person\'s bubble is the raw accent with no text colour, so the app picks black or white', () => {
  expect(styleFor('#2E7D32').UserMessage).toEqual({ backgroundColor: '#2E7D32', radius: 14, paddingX: 14, paddingY: 10 })
})

test('an accent that is not a colour gets the palette\'s accent fill and its text', () => {
  const bubble = styleFor('green').UserMessage as Record<string, unknown>

  expect(bubble.backgroundColor).toBe('fill-accent')
  expect(bubble.color).toBe('on-accent')
})

test('the reply and tool rows read palette names', () => {
  const style = styleFor('#2E7D32')

  expect(style.AssistantMessage).toEqual({
    backgroundColor: 'surface-1',
    color: 'text-primary',
    borderColor: 'border-accent',
    borderWidth: 1,
    radius: 12,
    padding: 12,
  })
  expect(style.ToolUse).toEqual({ backgroundColor: 'surface-2', color: 'text-secondary', radius: 8, paddingX: 8, paddingY: 4 })
})

// ---- CB-596: the sound layer ----

test('sound is off by default and nothing of it is sent', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
  })

  await $.session.start(START)

  expect('sound' in (seen.themes[0] as object)).toBe(false)
  expect((stateOf(seen).layers as Record<string, string>).sound).toBe('off')
})

test('sound left out of the layers is off too', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: true } }) },
  })

  await $.session.start(START)

  expect((stateOf(seen).layers as Record<string, string>).sound).toBe('off')
})

test('sound switched on is sent last and reported set', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: true, badge: true, backdrop: true, style: true, sound: true } }) },
  })

  await $.session.start(START)

  const theme = seen.themes[0] as Record<string, unknown>

  expect(Object.keys(theme)).toEqual(['colors', 'backdrop', 'style', 'sound'])
  expect(theme.sound).toEqual(soundFor())
  expect(stateOf(seen).layers).toEqual({ palette: 'set', badge: 'not-asked', backdrop: 'set', style: 'set', sound: 'set' })
})

test('a build that refuses sound keeps the rest of the look and names the sound', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: true, badge: true, backdrop: true, style: true, sound: true } }) },
    refuse: ['sound'],
  })

  await $.session.start(START)

  const state = stateOf(seen)

  expect(state.layers).toEqual({ palette: 'set', badge: 'not-asked', backdrop: 'set', style: 'set', sound: 'refused' })
  expect(String((state.problems as string[])[0])).toMatch(/^sound refused: /)
  expect(Object.keys(seen.themes.at(-1) as object)).toEqual(['colors', 'backdrop', 'style'])
})

test('the sound is one done cue inside ThemeSound\'s ranges, and nothing else', () => {
  const sound = soundFor()

  expect(sound.ambience).toBeUndefined()
  expect(Object.keys(sound.cues ?? {})).toEqual(['done'])
  const done = sound.cues?.done

  expect(done?.reverb).toBeUndefined()
  for (const layer of done?.layers ?? []) {
    const tone = layer as { notes: readonly (string | number)[]; step?: number; gain?: number; attack?: number; release?: number }

    expect(tone.notes.length >= 1 && tone.notes.length <= 16).toBe(true)
    expect(inRange(tone.step, 0, 2)).toBe(true)
    expect(inRange(tone.gain, 0, 1)).toBe(true)
    expect(inRange(tone.attack, 0.002, 2)).toBe(true)
    expect(inRange(tone.release, 0.01, 4)).toBe(true)
    for (const note of tone.notes) {
      expect(String(note)).toMatch(/^[A-G][#b]?[0-8]$/)
    }
  }
})

// ---- CB-597: the look of a profile Orbweaver did not launch ----

const DATA = '/data'
const INDEX_PATH = `${DATA}/desktop-look/index.json`
const HOST = 'local_0123456789abcdef0123456789abcdef0123'
const RECORD = `/profiles/A/claude-code-sessions/acct/org/${HOST}.json`
const DESKTOP_ENV = {
  CLAUDE_CODE_DESKTOP_APP_VERSION: '20.3155.1',
  CLAUDE_CODE_HOST_SESSION_ID: HOST,
  ORBWEAVER_SETTINGS_DIR: DATA,
}

function indexNaming(...profiles: { id: string; userData: string }[]): string {
  return JSON.stringify({ version: 1, profiles: profiles.map(p => ({ ...p, look: LOOK_PATH })) })
}

const INDEX_A = indexNaming({ id: 'Other', userData: '/profiles/Other' }, { id: 'A', userData: '/profiles/A' })

test('unlaunched: the session starts first, the lookup finds the record at once, and the look is set when Desktop attaches', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: INDEX_A, [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    // Stray files beside the account and organisation folders are passed over.
    records: new Set([
      RECORD,
      '/profiles/A/claude-code-sessions/stray.json',
      '/profiles/A/claude-code-sessions/acct/stray.json',
      '/profiles/Other/claude-code-sessions/acct/org/local_someone-else.json',
    ]),
    surfaces: [],
  })

  // The hook does not wait for the lookup: the start resolves with the clock still.
  await expect($.session.start(START)).resolves.toEqual({ cwd: '/work' })
  expect(seen.writes).toHaveLength(0)

  // Found on the first attempt, but nothing draws yet: nothing is set or written.
  await clock.advance(0)
  const lists = seen.lists

  // One attempt: the other profile's store and account folder, then A's.
  expect(lists).toBe(4)
  expect(seen.writes).toHaveLength(0)
  expect(seen.themes).toHaveLength(0)

  // Desktop attaches (about 0.14 s after the start on 20.3155.1): one write,
  // no second lookup, and the backdrop watch starts.
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  expect(seen.lists).toBe(lists)
  expect(seen.writes).toHaveLength(1)
  const state = stateOf(seen)

  expect(state.profile).toBe(GOOD_LOOK.profile)
  expect((state.layers as Record<string, string>).palette).toBe('set')
  expect(state.surfaces).toEqual(['desktop'])
  await clock.advance(10_000)
  expect(stateOf(seen).problems).toEqual([NOT_ASKED])
})

test('unlaunched: a record that appears later is found on a retry', async ($, on) => {
  const clock = mock.clock(on)
  const records = new Set<string>(['/profiles/A/claude-code-sessions/acct/org/local_older.json'])
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: INDEX_A, [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    records,
    surfaces: ['desktop'],
  })

  await $.session.start(START)
  await clock.advance(4_000)
  expect(seen.writes).toHaveLength(0)

  records.add(RECORD)
  await clock.advance(250)
  expect(stateOf(seen).profile).toBe(GOOD_LOOK.profile)
})

test('unlaunched: a profile not in the index starts at once, retries for 12 s, then stops with no state', async ($, on) => {
  const clock = mock.clock(on)
  // The control: the index names only a different folder.
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: indexNaming({ id: 'B', userData: '/profiles/B' }), [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    records: new Set([RECORD, '/profiles/B/claude-code-sessions/acct/org/local_other.json']),
  })

  await expect($.session.start(START)).resolves.toEqual({ cwd: '/work' })
  await clock.advance(12_000)
  const listsAtWindow = seen.lists

  await clock.advance(60_000)
  // One attempt at 0 and one every 250 ms to 12 s, each listing the store and
  // its one account folder; nothing after.
  expect(seen.lists).toBe(listsAtWindow)
  expect(seen.lists).toBe(49 * 2)
  expect(seen.writes).toHaveLength(0)
  expect(seen.themes).toHaveLength(0)
})

// The index and the look written by Windows PowerShell 5.1 carry a byte order
// mark; the PC proof's first runs went silent on exactly that.
test('an index and a look file with a byte order mark are found and applied', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: '\uFEFF' + INDEX_A, [LOOK_PATH]: '\uFEFF' + JSON.stringify(GOOD_LOOK) },
    records: new Set([RECORD]),
  })

  await $.session.start(START)
  await clock.advance(0)

  expect(seen.writes).toHaveLength(1)
  expect((stateOf(seen).layers as Record<string, string>).palette).toBe('set')
})

test('a terminal session neither schedules a lookup nor reads the index', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: { ORBWEAVER_SETTINGS_DIR: DATA, CLAUDE_CODE_HOST_SESSION_ID: HOST },
    files: { [INDEX_PATH]: INDEX_A, [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    records: new Set([RECORD]),
  })

  await $.session.start(START)
  await clock.advance(20_000)

  expect(seen.lists).toBe(0)
  expect(seen.writes).toHaveLength(0)
})

test('a Desktop session with no host session id does nothing either', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: { ORBWEAVER_SETTINGS_DIR: DATA, CLAUDE_CODE_DESKTOP_APP_VERSION: '20.3155.1' },
    files: { [INDEX_PATH]: INDEX_A },
    records: new Set([RECORD]),
  })

  await $.session.start(START)
  await clock.advance(20_000)
  expect(seen.lists).toBe(0)
})

for (const [label, files] of [
  ['no index file', {}],
  ['an index that is not JSON', { [INDEX_PATH]: '{' }],
  ['an index of another version', { [INDEX_PATH]: JSON.stringify({ version: 2, profiles: [] }) }],
  ['an empty index', { [INDEX_PATH]: JSON.stringify({ version: 1, profiles: [] }) }],
] as const) {
  test(`unlaunched with ${label}: one read, no retries, no state`, async ($, on) => {
    const clock = mock.clock(on)
    const seen = world(on, { env: DESKTOP_ENV, files: { ...files }, records: new Set([RECORD]) })

    await $.session.start(START)
    await clock.advance(20_000)
    expect(seen.lists).toBe(0)
    expect(seen.writes).toHaveLength(0)
  })
}

test('unlaunched: the attach is the second chance, and starts the backdrop watch', async ($, on) => {
  const clock = mock.clock(on)
  const records = new Set<string>(['/profiles/A/claude-code-sessions/acct/org/local_older.json'])
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: INDEX_A, [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    records,
    surfaces: ['desktop'],
  })

  await $.session.start(START)
  await clock.advance(13_000)
  expect(seen.writes).toHaveLength(0)

  records.add(RECORD)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  await clock.advance(0)
  expect(stateOf(seen).problems).toEqual([])
  await clock.advance(10_000)
  expect(stateOf(seen).problems).toEqual([NOT_ASKED])
})

test('unlaunched: once found, the attach applies at once without looking again', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: INDEX_A, [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    records: new Set([RECORD]),
    surfaces: ['desktop'],
  })

  await $.session.start(START)
  await clock.advance(0)
  const lists = seen.lists
  const writes = seen.writes.length

  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  expect(seen.lists).toBe(lists)
  expect(seen.writes.length).toBe(writes + 1)
  await clock.advance(10_000)
  expect(stateOf(seen).problems).toEqual([NOT_ASKED])
})

test('an attach while a lookup is in flight joins it: one chain, one write, and the watch starts', async ($, on) => {
  const clock = mock.clock(on)
  const records = new Set<string>(['/profiles/A/claude-code-sessions/acct/org/local_older.json'])
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: INDEX_A, [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    records,
  })

  await $.session.start(START)
  await clock.advance(6_000)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-2' })
  await clock.advance(1_000)
  // Still the start's chain alone: 29 attempts so far, three listings each
  // (the other profile's missing store, then A's store and account folder).
  expect(seen.lists).toBe(29 * 3)
  expect(seen.writes).toHaveLength(0)

  records.add(RECORD)
  await clock.advance(250)
  expect(seen.writes).toHaveLength(1)
  await clock.advance(30_000)
  expect(seen.lists).toBe(30 * 3)
  expect(stateOf(seen).problems).toEqual([NOT_ASKED])
})

test('an attach while a lookup is in flight that never finds the record still runs one chain', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: indexNaming({ id: 'B', userData: '/profiles/B' }) },
    records: new Set(['/profiles/B/claude-code-sessions/acct/org/local_other.json']),
  })

  await $.session.start(START)
  await clock.advance(6_000)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  await clock.advance(30_000)
  expect(seen.lists).toBe(49 * 2)
  expect(seen.writes).toHaveLength(0)
})

test('after a lookup gives up, a later attach looks again', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: indexNaming({ id: 'B', userData: '/profiles/B' }) },
    records: new Set(['/profiles/B/claude-code-sessions/acct/org/local_other.json']),
  })

  await $.session.start(START)
  await clock.advance(20_000)
  await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })
  await clock.advance(20_000)
  expect(seen.lists).toBe(2 * 49 * 2)
})

// QA measured it (CB-597): a `claude` run from inside a Desktop session
// inherits CLAUDE_CODE_DESKTOP_APP_VERSION and CLAUDE_CODE_HOST_SESSION_ID, and
// its index lookup finds the parent's record. What it never has is Desktop
// attached, so it sets nothing and writes nothing.
for (const [label, surfaces] of [
  ['a -p run (no surfaces)', []],
  ['a terminal session', ['terminal']],
] as const) {
  test(`${label} inside a Desktop session inherits its variables and finds its record, and still sets nothing`, async ($, on) => {
    const clock = mock.clock(on)
    const seen = world(on, {
      env: DESKTOP_ENV,
      files: { [INDEX_PATH]: INDEX_A, [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
      records: new Set([RECORD]),
      surfaces,
    })

    await $.session.start(START)
    await clock.advance(60_000)
    // One attempt, which finds the record, and no more.
    expect(seen.lists).toBe(3)
    expect(seen.writes).toHaveLength(0)
    expect(seen.themes).toHaveLength(0)
  })
}

test('a phone attaching applies the found look as Desktop would', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: DESKTOP_ENV,
    files: { [INDEX_PATH]: INDEX_A, [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    records: new Set([RECORD]),
    surfaces: [],
  })

  await $.session.start(START)
  await clock.advance(0)
  await $.session.attach({ surface: 'mobile', clientId: 'phone-1' })
  expect(stateOf(seen).surfaces).toEqual(['mobile'])
})

test('a named look still applies before the event passes, as launched', async ($, on) => {
  const seen = world(on, {
    env: { ...DESKTOP_ENV, ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    records: new Set([RECORD]),
  })

  await $.session.start(START)
  expect(stateOf(seen).profile).toBe(GOOD_LOOK.profile)
  expect(seen.lists).toBe(0)
})

test('parseIndex keeps only whole entries, and refuses what is not a version 1 index', () => {
  expect(parseIndex('{')).toBeNull()
  expect(parseIndex('null')).toBeNull()
  expect(parseIndex(JSON.stringify({ version: 2, profiles: [] }))).toBeNull()
  expect(parseIndex(JSON.stringify({ version: 1, profiles: {} }))).toBeNull()
  expect(
    parseIndex(
      JSON.stringify({
        version: 1,
        profiles: [
          { id: 'A', userData: '/a', look: '/a.json' },
          { id: '', userData: '/b', look: '/b.json' },
          { id: 'C', userData: 3, look: '/c.json' },
          null,
          'D',
        ],
      }),
    ),
  ).toEqual([{ id: 'A', userData: '/a', look: '/a.json' }])
})

test('joinPath keeps the base path\'s separator', () => {
  expect(joinPath('/a/b', 'c', 'd.json')).toBe('/a/b/c/d.json')
  expect(joinPath('/a/b/', 'c')).toBe('/a/b/c')
  expect(joinPath('C:\\Users\\x\\AppData', 'Orbweaver')).toBe('C:\\Users\\x\\AppData\\Orbweaver')
  expect(joinPath('C:\\Data\\', 'x')).toBe('C:\\Data\\x')
})

test('dataDirectoryFor follows OrbweaverSettings.Directory', () => {
  expect(dataDirectoryFor('/scratch', 'C:\\AppData', '/Users/x')).toBe('/scratch')
  expect(dataDirectoryFor('', 'C:\\Users\\x\\AppData\\Roaming', '/Users/x')).toBe('C:\\Users\\x\\AppData\\Roaming\\Orbweaver')
  expect(dataDirectoryFor(null, null, '/Users/x')).toBe('/Users/x/Library/Application Support/Orbweaver')
  expect(dataDirectoryFor(null, '', '')).toBeNull()
})

test('unlaunched with no way to name Orbweaver\'s data directory: nothing is looked up', async ($, on) => {
  const clock = mock.clock(on)
  const seen = world(on, {
    env: { CLAUDE_CODE_DESKTOP_APP_VERSION: '20.3155.1', CLAUDE_CODE_HOST_SESSION_ID: HOST },
    files: { [INDEX_PATH]: INDEX_A },
    records: new Set([RECORD]),
  })

  await $.session.start(START)
  await clock.advance(20_000)
  expect(seen.lists).toBe(0)
  expect(seen.writes).toHaveLength(0)
})

// The second line of defence behind the surface guard: a reading from a
// session that is not drawn is worse than a drawn one by the same app version
// and never replaces it.
const NAMED_NESTED_ENV = { ...DESKTOP_ENV, ORBWEAVER_DESKTOP_LOOK: LOOK_PATH }

// Attached but not drawn: the stub engine draws only for desktop.
const NOT_DRAWN_SURFACES = ['mobile'] as const

function standing(drawn: unknown, appVersion: unknown): string {
  return JSON.stringify({ version: 1, profile: GOOD_LOOK.profile, drawn, appVersion })
}

test('a session that is not drawn leaves a drawn reading by the same app version alone, and keeps its theme', async ($, on) => {
  const seen = world(on, {
    env: NAMED_NESTED_ENV,
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK), [STATE_PATH]: standing(true, '20.3155.1') },
    surfaces: NOT_DRAWN_SURFACES,
  })

  await $.session.start(START)
  expect(seen.writes).toHaveLength(0)
  expect(seen.themes.length).toBeGreaterThan(0)
})

for (const [label, text] of [
  ['a drawn reading by another app version', standing(true, '20.3100.0')],
  ['a reading that was not drawn', standing(false, '20.3155.1')],
  ['a state file that is not JSON', '{'],
] as const) {
  test(`a session that is not drawn still writes over ${label}`, async ($, on) => {
    const seen = world(on, {
      env: NAMED_NESTED_ENV,
      files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK), [STATE_PATH]: text },
      surfaces: NOT_DRAWN_SURFACES,
    })

    await $.session.start(START)
    expect(stateOf(seen).drawn).toBe(false)
  })
}

test('a drawn session writes over a drawn reading as before', async ($, on) => {
  const seen = world(on, {
    env: NAMED_NESTED_ENV,
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK), [STATE_PATH]: standing(true, '20.3155.1') },
    surfaces: ['desktop'],
  })

  await $.session.start(START)
  expect(stateOf(seen).drawn).toBe(true)
})


// ---- The palette outlives the session: reset it once when ours stops being set ----

const ALL_OFF = { palette: false, badge: false, backdrop: false, style: false, sound: false }
const OFF_LAYERS = { palette: 'off', badge: 'off', backdrop: 'off', style: 'off', sound: 'off' }
const STANDING = { palette: 'set', badge: 'drawn', backdrop: 'set', style: 'set', sound: 'off' }

// The palette the reset sends, for GOOD_LOOK's name.
const EMPTY = { v: 1, id: 'mod-theme', label: 'Acme Work', inputs: {} }

// A state file this mod wrote earlier, with the layers it left standing.
function earlier(layers: Record<string, string>): string {
  return JSON.stringify({
    version: 1,
    profile: 'Claude-Profile-2',
    at: '2026-12-24T10:00:00.000Z',
    appVersion: '20.3155.1',
    engineVersion: '2.1.358',
    surfaces: ['desktop'],
    drawn: true,
    layers,
    problems: [],
  })
}

function resetWorld(on: On, layers: Record<string, boolean>, extra: World = {}, previous: string | null = earlier(STANDING)): Seen {
  return world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers }), ...(previous === null ? {} : { [STATE_PATH]: previous }) },
    ...extra,
  })
}

test('the id the reset carries is the one makeColors gives our palette, for every colour', () => {
  expect(PALETTE_ID).toBe('mod-theme')
  for (const accent of ['#2E7D32', '#D75F5F', '#4682B4']) {
    const made = makeColors({
      label: 'x',
      roles: { accent },
      light: { gray: { anchors: GOOD_LOOK.anchors.light } },
      dark: { gray: { anchors: GOOD_LOOK.anchors.dark } },
    })

    expect(made.theme.id).toBe(PALETTE_ID)
  }
  expect(emptyPaletteFor(checkLook(JSON.stringify(GOOD_LOOK)).look!)).toEqual(EMPTY)
})

test('every layer off after our palette stood: one set of an empty palette, no clear, state says all off', async ($, on) => {
  const seen = resetWorld(on, ALL_OFF)

  await $.session.start(START)

  expect(seen.themes).toEqual([{ colors: EMPTY }])
  expect(seen.clears).toBe(0)
  expect(stateOf(seen).layers).toEqual(OFF_LAYERS)
  expect(stateOf(seen).problems).toEqual([])
})

test('the palette off with the backdrop on: the empty palette goes in the one set that is made anyway', async ($, on) => {
  const seen = resetWorld(on, { ...ALL_OFF, backdrop: true })

  await $.session.start(START)

  expect(seen.themes).toHaveLength(1)
  expect(seen.themes[0]).toEqual({ colors: EMPTY, backdrop: { scene: 'orbweaver-account' } })
  expect(stateOf(seen).layers).toEqual({ ...OFF_LAYERS, backdrop: 'set' })
})

test('a palette the generator will not paint after ours stood is reset too', async ($, on) => {
  // Anchors that make the generator refuse leave nothing of ours to set.
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: {
      [LOOK_PATH]: withLook({ accent: 'not-a-colour', anchors: { light: {}, dark: {} }, layers: { ...ALL_OFF, palette: true } }),
      [STATE_PATH]: earlier(STANDING),
    },
  })

  await $.session.start(START)

  expect(seen.themes).toEqual([{ colors: EMPTY }])
  expect((stateOf(seen).layers as Record<string, string>).palette).toBe('wont-paint')
})

test('the palette on sets our palette and never the empty one', async ($, on) => {
  const seen = resetWorld(on, { ...ALL_OFF, palette: true })

  await $.session.start(START)

  expect(seen.themes).toHaveLength(1)
  expect((seen.themes[0] as { colors: { inputs: object } }).colors.inputs).not.toEqual({})
  expect(stateOf(seen).layers).toEqual({ ...OFF_LAYERS, palette: 'set' })
})

test('the guard holds across a reload: the next start finds our palette not standing and sends nothing', async ($, on) => {
  const seen = resetWorld(on, ALL_OFF, { readBack: true })

  await $.session.start(START)
  await $.session.start(START)
  await $.session.start(START)

  expect(seen.themes).toEqual([{ colors: EMPTY }])
})

const NOT_STANDING: [string, string | null][] = [
  ['no earlier state file', null],
  ['an earlier state whose palette was off', earlier(OFF_LAYERS)],
  ['an earlier state whose palette was refused', earlier({ ...OFF_LAYERS, palette: 'refused' })],
  ['an earlier state that was unreadable', earlier({ palette: 'unreadable', badge: 'unreadable', backdrop: 'unreadable', style: 'unreadable', sound: 'unreadable' })],
  ['an earlier state that is not JSON', '{'],
  ['an earlier state with no layers', JSON.stringify({ version: 1 })],
  ['an earlier state whose layers are null', JSON.stringify({ version: 1, layers: null })],
]

for (const [label, previous] of NOT_STANDING) {
  test(`every layer off with ${label}: nothing is sent`, async ($, on) => {
    const seen = resetWorld(on, ALL_OFF, {}, previous)

    await $.session.start(START)

    expect(seen.themes).toEqual([])
    expect(stateOf(seen).layers).toEqual(OFF_LAYERS)
  })
}

test('a terminal session sends nothing, whatever stood', async ($, on) => {
  const seen = resetWorld(on, ALL_OFF, { surfaces: ['terminal'] })

  await $.session.start(START)

  expect(seen.themes).toEqual([])
  expect(seen.disk[STATE_PATH]).toBeUndefined()
})

test('a missing look file sends nothing', async ($, on) => {
  const seen = world(on, { env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH }, files: { [STATE_PATH]: earlier(STANDING) } })

  await $.session.start(START)

  expect(seen.themes).toEqual([])
})

test('an unusable look file sends nothing, and the earlier look is left alone', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: '{', [STATE_PATH]: earlier(STANDING) },
  })

  await $.session.start(START)

  expect(seen.themes).toEqual([])
  expect((stateOf(seen).layers as Record<string, string>).palette).toBe('unreadable')
})

test('a profile not in the index sends nothing', async ($, on) => {
  const seen = world(on, {
    env: { CLAUDE_CODE_DESKTOP_APP_VERSION: '20.3155.1', CLAUDE_CODE_HOST_SESSION_ID: 'local_nobody', APPDATA: '/data-root' },
    files: { '/data-root/Orbweaver/desktop-look/index.json': JSON.stringify({ version: 1, profiles: [] }), [STATE_PATH]: earlier(STANDING) },
  })

  await $.session.start(START)

  expect(seen.themes).toEqual([])
})

test('a refused reset keeps our palette in the state and says why, so the next session tries again', async ($, on) => {
  const seen = resetWorld(on, ALL_OFF, { refuse: ['colors'], readBack: true })

  await $.session.start(START)

  const state = stateOf(seen)

  expect((state.layers as Record<string, string>).palette).toBe('set')
  expect((state.problems as string[]).some(line => line.startsWith('palette reset refused:'))).toBe(true)

  await $.session.start(START)

  expect(seen.themes).toEqual([])
})

test('a reset the engine takes but no client draws is a failed reset', async ($, on) => {
  const seen = resetWorld(on, ALL_OFF, { surfaces: ['mobile'] })

  await $.session.start(START)

  const state = stateOf(seen)

  expect((state.layers as Record<string, string>).palette).toBe('set')
  expect((state.problems as string[]).join('|')).toContain('palette reset not drawn')
})

// The mod's half of the contract the state reader (CB-594's #652) pins on its
// side: a failed reset keeps palette `set` and writes a line starting with
// exactly these prefixes. Literal strings until #652 merges; the two must match.
test('a refused and an undrawn reset each write the line the reader recognises and keep palette set', async ($, on) => {
  const refused = resetWorld(on, ALL_OFF, { refuse: ['colors'] })

  await $.session.start(START)

  const refusedState = stateOf(refused)

  expect((refusedState.layers as Record<string, string>).palette).toBe('set')
  expect((refusedState.problems as string[]).filter(line => line.startsWith('palette reset refused: '))).toHaveLength(1)
})

test('an undrawn reset writes the not-drawn line the reader recognises and keeps palette set', async ($, on) => {
  const undrawn = resetWorld(on, ALL_OFF, { surfaces: ['mobile'] })

  await $.session.start(START)

  const state = stateOf(undrawn)

  expect((state.layers as Record<string, string>).palette).toBe('set')
  expect((state.problems as string[]).filter(line => line.startsWith('palette reset not drawn: '))).toHaveLength(1)
})

test('the mod never asks the engine to clear a theme', async ($, on) => {
  const seen = resetWorld(on, ALL_OFF)

  await $.session.start(START)
  await $.session.start(START)

  expect(seen.clears).toBe(0)
})
