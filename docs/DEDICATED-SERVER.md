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

### Countries

Players can pick a country to show beside their name (**Profile → Country**, `cl_country`). Nothing is looked up from
their address: without a choice there is no flag, and with **Let other players see it** (`cl_allow_country`) off their
game does not send it. `sv_country_flags 0` shows nobody's. A demo recorded while a player shows a country keeps it.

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

## Private match servers and relays (T80)

A duel server can keep its seats for the two players and send everyone else to a relay. Design and status:
**planning/specs/demo-replay-and-spectator.md §18**. The join rules and the relay itself (`--relay`, the
streaming uplink, the delay, per-viewer rewind, recording, chat) are built; see "Running a relay" below.

| Cvar (server) | Default | What it does |
|---|---|---|
| `sv_password` | `""` | Password a client needs to join. Spectators need it too, unless `sv_relay_address` redirects them. Never sent over the wire: the client proves it with an HMAC over the session challenge. Use a long one, because a short one can be guessed offline from one captured handshake. Wrong tries slow password checks down rather than locking anyone out: after three wrong ones from a network (an IPv4 address, or an IPv6 /64) its next check waits 2 s, doubling to at most 30 s, and the answer to a wrong password takes 1 s. Players on the allowlist have their own budget, so a stranger guessing from the same NAT never delays them. |
| `sv_allowlist` | `""` | Player ids allowed to **play** (64-character ids, separated by spaces, commas or semicolons). A refused player is shown their own id, so they can send it to you. Spectators are not affected. |
| `sv_allowlist_file` | `""` | A file in the user data dir (`~/XonData/…`) with more ids, one per line, `#` comments. Checked every couple of seconds, so an edit applies within seconds. A missing file is logged once. |
| `sv_maxspectators` | `-1` | Watch-only clients (`--spectate`). They connect through their own pool, opened **at server start** beside the `maxplayers` seats, so they never take a player's seat. `-1` = automatic: a quarter of `maxplayers`, at least 2 and never more than the seats (a duel gets 2, 16 seats get 4, 64 get 16), `N` = up to N (may exceed the seats), `0` = **no spectators at all**: watch-only clients are refused, and every other client is put into the match as soon as it connects, cannot `spectate`, and is refused when the match has no free player slot. |
| `sv_relay_address` | `""` | `host:port` of the match's relay. Spectators, players who sent no password or are not on the allowlist, and anyone who arrives when the match is full are redirected there. The client reconnects there automatically. Setting it also means "no spectators here", like `sv_maxspectators 0`. |
| `sv_relay_uplink` | `""` | `host:port` of the relay's **uplink** port (default port 26010), which this server pushes the match to. Not the same address as `sv_relay_address`: viewers connect to the relay's game port, the match server to its uplink port. Empty = no uplink. |
| `sv_relay_key` | `""` | Shared secret, at least 16 characters, set to the same value on the match server and the relay. Each side proves it to the other, so nobody else can push a match into the relay, and the server never streams to an impostor. |
| `sv_relay_delay` / `sv_relay_delay_min` | `0` / `0` | Seconds the relay holds the match back from viewers, and the minimum the match allows. `0` = live. Changeable mid-match (see below). |
| `sv_relay_chat` | `0` | `1` = relay spectators' chat reaches the players, marked `[relay]`. |
| `sv_relay_chat_rate` / `sv_relay_chat_burst` | `1` / `5` | How much relay chat the players get, all spectators together: lines per second, and lines at once. Applied by the match server, so a misbehaving relay cannot flood the players. |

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
redirects or disconnects a client because of them. On a no-spectator server, play-banned clients are refused
or redirected before they take a seat. Once initial loading and required mods are ready, a client that still
cannot join after five retries is disconnected to free the seat. A player who has already joined can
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

### Running a relay

A relay is a separate process, normally next to the match server. The match server **pushes** the match to
it (the relay never joins as a client); viewers connect to the relay like to any server and watch with the
match's delay. Each viewer can pause, rewind and seek on their own, and go back to live; nobody else's picture
moves. The relay records every match it receives.

```bash
# the relay: viewers on 26000, the match server's uplink on 26010, only that server may push
"$GODOT" --headless --path . --relay duel.example.org --relay-listen 26010 --port 26000 \
    --cvar sv_relay_key 'the same long secret on both ends'

# the match server: push to the relay's uplink port, send spectators to its game port, 30 s delay
"$GODOT" --headless --path . --dedicated stormkeep --port 26000 \
    --cvar sv_relay_uplink relay.example.org:26010 \
    --cvar sv_relay_address relay.example.org:26000 \
    --cvar sv_relay_key 'the same long secret on both ends' \
    --cvar sv_relay_delay 30 --cvar sv_relay_delay_min 30
```

`--relay` implies `--dedicated` (no local client). Until a match arrives the relay hosts nothing; when one
arrives it boots its viewer server on the match's **map**, which must be installed on the relay (the same
packages as the match server). A map change on the match server is a new stream: the relay plays the
delayed end of the old match, then announces the new map and viewers reconnect. If the uplink drops, viewers keep the
buffered picture and the stream resumes, with the same buffer and recording, when the server is back within 60 s.
The picture freezes for the length of the outage, then picks up at the configured delay (the gap itself is
skipped, not played). If the server is not back within 60 s the stream ends: its recording is closed and complete,
`relay_status` says "ended", and viewers can still rewind through what was received.
Change maps on the match server, not the relay. The relay follows the next stream and refuses independent
map changes and `playdemo`.

| Cvar (relay) | Default | What it does |
|---|---|---|
| `sv_relay_key` | `""` | The shared secret (same value as on the match server). Failed handshakes are throttled per network like wrong join passwords. |
| `sv_relay_listen_port` | `26010` | The uplink port. `--relay-listen <port>` overrides. |
| `sv_relay_upstream` | `""` | The only address allowed to push. `--relay <address>` sets it. Empty = any server that proves the key. |
| `sv_relay_dvr_seconds` | `600` | How far behind the live picture a viewer can rewind. |
| `sv_relay_dvr_viewers` | `16` | How many viewers may be paused or rewound at once. Each one costs a playback of its own; the rest stay live (and are told why). |
| `sv_relay_buffer_mb` | `256` | Memory cap for the buffered match. The delay is always kept: the rewind window shrinks first. |
| `sv_relay_catchup` | `1` | Playback rate (1 to 1.25) while the relay catches up after the delay was shortened. `1` = the built-in 2 % drift correction only. |
| `sv_relay_timeline_rate` | `4` | Timeline updates per second sent to each viewer's control bar (1 to 20). Changes (pause, a jump, going live) go out at once regardless. `0` = none: viewers get no control bar, only the console commands. |
| `sv_relay_record` | `1` | Record each match to `demos/relay_<date>_<map>.xgd` (the **undelayed** stream; play it like any demo). An existing file is never overwritten: a second recording with the same name gets `_2`, `_3`, ... |

**The delay.** The match server sets it (`sv_relay_delay`, never below `sv_relay_delay_min`; `0` is live).
Making it longer mid-match pauses the relay's picture until the buffer covers it. Making it shorter never
jumps ahead: the picture plays on (at `sv_relay_catchup` speed) until it reaches the new delay, so viewers
never see a cut or a burst of what happened in between. Kill markers and frag messages are held back with the
picture.

**Viewers.** A viewer gets the replay control bar (scrub over what the relay holds, LIVE button, time behind
live, marker ticks; see [Demos](DEMOS.md#watching-through-a-relay-the-control-bar-t80)). The relay sends each
viewer a small timeline message for it, 33 bytes four times a second (`sv_relay_timeline_rate`, 1 to 20; 0 turns it off,
and a bar already on screen hides a few seconds later), only to clients that asked for it when they connected.
With the bar disabled, changes in playback speed still reach the viewer so that animations, messages and sound
loops pause and resume with the picture. Every control on the bar is one of the console commands below,
and they move only the viewer's
own picture: `demo_pause`, `demo_seek 1:30` (or `-10`, `+30`, `50%`), `demo_speed -1` (rewind), `demo_step`,
`demo_time`, `demo_markers`, `demo_bookmark_next`/`_prev`, and `demo_live` to go back to the live picture.
Nobody can see past the delay: seeking ahead, or playing fast up to the live picture, puts you back on live.
`demo_at` is the relay operator's only. Viewers' chat stays among viewers unless the match server sets
`sv_relay_chat 1`.

A relay viewer sees the same HUD as a spectator on the match server: the gametype status panel, item timers,
objective waypoints, the damage effects on players' models, the map vote, and the followed player's health,
armor, ammo and weapons.
`+attack` follows the next player, `+attack2` goes back to free flight, and `camera_follow prev` or
`camera_follow <id>` picks one directly. A match server older than 2026-12-17 does not send these panels, so
its relay shows them empty.

**Status.** `relay_status` on the relay shows the stream, the delay and what it records; on the match server
it shows the uplink (connected, in flight, resyncs). The server browser shows a relay's name as
"<match> (relay) - 30 s delay".

**Security.** The uplink is authenticated in both directions but **not encrypted**: someone on the path between
match server and relay can read the undelayed match. Run the relay next to the match server, or over a VPN or
tunnel. Whoever runs the relay sees the undelayed match; the delay protects against spectators, not against the
relay's operator. Firewall the uplink port to the match server's address as well as setting `sv_relay_upstream`.
With `sv_relay_upstream` set, any other address is refused the moment it connects; without it, one network can
hold at most two unfinished handshakes, and a network whose connections stay silent is made to wait (up to 30 s)
before its next one is looked at, so a stranger cannot fill the uplink port and keep the match server out.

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
