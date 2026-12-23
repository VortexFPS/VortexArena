# Stairs and corners

**Use the floor and ceiling as independent guides.** At a stair, the lower band follows the tread edges. At a dropped ceiling, the crown can finish while the lower band continues. At a supported turn, the two walls share one cross section. This solved the abrupt stop at the Final Rage corner and the pinched return on Runningman. It also makes a short wall useful as a connector.

The experiment stays in FacadeLab. It generates private render meshes without changing maps, collision, solver behaviour, floor borders, shaders or foliage. **I would carry the edge tests and the stair guide forward first.** The full recessed skin costs too many triangles to ship as built.

![Four matched before and after views](evidence/junctions.jpg)

## What to look for

The [record](evidence/joins.json) has 39 matched cameras, 123 Godot capture names, the exact seed, mesh hashes, collision hashes, stair fits, timings and audit results. The gallery can switch between the two comparisons without moving the camera.

* **Godot** compares the [previous stone study](SECTIONS.md) at `85d8b2be` with Tide, Basalt and Porcelain in 1280 × 720. Each pair uses the same lighting, camera and study shader. All three finishes change geometry as well as pigment. The original four stone streams match the archived files. For the additional maps the previous recipe was run afresh.
* **CPU** compares a fresh solve from the tested `f73636d4e4243068e9cc3a10b1928350b5675f1f` production code with Tide. Each pair uses the same 800 × 450 software renderer. The original four solved streams match the archived files. These are whole-scene comparisons. The skin study omits the solved kit including ceiling panels, lights, foliage and borders. A clearer path in these views cannot be credited to a single rule.

Both use seed 47, a vertical field of view of 76° and pinned archives verified against `data/maps.lock.json`. The cameras include standard survey positions, a shared corner selected from the new plan on each map and three additional views of the problem stairs. The same coordinates are used for every treatment. The corner selector favours long walls with backing and a clear view of the joint. The independent survey corners help counter that selection bias.

![Three different sections and paving systems](evidence/finishes.jpg)

| Finish | Construction | Visual judgement |
|---|---|---|
| Tide | 8-unit maximum recess, nominal 196-unit bays, staggered 80 × 44 blocks | The brass line remains legible around turns. My preferred everyday treatment. The brightest accents repeat too regularly on long runs. |
| Basalt | 7 units, 156-unit bays, stepped copper reveal, 96 × 52 ashlar | The upper step and shadow gap carry the return well. In deep shade the tread faces and open risers get hard to separate. |
| Porcelain | 5 units, 240-unit bays, fluted cobalt band, aligned 144 × 84 plates | Quieter floors and a clear outline indoors. Pale fields lose detail in the sun. |

The two new paving finishes use a recessed grip strip on the nose and a small contrasting inlay every fourth floor cell. The floor pattern uses world coordinates so a split source triangle does not restart the pattern. The finishes are deliberate overrides. This study does not classify materials from images.

### Reading the maps

| Map and view | Finding |
|---|---|
| Final Rage · Stairs, Landing, Descent, Corner | The same line bends onto the flight and levels off at the landing. The blank side of the survey corner now receives a return. The upper landing still needs a stronger landmark. |
| Runningman · Soffit, Door | The old trim bent back on itself. Both sides now pass through y = −512 at z = −300 as the ceiling changes from −96 to −256. The side contact reaches z = −256 at y = −600. The band tapers into the wedge. Repeated exterior piers are conspicuous. |
| Fuse · Door, Stairs | The band wraps the short jamb. There is a single backed side on the flight. All 64 protected tall fronts stay out of the wall pass, including face 2719. The Mitre camera looks across a slab that hides much of the foot. |
| Catharsis · Stairs, Mitre | The stepped openings remain visible. The stair recogniser did not infer a straight side wall here. The existing cutouts are preferable to forcing a rail across them. The Room camera faces an obstructing curved surface. |
| Afterslime · Stairs, Room | Side contact on the notched steps gives a steady incline. The alternating central notches remain. The long dark stair is the least readable in Basalt. The open stair across the room has no invented side wall. |
| Atelier · Stairs, Mitre | The side narrows near the landing. The profile finishes where its support ends. The previous treatment lost several samples near the return. Under strong direct light Porcelain loses the fine bevel. |
| Stormkeep · Stairs, Room | The backed right side climbs beside the open left edge. The low passage shows how quickly contrast on a small taper can draw attention away from the exit. |
| Solarium · Corner, Stairs | The short faces around the pier now carry a continuous band. The stair cheeks take the sloping profile. Room points out across a roof and supplies little evidence about interiors. |

I chose the four additional maps for notched treads, varying widths, open edges and short returns. The static studies omit dynamic models, player silhouettes, transparent layers, final game lighting and effects. A fixed view cannot establish legibility at speed.

## Construction and limits

The visual criteria come from [Riot's discussion of Ascent](https://playvalorant.com/en-us/news/dev/the-birth-of-ascent/), [Epic's modular level design guide](https://docs.unrealengine.com/udk/Three/rsrc/Three/ModularLevelDesign/ModularLevelDesign.pdf) and [SideFX's sweep documentation](https://www.sidefx.com/docs/houdini/nodes/sop/sweep.html). Keep the middle of the wall quiet for silhouettes. Establish corners, terminations and pitch changes before repeating bays. Bound the stretch at a turn. These are original profiles. They make no assumption about the implementation of a reference game.

1. [Contours](Contours.cs) reconstructs upright visible surfaces. The new mode retains source XY positions at projected stations. A quantised plane key alone cannot weld neighbouring walls. Conflicting anchors, inconsistent area or a nonplanar group leave the original surface in place. Short backed segments can carry just a return. The old mode remains available for comparison.
2. [StairGuide](StairGuide.cs) finds three or more equally spaced, ascending tread contacts on one side at a time. The wall can continue under the treads. A flush face fills the area below the climbing band. The fit must stay under the ceiling. Conflicting flights leave the imported contour alone. The guide assumes straight axis-aligned flights and regular steps. It has no spiral or arbitrary curved flight solver.
3. [JoinPlan](JoinPlan.cs) pairs one incoming and one outgoing endpoint at an identical position and level, separately for the foot and head. A step may preserve the crown. A dropped soffit may preserve the toe. Ambiguous forks, reverse turns and excessively acute angles get no invented bridge. Each exposed end returns to its wall plane.
4. [Casing](Casing.cs) uses a shared mitre point at depth `d` behind both faces, `p − d (n₁ + n₂) / (1 + n₁ · n₂)`. The shorter neighbouring section bounds the offset. At exterior silhouettes, on narrow hosts and with inadequate backing, the join stays flush and the colour line continues. Depth checks sample solid contents across the wall and behind the join. They cannot prove every intervening point is solid. The field tapers at low clearance and stops at each support.
5. Matching profiles must have identical points and colours. Each of the seven edges must occur in the emitted triangles in opposite directions on the two sides. The checks run for all three finishes. Synthetic cases include 45° and 90° joins, a gap, a fork, reversal, changes in headroom, missing backing width, a conflicting flight and a local ceiling edit. The edit preserves the neighbouring stair stations. The [earlier layout study](README.md) covers pinned bays and local wave function collapse repair. Connectivity here is deterministic and independent of the ornament solver.

## Verification

There are **8,360 paired bands per finish**, including 6,534 turns. In 2,824 pairs only one boundary level agrees. Of the 8,360, 1,669 allow depth and 6,691 stay flush. A pair counts one upper or lower band. The planner rejected 295 ambiguous endpoint groups and 48 unsupported angles. Those are deliberate endings. The edge test covers the paired strips. It cannot establish that the complete level is watertight.

The collision brush hash was unchanged across generation on every map. All eight reference solves passed their own fairness checks. On 216 successful standing-box sweeps, the audit sampled 2,508 horizontal clear segments per treatment. Origins can repeat. The first visible hit moved closer by over 0.1 units on **zero** segments for each of the new finishes. It moved farther on 6 for Tide, 6 for Basalt and 8 for Porcelain. Previous stone shortened 3 on Atelier. The reference kit shortened 89 across all maps. The reference includes fixtures absent in the experiment and uses a different fairness test. These counts alone do not diagnose gameplay defects.

Across all 39 views, the software depth test found 79 samples that changed from source geometry to background in previous stone. A direct two-sided triangle ray still missed at 17 of them. Tide and Basalt lost zero raster samples. Porcelain lost five, four on Runningman and one on Final Rage. All five rays hit geometry. The ray test detects an open path to the background. It can miss a crack with a surface farther behind it. Depth changes over 32 units and new foreground samples are retained per camera in the record. This is evidence about the tested views, with no guarantee for arbitrary viewpoints, jumps or moving geometry.

![Eight fixed-camera comparisons against the tested solver](evidence/controls.jpg)

| Map | Paired bands / depth allowed | Previous → Tide wall triangles | Tide paving | Plan / wall / floor ms |
|---|---:|---:|---:|---:|
| Final Rage | 438 / 134 | 77,444 → 133,640 | 48,573 | 76 / 88 / 35 |
| Fuse | 1,111 / 202 | 112,528 → 424,230 | 49,347 | 180 / 234 / 39 |
| Runningman | 1,020 / 180 | 69,318 → 279,975 | 41,451 | 73 / 139 / 30 |
| Catharsis | 1,650 / 360 | 210,081 → 546,760 | 117,036 | 146 / 227 / 83 |
| Afterslime | 1,612 / 293 | 174,770 → 720,421 | 147,176 | 300 / 384 / 42 |
| Atelier | 883 / 141 | 111,876 → 340,027 | 80,817 | 172 / 192 / 75 |
| Stormkeep | 669 / 140 | 69,815 → 211,230 | 57,875 | 95 / 127 / 47 |
| Solarium | 977 / 219 | 97,822 → 316,190 | 68,889 | 114 / 191 / 77 |

One Linux Release observation on a shared host. Plan includes flight recognition, contour extraction, backing and pairing. Wall includes mesh generation and validation. Floor includes generation. Timings exclude import, shared riser detection, static world construction, camera selection, file I/O, rendering and the later directed-edge instrumentation. All 32 lab streams reproduced byte for byte with the additional assertions. The wider coverage and full cross section at every subdivision cost 3.22× as many wall triangles for Tide in aggregate. Basalt emitted 3,301,583 wall triangles and Porcelain 2,799,413 across the eight exports. These are offline construction costs. There is no frame-time measurement.

## Integration boundary

Keep the production run and mount API. Let the wall plan own the union of supported spans, source winding lists, stable keys, existing masks, override reservations and fixture arbitration. Derive the independent foot and crown links after those exclusions. Give a supported stair side one owner from landing to landing. Keep tread noses distinct from exposed deck edges and subtract the reserved walkway footprint before fitting paving. This study does not run the other branch's wall planner or install any of these changes.

The recessed skin needs a separate visibility and cost decision. A recessed face behind the existing opaque surface would be hidden. Removing the surface in the game could create misleading collision depth. A useful next trial would dissolve collinear sections, reuse vertices and compare flush bands with a reduced-depth skin at the same cameras, keeping the original collision plane.

## Reproduce from the repository root

Use a fresh output directory and local pinned map archives. The first part requires .NET and Python 3. The commands assume Bash. Set `packs` to the archive directory if it is outside this worktree. Use a writable scratch directory for `TMPDIR`.

```bash
set -e
lab=tools/FacadeLab
packs="$PWD/data/maps"
out=$(mktemp -d "$TMPDIR/facade-joins.XXXXXX")
maps=(finalrage fuse runningman catharsis afterslime atelier stormkeep solarium)
export DOTNET_ROLL_FORWARD=Major
dotnet build "$lab" -c Release
dll="$lab/bin/Release/net8.0/FacadeLab.dll"
dotnet "$dll"
for map in "${maps[@]}"; do
  dotnet "$dll" --joins "$packs" "$out/first/$map" "$map"
  dotnet "$dll" --audit "$packs" "$out/first/$map" "$map"
  dotnet "$dll" --joins "$packs" "$out/repeat/$map" "$map"
done
python3 -B "$lab/check_joins.py" "$out/first" "$out/repeat" --record "$out/results.json"
```

`--preview` is a quick Tide-only check after export. The full test uses `--audit` and two distinct exports. Raw stream hashes can differ across architectures. Use a clean directory for each run to avoid mixing capture sets.

For the optional Godot stage reserve the single shared client slot and obtain capture approval first. Check the host before each launch. This run used Godot 4.6.3 Forward+, Xvfb and Vulkan llvmpipe. The following renders the complete set. The reviewed subset is listed under `captures` in the record. The gallery needs ImageMagick and the CPU previews from the audit. One earlier two-map capture command returned 143 after writing the final Afterslime frame. All requested images from that batch decoded, and the host process check was clear. The later batches used the longer timeout below.

```bash
. tools/lib/find-godot.sh
engine=$(find_godot "$PWD")
export VK_ICD_FILENAMES=/usr/share/vulkan/icd.d/lvp_icd.json
for map in "${maps[@]}"; do
  if pgrep -fl '[V]ortexArena.x86|[G]odot_v|[d]arkplaces|/\.godot-bin/[g]odot' || pgrep -ax godot; then exit 1; fi
  xvfb-run -a -s '-screen 0 1280x720x24' timeout 300 "$engine" \
    --audio-driver Dummy --path "$out/first/$map" --render-thread safe \
    --resolution 1280x720 --script res://capture.gd
done
python3 -B "$lab/joins.py" "$out/first" "$out/joins.html"
```
