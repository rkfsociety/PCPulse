param([switch]$SkipInstaller)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$work = Join-Path $tempRoot ('PCPulse update test ' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$work = (Resolve-Path $work).Path
if (![IO.Path]::GetDirectoryName($work).Equals($tempRoot.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Unexpected test directory.'
}
$target = Join-Path $work 'PCPulse.exe'
$package = Join-Path $work 'PCPulse-win-x64.exe'
$log = Join-Path $work 'update.log'
$installDir = Join-Path $work 'Custom install path'
$dataSentinel = $null
$testInstall = $false
function Stop-TestApplication {
    Get-CimInstance Win32_Process -Filter "Name = 'PCPulse.exe'" |
        Where-Object { $_.ExecutablePath -eq (Join-Path $installDir 'PCPulse.exe') } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}
try {
    # A non-GUI executable exits immediately without acknowledging startup.
    Copy-Item "$env:WINDIR\System32\where.exe" $target
    Copy-Item "$env:WINDIR\System32\hostname.exe" $package
    $original = (Get-FileHash $target).Hash
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'apply-update.ps1') `
        -ProcessId 2147483647 -PackagePath $package -TargetExePath $target -LogPath $log
    if ($LASTEXITCODE -eq 0 -or (Get-FileHash $target).Hash -ne $original -or (Test-Path "$target.pending")) {
        throw 'Rollback failed.'
    }

    Copy-Item $target "$target.previous" -Force
    Set-Content "$target.pending" 'interrupted' -NoNewline
    Copy-Item "$env:WINDIR\System32\hostname.exe" $target -Force
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'apply-update.ps1') `
        -Recover -TargetExePath $target -LogPath $log
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash $target).Hash -ne $original -or (Test-Path "$target.pending")) {
        throw 'Interrupted update recovery failed.'
    }
    if (!$SkipInstaller) {
        $uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10}_is1'
        if (Test-Path $uninstallKey) { throw 'PCPulse is already installed. Use -SkipInstaller on this machine.' }
        $setup = Join-Path $root 'dist\PCPulse-Setup-x64.exe'
        $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=`"$installDir`"")
        $process = Start-Process $setup -ArgumentList $arguments -Wait -PassThru
        $testInstall = $true
        if ($process.ExitCode -ne 0) { throw "Install failed: $($process.ExitCode)" }
        $installedExe = Join-Path $installDir 'PCPulse.exe'
        if (!(Test-Path $installedExe) -or !(Test-Path (Join-Path $installDir 'pcpulse-install.ini'))) {
            throw 'Installed files missing.'
        }
        $smoke = Start-Process $installedExe -ArgumentList '--startup-smoke-test' -Wait -PassThru
        if ($smoke.ExitCode -ne 0) { throw 'Installed startup failed.' }
        $dataDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PCPulse'
        New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
        $dataSentinel = Join-Path $dataDir ('update-test-' + [Guid]::NewGuid().ToString('N') + '.txt')
        Set-Content -LiteralPath $dataSentinel -Value 'preserve'
        $updatePackage = Join-Path $work 'PCPulse-Setup-x64.exe'
        Copy-Item $setup $updatePackage
        & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'apply-update.ps1') `
            -Installed -ProcessId 2147483647 -PackagePath $updatePackage -TargetExePath $installedExe -LogPath $log
        if ($LASTEXITCODE -ne 0 -or (Test-Path "$installedExe.pending") -or !(Test-Path $dataSentinel)) {
            throw "Installed update failed. Log: $(Get-Content $log -Raw)"
        }
        Stop-TestApplication
        $uninstaller = Get-ChildItem -LiteralPath $installDir -Filter 'unins*.exe' | Select-Object -First 1
        if (!$uninstaller) { throw 'Uninstaller missing.' }
        $process = Start-Process $uninstaller.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait -PassThru
        if ($process.ExitCode -ne 0 -or (Test-Path $installedExe)) { throw 'Uninstall failed.' }
        if (!(Test-Path $dataSentinel)) { throw 'Uninstall removed user data.' }
        $testInstall = $false
        $process = Start-Process $setup -ArgumentList $arguments -Wait -PassThru
        $testInstall = $true
        if ($process.ExitCode -ne 0 -or !(Test-Path $installedExe) -or !(Test-Path $dataSentinel)) {
            throw 'Reinstallation did not preserve user data.'
        }
        $uninstaller = Get-ChildItem -LiteralPath $installDir -Filter 'unins*.exe' | Select-Object -First 1
        if (!$uninstaller) { throw 'Reinstallation uninstaller missing.' }
        $process = Start-Process $uninstaller.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait -PassThru
        if ($process.ExitCode -ne 0 -or (Test-Path $installedExe) -or !(Test-Path $dataSentinel)) {
            throw 'Second uninstall failed or removed user data.'
        }
        $testInstall = $false
    }
    Write-Host 'Windows update tests passed.'
} finally {
    if ($testInstall) {
        Stop-TestApplication
        $uninstaller = Get-ChildItem -LiteralPath $installDir -Filter 'unins*.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($uninstaller) { Start-Process $uninstaller.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait }
    }
    if ($dataSentinel -and (Test-Path -LiteralPath $dataSentinel)) { Remove-Item -LiteralPath $dataSentinel -Force }
    if ([IO.Path]::GetDirectoryName($work).Equals($tempRoot.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($work) -match '^PCPulse update test [0-9a-f]{32}$') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
