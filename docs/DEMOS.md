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
90) for streaming and shaders, seeks to `--capture-preroll` seconds (default 1) before the clip, then plays at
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
- **Its playhead**: `demo_seek`, `demo_speed`, `demo_pause`, `demo_step`, the speed ladder, `demo_at` triggers,
  `playdemo` and `capture` are all refused in a render child, so a stray key in the capture window cannot move
  the clip or start another capture.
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
| `--capture-script <path.xgcs>` | A camera-path script as the view (T75; see [Camera paths](#camera-paths-t75-scripted-cameras-over-a-demo) below). With no `--capture-range` or `--capture-bookmark`, the clip is the script's own span (first shot start to last shot end), not the whole demo. The script is evaluated over a private reader of the demo file at each frame's demo time, so two renders are identical. A script that does not load is an error, with the reasons in the log; a script made for another demo (name, build parity, length) renders with a warning. |
| `--capture-quality <0..1>` | mp4 CRF (1 → 12, 0.75 → 18, 0 → 36) / ogv quality. The AVI's own MJPEG quality is the project's Movie Maker setting (`editor/movie_writer/*` in `project.godot`; not set per clip). |
| `--capture-ffmpeg <path>` | ffmpeg to use (default `capturevideo_ffmpeg`, `ffmpeg` on PATH). |
| `--capture-keep-avi` | Keep the trimmed AVI after a transcode. |
| `--capture-hashes` | Also write `<out>.frames.txt`: a SHA-256 per frame (picture and sound). Two captures of the same clip should produce identical files; `diff` them to check. |
| `--capture-warmup <frames>`, `--capture-preroll <seconds>` | See above. |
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
two `--capture-hashes` runs of the same clip identical (see the spec's determinism notes for what can still
differ); ffmpeg's mp4/ogv play in a browser / VLC.

---

---

## Camera paths (T75): scripted cameras over a demo

Spec: `planning/specs/cinematic-playback-scripts.md`. A camera-path script (`.xgcs`, JSON) is a list of **shots**
over demo time, each with its own camera:

| Source | Camera |
|---|---|
| `cinematic` | Keyframes: position on a time-aware Catmull-Rom spline, orientation slerped, per-key ease (`linear`, `in` = slow start, `out` = slow end, `inout`). A key may **look at** a player (it aims at their eye, wherever they are). A key without a fov keeps the last one set. |
| `static` | One fixed pose (look-at honoured). |
| `follow` | A player: `firstperson` (their eye and their recorded view angles on a v3 demo, body yaw on a v2 one) or `chase` (behind and above, smoothed over `chaseSmoothing` seconds, pulled in by walls). |
| `director` | A time-pure camera director by name (default `action`, the T79 action camera, once it ships). |

Each shot **cuts** in, or **blends** in over `blendSeconds` from the previous shot. Where a shot cannot be shown
(its player is not in the demo at that time, an unknown source), the previous shot is held; gaps between shots and
the time after the script hold the shot before. Script ids are the demo's recorded player ids (`campath_info`
names them).

**Editing in a replay (console, cfg, aliases).** Everything is a console command, so it binds, aliases and runs
from `demo_at` macros. Times are seconds, `m:ss`, `±rel` or `now`. A key is `n` (in the shot at the playhead, or
the one `campath_shot select` picked) or `shot.n`.

```
campath_new intro                       // a new script bound to the playing demo (file, build parity, length)
campath_key add                         // key the camera's current pose at the time on screen
campath_key add 1:02.5 0 0 128 10 90    // or explicit: t x y z pitch yaw [roll] [fov]
campath_key insert 2                    // a key half way between key 2 and the next, on the curve
campath_key set 2 here | pos x y z | ang p y [r] | fov 90 | ease inout | lookat Pika | lookat none | time 64
campath_key move 2 1:05                 // campath_key delete 2
campath_shot add follow Pika firstperson from 1:10 to 1:18
campath_shot add static from now to +4  // the camera's current pose, held
campath_shot add director action        // from the playhead
campath_shot blend 0.5 3                // shot 3 crossfades in over 0.5 s; campath_shot cut 3
campath_shot range 3 1:10 1:20          // campath_shot set 3 view chase | distance 200 | smoothing 0.5
campath_play start                      // preview from the script's start (campath_play 1:00 from a time)
campath_stop                            // back to the camera you had before campath_play
campath_goto 2.1                        // pause, seek to shot 2's key 1, put the camera there to adjust it
campath_record 30                       // record your flying at 30 Hz of demo time while the demo plays…
campath_record stop                     // …and bake it into keys (±4 units, ±1.5 degrees; `stop 2 0.5` for tighter)
campath_save                            // <user>/demos/scripts/intro.xgcs; campath_load intro; campath_list
campath_info [shot]                     // the shots, or one shot's keys
```

`campath_save` always writes a `.xgcs` file and refuses `..` in a relative name. A recording cannot run campath
commands itself (in `.dem` playback they are refused from stuffed text). Load warnings name a demo, build or length
mismatch; the script still loads (a renamed demo is the same demo).

Preview and capture see the same frames: the preview evaluates the script at the demo time of the picture on
screen, over the same private reader of the demo file that a `--capture-script` render uses. Pausing holds the
camera still.

### Undo, selection and the unsaved-changes guard

```
campath_undo / campath_redo             // every campath edit (keys, shots, a recording bake, new, load) undoes
campath_select 0.2 | next | prev | none // select a key; then 'sel' names it: campath_key delete sel
campath_key move sel +0.5 fit           // retime; 'fit' keeps it between the neighbouring shots and re-spans
                                        //   a keyed shot that started/ended on that key (what a timeline drag runs)
campath_shot toggle 2                   // shot 2: cut <-> blend (0.5 s, or the blend time it had)
campath_play toggle                     // preview, or stop the preview
```

`campath_new` or `campath_load` over unsaved edits refuses once and says so; run the same line again to discard
them (and `campath_undo` still brings them back). A replay (native or `.dem`) that ends with unsaved edits writes
them to `<user>/demos/scripts/autosave/<name>.xgcs` and says where. An earlier autosave is never overwritten: the
next one for the same name is `<name>-2.xgcs`, then `-3`, and so on. Delete old autosaves yourself. Leaving a
replay while a preview runs puts `cl_camera_director` back to what it was before the preview.

### The editor (`campath_edit`)

`campath_edit` (again, or `campath_edit 0`, to close) opens the camera-path editor in a native replay: a panel on
the right, a keyframe strip over the replay bar's timeline, and the path drawn in the world (the spline in orange,
a cross and a view ray per key, the selected key in yellow, drawn through walls). Nothing of it appears in a video
capture.

- **Timeline strip.** A tick per key, a line per shot start (blue with a bar for a blend). Click a key to select
  it, drag it to retime it (one `campath_key move … fit` on release, so one undo step), double-click it to go to it.
- **Panel.** The script name (`*` = unsaved), + Key / Set here / Delete, previous and next key, Go to, Undo / Redo
  (with what the next undo would undo), Preview / Stop, Save, + Static, and the shot list: each row goes to its
  shot, switches it between Cut and Blend, or deletes it. Every button runs a console line (hover it to see which).
- **Flying and pointing.** The editor opens with the cursor free for the panel. **C** (`campath_edit cursor`)
  swaps to flying the camera with the mouse and back; the editor's keys work in both.

The editor has its own key layer, active only while it is open and checked before the replay layer:

| Key | Command | | Key | Command |
|---|---|---|---|---|
| K | `campath_key add` | | Z | `campath_undo` |
| H | `campath_key set sel here` | | X | `campath_redo` |
| Del | `campath_key delete sel` | | O | `campath_play toggle` |
| G | `campath_goto sel` | | V | `campath_shot toggle` |
| N / B | `campath_select next` / `prev` | | F5 | `campath_save` |
| C | `campath_edit cursor` | | | |

`campath_bind <key> <command…>` changes it (`campath_bind` alone lists it), `campath_unbind <key>|all|defaults`.
Movement keys are left alone on purpose: flying the camera is how keys are set.

### From the Demos menu

Highlight a native (`.xgd`) demo in the menu's Demos tab and the scripts bound to it are listed below it (those in
`demos/scripts/` whose binding names that demo file, autosaves included). A script made over a different recording
with the same file name (its build or length does not match the demo) is listed last and marked
`(other recording?)`; select it to see why. **Play with script** replays the demo and previews the script. **Export video** queues `capture demo <demo>-<script> script=<file>` with your
`capturevideo_*` settings and starts the capture runner (the video covers the script's span; output in
`capturevideo_dir`). Rendering starts a second game client in the background. `.dem` demos have no script list.

Not in this build: an "Add cut" picker in the panel (use `campath_shot add follow <who>` or a bind), a
numeric keyframe table in the menu, and scripts for `.dem` demos from the menu.
