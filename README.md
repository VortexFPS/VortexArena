# Vortex Arena

[![Tests](https://github.com/VortexFPS/VortexArena/actions/workflows/ci.yml/badge.svg)](https://github.com/VortexFPS/VortexArena/actions/workflows/ci.yml)
[![Release](https://github.com/VortexFPS/VortexArena/actions/workflows/release.yml/badge.svg)](https://github.com/VortexFPS/VortexArena/actions/workflows/release.yml)

**Vortex Arena** is a fast, free, open-source arena shooter forked from [Xonotic](https://xonotic.org) and rebuilt on **Godot 4 (.NET)** and **C#**. It started as a faithful port of Xonotic's movement, weapons, and game modes off QuakeC/DarkPlaces onto a modern engine, and is evolving into its own game with an in-game map editor, sandboxed WebAssembly modding, dedicated server orchestration, and a modern front-end.

**[Website](https://vortexfps.org)** · **[Roadmap](ROADMAP.md)** ([Web](https://vortexfps.org/roadmap/)) · **[Launcher](https://github.com/VortexFPS/VortexLauncher)** · **[Releases](https://github.com/VortexFPS/VortexArena/releases)** · **[Docs](docs/README.md)** · **[Contributing](CONTRIBUTING.md)** · **[Discord](https://discord.gg/BVHvsefBqp)**

> **Alpha notice:** Vortex Arena is playable end-to-end against bots and over the network, but it is still in early development. Expect rough edges, ongoing UI/art overhauls, and breaking changes between builds.

---

## Play Vortex Arena

Pick whichever install path fits you best. Nearly all of the disk footprint (~1.8 GB installed) is game content rather than executables, so every option lands at roughly the same size.

### 1. Vortex Launcher *(recommended for players)*

Download **[VortexLauncher](https://github.com/VortexFPS/VortexLauncher/releases)** (~31 MB) to install, verify, and automatically update Vortex Arena on Windows, Linux, or macOS.

- Installs verified release builds and keeps them up to date with one-click rollback.
- Can also clone and compile the latest `main` branch (or any fork) from source without manual toolchain setup.

### 2. Standalone Release Archive

Download a complete `.zip` for your platform from **[GitHub Releases](https://github.com/VortexFPS/VortexArena/releases)**, extract it, and run the binary (`VortexArena.exe`, `./run-client.sh`, or `VortexArena.app`).

- Includes the game binary, Godot runtime, and all game content—keep the extracted folder together.
- Dedicated server archives (`windows-dedicated`, `linux-dedicated`) are published alongside client builds.

### 3. Build and Run from Source with `./vx`

If you want to run the latest code or build on an unsupported architecture (such as `ppc64le`), the repository includes **`./vx`** (`vx.cmd` on Windows) to set everything up for you. You only need Git and the **[.NET 10+ SDK](https://dotnet.microsoft.com/download)** installed first.

```bash
git clone --filter=blob:none https://github.com/VortexFPS/VortexArena.git
cd VortexArena

./vx setup      # downloads pinned Godot into .godot-bin/ and fetches compiled maps
./vx run        # exports (if needed) and launches the release build
```

On Windows PowerShell or Command Prompt, use `.\vx.cmd setup` and `.\vx.cmd run`.

- `./vx setup` shows its plan and asks before changing anything. Pass `--install-deps` if you also want it to install missing system tools (`python3`, `git`, `curl`, `unzip`) through your system package manager.
- `./vx run` checks what is missing and offers to fetch or build it automatically. Use `./vx run debug` for a faster edit-compile-run loop via the Godot editor binary (no export step needed).
- `./vx update` pulls the latest changes fast-forward only and tells you whether maps, engine templates, or C# builds need refreshing.

---

## What Works Today

- **Core arena gameplay** — DarkPlaces-faithful movement physics (bunnyhopping, air control, strafe acceleration, ramps, crouch) with client-side movement prediction, reconciliation, and hitscan lag compensation.
- **Weapons, items & combat** — Full arsenal with primary/secondary fire, reloads, splash damage, headshots, powerups, pickups, and nades.
- **Game modes & mutators** — DM, TDM, CTF, Duel, Domination, Key Hunt, Race/CTS, Clan Arena, Onslaught, Assault, Nexball, Invasion, mutators (Instagib, NIX, Dodging, Nades, and more), single-player campaign, and HavocBot AI.
- **Maps & rendering** — Quake 3 `.bsp` loading (lightmaps, deluxemaps, Bezier patches, `.shader` material compilation), skeletal IQM/MD3/DPM models, warpzones/portals, and DarkPlaces-faithful software audio mixing.
- **In-game map editor & procedural decoration** — Native `.vmap` text map format, brush/patch/entity editing, CSG tools, blend-map painting, light baking, and theme-driven procedural decoration (`./vx decorate`).
- **Dedicated server hosting** — Client-less `--dedicated` mode with slim asset loading, interactive stdin console, `server.cfg`, DP-compatible `rcon`/`srcon`, persistent bans, and event logs.
- **Downloaded-code subsystems** — A deny-by-default WebAssembly client mod sandbox (Wasmtime + C# guest SDK, opt-in via `cl_allow_mods 1`) and a legacy compatibility mode for joining stock Xonotic servers.
- **Engineering & diagnostics** — Built-in frame profiler with hitch classification, network input tracer (`net_input_trace`), automated test suite, and local CI gate (`./vx ci`).

---

## Roadmap

Development is organized into three major milestones—**Alpha**, **Beta**, and **1.0**:

| Milestone | Focus |
|---|---|
| **Alpha** *(in progress)* | Full menu/HUD/branding redesign, client-side weapon/projectile prediction and enhanced netcode, in-game map editor, desktop launcher, Conductor server master, matchmaking & server orchestration, and sandboxed WebAssembly client mods |
| **Beta** | Full procedural map decoration, visually updated maps, original player and weapon models, fleshed-out weapon & ammo design, legacy hardware optimization, voice chat, Vortex user accounts, in-game tournament brackets & friends, integrated pickup queue (game + launcher), and community event calendar |
| **1.0** | Steam support, server-side anti-cheat & fair play, new-player onboarding & interactive tutorials, spectator/replay/broadcast tools & leaderboards, built-in community map & mod hub, localization & accessibility, and security/operations readiness |

See **[ROADMAP.md](ROADMAP.md)** or the live web view at **[vortexfps.org/roadmap](https://vortexfps.org/roadmap/)** for full feature checklists and current progress.

---

## Ecosystem

Vortex Arena spans a small set of focused repositories under **[github.com/VortexFPS](https://github.com/VortexFPS)**:

| Repository | Role |
|---|---|
| **[VortexArena](https://github.com/VortexFPS/VortexArena)** | Game client, dedicated server, simulation libraries, map editor, and core content |
| **[VortexLauncher](https://github.com/VortexFPS/VortexLauncher)** | Desktop installer/updater (Avalonia), `vortex` CLI, and dedicated server host runner |
| **[Conductor](https://github.com/VortexFPS/Conductor)** | Public server directory (master), fleet orchestrator, and matchmaking backend |
| **[VortexMaps](https://github.com/VortexFPS/VortexMaps)** | Map sources (`.map`/`.vmap`) and map compilation pipeline |
| **[VortexWebsite](https://github.com/VortexFPS/VortexWebsite)** | Source for [vortexfps.org](https://vortexfps.org) |

---

## Project Structure

```text
VortexArena/
├── project.godot               Godot 4.6.3 (.NET) project
├── VortexArena.csproj          Godot host (client + dedicated server)
├── VortexArena.sln             Full .NET solution
├── vx / vx.cmd                 Cross-platform task runner shim (tools/vx/)
├── src/                        Godot-free .NET libraries
│   ├── VortexArena.Common      Gameplay, physics, weapons, gametypes, mutators, framework
│   ├── VortexArena.Engine      Deterministic 72 Hz simulation, collision/traces, audio mixer
│   ├── VortexArena.Net         Wire protocol, prediction, reconciliation, rcon, Conductor DTOs
│   ├── VortexArena.Formats     Asset parsers (IBSP, MD3, IQM, DPM, VMap, Q3 shaders, pk3 VFS)
│   ├── VortexArena.Server      Dedicated server logic, commands, bans, eventlog
│   ├── VortexArena.Decor       Procedural map analysis, theme solver, fairness checks
│   ├── VortexArena.Modding     Wasmtime client mod sandbox, manifest, cache, offer protocol
│   ├── VortexArena.QuakeC      QuakeC VM and builtins (legacy compatibility mode)
│   ├── VortexArena.Legacy      DarkPlaces protocol client/server hosting (legacy mode)
│   └── VortexArena.SourceGen   Roslyn source generators and allocation analyzers
├── game/                       Godot host code (rendering, HUD, menus, editor, audio, net host)
├── modding-sdk/                Guest SDK and templates for WebAssembly client mods
├── data/                       Committed core content (textures, models, sounds, configs, licenses)
├── tests/VortexArena.Tests     xUnit test suite
├── tools/                      Build, packaging, profiling, QA, and roadmap tooling
├── docs/                       Player, developer, and server operator guides
└── planning/                   ADRs, subsystem specs, parity audits, and historical trackers
```

A core architectural invariant: **`src/` libraries have no Godot dependency.** Keeping gameplay, physics, formats, networking, and modding pure .NET makes them fast to unit-test and decouples simulation from the renderer.

---

## Developing & Contributing

Contributions are welcome—whether you are fixing a bug, tuning performance, improving the map editor, building a theme, or working on a roadmap milestone.

```bash
./vx doctor         # check toolchain, engine, and content status without changing anything
./vx setup          # install pinned Godot editor, export templates, and compiled maps
./vx build          # build the Godot host (Release by default; pass `debug` for Debug)
./vx test           # run the xUnit test suite
./vx run debug      # fast iteration loop using the Godot editor binary
./vx ci             # full local pre-push gate (build + tests + headless smokes)
```

Read **[CONTRIBUTING.md](CONTRIBUTING.md)** for the full contributor guide, coding conventions, architectural boundaries, and pull request checklist.

---

## Documentation

Browse the full index in **[docs/README.md](docs/README.md)**, or jump directly to a guide:

- **[Running & Building](docs/RUNNING.md)** — `./vx` workflows, Godot editor setup, launch flags, engine builds, and user data paths
- **[Dedicated Servers](docs/DEDICATED-SERVER.md)** — hosting `--dedicated` servers, `server.cfg`, stdin console, `rcon`, persistent bans, and `fs_rescan`
- **[Developer Console](docs/CONSOLE.md)** — `search`/`apropos`, `cvar_changes`, Tab completion, shortcuts, and `+command` flags
- **[Client Mods (WebAssembly)](docs/MODDING.md)** — running, hosting, and authoring sandboxed mods (`modding-sdk/`)
- **[Legacy Xonotic Mode](docs/LEGACY-MODE.md)** — joining stock DarkPlaces/Xonotic servers
- **[Performance Debugging](docs/PERF-DEBUGGING.md)** — FrameProfiler, hitch classification, and A/B benchmarking
- **[Networking & Movement](docs/TROUBLESHOOTING.md)** & **[`net_input_trace`](docs/NET-DEBUGGING.md)** — prediction/reconciliation knobs and packet-pipeline tracing
- **[Releasing](docs/RELEASING.md)** — release pipeline, pinned engine templates, and packaging
- **[Record Migration](docs/RECORD-MIGRATION.md)** — migrating Race, CTS, and CTF records from a Xonotic server
- **[Cvar Reference](docs/reference/CVARS.md)** — auto-generated inventory of console variables and prefix conventions
- **[Architecture & ADRs](planning/README.md)** — design decisions (`planning/decisions/`) and subsystem specifications (`planning/specs/`)

---

## License

Vortex Arena is free software licensed under the **[GNU General Public License v3.0 or later](GPL-3)** (GPLv3+), derived from the upstream Xonotic game codebase (`qcsrc/`). See **[COPYING](COPYING)** and **[GPL-3](GPL-3)** for full details.

- **Game content** under `data/` originates from Xonotic and is distributed under its upstream free-software/free-content licenses (see `data/licenses/`).
- **Godot Engine** is licensed under the MIT License (GPL-compatible); exported builds bundling the Godot runtime include Godot's copyright notice and MIT license text.
- The **Vortex Arena** name, emblem, and wordmark are project marks (not covered by an open license).
