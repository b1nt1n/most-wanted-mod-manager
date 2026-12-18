$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
$guiExe = Join-Path $workspaceRoot 'NfsMwModTool.NewGui\bin\Release\net10.0-windows\NfsMwModTool.NewGui.exe'
$cliAssembly = Join-Path $workspaceRoot 'NfsMwModTool\bin\Release\net10.0\NfsMwModTool.dll'
if (-not (Test-Path -LiteralPath $guiExe -PathType Leaf)) {
    throw "Build the Release GUI first: $guiExe"
}
if (-not (Test-Path -LiteralPath $cliAssembly -PathType Leaf)) {
    throw "Build the Release CLI first: $cliAssembly"
}

$qaRoot = Join-Path ([IO.Path]::GetTempPath()) "mwmm-install-preflight-visual-qa-$([Guid]::NewGuid().ToString('N'))"
$gamePath = Join-Path $qaRoot 'disposable-game'
$modPath = Join-Path $qaRoot 'mod-missing-vlt-tool'
$settingsPath = Join-Path $qaRoot 'settings.json'
$guiProcess = $null
$transactionPath = ''
$previousSavesRoot = $env:MWMM_QA_SAVES_ROOT

function Invoke-QaBackend([string[]]$arguments) {
    $lines = & dotnet $cliAssembly @arguments 2>&1
    $exitCode = $LASTEXITCODE
    $output = ($lines | ForEach-Object { [string]$_ }) -join "`n"
    $json = $null
    try { $json = $output | ConvertFrom-Json } catch { }
    [pscustomobject]@{ ExitCode = $exitCode; Output = $output; Json = $json }
}

function Remove-QaTransactionSafely([string]$path, [string]$expectedGamePath) {
    $transactionsRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'NfsMwModTool\transactions'))
    $fullPath = [IO.Path]::GetFullPath($path)
    $prefix = $transactionsRoot.TrimEnd([char][IO.Path]::DirectorySeparatorChar, [char][IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $fullPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a test transaction outside the app transaction root: $fullPath"
    }
    if (-not (Test-Path -LiteralPath $fullPath -PathType Container)) { return }
    $recordPath = Join-Path $fullPath 'transaction.json'
    if (-not (Test-Path -LiteralPath $recordPath -PathType Leaf)) { throw "QA transaction record is missing: $recordPath" }
    $record = Get-Content -LiteralPath $recordPath -Raw | ConvertFrom-Json
    if (-not [string]::Equals([IO.Path]::GetFullPath([string]$record.GamePath), [IO.Path]::GetFullPath($expectedGamePath), [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a transaction for another game: $fullPath"
    }
    if ($record.State -ne 'rolledback') {
        $rollback = Invoke-QaBackend @('recover', '--game', $expectedGamePath, '--transaction', $fullPath, '--json')
        if ($rollback.ExitCode -ne 0) { throw "QA transaction rollback failed: $($rollback.Output)" }
    }
    $forget = Invoke-QaBackend @('forget', '--game', $expectedGamePath, '--transaction', $fullPath, '--json')
    if ($forget.ExitCode -ne 0) { throw "QA transaction cleanup failed: $($forget.Output)" }
}

try {
    $env:MWMM_QA_SAVES_ROOT = Join-Path $qaRoot 'qa-saves'
    [void](New-Item -ItemType Directory -Path (Join-Path $gamePath 'LANGUAGES') -Force)
    [void](New-Item -ItemType Directory -Path (Join-Path $modPath 'CARS\QA') -Force)
    [IO.File]::WriteAllText((Join-Path $gamePath 'speed.exe'), 'QA marker only; not an executable.')
    [IO.File]::WriteAllText((Join-Path $gamePath 'LANGUAGES\English.bin'), 'game-language-marker')
    [IO.File]::WriteAllText((Join-Path $modPath 'CARS\QA\GEOMETRY.BIN'), 'mod-asset-marker')

    $install = Invoke-QaBackend @('install', '--game', $gamePath, '--mod', $modPath, '--apply', '--replace', '--json')
    $transactionPath = [string]$install.Json.TransactionPath
    if ($install.ExitCode -ne 0 -or -not $install.Json.Success -or [string]::IsNullOrWhiteSpace([string]$install.Json.TransactionPath)) {
        throw "Could not prepare the disposable installed-mod fixture: $($install.Output)"
    }

    [void](New-Item -ItemType Directory -Path (Join-Path $modPath 'scripts') -Force)
    [IO.File]::WriteAllText((Join-Path $modPath 'scripts\qa-preflight.nfsms'), 'ui_control radiobutton QA VALUE "Preflight check"')
    $upgradePreview = Invoke-QaBackend @('plan', '--game', $gamePath, '--mod', $modPath, '--replace', '--json')
    $missingVltIssue = 'VltEd is required by this package but was not found. The game was not changed.'
    $upgradeConflicts = @($upgradePreview.Json.Conflicts)
    $hasExpectedToolIssue = $upgradeConflicts -contains $missingVltIssue
    $hasMaskedActiveInstallIssue = @($upgradeConflicts | Where-Object { $_ -match 'An active installation of this mod already exists' }).Count -gt 0
    $upgradePreviewIsCorrect = $upgradePreview.ExitCode -eq 2 -and $upgradePreview.Json.RequiresExplicitUpgrade `
        -and $upgradePreview.Json.Blocked -and $hasExpectedToolIssue -and -not $hasMaskedActiveInstallIssue
    if (-not $upgradePreviewIsCorrect) {
        throw "Upgrade preflight did not expose the actual missing-tool blocker: $($upgradePreview.Output)"
    }

    $settings = [ordered]@{
        GamePath = $gamePath
        ModPath = $modPath
        Language = 'ru'
        RememberGame = $true
        RememberMod = $true
        ShowWarnings = $true
        AutoForgetAfterRemoval = $false
        DarkTheme = $true
        PendingGamePath = ''
        PendingTransactionPath = ''
        LastOperationLogPath = ''
    }
    [IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))

    $guiProcess = Start-Process -FilePath $guiExe -ArgumentList "--qa-settings-file=$settingsPath" -WorkingDirectory (Split-Path -Parent $guiExe) -PassThru
    $guiProcess.WaitForExit()
}
finally {
    $env:MWMM_QA_SAVES_ROOT = $previousSavesRoot
    if ($null -ne $guiProcess) {
        try {
            $guiProcess.Refresh()
            if (-not $guiProcess.HasExited) { $guiProcess.Kill($true); $guiProcess.WaitForExit() }
        }
        catch { }
    }

    $canCleanRoot = $true
    if (-not [string]::IsNullOrWhiteSpace($transactionPath)) {
        try { Remove-QaTransactionSafely $transactionPath $gamePath }
        catch {
            $canCleanRoot = $false
            Write-Warning "Keeping QA fixture at '$qaRoot' because its transaction could not be safely cleared: $_"
        }
    }

    $fullRoot = [IO.Path]::GetFullPath($qaRoot)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $tempPrefix = $tempRoot.TrimEnd([char][IO.Path]::DirectorySeparatorChar, [char][IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $qaLeaf = Split-Path -Leaf $fullRoot
    $rootIsInTemp = $fullRoot.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)
    $rootHasQaPrefix = $qaLeaf.StartsWith('mwmm-install-preflight-visual-qa-', [StringComparison]::OrdinalIgnoreCase)
    $rootExists = Test-Path -LiteralPath $fullRoot -PathType Container
    if ($canCleanRoot -and $rootIsInTemp -and $rootHasQaPrefix -and $rootExists) {
        Remove-Item -LiteralPath $fullRoot -Recurse -Force
    }
}
