# Movement & Networking Troubleshooting

Practical reference for Vortex Arena's client prediction, reconciliation, send-rate cvars, and known movement/networking failure modes.

- For live packet-pipeline tracing (`net_input_trace`), see **[NET-DEBUGGING.md](NET-DEBUGGING.md)**.
- For frame hitches and FPS drops, see **[PERF-DEBUGGING.md](PERF-DEBUGGING.md)**.

---

## How Movement & Prediction Work

The authoritative server steps at a fixed **72 Hz** (`1/72 s`). The local player is **predicted** on the client and **reconciled** against authoritative server snapshots, while remote players are **interpolated**.

- **Per-render-frame prediction (`cl_movement_perframe 1`):** By default, local movement predicts once per render frame using the real frame `dt` (matching Xonotic's `Movetype_Physics_NoMatchTicrate`) so camera motion stays smooth at any frame rate. Because movement math is frametime-invariant (half-step gravity and fps-independent strafe acceleration), variable `dt` remains consistent with the server.
- **Send-rate pacing (`cl_netfps` + `cl_netimmediatebuttons`):** Input datagrams to the server are capped at `cl_netfps` (default `72/s`) so high-FPS clients do not flood the network. Pressing or releasing action buttons (fire, jump, crouch, weapon impulse) bypasses that cap when `cl_netimmediatebuttons 1` is active so combat inputs arrive with minimal delay.

When investigating rubberbanding, jitter, or unresponsive controls, **measure first**: turn on `set net_input_trace 1`, reproduce the issue, and inspect the `[nettrace]` line ([NET-DEBUGGING.md](NET-DEBUGGING.md)).

---

## Movement & Netcode Cvars

| Cvar | Default | Effect |
|---|---|---|
| `cl_movement_perframe` | `1` | `1` = per-render-frame variable-`dt` prediction (smooth). `0` = legacy fixed 1/72 s drain + snap fallback for A/B testing. |
| `cl_movement_hitch_hold` | `1` | Temporarily holds prediction across moderate post-hitch corrections (see below). `0` = always snap immediately. |
| `cl_netclock_smooth` | `1` | `1` = smoothly drifts render clock toward server time. `0` = hard-rebases on every snapshot (can jolt camera decay). |
| `cl_movement_send_all` | `0` | `0` = rate-limited sends at `cl_netfps` with redundant tail. `1` = send every predicted frame (higher bandwidth, near-zero reconcile drift). |
| `cl_netfps` | `72` | Maximum input datagrams sent per second (prediction still runs every render frame). |
| `cl_netimmediatebuttons` | `1` | Immediately transmit commands carrying button or impulse changes, bypassing `cl_netfps`. |
| `cl_stairsmooth_predict` | `1` | `1` = the view looks for the next step and climbs at the angle of the stairs (see [Stairs](#stairs-cl_stairsmooth_predict)). `0` = the older smoothing, chosen by `cl_movement_smoothing_faithful`. |
| `cl_stairsmooth_time` | `0.22` | Seconds the view takes to glide over a single step of 16 units. |
| `cl_stairsmooth_players` | `1` | Smooths the bodies of other players on stairs as well. `0` = at the height the server sends. |
| `cl_stairsmoothspeed` | `200` | `0` turns all smoothing of stairs off. Otherwise the speed of DarkPlaces' stair glide, used with `cl_stairsmooth_predict 0`. |
| `cl_movement_smoothing_faithful` | `1` | `1` = snapping error correction, and with `cl_stairsmooth_predict 0` DarkPlaces' stair glide. `0` = error compensation and the adaptive stair glide. |
| `cl_movement_errorcompensation` | `0` | Error-compensation smoothing strength (only active when `cl_movement_smoothing_faithful 0`). |
| `cl_smoothviewheight` | `0.05` | How softly the first-person eye glides between the standing and the crouched height: the time constant in seconds. At `0.05` a crouch takes about a quarter of a second; `0` moves the eye at once. |
| `cl_movement_subtic_extrapolate` | `1` | Sub-tick eye extrapolation (used on the fixed-tick fallback path; inert under `cl_movement_perframe 1`). |
| `net_input_trace` | `0` | Enables live pipeline diagnostics (`[nettrace]` every ~0.25 s; see [NET-DEBUGGING.md](NET-DEBUGGING.md)). |

---

## Stairs (`cl_stairsmooth_predict`)

The movement code lifts a player onto a step within one frame. `StairSmoother` (`src/VortexArena.Net`) turns that into a slope for the own view, the own body in third person, and other players:

- **A change in height that the player's speed, the slope of the floor or a lift explains is never delayed.** Ramps, jumps, falls and lifts look as they are. Only the rest counts as a step.
- **On a flight of stairs** it looks for the next step with the player's own hull (`StairProbe`), and times the glide to end when the player gets there. The view climbs at the angle of the stairs at every speed, and is at most one step behind.
- **A single step,** or the last one, eases out within `cl_stairsmooth_time`.
- **Hopping up a flight** (bunnyhopping) lifts the player in the air, by uneven amounts. The view then follows the climb as a whole at its average speed, and neither the view nor the weapon nods at the jumps and landings on the way. A single jump onto a crate, a jump on level floor and a jump pad look as they are. Short hops at running speed on very gentle stairs can still show a landing.
- Teleports, spawns, vehicles and height changes of more than a step are taken at once. A warpzone lets the glide finish.

Only what is drawn moves. Shots, hit tests and the prediction use the true position (`ClientNet.SampleRemoteHull`).

If the view looks wrong on a map, compare with `cl_stairsmooth_predict 0`, and with `cl_stairsmoothspeed 0` for the raw movement. Tests: `StairSmoothingTests`, which run the real movement code over made-up stairs.

---

## Post-Hitch Stall-Aware Reconcile (`cl_movement_hitch_hold`)

If a client or listen server experiences a frame hitch (`dt > 50 ms`) from GC or asset streaming, an incoming snapshot can briefly lag behind the client's already-queued input. Rather than snapping the camera backward and immediately jumping forward again, `ClientNet.HandleSnapshot` holds a moderate origin correction (between the 32 u snap threshold and a 250 u real teleport) for at most **8 snapshots**, releasing as soon as the server catches up or a genuine teleport occurs.

**Trade-off:** If a genuine prediction desync occurs right after a frame hitch, this guard can delay the corrective snap by ~0.1 s. Set `cl_movement_hitch_hold 0` when debugging post-hitch corrections to confirm whether it is masking a real desync.

---

## Resolved Historical Issues

- **Honest players pulled back on a busy server (fixed):** The server limits how much movement a client may send (`MovementTimeBudget`). That limit refilled with the world's time, which runs slower than real time while an overloaded server drops what it owes (`sv_overload_timedrop 1`), as at the start of a match. Clients keep real time, so they ran out and were pulled back again and again. The limit now refills with real time, scaled by `slowmo`.
- **Constant rubberbanding at high frame rates with some packet loss (fixed):** Each input datagram repeated the last 3 *commands*. A client makes one command per frame, so above about 216 fps (3 × `cl_netfps`) a single lost datagram lost movement for good. It now repeats the commands of the last two *datagrams* (`InputTail`). The prediction history also grew from 128 to 512 commands, which at 500 fps is one second instead of a quarter.
- **Spectators pulled back at walls (fixed):** With `cl_clippedspectating 1` (the default) the server stops a free-flying spectator at walls, but the client predicted it flying through them. Both now ask `ClientManager.ObserverMoveType`. The client also predicted spectators at 1× speed while the server flew them at `sv_spectator_speed_multiplier` (1.5); the owner block now carries that speed.
- **Waypoint markers ahead of the players they mark (fixed):** Markers were drawn at their newest position while players and flags are drawn between snapshots. `WaypointInterpolator` now draws both for the same moment.
- **Damage numbers that never faded or slid off their target (fixed):** On a client of another server they were timed by `Api.Clock`, which only a server's simulation moves, and they were drawn on the HUD layer, which moves with `hud_dynamic_shake` and `hud_dynamic_follow`.
- **First-5-seconds rubberbanding to spawn (fixed):** ENet's per-peer unreliable packet throttle starts near zero and only recovers on a 5-second interval, silently dropping ~94% of early input packets. Fixed in `NetTransport.HookSignals` via `ThrottleConfigure(100 ms, 32, 4)`. If input feels dropped right after connecting, check the `enet throttle` column in `net_input_trace`.
- **Inconsistent bunnyhop / lurch timing (fixed):** Fixed-tick prediction aliased against non-72-multiple monitor refresh rates. Resolved by per-render-frame prediction (`cl_movement_perframe 1`).
- **Pre-match countdown freeze prediction (implemented):** Client prediction mirrors the server's pre-match `canMove=false` gate (`MovementTimingTests.PreMatchFreeze_*`), preventing forward-and-snap jitter whenever a pre-match countdown is active.
