# Running & Building Vortex Arena

Operational reference for building, launching, and testing Vortex Arena from a source checkout.

For specialized topics, see:
- **[RENDER-SCALE.md](RENDER-SCALE.md)** — in-game 3D render scaling, FSR upscaling, Compatibility fallback, and live renderer checks
- **[DEDICATED-SERVER.md](DEDICATED-SERVER.md)** — hosting `--dedicated` servers, `server.cfg`, `rcon`, and bans
- **[CONSOLE.md](CONSOLE.md)** — developer console commands, search, shortcuts, and `+command` boot flags
- **[MODDING.md](MODDING.md)** — WebAssembly client mod sandbox
- **[LEGACY-MODE.md](LEGACY-MODE.md)** — joining stock Xonotic servers and the DarkPlaces audio mixer
- **[PERF-DEBUGGING.md](PERF-DEBUGGING.md)** — FrameProfiler, hitch diagnosis, and A/B benchmarks
- **[TROUBLESHOOTING.md](TROUBLESHOOTING.md)** & **[NET-DEBUGGING.md](NET-DEBUGGING.md)** — movement and netcode diagnostics

---

## Toolchain Resolution

You only need Git and the **.NET 10.0+ SDK** installed system-wide (`global.json` pins `10.0.100` with `rollForward: latestMajor`). Run `./vx setup` (`.\vx.cmd setup` on Windows) to download the pinned **Godot 4.6.3 (.NET)** editor into `.godot-bin/`, fetch compiled maps into `data/maps/`, and fetch the pinned export templates.

Every script resolves Godot through `tools/lib/find-godot.sh` (and `tools/lib/Find-Godot.ps1` / `tools/vx/Env.cs`) in this order:

1. `$GODOT` — explicit override, used verbatim.
2. `.godot-bin/` inside the repository — installed by `./vx setup`.
3. `PATH` — `godot4`, `godot`, `Godot`, `godot-mono`.
4. Standard platform install locations (`C:\Program Files\Godot\`, `/Applications/Godot*.app`, `/usr/local/bin`, Flatpak).

On Windows, the `_console.exe` twin is preferred automatically because the plain GUI `.exe` detaches from the terminal and hides stdout (`GD.Print` and managed exceptions).

To pin a specific Godot binary manually:

```bash
export GODOT="/path/to/Godot_v4.6.3-stable_mono_linux_x86_64"
```

```powershell
$env:GODOT = "C:\Program Files\Godot\Godot_v4.6.3-stable_mono_win64_console.exe"
```

`nuget.config` uses **nuget.org only** so fresh clones restore cleanly on every OS without local editor package paths.

---

## Building and Running with `./vx`

```bash
./vx doctor             # report toolchain, engine pin, templates, and map status (changes nothing)
./vx setup              # install missing engine, maps, and templates (asks before running)
./vx build              # compile VortexArena.csproj (Release by default; `debug` for Debug)
./vx test               # run the xUnit suite (no Godot needed; map cases self-skip without maps)
./vx run                # launch the exported RELEASE build from dist/
./vx run debug          # launch the project via the Godot editor binary (fast C# iteration)
./vx ci                 # authoritative local gate: audits + build + tests + headless smokes
```

Extra arguments pass straight through to the game:

```bash
./vx run --host stormkeep --gametype dm --bots 4
./vx run debug --map catharsis --cvar sv_autopause 0
```

### Release export vs. Debug project

| | `./vx run` *(default)* | `./vx run debug` |
|---|---|---|
| Binary | Exported release build under `dist/<preset>/` | Godot editor binary running `project.godot` + `.godot/mono/temp/bin/Debug/` |
| `OS.IsDebugBuild()` | `false` | `true` |
| Behavior | Matches shipped player builds; valid for perf numbers | Enables FrameProfiler & `showfps`/`showposition` by default; not perf-representative |
| Iteration speed | Minutes (requires `./vx export`) | Seconds (`./vx build debug`) |

`./vx run` checks prerequisites in dependency order and prompts `[Y/n]` to fetch or build missing pieces (already-built trees ask nothing). Pass `-y`/`--yes` for unattended scripts, or `-n`/`--no-build-check` to skip staleness checks and prompts.

### Content layout in `dist/`

Export presets exclude `data/*` from the `.pck` so `dist/<preset>/` contains only binaries. `./vx run` passes `--data <repo>/data` automatically. Launching a bare `dist/<preset>/VortexArena` binary directly without `--data` will mount no game content; use `./vx run` during development or `./vx package` (`tools/package.sh`) to build a standalone distributable archive.

### Direct `dotnet` and Godot commands

`./vx` is a thin dispatcher; the underlying commands remain authoritative:

```bash
# Pure .NET libraries and tests (no Godot required)
dotnet build tests/VortexArena.Tests/VortexArena.Tests.csproj -c Debug
dotnet test  tests/VortexArena.Tests/VortexArena.Tests.csproj

# Godot host project (outputs into .godot/mono/temp/bin)
dotnet build VortexArena.csproj -c Debug

# Local CI gate
ci/ci.sh                # add --no-smoke without Godot, or --export to also test release exports
```

**In the Godot editor:** Open `project.godot` in Godot 4.6.3 (.NET), build the C# solution, and press **Play (F5)**.

**Unoptimized Debug builds:** Debug builds enable `<Optimize>true</Optimize>` by default in `Directory.Build.props` so daily playtesting stays smooth. When you need full step-debugging fidelity with unoptimized locals, pass `-p:VaDebugUnoptimized=true` to `dotnet build`.

### Disabling the separate render thread (`--no-render-thread`)

`project.godot` uses `rendering/driver/threads/thread_model=2` (separate render thread) for higher frame rates.
On Linux the editor binary, including `./vx run debug`, defaults to safe rendering through
`thread_model.linux.editor=1`. This avoids the stock engine's font atlas upload race during loading and
render device ownership failure on exit. The patched export templates retain the separate render thread.
Use a release export for performance comparisons. To disable the separate thread on other targets:

```bash
./vx build --no-render-thread    # writes gitignored override.cfg (thread_model=1)
./vx build --render-thread       # removes the override
```

The setting is sticky across `./vx run` and `./vx export` (`./vx doctor` and `./vx run` remind you when active), and cannot leak into release exports because Godot ignores `override.cfg` during `--export-release`. Players on packaged builds can pass `--render-thread safe` on the command line or place an `override.cfg` file next to the game executable containing:

```ini
[rendering]
driver/threads/thread_model=1
```

`./vx run` automatically passes `--render-thread safe` whenever `--rendering-method gl_compatibility` or `--rendering-driver opengl3*` is requested (without writing a sticky `override.cfg`), protecting stock unpatched Godot 4.6.3 binaries from aborting during OpenGL Compatibility loading.

---

## Building Godot from Source (`./vx build-engine`)

Normal development uses prebuilt binaries downloaded by `./vx setup` and `./vx engine`. Compile Godot from source only when:

1. **Upstream publishes no binaries for your architecture** (for example, `ppc64le` / IBM POWER).
2. **You are modifying a patch** in `tools/engine-patches/` and testing it locally before CI.
3. **You are rehearsing a Godot engine upgrade.**

`./vx build-engine` mirrors the `build-templates` workflow in [VortexEngine](https://github.com/VortexFPS/VortexEngine)—same upstream tag, patches, scons flags, and verification checks:

```bash
./vx build-engine --dry-run                    # inspect the plan without running anything
./vx build-engine --install                    # build editor + template for host OS/arch
./vx build-engine --target editor --install    # editor only (enough for `./vx run debug`)
./vx build-engine --arch ppc64 --install       # explicit target architecture
```

Expect hours rather than minutes: a .NET-enabled build compiles the editor first to generate C# glue before building the release template. Prerequisites (`git`, Python 3, `scons`, C++ toolchain, .NET SDK) follow [Godot's compiling documentation](https://docs.godotengine.org/en/stable/contributing/development/compiling/). Big-endian hosts are rejected up front.

### Linux `ppc64le` (IBM POWER) workflow

Prebuilt releases cover Windows x86_64, Linux x86_64, and macOS universal. `ppc64le` is supported as a build-from-source target:

```bash
./vx setup                                     # deps + maps
./vx build-engine --install                    # editor + export template
./vx build                                     # game C#
./vx export --preset linux-client-ppc64le      # or linux-dedicated-ppc64le
./vx run                                       # automatically selects the ppc64le preset
```

---

## User Data, Content & Maps

- **Shipped core content:** Committed under `data/` (`core.pk3dir`, `music.pk3dir`, fonts, `decor/`, `licenses/`).
- **Compiled maps:** 31 lockfile-pinned `.pk3` packs (`data/maps.lock.json`, published from [VortexMaps](https://github.com/VortexFPS/VortexMaps)), downloaded into `data/maps/` by `./vx maps` (or `python tools/data/fetch-maps.py`). Use `--only stormkeep` for a minimal single-map smoke setup, or `--rebuild` with the `maps-src` submodule initialized.
- **Writable user directory:** `~/XonData/` (`game/UserPaths.cs`) stores `config.cfg`, `settings.cfg`, `favorites.cfg`, `bans.cfg`, `console_history.txt`, `logs/` (FrameProfiler session logs and quiet hitch JSONL logs `hitches-latest.jsonl` / `hitches-latest-summary.json`), `screenshots/`, `modcache/`, and `modcompiled/`. Override with the `VORTEX_USERDIR` environment variable (recommended for isolated test/CI runs).
- **Screenshots & screenshot comments (`~/XonData/screenshots/`):** Pressing `F12` or running `screenshot` saves the frame to `~/XonData/screenshots/` (or `$VORTEX_USERDIR/screenshots/`). When developer cvar `screenshotcomments 1` is enabled (also toggleable under **Settings → Developer → Screenshot comments prompt**), a lightweight comment overlay opens *after* the frame is saved and writes your note to a paired `<screenshot_basename>.txt` file right next to the image (including UTC timestamp, map/gametype, and player position/angles when in a match). When referencing screenshot comments during debugging, inspect the `.txt` files paired with the screenshots in `~/XonData/screenshots/`.
- **User custom content (`~/XonData/data/`):** Mounted above shipped `data/`. Drop custom `.pk3` map packs into `~/XonData/data/maps/` and run `fs_rescan` in the console to pick them up without restarting. Because the user directory outranks shipped content, packs placed here can intentionally override core assets.

---

### Import a Radiant source map

Choose **Settings → Other → Browse and Import…** or click **Import…** in the editor toolbar.
The Radiant workspace also offers **File → Browse and Import…**. The console command
`editor_import` opens the same picker. Select a local `.map`, review the counts and any warnings,
then choose **Import and Open**. Save outstanding edits before switching maps.

The editor leaves the source in place. If the name is taken, the preview suggests a fresh name
such as `my_arena_2.vmap`. Use `editor my_arena_2` to reopen the saved copy and `vmap_list` to
list saves. On Windows they live in `%APPDATA%\Godot\app_userdata\VortexArena\vmaps`.
The picker reads geometry from the selected file. Textures and models still come from mounted game data.

## Common Launch Flags

| Flag | Purpose |
|---|---|
| *(none)* | Boot to the main menu |
| `--map <name>` | Boot straight into a local 0-bot match on `<name>` |
| `--host <map>` | Start a listen server on `<map>` (pair with `--gametype <mode>`, `--bots <N>`, `--port <N>`) |
| `--dedicated <map>` | Start a client-less dedicated server (see [DEDICATED-SERVER.md](DEDICATED-SERVER.md)) |
| `--connect <host[:port]>` | Connect to a remote Vortex Arena server |
| `--maxplayers <N>` | Override server slot budget (humans + bots combined; default 32, range 1–255) |
| `--port <N>` | Bind server UDP port (default 26000; always pick a private port for scripted runs) |
| `--cvar <name> <value>` | Pin a cvar after config files load (repeatable) |
| `--data <dir>` | Override the content mount root (default `res://data`) |
| `--quit-after <frames>` | Auto-quit after `N` rendered frames (headless smoke tests) |
| `--quit-after-seconds <s>` | Auto-quit after `s` seconds; implies `--no-save-config` and writes frame-time stats to `logs/bench-last.txt` |
| `--no-save-config` | Prevent saving `~/XonData/config.cfg` on exit |
| `+<command> [args]` | Execute a console command at boot (runs last; e.g. `+toggleconsole`, `+exec test.cfg`) |
| `--fx-demo shockwave_attack` | Preview the native Compression pulse along the aim line on a local map. The separate Shockwave weapon is reserved for future use. |
| `--screenshot <path>` | Capture a windowed frame PNG after settling (`--screenshot-frames N`, default 90) and quit |
| `--capture-map-media <map> --capture-out <dir>` | Take the map's 1080p preview and its minimap, then quit; `--capture-preview` or `--capture-minimap` takes only one. For many maps use `tools/capture-map-media.py` (see [MAP-MEDIA-PIPELINE.md](MAP-MEDIA-PIPELINE.md)) |
| `--observe "<x y z> [yaw pitch]"` | Pin an observer camera in Quake coordinates (optionally pair with `--look-at "<x y z>"`) |
| `--check-models` | Build every shipped `.md3`, list any that would draw nothing, and exit (0 = all fine). Works headless; `ci/ci.sh` runs it |
| `--model <name>` | Open the player-model viewer on `models/player/<name>.iqm` |
| `--model <name> --anim-lab <routine>` | Run a player model through a scripted movement routine on a gridded floor, seen from the side and the front, then quit: `run`, `walk`, `directions`, `turn`, `jump`, `hop`, `bunnyhop`, `crouch`, `terrain`, `switch` (changes guns standing, running and in a jump), `fight`, or the deaths: `die` (standing), `dierun` (running and strafing), `dieblast` (rockets and charged shots) and `dieplaces` (a ledge, a ramp, steps, a wall). `weapons` instead shows three guns at three distances, to judge `cl_player_weapon_scale` by. Add Godot's own `--write-movie out.avi --fixed-fps 60` to film it frame for frame, and `--anim-lab-csv <file>` to write the joint positions |
| `--menu-script "<steps>"` | Press keys, click, change page and take pictures in the menu, then quit: `"wait 60; go settings/keys; press Down; shot keys.png"` (all steps: `game/MenuScript.cs`) |
| `--menu-screen <id>` | Open a specific menu dialog for inspection (`settings:Audio`, `multiplayer`, `nexposee:Multiplayer:Create`, etc.) |

> **Background windows and auto-pause:** Solo local matches pause automatically when the window loses focus (`sv_autopause 1`). Pass `--cvar sv_autopause 0` on scripted or unattended windowed runs so simulation and animations keep advancing.

### The menu's own settings

| Console variable | What it does |
| --- | --- |
| `menu_style` | `vortex` (default), or `classic` for Xonotic's fan of dialogs. Run `menu_restart` after changing it in the console |
| `menu_size` | How large the Vortex menu is drawn, in percent: `85` large, `75` medium (default), `65` small |
| `cl_menu_stage_quality` | The battle scene behind the menu: `0` still pictures, `1` low, `2` medium (default), `3` high |
| `cl_menu_full_resolution` | `1` draws that scene at the screen's own resolution at every quality. `0` (default) lets `low` draw 77% of the width and height and enlarge the picture; `medium` and `high` are always full resolution. Also in **Settings → Video → Full-resolution menu** |
| `menu_stage_keep_warm` | `1` (default) keeps that scene in memory during a match, paused, so the menu is there at once when the match ends. `0` frees its video memory (about half a gigabyte at medium quality) and loads it again afterwards |
| `cl_menu_maxfps` | The highest frame rate while that scene is up: `120` by default, `0` for no limit of its own. `cl_maxfps` applies as well, and a match is not affected |

### The loading screen

`cl_loading_style` (**Settings → HUD → While a match loads**) picks how it looks: `0` a banner with the match over a darkened picture of the map (the default), `1` the clear picture with the match in the corners and a thin bar on the bottom edge.

The picture is the first of these that exists (jpg, png, tga or dds): `maps/previews/<map>`, `maps/<map>_preview`, `maps/<map>`, `levelshots/<map>`. The first two are for large 16:9 pictures. A square one is taken for a squeezed wide screenshot, as Xonotic ships them, and stretched back to 16:9. The list is in `src/VortexArena.Common/Loading/MapPreview.cs`.

### Gamepad

The left stick moves, the right stick aims, and every button and trigger is a key like any other: `bind X360_A "+jump"`
(names: `X360_A/B/X/Y`, `X360_LEFT_SHOULDER`, `X360_RIGHT_TRIGGER`, `X360_DPAD_UP`, `X360_START` and so on). The first
binds are in `data/core.pk3dir/vortex-binds.cfg`. A script can work one: `--menu-script "axis LeftY -1; pad +A"`.

| Console variable | What it does |
| --- | --- |
| `joy_enable` | `1` (default) listens to a gamepad, `0` ignores it everywhere |
| `cl_gamepad_look_h`, `cl_gamepad_look_v` | Turning speed at full stick, in degrees a second (250 and 150) |
| `cl_gamepad_deadzone_move`, `cl_gamepad_deadzone_look` | How far a stick moves before it counts, 0 to 0.9 (0.15 and 0.12) |
| `cl_gamepad_curve` | `1` is even; higher aims more finely near the middle (2, up to 4) |
| `cl_gamepad_invert`, `cl_gamepad_swapsticks` | Up looks down; the right stick moves and the left one aims |
| `cl_gamepad_vibration` | How hard the gamepad shakes when you are hurt, 0 to 1 (0.5) |
| `cl_input_hints` | Which buttons hints name: `auto` (default, whatever was used last), `keyboard`, `gamepad`, `none` |

`--menu-stage measure` draws every camera position of that scene at every quality with no frame limit, prints the graphics card, processor and memory cost of each, and quits. It takes about 40 seconds. Only compare release builds.

---

## Headless Smoke Testing

Headless runs execute initialization, asset loading, and simulation without opening a window (`dummy` renderer):

```bash
. tools/lib/find-godot.sh
GODOT="$(find_godot "$PWD")" || { godot_not_found "$PWD"; exit 1; }

# Light smoke (boots to main menu)
"$GODOT" --headless --path . --quit-after 200

# Match smoke (loads map, spawns bots, verifies listen-server handshake)
"$GODOT" --headless --path . --host stormkeep --gametype dm --bots 2 --port 26091 --quit-after-seconds 20
```

A healthy boot reports zero `ERROR:`, `SCRIPT ERROR`, or `Unhandled exception` lines and loads the config tree cleanly (`[MenuState] config: ... 0 missing`). `ci/ci.sh` automates both the menu smoke, the listen-host smoke, and the `--dedicated` smoke.

---

## Visual QA

### Silent pictures on a hidden desktop (`tools/quiet-run.sh`)

Runs the working tree with no sound, on a screen nobody sees, so it neither shows a window nor takes the
keyboard. On Windows that is a separate desktop (needs PowerShell 7), on Linux a virtual screen (needs `xvfb-run`).
It waits while another copy of the game is running, and stops its own after `QUIET_LIMIT` seconds (300).

```bash
./vx build -c Debug              # it loads the editor project's build
tools/quiet-run.sh --menu-script "wait 90; press Enter; go settings/video; wait 30; shot _scratch/video.png"
QUIET_SIZE=1280x720 tools/quiet-run.sh --host stormkeep --bots 4 --menu-script "wait 900; shot _scratch/match.png"
```

`--menu-script` steps are separated by `;`: `wait FRAMES`, `press KEY`, `pad BUTTON`, `type TEXT`, `move X Y`,
`click X Y`, `go TAB/PAGE`, `run CONSOLE COMMAND` and `shot FILE`. The game quits after the last one. Frames can be
under a millisecond in the menu; add `--cvar cl_maxfps 60` when a wait has to mean a time.

### Native weapon effects

Run `./vx run debug --host stormkeep --bots 0 --fx-demo shockwave_attack` to see Compression.
The pulse travels for 150 milliseconds, stops at the first wall within 970 units, and repeats every
850 milliseconds. This demo leaves the Shotgun and its damage unchanged.

For a gameplay check, fire Arc at a distant surface and turn back and forth. Its core follows the
server trace. The trace moves by up to 1.8 units under steady aim and retains the previous sweep
distance in turns. Extra strands and forks are decorative. Fire Vortex for an instant rail and Electro
for the bolt, orb and combo. Hold Crylink primary to spread the spikes, then release before they
hit a wall. A confirmed join produces a single violet crystal burst at convergence. A secondary
hit that triggers chain detonation flashes pink between the participating spikes.

These effects run in native matches. Their lights follow `r_shadow_realtime_dlight` and the
dynamic light budget. Legacy mode keeps its original effects.

### General visual checks

Godot's headless renderer produces blank images, so rendering verification is split into two layers:

1. **Automated structural checks (`VisualQaTests`):** Pure xUnit tests verifying that every stock map, model skeleton/bind-pose, and `.shader` parses cleanly without a GPU (`dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj --filter VisualQa`).
2. **Windowed eye-check (`tools/visual-qa.sh`):** Opens a brief window per map/model and saves PNG screenshots to `screenshots/` (gitignored and `.gdignore`'d):

```bash
tools/visual-qa.sh                 # every stock map + hero models -> screenshots/
tools/visual-qa.sh --map stormkeep # single map
tools/visual-qa.sh --models        # player models only
tools/visual-qa.sh --frames 240    # longer settle time
```

### Portal Gun playtest

The Portal Gun keeps the weapon key `porto`. To start a local match with only the gun in the
initial loadout, build Debug and run the following command with Courtfun installed.

```sh
./vx run debug --host courtfun --gametype dm --bots 0 --cvar g_balance_porto_weaponstartoverride 1 --cvar g_balance_blaster_weaponstartoverride 0 --cvar g_balance_shotgun_weaponstartoverride 0 --cvar sv_warpzone_trace 1
```

Primary fire places red and secondary fire places blue. Aim at a flat, stationary surface with
a 96 × 96 unit patch and 96 units of clear space in front of it. An invalid shot leaves the
current pair intact. A single end pulses while waiting for its partner. Both ends work in
either direction. A linked pair expires after 15 idle seconds under the default balance.
Set `g_balance_portal_lifetime -1` to disable expiry for a longer test.

1. Place red on a wall and blue on the floor. Strafe past red and check that the view into
   the other room changes with your position. The wall behind blue should stay hidden.
2. Jump into blue. The fall should become outward speed at red. Walk back through red and
   check that you launch upward. Fire a rocket through either end after picking up a launcher.
3. Re-fire blue. Only blue should move. Try an edge or a narrow pillar and check that both
   previous windows stay in place. A second client joining now should see the same pair.
4. Check the console for `[wz] cross` lines with the entry and exit velocities. The
   `PortalGunTests` test class covers placement, movement, shots and replication headlessly.

### Windowed checklist

When inspecting captured PNGs (or live builds), verify:

- [ ] **Materials & textures** — no missing-texture magenta surfaces; normal/gloss and DDS textures resolve.
- [ ] **Lightmaps & deluxemaps** — lighting shows directional shading rather than flat fullbright washes.
- [ ] **Bezier patches** — arches, pipes, and domes render smoothly without collapsed faces or seam gaps.
- [ ] **Billboards & flares** — light flares face the camera with proper blending (no opaque black quads).
- [ ] **Player model pose** — skeleton stands upright with feet grounded and un-twisted limbs.

Use `--observe "<x y z>" --look-at "<x y z>"` alongside `--screenshot` to frame specific pickups, seams, or props deterministically. For item respawn-ghost checks, add `--cvar g_debug_items_start_unavailable <classname|all>`.

For a **Running Man CTF** pickup check on a minimal install, fetch all three packs below.
The `--only` filter selects packs by name. In `maps-2026.08`, `shared` defines the two
`map_glowplant/biolumi2_*` shaders and `glowplant` supplies their red and blue images.
Omitting `glowplant` leaves 40 faces with missing textures. A full `./vx maps` already includes it.

```sh
./vx maps --only runningmanctf --only shared --only glowplant
./vx run debug --host runningmanctf --gametype ctf --bots 0 --observe "368 242 -151" --look-at "368 384 -221" --screenshot screenshots/blue-empty.png --screenshot-frames 480
./vx run debug --host runningmanctf --gametype ctf --bots 2 --observe "368 242 -151" --look-at "368 384 -221" --screenshot screenshots/blue-bots.png --screenshot-frames 480
```

Run these separately with the window in the background to exercise auto-pause. Both frames should
show the megahealth and green crosses on the blue platform. The fixed camera can be positioned
before the server handshake finishes. The loading screen now stays up until the client decodes
its first entity snapshot, keeping the host running until the world arrives. If the observer still
isn't ready at capture time, the game exits with an error and writes no PNG. For motion checks
that need the simulation to keep advancing after loading, add `--cvar sv_autopause 0`.

**Renderer diagnostics** (Windows, Godot 4.6.3, 2026-12-20). Repeating the two-bot shot with
`--verbose` separated the following messages from the missing map images.

| Engine and render thread | Empty image updates (`_texture_2d_update`) | Shutdown (`finalize` and two raw `Object` instances) |
| --- | ---: | --- |
| Stock editor, separate | 3 | Yes |
| Stock editor, separate, `--cvar gl_texturecompression 0` | 3 | Yes |
| Local editor with the font atlas patch, separate | 0 | Yes |
| Stock editor, `--render-thread safe` | 0 | No |

These are single-run counts. The upload results agree with the
[font atlas race](../tools/engine-patches/README.md) and the shutdown messages match the
separate-thread teardown documented in `project.godot`. All four runs wrote PNGs and exited
successfully. For this Windows comparison safe mode was diagnostic. On Linux it is the development default.

---

## Testing Harnesses

### Bot-player mode (`VaBotPlayer`)

Spectating a bot (`cl_bench_spectate`) skips client input sampling, prediction, reconciliation, and client fire prediction. Bot-player mode hands the local human slot to a bot brain so unattended runs exercise the full player pipeline.

Because a bot controlling a human slot is mechanically an aimbot, it is **compile-gated** and never included in normal or release builds:

```bash
dotnet build VortexArena.csproj -c Debug -p:VaBotPlayer=true
./vx run debug --host stormkeep --gametype dm --bots 6 --bot-player --cvar sv_autopause 0 --quit-after-seconds 90
```

Optional skill level: `--bot-player 5` (0–10, default 5). It prints a 5-second heartbeat (`[bot-player] t=... travelled=...`) confirming authoritative movement and respawns.

### Neural bots

Neural movement is enabled by default for playtesting. In **Multiplayer > Host a match**, **Singleplayer > Instant action**, or **Settings > Game > Bots**, set **Bot brain** to **Neural (Best)** or **Classic**. Open **Singleplayer > Bot brain**, select **Neural model**, or press **F11** to browse discovered models, verify weights, inspect live navigation field status, or adjust expert combat aiming, calm arrival, auto-bake, and obstacle vision. Double-click a row to apply it. **Refresh models** rescans model directories and reloads the selection on a local host.

The console switch `bot_neural 0` restores classic waypoint steering immediately. `bot_neural 1` uses the selected model. The default `bot_neural_weights auto` (also `best`) checks `data/neural/`, `runs/` and an optional `VORTEX_POLICY_ROOT`. It prefers compatible recurrent v2 models over feed-forward v1, then higher arrival rates, faster mean arrivals and newer files. Set `bot_neural_weights data/neural/policy.vxpw` to pin the bundled Wave 9 GRU-128.

`bot_neural_status` reports the loaded policy and navigation field. Bots use local observations while the field bakes. A failed live reload retains the previous working policy. Without any usable model, bots use classic steering.

Training lives in [VortexFPS/NeuralBotLab](https://github.com/VortexFPS/NeuralBotLab); see [`tools/neural/README.md`](../tools/neural/README.md) for the environment host contract.

---

## Common Gotchas

- **Godot SDK version match:** `VortexArena.csproj` (`Sdk="Godot.NET.Sdk/4.6.3"`) must match the Godot editor version. After upgrading Godot, clean stale artifacts (`rm -rf obj bin .godot/mono`) before rebuilding.
- **Host project globbing:** `VortexArena.csproj` globs `**/*.cs` from the repo root and explicitly removes `src/`, `tests/`, `tools/`, `modding-sdk/`, `planning/`, `_scratch/`, `.godot/`, `obj/`, and `bin/`. Keep those `<Compile Remove>` entries intact.
- **Build output path:** `dotnet build VortexArena.csproj` writes assemblies to `.godot/mono/temp/bin/`, not `bin/`.
- **Orphaned processes holding UDP 26000:** Scripted runs should always use `--quit-after-seconds` and a private `--port`. On Windows, `timeout` does not kill child Godot processes cleanly.
