import type { EngineInterface, Register, RenderElement, RenderSurface, ThemeColors, ThemeSetArgs } from 'claude-code'

import { makeColors } from './make-colors.js'
import { sceneFor } from './scene.ts'
import { soundFor } from './sound.ts'
import { styleFor } from './style.ts'
import { dataDirectoryFor, findEntry, joinPath, parseIndex, type IndexEntry } from './resolve.ts'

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
  backdrop: boolean
  style: boolean
  sound: boolean
}

// The four layers a look sends through `$.theme.set`, in the order they are
// tried, and what each one came to. `wont-paint` is the palette's alone.
type ThemeLayer = 'palette' | 'backdrop' | 'style' | 'sound'
type LayerVerdict = 'set' | 'off' | 'refused' | 'wont-paint'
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
  // Every layer for a look that was read; every layer `unreadable` for a look
  // file that was there but was not a look (reportUnusable).
  layers: {
    palette: LayerVerdict | 'unreadable'
    badge: BadgeLayer | 'unreadable'
    backdrop: LayerVerdict | 'unreadable'
    style: LayerVerdict | 'unreadable'
    sound: LayerVerdict | 'unreadable'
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

// The scene the Backdrop hook draws, built once per apply rather than per draw
// (the engine gives every hook run a time budget), and whether Desktop has asked
// for it at all in this session.
let scene: string | null = null
let backdropAsked = false

// The one timer that adds NOT_ASKED, set at session.attach and replaced by the
// next one, so the line is in the state file only while it is true.
let notAskedTimer: { cancel: () => void } | null = null
const NOT_ASKED_AFTER_MS = 10_000

// Names the scene among this mod's; the Backdrop hook reads it back as
// `e.props.scene` and draws only its own.
const SCENE_NAME = 'orbweaver-account'
const NOT_ASKED = 'backdrop accepted, but Desktop had not asked to draw it 10 s after session.attach'
let tempCounter = 0

// The same rule as Orbweaver's DesktopLookPaths.IsProfileId.
// Whether `value` can name a profile's state file, the same rule as
// Orbweaver's DesktopLookPaths.IsProfileId (a test runs both over one table).
// It exists to keep a path inside state/ and nothing else, so a folder name the
// system can hold always passes there. Refused everywhere: empty, `.` and
// `..`, a control character, either separator. Refused on Windows only:
// `: * ? " < > |` (and "C:x" would root the path) and a trailing space or dot,
// which Windows strips, so two ids would name one file.
export function isProfileId(value: unknown, windows: boolean): value is string {
  if (typeof value !== 'string' || value === '' || value === '.' || value === '..') {
    return false
  }
  // eslint-disable-next-line no-control-regex
  if (/[\u0000-\u001f\u007f-\u009f/\\]/.test(value)) {
    return false
  }

  return !windows || (!/[:*?"<>|]/.test(value) && !/[ .]$/.test(value))
}

// Whether a look path is a Windows one. Orbweaver hands the mod absolute
// paths, a drive or a UNC share there and a leading slash everywhere else, so
// the path says which rule its profile ids answer to.
export function isWindowsPath(path: string): boolean {
  return /^[A-Za-z]:[\\/]/.test(path) || path.startsWith('\\\\')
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
export function parseLook(text: string, windows = false): Look | null {
  const checked = checkLook(text, windows)

  return 'look' in checked ? checked.look : null
}

// A leading byte order mark is not part of the JSON. Orbweaver writes none,
// but the contract is a file other tools touch, and Windows PowerShell 5.1's
// `Set-Content -Encoding UTF8` writes one; JSON.parse refuses it, and the mod
// then went silent (CB-597, the PC proof).
export function withoutBom(text: string): string {
  return text.charCodeAt(0) === 0xfeff ? text.slice(1) : text
}

// The look, or why the text is not one, in words for the state file's problems.
export function checkLook(text: string, windows = false): { look: Look } | { reason: string } {
  let raw: unknown

  try {
    raw = JSON.parse(withoutBom(text))
  } catch {
    return { reason: 'the look file is not readable JSON' }
  }
  if (raw === null || typeof raw !== 'object' || Array.isArray(raw)) {
    return { reason: 'the look file is not a JSON object' }
  }
  const file = raw as Record<string, unknown>

  if (file.version !== 1) {
    return { reason: 'the look file is not look contract version 1' }
  }
  if (!isProfileId(file.profile, windows)) {
    return { reason: 'the look file names no usable profile id' }
  }
  const anchors = (file.anchors ?? {}) as Record<string, unknown>
  const layers = (file.layers !== null && typeof file.layers === 'object' ? file.layers : {}) as Record<string, unknown>

  const look: Look = {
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
    backdrop: switchOf(layers, 'backdrop', true),
    style: switchOf(layers, 'style', true),
    // Sound is the one layer off unless asked for, as the contract's defaults say.
    sound: switchOf(layers, 'sound', false),
  }

  return { look }
}

const PALETTE_LABEL = 'Orbweaver account'

// The id every palette makeColors builds carries: its source fixes it as
// "mod-theme" for every profile and every session. A test fails if a refreshed
// vendored generator ever changes it, since an empty palette under another id
// may not replace ours.
export const PALETTE_ID = 'mod-theme'

// The look's palette through Anthropic's generator. Any line saying Desktop
// won't paint it means Desktop would ignore the whole theme without a word, so
// the palette is withheld and the line reported instead. A colour the generator
// cannot use at all (it throws) is the same verdict for the same reason.
function paletteLabel(look: Look): string {
  return look.name === '' ? PALETTE_LABEL : look.name
}

// A palette that names no colours, under our palette's id and label. The app
// keeps the last palette it was given for this plugin and only another palette
// replaces it: a clear answers "no theme stood", a set that paints nothing is
// refused or leaves the tint, and an empty palette without the id was not
// measured to work (CB-598, measurements cb598ev2 to cb598ev6).
export function emptyPaletteFor(look: Look): ThemeColors {
  return { v: 1, id: PALETTE_ID, label: paletteLabel(look), inputs: {} } as unknown as ThemeColors
}

export function paletteFor(look: Look): { colors: ThemeColors | null; wontPaint: readonly string[] } {
  try {
    const made = makeColors({
      label: paletteLabel(look),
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

// One layer's part of the theme, or the reason it has none. A layer is built
// from the look file alone, so every rule about what a layer holds is pure and
// tested without an engine; only setting it needs one.
type Built = { slice: ThemeSetArgs } | { wontPaint: readonly string[] }

type LayerSpec = {
  key: ThemeLayer
  isOn: (look: Look) => boolean
  build: (look: Look) => Built
}

// The layers in the order a refusal is attributed in (see setLayers). Palette
// first, because everything after it reads palette names; style after backdrop,
// because a row over a scene needs a solid fill of its own. A layer not listed
// here is reported off.
const LAYERS: readonly LayerSpec[] = [
  {
    key: 'palette',
    isOn: look => look.palette,
    build: look => {
      const { colors, wontPaint } = paletteFor(look)

      return colors === null ? { wontPaint } : { slice: { colors } }
    },
  },
  {
    // A scene, drawn by the Backdrop hook below; the panels keep the app's
    // default frosted glass over it.
    key: 'backdrop',
    isOn: look => look.backdrop,
    build: () => ({ slice: { backdrop: { scene: SCENE_NAME } } }),
  },
  {
    // The conversation's rows: see style.ts.
    key: 'style',
    isOn: look => look.style,
    build: look => ({ slice: { style: styleFor(look.accent) } }),
  },
  {
    // One cue when a turn ends: see sound.ts.
    key: 'sound',
    isOn: look => look.sound,
    build: () => ({ slice: { sound: soundFor() } }),
  },
]

// What the look file asks for, before the engine is asked anything: the
// verdict of each layer that cannot be sent (switched off, or won't paint),
// and the slices of the ones that can, in table order.
export function planLayers(look: Look): {
  verdicts: Record<ThemeLayer, LayerVerdict>
  slices: readonly [ThemeLayer, ThemeSetArgs][]
  problems: readonly string[]
} {
  const verdicts: Record<ThemeLayer, LayerVerdict> = { palette: 'off', backdrop: 'off', style: 'off', sound: 'off' }
  const slices: [ThemeLayer, ThemeSetArgs][] = []
  const problems: string[] = []

  for (const layer of LAYERS) {
    if (!layer.isOn(look)) {
      continue
    }
    const built = layer.build(look)

    if ('wontPaint' in built) {
      verdicts[layer.key] = 'wont-paint'
      problems.push(...built.wontPaint)
    } else {
      slices.push([layer.key, built.slice])
    }
  }

  return { verdicts, slices, problems }
}

function merged(slices: readonly [ThemeLayer, ThemeSetArgs][]): ThemeSetArgs {
  return Object.assign({}, ...slices.map(([, slice]) => slice)) as ThemeSetArgs
}

async function optional<T>(run: () => Promise<T>): Promise<NonNullable<T> | null> {
  try {
    return (await run()) ?? null
  } catch {
    return null
  }
}

// The look file Orbweaver named in the launch environment, or null.
async function namedLook($: EngineInterface): Promise<string | null> {
  const path = await optional(() => $.env.get('ORBWEAVER_DESKTOP_LOOK'))

  return path === null || path === '' ? null : path
}

// The look at `path`; or, when the file is there but is not a look, the reason;
// or null when there is no file to read.
async function readLook(
  $: EngineInterface,
  path: string | null,
): Promise<{ path: string; look: Look } | { path: string; reason: string } | null> {
  if (path === null) {
    return null
  }
  const text = await optional(() => $.fs.read(path))

  if (typeof text !== 'string') {
    return null
  }
  const checked = checkLook(text, isWindowsPath(path))

  return 'look' in checked ? { path, look: checked.look } : { path, reason: checked.reason }
}

// The profile a look file is for, from its name (`<id>.json`), when the file
// itself cannot say: the contract names every look file that way.
export function profileFromLookPath(lookPath: string): string | null {
  const cut = Math.max(lookPath.lastIndexOf('/'), lookPath.lastIndexOf('\\'))
  const name = lookPath.slice(cut + 1)

  if (!name.endsWith('.json')) {
    return null
  }
  const id = name.slice(0, -'.json'.length)

  return isProfileId(id, isWindowsPath(lookPath)) ? id : null
}

async function readLogo($: EngineInterface, look: Look): Promise<string | null> {
  if (look.logo === null) {
    return null
  }
  const bytes = await optional(() => $.fs.read(look.logo as string, { as: 'bytes' }))

  return bytes !== null && typeof bytes === 'object' && bytes.base64.length <= LOGO_BASE64_LIMIT ? bytes.base64 : null
}

// How long the state write waits between refused renames: about a second and a
// half in all. On Windows a rename over a file someone holds open is refused
// (Orbweaver's reader opens it for a few hundred bytes, and a handle held for a
// 30 s step measured the state file never being rewritten, with no temp file
// left and no problems line: the catch below used to remove the temp and give
// up, so the state stayed stale for the whole session, and the palette reset
// keys off that state). The wait is the engine's own clock, `$.clock.sleep`.
const RENAME_RETRY_MS = [250, 500, 750] as const

async function writeState($: EngineInterface, lookPath: string, state: State): Promise<void> {
  const target = statePathFor(lookPath, state.profile)
  const text = JSON.stringify(state, null, 2) + '\n'

  tempCounter += 1
  const temp = `${target}.${tempCounter}-${Math.floor(Math.random() * 1e9)}.tmp`

  // Atomic for Orbweaver's reader: the whole file lands under a temporary name
  // and is moved over the old one in one step, so a reader never sees half.
  try {
    await $.fs.write(temp, text)
  } catch {
    await optional(() => $.fs.remove(temp))

    return
  }
  for (let attempt = 0; ; attempt += 1) {
    try {
      await $.fs.rename(temp, target)

      return
    } catch {
      // Refused: the target is held open. Wait and try again.
    }
    const wait = RENAME_RETRY_MS[attempt]

    if (wait === undefined) {
      break
    }
    await optional(() => $.clock.sleep(wait))
  }
  // Last resort: write the target where it stands. Orbweaver's reader opens it
  // shared for writing, so this is allowed even while it holds the file; a read
  // that lands mid-write sees a partial file, which the reader reports as
  // "perhaps still being written" and corrects on its next read. If this is
  // refused too, the write is given up as before.
  try {
    await $.fs.write(target, text)
  } catch {
    // Nothing more to try; the session goes on.
  }
  await optional(() => $.fs.remove(temp))
}

// Sends the slices, attributing any refusal to exactly one layer.
//
// `$.theme.set` names the whole theme and refuses it whole: a value out of
// range, or a build that does not know a layer, throws and sets nothing. So the
// first try is every slice at once, which is the only call when nothing is
// refused. If that throws, the slices are added back one at a time in table
// order, each kept if the engine takes it and reported refused if not. Each set
// replaces the last, so the last one that succeeded is the look that stands, and
// a refused layer never takes the ones before it down with it.
async function setLayers(
  $: EngineInterface,
  slices: readonly [ThemeLayer, ThemeSetArgs][],
): Promise<{ taken: ReadonlySet<ThemeLayer>; problems: readonly string[]; drawn: boolean | null }> {
  if (slices.length === 0) {
    return { taken: new Set(), problems: [], drawn: null }
  }
  try {
    const result = await $.theme.set(merged(slices))

    return { taken: new Set(slices.map(([key]) => key)), problems: [], drawn: result.isDrawn }
  } catch (error) {
    if (slices.length === 1) {
      return { taken: new Set(), problems: [`${slices[0]![0]} refused: ${String(error)}`], drawn: null }
    }
  }

  const taken = new Set<ThemeLayer>()
  const problems: string[] = []
  const standing: [ThemeLayer, ThemeSetArgs][] = []
  let drawn: boolean | null = null

  for (const entry of slices) {
    try {
      const result = await $.theme.set(merged([...standing, entry]))

      standing.push(entry)
      taken.add(entry[0])
      drawn = result.isDrawn
    } catch (error) {
      problems.push(`${entry[0]} refused: ${String(error)}`)
    }
  }

  return { taken, problems, drawn }
}

// The palette verdict the state file last written for this profile says: `set`
// when our palette was standing, null for no file, a file that is not a state,
// or any other verdict.
async function previousPaletteWasSet($: EngineInterface, lookPath: string, profile: string): Promise<boolean> {
  const text = await optional(() => $.fs.read(statePathFor(lookPath, profile)))

  if (typeof text !== 'string') {
    return false
  }
  try {
    const layers = (JSON.parse(withoutBom(text)) as { layers?: { palette?: unknown } | null }).layers

    return layers !== null && typeof layers === 'object' && layers.palette === 'set'
  } catch {
    return false
  }
}

// A palette outlives the session that set it: the app keeps the last one it was
// given for this plugin, and only another palette replaces it. So when this run
// does not set ours (the layer is off, or the generator says it will not paint)
// and the profile's previous state file, the one this mod wrote, says our
// palette was `set`, the mod sends an empty palette, once. The state then
// written says palette `off`, so the next session finds nothing standing and
// does not send it again. The mod never calls `$.theme.clear()`: the engine's
// reference warns it wipes whatever theme stands whichever plugin set it, and
// measured here it answered "no theme stood" while the app went on painting the
// old palette. The reset is the person's own ask (they switched the palette
// off in Orbweaver) carried out once, never at a start with nothing of ours
// standing. A terminal session, a missing or unusable look file and a profile
// not in the index never reach it.
async function shouldResetPalette(
  $: EngineInterface,
  lookPath: string,
  look: Look,
  slices: readonly [ThemeLayer, ThemeSetArgs][],
): Promise<boolean> {
  return !slices.some(([key]) => key === 'palette') && (await previousPaletteWasSet($, lookPath, look.profile))
}

async function apply($: EngineInterface, lookPath: string | null): Promise<void> {
  badge = null
  written = null
  scene = null

  const found = await readLook($, lookPath)

  if (found === null) {
    return
  }
  if ('reason' in found) {
    await reportUnusable($, found.path, found.reason)

    return
  }
  const { path, look } = found
  const plan = planLayers(look)
  const reset = await shouldResetPalette($, path, look, plan.slices)
  const slices: [ThemeLayer, ThemeSetArgs][] = reset
    ? [['palette', { colors: emptyPaletteFor(look) }], ...plan.slices]
    : [...plan.slices]
  const sent = await setLayers($, slices)
  const verdicts = { ...plan.verdicts }

  for (const [key] of plan.slices) {
    verdicts[key] = sent.taken.has(key) ? 'set' : 'refused'
  }
  const resetFailed = reset && (!sent.taken.has('palette') || sent.drawn === false)

  if (look.badge) {
    badge = { look, logo: await readLogo($, look) }
  }

  const problems = [
    ...plan.problems,
    ...sent.problems.map(line => (reset && line.startsWith('palette refused:') ? line.replace('palette refused:', 'palette reset refused:') : line)),
  ]

  if (resetFailed && sent.taken.has('palette')) {
    problems.push('palette reset not drawn: the engine took the empty palette but reported no client drawing it')
  }

  if (verdicts.backdrop === 'set') {
    scene = sceneFor(look.accent, look.initials)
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
    drawn: sent.drawn ?? surfaces.some(surface => surface === 'desktop' || surface === 'mobile'),
    layers: {
      // A reset that did not take leaves our palette standing, and the state
      // says so, which is what makes the next session try again.
      palette: resetFailed ? 'set' : verdicts.palette,
      badge: !look.badge ? 'off' : badgeDrawn ? 'drawn' : 'not-asked',
      backdrop: verdicts.backdrop,
      style: verdicts.style,
      sound: verdicts.sound,
    },
    problems,
  }

  if (!state.drawn && (await standsDrawn($, path, state))) {
    // A session nothing draws for (a `claude` run inside a Desktop session
    // inherits ORBWEAVER_DESKTOP_LOOK too) keeps the theme to itself and leaves
    // the drawn reading where it is.
    return
  }
  await writeState($, path, state)
  written = { path, state }
}

// A look file that was named or found but is not a look sets nothing, and says
// so: without a state file Orbweaver would read "waiting for a session" for
// ever. Every layer `unreadable` and one `look file unusable: <reason>` line
// (contract v1 addendum): not `refused`, which Orbweaver reads as "this app
// cannot take a look", when the app was never asked. The profile comes from
// the file's name; the reason is one of checkLook's fixed phrases, never the
// file's content or a path. Reached only where a
// desktop or mobile surface is attached, like every state write, so its
// `drawn` is that attachment, as apply's is when no theme was sent.
async function reportUnusable($: EngineInterface, path: string, reason: string): Promise<void> {
  const profile = profileFromLookPath(path)

  if (profile === null) {
    return
  }
  const surfaces = (await optional(() => $.session.surfaces())) ?? []
  const version = await optional(() => $.session.version())
  const appVersion = await optional(() => $.env.get('CLAUDE_CODE_DESKTOP_APP_VERSION'))
  const state: State = {
    version: 1,
    profile,
    at: new Date().toISOString(),
    appVersion: appVersion === null || appVersion === '' ? null : appVersion,
    engineVersion: version?.version ?? null,
    surfaces,
    drawn: surfaces.some(surface => surface === 'desktop' || surface === 'mobile'),
    layers: { palette: 'unreadable', badge: 'unreadable', backdrop: 'unreadable', style: 'unreadable', sound: 'unreadable' },
    problems: [`look file unusable: ${reason}`],
  }

  await writeState($, path, state)
}

// Whether the state file already says this look is drawn, by the same app
// version. A reading from a session that is not drawn is worse than that one
// and never replaces it (CB-597).
async function standsDrawn($: EngineInterface, lookPath: string, state: State): Promise<boolean> {
  const text = await optional(() => $.fs.read(statePathFor(lookPath, state.profile)))

  if (typeof text !== 'string') {
    return false
  }
  try {
    const standing = JSON.parse(text) as { drawn?: unknown; appVersion?: unknown }

    return standing.drawn === true && standing.appVersion === state.appVersion
  } catch {
    return false
  }
}

// Rewrites the last state file with the badge drawn, once, from the render
// hook. writeState swallows a failure, so the badge still draws.
async function markBadgeDrawn($: EngineInterface): Promise<void> {
  if (written === null || written.state.layers.badge !== 'not-asked') {
    return
  }
  await rewriteState($, state => ({ ...state, layers: { ...state.layers, badge: 'drawn' } }))
}

// Rewrites the last state file with one change and a fresh `at`.
async function rewriteState($: EngineInterface, change: (state: State) => State): Promise<void> {
  if (written === null) {
    return
  }
  const state: State = { ...change(written.state), at: new Date().toISOString() }

  written = { path: written.path, state }
  await writeState($, written.path, state)
}

// Desktop can leave blank a scene the engine accepted, and says so only in its
// own log. So once a client has attached, a scene Desktop has still not asked
// to draw 10 s later is worth a line in problems (not a layer value); the first
// draw takes the line out again. Measured on 20.3155.1 (CB-597): the attach
// comes about 0.14 s after session.start, before the ask, so a check at the
// attach itself would report a scene that is about to draw.
function watchForBackdrop($: EngineInterface): void {
  notAskedTimer?.cancel()
  notAskedTimer = null
  if (scene === null || backdropAsked) {
    return
  }
  notAskedTimer = $.clock.after(NOT_ASKED_AFTER_MS, () => {
    notAskedTimer = null
    if (!backdropAsked && written !== null && !written.state.problems.includes(NOT_ASKED)) {
      void rewriteState($, state => ({ ...state, problems: [...state.problems, NOT_ASKED] }))
    }
  })
}

async function settle($: EngineInterface, path: string | null): Promise<void> {
  try {
    await apply($, path)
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

// ---- CB-597: the look of a profile Orbweaver did not launch ----
//
// Installed at user scope, the mod also runs in a Claude Desktop started from
// the Dock or a login item, with no ORBWEAVER_DESKTOP_LOOK. There it finds its
// profile through Orbweaver's index.json and this session's per-chat record
// (resolve.ts). The lookup never holds a hook open: the hook only schedules it,
// the first attempt runs at once on a timer, and the rest retry every 250 ms
// for 12 s in all, three times the record's delay as first measured (CB-597
// measured 2 to 10 ms since, on 20.3155.1). A session the desktop app did not
// start is decided in the hook from two variables, without a timer or a file.
//
// Those two variables are inherited, so a `claude` run from inside a Desktop
// session (its shell tool, a terminal it opened) carries them too, and QA
// measured such a run setting the look and writing state. What only the session
// Desktop itself spawned has is Desktop attached to it: the roster from
// $.session.surfaces() gains `desktop` (or `mobile`, the phone) at
// session.attach, and stage 1's Desktop sessions recorded exactly ['desktop'],
// while the documented answer for a `-p` run is empty and a terminal session's
// is ['terminal']. So a look found by the lookup is applied only once a surface
// that draws looks is attached; until then nothing is set and nothing is
// written, and an attach that brings one applies it. A nested run never gets
// one, so it never writes.
//
// One lookup at a time: an attach that arrives while one is in flight joins it
// instead of starting a second chain, so there is one initial state write.

const RESOLVE_STEP_MS = 250
const RESOLVE_WINDOW_MS = 12_000

// The look file the lookup found, kept for the next attach so it is not looked
// up twice, and the one lookup in flight.
let resolvedPath: string | null = null
let inFlight: { attached: boolean } | null = null

type Lookup = { host: string; directory: string }

// What the lookup needs, or null outside a Desktop-started session.
async function lookupFor($: EngineInterface): Promise<Lookup | null> {
  const appVersion = await optional(() => $.env.get('CLAUDE_CODE_DESKTOP_APP_VERSION'))
  const host = await optional(() => $.env.get('CLAUDE_CODE_HOST_SESSION_ID'))

  if (appVersion === null || appVersion === '' || host === null || host === '') {
    return null
  }
  const directory = dataDirectoryFor(
    await optional(() => $.env.get('ORBWEAVER_SETTINGS_DIR')),
    await optional(() => $.env.get('APPDATA')),
    await optional(() => $.env.get('HOME')),
  )

  return directory === null ? null : { host, directory }
}

async function indexEntries($: EngineInterface, directory: string): Promise<IndexEntry[] | null> {
  const text = await optional(() => $.fs.read(joinPath(directory, 'desktop-look', 'index.json')))

  return typeof text === 'string' ? parseIndex(text) : null
}

// Whether Desktop (or the phone) is attached: the one thing a nested run lacks.
// `joining` is the surface of the attach being handled, which the roster may
// not list until the event has passed on.
async function desktopAttached($: EngineInterface, joining: RenderSurface | null = null): Promise<boolean> {
  const surfaces = (await optional(() => $.session.surfaces())) ?? []

  return [...surfaces, joining].some(surface => surface === 'desktop' || surface === 'mobile')
}

// Applies a found look where Desktop draws it, with the backdrop watch an
// attach would have started; anywhere else, nothing.
async function settleFound($: EngineInterface, path: string, attached: boolean): Promise<void> {
  if (!(await desktopAttached($))) {
    return
  }
  await settle($, path)
  if (attached) {
    watchForBackdrop($)
  }
}

function startLookup($: EngineInterface, lookup: Lookup, attached: boolean): void {
  const run = { attached }
  let entries: IndexEntry[] | null = null
  let attempts = 0

  inFlight = run
  const attempt = async (): Promise<void> => {
    attempts += 1
    entries ??= await indexEntries($, lookup.directory)
    if (entries === null || entries.length === 0) {
      inFlight = null
      return
    }
    const entry = await findEntry($, entries, lookup.host)

    if (entry !== null) {
      resolvedPath = entry.look
      inFlight = null
      await settleFound($, entry.look, run.attached)
      return
    }
    if (attempts * RESOLVE_STEP_MS <= RESOLVE_WINDOW_MS) {
      $.clock.after(RESOLVE_STEP_MS, () => void attempt())
    } else {
      inFlight = null
    }
  }

  $.clock.after(0, () => void attempt())
}

// What a session event does: with a named look, apply it before passing the
// event on, as CB-594 does; without one, pass it on first and look the
// profile up behind it.
async function onSessionEvent<T>(
  $: EngineInterface,
  event: 'session.start' | 'session.attach',
  pass: () => Promise<T>,
  joining: RenderSurface | null = null,
): Promise<T> {
  const named = await namedLook($)

  if (named !== null) {
    // Named by the launch, applied before the event passes, as CB-594 does,
    // but only where Desktop (or the phone) is attached: a `claude` run inside
    // a Desktop Orbweaver launched inherits the variable and must set nothing.
    // At session.start nothing is attached yet; the attach brings it.
    if (await desktopAttached($, joining)) {
      await settle($, named)
      if (event === 'session.attach') {
        watchForBackdrop($)
      }
    }

    return pass()
  }
  const result = await pass()
  const attached = event === 'session.attach'

  if (resolvedPath !== null) {
    await settleFound($, resolvedPath, attached)
  } else if (inFlight !== null) {
    inFlight.attached ||= attached
  } else {
    const lookup = await lookupFor($)

    if (lookup !== null) {
      startLookup($, lookup, attached)
    }
  }

  return result
}

export const register: Register = on => {
  on('session.start', async ($, e, next) => onSessionEvent($, 'session.start', () => next(e)))
  on('session.attach', async ($, e, next) => onSessionEvent($, 'session.attach', () => next(e), e.surface))
  on('ui.render', { component: 'Backdrop' }, async ($, e, next) => {
    if (scene === null || e.props.scene !== SCENE_NAME || (e.surface !== 'desktop' && e.surface !== 'mobile')) {
      return next(e)
    }
    if (!backdropAsked) {
      backdropAsked = true
      notAskedTimer?.cancel()
      notAskedTimer = null
      await rewriteState($, state => ({ ...state, problems: state.problems.filter(line => line !== NOT_ASKED) }))
    }

    const { Svg } = $.ui.resolve(e)

    return <Svg source={scene} alt="Soft discs in the account colour, drifting slowly, with its initials in the corner" />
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
