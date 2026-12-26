# Stormkeep warpzone turn · December 13, 2026

The prior Windows export carried the earlier warpzone fixes. Its assembly version named
`5962d94d`, but the debug symbols matched the source checksums of all 17 game and library
files changed in `e0d43410`. A diagonal run with a 165°/s turn still blurred the far wall
and produced a long frame just after crossing.

## What changed

The old camera looked straight out of the exit. During a turn it could spread a 3072 × 3072
image across nearly 180°, leaving little detail where the player was looking. The renderer
now clips the opening against the current view. When close enough inside the opening, it
rotates the player's view through the portal and matches the screen pixel grid at the chosen
render scale. Distant and off-axis views keep the plane clip and adaptive sizing.

The renderer prepares the reverse texture on approach and supplies visible exit rooms
before visibility culling. The ripple follows the map's scrolling normal texture and fades
at the rim and over the last 24 units of travel. Water reflection and refraction samples
stay inside their textures. The Normal preset enables reflective water.

## Local Windows release measurements

The timing runs used 1920 × 1080, the threaded server, vertical sync off, and no image
readback. Each value is the longest frame in the 16 frames from seven before the eye
crossed through eight after. The 240 fps runs used a longer input sequence.

| Frame rate cap | Previous release | Revised runs |
| --- | ---: | ---: |
| 144 fps | 18.38 ms | 6.97, 6.95, 6.97 ms |
| 240 fps | 16.07 ms | 9.57, 4.64, 4.17 ms |

The 240 fps outlier did not repeat. These short runs cannot guarantee a frame rate.
The stock engine also logged render-thread warnings at shutdown in both builds.

Separate fixed-step image checks measured the average brightness difference between
neighboring pixels in the hallway. Detail dropped to 2.76 just before the old crossing.
The revised crossing scored 12.42 there and 11.64 in the next frame. The earlier capture
failed the new detail check. The revised turn and reverse crossing passed the movement,
aim and image checks. No dark flash was visible in the sampled corner. The old capture
also did not reliably reproduce that flash, so the visibility change still needs playtesting.

With distortion enabled, pixels inside the portal changed while the sampled outside wall
stayed identical to the zero-distortion control. Atelier rendered two reflection planes.
These samples cover only the tested views and maps.

## Repeat the image check

Use the Windows release export from the repository root with Stormkeep, shared assets
and Python with Pillow installed. Close any other game client first. This check uses
fixed simulation steps and saves images, so use separate runs for performance measurements.

```powershell
$dir = New-Item -ItemType Directory -Path (Join-Path $env:TEMP ([guid]::NewGuid().ToString()))
$env:VORTEX_TRACE_FRAMES = (New-Item -ItemType Directory -Path "$dir/frames").FullName
try {
    & .\vx.cmd run --windowed --resolution 1920x1080 --fixed-fps 72 --cvar cl_welcome 0 --cvar cl_autopause 0 --cvar sv_threaded 0 --cvar chase_active 0 --cvar cl_movement_perframe 1 --camera-trace "$PWD/tools/warpzone-stormkeep-turn.json" "$dir/trace.json"
    python tools/verify-warpzone-trace.py "$dir/trace.json" --turn --frames "$dir/frames"
} finally {
    Remove-Item Env:VORTEX_TRACE_FRAMES
}
```
