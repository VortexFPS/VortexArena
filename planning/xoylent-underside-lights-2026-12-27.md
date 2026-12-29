# Rings of lights under Xoylent (2026-12-27)

**Conclusion.** The bright dots on the bottom of Xoylent are not lights, coronas or effects. They are baked into the
lightmap pictures of our own compile of the map (`xoylent.pk3`, release maps-2026.08). Xonotic 0.8.6's compile of the
same map does not have them. The game now replaces the faulty luxels (lightmap texels) as it loads those pages; the
lasting fix is to compile the map again with Xonotic's light settings.

![Left: our compile. Middle: our compile with the repair. Right: Xonotic 0.8.6.](xoylent-underside-lights-2026-12-27.png)

The picture is a software render of the lightmap pages alone, looking straight up from below the map. It was not taken
in the game.

## What was ruled out

- **Realtime lights:** the pack has no `.rtlights` file, and importing lights from the BSP is off by default.
- **Coronas:** its 125 `light` entities never spawn anything in the game.
- **Drawing order or materials:** the dots are present in `maps/xoylent/lm_0000.png`, `lm_0002.png`, `lm_0004.png`
  and `lm_0006.png` themselves.

## Where the dots come from

The rooms above are edged with lamp strips. The map compiler (q3map2) let some of their light through the floor, so
each lamp left a dot on the far side. The two compiles differ in their light flags:

| | Flags that differ |
|---|---|
| Ours (VortexFPS/VortexMaps) | `-fastallocate -nobouncestore -dirtdepth 64 -dirtscale 0.8`, no `-fast` |
| Xonotic 0.8.6 | `-fast -fastbounce -samples 4 -randomsamples -bouncegrid -bounce 8` |

Which single flag matters was not isolated. The compiler builds differ too (2.5.17n-git-b4b295d against cd7ff1a1).
Every map pack we ship was compiled with the same flags, so other maps can have the same fault. None was checked.

## The repair

- `data/core.pk3dir/maps/xoylent/lm_NNNN.lmrepair` holds replacement luxels for one page, and the SHA-256 of the page
  file it belongs to. `AssetSystem.LoadImageFromVpath` applies it (`LightmapRepair` in `src/VortexArena.Formats/Images`).
- The luxels are Xonotic's, taken at the same positions in the world by `tools/data/make-lightmap-repair.py`. Only
  surfaces that can be seen from below the map are touched. Rooms keep our compile's light.
- A page from any other compile has another SHA-256 and is used unchanged, so the files do nothing once the pack is
  rebuilt. Delete them then.

## The lasting fix

**Resolved in `maps-2026.12.4` (2026-12-29).** Recompiling with Xonotic's `-fast` light flags alone (`maps-2026.12`) did not remove the dots on `q3map2 2.5.17n-git-c00084b`; the direct cause was the default 23-unit `q3map_backsplash` on downward-angled `textures/map_xoylent/border_withlight` faces punching through the 12-unit floor slabs. Adding `q3map_backsplash 0 0` in `VortexMaps` (`sources/scripts/map_xoylent.shader`, commit `4913c4a`) and publishing `maps-2026.12.4` (CI run `52619876208`) eliminated all underside leaks (`audit-lightmap-leaks.py`: `0 CONFIRMED, 0 SUSPECT, 1 CLEAN`). `data/maps.lock.json` now pins `maps-2026.12.4` and the `data/core.pk3dir/maps/xoylent/lm_*.lmrepair` files have been removed (the general `LightmapRepair` loader remains available for future map fixes).
