# Native radar and waypoint checks

The live radar now redraws throughout a match. The largest difference in either screen coordinate across the five recorded Xonotic views was **0.01954 pixels**. The separate in-world waypoint overlay has automated tests for arrow bearings, visibility and timing. The checks below cover numeric output and draw calls. They do not establish pixel-for-pixel rendering or cover every map and game mode.

## Match checks

A temporary trace counted calls to `RadarPanel.DrawPanel` in 205-frame headless Godot sessions with three bots. The test expanded the map twice, for 30 frames each time. The original panel drew at startup and on the four transitions. After the fix, the panel followed the frame loop in both views.

| Map and mode | Total draws | Expanded draws |
|---|---:|---:|
| Running Man CTF, before | 5 | 2 |
| Running Man CTF, after | 202 | 60 |
| Court Fun Onslaught, after | 202 | 60 |

After joining the match, the client ran `waypoint_here_here`, `waypoint_personal_here`, `waypoint_danger_crosshair` and `waypoint_here_follow`. Danger replaced Here. Three pings remained. The local player's own Help me marker appeared on the radar only. Running `waypoint_clear` removed the pings while retaining the objectives. On Court Fun, both fully shielded generators were present on the radar and absent from the in-world draw calls.

In both matches a click on the center of the expanded map resolved to the center of the map bounds. A click outside the panel was rejected.

## Comparison with recorded Xonotic positions

The reference is Xonotic data revision `863cd3e8456e18f577f7fe5fef857ff55ae62cc0`. The stock client and server traces are in [teamradar-inputs.zip](teamradar-inputs.zip). The [paired fixture](TEAMRADAR.md) describes the camera and map bounds.

The headless replay fed the same bounds, position and yaw to the native panel, with a 720 × 420 overview at (90, 70) and zero padding. The comparison sampled two points per frame over 60 frames. It used the panel's projection and inverse click handler. The numbers below are the largest absolute error in an individual X or Y coordinate, in pixels.

| View | Frames | Maximum error |
|---|---:|---:|
| North up, whole map | 12 | 0.00046 |
| Player up, 37° yaw, normal zoom | 10 | 0.01954 |
| Player up, whole map | 10 | 0.00355 |
| Mirrored, whole map | 10 | 0.00355 |
| Mirrored destination picker | 18 | 0.00355 |

The picker click at (527, 321) returned (−1501.6941, 819.8185, 95) in Vortex and (−1501.708496, 819.787598, 95) in the stock trace. The distance between the two results was **0.0341 world units**.

## Regression tests

Run the focused tests from the repository root.

```sh
dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj --filter 'FullyQualifiedName~RadarWaypointTests|FullyQualifiedName~OnslaughtCombatTests'
```

Native clients and servers must both use protocol 36. The waypoint payload now carries the pickup registry ID and per-viewer display flags. A separate visibility flag keeps the model of a visible opponent from also revealing them on team radar.
