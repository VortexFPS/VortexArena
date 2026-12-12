# Performance debugging playbook

How to go from "the game hitched / feels slow" to a named root cause, fast. The built-in FrameProfiler
already classifies every hitch and records every frame — this doc is the map to that machinery, the
per-class known-causes table, and the capture→report→diff workflow. Net/movement problems have their own
tracer: see **NET-DEBUGGING.md** (`net_input_trace`) and **TROUBLESHOOTING.md**.

---

For paired runs on maps saved by the editor, see [Profile the Windows release](PROCEDURAL-DECORATION.md#profile-the-windows-release). Use explicit `.vmap` paths and the `Original` or `Themed` value of `-MapArm`. An ordinary map name can resolve to the original compiled BSP.

## Quickstart: "it hitched, what was it?"

1. **Capture on the release export** (debug builds hitch differently and are watermarked as such):
   ```powershell
   tools\perf-run.ps1 -Label repro            # 35s catharsis + 6 bots, profiler forced on, auto-report
   tools\perf-run.ps1 -Label repro -Map stormkeep -Secs 90
   tools\perf-run.ps1 -Label floor -Scenario idle   # the old stand-at-spawn camera (floor readings)
   ```
   The default **demo scenario** spectates a living bot first-person (`cl_bench_spectate`), gives every
   bot the 8 core weapons (`g_weaponarena`) rotating one-by-one (`bot_ai_weapon_rotate 8`), and forces
   respawns — the capture camera traverses the map and sees real gunplay, so first-use shader compiles,
   streaming, and combat effects actually show up in the census (an idle spawn camera exercises almost
   none of that; the 2026-07-06 idle runs read 2 PIPELINE-COMPILE primaries where the demo run read 6,
   worst 114 ms).
   Or in any running game: console → `set cl_frameprofiler 1` (2 = also echo the 5 s snapshots), play,
   quit. Session files land in `<userdir>/logs/session-<stamp>.{log,csv}` (newest ~50 pairs are kept) —
   `~/XonData` for real play; perf-run captures use an **isolated scratch profile**
   (`_scratch/perf-userdir`, via `VORTEX_USERDIR`) with a pinned cvar set (`cl_autopause 0`,
   `cl_portal_render 0`, `vid_vsync 2`, `cl_maxfps 0` — your `-Cvar` flags override the pins), so runs
   never mutate the daily config and are config-identical by construction (`-UserDir real` opts out).
2. **Read the report**:
   ```powershell
   python tools\perf-report.py                # newest session: percentiles, census, clusters, offenders
   ```
3. **Look at the hitch class** (below) — the census + the worst-5 list name the class and the dominant
   scope. The `.log` file additionally holds a full per-hitch scope tree (ms · %fr · ×n · max · alloc).
4. **A/B a suspicion**:
   ```powershell
   tools\perf-run.ps1 -Label baseline
   tools\perf-run.ps1 -Label nopvs -Cvar "r_pvs_cull 0" -Baseline _scratch\perf_baseline.json
   ```
   The diff marks the VSYNC/PRESENT class as machine-load noisy — trust the other rows first.

## macOS / Linux: the same thing with `tools/perf-run.sh`

`perf-run.ps1` is Windows-only. `tools/perf-run.sh` is the twin and, since 2026-08-01, picks the export for
the platform it is running on rather than assuming `dist/windows-client/`.

```bash
./vx setup --profile dev              # engine, maps, pinned export templates
./vx engine --editor                  # Godot's own templates (~1.1 GB) — macos-client needs them
./vx export --preset macos-client     # or linux-client
PERF_MAP=stormkeep PERF_BOTS=2 tools/perf-run.sh baseline 35
```

Env vars replace the PowerShell flags: `PERF_MAP`, `PERF_BOTS`, `PERF_SCENARIO=idle`, `PERF_USERDIR`,
`PERF_DEBUG=1` (project via the editor binary instead of an export — not release-representative).

**`macos-client` needs `./vx engine --editor`.** It is the one preset with no `custom_template/release`
(a declared exception in `engine.lock.json`), so it falls back to the editor's stock template set. Without
it the export fails with `No export template found`; `./vx doctor` reports whether they are installed.

**Content lives inside the bundle on macOS** — `VortexArena.app/Contents/Resources/data`. `perf-run.sh`
places it. This is the same trap as the Windows `data/`-beside-the-binary one: an export that resolves no
content still boots, self-quits, and writes a session log full of flattering numbers. Sanity-check any
capture by confirming it did real work — a plausible `draws p50`, pipeline compiles, `iqm.mesh` among the top
scopes.

### Three things that will mislead you

**Warm the shader cache.** The first capture after an export pays sync pipeline compiles that shift the whole
session; a 25 s request came back as a 58 s session against a 29 s one, and the comparison was worthless. Run
each arm twice, use the second. Both arms share `_scratch/perf-userdir`, so whichever goes first pays.

**The tail needs more samples than the mean.** At stormkeep/25 s, `p99` and `1%low` swing **±44%** run to run.
A real A/B here showed p99 +39% and 1%-low −28% on the first pair — a convincing regression — and the second
pair reversed both, while `alloc_total_mb` reproduced to under 0.3%. Two pairs minimum before reporting a
tail number, or report only the mean.

**`wobble-capture` is genuinely asymmetric, and that is not a gap to close.** The `.ps1` captures the present
queue with PresentMon, an ETW consumer; ETW is a Windows kernel facility with no macOS or Linux equivalent, so
there is nothing to port it to. `tools/wobble-capture.sh` therefore records the MOTION half only and reports
on the trace alone — which is a mode the `.ps1` already has when PresentMon is missing, not a new degradation.
The motion half catches camera/interp wobble; separating "the frame was late" from "the camera moved wrong"
stays Windows-only.

**Never diff a non-Windows capture against `tools/perf-baselines/`.** Those are the Windows/RTX 3080 dev box.
A before/after A/B on one machine is relative and stays valid; a stored-baseline diff across platforms is
meaningless.

Live, in-game: the profiler overlay (top-left) pins the **last hitch** (class + reason + age) and a
session hitch counter; **F11** expands the live scope tree; `set cl_frameprofiler_alert 1` flashes
`HITCH <ms> <class>` on screen the moment one fires.

## Reading a hitch line

```
[hitch CPU-LOGIC] 35.3ms (1 dropped @60Hz) (med 6.9, ×5.1) — bot.path 24.1ms (typ 2.2ms, 11× over)
  | proc 31.0 rcpu 0.7 gpu 0.7 rest 3.4 late 2.1 | alloc 40KB | ticks 2, remote.ents 21
  | watchdog: 13/24 samples in 'bot.path' | DEBUG-BUILD
```

- **class** — see the table below. `VSYNC/PRESENT·recovery` = the present queue draining a primary
  hitch's backlog within ~1 s: a tail, not an independent stutter (counted separately in the census).
- **reason** — the dominant scope + how far above its rolling baseline ("typ") it is.
- **proc / rcpu / gpu / rest / late** — where the wall time went: `_Process` CPU, render-thread submit,
  measured GPU, everything else (present/vsync/stalls), and the deferred+present gap specifically.
- **watchdog** — a ~1 ms sampler of the main thread's innermost scope during the over-budget window;
  `(unscoped)` = code with no Prof scope (add one!), `(post-process)` = deferred/present phase.
- **DEBUG-BUILD** — this census is not release-representative. Re-measure with `tools\perf-run.ps1`.

## The hitch classes → known causes

| Class | Meaning | Known causes / where to look |
|---|---|---|
| `CPU-LOGIC` | `_Process`-phase CPU dominated | The named scope. Bots: `planning/…bot` melt notes + `bot-strategy-perf-melt` memory. Catch-up multipliers after another hitch (`ticks N` marker). Watchdog `late-phase` reasons = deferred-call work. |
| `GC-PAUSE` | gen-2 / long GC pause (incl. tails re-attributed from the next frame) | The `top alloc <scope>` suffix names the allocator. Model builds, projectile/gib storms. `planning/hitch-resolution-2026-06-14.md` §1. |
| `PIPELINE-COMPILE` | Vulkan PSO compile stalled the render thread (`SYNC[surface/draw]` = the bad ones) | Un-warmed material/mesh variant. `planning/engine-optimization-2026-06-15.md` + the `godot-pipeline-compile-internals` memory. Under RenderDoc, a capture auto-triggers on sync surface compiles. |
| `ASSET-BUILD` | `stream.*` / `iqm.*` dominated — model/texture build on the hot path | First-seen player model, missing warm/cache. `bot-join-iqm-modelload-stutter` memory; the anim/parse caches in `AssetLoader`. |
| `GPU-BOUND` | measured GPU ≥ ~half the frame | Rare here (RTX 3080 idles) — check portal count / resolution scale (`cl_portal_resolution`), MSAA. |
| `VSYNC/PRESENT` | present/vsync pacing | An engaging `cl_maxfps` cap fixes most (`hitch-resolution-2026-06-14.md` §2 — a cap only helps *below* what the machine can render). `·recovery` tails: fix the primary instead. |
| `EXTERNAL` | rest-dominated AND game-side quiet AND the watchdog agrees | Genuinely OS/compositor/driver. Since 2026-07-03 the watchdog can veto this verdict — if you still see EXTERNAL with a named watchdog scope, that's a profiler bug, not the OS. |
| `MIXED` | nothing dominated | Usually a small compound frame; look at the tree in the `.log`. |
| `MIXED` (`render/present split unmeasured`) | the frame was spent outside `_Process` but `cl_frameprofiler_rendertime` was 0 | Not a verdict — an abstention. GPU-BOUND / VSYNC/PRESENT / EXTERNAL are indistinguishable without `rcpu`; re-run with the cvar at 1 (the perf scripts already do). |

## The tools

| Tool | What it does |
|---|---|
| `tools/perf-run.ps1` / `.sh` | One-command capture: launches the **release export** (`-DebugBuild` for the project) on a map + bots with the profiler forced, self-quits, runs the report, writes `_scratch/perf_<label>.json`. Guards its own validity (2026-08-03): it **throws before launching** when the map isn't in this checkout's content (`data/maps` is gitignored — a fresh clone/worktree has none), and **exits 1 with no json** when the run degraded to the engine's flat-floor fallback (scanned from the stdout capture). A benchmark of the wrong scene can no longer look like a pass. |
| `tools/ab-run.ps1` | **Interleaved A/B driver** — alternates capture cells between this checkout (B, candidate) and a second checkout (`-ARoot`, baseline, typically a worktree pinned to an older commit), so thermal/background drift lands on both arms: `tools\ab-run.ps1 -ARoot ..\VortexArena-abtest -Cells 3 -Map catharsis`. Sequential and foreground by design — **no background tasks, no completion markers, no watcher loops** (the hand-driven 2026-08-02 A/B orphaned an 11-hour marker-poll when its batch died mid-flight). Preflights both arms (export present, maps synced A←B via additive robocopy), aborts loudly on any failed cell, prints per-cell rows + per-arm medians + the B−A delta with both HEADs. `-WarmupCell` runs one throwaway A-cell first; `-Cvar "name value"` applies to both arms. |
| `tools/perf-report.py` | Turns a session pair into percentiles/1%-lows, a primaries-vs-recovery census, hitch **clusters**, top offending scopes, alloc storms, GC/pipeline totals — plus a **post-load block** (`t ≥ 20 s`, `--postload SECS`) so steady-state smoothness is readable without load/join noise (trust the `pl` rows for smoothness A/Bs; the full-session 0.1%-low is pinned by load frames). `--diff <session|json>` compares runs; `--json` writes a baseline. Old (pre-2026-07-03) CSVs had a one-frame ms↔scopes skew — the tool detects and corrects it. |
| `tools/perf-run.sh` | The cross-platform twin of `perf-run.ps1` (see "macOS / Linux" above). Selects the export for the running platform and reproduces the packaged content layout, including macOS's in-bundle `Contents/Resources/data`. Flags are env vars: `PERF_MAP`, `PERF_BOTS`, `PERF_SCENARIO`, `PERF_USERDIR`, `PERF_DEBUG`. |
| `tools/perf-smoke.ps1` / `.sh` | Pre-merge gate (`./vx perf-smoke` picks the right one): budget-asserting headless benches (`ServerTickPerfBench` fails on a >4-5× tick regression; opt out with `VA_PERF_ASSERT=0`), `-Live`/`--live` adds a 30 s capture diffed vs `tools/perf-baselines/`. The `.sh` REFUSES that diff off Windows (the baselines are the RTX 3080 box; override with `PERF_ALLOW_CROSS_PLATFORM_BASELINE=1`). |
| `--bench-after <s>` / `--bench-out <file>` | **The frame-time record of any `--quit-after-seconds` run, with or without the profiler** (`game/client/BenchCounter.cs`, 2026-11-19): one clock read a frame, and on quit one line - frames, fps, mean, p50/p95/p99/p99.9, max, 1% low - written to `<userdir>/logs/bench-last.txt` (or `--bench-out`), counting from `--bench-after` seconds (default 20). It is the number for "how fast is the game for someone who is not profiling it", and the same code in the native game and in legacy mode, so the two compare on one figure. Use it with `--cvar cl_frameprofiler 0`; see "The profiler is in the frame it measures" below. |
| `cl_frameprofiler_dump 1` | Console: dumps the last ~240 frames (forensic ring) to `frameprofile_ring.csv`. |
| RenderDoc auto-capture | Run under RenderDoc → sync SURFACE compiles self-capture (≤6/session, after t=28 s) to `<temp>/xonotic_rdoc/`. |
| `net_input_trace 1` | The input→server→reconcile pipeline tracer — see NET-DEBUGGING.md. |
| `cl_motion_trace 1` + `tools/wobble-detect.py` | **Smoothness/wobble, not hitches.** Per-frame CSV to `~/XonData/motion_trace_<stamp>.csv`; the detector compares the delta the engine *reported* against QPC wall time over the same frames — any divergence is a displayed-speed error (motion integrates the reported delta; the display runs on wall time). Reports felt-band (0.3–5 Hz) speed-error RMS + episode durations, `physics_step/N` engine-clamp forensics, and per-clock attribution (engine vs `cl_smoothdt`). Exit 1 on WOBBLE. Calibrate the zero with a `vid_vsync 1` leg. `tools/wobble-report.py` is the companion for the display-side (PresentMon join). |

Cvars: `cl_frameprofiler` (0/1/2; debug builds default 1), `cl_frameprofiler_hitchms` (floor, default 12;
a hitch must also exceed 1.8× the rolling median), `cl_frameprofiler_watchdog` (default 1),
`cl_frameprofiler_alert` (default 0), `cl_frameprofiler_rendertime` (default **0** — read on).

### `cl_frameprofiler_rendertime`: the `rcpu`/`gpu` columns are opt-in (2026-08-03)

Measuring them is `viewport_get_measured_render_time_cpu/gpu`, and under the threaded renderer this project
runs (`rendering/driver/threads/thread_model=2`) each call **blocks the main thread until the render thread
drains** — twice a frame, every frame the profiler was on. A debug build says so out loud (6,210
`causing RenderingServer synchronizations on every frame` warnings in one 45 s run); a release build compiles
the *warning* out and keeps the *stall*, and captures run on the release export — so the profiler was
perturbing the frames it existed to measure. It now defaults **off**.

- **`tools/perf-run.ps1` / `.sh` pin it to 1**, so every real capture keeps the split. Nothing to remember.
- **Reading a log**: the env banner ends in `rendertime=0` or `rendertime=1`. Never diff a `1` capture
  against a `0` one — the sync is real cost and only one arm paid it.
- **With it off**, `rcpu`/`gpu` read 0 and `rest` widens to "everything outside `_Process`". `GPU-BOUND`,
  `VSYNC/PRESENT` and `EXTERNAL` all lose the evidence that separates them, so those frames classify as
  `MIXED` with the reason `render/present split unmeasured` instead of guessing. Seeing that in a hitch log
  means *turn the cvar on and re-run*, not "the profiler broke".

### The profiler is in the frame it measures (2026-11-19)

Measured on a release export, catharsis + 6 bots, CPU-bound (320x180): **1.9 ms a frame with
`cl_frameprofiler 0`, 2.8 ms with the capture profile** (`cl_frameprofiler 2`, render time off) and 4.3 ms with
`cl_frameprofiler_rendertime 1`. Three things made up the difference, and two of them are fixed:

- **The overlay graph repainted every frame** - ~250 canvas commands and a text layout, plus a
  `DisplayServer.ScreenGetRefreshRate()` call that is a round trip to the display server on X11. A third of
  the main thread's wall time in a sampled capture. It now repaints ten times a second and asks for the
  refresh rate once a second (`FrameProfiler.OverlayRedrawHz`, `BudgetMs`). Capture 2.8 -> 2.2 ms.
- **`cev.drive` opened one scope per entity** (~170 a frame, two clock reads and two allocation-counter
  reads each). It is one scope around the loop now, and includes the interpolation sample.
- **`cl_frameprofiler_rendertime 1` still waits for the render thread**, inside the collector and BEFORE the
  process span is read - so the wait shows up as `proc:other`, not as `rest`. A capture that reads
  "proc:other 4 ms" with render time on is reading the render thread's frame, not unscoped game code.
  Re-run with `--cvar cl_frameprofiler_rendertime 0` before going looking for it.

So: the profiler says WHERE a frame goes; the bench line says HOW LONG it is. A before/after claim about frame
time is made with the profiler off (`--bench-out`), two or more interleaved pairs, and a pinned camera
(`--observe "x y z yaw pitch"`, `--cvar cl_bench_spectate 0`) when the difference is under ten percent: the
spectated-bot scenario swings that much run to run on its own.

### Sampling the managed side without a profiler (2026-11-19)

The .NET runtime writes its own sampled stacks when asked through the environment - no tool to install, and
it works on the release export:

```bash
DOTNET_EnableEventPipe=1 DOTNET_EventPipeOutputStreaming=1 DOTNET_EventPipeCircularMB=2048 \
DOTNET_EventPipeOutputPath=_scratch/trace.nettrace \
DOTNET_EventPipeConfig='Microsoft-DotNETCore-SampleProfiler:0:5,Microsoft-Windows-DotNETRuntime:4c14fccbd:5' \
  dist/linux-client/VortexArena.x86_64 --data "$PWD/data" --host catharsis --bots 6 --quit-after-seconds 45 ...
```

`OutputStreaming=1` matters: the process does not always shut the runtime down cleanly, and without it the
file is left with a header and nothing else. The result opens in PerfView or with
`Microsoft.Diagnostics.Tracing.TraceEvent` (`TraceLog.CreateFromEventPipeDataFile`); if the reader refuses a
file that ends without its closing tag, append a single `0x01` byte. Read it as WALL time of threads that
have a managed frame on the stack: a sample inside `Godot.NativeCalls.godot_icall_*` is engine time charged
to the managed caller, which is exactly the "what did this call into the engine cost" question. It was this
profile that found everything in the two lists above, and the pose, HUD and mesh-cache costs fixed with them.
Sampling slows the run (legacy mode most): take frame times from an untraced run.

### A display-less Linux box (Xvfb) is two different machines (2026-11-19)

With an NVIDIA card and no real display, `xvfb-run` gives a working Vulkan device, but every present is a
readback into the X server: **about 6 ms a frame at 1920x1080 and almost nothing at 320x180** (same scene:
8.2 ms against 2.8). At 1080p every capture there is bound by that copy and tells you nothing about the game.
Measure CPU-side work at a small window (`--cvar vid_fullscreen 0 --cvar vid_width 320 --cvar vid_height 180`)
and GPU cost from the `gpu` column of a 1080p capture - the measured GPU time does not include the copy.
Check the clock too: on a virtual machine whose clock source is not the TSC (`kvm-clock` here) a timestamp
costs hundreds of nanoseconds, which makes every profiler scope several times dearer than on the dev box.

### Tried and not worth it: filling remote-entity proxies once per snapshot (2026-11-20)

`ClientEntityView` copies ~50 snapshot fields onto each remote proxy every frame, though snapshots arrive
64-72 times a second. Copying only on a new snapshot, with a check every 16 frames that repairs a proxy
something else wrote, was built and tested (local branch `perf/proxy-fill-per-snapshot`) and measured flat:
1.78 vs 1.79 ms over three interleaved pairs on catharsis with 6 bots. Timed alone, the copy is about 5 us a
frame for 170 proxies; the bookkeeping that makes skipping it safe costs more than that. Most of the profiler's
`cev.drive` line is the render handoff (`OnEntityUpdate`) after the copy, not the copy.

## Discipline (what past hunts taught — the postmortems)

- **Measure before theorizing.** The ENet-throttle spawn-stutter burned days of wrong guesses until live
  instrumentation named it (NET-DEBUGGING.md). The profiler now auto-names most things — read it first.
- **Release build, same map + bot count + same `cl_maxfps`**, compare the post-load `pl` rows, not raw
  totals. Since 2026-07-06 captures run UNCAPPED (`cl_maxfps 0` = truly unlimited — peak frame time and
  its dips are the campaign target); hitch/primaries COUNTS are only comparable between runs at the same
  cap (the hitch threshold rides the median) — across cap modes diff milliseconds and lows instead.
  VSYNC counts are machine-load sensitive (interleave A/B runs when they matter).
- **Two A/B confounds found the hard way (2026-07-03):** (a) a parallel `dotnet build`/agent session
  contaminates a capture — check `Get-Process dotnet` is idle first; (b) the idle capture camera sits at a
  RANDOM spawn, and a warpzone-portal-facing spawn re-renders the scene into the portal viewport (~2× draws,
  +1ms+ p50 on debug) — the report's `draws p50` line + the diff's render-load gate flag it. Since 2026-07-06
  perf-run **pins `cl_portal_render 0` by default**; portal-cost cells opt back in with
  `-Cvar "cl_portal_render 1"` + `-Cvar "wz_portal_lookat 1"` (always face one → deterministic load).
- **Captures from before 2026-10-31 drew less of big maps.** Until then the native camera ran at Godot's
  default `Far` of 4000 qu, so on open maps (space-elevator, geoplanetary — world diagonals up to ~15500 qu)
  everything past 4000 qu was clipped and not drawn. The far plane is now DP's `r_farclip_base` (65536) +
  world radius × `r_farclip_world` (2) × 2 (playtest-bugs #79), so a draws/GPU delta on an open-map spawn
  across that date is the extra distance being rendered, not a regression. `r_farclip_base 4000; r_farclip_world 0`
  (applied at the next map load) reproduces the old view for an A/B.
- **New per-frame system ⇒ ships with a `Prof.Sample` scope** (and its name added to
  `FrameProfiler.TopLevelNodeScopes`), or it will surface as `(unscoped)`/`proc:other` in the next hunt.
  The session summary prints a "scope coverage debt" line when that happens.
- Frame-pairing note for tool maintainers: Godot's `delta` measures the *previous* main-loop iteration.
  The profiler finalizes each record one collector pass later so ms/scopes/watchdog agree
  (`FrameProfiler._pending`); don't "simplify" that away.
- **A single-clock instrument cannot detect a clock bug.** The wobble hunt spent months on metrics
  derived from `delta` alone — including one (`cam_speed`) that was flat by construction — while the
  engine was rewriting `delta` itself (`MainTimerSync::advance_checked`; see §3f of
  `planning/wobble-independent-audit-2026-07-26.md`). Any smoothness claim needs a second, independent
  clock: `qpc_top_s` in the motion trace, or a display-side capture. Corollary: `physics/common/*` are
  **frame-timing** settings here, not physics settings — Godot's physics has no consumers in this
  project, but `physics_step` sets the clamp grid the reported delta is snapped onto.

## Deep dives (the postmortems)

- `planning/hitch-resolution-2026-06-14.md` — the hitch-class census method + the cascade model (985→52).
- `planning/catharsis-perf-investigation-2026-06-14.md` — sustained-FPS root-causing (68→228 fps).
- `planning/cpu-fps-optimization-2026-06-16.md` — the ranked steady-state plan vs DarkPlaces (228→300).
- `planning/engine-optimization-2026-06-15.md` — pipeline warm-pass internals.
- `planning/perf-diagnosis-improvements-2026-07-02.md` — the audit that produced this playbook + tools.
- `../planning/PERFORMANCE_REPORT.md` — the original (2026-06-10) mega-audit; mechanisms still valid, statuses stale.
