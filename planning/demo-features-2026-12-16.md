# Demo, relay and camera features — plan (2026-12-16)

> **In-game verification:** the consolidated manual checklist for this round (what to run, what to expect,
> PRIORITY items first) is [`demo-features-verification-2026-12-17.md`](demo-features-verification-2026-12-17.md).

Branch: `feature-demo-merge` (local; main is merged in regularly). Work happens in one git worktree per
feature, branched from this branch, and merges back here. This doc is the shared brief for every worktree:
read it first, then the specs it cites. Sections 1–4 come from a read-only mapping pass over the docs and code
(13 agents, each claim checked by a skeptic); the full per-area reports, with path:line evidence, are in
`_scratch/demo-features-areas-2026-12-16.json` in the main checkout (gitignored, not in worktrees).

## 0. Requests and the owner's decisions

Requests (repo owner):
1. **Relay servers** — duel players get a private server; spectators connect to a relay instead.
2. **Programmable camera paths** for demos — verify, polish UI/UX. (Mapping found it is *designed only*:
   `specs/cinematic-playback-scripts.md`, status "not started"; nothing in code.)
3. **Action camera** — third-person camera that spawns in the followed player's current room, aims around
   them / at what they look at, moves room to room with them.
4. **Rewind must be reliable in all scenarios**; replay/rewind deterministic.
5. **Paths macroable / scriptable** for recording paths, frag movies, clip dumps.
6. **Backward compatible with legacy DarkPlaces `.dem` demos** via the QuakeC VM.

Decisions (2026-12-16):

| Topic | Decision |
|---|---|
| Determinism bar | **Same picture after any seek**: after seek/rewind, the same set of effects, sounds, kill feed, animations as on first playback. **Bit-identical frames under video capture** (fixed-step). |
| Demo format | **One batched v3** bump (score blocks, per-player view angles, loop-sound index, DemoKind + recorder netId, marker sidecar, asset manifest — spec §15). **Keep a v2 reader**: old demos still play with reduced features. |
| Relay topology | **Game server pushes** its omniscient feed to a **separate headless relay process** (`--relay`); spectators connect to the relay. |
| Relay delay | **Programmable**, including **zero**. (Server sets the minimum; e.g. a competitive duel may require one.) |
| Relay viewers v1 | Shared live timeline; **relay records `.xgd`**; **per-viewer DVR rewind**; **spectator chat can reach players** (configurable). |
| Legacy `.dem` | Rewind = **restart + headless fast-forward** (later: a post-signon checkpoint). Camera paths / action cam **override the CSQC view at the renderer** (HUD/viewmodel hidden). Amend `demo-replay-and-spectator.md` §1's non-goal: no `.dem` *format* compatibility, but playback features apply. |
| Path API | **All of:** console commands + aliases (`campath_*`, `demo_at <t> <cmd>`, `demo_seek/speed/step`), JSON `.xgcs` files, CLI batch flags (`--capture-script/-range/-bookmark`), **and a WASM mod API** (`IModHost` camera members — reviewed like a new network message, per CLAUDE.md). |
| Video export | **In scope this round** (T65), in parallel with camera paths. |
| Mod camera API (2026-12-17) | **Approved, plus demo time control**: the four members proposed in `demo-replay-and-spectator.md` §8 (camera state read, request director, set pose, release), behind a `camera` capability, presentation-only, never over a playing client's eye. **Plus** mods may drive `demo_seek/speed/pause/step/demo_at` in a **local replay only**, never on a relay or shared timeline. |
| Capture scope (2026-12-17) | **Demos only.** No live-play capture. |
| Relay viewer control bar (2026-12-17) | **Yes**: relay viewers get the replay control bar, via a new relay-to-viewer timeline-state message. |
| Recorder gaps (2026-12-17) | **Record all**: gametype status panels, item respawn timers, waypoints/sprites, the first-person owner block, attached damage, map vote — replays and relay viewers match a live spectator. **Implemented 2026-12-17** (branch `demo/recorder-gaps`; spec §5, §18.10): additive v3 state channels 5–9 + `NetControl.ReplayFollow`; **2026-12-19**: the Race/CTS panels, the Assault role icon (channel 10) and `OnslaughtDestruction` (channel 11) too, live as well as recorded; still open: `ClientInit`, warpzone state, followed accuracy/punch (spec §18.10). |
| Action cam on live legacy servers (2026-12-17) | **No**: Vortex servers, native replay, `.dem` playback and relays only. |
| Camera-path editor UX (2026-12-17) | **All of**: player picker + per-key/shot look-at toggle, Save As / Load dialogs, per-export settings dialog, `.dem` script list + export (needs `.dem` capture). |
| Defaults taken (2026-12-17) | The action cam's profiler scope stays nested under `camhost` (counted once); relays are advertised via getinfo keys only, master wire format unchanged; capture rehearsal on by default under capture; the visual seed cvar keeps the `demo_` prefix. |
| Action cam | **Everywhere**: replay, relay viewers, **and live spectating** on normal servers. |

New TODO ids: T76 replay-core, T77 camera-core, T78 format v3, T79 action cam, T80 relay, T81 legacy timeline.
Camera paths stay T75 (renumbered from a duplicate T66); video capture stays T65.

## 1. State of play

Legend: **D** = designed in a doc only; **I** = implemented in code; **T** = implemented and tested; **—** = not present at all.

| # | Request | Status | What exists, with evidence |
|---|---|---|---|
| 1 | Relay servers (private duel plus spectator relay) | **—** (no design, no code) | No spec or ADR covers it. A relay can be built from existing parts. `IDemoSink` is an omniscient tap taken before per-client PVS and privacy filtering (`DemoRecorder.cs:13-24`, taps at `ServerNet.cs:3031,4669,4835,4893`). `IReplayEntitySource` injection is at `ServerNet.cs:3278-3282`. The replay host is already an ENet listen server (`NetGame.cs:639-657`). Gaps: Writer and Reader require seekable streams (`DemoFormat.cs:320,488`). Score, MatchState, chat and fireball blasts are not tapped. There is no join password (`ServerNet.cs:1167`). Only one DemoSink is allowed. The ServerNet tap has no test. |
| 2 | Programmable camera paths | **D** only (the owner's "mostly implemented" is wrong) | Full design in `cinematic-playback-scripts.md` (status "not started", `:9`). `CinematicScript`, `.xgcs`, a Scripted mode and `CinematicEditor` do not exist, and git history has no such code. What can be built on: the `DemoPlayback` playhead API (**T** for seek, pause and positive speed only), the `SpectatorCamera` FreeFly/chase Follow (**I**, untested, no public pose API) and `ReplayControlBar` (**I**, hardcoded keys). Video capture T65 is also **D** only (`video-capture.md`). |
| 3 | Action camera (room-anchored, third person) | **D**, partially (spec §8.3 Director, `demo-replay-and-spectator.md:301-307`). It has no room concept. | Usable parts: `BspPvs` FindLeaf/ClustersVisible (**T**, `BspPvsTests`) and `ChaseCamera` box-traced placement (**I**, zero tests, not warpzone-aware despite its comments, `ChaseCamera.cs:173,245`). `.vmap` maps have no PVS (`NetGame.cs:2859`). Replay Follow does no trace (`SpectatorCamera.cs:138-143`). Per-player view angles are not recorded (format v3 item 2). |
| 4 | Reliable, deterministic rewind | **I**, partially tested | The keyframe index, seek, pause, speed and the event window are **T** (`DemoFormatTests.cs:89-295`, 9 facts). Smooth rewind with speed < 0 is **I** but untested (`DemoPlayback.cs:134-139`). §7 ClearTransients and loop-sound reconstruction are **D** only (no grep hits). Entity state at time T is deterministic; what the viewer sees and hears is not. |
| 5 | Macro and API control of paths | **D** (cinematic §6/§8, bookmarks §17) | No `campath_*`, `demo_rewind`, `demo_step` or demo-time trigger exists. `demo_speed` rejects values ≤ 0 (`NetGame.cs:1927`). `defer` runs on the sim clock, not the playhead (`Commands.cs:1030`). `IModHost` has no camera members. |
| 6 | Legacy `.dem` compatibility | Playback **T**, forward only. Seek, rewind and camera override are **—**. | `DpDemoReader` and `LegacyClientSession.PlayDemo` (`:190-294`). Pause is a developer aid only. `playdemo` is refused in-session (`LegacyGame.cs:894`), and client `slowmo` is ignored (`DpClientClock.cs:67`). CSQC random is unseeded (`LegacyGame.cs:327`). The QcVm has no snapshot support. There is one camera choke point (`GodotLegacyPresentation.Scene.cs:1298-1320`). The stock CSQC `camera_enable` gets no input during demos (`LegacyGame.cs:1280`). Spec §1 calls `.dem` compatibility a non-goal (`:33`). |

## 2. Plans and decisions to honor

- **Two-clock model** (spec §3 `:86-110`): the sim and snapshot clock run on real time, and the playhead runs at realΔ×speed. A seek sets Teleported on all entities; smooth rewind does not. The viewer camera is never part of the demo.
- **Events across time control** (§7 `:243-258`): events fire forward only, in the window (t_prev, t_now]. A seek must call `ClearTransients()` and rebuild active loops from a loop-sound index.
- **Events are stored as raw wire packets** (§15 `:438-450`). Anything that reads deeper goes through a `DemoEventIndex` decode layer. Markers go in a typed sidecar.
- **Format v3 is one batched bump** (§15 `:452-473`): score blocks, per-player view angles, loop-sound index, DemoKind plus recorder netId, marker sidecar and asset manifest, together. Trailers stay engine-readable (§16 rule 1).
- **Rewind performance:** if it gets slow, add a decoded-keyframe cache. Never go back to all-in-RAM decoded frames (§15 `:489-492`).
- **Shared multi-viewer time control stays deferred** (§9, §15 `:493`). A relay should therefore start with a shared live timeline.
- **Cinematics** (locked 2026-06-13): the evaluator is a pure, Godot-free `EvaluateAt(t_demo, IEntitySampler)`. It uses Catmull-Rom position, slerp orientation, per-key ease, look-at, and Cut/Blend between shots. Shot sources are Cinematic, Follow, FreeStatic and Director. Poses are in Quake space. Scripts are side-car JSON `.xgcs` files validated by buildParity, and they never mutate the `.xgd`.
- **Video capture:** Movie Maker enabled at launch, AVI always, an optional ffmpeg transcode, and a perspective fixed for the whole capture. Clip dumps go through `--capture-range` and `--capture-bookmark` (§17.6).
- **Bookmarks** (§17): a bookmark seek lands at tick − `demo_bookmark_pre` (10 s). Replay keys must be bindable commands.
- **Roadmap order** (`TODO.md:696`, spec §15 `:475-485`): v3, then T62b, then T63 polish (ClearTransients, loops, scoreboard, first-person Follow, Director, markers), then T64/T65, then T66. **Non-goal:** no re-simulation; recorded entities stay kinematic (§1 `:29-35`).
- **House rules** (CLAUDE.md): every new per-frame system ships with a `Prof.Sample` scope in `TopLevelNodeScopes`. `SpectatorCamera` and `ReplayControlBar` already violate this. Any `IModHost` addition gets the same review as a new network message. Run only one game-client job at a time, so test relays with headless or unit harnesses. Perf-relevant changes need `vx perf-smoke`.
- **Housekeeping:** TODO ID **T66** is used twice (`TODO.md:668` FilterItem, marked done, and `:699` cinematics). Renumber it before new worktrees cite it. The T63 headline overclaims "Director" and view-angle recording.

## 3. Top rewind and determinism bugs

1. **Main thread and sim worker race on replay state (CONFIRMED).** `wantThreaded` does not exclude replay (`NetGame.cs:1119-1122`). `Advance`, `Seek` and `RebuildAt` call `_current.Clear()` on the main thread (`NetGame.cs:5112`, `DemoPlayback.cs:170`) while the worker enumerates the same dictionary in `CopyEntities` (`ServerNet.cs:3278`). `BroadcastRaw` events also bypass the worker outbox (`ServerNet.cs:714-719`), so events and snapshots can arrive in either order. *Scenario:* in a windowed replay, holding R or dragging the scrub bar gives flicker, torn entity sets or "Collection was modified".
2. **Event packets keep the original entity ids while snapshot ids are remapped by +8192 (CONFIRMED).** Remapping happens only at `DemoPlayback.cs:216-235`. Packets pass through byte for byte. Looping sounds and stops are keyed by `SourceNetId` (`NetGame.cs:15359-15377`). *Scenario:* recorded player #1 equals the viewer's LocalNetId. Their Arc loop follows the camera, or predict-fire dedupe suppresses their shots. Other emitters do not follow their entities.
3. **No transient reset after a seek or rewind (CONFIRMED).** Particles, decals, gibs, one-shot sounds, the kill feed and centerprints all survive. Re-crossing a span adds new feed entries while the old ones stay on screen.
4. **Teleported is lost when several ticks are folded into one (CONFIRMED).** This happens on fast-forward, on hitches and on every rewind step (`ServerNet.cs:3459`, `DemoPlayback.cs:180-213`). Teleported is also cleared for segments that unfold through a warpzone (`SnapshotInterpolation.cs:121-128`). *Scenario:* rewinding across a respawn lerps the model across the map.
5. **Recording-clock time fields are compared with the replay-world clock (CONFIRMED).** Affected fields include `AnimActionTime`, `OrbExpire` and hit/kill time. *Scenario:* torso action overlays and effect timers are wrong throughout replay.
6. **Client visual clocks ignore demo pause and speed (CONFIRMED).** `ClientRenderTime.Scale` follows only slowmo (`NetGame.cs:5104`). *Scenario:* when paused, smoke drifts and legs keep cycling. During rewind, players moonwalk.
7. **The playhead is a float sum of variable wall-clock frame deltas, and slow motion stair-steps (CONFIRMED).** There is no sub-tick interpolation. The seek test compares against a single `Advance(2.5f)` call and discards `expected` (`DemoFormatTests.cs:110-147`).
8. **SpectatorCamera drops the follow target permanently when the target is missing,** for example after seeking to before a spawn (`:138-148`). After any seek it glides through walls, and that glide is by design (`:23-25`).
9. **Smaller issues (CONFIRMED):**
   - `demo_seek nan` freezes the playhead.
   - The playhead moves before the keyframe check.
   - Rewind is unreachable from the console.
   - Clicking the slider steals arrow-key focus (Step 0.001).
   - After rewinding to 0, the label still shows "◀1×" and it takes two presses of P to resume.
   - Stopping the recorder races the worker during shutdown (`NetGame.cs:4831` runs before the join at `:4870`).
   - Float32 server time loses half-tick resolution after about 18 h on one map.
10. **Untested paths:** negative speed; backward seek on an instance that has already played; end-reached followed by rewind; cuts mid-frame; anything threaded; anything on the client side.

## 4. Worktree breakdown

`NetGame.cs` is the main overlap risk, especially `SetupDemoHooks` `:1804-1995` and the replay drive `:5106-5118`, because main keeps being merged in. The first change should move demo and replay wiring into a new partial file (`NetGame.Replay.cs`). That keeps later conflicts out of the huge file.

**Foundation, landed first and sequenced:**

- **WT-A `replay-core`** (blocks everything else; owns request 4)
  - Force replay single-threaded, or run `Advance` and the event drain on the sim thread.
  - Remap `SourceNetId` and other entity references in events, by decoding them through a minimal `DemoEventIndex`.
  - Add the `ClearTransients()` seam (ClientWorld, EffectSystem, decals, gibs, casings, sound pool, HUD feeds), driven by replay timeline discontinuities ONLY. *(Amended 2026-12-16: a camera cut must never call it — the signal is one-way, replay discontinuity → `CameraDirectorHost.TimelineDiscontinuity()`; see spec §8 "Replay/camera boundary".)*
  - Stamp Teleported when multiple ticks are folded, and on spawn/despawn diffs during rewind.
  - Rebase server-time fields.
  - Add a fixed-step playhead option (double or tick-integer) and drive client visual time from the playhead.
  - Guard against NaN, and fix the ReplayControlBar defects.
  - Add an `IReplayTimeline` interface and bindable commands: `demo_seek ±rel`, `demo_speed <neg>`, `demo_step`, `demo_time`, and a demo-time trigger `demo_at <t> <cmd>`.
  - Add the missing tests: negative speed, accumulated-dt parity, backward seek after play, end then rewind, mid-frame truncation.
  - Files: `DemoPlayback/Format/Recorder.cs`, the NetGame partial, `ServerNet.cs`, `ClientWorld.cs`, the effect pools, `ReplayControlBar.cs`, `DemoFormatTests.cs`.
- **WT-B `camera-core`** (small; can run in parallel with A)
  - `ICameraDirector`, `ViewPose`, `IEntitySampler` and `IWorldQuery` in pure C#.
  - A mode host in `SpectatorCamera` with a public Quake-space pose get/set.
  - Sample targets at the render clock, not `LatestServerTime`.
  - Route Follow through traced chase placement (the spec says to reuse FirstPersonView/ChaseCamera), and add warpzone-aware traces.
  - Re-acquire a lost follow target.
  - Add Prof.Sample scopes.
  - Files: `SpectatorCamera.cs`, `ChaseCamera.cs`, `FrameProfiler.cs`, and `CollectSpectatorTargets` in the partial.
- **WT-C `format-v3`** (after A, and only with the owner's approval): one bump covering score blocks, view angles, loop index, DemoKind, marker trailer and manifest. Loop-sound reconstruction and the replay scoreboard come with it. **High overlap with A** on `DemoFormat.cs`, which is why they are sequenced.
  - **Status (2026-12-16, branch `demo/format-v3`):** implemented — layout in the spec §5 "As implemented", consumers in §7, §15 and §17. Chat privacy as decided: public always, team/spectator only in server demos, private never. Left for later: client-demo kind (T62b), per-recipient waypoint/items-time/gametype-status blocks, per-player HUD stats for first-person follow, the `.xgb` sidecar and F11 bind (§17).
  - **Chat (T78, found in the T76 review 2026-12-16).** Chat is not recorded at all: `say`/`say_team`/`tell` go out as `NetControl.ServerPrint` through `ServerNet.BroadcastPrint` / `SendChatToPlayer`, and neither has a `DemoSink` tap (the only event taps are effects, sounds and broadcast notifications, `ServerNet.cs` `FlushEffects`/`FlushNotifications`). So a seek cannot rebuild chat, and `NetGame.Replay.cs` `ReplayPresentationSink.ClearTransients` only clears it. Today the replay chat panel holds nothing but the replay host's own live prints, which do not belong to the playhead, so that clear is at best neutral. To do: tap public chat (`BroadcastPrint`, plus team chat for an omniscient recording; never `tell`) as a reliable event packet; let `DemoPlayback.CollectRebuildWindow` collect those packets beside `ReliableBundle`; route rebuilt lines into `ChatPanel` backdated by their age (the panel needs an `AddLine(line, ageSeconds)`); and keep live replay-session prints out of the clear. The packet fits the existing event frame. Only the decision on team and private chat privacy needs the owner, and it belongs with the v3 bump.

**Feature worktrees, which can run in parallel once A and B land:**

- **WT-D `camera-paths`** (requests 2 and 5)
  - `CinematicScript` with `EvaluateAt`, `.xgcs` IO and tests.
  - Scripted mode, `campath_*` commands, record-by-flying, and keyframe markers in the bar.
  - `CinematicEditor`, then the menu dialog.
  - **Status (2026-12-17, branch `demo/editor-ux`, editor UX follow-up):** the four approved items are built: the
    player picker and look-at toggles in the editor, Save As / Load dialogs, the per-export settings dialog, and
    `.dem` script lists + export (the capture runner renders a `.dem` through a legacy render child). Integration
    review fixes: director shots name a subject (or the followed player), shifted samplers keep memo identity, `.dem`
    action shots fall back to the interactive action camera. Cinematic spec §15, video-capture spec §11.8. Not
    built: the in-replay editor over a `.dem` (console only there).
  - Main files: new files under `src/VortexArena.Net/Demo/`, `game/hud/`, and the partial.
  - Overlap: low, limited to `ReplayControlBar`.
- **WT-E `action-cam`** (request 3)
  - A pure `ActionCamDirector` with a room heuristic (PVS cluster plus line of sight, with a trace fallback for `.vmap`), anchor scoring, and cut-with-hysteresis.
  - Evaluable at an arbitrary demo time so it can serve as a Director shot source for D.
  - **Status (2026-12-17, branch `demo/action-cam`):** implemented — `ActionCamDirector` registered as `action` on
    the native host (replay, live spectate, relay) and the legacy override; time-pure shot source for T75
    (`TryCreateShotSource`); `cl_actioncam_*`, `camera_follow` (live: one +attack / +attack2 press). Spec §8
    "Action camera (T79)". Review round 2026-12-17: split halls and open ground no longer cut, bounded flood cost,
    time-pure hand-over between trajectories, rewind holds the shot. Not yet tuned on real maps in a window. Open:
    legacy LIVE connections have no action camera (owner: does "normal servers" include stock servers?); the
    nested `actioncam` profiler scope is not in `TopLevelNodeScopes` (owner OK needed, see the T79 report).
  - Overlap: medium with D, through the mode enum in `SpectatorCamera`.
- **WT-F `relay`** (request 1)
  - Two parts can start **immediately**: a join password or allowlist, and spectator redirect.
  - A streaming frame codec split from Finish/index, a fan-out `IDemoSink`, and an uplink.
  - A ring-buffer `IReplayEntitySource` with a delay, `ConfigureRelay`, `--relay`, and a master announce field.
  - The HUD needs the score blocks from C. It depends on A's threading and id-remap fixes.
  - Files: `ServerNet.cs` (taps, handshake), `NetProtocol.cs`, new files under `src/VortexArena.Net/Relay/`, `Shell.cs`/`Main.cs`.
  - Overlap: `ServerNet.cs` with A.
  - **Status (2026-12-17, branch `demo/relay-bar`):** the viewer control bar (owner decision row above) is
    implemented: relay-to-viewer `RelayTimeline` message behind a handshake feature flag, `RelayTimelineProxy` driving
    `ReplayControlBar` (scrub limited to the buffer, LIVE, time behind live, marker ticks), `sv_relay_timeline_rate`;
    refused relay seeks name the buffer. Spec §18.5 "Viewer control bar".
- **WT-G `legacy-timeline`** (request 6)
  - An `IReplayTimeline` implementation for `.dem`: restart, then step headless to the target, with an optional snapshot just after signon.
  - Seed CSQC RNG and DirtyTime from the demo.
  - Honor client timescale.
  - A user restart verb that keeps server-stuffed `playdemo` refused.
  - A camera-override sink at RenderScene that hides the HUD and viewmodel and moves the listener.
  - Fix the CSQC replay tests to use the bundled demos.
  - Overlap: low, all in `src/VortexArena.Legacy` and `game/legacy`.
- **WT-H `video-capture`** (T65; prerequisite for frag movies and clip dumps): `VideoCaptureHook`, the `--capture-*` flags, and fixed-step drive with sv_threaded forced to 0. It can run in parallel with D after A.
  - **Status (2026-12-17, branch `demo/capture-hardening`):** capture hardening toward bit-identical frames done in
    code (video-capture.md §11.7 "Hardening"): shader `TIME` rewrite is a tokenizer (comments, strings, members,
    includes), registered at boot before any shader; scene/file shaders adopted at runtime; particle
    preprocess pinned to whole steps and scene particles reseeded on restart and restarted at the seek; rehearsal
    always on (owner default, the only kind) plus a clip asset scan that preloads models/sounds from the demo; audit
    extended to `src/` visual code with per-line `// capture-audit:` reasons and no vacuous pass; the session's
    camera tunables pinned onto the render child. Review round (same day): no `.tres` text rewrite (dead code; resource
    shaders are rewritten on the loaded `Shader`), declaration on its own lines, include-only shaders declare at top
    level, materials re-checked in the same frame and swept at every seek, particle seeds drawn in node-path order and
    reparented emitters re-watched, preload after the view setup and fully guarded, view tunables (`chase_active`, bob,
    smoothing, zoom, weapon model) pinned too, audit covers `game/net` + every game folder (scanned or listed with a
    reason), per-site shader check, no file-wide audit notes. Open: `game/legacy` presentation not audited (needed
    before `.dem` capture), nothing verified on a real engine yet.

**Suggested order:** A ∥ B ∥ F (the private-server part) → C → D ∥ E ∥ G ∥ H → F (relay streaming and HUD) → bookmarks and clip-dump integration. Rebase each worktree onto main often. Keep shared interfaces (`IReplayTimeline`, `ICameraDirector`) frozen after A and B merge.


## 5. Worktree rules

- One worktree per feature under `../VortexArena-wt/<name>`, branch `demo/<name>`, from `feature-demo-merge`.
- Demo/replay NetGame code lives in `game/net/NetGame.Replay.cs`; add to it (or another partial) rather than
  `NetGame.cs`, which merges from main often.
- Every new per-frame system gets a `Prof.Sample` scope registered in `FrameProfiler.TopLevelNodeScopes`.
- No game clients (Godot, darkplaces, Xvfb) from worktree agents: the machine is shared. Unit tests, headless
  harnesses that start no client, and builds are fine.
- `dotnet build VortexArena.csproj -c Release` and the test suite must pass, with no new compiler warnings.
- Perf-relevant changes: note it for a later `./vx perf-smoke` run (needs a Godot install this host lacks).

Match events on the seek bar (2026-12-21), release export (`dist/linux-client`, llvmpipe, 640×360), `events-test`
replay in free flight (all 49 events), two on/off pairs, t ≥ 20 s, via `cl_frameprofiler_watch`:
`replay.events` 0.010 ms/frame mean, worst frame 0.077 ms (off: 0.001 / 0.041); `replay.bar` unchanged (0.032 vs
0.031). Whole-frame median ~0.5 ms higher with the strip on in both pairs: the icons' drawing, which is outside any
scope and runs on the CPU under a software renderer; not measured on a GPU. The strip's scope is its own top-level
line (`FrameProfiler.TopLevelNodeScopes`), run after `replay.bar` closes.
