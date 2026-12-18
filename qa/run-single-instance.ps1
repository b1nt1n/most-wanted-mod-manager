param([string]$Gui = (Join-Path $PSScriptRoot '..\NfsMwModTool.NewGui\bin\Release\net10.0-windows\NfsMwModTool.NewGui.exe'))

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Gui).ProviderPath
$mainTitle = 'Most Wanted Mod Manager'
$settings = Join-Path ([IO.Path]::GetTempPath()) "mwmm-single-instance-$([Guid]::NewGuid().ToString('N')).json"
$owned = [Collections.Generic.List[Diagnostics.Process]]::new()

function Start-TestManager {
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.ArgumentList.Add("--qa-settings-file=$settings")
    $process = [Diagnostics.Process]::Start($start)
    $owned.Add($process)
    return $process
}

function Wait-TestWindow([Diagnostics.Process]$process) {
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "Unexpected exit $($process.ExitCode) before showing a window" }
        if ($process.MainWindowHandle -ne 0 -and $process.MainWindowTitle) { return $process.MainWindowTitle }
        Start-Sleep -Milliseconds 50
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Window did not appear for test process $($process.Id)"
}

function Close-TestWindow([Diagnostics.Process]$process, [int]$expectedExit) {
    if (!$process.CloseMainWindow() -or !$process.WaitForExit(10000) -or $process.ExitCode -ne $expectedExit) {
        throw "Unexpected close result for $($process.Id), expected exit $expectedExit"
    }
}

try {
    if (Get-Process -Name 'NfsMwModTool.NewGui' -ErrorAction SilentlyContinue) {
        throw 'Close the existing manager before running the isolated launch test.'
    }
    [IO.File]::WriteAllText($settings, '{"Language":"ru","RememberGame":false,"RememberMod":false}')
    $initialHash = (Get-FileHash -LiteralPath $settings).Hash
    $batch = @(1..5 | ForEach-Object { Start-TestManager })
    $titles = @($batch | ForEach-Object { Wait-TestWindow $_ })
    $primary = @($batch | Where-Object MainWindowTitle -eq $mainTitle)
    $errors = @($batch | Where-Object MainWindowTitle -eq 'Ошибка запуска')
    if ($primary.Count -ne 1 -or $errors.Count -ne 4) { throw "Unexpected windows: $($titles -join ', ')" }
    foreach ($window in $errors) { Close-TestWindow $window 1 }
    if ($primary[0].HasExited -or (Get-FileHash -LiteralPath $settings).Hash -ne $initialHash) {
        throw 'Duplicate launch disturbed the primary process or changed its settings'
    }
    Write-Host 'PASS five simultaneous launches produce one manager and four errors with exit code 1'
    Close-TestWindow $primary[0] 0

    [IO.File]::WriteAllText($settings, '{"Language":"en","DarkTheme":false}')
    $reopened = Start-TestManager
    if ((Wait-TestWindow $reopened) -ne $mainTitle) { throw 'Normal restart failed' }
    $duplicate = Start-TestManager
    if ((Wait-TestWindow $duplicate) -ne 'Launch error') { throw 'English duplicate window missing' }
    Write-Host 'PASS normal restart and English duplicate warning'

    # Keep the duplicate dialog open to catch a stale lock after a primary process crash.
    $reopened.Kill()
    if (!$reopened.WaitForExit(10000)) { throw 'Test process did not exit' }
    $replacement = Start-TestManager
    if ((Wait-TestWindow $replacement) -ne $mainTitle) { throw 'Restart after interrupted exit failed' }
    Close-TestWindow $duplicate 1
    Close-TestWindow $replacement 0
    Write-Host 'PASS a pending warning cannot prevent restart after an interrupted exit'
}
finally {
    foreach ($process in $owned) {
        if (!$process.HasExited) {
            [void]$process.CloseMainWindow()
            if (!$process.WaitForExit(3000)) { $process.Kill(); $process.WaitForExit() }
        }
        $process.Dispose()
    }
    Remove-Item -LiteralPath $settings,"$settings.bak" -Force -ErrorAction SilentlyContinue
}
