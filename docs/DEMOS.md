# Demos & Video Capture

Recording and replaying native `.xgd` demos, rewinding and scripting the replay timeline, bookmarks, and rendering
demo clips to video. Design: [`planning/specs/demo-replay-and-spectator.md`](../planning/specs/demo-replay-and-spectator.md)
and [`planning/specs/video-capture.md`](../planning/specs/video-capture.md). DarkPlaces `.dem` playback with the same
time controls: [Legacy Xonotic Mode](LEGACY-MODE.md). Private match servers and spectator relays:
[Dedicated Servers](DEDICATED-SERVER.md).

## Demos: record, replay, bookmarks

A server records an omniscient `.xgd` demo of every match by default (`sv_autodemo 1`) into `<user://>/demos/`;
`record <name>` / `stop` do it by hand and `playdemo <name>` boots a replay host on the demo's map
(planning/specs/demo-replay-and-spectator.md). Time control in a replay: `demo_pause`, `demo_seek <s|m:ss|±rel|pct%>`,
`demo_speed <factor>` (negative rewinds, 0 pauses), `demo_step [ticks]`, `demo_time`, `demo_at <t> <command>`.

Format v3 (T78) demos also carry the scoreboard, the match timer, every player's view angles (first-person follow),
recorded chat (public; team and spectator chat in server demos; never private messages), looping sounds that come
back after a seek, and timeline markers. A v2 demo still plays, without those; the console says so when it opens,
and says when the installed map differs from the one the demo was recorded on.

| Command | What it does |
|---|---|
| `demo_bookmark [label]` | While recording: mark this moment (a User marker in the demo). Debounced by `demo_bookmark_min_interval`; `sv_demo_bookmark 0` refuses requests from clients. Not available during playback yet (needs the `.xgb` sidecar). |
| `demo_markers [all]` | In a replay: list the bookmarks (`all` adds the automatic kill / flag / round markers). |
| `demo_bookmark_next [all]`, `demo_bookmark_prev [all]` | In a replay: jump to the next / previous mark, `demo_bookmark_pre` (10) seconds before it. |

---

## Video capture (T65): demo clips to AVI / mp4 / ogv

Spec: `planning/specs/video-capture.md`. A capture renders a **demo** (`.xgd`) to a movie with Godot's Movie
Maker: every frame is one fixed step of `1/fps`, the audio is mixed in lockstep with the pictures, and a slow
machine only takes longer, never drops frames. Live play is not captured: record it (`record`, `sv_autodemo`),
then capture the demo.

```bash
# one clip: 15 s of a demo, 60 fps, 1080p, following one player
"$GODOT" --path . --playdemo match --capture clips/frag.mp4 --capture-range 6:52-7:07 \
         --capture-fps 60 --capture-size 1920x1080 --capture-view follow:Pika
# a bookmark's window (demo_bookmark_pre / _post around it) — needs bookmarks in the demo, see below
"$GODOT" --path . --playdemo match --capture clips/frag.mp4 --capture-bookmark 3
# many clips in one run (the frag-movie workflow)
"$GODOT" --path . --headless --capture-batch clips/jobs.json
```

**How it runs (why there are several processes).** Godot only turns Movie Maker on at launch (`--write-movie`;
there is no runtime switch in 4.6), so the process you start is the **capture runner**: it boots no menu and no
match. For each clip it starts the game again as a **render child** (`--playdemo <demo> --write-movie
<clip>.capture-raw.avi --fixed-fps N [--resolution WxH] --capture-job <clip>.capture-job.json`), waits for it,
cuts the clip out of the raw movie, and transcodes it. One clip renders at a time, in its own window; the
runner itself may be `--headless` (recommended: it has nothing to show). Exit code: 0 every clip written,
1 some failed, 2 bad arguments. The render child replays the demo single-threaded (as every replay) with its
own fixed-step drive: it holds the demo paused while the map loads, renders `--capture-warmup` frames (default
90) for streaming and shaders, waits until nothing is streaming or warming any more and until 30 s of frames
have passed since the replay started (the **pinned seek frame**, see "Repeatable renders" below), seeks to
`--capture-preroll` seconds (default 1) before the clip, then plays at
exact frame steps (frame *n* shows demo time `start + n/fps`), and quits a few frames after the clip, which
finalizes the movie. The runner then keeps only the clip's frames: the loading screen, warm-up and pre-roll
are trimmed off by copying AVI chunks (no re-encode).

What a render child is given, and refuses:

- **Pinned cvars** (`--cvar`, after any of yours, so they win): `vid_fullscreen 0`, and `vid_width`/`vid_height`
  at `--capture-size` when one is given (the config's video settings would otherwise resize the window after
  Movie Maker started); `vid_vsync 0`, `cl_maxfps 0`, `cl_frame_governor 0` (a capture renders as fast as the
  machine allows); `showfps`, `cl_showfps`, `showposition`, `cl_showposition`, `cl_frameprofiler` 0 (wall-clock
  readouts would be burned into the movie and differ in every render; the debug build's default-on is off too).
- **Your `+commands`**: only `+set`/`+seta` of other cvars travel to it. `+connect`, `+map`, `+exec` and the rest
  are dropped: a child replays its demo and nothing else.
- **Its playhead**: `demo_seek`, `demo_speed`, `demo_pause`, `demo_step`, `demo_time`, the speed ladder,
  `demo_bookmark_next`/`_prev`, `playdemo` and `capture` are all refused in a render child (`demo_at` may still
  edit its list, but no trigger ever fires there), so a stray key in the capture window cannot move the clip or
  start another capture.
- **Its network**: the replay host and the window watching it talk in-process, not over UDP (set
  `VORTEX_CAPTURE_UDP=1` in the environment to go back to ENet if the in-process link misbehaves; renders are
  then not guaranteed identical).
- **Saving**: a runner (`--capture`, `--capture-batch`) and a render child (`--capture-job`) never write
  `config.cfg`.
- **Time limits** (failure only; they never change a frame): 300 s for the replay to become ready, 60 s without
  a frame step once it is, and a runner backstop per clip (those two plus 2 s per frame the clip can render)
  that stops a child whose own checks could not fire. A failed clip does not stop the batch.

| Flag | Meaning |
|---|---|
| `--capture <out>` (alias `--capture-video`) | Output file. The extension picks the format: `.avi` (always works), `.mp4`, `.ogv` (need ffmpeg; without it the AVI is kept and the log says so). No extension: `capturevideo_format`. Needs `--playdemo <demo>`. |
| `--capture-range <a>-<b>` | Demo seconds or `m:ss` (`412.5-427.5`, `6:52-7:07`, also `a,b`). Clamped to the demo. Default: the whole demo. |
| `--capture-bookmark <id\|#n\|label>` | A bookmark's window `[mark − demo_bookmark_pre, mark + demo_bookmark_post]` (spec §17.4). An unknown bookmark is an error, never a whole-demo capture. |
| `--capture-fps <n>` | 1–240 (default `capturevideo_fps`, 60). |
| `--capture-size <W>x<H>` | Window/movie size; `0` = the default window size. mp4/ogv are padded to even sizes. |
| `--capture-format avi\|mp4\|ogv` | When the output has no extension (must not contradict it). |
| `--capture-view <view>` | Fixed for the whole clip: `auto` (default: follow the recorded player with the lowest id, else free-fly), `follow:<id\|name>` (an id or name in the demo's roster; anything else fails and lists the roster), `freefly[:x y z pitch yaw]`, `director:<name>` (any `camera_director list` entry). |
| `--capture-script <path.xgcs>` | A camera-path script as the view (T75). **Reserved:** the flag is validated and wired, but this build has no script player yet, so such a clip fails with a message saying so. |
| `--capture-quality <0..1>` | mp4 CRF (1 → 12, 0.75 → 18, 0 → 36) / ogv quality. The AVI's own MJPEG quality is the project's Movie Maker setting (`editor/movie_writer/*` in `project.godot`; not set per clip). |
| `--capture-ffmpeg <path>` | ffmpeg to use (default `capturevideo_ffmpeg`, `ffmpeg` on PATH). |
| `--capture-keep-avi` | Keep the trimmed AVI after a transcode. |
| `--capture-hashes` | Also write `<out>.frames.txt`: a SHA-256 per frame (picture and sound). Two captures of the same clip should produce identical files; `diff` them to check. |
| `--capture-warmup <frames>`, `--capture-preroll <seconds>` | See above. |
| `--capture-rehearse` | Play each clip once, uncaptured, before rendering it, so every model, sound, texture and shader the clip shows is loaded and compiled before its first frame (see "Repeatable renders"). About doubles the render time. Cvar `capturevideo_rehearse`, job-file key `rehearse`. |
| `--capture-batch <jobs.json>` | Many clips; the flags above become the batch's base settings. |

Beside the output, while a clip renders: `<name>.capture-raw.avi` (the whole movie), `<name>.capture-job.json`
and `<name>.capture-result.json`. They are removed on success and kept on failure for inspection. A
`--capture-batch` run also appends its log to `<jobs.json>.log`.

**Job file** (`--capture-batch`). Unknown keys are errors (a typo must not capture the whole demo), and one bad
job refuses the whole file. Relative `out` and `script` paths are relative to the job file; a demo name follows
the `--playdemo` rule (a bare name is `<user>/demos/<name>.xgd`). Precedence: cvars < flags < `defaults` < the job.

```json
{
  "version": 1,
  "demo": "match.xgd",
  "defaults": { "fps": 60, "size": "1920x1080", "format": "mp4", "view": "auto" },
  "jobs": [
    { "out": "frag1.mp4", "range": "6:52-7:07" },
    { "out": "frag2.mp4", "bookmark": "3", "view": "follow:Pika", "pre": 4 },
    { "out": "whole.avi", "demo": "other.xgd" }
  ]
}
```

Settings keys: `fps`, `size`, `format`, `view`, `script`, `quality`, `ffmpeg`, `keepAvi`, `hashes`,
`warmupFrames`, `preroll`, `pre`, `post`. Job keys: `out` (required), `demo`, `range` (`"a-b"` or `[a, b]`),
`bookmark`.

**From a running replay (console, cfg, aliases).** `capture` queues clips of the demo being watched, and
`capture run` writes them to `<user>/capture/jobs-<time>.json` and starts a headless runner on it (log beside
it; `capture status` shows the last line). The game keeps running; note that the render child is a second game
client beside it while it renders.

```
capture clip frag1 6:52-7:07                  // a span (seconds or m:ss)
capture here frag2 8 3 view=follow:2          // 8 s before the playhead to 3 s after (default demo_bookmark_pre/post)
capture bookmark frag3 3
capture demo whole format=avi
capture list | remove <n> | clear | run | status
// options on any add: fps=N size=WxH format=avi|mp4|ogv view=<view> script=<path.xgcs> quality=Q hashes keepavi
alias clipit "capture here clip 10 4; capture run"
```

Cvars (saved): `capturevideo_fps` (60), `capturevideo_width`/`_height` (0 = window), `capturevideo_format`
(mp4), `capturevideo_view` (auto), `capturevideo_ffmpeg` (ffmpeg), `capturevideo_quality` (0.75),
`capturevideo_dir` (`videos`, under the user data folder; relative console outputs go there),
`capturevideo_rehearse` (0; 1 = play each clip once uncaptured first),
`demo_bookmark_pre` (10) / `demo_bookmark_post` (5; both registered by the bookmark work, T78, and read with
those defaults until then). The command-line runner has no cvar store: it reads these
from the saved `config.cfg` and from `--cvar` pins.

**Bookmarks.** `--capture-bookmark` and `capture bookmark` resolve against the demo's bookmarks: the `demo_bookmark`
marks in its format-v3 marker trailer (`DemoTrailerCaptureMarkers`; user marks only, so `#1` is the first thing
someone marked, not the first kill). The ids are the ones `demo_markers` lists and `demo_bookmark` printed. A v2 or
crash-truncated demo has no trailer, so a bookmark request on one fails with "this demo has no bookmarks". The
`.xgb` sidecar (T63, marks taken during playback) does not exist yet.

**Not verified on a real engine yet** (written on a machine where no game client may run). Before relying on
it, check by hand: a clip's first and last frames against `--capture-range` (the trim calibrates from the quit
frame; the runner logs a note if the engine's frame numbering is offset); audio present and in sync (the child
runs with `VORTEX_AUDIO_NOIDLEMUTE=1` so an unfocused window still records sound); `--capture-size` honored;
two `--capture-hashes` runs of the same clip identical (see "Repeatable renders" below); ffmpeg's mp4/ogv play in
a browser / VLC.

### Repeatable renders (bit-identical frames)

The goal: rendering the same clip twice gives the same movie, frame for frame, on the same machine and build.
What the capture does for it (spec `video-capture.md` §11.7):

- **Seeded randomness.** Gibs, casings, decals, particle bursts, beam jitter, sound variants and the other visual
  random draws come from seeded per-system streams. A capture seeds them from the demo and the clip (window, fps,
  view) at its seek, so the same clip draws the same numbers, and two different clips of one demo do not repeat
  each other. GPU particle systems get fixed seeds from the same streams.
- **Seeks show the same effects in an ordinary replay too.** Every seek, backward step or rewind reseeds the
  streams from the demo and the instant landed on, so seeking to the same moment twice spawns the same gibs and
  sparks. `demo_visual_seed 0` turns that off (a capture always seeds).
- **One clock.** Light styles, HUD fades, damage numbers, announcer queues and similar visual timers read a capture
  clock (frames since the seek) instead of the wall clock while capturing. So do animated surfaces: scrolling and
  rotating textures, animated (flipbook) textures, waving and bulging surfaces, water and warp-zone ripples, which
  normally run on the engine's own clock (the frames since the game started, which differ between two renders).
- **What a seek resets.** Besides the effects themselves, a seek drops the choices that were drawn once and kept
  (a frozen player's ice look, the intermission music pick, control-point icon wobble) and restarts the particle
  clock and the particle count carry-over, so what was on screen before the capture's seek leaves no trace.
- **No asset lands at a machine-dependent moment.** The seek waits until the streaming and warm-up queues are empty
  (at most 120 s, then it seeks anyway and logs a warning), and an asset first needed mid-clip loads on the frame
  that asks for it (no time budgets during a capture). Shader pipelines are the exception: the GPU driver compiles
  them in the background, and Godot draws with a generic shader until it is done. For a clip that shows something
  the warm-up did not (a player model, an effect or a map area seen for the first time), use `--capture-rehearse`:
  the clip is played once first, so everything it needs is loaded and compiled before its first frame. A rehearsed
  render seeks on a later fixed frame, so it repeats other rehearsed renders of the clip, not unrehearsed ones.
- **Pinned seek frame.** The replay world's clock runs from the moment the replay starts, and things such as item
  spin follow it. The capture therefore seeks on a fixed frame, 30 s of frames after the start, so that clock reads
  the same at the clip in every render. A replay that needs longer than that to load and warm up still renders
  correctly, but the log says "took longer than 30s"; such a render may differ from another one in world-clock
  visuals.
- **In-process link** between the replay host and its viewer (above), and no wall-clock limit on how many server
  ticks a frame may run.

What is still not promised: identical movies across different GPUs, drivers, operating systems or builds (the GPU
computes particles and shading in its own floating point); mods (`cl_allow_mods 1`; a mod's CPU budget is measured
in wall time); without `--capture-rehearse`, anything whose shader the driver first compiles during the clip; and
the sources the spec lists as unverified until someone compares two real renders with `--capture-hashes`.

A render child that stops responding is stopped by the runner within about three minutes (it prints a heartbeat
line every 20 s; the runner stops a child that prints nothing for 180 s), so a hung render does not hold its
memory for hours.

---
