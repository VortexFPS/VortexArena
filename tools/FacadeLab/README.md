# The tide observatory

**[Motion checks and playable tour](MOTION.md)** covers the lighter trim mesh, 13 short camera paths and the optional Debug build. Try Tide, Basalt, Porcelain and the stock map in one client. Ordinary game builds do not include the tour.

**[Stairs and corners](JOINS.md) extends the isolated skin experiment to eight maps.** It checks both sides of each connected trim edge, follows a flight through changes of ceiling height and compares three finishes with the previous stone study and the tested solver.

**See [Following the climb](SECTIONS.md) for the second experiment.** It replaces isolated modules with recessed elevations, carries trim up stairs and compares individual paving stones with industrial plates in a standalone Godot viewer. The original layout experiment below remains reproducible without Godot.

**Keep the existing layout solver in charge. Use a deterministic shape grammar for the first layout, then use local wave function collapse (WFC) to repair edits.** In this experiment, local repair satisfied all 1,491 single-bay requests. Solving from scratch with WFC also satisfied all of them, but changed 1,849 neighbouring bays instead of 1,166. The larger obstacle to integration was deciding where a wall actually exists.

This is an isolated, Godot-free experiment based on `f73636d4e4243068e9cc3a10b1928350b5675f1f`. No production project references it. It reads four pinned archives and emits reports, a source ledger and images. It never writes a map, changes a collider or installs a theme. The design goal taken from the Tiny Glade reference is that a small edit should produce a considered architectural join. The kit is original. No claim about that game's algorithms is needed.

![Matched views of the baseline and two reconstructions](evidence/comparisons.jpg)

## What the images compare

All arms use seed **47**, Tideglass / Lagoon and the tested `DecorReviewSettings.Configure` settings. The baseline is a real `DecorSolver.Solve` on each editable import. The experiment holds 6,372 other pieces fixed, including the production floor, corner, stair and doorway trim. It removes only unpinned, unswapped vertical face and arcade panels from the in-memory comparison. Both alternatives rebuild that layer from the same supported rectangles. The kit, coverage and placement policy differ from the baseline. Only grammar versus WFC isolates the choice algorithm.

These are CPU triangle renders of the compiled static backdrop and solved geometry. They use illustrative colours, two-sided faces, contact shading and haze. There are no production materials, skin meshes, shader effects, gameplay entities, moving models or glass backdrop. **These are not in-game captures.** They test shape, repetition and projected coverage. They cannot establish frame rate, final colour balance or playability.

The gallery contains 121 images from 20 matched cameras at 800 × 450. The 15 survey views come from `DecorReviewViews` at 76° vertical field of view. Four floating detail views and one failure reproduction use 48°. The [four JSON records](evidence/) include exact cameras, seed, mesh and collision hashes, counts and timings. Changing the camera never changes the generated solution.

| Map | Wall spans / bays | Multi-face spans | Baseline wall triangles | Grammar | WFC | Distinct sequences, grammar / WFC |
|---|---:|---:|---:|---:|---:|---:|
| [Fuse](evidence/fuse.json) | 281 / 456 | 21 | 164,072 | 74,374 | 75,206 | 20 / 29 |
| [Final Rage](evidence/finalrage.json) | 144 / 300 | 30 | 90,688 | 44,854 | 45,848 | 22 / 35 |
| [Catharsis](evidence/catharsis.json) | 293 / 735 | 2 | 223,040 | 105,582 | 106,252 | 24 / 67 |
| [Runningman](evidence/runningman.json) | 109 / 213 | 7 | 81,624 | 32,456 | 33,178 | 16 / 27 |

The grammar generated 54% fewer triangles **in the replaced layer**. It used simpler meshes and covered different areas. The other 768,672 piece triangles were shared. Neither number predicts rendering cost.

## What worked visually

![Density change, a local clear mask and the missing-wall reproduction](evidence/constraints.jpg)

* **Fuse, room.** Dense blue and gold arches made nearly every rectangle compete with the real opening. The second pass skipped small isolated patches, softened the intermediate bays to limestone and patina, and limited rich glaze to accents. The dense wall layer touched 96,628 pixels here. The revised grammar touched 44,670. Vertical stacks still look repetitive.
* **Final Rage, room.** Continuous courses carry the eye between platforms. WFC moves the dominant double arch to the right. The grammar leaves a calmer, more regular row there. Both make the wall busier than the baseline.
* **Catharsis, detail.** The grammar frames a centred compass between matching side bays. WFC admits an asymmetric composition. A clear mask splits the long frame, with a pier and a finished sill on either side. The survey room view is mostly blocked by curved geometry and shows no changed wall pixels. Use the stairs for context.
* **Runningman, exterior.** Brush 272 face 0 backed a complete floating panel in the collision-only experiment. Adding the visible-face test reduced its contribution from 143,972 pixels to zero. The thin strip remaining in both the baseline and experiment belongs to the shared layer. The simplified backdrop may omit its host. This view alone cannot establish an editor defect.

## From solid volumes to architecture

[Shell.cs](Shell.cs) starts with the imported convex solids, the interpreter's surface runs and its playable-air volumes. It rebuilds windings by brush and face ID because the interpreter sorts face references independently of polygon order. Static vertical walls, including diagonals, become local right/up planes. Each 16-unit square must fit one convex winding at both heights. Only contiguous covered squares of the same room and material can share a rectangle. The 60 multi-face spans retain contributing brush/face pairs in the TSV ledger. The key encodes a snapped oriented plane and world-aligned rectangle, independent of seed, room index and enumeration order.

A square needs nearby playable air, a solid trace to its centre, and nine samples on corresponding world-model triangles from [VisibleWalls.cs](VisibleWalls.cs). That last test rejected 11,404 cells before the trace stage. A missing match can also mean imprecise alignment. This deliberately sacrifices coverage. Sampling can miss tiny gaps. Curved, sloped, moving and glass surfaces receive no new architecture.

Opening boxes, entity clearance, retained solid pieces, pinned or swapped pieces and successful standing sweeps reserve space before packing. A separate check uses the production entity bounding-box convention on diagonal walls. Candidate envelopes must avoid sampled sightlines. A span is at most 528 × 208 units and fits one to six bays. Single bays below 80 wide or 96 tall stay bare. The largest span centre within 320 units wins accent priority, with geometry keys breaking ties. This is spatial, so even a nearby parallel wall may suppress an accent.

[Observatory.cs](Observatory.cs) splits the envelope into plinth, blind arches, shared piers and a continuous stepped crown. The maximum relief is six map units. Outer piers close a run. No recess cuts the host. This is a wall reconstruction study, not a new floor plan or collision mesh. It leaves gaps at uncertain joins and does not attempt cross-corner mitres.

## Placement, edits and failures

[Rhythm.cs](Rhythm.cs) implements two small approaches. The shape grammar uses the split-and-repeat idea illustrated by [CityEngine's split operation](https://doc.arcgis.com/en/cityengine/latest/cga/cga-split.htm). Width selects a production family. A stable seeded hash selects an authored phrase, then each symbol expands to geometry. R means reeds, F a fan, D a dial and AB one double arch. No equal neighbours, open half arches or adjacent major accents are legal.

The alternative follows the [simple tiled WFC model](https://github.com/mxgmn/WaveFunctionCollapse#tilemap-generation). Each bay holds a set of legal tiles. Propagate sockets in both directions, choose a minimum weighted Shannon entropy site and collapse it using seeded weights. This is a chain, with no loops or learned examples. Hard conflicts are reported by a null result. A six-decision budget bounds each span. On exhaustion the grammar must also satisfy the pins or the span stays empty. The tests force malformed pins, a contradiction and a zero budget. Normal runs did not need retries.

Each of 497 multi-bay spans received three independent middle-bay requests, one each for R, F and D. This includes requests matching the current value. Grammar and WFC start from their own unedited layouts. Repair starts from the grammar and keeps all other bays locked, releasing one ring of neighbours at a time until a legal completion exists.

| Method | Pins satisfied | Changed unpinned positions among successful trials |
|---|---:|---:|
| Authored phrases alone | 1,396 / 1,491 | 1,370 / 2,259 (60.6%) |
| WFC from scratch | 1,491 / 1,491 | 1,849 / 2,631 (70.3%) |
| Grammar with local WFC repair | 1,491 / 1,491 | 1,166 / 2,631 (44.3%) |

The grammar misses reflect this vocabulary. A larger rule set could close the gap. WFC gave more distinct sequences on every map, but the probability of two random spans having the same sequence actually rose slightly on Fuse (14.2% to 14.6%). Single bays account for 330 of 827 spans.

A separate edit reserved an 18-unit half-extent box at the centre of the largest span on each map, then reran extraction. **819 of 827 keys survived with identical motifs.** Four lost keys lay outside the mask because greedy packing changed the partition. Three retained spans changed accent priority. This models a hard clear reservation, not full brush editing, painted falloff, arbitrary editor overrides or persistence across reimport.

## Verification and cost

Static world hashes matched before and after rebuilding collision from the document. Both wall sets passed mesh validation, envelope checks and production fairness without remediation. [Checks.cs](Checks.cs) protected 78 successful sweeps of the game's 32 × 32 × 69 standing box and 817 horizontal ray samples from those positions. Rays can repeat when two sweeps share an origin. They stop 12 units short of a hit. All six inferred straight opening sweeps cleared. Catharsis had no inferred doorway or passage to test. The samples cannot rule out obstruction elsewhere, including jumping, lifts and moving doors.

Across the 15 survey views, pixels whose forward depth moved more than 32 units toward the camera numbered 3,087 for baseline walls, 2,456 for grammar and 2,453 for WFC, relative to the shared scene. The count increased on some views, including Final Rage room (183 to 395). Grazing angles can magnify shallow relief. No claim of improved player visibility follows.

Release build on a shared Linux x64 virtual machine, SDK 10.0.404, .NET 10.0.15 with major roll-forward. Milliseconds from the first guarded run follow. Layout and emission show medians of five warm samples. Each layout sample averages 32 passes. Emission builds one full set of wall meshes. The full baseline solve and additional shell work are single observations with different scope.

| Map | Full baseline solve | Extra shell and probes | Grammar / WFC choice | Grammar / WFC emission |
|---|---:|---:|---:|---:|
| Fuse | 3,851 | 1,565 | 0.057 / 0.189 | 15.7 / 15.2 |
| Final Rage | 3,491 | 500 | 0.024 / 0.201 | 24.8 / 29.1 |
| Catharsis | 35,172 | 716 | 0.079 / 0.136 | 28.7 / 47.6 |
| Runningman | 4,261 | 655 | 0.025 / 0.351 | 12.2 / 16.9 |

The lab **already paid for the baseline solve** to get reservations and shared pieces. Timers exclude import, interpretation, static world construction, baseline field setup, inventory, validation, edit trials and rendering. Contention was substantial. Catharsis baseline took 12.7 s on repeat. Treat these as order-of-magnitude measurements. Mesh emission allocated roughly 10–35 MB per map on the calling thread. The main opportunity is reusing existing supports and limiting rebuilds to changed areas. No game client ran.

## Integration recommendation

Keep this project outside the game. In a separate opt-in trial, consume supported coplanar spans **after** the decoration branch resolves mounts and fixture reservations, **before** `DecorSolver.ApplyPanels` emits modules. Let the production solver own union, floor borders, trim, lighting, shaders and foliage. Do not port the lab's second grid or software renderer.

Carry contributor face IDs, a stable footprint key and the original slot anchors. Keep existing overrides and clear masks authoritative. Require visible backing when compiled visibility data is available and validate against the actual editable skin after edits. Use grammar for a new span and bounded repair for a changed pin. Reject an entire failed composition, preserve explicit omissions, and keep the existing supported layout where valid. Run the normal fairness, batching and cache paths. Require a versioned recipe, reproducible snapshots, no orphaned overrides and a check of affected movement routes before considering a default change.

## Reproduce

From the repository root at this prototype commit, use the pinned packs in `data/maps` or point `packs` at another local installation. Only these four exact archive names and BSP entries are read. Each archive is SHA-256 checked against `data/maps.lock.json`. Use fresh output folders. The two runs write about 250 MiB of raw images in total.

```bash
set -eu
packs=data/maps
lab=tools/FacadeLab
out=_scratch/facade-study
dotnet build "$lab" -c Release
export DOTNET_ROLL_FORWARD=Major
dll="$lab/bin/Release/net8.0/FacadeLab.dll"
dotnet "$dll"                         # synthetic checks only
for pass in first second; do
  for map in fuse finalrage catharsis runningman; do
    dotnet "$dll" "$packs" "$out/$pass" "$map"
  done
done
python3 -B "$lab/verify.py" "$out/first" "$lab/evidence"
python3 -B "$lab/verify.py" "$out/second" "$out/first"
python3 -B "$lab/gallery.py" "$out/first" "$out/observatory.html"
```

The gallery encoder needs ImageMagick. The verifier uses only Python's standard library. The first verification checks non-timing report fields and TSV source ledgers against the committed records. The second also compares raw images. Both runs here matched, including **121 byte-identical renders**. Exact float hashes on another runtime or architecture may differ. The HTML works offline. Use the two selectors to compare arms and the split slider to inspect boundaries.
