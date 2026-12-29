# Vortex Arena Documentation

Guides for playing, developing, operating dedicated servers, and debugging Vortex Arena.

## Getting Started

- **[README](../README.md)** — project overview, quick install options (VortexLauncher, release archives, `./vx`), and repository map
- **[Roadmap](../ROADMAP.md)** — release milestones (**Alpha**, **Beta**, **1.0**) and feature checklists (live at [vortexfps.org/roadmap](https://vortexfps.org/roadmap/))
- **[Contributing](../CONTRIBUTING.md)** — developer setup, `./vx` workflow, coding & architecture rules, and pull request checklist

## Running & Playing

- **[Running & Building](RUNNING.md)** — toolchain setup, `./vx run` vs `./vx run debug`, launch flags, user data paths (`~/XonData`), building Godot from source (`ppc64le`), visual QA, and bot-player / neural-bot options
- **[Render Scale & Upscaling](RENDER-SCALE.md)** — in-game 3D render scaling (`r_viewscale`), FSR 1 / FSR 2.2 (`r_upscaler`), OpenGL Compatibility fallback, and reproducible Fuse checks
- **[Developer Console](CONSOLE.md)** — `search`/`apropos`, `cvar_changes`, Tab completion, shortcuts, `+command` boot flags, and alias dispatch
- **[Client Mods (WebAssembly)](MODDING.md)** — enabling, consenting to, testing, and serving sandboxed WebAssembly client mods (see also [`modding-sdk/README.md`](../modding-sdk/README.md))
- **[Demos & Video Capture](DEMOS.md)** — recording and replaying `.xgd` demos, rewind and `demo_*` timeline commands, bookmarks, camera directors, and rendering clips to video (`--capture*`)
- **[Legacy Xonotic Mode](LEGACY-MODE.md)** — joining stock DarkPlaces/Xonotic servers, configuration isolation, DarkPlaces audio mixer, and renderer comparison commands
- **[Weapon Prediction & Effects](WEAPON-PREDICTION.md)** — shots, hits and projectiles shown ahead of the server, and what players and servers can choose
- **[Map Cameras, Previews & Minimaps](MAP-MEDIA-PIPELINE.md)** — the cameras behind the join menu, saving your own, and `tools/capture-map-media.py`, which takes the 1080p previews and the radar's minimaps
- **[Skies & Weather](ATMOSPHERE.md)** — procedural sky and weather presets, the editor panel, map keys, `target_weather`, and the quality settings

## Server Operators & Releases

- **[Dedicated Servers](DEDICATED-SERVER.md)** — hosting `--dedicated` servers, `server.cfg`, stdin console, `rcon`/`srcon`, persistent bans, event logs, `fs_rescan`, and exit codes
- **[Record Migration](RECORD-MIGRATION.md)** — offline tool for verifying and migrating Race, CTS, and CTF records from a Xonotic `server.db`
- **[Releasing](RELEASING.md)** — cutting GitHub Releases, pinned engine templates, platform archives, and macOS caveats

## Debugging & Reference

- **[Performance Debugging](PERF-DEBUGGING.md)** — FrameProfiler, hitch classes, `tools/perf-run.*`, A/B captures, and EventPipe sampling
- **[Movement & Networking Troubleshooting](TROUBLESHOOTING.md)** — prediction, reconciliation, send-rate cvars, and known fixes
- **[Net Input Tracing (`net_input_trace`)](NET-DEBUGGING.md)** — step-by-step packet pipeline tracing and failure signatures
- **[Cvar Reference](reference/CVARS.md)** — auto-generated inventory of console variables, authority prefixes, and config persistence rules

## Architecture & Historical Design Docs

Architecture Decision Records (ADRs), subsystem specs, parity audits, postmortems, and archived migration playbooks live under **[`planning/`](../planning/README.md)** (including archived July 2026 migration docs in `planning/legacy/`).
