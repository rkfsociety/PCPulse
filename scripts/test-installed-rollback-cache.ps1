$ErrorActionPreference = 'Stop'
# Никакого реестра, сетевого скачивания или установки: только синтетические байты на Windows CI.
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'Проверка разрешена только в изолированном Windows runner GitHub Actions.'
}
$Product = 'PCPulse'
$AppId = '7E4B6C9A-21F4-4B53-8B9A-3A4F1C9E2D10'
$SetupName = 'PCPulse-Setup-x64.exe'
$MaxSetupBytes = 536870912L
$path = Join-Path $PSScriptRoot 'installed-update.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
foreach ($name in @('Write-UpdateLog','Write-FailureMarker','Clear-FailureMarker','Get-Sha256','Test-StrictVersion','Assert-RegularPath','Open-SafeDirectory','Read-BoundedJson','Write-AtomicJson',
    'New-SetupReceipt','Assert-SetupReceipt','Assert-SetupBytes','Copy-SetupBytes','Read-CachePair','Copy-CachedSetup',
    'Write-CachePair','Assert-CacheDestination','Publish-CachePair','Save-VerifiedSetup','Assert-CacheReady','Set-TransactionPhase',
    'Test-HealthReceipt','Publish-NewCacheAfterHealth','Remove-OwnPair','Remove-ResolvedStage')) {
    $function = @($ast.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false))
    if ($function.Count -ne 1) { throw "Нет единственной функции $name." }
    Invoke-Expression $function[0].Extent.Text
}
function Assert-True([bool]$condition, [string]$message) {
    if (!$condition) { throw $message }
}
function Assert-Rejected([scriptblock]$action, [string]$message) {
    $rejected = $false
    try { & $action | Out-Null } catch { $rejected = $true }
    Assert-True $rejected $message
}
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('pcpulse-cache-test-' + [Guid]::NewGuid().ToString('N'))
$junction = $null
try {
    Open-SafeDirectory $fixture $true | Out-Null
    $cache = Join-Path $fixture 'cache'
    Open-SafeDirectory $cache $true | Out-Null
    $old = Join-Path $fixture 'old.bin'
    $new = Join-Path $fixture 'new.bin'
    [IO.File]::WriteAllBytes($old, [byte[]](1..64))
    [IO.File]::WriteAllBytes($new, [byte[]](65..128))
    $oldReceipt = New-SetupReceipt '0.2.22' 64 (Get-Sha256 $old) 'github-api'
    $newReceipt = New-SetupReceipt '0.2.23' 64 (Get-Sha256 $new) 'sha256-sidecar'
    $copy = Join-Path $fixture 'copied.exe'
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.2.22' $copy)) 'Отсутствующий кэш ошибочно принят.'
    # Точный legacy fallback без сети: API подменён синтетической метаинформацией,
    # переданный файл всё равно проверяется по размеру и официальному SHA.
    function Invoke-RestMethod {
        param([string]$Uri, $Headers, [int]$TimeoutSec)
        if ($Uri -cne 'https://api.github.com/repos/rkfsociety/PCPulse/releases/tags/v0.2.22') {
            throw 'Неожиданный адрес синтетического API.'
        }
        return [pscustomobject]@{
            tag_name = 'v0.2.22'; draft = $false; prerelease = $false
            assets = @([pscustomobject]@{ name = $SetupName; size = 64
                browser_download_url = "https://github.com/rkfsociety/PCPulse/releases/download/v0.2.22/$SetupName"
                digest = ('sha256:' + (Get-Sha256 $old))
            })
        }
    }
    $legacy = Join-Path $fixture 'legacy.exe'
    $legacyReceipt = Save-VerifiedSetup '0.2.22' $legacy $old
    Assert-True ($legacyReceipt.sha256 -ceq $oldReceipt.sha256 -and (Get-Sha256 $legacy) -eq (Get-Sha256 $old)) 'Legacy fallback не проверил пакет.'
    Assert-Rejected { Save-VerifiedSetup '0.2.21' (Join-Path $fixture 'unavailable.exe') $old } 'Неверный старый тег принят.'
    $oldPair = Join-Path $cache '0.2.22'
    Write-CachePair $oldPair $old $oldReceipt
    $copiedReceipt = Copy-CachedSetup $cache '0.2.22' $copy
    Assert-True ($null -ne $copiedReceipt -and (Get-Sha256 $copy) -eq (Get-Sha256 $old)) 'Не удалось прочитать точную пару.'
    [IO.File]::Delete($copy)

    # Несовпадающие поля, битый receipt и содержимое не дают локального rollback.
    $receiptPath = Join-Path $oldPair 'receipt.json'
    $valid = [IO.File]::ReadAllText($receiptPath)
    foreach ($case in @(
        @{ name = 'product'; value = 'DiskPulse' },
        @{ name = 'product'; value = @('PCPulse') },
        @{ name = 'appId'; value = 'wrong' },
        @{ name = 'appId'; value = @($AppId) },
        @{ name = 'setupName'; value = '../arbitrary.exe' },
        @{ name = 'version'; value = '0.2.21' },
        @{ name = 'sourceTag'; value = 'v0.2.21' },
        @{ name = 'byteSize'; value = 65 },
        @{ name = 'byteSize'; value = '64' },
        @{ name = 'sha256'; value = ('a' * 64) }
    )) {
        $invalid = $valid | ConvertFrom-Json
        $invalid.PSObject.Properties[$case.name].Value = $case.value
        Write-AtomicJson $receiptPath $invalid
        Assert-True ($null -eq (Copy-CachedSetup $cache '0.2.22' $copy)) "Принято некорректное поле $($case.name)."
    }
    [IO.File]::WriteAllText($receiptPath, ('[' + $valid + ']'), [Text.UTF8Encoding]::new($false))
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.2.22' $copy)) 'Принят одноэлементный массив receipt.'
    [IO.File]::WriteAllText($receiptPath, 'broken')
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.2.22' $copy)) 'Принят битый receipt.'
    [IO.File]::WriteAllBytes($receiptPath, [byte[]]::new(8193))
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.2.22' $copy)) 'Принят большой receipt.'
    [IO.File]::WriteAllText($receiptPath, $valid, [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllBytes((Join-Path $oldPair $SetupName), [byte[]](65..128))
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.2.22' $copy)) 'Принят изменённый пакет.'
    [IO.File]::WriteAllBytes((Join-Path $oldPair $SetupName), [byte[]](1..64))

    # Путь ссылки не читается; sentinel в цели остаётся.
    $outside = Join-Path $fixture 'outside'
    Open-SafeDirectory $outside $true | Out-Null
    [IO.File]::WriteAllText((Join-Path $outside 'sentinel.txt'), 'preserve')
    $junction = Join-Path $cache '0.2.21'
    New-Item -ItemType Junction -Path $junction -Target $outside | Out-Null
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.2.21' $copy)) 'Принята junction.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $outside 'sentinel.txt')) -eq 'preserve') 'Изменена цель junction.'
    [IO.Directory]::Delete($junction, $false)
    $junction = $null

    # Подготовка и неверное подтверждение не публикуют новый пакет.
    $nonce = [Guid]::NewGuid().ToString('N')
    $stage = Join-Path $cache ".stage-$nonce"
    Open-SafeDirectory $stage $true | Out-Null
    Write-CachePair (Join-Path $stage 'new-pair') $new $newReceipt
    Set-TransactionPhase $stage $nonce '0.2.22' '0.2.23' 'prepared'
    Assert-Rejected { Assert-CacheReady $cache } 'Неизвестная транзакция не блокирует новый запуск.'
    Assert-Rejected { Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123 } 'Публикация до health.'
    Assert-True (![IO.Directory]::Exists((Join-Path $cache '0.2.23'))) 'Новый receipt опубликован преждевременно.'
    Set-TransactionPhase $stage $nonce '0.2.22' '0.2.23' 'validating'
    $ack = [ordered]@{ schema = 1; product = $Product; appId = $AppId; version = '0.2.23'; nonce = $nonce; pid = 124 }
    Write-AtomicJson (Join-Path $stage 'healthy.json') $ack
    Assert-Rejected { Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123 } 'Принят PID другого процесса.'
    Assert-True (![IO.Directory]::Exists((Join-Path $cache '0.2.23'))) 'Пакет опубликован при неверном PID.'
    $ack.pid = '123'
    Write-AtomicJson (Join-Path $stage 'healthy.json') $ack
    Assert-Rejected { Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123 } 'Принят PID нечислового типа.'
    $ack.pid = 123
    $ack.product = @('PCPulse')
    Write-AtomicJson (Join-Path $stage 'healthy.json') $ack
    Assert-Rejected { Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123 } 'Принято поле продукта-массив.'
    $ack.product = 'PCPulse'
    Write-AtomicJson (Join-Path $stage 'healthy.json') $ack
    Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123
    $published = Read-CachePair (Join-Path $cache '0.2.23') '0.2.23'
    Assert-True ($published.sha256 -ceq $newReceipt.sha256) 'Опубликована не та пара.'
    Assert-True ((Read-CachePair $oldPair '0.2.22').sha256 -ceq $oldReceipt.sha256) 'Потерян предыдущий пакет.'
    Set-TransactionPhase $stage $nonce '0.2.22' '0.2.23' 'committed'
    Remove-ResolvedStage $stage $nonce

    # Конфликтующий официальный пакет не перезаписывается, атомарный Move не начат.
    $conflictReceipt = New-SetupReceipt '0.2.24' 64 (Get-Sha256 $old) 'github-api'
    $otherReceipt = New-SetupReceipt '0.2.24' 64 (Get-Sha256 $new) 'github-api'
    $conflict = Join-Path $cache '0.2.24'
    Write-CachePair $conflict $old $conflictReceipt
    $candidate = Join-Path $fixture 'candidate'
    Write-CachePair $candidate $new $otherReceipt
    Assert-Rejected { Publish-CachePair $cache $candidate $otherReceipt } 'Конфликтующая пара перезаписана.'
    Assert-True ((Read-CachePair $conflict '0.2.24').sha256 -ceq $conflictReceipt.sha256) 'Потерян исходный конфликтующий пакет.'
    Assert-True ([IO.Directory]::Exists($candidate)) 'Подготовленные данные потеряны.'

    # Симулируем отказ атомарной записи: существующий чужой каталог не заменяется.
    $blocked = Join-Path $fixture 'blocked.json'
    Open-SafeDirectory $blocked $true | Out-Null
    [IO.File]::WriteAllText((Join-Path $blocked 'sentinel'), 'keep')
    Assert-Rejected { Write-AtomicJson $blocked @{ schema = 1 } } 'Каталог заменён receipt.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $blocked 'sentinel')) -eq 'keep') 'Потеряны чужие данные.'
    # Реальный File.Replace в обоих PowerShell: повторная атомарная запись
    # не оставляет лишних файлов, новый marker доступен, очистка штатная.
    $logs = Join-Path $fixture 'valid-logs'
    Write-FailureMarker '0.2.23'
    $marker = Join-Path $logs 'failed-update-version.txt'
    Assert-True ([IO.File]::ReadAllText($marker) -ceq '0.2.23') 'Не создан marker ошибки.'
    Write-FailureMarker '0.2.24'
    Assert-True ([IO.File]::ReadAllText($marker) -ceq '0.2.24') 'Не заменён marker ошибки.'
    Assert-True (@([IO.Directory]::GetFiles($logs)).Count -eq 1) 'Остались временные файлы marker.'
    Clear-FailureMarker
    Assert-True (![IO.File]::Exists($marker)) 'Не очищен marker ошибки.'
    # Логирование ошибочного каталога не нарушает rollback, а sharing
    # реального FileStream на Windows запрещает изменение открытого setup.
    $logs = Join-Path $fixture 'logs-is-file'
    [IO.File]::WriteAllText($logs, 'keep')
    Write-UpdateLog 'synthetic failure'
    Write-FailureMarker '0.2.23'
    Clear-FailureMarker
    Assert-True ([IO.File]::ReadAllText($logs) -eq 'keep') 'Логирование изменило чужой файл.'
    $held = [IO.File]::Open($old, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        Assert-Rejected { [IO.File]::WriteAllBytes($old, [byte[]](3..66)) } 'Открытый setup допускает запись.'
        Assert-Rejected { [IO.File]::Delete($old) } 'Открытый setup допускает удаление.'
    } finally { $held.Dispose() }
    # На CI проверяем совместимость FileShare.Read с загрузчиком Windows,
    # не запускаем установщик и не трогаем реестр.
    $probe = Join-Path $fixture 'launch-probe.exe'
    [IO.File]::Copy((Join-Path $env:SystemRoot 'System32\cmd.exe'), $probe)
    $probeHandle = [IO.File]::Open($probe, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $info = [Diagnostics.ProcessStartInfo]::new($probe)
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.Arguments = '/d /c exit 0'
        $process = [Diagnostics.Process]::Start($info)
        try { Assert-True ($process.WaitForExit(10000) -and $process.ExitCode -eq 0) 'Загрузчик не запускает удерживаемый файл.' }
        finally { $process.Dispose() }
    } finally { $probeHandle.Dispose() }

    # Связь со штатным helper: порядок подготовки, мутации, health и публикации.
    $source = [IO.File]::ReadAllText($path)
    $prepared = $source.IndexOf('Set-TransactionPhase $stage $nonce $previous $Version ''prepared''', [StringComparison]::Ordinal)
    $install = $source.IndexOf('Invoke-Setup $newSetup $newReceipt', [StringComparison]::Ordinal)
    $health = $source.IndexOf('Wait-InstalledHealth $stage $nonce $Version $child', [StringComparison]::Ordinal)
    $publish = $source.IndexOf('Publish-NewCacheAfterHealth $cacheRoot $stage $newReceipt $nonce $child.Id', [StringComparison]::Ordinal)
    Assert-True ($prepared -ge 0 -and $install -ge 0 -and $health -ge 0 -and $publish -ge 0 -and
        $prepared -lt $install -and $install -lt $health -and $health -lt $publish) 'Нарушен порядок транзакции.'
    $invokeAt = $source.IndexOf('function Invoke-Setup(', [StringComparison]::Ordinal)
    Assert-True ($invokeAt -ge 0) 'Не найдена функция Invoke-Setup.'
    $invokeEnd = $source.IndexOf('function Remove-OwnedFiles(', $invokeAt, [StringComparison]::Ordinal)
    Assert-True ($invokeEnd -ge 0 -and $invokeEnd -gt $invokeAt) 'Не найдена граница функции Invoke-Setup.'
    $invoke = $source.Substring($invokeAt, $invokeEnd - $invokeAt)
    $hashAt = $invoke.IndexOf('ComputeHash($verified)', [StringComparison]::Ordinal)
    $startAt = $invoke.IndexOf('[Diagnostics.Process]::Start($info)', [StringComparison]::Ordinal)
    $startedAt = $invoke.IndexOf('$script:started = $true', [StringComparison]::Ordinal)
    $timeoutAt = $invoke.IndexOf('WaitForExit(180000)', [StringComparison]::Ordinal)
    Assert-True ($timeoutAt -ge 0) 'Не найдена граница ожидания installer.'
    $uncertainAt = $invoke.IndexOf('$script:setupUncertain = $true', $timeoutAt, [StringComparison]::Ordinal)
    $killAt = $invoke.IndexOf('taskkill.exe', [StringComparison]::Ordinal)
    Assert-True ($invoke.Contains('[IO.FileShare]::Read') -and $hashAt -ge 0 -and $startAt -ge 0 -and
        $hashAt -lt $startAt) 'Нет проверки удерживаемого setup.'
    Assert-True ($uncertainAt -ge 0 -and $killAt -ge 0 -and $timeoutAt -lt $uncertainAt -and
        $uncertainAt -lt $killAt) 'Timeout не помечен неопределённым до taskkill.'
    Assert-True ($startAt -ge 0 -and $startedAt -ge 0 -and $startAt -lt $startedAt) 'Мутация помечена до подтверждённого запуска installer.'
    Assert-True ($source.Contains('if ($started -and !$setupRunning -and !$setupUncertain -and !$resolved)') -and
        $source.Contains('if ($locked -and $resolved -and !$setupRunning -and !$setupUncertain)') -and
        $source.Contains('$parentExited -and $previousVerified -and !$setupRunning -and !$setupUncertain')) 'Неизвестный timeout не блокирует операции.'
    $restart = $source.IndexOf('if ($parentExited -and $previousVerified', [StringComparison]::Ordinal)
    Assert-True ($restart -ge 0) 'Не найдена ветка повторного запуска.'
    $restartVerified = $source.IndexOf('Assert-InstalledVersion $previous', $restart, [StringComparison]::Ordinal)
    $restartProcess = $source.IndexOf('$oldChild = Start-Process', $restart, [StringComparison]::Ordinal)
    $oldLiveness = $source.IndexOf('$oldChild.WaitForExit(10000)', $restart, [StringComparison]::Ordinal)
    $resolvedAfter = $source.IndexOf('$resolved = $true', $restart, [StringComparison]::Ordinal)
    Assert-True ($restartVerified -ge 0 -and $restartProcess -ge 0 -and $oldLiveness -ge 0 -and $resolvedAfter -ge 0 -and
        $restart -lt $restartVerified -and $restartVerified -lt $restartProcess -and
        $restartProcess -lt $oldLiveness -and $oldLiveness -lt $resolvedAfter) 'Повторный запуск или очистка не подтверждены.'
    Write-Host "Синтетические проверки кэша rollback пройдены ($($PSVersionTable.PSVersion))."
} finally {
    # Только созданная этим тестом папка; junction удаляется отдельно, не рекурсивно.
    if ($junction -and [IO.Directory]::Exists($junction)) { [IO.Directory]::Delete($junction, $false) }
    if ([IO.Directory]::Exists($fixture)) {
        Open-SafeDirectory $fixture $false | Out-Null
        [IO.Directory]::Delete($fixture, $true)
    }
}
