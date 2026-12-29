# Demos & Video Capture

Recording and replaying native `.xgd` demos, rewinding and scripting the replay timeline, bookmarks, and rendering
demo clips to video. Design: [`planning/specs/demo-replay-and-spectator.md`](../planning/specs/demo-replay-and-spectator.md)
and [`planning/specs/video-capture.md`](../planning/specs/video-capture.md). DarkPlaces `.dem` playback with the same
time controls: [Legacy Xonotic Mode](LEGACY-MODE.md). Private match servers and spectator relays:
[Dedicated Servers](DEDICATED-SERVER.md).

## Demos: record, replay, bookmarks

**Watching a replay:** you are always a spectator. Space pauses, `+` / `-` change the speed, R rewinds, PgUp / PgDn skip
5 seconds. Left / right click switch player. 1 switches between the player's own view (first person, the default) and a
camera you turn around them with the mouse. F goes to free flight (WASD, E / Q for up / down) and back. Hold Tab for a
mouse cursor: click a player on the scoreboard to follow them, or use the seek bar.

A server records an omniscient `.xgd` demo of every match by default (`sv_autodemo 1`) into `<user://>/demos/`.
The recording includes the intermission and map vote. Repeating a map creates a separate file rather than
overwriting the previous match. `record <name>` / `stop` do it by hand and `playdemo <name>` boots a replay
host on the demo's map and gametype. If the recording cannot be opened or its starting snapshot is unreadable,
the current match stays running. A disk error stops the affected recording, not the match or relay stream.

Time control in a replay: `demo_pause`, `demo_seek <s|m:ss|±rel|pct%>`,
`demo_speed <factor>` (negative rewinds, 0 pauses), `demo_step [ticks]`, `demo_time`, `demo_at <t> <command>`.
`demo_step` moves between recorded snapshots, even when the server skipped a tick. On a seek, the kill feed
is restored through its fade-out by default. `demo_seek_rebuild_window` sets the history in seconds
(`-1` automatic, `0` disables rebuilding). Pausing also pauses message expiry.

Format v3 (T78) demos also carry the scoreboard, the match timer, every player's view angles (first-person follow),
recorded chat (public; team and spectator chat in server demos; never private messages), looping sounds that come
back after a seek, and timeline markers. A v2 demo still plays, without those; the console says so when it opens,
and says when the installed map differs from the one the demo was recorded on.

Demos recorded since 2026-12-17 also carry what a live spectator sees on the HUD: the gametype status panel (CTF
flags, Clan Arena / Freeze Tag alive counts, Key Hunt keys, Domination points per second, Keepaway / Team
Keepaway / Nexball carriers, Last Man Standing leaders, Survival roles), item respawn timers (when the `itemstime`
mutator is on), objective waypoints (which is how Onslaught control points and Assault objectives show), the
intermission map vote, the damage effects that stick to players' models, and **each player's HUD**: when you
follow a player (a click, or `camera_follow`), the health, armor, ammo, weapons and pressed-keys panels show theirs, as
when spectating them live. All of it follows the playhead, including after a seek; seeking to before something
was recorded takes its panel down. It is recorded as a spectator sees it: no team's private waypoints, no
Survival hunter list before the round ends, nobody's own ballot. Older v3 demos and v2 demos play as before,
without these panels. Not recorded yet: weapon accuracy and view punch of the followed player. A build older than
2026-12-17 plays a new demo without these panels.

Demos recorded since 2026-12-19 add the followed player's Race / CTS lap timer, checkpoint splits and records, the
Assault attacker / defender icon, and Onslaught's generator destruction sequence. Live spectators get the first two
as well now. A replay has its own pause (`demo_pause`): it keeps running behind the menu, the console or an
unfocused window.

| Command | What it does |
|---|---|
| `demo_bookmark [label]` | While recording: mark this moment (a User marker in the demo). Debounced by `demo_bookmark_min_interval`; `sv_demo_bookmark 0` refuses requests from clients. Not available during playback yet (needs the `.xgb` sidecar). |
| `demo_markers [all]` | In a replay: list the bookmarks (`all` adds the automatic kill / flag / round markers). |
| `demo_bookmark_next [all]`, `demo_bookmark_prev [all]` | In a replay: jump to the next / previous mark, `demo_bookmark_pre` (10) seconds before it. |

### Match events on the seek bar

Demos recorded since 2026-12-21 carry the match's **events**, with who did them: frags and deaths, flag-carrier kills
(and key, ball carrier kills), flag / key / ball taken, dropped, returned and captured, mega health, mega armor,
strength, shield, superweapon and buff pickups, Domination and Onslaught points captured, Onslaught points and
generators and Assault objectives destroyed, Freeze Tag revives, Last Man Standing eliminations, Race / CTS finishes
and records, Nexball fouls, round ends, the match start, and players (bots included) joining, switching teams and
leaving. The replay bar shows them as **icons above the seek bar**, each straight above its moment with a line down
to it. Crowded moments stack up to three rows; beyond that, neighbours merge into one icon with a count, and a
bracket on the bar spans the moments it stands for. Joins and leaves use the team's player icon with a green + or
a red −.

- **Hold Tab** to free the cursor, then **hover** an icon: `0:42  Lion fragged Toxic (Vortex)` (a merged icon lists
  all of its events). **Click** one to jump to 3 seconds before it. Clicking another player's own event (shown with
  the toggle below) also follows them, so you see it happen; a flag, objective or round event leaves the camera alone.
- **Whose events.** Following a player shows only *their* events: their frags and deaths (deaths in red), their
  pickups, their join or leave, and the flag / key / ball and point events they took part in (in the colour of the
  team the flag or point belongs to). A carrier kill belongs to the killer and replaces that kill's frag icon. In
  free flight, everyone's events show.
- **Global events of others** — flags taken, dropped, returned and captured by other players, points, round ends,
  the match start — are off while you follow someone. Turn them on with "Also flag, objective and round events of
  others" in the filter list (`cl_replay_events_global 1`, or `demo_events global`).
- **Other players' actions** — opponents' megas and powerups (in orange) and other players joining or leaving — are
  off while you follow someone. Turn them on with the filter list's "Also other players' pickups, joins, leaves"
  (`cl_replay_events_others 1`, or `demo_events others`). Mostly useful in duels; in a team game an opponent is
  anyone on another team, and a teammate's pickups never show.
- **Filter.** The ☰ button at the right of the bar lists the kinds this replay has (untick to hide) and the
  players: tick players to show only theirs, followed or not, in free flight too. The default ("followed player, or
  everyone in free flight") clears the player choice. Hidden kinds are kept in `cl_replay_events_hide`;
  `cl_replay_events 0` hides the icons (the old pale ticks come back).
- **Console:** `demo_events` lists what the strip shows (`demo_events list all` lists every event),
  `demo_events kinds`, `demo_events show|hide <kind>`, `demo_events player <id|name>`, `demo_events everyone` and
  `demo_events others [on|off]` and `demo_events global [on|off]`.

Relay viewers get the same strip: the relay sends each viewer the events the delay has reached, once each, and a
viewer who joins late gets the earlier ones first. Older demos have no events and keep the pale ticks.

### Watching through a relay: the control bar (T80)

A spectator connected to a relay (see [Dedicated Servers](DEDICATED-SERVER.md#running-a-relay)) gets the same
control bar along the bottom of the screen as a local replay. It drives the viewer's **own** rewind on the relay,
never anyone else's picture:

- **The scrub bar spans what the relay still holds**: from the oldest buffered instant (`sv_relay_dvr_seconds`
  behind the live picture, at most) to the live picture. Dragging past either end stops there; dragging to the
  right end (or anywhere within a quarter second of live) goes back to live.
- **LIVE** (the button at the right) runs `demo_live`. It is lit red while you follow the live picture and dimmed
  while you are behind it.
  Pausing during a shared hold keeps your own picture paused when the relay resumes.
- **The time readout** shows `LIVE (30 s delay)` while you follow it, else where you are and how far behind live,
  for example `9:12 (-1:36)`.
- **Marker ticks** over the scrub bar: tall gold ticks are bookmarks, short pale ones are kills, flag events and
  round edges. Only moments the delay has already shown appear.
- The buttons, the replay keys (Space or P, + and - or [ ], comma/period, R, PgUp/PgDn, Home) and the console commands are the same
  `demo_*` commands, sent to the relay; the relay refuses what it must (the DVR is full, the delay has not
  elapsed) and the console says why. A bookmark jump or `demo_seek` the relay cannot do now names the span it
  holds and where you are, for example `cannot move to 0:30.0; the relay holds 1:00.0 to 11:00.0 (you are at
  10:00.0, 1:00.0 behind live)`; a bookmark older than the relay's buffer is skipped.

The bar needs a relay and a client from this build or later: the client asks for it when it connects, and the relay
says in its accept that it will send it. Against an older relay, or as an older client, there is no bar and the
console commands work as before. `demo_bind` cannot edit the replay keys on a relay viewer (it is a replay host
command); the shipped keys apply.

### Camera directors and the action camera (T79)

A replay's camera is a **camera director**: `freefly` (WASD + mouse), `follow` (left / right click cycles the recorded players, F goes to free flight and back)
or `action`. `camera_director [name|list|none]` picks one (it sets `cl_camera_director`; empty = free fly, or
follow once a click picked someone) and `camera_follow [next|prev|<id>|none|free]` picks who `follow` and `action` watch.
`camera_follow view` (the 1 key) switches `follow` between first person and the orbit; `cl_camera_follow_firstperson` keeps the
choice. A dead player is always shown from outside.

**`camera_director action`** is a third-person camera that sets up in the followed player's room, keeps the
player and what they are looking at in frame, turns smoothly to track them, and cuts to a new spot when they
move into another room. With nobody followed in a replay it watches the lowest-id player. It works everywhere:
native replays, legacy `.dem` playback ([Legacy Xonotic Mode](LEGACY-MODE.md)), a relay, and live spectating
on a normal server. Set `cl_camera_director action` and follow someone. The server picks eligible players.
`camera_follow next` or `+attack` selects the next player, `camera_follow prev` selects the previous player,
and `camera_follow none` or `+attack2` returns to free flight. With the default binds, scroll up or down to cycle
while following. In free flight the wheel changes speed. Selecting a player by number requires a replay.
The director never replaces a playing client's own view.
Legacy *live* connections to stock Xonotic servers do not have it yet (only legacy `.dem` playback does).

How it chooses (spec: `planning/specs/demo-replay-and-spectator.md` §8 "Action camera"):

- A **room** is a PVS cluster of the map. Maps without PVS (`.vmap`, unvised BSPs) are cut into rooms by traces:
  space joined by openings wider than about 115 units is one room, so a normal door separates two rooms and a
  wide archway does not. Big open areas are cut into fixed 1024-unit blocks instead.
- Walking across a line the map compiler drew through one open hall (two clusters), or across a block line in
  the open, is **not** a room change: when the camera still sees the player through wide-open space the shot
  just carries on.
- The camera is a **fixed spot** for each shot, picked among points around the player (several bearings,
  distances and heights) and points just under the ceiling near the walls, and scored on: in the player's room,
  player and aim point both in view, distance, height, room around the camera, and staying on the same side as
  the last shot. Every spot is reached by sweeping the camera's box from the player, so it is never inside a wall.
- It **cuts** when the player has been in another room for `cl_actioncam_room_dwell` and the shot is older than
  `cl_actioncam_min_shot`, when it has lost sight of the player for `cl_actioncam_occlusion`, when the player
  teleports, or when a clearly better spot exists after `cl_actioncam_max_shot`. A doorway the player hovers in
  does not make it flicker. A seek starts a fresh shot. Playing **backward** (`demo_speed` below 0) holds the
  shot across room changes; it moves only when it loses sight of the player or they jump.
- It stays on the player's side of a **warpzone**: it never films through one, and a player looking into one
  is framed as if looking a short way ahead.
- What the player looks at is their recorded view (format v3 demos, the live spectatee, the recording player of
  a legacy demo); otherwise their body's facing.

| Cvar | Default | Meaning |
|---|---|---|
| `cl_actioncam_distance` | `256` | Preferred distance from the player's eye. |
| `cl_actioncam_min_distance`, `cl_actioncam_max_distance` | `96`, `768` | Never closer; re-frame when farther. |
| `cl_actioncam_height` | `64` | Preferred height above the eye. |
| `cl_actioncam_min_shot` | `1.5` | Shortest shot (s) before a room change may cut (losing sight cuts sooner). |
| `cl_actioncam_room_dwell` | `0.4` | Seconds in a new room before the camera follows. |
| `cl_actioncam_occlusion` | `0.3` | Seconds the player may be hidden before the camera moves. |
| `cl_actioncam_max_shot` | `12` | Re-score the shot after this long (kept if still good); `0` = never. |
| `cl_actioncam_look_rate` | `5` | How tightly the view tracks (critically damped, 1/s). |
| `cl_actioncam_aim_bias` | `0.35` | `0` = aim at the player, `1` = at what they look at. |
| `cl_actioncam_fov` | `0` | Its own fov; `0` = yours. |

In a capture, `--capture-view director:action` films with it (the lowest-id player unless the job follows
someone). Camera paths (T75) can use it as an `action` shot: that form is a pure function of demo time, so it
renders the same picture whatever was played before. To be that, it re-plays the camera's decisions from a few
dozen seconds earlier; in one unbroken shot longer than 20 s it may cut once where the live camera would not.

---

## Video capture (T65): demo clips to AVI / mp4 / ogv

Spec: `planning/specs/video-capture.md`. A capture renders a **demo** (`.xgd`, or a DarkPlaces `.dem`: see
[Capturing a `.dem`](#capturing-a-dem-legacy-recordings) below) to a movie with Godot's Movie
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
match. For each clip it starts the game again as a **render child** with Movie Maker, the clip's size and
frame rate, the demo and the job file. It waits for the child to finish, checks the requested movie size,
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
| `--capture-view <view>` | Fixed for the whole clip: `auto` (default: follow the lowest player id on the first frame with a player body, else free-fly), `follow:<id\|name>` (a recorded player present in the clip), `firstperson:<id\|name>` (that player's own view; `.xgd` only), `freefly[:x y z pitch yaw]`, `director:<name>` (any `camera_director list` entry; `director:action` is the action camera). |
| `--capture-script <path.xgcs>` | A camera-path script as the view (T75; see [Camera paths](#camera-paths-t75-scripted-cameras-over-a-demo) below). With no `--capture-range` or `--capture-bookmark`, the clip is the script's own span (first shot start to last shot end), not the whole demo. The script is evaluated over a private reader of the demo file at each frame's demo time, so two renders are identical. A script that does not load is an error, with the reasons in the log; a script made for another demo (name, build parity, length) renders with a warning. |
| `--capture-quality <0..1>` | mp4 CRF (1 → 12, 0.75 → 18, 0 → 36) / ogv quality. The AVI's own MJPEG quality is the project's Movie Maker setting (`editor/movie_writer/*` in `project.godot`; not set per clip). |
| `--capture-ffmpeg <path>` | ffmpeg to use (default `capturevideo_ffmpeg`, `ffmpeg` on PATH). |
| `--capture-keep-avi` | Keep the trimmed AVI after a transcode. |
| `--capture-hashes` | Also write `<out>.frames.txt`: a SHA-256 per frame (picture and sound). Two captures of the same clip should produce identical files; `diff` them to check. |
| `--capture-warmup <frames>`, `--capture-preroll <seconds>` | See above. |
| `--capture-rehearse` | Accepted and ignored: every clip is now rehearsed (played once, uncaptured, before it is rendered; see "Repeatable renders"). The job-file key `rehearse` is likewise accepted and ignored, and the `capturevideo_rehearse` cvar is gone. |
| `--capture-batch <jobs.json>` | Many clips; the flags above become the batch's base settings. |

While a clip renders, temporary files beside the output have unique names for that run. On success they
are removed. If ffmpeg is missing, fails, or you pass `--capture-keep-avi`, the runner saves `frag.mp4`'s
trimmed AVI as `frag.avi`, `frag_2.avi`, etc., skipping existing files and other jobs' outputs. The log gives
the actual path. If transcoding fails, requested hashes stay beside the saved AVI; an existing hash file
also reserves that name. A `--capture-batch` run appends its log to `<jobs.json>.log`.

**Job file** (`--capture-batch`). Unknown keys are errors (a typo must not capture the whole demo), and one bad
job refuses the whole file. Each job needs a distinct output path after extensions are added. An extension
overrides the batch's default format, but must agree with a `format` on that job.
Relative `out` and `script` paths are relative to the job file; a demo name follows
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
  That includes shaders that come with a scene or a model file rather than from the game's code, as long as the
  material is on its node when the node appears, is set in the same frame, or is set before the capture's seek; a
  material a scene script swaps in on a later frame during the clip itself keeps the engine clock until the next
  seek.
- **Particles.** Every particle system gets a fixed seed, steps on a fixed pattern of captured frames (once per
  frame, or every other frame for a 30 fps system in a 60 fps capture: a system whose own rate divides the capture
  rate keeps it), and pre-warms (`preprocess`) for a fixed number of steps. A particle effect that is part of a scene restarts with a new seed at
  the capture's seek and whenever the scene restarts it, so it looks the same at a given clip frame in every
  render.
- **The camera you previewed.** The capture runs in a fresh game process that reads only your saved settings, so
  the session that starts it passes its current camera and view settings along (the action camera's
  `cl_actioncam_*`, the follow camera's re-acquire grace, `fov`, first or third person (`chase_active`) and the chase
  offsets, spectator angle smoothing, view bob, roll and kick, zoom, and the weapon model's settings): a capture
  frames the clip the way the preview did, saved or not.
- **What a seek resets.** Besides the effects themselves, a seek drops the choices that were drawn once and kept
  (a frozen player's ice look, the intermission music pick, control-point icon wobble) and restarts the particle
  clock and the particle count carry-over, so what was on screen before the capture's seek leaves no trace.
- **No asset lands at a machine-dependent moment.** Before anything else the capture reads the clip's span of the
  demo and loads every model and sound it shows, rendering the models offscreen once so their shaders compile.
  Then it **rehearses**: it plays the pre-roll and the clip once, uncaptured, so whatever the list missed (an effect's
  shader, a map area seen for the first time) is loaded and compiled too. The seek waits until the streaming and
  warm-up queues are empty (at most 120 s, then it seeks anyway and logs a warning), and an asset first needed
  mid-clip loads on the frame that asks for it (no time budgets during a capture). Every render rehearses, which
  about doubles the render time; it is not optional any more, because a rehearsed render seeks on a later fixed
  frame and so only repeats other rehearsed renders.
- **Pinned seek frame.** The replay world's clock runs from the moment the replay starts, and things such as item
  spin follow it. The capture therefore seeks on a fixed frame, 30 s of frames after the start, so that clock reads
  the same at the clip in every render. A replay that needs longer than that to load and warm up still renders
  correctly, but the log says "took longer than 30s"; such a render may differ from another one in world-clock
  visuals.
- **In-process link** between the replay host and its viewer (above), and no wall-clock limit on how many server
  ticks a frame may run.
- **The camera reads only demo time.** Camera paths (`--capture-script`, including `action` and `director` shots)
  and the camera directors (`--capture-view director:action`, follow, free fly) draw no random numbers and read
  no clock but the replay's: a script's camera is a function of demo time, and the interactive action camera steps
  on a fixed 0.1 s grid of it. A source audit (`CaptureDeterminismAuditTests`) keeps it that way.

**What is and is not bit-identical**

| | Same machine, same build | Another GPU, driver, OS or build |
|---|---|---|
| Playhead, camera, world clock, effects spawned, sounds started, HUD | identical | identical (pure arithmetic on the CPU) |
| Particle bursts, trails, scene particles | identical | may differ (the GPU simulates them in its own floating point) |
| Animated surfaces, lighting, shading | identical | may differ (GPU rounding) |
| The sound mix | Movie Maker's lockstep mix; expected identical, not yet compared | may differ |
| A clip with client mods on (`cl_allow_mods 1`) | not promised (a mod's CPU budget is wall time) | not promised |
| Legacy `.dem` playback | not promised: the recording's state at each frame repeats; the legacy presentation's own clocks are not audited (see [Capturing a `.dem`](#capturing-a-dem-legacy-recordings)) | not promised |

Nothing here has been checked against two real renders yet: compare two runs with `--capture-hashes` before
relying on it (the spec keeps the list of what was only reasoned about).

### Capturing a `.dem` (legacy recordings)

A DarkPlaces recording renders through the same runner: name the `.dem` file where a demo goes
(`--playdemo path/to/duel.dem --capture duel.mp4`, a job's `"demo": "path/to/duel.dem"`, or the Demos menu's
**Export video…**). Give it as a path to the file: the bare-name rule (`<user>/demos/<name>.xgd`) is for native demos.
The `capture` console command is a native replay's and does not run in `.dem` playback. The render child then plays it in legacy compatibility mode, so it needs the Xonotic data:
the runner passes its own `--legacy-data <dir>` on to the child, otherwise the child uses the saved
`legacy_xonotic_data` cvar. Your `--legacy-menu`, `--legacy-connect`, `--legacy-map` and `--legacy-demo` do not
travel (the child plays its one recording).

What differs from a native demo:

- **Views.** `auto` is the recording's own first-person view (what the recorder saw). `follow:<name|n>` names a
  player on the scoreboard at the clip's start, by name or entity number (as `campath_players` lists them).
  `director:<name>` is any `camera_director list` entry of the legacy viewer; `director:action` and
  `director:follow` watch the lowest-numbered player. A script (`--capture-script`) works as over a native demo.
- **No bookmarks.** A `.dem` has no marker trailer: `--capture-bookmark` fails, the export dialog offers none.
- **The seek starts the recording again.** Every capture seek replays the recording from its start to the clip
  (with the timeline's warm-up), so what the client program holds at the clip is the recording's alone, not
  something the loading frames before the seek did. Long recordings take a moment longer to seek.
- **Level changes.** For a recording that changes map, the render first jumps to the clip's map and waits there
  for its models to load before the clip's seek, and the seek reads the earlier maps through without loading them.
  So a clip on the second map starts on a loaded scene, as one on the first does. (While the seek reads an earlier
  map through, that map's client program traces against the clip's map; it is replaced at the next map change.)
- **The camera from the first frame.** Until the clip's seek the render shows the recording's own view, whatever
  your `cl_camera_director` is; at the seek the chosen camera takes over with a cut (no blend into the clip) and
  the action camera starts with nothing remembered, so its picks repeat between renders.
- **Action shots.** A script's `action` shots over a `.dem` (and `director:action`) use the interactive action
  camera stepped at each frame's demo time, not the time-pure one a native replay has: a `.dem` can only be asked
  about "now". Within one render that is still a function of the frames, so two renders of a clip agree; but a clip
  that starts at a different time may cut differently around its start (the camera has less history), and the
  shots can differ slightly from what a preview showed if the preview was sought into the middle of a shot.
- **What can't be bit-identical** (beyond what "Repeatable renders" says for every capture): the client program
  (`csprogs.dat`) runs on the QuakeC VM, seeded from the recording (its random numbers and `gettime` repeat), and
  reads the clip's frames at exact steps; but its own effects of timing (anything it does with the real frame time
  before the clip's seek) are thrown away by the seek's restart, not audited one by one. The legacy presentation's
  own clocks (sky scroll, its model animation lerp) were not audited the way the native ones were; check with
  `--capture-hashes` before relying on two renders matching.
- **What it shares with every capture.** It rehearses (plays the pre-roll and the clip once, uncaptured, first), its
  particles are seeded and restart at the seek, and animated shaders run on the capture clock, as for a native demo.
  Instead of the native demo's asset scan it loads the level's whole DarkPlaces precache list (every model and sound
  the level names) before the clip. The Export dialog passes your current `cl_actioncam_*` values on to the render,
  as `capture run` does; the view settings (`fov`, `chase_*`, `cl_bob*`, ...) of a `.dem` are the legacy session's
  own, so the render uses your saved legacy configuration for them.

A render child that stops responding is stopped by the runner within about three minutes (it prints a heartbeat
line every 20 s; the runner stops a child that prints nothing for 180 s), so a hung render does not hold its
memory for hours.

---

## Camera paths (T75): scripted cameras over a demo

Spec: `planning/specs/cinematic-playback-scripts.md`. A camera-path script (`.xgcs`, JSON) is a list of **shots**
over demo time, each with its own camera:

| Source | Camera |
|---|---|
| `cinematic` | Keyframes: position on a time-aware Catmull-Rom spline, orientation slerped, per-key ease (`linear`, `in` = slow start, `out` = slow end, `inout`). A key may **look at** a player (it aims at their eye, wherever they are). A key without a fov keeps the last one set. |
| `static` | One fixed pose (look-at honoured). |
| `follow` | A player: `firstperson` (their eye and their recorded view angles on a v3 demo, body yaw on a v2 one) or `chase` (behind and above, smoothed over `chaseSmoothing` seconds, pulled in by walls). |
| `action` | The action camera (T79) on one player, time-pure: the same shots and cuts at a given demo time however the script is played or rendered. Over a `.dem` (which can only be asked about "now") it is the interactive action camera stepped at the playhead instead: the same camera, but its cuts depend on where you started playing (see [Capturing a `.dem`](#capturing-a-dem-legacy-recordings)). Its tunables are the `cl_actioncam_*` cvars. |
| `director` | A time-pure camera director by name (default `action`: the action camera above, with the shot's player as its subject). The action camera needs a player: `campath_shot add director` with nobody named watches the player the camera follows now, and with nobody followed it is refused. A script that has such a shot anyway (hand-written, older) loads with a warning naming the shot. |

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
campath_shot add action Pika to +8      // the action camera on Pika, from the playhead
campath_shot add director action        // from the playhead, on the followed player (or: director action Pika)
campath_shot set 2 lookat Pika          // every key of shot 2 aims at Pika (lookat none: stop aiming)
campath_players                         // the demo's players: id, name, * = in view now, > = followed
campath_shot blend 0.5 3                // shot 3 crossfades in over 0.5 s; campath_shot cut 3
campath_shot range 3 1:10 1:20          // campath_shot set 3 view chase | distance 200 | smoothing 0.5
campath_play start                      // preview from the script's start (campath_play 1:00 from a time)
campath_stop                            // back to the camera you had before campath_play
campath_goto 2.1                        // pause, seek to shot 2's key 1, put the camera there to adjust it
campath_record 30                       // record your flying at 30 Hz of demo time while the demo plays…
campath_record stop                     // …and bake it into keys (±4 units, ±1.5 degrees; `stop 2 0.5` for tighter)
campath_save                            // <user>/demos/scripts/intro.xgcs; campath_load intro; campath_list
campath_rename intro intro-final        // rename a script file (never over another one)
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
  (with what the next undo would undo), Preview / Stop, Save, Save As…, Load…, + Static, + Follow, + Action, and the
  shot list: each row goes to its shot, switches it between Cut and Blend, or deletes it. Every button runs a
  console line (hover it to see which).
- **Picking a player.** + Follow, + Action and Subject (the selected shot's player) open a list of the demo's
  players with their names in their colours; a player not in view at the playhead is dimmed ("not in view now"),
  the followed one is marked ▶. + Follow has a "First person" box (else chase). The list is the same one
  `campath_players` prints.
- **Look-at.** Key look-at and Shot look-at aim the selected key, or every key of the selected shot (cinematic and
  static shots), at a player: when it is set the button clears it (`lookat none`), when it is not it opens the
  player list.
- **Save As… / Load….** Save As suggests a name (the script's, or the demo's), shows the folder, and asks before
  overwriting a file. Load lists the scripts made for this demo (autosaves included; a script made over another
  recording with the same name is marked), can rename the highlighted one, and asks before discarding unsaved edits.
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

Highlight a demo (`.xgd` or `.dem`) in the menu's Demos tab and the scripts bound to it are listed below it (those
in `demos/scripts/` whose binding names that demo file, autosaves included). A script made over a different
recording with the same file name (its build or length does not match the demo) is listed last and marked
`(other recording?)`; select it to see why. **Play with script** plays the demo (the native replay, or the legacy
viewer for a `.dem`) and previews the script.

**Export video…** opens the export settings for that one video, seeded from your `capturevideo_*` cvars and the
highlighted script; changing them here never changes the cvars:

| Setting | Choices |
|---|---|
| Name | The output file name (default `<demo>-<script>`), written to `capturevideo_dir`. |
| Size, FPS | The window's size or 720p…2160p; 24, 30, 60 or 120 fps. |
| Format, Quality | mp4, avi or ogv; quality 0..1 (mp4/ogv). |
| Part | The script's span, the whole demo, from–to (seconds or `m:ss`), or a bookmark (`.xgd` with bookmarks only). |
| Camera | The script, the action camera, or auto (the first player on an `.xgd`, the recording's own view on a `.dem`). |

Export renders it through the capture runner in the background (a second game client while it renders); the
runner's log is under `<user>/capture/`. A `.dem` inside a package is first copied to
`<user>/capture/demos/<hash>/<name>.dem` (by content, so the same demo is copied once; its file name is kept, so
the script's binding still matches). Delete that folder to reclaim the space.

Over a `.dem`, `campath_edit` opens a smaller panel: the player picker (+ Follow…, + Action…, Subject…), the
look-at toggles, + Key and key selection, Save As… / Load… (with rename), Preview, Undo / Redo. It has no keyframe
strip and no editor keys (those need the native replay bar); `campath_edit cursor` swaps between pointing at the
panel and flying the camera.

Not in this build: a numeric keyframe table in the menu.
