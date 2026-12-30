#!/usr/bin/env bash
# perf-run — one-command perf capture + report (bash twin of perf-run.ps1; see docs/PERF-DEBUGGING.md).
# Usage: perf-run.sh <label> <secs> [extra --cvar flags...]
#   perf-run.sh baseline 35
#   perf-run.sh pvs_off  35 --cvar r_pvs_cull 0
#   PERF_PRESET=space-elevator perf-run.sh se 40
#   PERF_PRESET=solarium       perf-run.sh sol 40
# Env: PERF_PRESET (catharsis | stormkeep | space-elevator | solarium — fills map/gametype/bots/feature cvars),
# PERF_MAP (default catharsis), PERF_GAMETYPE (default dm), PERF_BOTS (default 6),
# PERF_DEBUG=1 (Godot console binary on the project instead of the release export — NOT release-representative),
# PERF_USERDIR (capture profile dir; default _scratch/perf-userdir, "real" = the daily ~/XonData),
# PERF_BASELINE (path to a perf_*.json to --diff against; the twin of perf-run.ps1's -Baseline).
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
. "$ROOT/tools/lib/run-timeout.sh"   # portable `timeout` (absent on macOS)
. "$ROOT/tools/lib/game-processes.sh"
LABEL="${1:-run}"; SECS="${2:-35}"; shift 2 || true

# Named presets bundle the map, gametype, bot count, and rendering feature cvars that stress that map.
# Explicit PERF_MAP / PERF_GAMETYPE / PERF_BOTS env overrides win over the preset defaults.
PRESET_MAP="catharsis"
PRESET_GAMETYPE="dm"
PRESET_BOTS="6"
PRESET_CVARS=()
case "${PERF_PRESET:-}" in
    ""|catharsis)
        PRESET_MAP="catharsis"; PRESET_GAMETYPE="dm"; PRESET_BOTS="6" ;;
    stormkeep)
        PRESET_MAP="stormkeep"; PRESET_GAMETYPE="dm"; PRESET_BOTS="6" ;;
    space-elevator)
        # Heavy open-space CTF map with 4 warpzones, 22 jump pads, and additive lighting.
        PRESET_MAP="space-elevator"; PRESET_GAMETYPE="ctf"; PRESET_BOTS="10"
        PRESET_CVARS=(--cvar cl_portal_render 1 --cvar cl_warpzone_fade 1) ;;
    solarium)
        # Heavy multi-pool reflective water map with breakable barrels and dense static prop instancing.
        PRESET_MAP="solarium"; PRESET_GAMETYPE="dm"; PRESET_BOTS="10"
        PRESET_CVARS=(--cvar r_water 1) ;;
    *)
        echo "!!! unknown PERF_PRESET '${PERF_PRESET}' (expected: catharsis, stormkeep, space-elevator, solarium)" >&2
        exit 1 ;;
esac

MAP="${PERF_MAP:-$PRESET_MAP}"
GAMETYPE="${PERF_GAMETYPE:-$PRESET_GAMETYPE}"
BOTS="${PERF_BOTS:-$PRESET_BOTS}"

mkdir -p "$ROOT/_scratch"

# Preflight: refuse to capture a missing map (the engine silently falls back to a flat floor).
if [ ! -f "$ROOT/data/maps/${MAP}.pk3" ] && ! ls "$ROOT"/data/*.pk3dir/maps/"${MAP}.bsp" >/dev/null 2>&1; then
    echo "!!! map '$MAP' not found in this checkout (no data/maps/${MAP}.pk3 or data/*.pk3dir/maps/${MAP}.bsp)." >&2
    echo "    run ./vx setup, or sync data/maps from the main checkout." >&2
    exit 1
fi

# Isolated capture profile (VORTEX_USERDIR, honored by UserPaths.cs) — captures used to mutate the
# real ~/XonData/config.cfg and inherit whatever the last playtest left configured.
USERDIR="${PERF_USERDIR:-$ROOT/_scratch/perf-userdir}"
if [ "$USERDIR" = "real" ]; then
    unset VORTEX_USERDIR
    LOGDIR="$HOME/XonData/logs"
else
    mkdir -p "$USERDIR"
    export VORTEX_USERDIR="$(cd "$USERDIR" && pwd -W 2>/dev/null || pwd)"
    LOGDIR="$USERDIR/logs"
fi

if [ "${PERF_DEBUG:-0}" = "1" ]; then
    # Debug capture runs the project through the editor binary rather than an export.
    . "$ROOT/tools/lib/find-godot.sh"
    EXE="$(find_godot "$ROOT")" || { godot_not_found "$ROOT"; exit 1; }
    EXTRA_ARGS=(--path "$ROOT")
else
    # The export for THIS platform. Hardcoding the Windows path made every non-Windows capture impossible;
    # the presets and their output names are export_presets.cfg's, mirrored in tools/package.sh.
    case "$(uname -s)" in
        Darwin) PRESET="macos-client"; EXE="$ROOT/dist/macos-client/VortexArena.app/Contents/MacOS/VortexArena" ;;
        Linux)  PRESET="linux-client"; EXE="$ROOT/dist/linux-client/VortexArena.x86_64" ;;
        *)      PRESET="windows-client"; EXE="$ROOT/dist/windows-client/VortexArena.exe" ;;
    esac
    EXTRA_ARGS=()
    [ -x "$EXE" ] || { echo "!!! release export missing at $EXE — run: ./vx export --preset $PRESET   (or PERF_DEBUG=1)"; exit 1; }

    # POINT the build at the content; do not lay content out around it. The export excludes data/* from the
    # pck, so without this the binary launches, mounts NOTHING, self-quits and writes a session log full of
    # flattering numbers for a game that loaded nothing — which is precisely how the first capture of the
    # menu-warm investigation came back clean. That is still the failure being guarded against; only the
    # remedy changed (2026-08-03).
    #
    # This used to symlink/junction data/ beside the binary. `--data` (Main.cs) is the same guarantee with
    # nothing left on disk — and the link was not free: tools/package.sh writes to that exact path, so an
    # rsync --delete or rm -rf aimed there resolved straight into the committed content tree. It also does
    # not perturb the capture: --data changes path resolution at startup, not frame times.
    EXTRA_ARGS+=(--data "$ROOT/data")
fi

# A second game takes CPU and GPU time, so refuse to measure beside one. Never stop it: it may be the
# developer's own match or another session's run.
require_no_other_games || exit 1
BEFORE=$(ls -t "$LOGDIR"/*.log 2>/dev/null | head -1)
echo ">>> [$LABEL] $MAP/$GAMETYPE + $BOTS bots, ${SECS}s  extra: ${PRESET_CVARS[*]+"${PRESET_CVARS[*]}"} $*"
# Pinned capture profile (later --cvar wins, so caller flags override the pins — see perf-run.ps1
# for the rationale per pin; cl_maxfps 0 = truly uncapped since 2026-07-06, captures measure peak;
# cl_frameprofiler_rendertime 1 buys the rcpu/gpu split that the game defaults OFF, and both arms of
# an A/B pay it equally — never diff a rendertime=1 capture against a rendertime=0 one).
# PERF_SCENARIO=idle opts out of the demo (spectated-bot gameplay) scenario.
SCENARIO_ARGS=()
if [ "${PERF_SCENARIO:-demo}" = "demo" ]; then
    SCENARIO_ARGS=(--cvar cl_bench_spectate 1
                   --cvar g_weaponarena "blaster shotgun vortex mortar devastator crylink electro hagar"
                   --cvar g_forced_respawn 1
                   --cvar bot_ai_weapon_rotate 8)
fi
# On display-less Linux hosts (no DISPLAY or WAYLAND_DISPLAY), wrap in xvfb-run automatically when present.
DISPLAY_WRAP=()
if [ "$(uname -s)" = "Linux" ] && [ -z "${DISPLAY:-}" ] && [ -z "${WAYLAND_DISPLAY:-}" ] && command -v xvfb-run >/dev/null 2>&1; then
    RES="${PERF_RES:-1280x720}"
    DISPLAY_WRAP=(xvfb-run -a -s "-screen 0 ${RES}x24")
fi
# ${arr[@]+"${arr[@]}"} rather than "${arr[@]}": under `set -u`, macOS's bash 3.2 treats expanding an EMPTY
# array as an unbound variable and aborts. bash 4.4+ does not, which is why this only ever failed off the dev
# box. EXTRA_ARGS carries --path on a PERF_DEBUG run and --data on a release capture, so it is no longer
# empty either way — the guard stays regardless, since which branch fills it is not this line's business.
# Sample GPU graphics clock & P-state at 1 Hz when nvidia-smi is present so P-state downclocking is visible
# in perf-report output and baseline diffs (disable with PERF_GPU_TELEMETRY=0).
GPU_LOG="$ROOT/_scratch/perf_${LABEL}_gpu.csv"
rm -f "$GPU_LOG"
GPU_SAMPLER_PID=""
cleanup_gpu_sampler() {
    if [ -n "${GPU_SAMPLER_PID:-}" ]; then
        kill "$GPU_SAMPLER_PID" 2>/dev/null || true
        wait "$GPU_SAMPLER_PID" 2>/dev/null || true
        GPU_SAMPLER_PID=""
    fi
}
trap cleanup_gpu_sampler EXIT
if [ "${PERF_GPU_TELEMETRY:-1}" != "0" ] && command -v nvidia-smi >/dev/null 2>&1; then
    nvidia-smi -i "${PERF_GPU_INDEX:-0}" --query-gpu=clocks.current.graphics,clocks.max.graphics,pstate,utilization.gpu \
        --format=csv,noheader,nounits -l 1 > "$GPU_LOG" 2>/dev/null &
    GPU_SAMPLER_PID=$!
fi
run_with_timeout $((SECS+60)) ${DISPLAY_WRAP[@]+"${DISPLAY_WRAP[@]}"} "$EXE" ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"} --host "$MAP" --gametype "$GAMETYPE" --bots "$BOTS" \
    --cvar cl_frameprofiler 2 --cvar cl_frameprofiler_hitchms 8 \
    --cvar cl_frameprofiler_rendertime 1 \
    --cvar cl_autopause 0 --cvar cl_autodemo 0 --cvar sv_autodemo 0 --cvar cl_portal_render 0 --cvar vid_vsync 0 --cvar cl_maxfps 0 --cvar cl_maxidlefps 0 \
    ${SCENARIO_ARGS[@]+"${SCENARIO_ARGS[@]}"} \
    ${PRESET_CVARS[@]+"${PRESET_CVARS[@]}"} \
    "$@" --quit-after-seconds "$SECS" > "$ROOT/_scratch/perf_${LABEL}.out" 2>&1
cleanup_gpu_sampler
sleep 2   # session-log writer flush
NEW=$(ls -t "$LOGDIR"/*.log 2>/dev/null | head -1)
if [ "$NEW" = "${BEFORE:-}" ] || [ -z "$NEW" ]; then
    echo "!!! no new session log (boot failed?) — see _scratch/perf_${LABEL}.out"; tail -20 "$ROOT/_scratch/perf_${LABEL}.out"; exit 1
fi
if grep -q "runs on a flat floor" "$ROOT/_scratch/perf_${LABEL}.out" 2>/dev/null; then
    echo "!!! capture INVALID: engine could not mount '$MAP' (ran on a flat floor). No json written." >&2
    exit 1
fi
echo ">>> [$LABEL] session: $(basename "$NEW")"
. "$ROOT/tools/lib/find-python.sh"
PYTHON="$(find_python)" || { python_not_found; exit 1; }
# PERF_BASELINE is the .sh counterpart of perf-run.ps1's -Baseline. Its absence was drift, not design: the
# two scripts are documented as twins, and perf-smoke's --live gate has nothing to compare against without it.
REPORT_ARGS=("$NEW" --json "$ROOT/_scratch/perf_${LABEL}.json")
if [ -s "$GPU_LOG" ]; then
    REPORT_ARGS+=(--gpu-telemetry "$GPU_LOG")
fi
if [ -n "${PERF_BASELINE:-}" ]; then
    if [ -f "$PERF_BASELINE" ]; then
        REPORT_ARGS+=(--diff "$PERF_BASELINE")
    else
        echo ">>> baseline '$PERF_BASELINE' not found — reporting without a diff" >&2
    fi
fi
"$PYTHON" "$ROOT/tools/perf-report.py" "${REPORT_ARGS[@]}"
