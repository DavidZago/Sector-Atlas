[CmdletBinding()]
param([Parameter(Mandatory)][string]$ArchivePath)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
$archive = Get-Item -LiteralPath $ArchivePath
if ($archive.Extension -ne '.zip') { throw 'Choose a release ZIP.' }
$destination = [IO.Path]::ChangeExtension($archive.FullName, '.sha256')
$temporary = Join-Path $archive.DirectoryName ('.' + [guid]::NewGuid().ToString('N') + '.tmp')

# Hold the ZIP open until its checksum file is in place so both refer to the same bytes.
$stream = [IO.File]::OpenRead($archive.FullName)
try {
    $lines = [Collections.Generic.List[string]]::new()
    $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash.ToLowerInvariant()
    $lines.Add("$hash *$($archive.Name)")
    $stream.Position = 0
    $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
    try {
        foreach ($entry in $zip.Entries) {
            if (!$entry.Name) { continue }
            $entryStream = $entry.Open()
            try { $hash = (Get-FileHash -InputStream $entryStream -Algorithm SHA256).Hash.ToLowerInvariant() }
            finally { $entryStream.Dispose() }
            $lines.Add("$hash *$($entry.FullName)")
        }
    } finally { $zip.Dispose() }

    [IO.File]::WriteAllText($temporary, ($lines -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
    if ([IO.File]::Exists($destination)) {
        [IO.File]::Replace($temporary, $destination, [System.Management.Automation.Language.NullString]::Value)
    } else { [IO.File]::Move($temporary, $destination) }
    Write-Output "Prepared $destination"
} finally {
    $stream.Dispose()
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
}
