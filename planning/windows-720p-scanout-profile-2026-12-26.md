# Windows bare-metal 720p profile — where the frame goes (2026-12-26)

**Question.** Linux probes under a headless X server (Xvfb) showed `vkQueuePresentKHR` readback costing
3.60–4.40 ms/frame at 720p on `space-elevator` and `solarium`, which left an estimated 600–690 FPS budget for a
real display. What does the frame cost on a display-attached GPU, and what would raise 720p FPS and 1% lows?

**Answer.** On Windows bare metal the frame is **CPU-bound and does not depend on resolution**. That holds at
1280x720 and at 320x180 alike, on both maps:

- The mean frame is about 0.85–0.9 ms (~1100 FPS), and the 1% low is about 300 FPS (~3.3 ms).
- Present ("rest") is 0.2–0.3 ms, and GPU work is 0.13–0.26 ms.

The Linux present cost was an Xvfb readback artifact. Real scanout already runs ~1.7x faster than the 600–690 FPS
estimate. The levers are on the main thread's managed C# work (~47% of wall time), its calls into Godot (~22–24% of
the managed samples), lock contention (~10–14%), and the 72 Hz tick frames that make up the 1% tail.

## Setup

- Build: release export `dist/windows-client/VortexArena.exe` from `main` @ `498064df` (contains `32e245ab`). The
  engine is Godot 4.6.3 mono `engine-4.6.3-stable-vortex7`; the template's sha256 matches `engine.lock.json`.
- Hardware: RTX 3080, driver 610.88, physical display.
- Settings: `vid_vsync 0`, `cl_maxfps 0`, **`vid_fullscreen 0`** (windowed). The shipped default `vid_fullscreen 2`
  ignores `vid_width`/`vid_height` and runs at the desktop's 1920x1080. The client rect was checked with
  `GetClientRect`: it was 1280x720 and 320x180.
- Scenario: the `tools/perf-run.ps1` demo scenario (`cl_bench_spectate 1`, weapon arena, 10 bots, forced respawn,
  bot weapon rotation), with the map preset (portals on space-elevator, water on solarium).
- Unprofiled numbers come from `BenchCounter` (`--bench-out`, window 15–45 s, `cl_frameprofiler 0`).
- Split numbers come from `perf-run.ps1` (`cl_frameprofiler 2`, `rendertime 1`, post-load t ≥ 20 s). The
  profiler syncs to the render thread, so those means run about 20% slower than unprofiled ones.
- GPU: `nvidia-smi` at 1 Hz showed P0 at 1965–1980 MHz in every run, with 46–69% utilization and 150–221 W.
  The GPU is never the limit.
- Only one game client ran at a time.

## 1. Frame rate (unprofiled BenchCounter)

| run | res | fps | mean ms | p50 | p99 | p99.9 | 1% low fps | GPU util |
|---|---|---|---|---|---|---|---|---|
| se exclusive FS | 1920x1080 | 1070.1 | 0.935 | — | 2.522 | — | 302.9 | 69% |
| se a | 1280x720 | 1124.8 | 0.889 | 0.766 | 2.502 | 3.599 | 311.4 | 61% |
| se b | 1280x720 | 1172.6 | 0.853 | 0.731 | 2.499 | — | 310.4 | 61% |
| se a | 320x180 | 1089.4 | 0.918 | — | 2.531 | — | 307.9 | 48% |
| se b | 320x180 | 1151.7 | 0.868 | — | 2.501 | — | 313.9 | 50% |
| sol a | 1280x720 | 958.0* | 1.044 | — | 3.157 | — | 262.4 | 52% |
| sol b | 1280x720 | 1108.9 | 0.902 | — | 2.650 | — | 296.9 | 60% |
| sol a | 320x180 | 1145.3 | 0.873 | — | 2.498 | — | 285.3 | 48% |
| sol b | 320x180 | 1096.4 | 0.912 | — | 2.448 | — | 299.0 | 46% |

\* Scenario noise (bot fights vary from run to run). The b pair agrees with the 320x180 runs.

Dropping from 720p to 180p cuts GPU utilization from ~60% to ~48% and **does not change FPS**.

## 2. Frame split (profiled, post-load mean; slowest 1% of frames)

| run | fps | ms | proc | rcpu | gpu | rest | slowest-1%: ms / proc / rest / sim_ticks |
|---|---|---|---|---|---|---|---|
| se 720p | 876 | 1.141 | 0.521 | 0.300 | 0.205 | 0.322 | 3.30 / 1.77 / 1.06 / 0.44 |
| se 180p | 970 | — | 0.455 | 0.308 | 0.122 | 0.271 | 3.18 / 1.73 / — / 0.40 |
| sol 720p | 1214 | — | 0.341 | 0.288 | 0.193 | 0.199 | 2.67 / 1.53 / — / 0.34 |
| sol 180p | 880 | — | 0.546 | 0.350 | 0.131 | 0.246 | 3.58 / 2.69 / — / 0.78 |

The columns are:

- **proc:** the main thread's `_Process` CPU time.
- **rcpu:** the render thread's submit time.
- **rest:** present, plus waits.
- **sim_ticks:** the share of frames that ran a 72 Hz simulation tick. It is about 0.07 across all frames and
  about 0.4 in the slowest 1%.

The top-1% scope in tail frames is `cw.process` (ClientWorld), in 110–150 of 177–246 tail frames.
**The tail is the tick frames.**

## 3. GPU passes (`VORTEX_GPU_PASSES=1` + `--gpu-profile`)

| run | GPU total | biggest passes | 3D draws / prims | 2D draws |
|---|---|---|---|---|
| se 720p | 0.225 ms | CanvasItems 0.067, Opaque 0.051, Resolve 0.035, Tonemap 0.030 | 38 / 32k | 28 |
| se 180p | 0.137 ms | CanvasItems 0.059, Opaque 0.025 | | |
| sol 720p | 0.261 ms | Opaque 0.075, CanvasItems 0.057, Resolve 0.031, Transparent 0.029 | 100 / 176k | |
| sol 180p | 0.134 ms | | | |

Each frame has 12–13 `Render Canvas` passes. The HUD draws in CanvasItems and costs about as much GPU time as
the whole 3D scene at 720p, but GPU time is not what limits the frame.

**Bug fixed in this change:** the `[GpuPasses] RD timestamps` dump in `game/client/FrameProfiler.cs` labelled
GPU timestamps as ms after dividing by 1000. Those timestamps are nanoseconds, so the dump was really showing µs:
"296 ms" meant 0.296 ms. It now divides by 1e6. The CPU column (µs / 1000) was already right.

## 4. EventPipe CPU trace (main thread, window 20–40 s)

The trace used the SampleProfiler, with samples read through TraceEvent by a small analyzer. Some caveats:

- The sampler suspends threads at GC-safe points. That biases samples toward call sites and runtime helpers,
  and adds "GC poll" artifact samples.
- Pure-native time (the Godot main loop, `RendererSceneRenderRD`, the render thread) produces no samples.
- Godot `godot_icall_*` calls skip the GC transition. Time inside C++ therefore shows up as managed samples with
  an icall leaf, which is what lets the analyzer split C# from C++.

**The main thread has a managed frame on the stack about 47% of wall time** (se 720p: 6231 of 13234
samples). The rest is native Godot: the main loop, the RenderingServer sync, and waiting for the render thread.

Share of main-thread managed samples by leaf:

| run | game C# self | Godot C++ via icall | Monitor (lock) contention | GC poll (artifact) | GodotSharp glue |
|---|---|---|---|---|---|
| se 720p | 45.5% | 22.4% | 10.5% | 14.7% | 5.4% |
| se 180p | 45.8% | 23.3% | 13.0% | 11.8% | 4.6% |
| sol 720p | 53.8% | 24.0% | 14.2% | 4.1% | 2.1% |
| sol 180p | 45.9% | 23.9% | 11.0% | 12.5% | 4.9% |

Hot spots, as a share of main-thread managed samples:

- **Particle collision on the main thread.** se 720p: `ParticleSim.Update` reaches
  `TraceService.TraceUnlocked` from `FaithfulParticleBackend.Advance`, at **10.6%**. Of that, **11.8%** is
  `Buffer.BulkMoveWithWriteBarrier`. The JIT disassembly (`DOTNET_JitDisasm=TraceUnlocked`, .NET 10, full opt)
  shows where it comes from: one `CORINFO_HELP_BULK_WRITEBARRIER` call that copies **192 bytes** stack-to-stack.
  This is the `new BihSweptVisitor { … }` initializer copied into the address-exposed `visitor` local. The struct
  holds `SweepState`, which carries the `Entity` and `string` references, plus `TraceService`, `Brush[]` and
  `Brush`, so the JIT must use the GC-aware copy helper. On the particle worker thread, `TraceUnlocked` is 76% of
  samples.
- **`ParticleSimRunner.Join`.** The main thread waits on the particle worker for 1.2–5.7%.
- **Lock contention.**
  - `BoundedGateTracer.TryGate`: 2.8% se 720p, 4.4% se 180p, **8.1% sol 720p**, 2.5% sol 180p. On sol 720p it is
    reached from `PlayerGait.Step` (2.7%), `PlayerGait.Swing` (1.4%) and `ClientWorld.TickFrame` (3.7%). These
    are foot-IK and ground traces that queue for the server's simulation lock.
  - `CvarService.NoteMissing`: 1.5–2.6%. Every read of an unregistered cvar takes a lock. The callers are
    `FirstPersonView.ApplyBobbing` (1.2%), `NetGame.UpdateCamera`, `PortalRenderer.TickFrame`,
    `CrosshairPanel.ComputeShotType` and `BspPvsIndexWorld.ShouldUseFrustumCull`.
  - `DpCvars.Read`: 1.7–4.4%, from `DpSoundSystem.Spatialize`. It does ~60 cvar lookups a frame, and the
    `ExtraChannelVolume` lambda takes `lock (s_extraNames)` on every call.
  - `PlayerGround.Trace`: 0.9–1.2%.
- **Calls into Godot.**
  - `PlayerModel.PushBones` `godot_icall_3_1001` `(Rid, int, Transform3D*)`, one call per bone: 3.6% se,
    **8.7% sol 720p**, 6.3% sol 180p. `PlayerModel` is 19.4% inclusive on sol 720p.
  - `EntityNode.SyncFromEntity` `godot_icall_1_648` (transform set): 5.6–6.3%.
  - `ShowNamesLayer.UpdateTags` 2.1–2.4%, `DpText.Draw` 0.9–2.5%, `NativeWeaponFx` 2.2% on sol 180p,
    `RadarPanel.FlushPolyBatch` ~0.9%.
- **Other.** `FakeShadowRenderer.TickFrame` is 5.4–6.3% inclusive (3.9% self). `ClientWorld.TickFrame` is 55–65%
  inclusive.

The render thread's submit work (rcpu ≈ 0.29–0.41 ms) is all native, so EventPipe cannot break it down. A native
profile (WPR/ETW) needs an engine template built with symbols; the shipped template has none.

## 5. Recommendations (ranked by expected gain per effort)

Items 1, 3, 4, 5, 6, 7 and 10 were implemented on 2026-12-29, and item 8 was examined and dropped. Section 6 has the
results and corrects several of the expectations below.

1. **Build the trace visitor in place.** In `TraceService.TraceUnlocked`, assign `BihSweptVisitor` fields one by
   one into a `default` local, or keep one reusable visitor per `TraceService` and reset its scalar fields. That
   removes the 192-byte GC-aware copy on every trace, and particle traces call it thousands of times a frame.
   Moving `SweepState`'s two references (`Ent`, `HitTexture`) into hit indices resolved in `BuildResult` would
   make the struct reference-free and its copies plain `memcpy`s. Expected gain: up to ~5–10% of main-thread
   managed time on space-elevator. The sampling bias toward helpers means the real gain is likely below the 11.8%
   sample share. Low risk, because the change is mechanical and the collision tests (`DarkPlacesCollisionTests`
   and others) cover the behaviour.
2. **Take particle collision off the main thread on frames where the worker is idle.** se 720p runs
   `ParticleSim.Update` inline from `FaithfulParticleBackend.Advance`, and `Join` still costs up to 5.7% elsewhere.
   Hand the work to the worker earlier in the frame (kick it at frame start, join at `OnFramePreDraw`). This
   changes ordering, not results.
3. **Keep foot-IK and ground traces off the simulation lock.** `PlayerGait` and `PlayerGround` only need the
   static world. Route them through the `WorldOnly` static twin, or snapshot the entities they need once per
   frame. Expected gain: most of the 8.1% `TryGate` share on solarium, plus fewer 2 ms gate waits in tail frames.
4. **Cache `DpCvars.Read` by `CvarService.ChangeVersion`.** Re-read only when a cvar changed, and replace the
   locked name lookup with a lock-free one. Expected gain: 1.7–4.4%.
5. **Give `CvarService.NoteMissing` a lock-free fast path and register the missing cvars.** Use a
   `ConcurrentDictionary.TryAdd`, or a volatile "already seen" check before the lock. Register the bob, camera and
   crosshair cvars that `NoteMissing` reports. Expected gain: 1.5–2.6%, and the missing-cvar list doubles as a
   correctness check.
6. **Push all of a skeleton's bones in one call (engine patch).** Add a bulk
   `RenderingServer.skeleton_set_bone_transforms(rid, PackedFloat32Array)` under `tools/engine-patches/`, and call
   it once per skeleton instead of once per bone. Expected gain: up to the 3.6–8.7% `PushBones` share. This needs
   an engine rebuild and a lock bump. The API mapping is an inference: icall `3_1001` with `(Rid, int,
   Transform3D*)` looks like `skeleton_bone_set_transform`, and it should be confirmed in the GodotSharp
   bindings first.
7. **Skip unchanged transforms in `EntityNode.SyncFromEntity`.** Compare against the last value sent and skip the
   icall when nothing moved; static and idle entities dominate. Expected gain: part of the 5.6–6.3%.
8. **Spread the 72 Hz tick work to shrink the 1% tail.** Tick frames carry 1.5–2.7 ms of main-thread work against
   ~0.45 ms on other frames. Spread the non-urgent `cw.process` work (snapshot-derived rebuilds, effects spawns)
   over the following frames. This is the main lever for the ~300 FPS 1% low. Items 1, 3 and 5 also shorten tick
   frames.
9. **Leave the 12–13 canvas passes alone for now.** Merging them could save GPU time (CanvasItems is ~0.06 ms),
   but GPU time is not the limit on this hardware.
10. **Turn off autodemo recording in benchmark runs.** Runs record autodemos into the real profile
    (`%APPDATA%/Godot/app_userdata/VortexArena/demos/auto/`) even with `VORTEX_USERDIR` set. That adds
    disk and CPU overhead to every capture and clutters the profile. Pin `cl_autodemo 0` in `perf-run.ps1`,
    and/or honour `VORTEX_USERDIR` for demos.

## 6. What was implemented, and what it did (2026-12-29)

**Result.** Slow frames got faster on both maps. The 99th-percentile frame time fell by about a quarter on
space-elevator and by about a third on solarium. Mean FPS rose about 10% on space-elevator and did not change on
solarium.

| 1280x720, median of runs | runs | FPS | p50 ms | p95 ms | p99 ms | 1% low FPS |
|---|---|---|---|---|---|---|
| space-elevator, before | 4 | 682 | 1.27 | 2.62 | 3.83 | 206 |
| space-elevator, after | 4 | 748 | 1.25 | 2.19 | 2.87 | 268 |
| solarium, before | 3 | 475 | 1.91 | 3.69 | 6.25 | 132 |
| solarium, after | 3 | 472 | 2.05 | 3.18 | 4.06 | 183 |
| solarium, after, without the bulk-bone call | 3 | 477 | 2.02 | 3.10 | 3.85 | 193 |

Both builds come from `66249d3e` and use the same engine template, built with symbols and with the bulk-bone patch.
Runs were interleaved, about 26 s each, muted and on a hidden Windows desktop (`tools/lib/hidden-desktop.ps1`). The
matches are not deterministic, so single runs of one build differ by up to 30% on solarium. One of the three solarium
"after" runs came out at 334 FPS with the GPU clock down to 1,764 MHz; the other two gave 472 and 502. An earlier
solarium set, taken while the PC was in use, had a noisier mean and the same direction in the slow frames (p99 8.00 to
6.44 ms). FPS is lower than in section 2 because `main` has gained features since.

**What each change turned out to be worth**

- **Trace visitor (item 1).** The JIT now emits no GC-aware bulk copy in `TraceUnlocked`; it emitted one before.
- **Foot traces off the simulation lock (item 3).** Implemented as an exact test, not as a plain switch to the static
  world: `BoundedGateTracer.BrushModelNear` keeps the bounds of lifts, trains and doors, copied once a frame, and only
  a trace near one of them still takes the lock. Feet still plant on moving platforms.
- **Cvar locks (items 4 and 5).** `DpNative` was already gated by a version number on `main`, so less was left to
  gain than section 4 suggests. The missing cvars were not registered.
- **Bulk bones (item 6).** Works on an engine that has the patch: native stacks show one
  `skeleton_set_bone_transforms` call per skeleton, and a player looks the same either way. **It made no measurable
  difference on solarium** (last two rows of the table), so it is not a reason by itself to publish a new engine.
  No published template has it. It is recorded in `engine.lock.json` for vortex9, and until that is published every
  shipped build uses the per-bone path, which is the last row. `VORTEX_NO_BULK_BONES=1` forces that path.
- **Unchanged transforms (item 7).** `EntityNode.DriveSync` already skipped idle entities, so the gain is small.

**Item 8 was wrong, so nothing was deferred.** It blamed tick frames on `cw.process` rebuilding things. With the server
on the main thread (`--headless`, full client pipeline, 400 fps), `cw.process` costs almost the same on frames with
and without a simulation tick:

| ms per frame | no tick | tick | difference |
|---|---|---|---|
| `cw.process`, solarium | 0.700 | 0.815 | +0.115 |
| `cw.process`, space-elevator | 0.467 | 0.497 | +0.031 |
| network receive (`ng.poll`), solarium | 0.001 | 0.169 | +0.168 |
| network receive (`ng.poll`), space-elevator | 0.002 | 0.265 | +0.264 |
| server tick (own thread in a normal game), solarium | 0.029 | 3.051 | +3.022 |
| server tick (own thread in a normal game), space-elevator | 0.030 | 2.315 | +2.285 |

A capture of the normal game, with the server on its own thread, agrees: tick frames cost `cw.process` 0.084 ms more
on solarium (0.440 to 0.524) and 0.093 ms more on space-elevator (0.275 to 0.368).

The likely cause of the long `cw.process` frames in section 2 is waiting: a client trace that lands during a server
tick may wait up to 2 ms a frame for the lock (`BoundedGateTracer.FrameWaitBudgetMs`). Item 3 removes most of those
traces, which fits the better p99. Shorter server ticks would help the rest; bot goal rating (`bot.rate`) is the
largest single piece, at 0.4-0.9 ms a tick on average and 1.3-3.8 ms in the slowest 1% of frames. That work is
already spread out: `BotPopulation.RotateStrategyToken()` lets one bot re-rate its goals per tick, so what is left is
the cost of a single bot's rating.

**The render thread, natively.** The answer at the top of this document says the levers are on the main thread. A
native sample of solarium at 720p (12 s, 2,468 samples, template built with `debug_symbols=yes`) corrects that: the
main thread spent 84.8% of its time in `CommandQueueMT::push_and_sync`, waiting for the renderer. The mean is bound by
the render thread, and main-thread savings show up mainly in the slow frames. Inclusive shares of the render thread:

| share | where |
|---|---|
| 32.2% | `draw_viewports`: 3D cameras 21.1%, 2D canvas 9.8% |
| 30.3% | `swap_buffers`, of which recording the command graph (`RenderingDeviceGraph::end`) 21.1% |
| 10.0% | scene culling, `update_dirty_instances` |
| 7.1% | `_multimesh_set_buffer` |
| 4.3% | `VmaAllocator_T::CalculateStatistics` |
| 4.2% | `graphics-hook64.dll`, a capture overlay on this machine and not part of the game |

The 4.3% is avoidable. `RenderingServerDefault::_draw` calls `update_memory_info()` every frame, and that walks every
GPU allocation to refresh memory counters that nothing reads during play.

The sampler is a small stand-alone program that suspends its own child process and walks the stacks, so it needs no
administrator rights. It replaced the Windows Performance Recorder run that section 4 calls for.

**Seen once here, explained in section 7:** a load that never finished, and a run that never exited.

## 7. Engine follow-ups (2026-12-30)

Three patches now wait for the next engine template, vortex9: bulk bones (section 6) and the two below. All three are
in `tools/engine-patches/`. No published template has them, so shipped builds do not have them either.

**GPU memory total on request** (`godot-4.6.3-memory-total-on-request.patch`). Stock Godot walks every GPU allocation
once a frame to keep a total that nothing reads during play (the 4.3% above). The patch adds it up when it is read.

| 1280x720, median (range) | runs | FPS | mean ms | p99 ms |
|---|---|---|---|---|
| space-elevator, without | 6 | 672 (462-696) | 1.49 | 3.29 |
| space-elevator, with | 7 | 730 (590-886) | 1.37 | 2.93 |
| solarium, without | 8 | 460 (386-485) | 2.18 | 4.40 |
| solarium, with | 8 | 442 (365-568) | 2.27 | 4.51 |

Interleaved, muted, on a hidden desktop. Both builds have the bulk-bone patch; the "with" build also has the lock patch
below. The ranges overlap on both maps. Space-elevator probably gains a little; solarium shows no gain.

**Loading hang** (`godot-4.6.3-material-update-list-lock.patch`). This is Godot issue 125309: freeing a material took
it off the update list without the lock the other users take. The patch is an unchanged backport of the upstream fix,
PR 126394. No launch of either build repeated the error, in 30 short launches and 15 full-length runs with the patch
and 14 full-length runs without it. The hang was already too rare to provoke, so those runs show the patch does no
harm. That it cures the hang rests on the upstream analysis, which matches our log.

**Runs that never exit. Cause found, not fixed.** 4 of 30 launches on Windows stuck while quitting, all of them told to
quit 9 seconds in, while the map was still loading. Native stacks show two separate faults in how Godot stops its
worker threads. Both are in stock Godot and both are open upstream.

- **A frame asks for a shader pipeline too late** (issue 117064; three of the four). The render thread is itself a pool
  worker. `WorkerThreadPool::_post_tasks` blocks while the pool is detaching from the script languages, and the main
  thread waits for that same worker. In two launches it waited in `exit_languages_threads`, in one in the render sync
  just after it. Proposed upstream: call `RenderingServer::sync()` first (PR 126538, not merged).
- **Workers are never woken to report idle** (issue 126038; one of the four). If background shader compiles are still
  queued at quit, woken workers go back to sleep without reporting, and nothing wakes them once the queue is empty.

The same loop on Linux (6 cores, vortex8 template) exited cleanly 216 times out of 216. A draft fix for both compiles
but has not been run.

**Catharsis is slower than its checked-in baseline, and not because of these patches.** After loading, it ran at
407 and 530 FPS on the old engine and 618 and 619 on the new one, against 1,170 in the baseline of 2026-12-26. Both
allocate about 9.2 GB in a run against 1.9 GB. The game code changed in between. A likely cause, not
checked here, is `IdleWarmer` decoding unused Player Forge models in the background, which another session measured. The
baseline was captured in a visible window and these runs on a hidden desktop, which may explain part of the FPS gap but
not the allocations.

## Reproduction

The scratch tools are not checked in:

- `bench.ps1`: an unprofiled BenchCounter run with nvidia-smi logging and a client-rect check.
- `split.py`: the frame split and tail composition from the session CSV.
- `gpuprof.py`: averages `--gpu-profile` output.
- `epan`: the TraceEvent analyzer.

The raw outputs are under `_scratch/bench/`, which is gitignored: `*.txt`, `*_gpu.csv`, `*.nettrace` and
`ep_*.analysis.txt`. Profiled runs used `tools/perf-run.ps1` with `-Cvar "vid_fullscreen 0"` and the preset map.
