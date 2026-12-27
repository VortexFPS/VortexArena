# Making an outfit kit

A kit is one Python file in `kits/`. It sculpts hard-surface armour as distance fields on the GPU, describes the
garment under it, and is baked to a game file. `kits/meridian.py` is the reference: read it before you start, and
use its parts, its sizes and its level of detail as the measure.

## Steps

| Step | Command (from the scratch folder) | Result |
| --- | --- | --- |
| sculpt some parts | `preview.py <kit> build helmet chest` | surfaces in `$TMPDIR/kitout/<kit>` |
| look at them | `preview.py <kit> look out.png body\|hero\|torso\|head\|arm\|leg\|foot\|hip [part ...]` | a clay render |
| hold them against the concept sheet | `preview.py <kit> compare out.png front\|side\|back x y w h` | the sheet's window beside the sculpt |
| bake the plates | `oven.py <kit> 4096` | `$TMPDIR/oven/<kit>` |
| bake some slots again | `oven.py <kit> 4096 again=helmet,boots` | the kept bake with those tiles replaced, in a minute or so |
| bake the garment | `suit.py <kit> 2048` | the same folder |
| the same kit on the other body | `refit.py <kit>`, again after EVERY bake of the kit | `<kit>_f.vfk`, which borrows the pictures |
| write game data | `pack.py armour <kit> <kit>_m`, `pack.py suit <kit> <kit>_m_suit`, `pack.py kits <every kit>` | `data/core.pk3dir/forge` |
| look for parts that collide in motion | `crossings.py <kit>_m` | a list with the worst moment of each pair |

`look` shows what `build` last stored, so build first. The marks are `_m` for the male frame, `_f` for the female one.

## The space

The rig's A pose, z up, the figure faces -y, +x is its left. One unit is 27 mm: soles at -27.5, crown at 38.9.
Everything with sides is authored on the left; the right is its mirror unless `side` changes shape or paint.
Limb plates use `F.upper`, `F.fore`, `F.thigh`, `F.shin`: station `t` along the limb, angle 0 front, 90 outside, 180
back, 270 inside, and a gap off the body.

## What the kit file has to define

`SEX`, `B`, `R`, `F`, optional `HIDE` (body faces that `look` leaves out), `TITLE`, `CLASS`, `LOOK = looks({...})` for
materials that differ from `preview.LOOK`, `SHEET`, `SCALE` and `CROWN` where the concept sheet is laid out differently,
`PIECES`, `SIDED` and `suit()`. `REFIT = {"pauldron": (.9, (0, 0, .25))}` scales and moves single pieces, written for the left side,
when `refit.py` puts the kit on the other body. Every piece is refitted by itself, so a plate made of two `Part`s may come
apart there: keep what belongs together in one.

Piece names decide the slot a player picks (`GROUPS` in `oven.py`); use those names. A kit without, say, thigh plates
leaves the piece out. Each slot owns a fixed tile of one 2048 atlas, so an outfit can mix kits.

Players may leave slots empty, except the helmet, gloves and boots. When the garment does not look finished without some
plates (a slim body made for a shell, a neck that hangs on the chest), add the kit to `NEEDS` in `pack.py`; the editor then
only offers other pieces for those slots.

`kits/gloves.py` makes armoured gloves and the wrist sleeve for any body: `SIDED |= gloves(B, F)`, then replace the pieces
you want to look different.

Materials: coat, coat2, coat3 (paint), accent (the second colour, and the team's), metal, steel, rubber, nylon, leather,
visor, glow, suit, skin; `void` (13) is the black inside of slots, bolts and vents, `mark` (14) is coat paint that takes
the team's colour in a team match (use it on five or six places seen from every side, as Meridian does), and `print` (15)
is the pale stencil paint of lettering and stripes.

## The toolkit in one page

- `Part(name, lo, hi, cell, weights)`: the box in rig units that is voxelised. Weights are `{bone: share}`; `"suit"` lets
  a soft piece follow the cloth; `["suit", (x, y, z), ...]` makes a chain whose links stay stiff round those points while
  the chain bends between them (straps, belts of pouches); `["run", origin, direction, t0, t1, {bones}, {bones}]` passes
  from one set of bones to the other along a line (sleeves and bellows over a joint; plain Python floats only).
- `sheet` / `S` / `shield` make a cage: the vertices are the plate's OUTER surface and `thick` goes inwards. `plate(part,
  cage, material, chamfer, seams, pad=B, inset=...)` adds border, seams and the dark pad under it.
- `twin(points, faces, place)` mirrors a plate about its own middle. `limb.put(middle, {name: (side, t, gap)})` and
  `limb.clear(points)` place corners off the body. `bend(...)` turns corners round the knee's axis.
- `Frame(origin, out, up)` has `.o`, `.w` (out), `.u` (up), `.v`. `layer.on(point, along)` gives the frame on a surface.
- `layer.press(field, depth, wall)` sinks a detail (negative depth raises it), `layer.seam(line, depth)` a thin line,
  `layer.cut` goes through, `layer.paint` changes the material. Details up to .25 deep are not carved into voxels; they are
  computed exactly at every texel, so they stay crisp at .02 wide. They show in the game's renders, not in `look`.
  `carve=True` forces real depth.
- `limb.ray_line(a)` and `polyseg(..., 0)` are signed distances: take `.ring(w)` for a line of half-width w.
- Garment (`suit.py`, class `Cloth`): `bulk`, `panel(..., stitch, smooth)`, `piping`, `ribs`, `quilt`, `pebble`, `folds`,
  `seam`, `paint`. `limb.coil`, `limb.sash`, `limb.ringline`, `limb.sector`, `limb.chart` give coordinates on a limb.

- A `press` deeper than half of a thin slab removes the slab and says nothing. `grow(-m)` on a chart that is a plane also
  shrinks how far it reaches; make the smaller outline first instead (`shrunk` in `kits/wings_kestrel.py`).
- Colours of cloth in `LOOK`: black cloth no darker than 2b2d31 and usually about 43464c, or its folds vanish in the shade.
  Plates in leather, rubber and dark metal need values of their own beside it; a kit in one dark grey reads as a silhouette.

- `layer.stain = fn(points) -> multipliers` tints a layer texel by texel (skin tones, dyed cloth). It is kept for the
  helmet tile only.

## Heads

A bare head is a kit with nothing but `helmet_...` pieces and `CLASS = "Head"`. `faces.py` gives it skin and eyes:
`Head(sex)` holds the sculpt, `shape` bends it into a person, `look` paints brows, stubble, lips, scars and the hairline.
`bend(*moves, lids, jaw, long, broken, apart, nose, sex)` makes the shape: a move is `(place, size, push)`, on both
sides unless a fourth number says -1 or 1; with a `Grow(x, y, z)` for the push it stretches what lies around the place (a
broader nose, a fuller mouth); `jaw` and `long` stretch the lower face, `apart` moves the eyes out, `nose` lengthens the
nose, `broken` pushes its bridge to one side. People differ in their bones: heads that differ only in hair and paint read
as one person in costumes. Give each one an expression, a little stronger on one side, and an `arch` for the brows. Check
new heads beside the others in plain grey first.
`gear.py` has what goes on top: `Comb` (hair as swept locks), `pelt` (cropped hair), `bun`, `crest`, `goggles`,
`headset`, `shades`, `Rods` for thin wires and tubes, and `gaiter`, which also runs out over the shoulders, because
armour may leave out its own neck piece. `strands.py` lays single tapered blades over a tight shell of hair, and makes
beards, brows and loose `wisp`s from them. A cropped cut has no shell: skin tinted by `scalp`, hairs painted on it
(`look["buzz"]`: `many`, `long`, `dark`; `natural` where the rest of the hair is dyed) and `strands.cropped`, a nap of
single short triangles that breaks up the outline. A head may have some 14,000 triangles of hair. Keep the
hairline over the end of the brow; a receding temple reads as bald from the front. Hair is a few big locks that overlap,
with small ones only at the edge. See `kits/engineer.py` and `kits/veteran.py`.

- Hair combed back runs towards the `knot` of its `Comb` and away from the opposite point of the skull. Keep that point
  below the hairline, on the forehead, or the locks part in a star that everybody sees.
- Hair thicker than a crop parts around the ears by itself (`gear.ears`). Give it a hairline from `gear.over_ears`, or a
  bare notch stays above each ear.
- Small hard things close to the eye (teeth, an eye patch) end in `gear.own_mesh`, which gives them more triangles than
  their size would earn.
- Long hair: `gear.curtain` hangs wavy locks round the back of the skull, `strands.hanging` runs hairs down them. A plait is
  `gear.braid` with `strands.braid`, a curly knot `gear.bun` with `strands.curls`. See `kits/smuggler.py`,
  `kits/commander.py` and `kits/gunner.py`.
- `look["open"] = (up, down)` parts the lips over a dark hollow; `gear.teeth` puts the upper row in it. `look["moustache"]`
  paints one, `strands.moustache` lays hairs over it.
- A hairline is `(angles, heights)`. `faces.within_hair(p, line)` is the true distance to it along the skull; ask that, not
  the difference in height, wherever hair begins, or the edge smears where the line runs steeply. Paint only faint
  stubble there (`fade`) and let the two rows of short hairs in `strands.tied` cover the step of the shell.
- Tight rows on the skull: `gear.cornrows` with `strands.edges`. A crest keeps its core thin: `look["strip"]` paints the
  dark roots under it. `strands.moustache(clear=True)` combs one down over the lip and cuts it just above the red.
- `Head(...).p` has the lids and eyeballs already enlarged. `head.tight` is the skull before that; frames that follow the
  eye socket (glasses) measure there, and `head.widen(points)` moves other points along with the lids.
- Hairs are painted across the borders of the texture islands (`Canvas.home`, `island`, `sheet`), so a seam may run through
  a beard or a scalp.
- `NOD = 4` lowers the chin by that many degrees when the kit is packed; the neck blends into it. Visors and masks of
  other kits stay where they are, so do not go beyond 4.
- `YIELDS = {"Ear gear": ("helmet_headset", "helmet_wires")}` takes a head's own things off when gear is worn in that place.

## Gear

A back pack, wings, a tail, ears, glasses, a mask or a pouch is worn on top of any outfit. Such a kit has `CLASS = "Gear"`, one
file for both bodies (`forge/<kit>.vfk`), and a texture of its own, 2048 square, on which every slot has a fixed tile
(`GEAR_REGIONS` in `oven.py`). `kits/back_radio.py` is the reference, `kits/harness.py` has what all packs share.

- The start of the piece names decides the slot: `back_`, `wings_`, `tail_`, `ears_`, `visor_`, `mask_`, `kit_`. One kit fills
  one slot. Weights are plain `{bone: share}`.
- `SEATS = {"back": {"at": ..., "out": ..., "reach": 3.4, "bone": "spine4", "rest": .12, "most": 4}}` tells the game where the
  gear touches the outfit. It drops 61 plumb lines within `reach` of `at`, against `out`, and moves the piece along `out` until
  it lies on what it finds: `rest` 0 on the highest point, 1 on the lowest, never further than `most`. The key is the start of
  a piece's name (the longest that fits counts), so pieces can have seats of their own; for `SIDED` pieces write the left one.
- Outfits differ by a unit or two below a pack, so build soft pads or a bracket that reaches at least a unit inwards past the
  seat. Look from the side for daylight.
- Colours come from the outfit, so use `coat` for the main shells, `mark` for one or two team panels, `accent` sparingly.
- `ON = "meridian"` shows the gear on that kit's baked outfit in grey; `ON=wisp preview.py ...` on another one.
- `VIEWS = {"gear": dict(angles=..., center=..., height=..., width=..., px=...)}` adds views of its own to `look`.
- `FACE = True`: only for a bare head. `YIELDS = {"Back": ("back_fin",)}` in an outfit's kit takes pieces off when gear is worn
  in that slot; the key `"Head"` does so for a bare head in place of the helmet.
- `oven.py <kit> 4096`, then `pack.py armour <kit> <kit>` and `pack.py kits <every kit>`; there is no garment to bake.

## What the oven does with the shapes

- `lowpoly` starts from the full voxel surface and tries several reducers for every size; the smallest mesh that stays
  within .012 units (helmet) or .017 (the rest) wins. If an edge still comes out ragged, the cell is too coarse for it:
  make the cell smaller or the shape simpler, do not raise the triangle count.
- `polish` then splits the visor's faces until they follow the glass, with exact normals: a mirror shows every flat
  facet. Nothing else needs it.
- Where two materials meet, a texel keeps both and the share of the second (`shares`, the `SEAM` block of the file), so that
  a painted line stays smooth from close by. A file without that block is from an old bake: bake it again.
- Texels on the floor of a narrow slot are taken from a small glowing tube in front of it, when there is one (`land`).
- `sight.py` can miss faces behind a slit narrower than a voxel. Make such slits wider, or close the part behind them.
- When the suit has been baked before, the armour bake looks at the figure from all sides in a list of poses (`sight.py`)
  and drops every face that nobody can ever see. Bake the suit again after changing it, or faces go missing.
- `pack.py` stitches cloth to plates that rest on it, so that both move alike, and presses cloth under plates (`clear.py`).

## Rigid torso plates

A single weight of 255 keeps a plate rigid. Even constant shares of two joints can shrink a solid plate when the
two joints twist. Use `torso.py` to assign a piece its mount by kit and piece name. Both `pack.py` and `refit.py`
apply this rule after fitting, so the studio and each exported level of detail use the same bindings.

- A plate rides a mount: a joint of its own that the rig places between two bones. `HINGES` gives two adjacent
  spine joints and the fraction of their relative turn. Keep `ForgeMesh.PlateHinge` in sync, for the studio stance
  and for live aim, lean and falls.
- No plate reaches from the belt to the chest: the trunk shortens there by several units in a crouch or a fall, and a
  single long shell must then cut into one of them. Build a stack of short lames instead, each on its own hinge and
  each lying a little higher than the one it slides under. Give neighbours at least 1.5
  units of overlap in the rest pose; look at a deep crouch and a full stretch.
- A piston has two ends. `STRUTS` gives a point on the lower mount, where the piston is held, and one on the upper,
  which it always points at and slides through. The block at the upper end hides the rod's tip, so leave it room to
  travel. Keep `ForgeMesh.Strut` in sync.
- `PLATES` names the mount of every rigid piece of a kit. A piece is rigid as a whole: when a plate and the bellows
  behind it share a mesh, make them two pieces. `FLEXIBLE` lists the bellows, webbing
  and hoses that bend: they go smoothly from the hips to the chest along `LADDER`.

Run `pack.py rig` after changing mount transforms. Adding joints also changes the pose tables in the suit files
and `human.pose`. Repack those and the affected armour and refits together. Preserve joint order for cached suits.
The packer reorders triangles independently at each detail level for vertex reuse. Vertex numbers must stay
fixed because the cloth masks and grip tables use them.

## Line what shows its back

`tuck.py <kit>_m` draws the lames and the rubber core of a waist in under the parts that slide over them (Vesper and
Wisp). It measures how far each one swells out in the poses of a match and moves its points in the packed file, up to a
limit per part, so nothing has to be baked again. Run it once, on a freshly packed or refitted file, before `lining.py`.

`lining.py <kit>_m` is the last step after `pack.py armour` and after `refit.py`. The oven drops the inner wall of a plate
where no clip shows it, but a body that falls folds further. The tool draws the packed outfit in falls and live poses
(`falls.npz`) and gives a second face to the few hundred triangles whose back came into view, at every level of detail.

## Check it in motion

`crossings.py <kit>_m` plays the match clips from eight sides, without the graphics card, in about a minute. It lists where
two parts run into each other (`cross`, in units of length) and where one sees the inside of a surface (`inside`, in square
units), with the share of the frames. Most `cross` lines are harmless: a flexible part that slides under a plate, or a thigh
that rests on a calf in a crouch. Act on `inside` lines of 1 or more, and on `cross` lines between two rigid plates of more
than 3 units in more than half of the frames. Look at the moment before you change a shape. `sweep` also takes poses of
your own, for moments that no clip holds, such as falls. The clips move the arms and
the legs as they are stored; a match adds the weapon hold and runs the legs from a clip of their own, so a picture from
`ForgeShoot.cs` can show the limb somewhere else than the line says.

## Take the shapes from the sheet

Lay a grid over the concept sheet and read coordinates off it before you sculpt; do not work from memory of the picture.
For the 1536 x 1024 sheets, one unit is about 14.46 pixels and z = 38.9 - (row - 16) / 14.46; check both on the crown and
the soles of your own sheet. Compare with `compare` after every part. Then check the sculpt from the side and from
above: most faults the councils found were plates that looked right only from the front.

## Rules that the review councils settled

**Shape**
- Big shapes first. The outline of every plate must read at 20 m: check `body` and `hero` before adding any detail.
- A plate is a cage of flat facets with real thickness (.4 to .65), a chamfered border and a lip, not a swollen skin.
- Every main plate: one raised or sunk sub-panel, one real notch or cut in its outline, panel lines that start and
  end at corners, and one to three recessed bolts near corners. Then stop: large quiet areas are part of the design.
- Layers overlap like roof tiles, with a dark gap or rubber lip where one slides under another.
- Panel lines are hairlines: half-width .022 to .03, depth .06 to .12. Slots and pins about .1 to .15. Chamfers narrow
  (.14 to .24 wide, .10 to .17 deep) and bevels .03 to .05. Wide soft grooves read as clay. Text capitals at least .34.
- A long flat facet across a limb cuts into the cloth: add corners between its ends.
- One material per plate. Light grey or gold marks sit on a few plates, and on the sheet's places only.
- Two thirds of the visible surface belong to big plain shapes, a quarter to medium ones, the rest to small detail.
- Left and right differ in one or two painted accents, as on the sheets, not in clutter.

**Joints**
- A plate hangs on one bone, or on the half-way joints `mid_knee`, `mid_elbow`, `mid_hip`, `mid_arm`, which turn half
  as far as the limb. Knee and elbow caps belong to those.
- Leave 1 to 2 units of soft cloth, ribbed or folded, on both sides of every joint. Rigid parts must not meet when the
  knee is at 100 degrees or the arm hangs down.
- The knee is a stack that slides: thigh plate, two thin lames, cap on `mid_knee`, ribbed barrel under it, then the
  shin guard, with cloth or rubber visible between them. The ankle is the same with a cuff on the shin and a hinge disc.
- Shoulder caps hang between `upperarm` and `mid_arm` (about 55 to 45). Bracers belong to the forearm alone.
- A strap across a joint is a chain of stiff links, never one bending ribbon of metal.
- No joint may show the inside of a part or daylight. Every cuff, collar and shaft is closed at its end or runs far
  enough into the next piece (1 unit or more), and a sleeve (`run` weights, folds or ribs) covers wrist, ankle and knee.
- A plate that hangs from the belt sits on one bone, never on a mix of pelvis and thigh.
- Look at every kit in the clips, not only at rest: `look out.png leg@run:4` (a clip and a frame; it needs a baked suit, which then stands in for the body).
- `clear.py` presses cloth below plates in the game's own poses while packing. Read its line in the log: a depth above
  1.0 on a limb plate means that the plate is on the wrong bone or sits too close to the joint.

**Garment**
- Folds run round limbs and gather at joints. Panels have a rolled edge and stitching. No perfectly smooth cloth where
  the figure shows more than a hand's width of it.
- No pattern that points at the groin, no belly or chest detail that reads as bare skin.

**Fields**
- Shapes made by scaling (superellipses, tapers to a point) are not distances near their tips: `grow` turns the tip
  into a fin. End such tables at half a unit, not at zero.
- Give charts a generous box beyond the part's border, or the border itself gets pressed.
