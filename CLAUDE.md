# Vortex Arena — agent notes

**Vortex Arena** is a fork of Xonotic, ported from QuakeC/DarkPlaces to Godot 4 (.NET) and C#.
Game host under `game/`, Godot-free engine/gameplay libraries under `src/`, tests under `tests/`,
user/developer guides under `docs/`, design docs + postmortems + trackers under `planning/`.

## Build & test

`./vx` is the front door (`vx.cmd` on Windows). It is a thin dispatcher over the scripts below, which all
stay independently runnable — **put real logic in the script, never in `vx`**.

```bash
./vx doctor                  # what is installed, what is missing, what to do about it (changes nothing)
./vx setup                   # bring a fresh clone to runnable: engine, maps, export templates
./vx update                  # pull (ff-only), then name the follow-up: maps? engine? build?
./vx build                   # the Godot host
./vx run                     # launch it: the RELEASE dist/ export by default, `debug` for the editor project
./vx test                    # the suite
./vx ci                      # the authoritative local gate
./vx build-engine            # compile Godot itself from source (rare; hours). `vx setup`/`vx engine`
                             # download prebuilt binaries, and that is the normal path — this is for a
                             # patch change, an engine-upgrade rehearsal, or an architecture upstream
                             # publishes nothing for. See docs/RUNNING.md.
```

The underlying commands still work and are still the reference:

```bash
dotnet build VortexArena.csproj -c Release   # (`vx build`; `-c Debug` = what `vx run debug` loads)
dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj    # full suite (map-dependent cases lower their thresholds without maps)
ci/ci.sh                                                          # the authoritative local gate
```

Godot and Python are resolved, never hardcoded — `tools/lib/find-godot.sh` / `find-python.sh` (and their C#
twins in `tools/vx/Env.cs`, which must stay in step). `$GODOT` / `$PYTHON` override. A repo-local engine in
`.godot-bin/` is probed before PATH.

Toolchain paths, launch flags (`--host <map> --bots N`, `--cvar`, `--quit-after-seconds`), headless
smoke: **docs/RUNNING.md**.

## Where to look first

- **Documentation index & roadmap** → **docs/README.md**, **ROADMAP.md** (generated from `docs/roadmap.yaml`
  via `python tools/render-roadmap.py`; `--check` verifies sync), **CONTRIBUTING.md**.
- **Dedicated server hosting** → **docs/DEDICATED-SERVER.md** (`--dedicated`, `server.cfg`, stdin console, `rcon`, bans).
- **Performance / hitching** → **docs/PERF-DEBUGGING.md** (profiler, hitch classes, `tools/perf-run.ps1`,
  `tools/perf-report.py`). Measure before theorizing; capture on the release export, not Debug.
  - **Quiet hitch logs (agent-first):** Hitch detection records quietly with **no console spam** by default
    (`prof_hitch_console 0`, `prof_hitch_log 1`, `prof_hitch_detect 1`) to
    `~/XonData/logs/hitches-latest.jsonl` (per-hitch JSONL records with frame ms, class, reason, top scopes,
    map/mode/players), `~/XonData/logs/hitches-latest-summary.json` (one-read session rollup), and
    per-session `~/XonData/logs/hitches-session-*.jsonl` (override dir via `VORTEX_USERDIR`).
- **Movement / netcode** → **docs/TROUBLESHOOTING.md** + **docs/NET-DEBUGGING.md** (`net_input_trace`,
  plus synthetic latency/loss testing via `net_fakelag`, `net_fakelag_jitter`, `net_fakeloss*`,
  `net_fakeduplicate`, and **Settings → Developer**).
- **Screenshots & screenshot comments** → In-game screenshots (`F12` / `screenshot`) land in
  `~/XonData/screenshots/` (or `$VORTEX_USERDIR/screenshots/`). When the user mentions **screenshot comments**
  (`screenshotcomments 1` or **Settings → Developer → Screenshot comments prompt**), check the paired
  `<screenshot_basename>.txt` files beside each image in `~/XonData/screenshots/` (each contains capture
  timestamp, map/gametype, coordinates/angles, and the user's note). See **docs/RUNNING.md**.
- **Cvars** → **docs/reference/CVARS.md** (regen: `python tools/find-cvars.py`). Prefix = authority, not reader.
  Cvar/command **help strings** back `search`/`apropos` and Tab completion; the engine half is generated
  (`python tools/extract-engine-cvar-help.py` → `data/core.pk3dir/engine-cvar-help.txt`, needs `../Base`).
- **The developer console** (keys, completion, `search`, styling cvars) → **docs/CONSOLE.md**.
  `+<command>` on the command line runs console commands at boot.
- **A second CPU architecture** (ppc64le / IBM POWER) → **planning/ppc64le-port-2026-08-19.md** & **docs/RUNNING.md**.
  Two spellings for one target, and both are load-bearing: the engine build, the template filename and a
  preset's `binary_format/architecture` say `ppc64`; uname, .NET's RID, the zip names and the launcher
  manifest say `ppc64le`. `Env.HostArch` returns the second, `Env.GodotArch` converts to the first.
- **Joining stock Xonotic servers** (legacy compatibility mode: the DarkPlaces protocol plus a QuakeC VM
  that runs the server's own `csprogs.dat`) → **docs/LEGACY-MODE.md** & **planning/specs/legacy-compat.md**. Code:
  `src/VortexArena.QuakeC` (the VM and builtins), `src/VortexArena.Legacy` (protocol, hosting). It is a
  second client stack beside `game/net/`, not a mode inside it. Progress is measured by
  `CsqcRealDataProbeTests`, which prints every engine builtin the real client program calls that nothing
  implements; it needs the `../Base` checkout. To run it: `--legacy-data <Xonotic data dir> --legacy-connect
  <host>` (spec §12, which also holds the checklist of what nobody has yet looked at in a window).
- **Procedural skies and weather** → **docs/ATMOSPHERE.md**. Data: `src/VortexArena.Common/Atmosphere/`; drawing and the
  editor panel: `game/atmosphere/`. Changing a sky preset or the generator means making its shipped pictures again.
- **Map cameras, previews and minimaps** → **docs/MAP-MEDIA-PIPELINE.md** (`tools/capture-map-media.py`; `map_camera_save`). Code:
  `src/VortexArena.Engine/MapCameras/`, `game/MapMediaCapturer.cs`, `game/net/NetGame.LobbyCam.cs`.
- **Client mods in the WebAssembly sandbox** → **docs/MODDING.md**, **planning/specs/modding.md**, and `modding-sdk/ABI.md`.
  Code: `src/VortexArena.Modding` (host; Wasmtime), `game/modding/` (Godot side), `modding-sdk/` (what a
  mod author uses — guest code, excluded from the host build). `IModHost` is the complete list of what a
  mod can reach: adding a member widens what a stranger's code can do, so treat it like a new network
  message. Off by default (`cl_allow_mods 0`).
- Past investigations → `planning/*.md` postmortems (verified, dated).

## Game clients on shared machines

Parity recordings, probes and other runs that start real game clients (Godot clients or servers,
`darkplaces-sdl`, usually under Xvfb) take 2.5 to 4 GB of memory **each**. Several agent sessions often
share one machine, so run only one such job at a time.

- **Check first:** `pgrep -fl 'Godot_v|darkplaces'` lists the game processes running now. If another
  session's job is going, wait for it to end rather than starting yours beside it, for example
  `while pgrep -f 'Godot_v|darkplaces' >/dev/null; do sleep 30; done`. Never stop another session's run.
- **Within your own job,** start at most the clients the scenario needs (a server and two clients), and
  stop every process you started, Xvfb included, when the job ends or fails.
- Builds, unit tests and headless scripts that start no game client may run alongside.
- **Interactive Windows launches from agent sessions:** never launch `VortexArena.exe` with fire-and-forget
  `Start-Process` or a bare GUI `.exe` invocation inside a normal (non-daemon) shell call — when that shell
  exits, Windows's Job Object (`KILL_ON_JOB_CLOSE`) silently kills the game seconds later with no crash log.
  Use a persistent daemon command (`IsDaemon: true` running `.\vx.cmd run --no-build-check` or
  `Start-Process -Wait`), or launch detached outside the shell's job/timeout limit on harnesses without daemon
  mode. Always verify in a separate follow-up `Get-Process VortexArena` check that the PID is still alive,
  `Responding: True`, and showing a window before reporting it as launched.

Why: on 2026-11-19 several sessions ran parity probes at once on a 15 GB Linux host. The kernel killed
game clients for memory 14 times, and each kill took down the Tasual host and every agent session on it.

## House rules

- **Never** push a commit, open a merge request, or post a comment/issue on the Xonotic GitLab
  (`gitlab.com/xonotic`, including forks of it) without showing the exact text and target first and
  getting an explicit yes for that specific action. Building the branch, the patch file and the draft
  MR text locally is expected; only the outbound step is gated, and approval to push is not approval
  to open the MR. Upstream conventions live in `../Base/CONTRIBUTING.md` (branch `myname/mychange`,
  GPLv3-or-later, Allman braces, no compiler warnings).
- Any new per-frame system ships with a `Prof.Sample` scope (registered in
  `FrameProfiler.TopLevelNodeScopes`) in the same change.
- Redirected-stdout debug logs go to `_scratch/` (gitignored), not the repo root.
- Perf-relevant changes: run `./vx perf-smoke` before merging (dispatches to the `.ps1` on Windows, the
  `.sh` elsewhere). `--live` adds a release capture. Off Windows it will NOT diff against
  `tools/perf-baselines/` — those are the RTX 3080 dev box, and a cross-machine diff compares two computers
  rather than two builds; capture both arms locally instead. See **docs/PERF-DEBUGGING.md → "macOS / Linux"**
  for the two things that will mislead you there (warm the shader cache; the tail needs two pairs, the mean
  needs one).
