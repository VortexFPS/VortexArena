# Menu and HUD directions, December 2026

## Current direction: Breakwater II, smaller (`bw3`)

The third round's controls were too large, like a phone game. The menu was redrawn at three smaller sizes. Open
`gallery.html`; it starts on the chosen one.

| Size | Share of the third round | Room for servers in the list | Files |
|---|---|---|---|
| Large | 85% | about 20 (was 12) | `renders/bw3L-*` |
| **Medium** (chosen) | 75% | about 24 | `renders/bw3-*` |
| Small | 65% | about 28 | `renders/bw3S-*` |

- `compare/sizes-home.jpg` and `compare/sizes-servers.jpg` show the same corner of the screen at every size, pixel for pixel.
- The menu keeps the same share of the screen on any display, so a 1440p screen shows the same layout with sharper text.
  No text is under 12 pixels at 1080p. The size stays a setting whichever one is the default.
- New at the medium size: host a match, the tournament list, setting up a tournament, a group page, demos,
  screenshots, music, credits, and voice during a match.
- **Home** has the release and news on the left, the player in the middle, and friends, events and one changing panel on
  the right. That panel shows the first of these that has something to show: a pickup match that needs players, a match to
  watch live, the busiest hours, your last match.
- Every page is now drawn at the medium size. The bracket shows all four rounds at once, the calendar six weeks with times,
  and the review page draws the evening so an overlap is easy to see. Only the launcher window stays in `bw2`.
- `node source/render-sizes.mjs 0.75 home:pickup servers` draws screens again at any size.

### Scene quality

`cl_menu_stage_quality` picks how much work the moving background does: 3 high, 2 medium (default), 1 low, 0 still
pictures. `scene/quality.jpg` shows high, medium and low side by side. Time the graphics card needs for one frame, on a release
build with an RTX 3080, lightest to heaviest camera position (home in brackets):

| | 1920×1080 | 2560×1440 | Video memory at 1080p |
|---|---|---|---|
| High | 2.9 to 11.1 ms (5.8 to 7.3) | 5.3 to 15.9 ms (9.9 to 10.0) | about 820 MB |
| Medium | 2.5 to 7.8 ms (4.1 to 4.8) | 4.3 to 11.9 ms (7.9 to 8.0) | about 680 MB |
| Low | 1.2 to 3.9 ms (1.8 to 2.4) | 2.0 to 5.2 ms (3.8) | about 480 MB |
| Still | 0.1 ms | 0.1 ms | 134 MB |

- Each size was run twice on a computer that was in use, so treat differences under about 25% as noise. The first
  Low run at 1440p was left out: other work was slowing the card (home 6.3 ms), and the second run did not repeat it.
- Single slow frames turned up in different places in three runs, on the still picture too, and not at all in the fourth, so they are not the scene's.
- No slower graphics card has been measured. Repeat with `--menu-stage measure` on a release build.

## The scene and the third round (`bw2`)

Breakwater's layout with more in every panel, over a frozen battle rendered by the game itself. 17 menu screens. The HUD
pictures are still the earlier rounds', and the HUD is on hold.

- **The scene is real and runs now.** `scene/camera-tour.mp4` is a recording from the engine and `scene/shots.jpg`
  shows all twelve camera positions. To run it: `./vx build -c Debug`, then `./vx run debug --menu-stage`. It needs the `solarium` map
  (`./vx maps`); without it the menu shows still pictures instead. In a worktree without maps, add `--data <a data folder that has
  them> --menu-stage-def data/core.pk3dir/menu/stage.json`. Number keys 1 to 9 slide between positions and the mouse moves the camera slightly.
  `--menu-stage tour` plays them all. Without the flag the game is unchanged.
- **The screens over it are pictures.** No menu page is built in the game yet.
- Code: `game/menu/stage/`. Scene layout: `data/core.pk3dir/menu/stage.json`, editable without a rebuild.
- What accounts, friends, voice, pickup, events and tournaments need behind the screens:
  `planning/community-platform-plan-2026-12-22.md`.
- Player, server, group and event names are samples, and so are all counts. The release text, maps, modes, campaign
  levels and rule names are real.

The rest of this file describes the earlier rounds.


Four looks that blend **Undertow** (from the first round) with the **August tabbed menu** (Ion Command, in the
VortexBranding menu lab). Each covers the menu, the HUD and the scoreboard: 40 pictures at 1920×1080 over real
frames captured from the game. Nothing here is wired into the game yet.

Open `gallery.html` to flip through them (the smaller Breakwater II opens first). `compare/blend-*.jpg` puts the same screen from all four side by side.

## What all four share

- **Tabs along the top, a bar along the bottom,** as in the August menu. The bottom bar shows the keys that work
  on the current page.
- **Undertow's plainness between the bars:** large text straight on the game picture, few boxes, no glow.
- **The Vortex branding fonts:** Vortexal for headings and big numbers, Rajdhani for labels and tables, Inter for
  sentences.
- **Gameplay behind the menu.** Every backdrop is a frame from a bot match in this build. The pause menu shows
  the match you are in.
- Only real maps, modes, weapons, scoreboard columns and settings. Player and server names are samples.
- Nothing is told by colour alone: Red is a diamond, Blue is a disc.

## The four

| | A Breakwater | B Riptide | C Whitecap | D Slipstream |
|---|---|---|---|---|
| Closest to | Undertow | An even mix | The August "Arena Broadcast" bars | The August menu, reshaped |
| Top bar | Dark, active tab white | Dark, tabs centred | White, active tab blue | Angled, logo in the middle |
| Main menu | Plain list on the left | Choices sit in a tall bottom bar | Last server large, open servers beside it | Every page listed under its tab |
| Servers | One dense list, details at right | List, with actions in the bottom bar | Cards with map pictures | Cards grouped by mode |
| Health and armor | Bare numbers, ten blocks beneath | Full-width bar, ten upright bars | White number plates, ten cubes | Bottom centre, four cells of 25 |
| Main risk | Bare HUD needs a shadow on bright maps | Bottom bar takes a strip of view all match | White plates are loud in dark maps | Angled shapes need custom drawing |

## Health and armor

The same rules in all four, shown at six values on each "Health and armor states" screen:

- The number is always there. The cells are for reading at a glance.
- **A, B and C:** ten cells, ten points each. **D:** four larger cells, 25 points each. The last cell fills part way.
- Empty cells keep an outline, so what is missing is as visible as what is left.
- Health is white above 50, amber at 50 or less, orange at 25 or less. Armor is cyan.
- Above 100, a second, smaller set of cells appears: green for extra health, blue for extra armor.

## Scoreboards

Today's scoreboard (`game/hud/ScoreboardPanel.cs`) is centred, 60 to 93% of the screen wide, and covers the
crosshair. In all four the crosshair and your own health stay visible. The share covered is measured from the
panel sizes for a 6 v 6 flag match.

| | Where it goes | Covers | Columns |
|---|---|---|---|
| A Breakwater | Sheet down the left | about 37% | 5 for everyone. A selected row opens to show the other 8, starting with yours. |
| B Riptide | Drops from the top, teams side by side | about 39% | All 13 for everyone |
| C Whitecap | Red on the left, Blue on the right | about 28% | 7 for everyone. The other 6 for you only. |
| D Slipstream | Rises from the bottom, teams side by side | about 43% | All 13 for everyone |

The 13 are ping, packet loss, kills, deaths, suicides, team kills, damage dealt, damage taken, flag pickups,
carrier kills, returns, captures and score. All four also show your weapon accuracy, items taken and who is
watching. Still to draw: the other modes' columns, and matches larger than 6 v 6.

## Later: live gameplay behind the menu

The mockups use still pictures. There are four ways to get there, cheapest first.

| Step | What it is | For | Against |
|---|---|---|---|
| 1. Stills | A set of captured frames, changed slowly | Almost free, works on every machine | Does not move |
| 2. Clips | Short silent video loops, one per map | Looks live, same cost on every machine | Adds download size, goes stale when the art changes |
| 3. Live bot match | The game runs a small bot match behind the menu | Real, never repeats, always current art | Map load time, graphics memory, fan noise, slower path into a real match |
| 4. Demo playback | Replays a recorded match | Real players, chosen moments | Vortex Arena has no demo player of its own yet; only the legacy Xonotic client does |

**Recommendation:** ship stills first, then build the live bot match as an option with the still as its fallback.
Skip clips unless the live match proves too heavy.

What already exists for the live match:

- The menu backdrop is one node, `_background` in `game/menu/MenuRoot.cs`. In a match it is hidden and the
  game shows through, so the menu can already sit over a running game.
- `cl_bench_spectate` (`game/net/NetGame.cs`) makes a local match follow a living bot, and `chase_active`
  (`game/client/ChaseCamera.cs`) moves the camera behind it. The third-person backdrops here were captured in
  a bot match with the HUD off.

What has to be designed:

- **A separate "menu match" state.** Today a running match means the pause menu. The main menu needs a match that
  does not count as one: no sound effects, no stats, no HUD, no chat.
- **Start after the menu.** Show the still at once, load the map behind it, then fade. The menu must never wait.
- **A budget.** Cap the frame rate and resolution, stop when the window loses focus, and fall back to the still
  on low settings or on a slow machine.
- **A clean exit.** Free the match before joining a server, and measure the join time with and without it.
- **Camera.** Cut every 10 to 15 seconds, keep players clear of the menu's own area, and avoid walls.
- **Nice extras:** show the map of the server you have selected, and `H` to hide the menu and just watch.

It needs its own `Prof.Sample` scope and a `./vx perf-smoke` run, like any per-frame system.

## What it takes to build a look

Already in the game: colours, fonts and frames come from one skin class (`game/menu/framework/MenuSkin.cs`), HUD
positions and sizes are settings per panel (`game/hud/HudLayoutDefaults.cs`, `HudSkin.cs`), and your weapon
accuracy already has code behind it.

New work: the tab bar and page layouts (a skin can recolour the menu but not rearrange it), the segmented health
and armor drawing, and a new layout mode in `ScoreboardPanel.cs` that keeps the current one as an option.

**Font licence:** Rajdhani, Inter and Vortexal are all under the SIL Open Font License. Vortexal is Aldrich (© 2011
Matthew Desmond) with five letters redrawn, renamed as that licence requires. Ship its `OFL.txt` beside it. The five letters
follow a specimen picture in VortexBranding that was made for Vortex (confirmed by the project owner, 22 December 2026).

## Files

- `renders/` holds every screen as `<look>-<screen>.webp`.
- `compare/` holds side-by-side sheets: `V3-*`, `V4-*`, `V5-*` and `blend-*` for these four, `V1-*` and `all-*` for the first round.
- `source/` holds the editable mockups. `node render.mjs --serve` opens them in a browser, and
  `node render.mjs breakwater home` renders one again (needs `npm i --no-save playwright-core`).
- `source/fonts/vortexal.woff2` is ignored by git. On a fresh copy, take it from VortexBranding, or headings fall
  back to a system font.
- Icons, crosshairs, map pictures and textures come from the game's own content.

---

# First round: five looks

Undertow, Matchday, Bulkhead, Iris and Ledger, 44 screens. Undertow carried forward into the four above. The
other four were turned down and are kept only for reference.

## What was wrong with the August work

The August menu lab had three themes (Ion Command, Arena Broadcast, Rift Minimal).

- The three themes shared one layout. Only the colours changed.
- They advertised things the game does not have: seasons, levels, currency, matchmaking.
- Labels were tiny, spaced-out monospace capitals that are hard to read from a chair.
- Glowing panels and abstract shapes stood in for the game's own maps, which look better.
- The server browser, the page players use most, showed the least.
- There was no HUD.

A later set of nine menu mockups sits uncommitted on another computer (H1), in
`planning/menu-design/` of the `feat-vortex-arena-menu-design` worktree.

## Rules for all five

- Only real maps, modes, weapons, scoreboard columns and settings. Player and server names are samples.
- Nothing is told by colour alone: Red is a diamond, Blue is a disc.
- No text below 15 px at 1080p.
- The crosshair stays visible with the scoreboard open.
- The HUD has to survive both a bright floor and a dark corridor.

## The five

| | Undertow | Matchday | Bulkhead | Iris | Ledger |
|---|---|---|---|---|---|
| Idea | The live map is the menu | Printed sports broadcast | The game's own steel | One circle, used everywhere | A tool for competitive players |
| Type | Archivo | Sofia Sans Extra Condensed | Saira, Saira Stencil | Figtree | IBM Plex Sans Condensed |
| Accent | White | Alert Orange `#FF5A3C` | Hazard yellow `#F2B705` | Ion Cyan `#22D3EE` | Volt Green `#38E08A` |
| HUD | Bare numbers in the corners | Solid blocks along the bottom | One status bar | Arcs around the crosshair | Readout under the crosshair, lists at the edges |
| Best for | Watching the map | Streams and spectators | Character | Reading health without looking away | Duels, item timing |
| Main risk | Needs careful backing on bright maps | White blocks are loud in dark maps | Texture can turn to noise at low resolution | Arcs can cross a nearby enemy | Too much for a new player |

## First-round scoreboards

Today's scoreboard (`game/hud/ScoreboardPanel.cs`) is centred, 60 to 93% of the screen wide, and sits
over the crosshair. Each direction solves that differently. The share of screen covered is estimated from
panel sizes for a 6 v 6 flag match.

| | How it stays out of the way | Screen covered |
|---|---|---|
| Undertow | A sheet on the left. Short rows, and one player's row opens to show every column. It starts on you, and the wheel moves it. | about 35% |
| Matchday | Players become columns, so 12 players fit in a shallow strip at the top. Your own extra numbers run along the bottom. | about 38% |
| Bulkhead | A drawer rises from the status bar with both teams side by side. The weapon icons turn into your accuracy. | about 37% |
| Iris | Red on the left, Blue on the right, cut around a clear circle. | about 26% |
| Ledger | A full table docked left and your accuracy docked right. Duels get two facing columns. | about 31% |

What each one shows in a flag match:

- **Bulkhead and Ledger** show score, captures, returns, pickups, carrier kills, kills, deaths, damage dealt
  and taken, and ping for every player. Suicides and team kills still need a place.
- **Matchday and Iris** show score, captures, returns, kills, deaths, damage and ping for everyone. Damage
  taken, pickups, carrier kills and suicides are shown for you only.
- **Undertow** shows score, captures, kills, deaths and ping for everyone. The opened row has the rest.
- **All five** also show your weapon accuracy, items picked up, and who is watching.

Still to draw: packet loss, the columns for the other modes, and matches larger than 6 v 6, which will need
smaller rows or scrolling.

## First-round build notes

Already in the game:

- Menu colours, fonts and frames come from one skin class, `game/menu/framework/MenuSkin.cs`.
- HUD positions, sizes and frames are settings per panel (`game/hud/HudLayoutDefaults.cs`, `HudSkin.cs`),
  so moving panels needs little code.
- Your own weapon accuracy, item timers and the server player list already have code behind them.

New work:

- **Layouts.** A skin can recolour the current menu but cannot rearrange it. The home, server and settings
  pages need new layouts in any of the five.
- **Scoreboard.** Needs a new layout mode in `ScoreboardPanel.cs`, keeping the current one as an option.
- **Item timers** in Ledger follow the server's item-time rule, so in a normal match they may be off.
- **Opponent accuracy** in Ledger's duel view is not sent: the server only sends you your own. Show it to
  spectators and after the match, not during play.
- **Live map behind the menu** in Undertow and Iris costs loading time and graphics memory. A still or short
  loop is the cheap version.
- **Curved gauges** in Iris need custom drawing, and any new per-frame panel needs its `Prof.Sample` scope.
- **Killer's remaining health** on the death screens: the game's detailed "fragged by" message has it, but only
  as text. The panel needs it as separate numbers.
