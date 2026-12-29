# Spec — Video Capture (perfect fixed-FPS render-to-file)

Companion to [`demo-replay-and-spectator.md`](demo-replay-and-spectator.md). Reference (DP/QC):
`Base/darkplaces/cl_video.c` + `cl_screen.c` (`cl_capturevideo*`, the engine's Ogg-Theora/Vorbis capture),
`qcsrc/menu/xonotic/dialog_media_demo.qc` (the menu affordance). Builds on
[ADR-0011](../decisions/ADR-0011-protocol-ecosystem-boundary.md) (own ecosystem — we are not bound to DP's
`.ogv` pipeline).

> **Status:** ◐ V0, V1, V2b implemented (T65, 2026-12-16) — CLI capture, batch capture, console clip dumps, AVI trim,
> optional ffmpeg transcode, fixed-step drive; bit-identical-capture work (2026-12-17: seeded visual streams,
> capture clock, asset settling, pinned seek frame, in-process link, headless determinism harness), **§11.7**.
> **Not yet run on a real engine** (written where no game client may start): see §11.6 for the manual checklist.
> V2 (the menu dialog) is not done; V3 (live capture) is out of scope (owner, 2026-12-17: demos only). What was
> built and where it deviates from the sections below: **§11**.

---

## 1. Goal

Turn a running session — almost always a **demo playback** ([`demo-replay-and-spectator.md`](demo-replay-and-spectator.md)),
but also live play — into a **perfect video file**: every output frame is evenly spaced in time and the audio is in
perfect sync, **regardless of how fast the machine actually renders**. A slow GPU just makes the capture take longer
in wall-clock; the resulting video is flawless.

This is exactly what Darkplaces' `cl_capturevideo` does: it **decouples the simulation/render clock from real time**
and advances by a *fixed* `1 / fps` per rendered frame (`cl_capturevideo_realtime 0`), reads back each framebuffer,
encodes it, and synthesizes precisely one frame's worth of audio per frame. We reproduce that behavior on Godot.

### How DP does it (for reference, and why we don't copy it verbatim)

- DP links the **Xiph reference encoders** (`libogg` + `libtheora` for video, `libvorbis` for audio) and writes a
  muxed **`.ogv`** (Ogg container; Theora video + Vorbis audio). **It does not use ffmpeg** — the encoders are
  compiled in. `cl_capturevideo_ogg 0` instead dumps an uncompressed/RLE AVI.
- The "perfect" part is the **fixed-timestep, offline render**, not the codec. The codec only decides the container.

We keep DP's *mechanism* (fixed-FPS offline capture) but not its *encoder stack* — Godot already provides the offline
capture, and we layer compression on top optionally (see §4).

---

## 2. The mechanism: Godot Movie Maker mode (`MovieWriter`)

Godot 4 has the DP mechanism built in as **Movie Maker mode**, driven by the [`MovieWriter`] singleton. When active:

- The engine feeds **every** `_Process`/`_PhysicsProcess` a *fixed* `delta = 1 / fps` no matter how long the frame
  actually took, and runs the main loop **as fast as the machine allows** (vsync off). → frame timing is exact.
- After each frame is drawn, Godot grabs the root window framebuffer and hands it to the active `MovieWriter`.
- The **AudioServer is switched into a lockstep capture mode**: it produces exactly `mix_rate / fps` samples per
  frame, handed to the writer alongside the image. → audio stays perfectly synced (this is the single biggest reason
  to use `MovieWriter` rather than hand-rolling a framebuffer dumper — getting audio sync right by hand is the hard
  part).

This is the direct analogue of DP `cl_capturevideo` with `cl_capturevideo_realtime 0`. It composes cleanly with the
demo **two-clock model** (`demo-replay-and-spectator.md` §3): the demo playhead advances by `realDelta × speed`, and
under Movie Maker mode `realDelta` *is* the fixed `1/fps`, so the playhead steps in exact, deterministic increments →
smooth, even, reproducible output. The 72 Hz simulation accumulator
([`SimulationLoop`](../../src/XonoticGodot.Engine/Simulation/SimulationLoop.cs)) consumes the fixed delta
deterministically, so capture FPS is independent of the sim tick rate.

### Enabling it

Movie Maker mode is most reliable when set **at process launch** (the audio-capture driver swap wants to happen
before the first mix). Godot's launch hooks:

- **CLI:** `--write-movie <path>` enables it; the **extension selects the writer** — `.avi` → MJPEG-AVI writer,
  `.png` → PNG-sequence writer (numbered frames + a sibling `.wav`).
- **Project settings** under `editor/movie_writer/` configure it — notably `fps` (fixed capture rate, default 60),
  `mjpeg_quality`, `mix_rate`, `speaker_mode`, `disable_vsync`. *(Confirm exact setting keys against Godot 4.6 at
  implementation — names are stable across 4.x but verify before relying on them.)*
- **Runtime:** `Engine.SetWriteMoviePath(path)` exists, but mid-session enabling is **not** the supported-for-audio
  path. We use it only for the "capture live play, video-only acceptable" convenience case (§3c), and relaunch for
  the canonical demo-to-video path.

---

## 3. Two activation paths

### 3a. Canonical: demo → video (relaunch, like DP dedicating the session)

The menu's "Record to video" (or a `--capture-video` CLI) **relaunches the engine** dedicated to the capture:

```
--playdemo <demo.xgd> --capture-video <out> [--capture-fps N] [--capture-size WxH]
          [--capture-format avi|mp4|ogv] [--capture-view director|follow:N|firstperson:N|freefly]
```

The relaunched process:
1. Sets `editor/movie_writer/fps = N` and the window size to `WxH` **before** the tree starts (so the fixed delta and
   resolution are correct from frame 0), and enables Movie Maker mode (`--write-movie out.avi`).
2. Boots straight into **replay mode** (`NetGame.ConfigureReplay`, `demo-replay-and-spectator.md` §10) at `speed = 1`.
   The **capture perspective is fixed for the whole render** — a capture run has no live input, so there is no
   mid-capture switching (`demo-replay-and-spectator.md` §8). `--capture-view` selects it: `director` (default;
   hands-off auto-cam, ideal for unattended capture), `follow:<netId>` / `firstperson:<netId>` (a chosen player),
   `freefly` (a static start pose), or `script:<path>` (a cinematic playback script). A **client demo** accepts any
   `--capture-view` too, but is **PVS-limited** (entities culled from the recording player are absent — the render
   may show gaps); the recording player's own first-person is the most complete choice.
3. Plays the demo to its end deterministically; when `DemoPlayback` reaches `duration`, it **quits the tree**, which
   **finalizes** the AVI (`MovieWriter._WriteEnd`).
4. The **parent** (the menu, or a thin `tools/` wrapper) waits for the child to exit, then runs the optional ffmpeg
   transcode (§4) and reports done.

This mirrors DP, where enabling capture dedicates the play session to producing the file. It is the **robust** path:
launch-time Movie Maker mode + a deterministic playhead = bit-reproducible, audio-synced output.

### 3b. Sub-range: capture one bookmark instead of the whole demo

The same relaunch, bounded to an interval. This is what "Export clip" on a demo bookmark
([`demo-replay-and-spectator.md`](demo-replay-and-spectator.md) §17.6) runs, and the reason a 20-minute
always-on recording is worth keeping:

```
--playdemo match.xgd --capture-video frag.mp4 --capture-bookmark 3
--playdemo match.xgd --capture-video frag.mp4 --capture-range 412.5,427.5
```

- `--capture-range <start>,<end>` — demo seconds. The hook seeks `DemoPlayback` to `start` before the first
  captured frame and quits the tree at `end`, so the movie finalizes there instead of at the demo's duration.
- `--capture-bookmark <id>` — resolves the marker against the demo's marker trailer + `.xgb` sidecar and derives
  the range as `[tick − pre, tick + post]` from `demo_bookmark_pre` / `demo_bookmark_post` (or the marker's own
  override). Sugar over `--capture-range`, so the cvars are honored without the menu recomputing them. An
  unknown id is an error, never a silent whole-demo capture.

The initial seek happens **before** capture starts, not on a captured frame, so the transient clear and
loop-sound reconstruction ([`demo-replay-and-spectator.md`](demo-replay-and-spectator.md) §7) settle before the
first frame is written. Everything else (fixed FPS, audio lockstep, `--capture-view`, the transcode in §4) is
identical to 3a.

### 3c. Convenience: capture live play (video acceptable, audio best-effort)

A console command / keybind toggles `Engine.SetWriteMoviePath` at runtime for capturing live gameplay without a
relaunch. Documented caveat: runtime-enabled capture may not capture audio cleanly (the driver swap) and the fixed
timestep means **live input also slows to render speed** — fine for short clips, not for shipping montages. The
relaunch path (3a) is the recommended one and the only one the menu drives.

---

## 4. Output format — AVI now, ffmpeg optional (decision 2026-06-10)

Godot's built-in writers emit **AVI (MJPEG video + PCM audio)** or a **PNG sequence + WAV**. Godot can *decode*
`.ogv` but **cannot encode** Theora, so true `.ogv`/`.mp4` needs an external encoder. Chosen policy:

| Stage | Behavior |
|---|---|
| **Always** | `MovieWriter` writes `out.avi` (MJPEG + PCM). Zero external dependencies; works on every machine; this *is* the perfect fixed-FPS capture. |
| **If `ffmpeg` is on PATH** *(or `capturevideo_ffmpeg` points at it)* and the requested format ≠ avi | After the AVI finalizes, transcode: `mp4` → `-c:v libx264 -c:a aac`; `ogv` → `-c:v libtheora -c:a libvorbis`. Then delete the bulky AVI. |
| **If ffmpeg is absent** and a compressed format was requested | Keep the AVI, log an honest note ("ffmpeg not found — kept uncompressed AVI; set `capturevideo_ffmpeg` to enable mp4/ogv"). Never silently fail. |

Nothing is bundled. `mp4` is the default *requested* format (most portable); it gracefully degrades to AVI. `.ogv`
is offered for Xonotic-parity output. A custom `MovieWriter` that pipes raw frames straight into ffmpeg (no
intermediate AVI) is a **future option** (§8), not the first cut.

---

## 5. Settings & cvars

Menu-exposed and cvar-backed (DP equivalents in parentheses). The menu's "Record to video" dialog surfaces **FPS**,
**resolution**, and **format** at minimum (the user-requested controls); the rest are cvars.

| Setting | Default | Meaning | DP analogue |
|---|---|---|---|
| `capturevideo_fps` | `60` | Fixed output frame rate (the heart of "perfect"). | `cl_capturevideo_fps` (30) |
| `capturevideo_width` / `_height` | `0` / `0` | Capture resolution; `0` = current window size. Non-zero sets the window for the capture session. | `cl_capturevideo_width/height` |
| `capturevideo_format` | `mp4` | `avi` (always works) \| `mp4` \| `ogv` (last two need ffmpeg). | `cl_capturevideo_ogg` |
| `capturevideo_view` | `director` | Fixed capture perspective: `director` \| `follow:<id>` \| `firstperson:<id>` \| `freefly` \| `script:<path>`. Locked for the render (no mid-capture switching); works on a client demo too, but PVS-limited (data may be incomplete). | — |
| `capturevideo_ffmpeg` | `ffmpeg` | ffmpeg binary (name on PATH, or absolute path). | — |
| `capturevideo_quality` | `0.75` | MJPEG quality for the AVI; transcode bitrate/CRF derives from it. | `cl_capturevideo_ogg_theora_quality` |
| `capturevideo_dir` | `videos/` | Output directory (under `user://` by default). | DP writes to the gamedir |

**Resolution note.** The built-in writer captures the **root window framebuffer**, so capture size = window size for
that session. The relaunch path sets the window to `capture-size` (windowed; may be placed off-screen for headed-but-
unattended capture). Rendering a replay into a target-sized `SubViewport` and capturing that is the path to a
window-independent resolution and is a §8 follow-up if needed.

---

## 6. Where it hooks (file-by-file)

**New:**
- `game/VideoCaptureHook.cs` — sibling to [`ScreenshotHook`](../../game/ScreenshotHook.cs). Attached by `Main` when
  `--capture-video` is present. Applies fps/size settings early, enables Movie Maker mode (or asserts the launch flag
  did), and — for the demo path — subscribes to `DemoPlayback`'s "reached end" to quit the tree (finalizing the
  movie). Single-frame `--screenshot` stays as-is; this is the multi-frame sibling.
- `src/XonoticGodot.Engine/Capture/VideoCaptureSettings.cs` — pure settings record (fps, size, format, ffmpeg path,
  quality, dir) parsed from cvars/flags; Godot-free so it's unit-testable.
- `tools/transcode` glue (or a method in the menu controller) — detect ffmpeg, build the transcode command, run it,
  delete the AVI on success. Pure-ish; the ffmpeg invocation is the only side effect.

**Touched:**
- `Main.cs` — parse `--capture-video <path>`, `--capture-fps N`, `--capture-size WxH`, `--capture-format F`,
  `--capture-view V`, `--capture-range S,E`, `--capture-bookmark ID`; attach `VideoCaptureHook`. (Mirrors the
  existing `--screenshot` parsing.)
- `game/menu/dialogs/DialogMediaDemo.cs` — "Record to video" → a small settings dialog (FPS/resolution/format) →
  **relaunch** the engine with the capture flags for the selected demo; show progress; on child exit, run the
  optional transcode. The same dialog serves a bookmark's "Export clip" with the range pre-filled. (See
  `demo-replay-and-spectator.md` §10 for the playback side of this dialog, §17.6 for the clip side.)
- `src/XonoticGodot.Server/DemoPlayback.cs` — expose a "playhead reached duration" signal/callback the capture hook
  consumes to end an unattended capture (already needed by replay UI to show "end of demo"), plus the same
  callback at an arbitrary end tick for §3b, and marker lookup for `--capture-bookmark`.
- `../../docs/RUNNING.md` — document `--capture-video` next to `--screenshot` once it lands.

The recording (`.xgd` demo writing) and playback live entirely in `demo-replay-and-spectator.md`; this spec owns only
the **render-to-file** layer on top.

---

## 7. Testing

Video capture is inherently I/O + GPU, so tests are thin and the proof is manual; keep the pure parts unit-tested:

- **Settings parse (headless, `XonoticGodot.Tests`):** flags/cvars → `VideoCaptureSettings` (fps/size/format/ffmpeg/
  dir), incl. `0×0 → window-size` and format-needs-ffmpeg gating.
- **ffmpeg command build:** `(settings, in.avi) → argv` for mp4 and ogv; absent-ffmpeg → "keep AVI, log note" path.
- **Range resolution (§3b):** `--capture-range` parses to start/end ticks; `--capture-bookmark` resolves to the
  same pair through the pre/post rule and clamps at both ends of the demo; an unknown marker id fails with a
  named error rather than capturing the whole demo.
- **Manual (the real proof):** `--playdemo <bot-match.xgd> --capture-video out.mp4 --capture-fps 60 --capture-size 1920x1080`
  on a recorded `--host` bot match → produces a smooth, audio-synced file; verify even frame timing by capturing on a
  deliberately throttled run (output must be identical length/cadence to an un-throttled run). Spot-check a frame via
  the existing `--screenshot` path for visual parity.

---

## 8. Future options (explicitly out of first cut)

- **Direct-to-ffmpeg `MovieWriter`** — a custom `MovieWriter` subclass that pipes raw frames+audio into ffmpeg's
  stdin (no intermediate AVI) for compressed `.mp4`/`.ogv` with no big temp file. The clean upgrade once the AVI path
  is proven.
- **PNG-sequence writer** — Godot's built-in lossless option, for offline grading/compositing workflows.
- **Window-independent resolution** via a target-sized `SubViewport` (supersampled capture above display res).
- **Native Ogg-Theora encoder** (Xiph libs) for true DP-parity `.ogv` with zero external deps — only if the ffmpeg
  dependency proves unacceptable.

---

## 9. Phasing

- **Phase V0 — AVI capture from CLI.** `VideoCaptureSettings` + `VideoCaptureHook` + `Main` flags + Movie Maker mode
  at launch + quit-on-demo-end. *Deliverable:* `--playdemo X --capture-video out.avi` produces a perfect AVI.
- **Phase V1 — ffmpeg transcode.** Detect ffmpeg, transcode AVI→mp4/ogv, delete AVI, honest fallback. *Deliverable:*
  `--capture-format mp4` yields a compressed file when ffmpeg is present.
- **Phase V2 — Menu integration.** `DialogMediaDemo` "Record to video" settings dialog (FPS/resolution/format) +
  relaunch + progress + post-transcode. *Deliverable:* export a demo to video entirely from the menu.
- **Phase V2b — Sub-range capture.** `--capture-range` / `--capture-bookmark` + seek-before-capture + quit-at-end
  (§3b). Pairs with the bookmark work in `demo-replay-and-spectator.md` §17. *Deliverable:* a bookmark exports as
  a ~15-second clip instead of a 20-minute file.
- **Phase V3 — (optional) live capture + direct-ffmpeg writer.** Runtime toggle for live play; the pipe-to-ffmpeg
  writer. *Deliverable:* short live clips without a relaunch; no intermediate AVI.

Depends on `demo-replay-and-spectator.md` Phase 1 (a replay you can actually play back) before V0 is meaningful;
V0/V1 can be prototyped against the live `--host` session in the meantime.

---

## 10. Risks & open questions

- **Audio sync under runtime-enable (§6/3c)** — the mid-session driver swap is the fragile case; the relaunch path
  (3a) avoids it. Keep the menu on relaunch.
- **Window-size capture** — capturing at a resolution ≠ the display requires resizing the window (or a SubViewport).
  Fine for the first cut (set window size at launch); the SubViewport route is the polished follow-up (§8).
- **ffmpeg variance** — codec/flag availability differs across ffmpeg builds; pick conservative codecs
  (`libx264`/`aac`, `libtheora`/`libvorbis`) and surface ffmpeg's stderr on failure rather than guessing.
- **Exact Godot `editor/movie_writer/*` keys** — stable across 4.x but verify against 4.6 before wiring (§2).
- **Promote to an ADR?** The "lean on Godot Movie Maker + optional ffmpeg, don't bundle an encoder" call is
  arguably ADR-worthy alongside the demo-format decisions. Capture as one ADR if/when the demo+capture design is
  formally accepted.

[`MovieWriter`]: https://docs.godotengine.org/en/stable/classes/class_moviewriter.html

---

## 11. Implementation (T65, 2026-12-16)

The sections above are the design; this is what landed, and where it differs. Code: `src/VortexArena.Net/Capture/`
(all logic, Godot-free, tested in `tests/VortexArena.Tests/VideoCaptureTests.cs` and `VideoCaptureFileTests.cs`),
`game/VideoCaptureHook.cs` (render child), `game/CaptureRunner.cs` (runner), `game/net/NetGame.Capture.cs` (replay
drive, camera, console), flag parsing in `Main.cs`. User docs: `docs/DEMOS.md` "Video capture".

### 11.1 Processes: runner and render child (amends §3a, replaces §3c)

There is no `Engine.SetWriteMoviePath` in Godot 4.6 (only the getter); Movie Maker is switched on by
`--write-movie` at launch and nothing else. So **every clip is rendered by a fresh process**, and the process the
user starts is a **runner**:

- `--capture <out>` / `--capture-batch <jobs.json>` → `Main` adds only `CaptureRunner` (no Shell, no menu). It runs
  `CaptureBatchRunner` on a worker thread: per job, resolve the window (range, bookmark, or whole demo) against
  the demo header, write a `CaptureRenderJob` JSON, start the game as a render child with `--playdemo <demo>
  --write-movie <out>.capture-raw.avi --fixed-fps N [--resolution WxH] --capture-job <job>`, wait, read the
  child's `CaptureRenderResult`, trim, transcode. Jobs run one at a time. Exit 0 / 1 (some failed) / 2 (arguments).
- `--capture-job` → `Main` attaches `VideoCaptureHook` and boots the replay as usual. The child refuses to run
  without Movie Maker (`Engine.GetWriteMoviePath()` empty), runs with `VORTEX_AUDIO_NOIDLEMUTE=1` (an unfocused
  capture window would otherwise record silence through `snd_mutewhenidle`), never saves `config.cfg` (the
  `--capture-job` flag suppresses it in `MenuState`, like `--quit-after-seconds`; the runner flags do the same),
  and hides the replay control bar. Inside it the capture owns the playhead: the replay time commands, the bookmark
  jumps, `demo_at` triggers, `playdemo` and `capture` are refused (`CapturePlayheadGuard` holds the list) (a bind in the capture window must not seek, change the rate, or
  start another runner and so another game client).
- The child inherits only an allow-list of the parent's arguments (`--data`, `--main-pack`, `--cvar`,
  `+set`/`+seta`, renderer choice): never `--headless` (renders blank), `--port`, `--quit-after-seconds`,
  `--screenshot`, nor any other `+command` (`+connect`, `+map`, `+exec` would run one frame after the replay
  started). Then it gets `CaptureLaunch.ChildCvarPins`, after the passthrough so they win: `vid_fullscreen 0`
  and `vid_width`/`vid_height` at the capture size (ClientSettings.ApplyVideo sizes the window from them after
  `--resolution`), `vid_vsync 0`, `cl_maxfps 0`, `cl_frame_governor 0`, and the wall-clock overlays off
  (`showfps`, `showposition`, `cl_frameprofiler`, both spellings; their debug-build default-on is also skipped
  while `VideoCaptureHook.Active`).
- **Watchdogs** (`CaptureWatchdog`; they only decide failure): the child fails after 300 s without the replay
  becoming ready, and after 60 s without a drive step once it is (every later phase is a bounded number of
  steps). The runner waits for a child at most `ChildWallLimitSeconds` (both limits plus 2 s per frame the plan
  can render) and then kills its process tree.
- **Console clip dumps (§3c replacement).** In a running replay the `capture` command set (`clip`, `here`,
  `bookmark`, `demo`, `list`, `remove`, `clear`, `run`, `status`; `CaptureQueue`) queues clips of the watched demo;
  `capture run` writes `<user>/capture/jobs-<time>.json` and starts a **headless runner** on it. The game keeps
  running. Runtime-enabled capture of live play is not possible on this engine version and is not offered.
- **Flag names.** `--capture` is the primary name, `--capture-video` (this spec's name) an alias.
  `--capture-range` takes `a-b`, `a,b` or `a..b`, each side seconds or `m:ss` (the replay console's parser).
  Extra flags: `--capture-quality`, `--capture-ffmpeg`, `--capture-keep-avi`, `--capture-hashes`,
  `--capture-warmup`, `--capture-preroll`, `--capture-script` (T75 seam, §11.4).

### 11.2 Trimming the movie (new)

Launch-time Movie Maker records from the first drawn frame: loading curtain, warm-up and pre-roll land in the
file before the clip. `AviClip` cuts the clip out by **copying chunks** of the AVI (no re-encode), patching
`avih`/`strh`/`dmlh` totals and rebuilding `idx1`; audio chunks go with the picture they follow. This keeps "AVI
always, no dependencies" true for clips. Frame mapping: the child reports the engine process-frame number of the
first clip frame and of the quit frame; Movie Maker writes one picture per main-loop iteration including the one
that quits, so the file's last frame is the quit frame and `first = windowStart + (aviFrames − 1 − quitFrame)`
(`CaptureTrim.Locate`). The calibration is from the file, so a constant offset in how the engine numbers its
first frames does not shift the clip; the runner logs when the offset is non-zero. Limit: AVI 1.0 only (no
OpenDML `AVIX`), so a raw movie past ~4 GB (a long demo at high resolution) is not handled.

### 11.3 The fixed-step drive and determinism (amends §2)

`CaptureDrivePlan` replaces the wall-clock playhead advance in `NetGame.DriveReplay` (one line; the drive is
`NetGame.DriveCapture`). Per frame: hold paused until the replay is ready (demo open, first snapshot, loading
curtain gone, camera host up), render `WarmupFrames`, then **seek to `start − preroll`** (whole frames, so frame 0
of the clip lands exactly on `start`) on a frame aligned to the server tick phase (`TickPhasePeriod`: 72 Hz under
60 fps repeats every 5 frames, counted from the replay's first frame), hold a whole number of phase periods while
the seek marker reaches the viewer, then play pre-roll and clip with the playhead set to
`FixedStepClock.TimeAt(n) = start + n/fps` (n negative in the pre-roll; a product, never a running sum of `1/fps`,
and anchored at the clip start so window frames do not depend on the pre-roll) through `DemoPlayback.AdvanceTo`,
an absolute forward move: `Advance(target − Time)` can miss by an ulp (`a + (b − a) ≠ b`), and an absolute target
cannot be scaled by a playback rate. A playhead found past the frame's target (something else moved it) fails
the capture. Hold a 3-frame tail, quit. What was done for the owner's bar (bit-identical frames under capture):

- `sv_threaded` is forced off for a capture (`wantThreaded` gains `!VideoCaptureHook.Active`; replay hosts were
  already single-threaded since T76).
- The playhead is stepped by exact frames and is independent of when the replay became ready (tested over a real
  `DemoPlayback`: two captures with different load timing give bit-identical playheads and sampled entity state).
- The visual random streams are seeded at the seek (§11.7); Godot's global RNG (`GD.Seed`) gets the same seed, for
  whatever still draws from it.
- The camera is fixed for the clip and gets no input (`CameraInput.None`); Follow's damping runs on the fixed delta.

The sources of difference this section originally listed as remaining (unseeded `Random.Shared` and GPU particle
seeds, asynchronous streaming, ENet over UDP, wall-clock reads) are handled in §11.7, which also lists what is
still open. `--capture-hashes` remains the tool to measure what is left: capture the same clip twice and diff.

### 11.4 Camera views and the T75 seam (amends §3a `--capture-view`)

`auto` (default; the spec's `director` default does not exist yet: follow the lowest recorded id, else free-fly),
`follow:<id|name>` (a roster id or name, an id outside the roster refused with the roster list; remapped into the replay id range; `firstperson:` is accepted as Follow until
format v3 records view angles), `freefly[:x y z pitch yaw]`, `director:<name>` (any registered director, so the
action camera T79 needs no capture change), `script:<path.xgcs>` / `--capture-script`. The script view is a seam:
`CaptureCameraSeam.ScriptDirectorFactory` (T75 assigns it) returns a `CaptureScriptBinding(director, sampler?)`, and
the capture refuses a binding that is not `CameraDirectorCore.CanEvaluateDeterministically` (time-pure director
over a time-addressable sampler). Unset, a script capture fails with "not implemented in this build", and the
runner refuses it before launching a child (so T75 must assign the factory at process start, not from a match).

*T75 (2026-12-17):* `CinematicCapture.Install` (called from `Main` before the capture flags are read) assigns the
factory and `CaptureCameraSeam.ScriptSpanResolver`. The binding is a `ScriptedDirector` over a
`DemoTimeEntitySampler` opened on `CaptureScriptRequest.DemoPath` (the demo file itself, not the replay's
playhead), with the render clock mapped to demo time through `DemoPlayback.DemoSecondsAtReplayTime`. **Decision on
the open question:** a script job with neither `range` nor `bookmark` captures the script's span (first shot start
to last shot end, clamped to the demo as any range), not the whole demo; the runner logs "the script covers a-b".
An explicit range or bookmark still wins. Legacy `.dem` capture came later (§11.8); a script capture over a `.dem` loads the script through `campath_load` in the legacy render child.

### 11.5 Bookmarks (V2b)

`CaptureWindow.Resolve` implements §3b / demo-replay §17.4: `[mark − pre, mark + post]`, the marker's own override
first, clamped to the demo, an unknown id an error. Keys: an integer is the marker id, `#n` the n-th mark in time,
anything else a unique label. `demo_bookmark_pre` / `_post` are registered by the bookmark work (T78, `Cvars.cs` on demo/format-v3), not here, so the two branches merge without a duplicate definition; until then the capture reads them when a cfg sets them and falls back to 10 / 5. The markers come through
`ICaptureMarkerSource`. **Wired (feature-demo-merge, 2026-12-17):** `DemoTrailerCaptureMarkers` reads the v3 marker
trailer (user marks; `IncludeAutomatic` adds kills/flags/rounds) and converts ticks with `DemoMarker.DemoSeconds`,
the conversion `DemoPlayback.MarkerSeconds` uses, so a bookmark clip and `demo_bookmark_next` agree on the instant.
`CaptureRunner` passes it to `ProcessCaptureRunnerHost`. The `.xgb` sidecar (T63) is still missing.

### 11.6 Manual checklist (nothing here has run on a real engine)

1. `--playdemo <bot match> --capture out.avi --capture-range 10-20 --capture-fps 60 --capture-size 1280x720`:
   the AVI has 600 frames, opens in a player, shows the replay (not the loading screen) from its first frame,
   and the runner did not log a frame-offset note (if it did, check that the first frame is the clip's).
2. Audio is present and in sync (a rocket's sound with its explosion), with the capture window unfocused.
3. `--fixed-fps` really sets the movie rate (the AVI header says 60 fps) and the window is 1280x720, also with
   `vid_fullscreen 1` and another `vid_width`/`vid_height` in `config.cfg` (the child's `--cvar` pins).
   With a debug (editor) build and `showfps 1` in the config, no fps counter or profiler graph is in the movie.
4. `--capture-hashes` twice: the two `.frames.txt` files are identical (if not, see §11.3's remaining sources).
5. With ffmpeg on PATH, `.mp4` and `.ogv` play in a browser / VLC; without it the AVI is kept with the note.
6. `capture here clip 5 2; capture run` in a windowed replay starts a headless runner and writes the clip into
   `<user>/videos/`; the game stays responsive (two clients: mind the memory, CLAUDE.md).
7. `--capture-view follow:<name>`, `freefly:x y z pitch yaw` and `director:follow` frame what they say for the
   whole clip; no control bar or cursor appears in the movie.
8. Closing the runner window mid-batch stops the child instead of leaving it rendering.
9. A player's `config.cfg` is unchanged after a capture (runner and child both started), including after a child
   that failed back to the menu.
10. In the capture window, a key bound to `demo_seek` or `capture run` prints the refusal and the clip is unaffected.
11. A render child that hangs before the replay is ready fails after 300 s with exit 3 (try a demo whose map is
    missing from the data folder) and the batch goes on to the next clip.
12. *(Hardening 2026-12-17.)* The child's log shows `[capture] preloaded the clip's assets: N model(s), …` and then
    "rehearsing the clip" on every render; the rehearsal frames are trimmed away.
13. Two `--capture-hashes` renders of a clip with a looping scene particle emitter (or a map with animated
    surfaces) and different `--capture-warmup` values give identical `.frames.txt` files.
14. In a replay, `set cl_actioncam_distance 400` (not saved), preview `director:action`, then `capture here …;
    capture run`: the movie's framing matches the preview; the runner's command line in its log shows
    `--cvar cl_actioncam_distance 400`.
15. No `[capture] N shader(s) were built before the capture clock existed` error in a child's log.

### 11.7 Bit-identical frames: what is deterministic, and what is not (2026-12-17)

The owner's bar (decisions 2026-12-16): **bit-identical frames under video capture**. The fixed-step drive (§11.3)
makes the playhead exact; this section is everything else a frame depends on. Code:
`src/VortexArena.Common/Presentation/` (`VisualRandom`, `PresentationDeterminism`), `src/VortexArena.Net/Capture/VisualSeed.cs`
(`VisualSeed`, `ReplayVisualSeeding`), `src/VortexArena.Common/Presentation/CaptureShaderTime.cs`,
`src/VortexArena.Engine/Particles/VisualParticleRng.cs`, `src/VortexArena.Net/InProcessLink.cs`, the plan's gates in
`CaptureDrivePlan`; game side `game/client/VisualClock.cs`, `game/client/DeterministicParticles.cs`, `NetTransport`'s
in-process mode, `NetGame.Capture.cs` / `NetGame.Replay.cs`, `VideoCaptureHook`. Tests: `VisualRandomTests`,
`InProcessLinkTests`, `VideoCaptureDeterminismTests` (the harness, `CaptureDeterminismHarness`),
`CaptureDeterminismFollowUpTests`, `CaptureDeterminismAuditTests` (source audits).

**Seeded visual randomness, one stream per system.** Client visual code no longer draws from `Random.Shared`,
private `new Random()` instances or Godot's `GD.Randi/Randf/RandRange`: it draws from `VisualRandom`'s streams
(`Particles` for the faithful particle simulation's `lhrandom`, `Effects`, `GpuParticleSeeds`, `Gibs`, `Casings`,
`Decals`, `EntityView`, `Beams`, `Muzzle`, `Sounds`, `MapEmitters`, `World`, `Hud`, `Music`). Each stream is
SplitMix64 seeded from `StreamSeed(master, index)`, so a change in how much one system draws never shifts another.
Unseeded (live play) the streams start from entropy, exactly as random as before. Seeds (`VisualSeed`, all pure
functions of recorded data and the request):

| When | Seed | Where |
|---|---|---|
| A replay opens | `ForDiscontinuity(ForDemo(header), 0)` | `NetGame.BeginReplayVisuals` |
| The viewer applies a discontinuity (seek, backward step, rewind start/settle) | `ForDiscontinuity(base, toSeconds)`; base = capture seed in a render child, else the demo seed; skipped with `demo_visual_seed 0` outside a capture | `NetGame.OnReplayDiscontinuity`, after the transient clear |
| The capture seeks | `ForCapture(demoSeed, job)`: window, fps, pre-roll, view; not the warm-up or paths | `NetGame.DriveCapture` (also `GD.Seed`) |
| The replay ends | entropy again | `NetGame.EndReplayVisuals` |

`ForDemo` hashes header fields (map, gametype, map hash, start wall clock, duration, tick rate, frame count, kind,
recorder, roster), not the file. The discontinuity seed ignores where the seek came from, which is what gives an
ordinary replay "same effects after any seek" for everything spawned after the seek.

**Threads.** Every stream is drawn from on the main thread only (the sound system's identical-sound offset included:
every `StartSound` caller is main-thread code, the mixer thread only mixes). The one system that draws off the main
thread, the faithful particle simulation on its worker (`ParticleSimRunner`), does not draw from the shared
`Particles` stream: `VisualParticleRng` keeps a private generator and adopts the shared stream's seed at a sync point
(`ParticleSimRunner.SyncRng`: `Begin`, `Flush`, an in-place spawn, the backend's in-place update), always on the main
thread with no worker run in flight. A reseed issued while a run is in flight (the capture's seek, a teardown's
`Unseed`) therefore reaches the particles at the next `Begin`, a point fixed by the call order, never by thread
timing. The legacy presentation shares `EffectSystem` and the faithful particle backend with the native one, so its
effects draw from these streams too (legacy `.dem` capture, §11.8, seeds them at its seek).

**What a discontinuity resets** (beyond the transient clear of §7, so nothing drawn or counted before the capture's
seek reaches the clip): the cosmetic ice blocks and their cached frame choice (`CosmeticModelLayer.ClearTransients`),
the intermission music pick (`MusicPlayer.ClearTransients`), the control-point icon punch/lift animations and the icon
bob clock (`ClientEntityView.ClearTransients`), the map emitters' rescan cadence (`MapParticleEmitters.ClearTransients`),
the faithful particle clock (`FaithfulParticleBackend.ClearAndRestartClock` → `ParticleSim.RestartClock`; a running
float sum whose rounding at a clip frame depended on the frames before the seek), and the particle-count carry-over of
every effect block (DarkPlaces' `particleaccumulator`, per block across spawns: `ParticleEmitterInfo.AccumulatorEpoch`
and `EffectInfoEmitter.AccumulatorEpoch` start a new epoch, so the next spawn starts from zero). The harness found the
last one: a replay that had played effects before the capture's seek spawned its first post-seek particle one spawn
earlier.

**Presentation clock.** `PresentationDeterminism.Enable(clock)` (render child only, from `VideoCaptureHook.Configure`)
routes the wall-clock reads in visual code through `VisualClock`: light styles (`WorldLightRenderer`,
`DynamicLightRenderer`), damage numbers, the announcer queue, info messages, the nade rainbow, warpzone camera
resize hysteresis and trace throttle, waypoint sprites (fallback), hit-sound antispam, the entity cull grace, the
fake-shadow drop cache, and `IModHost.Time`. The clock is `CaptureDrivePlan.PresentationSeconds`: drive frames / fps
before the seek, then `10000 + (frames since the seek) / fps` (a product, monotonic across the seek). Timing that
only measures cost (profilers, budgets in logs) keeps the real clock. While enabled the HUD redraw cap is off (every
panel redraws every frame) and the server's wall-clock catch-up budget (`sv_catchup_wallbudget_ms`) is ignored.
`CaptureDeterminismAuditTests` scans the client's visual code and fails on any unseeded draw (`Random.Shared`,
`new Random()`, `GD.Rand*`) and any wall-clock read that does not say, on its own line, why it cannot change a frame
(see "Audit" below).

**The camera** *(integrated 2026-12-17, feature-demo-merge)*. Camera paths (T75: the evaluator, every shot source
including T79's `action`, `ScriptedDirector`) and the camera directors (free fly, follow, the action camera, the
legacy override) draw no random numbers, seeded or not, and read no clock: their time is the `CameraContext` the host
hands them (the entity render clock, mapped to demo time for a script) and the host's frame dt, which Movie Maker
fixes at 1/fps. So they need neither the visual streams nor `VisualClock`; verified, not changed.
`CaptureDeterminismAuditTests.Camera_Directors_And_Camera_Paths_Read_No_Randomness_And_No_Wall_Clock` scans them
with no allowlist; `ActionShotSourceTests.Capture_Script_With_Action_Shots_Renders_The_Same_Twice` renders a
`--capture-script` binding with action shots forward, again and backward to identical poses.

**Shader clocks.** Godot's built-in `TIME` counts every engine frame since the process started; under Movie Maker
that is (frames so far) × step, and the frames before the drive starts (boot, the loading curtain, frame-yielding
loads) differ between renders, so Q3 surface animation (`tcMod scroll/turb/rotate/stretch/page`, `animMap`,
`deformVertexes`, all in `ShaderCompiler`), the hero water, the warp-zone ripple and the modern particle process
shader would be out of phase at the clip. While determinism is on, every generated shader is rewritten when it is
created (`CaptureShaderTime.Apply`, at `ShaderCompiler.SharedShader`, `HeroMaterials`, `PortalRenderer`,
`ModernParticleShaders`): each `TIME` token becomes the global uniform `va_capture_time`, declared after the shader's
header. `VideoCaptureHook` registers the global at `Configure` (before any shader exists) and publishes
`CaptureDrivePlan.ShaderSeconds` into it after every drive step: drive frames / fps before the seek, frames since the
seek / fps from it on (small, so float32 shader arithmetic keeps its precision; wrapped at 3600 s like `TIME`).
DarkPlaces' `dp_time` (`NativeColour.Frame`, a running sum since the world first processed) follows the same clock in
a render child. Outside a capture the sources are untouched and `TIME` is Godot's.

*(Hardening, 2026-12-17.)* The rewrite is a tokenizer over the shading language: comments, string literals (an
`#include` path) and member names (`s.TIME`) are left alone, the declaration anchors after the first real
`shader_type` statement and any `render_mode`/`stencil_mode` after it, and it is preprocessor-guarded
(`CaptureShaderTime.Declaration`, `#ifndef VA_CAPTURE_TIME_DECLARED`) so a shader and its include bodies may each
carry it. The declaration ends in a newline, so code that shared a line with the header (`shader_type spatial;
render_mode unshaded; uniform float k;`) never lands after `#endif`, which Godot's preprocessor rejects.
`RewriteInclude` handles `ShaderInclude` bodies (declaration on top), `IncludePaths` lists a source's `#include`
targets (bounded). Shaders this game does not generate (a `.gdshader`, a shader embedded in a `.tres`/`.tscn`, a
model file's `ShaderMaterial`, a sky material) are rewritten after Godot loaded them, on the `Shader` object's code,
by `DeterministicShaders` (render child only); there is no file-text rewrite (Godot parses the resource file itself,
and the `code` property it yields is the same source; a `.tres` text rewriter written in the first hardening pass
had no load path to hook into and was removed on review). It walks a node's materials (overrides, overlays, mesh
surfaces, multimesh meshes, next passes, particle process and draw passes, CPU particle meshes, fog volumes, canvas
materials, a world environment's or a camera's sky), rewrites each include body that reads `TIME`, then the
shader's own code, once per shader. A shader whose only `TIME` is in an include also gets the declaration at its own
top level (`Rewrite(code, declare: true)` / `ApplyDeclaring`): an include pulled in inside a function body would
otherwise declare the global inside the function, which does not compile; with the shader declaring first, the
include's guarded copy is skipped. It looks three times, because a node's materials are not all there when it
enters the tree: at `NodeAdded` (before `_Ready`), again in `frame_pre_draw` of the same frame for every node that
entered during it (a material set in `_Ready` or the same frame's `_Process`; scope `capture.shaders`), and over the
whole tree at every replay discontinuity, the capture's seek among them (`SweepAtDiscontinuity`), which catches
anything assigned later in the warm-up or the rehearsal. The clip-start log line counts what each pass adopted. Registration: `Main` registers the global at boot beside `WorldTint`
(`VideoCaptureHook.EnsureShaderClockRegistered`, every process, one unused float outside a capture) and `Configure`
calls it again BEFORE switching determinism on; `CaptureShaderTime.Apply` only rewrites after
`MarkUniformRegistered`, and counts any request made earlier (`UnregisteredRequests`, logged at the clip start), so a
rewritten shader can never compile against a missing global. `CaptureDeterminismAuditTests` also checks the game's
own shader builders per construction site: in every game file whose shader text reads `TIME` (or that uses a `src/`
generator whose text does, found by the scan and followed through the generators that call it: `Q3StageGlsl`,
`DpSurfaceShaderGen`, `AutospriteShaderGen`), every `Code = …` applies `CaptureShaderTime.Apply` on its line (or
the next) or carries `// capture-shader-time: <reason>`, so a second shader added beside a rewritten one fails.

**Assets.** While enabled, `BackgroundAssetStreamer` runs a request's off-thread phase on the caller's thread and
builds everything ready each frame (no budget, no debt), so an asset asked for mid-clip lands on the next frame in
every render. `IdleWarmer` runs a fixed count of items per frame (`CaptureItemsPerFrame`, 4) instead of a millisecond
budget, so warm work queued at any point, the clip included, runs on a frame fixed by when it was queued. The drive's
warm-up waits for `BackgroundAssetStreamer.AnyPending`, `IdleWarmer.AnyPending` and `GpuWarmPass.AnyRunning`
to clear (`CaptureDrivePlan.Step(..., assetsSettled)`), up to `MaxAssetWaitSeconds` (120 s), then seeks anyway and
logs it (`AssetsUnsettledAtSeek`). The streamer's pending count is kept per streamer, so a streamer freed with
requests still queued on the shared worker lane takes all of them out of the process-wide count (it used to subtract
only the built-but-unrun ones, leaving `AnyPending` true for the rest of the process). An asset first needed
mid-clip still loads, synchronously, on the frame that asks for it, which is the same frame in every render.

**Clip asset list** *(hardening, 2026-12-17)*. When the replay is ready, the render child scans the clip from the
demo itself (`CaptureAssetScan`: a second `DemoPlayback` of the file, pre-roll start to clip end, one recorded tick at a
time): every entity model with its skin (players flagged, so they go through the skeletal loader), every sound sample
(stop records excluded) and every effect id and effectinfo name. Sorted, deduplicated, bounded (1024 per list, 256
characters per name, an hour of ticks) and safe on truncated or hostile event records. `NetGame.PreloadCaptureAssets`
loads the models and sounds and renders the models offscreen (`GpuWarmPass.WarmNodes`), so their pipelines compile
in the warm-up; the plan's asset gate holds the rehearsal and the seek until that pass is done. Effects are listed
(logged) but not warmed individually: NetGame's map-load `GpuWarmPass.Run` renders one instance of every effect and
projectile material family (the asset gate waits for it), and the rehearsal covers the rest. Textures load with the
models whose skins use them. The preload runs after the capture view is applied and catches everything it throws
(logged; the rehearsal still loads what the clip draws): an exception escaping it once skipped the view setup, which
a latch had already marked done, and the clip rendered from the default camera.

**Rehearsal** (always on since the hardening round, 2026-12-17: the owner's default was "on under capture", and since a
rehearsed render repeats only other rehearsed renders, it is the only kind. `CaptureRenderJob.Rehearse` is always
true; `--capture-rehearse` and the job key `rehearse` still parse and change nothing; `capturevideo_rehearse` is
gone). It about doubles the render time. The waits above only drain what was already queued; nothing knows in advance which models,
sounds, textures and shader pipelines the clip will show. With a rehearsal the plan, once the warm-up has settled,
seeks to the pre-roll start and plays the pre-roll and the clip once at the fixed step (`CapturePhase.Rehearsal`;
every frame is trimmed away, like the warm-up), then returns to the warm-up and waits for everything the rehearsal
asked for to settle before the real seek. That also covers what C# cannot wait for: the driver's asynchronous
pipeline compilation (Godot draws with its generic shader until a pipeline is ready) happens during the rehearsal.
The pin (below) moves by the rehearsal's length (`RehearsalFrames`: its seek frame, the pre-roll and the clip, and its
last frame), so a rehearsed render repeats other rehearsed renders of the clip, not an unrehearsed one (its world clock
at the seek differs).

**Pinned seek frame.** The replay world's clock (`SimulationLoop.Time`, which item spin/bob, waypoint sprites and
other world-time visuals read through `Api.Clock`) and the server's float tick accumulator both advance from the
first drive frame at the fixed delta, so at the seek they depend on WHICH frame the seek happens on. Seeking "after
the warm-up once ready" made that depend on load time. The capture now seeks on `PinnedSeekFrame` (30 s of frames,
whole tick-phase periods) unless the replay, the warm-up or the assets are later (`SeekLate`, logged). The pin does
not depend on the warm-up, so a different `--capture-warmup` renders the same clip. This relies on the replay
server and the drive starting on the same frame (both run from `NetGame._Process`, `DriveReplay` just before
`_server.Tick`).

**In-process link.** `NetTransport.InProcessOnly` (set by `VideoCaptureHook.Configure` unless `VORTEX_CAPTURE_UDP=1`)
makes the replay host's server and its viewer's client exchange packets through `InProcessLink`: copied into the
other side's inbox, delivered in send order on its next poll, never dropped; RTT 0, loss 0, address 127.0.0.1. No
socket, no ENet timers. The capture child cannot connect anywhere else (the switch is process-wide on purpose and
only a render child sets it). Both ends see ENet's events: the server gets Connected/Disconnected with the client's
id, the client gets them with the server's id (1), and the client counts as connected once its poll has handed out
the Connected event (ENet's status). A drop (a reject, a kick, the server closing) marks the client dropped at once
(`IsActive` false, so `ClientNet.ConnectionLost` fires) and queues its Disconnected event behind whatever was sent
before it. `NetTransport.Poll`'s in-process branch is `InProcessLink.Dispatch`, which the tests run.

**GPU particles.** `DeterministicParticles.Apply` sets `UseFixedSeed` and a `Seed` from the `GpuParticleSeeds`
stream on every `GpuParticles3D` the code creates or restarts (EffectSystem bursts, pooled bursts, effectinfo
bursts and trails, projectile trails, modern backend bursts, weather); `DeterministicParticles.Install` (from
`VideoCaptureHook._Ready`) hooks `SceneTree.NodeAdded` and seeds every `GpuParticles3D`/`CpuParticles3D` that enters
the tree without a fixed seed (scene-authored and engine-made ones). The step is pinned too: under Movie Maker every
frame has the same delta, so a node's `fixed_fps` steps, its interpolation fraction and its `preprocess` steps (run at
1/`fixed_fps`) repeat in every render; a node with `fixed_fps` 0 (which would step by the frame delta and preprocess
at an engine default) is given the capture's frame rate and no interpolation, so it steps once per captured frame and
preprocesses at that fixed step. Limits that cannot be removed from C#: the particle shader runs on the GPU, so
another GPU, driver or Godot version may round differently, and a long `preprocess` or a sub-emitter chain amplifies
any difference.

*(Hardening, 2026-12-17.)* `ParticleCapturePolicy.Pin` (Godot-free) pins a node's step: the capture rate (and no
interpolation) for `fixed_fps` 0 or a rate that does not divide the capture rate (a remainder carried across frames);
a dividing rate is kept. `preprocess` becomes (n − ½) steps, n = the steps Godot's `while (todo >= 0)` loop ran for
the authored value: the loop then runs exactly n times with half a step of margin, so the count no longer hinges on
float rounding (capped at a minute of steps). Emission-time `randomness`, the explosiveness spread and
`lifetime_randomness` all derive from the fixed seed. `ParticleRestartWatch` tracks the nodes the hook seeded: a rising `emitting` edge (a scene re-firing a one-shot, or switching a node back on) is a restart
and gets a fresh seed from `RenderingServer.frame_pre_draw` (after every `_Process`, before the GPU steps it; scope
`capture.particles`). At every replay discontinuity, after the reseed (`DeterministicParticles.ResetAtDiscontinuity`
from `NetGame.OnReplayDiscontinuity`), looping emitting nodes restart with a fresh seed and the rest are reseeded:
their emission phase at a clip frame then counts from the capture's seek, not from a load-time-dependent number of
frames before it. Seeds come off one stream, so the order they are drawn in decides which node gets which; the watch
lists nodes in tree-entry order, which an asynchronously loaded scene can change between renders, so every list is
put in node-path order first (`ParticleRestartWatch.OrderStable`, ties keep entry order). A watched node that is
reparented (NodeRemoved, then NodeAdded with the hook's fixed seed already on it) is recognised by `WasTracked` and
watched again; ids of freed nodes are pruned at each discontinuity. A node whose `fixed_fps` divides the capture rate
keeps it (30 in a 60 fps capture steps every other frame, on a fixed pattern). Left: a `Restart()` on a node that is
already emitting raises no edge and keeps its seed (still the same in every render); two scene particle nodes with
the same path (auto-generated names) order by entry.

**Camera tunables** *(hardening, 2026-12-17)*. A render child is a fresh process that reads only the saved config,
so a preview with unsaved camera settings (or `cl_camera_follow_grace`, which is never saved) framed differently from
its capture. `CaptureLaunch.CameraTunables` (every `cl_actioncam_*`, the follow grace, `fov`, `chase_back/up/front/
overhead/pitchangle`, and `ViewTunables`: `chase_active`, `cl_spectate_smoothangles`, view-height and stair smoothing,
bob, roll, kick, idle sway, death tilt, event chase, zoom, and the weapon model's presence, scale and
follow/lean/bob motion; an explicit, reviewed list, each name checked against the source by a test) are read from the starting session (`CameraTunablePins`: finite numbers of at most 32
characters only), put on the runner as `--cvar` pins (`RunnerArgs`), and carried to every render child by
`Passthrough`, which drops the parent's own `--cvar`/`+set` of the same cvar (a `+set` runs after boot and would undo
the pin). The console's `capture run` and the Demos menu's Export both pass them.

**Audit** *(hardening, 2026-12-17; widened on review the same day)*. `CaptureDeterminismAuditTests` scans
`game/client`, `game/hud`, `game/audio`, `game/loaders`, `game/decor`, `game/text`, `game/net` (NetGame and its
partials build the replay's visuals), `game/modding`, `game/console` and the files directly in `game/`, and in `src/`
the Godot-free visual code (`VortexArena.Engine/Particles`, `/Audio`, `/Effects`, `/Rendering`,
`VortexArena.Common/Presentation`, `VortexArena.Formats/Materials`, `VortexArena.Decor`). Every `game/` folder is
either scanned or listed with a reason (`game/legacy`: not yet, apart from the `.dem` capture drive, see §11.8;
`game/menu`, `game/editor`, `game/vmap`: never drawn in a render child), and a test fails on a new folder that is
neither. Missing folders fail the tests
(`RequireSources`) instead of passing with nothing scanned. Exceptions are annotations on the line that reads the
clock or draws the number, `// capture-audit: <reason>` (or alone on the line above), replacing the per-file count
allowlist, which let a new read slip in wherever an old one went. There is no file-wide exception (an earlier
`capture-audit-file` note was dropped on review: it excused every future read in the file); profilers and benchmarks
annotate each read. An annotation that excuses nothing fails as stale.

**What is and is not bit-identical** (same machine and build unless said otherwise):

| Part of the frame | Promise | Basis |
|---|---|---|
| Playhead, entity poses, camera | bit-identical, any machine | fixed-step drive, pinned seek, time-pure camera (harness + audit) |
| Effects spawned, sounds started, their random draws | bit-identical, any machine | seeded streams, reseeded at the seek (harness) |
| HUD, light styles, damage numbers, announcer | bit-identical, any machine | capture clock (audit) |
| Animated surfaces | bit-identical on one machine/build | shader clock; GPU arithmetic may round differently elsewhere |
| GPU/CPU particles | bit-identical on one machine/build | fixed seed, pinned step and preprocess, restart at the seek; the GPU simulates |
| Assets on screen | bit-identical on one machine/build | scan + preload + rehearsal + asset gate; a pipeline compiled mid-clip would still land on a driver-chosen frame |
| Sound mix | expected identical, not compared yet | Movie Maker lockstep |
| Mods (`cl_allow_mods 1`) | not promised | a mod call's CPU budget is wall time |
| Legacy `.dem` | not promised (offered since §11.8) | the drive is audited and repeats the recording's state; the presentation is not audited |

**The harness** (`CaptureDeterminismHarness`) runs the capture drive headless with the shipped pieces in NetGame's
order (plan over a real `DemoPlayback`, real `ReplayVisualSeeding`, a real `SimulationLoop` at the fixed delta whose
ticks copy entities and drain events into an `InProcessLink`, a viewer that applies discontinuity markers through
`ReplayPresentationReset` and frames a real `FollowDirector`). The viewer runs the shipped Godot-free client code: the
faithful `ParticleSim` on its worker thread through `ParticleSimRunner` and `VisualParticleRng` (with the backend's
clock restart on a discontinuity), and `DpSoundSystem` starting sounds whose identical-sound offset draws from the
sound stream; a lazily loaded model stands in for streaming and pipeline compilation. It hashes every clip frame:
playhead, world, presentation and shader clocks, entity poses and whether their model is loaded, effect spawns with
their draws, sound starts with variant and start offset, the particle pool byte for byte, the camera pose, per-stream
draw counts. Two renders that differ in load time, warm-up length, asset timing, prior playback or the particle
worker's schedule (a random spin on the worker, with the seek's reseed landing mid-run) hash identically; unseeded
streams, no pin with a different warm-up, or a model whose load time differs without a rehearsal, do not (the
negative controls). What the Godot node classes add on top (EffectSystem's scene nodes, gibs, casings, decals) cannot
run headless; the source audit covers them instead.

**Watchdogs.** The runner's backstop budgets the frames the plan only waits on (the pinned seek and the asset
allowance) at `HeldFrameSecondsBudget` (0.25 s) instead of the 2 s of a rendered frame, which had added about five
hours at 60 fps. A render child also prints a heartbeat every `HeartbeatSeconds` (20 s), and the runner stops a child
that prints nothing for `SilenceLimitSeconds` (180 s, exit `SilentExit`): a frozen main loop now holds its 2.5-4 GB
for minutes, not until the backstop. Movie Maker still writes the pre-seek frames (about 30 s of them, plus the
rehearsal when asked for) into the raw AVI, which the trim drops; budget that disk space per clip.

**Still open** (each needs a real engine run, or an owner call):

- Client interpolation and animation state that persists across the seek (snapshot baselines, per-entity animation
  timers keyed to receipt), as far as a Teleported snapshot and `ClearTransients` do not reset it. The harness
  models the snapshot path and the Godot-free client systems; the Godot node classes are covered by the source audit
  (no unseeded draws, no unlisted wall clock), not by a run.
- A shader pipeline the scan, the preload and the rehearsal all missed and that is first compiled during the clip
  lands on a frame the driver chooses (Godot's generic-shader fallback is meant to look the same; unverified).
  Rehearsal is always on (owner default 2026-12-17).
- Scene particles: a `Restart()` on an already-emitting node keeps its seed (repeatable, but unlike live play).
- Scene shaders: a material assigned to a node already in the tree, on a later frame, during the clip itself keeps
  Godot's `TIME` until the next discontinuity's sweep (the NodeAdded, same-frame and seek passes catch the rest).
- `NetGame`'s listen-host auto-join retry reads the wall clock (annotated); whether that path can run in a replay
  host was not verified.
- None of the Godot-bound paths (`DeterministicShaders`, `DeterministicParticles.ResetAtDiscontinuity`,
  `PreloadCaptureAssets`) has run in a test; their Godot-free parts (`CaptureShaderTime`, `ParticleRestartWatch`,
  `ParticleCapturePolicy`, `CaptureAssetScan`) have. The manual checks in the owner's checklist cover the rest.
- `game/legacy` is not audited: `GodotLegacyPresentation.cs` derives the `r_showtoggle` phase from `Time.GetTicksMsec`,
  `GodotLegacyPresentation.Scene.cs` holds scene builds for a wall-clock read grace, the precache has a wall-clock
  budget. `.dem` capture is offered anyway (§11.8, owner decision): all three must move to the capture clock before
  its frames can be promised bit-identical. The `.dem` capture drive itself is scanned (`LegacyCaptureDriveFiles`).
- Mods: a mod's per-call CPU budget is wall time (`cl_allow_mods 0` for captures is the safe setting).
- Audio: the identical-sound start offset is seeded; the mix itself is Movie Maker's lockstep, not compared yet.
- Legacy `.dem` capture: offered since §11.8; its presentation's own clocks were not audited (see there).

### 11.8 Capturing a legacy `.dem` (T65 x T75, 2026-12-17)

Owner decision 2026-12-17 ("Camera-path editor UX": `.dem` script list + export, which needs `.dem` capture). The
runner, the job file, the trim, the transcode and the watchdogs are unchanged; what differs is the render child.

- **Launch** (`CaptureLaunch`): a demo ending in `.dem` goes to the child as `--legacy-demo <path>` instead of
  `--playdemo`. `--legacy-data` travels (the child needs the Xonotic data; else the saved `legacy_xonotic_data`);
  `--legacy-menu`, `--legacy-connect/-map/-gametype/-bots` and `--legacy-demo` itself are dropped. The runner reads a
  `.dem`'s length from `DpDemoIndex.Scan` (no build gate) and gives it no bookmarks (`LegacyAwareMarkers`).
- **Drive** (`game/legacy/LegacyGame.Capture.cs`, profiler scope `legacy.capture`, nested in `legacy`): the same
  `CaptureDrivePlan` as the native replay, stepped before the session's frame, over `LegacyCaptureTimeline`
  (`src/VortexArena.Legacy/Replay/`). Until the first level is up the recording plays on the frame clock (a held
  DarkPlaces playback would never read its signon); then it is **positioned** (`LegacyCaptureTimeline.Position`: a
  restart to the plan's seek target, then held), so the plan's warm-up and asset wait (`SceneSettled`) are spent on
  the level the clip is in, and the recording cannot play on into another level before the seek. The seek always
  **restarts** the recording
  (`LegacyDemoTimeline.Seek(t, restart: true)`, with the warm-up), so the client program's state at the clip is a
  function of the recording alone; from then on the session stays paused and only `LegacyDemoTimeline.AdvanceTo`
  moves it, landing on each frame's demo time exactly (`FastForwardDemo`, not quiet, then the frame clock resumes).
  The frame clock itself (`LegacyGame.Now`) is the movie's in a render child: one 1/fps step per process frame.
- **Level changes** (review fix, 2026-12-17): a restart reads a multi-level recording from its first level, and
  every level it began used to load its map, tearing down the shown one, so a clip past a level change began on
  models still being built (after the seek, on frames that depend on the machine). `LegacyDemoTimeline` now names
  the level a seek lands in before the new session starts (`RestartTargetSegment`), and the presentation
  (`LegacyRestartWorldKeeper`) lets the levels before it **pass through** without touching the shown world, then
  keeps the shown map when the target level names it (it does, after positioning). What a passed-through level
  gives up: its client program runs to the next serverinfo with the shown map's collision for its traces; nothing of
  it survives the next level's program start except cvars it wrote. A seek that stops in a level it read through
  (the index saw fewer levels than there are) loads that level afterwards (`EndRestart`). The same applies to an
  interactive backward seek across a level change, which no longer rebuilds every map on the way.
- **Seeds**: the client program's RNG and `gettime` are seeded from the recording as in any legacy timeline
  (`DpDemoIndex.Seed`, `LegacyDemoTimeline.Deterministic`); at the seek the visual streams and Godot's generator
  are reseeded from `VisualSeed.ForCapture(recording seed, job)`, after the seek's transient clear.
- **Camera** (`LegacyCaptureView`, Godot-free): the recording's own view until the seek (the viewer's
  `cl_camera_director` never runs in a render child), then pinned for the rest (`cl_camera_director` overridden,
  input cut, `camera_director`/`camera_follow`/`demo_restart`/`campath_*` refused by
  `CapturePlayheadGuard`). `auto` = the recording's own view; `follow:<name|n>` resolves on the scoreboard at the
  clip's start; `director:<name>` and a script watch the lowest-numbered player; a script loads through
  `campath_load` and fails the job if it has no shots. On the seek's step (the clip's, also the rehearsal's) `LegacyCameraOverride.BeginCapture`
  deactivates whatever director ran and forgets the action cameras' rooms and trajectories: the pinned camera takes
  over with a **cut** (not the 0.3 s switch blend, which a short pre-roll would let into the clip), and the action
  camera's per-evaluation flood budget starts from the same empty room cache in every render.
- **Action shots** over a `.dem` cannot be time-pure (`LegacyEntitySampler` answers "now" only); the capture uses
  `LiveActionShots` (the interactive action camera stepped at the playhead, cinematic §15). Under the fixed step
  it is a function of the frames from the seek on (reset at the seek, see Camera), so two renders of one job agree
  (`CampathEditorUxTests.Live_Action_Shots_Repeat_Frame_For_Frame_From_A_Seek`: two runs, a used-then-reset
  fallback, and extra same-instant lookups all give the same poses); a different clip start (or
  a preview sought into a shot) can cut differently. Making the legacy sampler time-addressable within a rebuild
  window was not done: the DarkPlaces session holds one state, and a second session per lookup would double the
  memory of a render child.
- **What is not promised bit-identical for a `.dem`** (beyond §11.7's list): the legacy presentation's own clocks
  (sky scroll, model lerp, its light styles) and the QuakeC VM's float paths have not been audited the way the
  native ones were; the `.dem` capture inherits `PresentationDeterminism` (process-wide) and the shared
  `EffectSystem`/particle streams, but no harness compares two legacy renders. `LegacyCaptureTimelineTests` shows
  that the recording's state (entities, stats, program memory) at each clip frame does not depend on the frames
  before the seek or on the frame length; the picture needs `--capture-hashes` on a real engine.
- **Staging** a `.dem` from the game's file system for the runner (`CaptureDemoStaging`) runs on a worker thread
  (the Demos tab says "Preparing …" meanwhile), hashes while it copies (one pass, no second copy in memory), refuses
  recordings over 1 GiB, and is remembered for the process (`CaptureDemoStagingCache`), so reopening the dialog
  does not read the recording again.
- **With the hardening (§11.7)** (merge of T65 hardening and T75, 2026-12-17): a `.dem` render child rehearses like
  every other (`CaptureRenderJob.Rehearse` is always true; `LegacyCaptureRehearsalTests` drives the plan with the
  rehearsal over a bundled recording and finds the clip's first frame independent of the rehearsal and of the frames
  before it, because every seek restarts the recording). The rehearsal plays the clip through, so it can end in the
  next level of a recording that changes level inside the window; when it ends the recording is **positioned again**
  on the clip's start (`LegacyCaptureDrive.AfterStep`, merge review fix), so the clip's level loads there, the plan's
  warm-up waits for it to settle, and the real seek's restart keeps it (without this the seek loaded the clip's
  level inside the seek and the clip began on unbuilt models). The camera is set up at the first seek, the
  rehearsal's, and **started cold again at the clip's own seek** (`LegacyCaptureDrive.CameraStep`): the action
  cameras' rooms flooded during the rehearsal and the warm-up after it do not reach the clip. At its seek, after reseeding the visual streams, it restarts
  the watched particle nodes and sweeps the scene shaders onto the capture clock as the native replay's discontinuity
  does (`DeterministicParticles.ResetAtDiscontinuity`, `DeterministicShaders.SweepAtDiscontinuity`; the audit's
  `Every_Capture_Seek_Restarts_The_Particles_And_Sweeps_The_Shaders` holds both drives to it). The particle hook,
  the shader hook and the shader clock are installed by `VideoCaptureHook` in any render child, so they apply as is.
  **Preload**: `CaptureAssetScan` reads the native format only; a `.dem` gets DarkPlaces' own equivalent instead, the
  level's precache lists (every model and sound the server and client program named) loaded and pipeline-warmed
  before the level begins (`GodotLegacyPresentation.Precache.cs`), which the positioning puts on the clip's level and
  the plan's asset gate (`SceneSettled`) waits for. **Camera pins**: the Demos menu's Export passes the session's
  camera tunables for a `.dem` too; the legacy session reads `cl_actioncam_*` from its own store, seeded from the
  player's store that the pins set, so those reach the camera. The view tunables a native replay pins (`fov`,
  `chase_*`, `cl_bob*`, `v_kick*`, ...) are DarkPlaces cvars in the legacy session's own store, which the pins do not
  set: a `.dem` render frames the view with the saved legacy configuration, and `cl_camera_follow_grace` is not read
  by the legacy follow director. **Audit**: the drive (`LegacyGame.Capture.cs`, `LegacyCaptureTimeline`,
  `LegacyDemoTimeline`, `LegacyRestartWorldKeeper`) is scanned for unseeded randomness and wall-clock reads like the
  native visual code (the timeline's seek report times itself, annotated), and `LegacyCaptureView` joins the camera
  audit; the rest of `game/legacy` stays "not yet" with its reason.
- Tests: `LegacyCaptureTimelineTests`, `LegacyCaptureLevelTests` (positioning, the level keeper, the restart's
  target level, the capture camera's clean start), `LegacyCaptureViewTests`, `LegacyDemoCaptureLaunchTests`,
  `CaptureDemoStagingTests`, `LegacyCaptureRehearsalTests`.

