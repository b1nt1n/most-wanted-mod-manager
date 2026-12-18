param(
    [Parameter(Mandatory = $true)][string]$GamePath,
    [string]$BackendDll = (Join-Path $PSScriptRoot '..\NfsMwModTool\bin\Release\net10.0\NfsMwModTool.dll')
)

# Read-only timing of the existing inventory checks. No install/recovery method is invoked.
$ErrorActionPreference = 'Stop'
$gameRoot = [IO.Path]::GetFullPath($GamePath)
$backendPath = [IO.Path]::GetFullPath($BackendDll)
if (!(Test-Path -LiteralPath (Join-Path $gameRoot 'speed.exe') -PathType Leaf)) {
    throw 'The selected game root must contain speed.exe.'
}
$backend = [Reflection.Assembly]::LoadFrom($backendPath)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$engine = $backend.GetType('InstallEngine', $true)
$recordType = $backend.GetType('TransactionRecord', $true)
$snapshotType = $backend.GetType('GuidedDatabaseSnapshot', $true)
$programType = $backend.GetType('Program', $true)
$statusMethod = $programType.GetMethods($flags) | Where-Object Name -Like '*g__GetTransactionStatus|*'
$metadataMethod = $engine.GetMethod('ValidateTransactionMetadata', $flags)
$activeMethod = $engine.GetMethod('GetActiveTransactionIssues', $flags)
$enableMethod = $engine.GetMethod('GetEnableStateIssues', $flags)
$snapshotMethod = $backend.GetType('ToolRunner', $true).GetMethod('ValidateSnapshotMetadata', $flags)
$jsonOptions = [System.Text.Json.JsonSerializerOptions]::new()
$transactionRoot = Join-Path $env:LOCALAPPDATA 'NfsMwModTool\transactions'
$timings = [Collections.Generic.List[object]]::new()
$lock = $backend.GetType('GameOperationLock', $true).GetMethod('Acquire', $flags).Invoke($null, @($gameRoot))
$wholeRun = [Diagnostics.Stopwatch]::StartNew()
try {
    foreach ($directory in (Get-ChildItem -LiteralPath $transactionRoot -Directory | Sort-Object Name -Descending)) {
        $recordPath = Join-Path $directory.FullName 'transaction.json'
        if (!(Test-Path -LiteralPath $recordPath -PathType Leaf)) { continue }
        try {
            $record = [System.Text.Json.JsonSerializer]::Deserialize([IO.File]::ReadAllText($recordPath), $recordType, $jsonOptions)
        } catch { continue }
        if ($null -eq $record -or [IO.Path]::GetFullPath($record.GamePath) -ine $gameRoot) { continue }
        $callArguments = [object[]]@($directory.FullName, $record, $gameRoot)
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $metadataIssues = $metadataMethod.Invoke($null, $callArguments)
        $metadataMs = $timer.Elapsed.TotalMilliseconds
        $timer.Restart()
        $activeIssues = $activeMethod.Invoke($null, $callArguments)
        $activeMs = $timer.Elapsed.TotalMilliseconds
        $snapshot = $null
        $snapshotIssues = @()
        $snapshotPath = Join-Path $directory.FullName 'guided-database.json'
        $timer.Restart()
        if (Test-Path -LiteralPath $snapshotPath -PathType Leaf) {
            $snapshot = [System.Text.Json.JsonSerializer]::Deserialize([IO.File]::ReadAllText($snapshotPath), $snapshotType, $jsonOptions)
            if ($null -ne $snapshot) {
                $snapshotIssues = $snapshotMethod.Invoke($null, [object[]]@($directory.FullName, $snapshot, $gameRoot))
            }
        }
        $snapshotMs = $timer.Elapsed.TotalMilliseconds
        $mod = $null
        $modPath = Join-Path $directory.FullName 'mod.json'
        if (Test-Path -LiteralPath $modPath -PathType Leaf) {
            try { $mod = [IO.File]::ReadAllText($modPath) | ConvertFrom-Json } catch { }
        }
        $state = if ($null -ne $mod) { $mod.State } else { $record.State }
        $status = 'not checked: metadata issues'
        $statusMs = 0.0
        if ($metadataIssues.Count -eq 0 -and $activeIssues.Count -eq 0 -and $snapshotIssues.Count -eq 0) {
            $statusArguments = [object[]]@($gameRoot, $directory.FullName, $record, $snapshot, $state, $false, '')
            $timer.Restart()
            $status = $statusMethod.Invoke($null, $statusArguments)
            $statusMs = $timer.Elapsed.TotalMilliseconds
        }
        $enableMs = 0.0
        if ($null -ne $mod -and $state -in @('disabled', 'rolledback')) {
            $timer.Restart()
            $null = $enableMethod.Invoke($null, $callArguments)
            $enableMs = $timer.Elapsed.TotalMilliseconds
        }
        $timings.Add([pscustomobject]@{
            Id = $directory.Name
            State = $state
            Files = $record.Files.Count
            MetadataMs = [math]::Round($metadataMs, 2)
            ActiveMs = [math]::Round($activeMs, 2)
            SnapshotMs = [math]::Round($snapshotMs, 2)
            StatusMs = [math]::Round($statusMs, 2)
            EnableMs = [math]::Round($enableMs, 2)
            Status = $status
            TotalMs = [math]::Round($metadataMs + $activeMs + $snapshotMs + $statusMs + $enableMs, 2)
        })
    }
} finally {
    $wholeRun.Stop()
    $lock.Dispose()
}
[pscustomobject]@{
    ElapsedSeconds = [math]::Round($wholeRun.Elapsed.TotalSeconds, 3)
    EntryCount = $timings.Count
    StageMilliseconds = [pscustomobject]@{
        Metadata = [math]::Round(($timings | Measure-Object MetadataMs -Sum).Sum, 2)
        Active = [math]::Round(($timings | Measure-Object ActiveMs -Sum).Sum, 2)
        Snapshot = [math]::Round(($timings | Measure-Object SnapshotMs -Sum).Sum, 2)
        Status = [math]::Round(($timings | Measure-Object StatusMs -Sum).Sum, 2)
        Enable = [math]::Round(($timings | Measure-Object EnableMs -Sum).Sum, 2)
    }
    SlowestEntries = @($timings | Sort-Object TotalMs -Descending | Select-Object -First 8)
} | ConvertTo-Json -Depth 5
