# Procedural skies and weather

A map can carry two things that need no image files: a **sky** made by shaders, and **weather** that fills the
open parts of the map. Both are chosen in the map editor and saved in the map as short text.

- 67 sky presets: clouds, seas, islands, mountain ranges, deserts, volcanoes, cities, ring worlds, planets, solar
  systems and nebulas.
- 27 weather presets: rain, acid rain, snow, hail, ash, embers, fog, dust, leaves and more.
- Every preset can be changed. A changed preset is still one line of text in the map.

## In the editor

Open **Sky** in the top bar, **Sky & Weather** in Decorate, or type `editor_atmosphere sky`, `editor_atmosphere weather`
or `editor_atmosphere time` in the console. A preset can follow, with values if you like: `editor_atmosphere sky halo_day`,
`editor_atmosphere weather rain amount=0.8`.

| Tab | What it does |
|---|---|
| Sky | Pick a preset from the gallery. The settings below it change the sun, air, clouds, land, planets and stars. |
| Weather | Pick a preset. The settings change what falls, the puddles and snow, the fog, and the lightning. |
| Weather over time | A list of weathers that follow one another while the map is played. |

Point at a card to see it in the map before you choose it. Right-click a setting to return it to the preset's value.
**Save as…** keeps a look for your other maps. Undo works as it does for any other edit.

### Light and shadows in the map

A map is lit by the sky it shows: the sun or moon gives direction, colour and shadows, and the rest of the sky gives the
soft light around them. Change the sky and the map is baked again. How that looks depends on the map's lighting:

| Lighting | What the sky does |
|---|---|
| Enhanced, and decoration themes | The bake uses the sky's sun and ambient light, in the editor and in a match. |
| Original | A preview in the editor. The sun turns at once, the baked light follows with **Rebake**. |
| Q3Map2 | Nothing. That program reads the sun from the map's own sky material. |

Two controls on the Sky tab change this:

- **Lights the map**, on by default. Turn it off to keep the light of the map's own sky material, whatever sky is shown.
- **Match map shadows** does the opposite of a bake: it turns the sky's sun to where the map's own sun is, and keeps the
  map's own light. Use it for a finished map whose shadows must stay as they are.

## In the map

Four keys on `worldspawn`:

| Key | Example |
|---|---|
| `atmo_sky` | `alpine_ring` or `alpine_ring sun_el=12 cloud_cover=0.6` |
| `atmo_weather` | `rain` or `rain amount=0.8 wind=12` |
| `atmo_cycle` | `clear:120 rain:60 thunderstorm:90 fade:20` (seconds for each step, then the length of a change) |
| `atmo_light` | `map` keeps the light of the map's own sky material. Without this key the sky lights the map. |

A cycle wins over `atmo_weather`. Unknown settings are skipped, and values outside the allowed range are limited, so a
map from a newer version still loads.

### Weather that a player sets off

Place a `target_weather` and give it a `targetname`. A button or trigger that targets it changes the weather for
everybody.

| Key | Meaning |
|---|---|
| `atmo_weather` | The new weather. Empty means the map's own weather. |
| `fade_time` | Seconds the change takes. The default is 10. |
| spawnflag 1 (Toggle) | The second trigger returns to the map's own weather. |

A server admin can type `weather rain over 20`, `weather clear:120 rain:60` or `weather map` in the console of a dedicated server.
In the console of a player who hosts a match, write `sv_cmd` first: `sv_cmd weather rain over 20`.

The server decides what the weather is and sends it when it changes. Clients work out the rest from the server's
clock, so all players see the same rain start and the same lightning strike. Weather is only a picture and a sound: it
never changes movement or shots. Thick fog does make it harder to see, and a player who sets `r_weather 0`
normally sees no fog. A server that finds this unfair sets `sv_weather_fog_required 1`. Everybody then sees at least the
plain fog, also with `r_weather 0` or `r_weather_force`. It is off by default and takes effect at once.

## Settings for players

| Cvar | Values |
|---|---|
| `r_sky_quality` | 1 low, 2 medium (default), 3 high. The size of the finished sky pictures. |
| `r_weather` | 0 off, 1 low, 2 medium (default), 3 high |
| `r_weather_flashes` | 0 to 1. Brightness of lightning. Set it to 0 if flashes bother you. |
| `r_weather_sound` | 0 to 1. Loudness of rain, wind and thunder. |

| `r_weather` | What is drawn |
|---|---|
| 0 | Nothing, except plain fog on a server that requires it. The sky stays. |
| 1 | Clouds, plain fog and up to 3,000 pieces of rain or snow, which slant with the wind and stop at walls. No puddles, no snow on the ground, no footprints. |
| 2 | Adds wet ground, puddles that mirror the sky and the outlines of walls, ripples, snow cover, footprints, dry ground behind walls in wind, splashes and up to 13,000 pieces. |
| 3 | Puddles mirror everything in view. Ground fog drifts in banks. Up to 30,000 pieces. |

What the weather adds to the graphics card's time for one frame, measured on an RTX 3080 at 2560×1440 in one outdoor
spot of the map `trident`:

| Weather | Low | Medium | High |
|---|---|---|---|
| Downpour | under 0.05 ms | 0.4 ms | 1.0 ms |
| Snow | under 0.05 ms | 0.2 ms | 0.5 ms |
| Blizzard with fog | 0.2 ms | 0.3 ms | 1.2 ms |

The table is from before slanted rain and footprints. Drawn alone at 1920×1080 on the same card, outside the game, the
ground takes about 0.1 ms more than before in calm weather and 0.3 to 0.5 ms more in strong wind, because each pixel
looks back along the path of the rain. A thousand footprints take about 0.04 ms.

A slower card takes longer in proportion. To measure on another computer, use `r_frametimes 5 <file>` with the frame
limit and vsync off.

Both settings are also in the menu under Settings, Effects, and the quality presets there set them:

| Preset | Sky | Weather |
|---|---|---|
| Low | low | low |
| Medium, Normal | medium | medium |
| High | high | medium |
| Ultra, Ultimate | high | high |

`r_sky_force` and `r_weather_force` show a preset in any map on this computer only, which is handy for a quick look:
`r_sky_force halo_day; r_weather_force snow`. Set them to `""` to stop.

## How it works

**Sky.** `SkyBaker` runs the generator (`game/atmosphere/shaders/sky_*.glsl.inc`) on a background thread.
It takes nine samples per terrain pixel on shipped, Medium and High skies. Other bakes, including the
quick custom preview, take four samples. The game filters the landscape across each screen pixel when
the picture is larger than the view. Drifting clouds, twinkling stars, the sun's disc and lightning stay live.

| Sky quality | Landscape face | Cloud face | Terrain grid |
| --- | ---: | ---: | ---: |
| Shipped terrain, also used on Low | 1536² | 640² | 6144 × 3072 |
| Other shipped presets, also used on Low | 1024² | 640² | — |
| Custom preview, also used on Low | 768² | 384² | 4096 × 2048 |
| Medium | 2048² | 1280² | 6144 × 3072 |
| High | 3072² | 1792² | 8192 × 4096 |

**Forests.** On terrain, **Forest** controls the extent and density of groves. **Plant cover** must be
above zero. Elevation, slope, shorelines and the snow line affect where trees can take root.
The **Growing forest** stage builds a temporary 16 MiB lookup table of tree positions, heights and species.
The landscape stage traces trunks, individual layers of branches and shadows out to about 2.9 km.
Beyond that, it shades stands of trees together. Trees are part of the finished sky and cost no
additional geometry during play.

The editor shows the **Sky** stage and elapsed time below the toolbar. Percentages measure tiles completed
in the named stage. A change replaces pending work. After a brief pause, Medium and High refine the preview.
Low loads an unchanged preset straight from disk without generating a new sky. Higher settings take longer
to generate and use more graphics memory. `SkyCube` assembles one side per frame during upload.

Finished detailed skies are stored losslessly in the user's `skycache/` folder. The cache retains up to
24 recent `.sky` files within a 1 GiB budget. Changing the generator version invalidates previous pictures.

**Shelter.** `SkyExposure` looks down on the map's collision brushes and stores the height of the topmost surface for
each place. Everything asks that picture whether it is outdoors. This is why rain stops at a roof. A second picture
holds the underside of the roof and the floor below it, and marks open water, slime and lava, where no puddle or snow lies.

**Wind and walls.** Rain that slants is followed back towards the wind (`RainReach`): a wall or roof on that path keeps
the place dry, with a soft edge, and rain reaches a little way in under an eave or through a door. Drops, splashes and
wet ground all use it. Without wind only the place's own column counts.

**Light.** `SkyLighting` works out the lamps and the sky dome from the sky's settings alone, without its pictures, so a
server or a build machine without a graphics card gets the same result. `SkyBake` hands them to the bakes.

**What falls.** Each drop or flake is worked out from its number and the time in the vertex shader. Nothing is
simulated and nothing is sent to the graphics card per frame.

**Ground.** One pass over the screen finds where each pixel lies in the map and adds water or snow. No map material has
to know about it. Several layers of noise and the hollows of the map decide where puddles lie, so their shores are
irregular, with damp ground around them and a shallow rim. In rain they swell and shrink slowly, and not all at the same
time, and gusts ruffle them. They never leave their hollows.

**Footprints.** Players leave prints where a boot comes down: soles pressed into snow, dark ones in ash and on wet
ground, rings in a puddle. The next few steps out of a puddle are wet, also indoors. Falling snow fills prints, rain
washes them away, and the oldest go first when there are too many. Doors and lifts take no prints. Players who are nearly
invisible leave none, and neither do others whose model has no procedural legs. `WeatherGround.At` tells the game what
lies on the ground at a place. It uses the shaders' formulas, so change both together.

**Code.** Data and presets: `src/VortexArena.Common/Atmosphere/`. Drawing and the editor panel: `game/atmosphere/`.
Tests: `AtmosphereTests`, `WeatherGroundTests` and `FootprintTests`.

## Add or change a preset

Edit `src/VortexArena.Common/Atmosphere/Presets/skies.txt` or `weather.txt`. Each preset lists only the values that
differ from the defaults. The names and ranges are in `SkySchema.cs` and `WeatherSchema.cs`, and the editor builds its
sliders from the same list.

### Making the shipped pictures

After a change to a sky preset or to the generator, make its pictures again. For a change to the generator, first raise
`SkyKey.Version`. For changes confined to terrain, raise `SkyKey.TerrainVersion` and pass `terrain=1` to
update just those presets. This needs a Debug build and a graphics card.

```bash
godot --path . res://game/atmosphere/AtmosphereReview.tscn -- out=$PWD/data/core.pk3dir/gfx/atmosphere ship=1 alpine_ring fjord
```

Name presets or categories, or nothing for all of them. The first sky using a shader can take longer to compile. The test
`Shipped_pictures_match_the_presets` lists the ones that are out of date.
