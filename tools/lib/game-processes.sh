# shellcheck shell=bash
# ---------------------------------------------------------------------------------------------------
# Finding and stopping game processes without touching anybody else's.
#
# Several sessions and the developer's own game share one machine, so no script may stop "every Godot".
#
#   list_games              prints "<pid> <name>" for every running game client, server or editor
#   require_no_other_games  fails, listing them, when any is running (performance runs: a second game
#                           takes CPU and GPU time and makes the numbers worthless)
#   stop_marked_game MARK   stops only processes whose command line contains MARK
# ---------------------------------------------------------------------------------------------------

# Matches the editor/engine binaries, our exports, and the original engine.
_GAME_NAMES='^(Godot|VortexArena|vortexarena-dedicated|darkplaces|xonotic)'

list_games() {
    if command -v powershell >/dev/null 2>&1; then
        powershell -NoProfile -Command "Get-Process | Where-Object { \$_.ProcessName -match '$_GAME_NAMES' } | ForEach-Object { '{0} {1}' -f \$_.Id, \$_.ProcessName }" 2>/dev/null | tr -d '\r'
    else
        # `comm` is the executable (a full path on macOS), so scripts that merely mention a game do not match.
        # Linux truncates it to 15 characters, hence the prefix match.
        ps -axo pid=,comm= | awk '{ pid = $1; $1 = ""; sub(/^ /, ""); n = split($0, p, "/"); print pid, p[n] }' \
            | grep -iE "^[0-9]+ (Godot|VortexArena|vortexarena-ded|darkplaces|xonotic)" || true
    fi
}

require_no_other_games() {
    _gp_found="$(list_games)"
    [ -z "$_gp_found" ] && return 0
    {
        echo "!!! another game is running, which would distort this measurement:"
        printf '%s\n' "$_gp_found" | sed 's/^/      pid /'
        echo "    Close it, or wait for it to finish, then run this again. Nothing was stopped."
    } >&2
    return 1
}

stop_marked_game() {
    # Windows only: `timeout` there cannot stop the child that Godot's console wrapper starts. Elsewhere
    # run_with_timeout already stopped the process it launched.
    [ -n "${1:-}" ] || return 0
    command -v powershell >/dev/null 2>&1 || return 0
    powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { \$_.Name -match '$_GAME_NAMES' -and \$_.CommandLine -like '*$1*' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force -ErrorAction SilentlyContinue }" >/dev/null 2>&1 || true
}
