[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(?:-[A-Za-z0-9]+(?:[.-][A-Za-z0-9]+)*)?$')][string]$Version,
    [string]$OutputDirectory = 'build\releases'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$project = Split-Path -Parent $PSScriptRoot
if (![IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory = Join-Path $project $OutputDirectory }
$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$arch = if ([Environment]::Is64BitOperatingSystem) { 'x64' } else { 'x86' }
$destination = Join-Path $output "SectorAtlas-v$Version-win-$arch.zip"
$runId = [guid]::NewGuid().ToString('N')
$pending = Join-Path $output ".$runId.tmp"
$tempDirectory = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\')
$staging = [IO.Directory]::CreateDirectory((Join-Path $tempDirectory "SectorAtlasRelease-$runId"))
try {
    $source = [IO.Directory]::CreateDirectory((Join-Path $staging.FullName 'source')).FullName
    $documents = 'README.md','LICENSE','NOTICE'
    $sourceFiles = [Collections.Generic.List[string]]::new()
    $sourceFiles.AddRange([string[]]$documents)
    foreach ($path in 'Build.ps1','docs\demo\sector-atlas-firefox.mp4',
        'scripts\Build-Native.ps1','scripts\Build-Wpf.ps1','scripts\Initialize-Compiler.ps1',
        'scripts\Install-Shortcuts.ps1','scripts\Set-CurrentBuild.ps1','scripts\New-Release.ps1','scripts\Write-ReleaseChecksums.ps1',
        'tests\Run-NativeRangeChecks.ps1','tests\Run-PhysicalViewerChecks.ps1','tests\measure_queue_depth.py') {
        $sourceFiles.Add($path)
    }
    $sourceTypes = @{
        'src\launcher' = '.c'; 'src\native' = '.c','.h','.def'; 'src\ui' = '.cs','.xaml'
        'tests\native' = '.c'; 'tests\ui' = '.cs'
    }
    foreach ($folder in $sourceTypes.Keys) {
        foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $project $folder) -File -Recurse)) {
            $relative = $file.FullName.Substring($project.Length + 1)
            if ($file.Extension -in $sourceTypes[$folder] -and $relative -notmatch '(^|[\\/])\.' -and
                !($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { $sourceFiles.Add($relative) }
        }
    }
    foreach ($path in $sourceFiles) {
        $copy = Join-Path $source $path
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($copy))
        [IO.File]::Copy((Join-Path $project $path), $copy)
    }

    # Build the exact sources supplied with this download, without switching the desktop launchers.
    & (Join-Path $source 'Build.ps1') -OutputDirectory $staging.FullName -NoPublish
    foreach ($document in 'LICENSE','NOTICE') {
        [IO.File]::Copy((Join-Path $source $document), (Join-Path $staging.FullName $document))
    }
    # Root documentation points into the bundled source tree. The project's own README is verbatim in source/.
    $readme = [IO.File]::ReadAllText((Join-Path $source 'README.md'))
    $readme = $readme -replace '\]\((?=(?:docs|src|scripts|tests)/)', '](source/'
    [IO.File]::WriteAllText((Join-Path $staging.FullName 'README.md'), $readme, [Text.UTF8Encoding]::new($false))
    $files = @(Get-ChildItem -LiteralPath $staging.FullName -File -Recurse | Sort-Object FullName)
    $zip = [IO.Compression.ZipFile]::Open($pending, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $files) {
            $name = $file.FullName.Substring($staging.FullName.Length + 1).Replace('\','/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $name)
        }
    } finally { $zip.Dispose() }
    $zip = [IO.Compression.ZipFile]::OpenRead($pending)
    try {
        if ($zip.Entries.Count -ne $files.Count) { throw 'Incomplete release archive.' }
        foreach ($file in $files) {
            $name = $file.FullName.Substring($staging.FullName.Length + 1).Replace('\','/')
            $stream = $zip.GetEntry($name).Open()
            try { $packed = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
            finally { $stream.Dispose() }
            if ($packed -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) {
                throw "Archive content differs from the staged file: $name"
            }
        }
    } finally { $zip.Dispose() }

    if ([IO.File]::Exists($destination)) {
        [IO.File]::Replace($pending, $destination, [System.Management.Automation.Language.NullString]::Value)
    } else { [IO.File]::Move($pending, $destination) }
    & (Join-Path $PSScriptRoot 'Write-ReleaseChecksums.ps1') -ArchivePath $destination
    Write-Output "Prepared $destination"
} finally {
    if ([IO.File]::Exists($pending)) { [IO.File]::Delete($pending) }
    if ($staging.Parent.FullName -eq $tempDirectory -and $staging.Name -ceq "SectorAtlasRelease-$runId" -and
        !($staging.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $staging.FullName -Recurse -Force
    }
}
