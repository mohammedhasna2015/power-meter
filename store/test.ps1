# Installs the package on a build machine with a throwaway certificate, then checks that it runs. Needs admin.
$ErrorActionPreference = 'Stop'
$id = Get-Content "$PSScriptRoot\identity.json" -Raw | ConvertFrom-Json
$test = Join-Path $env:RUNNER_TEMP 'test.msix'
Copy-Item "$PSScriptRoot\PowerMeter.msix" $test -Force
$cert = New-SelfSignedCertificate -Type Custom -Subject $id.Publisher -KeyUsage DigitalSignature -CertStoreLocation Cert:\CurrentUser\My `
    -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}'
$cer = Join-Path $env:RUNNER_TEMP 'test.cer'
Export-Certificate -Cert $cert -FilePath $cer | Out-Null
Import-Certificate $cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
$sign = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\signtool.exe" | Sort-Object FullName | Select-Object -Last 1
& $sign.FullName sign /fd SHA256 /sha1 $cert.Thumbprint $test
if ($LASTEXITCODE) { throw 'signing failed' }
Add-AppxPackage $test
$pkg = Get-AppxPackage $id.IdentityName
"installed: $($pkg.PackageFullName)"
explorer.exe "shell:AppsFolder\$($pkg.PackageFamilyName)!App"

Start-Sleep 15
$p = Get-Process PowerMeter
"running from: $($p.Path)"
if ($p.Path -notlike '*WindowsApps*') { throw 'not running from the package' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [Windows.Automation.AutomationElement]
$w = $A::FromHandle($p.MainWindowHandle)
function Find([string]$name) { $w.FindFirst('Descendants', (New-Object Windows.Automation.PropertyCondition($A::AutomationIdProperty, $name))) }
$box = (Find 'AutoStart').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
"start with Windows: $($box.Current.ToggleState)"
foreach ($want in 'On', 'Off') {
    $box.Toggle(); Start-Sleep 3
    "after click: $($box.Current.ToggleState) - $((Find 'SaveMsg').Current.Name)"
    if ($box.Current.ToggleState -ne $want) { throw "expected $want" }
}
Start-Sleep 20
$csv = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'PowerMeter\history.csv'
Get-Content $csv
if ((Get-Content $csv).Count -lt 2) { throw 'nothing recorded' }
