# Running & Testing Vortex Arena

Operational reference for building, running, and smoke-testing the port. A scratchpad for tricks — **add to the
"Tricks & techniques" section as we learn more** (visual tests, profiling, dedicated server, etc.).
Performance capture + hitch diagnosis has its own playbook: **[PERF-DEBUGGING.md](PERF-DEBUGGING.md)**
(`tools/perf-run.ps1` → `tools/perf-report.py`).

---

## Toolchain locations (verified 2026-06)

| Tool | Path | Notes |
|---|---|---|
| **Godot 4.6.3 (GUI/editor)** | `C:\Program Files\Godot\Godot_v4.6.3-stable_mono_win64.exe` | The **mono/.NET** build — required (the plain build can't run C#). |
| **Godot 4.6.3 (console)** | `C:\Program Files\Godot\Godot_v4.6.3-stable_mono_win64_console.exe` | Same engine, but **writes to stdout** — use this for headless/CLI runs so you capture `GD.Print` + errors. |
| Godot bundled C# packages | `C:\Program Files\Godot\GodotSharp\Tools\nupkgs` | Holds `Godot.NET.Sdk 4.6.3` etc. **No longer a package source** — `nuget.config` is nuget.org-only as of 2026-08-01, because a committed local Windows path made `dotnet restore` hard-fail on every machine without that exact install. Add it per-machine if you want offline/editor-exact builds; see the comment in `nuget.config`. |
| .NET SDK | `dotnet --version` → 9.0.308 (builds the `net8.0` targets) | net8.0 ref pack auto-restores. |
| Project root | `C:\Users\Bryan\Projects\Xonotic\VortexArena` | `project.godot` + `VortexArena.csproj` (the Godot host) live here. |
| Game content | `data/` (committed) | Core content ships with the clone. Compiled maps are fetched into `data/maps/` by `python tools/data/fetch-maps.py`, pinned by `data/maps.lock.json`. The VFS mounts this at runtime (see `Shell.DataPath` / the `--data` flag, default `res://data`). **`Base/` is only the upstream reference used by the parity tooling — the game never reads it.** |

**`$GODOT` is optional.** Every script that needs the engine resolves it through
`tools/lib/find-godot.sh` (and `tools/lib/Find-Godot.ps1` for the PowerShell tools), which probes in order:

1. `$GODOT` — set it to override everything else; it is used verbatim and nothing else is tried.
2. `.godot-bin/` inside the clone — where `./vx setup` will install it.
3. `PATH` — `godot4`, `godot`, `Godot`, `godot-mono`.
4. The platform's usual install location (`C:\Program Files\Godot\`, `/Applications/Godot*.app`,
   `/usr/local/bin`, flatpak).

On Windows the **console** build is preferred automatically, because the plain `.exe` detaches from the
terminal and its `GD.Print`/error output never reaches a captured stdout.

Set it explicitly only to pin a specific build:
```bash
export GODOT="/c/Program Files/Godot/Godot_v4.6.3-stable_mono_win64_console.exe"   # bash / git-bash
```
```powershell
$env:GODOT = "C:\Program Files\Godot\Godot_v4.6.3-stable_mono_win64_console.exe"   # PowerShell
```
When nothing is found, the scripts print every location they tried rather than failing obscurely.

---

## Building the engine itself (`./vx build-engine`)

Normally you never do this: `./vx setup` downloads the Godot editor that `tools/godot.lock.json` pins, and
`./vx engine` downloads the export templates that `tools/engine-patches/engine.lock.json` pins. Both are
prebuilt, hash-verified and take minutes.

`./vx build-engine` compiles Godot from source instead — the editor, the release export template, or both
— at the tag the lockfile pins, with this tree's patches applied. It is the executable copy of
`.github/workflows/build-engine-template.yml`: same tag, same patch set, same scons flags, same order.

```bash
./vx build-engine --dry-run                    # the plan and every command, nothing run
./vx build-engine                              # host platform + host arch, editor and template
./vx build-engine --target editor --install    # editor only, installed into .godot-bin/
./vx build-engine --arch ppc64 --install       # a different architecture
./vx build-engine --src ../godot-4.6.3-vortex  # reuse a clone you already have
```

**Reach for it when:**

- **there is no prebuilt engine for your machine.** Upstream Godot publishes x86_64 and arm64 and nothing
  else, so on ppc64le this is the only path — `vx doctor` and `vx setup` both say so and name this command.
  See `planning/ppc64le-port-2026-08-19.md`.
- **you are changing an engine patch** and want to see the result before CI does.
- **you are rehearsing an engine upgrade** — `tools/engine-patches/README.md` recommends exactly that when
  the first 4.8 snapshot carrying the mouse-input backport lands.

**What it costs.** Hours, not minutes, and **two** full engine compiles for `--target both`. That is not
waste to optimise away: a .NET-enabled engine cannot be built in one pass, because the C# bindings compile
from generated glue, and the glue is produced by *running* an editor binary. The editor gets built even
when a template is all you want.

**What it needs**, and checks for rather than assumes: `git`, Python 3, `scons`, a C++ toolchain and the
.NET SDK. It does not install them — Godot's own
[per-platform dependency list](https://docs.godotengine.org/en/stable/contributing/development/compiling/)
is the authority.

**What it will not do:** build on a big-endian host. It refuses by name, up front, rather than failing three
hours in — Godot 4 is little-endian only and .NET publishes no big-endian PowerPC runtime.

It verifies the patch hashes against `engine.lock.json` before anything expensive starts, skips patches that
are already applied so a re-run is safe, and prints the `sha256` / `bytes` / lockfile snippet a pin needs at
the end.

### Platforms with no prebuilt release (ppc64le)

Releases carry Windows x86_64, Linux x86_64 and macOS universal. **IBM POWER (ppc64le) is supported as a
build-from-source platform** — the game compiles and runs there, client and dedicated server alike, but no
binaries are published for it and none are planned. Upstream Godot ships no PowerPC engine build, so there
is nothing to prebuild against.

The whole path on such a machine, from a fresh clone:

```bash
./vx setup                                     # deps, maps; it will tell you the engine is a compile here
./vx build-engine --install                    # editor + export template (hours)
./vx build                                     # the game's C#
./vx export --preset linux-client-ppc64le      # or linux-dedicated-ppc64le for a server
./vx run                                       # picks the ppc64le preset automatically on this host
```

`./vx run` on POWER resolves the ppc64le preset by itself — `DefaultPreset()` follows the architecture as
well as the OS — so nothing after `setup` needs a flag. `./vx run debug` works as soon as the *editor* is
built and skips the template and export entirely, which is the faster loop while iterating.

Both presets live in `export_presets.cfg` and are declared under `local_build_presets` in
`tools/engine-patches/engine.lock.json`: a third category next to pinned templates and declared gaps, for a
template that is built on the machine that exports and can therefore never carry a published hash.
`python tools/verify-engine-template.py --preset-config linux-client-ppc64le` is the pre-export gate — it
fails in seconds with the build command when the template is not there yet, instead of letting Godot abort
with a misleading architecture error.

The release manifest declares this too: `latest.json` carries a `source_build` block naming the clone URL,
the release's tag and the steps, so VortexLauncher can build from source at the right ref on POWER rather
than reporting "no build available". Full background: `planning/ppc64le-port-2026-08-19.md`.

---

## Build

The Godot-free libraries + tests build with the plain .NET SDK; the Godot host needs the Godot SDK (restores from
the bundled source via `nuget.config`).

```bash
cd C:/Users/Bryan/Projects/Xonotic/VortexArena

# libraries + tests (Common, Engine, Net, Assets, Server) — fast, no Godot needed
dotnet build tests/VortexArena.Tests/VortexArena.Tests.csproj -c Debug
dotnet test  tests/VortexArena.Tests/VortexArena.Tests.csproj   # ~1160 tests, incl. real-data ones (skip w/o assets)

# the Godot host (game client/server). Outputs into .godot/mono/temp/bin so the editor/engine picks it up.
dotnet build VortexArena.csproj -c Debug
```

The SourceGen analyzer: `dotnet build src/VortexArena.SourceGen/VortexArena.SourceGen.csproj`.

### `--no-render-thread` — when the separate render thread is the problem

`project.godot` ships `rendering/driver/threads/thread_model=2` (separate render thread): the render pass is
pipelined onto its own thread, so the frame costs `max(proc, draw)` instead of `proc + draw`. That was worth
+13% fps on the dev box — and upstream still labels the mode **experimental**, with open reports around
resize, particles, and `CommandQueueMT` contention with background loading
([godot#112452](https://github.com/godotengine/godot/issues/112452), directly relevant to
`BackgroundAssetStreamer`/`IdleWarmer`). If a machine hits one of those, back it out:

```bash
./vx build --no-render-thread     # Godot's default (thread_model=1); ./vx build --render-thread undoes it
```

- **It is sticky.** The flag writes an `override.cfg` — a Godot mechanism, merged over `project.godot` at
  startup — and it stays until you pass `--render-thread`. `./vx doctor` reports the state and `./vx run`
  says so on every launch, because it changes frame times and is otherwise invisible from inside the game.
- **It is written in two places**, because Godot resolves `override.cfg` relative to whatever is running:
  the repo root (for `./vx run debug`, which runs the project directory) and `dist/<preset>/` next to each
  exported binary (for `./vx run`). `./vx export` re-applies it, so a fresh export doesn't silently come
  back with the render thread on.
- **It cannot leak into a release.** `--export-release` puts the engine in editor mode, and editor mode
  passes `p_ignore_override = true` — so the exporter serialises project settings that never saw the file.
  A clone with the override on still produces a stock export. (Verified against the pinned 4.6.3 source:
  `project_settings.cpp:749-750`, `main.cpp:1637-1640` and `main.cpp:2056`.)
- `override.cfg` is gitignored, so the workaround can't ride along in an unrelated commit.

**A player** hitting the same bug doesn't need vx: drop a file called `override.cfg` next to the game
executable containing `[rendering]` and `driver/threads/thread_model=1`, on their own two lines.

---

## CI (GitHub Actions + the local mirror)

`.github/workflows/ci.yml` runs on every push/PR to `main` (see `planning/decisions/ADR-0014`):

- **test** — the full xUnit suite on ubuntu-latest. **No assets in CI**: the ~18 real-data test
  classes self-skip, so a green badge proves *less* than a local run.
- **build-host** — `dotnet build VortexArena.csproj` from a clean clone, restoring `Godot.NET.Sdk`
  purely from nuget.org (CI first runs `dotnet nuget remove source godot-editor` because the
  Windows-only local source in `nuget.config` would hard-fail on a Linux runner).

Packaged **releases** live in a separate workflow, `.github/workflows/release.yml` (push a `v*` tag →
complete per-platform zips published to GitHub Releases). See **[RELEASING.md](RELEASING.md)**.

**The authoritative pre-push gate is the local mirror** (assets present → real-data tests + the
headless boot smoke actually run):

```bash
ci/ci.sh              # libs+tests build, full suite, host build, headless smoke
ci/ci.sh --export     # + both export presets (needs the 4.6.3 mono export templates installed)
ci\ci.ps1             # PowerShell wrapper around the same script
```

---

## Dedicated server (v1 = headless listen server, dedicated-slim asset load)

There is no separate server binary yet — `--headless --host <map>` runs the host with a dummy
renderer (the same `NetGame` listen server `--host` uses; a true client-less host like DP's
`ca_dedicated` is a deferred Shell/NetGame seam — ADR-0014). From the repo:

```bash
"$GODOT" --headless --path . --host stormkeep --gametype dm --bots 2
# a second, windowed instance joins it:
"$GODOT" --path . --connect 127.0.0.1
```

**Dedicated-slim (default on a headless/exported-dedicated host):** DP's dedicated server keeps
sounds/models as precache *names* and only map/model collision data in RAM — the port now matches that.
A headless host skips the whole client asset pipeline (textured worldmodel build, weapon/player-model
precache, every sound decode, map music, the idle asset warmer, entity render nodes) and keeps only the
server-relevant loads: BSP collision + entities, waypoints, per-weapon muzzle-tag offsets, `.sounds`
manifests. Measured on stormkeep + 2 bots (Debug): peak working set **4.9 GB → 0.58 GB**. The host's
self-client also stays an **observer** (no phantom idle player auto-joining the match). Set
`sv_dedicated_slim 0` (e.g. `--cvar sv_dedicated_slim 0`) to restore the old full-client load;
`--camera-trace` captures keep the full pipeline automatically.

A healthy boot prints `[MapLoader] '<map>' dedicated slim: render geometry skipped …` (or
`[MapLoader] '<map>' surfaces: …` with slim off), `[bots] waypoints for '<map>': nodes=N` (once the
bot fill kicks in at sim time 2.5 s), and `handshake accepted`. For scripted/CI runs add
`--quit-after-seconds <s>` so the host exits on its own — Windows `timeout` does NOT kill the Godot child,
and an orphaned host keeps UDP 26000 bound (the next run then fails with "Couldn't create an ENet host";
clean up strays with `powershell "Get-Process Godot* | Stop-Process -Force"`). A `--quit-after-seconds`
(or explicit `--no-save-config`) run also **never writes `~/XonData/config.cfg`** — DP's `-benchmark`
rule — so scripted runs and their `--cvar`/`--bots` pins can't pollute the player's saved settings.
It also leaves the run's frame times - fps, mean, percentiles, 1% low - in `<userdir>/logs/bench-last.txt`,
whether or not the frame profiler was on (`--bench-after <s>` skips loading, default 20; `--bench-out <file>`
names the file; docs/PERF-DEBUGGING.md).

### Operating a dedicated host (v2)

- **Console (DS-2):** the host reads commands from **stdin** — type `status`, `kick <n>`, `say …`,
  `set g_… …`, `map <name>`, `quit`, etc., exactly as at DP's dedicated terminal. Pipe a control script in
  (`printf 'status\nquit\n' | "$GODOT" --headless --host stormkeep`) or drive it from a supervisor. `--no-console`
  disables the reader (e.g. a service with no stdin).
- **server.cfg (DS-5):** on any host boot the server execs `~/XonData/server.cfg` (after the shipped config
  tree + `config.cfg`, before `--cvar` pins). Copy `server.cfg.example` (repo root) to start. `--serverconfig
  <name>` picks a different file. Absent by default, so nothing runs unless you opt in.
- **Original server records:** use the [offline Race, CTS and CTF migration tool](RECORD-MIGRATION.md)
  to archive a DarkPlaces database and merge records for verified players into this native profile.
- **Slot count — `maxplayers <n>`:** how many clients the server may hold, counting **humans and bots in one
  budget** (DP `svs.maxclients`; it is a *command*, not a cvar, so `set maxplayers …` does nothing). **Vortex
  ships 32** (`vortex-server.cfg`, overriding upstream's `16`), so a solo host can field **31 bots** — one slot
  is yours. Change it in `server.cfg`, from the console, or with `--maxplayers <n>` (range 1–255). Like DP it
  **takes effect at the next map**, not immediately: a running server prints `maxplayers can not be changed
  while a server is running` and stores the value for the next start. Bare `maxplayers` reports the pending
  value. The Create Game menu has its own default (`menu_maxplayers`, also 32) that it feeds to the host, so
  raise both if you want a menu-started match to be bigger.
  <br>Two consequences worth knowing: a server whose slots are filled by `bot_number` is genuinely **full** —
  humans are refused with `server is full`, exactly as upstream, so leave headroom (or fill with `minplayers`,
  whose bots are deductible and step aside for an arriving human). And `g_maxplayers` is a *separate, tighter*
  gameplay cap layered on top — it can only lower the limit, never raise it past the slot count.
- **rcon (DS-6):** DarkPlaces-compatible remote console on the discovery UDP port (`gamePort+1..+8`, logged as
  `rcon enabled on UDP <n>`). Set `rcon_password` (empty = OFF) in server.cfg. `rcon_secure 1` = time+HMAC-MD4
  (default, remote-safe), `2` = challenge+HMAC-MD4, `0` = plaintext (localhost only). Every authenticated
  command is logged `[rcon] <addr>: <cmd>`; repeated failures per address are rate-limited.
- **Bans persist (DS-8):** `ban`/`kickban` survive a restart — the list is mirrored to `~/XonData/bans.cfg`
  and reloaded at boot (`[NetGame] loaded persisted bans …`), independent of `config.cfg`.
- **Loop cap (DS-3):** a headless host clamps the engine loop to the sim tickrate (`Engine.MaxFps 72`) instead
  of the cl_maxfps-derived ~144 — an idle box no longer spins the loop for a display that isn't there.
  `sv_dedicated_fps <n>` pins an explicit cap.
- **Signals + exit codes (DS-4):** `SIGTERM`/`SIGINT` (systemd `stop`, Ctrl+C) shut down cleanly — the ENet
  host closes and the UDP port releases (no orphaned-port trap), and connected clients get a shutdown notice.
  Boot-failure exit codes for a supervisor: **2** = UDP port in use, **3** = `--host <map>` not found.

### Private match servers and relays (T80)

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

## Run headless (smoke test — what CI / an agent should use)

Runs `Main.tscn` for N frames then quits, printing everything to stdout. This is the **non-visual "does it run
without errors" check.**

```bash
"$GODOT" --headless --path "C:/Users/Bryan/Projects/Xonotic/VortexArena" --quit-after 200
```

- `--headless` — no window (dummy display/renderer; logic + asset loading still execute).
- `--quit-after 200` — auto-quit after 200 frames so it doesn't run forever (`_Process` loops otherwise).
- First run also imports assets + may build the C# solution (slower); subsequent runs are quick.

**One-liner smoke test** (build host, run, assert clean) — copy/paste:
```bash
cd C:/Users/Bryan/Projects/Xonotic/VortexArena && \
dotnet build VortexArena.csproj -c Debug --nologo -v q | grep -E "Build succeeded|error" && \
timeout 180 "$GODOT" --headless --path "$PWD" --quit-after 200 > /tmp/run.log 2>&1 ; \
echo "hard errors: $(grep -cE '^ERROR:|SCRIPT ERROR|Unhandled exception' /tmp/run.log) | warnings: $(grep -c 'WARNING:' /tmp/run.log)" ; \
grep -iE "VortexArena boot|MenuState\]|NetGame\]|loaded .* shaders|collision brushes|spawned" /tmp/run.log
```

**Expected clean output** (hard errors: 0, warnings: 0). With no boot flag the host comes up at the **main menu**
(the lightest smoke), so you get the registry banner + the config load — no match is started:
```
=== VortexArena boot ===
Weapons:   24
[MenuState] config: 6462 cvars from 25 cfg files (374 aliases, 0 missing).
```
Add `--map stormkeep` (or `--host stormkeep --bots 2`) to boot a 0-bot listen server on a real map instead —
that adds `[NetGame] listen server on 127.0.0.1:26000 …`, `[AssetSystem] loaded … shaders`, the map's
`collision brushes`, and `handshake accepted` to the log (the heavier smoke; needs the stormkeep map).
Error patterns to grep for: `^ERROR:`, `SCRIPT ERROR`, `Unhandled exception`, `WARNING:`, `at VortexArena.` (managed
stack frames). Godot prints managed exceptions with a `WARNING:`/`ERROR:` banner + a C# stack trace.

---

## Bot-player mode (unattended runs that exercise the PLAYER path)

`cl_bench_spectate` watches a bot play. That covers rendering and the sim, but the whole player pipeline —
input sampling, the client predictor, input encode/ack, the reconcile against authority, client fire
prediction, weapon/viewmodel state — never runs, because nothing is producing local input. Perf and crash
numbers gathered that way are blind to all of it.

Bot-player mode hands the **local human player slot** to a bot brain, so an unattended run drives that code
for real. The player stays a real client (`IsBot` is false): the brain only supplies what a pair of hands
would, and the command still travels sample → predict → encode → ENet → server authority → snapshot →
reconcile.

It is **compile-gated and cannot be enabled any other way** — a brain steering a human player is mechanically
an aimbot, so the gate is the compiler, not a cvar a config or server could set. Nothing is compiled in
unless you ask for it, and even then it stays dormant until the CLI flag is passed:

```bash
dotnet build VortexArena.csproj -c Debug -p:VaBotPlayer=true
```

```bash
"$GODOT" --path . --host stormkeep --gametype dm --bots 6 --bot-player --cvar sv_autopause 0 --quit-after-seconds 90
```

- `--bot-player [skill]` — skill is the QC bot rung (0..10), default 5.
- **`--cvar sv_autopause 0` is required.** A solo match auto-pauses when the window loses focus, so an
  unattended run silently idles and measures nothing.
- The harness sets `g_forced_respawn 1` itself. Without it the slot dies once and stays a corpse for the rest
  of the run — every other metric still looks healthy while nothing is being exercised.
- It prints a heartbeat every 5 s so you can confirm it is actually playing rather than stuck on a wall:

  ```
  [bot-player] t=42s travelled=9991qu speed=0qu/s firing-ticks=51 health=100 frags=0 deaths=2 respawns=2 goal=no enemy=yes
  ```

  `travelled` is integrated from the **authoritative** origin, so it only advances if the synthesised input
  really made the round trip through prediction, the wire, and server physics. `deaths`/`respawns` tracking
  each other is the proof the respawn cycle is turning over.

Never define `VaBotPlayer` for a release or export build. Keep every use inside `#if VA_BOTPLAYER`.

Known limitation: the brain switches weapons server-side (as it does for bots), so the client's
weapon-switch prediction is not driven by this; movement, aim, firing and the reconcile all are.

---

## Run visually (the editor — to actually *see* it)

Headless doesn't render. To walk around the scene:

1. Launch `Godot_v4.6.3-stable_mono_win64.exe` → **Import** → pick `VortexArena/project.godot`.
2. Top-right **Build** (🔨) to compile the C# solution, then **Play** (F5) → runs `Main.tscn`.
3. Controls: **WASD** move, **mouse** look, **Space** jump, attack key fires. (Input is sampled in `game/net/NetGame.cs`.)
4. Or from CLI, windowed: `"$GODOT" --path "C:/Users/Bryan/Projects/Xonotic/VortexArena"` (omit `--headless`).
5. For an **automated frame an agent/CI can inspect**, add `--screenshot <path>` (writes a PNG then quits) —
   see Tricks → *Visual capture* below.
6. To frame a **specific spot on a map** (an item pickup, a lightmap seam, a prop) without walking there, add
   `--observe "<x y z> [yaw pitch]"` (+ optional `--look-at "<x y z>"`) — see Tricks → *Observer camera* below.

### `./vx run` — and which build you actually get

```bash
./vx run                      # the RELEASE export from dist/ — what a player runs
./vx run debug                # the PROJECT: editor engine + Debug C#
```

Extra args pass through to the game unchanged (`./vx run --host stormkeep --bots 2`).

#### It is safe to type in any state of the tree

`./vx run` is the one command that should always be the right answer. Before launching it checks what the
launch actually needs and offers to run whatever is missing, one `[Y/n]` at a time:

| what is missing | what it offers |
|---|---|
| the Godot engine | `./vx setup` — or `./vx build-engine --target editor --install` on an architecture with no upstream build |
| the export templates | `./vx engine` — or `./vx build-engine --arch <a> --install` for a source-only platform |
| the export itself | `./vx export --preset <the one for this machine>` |
| the map packs | `./vx maps` (advisory — the game starts without them, it just has nothing to play) |
| `data/` | nothing: the core content is committed, so its absence means a broken checkout |

**A tree that is already built asks nothing** — every check short-circuits when its requirement is already
met, and launching an existing export needs neither the engine nor the templates, so neither is demanded.
Requirements are checked in dependency order and reported together, so a fresh clone sees the whole list at
once instead of discovering it one failure per run.

Nothing expensive starts without a yes. Compiling the engine takes hours and the map packs are about a
gigabyte, so an unattended `vx run` that began either would be worse than the error it replaced:

- **`-y` / `--yes`** — answer every prompt with yes. For scripts and unattended machines.
- **`-n` / `--no-build-check`** — change nothing and prompt for nothing; report what is missing and launch
  if it still can.
- **stdin redirected** (CI, a pipe) — never prompts. It prints the problem and the exact command, and fails
  only if the missing piece was required.

If the game then exits non-zero within ten seconds, that is reported as a **failed launch rather than a
session**, with the three things worth trying in order (re-export, `./vx run debug` for the real error, and
`./vx doctor`). A run you actually played is never described that way.

Two things to know about which build you get:

| | `./vx run` (default, since 2026-08-03) | `./vx run debug` |
|---|---|---|
| what runs | the export at `dist/<platform>/` — what a player runs | Godot editor binary on `project.godot`, loading `.godot/mono/temp/bin/Debug/` |
| `OS.IsDebugBuild()` | false | **true** |
| consequences | ships-as-shipped | frame profiler defaults on; `showfps`/`showposition` default on; frame times **not** release-representative |
| iterate by | `./vx export` (minutes) | `./vx build` (seconds) |

The default flipped to release on 2026-08-03: what launches by default is now the thing every perf number is
measured against, and the non-representative Debug project is the explicit opt-in (`debug`). `--release` is
still accepted as a no-op for older scripts/muscle memory. `./vx run` prints which of the two it picked
before launching, so a capture can't quietly be the wrong build.

Before launching, both forms compare the newest `game/`+`src/` source against the artifact they are about to
run and offer to rebuild if it's older (~tens of ms for ~800 files, i.e. invisible next to engine startup).
It is a modification-time heuristic, not a dependency graph, so declining is a normal answer and a
non-interactive caller (CI, a script, stdin redirected) is warned and launched rather than blocked on a prompt.
Skip it entirely with **`-n`** / `--no-build-check`.

### Where an exported build gets its content

`export_presets.cfg` excludes `data/*` from the pck, so **`dist/<preset>/` holds only the binary** and the
content has to be named. `./vx run` does that with `--data <repo>/data`; `tools/perf-run.*` do the same.

Until 2026-08-03 this worked differently: `run-release.sh` and `perf-run.*` dropped a **symlink/junction** at
`dist/<preset>/data` pointing at the repo tree. That is retired, and clearing the leftovers is not
housekeeping — `tools/package.sh` writes to that exact path, so an `rsync --delete` or `rm -rf` aimed there
resolved straight into the committed content tree.

- `./vx doctor` reports any leftover link it finds.
- `./vx export` and `./vx run` remove them — **the link only**. A *real* directory there is a packaged install
  (`package.sh` puts a genuine ~1.6 GB copy in the same place) and is never touched.
- `package.sh` replaces a link with a real copy before writing, so packaging over an old tree is safe.

**A bare `dist/<preset>/VortexArena.exe` therefore loads nothing** — it starts, mounts no content and renders
an empty world. That is expected: use `./vx run`, or `tools/package.sh` for something to hand to someone.
`vx export` prints a reminder to that effect.

---

## Visual QA (T5 — Wave A5)

Verifying the renderer is **split in two**, because the headless renderer (`dummy_video`) renders *nothing* —
`GetViewport().GetTexture().GetImage()` is null headless (`game/ScreenshotHook.cs`), so no rendered-frame or
pixel check can run in CI.

| Half | What it checks | How | Where |
|---|---|---|---|
| **Headless (automated)** | every stock map *loads* + has renderable/collidable geometry; every model *loads* + has a valid bone parent-chain (IQM additionally: non-singular bind pose; DPM/MD3 skip the determinant/unit-scale check per shipped DP model baselines); every `.shader` *compiles* (parses, no hard failure) | `VisualQaTests.cs` (pure xUnit over the parsed asset structures — no GPU, self-skips without `data`) | `ci/ci.sh` step 5; `dotnet test … --filter VisualQa` |
| **Windowed (manual eye-check)** | actual on-screen *correctness*: lightmap/deluxemap direction, patch smoothness, flare quads, material color, bone pose | `tools/visual-qa.sh` captures a real frame per map + per model into `screenshots/`; then a human (or an agent via the Read tool) eyeballs each PNG against the checklist below | `tools/visual-qa.sh` + the checklist below |

**The headless half is NOT a substitute for the eye-check.** A map can load with all counts in range and still
render wrong (magenta walls, flat lighting, faceted curves). The structural assertions only catch *load* and
*structure* regressions; visual correctness is **only** decidable on-screen.

### Capture the frames

```bash
export GODOT="/c/Program Files/Godot/Godot_v4.6.3-stable_mono_win64_console.exe"
tools/visual-qa.sh                 # every stock map + every hero model → screenshots/
tools/visual-qa.sh --map stormkeep # just one map
tools/visual-qa.sh --models        # just the player models
tools/visual-qa.sh --frames 240    # let shadows/streaming settle longer before each shot
```

Each capture opens a window for ~1.5 s and self-quits (windowed only — `--headless` writes a blank PNG). The
PNGs land in `screenshots/` (git-ignored, `.gdignore`'d). **`Read` each PNG to view it.**

### Windowed checklist (run per captured PNG)

Compare to an upstream Darkplaces baseline screenshot of the same map/model where one has been collected
(collecting baselines is a future task). Until then, judge against the Base look:

- [ ] **Materials / textures** — no **magenta** missing-texture walls; hero textures, `_norm`/`_gloss`
  variants and DDS-compressed textures all resolve (the first windowed capture caught stormkeep's DDS walls
  rendering magenta while the headless smoke still said `0 errors` — see Tricks → *Visual capture*).
- [ ] **Lightmaps / deluxemaps** — baked lighting reads as directional, not flat/fullbright; deluxemapped maps
  (the `IsDeluxemapped` ones) show light *direction* modulation on walls, not a uniform wash.
- [ ] **Patches (bezier curves)** — curved surfaces (arches, pipes, domes) render **smooth**, not faceted /
  collapsed; no gaps at patch seams.
- [ ] **Billboards / flares** — `Q3FACETYPE_FLARE` light flares appear as textured quads facing the camera, not
  invisible and not opaque black squares.
- [ ] **Model bone pose** — the player model stands **un-twisted** (no bones collapsed to the origin or folded
  inside-out), feet on the floor, the idle/bind pose matching Base. A twisted model points at a skeleton or
  bind-pose decode bug the headless parent-chain/non-singular assertions did *not* catch on-screen.

If something looks wrong, the headless `VisualQaTests` won't have flagged it — file it against the relevant
loader/builder (`MapLoader`/`BspReader`, `BezierPatch`, `IqmBuilder`/`Md3Builder`/`DpmBuilder`,
`LightmapShader`, the material pipeline).

---

## Video capture (T65): demo clips to AVI / mp4 / ogv

Spec: `planning/specs/video-capture.md`. A capture renders a **demo** (`.xgd`) to a movie with Godot's Movie
Maker: every frame is one fixed step of `1/fps`, the audio is mixed in lockstep with the pictures, and a slow
machine only takes longer, never drops frames. Live play is not captured: record it (`record`, `sv_autodemo`),
then capture the demo.

```bash
# one clip: 15 s of a demo, 60 fps, 1080p, following one player
"$GODOT" --path . --playdemo match --capture clips/frag.mp4 --capture-range 6:52-7:07 \
         --capture-fps 60 --capture-size 1920x1080 --capture-view follow:Pika
# a bookmark's window (demo_bookmark_pre / _post around it) — needs bookmarks in the demo, see below
"$GODOT" --path . --playdemo match --capture clips/frag.mp4 --capture-bookmark 3
# many clips in one run (the frag-movie workflow)
"$GODOT" --path . --headless --capture-batch clips/jobs.json
```

**How it runs (why there are several processes).** Godot only turns Movie Maker on at launch (`--write-movie`;
there is no runtime switch in 4.6), so the process you start is the **capture runner**: it boots no menu and no
match. For each clip it starts the game again as a **render child** (`--playdemo <demo> --write-movie
<clip>.capture-raw.avi --fixed-fps N [--resolution WxH] --capture-job <clip>.capture-job.json`), waits for it,
cuts the clip out of the raw movie, and transcodes it. One clip renders at a time, in its own window; the
runner itself may be `--headless` (recommended: it has nothing to show). Exit code: 0 every clip written,
1 some failed, 2 bad arguments. The render child replays the demo single-threaded (as every replay) with its
own fixed-step drive: it holds the demo paused while the map loads, renders `--capture-warmup` frames (default
90) for streaming and shaders, seeks to `--capture-preroll` seconds (default 1) before the clip, then plays at
exact frame steps (frame *n* shows demo time `start + n/fps`), and quits a few frames after the clip, which
finalizes the movie. The runner then keeps only the clip's frames: the loading screen, warm-up and pre-roll
are trimmed off by copying AVI chunks (no re-encode).

What a render child is given, and refuses:

- **Pinned cvars** (`--cvar`, after any of yours, so they win): `vid_fullscreen 0`, and `vid_width`/`vid_height`
  at `--capture-size` when one is given (the config's video settings would otherwise resize the window after
  Movie Maker started); `vid_vsync 0`, `cl_maxfps 0`, `cl_frame_governor 0` (a capture renders as fast as the
  machine allows); `showfps`, `cl_showfps`, `showposition`, `cl_showposition`, `cl_frameprofiler` 0 (wall-clock
  readouts would be burned into the movie and differ in every render; the debug build's default-on is off too).
- **Your `+commands`**: only `+set`/`+seta` of other cvars travel to it. `+connect`, `+map`, `+exec` and the rest
  are dropped: a child replays its demo and nothing else.
- **Its playhead**: `demo_seek`, `demo_speed`, `demo_pause`, `demo_step`, the speed ladder, `demo_at` triggers,
  `playdemo` and `capture` are all refused in a render child, so a stray key in the capture window cannot move
  the clip or start another capture.
- **Saving**: a runner (`--capture`, `--capture-batch`) and a render child (`--capture-job`) never write
  `config.cfg`.
- **Time limits** (failure only; they never change a frame): 300 s for the replay to become ready, 60 s without
  a frame step once it is, and a runner backstop per clip (those two plus 2 s per frame the clip can render)
  that stops a child whose own checks could not fire. A failed clip does not stop the batch.

| Flag | Meaning |
|---|---|
| `--capture <out>` (alias `--capture-video`) | Output file. The extension picks the format: `.avi` (always works), `.mp4`, `.ogv` (need ffmpeg; without it the AVI is kept and the log says so). No extension: `capturevideo_format`. Needs `--playdemo <demo>`. |
| `--capture-range <a>-<b>` | Demo seconds or `m:ss` (`412.5-427.5`, `6:52-7:07`, also `a,b`). Clamped to the demo. Default: the whole demo. |
| `--capture-bookmark <id\|#n\|label>` | A bookmark's window `[mark − demo_bookmark_pre, mark + demo_bookmark_post]` (spec §17.4). An unknown bookmark is an error, never a whole-demo capture. |
| `--capture-fps <n>` | 1–240 (default `capturevideo_fps`, 60). |
| `--capture-size <W>x<H>` | Window/movie size; `0` = the default window size. mp4/ogv are padded to even sizes. |
| `--capture-format avi\|mp4\|ogv` | When the output has no extension (must not contradict it). |
| `--capture-view <view>` | Fixed for the whole clip: `auto` (default: follow the recorded player with the lowest id, else free-fly), `follow:<id\|name>` (an id or name in the demo's roster; anything else fails and lists the roster), `freefly[:x y z pitch yaw]`, `director:<name>` (any `camera_director list` entry). |
| `--capture-script <path.xgcs>` | A camera-path script as the view (T75). **Reserved:** the flag is validated and wired, but this build has no script player yet, so such a clip fails with a message saying so. |
| `--capture-quality <0..1>` | mp4 CRF (1 → 12, 0.75 → 18, 0 → 36) / ogv quality. The AVI's own MJPEG quality is the project's Movie Maker setting (`editor/movie_writer/*` in `project.godot`; not set per clip). |
| `--capture-ffmpeg <path>` | ffmpeg to use (default `capturevideo_ffmpeg`, `ffmpeg` on PATH). |
| `--capture-keep-avi` | Keep the trimmed AVI after a transcode. |
| `--capture-hashes` | Also write `<out>.frames.txt`: a SHA-256 per frame (picture and sound). Two captures of the same clip should produce identical files; `diff` them to check. |
| `--capture-warmup <frames>`, `--capture-preroll <seconds>` | See above. |
| `--capture-batch <jobs.json>` | Many clips; the flags above become the batch's base settings. |

Beside the output, while a clip renders: `<name>.capture-raw.avi` (the whole movie), `<name>.capture-job.json`
and `<name>.capture-result.json`. They are removed on success and kept on failure for inspection. A
`--capture-batch` run also appends its log to `<jobs.json>.log`.

**Job file** (`--capture-batch`). Unknown keys are errors (a typo must not capture the whole demo), and one bad
job refuses the whole file. Relative `out` and `script` paths are relative to the job file; a demo name follows
the `--playdemo` rule (a bare name is `<user>/demos/<name>.xgd`). Precedence: cvars < flags < `defaults` < the job.

```json
{
  "version": 1,
  "demo": "match.xgd",
  "defaults": { "fps": 60, "size": "1920x1080", "format": "mp4", "view": "auto" },
  "jobs": [
    { "out": "frag1.mp4", "range": "6:52-7:07" },
    { "out": "frag2.mp4", "bookmark": "3", "view": "follow:Pika", "pre": 4 },
    { "out": "whole.avi", "demo": "other.xgd" }
  ]
}
```

Settings keys: `fps`, `size`, `format`, `view`, `script`, `quality`, `ffmpeg`, `keepAvi`, `hashes`,
`warmupFrames`, `preroll`, `pre`, `post`. Job keys: `out` (required), `demo`, `range` (`"a-b"` or `[a, b]`),
`bookmark`.

**From a running replay (console, cfg, aliases).** `capture` queues clips of the demo being watched, and
`capture run` writes them to `<user>/capture/jobs-<time>.json` and starts a headless runner on it (log beside
it; `capture status` shows the last line). The game keeps running; note that the render child is a second game
client beside it while it renders.

```
capture clip frag1 6:52-7:07                  // a span (seconds or m:ss)
capture here frag2 8 3 view=follow:2          // 8 s before the playhead to 3 s after (default demo_bookmark_pre/post)
capture bookmark frag3 3
capture demo whole format=avi
capture list | remove <n> | clear | run | status
// options on any add: fps=N size=WxH format=avi|mp4|ogv view=<view> script=<path.xgcs> quality=Q hashes keepavi
alias clipit "capture here clip 10 4; capture run"
```

Cvars (saved): `capturevideo_fps` (60), `capturevideo_width`/`_height` (0 = window), `capturevideo_format`
(mp4), `capturevideo_view` (auto), `capturevideo_ffmpeg` (ffmpeg), `capturevideo_quality` (0.75),
`capturevideo_dir` (`videos`, under the user data folder; relative console outputs go there),
`demo_bookmark_pre` (10) / `demo_bookmark_post` (5; both registered by the bookmark work, T78, and read with
those defaults until then). The command-line runner has no cvar store: it reads these
from the saved `config.cfg` and from `--cvar` pins.

**Bookmarks.** `--capture-bookmark` and `capture bookmark` resolve against the demo's bookmarks: the `demo_bookmark`
marks in its format-v3 marker trailer (`DemoTrailerCaptureMarkers`; user marks only, so `#1` is the first thing
someone marked, not the first kill). The ids are the ones `demo_markers` lists and `demo_bookmark` printed. A v2 or
crash-truncated demo has no trailer, so a bookmark request on one fails with "this demo has no bookmarks". The
`.xgb` sidecar (T63, marks taken during playback) does not exist yet.

**Not verified on a real engine yet** (written on a machine where no game client may run). Before relying on
it, check by hand: a clip's first and last frames against `--capture-range` (the trim calibrates from the quit
frame; the runner logs a note if the engine's frame numbering is offset); audio present and in sync (the child
runs with `VORTEX_AUDIO_NOIDLEMUTE=1` so an unfocused window still records sound); `--capture-size` honored;
two `--capture-hashes` runs of the same clip identical (see the spec's determinism notes for what can still
differ); ffmpeg's mp4/ogv play in a browser / VLC.

---

## Menu / front-end

`Main.cs` now boots the **`Shell`** (the app coordinator) which shows the **main menu** front-end and owns the
menu↔match lifecycle. The menu is a faithful C#/Godot port of Xonotic's QuakeC menu (`Base/.../qcsrc/menu/`):
a Nexposee of Singleplayer / Multiplayer / Media / Settings / Credits / Quit plus ~50 supporting dialogs
(full 7-tab Settings tree, Multiplayer profile/mutators/server-info, Media, the 22-panel HUD editor, first-run/
ToS/welcome/team-select, tools, confirms). Architecture:

- **Shared cvar store.** Every menu widget binds an engine cvar via the toolkit in `game/menu/framework/`
  (`Widgets.CheckBox/Slider/TextSlider/RadioButton/InputBox/CommandButton`, `Dependent.Bind`/`BindNot` =
  QC `setDependent`). `MenuState` (boot) mounts the VFS once, loads `xonotic-client.cfg`+`xonotic-server.cfg`
  into one process-wide `CvarService`, layers `~/XonData/config.cfg` on top, and hands that store + VFS to each
  match (so a setting changed in the menu is live in-game and persists). Apply/restart buttons route through
  `MenuCommand`.
- **Dialogs** live in `game/menu/dialogs/` (one C# file per QC `dialog_*.qc`); `DialogSettingsAudio.cs` is the
  reference pattern. Settings persist to `~/XonData/config.cfg` on Back/Apply — but only cvars the shipped cfg
  tree declares `seta` (or DP-archived engine cvars / explicit user `seta`s), and only when moved off the
  shipped default (the DP `Cvar_WriteVariables` rule; see reference/CVARS.md "Persistence"). Automation runs
  (`--quit-after-seconds` / `--no-save-config`) skip the save entirely.
- **User data dir.** All writable per-user data — `config.cfg` (cvars + keybinds), `settings.cfg`,
  `favorites.cfg`, the `sdfcache/`, and the profiler dumps — lives under **`~/XonData/`** (resolved by
  `game/UserPaths.cs`, the writable-side counterpart to `DataPaths`), *not* Godot's hidden `user://` dir. Set
  the `VORTEX_USERDIR` env var to an absolute path to override it (tests/CI use this to keep `~` clean).
  `MenuState.Boot` does a one-time copy of an existing `user://` `config.cfg`/`settings.cfg`/`favorites.cfg`
  into `~/XonData` on first run, so an upgrade keeps the player's saved prefs.
- **User gamedir — where a player's own content goes.** **`~/XonData/data/`** (`UserPaths.GameDir`, created on
  first boot together with its `maps/` subfolder) is mounted as a second content root, *after* the shipped one
  and therefore **above** it — DP's `~/.xonotic/data`. Same layout as the shipped tree: map packs in
  `~/XonData/data/maps/*.pk3`, anything else as a loose `.pk3`/`.pk3dir` at the top. A map dropped there shows
  up in the create-game maplist and the host loads it, with no repo or install edit.
  - Because the user root outranks the shipped one, a user pack **can shadow core content** — that is what
    makes an override pack work, and it is DP's behaviour, but a pack carrying e.g. its own
    `xonotic-client.cfg` or `textures/` will win over the shipped copy.
  - Nothing is cached across the boundary: `MapList` enumerates `maps/*.bsp` off the search path, so shipped
    and user maps are one list.
- **In-game:** Escape opens the pause menu (`Shell` pauses the tree; Disconnect returns to the main menu).

**Boot / capture flags** (on the windowed run):
- *(default)* → main menu.
- `--map <vpath>` → boot straight into a match on that map (the smoke test; bypasses the menu).
  `--gametype <short>` selects the boot gametype (dm/ctf/…).
- `--model <name>` → boot the no-net player-model viewer on `models/player/<name>.iqm` (a turntable contact
  sheet — the model at several angles, bind pose), for visual-QA capture. e.g.:
  ```bash
  "$GODOT" --path . --model erebus --resolution 1280x720 --screenshot "$PWD/screenshots/model_erebus.png"
  ```
  `tools/visual-qa.sh --models` drives the full per-model sweep. (Headless renders blank — run windowed.)
- `--menu-screen <id>` → open one dialog for a screenshot. ids: `settings` (or `settings:Audio` to pick a tab),
  `media` (or `media:Demos`), `multiplayer`, `singleplayer`, `create`, `credits`, `pause`, `profile`,
  `mutators`, `serverinfo`, `incompatible`, `teamselect`, `firstrun`, `tos`, `welcome`, `hudpanels`,
  `hudweapons`, `cvarlist`, `settingsreset`, `bindingsreset`, `sandbox`, `disclaimer`. e.g.:
  ```bash
  "$GODOT" --path . --menu-screen "settings:Audio" --screenshot "$PWD/screenshots/audio.png"
  ```
  Then `Read` the PNG to inspect the dialog. (Headless renders blank — run windowed.)
  `nexposee:<Title>[:<Tab>]` (e.g. `nexposee:Multiplayer:Create`, or `nexposee:Settings:Game/HUD` for a topic of
  the Settings dialog's Game tab) instead opens a main-menu dialog where the
  player sees it — centred in the nexposee, at Xonotic's size — which is what to compare against Xonotic's own
  menu (`--legacy-menu`, driven by `VORTEX_LEGACY_SCRIPT`; `menu_cmd directmenu servers` / `profile` / `settings`
  / `media` there, and a tab or topic with no name of its own is reached by `mouse x y` + `click` lines in window
  pixels. Singleplayer has no name at all: open `nexposee` and click its panel, at 450 320 in a 1280x720 window).
  `tools/menu-parity/capture.sh` takes both shots in one go (plus menu.dat's draw list, the exact position of
  everything it draws) and `tools/menu-parity/compare.py` diffs them: per-region pixel offsets, label extents,
  a side-by-side sheet. A dialog ported onto `QcGrid`/`QcLook` should come out at zero offset everywhere.

---

## Demos: record, replay, bookmarks

A server records an omniscient `.xgd` demo of every match by default (`sv_autodemo 1`) into `<user://>/demos/`;
`record <name>` / `stop` do it by hand and `playdemo <name>` boots a replay host on the demo's map
(planning/specs/demo-replay-and-spectator.md). Time control in a replay: `demo_pause`, `demo_seek <s|m:ss|±rel|pct%>`,
`demo_speed <factor>` (negative rewinds, 0 pauses), `demo_step [ticks]`, `demo_time`, `demo_at <t> <command>`.

Format v3 (T78) demos also carry the scoreboard, the match timer, every player's view angles (first-person follow),
recorded chat (public; team and spectator chat in server demos; never private messages), looping sounds that come
back after a seek, and timeline markers. A v2 demo still plays, without those; the console says so when it opens,
and says when the installed map differs from the one the demo was recorded on.

| Command | What it does |
|---|---|
| `demo_bookmark [label]` | While recording: mark this moment (a User marker in the demo). Debounced by `demo_bookmark_min_interval`; `sv_demo_bookmark 0` refuses requests from clients. Not available during playback yet (needs the `.xgb` sidecar). |
| `demo_markers [all]` | In a replay: list the bookmarks (`all` adds the automatic kill / flag / round markers). |
| `demo_bookmark_next [all]`, `demo_bookmark_prev [all]` | In a replay: jump to the next / previous mark, `demo_bookmark_pre` (10) seconds before it. |

---

## Configuration knobs

- **`Main.cs`** parses the boot flags (above) and constructs the `Shell`, which owns the menu↔match lifecycle.
  `--map <name>` boots a match on any of the 31 official maps in `xonotic-20230620-maps.pk3` (e.g. `solarium`,
  `afterslime`); `--model <name>` boots the model viewer on `models/player/<name>.iqm`.
- **`+<command> [args]`** runs a console command at boot — DarkPlaces' `+command` command line, so
  `./vx run +toggleconsole`, `+exec mytest.cfg`, `+connect 10.0.0.4` and `+search max fps` all work the way a
  Xonotic player expects. Each `+` takes the arguments after it up to the next `+` or `--`, and they run **last**
  in the boot sequence (after the cfg tree, `config.cfg`, the `--cvar` pins and the console's own
  registrations), so a launch-time command is always the final word. This is also the only way to script the
  console for a `--screenshot` capture — `--screenshot shot.png +toggleconsole +clear +help` photographs the
  console with a known state on screen.
- **`--maxplayers <n>`** sets the server's slot count for this boot — humans and bots in one budget (DP's
  `-dedicated N`/`-listen N`). Applied **after** the cfg tree and `server.cfg`, so it wins over the shipped
  `maxplayers 32`; this deliberately inverts DP's own ordering (there the cfg wins, which would make the flag
  inert) to match how `--cvar` already behaves. See the dedicated-host section above for the command form.
- **`--data <dir>`** overrides the content mount (default `res://data`, resolved project-relative — a
  `res://`/`user://` or absolute OS path also works). Point a dev build at an external gamedir, or give a
  packaged build a data dir that isn't beside it. **`./vx run` passes this automatically** (`--data
  <repo>/data`), which is what lets `dist/<preset>/` hold nothing but the binary — pass your own `--data` and
  vx defers to it.
- **`ModelViewer.ModelName`** (`game/ModelViewer.cs`) is the model-viewer's settable seam — the bare hero name
  (`erebus`) or an explicit `models/...iqm` vpath, fed from the `--model` flag.
- **`nuget.config`** adds the editor's bundled package source — needed for `dotnet` to restore `Godot.NET.Sdk
  4.6.3`. If you upgrade Godot, bump the SDK version in `VortexArena.csproj` **and** the path/version here.

---

## Gotchas

- **SDK version must match the editor.** `VortexArena.csproj`'s `Sdk="Godot.NET.Sdk/4.6.3"` must equal the installed
  Godot version, or GodotSharp API mismatches at load. Bump both on a Godot upgrade.
- **Stale `obj/` + `.godot/` after an SDK change** → duplicate `AssemblyInfo`/`TargetFramework` errors. Fix:
  `rm -rf obj bin .godot/mono` then rebuild.
- **The host project globs `**/*.cs`** from its root; `VortexArena.csproj` `<Compile Remove>`s `src/`, `tests/`,
  `planning/`, `.godot/`, `obj/`, `bin/` so it doesn't double-compile the libraries. Don't drop those removes.
- **`dotnet build VortexArena.csproj` outputs to `.godot/mono/temp/bin`** (the Godot SDK redirects it), not `bin/` —
  that's where the engine looks for the assembly.
- **Maps:** the **31 pinned packs** in `data/maps.lock.json` (29 playable maps, the `_hudsetup` utility level and
  `shared`) install as one `.pk3` each into `data/maps/` via `tools/data/fetch-maps.py`, from the `VortexFPS/VortexMaps`
  release named there. DarkPlaces' `_init` boot stub is no longer one of them (dropped in maps-2026.08), and the
  `startmap_dm` alias that loaded it is gone from `xonotic-server.cfg`. Map lists offer only `maps/<name>.bsp` (never
  a nested bsp) and skip a map whose `.mapinfo` says `forbidden` (`_hudsetup`), or `hidden`/`frustrating` unless
  `g_maplist_allow_hidden`/`g_maplist_allow_frustrating` allow it — such a map still loads by name. To add more,
  drop another `*.pk3` into `data/maps/` — `MountGameDir` picks it up automatically. **A player** adds maps to
  `~/XonData/data/maps/` instead (the user gamedir, above), which needs no write access to the install.
- **`fs_rescan`** (DP `FS_Rescan_f`) re-reads the content search path *without a restart*: drop a `.pk3` into
  either gamedir, run `fs_rescan`, and the map is in the maplist and loadable. Registered on the shared
  interpreter (console, a bind, `server.cfg`) **and** as a server-console/rcon command, so a dedicated operator
  can add a pack and `gotomap` onto it live. It prints
  `N mounts (A added, R removed, U reused), M maps, T ms`.
  - Unchanged packs are **carried over, not re-opened** — re-reading a stock tree's packs (central directory
    plus the symlink pass, ~974 entry reads for `shared.pk3` alone) would be seconds of disk work. What is
    left is a re-walk of the directory mounts plus the shader re-parse: **~90 ms on the stock tree**
    (measured 2026-08-01, 42 mounts / 32 packs reused / 10 directory mounts rebuilt). It is synchronous, and
    on a `sv_threaded` host it runs on the sim thread — hence the timing in the output.
  - It refreshes where files are *found*, not what is already loaded (same line DP draws): the shader table and
    the menu's map/preview caches are rebuilt, but textures/models already decoded this session keep their
    loaded copies until a map change or `vid_restart`.
  - Everything that lists maps reads the rescanned path: `map`/`gotomap`/`editor <map>`, `lsmaps`, the Create
    Game list (an open one refreshes itself), and an empty `g_maplist`'s rotation. A public server with
    `sv_master_catalog 1` also rebuilds the map catalog it reports to the master (in the background, as
    `sv_master_catalog_refresh` does).
  - Deleting a mounted `.pk3` works on Windows too (the archives are opened `FILE_SHARE_DELETE`); the name is
    released when the rescan disposes the mount. Overwriting one **in place** while it is mounted still is not
    possible on Windows — delete, `fs_rescan`, then copy the replacement.
- **Console command dispatch — the `commands.cfg` alias chain.** Nearly every player-facing verb is an alias:
  `alias lsmaps "qc_cmd_svcmd lsmaps ${* ?}"`, where each `qc_cmd_*` is itself an alias resolving — via the
  `if_client`/`if_dedicated` pair in `xonotic-common.cfg` — to one of **four prefix verbs**:

  | alias prefix | resolves to | meaning |
  |---|---|---|
  | `qc_cmd_cmd`, `qc_cmd_svcmd` | `cmd <verb>` | client→server (DP `Cmd_ForwardToServer`) |
  | `qc_cmd_sv` | `sv_cmd <verb>` | server/admin command |
  | `qc_cmd_cl`, `qc_cmd_svcl` | `cl_cmd <verb>` | client-side command |
  | `qc_cmd_svmenu` | `menu_cmd <verb>` | front-end command |

  In QC those four are registered commands. **They did not exist in the port**, so all ~158 aliases expanded
  correctly and then died on the last hop — reaching the router as an unknown `cmd <verb>` line and coming
  back `Unknown command`. `ConsoleOverlay.RegisterHostCommands` now supplies that hop, which is what makes
  `printmaplist`, `records`, `rankings`, `ladder`, `teamstatus`, `info`, `time`, `cvar_changes`, `gotomap`,
  `shuffleteams` and the rest reachable from the client console at all. `CommandDispatchTests` asserts the
  chain against the shipped cfgs — including a sweep proving no alias is stranded.
  - `sv_cmd` is deliberately **not** forwarded to a remote server: the tail alone would hit that server's
    client-privilege gate and be rejected, so a round trip would only turn an honest local message into a
    confusing remote one.
  - `cl_cmd` dispatches only *registered* names. Registered names outrank aliases, so re-entering the
    interpreter for one cannot loop back through the alias that sent us there — `help` is literally
    `"cl_cmd help; cmd help"`.
- **`lsmaps [gametype]`** lists the installed maps (QC `CommonCommand_lsmaps`), and **answers with no server
  running**: it is registered client-side (ahead of its alias), so at the menu it prints this install's
  catalog off the search path instead of the "no server — start a match first" hint. With a game live the
  server still owns the answer (forwarded as the bare verb), and a listen/dedicated host feeds its reply from
  the *same* formatter (`MapList.LsmapsReply` → `CommandReplies.MapCatalogReply`), so the two cannot disagree.
  - Offline the list is unfiltered — QC's gametype filter (`MapInfo_CheckMap`) is a property of a *running*
    gametype, and there is none. Pass one to filter: `lsmaps ctf`.
  - **`maps`** and **`listmaps`** are aliases for it (`vortex-client.cfg`), arguments included: `maps ctf`.
- **Sounds** load from the mounted content (`sound/*.ogg|wav`) via `AssetLoader.LoadSound` (wired into
  `ClientWorld.AudioLoader`); the old `res://sound/<sample>.ogg` convention remains as a fallback. The same
  loader feeds **announcer voices** (`HudNotifications.AudioLoader` → `sound/announcer/<voice>/<snd>.ogg`).
- **HUD art** (weapon icons, numbered crosshairs, kill-notify icons) resolves from the mounted content via
  `TextureCache.VfsResolver` → `AssetLoader.LoadTexture` (skin-aware `gfx/hud/<skin>/…`), with `res://art/hud`
  + colored-box/vector fallbacks. So both the visuals and audio of the HUD now come from the mounted content.

---

## The developer console

Backtick (`` ` ``) toggles it, anywhere — menu, loading screen, match. Typed lines go through the *same*
`ConfigInterpreter` that loads the `.cfg` tree, so the console interprets a line exactly as a config file would.

**Finding things.** `search <words>` is the entry point and takes several keywords, matching them against
**descriptions** as well as names, over cvars, commands *and* aliases alike — so `search max fps` finds
`cl_maxfps`, `search crosshair color` finds `crosshair_color`, and `search scrollback` finds the `condump`
command through its help string. Results are ranked and printed **worst first, best last**, so the answer is on
the line directly above the prompt after a long list has scrolled by. `apropos` is the same command under DP's
name; a keyword carrying `*`/`?` is globbed, so `search g_balance_blaster_*` still works. `help <name>` explains
one thing; bare `help` prints the console's own quick reference.

**`cvar_changes`** (alias `diff`) prints everything your setup changes from the shipped defaults, in two blocks:
what is saved to `config.cfg` and follows you to the next launch, and what is changed for this session only (a
console `set`, a `--cvar` pin, or a server-op/debug cvar). That second block is the one that explains a machine
behaving oddly in a way that evaporates on restart.

Descriptions come from three places, first writer wins: the shipped cfg tree's `set name value "description"`
third argument (~3000 Xonotic cvars, captured by `ConfigInterpreter.CvarDescriptionHook`), the packaged
`data/core.pk3dir/engine-cvar-help.txt` for the ~1400 engine cvars the cfgs assign bare (regenerate with
`python tools/extract-engine-cvar-help.py`, which needs the DarkPlaces checkout), and C# `Register(…, description)`.

**Tab completion** groups its results the way DP does — *N possible commands / variables / aliases*, each with
its help string, a cvar also showing value and default — and advances the line to the longest prefix common to
all of them. Past a dozen matches it switches to packed name-only columns. The first argument completes by
command: map names for `map`/`devmap`/`chmap`/`gotomap`…, files for anything with a `con_completion_<command>`
pattern (`exec` → `*.cfg`), and key names for `bind`/`unbind`. **Ctrl+Tab** appends a cvar's current value to its
name so you can edit it in place.

**Keys** (the ones Godot's `LineEdit` doesn't already give you; DP `Key_Console`):

| | |
|---|---|
| `Up`/`Down`, `Ctrl+P`/`Ctrl+N` | history; the half-typed line comes back at the end |
| `Ctrl+R` / `Ctrl+Shift+R` | search history backwards / forwards (repeat to keep walking; `Up` fetches) |
| `Ctrl+F` | list every history line matching what's typed |
| `Ctrl+,` / `Ctrl+.` | oldest / newest history line |
| `PgUp`/`PgDn`, `Ctrl+`them | scroll back a half / quarter page — `Ctrl+Home`/`Ctrl+End` for the ends |
| `Ctrl+U` / `Ctrl+Q` | discard the line / park it in history without running it |
| `Ctrl+L` | clear the screen |
| `Ctrl+-` / `Ctrl+=` / `Ctrl+0` | `con_textsize` down / up / back to default |
| `Ctrl+V` | paste, folding newlines into `; ` so a multi-line snippet runs as one line |

History persists to `~/XonData/console_history.txt`; `history [-c|<n>]` lists or clears it. `condump [file]`
writes the scrollback to the user directory (`condump_stripcolors 1` drops the `^` codes).

**Look.** The drop-down draws Xonotic's own `gfx/conback{,2,3}` art, composited per
`scr_conalpha × scr_conalpha{,2,3}factor`, tinted by `scr_conbrightness`, each layer scrolling at its
`scr_conscroll*_x/y` rate — DP `Con_DrawConsole`. `scr_conheight` is the drop-down's fraction of the screen and
`con_textsize` the text size in the `vid_conheight` virtual canvas, so it reads the same at any resolution. The
face is DejaVu Sans Mono (DP's `FONT_CONSOLE`) because the completion and `cvarlist` output are laid out in
character columns.

---

## Tricks & techniques (grow this)

- **Drive the console from the command line:** `+<command> [args]` (DP's `+command`) runs console commands at
  boot, last of everything. Pairs with `--screenshot` to photograph the console in a known state:
  `--screenshot shot.png +toggleconsole +clear +search max fps`.
- **Headless smoke test in an agent/CI:** use the one-liner above; assert `hard errors: 0`. This is the cheapest
  "did my change break runtime startup / asset loading" check without a GPU.
- **Frame budget:** `--quit-after <frames>` (frames, not seconds). ~200 frames is plenty to hit `_Ready` + a few
  `_Process` ticks. Bump it to exercise more of the per-frame sim.
- **Pick what to load:** `--map <name>` boots a 0-bot listen server on that map (stress BSP/collision/render);
  `--model <name>` boots the model viewer on a player IQM (stress the model builder). Watch the log for
  `[NetGame]`/`[ModelViewer]`/`[AssetSystem]` prints + warnings.
- **Config load signal:** the boot log line `[MenuState] config: <N> cvars from <M> cfg files (… aliases, <K> missing)`
  reports the `ConfigInterpreter` run (`ConfigLoader` execs the client+server cfg chain into the shared cvar store at
  menu boot). Healthy = `~6462 cvars, 25 files, 0 missing`. A non-zero `missing` count or a much smaller cvar total
  means the VFS didn't mount the data dir (check the `--data` path). The gameplay layer's ~461 live `GetFloat`
  reads (movement physics, regen, gametype limits, mutator/monster balance) depend on this — a low number = stale
  defaults. Unit-test the parser headlessly via `dotnet test` (`ConfigTests.cs`, incl. 4 real-data assertions).
- **Missing map textures:** `r_missingtextures` in the console lists every texture the loaded map references that
  will not render, worst first, with the face count each one wears. `r_missingtextures <map>` audits any map in the
  search path *without loading it* (useful before shipping a pack); `-v` also lists the ones that are fine. A map
  with anything missing announces itself at load with one `[MapLoader] '<map>': N textures missing (M faces
  affected)` warning; at `developer 1` a clean map says so too, so "audited, all present" is distinguishable from
  "the audit never ran". **This is strictly more than DarkPlaces reports** — DP prints `could not load texture` only
  for a texture with *no shader at all*, and is silent when a `.shader` resolves but one of its stage images does
  not (`R_SkinFrame_LoadExternal(…, complain: false)`), which is exactly what a pk3 shipped without its texture
  folder looks like. The audit walks stages, so it names the missing *file* under the shader that wanted it.
  **The skybox is checked too** — it is invisible to a surface listing (sky faces draw nothing; the box is drawn
  around the view), so a map whose every wall resolves can still render a blank void overhead. The report names
  the resolved skybox, the suffix convention it matched, and which of the six faces are absent. Name resolution
  and the suffix/path tables live in `SkyboxPaths` and are shared with `SkyboxLoader`, so the audit's verdict is
  a statement about what the loader will actually do rather than a parallel guess at it. Note the whole thing
  only runs on the client render path — a `--headless` host skips render geometry entirely (dedicated-slim), so
  add `--cvar sv_dedicated_slim 0` to exercise it in a headless run. Analysis + its unit tests:
  `MapTextureAudit` / `MapTextureAuditTests` (the real-data test scans every installed map).
- **Managed exceptions** surface as a `WARNING:`/`ERROR:` banner followed by a `at VortexArena.…` C# stack trace in
  the console-exe stdout — grep `at VortexArena\.` to find the failing method:line.
- **Visual capture (verified 2026-06):** an agent/CI can capture a real frame and *look at it*. `Main` accepts
  `--screenshot <path> [--screenshot-frames N]` (see `game/ScreenshotHook.cs`): it lets the scene settle N idle
  frames (default 90), waits for `RenderingServer.FramePostDraw`, writes the root viewport to a PNG, and quits.
  **Run WINDOWED — `--headless` uses the dummy renderer and the PNG comes out blank.** Then `Read` the PNG (the
  Read tool renders images, so the agent literally sees the frame).
  ```bash
  GODOT="/c/Program Files/Godot/Godot_v4.6.3-stable_mono_win64_console.exe"
  "$GODOT" --path "C:/Users/Bryan/Projects/Xonotic/VortexArena" \
           --resolution 1280x720 --screenshot "$PWD/screenshots/stormkeep.png"
  # success → stdout has: [Screenshot] wrote 1280x720 -> .../screenshots/stormkeep.png
  ```
  The window opens for ~1.5 s and self-quits. Use `--map <name>` or `--model <name>` to capture a different
  scene; bump `--screenshot-frames` if assets/shadows need longer to settle. Write captures into
  `screenshots/` (or `_scratch/` for general throwaway test files) — **not** the project root: both dirs carry a
  `.gdignore` so the Godot editor skips them and never spams the tree with `*.import` sidecars, and both are
  git-ignored. A root-level capture (`_*.png`) is git-ignored too but Godot will still generate a stray
  `_*.png.import` next to it, so prefer the folders.
- **Frame comparisons against another renderer (2026-10):** five console commands for holding the native
  picture beside DarkPlaces' (`game/client/RenderDevCommands.cs`); pair them with `--observe` (which keeps the
  client an observer) and `+defer <seconds> "<command>"` on the command line:
  `r_observe x y z [yaw pitch]` moves the pinned camera at run time, `r_shot <absolute path.png>` saves the next
  drawn frame, `r_hud 0` hides every 2D layer of the match (the HUD's vignette darkens the 3D picture, so a
  colour measurement needs it off), `r_effect <effectinfo name> x y z` spawns an effect at a point,
  `r_frametimes <seconds> <path>` writes frame-time statistics, and `r_dumpmaterials` lists the kinds of
  material in view. The DarkPlaces side of the same view: start a local game as an observer and set the
  server's edict, `prvm_edictset server 1 origin "x y z-20"` (an observer's eye is 20 above its origin),
  `angles "pitch yaw 0"` and `fixangle 1`. `_scratch/render/tools/native.py` did all of this for the
  October 2026 colour, light and water work (planning/specs/legacy-compat.md section 16).
  **Two traps:** DarkPlaces saves archived cvars when it quits, so a variant run (`r_shadow_gloss 0`) changes
  every later run unless the user directory's `config.cfg` is put back first; and the native game's map packs
  are this project's own compile, whose lightmaps are brighter than the Xonotic release's - copy the pack
  from `data/maps/` into the DarkPlaces user directory to compare renderers rather than map builds.
- **`r_darkplaces_colour`** (default 1): the native game's colour arithmetic is DarkPlaces' since October
  2026; 0 is the earlier look (linear-light combine), kept for one release. Read once at start.
- **Observer camera (verified 2026-07):** `--observe "<x y z> [yaw pitch]"` pins the rendered camera at a fixed
  Quake-space point (map-entity-lump coordinates) and keeps the local client an **observer** — no auto-join, so no
  body/viewmodel intrudes and nothing perturbs the world. Add `--look-at "<x y z>"` to aim at a target point
  instead of giving angles (the usual way to frame an entity). Pair with `--map` + `--screenshot` to capture any
  spot on a map; add `--bots N` to observe live combat. Values may be space- or comma-separated; Quake pitch is
  positive-down. Find entity coordinates in the BSP entity lump (lump 0 — plain text, e.g.
  `python -c "..."` over `maps/<map>.bsp`, or the `viewpos` console print).
  ```bash
  "$GODOT" --path . --map stormkeep --observe "456 1288 220" --look-at "576 1408 180" \
           --resolution 1280x720 --screenshot "$PWD/screenshots/devastator-pad.png"
  ```
  (Implementation: `game/net/ObserverCamera.cs`, parsed in `Main.cs`; the camera override + auto-join/CaptureGate
  gates live in `game/net/NetGame.cs` — grep `ObserverCamera.Active`.)
  To frame an item in a specific SERVER STATE, `--cvar g_debug_items_start_unavailable "<classname substring>|all"`
  marks matching permanent items as already picked up at spawn (the awaiting-respawn ghost).
  **Respawn time:** only `weapon_*` items take their respawn delay from a cvar in this port
  (`g_pickup_respawntime_weapon`, `_superweapon`); every other item hardcodes it in its def ctor
  (e.g. mega armor = 30 s, `ArmorItem.cs`). So pin a weapon to hold the ghost for a long capture, and
  shoot non-weapon items inside their fixed window (mega armor: within ~30 s of map start):
  ```bash
  # weapon ghost — respawn pinned, holds for the whole capture
  "$GODOT" --path . --map stormkeep --observe "-1050 -300 160" --look-at "-910 -160 100" \
           --cvar g_debug_items_start_unavailable weapon_devastator --cvar g_pickup_respawntime_weapon 600 \
           --resolution 1280x720 --screenshot "$PWD/screenshots/weapon-ghost.png"
  # non-weapon ghost — no cvar to pin; the default --screenshot-frames settle is well inside mega armor's 30 s
  "$GODOT" --path . --map stormkeep --observe "-1050 -300 160" --look-at "-910 -160 100" \
           --cvar g_debug_items_start_unavailable armor_mega \
           --resolution 1280x720 --screenshot "$PWD/screenshots/armor-ghost.png"
  ```
  (First proof of this caught stormkeep's **walls rendering as missing-texture magenta** — unsupported DDS
  textures — while the headless smoke test still reported `0 errors`; now fixed by `DdsDecoder` (S3TC/BC1-3 +
  uncompressed). The last couple of `_norm`/`_gloss` maps were pk3 **symlink** stubs from build-time dedup,
  now followed by the VFS (`Pk3Mount`). Visual capture sees what the log can't.) Godot's Movie Maker
  `--write-movie <file>` still works for rendering animation *sequences* to frames (also needs a non-headless context).
- **Perf benches (T33):** three measurement-first benches live in `tests/VortexArena.Tests/Perf/`
  (`NetSnapshotPerfBench` — snapshot delta encode/decode; `TracePerfBench` — TraceService sweeps + map-load
  time on real atelier collision; `ServerTickPerfBench` — a booted `GameWorld`'s ms/tick + B/tick with 0 and
  4 players), plus the older `BotPerfBench` (bot nav). Run them with
  `dotnet test tests/VortexArena.Tests --filter PerfBench -l "console;verbosity=detailed"` — each prints a
  ms + B/op table; measured baselines are recorded as comments atop each file (update them when numbers move
  materially). They skip without assets; point `VA_DATA_DIR` at a content dir to override the default path.
- **Live-process GC profiling:** the headless benches can't reach client-side per-frame paths
  (`EffectSystem._Process`, HUD rebuilds). Attach `dotnet-counters` to the running game instead:
  `dotnet tool install -g dotnet-counters`, launch the game windowed, then
  `dotnet-counters monitor --process-id <godot PID> --counters System.Runtime` and watch
  *Allocation Rate* / *% Time in GC* / gen0 counts while playing. **Do not** flip GC modes
  (`ServerGarbageCollection` etc.) in `VortexArena.csproj` without counter evidence — client frame-pauses
  trade against dedicated throughput.
- **Hitch forensics (FrameProfiler, reworked 2026-06-14):** `cl_frameprofiler 1` = overlay graph + hitch log +
  **session recording**; `2` = also the periodic snapshot on the console. Every frame is recorded into a
  240-frame forensic ring (per-scope ms + **self-time** + alloc, GC counts + **pause ms**, draw calls,
  **pipeline-compile deltas**).
  - **Classified hitches (5).** Each hitch is tagged with what dominated it — `GC-PAUSE`, `PIPELINE-COMPILE`,
    `ASSET-BUILD`, `CPU-LOGIC`, `GPU-BOUND`, `VSYNC/PRESENT`, `EXTERNAL` — followed by a one-line reason, the
    frames-dropped count, the engine split, and human-readable byte sizes. Steady-state repeats of the same
    class **collapse** into one `[hitch CLASS ×N] min–max over Δs` line instead of spamming.
  - **Call tree (16, file only).** The forensic block in `session-*.log` (NOT the console — kept clean) prints a
    box-drawing call tree with right-aligned columns: inclusive `ms`, `%fr` (share of frame), `×n` (open count),
    `max` (longest single open when n>1), `alloc`, and `typ` (rolling-baseline multiplier when abnormal, §9).
    Self-time is implicit (a node's ms minus its children); an `(other)` row carries any level's significant
    unattributed remainder, so a fat `proc:other` self-attributes.
  - **Sampling watchdog (17, `cl_frameprofiler_watchdog` default 1).** A background thread samples the main
    thread's innermost open scope during an over-budget frame, so a stall inside un-scoped code is attributed
    (`watchdog: 38/41 samples in 'sim.move'`). Near-zero main-thread cost; reports `(unscoped)` when stuck
    outside any scope (⇒ a candidate for a new `Prof.Sample`).
  - **The `rcpu`/`gpu` columns are opt-in (`cl_frameprofiler_rendertime`, default 0, added 2026-08-03).**
    Reading them syncs the main thread against the render thread every frame under the threaded renderer, so
    ordinary play and dev sessions no longer pay for them; `tools/perf-run.ps1`/`.sh` pin the cvar to 1 so real
    captures keep the split. With it off, draw-side hitches classify `MIXED — render/present split unmeasured`
    rather than being misattributed to the compositor. Full rationale: **docs/PERF-DEBUGGING.md**.
  - **Overlay (1–4).** Stacked category bars (proc/rcpu/rest, GPU marker, red cap on a pipe/GC frame), a header
    with fps + 1%-low + session hitch count, a pinned last-hitch verdict, and **`F11`** to toggle an expanded
    panel showing the top live scopes vs their baselines.
  - **Recording (14).** Whenever the profiler is active it writes a per-launch `~/XonData/logs/session-<stamp>.log`
    (classified hitches + periodic `p50/p95/p99/p99.9` snapshots + an end-of-session summary with 1%/0.1% lows,
    hitch breakdown, top worst frames, GC + alloc totals) and a parallel `.csv` (the per-frame numeric timeline).
    A **background writer thread** does all formatting + I/O + periodic flush; the game thread only enqueues, so
    recording never causes a hitch. Logs are kept per session (no pruning); under disk backpressure the CSV rows
    drop first (counted in the summary), never the game's frame time.
  - **Events** are one-shot forensic markers any layer raises via `Prof.Event("...")` — streamer builds, GPU
    warm-pass completion, sim backlog drops, input-queue trims, particle capacity changes.
  `set cl_frameprofiler_dump 1` (console, after a stutter) still writes the whole ring to
  `~/XonData/frameprofile_ring.csv` and re-arms. Add new `Prof.Sample`/`Prof.Event` call sites freely — they're
  free when the profiler is off, cheap (per-thread, no shared lock) when on, thread-safe everywhere.
- **Dedicated/headless server:** v1 is the headless listen server (`--headless --host`, see the section
  above + `tools/run-dedicated.sh`); the `linux-dedicated` export preset uses Godot's "export as dedicated
  server" mode (`OS.HasFeature("dedicated_server")` is the feature-tag branch point). The
  `VortexArena.Server` lib is Godot-free so a plain console host remains possible later.
- **Smoothest-play settings (PERFORMANCE_REPORT §12.7):** `vid_fullscreen 2` (exclusive — compositor out of
  the present path), `vid_vsync 2` (mailbox — no FIFO cascade on a missed present), `sys_priority_boost 1`
  (default — AboveNormal process priority). Hitch lines tagged `EXTERNAL?` are the machine (compositor/
  driver/background load), not the game — check what else is running before profiling the repo.

## Neural bots

Bots can be driven by a learned locomotion policy instead of the waypoint steer. Off by default; it stays
off until a policy beats the classic steer on maps it did not train on.

```bash
./vx run -- --host stormkeep --bots 4 --cvar bot_neural 1 --cvar bot_neural_weights runs/latest/policy.vxpw
```

| cvar | default | what it does |
|---|---|---|
| `bot_neural` | `0` | drive bot movement with the learned policy |
| `bot_neural_weights` | `data/neural/policy.vxpw` | path to the weight file |
| `bot_neural_bake` | `1` | bake a navigation field at map load when no cached one is present |
| `bot_neural_tracefan` | `1` | spend the per-think box sweeps that see doors, lifts and players |

Every failure mode of this subsystem is a **silent fallback to the classic steer**: no weight file, a field
baked against different geometry, a bake still running, a weight file whose observation size does not match
the build. `bot_neural_status` in the console says which:

```
] bot_neural_status
ready: policy 'run7-s5' (45975 params); field 11464 cols / 30985 spans (baked 412 ms); 37 features; map stormkeep
```

The navigation field bake runs off the sim thread (377 ms on stormkeep across six workers), and bots use the
classic steer until it lands, so a map change never stalls on it.

Training lives in its own repository, [VortexFPS/NeuralBotLab](https://github.com/VortexFPS/NeuralBotLab).
The environment host it drives is still here — [`tools/neural/README.md`](../tools/neural/README.md) covers
building it and the layout contract across the two repositories. The design is
[`planning/neural-bots-2026-08-07.md`](../planning/neural-bots-2026-08-07.md).

---

## Client mods (the WebAssembly sandbox)

Off by default (`cl_allow_mods 0`). Design, protocol and what has been seen running:
`planning/specs/modding.md`; the author's side: `modding-sdk/README.md`.

```bash
# a module of your own, no server involved: put it in <user dir>/mods/ first
"$GODOT" --path . --host stormkeep --port 26711 --cvar cl_allow_mods 1 --cvar cl_autopause 0 \
         "+defer 40 mod_load hello-hud" "+defer 45 mod_status"

# a host that offers a mod (headless), and a client that joins it
"$GODOT" --headless --path . --host stormkeep --port 26712 \
         --cvar sv_mod_module "$PWD/modding-sdk/csharp/templates/hello-hud/bin/Release/net10.0/wasi-wasm/publish/hello-hud.wasm" \
         --cvar sv_mod_id hello-hud --cvar sv_mod_title "Hello HUD"
"$GODOT" --path . --connect 127.0.0.1:26712 --cvar cl_allow_mods 1 --cvar cl_autopause 0
```

- The client is asked before anything is downloaded: F1-F4 on the prompt, or `mod_allow [once|server|everywhere]`
  / `mod_deny [once|mod|server]` in the console. `mod_consent_list` and `mod_consent_forget` manage what is
  remembered (`<user dir>/mod-consent.json`).
- Downloads land in `<user dir>/modcache/` (named by SHA-256); compiled modules in `<user dir>/modcompiled/`.
  Deleting either only costs a download or a recompile.
- The host logs each client's answer as `[mods] mod: peer N ...`.
- **Scripting a run (agents):** a `+command` argument that itself contains a `+` or `-` button must be one
  quoted argument - `"+defer 44 +forward"`, `"+defer 46 -forward"`. `screenshot name.png` writes into the
  user directory. A pure `--connect` client stays on the loading screen until it joins the match; `cmd join`
  joins without a key press, and `cmd impulse 1` selects a weapon (a bare `impulse 1` did nothing on a pure
  client, and `weapon_group_1` typed into the console did nothing on a listen host - it is a key-bind
  command). Give every process its own `VORTEX_USERDIR` and `--port`.

## Joining a stock Xonotic server (legacy compatibility mode)

The client can join an unmodified Xonotic (DarkPlaces) server by speaking its protocol and running the
client program the server supplies. It needs a Xonotic `data` directory to read that game's assets and
default configuration from:

```bash
"$GODOT" --path . --legacy-data <Xonotic data dir> --legacy-connect <host[:port]>
```

or in the console: `legacy_xonotic_data "<dir>"`, then `legacy_connect <host[:port]>`. `legacy_status 1`
prints a one-line status every second.

**State (2026-10-07): it runs; nobody has looked at it.** A windowless (`--headless`) client joins a live
server, plays, and disconnects with no faults, but no frame has been seen and no sound heard. The settings,
what is isolated from your own configuration, and the 11-point checklist for a first windowed run are in
`planning/specs/legacy-compat.md` §12.

A legacy session computes its picture the way DarkPlaces does (stored texel values, one stage per Quake 3
shader, display values in the 3D buffer) while the native game keeps its own look:
`planning/specs/legacy-compat.md` §15, which also says how the two engines are compared frame for frame
(`_scratch/colour/tools/`).

To test without a public server, run the reference dedicated server in WSL (no window). UDP from Windows to
`127.0.0.1` inside WSL2 is not forwarded, so bind it to the WSL address (`wsl hostname -I`) and keep it off
the public master list with `sv_public 0`; `_scratch/legacy-live-join.txt` records a working command line.

A server whose map (or server packages) the Xonotic data lacks has the client download them, as DarkPlaces does
(`curl --pak` commands; spec §17): they go to `<user directory>/legacy/dlcache/`, the loading screen shows the
progress, and a join whose map cannot be had ends at the menu with the reason. Limits are the player's
`legacy_curl_*` cvars. What a session did is in `<user directory>/logs/legacy-<stamp>.log`, also when the game was
started without a console. A local test set-up (a stock dedicated server bound to 127.0.0.1 with a renamed map, a
server package and an HTTP listener) is scripted under `_scratch/join/` (`mkcontent.py`, `sv.ps1`, `http.ps1`,
`run.ps1`, `dpc.ps1`); a stock server's default `sv_curl_defaulturl` points at xonotic.org, so set it yourself.

### Playing a DarkPlaces recording (`.dem`), with time controls (T81)

```bash
"$GODOT" --path . --legacy-data <Xonotic data dir> --legacy-demo <file.dem>
```

A recording chosen in Xonotic's own menu (or named with `--legacy-demo`) gets the native replay's time controls
in the console, over a timeline of its own: `demo_pause`, `demo_seek <seconds|m:ss|+rel|-rel|pct%>`,
`demo_speed <0.25..4>` (0 pauses; `host_timescale` multiplies in), `demo_slower` / `demo_faster`,
`demo_step [ticks]`, `demo_time`, `demo_at <time> <command…>` / `demo_at_clear`, and `demo_restart`. A seek
forward reads ahead silently; a seek back starts the playback again and reads forward to the target (no smooth
rewind: a negative speed is refused). Either way the last second before the target is played with the client
program drawing unseen, so the first frame after a seek is the picture linear play shows there. `demo_step` moves
one recorded frame at a time. A menu-started recording holds on its last frame; a `--legacy-demo` run still ends
when the recording does. With `VORTEX_LEGACY_TIMEDEMO` set (a timedemo) there are no time controls. A recording
cannot run these commands itself (stuffed text or its client program, however spelled), and the cvars it sets are
taken back when a seek restarts it.

`camera_director freefly` (or `follow`; `camera_director none` gives the view back) replaces the recorded player's
view with a camera director's: no HUD, no viewmodel, the listener at the camera. A name that is not registered
in legacy playback (`camera_director list`) leaves the recording's own view untouched. `camera_follow [next|prev|<n>]`
picks who `follow` watches. Spec: `planning/specs/demo-replay-and-spectator.md` §19.

## Sound: DarkPlaces' mixer

Every sound of the native game and of legacy compatibility mode is a channel of a port of DarkPlaces'
software mixer (`src/VortexArena.Engine/Audio`: `DpSoundSystem`, Godot-free and unit-tested;
`game/audio/DpAudio.cs` plays what it paints as one stream on the Master bus). The engine's own
spatialisation is not involved, so volume, panning, resampling, loops, the limiter, the under-water filter
and channel stealing are DarkPlaces': `planning/specs/legacy-compat.md` section 18 has the table of rules,
what differed before, and the measurements.

- **The mixer runs on the engine's audio thread**, called for each 512-frame block the audio server mixes
  (`game/audio/DpMixerStream.cs`), as DarkPlaces' is called by the sound device: nothing is queued between
  the two, and a sound started now is in the next block. If an engine does not call a C# stream (checked at
  start: no call within two seconds, said once in the log) the previous arrangement takes over, a generator
  stream fed from a thread of our own with about 32 ms queued. `VORTEX_AUDIO_QUEUE=1` asks for that
  arrangement (a number of 256 or more sets its queue depth in frames, `fallback` simulates the engine that
  never calls). `VORTEX_AUDIO_TRACE=1` says which is in use (`path direct` or `path queue`).

- **`snd_darkplaces 0`** (native game; read when the audio settings are applied) returns to the previous
  engine-node path for one release. Legacy mode's previous path is the environment variable
  `VORTEX_AUDIO_ENGINE_NODES=1` (a comparison arm, not a setting).
- The cvars are DarkPlaces': `mastervolume`, `volume`, `bgmvolume`, `snd_staticvolume`, `snd_channelNvolume`,
  `snd_soundradius`, `snd_attenuation_exponent`, `snd_attenuation_decibel`, `snd_spatialization_occlusion`,
  `snd_softclip`, `snd_maxchannelvolume`, `snd_identicalsoundrandomization_time` / `_tics`, `snd_swapstereo`,
  `snd_mutewhenidle` (1 = silent while the window is not the active one, as in DarkPlaces).
- The audio server runs at 48 kHz (`project.godot`, `audio/driver/mix_rate`), DarkPlaces' `snd_speed`.
- **Capturing without speakers.** `VORTEX_AUDIO_CAPTURE=<file.wav>` records the Master bus (any path);
  `VORTEX_AUDIO_MIXDUMP=<file.f32>` writes the mixer's own output (raw float32 stereo, 48 kHz);
  `VORTEX_AUDIO_OFFLINE=750` mixes that many frames per server tick into the dump instead of playing, which
  with `VORTEX_LEGACY_TIMEDEMO=1` is sample-aligned with DarkPlaces' own `cl_capturevideo` capture at 64
  pictures a second; `VORTEX_AUDIO_TRACE=1` logs once a second the listener, the channel counts, whether
  the view is under water, sounds started on the mixer and sounds whose sample it did not find (`missed`:
  those play on an engine node), and the output path's figures: `gapmax` / `late25` / `late50` (the longest
  wait between two calls of the audio thread, and how many exceeded 25 and 50 ms), `latency n mean max`
  (milliseconds from a sound's start to the block that carries it reaching the audio server), the queue's
  `underruns` and `target`, the mixer's cost, and the collections the runtime ran with their total pause;
  `VORTEX_AUDIO_NOIDLEMUTE=1` keeps an unfocused (or windowless) run audible; `VORTEX_SND_SCENE=<script>`
  plays a scripted scene through the native game's own sound entry points (`ClientWorld.DpSound.cs`; the
  listener stands at `VORTEX_SND_SCENE_EAR="x y z"`, and besides sounds a script can place a vehicle's
  client-side voice and sound the pilot's alarms); `VORTEX_AUDIO_LATENCY_TEST=1` starts a click on the mixer
  (right side) and on a plain engine player (left side) in the same instant once a second, so a capture
  shows what the mixer's path adds; `VORTEX_AUDIO_SILENT=1` mixes and measures as usual but hands the
  engine silence and mutes the Master bus, for timing a real output device without making a sound.
  Run both with `--headless --audio-driver Dummy` (a native listen host also needs `--cvar sv_dedicated_slim 0`
  to load its client side). DarkPlaces: `-simsound` (the mixer runs, no device) with `cl_capturevideo 1`.
  The scripts of the comparison are under `_scratch/audio/tools/` (`mkassets.py`, `mkall.py`, `mkscene.py`,
  `run.py`, `compare.py`, `realcmp.py`, `dropouts.py`, `perfsum.py`), and those of the second round (vehicles,
  under water, output latency) under `_scratch/audio2/tools/` (`run2.py`, `dprec.py`, `mkuw.py`, `mkveh.py`,
  `veh.py`, `mkstress.py`, `latclicks.py`).
