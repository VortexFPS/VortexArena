# Reading an arena at speed

See the [ten concept studies and rendering notes](ARENA-ART-STUDIES.md) for the newer architecture, colour, floor inlays, weathering and lighting pass. The newest pass, [rooms, water and frame rate](#december-2026-rooms-water-and-frame-rate), comes first, followed by [composing the whole map](#december-2026-composing-the-whole-map). The sections after them describe earlier versions of the generator and are kept for their findings and numbers.

The design target is a player who can pick out a landing, a doorway and the far side of a room at a glance. The generator fits an outline to the existing collision layout, chooses a few walls for identification, and reserves grain, bevels and wear for closer inspection. The two most heavily revised kits are Canopy Lab and Dojo.

## December 2026: rooms, water and frame rate

Playing decorated maps, rather than looking at pictures of them, brought up a second list of faults. Most came from the map being rebuilt from its editable brushes, which lose things the compiled map had.

| Fault | Cause | Change |
|---|---|---|
| A wall in another style than its room | A district was chosen per wall and per floor, by position | A room is one district. Openings, height and enclosure decide what a room is, and every surface it can see goes with it |
| Only one way to divide a map | Districts were always areas grown from the map's centre | Seven more: room, floor level, ceiling height, quadrant, side of the map, one style, and Auto, which picks sides on a team map and areas elsewhere. See [divide a map into districts](PROCEDURAL-DECORATION.md#divide-a-map-into-districts) |
| Red and blue on the wrong side | Themes had warm and cold districts that landed anywhere | Flags, goals, generators and team spawns give each side to a team. Frames, accents, glass and light lean toward its colour, and strong red and blue are toned down in the middle |
| Solarium's water was an opaque sheet | Its shader adds the water to the picture, and the decorated path drew every such shader as a solid surface | Water, slime and lava are drawn as [liquids](PROCEDURAL-DECORATION.md#water) with depth, foam at the edge and caustics below the surface |
| The floor at the bottom of Warfare disappeared | It is a mesh model, and only brushes and patches were imported | Compiled meshes are kept in the map document and drawn |
| Warpzones were flat walls that nobody could walk through | A match on an editable map never registered the zones, and buried-face removal took some of their windows | The zones are read from the map document. A window never hides another face and is never hidden |
| The view through a warpzone was washed out | The second camera applied the fog and the tone curve of the picture, and the main camera applied them again | The window undoes the tone curve of the second camera and takes no fog of its own, so each is applied once |
| Two styles met in the middle of a warpzone | The rooms on its two sides did not know about each other | A warpzone joins its rooms like a doorway does, and both sides share a district |
| Whole rooms and spaces behind grates kept the original texture | The search for rooms stopped at grates, leaked through hairline gaps between brushes and gave up on small pockets | The search passes grates, treats a hairline gap as closed and gives a pocket to the room that opens into it |
| One panel of a corridor in the style of the room behind it | The search for rooms leaked through thin walls that lean or stand at an angle to its grid | Such a wall is thickened for the search until it closes the grid cells it passes through |
| One slanted face of a corner in the paint of another district | Each small face of a stepped or bent wall voted for a district by its own position | A small wall face that runs on into a larger one of its room, with a bend of less than 60 degrees, takes the paint of the larger one |
| A ledge moulding with a gap in the middle | The ledge narrowed for a short stretch, and the moulding stopped where it no longer had room behind it | A moulding that goes on beyond the narrow stretch, with a real ledge on both sides, runs through |
| Unpainted strips in niches, slits and lintels | A face was given to a room only if the air right in front of it was open | A face that finds no air in front of it looks for a way out over the next 48 units, through open air only |
| Waterfalls lay on their back or showed both sides at once | Every face of a liquid was drawn as a still surface | A falling sheet flows downward and is drawn from one side. Teleporter sheets and light beams keep their own shaders |
| A piece of the ceiling floating in a waterfall | The falling water bends the picture behind it, and the bend reached rock that hangs in front of the water | The bend is dropped where it would show something nearer than the water |
| Invisible walls, and players caught in sheets | Thin sheets that the compiled map let through became solid brushes | The importer keeps the pass-through mark of a brush, in the map file as well |
| A white ball in the air near a pool | The light a pool throws on its walls fades out with height, and rounding could make the last pixel of the fade not a number. Bloom spread that pixel | The fade stops at zero, and so do two like it in the water and waterfall shaders |
| Paint and pieces in lift shafts and door gaps | Decoration treated moving parts as walls | Doors, lifts and trains keep their travel free, and the pit below a lift is a floor |
| Brown walls in a red base | A teal wall painted over in red gives brown | A surface that loses its own opposite colour gets a thicker coat of the team colour |
| Players dropped from a server while a decorated map loaded | The connection timed out in the middle of loading | The time limit is a minute while a map loads |
| Long loading of a decorated map | The stored decoration was read, checked and prepared on the main thread | That happens beside the rest of the loading. With eight bots Courtfun went from 11.1 to 9.0 seconds and Solarium from about 10 to 7.6, in a debug build |
| Low frame rate | Models cut into slivers, no visibility culling, one shader for every surface | See [what a decorated map costs](LIGHTING-QUALITY.md#what-a-decorated-map-costs) |

Share of the places a player can stand from which the room around them mixes districts, counted when more than 3 % of what they see of their own room wears another one than the rest:

| Map | Before | After |
|---|---:|---:|
| Warfare | 68 % | 3 % |
| Running Man | 63 % | 13 % |
| Opium | 51 % | 1 % |
| Solarium | 50 % | 7 % |
| Stormkeep | 47 % | 6 % |
| Bromine | 42 % | 13 % |
| Fuse | 36 % | 9 % |
| Glow Plant | 35 % | 7 % |
| Final Rage | 28 % | 3 % |
| Erbium | 25 % | 3 % |

What is left are balconies and wide openings where one room really looks into the next. Implosion is the worst team map at 31 % and Catharsis follows at 28 %, because their halls have no doors between them.

There are now 40 styles, and each has eight colour schemes instead of three.

## December 2026: composing the whole map

Reviews of the earlier passes kept finding the same three faults. Trim stopped in the middle of a wall or sat where no edge was. The same panel or emblem came back on wall after wall. A map had one paint scheme from end to end. All three had one cause: the solver decided each wall, and often each metre of trim, on its own. It now plans the whole map first and then fits the parts. [How a map is composed](PROCEDURAL-DECORATION.md#how-a-map-is-composed) describes the steps and how a theme controls them.

| Fault | Cause | Change |
|---|---|---|
| Trim that ends for no reason | Every edge got its own moulding, height and chance of being left out | One trim plan for the map. Edges that follow on from each other form a circuit with one section, height and colour. The Detail dial keeps or drops a whole circuit |
| Trim in odd places | Any short edge qualified, including steps, kerbs and brush seams | Stretches too short to read as a moulding are left out. An end turns back into the wall instead of showing a cut face |
| Repeated accents | Panels and emblems were placed by chance on free wall | Every wall has a composition over its full length with one bay width per elevation. A theme has one focal panel, used on a few well visible walls |
| One paint scheme everywhere | Colours belonged to the theme | Three districts per theme with their own colours, paving, rhythm and light. They change at doorways. Materials, profiles and lamps stay the same |
| Rooms that looked flat or black | Lamps followed the original map, and light samples fell into closed hollows | Ceiling lamps are spaced across the map, unlit passages get one, and light is sampled where a room can see the surface |
| Paint and mouldings that broke off on a round tower | Each curved course of a tower was a wall of its own | Courses that stand on each other count as one wall. A moulding goes all the way round, and paint changes only where the curve ends |
| Scraps of the wrong paving beside pillars and stairs | An offcut of a floor was assigned to a district by its own position | An offcut takes the paving of the floor it runs on into |
| A line of light across a hall floor | Every large face had 8 × 8 light samples, whatever its size | Up to 24 × 24 samples, about one every 64 units, and [faces that run on into each other agree at their seam](LIGHTING-QUALITY.md#light-in-decorated-rooms-december-2026) |
| Glowing floor joints that went dark halfway across a room | The glow followed a noise pattern that dropped to nothing | The noise only varies the strength. A lit floor is lit from wall to wall |
| Cathedral and Stone Keep looked grey from end to end | Two of their three districts had neutral walls and floors, and boarded ceilings copied the pale stone of the frames | Each district has a colour of its own: honey limestone, painted blue and painted red in the Cathedral, brick, oak and slate in Stone Keep. Boards are timber |
| Paved cliffs | Rock was treated as wall and floor | Natural ground is recognised and takes rock or soil without panels, trim or paving |

Two audits compare the generator before and after. Both use the same rotation of 30 maps and 20 themes, one theme per map, with no errors and no map issues in either.

| Trim ends | Before | After |
|---|---:|---:|
| All ends | 79,320 | 108,540 |
| Joined to the next piece | 32,977 | 78,723 |
| Against a solid or a frame | 13,534 | 9,905 |
| Turned back into the wall | none | 19,563 |
| Joined to a different section or height | 10,257 | 276 |
| Open: bare corner, middle of a wall, or step | 22,552 | 73 |

| Across the same rotation | Before | After |
|---|---:|---:|
| Pieces | 65,246 | 113,970 |
| Kit triangles | 8,158,756 | 17,005,681 |
| Skinned faces | 115,866 | 135,640 |
| Surface batches | 5,043 | 5,252 |
| Lights | 4,851 | 4,728 |
| Focal panels | 1,140 | 165 |
| Solve time, all maps | 57 s | 167 s |
| Solve time, slowest map | 12.0 s (Catharsis) | 17.2 s (Afterslime) |

Most of the solve is the light bake, which a baked cache stores. Skinned faces rose because small faces beside stairs and on ledges used to stay bare. Surface batches stayed level although three districts now wear different paint, because faces of every light resolution share a page.

GPU time per view on an RTX 3080, 1600 × 900, four samples of anti-aliasing, Forward+, median of each of five views:

| Map | Without decoration | Before, original light | Now, enhanced light |
|---|---:|---:|---:|
| Fuse · Stone Keep | 2.7–3.1 ms | 2.8–3.7 ms | 3.8–4.6 ms |
| Fuse · Dojo | 2.7–3.1 ms | not measured | 4.4–6.1 ms |
| Stormkeep · Stone Keep | 1.9–2.6 ms | not measured | 2.9–4.6 ms |
| Stormkeep · Dojo | 1.9–2.6 ms | not measured | 3.9–5.0 ms |

The earlier generator with the enhanced light took 4.9–6.1 ms on Fuse · Stone Keep. A decorated map now uses that light unless its author chose another. See [what keeps the live shadows cheap](LIGHTING-QUALITY.md#what-keeps-the-live-shadows-cheap). These are single captures of still cameras in the review scene. They do not include players, weapons or effects.

What remains is listed under [where it still falls short](PROCEDURAL-DECORATION.md#where-it-still-falls-short). `./vx decorate --audit-maps --solve --json` prints the position of every open trim end as `openTrimEnds`.

## What informed the design

| Production reference | Decision in Vortex Arena |
|---|---|
| [Riot on building Ascent](https://playvalorant.com/en-us/news/dev/the-birth-of-ascent/) describes keeping the area behind players quiet. | Score candidate walls against the local floor height, including on raised routes. Prefer higher, broader areas. Reserve floors for pickups and leave the underside of platforms to lighting. These heights are tuned in arena units. |
| [Bethesda on modular kits for Fallout 4](https://www.gdcvault.com/play/1022930/-Fallout-4-s-Modular) ties reusable kit design to repeated level reviews. | Review a small kit on the real layout from stable cameras. A first pass repeated a seal in almost every panel and put plants on stairs. Replacing the repeated seal with secondary framing and testing the footprint both made a visible difference. |
| [Epic's shape grammar](https://dev.epicgames.com/documentation/en-us/unreal-engine/using-shape-grammar-with-pcg-in-unreal-engine) fits modules to a span, with selected modules absorbing excess width. [The UE 5.8 City Sample](https://www.unrealengine.com/learning/city-sample-gets-a-major-update-with-pcg-and-unreal-mcp-workflows) uses presets for buildings and roads and reusable assemblies. | Assemble supported bays before placing ornaments. Keep a bounded centrepiece and let the side screens absorb leftover width. This preserves a circular seal on long walls. |
| [Guerrilla on Horizon Zero Dawn](https://www.guerrilla-games.com/read/gpu-based-procedural-placement-in-horizon-zero-dawn) describes artist-defined placement rules and paint control. | Keep theme rules, masks and overrides. Reject sites without room for the footprint. A seed ranks eligible locations after geometry has ruled out bad fits. |
| [SideFX's Sweep](https://www.sidefx.com/docs/houdini/nodes/sop/sweep.html) carries a section along a path. | Sample vertical quadratic patches at the skin tessellator's stations. Carry the same cross section, depth, material and cumulative texture distance between compatible wall ends. |
| [Epic's DetailTexturing function](https://dev.epicgames.com/documentation/unreal-engine/texturing-material-functions-in-unreal-engine?lang=en-US) separates fine surface detail from the broad texture. | Reduce independent plate colours and use the second texture for fine grain. Reduce joint and normal strength as the pixel footprint grows. |

These are adaptations in the existing C# solver and Godot shader. The geometry comparisons use the engine itself so that the imported control nets, solver, fairness adjustments, surface atlas and material response all participate.

### Why select and fit before randomising

The repository's [FacadeLab study](../tools/FacadeLab/README.md) compared a fixed rule sequence with local wave function collapse, a method for selecting compatible neighbours. Its [stair study](../tools/FacadeLab/SECTIONS.md) also treats a climb and its landing as one elevation. A wide variety of tile sequences can still repeat the same silhouette at every slot. For this pass, the production solver first checks support and doors, then composes entire wall sections, then decides where ornament is useful. The existing seed and Detail controls operate within that selection. This keeps the incremental room solve local and predictable. The separate experimental renderer is not a runtime dependency.

## Seven reported views

1. **Atrium.** Repeating lights and emblems competed across adjoining walls. Rank eligible assembled fields by usable area, floor clearance and seeded variation. Reserve space across parallel and perpendicular neighbours. A Canopy Lab feature has bowed mullions and a short light. Quiet side screens have a high cross rail.
2. **Under the balcony.** The wall generator also covered ceilings. Automatic panels now require a near-vertical wall at least 78 units wide and 86 high. Existing explicit overrides can still address individual slots.
3. **Upper gallery.** Dojo uses light plaster behind cedar framing, a vermilion disc and a brass lip. An automatic signature screen excludes another within 610 units in the same room and panel rule. Separate rooms can be visible together.
4. **Deck.** A single merged wall can include several top heights. Find lower horizontal tops, intersect the whole profile with the supporting polygons, and subtract intervals covered by wall immediately above. This recovers the exposed part of wall 173 leading into the foreground balcony. Wall 217 also connects a level landing and a ramp. A four-sided fascia with vertical ends and parallel sloping edges can continue that profile up the ramp. Its end cuts stay vertical so the shared outline matches.
5. **Curved fascia.** A planar strip ended at the first curve. The solver now bridges two matching open ends. Per-segment support normals keep depth measurements local on inside bends. The Final Rage test checks the outer bend on patch 97, inner bend on 90 and the stepped side on 132. Each has eight segments and nine interfaces including both straight ends.
6. **Column foot.** Patch 84 has repeated control points. Cross products at the corners of the control net missed a valid triangular floor. Integrating the quadratic derivatives at four interior samples per tile recovers orientation and area. A flat, unpainted infill can share the mask and light projection of a touching floor in its room. Sloping and individually painted surfaces keep separate projections.
7. **Garden.** A fresh Dojo solve on the prototype placed 41 fern clusters and 66 moss clumps. Dojo now omits those two rules. A separate safeguard rejects reuse of a partial room solution after a global theme, content, seed or variant change. Intentional per-room theme overrides still apply.

## Findings beyond the reported views

* **Stairs.** Short risers were enough to qualify for a plant. A floor-margin cluster now requires a wall at least 40 units tall, backing 32 units up and floor support farther out. The Canopy Lab stair camera is included in the comparison.
* **Hanging foliage.** Five hanging clusters extended into the treads of flight 180 on Fuse. Three downward traces now check the actual drop of each automatic wall-head cluster. A separate screen check reserves one player width beside a stair through its rise, including the relief of the screen. This cleared the buried screen beside flight 44 on Stormkeep.
* **Material identity.** Runningman in Void Platforms had high-contrast, speckled oxidation on floors and roofs. Milled alloy replaces verdigris for paving in that theme. The tint and sunset lighting still influence the colour.
* **Pickup clearance.** Stormkeep in Dojo had two eight-segment bands with one segment each removed for a small health item. The clearance pass now removes the entire affected connector if any of its chords or either supporting strip goes missing. A regression test checks patches 134 and 277, the reason for rejection and the continued presence of other curves.
* **Author controls.** The solver respects painted exclusions and per-piece overrides. The connector requires two compatible, unmodified ends. Previously baked decoration is invalidated by format version 6. Rebuild a saved cache to keep the faster loading path. Recheck old manual overrides if the new interpretation changes a run ID.

## Reproducing the review

Install the pinned packs and build the debug host as described in the [review guide](PROCEDURAL-DECORATION.md). Use a clean directory for each set of outputs. The debug scene writes into `screenshots/`. Preserve the previous set before rerunning.

```sh
mkdir -p screenshots
dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj --filter 'FullyQualifiedName~Decor'
./vx decorate --audit-maps --solve --json > screenshots/decoration-audit.json
godot --path . --render-thread safe --resolution 960x540 --audio-driver Dummy --rendering-method gl_compatibility res://game/decor/DecorReview.tscn -- finalrage canopy_lab,dojo 0 platform survey
godot --path . --render-thread safe --resolution 672x378 --audio-driver Dummy --rendering-method gl_compatibility res://game/decor/DecorReview.tscn -- runningman,stormkeep,fuse cycle 0 survey
```

The optional `platform` argument adds the seven reported poses and two Vortex hallway views to Final Rage. Camera origins use the rounded coordinates in the reports plus 22 units for eye height, with vertical fields of view of 74° and 17° for the close-up. These approximate the player views. The offline scene has no weapon or HUD. The review uses seed 47, default variants, 92% detail, 72% wear, 36% clutter and 86% greenery, with custom lights and textures off. The comparison baseline uses the prototype at `1dee03a3` plus the camera code alone. The rotation tests one theme per map, so Final Rage also receives an independent Installation solve.

## Earlier clutter reduction measurements

These numbers belong to the generator before the pass above.

Both rotations checked 30 maps across 20 themes. The audit checks map and skin coverage, mesh validity, finite positions and the fairness outcome after automatic adjustments. At that time it also checked for incomplete groups of curve segments. The trim plan has made that check unnecessary. A single style per map is a sample of the combinations.

| Across the same rotation | Prototype | Revision | Change |
|---|---:|---:|---:|
| Generated pieces | 64,320 | 50,398 | -21.6% |
| Kit triangles | 13,024,373 | 6,703,091 | -48.5% |
| Skinned surface runs | 114,811 | 115,866 | +0.9% |
| Surface batches | 4,999 | 5,043 | +0.9% |
| Generated lights | 4,641 | 4,641 | +0.0% |

The revised solver built 291 curved connectors on 12 maps. Flat floor patches shared a brush projection in 682 cases across 20 maps. Additional coverage increases some surface counts. Segmenting curved bands also costs individual pieces. Kit triangles exclude the original map and the separate surface skins. Frame time requires separate profiling.

| Map and theme | Pieces before | Pieces after | Wall fields after | Curved connectors | Shared floor patches |
|---|---:|---:|---:|---:|---:|
| afterslime · canopy_lab | 4,439 | 2,888 | 46 | 0 | 6 |
| atelier · cathedral | 1,793 | 2,284 | 88 | 110 | 188 |
| bromine · dojo | 3,042 | 1,915 | 145 | 0 | 0 |
| catharsis · elder_runic | 4,195 | 3,265 | 78 | 0 | 0 |
| finalrage · installation | 989 | 1,013 | 49 | 19 | 41 |
| fuse · jungle_ruin | 2,909 | 2,285 | 81 | 0 | 12 |
| runningman · void_platforms | 1,229 | 959 | 29 | 0 | 2 |
| stormkeep · dojo | 1,535 | 996 | 20 | 18 | 65 |

### The two reported styles

On the seven Final Rage cameras, the Canopy Lab solve changed from 1,403 pieces to 986 and Dojo from 956 to 761. The final counts include 57 and 56 wall assemblies respectively. These two passes are separate from the rotation in the table above. Neither the absolute piece count nor the triangle count measures visual quality. Inspect the relative size of landmarks, unbroken edges and amount of open wall from a player's eye height.

### Stress checks

I also ran three seeds (1, 47 and −31415) and two Detail values (0.50 and 0.92) on Final Rage with Dojo and Canopy Lab, and Runningman with Tideglass. Other dials matched the review recipe. Across those 18 solves I checked mesh validity, the fairness result, automatic panel orientation and completeness of curved segment groups. The three Final Rage bends and the ramp persisted across all 12 Final Rage solves. Dojo had zero foliage clusters. Automatic wall fields vary with the seed and detail.

### Boundaries

The section fitter leaves ambiguous T junctions, incompatible or isolated ends, tight turns, twisted patches and unsupported slopes capped. A sightline through several rooms can show more than one focal screen. The algorithm ranks geometry locally and has no understanding of a match objective's narrative significance. The original map can retain visible special materials, props and small wedges along edges. Collision, pickups and source archives are untouched. The comparison uses the compatibility renderer and static cameras. It does not establish live frame rate, motion stability, Forward+ lighting or parity with a hand-authored level.
