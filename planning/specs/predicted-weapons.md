# Spec — Predicted Weapons and Weapon-Coupled Effects

**Status:** Owner decisions recorded 2026-12-24 (section 12). Stages 1 to 6 are built for the core weapons and wait
for the owner's playtest. Stage 7 (the other weapons) and stage 8 (cleanup) are not started. For players and server
hosts: [WEAPON-PREDICTION.md](../../docs/WEAPON-PREDICTION.md).
**Roadmap item:** `alpha-netcode-prediction` in `docs/roadmap.yaml`.
**Builds on:** [ADR-0005](../decisions/ADR-0005-custom-netcode.md) (custom authoritative netcode),
[ADR-0010](../decisions/ADR-0010-determinism-and-numerics.md) (determinism),
[networking.md](networking.md).

Section 12 lists the ten owner decisions (Q1 to Q10) that this design follows.

## 1. What this is for

When you click, the gun should fire as if the server were on your machine. The flash, sound, beam or
projectile, ammo and hitscan feedback appear at once. Flying projectile hits wait for confirmation by
default. The server runs the shot, compensates for lag, removes health, awards kills and enforces ammo
and fire rate.

The second goal is visual. Smoke, flash, sparks and trails should come from the gun you see, follow it
while it moves, and carry some of the player's motion.

**Terms**

- **Prediction:** the client runs the same rules as the server, without waiting for it, and corrects
  itself when the server's answer differs.
- **Round trip:** the time for a message to reach the server and the answer to come back (your ping).
- **Lag compensation (antilag):** the server moves other players back to where the shooter saw them, then
  traces the shot.
- **Command:** one packet entry of player input (view angles, movement, buttons). The client makes one per
  drawn frame. Each has a sequence number.
- **Tick:** one step of the server simulation, 1/64 s with the shipped `sys_ticrate`.

## 2. Where the code was before this work

| Area | Today | Gap |
|---|---|---|
| Firing | `cl_predictfire` (default on) shows the gun's muzzle flash, a crosshair pulse and the primary fire sound at once (`NetGame.UpdateLocalFireFeedback`). | It is a set of guesses keyed by weapon name. It does not run weapon rules. Beams, tracers, impacts, casings, secondary fire sounds and projectiles wait a round trip. |
| Refire and ammo | The client reads ammo from the last snapshot. | The refire deadline is never sent, so the client cannot know exactly when it may fire again. |
| Weapon switch | The holster animation starts on the key press. | The new gun, its raise animation and its first shot wait for the server. |
| Hit feedback | Hit sound, crosshair flash and damage numbers all come from the server. | One round trip late. |
| Balance values | The client uses its own config files. | A server with changed `g_balance_*` values does not tell the client, so a predictor would use the wrong refire, ammo cost or damage. |
| Shot timing | The server moves the player once per command, but runs the weapon once per tick, using the newest angles and every button pressed in that tick. | A shot can leave at an angle up to one tick newer than the one you clicked at. |
| Random spread | The server draws spread from one shared stream. A seed is sent to clients, and nothing reads it. | The client cannot know where pellets go. |
| Lag compensation | Rewinds by smoothed round trip, at most 0.4 s. A one-tick offset in the recorded positions roughly covers the client's one-snapshot drawing delay. | It is an estimate. It drifts when ping changes, snapshots arrive unevenly, or the player changes the interpolation settings. |
| Projectiles | The client already draws and extrapolates them between snapshots (`ProjectilePredictor`), with trails, bounces and warpzones. | Your own projectile appears a round trip after the click. Nothing links it to your shot. |
| Muzzle flash model | Attached to the gun, first person and third person. | None. |
| Muzzle smoke, sparks and glow | Spawned at a fixed world point. | They stay behind when you move and carry none of your velocity. |
| Trails | Start at the projectile's first received position. | They do not start at the gun. |

No earlier design document for this feature turned up in the repository, its history, project memory or
the searchable session histories. The existing pieces are `cl_predictfire`, `ProjectilePredictor`,
ADR-0005 and the roadmap item.

## 3. Rules that hold everywhere

1. **The server never accepts a claim about a hit.** The client sends input only. It never sends "I hit
   player 5" or a damage number.
2. **The client never changes health, score or kills.** Prediction produces pictures, sounds and a local
   copy of your own weapon state.
3. **Each shot is shown once.** The server's copy of an effect you already saw is dropped for you alone.
4. **A correction is quiet.** Your ammo count or gun may change. Effects already shown are not replayed.
5. **Prediction can be off.** With it off, or in demos and spectating, the game behaves as it does now.

## 4. How prediction works

### 4.1 Run the real weapon code on the client

`VortexArena.Common` already holds the weapon rules for all 25 weapon classes, and it does not depend on
the server or on Godot. The client runs that code for the local player in a **prediction context**, which
swaps the parts with side effects:

| Service | On the server | In the prediction context |
|---|---|---|
| Clock | Server time | The command's own time |
| World and traces | Live world | Client map collision, plus stand-ins for other players where they are drawn |
| Damage (`Combat.System`) | Removes health | Records "would hit player X for N", changes nothing |
| Effects and sounds | Sent to clients | Played at once, tagged with the shot |
| Projectile spawn | Real entity | Local, visual projectile |
| Random numbers | Seeded per shot | The same per-shot seed (section 8) |
| Lag compensation | Rewinds players | Not needed: the stand-ins are already where you see them |
| Accuracy stats, score, announcers | On | Off |

`Combat.System`, `EffectEmitter.Sink`, `LagComp.Provider`, `Prandom.Active` and the mutator hooks are
process-wide today. On a listen server the simulation runs on a worker thread in the same process, so
each needs a per-thread override like the existing `Api.SetThreadServices`. The predictor must never take
the server's lock or read its live entities.

### 4.2 The server runs weapons per command

The server interleaves the two steps: move for command 1, weapon for command 1, move for command 2, and
so on. Client and server then use the same angles, position, buttons and time for each shot.

Each player gets a **weapon clock** that adds up the time of their commands. Refire, reload and switch
deadlines use this clock. Both sides add up the same commands, so uneven packet arrival does not change
which command fires.

Fire rate stays under server control:

- The weapon clock advances only by the clamped command time that movement already uses.
- It may not run ahead of server time by more than a small fixed allowance (0.25 s), so sending commands
  faster gains nothing. A clock that passes it is put back to 0.15 s, and one that falls more than 0.5 s
  behind is set to server time. Both leave room, so an overloaded server does not correct every packet.
- When no command arrives, the server does not invent shots.

Weapons that are not converted yet (section 11.1) still run once per tick, as do bots. They use the same
clock, so switching between converted and unconverted weapons stays correct. The client keeps today's
`cl_predictfire` feedback for unconverted weapons.

### 4.3 Correcting the client

The client keeps its predicted weapon state for each unacknowledged command: ammo, clip, refire deadline,
charge, current and pending weapon, burst counters. Each snapshot carries the server's version for the last
command it processed.

- **They match:** nothing happens.
- **They differ:** the client takes the server's values and re-runs the later commands silently. Shots
  already shown are not shown again.

`WeaponSlotState` needs a copy function. Several weapons schedule their next step with a small function
that captures local values. Those captures must be checked so that a copied state stays valid.

### 4.4 Naming a shot

A shot is identified by **command number + index within that command**. The client sends nothing extra. The
server adds the identity to projectiles and effects it sends back to the shooter, which lets the client
pair them with what it already drew.

### 4.5 Weapon switching, ammo, reload

These come from the same code path. The new gun appears and begins raising on the key press, and can fire
as soon as its raise time ends. If the server refuses, the client returns to the server's weapon. Pickups
are not predicted: a weapon or ammo box counts once the server confirms it.

## 5. Hits and damage

### 5.1 What the client predicts by default

For a predicted hit the client plays the hit sound, the crosshair flash, the impact or blood effect and
the damage number. It does **not** play the kill sound, kill message or death. Those wait for the server.

The hit sound can be exact. The server bases its pitch on damage before armor, including damage beyond
the target's remaining health, so the client does not need the target's health. Damage numbers differ:
`cl_damagetext_format` shows damage actually removed, so the predicted number takes the server's value
when it arrives. Powerups and shields that change damage are already sent to clients.

On a killing blow the server plays only the kill sound. With prediction you hear the hit sound at once,
then the kill sound when the server confirms.

### 5.2 Pairing with the server's answer

The server already sends a running total of damage dealt. The client adds up its own predicted damage per
command and compares the totals once the server has processed that command:

- **Predicted and confirmed:** no second sound.
- **Confirmed, not predicted:** plays when it arrives, as today.
- **Predicted, not confirmed:** the damage number fades out quietly. No extra sound or crosshair mark.

A running total survives lost packets, so this needs no new reliable message.

### 5.3 Which hits

Hitscan, melee and beam hits are predicted. For flying projectiles the impact still appears immediately,
but feedback about damage to other players waits for the server by default. With projectile hits enabled,
the client predicts those hits only until the server acknowledges the shot. For longer flights the server
already tracks the projectile (section 6).

### 5.4 Settings

| Client setting | Default | Meaning |
|---|---|---|
| `cl_predict_weapons` | 1 | Predict firing, ammo, refire and switching. Replaces `cl_predictfire`. |
| `cl_predict_projectiles` | 1 | Show your own projectiles at once. 1 = ease back to the server's position, 2 = stay ahead for the whole flight, 0 = off (section 6). |
| `cl_projectile_blend_ms` | 100 | Blend small corrections to the local projectile's drawn position and direction over 0–200 ms. Zero snaps to the corrected path. |
| `cl_predict_push` | 1 | Predict the push from your own explosions. |
| `cl_predict_hits` | 1 | Predict hit sound, crosshair flash, blood and damage number. |
| `cl_predict_projectile_hits` | 0 | Include close projectile hits when hit prediction is enabled. Follows the same server rule as `cl_predict_hits`. |
| `cl_predict_kills` | 0 | Also predict the kill sound and message. |

| Server setting | Default | Meaning |
|---|---|---|
| `sv_predict_weapons` | 1 | 0 = off for everyone, 1 = player's choice, 2 = on for everyone |
| `sv_predict_hits` | 1 | Same values |
| `sv_predict_kills` | 0 | Same values |
| `sv_predict_spread` | 1 | Share the random spread with clients (section 8) |
| `sv_antilag_viewtime_max` | -1 | How far the client's reported drawing delay may differ from the server's estimate (section 7) |
| `sv_projectile_forward_max` | 0 | Longest head start for new projectiles, in seconds (section 6) |

`sv_predict_weapons` also covers projectiles and your own push. Turning it off turns off hit and kill
prediction too, since both depend on it.

The server sends these to each client, and the settings menu shows when a server has overridden a choice.
A modified client can ignore any of them, because they control what a player sees and hears on their own
machine. The server can enforce kill prediction for real, by not sending enemy health.

**Enemy health.** The server deliberately hides enemies' health and armor, so a modified client cannot
display it. Reliable kill prediction needs those numbers. They would be sent only when the server allows
kill prediction **and** the player has turned it on, and only for enemies in view.

## 6. Projectiles

1. **On click** the client creates its own projectile from the shared weapon code: model, trail, light and
   flight sound start at the drawn muzzle.
2. **When the server's projectile arrives** with the same shot identity, the client adopts it. One
   projectile is drawn throughout. Physics adopts the corrected path immediately. The displayed position and
   velocity keep their previous values at the correction and converge together using a cubic Hermite curve.
   A second correction starts at the current displayed pose. A stop, reversal or displacement over 160 units
   skips the blend. Impacts still happen at the simulated point.
3. **Timeline.** The client's copy is ahead of the server's by about one round trip. Projectiles you no
   longer control ease back to the server's timeline over about 0.25 s, never slower than half speed.
   Projectiles you still control (Devastator rockets, mines, Mortar grenades with remote detonation) stay
   on your timeline, because steering and detonation are then exact.
4. **Hitting the world.** The explosion plays at once, and the server's copy of it is dropped for you.
5. **Hitting a player.** The server confirms by default. Prediction for short flights is optional (section 5.3).
6. **Refused by the server.** The projectile fades out without exploding.

**Two alternatives are options:**

- **Stay ahead** (`cl_predict_projectiles 2`, player's choice). Every projectile keeps your timeline for its
  whole flight. Speed always looks right and wall hits are exact, but a projectile can pass through a moving
  enemy before the server reports the hit.
- **Server head start** (`sv_projectile_forward_max`, server only, off at 0). The server starts a new
  projectile part of the way along its path: half the round trip it measured itself, up to this limit. It
  checks for collisions along the skipped part. This changes gameplay, because enemies get less time to
  dodge. The client's lead shrinks by the same amount, and the player's own choice handles the rest.

**Your own push.** Blaster jumps and rocket jumps depend on your own explosion moving you. Your movement
and your projectile share a timeline, so the client can apply that push at once and check it against the
server like any other movement.

**Checked while building:** Projectiles of other players are drawn from the server's updates, so one that was
already flying when you join, or that flies into view, appears where it is. Its trail starts at its owner's gun only
if it is just ahead of that gun. Explosions reach every player whether or not they saw the projectile. Your own
projectiles are always sent to you, in view or not.

**Unchanged:** where shots go. `g_projectiles_newton_style`, the rule that adds player velocity to
projectile motion, stays at its shipped value of 0.

## 7. Lag compensation

Commands with a fire button held carry one extra value: how far in the past the client was drawing other
players. The server uses it for the rewind and limits it:

- `sv_antilag_viewtime_max` sets how far the value may differ from the server's own estimate, in seconds.
  - `-1` (default): one snapshot interval plus measured jitter.
  - `0`: the client's value is ignored. The server uses only its own estimate, exactly as today.
  - Any other number: that fixed limit.
- A value outside the limit is replaced by the server's estimate.
- The estimate allows for the time a command waited for its datagram. That time is the client's word too, so
  only commands the server has not had before count, and only back to the datagram before, 0.1 s at most.
- The rewind can never exceed the existing 0.4 s cap.

The client gains precision. It cannot choose an arbitrary moment to shoot at.

## 8. Random spread

Each shot gets its own random stream, seeded from the match seed, the player and the shot identity. Both
sides then place every pellet identically. The cost is that a cheat program can also calculate the spread
in advance and aim against it. `sv_predict_spread 0` keeps the server's spread secret: the client then draws
a plausible pattern and does not predict hits for spread weapons.

## 9. Effects that belong to the gun

### 9.1 Anchors

An **anchor** is a handle meaning "this player's muzzle". Each frame it returns the current position,
direction and velocity. It works for your own gun and for other players' guns, which already have a muzzle
point.

Your own gun is drawn with a different depth scale from the world, so its muzzle cannot be used directly as
a world position. The anchor takes the muzzle's position **on screen** and places it at the shot's real
depth. Effects then line up with the gun through sway, bob and recoil.

### 9.2 Behavior by effect

| Effect | Behavior |
|---|---|
| Flash, glow, sparks, muzzle light | Locked to the muzzle for their whole life, 0.12 to 0.14 s today. |
| Smoke | Emitted from the moving muzzle over about 0.1 s. Each puff starts with the player's velocity, then air drag slows it until it drifts freely. |
| Tracers and rail beams | Start at the drawn muzzle, then stay fixed in the world, because they mark where the shot went. |
| Arc beam | Attached to the muzzle for as long as it fires. |
| Electro primary and secondary | The first segment joins the muzzle to the simulated projectile. Later mouse movement cannot drag that trail or shift the projectile. |
| Other rocket and energy trails | Start at the drawn muzzle and stay joined to it for about 0.1 s while the projectile leaves, then let go. |
| Your other projectiles | Appear at the drawn muzzle and ease onto its true path within about 0.15 s. |
| Shell casings | Leave the drawn ejection side and carry the player's velocity. |

### 9.3 Particle engine

`ParticleSim` is tested bit for bit against the original C code. Attachment, inherited velocity and drag are
added as optional inputs. With none given, results and random-number order stay identical, and the existing
tests must pass unchanged. Per-effect values live in a separate table. The stock `effectinfo.txt` is not
edited.

Settings: `cl_weaponfx_attach` (1), `cl_weaponfx_inherit_velocity` (1.0, a multiplier),
`cl_weaponfx_trail_attach` (0.1 seconds).

## 10. Protocol changes

`NetProtocol.ProtocolVersion` is 39 and goes up. Old clients and new servers will not mix.

| Message | Addition |
|---|---|
| Client input | Drawing-delay value, only while a fire button is held |
| Your own player state | Refire deadline, weapon state, pending weapon, burst counters |
| Projectile spawn | Owner and shot identity |
| Effects sent to the shooter | Shot identity |
| Damage number events | Shot identity |
| Server settings | The `sv_predict_*` values and the projectile head start |
| Enemy health | Only under the conditions in section 5.4 |
| Weapon settings (new block, `WeaponBalanceBlock`) | Every `g_balance_<weapon>_*` value, the shot and projectile rules, and the `sv_predict_*` switches, as compressed text (a few kilobytes). Sent once on join and again only when a value changes. The client uses them for the length of the connection and then puts its own back. |

## 11. Building and testing it

### 11.1 Stages

Each stage works by itself and can be switched off. Stages 1 to 6 cover the **core weapons**: the nine marked
as normal in the code (Blaster, Shotgun, Machinegun, Mortar, Electro, Crylink, Vortex, Hagar, Devastator)
plus the Vaporizer, which Instagib uses.

1. **Groundwork.** A built-in network simulator (delay, jitter, loss), since a search found none in the
   game. Per-thread contexts. Weapon balance sent to clients.
2. **Weapon state.** Per-command weapons on the server. Predicted ammo, refire, reload and switching.
3. **Hitscan.** Predicted beams, tracers, impacts, casings and sounds. Shared spread. Drawing-delay value.
4. **Hits.** Predicted hit sound, numbers and crosshair, with server settings and menu entries.
5. **Projectiles.** Local spawn, adoption, explosions, own push.
6. **Effects.** Anchors, attached particles, inherited velocity, trails. This does not depend on stages
   2 to 5 and can run beside them.

**Stop here for the owner's playtest.** The remaining stages start only after it.

7. **Remaining handheld weapons.** Arc, Hook, Porto, Tuba, Seeker, Minelayer, Rifle, HLAC, Fireball,
   Ball Stealer and the five Overkill weapons.
8. **Cleanup.** Remove the name-based special cases. Update the cvar reference, roadmap and guides.

### 11.2 Tests

- **Same input, same result.** For every weapon, feed one recorded command list to the server path and to
  the prediction path. Shot times, ammo, spread directions and spawn velocities must be identical.
- **Silent replay.** Forced corrections must not repeat an effect or sound.
- **Bad networks.** Run client and server in one process at 0, 50, 100 and 200 ms, with jitter and loss.
  Check that each shot is shown once and that ammo converges.
- **Cheating input.** Commands sent too fast, false drawing delays and firing while holstered must gain
  nothing.
- **Particles.** The bit-for-bit comparison passes unchanged.
- **By eye.** Captures of each weapon while strafing, jumping and turning, before and after.

### 11.3 Performance

The predictor and the anchors each get a `Prof.Sample` scope registered in
`FrameProfiler.TopLevelNodeScopes`, and `./vx perf-smoke` runs before each merge. Prediction runs once per
command and re-runs only after a mismatch. It must not allocate memory in steady play.

**Measured 2026-12-25** on a shared 6-core Linux host with no screen, Debug build, before the owner's playtest:

- Server, stormkeep with 8 players: 0.34 to 0.45 ms per tick with this work, 0.35 to 0.43 ms before it, idle or
  firing. The runs overlap, so no slowdown is visible.
- Client, 5 bots at 60 ms round trip: weapon prediction takes at most 0.1 ms per frame.
- A command that fires bullets allocates nothing. Holding secondary with the Blaster or Devastator now allocates
  zero bytes per command after warmup (previously 104 and 64 bytes respectively). Each projectile costs
  one new entity, about 3.6 KB.
- Machine Gun at 5 bots, 100 ms round trip, three runs: 93 predicted hits, 85 confirmed, 8 taken back. One correction
  in total. It concerned the bullet count only, so the shots themselves agreed.
- Electro at moving bots, 100 ms, close range: 3 of 6 predicted projectile hits were taken back (section 7 does not cover
  projectiles).

Not measured: a release export (this host cannot make one), a real display, and `./vx perf-smoke`, which reports
success without measuring when the map atelier is missing, as it is here.

### 11.4 Main risks

- **Per-command weapons change feel slightly.** Shots leave at the exact click instead of the next tick.
  Average fire rate must stay the same, and the tests check it.
- **Hidden shared state.** Weapon code may touch process-wide state not yet found. The two-path test and a
  threaded listen-server run are there to catch it.
- **Mutators that change weapons.** Any that run only on the server will cause corrections. Each needs to
  run on both sides or turn prediction off for the affected weapon.

### 11.5 Out of scope

Vehicle and turret weapons, nades, pickups, stock Xonotic servers (legacy mode has its own client), and any
change to weapon balance.

## 12. Owner decisions (2026-12-24)

| ID | Question | Decision |
|---|---|---|
| Q1 | How the client predicts weapons | Run the shared weapon code on the client. The server runs weapons per command. |
| Q2 | Whether the client reports its drawing delay | Yes, limited by the server. The limit is adjustable, and 0 ignores the client's value. |
| Q3 | Whether client and server share random spread | Yes, with a server setting to turn it off. |
| Q4 | How servers override prediction settings | Three values: off for everyone, player's choice, on for everyone. |
| Q5 | Enemy health for kill prediction | Sent only if server and player both turn kill prediction on. Server default off. |
| Q6 | What happens to a wrongly predicted hit | The number fades quietly, with no extra sound. |
| Q7 | How your projectile meets the server's | Ease back by default, except projectiles you still control. Staying ahead and a server head start are options. |
| Q8 | Whether your own explosion push is predicted | Yes. |
| Q9 | How closely effects follow the gun | Flash and glow locked. Smoke leaves with player velocity, then drifts. Trails joined for about 0.1 s. |
| Q10 | Which weapons, in what order | Core weapons first, then stop for a playtest before the rest. |
