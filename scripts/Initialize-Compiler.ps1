$ErrorActionPreference = 'Stop'
$arch = if ([Environment]::Is64BitOperatingSystem) { 'amd64' } else { 'x86' }
$aliases = if ($arch -eq 'amd64') { 'amd64','x64' } else { 'x86' }
if ($env:VSCMD_ARG_TGT_ARCH -in $aliases -and
    (Get-Command cl.exe -ErrorAction SilentlyContinue)) { return }
$programs = [Environment]::GetFolderPath('ProgramFilesX86')
if (!$programs) { $programs = $env:ProgramFiles }
$vswhere = Join-Path $programs 'Microsoft Visual Studio\Installer\vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Install the Visual Studio C++ Build Tools and Windows SDK.' }
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install the Visual Studio desktop C++ workload and Windows SDK.' }
& (Join-Path $vs 'Common7\Tools\Launch-VsDevShell.ps1') -VsInstallationPath $vs -Arch $arch -HostArch $arch -SkipAutomaticLocation
