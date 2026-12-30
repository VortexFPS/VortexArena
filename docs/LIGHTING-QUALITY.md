# Enhanced lighting for Vortex Arena

Choose **F8 → Style → Map lighting → Enhanced → Balanced** for a first pass. The setting belongs to the map. Fast, Balanced and High keep the spacing, ray and lamp budgets when changed in the editor. Fast also sets the number of local shadow maps to zero, and leaving Fast brings two back. The corresponding console command is `editor_lighting enhanced 24 8 6 2 1`. The arguments are brush spacing, diffuse rays, live local lights, local shadow maps and quality. The last value defaults to 1 for existing Enhanced documents. Original remains the default for an unmarked map without decoration. A map with an active theme that replaces its lights defaults to Balanced. For the exact offline compiler workflow see [Lighting editable maps](LIGHTING-PATHS.md).

## Where the time goes

| Preset | Recipe | Baked source visibility | Live sun in Forward+ | Local lamps | Per-pixel extras |
|---|---|---|---|---|---|
| Fast | `enhanced 24 8 6 0 0` | Single segment | None, the sun is baked | None, every lamp is baked | None |
| Balanced | `enhanced 24 8 6 2 1` | Up to four disk samples | Four cascades with plain joins | Two with shadows, fixed blur | Polished surfaces mirror a baked picture of the room, light beams in the air |
| High | `enhanced 24 8 6 2 2` | Up to eight disk samples, also trace architectural relief | Four blended cascades | Two with shadows that widen with distance | As Balanced, with contact shading and screen-space reflections |

[What a decorated map costs](#what-a-decorated-map-costs) gives the frame rate of each on Solarium.

For these mostly static arenas the expensive lighting can be saved. The renderer then spends its shadow budget on the sun and selected local lights. This follows [Godot’s guidance on PCSS](https://docs.godotengine.org/en/4.6/tutorials/3d/lights_and_shadows.html#pcss-recommendations), the filter that widens a shadow with distance. The sun does without it. On High a local lamp has a size that scales with its range, up to seven map units, which widens its shadow with distance. On Balanced it is a point with a fixed blur. The shadowed lights fade with distance, leaving their baked fraction. Other local lights do not shine unshadowed through the walls of the world layer. A renderer without Forward+ falls back to conventional shadows and two cascades. A map with a shadow budget of zero bakes the direct sun as well as its lamps. A zero diffuse ray budget keeps primary visibility, disables secondary rays and limits disk sampling to one segment. Spacing controls brush lightmaps. Decoration uses the skin mask resolution.

The CPU traces real segments against a triangle hierarchy. Traversal visits the nearer side of the split first, reuses cached triangle edges and exits on the first blocker for shadow rays. Oblique shadow rays to a source disk give partial visibility at penumbrae. The brush and decoration paths share a deterministic cosine-weighted diffuse gather. Each bounce ray uses the nearest surface out to 768 units and checks the path from there to each contributing source. Static occlusion has two ranges, 56 and 224 units. It modulates ambient light. The direct and bounced terms already tested visibility. For a sunlit theme an upward miss also checks for distant ceiling geometry before adding skylight. A real-time sun contributes direct light once. Non-solid translucent BSP surfaces marked `SURF_NOLIGHTMAP` such as decal and effect patches pass light in this approximation.

The result is one static diffuse bounce with approximate reflectance, a sky gradient and a small fill. The skin atlas has limited resolution. Visibility ignores leaf motion, cutout alpha, refraction and moving geometry. Godot’s real-time shadows use raster shadow maps. No hardware ray-tracing pipeline runs per frame. [ReSTIR](https://research.nvidia.com/publication/2020-07_spatiotemporal-reservoir-resampling-real-time-ray-tracing-dynamic-direct) and [RTX Kit](https://developer.nvidia.com/rtx-kit) support richer dynamic-light sampling and radiance caching in a dedicated renderer. These fixtures use a small live light budget, so the implementation keeps the heavier ray work offline.

[Screen-space ambient occlusion](https://docs.godotengine.org/en/4.6/tutorials/3d/environment_and_post_processing.html) was also tested. Even short-range SSAO on top of the masks lost interior detail in the lower walkways. The final theme uses traced occlusion, including off-camera geometry. High includes solid non-emitting trim and architectural modules in the bake. Aligning the first sun split at roughly 492 units removed a bright band in the foreground on the High spawn view.

## Updated art integration

The isolated review used the newer procedural decoration work based on `f73636d4`. Its 29 code, theme and test files are separate from the lighting changes. The review bundle includes `art-snapshot.patch` against the lighting result and a SHA-256 manifest. Use a clean copy of that result for this patch. Avoid applying it on top of a different art revision. The updated layout, masks, borders, foliage and weathering remain the art solver’s responsibility.

The integration calls `DecorMaskFrame.BakeLighting` after fairness and uses the same light selection in both renderers. The 3D contact texture built from the skin atlas carries RGB irradiance and alpha occlusion to props and foliage. In Enhanced the integration reads the RGB directly in linear output or uses the same square-root approximation as the wall shader in sRGB output. The original 1.82 or 1.25 gain belongs to the older lighting model. Applying it again brightens the vines. Foliage gets low specular response, a rough surface and ambient light under the leaves. It no longer emits its own bright outline.

The visual test used Runningman, Jungle Ruin / Canopy, seed 47, spawn 0 and four additional fixed views. The solver produced 1,737 pieces, 119 adjustments and 59 removals. It solved 51 lights. Six local lights were live, two with shadows, plus a shadowed sun. All five variants used the newer art. Previous means Enhanced before this change. Original uses the legacy lighting on the same art.

GPU milliseconds, recorded for the frame set delivered with this review. Each view shows median / 95th percentile. The final column gives CPU solve time in seconds.

| Lighting | Spawn | Door | Stairs | Corner | Room | Median of medians | Solve |
|---|---:|---:|---:|---:|---:|---:|---:|
| Original | 6.91 / 8.01 | 4.12 / 5.34 | 4.29 / 4.30 | 2.92 / 3.22 | 7.21 / 8.31 | 4.285 | 3.71 |
| Previous | 4.37 / 5.88 | 4.63 / 4.69 | 3.78 / 3.83 | 3.32 / 3.34 | 4.17 / 4.62 | 4.167 | 5.05 |
| Fast | 4.34 / 5.39 | 5.11 / 5.39 | 4.93 / 4.95 | 3.74 / 3.94 | 3.74 / 4.69 | 4.336 | 4.70 |
| Balanced | 5.21 / 5.25 | 4.48 / 5.70 | 4.14 / 5.15 | 3.00 / 3.07 | 3.74 / 3.79 | 4.136 | 6.36 |
| High | 5.53 / 5.56 | 4.67 / 4.73 | 4.05 / 4.11 | 2.81 / 2.90 | 3.69 / 3.88 | 4.049 | 6.02 |

These are Debug viewport timestamps from Godot 4.6.3 Forward+ on Linux, an RTX 3080, Xvfb and a 1920 × 1080 viewport. The instrumented review waits 60 frames after initial draws, then records 120 samples per view with vsync and the frame cap disabled. The GPU timestamps exclude scene solving, much of the CPU work and presentation. The JSON beside the images also records mean wall intervals. The results describe these samples only. They cannot establish gameplay FPS or a reliable speed ranking. For example the earlier Balanced run before the two overlay fixes measured 3.565 ms at the median of the views, and the final capture measured 4.136 ms. Changing the settings changes work and shadow appearance. GPU load and clock speeds also vary across launches.

Balanced gives a readable shadow at the floor and wall while keeping the green recovery effect translucent. High adds more contact under the architectural features. It also makes some tight spaces darker. In the corner view the median display luma was 67.9 for the previous pass, 43.1 for Balanced and 37.2 for High. The 5th percentile stayed at 22.9 and 21.4 for the two new modes. At spawn the tunnel median changed from 63.1 to 45.1 in Balanced. These are 8-bit display values sampled every eighth pixel per axis, using 0.2126 R + 0.7152 G + 0.0722 B. The tunnel rectangle spans x 0–578 and y 395–518. These statistics quantify contrast and darkness, not physical illuminance. The gallery includes the original PNGs, with wind and effect animation left running.

### Light in decorated rooms, December 2026

The themes are now lit by the decoration bake in [DecorTransport](../src/VortexArena.Decor/DecorTransport.cs) and [DecorRoomLight](../src/VortexArena.Decor/DecorRoomLight.cs). These rules apply on top of the solver described above.

- **Neutral light, coloured materials.** The colour of a surface is its pigment times the grade of the variant, the lamp, the tint of its district, the warmth control and the ambient light. Lamp and district tints stay close to neutral. A lamp throws a paler light than its glass shows. A room therefore keeps the contrast between its materials.
- **Even lamps.** Ceiling lamps are spaced across the whole map. Tunnels and dead ends without a lamp or sky get one.
- **Glow with an effect.** Glowing strips in rails, panels and piers light the floor and wall around them. Local reflections use the measured light of the room.
- **Samples where a room can see.** A light sample that falls into the hollow under a stair, behind a panel or into a solid moves to a visible place on the same face, or takes the mean of its neighbours. Before this, stair strings showed a row of black triangles.
- **Samples that follow the size of the face.** A face holds its light in a square grid. Large faces used to have 8 × 8 samples whatever their size, so one sample could stand for several metres of floor. They now have about one every 64 map units, from 8 × 8 up to 24 × 24. Small faces keep 2 × 2 or 4 × 4.
- **No seam between two faces.** A floor often runs on from one face into the next, and each stores its light at the middle of its own samples. [DecorSeams](../src/VortexArena.Decor/DecorSeams.cs) gives the outer samples on both sides the light at the seam. It stops at corners, steps and anything that blocks light between the two.
- **No drawn truss under skylights.** The light filter used to paint the shadow of a roof truss that was not there. The shadow now comes from the geometry alone.

The bake uses half the processor cores, so the editor stays responsive. It is most of the time of a solve and is saved in the baked cache.

### What keeps the live shadows cheap

Measured on an RTX 3080 at 1600 × 900 with four samples of anti-aliasing, these four choices brought Fuse in Stone Keep from a median of 5.1–7.4 GPU milliseconds per view to 3.6–4.6. The pictures before and after differ by less than one percent.

- **A shader that casts shadows must not read the clock and also move vertices or discard pixels.** Godot keeps the shadow map of a lamp until something in its reach changes. It treats a mesh as changing all the time when its shader reads `TIME` and also writes `VERTEX` or uses `discard`. Godot looks at the text of the shader, not at what it does for one mesh. One shared shader for stone and leaves therefore kept every lamp shadow of every map redrawing in each frame. Masonry and joinery now use [`FixedLitInstance`](../game/decor/EditorDecorShader.cs), which has neither. Foliage casts the shadow of its resting pose through `CutoutShadowInstance`. The cutaway and the split view cut a mesh open, so `SelectClipping` switches to the full shader while one of them is on.
- **Coarse cross-room shadow casters and merged decoration batches.** Visible kit meshes cast nothing. Solid kit casters merge across rooms into uniquely named `RoomShadow_*` blocks (coarse `1536 × 1536 × 2048` blocks for bold casters deeper than 12 units; tighter `768³` blocks for shallow 2–12 unit trim so `VisibilityRangeEnd` still culls distant trim from outer sun cascades), and opaque world shadow casters merge `1024³` cells into `2048³` `VmapShadow_*` super-blocks. Visible kit pieces share `ShaderMaterial` instances across identical effective finishes and merge across rooms in matches; surface skins (`DecorSkinBatcher`) merge across rooms within coarse map-anchored cells while carrying per-vertex wall landing levels in `CUSTOM0` (`surface_levels`) and separating sunlit from shaded surfaces so `ShadeFromSun` retains `ShadedLayerMask` on indoor geometry.
- **No soft disc on the sun.** The sun has four cascades and a fixed blur, and its angular size is zero. It used to be 0.53 degrees. At this scale that widened an edge by one map unit at most, and the filter cost as much as all the shadow maps.
- **The map itself is the rest.** World shadow super-blocks (`VmapShadow_*`) reduce plain-wall shadow submissions 2–4× across all four sun cascades while keeping the same shadow geometry.

### What a decorated map costs

Solarium is an expensive map to decorate, with a wide pool and long views across the whole arena. These are Linux Release-export matches with eight bots on an RTX 3080 (1,815–1,920 MHz boost clocks, 84–100% GPU load) and a Ryzen 5 3600, Foundry style, measured over 25 seconds of post-load play in late December 2026 (with baked static occluders, PVS culling, and the 4K fragment/water optimizations active). "Before" is the same map and style in the previous version of the generator.

| Solarium · Foundry | 2560 × 1440 | 3840 × 2160 | Against before, 4K |
|---|---:|---:|---:|
| Before | 159 fps | 88 fps | |
| Balanced | 357 fps | 209 fps *(206–211 across two runs; 4.5–4.7 ms GPU)* | 2.4 × |
| Balanced, resolution scaling at 75 % (FSR 1) | not measured | 267 fps *(3.6 ms GPU; 197 fps with FSR 2.2)* | 3.0 × |
| Fast | 483 fps | 260 fps *(3.9 ms GPU)* | 3.0 × |
| Fast, resolution scaling at 75 % (FSR 1) | not measured | 413 fps *(2.1 ms GPU; 244 fps with FSR 2.2)* | 4.7 × |
| The map without any decoration | 584 fps | 387 fps *(2.2 ms GPU)* | 4.4 × |

Runs of one build differ by up to 15 percent. The last row is the ceiling: players, weapons, items, the head-up display and the map's own geometry take that long whatever the decoration does. Resolution scaling is a player's setting (Settings → Video, or `r_viewscale` + `r_upscaler`). It draws the world at a lower resolution and enlarges it, and leaves the head-up display sharp; at 4K on an RTX 3080, default FSR 1 (`r_upscaler 1`) delivers full scaling gains (`267` / `413` fps), whereas optional FSR 2.2 (`r_upscaler 2`) adds ~1.5–1.8 ms of output-resolution temporal reconstruction overhead that offsets 75 % scaling. The lighting preset belongs to the map.

At 4K a Release frame of Balanced takes ~4.8 ms (~4.5–4.7 ms GPU, down from 5.6 ms prior to the 4K shader/water and baked-folding passes) and a frame of Fast takes ~3.9 ms. Earlier ablation of one part at a time from the same view showed where the 5.6 ms / 4.0 ms baseline went:

| Without | Balanced | Fast |
|---|---:|---:|
| All decoration | −3.3 ms | −1.7 ms |
| Water | −0.4 ms | −0.4 ms |
| Anti-aliasing | −0.5 ms | −0.9 ms |
| Head-up display | not measured | −0.3 ms |
| A quarter of the resolution each way | −1.9 ms | −1.5 ms |

What brought the cost down, in the order of what it saved:

- **Faces are cut only where something covers them.** The importer removes the parts of a wall that are buried in another solid. It also cut faces that only came near a solid, and kept the cuts. A model that is compiled into a map has one collision brush for each of its triangles, so four crates on Solarium turned into a million slivers. [VmapFaceCulling](../src/VortexArena.Formats/Vmap/VmapFaceCulling.cs) now hands back a face whole when nothing was taken from it, and such models are drawn from their own mesh. Solarium went from 1,419,618 to 154,882 triangles, Finalrage from 943,649 to 196,442, Stormkeep from 199,404 to 78,797 and Warfare from 174,987 to 69,737.
- **Rooms out of sight are not drawn.** A map compiled with a visibility table knows which rooms can see each other. Decorated maps used to ignore the table, because their world is rebuilt from brushes. `r_pvs_cull` now covers them too.
- **Each surface compiles the shader it needs.** One shader paints every surface of every style, and each pixel used to walk through its switches. [`EditorDecorShader.Specialise`](../game/decor/EditorDecorShader.Exact.cs) writes the settled switches of a material into its text — including per-pattern `paving`, compile-time dead-fetch guards (`full_material_cover`, `has_normal_map`, `has_glow_map`), and `surface_attributes`-gated support/pipe paths — so the compiler removes unused branches and lowers 4K register pressure.
- **Lean 4K fragment shading and water passes.** Profiling 4K Balanced Solarium (`3840 × 2160` internal, 4× MSAA on RTX 3080) showed `Render Opaque Pass` accounted for ~55% of the GPU frame (`3.60 ms` of `6.92 ms` at P0, while all four sun shadow cascades took `0.27 ms`). Replacing 8-corner ALU 3D value noise with a 64³ L1-cached hardware-trilinear `ImageTexture3D` volume (`noise_vol`), unrolling the triangular material lattice into warp-coherent 1/2/3-tap paths with a zero-parallax `decor_material_flat` path for paved floors/ceilings, skipping dead base-texture fetches when `full_material_cover` holds, filtering `decor_radiance` probes per material AABB, and caching water caustics + scalar depth unprojection (`depth_z`) in [`VmapLiquids.Shaders.cs`](../game/vmap/VmapLiquids.Shaders.cs) cut 4K Balanced Solarium `Render Opaque Pass` from `3.60 ms` to `1.82–1.90 ms` (-47%), water transparent pass from `0.56 ms` to `0.34 ms` (-39%), and 120-frame median GPU time from `6.84 ms` to `4.64 ms` (-32%).
- **A baked surface does no live specular or bump when out of light range.** On Fast, every surface sets `baked_light` and skips live specular and bump. On Balanced runtime matches, [`DecorRoomLight.MaterialReceivesLiveWorldLight`](../src/VortexArena.Decor/DecorRoomLight.cs) also folds `baked_light` per material for shaded indoor surfaces and spatial kit cells outside the reach of both the directional sun and every world-affecting local theme light (including spotlight emission-plane checks), skipping `decor_bump` and Forward+ GGX specular while preserving baked irradiance, `own_ambient`, and `decor_radiance` reflections (36/133 materials folded on Solarium Foundry, visual diff `MAE = 0.11 / 255`).
- **Original-lit decorated maps cap live world-affecting theme lights.** Because Legacy lighting already bakes room fixture irradiance into `decor_lighting_tex`, runtime matches cap live theme `OmniLight3D` nodes to 8 total (`LegacyRuntimeMaxDynamicLights`) with at most 4 illuminating world geometry (`LegacyRuntimeMaxWorldLights`, excess lights culled off `EditorLighting.WorldLayers` so they still light players and items) and tighter 1,200–1,800 unit distance fade.
- **Effects that did not show were removed from Balanced.** Screen-space reflections, blended cascades and the wide lamp shadow remain on High.

`DecorReview.tscn` with `cost` prints the second table for any map and style.

## Asset audit

- With the scoped packs and shared shaders, 25 Runningman faces lacked `textures/map_glowplant/biolumi2_blue` and five Fuse faces lacked `textures/map_space-elevator/hangwires`. Both shader definitions were present. Their DDS payloads belong to two other locked packs. A full install already supplies them. To stage only the four required image entries from a local mirror into a scoped install, run `python3 tools/data/lighting-textures.py "$PACKS" data/maps/lighting-textures.pk3`. It verifies both donor hashes, refuses to overwrite the destination, and copies no levels. The generated pack stays local.
- After staging, `r_missingtextures runningman` and `r_missingtextures fuse` reported zero missing and zero partial textures across 4,427 and 6,292 faces. Three stock versus compatibility views per map matched at all 2,160,000 pixels. Both paths share the renderer. This test checks asset resolution and render consistency.
- Camera rays from the Runningman spawn identified two additional visible artifacts. The white pillar strip hit `textures/decals/scorch02` and the black rectangle hit `textures/effects_healpod/healpod1_d`. These images were present. Enhanced now multiplies the scorch mark over the lit wall and draws the scrolling heal effect with source-alpha additive blending.
- The menu and game warmers enumerate the item registry and use the same `StartItem.ResolveModelPath` as spawn. The bare `buff.md3` became a nonexistent `models/items/buff.md3`. Speed and Invisibility now reference the shipped `models/relics/relic.md3` with skins 9 and 12. The editor log no longer reports the missing model.
- On a source import, the editor and headless tools resolve the mounted shader’s editor image, then diffuse stage, then the material itself. The CPU header reader handles packed DDS and PNG, JPEG, TGA and PCX. Each import owns its size cache. A missing or unreadable image retains the 64 × 64 fallback. Reload source files after installing previously missing assets. The map stores dimensions with the original classic definition and preserves the plane points for a parallel translation only when they reconstruct the new plane exactly. Reprojection and tilted planes use the edited brush primitive matrices.

## Tests and reproducibility

The updated [q3map2 procedure](LIGHTING-PATHS.md) compared 13 fresh compiler cases and four release imports. The 128 × 32 fixture tests a ceiling lowered from 192 to 184. Before preserving the translated plane points, the independent reference found three different bytes in BSP lump 2. After the correction, all 17 comparisons matched over 53,280,488 BSP bytes. The test also verifies decoded directions, light pages, vertex lighting, lightmap coordinates and grid data. This establishes the measured cases only. A shipped BSP import does not reconstruct its original source build.

Changing the quality setting changes the canonical document hash. The Enhanced atlas requires blob version 4 and the decoration cache uses `decor-transport-v2`. The compiler uses separate blobs. Rebuild Enhanced caches after changing art revisions. Changing the external compiler assets requires rerunning the offline tool.

Use the compiler, pack installation and client reservation steps in [Lighting editable maps](LIGHTING-PATHS.md). The gallery uses the isolated art integration. To repeat it, apply the supplied art patch to a clean copy of the lighting result, build Debug there and enter the following commands there. Set `GODOT` to the 4.6.3 .NET binary. Set `VK_DRIVER_FILES` to the local NVIDIA Vulkan ICD when the host also exposes software Vulkan. Coordinate client use first. The loop stops if a client is already present. Preserve each run's images before the next launch.

```sh
set -eu
work=$(mktemp -d "${TMPDIR:?}/light-review.XXXXXX")
export XDG_DATA_HOME="$work/xdg" XDG_CONFIG_HOME="$work/config"
export XDG_CACHE_HOME="$work/cache" VORTEX_USERDIR="$work/user"
export DOTNET_ROLL_FORWARD=LatestMajor
dotnet build VortexArena.csproj -c Debug -m:3
for quality in 1 2 0; do
    if pgrep -fl 'Godot_v|darkplaces' || pgrep -ax 'godot|VortexArena'; then exit 3; fi
    mkdir "$work/$quality"
    xvfb-run -a -s '-screen 0 1920x1080x24' "$GODOT" --path . --render-thread safe \
        --resolution 1920x1080 --audio-driver Dummy --disable-vsync \
        res://game/decor/DecorReview.tscn -- runningman jungle_ruin 0 survey \
        "lighting=enhanced 24 8 6 2 $quality" measure > "$work/$quality/review.log" 2>&1
    cp screenshots/runningman-jungle_ruin*.png "$work/$quality/"
done
```

The supplied integration patch contains the newer contact texture adaptation. The actual game check uses the Balanced package with its sibling `runningman.vmap.cache/baked.vcache` and the same mounted data. Use the match and editor commands in [Lighting editable maps](LIGHTING-PATHS.md) with 1280 × 720, `--fixed-fps 30` and `--screenshot-frames 52`. The editor's 207 map checks matched the stock import record for record with mounted `scripts/entities.ent`. They include 56 step warnings, 21 narrow passages, two entity placement warnings and 128 buried-face notices.

Use these CPU commands in the lighting checkout with the four locked map packs, the SDK and compiler described in the main guide.

```sh
export DOTNET_ROLL_FORWARD=LatestMajor
dotnet build VortexArena.csproj -c Debug -m:2
test_project=tests/VortexArena.Tests/VortexArena.Tests.csproj
VX_LIGHTING_PACKS=1 dotnet test "$test_project" -m:2 \
    --filter 'FullyQualifiedName~MapLighting|FullyQualifiedName~VmapLightmapAtlasTests|FullyQualifiedName~DecorCliAndPolicyTests'
dotnet test "$test_project" --no-build \
    --filter 'FullyQualifiedName~PowerupRelicsResolve|FullyQualifiedName~Image_Headers_Give|FullyQualifiedName~VmapImportTests|FullyQualifiedName~DecorRendererModelTests|FullyQualifiedName~DecorUiModelTests|FullyQualifiedName~DecorSolverFairnessTests|FullyQualifiedName~VmapBuildCacheTests.Tier2|(FullyQualifiedName~LightGridLayoutTests&FullyQualifiedName!~Real_Map)|(FullyQualifiedName~BspReaderLayoutTests&FullyQualifiedName!~RealMap)'
python3 tools/q3map2-bake.py "$Q3MAP2" --check --check-packs
```

### Verification limits

The lighting checkout passed 54 focused and 69 regression cases, with no skips. The Debug lighting build reported 40 warnings and the integrated build reported 51, both with zero errors. The mounted tests checked cache reuse for Fuse, Final Rage, Catharsis and Runningman. The default server-threaded integrated editor and match both loaded the final cache and exited with status 0. Earlier, a match timed out after saving a frame, and an editor retry timed out during precaching while host load was high. Neither failure reproduced in the final pair. This does not establish that intermittent teardown problems are fixed.

The live editor check used a saved document. It did not automate button clicks. The Enhanced package has no compiler light grid. Dynamic models use the PBR and sun fallback, which leaves the red weapon much darker than the nearby floor. Compiler compatibility uses its own grid. Mobile and OpenGL fallbacks were not timed in this review.
