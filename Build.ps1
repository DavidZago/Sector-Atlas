[CmdletBinding()]
param([string]$OutputDirectory = 'build\live', [switch]$NoPublish)

$ErrorActionPreference = 'Stop'
$output = if ([IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory } else { Join-Path $PSScriptRoot $OutputDirectory }
$output = [IO.Directory]::CreateDirectory($output).FullName
$scratch = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('SectorAtlasBuild-' + [guid]::NewGuid().ToString('N')))).FullName
try {
    & (Join-Path $PSScriptRoot 'scripts\Build-Native.ps1') -OutputDirectory $scratch -IncludeLauncher
    & (Join-Path $PSScriptRoot 'scripts\Build-Wpf.ps1') -Executable (Join-Path $scratch 'DiskMap.exe')
    foreach ($file in 'SectorIO.dll','DiskMap.exe') {
        Copy-Item -LiteralPath (Join-Path $scratch $file) -Destination (Join-Path $output $file) -Force
    }
    $executable = Join-Path $output 'DiskMap.exe'
    if (!$NoPublish) {
        & (Join-Path $PSScriptRoot 'scripts\Set-CurrentBuild.ps1') -Executable $executable -Launcher (Join-Path $scratch 'SectorAtlasLauncher.exe')
    }
    Write-Output "Built $executable"
} finally {
    foreach ($file in 'SectorIO.dll','DiskMap.exe','SectorAtlasLauncher.exe') {
        $path = Join-Path $scratch $file
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    [IO.Directory]::Delete($scratch)
}
