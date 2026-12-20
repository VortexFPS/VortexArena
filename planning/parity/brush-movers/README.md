# Doors, lifts and other map objects

The native client now builds a separate mesh for each drawable inline BSP model owned by a map entity. It uses the server's snapshot for placement, rotation, visibility and removal. A moving door no longer leaves a static copy or an occluder behind. Remote prediction and visibility traces use the solid subset of those poses. A listen server already has the live collision objects.

## What the map audit found

The pinned `maps-2026.08` set has 30 compiled maps and one shared pack. The entity lumps reference 513 inline models. Of those, 146 have faces. Movers, walls and decorations account for 118, spread across 18 maps. The remaining 28 are 26 warpzone surfaces and two camera surfaces handled by the existing portal code. A model with no faces can still be a trigger, collision hull or the parent of another model.

| Entity family | References | With faces | Behavior checked |
| --- | ---: | ---: | --- |
| `func_door` | 22 | 16 | Two lifts, twelve sliding panels and two horizontal doors. Four Xoylent controls have no faces. |
| `func_door_secret` | 1 | 1 | Damage activation, both stages of travel, close and re-arm |
| `func_button` | 1 | 1 | Spawn and material binding |
| `func_rotating` | 35 | 26 | Continuous rotation, including nine invisible parents on Xoylent and Darkzone |
| `func_bobbing` | 15 | 15 | Continuous translation |
| `func_train` | 2 | 2 | Deferred path resolution, first corner and attached trigger alignment |
| `func_wall` | 24 | 24 | Solid placement, race-only inclusions and exclusions |
| `func_illusionary`, `func_clientillusionary` | 20 | 20 | Visible non-solid meshes |
| Assault destructibles and walls | 13 | 13 | Spawn and removal of a destroyed objective from collision and rendering |

There are 376 external model references to 22 distinct paths. The only missing files were four Darkzone OBJ files used at 12 locations. Both map installers now fetch these from the [pinned VortexMaps sources](https://github.com/VortexFPS/VortexMaps/tree/3a362282e906b723f5cb4e8c264b19a4eb6eefc9/sources/models/industrial) and check their sizes and SHA-256 digests. The loader reads all 545 triangles across the four files and resolves their material names through the existing map shaders.

## In-game checks

| Map | Observed in simulation and headless Godot |
| --- | --- |
| Warfare | Shooting the activation brush starts `*4`. It rises 320 units, waits and returns. A connected player rides both ways. A separate dedicated server and remote client showed the full lift trip. |
| Erbium | Shooting the switch starts `*9`. It rises 516 units, waits and returns. The scene contains eight inline meshes. |
| Space Elevator | Six pairs open in opposite directions from the touch sensors. The scene check follows one pair to +136 and −136 units and back. |
| Xoylent | The face-free `*6` rotor drives the visible scale-8 MD3 blades at 720 degrees/s. Both asteroid trains move with their triggers. The two visible toggle doors move 48 units apart on each side and close again. |
| Darkzone | The shootable door drops 16 units and slides 128 units before returning. Five brush rotors, eight bobbing brushes and ten attached or following model instances move. Both bolts stay fixed. All 19 inline meshes and all 12 industrial model instances have materials. |
| Techassault | Seventeen inline meshes appear, including three rotors. Damage to an active objective removes its solid and visible representation. |
| Courtfun and Stormkeep | Courtfun has zero ordinary inline meshes in CTF and one in race. Stormkeep has four in DM and fifteen in race. |

The stock lifts are vertical doors. Standalone `func_plat`, swinging doors and pendulums are covered with synthetic physics fixtures. The platform test includes a player on the slab and an object in the empty part of its enclosing box.

### Remote client comparison

A dedicated server and separate client ran Xoylent with the observer at Quake coordinates `1210 64 200`. A six-second probe sampled the fan node's orientation each frame. The comparison used the same installed maps, Godot 4.6.3 .NET, `--render-thread safe`, and disabled client warmup on both builds.

| Vortex Arena build | Samples differing from the first pose | Independent inline meshes | Client exit |
| --- | ---: | ---: | ---: |
| Before the fixes | 0 of 864 | 0 | 0 |
| With the fixes | 748 of 845 | 4 | 0 |

The sample count measures whether the model moves. The server tick test independently checks 720 degrees/s across multiple yaw wraps. Separate clients also confirmed Darkzone's ten turning props, five rotors and eight bobbing brushes, and Warfare's full lift trip.

### Reproduce

Use matching native server and client builds. Native protocol 37 uses the non-solid brush flag for decorations and passable movers. The legacy protocol is unchanged. Run `./vx maps` in an existing checkout to install the extra models. A targeted `./vx maps --only darkzone` suffices when the other packs are already installed.

From the repository root, with the .NET SDK and Godot .NET available, run the following commands. The real-map unit tests are conditional on installed data. Run the verification step first to require all packs.

```sh
./vx maps --verify-only
dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj --filter 'FullyQualifiedName~BrushMoverTests|FullyQualifiedName~MapPropTests|FullyQualifiedName~SnapshotDeltaTests'
dotnet build VortexArena.csproj
planning/parity/brush-movers/check.sh
```

The scene check starts one local match at a time, with full scene construction enabled. It checks visible nodes, actual meshes, material bindings and changes in transforms. For a shorter run, pass map names such as `planning/parity/brush-movers/check.sh xoylent darkzone warfare`. Use `courtfun-rc` and `stormkeep-rc` for the race variants. The scene check sends `usetarget` to measure lift and panel travel. The simulation tests cover damage, touch activation, collision, reset and rider motion.

These checks compare behavior against source and map data. They do not compare rendered pixels, audio output, or a live Xonotic client side by side. The scene checks use safe rendering and disable background client warmup. Darkzone alone sets `VORTEX_NATIVE_NOBATCH=1` so that each gear updates its own visible mesh. With batching on, repeated models share a MultiMesh and only the instance buffer receives the new transforms.

### Issues observed before the shutdown and loading fixes

The [asset lifecycle checks](../asset-lifecycle/README.md) cover the subsequent worker shutdown fix and two standalone reproductions of the dummy renderer errors.

- Remote runs with the default warmup settings reached the expected mover poses, then sometimes failed at shutdown. In the six-second Xoylent comparison the unchanged process exited 134 and the modified process exited 139. Both logged `ERROR: Leaked unsafe reference to object` for animation resources. Darkzone also logged `Cannot access a disposed object` for `Godot.AnimationLibrary`. The controlled comparison above exited cleanly. It does not establish the cause of the crash.
- Two remote headless starts logged `ERROR: Parameter "texture" is null.` in Godot's dummy renderer before the handshake. One also logged `ERROR: Parameter "t" is null.` in `texture_2d_initialize`. Both clients subsequently loaded the map and showed the moving fan.

### Reference behavior

- Xonotic [entity preprocessing](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/server/main.qc) and [mover helpers](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/mapobjects/subs.qc) define vertical angles, travel and rotation bounds.
- [Doors](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/mapobjects/func/door.qc), [secret doors](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/mapobjects/func/door_secret.qc), [platforms](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/mapobjects/func/plat.qc) and [touch triggers](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/mapobjects/trigger/multi.qc) define activation, travel and reset.
- [Rotors](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/mapobjects/func/rotating.qc), [bobbing brushes](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/mapobjects/func/bobbing.qc), [trains](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/mapobjects/func/train.qc) and [followers](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/mapobjects/misc/follow.qc) define continuous motion and parenting.
- DarkPlaces [pusher and follower physics](https://gitlab.com/xonotic/darkplaces/-/blob/master/sv_phys.c) and [OBJ loading](https://gitlab.com/xonotic/darkplaces/-/blob/master/model_brush.c) define relative angles, brush movement, triangle winding and UV orientation.
