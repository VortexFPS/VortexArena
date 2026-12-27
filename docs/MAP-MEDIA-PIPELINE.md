# Map Cameras, Previews & Minimaps

Every map can have three things made from its geometry:

| What | File in `data/core.pk3dir/` | Used for |
|---|---|---|
| **Cameras** — fixed places to look at the map from | `maps/cameras/<map>.json` | the view behind the join menu and between spectated players; the preview's viewpoint |
| **Preview** — a 1920×1080 picture from the map's best camera | `maps/previews/<map>_preview.jpg` | loading screen, map cards, map vote |
| **Minimap** — a 1024×1024 picture from above, with the roofs taken off | `maps/minimaps/<map>_minimap.png` and `.json` | the radar in the HUD |

Camera files for the stock maps are in the repository. None of the three is required. Without a camera file the game finds cameras by itself when the map loads; without the
pictures it uses the ones the map ships with.

## Taking the pictures

```bash
python tools/capture-map-media.py --all                       # both pictures of every installed map
python tools/capture-map-media.py --map stormkeep --previews  # one picture of one map
python tools/capture-map-media.py --all --missing             # only what is not there yet
python tools/capture-map-media.py --all --out _scratch/media  # somewhere else, to look them over first
python tools/capture-map-media.py --all --cameras-only        # only the camera files; starts no game
```

`--out DIR` makes the same `maps/previews`, `maps/minimaps` and `maps/cameras` folders inside `DIR`.

The script builds the game (`--no-build` skips that), then starts it once per map, one at a time. On Linux it draws on
an Xvfb display of its own, which it stops at the end; `--native-display` uses the screen instead, as Windows and
macOS always do. It refuses to start while another game runs on the machine, or waits for its turn with `--wait`. The
exit code is 0 only when every map worked, and the failed ones are named at the end.

Your own settings do not show in the pictures: the game runs with an empty user folder. Only the cameras you saved
yourself are carried over.

### One map, by hand

```bash
godot --path . --capture-map-media stormkeep --capture-out _scratch/media [--capture-preview] [--capture-minimap]
```

With neither flag it takes both. Exit codes: `0` done, `1` failed, `3` no such map, `4` no display (`--headless`
cannot draw; everything before the drawing has been checked by then).

### What is in the pictures

Only the world: no players, weapons, HUD, items, weather or water reflections. Walls that belong to other game modes
are left out, as in a deathmatch. The sky, fog and glow of the preview are the match's own.

Only maps with a compiled `.bsp` below `data/` are found.

## Cameras

```json
{
  "version": 1,
  "map": "xoylent",
  "generated": true,
  "cameras": [
    {
      "id": "mega-health",
      "label": "Mega health",
      "origin": [1439, -1200, 379],
      "angles": [10, 142, 0],
      "fov": 90,
      "action_weight": 2,
      "hero_preview": true,
      "tags": ["mega", "jumppad", "weapon"]
    }
  ]
}
```

- `origin` is the eye, in map units. `angles` are pitch, yaw, roll; a positive pitch looks down.
- `fov` may be left out (90, measured like the `fov` cvar).
- `action_weight` decides between cameras while nobody is playing: higher is preferred.
- `hero_preview` marks the one the preview is taken from.
- `generated` says that no person has edited the file. `--cameras-only` replaces such files and leaves the others alone,
  unless `--force` is given.

A file in your user folder (`~/XonData/maps/cameras/<map>.json`) stands before the shipped one.

### Choosing them in the game

Spectate, fly to a good spot, open the console:

| Command | Does |
|---|---|
| `map_camera_save [label] [hero]` | Saves this view to your user folder. The same label again moves it. `hero` makes it the preview shot. While a camera is showing, saves that camera (`map_camera_save hero` marks it) |
| `map_camera_next [id]` | Goes to the next camera, or to a named one |
| `map_camera_list` | Lists them; `>` marks the current one |

The first save writes the generated cameras to the file too. To ship the result, copy the file into
`data/core.pk3dir/maps/cameras/` and take the preview again.

### How they are found

`MapCameraGenerator` (`src/VortexArena.Engine/MapCameras/`) looks for places where much happens: mega items, flags, jump
pads, weapons and spawn points close together, and the middle of the floor players can reach. Around each it tries
raised viewpoints, and judges the picture from each by casting rays: how much of interest is in it, how deep it is, how
much floor it shows. A camera needs open space around it. Views with a wall in the middle or the undrawn outside of the
map in sight are only used when a map does not give four better ones. The map maker's own `info_player_intermission`
points take part, with a small advantage. The result is four to six cameras that show different parts of the map, and it
is the same every time.

After a map's geometry changes, run `--cameras-only --map <map>` again.

## The view behind the join menu

Until you join, and whenever you stop watching a player, the view goes to one of the map's cameras and drifts slowly.
Every `cl_lobby_cam_interval` seconds (default 14; `0` keeps the camera; also under **Settings → Game → View**) it changes to another
one through a short fade. It prefers the camera that sees the most going on: players in the picture, near, moving and
close to each other. The same camera never comes twice running.

Any movement key hands the view over to you, to fly from there. Watching a player and leaving again brings the cameras
back. When a camera is near the player you leave, the view flies over to it; otherwise it fades.

The cameras stay off on dedicated servers, in replays, benchmarks and the editor, with `--observe`, and during the
intermission.

Code: `LobbyCameraDirector` (which camera, when; tested without the engine) and `game/net/NetGame.LobbyCam.cs`. Its cost per
frame is the profiler scope `lobby.cam`.

## The minimap's geometry

The picture is taken with an orthographic camera (no perspective) that looks down, 15° off vertical so that walls
show their south faces. North (+Y) is up, east (+X) is right. Because of the tilt a high place appears a little further
north than the floor below it. The radar allows for that, which is why every minimap needs its `.json`:

- `u_from_xyz1`, `v_from_xyz1` — the exact place of a world point in the picture: multiply `[x, y, z, 1]` by each row and
  add up. `(0, 0)` is the top left corner and `(1, 1)` the bottom right.
- `center`, `ortho_size`, `tilt_degrees` — the same as a camera.
- `world_mins`, `world_maxs`, `floor_z`, `ceiling_z` — the space players can be in. `reference_z` is the usual floor
  height, used for the picture itself.

Roofs are removed triangle by triangle: `PlayableSpace` walks the map from its spawn points, and `RoofSlicer` takes away
what lies more than a room's height above the highest floor reachable at that place. So a tall room next to a low one
keeps its walls while both lose their ceilings.

## Where pictures are looked for

`MapPreviewPaths` (`src/VortexArena.Common/Menu/`) holds the order, best first: `maps/previews/<map>`,
`maps/previews/<map>_preview`, `maps/<map>_preview`, then the names Xonotic maps ship with, `maps/<map>` and
`levelshots/<map>`. A map pack can ship its own preview under any of these. Minimaps: `maps/minimaps/<map>_minimap`,
then `maps/<map>_minimap`.
