# Demo, relay and camera features: in-game verification checklist (2026-12-17)

Branch `feature-demo-merge`. Plan and owner decisions: [`demo-features-2026-12-16.md`](demo-features-2026-12-16.md).
User docs: [`docs/DEMOS.md`](../docs/DEMOS.md), [`docs/DEDICATED-SERVER.md`](../docs/DEDICATED-SERVER.md) (private
servers and relays), [`docs/LEGACY-MODE.md`](../docs/LEGACY-MODE.md) (`.dem`), [`docs/MODDING.md`](../docs/MODDING.md)
(mod camera API).

Every branch in this round was built and unit-tested on a machine where no game client may run. **None of the
Godot-side wiring has been seen working.** This list brings together the manual checks from every worktree's
report (waves 1 to 4: replay-core, camera-core, relay-private, format-v3, legacy-timeline, video-capture,
camera-paths, action-cam, relay-stream, capture-determinism, relay-bar, recorder-gaps, editor-ux,
capture-hardening). The wave 1 and 2 risk notes have been turned into concrete checks. Duplicates are merged, and
names that changed in later waves are corrected (for example, `--capture-rehearse` is now ignored because every
render rehearses). Each command and cvar name below was checked against the code on 2026-12-17.

How to use it: work through one section per session, in order. Within a section the items go from smoke tests to
edge cases. **PRIORITY** marks the 15 items covering code that has only been compiled: Godot nodes, ENet relay
paths and the shader rewrite. Do those first if time is short. When an item fails, note the item id and the log
lines, and put redirected logs in `_scratch/`.

T-ids: T65 video capture, T75 camera paths, T76 replay core, T77 camera core, T78 format v3, T79 action camera,
T80 relay (private servers, stream, viewer bar), T81 legacy `.dem` timeline. "recorder-gaps" is spec §18.10.

---

## 0. Setup

**0.1 Engine, maps, build.**

```bash
./vx doctor                     # what is missing
./vx setup                      # engine, maps (data/maps/), export templates
./vx build debug                # what `./vx run debug` loads; fast to iterate
./vx export --preset linux-client   # only for perf captures (section 9) and release-build checks
```

`./vx run debug` is fine for the functional checks. Note that the debug build turns `cl_frameprofiler` and `showfps`
on by default, so turn them off when an overlay gets in the way. For perf numbers, use the release export only.

Legacy `.dem` checks (section 6) also need a stock Xonotic `data` directory: either the `../Base` checkout, which
this host does not have, or an installed Xonotic. Set it with `--legacy-data <dir>`, or once with
`legacy_xonotic_data "<dir>"`. Xonotic ships two DP7 demos, `little-bot-orchestra.dem` (short) and
`the-big-keybench.dem` (long; use it for seek timing).

**0.2 The shared-machine rule (CLAUDE.md).** Each game client (a Godot window or server, `darkplaces-sdl`, Xvfb) takes
2.5 to 4 GB of memory.

- Before **every** game-client step, run `pgrep -fl 'Godot_v|darkplaces'`. If another session's job is running,
  wait for it to finish (`while pgrep -f 'Godot_v|darkplaces' >/dev/null; do sleep 30; done`). Never stop
  another session's run.
- Run only one game-client job at a time, and start only the processes the item needs. A relay item needs a match
  server, a relay and one viewer. Add a second viewer only when the item says so. A capture is a runner plus one
  render child, and `capture run` from a replay is a second client next to the one you are in.
- When the job ends or fails, stop everything you started, including Xvfb. Afterwards, `pgrep -fl 'Godot_v|darkplaces'`
  should show none of your processes.
- Builds, unit tests and `./vx perf-smoke` **without** `--live` start no game client, so they may run alongside.

**0.3 Recording test demos with bots.** A server records an omniscient `.xgd` of every match by default
(`sv_autodemo 1`) into `~/XonData/demos/<map>_<gametype>_<n>.xgd`. It finalizes the file at match end, at a level
change, on `restart`, or at shutdown.

```bash
# a short CTF match (flags, kills, waypoints); 4-minute time limit so it ends by itself
./vx run debug --host runningmanctf --gametype ctf --bots 6 --cvar sv_autopause 0 --cvar timelimit 4
# a Clan Arena match (alive counts, round markers)
./vx run debug --host stormkeep --gametype ca --bots 5 --cvar sv_autopause 0 --cvar timelimit 4
```

While it records, play for a while: get kills and deaths, use the Arc (looping sound) and the Vortex (charge),
`say` a few lines in chat, and run `demo_bookmark <label>` two or three times. Then run `endmatch`, or let the time
limit end the match. Keep these demos for the whole checklist:

- **D-ctf** and **D-ca**: the two matches above, format v3, recorded on this build. D-ctf is a plain bot match; use
  it wherever an item just needs a demo.
- **D-old**: any `.xgd` recorded before 2026-12-17 (v3 without the HUD channels), plus a **v2** one if you have one.
  Old demos are in `~/XonData/demos/`, and git history has older builds.
- **D-ons**: an Onslaught match, if a shipped map offers `ons` (the Create-server menu lists the gametypes each map
  supports).
- **D-multimap.dem**: a DarkPlaces recording that changes map, for sections 6 and 8. Record one in DarkPlaces or a
  legacy session with `record <name>`, then change map with `gotomap`/`changelevel` while it records.

Replay keys (shipped `ReplayKeyLayer`): P pause, `[` `]` slower/faster, `,` `.` step, R rewind (`demo_speed -1`),
PgUp/PgDn ±5 s, Home to the start, left / right click follow the next / previous player, 1 is first person / orbit, F is free flight and back,
hold Tab for a cursor (click a scoreboard row to follow that player, or use the seek bar), Space pauses, + and -
change the speed.

---

## 1. Rewind and determinism (request 4)

- [ ] **R1. Smoke: time controls on a native replay.**
  *Steps:* `playdemo <D-ctf>`. Try every replay key. In the console, run `demo_seek 1:30`, `demo_seek -10`,
  `demo_seek 50%`, `demo_speed 2`, `demo_speed -1`, `demo_speed 0`, `demo_step 3`, `demo_step -1`, `demo_time`.
  *Expect:* the playhead moves as asked and `demo_time` prints it. No flicker or torn entity sets, and no
  "Collection was modified" in the log, even while holding R or dragging the scrub bar. Clicking the slider does not
  take the arrow keys. After rewinding to 0 the label shows the right state, and one P resumes. `demo_seek nan` is
  refused. *Verifies:* replay-core (T76).
- [ ] **R2. PRIORITY: a seek clears transients and rebuilds the HUD.**
  *Steps:* follow a player (F) through a fight with gibs, decals, a kill and a pickup. Then PgDn back across the
  fight, let it play through again, and repeat twice.
  *Expect:* the kill feed holds each kill once, not one copy per pass. The kill centerprint is backdated: it fades
  as if the kill happened at its real time, and it is gone if the kill is older than its fade. After the seek there
  are no leftover gibs or decals from "the future", no red damage flash, no crosshair hit or pickup pulse, and the
  pickup slot is empty. The spectator list (InfoMessages) is unchanged.
  *Verifies:* replay-core (T76) Godot-side clears (`ChatPanel`, `PickupPanel`, `CrosshairPanel.ClearTransients`,
  `ViewEffects.ClearDamageFlash`, `CenterPrintPanel.Kill` age).
- [ ] **R3. Chat is rebuilt after a seek.**
  *Steps:* in D-ctf, seek to a few seconds after the `say` lines. Repeat with `con_chattime 10`.
  *Expect:* the chat lines from the last `con_chattime` seconds (30 by default; 0 is capped at 120) are shown as in
  linear play, with the right ages, and older lines are not. Public chat always appears. Team chat appears in a
  server demo. Private messages never appear.
  *Verifies:* format-v3 (T78) finding 2. It replaces wave 1's "chat is cleared, not rebuilt".
- [ ] **R4. Looping sounds survive a seek and a pause.**
  *Steps:* seek into the middle of sustained Arc fire (or another loop). Pause for 5 s, then resume. Rewind across it
  with R.
  *Expect:* the loop is audible right after the seek, keeps going while paused (it does not die after 0.5 s), stops
  when its source stops, and dies out normally at the demo's end.
  *Verifies:* format-v3 (T78) finding 3 (`LoopKeepaliveScale`).
- [ ] **R5. Paused and rewound visuals follow the playhead.**
  *Steps:* pause (P) during smoke and running players. Then rewind (R) across a respawn.
  *Expect:* while paused, smoke stops drifting and legs stop cycling. In rewind, nobody slides across the map at a
  respawn or teleport: Teleported is kept when ticks fold. Torso action overlays and effect timers look right.
  *Verifies:* replay-core (T76) plan bugs 4–6.
- [ ] **R6. Match timer and scoreboard in a replay.**
  *Steps:* play D-ctf with the scoreboard (Tab) open. Pause for 10 s, seek, and play at `demo_speed 0.5`.
  *Expect:* the scores and timer match the playhead. While paused, the timer shows a steady second with no flicker
  at whole-second edges. After a seek the scoreboard jumps to the right state.
  *Verifies:* format-v3 (T78): clock gate, `ApplyReplayScores`, `DemoTapAfterScoreboard` (untested glue).
- [ ] **R7. The live client's match timer is unchanged.**
  *Steps:* `./vx run debug --host stormkeep --bots 3` and play a minute.
  *Expect:* the timer counts, the scoreboard updates, and warmup and countdown show as before.
  *Verifies:* format-v3 (T78): `HandleMatchState` moved onto `MatchStateWire` (the live path).
- [ ] **R8. The same picture after the same seek.**
  *Steps:* `demo_seek 2:00` just before a rocket kill, watch it, then run `demo_seek 2:00` again. Repeat with
  `demo_visual_seed 0`.
  *Expect:* with the default seed, the same gibs, sparks and sound variants each time. With 0, they may differ.
  *Verifies:* capture-determinism (T65 seeded visuals) and the T76 determinism bar.
- [ ] **R9. First-person follow uses the recorded view angles.**
  *Steps:* follow a player in first person in D-ctf at `demo_speed 4`, then across a seek.
  *Expect:* the view turns with the player's real aim, smoothly at 4× speed. It snaps once at the seek and does
  not drift afterwards. On D-old v2 the view uses body yaw, and the console said the demo is v2 when it opened.
  *Verifies:* format-v3 (T78) finding 1.
- [ ] **R10. `demo_at` triggers around seeks.**
  *Steps:* `demo_at 1:00 echo AT-1:00`. Play past 1:00. `demo_seek 0:50` and play past 1:00 again. Then
  `demo_at 0 echo AT-0` and press Home. Then pause, `demo_seek 0:59`, wait, and resume. Finally, `demo_at_clear`.
  *Expect:* the trigger fires once per forward crossing, fires again after a seek back before it, fires on Home for
  the trigger at 0, and fires only on resume when you seek while paused. `demo_at_clear` removes them all.
  *Verifies:* replay-core (T76) finding 1 (`ReplayTriggerDriver`).
- [ ] **R11. Effects that started before a seek are not cut short.**
  *Steps:* seek to the start of a long effect (a burning player, an Arc beam, a smoke trail). Scrub back and forth
  over it several times with PgUp/PgDn.
  *Expect:* the effect plays its full length after each seek.
  *Verifies:* replay-core (T76) open risk: stale burst-release timers in `EffectSystem`.
- [ ] **R12. No stray hit sounds at a seek.**
  *Steps:* follow a player who is hitting others, then seek back and forward across their hits.
  *Expect:* no burst of hit or kill sounds at the moment of the jump. Hit sounds play only on the hits shown.
  *Verifies:* replay-core (T76) open risk: `HitSound` reacting to rebased hit/kill times.

## 2. Camera paths, scripting and the mod API (requests 2 and 5)

- [ ] **C1. Smoke: build a script from the console.**
  *Steps:* in a D-ctf replay run `campath_new t1`. Fly somewhere and run `campath_key add`. Move the playhead and
  repeat twice. Then `campath_play start`, `campath_stop`, `campath_save`, `campath_list`, `campath_load t1`,
  `campath_info`.
  *Expect:* the preview flies a smooth spline through the keys. `campath_stop` gives back your previous camera.
  `~/XonData/demos/scripts/t1.xgcs` exists. Pausing during the preview holds the camera still.
  *Verifies:* camera-paths (T75 part 1; stands in for the "earlier T75 in-game checks").
- [ ] **C2. Shot sources and transitions.**
  *Steps:* run `campath_players`, then `campath_shot add follow <id> firstperson from now to +6`,
  `campath_shot add static from now to +4`, `campath_shot add action <id> to +8`, `campath_shot add director action`
  (once with nobody followed, once after F), `campath_shot blend 0.5 2`, `campath_shot set 1 lookat <id>`, and
  preview.
  *Expect:* every shot frames what it says. The blend crossfades. A director shot with nobody followed is refused
  with a hint. A shot whose player is absent holds the previous shot.
  *Verifies:* camera-paths, editor-ux review fix (a) (T75).
- [ ] **C3. Record by flying.**
  *Steps:* `campath_record 30`, then fly for 10 s while the demo plays, then `campath_record stop`, and preview.
  *Expect:* the keys are baked within ±4 units and ±1.5°, and the preview matches the flight without bends at
  either end.
  *Verifies:* camera-paths (T75).
- [ ] **C4. Macros and aliases.**
  *Steps:* `alias cine "campath_load t1; campath_play start"`, then `demo_at 0:20 cine`, then press Home and play.
  *Expect:* the script starts at 0:20, and `campath_undo` undoes a change you made from a bind.
  *Verifies:* request 5 (T75 with T76 `demo_at`).
- [ ] **C5. PRIORITY: the editor panel in a native replay.**
  *Steps:* run `campath_edit`. Use every button: + Key, Set here, Delete, previous/next, Go to, Undo/Redo, Preview,
  Save, + Static. Click a key tick, drag it, and double-click it. Try the editor keys K H Del G N B Z X O V F5 C.
  Use `campath_edit cursor`, then `campath_edit 0`, then reopen it and quit the demo.
  *Expect:* the panel is on the right, the key strip sits over the bar, and the orange spline is drawn in the world
  with the selected key in yellow. A drag is one undo step. While you point at the panel the mouse is free and the
  camera stays still. C switches to flying. `campath_edit 0` closes the editor, and quitting the demo removes it.
  None of it appears in a capture (check during V6).
  *Verifies:* camera-paths (T75 part 2: `CinematicEditor`, `CampathTimelineStrip`, `CinematicPathGizmo`).
- [ ] **C6. Player picker, look-at, Save As and Load.**
  *Steps:* in the editor, use + Follow (with and without First person), + Action and Subject. Use Key look-at and
  Shot look-at, pressing each twice. Try Save As over an existing name. Use Load, then rename a script from the
  Load list.
  *Expect:* the picker lists the scoreboard names in their colours. Players out of view are dimmed, and the
  followed player is marked ▶. Each pick adds or edits the shot, which you can check with `campath_info`. The look-at
  buttons set on the first press and clear on the second. Save As asks before it overwrites. Load lists only this
  demo's scripts, and renaming works.
  *Verifies:* editor-ux items 1 and 6 (T75 §15, after the popup refactor).
- [ ] **C7. Retiming a dragged key is not hijacked.**
  *Steps:* drag a key tick, and before releasing press K, then (on a second try) Z.
  *Expect:* nothing is retimed by the drag and no key moves unexpectedly.
  *Verifies:* camera-paths (wave 3 fix).
- [ ] **C8. Case-only rename on Linux.**
  *Steps:* create `take.xgcs` and `Take.xgcs`. In the Load dialog, rename `take` to `Take`.
  *Expect:* the dialog says "exists already", and both files are intact.
  *Verifies:* editor-ux item 7.
- [ ] **C9. The unsaved-changes guard and autosave.**
  *Steps:* edit `take1` without saving, then try `campath_new x`, which should refuse once. Quit the demo. Do the
  same again. Repeat over a `.dem` (section 6).
  *Expect:* `demos/scripts/autosave/take1.xgcs` and `take1-2.xgcs` both exist, and the console names them.
  *Verifies:* camera-paths (T75).
- [ ] **C10. Demos menu: the script list and Play with script.**
  *Steps:* in the menu's Demos tab, highlight D-ctf. Its scripts, autosaves included, are listed below it. Use Play
  with script, then leave the replay while the preview runs. Check `cl_camera_director`. Then spectate a live game,
  and then start another `.xgd` from the menu.
  *Expect:* the script previews. After you leave, `cl_camera_director` is back to your earlier choice, and neither
  the live spectate nor the next demo is on `campath`.
  *Verifies:* camera-paths (`ReplayScriptHandoff`).
- [ ] **C11. Refused and mismatched scripts.**
  *Steps:* (a) Use Play with script on a demo from an incompatible build, so that it is refused. Then `playdemo` another
  demo. (b) Copy a demo over another demo's file name, then look at the scripts of the demo that was replaced.
  (c) Arrow quickly through a long demo list with many scripts.
  *Expect:* (a) no script loads in the second demo. (b) its scripts show `(other recording?)`, and selecting one
  shows the reason. (c) the menu does not stall.
  *Verifies:* camera-paths (wave 3 items 1–3).
- [ ] **C12. A script that names the mod director.**
  *Steps:* hand-edit a shot in a `.xgcs` to `"source":"director","director":"mod"`. Preview it, and then
  `--playdemo <D-ctf> --capture _scratch/m.avi --capture-script <it>`.
  *Expect:* the preview holds the previous shot for that shot. The capture refuses with "camera director 'mod' is
  not deterministic under capture".
  *Verifies:* camera-paths (`ModPoseDirector`, `CaptureCameraSeam`).
- [ ] **M1. PRIORITY: the mod camera and replay control (orbit-cam).**
  *Steps:* build `modding-sdk/csharp/templates/orbit-cam` (`modding-sdk/README.md`) and copy the `.wasm` into
  `~/XonData/mods/`. In a D-ctf replay run `cl_allow_mods 1`, `mod_load orbit-cam`, `mod_status`. Then
  `mod_unload`. Then load it as a **playing** client in a `--host` match.
  *Expect:* in the replay the camera orbits, and about 10 s later playback drops to 0.25× (its trigger).
  `mod_status` shows the camera held and one trigger. After `mod_unload`, your own camera and
  `cl_camera_director` are back. While you play, the camera request is refused and `mod_status` counts the refusal.
  Replay control is refused on a relay viewer (B-section setup).
  *Verifies:* T75 part 2 mod API (`NetGame.ModCamera.cs`, `ModPresentationControl`).
- [ ] **M2. The mod trigger count after a restart.**
  *Steps:* change orbit-cam to set many `demo_at` triggers (up to 64). In a local replay, restart the demo and let
  it set more.
  *Expect:* `mod_status` shows the new count, not the old count added to it.
  *Verifies:* camera-paths (wave 3 item 7).

## 3. Action camera (request 3)

- [ ] **A1. Smoke: the action camera in a replay.**
  *Steps:* in D-ctf, run `camera_director list`, then click to follow someone, then `camera_director action`.
  Follow them through a normal doorway.
  *Expect:* the list shows `freefly`, `follow`, `action` and `campath`. The camera is third person in the player's room,
  with the player and their aim in frame. It cuts about 0.4 to 1.5 s after they go through the doorway, and it does
  not flicker if they hover in the doorway.
  *Verifies:* action-cam (T79).
- [ ] **A2. An unknown director falls back.**
  *Steps:* in a replay, run `camera_director bogus`.
  *Expect:* one warning, then free fly, or follow if a player is picked. The camera is never frozen.
  *Verifies:* camera-core (T77) finding 5.
- [ ] **A3. No cut inside one hall.**
  *Steps:* on a map with a large hall the compiler split into two PVS clusters, use `camera_director action` and run
  across the hall.
  *Expect:* no cut while the camera can still see you.
  *Verifies:* action-cam (wave 3).
- [ ] **A4. Rewind holds the shot.**
  *Steps:* use `demo_speed -1` across a doorway.
  *Expect:* the shot holds, and the camera moves only if it loses sight of the player or they teleport.
  *Verifies:* action-cam (T79).
- [ ] **A5. PRIORITY: live spectating with the camera core and the action camera.**
  *Steps:* host `--host stormkeep --bots 4` and spectate. Run `camera_follow next` (or press `+attack`) a few times,
  then `cl_camera_director action`, then `camera_follow none` (or `+attack2`). Then let the followed bot leave
  (`kick`, or reduce the bot count) while you follow it. Finally, join the match and try `camera_follow next`.
  *Expect:* the follow cycles through players. The follow camera stays in step with the model it films and does not
  trail it by a snapshot. Under a director there is no floating weapon model, porto preview or zoom reticle in front
  of the camera, and name tags and the hook rope use chase-view handling. The HUD shows the spectatee's health and
  weapon. When the server stops the follow, the view goes back to the normal camera. As a playing client, nothing
  happens.
  *Verifies:* camera-core (T77) findings 1, 3, 4 (`RemoteRenderTime`, `CameraDetachedFromEye`,
  `ApplyExternalFollow`), action-cam (live `camera_follow`).
- [ ] **A6. Warpzones.**
  *Steps:* follow a player through a warp zone with `action`.
  *Expect:* the camera never films through the warp zone, and a player looking into one is framed as looking a
  short way ahead.
  *Verifies:* action-cam (T79).
- [ ] **A7. Open ground and maps without PVS.**
  *Steps:* on an outdoor `.vmap` (none ship; build one in the map editor), run around for a while with `action`. Use
  `cl_frameprofiler 1` and F11.
  *Expect:* few cuts, no hitch when you select `action`, and an `actioncam` line nested under `camhost`.
  *Verifies:* action-cam (wave 3).
- [ ] **A8. Time-pure action shots.**
  *Steps:* add `campath_shot add action <id> from 1:00 to 1:20`, preview it, then scrub back and forth inside it
  several times.
  *Expect:* the picture at a given demo time is the same every time, whatever you played before.
  *Verifies:* action-cam (wave 3 item 16; T75 has landed).

## 4. Relay servers and private matches (request 1)

**Local relay setup** (three processes; use private ports, all on localhost):

```bash
# relay: viewers on 26101, uplink on 26110, only the local match server may push
"$GODOT" --headless --path . --relay 127.0.0.1 --relay-listen 26110 --port 26101 \
    --cvar sv_relay_key 'a-test-secret-of-16+chars'
# match server (listen server, so you can play in it), 10 s delay
./vx run debug --host stormkeep --bots 4 --port 26100 --cvar sv_autopause 0 \
    --cvar sv_relay_uplink 127.0.0.1:26110 --cvar sv_relay_address 127.0.0.1:26101 \
    --cvar sv_relay_key 'a-test-secret-of-16+chars' --cvar sv_relay_delay 10
# one viewer
./vx run debug --connect 127.0.0.1:26101
```

(`$GODOT` comes from `. tools/lib/find-godot.sh; GODOT="$(find_godot "$PWD")"`.)

- [ ] **L1. PRIORITY: relay end-to-end smoke.**
  *Steps:* start the three processes above. Run `relay_status` on the relay and on the match server. Check the
  server browser.
  *Expect:* the relay boots its viewer server on the match's map when the stream arrives. The viewer sees the match
  10 s behind, with kills and frag messages held back with the picture. The relay's `relay_status` shows the stream,
  the delay and the recording. The match server's shows the uplink as connected. The browser shows
  "<match> (relay) - 10 s delay". `demos/relay_<date>_<map>.xgd` grows on the relay.
  *Verifies:* relay-stream (T80 F2: ENet uplink, `RelayService`).
- [ ] **L2. PRIORITY: redirect to the relay and the join rules.**
  *Steps:* (a) Connect a second window with `--connect 127.0.0.1:26100 --spectate`. (b) Restart the match server
  without `sv_relay_address`, with `sv_maxspectators 0`, and connect normally with `sv_spectate 1`. Type `spectate`.
  (c) Spectate on a server with spectators allowed, then type `join` and press jump.
  *Expect:* (a) the client is redirected and reconnects to the relay on its own, as a spectator, without offering
  the saved password. (b) you are put straight into the match, and `spectate` is refused with a pointer. (c) a
  watch-only spectator is refused, `join` prints the reason, and jump shows it on screen.
  *Verifies:* relay-private (T80: `JoinGate`, `ServerNet.Access`, `Shell.Relay`).
- [ ] **L3. Password and allowlist.**
  *Steps:* set `sv_password` and `sv_allowlist <your id>` on the match server. Connect with no password, a wrong
  one (three times), then `--password` with the right one. Then remove your id and connect.
  *Expect:* "This server needs a password…" with no password. "Incorrect server password." for a wrong one, with the
  replies slowing down after three wrong tries. The right password gets you in. Without your id, the allowlist
  message shows your own id. A redirect target is followed without the password.
  *Verifies:* relay-private (T80).
- [ ] **L4. Hostile redirect targets.**
  *Steps:* set `sv_relay_address 127.0.0.1:80` on the match server, then connect with `--spectate`.
  *Expect:* the client refuses to follow a redirect to a port below 1024 and says so.
  *Verifies:* relay-private finding 4.
- [ ] **L5. Uplink changes during a match.**
  *Steps:* on a listen match server with `sv_threaded 1`, `sv_relay_uplink` set and `sv_autodemo 1`, mid-match run
  `sv_relay_uplink ""`, set it back, then set `sv_relay_key` shorter than 16 characters.
  *Expect:* no crash, and the server's own `.xgd` keeps growing and plays back.
  *Verifies:* relay-stream (wave 3 item 1).
- [ ] **L6. Only the upstream may push.**
  *Steps:* with `--relay 127.0.0.1`, push from another address (another host, or a second match server bound
  to another local address). Then give the match server a wrong `sv_relay_key`.
  *Expect:* the stranger is refused as soon as it connects. With the wrong key, the match server's `relay_status`
  shows why.
  *Verifies:* relay-stream (wave 3 item 2).
- [ ] **L7. Changing the delay mid-match.**
  *Steps:* change `sv_relay_delay` from 10 to 30, then from 30 to 5. Then try a value below `sv_relay_delay_min`.
  *Expect:* the longer delay pauses the viewer's picture until the buffer covers it. The shorter one plays on, at
  `sv_relay_catchup` speed, with no cut. A value below the minimum is clamped to it.
  *Verifies:* relay-stream (T80).
- [ ] **L8. PRIORITY: an uplink outage.**
  *Steps:* with `sv_relay_delay 10`, freeze the match server for about 30 s (`kill -STOP <pid>`, then
  `kill -CONT <pid>`).
  *Expect:* the viewer's picture freezes, then resumes about 10 s behind live, not about 40 s. The gap is skipped.
  The recording and the buffer continue.
  *Verifies:* relay-stream (wave 3 item 3).
- [ ] **L9. The stream ends.**
  *Steps:* stop the match server for more than 60 s.
  *Expect:* `relay_status` shows "ended". The `relay_*.xgd` is complete and plays with its markers, and viewers can
  still rewind through what was received.
  *Verifies:* relay-stream (wave 3 item 4).
- [ ] **L10. Two recordings with the same name.**
  *Steps:* on the match server, restart the map quickly twice.
  *Expect:* there are two recordings, and the second gets `_2`. Viewers reconnect on each map change.
  *Verifies:* relay-stream (wave 3 item 5).
- [ ] **L11. A player who joins behind the delay.**
  *Steps:* with `sv_relay_delay 60`, join the match with a new player.
  *Expect:* the relay's names and markers show the new player only once the picture does.
  *Verifies:* relay-stream (wave 3 item 7).
- [ ] **L12. Relay chat.**
  *Steps:* with `sv_relay_chat 0`, `say` as a viewer. Then set `sv_relay_chat 1` and send 10 lines quickly.
  *Expect:* with 0, the lines stay among viewers. With 1, players see `[relay]` lines, at most a burst of 5 and then
  about 1 a second.
  *Verifies:* relay-stream (T80).
- [ ] **L13. Chat and radar after a seek on a relay viewer.**
  *Steps:* relay an Onslaught match, rewind a viewer, check the radar, then run `demo_live`.
  Separately, after a seek, count the chat lines against `con_chattime`.
  *Expect:* the rewound radar matches the rewound picture, and `demo_live` restores the live link graph. The chat
  rebuild covers `con_chattime` seconds.
  *Verifies:* relay-stream (wave 3 items 6 and 8).

## 5. Relay viewer control bar (T80 relay-bar)

Use the setup from section 4, with `sv_relay_delay 10` and the default `sv_relay_dvr_seconds 600`.

- [ ] **B1. PRIORITY: the bar on a relay viewer.**
  *Steps:* on the viewer, let the match run for 3 minutes, then use P, PgDn, R, `demo_seek -1:00`, and LIVE.
  *Expect:* the bar spans the buffered range. The readout shows `LIVE (10 s delay)` while live and `m:ss (-m:ss)`
  when behind. LIVE is red while live and dimmed when behind. Gold bookmark ticks (from `demo_bookmark` on the match
  server) and pale kill ticks appear only once the delay has shown them. Only this viewer's picture moves.
  *Verifies:* relay-bar (`RelayTimelineProxy`, `ReplayControlBar` over a relay).
- [ ] **B2. Back to live by dragging.**
  *Steps:* rewind about 2 minutes, then drag the grabber all the way right. Then rewind again, drag to the end, and
  keep moving the mouse.
  *Expect:* LIVE lights, the readout says LIVE, and the relay's `relay_status` shows no DVR slot in use. The slider
  snaps to the edge and keeps following the mouse; it does not freeze for about a second.
  *Verifies:* relay-bar (wave 4 items 1–2).
- [ ] **B3. Seeks the relay refuses.**
  *Steps:* run `demo_seek 0:05` when the buffer starts later. Seek ahead of live. Then set `sv_relay_dvr_viewers 0`
  on the relay and press PgDn, scrub, and press Home.
  *Expect:* the out-of-buffer seek names the span the relay holds ("cannot move to …; the relay holds … (you are
  at …)"). A seek ahead puts you on live. With 0 DVR viewers, each attempt prints only "this relay's DVR is full…",
  with no "the relay holds…" line.
  *Verifies:* relay-bar (wave 4 item 3).
- [ ] **B4. The timeline rate.**
  *Steps:* with viewers watching, set `sv_relay_timeline_rate 0` on the relay, then 4, then 1.
  *Expect:* at 0 the bars hide within about 3 s. At 4 they come back. At 1 the bar stays up.
  *Verifies:* relay-bar (wave 4 item 4).
- [ ] **B5. Bookmark ticks under the grabber.**
  *Steps:* use `demo_bookmark_prev`, once near the start of the buffer and once near the live edge.
  *Expect:* the bookmark tick sits under the grabber, and the grabber is drawn over it. A bookmark older than the
  buffer is skipped.
  *Verifies:* relay-bar (wave 4 item 5).

## 6. Legacy `.dem` playback (request 6, T81)

Launch: `./vx run debug -- --legacy-data <Xonotic data> --legacy-demo <path>/little-bot-orchestra.dem`, or open the
recording from Xonotic's own menu (`--legacy-menu`).

- [ ] **D1. Smoke: time controls over a `.dem`.**
  *Steps:* run `demo_pause`, `demo_seek 1:00`, `demo_seek -10`, `demo_seek 50%`, `demo_speed 2`,
  `demo_slower`/`demo_faster`, `demo_step` (several times), `demo_time`, `demo_restart`, `demo_speed -1`.
  *Expect:* every command works. A negative speed is refused. `demo_step` moves one recorded frame and never skips
  one. A menu-started recording holds on its last frame, while a `--legacy-demo` run ends with the recording.
  *Verifies:* legacy-timeline (T81).
- [ ] **D2. PRIORITY: the camera override.**
  *Steps:* use `camera_director freefly` (fly with mouse look and Xonotic's movement keys), then `follow` with
  `camera_follow next`, then `action`, then `none`. Then try `camera_director bogus`, and `follow` with nobody to
  follow.
  *Expect:* under a director there is no HUD and no viewmodel, and the sound listener moves with the camera. With
  `none`, the recording's view and HUD return. A name that is not registered, or a `follow` with nobody, leaves the
  recording's own view untouched (the camera is not driven).
  *Verifies:* legacy-timeline finding 1 (`GodotLegacyPresentation`, `LegacyCameraView`; never seen in a window).
- [ ] **D3. PRIORITY: the cost of a backward seek, and its picture.**
  *Steps:* on `the-big-keybench.dem`, go near the end, run `demo_seek 50%`, then `demo_seek 0:10`, and time each.
  Watch the first frame after each seek.
  *Expect:* each seek takes under 2 s (headless measured 1.76 s from the end). There is no loading screen and the
  map and models stay loaded (keep-world path). The first frame is linear play's picture, not zoomed in for half a
  second.
  *Verifies:* legacy-timeline findings 3 and 5 (`KeepLoadedWorldForNextLevel`, warm-up).
- [ ] **D4. While paused.**
  *Steps:* pause for 2 minutes and watch the HUD.
  *Expect:* HUD animations keep running, and the frame time and memory stay flat (no entity leak).
  *Verifies:* legacy-timeline finding 2 (`DemoRealTime`).
- [ ] **D5. Cvars after a seek, and the stuffed-text refusal.**
  *Steps:* `set fov 110`, then seek back. Bind a key to `alias w "wait; demo_seek +10"` and use it.
  *Expect:* the cvars the recording set are restored by the restart and yours (`fov 110`) stay. Your own alias with
  `wait` works. (The open risk is that a player alias waiting inside the recording's buffered text is refused. Note
  it if you hit that.)
  *Verifies:* legacy-timeline findings 4 and 6.
- [ ] **D6. The action camera's cvars in a session that started cold.**
  *Steps:* launch straight into a `.dem`, then type `cl_actioncam_dist` and press Tab, set it to 400, and watch
  `action`.
  *Expect:* Tab completes the name, and the camera distance changes.
  *Verifies:* action-cam (wave 3 item 15).
- [ ] **D7. A multi-map `.dem`.**
  *Steps:* play D-multimap.dem, then seek backward across the map change, and step around the change.
  *Expect:* the console logs "read through" and "kept", with no long freeze. The playhead stays steady between a
  level's serverinfo and its signon.
  *Verifies:* editor-ux item 2, legacy-timeline finding 9 (multi-level path not tested end to end).
- [ ] **D8. Camera paths over a `.dem`.**
  *Steps:* run `campath_new d1`, `campath_players`, `campath_key add` (×3), `campath_shot add action <n> to +8`,
  `camera_director campath`. Then use `campath_edit`: picker, look-at, Save As / Load, Preview, Undo/Redo,
  `campath_edit cursor`. Then use the Demos menu on the `.dem`: its scripts and Play with script.
  *Expect:* the compact panel works (no key strip, no editor keys). The saved script has `"kind": "dem"` and warns
  if loaded over an `.xgd`. The menu lists the `.dem`'s scripts and plays it with one.
  *Verifies:* camera-paths and editor-ux (T75 over `.dem`, `CampathPickerPanel`).

## 7. Recorder gaps and the followed HUD (recorder-gaps, spec §18.10)

- [ ] **G1. PRIORITY: the followed player's HUD in a replay.**
  *Steps:* play D-ctf, then D-ca. Press F (or `camera_follow 2`), switch between players several times, then run
  `camera_follow none`.
  *Expect:* health, armor, ammo, weapons and pressed keys show the followed player's values, and the HUD changes
  within a few frames with no blank flash. There is no crosshair, and the followed player's name tag still shows.
  After `none`, the observer HUD returns and free-fly movement works.
  *Verifies:* recorder-gaps items 1–2 (channel 9 + `NetControl.ReplayFollow`).
- [ ] **G2. Mode panels, item timers, waypoints and the map vote.**
  *Steps:* in D-ctf, watch the flag status and the waypoints. In D-ca, watch the alive counts. Let a demo with
  `sv_itemstime 1` (the default) show item timers, and let one run into the intermission map vote. Seek before the first state of
  each, then forward, then back again.
  *Expect:* each panel matches the playhead, disappears before its first recorded state, and comes back after it. No
  team's private waypoints are shown, and nobody's own ballot is shown.
  *Verifies:* recorder-gaps item 3.
- [ ] **G3. Old demos.**
  *Steps:* play D-old (v3 from before 2026-12-17) and a v2 demo.
  *Expect:* both play, with no item timers, waypoints or mode panel, and no errors.
  *Verifies:* recorder-gaps item 4.
- [ ] **G4. The followed HUD on a relay.**
  *Steps:* as a relay viewer, `+attack` cycles players, `+attack2` goes back to free flight, then use
  `camera_follow <id>` and a DVR rewind.
  *Expect:* the followed player's HUD shows at the viewer's own playhead, including while rewound.
  *Verifies:* recorder-gaps item 5.
- [ ] **G5. A player who left.**
  *Steps:* with `sv_autodemo 1` and a relay, have a player leave right at a match edge.
  *Expect:* relay viewers can no longer cycle to that player.
  *Verifies:* recorder-gaps item 6.
- [ ] **G6. The size cost of a charging Vortex.**
  *Steps:* record 30 s holding a Vortex charge (`g_balance_vortex_charge 1` is the default), and 30 s not holding
  it. Compare the `.xgd` sizes.
  *Expect:* at most about 2 KB/s more per charging player.
  *Verifies:* recorder-gaps item 7.

## 8. Video capture (T65, and its `.dem` and editor extensions)

Every capture is a runner plus one render child: one game-client job. Put outputs in `_scratch/cap/`.

- [ ] **V1. PRIORITY: an end-to-end capture.**
  *Steps:* `"$GODOT" --path . --headless --playdemo <D-ctf> --capture _scratch/cap/a.avi --capture-range 10-20
  --capture-fps 60 --capture-size 1280x720`.
  *Expect:* the AVI has 600 frames, opens in a player, and shows the replay (not the loading screen) from its first
  frame. There is no frame-offset note in the log, or if there is, the first frame is still the clip's. The exit
  code is 0. The `.capture-raw.avi`, job and result files are removed on success.
  *Verifies:* video-capture §11.6 #1.
- [ ] **V2. Audio, size and overlays.**
  *Steps:* with the window unfocused, capture a clip with a rocket explosion. Put `vid_fullscreen 1`, another
  `vid_width`/`vid_height` and `showfps 1` into `config.cfg`, and capture with the debug build.
  *Expect:* the audio is present and in sync. The AVI header says 60 fps and the frame is 1280x720. There is no
  fps counter or profiler graph in the movie. `config.cfg` is byte-identical afterwards, also after a child that
  failed.
  *Verifies:* video-capture §11.6 #2, #3, #9.
- [ ] **V3. PRIORITY: the shader TIME rewrite.**
  *Steps:* capture clips on maps with Q3 shaders, hero water, a portal or warp zone, and modern particles. Read the
  child's log.
  *Expect:* no shader compile errors, and no "N shader(s) were built before the capture clock existed" error.
  Scrolling, rotating, flipbook and wavy surfaces move at normal speed in the movie, neither frozen nor jumping.
  *Verifies:* capture-determinism and capture-hardening (`va_capture_time` rewrite, §11.6 #15).
- [ ] **V4. PRIORITY: two renders are identical.**
  *Steps:* render the same clip twice with `--capture-hashes`, then `diff` the two `.frames.txt`. Repeat on a map
  with scrolling textures, water and a warp zone, and once with different `--capture-warmup` values.
  *Expect:* the files are identical. If not, note the first frame that differs and whether it is the picture or the
  sound.
  *Verifies:* capture-hardening item 1, capture-determinism, §11.6 #4 and #13.
- [ ] **V5. Rehearsal and preload.**
  *Steps:* render any clip, then render it again with `--capture-rehearse`.
  *Expect:* every child log shows `[capture] preloaded the clip's assets: …` and then "rehearsing the clip". The
  flag is accepted and changes nothing. The rehearsal frames are trimmed out of the movie.
  *Verifies:* capture-hardening (it replaces wave 3's "with and without `--capture-rehearse`", which is now always
  on).
- [ ] **V6. Views.**
  *Steps:* capture with `--capture-view follow:<name>`, `follow:nobody`, `freefly:0 0 128 10 90`, `director:follow`
  and `director:action`.
  *Expect:* each one frames what it says for the whole clip. `follow:nobody` fails and lists the roster. There is no
  control bar or cursor in the movie.
  *Verifies:* video-capture §11.6 #7, finding 8, action-cam item 16.
- [ ] **V7. The camera you previewed.**
  *Steps:* in a replay, run `set cl_actioncam_distance 400` and `set chase_active 1` without saving, preview, then
  `capture here clip 5 2 view=director:action; capture run`. Run `capture status`.
  *Expect:* the movie's framing matches the preview and is third person. The runner's command line in its log
  shows the `--cvar` pins. The game stays responsive, and the clip lands in `~/XonData/videos/`.
  *Verifies:* capture-hardening item 5, §11.6 #6 and #14.
- [ ] **V8. Script and bookmark captures.**
  *Steps:* run `--capture-script t1.xgcs` with no range. Then run `--capture-bookmark 1` on D-ctf, and on D-old v2.
  *Expect:* the script clip is the script's own span. The bookmark clip is the window from `demo_bookmark_pre`
  before the mark to `demo_bookmark_post` after it. The v2 demo fails with "this demo has no bookmarks".
  *Verifies:* video-capture (bookmark source wired after the format-v3 merge), T75 capture.
- [ ] **V9. Batch runs.**
  *Steps:* run `--headless --capture-batch jobs.json` with three jobs, as in DEMOS.md. Then add one job with an
  unknown key.
  *Expect:* three clips and a `jobs.json.log`. With the bad job, the whole file is refused before any child starts.
  *Verifies:* video-capture.
- [ ] **V10. With and without ffmpeg.**
  *Steps:* capture `.mp4` and `.ogv` with ffmpeg on PATH, then with `--capture-ffmpeg /nonexistent`.
  *Expect:* the mp4 and ogv play in a browser or VLC. Without ffmpeg, the AVI is kept and the log says so.
  *Verifies:* §11.6 #5.
- [ ] **V11. The capture window refuses playhead commands.**
  *Steps:* bind a key to `demo_seek 0` and another to `capture run`, then press both in the render child's window.
  *Expect:* each prints a refusal, and the clip is unaffected.
  *Verifies:* video-capture finding 5, §11.6 #10.
- [ ] **V12. Watchdogs.**
  *Steps:* (a) close the runner window mid-batch. (b) capture a demo whose map is missing. (c) `kill -STOP` a render
  child once it is rendering.
  *Expect:* (a) the child stops too. (b) after 300 s the child fails with exit 3 and the batch moves on. (c) the
  child's log has a heartbeat line every 20 s until the stop, and the runner stops it within about 3 minutes with
  exit `SilentExit` (-3).
  *Verifies:* video-capture finding 2, capture-determinism, §11.6 #8 and #11.
- [ ] **V13. Normal replay is unchanged.**
  *Steps:* play a demo without capturing, and connect to and disconnect from a server.
  *Expect:* effects, textures and connect/disconnect behave as before.
  *Verifies:* capture-determinism (the shader rewrite and seeding are registered at boot).
- [ ] **V14. The Export video dialog.**
  *Steps:* in the Demos tab, choose Export video… on D-ctf and set Size, FPS, Format, Quality, Part (script, whole,
  from–to, bookmark) and Camera (script, action, auto). Export. Then do the same on a large `.dem` inside a pk3, and
  reopen the dialog.
  *Expect:* the clip renders in the background (a second client), and the `capturevideo_*` cvars are unchanged. For
  the `.dem`, "Preparing …" shows, the menu stays responsive, the copy lands in `~/XonData/capture/demos/<hash>/`,
  and reopening the dialog is instant.
  *Verifies:* editor-ux items 5 and §15 "Per-export settings".
- [ ] **V15. PRIORITY: capturing a `.dem`.**
  *Steps:* run `--playdemo <path>/little-bot-orchestra.dem --capture _scratch/cap/d.mp4 --capture-range 20-30
  --legacy-data <dir>` twice with `--capture-hashes`. Then on D-multimap.dem, export a range on the second map. Then
  `set cl_camera_director freefly` and export with Camera=Action and `--capture-preroll 0`.
  *Expect:* the clips render, and the two hash files match, or note where they differ, since this is not promised.
  For the multi-map clip, the log shows "positioned on …" and the clip starts on a fully loaded scene. For the
  Action clip, the first frame is already the action camera, with no glide from free fly, and two renders match.
  *Verifies:* editor-ux items 3–4 and the "[merge seam] .dem capture" commits (cold camera, the clip's level at the
  clip's seek).
- [ ] **V16. Edge cases that need test content.**
  *Steps:* (a) a scene shader written as a one-line header (`shader_type spatial; render_mode unshaded; uniform float
  k;`) that reads TIME, and one whose TIME is only in an include pulled in inside `fragment()`. (b) a script that
  sets `MaterialOverride` with a TIME shader in `_Ready`. (c) a map with two scene particle emitters loaded
  asynchronously, and an emitter with `preprocess` > 0. (d) a file-loaded `.gdshader` that uses TIME. (e) a corrupt
  model referenced in the clip.
  *Expect:* (a) both render, and the log shows them adopted. (b) the clip-start count of materials "found only after
  their node entered the tree" is above 0. (c) two renders match at frame 0. (d) its surface moves at capture speed.
  (e) the log shows the preload failure, and the capture still uses the requested view.
  *Verifies:* capture-hardening items 2–4 and 6, capture-determinism gate addition.

---

## 8b. Match events on the seek bar (added 2026-12-21)

Record a team match with bots (CTF is the richest: `--dedicated <ctf map> --gametype ctf --bots 6 --cvar sv_autodemo 1`),
then play it back. Hold Tab for the cursor.

- [ ] Icons stand above the seek bar with a line down to their moment; crowded ones stack (up to 3 rows) or merge with a count.
- [ ] Hovering an icon names it with the time ("0:24.4  [BOT]Discovery fragged [BOT]Toxic (Vortex)"); a merged icon lists each event.
- [ ] Clicking an icon jumps to 3 s before it.
- [ ] Following a player: only their frags and deaths (deaths red), their pickups, their join / leave and the flag
      events they took part in. A flag-carrier kill shows once (not also as a frag). Every line is vertical.
- [ ] ☰ → "Also flag, objective and round events of others": other players' flag events and round ends appear; clicking
      one jumps there without changing who you follow.
- [ ] ☰ → "Also other players' pickups, joins, leaves": opponents' megas appear in orange, and everyone's joins / leaves.
      Off again on unticking; remembered (`cl_replay_events_others`).
- [ ] With "other players' pickups" on, clicking an opponent's pickup jumps there and follows them.
- [ ] Bots joining and leaving (`bot_number` changed mid-match on the server console): + and − player icons, names on hover.
- [ ] Free flight: everyone's events. ☰ → tick one player: only theirs (plus flags and enemy megas), in free flight too.
- [ ] ☰ → untick a kind: it disappears, and stays hidden next session (`cl_replay_events_hide`).
- [ ] `cl_replay_events 0` hides the strip and brings back the pale ticks; `demo_events list all` prints every event.
- [ ] Relay viewer (§5 setup): icons appear as the delay reaches them; a viewer who connects late still gets the
      earlier ones; after rewinding past the DVR window, the old events are gone from the strip.
- [ ] Other modes, one short recording each (`demo_events list all`): Key Hunt, Keepaway, Nexball, Domination,
      Onslaught, Assault, Freeze Tag (revives), LMS (eliminations), Race / CTS (finishes, records).

## 9. Performance

`./vx perf-smoke` is owed before merging (house rule) by every branch with per-frame or per-tick work:

| Branch | What to look at in the capture |
|---|---|
| replay-core (T76) | `replay.bar`, replay drive; seeks and scrubbing in a replay |
| camera-core (T77) | `camhost` |
| action-cam (T79) | `actioncam` nested under `camhost`, no hitch on select |
| camera-paths, editor-ux (T75) | `campath`, `campath.editor`, `campath.panel` |
| format-v3 (T78) | the clock gate and the recorder's state blocks (server tick), map-hash cache at replay open |
| legacy-timeline (T81) | `legacy.timeline`, `legacy.camera` (about 30 extra program draws per seek) |
| relay-stream, relay-bar (T80) | `relay` (relay process), `relay.uplink`, `relay.drive`, `relay.timeline` under `server.tick`, `relay.viewerbar` on the client |
| recorder-gaps | `net.replayfollow` on a relay with many viewers |
| video-capture, capture-determinism, capture-hardening (T65) | `capture`, `capture.runner`, `capture.shaders`, `capture.particles` in a render child; overlay checks in live play |

**P1. The headless half** (no game client; may run alongside other jobs): `./vx perf-smoke`. It runs the
budget-asserting `ServerTickPerfBench`, which fails on a 4–5× server-tick regression.

**P2. The live half on this Linux host: two arms, captured locally** (docs/PERF-DEBUGGING.md, "Measurement
caveats"). `./vx perf-smoke --live` alone will **not** diff here, because `tools/perf-baselines/` is the Windows
RTX 3080 dev box and a diff across machines compares two computers, not two builds. Instead:

```bash
git worktree add ../VortexArena-perfbase "$(git merge-base main feature-demo-merge)"   # the baseline arm
(cd ../VortexArena-perfbase && ./vx setup && ./vx export --preset linux-client)        # or ./vx maps there
./vx export --preset linux-client                                                      # the candidate arm
# interleave, one capture at a time (each is a game client): warm-up pair first, then two real pairs
for i in 1 2 3; do
  (cd ../VortexArena-perfbase && PERF_MAP=catharsis PERF_BOTS=6 tools/perf-run.sh base-$i 35)
  PERF_BASELINE="$PWD/../VortexArena-perfbase/_scratch/perf_base-$i.json" \
    PERF_MAP=catharsis PERF_BOTS=6 tools/perf-run.sh cand-$i 35     # prints the diff against base-$i
done
```

- **Warm the shader cache.** The first run after an export pays synchronous pipeline compiles, so discard pair 1.
- **The mean needs one pair. The tail needs two.** p99 and 1%-low swing by up to about ±44% from run to run.
  Report tail numbers only when two interleaved pairs agree, and compare the post-load (`pl`) rows.
- Keep `cl_frameprofiler_rendertime` the same in both arms. perf-run pins it.
- On a display-less host under `xvfb-run`, measure CPU at `--cvar vid_width 320 --cvar vid_height 180`.

**P3. The branch-specific scopes.** The default perf-run scenario is a spectated bot match, not a replay or a relay.
For the scopes in the table, run the scenario by hand on the release export with `cl_frameprofiler 1` and F11:
seeking and scrubbing a replay, `camera_director action`, the editor open, a relay with several viewers (mind the
memory rule), a `.dem` seek, and a render child. Check that each scope appears, is nested as listed, and stays
near zero when idle. Check also that `capture.shaders` and `capture.particles` appear in a render child's profiler
(capture-hardening item 7).

**P4. Mode panels and replay controls (2026-12-19).** Seen working in a window: a bot Race demo on `stormkeep`
(lap timer, checkpoint split) and a bot Assault demo on `techassault` (defender icon), both as replays and as
rendered clips; `demo_seek`, `demo_speed -1` and `camera_follow` typed as console lines. Still to look at: CTS with a
human run (bots did not join the CTS match tried), an Onslaught generator being destroyed and sought across, the
panels for a live remote spectator, the replay keys pressed by hand, and a relay host with an unfocused window.

---

## 10. Known limitations (documented; not bugs to file)

- **Not recorded:** `ClientInit`, warpzone state,
  the team-wide targeted notifications, `bprint` notices, and the followed player's accuracy table, view punch and
  view location. Onslaught control points and Assault objectives do show, through waypoints.
- **Bit-identical captures** hold only on the same machine and build. On another GPU, driver or OS, GPU particles,
  shading and animated surfaces may differ. A clip with client mods on is never promised identical. The sound mix
  has not been compared yet.
- **`.dem` captures are not promised bit-identical.** The client program's timing before the seek is discarded, not
  audited, and the legacy presentation's own clocks (sky scroll, model lerp) were not audited. The `action` shots
  over a `.dem` are the interactive camera stepped at the playhead, so their cuts depend on where playing started.
- **Relay seek visuals are not repeatable.** A relay viewer's client does not reseed the visual random streams on a
  seek (it has no demo header), so effects after a relay seek can differ from a local replay's.
- **Relay viewers of a paused replay** in another process do not get the loop keepalive. Loops die after 0.5 s and
  the visual clock does not freeze. While frozen, the sent game start is off by up to 0.5 s (only the displayed
  second is exact).
- **A local replay's bar draws no marker ticks** (only the relay bar does; a demo with match events shows its icons instead). `demo_bind` cannot edit a relay viewer's
  keys. `demo_bookmark` is not available during playback (no `.xgb` sidecar), and there is no F11 default bind.
- **Live capture is not offered** (owner decision: demos only). The capture ignores `--capture-rehearse` because it
  always rehearses, which roughly doubles render time.
- **Legacy:** no smooth rewind (negative speed is refused). There is no action camera on live connections to stock
  servers (owner decision). The `.dem` editor has no key strip or editor keys. A seek on a long recording can
  approach the 2 s budget until a post-signon checkpoint exists.
- **Private servers:** a must-play client can still end up observing through the game itself (idle-to-spectator, an
  LMS elimination). The spectator pool is sized at server start, so raising `sv_maxspectators` takes effect at the
  next map change. The uplink is authenticated but not encrypted.
- **Action camera:** live, the follow camera orbits with the server-controlled view angles. Every director view is
  treated as third person. It has not been tuned on real maps yet: note maps where it cuts badly.
- **Untested glue:** the Godot glue `ApplyReplayScores`, `DemoTapAfterScoreboard` and
  `ClientNet.ApplyReplayRebuildPacket` have no unit tests (R6 covers them by hand). A v3 demo whose score columns
  differ loses its scoreboard rather than showing a garbled one.
- **Match events:** demos recorded before 2026-12-21 have none. The first time the strip appears, its icons load
  from disk (a few ms, once per session; up to tens of ms in a Debug build on a software renderer). An Onslaught
  point lost with nobody credited shows with no player name.
