[CmdletBinding()]
param([string]$Directory = [Environment]::GetFolderPath('Desktop'))

$ErrorActionPreference = 'Stop'
$build = Join-Path (Split-Path -Parent $PSScriptRoot) 'build'
$launcher = (Get-Item -LiteralPath (Join-Path $build 'SectorAtlasLauncher.exe')).FullName
$shell = New-Object -ComObject WScript.Shell
$shortcuts = @(
    @{ Name = 'Sector Atlas'; Arguments = ''; Description = 'Open the current Sector Atlas build' }
    @{ Name = 'Sector Atlas (Admin)'; Arguments = '--admin'; Description = 'Open the current Sector Atlas build as administrator' }
)
foreach ($spec in $shortcuts) {
    $path = Join-Path $Directory ($spec.Name + '.lnk')
    $link = $shell.CreateShortcut($path)
    if ((Test-Path -LiteralPath $path) -and $link.TargetPath -ne $launcher) {
        throw "An existing shortcut opens another application: $path"
    }
    $link.TargetPath = $launcher
    $link.Arguments = $spec.Arguments
    $link.WorkingDirectory = $build
    $link.Description = $spec.Description
    $link.Save()
}
