# Procedural decoration in Vortex Arena

Open an editable map, press **F8**, and choose a style. The editor reads the layout by itself and decorates the whole map. Then change what you don't like on the **Edit** page: [click, drag, add and remove single decorations](#editing-decorations-by-hand). Save the map as a `.vmap` to keep the recipe, the edits and the paint. The source map packs stay unchanged.

[How a map is composed](#how-a-map-is-composed) describes what the generator decides and in which order. See the [decoration quality study](DECORATION-QUALITY.md) for design references, measured changes and the limits of automatic fitting.

## Getting a reproducible look

**Style → Map lighting** selects the saved light model. A decorated map without a saved choice uses Enhanced at the Balanced quality (`enhanced 24 8 6 2 1`), because the themes are lit for it. Choosing Original saves that choice and is respected. A map without a theme, one with the theme `none`, or one that keeps its own lights still defaults to Original. The q3map2 path draws the exact offline compiler scene, which excludes generated overlays. See [Lighting paths](LIGHTING-PATHS.md) for compiler bakes, enhanced shadows, quality controls and measured differences.

1. Choose a card in the gallery. It contains 40 themes with eight color schemes apiece and a separate **None (Greybox)** option. A color scheme is stored as a variant of the theme. Each button under **Color scheme** shows the wall, frame, accent and light of its scheme. The [theme inventory](../data/licenses/decor-themes.txt) lists the IDs, variants and texture sets.
2. Enter a signed integer in **Seed** and click **Pristine** or **Reclaimed**. Both choose a color scheme and all six controls in one undoable edit. Pristine favours clean, sparsely furnished spaces. Reclaimed adds wear, vegetation and clutter where the theme has rules for them. An empty seed field generates a new number. Copy the displayed seed to repeat a roll with the same generator, theme and map.
3. Press Enter in the seed field to change placement, material phase and ornamental variation without resetting the dials. **Shuffle** and the numbered rolls also preserve the current dials. The slider readout follows a drag and the editor regenerates on release.
4. On the **Edit** page, change single decorations or whole rooms. **Finish** shows the result of the fairness checks. Hold **C** for the source map, press **V** for a split comparison, or use **Solid** to inspect collision.

| Control | What changes |
|---|---|
| Detail | Joined wall sections, corner profiles, matched material relief, inlays, trim and frames |
| Wear & age | Surface wear, deposits and weathering blend weights |
| Clutter | Prop density at suitable sites |
| Greenery | Growth in the material masks, vine and fern placement, and plant size |
| Light warmth | Hue of generated light |
| Brightness | Lighting intensity |
| Districts | Which rooms share a paint scheme. See [Divide a map into districts](#divide-a-map-into-districts) |
| Team colors | How strongly each base of a team map is painted and lit in its team's color. 0 turns it off |

Keep switches can preserve existing textures and lighting. Generated detail is visual. Collision stays locked, and the solver can adjust or remove geometry around movement routes and gameplay entities. Inspect the result after a major layout change. Changing the geometry can also change room and anchor IDs. An edit whose decoration no longer exists waits in the map until the decoration returns. **Edit → Drop all edits by hand** removes every edit.

## Editing decorations by hand

The **Edit** page works on what the generator made and on what you add in the same way. The mouse cursor is free: fly with WASD, hold the right mouse button to look around, or press Tab to aim with the crosshair instead. Every action is one undo step, and Escape backs out one step at a time.

| Tool | Key | What the mouse does |
|---|---|---|
| **Select** | 1 | Click a decoration, or Ctrl+click several. Double-click selects all of that kind in the room. Drag moves the selection along walls, floors and ceilings, and Alt+drag leaves a copy. The wheel turns, Ctrl+wheel resizes, Delete removes. |
| **Add** | 2 | Pick a plant, lamp, object or remains on the right. It follows the mouse, and a click places it. Hold and drag for a row. Raise **Spread** and sweep to fill a whole area with separate pieces. |
| **Erase** | 3 | Hold and sweep. **Only the kind I start on** limits it, for example to vines. |
| **Paint** | 4 | **Wear** makes surfaces worn and dirty. **Keep clear** takes decorations away and keeps new ones out. **Unpaint** takes paint away. |

With a selection the panel also offers another shape (R), another kind (**Swap for**: things that go on the same sort of surface; they fill the space the old one had), lamp brightness, **Pin** (P), **Reset**, and for solid pieces **Turn into brushes**. A doorway only offers frames that leave its opening free. Ctrl+D holds another one of the same kind at the mouse, ready to place.

- **Edits survive a new seed, new dials and most changes of style.** An edit belongs to the place the decoration was made for. A removed vine stays away, a moved lamp stays where you put it, and pieces you added stay as they are. When a new roll has nothing at that place, the edit waits there without effect.
- **Panels and mouldings can be selected, swapped and removed, but not moved.** They are cut to fit their wall, and their neighbours close up around a missing one.
- **A piece turned into brushes is ordinary map geometry from then on**, with a light entity if it was a lamp. The decorations around it stay as they are, and co-editors receive the brushes. The style keeps lighting those brushes: a face that still has a texture of the style gets its finish, and a face you retexture shows your texture. **Bring back removed** does not bring the piece back beside its brushes; undo does.
- **Edits show at once, light a moment later.** When you pause, the style is generated again in the background so that shadows and bounced light fit the edits. You can go on working meanwhile.
- **What you place by hand is not checked for fairness.** The generator keeps plants and objects out of routes and away from hiding places. A piece that you moved or added stands where you put it, even there. Decorations never block movement.
- **The room panel on the left** has the style, the dials and the layers of the room you look at. One drag of a dial is one undo step.
- **The map is shown at full light until its own light is ready,** for example after you open a large map or undo a style.
- **Fix detection** is optional. Open it from the room panel when a room or surface was read wrongly, for example a pillar taken for a wall.

In files, `piece` records of the recipe hold moves, turns, sizes, swaps and removals, `placed` records hold added pieces, and `mask` records hold paint. Older maps load unchanged.

## Audit the installed maps

Install the packs pinned by `data/maps.lock.json` using the [project setup](RUNNING.md). From the repository root run the following commands.

```sh
mkdir -p _scratch
./vx decorate --list-styles
./vx decorate --audit-maps
./vx decorate --audit-maps _scratch/decor-review --solve --json > _scratch/decor-summary.json
```

Omit the report directory for just the summary. The detailed JSON can take hundreds of megabytes. Use a fresh output folder, as the audit replaces reports with the same map name. The audit does not save or edit maps.

The command verifies the SHA-256 hash of each locked archive, including the shared assets, then reads every compiled map inside. It returns a nonzero exit code for missing or corrupt packs, invalid ownership or geometry, unclassified faces, lost brush or patch imports, and absent playable geometry. With `--solve`, each map gets one theme in alphabetical rotation. The audit also checks generated meshes, finite surface vertices, coverage of eligible surface runs and the solver's fairness result. Failures are listed in `errors`, with per-map findings under `issues`. The `solution` object includes the theme, profile counts, triangle count, skin count, batches and solve time. An issue is also raised when two identical pieces stand in the same place. The `wallFields` count excludes vertical corner returns. `rounds` counts curved connectors, `curveSegments` counts their individual sweep segments and `sharedFloorPatches` counts flat infills using a brush projection. `materials` counts surface runs by generated material set. Solve time excludes import, interpretation, graphics upload and frame rendering.

`trimEnds` counts how every base and head moulding finishes, and `openTrimEnds` lists the position of each one that stops on an open wall.

| Kind of end | Meaning |
|---|---|
| `Joined` | Mitred into the next length, or carried straight on by it |
| `Butted` | Runs into a wall, a column or another solid |
| `Framed` | Covered by a door frame, a screen or another fitted piece |
| `Returned` | Turns back into the wall where the edge it follows stops |
| `Interrupted` | Turns back into the wall although the edge goes on, usually to keep a passage or a pickup clear |
| `Mismatched` | Meets a length with another section, height or colour |
| `Dead`, `Corner`, `Step` | Stops on an open wall. These are the faults to look at. |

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

`cycle` saves the compiled surface classes and one themed image per map. Use `labels` in its place for just the geometry. The optional `survey` argument captures up to four more views on each map. The Python tool checks face counts, theme IDs, piece counts, seed and camera records against the solved audit. Use `--require-survey` to reject a spawn-only run. Open `screenshots/decoration-review.html` to compare the paired views with a slider and inspect the counts. Use the camera buttons to inspect the extra themed images. The page embeds all the images and works offline. For smaller files, add `--maps-per-page 10` to write numbered pages in the same folder. To compare passes, save the previous cycle PNGs and a matching `decor-cycle.json` in a separate folder before rendering again. Pass its path with `--baseline`. The tool checks map, theme, seed, variant, spawn and dimensions. It offers the earlier image for feature views only when both the eye and target coordinates match. Keep the same dial settings and build configuration for comparable images.

Both the audit and the debug scene use [the same camera selector](../src/VortexArena.Decor/DecorReviewViews.cs). It looks for a framed threshold, a stair run, a junction of wall spans and a roomy place to stand near a room centre. The door camera also checks four sightlines near the opening edges. If a door view is unavailable, the selector can show an **Open passage** instead. It checks the floor, side clearance and line of sight against brush planes, and rejects cameras touching or looking through tessellated patches. The stair camera requires at least three physically supported treads near the middle of a flight. The room view favours rooms that contain spawns and checks the sides of the field of view to avoid narrow gaps. The selectors skip missing or obstructed views. `screenshots/decor-cycle.json` records the source feature or room and the eye and target in map coordinates. Inferred stairs can include stepped platforms. Only the spawn view has a compiled-geometry overlay.

For a camera retake, replace `all` with a comma-separated map list in the same `cycle` command. Keep the resolution and spawn fixed. The scene uses the full installed map order to pick themes and writes `decor-cycle-partial.json`. Include every map to retake in one invocation. Run the Python command again with `--retakes --require-survey` and the latest audit. A complete cycle remains the reference when materials or rendering change.

A comma-separated list of styles saves a label image, the undecorated editable import, then each decorated view from the same camera. The integer selects a zero-based spawn. The optional `panel` argument captures the Style panel on the first theme. The scene uses seed 47, detail 92%, wear 72%, clutter 36%, greenery 86%, neutral warmth and 1× brightness. Texture and light preservation are off. Each style uses its first variant unless `variant=<id>` names another, such as `variant=overgrown` with `stone_keep`. Use a checkout with only the pinned maps for the same rotation as the audit.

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

## How the editor finds rooms

The interpreter fills the playable air with a grid, starts at the player spawns and splits what it reaches into rooms at narrow places. A surface is decorated when it belongs to a room. A surface without a room keeps the texture of the original map, so four rules look after the awkward cases:

* **Grates and gaps.** The search goes on behind glass and grates, so the space behind them gets the same paint. It does not pass a hairline gap between two brushes, which would join rooms that a player sees as separate.
* **Thin walls.** A wall thinner than a grid cell still closes the cells it passes through, also when it leans or stands at an angle to the grid. Otherwise two rooms would run into each other through it.
* **Pockets.** An alcove too small for a room of its own belongs to the room that opens into it.
* **Shallow niches.** The sides of a niche, a slit or a lintel are often closer together than one grid cell. Such a face looks for open air in steps of 8 units, up to 48 units away, and takes the room it arrives in. A face that is shut in finds nothing and stays unpainted.

A warpzone counts as a doorway between the rooms on its two sides. Doors, lifts and trains are not walls: their travel stays free of pieces, and what they uncover is painted.

## How the editor identifies an opening

The interpreter checks connections between rooms and looks under horizontal lintels, including ones on diagonal walls and within a single room. It measures the opening from the floor and side walls. When several brushes form one lintel, the reader measures the full depth between the two mounting faces and checks that the sides and underside continue between them. The three outcomes appear separately under **Fix detection** and in the map audit.

| Result | Evidence and effect |
|---|---|
| Doorway | The standing player can cross the threshold. Both jambs have backing at three heights, and the header has backing at five positions across the opening. A frame can mount on a supported side. |
| Passage | The walking route is clear but the frame tests failed. The solver protects the opening and omits the frame. |
| Blocked opening | No standing route was confirmed at the sampled centre. The solver omits the frame. A crouch route, a jump, a moving platform or a different line through the opening may still work. |

Route checks use the [game collision service](../src/VortexArena.Engine/Collision/VmapCollisionBuilder.cs) with the normal 32 × 32 × 69 standing box, player clips, collidable patch triangles and block shapes. The solver checks both landings with a maximum step of 31 map units. It uses static collision only. Moving doors, lifts and game-mode logic need a runtime check. Author-defined block arches retain their explicit meaning. Inferred frames favour rectangular openings between 32 and 256 units wide. Partial or arched openings can remain unframed.

### Moving camera and close detail

[Art studies and measurements](ARENA-ART-STUDIES.md) covers the fitted landmarks, window projections, material sources, production references and exact commands for the Final Rage and Fuse comparisons. Additional arguments for the review scene can be combined.

* `platform` visits the Final Rage platform, the magnified curve, a marker lens, the column foot, the lower room and both approaches to the Vortex passage. `atrium` selects only the overview in addition to spawn.
* `check-models` checks lit regions on original brush models in a matched, non-cycle spawn comparison. A model is sampled only where its compiled face is visible and the unthemed image is bright enough. Zero reference samples means that this camera cannot assess the regression.
* `litter` looks for a supported, visible close view of a themed debris cluster.
* `travel` warms a three-second lateral camera move, then measures another pass with no image readbacks. The scene reports median and 95th percentile graphics processor times and a separate wall-clock interval. Run with `--fixed-fps 60` for consistent motion.
* `reel` adds a separate repeat of that path, exporting every second frame to a numbered WebP sequence. `mist` selects the optional low density volumetric fog setting on Forward+. The regular timing comparison leaves global volumetric fog disabled.

## How a map is composed

The generator works from the whole map down to the single wall. Earlier versions chose decoration wall by wall, which left mouldings that stopped in the middle of a wall and the same panel in every bay.

1. **Districts.** Each theme has three districts, for example the nave, the lady chapel and the crypt of Cathedral. A district sets the colours of wall, dado, frame, metal and accent, the paving, the ceiling, the bay rhythm, the wall motif and the tint of the light. The unit is the place, a whole room in most maps, so the paint changes at a passage or a doorway and never from one wall of a room to the next. A wall that is mostly seen from the next room, across a gallery or over a low roof, takes the paint of that room. A small wall face or floor offcut that runs on into a larger one takes the paint of the larger one. All districts of a theme share its materials, profiles and lamps. [Divide a map into districts](#divide-a-map-into-districts) lists the ways to choose them.
2. **Trim plan.** All base and head mouldings of a map are laid out in one go. Edges that follow on from each other, round corners and curves, up stairs and across material seams, form one circuit. A circuit gets one section, height and colour. A moulding ends in a mitre, against a solid, under a frame, or with a return into the wall. A moulding on a ledge runs through where the ledge narrows for a short stretch. A stretch too short to read as a moulding is left out.
3. **Wall order.** Every tall enough wall gets a composition across its full length: piers, a rail, a dado and framed fields, with the same bay width along the whole elevation. The theme names one of eight orders. Curved walls get bent bays with mitred joints, stairs get raked ones and leaning walls get panels in their own plane. Low, wide walls get long low fields. Each stretch between two corners or openings gets an odd number of bays, so it has a middle. Wall lamps hang on alternate piers at one height. The motif of a district is panelling that may run round a whole room. Its emblem, such as a medallion, a porthole or a rose, stands only on the axis of a few walls, at least 512 units from the next emblem or focal panel. A large room gets up to six and a small one gets one.
4. **Focal panels.** Each theme has one large panel, such as the lancet of Cathedral or the gears of Brassworks. It stands on a few well visible walls and replaces the field of its bay. Two of them keep a distance from each other.
5. **Floors and ceilings.** A distance field of all flat floors and ceilings gives each paving its walls and drops. A floor has a border along its edges, a field aligned with its walls and, in a large space, a rose in the middle. Ceilings get coffers, panels or boards on the same grid.
6. **Lamps.** Ceiling lamps are spaced across the whole map and stand in the middle of coffers or under beams. Each theme has a flush lamp for low ceilings, a pendant, and a large one for high halls. Tunnels and dead ends that no lamp or sky reaches get one of their own.
7. **Natural ground.** Cliffs, dunes and banks are recognised by their shape and the material they share with their neighbours. They take the rock and soil of the theme and no panels, mouldings or paving. Light follows the rounded shape instead of the flat faces of the mesh.
8. **Fairness, contact and light.** The fairness pass moves or removes whatever stands in a route or on a pickup. Then the light is baked.

### Divide a map into districts

**Style → Districts** in the editor and `--districts` on the command line choose how rooms are given their district. The choice is saved in the map.

| Choice | `--districts` | Which rooms look alike |
|---|---|---|
| Auto | `auto` | On a team map, both bases alike and the middle apart, or one district for each half where the map is open. On any other map, neighbouring rooms that are seen together |
| Area | `area` | Neighbouring rooms that are seen together form one area |
| Room | `room` | Each room for itself, with a different district next door where possible |
| Floor level | `floor` | Rooms whose floors lie at a similar height |
| Ceiling height | `ceiling` | Rooms of a similar clear height, so halls differ from corridors |
| Quadrant | `quadrant` | Rooms in the same quarter of the map, seen from above |
| Sides | `side` | Both bases alike, and the middle of the map apart from them. On an open map, one district for each half |
| One style | `single` | The first district everywhere |

A map counts as a team map when flags, goals, generators or team spawns belong to at least two teams. Each room belongs to the team whose base is clearly the shorter walk away. The ground between is shared. It keeps the colours of the theme, with strong red and blue toned down so that it does not look like a base. The rooms of a side get their frames, accents and light shifted toward the colour of the team: red for team 1, blue for team 2, yellow for team 3 and pink for team 4. The two bases of a map get the same district and differ only in this colour. An open team map, with no doors between its bases, is the exception: Implosion, Catharsis and Nexball Arena are examples. There each half gets one district in the colour of its team, and the style changes once, on the middle line. **Team colors**, or `--team-colors` from 0 to 1, sets the strength. The default is 0.6.

### Water

Water, slime and lava are drawn by [VmapLiquids](../game/vmap/VmapLiquids.cs) on every map that is drawn from an editable document, decorated or not. The colour of water deepens with the distance that light travels through it, so a shallow edge stays clear. Moving caustics fall on whatever lies below the surface, shorelines and pillars get a rim of foam, and the view below the surface is tinted by the same water. The [theme](#write-a-theme) can set the colour and the clarity of water. Slime and lava keep the colours of the map. A falling sheet of any of the three flows downward and is drawn from one side. Teleporter sheets and light beams are not liquids and keep the shaders of the map.

### Write a theme

A `.vtheme` file in `data/decor/themes` holds the districts, the natural ground and the kit rules. Leave an empty line in front of every `ground`, `water`, `craft`, `district` and `kit` block, and keep them in this order.

```text
  ground {
    rock 0.235 0.215 0.195
    soil 0.16 0.135 0.105
    cover 0.4
    grain 0.62
  }

  water {
    body 0.014 0.17 0.17
    clarity 1.9
  }

  craft {
    like "sun_temple"
    lamps "jungle_ruin"
    crest "aedicule"
    walls Travertine
    floors Travertine
  }

  district "crypt" {
    display_name "Crypt"
    wall 0.24 0.215 0.175
    dado 0.056 0.052 0.048
    frame 0.34 0.31 0.262
    metal 0.3 0.16 0.06
    accent 0.05 0.2 0.11
    light 0.989 0.889 0.752
    bays 1.12
    motif 2
    paving Flag
    floor 0.155 0.145 0.125
    tile 0.12 0.11 0.095
    soffit Coffer
  }
```

Colours are linear pigments. `bays` scales the bay width, `motif` selects one of the wall motifs of the order, and `cover` and `grain` set how much soil lies on the rock and how coarse it is. The pavings are Flag, Checker, Hex, Herringbone, Parquet, Tatami, Plate, Octagon, Cobble, Lozenge and Plank for floors, and Coffer, Panel and Board for ceilings. `body` is the colour that deep water scatters, and `clarity` is 1 for a clear pool, less for silt and more for spring water. Leave the `water` block out to keep the hue of the map's own water. Keep the light close to neutral and put the colour into the pigments and accents. Strongly coloured light takes the contrast out of the materials of a room.

The joinery, lamps and carvings are drawn by code. A `craft` block says whose a theme uses. `like` names a built-in theme for frames, fittings, props and mouldings, and `paint` one for wear and stains. `lamps` and `crest` name a lamp style and the centrepiece of a long wall. `walls` and `floors` select a generated material. The validator lists the names it knows when one is wrong.

A variant can repaint the districts, which makes it a color scheme. Put a `paint` block for each district at the end of the variant, sorted by the ID of the district. Name only the colours that change.

```text
    paint "crypt" {
      wall 0.12 0.16 0.24
      accent 0.62 0.34 0.05
      light 0.92 0.95 1
    }
```

| Order | Themes |
|---|---|
| `order_plate` | Brassworks, Foundry, Ironclad, Reactor Core, Undercity |
| `order_timber` | Canopy Lab, Dojo, Dragon Court, Longhall, Mycelium Grove |
| `order_gothic` | Cathedral, Infernal, Ossuary |
| `order_deco` | Deco Tower, Grand Library, Marble Forum, Observatory, Salt Palace, Sugarworks, Velvet Opera |
| `order_masonry` | Adobe Pueblo, Cloud Monastery, Crystal Hollow, Elder Runic, Frozen Keep, Jungle Ruin, Stone Keep, Sun Temple |
| `order_organic` | Coral Grotto, Hive |
| `order_module` | Installation, Modernist Gallery, Neon District, Orbital Station, Polar Station, Sunset Arcade, Void Platforms |
| `order_tile` | Atomic Age, Azulejo Court, Tideglass |

### Where it still falls short

The generator knows geometry and not intent. Rooms of the source map that are only corridors between two ramps get the same care as its centre. Decoration is fitted once, for the standard deathmatch version of a map, so a wall that exists only in a race version can show a skin without its wall. Large curved upper walls and single columns stay plain. Check a new combination of map and theme with the cameras in the next section before publishing it.

## How the editor builds the preview

While a preview is being built, **Decorating** below the toolbar shows the stage and elapsed time. Placement
counts rooms and the lighting pass measures the share of surfaces processed. These numbers apply to the
current stage. A simultaneous **Sky** job has its own timer.

* **Layout.** The playable-air grid starts at 16 units. Its cell size grows to keep the entire padded map within 1.6 million cells. This keeps distant spawn areas in bounds. Thin openings can still merge or disappear in the inferred layout. Exact source geometry stays in the inventory.
* **Mounting.** The solver finds the visible corner when a brush extends behind its neighbour. It checks that the hidden tail is covered, then fits panels and trim to the same intersection. The solver cuts trim around doors and open passages and joins matching profiles with bounded miters. Joined lengths share a texture phase, including an integral repeat count around closed loops. Sweep ends retain caps so a neighbour can be removed by the fairness pass. Support probes reject unsupported pieces. Raised openings alone cannot receive panes or bars. Explicit glazing and semantic window blocks are eligible.
* **Relief.** A higher Detail value keeps the pieces of a lower one and adds to them. A moulding that was pinned or edited by hand stays when a lower value removes the rest of its circuit. Explicit floor inlays rise at most 0.84 units. Relief stays within 8 units at the height of a player and 24 units above. The same override, clear-mask, batching and fairness paths apply to all pieces.
* **Joints.** Wall sections, piers and mouldings that meet are mitred at their real corner. Triangles without area and slivers that turned over at the joint of a curve are removed before a piece is stored. The tests check every piece of four maps for faults of this kind.
* **Pillars.** The reader measures a column along its broadest upright face and checks all eight corners of the fitted box against the original brush planes. Thin diagonal walls and tapered pieces cannot receive a rectangular wrap. Short, ambiguous blocks stay bare unless confirmed as pillars under **Fix detection**.
* **Surfaces.** Patch skins follow the map tessellator. Surface probes use the corresponding quadratic patch or planar projection. Weather, painted marks and local lighting share this frame. Two padded atlases carry weather weights and local light with ambient visibility. Large faces have more samples than small ones, and faces of one room and material share a page and a draw whatever their resolution. Each run stays addressable.
* **Finish.** The six panel profiles are `lancet`, `lattice`, `sunburst`, `heat_sink`, `conduit` and `carapace`. The rule's `width` sets the size of the panel. Its `secondary_role` supplies the second texture and `light_color` supplies the inlay colour. The inlays share the frame's draw call and emit without allocating a light per panel. `emits_light` controls fixture placement separately. Broad courses use derivative-filtered joints. Rust, wear and damp follow edges, joints and the foot of a wall. The secondary texture adds fine grain. The seed changes colour, wear and fine detail. Edges affect the normal, metallic and roughness response.
* **Original materials.** [DecorMaterials](../src/VortexArena.Decor/DecorMaterials.cs) generates milled alloy, oxidised brass, travertine, slate, ice, cedar, porcelain and chitin. The renderer creates a pair of 512 × 512 textures on first use and shares them across rooms. One stores linear colour and metalness. The other stores two normal components derived from wrapped height differences, height and roughness. The textures occupy about 2.7 MiB per set with mipmaps. The cache stores the choice of set.
* **Shading.** A triangular grid blends three offset samples with explicit texture gradients to break repetition across brush seams. The same offsets drive colour, normal, roughness and near-field parallax. At high Detail the generated material covers the field continuously across plates. Recesses darken where trim meets its mount. Other styles without a generated set retain the diffuse-based relief estimate. Overlays blend in three world-space projections. Seeded streaks, splatter and damp highlights add local variation. Folded leaves and fern leaflets flex in the vertex shader. Luminous layers and fixture lenses emit light.
* **Lighting.** After fairness corrections, Enhanced lighting traces fixture contributions across visible openings and blocks them at solid walls. Glowing strips and panels light the surfaces near them. A lamp throws a paler light than the colour of its glass. The light of a face is sampled only where a room can see it, so a stair string or a ledge does not take the darkness of the hollow behind it. A limited set of live lights adds highlights. Dim interiors get neutral ambient fill to retain shadow detail. The theme controls sun shadows, atmospheric colour and fog while active. Themed lighting uses the visibility atlas for ambient occlusion. Enhanced lighting on Forward+ at quality 1 or higher mirrors a baked picture of the room in polished surfaces when the theme owns the lighting. Quality 2 adds screen reflections. The Compatibility renderer retains the baked visibility, lighting and debris contact data. Themed lighting disables the stock screen-space ambient occlusion pass, which turned unmodified submodels almost black on Stormkeep. Quality 2 on Forward+ uses a bounded short-range depth pass for small contacts. It leaves at least 45% of the linear radiance even in a tight corner. The original settings return on comparison or clear.
* **Responsiveness.** The walls and light samples of a map are worked out on several processor cores. A solve takes between a few seconds and about 20 on the largest map. Most of that is the light bake, which uses half the cores and is stored in the baked cache. At 256 or more surface runs the editor snapshots geometry and queues preview solves off the main thread. New edits supersede queued recipes. Only the latest completed result is published. An edit to one room solves that room alone and measures the light again only there, in the rooms next door and where its lamps reach. That takes about half the time of a full solve. Lamps that other rooms would move in answer to the edit stay where they are until the next full solve, which the game and the saved cache always use. Meshes and textures that are the same as on screen stay on the graphics card, so a new result after an edit uploads little more than the light that changed. Interpretation, scene upload and runtime cache misses can still take time. Save a baked cache for repeated loads of a large map.

## Save a generated map from the command line

```sh
./vx decorate input.bsp --style canopy_lab --variant orchid --seed 47 \
  --detail 0.92 --wear 0.72 --greenery 0.86 --clutter 0.36 \
  --keep-custom-textures false --keep-custom-lights false \
  --out greenhouse.vmap --bake-cache greenhouse.vmap.cache
```

The generated geometry, masks, projections and lighting are derived from the recipe. Version 24 of the decoration cache stores the room finish and material set, fitting directions, portal reveal coordinates, generated meshes and masks. It uses Brotli compression and a SHA-256 checksum. A cache miss, including an older blob, regenerates decoration from the saved map. The cache accepts up to 256 MiB of decoded decoration. Larger solutions can still render from the recipe. `--bake-materials` writes material layers onto brush faces. Preserve the recipe to retain curved skins and props.

Add `--districts <choice>`, `--team-colors <0–1>` or `--lighting "enhanced 24 8 6 0 0"` to save those choices too. The last one selects Fast lighting, which draws a decorated map quickest. See [What a decorated map costs](LIGHTING-QUALITY.md#what-a-decorated-map-costs).

## Profile the Windows release

Use an empty destination name for the pairs. The command creates `original` and `themed` subdirectories with the same editable geometry and the same map names. It bakes the themed map, reloads it through the game’s decoration policy and requires a cache hit with a matching solution fingerprint. The command selects themes by the full audit order so profiling a subset keeps the same recipes.

```powershell
.\vx.cmd export --preset windows-client
.\vx.cmd decorate --profile-pairs _scratch\decor-pairs afterslime,catharsis,courtfun,geoplanetary,implosion,runningmanctf,techassault
python tools\decor-perf.py _scratch\decor-pairs --check
python tools\decor-perf.py _scratch\decor-pairs
```

These seven maps cover the six largest generated triangle counts plus the highest number of surface batches in the seed 47 rotation. Recheck the audit when changing recipes. The triangle counts describe entire maps, so the largest count may cost less to render from a particular viewpoint.

`--check` validates the files and prints the schedule. With no flag, [the harness](../tools/decor-perf.py) runs the [release profiler](PERF-DEBUGGING.md) in the six-bot demo scenario. It warms up both versions and measures two pairs in opposite order. Each capture defaults to 65 seconds and excludes the first 20 from the comparison. The runner checks for an explicit map load, rejects an unexpected decoration state or a missing cache hit, and stops if another client is running. The harness checks the release banner and rejects a change in the reported graphics environment between runs. Results go in `_scratch/decor_*.json`. Positive frame-time differences mean that decoration cost more. Check both samples before interpreting the tail. Bot routes vary between runs.

Use the same explicit `.vmap` paths for a playtest. Compare a lap through the busiest room, tight turns, doorways, stairs, lift stops and jump landings. Check player and item visibility, silhouettes, false ledges and clipping at eye level. Record the map, route, recipe and position of any issue so a later pass can reproduce it.

For a smaller sample, append map names after the directory. Use `--scenario idle` to measure a stationary camera. For a manual playtest, launch the Windows release with `--data` pointing to the checkout's data folder and `--host` pointing to the absolute path of the themed `.vmap`. Inspect stairs and frame edges in motion, check sightlines across rooms and compare with the matching original map. The screenshots and automated fairness checks do not measure playability or hardware frame times.
