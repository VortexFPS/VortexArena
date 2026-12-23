<!-- Generated from docs/roadmap.yaml by tools/render-roadmap.py. Do not edit by hand. -->

# Vortex Arena Roadmap

Vortex Arena is built in the open across three major release milestones—from a playable, self-contained Alpha with modern tooling and netcode, through a visually distinct and community-driven Beta, to a launch-ready 1.0 release.

**Live web view:** [https://vortexfps.org/roadmap/](https://vortexfps.org/roadmap/)  
**Source of truth:** [`docs/roadmap.yaml`](docs/roadmap.yaml) · **Last updated:** 2026-12-16

## Release overview

| Milestone | Status | Features | Checklist progress |
|---|---|---|---|
| [**Alpha**](#alpha) | In Progress | 7 (6 active, 0 complete) | 10/33 (30%) |
| [**Beta**](#beta) | Planned | 11 (2 active, 0 complete) | 3/45 (7%) |
| [**1.0**](#10) | Planned | 7 planned | 0/29 (0%) |

---

## Alpha

**Status:** In Progress — Deliver a self-contained, rebranded Vortex Arena alpha with responsive weapon/projectile prediction and netcode, a functioning in-game map editor, a reliable desktop launcher, sandboxed WebAssembly client mods, and official server master, orchestration, and matchmaking through Conductor.

### Menu, HUD & Branding Redesign

**In Progress** · UI & Brand · `VortexArena`

Replace the inherited Xonotic menu skin and HUD chrome with a clean, cohesive Vortex Arena front-end built on the Vortex design system.

- [x] Finalize the Vortex emblem, wordmark, color palette, typography, and UI design tokens
- [x] Complete the internal project, namespace, and default server-identity rebrand
- [ ] Redesign the main menu, server browser, lobby, settings, and pause screens
- [ ] Redesign the in-game HUD (health/armor, ammo, timers, kill feed, scoreboard, crosshair, and damage feedback)
- [ ] Ship dedicated Vortex Arena app icons (.ico, .icns, .svg), splash/loading art, and remove remaining legacy Xonotic branding

### Client-Side Weapon/Projectile Prediction & Enhanced Netcode

**In Progress** · Networking · `VortexArena`

Make online combat feel crisp and immediate at real-world pings by finishing client-side weapon and projectile prediction and hardening the authoritative netcode layer.

- [x] Authoritative 72 Hz simulation, ENet transport, per-render-frame movement prediction, reconciliation, and hitscan lag compensation
- [ ] Client-side weapon firing, refire cadence, reload, and weapon-switch prediction with smooth misprediction reconciliation
- [ ] Client-side projectile prediction with seamless visual handoff to authoritative server projectiles
- [ ] Netcode resilience under packet loss, jitter, and full matches (delta compression, snapshot pacing, bandwidth tuning, and pure-client edge cases)
- [ ] Multi-client internet playtesting and automated latency/loss soak verification

### In-Game Map Editor

**In Progress** · Creation Tools · `VortexArena`

Let mappers build, texture, light, validate, and playtest .vmap arenas directly inside the game without an external toolchain.

- [x] Single-file .vmap format, brush/patch/entity editing, CSG tools, blend-map painting, light baking, and two-tier build cache
- [x] Visual editor HUD, multi-workspace workflow (Blocks, Fly, Radiant, Decorate), shape builders, live map checker, and editor settings menu
- [ ] Merge the editor overhaul to main and complete live interactive usability and playtest passes
- [ ] Bake rendering occluders for .vmap builds and finish .map interop export with layer flattening
- [ ] Complete co-editing sync (host document handshake on join and guest-local undo)

*Related:* [Map editor backlog](https://github.com/VortexFPS/VortexArena/blob/main/planning/map-editor-backlog.md)

### Desktop Launcher & Updater

**In Progress** · Distribution · `VortexLauncher`

Give players and server operators one reliable shell to install, verify, update, and launch Vortex Arena—or compile custom branches from source.

- [x] Avalonia desktop app, vortex CLI, SHA-256 verified downloads, atomic installs with rollback, and source-build integration via ./vx
- [x] Dedicated server runner daemon (vortex runner) with local management API and Prometheus metrics
- [ ] End-to-end self-update verification on Windows (Velopack) and native desktop packaging/icons for Linux and macOS
- [ ] Provision minisign release-manifest signing over latest.json as the default trust gate
- [ ] Polish first-run setup, update notifications, and channel switching across Windows, Linux, and macOS

*Related:* [VortexLauncher repository](https://github.com/VortexFPS/VortexLauncher)

### Server Master (Conductor)

**In Progress** · Infrastructure · `Conductor`

Stand up Vortex Arena's own public server directory so dedicated servers register and players browse active games independently of legacy Xonotic masters.

- [x] Freeze the announce-v1 HTTPS protocol, DTOs, and cross-repo golden fixtures (Conductor.Protocol)
- [ ] Build and deploy Conductor.Master at conductor.vortexfps.org with UDP getinfo anti-spoof challenge checks, TTL expiry, and rate limits
- [ ] Wire modern HTTPS announce and server-browser listing into Vortex Arena alongside direct UDP ping and LAN discovery
- [ ] Seed official regional Alpha servers so new players always have live servers to join

*Related:* [Conductor repository](https://github.com/VortexFPS/Conductor)

### Matchmaking & Server Orchestration (Conductor)

**Planned** · Infrastructure · `Conductor`

Pair queued players into matches and spin up, configure, and manage game servers on demand across official and opt-in community hosts.

- [ ] Complete Conductor.Orchestrator outbound WebSocket agent enrollment, scoped grants, RBAC, and audit logging
- [ ] Automated fleet operations—on-demand server allocation, staged build updates, shared config templates, health checks, and crash recovery
- [ ] Conductor matchmaking queue service with mode/region selection, party-aware lobby formation, and automated server handoff
- [ ] In-game matchmaking UI (queue status, match-found ready check, automatic connect, and disconnect rejoin)

*Related:* [Conductor architecture plan](https://github.com/VortexFPS/VortexArena/blob/main/planning/conductor-master-orchestrator-plan.md)

### Sandboxed WebAssembly Client Mods

**In Progress** · Modding · `VortexArena`

Let modified or newer servers safely push client-side UI, HUD, and presentation mods to older clients inside a deny-by-default WebAssembly sandbox.

- [x] Wasmtime sandbox host (vortex_1 ABI), deny-by-default WASI stubs, memory/epoch watchdogs, and C# guest SDK
- [x] In-band server offer protocol, SHA-256 content-addressed download cache, off-thread compilation cache, and player consent rules
- [ ] Mount per-mod asset packs in isolated virtual-filesystem scopes with archive-bomb guards
- [ ] Add on-screen download progress, finalize consent prompt controls, and wire server-side mod messaging hooks
- [ ] Verify trap handling and packaged Wasmtime libraries across Windows, Linux, and macOS, update Wasmtime, and enable mods by default

*Related:* [Modding guide](https://github.com/VortexFPS/VortexArena/blob/main/docs/MODDING.md) · [Mod SDK](https://github.com/VortexFPS/VortexArena/blob/main/modding-sdk/README.md)

---

## Beta

**Status:** Planned — Transform Vortex Arena into a visually original, community-driven competitive shooter with fleshed-out weapons, new player and weapon models, decorated maps, legacy hardware optimization, accounts, voice chat, integrated pickups, tournaments, and community events.

### Procedural Map Decoration (Full Pipeline)

**In Progress** · Maps & Visuals · `VortexArena`

Mature the theme-driven procedural map decorator into a complete production system that dresses blockouts into detailed, competitively readable arenas.

- [x] Core room/architecture analyzer, deterministic solver, fairness checker, theme packs, and headless ./vx decorate CLI
- [x] Generate-then-edit workflow (automatic detection, then click, drag, add, erase and paint single decorations)
- [ ] Expand architectural kit geometry, surface weathering/overgrowth layers, lighting integration, and environmental detail across all themes
- [x] Procedural skies (67 presets with whole landscapes and planets around the map) and changing weather, with presets and sliders in the editor
- [ ] Refine competitive fairness and silhouette-clarity guarantees across rooms, doorways, and sightlines
- [ ] Publish creator documentation and polished tools for authoring custom community themes

### Visually Updated Maps

**Planned** · Maps & Visuals · `VortexMaps`

Upgrade the core arena map pool with refreshed materials, lighting, procedural decoration passes, and original Vortex Arena levels.

- [ ] Curate the core Beta map pool across Duel, DM, TDM, CTF, and team modes
- [ ] Apply modernized lighting, layered materials, and procedural decoration passes to flagship maps
- [ ] Ship original Vortex Arena maps authored end-to-end in the .vmap editor
- [ ] Validate sightlines, pickup readability, jump-pad arcs, and frame-time budgets across every shipped map

*Related:* [VortexMaps repository](https://github.com/VortexFPS/VortexMaps)

### New Player Models

**Planned** · Art & Content · `VortexArena`

Replace inherited upstream player models with original Vortex Arena character art built for crisp visibility at arena speeds.

- [ ] Design and build an original Vortex Arena character roster
- [ ] Author skeletal rigs, locomotion/combat/death animations, and clean tag/attachment points
- [ ] Support high-contrast team coloration, brightskins/forced-model options, and consistent silhouettes at range
- [ ] Provide LOD variants so large matches stay fast on older GPUs

### New Weapon Models

**Planned** · Art & Content · `VortexArena`

Replace inherited weapon art with cohesive, original first-person viewmodels, third-person worldmodels, and combat effects.

- [ ] Model original first-person viewmodels and third-person worldmodels for the core arsenal
- [ ] Create distinct equip, fire, reload, and idle animations alongside custom muzzle flashes, tracers, and projectiles
- [ ] Pair each weapon with clear, recognizable firing and impact sound design
- [ ] Support viewmodel customization (FOV, offset, left/right handedness, and hide-viewmodel toggle)

### Fleshed-Out Weapon & Ammo System Design

**Planned** · Gameplay · `VortexArena`

Establish Vortex Arena's own intentional weapon roles, ammo economy, and combat feel rather than relying on inherited defaults.

- [ ] Define distinct tactical roles, primary/secondary fire interactions, and counterplay across the arsenal
- [ ] Finalize ammo pools, pickup quantities, weapon-switch speeds, reload cadence, and map resource economy
- [ ] Maintain cleanly layered vortex-balance.cfg rulesets backed by live playtest data
- [ ] Publish clear player-facing weapon references and balance changelogs

### Performance Optimization for Legacy Computers

**In Progress** · Engine & Perf · `VortexArena`

Keep frame pacing smooth and competitive on older desktops, laptops, and integrated GPUs—not just high-end gaming hardware.

- [x] Built-in frame profiler with hitch classification, A/B perf harness, runtime texture compression, and ReadyToRun exports
- [ ] Add low-spec graphics presets, render-scale/upscaling controls, and a lean fallback rendering profile for older GPUs
- [ ] Trim RAM/VRAM budgets and eliminate asset/shader streaming hitches on 4–8 GB systems
- [ ] Establish repeatable legacy-hardware frame-time targets and verify them before every release

*Related:* [Performance debugging playbook](https://github.com/VortexFPS/VortexArena/blob/main/docs/PERF-DEBUGGING.md)

### Voice Chat Support

**Planned** · Social & Audio · `VortexArena`

Provide fast, built-in in-game voice chat so teams and parties can coordinate without leaving the game.

- [ ] Low-latency Opus voice channels supporting team, party, and optional all-talk/proximity modes
- [ ] Push-to-talk, voice-activation threshold, input/output device selection, and per-player volume/mute controls
- [ ] Minimal speaker-activity overlay integrated into the HUD
- [ ] Server-side voice moderation controls (mute, gag, and opt-out cvars)

### Vortex User Accounts

**Planned** · Platform & Social · `Conductor`

Introduce unified Vortex accounts across the game client, launcher, website, and Conductor services.

- [ ] Account creation, secure authentication, and profile management across web, launcher, and game
- [ ] Persistent handle, avatar, clan tag, match stats, and moderation state tied to one identity
- [ ] Seamless single sign-on handoff from VortexLauncher into the game client
- [ ] Preserve full offline, LAN, and guest play so an account is never required for local games

### In-Game Tournament Brackets & Friends System

**Planned** · Social & Competitive · `VortexArena`

Bring social play and structured tournaments directly into the Vortex Arena menu and match lifecycle.

- [ ] Friends list with live presence, current match status, party invites, and one-click join or spectate
- [ ] Built-in tournament bracket creation and management (single/double elimination and round-robin)
- [ ] Automated match scheduling, ready checks, map vetoes, and score reporting coordinated through Conductor
- [ ] Live interactive bracket viewer in the game menu and on the web

### Integrated Pickup Queue (Game & Launcher)

**Planned** · Social & Competitive · `VortexArena`

Move organized arena-FPS pickup games (PUGs) out of chat bots and into a native queue shared by both the game client and VortexLauncher.

- [ ] Mode-specific pickup queues (Duel, 2v2 TDM, 4v4 CTF, Clan Arena) synchronized between the game and launcher
- [ ] Native desktop notifications from VortexLauncher when a queue nears full or pops
- [ ] Captain drafting or skill-balanced team splits, ready checks, and substitute backfill
- [ ] On-demand Conductor server provisioning and automatic connect when a pickup starts

### Community Event Calendar & Promotion System

**Planned** · Community · `VortexWebsite`

Give communities, clans, and cup organizers a first-class way to schedule and publicize their own events across the Vortex ecosystem.

- [ ] Structured event submission flow for community playtests, weekly pickups, cups, and mapping contests
- [ ] Unified event calendar surfaced in-game, in VortexLauncher, and on vortexfps.org with automatic local timezone display
- [ ] One-click RSVP, reminders, and direct links to event brackets, rules, Discord, or live servers
- [ ] Organizer permissions and moderation safeguards to keep listings trustworthy and spam-free

---

## 1.0

**Status:** Planned — Launch Vortex Arena 1.0 on Steam and standalone platforms with server-side anti-cheat, welcoming new-player onboarding, esports and replay tools, a built-in community map and mod hub, accessibility and localization, and launch-grade security.

### Steam Support

**Planned** · Distribution · `VortexArena`

Ship Vortex Arena on Steam with native Steamworks integration while maintaining full cross-play with standalone launcher installs.

- [ ] Steam store page, Windows/Linux/macOS depots, and automated release publishing
- [ ] Steamworks authentication linked to Vortex accounts for shared friends, stats, and matchmaking
- [ ] Steam rich presence, friend invites, join-game support, and optional Steam Cloud config sync
- [ ] Full GPLv3+ and Steam distribution compliance review

### Server-Side Anti-Cheat & Fair Play

**Planned** · Integrity & Security · `VortexArena`

Protect competitive integrity primarily on the authoritative server—without invasive kernel drivers—combining visibility gating, movement and input analysis, and repeat-offender ban enforcement.

- [ ] Server-side visibility and occlusion culling so clients never receive hidden enemy positions (wallhack mitigation)
- [ ] Movement and physics anomaly detection (impossible acceleration, strafe/bhop timing patterns, speed and teleport manipulation)
- [ ] Mouse kinematics, aim-snap, trigger timing, and activity/input analysis for aimbot and triggerbot detection
- [ ] Automated flagging with server-side demo/telemetry capture and human-reviewable evidence to keep false positives near zero
- [ ] Repeat-offender and ban-evasion enforcement across official Conductor servers and opt-in community ban lists, backed by a transparent appeal process

### New-Player Onboarding & Interactive Tutorials

**Planned** · Player Experience · `VortexArena`

Lower the arena-FPS skill barrier so brand-new players learn movement, weapons, and map control before jumping into competitive matches.

- [ ] Interactive movement tutorial teaching strafe-jumping, bunnyhopping, air control, and rocket/blaster jumping with live visual feedback
- [ ] Guided weapon range and pickup-timing lessons covering the full core arsenal
- [ ] Polished solo practice and graduated bot difficulty progression
- [ ] Streamlined first-run setup for mouse sensitivity, FOV, audio, and keybinds

### Spectator, Replay, Broadcast Tools & Leaderboards

**Planned** · Competitive · `VortexArena`

Equip competitive players, demo reviewers, and tournament casters with broadcast-grade tools alongside persistent skill ratings and leaderboards.

- [ ] Demo recording and playback with timeline scrubbing, playback speed controls, and automatic highlight bookmarks
- [ ] Broadcast spectator HUD (player status bar, item timers, free-cam, chase-cam, auto-director, and streamer mode)
- [ ] Skill ratings (MMR), match history, and player performance stats
- [ ] In-game and web leaderboards for competitive modes and Race/CTS time trials

### In-Game Community Map Repository & Mod Hub

**Planned** · Modding & Content · `VortexArena`

Let players browse, install, and share community maps and sandboxed WebAssembly mods directly inside Vortex Arena.

- [ ] In-game browser for community .vmap/.pk3 maps and WASM client mods with search, tags, screenshots, and ratings
- [ ] One-click install, SHA-256 verification, version updates, and automatic server-content downloads
- [ ] Creator upload and review workflow directly from the editor or CLI
- [ ] Stable 1.0 Mod SDK interface and compatibility guarantees for mod authors

### Localization & Accessibility

**Planned** · Player Experience · `VortexArena`

Ensure Vortex Arena is welcoming, legible, and playable across languages and visual/audio accessibility needs.

- [ ] Colorblind-safe team and HUD palettes paired with shape and icon indicators
- [ ] Configurable HUD scaling, high-contrast options, reduced-motion mode, and visual directional audio cues
- [ ] End-to-end UI localization pipeline, Unicode/CJK font support, and community translation workflow
- [ ] Localized UI text while keeping console and config numeric parsing locale-invariant

### Security Audit, Crash Telemetry & Legal/Moderation Readiness

**Planned** · Integrity & Operations · `Conductor`

Verify every security boundary and operational safety net ahead of wide public release.

- [ ] Dedicated security audit covering the WebAssembly mod sandbox, legacy QuakeC VM, network parsers, and Conductor APIs
- [ ] Opt-in crash reporting and anonymized minidump collection to diagnose launch crashes rapidly
- [ ] In-game reporting, moderation tooling, ban appeals, Terms of Service, and Code of Conduct
- [ ] Privacy policy and GDPR user-data export and deletion flows for Vortex accounts

---

## Updating this roadmap

The roadmap is maintained in [`docs/roadmap.yaml`](docs/roadmap.yaml) alongside the code so status updates can land in the same pull request as the feature itself:

1. Edit `docs/roadmap.yaml` (flip checklist items to `done: true`, update feature status, and bump `updated`).
2. Regenerate `ROADMAP.md` and `docs/roadmap.json`:

   ```bash
   python tools/render-roadmap.py
   ```

3. Commit all three files together. Once merged into `main`, [https://vortexfps.org/roadmap/](https://vortexfps.org/roadmap/) picks up the updated `docs/roadmap.json` automatically.
