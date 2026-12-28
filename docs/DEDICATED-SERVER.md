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

### Fog and fairness

- **`sv_weather_fog_required 1`** makes every client draw the fog of the map's weather, also with weather effects switched off (`r_weather 0`). Default `0`: a player may turn the fog off and then sees further than others. See [ATMOSPHERE.md](ATMOSPHERE.md).

### Dead players

- **`g_ragdolls <N>`** sets how many dead players the server moves as ragdolls at once (default `8`), so that everybody sees a body in the same place and can hit it there. Deaths beyond that number, or all of them with `0`, are drawn as ragdolls by each client on its own. A moving body adds a few kilobytes per client per death.

### Voting

Players call a vote from **Call a vote** in the pause menu. The server decides what that menu offers and sends it to them. Without any settings the menu holds one tile for each command in `sv_vote_commands` that a player can pick without typing, so a server that has changed that list already has the right menu. The `vote call` console command keeps working beside the menu.

| Setting | Default | What it does |
|---|---|---|
| `sv_vote_menu` | `1` | `0` = send no menu. Players still have the `vote` command. |
| `sv_vote_menu_title` | empty | Heading of the menu. Empty = the title in the menu file, else the server's name. |
| `sv_vote_menu_hide` | empty | Ids of tiles to leave out, for example `"kick mode_ctf"`. The id of a built-in tile is its command; a mode's is `mode_<mode>`. |
| `sv_vote_menu_presets` | empty | Names of extra tiles made from cvars, see below. |
| `sv_vote_menu_file` | `vote_menu.json` | A file with your own sections and tiles, see below. No such file = the built-in menu. |
| `sv_vote_show_voters` | `0` | `1` = show who voted yes and who voted no while a vote is running. |
| `sv_vote_timeout` | `24` | Seconds a vote runs. |

Changes to these settings reach the players within a second. After editing the file, run `sv_vote_menu_reload`.

A vote may also run an alias, such as the shipped `bots` and `nobots`: allow the alias's name in `sv_vote_commands`.

`votemode <mode> [map]` ends the match and plays another mode. Players may vote for the modes in `sv_vote_gametype_options`. To take this out, put `delvote votemode` in `server.cfg`.

#### A few extra votes, without a file

Each name in `sv_vote_menu_presets` is a tile, described by the cvar `sv_vote_menu_preset_<name>` as `Label|icon|command`:

```
set sv_vote_menu_presets "insta low"
set sv_vote_menu_preset_insta "InstaGib|score|exec insta.cfg"
set sv_vote_menu_preset_low "Low gravity|extend|sv_gravity 400"
```

#### `vote_menu.json`

Put the file in the server's user directory, beside `server.cfg`.

```json
{
  "version": 1,
  "title": "Friday night votes",
  "builtin": ["map", "match", "players"],
  "sections": [
    {
      "id": "fun", "label": "Fun rules", "order": 5,
      "tiles": [
        { "id": "lowgrav", "label": "Low gravity", "text": "Until the next map", "icon": "extend",
          "command": "sv_gravity 400", "pass": 0.6, "wait": 120, "min_players": 2, "pin": true },
        { "id": "frags", "label": "Points to win", "icon": "score",
          "command": "fraglimit", "input": "number", "min": 10, "max": 100, "step": 10, "modes": ["dm", "tdm"] },
        { "id": "spec", "label": "Move to spectators", "icon": "move",
          "command": "movetospec", "input": "player", "who": "masters", "confirm": true }
      ]
    }
  ],
  "override": {
    "endmatch": { "pass": 0.75, "confirm": true }
  }
}
```

- **`builtin`** lists the built-in sections to keep: `map`, `match`, `players`, `modes`. Leave it out to keep them all. Votes that belong to none of them are in a `Server` section, which always stays; hide its tiles with `sv_vote_menu_hide`.
- **`sections`** are your own. `order` places them: the built-in ones are at 10, 20, 30, 40 and 100. A tile with the id of a built-in one replaces it.
- **`override`** changes built-in tiles by id. It takes every field below except `command` and `input`.

| Tile field | Meaning |
|---|---|
| `id` | Required. 1 to 32 of `a-z 0-9 _`. |
| `label`, `text` | The name (required) and a short description. |
| `icon` | `map` `nextmap` `restart` `endmatch` `extend` `reduce` `ready` `shuffle` `kick` `move` `bots` `nobots` `score` `coin` `vote`, or `mode_<mode>`. |
| `command` | Required. One command without `;`, `$` or line breaks. For more than one, make an alias. |
| `input` | What the player picks first: `none`, `map`, `mode`, `player`, `team` or `number`. It is added to the end of the command. |
| `min`, `max`, `step` | The range for `number`. |
| `pass` | Share of the voters needed, `0.5` to `0.999`. Without it the server's usual majority counts. |
| `wait` | Seconds before anybody can call this vote again. |
| `who` | `everyone`, `players` (not spectators) or `masters` (logged-in vote masters). |
| `min_players` | Hide the tile while fewer people are connected. Bots do not count. |
| `modes` | Offer the tile only in these modes. |
| `confirm` | Ask "are you sure?" first. |
| `pin` | Put the tile first in its section. |

Limits: 8 sections, 48 tiles, 16 KB. A mistake never stops voting: a tile or section with an error is left out, a file that cannot be read at all gives the built-in menu, and the server console says what is wrong and where. Colour codes and control characters are removed.

**What a player can make the server do.** A player's game sends the id of a tile and what was picked, never a command. The server looks up the command, and accepts only a map, mode, player or team it knows, or a number in range. The finished command goes through the same checks as a typed `vote call`, including `sv_vote_command_restriction_<command>`, vote bans and waiting times. A tile in your file, or a preset, allows exactly that command from the menu; it does not add the command to `sv_vote_commands`. Whatever you write as a `command` runs as the server once the vote passes, so treat the file like `server.cfg`.

#### Voting for the next map

| Setting | Default | What it does |
|---|---|---|
| `sv_mapvote_style` | `runoff` | `runoff`: the weakest choices drop out part-way (`g_maplist_votable_reduce_time`, `g_maplist_votable_reduce_count`). `plurality`: one round, most votes win. `weighted`: one round, players and spectators count differently. `veto`: the teams first ban maps in turn; without two teams it is a runoff. |
| `sv_mapvote_again` | `1` | Offer the map just played. |
| `sv_mapvote_random` | `1` | Offer a random map. |
| `sv_mapvote_pairs` | empty | Vote on maps with a mode instead of the map list: `"dance:ctf stormkeep:dm"`. |
| `sv_mapvote_show_voters` | `1` | Show who voted for what. |
| `sv_mapvote_weight_players`, `sv_mapvote_weight_spectators` | `1`, `0.5` | What a vote counts in the `weighted` style. |
| `sv_mapvote_veto_bans`, `sv_mapvote_veto_time` | `1`, `10` | Bans for each team, and seconds for each ban, in the `veto` style. |

The map vote itself is switched on by `g_maplist_votable` (the number of maps on offer).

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
