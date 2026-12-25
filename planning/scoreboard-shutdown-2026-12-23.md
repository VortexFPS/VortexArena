# Scoreboard shutdown comparison on Windows, 2026-12-23

A previous 20-player Debug run saved its final frame, logged the asset and audio
worker joins, then exited with shell status 139. The corresponding Windows
application event recorded an access violation (`0xc0000005`) in the Godot
process. The event had no stack frames to identify the failing code.

## Repeated runs

| Windows build | Scoreboard hidden, exits with code 0 | Scoreboard shown, exits with code 0 | Render-thread finalization errors |
| --- | ---: | ---: | ---: |
| Stock Godot 4.6.3 .NET editor, Debug | 3/3 | 3/3 | 6/6 |
| Local release using vortex3 | 2/2 | 2/2 | 4/4 |
| Rebuilt release using the pinned vortex5 | 2/2 | 2/2 | 0/4 |

The sample did not reproduce the crash in either group. It cannot establish
the cause or exclude a rare scoreboard fault. The original log ended before
the finalization message seen on successful Debug exits.

The old Windows template matched the vortex3 file hash from `9ce07c55`.
Running `python tools/data/fetch-engine-template.py --only windows` restored
the file specified by `tools/engine-patches/engine.lock.json`. The new export
no longer logged the render-thread error. This matches the behavior documented
for the [engine ownership patch](../tools/engine-patches/README.md).
Intermittent surface material index errors occurred during matches in both
groups. They are separate observations with no established link to the crash.

## How to repeat

Use a fresh `VORTEX_USERDIR` per run, dummy audio, 1280×720, the default
render thread, and a 60-second quit fallback. Host Stormkeep deathmatch with
19 bots. Set `g_forced_respawn 1`, `sv_public 0`, `sv_autopause 0`,
`cl_autodemo 0` and `cl_menu_stage_quality 0`. Alternate the execution order
between pairs. Pass this sequence as one `--menu-script` argument, choosing
unique writable paths for each run.

```text
wait 6; shot load.png; wait 19; shot late.png; wait 155; run join; wait 180; run defer 0 +showscores; hold Tab; wait 145; shot first.png; wait 480; shot final.png; release Tab
```

For the hidden condition replace `run defer 0 +showscores; hold Tab` with
`run defer 0 -showscores; release Tab`. Check the last frame for the roster
and record the process exit code separately from logged errors. Both groups
release Tab before automatic exit, matching the original reproduction.
If the failure returns, a native crash dump with symbols would identify the
faulting call path.
