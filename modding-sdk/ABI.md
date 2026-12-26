# The Vortex mod interface, version 1 (`vortex_1`)

This is the contract between a client mod and the Vortex client. A mod is one WebAssembly module; the
client runs it in a sandbox and the functions listed here are the *only* things it can reach. There is no
file, network, process, environment or wall-clock access, and no way to ask for any.

The host side lives in `src/VortexArena.Modding/` (`ModAbi.cs`, `WasmModSandbox.cs`,
`ModCommandDecoder.cs`). Design and rationale: `planning/specs/modding.md`. If this document and
`ModAbi.cs` disagree, that is a bug in one of them.

## Conventions

- Plain WebAssembly: `i32`, `f32`, `f64`, and `(pointer, length)` pairs into **your own** linear memory.
- Strings are UTF-8 and are **not** NUL-terminated; you always pass a length.
- Everything is little-endian. Records are 4-byte aligned with no padding.
- Colours are one `u32`: `0xRRGGBBAA`.
- 2D coordinates are in the *virtual* screen space from `state_read(Screen)`, origin top-left.
- The version is the import namespace. Within `vortex_1` things are only ever added. A client that does
  not provide an import your module names will refuse to load the module and say which one.

## What your module must export

| Export | Signature | Required | When it is called |
|---|---|---|---|
| `memory` | your linear memory | **yes** | — |
| `mod_frame` | `(dt: f32)` | **yes** | Once per rendered frame. Draw here. |
| `_initialize` | `()` | no | First, once. C# modules have it automatically (it starts the .NET runtime). |
| `mod_init` | `()` | no | Once, after `_initialize`. |
| `mod_event` | `(id: i32, ptr: i32, len: i32)` | no | A message from the server half of the mod (`id` is the number the server half chose, zero or above; at most 4,096 bytes), or an event from the client itself (`id` below zero; see "Keys and text" and [Client events](#client-events)). Ignore a negative `id` you do not know. Needs the `net` capability to receive server messages; client events need no capability beyond the one that registered them. |
| `mod_alloc` | `(size: i32) -> i32` | if `mod_event` takes payloads | The host asks you for a buffer, copies a payload in, then calls `mod_event`. You own the buffer afterwards. |
| `mod_shutdown` | `()` | no | Best effort, on disconnect or map change. |

Exporting one of these names with a different signature is a load error. Other exports are ignored.

## What you may import

Namespace `vortex_1`:

| Import | Signature | Notes |
|---|---|---|
| `log` | `(level: i32, ptr: i32, len: i32)` | 0 info, 1 warning, 2 error. At most 32 lines per call into your module; the rest are dropped. |
| `commands` | `(ptr: i32, len: i32)` | Execute a command buffer (below). At most 1 MiB. |
| `state_read` | `(kind: i32, index: i32, ptr: i32, cap: i32) -> i32` | Copies a state record into your memory. Returns bytes written, or -1 if there is no such record. |
| `entity_count` | `() -> i32` | Entities indexable by `state_read(3, i, …)`. |
| `cvar_get` | `(namePtr, nameLen, outPtr, cap: i32) -> i32` | Returns the value's full length (retry with a bigger buffer if it exceeds `cap`), or -1 if the cvar is not readable by mods. |
| `asset_id` | `(kind: i32, ptr: i32, len: i32) -> i32` | Resolves a game asset first, then an asset from your mod's packs. Kinds: 1 picture, 2 sound, 3 font. Returns 0 if absent. Resolve once in `mod_init`, not per frame. |
| `text_width` | `(font: i32, size: f32, ptr: i32, len: i32) -> f32` | |
| `time_now` | `() -> f64` | Game time, seconds. |
| `texture_create` | `(width: i32, height: i32) -> i32` | Makes a texture you paint yourself, transparent at first. Returns its id (1 or above), or 0 when a side is under 1 or over 512 pixels, when you hold 16 already, or after 16 creations in one call into your module. |
| `texture_update` | `(texId: i32, ptr: i32, len: i32) -> i32` | Replaces all of its pixels: rows from the top, bytes R, G, B, A. `len` must be exactly width × height × 4. 1 on success, 0 for a wrong length or an id you do not hold. The last update in a frame is the one shown. |
| `texture_destroy` | `(texId: i32)` | Frees it, and unbinds it if it is on the weapon screen. Commands already sent this frame still draw the last pixel update. Whatever you still hold when your mod stops is freed for you. |
| `viewmodel_screen_bind` | `(texId: i32, surfaceSlot: i32)` | Shows a dynamic texture on the active weapon view model's screen surface (slot 0 to 7); `texId` 0 takes it off. One binding at a time. The binding follows weapon swaps and uses the first eligible mesh with that surface. An unknown id or slot is ignored. |
| `data_read` | `(pathPtr, pathLen, outPtr, cap: i32) -> i32` | Copies a file from **your mod's own packs**, as much as fits in `cap` and at most 4 MiB. Returns the file's full length, or -1 if absent. `cap` 0 just asks for the length. |
| `data_list` | `(prefixPtr, prefixLen, outPtr, cap: i32) -> i32` | Writes sorted, normalized UTF-8 paths in your own packs that start with the prefix (which may be empty), separated by newlines, under the same limits. Returns the full length in bytes, or -1 on error. A list that did not fit is cut anywhere, also in the middle of a path. |
| `input_capture` | `(flags: i32)` | Takes input from the game until you change it again: see "Input". |
| `audio_pcm_push` | `(channel: i32, sampleRate: i32, ptr: i32, len: i32) -> i32` | Queues mono signed 16-bit samples on channel 0 to 3. `sampleRate` 8000 to 48000; `len` in bytes, even, 2 to 32,768; at most 8 pushes per call into your module. 1 if queued, 0 if dropped: a bad argument, no room in the queue, or no `sound` capability. It is never queued in part. |
| `send_to_server` | `(ptr: i32, len: i32) -> i32` | 1 if queued, 0 if dropped. Dropped when the mod did not declare the `net` capability, was not offered by the server the player is on, the message is over 1,024 bytes, or you are over the rate (20 messages and 8 KiB a second, with a burst of twice that). A 0 is never fatal - try again later. |
| `camera_request_director` | `(ptr: i32, len: i32) -> i32` | `camera` capability. Run a registered camera director by name (below). 1 accepted, 0 refused. |
| `camera_set_pose` | `(ptr: i32, blendMs: i32) -> i32` | `camera` capability. Show a pose (a 28-byte Camera pose record at `ptr`). 1 accepted, 0 refused. |
| `camera_release` | `() -> i32` | `camera` capability. Give the view back. 1 if the mod had it, 0 if not. |
| `demo_seek` | `(seconds: f64) -> i32` | `replay_control` capability. Jump the demo playhead. |
| `demo_speed` | `(speed: f32) -> i32` | `replay_control`. Playhead rate: negative rewinds, 0 pauses. |
| `demo_pause` | `(paused: i32) -> i32` | `replay_control`. Non-zero pauses; 0 resumes forward play. |
| `demo_step` | `(ticks: i32) -> i32` | `replay_control`. Pause, then step by recorded ticks (negative steps back). |
| `demo_at` | `(seconds: f64, tag: i32) -> i32` | `replay_control`. Get a client event with `tag` when play crosses that instant. |
| `demo_at_clear` | `() -> i32` | `replay_control`. Remove all of this mod's triggers; returns how many there were. |

The camera and demo imports are described in [Camera and replay control](#camera-and-replay-control). Every
one of them answers 0 when it refuses, and a refusal never disables the mod.

The imports from `texture_create` to `audio_pcm_push` were added after the first release. A client from
before them refuses a module that imports one, so import only what you use.

A module may also import functions from `wasi_snapshot_preview1`. They are **answered, not granted**:
writes to standard output and standard error go to the mod log, the clock is game time, there are no
files, arguments or environment variables, `proc_exit` disables the mod, and everything else reports
"not supported". This exists so that a language runtime inside the module (the .NET runtime in a C# mod)
can start; do not build on it.

## Capabilities

Drawing rectangles, pictures and text and reading state need nothing. Two things have to be declared in
the mod's manifest (the server operator's `sv_mod_capabilities`), and the player is told about them before
agreeing to the mod:

| Capability | Without it |
|---|---|
| `net` | `send_to_server` returns 0 and no server message reaches `mod_event`. |
| `sound` | `asset_id` returns 0 for sounds, `PlaySound` commands are ignored and `audio_pcm_push` returns 0. |
| `camera` | `camera_*` return 0 and `state_read(7)` returns -1. |
| `replay_control` | `demo_*` return 0 and `state_read(8)` returns -1. |

No such failure disables the mod. A mod the player loads themselves with `mod_load` (from their own `mods`
folder) has every capability but `net`: they chose the file.

## The command buffer

Draw and play sounds by writing records into a buffer in your own memory and passing the whole buffer to
`commands` once per frame. One call for a thousand primitives costs about as much as thirty calls would.

Each record: `u16 opcode`, `u16 size`, then the payload. `size` is the whole record including these 4
bytes and must be a multiple of 4.

| Opcode | Name | Payload | Size |
|---|---|---|---|
| 1 | DrawRect | `f32 x, y, w, h; u32 rgba` | 24 |
| 2 | DrawPic | `i32 assetId; f32 x, y, w, h; u32 rgba` | 28 |
| 3 | DrawText | `i32 fontId; f32 x, y, size; u32 rgba; u32 byteLength; bytes…` then 0–3 zero bytes of padding | 28 + padded length |
| 4 | SetClip | `f32 x, y, w, h` | 20 |
| 5 | ResetClip | — | 4 |
| 6 | PlaySound | `i32 assetId; i32 channel; f32 volume; f32 pitch` | 20 |
| 7 | DrawDynamicTex | `i32 texId; f32 x, y, w, h; u32 rgba` | 28 |
| 8 | DrawSubPic | `i32 assetId; f32 x, y, w, h; f32 u0, v0, u1, v1; u32 rgba` | 44 |
| 9 | DrawLine | `f32 x0, y0, x1, y1, thickness; u32 rgba` | 28 |

`PlaySound`: `channel` 0 to 7 names one of eight voices, so playing on a channel replaces what that channel
was playing; any other value takes the next voice in turn. Volume is clamped to 0..1 and pitch to 0.5..2. At
most four sounds start per frame; the rest are dropped.

`DrawDynamicTex` draws a texture from `texture_create` with nearest-neighbour scaling, so its pixels stay
hard-edged at any size. `DrawSubPic` draws the part of a picture from (`u0`, `v0`) to (`u1`, `v1`), which run
from 0 to 1 across the whole picture and are clamped to that; swap `u0` and `u1`, or `v0` and `v1`, to mirror
it. `DrawLine` draws nothing when `thickness` (in virtual units) is 0 or less. An id you were never given draws
nothing. A client from before opcodes 7 to 9 disables a mod that sends one, as for any unknown opcode.

The buffer is checked strictly. A truncated header, a size that is not a multiple of 4 or runs past the
buffer, an unknown opcode, a payload of the wrong length, a text length that does not fit its record, or
any coordinate that is NaN or infinite rejects the buffer **and disables the mod**.

## State records

`state_read(kind, index, ptr, cap)`. Fields are only ever added at the end; ask for as many bytes as the
version you were built against defines.

| Kind | Record | Layout |
|---|---|---|
| 1 | Screen | `f32 width, height, virtualWidth, virtualHeight` |
| 2 | LocalPlayer | `f32 origin[3], velocity[3], pitch, yaw, roll, health, armor; i32 team, flags, entityIndex` |
| 3 | Entity (`index` < `entity_count()`) | `i32 entityIndex, modelId; f32 origin[3], pitch, yaw, roll; i32 team, frame, flags` |
| 4 | Match | `f32 time, timeLimit; i32 scoreLimit, playerCount, flags` |
| 5 | Input | `i32 buttons, justPressed, justReleased; f32 mouseX, mouseY; i32 mouseButtons; f32 mouseWheelDelta; i32 captureFlags` (32 bytes) |
| 6 | HudExtra | `i32 activeWeaponId, activeWeaponFlags, ammoShells, ammoNails, ammoRockets, ammoCells, itemsMask, powerupsMask, keysMask; f32 quadTime, invulnTime, invisTime, suitTime; i32 frags, score, aliveState, spectatingEntityIndex; f32 damageFlash, underwaterFraction` (76 bytes) |
| 7 | Camera (`camera` capability) | `f32 origin[3], pitch, yaw, roll, fov; i32 director, followedId, flags` (40 bytes) |
| 8 | Replay (`replay_control` capability) | `f64 time, duration; f32 speed, tickSeconds; i32 flags, discontinuityGeneration` (32 bytes) |

Positions are in Quake units and Quake axes (x forward, y left, z up), as everywhere in the game code.

What the client fills in:

- **LocalPlayer** — where the player is predicted to be this frame and how fast it is moving, the view
  angles, health and armour as last reported by the server, and the team shown on the scoreboard (0 when
  there are no teams). Returns -1 until the client is connected.
- **Entity** — one record for each networked entity the client currently knows about, not counting the
  player's own: the position it is drawn at this frame, the server's model index, the animation frame, and
  for players their scoreboard team. Indices are stable for the whole of one `mod_frame` and may change
  between frames; `entityIndex` is the entity's network id, which does not.
- **Match** — seconds since the match started, the time limit in seconds (0 for none), the score limit (0
  when there is none or the client does not know it: today only the host's own client is told) and the
  number of players in the match. Returns -1 before the server has sent its match clock.
- **Every other `flags` field is 0.** Version 1 reserves the fields and defines no bits yet.
- **Input** — see "Input" below.
- **HudExtra** — the viewed player's weapon ID and spawn flags, kills, score and alive flag (1 alive),
  followed entity ID (0 when local), damage flash and liquid tint alpha (both 0 to 1). Ammunition and
  item flags are owner-only and zero while following another player. Nails use the bullets count.
  Powerup bits 0 through 3 indicate strength, shield, invisibility and speed. The first three timers
  give remaining seconds. Keys and suit time are zero because the snapshot lacks those fields.
  Returns -1 without a viewed state.
- **Camera** — the view as presented this frame (Quake axes; positive pitch looks down; `fov` in the `fov`
  cvar's unit, horizontal at 4:3). `director`: 0 none (the game's own camera), 1 freefly, 2 follow, 3 campath
  (a camera-path script), 4 action, 5 mod (your own pose), 255 another. `followedId` is the network id of the
  player the camera follows, or 0. `flags`: 1 a cut this frame, 2 at the followed player's own eye, 4 a director
  is placing the camera, 8 a camera request would be accepted now, 16 the view is yours.
- **Replay** — the demo playhead, seconds from the start; `speed` is never 0 (pause is a flag); `tickSeconds` is
  the unit of `demo_step`; `discontinuityGeneration` changes on every seek or backward step. `flags`: 1 paused,
  2 at the end, 4 the time controls would be accepted now. Returns -1 unless the player is watching a demo on
  their own (see below).

It is what the client itself draws: a mod is told nothing about the world that the screen does not show.

## Input

`state_read(5, …)` tells you what the player is pressing, by meaning and not by key. The record is made once per
frame: every read within one `mod_frame` returns the same thing. Collecting starts with your first read, so that
one is empty. A press shorter than a frame still shows up for one frame.

| Bit | Button | Keys |
|---|---|---|
| 0, 1, 2, 3 | Up, Down, Left, Right | the arrow keys, and whatever the player bound to `+forward`, `+back`, `+moveleft`, `+moveright` |
| 4 | O / Action1 | Z, C |
| 5 | X / Action2 | X |
| 6, 7, 8, 9 | Player 2 Up, Down, Left, Right | I, K, J, L |
| 10, 11 | Player 2 O, X | U, O |
| 12 | Menu / Cart | Enter |
| 13, 14 | NextCart, PrevCart | `]` or Page Down, `[` or Page Up |
| 15 | ToggleView | V |
| 16 | Pause | P |
| 17 | Shop | B |
| 18 | RadialMenu | Q |
| 19, 20 | PrimaryFire, SecondaryFire | whatever the player bound to `+fire`, `+fire2` |
| 21, 22 | Favorite, Back | F, R or Backspace |

`mouseButtons`: bit 0 left, 1 right, 2 middle. `mouseWheelDelta` is in notches, positive away from the player.

`input_capture(flags)` keeps input from the game while your mod uses it. Without it the player moves and shoots
with the same keys you are reading.

| Bit | What it takes |
|---|---|
| 0 | Key presses. The game's binds do not see them. |
| 1 | The mouse. Movement drives `mouseX`, `mouseY` (your cursor, in virtual coordinates, starting mid-screen) instead of the view; buttons and wheel do not reach the binds. The client draws no cursor: draw your own. |
| 2 | Text input. Takes key presses exactly as bit 0 does, and says that you read what is typed. A client from before this bit ignores it, so set bit 0 as well. |

Other bits are ignored. You can never take **Escape**, any keyboard or mouse bind to `toggleconsole`, the console key, the function keys, or combinations with
Alt or the system key: the player can always get out. While a menu, the console, chat or a question from the
client is open, or the window is not focused, nothing is captured and everything reads as released;
`captureFlags` says what is in force right now. Capture ends when your mod stops, however it stops.

### Keys and text

While your mod captures the keyboard (bit 0 or bit 2 of `input_capture`), the client also tells it which keys are
pressed and what they type, through `mod_event`. Export `mod_event` and `mod_alloc` to receive this. The events of
a frame come in order, just before its `mod_frame`. No capability is needed: the prompt tells every player that a
mod can do this. A server cannot send these ids, so an event with one always comes from the player's own keyboard.

| `id` | Event | Payload |
|---|---|---|
| -1 | Key | `i32 keyCode; i32 flags` (8 bytes). Flags: bit 0 set = the key went down, clear = it came up; bit 1 = a held key repeating (always with bit 0). |
| -2 | Text | 1 to 64 bytes of UTF-8, not NUL-terminated: the printable text a press typed, with Shift and the player's keyboard layout applied. Usually one character. Comes right after the Key event of that press. |

`keyCode` is an SDL key code. A key that types a printable ASCII character has that character's code, without
modifiers and in lower case (`a` = 97, `1` = 49, space = 32). The others:

| Key | Code | Key | Code |
|---|---|---|---|
| Backspace | 8 | Tab | 9 |
| Enter | 13 | Delete | 127 |
| Caps Lock | 0x40000039 | Insert | 0x40000049 |
| Home, End | 0x4000004A, 0x4000004D | Page Up, Page Down | 0x4000004B, 0x4000004E |
| Right, Left | 0x4000004F, 0x40000050 | Down, Up | 0x40000051, 0x40000052 |
| Keypad `/` `*` `-` `+` | 0x40000054 to 0x40000057 | Keypad Enter, `.` | 0x40000058, 0x40000063 |
| Keypad 1 to 9, 0 | 0x40000059 to 0x40000061, 0x40000062 | Ctrl, Shift (either side) | 0x400000E0, 0x400000E1 |

- **Never reported:** Escape, the console key (`` ` `` `~`), any key bound to `toggleconsole`, F1 to F35, Alt, the
  system key, and any press made while Alt or the system key is held. They have no code. On a keyboard where a
  character needs AltGr, that character may therefore not arrive.
- **Nothing is reported** without the capture, or while the console, chat, a menu or a question from the client is
  open, or the window is not focused.
- Text holds no control characters: Enter, Tab and Backspace are Key events only. Nothing pressed with Ctrl held
  gives text. A key with no code (`é` on a French keyboard) gives Text without a Key event, once per press.
- A press you were told about is followed by a release. After focus loss or a client menu, releases come before
  new presses when your mod next has the keyboard, even for keys that are still physically down.
  If you end the capture yourself, no release follows.
  Forget which keys were down.
- **Limits:** 32 of these events a frame, both kinds together, and 8 ms of your time for all of them together. The
  allocator and handler share the remaining time. The client drops the rest of a burst if another event like the
  last would not fit. If a call exceeds the remaining watchdog deadline the mod is disabled.

## Budgets

| Budget | Default | What happens at the limit |
|---|---|---|
| Time per `mod_frame` / `mod_event` | 8 ms | The mod is disabled. |
| Time for `_initialize`, `mod_init`, `mod_shutdown` | 2 s | The mod is disabled (or fails to load). |
| Key and text events | 32 per frame, 8 ms for all of them | The rest of the frame's events are dropped. |
| Linear memory | 128 MiB | `memory.grow` fails; your allocator sees out-of-memory. |
| Call stack | 1 MiB | The mod is disabled. |
| Module size | 16 MiB | The module is not loaded. |
| One string read by the host | 4,096 bytes | The mod is disabled. |
| Dynamic textures held | 16, each at most 512 × 512 (1 MiB) | `texture_create` returns 0. |
| One `data_read` or `data_list` | 4 MiB copied | The rest is not copied; the full length is still returned. |
| One `audio_pcm_push` | 32,768 bytes | Returns 0. |

A server may ask for lower limits in its manifest; it cannot raise them.

"Disabled" means: your code is not called again this session, the reason is logged, and the game carries
on with stock presentation. A mod cannot crash the client, and the client does not try to recover a mod.

## Things that will disable your mod

Passing a pointer or length outside your own memory to any import; an out-of-bounds memory access; an
explicit abort (`unreachable`, an unhandled exception in C#, a panic in Rust); running past a time budget;
unbounded recursion; calling `proc_exit`; a malformed command buffer.

## Camera and replay control

Two capabilities let a mod direct what the player sees: `camera` moves the local viewer's view, and
`replay_control` drives the playhead of a demo. Both are presentation only. Nothing a mod does with them is sent to
the server, recorded in a demo, or seen by anyone else.

**When they work.** The client refuses (returns 0) rather than queueing:

| The player is | `camera_*` | `demo_*` |
|---|---|---|
| playing a match | refused: the view is the player's own eye | refused |
| spectating or following someone on a server, or watching through a relay | accepted | refused: the timeline is the server's |
| watching a demo on their own (a local replay) | accepted | accepted |
| watching a replay other people are connected to | accepted (each viewer has their own camera) | refused: the timeline is shared |
| rendering a video capture | refused: the capture owns both | refused |

Read `state_read(5)` flag 8 and `state_read(6)` flag 4 to know whether a call would be accepted now. When the
moment passes (the player joins the match, the session ends, a capture starts) the camera goes back to the player
and your triggers are removed, without a call from you. The same happens when your mod stops for any reason.

**Camera.** `camera_request_director` names one of the client's registered directors: `freefly`, `follow`,
`campath` (the player's loaded camera-path script); later `action`. Names are 1 to 32 characters of letters,
digits, `_` and `-`, case-insensitive. It overrides the player's `cl_camera_director` for as long as your mod holds
the camera; it never changes their setting. At most 2 requests a second, with a burst of 4 (a refused name counts).

`camera_set_pose` shows a pose of your own. The record at `ptr`:

| Offset | Field |
|---|---|
| 0 | `f32 origin[3]` (Quake units) |
| 12 | `f32 pitch, yaw, roll` (degrees) |
| 24 | `f32 fov` (0 = the player's own; otherwise 10 to 130) |

`blendMs` 0 cuts to the pose; anything else glides there from what is on screen, at most 2,000 ms. Any NaN or
infinite field refuses the pose. The origin is clamped to the map, pitch to ±90, the fov to 10–130. Call it once a
frame from `mod_frame`; if you call it more than once in a frame, the last call wins. A pointer outside your
memory disables the mod, like every other pointer.

`camera_release` gives the view back to the player's own director.

**Replay control.** `demo_seek` (clamped to the demo), `demo_speed` (clamped to ±4; negative rewinds; 0 pauses),
`demo_pause` and `demo_step` (clamped to ±720 ticks) do what the `demo_*` console commands of the same names do.
Seeks and steps share a rate of 4 a second with a burst of 8; speed and pause changes, 10 a second. NaN and
infinite arguments are refused.

`demo_at(seconds, tag)` registers a trigger: when forward play crosses `seconds` you receive a client event (below)
with your `tag` (zero or above). It fires once; seeking back before it re-arms it, as the `demo_at` console command
does. At most 64 triggers at once, added at up to 16 a second. Your triggers are yours alone: you cannot see or
remove the player's `demo_at` triggers, and yours never run console commands. They belong to the demo they were set
on: when the player starts another demo (or the timeline otherwise changes), they are gone and the 64 are free
again, so set them again when the replay state's `duration` or discontinuity count says you are somewhere new.

## Client events

Delivered through `mod_event` with an `id` below zero, at most four a frame, before `mod_frame`. Export `mod_alloc`
to receive their payloads.

| `id` | Event | Payload |
|---|---|---|
| -3 | A `demo_at` trigger fired | `i32 tag; i32 reserved; f64 seconds` (16 bytes) |
