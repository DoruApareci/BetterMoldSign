#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Path,
    [int] $ExpectedFileCount = 0,
    [string] $ExpectedVersion,
    [switch] $ExpectPinMiddleware,
    [switch] $FrameworkDependent
)

$ErrorActionPreference = 'Stop'
$installer = New-Object -ComObject WindowsInstaller.Installer
$msiPath = (Resolve-Path -LiteralPath $Path).ProviderPath
$database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($msiPath, 0))

function Read-MsiRows([string] $Query, [int] $Columns = 1) {
    $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($Query))
    try {
        $null = $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
        while ($record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)) {
            try {
                $fields = for ($index = 1; $index -le $Columns; $index++) {
                    $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, @($index))
                }
            } finally {
                [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)
            }
            ,@($fields)
        }
    } finally {
        $null = $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null)
        [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
    }
}

$tables = @(Read-MsiRows 'SELECT `Name` FROM `_Tables`' | ForEach-Object { $_[0] })
if ('ServiceInstall' -in $tables -or 'ServiceControl' -in $tables -or (!$FrameworkDependent -and 'CustomAction' -in $tables)) {
    throw 'The package contains a Windows service operation or a custom action.'
}
if ($FrameworkDependent) {
    $customActions = @(Read-MsiRows 'SELECT `Action` FROM `CustomAction`' | ForEach-Object { $_[0] })
    if (!$customActions.Count -or ($customActions | Where-Object { $_ -notmatch '^Wix4.*DotNetCompatibilityCheck.*_X(64|86)$' })) {
        throw 'Only the native WiX .NET compatibility check is allowed as an MSI custom action.'
    }
    $launchConditions = @(Read-MsiRows 'SELECT `Condition` FROM `LaunchCondition`' | ForEach-Object { $_[0] })
    if ('Installed OR (BMSDESKTOPRUNTIME = "0" AND BMSASPNETRUNTIME = "0")' -notin $launchConditions) { throw 'Missing required runtime launch condition.' }
    $x86Condition = 'Installed OR (BMSDESKTOPRUNTIMEX86 = "0" AND BMSASPNETRUNTIMEX86 = "0")'
    if ($ExpectPinMiddleware.IsPresent -ne ($x86Condition -in $launchConditions)) { throw 'The PIN helper must be guarded by matching x86 runtime checks.' }
}
if (Read-MsiRows 'SELECT `Value` FROM `Property` WHERE `Property` = ''ALLUSERS''') {
    throw 'The package is carrying a machine-wide installation context.'
}
$restart = Read-MsiRows 'SELECT `Value` FROM `Property` WHERE `Property` = ''MSIRESTARTMANAGERCONTROL'''
if ($restart -ne 'DisableShutdown') { throw 'Restart Manager shutdown is not disabled.' }
$upgradeCode = Read-MsiRows 'SELECT `Value` FROM `Property` WHERE `Property` = ''UpgradeCode'''
if ($upgradeCode -ne '{8B7D3759-05B4-4E9B-BAD6-B9E41BA7EF0B}') { throw 'Unexpected upgrade code.' }
$productVersion = Read-MsiRows 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductVersion'''
if ($ExpectedVersion -and $productVersion -ne $ExpectedVersion) { throw 'Unexpected product version.' }
$upgradeRows = @(Read-MsiRows 'SELECT `UpgradeCode`, `VersionMax`, `Attributes`, `ActionProperty` FROM `Upgrade`' 4)
$replaced = @($upgradeRows | Where-Object { $_[0] -eq $upgradeCode[0] -and $_[3] -eq 'WIX_UPGRADE_DETECTED' })
if ($replaced.Count -ne 1 -or $replaced[0][1] -ne $productVersion[0] -or ([int]$replaced[0][2] -band 2) -ne 0 -or ([int]$replaced[0][2] -band 512) -eq 0) {
    throw 'The installer must detect and replace older/same-version products in its upgrade family.'
}
$productIcon = Read-MsiRows 'SELECT `Value` FROM `Property` WHERE `Property` = ''ARPPRODUCTICON'''
$iconNames = @(Read-MsiRows 'SELECT `Name` FROM `Icon`' | ForEach-Object { $_[0] })
if ($productIcon -ne 'BetterMoldSign.ico' -or 'BetterMoldSign.ico' -notin $iconNames) {
    throw 'The Installed Apps entry must use the BetterMoldSign icon.'
}

$shortcuts = @(Read-MsiRows 'SELECT `Directory_`, `Target`, `Arguments`, `WkDir` FROM `Shortcut`' 4)
$shortcutIcons = @(Read-MsiRows 'SELECT `Icon_`, `IconIndex` FROM `Shortcut`' 2)
if ($shortcutIcons.Count -ne 2 -or ($shortcutIcons | Where-Object { $_[0] -ne 'BetterMoldSign.ico' -or $_[1] -ne '0' })) {
    throw 'Both shortcuts must use the BetterMoldSign icon.'
}
$start = @($shortcuts | Where-Object { $_[0] -eq 'ProgramMenuFolder' })
$startup = @($shortcuts | Where-Object { $_[0] -eq 'StartupFolder' })
if ($shortcuts.Count -ne 2 -or $start.Count -ne 1 -or $startup.Count -ne 1 -or
    $start[0][1] -ne '[#WinUIExecutable]' -or $start[0][2] -or $start[0][3] -ne 'INSTALLFOLDER' -or
    $startup[0][1] -ne '[#WinUIExecutable]' -or $startup[0][2] -ne '--background' -or $startup[0][3] -ne 'INSTALLFOLDER') {
    throw 'Expected foreground Start menu and background per-user Startup shortcuts.'
}

$installParent = Read-MsiRows 'SELECT `Directory_Parent` FROM `Directory` WHERE `Directory` = ''INSTALLFOLDER'''
if ($installParent -ne 'PerUserProgramFilesFolder') { throw 'Unexpected installation root.' }
$rememberedDirectory = @(Read-MsiRows 'SELECT `Property` FROM `AppSearch`' | ForEach-Object { $_[0] })
if ('INSTALLFOLDER' -notin $rememberedDirectory) { throw 'Repair and uninstall must restore the recorded installation directory.' }
$registry = @(Read-MsiRows 'SELECT `Root`, `Key`, `Name`, `Value`, `Component_` FROM `Registry`' 5)
if ($registry.Count -lt 3 -or ($registry | Where-Object { $_[0] -ne '1' -or $_[1] -notlike 'Software\BetterMoldSign\Installer*' })) {
    throw 'Installer registry writes must be confined to HKCU BetterMoldSign installer markers.'
}
$registration = @($registry | Where-Object { $_[1] -eq 'Software\BetterMoldSign\Installer' -and $_[4] -eq 'InstallRegistration' })
$registeredPath = @($registration | Where-Object { $_[2] -eq 'InstallDirectory' -and $_[3] -eq '[INSTALLFOLDER]' })
$registeredVersion = @($registration | Where-Object { $_[2] -eq 'InstalledVersion' -and $_[3] -eq '[ProductVersion]' })
if ($registration.Count -ne 2 -or $registeredPath.Count -ne 1 -or $registeredVersion.Count -ne 1) {
    throw 'Expected HKCU registrations for the install directory and installed version.'
}
$directories = @(Read-MsiRows 'SELECT `Directory` FROM `Directory`' | ForEach-Object { $_[0] })
$appDirectories = @($directories | Where-Object { $_ -eq 'INSTALLFOLDER' -or $_ -like 'D_*' } | Sort-Object)
$removals = @(Read-MsiRows 'SELECT `FileName`, `InstallMode`, `DirProperty` FROM `RemoveFile`' 3)
$cleanupDirectories = @($removals | ForEach-Object { $_[2] } | Sort-Object)
if (($removals | Where-Object { $_[0] -or $_[1] -ne '2' }) -or
    ($cleanupDirectories -join ',') -ne ($appDirectories -join ',')) {
    throw 'Uninstall must clean up every app directory and leave the shared Programs directory intact.'
}

$files = @(Read-MsiRows 'SELECT `FileName` FROM `File`' | ForEach-Object { $_[0] })
if (!$files.Count -or ($ExpectedFileCount -gt 0 -and $files.Count -ne $ExpectedFileCount) -or
    ($files | Where-Object { $_ -match 'appsettings\.Development\.json$|\.(pdb|pfx|p12|pem|key|cer|crt|jks|jar|db|sqlite3?|log)$' })) {
    throw 'Unexpected file list in the MSI cabinet.'
}
$pinModuleCount = @($files | Where-Object { $_ -match '(?:^|\|)eps2003csp11\.dll$' }).Count
if ($pinModuleCount -ne [int][bool] $ExpectPinMiddleware) {
    throw 'Unexpected PIN middleware count in the MSI cabinet.'
}
$helperDirectories = @(Read-MsiRows 'SELECT `DefaultDir` FROM `Directory`' | Where-Object { $_[0] -match '(?:^|\|)pin-admin-x86$' })
if ($helperDirectories.Count -ne [int][bool] $ExpectPinMiddleware) {
    throw 'The x86 PIN helper must be packaged only with its required middleware.'
}
$cabinets = @(Read-MsiRows 'SELECT `Cabinet` FROM `Media`' | ForEach-Object { $_[0] })
if (!$cabinets.Count -or ($cabinets | Where-Object { $_ -notlike '#*' })) { throw 'The package requires external cabinets.' }
$actions = @(Read-MsiRows 'SELECT `Action`, `Sequence` FROM `InstallExecuteSequence`' 2)
$initialize = ($actions | Where-Object { $_[0] -eq 'InstallInitialize' })[1]
$removeExisting = ($actions | Where-Object { $_[0] -eq 'RemoveExistingProducts' })[1]
$installFiles = ($actions | Where-Object { $_[0] -eq 'InstallFiles' })[1]
if (![int]$removeExisting -or [int]$removeExisting -le [int]$initialize -or [int]$removeExisting -ge [int]$installFiles) {
    throw 'Major upgrades must remove the previous build inside the installer transaction before copying files.'
}

Write-Host "MSI tables verified ($($files.Count) embedded files, per-user shortcuts, transactional upgrade)."
[void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
[void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
