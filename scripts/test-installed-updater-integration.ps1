param([ValidateSet('Success','RejectHealth','LegacyCap3Success','LegacyCap3RejectHealth')][string]$Scenario = 'Success')
$ErrorActionPreference = 'Stop'
# Внешний helper из checkout, официальные A/B. Никаких пользовательских ПК,
# произвольных версий/путей или подменённых API/подтверждений успеха.
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'rkfsociety/PCPulse' -or [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) {
    throw 'Интеграционная проверка разрешена только в выделенном Windows runner PCPulse.'
}
$Product = 'PCPulse'
$AppId = '7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10'
$SetupName = 'PCPulse-Setup-x64.exe'
$Executable = 'PCPulse.exe'
$MaxSetupBytes = 536870912L
$legacyCap3 = $Scenario -cin @('LegacyCap3Success','LegacyCap3RejectHealth')
$rejectHealth = $Scenario -cin @('RejectHealth','LegacyCap3RejectHealth')
$previous = if ($legacyCap3) { '0.2.23' } else { '0.2.22' }
$version = if ($legacyCap3) { '0.2.24' } else { '0.2.23' }
$seedVersions = if ($legacyCap3) { @('0.2.21','0.2.22','0.2.23') } else { @($previous) }
# Не переиспользовать mutable latest. Пакеты сверяются с отдельным закреплённым SHA.
$fixtures = @{
    '0.2.21' = @{ hash = '7a1f7bf54654482a802d45fb550c12c4e316dea629273e5d6503280bc28577c6'; size = 34036064L }
    '0.2.24' = @{ hash = 'da28312a50d149dd55bb3049b96fc2ce0c1f81411e3c19f6d117ae603472222e'; size = 34048191L }
    '0.2.22' = @{ hash = '5133f998fb6c7cf576bd44181fd755ce279aceff1e07720042b9e3d8454503cc'; size = 34039088L }
    '0.2.23' = @{ hash = 'ab9060884b9aed6ec0e6b2fe8fe4714b0475cf40cd798bd85618576e93ba05b7'; size = 34056315L }
}
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$AppId}_is1"
$dataProfile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PCPulse'
$cacheRoot = Join-Path $dataProfile 'Updates\rollback-v1'
$logs = Join-Path $dataProfile 'Logs'
$helperPath = Join-Path $PSScriptRoot 'installed-update.ps1'
if (Test-Path -LiteralPath $key -ErrorAction Stop) { throw 'Runner уже имеет регистрацию PCPulse.' }
if ([IO.Directory]::Exists($dataProfile) -or [IO.File]::Exists($dataProfile)) { throw 'Runner уже имеет профиль PCPulse.' }
if (@(Get-Process -Name PCPulse -ErrorAction SilentlyContinue).Count -ne 0) { throw 'Runner уже имеет процесс PCPulse.' }
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($helperPath, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
# Тот же код проверки/публикации пары, что и у helper, без запуска его main.
foreach ($name in @('Test-AbsoluteWindowsPath','Get-Registration','Get-Sha256','Test-StrictVersion','Assert-RegularPath',
    'Open-SafeDirectory','Read-BoundedJson','Write-AtomicJson','New-SetupReceipt','Assert-SetupReceipt',
    'Assert-SetupBytes','Copy-SetupBytes','Read-CachePair','Read-ExactCachePair','Write-CachePair','Save-VerifiedSetup',
    'Save-BoundedDownload','Assert-InstalledVersion')) {
    $function = @($ast.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false))
    if ($function.Count -ne 1) { throw "Нет единственной функции $name." }
    Invoke-Expression $function[0].Extent.Text
}
function Assert-True([bool]$condition, [string]$message) {
    if (!$condition) { throw $message }
}
$runnerRoot = Open-SafeDirectory $env:RUNNER_TEMP $false
$work = Join-Path $runnerRoot ('pcpulse-installed-helper-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Directory]::Exists($work) -or [IO.File]::Exists($work)) { throw 'Каталог fixture уже существует.' }
Open-SafeDirectory $work $true | Out-Null
$target = Join-Path $work 'Custom install path'
$targetExe = Join-Path $target $Executable
$helper = $null
$settled = $false
function Get-PinnedSetup([string]$releaseVersion) {
    $pin = $fixtures[$releaseVersion]
    if ($null -eq $pin) { throw 'Неизвестная версия fixture.' }
    $folder = Join-Path $work $releaseVersion
    Open-SafeDirectory $folder $true | Out-Null
    $metadata = & gh release view "v$releaseVersion" --repo rkfsociety/PCPulse --json tagName,isDraft,isPrerelease
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать официальный релиз fixture.' }
    $release = $metadata | ConvertFrom-Json
    Assert-True ($release.tagName -ceq "v$releaseVersion" -and $release.isDraft -eq $false -and $release.isPrerelease -eq $false) 'Неверный стабильный релиз.'
    & gh release download "v$releaseVersion" --repo rkfsociety/PCPulse --pattern $SetupName --pattern 'SHA256SUMS.txt' --dir $folder | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось скачать официальную пару fixture.' }
    $file = Join-Path $folder $SetupName
    $sidecar = Join-Path $folder 'SHA256SUMS.txt'
    Assert-RegularPath $file $false
    Assert-RegularPath $sidecar $false
    $sumSize = ([IO.FileInfo]::new($sidecar)).Length
    Assert-True (([IO.FileInfo]::new($file)).Length -eq $pin.size -and $sumSize -ge 1 -and $sumSize -le 8192) 'Некорректный размер fixture.'
    $sumPattern = '^([a-fA-F0-9]{64})\s+\*?' + [regex]::Escape($SetupName) + '\s*$'
    $sumLines = @(([IO.File]::ReadAllText($sidecar, [Text.UTF8Encoding]::new($false, $true))) -split "\n" |
        Where-Object { $_ -cmatch $sumPattern })
    Assert-True ($sumLines.Count -eq 1) 'Нет единственной точной строки setup в SHA256SUMS.txt.'
    $checksum = [regex]::Match($sumLines[0], $sumPattern).Groups[1].Value
    Assert-True ($checksum -ieq $pin.hash -and (Get-Sha256 $file) -ieq $pin.hash) 'SHA fixture не совпадает с закреплённой суммой.'
    $actualVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($file)
    $expectedVersion = [version]($releaseVersion + '.0')
    Assert-True ($actualVersion.ProductVersion.Trim() -ceq $releaseVersion -and
        $actualVersion.FileMajorPart -eq $expectedVersion.Major -and $actualVersion.FileMinorPart -eq $expectedVersion.Minor -and
        $actualVersion.FileBuildPart -eq $expectedVersion.Build -and $actualVersion.FilePrivatePart -eq $expectedVersion.Revision) 'Версия установщика fixture не совпадает.'
    return $file
}
function Invoke-OwnedInstaller([string]$file, [string]$arguments) {
    Assert-RegularPath $file $false
    $process = Start-Process -FilePath $file -ArgumentList $arguments -PassThru
    try {
        # При timeout не запускаем другой installer: runner завершится изолированно.
        if (!$process.WaitForExit(180000)) { throw 'Установщик fixture не завершился.' }
        if ($process.ExitCode -ne 0) { throw "Установщик fixture завершился с кодом $($process.ExitCode)." }
    } finally { $process.Dispose() }
}
function Assert-OwnedProcess($process) {
    $process.Refresh()
    Assert-True (!$process.HasExited -and [string]::Equals($process.Path, $targetExe, [StringComparison]::OrdinalIgnoreCase)) 'Процесс не принадлежит точному каталогу fixture.'
}
function Wait-OwnedWindow($process) {
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    while ([DateTime]::UtcNow -lt $deadline) {
        Assert-OwnedProcess $process
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) { return }
        Start-Sleep -Milliseconds 200
    }
    throw 'У реального PCPulse не открылось окно.'
}
function Stop-OwnedProcess($process) {
    if ($process.HasExited) { return }
    Assert-OwnedProcess $process
    $null = $process.CloseMainWindow()
    if (!$process.WaitForExit(15000)) {
        # Только исходный PID и проверенный executable из нашего временного каталога.
        Assert-OwnedProcess $process
        $process.Kill()
        if (!$process.WaitForExit(10000)) { throw 'Процесс fixture не завершился.' }
    }
}
function Assert-PinnedPair([string]$releaseVersion) {
    $directory = Join-Path $cacheRoot $releaseVersion
    $receipt = Read-ExactCachePair $directory $releaseVersion
    Assert-True ($receipt.sha256 -ceq $fixtures[$releaseVersion].hash -and $receipt.byteSize -eq $fixtures[$releaseVersion].size) 'Кэш fixture не соответствует закреплённым байтам.'
}
function Assert-PinnedCacheSet([string[]]$expectedVersions) {
    $entries = @([IO.Directory]::EnumerateFileSystemEntries($cacheRoot))
    Assert-True ($entries.Count -eq $expectedVersions.Count) 'Неверное количество записей кэша fixture.'
    foreach ($entry in $entries) {
        Assert-True ([IO.Path]::GetFileName($entry) -cin $expectedVersions) 'Неожиданная запись кэша fixture.'
    }
    foreach ($releaseVersion in $expectedVersions) { Assert-PinnedPair $releaseVersion }
}
try {
    $downloads = @{}
    foreach ($releaseVersion in $seedVersions) { $downloads[$releaseVersion] = Get-PinnedSetup $releaseVersion }
    $old = $downloads[$previous]
    $new = Get-PinnedSetup $version
    Invoke-OwnedInstaller $old ('/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOICONS /DIR="' + $target + '"')
    Assert-InstalledVersion $previous
    $sentinel = Join-Path $target 'installed-helper-fixture-sentinel.txt'
    [IO.File]::WriteAllText($sentinel, 'preserve')
    # A получен и проверен до начала обновления. Во время helper используется
    # локальная пара, а не скачивание старого релиза.
    Open-SafeDirectory $cacheRoot $true | Out-Null
    foreach ($releaseVersion in $seedVersions) {
        $verified = Join-Path $work "verified-$releaseVersion.exe"
        $receipt = Save-VerifiedSetup $releaseVersion $verified $downloads[$releaseVersion]
        Assert-True ($receipt.sha256 -ceq $fixtures[$releaseVersion].hash -and $receipt.byteSize -eq $fixtures[$releaseVersion].size) 'Официальный API fixture не соответствует закреплённому SHA.'
        Write-CachePair (Join-Path $cacheRoot $releaseVersion) $verified $receipt
    }
    Assert-PinnedCacheSet $seedVersions
    $app = Start-Process -FilePath $targetExe -PassThru
    try {
        Wait-OwnedWindow $app
        $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $helperPath + '"' +
            ' -Product PCPulse -AppId ' + $AppId + ' -SetupName ' + $SetupName + ' -Executable ' + $Executable +
            ' -Version ' + $version + ' -ParentId ' + $app.Id + ' -TargetDirectory "' + $target + '" -SetupPath "' + $new + '"'
        $helper = Start-Process -FilePath $powershell -ArgumentList $arguments -PassThru
        Stop-OwnedProcess $app
    } finally { $app.Dispose() }
    $nonce = $null
    $injected = $false
    $seedObservedDuringStage = $false
    $deadline = [DateTime]::UtcNow.AddSeconds(300)
    while (!$helper.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        # Только один stage из свежего cacheRoot. Не удерживать transaction.json:
        # открытый дескриптор мог бы помешать атомарной замене фаз helper.
        $stages = @([IO.Directory]::EnumerateDirectories($cacheRoot, '.stage-*'))
        if ($stages.Count -gt 1) { throw 'В fixture более одной транзакции.' }
        if ($stages.Count -eq 1) {
            $stage = $stages[0]
            $name = [IO.Path]::GetFileName($stage)
            if ($name -cmatch '^\.stage-([a-f0-9]{32})$') {
                $observed = $Matches[1]
                if ($nonce -and $nonce -cne $observed) { throw 'Транзакция fixture изменилась.' }
                $nonce = $observed
                if ($legacyCap3 -and !$seedObservedDuringStage) {
                    # Во время фактического stage все три каталога ещё на месте.
                    # Не открываем setup для повторного хеша: не блокировать rename.
                    foreach ($seedVersion in $seedVersions) {
                        Assert-True ([IO.Directory]::Exists((Join-Path $cacheRoot $seedVersion))) 'Пара исчезла до наблюдаемого stage.'
                    }
                    $seedObservedDuringStage = $true
                }
                if ($rejectHealth -and !$injected -and
                    [IO.File]::Exists((Join-Path $stage 'transaction.json'))) {
                    # Не подделываем успех: намеренно неверный ACK до запуска UI.
                    # CreateNew не может перезаписать настоящее подтверждение.
                    Open-SafeDirectory $stage $false | Out-Null
                    $bad = Join-Path $stage 'healthy.json'
                    $stream = [IO.File]::Open($bad, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                    try {
                        $bytes = [Text.UTF8Encoding]::new($false).GetBytes('{"schema":1,"fixtureReject":true}')
                        $stream.Write($bytes, 0, $bytes.Length)
                        $stream.Flush($true)
                    } finally { $stream.Dispose() }
                    $injected = $true
                }
            } else { throw 'Некорректный каталог stage.' }
        }
        Start-Sleep -Milliseconds 50
    }
    Assert-True ($helper.HasExited) 'Helper fixture превысил ограниченное ожидание; состояние оставлено для runner.'
    $logPath = Join-Path $logs 'installed-update.log'
    Assert-RegularPath $logPath $false
    Assert-True (([IO.FileInfo]::new($logPath)).Length -le 131072) 'Некорректный объём журнала fixture.'
    $log = [IO.File]::ReadAllText($logPath)
    Write-Host $log
    Assert-True ($nonce -cmatch '^[a-f0-9]{32}$') 'Не наблюдался nonce реальной транзакции.'
    Assert-True (!$legacyCap3 -or $seedObservedDuringStage) 'Не наблюдались все три пары во время реальной транзакции.'
    Assert-True ($log.Contains('Предыдущий установщик проверен из локального кэша.') -and
        !$log.Contains('Предыдущий установщик получен из официального релиза и проверен.')) 'Helper использовал legacy fallback вместо кэша.'
    Assert-PinnedPair $previous
    Assert-True ($log.Contains("Регистрация и файл подтверждены: $version.")) 'Не подтверждена реальная установка B.'
    Assert-True ([IO.File]::ReadAllText($sentinel) -ceq 'preserve') 'Утерян sentinel fixture.'
    Assert-True (@([IO.Directory]::EnumerateDirectories($cacheRoot, '.stage-*')).Count -eq 0) 'Транзакция не завершена штатно.'
    if (!$rejectHealth) {
        Assert-True ($helper.ExitCode -eq 0) 'Helper не завершил обновление.'
        Assert-InstalledVersion $version
        Assert-PinnedPair $version
        $pattern = 'Обновление ' + [regex]::Escape($previous) + ' -> ' + [regex]::Escape($version) + ' завершено, подтверждён новый процесс PID ([1-9][0-9]*)\.'
        $matchesFound = [regex]::Matches($log, $pattern)
        Assert-True ($matchesFound.Count -eq 1) 'Нет единственного подтверждения реального UI.'
        $childId = [int]$matchesFound[0].Groups[1].Value
        $child = Get-Process -Id $childId -ErrorAction Stop
        try {
            Wait-OwnedWindow $child
            $processInfo = Get-CimInstance Win32_Process -Filter "ProcessId=$childId"
            Assert-True ([string]::Equals($processInfo.ExecutablePath, $targetExe, [StringComparison]::OrdinalIgnoreCase) -and
                $processInfo.CommandLine -match ('--installed-update-ack\s+"?' + [regex]::Escape($nonce) + '"?(?:\s|$)')) 'PID/nonce реального процесса не совпали.'
            Assert-True (![IO.File]::Exists((Join-Path $logs 'failed-update-version.txt'))) 'Неверный marker после успеха.'
            Stop-OwnedProcess $child
        } finally { $child.Dispose() }
        Assert-PinnedCacheSet @($previous,$version)
        if ($legacyCap3) {
            # Retire строго после строки успешного commit; не принимаем
            # отсутствие старых пар как доказательство безопасного порядка.
            Assert-True (!$log.Contains('Обслуживание локального кэша остановлено')) 'Подтверждённое обслуживание сообщило об ошибке.'
            $committedLog = $log.IndexOf("Обновление $previous -> $version завершено", [StringComparison]::Ordinal)
            $retiredMatches = [regex]::Matches($log, 'Устаревшая подтверждённая локальная пара ')
            Assert-True ($committedLog -ge 0 -and $retiredMatches.Count -eq 2) 'Нет двух подтверждённых retirement после обновления.'
            foreach ($older in @('0.2.21','0.2.22')) {
                $retiredAt = $log.IndexOf("Устаревшая подтверждённая локальная пара $older удалена; сохранены $version и $previous.", [StringComparison]::Ordinal)
                Assert-True ($retiredAt -ge 0 -and $committedLog -lt $retiredAt) 'Устаревшая пара удалена до подтверждённого commit или не та пара.'
            }
            Write-Host "Подтверждённая legacy cap3-транзакция сохранила только $previous и $version."
        }
        Write-Host "Реальный helper A $previous -> B $version подтвердил окно, PID, nonce, регистрацию и cache hit."
    } else {
        Assert-True ($injected -and $helper.ExitCode -eq 1 -and $log.Contains('Подтверждение запуска не относится к новому процессу.')) 'Fixture не доказал отказ health после установки.'
        Assert-InstalledVersion $previous
        Assert-PinnedCacheSet $seedVersions
        Assert-True (!$log.Contains('Устаревшая подтверждённая локальная пара ')) 'Rollback ошибочно запустил retirement.'
        Assert-True (![IO.Directory]::Exists((Join-Path $cacheRoot $version)) -and
            $log.Contains("Старая версия $previous восстановлена; процесс оставался жив 10 секунд (UI ACK недоступен).")) 'Неверный ACK не вызвал подтверждённый rollback.'
        $failure = Join-Path $logs 'failed-update-version.txt'
        Assert-RegularPath $failure $false
        Assert-True ([IO.File]::ReadAllText($failure) -ceq $version) 'Нет marker неуспешной версии.'
        $owned = @(Get-Process -Name PCPulse -ErrorAction SilentlyContinue | Where-Object {
            [string]::Equals($_.Path, $targetExe, [StringComparison]::OrdinalIgnoreCase)
        })
        Assert-True ($owned.Count -eq 1) 'Нет единственного восстановленного процесса.'
        try { Wait-OwnedWindow $owned[0]; Stop-OwnedProcess $owned[0] } finally { $owned[0].Dispose() }
        Write-Host "Реальный helper отклонил неверный ACK и восстановил A $previous из проверенного кэша."
    }
    $settled = $true
} finally {
    # Не запускаем uninstall при неизвестном состоянии helper/installer.
    # Runner одноразовый; кэш, журнал и fixture на ошибке сохраняются.
    if ($settled) {
        $expected = if (!$rejectHealth) { $version } else { $previous }
        Assert-InstalledVersion $expected
        $uninstaller = ([string](Get-Registration).UninstallString).Trim('"')
        Invoke-OwnedInstaller $uninstaller '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
        Assert-True (!(Test-Path -LiteralPath $key) -and [IO.File]::ReadAllText($sentinel) -ceq 'preserve') 'Uninstall нарушил контракт fixture.'
    }
    if ($helper) { $helper.Dispose() }
}
