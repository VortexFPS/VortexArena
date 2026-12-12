# Procedural decoration in Vortex Arena

Open an editable map, press **F8**, and choose **Style**. The editor reads the layout automatically. Any questions in **Understand** are optional corrections. Save the map as a `.vmap` to keep the recipe, room edits and painted masks. The source map packs stay unchanged.

## Getting a reproducible look

1. Choose a card in the gallery. It contains 20 themes with three variants apiece and a separate **None (Greybox)** option. The [theme inventory](../data/licenses/decor-themes.txt) lists their IDs, variants and texture sets.
2. Enter a signed integer in **Seed** and click **Pristine** or **Reclaimed**. Both choose a variant and all six controls in one undoable edit. Pristine favours clean, sparsely furnished spaces. Reclaimed adds wear, vegetation and clutter where the theme has rules for them. An empty seed field generates a new number. Copy the displayed seed to repeat a roll with the same generator, theme and map.
3. Press Enter in the seed field to change placement alone. **Shuffle** and the numbered rolls also preserve the current dials. The slider readout follows a drag and the editor regenerates on release.
4. In **Refine**, control individual rooms, pin or omit pieces, or paint local variation. **Finish** shows the result of the fairness checks. Hold **C** for the source map, press **V** for a split comparison, or use **Solid** to inspect collision.

| Control | What changes |
|---|---|
| Detail | Fitted relief, inlays, plate variation, trim, frames, ribs and carved bays |
| Wear & age | Surface wear, deposits and weathering blend weights |
| Clutter | Prop density at suitable sites |
| Greenery | Growth in the material masks, vine and fern placement, and plant size |
| Light warmth | Hue of generated light |
| Brightness | Lighting intensity |

Keep switches can preserve existing textures and lighting. Generated detail is visual. Collision stays locked, and the solver can adjust or remove geometry around movement routes and gameplay entities. Inspect the result after a major layout change. Changing the geometry can also change room and anchor IDs. Review orphaned overrides in Refine.

## Audit the installed maps

Install the packs pinned by `data/maps.lock.json` using the [project setup](RUNNING.md). From the repository root run the following commands.

```sh
mkdir -p _scratch
./vx decorate --list-styles
./vx decorate --audit-maps
./vx decorate --audit-maps _scratch/decor-review --solve --json > _scratch/decor-summary.json
```

Omit the report directory for just the summary. The detailed JSON can take hundreds of megabytes. Use a fresh output folder, as the audit replaces reports with the same map name. The audit does not save or edit maps.

The command verifies the SHA-256 hash of each locked archive, including the shared assets, then reads every compiled map inside. It returns a nonzero exit code for missing or corrupt packs, invalid ownership or geometry, unclassified faces, lost brush or patch imports, and absent playable geometry. With `--solve`, each map gets one theme in alphabetical rotation. The audit also checks generated meshes, finite surface vertices, coverage of eligible surface runs and the solver's fairness result. Failures are listed in `errors`, with per-map findings under `issues`. The `solution` object includes the theme, profile counts, triangle count, skin count, batches and solve time. Solve time excludes import, interpretation, graphics upload and frame rendering.

The per-map JSON separates verified file structure from inferred architecture.

| Report field | Meaning |
|---|---|
| `inventory.Faces` | Original zero-based face and model index, material, geometry kind, semantic role, bounds and component |
| `inventory.Brushes`, `inventory.Sides` | Volume type, owning model, complete side ranges and each side's brush, plane index, material and surface flags |
| `inventory.Entities`, `Models` | Original class, role, model and position when known, plus inline model bounds and ranges |
| `Rooms`, `Portals`, `Features`, `Entities` | Inferred rooms, openings, architectural features and gameplay attachments |
| `Surfaces` | Editable surface runs, source references, normals, material and mounting polygons |

Component IDs are the smallest face index in each connected set. Faces must have the same role and model, and share a full edge after quantizing positions to 1/16 of a map unit. Point contact, partial edges and mismatched subdivisions can split one architectural object. A component is a geometric grouping. It does not prove the designer intended one object.

The editor imports brushes with one-based IDs. A surface reference `(0, patchId)` addresses a curved patch. Negative brush IDs address generated blocks. Render-only triangle meshes appear in the compiled inventory and label view. Only editable, eligible surfaces receive a skin. Sky, tools, moving models, glass and other special surfaces need different handling. The reader retains the source classname for entities without a dedicated category.

## Review the rendering

Build the debug game with `./vx build debug`. Launch the following scene with the project's .NET-enabled Godot binary. These examples use `godot` for the executable. The scene writes PNGs to `screenshots/` below the project root. Each invocation replaces previous images with the same names.

```sh
godot --path . --render-thread safe --resolution 640x360 res://game/decor/DecorReview.tscn -- all cycle 0 survey
python3 tools/decor-review.py _scratch/decor-summary.json --require-survey
godot --path . --render-thread safe --resolution 1280x720 res://game/decor/DecorReview.tscn -- runningman,glowplant canopy_lab,tideglass,salt_palace,infernal 0 panel
```

`cycle` saves the compiled surface classes and one themed image per map. Use `labels` in its place for just the geometry. The optional `survey` argument captures up to four more views on each map. The Python tool checks face counts, theme IDs, piece counts, seed and camera records against the solved audit. Use `--require-survey` to reject a spawn-only run. Open `screenshots/decoration-review.html` to compare the paired views with a slider and inspect the counts. Use the camera buttons to inspect the extra themed images. The page embeds all the images and works offline.

Both the audit and the debug scene use [the same camera selector](../src/VortexArena.Decor/DecorReviewViews.cs). It looks for an opening with two supported sides, a stair run, a junction of wall spans and a roomy place to stand near a room centre. It checks the floor, side clearance and line of sight against brush planes, and rejects cameras touching or looking through tessellated patches. The stair camera requires at least three physically supported treads near the middle of a flight. The room view favours rooms that contain spawns and checks the sides of the field of view to avoid narrow gaps. The selectors skip missing or obstructed views. `screenshots/decor-cycle.json` records the source feature or room and the eye and target in map coordinates. Door candidates include narrow passages. Inferred stairs can include stepped platforms. Only the spawn view has a compiled-geometry overlay.

For a camera retake, replace `all` with a comma-separated map list in the same `cycle` command. Keep the resolution and spawn fixed. The scene uses the full installed map order to pick themes and writes `decor-cycle-partial.json`. Include every map to retake in one invocation. Run the Python command again with `--retakes --require-survey` and the latest audit. A complete cycle remains the reference when materials or rendering change.

A comma-separated list of styles saves a label image, the undecorated editable import, then each decorated view from the same camera. The integer selects a zero-based spawn. The optional `panel` argument captures the Style panel on the first theme. The scene uses seed 47, detail 92%, wear 72%, clutter 36%, greenery 86%, neutral warmth and 1× brightness. Texture and light preservation are off. Use a checkout with only the pinned maps for the same rotation as the audit.

| Colour | Label |
|---|---|
| Green | Floor |
| Blue | Wall |
| Dark indigo | Ceiling |
| Yellow | Slope |
| Violet | Bézier patch |
| Orange | Triangle mesh |
| Cyan | Glass |
| Red | Inline model |
| Yellow-green | Other visible roles, including liquids |

Sky, triggers, clips and no-draw faces are hidden in the diagnostic view. Small brightness changes separate adjacent components. Check stairs and corner cuts at eye level. Compare how openings, silhouettes and sightlines read in the original and themed views. The selected views sample the map and cannot certify every room.

## How the editor builds the preview

* **Layout.** The playable-air grid starts at 16 units. Its cell size grows to keep the entire padded map within 1.6 million cells. This keeps distant spawn areas in bounds. Thin openings can still merge or disappear in the inferred layout. Exact source geometry stays in the inventory.
* **Mounting.** The solver intersects the top and bottom of trim with actual convex wall polygons, cuts spans around doors, then joins matching profiles with bounded miters. A short return or ambiguous junction keeps its cap. Support probes reject unsupported pieces. Raised openings alone cannot receive panes or bars. Explicit glazing and semantic window blocks are eligible.
* **Relief.** Every built-in style has a `Panel` module rule. The solver intersects both edges of each row with the convex source winding in its local plane. Nine support probes check surrounding brushwork. Frames require two backed jambs at two heights, since an inferred connection can cross open space. A stable share of the map budget goes to each room. A higher Detail value retains existing slots and makes more slots eligible. Floor inlays rise at most 0.84 units. The same override, clear-mask, batching and fairness paths apply to these pieces.
* **Pillars.** The reader measures a column along its broadest upright face and checks all eight corners of the fitted box against the original brush planes. Thin diagonal walls and tapered pieces cannot receive a rectangular wrap. Short, ambiguous blocks stay bare unless confirmed as pillars in Understand.
* **Surfaces.** Patch skins follow the map tessellator. Surface probes use the corresponding quadratic patch or planar projection. Weather, painted marks and local lighting share this frame. Two padded atlases carry weather weights and local light with ambient visibility. Grouping by room and material reduces draw submissions while keeping each run addressable.
* **Finish.** The six panel profiles are `lancet`, `lattice`, `sunburst`, `heat_sink`, `conduit` and `carapace`. The rule's `width` sets the panel pitch. Its `secondary_role` supplies the second texture and `light_color` supplies the inlay colour. The inlays share the frame's draw call and emit without allocating a light per panel. `emits_light` controls fixture placement separately. Staggered stone, rectangular metal and hexagonal cells use derivative-filtered joints. The seed changes insert positions, colour, wear and fine detail. Edges affect the normal, metallic and roughness response.
* **Shading.** Overlays blend in three world-space projections. Seeded streaks, splatter, damp specular highlights, normal maps and close-range relief break up tiling. Relief estimates height from diffuse brightness, which can exaggerate painted marks. Folded leaves and fern leaflets flex in the vertex shader. Luminous layers and fixture lenses emit light.
* **Lighting.** After fairness corrections, the solver samples occluded fixture contributions on surfaces in the same room. A limited set of live lights adds highlights. Dim interiors get neutral ambient fill to retain shadow detail. The theme controls sun shadows, atmospheric colour and fog while active. Themed lighting uses the visibility atlas for ambient occlusion. It suspends the screen-space pass because that pass blacked out adjacent original faces in the Forward+ review scene. The original settings return on comparison or clear.
* **Responsiveness.** At 256 or more surface runs the editor snapshots geometry and queues preview solves off the main thread. New edits supersede queued recipes. Only the latest completed result is published. Interpretation, scene upload and runtime cache misses can still take time. Save a baked cache for repeated loads of a large map.

## Save a generated map from the command line

```sh
./vx decorate input.bsp --style canopy_lab --variant orchid --seed 47 \
  --detail 0.92 --wear 0.72 --greenery 0.86 --clutter 0.36 \
  --keep-custom-textures false --keep-custom-lights false \
  --out greenhouse.vmap --bake-cache greenhouse.vmap.cache
```

The generated geometry, masks, projections and lighting are derived from the recipe. Version 3 of the decoration cache stores the room finish with the meshes and masks. It uses Brotli compression and a SHA-256 checksum. A cache miss, including an older blob, regenerates decoration from the saved map. The cache accepts up to 256 MiB of decoded decoration. Larger solutions can still render from the recipe. `--bake-materials` writes material layers onto brush faces. Preserve the recipe to retain curved skins and props.

## Profile the Windows release

Use an empty destination name for the pairs. The command creates `original` and `themed` subdirectories with the same editable geometry and the same map names. It bakes the themed map, reloads it through the game’s decoration policy and requires a cache hit with a matching solution fingerprint. The command selects themes by the full audit order so profiling a subset keeps the same recipes.

```powershell
.\vx.cmd export --preset windows-client
.\vx.cmd decorate --profile-pairs _scratch\decor-pairs afterslime,catharsis,courtfun,geoplanetary,runningmanctf,techassault
python tools\decor-perf.py _scratch\decor-pairs --check
python tools\decor-perf.py _scratch\decor-pairs
```

These six maps cover the five largest generated triangle counts plus the highest number of surface batches in the seed 47 rotation. Recheck the audit when changing recipes. The triangle counts describe entire maps, so the largest count may cost less to render from a particular viewpoint.

`--check` validates the files and prints the schedule. With no flag, [the harness](../tools/decor-perf.py) runs the [release profiler](PERF-DEBUGGING.md) in the six-bot demo scenario. It warms up both versions and measures two pairs in opposite order. Each capture defaults to 65 seconds and excludes the first 20 from the comparison. The runner checks for an explicit map load, rejects an unexpected decoration state or a missing cache hit, and stops if another client is running. The harness checks the release banner and rejects a change in the reported graphics environment between runs. Results go in `_scratch/decor_*.json`. Positive frame-time differences mean that decoration cost more. Check both samples before interpreting the tail. Bot routes vary between runs.

Use the same explicit `.vmap` paths for a playtest. Compare a lap through the busiest room, tight turns, doorways, stairs, lift stops and jump landings. Check player and item visibility, silhouettes, false ledges and clipping at eye level. Record the map, route, recipe and position of any issue so a later pass can reproduce it.

For a smaller sample, append map names after the directory. Use `--scenario idle` to measure a stationary camera. For a manual playtest, launch the Windows release with `--data` pointing to the checkout's data folder and `--host` pointing to the absolute path of the themed `.vmap`. Inspect stairs and frame edges in motion, check sightlines across rooms and compare with the matching original map. The screenshots and automated fairness checks do not measure playability or hardware frame times.

## Task runner freshness

`vx` and `vx.cmd` follow the task runner's project references. Changes to file paths, sizes or modification times of C# sources, project definitions, common build settings or copied libraries invalidate the build stamp. Run `python tools/test-vx-inputs.py` on each platform to exercise the native launcher in a temporary checkout.

The [original proposal](../planning/procedural-map-decoration.html) describes a wider design space. The implementation lives in [VortexArena.Decor](../src/VortexArena.Decor/), the [Godot editor and renderer](../game/decor/) and the [audit command](../tools/vx/Commands/DecorAudit.cs).
