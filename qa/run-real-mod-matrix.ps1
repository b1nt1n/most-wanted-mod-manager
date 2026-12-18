param(
    [Parameter(Mandatory)][string]$LabRoot,
    [Parameter(Mandatory)][string]$ReportRoot,
    [Parameter(Mandatory)][string[]]$ModPaths,
    [switch]$AllowGuided,
    [switch]$Replace,
    [switch]$PlanOnly
)

$ErrorActionPreference = 'Stop'
$lab = (Resolve-Path -LiteralPath $LabRoot).Path
$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$relative = [IO.Path]::GetRelativePath($temp, $lab)
if ($relative -notmatch '^mwmm-mod-matrix-[a-f0-9]{32}$') {
    throw "Expected a disposable MWMM test root under Temp"
}
$game = Join-Path $lab 'Game'
$packages = Join-Path $lab 'Packages'
$cli = Join-Path $lab 'Runner/NfsMwModTool.exe'
if (@(Get-Item -LiteralPath $lab,$game,$packages,$cli | Where-Object {
        $_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)
    }).Count -or
    @(Get-ChildItem -LiteralPath $game,$packages -Recurse -Force -Attributes ReparsePoint).Count) {
    throw "The disposable game and packages must be regular files"
}
New-Item -ItemType Directory -Path $ReportRoot -Force | Out-Null
$reportFile = Join-Path $ReportRoot 'cases.json'
$results = [Collections.Generic.List[object]]::new()

function Get-GameFingerprint {
    @(Get-ChildItem -LiteralPath $game -File -Force -Recurse | Sort-Object FullName | ForEach-Object {
        $stream = [IO.File]::OpenRead($_.FullName)
        try {
            '{0} {1}' -f [IO.Path]::GetRelativePath($game, $_.FullName),
                [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
        }
        finally { $stream.Dispose() }
    })
}

function Invoke-MatrixCli([string]$log, [string[]]$cliArgs) {
    $previousSavesRoot = $env:MWMM_QA_SAVES_ROOT
    try {
        $env:MWMM_QA_SAVES_ROOT = Join-Path $lab 'qa-saves'
        $lines = & $cli @cliArgs --json 2>&1
        $code = $LASTEXITCODE
    } finally { $env:MWMM_QA_SAVES_ROOT = $previousSavesRoot }
    $raw = ($lines | ForEach-Object { [string]$_ }) -join [Environment]::NewLine
    Set-Content -LiteralPath $log -Value $raw
    $parsed = $null
    try { $parsed = $raw | ConvertFrom-Json } catch {}
    [pscustomobject]@{ Code = $code; Data = $parsed }
}

if (!$PlanOnly) { $baseline = Get-GameFingerprint }
for ($index = 0; $index -lt $ModPaths.Count; $index++) {
    $file = (Resolve-Path -LiteralPath $ModPaths[$index]).Path
    if (!$file.StartsWith($packages + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Package is outside the test input directory: $file"
    }
    $prefix = Join-Path $ReportRoot ('case-{0:00}' -f ($index + 1))
    $row = [ordered]@{ Name = [IO.Path]::GetFileName($file); Path = $file; Status = 'pending' }
    try {
        $inspect = Invoke-MatrixCli "$prefix-inspect.json" @('inspect', '--mod', $file)
        $planArgs = @('plan', '--game', $game, '--mod', $file)
        if ($Replace) { $planArgs += '--replace' }
        $plan = Invoke-MatrixCli "$prefix-plan.json" $planArgs
        $row.Pipeline = $inspect.Data.Pipeline
        $row.PlannedFiles = @($plan.Data.Files | Where-Object { $null -ne $_ }).Count
        $row.BinaryScripts = @($inspect.Data.BinaryScripts | Where-Object { $_ }).Count
        $row.VltScripts = @($inspect.Data.VltScripts | Where-Object { $_ }).Count
        $guided = $row.BinaryScripts + $row.VltScripts -gt 0
        if ($inspect.Code -ne 0 -or !$inspect.Data -or !$plan.Data -or $plan.Data.Blocked) {
            $row.Status = 'preflight-blocked'
            $row.Conflicts = $plan.Data.Conflicts
            continue
        }
        if ($row.PlannedFiles -eq 0 -and !$guided) {
            $row.Status = 'no-installable-payload'
            continue
        }
        if ($PlanOnly -or ($guided -and !$AllowGuided)) {
            $row.Status = 'preflight-passed'
            continue
        }

        $install = @('install', '--game', $game, '--mod', $file, '--apply', '--timeout-seconds', '120')
        if ($guided) { $install += '--guided' }
        if ($Replace) { $install += '--replace' }
        $applied = Invoke-MatrixCli "$prefix-install.json" $install
        $row.InstallExit = $applied.Code
        $row.BackendState = $applied.Data.TransactionState
        $row.Applied = $applied.Code -eq 0 -and $applied.Data.Success -and $row.BackendState -eq 'installed'
        $row.Errors = $applied.Data.Errors
        $row.Stages = $applied.Data.Stages
        $transaction = $applied.Data.TransactionPath
        if ($transaction) {
            $record = Get-Content -LiteralPath (Join-Path $transaction 'transaction.json') -Raw | ConvertFrom-Json
            if ($record.GamePath -ne $game) { throw "Install reported a transaction for a different game" }
            if ($record.State -ne 'rolledback') {
                $verb = if ($record.State -eq 'installed') { 'remove' } else { 'recover' }
                $rolledBack = Invoke-MatrixCli "$prefix-rollback.json" @($verb, '--game', $game, '--transaction', $transaction)
                $row.RollbackExit = $rolledBack.Code
                if ($rolledBack.Code -ne 0) { throw "Cannot continue on a fixture with an incomplete rollback" }
            }
        }
        $diff = @(Compare-Object $baseline (Get-GameFingerprint))
        $row.TreeDifferences = $diff.Count
        if ($diff.Count) {
            $diff | ConvertTo-Json | Set-Content -LiteralPath "$prefix-tree-diff.json"
            throw "The game tree changed after rollback"
        }
        $row.Status = if ($row.Applied) { 'installed-and-rolled-back' } else { 'install-failed-no-drift' }
    }
    catch {
        $row.Status = 'stopped'
        $row.Error = $_.Exception.Message
        throw
    }
    finally {
        $results.Add([pscustomobject]$row)
        ConvertTo-Json -InputObject @($results.ToArray()) -Depth 6 | Set-Content -LiteralPath $reportFile
        Write-Output "$($row.Status) $($row.Name)"
    }
}
