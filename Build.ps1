# Run from Windows PowerShell 5.1 or PowerShell 7 on 64-bit Windows.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'Install .NET Framework 4.8 with WPF on 64-bit Windows first.'
}

$src = Join-Path $PSScriptRoot 'src'
$tests = Join-Path $PSScriptRoot 'tests'
$out = Join-Path $PSScriptRoot 'artifacts'
$obj = Join-Path $out 'obj'
$target = Join-Path $out 'SkydiveLauncher.exe'
[void][System.IO.Directory]::CreateDirectory($obj)

$references = @(
    'System.dll', 'System.Core.dll', 'System.Xml.dll', 'System.Xml.Linq.dll',
    'System.Drawing.dll', 'System.Xaml.dll', 'System.Windows.Forms.dll',
    'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll'
) | ForEach-Object { '/r:' + (Join-Path $framework $_) }

$sources = @(
    'Launcher.cs', 'LauncherState.cs', 'Logger.cs', 'SystemChecks.cs', 'Support.cs',
    'Connections.cs', 'Relay.cs', 'Route.cs', 'AudioCheck.cs', 'DriverCleanup.cs',
    'SetupState.cs', 'LaunchRecovery.cs', 'WindowHealth.cs', 'DesktopCheck.cs'
) | ForEach-Object { Join-Path $src $_ }

$flags = @('/nologo', '/codepage:65001', '/utf8output', '/platform:x64')
$panel = '/resource:' + (Join-Path $src 'Panel.xaml') + ',Panel.xaml'
$ranges = '/resource:' + (Join-Path $src 'VoiceRanges.txt') + ',VoiceRanges.txt'
$manifest = '/win32manifest:' + (Join-Path $src 'App.manifest')

# Render the icon off screen and run local checks before building the app.
Push-Location -LiteralPath $obj
try {
    foreach ($name in @('BuildTools', 'VoiceTest', 'WindowTest', 'StressTest')) {
        $testSource = Join-Path $tests ($name + '.cs')
        $testExe = Join-Path $obj ($name + '.exe')
        & $compiler @flags "/out:$testExe" @references "/main:$name" $testSource @sources $ranges $panel
        if ($LASTEXITCODE -ne 0) { throw "Could not compile $name." }
        & $testExe
        if ($LASTEXITCODE -ne 0) { throw "$name failed." }
    }

    & $compiler @flags /optimize+ /target:winexe $manifest /win32icon:Launcher.ico $panel @references "/out:$target" @sources $ranges
    if ($LASTEXITCODE -ne 0) { throw 'Launcher compilation failed.' }
    Get-Item -LiteralPath $target | Select-Object Name, Length, @{Name='Version';Expression={$_.VersionInfo.FileVersion}}
} finally {
    Pop-Location
}
