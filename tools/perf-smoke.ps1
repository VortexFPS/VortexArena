# perf-smoke - the pre-merge perf regression check (see docs/PERF-DEBUGGING.md).
#
#   tools\perf-smoke.ps1                 # headless benches only (~1 min, no window)
#   tools\perf-smoke.ps1 -Live           # + a 30s release-export capture diffed vs the checked-in baseline
#   tools\perf-smoke.ps1 -Heavy          # + 40s 10-bot release captures on space-elevator (CTF, portals on)
#                                        #   and solarium (DM, water reflections on)
#   tools\perf-smoke.ps1 -Live -Quiet    # the same captures, muted and on a hidden desktop: no window, no
#                                        #   sound, no focus change. Works with -Heavy too.
#
# 1) Runs the budget-asserting headless benches (ServerTickPerfBench fails on a >4-5x tick regression).
# 2) With -Live: a windowed 30s catharsis+bots run via perf-run.ps1, diffed against
#    tools/perf-baselines/catharsis-release.json when that baseline exists.
# 3) With -Heavy: windowed 40s 10-bot runs via perf-run.ps1 on space-elevator and solarium, diffed
#    against tools/perf-baselines/<map>-release.json when present.
#
# NOTE: keep this file pure ASCII - Windows PowerShell 5.1 parses BOM-less scripts as ANSI.
param(
    [switch]$Live,
    [switch]$Heavy,
    [switch]$Quiet  # passed to perf-run.ps1: muted, on a hidden Windows desktop
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

Write-Host "=== perf-smoke: headless benches (budget-asserting) ==="
$prevRequireMap = $env:VA_PERF_REQUIRE_MAP
$env:VA_PERF_REQUIRE_MAP = "1"
try {
    dotnet test (Join-Path $root "tests\VortexArena.Tests\VortexArena.Tests.csproj") `
        --filter "ServerTickPerfBench" -l "console;verbosity=detailed" --nologo
    $benchExit = $LASTEXITCODE
} finally {
    if ($null -eq $prevRequireMap) { Remove-Item Env:VA_PERF_REQUIRE_MAP -ErrorAction SilentlyContinue }
    else { $env:VA_PERF_REQUIRE_MAP = $prevRequireMap }
}
if ($benchExit -ne 0) { Write-Error "perf-smoke FAILED - see output above (missing atelier map or server-tick budget regression)"; exit 1 }

function Invoke-LiveCapture([string]$Preset, [string]$Label, [int]$Secs, [string]$MapName) {
    $baseline = Join-Path $root "tools\perf-baselines\$MapName-release.json"
    $splat = @{ Preset = $Preset; Label = $Label; Secs = $Secs; Quiet = $Quiet }
    if (Test-Path $baseline) {
        $splat.Baseline = $baseline
    } else {
        Write-Host "(no baseline at $baseline - copy _scratch\perf_$Label.json there on a known-good build to enable diffs)"
    }
    & (Join-Path $root "tools\perf-run.ps1") @splat
}

if ($Live) {
    Write-Host "=== perf-smoke: live release capture ==="
    Invoke-LiveCapture -Preset "catharsis" -Label "smoke" -Secs 30 -MapName "catharsis"
}

if ($Heavy) {
    Write-Host "=== perf-smoke: heavy-map 10-bot captures (space-elevator + solarium) ==="
    Invoke-LiveCapture -Preset "space-elevator" -Label "smoke_space_elevator" -Secs 40 -MapName "space-elevator"
    Invoke-LiveCapture -Preset "solarium"       -Label "smoke_solarium"       -Secs 40 -MapName "solarium"
}
Write-Host "=== perf-smoke: done ==="
