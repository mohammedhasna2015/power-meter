# Builds PowerMeter.exe with the C# compiler that ships with Windows. No SDK needed.
param([switch]$Test, [string]$Out = (Join-Path $PSScriptRoot 'PowerMeter.exe'))
$ErrorActionPreference = 'Stop'
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$winmd = "$env:WINDIR\System32\WinMetadata"
$ico = Join-Path $PSScriptRoot 'app.ico'
if (-not (Test-Path $ico)) {
    Add-Type -AssemblyName System.Drawing
    $bmp = New-Object Drawing.Bitmap 64, 64
    $g = [Drawing.Graphics]::FromImage($bmp); $g.SmoothingMode = 'AntiAlias'
    $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(31, 102, 184))), 1, 1, 62, 62)
    [Drawing.Point[]]$bolt = '37,8', '17,36', '30,36', '26,56', '47,27', '33,27' | ForEach-Object { $a = $_.Split(','); New-Object Drawing.Point $a[0], $a[1] }
    $g.FillPolygon([Drawing.Brushes]::White, $bolt); $g.Dispose()
    $fs = [IO.File]::Create($ico); ([Drawing.Icon]::FromHandle($bmp.GetHicon())).Save($fs); $fs.Close()
}
$a = @('/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/codepage:65001', "/out:$Out", "/win32icon:$ico",
    "/resource:$(Join-Path $PSScriptRoot 'Main.xaml'),Main.xaml", "/lib:$fw,$fw\WPF",
    '/r:System.dll,System.Core.dll,System.Drawing.dll,System.Management.dll,System.Windows.Forms.dll,System.Xaml.dll,WindowsBase.dll,PresentationCore.dll,PresentationFramework.dll',
    '/r:System.Runtime.dll,System.Runtime.WindowsRuntime.dll,System.Runtime.InteropServices.WindowsRuntime.dll',
    "/r:$winmd\Windows.ApplicationModel.winmd,$winmd\Windows.Foundation.winmd")
if ($Test) { $a += '/define:TEST' }
& "$fw\csc.exe" $a (Join-Path $PSScriptRoot 'PowerMeter.cs')
if ($LASTEXITCODE) { throw 'build failed' }
