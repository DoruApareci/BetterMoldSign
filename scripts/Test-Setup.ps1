#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Version,
      [Parameter(Mandatory)][string]$WorkDirectory, [switch]$IncludeX86)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$repo=Split-Path $PSScriptRoot
& (Join-Path $repo 'artifacts/installer-tools/wix.exe') burn extract $Path -oba $WorkDirectory
$manifestPath=Join-Path $WorkDirectory 'manifest.xml'
if(!(Test-Path -LiteralPath $manifestPath)) { throw 'The setup has no Burn manifest.' }
$xml=[xml](Get-Content -LiteralPath $manifestPath -Raw)
$registration=$xml.SelectSingleNode('//*[local-name()="Registration"]')
if($registration.PerMachine -ne 'no' -or $registration.Version -ne $Version) { throw 'Expected a per-user bundle of the requested version.' }
$prerequisites=Get-Content -LiteralPath (Join-Path $repo 'installer/prerequisites.json') -Raw|ConvertFrom-Json
$packages=@($xml.SelectNodes('//*[local-name()="Chain"]/*'))
$expected=@($prerequisites.packages|Where-Object {$_.platform -eq 'x64' -or $IncludeX86})
if($packages.Count -ne $expected.Count+1 -or $packages[-1].LocalName -ne 'MsiPackage' -or $packages[-1].Id -ne 'Application' -or $packages[-1].PerMachine -ne 'no') {
    throw 'The application must be installed per-user after all prerequisites.'
}
$hiddenMsi=$packages[-1].SelectSingleNode('*[local-name()="MsiProperty" and @Id="ARPSYSTEMCOMPONENT"]')
if($hiddenMsi.Value -ne '1') { throw 'The bundled MSI must be hidden to avoid duplicate Installed Apps entries.' }
foreach($package in $expected) {
    $exe=@($packages|Where-Object Id -eq $package.id)
    $payload=@($xml.SelectNodes('//*[local-name()="Payload"]')|Where-Object DownloadUrl -eq $package.url)
    if($exe.Count -ne 1 -or $exe[0].LocalName -ne 'ExePackage' -or $exe[0].Permanent -ne 'yes' -or $exe[0].PerMachine -ne 'yes' -or
       $exe[0].DetectCondition -ne "$($package.id) >= v$($prerequisites.version)" -or $exe[0].InstallArguments -ne '/install /quiet /norestart' -or
       $payload.Count -ne 1 -or $payload[0].Hash -ine $package.sha512 -or $payload[0].Packaging -ne 'external') {
        throw "Invalid prerequisite detection, scope, integrity or download metadata: $($package.id)"
    }
}
$embedded=@($xml.SelectNodes('//*[local-name()="Payload"]')|Where-Object FilePath -like '*.msi')
if($embedded.Count -ne 1 -or $embedded[0].Packaging -ne 'embedded') { throw 'The application MSI must be embedded in the setup.' }
Write-Host 'Setup verified: native bootstrapper, embedded app, remote hash-pinned prerequisites, per-user app, permanent shared runtimes.'
