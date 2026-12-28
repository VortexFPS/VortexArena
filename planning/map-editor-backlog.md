# Map editor backlog

Everything between the editor as it stands (E0–E8 built, reviewed 2026-07-29) and an editor a mapper can make
a Vortex Arena map with. IDs are stable — cite them in commits and branches.

Design doc: `planning/procedural-map-decoration.html` (§11 the editor, §11.2 the file format, §13.1 the
completeness audit).

Overhaul plan (2026-12-11): `planning/map-editor-overhaul/index.html` — the visual HUD, the Radiant and Blocks
workspaces, the Editor settings menu and theme-driven procedural decoration, with mockups, phases and an
estimate. It added the H, S, R and K series below, T8–T16, P7, F1b and D9–D21.

> **Format note, 2026-07-29.** A `.vmap` is now ONE text file, not a directory-or-zip of JSON sections. The
> container was duplicating the `.pk3dir`/`.pk3` pair, and the JSON was 22 MB for stormkeep and 476 MB for
> catharsis — the latter past GitHub's single-file limit, so "deterministic bytes so `.vmap`s merge in git" was
> unreachable. Same data compactly: 2.66 MB and ~56 MB. §11.2 has the measurements and the grammar.

| Prefix | Area |
|---|---|
| **P** | Pipeline — getting a map out of the editor |
| **F** | Format & core editing operations |
| **T** | Tools & interaction |
| **B** | Bugs |
| **C** | Co-editing |
| **V** | Verification |
| **H** | HUD shell — the visual interface shared by every workspace |
| **S** | Editor settings menu |
| **R** | Radiant workspace — camera plus flat views |
| **K** | Blocks workspace — building with blocks |
| **D** | Procedural decoration (D1–D8 are defined in the design doc §13; D9+ here) |

Status: **open** · **partial** (some of it landed) · **done**.

---

## P · Pipeline

The gap that makes the rest secondary. The importers run one way — `.bsp` and `.map` go in via `BspToVmap`
and `MapSourceReader`, and nothing comes out — so nothing authored in the editor can leave the editor
gametype on the machine holding the package.

The question this section had to answer first was whether `.vmap` should stay uncompiled. It should:
measurement says the cost of not compiling is load time only, and the fix for load time is a cache, not a
format. See P6.

**Order: P6 → P5 → P3/P4 → P1/P2.** The measurement (`VmapVsBspLoadBench`, commit `30f3a73`) says a compiled
format buys nothing at frame time in this engine — Godot owns culling and draw submission, and the document
path already produces *fewer* draw batches than the BSP path (43 vs 50 on stormkeep, 93 vs 103 on fuse, 70 vs
105 on catharsis), because a BSP splits batches by lightmap page while the document batches purely by
material. What a compile actually buys is **not recomputing deterministic derivations of the document**. That
is a cache, not a format.

| ID | Item | Status |
|---|---|---|
| **P6** | **Build cache, keyed on a document hash.** `.vmap` stays the single truth; a sidecar holds whatever was derived from it. A hash mismatch makes staleness impossible rather than merely unlikely, and deleting the cache costs speed, never correctness. **Do this first** — it is the delivery mechanism P3 and P4 need, not merely a speedup. Two tiers, and the distinction is the whole design (see below). | **done** (`feat/map-editor-overhaul`) |
| **P5** | **Boot a `.vmap` outside the editor gametype.** Collision already builds from a document (`VmapCollisionBuilder`); the map-load path only looks for a `.bsp`. Closes the loop with no compile step, and needs only P6's cheap tier to be worth playing. | **done** (`feat/map-editor-overhaul`) |
| **P3** | **Lightmap output from the existing bake.** `EditorLightBake` is already q3map2's light model (`EMIT_*`, `photons/d²`, area cosine, 8-bounce) running against the document. What it lacks is atlas output rather than per-vertex — a packing problem, not a physics one. Ships in P6's baked tier. | **done** (`feat/map-editor-overhaul`) |
| **P4** | **Visibility for `.vmap`.** **Settled** (see below): bake Godot occluders for rendering, no PVS; a coarse cell bitset for gameplay *only if* a bigger match profiles it as needed; no portal-flood vis compiler. Ships in P6's baked tier (`VmapOccluderBaker`, `editor_bake_occluders`, `./vx bake`, `./vx decorate --bake-cache`, runtime `VmapBakedOccluder` + `r_vmap_occlusion_cull`). | **done** (`feat/editor-ui-parity-and-p4`) |
| **P1** | **`.map` writer.** Brushes are already plane sets and patches already control grids, so both are near-direct writes into a format q3map2 and NetRadiant already read. This is the **interop** route — not the engine's route — so it ranks after the engine can stand on its own. | open |
| **P2** | **Layer flattening on export.** `.map` has one shader per face, so a P1 export flattens a layer stack to its base and says what it dropped. Lossy on purpose; silence is the thing to avoid. | open |
| **P7** | **Incremental world rebuild.** A `GeometryVersion` bump rebuilds the whole world (~880 ms on stormkeep). Rebuild only the cells an op touched, so shape builders, typed sizes and per-room decoration feel immediate. Blocks (K2) sidestep it with their own chunks; everything else needs this. | **done** (`feat/map-editor-overhaul`) |

### P6 — the two tiers

The tiers differ by what a cache MISS costs, and that is what decides how each behaves:

| | **Derived** (cheap) | **Baked** (expensive) |
|---|---|---|
| What | Triangulated surfaces, collision brushes | PVS, lightmaps |
| Cost to compute | 0.1–0.7 s on a normal map (measured) | seconds to minutes |
| On a miss | Rebuild silently. Always correct. | **Cannot** rebuild at load — run degraded and say so |
| Scope | Local, disposable | Ships with the map, versioned |

The baked tier is the interesting half: it is not an optimization but the only practical way to deliver
something you cannot afford to compute at load. Which makes it exactly what a `.bsp` is — the difference being
that here it is a sidecar next to a source you can still edit, rather than the only artifact that survives.

**Degrading well is already the behaviour, not a new thing to build.** `CheckPvs` returns *true* on an unvised
map, so every gameplay caller (`SpawnSystem`, `MonsterAI`, `TurretAI`, `SpawnNearTeammateMutator`) treats it
as a conservative pre-filter before an exact trace — without PVS you do more traces and get the same answers.
And the editor already renders *fuse* with no PVS at all. So a baked-tier miss means slower and unlit, never
wrong, which is what makes shipping the cache separately from the source safe.

### P4 — settled 2026-07-29: bake occluders, bake a coarse bitset, write no vis compiler

A BSP supplied rendering and gameplay visibility from one structure, which is why they read as one problem.
They are two, and measuring them separately (`VisibilityValueBench`) decided both.

**Rendering — no PVS, bake Godot occluders.** The world is one `MeshInstance3D` per (1024-unit cell,
material), and that is a small number:

| map | instances | cells | materials | tris | tris/instance |
|---|---|---|---|---|---|
| stormkeep | 366 | 32 | 43 | 104,223 | 284 |
| fuse | 735 | 20 | 93 | 216,667 | 294 |
| catharsis | 1,030 | 63 | 70 | 111,916 | 108 |

Godot frustum-culls those every frame already, and occlusion culling is enabled
(`occlusion_culling/use_occlusion_culling=true`, gated per viewport by `r_occlusion_cull`). PVS would be a
third filter over a list of ~1000 items. Bake `OccluderInstance3D` geometry into P6's baked tier and stop.

**Gameplay — a coarse cell bitset, not a portal flood.** PVS rejects a real share of the queries gameplay
asks, sampled over the map's own spawn/item/weapon positions:

| map | points | pairs | rejected | rate |
|---|---|---|---|---|
| stormkeep | 112 | 6,216 | 3,625 | **58.3%** |
| fuse | 46 | 1,035 | 591 | **57.1%** |
| catharsis | 146 | 10,585 | 8,258 | **78.0%** |
| afterslime | 64 | 2,016 | 1,020 | **50.6%** |
| solarium | 72 | 2,556 | 698 | **27.3%** |

So it earns its keep as a filter — over half of `CheckPvs` queries never become traces. But **rejections at
that rate are gross separation** (different rooms, opposite ends of a map), which is exactly what a coarse
cell grid captures. Portal-flood precision buys only the marginal cases: the sliver-of-a-doorway pairs.

**And it is not urgent.** Running the same 8-bot stormkeep tick with the PVS wired and unwired put the
difference inside run-to-run variance — the sign of the delta flipped across three repeats (−2.6%, +4.8%,
−22.1% median). On a 0.6 ms tick against a 13.9 ms budget, the traces PVS saves are too cheap to measure at
this scale. It would matter more with more entities (16-player CTF, monsters, turrets), which is the case to
re-measure before spending anything on it.

**Decision.** Ship P5 with no visibility at all — already correct, since `CheckPvs` returns true unvised and
the editor renders *fuse* that way today. Then bake occluders for rendering. Only build the coarse gameplay
bitset if a bigger match shows it on a profile. No portal-flood vis compiler, at any point.

> **Ordering note.** P1 before F1 would be a mistake: once an exporter exists it quietly becomes the spec and
> argues against every feature that does not survive the round trip. Extend the format first, export second.

---

## F · Format & core editing operations

| ID | Item | Status |
|---|---|---|
| **F1** | **Face layer stacks.** A face is a stack of layers, each with its own material, projection and blend, instead of one material. Persisted, replicated, rendered as a `next_pass` chain, undo-safe. Single-layer faces write the bytes they always did. | **done** (`82c8b27`) |
| **F2** | **Blend maps — paintable layer weights.** A weight TEXTURE with its own planar projection, sampled per-texel, not a per-vertex weight. Format, atlas packer, ops, undo, wire, persistence, UV2 atlas rasterizer, and `EditorBlendShader` (flat/lit/baked + live `RefreshBlendAtlas`) all landed. | **done** (`111f5bc`, `feat/map-editor-overhaul`) |
| **F1b** | **Layer stacks actually render.** Piece 1 of "F2 — what landed" below, split out and named because procedural decoration cannot start without it: `VmapMapBuilder` now buckets by full layer-stack signature and renders multi-pass stacks. | **done** (`feat/map-editor-overhaul`, PR #53) |
| **F3** | **The paint tool.** What makes F2 usable: a brush that paints into the blend map, sized and softened, one stroke = one op. | **done** (`111f5bc`) |
| **F4** | **Brush entities can be created.** Nothing turns a selection into a `func_door` — they import and their keys edit, but the editor authors only static geometry and point entities, and every dynamic element in a Xonotic map is a brush entity. An op assigning selected brush/patch ids to a new entity; the ownership plumbing exists everywhere else already. | **done** (`f722a13`) |
| **F5** | **CSG: subtract.** Radiant's carving workflow. No workaround today. | **done** (`c8d3d77`) |
| **F6** | **CSG: merge and hollow/room.** Lower value than F5; hollow is a convenience over six clipped brushes. | **done** (`c8d3d77`) |
| **F7** | **Texture lock.** `TranslateBrushesOp` moved planes and left the projection alone, so a moved brush slid its texture. Three follow-on gaps closed in `8a61e6b`: `MoveEntitiesOp` did not carry the flag, paste locked the base layer only, and `SetObjectsOp` restored planes only — the last of which was a live co-editing divergence on every undo. | **done** (`f50c2a9`, `8a61e6b`) |
| **F8** | **Grouping and layers.** Named sets of objects, hidden/shown and selected together. | **done** (`8a61e6b`) |
| **F10** | **`.map` export must flatten a layer stack** — tracked as P2. | see P2 |
| **F9** | **Region / hide / isolate.** Narrow what you are working on — and what gets rebuilt — on a 2666-brush map. The one of F8/F9 that matters more. | **done** (`8a61e6b`) |

### F2 — what landed, and the one piece that has not

The first design put the weight on the mesh VERTEX, with `VmapFaceLayer.WeightChannel` indexing R/G/B/A of a
custom vertex channel. That is how terrain systems do it, and it is wrong here for a reason that only shows up
when you try to use it: **a brush face is a convex polygon with as few as three vertices.** A flat wall would
offer four control points to "paint" with. Terrain meshes get away with it because they are already a dense
grid; brushes are not, and subdividing them to gain paint resolution would mean inventing a second, denser
geometry representation purely so the painting had somewhere to live.

So the weights live in a **blend map**: an RGBA texture (up to four layer weights) with its own planar
projection over the face — the same trick `VmapTexProjection` already uses for diffuse, so brushes need no UV
unwrap. Painted at texel resolution, resolution set by an author-controlled units-per-texel that is FROZEN
into each map at creation, so changing the cvar later cannot rescale paint that already exists.

**Built and under test:**

- `VmapBlendMap` on the document, `VmapFace.BlendMapId` per face, carried by every `Clone` and every restore.
- `VmapBlendAtlas` — a deterministic shelf packer with a 2-texel gutter, so many painted faces sharing a
  material stack batch into ONE draw surface. Per-face textures would have made a 200-face terrain wall 200
  draw calls, which is the difference between a feature and an unusable one.
- `VmapBlendPaint` — the rasterizer, with a smoothstep POLYNOMIAL falloff and no `Pow`/`Exp`, because a peer
  replays a stroke rather than receiving its pixels and the two machines have to land on the same bytes.
- `CreateBlendMapOp` / `PaintBlendOp` / `SetBlendRegionOp`, wire verbs `blendnew` / `paint` / `blendset`, and
  dirty-RECTANGLE undo snapshots. Whole-map snapshots would have been 128 MB for one painted wall.
- The package: `blend.json` plus deflated `blend/<id>.bin`, both omitted entirely when nothing is painted, and
  `formatVersion` stamped 2 only for a document that has some — so an unpainted map still loads in a build
  without any of this, including a co-editing peer's.
- The tool: `EditorTool.Paint`, paint/erase/smooth, one drag = one op, `editor_paint` for the knobs.

**Not built: the shader that samples it.** A stroke lands in the document, replicates, undoes and saves, but
the editor world does not yet DRAW the weighted blend, so a mapper paints without seeing it. Three pieces, in
order:

1. `VmapMapBuilder` buckets triangles by `surface.Material` alone and resolves each cell with the BASE
   material, so F1's layer stacks do not render anywhere except portal surfaces. **This is a live F1 bug and
   it has to be fixed first** — a blend shader built on top of it would be a shader nothing ever reaches.
2. `VmapSurface` carries the atlas page and per-vertex atlas UVs; `CellSurface` writes them as UV2, outside
   the baked-colour branch, and the bake path's triangle clipper interpolates them alongside the diffuse UVs.
3. `EditorBlendShader`, in the flat and baked variants, with the channel selected by a `vec4` mask
   (`dot(w, mask)`) rather than a dynamic index, which Godot's shading language does not have.

Painting must NEVER bump `GeometryVersion`: a stroke changes texels only, and that version drives an ~880 ms
world rebuild. `EditorController.BlendVersion` exists for the atlas re-upload and is deliberately separate.

Consequences worth keeping written down:

- **It is SOURCE data, not derived.** The mapper painted it, so it belongs in the `.vmap` package, not the P6
  build cache. That is why the package gained binary payload.
- **Undo travels rectangles, replication travels strokes.** A journal entry holding a full texture per stroke
  would be enormous, and an op carrying a whole blend map would not fit the wire.
- **`WeightChannel` survives the redesign** — it still selects which of the four channels a layer reads. Only
  where the weight comes FROM changed.
- **Patches get no blend map.** They have one material and no layer stack; the tool says so rather than
  silently doing nothing when you aim at one.

---

## T · Tools & interaction

| ID | Item | Status |
|---|---|---|
| **T1** | **Depth-checked entity boxes.** Entity bboxes draw through walls, so a big map shows every entity at once. Wants an occlusion test per box and a cvar to switch it off (seeing through walls is sometimes the point). | **done** (`4382762`) |
| **T2** | **Lights get their own tool.** Out of the entity palette, into `EditorTool.Light` with its own dialog — intensity, radius, colour, spot cone, the q3map2 keys the bake actually reads. Lights are the thing you tune most and the least like other entities. | **done** (`8f5d9e0`) |
| **T3** | **Split visual grid from alignment grid.** One grid size currently drives both what you see and what you snap to. Two sizes, two controls; the drawn grid is a reference, the snap grid is a constraint, and they are not the same decision. | **done** (`c1414f3`) |
| **T4** | **Scroll wheel drives camera speed.** Free-fly speed is what you adjust constantly; grid size is not. Move grid size behind a held **G** — tap G to toggle the grid, hold G and scroll to change the alignment grid (T3's, not the visual one). | **done** (`c1414f3`) |
| **T5** | **Snap to adjacent brush / plane.** Toggleable, with a snap distance you can raise and lower. Snap candidates: nearby face planes, edges and vertices of neighbouring brushes, so things line up without hand-typing coordinates. The measure tool's picking already finds nearby geometry and is the obvious starting point. | **done** (`6e94bf1`) |
| **T6** | **Texture browser thumbnails.** It is a name list grouped by path segment. Nobody picks a wall texture from strings. | **done** (`144fca2`) |
| **T7** | **Entity scaling.** `ScaleSelectionOp` took brush and patch ids only. A brush entity now scales the geometry it owns; a point entity's ORIGIN scales about the pivot, spreading a rack of spawns apart with the walls. See B4. | **done** (`348c16d`) |
| **T8** | **Find and replace.** Swap one texture for another across the map, a room or the selection; find entities by class or key; preview the count first. One op. (Named in the VibeRadiant review, never built.) | **done** (`feat/map-editor-overhaul`) |
| **T9** | **Selection undo.** Undo and redo step through selection changes too, so a mis-click that loses a careful selection is recoverable. (Named in the VibeRadiant review, never built.) | **done** (`feat/map-editor-overhaul`) |
| **T10** | **Check the map.** A live problems list, each row clickable to fly there: no spawns, leaks, steps over 31 units, doorways narrower than a player, floating or buried items, lights inside solids, jump pads that miss, textured faces nobody can see. Drives a "No problems" chip in the top bar. (Named in the VibeRadiant review, never built.) | **done** (`feat/map-editor-overhaul`) |
| **T11** | **Shape builder framework.** Drag out a ghost, edit it on a card of numbers or by arrows in the world, live fit check, one op on placing. | **done** (`feat/map-editor-overhaul`) |
| **T12** | **The shapes.** Box, ramp, cylinder/prism, cone, sphere, arch, straight stairs, spiral stairs, hollow room, cut a doorway or window. | **done** (`feat/map-editor-overhaul`) |
| **T13** | **Repeat and arrange.** Repeat in a row or grid with count and spacing; mirror; turn 90°; drop to floor; align and distribute. | **done** (`feat/map-editor-overhaul`) |
| **T14** | **Select touching / inside / by material / by class, and a filter panel** to hide whole kinds of thing. | **done** (`feat/map-editor-overhaul`) |
| **T15** | **Entity links and jump-pad arcs.** Lines between linked entities; the exact arc, landing spot and flight time of every jump pad from the movement code; drag the landing spot to re-aim. | **done** (`feat/map-editor-overhaul`) |
| **T16** | **Texture copy/paste across faces, align to edge, and "hide unseen faces"** (mark faces buried against other brushes so they cost nothing). | **done** (`feat/map-editor-overhaul`) |

---

## B · Bugs

| ID | Item | Status |
|---|---|---|
| **B1** | **Entities would not move.** `SelectedBrushIds()` returned a phantom brush id 0 for entity and patch selections, so the entity-move gate (`SelectedBrushIds().Count == 0`) never opened; the drag fell through to a switch with no `Entity` case and returned false silently. | **fixed** (`d48a6c8`) |
| **B2** | **Scale said "that would break the brush" for an entity.** Same phantom 0 — `ScaleSelectionOp` got brush id 0, `FindBrush(0)` failed, and the op reported invalid geometry for a brush that was never selected. The nonsense message is gone. | **fixed** (`d48a6c8`) |
| **B3** | *(fixed — `b27ca43`)* **Items sit wrong on patches (Stormkeep mega health).** Root-caused: patch **collision** tessellates at 3 subdivisions (`BspCollisionBuilder.PatchCollisionSubdivisions`) while **render** uses 8 (`BezierPatch.Subdivisions`). On a curve the coarse hull deviates from the drawn surface, so a dropped item rests at the wrong height. Measured on the 15 curved patches under the mega health at (1696, −256, −32) in `stormkeep.map`: **worst deviation 6.49 units**. DP builds collision from the same subdivision it renders, which is why Base looks right. Fix wants to be curvature-adaptive and walkable-biased rather than a flat bump to 8 — flat patches are exact at any level, and uniform 8 is ~7× the slab count (~12k → ~85k on stormkeep). | **fixed** (`b27ca43`) |
| **B4** | **Scaling an entity still does nothing.** B2 removed the wrong message; the capability was never there. Also fixed the scale-reach regression it left behind (`8a61e6b`). | **fixed** (`348c16d`, `8a61e6b`) |
| **B5** | **No texture lock** — see F7. Filed as a feature, but a mapper will report it as a bug. | **fixed** (`f50c2a9`) |

*Fixed during the 2026-07-29 review and listed for the record: a remote OOM in the op codec, packets corrupted
by any sizeable paste, a guest that could not paste, shift-multiselect deselecting instead of adding, every
PLAYTEST toggle orphaning derived entities, an ungated main-thread broadcast into `ServerNet`, a non-atomic
save, A\* indexing at −1 on a deleted waypoint, the editor never reopening a saved `.vmap`, and patches having
no delete op.*

---

## C · Co-editing

| ID | Item | Status |
|---|---|---|
| **C1** | **Op replication.** Server-authoritative ops, id-carrying create handshake, paste as `AddObjectsOp`, undo as `SetObjectsOp`, per-brush locks. Protocol v20. | **done** (`d16453c`) |
| **C2** | **Document handshake on join.** A guest imports the map itself rather than receiving the host's document, so a host editing a saved `.vmap` and a guest importing the `.bsp` would number brushes differently and every replicated op would land on the wrong solid. It says so on join instead of diverging silently. | open |
| **C3** | **Guest-local undo.** Undo is the host's journal; a guest submits and watches. Fine for one authoritative mapper plus helpers, wrong for two peers. | open |

---

## H · HUD shell

The editor's interface today is text: a right-aligned column, a ten-row text menu, a text line at the crosshair
(`EditorPanel`, `EditorMenuPanel`, `EditorActionPanel`, `EditorDialogPanel`). This series replaces it panel by
panel with no legacy fallback (plan §15, O6-B), using the shell drawn in `planning/map-editor-overhaul/index.html`
§5 (mockups 1–3). Every panel stays a view over the same console commands, with key labels read live from
`EditorBinds`. The editor opens in Blocks by default once Blocks lands (plan §15, O4-B; changeable in settings).

**Order: H1 → H2/H3/H5/H7 → H4/H6/H8/H9 → H10.** H1 unblocks the R, K and D interface work as well.

| ID | Item | Status |
|---|---|---|
| **H1** | **HUD toolkit.** Control-based panels on `MenuSkin`; key and mouse glyphs; the icon set; **cursor mode** (Tab frees the pointer so panels are clickable, Tab again returns to mouse-look). | **done** (`feat/map-editor-overhaul`, PR #54) |
| **H2** | **Top bar, workspace switching, status bar.** Blocks / Fly / Radiant / Decorate / Play on F5–F9; map name and unsaved state; problems chip; co-editors; grid, snap, selection, position, fly speed, lighting state, next undo, save state. | **done** (`feat/map-editor-overhaul`) |
| **H3** | **Tool rail and option bar.** One icon per `EditorTool` with its key; the active tool's `ToolMode`s as a segmented control plus that tool's settings. | **done** (`feat/map-editor-overhaul`) |
| **H4** | **Inspector.** Position, size and turn as typed numbers (each edit an op), material, structural/detail, group, six common actions. | **done** (`feat/map-editor-overhaul`) |
| **H5** | **Crosshair label and hint strip.** What is under the crosshair and what each mouse button will do; the reason when an action is refused; a strip of the inputs that matter in the current state, each fading once learned. | **done** (`feat/map-editor-overhaul`) |
| **H6** | **Tool wheel.** Hold Q, flick toward a tool, release; inner ring is the current tool's modes; scroll changes the grid. | **done** (`feat/map-editor-overhaul`) |
| **H7** | **Visual right-click menu.** Icons, real shortcuts on every row, cascading sub-menus; number keys still choose rows. | **done** (`feat/map-editor-overhaul`) |
| **H8** | **Command finder.** F1, type, and get tools, `editor_*` commands, checks and settings with their help text; bind a key from the result. | **done** (`feat/map-editor-overhaul`) |
| **H9** | **Gizmo read-outs.** Size labels on the selection, the delta during a drag, snap guides ("lines up with…"), a faint outline of where it started, typed values mid-drag. | **done** (`feat/map-editor-overhaul`) |
| **H10** | **Toasts, orientation tripod, first-run tour.** | **done** (`feat/map-editor-overhaul`) |

---

## S · Editor settings

65 `cl_editor_*` cvars exist and none has a menu. Plan §10 (mockup 11).

| ID | Item | Status |
|---|---|---|
| **S1** | **The dialog.** Page list, search across pages, help pane showing the cvar name; opened by F10, the top-bar gear, the main Settings menu and the command finder. Built on `CvarControls`. | **done** (`feat/map-editor-overhaul`) |
| **S2** | **One registry for editor cvars** — help text, range, page, control type — from which the pages and the command finder are generated. A cvar with no page fails a unit test. | **done** (`feat/map-editor-overhaul`) |
| **S3** | **Key layouts and per-workspace keys.** Presets (Vortex, NetRadiant classic, Block builder); one bind layer per workspace in `EditorBinds`; conflicts are shown and resolved, never silently unbound. | **done** (`feat/map-editor-overhaul`) |
| **S4** | **Hints, accessibility, export/import.** Learned-hint tracking and reset; HUD scale, high contrast, alternative axis colours, reduce motion, hold-versus-toggle; export and import of a whole setup. | **done** (`feat/map-editor-overhaul`) |

---

## R · Radiant workspace

Camera plus Top/Front/Side views with a free cursor and NetRadiant's keys. Plan §7 (mockup 4). Interaction
rules follow NetRadiantWeb's behaviour (plain click selects; drag in empty space draws a brush; drag inside the
selection moves it; drag outside stretches the nearest side). **No code or assets are taken from NetRadiantWeb: it states no licence** (plan §15, O1-A — behaviour and layout
only).

| ID | Item | Status |
|---|---|---|
| **R1** | **Pane layout.** Camera viewport plus up to three flat views, resizable, double-click a title to maximise. Grows out of `EditorOrthoView`. | **done** (`feat/map-editor-overhaul`) |
| **R2** | **Flat-view drawing.** Grid with coordinates, brush outlines, selection with handles and size labels, entity icons, camera marker. | **done** (`feat/map-editor-overhaul`) |
| **R3** | **Flat-view editing.** Select, cycle through stacked objects, draw, move, stretch by side or corner, cut points, rotate and scale handles, pan and zoom. | **done** (`feat/map-editor-overhaul`) |
| **R4** | **Menu bar and toolbar** with name, key and a one-line explanation on hover. | **done** (`feat/map-editor-overhaul`) |
| **R5** | **Entity list and plain-language entity panel** from `EntityDefs`, raw class and key names beside the plain ones. | **done** (`feat/map-editor-overhaul`) |
| **R6** | **Docked surface panel and texture browser** (reuses the T6 thumbnails). | **done** (`feat/map-editor-overhaul`) |
| **R7** | **NetRadiant key preset and a status line that explains every action and every refusal.** | **done** (`feat/map-editor-overhaul`) |

---

## K · Blocks workspace

Minecraft-style building: 32-unit blocks, left breaks, right places, hold right to fill. Plan §8 (mockups 5–6).
Behaviour follows the Xonbox "Sandbox" builder; storage does not (it uses one entity per block, capped at 4000).

| ID | Item | Status |
|---|---|---|
| **K1** | **Block layer in the document.** A sparse grid in 16³ chunks, each cell a material, shape and turn; text form in the `.vmap`; set/fill/replace ops through `VmapEditSession`; undo; wire verbs. | **done** (`feat/map-editor-overhaul`) |
| **K2** | **Chunk mesher and chunk collision.** Greedy-merged faces per material; only the touched chunk rebuilds, so a placement never bumps the world rebuild. | **done** (`feat/map-editor-overhaul`) |
| **K3** | **Shapes.** Slab, ramp, stairs, pillar, arch, with turning, in mesher and collision. | **done** (`feat/map-editor-overhaul`) |
| **K4** | **Blocks HUD.** Hotbar, shape strip, ghost, crosshair label with the refusal reason, hold-to-fill (solid / hollow / frame) with a live block count, pick, break. | **done** (`feat/map-editor-overhaul`) |
| **K5** | **Palette (E), search, saved builds.** | **done** (`feat/map-editor-overhaul`) |
| **K6** | **Gameplay pieces on the block grid.** Spawns, items, jump pads aimed by looking at the landing spot, teleporters, flags. | **done** (`feat/map-editor-overhaul`) |
| **K7** | **Convert to brushes**, and block materials as meanings (wall, floor, window, light, frame) that the decorator reads. | **done** (`feat/map-editor-overhaul`) |
| **K8** | **Block size option (16 / 32 / 64) and mixing blocks with brushes.** | **done** (`feat/map-editor-overhaul`) |

---

## D · Procedural decoration (D9+)

D1–D8 are defined in the design doc §13 and keep their meaning (D1 colour-graded layered surface shader, D2 spatial weathering/overgrowth fields, and D3 mask brush painting landed alongside D9–D21). These continue the series with the layer that
design did not have: reading a map as architecture, and dressing it from a theme. Plan §11 (mockups 7–10).

| ID | Item | Status |
|---|---|---|
| **D9** | **Reading the map.** Flood the playable air with 16-unit cells; split it into rooms at its narrow places; flatten the boundary into floor/wall/ceiling/slope runs; recognise pillars, stairs, ramps, doorways and windows by shape; attach gameplay entities; raise questions where unsure. Corrections persist in the document. | **done** (`feat/map-editor-overhaul`) |
| **D10** | **The Understand view.** Cutaway coloured by class, rooms named and given roles, the questions, and "this is a…" corrections as ops. | **done** (`feat/map-editor-overhaul`) |
| **D11** | **Theme pack format.** Data only: materials by role as colour-graded layer stacks (supporting grime/dirt, wear, moss and plant growth blending over shipped or CC0 textures; plan §15, O3-A), kit rules, variants, lighting, sky. Loader and validation. | **done** (`feat/map-editor-overhaul`) |
| **D12** | **Kit geometry.** Sweeps along runs and edges; modules sized to the opening or bay they are given; instanced props placed by rule. | **done** (`feat/map-editor-overhaul`) |
| **D13** | **The solver.** Recipe (theme, variant, seed, dials) in, pieces out; permanent ids from what a piece is anchored to; pins and per-room and per-piece overrides stored in the document; per-room re-solve; byte-identical results across platforms. | **done** (`feat/map-editor-overhaul`) |
| **D14** | **Fairness checker.** Decoration is render-only. Relief within 8 units of a solid where touchable (24 above 96), never inside a doorway's clear width; soft pieces only where they cannot hide a player; solid-looking pieces only where nobody can be; a minimum-brightness check; a "what is solid" view. | **done** (`feat/map-editor-overhaul`) |
| **D15** | **Decorate panels.** Step bar, theme gallery with thumbnails of this map, variants, rolls, six dials, keep switches, hold-C and split compare. | **done** (`feat/map-editor-overhaul`) |
| **D16** | **Refine panels.** Pick a piece, "why is this here", swap, scope (this one / like it here / all), pin, remove, make it mine; room card with inherited dials and per-layer show/hide/re-roll. | **done** (`feat/map-editor-overhaul`) |
| **D17** | **Theme lighting.** Lights from pieces, tinted light through glass, sky/sun/fog per variant; preview at once, final bake behind it. | **done** (`feat/map-editor-overhaul`) |
| **D18** | **First four themes from shipped textures,** three variants each, with colour grading and layered weathering/overgrowth blending: Installation, Foundry, Stone keep, Hive (+ Void platforms, None). | **done** (`feat/map-editor-overhaul`) |
| **D19** | **Six more themes** (12 total shipped, 18 catalogued styles complete), starting with Cathedral, Infernal and Brassworks, combining colour-graded/blended shipped textures with CC0 override slots (plan §15, O3-A). | **done** (`feat/map-editor-overhaul`) |
| **D20** | **Headless decorate command and theme cvars** (`./vx decorate <map> --style …`; map recipe decides with no player override — plan §15, O5-B). | **done** (`feat/map-editor-overhaul`) |
| **D21** | **Make-your-own theme editor.** | **done** (`feat/map-editor-overhaul`) |
| **D22** | **Generate, then edit.** The Decorate workspace no longer starts with a stage where the user confirms what the map contains. Detection is automatic, with **Fix detection** as an optional door from the room panel. The pages are Style, Edit and Finish. On Edit every free-standing decoration can be clicked, dragged, turned, resized, copied, swapped, removed or added, alone or many at once (Add with **Spread**), and paint is left for wear and places to keep clear. Edits are stored on top of the generated result, so they never shift anything else, show at once, and survive another seed, dial or style. Replaces D10 as the first step and D16 as the way to edit. | **done** (`feat/simplify-decoration-editing`) |

---

## V · Verification

| ID | Item | Status |
|---|---|---|
| **V1** | **Drive the editor by hand.** Live visual QA pass under Godot + Xvfb exercised all 5 workspaces (`Blocks`, `Blocks Palette`, `Fly + Shape Builder`, `Radiant`, `Decorate Understand/Style/Refine`, `Editor Settings`, `Style Editor`), caught and fixed `EditorHudButton` sizing, `EditorHudPanel` body expansion, and dialog/top-bar fit. Interactive human mouse-feel pass still recommended before release. | **partial** (`feat/map-editor-overhaul`) |
| **V2** | **A playtest pass on a map built from nothing.** Multi-room custom `.vmap` arena (`qa_arena`) decorated via `./vx decorate --style cathedral --variant ruined --bake-cache` and booted in `gametype dm` with P6 baked cache HIT (`121 pieces, 5 lights, policy=O5-B`, 0 errors). Live human match playtest still recommended before release. | **partial** (`feat/map-editor-overhaul`) |
