param([Parameter(Mandatory)][string]$Executable, [string]$Launcher)

$ErrorActionPreference = 'Stop'
$app = Get-Item -LiteralPath $Executable
if ($app.Name -ne 'DiskMap.exe' -or -not (Test-Path -LiteralPath (Join-Path $app.DirectoryName 'SectorIO.dll') -PathType Leaf)) {
    throw 'Expected a Sector Atlas build containing DiskMap.exe and SectorIO.dll.'
}
$buildRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'build'
[void][IO.Directory]::CreateDirectory($buildRoot)
$desktopLauncher = Join-Path $buildRoot 'SectorAtlasLauncher.exe'
if ($Launcher) {
    $pendingLauncher = Join-Path $buildRoot ([guid]::NewGuid().ToString('N') + '.exe')
    try {
        [IO.File]::Copy($Launcher, $pendingLauncher)
        if ([IO.File]::Exists($desktopLauncher)) {
            [IO.File]::Replace($pendingLauncher, $desktopLauncher, [System.Management.Automation.Language.NullString]::Value)
        } else {
            [IO.File]::Move($pendingLauncher, $desktopLauncher)
        }
    } finally {
        if ([IO.File]::Exists($pendingLauncher)) { [IO.File]::Delete($pendingLauncher) }
    }
}
if (![IO.File]::Exists($desktopLauncher)) { throw 'Build the Sector Atlas launcher before selecting a build.' }
& (Join-Path $PSScriptRoot 'Install-Shortcuts.ps1') -Directory $buildRoot

# Publish only completed builds. A launcher opened during a build can still use the previous one.
$pointer = Join-Path $buildRoot 'current-build.txt'
$pending = Join-Path $buildRoot ([guid]::NewGuid().ToString('N') + '.tmp')
try {
    [IO.File]::WriteAllText($pending, $app.FullName)
    if (-not [IO.File]::Exists($pointer)) {
        try { [IO.File]::Move($pending, $pointer); return }
        catch [IO.IOException] { if (-not [IO.File]::Exists($pointer)) { throw } }
    }
    [IO.File]::Replace($pending, $pointer, [System.Management.Automation.Language.NullString]::Value)
} finally {
    if ([IO.File]::Exists($pending)) { [IO.File]::Delete($pending) }
}
