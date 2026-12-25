import type { EngineInterface, Register, RenderElement, RenderSurface, ThemeColors } from 'claude-code'

import { makeColors } from './make-colors.js'

// orbweaver-account-look (CB-594): the look Orbweaver hands one Claude Desktop
// profile, applied from inside the profile's own sessions.
//
// Orbweaver launches the profile's Claude Desktop with two variables: this
// folder in CLAUDE_CODE_PLUGIN_DIRS, so every session the app starts loads the
// mod, and ORBWEAVER_DESKTOP_LOOK, naming the profile's look file. That variable
// is the only thing that tells the mod which profile it is in. The account's
// identity is deliberately not read: the engine refuses `$.session.identity()`
// to an ordinary mod, and the account variables in the process environment are
// the account's, not Orbweaver's to use. The look contract (CB-580, look
// contract v1) fixes the three file shapes this reads and writes.
//
// What it never does: clear a theme (`$.theme.clear()` wipes whichever mod's
// theme stands, so it is only ever a person's call), or do anything at all in a
// session that was not given a readable version-1 look file. No variable, a
// missing or malformed file: nothing is set and nothing is written.

type Hex = string

type Anchors = Readonly<Record<string, Hex>>

// The look file, as Orbweaver writes it (contract section 2). Only the fields
// the mod reads are typed; unknown keys are ignored.
type Look = {
  profile: string
  name: string
  initials: string
  logo: string | null
  accent: Hex
  light: Anchors
  dark: Anchors
  palette: boolean
  badge: boolean
}

type PaletteLayer = 'set' | 'off' | 'refused' | 'wont-paint'
type BadgeLayer = 'drawn' | 'not-asked' | 'off'

// The state file (contract section 3). Key order is the contract's.
type State = {
  version: 1
  profile: string
  at: string
  appVersion: string | null
  engineVersion: string | null
  surfaces: readonly string[]
  drawn: boolean
  layers: {
    palette: PaletteLayer
    badge: BadgeLayer
    backdrop: 'off'
    style: 'off'
    sound: 'off'
  }
  problems: readonly string[]
}

const WONT_PAINT = "Desktop won't paint this theme"

// A PNG larger than this is not handed to an Image: the engine caps every
// picture in one tree at 2 MiB decoded, and base64 is four characters per three
// bytes. Over it, the badge draws the initials instead of failing the row.
const LOGO_BASE64_LIMIT = Math.floor((2 * 1024 * 1024 * 4) / 3)

// What the AbovePrompt hook draws from. Module state rather than `$.state`
// because nothing here is written by a press or read across a reload: it is set
// once per session.start / session.attach from the look file and only read by
// the render hook, and a hot reload runs session hooks again anyway.
let badge: { look: Look; logo: string | null } | null = null
let badgeDrawn = false

// The last state file written, so the first time the badge actually draws the
// file can be rewritten to say so: the state is written at session.start and
// attach, before Desktop has asked for AbovePrompt, and nothing else would
// ever correct its `not-asked`.
let written: { path: string; state: State } | null = null
let tempCounter = 0

// The same rule as Orbweaver's DesktopLookPaths.IsProfileId.
function isProfileId(value: unknown): value is string {
  return typeof value === 'string' && value.trim() !== '' && value !== '.' && value !== '..' && !/[/\\]/.test(value)
}

function isHex(value: unknown): value is Hex {
  return typeof value === 'string' && /^#[0-9a-fA-F]{6}$/.test(value)
}

function anchorsOf(value: unknown): Anchors | null {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) {
    return null
  }
  const out: Record<string, Hex> = {}

  for (const [key, colour] of Object.entries(value)) {
    if (typeof colour === 'string') {
      out[key] = colour
    }
  }

  return out
}

function switchOf(layers: Record<string, unknown>, key: string, fallback: boolean): boolean {
  const value = layers[key]

  return typeof value === 'boolean' ? value : fallback
}

// The look file's text to a Look, or null for anything the mod should treat as
// "no look": not JSON, not version 1, no profile id to name the state file by.
// The profile id is a folder name, never a path: one holding a separator or
// naming "." or ".." would put the state file outside state/, so it counts as
// no look at all.
// The colours themselves are not judged here: makeColors judges them, and its
// verdict is reported in the state file rather than silently dropped.
export function parseLook(text: string): Look | null {
  let raw: unknown

  try {
    raw = JSON.parse(text)
  } catch {
    return null
  }
  if (raw === null || typeof raw !== 'object' || Array.isArray(raw)) {
    return null
  }
  const file = raw as Record<string, unknown>

  if (file.version !== 1 || !isProfileId(file.profile)) {
    return null
  }
  const anchors = (file.anchors ?? {}) as Record<string, unknown>
  const layers = (file.layers !== null && typeof file.layers === 'object' ? file.layers : {}) as Record<string, unknown>

  return {
    profile: file.profile,
    name: typeof file.name === 'string' ? file.name : '',
    initials: typeof file.initials === 'string' ? file.initials : '',
    logo: typeof file.logo === 'string' && file.logo !== '' ? file.logo : null,
    accent: typeof file.accent === 'string' ? file.accent : '',
    light: anchorsOf(anchors.light) ?? {},
    dark: anchorsOf(anchors.dark) ?? {},
    // Defaults are the contract's: palette and badge on.
    palette: switchOf(layers, 'palette', true),
    badge: switchOf(layers, 'badge', true),
  }
}

// The look's palette through Anthropic's generator. Any line saying Desktop
// won't paint it means Desktop would ignore the whole theme without a word, so
// the palette is withheld and the line reported instead. A colour the generator
// cannot use at all (it throws) is the same verdict for the same reason.
export function paletteFor(look: Look): { colors: ThemeColors | null; wontPaint: readonly string[] } {
  try {
    const made = makeColors({
      label: look.name === '' ? 'Orbweaver account' : look.name,
      roles: { accent: look.accent },
      light: { gray: { anchors: look.light as { 'surface-0': Hex; 'text-primary': Hex } } },
      dark: { gray: { anchors: look.dark as { 'surface-0': Hex; 'text-primary': Hex } } },
    })
    const wontPaint = made.problems.filter(line => line.startsWith(WONT_PAINT))

    return wontPaint.length > 0 ? { colors: null, wontPaint } : { colors: made.theme, wontPaint: [] }
  } catch (error) {
    return { colors: null, wontPaint: [`${WONT_PAINT}: makeColors refused it: ${String(error)}`] }
  }
}

// `state/<profile>.json` beside the look file, in whichever separator the look
// file's own path uses, so a Windows path stays a Windows path.
export function statePathFor(lookPath: string, profile: string): string {
  const cut = Math.max(lookPath.lastIndexOf('/'), lookPath.lastIndexOf('\\'))
  const separator = cut >= 0 ? lookPath.charAt(cut) : '/'
  const directory = cut >= 0 ? lookPath.slice(0, cut) : '.'

  return `${directory}${separator}state${separator}${profile}.json`
}

async function optional<T>(run: () => Promise<T>): Promise<NonNullable<T> | null> {
  try {
    return (await run()) ?? null
  } catch {
    return null
  }
}

async function readLook($: EngineInterface): Promise<{ path: string; look: Look } | null> {
  const path = await optional(() => $.env.get('ORBWEAVER_DESKTOP_LOOK'))

  if (path === null || path === '') {
    return null
  }
  const text = await optional(() => $.fs.read(path))

  if (typeof text !== 'string') {
    return null
  }
  const look = parseLook(text)

  return look === null ? null : { path, look }
}

async function readLogo($: EngineInterface, look: Look): Promise<string | null> {
  if (look.logo === null) {
    return null
  }
  const bytes = await optional(() => $.fs.read(look.logo as string, { as: 'bytes' }))

  return bytes !== null && typeof bytes === 'object' && bytes.base64.length <= LOGO_BASE64_LIMIT ? bytes.base64 : null
}

async function writeState($: EngineInterface, lookPath: string, state: State): Promise<void> {
  const target = statePathFor(lookPath, state.profile)

  tempCounter += 1
  const temp = `${target}.${tempCounter}-${Math.floor(Math.random() * 1e9)}.tmp`

  // Atomic for Orbweaver's reader: the whole file lands under a temporary name
  // and is moved over the old one in one step, so a reader never sees half.
  try {
    await $.fs.write(temp, JSON.stringify(state, null, 2) + '\n')
    await $.fs.rename(temp, target)
  } catch {
    await optional(() => $.fs.remove(temp))
  }
}

async function apply($: EngineInterface): Promise<void> {
  badge = null
  written = null

  const found = await readLook($)

  if (found === null) {
    return
  }
  const { path, look } = found
  const problems: string[] = []
  let palette: PaletteLayer = 'off'
  let drawn: boolean | null = null

  if (look.palette) {
    const { colors, wontPaint } = paletteFor(look)

    if (colors === null) {
      palette = 'wont-paint'
      problems.push(...wontPaint)
    } else {
      try {
        const result = await $.theme.set({ colors })

        palette = 'set'
        drawn = result.isDrawn
      } catch (error) {
        palette = 'refused'
        problems.push(`palette refused: ${String(error)}`)
      }
    }
  }

  if (look.badge) {
    badge = { look, logo: await readLogo($, look) }
  }

  const surfaces = (await optional(() => $.session.surfaces())) ?? []
  const version = await optional(() => $.session.version())
  const appVersion = await optional(() => $.env.get('CLAUDE_CODE_DESKTOP_APP_VERSION'))

  const state: State = {
    version: 1,
    profile: look.profile,
    at: new Date().toISOString(),
    appVersion: appVersion === null || appVersion === '' ? null : appVersion,
    engineVersion: version?.version ?? null,
    surfaces,
    // The engine's own answer when it took a theme; with no theme set, whether a
    // surface that draws looks is attached, which is what that answer means.
    drawn: drawn ?? surfaces.some(surface => surface === 'desktop' || surface === 'mobile'),
    layers: {
      palette,
      badge: !look.badge ? 'off' : badgeDrawn ? 'drawn' : 'not-asked',
      backdrop: 'off',
      style: 'off',
      sound: 'off',
    },
    problems,
  }

  await writeState($, path, state)
  written = { path, state }
}

// Rewrites the last state file with the badge drawn, once, from the render
// hook. writeState swallows a failure, so the badge still draws.
async function markBadgeDrawn($: EngineInterface): Promise<void> {
  if (written === null || written.state.layers.badge !== 'not-asked') {
    return
  }
  const state: State = { ...written.state, at: new Date().toISOString(), layers: { ...written.state.layers, badge: 'drawn' } }

  written = { path: written.path, state }
  await writeState($, written.path, state)
}

async function settle($: EngineInterface): Promise<void> {
  try {
    await apply($)
  } catch {
    // Never let the look stand in the way of the session starting.
  }
}

function initialsOf(look: Look): string {
  if (look.initials !== '') {
    return look.initials
  }
  const first = [...look.name.trim()][0]

  return first === undefined ? '?' : first.toUpperCase()
}

function drawBadge($: EngineInterface, surface: RenderSurface, e: Parameters<EngineInterface['ui']['resolve']>[0]): RenderElement {
  const { look, logo } = badge as { look: Look; logo: string | null }
  const { Box, Image, Text } = $.ui.resolve(e)
  const colour = isHex(look.accent) ? look.accent : undefined
  const initials = initialsOf(look)
  const mark =
    logo !== null && surface === 'desktop' ? (
      <Image source={{ png: logo }} columns={2} rows={1} alt={initials} />
    ) : (
      <Text color={colour} bold>
        {initials}
      </Text>
    )

  return (
    <Box flexDirection="row" gap={1}>
      {mark}
      <Text color={colour}>{look.name === '' ? look.profile : look.name}</Text>
    </Box>
  )
}

export const register: Register = on => {
  on('session.start', async ($, e, next) => {
    await settle($)

    return next(e)
  })
  on('session.attach', async ($, e, next) => {
    await settle($)

    return next(e)
  })
  on('ui.render', { component: 'AbovePrompt' }, async ($, e, next) => {
    if (badge === null) {
      return next(e)
    }
    badgeDrawn = true
    await markBadgeDrawn($)

    return drawBadge($, e.surface, e)
  })
}
