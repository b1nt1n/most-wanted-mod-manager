param(
    [switch]$KeepArtifacts,
    [switch]$SkipGuiTests,
    [string]$GuiTestsExe = ""
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$cliProject = Join-Path $repoRoot 'NfsMwModTool\NfsMwModTool.csproj'
$guiTestsProject = Join-Path $repoRoot 'NfsMwModTool.NewGui.RegressionTests\NfsMwModTool.NewGui.RegressionTests.csproj'
$hostProject = Join-Path $PSScriptRoot 'VltUnverifiedHost\VltUnverifiedHost.csproj'
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ("MWMM-G3-VLT-" + [Guid]::NewGuid().ToString('N'))
$app = Join-Path $fixtureRoot 'App'
$game = Join-Path $fixtureRoot 'Game'
$mod = Join-Path $fixtureRoot 'Mod'
$upgradeGame = Join-Path $fixtureRoot 'UpgradeGame'
$baselineMod = Join-Path (Join-Path $fixtureRoot 'Baseline') 'Mod'
$upgradeMod = Join-Path (Join-Path $fixtureRoot 'Upgrade') 'Mod'
$recoveryGame = Join-Path $fixtureRoot 'RecoveryGame'
$recoveryMod = Join-Path $fixtureRoot 'RecoveryMod'
$legacyGame = Join-Path $fixtureRoot 'LegacyGame'
$legacyMod = Join-Path $fixtureRoot 'LegacyMod'
$hostOutput = Join-Path $app 'tools\vlt'
$jsonPath = Join-Path $fixtureRoot 'cli-result.json'
$upgradeJsonPath = Join-Path $fixtureRoot 'upgrade-result.json'
$recoveryJsonPath = Join-Path $fixtureRoot 'recovery-result.json'
$managerQaSettings = Join-Path $fixtureRoot 'manager-qa-settings.json'
$guiTests = if ([string]::IsNullOrWhiteSpace($GuiTestsExe)) {
    Join-Path $repoRoot 'NfsMwModTool.NewGui.RegressionTests\bin\Release\net10.0-windows\NfsMwModTool.NewGui.RegressionTests.exe'
} else {
    [IO.Path]::GetFullPath($GuiTestsExe)
}
$lockReady = Join-Path $fixtureRoot 'asset-lock.ready'
$lockRelease = Join-Path $fixtureRoot 'asset-lock.release'
$lockDone = Join-Path $fixtureRoot 'asset-lock.done'
$stdoutEncoding = [Text.UTF8Encoding]::new($false)

function Start-CliProcess([string]$Executable, [string[]]$Arguments, [string]$WorkingDirectory) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $Executable
    $start.WorkingDirectory = $WorkingDirectory
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { [void]$start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    [pscustomobject]@{ Process = $process; StdoutTask = $stdoutTask; StderrTask = $stderrTask }
}

function Complete-CliProcess($Running, [string[]]$Arguments) {
    $process = $Running.Process
    if (-not $process.WaitForExit(60000)) {
        $process.Kill($true)
        throw "Fixture CLI timed out: $($Arguments -join ' ')"
    }
    [pscustomobject]@{
        ExitCode = $process.ExitCode
        Stdout = $Running.StdoutTask.GetAwaiter().GetResult()
        Stderr = $Running.StderrTask.GetAwaiter().GetResult()
    }
}

function Invoke-Cli([string]$Executable, [string[]]$Arguments, [string]$WorkingDirectory) {
    $running = Start-CliProcess $Executable $Arguments $WorkingDirectory
    Complete-CliProcess $running $Arguments
}

function Move-QaTransactionToRecycleBin([string]$TransactionPath, [string[]]$ExpectedGamePaths) {
    $transactionsRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'NfsMwModTool\transactions'))
    $fullTransactionPath = [IO.Path]::GetFullPath($TransactionPath)
    $prefix = $transactionsRoot.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $fullTransactionPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to recycle a transaction outside the app transaction root: $fullTransactionPath"
    }
    if (-not (Test-Path -LiteralPath $fullTransactionPath)) {
        Write-Output "Transaction already removed by the manager action: $fullTransactionPath"
        return
    }
    $item = Get-Item -LiteralPath $fullTransactionPath -Force
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing to recycle a reparse-point transaction directory: $fullTransactionPath"
    }
    $recordPath = Join-Path $fullTransactionPath 'transaction.json'
    $record = Get-Content -LiteralPath $recordPath -Raw | ConvertFrom-Json
    if ($record.State -ne 'rolledback') {
        throw "Refusing to recycle a transaction that is not rolled back: $fullTransactionPath ($($record.State))"
    }
    $recordGame = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([string]$record.GamePath))
    $knownGames = @($ExpectedGamePaths | ForEach-Object {
        [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($_))
    })
    if (-not ($knownGames | Where-Object { [string]::Equals($_, $recordGame, [StringComparison]::OrdinalIgnoreCase) })) {
        throw "Refusing to recycle a transaction for an unexpected game path: $recordGame"
    }
    Add-Type -AssemblyName Microsoft.VisualBasic
    [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory(
        $fullTransactionPath,
        [Microsoft.VisualBasic.FileIO.UIOption]::OnlyErrorDialogs,
        [Microsoft.VisualBasic.FileIO.RecycleOption]::SendToRecycleBin)
}

$previousSavesRoot = $env:MWMM_QA_SAVES_ROOT
$env:MWMM_QA_SAVES_ROOT = Join-Path $fixtureRoot 'qa-saves'
try {
    New-Item -ItemType Directory -Path $app, $game, (Join-Path $mod 'CARS\QA'), $hostOutput,
        $upgradeGame, (Join-Path $baselineMod 'CARS\QA'), (Join-Path $upgradeMod 'CARS\QA'),
        $recoveryGame, (Join-Path $recoveryMod 'CARS\QA') | Out-Null

    $build = dotnet build $cliProject -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "CLI build failed: $($build -join [Environment]::NewLine)" }
    $cliOutput = Join-Path $repoRoot 'NfsMwModTool\bin\Release\net10.0'
    Get-ChildItem -LiteralPath $cliOutput -File | Copy-Item -Destination $app -Force

    $hostBuild = dotnet build $hostProject -c Release -o $hostOutput --nologo
    if ($LASTEXITCODE -ne 0) { throw "QA host build failed: $($hostBuild -join [Environment]::NewLine)" }
    [IO.File]::WriteAllText((Join-Path $hostOutput '1NFS-VltEd.exe'), 'QA marker; fake host never starts VltEd.', $stdoutEncoding)
    if (-not $SkipGuiTests) {
        if ([string]::IsNullOrWhiteSpace($GuiTestsExe)) {
            $testBuild = dotnet build $guiTestsProject -c Release --nologo
            if ($LASTEXITCODE -ne 0) { throw "GUI regression test build failed: $($testBuild -join [Environment]::NewLine)" }
        }
        if (-not (Test-Path -LiteralPath $guiTests)) { throw "GUI regression test executable not found: $guiTests" }
    }

    [IO.File]::WriteAllText((Join-Path $game 'speed.exe'), 'QA marker; not an executable.', $stdoutEncoding)
    Write-Output 'Checking rollback of ordinary assets and VLT copy directives on an unverified stage.'
    @'
folder_create CARS\QA-VLT
file_copy model-vlt.bin CARS\QA-VLT\GEOMETRY.BIN
; isolated QA script; fake host never runs game files.
'@ | Set-Content -LiteralPath (Join-Path $mod 'install.nfsms') -Encoding utf8
    [IO.File]::WriteAllText((Join-Path $mod 'model-vlt.bin'), 'VLT-selected asset to verify rollback.', $stdoutEncoding)
    [IO.File]::WriteAllText((Join-Path $mod 'CARS\QA\GEOMETRY.BIN'), 'QA asset to verify rollback.', $stdoutEncoding)

    $cli = Join-Path $app 'NfsMwModTool.exe'
    $install = Invoke-Cli $cli @('install', '--game', $game, '--mod', $mod, '--apply', '--guided', '--json') $app
    [IO.File]::WriteAllText($jsonPath, $install.Stdout, $stdoutEncoding)
    Write-Output "Fixture: $fixtureRoot"
    Write-Output "Install exit code: $($install.ExitCode)"
    Write-Output "Install stdout: $($install.Stdout.Trim())"
    if ($install.Stderr.Trim()) { Write-Output "Install stderr: $($install.Stderr.Trim())" }

    $result = $install.Stdout | ConvertFrom-Json
    $transactionPath = [string]$result.TransactionPath
    if ($transactionPath -and (Test-Path -LiteralPath (Join-Path $transactionPath 'transaction.json'))) {
        $record = Get-Content -LiteralPath (Join-Path $transactionPath 'transaction.json') -Raw | ConvertFrom-Json
        Write-Output "Journal GamePath: $($record.GamePath)"
        Write-Output "Journal State: $($record.State)"
        Write-Output "CLI TransactionState: $($result.TransactionState)"
        Write-Output "GamePath exact match: $([string]::Equals([IO.Path]::GetFullPath($game), [IO.Path]::GetFullPath([string]$record.GamePath), [StringComparison]::OrdinalIgnoreCase))"
        Write-Output "GamePath after trimming separators: $([string]::Equals([IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($game)), [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([string]$record.GamePath)), [StringComparison]::OrdinalIgnoreCase))"
    }

    $mods = Invoke-Cli $cli @('mods', '--game', $game, '--json') $app
    $doctor = Invoke-Cli $cli @('doctor', '--game', $game, '--json') $app
    $modsJson = $mods.Stdout | ConvertFrom-Json
    $doctorJson = $doctor.Stdout | ConvertFrom-Json
    $target = Join-Path $game 'CARS\QA\GEOMETRY.BIN'

    if ($install.ExitCode -ne 2) { throw "Expected fixture install to fail closed with exit 2; received $($install.ExitCode)." }
    if ($result.Success -ne $false) { throw 'Unverified VLT result was unexpectedly reported as success.' }
    if (-not ($result.Stages | Where-Object { $_.Stage -eq 'VLT' -and $_.Status -eq 'RecoveryRequired' -and $_.TerminationConfirmed })) {
        throw 'The fixture did not exercise an unverified VLT result with confirmed process termination.'
    }
    if ($mods.ExitCode -ne 0 -or $doctor.ExitCode -ne 0) { throw 'Fixture mods/doctor check failed.' }
    if (Test-Path -LiteralPath $target) { throw 'Rollback left the fixture asset in the game directory.' }
    if (@($record.Files.Target) -notcontains 'CARS\QA-VLT\GEOMETRY.BIN' -or
        (Test-Path -LiteralPath (Join-Path $game 'CARS\QA-VLT\GEOMETRY.BIN'))) {
        throw 'The selected VLT copy did not go through the install journal and rollback.'
    }
    if ($doctorJson.HasErrors) { throw 'doctor reports errors after the fixture rollback.' }
    if (-not ($modsJson | Where-Object { $_.State -eq 'rolledback' })) { throw 'mods did not report a rolledback transaction for the fixture.' }

    [IO.File]::WriteAllText((Join-Path $upgradeGame 'speed.exe'), 'QA marker; not an executable.', $stdoutEncoding)
    [IO.File]::WriteAllText((Join-Path $baselineMod 'CARS\QA\GEOMETRY.BIN'), 'Baseline asset to restore.', $stdoutEncoding)
    [IO.File]::WriteAllText((Join-Path $upgradeMod 'CARS\QA\GEOMETRY.BIN'), 'Upgrade asset that must be rolled back.', $stdoutEncoding)
    $baseline = Invoke-Cli $cli @('install', '--game', $upgradeGame, '--mod', $baselineMod, '--apply', '--json') $app
    if ($baseline.ExitCode -ne 0) { throw "Could not install the baseline fixture mod: $($baseline.Stdout) $($baseline.Stderr)" }
    $baselineResult = $baseline.Stdout | ConvertFrom-Json
    [IO.File]::WriteAllText((Join-Path $upgradeMod 'install.nfsms'), '; VLT upgrade stage handled only by the fake host.', $stdoutEncoding)
    $upgrade = Invoke-Cli $cli @('upgrade', '--game', $upgradeGame, '--mod', $upgradeMod, '--apply', '--guided', '--json') $app
    [IO.File]::WriteAllText($upgradeJsonPath, $upgrade.Stdout, $stdoutEncoding)
    Write-Output "Upgrade exit code: $($upgrade.ExitCode)"
    Write-Output "Upgrade stdout: $($upgrade.Stdout.Trim())"
    if ($upgrade.Stderr.Trim()) { Write-Output "Upgrade stderr: $($upgrade.Stderr.Trim())" }
    $upgradeResult = $upgrade.Stdout | ConvertFrom-Json
    Write-Output "Upgrade result TransactionState: $($upgradeResult.TransactionState)"
    $upgradeMods = Invoke-Cli $cli @('mods', '--game', $upgradeGame, '--json') $app
    $upgradeDoctor = Invoke-Cli $cli @('doctor', '--game', $upgradeGame, '--json') $app
    $upgradeModsJson = $upgradeMods.Stdout | ConvertFrom-Json
    $upgradeDoctorJson = $upgradeDoctor.Stdout | ConvertFrom-Json
    $restoredAsset = Join-Path $upgradeGame 'CARS\QA\GEOMETRY.BIN'

    if ($upgrade.ExitCode -ne 2 -or $upgradeResult.Success -ne $false) { throw 'Expected the unverified VLT upgrade to fail closed.' }
    if (-not ($upgradeResult.Stages | Where-Object { $_.Stage -eq 'VLT' -and $_.Status -eq 'RecoveryRequired' -and $_.TerminationConfirmed })) {
        throw 'Upgrade fixture did not exercise confirmed termination with an unverified VLT stage.'
    }
    if ($upgradeMods.ExitCode -ne 0 -or $upgradeDoctor.ExitCode -ne 0 -or $upgradeDoctorJson.HasErrors) {
        throw 'Upgrade fixture mods/doctor validation failed.'
    }
    if (-not (Test-Path -LiteralPath $restoredAsset) -or [IO.File]::ReadAllText($restoredAsset) -ne 'Baseline asset to restore.') {
        throw 'The previous managed mod was not restored after the failed upgrade.'
    }
    $hasRestoredMod = [bool]($upgradeModsJson | Where-Object { $_.State -eq 'installed' })
    $hasRolledBackUpgrade = [bool]($upgradeModsJson | Where-Object { $_.State -eq 'rolledback' })
    if (-not $hasRestoredMod -or -not $hasRolledBackUpgrade) {
        throw 'Expected the previous mod to remain installed and the failed upgrade transaction to be rolled back.'
    }
    if (-not $SkipGuiTests) {
        & $guiTests --manager-actions $cli $upgradeGame ([string]$baselineResult.TransactionPath) $managerQaSettings
        if ($LASTEXITCODE -ne 0) { throw 'Managed-mod service disable/enable/remove checks failed.' }
        if (Test-Path -LiteralPath $restoredAsset) { throw 'Managed-mod remove left the fixture asset behind.' }

        New-Item -ItemType Directory -Path $legacyGame, (Join-Path $legacyMod 'CARS\QA') | Out-Null
        [IO.File]::WriteAllText((Join-Path $legacyGame 'speed.exe'), 'QA marker; not an executable.', $stdoutEncoding)
        [IO.File]::WriteAllText((Join-Path $legacyMod 'CARS\QA\GEOMETRY.BIN'), 'Legacy rollback asset.', $stdoutEncoding)
        $legacyInstall = Invoke-Cli $cli @('install', '--game', $legacyGame, '--mod', $legacyMod, '--apply', '--json') $app
        if ($legacyInstall.ExitCode -ne 0) { throw "Could not install the legacy-history fixture: $($legacyInstall.Stdout)" }
        $legacyResult = $legacyInstall.Stdout | ConvertFrom-Json
        & $guiTests --manager-legacy-rollback $cli $legacyGame ([string]$legacyResult.TransactionPath) $managerQaSettings
        if ($LASTEXITCODE -ne 0) { throw 'Managed-mod legacy rollback checks failed.' }
        if (Test-Path -LiteralPath (Join-Path $legacyGame 'CARS\QA\GEOMETRY.BIN')) {
            throw 'Legacy rollback left the test asset in the disposable game.'
        }
    }

    [IO.File]::WriteAllText((Join-Path $recoveryGame 'speed.exe'), 'QA marker; not an executable.', $stdoutEncoding)
    [IO.File]::WriteAllText((Join-Path $recoveryMod 'install.nfsms'), '; VLT stage held open only to force rollback recovery.', $stdoutEncoding)
    [IO.File]::WriteAllText((Join-Path $recoveryMod 'CARS\QA\GEOMETRY.BIN'), 'Asset that rollback must remove.', $stdoutEncoding)
    $env:MWMM_QA_LOCK_TARGET = '1'
    $env:MWMM_QA_LOCK_READY = $lockReady
    $env:MWMM_QA_LOCK_RELEASE = $lockRelease
    $env:MWMM_QA_LOCK_DONE = $lockDone
    $recoveryArguments = @('install', '--game', $recoveryGame, '--mod', $recoveryMod, '--apply', '--guided', '--json')
    $recoveryRun = $null
    try {
        $recoveryRun = Start-CliProcess $cli $recoveryArguments $app
        $lockDeadline = [DateTime]::UtcNow.AddSeconds(30)
        while (-not (Test-Path -LiteralPath $lockReady) -and -not $recoveryRun.Process.HasExited -and [DateTime]::UtcNow -lt $lockDeadline) {
            Start-Sleep -Milliseconds 25
        }
        if (-not (Test-Path -LiteralPath $lockReady)) {
            throw 'The fake VLT host did not acquire the target asset lock.'
        }
        if (-not $recoveryRun.Process.WaitForExit(60000)) {
            throw 'Fixture CLI did not finish while the fake external writer remained active.'
        }
        [IO.File]::WriteAllText($lockRelease, 'release', $stdoutEncoding)
        $lockDoneDeadline = [DateTime]::UtcNow.AddSeconds(15)
        while (-not (Test-Path -LiteralPath $lockDone) -and [DateTime]::UtcNow -lt $lockDoneDeadline) {
            Start-Sleep -Milliseconds 25
        }
        $recoveryResult = Complete-CliProcess $recoveryRun $recoveryArguments
    }
    finally {
        Remove-Item Env:MWMM_QA_LOCK_TARGET, Env:MWMM_QA_LOCK_READY, Env:MWMM_QA_LOCK_RELEASE, Env:MWMM_QA_LOCK_DONE -ErrorAction SilentlyContinue
        [IO.File]::WriteAllText($lockRelease, 'release', $stdoutEncoding)
        $lockDoneDeadline = [DateTime]::UtcNow.AddSeconds(15)
        while (-not (Test-Path -LiteralPath $lockDone) -and [DateTime]::UtcNow -lt $lockDoneDeadline) {
            Start-Sleep -Milliseconds 25
        }
    }
    [IO.File]::WriteAllText($recoveryJsonPath, $recoveryResult.Stdout, $stdoutEncoding)
    Write-Output "Recovery-required install exit code: $($recoveryResult.ExitCode)"
    Write-Output "Recovery-required install stdout: $($recoveryResult.Stdout.Trim())"
    $recoveryResultJson = $recoveryResult.Stdout | ConvertFrom-Json
    if ($recoveryResult.ExitCode -ne 2 -or $recoveryResultJson.TransactionState -ne 'recovery-required') {
        throw 'A real rollback conflict did not produce TransactionState=recovery-required.'
    }
    if (-not ($recoveryResultJson.Stages | Where-Object { $_.Stage -eq 'VLT' -and $_.Status -eq 'RecoveryRequired' -and -not $_.TerminationConfirmed })) {
        throw 'Recovery-required fixture did not preserve unconfirmed external-writer termination.'
    }
    $recoveryMods = Invoke-Cli $cli @('mods', '--game', $recoveryGame, '--json') $app
    $recoveryModsJson = $recoveryMods.Stdout | ConvertFrom-Json
    if (-not ($recoveryModsJson | Where-Object { $_.State -eq 'recovery-required' -and $_.CanRecover })) {
        throw 'mods did not expose the locked rollback transaction as recoverable.'
    }
    if (-not $SkipGuiTests) {
        & $guiTests --manager-recover $cli $recoveryGame ([string]$recoveryResultJson.TransactionPath) $managerQaSettings
        if ($LASTEXITCODE -ne 0) { throw 'Managed-mod recovery action check failed.' }
    }
    else {
        $recover = Invoke-Cli $cli @('recover', '--game', $recoveryGame, '--json') $app
        if ($recover.ExitCode -ne 0) { throw "The recovery fixture did not recover: $($recover.Stdout) $($recover.Stderr)" }
    }
    if (Test-Path -LiteralPath (Join-Path $recoveryGame 'CARS\QA\GEOMETRY.BIN')) {
        throw 'The recovery fixture left its test asset behind.'
    }
    $recoveryDoctor = Invoke-Cli $cli @('doctor', '--game', $recoveryGame, '--json') $app
    if ($recoveryDoctor.ExitCode -ne 0 -or ($recoveryDoctor.Stdout | ConvertFrom-Json).HasErrors) {
        throw 'doctor reports errors after explicit recovery of the rollback-conflict fixture.'
    }

    if (-not $SkipGuiTests) {
        & $guiTests $jsonPath $upgradeJsonPath $recoveryJsonPath
        if ($LASTEXITCODE -ne 0) { throw 'GUI result-classification regression checks failed.' }
    }

    if ($KeepArtifacts) {
        $guiSettings = @{
            GamePath = $upgradeGame
            ModPath = ""
            Language = "ru"
            RememberGame = $true
            RememberMod = $false
            DarkTheme = $true
        } | ConvertTo-Json
        [IO.File]::WriteAllText($managerQaSettings, $guiSettings, $stdoutEncoding)
        Write-Output "GUI smoke-test settings: $managerQaSettings"
        Write-Output "QA artifacts retained for inspection: $fixtureRoot"
    }
    else {
        $baselineTransactionFile = Join-Path ([string]$baselineResult.TransactionPath) 'transaction.json'
        if (Test-Path -LiteralPath $baselineTransactionFile) {
            $baselineRollback = Invoke-Cli $cli @('rollback', '--game', $upgradeGame, '--transaction', [string]$baselineResult.TransactionPath, '--json') $app
            if ($baselineRollback.ExitCode -ne 0) { throw "Could not roll back the baseline fixture install: $($baselineRollback.Stdout)" }
        }
        else {
            Write-Output 'Baseline transaction was already forgotten by the manager action test.'
        }
        if (Test-Path -LiteralPath (Join-Path $upgradeGame 'CARS\QA\GEOMETRY.BIN')) {
            throw 'Baseline cleanup left a test asset in the disposable upgrade game.'
        }
        $upgradeDoctorAfterCleanup = Invoke-Cli $cli @('doctor', '--game', $upgradeGame, '--json') $app
        if ($upgradeDoctorAfterCleanup.ExitCode -ne 0 -or ($upgradeDoctorAfterCleanup.Stdout | ConvertFrom-Json).HasErrors) {
            throw 'doctor reported errors after baseline fixture cleanup.'
        }

        foreach ($path in @(
            [string]$result.TransactionPath,
            [string]$baselineResult.TransactionPath,
            [string]$upgradeResult.TransactionPath,
            [string]$recoveryResultJson.TransactionPath
        )) {
            Move-QaTransactionToRecycleBin $path @($game, $upgradeGame, $recoveryGame)
        }
        if (-not $SkipGuiTests) {
            Move-QaTransactionToRecycleBin ([string]$legacyResult.TransactionPath) @($legacyGame)
        }

        $fullFixtureRoot = [IO.Path]::GetFullPath($fixtureRoot)
        $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
        $temporaryPrefix = $temporaryRoot.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
        $isWithinTemporaryRoot = $fullFixtureRoot.StartsWith($temporaryPrefix, [StringComparison]::OrdinalIgnoreCase)
        $isQaFixtureName = [IO.Path]::GetFileName($fullFixtureRoot).StartsWith('MWMM-G3-VLT-', [StringComparison]::OrdinalIgnoreCase)
        if (-not $isWithinTemporaryRoot -or -not $isQaFixtureName) {
            throw "Refusing to recycle an unverified QA fixture directory: $fullFixtureRoot"
        }
        Add-Type -AssemblyName Microsoft.VisualBasic
        [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory(
            $fullFixtureRoot,
            [Microsoft.VisualBasic.FileIO.UIOption]::OnlyErrorDialogs,
            [Microsoft.VisualBasic.FileIO.RecycleOption]::SendToRecycleBin)
        Write-Output 'QA fixture and verified rolled-back transaction records moved to the Recycle Bin.'
    }

    Write-Output 'Install/upgrade rollback, actual recovery-required/repair, doctor, mods, raw JSON, and GUI classification all passed.'
}
catch {
    Write-Output "QA fixture retained for inspection: $fixtureRoot"
    throw
}
finally {
    $env:MWMM_QA_SAVES_ROOT = $previousSavesRoot
}
