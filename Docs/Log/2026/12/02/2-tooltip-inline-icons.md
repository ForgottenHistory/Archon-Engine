# Tooltip inline icons and line rows

**Date:** 2026-12-02
**Area:** Engine (`Utils.Tooltips`, `Utils.TooltipLayer`)

## What

Tooltips can show pictures inside the text: a game's `Tooltips.Format` puts `Tooltips.IconMark(name)` (the name
between the private-use characters `IconStart` and `IconEnd`) where its markup names an icon, and `Tooltips.Icon(name)`
gives the texture. The layer draws text with icons, or with several lines, as a row per line (`archon-tooltip-row`)
of text runs (`archon-tooltip-text`) and images (`archon-tooltip-icon`) inside the box (`archon-tooltip` plus the
game's class). One line of plain text is still a single label.

`TooltipLayer.Label` is no longer the styled element: `TooltipLayer.Box` is. Games style the box (background,
padding, width, inherited font and colour) and may style the runs (their margins set the line spacing).

## Why

Strategy game tooltips are full of small icons: ticks and crosses on requirement lines, a currency icon in a cost.
A UI Toolkit label can't show a texture in its text without a sprite asset made in the editor, and the pictures
come from game data at runtime.

## Decisions

- **Rows of labels and images.** Each line is a flex row; a run shrinks and wraps inside itself beside the icon
  before it, and an icon stays on the first line of its run. Rows are aligned to the top.
- **Colour tags carried over icons.** A run's open `<color>` tags are reopened in the next run, so a colour that spans
  an icon survives the split.
- **Edge spaces kept.** A label drops the spaces at its ends, so a run's leading and trailing spaces (indentation,
  the gap before an icon) become no-break spaces.
- **Line spacing through the stylesheet.** UI Toolkit has no line height; with a line per row, the runs' vertical
  margins (negative to close up) set it. Without a game stylesheet runs and rows have no margins.
- **Icons do not push lines apart.** An icon taller than the font gets negative vertical margins of half the
  difference.

## Tried and dropped: bitmap fonts

A loader for BMFont bitmap fonts (a `FontAsset` built from the `.fnt` glyph table and its page, render mode COLOR)
built fine, but the Advanced Text Generator (the default text backend since Unity 6.x) refuses static font assets:
"Advanced text system cannot use static font asset ... See migration guidance". Bitmap fonts are not usable for UI
Toolkit text under ATG. A game that wants such a look needs a TTF/OTF of the font.
