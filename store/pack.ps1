# Builds the Microsoft Store package. Needs the Windows SDK. The Store signs the package itself.
param([string]$Out = (Join-Path $PSScriptRoot 'PowerMeter.msix'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$dir = Join-Path $PSScriptRoot 'build'
New-Item -ItemType Directory -Force "$dir\Assets" | Out-Null
& "$root\windows\build.ps1" -Out "$dir\PowerMeter.exe"

$xml = [IO.File]::ReadAllText("$PSScriptRoot\AppxManifest.xml")
$id = Get-Content "$PSScriptRoot\identity.json" -Raw | ConvertFrom-Json
foreach ($p in $id.PSObject.Properties) { $xml = $xml.Replace("{$($p.Name)}", [Security.SecurityElement]::Escape($p.Value)) }
[IO.File]::WriteAllText("$dir\AppxManifest.xml", $xml)

Add-Type -AssemblyName System.Drawing
function New-Logo([int]$w, [int]$h, [string]$file) {
    $bmp = New-Object Drawing.Bitmap $w, $h
    $g = [Drawing.Graphics]::FromImage($bmp); $g.SmoothingMode = 'AntiAlias'
    $s = [Math]::Min($w, $h) * 0.86 / 64
    $g.TranslateTransform(($w - 64 * $s) / 2, ($h - 64 * $s) / 2); $g.ScaleTransform($s, $s)
    $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(31, 102, 184))), 1, 1, 62, 62)
    [Drawing.Point[]]$bolt = '37,8', '17,36', '30,36', '26,56', '47,27', '33,27' | ForEach-Object { $a = $_.Split(','); New-Object Drawing.Point $a[0], $a[1] }
    $g.FillPolygon([Drawing.Brushes]::White, $bolt)
    $g.Dispose(); $bmp.Save($file, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
}
New-Logo 50 50 "$dir\Assets\StoreLogo.png"
New-Logo 44 44 "$dir\Assets\Square44x44Logo.png"
New-Logo 150 150 "$dir\Assets\Square150x150Logo.png"
New-Logo 310 150 "$dir\Assets\Wide310x150Logo.png"
New-Logo 300 300 "$PSScriptRoot\listing\logo-300.png"

$tool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\makeappx.exe" -ErrorAction SilentlyContinue | Sort-Object FullName | Select-Object -Last 1
if (-not $tool) { throw 'makeappx.exe not found: install the Windows SDK, or take the package from the GitHub build' }
& $tool.FullName pack /o /d $dir /p $Out
if ($LASTEXITCODE) { throw 'packing failed' }
