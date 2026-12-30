# Game resolution and upscaling

In **Settings → Video**, leave **3D render scale** at **Native** for the original image.
For a lighter 3D workload try **75%** or **67%** with **FSR 1** (the default below native
on Forward+). At 1920×1080, 67% asks Godot for 1286×723 before reconstruction, roughly
45% of the native pixel count; at 3840×2160, 75% renders 2880×1620 (56% of native pixels)
while keeping 4× multisample anti-aliasing (MSAA). This doesn't reduce simulation work or
draw calls. Reconstruction also costs time.

| Console setting | Effect |
| --- | --- |
| `r_viewscale 1` | Native, no upscaler. Values from 0.5 to 1 scale each 3D dimension. Nonpositive or nonfinite values reset to native, other values clamp. |
| `r_upscaler 1` | Default below native on Forward+. FSR 1 sharpens each frame independently, keeps MSAA, adds ~0.33 ms at 4K, avoids motion trails, and adds no extra shader warmup. |
| `r_upscaler 2` | FSR 2.2 uses motion history and replaces MSAA. Useful at 1080p or low scales (50–67%) if you prefer temporal anti-aliasing, but adds ~1.52–1.75 ms of output-resolution compute at 4K (which makes 75% slower than native 4K on lean arenas), extends match shader warmup (`gpu.pso-warm`), and can leave motion trails. |
| `r_upscaler 0` | Bilinear, softer and cheapest to reconstruct. Also used for unknown modes or without a Forward+ rendering device. |

Both settings apply live in native matches and use the existing saved config.
The upscaler preference survives renderer fallback. Changing the window size
keeps the same ratio. Godot resizes the root viewport's 3D buffers, leaving the
canvas, HUD, console, menu and window size alone. The 3D first-person model shares the scaled world. Linked warpzone portal buffers
scale with the main 3D resolution under their own `cl_portal_resolution` budget,
and water buffers retain their separate budgets.
Editor matches (including playtest), the legacy client and standalone previews
keep their original render settings. Match shutdown restores the previous mode,
scale and MSAA. No polling or project-wide renderer change is involved.

## Why there is no DLSS selector

The pinned Godot 4.6.3 .NET viewport has no DLSS mode and the project has no
native integration. NVIDIA's Streamline path requires a per-adapter support query,
native device integration and synchronized color, depth and motion resources.
The SDK also has its own distribution terms, including a restriction on subjecting
the SDK to open-source terms. This GPLv3+ tree has no established distribution
arrangement for that code. No SDK binaries or vendor detection shortcuts are included.

- [Godot resolution scaling](https://docs.godotengine.org/en/4.6/tutorials/3d/resolution_scaling.html)
- [Godot 4.6.3 viewport implementation](https://github.com/godotengine/godot/blob/4.6.3-stable/servers/rendering/renderer_viewport.cpp)
- [NVIDIA Streamline DLSS guide](https://github.com/NVIDIA-RTX/Streamline/blob/main/docs/ProgrammingGuideDLSS.md)
- [NVIDIA DLSS SDK license](https://github.com/NVIDIA/DLSS/blob/main/LICENSE.txt)

## Repeat the renderer check

Use a Debug build and the pinned map packs in `data/maps/` (from `./vx maps` /
`data/maps.lock.json`; Fuse requires `fuse.pk3`, `shared.pk3`, and `space-elevator.pk3`
for `textures/map_space-elevator/hangwires`). On Linux,
with the shared machine's client slot free, run from the project root in Bash.
Each invocation starts one Godot process on a private X display. Keep the same disposable
profile for the editor check. Never use a real player profile here.
For a full OpenGL Compatibility match, `./vx run` automatically passes
`--render-thread safe` (`thread_model=1`) whenever `--rendering-method gl_compatibility`
or `--rendering-driver opengl3*` is requested. When invoking stock unpatched Godot 4.6.3
directly outside `./vx run`, pass `--render-thread safe` (or run `./vx build --no-render-thread`)
because stock Godot 4.6.3's experimental separate render thread (`driver/threads/thread_model=2`)
aborts during Compatibility loading (patched for custom release templates in
`engine-4.6.3-stable-vortex3` via `tools/engine-patches/godot-4.6.3-font-atlas-upload-race.patch`).

```bash
dotnet build VortexArena.csproj -c Debug
. tools/lib/find-godot.sh
GODOT="$(find_godot "$PWD")"
export VORTEX_NO_MASTER_QUERY=1
export VORTEX_USERDIR="$(mktemp -d "${TMPDIR:?}/render.XXXXXX")/scale-probe"
run_scale_probe() {
    if pgrep -fl 'Godot_v|darkplaces|^godot|/godot |VortexArena.x86_64'; then return 1; fi
    timeout -k 10 600 xvfb-run -a "$GODOT" --path . --audio-driver Dummy \
        --resolution 960x540 res://tools/RenderScaleProbe.tscn --map fuse --port 27542 \
        --cvar vid_width 960 --cvar vid_height 540 --cvar vid_fullscreen 0 \
        --cvar sv_autopause 0 --cvar cl_welcome 0 --cvar cl_frameprofiler 0 --cvar cl_idle_warmup 0 \
        --cvar cl_precache_all_weapons 0 --cvar gl_texturecompression 0 "$@"
}
run_scale_probe --rendering-method forward_plus --scale-static
run_scale_probe --rendering-method gl_compatibility --scale-static
run_scale_probe --rendering-method forward_plus
run_scale_probe --rendering-method forward_plus --gametype editor
```

The first two commands load the real Fuse geometry and materials at a fixed spawn
without starting a server. The black and white canvas stripes must stay exactly
one output pixel wide at both window sizes. The last two run the full match
and the editor with the saved game preference.

Check the actual driver banner and require `[scale-probe] PASS` for each run.
Forward+ checks the internal and output dimensions and active upscaler via
`RenderSceneBuffersRD` on the render thread. Compatibility checks the viewport
settings and final output only. Inspect PNGs in the disposable profile before
the next run overwrites them. The game continues animating between frames.
These checks cover rendering correctness, not frame rate.

## Local verification on Fuse

Godot 4.6.3 .NET Debug on Linux, Mesa llvmpipe. Both Debug and Release built.
All renderer probes exited 0 and printed PASS.

| Check | Observed |
| --- | --- |
| Forward+ fixed camera and match | Native 960×540. At 67% the renderer reported 643×361 with bilinear and FSR 2.2. |
| Resize with Video open | FSR 2.2 rendered 536×335 to 800×500. No invalid font handles after preserving the bitmap face during rebake. |
| Config round trip | Fresh boot defaulted to mode 1 (FSR 1, 643×361 → 960×540 on Forward+); saved non-default 0.67 and mode 2 (FSR 2.2), reverted to native on invalid input, reloaded 536×335 FSR 2.2. |
| Editor restart | Loaded saved 0.67 and mode 2 preferences, rendered 960×540 to 960×540. Switching editor HUD fonts from 1080p menu-space `DpBitmapFont` to scalable `MenuSkin.RawBodyFont`/`RawBoldFont`, scaling below 1180×640, and lifting Quick Tour above the Blocks bottom dock removed all toolbar clipping and overlap at 960×540. |
| Compatibility | Both FSR requests fell back to bilinear. Fixed view and full match now match Forward+ brightness after skipping `InverseOutputTable()` / `ForEngine` pre-encoding on `gl_compatibility` and guarding `LightmapShader`, `PlayerSkinShader`, and `dp_fb` with `#if CURRENT_RENDERER == RENDERER_COMPATIBILITY`. |
| Missing texture audit | `r_missingtextures fuse` reports `108 textures, 0 missing, 0 partial (0 of 6292 faces affected)` once `space-elevator.pk3` is present in `data/maps/`. |
| Render thread A/B | On stock Godot 4.6.3, `thread_model=2` (Separate) logs 3–4× `p_image->is_empty()` in Forward+ `_texture_2d_update` during loading, exits with the documented `finalize`/`ObjectDB` warning, and aborts (`CowData::get(0)`) on a full Compatibility match (`engine-4.6.3-stable-vortex3` patches the font-atlas upload race in custom engine builds). `thread_model=1` (Safe, enforced automatically by `./vx run` for Compatibility) runs both Forward+ and Compatibility full matches with zero errors, zero leaks, and clean exit 0. |
| Canvas | All 128 alternating one-pixel samples stayed black or white in both fixed-view runs. |

FSR 2.2 retained more ramp and grille detail than bilinear. Fine screen textures
were softer than native in the live match.

The targeted unit tests passed (112/112) with
`DOTNET_ROLL_FORWARD=Major dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj --filter "FullyQualifiedName~EditorHudH910Tests|FullyQualifiedName~LegacyColourTests|FullyQualifiedName~DarkPlacesRenderTests|FullyQualifiedName~ArchivedNamesToPersist"`
on the .NET 10 host. The standard perf smoke uses a map outside this check's
scope. No hardware speedup, motion quality or DLSS result is claimed.

## 4K and 1080p Vulkan pass profile (RTX 3080)

Why `r_upscaler` defaults to **1 (FSR 1)** instead of **2 (FSR 2.2)** on Forward+:
Godot 4.6.3's FidelityFX FSR 2.2 compute pipeline runs primarily at **output** resolution
and costs **1.52–1.75 ms** at 3840×2160 on an RTX 3080 regardless of scene complexity
(`1.753 ms` on decorated Solarium Foundry Balanced, `1.743 ms` on undecorated plain
Solarium — 41–53% of the entire GPU frame, 5.3–5.5× the ~0.33 ms cost of FSR 1 inside
`Tonemap`). Turning on FSR 2.2 also enables Godot's `MOTION_VECTORS` pass and disables
MSAA, extending `gpu.pso-warm` shader warmup from `2.1–2.5 s` to `15.1–26.9 s` on match
load.

| Scene & resolution | Native (4× MSAA) | 75% FSR 1 (4× MSAA) | 75% FSR 2.2 (MSAA off) | 67% FSR 2.2 (MSAA off) |
| --- | ---: | ---: | ---: | ---: |
| 3840×2160 Solarium Foundry Balanced (`--gpu-profile`) | 4.63 ms | 3.50–3.60 ms | 4.27 ms *(1.75 ms FSR2)* | 3.82 ms *(1.63 ms FSR2)* |
| 3840×2160 Plain Solarium (`--gpu-profile`) | 2.58 ms | 2.30 ms *(2.05 norm)* | 3.30 ms *(1.74 ms FSR2)* | — |
| 1920×1080 Solarium Foundry Balanced (`--gpu-profile`, 1755 MHz) | 3.20 ms | 2.37 ms | 2.26 ms *(0.71 ms FSR2)* | — |
| 3840×2160 Solarium Foundry Balanced (8-bot Release gameplay) | 209 fps | 267 fps | 197 fps | — |
| 3840×2160 Solarium Foundry Fast (8-bot Release gameplay) | 260 fps | 413 fps | 244 fps | — |

At 1080p, FSR 2.2's ~0.71 ms cost roughly matches the MSAA and FSR 1 savings, so it
remains selectable for players who prefer temporal anti-aliasing at lower resolutions or
50–67% scales. At 4K, FSR 1 keeps 4× hardware MSAA, preserves crisp edges without
temporal trails or extra shader warmup, and delivers full render-scale speedups.
