import type { On, RenderSurface } from 'claude-code'
import { expect, mock, test } from 'claude-code/testing'

import { statePathFor } from '../hooks/register.tsx'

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
  refuseTheme?: string
  failRename?: boolean
}

type Seen = {
  writes: { path: string; text: string }[]
  renames: { from: string; to: string }[]
  removes: string[]
  themes: unknown[]
  disk: Record<string, string>
}

function world(on: On, w: World): Seen {
  const seen: Seen = { writes: [], renames: [], removes: [], themes: [], disk: {} }

  mock.env(on, w.env ?? {})
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.attach', (_, e) => ({ clientId: e.clientId }))
  on('session.surfaces', () => ({ value: w.surfaces ?? [] }))
  on('session.version', () => ({ value: { version: '2.1.358', base: '2.1.358' } }))
  on('fs.read', (_, e) => {
    if (e.as === 'bytes') {
      const b64 = w.bytes?.[e.path]

      if (b64 === undefined) {
        throw new Error(`ENOENT: ${e.path}`)
      }

      return { value: { base64: b64 } }
    }
    const text = w.files?.[e.path]

    if (text === undefined) {
      throw new Error(`ENOENT: ${e.path}`)
    }

    return { value: text }
  })
  on('fs.write', (_, e) => {
    seen.writes.push({ path: e.path, text: e.text })
    seen.disk[e.path] = e.text

    return { value: undefined }
  })
  on('fs.rename', (_, e) => {
    if (w.failRename === true) {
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
  on('fs.remove', (_, e) => {
    seen.removes.push(e.path)

    return { value: undefined }
  })
  on('theme.set', (_, e) => {
    if (w.refuseTheme !== undefined) {
      throw new Error(w.refuseTheme)
    }
    seen.themes.push(e)
    const isDrawn = (w.surfaces ?? []).includes('desktop')

    return {
      value: isDrawn
        ? { isDrawn: true, requestId: 'theme' }
        : { isDrawn: false, requestId: 'theme', reason: 'no attached desktop or mobile client draws themes yet' },
    }
  })

  return seen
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

const BAD_FILES: readonly [string, string | undefined][] = [
  ['missing', undefined],
  ['not JSON', 'not json at all'],
  ['null', 'null'],
  ['an array', '[1, 2]'],
  ['version 2', withLook({ version: 2 })],
  ['an empty profile', withLook({ profile: '' })],
  ['a profile that is not a string', withLook({ profile: 7 })],
]

for (const [label, text] of BAD_FILES) {
  test(`a look file that is ${label} sets nothing and writes nothing`, async ($, on) => {
    const files: Record<string, string> = text === undefined ? {} : { [LOOK_PATH]: text }
    const seen = world(on, { env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH }, files, surfaces: ['desktop'] })

    await $.session.start(START)
    await $.session.attach({ surface: 'desktop', clientId: 'desktop-1' })

    expect(seen.themes).toHaveLength(0)
    expect(seen.writes).toHaveLength(0)
  })
}

test('a good look sets the palette and writes the state file atomically, in the contract shape', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH, CLAUDE_CODE_DESKTOP_APP_VERSION: '20.3155.1' },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    surfaces: ['desktop'],
  })

  await $.session.start(START)

  expect(seen.themes).toHaveLength(1)
  const theme = seen.themes[0] as Record<string, unknown>

  expect(Object.keys(theme)).toEqual(['colors'])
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
  expect(state.layers).toEqual({ palette: 'set', badge: 'not-asked', backdrop: 'off', style: 'off', sound: 'off' })
  expect(Object.keys(state.layers as object)).toEqual(['palette', 'badge', 'backdrop', 'style', 'sound'])
  expect(state.problems).toEqual([])
})

test('a session the desktop app did not start reports a null app version and not drawn', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    surfaces: [],
  })

  await $.session.start(START)

  const state = stateOf(seen)

  expect(state.appVersion).toBeNull()
  expect(state.drawn).toBe(false)
  expect((state.layers as Record<string, string>).palette).toBe('set')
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

  expect(seen.themes).toHaveLength(0)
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

  expect(seen.themes).toHaveLength(0)
  const state = stateOf(seen)

  expect((state.layers as Record<string, string>).palette).toBe('wont-paint')
  expect(String((state.problems as string[])[0])).toMatch(/^Desktop won't paint this theme: makeColors refused it: /)
})

test('an engine refusal is caught, reported refused, and never thrown', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: JSON.stringify(GOOD_LOOK) },
    refuseTheme: 'this build does not take colors',
  })

  await expect($.session.start(START)).resolves.toEqual({ cwd: '/work' })

  const state = stateOf(seen)

  // A hook that throws is skipped under the kit, so the call reaches the
  // bottom and rejects there: a rejection from $.theme.set either way.
  expect((state.layers as Record<string, string>).palette).toBe('refused')
  expect(state.problems).toHaveLength(1)
  expect(String((state.problems as string[])[0])).toMatch(/^palette refused: /)
})

test('the palette switched off sets no theme and says off', async ($, on) => {
  const seen = world(on, {
    env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
    files: { [LOOK_PATH]: withLook({ layers: { palette: false, badge: false } }) },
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
  })

  await expect($.session.start(START)).resolves.toEqual({ cwd: '/work' })
  expect(seen.removes).toHaveLength(1)
  expect(seen.removes[0]?.endsWith('.tmp')).toBe(true)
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

for (const profile of ['../x', 'a/b', 'a\\b', '.', '..', '  ']) {
  test(`a profile of ${JSON.stringify(profile)} is no look: nothing set, nothing written`, async ($, on) => {
    const seen = world(on, {
      env: { ORBWEAVER_DESKTOP_LOOK: LOOK_PATH },
      files: { [LOOK_PATH]: withLook({ profile }) },
    })

    await $.session.start(START)

    expect(seen.themes).toHaveLength(0)
    expect(seen.writes).toHaveLength(0)
  })
}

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

  expect(seen.themes).toHaveLength(0)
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
