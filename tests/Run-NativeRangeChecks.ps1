$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
& (Join-Path $root 'scripts\Initialize-Compiler.ps1')

$fs = Join-Path $root 'src\native\filesystem'
$disk = Join-Path $root 'src\native\disk'
$diskModels = @('sector_geometry.c', 'sector_results.c') | ForEach-Object { Join-Path $disk $_ }
$filesystem = @('cluster_owners.c', 'control.c', 'volumes.c') | ForEach-Object { Join-Path $fs $_ }
$memory = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\native\memory') -Filter '*.c' -File | Sort-Object Name)
$suites = [ordered]@{
    NativeRangeChecks = @()
    NativeFileReadChecks = @()
    FreeGroupChecks = @()
    DiskMediaChecks = @()
    DiskSpaceChecks = @()
    DiskMapChecks = $diskModels
    FileIndexChecks = $filesystem
    FilesystemProtocolChecks = @($filesystem) + (Join-Path $fs 'mft.c') + (Join-Path $fs 'cluster_geometry.c')
    TrackedFileChecks = @($filesystem) + (Join-Path $fs 'mft.c') + (Join-Path $fs 'cluster_geometry.c') + (Join-Path $fs 'file_data_ranges.c')
    InstallFolderChecks = @($filesystem) + (Join-Path $fs 'mft.c') + (Join-Path $fs 'cluster_geometry.c') +
        (Join-Path $fs 'file_data_ranges.c') + (Join-Path $fs 'tracked_file.c') + (Join-Path $fs 'install_folder.c')
    FileDataRangeChecks = @((Join-Path $fs 'control.c'), (Join-Path $fs 'file_data_ranges.c'))
    AppCatalogChecks = @()
    ProcessAccessChecks = @((Join-Path $root 'src\native\system\process_access.c'))
    RamChecks = @($memory.FullName)
    LauncherChecks = @()
}
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('SectorAtlasNativeChecks-' + [guid]::NewGuid().ToString('N'))
$fixture = Join-Path $scratch 'fixture.dat'
$null = New-Item -ItemType Directory -Path $scratch
Push-Location -LiteralPath $scratch
try {
    foreach ($test in $suites.Keys) {
        $source = Join-Path $PSScriptRoot "native\$test.c"
        $dependencies = @($suites[$test])
        & cl.exe /nologo /std:c17 /W4 /WX /TC $source @dependencies /link /SUBSYSTEM:CONSOLE setupapi.lib uuid.lib shell32.lib user32.lib ole32.lib shlwapi.lib propsys.lib
        if ($LASTEXITCODE -ne 0) { throw "Failed to compile $test (exit $LASTEXITCODE)." }
        $executable = Join-Path $scratch "$test.exe"
        if ($test -eq 'NativeFileReadChecks') {
            & $executable $fixture
        } else {
            & $executable
        }
        if ($LASTEXITCODE -ne 0) { throw "$test failed (exit $LASTEXITCODE)." }
    }
}
finally {
    Pop-Location
    $testFolder = Get-Item -LiteralPath $scratch
    $tempRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\')
    if ($testFolder.Parent.FullName.TrimEnd('\') -ne $tempRoot -or
        $testFolder.Name -notmatch '^SectorAtlasNativeChecks-[0-9a-f]{32}$' -or
        ($testFolder.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected native test directory.' }
    Remove-Item -LiteralPath $testFolder.FullName -Recurse -Force
}
