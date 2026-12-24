# Spec — Demo Replay & Spectator (rewindable)

Implements / extends [ADR-0005](../decisions/ADR-0005-custom-netcode.md) (custom netcode) and builds on
[`networking.md`](networking.md). Reference (DP/QC): `Base/darkplaces/cl_demo.c` (the engine `.dem`
record/playback), `qcsrc/server/demo` glue, `qcsrc/client/main.qc` + `view.qc` (chase/spectate cam,
`spectatee_status`), `qcsrc/menu/xonotic/dialog_media_demo.qc`.

> **Status:** ◐ core LANDED (2026-07-08, merge `f0d555e` on `feature/demo-merge` — this branch's implementation
> merged with PR #9's; see **§15** for what shipped, the confirmed forward direction, and the deliberate
> deviations from the sections below). Design approved (refined 2026-06-10: always-on auto-record by default on
> both client and server; menu = playback + video export). **Bookmarks** (press a key mid-match, review and clip
> that moment later) are designed in **§17**, added 2026-08-01, sequenced onto the §15 roadmap rather than as a
> new track. **Video capture** (the fixed-FPS "perfect" render-to-file) is a companion spec:
> [`video-capture.md`](video-capture.md). **Relay servers** (a private match server pushes its feed to a
> separate relay that spectators join) are designed in **§18**, added 2026-12-16 [T80]; the private-server half
> (join password, allowlist, spectator slots, redirect) and the uplink handshake codecs are implemented.

---

## 1. Goal

Record matches and play them back as a **rewindable, time-controllable replay** that the full game and menu
stack runs *on top of*. A viewer joins a replay as a **spectator** and can, at will:

- **Free-fly** anywhere through the recorded match (existing spectator free-flight).
- **Follow a player** — snap into that player's first-person view, or a 3rd-person chase cam; cycle targets.
- **Watch a director / action cam** — an auto-generated cinematic view that frames the action.

…with full **time control**: pause, slow-motion, fast-forward, smooth rewind, and instant seek (scrub).

### Non-goals (explicit)

- **No interaction with the recording.** Spectators never collide with, damage, or are blocked by recorded
  entities. This rules out the deterministic full-resim path; recorded entities are *kinematic, observation-only*.
- **No DP `.dem` FORMAT compatibility** (consistent with [ADR-0011](../decisions/ADR-0011-protocol-ecosystem-boundary.md)).
  XonoticGodot demos are their own format: this game neither writes `.dem` nor reads one into the native replay.
  *Amended 2026-12-16 (T81, owner decision):* the PLAYBACK FEATURES still apply to a DarkPlaces `.dem` played
  through legacy compatibility mode (its own client program on the QuakeC VM) — the time controls of §9 and the
  camera directors of §8, over a timeline of its own. See §19.
- **No in-match "rewind time" gameplay mechanic** — this is about replaying recordings, not rewinding live play.

---

## 2. The core idea: a replay is a listen server whose entities come from a demo

The play stack is already structured so this falls out cleanly:

- A **listen server** ([`NetGame`](../../game/net/NetGame.cs)) boots a `GameWorld` + `ServerNet` in-process and
  **self-connects a local `ClientNet`** to `127.0.0.1`. The client, renderer, HUD, scoreboard, and menus are
  **agnostic** to what produced the server's state — they just consume snapshots and predict/interpolate.
- `ServerNet.BroadcastSnapshots` → [`BuildEntitySet`](../../game/net/ServerNet.cs) is **content-blind**: it reads
  whatever entities are in the world and serializes them. It does not care whether a live sim or a demo put them there.
- **Free-flying spectators already exist** — the "T44 spectator free-flight" path
  ([`ServerNet.DriveObserverJoins`](../../game/net/ServerNet.cs), `PlayerPhysics.SpectatorControl`) gives observers
  `MOVETYPE_NOCLIP/FLY`, networked like any client.

So:

> **A replay = a listen server hosted in "replay mode," where the recorded match entities are injected from a
> demo each tick, and every human viewer joins as a free-flying spectator.**

Everything the user asked for — "game and menu code operating over top of a demo," spectators that move around,
follow players, and watch a director cam — is then either free (it's just a normal client) or a small, contained
addition (the camera modes and the time controls).

```
demo file ──► DemoPlayback (playhead, sample/seek)
                    │  inject recorded NetEntityState set + event streams each tick
                    ▼
            GameWorld (replay mode: match rules inert, map loaded)
              └─ viewers = live free-flying OBSERVERS (existing spectator sim)
                    │
                    ▼
            ServerNet.BroadcastSnapshots  ──(recorded entities + nothing else)──►  every viewer
                    │
                    ▼
            normal ClientNet / ClientWorld / HUD / menu   (+ SpectatorCamera + ReplayControlBar)
```

### Record server-side, not in-eye

A DP-style **client** demo only captures one player's PVS — fly behind them in a replay and there is nothing
there. We record on the **server**, which holds the full authoritative entity set every tick
([`ServerNet.BuildEntitySet`](../../game/net/ServerNet.cs) builds exactly the `Dictionary<int, NetEntityState>`
we need). This is omniscient and lossless → free-cam spectating works everywhere. It also matches the existing
[`DemoControl`](../../src/XonoticGodot.Server/DemoControl.cs) scaffold (`sv_autodemo`), which already decides
*when/which* to record and hands the byte-writing to a host hook that this spec finally supplies.

---

## 3. The two-clock time model (the heart of slow-mo / pause / rewind)

Time controls are clean **only if** the recorded match and the live spectator are on *separate clocks*:

| Clock | Advances by | Drives |
|---|---|---|
| **Sim / snapshot clock** (`GameWorld.Time`) | `realDelta` (always real time) | spectator movement, snapshot timestamps, client interpolation |
| **Demo playhead** (`t_demo`) | `realDelta × speed` (scaled), or set directly on seek | which recorded frame the injected entities show |

Because snapshot **timestamps** always advance at real time while the injected entity **content** advances at the
playhead rate, the existing client-side snapshot interpolation renders the result correctly with no special cases:

- **Pause** (`speed = 0`): playhead frozen → recorded entities hold still; timestamps keep flowing so the stream
  stays alive and **spectators keep flying smoothly** through a frozen scene (the Overwatch-replay feel).
- **Slow-mo** (`speed = 0.25/0.5`): recorded positions change in small steps between snapshots → smooth slow motion.
- **Fast-forward** (`speed = 2/4`): playhead crosses several recorded ticks per snapshot → still interpolated smoothly.
- **Smooth rewind** (`speed = -1`): playhead decreases → injected positions move backward by normal per-tick deltas
  → the client interpolates smooth reverse motion. No seek needed.
- **Instant seek / scrub** (playhead jumps): set `t_demo` directly; flag every injected entity `Teleported`
  (existing `NetEntityFlags.Teleported`) so the client snaps instead of lerping across the discontinuity, and reset
  transient client FX (below).

The viewer's own spectator body is **never part of the demo**, so rewinding the match does not rewind the camera —
exactly the desired behavior.

---

## 4. Recording

### Always-on by default — client *and* server (refined 2026-06-10)

Recording is **on by default** on both sides, each gated by a single cvar so it can be turned off:

- **Server** (`sv_autodemo`, default **1**) records the **omniscient full-state** demo for the whole match (the
  source of free-cam replay) and **finalizes the `.xgd` to disk at every match boundary** — match end, level change,
  `map`/`restart`, or shutdown — then opens the next one. This is the existing
  [`DemoControl`](../../src/XonoticGodot.Server/DemoControl.cs) `OnMatchStart`/`OnMatchEnd` lifecycle, now with the
  recorder backend wired and the default flipped on.
- **Client** (`cl_autodemo`, default **1**) records the **stream it receives** and finalizes **when the session
  ends** — match end, disconnect, or quit. A client demo holds only what the server networked to that one viewer
  (**PVS-limited** — entities the server culled from that viewer for anti-cheat were never sent, so they are simply
  absent from the file). It still supports **every** view mode on playback (free-cam, follow others, director,
  scripted cinematics) — the data is just **incomplete**: entities outside the recording player's PVS pop in/out as
  they entered/left view, and following a player who was culled shows nothing while they were hidden. The menu flags
  a client demo as PVS-limited so the viewer knows (§8); the **server** demo is the lossless, all-players source.
  Both use the **same `.xgd` format and `DemoRecorder`** — the only difference is the data source (the client taps
  its decoded per-snapshot entity set instead of `ServerNet`'s `_entityScratch`).

> **Deliberate deviation from Base defaults.** DP ships `sv_autodemo 0` / `cl_autodemo 0`. We default **both to 1** as
> a product decision (always have the replay), *not* a parity bug — flag it as intentional in the port headers so the
> fidelity audit doesn't "correct" it. Disabling is a one-cvar opt-out.

Finalize-at-boundary keeps each file a single coherent match and bounds its size; a crash loses only the in-progress
match (mitigable later by periodically flushing the keyframe index).

### Where it hooks

`ServerNet.Tick` already, per frame: `_world.Frame()` → `BuildEntitySet` → `BroadcastSnapshots` →
`FlushEventBundles`. The recorder taps the data that is *already assembled*:

- the per-tick entity set `_entityScratch` (`Dictionary<int, NetEntityState>`),
- the captured event queues `_effectQueue`, `_soundQueue`, `_notifyQueue`,
- the score/score-info blocks and movevars,
- plus header facts (map, gametype, tick rate, build-parity, player roster).

`ServerNet` exposes a single optional sink:

```csharp
public IDemoSink? DemoSink { get; set; }   // null = not recording
// called once per tick, right after BuildEntitySet, before the per-client encode:
DemoSink?.RecordTick(now, _entityScratch, _effectQueue, _soundQueue, _notifyQueue,
                     _scoreRows, _scoreTeams, scoreVersion, _moveVars, moveVarsHash);
```

`DemoRecorder : IDemoSink` (in `XonoticGodot.Server`) owns the file writer and the keyframe cadence.
[`DemoControl`](../../src/XonoticGodot.Server/DemoControl.cs)'s `StartRecording`/`StopRecording` actions get wired
by the host to construct/dispose a `DemoRecorder` and attach it as `ServerNet.DemoSink` (closing the
"host wires to the engine recorder" TODO that file documents).

### What is captured each tick

A frame is either a **keyframe** (full entity set + full block state) or a **delta** (only changed entities, via
the existing [`EntityStateCodec`](../../src/XonoticGodot.Net/NetEntity.cs) / `SnapshotDelta`), plus the event lists
for that tick. Keyframe cadence: every `demo_keyframe_interval` ticks (default ~2 s @ 72 Hz = every 144 ticks) and
always on frame 0 and on any tick where the recorder is told the world reset (map/round change).

---

## 5. File format

Self-contained, versioned, seekable. Reuse the existing wire codecs (`BitWriter`/`BitReader`, `EntityStateCodec`,
`SoundWire`, the score blocks) so there is *one* serialization to maintain.

```
Header
  magic "XGDM" + formatVersion
  buildParity (NetProtocol.BuildParity at record time — playback rejects a mismatch)
  tickRate, mapName, gametype, startWallclock (passed in; scripts can't read the clock)
  player roster: [netId, name, team, modelName, colormap]   (for the spectate target list + scoreboard seed)
  durationTicks, keyframeInterval
Frame stream  (one record per recorded tick)
  tick (uint), serverTime (float), isKeyframe (bool)
  entitySection : keyframe → full NetEntityState set ; delta → SnapshotDelta vs previous frame
  events        : effects[] (EFF_NET bodies) ; sounds[] (SoundWire) ; notifications[]
  blocks        : scoreboard/scoreinfo/movevars — only when changed (same "send bool" pattern as the snapshot)
Trailer / index
  keyframe index: [tick → byte offset]   (O(log n) seek)
  loop-sound index: derived start/stop intervals per (sourceNetId, channel)  (see §7)
  marker index (v3): automatic moments + user bookmarks  (see §15 and §17)
```

**As implemented — format v3 (T78, 2026-12-16).** The authoritative layout is the comment on
`src/VortexArena.Net/Demo/DemoFormat.cs`; this is its summary. `DemoFormat.FormatVersion = 3`; the reader also
takes **v2** (`MinReadableVersion = 2`, owner decision 2026-12-16), which plays with reduced features: no
scoreboard, timer, view angles, markers or recorded chat, and loops are rebuilt from the keepalive window instead
of the index (below). A version above 3 is refused with "needs a newer build".

```
Header (fixed part unchanged from v2: magic, version, buildParity, tickRate, keyframeInterval, the three Finish
        patch fields, startWallclock), then ushort blobLength + blob:
  string mapName, string gametype, byte rosterCount × roster entry
  v3: byte demoKind (0 Server, 1 Client), int recorderNetId (-1 = server demo), string mapHash (hex SHA-256)
Frame stream: byte type, uint tick, float serverTime, int length, payload — per tick in this order:
  1 Keyframe / 2 Snapshot   entity set (unchanged)
  6 ViewAngles (v3)         byte flags (bit0 full set), ushort n × (ushort netId, ushort pitch16, ushort yaw16)
                            full set after every keyframe, then only players whose 16-bit angles changed
  5 State (v3)              byte channel + block bytes; channels: 1 ScoreInfo, 2 Scoreboard (no per-viewer
                            item tally), 3 MatchState (the packet; game start at byte 1, rebased on playback),
                            4 RadarLinks (body after the sequence). Written on change, re-emitted after every
                            keyframe, so "latest at or before T" is the state at T and a seek needs no backward scan.
                            Added within v3 (recorder gaps, 2026-12-17; an older v3 reader drops them as unknown):
                            5 GametypeStatus (the mode HUD block, spectator's view), 6 ItemsTime (the packet),
                            7 Waypoints (the packet body after control + sequence, spectator rule set; its sample
                            time is 0 unless a sprite pings, so a static set dedups), 8 MapVote
                            (the packet, own vote -1), 9 PlayerView — KEYED: ushort recorded netId + the HUD a
                            follower sees (health, armor, weapon, respawn time, pressed keys, `OwnerWeaponRings`,
                            `OwnerInventory`); one block per player, sticky per key, a 2-byte id alone = left
  3 Event                   raw wire packet (unchanged); v3 adds FireballBlast (28) and chat as ServerPrint (16)
  7 MatchEvent (2026-12-21) one match event at the tick it happened (DemoMatchEvent): byte kind (MatchEventKind,
                            append-only), ushort actor, ushort other (recorded net ids, 0 = nobody), byte actorTeam,
                            byte otherTeam, byte objectType, byte objectTeam, string detail (≤ 48 chars: weapon, item,
                            time, reason). An older reader skips the frame; a relay forwards it (same-build gate)
Trailer (at indexOffset): "XGDX" keyframe index, then the v2 final roster, then (v3) "XGDT" ushort sectionCount ×
  (ushort id, uint length, bytes) — unknown ids skipped by length, a torn section dropped, a section longer than
  64 MiB (DemoFormat.MaxSectionBytes) skipped unread, never an error:
  1 Markers    uint n × (uint id, uint tick, byte source, byte kind, string label, int authorNetId,
               float pre, float post)                                        — §17.3's DemoMarker record
  2 LoopIndex  uint n × (ushort sourceNetId, sbyte channel, string sample, float volume, float attenuation,
               float originXYZ, float start, float end)                       — §7
  3 Assets     string mapName, string mapHash, ushort n × string model, ushort n × string sound   — §15 item 6
  4 MatchEvents (2026-12-21) uint n × (uint tick + the MatchEvent payload): every type-7 frame, so opening a
               replay lists them without a scan; a file cut before its trailer is scanned once at open instead
```

**Recorded state blocks are untrusted input** (review, 2026-12-16): the score blocks are spliced into every snapshot
and the clock and radar blocks are sent as whole packets, so playback checks each block against its channel's exact
structure (`DemoStateIndex.IsWellFormed`: the shared `ScoreInfoBlock`/`ScoreboardBlock`/`MatchStateWire` layouts,
the radar graph's count × 18 bytes, a MatchState that starts with its own control byte) and drops a block that fails
(the previous one stands). The MatchState and RadarLinks layouts are shared types (`MatchStateWire`,
`DemoStateIndex.WriteRadarLinksHeader`) used by the live send, the client and the demo alike, so the game-start
offset the rebase patches and the header the recording slices off are tested, not commented.
The recorder-gap channels follow the same rule (`DemoLiveState.IsWellFormed`: exact layouts, finite floats, the
packet's own control byte, item tier ≤ 2, a PlayerView of exactly its fixed length with a nonzero id), and a
channel above 9 (a newer build's) is skipped with one log line.

**Recorder-gap state on playback** (2026-12-17, `ServerNet.DemoLive.cs`). Player ids inside GametypeStatus
(CA/FT eliminated, Survival hunters/eliminated, Keepaway/NexBall carrier) and the attached-damage target inside
recorded effect bundles are remapped into the replay id space; absolute times (item respawns, the waypoint sample
time, the ballot's sample time and deadline, the attached-damage stamp, the followed player's respawn time) are
rebased by the same offset the entities use (`IReplayStateSource.ReplayClockOffset`). The replay host sends each
viewer the state at its own playhead (the shared playback, or a relay viewer's DVR), gated per viewer on the
playback's identity and the block's version, so a seek or a DVR jump resends (rules: `ReplayLiveSend`, tested in
`DemoRecorderGapsHostTests`). In a replay the inert replay world's own item table, sprites, ballot and mode block
never go out (its items are never picked up, its flags sit at base): a demo without the channels shows none. Before
the first recorded block, a viewer who was shown one gets the packet that takes it down, once: an empty item table
(tier 0), an empty sprite set, a hidden ballot, and for the mode HUD the one-byte `Kind.None` block
(`GametypeStatusBlock.WriteCleared`; every client has always read exactly that byte and returned null, so older
clients stay aligned and keep their last block, while this build's clears it). **Following:** the owner block of a
replay viewer carries the followed recorded player's HUD (`ReplayFollowView.Select`). The viewer picks with
`NetControl.ReplayFollow` (42, 3 bytes: ushort replay id or 0, flags bit0 "owned"; no ProtocolVersion bump, like
ReplayChat 41). A relay or remote viewer's follow is the host's (`camera_follow prev|<id>`, +attack / +attack2
cycle / stop on the host, as live): its owner block also names the player as the spectatee, so the client renders
it as a live spectator would. A local replay's spectator camera owns its follow (sent as owned): the spectatee field
stays "observing", so the crosshair, name tags and movement keep treating the camera as the free observer it is, and
the client binds its HUD to the networked owner stats while the camera follows (`NetGame.LocalReplayHudFollowId`; a
local replay is a listen host, whose HUD otherwise reads the replay world's own observer `Player`). Attached damage is
recorded on the omniscient set and is a transient: a seek clears it, never replays it.

**Size of the per-player HUD** (channel 9): a block is 85 bytes plus the frame header. A held Vortex charge, Arc heat,
jetpack fuel and pressed keys change on almost every tick, so `DemoPlayerViewRecorder` writes a block whose only
changes are in those fields at most every 50 ms (20 Hz, smooth for a bar and a key cluster); any other change
(health, armor, weapon, ammo, owned weapons, respawn, clip, Hagar load, mines) is written on its tick, and the
settled value always lands. Worst case about 2 KB/s per constantly charging player, a few hundred bytes per minute
for one who is not. Who left is tracked across sink changes (a recorder starting beside the relay uplink builds a
new fan-out object), so a leave on that tick is still tombstoned in the uplink.

**Older readers meeting a new recording** (pre-2026-12-17 builds, a demo player or a relay): their
`DemoStateIndex.IsWellFormed` has no case for channels 5–9, so they drop those blocks and play on without the panels.
Attached damage is the one addition they do not drop: it rides the effect bundle they already forward, so they pass
it through unpatched, with the target in the recording's id space and the stamp on the recording's clock. The record
stays well formed; the viewer's client holds such a hit until its own server time reaches the stamp or the hit's
lifetime runs out (`cl_damageeffect_lifetime_max`, 6 s by default), and drops it when the id names no player model
in its world (`AttachedDamageEffects`). The recording's player ids sit below the replay id range, where a replay
world has only its own observers, which draw no model, so the expected result on an older reader is no damage
effects at all, not misattributed ones. This is reasoned from the older client code, not run: the test suite has no
older build to play a new file through.

**Replay match clock.** The rebased game start follows the clock offset, which slides every tick while paused or
slowed. `ReplayMatchClockGate` decides the resends: while frozen (paused, rewinding, at the end) one every 0.4 s
with the game start biased so the viewer's elapsed time sits mid-second (the displayed seconds stay right between
resends, and never flicker at a boundary); while running, changes and jumps at once, slow-motion drift at most every
0.25 s, and the 1 s heartbeat.

Everything in the header and the trailer is plain container data (§16 rule 1): ids, ticks, names, hashes. The
wire-dependent payloads (entity deltas, event packets, state blocks) stay in the frame stream. Size: view angles
cost about 6 bytes per player per tick in which a player turns, roughly 0.4 MB per player per 10 minutes of
constant aiming; score and clock blocks are a few hundred bytes per change.

Notes:
- **ID namespacing.** Recorded entity ids live in their original match's id space. The replay assigns *its own*
  small ids to live spectators (1..N). Offset recorded ids into a high range (mirroring `EntityNetBase`) at
  inject time, or store an explicit remap in the header, so the two spaces never collide.
- **Pure & testable.** `DemoFormat` (read/write) lives in `XonoticGodot.Net` with no Godot dependency, so a
  headless round-trip test (record set → write → read → re-derive set) can assert byte-exactness.
- **Streaming, not all-in-RAM.** Keep the keyframe index in memory; read frames from disk on demand. A 10-minute
  match at 72 Hz is ~43k frames; full-RAM keyframes-every-tick would be hundreds of MB, hence keyframe+delta + the
  on-disk index.

---

## 6. Playback authority

`DemoPlayback` (in `XonoticGodot.Server`, logic-only where possible) owns:

- the loaded `DemoFormat` reader + keyframe index,
- the playhead `t_demo` and `speed`,
- a reconstructed **current entity set** (`Dictionary<int, NetEntityState>`) at the playhead,
- the event window bookkeeping.

It plugs into `ServerNet` through one hook that **replaces** the live entity scan (in replay mode there are no
match players — all humans are observers, and observers are intentionally skipped by `BuildEntitySet`, so the
recorded set is the *only* source of networked entities):

```csharp
public IReplayEntitySource? ReplaySource { get; set; }  // when set, BuildEntitySet uses this instead of the world scan
```

Per tick the replay host:
1. advances `t_demo += realDelta * speed` (clamped to `[0, duration]`), or applies a pending seek;
2. `DemoPlayback.SampleAt(t_demo)` reconstructs the entity set (nearest keyframe ≤ tick, replay deltas forward);
3. flags `Teleported` on all entities **if** this was a seek/backward jump beyond the per-tick threshold;
4. `BuildEntitySet` reads that set; `BroadcastSnapshots` ships it; the recorded **events** for the crossed window
   are re-emitted (see §7).

### GameWorld in replay mode

Boot a normal `GameWorld` (we want the map, services, entity table, and the spectator movement step) but with a
`ReplayMode` flag that makes the match logic inert in `StartFrame`/`EndFrame` (no rounds, voting, rules,
respawn, damage, intermission) while **keeping** the per-client movement step so observers still fly. Recorded
state arrives via injection, not simulation, so nothing fights it. (Alternative considered: a bespoke
`ReplayWorld` implementing `ServerNet`'s surface — rejected as more invasive than a mode flag.)

---

## 7. Events across time control (the genuinely tricky part)

Effects, sounds, and notifications are fire-and-forget — there is no "un-fire." They must be driven off the
**playhead**, not blindly replayed:

- **Forward (any speed > 0):** emit each recorded event whose tick falls in `(t_prev, t_now]`. At fast speed the
  window is wider; that's fine.
- **Backward / paused:** emit nothing (don't re-fire crossed events).
- **On seek (jump):** clear all transient client state — active particles, decals, gibs, shell casings,
  one-shot sounds — then resume forward emission from the new playhead.
- **Looping sounds** (Arc beam, vehicle engines — `SoundWire` loop/stop) need reconstruction after a seek:
  a loop is active at `T` iff its last `start ≤ T` with no `stop` in `(start, T]`. The trailer's **loop-sound
  index** lets `DemoPlayback` compute the active loop set at any `T` and tell the client to (re)start exactly
  those — closing the only event class that isn't naturally stateless.

Client side, `ClientWorld`/`EffectSystem`/sound pools gain a `ClearTransients()` entry the replay host calls on seek.

**Implemented (T76, 2026-12-16).** Every discontinuity (seek, backward `demo_step`, smooth-rewind start and
settle) is a numbered `ReplayDiscontinuity` on `IReplayTimeline` (`src/VortexArena.Net/Replay/`). `DemoPlayback`
queues it into the recorded event stream as a reliable `NetControl.ReplayDiscontinuity` marker
(`ReplayDiscontinuityWire`), so a remote relay viewer gets it exactly like the in-process listen-server viewer.
The marker carries the notification packets of `(target − demo_seek_rebuild_window, target]` (default −1:
cover the HUD's hold and fade, at least 13 s; 0 disables rebuilding) with
their ages; the viewer (`ReplayPresentationReset` → `NetGame.Replay.cs`) clears transients (`ClientWorld`,
`EffectSystem` + decals/gibs/casings/particles, beams, both sound paths, kill feed, centerprints, announcer queue,
damage numbers), cuts the spectator camera on seek/step, then re-applies the notifications silently and
backdated.

**Loops and chat (T78, 2026-12-16).** The loops active at the new playhead ride the same marker as its LAST rebuild
record: one SoundBundle of loop records (ids remapped), from the v3 loop-sound index (`DemoLoopIndex`, intervals per
(source, channel); a loop ends at its stop record, at a different sample on its key, or 0.5 s after its last
keepalive — the viewer's own auto-stop). A v2 or crash-truncated demo has no index, and playback folds the sound
records of `(T − 0.5 s, T]` instead, which gives the same set because a live server re-emits an active loop every
tick. The viewer dispatches only the loop records of that bundle, so a paused frame after a seek has its loops, and
keeps them: a loop's keepalive clock ages at `DemoPlayback.LoopKeepaliveScale` (`ClientRenderTime.LoopKeepaliveScale`,
0 while paused or rewinding, the speed in forward play, 1 at the end of the recording) instead of wall-clock time,
because a paused replay sends no recorded keepalives. Live play (slowmo included) keeps the real-time 0.5 s timeout.
Recorded chat (format v3) also rides the rebuild, over its own window — `con_chattime` (30 s by default;
`DemoPlayback.ChatRebuildSeconds`, 0 = "forever" capped at 120 s), the time a line stays on screen, not the 5 s
notification window — re-tagged
`NetControl.ReplayChat` (41) so the chat panel clears and rebuilds only recorded lines (`ChatPanel.ClearRecorded`,
`AddLine(text, age, recorded)`, store in the Godot-free `ChatLineLog`); the replay session's own prints survive a
seek.

**Seeded visuals (T65, 2026-12-17).** After the clear, the viewer reseeds the client's visual random streams from
the demo and the instant landed on (`ReplayVisualSeeding`, `VisualSeed.ForDiscontinuity`; `demo_visual_seed`,
default 1), so the gibs, sparks, casings and decals spawned after a seek are the same every time that instant is
sought. What was already on screen is cleared, not reproduced. Details and the capture's own seeding:
[`video-capture.md`](video-capture.md) §11.7.

---

## 8. Spectator camera modes (client-side)

All three modes are **purely client-side** view selection over the same networked entity stream — no server
involvement, so each viewer chooses independently. A `SpectatorCamera` (in `game/client`) holds the mode and
produces the camera pose each frame; `NetGame._Process` uses it instead of the predicted first-person eye when in
replay.

```csharp
enum SpectatorMode { FreeFly, Follow, Director }
```

### Perspective availability — server demo vs client demo (and during capture)

- **Server demo (lossless).** The omniscient full-state recording. **Pick the starting perspective** when the
  replay opens (default: Director) and **switch freely while watching** — FreeFly anywhere, Follow/cycle any player
  (1st-person or chase), Director, or a scripted cinematic. Every entity is present at every tick.
- **Client demo (PVS-limited — same modes, incomplete data).** A client demo holds only the recording player's own
  PVS stream, but it is **not locked** — all the same view modes are available (free-cam, follow others, director,
  scripted cinematics). The caveat is **completeness, not capability**: entities the server culled from that viewer
  (anti-cheat PVS culling) were never networked, so they are absent — a free-cam may fly through areas with missing
  players/projectiles, and following a culled player shows nothing until they re-enter the recorder's PVS. The menu
  and the replay both surface a **non-blocking "PVS-limited — data may be incomplete" warning** for a client demo so
  the viewer understands the gaps; nothing is disabled. (The recording player's own first-person remains the most
  complete viewpoint, since that's the PVS the file was built around.)
- **During video capture (either demo).** The perspective is **fixed at capture start** and the recording follows it
  for the whole render — there is **no interactive switching mid-capture** (a capture run has no live input; see
  [`video-capture.md`](video-capture.md) §3). You choose the perspective (Director / Follow a chosen player /
  first-person of a target / a scripted cinematic) when you start the capture; it holds for the duration. A
  client-demo capture works with any view too, under the same incompleteness caveat.

1. **FreeFly** — the existing observer free-flight. Camera = the predicted observer eye (the viewer's own live
   spectator body). Nothing new beyond confirming the client predicts the `MOVETYPE_FLY` observer path (see §11).
2. **Follow** — pick a recorded player net id; camera tracks that entity's interpolated origin.
   - **First-person:** eye at the target's origin + eye height, oriented by the target's **view angles**.
   - **Chase (3rd-person):** reuse [`FirstPersonView`](../../game/client/FirstPersonView.cs)'s existing chase-cam.
   - Cycle target with attack/jump edges (QC spectate next/prev); a target list comes from the demo header roster.
   - **Fidelity note:** faithful first-person needs the target's *view* pitch, not just body yaw. Record each
     player's view angles explicitly in the demo (a small per-player field) rather than relying on the networked
     body `Angles`.
3. **Director / action cam** — an auto-cam that frames the action:
   - **Subject scoring** from the entity + event streams: recent kill participants, flag/key carriers, clustered
     combatants, high-speed movement. Highest score wins the shot; switch on major events (kills, captures) with a
     minimum dwell time to avoid thrashing.
   - **Shot framing:** orbit / tracking / over-the-shoulder presets with smoothed (critically-damped) moves and
     a short look-ahead, picking angles that keep the subject and the action in frame and roughly collision-aware.
   - Self-contained: consumes the same data the HUD does; no new netcode.

*Legacy recordings (T81):* the same `cl_camera_director` / `camera_director` drive the view of a DarkPlaces
`.dem`; the director's pose replaces the client program's view at the renderer, with the HUD and the viewmodel
hidden (§19.4).

### Camera core (T77, 2026-12-16)

The shared foundation every camera mode plugs into: the refactored FreeFly/Follow below, camera paths (T75,
`cinematic-playback-scripts.md`), the action camera (T79), the legacy `.dem` renderer override (T81) and a future
WASM mod camera API. Pure contracts are Godot-free in `src/VortexArena.Net/Camera/` (tested in
`tests/VortexArena.Tests/CameraCoreTests.cs`); the Godot shell is `game/client/CameraDirectorHost.cs`, wired by
`game/net/NetGame.Camera.cs`.

**Poses are Quake space.** `ViewPose` = origin (map units), view angles (pitch, yaw, roll; positive pitch looks
down, the makevectors convention), and an optional fov in the `fov` cvar's unit (horizontal at 4:3; `0` = use the
viewer's). The axis swap to Godot happens once, in the host (`GetGodotBasis` = columns right, up, −forward, the
FirstPersonView construction). Orientation blends as a quaternion slerp, never an Euler lerp.

| Type | Role |
|---|---|
| `ICameraDirector` | `Name`, `IsTimePure`, `IsFirstPerson` (explicit per director: its poses sit at the followed entity's eye, so the viewmodel/reticle stay attached and that body stays hidden; FreeFly and Follow say false), `Enter(ctx, fromPose)`, `Exit()`, `Evaluate(in CameraContext) → ViewPose?` (null = no opinion, host holds), `WantsCut` (this pose is a deliberate discontinuity), `OnTimelineDiscontinuity()` (the replay timeline jumped; do not smooth or grace across it — no-op for a time-pure director). |
| `CameraContext` | `Time` (the ENTITY render clock, `ClientNet.RemoteRenderTime` — the time remote models are drawn at and the sampler interpolates at; not NetGame's `_renderClock`, which runs about a snapshot behind it; on a replay it follows the playhead), `Dt` (real frame delta, for interactive smoothing only), `Sampler`, `World`, `FollowedId` (host-owned "who we watch"; the live spectatee on a server, the F-cycled player in a replay), `Input`. |
| `IEntitySampler` | `GetEntities(list)` (ascending ids; kind, team, dead) and `TrySample(id, time) → EntityPose` (origin, body angles, and `ViewAngles` only when truly known — the live spectatee, and since T78 every recorded player of a v3 replay: `ClientNetEntitySource.RecordedViewAngles` → `DemoPlayback.TryGetViewAngles`, blended between ticks). False = "not here now", never "gone for good". `IsTimeAddressable`: true only when any time answers correctly (a demo-frame sampler, test fakes); the live `InterpolatedEntitySampler` is false — it holds two snapshots per entity and clamps a time outside them to the nearest. |
| `IWorldQuery` | World-only `TraceLine`/`TraceBox` (warpzone-aware: the result carries `ZonesCrossed` and the start→end portal transform), `PointContents`, and PVS: `HasPvs`, `LeafAt`, `ClusterAt`, `ClustersVisible`, `PointsPotentiallyVisible`. Without PVS (`.vmap`, unvised BSP) leaf/cluster read −1 and visibility reads true, so a room heuristic falls back to traces. |
| `CameraDirectorCore` | The host's decisions, Godot-free: registry, active director, Cut vs Blend(seconds) transitions (blend = the outgoing pose frozen, cross-faded with smoothstep into the incoming director's live pose; a `WantsCut` cancels it), `HostFrame` (one host frame: take-over seed + cut, switch blend, release-when-idle), `ResolveDirector` (an unknown name falls back to the context default, warned once), `ApplyExternalFollow` (the live spectatee; a drop to 0 clears it), `SetPose` (external placement: re-enters the director from there; a cut), the shared `FollowedId`, `PresentingFirstPerson` / `DetachedFromEye` (the live seam's eye attachments), `NotifyTimelineDiscontinuity()` (inbound from the replay core) and a presentation-only `Cut` event — **never** wired to `ClearTransients()` (see the boundary below). |
| `ChasePlacement` | The traced pull-back (QC `View_EventChase` box `-12 -12 -8`/`12 12 8`, StartSolid line fallback) shared with the live `ChaseCamera`; through a warpzone it lands on the far side with the view carried through the portal transform. |
| `TraceWorldQuery`, `InterpolatedEntitySampler` | The adapters: collision world + `BspPvs` + warpzones (all providers read per call, so a map change is seen), and the client's interpolated entity table (`ClientNetEntitySource` over `ClientNet`; identical for a replay host, a live connection and a relay viewer). |

**Purity.** `IsTimePure` = `Evaluate` depends only on (`ctx.Time`, sampler, world) — no `Dt`, no input, no state
carried across frames — so it is seek-safe and deterministic under capture. This is the cinematic spec's
`EvaluateAt(t_demo, IEntitySampler)` contract; a scripted capture must refuse a director that is not time-pure
AND a sampler that is not time-addressable (`CameraDirectorCore.CanEvaluateDeterministically`). FreeFly and Follow
are interactive and say so. **T75 therefore needs a demo-time-addressable sampler** (one that seeks the replay's
recorded frames); the live interpolation adapter only answers for "now". *(Done 2026-12-17, T75:
`DemoTimeEntitySampler` reads a private `DemoPlayback` over the same file, caches per recorded tick, blends between
ticks as the replay host does, and carries the v3 view angles; `DemoPlayback.DemoSecondsAtReplayTime` maps the
render clock back to demo time. See cinematic-playback-scripts.md §13.)*

**Refactored modes.** FreeFly and Follow are now `FreeFlyDirector`/`FollowDirector`; `SpectatorCamera` is only the
replay's input source and render target (mouse look, movement binds, clicks cycle `FollowedId`, F is free flight). Behaviour is unchanged
except: Follow samples at `ctx.Time`, the entity render clock the renderer draws at (numerically the
`LatestServerTime` the old code hard-coded — the director no longer hard-codes a clock, and `ClientEntityView` reads
the same `RemoteRenderTime` property);
it places the camera with the traced pull-back (warpzone-aware) instead of floating through walls; a lost target is
held at its last spot and re-acquired when it returns, instead of dropping to FreeFly for good; and a target jump
(seek, teleporter) cuts instead of gliding through the level.

**Follow re-acquire grace.** A target that drops out for a frame or two (a PVS edge, a packet gap) must not cut.
While it is missing the camera holds the last pose (mouse orbit still works). If the SAME id returns within
`cl_camera_follow_grace` seconds (default 0.5, real frame time, `FollowDirector.ReacquireGrace`), Follow re-attaches
with its ordinary damped glide and no cut. It cuts only when the gap exceeded the grace, when a replay timeline
discontinuity happened since the last sample (`OnTimelineDiscontinuity`: a target that vanished because of a seek
did not blink out), or when the return is out of reach (the teleport test, its allowance widened by the gap:
`256 + 3000·gap` qu). A DIFFERENT target (F, or the server changing the spectatee) is snapped onto by the director
without `WantsCut`, because `FollowedId` only changes through the host, which presents the change as its own 0.3 s
blend; a `WantsCut` there would cancel that glide. `0` = every re-acquire cuts (the previous behaviour).

**Replay/camera boundary (T76 ↔ T77).** Two different discontinuities, two signals, one direction:

| Signal | Raised by | Means | Consumers |
|---|---|---|---|
| Replay timeline discontinuity (seek, backward step) | the replay core (T76, its discontinuity marker) | the WORLD jumped: effects, sounds and feeds from the old instant are wrong | replay `ClearTransients()` + rebuild window; then `CameraDirectorHost.TimelineDiscontinuity()` → `CameraDirectorCore.NotifyTimelineDiscontinuity()` → the active director |
| Camera cut (`CameraDirectorCore.Cut`, `CutThisFrame`) | the camera core: director switch from the game camera, `WantsCut`, `SetPose` | the VIEWPOINT jumped; the timeline runs straight on | presentation state only (motion-blur history, exposure, shake, HUD crossfades) |

A camera cut **never** triggers `ClearTransients()`: wiping effects because the viewer changed seats would erase a
rocket mid-flight and desynchronise "same picture after any seek". The replay core may cause a camera cut (through
the director it notifies), never the reverse. `CameraCoreTests.Camera_Cut_Is_Never_Wired_To_Replay_ClearTransients`
fails the build if a source file subscribes a camera `Cut` and calls `ClearTransients` together. Since the merge
into `feature-demo-merge` (2026-12-16), `ReplayPresentationSink.CameraCut()` (seek/step only, per
`ReplayDiscontinuityPolicy.CutsCamera`) calls `_cameraHost.TimelineDiscontinuity()`; the old
`SpectatorCamera.Cut()` is gone. Its 0.25 s snap hold lives on as `FollowDirector.CutHoldSeconds`: after a
discontinuity Follow sits on its goal without gliding for that long, because the marker can arrive a snapshot
before the target's post-seek pose, and a late jump shorter than the teleport test would otherwise glide through
walls (a late jump over `TeleportDistance` inside the hold is also flagged `WantsCut`).

**One render clock.** `CameraContext.Time` is not chosen by the host: NetGame wires `Clock = () => sampler.RenderTime`,
which is `IInterpolatedEntitySource.RenderTime` = `ClientNet.RemoteRenderTime`, the property `ClientEntityView`
draws remote models at. `CameraRenderClockGuardTests` pins both halves (the adapter behaviour, and the game sources
reading that one property with no `_renderClock`/`LatestServerTime` in the camera path).

**Selection.** `cl_camera_director <name>` (empty = context default) and `camera_director [name|list|none]`.
Replay default: Follow while a target is picked, else FreeFly. Live (a normal server or a relay): a director drives
the game camera only while the local client is observing or following someone, never a playing client's own eye,
never over `--observe` or the editor ortho view; when the director has no opinion the view goes back to
FirstPersonView. While a director drives, its `IsFirstPerson` declaration decides whether everything tied to the
first-person eye (viewmodel, porto preview, reticle, hook-rope gun origin, shownames' chase arm, the hidden spectatee
body) stays attached (`NetGame.CameraDetachedFromEye` = `CameraDirectorCore.DetachedFromEye`); a third-person
director, or any director mid-blend, detaches it. No director is assumed to be third person.
When the server stops the follow (spectatee back to 0) the host clears the follow target it was given. The
action camera (T79, below) is the first shipped director on that live path.

**Known gaps.** The live `ChaseCamera` (the player's own death/vehicle cam) still traces without warpzone recursion
— routed through `ChasePlacement` byte-identically, gap documented on `ChaseCamera.LivePlainWorld`. The replay camera
keeps the Camera3D default fov (a pose without fov does not touch it), as before; live director poses use the `fov`
cvar. Host frame cost is the `camhost` profiler line. The mod entity record (`NetGame.ModEntity`, read by
`ReadState(Entity)`) still samples remote entities at `_renderClock`, not `RemoteRenderTime`, so a mod sees players
about a snapshot behind where they are drawn — outside the camera path, left for the mod API review below.

### Action camera (T79, 2026-12-17)

`ActionCamDirector` (`src/VortexArena.Net/Camera/ActionCamDirector.cs`, rooms in `ActionCamRooms.cs`, tunables in
`ActionCamSettings.cs`; tests `tests/VortexArena.Tests/Camera/ActionCamTests.cs` over an exact box world) is the
"Director / action cam" of the list above, scoped by the owner to ONE subject: a third-person camera that sets up
in the followed player's room, aims at them and at what they look at, and moves room to room with them.
Registered as `action` on every host: the native replay, live spectating on a normal server and a relay (the
live seam: only over a followed spectatee, never a playing client's eye), and legacy `.dem` playback
(`LegacyCameraOverride.ActionCam`). The subject is `CameraContext.FollowedId`; with nobody followed the replay,
capture and legacy hosts frame the lowest-id living player (`AutoSubject`, sticky while that player is listed),
live has no opinion and the normal camera keeps the view. `camera_follow [next|prev|<id>|none]` cycles the
subject in a replay (F does too); live the server owns the spectatee, so `next` sends one `+attack` press (QC
SpectateNext) and `none` one `+attack2` (free flight) for a single input command, only while observing or
spectating; `prev` and an id are replay-only. Legacy LIVE connections (stock servers) have no action camera yet —
only legacy `.dem` playback (open question for the owner whether "normal servers" covers them).

**Shots.** A shot is a FIXED anchor; only the view turns inside it, toward a look point
`eye + clamp((aim − eye)·cl_actioncam_aim_bias, 320 qu)` through a critically-damped spring
(`Spring.Advance`, solved exactly, so frame-rate independent), roll always 0. The aim point is a trace along the
subject's view angles — v3 recorded angles in a replay, the live spectatee's, the legacy recording player's —
falling back to the body yaw, level.

**Rooms.** With PVS, a room is the PVS cluster (`IWorldQuery.ClusterAt`). Without (`.vmap`, unvised BSP), rooms
are flooded from traces: a 128-unit lattice, one open probe per cell, two neighbour cells joined when the centre
ray and four rays offset 0.45 cell across the shared face are clear (an opening of roughly 115 × 115 units or
more); room ID = smallest packed cell index in the component. A flood that finds more than 128 cells stops: the
component is LARGE (open ground), every cell it reached is marked so, and a large area's room is the fixed
1024-unit block (8 cells) a point lies in — start-independent. Deterministic whatever the query order: a complete
flood labels its whole component, a truncated one marks cells large (true from any start), and each face is traced
in one canonical direction (from the smaller packed cell), so an asymmetric BSP trace cannot make the answer
depend on which side a flood came from (review round 2026-12-17; before it, a truncated flood took the smallest
cell it reached, so every step across open ground was a new "room").

**Anchors.** Candidates: a ring around the eye (8 bearings relative to the aim yaw, radii 1× and 1.6×
`cl_actioncam_distance`, heights 0.4/1.2/2.4× `cl_actioncam_height`) plus room-geometry points (from just under
the ceiling, 8 level rays, 40 qu short of the wall hit: high points and corners). Each is PLACED by sweeping the
camera box (the ChasePlacement box) from the eye or the ceiling point, so an anchor is reachable from the
subject without crossing a wall — never inside one (also checked: point contents, a zero-length box trace).
Rejected: no clear sight of the eye, closer than `min_distance`, beyond `max_distance`, a PVS-invisible cluster.
Score = 1.0·room (same room, or seen through WIDE open space — `ActionCamRooms.WideSight`: the centre ray, one raised
0.45 cell and one of two shifted 0.45 cell sideways, all clear, the flood's own width rule — 1; a PVS-visible
neighbour seen only through a narrow opening 0.6; without PVS candidates are never flooded, wide/narrow is all) +
1.2·framing (angle between eye and aim point
from the anchor ≤ 50° scores 1→0.5, beyond that negative) + 0.6·distance + 0.3·elevation (prefers ~20° above) +
0.2·clearance (a 48 × 48 × 32 box fits) + 0.2·aim point visible + 0.15 same side of the line of action as the
last shot. The current anchor competes with a +0.25 margin. No valid candidate (a cupboard): the traced Follow
pull-back.

**Cuts (hysteresis).** Decisions run on a global 0.1 s tick of the entity render clock, from samples AT tick
times. A re-pick happens when: the anchor lost sight of the eye for `cl_actioncam_occlusion` (any shot age); the
eye jumped > 384 qu in a tick (teleport, respawn); the shot is older than `cl_actioncam_min_shot` AND the subject
has been `cl_actioncam_room_dwell` in another room or outside the distance band; or the shot is older than
`cl_actioncam_max_shot` (0 = never). A re-pick that keeps the current anchor is invisible; a new anchor is a cut
(`WantsCut`, except when the subject itself changed, which the host glides). Doorway handling = the dwell (a
player hovering across a cluster line never cuts) + the wide-sight rule: when the dwell matures and the current
anchor still sees the eye through wide-open space, the "room change" is a cluster line in one hall (or a block
line on open ground) — the shot adopts the new room ID with no re-pick at all. Only a change behind a narrow
opening re-picks (and the continuity margin still keeps an anchor that frames the player well). A pick after a
jump (or a cold start) takes no side-of-line bias: it depends on that tick's sample alone. Between ticks the pose is the tick's state with the
spring advanced analytically to the exact time toward a fresh sample, so it is continuous and equals the next
tick's state when the time gets there.

**Time.** Two variants of one simulation. The registered (interactive) director steps from where it was entered,
tick by tick. Under a smooth rewind it steps backward and the shot HOLDS: no room-change, range or max-shot
re-pick, only occlusion or a jump re-places it. A seek (`OnTimelineDiscontinuity`) or a gap over 1 s
(`MaxCatchUpTicks`, which also bounds the ticks one frame simulates) restarts it cold. Live, a tick is decided on
the first frame at or after its time, so its sample is at most one frame old: inside the interpolation table's
two-snapshot window. The time-pure variant (`ActionCamDirector.CreateShotSource`, `TryCreateShotSource("action",
…)` — T75 registers it as the `action` shot source) runs trajectories from cold starts on a 20 s block grid. In
block m the OLDER trajectory (cold at the start of block m−2) is shown until the first tick at which the NEWER one
(cold at block m−1) agrees with it on the anchor, or the older one cuts anyway; then the newer. Trajectories
converge for good at a respawn or teleporter (the history-free pick above), so the only extra cut left is a
forced hand-over at a block boundary after a whole block in which both held different anchors uncut: at most one
per 20 s of an unbroken hold (pinned: `TimePure_Hands_Over_Between_Trajectories_Without_Cutting_On_The_Block_Beat`,
1 boundary cut in 60 s where the 10 s two-window scheme made 5). A pure function of (time, sampler, world),
`IsTimePure` true, `CanEvaluateDeterministically` with a time-addressable sampler; memoized (three trajectories
of ≤ 3 blocks, the hand-over scan) — cost, never results. **T75 must pass the same sampler and world instances**
every evaluation: the memo is keyed by reference, and a new wrapper per frame re-simulates up to 600 ticks per
frame. The interactive variant entered on a trajectory's cold-start tick reproduces that trajectory
(`Live_Adapter_Entered_At_A_Block_Start_Reproduces_The_Replay_Poses`,
`TimePure_Shows_One_Of_Its_Two_Trajectories_And_Hands_Over_Once_Per_Block`). Under video
capture `--capture-view director:action` drives the interactive variant at fixed steps from a fixed start, which
is deterministic too.

**Warpzones.** Not filmed through: a placement sweep or sight line that crosses one is rejected, a flood edge
through one is closed, and a subject aiming into one gets an aim point 256 qu along their view. When even the
fallback pull-back crosses one (a cupboard beside a portal), the camera rises above the head or steps to a side
instead of sitting in the eye.

**Cost.** Steady state ≈ 2–3 traces a frame (the fresh sample's aim trace; per tick the aim trace, the room, the
sight check). A re-pick is a burst of ≈ 60 candidates × ≈ 6–10 traces. Maps without PVS: only the SUBJECT's room is
flooded (once per room or per 128-cell patch of open ground, memoized per map; `InvalidateWorld()` on a map change
— NetGame.Camera watches the map name and the PVS object, the legacy override the collision world), and the
interactive director starts at most `InteractiveFloodBudget` = 2 new floods per frame (a deferred room reads
Unknown, which counts as no room change). Measured on open no-PVS fields of 1024–4096 units: ≈ 1,230 traces for
the first evaluation, ≤ ≈ 660 on any later frame of a 300 qu/s run (before the review round: 1,878 / 12,047 /
17,208 first); a hostile recording that teleports every tick at 5 ticks a frame: ≈ 3,800 worst frame (88,525
before). The memo is dropped wholesale past 200,000 entries per cache (bounded memory; a very large map re-floods). Profiler scope `actioncam`,
nested under `camhost` (not a top-level node scope, so not in `TopLevelNodeScopes`).

**Tunables** (`cl_actioncam_*`, saved; `ActionCamSettings.Cvars`; sanitized, NaN = default): `distance` 256,
`min_distance` 96, `max_distance` 768, `height` 64, `min_shot` 1.5, `room_dwell` 0.4, `occlusion` 0.3,
`max_shot` 12, `look_rate` 5, `aim_bias` 0.35, `fov` 0 (the viewer's).

**Not done.** No multi-subject "director" (picking WHO to watch from kills and flag carriers) — the owner scoped
T79 to the followed player. Not tuned on real maps in a window yet (the manual checklist in the T79 report).

#### WASM mod camera API — APPROVED 2026-12-17, implemented (T75 part 2)

The owner's decision (plan doc §0, "Path API") includes a WASM mod camera API. Per CLAUDE.md, `IModHost` is the
complete list of what a stranger's code can reach, so every member below was a proposal for the owner to approve,
amend or reject. **Approved 2026-12-17 as proposed, plus demo time control in a local replay only** (plan doc §0).
What was built is summarised under "Implementation" after the table; the proposal text is kept as the record of
what was approved. Design constraints:

- **Presentation only.** A mod camera moves the local viewer's view and nothing else: no input, no simulation, no
  server traffic, no effect on what the server or a recording sees (the viewer camera is never part of the demo, §3).
- **Never over a playing client's own eye.** The same gate as `cl_camera_director` live: replay, relay viewing, or
  observing/following on a server. A request while playing is refused, not queued.
- **Behind a capability.** A new `camera` capability in the mod manifest (as `net` gates `send_to_server`), off
  unless the user allowed mods (`cl_allow_mods`) and the server's mod offer does not forbid it.
- **Rate limited, fail-soft.** Like `send_to_server`: a refused call returns 0, never traps.

Proposed members (C# host side; guest imports follow `ABI.md` naming):

| Member | Guest import | Semantics | Limits |
|---|---|---|---|
| `int ReadState(ModStateKind.Camera, 0, dst)` (new record kind, no new method) | `read_state(5, 0, ptr, len)` | Read-only: the presented pose (`ViewPose`, Quake space: origin, pitch/yaw/roll, fov), active director name id, `FollowedId`, `CutThisFrame`, `IsFirstPerson`. Same record rules as the others (append-only, little-endian). | none (a read of state the HUD already shows) |
| `int CameraRequestDirector(string name)` | `camera_request_director(ptr, len) -> i32` | Ask the host to run a REGISTERED director (`freefly`, `follow`, `action` (T79), a campath). Equivalent to the user typing `camera_director <name>`, scoped to the mod's lifetime: unloading the mod restores the user's choice. 1 = accepted, 0 = refused (gate, unknown name, rate). | 2 per second, burst 4 |
| `int CameraSetPose(in ModCameraPose pose, int blendMs)` | `camera_set_pose(ptr, blend_ms) -> i32` | Drive the view directly through a host-owned `mod` director (it presents the last pose the mod set, so it is NOT time-pure: a script's Director shot and a deterministic capture refuse it). `blendMs` 0 = cut (raises the camera `Cut`, presentation only), else a host blend clamped to 0–2000 ms. Origin clamped to the map bounds, fov to 10–130, NaN refused. | 1 per rendered frame (a second call in the same frame replaces the first) |
| `int CameraRelease()` | `camera_release() -> i32` | Give the view back to the user's director / the game camera. Also implicit on mod unload, map change and the gate closing. | none |

Deliberately NOT proposed: setting `FollowedId` live (on a server the spectatee is the server's decision — a mod may
request `follow` and read who is followed, not pick a player server-side), reading other entities' true view
angles (that is format v3 data and a wallhack-adjacent leak live), PVS/trace queries (a mod could map hidden
geometry or players; `IWorldQuery` stays host-internal), and any hook into replay time control (`demo_*` stays a
console/command surface). Pose reads for entities keep using `ReadState(Entity)` — which should move to
`RemoteRenderTime` first (see the known gap above) so a mod camera aiming at a player aims where it is drawn.

**Implementation (T75 part 2, 2026-12-17).** As proposed, with these details:

- **Members.** `IModHost.CameraRequestDirector/CameraSetPose/CameraRelease` and `ReadState(Camera)` (kind 5,
  `ModCameraState`, 40 bytes: pose, fov, a numeric director id — 0 none, 1 freefly, 2 follow, 3 campath, 4 action,
  5 mod, 255 other — `FollowedId` and flags cut/first-person/driving/controllable/mod-controlled). The guest import
  is `state_read` (the existing name; the table above says `read_state`). New `IModHost` members have default
  bodies that refuse, so a host without a camera grants nothing.
- **Demo time control (the 2026-12-17 addition).** `ReplaySeek/SetSpeed/SetPaused/Step/At/AtClear` and
  `ReadState(Replay)` (kind 6, `ModReplayState`), imports `demo_seek/speed/pause/step/at/at_clear`, behind a separate
  `replay_control` capability. Allowed only in `ModViewContext.LocalReplay`: a replay this process hosts with no
  other peer connected and no capture render; the game backend reaches only the local `DemoPlayback`, so a relay
  viewer or a live client has no timeline to move even past the gate. `demo_at` triggers are the mod's own
  (a separate `ReplayTriggerSchedule`), carry a numeric tag, and arrive as client event `mod_event(-1, …)` (the first
  client event id); they never run console commands and a mod cannot see the player's `demo_at` list.
- **Where.** Policy, Godot-free: `src/VortexArena.Modding/ModPresentationControl.cs` (gate per `ModViewContext`,
  token buckets, NaN/clamp, one pose per frame, release on detach). Capability gate: `ModClientSession.GatedHost`.
  Imports: `WasmModSandbox`. The `mod` director: `src/VortexArena.Net/Camera/ModPoseDirector.cs`. Game backend:
  `game/net/NetGame.ModCamera.cs` (context classification, the director override ahead of `cl_camera_director` —
  never a cvar write — and the trigger schedule). `game/modding/ModLayer.cs` brackets each mod frame. Tests:
  `tests/VortexArena.Tests/Modding/ModCameraApiTests.cs`, `ModPoseDirectorTests.cs`.
- **Rates.** Director requests 2/s burst 4 (a refused name still costs a token, so names cannot be probed faster);
  seek + step 4/s burst 8; speed + pause 10/s; triggers 16/s, at most 64 held; step clamped ±720 ticks; speed ±4.
- **Blend.** `blendMs` > 0 while the `mod` director is already active = a host blend from the pose on screen; taking
  the view over from another director uses the host's switch transition (0.3 s), or a cut when `blendMs` is 0.
- **Relay.** *(Integrated 2026-12-17, feature-demo-merge.)* The fact is the relay's handshake flag (T80 F2, the
  accept's replay bit, `ClientNet.ServerAnnouncedReplay`): `ModViewContextRules.IsRelayViewer(announced,
  hostsReplay, observing)` is true when the server announced a replay, this process hosts none (a local replay's
  own client is announced to as well and stays `LocalReplay`), and the client is observing (the flag comes from the
  server, so a modified live server claiming a replay cannot lift a PLAYING client into a camera-allowed context).
  A remote viewer of another process's demo replay host gets the same `RelayViewer` answer, which is the right
  one: its timeline is shared too. Camera allowed, time control refused.
- **Developer mods** (`mod_load`, the player's own file) have both capabilities, like `sound`.
- **Not done:** the `ReadState(Entity)` clock move to `RemoteRenderTime` noted above (a mod aiming at a player still
  aims about a snapshot behind where it is drawn).

---

## 9. Time-control UI + input

- **`ReplayControlBar`** (in `game/hud`): a scrub bar with a draggable playhead, play/pause, a speed selector
  (−1, 0, 0.25, 0.5, 1, 2, 4), step-frame, jump-to-keyframe, and event markers on the timeline (kills/captures
  from the notification stream). Visible in replay only.
- **Keybinds** (replay-only context): space = pause/play, ←/→ = seek ±5 s, [ / ] = speed down/up, comma/period =
  step frame, F1/F2/F3 = camera mode, mouse-wheel or Tab = cycle follow target.
- Dragging the bar issues a **seek**; the speed selector sets `speed`. For a **local single viewer**, these drive
  `DemoPlayback` directly. For a **shared replay** (multiple viewers, one timeline), time control is a server-side
  admin action over the existing `ClientCommand` channel (`demo_*` commands); camera mode stays per-viewer. Build
  the local case first.
- **Implemented (T76, 2026-12-16):** every bar action is a console command over `IReplayTimeline` —
  `demo_pause`, `demo_seek <s|m:ss|±rel|pct%>`, `demo_speed <f>` (negative = rewind, 0 = pause), `demo_slower`/
  `demo_faster`, `demo_step [±n]`, `demo_time`, and `demo_at <t> <cmd…>` / `demo_at_clear` (playhead-clock
  triggers). Keys come from a replay-only layer edited with `demo_bind <key> <cmd>` / `demo_unbind`
  (defaults: P, [ ], comma/period, R, PgUp/PgDn, Home; the arrows stay free-fly movement).

---

## 10. Menu integration & launch path

- **`DialogMediaDemo`** ([dialog](../../game/menu/dialogs/DialogMediaDemo.cs)) already has the Demos tab UI (filter,
  list, Refresh, Play, Timedemo, `cl_autodemo`) wired but inert. Give it the backend. Because recording is now
  **automatic** (§4), the menu's job is **playback + video export**, not manual record:
  - Enumerate `demos/*.xgd` via the VFS (both server- and client-saved demos) and populate the filtered list.
  - **Play** → launch a replay (`NetGame.ConfigureReplay`).
  - **Record to video** → an FPS/resolution/format dialog that exports the selected demo to a video file via
    [`video-capture.md`](video-capture.md) (the relaunch path). Replaces the inert "Timedemo" affordance.
  - **Bookmarks** (§17): the selected demo's marks listed beside it with time and label, openable straight at
    one; **Export clip** / **Export all bookmarks** hang off the same "Record to video" dialog with the range
    pre-filled from `demo_bookmark_pre`/`_post`. Readable without game code per the §15 boundary rule.
  - Keep the `cl_autodemo` checkbox as the always-on opt-out (now default-checked).
- **`NetGame.ConfigureReplay(demoPath, vfs, …)`** — a third configuration beside `ConfigureClient` /
  `ConfigureListenServer`: boots a replay-mode `GameWorld` + `DemoPlayback` + `ServerNet` (loopback), self-connects
  a local observer `ClientNet`, reads the **map name from the demo header** so the client renders the right
  worldmodel, and adds the `SpectatorCamera` + `ReplayControlBar`. A `--playdemo <path>` CLI flag mirrors it.
- **`cl_autodemo` / `sv_autodemo`** (both default on, §4) wire `DemoControl` → `DemoRecorder` so client and server
  demos record automatically.

---

## 11. File-by-file change list

**New:**
- `src/XonoticGodot.Net/DemoFormat.cs` — header/frame/index records + read/write (pure, testable).
- `src/XonoticGodot.Server/DemoRecorder.cs` — `IDemoSink`; keyframe cadence; file writer.
- `src/XonoticGodot.Server/DemoPlayback.cs` — `IReplayEntitySource`; playhead, `SampleAt`, seek, event windowing,
  loop-sound reconstruction.
- `game/client/SpectatorCamera.cs` — FreeFly / Follow / Director pose generation + target cycling.
- `game/hud/ReplayControlBar.cs` — scrub/time UI + keybind context.

**Touched:**
- `game/net/ServerNet.cs` — add `DemoSink` (record hook) + `ReplaySource` (inject hook in `BuildEntitySet`);
  Teleported-on-seek flagging.
- `game/net/NetGame.cs` — `ConfigureReplay`; replay-mode wiring (camera, control bar, map-from-header); `--playdemo`.
- `src/XonoticGodot.Server/GameWorld.cs` — `ReplayMode` flag (match logic inert, spectator movement kept).
- `src/XonoticGodot.Server/DemoControl.cs` — wire `StartRecording/StopRecording` to `DemoRecorder`.
- `game/client/FirstPersonView.cs` — reuse chase cam for Follow 3rd-person.
- `game/client/ClientWorld.cs` (+ `EffectSystem`, sound pools) — `ClearTransients()` for seek.
- `game/net/ClientNet.cs` — client-side `DemoRecorder` tap (record the decoded per-snapshot entity set) + finalize on
  disconnect/quit (the always-on `cl_autodemo` path, §4).
- `game/menu/dialogs/DialogMediaDemo.cs` — enumerate + launch replay + "Record to video" export (see
  [`video-capture.md`](video-capture.md)).
- (fidelity) the player net-state path — record per-player **view angles** for faithful first-person follow.

---

## 12. Testing

- **Round-trip (headless, `XonoticGodot.Tests`):** build a synthetic entity-set sequence → `DemoRecorder` →
  `DemoFormat` read → `DemoPlayback.SampleAt` per tick reproduces the original sets byte-for-byte (incl. keyframe
  boundaries and deltas).
- **Seek determinism:** `SampleAt(T)` reached by (a) forward play and (b) nearest-keyframe seek yields identical
  state for arbitrary `T`.
- **Loop-sound reconstruction:** after a seek to `T`, the computed active-loop set matches forward play to `T`.
- **Time model:** pause holds entity state while sim time advances; `speed` scales playhead; negative speed
  decreases it; all clamp at `[0, duration]`.
- **Manual / `--playdemo`:** record a `--host` bot match, replay it, exercise all three camera modes + scrub +
  slow-mo + rewind; screenshot via the existing `--screenshot` path.

---

## 13. Phasing

- **Phase 0 — Format + recorder (client + server, always-on).** `DemoFormat` + `DemoRecorder` + `DemoControl`
  wiring + the client-side recorder tap + boundary finalize + defaults flipped on (§4) + round-trip tests. No
  playback yet. *Deliverable:* real matches auto-write `.xgd` files on both sides; tests prove the round-trip.
- **Phase 1 — Replay host (forward, free-fly).** `GameWorld.ReplayMode` + `DemoPlayback` + `ServerNet.ReplaySource`
  + `NetGame.ConfigureReplay` + `--playdemo`. *Deliverable:* fly around a recording at 1×.
- **Phase 2 — Time control.** Two-clock model, pause/slow/fast/smooth-rewind/seek, keyframe seek, transient-clear +
  loop-sound reconstruction, `ReplayControlBar`. *Deliverable:* full scrub/slow-mo/rewind.
- **Phase 3 — Camera modes.** Follow (1st-person + chase, target cycle) then the Director auto-cam. *Deliverable:*
  the three modes the user asked for.
- **Phase 4 — Menu + polish.** `DialogMediaDemo` backend (enumerate + Play + "Record to video"), timeline event
  markers, shared-replay time-control commands (optional).
- **Video capture** (the fixed-FPS "perfect" render-to-file the user asked for) is a **parallel track** in its own
  companion spec — [`video-capture.md`](video-capture.md), Phases V0–V3 — and depends on Phase 1 (a playable replay)
  before it is meaningful.

---

## 14. Risks & open questions

- **Spectator prediction.** FreeFly is responsive only if the client predicts the `MOVETYPE_FLY` observer path.
  Verify the reconciler/`EntityMovementStep` covers it; if not, fall back to server-authoritative + interpolation
  for the camera, or extend prediction. *(Verify in Phase 1.)*
- **Director quality** is iterative — ship a simple scorer first; treat shot polish as tunable, not blocking.
- **Demo size / long matches** — keyframe interval trades file size vs seek latency; expose `demo_keyframe_interval`.
- **Format stability** — gated by `buildParity`; bump `formatVersion` on any layout change. Old demos that don't
  match are rejected with an honest message (no silent misrender).
- **Promote to an ADR?** The two load-bearing decisions — *record server-side full-state* and *replay-as-listen-server
  with direct entity injection* — are arguably ADR-worthy. Capture as an ADR if/when accepted.
```

---

## 15. Post-merge state & confirmed direction (2026-07-08)

Two independent implementations of this spec (this branch's T62/T63 WIP and Dropgunner's PR #9) were merged
best-of-both on `feature/demo-merge` (`f0d555e`). What shipped, what deliberately deviates from the sections
above, and the direction Bryan confirmed for the remaining work:

### Shipped (matches the spec)

Replay-as-listen-server with `GameWorld.ReplayMode` (§2/§6); the two-clock model with pause / slow / fast /
seek / **smooth rewind** (§3 — rewind re-derives state from the keyframe at-or-before the playhead, no
teleport snap); server-side omniscient recording with `sv_autodemo 1` + `demo_keyframe_interval` (§4);
versioned/seekable/crash-tolerant `.xgd` with roster trailer + parity gate (§5); forward-only event windowing
with seek-skip (§7 first half); FreeFly + chase Follow cameras (§8 partial); `ReplayControlBar`
scrub/speed/step (§9); Demos menu list/filter/Play (§10); `record`/`stop`/`playdemo`/`demo_*` commands;
`--playdemo` CLI.

### Deliberate deviation: events are recorded as WIRE PACKETS, decoded at read time (amends §5)

§5's frame layout described typed event lists (`effects[]`/`sounds[]`/`notifications[]`). The landed format
instead records the already-encoded server→client event packets **verbatim** (`DemoFrameType.Event`, raw bytes
+ channel) and re-broadcasts them on playback. This is equivalent, not lesser: the packets are these game
events, serialized by the same codecs — a typed store would only move decoding from read time to record time
while adding a second serialization that can drift from the wire, and `buildParity` already orphans demos
across builds, so the typed store's robustness advantage never materializes. **Direction (confirmed): keep
packet storage as the source of truth + a typed MARKER SIDECAR** — a small trailer index of high-level moments
(kills, captures, round edges) captured at record time from the typed `CapturedNotification`s ServerNet holds
*before* encoding (no decode round-trip), powering timeline markers and menu previews. Anything deeper
(loop-sound reconstruction, Director subject scoring) reads the packet stream through a decode layer
(`DemoEventIndex`) when needed.

### Format v3 — ONE batched bump when the track resumes (do these together, not dribbled)

**Status: implemented (T78, 2026-12-16)** — layout in §5 "As implemented"; all six items below, with a v2 reader
kept. What each consumer got: the replay scoreboard and timer (the replay host sends the recorded `ScoreInfo`/
`Scoreboard` blocks in its snapshots and the recorded `MatchState` rebased onto its own clock, so the timer freezes
with pause; `ServerNet.Demo.cs`); view angles to the camera core, on the render clock (`DemoPlayback` keeps each
snapshot's angles under its replay-clock stamp and `TryGetViewAngles(id, time)` blends them like the client blends
bodies, so the aim matches the drawn body at any speed and right after a seek); loop and chat rebuild on seek (§7); `DemoKind` +
recorder net id in the header (written `Server`/-1 until T62b records client demos); the marker trailer with
automatic kill / flag-event / round-start / round-end / match-start markers and `demo_bookmark` (§17); the map
hash in the header (checked at replay open: an honest console message for a missing or different map) and the
model/sound name manifest in a trailer. Also recorded now (plan doc §1 "untapped"): public chat, plus team and
spectator chat in server demos only (never private messages — `DemoChatPolicy`), Fireball blasts, and the
Onslaught radar graph. Deliberately not recorded: `OnslaughtRadar` (one player's spawn-picker prompt) and `ModFrame`
(mod offers are code provisioning, §16's later bump). **Recorder gaps closed (2026-12-17, owner: "record all"):**
the gametype status block, item timers, waypoints and map vote (all with the spectator's view), attached damage,
and every player's first-person HUD for follow — additive channels 5–9 within v3 (§5), no version bump.

Each pending gap below needs a format addition; each bump orphans older demos, so they land as a single
version:

1. **Score/scoreinfo blocks** (when-changed, a new frame type) — the replay HUD currently has NO scoreboard/
   timer/score state (the most user-visible gap; kill feed re-fires but nothing accumulates).
2. **Per-player view angles** (§8's fidelity note) — required for faithful first-person Follow; body yaw is
   networked, view pitch is not.
3. **Loop-sound index trailer** (§7) — enables reconstruction of active loops after a seek.
4. **`DemoKind` (server/client) + recording-player netId** in the header — the client-demo design (2026-06-13
   decision: PVS-limited, non-blocking warning, all view modes).
5. **Marker sidecar trailer** (above) — automatic moments *and* user **bookmarks** (§17), one record type with a
   `source` field, so the keypress feature costs no extra format bump.
6. **Asset manifest** in the header (map + the content packages the recording referenced, with hashes) — an
   honest "this demo needs assets you don't have" message instead of silent misrendering; also the asset half
   of the §16 compatibility story (code travels with the demo, assets are checked against it).

> **v3 boundary rule (required by §16):** everything the MENU or engine needs to list/preview/gate a demo —
> header, roster, duration, markers, asset manifest, indexes — stays **plain engine-readable format**, decodable
> by ANY engine version without game code. Only the **frame payloads** (entity states, event packets, score
> blocks) are game-code-scoped. v3 must not leak wire-format-dependent data into the trailers.

### Confirmed roadmap (Bryan, 2026-07-08) — after the merge playtest

1. **Format v3** (the batch above).
2. **T62b client-side recording — EARLY** (right after v3, before video capture): tap the client's decoded
   snapshot stream under `cl_autodemo` (checkbox already binds the cvar; nothing reads it yet), write
   `DemoKind=Client`, surface the PVS-limited flag in the menu.
3. **T63 polish**: seek transient-clear (`ClearTransients` seam, §7) + loop-sound reconstruction; replay
   scoreboard fed from recorded blocks; first-person Follow + target cycling; Director cam; timeline event
   markers from the sidecar (**including user bookmarks and jump-to-bookmark**, §17); jump-to-keyframe;
   free-cursor toggle for the scrub bar.
4. **T64/T65 video capture**, then **T75 cinematic scripts** (renumbered from T66, which FilterItem already used) (unchanged).

### Known implementation notes

- Rewind re-decodes from the last keyframe every rendered frame (~72 delta frames avg at the 144-tick
  cadence). Fine headless; if the playtest shows CPU cost, add a decoded-keyframe cache — do NOT revert to
  all-in-RAM decoded frames (~400–600 MB + gen2 GC pressure for a 10-min match; the raw FILE is only ~3 MB
  and the OS cache keeps it hot).
- Shared-replay (multi-viewer) time control stays deferred per §9 — local single-viewer first.

---

## 16. Code compatibility — the WASM module boundary (added 2026-07-08; revised same day for DP/CSQC parity)

Aligned with **[ADR-0013](../decisions/ADR-0013-modding-untrusted-client-code.md) + its 2026-07-08 addendum**
(sandboxed client game code as WASM via Wasmtime; parity split into `BaseProtocolHash` + mod manifest; scope
widened to schema-driven entity payloads and shared movement physics). This section applies that to demos.

### The problem, stated precisely

A demo's frame payloads are **wire data**: entity states, event bundles whose bodies reference the effect/
sound/notification **registry ids** of the build that recorded them, score blocks. Rendering them correctly
needs the same client-side game code that produced them. Today that code is compiled into the game
unversioned, so the only safe policy is the current one: `buildParity` equality in the header, playback
**refuses a mismatch with an honest message** rather than misrendering. Consequence: every code change
touching the wire or the registries orphans all prior demos.

### The model (DarkPlaces/CSQC, deliberately)

DP splits the protocol: the **engine protocol** (snapshot framing, acks, low-level entity network) is compiled
and near-frozen; **`csprogs.dat`** — game code shipped as *content*, auto-downloaded on connect — owns game
meaning, including registries, HUD, and (in Xonotic, via QC shared code) **movement physics**. Demos record
the engine-protocol stream, so a demo plays under any engine of the same protocol era: the game semantics
travel with the content. We reproduce exactly this with the ADR-0013 module in place of csprogs:

> **One boundary serves both goals by construction.** The module + manifest a client downloads to JOIN a
> newer/modded server is the same module + manifest a demo EMBEDS to stay playable. Build the provisioning
> mechanism once; demos inherit it.

### The minimal module surface (what is IN, what stays compiled)

**Compiled engine — gated by `BaseProtocolHash`, changes rarely:** transport/channels/handshake, snapshot
container + ack/delta machinery, input encoding, the **core entity block** (id, kind, origin, angles,
velocity, model name, interp flags e.g. `Teleported`), the generic schema codec's own format, the host-import
ABI, renderer/asset pipeline/VFS/sound mixer, and the demo **container** (header/trailers/indexes/markers/
manifest — the §15 boundary rule).

**Module (the csprogs analogue) — downloaded on connect, embedded in demos:**

1. **Game entity extension schema + semantics** — every per-entity field beyond the core block
   (health/armor/weapon/anim/lean/gameplay bits), published as a schema (name/type/quantization/interp hint)
   that the engine's **generic native codec** encodes and delta-compresses. New gameplay field ⇒ new module,
   **no engine update, no `BaseProtocolHash` bump**. The schema is embedded in the demo header, so any engine
   version can inspect a demo's fields without instantiating the module.
2. **Registries + event decode** — effect/sound/notification/deathtype tables; event-bundle bodies →
   spawn-effect / play-sound / HUD intents.
3. **Text + selection logic** — notification/kill-feed/centerprint formatting, announcer/hitsound choice.
4. **HUD/scoreboard semantics** — stats mapping, score-column definitions, panel data.
5. **Movement physics** (ADR-0013 addendum) — one module function executed by BOTH the server's authoritative
   sim and the client's prediction/reconcile (the QC-shared-code property: divergence impossible by
   construction). Efficiency case + the two conditions (epoch interruption not fuel on hot paths;
   shared linear-memory structs not per-call marshaling) live in the ADR addendum.

**Demo playback reuses items 1–4 with zero additions** — replay is "engine injects recorded core blocks +
module decodes its recorded payloads/events". Item 5 is irrelevant to demos (spectators fly on local physics;
nothing is re-simulated — §1 non-goals), which is why demos are the *easy* consumer of this boundary.

### What a demo records, and the gate

- **`BaseProtocolHash`** — hard gate, honest "recorded by an incompatible engine". After the split above this
  covers only framing + core block + codec format + ABI, so it bumps rarely. (*Optional extension if even
  those bumps should not orphan demos: versioned read-side decoders in-engine, selected by a codec version in
  the header — decide when the first post-ship bump looms.*)
- **The mod manifest** (module + asset packs, name/size/sha256/url — the same manifest the server advertises
  on connect) with the **`client.wasm` embedded content-addressed**: `codePackageHash` in the header, module
  bytes in a trailer section, deduplicated into the ADR-0013 hash cache on first open (a library of demos from
  one version stores the module once; hash-only demos are valid when the cache/manifest can satisfy them).
  A content mismatch is **provision** (embedded module / cache / download), not rejection.
- **The asset manifest half is format v3 item 6** (an honest "missing assets: …" today); the code half joins
  it when the WASM track lands.

### Design rules already in force (write code against these NOW)

1. **Engine-readable vs content-scoped split** (§15 boundary rule): container = plain versioned format the
   engine owns (list/preview/gate a demo from ANY version, no game code); frame payloads = gated content.
   `DemoFormat` container code must never grow semantic knowledge of payload internals.
2. **Never a silent misrender:** each gate failure has its own honest message ("needs a newer engine" /
   "missing assets: …" / provisioning failed).
3. **Guest outputs are untrusted data** (ADR-0013 addendum security §): everything the host reads back from
   module memory — presentation intents, decoded fields, physics outputs — is validated/clamped (NaN/Inf,
   range) before reaching native math. A malicious *demo* is the same threat as a malicious server mod.
4. **Sandbox contract is ADR-0013's, unchanged** — a shared demo is executable content: zero ambient
   authority, curated host imports, epoch/memory caps, hash-pinned downloads. Nothing demo-specific.
5. **Cinematic scripts (`.xgcs`, T75)** reference a demo and inherit its pinning — valid iff the demo plays.
6. **CI regression corpus:** once packaging exists, replay golden demos from past versions headless under
   every new build — compatibility becomes a *tested* promise; the corpus doubles as a renderer/HUD
   regression harness.

### Sequencing

The WASM track (ADR-0013: host-import ABI, module build pipeline, live-client integration, the physics
function) is NOT part of format v3 — v3 only lays the container groundwork that makes the retrofit clean: the
boundary rule and the asset manifest. When the WASM track lands, the demo format takes one further bump
(manifest + `codePackageHash` + embedded-module trailer + entity schema in the header + `BaseProtocolHash`
replacing `buildParity`) and inherits durable demos. Until then `buildParity` equality remains the gate,
deliberately.

---

## 17. Bookmarks — mark it live, review and clip it later (added 2026-08-01)

A **bookmark** is one user-placed point in time inside a demo. You press a key while the thing is happening;
later the replay timeline shows the mark, seeking to it starts playback a few seconds *before* it, and one menu
action exports that window to a video. Without it, finding a 4-second frag inside a 20-minute always-on
recording (§4) means scrubbing roughly 86,000 recorded ticks by hand, so the recordings pile up unwatched.

No DP/QC analogue: Xonotic has `cl_autodemo` plus the auto-delete/keep bits
([`DemoControl.KeepDemo`](../../src/VortexArena.Server/DemoControl.cs)), but no in-demo markers. Nothing here is
parity-constrained.

**This rides the marker sidecar (§15), it does not duplicate it.** §15 already commits to a typed marker trailer
of automatic moments (kills, captures, round edges) captured from `ServerNet`'s typed `CapturedNotification`s
before encoding. A bookmark is the same record with `source = User` instead of `source = Auto`, so the timeline,
the menu preview, and the seek machinery get written once. It also inherits §15's **v3 boundary rule**: a marker
is a tick, a source, a short label, and a net id, with no wire-format or registry dependency, so the menu can
list and preview a demo's bookmarks without game code and without a `buildParity` match.

**Status (T78, 2026-12-16).** Landed with format v3: the `DemoMarker` record and the marker trailer (one record type
with `source` and a `kind` byte — UserBookmark, Kill, FlagEvent, RoundStart, RoundEnd, MatchStart); automatic
markers from typed notifications (`DemoMarkerClassifier`: `INFO_DEATH_MURDER_*`, `INFO_CTF_CAPTURE/PICKUP/LOST/
FLAGRETURN*`, `INFO_ROUND_*`) and from round/warmup edges; `demo_bookmark [label]` on the recording server (the
author's net id, `demo_bookmark_min_interval` debounce per author, `sv_demo_bookmark 0` refuses requests from
clients, `demo_bookmark_notify`); `demo_markers [all]` and `demo_bookmark_next/_prev [all]` in a replay (seek to
`mark − demo_bookmark_pre`, `DemoMarkerNavigation`); all five §17.4 cvars. Not yet: the F11 default bind and the
KeyBindings entry, the client-demo half (T62b), marks taken during playback (they need the `.xgb` sidecar, §17.3 —
the command says so instead of pretending), the timeline drawing and the list panel (T63), `--capture-bookmark`
(T65).

### 17.1 Taking one during a match

`demo_bookmark` is a console command in the existing `demo_*` family
([`NetGame`](../../game/net/NetGame.cs), beside `demo_pause` / `demo_seek` / `demo_speed`), bound like any other
action ([`KeyBindings.Actions`](../../game/menu/KeyBindings.cs) Misc group, label "Bookmark this moment").
Default bind: **F11**, the one free function key in
[`binds-xonotic.cfg`](../../data/core.pk3dir/binds-xonotic.cfg) and next to `F12 screenshot`, which is the same
reflex ("keep what just happened"). One press marks up to two files:

1. **Server demo** — the client sends a `demo_bookmark` request over the existing `ClientCommand` channel; the
   server appends a `User` marker to its own recording, attributed to that client's net id. This is the half
   that works today, since server-side recording is what landed (§15).
2. **Client demo** — the client's own `DemoRecorder` stamps the same marker locally. This half arrives with
   **T62b client-side recording** (§15 roadmap item 2); until then the keypress marks the server demo only, and
   `demo_bookmark_notify` says so rather than implying a file that doesn't exist.

Both, once T62b lands, because the two files answer different questions about the same 15 seconds: the client
demo replays what that player saw, the server demo lets anyone free-cam or follow anybody else through it (§8).

- `sv_demo_bookmark 0` makes the server ignore the request (a public server that doesn't want clients writing
  into its recording). The client demo is unaffected, and the client is told, so the confirmation doesn't lie.
- Presses within `demo_bookmark_min_interval` of the previous one are dropped, on both sides. A held key or a
  mashed key produces one bookmark, not forty.
- Observers and spectators bookmark exactly like players; nothing on the path needs a player body. Bots never do.
- With `demo_bookmark_notify 1` the client prints a HUD line naming the mark and its match time
  (`Bookmark 3 — 07:42`) so you know it landed without leaving the fight.

### 17.2 Taking one while watching a replay

Same command, different clock: in replay mode the mark lands at the **playhead**, not at wall-clock time, and no
pre-roll compensation applies (§17.4) because you can scrub to the exact frame first. This is how a bookmark gets
added to somebody else's demo, and how a match's worth of marks gets curated down to the three worth exporting.

### 17.3 Where bookmarks are stored

Two places, because a `.xgd` is finalized at a match boundary and never rewritten (§4), and because the trailer
is written once at `Finish` (`DemoFormat.Writer`, the same place the v2 final roster goes):

| Origin | Storage |
|---|---|
| Taken while recording | The **marker trailer** (§15, format v3), written at finalize beside the roster and keyframe index. |
| Taken, renamed, retimed, or deleted during playback | A **sidecar** `<demo>.xgb` beside the `.xgd`. |

The reader merges the two at load, sidecar last. A sidecar entry with the same `id` as a trailer entry replaces
it; a tombstone entry removes it. The `.xgd` stays byte-immutable, so an interrupted bookmark edit cannot corrupt
a recording and deleting the sidecar restores the as-recorded set. It also keeps bookmark editing off the
crash-tolerance path the reader already relies on (a truncated trailer falls back, it does not fail).

One `DemoMarker` record, used by the trailer and the sidecar:

```
id           uint     stable within the demo; sidecar edits key off it
tick         uint     the marked tick — the moment, not the clip start
source       byte     Auto (kill/capture/round edge, §15) | User (a keypress)
label        string   "" -> auto ("Bookmark 3"); editable in the menu
authorNetId  int      who pressed it; -1 = automatic, or added during playback
preSeconds   float    0 -> use demo_bookmark_pre at read time
postSeconds  float    0 -> use demo_bookmark_post
```

`preSeconds`/`postSeconds` are per-marker but normally `0`: the cvars supply the window, and a value is only
written when that one clip is trimmed by hand (§17.5). Storing resolved seconds instead would freeze a 5-second
tail into every mark taken before the user decided 5 seconds was too short.

### 17.4 The pre/post window (a bookmark is an interval, not a point)

You press the key *after* you see the frag. So every consumer treats the mark as the end of the interesting part
rather than its middle, and expands it into `[tick − pre, tick + post]`, clamped to `[0, duration]`:

| Cvar | Default | Meaning |
|---|---|---|
| `demo_bookmark_pre` | `10` | Seconds of demo *before* the mark that a seek or an export includes. |
| `demo_bookmark_post` | `5` | Seconds *after* the mark. |
| `demo_bookmark_min_interval` | `1.0` | Minimum seconds between accepted presses (debounce, enforced client- and server-side). |
| `demo_bookmark_notify` | `1` | Confirm each accepted bookmark on the HUD/console. |
| `sv_demo_bookmark` | `1` | Server accepts client bookmark requests into the server demo; `0` refuses. |

They register beside `demo_keyframe_interval` in [`Cvars.cs`](../../src/VortexArena.Server/Cvars.cs), saved, same
`demo_` family.

`pre` is twice `post` because the two ends are asymmetric: the lead-up (the approach, the rocket leaving the
tube, the flag grab) is what makes a clip readable, while the tail only has to cover the reaction time between
the event and the keypress plus a beat to land on. A player who wants 30-second clips sets the cvar once and
every later export honors it. A per-marker override (§17.3) wins over both.

### 17.5 Reviewing them

[`ReplayControlBar`](../../game/hud/ReplayControlBar.cs) already owns the scrub bar, speed, and step controls
(§9/§15), and §15's roadmap item 3 puts automatic timeline markers there. Bookmarks land in the same pass:

- **Timeline.** User markers drawn distinctly from automatic ones, label on hover, with the pre/post window as a
  bracket around each so the clip bounds are visible before you export.
- **Seek.** Jumping to a bookmark seeks to `tick − pre`, never to `tick`; landing on the mark itself starts
  playback after the setup, which is the whole thing the window exists to avoid. Reuses the existing keyframe
  seek path, so it inherits the rewind/re-decode behavior described in §15's implementation notes.
- **Replay keybinds** (replay context, alongside §9's): **PageUp** / **PageDown** = previous / next bookmark,
  `demo_bookmark` = add one at the playhead. `demo_bookmark_next` / `demo_bookmark_prev` are the commands behind
  them, so `demoseeking.cfg`-style user configs can rebind without touching the engine.
- **List panel.** Every mark with match time, label, and author, plus rename, delete, nudge the time, override
  pre/post, "Play from here", and "Export clip". Every edit writes the sidecar (§17.3).

### 17.6 Exporting a clip

"Export clip" reuses the video-capture relaunch path ([`video-capture.md`](video-capture.md) §3a) bounded to the
bookmark window ([`video-capture.md`](video-capture.md) §3b), instead of rendering the whole demo:

```
--playdemo match.xgd --capture-video frag.mp4 --capture-bookmark 3
--playdemo match.xgd --capture-video frag.mp4 --capture-range 412.5,427.5   # explicit, same effect
```

`--capture-bookmark <id>` resolves the id against trailer + sidecar and applies the §17.4 rule, so the cvars are
honored without the caller doing the arithmetic. The capture hook seeks to the start tick, plays to the end tick,
and quits the tree there (finalizing the file) rather than waiting for the demo's duration. `--capture-view`, fps,
size, and format work unchanged. "Export all bookmarks" runs the same relaunch once per bookmark, sequentially,
naming files from the labels. This half depends on **T64/T65 video capture**; until then a bookmark is still a
seek target, which is most of the value.

> **T65 (2026-12-16):** the capture half is built: `--capture-bookmark <id|#n|label>`, the `capture bookmark`
> console command and batch-file `"bookmark"` keys resolve through `CaptureWindow` with this section's rule, and
> `demo_bookmark_pre` / `_post` are registered. On feature-demo-merge (2026-12-17) the v3 trailer is
> that source (`DemoTrailerCaptureMarkers`); the `.xgb` sidecar is still to come. See `video-capture.md` §11.5.

### 17.7 Sequencing against the confirmed roadmap

Bookmarks deliberately do **not** open a new track; each half attaches to work §15 already scheduled:

| Piece | Rides on |
|---|---|
| `User` marker records in the marker trailer | **Format v3** (§15 batch item 5, marker sidecar) — one more `source` value, no extra bump. |
| `demo_bookmark` command, bind, client→server request, cvars, notify | **Format v3**, same pass; server-demo marking works the moment v3 lands. |
| Client-demo marking | **T62b** client-side recording. |
| Timeline markers, jump-to-bookmark, list panel, `.xgb` sidecar | **T63 polish** (§15 roadmap item 3), which already includes timeline event markers. |
| `--capture-bookmark` clip export | **T64/T65 video capture** ([`video-capture.md`](video-capture.md) §3b). |

### 17.8 Testing

- **Marker round-trip:** marks taken during recording survive `Finish` and reload with id, tick, source, label,
  and author intact; a crash-truncated trailer degrades to "no markers" like the roster path, not to a read error.
- **Sidecar merge:** a `.xgb` written afterwards overrides by id, a tombstone removes, a missing/mismatched
  sidecar leaves the trailer set standing, and deleting it restores the as-recorded set.
- **Window resolution:** `[tick − pre, tick + post]` from the cvars, from a per-marker override, and clamped at
  both ends (a mark 2 s into a recording yields a clip starting at 0, not a negative tick).
- **Debounce:** N presses inside `demo_bookmark_min_interval` produce one marker, asserted independently on the
  server path (rate-limited command) and the client path (local stamp).
- **Manual:** `record` a bot match, press F11 twice, `playdemo` it and confirm both marks sit on the timeline at
  the right times and that jumping to one lands `demo_bookmark_pre` seconds early.

### 17.9 Risks

- **Clock skew between the two marks.** The client stamps its own demo at its view of server time; the server
  stamps when the request arrives, one round-trip later, so the two marks for one keypress can land up to a ping
  apart. `demo_bookmark_pre` (10 s) swallows that. If per-frame alignment ever matters, carry the client's
  intended server time in the request and let the server use it, clamped to a sane window so a client cannot mark
  arbitrary points in the recording.
- **Bookmark spam.** `demo_bookmark_min_interval` debounces a held key; it does not stop a client marking every
  second for a whole match. If that bites on public servers, cap marks per client per match server-side rather
  than raising the interval. `sv_demo_bookmark 0` is the blunt opt-out.
- **Sidecar drift.** A `.xgb` beside a renamed or moved `.xgd` is orphaned. Key the sidecar by demo filename and
  treat a mismatch as "no sidecar" (the trailer marks still show), never as an error.

---

## 18. Relay servers (T80) (added 2026-12-16)

**Goal (owner request 1).** A duel's two players get a private match server. Everyone else watches through a
separate **relay**: a headless process the match server pushes its feed to, which spectators connect to with the
ordinary client. The match server then carries two players, not two players and a crowd, and a spectator on it
cannot ghost (see where a player is and tell the other) when the relay runs a delay.

**Decisions (owner, 2026-12-16).**

| Topic | Decision |
|---|---|
| Topology | The game server **pushes** to a separate headless relay process (`--relay`). The relay never connects to the match server as a client. |
| Delay | **Programmable, zero allowed.** The server sets a floor (`sv_relay_delay_min`) the relay cannot go under. |
| Viewers | A **shared live timeline**, plus **per-viewer DVR** rewind. The **relay records `.xgd`**. |
| Chat | Spectator chat **may** reach the players; configurable (`sv_relay_chat`). |

**Status.** Part **F1** is implemented: join access control and the spectator redirect (§18.2), and the uplink
protocol's versioning, messages, mutual-auth handshake, delay rule and chat flag as Godot-free codecs
(`src/VortexArena.Net/Relay/`, §18.3). Part **F2** is implemented (2026-12-17): the streaming frame codec
(§18.4), the uplink over ENet with back-pressure and reconnect (§18.3), the relay's ring buffer, delay and
live clock (§18.4), per-viewer DVR (§18.5), recording (§18.6), chat both ways (§18.7), `--relay` /
`--relay-listen`, the server-browser keys, and the accept's replay flag. Operator docs:
**docs/DEDICATED-SERVER.md → "Running a relay"**. What F2 left open is listed in §18.12.

### 18.1 Topology

```
            players (2)                                   spectators (N)
               │  native protocol                             │  native protocol, unchanged client
               ▼                                              ▼
   ┌───────────────────────┐   uplink (push, ENet)   ┌───────────────────────┐
   │  match server          │ ─────────────────────► │  relay (--relay)       │──► <demo>.xgd (recording)
   │  sv_password/allowlist │  Hello/Challenge/Auth/ │  ring buffer + delay   │
   │  sv_relay_address  ────┼─ redirect spectators ─►│  fan-out, per-viewer   │
   │  sv_relay_key/_delay   │  Accept, StreamConfig, │  DVR timelines         │
   │                        │  Frame/Event (F2),     │                        │
   │                        │  chat both ways        │                        │
   └───────────────────────┘                         └───────────────────────┘
```

- **Push, not pull.** The match server dials out to the relay. That works when the match server is behind NAT,
  lets the operator opt in per match, and means the relay needs no credentials for the match server at all:
  the match server proves `sv_relay_key` to the relay, and the relay proves it back (§18.3).
- **One match per relay in v1.** A relay accepts one uplink at a time (`RelayRejectCode.Busy` otherwise). A
  relay that carries several matches, or relays that chain, can come later; nothing in the handshake prevents
  it (`RelayAccept.StreamId` is already there).
- **The relay is a replay host.** It reuses the §2 shape: a `GameWorld` in `ReplayMode` (match logic off,
  observer movement on) whose entities come from an `IReplayEntitySource`, here a live ring buffer instead of a
  file. Spectators are the same free-flying observers a replay has, and the client stack does not change.
- **Same build on both ends.** The stream carries game-protocol payloads (entity frames, raw event packets),
  so the relay refuses a match server whose `NetProtocol.BuildParity()` differs
  (`RelayRejectCode.BuildMismatch`). The relay's own uplink version (`RelayProtocol.Version`) is separate, so the
  handshake can evolve without a client protocol bump.

### 18.2 The private match server (implemented)

Join access is decided once SessionAuth has verified the client's identity signature, before the full-server
check (`ServerNet.HandleAuth` → `ServerNet.Access.cs` → `JoinGate.Judge` → `JoinAccess.Evaluate`). `JoinGate`
owns the order (local-host bypass, password throttle, access rules, then the seat check for everyone but
watch-only spectators); it and `JoinAccess` are pure and unit-tested in `JoinGateTests` and `JoinAccessTests`.
`JoinPolicyCache` rebuilds the policy only when a cvar changes and re-stats `sv_allowlist_file` at most every
2 s, so a reconnect loop costs no disk I/O or log lines on the sim thread.

| Cvar | Default | Meaning |
|---|---|---|
| `sv_password` | `""` | Password players need. Private cvar. DarkPlaces and Xonotic have no join password (only `rcon_password`), so this takes the Quake/QW spelling. |
| `sv_allowlist` | `""` | Player ids (64-char SessionAuth fingerprints) allowed to **play**. Space, comma or semicolon separated. |
| `sv_allowlist_file` | `""` | A file in the user data dir with more ids, one per line, `#` comments. Re-read when it changes (checked every 2 s). |
| `sv_maxspectators` | `-1` | Watch-only clients allowed at once, in a pool separate from the `maxplayers` seats: `-1` = automatic (a quarter of `maxplayers`, at least 2, at most `maxplayers`), `N` = N, `0` = no spectators at all (see "Players must play" below). Read at start to size the transport. |
| `sv_relay_address` | `""` | `host:port` of the relay. Spectators are redirected there. Also implies "no spectators here". |
| `password` (client) | `""` | What a client answers with. `--password <text>` sets it for one run. Private, not saved. |
| `cl_connect_spectate` (client) | `0` | Connect as a spectator. `--spectate` sets it for one run. |

**The handshake tails** (`HandshakeWire`; protocol version deliberately NOT bumped): `HandshakeRequest` gains
`u8 intent` (Play/Spectate; absent = Play), `HandshakeChallenge` gains `u8 flags` (bit 0 = password required),
`HandshakeAuth` gains a `u16`-prefixed password proof, and the new `HandshakeRedirect = 6` carries `string
address, string reason`. Every tail is optional on read and older readers never look past the fields they know,
so old and new builds still interoperate. The redirect is followed by a plain `HandshakeReject` naming the relay,
which a current client never reaches (it acts on the redirect first) and an older client shows instead of
hanging. A version bump would have changed `BuildParity` and made playdemo refuse every demo recorded before it.

**The password never crosses the wire.** The proof is `HMAC-SHA256(password, "vortex-join-v1" ‖ challenge ‖
publicKey)`. Binding the single-use challenge stops replay, and binding the key stops it being lifted onto
another identity. The server only asks for a proof when it has a password, so a client does not give every
server it visits a proof of its saved password to guess at offline. A weak password can still be guessed
offline from one captured handshake, so the docs ask for a long one. Wrong passwords slow down the RATE of
password checks, never lock anyone out (`JoinFailureThrottle`). The key is the network: an IPv4 address, or an
IPv6 /64 (one host can hop addresses inside its /64). Three wrong passwords are free; each further one makes the
key wait 2 s, then 4, 8, 16, capped at 30 s, before its next password is checked, and an early attempt is
refused with the seconds left, its proof unread. Ten quiet minutes or a right password clear the count. So a
guesser gets about two checks a minute, and a real player behind the same carrier NAT waits at most 30 s for a
turn instead of being shut out. An allowlisted player spends from a budget keyed by their verified identity
rather than their network, so a NAT-mate's guessing never delays a listed duelist. The answer to a wrong
password is also held back 1 s (a per-attempt cost). A missing password is not counted, because that is a
player who has not set one yet, and counting it would slow down a whole NAT. Residual risk: with no allowlist, a
guesser on the same NAT who retries the instant the wait ends wins most races for the next check against a
player retrying by hand; the wait is bounded, the race is not.

**Rules, in order** (`JoinAccess`):

1. **Spectate intent.** If a relay is set, redirect, before any password check, so a fan never needs the
   players' password. If no relay is set, `sv_maxspectators 0` refuses, a full count refuses, and the password
   applies. An admitted spectator is **watch-only for the whole connection**
   (`ClientManager.ClientInfo.SpectatorOnly`): `join` and the autojoin both refuse it, because it never passed the
   player allowlist.
2. **Play intent, password.** If no password was sent and a relay is set, redirect: this is most likely someone
   who clicked the server in the browser. If a wrong password was sent, refuse (never redirect), so the player
   learns the password was wrong.
3. **Play intent, allowlist.** If the player is not listed, redirect when a relay is set, otherwise refuse with
   the player's own id in the message so they can send it to the operator.
4. **Players must play** on a server that takes no spectators (`JoinAccessPolicy.SpectatorsRefused`:
   `sv_maxspectators 0` or a relay set). Without this rule "no spectators" would bind only clients honest enough
   to announce Spectate; a client sending the default Play intent would be admitted and, since remote clients
   are not autojoined at `sv_spectate 1`, sit as an observer of the omniscient view for the whole match. So a
   play-intent client there is admitted only when the match has a free player slot (`FreeSlotsForStatus() > 0`),
   else redirected (relay) or refused; once admitted it carries `ClientInfo.MustPlay`: the delayed autojoin puts
   it into the match regardless of `sv_spectate`, and `spectate` is refused (pointing at the relay when set).

**Seats versus the spectator pool.** Watch-only spectators do not count against `maxplayers`
(`ClientManager.SeatCount` excludes them; so do `FreeSlotsForStatus` and the bot fixcount's slot ceiling). The
transport is opened with `maxplayers + SpectatorPeerReserve(sv_maxspectators)` connections, and the cap a join
is judged against is clamped to that reserve, so a watcher never consumes a connection a player needs. The
reserve is fixed when the port opens (ENet sizes its peer table once): raising `sv_maxspectators` at runtime is
clamped to it. The automatic size (`-1`) was one per seat, which doubled the connection count, and so the
possible snapshot load, of every server that left the default alone; it is now a quarter of the seats, at least
2 (`JoinAccessPolicy.DefaultSpectatorReserve`).

The listen host's own client always passes, so an operator is never locked out by their own password. The master
announce's `PasswordProtected` now reports `sv_password`.

**The client side.** `ClientNet` exposes `RedirectAddress`, and `NetGame.TryHandleRedirect` hands it to Shell,
which follows it with a fresh session (new map load, new world). `RedirectTrail` is the loop guard. It starts
fresh on every connect the player asks for (`BeginConnect`; a map reconnect on the relay keeps it), refuses an
address already visited in any spelling (`localhost` = `127.0.0.1`, default port filled in, case folded), and
caps the chain at 2 hops. Because the client follows without asking, it also refuses targets on a system port
(below 1024) and local-network literals (loopback, RFC 1918, CGNAT, link-local, IPv6 ULA, multicast) unless the
server the player chose is itself local; a redirected connect always sends Spectate and no password
(`RedirectTrail.JoinSettings`), so a hostile redirect target cannot collect a proof of the saved password; and
the reason is cut to 512 characters. A target given as a NAME is resolved once, with a 1.5 s timeout
(`RedirectTrail.Resolver`, `DnsResolver`), before the local-network check: if any answer is local the redirect is
refused, if the lookup fails or times out it is refused, and otherwise the client connects to the checked
address (IPv4 preferred), not to the name, so a second lookup cannot rebind it to a private address. A LAN name
typed by the player counts as a local origin when all its answers are local. The lookup blocks Shell for at most
the timeout, once per redirect, behind the loading screen. A loop through a name back to an address already
visited is caught by address too. A refusal goes to the normal connection-failed dialog with both the server's reason and the guard's.

### 18.3 Uplink protocol (implemented)

Every uplink message is one reliable ENet datagram, `u8 RelayMessageId` followed by the body
(`RelayMessages.cs`). Each `TryRead` refuses truncated input, trailing bytes, oversized strings, wrong-length
nonces or proofs, and non-finite or out-of-range floats. The relay faces the internet, so a refusal drops the
link. It never yields a half-filled message.

```
server                                           relay
  Hello(magic "VXRL", ver, parity, Ns, name, map, gametype) →
                                               ← Challenge(ver, Nr)            | Reject(code, reason)
  Auth(HMAC_k("…server" ‖ Ns ‖ Nr ‖ parity)) →
                                               ← Accept(stream, HMAC_k("…relay" ‖ Ns ‖ Nr ‖ parity ‖ stream))
                                                 | Reject(BadKey, …)
  StreamConfig(delay, min, chat) →     (after Accept, and again on any change of the three cvars)
  StreamHeader(.xgd header bytes) →    (once per link; Kind = Relay)
  Frame(type, tick, time, payload) →   (every demo frame type the recorder writes, encoded once)
  Marker(DemoMarker) / RosterEntry → (timeline markers, late joiners)
                                               ← Ack(cumulative bytes)       (each relay frame with new data)
                                     ← SpectatorChat (only when chat policy allows)
  Bye(reason)                        ↔ Bye(reason)
```

F2 message ids (`RelayMessageId`): `Ack` 7, `Frame` 16, `StreamHeader` 17, `Marker` 18, `RosterEntry` 19
(`RelayFeed.cs`). `PlayerChat` (32) is reserved and never sent: public chat rides the feed as ordinary Event
frames, so it reaches each viewer exactly when that viewer's playhead passes it (§18.7), and the recording
gets it for free.

- **Transport** (`RelayUplink`, `RelayIngest`; ENet adapters in `game/net/RelayEnet.cs`). The relay listens for
  its match server on a port of its own (`sv_relay_listen_port`, default 26010, `--relay-listen`), separate
  from the viewers' game port. It admits one stream at a time (`Busy` to the rest, checked again when a
  handshake completes and at the stream header, so two servers racing in a resume window cannot both feed it),
  throttles failed handshakes per network with the join-password throttle (`RateLimited`), and optionally
  accepts only `sv_relay_upstream` (`--relay <address>`).
  **The port's slots cannot be squatted** (review round, 2026-12-17): any other address is refused the moment it
  connects, before it sends a byte; a network may hold at most 2 open handshakes (a third connection is dropped
  on connect); a connection silent for 10 s is aborted and counted against its network like a wrong key, so a
  network that keeps doing it waits up to 30 s before each next connection is looked at; a refused peer that
  does not finish closing is aborted after 2 s. The listener has 32 slots. Each connection feeds only the stream
  it opened: frames from a connection that no longer owns the current stream are refused, and only the feeding
  connection's loss marks the stream disconnected.
- **Back-pressure.** The relay acks the bytes it has received; the server keeps at most 4 MiB unacknowledged
  in flight and stages the rest. Past 8 MiB staged, it drops the backlog's frames (markers and roster entries
  survive) and forces a keyframe, which resynchronizes the relay completely. The sim never blocks on the link.
- **Reconnect.** 1 s doubling to 60 s, ±20 % jitter, reset on success; 120 s after a refusal that will not
  change by retrying (bad key, build or version mismatch, relay not configured). Every new link starts with a
  keyframe followed by every sticky state block (the uplink sink keeps the newest block per channel while the
  link is down), so a relay that comes up mid-match has a scoreboard at once. A link that drops and comes
  back within 60 s with the same map resumes the same stream (same buffer, same recording); a clock that went
  backwards (the map restarted) starts a new one. While the link is coming up (or after a back-pressure drop) the
  sink holds every tap that is not the forced keyframe itself: an event or marker encoded then would carry the
  tick before the gap. State blocks ride the keyframe's re-emit; the partial tick's events are part of the gap.
- **The end of a stream.** When the 60 s pass with no server back, the stream ends (`RelayStream.Ended`): its
  recording is finalized (index and trailer written, so a later crash of the relay cannot truncate it),
  `relay_status` says so, and viewers keep the buffered match. A server that returns after that starts a new
  stream.

- **Mutual authentication** (`RelayAuth`, `RelayUplinkHandshake`, `RelayListenerHandshake`). The server proves
  the key so nobody else can push a fake match into the relay. The relay proves it back so the server never
  streams an omniscient, possibly zero-delay feed to an impostor answering on the relay's address. The proofs
  are directional, and bound to both nonces, the build parity and (for Accept) the stream id. The key never
  crosses the wire. Both ends refuse a key shorter than 16 bytes, because a short shared secret can be guessed
  offline from one captured handshake.
- **The magic** lets the relay tell a stray native client or a port scanner (`NotARelayClient`) from a real
  server at the first packet.
- **Reject codes:** `NotARelayClient`, `VersionMismatch`, `BuildMismatch`, `BadKey`, `Busy`, `NotConfigured`,
  `RateLimited`.

### 18.4 Delay and the ring buffer (F2, implemented)

- **Rule** (`RelayDelay.Effective`, `RelayStreamConfig.FromCvars`): the delay is `max(sv_relay_delay,
  sv_relay_delay_min)`, each first made finite and clamped to `[0, 3600]`. NaN and negative values read as 0, so
  a broken cvar can never go below the floor. **Zero is legal.** The relay re-checks `delay ≥ min` on read
  (`RelayStreamConfig.IsValid`), so a server bug cannot lower the floor.
- **Changing the delay mid-match.** Making it longer is immediate: the live playhead pauses until the buffer
  covers it. Making it shorter **never jumps ahead**. The relay plays at normal speed (or up to 1.25× if the
  operator opts in) until it reaches the new delay. A jump would show viewers a cut and would leak, all at once,
  everything that happened in the skipped span.
- **The buffer holds encoded frames, not decoded sets** (the §15 rule): keyframes plus deltas exactly as
  `DemoRecorder` writes them, plus the raw event packets with their timestamps. Its length is `delay + DVR
  window` (default DVR window 10 min), bounded in bytes as well as seconds. The oldest whole keyframe group is
  evicted first.
- **The relay-side source** is a new `IReplayEntitySource` over the buffer. Its playhead is `upstream time −
  delay` on the relay's own real-time clock (the two-clock model of §3, with "speed" fixed at 1 for the shared
  timeline). Events fire forward-only in the `(t_prev, t_now]` window (§7).
- **Streaming codec (implemented).** `DemoFrameEncoder` is the one keyframe/delta/state/angle encoder;
  `DemoRecorder` and the uplink sink (`RelayUplinkSink`) both drive it, so the feed and a `.xgd` carry the same
  frames byte for byte. `DemoFormat.StreamWriter`/`StreamReader` read and write the container on streams that
  cannot seek (no index, no trailer; the file reader recovers such a file by scanning), and the header has a
  byte form of its own (`EncodeHeader`/`TryDecodeHeader`) for the uplink. `DemoPlayback` reads any
  `IDemoFrameSource`, a live, growing buffer included. A late-joining relay viewer starts at the newest
  keyframe at or before the playhead.
- **Implementation.** `RelayFrameBuffer` keeps encoded frames with a keyframe index and the markers. Its
  `View` hides everything past the **horizon** (the delayed live instant): frames, keyframe lookups and
  markers alike, so neither a playback nor a marker list can leak what the delay hides. Eviction takes whole
  keyframe groups, only behind the horizon, so the delay is always kept and the byte cap
  (`sv_relay_buffer_mb`) shrinks the rewind window first. `RelayLiveClock` is the shared playhead: it never
  goes backwards and never jumps; it holds while the delay grows, and drains a shortened delay at
  `sv_relay_catchup` (1 to 1.25×, default 1) with an always-on 2 % drift correction for link jitter (owner
  may prefer another default; see §18.12). **A hole in the feed is stepped over** (`RelayLiveClock.SkipGap`):
  after a blip the stream resumes with a gap in server time; when the next frame after the playhead is more than
  1 s ahead, the playhead moves up to it (never past the delayed target). The hole holds no frame, event or
  marker, so nothing is skipped or shown early, and the delay is back to its setting as soon as the playhead
  reaches the gap, rather than staying a blip's length too long for a long time.
- **Roster catch-up obeys the delay too.** A late joiner's roster entry is stamped with the newest frame's time
  and joins the header roster (which name lookups and the marker list read) only when the playhead reaches it.

### 18.5 Per-viewer DVR (F2, implemented)

Every relay viewer has their own **`IReplayTimeline`** (the interface T76 defines for replay control: seek,
speed including negative, pause, step) over the relay's shared buffer. By default it is locked to the live
delayed playhead. A viewer who rewinds or pauses detaches onto their own playhead, which can never pass the
shared live playhead (they cannot see further ahead than the delay allows), and "go live" re-attaches them.

Viewer timelines are server-side on the relay, because the relay builds each viewer's snapshot. Detached viewers
cost one decode-from-keyframe per seek. Viewer time control never touches other viewers, and it keeps the §9
rule that shared multi-viewer time control stays deferred.

**As built (`RelayViewers`).** Viewers at the live edge share ONE playback (the cheap, common case: a crowd
watching live costs one sample per tick). A viewer who pauses, rewinds, slows or seeks detaches onto a private
`DemoPlayback` over the same buffer, aligned silently to the live instant (no marker, nothing cleared: the
picture did not jump). Its playhead is clamped to the shared live one; reaching it while playing, seeking past
it, or `demo_live` re-attaches, with a jump marker sent to that viewer alone and its next snapshot flagged
Teleported. A viewer's marker generations keep rising across detach and re-attach, so the client's dedupe never
drops a real seek. Speeds above 1× at the live edge are refused with a reason. A detached viewer whose instant
falls out of the window is moved to the oldest instant with a Seek marker. `ServerNet` routes per viewer
(`IReplayPeerRouter`, `ServerNet.Relay.cs`): entities, score blocks, match clock and events come from the
viewer's own source when it has one, and so does the Onslaught radar graph. Caps: `sv_relay_dvr_viewers` (default 16) detached at once, the rest stay
live and are told why; `sv_relay_dvr_seconds` (default 600) of rewind. The viewer count itself is the relay
host's ordinary slot count (`maxplayers` + `sv_maxspectators`), not a separate cvar. The §15 decoded-keyframe
cache shared between viewers is NOT built: each detached viewer decodes from its own keyframe (§18.12).

**Commands.** A relay viewer's `demo_pause`/`demo_seek`/`demo_speed`/`demo_slower`/`demo_faster`/`demo_step`/
`demo_time`/`demo_markers`/`demo_bookmark_next`/`_prev`/`demo_live` arrive as client commands (they are in
`ClientCommandRegistry`'s allowlist) and move only the caller's timeline. On any other host a remote caller's
time control is refused. `demo_at`/`demo_at_clear` stay host-console only: a trigger runs a console command with
the host's privilege.

**The client's marker gate.** The accept carries a replay flag after the warpzone key (bit 0, written by any
host whose `ReplaySource` is set); `ClientNet.ServerAnnouncedReplay` feeds
`ReplayDiscontinuityPolicy.ViewerAcceptsMarkers`, which closes the T76 seam: a remote relay viewer applies
markers, a live-play server still cannot blank a player's effects.

The per-viewer seek has the same correctness needs as replay (`ClearTransients` on a cut, Teleported on folded
ticks, the event id remap), which is why F2 waits for T76.

**Verified 2026-12-17 (feature-demo-merge).** A relay viewer's jumps reach their client on the local replay's own
path: the marker a DVR `Seek`/`Step`/rewind raises (or the relay's jump marker on going live, or the Seek of an
eviction from under a pause) passes the gate on the handshake flag, then `ReplayPresentationReset` → the sink's
`ClearTransients` and `CameraCut` → `CameraDirectorHost.TimelineDiscontinuity` → the active director's
`OnTimelineDiscontinuity` (the action camera restarts cold, a script reports a cut). For a seek to the same instant
the client sees the same call sequence (clear, cut, the same rebuild records, finished) as a local replay's
(`RelayDiscontinuityParityTests`). One difference, by design: a relay viewer's client does not reseed T65's visual
streams on a marker (`NetGame.OnReplayDiscontinuity` reseeds only when it hosts the replay: it has no demo header
to seed from), so effects after a relay seek are not repeatable the way a local replay's are.

**Viewer control bar (owner decision 2026-12-17: yes; implemented 2026-12-17, branch `demo/relay-bar`).** A remote
viewer's client drives the ordinary `ReplayControlBar` over `RelayTimelineProxy` (`src/VortexArena.Net/Relay/`), an
`IReplayTimeline` whose reads come from a new relay-to-viewer message and whose writes are the viewer's own `demo_*`
client commands, so the bar can do nothing the console could not.

- **The message** (`NetControl.RelayTimeline` = 43 (42 is `ReplayFollow`, T78), defined as `RelayTimelineWire.Control`). Kind 1, state: `u16
  sequence, u8 flags (paused, detached), u32 playhead ms, u32 live edge ms, u32 buffer start ms, f32 speed, f32
  delay, f32 tick, u32 marker digest` (33 bytes with the control byte: `RelayTimelineWire.StateBytes`). Kind 2, markers: `u32 digest, u16 count
  (≤ 256, the newest kept), count × (u32 ms, u8 source, u8 kind)`, only markers the delay has reached and still inside
  the buffer (`RelayViewers.TimelineMarks`). Kind 3, match events (2026-12-21), **incremental**: `u32 epoch, u32 first
  sequence, u16 count (≤ 64), count × (u32 ms, MatchEvent payload)`. The relay's buffer numbers every event of a
  stream (`RelayFrameBuffer.EventEpoch` changes per stream); each viewer is sent, reliably, at most one message per
  broadcast of the events the delay has reached from where it left off, so a late joiner catches up in bounded steps
  and nothing is resent. The viewer skips sequences it has, restarts its list on a new epoch, and drops events older
  than the buffer's start. Decoding checks every count and string length against the packet before allocating. Times are whole milliseconds (cannot carry NaN; 30-day cap). Decoding
  refuses truncation, unknown kinds, non-finite or out-of-range floats, a buffer start past the live edge and an
  oversized marker count (before allocating); a stray playhead is clamped into the buffer; trailing bytes are
  ignored so a field can be appended.
- **Feature flag, no protocol bump.** The client appends `u8 client features` to its `HandshakeRequest` after the
  intent (`HandshakeWire.ClientFeatures.RelayTimeline`); a relay answers with bit 1 of the accept's flag byte
  (`HandshakeWire.AcceptFlags.RelayTimeline`) and sends the message to that client only. An older client sends no
  byte (none) and reads only bit 0; an older relay never reads the byte and never sets bit 1, so the client builds
  no bar. Non-relay hosts have no publisher and never send it.
- **Rate** (`RelayTimelinePublisher`, Godot-free): a periodic state at `sv_relay_timeline_rate` Hz (default 4, 1 to
  20, 0 = off) on the unreliable channel; a change (pause, speed, detach or re-attach, a playhead more than 0.5 s
  from where the last message predicted, a new marker digest) reliably at once but at most every 0.1 s per viewer.
  The client drops a state older than the last one by sequence (the channels reorder). The marker list is rebuilt at
  most once a second, shared by all viewers, and sent reliably to each viewer whose last list differs. Sent after the
  per-viewer events of the same broadcast, so a jump's marker reaches the client before the state that shows it.
- **The proxy.** Extrapolates playhead and live edge at the viewer's speed between messages, at most 1.5 s past the
  last one (a silent relay freezes the bar), and after 3 s with no state the window counts as unknown again and the
  bar hides (`StaleAfterSeconds`: `sv_relay_timeline_rate 0` set while viewers watch, a stream gap, the stream's
  end). Scrubbing is clamped to the buffer (`IReplayLiveWindow`: earliest instant to live edge); a target within
  0.25 s of the live edge (`LiveSnapSeconds`, not one tick: the slider's maximum is the previous frame's edge, it
  rounds to its step, and the client's edge trails the relay's by the latency) sends `demo_live`, and the bar itself
  treats its right end (within two pixels) as the live edge now (`ReplayBarLayout.ScrubTarget`). While a go-live is
  unanswered the bar shows the moving live edge, and the first live state clears it whatever edge it carries. Seeks are coalesced to one per 0.25 s, newest
  target winning, so a drag stays under the relay's client-command flood limit (8 per second by default); the bar
  shows the target until the relay's answer arrives (or 1 s). It raises no discontinuities of its own: the relay's
  markers already reach the client through the accept-flag gate.
- **The bar** (`game/hud/ReplayControlBar.cs`, layout and text in `ReplayBarLayout`): scrub range = the window, a
  LIVE button (`demo_live`, lit while live), "LIVE (30 s delay)" or "9:12 (-1:36)", marker ticks drawn over the
  slider (bookmarks tall and gold, automatic marks short; inset by half the grabber's width, so a tick sits under
  the grabber showing the same instant, and drawn behind it). Hidden until the first state and again when states
  stop; keys inactive while hidden. Built by `NetGame.PumpRelayViewerBar` (`relay.viewerbar`, nested in
  `ng.process`; the bar's own scope stays `replay.bar`). The relay side's per-broadcast work (`SendRelayTimelines`
  and the publisher) is `relay.timeline`, nested in `server.tick`.
- **Refused seeks name the buffer.** `IReplayLiveWindow` is implemented by the relay's per-viewer timeline as well:
  a `demo_seek` or bookmark jump the relay refuses with no reason of its own prints
  `cannot move to T; the relay holds A to B (you are at C, D behind live)` (`ReplayLiveWindowText.SeekRefused`)
  instead of a file replay's "no seekable frame"; a bookmark the buffer has forgotten is skipped ("no earlier
  bookmark in the relay's buffer (A to B)"), and one whose pre-roll reaches before the buffer lands on its start. A
  viewer's seek before the relay shows anything now carries the "not showing the match yet" reason. When the relay
  has a reason (the DVR is full, the delay has not elapsed), that reason is the only line: `demo_seek` (and so the
  scrub and the PgUp/PgDn/Home keys) takes it through `ReplayTimelineCommands.Run(..., seekRefusal)` as the bookmark
  jump does, instead of printing the bounds line before it.

### 18.6 Recording at the relay (F2, implemented)

The relay records the stream it receives to `.xgd` with the same `DemoRecorder` frame codec. That is the
**undelayed** stream (the delay is a presentation rule, and the file is for afterwards), and it is written as
frames arrive. As built (`RelayRecorder`, `sv_relay_record`, `demos/relay_<date>_<map>.xgd`, with `_2`, `_3`, ...
when that name is taken: a recording is never overwritten): frames are
written as received, never re-encoded; the trailer (keyframe index, final roster with catch-up, markers, loop
index and sound list read from the event frames, models read from keyframes) is completed like the recorder's.
A resumed stream keeps writing the same file. A match server with `sv_autodemo` keeps its own recording. The relay copy is the one spectators
and casters can get at, without access to the match server. The recording stamps `DemoKind = Relay` and the
stream id (format v3, T78).

### 18.7 Chat path (F2, implemented)

- **Players to the relay:** public chat said on the match server goes up the uplink in the feed itself, as the
  Event frame a recording would hold (`DemoKind.Relay`: `DemoChatPolicy` keeps public chat only). The relay
  shows it to every viewer when that viewer's playhead passes the line's timestamp, so chat stays in step with
  the delayed picture and does not spoil it. Team chat and private messages never leave the match server: the
  server's tap is a `DemoSinkFanOut`, and each sink applies its own kind's policy (`IDemoSink.RecordChat`), so
  the server's own recording may keep team chat while the uplink never carries it.
- **Spectators to the players** (`sv_relay_chat 1`, `RelayChatPolicy.SpectatorsToPlayers`): the relay forwards a
  viewer's public line as `SpectatorChat`, and the match server shows it marked as coming from the relay (a
  `[relay]` prefix; the sender name is display text, never an identity). With `sv_relay_chat 0` (the default),
  spectator chat stays on the relay, and the match server drops any `SpectatorChat` it receives.
- **Rate limits:** the relay applies the game's own chat flood rules per viewer, and the match server applies a
  second, aggregate limit to `SpectatorChat` (for example 1 line/s with a burst of 5). A crowd cannot flood the
  players even through a compromised relay. A spectator's line reaches players live, not delayed, so it carries
  no game information the spectator could not already see in their delayed view.

### 18.8 Security

- **The relay key** is a private cvar on both ends, at least 16 bytes. It authenticates in both directions
  (§18.3). The uplink is **not encrypted** after the handshake (ENet has no confidentiality), so someone on
  the path between match server and relay can read the feed. That feed is the omniscient, undelayed stream.
  Run the relay next to the match server, or over a VPN or tunnel, when the delay matters competitively. An
  encrypted uplink (DTLS, or a session key derived from the handshake HMACs) is the follow-up if that is not
  acceptable.
- **The relay holds the undelayed stream.** Whoever operates the relay can ghost. The delay protects against
  spectators, not against the relay operator. The match operator chooses the relay by giving it the key.
- **Rate limits.** The match server rate-limits wrong join passwords per network, IPv6 by /64 (§18.2). The relay
  throttles failed uplink handshakes per network the same way (`JoinFailureThrottle`,
  `RelayRejectCode.RateLimited`), caps viewers with its slot count and DVR viewers with `sv_relay_dvr_viewers`,
  applies the game's chat flood rules per viewer, and the match server applies `sv_relay_chat_rate`/`_burst`
  to the aggregate (§18.7).
- **Untrusted input.** Every uplink codec refuses malformed input instead of throwing. Redirect addresses from a
  server are length- and character-checked before the client resolves them (`HandshakeWire.TryReadRedirect`),
  and `RedirectTrail` stops redirect loops.

### 18.9 What legacy and DarkPlaces clients cannot do

- A **stock Xonotic / DarkPlaces client** cannot join a native match server or relay at all. ADR-0011 rules out
  DP interop on the native wire, so it gets no redirect, no password prompt and no relay viewing.
- A **Vortex client in legacy mode** (joining stock servers) has no relay concept. A stock server has no
  `sv_relay_address`, and DP's protocol has no redirect message (DP's `reject` carries only text).
  `SvServer` (the in-repo DP-protocol server) has no demo sink, so a relay for legacy matches would need a
  separate DP svc-stream fan-out. That is out of scope for v1.
- **Legacy `.dem` recordings** made on a stock server are not relay streams and cannot be re-broadcast through a
  relay.

### 18.10 Dependencies and what the stream does not carry yet

- **T76 (replay-core)** is a prerequisite for F2. The relay's buffer source must run `Advance` and its event
  drain on the sim thread (bug #1 in the 2026-12-16 plan), and remap entity ids inside event packets (bug #2).
  Without those, every relay viewer sees the torn entity sets and mis-keyed loop sounds that replay has today.
  Per-viewer DVR also needs T76's `IReplayTimeline`, `ClearTransients` and Teleported fixes.
- **T78 (format v3)** supplies the score blocks and per-player view angles, which the relay HUD and first-person
  follow need. Landed 2026-12-16: `IDemoSink` gained `RecordViewAngles`, `RecordState` (score info, scoreboard,
  match clock, radar links), `AddMarker` and `Kind` (default no-ops, so a fan-out sink compiles before it forwards
  them), and the playback side is `IReplayStateSource`; a relay buffer should implement the same two seams.
- **Untapped messages.** The `IDemoSink` tap today records only the per-tick entity set
  (`ServerNet.BroadcastSnapshots` → `RecordTick`), the unfiltered effect bundle (`FlushEffects`), broadcast
  sound bundles (`FlushSounds`), and broadcast notifications (`FlushNotifications`, NOTIF_ALL/ALL_EXCEPT only).
  Everything below goes out only through per-peer `SendPacket` or embedded snapshot blocks, so the relay would
  not have it (from `game/net/ServerNet.cs`, 2026-12-16):

  | Message | Where | Relay needs it? |
  |---|---|---|
  | `MatchState` (match clock, warmup, overtime) | `SendMatchState` | **Yes**: timer panel — **tapped (T78 State)** |
  | `ScoreboardBlock` / `ScoreInfoBlock` (in-snapshot) | `BroadcastSnapshots` | **Yes**: scoreboard — **tapped (T78 State)** |
  | `GametypeStatusBlock` (in-snapshot, per-peer) | `BroadcastSnapshots` | **Yes**: mode HUD — **tapped (State 5, spectator's view)** |
  | Owner block: stats, inventory, accuracy, view location, weapon rings, pressed keys | `WriteOwnerBlock` | **Yes** for first-person follow — **tapped (State 9, per player: health, armor, weapon, respawn, keys, rings, inventory; not accuracy, punch or view location)** |
  | `MoveVarsBlock` (in-snapshot) | `BroadcastSnapshots` | No (spectators do not predict) |
  | `ServerPrint` (chat, `bprint`, vote/ban notices) | `BroadcastPrint`, `SendChatToPlayer` | **Yes**: the chat path (§18.7) taps it separately — **player chat tapped (T78, `Commands.ChatRecorded`)**; `bprint` notices are not |
  | `FireballBlast` (reliable BFG sphere) | `FlushFireballBlasts`, `SendActiveFireballBlasts` | **Yes**: visual — **tapped (T78 event)** |
  | `EventBundle` attached-damage hits (per-peer, visibility-filtered) | `SendAttachedDamage` | **Yes**: visual — **tapped (event, omniscient set)** |
  | `SoundBundle` to one player (`SendSoundToPlayer`) | targeted | No (personal) |
  | Targeted notifications (NOTIF_ONE, team) | `FlushNotifications` | No (personal), except team-wide ones a caster may want |
  | `Waypoints` (per-peer, team-filtered) | `SendWaypoints` | **Yes**: objective sprites — **tapped (State 7, spectator rule set)** |
  | `RadarLinks` (Onslaught) | `SendRadarLinks` | Yes, for Onslaught — **tapped (T78 State)** |
  | `ItemsTime` | `SendItemsTime` | **Yes**: spectators get item timers — **tapped (State 6)** |
  | `MapVote` | `SendMapVote` | Yes: intermission ballot (view-only) — **tapped (State 8, no own vote)** |
  | `ClientInit` constants | `SendClientInit` | **Yes**: once per stream (hook/arc origins, fog, serverflags) |
  | `WarpzoneState`, `WarpzoneCameraPoses` | `SendMapPortals`, `SendWarpzoneCameraPoses` | **Yes**: rendering through portals |
  | `OnslaughtDestruction` | `SendOnslaughtDestruction` | Yes, for Onslaught |
  | `MinigameState` | per participant | No |
  | `EditorOp` | editor gametype | No |
  | `ScoreboardIgnores`, `QuickMenuFile`, `OnslaughtRadar`, `FixAngle`, `JoinNotice`, `ModFrame` | per-peer | No |
  | `SoundPrecache`, `MapTransition` | per-peer / announce | Yes: the relay forwards a map change as a new stream segment |

  F2 carries exactly the demo frames, so a relay viewer gets exactly what a demo viewer gets: everything marked
  tapped above, plus the entity set, effects, broadcast sounds and notifications. The recorder-gaps pass
  (2026-12-17) closed the mode HUD, the followed player's HUD, item timers, waypoints, attached damage and the
  map vote, in the recorder, so the relay carries them with no relay code (`RelayLiveStateTests`). **Still open**
  (not in the owner's list for that pass): `ClientInit` constants, warpzone state, the
  team-wide targeted notifications, `bprint` notices, and in the followed HUD the accuracy table, view punch and
  view location; each needs a channel or event of its own, added to the recorder rather than to the uplink. The relay host
  sends its own `ClientInit` and warpzone state from the map it loaded, which covers the static half of those
  two. Id 18 is now `Marker`; no `MatchBlock` message is planned.
  **Mode panels (closed 2026-12-19).** Race, CTS and Assault now have a per-player block (`ModeHud`,
  `NetControl.ModeHud` = 44), sent live to the player and their spectators and recorded as keyed channel 10
  (`PlayerModeHud`): lap timer, checkpoint splits, records, and the Assault role. It is not a
  `GametypeStatusBlock` kind, because older clients cannot skip an unknown kind inside the snapshot. Onslaught has
  no panel of its own in Xonotic; its generator destruction sequence is recorded as channel 11
  (`OnslaughtDestruction`) and sent again after a seek. Older builds skip both channels.

### 18.11 Testing

- **Implemented:** `JoinAccessTests` (password right, wrong and missing; allowlist; spectator slots, including
  0; redirect issued; the handshake tails; the redirect loop guard; the wrong-password throttle),
  `SpectatorOnlyJoinTests` (a watch-only client cannot `join` and is never autojoined), and `RelayProtocolTests`
  (every message round trip, malformed-input refusal, the mutual handshake end to end including wrong key,
  build mismatch, unconfigured relay and an impostor relay, and the delay rule).
- **F2 (implemented, `tests/VortexArena.Tests/Relay/`):** `DemoStreamingTests` (the codec on non-seekable
  streams, header bytes, the recorder writing exactly the encoder's frames, the fan-out's per-sink chat
  policy), `RelayBufferTests` (the buffer, the horizon gate for frames and markers, eviction, the live clock:
  zero delay, a delay, growing and shrinking it, drift; the feed codecs), `RelayViewersTests` (shared live
  playback at delay 0 and above, events never past the delayed instant, per-viewer detach, seek, go-live with
  rising generations, the live-edge clamp, the cap, eviction rescue), `RelayUplinkTests` (the handshake over an
  in-memory link, wrong key, impostor relay, backoff, resume after a blip, `Busy`, the upstream allowlist, the
  handshake timeout, back-pressure drop and keyframe resync, spectator chat policy and rate limit both ends,
  team chat never in the feed, state blocks on a late link, the relay recording, and an end-to-end loopback:
  server sink fan-out → uplink → ingest → buffer → viewers, compared with the server's own recording at the
  same instant; the first frame after a relink or a resync checked on the wire to be a keyframe), and the review
  round's `RelayIngestHardeningTests` (refusal on connect, the per-network handshake cap, silent connections
  throttled and aborted, the close grace, the upstream getting in under a flood, two servers racing a resume
  window, a dead stream finalized, a return after it, taps held across a relink, an overflow inside the keyframe
  write, recording names that never collide), `RelayGapAndRosterTests` (the gap skip, roster gating),
  `RelayLiveStateTests` (the recorder-gap channels and every player's HUD through uplink → buffer → live and DVR
  viewers; a player who left while the link was down, or before the first link, absent from the next link's first
  keyframe; attached damage through the relay, remapped and rebased; a leave on the tick the sink changes still
  tombstoned in the uplink),
  `DemoGoldenBytesTests` (a recording byte-identical to the pre-split recorder's, by SHA-256), and
  `RelayTimelineBarTests` (the control-bar message: round trip, clamping, every truncation, hostile floats and
  counts, unknown kinds, sequence wraparound; the handshake feature tail; the send schedule; the proxy against a
  real relay's viewers: live edge, scrub clamped to the buffer, go-live, coalesced drags, pause and speed, stale
  messages, extrapolation cap; the refused-seek and forgotten-bookmark replies). The harness drives
  the Godot-free half; `ServerNet`'s per-viewer routing and the ENet
  adapters are exercised only in a real run (manual checklist in the F2 report).

### 18.12 What F2 left open

- **Master announce field.** The modern master lane's wire (`Conductor.Protocol`) is vendored and must stay
  byte-identical upstream, so a "this is a relay" announce field needs an owner decision. Relays are shown
  through getinfo keys instead (`vx_relay` on a match server, `vx_relay_of` and `vx_relay_delay` on a relay;
  `ServerBrowser` reads them). A row's "watch on relay" button is not built.
- **Catch-up default.** `sv_relay_catchup` defaults to 1 (drift correction only); the spec allowed up to 1.25×
  opt-in. An owner call whether to default higher.
- **Shared decoded-keyframe cache** (§15) between DVR viewers: not built; each detached viewer decodes alone.
- **Viewer UI:** done 2026-12-17 (§18.5 "Viewer control bar"). Still open there: `demo_bind` cannot edit a relay
  viewer's replay keys (it is a replay-host command; the shipped keys apply), and a local replay's bar draws no
  marker ticks (`DemoPlayback` does not implement `IReplayTimelineMarks`; a one-adapter follow-up).
- **Untapped messages** (§18.10): the same gaps as demos; the recorder-gaps pass (2026-12-17) closed all but
  `ClientInit`, warpzone state and the targeted notifications (the mode panels followed on 2026-12-19). A relay viewer now follows
  a player with that player's HUD (`camera_follow`, +attack / +attack2).
- **Encryption** of the uplink (§18.8): unchanged, still not encrypted.

---

## 19. Legacy `.dem` timeline (T81) (added 2026-12-16)

A DarkPlaces recording plays through legacy compatibility mode (`planning/specs/legacy-compat.md`): its own
`csprogs.dat` on the QuakeC VM, fed the recorded messages. T81 gives that playback the §9 time controls and the §8
camera directors. Owner decisions (2026-12-16): rewind is a restart plus a headless fast-forward (a snapshot after
signon is the follow-up); camera paths and the action camera override the client program's view at the renderer,
with the HUD and the viewmodel hidden; §1 is amended (format, not features).

Code: `src/VortexArena.Legacy/Replay/` (`DpDemoIndex`, `LegacyDemoTimeline`, `LegacyQuietPresentation`,
`LegacyDemoCvarJournal`, `ReseedableRandom`, `LegacyCamera.cs`), `LegacyClientSession` (seeding, fast-forward,
warm-up, step, hold at end, where a running command came from), `DpCommandBuffer` (untrusted text),
`game/legacy/LegacyGame.Replay.cs` (wiring), `game/legacy/GodotLegacyPresentation.Camera.cs` (the override). The
commands are shared with the native replay: `src/VortexArena.Net/Replay/ReplayTimelineCommands.cs`. Tests:
`LegacyDemoTimelineTests`, `LegacyDemoSafetyTests`, `LegacyCameraTests`, `ReplayTimelineCommandsTests`.

### 19.1 The timeline

- **Scan once.** `DpDemoIndex.Scan` reads the file once (0.01 s / 0.04 s for the bundled 2.3 MB / 13 MB
  recordings): every message that leads with `svc_time` is a stamp; a stamp that goes back by more than 0.5 s starts
  a new level, and the levels are laid end to end into one timeline (`Duration` = their sum). The median stamp gap
  is `TickSeconds` (what `demo_step` steps). A FNV-1a hash of the whole file is the seed (§19.2).
- **Time** is the session's client clock, mapped through the level the session is in (its own count of
  `svc_serverinfo`, or the index's level of the last message read, whichever is later: the index knows a level only
  from its first stamp-first message). Between a level's serverinfo and its signon it holds where the last level
  left it; before the first signon it reads 0.
- **Forward seek** reads forward without drawing (`LegacyClientSession.FastForwardDemo`): messages are parsed and
  handed to the client program, the clock jumps to the target, `CSQC_UpdateView` is not called, and the one-shot
  output of the skipped span is dropped (sounds, particles, effects, prints, centerprints; through
  `LegacyQuietPresentation` for the program's own). Persistent state still goes through: static sounds and
  entities, baselines, the music track, entity frames, stuffed text (run after each message, as in play).
- **Warm-up.** The last `WarmupSeconds` (1 s) before the target are read a recorded tick at a time with the program
  DRAWING each tick, unseen and unheard (`LegacyClientSession.DrawUnseen`; the quiet presentation drops the scene
  and the 2D drawing too then). What the program keeps from frame to frame - Xonotic's zoom smoothing, HUD fades,
  the entities it spawns to draw name tags - has then run in as in play; without it a seek landed zoomed in for
  half a second (`Seek_WithoutWarmup_StartsTheProgramsSmoothingOver`). About 30 `CSQC_UpdateView` calls a seek.
- **Backward seek** disposes the session and starts a new one (`LegacyDemoTimeline.SessionStarted` tells the owner,
  which re-hooks its handlers), then reads forward to the target as above. It lands on the state linear play
  reaches (§19.2).
- **Speed** 0.25–4×, multiplied with the viewer's `host_timescale` into the client clock's scale
  (`DpClientClock.ClientTimeScale`, applied after the 0.1 s frame clamp, demos only). `demo_speed 0` pauses.
  **A negative speed is refused** and the rate kept: every rewind frame would be a restart. `demo_seek -5` is the
  way back.
- **Step** pauses. A forward step goes by the session's own parse (`LegacyClientSession.StepDemoFrame`): the clock
  moves onto the next stamp the recording holds, so a frame whose stamp is not the first byte of its message (half
  of keybench's) is not skipped; it plays its frames through (with sound). A backward step goes to the stamp the
  index puts `n` frames before the one nearest the playhead, restarts, and is a `Step` discontinuity.
- **After a seek** the frame clock goes on from the moment the seek ended (`ResumeFrameClock`): the next frame
  moves the playback by its own length, neither stalling (a new session's first frame used to count as none) nor
  adding the seconds a long seek took.
- **Discontinuities** (seek, backward step) raise `IReplayTimeline.Discontinuity`: the presentation drops its
  transients (`GodotLegacyPresentation.ClearTransients`: particles, decals, lights in flight, entity sounds; static
  ambience and local sounds stay) and the camera director cuts.
- **The end.** A recording started from the menu holds on its last frame (`HoldDemoAtEnd`; the closing
  `svc_disconnect` that `CL_Stop_f` writes is the end of the file, not of the connection) and can be sought back
  from. One named on the command line (`--legacy-demo`) ends the connection as before, which scripts and the
  headless smoke wait for. A timedemo has no timeline.

### 19.2 Determinism: a seek lands where linear play does

Everything the client program could do differently on the second pass is pinned to the recording when the
timeline plays (`LegacyClientSession.DemoSeed` = the file's hash):

- **Random numbers.** The program's generator is reseeded from (seed, message number) before every message, from
  (seed, message number, clock) before every drawn frame, and from (seed, message number, −1) before `CSQC_Init`.
- **The time the parse sees.** DarkPlaces' `cl.time` during a parse depends on frame cadence; here it is the
  previous stamp of the recording, or the new one after a gap or a level change (`DeterministicDemoTime`).
- **Real time.** `gettime`, `cltime` and the one-second delay before a freed entity number is reused ran on the
  stopwatch: which number a new entity got depended on how fast the machine played. During a seeded playback they
  run on the recording's clock (`LegacyQcHost.RealTimeSource`), **plus the wall time of every frame drawn while the
  clock stood still** (paused, held at the end): DarkPlaces' realtime runs while a paused demo draws, and on the
  recording's clock alone each paused frame's freed entities stayed too young to reuse, so the program's entity count
  grew every frame (`Paused_TheProgramsRealTimeRunsAndItsEntitiesDoNotGrow`). The shift is constant afterwards, so
  an unpaused playback's numbers are unchanged; a paused one reuses entity numbers as DarkPlaces would.
- **DirtyTime** (`gettime(GETTIME_*)`, frame start) is that same real time.
- **The random generator** is reseeded in place (`ReseedableRandom`, splitmix64): a seek reseeds once a message, and
  a new `System.Random` each time was an allocation each.
- **Cvars.** The store is the game's and outlives the session a backward seek replaces. `LegacyDemoCvarJournal`
  records, for each cvar the RECORDING changes (its stuffed text, its program's `cvar_set` and `localcmd`, its
  `CSQC_Shutdown` when the session is replaced - see §19.3 for how a command's origin is known), the value before the
  first change, and puts it back (or removes a cvar the recording created) before the restarted playback begins. The
  player's own changes stand, also to a cvar the recording had changed before.

Verified on both bundled recordings, in two halves:

1. **What is read** (`SeekBack_ReachesTheStateOfLinearPlay`, `SeekForward_…`, `Step_MovesByRecordedFramesAndPauses`):
   with neither side drawing and no warm-up, after seeking to t the engine's entity frames, the client state, the
   cvar store and the client program's whole memory (every global, every field of every entity) equal linear play
   to t, line for line.
2. **What is drawn** (`Seek_DrawsThePictureOfLinearPlay`, back and forward): with BOTH sides drawing every frame, as
   the game does, the networked state and the cvar store equal linear play's, and the first frame drawn after the
   seek puts on screen exactly what linear play's frame at that instant does - every entity submitted (model, place,
   pose, frame, look), every view property, every HUD text, picture and fill (`NullLegacyPresentation.PictureLog`).
   The program's memory is not compared here, and the picture normalises one thing: which entity NUMBER a model is
   tagged to. The numbers the program's drawing allocated depend on how many frames it drew (linear play drew
   hundreds, a seek its warm-up), which changes no pixel.

### 19.3 Commands

The §9 commands, over whichever timeline plays (one implementation, `ReplayTimelineCommands`): `demo_pause`,
`demo_seek <s|m:ss|±rel|pct%>`, `demo_speed`, `demo_slower`/`demo_faster`, `demo_step [n]`, `demo_time`,
`demo_at <t> <command…>`, `demo_at_clear`. Legacy only: `demo_restart` (from the start; the player's own verb),
`camera_director [name|list|none]`, `camera_follow [next|prev|<entity>]`. They are registered on the session's
console for a recording only (a server's session keeps forwarding these words as DarkPlaces would), and they act at
the end of the frame they were typed in (a backward seek replaces the session that is running them).

**A recording may not run them**: a crafted recording could otherwise stuff `demo_seek 0` and replay itself forever.
A filter on the text cannot do it (the interpreter takes `"demo_seek" 0`, `$cvar` names and aliases), so the
command buffer knows where each command came from: text the player did not write - stuffed text, the program's
`localcmd` - goes in through `DpCommandBuffer.AddUntrustedText`, and everything it leaves behind (an alias's rest
after a `wait`, a `defer`red command, a line it began) stays untrusted. `LegacyClientSession.RunningRecordingCode` is
true while such a command runs, and also while a recorded message is parsed or the program draws or starts unless
the player's own text is what is running. The handlers ask `RefusesPlaybackCommand`, which refuses and notes it.
The word filter on stuffed text (`DemoRefusedCommands`) stays as a first line. Typed and bound commands and
`demo_at` triggers are the player's. DarkPlaces' own `playdemo` and `record` stay refused from a server's (or a
recording's) text, as before.

### 19.4 The camera override

`LegacyCameraOverride` (Godot-free) runs the camera core (§8) over the playback: `LegacyEntitySampler` lists the
recording's players (server entities 1..maxclients with a scoreboard name) and samples the client program's entity
for each (else the engine's entity frames, interpolated as `CL_LerpPoint`); `LegacyWorldQuery` traces the
DarkPlaces-exact collision world (world only, solid and player clip) and reads the map's PVS. Free fly and follow
are registered, and camera paths (T75, the `campath` ScriptedDirector, evaluated at the timeline's demo time) since
2026-12-17; the action camera (T79) registers into `Core` when it lands. Follow starts
on the recorded player.

The renderer asks for a pose at its one camera choke point (`GodotLegacyPresentation.RenderScene`) with the view
the program set; a pose replaces it for the camera, the culling cluster and the listener. While a director drives:
no HUD (the 2D list is cleared), no viewmodel (`RF_VIEWMODEL` hidden), the recorded player's body shown
(`RF_EXTERNALMODEL` no longer hidden), no PVS culling from the program's view (entities are added before the pose is
known). The program keeps computing its own view underneath. Whether a director drives is decided before the program
draws (`LegacyCameraOverride.ExpectsToDrive`): while one drives, or when `cl_camera_director` names a REGISTERED
director that has not just declined. A name nobody registered here (a director only the native client has, a typo)
and a director with nothing to show (follow with nobody to follow) leave the program's first-person view with its
own settings - viewmodel shown, own body hidden, PVS culling on; a declined director is asked again every frame and
takes over one frame late. The renderer's rules are `LegacyCameraView` (Godot-free, tested).
`cl_camera_director` is read from the session's store first, then the player's own. Free fly steers with the mouse
and the movement keys; started from Xonotic's own menu, the movement comes from Xonotic's bindings (the held
`+forward` … buttons).

Profiler: the seeks run under `legacy.timeline`, the director under `legacy.camera` inside RenderScene; both are
nested in `legacy` and deliberately not top-level scopes (a top-level entry would count them twice).

### 19.5 Cost, and the follow-up

Measured on this machine (Linux, Release test build), `LegacyDemoTimelineTests.SeekCost_IsLogged`:

| Recording | back to 20 s | back to the middle | to the end (forward, from 1 s) | rate |
|---|---|---|---|---|
| little-bot-orchestra.dem (339 s, 10,201 messages) | 0.04–0.06 s | 0.07–0.09 s | 0.10–0.23 s | ~45,000–110,000 messages/s |
| the-big-keybench.dem (592 s, 35,605 messages) | 0.24–0.45 s | 1.1–1.2 s | **1.8–3.6 s** | ~10,000–20,000 messages/s |

(Ranges are across runs on a shared machine; the lower ends are after the generator stopped allocating per message,
2026-12-16 review round.) These are the headless costs (null presentation). The worst case, a seek to near the end
of the longer recording, is at or over the 2 s budget. **Follow-ups:**

1. A snapshot after signon (skips `CSQC_Init` and the signon on every backward seek) and periodic checkpoints of
   the parser's entity database plus the VM's memory, so a backward seek reads at most one interval.
2. Smooth rewind (negative speed) only becomes possible with checkpoints.

**In the window**, a backward seek begins the level again. The presentation keeps the level it is showing
(`GodotLegacyPresentation.KeepLoadedWorldForNextLevel`, set by the game when the timeline replaces the session):
same map, so the built map, the submodels, the models built ahead and the parsed model data stay, and only the old
program's entity proxies, the statics and the sounds go (the signon sends the statics again). Before this, every
backward seek and every `demo_step -1` freed the map, cleared the model cache, rebuilt the BSP and blocked in
`EndLevelLoad` for up to 8 s.

Not yet looked at in a window (no game client may run on the shared machine this was built on): the override's
picture, the hidden HUD and viewmodel, the listener, the keep-the-world path's real cost, and `./vx perf-smoke`.
