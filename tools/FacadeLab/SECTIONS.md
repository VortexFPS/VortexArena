# Following the climb

**Treat the stair, landing and wall as a single elevation.** The lower moulding follows the rise. The upper moulding follows the ceiling. They share the same supports. Each recessed wall field ends at a support, with the strongest contrast at the foot and head. There is no tile to place halfway up a blank wall.

This is a separate, render-only experiment in [FacadeLab](README.md). It uses the same four checked archives and the tested control at `f73636d4e4243068e9cc3a10b1928350b5675f1f`. No runtime, map or theme reads these recipes. The optional Godot project is copied into the output directory. The engine never opens the game project for these captures.

![The baseline, earlier grammar, hand study and new rule](evidence/climb.jpg)

## Reading the 51 screenshots

The most useful comparison is **Final Rage → Landing → Hand study vs Recess + stone**. The hand version leaves a little more room for the middle of the wall. It also crowds the two uprights on the lower landing. I prefer the eight-unit rule. From the bottom of the stairs it retains the continuous edge, with less apparent space behind collision. From above, the stone joints reveal the turn into the hallway. The industrial plates are quieter in that view. Neither variant has a strong landmark at the top yet.

The survey views keep the same eye and target across treatments. The standalone Godot viewer uses a common directional light setup, material shader and a fill light held fixed across each comparison. The three angles on the Final Rage stairs share one world-space fill. The control uses the actual solved meshes and illustrative pigments. The earlier grammar recreates the first experiment from its source ledger. The new elevations start from the static world mesh and leave out the earlier decorative pieces, including the ceiling kit, fixture trims and floor borders. This is a whole geometry comparison. A difference cannot be attributed to a single rule in isolation.

![Stair approaches across four imports](evidence/flights.jpg)

* **Fuse** has one backed side in the survey view. The rule keeps the open side free. A first capture showed stripes cutting across the upper steps. The last riser, face 2719, extends from z = −256 to −128 behind the stair, with only eight units visible. Reserving the fronts under confirmed tread noses removed this error. The test checks face 2719 and requires disjoint wall and riser sets. The new rule reserves 64 tall fronts on this map. All three other maps retained exactly the same meshes after that fix.
* **Runningman** keeps the open risers, with trim up both side walls. The upper end still changes abruptly where the supporting wall height changes. Some exterior bays repeat too regularly.
* **Catharsis** keeps the pre-modelled stair openings. The control has several trim pieces across the flight. Those pieces are absent from the rebuilt study because it omits the control kit. The room camera points into a curved surface even in the control. It offers no useful evidence for the new walls.
* **Final Rage** still has a bare wall around an angled doorway in the room view, a bright exterior deck and sharp grout lines at distance. The profile only spans supported height ranges. The close corner view shows a stop at a change of host. The proof is strongest for the stair, weaker for arbitrary room transitions.

These are screenshots of an isolated Godot 4.6.3 Forward+ project on Linux, rendered with Vulkan llvmpipe. They are useful for judging geometric joins. They omit the game’s final materials, illumination, dynamic models, transparent surfaces, entities and effects. The large bright planes, shadow contrast and missing ceiling kit make this a modelling review. I would not sign off on final arena art or on visibility in motion from these images.

## Decisions from environment art practice

* Riot describes [preserving the greybox and managing values](https://playvalorant.com/en-gb/news/dev/the-art-of-valorant-map-environments/) and [keeping detail clear of silhouettes on Ascent](https://playvalorant.com/en-us/news/dev/the-birth-of-ascent/). I kept the middle of the wall quiet, put the contrast near edges, and held the original collision world fixed. The appropriate contrast for Vortex Arena still needs a gameplay test.
* [Epic’s modular level design guide](https://docs.unrealengine.com/udk/Three/rsrc/Three/ModularLevelDesign/ModularLevelDesign.pdf#page=4) and [Matt Olson’s modular environment breakdown](https://80.lv/articles/004adk-modular-sci-fi-level-in-ue4-by-matt-olson) informed the decision to build a corner, a threshold and a change in pitch before multiplying a decorative module. I tested the same junction from below, across and above.
* The [SideFX sweep](https://www.sidefx.com/docs/houdini/nodes/sop/sweep.html) and [planar tiles](https://www.sidefx.com/docs/houdini/nodes/sop/planartiles.html) operations illustrate two useful constructions. Here they are implemented independently in C#. Carry a profile down a path, then cut world-aligned masonry to the available footprint. No claim about the internals of any particular game follows from the reference.

## Hand study on Final Rage

The survey camera faces the same staircase as the supplied image. It is a close visual match, with no camera metadata available in the attachment. The two wall planes are at x = 832 and 1024. The foot rises from z = 64 at y = 384 to z = 128 at y = 256. The soffit stays at z = 256. The imported wall triangles include faces 325 and 355. The sloped stringers include faces 2104 and 2148.

The hand version edits those two elevations in memory. I picked pier positions at y = 414 and, on the longer side, 217. I used a deeper ten-unit recess and added a brass return under the crown. The automated cut places piers 18 units beyond the slope changes, at y = 402 and 238 where supported. It uses eight units of depth. Only the hand reference and regression assertions know these map coordinates. Both versions share the same floor and stair recipe. No source map was edited.

## What the rule does

1. [Contours.cs](Contours.cs) groups upright world triangles by oriented plane. It slices at projected vertices and joins touches at both ends of each interval. A gap at either end keeps the parts separate. Source area must agree with covered area. Uncertain planes keep the original triangles. Changes in foot or head slope survive simplification. Short fragments on eligible planes get a flat fill.
2. [FlightFit.cs](FlightFit.cs) handles stairs alongside a wall that extends to the floor underneath. It uses the leading edges of a sequence of matching treads, checks direction, height, separation and overlap, and keeps a flush backing under the rising moulding. Exactly one flight must fit. The method covers straight axis-aligned stairs with regular treads. It does not create a wall beside an open flight.
3. [Reveals.cs](Reveals.cs) sweeps one section between both ends of the wall. A toe, brass strip, shadow gap and angled shoulder lead into a setback. A projecting lintel brings the surface back to the wall plane. The edge is flush with the original wall. A 196-unit target spacing is divided evenly between structural joints. Thin backing drops the entire run from eight units to four, one or zero. Solid checks are samples spaced at most 24 units apart in each axis inside the face. They cannot prove the entire volume is solid.
4. [Paving.cs](Paving.cs) clips bevelled blocks against each flat source triangle. Alternating 44-unit rows have 80-unit nominal stones and six units of joint jitter each way. Floor height, cell coordinates and seed 47 determine colour and relief. The industrial recipe uses 112 × 96 plates unless the material name contains stone, marble or brick. The stone recipe is an explicit art direction override. It does not infer natural rock from arbitrary images. A tread is divided across its width with a honed leading edge and traction line. Grates, lights, warning strips and several other named special surfaces are excluded. The original floor remains. Every emitted point must stay between 0.07 and 0.82 map units above it.

The study replaces the visible skin in its private mesh export. Simply adding recessed triangles behind the game's opaque wall would hide them. Collision remains on the original plane, so an apparent setback can still mislead a player. Trim curves follow the wall in elevation. This does not solve arbitrary mitres around corners, spiral stairs or gaps between separate planes.

## Verification and scale

[Measured records](evidence/sections.json) include each camera, matching control hash, repeated mesh digests, stair stations, per-camera depth counts and timings. Timings are one Linux Release observation on a shared machine. Extraction includes wall grouping and flight recognition. The wall column includes collision sampling, geometry creation and validation. Paving excludes its final mesh validation. Import, interpretation, route and sightline construction, baseline solve, upload, rendering and file writes are outside the three timings.

| Map | Profiled / sloping / inferred from treads | Wall triangles | Stone / industrial floor triangles | Extraction / wall / stone (ms) |
|---|---:|---:|---:|---:|
| Final Rage | 146 / 38 / 0 | 77,444 | 48,573 / 26,438 | 62 / 53 / 37 |
| Fuse | 320 / 34 / 6 | 112,528 | 49,347 / 24,014 | 111 / 164 / 39 |
| Runningman | 189 / 16 / 2 | 69,318 | 41,451 / 20,554 | 60 / 108 / 45 |
| Catharsis | 591 / 51 / 0 | 210,081 | 117,036 / 54,667 | 111 / 198 / 89 |

The two exports matched byte for byte on all 17 mesh streams. All four control solution fingerprints matched the seed-47 records. Rebuilding the static collision world gave the same hash before and after. The hand study changes two elevations. Switching stone to industrial preserves all wall mesh hashes. Cell-based paving remains world anchored. The even spacing of supports can shift an entire interval when a landing moves. The [first study’s local edit trials](README.md#placement-edits-and-failures) apply to bay choices only. This second study does not test persistent editor overrides.

The software depth check projects the exact stone stream at 800 × 450 against the opaque compiled backdrop for 17 cameras. It counts background transitions and forward-depth changes beyond 32 map units. The Final Rage ascent has no background transitions, 151 pixels nearer and 644 farther. The first simplification merged straight strips on inclines too. It produced three background pixels here. Keeping shared stations along inclines took this case back to zero, at a cost of 28,256 triangles on this map.

Runningman stairs have 675 pixels nearer and 7,899 farther. A shallow recess viewed nearly parallel to its plane can move the visible intersection substantially. Catharsis corner gains 297 foreground pixels. Twelve pixels become background across Catharsis stairs, Catharsis corner and Runningman door. Possible causes include snapped edges, subpixel coverage and remaining cracks. The numbers do not establish watertightness or safe sightlines. Collision hashes alone do not establish player readability. No movement, game renderer or frame-time claims are made here.

### Sightlines

[SightTest.cs](SightTest.cs) intersects each exported triangle stream with the same 817 horizontal probes from 78 clear standing sweeps. A probe extends at most 1,012 units, stopping 12 short of the collision trace. It compares first visible hits with the undecorated static backdrop. A change needs to exceed 0.1 units. Some segments repeat when two sweeps share an origin.

| Map | Samples | Shorter in control | Shorter in earlier grammar | Shorter in stone / industrial |
|---|---:|---:|---:|---:|
| Final Rage | 234 | 27 | 14 | 0 / 0 |
| Fuse | 177 | 11 | 8 | 0 / 0 |
| Runningman | 214 | 11 | 9 | 0 / 0 |
| Catharsis | 192 | 5 | 1 | 0 / 0 |

In an early export a Catharsis slab at z = −14.4 rose through a grazing line at z = −14 from (108, 4068, −14). Two copies of that segment became 264 units shorter. [Paving.cs](Paving.cs) now limits relief across any intersected floor face to the available gap minus 0.15 units. If less than 0.18 remains it keeps the original floor. Only face 3851 needed a limit. Both treatments cleared the replay.

Because these probes inform the floor recipe, passing the regression test only establishes clearance along the protected lines. Six samples became longer with the recesses. Control pieces include other fixtures absent from the new mesh. The comparison does not measure player visibility through those fixtures or prove an advantage over production. The separate camera depth check still flags changes elsewhere.

## Integration recommendation

Adopt **ownership and continuous paths first** in a separate opt-in test. Keep the existing run and mount API. Identify stair treads, risers and sloped stringers before the wall union. Carry a lower and upper contour on the supported coplanar spans in the decoration branch’s wall plan. Retain the original winding contributors, stable world keys, pins, manual swaps and clear masks. Split on unsupported intervals and consume each footprint once. Use a deterministic section grammar for structural geometry. Reserve bounded wave function collapse for a local choice among compatible motifs after a deliberate edit. The earlier [1,491 edit trials](README.md#placement-edits-and-failures) support that division of work.

The production walkway pass owns exposed deck bands. Respect its 12-unit floor margin, existing walkway anchors and shared floor coordinates. A stair nosing is a separate feature. Clip paving to the remaining polygons. The lab has a conservative option to withhold entire triangles intersecting retained band bounds. The captures use no retained bands. The first study covers masks, reservations and the edit ledger. The second study does not consume them.

Keep actual recesses experimental until the render skin can replace exactly the backed polygons, with valid edge joins and collision clearance. Otherwise use a flush field. Reject ambiguous supports and keep the original surface. Test corner returns, changing headroom, standing and moving silhouettes, and continuity after splitting a wall before any default change. Leave the production solver, border generator, weathering, foliage, batching and cache in their existing owners.

## Reproduce

From the repository root, set `packs` to a directory with the pinned archives. The first block uses no client or display. The second run repeats every control and experimental export. On this machine the executable targets .NET 8 and runs under .NET 10 with major roll-forward. Use Python 3 without optimization so the assertions remain enabled.

```bash
set -eu
lab=tools/FacadeLab
packs=data/maps
out="$PWD/_scratch/section-study"
export DOTNET_ROLL_FORWARD=Major
dotnet build "$lab" -c Release
dll="$lab/bin/Release/net8.0/FacadeLab.dll"
dotnet "$dll"
for map in finalrage fuse runningman catharsis; do
  dotnet "$dll" --compare "$packs" "$out/first/$map" "$map"
  dotnet "$dll" --inspect "$packs" "$out/first/$map" "$map"
  dotnet "$dll" --compare "$packs" "$out/repeat/$map" "$map"
done
python3 -B "$lab/sections.py" "$out/first" "$out/repeat"
```

For faster iteration, `--section` creates only new meshes and a matching reduced shot list. Use fresh output directories. The full verification requires `--compare`. Raw hashes and subpixel coverage can vary across architectures.

The following optional Linux capture uses one temporary Xvfb display and one Godot process at a time. Reserve the shared client slot and obtain screenshot approval first. Check the actual host before each launch. Stop if the slot becomes occupied. Use the project's Godot resolver and an installed Vulkan driver. This run used the software driver in `/usr/share/vulkan/icd.d/lvp_icd.json` and the repository’s Godot 4.6.3 build. The optional HTML encoder uses ImageMagick. The commands render the complete matrix. The reviewed set kept a subset of treatments for secondary cameras. The exact 51 choices are listed under `captures` in the checked record.

```bash
. tools/lib/find-godot.sh
engine=$(find_godot "$PWD")
export VK_ICD_FILENAMES=/usr/share/vulkan/icd.d/lvp_icd.json
for map in finalrage fuse runningman catharsis; do
  if pgrep -fl '[G]odot_v|[d]arkplaces|/\.godot-bin/[g]odot' || pgrep -ax godot; then exit 1; fi
  xvfb-run -a -s '-screen 0 1280x720x24' timeout 150 "$engine" \
    --audio-driver Dummy --path "$out/first/$map" --render-thread safe \
    --resolution 1280x720 --script res://capture.gd
done
python3 -B "$lab/sections.py" "$out/first" "$out/repeat" "$out/review"
```
