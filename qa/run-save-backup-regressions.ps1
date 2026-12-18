#requires -Version 7.0
# pwsh -NoProfile -File qa/run-save-backup-regressions.ps1 -Cli C:\build\NfsMwModTool.exe
param([string]$Cli = (Join-Path $PSScriptRoot '..\NfsMwModTool\bin\Release\net10.0\NfsMwModTool.exe'))

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$Cli = (Get-Item -LiteralPath $Cli).FullName
$temp = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName
$root = Join-Path $temp "mwmm-saves-$([guid]::NewGuid().ToString('N'))"
$game = Join-Path $root 'Test Game'
$qa = Join-Path $root 'QA'
$saves = Join-Path $qa 'Documents\NFS Most Wanted'
$store = Join-Path $qa 'store'

function Assert-That([bool]$condition, [string]$message) {
    if (!$condition) { throw "FAIL $message" }
}

function Write-Sample([string]$path, [string]$value) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path, $value)
}

function Get-FixtureState {
    (Get-ChildItem -LiteralPath $root -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
        "$($_.FullName) $((Get-FileHash -LiteralPath $_.FullName).Hash)"
    }) -join "`n"
}

function Invoke-Saves([string]$command, [string[]]$options = @(), [string]$folder = $game,
                      [string]$expectedPath = $saves, [string]$expectedError, [string]$stopAfterWrite) {
    if ($expectedError) { $before = Get-FixtureState }
    $start = [Diagnostics.ProcessStartInfo]::new($Cli)
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $start.Environment['MWMM_QA_SAVES_ROOT'] = $qa
    $start.Environment['TEMP'] = $start.Environment['TMP'] = $root
    $start.Environment['USERPROFILE'] = $root
    $start.Environment['LOCALAPPDATA'] = "$root\Local"
    $start.Environment['APPDATA'] = "$root\Roaming"
    foreach ($arg in @($command, '--game', $folder, '--json') + $options) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if ($stopAfterWrite) {
            # Stop only this fixture's CLI, after publishing a file and before the batch finishes.
            try {
                $deadline = [DateTime]::UtcNow.AddSeconds(20)
                while (!$process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
                    if ([IO.File]::Exists($stopAfterWrite)) {
                        $process.Kill()
                        $process.WaitForExit()
                        return
                    }
                }
                throw 'Could not interrupt the fixture during restore'
            } finally {
                if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
            }
        }
        $stderr = $process.StandardError.ReadToEndAsync()
        $stdout = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        $code = $process.ExitCode
        $context = "$command $options (exit $code) $($stderr.Result)"
    }
    finally { $process.Dispose() }

    Assert-That (($code -ne 0) -eq [bool]$expectedError) "$context $stdout"
    $result = $stdout | ConvertFrom-Json
    Assert-That ($result.Changed -is [bool] -and $result.Backups -is [array]) "$context invalid JSON result"
    if ($expectedError) {
        Assert-That (!$result.Changed -and $result.Error -ceq $expectedError) "$context expected $expectedError, got $stdout"
        Assert-That ((Get-FixtureState) -ceq $before) "$context files changed despite refusal"
    } else {
        Assert-That ($null -eq $result.Error -and $result.SavePath -eq $expectedPath) "$context unexpected error or save path"
        $path = [IO.Path]::GetFullPath($result.BackupPath)
        Assert-That ($path -eq $result.BackupPath -and [IO.Path]::GetDirectoryName($path) -eq $store -and
            [IO.Path]::GetFileName($path) -match '^[0-9a-f]+$') "$context unexpected backup path"
        if ($command -eq 'saves') { Assert-That (!$result.Changed) 'listing saves reported a change' }
    }
    return $result
}

function Write-Profiles([int]$version) {
    Write-Sample "$saves\ACE\ACE" "A$version"
    Write-Sample "$saves\ACE\Presets\paint.bin" "P$version"
    Write-Sample "$saves\BOB\BOB" "B$version"
}

function Assert-Profiles([int]$ace, [int]$bob) {
    Assert-That ([IO.File]::ReadAllText("$saves\ACE\ACE") -ceq "A$ace" -and
        [IO.File]::ReadAllText("$saves\ACE\Presets\paint.bin") -ceq "P$ace" -and
        [IO.File]::ReadAllText("$saves\BOB\BOB") -ceq "B$bob") "expected ACE v$ace and BOB v$bob"
    Assert-That ([IO.File]::ReadAllText("$saves\Settings.ini") -ceq 'current' -and
        [IO.File]::ReadAllText("$saves\ACE\notes.txt") -ceq 'keep' -and
        [IO.File]::ReadAllText("$saves\ACE\Presets\notes.txt") -ceq 'keep preset notes' -and
        [IO.File]::ReadAllText("$saves\Other\readme.txt") -ceq 'keep folder') 'unrelated files were changed'
}

function Assert-Backup($entry, [int]$version, [string]$reason = 'manual') {
    Assert-That ($entry.Id -match '^[a-z0-9_.-]+$' -and $entry.Valid -is [bool] -and $entry.Valid -and
        $entry.Reason -ceq $reason -and !$entry.ModName -and [DateTimeOffset]$entry.CreatedUtc -gt [DateTimeOffset]::MinValue -and
        ($entry.Profiles | Sort-Object) -join ',' -eq 'ACE,BOB' -and
        $entry.FileCount -eq 3 -and $entry.Bytes -eq 6) "incorrect metadata for v$version"
    $zip = [IO.Compression.ZipFile]::OpenRead("$history\$($entry.Id).zip")
    try {
        Assert-That (!($zip.Entries.Name -match '^(Settings\.ini|.*\.txt)$')) 'unrelated files included in ZIP'
        $expected = @{ 'ACE/ACE' = "A$version"; 'ACE/Presets/paint.bin' = "P$version"; 'BOB/BOB' = "B$version" }
        foreach ($name in $expected.Keys) {
            Assert-That (@($zip.Entries | Where-Object FullName -eq $name).Count -eq 1) "expected one $name in ZIP v$version"
            $reader = [IO.StreamReader]::new($zip.GetEntry($name).Open())
            try { Assert-That ($reader.ReadToEnd() -ceq $expected[$name]) "wrong $name in ZIP v$version" }
            finally { $reader.Dispose() }
        }
    }
    finally { $zip.Dispose() }
}

try {
    Write-Sample "$game\speed.exe" 'QA marker'
    [void][IO.Directory]::CreateDirectory($qa)
    $empty = Invoke-Saves saves
    $history = $empty.BackupPath
    Assert-That ($empty.Backups.Count -eq 0) 'expected empty history'
    Write-Host 'PASS empty save history and isolated paths'

    Write-Sample "$saves\Settings.ini" 'original'
    Write-Sample "$saves\ACE\notes.txt" 'keep'
    Write-Sample "$saves\ACE\Presets\notes.txt" 'keep preset notes'
    Write-Sample "$saves\Other\readme.txt" 'keep folder'
    $noProfiles = Invoke-Saves backup-saves
    Assert-That (!$noProfiles.Changed -and !$noProfiles.Backups.Count) 'settings alone created a backup'
    Write-Profiles 1
    $manual = Invoke-Saves backup-saves
    Assert-That ($manual.Changed -and $manual.Backups.Count -eq 1) 'manual backup was not created'
    $first = $manual.Backups[0]
    Assert-Backup $first 1
    Write-Sample "$saves\Settings.ini" 'current'
    $before = Get-FixtureState
    $duplicate = Invoke-Saves backup-saves
    Assert-That (!$duplicate.Changed -and $duplicate.Backups.Count -eq 1 -and
        $duplicate.Backups[0].Id -eq $first.Id -and (Get-FixtureState) -ceq $before) 'duplicate wrote a new backup'
    Write-Host 'PASS manual ZIP, metadata and duplicate suppression'

    Write-Profiles 2
    $next = Invoke-Saves backup-saves
    Assert-That ($next.Changed -and $next.Backups.Count -eq 2 -and $next.Backups[1].Id -eq $first.Id -and
        $next.Backups[0].Id -ne $first.Id) 'same-size edits must create a newer backup'
    $second = $next.Backups[0]
    Assert-Backup $second 2
    Write-Profiles 3
    $restore = @('--backup', $first.Id, '--apply')
    $null = Invoke-Saves restore-saves @('--backup', $first.Id) -expectedError unsafe
    $null = Invoke-Saves restore-saves ($restore + '--profile') -expectedError unsafe
    $null = Invoke-Saves restore-saves ($restore + '--profile=ACE') -expectedError unsafe
    $null = Invoke-Saves restore-saves ($restore + @('--profile', 'ACE', '--profile', 'BOB')) -expectedError unsafe
    $null = Invoke-Saves restore-saves ($restore + @('--profiles', 'ACE')) -expectedError unsafe
    $null = Invoke-Saves restore-saves ($restore + @('--profile', 'MISSING')) -expectedError missing
    foreach ($id in 'unknown', "..\$([IO.Path]::GetFileName($history))\$($first.Id)", "$history\$($first.Id)") {
        $null = Invoke-Saves restore-saves @('--backup', $id, '--apply') -expectedError unsafe
    }
    [void][IO.Directory]::CreateDirectory("$root\wrong game")
    $null = Invoke-Saves saves -folder "$root\wrong game" -expectedError missing
    $null = Invoke-Saves backup-saves -folder "$root\wrong game" -expectedError missing
    $null = Invoke-Saves restore-saves $restore -folder "$root\wrong game" -expectedError missing
    Write-Host 'PASS missing confirmation, unknown profile, invalid IDs and wrong game'

    $restored = Invoke-Saves restore-saves $restore
    Assert-That ($restored.Changed) 'restore did not report changes'
    Assert-Profiles 1 1
    $list = Invoke-Saves saves
    Assert-That ($list.Backups.Count -eq 3 -and $list.Backups[1].Id -eq $second.Id -and
        $list.Backups[2].Id -eq $first.Id -and $list.Backups[0].Id -eq $restored.Backups[0].Id) 'expected automatic backup first'
    Assert-Backup $list.Backups[0] 3 'restore'
    Write-Host 'PASS full restore saved the unsaved version first'

    $selected = Invoke-Saves restore-saves @('--backup', $second.Id, '--profile', 'ACE', '--apply')
    Assert-That ($selected.Changed) 'selective restore did not report changes'
    Assert-Profiles 2 1
    [IO.File]::Delete("$saves\BOB\BOB")
    [IO.Directory]::Delete("$saves\BOB")
    $recoverBob = @('--backup', $second.Id, '--profile', 'BOB', '--apply')
    Write-Sample "$root\outside\BOB" 'do not touch'
    try { $link = New-Item -ItemType SymbolicLink -Path "$saves\BOB" -Target "$root\outside" }
    catch {
        # Windows may require elevation for symbolic links. A junction is also a reparse point.
        $link = New-Item -ItemType Junction -Path "$saves\BOB" -Target "$root\outside"
    }
    try {
        $null = Invoke-Saves backup-saves -expectedError unsafe
        $null = Invoke-Saves restore-saves $recoverBob -expectedError unsafe
        Assert-That ((Get-Item -LiteralPath "$saves\BOB").LinkType -eq $link.LinkType) 'profile link replaced'
        Write-Host "PASS rejected linked profile ($($link.LinkType))"
    }
    finally { [IO.Directory]::Delete("$saves\BOB") }
    $recovered = Invoke-Saves restore-saves $recoverBob
    Assert-That ($recovered.Changed) 'missing profile was not recovered'
    Assert-Profiles 2 2
    Write-Host 'PASS selective restore, missing local profile and unrelated files'

    # Permit the initial read but deny replacement of the last file in the archive.
    $null = Invoke-Saves backup-saves
    $archive = [IO.Compression.ZipFile]::OpenRead("$history\$($first.Id).zip")
    try { $last = @($archive.Entries | Where-Object FullName -ne 'mwmm.json')[-1].FullName }
    finally { $archive.Dispose() }
    $locked = [IO.File]::Open((Join-Path $saves $last), 'Open', 'Read', 'Read')
    try { $null = Invoke-Saves restore-saves $restore -expectedError failed }
    finally { $locked.Dispose() }
    Assert-Profiles 2 2
    Write-Host 'PASS failure on last file reverts earlier writes and leaves no temporary files'

    $fix = "$game\scripts\NFSMostWanted.WidescreenFix"
    $custom = "$game\Player Data\NFS Most Wanted"
    Write-Sample "$game\dinput8.dll" 'QA marker'
    Write-Sample "$fix.asi" 'QA marker'
    Write-Sample "$fix.ini" "[MISC]`nCustomUserFilesDirectoryInGameDir = 0"
    Assert-That ((Invoke-Saves saves).BackupPath -eq $history) 'disabled custom path changed the store'
    Write-Sample "$fix.ini" "[MISC]`nCustomUserFilesDirectoryInGameDir = `"Player Data`" ; QA"
    Write-Sample "$custom\ACE\ACE" 'custom'
    $active = Invoke-Saves saves -expectedPath $custom
    Assert-That ($active.BackupPath -ne $history -and !$active.Backups.Count) 'custom path shares the default history'
    $null = Invoke-Saves restore-saves $restore -expectedError missing
    $local = Invoke-Saves backup-saves -expectedPath $custom
    Assert-That ($local.Changed -and $local.Backups.Count -eq 1 -and
        $local.Backups[0].Profiles -join ',' -eq 'ACE') 'wrong profiles for custom path'
    Write-Sample "$custom\ACE\ACE" 'edited'
    $null = Invoke-Saves restore-saves @('--backup', $local.Backups[0].Id, '--apply') -expectedPath $custom
    Assert-That ([IO.File]::ReadAllText("$custom\ACE\ACE") -ceq 'custom') 'wrong custom profile restored'
    Write-Sample "$custom\Presets\Presets" 'player named Presets'
    $special = Invoke-Saves backup-saves -expectedPath $custom
    Assert-That ($special.Backups[0].Profiles -contains 'Presets') 'a profile may be named Presets'
    Assert-Profiles 2 2

    # Interrupted saves can leave an empty main file or just a Presets directory.
    Write-Sample "$custom\ZERO\ZERO" ''
    Write-Sample "$custom\LOST\Presets\paint.bin" 'orphan'
    $mixed = (Invoke-Saves backup-saves -expectedPath $custom).Backups[0]
    Write-Sample "$custom\ZERO\ZERO" 'healthy'
    Write-Sample "$custom\LOST\LOST" 'healthy'
    Write-Sample "$custom\LOST\Presets\paint.bin" 'healthy preset'
    Write-Sample "$custom\ACE\ACE" 'later'
    $all = @('--backup', $mixed.Id, '--apply')
    $null = Invoke-Saves restore-saves $all -expectedPath $custom
    Assert-That ([IO.File]::ReadAllText("$custom\ZERO\ZERO") -ceq 'healthy' -and
        [IO.File]::ReadAllText("$custom\LOST\Presets\paint.bin") -ceq 'healthy preset' -and
        [IO.File]::ReadAllText("$custom\ACE\ACE") -ceq 'custom') 'restore only complete profiles from a mixed backup'
    Assert-That (($mixed.Profiles -join ',') -ceq 'ACE,Presets') 'incomplete profiles offered for restore'
    foreach ($name in 'ZERO','LOST') {
        $null = Invoke-Saves restore-saves ($all + @('--profile', $name)) -expectedError missing
    }
    Write-Host 'PASS incomplete profiles cannot overwrite working progress or presets'

    Write-Sample "$fix.ini" "[MISC]`nCustomUserFilesDirectoryInGameDir = Interrupted"
    $interrupted = "$game\Interrupted\NFS Most Wanted"
    Write-Sample "$interrupted\ZERO\ZERO" ''
    $emptyCopy = (Invoke-Saves backup-saves -expectedPath $interrupted).Backups[0]
    Write-Sample "$interrupted\ZERO\ZERO" 'healthy'
    $null = Invoke-Saves restore-saves @('--backup', $emptyCopy.Id, '--apply') -expectedError missing

    Write-Sample "$interrupted\ACE\ACE" 'archive'
    $preset = "$interrupted\ACE\Presets"
    foreach ($i in 1..512) { Write-Sample "$preset\$i.bin" 'preset' }
    $batch = Invoke-Saves backup-saves -expectedPath $interrupted
    $bulk = $batch.Backups[0]
    foreach ($i in 1..512) { [IO.File]::Delete("$preset\$i.bin") }
    Write-Sample "$interrupted\ACE\ACE" 'before'
    $prior = (Invoke-Saves backup-saves -expectedPath $interrupted).Backups[0]
    $again = @('--backup', $bulk.Id, '--apply', '--profile', 'ACE')
    $archive = [IO.Compression.ZipFile]::OpenRead("$($batch.BackupPath)\$($bulk.Id).zip")
    try { $firstPreset = ($archive.Entries | Where-Object FullName -like 'ACE/Presets/*' | Select-Object -First 1).Name }
    finally { $archive.Dispose() }
    Invoke-Saves restore-saves $again -stopAfterWrite "$preset\$firstPreset"
    $count = [IO.Directory]::GetFiles($preset, '*.bin').Length
    Assert-That ($count -gt 0 -and $count -lt 512) 'expected a partially written batch'
    $snapshot = Get-FixtureState
    $pending = Invoke-Saves saves -expectedPath $interrupted
    Assert-That ((Get-FixtureState) -ceq $snapshot -and $pending.Backups.Count -ge 2) 'listing replayed the interrupted restore'
    Assert-That ($null -ne $pending.PSObject.Properties['InterruptedRestore'] -and
        $pending.InterruptedRestore.BackupId -ceq $prior.Id -and
        ($pending.InterruptedRestore.Profiles -join ',') -ceq 'ACE') 'missing interrupted restore warning or wrong pre-restore backup'
    $newer = Invoke-Saves backup-saves -expectedPath $interrupted
    Assert-That ($newer.Changed -and $newer.InterruptedRestore.BackupId -ceq $prior.Id) 'a later backup hid the recovery copy'
    $unrelated = Invoke-Saves restore-saves @('--backup', $prior.Id, '--apply', '--profile', 'ZERO') -expectedPath $interrupted
    Assert-That ($unrelated.InterruptedRestore.BackupId -ceq $prior.Id) 'unrelated profile cleared the warning'
    $retry = Invoke-Saves restore-saves $again -expectedPath $interrupted
    Assert-That ($retry.Changed -and $null -eq $retry.InterruptedRestore -and
        [IO.Directory]::GetFiles($preset, '*.bin').Length -eq 512 -and
        $null -eq (Invoke-Saves saves -expectedPath $interrupted).InterruptedRestore) 'confirmed retry did not finish recovery'
    Write-Host 'PASS forced stop, read-only warning, original backup and explicit retry'

    Write-Sample "$fix.ini" "[MISC]`nCustomUserFilesDirectoryInGameDir = .\Player Data"
    Assert-That ((Invoke-Saves backup-saves -expectedPath $custom).BackupPath -eq $local.BackupPath) 'relative prefix split custom history'
    Write-Sample "$fix.ini" "[MISC]`nCustomUserFilesDirectoryInGameDir = .\..\outside"
    $null = Invoke-Saves backup-saves -expectedError unsafe
    Write-Sample "$fix.ini" "[MISC]`nCustomUserFilesDirectoryInGameDir = ..\outside"
    $null = Invoke-Saves backup-saves -expectedError unsafe
    $null = Invoke-Saves restore-saves $restore -expectedError unsafe
    [IO.File]::Delete("$fix.asi")
    Assert-That ((Invoke-Saves saves).BackupPath -eq $history) 'inactive plugin redirected saves'
    Write-Host 'PASS active, disabled, unsafe and inactive custom paths'

    $locked = [IO.File]::Open("$history\$($first.Id).zip", 'Open', 'ReadWrite', 'None')
    try {
        $listed = Invoke-Saves saves
        Assert-That (@($listed.Backups | Where-Object { $_.Id -eq $second.Id -and $_.Valid }).Count -eq 1) 'a locked backup hid a valid backup'
    } finally { $locked.Dispose() }
    Write-Host 'PASS one locked copy does not hide other backups'
    [IO.File]::WriteAllText("$history\$($first.Id).zip", 'truncated')
    $damaged = Invoke-Saves saves
    Assert-That (@($damaged.Backups | Where-Object { $_.Id -eq $first.Id -and !$_.Valid }).Count -eq 1 -and
        @($damaged.Backups | Where-Object { $_.Id -eq $second.Id -and $_.Valid }).Count -eq 1) 'invalid ZIP status'
    $null = Invoke-Saves restore-saves $restore -expectedError damaged
    Assert-Profiles 2 2
    Write-Host 'PASS corrupt ZIP refused without changing existing saves'
}
finally {
    $fixture = Get-Item -LiteralPath $root
    if ($fixture.FullName -eq $root -and !$fixture.LinkType -and $fixture.Parent.FullName -eq $temp.TrimEnd('\')) {
        Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
    }
}
