# Vortex Arena logo and icon variations

Twenty heavier versions of the Vortex Arena mark, made because the old icon looked thin at small sizes.
**V01 Bold was chosen and is now the shipped icon** (`branding/`); the other nineteen are kept as a record.
Start with `overview.png`: it shows every
variation large, at true 48/32/24/16 px on a dark and a light taskbar, and with the 24 and 16 px frames enlarged.

## Why the old icon looked thin

- Only about 19% of the 16 px icon was bright blade; the rest was dark tile and hollow centre (`coverage.csv`).
- Each blade narrowed to a needle point, and the points faded out below about 48 px.
- The blue darkened toward the outer edge (`#1875af`), exactly where the blades were widest.
- The mark kept a 12 to 18% margin inside the tile, so it was drawn smaller than it needed to be.

## What every variation changes

- Thicker blades, a smaller hollow and a smaller margin.
- A brighter blue at the rim.
- **A separate small cut for 16, 24 and 32 px** (`icon-small.svg`): wider channels between blades and flat
  colour, because thin channels and gradients blur into mush at those sizes.

## Files in each folder

The twenty `V…` folders are generated and git-ignored, so a fresh clone does not have them. Run **Rebuild** below first.

| File | Use |
| --- | --- |
| `vortex-arena.ico`, `vortex-arena-1024.png`, `vortex-arena-emblem.svg` | Same names as in `branding/` |
| `icon.svg`, `icon-small.svg` | Vector sources for the large and small cuts |
| `brand-studio-settings.json` | Large cut only. Load with **Import** in VortexBranding's Brand Studio. Absent where the design needs more than one layer (V09, V11, V14, V15, V18, V19, V20) |

## Try one

Copy the three `vortex-arena*` files from a folder over the ones in `branding/`, then export or run the game.
`git checkout -- branding` puts the shipped art back. Do not commit a hand copy: `branding/brand-lock.json`
records a hash of each file. To adopt a winner, change `tools/rebrand/spec/brand.json` and the per-size
`params` in `tools/rebrand/targets/vortex-arena.json` in VortexBranding, then run `vxbrand apply`, which also
rebuilds the macOS `.icns` and the `darkplaces-icon*` files.

## Rebuild

Needs a VortexBranding checkout with `npm ci` done in `tools/rebrand`, and Python with Pillow.

```bash
node planning/logo-variations/generate.mjs [path-to-VortexBranding]
python planning/logo-variations/sheet.py
```

## Backgrounds

`backgrounds/` holds 22 backgrounds for the chosen Bold blades (`B01` to `B22`), plus the plain dark tile it had before as
`B00` for comparison. **B05 Inset Line was chosen and is now the shipped icon.** At 32 px and under the line is
dropped, so those sizes look the same as `B00`.

- `backgrounds/overview.png`: every background, large.
- `backgrounds/places.png`: all of them side by side on taskbars, title bars, wallpapers, a round chat avatar and a dock,
  at the exact pixel sizes those places use.
- `backgrounds/B…/places.png`: one background across a mock desktop, browser, chat, dock, game library and web page.

The `B…` folders are generated and git-ignored. To rebuild them (about a minute):

```bash
node planning/logo-variations/backgrounds/generate.mjs ../VortexBranding
node planning/logo-variations/backgrounds/places.mjs    # needs Chrome or Edge; $CHROME overrides
```
