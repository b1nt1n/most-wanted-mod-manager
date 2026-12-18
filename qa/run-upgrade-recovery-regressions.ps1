#requires -Version 7.3
# Crash injection and folder redirection are confined to this private copy of the CLI.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$repo = Split-Path -Parent $PSScriptRoot
$root = [IO.Directory]::CreateTempSubdirectory('mwmm-upgrade-').FullName
$source = Join-Path $repo 'NfsMwModTool'
$cli = "$root\bin\Release\net10.0\NfsMwModTool.dll"

function Write-FixtureFile([string]$path, [string]$content) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path, $content)
}

function Invoke-Fixture([string[]]$arguments, [int]$expectedExit = 0, [string]$crash = '') {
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
    $start.Environment['MWMM_QA_SAVES_ROOT'] = "$root\qa-saves"
    $start.Environment['MWMM_QA_EXIT'] = $crash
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

function Invoke-Cli([string]$command, [string[]]$options = @(), [int]$expectedExit = 0, [string]$crash = '') {
    Invoke-Fixture (@($cli, $command, '--game', $game, '--json') + $options) $expectedExit $crash | ConvertFrom-Json
}

Write-Host "Fixture $root"
Write-FixtureFile "$root\NuGet.Config" '<configuration><packageSources><clear /></packageSources></configuration>'
Copy-Item -LiteralPath "$source\NfsMwModTool.csproj" -Destination $root
foreach ($file in Get-ChildItem -LiteralPath $source -Filter '*.cs' -File) {
    $code = [IO.File]::ReadAllText($file.FullName) -replace '(?:System\.)?Environment\.GetFolderPath\(', 'QaEnvironment.GetFolderPath('
    $code = $code.Replace('Process.GetProcessesByName("speed")', 'Array.Empty<Process>()')
    if ($file.Name -eq 'InstallEngine.cs') {
        $points = @{
            removing = 'UpdateModState(fullTransactionPath, targetState);'
            removed = 'var result = TransitionManagedMod(gamePath, transactionPath, "rolledback");'
            writing = 'result.CopiedFiles.Add(asset.Target);'
            committed = 'SetTransactionState(transactionPath, "installed");'
        }
        foreach ($point in $points.Keys) {
            $line = $points[$point]
            if (!$code.Contains($line)) { throw "Missing injection point $point" }
            $code = $code.Replace($line, $line + ' if (Environment.GetEnvironmentVariable("MWMM_QA_EXIT") == "' + $point + '") Environment.Exit(73);')
        }
        $code = $code.Replace($points.removed, $points.removed + ' if (Environment.GetEnvironmentVariable("MWMM_QA_EXIT") == "restore-failed") File.WriteAllText(Path.Combine(gamePath, "scripts", "upgrade.ini"), "player");')
    }
    Write-FixtureFile "$root\$($file.Name)" $code
}
Write-FixtureFile "$root\QaEnvironment.cs" @'
static class QaEnvironment
{
    public static string GetFolderPath(Environment.SpecialFolder folder) =>
        folder == Environment.SpecialFolder.LocalApplicationData
            ? Path.Combine(AppContext.BaseDirectory, "qa-state")
            : throw new InvalidOperationException("Unexpected profile access.");
}
'@
Invoke-Fixture @('build','-c','Release','--disable-build-servers','-p:NuGetAudit=false')

foreach ($case in 'damaged','installed','disabled','writing','committed','edited','guided','blocked','failure','corrupt','removing','retry','restore-failed') {
    $game = "$root\$case\game"
    $mod = "$root\$case\mod"
    $file = "$game\scripts\upgrade.ini"
    Write-FixtureFile "$game\speed.exe" 'plain text fixture'
    Write-FixtureFile $file 'original'
    Write-FixtureFile "$mod\scripts\upgrade.ini" 'v1'
    $apply = @('--mod', $mod, '--apply', '--replace')
    $old = (Invoke-Cli install $apply).TransactionPath
    $target = @('--transaction', $old)
    if ($case -eq 'disabled') { $null = Invoke-Cli disable $target }
    Write-FixtureFile "$mod\scripts\upgrade.ini" 'v2'
    if ($case -eq 'restore-failed') {
        Write-FixtureFile "$mod\scripts\z.ini" 'v2-extra'
        [void][IO.Directory]::CreateDirectory("$game\scripts\z.ini")
        $failed = Invoke-Cli upgrade $apply 2 $case
        if ($failed.Success -or !$failed.RecoveryRequired -or $failed.TransactionState -ne 'rolledback' -or
            [IO.File]::ReadAllText($file) -cne 'player' -or !(Test-Path "$old\upgrade.json")) {
            throw 'New version rolled back but old version still needs recovery'
        }
        Write-FixtureFile $file 'original'
        $null = Invoke-Cli recover
        if ([IO.File]::ReadAllText($file) -cne 'v1') { throw 'Retry did not restore v1' }
        Write-Host "PASS $case"
        continue
    }
    if ($case -in 'damaged','blocked','failure') {
        if ($case -eq 'damaged') { Write-FixtureFile "$old\after\scripts\upgrade.ini" 'damaged' }
        if ($case -eq 'blocked') { $apply += @('--expected-transaction', 'different') }
        if ($case -eq 'failure') {
            Write-FixtureFile "$mod\scripts\z.ini" 'v2-extra'
            [void][IO.Directory]::CreateDirectory("$game\scripts\z.ini")
        }
        $failed = Invoke-Cli upgrade $apply 2
        if ($case -eq 'failure' -and $failed.TransactionState -ne 'rolledback') { throw 'Replacement did not reach rollback' }
        if ($failed.Success -or [IO.File]::ReadAllText($file) -cne 'v1' -or (Invoke-Cli recover).results.Count -or
            (Get-Content -LiteralPath "$old\mod.json" -Raw | ConvertFrom-Json).State -ne 'installed') { throw "Unexpected change after $case" }
        Write-Host "PASS $case"
        continue
    }
    if ($case -eq 'guided') {
        $null = Invoke-Cli upgrade ($apply + '--guided')
        if ([IO.File]::ReadAllText($file) -cne 'v2' -or (Invoke-Cli recover).results.Count) { throw 'Guided upgrade incomplete' }
        Write-Host "PASS $case"
        continue
    }
    $point = if ($case -in 'writing','committed','removing') { $case } else { 'removed' }
    $null = Invoke-Cli upgrade $apply 73 $point
    $atExit = if ($point -in 'removed','removing') { 'original' } else { 'v2' }
    if ([IO.File]::ReadAllText($file) -cne $atExit) { throw "Wrong interruption point for $case" }
    $row = Invoke-Cli mods | Where-Object TransactionPath -eq $old
    if ($case -eq 'installed') {
        $forget = Invoke-Cli forget $target 2
        $other = Invoke-Cli install $apply 2
        if ($forget.Success -or $other.Success -or !(Test-Path "$old\upgrade.json") -or
            [IO.File]::ReadAllText($file) -cne 'original') { throw 'Interrupted upgrade lost its recovery gate' }
    }
    if ($case -eq 'retry') {
        $null = Invoke-Cli recover $target 73 'removing'
        if ([IO.File]::ReadAllText($file) -cne 'v1') { throw 'Recovery did not begin restoring v1' }
    }
    if ($case -eq 'writing') {
        $null = Invoke-Cli recover $target 2
        if ([IO.File]::ReadAllText($file) -cne 'v2') { throw 'Restored over a pending replacement' }
    }
    if ($case -eq 'corrupt') {
        $journal = [IO.File]::ReadAllText("$old\upgrade.json")
        Write-FixtureFile "$old\upgrade.json" '{}'
        $null = Invoke-Cli recover $target 2
        if ([IO.File]::ReadAllText($file) -cne 'original') { throw 'Invalid journal changed the game' }
        Write-FixtureFile "$old\upgrade.json" $journal
    }
    if ($case -eq 'edited') {
        Write-FixtureFile $file 'user'
        $null = Invoke-Cli recover $target 2
        if ([IO.File]::ReadAllText($file) -cne 'user' -or !(Invoke-Cli mods).CanRecover) { throw 'External edit lost or cannot retry' }
        Write-FixtureFile $file 'original'
    }
    $argsForRecovery = if ($case -eq 'disabled') { $target } else { @() }
    $result = Invoke-Cli recover $argsForRecovery
    $expected = switch ($case) { 'disabled' { 'original' } 'committed' { 'v2' } default { 'v1' } }
    $state = switch ($case) { 'disabled' { 'disabled' } 'committed' { 'rolledback' } default { 'installed' } }
    $actual = [IO.File]::ReadAllText($file)
    $modState = (Get-Content -Raw -LiteralPath "$old\mod.json" | ConvertFrom-Json).State
    if ($actual -cne $expected -or $modState -ne $state -or !$row.CanRecover -or ($row.SupportedActions -join ',') -ne 'recover') {
        throw "$case expected $expected/$state, got $actual/$modState, CanRecover=$($row.CanRecover), recovered=$($result.recovered.Count)"
    }
    if ((Invoke-Cli recover).results.Count) { throw "Recovery was not idempotent for $case" }
    if ($case -eq 'disabled') {
        $null = Invoke-Cli enable $target
        if ([IO.File]::ReadAllText($file) -cne 'v1') { throw 'Disabled version cannot be re-enabled' }
    }
    Write-Host "PASS $case"
}
