# Lighting editable maps

**Use a compiler bake for a q3map2 result.** On the five controlled scenes, the saved atlas reproduced q3map2's RGB within one 8-bit level at every matched position. That measures storage and reprojection. The independent direct preview missed bounce and some shadow edges. On Runningman its mean absolute error reached 78.86 levels. Neither measurement establishes whole-map or rendered-frame parity.

**Enhanced** traces visibility, contact occlusion and one diffuse bounce on the CPU, then adds a limited number of live lights with raster shadows. The map chooses the path. Existing maps without a setting retain their original lighting.

## What changed

At decoration revision `f73636d4e4243068e9cc3a10b1928350b5675f1f`, the editor could bake vertex lighting or a brush atlas, while the normal editable-map match built the world in flat mode. Decor used small fixture masks, an ambient term and unshadowed preview lights. The map compiler, editor and decor had different exposure and cache assumptions. See the [original gap review](../planning/editor-lighting-q3map2-gaps.md) and [editor implementation notes](../planning/lighting-implementation-2026-08-05.md).

The new paths share a saved worldspawn field, the editor and runtime brush atlas reader and versioned caches. Enhanced decoration evaluates the same lighting after the solver's fairness pass in the editor, the headless tool and a match. Ordinary compiled BSP matches retain their existing renderer.

The game defaults to DarkPlaces display-space arithmetic. Editable brush atlases store normalized linear values. The base and blend shaders restore display values for the texture and the lightmap before multiplying by the game's 2× lightmap scale and adding glow. With `r_darkplaces_colour 0` the product stays linear in Forward+. Authored decorative skins and foliage convert their linear light and albedo for a display-valued frame buffer after weathering and contact shading. They use a separate theme response without the brush multiplier. The standalone preview uses linear rendering and the game applies additional scene effects.

## Select and save

In **F8 → Style → Map lighting**, choose **Original**, **q3map2** or **Enhanced**. These are undoable edits to `_vx_lighting`. A button chooses the defaults. The editor console accepts the following values with lighting preview enabled (`cl_editor_lighting 1`).

| Command | Effect |
|---|---|
| `editor_lighting q3map2 8` | Load a matching compiler projection or use the direct preview. |
| `editor_lighting enhanced 24 8 6 2` | Use 24 Quake units between brush samples, eight secondary rays per sample, up to six local lights and two local shadow maps. |
| `editor_lighting enhanced 32 0 0 0` | Keep traced direct visibility. Disable the diffuse gather, contact rays and live local lights. |
| `editor_lighting legacy` | Restore original behavior. |
| `editor_rebake` | Request a fresh native preview. The game never launches an external compiler. |

Spacing accepts 4–128 units. Each brush chart has 4–256 samples per axis, including endpoints. The decor masks use their own grid. Enhanced accepts 0–32 secondary rays, 0–24 local lights and 0–8 local shadows, capped by the light count. Lower the ray count to reduce solve time. Lower the light and shadow counts to reduce rendering work. A theme sun is additional and needs a nonzero shadow budget for its live direct light. With zero shadows, indirect sunlight can still be gathered. Only the map author changes these settings.

Save after the editor reports a finished atlas to retain the brush bake. Saving during a solve keeps the setting but cannot publish the unfinished result. Use an explicit `.vmap` path in a match, since a bare name can prefer the installed BSP. Distribute the map and its adjacent `.vmap.cache/baked.vcache` together. Use the offline workflow again after changing the source map or compiler assets.

## Compile and compare

The reference is NetRadiant q3map2 `2.5.17n-git-c00084bc`, revision [c00084bc741a16438e9257dc5a64da989085532f](https://gitlab.com/xonotic/netradiant/-/commit/c00084bc741a16438e9257dc5a64da989085532f). The native implementation follows [CreateEntityLights and LightContributionToSample](https://gitlab.com/xonotic/netradiant/-/blob/c00084bc741a16438e9257dc5a64da989085532f/tools/quake3/q3map2/light.c) and the [Xonotic game profile](https://gitlab.com/xonotic/netradiant/-/blob/c00084bc741a16438e9257dc5a64da989085532f/tools/quake3/q3map2/game_xonotic.h). I built the unmodified source on Linux with GCC, using the lighting sources listed in NetRadiant’s `tools/quake3/CMakeLists.txt` and the version string above. The executable had SHA-256 `afd85ed5a681bf6fd4bd893962bc33dcdc7c3b66361ce6b082ba2339dd3886e6`. Toolchain changes can change the binary hash. The compiler is an external authoring tool and is not bundled.

From the repository root, set `Q3MAP2` to the executable built from that revision. Use trusted source maps and a game root containing `data/` with the source shaders and textures.

```sh
python3 tools/q3map2-bake.py "$Q3MAP2" --check
python3 tools/q3map2-bake.py "$Q3MAP2" "$SOURCE_MAP" "$OUTPUT_VMAP" \
    --base "$GAME_ROOT" --spacing 8 --bounce 2
```

The wrapper stages a copy in a temporary game directory, runs BSP construction with `-meta -samplesize 8`, visibility, then `-light -deluxe -patchshadows` with the specified bounce count. It uses `-game xonotic -threads 1 -fs_nohomepath -fs_nomagicpath`. It rejects leaks and compiler failures. With `--check` it creates five sealed rooms with a constant grey texture, uses zero bounces except on the last scene, and checks coverage and errors. For a precompiled matching BSP with internal pages, use `./vx light "$SOURCE_MAP" "$OUTPUT_VMAP" "q3map2 8" --compiled "$BSP"`. Without `--compiled`, the command produces the native approximation.

### What the numbers measure

Each editable brush chart supplies world-space sample positions, called luxels. A short ray perpendicular to the plane must find a compiled flat or mesh triangle within 0.125 units and with absolute normal agreement of at least 0.995. The importer interpolates triangle lightmap coordinates, bilinearly samples the RGB page at texel centers and converts sRGB to linear. It also reads direction pages where present. The reader and the measurement share this projection. The native solver calculates direct light independently using the same world positions. The stored comparison reloads the serialized atlas, decodes the square-root encoding and compares in 8-bit sRGB. Mean absolute error (MAE) and maximum error are over all matched red, green and blue channels, with no tolerance removed.

| Scene | Matched / chart luxels | Native MAE | Native max | Stored MAE | Stored max |
|---|---:|---:|---:|---:|---:|
| Point | 5,478 / 13,300 | 0 | 0 | 0.06462 | 1 |
| Two colored lights and angle scaling | 5,478 / 13,300 | 0 | 0 | 0.07205 | 1 |
| Targeted spotlight | 5,478 / 13,300 | 0.04874 | 13 | 0.01406 | 1 |
| Solid blocker | 6,302 / 14,124 | 0.21882 | 99 | 0.02475 | 1 |
| Same blocker, two bounces | 6,302 / 14,124 | 14.50175 | 107 | 0.11060 | 1 |
| Runningman release, external pages | 461,059 / 680,846 | 78.86378 | 255 | 0.23518 | 1 |
| Fuse release, external pages | 823,555 / 949,878 | 44.82870 | 255 | 0.14535 | 1 |
| Final Rage release, external pages | 385,697 / 618,881 | 36.20446 | 255 | 0.12519 | 1 |
| Catharsis release, external pages | 1,689,926 / 3,463,403 | 68.76417 | 255 | 0.22407 | 1 |

The five controlled scenes cover 29,038 positions and 87,114 channels. The four release comparisons use the existing external pages and cover 3,360,237 positions out of 5,713,008 editable chart samples. Runningman's BSP reports `2.5.17n-git-b4b295d`, eight bounces, four samples and dirt.

A rectangular editable chart can extend outside the visible polygon, and the compiler can strip faces or split surfaces. Unmatched samples use native lighting and are excluded from the statistics. A mismatch with zero coverage fails. Partial overlap cannot prove that a user-supplied BSP belongs to the input. These coverage fractions measure the chart grid. They do not describe the percentage of visible pixels covered. The audit does not measure direction-map error, shading after normal maps, post-processing, or final pixels.

### Reproduce the release comparison and the enhanced version

Use the locked `maps-2026.08` packs, Bash, unzip and ImageMagick. External `-deluxe` pages must be square RGB8 pairs ordered by raw page number, starting with the lightmap. The loader checks the count and resolution. Keep the images in the original order and orientation.

```sh
work=$(mktemp -d "${TMPDIR:?}/lighting.XXXXXX")
unzip -q data/maps/runningman.pk3 maps/runningman.bsp 'maps/runningman/lm_*.png' -d "$work"
bsp="$work/maps/runningman.bsp"
convert "$work"/maps/runningman/lm_*.png -depth 8 "rgb:$work/pages.rgb"
mkdir -p "$work/compiled" "$work/enhanced"
./vx light "$bsp" "$work/compiled/runningman.vmap" "q3map2 8" \
    --compiled "$bsp" --deluxe-rgb "$work/pages.rgb"
./vx decorate "$bsp" --style jungle_ruin --lighting "enhanced 24 8 6 2" \
    --detail 0.92 --greenery 0.86 --wear 0.72 --clutter 0.36 --seed 47 \
    --keep-custom-lights false --keep-custom-textures false \
    --out "$work/enhanced/runningman.vmap" --bake-cache --json
```

For the other three release comparisons substitute `fuse`, `finalrage` or `catharsis` for `runningman` in the extraction and light commands. Each map needs its own RGB file or a fresh extraction. For enhanced brush lighting without a replacement theme, use `./vx light "$bsp" "$OUTPUT_VMAP" "enhanced 24 8 6 2"`. The tool requires a separate output file. The two Runningman commands above produce different maps and serve different comparisons.

## What is traced

| Stage | Actual work and limits |
|---|---|
| Compiler result | q3map2 performs the light stage offline. Vortex transfers matching samples into editable brush charts. The external tool is never run from gameplay or from an untrusted map. |
| Direct preview | The native CPU solver traces occlusion segments for point lights and targeted cones. The Xonotic profile scales intensity by 7,500, uses a 16-unit minimum distance and supports color normalization, angle scaling, extra distance and linear attenuation. Compiler radiosity, area emitters, shader suns, style layers, exact filtering and sample nudges are outside this preview. |
| Enhanced gather | A bounding volume hierarchy accelerates real two-sided ray/triangle intersections. Each cosine-weighted secondary ray stops at its nearest surface within 768 units. A second visibility test determines what lights that surface receives. Energy is weighted by approximate diffuse reflectance. This is one static bounce. Nearby hits within 56 units reduce ambient light and a fraction of the direct term. A low floor keeps crevices legible. No energy travels between samples solely because they are near each other. |
| Decoration | The solver traces surviving foreground prop and foliage meshes as well as the underlying world. Fixtures can illuminate visible surfaces across room boundaries. Post-fairness lighting goes into RGB of `decor_lighting_tex` with visibility in alpha. The shader limits leaf emission and specular response. These small grids, ambient floor, sky term and fixed reflectances are approximations. |
| Live lighting | Godot omni lights and the theme sun use raster shadow maps. The enhanced sun belongs to the decoration renderer so the game's model-shadow settings cannot redirect it. Non-glass kit meshes cast shadows and soft growth casts on both sides. Shadowed primary sources reserve part of their baked intensity for the live term. Unshadowed local lights exclude the world layer. Spot cones and negative sources stay baked. The split, shadow bias, attenuation, falloff and dynamic range are approximate. There is no hardware ray tracing, per-frame ray tracing or multi-bounce path tracer in the game. |

Rays see drawable triangles, including tessellated patches and block meshes. Cutout alpha, translucent transmission, moving geometry, animated foliage and full structural kit detail are not represented in the static trace. Only editable planar brush charts receive the compiler projection. Generated decor, curved patches, blocks and player models do not acquire exact compiler shading. In a themed q3map2 preview generated fixtures are estimated separately. The compiler measurements concern brush data only.

An enhanced theme replacing map lights uses the solved masks and live fixture rig instead of baking the old world emitters beneath it. With **Keep custom lights** enabled the map lights supply the rig. Shadow or ray budgets can be zero. On a missing or invalid brush cache the game tries a native bake, limited to 24 atlas pages and an estimated 16 million sample/light evaluations on synchronous load. Over budget it logs a live fallback. For larger maps precompute the atlas or increase spacing. Rebuilding a missing decor solution can still be expensive. These controls do not guarantee a frame rate.

## Invalidation and integration

- The canonical document hash covers geometry, lights, material keys, blend maps, recipe and the complete `_vx_lighting` value. For a projection, `_vx_light_source` records hashes of the compiled BSP and any external page bytes. Changing external files requires rerunning the importer. The game does not watch the authoring directory.
- Version 2 of the lightmap blob carries normalized native data. Version 3 carries a compiler projection with native coverage for misses. Readers check the document hash, blob version, atlas format, page count and spacing. The editor logs which source it used. A forced preview cannot replace a valid offline projection on an unchanged save.
- The editor cancels superseded atlas jobs, waits for 240 ms of stability before taking a snapshot, and checks the document and edit revisions before publishing or saving. The disk hash can be reused for the exact snapshot immediately after the engine adds collision model keys. Undo, brush, entity, block, recipe and blend edits invalidate the current snapshot. Saved themed maps transfer their solution to the editor renderer on open, including outside F8. The capture hook waits for pending lighting work.
- Decor cache keys include theme content and a versioned transport identifier, in addition to the document hash. Changing the document clears stale companion blobs before updating the in-memory cache. The new paths re-solve the full layout on room edits since light can pass through a doorway.
- This branch starts at `f73636d4`. Integrating the separate art pass requires retaining its solver placement, borders, weathering and foliage changes, and calling `DecorMaskFrame.BakeLighting` once after fairness. Retain a single cast-shadow decision per batch. The art pass also transfers skin irradiance and occlusion to kit vertices through a shared 3D texture. Use the normalized mask values once there. Do not multiply an already attenuated contact term twice or reapply the old fixture gain. Review the leaf-emission guard after the updated foliage shading. The paired captures predate the art pass's rooftop vine placement fix.

## Verification

With the four pinned packs installed in `data/maps`, run from the repository root. The opt-in tests verify each pack hash, generate an enhanced decorated map, reopen the file, then require a runtime cache hit, a matching solution fingerprint and a passing fairness report. With `VX_LIGHTING_PACKS` unset, only the fixture tests run. These commands use the latest installed .NET runtime when .NET 8 is unavailable.

```sh
dotnet build VortexArena.csproj -c Debug -m:2
VX_LIGHTING_PACKS=1 DOTNET_ROLL_FORWARD=LatestMajor dotnet test \
  tests/VortexArena.Tests/VortexArena.Tests.csproj -m:2 \
  --filter 'FullyQualifiedName~MapLighting|FullyQualifiedName~VmapLightmapAtlasTests|FullyQualifiedName~DecorCliAndPolicyTests'
DOTNET_ROLL_FORWARD=LatestMajor dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj \
  --no-build --filter 'FullyQualifiedName~DecorRendererModelTests|FullyQualifiedName~DecorUiModelTests|FullyQualifiedName~DecorSolverFairnessTests|FullyQualifiedName~VmapBuildCacheTests.Tier2'
```

The first command group passed 39 lighting, atlas, policy and pack cases. The second passed 42 renderer, editor model, fairness and cache regression cases. The final incremental Debug host build reported 36 warnings and zero errors. The earlier build that also recompiled dependencies reported 50 warnings.

| Enhanced Jungle Ruin | Solved surfaces | Pieces | Solved lights | Cache and fairness |
|---|---:|---:|---:|---|
| Fuse | 3,996 | 2,909 | 123 | Passed |
| Final Rage (`finalrage`) | 3,331 | 1,316 | 21 | Passed |
| Catharsis | 12,795 | 4,862 | 16 | Passed |
| Runningman | 2,717 | 1,778 | 51 | Passed |

These are solved source counts. The live renderer uses the smaller budget. The two-room tests separately check red spill through an opening, a wall behind a pillar receiving reflected red without direct light, and the lack of red transfer after sealing the opening. Other tests cover first-hit occlusion, zero rays, external lightmap and direction indexing, corrupt caches, deterministic atlas bytes and changes to light, geometry, source and budgets.

### Runningman visual check

Reserve the shared client first. Before each launch, check `pgrep -fl 'Godot_v|darkplaces'` and `pgrep -x 'godot|VortexArena'` on the host. Wait for other jobs to exit. Use a Debug build and the Godot .NET executable. The review scene exports its own viewport and exits. Set `MODE` to `legacy`, then repeat with `enhanced` after copying the first capture set. The second run uses the same output names.

```sh
xvfb-run -a -s '-screen 0 960x540x24' "$GODOT" --path . --render-thread safe \
    --resolution 800x450 --audio-driver Dummy res://game/decor/DecorReview.tscn \
    -- runningman jungle_ruin 0 survey "lighting=$MODE"
mkdir -p screenshots/lighting
for f in screenshots/runningman-jungle_ruin*.png; do
    cp "$f" "screenshots/lighting/$MODE-${f##*/}"
done
```

The paired survey used spawn 0, seed 47, Jungle Ruin / Canopy, detail 0.92, greenery 0.86, wear 0.72, clutter 0.36 and replacement lighting and textures. Both runs produced 1,778 pieces with 184 fairness adjustments and 17 removals. Godot 4.6.3 Forward+ used Vulkan llvmpipe software rendering. The five exported views show the spawn, stairs, doorway, corner and room. They do not establish performance on a hardware GPU.

In the 800 × 450 corner image, the sampled leaf darkened more than the surrounding surfaces. A single glowing fixture retained nearly the same brightness. These are fixed rectangles, including any background in the rectangle. Wind can shift leaves. A sample of displayed luma is different from physically measured light.

| Region, width × height + left + top | Original | Enhanced |
|---|---:|---:|
| Leaf, `10x8+161+40` | 145.35 | 103.66 |
| Leaves and wall, `160x74+145+0` | 101.84 | 81.95 |
| Lamp, `16x14+178+127` | 249.51 | 249.41 |
| Recess, `35x100+415+208` | 43.07 | 41.14 |

```sh
convert "$CORNER_PNG" -crop 10x8+161+40 +repage -grayscale Rec709Luma \
    -format '%[fx:mean*255]\n' info:
```

### Inspect the actual map in a match and editor

Use the same client reservation and checks as the survey. Run a single invocation at a time. Set `MODE` to `compiled` or `enhanced` for the two files created above. Set `TYPE` to `dm` or `editor`. Use an available local port. A fresh user directory keeps the test independent of personal video and editor settings.

```sh
export XDG_DATA_HOME="$work/data" XDG_CACHE_HOME="$work/cache" XDG_CONFIG_HOME="$work/config"
xvfb-run -a -s '-screen 0 960x540x24' "$GODOT" --path . --render-thread safe \
  --resolution 800x450 --audio-driver Dummy --map "$work/$MODE/runningman.vmap" \
  --gametype "$TYPE" --observe "896 -328 246 135 4.57" --port 26739 \
  --cvar sv_public 0 --cvar cl_welcome 0 --cvar cl_frameprofiler 0.0 \
  --cvar cl_editor_tour_done 1 --cvar cl_editor_hud_scale 0.75 --cvar cl_showfps 0 \
  --cvar cl_editor_workspace_default fly --cvar cl_editor_hints_mode 2 \
  --cvar cl_editor_lighting 1 --cvar vid_width 800 --cvar vid_height 450 \
  --no-save-config --screenshot "$work/$MODE-$TYPE.png" --screenshot-frames 38 \
  --quit-after-seconds 150
```

Inspect the log for `compiler-projected Q3Map2` on the compiler path and for a decoration cache hit with `jungle_ruin/canopy` on the enhanced path. An ordinary launch without the observer and first-run settings can capture the welcome dialog or editor tour. Match and editor frames use different interfaces. The paired decoration survey controls the materials and camera more tightly. The Debug profiler treats its default string `0` as enabled. Passing the numeric equivalent `0.0` records a deliberate override and removes the graph from these frames.

Both final enhanced startups reported the same 1,778 pieces, six live local lights, two local shadow maps and a shadowed sun. Both compiler startups loaded a projection. One earlier multi-run command lost its virtual display during enhanced startup (`X connection to :105 broken`, exit 143). I discarded that attempt and verified separate successful launches. The final five startups and two survey runs wrote their images and exited successfully. The editor checks exercised loading a saved choice in Fly. They did not exercise clicking a selector, undoing it or saving through the graphical interface.

### How close does the editable map look?

Repeat the deathmatch capture with `--map runningman` and a separate output path for the released BSP. Both captures used the same pinned observer and the default DarkPlaces display mode. The editable version loaded the projected atlas with 3,872 charts. The editor logged the same compiler source. The first match check caught a very dark display even though the atlas bytes passed. Applying the game's colour conversion and lightmap scale raised mean luma in the central band from 5.14 to 63.47.

| Rectangle in the 800 × 450 match | BSP luma | Editable luma | RGB MAE | Largest channel difference |
|---|---:|---:|---:|---:|
| Central band, `800x250+0+159` | 65.54 | 63.47 | 5.79 | 225 |
| Floor, `100x55+60+315` | 67.92 | 70.02 | 2.81 | 60 |
| Center pillar and wall, `150x66+378+108` | 76.26 | 53.63 | 24.15 | 214 |

These numbers compare rendered RGB8 pixels in the two match frames. They include differences in geometry, material response, pickups and effects at different animation times. The pillar remains visibly darker. The stock loader also reported one unresolved texture on 25 faces with the scoped packs, and startup logged a missing `models/items/buff.md3` preload. Neither warning prevented the captures. The controlled compiler measurement above isolates the bake more closely.

Use the same luma command as for the leaf sample. To reproduce the channel differences set `BSP_PNG`, `COMPILED_PNG` and `RECT` to the two match images and one rectangle from the table.

```sh
convert "$BSP_PNG" "$COMPILED_PNG" -alpha off -crop "$RECT" +repage \
  -compose Difference -composite -format '%[fx:mean*255] %[fx:maxima*255]\n' info:
```
