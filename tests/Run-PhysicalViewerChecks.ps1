[CmdletBinding()]
param([string]$PreviewPath, [string]$ClusterPreviewPath, [switch]$LiveInstallFolder)

$ErrorActionPreference = 'Stop'
$scripts = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts'
$scratch = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('SectorAtlasViewerChecks-' + [guid]::NewGuid().ToString('N')))).FullName
$exe = Join-Path $scratch 'PhysicalViewerChecks.exe'
try {
    & (Join-Path $scripts 'Build-Native.ps1') -OutputDirectory $scratch
    & (Join-Path $scripts 'Build-Wpf.ps1') -Tests -Executable $exe
    $testArgs = @()
    if ($PreviewPath) { $testArgs += [IO.Path]::GetFullPath($PreviewPath) }
    if ($ClusterPreviewPath) { $testArgs += '--cluster-preview', [IO.Path]::GetFullPath($ClusterPreviewPath) }
    & $exe @testArgs
    if ($LASTEXITCODE -ne 0) { throw "Viewer checks failed (exit $LASTEXITCODE)." }
    if ($LiveInstallFolder) {
        & $exe --live-install-folder
        if ($LASTEXITCODE -ne 0) { throw "Live install-folder check failed (exit $LASTEXITCODE)." }
    }
} finally {
    foreach ($name in 'PhysicalViewerChecks.exe','SectorIO.dll') {
        $file = Join-Path $scratch $name
        for ($attempt = 0; $attempt -lt 8 -and (Test-Path -LiteralPath $file); $attempt++) {
            try { Remove-Item -LiteralPath $file -ErrorAction Stop }
            catch { if ($attempt -eq 7) { throw }; Start-Sleep -Milliseconds 125 }
        }
    }
    [IO.Directory]::Delete($scratch)
}
