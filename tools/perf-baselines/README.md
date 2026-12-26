# Perf baselines

Known-good `tools/perf-report.py --json` summaries, one per (map, build-flavor), used by
`tools/perf-run.ps1 -Baseline …` and `tools/perf-smoke.ps1 -Live` to answer "is this run worse
than known-good?".

Since 2026-07-06 the capture convention is perf-run's **demo scenario** (spectate a bot
first-person, all 8 core weapons rotating, forced respawn), 90 s, 6 bots, the pinned capture
profile (see perf-run.ps1) — real traversal + gunplay, not the old stand-at-spawn idle camera
(whose steady state measured almost nothing: it never moved, so e.g. the true-aim trace cache
never missed). Diff post-load (`pl`) rows for steady-state claims; full-session rows include
load/join.

Regenerate on a known-good **release export**:

```powershell
tools\perf-run.ps1 -Label baseline -Map catharsis -Secs 90
Copy-Item _scratch\perf_baseline.json tools\perf-baselines\catharsis-release.json

# Heavy rendering stress maps (10 bots; portals enabled on space-elevator, water reflections on solarium):
tools\perf-run.ps1 -Label se  -Preset space-elevator -Secs 45
Copy-Item _scratch\perf_se.json  tools\perf-baselines\space-elevator-release.json
tools\perf-run.ps1 -Label sol -Preset solarium       -Secs 45
Copy-Item _scratch\perf_sol.json tools\perf-baselines\solarium-release.json
```

Naming: `<map>-release.json` for the reference Windows/RTX 3080 desktop baselines, and
`linux/<map>-release.json` for Linux RTX 3080 (`xvfb-run`) baselines consumed automatically by
`tools/perf-smoke.sh` on Linux.

Both `tools/perf-run.sh` and `tools/perf-run.ps1` sample GPU graphics clocks and P-states at 1 Hz
via `nvidia-smi` (when present) and store `gpu_telemetry` in the summary JSON. `tools/perf-report.py
--diff` warns when two compared runs differ by >20% in average GPU clock so dynamic P-state
downclocking on lighter workloads is never misread as a GPU regression.

Commit updates deliberately (a baseline change is a claim that the new numbers are the accepted
normal), and note the reason in the commit message.
