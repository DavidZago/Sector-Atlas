param([Parameter(Mandatory)][string]$Executable, [switch]$Tests)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$ui = Join-Path $root 'src\ui'
$frameworkFolder = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$platform = if ([Environment]::Is64BitOperatingSystem) { 'x64' } else { 'x86' }
$framework = Join-Path $env:WINDIR "Microsoft.NET\$frameworkFolder\v4.0.30319"
$wpf = Join-Path $framework 'WPF'
$sources = @(Get-ChildItem -LiteralPath $ui -Filter '*.cs' -Recurse -File | Sort-Object FullName)
$options = @('/nologo','/langversion:5','/codepage:65001','/optimize+',"/platform:$platform","/out:$Executable",
    "/resource:$ui\Shell\MainWindow.xaml,DiskMap.MainWindow.xaml", "/resource:$ui\Shell\WindowsAppPicker.xaml,DiskMap.WindowsAppPicker.xaml",
    "/resource:$ui\Shell\InstallFolderPicker.xaml,DiskMap.InstallFolderPicker.xaml", "/reference:$framework\System.Windows.Forms.dll", "/reference:$framework\System.Drawing.dll",
    "/resource:$ui\Memory\RamView.xaml,DiskMap.RamView.xaml", "/resource:$ui\Shell\AboutWindow.xaml,DiskMap.AboutWindow.xaml",
    "/resource:$root\NOTICE,DiskMap.ProjectNotice", "/resource:$root\LICENSE,DiskMap.License",
    "/reference:$framework\System.Xaml.dll", "/reference:$wpf\WindowsBase.dll", "/reference:$wpf\PresentationCore.dll",
    "/reference:$wpf\PresentationFramework.dll", "/reference:$wpf\UIAutomationProvider.dll", "/reference:$wpf\UIAutomationTypes.dll")
if ($Tests) {
    $sources += @(Get-ChildItem -LiteralPath (Join-Path $root 'tests\ui') -Filter '*.cs' -File | Sort-Object Name)
    $options += '/target:exe','/main:DiskMap.PhysicalViewerChecks'
} else {
    $options += '/target:winexe','/main:DiskMap.Program'
}
& (Join-Path $framework 'csc.exe') @options @($sources.FullName)
if ($LASTEXITCODE -ne 0) { throw "WPF compilation failed (exit $LASTEXITCODE)." }
