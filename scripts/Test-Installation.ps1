#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$SetupPath, [Parameter(Mandatory)][string]$OfflineMsiPath,
      [Parameter(Mandatory)][string]$Version)
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This install/uninstall smoke test is restricted to disposable GitHub-hosted runners.'
}
$registration='HKCU:\Software\BetterMoldSign\Installer'
$local=[Environment]::GetFolderPath('LocalApplicationData')
$profileDirectory=Join-Path $local 'BetterMoldSign'
$sentinel=Join-Path $profileDirectory 'profile.db'
if((Test-Path -LiteralPath $registration) -or (Test-Path -LiteralPath $profileDirectory)) {
    throw 'An existing app or profile was found; refusing to replace it.'
}
$work=Join-Path $env:RUNNER_TEMP ('BetterMoldSign install check '+[guid]::NewGuid().ToString('N'))
$installDirectory=Join-Path $local 'Programs/BetterMoldSign'
$customDirectory=Join-Path $work 'App with spaces'
[void][IO.Directory]::CreateDirectory($profileDirectory)
[void][IO.Directory]::CreateDirectory($work)
# The installer must preserve opaque profile data without opening or rewriting it.
$data=[Text.Encoding]::UTF8.GetBytes('Disposable existing configuration: preserve every byte.')
[IO.File]::WriteAllBytes($sentinel,$data)
$setup=(Resolve-Path -LiteralPath $SetupPath).Path
$msi=(Resolve-Path -LiteralPath $OfflineMsiPath).Path
$msiexec=Join-Path ([Environment]::SystemDirectory) 'msiexec.exe'
$script:installerTimedOut=$false
function Invoke-Installer([string]$Executable,[string[]]$Arguments,[int]$TimeoutSeconds=180) {
    $start=[Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute=$false
    $start.CreateNoWindow=$true
    if([IO.Path]::GetFileName($Executable) -ieq 'msiexec.exe') {
        $encoded=foreach($argument in $Arguments) {
            if($argument -match '["\r\n]') { throw 'Invalid installer test argument.' }
            if($argument -match '^([A-Z][A-Z0-9_]*)=(.*)$') { $Matches[1]+'="'+$Matches[2]+'"' }
            elseif($argument.StartsWith('/')) { $argument }
            else { '"'+$argument+'"' }
        }
        $start.Arguments=$encoded -join ' '
    } else {
        foreach($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    }
    Write-Host "Starting installer: $([IO.Path]::GetFileName($Executable))"
    $process=[Diagnostics.Process]::Start($start)
    $elapsed=[Diagnostics.Stopwatch]::StartNew()
    try {
        while(!$process.WaitForExit(20000)) {
            Write-Host "Installer running for $([int]$elapsed.Elapsed.TotalSeconds) seconds."
            $latest=Get-ChildItem -LiteralPath $work -Filter '*.log' -File|Sort-Object LastWriteTime -Descending|Select-Object -First 1
            if($latest) { Get-Content -LiteralPath $latest.FullName -Tail 2|Write-Host }
            if($elapsed.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
                $script:installerTimedOut=$true
                $process.Kill($true)
                $null=$process.WaitForExit(10000)
                throw 'Installer smoke test timed out; its client process was stopped. Skipping competing cleanup installs.'
            }
        }
        if($process.ExitCode -notin 0,3010) { throw "Installer failed with code $($process.ExitCode). Logs: $work" }
    } finally { $process.Dispose() }
}
function Assert-Registration {
    $installed=Get-ItemProperty -LiteralPath $registration
    if($installed.InstalledVersion -ne $Version -or $installed.InstallDirectory.TrimEnd('\') -ine $installDirectory) {
        throw 'The install version or custom directory was not preserved.'
    }
    if(!([Convert]::ToHexString([IO.File]::ReadAllBytes($sentinel)) -ceq [Convert]::ToHexString($data))) { throw 'Installation modified profile data.' }
}
$runtimeRoot=Join-Path $env:ProgramFiles 'dotnet/shared'
$runtimes=@(Get-ChildItem -LiteralPath $runtimeRoot -Directory|ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Directory }|Where-Object Name -like '11.0.*'|ForEach-Object FullName)
try {
    Invoke-Installer $msiexec @('/i',$msi,'/qn','/norestart','/l*vx',(Join-Path $work 'offline.log'),"INSTALLFOLDER=$installDirectory") -TimeoutSeconds 600
    Assert-Registration
    if(!(Test-Path -LiteralPath (Join-Path $installDirectory 'coreclr.dll'))) { throw 'The offline MSI did not install its private runtime.' }
    Invoke-Installer $setup @('/install','/quiet','/norestart','/log',(Join-Path $work 'setup.log'),"InstallFolder=$installDirectory")
    Assert-Registration
    foreach($required in 'BetterMoldSign.WinUI.exe','Microsoft.ui.xaml.dll','DWriteCore.dll','e_sqlite3.dll','server/BetterMoldSign.Server.exe','update-host/BetterMoldSign.Updater.exe') {
        if(!(Test-Path -LiteralPath (Join-Path $installDirectory $required))) { throw "Missing installed component: $required" }
    }
    foreach($role in '', 'server', 'update-host') {
        $relative=if($role){"$role/coreclr.dll"}else{'coreclr.dll'}
        if(Test-Path -LiteralPath (Join-Path $installDirectory $relative)) { throw 'The small setup retained the old private runtime.' }
    }
    $entries=@(Get-ChildItem 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'|Get-ItemProperty|Where-Object {$_.DisplayName -eq 'BetterMoldSign' -and $_.SystemComponent -ne 1})
    if($entries.Count -ne 1) { throw 'Expected exactly one visible Installed Apps entry.' }
    $startup=Join-Path ([Environment]::GetFolderPath('Startup')) 'BetterMoldSign.lnk'
    if(!(Test-Path -LiteralPath $startup)) { throw 'The upgrade lost its startup shortcut.' }
    Invoke-Installer $setup @('/uninstall','/quiet','/norestart','/log',(Join-Path $work 'uninstall.log'))
    if((Test-Path -LiteralPath $registration) -or (Test-Path -LiteralPath (Join-Path $installDirectory 'BetterMoldSign.WinUI.exe'))) { throw 'Uninstall left the app registered or executable installed.' }
    # Older MSI-only builds did not remember manually overridden directories. Test the legacy default,
    # then verify custom-path installation/uninstall with the new directory-persistence authoring.
    $installDirectory=$customDirectory
    Invoke-Installer $setup @('/install','/quiet','/norestart','/log',(Join-Path $work 'custom.log'),"InstallFolder=$installDirectory")
    Assert-Registration
    if(!(Test-Path -LiteralPath (Join-Path $installDirectory 'BetterMoldSign.WinUI.exe'))) { throw 'The custom setup directory was not used.' }
    Invoke-Installer $setup @('/uninstall','/quiet','/norestart','/log',(Join-Path $work 'custom-uninstall.log'))
    if((Test-Path -LiteralPath $registration) -or (Test-Path -LiteralPath (Join-Path $installDirectory 'BetterMoldSign.WinUI.exe'))) { throw 'Custom-path uninstall left the app installed.' }
    if([Convert]::ToHexString([IO.File]::ReadAllBytes($sentinel)) -cne [Convert]::ToHexString($data)) { throw 'Uninstall modified profile data.' }
    foreach($runtime in $runtimes) { if(!(Test-Path -LiteralPath $runtime)) { throw 'Uninstall removed a pre-existing shared runtime.' } }
    Write-Host 'Installation smoke test passed: default MSI-only to setup migration, custom-directory setup/uninstall, runtime removal, startup, single app entry and preserved configuration/shared runtimes.'
} catch {
    foreach($log in Get-ChildItem -LiteralPath $work -Filter '*.log' -File) {
        Write-Host "Installer diagnostic log: $($log.Name)"
        Get-Content -LiteralPath $log.FullName -Tail 60 | Write-Host
    }
    throw
} finally {
    if(!$script:installerTimedOut -and (Test-Path -LiteralPath $registration)) {
        try { Invoke-Installer $setup @('/uninstall','/quiet','/norestart') } catch { Write-Warning $_ }
        if(Test-Path -LiteralPath $registration) {
            try { Invoke-Installer $msiexec @('/x',$msi,'/qn','/norestart') } catch { Write-Warning $_ }
        }
    }
    if(Test-Path -LiteralPath $sentinel) { Remove-Item -LiteralPath $sentinel }
}
