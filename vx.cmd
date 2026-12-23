@echo off
REM ---------------------------------------------------------------------------------------------------
REM vx.cmd - the Windows shim for the Vortex Arena task runner. The twin of ./vx; keep them in step.
REM
REM THIS FILE IS A SHIM, NOT THE TOOL. It finds dotnet, builds tools\vx when it is missing or stale, and
REM hands over every argument. All real work lives in the C# tool - see the header of ./vx and
REM planning\bootstrap-and-task-runner-2026-08-01.md.
REM ---------------------------------------------------------------------------------------------------
setlocal EnableDelayedExpansion

REM Every name here is VX_-prefixed on purpose. `set` in cmd creates an ENVIRONMENT variable, which every
REM child inherits, and MSBuild reads the environment as properties (case-insensitively) — so a bare OUTDIR
REM silently becomes $(OutDir) and redirects the output of `vx build`, `vx test` and `vx export` into the
REM task runner's own bin\. Do not drop the prefix. The ./vx twin is a shell script whose variables are not
REM exported, so it never had this hazard.
set "VX_ROOT=%~dp0"
if "%VX_ROOT:~-1%"=="\" set "VX_ROOT=%VX_ROOT:~0,-1%"
set "VX_PROJ=%VX_ROOT%\tools\vx\Vx.csproj"
set "VX_OUTDIR=%VX_ROOT%\tools\vx\bin\Release\net10.0"
set "VX_DLL=%VX_OUTDIR%\vx.dll"

REM Every project in this tree targets net10.0, and a host that has only a NEWER .NET refuses to START a
REM net10.0 app even though the build just succeeded ("Framework: 'Microsoft.NETCore.App', version '10.0.0' ...
REM The following frameworks were found: 11.0.0"). global.json rolls the SDK forward; this rolls the RUNTIME
REM forward, for this dll and for every `dotnet` vx goes on to run. See ./vx for the full note - it is a
REM Linux report, but the same policy gap exists wherever the installed runtime is newer than the target.
REM Unlike the other names here it is NOT VX_-prefixed on purpose: the .NET host is the intended reader.
REM (Unset-guarded so an explicit value from the caller wins.)
if not defined DOTNET_ROLL_FORWARD set "DOTNET_ROLL_FORWARD=LatestMajor"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo.
    echo vx: the .NET SDK is not installed ^(or not on PATH^).
    echo.
    echo It is the one dependency vx cannot install for you, because it is what vx runs on.
    echo Everything else - Godot, the maps, the engine templates - vx handles once it can start.
    echo.
    echo   Install 10.0 or newer:  https://dotnet.microsoft.com/download
    echo   ^(global.json pins 10.0.100 with rollForward latestMajor^)
    echo.
    exit /b 1
)

REM Rebuild when any source is newer than the dll - same rule as the sh side's `find -newer`. "Source" is
REM every .cs and .csproj under tools\vx AND under the projects Vx.csproj references (VortexArena.Formats
REM and VortexArena.Decor, and VortexArena.Common beneath both): their code is compiled into vx.dll too, so
REM an edit there makes it just as stale. Directory.Build.props counts too: it sets their target framework.
REM Keep VX_SRC_DIRS in step with the find list in ./vx and with
REM Vx.csproj's ProjectReferences.
REM
REM cmd has no `find -newer`, so one PowerShell call does the walk and the timestamp comparison and prints
REM 1 (rebuild) or 0. Until 2026-12-20 this was `dir /b /s /o-d` + xcopy /D, and that was wrong: /o-d sorts
REM newest-first WITHIN EACH DIRECTORY, not across the tree, so the "newest" file was only ever the newest
REM one in tools\vx\ itself. An edit to tools\vx\Commands\Setup.cs never triggered a rebuild, and vx kept
REM running the old code. (The goto out of a parenthesised for block that went with it was a second hazard.)
REM
REM Sources are compared against a STAMP (vx.built) written after each successful build, not against vx.dll.
REM MSBuild is right not to rewrite vx.dll when only a referenced project's internals changed (the reference
REM assembly it compiles against is unchanged), so vx.dll stays older than the edited file forever and a
REM vx.dll comparison rebuilds on every call after such an edit. The stamp is created BEFORE the build and
REM moved into place after it succeeds, so it carries the build's start time: a file saved while the build
REM ran is still newer than the stamp and triggers the next rebuild. Same scheme as ./vx.
REM
REM obj\ and bin\ are never entered, and that is load-bearing, not tidiness. The BUILD writes its own C# into
REM obj\ (Vx.AssemblyInfo.cs, Vx.GlobalUsings.g.cs) a second or two before vx.dll, so counting them
REM compares the build's output against its other output and rebuilds on every invocation - and two of
REM those overlapping is a CS2012 "being used by another process" on vx.dll. Filtering them out AFTER a
REM recursive Get-ChildItem is not enough either: a build running beside vx (the test suite builds Common,
REM Formats and Decor) rewrites those folders mid-walk, the walk throws, and the catch below rebuilds.
REM
REM pwsh (PowerShell 7) is preferred because it starts in ~0.35 s; Windows PowerShell 5.1, which every
REM Windows has, takes ~1 s (measured 2026-12-20). If the check fails for any reason it prints 1: a needless
REM rebuild costs seconds, a stale dll costs an evening. Only an exact "1" counts, so stray output cannot
REM trigger a rebuild loop. The script avoids `|`, `<`, `>`, `!` and `%` so it needs no ^-escaping: for /f
REM hands it to a second cmd parse, and this file runs with delayed expansion on.
set "VX_NEEDS_BUILD=0"
set "VX_SRC_DIRS=%VX_ROOT%\tools\vx;%VX_ROOT%\src\VortexArena.Formats;%VX_ROOT%\src\VortexArena.Decor;%VX_ROOT%\src\VortexArena.Common"
set "VX_PS=powershell"
where pwsh >nul 2>nul && set "VX_PS=pwsh"
set "VX_STAMP=%VX_OUTDIR%\vx.built"
if not exist "%VX_DLL%" set "VX_NEEDS_BUILD=1"
if not exist "%VX_STAMP%" set "VX_NEEDS_BUILD=1"
if "%VX_NEEDS_BUILD%"=="0" for /f "usebackq delims=" %%R in (`%VX_PS% -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "try { if (-not [IO.File]::Exists($env:VX_STAMP)) { throw 'no stamp' }; $built = [IO.File]::GetLastWriteTimeUtc($env:VX_STAMP); $hit = [int]([IO.File]::GetLastWriteTimeUtc($env:VX_ROOT + '\Directory.Build.props') -gt $built); $todo = New-Object Collections.Stack; foreach ($d in $env:VX_SRC_DIRS.Split(';')) { $todo.Push($d) }; while ($todo.Count -and -not $hit) { $d = $todo.Pop(); foreach ($s in [IO.Directory]::GetDirectories($d)) { $n = [IO.Path]::GetFileName($s); if ($n -ne 'obj' -and $n -ne 'bin') { $todo.Push($s) } }; foreach ($f in [IO.Directory]::GetFiles($d)) { if (($f.EndsWith('.cs') -or $f.EndsWith('.csproj')) -and [IO.File]::GetLastWriteTimeUtc($f) -gt $built) { $hit = 1; break } } }; $hit } catch { 1 }"`) do if "%%R"=="1" set "VX_NEEDS_BUILD=1"

if "%VX_NEEDS_BUILD%"=="1" (
    echo vx: building the task runner ^(first run or sources changed^)... 1>&2
    REM -nodeReuse:false because vx is a short build run by other tools. MSBuild otherwise leaves worker
    REM nodes alive for ~15 minutes holding obj\...\vx.dll, and the next rebuild fails CS2012 "being used
    REM by another process".
    if not exist "%VX_OUTDIR%" mkdir "%VX_OUTDIR%"
    echo.> "%VX_STAMP%.building"
    dotnet build "%VX_PROJ%" -c Release --nologo -v quiet -nodeReuse:false -o "%VX_OUTDIR%" 1>&2
    if errorlevel 1 (
        echo. 1>&2
        echo vx: could not build the task runner. 1>&2
        echo     If this is a restore failure, check nuget.config is reachable - it is nuget.org-only. 1>&2
        exit /b 1
    )
    move /y "%VX_STAMP%.building" "%VX_STAMP%" >nul
)

dotnet "%VX_DLL%" %*
exit /b %ERRORLEVEL%
