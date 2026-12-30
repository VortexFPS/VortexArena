#!/usr/bin/env bash
# perf-smoke — the pre-merge perf regression check (bash twin of perf-smoke.ps1; docs/PERF-DEBUGGING.md).
#
#   tools/perf-smoke.sh              # headless benches only (~1 min, no window)
#   tools/perf-smoke.sh --live       # + a 30s release-export capture diffed vs the checked-in baseline
#   tools/perf-smoke.sh --heavy      # + 40s 10-bot release captures on space-elevator (CTF, portals on)
#                                    #   and solarium (DM, water reflections on)
#
# 1) Runs the budget-asserting headless benches (ServerTickPerfBench fails on a >4-5x tick regression).
# 2) With --live: a 30s catharsis+bots capture via perf-run.sh, diffed against
#    tools/perf-baselines/catharsis-release.json when that baseline exists.
# 3) With --heavy: 40s 10-bot captures via perf-run.sh on the two heaviest rendering stress maps
#    (space-elevator CTF with warpzone portals + jump pads, and solarium DM with multi-pool reflective water),
#    diffed against tools/perf-baselines/<map>-release.json when present on a matching platform.
#
# WHY THIS EXISTS. CLAUDE.md makes running perf-smoke a house rule for perf-relevant changes, and until now
# the only implementation was PowerShell — so on macOS or Linux the rule was impossible to follow, which is
# the kind of rule that teaches people to ignore rules. The headless half is the portable half: the bench is
# an ordinary test and asserts the same budgets everywhere.
#
# THE --live / --heavy HALF IS PLATFORM-SENSITIVE, and deliberately loud about it. tools/perf-baselines/<map>-release.json
# was captured on the Windows/RTX 3080 dev box, while Linux baselines live under tools/perf-baselines/linux/<map>-release.json.
# On Linux, perf-smoke automatically diffs against tools/perf-baselines/linux/<map>-release.json when present; on other
# non-Windows hosts (or when no matching Linux baseline exists) it reports without diffing unless
# PERF_ALLOW_CROSS_PLATFORM_BASELINE=1 says otherwise.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LIVE=0
HEAVY=0
for arg in "$@"; do
    case "$arg" in
        --live)    LIVE=1 ;;
        --heavy)   HEAVY=1 ;;
        --help|-h) grep '^#' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "perf-smoke.sh: unknown option '$arg' (try --help)" >&2; exit 1 ;;
    esac
done

echo "=== perf-smoke: headless benches (budget-asserting) ==="
if ! VA_PERF_REQUIRE_MAP=1 dotnet test "$ROOT/tests/VortexArena.Tests/VortexArena.Tests.csproj" \
        --filter "ServerTickPerfBench" -l "console;verbosity=detailed" --nologo; then
    echo "perf-smoke FAILED — see output above (missing atelier map or server-tick budget regression)" >&2
    exit 1
fi

run_live_capture() {
    local preset="$1" label="$2" secs="$3" map_name="$4"
    local uname_s
    uname_s="$(uname -s)"
    local is_windows=false
    case "$uname_s" in MINGW*|MSYS*|CYGWIN*|Windows_NT) is_windows=true ;; esac

    local baseline="$ROOT/tools/perf-baselines/${map_name}-release.json"
    local linux_baseline="$ROOT/tools/perf-baselines/linux/${map_name}-release.json"
    local base_env=""
    if [ "$uname_s" = "Linux" ] && [ -f "$linux_baseline" ]; then
        base_env="$linux_baseline"
    elif [ ! -f "$baseline" ]; then
        local hint_path="${baseline#"$ROOT/"}"
        [ "$uname_s" = "Linux" ] && hint_path="${linux_baseline#"$ROOT/"}"
        echo "(no baseline at ${hint_path} — copy _scratch/perf_${label}.json there on a known-good build to enable diffs)"
    elif $is_windows || [ "${PERF_ALLOW_CROSS_PLATFORM_BASELINE:-0}" = "1" ]; then
        base_env="$baseline"
    else
        echo "(a baseline exists at ${baseline#"$ROOT/"}, but it is the Windows/RTX 3080 dev box's — NOT diffing"
        echo " against it from ${uname_s}. For a real before/after here, record ${linux_baseline#"$ROOT/"} or"
        echo " capture both arms locally with tools/perf-run.sh. Override with PERF_ALLOW_CROSS_PLATFORM_BASELINE=1 if the machines match.)"
    fi

    PERF_MAP="$map_name" PERF_PRESET="$preset" PERF_BASELINE="$base_env" bash "$ROOT/tools/perf-run.sh" "$label" "$secs"
}

if [ "$LIVE" -eq 1 ]; then
    echo "=== perf-smoke: live release capture ==="
    preset_default_map="catharsis"
    case "${PERF_PRESET:-}" in
        ""|catharsis)   preset_default_map="catharsis" ;;
        stormkeep)      preset_default_map="stormkeep" ;;
        space-elevator) preset_default_map="space-elevator" ;;
        solarium)       preset_default_map="solarium" ;;
        *)              preset_default_map="${PERF_PRESET}" ;;
    esac
    live_map="${PERF_MAP:-$preset_default_map}"
    run_live_capture "${PERF_PRESET:-$live_map}" smoke 30 "$live_map"
fi

if [ "$HEAVY" -eq 1 ]; then
    echo "=== perf-smoke: heavy-map 10-bot captures (space-elevator + solarium) ==="
    run_live_capture space-elevator smoke_space_elevator 40 space-elevator
    run_live_capture solarium       smoke_solarium       40 solarium
fi

echo "=== perf-smoke: done ==="
