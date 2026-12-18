#requires -Version 7.3
# PowerShell 7.3+ and the .NET 10 SDK. Build and run only a private copy of the CLI.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$source = Join-Path $PSScriptRoot '..\NfsMwModTool'
$root = [IO.Directory]::CreateTempSubdirectory('mwmm-save-compat-').FullName
$game = "$root\game"
$qa = "$root\qa-saves"
$cli = "$root\bin\Release\net10.0\NfsMwModTool.dll"

function Invoke-Fixture([string[]]$arguments, [int]$expectedExit = 0) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    foreach ($key in 'TEMP','TMP','DOTNET_CLI_HOME','NUGET_PACKAGES','MWMM_COMPONENTS_DIR') {
        $start.Environment[$key] = $root
    }
    $start.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $start.Environment['DOTNET_NOLOGO'] = '1'
    $start.Environment['MWMM_QA_SAVES_ROOT'] = $qa
    foreach ($arg in $arguments) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -ne $expectedExit) { throw "$arguments returned $($process.ExitCode) $output" }
        $output
    }
    finally { $process.Dispose() }
}

function Invoke-GameCommand([string]$command, [string[]]$options = @(), [int]$expectedExit = 0) {
    Invoke-Fixture (@($cli, $command, '--game', $game, '--json') + $options) $expectedExit | ConvertFrom-Json
}

function Write-Sample([string]$path, [string]$text) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path, $text)
}

function Assert-Warning($item, [string[]]$names) {
    if (!$item.Valid -or $item.CompatibilityWarning -isnot [array] -or
        ($item.CompatibilityWarning -join '|') -cne ($names -join '|')) {
        throw "Expected [$names] for $($item | ConvertTo-Json -Compress)"
    }
}

$failures = [Collections.Generic.List[string]]::new()
function Check-Protection([bool]$condition, [string]$label) {
    if ($condition) { Write-Host "PASS - $label" }
    else { $failures.Add($label); Write-Host "FAIL - $label" }
}

function Check-PathChange($result, $from, $to, $action) {
    $change = $result.PSObject.Properties['SavePathChange']
    Check-Protection ($result.Success -and $null -ne $change -and $change.Value.Previous -ceq $from -and
        $change.Value.Current -ceq $to) "$action reports previous and current save paths"
}

function Check-LatestSnapshot([string]$history, [string]$reason, [string]$progress) {
    $file = Get-ChildItem -LiteralPath $history -Filter '*.zip' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    $label = "$reason captured $progress before the change"
    if (!$file) { Check-Protection $false $label; return }
    $zip = [IO.Compression.ZipFile]::OpenRead($file.FullName)
    try {
        $header = [IO.StreamReader]::new($zip.GetEntry('mwmm.json').Open())
        $reader = [IO.StreamReader]::new($zip.GetEntry('PLAYER/PLAYER').Open())
        try {
            $metadata = $header.ReadToEnd() | ConvertFrom-Json
            Check-Protection ($metadata.Reason -ceq $reason -and $reader.ReadToEnd() -ceq $progress) $label
        }
        finally { $reader.Dispose(); $header.Dispose() }
    }
    finally { $zip.Dispose() }
}

try {
    Copy-Item -LiteralPath "$source\NfsMwModTool.csproj" -Destination $root
    foreach ($file in Get-ChildItem -LiteralPath $source -Filter '*.cs' -File) {
        $code = [IO.File]::ReadAllText($file.FullName) -replace '(?:System\.)?Environment\.GetFolderPath\(', 'QaEnvironment.GetFolderPath('
        $code = $code.Replace('Process.GetProcessesByName("speed")', 'Array.Empty<Process>()')
        Write-Sample "$root\$($file.Name)" $code
    }
    # LOCALAPPDATA alone does not redirect GetFolderPath on Windows.
    Write-Sample "$root\QaEnvironment.cs" @'
static class QaEnvironment
{
    public static string GetFolderPath(Environment.SpecialFolder folder) =>
        folder == Environment.SpecialFolder.LocalApplicationData
            ? Path.Combine(AppContext.BaseDirectory, "qa-state")
            : throw new InvalidOperationException("Unexpected profile access.");
}
'@
    Write-Sample "$root\NuGet.Config" '<configuration><packageSources><clear /></packageSources></configuration>'
    Invoke-Fixture @('build','-c','Release','--disable-build-servers','-p:NuGetAudit=false')

    # Exercise the real manifest and Binary choices without launching Binary, VLT or the game.
    if ([Environment]::Version.Major -ge 10) {
        $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($cli))
        $runner = $assembly.GetType('ToolRunner')
        $flags = [Reflection.BindingFlags]'NonPublic,Static'
        $pause = $runner.GetMethod('ShouldPauseForProfileSave', $flags)
        $choose = $runner.GetMethod('ChooseBinaryValue', $flags)
        $manifest = $assembly.GetType('InstallEngine').GetMethod('BuildManifest')
        $pack = "$root\Pack"
        Write-Sample "$pack\scripts\NFSMWUnlimiter.asi" 'plugin'
        Write-Sample "$pack\Setup.end" 'binary'
        Write-Sample "$pack\Setup.nfsms" "version 4.6`ngame MW"
        [IO.Compression.ZipFile]::CreateFromDirectory($pack, "$root\Unlimiter.zip")
        Copy-Item -LiteralPath "$root\Unlimiter.zip" -Destination "$root\Pack.zip"
        foreach ($name in 'Unlimiter','Pack') {
            $renamed = $manifest.Invoke($null, @("$root\$name.zip", [Threading.CancellationToken]::None, $null))
            Check-Protection ($pause.Invoke($null, @($renamed, $null))) "$name.zip pauses without answers"
        }
        $question = [Activator]::CreateInstance($assembly.GetType('InstallQuestion'))
        $question.Prompt = 'NFSMW Unlimiter: Please choose what to do.'
        $question.Kind = 'combobox'
        $question.Options.Add('New Installation (No Profiles)')
        $question.Options.Add('New Installation')
        $answers = [Collections.Generic.Dictionary[string,string]]::new()
        $answers[$question.Prompt] = $question.Options[0]
        Check-Protection ($choose.Invoke($null, @($question, $null, $null)) -ceq 'New Installation') 'safe default even when No Profiles is first'
        Check-Protection (!$pause.Invoke($null, @($renamed, $answers)) -and
            $choose.Invoke($null, @($question, $answers, $null)) -ceq $question.Options[0]) 'explicit No Profiles remains available'
        $answers.Clear()
        $answers['__mwmm_skip_profile_save'] = 'true'
        Check-Protection ($pause.Invoke($null, @($renamed, $answers))) 'a skip hint without a selected mode cannot bypass the pause'
        $answers['q-mode'] = $question.Options[0]
        Check-Protection (!$pause.Invoke($null, @($renamed, $answers))) 'GUI skip hint with explicit mode is respected'
        $question.Options.RemoveAt(1)
        $blockedChoice = $false
        try { $null = $choose.Invoke($null, @($question, $null, $null)) }
        catch { $blockedChoice = $_.Exception.GetBaseException() -is [InvalidOperationException] }
        Check-Protection $blockedChoice 'no automatic choice when only No Profiles is offered'
    }
    else { Write-Host 'SKIP - Binary choice checks require a PowerShell host on .NET 10+' }

    $profile = "$qa\Documents\NFS Most Wanted\PLAYER\PLAYER"
    $mod = "$root\Nissan R35"
    Write-Sample "$game\speed.exe" 'QA marker'
    Write-Sample "$mod\CARS\R35\GEOMETRY.BIN" 'v1'
    Write-Sample $profile 'first'
    $tx = (Invoke-GameCommand install @('--mod', $mod, '--apply')).TransactionPath
    $initial = (Invoke-GameCommand saves).Backups[0]
    Assert-Warning $initial @('Nissan R35')
    $metadata = "$tx\mod.json"
    $original = [IO.File]::ReadAllText($metadata)
    foreach ($damage in 'missing','corrupt') {
        if ($damage -eq 'missing') { [IO.File]::Delete($metadata) }
        else { Write-Sample $metadata '{' }
        $unchecked = (Invoke-GameCommand saves).Backups[0]
        Check-Protection ($unchecked.Valid -and $null -eq $unchecked.CompatibilityWarning) "$damage mod.json gives unknown compatibility"
    }
    Write-Sample $metadata $original
    $saved = Invoke-GameCommand backup-saves
    if (!$saved.Changed -or $saved.Backups.Count -ne 2) { throw 'Same progress, changed mod set was deduplicated' }
    $withCar = $saved.Backups[0]
    Assert-Warning $withCar @()
    if ((Invoke-GameCommand backup-saves).Changed) { throw 'Identical progress and mod set created a duplicate' }
    Write-Host 'PASS - pre-install snapshot, extra mod and mod-aware duplicate suppression'

    Write-Sample $profile 'second'
    $locked = [IO.File]::Open($profile, 'Open', 'ReadWrite', 'None')
    try { $blocked = Invoke-GameCommand disable @('--transaction', $tx) -expectedExit 2 }
    finally { $locked.Dispose() }
    if ($blocked.Success -or $blocked.State -ne 'installed' -or
        !$blocked.Errors[0].StartsWith('Could not back up game saves.') -or
        [IO.File]::ReadAllText("$game\CARS\R35\GEOMETRY.BIN") -cne 'v1') { throw 'Unsafe disable on backup failure' }
    Write-Host 'PASS - unreadable progress prevents disabling before changes'

    $null = Invoke-GameCommand disable @('--transaction', $tx)
    $off = Invoke-GameCommand saves
    Assert-Warning $off.Backups[-1] @()
    Assert-Warning $off.Backups[0] @('Nissan R35')
    if ($off.Backups[0].Reason -ne 'disable') { throw 'Missing pre-disable snapshot' }
    Write-Sample $profile 'third'
    $restore = @('--backup', $withCar.Id, '--apply')
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($game.ToUpperInvariant()))
    $mutex = [Threading.Mutex]::new($true, ('Local\NfsMwModTool.Game.' + [Convert]::ToHexString($hash).ToLowerInvariant()))
    try {
        $busyList = Invoke-GameCommand saves -expectedExit 11
        $busyRestore = Invoke-GameCommand restore-saves $restore -expectedExit 11
        if ($busyList.Error -ne 'busy' -or $busyRestore.Error -ne 'busy' -or
            [IO.File]::ReadAllText($profile) -cne 'third') { throw 'Bypassed game lock' }
    }
    finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
    Write-Host 'PASS - list and restore respect the game lock'

    $restored = Invoke-GameCommand restore-saves $restore
    if (!$restored.Changed -or [IO.File]::ReadAllText($profile) -cne 'first') { throw 'Recovery was blocked' }
    Assert-Warning $restored.Backups[0] @()
    Assert-Warning ($restored.Backups | Where-Object Id -eq $withCar.Id) @('Nissan R35')
    Write-Host 'PASS - missing car warning, confirmed recovery and backup of displaced progress'

    $null = Invoke-GameCommand enable @('--transaction', $tx)
    $enabled = Invoke-GameCommand saves
    Assert-Warning ($enabled.Backups | Where-Object Id -eq $withCar.Id) @()
    Check-LatestSnapshot $enabled.BackupPath 'enable' 'first'
    $null = Invoke-GameCommand remove @('--transaction', $tx)
    $removed = (Invoke-GameCommand saves).Backups[0]
    if ($removed.Reason -ne 'remove' -or $removed.ModName -ne 'Nissan R35') { throw 'Missing pre-remove snapshot' }
    Assert-Warning $removed @('Nissan R35')
    $null = Invoke-GameCommand install @('--mod', $mod, '--apply')
    Assert-Warning ((Invoke-GameCommand saves).Backups | Where-Object Id -eq $removed.Id) @()
    Write-Sample "$mod\CARS\R35\GEOMETRY.BIN" 'v2'
    $null = Invoke-GameCommand upgrade @('--mod', $mod, '--apply', '--replace')
    Assert-Warning ((Invoke-GameCommand saves).Backups | Where-Object Id -eq $removed.Id) @('Nissan R35')
    Write-Host 'PASS - remove, same package in a new transaction, replacement with same name'

    $fix = "$root\WSF"
    Write-Sample "$fix\dinput8.dll" 'loader'
    Write-Sample "$fix\scripts\NFSMostWanted.WidescreenFix.asi" 'plugin'
    $ini = "$fix\scripts\NFSMostWanted.WidescreenFix.ini"
    $gameIni = "$game\scripts\NFSMostWanted.WidescreenFix.ini"
    $original = "[MAIN]`nSkipIntro=1`n[MISC]`r`nSkipIntro = 1    ; intro`r`nCustomUserFilesDirectoryInGameDir=SaveData"
    Write-Sample $ini $original
    $installed = Invoke-GameCommand install @('--mod', $fix, '--apply')
    $saveData = "$game\SaveData\NFS Most Wanted"
    Check-PathChange $installed $saved.SavePath $saveData 'install'
    Check-Protection ([IO.File]::ReadAllText($gameIni) -ceq $original.Replace('SkipIntro = 1', 'SkipIntro = 0') -and
        [IO.File]::ReadAllText($ini) -ceq $original) 'WSF disables intro skipping only in the installed MISC section'
    Write-Sample $ini "[misc]`nskipintro=1`nCustomUserFilesDirectoryInGameDir=NewData"
    $guided = Invoke-GameCommand upgrade @('--mod', $fix, '--apply', '--guided')
    Check-PathChange $guided $saveData "$game\NewData\NFS Most Wanted" 'guided upgrade'
    Check-Protection ([IO.File]::ReadAllText($gameIni) -cmatch 'skipintro=0') 'guided WSF upgrade handles lowercase keys'
    Write-Sample $ini $original
    $updated = Invoke-GameCommand upgrade @('--mod', $fix, '--apply')
    Check-PathChange $updated "$game\NewData\NFS Most Wanted" $saveData 'upgrade'
    $fixTx = $updated.TransactionPath
    $custom = "$game\SaveData\NFS Most Wanted\PLAYER\PLAYER"
    Write-Sample $custom 'custom-one'
    $local = Invoke-GameCommand saves
    $disabled = Invoke-GameCommand disable @('--transaction', $fixTx)
    Check-PathChange $disabled $local.SavePath $saved.SavePath 'disable'
    Check-LatestSnapshot $local.BackupPath 'disable' 'custom-one'
    Write-Sample $profile 'documents'
    $reenabled = Invoke-GameCommand enable @('--transaction', $fixTx)
    Check-PathChange $reenabled $saved.SavePath $local.SavePath 'enable'
    Check-Protection ([IO.File]::ReadAllText($gameIni) -ceq $original.Replace('SkipIntro = 1', 'SkipIntro = 0')) 'WSF enable restores the patched INI'
    Check-LatestSnapshot $saved.BackupPath 'enable' 'documents'
    Write-Sample $custom 'custom-two'
    $uninstalled = Invoke-GameCommand remove @('--transaction', $fixTx)
    Check-PathChange $uninstalled $local.SavePath $saved.SavePath 'remove'
    Check-LatestSnapshot $local.BackupPath 'remove' 'custom-two'
    Check-Protection ((Invoke-GameCommand saves).SavePath -ceq $saved.SavePath -and
        [IO.File]::ReadAllText($custom) -ceq 'custom-two') 'WSF keeps both profile directories intact'
    $null = Invoke-GameCommand enable @('--transaction', $fixTx)
    $null = Invoke-GameCommand disable @('--transaction', $fixTx)
    Write-Sample $profile 'while-disabled'
    $unchanged = Invoke-GameCommand remove @('--transaction', $fixTx)
    Check-Protection ($null -eq $unchanged.PSObject.Properties['SavePathChange']) 'no notice for unchanged save path'
    Check-LatestSnapshot $saved.BackupPath 'remove' 'while-disabled'

    # An existing loader means this package only owns the plugin, no car files.
    Write-Sample "$game\dinput8.dll" 'player-loader'
    Write-Sample "$root\Standalone\scripts\NFSMWUnlimiter.asi" 'plugin'
    $standalone = (Invoke-GameCommand install @('--mod', "$root\Standalone", '--apply')).TransactionPath
    Write-Sample $profile 'progress-with-unlimiter'
    $locked = [IO.File]::Open($profile, 'Open', 'ReadWrite', 'None')
    try { $stopped = Invoke-GameCommand disable @('--transaction', $standalone) -expectedExit 2 }
    finally { $locked.Dispose() }
    Check-Protection (!$stopped.Success -and (Test-Path "$game\scripts\NFSMWUnlimiter.asi")) 'locked profile prevents disabling standalone Unlimiter'
    $null = Invoke-GameCommand disable @('--transaction', $standalone)
    Check-LatestSnapshot $saved.BackupPath 'disable' 'progress-with-unlimiter'
    $null = Invoke-GameCommand remove @('--transaction', $standalone)
    [IO.File]::Delete("$game\dinput8.dll")

    Write-Sample "$root\Paused\scripts\phase.ini" 'phase one'
    $paused = (Invoke-GameCommand install @('--mod', "$root\Paused", '--apply')).TransactionPath
    foreach ($name in 'transaction.json','mod.json') {
        $data = Get-Content -LiteralPath "$paused\$name" -Raw | ConvertFrom-Json
        $data.State = 'awaiting-profile-save'
        if ($name -eq 'mod.json') { $data.InstallMode = 'guided' }
        Write-Sample "$paused\$name" ($data | ConvertTo-Json -Depth 12)
    }
    Write-Sample $profile 'resaved'
    $locked = [IO.File]::Open($profile, 'Open', 'ReadWrite', 'None')
    try { $stopped = Invoke-GameCommand recover @('--transaction', $paused) -expectedExit 2 }
    finally { $locked.Dispose() }
    Check-Protection (!$stopped.results[0].Success -and
        [IO.File]::ReadAllText("$game\scripts\phase.ini") -ceq 'phase one' -and
        (Get-Content -LiteralPath "$paused\transaction.json" -Raw | ConvertFrom-Json).State -eq 'awaiting-profile-save') 'locked profile prevents rollback'
    $null = Invoke-GameCommand recover @('--transaction', $paused)
    Check-LatestSnapshot $saved.BackupPath 'recover' 'resaved'
    if ($failures.Count) { throw ($failures -join [Environment]::NewLine) }

    $names = foreach ($i in 1..13) {
        $name = "Модификация для проверки длинного списка $i"
        Write-Sample "$root\$name\scripts\test$i.ini" 'QA'
        $null = Invoke-GameCommand install @('--mod', "$root\$name", '--apply')
        $name
    }
    $many = Invoke-GameCommand backup-saves
    Assert-Warning $many.Backups[0] @()
    Assert-Warning ($many.Backups | Where-Object Id -eq $removed.Id) (@('Nissan R35') + ($names | Sort-Object))
    Write-Host 'PASS - 14 mods, non-ASCII names and simultaneous differences'

    foreach ($kind in 'legacy','unknown') {
        $archive = "$root\$kind.zip"
        $zip = [IO.Compression.ZipFile]::Open($archive, 'Create')
        try {
            $old = @{ CreatedUtc = '2020-01-01T00:00:00Z'; Reason = 'manual'; ModName = ''
                Location = [IO.Path]::GetFileName($saved.BackupPath) }
            if ($kind -eq 'unknown') { $old.Mods = @('unsupported format') }
            foreach ($entry in @{'mwmm.json' = ($old | ConvertTo-Json); 'PLAYER/PLAYER' = $kind}.GetEnumerator()) {
                $writer = [IO.StreamWriter]::new($zip.CreateEntry($entry.Key).Open())
                try { $writer.Write($entry.Value) } finally { $writer.Dispose() }
            }
        }
        finally { $zip.Dispose() }
        $id = "202001010000000000000-$((Get-FileHash -LiteralPath $archive).Hash)"
        Move-Item -LiteralPath $archive -Destination "$($saved.BackupPath)\$id.zip"
        $legacy = (Invoke-GameCommand saves).Backups | Where-Object Id -eq $id
        if (!$legacy.Valid -or $null -ne $legacy.CompatibilityWarning) { throw "$kind archive is not unchecked" }
        $null = Invoke-GameCommand restore-saves @('--backup', $id, '--apply')
        if ([IO.File]::ReadAllText($profile) -cne $kind) { throw "$kind recovery failed" }
        Write-Host "PASS - recovery with $kind metadata"
    }

    # A folder can become unavailable while Widescreen Fix is disabled.
    Write-Sample "$fix\scripts\NFSMostWanted.WidescreenFix.ini" "[MISC]`nCustomUserFilesDirectoryInGameDir=Unavailable"
    $tx = (Invoke-GameCommand install @('--mod', $fix, '--apply')).TransactionPath
    $text = Invoke-Fixture @($cli, 'disable', '--game', $game, '--transaction', $tx)
    if (!$text.Contains("$game\Unavailable\NFS Most Wanted") -or !$text.Contains($saved.SavePath)) {
        throw 'Plain CLI did not show both save paths'
    }
    Write-Sample "$game\Unavailable" 'file instead of directory'
    $result = Invoke-GameCommand enable @('--transaction', $tx)
    if (!$result.Success -or $result.State -ne 'installed' -or $result.PSObject.Properties['SavePathChange'] -or
        !(Test-Path -LiteralPath "$game\scripts\NFSMostWanted.WidescreenFix.asi")) {
        throw 'A failed path lookup changed the successful enable result'
    }
    Write-Host 'PASS - plain CLI paths and successful enable with an unreadable destination'
}
finally {
    $fixture = Get-Item -LiteralPath $root
    if ($fixture.FullName -eq $root -and !$fixture.LinkType -and $fixture.Name -like 'mwmm-save-compat-*' -and
        $fixture.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
    }
}
