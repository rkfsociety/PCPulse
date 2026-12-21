$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('pcpulse-packages-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
$previous = $env:PULSE_MODULE_PACKAGES
try {
    foreach ($item in @(
        @{ Name = 'MemPulse'; Version = '0.2.48' },
        @{ Name = 'DiskPulse'; Version = '0.1.3' },
        @{ Name = 'NetPulse'; Version = '0.1.1' }
    )) {
        $id = $item.Name.ToLowerInvariant()
        $file = "$id-module-$($item.Version)-win-x64.zip"
        & gh release download "v$($item.Version)" --repo "rkfsociety/$($item.Name)" --pattern $file --pattern "$file.sha256" --dir $root
        if ($LASTEXITCODE -ne 0) { throw "Не удалось загрузить $file." }
        $expected = ((Get-Content -LiteralPath (Join-Path $root "$file.sha256") -Raw).Trim() -split '\s+')[0]
        if ($expected -notmatch '^[a-fA-F0-9]{64}$' -or
            (Get-FileHash -LiteralPath (Join-Path $root $file) -Algorithm SHA256).Hash -ne $expected) {
            throw "Ошибка SHA256 $file."
        }
    }
    $env:PULSE_MODULE_PACKAGES = $root
    & dotnet test tests/PCPulse.Tests/PCPulse.Tests.csproj -c Release --no-build --filter 'FullyQualifiedName~PulseFamIntegrationTests'
    if ($LASTEXITCODE -ne 0) { throw 'Проверка модулей не пройдена.' }
} finally {
    $env:PULSE_MODULE_PACKAGES = $previous
    if ([IO.Path]::GetFileName($root) -match '^pcpulse-packages-[a-f0-9]{32}$' -and
        [IO.Path]::GetDirectoryName($root) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        [IO.Directory]::Delete($root, $true)
    }
}
