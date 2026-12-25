import type { EngineInterface } from 'claude-code'

// CB-597: which profile started this session, when Orbweaver did not say so.
//
// A Claude Desktop launched from the Dock, a login item or a deep link carries
// no ORBWEAVER_DESKTOP_LOOK, so the mod, installed at user scope, has to work
// out which of Orbweaver's profiles it is running in. Every Desktop-started
// session has a per-chat record, `<userData>/claude-code-sessions/<a>/<b>/
// <CLAUDE_CODE_HOST_SESSION_ID>.json`, in the profile that started it, and
// Orbweaver's index.json lists each profile's userData beside its look file. So
// the profile is the one whose session store holds this session's record.
//
// The folder names under a session store (<a>, <b>) are an account's and an
// organisation's ids. They are held only long enough to test whether a file
// exists, and are never stored, logged or written anywhere.

export type IndexEntry = { id: string; userData: string; look: string }

// index.json's text to its entries, dropping any that is not three non-empty
// strings; null when the file is not a version 1 index at all.
export function parseIndex(text: string): IndexEntry[] | null {
  let raw: unknown

  try {
    // A leading byte order mark is not JSON (see withoutBom in register.tsx).
    raw = JSON.parse(text.charCodeAt(0) === 0xfeff ? text.slice(1) : text)
  } catch {
    return null
  }
  if (raw === null || typeof raw !== 'object' || (raw as Record<string, unknown>).version !== 1) {
    return null
  }
  const profiles = (raw as Record<string, unknown>).profiles

  if (!Array.isArray(profiles)) {
    return null
  }

  return profiles.filter(
    (entry): entry is IndexEntry =>
      entry !== null &&
      typeof entry === 'object' &&
      [entry.id, entry.userData, entry.look].every(value => typeof value === 'string' && value !== ''),
  )
}

// Joins with the separator the base path already uses, as statePathFor does.
export function joinPath(base: string, ...parts: string[]): string {
  const separator = base.includes('\\') && !base.includes('/') ? '\\' : '/'
  const trimmed = base.endsWith(separator) ? base.slice(0, -1) : base

  return [trimmed, ...parts].join(separator)
}

// Orbweaver's data directory as OrbweaverSettings.Directory names it: the
// ORBWEAVER_SETTINGS_DIR override, else ApplicationData/Orbweaver, which is
// %APPDATA% on Windows and ~/Library/Application Support on macOS.
export function dataDirectoryFor(override: string | null, appData: string | null, home: string | null): string | null {
  if (override !== null && override !== '') {
    return override
  }
  if (appData !== null && appData !== '') {
    return joinPath(appData, 'Orbweaver')
  }
  if (home !== null && home !== '') {
    return joinPath(home, 'Library', 'Application Support', 'Orbweaver')
  }

  return null
}

async function quietly<T>(run: () => Promise<T>): Promise<T | null> {
  try {
    return await run()
  } catch {
    return null
  }
}

// Whether `userData`'s session store holds `<host>.json` two levels down.
export async function holdsRecord($: EngineInterface, userData: string, host: string): Promise<boolean> {
  const store = joinPath(userData, 'claude-code-sessions')
  const accounts = (await quietly(() => $.fs.list(store))) ?? []

  for (const account of accounts) {
    if (account.kind !== 'dir') continue
    const orgs = (await quietly(() => $.fs.list(joinPath(store, account.name)))) ?? []

    for (const org of orgs) {
      if (org.kind !== 'dir') continue
      if ((await quietly(() => $.fs.exists(joinPath(store, account.name, org.name, `${host}.json`)))) === true) {
        return true
      }
    }
  }

  return false
}

// The first index entry whose session store holds this session's record, once.
export async function findEntry($: EngineInterface, entries: readonly IndexEntry[], host: string): Promise<IndexEntry | null> {
  for (const entry of entries) {
    if (await holdsRecord($, entry.userData, host)) {
      return entry
    }
  }

  return null
}
