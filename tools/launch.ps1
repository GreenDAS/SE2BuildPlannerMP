# Starts Space Engineers 2 (retail, Steam) with the SE2BuildPlannerMP.dll sitting next to this script,
# after GreensUtil.dll (greensutil, the shared helper plugin it is built on), which must load first.
# A plugin needs the game build it was made for or newer - an older game refuses it. package.ps1
# records that build in built-for.txt; if Steam's install is older, update the game in Steam.
$ErrorActionPreference = "Stop"
$plugin = Join-Path $PSScriptRoot "SE2BuildPlannerMP.dll"
if (-not (Test-Path $plugin)) { throw "SE2BuildPlannerMP.dll not found next to this script." }
$greensUtil = Join-Path $PSScriptRoot "GreensUtil.dll"
if (-not (Test-Path $greensUtil)) { throw "GreensUtil.dll not found next to this script (Build Planner MP needs it)." }
$minVersion = [version]"0.0"
$builtFor = Join-Path $PSScriptRoot "built-for.txt"
if (Test-Path $builtFor) { [void][version]::TryParse((Get-Content $builtFor -Raw).Trim(), [ref]$minVersion) }

# Judge by output, not $LASTEXITCODE: a script that succeeds without calling exit leaves it unset,
# and in a fresh PowerShell an unset (null) exit code is -ne 0.
$line = & (Join-Path $PSScriptRoot "find-game.ps1") | Select-Object -First 1
if ($line -notmatch '^Steam\|') { throw "$line" }
$p = $line -split '\|'
$gameDir = $p[1]
$version = $null
[void][version]::TryParse($p[2], [ref]$version)
if ($version -and $version -lt $minVersion) {
    throw "This plugin needs Space Engineers 2 $minVersion or newer; Steam has $version installed. Update the game in Steam and run again."
}

$gameExe = Join-Path $gameDir "SpaceEngineers2.exe"
Write-Host "Game:   $gameExe ($version)"
Write-Host "Plugin: $greensUtil (first), $plugin"
Write-Host "Log:    $env:APPDATA\SpaceEngineers2\BuildPlannerMP\BuildPlannerMP.log"
# Launching the exe directly is fine: the game asks Steam to relaunch it and -plugins: survives.
# greensutil FIRST: the game loads -plugins: strictly left to right.
Start-Process $gameExe -WorkingDirectory $gameDir -ArgumentList "`"-plugins:$greensUtil;$plugin`""
