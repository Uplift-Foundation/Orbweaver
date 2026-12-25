import type { ThemeStyle } from 'claude-code'

// How the account's conversation rows look in Claude Desktop (CB-596): the
// `style` layer of the look, built from the accent alone. Pure, so a Settings
// preview can be handed the same rules the app is.
//
// What it does, part by part (every value inside the ranges ThemeStyle states,
// pinned by the mod's tests):
// - Text and Heading: a slightly airier reading size and a semibold heading.
//   No colour and no font family, so the palette and the person's own font
//   choice and accessibility settings still decide those.
// - UserMessage: the person's bubble in the raw accent with no text colour, so
//   the app turns the words black or white to suit it, which keeps them
//   readable for any accent a profile can have.
// - AssistantMessage and ToolUse: palette names, so they follow light and dark
//   and read whatever palette stands (the account's, or the app's own if the
//   palette layer was refused).
//
// Every box has a solid backgroundColor. Over a backdrop scene any colour can
// lie behind a row, and the app draws a rule whose words are under 3:1 on what
// lies behind them in its own colours, without telling the mod. A solid fill
// under the words is what keeps the rule drawn.
export function styleFor(accent: string): ThemeStyle {
  const isHex = /^#[0-9a-fA-F]{6}$/.test(accent)

  return {
    Text: { fontSize: 15, lineHeight: 24 },
    Heading: { fontWeight: 'semibold', fontSize: 19, lineHeight: 26 },
    // A look file whose accent is not a colour still gets a bubble: the
    // palette's own accent fill, with the palette's text for it.
    UserMessage: isHex
      ? { backgroundColor: accent as `#${string}`, radius: 14, paddingX: 14, paddingY: 10 }
      : { backgroundColor: 'fill-accent', color: 'on-accent', radius: 14, paddingX: 14, paddingY: 10 },
    AssistantMessage: {
      backgroundColor: 'surface-1',
      color: 'text-primary',
      borderColor: 'border-accent',
      borderWidth: 1,
      radius: 12,
      padding: 12,
    },
    ToolUse: { backgroundColor: 'surface-2', color: 'text-secondary', radius: 8, paddingX: 8, paddingY: 4 },
  }
}
