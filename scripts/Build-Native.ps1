param([Parameter(Mandatory)][string]$OutputDirectory, [switch]$IncludeLauncher)
$ErrorActionPreference = 'Stop'
$src = Join-Path (Split-Path -Parent $PSScriptRoot) 'src'
$native = Join-Path $src 'native'
$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$scratch = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('SectorAtlasObjects-' + [guid]::NewGuid().ToString('N')))).FullName
& (Join-Path $PSScriptRoot 'Initialize-Compiler.ps1')
Push-Location -LiteralPath $scratch
try {
    $modules = @(Get-ChildItem -LiteralPath $native -Filter '*.c' -File -Recurse | Sort-Object FullName)
    $options = '/nologo','/std:c11','/utf-8','/W4','/WX','/O2','/MT','/TC'
    & cl.exe @options /LD @($modules.FullName) /link "/DEF:$native\SectorIO.def" /OUT:SectorIO.dll /IMPLIB:SectorIO.lib setupapi.lib uuid.lib ole32.lib shell32.lib shlwapi.lib propsys.lib
    if ($LASTEXITCODE -ne 0) { throw "Native core build failed (exit $LASTEXITCODE)." }
    if ($IncludeLauncher) {
        & cl.exe @options (Join-Path $src 'launcher\launcher.c') /link /SUBSYSTEM:WINDOWS /OUT:SectorAtlasLauncher.exe user32.lib shell32.lib
        if ($LASTEXITCODE -ne 0) { throw "Windows launcher build failed (exit $LASTEXITCODE)." }
        Copy-Item -LiteralPath (Join-Path $scratch 'SectorAtlasLauncher.exe') -Destination $output -Force
    }
    Copy-Item -LiteralPath (Join-Path $scratch 'SectorIO.dll') -Destination $output -Force
} finally {
    Pop-Location
    Get-ChildItem -LiteralPath $scratch -File | Remove-Item
    [IO.Directory]::Delete($scratch)
}
