param([switch]$SkipInstaller)

$ErrorActionPreference = 'Stop'
$log = Join-Path ([IO.Path]::GetTempPath()) ('pcpulse-update-ci-' + [Guid]::NewGuid().ToString('N') + '.log')
$script = Join-Path $PSScriptRoot 'test-windows-update.ps1'
$pwsh = (Get-Process -Id $PID).Path
$extra = if ($SkipInstaller) { ' -SkipInstaller' } else { '' }
# Redirect at the OS level so a GUI child cannot keep the runner's output pipe open.
$command = '""' + $pwsh + '" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $script + '"' + $extra + ' > "' + $log + '" 2>&1"'
$info = [Diagnostics.ProcessStartInfo]::new($env:ComSpec)
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.Arguments = '/d /s /c ' + $command
$process = [Diagnostics.Process]::Start($info)
if ($null -eq $process) { throw 'Cannot start update test.' }
try {
    if (!$process.WaitForExit(420000)) {
        $process.Kill($true)
        $process.WaitForExit(10000) | Out-Null
        throw "Update test timed out. Log: $log"
    }
    if ($process.ExitCode -ne 0) { throw "Update test failed with exit code $($process.ExitCode)." }
} finally {
    $process.Dispose()
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log }
}
