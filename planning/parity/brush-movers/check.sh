#!/usr/bin/env bash
# Exercise the real listen server, snapshot decoder and Godot scene, one map at a time.
set -euo pipefail
cd "$(dirname "$0")/../../.."
source tools/lib/find-godot.sh
GODOT="$(find_godot "$PWD")" || { godot_not_found "$PWD"; exit 1; }
all=(_hudsetup afterslime catharsis courtfun courtfun-rc darkzone erbium finalrage fuse
     glowplant go leave_em_behind runningmanctf solarium space-elevator stormkeep stormkeep-rc
     techassault warfare xoylent)
if (($# == 0)); then set -- "${all[@]}"; fi

for scenario in "$@"; do
    map=${scenario%-rc}
    mode=dm
    pos="0 0 0"
    no_batch=${VORTEX_NATIVE_NOBATCH:-0}
    check_cvars=(--cvar sv_cheats 2)
    case "$scenario" in
        courtfun|go|runningmanctf|space-elevator) mode=ctf ;;
        *-rc) mode=rc ;;
        techassault) mode=as ;;
        xoylent) pos="1210 64 200" ;;
        # The batcher deliberately hides individual gear meshes and stops writing
        # their node transforms. Inspect each prop independently for this check.
        darkzone) pos="296 -480 96"; no_batch=1 ;;
        erbium) check_cvars+=(--cvar r_world_megabatch 1) ;;
    esac
    if [[ ! -f "data/maps/$map.pk3" ]]; then
        echo "Missing $map. Run ./vx maps before this check." >&2
        exit 1
    fi
    if command -v pgrep >/dev/null && pgrep -af '(^|/)(Godot_v[^ ]*|godot|darkplaces[^ ]*) '; then
        echo "Another game job is running. Try again when it finishes." >&2
        exit 1
    fi
    # Godot can report a leaked resource after the scene passed and still exit zero.
    # Read through teardown and require Erbium to exercise real texture-array uploads.
    VORTEX_NATIVE_NOBATCH="$no_batch" "$GODOT" --headless --render-thread safe --path . --fixed-fps 72 \
        --script planning/parity/brush-movers/scene-check.gd \
        --host "$map" --port 27276 --gametype "$mode" --bots 0 --observe "$pos" \
        --cvar sv_public 0 --cvar sv_dedicated_slim 0 --cvar sv_threaded 0 \
        --cvar sv_autopause 0 --cvar cl_idle_warmup 0 --cvar cl_warm_at_boot 0 \
        "${check_cvars[@]}" -- "$scenario" 2>&1 |
        awk -v scenario="$scenario" '
            { print }
            /megaBatch=[1-9][0-9]*b/ { batched = 1 }
            /^ERROR:|^SCRIPT ERROR:|ObjectDB instances leaked|Unhandled exception/ { failed = 1 }
            END {
                if (scenario == "erbium" && !batched) {
                    print "Erbium did not build any world texture arrays."
                    failed = 1
                }
                exit failed
            }'
done
