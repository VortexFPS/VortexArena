# Performance Debugging Playbook

How to diagnose frame hitches, FPS drops, and motion smoothness regressions in Vortex Arena using the built-in `FrameProfiler`, capture scripts, and A/B benchmark tools.

For movement or networking symptoms, see **[NET-DEBUGGING.md](NET-DEBUGGING.md)** and **[TROUBLESHOOTING.md](TROUBLESHOOTING.md)**.

---

For paired runs on maps saved by the editor, see [Profile the Windows release](PROCEDURAL-DECORATION.md#profile-the-windows-release). Use explicit `.vmap` paths and the `Original` or `Themed` value of `-MapArm`. An ordinary map name can resolve to the original compiled BSP.

## Quickstart

Always capture performance measurements on a **release export** (`./vx export` + `tools/perf-run.*`), never on a Debug editor run—debug builds have different JIT/assertion overhead and are watermarked `DEBUG-BUILD`.

### Windows (`tools/perf-run.ps1`)

```powershell
tools\perf-run.ps1 -Label repro                            # 35s catharsis + 6 bots, auto-report
tools\perf-run.ps1 -Label repro -Map stormkeep -Secs 90
tools\perf-run.ps1 -Label se  -Preset space-elevator -Secs 40   # heavy CTF map: 10 bots, warpzone portals on
tools\perf-run.ps1 -Label sol -Preset solarium       -Secs 40   # heavy water map: 10 bots, water reflections on
tools\perf-run.ps1 -Label floor -Scenario idle             # stationary spawn camera (floor readings)
python tools\perf-report.py                                # re-print summary for the latest session
```

### Linux & macOS (`tools/perf-run.sh`)

```bash
./vx setup --profile dev
./vx engine                          # the pinned export templates
./vx export --preset linux-client    # or macos-client
PERF_MAP=stormkeep PERF_BOTS=2 tools/perf-run.sh baseline 35
PERF_PRESET=space-elevator tools/perf-run.sh se 40
PERF_PRESET=solarium       tools/perf-run.sh sol 40
./vx perf-smoke --heavy              # headless bench + 40s 10-bot captures on space-elevator & solarium
```

Environment variables (`PERF_PRESET`, `PERF_MAP`, `PERF_GAMETYPE`, `PERF_BOTS`, `PERF_RES`, `PERF_SCENARIO=idle`, `PERF_USERDIR`, `PERF_DEBUG=1`) mirror the PowerShell flags. On display-less Linux hosts (`DISPLAY` unset), `perf-run.sh` wraps the launch in `xvfb-run` automatically when available.

### Heavy-map benchmark presets

Both `perf-run.*`, `perf-smoke.* --heavy` (`-Heavy`), and `ab-run.ps1 -Preset` recognize four named presets so heavy real-world maps are exercised with their real rendering features enabled:

| Preset | Map / Gametype | Bots | Enabled feature cvars | What it stresses |
|---|---|---:|---|---|
| `catharsis` | `catharsis` / `dm` | 6 | *(default pin)* | Standard arena baseline |
| `stormkeep` | `stormkeep` / `dm` | 6 | *(default pin)* | Large multi-room PVS / lightmap arena |
| `space-elevator` | `space-elevator` / `ctf` | 10 | `cl_portal_render 1`, `cl_warpzone_fade 1` | 4 warpzone portals, 22 jump pads, CTF flags/HUD, additive world surfaces |
| `solarium` | `solarium` / `dm` | 10 | `r_water 1` | Multi-height reflective/rippled water pools, breakable barrel debris, 30-frame Strength powerup, dense prop instancing |

### A/B comparisons

Use `tools/ab-run.ps1` (Windows) to interleave baseline and candidate runs so thermal or background noise hits both arms equally:

```powershell
tools\ab-run.ps1 -ARoot ..\VortexArena-baseline -Cells 3 -Map catharsis
```

For quick single-cvar A/B checks:

```powershell
tools\perf-run.ps1 -Label baseline
tools\perf-run.ps1 -Label nopvs -Cvar "r_pvs_cull 0" -Baseline _scratch\perf_baseline.json
```

### Live in-game profiling & Settings → Developer

All frame-profiler, hitch-detection, and quiet-logging controls are available in **Settings → Developer** (searchable from the Settings screen) as well as via console variables:

Run `set cl_frameprofiler 1` in the console (`2` also records streaming asset build events):

- Top-left overlay shows frame breakdown bars, FPS, 1%-low, session hitch count, and last hitch verdict.
- Press **`Ctrl+F11`** (or toggle `cl_frameprofiler_expanded 1`) to expand the live per-scope timing tree.
- Set `cl_frameprofiler_alert 1` to flash `HITCH <ms> <class>` on screen when one triggers.
- Session logs write asynchronously to `~/XonData/logs/session-<stamp>-p<pid>.{log,csv}` (isolated to `_scratch/perf-userdir` during scripted `perf-run` captures so daily configs stay untouched).

### Quiet hitch logging (agent-discoverable, zero console spam)

Hitch detection and structured file logging stay **ON** by default (`prof_hitch_detect 1`, `prof_hitch_log 1`) while console spam stays **OFF** by default (`prof_hitch_console 0`):

- **`~/XonData/logs/hitches-latest.jsonl`** (or `$VORTEX_USERDIR/logs/hitches-latest.jsonl`): stable path for the current/most recent run; one JSON object per hitch containing `ts_utc`, `session_s`, `frame`, `ms`, `median_ms`, `multiplier`, `dropped_frames`, `hitch_class`, `recovery`, `reason`, `proc_ms`, `rcpu_ms`, `gpu_ms`, `rest_ms`, `late_ms`, `alloc_bytes`, `gc0`/`gc1`/`gc2`, `gc_pause_ms`, `draw_calls`, `pipe_compiles`, `watchdog_phase`, `map`, `gametype`, `players`, `debug_build`, `passive_mode`, and `top_scopes` (top 5 scopes with `name`, `ms`, `self_ms`, `alloc_bytes`).
- **`~/XonData/logs/hitches-latest-summary.json`**: single-file session rollup (`total_hitches`, `primary_hitches`, `recovery_hitches`, `worst_ms`, `by_class`, `last_hitch`, `map`, `gametype`, and paths to the session JSONL).
- **`~/XonData/logs/hitches-session-<stamp>-p<pid>.jsonl`**: per-session archive (auto-pruned to the newest 50 sessions).
- Even when `cl_frameprofiler 0`, passive hitch detection monitors frame delta with `Prof.Enabled = false` (zero scope overhead) and writes `passive_mode: true` JSONL records when a spike crosses both `cl_frameprofiler_hitchms` and `cl_frameprofiler_hitch_factor × median`.
- Run `prof_hitch_flush` (or **Settings → Developer → Flush hitch logs now**) to force an immediate flush; set `prof_hitch_console 1` if you explicitly want `[hitch ...]` lines echoed in the console.

---

## Reading a Hitch Line

```text
[hitch CPU-LOGIC] 35.3ms (1 dropped @60Hz) (med 6.9, x5.1) — bot.path 24.1ms (typ 2.2ms, 11x over)
  | proc 31.0 rcpu 0.7 gpu 0.7 rest 3.4 late 2.1 | alloc 40KB | ticks 2, remote.ents 21
  | watchdog: 13/24 samples in 'bot.path'
```

- **Class:** Dominant bottleneck category (table below). `VSYNC/PRESENT·recovery` marks present-queue backlog frames draining after a primary hitch rather than a separate stutter.
- **Reason:** Dominant `Prof.Sample` scope and multiplier over its rolling baseline (`typ`).
- **Split (`proc / rcpu / gpu / rest / late`):** `_Process` CPU time, render-thread submission, GPU time, remaining wall time (present/vsync/stalls), and deferred+present tail.
- **Watchdog:** Background ~1 ms sampler showing the innermost active scope during an over-budget frame. `(unscoped)` means hot code is missing a `Prof.Sample` scope.

### Hitch classes and where to look

| Class | Meaning | Typical causes / references |
|---|---|---|
| `CPU-LOGIC` | Main-thread `_Process` CPU dominated | Inspect the named scope (e.g. bot pathing in `planning/bot-ai-parity-2026-08-03.md`, catch-up multi-tick frames `ticks N`, or deferred-call `late-phase` work). |
| `GC-PAUSE` | Gen-2 or long managed GC pause | Check `top alloc <scope>`. Usually model builds, projectile/gib storms, or uncached `StringName` allocations (`planning/hitch-resolution-2026-06-14.md`). |
| `PIPELINE-COMPILE` | Vulkan PSO compilation stalled rendering (`SYNC[surface/draw]`) | Unwarmed shader/material variant (`planning/engine-optimization-2026-06-15.md`). Under RenderDoc, sync surface compiles auto-capture to `<temp>/xonotic_rdoc/`. |
| `ASSET-BUILD` | `stream.*` / `iqm.*` model or texture construction on the hot path | First-seen player/weapon model missing pre-warm or cache (`AssetLoader` parse/anim caches). |
| `GPU-BOUND` | Measured GPU >= half the frame | Check portal rendering (`cl_portal_render`, `cl_portal_resolution`), MSAA, or resolution scale. |
| `VSYNC/PRESENT` | Present/vsync pacing stall | Usually resolved by capping `cl_maxfps` below sustainable FPS or using mailbox vsync (`vid_vsync 2`). |
| `EXTERNAL` | Quiet game thread + watchdog agrees | OS compositor, driver, or background load (verify no `dotnet build` or heavy task is running). |
| `MIXED` (`render/present split unmeasured`) | Stall outside `_Process` while `cl_frameprofiler_rendertime 0` | Re-run with `cl_frameprofiler_rendertime 1` (the `perf-run` scripts enable it automatically). |

---

## Profiler Cvars & Measurement Caveats

Key cvars: `cl_frameprofiler` (`0`/`1`/`2`; defaults to `1` in Debug builds), `cl_frameprofiler_expanded` (`0`/`1`, live scope tree), `cl_frameprofiler_hitchms` (`12` ms floor), `cl_frameprofiler_hitch_factor` (`1.8`× rolling median multiplier), `cl_frameprofiler_hitch_window` (`1.0` s run-collapse window), `prof_hitch_detect` (`1`), `prof_hitch_log` (`1`, quiet JSONL logs), `prof_hitch_console` (`0`, opt-in console echo), `cl_frameprofiler_watchdog` (`1`), `cl_frameprofiler_alert` (`0`), `cl_frameprofiler_rendertime` (`0`), `cl_frameprofiler_dump` (`1` writes the 240-frame ring buffer to `~/XonData/frameprofile_ring.csv`), `cl_frameprofiler_watch` (space-separated scope names, top-level or nested: every 5 s window logs `[frameprofile] watch: <scope> <mean ms/frame> (max <worst frame>)` to 0.001 ms. The periodic `ms/frame` line shows only the top 10 and stops at 0.05 ms, so use this to measure a small new system, e.g. `--cvar cl_frameprofiler_watch "replay.events replay.bar"`). Console commands: `prof_hitch_flush` and `prof_snapshot`.

### Watch out for these measurement traps

1. **The profiler adds real frame time:** Even without render-time queries, enabling `cl_frameprofiler` perturbs CPU-bound frame time. Use the profiler to find *where* time goes, and use `--bench-out <file>` with `--cvar cl_frameprofiler 0` (`BenchCounter`, enabled on every `--quit-after-seconds` run) for true before/after frame-time numbers.
2. **`cl_frameprofiler_rendertime 1` stalls the threaded renderer:** Querying `rcpu`/`gpu` synchronizes the main thread with the render thread twice per frame under `thread_model=2`. Never diff a `rendertime=1` run against a `rendertime=0` run, and note that render-thread wait shows up inside `proc:other` when enabled.
3. **Warm the shader cache first:** The first run after a fresh export pays synchronous Vulkan pipeline compiles. Run each arm twice and discard the first run.
4. **Tail percentiles are noisy:** On short captures (~25 s), `p99` and `1% low` swing heavily from run to run. Take at least two interleaved pairs before citing tail regressions, and compare the **post-load (`pl`)** rows (`t >= 20 s`) rather than raw session totals.
5. **Never compare captures across different machines:** `tools/perf-baselines/<map>-release.json` holds reference Windows RTX 3080 baselines and `tools/perf-baselines/linux/<map>-release.json` holds Linux RTX 3080 (`xvfb-run`) baselines (`tools/perf-smoke.sh` selects the matching OS directory automatically). On other machines, capture both baseline and candidate arms locally.
6. **Headless Linux `xvfb-run` readback overhead:** On display-less NVIDIA Linux hosts, `xvfb-run` copies every presented frame back to X11 (~6 ms at 1080p vs near-zero at 320×180). Measure CPU work at `--cvar vid_width 320 --cvar vid_height 180` and GPU cost from the `gpu` column at 1080p.
7. **Smoothness / wobble vs. hitches:** Use `cl_motion_trace 1` + `tools/wobble-detect.py` (or `./vx wobble`) to detect frame-pacing wobble by comparing engine-reported `delta` against independent wall-clock QPC timestamps (Windows also joins PresentMon display timestamps).
8. **A shader can keep lamp shadows from being reused:** If `TIME` appears in a shader together with a write to `VERTEX` or a `discard`, Godot redraws the shadow map of every lamp that reaches the mesh in every frame. See [what keeps the live shadows cheap](LIGHTING-QUALITY.md#what-keeps-the-live-shadows-cheap).
9. **GPU P-state downclocking confounds low-load comparisons:** On fast GPUs (e.g., RTX 3080), cutting draw calls or CPU frame time can drop GPU utilization low enough that the driver steps down from boost clocks (~1,850 MHz, `P2`) to mid/idle P-states (~400–1,100 MHz, `P5`/`P8`), making GPU pass times look slower in wall milliseconds even though GPU work shrank. `tools/perf-run.*` now records 1 Hz `nvidia-smi` clock/P-state telemetry (`gpu_telemetry` in the summary JSON) and `tools/perf-report.py --diff` warns whenever compared arms differ by >20% in average graphics clock.

---

## Tooling Summary

| Tool | Purpose |
|---|---|
| `tools/perf-run.ps1` / `.sh` | One-command release capture + report (`_scratch/perf_<label>.json`); fails loudly if map is missing or degraded |
| `tools/ab-run.ps1` | Interleaved multi-cell A/B capture driver across two checkouts |
| `tools/perf-report.py` | Computes percentiles, 1%/0.1% lows, post-load (`pl`) summary, hitch census, and `--diff` |
| `./vx perf-smoke` (`tools/perf-smoke.*`) | Pre-merge perf gate: headless `ServerTickPerfBench` budgets + optional `--live` (`catharsis`) and `--heavy` (`space-elevator` + `solarium`, 10 bots) captures. On Windows, add `-Quiet` to run the captures muted on a hidden desktop |
| `dotnet test --filter PerfBench` | Headless micro-benchmarks (`NetSnapshotPerfBench`, `TracePerfBench`, `ServerTickPerfBench`, `BotPerfBench`) |
| `dotnet-counters` | Live managed allocation rate & GC monitoring on a running Godot PID |

### Measuring the first bot spawn

In the frame CSV, find the first row with a positive `bot_spawn_ms` and check the following
rows for `bot_think_ms`. This works even when the frame is below the hitch threshold. The
roster update (`bot_roster_ms`) includes automatic spawning. Spawning includes player
creation, joining the match, and registering the bot brain (`bot_connect_ms`). The first
decision runs during movement. Its navigation time includes the initial search for
reachable waypoints (`bot_seed_ms`). These times overlap, so compare them individually.

Use `cl_frameprofiler 2` and `sv_dedicated_slim 0` for a headless listen server with client
assets. Run `python3 tools/perf-report.py <session.log>` with the matching CSV beside it.
The first bot spawn entry lists the frame time, total `stream_build_ms` and individual
main-thread callbacks recorded for that frame. The log also lists builds on adjacent
frames under `[frameprofile] frame=<number> stream:`. Match frame numbers, since two
callbacks can share a timestamp. Each callback includes any work it triggers inline.
Worker parsing and later texture jobs have separate timing. The profiler retains up to
64 events per frame, so an exceptionally busy frame may omit earlier labels.

Release exports precompile the simulation libraries together in `VortexArena.r2r.dll`
on ReadyToRun targets. Keep the native image and its component assemblies from the
same build when comparing exports. A runtime trace can reveal first-use compilation
in `ClientManager.Spawn` and `BotBrain.ThinkProduce` if the image is missing or stale.

### Sampling managed stacks on release exports (.NET EventPipe)

Capture CPU wall-time stacks on a release export without installing external tools:

```bash
DOTNET_EnableEventPipe=1 DOTNET_EventPipeOutputStreaming=1 DOTNET_EventPipeCircularMB=2048 \
DOTNET_EventPipeOutputPath=_scratch/trace.nettrace \
DOTNET_EventPipeConfig='Microsoft-DotNETCore-SampleProfiler:0:5,Microsoft-Windows-DotNETRuntime:4c14fccbd:5' \
  dist/linux-client/VortexArena.x86_64 --data "$PWD/data" --host catharsis --bots 6 --quit-after-seconds 45
```

Open `_scratch/trace.nettrace` in PerfView or `TraceEvent`. Samples inside `Godot.NativeCalls.godot_icall_*` attribute engine call cost directly to their managed caller. Always take frame-time numbers from an unsampled run.

### Light-culler `prepare_camera` errors (`r_debug_frustum_probe`)

`ERROR: Condition "!res" is true. Returning: false` at `RenderingLightCuller::prepare_camera` (rendering_light_culler.cpp:544) means Godot could not compute a corner of some camera's view frustum, because two of its planes are close to parallel. Godot then skips light culling for that render: lights are culled less tightly, but the picture is not wrong. The message does not name the camera.

To find the camera, run with `--cvar r_debug_frustum_probe 1` (or type `r_debug_frustum_probe 1` in the console during a match). `game/client/FrustumProbe.cs` then runs Godot's own corner test (`FrustumCornerCheck`) every frame against each camera that is current in its viewport. For every failing camera it prints a `[frustumprobe]` line with the camera's scene path, projection, near/far, viewport size, origin and planes: the first 10 failures in full, then a count every 300 failures. Setting it back to 0 prints a one-line total. It is inert at the default 0. While on, it shows in the profiler as `frustumprobe`.

The probe only checks cameras that are *current*, and it runs its own copy of the test, so it can miss a camera Godot renders some other way. To cover that gap, the windowed client always runs a second, passive watch, `game/client/LightCullerErrorWatch.cs` (pure logic in `src/VortexArena.Common/Diagnostics/LightCullerErrorWatch.cs`). It registers a Godot `Logger` with `OS.AddLogger`, so it sees the real `prepare_camera` error the moment Godot logs it, from whichever thread logs it (usually the render thread). On the next frame it prints a `[lightculler]` report:

- a header with the number of new errors, the session total, `report k of 5`, the first error's function, file, line and message, and the managed thread it came from (with the main thread's number for comparison);
- every `Camera3D` in the tree at that frame (the first 32, then a count of the rest): scene path, `CURRENT` or `-`, its viewport's path and size, projection, FOV, near and far, and `frustum=ok` or `frustum=NO <corner> CORNER`;
- for each camera whose frustum fails the corner test, the same plane dump the probe prints, tagged `[lightculler]`.

The report comes one frame after the error, so a camera that existed only for that one frame may already be gone. A report that lists only `frustum=ok` cameras points at exactly that kind of short-lived camera. After 5 full reports it prints a one-line count each time the total passes a multiple of 500, and at exit it prints the session total. Nothing runs headless (`--dedicated`, CI), and in the profiler it shows as `lightcullerwatch` (one atomic read per frame while no errors arrive). To find the reports in a log: `grep '\[lightculler\]' _scratch/<log>`.

---

## Rules for Contributors

- Any new per-frame system **must** ship with a `Prof.Sample` scope registered in `FrameProfiler.TopLevelNodeScopes` (otherwise it appears as `(unscoped)` / `proc:other` debt).
- Prefer `vid_fullscreen 2` (exclusive), `vid_vsync 2` (mailbox), and `sys_priority_boost 1` for smoothest play.
- Historical deep dives and postmortems live in `planning/` (e.g. `hitch-resolution-2026-06-14.md`, `catharsis-perf-investigation-2026-06-14.md`, `cpu-fps-optimization-2026-06-16.md`, `wobble-independent-audit-2026-07-26.md`).
