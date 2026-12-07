# The AccessDesk system

AccessDesk is a governance console: people ask for time-bound access, someone approves it, someone
certifies it, and every one of those moves is written to a hash chain. The interface has one job,
which is to make a single record and its consequences legible, then get out of the way.

This document states the system and what it refuses. `src/styles/tokens.css` is the source of truth
for every value named here; if a value is not on that page it does not belong in the product.

## The one idea

A governance screen is a ledger, not a dashboard. One number carries the page. Records are rows
separated by hairlines, with the figure that matters right-aligned in a fixed column and a dotted
leader running to it. There is one record open at a time, read in a panel beside the list, and the
panel closes with the audit chain and the seal.

Nothing on the page is a box around a fact. Hierarchy comes from type size, weight and space, not
from borders, fills or shadows.

## Colour

Six surfaces, four inks, three accents. Each accent means exactly one thing:

| Token | Meaning |
| --- | --- |
| `--verified` | the chain is intact, the access is live |
| `--conflict` | separation of duties, a rejection, a breach |
| `--expiring` | a grant or a campaign running out |

There is no fourth accent, no brand colour, and no gradient. A colour that appears without one of
those meanings is a bug. The ground is near-black (`#080b0c`); the panel sits one step above it
(`#0b0f11`) so the eye can tell the record from the list without a border.

## Type

Two families, both served from this origin as subsetted woff2:

- **Instrument Sans** for language: titles, rows, body, form fields.
- **Martian Mono** for data and keys: figures, dates, identifiers, key hints, micro labels. Never
  for a sentence.

Seven steps, each with a job it does not share: `8.5px` micro labels, `10px` keys and units,
`11.5px` marginalia, `12.5px` body, `14px` a row's name, `19px` page title, `26px` the one display
figure on a page. All figures are tabular, so a column of numbers stays a column.

## Space and rule

A 4px grid in seven steps. Hairlines are `1px` at `--rule`, and `--rule-strong` where a rule
separates rather than divides. Rows are separated by a single hairline and nothing else: no zebra,
no row borders on all four sides, no cell padding that reads as a table. Running text never exceeds
`62ch`.

## Motion

CSS only. Three durations with one meaning each: `110ms` for hover and focus, `180ms` for a row
arriving or a panel swapping, `420ms` for the seal. Two curves, both easing out. Everything that
moves is arriving, committing, or moving focus. `prefers-reduced-motion` removes the movement and
keeps the state change.

## Focus and keys

One ring, `2px` in `--verified`, offset `2px`, never removed and never replaced by a colour change.
The command bar is the only chrome and it is fully keyboard operable: `j`/`k` move, `enter` opens,
`/` filters, `?` shows the keys, `cmd-k` focuses the bar. Every row prints the key that opens it, so
the keyboard is discoverable rather than documented somewhere else.

## What it refuses

- **Cards.** No rounded containers grouping a fact. A fact is a line.
- **Stat tiles.** The scope line carries four counts as one ledger line, not four boxes.
- **A sidebar.** The command bar replaces navigation chrome; the scope rail under it is a line, not
  a panel.
- **Shadows and gradients.** Depth is a surface step, never a blur.
- **Icon soup.** No icon font, no icon set. Where a symbol earns its place it is a character
  (`⏎`, `→`), not an illustration.
- **Spinners.** Loading is a designed skeleton in the page's own rhythm, including for route
  chunks.
- **Reading in modals.** A record is read in the panel beside its list. Modals are only for
  committing a decision, and they carry the decision's consequences.
- **Tooltips for load-bearing facts.** If a number changes a decision, it is on the page.
- **A CDN for type.** Fonts are in the bundle; the CSP names no font host.
- **Third-party UI kits and chart libraries.** The product shipped with Tailwind, `lucide-react`
  and `recharts`; all three are gone. Utilities that are half-used are worse than CSS Modules that
  are fully used.
- **A light theme, for now.** The console is single-ground dark because it is read in long sittings
  next to logs and terminals. That is a deliberate cost: it needs a second token layer before it
  can be offered to anyone who cannot read light-on-dark, and that work is not done.

## Where it lives

- `src/styles/tokens.css`: every value.
- `src/styles/global.css`: font faces, reset, focus ring, reduced motion.
- `src/styles/ui.module.css`: the primitives (rows, panels, leaders, keys, forms, dialog).
- `src/shell/`: the command bar, the scope rail, the key hint row, the list keys.
- `src/pages/*.module.css`: only what a single screen adds to the primitives.
