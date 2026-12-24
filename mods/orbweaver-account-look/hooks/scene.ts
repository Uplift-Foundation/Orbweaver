// The account's backdrop scene (CB-595): one SVG string from an accent colour
// and the account's initials. Nothing else goes in, and nothing here reads the
// engine, the disk or the clock, so the same two inputs always give the same
// bytes.
//
// FOR WHOEVER PREVIEWS IT (CB-598, Settings). This module is the whole scene:
// call `sceneFor(accent, initials)` and you have exactly what the mod hands
// Claude Desktop for that profile, so a preview drawn from it cannot drift from
// what the app draws. The accent is the look file's `accent` (six-digit hex),
// the initials its `initials`. An accent that is not six-digit hex gives the
// neutral slate scene rather than throwing, and initials are escaped for XML,
// so any look file's values are safe to pass.
//
// What the scene is: a 1600 by 1000 field (cropped to fill any window with
// `xMidYMid slice`) holding three large soft discs in the accent colour, one
// high on the left, one low on the right and a smaller one high on the right,
// each drifting about ninety points over 48 to 64 seconds. The initials sit as
// a large faint monogram pinned to the top-right corner, still. Nothing sits in
// the middle, where the conversation's words are, or along the foot, where the
// message box is. In dark mode the discs and monogram are a little stronger,
// since the same opacity reads weaker on a dark page.
//
// What a preview has to know about drawing it: the discs' resting places and
// opacities are written in the markup itself, and the motion is CSS inside the
// SVG's own <style>. A renderer that ignores the style (or a person who asked
// for reduced motion, for whom Desktop takes the animation out) gets the still
// scene, which is designed to look finished. The monogram is a <text> in the
// generic sans-serif family, not an embedded font, so its glyphs are whatever
// sans-serif the renderer has.
//
// The engine's rules it keeps, each pinned by the mod's tests: pure vector (no
// <image>, no embedded font), every attribute value quoted, no comments, a few
// levels of tags and no patterns, masks or filters, and a length a small
// fraction of the 55,000 characters that a scene with CSS should stay under
// once Desktop rewrites it.

const VIEW_WIDTH = 1600
const VIEW_HEIGHT = 1000

// Slate, for an accent that is not a colour: the default profile's own.
export const NEUTRAL_ACCENT = '#64748B'

function escapeXml(text: string): string {
  return text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&apos;')
}

// The monogram can be dropped in one line. It is a <text> in the generic
// sans-serif family, which the engine's rules allow (they ban embedded fonts,
// not text), but no Desktop has been seen drawing one yet. If a live run shows
// a scene with text refused or left blank, set this to false and the scene is
// the three discs alone.
export const DRAW_MONOGRAM = true

// The look file's writer guarantees one or two graphemes, so the initials are
// drawn exactly as written. Empty, or longer than any two graphemes plausibly
// are (8 UTF-16 units), draws no monogram rather than a word in the corner.
const MONOGRAM_MAX_UNITS = 8

function monogramOf(initials: string): string {
  return DRAW_MONOGRAM && initials.length > 0 && initials.length <= MONOGRAM_MAX_UNITS ? initials : ''
}

export function sceneFor(accent: string, initials: string): string {
  const colour = /^#[0-9a-fA-F]{6}$/.test(accent) ? accent.toLowerCase() : NEUTRAL_ACCENT.toLowerCase()
  const monogram = monogramOf(initials)

  const parts = [
    `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${VIEW_WIDTH} ${VIEW_HEIGHT}" preserveAspectRatio="xMidYMid slice">`,
    '<style>',
    '.a{animation:drift 48s ease-in-out infinite alternate}',
    '.b{animation:drift 64s ease-in-out infinite alternate-reverse}',
    '.c{animation:drift 56s ease-in-out infinite alternate}',
    '@keyframes drift{from{transform:translate(0px,0px)}to{transform:translate(90px,-60px)}}',
    '@media (prefers-color-scheme: dark){.d{opacity:0.24}.m{opacity:0.12}}',
    '</style>',
    `<circle class="a d" cx="320" cy="260" r="340" fill="${colour}" opacity="0.18"></circle>`,
    `<circle class="b d" cx="1280" cy="780" r="420" fill="${colour}" opacity="0.13"></circle>`,
    `<circle class="c d" cx="1200" cy="170" r="180" fill="${colour}" opacity="0.10"></circle>`,
  ]

  if (monogram !== '') {
    // Pinned to the top-right corner whatever the window's shape, by a nested
    // viewport that meets rather than slices.
    parts.push(
      `<svg x="0" y="0" width="${VIEW_WIDTH}" height="${VIEW_HEIGHT}" viewBox="0 0 400 240" preserveAspectRatio="xMaxYMin meet">`,
      `<text class="m" x="360" y="170" text-anchor="end" font-family="sans-serif" font-weight="700" font-size="150" fill="${colour}" opacity="0.08">${escapeXml(monogram)}</text>`,
      '</svg>',
    )
  }
  parts.push('</svg>')

  return parts.join('')
}
