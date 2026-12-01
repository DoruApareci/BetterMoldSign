#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$OutputPath,
    [Parameter(Mandatory)][string]$WorkDirectory,
    [switch]$IncludeX86
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$repo=Split-Path $PSScriptRoot
$wix=Join-Path $repo 'artifacts/installer-tools/wix.exe'
$manifest=Get-Content -LiteralPath (Join-Path $repo 'installer/prerequisites.json') -Raw|ConvertFrom-Json
if($manifest.version -notmatch '^11\.0\.[0-9]+$') { throw 'Expected pinned .NET 11 runtime prerequisites.' }
$cache=Join-Path $repo 'artifacts/installer-prerequisites'
[void][IO.Directory]::CreateDirectory($cache)
$xml=[xml]'<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs" xmlns:netfx="http://wixtoolset.org/schemas/v4/wxs/netfx"><Fragment><PackageGroup Id="DotNetPrerequisites" /></Fragment></Wix>'
$ns=$xml.DocumentElement.NamespaceURI
$fragment=$xml.DocumentElement.FirstChild
$group=$fragment.FirstChild
$major=([version]$manifest.version).Major
foreach($package in $manifest.packages) {
    if($package.platform -eq 'x86' -and !$IncludeX86) { continue }
    $uri=[uri]$package.url
    if($uri.Scheme -ne 'https' -or $uri.Host -ne 'builds.dotnet.microsoft.com' -or $uri.Port -ne 443 -or $uri.UserInfo -or $uri.Query -or $uri.Fragment -or
       $package.sha512 -notmatch '^[a-fA-F0-9]{128}$' -or $package.platform -notin 'x64','x86' -or $package.runtime -notin 'desktop','aspnet' -or $package.id -notmatch '^(Desktop|AspNet)X(64|86)$') {
        throw 'Invalid runtime prerequisite metadata.'
    }
    $file=Join-Path $cache ([IO.Path]::GetFileName($uri.AbsolutePath))
    if(!(Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file -Algorithm SHA512).Hash -ine $package.sha512) {
        $partial=$file+'.partial'
        try {
            Invoke-WebRequest -Uri $uri -OutFile $partial -TimeoutSec 180
            if((Get-FileHash -LiteralPath $partial -Algorithm SHA512).Hash -ine $package.sha512) { throw 'The Microsoft runtime download failed its pinned SHA-512 check.' }
            Move-Item -LiteralPath $partial -Destination $file -Force
        } finally { if(Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial } }
    }
    $search=$xml.CreateElement('netfx','DotNetCoreSearch','http://wixtoolset.org/schemas/v4/wxs/netfx')
    foreach($attribute in @{Id="Find$($package.id)";Variable=$package.id;RuntimeType=$package.runtime;Platform=$package.platform;MajorVersion="$major"}.GetEnumerator()) { $search.SetAttribute($attribute.Key,$attribute.Value) }
    [void]$fragment.AppendChild($search)
    $exe=$xml.CreateElement('ExePackage',$ns)
    foreach($attribute in @{Id=$package.id;DetectCondition="$($package.id) >= v$($manifest.version)";PerMachine='yes';Permanent='yes';Vital='yes';Cache='remove';InstallArguments='/install /quiet /norestart'}.GetEnumerator()) { $exe.SetAttribute($attribute.Key,$attribute.Value) }
    $payload=$xml.CreateElement('ExePackagePayload',$ns)
    foreach($attribute in @{SourceFile=$file;DownloadUrl=$package.url;Compressed='no'}.GetEnumerator()) { $payload.SetAttribute($attribute.Key,$attribute.Value) }
    [void]$exe.AppendChild($payload)
    [void]$group.AppendChild($exe)
}
$fragmentPath=Join-Path $WorkDirectory 'Prerequisites.wxs'
$xml.Save($fragmentPath)
Push-Location $repo
try {
    & $wix build -arch x64 -ext WixToolset.BootstrapperApplications.wixext -ext WixToolset.Netfx.wixext -pdbtype none `
        -d "ProductVersion=$Version" -d "ApplicationMsi=$MsiPath" -intermediatefolder (Join-Path $WorkDirectory 'bundle') `
        installer/Setup.wxs $fragmentPath -out $OutputPath
    & "$PSScriptRoot/Test-Setup.ps1" -Path $OutputPath -Version $Version -WorkDirectory (Join-Path $WorkDirectory 'bundle-check') -IncludeX86:$IncludeX86
} finally { Pop-Location }
