# Warpzone continuity on Stormkeep

December 12, 2026 | Windows | Godot 4.6.3 Mono | Native game

First-person crossings, portal resolution/sharpness, third-person held-weapon lighting, Windows baseline tests, and remote multiplayer prediction under simulated network stress (delay, jitter, and packet loss) are verified.

**Compatibility.** Network protocol 34 adds the owning player's accumulated portal rotation and crossing counter to snapshots. Update client and server together. A protocol 33 peer cannot read the new snapshot layout.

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
- **Godot texture & shutdown diagnostics (`Q1SurfaceShader` + upstream A/B trace)**:
  - A/B testing Stormkeep under `driver/threads/thread_model=1` vs default `2` confirmed `0` `_texture_2d_update`, `0` `finalize`, and `0` `ObjectDB` leaks under `thread_model=1`. Under `thread_model=2`, `--verbose` confirmed zero VortexArena leaks (only the 2 raw `Object`s and `finalize` teardown order of upstream `godot#104263`, already documented in `project.godot`), and traced `_texture_2d_update` (`Required size for texture update (131072) does not match data supplied size (0)`) to upstream Godot's `TextServerAdvanced` `256x256 LA8` font atlas race (`godot#126109`).
  - Fixed the one real app-side shared-`Image` upload race in `Q1LightStyleTexture.Upload()` (`game/loaders/Q1SurfaceShader.cs`) by supplying an immutable per-change `Image`.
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
- Full `VortexArena.Tests` suite: **0 failures** (including `WarpzoneContinuityTests`, `Cheats_Setpos_RequiresSvCheatsAndMovesPlayer`, `WarpzoneProjection` multi-angle/screen-edge/hysteresis tests, `ClientSnapshotHistory.IsStaleSnapshot` tests, and all five previously failing Windows baseline tests).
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
