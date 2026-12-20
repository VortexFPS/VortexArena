# Warpzone continuity on Stormkeep

December 12, 2026 | Windows | Godot 4.6.3 Mono | Native game

**Update both clients and servers to protocol 35.** Version 34 introduced rotation and crossing counters. Version 35 adds reliable map portal changes. Older peers fail the compatibility check.

## Follow-up after the Stormkeep playtest

### Rendered frames

I captured the game viewport after drawing at 1920 ? 1080 with a fixed 72 Hz frame step. In the forward run the eye came within 0.073 map units of the entrance. A fixed 0.25-unit minimum in the projection calculation shrank the portal texture from 2048 ? 1536 to 768 ? 384 for the last view through the window. Computing offsets relative to the camera and scaling the minimum with plane distance kept that view at 2048 ? 1536. The renderer also refreshes nearby portals on every frame even if an update interval is set.

| Forward hallway detail | Capture 22 | Capture 23 | Capture 24 |
|---|---:|---:|---:|
| Before | 9.45 | **4.50** | 11.48 |
| After | 9.45 | **9.20** | 11.46 |

The score adds the mean absolute grayscale difference between adjacent pixels horizontally and vertically in the same hallway crop. A single frame below 70% of both neighbors fails. The original images failed at 23. The four updated seven-frame windows passed. Lighting still changes between rooms, most visibly on the first-person weapon. The score tests lost scene detail and cannot rule out every possible lighting transition.

| Camera | Body crossing tick | Eye crossing tick | Eye error in map units |
|---|---:|---:|---:|
| First person, forward | 23 | 23 | 0.0055 |
| First person, reverse | 26 | 26 | 0.0021 |
| Chase, forward | 23 | 32 | 0.0003 |
| Chase, reverse | 25 | 35 | 0.0001 |

The body previously faced sideways in captures 25?26 because its pose mixed predicted movement with older server angles. The local player now uses the current position, facing and velocity before the renderer splits the model at the portal. The camera can stay behind the player in the entry room until its own crossing. The verifier checks the two crossings separately. Capture indices identify the post-draw readbacks. A threaded renderer can display a pose one sample later than the simulation.

For a repeatable forward capture use the following PowerShell commands with the .NET Godot editor in `$godot`. Use a fresh directory for each run. The optional PNG check requires Pillow. GPU readback synchronizes the renderer and is unsuitable for measuring performance.

```powershell
$run = Join-Path $env:TASUAL_SCRATCH "portal-forward"
$env:VORTEX_TRACE_FRAMES = Join-Path $run "frames"
New-Item -ItemType Directory -Path $env:VORTEX_TRACE_FRAMES -Force
try {
    & $godot --path . --fixed-fps 72 --cvar sv_threaded 0 --cvar chase_active 0 --camera-trace tools/warpzone-stormkeep.json "$run/trace.json" | Out-Host
    python tools/verify-warpzone-trace.py "$run/trace.json" --frames $env:VORTEX_TRACE_FRAMES
} finally {
    Remove-Item Env:VORTEX_TRACE_FRAMES
}
```

For chase mode set `chase_active 1` and pass `--chase` to the verifier. For reverse travel set the scenario's startOrigin to `[-696, 224, 41]` and yaw to `0`.

### Dedicated server and remote clients

The server sends a full set of inline BSP brush poses, planes and links when a dynamic client joins and when the set changes. A receiver validates the entire message before changing the objects shared by rendering and movement prediction. Motion and relinking preserve object identity. Membership changes rebuild the bindings. This covers up to 256 map zones. Player-created portals use a separate path. The client uses the most recent confirmed pose and does not extrapolate the motion of a moving brush during network delay.

Both `tools/verify-warpzone-multiplayer.py` and its `--dynamic` variant passed with two headless clients, 80 ms round trip, ?20 ms jitter and 2.5% loss. Both clients wait to see each other at the test coordinates. This prevents the observer from starting after a cold load has already consumed the mover's entire run. Maximum eye error was 0.00003 units across the two runs, with no crossing correction and no interpolated samples between rooms.

The dynamic scenario marks both server brushes as moving using an isolated entity override. In a separate instrumented run I moved brush *5 up seven units, restored it, unlinked the pair and reconnected it. Both remote logs recorded plane heights 32 ? 39 ? 32 and linked ? unlinked ? linked before the walk. The two crossings then passed. The temporary movement driver and logging were removed. Automated tests cover rotation, changing the destination, invalid and partial messages and prediction against the remote state.

### Playtest settings and apparent crash

The saved profile enabled both chase mode and the editor grid. Chase mode was reset locally. The grid now requires an active editor even when its saved setting is on. Speed and invisibility use the shipped relic mesh with skins 9 and 12.

The reported session logged 6,435 null font-data errors, a lost listen-server connection and continued menu frames. No matching process crash was confirmed. Rebuilding bitmap font sizes now preserves the live font handle. A paused local game reproduced the disconnect twice. The local client now pings its own server every 250 ms of wall time while paused, without advancing the game clock. Tests included 185 seconds of two-bot play, a pause of about a minute, resume and a video restart. The pause test reloaded both portals and exited cleanly without those font errors or a lost connection. The original exit cause remains unconfirmed.

## Earlier verification at protocol 34

## What changed

### Movement, projectiles, prediction, and netcode
- Each movement command tests the swept eye path against the portal plane (`Warpzone.MovePlayer`). The client and server check the remaining movement against the exit room. An immediate reversal works even when several commands arrive together.
- Inputs retain their original coordinate system across retransmissions. Prediction and server replay convert aim into the current room (`WarpFrame` / `WarpFrameWire`). A later confirmation preserves mouse movement, a correction can roll the rotation back, and the counter resets stair smoothing across a straight portal that changes elevation while retaining standing/crouching eye height.
- Fast projectiles check for a window before a wall and continue the remaining motion in the next room. Interpolation (`SnapshotInterpolation`) and trail logic (`ProjectileRenderer`, `ClientWorld`) avoid drawing a line or lerping remote players across the void between distant rooms.
- **Stale out-of-order snapshot guard (`ClientSnapshotHistory.IsStaleSnapshot` / `ClientNet.HandleSnapshot`)**: Under packet loss, an ENet-retransmitted reliable snapshot (scoreboard update or over-MTU baseline) can arrive hundreds of milliseconds after newer unreliable snapshots. `ClientNet.HandleSnapshot` previously overwrote prediction state, `LatestServerTime`, and entity history with that stale snapshot, causing a mid-crossing rewind under 2.5%–5% loss. Stale snapshots now keep one-shot reliable metadata blocks (`MoveVars`, `ScoreInfo`, `Scoreboard`, `ModeStatus`, `Accuracy`) up to date while never rewinding owner state, clock, reconciliation, or remote interpolation, without blocking in-place server restarts where `serverTime` resets while `ackedSeq` advances.
- Added `sv_cheats`-gated `setpos <x> <y> <z>` (`Cheats.cs`, `ClientCommandRegistry.cs`, `Commands.cs`) and remote `StartOrigin` + `recordRemotes` support in `CameraTrace` / `NetGame` for deterministic dedicated-server testing.

### Portal rendering, edge tearing, resolution sharpness, and model lighting
- **Split straddling models (`WarpzoneModels`)**: A player spanning a portal renders in both rooms with the same pose and complementary world-space clipping planes (`warp_plane` on `PlayerSkinShader` and `Md3MorphShader`).
- **Edge tearing / sampling holes (`PortalRenderer`)**: The portal shader clamps sampling to the interior half-texel (`clamp(uv, border, 1.0 - border)` with `repeat_disable`), expands the coplanar surface slightly under the rim (`1.002`), reduces the exit clipping bias (`1/256`), and shrinks the main camera near plane when approaching the surface (`FirstPersonView`).
- **Adaptive portal resolution (`WarpzoneProjection` + `PortalRenderer`)**:
  - Replaced the fixed `1024px`-capped square heuristic (which ignored off-axis frustum expansion and `HalfR`, dropped below `0.25x–0.55x` native pixel density at 45°–60° oblique angles, and had a hard resolution cliff at `planeDist = 32u`).
  - Clips the entry window quad against the main camera's 5 frustum planes in view space (`stackalloc`, zero per-frame allocations) to compute the tightest `(reqTanX, reqTanY)` covering only the visible portion of the aperture, and sizes non-square discrete buckets (`128..4096`, up to `1.5x` screen long edge, 4:1 max aspect) for `>= 1:1` native screen pixel density from any angle, distance, screen-edge wide-FOV position, or sniper zoom.
  - Uses exact `CameraTangents` (`KeepHeight`) matching actual viewport aspect so `wz_tan` stays distortion-free, asymmetric grow/shrink hysteresis (`ShouldResize`) to avoid reallocation thrash, reads `cl_portal_*` from `MenuState.Cvars` (registered in `ClientSettings`), and inherits `UseDebanding` and `AnisotropicFilteringLevel` onto the portal `SubViewport`.
- **Third-person held weapon lighting (`ViewEntityRenderer`, `CsqcModelEffects`, `ClientWorld`)**:
  - `ViewEntityRenderer.UpdateChargeGlow` initialized `LastGlow = (NaN, NaN, NaN)`, triggering `BuildGlowMaterial` on frame 1 for every held weapon even when not glowing and overriding `PlayerSkinShader` (`ShaderMaterial`) with a blank `StandardMaterial3D` — causing every third-person held weapon (original and warpzone copy) to render as a nearly black untextured silhouette without lightgrid lighting or `warp_plane` clipping.
  - Fixed `UpdateChargeGlow` to drive `PlayerSkinShader.GlowmodUniform` per-instance instead of replacing shader materials, enabled `ModelTint.EnableGridLight(model, true)` on weapon builds, and invalidated the entity mesh cache on weapon attach/detach/rebuild so newly attached weapons join lightgrid, tint, rim, and warpzone-split passes immediately.

### Godot diagnostics and Windows baseline tests
- **Godot texture & shutdown diagnostics (`Q1SurfaceShader` + `godot-4.6.3-font-atlas-upload-race.patch`)**:
  - A/B testing Stormkeep under `driver/threads/thread_model=1` vs default `2` confirmed `0` `_texture_2d_update`, `0` `finalize`, and `0` `ObjectDB` leaks under `thread_model=1`. Under `thread_model=2`, `--verbose` confirmed zero VortexArena leaks (only the 2 raw `Object`s and `finalize` teardown order of upstream `godot#104263`, already documented in `project.godot`), and traced `_texture_2d_update` (`Required size for texture update (131072) does not match data supplied size (0)`) to upstream Godot's `TextServerAdvanced` / `TextServerFallback` passing `tex.image` directly to `ImageTexture::create_from_image` / `update` (`godot#126109`) while subsequent `tex.image->ptrw()` writes call `CowData::_copy_to_new_buffer_exact()` (transiently setting `_ptr = nullptr` / `size = 0`).
  - Added and pinned `tools/engine-patches/godot-4.6.3-font-atlas-upload-race.patch` in `tools/engine-patches/engine.lock.json` (duplicating `tex.image` into a distinct `Image` wrapper via O(1) `CowData` ref at all 5 upload sites in both `modules/text_server_adv/text_server_adv.cpp` and `modules/text_server_fb/text_server_fb.cpp`) and verified incrementally in `C:\Users\Bryan\Projects\Vortex\godot-4.6.3-inputfix` (`editor` + `template_release`). Live Stormkeep Vulkan A/B under `thread_model=2` dropped `_texture_2d_update` errors from **4** (stock Godot 4.6.3) to **0** (patched).
  - Fixed the app-side shared-`Image` upload race in `Q1LightStyleTexture.Upload()` (`game/loaders/Q1SurfaceShader.cs`) by supplying an immutable per-change `Image`.
- **Moving and reconnected warpzones (`Warpzone.cs`, `WarpzoneView.cs`, `WarpzoneRadiusQuery.cs`, `PortalRenderer.cs`, `WarpzoneDynamicTests.cs`)**:
  - Fixed `WarpzoneManager.RederivePlane` calling `Api.Entities.SetOrigin(trig, org)` (which overwrote inline BSP brush move deltas with world-space centroids, double-translating triggers on every move or reconnect); it now re-links at `trig.Origin`.
  - Updated `ThinkMovingZones` to capture partner snapshots (avoiding duplicate per-tick re-derivation) and track moving `Aiment` helpers; widened `ReconnectByTarget` to also unlink former partners of a newly targeted destination; added exact Quake FLU oriented trigger bounds for rotated moving brushes in `WarpzoneTrace.WithinTriggerBounds`, `WarpzoneView.TriggerWorldBounds`, and `WarpzoneManager.FindOverlapping`; and wired `PortalRenderer` to sync transform/shader uniforms and unlink/relink visibility dynamically from the live `Warpzone`.
- **Simultaneous `FrameProfiler` session logs (`SessionLogNaming.cs`, `SessionProfileLog.cs`)**:
  - Appended `-p<pid>` (`session-YYYYMMDD-HHMMSS-p<pid>.{log,csv}`) so simultaneous clients/servers launched in the same second never collide on the same log file, while preserving chronological ordering and retention pruning across legacy and PID-suffixed stems.
- **Five Windows baseline test failures**:
  - `.gitattributes`: pinned `tests/fixtures/record-migration/*.db text eol=lf` so `bucketed.db` retains its LF SHA-256 on Windows `core.autocrlf=true` checkouts.
  - `Commands.LocalDiagnostics.cs`: normalized `WeaponDumpHeader` raw string literal line endings with `.ReplaceLineEndings("\n")`.
  - `Commands.cs`: changed `CommandContext.Print` from `_out.AppendLine(line)` (`\r\n` on Windows) to `_out.Append(line).Append('\n')`.

## Verification

### Single-client Stormkeep crossings (listen server)

A is the window near `(1216, 208, -8)`, B is near `(-592, 224, 40)`.

| Fixed frames per second | Direction | Crossing frame | Eye error in units | Peak correction |
| ---: | --- | ---: | ---: | ---: |
| 60 | A to B | 21 | 0.0023 | 0 |
| 72 | B to A | 25 | 0.0028 | 0 |
| 144 | A to B | 51 | 0.0024 | 0 |
| 240 | B to A | 88 | 0.0014 | 0 |

### Multiplayer network stress (dedicated server + 2 remote `--connect` clients + UDP fault proxy)

Verified via `tools/verify-warpzone-multiplayer.py` with one headless `--dedicated stormkeep` server, two remote `--connect` clients (`mover` walking A → B and back B → A, `observer` watching Portal A and recording interpolated remote player poses), and a seeded bidirectional UDP proxy injecting delay, jitter, and packet loss:

| Network profile | Dropped packets (mover / observer) | Mover A→B / B→A eye error | Crossing reconcile error | Observer Room A / B frames | Observer void-lerp frames |
| --- | --- | --- | ---: | --- | ---: |
| 80 ms RTT, ±20 ms jitter, 2.5% loss | 23 / 39 | 0.00004 / 0.00003 u | 0.0000 | 399 / 287 (A→B & B→A) | 0 |
| 150 ms RTT, ±50 ms jitter, 5.0% loss (real-time 72 fps) | 146 / 168 | 0.00001 / 0.00001 u | 0.0000 | 696 / 102 (A→B & B→A) | 0 |

### Visual verification (Stormkeep Vulkan captures)
- **Straddling model & held-weapon lighting**: `screenshots/portal-debug/control-fixed.png` and `reverse-fixed.png` confirm textured, lightgrid-lit held weapon meshes with green team glow on both the original player and the clipped warpzone copy, with no open rim holes.
- **Adaptive portal resolution & non-square aspect**:
  - `oblique-sharp.png` / `oblique-sharp-portal0.png`: portal upgraded from `1024x1024` to `1536x1536` with visibly sharper brickwork, lights, and grates.
  - `open-oblique-main.png` / `open-oblique-portal1.png`: ~48° lateral oblique view across the lava grate rendered at non-square `1024x512` (`283 fps`), matching surrounding wall sharpness with seamless floor-grid alignment and zero aspect stretching.
  - `closeup-main.png` / `closeup-portal0.png`: close-up at `planeDist = 24u` rendered at `1536x1024` with native full-screen floor/brick detail.

### Automated tests and builds
- Full `VortexArena.Tests` suite: **7,191 / 7,191 passed** (`0` failed, `0` skipped — including `WarpzoneContinuityTests`, `WarpzoneDynamicTests` for moving/rotated/reconnected warpzones, `SessionLogNaming` PID-suffix and pruning tests in `ProfHierarchyTests`, `Cheats_Setpos_RequiresSvCheatsAndMovesPlayer`, `WarpzoneProjection` multi-angle/screen-edge/hysteresis tests, `ClientSnapshotHistory.IsStaleSnapshot` tests, and all five previously failing Windows baseline tests).
- Engine patch lockfile check (`python tools/verify-engine-template.py --patches --audit-presets`): passed (5 patches, 7 presets).
- Patched Godot 4.6.3 incremental builds (`editor` and `template_release`): both compiled and linked cleanly; live Stormkeep Vulkan A/B under `thread_model=2` dropped `_texture_2d_update` errors from `4` (stock) to `0` (patched).
- Simultaneous `FrameProfiler` launch check (`cl_frameprofiler 1`, 2 processes started in the same second `22:46:42`): wrote distinct `session-20261212-224642-p49556.{log,csv}` and `session-20261212-224642-p53284.{log,csv}` with zero collisions; `tools/perf-report.py` parsed PID-suffixed logs cleanly; simultaneous 2-client `tools/verify-warpzone-multiplayer.py` passed (`0.00001u` max eye error, `0.0` reconcile error, `0` observer void frames).
- Debug and Release builds + `tools/perf-smoke.ps1` verified cleanly.

## Reproduce

With Stormkeep and the shared data pack mounted, run from the repository root with no other game client open:

```powershell
dotnet build VortexArena.csproj -c Debug
dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj
. ./tools/lib/Find-Godot.ps1
$engine = Find-Godot -Root (Get-Location).Path

# Single-client crossing check
$trace = Join-Path $env:TEMP 'warpzone-trace.json'
& $engine --headless --path . --fixed-fps 144 --camera-trace tools/warpzone-stormkeep.json $trace --quit-after-seconds 25 --cvar chase_active 0 --cvar cl_welcome 0 --cvar sv_threaded 0 --cvar sv_autopause 0
python tools/verify-warpzone-trace.py $trace

# Dedicated server + 2 remote clients under 80ms RTT, +-20ms jitter, 2.5% loss
python tools/verify-warpzone-multiplayer.py --godot $engine --delay-ms 40 --jitter-ms 10 --loss 0.025 --seed 42

# Harsh stress: 150ms RTT, +-50ms jitter, 5.0% loss
python tools/verify-warpzone-multiplayer.py --godot $engine --delay-ms 75 --jitter-ms 25 --loss 0.05 --seed 1337
```
