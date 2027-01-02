# Vortex Arena Player Forge

Tools that make the characters of the in-game Player Forge. Players and servers never need them: the game reads the
finished files in `data/core.pk3dir/forge` through the normal virtual filesystem.

| Where | What |
| --- | --- |
| `kit/` | the outfits: hard-surface armour, undersuits, gloves, realistic heads and hair, and the weapon grips. [How to make a kit](kit/README.md) |
| `wardrobe/` | the civilian clothes and hair fitted from MakeHuman's CC0 collections |
| `portraits.py` | the small pictures on the roster cards |
| `thumbs.py` | the pictures on the choice cards: every hairstyle, garment and plate, and the ready bodies, faces and outfits of `people.json` |
| `references/` | the concept sheets the outfits follow, and the prompts they were made with |
| `src/VortexArena.Formats/Forge` | reads the files, assembles and paints a design, writes player packs |
| `game/menu/vortex/forge`, `game/loaders/ForgeSkinShader.cs` | the editor page and the material |

For the editor itself see [the player guide](../../docs/PLAYER-FORGE.md).

## Set up the outfit tools

They need Linux, an NVIDIA card with 10 GB, and a virtual environment with `kit/requirements.txt`. Everything
throwaway goes to `$TMPDIR`; only the last step of each kit writes to `data/core.pk3dir/forge`.

The bodies and heads come from Blender Studio's Human Base Meshes 1.4.1 (CC0),
`https://download.blender.org/demo/asset-bundles/human-base-meshes/human-base-meshes-bundle-v1.4.1.zip`, SHA-256
`811f43accbb31a88266d932f8f5563b2d13586fca0ba2693aad1f5fe582b3515`. Unpack it, then prepare once:

```sh
export TMPDIR=<a scratch folder> PYTHONPATH=tools/playerforge/kit:tools/playerforge/kit/kits
python tools/playerforge/kit/mannequin.py <human_base_meshes_bundle.blend>   # both bodies in the rig's stance
python tools/playerforge/kit/headfit.py <human_base_meshes_bundle.blend>     # their heads, with a texture layout
python tools/playerforge/kit/pack.py rig                                     # the rig with its half-way joints
python tools/playerforge/kit/detail.py                                       # the tiled close-up grain
python tools/playerforge/kit/grips.py                                        # hands round every weapon: WeaponGrasp.g.cs
```

## Bake an outfit

```sh
python tools/playerforge/kit/oven.py meridian 4096       # armour, 8 to 12 minutes
python tools/playerforge/kit/suit.py meridian 2048       # undersuit
python tools/playerforge/kit/pack.py armour meridian meridian_m
python tools/playerforge/kit/pack.py suit meridian meridian_m_suit
python tools/playerforge/kit/refit.py meridian           # the same outfit on the other body
python tools/playerforge/kit/lining.py meridian_m meridian_f   # close the backs that show in falls, a minute each
python tools/playerforge/kit/pack.py kits <every kit>    # outfits, then heads, then gear, in the roster's order
```

- **Refit after every bake.** The refitted file holds only its shape and borrows the pictures of the first one. When
  those change and it does not, its paint lands in the wrong places. A unit test compares the two layouts.
- Bake the suit before the armour the first time. The armour bake then drops faces that nothing can see in any pose.
- Gear (`back_*`, `wings_*`, `tail_*`, `ears_*`, `visor_*`, `mask_*`, `kit_*`) needs no suit step either: `oven.py` and
  `pack.py armour <name>`. It has a texture page of its own and may be worn over every outfit named in the kit's `ON`.
- List every packed kit in the last command: it writes `kits.json`, the colours, titles, emblem places and what covers what.
  A kit left out of the list is not offered in the game. Changed only `LOOK` or `YIELDS`? Then this command is all it takes.
  Outfits: `meridian relay ranger wisp zenith vesper cipher drifter`. Gear: every file in `kit/kits` whose name starts
  with one of the prefixes named above, except `harness.py`, which only holds what they share.
- Heads (`trooper`, `veteran`, `raider`, `scout`, `pilot`, `engineer`, `commander`, `gunner`, `smuggler`) are kits with a helmet slot only: no suit step.

## Make the choice pictures again

After adding or changing an item, or a ready person in `data/core.pk3dir/forge/people.json`. The game takes the pictures
itself; name groups (`hair shoes faces`) to make only those.

```sh
python tools/playerforge/thumbs.py shots <folder> [group...]   # writes <folder>/shots-*.txt
bash tools/quiet-run.sh --menu-screen "vortex:forge/@<folder>/shots-0.txt" --quit-after-seconds 400   # one run for each list
python tools/playerforge/thumbs.py sheet <folder> [group...]   # all of them on one picture, to look over
python tools/playerforge/thumbs.py finish <folder>             # data/core.pk3dir/forge/thumbs/*.webp
```

An item without a picture still works: its card shows the name alone. A unit test lists the missing ones.

## Rebuild the human wardrobe

Use the [MPFB data tree](https://github.com/makehumancommunity/mpfb2/tree/30c159e4632ce72a6c0c6ec9650987cf432608cc/src/mpfb/data)
at the pinned revision. The first argument below points to the directory with `3dobjs/base.obj`, `targets` and `rigs`.

Get the [MakeHuman system collection](https://files.makehumancommunity.org/asset_packs/makehuman_system_assets/makehuman_system_assets_cc0.zip)
and unpack it under `$SYSTEM`. Its SHA-256 digest is `b542127a8e25547c7c29c19f2d1d2adb9a664c80396ecd694095dbc8028a0107`.
For each entry in [packs.sha256](wardrobe/packs.sha256), remove the .zip extension to get the pack name. Get
`https://files.makehumancommunity.org/asset_packs/<pack>/<pack>_cc0.zip`, verify the listed digest and extract it into
`$EXTRAS/<pack>`. Each directory contains its own `packs` metadata.

Install `wardrobe/requirements.txt` and run these in order. The first step fits body and clothes to `forge/rig.iqm`, so
that every joint of the body lies on the rig's (`fit.py`), rounds the outlines (`curve.py`), and gives cloth without folds
of its own some, as relief (`folds.py`). `--shapes` leaves out all pictures, `--relief` all but those of the relief. The
second step finds whole garments by connected components, so separate items keep their UV seams, skin weights and shape
controls. Items named in `wardrobe/spare.txt` are offered last and never chosen at random; those marked `twin of` look like another item and are only kept for designs that wear them.

```sh
python tools/playerforge/wardrobe/human.py "$MPFB_DATA" "$SYSTEM" "$EXTRAS"
python tools/playerforge/wardrobe/separates.py
```

Only fitted items listed as CC0 in the pack metadata are eligible. The build writes `wardrobe.json` and `credits.json`
beside the compressed meshes and WebP textures. [Content credits](../../data/licenses/playerforge.txt) record the sources.

## Check

```sh
dotnet build VortexArena.csproj
dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj --filter 'FullyQualifiedName~PlayerForgeTests|FullyQualifiedName~PlayerGripTests'
```

The game can photograph characters by itself. Write one line per picture into a text file, for example
`out=/tmp/a.png preset=Meridian yaw=20 action=Run frame=5 weapon=nex size=900x1200` (every key is explained in
`ForgeShoot.cs`), and start it with `--menu-screen "vortex:forge/@/path/shots.txt" --quit-after-seconds 280`. Without `back=` a
picture has a transparent ground; `back=ff00c0` shows every hole. `page=6` photographs the whole editor on that tab, and
`glb=/tmp/a.glb` writes the 3D export. Twenty pictures fit in one run. If a design cannot be made, the log says so and
the picture shows the character before it, so read the log.

Take the roster cards again after a character changed: `portraits.py` writes such a list and turns the pictures into
`data/core.pk3dir/forge/portraits`; its first lines show the three commands.

## File formats

**`.vfk`** (outfits): `VFK1`, then blocks of a four-letter tag, a 32-bit length and the data. `MESH` holds positions,
texture coordinates, normals, tangents, bones, weights, a slot table and three levels of detail. `NRMX`, `NRMY`, `SHAD`,
`EDGE` and `BULG` are grey WebP pictures of the normals, the occlusion and the wear masks; `SLOT` is a lossless WebP with
the material of every texel, and `SEAM` one with the second material of the texels where two meet and its share of them,
so that such lines are drawn without steps; `TINT` carries the skin and hair of a bare head. `HIDE` names the suit faces under each
slot, `GRIP` the cloth that moves with each plate, `POSE` the resting stance, `OVER` the shade armour throws on the suit. `BASE` names the file whose pictures a refitted outfit uses.

**`_n.webp`, `_s.webp`** (wardrobe): grey tiles side by side: normal x, normal y with green up, occlusion; and for hair the
cosine and sine of twice the angle at which it runs. **`human.pose`**: the skinning matrices of the stance in which the
wardrobe was fitted; the game takes its smooth normals there.

**`.vxp`** (wardrobe): a gzip-compressed little-endian stream. `VXP1` precedes four unsigned 32-bit counts for vertices,
triangle indices, hidden body IDs and morphs. It stores float positions and UVs, four byte indices and weights per
vertex, then 16-bit source vertex IDs, triangles and hidden IDs. Each sparse morph stores a zero-terminated name, a
32-bit count and records of one 16-bit vertex index and three signed 16-bit distances in 1/1024 game units.
