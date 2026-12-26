# Continuous trim in motion

**Straight sections can use half as many wall triangles while preserving the tested corners.** The largest remaining readability problem in this study is a small figure at the head of the stairs on Stormkeep. The skin stays in the lab. Carry the strip simplifier into a future trial on the existing wall mounts behind an explicit option. Keep the original mount keys, masks, winding references, reserved border footprints and stair guides. Simplify after layout, separately within each run and draw material.

## Try the map in game

Use a dedicated worktree, the project's .NET SDK, Python 3.10 or later, and Godot 4.6.3 .NET. See [Running Vortex Arena](../../docs/RUNNING.md) for the local engine and game data requirements. The example assumes the main checkout has a complete `data` directory including all eight pinned archives. Substitute the real location on your machine. Use the console executable on Windows.

From the prototype worktree root in PowerShell, prepare once and play as often as needed.

```powershell
$main = 'C:\Users\Bryan\Projects\Xonotic\VortexArena'
$data = Join-Path $main 'data'
. ./tools/lib/Find-Godot.ps1
$engine = Find-Godot -Root $main
python -B tools/FacadeLab/tour.py prepare --data "$data"
python -B tools/FacadeLab/tour.py play --data "$data" --godot "$engine" --map finalrage --style tide --compatibility
```

* **Ctrl+J** cycles Tide, Basalt, Porcelain and stock in place. Follow the same line along the foot of the wall, through the incline and around the landing. Stock shows the original compiled map with its own materials. The [tested solver comparison](JOINS.md) is a different control.
* **Ctrl+K** changes levels using the game's own map change and keeps the finish. The route goes from Final Rage through Runningman, Solarium, Fuse, Catharsis, Afterslime, Atelier and Stormkeep, then back to Final Rage. The hint names the destination. The game console also accepts `map solarium` or another prepared name.
* **Ctrl+H** toggles the hint. Use normal game controls to move. Close the console and chat and resume play before using shortcuts.

The game starts a zero-bot local listen match, with a maximum of one player requested. It uses UDP 26953 and LAN discovery on 26954 by default. `--port` can select a free pair. The launcher requests no master query, sets a worktree-local user directory and uses safe rendering threads. It turns off the welcome dialog and Debug graph for the preview. Close the game before starting another client. Follow the project’s shared-client and computer-use agreements for agent runs.

`prepare` generates the study meshes under `_scratch/facade-tour` and uses [an explicit Debug-only build target](Play/FacadeTour.targets) to include the tour. The normal game project, maps, network code and production decoration solver are unchanged. An ordinary Debug rebuild replaces this assembly. Re-run `prepare` if the build stamp changes. The launcher rejects stale builds and incomplete map lists. The [game adapter](Play/NetGame.Tour.cs) checks the loaded map digest and three streams before hiding the original world cells. A bad export leaves stock visible. Never point it at an untrusted directory. The local shader is executable material code.

Only static world cells are replaced visually. The game retains the original collision, player, pickups, moving objects, portals, sky and camera. Faces inside the recessed skin can still be solid at the old plane. The stock cell culler stays attached to stock geometry. Each preview style is one large mesh, with no per-cell visibility or lightmap baking. All three are loaded together for instant switching. This is expensive on large maps. The exported triangle streams alone occupy about 643 MiB for all eight. The largest set is Afterslime at about 171 MiB before decoding. Use a cell-based cache and load only the selected style before considering this for normal play.

## In-game checks

![Game captures from a single client on two maps in OpenGL](evidence/tour.jpg)

I ran Godot 4.6.3 .NET on Linux with a temporary Xvfb display and software rendering. Both OpenGL and Vulkan Forward+ completed the style loop, restored Tide, changed from Final Rage to Runningman in the same client, spawned the player, repeated the loop and exited successfully. I reviewed 16 frames, eight per renderer. The first map used the study's stairs position and aim with the game's field of view. The second used the real spawn camera. Scene animation and player spawns can vary. I drove the same style and map functions as the shortcuts. I did not send keyboard input or play the other six levels in the client.

An early OpenGL run failed on the separate render thread. An earlier Vulkan attempt ended before capture. The launcher now requests safe threads. Early frames also exposed a nearly black stairwell and a welcome dialog covering the second map. A directional fill on the preview skin compensates for missing baked light. The OpenGL version lifts the midtones further. The corrected OpenGL frames show the foot of each side wall continuing through both changes of slope. Basalt still loses some riser contrast. Forward+ ran successfully but remained darker indoors, so I chose OpenGL for the hands-on preview. The stock map also differs significantly in brightness between the renderers. These captures do not predict Desktop performance or colour.

For a repeat on Linux, first reserve the single client slot, check the host and obtain capture approval. Use a new shot directory each time. Omit `--compatibility` to repeat in Forward+ after the first process exits. For interactive play omit `--smoke` and `--shots` and use the normal local display.

```bash
main=/path/to/VortexArena
. tools/lib/find-godot.sh
engine=$(find_godot "$main")
python3 -B tools/FacadeLab/tour.py prepare --data "$main/data"
if pgrep -fl '[V]ortexArena.x86|[G]odot_v|[d]arkplaces|/\.godot-bin/[g]odot' || pgrep -ax godot; then exit 1; fi
xvfb-run -a -s '-screen 0 960x540x24' python3 -B tools/FacadeLab/tour.py play \
  --data "$main/data" --godot "$engine" --map finalrage --style tide \
  --compatibility --smoke --shots _scratch/facade-shots-gl
```

The smoke test checks that exactly one style is visible at each step. It requires both completion markers and a successful level change, rejects engine errors and times out after eight minutes. With captures enabled it requires eight distinct PNGs. Review the frames as well. An overlay can hide the world while every visibility flag is correct.

## What the geometry check establishes

[The previous eight-map study](JOINS.md) compared the full skin with the solver at `f73636d4e4243068e9cc3a10b1928350b5675f1f`. The comparison here isolates simplification. Its dense control is the joined skin at `c5660d3a519c79ac0704b85807e46259e751a7d8`. The 24 dense streams match the archived hashes. Seed **47**, the input archives, paving, original walls and camera poses stay fixed.

[The builder](Casing.cs) merges successive quads when both ends of the strip translate forward on one line with the same cross section and paint. A change in rise, profile, direction, material or protected boundary ends the merge. The original endpoint positions survive. Within a run only, identical positions can share an index when normal, tint, emission and texture coordinates also agree. The builder checks the actual directed triangle edges at both ends after simplification. The old `--joins` mode remains available.

| Eight maps per finish | Dense wall triangles | Simplified | Indexed wall vertices | Wall construction, dense → simplified |
|---|---:|---:|---:|---:|
| Tide | 2,972,473 | 1,505,851 | 2,972,476 | 1.47 → 2.51 s |
| Basalt | 3,301,583 | 1,523,283 | 3,076,944 | 1.34 → 2.01 s |
| Porcelain | 2,799,413 | 1,458,219 | 2,931,711 | 0.74 → 1.22 s |
| Total | 9,073,469 | 4,487,353 | 8,981,131 | 3.55 → 5.73 s |

Wall triangles fell **50.5%** and wall vertices **67.0%** from the original three vertices per triangle. Wall construction took longer in these single runs on a shared Linux host. Times exclude planning, paving, export, loading and rendering. The diagnostic stream expands triangles again. The game reindexes each upload in groups of 65,535 input vertices. No frame-rate improvement is established.

* All 8,360 pairs of upper or lower bands per finish retained their shared edges. The checks include changes in headroom, mitres, reversals, tapers, separate returns, area by pigment, hard normals and texture coordinates. Unsupported or ambiguous turns keep their previous terminations.
* All eight collision hashes matched. No sampled clear sightline shortened in 2,508 tests per finish. All 24 simplified streams matched an independent export byte for byte.
* Across 39 static cameras and three finishes, the software rasterizer found zero pixels with changed coverage, a change in depth greater than 0.1 map units or changed base RGB. That is 42,120,000 samples at 800 × 450. Coverage uses double-precision ray and edge tests to avoid errors from projecting long strips through the near plane. These comparisons exclude shader lighting and subpixel differences. They cannot prove a watertight level.

## Where a player might be hard to see

![Four samples from the synchronized camera paths](evidence/motion.jpg)

[Motion](Motion.cs) starts from the archived stairs on all eight maps, plus the Runningman soffit, Fuse doorway, Atelier deck and Solarium and Catharsis corners. The planner sweeps a standing player box down to a floor and fits a stationary, 69-unit orange and charcoal marker. It checks a three-unit camera box along a straight strafe with 48 units of advance. The camera retargets slightly as it moves. The 13 evenly spaced eye and aim positions on each path are stored in [the record](evidence/motion.json).

[The silhouette test](MotionReview.cs) independently depth-tests the figure against both meshes. **No silhouette pixel changed** in the 169 poses across three finishes. The visibility score is the fraction of the projected figure that survives. The edge score compares each visible outer pixel of the figure to the background directly behind it, using the absolute difference of RGB weighted by 0.2126, 0.7152 and 0.0722. The frame score is the middle sorted value. Occluders cutting across the figure do not count as outline. The scale runs from 0 to 1. It is a diagnostic for this palette and illustrative lighting, with no pass threshold for human recognition.

| Finish | Median of 169 frame scores | Lowest score, Stormkeep stairs frame 3 |
|---|---:|---:|
| Tide | 0.280 | 0.116 |
| Basalt | 0.208 | 0.098 |
| Porcelain | 0.361 | 0.129 |

At Stormkeep the dark legs blend with the tread edges. Basalt's copper also competes with the orange torso. On Runningman, the wall hides about a quarter of the figure at the first low-ceiling frame in both versions. On Atelier the figure is easy to pick out, but the bright horizontal lines behind the shoulders pull attention. The short pier on Solarium retains its continuous lower stripe as the view moves past it.

The marker has no animation or team colours. A standing box can catch a tread or ledge with part of the foot over empty space. A camera sweep is smaller than a player hull. The path player shows sampled stills with a shared scrubber. Playback speed has no relationship to game performance. For a gameplay decision I would check real moving models first on Stormkeep and Runningman and keep the upper landing quieter than the floor edge.

## Reproduce the offline checks

Run from the repository root in Bash with a clean output directory, the .NET SDK and Python 3.10+. Building the optional HTML player also needs ImageMagick. Allow roughly 3 GiB for two exports, the dense control and the full-resolution frames. No game client is used here.

```bash
set -eu
export DOTNET_ROLL_FORWARD=Major
lab=tools/FacadeLab
packs=/path/to/VortexArena/data/maps
out=$(mktemp -d "${TMPDIR:-.}/motion.XXXXXX")
dll="$lab/bin/Release/net8.0/FacadeLab.dll"
dotnet build "$lab" -c Release
for map in finalrage fuse runningman catharsis afterslime atelier stormkeep solarium; do
  dir="$out/first/$map"
  dotnet "$dll" --joins "$packs" "$dir/reference" "$map"
  dotnet "$dll" --tour "$packs" "$dir" "$map"
  dotnet "$dll" --motion "$packs" "$dir" "$map"
  dotnet "$dll" --tour "$packs" "$out/repeat/$map" "$map"
done
python3 -B "$lab/check_motion.py" "$out/first" "$out/repeat" --record "$out/results.json"
python3 -B "$lab/motion.py" "$out/first" "$out/motion.html"
```

Open the HTML file locally. Pick a path and use **Play**, the shared scrubber or a lowest-contrast shortcut. All 169 three-panel strips are embedded at 640 × 360 per panel. The scores precede compression. The record includes variable wall-clock timings. Compare hashes and geometry on like runtimes and architectures.
