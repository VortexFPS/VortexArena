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

## Private match servers and relays (T80)

A duel server can keep its seats for the two players and send everyone else to a relay. Design and status:
**planning/specs/demo-replay-and-spectator.md §18**. The join rules work now. The relay process itself
(`--relay`, the streaming uplink) is not built yet, so `sv_relay_address` can only point at another server
for the moment.

| Cvar (server) | Default | What it does |
|---|---|---|
| `sv_password` | `""` | Password a client needs to join. Spectators need it too, unless `sv_relay_address` redirects them. Never sent over the wire: the client proves it with an HMAC over the session challenge. Use a long one, because a short one can be guessed offline from one captured handshake. Wrong tries slow password checks down rather than locking anyone out: after three wrong ones from a network (an IPv4 address, or an IPv6 /64) its next check waits 2 s, doubling to at most 30 s, and the answer to a wrong password takes 1 s. Players on the allowlist have their own budget, so a stranger guessing from the same NAT never delays them. |
| `sv_allowlist` | `""` | Player ids allowed to **play** (64-character ids, separated by spaces, commas or semicolons). A refused player is shown their own id, so they can send it to you. Spectators are not affected. |
| `sv_allowlist_file` | `""` | A file in the user data dir (`~/XonData/…`) with more ids, one per line, `#` comments. Checked every couple of seconds, so an edit applies within seconds. A missing file is logged once. |
| `sv_maxspectators` | `-1` | Watch-only clients (`--spectate`). They connect through their own pool, opened **at server start** beside the `maxplayers` seats, so they never take a player's seat. `-1` = automatic: a quarter of `maxplayers`, at least 2 and never more than the seats (a duel gets 2, 16 seats get 4, 64 get 16), `N` = up to N (may exceed the seats), `0` = **no spectators at all**: watch-only clients are refused, and every other client is put into the match as soon as it connects, cannot `spectate`, and is refused when the match has no free player slot. |
| `sv_relay_address` | `""` | `host:port` of the match's relay. Spectators, players who sent no password or are not on the allowlist, and anyone who arrives when the match is full are redirected there. The client reconnects there automatically. Setting it also means "no spectators here", like `sv_maxspectators 0`. |
| `sv_relay_key` | `""` | Shared secret this server proves to its relay, at least 16 characters (uplink groundwork; nothing streams yet). |
| `sv_relay_delay` / `sv_relay_delay_min` | `0` / `0` | Seconds the relay holds the match back from viewers, and the minimum the match allows. `0` = live. |
| `sv_relay_chat` | `0` | `1` = relay spectators' chat reaches the players. |

**The spectator pool is fixed at start.** ENet sizes its peer table once, when the server opens its port, to
`maxplayers` + the watch-only pool, and that is the most connections the server will ever hold at once. So
`sv_maxspectators` is read **at server start**: lowering it later applies to the next connection, raising it
later is clamped to the pool that was opened, and a bigger pool takes effect at the next map
change (which reopens the server, the same moment a new `maxplayers` is adopted) or restart. Players who came to play never use the pool, and watch-only spectators never use a seat. The
automatic size is deliberately small, because every watcher is one more client the server sends full
snapshots to; set a number to open more.

The server's own local client is never refused. The server browser shows a passworded server as
password-protected. An admitted watch-only spectator stays one for the whole connection: `join` and +jump are
refused with a message saying so. The normal `sv_spectate 0` spectator kick still applies to them. The join
rules (password, allowlist, spectator pool, relay redirect) are judged **once, at connect**: nothing later
redirects or disconnects a client because of them. A client admitted to play on a server with no spectators can
still end up an observer through the game (an `sv_maxidle_playertospectator` move, an LMS elimination; a Clan
Arena elimination keeps them a dead player). They stay connected, are exempt from the `sv_spectate 0` spectator
kick, and can rejoin with +jump. The `sv_maxidle` idle kick, votes and admin kicks/bans still apply to them.

```bash
# a private duel: two listed players, the password, everyone else redirected
"$GODOT" --headless --path . --dedicated stormkeep --port 26000 \
    --cvar sv_password 'a long passphrase here' \
    --cvar sv_allowlist '<player id 1> <player id 2>' \
    --cvar sv_relay_address relay.example.org:26010
```

**Client side:** set the `password` cvar in the console (`password "a long passphrase here"`, not saved to
config), or pass `--password <text>` for one run. `cl_connect_spectate 1`, or `--spectate`, connects as a
spectator. A relay-enabled server answers that with a redirect, which the client follows on its own, at most 2
hops and never back to an address it already tried. A followed redirect always connects as a spectator and
never offers your saved password. The client will not follow a redirect to a port below 1024, or from a public
server to a local-network address (loopback, 10/8, 172.16/12, 192.168/16, link-local, CGNAT, IPv6 ULA). A
redirect that names a host is looked up first (giving up after 1.5 s): it is refused if the lookup fails or any
answer is a local-network address, and otherwise the client connects to the address it checked, not the name. Refusals ("Incorrect server password.", "This server
needs a password…", the allowlist message with your id) appear in the connection-failed dialog.

```bash
"$GODOT" --path . --connect duel.example.org --password 'a long passphrase here'
"$GODOT" --path . --connect duel.example.org --spectate     # → redirected to the relay
```

**Watching (any server or relay):** a spectator who follows a player (`+attack` or `camera_follow next` cycles,
`+attack2` or `camera_follow none` flies free) can hand the view to a
camera director: `cl_camera_director action` is the third-person action camera (T79; it frames the followed
player from their room and cuts as they move, see [Demos](DEMOS.md#camera-directors-and-the-action-camera-t79)).
It is client-side only — nothing changes on the server — and it never replaces a playing client's own view.

**Port collisions (agents, take note):** `--port <n>` (DP `-port`) binds the hosted listen server off the
stock 26000. When 26000 is already held by ANOTHER live instance, the new host's `CreateServer` fails but
its self-client then connects to the *squatter* and prints a plausible-looking `handshake accepted` — with
a wrong world and an inflated netId (the real success signal is `netId 1` on a fresh host). Scripted runs
should always pass a private `--port` instead of fighting over 26000.

**Auto-pause vs background windows (agents, take note):** a solo local game **pauses when its window loses
focus** (#19, Xonotic's `sv_autopause`, `Shell.SyncAutoPause`) — and a `Start-Process` capture run
usually never HAS focus, so the whole sim + every client animation freezes (e.g. the weapon raise stops mid-slide and the gun sits below
the frame — screenshots then look like the viewmodel is missing). Scripted windowed runs should pass
`--cvar sv_autopause 0` (the older spelling `--cvar cl_autopause 0`, which the scripts in `tools/` still
pass, is honoured as the same off switch).

For a packaged install, `tools/run-dedicated.sh` (shipped beside the exported `linux-dedicated`
binary by `tools/package.sh`) `cd`s to its own directory first, matching upstream's
`xonotic-linux-dedicated.sh`. The exported build resolves `data/` relative to the **executable**
(`DataPaths.Resolve` — exe-dir, plus the macOS `../Resources` bundle path), so the data just has
to sit beside the binary; the launcher is a convenience, not a requirement (`--data <path>` overrides).

---

## Process Lifecycle & Supervisors

- **Loop tick cap:** Dedicated hosts automatically clamp the engine loop to the 72 Hz simulation tickrate (`Engine.MaxFps = 72`) so idle servers stay low-CPU. Override with `sv_dedicated_fps <N>`.
- **Graceful shutdown:** `SIGTERM`, `SIGINT`, and `Ctrl+C` notify connected players, close the ENet host cleanly, flush logs, and release the UDP port immediately.
- **Supervisor exit codes:**
  - `0` — clean shutdown
  - `2` — UDP game port already in use
  - `3` — map requested via `--dedicated`/`--host` not found
- **Port collisions:** Always pass an explicit `--port <N>` when running multiple instances on one host. On a listen server (`--host`), if UDP 26000 is already bound by another process, the local self-client can accidentally connect to the existing server instead of failing loudly.
