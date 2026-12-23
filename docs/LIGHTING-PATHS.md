# Lighting editable maps

See [Lighting quality and performance](LIGHTING-QUALITY.md) for the newer decoration integration, quality presets, updated material dependencies and measured GPU costs. The earlier captures and counts below describe the original art snapshot unless indicated.

**Compatibility mode uses q3map2 itself.** The offline tool runs the compiler on a source map or imports a finished Quake 3 binary space partition (BSP) map with its lighting pages. The editor and game draw that compiled world through the regular BSP renderer. The editable document still owns collision, entities and edits.

Thirteen fresh compiler comparisons and four pinned release imports matched the complete reference BSP byte for byte. The decoded lighting also matched. The gate checks all samples, including direction maps, vertex lighting, lightmap coordinates and model probes. The tests establish exact agreement for those inputs and settings. They cannot establish universal equivalence for every compiler revision, map or renderer.

**Enhanced** traces visibility, contact occlusion and one diffuse bounce on the CPU, then adds a limited number of live lights with raster shadows. The map chooses the path. Existing maps without a setting retain their original lighting, with one exception: a map with an active decoration theme that replaces its lights reads as Enhanced `24 8 6 2` at quality 1. An explicit `legacy` is respected.

## What changed

At decoration revision `f73636d4e4243068e9cc3a10b1928350b5675f1f`, the editor could bake vertex lighting or a brush atlas, while the normal editable-map match built the world in flat mode. Decor used small fixture masks, an ambient term and unshadowed preview lights. The map compiler, editor and decor had different exposure and cache assumptions. See the [original gap review](../planning/editor-lighting-q3map2-gaps.md) and [editor implementation notes](../planning/lighting-implementation-2026-08-05.md).

The two paths share an undoable worldspawn field and a versioned cache. Only Enhanced uses the native brush atlas. Enhanced decoration evaluates the same lighting after the solver's fairness pass in the editor, the headless tool and a match. Both BSP and compatibility maps honor the compiled grid spacing, including the 90% scale used on Catharsis.

The game defaults to DarkPlaces display-space arithmetic. Enhanced brush atlases store normalized linear values. The base and blend shaders restore display values for the texture and the lightmap before multiplying by the game's 2× lightmap scale and adding glow. With `r_darkplaces_colour 0` the product stays linear in Forward+. Authored decorative skins and foliage convert their linear light and albedo for a display-valued frame buffer after weathering and contact shading. They use a separate theme response without the brush multiplier. The standalone preview uses linear rendering and the game applies additional scene effects.

## Select and save

In **F8 → Style → Map lighting**, choose **Original**, **q3map2** or **Enhanced**. These are undoable edits to `_vx_lighting`. A button chooses the defaults. The editor console accepts the following values with lighting preview enabled (`cl_editor_lighting 1`).

| Command | Effect |
|---|---|
| `editor_lighting q3map2 8` | Load a matching compiler bake. An unfinished map stays editable with a warning. |
| `editor_lighting enhanced 24 8 6 2` | Use 24 Quake units between brush samples, eight secondary rays per sample, up to six local lights and two local shadow maps. |
| `editor_lighting enhanced 32 0 0 0` | Keep traced direct visibility. Disable the diffuse gather, contact rays and live local lights. |
| `editor_lighting legacy` | Restore original behavior. |
| `editor_rebake` | Reload the compatibility cache or recompute the Enhanced preview. Only the offline tool launches q3map2. |

Spacing accepts 4–128 units. Each Enhanced brush chart has 4–256 samples per axis, including endpoints. The decor masks use their own grid. Enhanced accepts 0–32 secondary rays, 0–24 local lights and 0–8 local shadows, capped by the light count. Lower the ray count to reduce solve time. Lower the light and shadow counts to reduce rendering work. A theme sun is additional and needs a nonzero shadow budget for its live direct light. At zero shadows the theme bakes direct sun visibility into its surface masks. Indirect sun requires diffuse rays. The optional final quality value selects Fast (0), Balanced (1, default) or High (2). Only the map author changes these settings.

Save the edited document and run `vx light` on that file. Open the new output package, since the source fingerprint belongs to the new bake. Hide, isolate, region and tool-brush views use the editable mesh. Clear those filters to see the complete compiled mesh. A match rejects a missing or stale compiler bake. Generated decoration requires Enhanced or Original lighting, and uses Enhanced when the map has no saved choice. In the editor a change to decoration under Enhanced solves the whole map again, since light crosses rooms. A q3map2 bake cannot include generated meshes the compiler has never seen.

For Enhanced, save after the editor reports a finished atlas to retain the brush bake. Saving during a solve keeps the setting but cannot publish the unfinished result. Use an explicit `.vmap` path in a match, since a bare name can prefer the installed BSP. Distribute the map and its adjacent `.vmap.cache/baked.vcache` together. Use the offline workflow again after changing the source map or compiler assets.

## Compile and compare

The reference is NetRadiant q3map2 `2.5.17n-git-c00084bc`, revision [c00084bc741a16438e9257dc5a64da989085532f](https://gitlab.com/xonotic/netradiant/-/commit/c00084bc741a16438e9257dc5a64da989085532f). The Enhanced direct solver draws on [CreateEntityLights and LightContributionToSample](https://gitlab.com/xonotic/netradiant/-/blob/c00084bc741a16438e9257dc5a64da989085532f/tools/quake3/q3map2/light.c) and the [Xonotic game profile](https://gitlab.com/xonotic/netradiant/-/blob/c00084bc741a16438e9257dc5a64da989085532f/tools/quake3/q3map2/game_xonotic.h). I built the unmodified source on Linux with GCC, using the lighting sources listed in NetRadiant’s `tools/quake3/CMakeLists.txt` and the version string above. The executable had SHA-256 `afd85ed5a681bf6fd4bd893962bc33dcdc7c3b66361ce6b082ba2339dd3886e6`. Toolchain changes can change the binary hash. The compiler is an external authoring tool and is not bundled.

### Run the reference comparison

Use a trusted q3map2 executable. The second command also checks the four packs from `data/maps.lock.json` and requires ImageMagick’s `convert`.

```sh
python3 tools/q3map2-bake.py "$Q3MAP2" --check
python3 tools/q3map2-bake.py "$Q3MAP2" --check --check-packs
./vx light "$SOURCE_MAP" "$OUTPUT_VMAP" "q3map2 8" \
    --compiler "$Q3MAP2" --base "$GAME_ROOT" --bounce 2
```

The input can be an original `.map` or edited `.vmap`. Start with the original map when available. The command passes the original source bytes to the compiler unchanged. Inspect the exact compiler input after editing with `./vx light --export-map edited.vmap new.map`. The conversion rejects block and blended geometry. Models that an earlier compile baked into the map (rocks, terrain, plants) have no place inside a `.map` file, so they are written as `.ase` model files in a folder named after the map beside it, one for the world and one for each moving part, and `misc_model` entities point to them. Keep that folder beside the `.map` in the game's `maps` folder. A model on a door can only follow the door if the door has a `targetname` that no other entity shares; the command warns about one that will stand still. The model export follows q3map2's own reader source but has not been run through the compiler yet. An import from a finished BSP cannot reconstruct compiler-stripped authoring data.

For compatibility imports from a source map, `vx light` retains the original plane points and texture definitions on the text map’s face records. The optional `classic` and `brushDef` suffixes contain three points and two triples of texture settings. When only the lights change, the compiler can reuse these inputs, including the original texel scale for a texture of any size. An optional width and height follow classic texdefs. An exact parallel move preserves the texdef by translating its points and checking that they reconstruct the edited plane. Older readers ignore these suffixes and drop them on save.

When a map needs new or edited brush projections, the exporter uses brush primitives throughout and the editor's current coordinates. The importer reads the mounted shader image dimensions. Missing images still use 64 × 64. Reimport older files from source to recover any missing information. Curved surfaces export as Bézier patches (`patchDef2`).

The tool stages source in a fresh directory, runs `-bsp -meta -samplesize 8`, then `-vis`, then `-light -deluxe -patchshadows -bounce 2`. It uses `-game xonotic -threads 1 -fs_nohomepath -fs_nomagicpath`. Supply the game root containing `data/` for the correct shaders, textures and models. The tool rejects leaks, compiler failures and incomplete pages. Files cannot nominate or execute a compiler during play. For different flags or an existing production build, import the finished BSP and its pages.

For each fixture the test executes the real compiler separately from the production command. Both runs use the same source, material and profile in distinct staging directories. The Python reader compares all 17 BSP sections and then the entire file, including header, directory and padding. This compiler records the lighting flags in the entity data and omits the temporary search paths. The results include SHA-256 hashes of both files. A second comparison uses `./vx light --extract out.vmap NEW_DIRECTORY` to check the **decoded** page bytes, model grid and per-vertex lightmap coordinates and colors. A single differing byte, missing page or empty result fails. Each release import checks both the complete BSP and the external light and direction pages.

| Scene | Faces | Vertices | Light and direction bytes | Grid bytes | Differing bytes |
|---|---:|---:|---:|---:|---:|
| Wide texture | 6 | 24 | 98,304 | 400 | 0 |
| Wide texture after lowering the ceiling | 6 | 24 | 98,304 | 400 | 0 |
| Point | 6 | 24 | 98,304 | 400 | 0 |
| Point after light edit | 6 | 24 | 98,304 | 400 | 0 |
| Two colored sources | 6 | 24 | 98,304 | 400 | 0 |
| Targeted spot | 6 | 24 | 98,304 | 400 | 0 |
| Blocker | 11 | 44 | 98,304 | 400 | 0 |
| Blocker with two bounces | 11 | 44 | 98,304 | 400 | 0 |
| Curved patch and custom grid | 7 | 33 | 98,304 | 3,240 | 0 |
| Curve after light edit | 7 | 33 | 98,304 | 3,240 | 0 |
| Sloped brush with a texture matrix | 11 | 44 | 98,304 | 400 | 0 |
| Sloped brush after light edit | 11 | 44 | 98,304 | 400 | 0 |
| Emissive ceiling without point lights | 6 | 24 | 98,304 | 400 | 0 |
| Runningman release | 4,427 | 27,877 | 6,291,456 | 272,160 | 0 |
| Fuse release | 6,292 | 42,756 | 12,582,912 | 336,720 | 0 |
| Final Rage release | 3,004 | 35,538 | 6,291,456 | 87,552 | 0 |
| Catharsis release | 10,816 | 107,996 | 18,874,368 | 839,168 | 0 |

The fixtures use a sealed room with constant grey textures and zero bounces except for the two-bounce case. The emitter case uses a ceiling shader with `q3map_surfacelight 400` and no light entity. A black first lightmap fails the check. Each of three edits changes a 120-unit light to 260. The old cache must fail and the new lightmaps must change. In addition to compiling the exported document independently, the test makes the same edit directly in the original source and compares the complete BSP to that build.

The first direct-source comparison checked only the lighting data. Expanding the comparison exposed two changed plane bytes and 76 changed base texture coordinate bytes in each of the point and patch cases. Those maps use a 16 × 16 texture. Reconstructing their plane points and baking in the editor's default texture size had altered the compiler input. Preserving the original definitions brought both differences to zero. The sloped brush case checks an asymmetric texture matrix as well.

The four production maps are imports of the shipped compiler output. Runningman records q3map2 `2.5.17n-git-b4b295d`, eight bounces, four samples and dirt. The release comparison establishes correct preservation and decoding, without attempting to reconstruct those source builds.

### Reproduce the release comparison and the enhanced version

Use the locked `maps-2026.08` packs, Bash, unzip and ImageMagick. External `-deluxe` pages must be square RGB8 pairs ordered by raw page number, starting with the lightmap. The loader checks the count and resolution. Keep the images in the original order and orientation.

```sh
work=$(mktemp -d "${TMPDIR:?}/lighting.XXXXXX")
unzip -q data/maps/runningman.pk3 maps/runningman.bsp 'maps/runningman/lm_*.png' -d "$work"
bsp="$work/maps/runningman.bsp"
convert "$work"/maps/runningman/lm_*.png -depth 8 "rgb:$work/pages.rgb"
mkdir -p "$work/compiled" "$work/enhanced"
./vx light "$bsp" "$work/compiled/runningman.vmap" q3map2 \
    --deluxe-rgb "$work/pages.rgb"
./vx decorate "$bsp" --style jungle_ruin --lighting "enhanced 24 8 6 2" \
    --detail 0.92 --greenery 0.86 --wear 0.72 --clutter 0.36 --seed 47 \
    --keep-custom-lights false --keep-custom-textures false \
    --out "$work/enhanced/runningman.vmap" --bake-cache --json
```

For the other three release comparisons substitute `fuse`, `finalrage` or `catharsis` for `runningman` in the extraction and light commands. Each map needs its own RGB file or a fresh extraction. For enhanced brush lighting without a replacement theme, use `./vx light "$bsp" "$OUTPUT_VMAP" "enhanced 24 8 6 2"`. The tool requires a separate output file. The two Runningman commands above produce different maps and serve different comparisons.

## What is traced

| Stage | Actual work and limits |
|---|---|
| Compiler result | q3map2 performs offline visibility and lighting. The game uses the compiler mesh, patches, original page indices and coordinates, vertex colors and model light grid. There is no native estimate for a missing sample. |
| Enhanced direct light | The native CPU solver traces shadow rays for point lights and targeted cones. It uses the Xonotic intensity scale and approximate attenuation. Its filtering, sample positions, sky lighting and emissive surfaces can differ from q3map2. |
| Enhanced gather | A bounding volume hierarchy accelerates real two-sided ray/triangle intersections. Each cosine-weighted secondary ray stops at its nearest surface within 768 units. A second visibility test determines what lights that surface receives. Energy is weighted by approximate diffuse reflectance. This is one static bounce. Hits within 56 units contribute strong contact shading. A broader term reaches 224 units. Both attenuate ambient light. Visible sky adds a directional gradient for sunlit themes. A low floor keeps crevices legible. No energy travels between samples solely because they are near each other. |
| Decoration | The solver traces surviving foreground prop and foliage meshes as well as the underlying world. Fixtures can illuminate visible surfaces across room boundaries. Post-fairness lighting goes into RGB of `decor_lighting_tex` with visibility in alpha. The shader limits leaf emission and specular response. These small grids, ambient floor, sky term and fixed reflectances are approximations. |
| Live lighting | Godot omni lights and the theme sun use raster shadow maps. The enhanced sun belongs to the decoration renderer so the game's model-shadow settings cannot redirect it. Non-glass kit meshes cast shadows and soft growth casts on both sides. Shadowed primary sources reserve part of their baked intensity for the live term. With a local shadow budget of zero, as in the Fast preset, no light is live: the sun and every lamp are baked in full. Unshadowed local lights exclude the world layer. Spot cones and negative sources stay baked. The split, shadow bias, attenuation, falloff and dynamic range are approximate. There is no hardware ray tracing, per-frame ray tracing or multi-bounce path tracer in the game. |

Enhanced rays see drawable triangles, including tessellated patches and block meshes. The static trace omits cutout alpha, translucent transmission and motion. High adds non-glass, non-emitting trim and modules. Foliage is traced in its rest pose. The Enhanced brush atlas has planar receivers. Dynamic models use the available engine lighting.

An enhanced theme replacing map lights uses the solved masks and live fixture rig instead of baking the old world emitters beneath it. With **Keep custom lights** enabled the map lights supply the rig. Shadow or ray budgets can be zero. On a missing or invalid brush cache the game tries a native bake, limited to 24 atlas pages and an estimated 16 million sample/light evaluations on synchronous load. Over budget it logs a live fallback. For larger maps precompute the atlas or increase spacing. Rebuilding a missing decor solution can still be expensive. These controls do not guarantee a frame rate.

## Invalidation and integration

- The canonical document hash covers geometry, lights, material keys, blend maps, recipe and the complete `_vx_lighting` value. For a compatibility bake, `_vx_light_source` records hashes of the compiled BSP and any external page bytes. Changing external files requires rerunning the importer. The game does not watch the authoring directory.
- Compatibility uses version 1 of `q3map2.bsp` and, for external pages, `q3map2.deluxe-rgb`. The reader validates the hash of both blobs, page pairing and grid length. Native Enhanced atlases use version 4. Neither those atlases nor older projections can satisfy compatibility mode. Import or compile again to migrate. Page order and provenance of a manually supplied RGB file remain the author’s responsibility.
- The editor can transfer an unchanged compiler bake to Save As even with preview off. Saving edits that require another bake displays a warning. The editor cancels superseded atlas jobs, waits for 240 ms of stability before taking a snapshot, and checks the document and edit revisions before publishing or saving. The disk hash can be reused for the exact snapshot immediately after the engine adds collision model keys. Undo, brush, entity, block, recipe and blend edits invalidate the current snapshot. Saved themed maps transfer their solution to the editor renderer on open, including outside F8. The capture hook waits for pending lighting work.
- Decor cache keys include theme content and a versioned transport identifier, in addition to the document hash. Changing the document clears stale companion blobs before updating the in-memory cache. The new paths re-solve the full layout on room edits since light can pass through a doorway.
- This branch starts at `f73636d4`. Integrating the separate art pass requires retaining its solver placement, borders, weathering and foliage changes, and calling `DecorMaskFrame.BakeLighting` once after fairness. Retain a single cast-shadow decision per batch. The art pass also transfers skin irradiance and occlusion to kit vertices through a shared 3D texture. Use the normalized mask values once there. Do not multiply an already attenuated contact term twice or reapply the old fixture gain. Review the leaf-emission guard after the updated foliage shading. The paired captures predate the art pass's rooftop vine placement fix.

## Verification

### Partial map installs

The lighting tests use Runningman, Fuse, Final Rage and Catharsis. For a partial install
that also passes the full suite's texture audit, run this from the repository root.
It installs the shared assets and nine maps in `data/maps`. A full `./vx maps` already
includes these packs.

```sh
./vx maps --only shared --only stormkeep --only atelier \
  --only runningman --only fuse --only finalrage --only catharsis \
  --only glowplant --only space-elevator --only xoylent
dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj \
  --filter FullyQualifiedName~MapTextureAuditTests.StockMapsAuditClean
```

The `--only` flag selects packs by name. Three of the lighting maps reference textures
from other packs. Missing one of these packs can leave the lighting tests green while
the texture audit fails.

| Lighting map | Additional pack | Textures supplied |
|---|---|---|
| Runningman | `glowplant` | `biolumi2_blue` |
| Fuse | `space-elevator` | `hangwires` |
| Final Rage | `xoylent` | `lamp` and `lamp_light` |

### Lighting and regression tests

The opt-in tests verify each pack hash, generate an enhanced decorated map, reopen the file, then require a runtime cache hit, a matching solution fingerprint and a passing fairness report. With `VX_LIGHTING_PACKS` unset, only the fixture tests run. These commands use the latest installed .NET runtime when .NET 8 is unavailable.

```sh
dotnet build VortexArena.csproj -c Debug -m:2
VX_LIGHTING_PACKS=1 DOTNET_ROLL_FORWARD=LatestMajor dotnet test \
  tests/VortexArena.Tests/VortexArena.Tests.csproj -m:2 \
  --filter 'FullyQualifiedName~MapLighting|FullyQualifiedName~VmapLightmapAtlasTests|FullyQualifiedName~DecorCliAndPolicyTests'
DOTNET_ROLL_FORWARD=LatestMajor dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj \
  --no-build --filter 'FullyQualifiedName~VmapImportTests|FullyQualifiedName~DecorRendererModelTests|FullyQualifiedName~DecorUiModelTests|FullyQualifiedName~DecorSolverFairnessTests|FullyQualifiedName~VmapBuildCacheTests.Tier2|(FullyQualifiedName~LightGridLayoutTests&FullyQualifiedName!~Real_Map)|(FullyQualifiedName~BspReaderLayoutTests&FullyQualifiedName!~RealMap)'
```

The Debug build completed with 50 warnings and zero errors. The lighting run passed 43 tests, including the four pack cases. The regression run passed 67 importer, renderer, editor model, fairness, cache, BSP reader and grid cases. Neither run skipped any tests. Its filters exclude real-map tests that select an arbitrary installed map.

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

Look for `q3map2 compiler HIT` in a match and `editor loaded q3map2` in the editor. Enhanced reports a decoration cache hit, 1,778 pieces, six live local lights, two local shadow maps and a shadowed sun for this saved theme. The checks load the saved choice in Fly. The separate Save As check uses the console. These checks do not cover clicking the graphical controls.

The Runningman match logged a compiler hit with 4,427 faces, one lightmap and 34,020 probes. Both match and editor bound the 45 × 42 × 60 packed model texture. Changing the saved setting to `q3map2 32` while retaining the old cache produced a document-hash mismatch. The game refused the match and returned to the menu with zero game frames.

### Reproduce the editor Save As check

Use the same isolated editor command, add `--fixed-fps 30`, start with `--cvar cl_editor_lighting 0`, change the screenshot frame count to 90 and add these boot commands before the final flag.

```sh
+defer 1.40 editor_save runningman_copy +defer 1.50 cl_editor_lighting 1 \
+defer 1.90 editor_save runningman_lit
```

The log must show the first save preceding `editor loaded q3map2` and the second following it. On Linux with the isolated directories above, check the saved copies against the original package.

```sh
./vx light --extract "$work/compiled/runningman.vmap" "$work/reference"
for name in runningman_copy runningman_lit; do
    ./vx light --extract "$XDG_DATA_HOME/godot/app_userdata/VortexArena/vmaps/$name.vmap" "$work/$name"
    for file in world.bsp pages.rgb decoded.rgb vertices.bin grid.bin; do
        cmp "$work/reference/$file" "$work/$name/$file" || exit 1
    done
done
```

All ten file comparisons passed, including the first copy saved with lighting preview off.

### Compare the game’s static world pixels

Run after importing each locked pack as above. Reserve the client slot and check the host before each launch. Set `map` to one of `runningman`, `fuse`, `finalrage` or `catharsis`. The command writes two PNGs for each camera and exits with an error for any different pixel.

```sh
xvfb-run -a -s '-screen 0 960x540x24' "$GODOT" --path . --render-thread safe \
  --resolution 800x450 --audio-driver Dummy res://game/vmap/CompatibilityReview.tscn \
  -- "$map" "$work/compiled/$map.vmap" "$work/pairs"
```

The first viewport loads the mounted release BSP and external textures. The second independently reads the editable package and its compiled cache. Both use `MapLoader.BuildMap` with separate worlds, 800 × 450 RGB frames, the same shader clock, a fixed background and the same camera transform. This checks internal page upload against the normal external texture path, including shader selection, geometry, tessellation, lightmap coordinates and directions. The test excludes the match interface, sky, moving entities, world effects and editor overlays.

| Map | Spawn indices | Different pixels | Maximum channel difference |
|---|---|---:|---:|
| Runningman | 0, 5, 9 | 0 / 1,080,000 | 0 |
| Fuse | 0, 6, 11 | 0 / 1,080,000 | 0 |
| Final Rage | 0, 6, 11 | 0 / 1,080,000 | 0 |
| Catharsis | 0, 6, 11 | 0 / 1,080,000 | 0 |

Godot 4.6.3 Forward+ on Vulkan llvmpipe produced 12 byte-identical PNG pairs. A shared renderer error can still affect both images. The loader reported the same missing texture on each side of Runningman (25 faces) and Fuse (five faces). The raw compiler comparison is the separate check on the input to this renderer.

### What changed in the live Runningman match

The previous projection had a visibly darker pillar. These measurements compare three captures at the same observer position. Each error is the mean absolute difference across 8-bit red, green and blue channels relative to the released map. Separate launches put pickups, effects and the clock at different times.

| Region in the match | Old projection error | Compiler mesh error | Largest new channel error |
|---|---:|---:|---:|
| Floor, `100x55+60+315` | 2.81 | 0 | 0 |
| Pillar and wall, `150x66+378+108` | 24.15 | 0 | 0 |
| Band including animated pickups, `800x250+0+159` | 5.79 | 1.93 | 198 |

The last row is a real frame difference. The synchronized static test isolates the baked world. Neither check establishes pixel identity for two independently running matches. For the released capture, replace the map argument with `--map runningman`. Compare the same rectangle in both captures with ImageMagick.

```sh
convert "$BSP_PNG" "$COMPILED_PNG" -alpha off -crop "$RECT" +repage \
    -compose Difference -composite -format '%[fx:mean*255] %[fx:maxima*255]\n' info:
```

### Check the entire Runningman frame

At `68bc477d` I repeated the released map and compatibility match with `--fixed-fps 30` and the same 38-frame capture setting. The full frames differed at 3,956 of 360,000 pixels with mean absolute channel error 0.37587 and maximum 255. The server clocks read 19:37 and 19:48. A fixed client time step does not synchronize two server launches.

Every difference fell in the following three rectangles. Coordinates start at the top left and include both endpoints. These bounds were measured after comparing every pixel.

| Region | X | Y | Changed pixels |
|---|---|---|---:|
| Clock digits | 400–422 | 1–13 | 253 |
| Distant pickup | 600–619 | 183–197 | 260 |
| Foreground pickup | 435–559 | 238–282 | 3,443 |
| Everywhere else | | | 0 |

The floor and pillar again had zero error. The later source-face change is confined to imports from authoring maps. It does not affect the tested release BSP imports. The time-sensitive differences remain visible in the supplied images. The test does not establish identical shading on moving objects at different poses.

To check the counts, export each PNG as RGB8 in row order and compare each triplet. From the evidence archive run the following in the `match` directory.

```sh
python3 - <<'PY'
import subprocess
def pixels(arm):
    return subprocess.check_output(['convert', f'timed-{arm}-dm.png', '-alpha', 'off', '-depth', '8', 'rgb:-'])
a, b = pixels('stock'), pixels('compiled')
assert len(a) == len(b) == 800 * 450 * 3
points = [(i // 3 % 800, i // 2400) for i in range(0, len(a), 3) if a[i:i+3] != b[i:i+3]]
print(len(points), sum(abs(x-y) for x,y in zip(a,b)) / len(a))
for lo, hi in [(0, 32), (32, 159), (159, 220), (220, 318), (318, 450)]:
    changed = [(x,y) for x,y in points if lo <= y < hi]
    print(len(changed), [(min(axis), max(axis)) for axis in zip(*changed)])
PY
```
