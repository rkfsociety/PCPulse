$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'Проверка разрешена только в чистом Windows runner GitHub Actions.'
}
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10}_is1'
$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PCPulse'
if ((Test-Path $key) -or (Test-Path $data)) { throw 'Профиль PCPulse уже существует.' }
$work = Join-Path ([IO.Path]::GetTempPath()) ('pcpulse-previous-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
$install = Join-Path $work 'Custom install path'
$exe = Join-Path $install 'PCPulse.exe'
$installed = $false
function Invoke-Bounded([string]$File, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit(180000)) { $process.Kill($true); throw "Тайм-аут $File." }
        if ($process.ExitCode -ne 0) { throw "$File завершился с кодом $($process.ExitCode)." }
    } finally { $process.Dispose() }
}
function Stop-TestApp {
    Get-CimInstance Win32_Process -Filter "Name = 'PCPulse.exe'" |
        Where-Object { $_.ExecutablePath -eq $exe } |
        ForEach-Object {
            $process = Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue
            if ($process) {
                $process.Kill()
                if (!$process.WaitForExit(10000)) { throw 'Тестовое приложение не завершилось.' }
            }
        }
}
function Uninstall-TestApp {
    Stop-TestApp
    $uninstaller = Get-ChildItem -LiteralPath $install -Filter 'unins*.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($uninstaller) { Invoke-Bounded $uninstaller.FullName @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART') }
}
try {
    foreach ($version in @('0.2.1', '0.1.5')) {
        $download = Join-Path $work $version
        [IO.Directory]::CreateDirectory($download) | Out-Null
        & gh release download "v$version" --repo rkfsociety/PCPulse --pattern 'PCPulse-Setup-x64.exe' --pattern 'SHA256SUMS.txt' --dir $download
        if ($LASTEXITCODE -ne 0) { throw "Не удалось загрузить $version." }
        $line = Get-Content (Join-Path $download 'SHA256SUMS.txt') | Where-Object { $_ -match '\s+\*?PCPulse-Setup-x64\.exe$' } | Select-Object -First 1
        $hash = ($line -split '\s+')[0]
        $old = Join-Path $download 'PCPulse-Setup-x64.exe'
        if ($hash -notmatch '^[a-fA-F0-9]{64}$' -or (Get-FileHash $old).Hash -ne $hash) { throw "Ошибка SHA256 $version." }
        $installed = $true
        Invoke-Bounded $old @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/DIR=$install")
        [IO.Directory]::CreateDirectory((Join-Path $data 'modules')) | Out-Null
        $sentinels = @((Join-Path $data 'settings-sentinel.txt'), (Join-Path $data 'modules\module-sentinel.txt'))
        foreach ($file in $sentinels) { [IO.File]::WriteAllText($file, 'preserve') }
        $package = Join-Path $download 'PCPulse-Setup-x64.exe'
        [IO.File]::Copy((Resolve-Path 'dist/PCPulse-Setup-x64.exe').Path, $package, $true)
        Invoke-Bounded 'powershell.exe' @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',
            (Join-Path $PSScriptRoot 'apply-update.ps1'),'-Installed','-ProcessId','2147483647',
            '-TargetExePath',$exe,'-PackagePath',$package,'-LogPath',(Join-Path $work 'update.log'))
        foreach ($file in $sentinels) {
            if ([IO.File]::ReadAllText($file) -ne 'preserve') { throw 'Данные пользователя изменены.' }
        }
        if (Test-Path "$exe.pending") { throw 'Запуск не подтверждён.' }
        Uninstall-TestApp
        $installed = $false
        if (Test-Path $exe) { throw 'Удаление тестовой установки не завершилось.' }
        Write-Host "Обновление с $version проверено."
    }
} finally {
    if ($installed) { Uninstall-TestApp }
    if ([IO.Path]::GetFileName($work) -match '^pcpulse-previous-[a-f0-9]{32}$' -and
        [IO.Path]::GetDirectoryName($work) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        [IO.Directory]::Delete($work, $true)
    }
    # Каталог отсутствовал до проверки и создан исключительно этим тестом.
    if (Test-Path $data) { [IO.Directory]::Delete($data, $true) }
}
