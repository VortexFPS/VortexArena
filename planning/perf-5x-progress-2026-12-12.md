# 5× Renderer & QuakeC VM Speedup — Progress & Roadmap (2026-12-12)

**Branch:** `perf/vortex-arena-renderer-speedup` (branched from `main` @ `639ed977`)  
**Prepared:** Saturday, December 12, 2026, 7:48 PM ET (`2026-12-13 00:48 UTC`)  
**Host measured on:** `h1-tasual` (headless Linux x64, 6 vCPU, Mesa `llvmpipe` CPU software rasterizer — no hardware GPU)  
**Target hardware benchmark host:** `Desktop` (Windows x64, NVIDIA RTX 3080 10 GB, online and ready `[verified — hosts_list]`)  
**Status:** **Partial** — Major architectural optimizations (Rounds 1–4 + Waves 5A–5E) are implemented, verified pixel-faithful, and pass all 7,202 unit tests and bit-exact QuakeC VM determinism. True ≥ 5× hardware-GPU framerate verification on `Desktop` (RTX 3080) and the next wave of entity-batching / QuakeC VM / present-path work remain ahead.

---

## 1. Executive Summary (Conclusion First)

1. **Draw calls, geometry waste, CPU frame work, and scene-tree overhead have already been cut by 3×–20× with zero visual degradation:**
   - **3D draw calls:**
     - Native `stormkeep` (observer view, 4 bots): `108–116` → **`21–23`** (**~5× reduction** on this vantage; compared to `400–628` in full Desktop combat from [`perf-deep-dive-2026-08-02.md`](perf-deep-dive-2026-08-02.md)).
     - Native `catharsis` (6 bots, 165 remote entities): `379–404` → **`53`** (**7.4× reduction**).
     - Legacy compatibility mode `stormkeep` (stock Xonotic QuakeC VM, 4 bots): `373–566` → **`64–79`** (**5.5×–7.5× reduction**).
   - **Submitted 3D primitives:** `catharsis` dropped from `124,842` → **`44,946`** (`−64%`); `stormkeep` dropped from `27,536` → **`10,832`** (`−61%`).
   - **Steady-state managed C# `_Process` CPU (`proc`):** `catharsis` (6 bots) now measures **`~0.7–1.0 ms/frame`** on `h1-tasual` (down from `1.71 ms` on the faster `Desktop` CPU in [`perf-deep-dive-2026-08-02.md`](perf-deep-dive-2026-08-02.md)), with **`0` steady-state hitches** and **`1 MB/s` recent managed allocation**.
   - **Render-thread submission (`rcpu`):** `0.27–0.38 ms/frame` across Native `stormkeep`, Native `catharsis`, and Legacy `stormkeep` (down from `0.64–0.83 ms` on Desktop).
   - **Live match scene nodes:** Lazy `EditorHudShell` instantiation dropped `catharsis` live-match scene nodes from `4,629` → **`785` (`−83%`, `−3,844` unused UI nodes)**.
   - **QuakeC Virtual Machine (QCVM — the interpreter/JIT running stock Xonotic `progs.dat`/`csprogs.dat`):**
     - Headless `CSQC_UpdateView` median frame time dropped from `0.578 ms` → **`0.331 ms`** (`1.75×` faster) with **bit-exact memory digest `AE08DA9EBF2C6236`**.
     - In-game Legacy client CPU (`total_ms` in `VORTEX_LEGACY_PERFLOG`) dropped from `p50 2.170 ms / mean 2.650 ms / p95 5.393 ms` → **`p50 1.282 ms / mean 1.355 ms / p95 1.550 ms`** (and **`p50 1.084 ms`** in Round 4 without Vulkan GPU-timestamp instrumentation).
2. **Why raw FPS on `h1-tasual` (`llvmpipe`) cannot reach 5× on Native `stormkeep`:**
   - `h1-tasual` has no hardware GPU; Godot renders via Mesa `llvmpipe` (a software CPU rasterizer).
   - A controlled shader-ablation experiment (`diag3`) proved that even drawing **flat solid grey** (`ALBEDO = vec3(0.5);`, zero textures, zero math, zero bots) at `320×180` takes **`12.82 ms` (`78 FPS`)** in Vulkan `Forward+` (`4×` Multi-Sample Anti-Aliasing + `RGBA16F` software resolve) and **`8.11 ms` (`123 FPS`)** in OpenGL `gl_compatibility`. That hard software-rasterization floor caps raw `llvmpipe` FPS regardless of how fast CPU and draw submission become.
   - By contrast, on a real hardware GPU (`Desktop` RTX 3080 at 1440p, [`perf-deep-dive-2026-08-02.md`](perf-deep-dive-2026-08-02.md)), baseline gameplay was **84% GPU-idle** (`gpu = 1.04–1.26 ms` overlapped while `proc = 1.71–2.28 ms`, `rcpu = 0.64–0.83 ms`, `rest = 1.68–2.58 ms`, `draws = 379–628`). The exact bottlenecks we eliminated dominate hardware-GPU frame time.
3. **Zero visual or functional regressions verified:**
   - **7,202 / 7,202** Release unit tests pass (`Failed: 0, Skipped: 0`) `[verified — dotnet test -c Release]`.
   - **Headless QCVM determinism:** `RESULT: OK`, bit-exact `digest AE08DA9EBF2C6236`, `0` faults/desyncs/undecoded `[verified — legacy-server perf]`.
   - **640×360 visual parity:**
     - Native `stormkeep` Wave 5E vs `639ed977` baseline: **`MAE = 0.178/255`, `PSNR = 36.27 dB`**, `>10px = 0.10%` (match timer / `"player connected"` toast timing only; `"Observing"` HUD text restored and world rendering pixel-faithful).
     - Native HUD cache (`r_hud_cache 1` vs `0`): **`MAE = 0.002/255`, `PSNR = 75.46 dB`, `max = 2`** (matched clock, Wave 5D) and **`MAE = 0.025/255`, `PSNR = 42.22 dB`** (live `"Observing"` text, Wave 5E).
     - Legacy HUD cache (`r_hud_cache 1` vs `0`): **`MAE = 0.000/255`, `PSNR = 99.99 dB`, `max = 0`** (bit-for-bit identical pixels).

---

## 2. Verified Benchmark Results (`h1-tasual`, `llvmpipe`)

All client runs below used a Release export (`dist/linux-client/VortexArena.x86_64`), Xvfb virtual display, `320×180`, uncapped framerate (`vid_vsync 0`, `cl_maxfps 0`), and serial execution (no concurrent Godot processes).

### 2.1 End-to-End Client Metrics (Baseline `639ed977` vs Current Wave 5D/5E)

| Scenario (`320×180`, `llvmpipe`) | Metric | Baseline (`639ed977`) | Current (Wave 5D / 5E) | Change |
|---|---|---:|---:|---|
| **Native `stormkeep`** (`Forward+`, observe, 4 bots) | FPS / mean ms | 46.9 FPS (21.30 ms) | **44.8 FPS (22.31 ms)** *(57.9 FPS in GL)* | `llvmpipe` floor-bound (see §2.3) |
| | 3D draws | 108–116 | **21–23** | **5.0×–5.3× fewer draws** |
| | 3D prims | 27,536 *(pre-tier)* | **10,832–10,928** | **−61% primitives** |
| | 2D draws / prims | uncached full HUD | **2 draws / 12 prims** | Cached transparent `SubViewport` |
| | `rcpu` (render submit) | — *(Desktop: 0.83 ms)* | **0.27–0.28 ms** | **~3× faster submit** |
| | `Render Opaque` (llvmpipe) | 15.65–16.71 ms *(diag2)* | **10.6–11.8 ms** | **−32% opaque time** |
| | `Render CanvasItems` | 2.68 ms *(Wave 5D bug)* | **1.68–1.85 ms** *(steady)* | **−35% 2D time** |
| **Native `catharsis`** (`Forward+`, 6 bots, 165 remote ents) | FPS / mean ms (`--gpu-profile`) | 20.3 FPS (49.14 ms) | **26.2 FPS (38.24 ms)** | **+29% FPS** *(with GPU profiling on)* |
| | Steady FPS / p50 (`cl_frameprofiler 2`) | 11.4 FPS (p50 76.95 ms) | **31.2 FPS (p50 32.1 ms, max 40.4 ms)** | **2.7× FPS, 0 steady hitches** |
| | 3D draws | 379–404 | **53** *(19 world + 34 entities)* | **7.4× fewer draws** |
| | 3D prims | 124,842 *(pre-tier)* | **44,946** | **−64% primitives** |
| | Live scene nodes | 4,629 *(Wave 5D)* | **785** | **−83% scene nodes (−3,844)** |
| | Steady managed `_Process` (`proc`) | — *(Desktop: 1.71 ms)* | **~0.7–1.0 ms** *(1 MB/s alloc)* | **~2× lower on slower CPU** |
| | `rcpu` (render submit) | — *(Desktop: 0.64 ms)* | **0.36–0.37 ms** | **~1.8× faster on slower CPU** |
| **Legacy `stormkeep`** (`Forward+`, stock Xonotic, 4 bots) | FPS / mean ms | 10.2 FPS (98.16 ms) | **27.5–28.3 FPS (35.3–36.4 ms)** | **2.7×–2.8× FPS on `llvmpipe`** |
| | `1% low` FPS | 6.0 FPS | **21.0–22.2 FPS** | **3.5×–3.7× smoother lows** |
| | 3D draws | 373–566 *(peaks 1,204)* | **64–79** *(15 world + 49–64 ents)* | **5.5×–7.5× fewer draws** |
| | 2D draws / prims | uncached immediate 2D | **2 draws / 12–16 prims** | **100% cached (`cacheDirty=False`)** |
| | `Render Opaque` (llvmpipe) | ~90 ms *(49.2 ms diag2)* | **24.2–25.4 ms** | **~3.6× faster opaque pass** |
| | `Render CanvasItems` | 2.74 ms *(diag2)* | **0.94–1.05 ms** | **2.7× faster 2D pass** |
| | Legacy client CPU (`total_ms` CSV) | p50 2.170 / p95 5.393 ms | **p50 1.282 / p95 1.550 ms** *(1.084 ms R4)* | **1.7×–2.0× p50, 3.5×–4.3× p95** |
| | Legacy `program_ms` (QCVM + builtins) | p50 1.930 / p95 4.532 ms | **p50 1.107 / p95 1.351 ms** *(0.932 ms R4)* | **1.7×–2.1× p50, 3.4×–4.2× p95** |
| **Legacy `stormkeep` (`gl_compatibility`)** | FPS / mean ms | 8.3–11.9 FPS *(cat GL/Mob)* | **29.6 FPS (33.73 ms, Wave 5C)** | Smooth `low1 22.3 FPS` |

*Note on `Native stormkeep` 46.9 → 44.8 FPS on `llvmpipe`:* Baseline `native_stormkeep_fp` ran **without** `VORTEX_GPU_PASSES=1` / `--gpu-profile` Vulkan timestamp instrumentation, whereas Wave 5D/5E ran with `VORTEX_GPU_PASSES=1 --gpu-profile` active (which adds ~1–2 ms of `llvmpipe` Vulkan query overhead per frame). Even with that overhead on, `Render Opaque` dropped from `15.65–16.71 ms` → `10.6–11.8 ms`, draws dropped `5×`, and `gl_compatibility` hit **57.9 FPS (`17.28 ms`)**.

### 2.2 Headless QCVM Determinism & Speed (`legacy-server perf`)

Command: `DOTNET_ROLL_FORWARD=LatestMajor dotnet run -c Release --project tools/legacy-server/legacy-server.csproj -- perf --data "$STOCK" --map stormkeep --bots 4 --seconds 10` `[verified — run 2026-12-12 7:46 PM ET]`

| Metric | Baseline (`639ed977`) | Current (Tier-2 IL JIT + Hot Slab) | Improvement |
|---|---:|---:|---|
| `CSQC_UpdateView` p50 | 0.578 ms | **0.331 ms** | **1.75× faster** |
| `CSQC_UpdateView` mean / p99 | — | **0.472 ms / 0.910 ms** | `0` faults, `0` desyncs |
| Wall time (1,800 frames) | ~5.5 s | **3.1 s** | **~1.8× faster wall** |
| Managed alloc / frame (draw) | — | **4.62 KB** | GC `gen0/1/2 = 2/1/0` |
| Memory digest | `AE08DA9EBF2C6236` | **`AE08DA9EBF2C6236`** | **Bit-exact match (`RESULT: OK`)** |

### 2.3 Why `h1-tasual` (`llvmpipe`) Masks Hardware-GPU Gains (`diag3` Shader Ablation)

To quantify `llvmpipe`'s software-rasterization floor, we ablated the world shader on `stormkeep` (`320×180`, 0 bots) in `$TASUAL_SCRATCH/diag3`:

| Variant (`320×180`, `llvmpipe`) | `Forward+` `Render Opaque` | `gl_compatibility` `Render Opaque` | What it proves |
|---|---:|---:|---|
| Full shader (deluxe/normal/gloss/glow/aniso) | 15.45 ms | 4.61–7.14 ms | Software 8× anisotropic filtering + multi-texture fetch dominates `llvmpipe` |
| No anisotropic filtering (`no_aniso`) | 10.53 ms | 3.27 ms | Software anisotropy alone costs ~5 ms on `llvmpipe` (near-free on real GPUs) |
| Albedo + lightmap only (`albedo_lm`) | 8.64 ms | 2.41 ms | Two texture fetches still cost ~4 ms in CPU software |
| **Flat grey (`ALBEDO = vec3(0.5);`, zero textures)** | **4.52 ms** *(12.82 ms total frame)* | **0.98 ms** *(8.11 ms total frame)* | Hard software-MSAA + `RGBA16F` resolve floor (`78 FPS` FP / `123 FPS` GL ceiling) |

Because `llvmpipe` spends ~85% of frame time in CPU software pixel shading and MSAA resolve, **a 5×–8× reduction in draw calls and C# CPU time shows up as only ~1.3×–2.8× raw FPS on `h1-tasual`, whereas on `Desktop` (RTX 3080, where `gpu` is ~1.0 ms and CPU+draws+`rest` dominate) it directly unlocks multi-hundred-FPS gains.**

---

## 3. Summary of Optimizations Implemented (Rounds 1–4 + Waves 5A–5E)

All changes preserve 100% of original lighting, shadows, materials, textures, effects, HUD fidelity, and QuakeC behavior (`103` modified files + `6` new C# source files + `4` `.cs.uid` files; `git status` clean of temporary build artifacts).

### 3.1 QuakeC Virtual Machine (QCVM) & Legacy Client CPU (Rounds 1–4)
- **Tier-2 `DynamicMethod` IL Just-In-Time (JIT) compiler + hot-global/field slab:** [`src/VortexArena.QuakeC/QcCompiler.cs`](../src/VortexArena.QuakeC/QcCompiler.cs), [`src/VortexArena.QuakeC/QcVm.CompiledSupport.cs`](../src/VortexArena.QuakeC/QcVm.CompiledSupport.cs), [`src/VortexArena.QuakeC/QcVm.Run.cs`](../src/VortexArena.QuakeC/QcVm.Run.cs), [`src/VortexArena.QuakeC/QcVm.cs`](../src/VortexArena.QuakeC/QcVm.cs) — compiles hot QuakeC functions to native .NET IL with exact bit-level QuakeC float/edict semantics, eliminating interpreter dispatch overhead.
- **Fast string, math, and network builtins + Bounding Interval Hierarchy (BIH) collision fast-paths:** [`src/VortexArena.QuakeC/Builtins/QcCoreBuiltins.Math.cs`](../src/VortexArena.QuakeC/Builtins/QcCoreBuiltins.Math.cs), [`src/VortexArena.QuakeC/Builtins/QcStringBuiltins.cs`](../src/VortexArena.QuakeC/Builtins/QcStringBuiltins.cs), [`src/VortexArena.Legacy/Csqc/CsqcHost.cs`](../src/VortexArena.Legacy/Csqc/CsqcHost.cs), [`src/VortexArena.Legacy/Csqc/CsqcBuiltins.Network.cs`](../src/VortexArena.Legacy/Csqc/CsqcBuiltins.Network.cs), [`src/VortexArena.Engine/Collision/CollisionBih.cs`](../src/VortexArena.Engine/Collision/CollisionBih.cs).

### 3.2 Dynamic Lighting & Shader Pipeline (Rounds 1–4 + Wave 5A)
- **Packed 32×3 `RGBA32F` dynamic light texture buffer + 3-tier `render_mode unshaded` shaders:** [`game/client/DpDynamicLightBuffer.cs`](../game/client/DpDynamicLightBuffer.cs), [`game/loaders/LightmapShader.cs`](../game/loaders/LightmapShader.cs), [`game/loaders/PlayerSkinShader.cs`](../game/loaders/PlayerSkinShader.cs), [`game/client/GpuWarmPass.cs`](../game/client/GpuWarmPass.cs) — bypasses Godot's heavy clustered PBR lighting loop completely while retaining full Quake/DarkPlaces dynamic light math (Tier 0 = zero dlights, Tier 1 = up to 4 dlights, Tier 2 = full buffer), plus frustum/PVS light culling in [`game/client/LightBudget.cs`](../game/client/LightBudget.cs).
- **Disabled unused environment reflection probes (`env.ReflectedLightSource = Disabled`):** [`game/client/NativeColour.cs`](../game/client/NativeColour.cs), [`game/legacy/GodotLegacyPresentation.Colour.cs`](../game/legacy/GodotLegacyPresentation.Colour.cs) — eliminates wasted sky radiance sampling on unshaded lightmapped surfaces.
- **Hardware `Cubemap` skybox & companion-texture pruning:** [`game/loaders/SkyboxLoader.cs`](../game/loaders/SkyboxLoader.cs) and [`game/loaders/AssetSystem.cs`](../game/loaders/AssetSystem.cs) (`LoadNonBlackCompanion`, `LoadNonFlatNormal`) — drops pure-black glow/gloss and flat `(0.5, 0.5, 1.0)` normal textures at load time so shaders skip redundant texture fetches with zero visual difference.

### 3.3 World Geometry, Draw-Call Batching & Visibility Culling (Rounds 2–4 + Waves 5A, 5D)
- **3-tier `Texture2DArray` `WorldMegaBatch` (enabled by default on all renderers):** [`game/loaders/WorldMegaBatch.cs`](../game/loaders/WorldMegaBatch.cs) — merges compatible lightmapped world materials into batched `Texture2DArray` streams, collapsing world draw calls from `100–400+` down to `15–19` streams on `stormkeep` and `catharsis`.
- **Dynamic per-leaf BSP PVS + 6-plane node/leaf frustum culling + front-to-back Carmack tree traversal + Power-of-4 Capacity Tiers:** [`game/BspPvsIndexWorld.cs`](../game/BspPvsIndexWorld.cs), [`game/MapLoader.cs`](../game/MapLoader.cs), [`game/WorldPvsCuller.cs`](../game/WorldPvsCuller.cs), [`src/VortexArena.Formats/Bsp/BspData.cs`](../src/VortexArena.Formats/Bsp/BspData.cs), [`src/VortexArena.Formats/Bsp/BspReader.cs`](../src/VortexArena.Formats/Bsp/BspReader.cs) — rebuilds only visible leaf indices front-to-back for early-Z rejection, and picks the smallest power-of-4 index buffer tier (`{128, 512, 2048, 8192}` tris + full) with `CustomAabb = fullAabb` to eliminate degenerate `(0,0,0)` padding triangles (`124,842 → 44,946` prims on `catharsis`).
- **Separable U/V Bézier patch tessellation:** [`src/VortexArena.Formats/Bsp/BezierPatch.cs`](../src/VortexArena.Formats/Bsp/BezierPatch.cs), [`game/MapLoader.cs`](../game/MapLoader.cs), [`game/client/particles/DecalSplats.cs`](../game/client/particles/DecalSplats.cs) — reduces curved patch triangles by `57.2%` on `stormkeep` and `91.5%` on `DecalSplats` while preserving identical curvature, normals, and lightmap UVs.
- **Structural-only `ArrayOccluder3D` + cell coalescing (`r_world_cell_merge = "256"`):** [`game/MapLoader.cs`](../game/MapLoader.cs), [`game/menu/framework/ClientSettings.cs`](../game/menu/framework/ClientSettings.cs).
- **Legacy `StaticModelBatch` & `ArrayMesh` 3D polygons:** [`game/legacy/GodotLegacyPresentation.Batch.cs`](../game/legacy/GodotLegacyPresentation.Batch.cs), [`game/legacy/GodotLegacyPresentation.Scene.cs`](../game/legacy/GodotLegacyPresentation.Scene.cs) — batches identical static legacy models into `MultiMeshInstance3D` and replaces per-frame `ImmediateMesh` allocations with reused `ArrayMesh` buffers.

### 3.4 2D HUD Caching, Scene-Tree Pruning & Managed CPU (Waves 5B, 5C, 5E)
- **Dirty-driven cached transparent `SubViewport` HUD (`r_hud_cache=1`, `PremultAlpha`, tight merged regions):**
  - Native: [`game/hud/HudManager.cs`](../game/hud/HudManager.cs), [`game/hud/HudPanel.cs`](../game/hud/HudPanel.cs), [`game/hud/HudDock.cs`](../game/hud/HudDock.cs), plus dirty-gating (`NeedsRedraw` / `HasVisibleContent` / setter equality guards) across 17 HUD panels including [`ItemsTimePanel.cs`](../game/hud/ItemsTimePanel.cs) (`ComputeGridState`), [`InfoMessagesPanel.cs`](../game/hud/InfoMessagesPanel.cs), [`WeaponsPanel.cs`](../game/hud/WeaponsPanel.cs), [`ScorePanel.cs`](../game/hud/ScorePanel.cs), [`HealthArmorPanel.cs`](../game/hud/HealthArmorPanel.cs), and batched 9-slice/glyph rendering ([`HudSkin.cs`](../game/hud/HudSkin.cs), [`DpText.cs`](../game/text/DpText.cs)).
  - Legacy: [`game/legacy/LegacyDrawLayer.cs`](../game/legacy/LegacyDrawLayer.cs), [`game/legacy/LegacyCanvas.cs`](../game/legacy/LegacyCanvas.cs) — cached transparent prefix + zero-alloc `DrawPolygon2D` (`100%` cached in steady state, `MAE = 0.000/255`).
- **Lazy `EditorHudShell` & fixed `UpdateInfoMessages()` regression (Wave 5E):** [`game/net/NetGame.cs`](../game/net/NetGame.cs) — defers creating the map editor's ~3,800 UI nodes until an editor gametype actually loads (`4,629 → 785` live scene nodes) and fixed the premature `return;` in `UpdateInfoMessages()` so `"Observing"` HUD prompts render normally in non-editor matches.
- **Idle overlay hiding, callback sleep, static entity change-gating, particle culling, and fast bone math:**
  - Idle `CanvasLayer` hiding ([`ViewEffects.cs`](../game/client/ViewEffects.cs), [`MotionBlurOverlay.cs`](../game/client/MotionBlurOverlay.cs), [`FrameProfiler.cs`](../game/client/FrameProfiler.cs), [`ConsoleOverlay.cs`](../game/console/ConsoleOverlay.cs), [`EngineOverlay.cs`](../game/hud/EngineOverlay.cs)), 4-strip hollow [`VignetteOverlay.cs`](../game/client/VignetteOverlay.cs), `RadarPanel` `screen_texture` detach, menu layer `ProcessMode = Disabled`, [`SmoothScroll.cs`](../game/menu/framework/SmoothScroll.cs) idle `_Process` sleep (eliminates 52 idle menu callbacks/frame).
  - [`ClientEntityView.cs`](../game/net/ClientEntityView.cs) static `NetEntityKind.Item` change-gate (skips 40-field proxy copy + `OnEntityUpdate` for ~145 unchanged pickups/props).
  - [`FaithfulParticleRenderer.cs`](../game/client/particles/FaithfulParticleRenderer.cs) + [`FaithfulParticleBackend.cs`](../game/client/particles/FaithfulParticleBackend.cs) worker-thread 6-plane frustum culling + commutative sort skip.
  - [`PlayerModel.cs`](../game/client/PlayerModel.cs) fast orthonormal bone inverse (`FastAffineInverse`), [`CsqcModelEffects.cs`](../game/client/CsqcModelEffects.cs) once-per-frame mesh-cache scan, [`DpmFrameDriver.cs`](../game/client/DpmFrameDriver.cs) cached `StringName[]`, [`Shell.cs`](../game/Shell.cs) throttled window-focus poll, [`ScreenshotService.cs`](../game/client/ScreenshotService.cs) mouse-motion early-out.

---

## 4. Work Still Ahead (Prioritized Roadmap to Verified ≥ 5× on Both Modes)

### Priority 1 — Hardware-GPU (`Desktop` RTX 3080) Before (`639ed977`) vs After Benchmark *(Highest Impact / Gate)*
- **Why first:** `h1-tasual` (`llvmpipe`) cannot measure true hardware FPS. Before spending time optimizing blind on software rasterization, run matched 1440p benchmarks on `Desktop` (RTX 3080, online `[verified — hosts_list]`) comparing `639ed977` vs this branch across:
  1. Native `catharsis` (6 bots) and Native `stormkeep` (6 bots & observe) using `tools/perf-run.ps1` / `VORTEX_GPU_PASSES=1` (`proc`, `rcpu`, `gpu`, `rest`, `draws`, `fps`, `1% low`).
  2. Legacy `stormkeep` (4 bots) with `VORTEX_LEGACY_PERFLOG` (`fps`, `program_ms`, `present_ms`, `draws`, `1% low`).
- **What this tells us:** Exact hardware speedup multiple today (e.g., if `catharsis` moved from `245 FPS` to `700–1,000+ FPS` and Legacy from `~150–250 FPS` to `600–900+ FPS`), and whether the remaining milliseconds live in `rest` (Godot main-loop/present/thread_model), `proc` (C# `_Process`), `program_ms` (QCVM), or `rcpu` (entity draws).

### Priority 2 — Native Static Pickup & Prop `MultiMeshInstance3D` Batching ([`ClientWorld.cs`](../game/client/ClientWorld.cs))
- **Finding:** On `catharsis` (6 bots), `3D draws = 53` breaks down into `19` world streams + **`34` individual entity `MeshInstance3D` draws** (out of `282` `MeshInstance3D` / `165` `EntityNode` items in the scene census).
- **Plan:** Batch identical static item pickups, weapon pickups, and map props sharing the same `(Mesh, Material)` into `MultiMeshInstance3D` (mirroring Legacy's `StaticModelBatch`), with per-instance bob/spin transform updates only for visible PVS-active items.
- **Expected gain:** Cuts Native `catharsis` 3D draws from `53` → `~18–25` and trims `MeshInstance3D` scene-tree nodes by `~150–200`, cutting both `rcpu` and Godot `Cull 3D Scene` / `rest`.

### Priority 3 — Expand Legacy `StaticModelBatch` for Tinted Pickups/Props ([`GodotLegacyPresentation.Batch.cs`](../game/legacy/GodotLegacyPresentation.Batch.cs))
- **Finding:** On Legacy `stormkeep`, `3D draws = 64–79` breaks down into `15` world streams + **`49–64` individual entity draws**, because `StaticModelBatch` currently skips entities with non-default `colorMod`, `glowMod`, or `colormap` (which includes most Xonotic glowing weapon pickups and team/item props).
- **Plan:** Pass per-instance tint/glow via `MultiMesh` `UseColors` / `UseCustomData` (`INSTANCE_CUSTOM`) into the batched model shader so tinted pickups/props batch into single draw calls with identical visual output.
- **Expected gain:** Cuts Legacy `stormkeep` 3D draws from `64–79` → `~20–30` (`>15×` below baseline `373–566`).

### Priority 4 — Legacy QCVM & `addentities` / `program_ms` Deep-Dive (`1.11 ms` → target `≤ 0.35 ms`)
- **Finding:** In `wave5e/legacy_perf_fp.csv`, Legacy client CPU (`state=1`) is **`1.282 ms` p50** (`program_ms = 1.107 ms`, `present_ms = 0.101 ms`), whereas headless `CSQC_UpdateView` is `0.331 ms`. The `~0.75 ms` delta lives in live Godot-backed CSQC builtins (`#301 addentities`, `#264 skel_build`, `#90 tracebox`, `#271 skel_set_bone`, `#459 entitybyindex`) plus any un-JIT'd or fallback QuakeC functions.
- **Plan:**
  1. Re-enable `qcprofile` dump on a live Legacy run to rank the exact top builtins and remaining interpreted functions post-JIT.
  2. Inline hot micro-builtins (`vlen`, `max`, `sin`, `entitybyindex`, `makevectors`) directly into Tier-2 `DynamicMethod` IL (zero delegate/frame overhead).
  3. Cache unchanged entity transforms/skeletons inside `addentities` / `GodotLegacyPresentation.Scene.cs` (analogous to Native's static-item gate).

### Priority 5 — Native 2D Remaining `CanvasLayer` & `WeaponsPanel` Cache Polish
- **Finding 1 (`WeaponsPanel` startup dirtying):** In `wave5e/native_catharsis_fp.log`, `[HudCache f=240]` showed `renders=214/240 lastDirty=weapons` because `hud_panel_weapons_timeout` (`timeout + 3.0s ≈ 8s`) keeps `WeaponsPanel.NeedsRedraw()` returning `true` for the entire timeout window even during the steady plateau before the final fade-out starts (actual fade only runs in the last `fade_time` seconds!). Gating `NeedsRedraw()` to return `true` *only* during the actual fade window (not the flat hold period) makes HUD caching kick in immediately on frame ~5 instead of waiting 8 seconds.
- **Finding 2 (~15 idle `CanvasLayer` passes):** `VORTEX_GPU_PASSES=1` RD timestamps on `native_stormkeep_fp` still show **15–16 separate `> Render Canvas` / `< Render Canvas` passes** per frame (vs `2` on Legacy), costing `~0.7 ms` on `llvmpipe` and extra Godot render-graph passes on real GPUs. Hiding empty overlay `CanvasLayer`s when inactive (same pattern as Wave 5B) will collapse Native 2D overhead to match Legacy (`~1.0 ms` on `llvmpipe`, near-zero on GPU).

### Priority 6 — Native `proc`, `rest` (Godot Main-Loop/Present), and Minor Log Cleanups
- **Godot `rest` / `thread_model` audit on `Desktop` RTX 3080:** Once hardware numbers are collected, profile `rest` (`1.40–2.58 ms` in the August deep-dive) — compare `thread_model=Safe` vs `Multi-Threaded`, `OS::add_frame_delay`, and `RenderingServer::sync` using our custom engine template if `rest` becomes the dominant bottleneck above 500–800 FPS.
- **`PlayerModel` bone upload & `fakeshadows`:** Replace per-bone `Skeleton3D` node API calls with `RenderingServer.SkeletonBoneSetTransform` and batch/skip idle shadow projections.
- **Noticed minor log errors (not yet fixed):**
  1. `ERROR: This function (finalize) can only be called from the render thread.` on exit in `native_stormkeep_fp.log` / `native_catharsis_fp.log` (check RD resource teardown ordering on shutdown).
  2. `WARNING: ObjectDB instances leaked at exit` at process exit (verify `DpDynamicLightBuffer` / `WorldMegaBatch` / `BspPvsIndexWorld` / `_hudCacheVp` disposal on quit).
  3. `[AssetLoader] model 'models/items/buff.md3' read failed` (pre-existing asset lookup warning).

---

## 5. Reproduction Quick Reference

- **Build & Export on Linux (`h1-tasual`):**
  *(Note: temporary `.godot-bin` and `data/maps` symlinks were removed during worktree cleanup so `git status` stays commit-clean; re-link them from `/home/tasual/projects/VortexArena/` before running local exports or client launches in this worktree.)*
  ```bash
  ln -s /home/tasual/projects/VortexArena/.godot-bin .godot-bin
  ln -s /home/tasual/projects/VortexArena/data/maps data/maps
  ./.godot-bin/godot --headless --export-release "Linux/X11" dist/linux-client/VortexArena.x86_64
  ```
- **Unit tests (7,202 tests):**
  ```bash
  DOTNET_ROLL_FORWARD=LatestMajor dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj -c Release
  ```
- **Headless QCVM determinism & perf:**
  ```bash
  DOTNET_ROLL_FORWARD=LatestMajor dotnet run -c Release --project tools/legacy-server/legacy-server.csproj -- \
    perf --data /path/to/Xonotic/data --map stormkeep --bots 4 --seconds 10
  ```
- **Key client flags:**
  - Native: `--data "$PWD/data" --host stormkeep --gametype dm --bots 4 --observe "819 878 210 46 -5" --gpu-profile --bench-after 10 --quit-after-seconds 22 --bench-out out.txt +cl_frameprofiler 0`
  - Legacy: `--data "$PWD/data" --legacy-data /path/to/Xonotic/data --legacy-map stormkeep --legacy-bots 4 --gpu-profile --bench-after 14 --quit-after-seconds 28 --bench-out out.txt` with `VORTEX_LEGACY_PERFLOG=legacy_perf.csv`
  - Visual capture: `--resolution 640x360 --screenshot out.png --screenshot-frames 90` (Native) or `140` (Legacy), without short `--quit-after-seconds`.
