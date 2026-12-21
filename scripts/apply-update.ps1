[CmdletBinding()]
param(
    [int]$ProcessId,
    [string]$PackagePath,
    [Parameter(Mandatory)][string]$TargetExePath,
    [Parameter(Mandatory)][string]$LogPath,
    [switch]$Recover,
    [switch]$Installed
)

$ErrorActionPreference = 'Stop'
$backup = "$TargetExePath.previous"
$pending = "$TargetExePath.pending"
$healthy = "$TargetExePath.healthy"
$lockPath = "$TargetExePath.update-lock"
$lock = $null
$child = $null
function Write-UpdateLog([string]$Message) {
    try {
        [IO.Directory]::CreateDirectory((Split-Path -Parent $LogPath)) | Out-Null
        [IO.File]::AppendAllText($LogPath, "[$([DateTime]::Now.ToString('s'))] [updater] $Message`r`n")
    } catch { Write-Error "Не удалось записать журнал обновления: $_" -ErrorAction Continue }
}
function Restore-Previous {
    if (!(Test-Path -LiteralPath $backup -PathType Leaf)) { throw 'Резервная копия отсутствует.' }
    Copy-Item -LiteralPath $backup -Destination "$TargetExePath.restore" -Force
    if (Test-Path -LiteralPath $TargetExePath) {
        [IO.File]::Replace("$TargetExePath.restore", $TargetExePath, [System.Management.Automation.Language.NullString]::Value)
    } else {
        [IO.File]::Move("$TargetExePath.restore", $TargetExePath)
    }
    Remove-Item -LiteralPath $pending -Force
    if (Test-Path -LiteralPath $healthy) { Remove-Item -LiteralPath $healthy -Force }
    Write-UpdateLog 'Предыдущая версия восстановлена.'
}
function Start-Target([string]$Token) {
    $info = [Diagnostics.ProcessStartInfo]::new($TargetExePath)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    if ($Token) {
        $info.Arguments = "--update-ack $Token"
    }
    return [Diagnostics.Process]::Start($info)
}

try {
    $lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
    if ($Recover) {
        if (Test-Path -LiteralPath $pending) {
            Restore-Previous
            Start-Target '' | Out-Null
        }
        exit 0
    }

    if (Test-Path -LiteralPath $pending) { throw 'Обнаружено незавершённое обновление.' }
    if ($ProcessId -le 0) { throw 'Не указан процесс PCPulse.' }
    $process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if ($null -ne $process -and !$process.WaitForExit(60000)) { throw 'PCPulse не завершился за 60 секунд.' }
    if (!(Test-Path -LiteralPath $PackagePath -PathType Leaf)) { throw 'Файл обновления не найден.' }
    if (!(Test-Path -LiteralPath $TargetExePath -PathType Leaf)) { throw 'Текущая версия не найдена.' }
    $packageName = [IO.Path]::GetFileName($PackagePath)
    if (($Installed -and $packageName -ine 'PCPulse-Setup-x64.exe') -or
        (!$Installed -and $packageName -ine 'PCPulse-win-x64.exe')) { throw 'Пакет не соответствует режиму установки.' }
    Copy-Item -LiteralPath $TargetExePath -Destination $backup -Force
    $token = [Guid]::NewGuid().ToString('N')
    [IO.File]::WriteAllText($pending, $token)
    if (Test-Path -LiteralPath $healthy) { Remove-Item -LiteralPath $healthy -Force }

    if ([IO.Path]::GetFileName($PackagePath) -ieq 'PCPulse-Setup-x64.exe') {
        $install = Start-Process -FilePath $PackagePath -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/DIR="' + (Split-Path -Parent $TargetExePath) + '"')) -PassThru
        if (!$install.WaitForExit(180000)) {
            & taskkill.exe /PID $install.Id /T /F | Out-Null
            if ($LASTEXITCODE -ne 0 -or !$install.WaitForExit(10000)) {
                Write-UpdateLog 'Установщик ещё работает. Восстановление отложено.'
                exit 1
            }
            throw 'Превышено время ожидания установщика.'
        }
        if ($install.ExitCode -ne 0) { throw "Установщик завершился с кодом $($install.ExitCode)." }
    } elseif ([IO.Path]::GetFileName($PackagePath) -ieq 'PCPulse-win-x64.exe') {
        Copy-Item -LiteralPath $PackagePath -Destination "$TargetExePath.new" -Force
        [IO.File]::Replace("$TargetExePath.new", $TargetExePath, [System.Management.Automation.Language.NullString]::Value)
    } else { throw 'Неизвестный тип пакета обновления.' }

    $child = Start-Target $token
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($child.HasExited) { throw 'Новая версия завершилась до подтверждения запуска.' }
        if ((Test-Path -LiteralPath $healthy) -and [IO.File]::ReadAllText($healthy) -eq $token) {
            Remove-Item -LiteralPath $pending -Force
            Remove-Item -LiteralPath $backup -Force
            Remove-Item -LiteralPath $healthy -Force
            Remove-Item -LiteralPath $PackagePath -Force -ErrorAction SilentlyContinue
            Write-UpdateLog 'Обновление успешно подтверждено.'
            exit 0
        }
        Start-Sleep -Milliseconds 250
    }
    throw 'Новая версия не подтвердила запуск за 60 секунд.'
} catch {
    Write-UpdateLog "Ошибка обновления: $($_.Exception.Message)"
    if ($null -ne $lock -and (Test-Path -LiteralPath $pending)) {
        try {
            if ($null -ne $child -and !$child.HasExited) { $child.Kill(); $child.WaitForExit(10000) | Out-Null }
            Restore-Previous
            Start-Target '' | Out-Null
        } catch { Write-UpdateLog "Ошибка восстановления: $($_.Exception.Message)" }
    }
    exit 1
} finally {
    if ($null -ne $lock) { $lock.Dispose() }
}
