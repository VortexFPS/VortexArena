# Phase 4a Audit — WebGL 2 Compatibility Rendering & Single-Threaded Main-Thread Slicing

**Date:** 2026-12-24  
**Base commit:** `origin/main` (`17c03483459f0d6f5e09a564e8c215c2105e9ac4`)  
**Companion ADR / Tracker:** [ADR-0021](../decisions/ADR-0021-browser-platform.md) · [web-port-2026-11-19.md](../web-port-2026-11-19.md)

This audit replaces the Phase 0 lexical counts in `web-port-2026-11-19.md` with a code-verified inventory of every rendering backend dependency, shader compatibility issue, OS thread/parallelism site, and native interop boundary that must be handled for single-threaded `.NET 10 browser-wasm` + Godot WebGL 2 Compatibility (`gl_compatibility`).

---

## 1. Vortex Transport Seam (Implemented in Phase 4a)

The `NetTransport.Client` / `NetTransport.Server` seam is now factored behind pure-C# interfaces in `src/VortexArena.Net/Transport/`:

- `INetTransport`, `INetServerTransport`, `INetClientTransport` (`src/VortexArena.Net/Transport/INetTransport.cs`)
- `CompositeServerTransport` (`src/VortexArena.Net/Transport/CompositeServerTransport.cs`): feeds ENet + WebRTC (+ local loopback) into one authoritative `ServerNet` with bijective, collision-free peer IDs, retirement cooldown (no immediate ID reuse), shared `MaxClients` enforcement, zero-copy `ReadOnlySpan<byte>` forwarding, and idle-backend skipping on `Broadcast`/`Flush`.
- `WebRtcSignalingProtocol.cs` + `WebRtcTransport.cs`: source-generated (`WebRtcSignalingJsonContext`, trim-safe for `browser-wasm`) HTTPS SDP/ICE signaling and browser master-list DTOs, `WebRtcClientTransport` and `WebRtcServerTransport` using two negotiated binary channels (`vortex-reliable` id 0 ordered; `vortex-unreliable` id 1 unordered, `maxRetransmits = 0`), and `ClientTransportConnector` for direct/fallback/reconnect/no-WebRTC paths.
- `game/net/NetTransport.cs`, `game/net/GodotWebRtcAdapter.cs`, `game/net/ServerNet.cs` (`StartHybrid`), `game/net/ClientNet.cs` (`ConnectWithTransportFactory`, transport-agnostic `Reconnect()`): desktop ENet and UDP master discovery (`MasterServerLink`, `ServerBrowserLink`) remain byte-identical and zero-overhead when WebRTC is absent.
- Automated coverage: `tests/VortexArena.Tests/NetTransportSeamTests.cs`.

---

## 2. RenderingDevice & GPU Compute Inventory

Every `RenderingDevice` / `CallOnRenderThread` reference in `game/` was inspected to distinguish true backend dependencies from comments:

| File & Line | Actual Dependency | WebGL 2 Compatibility Status | Action Required |
| --- | --- | --- | --- |
| `game/client/ModelAnimator.cs:141` | **Comment only** (explains main-thread `ArrayMesh` disposal). `cl_gpu_morph 1` (`:678-745`) uses `CUSTOM0`/`CUSTOM1` `RgbaFloat` vertex attributes; default is `cl_gpu_morph 0` (CPU lerp). | **Safe (CPU default)**; GPU morph uses WebGL 2 core vertex attributes (16+ guaranteed), needs rendered frame check. | None for default; visually verify `cl_gpu_morph 1` on WebGL 2 in Phase 4c/5. |
| `game/client/SharedMeshCache.cs:12` | **Comment only** (explains static prop `MeshInstance3D` sharing). | **Safe** — pure main-thread `MeshInstance3D` / `ArrayMesh` sharing. | None. |
| `game/atmosphere/SkyBaker.cs:43,57,210-386` | `RenderingServer.CreateLocalRenderingDevice()` + GLSL compute shaders (`StorageBit`, 3D noise texture). | **Gracefully degraded**: `TryCreate()` already returns `null` when `CreateLocalRenderingDevice()` returns `null`. | Keep shipped/cached skybox cubemaps for web; do not spawn `SkyWorker` thread (see §4). |
| `game/atmosphere/SkyUpload.cs:37-187` | `RenderingServer.GetRenderingDevice()` + `TextureCubemapRD` + `CallOnRenderThread`. | **Gracefully degraded**: `Load` constructor checks `GetRenderingDevice() is null` and falls back to `Cubemap.CreateFromImagesKept` (`Whole()`). | Call `Whole()` on main thread on web without spawning `SkyWorker` thread. |
| `game/client/DisplayFramebuffer.cs:37-54,91` | Uses `RenderingServer.GetCurrentRenderingMethod()` (avoids `GetRenderingDevice()`). | **Already Compatibility-aware**: `NeedsInverseOutputTable` returns `false` on `gl_compatibility` (skips `Image.Format.Rgbf` LUT). | Verify legacy display-space rendering visually under WebGL 2. |
| `game/client/FrameProfiler.cs:427-430` | `RenderingServer.CallOnRenderThread` → `GetRenderingDevice()` for optional `VORTEX_GPU_PASSES` timestamps. | **Safe**: guards `if (rd is null) return;` and only runs when env var enabled. | Disable `VORTEX_GPU_PASSES` RD timestamp path on web. |
| `game/loaders/AssetSystem.cs:117` | `SupportsParallelTextureUploads = DisplayServer.GetName() != "headless" \|\| GetRenderingDevice() is not null;` | **BUG on WebGL 2 / browser-wasm**: `DisplayServer.GetName()` is `"web"` (not `"headless"`), evaluating `true` even though Compatibility has no `RenderingDevice` and `browser-wasm` is single-threaded. | **Phase 4c fix:** return `false` when `OperatingSystem.IsBrowser()` or `RenderingServer.GetCurrentRenderingMethod() == "gl_compatibility"`. |
| `game/loaders/AssetSystem.cs:2328-2372,2644-2709` | `ProbeEncoder` / `MaybeCompress` (`Image.CompressMode.S3Tc` / `Bptc` via Betsy/etcpak/cvtt). | **Incompatible / Slow on WebGL 2**: Betsy requires a `RenderingDevice`; CPU `etcpak`/`cvtt` stalls single-threaded wasm; many WebGL 2 GPUs (especially macOS/mobile) lack `EXT_texture_compression_bptc`. | **Phase 4c fix:** default `gl_texturecompression 0` on browser (or stream pre-compressed textures matched to detected WebGL extensions); disable runtime `ProbeEncoder` and DDS disk saves on browser. |

---

## 3. WebGL 2 Compatibility Rendering Audit

### 3.1 Critical Bug: Reversed-Z vs OpenGL `[-1, 1]` Depth Reconstruction (5 Shaders)

Godot 4.3+ Forward+/Mobile (Vulkan/Metal/D3D12) uses **reversed-Z `[0, 1]`** clip space (`far = 0.0`, `near = 1.0`, NDC `z = depth`). Godot **Compatibility (OpenGL 3 / WebGL 2)** uses **standard OpenGL `[-1, 1]`** clip space (`near = 0.0`, `far = 1.0`, NDC `z = depth * 2.0 - 1.0`).

All five `hint_depth_texture` shaders currently hardcode Vulkan reversed-Z assumptions and will reconstruct corrupted world/view positions or discard geometry on WebGL 2:

| Shader File & Lines | Vulkan-Only Assumption Found | Phase 4c Fix (`#if CURRENT_RENDERER == RENDERER_COMPATIBILITY`) |
| --- | --- | --- |
| `game/atmosphere/shaders/weather_fog.glsl.inc:19-26` | `vec4(SCREEN_UV * 2.0 - 1.0, max(depth, 1e-7), 1.0)` and `if (depth <= 0.0) dist = 6000.0;` | In Compatibility: `ndc_z = depth * 2.0 - 1.0`, sky check is `depth >= 0.999999`, and vertex `POSITION = vec4(VERTEX.xy, 0.0, 1.0)`. |
| `game/atmosphere/shaders/weather_ground.glsl.inc:21,44,47,140-156` | `if (depth <= 0.0) discard;`, `#define AT(uv, z) (to_world * vec4((uv) * 2.0 - 1.0, z, 1.0))`, and SSR `if (z > 0.0 && ...)` | In Compatibility: `if (depth >= 0.999999) discard;`, map `z` to `z * 2.0 - 1.0` in `AT()` and SSR loop, check `z < 0.999999`. |
| `game/decor/DecorRenderer.Air.cs:41-42` | `INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2. - 1., z, 1.)` | In Compatibility: pass `z * 2.0 - 1.0`. |
| `game/decor/DecorRenderer.Obscurance.cs:18,22` | `POSITION = vec4(VERTEX.xy, 1., 1.)` and `inv * vec4(uv * 2. - 1., d, 1.)` | In Compatibility: `POSITION = vec4(VERTEX.xy, 0., 1.)` and `inv * vec4(uv * 2. - 1., d * 2. - 1., 1.)`. |
| `game/client/particles/ModernParticleShaders.cs:532-533` | `vec3 ndc = vec3(SCREEN_UV * 2.0 - 1.0, scene_d);` | In Compatibility: `ndc.z = scene_d * 2.0 - 1.0` (and note modern GPU particles are disabled on Compatibility — see §3.2). |

### 3.2 Forward+-Only Nodes & Environment Passes

| Feature | Locations | Behavior on WebGL 2 Compatibility | Phase 4c Mitigation |
| --- | --- | --- | --- |
| **Separate render thread** | `project.godot:89` (`driver/threads/thread_model=2`) | Unsupported on single-threaded WebAssembly. | Set `driver/threads/thread_model.web=1` (safe/inline) and `renderer/rendering_method.web="gl_compatibility"` in Web export overrides. |
| **`Godot.Decal` nodes** | `game/client/Decals.cs`, `game/client/EffectSystem.cs:1061,1613` | **Silently invisible** — `Decal` is Forward+/Mobile-only in Godot 4.x. | Route `EiType.Decal` and `SpawnDecal` through existing `DecalSplats` (`game/client/particles/DecalSplats.cs`, surface-clipped mesh splats — works natively in WebGL 2). |
| **`GpuParticlesCollisionSdf3D` & `ModernParticleBackend`** | `game/client/particles/SdfCollisionService.cs`, `ModernParticleBackend.cs`, `ParticleRouter.cs` | `GPUParticlesCollisionSDF3D` is Forward+/Mobile-only (unsupported in Compatibility); 3D SDF textures also consume up to 134 MB VRAM. | Force/clamp `cl_particles_modern 0` (`FaithfulParticleBackend`, CPU-simulated `MultiMeshInstance3D`) on Compatibility and skip `SdfCollisionService.BuildForMap`. |
| **Legacy/Weather `GpuParticles3D`** | `game/client/EffectSystem.cs:1212,1748,2036`, `game/client/ProjectileRenderer.cs:783`, `game/client/WeatherSystem.cs:137` | Runs via GLES3/WebGL 2 Transform Feedback (works for simple emitters, no SDF collision). `EffectSystem` already uses `FaithfulParticleBackend` by default, bypassing legacy `GpuParticles3D` bursts. | Audit/verify `WeatherSystem.cs` and projectile fallback trails under WebGL 2; prefer `MultiMesh` `FallLayer`/`SplashLayer` (`WeatherLayers.cs`) and `FaithfulParticleBackend`. |
| **`Environment` Forward+ passes** | `SceneLightingSettings.cs:220,266` (`SDFGI`, `VolumetricFog`), `MenuStage.cs:444-454` (`SSR`, `SSAO`, `SSIL`, `VolumetricFog`), `StageQuality.cs:77-81`, `DecorRenderer.cs:77-96,1420-1425`, `EditorLighting.cs:1157,1171` | Silently ignored in Compatibility (`SDFGI`/`VolumetricFog` already default OFF in gameplay). `Glow` works in Compatibility with LDR/sRGB differences. | Guard UI/preset toggles on Compatibility so unsupported options show as unavailable rather than misleadingly active; calibrate `Glow` and `FogEnabled` (depth fog works in Compatibility). |
| **`hint_screen_texture` + MSAA 3D** | `project.godot:101` (`msaa_3d=2`), `MotionBlurOverlay.cs:155`, `PictureSettings.cs:25`, `RadarPanel.cs:154`, `LegacyDrawLayer.cs:102`, `weather_ground.glsl.inc:11` | Supported in WebGL 2, but each `hint_screen_texture` pass triggers a full-screen FBO resolve/copy (expensive with 4× MSAA on WebGL 2). | Default `msaa_3d` lower or off on Web (`anti_aliasing/quality/msaa_3d.web=0`), keep `MotionBlurOverlay` off by default, and profile `RadarPanel`/`LegacyDrawLayer` copy cost on WebGL 2. |

### 3.3 Verified WebGL 2 Core-Compatible Paths

- **`DpDynamicLightBuffer.cs:179,572`:** `Image.Format.Rgbaf` (`RGBA32F`) sampled strictly with `filter_nearest` + `texelFetch` — valid in WebGL 2 core (no `OES_texture_float_linear` required).
- **`WeatherLayers.cs:15-19` & `weather_map.glsl.inc`:** `top_map` (`Image.Format.Rf`) uses `filter_nearest` + `texelFetch`; `ground_map` converts to `Image.Format.Rh` (`R16F`, linearly filterable in WebGL 2 core).
- **`ModelLighting.cs:78` (`ImageTexture3D`)** and **`WorldMegaBatch.cs` / `Q1MapLoader.cs` (`Texture2DArray`)**: both `TEXTURE_3D` and `TEXTURE_2D_ARRAY` are core WebGL 2 features.
- **`GodotLegacyPresentation.Batch.cs`:** `MultiMesh` buffer uploads + `SetInstanceShaderParameter` are supported in Godot 4.6/4.7 Compatibility (verify max per-instance uniforms against WebGL 2 UBO limits during Phase 4c frame capture).

---

## 4. Single-Threaded `browser-wasm` Threading & Main-Thread Slicing Audit

ADR-0021 targets single-threaded `browser-wasm` (`WasmEnableThreads=false`). Under single-threaded WebAssembly:
1. **`new Thread(...).Start()` throws `PlatformNotSupportedException` immediately.**
2. **`Parallel.For` / `Parallel.Invoke` / synchronous `Task.Run` loops block the browser main thread** without yielding to `requestAnimationFrame`, causing browser "Page Unresponsive" dialogs and audio glitches.

### 4.1 Hard Crash Sites — All 13 `new Thread(...)` Calls in `game/`

| # | File & Line | Thread Name / Purpose | Impact on `browser-wasm` | Phase 4c Slicing / Fallback Design |
| --- | --- | --- | --- | --- |
| 1 | `game/client/BackgroundAssetStreamer.cs:252` | `AssetStreamer-N` (model/texture decode worker lane) | **Boot/Load crash** | Add single-threaded mode (`OperatingSystem.IsBrowser()`): run `offThread()` + `onMain()` in `TickFrame()` under the existing `BudgetMs` + `_debtMs` + `Priority.High` debt-bypass scheduler! Register no extra node (already profiled under `stream.build`). |
| 2 | `game/audio/DpAudio.cs:265` | `DpMixer` (queued `AudioStreamGeneratorPlayback` pump) | **Audio crash** if direct `_Mix` falls back to queue | Keep direct `DpMixerStream._Mix` primary; if queued fallback engages on browser, pump `AudioStreamGeneratorPlayback` inside `_Process` (bounded chunks) instead of spawning `new Thread(MixLoop)`. Add WebAudio user-gesture resume hook. |
| 3 | `game/client/LoadPrewarmer.cs:135` | `LoadPrewarmer` worker | **Map-load crash** | Run work items as budgeted per-frame slices during loading screen (yielding between batches so browser paints progress). |
| 4 | `game/legacy/GodotLegacyPresentation.Precache.cs:179` | `legacy-precache-N` | **Legacy map-load crash** | Cooperative main-thread precache queue draining N ms/frame during legacy sign-on/map load. |
| 5 | `game/legacy/LegacyTextureBank.cs:79` | `legacy-texture-bank` (deferred BC7/S3TC compression) | **Legacy play crash** | Disable deferred runtime compression on browser (`Enabled = false` when `OperatingSystem.IsBrowser()`). |
| 6 | `game/legacy/LegacyServerListLink.cs:71` | `LegacyServerList` (UDP master poll thread) | **Legacy menu crash** (`Thread` + `UdpClient`) | Replace with HTTPS gateway directory adapter (`LegacyServerListLink` / `MenuHostCache`, Phase 4b/4c). |
| 7 | `game/loaders/AssetSystem.cs:1833` | `XG-DdsCacheWriter-0/1` | **Texture-load crash** if DDS cache enabled | Disable DDS disk cache writing on browser (`r_texture_dds_save 0`). |
| 8 | `game/client/FrameProfiler.cs:1898` | `frameprofiler-watchdog` (`PhaseWatchdog`) | **Startup crash** when profiler enabled | Guard `PhaseWatchdog` construction with `!OperatingSystem.IsBrowser()` (no-op watchdog on single-threaded wasm). |
| 9 | `game/client/SessionProfileLog.cs:122` | `frameprofiler-log` (async `.log`/`.csv` writer) | **Startup crash** when session log active | Disable filesystem writer thread on browser (optional in-memory ring buffer exposed to console/JS download). |
| 10 | `game/atmosphere/SkyWorker.cs:53` | `sky` (async `SkyBaker` + `SkyCube.Load`) | **Map-load crash** if atmospheric sky runs | On browser, load shipped/cached cubemap synchronously or via budgeted per-frame `SkyPicture` steps without spawning `_thread`. |
| 11 | `game/net/ServerThread.cs:58` | `XG-ServerSim` (`sv_threaded 1`) | **Local host crash** | Force `sv_threaded 0` on `OperatingSystem.IsBrowser()`; run local listen/loopback server ticks inline on main thread within bounded tick budget. |
| 12 | `game/net/ServerConsole.cs:47` | Stdin reader (headless dedicated server) | Dedicated-only | Guard `!OperatingSystem.IsBrowser()` so stdin thread never starts on web. |
| 13 | `game/vmap/EditorLightBake.cs:1094` | Map-editor light baker workers | Editor-only | Guard `!OperatingSystem.IsBrowser()`; editor baking is out of browser v1 scope. |

### 4.2 Cooperative Slicing Targets — `Parallel.*` and `Task.Run` Hot Paths

Single-threaded `.NET` executes `Parallel.For`/`Parallel.Invoke` sequentially on the calling thread. During gameplay or map load this causes multi-hundred-millisecond main-thread stalls unless sliced across frames (the Phase 3 staged Stormkeep probe already proved that yielding between startup phases cut the longest browser main-thread task from `1.26–1.55 s` to `615 ms` and Wasm linear memory from `298 MiB` to `248 MiB`):

| Subsystem | Files & Key Sites | Risk on `browser-wasm` | Phase 4c Slicing Plan |
| --- | --- | --- | --- |
| **BSP / Map loading** | `game/MapLoader.cs` (11 `Parallel.*` + `Task.Run`), `src/VortexArena.Formats/Bsp/BspReader.cs:85`, `src/VortexArena.Engine/Collision/BspCollisionBuilder.cs:316`, `BspSurfaceBuilder.cs:63`, `DarkPlacesPatchCollision.cs:112,207,302`, `src/VortexArena.Formats/Materials/Q3ShaderParser.cs:60`, `game/loaders/AssetSystem.cs:428,983`, `game/loaders/WorldMegaBatch.cs:331` | **High**: multi-second main-thread freeze during map load (no progress paint, browser unresponsive warning). | Convert map load into a coroutine/state-machine driver yielding to `requestAnimationFrame` every ~8–12 ms between phases (VFS read → BSP parse → collision chunks → lightmap pages → texture upload → `WorldMegaBatch` buckets). Keep cancellation + dependency order intact. |
| **SDF particle collision** | `game/client/particles/SdfCollisionService.cs:358`, `src/VortexArena.Engine/Particles/SdfGenerator.cs:130` | **Eliminated on web** (§3.2 disables SDF on Compatibility). | Short-circuit `BuildForMap` before spawning `Task.Run` when Compatibility/browser is active. |
| **Legacy console/log/screenshot pumps** | `game/legacy/LegacyGame.cs:1151,1403,1934,2209,2241`, `game/legacy/LegacyLog.cs:59` | **Medium**: `Task.Run(PumpConsoleLines)` and `Task.Run(Pump)` expect background thread draining; `SavePng` writes local files. | Drain console/log queues in budgeted main-thread frame slices (cap lines/ms per frame) and guard disk `SavePng` / file logs on browser. Register any new top-level per-frame slice scope in `FrameProfiler.TopLevelNodeScopes`. |
| **Menu & asset pre-warming** | `game/menu/stage/MenuStage.cs:201`, `game/menu/CreateGameScreen.cs:391`, `game/menu/vortex/{VxMaps,VxMusic,VxNews,ScreenshotsPage}.cs`, `game/client/MusicPlayer.cs:184`, `game/atmosphere/WeatherSound.cs:38,102-110`, `game/atmosphere/AtmoShaders.cs:70,95` | **Medium**: synchronous stalls when opening menu pages or generating procedural noise/weather audio. | Run via budgeted main-thread idle slices (`BackgroundAssetStreamer` single-thread queue) on browser; defer procedural weather audio until needed. |
| **Decor / Vmap / Editor** | `game/decor/DecorRenderer*.cs`, `src/VortexArena.Decor/*.cs`, `game/vmap/*.cs`, `src/VortexArena.Formats/Vmap/*.cs` | **Low for browser v1** (enhanced decor off by default / editor desktop-only). | Keep enhanced procedural decor disabled by default on browser v1; slice or gate behind Compatibility quality tier. |

---

## 5. Desktop-Only Interop, Sockets, Input & Serialization Audit

| Area | Files & Lines | Current Guard Status | Phase 4c Action |
| --- | --- | --- | --- |
| **RenderDoc P/Invoke** | `game/client/RenderDocCapture.cs:28-30` (`kernel32` `GetModuleHandleA`) | **UNGUARDED** (relies on `catch` of `DllNotFoundException`). | Add `if (!OperatingSystem.IsWindows()) return false;` before calling P/Invoke. |
| **Mouse capture / Pointer Lock** | `game/MouseCapture.cs:107` (`user32.dll` `GetForegroundWindow`) | Win32 call is guarded by `OperatingSystem.IsWindows()`, **but** `Apply()` calls `Input.MouseMode = Captured` outside a user gesture (browsers reject with `SecurityError`). | Add browser pointer-lock state machine: request capture only inside pointer/key user gesture, try `unadjustedMovement` with ordinary fallback, handle `Escape` and `pointerlockchange` / focus loss cleanly. |
| **Audio waitable timer & autoplay** | `game/audio/DpAudio.cs:338-344` (`kernel32.dll`) | Guarded by `OperatingSystem.IsWindows()`. | Validate WebAudio `AudioContext.resume()` on first user gesture and single-threaded queued fallback (§4.1 #2). |
| **Legacy memory map** | `game/legacy/LegacyMemoryMap.cs:35-41` (`kernel32.dll`) | Guarded by `OperatingSystem.IsWindows()`. | Keep no-op on browser. |
| **Account storage & JSON trimming** | `src/VortexArena.Net/Accounts/AccountStore.cs:34,45,48,114-120` | DPAPI (`crypt32.dll`/`kernel32.dll`) guarded by `OperatingSystem.IsWindows()`, **but** uses reflection `JsonSerializer` (fails under `browser-wasm` Release trimming) and `UnixCreateMode`. | Migrate `StoredAccount` to a `[JsonSerializable]` `JsonSerializerContext` and guard `UnixCreateMode` with `!OperatingSystem.IsBrowser()`. |
| **Mod sandbox** | `src/VortexArena.Modding/WasmModSandbox.cs:389` (`NativeLibrary.TryLoad("wasmtime")`) | Desktop-only native library. | Implement browser WebAssembly `IModHost` (approved ABI imports + memory/execution watchdog per ADR-0020/ADR-0021) or explicitly gate until qualified. |
| **Raw UDP sockets** | 13 files importing `System.Net.Sockets` (`MasterServerLink`, `ServerBrowserLink`, `HostPort`, `RconServer`, `LegacyServerListLink`, `DpUdpTransport`, etc.) | Desktop-only; throws `PlatformNotSupportedException` on `browser-wasm`. | Preserve desktop UDP paths untouched; route browser Vortex transport through `WebRtcClientTransport` + `HttpWebRtcSignalingClient` (Phase 4a) and browser legacy traffic through `ILegacyTransport` + `ILegacyPackageFetcher` + Legacy Web Gateway (Phase 4b/4c). |

---

## 6. Recommended Phase 4 Execution Order

1. **Phase 4a (this branch):** `INetServerTransport` / `INetClientTransport` seam, `CompositeServerTransport`, WebRTC signaling/transport layer + Godot adapter, unit tests, and this code-verified audit.
2. **Phase 4b:** Standalone Legacy Web Gateway service (`planning/specs/legacy-web-gateway.md`) — WebRTC-to-UDP DP7 relay with locally-consumed receive credit (validated in Phase 3), passive fragmented `curl` observer, strict SSRF/egress/CORS/allowlist enforcement, and automated security/load test suite.
3. **Phase 4c:** Main-thread cooperative slicing (all 13 `new Thread` sites + map-load yielding), WebGL 2 Compatibility fixes (all 5 reversed-Z shaders, `Decals` → `DecalSplats`, `cl_particles_modern 0` + skip SDF, `AssetSystem.SupportsParallelTextureUploads` + compression/DDS guards, `RenderDocCapture`/`AccountStore` guards, browser Pointer Lock + WebAudio gesture resume), and browser `ILegacyTransport` / `ILegacyPackageFetcher`.
4. **Phase 4d / Phase 5:** Versioned content streaming manifest + `user://` cache, `./vx build-web` / `./vx serve-web`, live WebGL 2 frame-capture verification, mixed ENet + WebRTC match, and stock Xonotic missing-map join acceptance test.
