#requires -Version 7.4
[CmdletBinding()]
param(
    [string] $Version,
    [string] $PinMiddlewarePath,
    [switch] $Offline
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = Split-Path $PSScriptRoot
$sourceVersion = ([xml] (Get-Content -LiteralPath (Join-Path $repo 'Version.props') -Raw)).Project.PropertyGroup.Version
if ($sourceVersion -notmatch '^(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,4})$') {
    throw 'Version.props must define a numeric Major.Minor.Patch version for Windows Installer.'
}
if ($PSBoundParameters.ContainsKey('Version') -and $Version -cne $sourceVersion) {
    throw "Requested version '$Version' does not match '$sourceVersion' in Version.props."
}
$Version = $sourceVersion
$versionParts = [version] $Version
if ($versionParts.Major -gt 255 -or $versionParts.Minor -gt 255 -or $versionParts.Build -gt 65535) {
    throw 'Windows Installer requires version fields between 0.0.0 and 255.255.65535.'
}

$output = Join-Path $repo 'artifacts/installer'
if ($Offline) { $output = Join-Path $output 'offline' }
$work = Join-Path $output ('.build-' + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $work 'payload'
$build = Join-Path $work 'dotnet'
$wixVersion = '6.0.2'
$toolDirectory = Join-Path $repo 'artifacts/installer-tools'
$wix = Join-Path $toolDirectory 'wix.exe'
$pinModuleName = 'eps2003csp11.dll'
$pinModuleHash = '989BA3E6ADF82CC839FB8E390BDDE4A7B8E9F2F1105B76497A75F63CCE466707'
if ($PinMiddlewarePath) {
    if (!(Test-Path -LiteralPath $PinMiddlewarePath -PathType Leaf) -or
        (Get-FileHash -LiteralPath $PinMiddlewarePath -Algorithm SHA256).Hash -ne $pinModuleHash) {
        throw "-PinMiddlewarePath must point to the approved, hash-pinned $pinModuleName."
    }
    $PinMiddlewarePath = (Resolve-Path -LiteralPath $PinMiddlewarePath).ProviderPath
}

function Copy-Publish([string] $Source, [string] $Destination, [string] $Role) {
    foreach ($file in Get-ChildItem -LiteralPath $Source -Recurse -File -Force) {
        $relative = [IO.Path]::GetRelativePath($Source, $file.FullName)
        $first = ($relative -split '\\', 2)[0]
        if ($file.Name -eq 'appsettings.Development.json' -or $file.Extension -eq '.pdb' -or
            ($Role -eq 'desktop' -and ($first -in 'server', 'update-host', 'appsettings.json' -or $first -like 'BetterMoldSign.Server.*')) -or
            ($Role -eq 'server' -and $first -eq 'pin-admin-x86')) {
            continue
        }
        if ($file.Extension -in '.pfx', '.p12', '.pem', '.key', '.cer', '.crt', '.jks', '.jar', '.db', '.sqlite', '.sqlite3', '.log' -or
            ($file.Name -eq $pinModuleName -and ($Role -ne 'helper' -or $relative -ne "middleware\$pinModuleName"))) {
            throw "Unexpected installer payload: $relative"
        }
        $target = Join-Path $Destination $relative
        [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
}

function Assert-Runtime([string] $Directory, [string] $Executable, [int] $Machine, [string[]] $Frameworks, [switch] $ExactFrameworks) {
    $config = Get-Content -LiteralPath (Join-Path $Directory "$Executable.runtimeconfig.json") -Raw | ConvertFrom-Json
    $actualFrameworks = if ($Offline) { @($config.runtimeOptions.includedFrameworks) } else { @($config.runtimeOptions.framework) + @($config.runtimeOptions.frameworks) | Where-Object { $_ } }
    if (($Offline -and ($config.runtimeOptions.framework -or $config.runtimeOptions.frameworks)) -or
        (!$Offline -and ($config.runtimeOptions.includedFrameworks -or (Test-Path -LiteralPath (Join-Path $Directory 'coreclr.dll'))))) {
        throw "$Executable in $Directory has the wrong .NET deployment mode."
    }
    if ($ExactFrameworks -and $actualFrameworks.Count -ne $Frameworks.Count) {
        throw "$Executable in $Directory bundles unexpected .NET frameworks."
    }
    foreach ($framework in $Frameworks) {
        if ($framework -notin $actualFrameworks.name) {
            throw "$Executable in $Directory is missing the $framework runtime declaration."
        }
    }
    $images = if ($Offline) { @("$Executable.exe", 'coreclr.dll', 'hostfxr.dll') } else { @("$Executable.exe") }
    foreach ($image in $images) {
        $reader = [IO.BinaryReader]::new([IO.File]::OpenRead((Join-Path $Directory $image)))
        try {
            $reader.BaseStream.Position = 0x3c
            $header = $reader.ReadInt32()
            $reader.BaseStream.Position = $header
            if ($reader.ReadUInt32() -ne 0x00004550 -or $reader.ReadUInt16() -ne $Machine) {
                throw "$image in $Directory has the wrong architecture."
            }
        } finally { $reader.Dispose() }
    }
}

function Get-InstallerId([string] $RelativePath) {
    $bytes = [Text.Encoding]::UTF8.GetBytes('BetterMoldSign.LocalInstaller/' + $RelativePath.ToLowerInvariant())
    $hash = [Security.Cryptography.SHA256]::HashData($bytes)
    return [guid]::new([byte[]] $hash[0..15])
}

function Set-NeutralWinUiFileLanguages([string] $MsiPath) {
    # Preserve the WinUI binaries and localization files while normalizing their legacy MSI language fields.
    $runtimeFiles = foreach ($file in 'Microsoft.ui.xaml.dll', 'Microsoft.UI.Xaml.Phone.dll') {
        $file
        foreach ($locale in 'gd-gb', 'mi-NZ', 'ug-CN') { "$locale\$file.mui" }
    }
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $null
    try {
        $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($MsiPath, 1))
        foreach ($file in $runtimeFiles) {
            $id = 'F_' + (Get-InstallerId $file).ToString('N')
            $query = 'UPDATE `File` SET `Language` = ''0'' WHERE `File` = ''{0}''' -f $id
            $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($query))
            try {
                $null = $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
            } finally {
                $null = $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null)
                [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
            }
        }
        $null = $database.GetType().InvokeMember('Commit', 'InvokeMethod', $null, $database, $null)
    } finally {
        if ($database) { [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($database) }
        [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
    }
}

function New-PayloadAuthoring([IO.FileInfo[]] $Files, [string] $Destination) {
    $namespace = 'http://wixtoolset.org/schemas/v4/wxs'
    $xml = [xml] "<Wix xmlns='$namespace'><Fragment><ComponentGroup Id='PublishedFiles' /></Fragment></Wix>"
    $fragment = $xml.DocumentElement.FirstChild
    $group = $fragment.FirstChild
    $directoryIds = @{ '' = 'INSTALLFOLDER' }
    $root = $xml.CreateElement('DirectoryRef', $namespace)
    $root.SetAttribute('Id', 'INSTALLFOLDER')
    [void] $fragment.AppendChild($root)
    $directories = @{ '' = $root }
    $entryComponent = $null

    foreach ($file in $Files) {
        $relative = [IO.Path]::GetRelativePath($payload, $file.FullName)
        $directory = [IO.Path]::GetDirectoryName($relative)
        $parent = ''
        foreach ($name in ($directory -split '\\' | Where-Object { $_ })) {
            $path = if ($parent) { "$parent\$name" } else { $name }
            if (!$directories.ContainsKey($path)) {
                $id = 'D_' + (Get-InstallerId $path).ToString('N')
                $element = $xml.CreateElement('Directory', $namespace)
                $element.SetAttribute('Id', $id)
                $element.SetAttribute('Name', $name)
                [void] $directories[$parent].AppendChild($element)
                $directories[$path] = $element
                $directoryIds[$path] = $id
            }
            $parent = $path
        }

        $guid = Get-InstallerId $relative
        $id = $guid.ToString('N')
        $component = $xml.CreateElement('Component', $namespace)
        $component.SetAttribute('Id', "C_$id")
        $component.SetAttribute('Guid', $guid.ToString())
        $component.SetAttribute('Directory', $directoryIds[$directory])
        [void] $group.AppendChild($component)

        $resource = $xml.CreateElement('File', $namespace)
        if ($relative -eq 'BetterMoldSign.WinUI.exe') {
            $resource.SetAttribute('Id', 'WinUIExecutable')
            $entryComponent = $component
        } else {
            $resource.SetAttribute('Id', "F_$id")
        }
        $resource.SetAttribute('Source', $file.FullName)
        [void] $component.AppendChild($resource)

        # MSI requires an HKCU registry value as the key path of a per-user component.
        $key = $xml.CreateElement('RegistryValue', $namespace)
        $key.SetAttribute('Root', 'HKCU')
        $key.SetAttribute('Key', 'Software\BetterMoldSign\Installer\Files')
        $key.SetAttribute('Name', $id)
        $key.SetAttribute('Type', 'integer')
        $key.SetAttribute('Value', '1')
        $key.SetAttribute('KeyPath', 'yes')
        [void] $component.AppendChild($key)
    }

    foreach ($id in ($directoryIds.Values | Sort-Object)) {
        $remove = $xml.CreateElement('RemoveFolder', $namespace)
        $remove.SetAttribute('Id', "Remove_$id")
        $remove.SetAttribute('Directory', $id)
        $remove.SetAttribute('On', 'uninstall')
        [void] $entryComponent.AppendChild($remove)
    }
    $xml.Save($Destination)
}

Push-Location $repo
try {
    if (!(Test-Path -LiteralPath $wix -PathType Leaf)) {
        dotnet tool install wix --version $wixVersion --tool-path $toolDirectory
    }
    if ((& $wix --version) -notmatch "^$([regex]::Escape($wixVersion))\+") {
        throw "Expected WiX $wixVersion at $wix."
    }
    if (!$Offline) {
        foreach ($extension in 'WixToolset.BootstrapperApplications.wixext', 'WixToolset.Netfx.wixext') {
            if (!(Test-Path -LiteralPath (Join-Path $repo ".wix/extensions/$extension/$wixVersion"))) {
                & $wix extension add "$extension/$wixVersion"
            }
        }
    }

    $pinProperty = $PinMiddlewarePath.Replace('%', '%25').Replace(';', '%3B').Replace(',', '%2C')
    $buildProperties = @("-p:Version=$Version", "-p:PinMiddlewarePath=$pinProperty")
    $contained = $Offline.IsPresent.ToString().ToLowerInvariant()
    dotnet restore src/BetterMoldSign.WinUI --locked-mode "-p:SelfContained=$contained" --artifacts-path $build @buildProperties
    dotnet restore src/BetterMoldSign.Updater --locked-mode "-p:SelfContained=$contained" --artifacts-path $build @buildProperties
    $publishOptions = @('-c', 'Release', '--self-contained', $contained, '--no-restore', '--artifacts-path', $build,
        '-p:DebugSymbols=false', '-p:DebugType=None') + $buildProperties
    $desktopPublish = Join-Path $work 'winui'
    $serverPublish = Join-Path $work 'server'
    $helperPublish = Join-Path $work 'helper'
    $updaterPublish = Join-Path $work 'updater'
    dotnet publish src/BetterMoldSign.WinUI @publishOptions -r win-x64 -o $desktopPublish
    dotnet publish src/BetterMoldSign.Server @publishOptions -r win-x64 -o $serverPublish
    if ($PinMiddlewarePath) {
        dotnet publish src/BetterMoldSign.Server @publishOptions -r win-x86 -o $helperPublish
    }
    dotnet publish src/BetterMoldSign.Updater @publishOptions -r win-x64 -o $updaterPublish

    $server = Join-Path $payload 'server'
    $helper = Join-Path $server 'pin-admin-x86'
    $updater = Join-Path $payload 'update-host'
    Copy-Publish $desktopPublish $payload 'desktop'
    Copy-Publish $serverPublish $server 'server'
    if ($PinMiddlewarePath) { Copy-Publish $helperPublish $helper 'helper' }
    Copy-Publish $updaterPublish $updater 'updater'
    $desktopFrameworks = @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App')
    $serverFrameworks = $desktopFrameworks + 'Microsoft.AspNetCore.App'
    Assert-Runtime $payload 'BetterMoldSign.WinUI' 0x8664 $desktopFrameworks
    Assert-Runtime $server 'BetterMoldSign.Server' 0x8664 $serverFrameworks
    if ($PinMiddlewarePath) { Assert-Runtime $helper 'BetterMoldSign.Server' 0x014c $serverFrameworks }
    Assert-Runtime $updater 'BetterMoldSign.Updater' 0x8664 'Microsoft.NETCore.App' -ExactFrameworks
    foreach ($required in 'App.xbf', 'BetterMoldSign.WinUI.pri', 'Assets/BetterMoldSign.ico', 'Assets/BetterMoldSign.png', 'Microsoft.ui.xaml.dll', 'Microsoft.WindowsAppRuntime.dll',
        'DWriteCore.dll', 'e_sqlite3.dll',
        'server/THIRD_PARTY_NOTICES.md', 'licenses/Microsoft.WindowsAppSDK/LICENSE.txt', 'licenses/Microsoft.WindowsAppSDK/NOTICE.txt',
        'ro/BetterMoldSign.Core.resources.dll', 'ru/BetterMoldSign.Core.resources.dll',
        'server/ro/BetterMoldSign.Core.resources.dll', 'server/ru/BetterMoldSign.Core.resources.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $payload $required) -PathType Leaf)) {
            throw "Missing installer payload: $required"
        }
    }
    $stagedPinModule = Join-Path $helper "middleware/$pinModuleName"
    if ($Offline) {
        foreach ($required in 'System.Windows.Forms.dll', 'server/PresentationFramework.dll', 'server/Microsoft.AspNetCore.dll') {
            if (!(Test-Path -LiteralPath (Join-Path $payload $required))) { throw "Missing offline runtime: $required" }
        }
    }
    if ($PinMiddlewarePath) {
        foreach ($required in 'ro/BetterMoldSign.Core.resources.dll', 'ru/BetterMoldSign.Core.resources.dll') {
            if (!(Test-Path -LiteralPath (Join-Path $helper $required) -PathType Leaf)) {
                throw "Missing PIN helper payload: $required"
            }
        }
        if ((Get-FileHash -LiteralPath $stagedPinModule -Algorithm SHA256).Hash -ne $pinModuleHash) {
            throw 'The staged PIN helper contains an unexpected middleware binary.'
        }
    } elseif (Test-Path -LiteralPath $stagedPinModule) {
        throw 'The staged PIN helper contains middleware that was not explicitly supplied.'
    }

    $files = @(Get-ChildItem -LiteralPath $payload -Recurse -File -Force | Sort-Object FullName)
    if ($files.Name -match '^(onnxruntime|DirectML|Microsoft\.Windows\.AI\..*|Microsoft\.Windows\.Search)\.dll$') {
        throw 'Unused Windows App SDK AI/search components entered the installer payload.'
    }
    $fragment = Join-Path $work 'PublishedFiles.wxs'
    New-PayloadAuthoring $files $fragment
    $msiName = "BetterMoldSign-$Version-win-x64.msi"
    $builtMsi = Join-Path $work $msiName
    $frameworkDependent = [int] !$Offline
    $extensions = if ($Offline) { @() } else { @('-ext', 'WixToolset.Netfx.wixext') }
    & $wix build -arch x64 @extensions -d "ProductVersion=$Version" -d "FrameworkDependent=$frameworkDependent" -d "IncludeX86=$([int][bool]$PinMiddlewarePath)" -intermediatefolder (Join-Path $work 'wix') `
        -pdbtype none 'installer/BetterMoldSign.wxs' $fragment -out $builtMsi
    Set-NeutralWinUiFileLanguages $builtMsi
    & "$PSScriptRoot/Test-Installer.ps1" -Path $builtMsi -ExpectedFileCount $files.Count -ExpectedVersion $Version `
        -ExpectPinMiddleware:([bool] $PinMiddlewarePath) -FrameworkDependent:(!$Offline)
    $package = $builtMsi
    if (!$Offline) {
        $package = Join-Path $work "BetterMoldSign-$Version-win-x64-setup.exe"
        & "$PSScriptRoot/Build-Setup.ps1" -MsiPath $builtMsi -Version $Version -OutputPath $package -WorkDirectory $work -IncludeX86:([bool]$PinMiddlewarePath)
        if ((Get-Item -LiteralPath $package).Length -gt 59484842) { throw 'The setup exceeded the threefold size-reduction budget.' }
    }
    $packageName = Split-Path -Leaf $package
    $sha256 = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksums = Join-Path $work 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($checksums, "$sha256  $packageName`n")
    $finalPackage = Join-Path $output $packageName
    Move-Item -LiteralPath $package -Destination $finalPackage -Force
    Move-Item -LiteralPath $checksums -Destination (Join-Path $output 'SHA256SUMS.txt') -Force
    $file = Get-Item -LiteralPath $finalPackage
    [pscustomobject] @{ Path = $file.FullName; Bytes = $file.Length; SHA256 = $sha256 }

    $resolvedWork = (Resolve-Path -LiteralPath $work).ProviderPath
    $resolvedOutput = (Resolve-Path -LiteralPath $output).ProviderPath
    if ($resolvedWork.StartsWith($resolvedOutput + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $resolvedWork) -match '^\.build-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolvedWork -Recurse -Force
    }
} finally {
    Pop-Location
}
