# Dedicated Servers

How to run, configure, and administer a Vortex Arena dedicated server.

---

## Quick Start

### From a packaged server archive

Download `VortexArena-<ver>-linux-dedicated-x86_64.zip` or `VortexArena-<ver>-windows-dedicated-x86_64.zip` from **[GitHub Releases](https://github.com/VortexFPS/VortexArena/releases)**, extract it, and run the launcher script beside the binary:

```bash
# Linux
./run-dedicated.sh stormkeep

# Windows
run-dedicated.cmd stormkeep
```

The server resolves `data/` relative to its executable (`--data <dir>` overrides it), so keep the extracted files together.

### ARM64 Linux, with Docker

Every release after v0.2.0-alpha has a Docker image for 64-bit ARM machines:

```bash
docker run -d --name vortex -p 26000-26001:26000-26001/udp -v vortex:/var/lib/vortexarena \
  ghcr.io/vortexfps/vortexarena-dedicated:<ver> stormkeep
```

`<ver>` is the release without the `v`, such as `0.3.0-alpha`. The tag `latest` exists once there is a full release; it never points to an alpha or beta.

- Port 26000 is the game. Port 26001 answers the server browser and `rcon`.
- The volume holds `server.cfg`, bans and logs.
- Everything after the image name goes to the server, such as `stormkeep --gametype ctf --maxplayers 16`.
- A nightly build's image is not published. Download the `docker-linux-arm64` artifact of a run under **[Actions → Release](https://github.com/VortexFPS/VortexArena/actions/workflows/release.yml)**, unzip it, and load it with `docker load -i <file>`. Its name is then `vortexarena-dedicated:<ver>`.
- `docker logs vortex` shows its output and `docker stop vortex` ends it cleanly. Use `docker run -it` for the server console.

### From a source checkout

```bash
./vx server stormkeep --gametype dm --bots 4
```

Or invoke Godot directly:

```bash
"$GODOT" --headless --path . --dedicated stormkeep --gametype dm --port 26000
```

> **Managing multiple servers or remote boxes:** **[VortexLauncher](https://github.com/VortexFPS/VortexLauncher)** includes the `vortex` CLI (`vortex server create|start|stop|console|update`) and `vortex runner` daemon with Prometheus metrics and optional **[Conductor](https://github.com/VortexFPS/Conductor)** fleet orchestration.

---

## Dedicated Modes & Memory Usage

| Mode | Command | Behavior |
|---|---|---|
| **Dedicated host** *(production)* | `--headless --dedicated <map>` (default for exported `*-dedicated` binaries) | Runs with **no local client**—zero burned player slots, accurate 0-player server browser counts, and no per-frame client prediction/HUD overhead. |
| **Headless listen host** *(dev/testing)* | `--headless --host <map>` | Starts a listen server with a loopback observer self-client. Used by automated capture harnesses and two-instance smoke tests. |

### Dedicated-slim asset loading

Headless and dedicated hosts automatically skip client-only rendering and audio assets (world render meshes, textures, sounds, music, idle warmer) and load only collision geometry, entities, waypoints, muzzle offsets, and `.sounds` manifests. On `stormkeep`, this cuts peak memory from ~4.9 GB to **~0.58 GB**.

Pass `--cvar sv_dedicated_slim 0` only if a diagnostic tool requires the full client asset pipeline.

---

## Configuration (`server.cfg`)

At boot, a server loads the shipped config tree (`xonotic-server.cfg`, `vortex-server.cfg`), then executes `~/XonData/server.cfg` if present, and finally applies any CLI `--cvar` / `--maxplayers` flags (CLI always wins).

Copy [`server.cfg.example`](../server.cfg.example) into your server user directory (`~/XonData/server.cfg`, or point `VORTEX_USERDIR` at an isolated per-instance directory):

```bash
VORTEX_USERDIR=/srv/vortex/dm1 ./vortexarena-dedicated.x86_64 --dedicated stormkeep --port 26000
```

Use `--serverconfig <filename>` to execute a different config file.

### Slots (`maxplayers`) and Bots

- **`maxplayers <N>`** sets the total slot budget for **humans and bots combined** (Vortex defaults to **32**, range 1–255). It is a *command*, not a cvar (`set maxplayers` does nothing). Changes take effect on the next map, or at boot via `--maxplayers <N>`.
- **`g_maxplayers`** is an optional tighter gameplay cap layered on top; it can only lower the active cap, never raise it above `maxplayers`.
- **`bot_join_empty 1`** is required on a `--dedicated` server if you want bots present when zero humans are connected (because dedicated mode has no phantom local client).
- **`minplayers <N>`** fills empty slots with deductible bots that automatically step aside when human players join, whereas `bot_number` fills hard slots and can make the server report full.

### Weapon prediction

- **`sv_predict_weapons`**, **`sv_predict_hits`** and **`sv_predict_kills`** decide whether players see their own shots, hits and kills before the server confirms them: `0` for nobody, `1` for whoever wants it, `2` for everyone. Defaults: `1`, `1`, `0`. These and the settings for projectiles, spread and lag compensation are explained in [WEAPON-PREDICTION.md](WEAPON-PREDICTION.md).

### Fog and fairness

- **`sv_weather_fog_required 1`** makes every client draw the fog of the map's weather, also with weather effects switched off (`r_weather 0`). Default `0`: a player may turn the fog off and then sees further than others. See [ATMOSPHERE.md](ATMOSPHERE.md).

---

## Administration

### Interactive stdin console

A dedicated host reads server commands from standard input—type `status`, `say <msg>`, `kick <id>`, `ban <id>`, `set g_...`, `gotomap <map>`, `fs_rescan`, or `quit` directly at the terminal, or pipe scripted commands in:

```bash
printf 'status\nquit\n' | "$GODOT" --headless --path . --dedicated stormkeep --port 26099
```

Pass `--no-console` when running under a supervisor with no stdin attached.

### Remote console (`rcon` / `srcon`)

DarkPlaces-compatible remote console listens on the server's discovery UDP port (`gamePort+1..+8`, printed at boot as `rcon enabled on UDP <port>`).

Configure in `server.cfg`:

```cfg
rcon_password "replace-with-a-strong-password"
rcon_secure 1    // 1 = time+HMAC-MD4 (default, remote-safe), 2 = challenge+HMAC-MD4, 0 = plaintext (localhost only)
```

Authenticated commands are logged with the caller's address, and repeated authentication failures are rate-limited per IP.

### Persistent bans

Bans created via `ban` or `kickban` persist across restarts in `<userdir>/bans.cfg` (independent of `config.cfg`) and reload automatically on boot. For sharing ban lists across multiple servers via HTTP, see the [Ban Syncing guide](https://vortexfps.github.io/VortexArena/ban-sync.html).

### Event logs

Enable Xonotic-compatible match event logs (`:join:`, `:part:`, `:team:`, `:kill:`, `:end:`) in `server.cfg` with `sv_eventlog 1` and `sv_eventlog_files 1`. Logs write to `<userdir>/logs/` with automatic size rotation.

### Adding maps live (`fs_rescan`)

Drop new `.pk3` map packs into `<userdir>/data/maps/` and run `fs_rescan` in the server console or via `rcon`. The server rescans the search path (~90 ms on stock content, reusing unchanged packs), updates `lsmaps` and map rotation, and makes the new map immediately loadable via `gotomap <map>`.

*(On Windows, delete an old `.pk3` and run `fs_rescan` before copying a replacement with the same filename.)*

### Migrating Xonotic Race/CTS/CTF records

If you are moving an existing Xonotic server to Vortex Arena, use the offline verification and migration tool documented in **[RECORD-MIGRATION.md](RECORD-MIGRATION.md)**.

---

## Process Lifecycle & Supervisors

- **Loop tick cap:** Dedicated hosts automatically clamp the engine loop to the 72 Hz simulation tickrate (`Engine.MaxFps = 72`) so idle servers stay low-CPU. Override with `sv_dedicated_fps <N>`.
- **Graceful shutdown:** `SIGTERM`, `SIGINT`, and `Ctrl+C` notify connected players, close the ENet host cleanly, flush logs, and release the UDP port immediately.
- **Supervisor exit codes:**
  - `0` — clean shutdown
  - `2` — UDP game port already in use
  - `3` — map requested via `--dedicated`/`--host` not found
- **Port collisions:** Always pass an explicit `--port <N>` when running multiple instances on one host. On a listen server (`--host`), if UDP 26000 is already bound by another process, the local self-client can accidentally connect to the existing server instead of failing loudly.
