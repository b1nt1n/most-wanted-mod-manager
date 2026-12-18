param([string]$Cli = (Join-Path $PSScriptRoot '..\NfsMwModTool\bin\Release\net10.0\NfsMwModTool.exe'))

$ErrorActionPreference = 'Stop'
$runId = [Guid]::NewGuid().ToString('N')
$root = Join-Path ([IO.Path]::GetTempPath()) "mwmm-core-check-$runId"
$transactions = [Collections.Generic.HashSet[string]]::new()
$failures = [Collections.Generic.List[string]]::new()

function Write-Sample([string]$path, [string]$value) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    $temporary = "$path.$runId.tmp"
    [IO.File]::WriteAllText($temporary, $value)
    [IO.File]::Move($temporary, $path, $true)
}

function Invoke-Manager([string[]]$arguments) {
    $lines = & $Cli @arguments --json
    $result = $lines | ConvertFrom-Json
    if ($result.TransactionPath -and $arguments[0] -in 'install','upgrade') {
        [void]$transactions.Add($result.TransactionPath)
    }
    return $result
}

function Install-Sample([string]$source) {
    $result = Invoke-Manager @('install','--game',$game,'--mod',$source,'--apply','--replace')
    if (!$result.Success) { throw "Setup failed for $source. $($result.Errors)" }
    return $result.TransactionPath
}

function Change-Sample([string]$verb, [string]$transaction) {
    Invoke-Manager @($verb,'--game',$game,'--transaction',$transaction)
}

function Check-Result([bool]$success, [string]$message) {
    if ($success) { Write-Host "PASS $message" }
    else {
        $failures.Add($message)
        Write-Host "FAIL $message"
    }
}

$previousSavesRoot = $env:MWMM_QA_SAVES_ROOT
$env:MWMM_QA_SAVES_ROOT = Join-Path $root 'qa-saves'
try {
    $game = Join-Path $root 'game'
    Write-Sample "$game\speed.exe" 'QA marker'
    Write-Sample "$root\Tuning.Red\scripts\red.ini" 'red'
    Write-Sample "$root\Tuning.Blue\scripts\blue.ini" 'blue'
    $red = Install-Sample "$root\Tuning.Red"
    $inventory = Invoke-Manager @('mods','--game',($game + '\'))
    Check-Result ($inventory.TransactionPath -contains $red) 'a trailing slash identifies the same game'
    $blue = Invoke-Manager @('plan','--game',$game,'--mod',"$root\Tuning.Blue")
    Check-Result (!$blue.Blocked -and !$blue.RequiresExplicitUpgrade) 'dotted folder names identify distinct mods'
    $same = Invoke-Manager @('plan','--game',$game,'--mod',"$root\Tuning.Red\")
    Check-Result ($same.RequiresExplicitUpgrade -eq $true) 'a trailing slash identifies the same package'
    $metadataPath = Join-Path $red 'mod.json'
    $oldMetadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json
    $oldMetadata.Name = 'Tuning'
    $oldMetadata.Id = 'tuning'
    $oldMetadata.PSObject.Properties.Remove('SourceFingerprint')
    Write-Sample $metadataPath ($oldMetadata | ConvertTo-Json -Depth 8)
    $same = Invoke-Manager @('plan','--game',$game,'--mod',"$root\Tuning.Red")
    $other = Invoke-Manager @('plan','--game',$game,'--mod',"$root\Tuning.Blue")
    Check-Result ($same.RequiresExplicitUpgrade -and !$other.RequiresExplicitUpgrade) 'older dotted-folder records match the original package only'

    $fakeGame = Join-Path $root 'fake-version'
    Write-Sample "$fakeGame\speed.exe" ''
    $fakeExe = [IO.File]::OpenWrite("$fakeGame\speed.exe")
    try { $fakeExe.SetLength(6029312) }
    finally { $fakeExe.Dispose() }
    $scan = Invoke-Manager @('doctor','--game',$fakeGame)
    Check-Result ($scan.MatchesVersion13 -eq $false) 'file size alone cannot identify a compatible game executable'

    Write-Sample "$root\variants\blue\scripts\paint.ini" 'blue'
    Write-Sample "$root\variants\green\scripts\paint.ini" 'green'
    [IO.Compression.ZipFile]::CreateFromDirectory("$root\variants","$root\options.zip")
    $plan = Invoke-Manager @('plan','--game',$game,'--mod',"$root\options.zip")
    $apply = Invoke-Manager @('install','--game',$game,'--mod',"$root\options.zip",'--apply','--replace')
    Check-Result ($plan.Blocked -and $plan.Conflicts -match 'paint.ini' -and !$apply.Success -and
        !$apply.TransactionPath -and !(Test-Path -LiteralPath "$game\scripts\paint.ini")) 'ambiguous targets stay blocked with replacement enabled'
    Write-Sample "$root\variants\green\scripts\paint.ini" 'blue'
    $plan = Invoke-Manager @('plan','--game',$game,'--mod',"$root\variants")
    Check-Result (!$plan.Blocked -and $plan.Files.Count -eq 1) 'duplicate identical assets are merged'

    Write-Sample "$root\current\scripts\version.ini" 'one'
    $old = Install-Sample "$root\current"
    Write-Sample "$root\current\scripts\version.ini" 'two'
    $preview = Invoke-Manager @('plan','--game',$game,'--mod',"$root\current",'--replace')
    Check-Result ($preview.ReplacingTransaction -eq $old -and $preview.ReplacingSource -eq "$root\current") 'upgrade preview identifies the exact installation and source'
    $new = Invoke-Manager @('upgrade','--game',$game,'--mod',"$root\current",'--apply','--replace')
    if (!$new.Success) { throw "Upgrade failed. $($new.Errors)" }
    $history = Invoke-Manager @('mods','--game',$game) | Where-Object TransactionPath -eq $old
    $enable = Change-Sample 'enable' $old
    Check-Result ('enable' -notin $history.SupportedActions -and !$enable.Success -and
        [IO.File]::ReadAllText("$game\scripts\version.ini") -eq 'two') 'old version cannot be reactivated alongside the replacement'
    $stale = Invoke-Manager @('upgrade','--game',$game,'--mod',"$root\current",'--apply','--replace',
        '--expected-source',$preview.SourceFingerprint,'--expected-transaction',$old)
    $active = Invoke-Manager @('mods','--game',$game) | Where-Object State -eq 'installed'
    Check-Result (!$stale.Success -and $active.TransactionPath -contains $new.TransactionPath) 'a second window cannot upgrade a different version than the one reviewed'

    Write-Sample "$game\scripts\baseline.ini" 'stock'
    Write-Sample "$root\A\scripts\baseline.ini" 'A'
    Write-Sample "$root\B\scripts\baseline.ini" 'B'
    $first = Install-Sample "$root\A"
    Write-Sample "$game\scripts\baseline.ini" 'manual'
    $blocked = Invoke-Manager @('install','--game',$game,'--mod',"$root\B",'--apply','--replace')
    Check-Result (!$blocked.Success -and !$blocked.TransactionPath -and
        [IO.File]::ReadAllText("$game\scripts\baseline.ini") -eq 'manual') 'file drift blocks overlapping writes before creating a transaction'
    if ($blocked.Success) { $null = Change-Sample 'remove' $blocked.TransactionPath }
    Write-Sample "$game\scripts\baseline.ini" 'A'
    if (!(Change-Sample 'remove' $first).Success) { throw 'Could not finish the initial chain' }
    Write-Sample "$game\scripts\baseline.ini" 'manual'
    $second = Install-Sample "$root\B"
    $removed = Change-Sample 'remove' $second
    Check-Result ($removed.Success -and [IO.File]::ReadAllText("$game\scripts\baseline.ini") -eq 'manual') 'a completed chain cannot overwrite a newer manual baseline'
    $stale = Change-Sample 'enable' $first
    Check-Result (!$stale.Success -and [IO.File]::ReadAllText("$game\scripts\baseline.ini") -eq 'manual') 'an older chain cannot be reactivated over the new baseline'
    $again = Change-Sample 'enable' $second
    $removed = Change-Sample 'remove' $second
    Check-Result ($again.Success -and $removed.Success -and
        [IO.File]::ReadAllText("$game\scripts\baseline.ini") -eq 'manual') 'the latest version can be reactivated and removed repeatedly'

    Write-Sample "$root\oldA\scripts\old.ini" 'legacy A'
    Write-Sample "$root\oldB\scripts\old.ini" 'legacy B'
    $legacyFirst = Install-Sample "$root\oldA"
    $legacyLast = Install-Sample "$root\oldB"
    foreach ($transaction in $legacyFirst,$legacyLast) {
        $journal = Join-Path $transaction 'transaction.json'
        $record = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
        $record.PSObject.Properties.Remove('InheritedBaselines')
        Write-Sample $journal ($record | ConvertTo-Json -Depth 10)
    }
    $removeFirst = Change-Sample 'remove' $legacyFirst
    $removeLast = Change-Sample 'remove' $legacyLast
    Check-Result ($removeFirst.Success -and $removeLast.Success -and
        !(Test-Path -LiteralPath "$game\scripts\old.ini")) 'legacy overlapping installs restore the original absence of the file'

    Write-Sample "$root\provider\scripts\shared.ini" 'shared'
    Write-Sample "$root\consumer\scripts\shared.ini" 'shared'
    $provider = Install-Sample "$root\provider"
    $consumer = Install-Sample "$root\consumer"
    $removed = Change-Sample 'remove' $provider
    Check-Result ($removed.Success -and (Test-Path -LiteralPath "$game\scripts\shared.ini")) 'identical file survives removal of its first owner'
    $removed = Change-Sample 'remove' $consumer
    Check-Result ($removed.Success -and !(Test-Path -LiteralPath "$game\scripts\shared.ini")) 'an identical-only mod remains removable'

    Write-Sample "$game\scripts\local.ini" 'player'
    Write-Sample "$root\already\scripts\local.ini" 'player'
    $existing = Install-Sample "$root\already"
    $removed = Change-Sample 'remove' $existing
    Check-Result ($removed.Success -and [IO.File]::ReadAllText("$game\scripts\local.ini") -eq 'player') 'preexisting identical files belong to the player'

    Write-Sample "$root\loader\dinput8.dll" 'loader'
    Write-Sample "$root\dependent\scripts\plugin.asi" 'plugin'
    $loader = Install-Sample "$root\loader"
    $plugin = Install-Sample "$root\dependent"
    $removal = Change-Sample 'remove' $loader
    Check-Result ((Test-Path -LiteralPath "$game\dinput8.dll") -and
        (Test-Path -LiteralPath "$game\scripts\plugin.asi")) 'a plugin without a bundled loader retains its dependency'
    $removed = Change-Sample 'remove' $plugin
    if (!$removal.Success) { $removal = Change-Sample 'remove' $loader }
    Check-Result ($removed.Success -and $removal.Success -and !(Test-Path -LiteralPath "$game\dinput8.dll")) 'both loader and plugin can be removed cleanly'

    Write-Sample "$root\edit\scripts\file.ini" 'planned'
    $preview = Invoke-Manager @('plan','--game',$game,'--mod',"$root\edit",'--include-inspection')
    $stamp = if ($preview.SourceFingerprint) { $preview.SourceFingerprint } else { 'missing' }
    Write-Sample "$root\edit\scripts\file.ini" 'changed'
    $attempt = Invoke-Manager @('install','--game',$game,'--mod',"$root\edit",'--apply','--expected-source',$stamp)
    Check-Result ($stamp.Length -eq 64 -and $preview.Inspection.Entries.Count -eq 1 -and
        !$attempt.Success -and !$attempt.TransactionPath -and !(Test-Path -LiteralPath "$game\scripts\file.ini")) 'confirmation rejects changes to a reviewed package before writing'
    Write-Sample "$root\edit\scripts\file.ini" 'planned'
    $attempt = Invoke-Manager @('install','--game',$game,'--mod',"$root\edit",'--apply','--expected-source',$stamp)
    Check-Result ($attempt.Success -and [IO.File]::ReadAllText("$game\scripts\file.ini") -eq 'planned') 'unchanged package content is accepted even after an identical rewrite'

    Write-Sample "$root\disabled\scripts\previous.ini" 'previous'
    $disabled = Install-Sample "$root\disabled"
    if (!(Change-Sample 'disable' $disabled).Success) { throw 'Could not disable test mod' }
    Write-Sample "$root\disabled\scripts\blocked.ini" 'new'
    [void][IO.Directory]::CreateDirectory("$game\scripts\blocked.ini")
    $failed = Invoke-Manager @('upgrade','--game',$game,'--mod',"$root\disabled",'--apply','--replace')
    $before = Invoke-Manager @('mods','--game',$game) | Where-Object TransactionPath -eq $disabled
    Check-Result (!$failed.Success -and $failed.TransactionState -eq 'rolledback' -and $before.State -eq 'disabled' -and
        !(Test-Path -LiteralPath "$game\scripts\previous.ini")) 'write failure during upgrade preserves disabled state'

    Write-Sample "$root\legacy\scripts\local.ini" 'player'
    $empty = Install-Sample "$root\legacy"
    $journal = Join-Path $empty 'transaction.json'
    $legacy = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
    $legacy.Files = @()
    $legacy.PSObject.Properties.Remove('InheritedBaselines')
    Write-Sample $journal ($legacy | ConvertTo-Json -Depth 10)
    $row = Invoke-Manager @('mods','--game',$game) | Where-Object TransactionPath -eq $empty
    $removed = Change-Sample 'remove' $empty
    Check-Result ($row.SupportedActions -contains 'remove' -and $removed.Success -and
        [IO.File]::ReadAllText("$game\scripts\local.ini") -eq 'player') 'legacy empty installs can be retired without touching the player file'

    Write-Sample "$root\stockLoader\dinput8.dll" 'managed'
    $stockLoader = Install-Sample "$root\stockLoader"
    Write-Sample "$game\dinput8.dll" 'manual'
    $drift = Invoke-Manager @('plan','--game',$game,'--mod',"$root\dependent")
    Check-Result ($drift.Blocked -and $drift.Conflicts -match 'dinput8.dll') 'an implicit loader dependency cannot absorb external edits'
    Write-Sample "$game\dinput8.dll" 'managed'
    if (!(Change-Sample 'remove' $stockLoader).Success) { throw 'Loader cleanup failed' }

    Write-Sample "$root\copyA\scripts\lost.ini" 'one'
    Write-Sample "$root\copyB\scripts\lost.ini" 'two'
    $lower = Install-Sample "$root\copyA"
    $upper = Install-Sample "$root\copyB"
    if (!(Change-Sample 'remove' $lower).Success) { throw 'Could not remove lower layer' }
    $journal = Join-Path $upper 'transaction.json'
    $damaged = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
    $damaged.InheritedBaselines.'scripts\lost.ini' = 'missing-origin'
    Write-Sample $journal ($damaged | ConvertTo-Json -Depth 10)
    $inventory = Invoke-Manager @('mods','--game',$game)
    $affected = $inventory | Where-Object TransactionPath -eq $upper
    $refused = Change-Sample 'remove' $upper
    Check-Result ($inventory.TransactionPath -contains $red -and $affected.SupportedActions -notcontains 'remove' -and
        !$refused.Success -and [IO.File]::ReadAllText("$game\scripts\lost.ini") -eq 'two') 'missing original metadata blocks the affected change without hiding other mods'

    $journal = Join-Path $red 'transaction.json'
    $reader = [IO.File]::Open($journal, 'Open', 'Read', 'Read')
    $start = [Diagnostics.ProcessStartInfo]::new($Cli)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    foreach ($argument in 'remove','--game',$game,'--transaction',$red,'--json') {
        $start.ArgumentList.Add($argument)
    }
    try {
        $process = [Diagnostics.Process]::Start($start)
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while (!$process.HasExited -and [DateTime]::UtcNow -lt $deadline -and
            ![IO.Directory]::GetFiles($red,'transaction.json.nfsmwjournal-*').Length) {
            Start-Sleep -Milliseconds 5
        }
        Start-Sleep -Milliseconds 50
    }
    finally { $reader.Dispose() }
    $outcome = $process.StandardOutput.ReadToEnd() | ConvertFrom-Json
    $process.WaitForExit()
    Check-Result ($process.ExitCode -eq 0 -and $outcome.Success -and
        ![IO.Directory]::GetFiles($red,'transaction.json.nfsmwjournal-*').Length) 'a brief journal reader cannot interrupt a committed file change'
    $process.Dispose()

    if ($failures.Count) { throw "$($failures.Count) core regressions failed." }
}
finally {
    $env:MWMM_QA_SAVES_ROOT = $previousSavesRoot
    $store = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'NfsMwModTool\transactions'
    foreach ($transaction in $transactions) {
        $item = Get-Item -LiteralPath $transaction
        if ($item.Parent.FullName -ne $store -or $item.LinkType) { throw 'Unexpected test transaction location' }
        $record = Get-Content -LiteralPath (Join-Path $item.FullName 'transaction.json') -Raw | ConvertFrom-Json
        if ($record.GamePath -ne $game) { throw 'Unexpected game path in test transaction' }
        Remove-Item -LiteralPath $item.FullName -Recurse -Force
    }
    $fixture = Get-Item -LiteralPath $root
    if ($fixture.FullName -eq [IO.Path]::GetFullPath($root) -and !$fixture.LinkType -and $fixture.Name -eq "mwmm-core-check-$runId") {
        Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
    }
}
