# Spec — Cinematic Playback Scripts (keyframed camera + perspective timeline)

Companion to [`demo-replay-and-spectator.md`](demo-replay-and-spectator.md) and
[`video-capture.md`](video-capture.md). This is the **author-driven** counterpart to that spec's
*auto-generated* Director cam (§8): a human lays out a camera path and perspective cuts on a demo's
timeline, saves it, plays it back, and exports it to video. Reference (DP/QC): Source-engine demo
camera-path tools and `qcsrc/client/view.qc` (the chase/spectate cam this rides on top of).

> **Status:** ◐ C0–C2 done (2026-12-17, T75 part 1: model, evaluator, `.xgcs` IO, the scripted director, the
> `campath_*` commands, preview in native and legacy replay, `--capture-script`); C3–C4 (the editor overlay, the
> menu dialog, timeline markers) are part 2. What was built and where it amends this spec: **§13**.
> Original status: design approved 2026-06-13. Decisions: **full stack** (build T62–T65 in
> order, then this); **hybrid editor** (in-replay WYSIWYG pose capture + a menu dialog for fine-grained
> timeline editing); **smooth interpolation** (Catmull-Rom position spline, slerp orientation, per-keyframe
> ease in/out, look-at-a-tracked-player, cut-or-blend between shots). Depends on T63 (a playable replay
> with FreeFly + Follow + scrub) and T65 (the capture relaunch path).

---

## 1. Goal

Let someone turn a recorded match into a **cinematic**: define a camera that follows a hand-authored path
and cuts between perspectives over the demo's timeline, **save** that as a reusable *playback script*, play
it back, and **export it to video**. This is the feature the user asked for on top of the replay system:

> "record a path for the camera to follow … save those paths for later viewing and/or export their video
> with that path recorded."

### The three playback view modes (how this fits the replay system)

The replay system ([`demo-replay-and-spectator.md`](demo-replay-and-spectator.md)) exposes three ways to
watch a demo. The first two are that spec's existing camera modes under two usage rules; the third is new
and is what this spec adds:

| Mode | What it is | Recording? |
|---|---|---|
| **Fixed** | One perspective locked for the whole session — `Follow:<netId>` first-person or chase, no switching. | The default for video recording. |
| **Free** | Start from a chosen perspective, then switch freely while watching (FreeFly / Follow / cycle targets / Director). | Allowed but not the recording default (interactive). |
| **Scripted** *(new)* | A **playback script** drives the camera pose and perspective cuts over the timeline. | Records to a flawless cinematic via the capture path. |

A playback script *is* the Scripted mode's data. "Fixed" is the degenerate one-shot Follow script; "Free" is
no script at all (live viewer control).

### Non-goals (explicit)

- **No live-play scripting.** Scripts target *recorded demos*, not live matches (a script's keyframes are
  demo-time stamps; there is no demo time during live play).
- **No editing the demo.** A script never mutates the `.xgd`; it is a separate, side-car file that *references*
  one demo. Many scripts can target the same demo.
- **No new netcode.** Like the other camera modes (`demo-replay-and-spectator.md` §8), the Scripted camera is
  **purely client-side** view selection over the same networked entity stream.

---

## 2. The core idea: a script is a client-side camera track over the demo playhead

The replay already gives us everything load-bearing: a `DemoPlayback` playhead (`t_demo`, the demo-time
clock, `demo-replay-and-spectator.md` §3), interpolated recorded entities each frame, a `SpectatorCamera`
that produces the camera pose, and `FirstPersonView` that places the `Camera3D` from a `ViewState`
(origin/angles/fov, Quake space — [`FirstPersonView.cs`](../../game/client/FirstPersonView.cs)). A script
adds **one new `SpectatorMode`** that, each frame, evaluates the script at `t_demo` → a pose → feeds the
same `FirstPersonView`. Nothing downstream changes.

```
DemoPlayback.t_demo ──► CinematicScript.EvaluateAt(t_demo)
                              │  (spline pos + slerp angles + fov + look-at + shot blend)
                              ▼
                        ViewState {OriginQuake, ViewAnglesQuake, Fov}
                              │
                              ▼
              SpectatorCamera (mode = Scripted) ──► FirstPersonView.UpdateView(Camera3D, …)
```

Because the evaluator is a pure function of `t_demo`, it is **deterministic** and behaves identically under
interactive playback and under fixed-FPS capture (`video-capture.md` §2) — the same property that makes the
capture path "perfect" makes scripted capture perfect too.

---

## 3. Data model

A **playback script** is bound to one demo and is an ordered list of **shots** covering a span of the
timeline. Pure data, Godot-free (lives in `XonoticGodot.Net`/`.Engine` so it is unit-testable):

```
CinematicScript
  schemaVersion
  demoFile        (name of the .xgd this targets)
  buildParity     (must match the demo's header — playback rejects a mismatch, like the demo format)
  demoDurationTicks  (sanity-check the script lines up with the demo)
  name, notes
  shots: Shot[]   (ordered, non-overlapping, ascending startTime)

Shot
  startTime, endTime           (DEMO time, seconds — same clock as DemoPlayback.t_demo)
  transitionIn: Cut | Blend(durationMs)   (how we arrive from the previous shot)
  source: one of —
    Cinematic { poses: PoseKey[] }         (a free camera path — ≥1 keyframe)
    Follow    { netId, view: FirstPerson | Chase }   (a perspective selection — a player's eyes/back)
    FreeStatic{ pose: PoseKey }            (a fixed pose; degenerate Cinematic)
    Director                               (hand this shot to the auto-cam, demo-replay §8)

PoseKey
  time            (DEMO time, seconds)
  positionQuake   (camera origin, Quake space — matches ViewState.OriginQuake)
  orientation     (anglesQuake pitch/yaw/roll deg, OR lookAtNetId for auto-aim at a tracked player)
  fov             (degrees; the FirstPersonView base fov for this key)
  ease            (in/out easing applied to the segment parameter: Linear | EaseIn | EaseOut | EaseInOut)
```

Notes:
- **All times are demo time** (`t_demo`), independent of playback speed and capture FPS.
- **Quake-space poses.** `positionQuake`/`anglesQuake` are stored in the same Quake convention as
  `FirstPersonView.ViewState` so a captured FreeFly pose round-trips exactly and renders via the proven
  `Coords.ToGodot` path (no handedness surprises — [`FirstPersonView.cs`](../../game/client/FirstPersonView.cs)).
- **`lookAtNetId`** lets a *fixed-path* camera *auto-aim* at a moving player (orientation derived each frame
  from camera→target eye), the bread-and-butter cinematic move; falls back to stored angles if the target is
  absent at `t`.
- **Perspective availability** mirrors `demo-replay-and-spectator.md` §8: scripts work over **either** demo. A
  **server demo** is lossless (every entity present + recorded per-player view angles → faithful first-person and
  follow of anyone). A **client demo** is **PVS-limited** but **not restricted** — Cinematic/Follow/Director scripts
  all author and play, the data is just incomplete (subjects the server culled from the recording player are absent
  where they were hidden). The editor shows a non-blocking "data may be incomplete" warning rather than disabling
  any mode.

---

## 4. Evaluation & interpolation (the "smooth" target)

`CinematicScript.EvaluateAt(t_demo, IEntitySampler entities)` → `ViewState` pose. Pure; the only external
input is a sampler for `lookAtNetId` target origins (the same interpolated set the renderer already has).

1. **Locate the shot** whose `[startTime, endTime]` contains `t`. Before the first / after the last shot, the
   Scripted camera holds the first/last pose (capture quits at `endTime`, §6).
2. **Evaluate the shot's source:**
   - **Follow:** pose = target's interpolated origin + eye height, oriented by the target's recorded **view
     angles** (first-person) or pulled back via the existing chase cam
     ([`FirstPersonView`](../../game/client/FirstPersonView.cs) chase) (Chase).
   - **FreeStatic / Director:** the single pose / the auto-cam pose.
     *(T79, 2026-12-17)* The auto-cam is `ActionCamDirector`: build the time-pure form with
     `ActionCamDirector.TryCreateShotSource("action", settings, out director)` and evaluate it with
     `ctx.WithFollowedId(subject)`; it is pure in (t, sampler, world) — see demo-replay-and-spectator.md §8
     "Action camera (T79)". Keep ONE director instance per shot and pass the same sampler and world instances on
     every evaluation: its memo is keyed by reference, and a fresh wrapper each frame re-simulates up to 60 s of
     decisions per frame.
     *(Integrated 2026-12-17, feature-demo-merge.)* Built as `ActionShotSource` (`src/VortexArena.Net/Cinematic/
     ActionShotSource.cs`), a built-in source named `action` (`campath_shot add action <who>`). It keeps one
     time-pure director per (sampler, world, subject) — the sampler held weakly — so the memo survives across
     frames and two action shots in a blend do not evict each other. ScriptedDirector hands it its DemoSampler (one
     per replay / capture binding) and the host's World property (set once), every frame. A `director` shot naming
     `action` falls back to this source when the host's registered `action` is the interactive director (it always
     is). Over a "now"-only sampler (`.dem` playback, live) it has no opinion and the previous shot is held.
     Tunables: `CinematicEnvironment.ActionCamSettings`, wired to the `cl_actioncam_*` cvars by the native preview
     and the capture binding. Tests: `ActionShotSourceTests` (equality with the time-pure director, memo identity,
     any evaluation order, a `--capture-script` binding rendered forward, again and backward).
   - **Cinematic:** find the bracketing pose keyframes `k_i ≤ t < k_{i+1}`; segment parameter
     `u = (t − k_i.time) / (k_{i+1}.time − k_i.time)`; apply `ease` to `u`.
     - **Position:** Catmull-Rom spline through `{k_{i-1}, k_i, k_{i+1}, k_{i+2}}` (endpoints duplicated, or
       the adjacent shot's boundary pose when blended) → smooth, tangent-continuous path.
     - **Orientation:** if `lookAtNetId` set on either bracketing key, aim at the interpolated target eye;
       else convert both keys' angles → look quaternions and **slerp** by `u` (slerp, not Euler-lerp, to
       avoid yaw-wrap/gimbal artifacts).
     - **FOV:** lerp by `u`.
3. **Shot transition (`transitionIn = Blend`):** within the first `durationMs` of a shot, evaluate **both** the
   previous shot (held at its `endTime`) and this shot, then cross-fade: lerp position + slerp orientation +
   lerp fov by the blend parameter. `Cut` = no blend (instant).

All math is in `XonoticGodot.Net` (or `.Engine`) with no Godot types — `System.Numerics.Vector3`/`Quaternion`
and the existing `QMath`/`Coords` for the angle↔vector conversions — so interpolation is **headless-testable**.

---

## 5. Camera mode wiring

Add `Scripted` to the replay camera modes and delegate to the evaluator:

```csharp
enum SpectatorMode { FreeFly, Follow, Director, Scripted }   // demo-replay §8 + this
```

[`SpectatorCamera`](../../game/client/SpectatorCamera.cs) (from T63), when `mode == Scripted`, calls
`script.EvaluateAt(playback.DemoTime, entities)` and returns that pose; `NetGame._Process` feeds it to
`FirstPersonView` exactly as for the other modes. The viewmodel/gun is hidden in Scripted (it's a cinematic
camera, not a player eye) unless the active shot is a `Follow:FirstPerson` of a player.

---

## 6. Capture integration

The script plugs into the existing relaunch-to-capture path (`video-capture.md` §3a) as a new capture view:

```
--playdemo <demo.xgd> --capture-script <script.xgcs> --capture-video <out.mp4> [--capture-fps N] [--capture-size WxH]
```

`--capture-script <path>` is sugar for `--capture-view script:<path>`. [`VideoCaptureHook`](../../game/VideoCaptureHook.cs)
(from T65) loads the script, sets `SpectatorMode.Scripted`, **seeks `t_demo` to the script's first shot
`startTime`**, plays at `speed = 1`, and quits the tree when `t_demo` reaches the last shot's `endTime`
(finalizing the movie). Because the playhead steps by the fixed `1/fps` under Movie Maker mode and the
evaluator is deterministic, the exported camera move is bit-reproducible and audio-synced — the same guarantee
as a fixed-perspective capture.

> **T65 seam (2026-12-16):** `--capture-script` and `script:<path>` are parsed and validated (a `.xgcs` path that
> exists) and reach the render child, which asks `CaptureCameraSeam.ScriptDirectorFactory` for a
> `CaptureScriptBinding(director, sampler?)`. T75 assigns that factory; the capture already refuses a binding that
> is not deterministic (time-pure director AND time-addressable sampler), seeks before the clip and quits after
> it. One thing T75 must still decide: a script capture with no `--capture-range` currently covers the whole demo,
> not the script's first-shot start to last-shot end. See `video-capture.md` §11.4. *(Decided 2026-12-17: the
> script's span; §13.)*

---

## 7. The editor (hybrid: in-replay WYSIWYG + menu dialog)

### 7a. In-replay overlay — `CinematicEditor` (`game/hud`)

The WYSIWYG half, layered on the replay HUD next to [`ReplayControlBar`](../../game/hud/ReplayControlBar.cs)
(from T63). The author is *inside* the replay:

- **Fly & capture.** In FreeFly, fly the camera where you want; **Set Keyframe** captures the current
  origin/angles/fov at the current `t_demo` into the active Cinematic shot (or starts one).
- **Cut to a perspective.** **Add Cut** inserts a `Follow`/`Director` shot at the playhead; pick the player
  from the demo header roster; toggle first-person/chase.
- **Timeline.** Keyframe/shot markers on the scrub bar; drag to retime; click to select; **Preview** plays the
  script (camera mode flips to Scripted) and **Stop** returns to FreeFly editing.
- **Look-at.** Toggle a selected keyframe to look-at a chosen player (auto-aim) vs. its baked angles.
- **Save / Save As / Load.** Writes the `.xgcs` (§8).

### 7b. Menu dialog — fine-grained editing & management

The management/precision half, reached from `DialogMediaDemo` (T64). Lists `.xgcs` scripts (filtered, like
demos); **New** (pick a target demo) / **Edit** (numeric keyframe table: per-key time, position, angles, fov,
ease, look-at; per-shot transition) / **Play** (launch replay in Scripted mode) / **Export to video** (the §6
relaunch with an FPS/resolution/format sub-dialog, reusing T64's "Record to video" flow). The two halves edit
the same on-disk `.xgcs`; the in-replay overlay is for blocking shots by feel, the dialog for exact numbers.

---

## 8. Persistence

- **Format:** JSON (`.xgcs`, "Xonotic Godot Cinematic Script") — small, human-readable, hand-editable, version
  tolerant; *unlike* the binary `.xgd` demo, a script is tiny and edited, so text wins. Serialized via the
  project's existing JSON path; the model itself is Godot-free so round-trips are unit-tested.
- **Location:** `user://demos/scripts/` (sibling to the demos the VFS enumerates).
- **Binding & validation:** the header's `demoFile` + `buildParity` + `demoDurationTicks` are checked on load;
  a mismatch is reported honestly (no silent misalignment), consistent with the demo format's parity gate.

---

## 9. File-by-file change list (delta beyond T62–T65)

**New:**
- `src/XonoticGodot.Net/CinematicScript.cs` — the data model + `EvaluateAt` (spline/slerp/ease/blend/look-at),
  pure and headless-testable. (Or `XonoticGodot.Engine/Cinematic/` if it needs engine-only helpers.)
- `src/XonoticGodot.Net/CinematicScriptIo.cs` — JSON read/write + parity/duration validation.
- `game/hud/CinematicEditor.cs` — the in-replay WYSIWYG overlay (§7a).

**Touched:**
- `game/client/SpectatorCamera.cs` (T63) — add the `Scripted` mode delegating to the evaluator (§5).
- `game/hud/ReplayControlBar.cs` (T63) — keyframe/shot markers + the editor's timeline affordances.
- `game/menu/dialogs/DialogMediaDemo.cs` (T64) — script list + New/Edit/Play/Export (§7b).
- `game/VideoCaptureHook.cs` + `Main.cs` (T65) — `--capture-script` / `script:<path>` capture view (§6).
- `RUNNING.md` — document `--capture-script` next to `--capture-video`.

---

## 10. Testing

- **Evaluator (headless, `XonoticGodot.Tests`):** a synthetic script → `EvaluateAt` at sampled times yields
  the expected poses: pass-through at keyframes, monotone/ease-shaped parameter between them, Catmull-Rom
  continuity (no position discontinuity at keyframe boundaries), slerp orientation (no yaw-wrap blow-up across
  ±180°), correct shot selection at boundaries, and Cut vs. Blend cross-fade.
- **Look-at:** with a moving synthetic target, the derived orientation aims at the interpolated target eye each
  tick; absent target falls back to baked angles.
- **IO round-trip:** model → JSON → model is identical; parity/duration mismatch is rejected with a clear error.
- **Manual / capture:** author a short script over a recorded `--host` bot match, Preview it, then
  `--playdemo X --capture-script s.xgcs --capture-video out.mp4` → a smooth, deterministic cinematic; spot-check
  frames via the existing `--screenshot` path.

---

## 11. Phasing (after T62–T65 land, per the full-stack decision)

- **Phase C0 — Model + evaluator + IO.** `CinematicScript` (data + `EvaluateAt`, spline/slerp/ease/blend/look-at)
  + `CinematicScriptIo` + the headless tests (§10). No UI. *Deliverable:* a script evaluated to poses in tests.
- **Phase C1 — Scripted camera mode.** `SpectatorMode.Scripted` in `SpectatorCamera`; a hand-written `.xgcs`
  plays back over a demo. *Deliverable:* a saved script drives the replay camera.
- **Phase C2 — Scripted capture.** `--capture-script` in `VideoCaptureHook`/`Main`; seek-to-start + quit-at-end.
  *Deliverable:* export a hand-written script to a flawless video.
- **Phase C3 — In-replay editor.** `CinematicEditor` overlay: fly-and-set-keyframe, add-cut, timeline drag,
  Preview, Save/Load (§7a). *Deliverable:* author a cinematic without touching JSON.
- **Phase C4 — Menu integration & polish.** `DialogMediaDemo` script list + numeric editor + Play/Export
  (§7b); look-at toggle UI, blend controls, event-marker snapping. *Deliverable:* the full authoring loop.

---

## 12. Risks & open questions

- **Spline endpoints across shots.** Catmull-Rom needs phantom endpoints; duplicating boundary keys is simple
  but flattens tangents at cuts. Use adjacent-shot boundary poses when blended; accept clamped ends at hard
  cuts (an author rarely wants continuity across a cut anyway).
- **Editor while scrubbing.** The author sets keyframes against `t_demo`; pausing (speed 0) lets them line up a
  pose precisely while the scene holds (the two-clock model already supports this, `demo-replay §3`).
- **Client-demo completeness.** A cinematic over a PVS-limited client demo may have missing subjects/areas where the
  recording player couldn't see them (anti-cheat culling). This is allowed (not disabled): the editor and menu show a
  non-blocking "data may be incomplete" warning, and a shot that frames a culled subject simply renders what's present.
  A server demo avoids the caveat entirely.
- **Schema evolution.** `schemaVersion` + tolerant JSON; old scripts load or are rejected with a clear message.
- **Promote to an ADR?** Likely folds under the demo+capture ADR (`demo-replay §14`, `video-capture §10`) rather
  than its own — it adds no new load-bearing architecture, just a client-side track over the playhead.

---

## 13. Implementation (T75 part 1, 2026-12-17) and amendments

**Where it lives.** `src/VortexArena.Net/Cinematic/` (Godot-free): `CinematicMath` (ease, time-aware Catmull-Rom,
slerp), `CinematicScript` (model + `EvaluateAt(t, IEntitySampler, CinematicEnvironment)` + `InsertShot`),
`CinematicShotSources` (the source registry and the four built-in sources), `ScriptedDirector` (the `campath`
`ICameraDirector`), `CinematicScriptIo` (`.xgcs`), `PathDecimator` (fly recording → keys), `CampathCommands` (the
console API over an `ICampathHost`), `CinematicCapture` (the T65 seam). `src/VortexArena.Net/Demo/DemoTimeEntitySampler.cs`
is the demo-time sampler. Game side: `game/net/NetGame.Campath.cs` (native replay), `game/legacy/LegacyGame.Campath.cs`
(`.dem` playback), `game/client/CampathDriver.cs` (per-frame recorder tick, `Prof.Sample("campath")`). Tests:
`tests/VortexArena.Tests/Cinematic/`.

**Amendments to §3 (data model).**
- Shot sources are a **name-keyed registry** (`ShotSourceRegistry`), not a closed enum: `cinematic`, `static`
  (FreeStatic), `follow`, `director`, and `action` (T79, `ActionShotSource`). A feature adds one with `Register`
  (the T79 action camera is both its own `action` source and reachable from a `director` shot, `"director": "action"`). An unknown source loads with a warning
  and is skipped at evaluation (the previous shot is held), so a script made with a plug-in still opens without it.
- The demo binding is `{file, kind ("xgd"|"dem"), buildParity, durationSeconds, durationTicks}`. Every mismatch is a
  **warning**, not a rejection (§8 said "reported honestly"; refusing a renamed demo helps nobody).
- Follow shots carry chase parameters (`chaseDistance` 160, `chaseHeight` 24, `chaseSmoothing` 0.3 s) and an
  optional `fov`; `director` shots carry `director` (default `action`), an optional subject, and free `params`.
- Ids are the demo's **recorded** ids (player net ids for `.xgd`, entity numbers 1..maxclients for `.dem`); the
  host maps them (`CinematicEnvironment.MapId`, `DemoPlayback.RemapId` in the native replay).
- `.xgcs` limits (hostile files): 8 MiB, JSON depth 16, 10 000 shots, 120 000 keys a shot / 250 000 in all, finite
  bounded numbers, ids < 2^20, fov 0 or 1–179, blend ≤ 60 s. Unknown keys are warnings; a newer `schemaVersion` is
  an error. Saves are atomic and always `.xgcs`.

**Amendments to §4 (evaluation).**
- **Spline ends:** the phantom end keys **reflect** the neighbouring key (constant velocity into the first and out
  of the last key) instead of duplicating the end key. A duplicated end halves the end velocity, bending every
  recorded fly-through at both ends; a slow start/stop is `ease: in/out` on the end key.
- **Non-uniform keys:** the spline is time-aware (Hermite with finite-difference tangents over key times), so the
  path is C1 in time however unevenly keys are spaced.
- **FOV:** a key with fov 0 keeps the last fov set (the first set one before any), so a path never drops to the
  viewer's own fov at an unset key; 0 throughout = the viewer's own.
- **Blend:** the previous shot is evaluated **at t** while the two shots are adjacent (a path flying into a cut keeps
  flying through the crossfade), and held at its end only across a gap. Smoothstep weight.
- **Holes:** where a shot has no pose (its subject absent, an unknown source, a director that is not time-pure),
  the nearest earlier shot is held at its end, else the next one at its start. Before the first shot the first is
  held; after the last, the last.
- **Follow:** first person = eye (origin + 35) with the v3 recorded view angles, else body yaw; chase = behind and
  above along the smoothed view direction (box filter over the recorded tick grid, only when the sampler is
  time-addressable; pitch clamped ±45), pulled in by the world when there is one.

**Amendments to §5 (camera wiring).** There is no `SpectatorMode.Scripted`: the T77 camera core superseded it. The
script is the `campath` `ICameraDirector` (`IsTimePure`), registered on the replay's `CameraDirectorHost` and on
the legacy `LegacyCameraOverride`; `cl_camera_director campath` (or `campath_play`) selects it. In the native
replay the host clock is the render clock; the director maps it to demo time through
`DemoPlayback.DemoSecondsAtReplayTime` (a 128-entry history of stamp → demo seconds), so pausing holds the camera
still, and evaluates over a private `DemoTimeEntitySampler` (opened on first use) so preview and capture agree.
In `.dem` playback the override already evaluates at demo time over a "now" sampler. The body of a first-person
subject is hidden while a script shot looks through their eyes.

**Amendments to §6 (capture).** `CinematicCapture.Bind` builds the director over a `DemoTimeEntitySampler` on the
demo file; the runner captures the script's span when no range or bookmark is given (`video-capture.md` §11.4).
Seek and quit are the T65 capture's own (it already seeks before the clip and quits after it).

**§7 (editor) — the console half.** C3's operations exist as `campath_*` commands, so an alias, a cfg or a
`demo_at` macro can drive them: `campath_new/load/save/list/info`, `campath_key add|insert|delete|move|set`
(at the camera pose or from explicit numbers), `campath_shot add|delete|cut|blend|range|set|select`,
`campath_play/stop`, `campath_record [hz]` / `stop [posTol] [angTol]` (flight recording at N Hz of demo time,
decimated by Ramer–Douglas–Peucker on position plus angle error and then refined against the real spline until
every sample is within tolerance), and `campath_goto <key>|shot <n>`. User docs: `docs/DEMOS.md` → Camera paths.
A `.dem` recording cannot run them (they are on the stuffed-text refusal list).

**Not in part 1.** The `CinematicEditor` overlay, keyframe markers on the replay bar and the menu dialog (C3–C4,
part 2). A mod camera API (`IModHost`) is not part of this work. Video capture of `.dem` playback does not exist.

## 14. Implementation (T75 part 2, 2026-12-17): the editor, the menu, the mod API

**§7a as built.** `game/hud/CinematicEditor.cs` (the panel, `CampathTimelineStrip` over the replay bar's slider,
`CinematicPathGizmo` in the world) is wiring: every action runs a campath console line, and everything with a decision
in it is Godot-free in `src/VortexArena.Net/Cinematic/CinematicEditorModel.cs` (`CinematicEditing`: markers,
time↔pixel, hit test, drag clamp, shot re-span, shot rows, the path polylines and key gizmos, bounded at 2048 points a
shot / 16 384 in all). Opened with `campath_edit` (`game/net/NetGame.CampathEditor.cs`); created on first open; never
in a capture render child; `Prof.Sample("campath.editor")`, and it rebuilds only when `CampathSession.Revision`, the
selection, the preview state or the shot under the playhead changes.
- **Undo** is in the command layer (`CampathHistory`), not the overlay: every campath command that changed the
  script (or replaced it) pushes a deep-cloned snapshot, so a console line, a bind or a `demo_at` macro undoes like
  a click. Bounded at 100 steps and 1 000 000 held keys. Saving marks the other states unsaved.
- **Selection** (`campath_select`, the `sel` key reference) is session state, so the strip, the panel, the gizmo and
  binds agree on it.
- **Drag to retime** is `campath_key move <key> <t> fit`: clamped between the neighbouring shots, and a cinematic shot
  whose start/end sat on its first/last key follows it (an author-widened range is only ever widened).
- **Unsaved changes:** `campath_new`/`campath_load` over unsaved edits need the same line twice; a replay that ends
  dirty autosaves to `demos/scripts/autosave/`.
- **Keys** are an editor-only `ReplayKeyLayer` (`ReplayKeyLayer.EditorDefaults`, `campath_bind`/`campath_unbind`),
  consulted by the replay bar before the replay layer only while the editor is open. No movement key is taken.
- **Cursor:** the editor opens pointing (UiOwnsCursor); `campath_edit cursor` swaps to flying.
- **Not built in part 2:** the roster picker, the look-at toggles and Save As / Load in the panel; built in §15.

**§7b as built (reduced).** `DialogMediaDemo` lists, under the demo list, the scripts bound to the highlighted `.xgd`
(`DemoScriptCatalog`: binding file name match, `autosave/` included, at most 256 files read, files over 8 MiB skipped;
each file is parsed once per size/write-time change and only its summary is cached, since the list is rebuilt on every
highlight move; a script whose parity/length binding disagrees with the demo's header is listed last, marked
"(other recording?)", and selecting it shows the warning). **Play with script** hands the script to the next replay
(`ReplayScriptHandoff`: the request names its demo, every replay start takes and clears it, and only a replay of that
demo uses it, after the campath director is registered: `campath_load` + `campath_play`). Leaving the replay while a
preview runs puts `cl_camera_director` back to what the preview displaced. **Export video** builds `capture demo
<demo>-<script> script=<file>` through the T65 `CaptureQueue` with the `capturevideo_*` cvars and starts the capture
runner (no FPS/size sub-dialog: the cvars are the settings; §15 replaced this with a per-export dialog). Not built:
New/Edit and the numeric keyframe table; `.dem` demos came in §15.

**Mod camera API.** §8 of `demo-replay-and-spectator.md` (approved 2026-12-17) is implemented: the `camera` and
`replay_control` capabilities, `ModPresentationControl` (policy, Godot-free) and `game/net/NetGame.ModCamera.cs`
(the backend). See `modding-sdk/ABI.md` → "Camera and replay control".

## 15. Editor UX follow-up (T75, 2026-12-17, branch `demo/editor-ux`)

Owner decision 2026-12-17 ("Camera-path editor UX", plan §0): all four items. Plus three fixes from the
integration review.

**Player picker and look-at** (`CampathPicker`, Godot-free; popups in `game/hud/CinematicEditorDialogs.cs`). The
hosts list the demo's players through `ICampathHost.ListPlayers` (native: the replay roster with colours, "present"
= the campath sampler has the player at the screen time; legacy: the scoreboard, entity numbers 1..maxclients) and
the followed subject (`ICampathHost.FollowedSubject`). The panel's + Follow (with a first-person box), + Action and
Subject open the list; Key look-at / Shot look-at toggle (set: `lookat none`; unset: pick). Every pick is one
campath line (`CampathPicker.Command`), so it undoes and binds like the console: `campath_shot add follow <id>
[firstperson]`, `campath_shot add action <id>`, `campath_shot set <n> subject <id>`, `campath_key set sel lookat
<id>`, and the new `campath_shot set <n> lookat <who|none>` (every key of a cinematic/static shot). `campath_players`
prints the same list. `campath_key set` now edits the key object in place, so the selection survives Set here and
look-at. Over a `.dem`, `campath_edit` opens a compact panel (`game/hud/CampathPickerPanel.cs`, profiler scope
`campath.panel`) with the same popups (`CinematicEditorPopup` over `ICampathPanel`): the picker, the look-at toggles,
Save As / Load, + Key, key selection, preview, undo. Not there: the keyframe strip and the editor key layer (both
hang off the native replay bar). Its buttons type campath lines into the session's console, as a bind does, so the
recording still cannot forge them; `campath_edit cursor` swaps pointing and flying.

**Save As / Load** (`CampathFileDialog`, Godot-free). Save As: name validation (`IsValidName`: a plain file name,
not starting with `.`, none of `/ \ : * ? < > | " ; $` or control characters, at most 64 characters), a suggested name, and an overwrite confirmation (`PlanSaveAs`); Load:
the scripts bound to the playing demo (`DemoScriptCatalog`, autosaves and mismatches marked), the
discard-unsaved confirmation (`LoadCommands`: the second `campath_load` line the command layer already asks for),
and rename (`RenameCommand` → the new `campath_rename <name> <newname>`: rewrites the script's `name` and never
overwrites another file; the session follows a rename of its own file). The listed script's own file name goes into
that line too, so it must pass `IsValidName` (a shared script named with a quote or `;` is not renamed from the
dialog). A case-only rename counts only a file stored under exactly the new name as "another file"
(`CampathCommands.FileExistsExactCase`): on a case-sensitive file system `take` → `Take` is refused when both exist,
on a case-insensitive one it goes through a temporary name, which is put back if the write fails.

**Per-export settings** (`CaptureExportForm`, Godot-free; `game/menu/dialogs/DialogDemoExport.cs`). Size, fps, format,
quality, span (script / whole demo / from-to / bookmark) and camera (script / action / auto), seeded from the
`capturevideo_*` cvars; `Build` makes one `CaptureJob` with its own settings, rendered through the capture runner.
The cvars are never written. A `.dem` from the game's file system is staged as a file for the runner
(`CaptureDemoStaging`: `<user>/capture/demos/<sha256-16>/<name>`, keeping the file name the script binds to).

**`.dem` in the Demos menu.** The script list and Play with script work for `.dem` (the legacy viewer takes the
`ReplayScriptHandoff` request), and Export renders the `.dem` through a legacy render child (video-capture.md §11.8).

**Review fixes.**
- *(a) Subject-less director shots.* `campath_shot add director [name]` with no player, for a director that needs
  one (the action camera), takes the followed player, or is refused with a hint when nobody is followed. A script
  that has one anyway (hand-written or older) loads, saves and edits with a warning naming the shot
  (`IShotSource.Advise`), instead of silently holding the previous shot.
- *(b) Memo identity under a clock shift.* `ScriptedDirector` no longer mutates one reused `ClockShiftSampler`: it
  makes a new immutable one whenever (inner sampler, offset) changes (`ShiftedView`), so memos keyed by sampler
  reference (`ActionShotSource`, the time-pure `ActionCamDirector`) never serve a trajectory computed through an old
  offset. The capture binding and the native preview set `DemoSampler`, so the shifted view is only used where a host
  gives none.
- *(c) Action shots over a `.dem`.* `LegacyEntitySampler` answers "now" only, so the time-pure action shot source
  cannot run. The legacy host hands the environment `LiveActionShots` (`LegacyCameraOverride.ScriptActions`): the
  interactive action camera on the shot's subject, stepped at the playhead, reset on a timeline discontinuity. The
  preview and a `.dem` capture both use it; its cuts depend on where playing started (documented in DEMOS.md). A
  time-addressable legacy sampler (a rebuild window) was not built: it needs a second DarkPlaces session.

Tests: `CampathEditorUxTests` (picker rows/commands, look-at toggles, director subject, memo identity, live action
shots, Save As / Load / rename), `CaptureExportFormTests` (form → job, staging, `.dem` launch),
`LegacyCaptureTimelineTests`, `LegacyCaptureViewTests`.
