import type { ThemeSound } from 'claude-code'

// The account look's sound (CB-596): one short cue when Claude finishes a turn,
// and nothing else. No ambience, nothing for send, tool, ask or click, so a
// whole day beside it costs one soft two-note bell per reply.
//
// It is off unless the look file's `layers.sound` is true, and even then the
// desktop app plays it only after the person presses the speaker in the
// session's title bar; the mod is never told whether it played. The `done` cue
// is the deterministic one to check by ear: a one-word turn ends with it.
//
// Every value is inside ThemeSound's ranges, pinned by the mod's tests, and
// kept cheap (two notes, a short release, no reverb), since the engine refuses
// a sound that is too costly to work out.
export function soundFor(): ThemeSound {
  return {
    cues: {
      done: {
        layers: [{ wave: 'bell', notes: ['E5', 'G5'], step: 0.12, gain: 0.35, attack: 0.005, release: 0.6 }],
      },
    },
  }
}
