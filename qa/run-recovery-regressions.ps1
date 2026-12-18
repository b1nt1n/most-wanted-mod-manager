#requires -Version 7.3
param([string]$Source = (Join-Path $PSScriptRoot '..\NfsMwModTool'))
$ErrorActionPreference = 'Stop'
$root = [IO.Directory]::CreateTempSubdirectory('mwmm-recover-').FullName
$cli = "$root\bin\Release\net10.0\NfsMwModTool.exe"
$failures = [Collections.Generic.List[string]]::new()
function Write-Fixture([string]$file, [string]$content) {
    if (!$file.StartsWith("$root\")) { throw 'Path outside the fixture' }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
    [IO.File]::WriteAllText($file, $content)
}
function Test-Result([bool]$ok, [string]$what) {
    if (!$ok) { $failures.Add($what); Write-Host "FAIL $what" } else { Write-Host "PASS $what" }
}
function Invoke-Case([string[]]$arguments) {
    $psi = [Diagnostics.ProcessStartInfo]::new($cli)
    $psi.WorkingDirectory = $root
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.Environment['TEMP'] = $psi.Environment['TMP'] = $root
    $psi.Environment['MWMM_QA_SAVES_ROOT'] = "$root\profiles"
    $psi.Environment['MWMM_COMPONENTS_DIR'] = "$root\components"
    foreach ($arg in $arguments + @('--game',$game,'--json')) { $psi.ArgumentList.Add($arg) }
    $p = [Diagnostics.Process]::Start($psi)
    try {
        $json = $p.StandardOutput.ReadToEnd()
        $p.WaitForExit()
        $json | ConvertFrom-Json -Depth 50
    } finally { $p.Dispose() }
}
function Add-Example([string]$name, [string]$text) {
    Write-Fixture "$game\speed.exe" 'not executable'
    Write-Fixture "$root\$name\scripts\example.ini" $text
    $res = Invoke-Case @('install','--mod',"$root\$name",'--apply','--replace')
    if (!$res.Success -or !$res.TransactionPath.StartsWith("$root\")) { throw "Setup failed: $($res.Errors)" }
    $res.TransactionPath
}
function Get-Hash([string]$path) {
    if (Test-Path -LiteralPath $path) { (Get-FileHash -LiteralPath $path).Hash } else { '' }
}
try {
    # Redirect Windows Known Folders in a private build only. LOCALAPPDATA alone is insufficient.
    Copy-Item -LiteralPath "$Source\NfsMwModTool.csproj" -Destination $root
    foreach ($file in Get-ChildItem -LiteralPath $Source -Filter '*.cs') {
        $code = [IO.File]::ReadAllText($file.FullName) -replace '(?:System\.)?Environment\.GetFolderPath\((?:System\.)?Environment\.SpecialFolder\.LocalApplicationData\)', 'AppContext.BaseDirectory'
        if ($code.Contains('SpecialFolder.LocalApplicationData')) { throw "Unisolated path in $file" }
        Write-Fixture "$root\$($file.Name)" $code
    }
    Write-Fixture "$root\NuGet.Config" '<configuration><packageSources><clear /></packageSources></configuration>'
    dotnet build "$root\NfsMwModTool.csproj" -c Release -v:q -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Isolated build failed' }

    foreach ($case in 'player-added','player-edited','bad-backup','old-journal','valid-restore','valid-delete','already-restored') {
        $game = "$root\$case"
        $tx = Add-Example 'A' 'installed'
        $path = "$game\scripts\example.ini"
        $exists = $case -notin 'player-added','valid-delete'
        if (!$exists) {
            $disabled = Invoke-Case @('disable','--transaction',$tx)
            if (!$disabled.Success) { throw 'Disable failed' }
        }
        $dir = "$tx\state-change-backup-qa"
        [void][IO.Directory]::CreateDirectory($dir)
        $file = "$dir\scripts\example.ini"
        if ($exists) { Write-Fixture $file 'installed' }
        $snapshot = @{Target='scripts\example.ini'; Existed=$exists; BackupFile=$file; BeforeSha256=(Get-Hash $path)}
        if ($exists) { [IO.File]::Delete($path) } else { Write-Fixture $path 'installed' }
        if ($case -ne 'old-journal') { $snapshot.DesiredSha256 = Get-Hash $path }
        $state = @{
            GamePath=$game; TransactionPath=$tx; BackupRoot=$dir; Phase='applying'; Snapshots=@($snapshot)
            OriginalState=$(if ($exists) {'installed'} else {'disabled'})
            OriginalTransactionState='installed'; TargetState=$(if ($exists) {'disabled'} else {'installed'})
        }
        Write-Fixture "$tx\state-change.json" ($state | ConvertTo-Json -Depth 6)
        if ($case -in 'player-added','player-edited','old-journal') { Write-Fixture $path 'manual-progress' }
        if ($case -eq 'already-restored') { Write-Fixture $path 'installed' }
        if ($case -eq 'bad-backup') { Write-Fixture $file 'wrong' }
        $before = Get-Hash $path
        if ($case -eq 'already-restored') {
            $journalHash = Get-Hash "$tx\state-change.json"
            $retry = Invoke-Case @('disable','--transaction',$tx)
            Test-Result (!$retry.Success -and (Get-Hash "$tx\state-change.json") -eq $journalHash -and
                (Get-Hash $path) -eq $before) 'retry cannot erase an interrupted state change'
        }
        $r = Invoke-Case @('recover','--transaction',$tx)
        if ($case -in 'valid-restore','valid-delete','already-restored') {
            Test-Result ($r.results[0].Success -and (Get-Hash $path) -eq $snapshot.BeforeSha256 -and
                !(Test-Path "$tx\state-change.json")) "$case recovers expected state"
        } else {
            Test-Result (!$r.results[0].Success -and (Get-Hash $path) -eq $before -and
                (Test-Path "$tx\state-change.json") -and (Test-Path $dir)) "$case refuses destructive recovery and keeps evidence"
        }
    }
    $game = "$root\remove-interrupted"
    $tx = Add-Example 'A' 'installed'
    $path = "$game\scripts\example.ini"
    $dir = "$tx\state-change-backup-qa"
    $file = "$dir\scripts\example.ini"
    $state = @{
        GamePath=$game; TransactionPath=$tx; BackupRoot=$dir; Phase='applying'
        OriginalState='installed'; OriginalTransactionState='installed'; TargetState='rolledback'
        Snapshots=@(@{Target='scripts\example.ini'; Existed=$true; BackupFile=$file; BeforeSha256=(Get-Hash $path); DesiredSha256=''})
    }
    if (!(Invoke-Case @('remove','--transaction',$tx)).Success) { throw 'Setup remove failed' }
    Write-Fixture $file 'installed'
    Write-Fixture "$tx\state-change.json" ($state | ConvertTo-Json -Depth 6)
    $r = Invoke-Case @('forget','--transaction',$tx)
    Test-Result (!$r.Success -and (Test-Path "$tx\state-change.json") -and (Test-Path $file)) 'forget cannot destroy an uncommitted removal'
    Rename-Item -LiteralPath "$tx\mod.json" -NewName 'mod.held'
    $r = Invoke-Case @('recover','--transaction',$tx)
    Test-Result (!$r.results[0].Success -and !(Test-Path $path) -and (Test-Path "$tx\state-change.json") -and
        (Test-Path $file)) 'state recovery requires mod metadata before restoring any files'
    Rename-Item -LiteralPath "$tx\mod.held" -NewName 'mod.json'
    $r = Invoke-Case @('recover','--transaction',$tx)
    Test-Result ($r.results[0].Success -and (Get-Hash $path) -eq $state.Snapshots[0].BeforeSha256 -and
        (Get-Content "$tx\mod.json" -Raw|ConvertFrom-Json).State -eq 'installed') 'retry restores files and ownership together'

    $game = "$root\shared"
    $first = Add-Example 'A' 'shared'
    $second = Add-Example 'B' 'shared'
    Rename-Item -LiteralPath "$first\mod.json" -NewName 'mod.held'
    $r = Invoke-Case @('recover','--transaction',$first)
    Test-Result (!$r.results[0].Success -and (Test-Path "$game\scripts\example.ini") -and
        (Get-Content "$second\mod.json" -Raw|ConvertFrom-Json).State -eq 'installed') 'missing metadata cannot delete a shared file'
    Rename-Item -LiteralPath "$first\mod.held" -NewName 'mod.json'
    Rename-Item -LiteralPath "$second\mod.json" -NewName 'mod.held'
    $r = Invoke-Case @('remove','--transaction',$first)
    Test-Result (!$r.Success -and (Test-Path "$game\scripts\example.ini") -and
        (Get-Content "$first\mod.json" -Raw|ConvertFrom-Json).State -eq 'installed') 'remove cannot drop a shared file when another owner is unreadable'
    Rename-Item -LiteralPath "$second\mod.held" -NewName 'mod.json'
    Write-Fixture "$second\transaction.json" '{'
    $moved = Invoke-Case @('quarantine','--transaction',$second)
    if (!$moved.quarantined.StartsWith("$root\")) { throw 'Quarantine setup failed' }
    $r = Invoke-Case @('disable','--transaction',$first)
    Test-Result (!$r.Success -and (Test-Path "$game\scripts\example.ini")) 'quarantine must not release a shared file'

    $game = "$root\history"
    Write-Fixture "$game\scripts\example.ini" 'original'
    $first = Add-Example 'A' 'first'
    $second = Add-Example 'B' 'second'
    if (!(Invoke-Case @('remove','--transaction',$first)).Success) { throw 'first remove failed' }
    $r = Invoke-Case @('forget','--transaction',($first+'\'))
    Test-Result (!$r.Success -and (Test-Path "$first\backup\scripts\example.ini")) 'trailing separator preserves the inherited backup'
    Rename-Item -LiteralPath "$second\mod.json" -NewName 'mod.held'
    $r = Invoke-Case @('forget','--transaction',$first)
    Test-Result (!$r.Success -and (Test-Path "$first\backup\scripts\example.ini")) 'forget preserves the original while its dependent owner is unreadable'
    Rename-Item -LiteralPath "$second\mod.held" -NewName 'mod.json'
    $r = Invoke-Case @('remove','--transaction',$second)
    Test-Result ($r.Success -and [IO.File]::ReadAllText("$game\scripts\example.ini") -eq 'original') 'last owner can restore the original'
    $game = "$root\alias"
    $tx = Add-Example 'A' 'payload'
    $record = Get-Content "$tx\transaction.json" -Raw | ConvertFrom-Json
    $duplicate = $record.Files[0].PSObject.Copy()
    $duplicate.Target = 'scripts//EXAMPLE.ini'
    $record.Files += $duplicate
    $record.State = 'writing-assets'
    Write-Fixture "$tx\transaction.json" ($record | ConvertTo-Json -Depth 10)
    $r = Invoke-Case @('recover','--transaction',$tx)
    Test-Result (!$r.results[0].Success -and (Test-Path "$game\scripts\example.ini") -and
        ($r.results[0].Errors -join ' ') -match 'duplicate transaction target') 'old journal cannot replay a target under two spellings'

    $game = "$root\pending-overlay"
    $first = Add-Example 'A' 'first'
    $second = Add-Example 'B' 'second'
    # The progress marker was written, but the first rename never happened.
    $record = Get-Content "$second\transaction.json" -Raw | ConvertFrom-Json
    $record.State = 'publishing-assets'
    Write-Fixture "$second\transaction.json" ($record | ConvertTo-Json -Depth 10)
    Rename-Item -LiteralPath "$second\mod.json" -NewName 'mod.held'
    Write-Fixture "$second\asset-progress" '1'
    Write-Fixture "$game\scripts\example.ini" 'first'
    $r = Invoke-Case @('disable','--transaction',$first)
    Test-Result (!$r.Success -and (Get-Hash "$game\scripts\example.ini") -eq $record.Files[0].BeforeSha256) 'pending publication keeps the previous owner intact'
    $r = Invoke-Case @('recover','--transaction',$second)
    Test-Result ($r.results[0].Success -and (Invoke-Case @('disable','--transaction',$first)).Success) 'recovery releases the previous owner'

    foreach ($case in 'interrupted','missing-progress','invalid-progress') {
        $game = "$root\$case"
        Write-Fixture "$root\Batch\scripts\later.ini" 'player-file'
        $tx = Add-Example 'Batch' 'first'
        $record = Get-Content -Raw "$tx\transaction.json" | ConvertFrom-Json
        if ($record.Files.Count -ne 2 -or $record.Files[1].Target -ne 'scripts\later.ini') { throw 'Unexpected order' }
        $record.State = 'publishing-assets'
        Write-Fixture "$tx\transaction.json" ($record | ConvertTo-Json -Depth 10)
        Rename-Item -LiteralPath "$tx\mod.json" -NewName 'mod.held'
        # Only the first file was published. A user put identical bytes at a later target.
        if ($case -eq 'interrupted') { Write-Fixture "$tx\asset-progress" '1' }
        if ($case -eq 'invalid-progress') { Write-Fixture "$tx\asset-progress" '3' }
        Write-Fixture "$game\scripts\example.ini.nfsmwtmp-player" 'keep'
        $r = Invoke-Case @('recover','--transaction',$tx)
        $completed = $case -eq 'interrupted'
        Test-Result ($r.results[0].Success -eq $completed -and (Test-Path "$game\scripts\example.ini") -ne $completed -and
            (Test-Path "$game\scripts\example.ini.nfsmwtmp-player") -and (Test-Path "$game\scripts\later.ini")) "$case protects untouched files"
    }
    foreach ($case in 'keep','explicit','new','same') {
        $game = "$root\loader-$case"
        $mod = "$root\addon-$case"
        Write-Fixture "$game\speed.exe" 'fixture'
        $loader = "$game\dinput8.dll"
        $prior = if ($case -eq 'same') { 'bundled' } else { 'working' }
        if ($case -ne 'new') { Write-Fixture $loader $prior }
        Write-Fixture "$game\scripts\feature.ini" 'old'
        Write-Fixture "$mod\scripts\feature.ini" 'new'
        Write-Fixture "$mod\scripts\feature.asi" 'plugin'
        Write-Fixture "$mod\DINPUT8.dll" 'bundled'
        $options = @('--mod',$mod,'--replace')
        if ($case -eq 'explicit') { $options += '--replace-loader' }
        $plan = Invoke-Case (@('plan') + $options)
        $status = ($plan.Files | Where-Object Target -eq 'dinput8.dll').Status
        $expected = switch($case) { 'keep' {'dependency-present'} 'new' {'new'} 'explicit' {'replace'} 'same' {'same'} }
        Test-Result (!$plan.Blocked -and $status -eq $expected -and
            $plan.LoaderChoiceAvailable -eq ($case -in 'keep','explicit')) "loader preview $case"
        $result = Invoke-Case (@('install','--apply') + $options)
        $wanted = if ($case -eq 'keep') { 'working' } else { 'bundled' }
        Test-Result ($result.Success -and [IO.File]::ReadAllText($loader) -ceq $wanted -and
            [IO.File]::ReadAllText("$game\scripts\feature.ini") -eq 'new') "loader install $case"
        $removed = Invoke-Case @('remove','--transaction',$result.TransactionPath)
        Test-Result ($removed.Success -and [IO.File]::ReadAllText("$game\scripts\feature.ini") -eq 'old' -and
            $(if ($case -eq 'new') { !(Test-Path $loader) } else { [IO.File]::ReadAllText($loader) -ceq $prior })) "loader rollback $case"
    }
    $game = "$root\loader-explicit"
    $plan = Invoke-Case @('plan','--mod',"$root\addon-explicit",'--replace-loader')
    Test-Result ($plan.Blocked -and ($plan.Conflicts -join ' ') -match 'feature.ini') 'loader choice never authorizes other files'
    if ($failures.Count) { throw "$($failures.Count) recovery regressions failed" }
} finally {
    $fixture = Get-Item -LiteralPath $root
    if ($fixture.FullName -eq $root -and !$fixture.LinkType -and $fixture.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        $fixture.Name -like 'mwmm-recover-*' -and !(Get-ChildItem -LiteralPath $root -Force -Recurse -Attributes ReparsePoint)) {
        Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
    }
}
