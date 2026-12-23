#!/usr/bin/env bash
# Run the game for an automated check without disturbing whoever is at the computer: no sound, and a window on a
# desktop of its own, which nobody sees and which cannot take the keyboard. Arguments go to the game.
#
#   tools/quiet-run.sh --menu-script "wait 90; go settings/video; shot _scratch/video.png"
#   QUIET_SIZE=1920x1080 tools/quiet-run.sh --host stormkeep --bots 4 --screenshot _scratch/match.png
#
# It runs the working tree through the Godot editor program, so build first (./vx build). One game at a time on a
# shared machine: it waits while another is running (CLAUDE.md, "Game clients on shared machines").
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
. "$root/tools/lib/find-godot.sh"
godot="$(find_godot "$root")" || { echo "quiet-run: no Godot found (./vx doctor)" >&2; exit 1; }

running() {
    if command -v tasklist >/dev/null 2>&1; then tasklist //FO CSV //NH 2>/dev/null | grep -iE '"(Godot_v|godot|darkplaces|VortexArena)[^"]*\.exe"'
    else pgrep -fl 'Godot_v|darkplaces'; fi
}
for _ in $(seq 1 60); do running >/dev/null || break; echo "quiet-run: waiting for another game to finish"; sleep 10; done
running >/dev/null && { echo "quiet-run: another game is still running" >&2; exit 1; }

size="${QUIET_SIZE:-1920x1080}"
limit="${QUIET_LIMIT:-300}"
args=(--path . --audio-driver Dummy --resolution "$size" --cvar vid_width "${size%x*}" --cvar vid_height "${size#*x}"
    --cvar vid_fullscreen 0 --cvar vid_borderless 1 --cvar cl_autodemo 0 --cvar mastervolume 0 --cvar sv_autopause 0 "$@")
mkdir -p "$root/_scratch"
cd "$root" || exit 1
if command -v pwsh.exe >/dev/null 2>&1; then
    log="_scratch/quiet-run.log"
    # The plain program, not its _console twin: that one only starts this one.
    pwsh.exe -NoProfile -File tools/lib/hidden-desktop.ps1 "$limit" "$log" "$(cygpath -w "${godot/_console.exe/.exe}")" "${args[@]}"
    code=$?
    cat "$log"
    exit $code
fi
# Elsewhere: a virtual screen when there is one.
if [ "$(uname)" = Linux ] && command -v xvfb-run >/dev/null 2>&1; then exec timeout "$limit" xvfb-run -a -s "-screen 0 ${size}x24" "$godot" "${args[@]}"; fi
echo "quiet-run: no hidden screen here (needs PowerShell 7 on Windows, or xvfb-run on Linux)" >&2
exit 1
