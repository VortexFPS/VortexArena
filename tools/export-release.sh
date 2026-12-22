#!/usr/bin/env bash
# Export presets for a release, and fail when the result cannot be trusted.
#
#   tools/export-release.sh windows-client windows-dedicated
#
# `./vx export` is the everyday command: it forgives a non-zero exit code and stops an editor that hangs after a
# good export. A release must not be that forgiving. Here a preset passes only when Godot exits 0, says it wrote
# the game pack, and prints no error line. Logs are kept in _scratch/export-<preset>.log.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
. "$ROOT/tools/lib/find-godot.sh"
. "$ROOT/tools/lib/run-timeout.sh"
GODOT="$(find_godot "$ROOT")" || { godot_not_found "$ROOT"; exit 1; }
LIMIT=1200   # seconds per preset; a normal export takes about one minute

out_for() { case "$1" in
    windows-client)    echo "VortexArena.exe" ;;
    windows-dedicated) echo "vortexarena-dedicated.exe" ;;
    linux-client)      echo "VortexArena.x86_64" ;;
    linux-dedicated)   echo "vortexarena-dedicated.x86_64" ;;
    linux-dedicated-arm64) echo "vortexarena-dedicated.arm64" ;;
    macos-client)      echo "VortexArena.app" ;;
    *) echo "export-release: unknown preset '$1'" >&2; return 1 ;;
esac; }

[ $# -gt 0 ] || { echo "usage: tools/export-release.sh PRESET..." >&2; exit 2; }
mkdir -p "$ROOT/_scratch"

for preset in "$@"; do
    name="$(out_for "$preset")"
    dir="$ROOT/dist/$preset"
    log="$ROOT/_scratch/export-$preset.log"
    # `vx export` leaves a link to the repository's data/ here. Remove the link itself, never what it points to.
    if [ -L "$dir/data" ]; then rm -f "$dir/data"; fi
    rm -rf "$dir"
    mkdir -p "$dir"

    echo "==> exporting $preset"
    rc=0
    run_with_timeout "$LIMIT" "$GODOT" --headless --path "$ROOT" --export-release "$preset" "$dir/$name" \
        > "$log.raw" 2>&1 || rc=$?
    sed $'s/\x1b\\[[0-9;]*m//g' "$log.raw" > "$log"
    rm -f "$log.raw"

    why=""
    errors="$(grep -E '^[[:space:]]*(USER |SCRIPT )?ERROR:|Program crashed' "$log" || true)"
    if [ "$rc" -ne 0 ]; then why="Godot exited with code $rc"
    elif ! grep -q 'DONE.*savepack' "$log"; then why="Godot never finished writing the game pack"
    elif [ -n "$errors" ]; then why="Godot reported errors"
    elif [ ! -e "$dir/$name" ]; then why="there is no $name"
    fi
    if [ -n "$why" ]; then
        echo "ERROR: $preset: $why" >&2
        [ -z "$errors" ] || printf '%s\n' "$errors" | head -20 >&2
        echo "--- end of $log ---" >&2
        tail -40 "$log" >&2
        exit 1
    fi
    case "$name" in *.app) "$ROOT/tools/sign-macos-app.sh" "$dir/$name" ;; esac
    echo "    wrote dist/$preset/$name"
done
