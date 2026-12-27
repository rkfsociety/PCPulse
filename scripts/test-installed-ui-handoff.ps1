$ErrorActionPreference = 'Stop'
# Настоящий штатный UI-переход из официальной установленной .23 в .24.
# Только одноразовый runner, без внешнего запуска helper, глобального ввода
# или пользовательских путей. При любой неопределённости не повторяем установку.
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'rkfsociety/PCPulse' -or [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP) -or
    $PSVersionTable.PSVersion.Major -ne 5) {
    throw 'UI-проверка разрешена только в выделенном Windows PowerShell runner PCPulse.'
}
$Product = 'PCPulse'
$AppId = '7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10'
$SetupName = 'PCPulse-Setup-x64.exe'
$Executable = 'PCPulse.exe'
$MaxSetupBytes = 536870912L
$previous = '0.2.23'
$version = '0.2.24'
$fixtures = @{
    '0.2.22' = @{ hash = '5133f998fb6c7cf576bd44181fd755ce279aceff1e07720042b9e3d8454503cc'; size = 34039088L }
    '0.2.23' = @{ hash = 'ab9060884b9aed6ec0e6b2fe8fe4714b0475cf40cd798bd85618576e93ba05b7'; size = 34056315L }
    '0.2.24' = @{ hash = 'da28312a50d149dd55bb3049b96fc2ce0c1f81411e3c19f6d117ae603472222e'; size = 34048191L }
}
# Exact Git blob embedded into the published .23 executable, not current .24 helper.
$embeddedHelperBlob = 'f3cdb97fb52638798eeb82a5697fd06ac86b0b04'
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$AppId}_is1"
$dataProfile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PCPulse'
$cacheRoot = Join-Path $dataProfile 'Updates\rollback-v1'
$logs = Join-Path $dataProfile 'Logs'
if (Test-Path -LiteralPath $key -ErrorAction Stop) { throw 'Runner уже имеет регистрацию PCPulse.' }
if ([IO.Directory]::Exists($dataProfile) -or [IO.File]::Exists($dataProfile)) { throw 'Runner уже имеет профиль PCPulse.' }
if (@(Get-Process -Name PCPulse -ErrorAction SilentlyContinue).Count -ne 0) { throw 'Runner уже имеет процесс PCPulse.' }

# Переиспользуем только функции из известных test/helper исходников.
# Ни один main внешнего updater не исполняется.
$imports = @(
    @{ path = (Join-Path $PSScriptRoot 'installed-update.ps1'); names = @(
        'Test-AbsoluteWindowsPath','Get-Registration','Get-Sha256','Test-StrictVersion','Assert-RegularPath',
        'Open-SafeDirectory','Read-BoundedJson','Write-AtomicJson','New-SetupReceipt','Assert-SetupReceipt',
        'Assert-SetupBytes','Copy-SetupBytes','Read-CachePair','Read-ExactCachePair','Write-CachePair',
        'Save-VerifiedSetup','Save-BoundedDownload','Assert-InstalledVersion') },
    @{ path = (Join-Path $PSScriptRoot 'test-installed-updater-integration.ps1'); names = @(
        'Assert-True','Get-PinnedSetup','Invoke-OwnedInstaller','Assert-OwnedProcess','Wait-OwnedWindow',
        'Assert-PinnedPair','Assert-PinnedCacheSet') }
)
foreach ($import in $imports) {
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($import.path, [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw ($errors | Out-String) }
    foreach ($name in $import.names) {
        $function = @($ast.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
        }, $false))
        if ($function.Count -ne 1) { throw "Нет единственной функции $name." }
        Invoke-Expression $function[0].Extent.Text
    }
}
$runnerRoot = Open-SafeDirectory $env:RUNNER_TEMP $false
$work = Join-Path $runnerRoot ('pcpulse-ui-handoff-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Directory]::Exists($work) -or [IO.File]::Exists($work)) { throw 'Каталог fixture уже существует.' }
Open-SafeDirectory $work $true | Out-Null
$target = Join-Path $work 'Custom install path'
$targetExe = Join-Path $target $Executable
$tempRoot = Open-SafeDirectory ([IO.Path]::GetTempPath()) $false
if (@([IO.Directory]::EnumerateDirectories($tempRoot, 'PCPulse-updater-*')).Count -ne 0) {
    throw 'В runner уже есть временный helper PCPulse.'
}
$settled = $false
$app = $null
$observedHelper = $null

function Assert-LatestFixture {
    $metadata = & gh release view --repo rkfsociety/PCPulse --json tagName,isDraft,isPrerelease
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать текущий официальный релиз.' }
    $release = $metadata | ConvertFrom-Json
    Assert-True ($release.tagName -ceq "v$version" -and $release.isDraft -eq $false -and $release.isPrerelease -eq $false) 'Официальный latest изменился; UI-проверка не продолжена.'
}
function Normalize-FixtureText([string]$value) {
    return $value.TrimStart([char]0xfeff).Replace(([string][char]13 + [char]10), ([string][char]10))
}
function Get-PinnedHelperText {
    $info = [Diagnostics.ProcessStartInfo]::new('git.exe')
    $info.WorkingDirectory = Split-Path -Parent $PSScriptRoot
    $info.Arguments = "cat-file blob $embeddedHelperBlob"
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    $info.StandardErrorEncoding = [Text.UTF8Encoding]::new($false, $true)
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(10000) -or $process.ExitCode -ne 0) { throw 'Не удалось получить закреплённый Git blob helper.' }
        $value = $stdout.GetAwaiter().GetResult()
        $null = $stderr.GetAwaiter().GetResult()
        if ([Text.Encoding]::UTF8.GetByteCount($value) -lt 1 -or [Text.Encoding]::UTF8.GetByteCount($value) -gt 131072) {
            throw 'Некорректный объём закреплённого helper.'
        }
        Normalize-FixtureText $value
    } finally { $process.Dispose() }
}
function Read-FixtureBytesShared([string]$path) {
    Assert-RegularPath $path $false
    # Не блокировать удаление штатным helper; открытый дескриптор
    # используется только для чтения уже принадлежащих fixture данных.
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
    try {
        if ($stream.Length -lt 1 -or $stream.Length -gt 131072) { throw 'Некорректный размер текста fixture.' }
        $bytes = [byte[]]::new([int]$stream.Length)
        $offset = 0
        while ($offset -lt $bytes.Length) {
            $count = $stream.Read($bytes, $offset, $bytes.Length - $offset)
            if ($count -eq 0) { throw 'Неполный текст fixture.' }
            $offset += $count
        }
        if ($stream.Length -ne $bytes.Length) { throw 'Размер fixture изменился во время чтения.' }
        return ,$bytes
    } finally { $stream.Dispose() }
}
function Read-FixtureTextShared([string]$path) {
    return ([Text.UTF8Encoding]::new($false, $true)).GetString((Read-FixtureBytesShared $path))
}
function Assert-ExtractedHelper([string]$path, [string]$expectedText) {
    # InstalledUpdate.StartAsync читает embedded resource как UTF8 и пишет
    # его с UTF8 BOM; Git checkout Windows может сохранить LF или CRLF.
    # Сравниваем именно байты с двумя допустимыми представлениями pinned blob.
    $encoding = [Text.UTF8Encoding]::new($true, $true)
    [byte[]]$expectedLf = $encoding.GetPreamble() + $encoding.GetBytes($expectedText)
    [byte[]]$expectedCrlf = $encoding.GetPreamble() + $encoding.GetBytes($expectedText.Replace(([string][char]10), ([string][char]13 + [char]10)))
    [byte[]]$actualBytes = Read-FixtureBytesShared $path
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $actual = [BitConverter]::ToString($sha.ComputeHash($actualBytes)).Replace('-', '')
        $lf = [BitConverter]::ToString($sha.ComputeHash($expectedLf)).Replace('-', '')
        $crlf = [BitConverter]::ToString($sha.ComputeHash($expectedCrlf)).Replace('-', '')
    } finally { $sha.Dispose() }
    Assert-True (($actual -ceq $lf -and $actualBytes.Length -eq $expectedLf.Length) -or
        ($actual -ceq $crlf -and $actualBytes.Length -eq $expectedCrlf.Length)) 'Запущен не закреплённый встроенный helper A.'
    Write-Host "Байты извлечённого helper соответствуют закреплённому Git blob (UTF8 BOM, LF/CRLF), SHA-256 $($actual.ToLowerInvariant())."
}
function Assert-DownloadedPayload([string]$path) {
    Assert-RegularPath $path $false
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
    try {
        Assert-True ($stream.Length -eq $fixtures[$version].size) 'Размер фактически скачанного пакета B не совпадает.'
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
        finally { $sha.Dispose() }
        Assert-True ($actual -ieq $fixtures[$version].hash -and $stream.Length -eq $fixtures[$version].size) 'SHA фактически скачанного пакета B не совпадает.'
    } finally { $stream.Dispose() }
}

# UI Automation работает только в дереве реального окна A, не на рабочем
# столе и не по координатам. Ambiguous/missing/disabled control => отказ.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
function Wait-ExactAutomation($process, [string]$name, [bool]$button, [int]$seconds = 35) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        Assert-OwnedProcess $process
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
            try {
                $window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
                Assert-True ($window.Current.ProcessId -eq $process.Id) 'UIA окно не принадлежит A.'
                $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $name)
                $elements = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)
                $visible = @()
                for ($i = 0; $i -lt $elements.Count; $i++) {
                    $item = $elements[$i]
                    if ($item.Current.ProcessId -eq $process.Id -and $item.Current.Name -ceq $name -and
                        !$item.Current.IsOffscreen -and (!$button -or ($item.Current.ControlType.Id -eq [System.Windows.Automation.ControlType]::Button.Id))) {
                        $visible += $item
                    }
                }
                if ($visible.Count -gt 1) { throw "Неоднозначный UIA элемент: $name." }
                if ($visible.Count -eq 1 -and (!$button -or $visible[0].Current.IsEnabled)) { return $visible[0] }
            } catch [System.Windows.Automation.ElementNotAvailableException] { }
        }
        Start-Sleep -Milliseconds 200
    }
    throw "Не найден однозначный доступный UIA элемент: $name."
}
function Invoke-OwnedButton($process, [string]$name) {
    $item = Wait-ExactAutomation $process $name $true
    Assert-OwnedProcess $process
    Assert-True ($item.Current.ProcessId -eq $process.Id -and $item.Current.Name -ceq $name -and
        !$item.Current.IsOffscreen -and $item.Current.IsEnabled) 'UIA кнопка изменилась.'
    $invoke = [System.Windows.Automation.InvokePattern]($item.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern))
    $invoke.Invoke()
}
function Write-FixtureShutdownDiagnostics {
    # B запущена внешним helper без redirected stderr; не подключаемся к
    # произвольному процессу. Читаем только ограниченный app.log fixture.
    try {
        $appLog = Join-Path $logs 'app.log'
        if ([IO.File]::Exists($appLog)) {
            Write-Host 'Журнал приложения после ошибки штатного завершения B:'
            Write-Host (Read-FixtureTextShared $appLog)
        } else { Write-Host 'Журнал приложения fixture отсутствует.' }
    } catch { Write-Host "Не удалось прочитать ограниченный журнал fixture: $($_.Exception.Message)" }
}
try {
    Assert-LatestFixture
    $older = Get-PinnedSetup '0.2.22'
    $old = Get-PinnedSetup $previous
    $null = Get-PinnedSetup $version # Только независимая проверка публикации; файл НЕ передаётся A.
    $expectedHelper = Get-PinnedHelperText
    Invoke-OwnedInstaller $old ('/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOICONS /DIR="' + $target + '"')
    Assert-InstalledVersion $previous
    $sentinel = Join-Path $target 'installed-ui-handoff-sentinel.txt'
    [IO.File]::WriteAllText($sentinel, 'preserve')
    Open-SafeDirectory $cacheRoot $true | Out-Null
    foreach ($seed in @(@{ version = '0.2.22'; path = $older }, @{ version = $previous; path = $old })) {
        $verified = Join-Path $work ("verified-$($seed.version).exe")
        $receipt = Save-VerifiedSetup $seed.version $verified $seed.path
        Assert-True ($receipt.sha256 -ceq $fixtures[$seed.version].hash -and $receipt.byteSize -eq $fixtures[$seed.version].size) 'Официальный API fixture не соответствует закреплённому SHA.'
        Write-CachePair (Join-Path $cacheRoot $seed.version) $verified $receipt
    }
    Assert-PinnedCacheSet @('0.2.22','0.2.23')
    # В свежем fixture отключаем фоновое скачивание/установку и закрытие в
    # трей. Настройки camelCase подтверждены в исходном .23 HostSettings.cs.
    $settings = Join-Path $dataProfile 'settings.json'
    if ([IO.File]::Exists($settings) -or [IO.Directory]::Exists($settings)) { throw 'Неожиданные настройки fixture.' }
    Write-AtomicJson $settings ([ordered]@{
        showTrayIcon = $false; minimizeToTrayOnClose = $false; autoCheckUpdates = $false
        autoDownloadUpdates = $false; autoInstallUpdates = $false; autoUpdateModules = $false
    })
    $app = Start-Process -FilePath $targetExe -PassThru
    Wait-OwnedWindow $app
    $oldId = $app.Id
    Invoke-OwnedButton $app 'Настройки'
    Invoke-OwnedButton $app 'Проверить обновления'
    $null = Wait-ExactAutomation $app "Доступна версия $version" $false 60
    Assert-LatestFixture
    $null = Wait-ExactAutomation $app "Доступна версия $version" $false
    Invoke-OwnedButton $app 'Обновить и перезапустить'
    # Не закрываем A и не запускаем helper. Наблюдаем реальную передачу
    # управления от установленной программы и факт штатного завершения A.
    $nonce = $null
    $helperPath = $null
    $helperId = 0
    $deadline = [DateTime]::UtcNow.AddSeconds(300)
    while ([DateTime]::UtcNow -lt $deadline) {
        $stages = @([IO.Directory]::EnumerateDirectories($cacheRoot, '.stage-*'))
        if ($stages.Count -gt 1) { throw 'Fixture содержит несколько транзакций.' }
        if ($stages.Count -eq 1) {
            $stageName = [IO.Path]::GetFileName($stages[0])
            if ($stageName -cnotmatch '^\.stage-([a-f0-9]{32})$') { throw 'Некорректный stage.' }
            $observedNonce = $Matches[1]
            if ($nonce -and $nonce -cne $observedNonce) { throw 'Nonce fixture изменился.' }
            $nonce = $observedNonce
        }
        if (!$observedHelper) {
            $folders = @([IO.Directory]::EnumerateDirectories($tempRoot, 'PCPulse-updater-*'))
            if ($folders.Count -gt 1) { throw 'Fixture содержит несколько helper.' }
            if ($folders.Count -eq 1) {
                $helperPath = $folders[0]
                Assert-True ([IO.Path]::GetFileName($helperPath) -cmatch '^PCPulse-updater-[a-f0-9]{32}$') 'Некорректный временный helper.'
                Open-SafeDirectory $helperPath $false | Out-Null
                $scriptFile = Join-Path $helperPath 'installed-update.ps1'
                $payload = Join-Path $helperPath $SetupName
                if ([IO.File]::Exists($scriptFile) -and [IO.File]::Exists($payload)) {
                    $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$oldId AND Name='powershell.exe'")
                    if ($children.Count -gt 1) { throw 'Несколько helper-процессов от A.' }
                    if ($children.Count -eq 1) {
                        $info = $children[0]
                        $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
                        Assert-True ([string]::Equals($info.ExecutablePath, $powershell, [StringComparison]::OrdinalIgnoreCase)) 'Неожиданный executable helper.'
                        $cmd = [string]$info.CommandLine
                        Assert-True ($cmd -match ('(?:^|\s)-File\s+"?' + [regex]::Escape($scriptFile) + '"?(?:\s|$)') -and
                            $cmd -match ('(?:^|\s)-SetupPath\s+"?' + [regex]::Escape($payload) + '"?(?:\s|$)') -and
                            $cmd -match ('(?:^|\s)-ParentId\s+"?' + $oldId + '"?(?:\s|$)') -and
                            $cmd -match ('(?:^|\s)-Version\s+"?' + [regex]::Escape($version) + '"?(?:\s|$)') -and
                            $cmd -match ('(?:^|\s)-TargetDirectory\s+"?' + [regex]::Escape($target) + '\\{0,2}"?(?:\s|$)')) 'Аргументы реального helper не относятся к fixture.'
                        $helperId = [int]$info.ProcessId
                        $observedHelper = Get-Process -Id $helperId -ErrorAction Stop
                        $null = $observedHelper.Handle
                        Assert-ExtractedHelper $scriptFile $expectedHelper
                        Assert-DownloadedPayload $payload
                        Write-Host "Наблюдалась передача управления от A PID $oldId к встроенному helper PID $helperId, исходник и пакет B проверены."
                    }
                }
            }
        }
        if ($observedHelper -and $observedHelper.HasExited) { break }
        Start-Sleep -Milliseconds 150
    }
    Assert-True ($null -ne $observedHelper -and $observedHelper.HasExited -and $observedHelper.ExitCode -eq 0) 'Не подтверждено штатное завершение встроенного helper.'
    Assert-True ($app.HasExited -and $app.ExitCode -eq 0) 'A не завершилась естественным путём.'
    Assert-True ($nonce -cmatch '^[a-f0-9]{32}$') 'Не наблюдался nonce реальной транзакции.'
    Assert-True (![IO.Directory]::Exists($helperPath)) 'Временный helper не очищен.'
    $log = Read-FixtureTextShared (Join-Path $logs 'installed-update.log')
    Write-Host $log
    Assert-True ($log.Contains('Предыдущий установщик проверен из локального кэша.') -and
        !$log.Contains('Предыдущий установщик получен из официального релиза и проверен.') -and
        $log.Contains("Регистрация и файл подтверждены: $version.")) 'Не подтверждён cache hit или фактическая установка B.'
    $pattern = 'Обновление ' + [regex]::Escape($previous) + ' -> ' + [regex]::Escape($version) + ' завершено, подтверждён новый процесс PID ([1-9][0-9]*)\.'
    $found = [regex]::Matches($log, $pattern)
    Assert-True ($found.Count -eq 1) 'Нет единственного подтверждения реального UI.'
    $childId = [int]$found[0].Groups[1].Value
    $child = Get-Process -Id $childId -ErrorAction Stop
    try {
        Assert-InstalledVersion $version
        Wait-OwnedWindow $child
        $info = Get-CimInstance Win32_Process -Filter "ProcessId=$childId"
        Assert-True ([string]::Equals($info.ExecutablePath, $targetExe, [StringComparison]::OrdinalIgnoreCase) -and
            $info.CommandLine -match ('--installed-update-ack\s+"?' + [regex]::Escape($nonce) + '"?(?:\s|$)')) 'PID/nonce реального окна B не совпали.'
        Assert-PinnedCacheSet @('0.2.22','0.2.23','0.2.24')
        Assert-True (!$log.Contains('Устаревшая подтверждённая локальная пара ') -and
            ![IO.File]::Exists((Join-Path $logs 'failed-update-version.txt')) -and
            [IO.File]::ReadAllText($sentinel) -ceq 'preserve') 'Неверное сохранение данных при установленном handoff.'
        # Даже cleanup B только штатным закрытием точного окна. Get-Process
        # присоединяется к уже запущенной helper-ом B, в отличие от Start-Process
        # для A. Сохраняем HANDLE до выхода: Windows хранит exit status пока
        # открыт дескриптор; не принимаем отсутствующий ExitCode за ноль.
        try {
            Assert-OwnedProcess $child
            $retainedHandle = $child.Handle
            Assert-True ($retainedHandle -ne [IntPtr]::Zero) 'Не получен дескриптор точного процесса B.'
            $savedSettings = Read-BoundedJson $settings
            foreach ($flag in @('showTrayIcon','minimizeToTrayOnClose','autoCheckUpdates','autoDownloadUpdates','autoInstallUpdates','autoUpdateModules')) {
                $value = $savedSettings.PSObject.Properties[$flag].Value
                Assert-True ($value -is [bool] -and !$value) "Не сохранена выключенная настройка fixture: $flag."
            }
            $closeAccepted = $child.CloseMainWindow()
            $exited = $child.WaitForExit(30000)
            Write-Host "Штатное закрытие B PID $($childId): команда принята=$closeAccepted; WaitForExit=$exited."
            Assert-True ($exited) 'B не завершилась за 30 секунд; состояние неизвестно.'
            # Используем сам getter .NET, чтобы ошибка получения exit status
            # не скрылась как пустое значение адаптированного PS-свойства.
            $exitCode = [Diagnostics.Process].GetProperty('ExitCode').GetValue($child)
            Write-Host "Код завершения B PID $($childId): $exitCode."
            Assert-True ($closeAccepted -and $exitCode -is [int] -and $exitCode -eq 0) 'B не завершилась штатно с кодом 0.'
        } catch { Write-FixtureShutdownDiagnostics; throw }
    } finally { $child.Dispose() }
    $settled = $true
    Write-Host "Настоящий UI-переход установленной A $previous в B $version подтвердил встроенный helper, пакет, естественный выход A, окно B, nonce и три пары."
} finally {
    # Не запускаем uninstall при неизвестной установке или ещё работающем A/helper.
    if ($settled) {
        Assert-InstalledVersion $version
        $uninstaller = ([string](Get-Registration).UninstallString).Trim('"')
        Invoke-OwnedInstaller $uninstaller '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
        Assert-True (!(Test-Path -LiteralPath $key) -and [IO.File]::ReadAllText($sentinel) -ceq 'preserve') 'Uninstall нарушил контракт fixture.'
    }
    if ($observedHelper) { $observedHelper.Dispose() }
    if ($app) { $app.Dispose() }
}
