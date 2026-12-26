# Weapon prediction and weapon effects

When you fire online, you see the muzzle flash, ammo change and beam or projectile immediately. You hear
the shot right away. By default, bullets give immediate hit feedback. Flying projectiles show their impact
locally, but the hit sound and damage number wait for the server. The server decides who is hurt, who dies,
how fast a weapon fires and how much ammo it uses.

Predicted so far: Blaster, Shotgun, Machine Gun, Mortar, Electro, Crylink, Vortex, Hagar, Devastator and Vaporizer.
Every other weapon still shows its shots when the server reports them.

The design and the reasons behind it are in [the spec](../planning/specs/predicted-weapons.md).

## Settings for players

Open **Settings → Weapons** and look under **Ahead of the server** and **In your hands**. The classic
menu has basic prediction controls under **Misc → Weapon prediction**. You can also use the console.

| Setting | Default | What it does |
|---|---|---|
| `cl_predict_weapons` | `1` | Shots, ammo, reloading and weapon changes show the moment you press. Everything below needs it. |
| `cl_predict_projectiles` | `1` | Your own projectiles leave at once. `1` eases them back to where the server has them, `2` keeps them ahead for the whole flight, `0` waits for the server. |
| `cl_projectile_blend_ms` | `100` | **Projectile correction** blends small changes in the position and direction of your predicted shots over 0–200 milliseconds. Set it to `0` to snap immediately. |
| `cl_predict_push` | `1` | Your own explosions push you at once, as in a blaster or rocket jump. |
| `cl_predict_hits` | `1` | Predict hit sounds, crosshair flashes, blood and damage numbers. |
| `cl_predict_projectile_hits` | `0` | With Hits enabled, set this to `1` to predict close projectile hits before the server acknowledges the shot. Flight, explosions and your own jump still work with this off. |
| `cl_predict_kills` | `0` | The sound and message of a kill come with the shot too. The server has to allow it. |
| `cl_weaponfx_attach` | `1` | Flash, smoke, beams and trails stay with the gun while it moves. `0` leaves them where the shot was fired. |
| `cl_weaponfx_inherit_velocity` | `1` | How much of the shooter's speed smoke and shells take along, from `0` to `2`. |
| `cl_weaponfx_trail_attach` | `0.1` | Seconds a projectile trail follows the gun. Electro plasma starts at the muzzle and immediately detaches so turning cannot bend the trail. |

If a correction looks like a sudden turn, try `cl_projectile_blend_ms 150`. If the trail ends too far
from the explosion, try `50`. This changes only what you see after a correction. Your shot still leaves
immediately, and collisions and damage use the corrected path from the moment the update arrives.
Large jumps, stops and reversals take effect immediately.

What you may notice:

- **A hit that did not happen.** You shot at where you saw somebody, and the server did not agree. The damage number
  fades out and nothing else happens. This is rare for bullets and beams, because the server looks at the moment you
  saw. If you enable **Projectile hits**, close shots at moving targets can give false hit sounds because the
  server does not rewind players for flying projectiles.
- **A kill that is not announced early** although `cl_predict_kills` is on. Your game knows the health of others only
  as of the last update, so it misses kills that somebody else helped with.

## Settings for servers

| Setting | Default | What it does |
|---|---|---|
| `sv_predict_weapons` | `1` | `0` turns prediction off for everyone, `1` leaves it to each player, `2` turns it on for everyone. Covers projectiles and pushes. |
| `sv_predict_hits` | `1` | The same for Hits and Projectile hits. Setting `2` forces both on. |
| `sv_predict_kills` | `0` | The same for kills. |
| `sv_predict_spread` | `1` | Tells each player the random spread of their own shots, so that pellets land where they are drawn. |
| `sv_projectile_forward_max` | `0` | Longest head start of a new projectile in seconds. The server moves it ahead by half the player's measured ping, up to this. |
| `sv_antilag_viewtime_max` | `-1` | How far a player's report of what they saw may move the lag compensation, in seconds. `-1` allows one update plus measured jitter, `0` ignores the report. |

They can be changed during a match. What each one costs:

- **`sv_predict_kills`** sends players the health and armor of enemies they can see. A modified game could display it.
- **`sv_predict_spread 1`** lets a modified game know where its next pellets go. With `0`, players see a likely
  pattern instead, and hits with weapons that spread are not predicted.
- **`sv_projectile_forward_max`** changes the game: enemies of a player with a high ping get less time to dodge.
- **Weapon balance** needs no setting. The server sends its `g_balance_*` values to every player, also when they change.

A modified client can ignore the first three, because they only decide what it draws and plays. The server keeps the
health of enemies to itself unless `sv_predict_kills` allows it.

## Looking into a problem

`net_weapon_trace 1` prints what was predicted and what the server made of it, and `net_sim_latency 100` lets you play
at a chosen ping. Both are explained in [NET-DEBUGGING.md](NET-DEBUGGING.md).
