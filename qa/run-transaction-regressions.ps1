param()

$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
$cliAssembly = Join-Path $workspaceRoot 'NfsMwModTool\bin\Release\net10.0\NfsMwModTool.dll'
if (-not (Test-Path -LiteralPath $cliAssembly -PathType Leaf)) {
    throw "Build the Release CLI first: $cliAssembly"
}

$runId = [Guid]::NewGuid().ToString('N')
$testRoot = Join-Path ([IO.Path]::GetTempPath()) "mwmm-transaction-regression-$runId"
$gamePath = Join-Path $testRoot 'game'
$modPath = Join-Path $testRoot 'mod-v1'
$probeModPath = Join-Path $testRoot 'probe-mod'
$questionModPath = Join-Path $testRoot 'question-mod'
$fakeSpeedDirectory = Join-Path $testRoot 'fake-speed-process'
$fakeSpeedProject = Join-Path $PSScriptRoot 'FakeSpeedProcess\FakeSpeedProcess.csproj'
$fakeSpeedPath = Join-Path $fakeSpeedDirectory 'speed.exe'
$transactionsRoot = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'NfsMwModTool\transactions'
$createdTransactions = [System.Collections.Generic.List[string]]::new()
$pendingFixturePath = Join-Path $transactionsRoot "qa-preparing-$runId"

function Assert-That([bool]$condition, [string]$message) {
    if (-not $condition) { throw "FAIL: $message" }
    Write-Host "PASS $message"
}

function Invoke-Backend([string[]]$cliArgs) {
    $lines = & dotnet $cliAssembly @cliArgs 2>&1
    $exitCode = $LASTEXITCODE
    $output = ($lines | ForEach-Object { [string]$_ }) -join "`n"
    $json = $null
    try { $json = $output | ConvertFrom-Json } catch { }
    [pscustomobject]@{ ExitCode = $exitCode; Output = $output; Json = $json }
}

function Read-Transaction([string]$transactionPath) {
    Get-Content -LiteralPath (Join-Path $transactionPath 'transaction.json') -Raw | ConvertFrom-Json
}

function Write-FixtureFile([string]$path, [string]$content) {
    $parent = Split-Path -Parent $path
    [void](New-Item -ItemType Directory -Path $parent -Force)
    [IO.File]::WriteAllText($path, $content)
}

function Write-TestJournal([string]$path, $record) {
    # A different test game can be scanning this directory while we simulate a checkpoint.
    $temporary = "$path.$runId.tmp"
    if ($record -is [byte[]]) {
        [IO.File]::WriteAllBytes($temporary, $record)
    } else {
        [IO.File]::WriteAllText($temporary, ($record | ConvertTo-Json -Depth 8))
    }
    foreach ($delay in 25,50,100,200,400,0) {
        try {
            [IO.File]::Move($temporary, $path, $true)
            return
        }
        catch [IO.IOException], [UnauthorizedAccessException] {
            if (!$delay -or ($_.Exception.GetBaseException().HResult -band 0xffff) -notin 5,32,33) { throw }
            Start-Sleep -Milliseconds $delay
        }
    }
}

function Get-GameMutexName([string]$path) {
    $canonical = [IO.Path]::GetFullPath($path).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar).ToUpperInvariant()
    $hashBytes = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($canonical))
    'Local\NfsMwModTool.Game.' + [Convert]::ToHexString($hashBytes).ToLowerInvariant()
}

function Remove-TestTransaction([string]$transactionPath) {
    if (-not (Test-Path -LiteralPath $transactionPath -PathType Container)) { return }
    $fullPath = [IO.Path]::GetFullPath($transactionPath)
    $rootPrefix = [IO.Path]::GetFullPath($transactionsRoot).TrimEnd([char][IO.Path]::DirectorySeparatorChar, [char][IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $fullPath.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a transaction outside the expected root: $fullPath"
    }
    $recordPath = Join-Path $fullPath 'transaction.json'
    if (-not (Test-Path -LiteralPath $recordPath -PathType Leaf)) { return }
    $record = Read-Transaction $fullPath
    if (-not [string]::Equals([IO.Path]::GetFullPath([string]$record.GamePath), [IO.Path]::GetFullPath($gamePath), [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a transaction that does not belong to this disposable game: $fullPath"
    }
    if (-not [string]::Equals([string]$record.State, 'rolledback', [StringComparison]::OrdinalIgnoreCase)) {
        $rollback = Invoke-Backend @('recover', '--game', $gamePath, '--transaction', $fullPath, '--json')
        if ($rollback.ExitCode -ne 0) { throw "Could not safely roll back test transaction $fullPath`n$($rollback.Output)" }
    }
    $forget = Invoke-Backend @('forget', '--game', $gamePath, '--transaction', $fullPath, '--json')
    if ($forget.ExitCode -ne 0) { throw "Could not remove test transaction $fullPath`n$($forget.Output)" }
}

$previousComponentsDirectory = $env:MWMM_COMPONENTS_DIR
$previousSavesRoot = $env:MWMM_QA_SAVES_ROOT
$env:MWMM_QA_SAVES_ROOT = Join-Path $testRoot 'qa-saves'
$env:MWMM_COMPONENTS_DIR = Join-Path $testRoot 'components'
try {
    [void](New-Item -ItemType Directory -Path $gamePath -Force)
    [void](New-Item -ItemType Directory -Path $modPath -Force)
    [void](New-Item -ItemType Directory -Path $probeModPath -Force)
    [void](New-Item -ItemType Directory -Path $questionModPath -Force)
    $fakeSpeedBuild = & dotnet build $fakeSpeedProject -c Release --nologo --output $fakeSpeedDirectory 2>&1
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $fakeSpeedPath -PathType Leaf)) {
        throw "Could not build the isolated speed.exe process fixture.`n$($fakeSpeedBuild -join "`n")"
    }
    Write-FixtureFile (Join-Path $gamePath 'speed.exe') 'disposable game marker'
    Write-FixtureFile (Join-Path $gamePath 'LANGUAGES\English.bin') 'game-language-v0'
    $assetPath = Join-Path $modPath 'CARS\QA\GEOMETRY.BIN'
    Write-FixtureFile $assetPath 'mod-v1'
    Write-FixtureFile (Join-Path $modPath 'LANGUAGES\English.bin') 'mod-language-v1'

    $standalone = Join-Path $testRoot 'standalone-plugin'
    Write-FixtureFile (Join-Path $standalone 'Rain.asi') 'plugin fixture'
    Write-FixtureFile (Join-Path $standalone 'Rain.ini') 'plugin settings'
    Write-FixtureFile (Join-Path $standalone 'Readme.ini') 'unrelated settings'
    $standalonePlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $standalone, '--json')
    $standaloneTargets = @($standalonePlan.Json.Files.Target)
    Assert-That ($standaloneTargets.Count -eq 2 -and $standaloneTargets -contains 'scripts\Rain.asi' -and
        $standaloneTargets -contains 'scripts\Rain.ini') 'a standalone ASI and its matching settings map to scripts'

    $rawDatabasePack = Join-Path $testRoot 'raw-database-car-pack'
    Write-FixtureFile (Join-Path $rawDatabasePack 'main files\GLOBAL\attributes.bin') 'prebuilt database'
    Write-FixtureFile (Join-Path $rawDatabasePack 'main files\CARS\QA-RAW\GEOMETRY.BIN') 'car asset'
    $rawPlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $rawDatabasePack, '--replace', '--json')
    Assert-That ($rawPlan.Json.Blocked -and @($rawPlan.Json.Conflicts) -match 'directly replacing game databases') 'preflight blocks a partial install of a car pack with prebuilt databases'
    $uninstallOnly = Join-Path $testRoot 'uninstall-only'
    Write-FixtureFile (Join-Path $uninstallOnly 'Uninstall.end') 'uninstall fixture'
    $uninstallPlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $uninstallOnly, '--json')
    Assert-That ($uninstallPlan.Json.Blocked -and @($uninstallPlan.Json.Conflicts) -match 'no installable assets') 'preflight rejects an uninstall-only package'

    $variantMod = Join-Path $testRoot 'multiple-vlt-variants'
    Write-FixtureFile (Join-Path $variantMod 'Install - OGVI.nfsms') '# First editor'
    Write-FixtureFile (Join-Path $variantMod 'Install - VLTEd.nfsms') '# Second editor'
    $variantPlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $variantMod, '--json')
    Assert-That ($variantPlan.Json.Blocked -and @($variantPlan.Json.Conflicts) -match 'multiple top-level .nfsms entrypoints') 'plan rejects ambiguous VLT variants before starting a transaction'
    Write-FixtureFile (Join-Path $variantMod 'Install - VLTEd.nfsms') "version 4.6`ngame Carbon"
    $wrongGame = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $variantMod, '--json')
    Assert-That ($wrongGame.Json.Blocked -and @($wrongGame.Json.Conflicts) -match 'multiple top-level .nfsms entrypoints') 'an editor file for another game cannot resolve ambiguous VLT installers'

    $vltCopyMod = Join-Path $testRoot 'vlt-file-copy'
    $selectedCar = 'CARS\QA VLT\GEOMETRY.BIN'
    $otherCar = 'CARS\QA-UNSELECTED\GEOMETRY.BIN'
    Write-FixtureFile (Join-Path $vltCopyMod 'Payload Files\model.bin') 'selected by VLT'
    Write-FixtureFile (Join-Path $vltCopyMod "Files\$otherCar") 'unselected asset with a normal CARS tree'
    Write-FixtureFile (Join-Path $gamePath $selectedCar) 'original VLT copy target'
    Write-FixtureFile (Join-Path $vltCopyMod 'Install - OGVI.nfsms') 'ui_control checkbox OGVI_ONLY false "Other editor"'
    Write-FixtureFile (Join-Path $vltCopyMod 'Install - VLTEd.nfsms') @'
version 4.6
game MW
ui_control radiobutton MODE COPY "Install selected car files"
ui_control radiobutton MODE OTHER "Install different car files"
ui_option MODE COPY
folder_create "CARS\QA VLT"
file_copy "Payload Files\model.bin" "CARS\QA VLT\GEOMETRY.BIN"
ui_option MODE COPY
ui_option MODE OTHER
file_copy Files\CARS\QA-UNSELECTED\GEOMETRY.BIN CARS\QA-UNSELECTED\GEOMETRY.BIN
ui_option MODE OTHER
'@
    $paired = Invoke-Backend @('inspect', '--mod', $vltCopyMod, '--json')
    Assert-That ($paired.ExitCode -eq 0 -and @($paired.Json.Questions).Count -eq 1 -and
        $paired.Json.Questions[0].Source -eq 'Install - VLTEd.nfsms') 'only the supported editor contributes questions for paired OGVI and VltEd installers'
    $copyBlocked = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $vltCopyMod, '--json')
    Assert-That ($copyBlocked.Json.Blocked -and @($copyBlocked.Json.Conflicts) -match 'Existing file differs') 'VLT copy requires permission to replace an existing file'
    $copyPlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $vltCopyMod, '--replace', '--json')
    Assert-That (!$copyPlan.Json.Blocked -and @($copyPlan.Json.Files.Target).Count -eq 1 -and
        @($copyPlan.Json.Files.Target) -contains $selectedCar) 'VLT copy preview lists the selected quoted target and omits inactive copies'
    $copyInstall = Invoke-Backend @('install', '--game', $gamePath, '--mod', $vltCopyMod, '--apply', '--guided', '--replace', '--json')
    if ($copyInstall.Json.TransactionPath) { $createdTransactions.Add([string]$copyInstall.Json.TransactionPath) }
    Assert-That ($copyInstall.ExitCode -eq 0 -and $copyInstall.Json.TransactionState -eq 'installed' -and
        (Get-Content -LiteralPath (Join-Path $gamePath $selectedCar) -Raw) -eq 'selected by VLT' -and
        !(Test-Path -LiteralPath (Join-Path $gamePath $otherCar))) 'VLT files-only install writes only selected files without invoking VltEd'
    Remove-TestTransaction $copyInstall.Json.TransactionPath
    Assert-That ((Get-Content -LiteralPath (Join-Path $gamePath $selectedCar) -Raw) -eq 'original VLT copy target') 'VLT copy rollback restores the original bytes'

    $optionalMod = Join-Path $testRoot 'optional-vlt'
    Write-FixtureFile (Join-Path $optionalMod 'nested\model.bin') 'test file'
    Write-FixtureFile (Join-Path $optionalMod 'Install.nfsms') @'
ui_control checkbox SOUND false "Enable alternate sound"
script nested\options.nfsms
'@
    Write-FixtureFile (Join-Path $optionalMod 'nested\options.nfsms') @'
ui_option SOUND
file_copy model.bin scripts\optional.ini
ui_option SOUND
file_copy model.bin scripts\required.ini
'@
    $optionalInfo = Invoke-Backend @('inspect','--mod',$optionalMod,'--json')
    $question = $optionalInfo.Json.Questions[0]
    Assert-That ($question.Prompt -eq 'Enable alternate sound') 'VLT checkbox shows the author label'
    foreach ($answer in 'No','Yes') {
        $file = Join-Path $testRoot 'optional-answer.json'
        Write-FixtureFile $file (@{($question.Id)=$answer} | ConvertTo-Json -Compress)
        $chosen = Invoke-Backend @('install','--game',$gamePath,'--mod',$optionalMod,'--apply','--guided','--answers-file',$file,'--json')
        if ($chosen.Json.TransactionPath) { $createdTransactions.Add([string]$chosen.Json.TransactionPath) }
        Assert-That ($chosen.Json.Success -and (Test-Path -LiteralPath "$gamePath\scripts\required.ini") -and
            ((Test-Path -LiteralPath "$gamePath\scripts\optional.ini") -eq ($answer -eq 'Yes'))) "nested checkbox $answer applies only selected files and ends its block"
        Remove-TestTransaction $chosen.Json.TransactionPath
    }

    $edMod = Join-Path $testRoot 'ed-vlt-addon'
    Write-FixtureFile (Join-Path $edMod 'CARS\EDTEST\GEOMETRY.BIN') 'test car geometry'
    Write-FixtureFile (Join-Path $edMod 'Install.nfsms') 'file_copy CARS\EDTEST\GEOMETRY.BIN CARS\EDTEST\GEOMETRY.BIN'
    $edConfig = Join-Path $edMod 'EDTEST.ini'
    Write-FixtureFile $edConfig "[INFO]`nManufacturer = NISSAN`nClass = Racers`n[RESOURCES]`nLabel = CARNAME_EDTEST"
    $edPlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $edMod, '--json')
    Assert-That ($edPlan.ExitCode -eq 2 -and $edPlan.Json.Blocked -and $edPlan.Json.Dependencies -contains 'Ed The Car Dealer' -and
        @($edPlan.Json.Conflicts) -cmatch '^Ed The Car Dealer') 'VLT addon with unverifiable Ed registration is blocked in the plan'
    $edInstall = Invoke-Backend @('install', '--game', $gamePath, '--mod', $edMod, '--apply', '--guided', '--replace', '--json')
    if ($edInstall.Json.TransactionPath) { $createdTransactions.Add([string]$edInstall.Json.TransactionPath) }
    Assert-That ($edInstall.ExitCode -eq 2 -and !$edInstall.Json.Success -and !$edInstall.Json.TransactionPath -and
        @($edInstall.Json.Errors) -cmatch '^Ed The Car Dealer' -and !(Test-Path -LiteralPath (Join-Path $gamePath 'CARS\EDTEST\GEOMETRY.BIN'))) 'guided replacement cannot bypass Ed registration or copy car files'
    Write-FixtureFile $edConfig "[INFO]`nManufacturer = NISSAN`nClass = Racers`n[DISPLAY]`nLabel = Wallpaper"
    $plainIniPlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $edMod, '--json')
    Assert-That ($plainIniPlan.ExitCode -eq 0 -and $plainIniPlan.Json.Dependencies -notcontains 'Ed The Car Dealer') 'matching car INI without an Ed resources label adds no Ed requirement'

    $binaryAssetMod = Join-Path $testRoot 'binary-file-moves'
    Write-FixtureFile (Join-Path $binaryAssetMod 'Install.end') @'
[VERSN1]
{
    "Endscript": "Binary/main.end",
    "Files": ["CARS\QA\TEXTURES.BIN",],
}
'@
    Write-FixtureFile (Join-Path $binaryAssetMod 'Binary/main.end') @'
move_file override relative absolute Car\GEOMETRY.BIN "CARS\QA CAR\GEOMETRY.BIN"
move_file override absolute absolute "CARS\WHEELS\TEXTURES.BIN" "CARS\WHEELS\TEXTURES.BIN.BACC"
'@
    $binaryAssetPlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $binaryAssetMod, '--json')
    $binaryTargets = @($binaryAssetPlan.Json.DatabaseFiles.Target)
    Assert-That ($binaryTargets -contains 'CARS\QA CAR\GEOMETRY.BIN' -and $binaryTargets -contains 'CARS\WHEELS\TEXTURES.BIN' -and
        $binaryTargets -contains 'CARS\WHEELS\TEXTURES.BIN.BACC' -and $binaryTargets -contains 'CARS\QA\TEXTURES.BIN') 'guided plan shows backups for Binary wrapper files and explicit moves'

    $sharedAsset = 'CARS\QA-SHARED\GEOMETRY.BIN'
    $gameSharedAsset = Join-Path $gamePath $sharedAsset
    Write-FixtureFile $gameSharedAsset 'stock-shared'
    $ownerA = Join-Path $testRoot 'shared-owner-A'
    $ownerB = Join-Path $testRoot 'shared-owner-B'
    Write-FixtureFile (Join-Path $ownerA $sharedAsset) 'mod-A'
    Write-FixtureFile (Join-Path $ownerB $sharedAsset) 'mod-B'
    $installA = Invoke-Backend @('install', '--game', $gamePath, '--mod', $ownerA, '--apply', '--replace', '--json')
    if ($installA.Json.TransactionPath) { $createdTransactions.Add([string]$installA.Json.TransactionPath) }
    $cancelledAt = [DateTimeOffset]::UtcNow
    $installB = Invoke-Backend @('install', '--game', $gamePath, '--mod', $ownerB, '--apply', '--replace', '--json')
    if ($installB.Json.TransactionPath) { $createdTransactions.Add([string]$installB.Json.TransactionPath) }
    Assert-That ($installA.ExitCode -eq 0 -and $installB.ExitCode -eq 0) 'two mods can be layered over the same assets'

    # Reproduce cancelled copies above A and B without racing the file monitor.
    function New-CancelledCopy([string]$before, [string]$after, [DateTimeOffset]$at) {
        $record = Read-Transaction $installB.Json.TransactionPath
        $record.Id = "qa-cancelled-$after-$runId"
        $path = Join-Path $transactionsRoot $record.Id
        $record.BackupPath = Join-Path $path 'backup'
        $record.CreatedUtc = $record.UpdatedUtc = $at
        $record.State = 'rolledback'
        $record.InheritedBaselines = $null
        $backup = Join-Path $record.BackupPath $sharedAsset
        Write-FixtureFile $backup $before
        $record.Files[0].BeforeSha256 = (Get-FileHash -LiteralPath $backup).Hash
        $record.Files[0].AfterSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($after)))
        Write-TestJournal (Join-Path $path 'transaction.json') $record
        $createdTransactions.Add($path)
        return $path
    }
    $cancelledPath = New-CancelledCopy 'mod-A' 'mod-B' $cancelledAt
    $cancelledC = New-CancelledCopy 'mod-B' 'mod-C' ([DateTimeOffset]::UtcNow)

    $layeredMods = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $coveredOwner = $layeredMods.Json | Where-Object TransactionPath -eq $installA.Json.TransactionPath
    Assert-That ($coveredOwner.Health -eq 'healthy' -and @($coveredOwner.SupportedActions) -contains 'remove') 'mods keeps actions available for a mod covered by a later managed owner'
    $removeBFirst = Invoke-Backend @('remove', '--game', $gamePath, '--transaction', $installB.Json.TransactionPath, '--json')
    $afterRemovingB = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $coveredB = $afterRemovingB.Json | Where-Object TransactionPath -eq $installB.Json.TransactionPath
    Assert-That ($removeBFirst.ExitCode -eq 0 -and (Get-Content -LiteralPath $gameSharedAsset -Raw) -eq 'mod-A' -and
        $coveredB.Health -eq 'healthy' -and @($coveredB.SupportedActions) -contains 'enable') 'removing the later mod reveals the earlier mod and keeps enable available'
    $rowC = $afterRemovingB.Json | Where-Object TransactionPath -eq $cancelledC
    Assert-That ($rowC.HasFileDrift -eq $false -and $rowC.Status -eq 'откачен' -and
        $rowC.SupportedActions -contains 'forget') 'cancelled C follows active A after B is removed'
    try {
        Write-FixtureFile $gameSharedAsset 'mod-B'
        $edited = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        foreach ($path in $cancelledC, $installA.Json.TransactionPath, $installB.Json.TransactionPath) {
            $row = $edited.Json | Where-Object TransactionPath -eq $path
            Assert-That ($row.HasFileDrift -and $row.SupportedActions.Count -eq 0) 'restoring B bytes manually over A is drift'
        }
    }
    finally { Write-FixtureFile $gameSharedAsset 'mod-A' }
    Remove-TestTransaction $cancelledC
    $reenableB = Invoke-Backend @('enable', '--game', $gamePath, '--transaction', $installB.Json.TransactionPath, '--json')
    Assert-That ($reenableB.ExitCode -eq 0) 'the later owner can be enabled again'
    $removeA = Invoke-Backend @('remove', '--game', $gamePath, '--transaction', $installA.Json.TransactionPath, '--json')
    Assert-That ($removeA.ExitCode -eq 0 -and (Get-Content -LiteralPath $gameSharedAsset -Raw) -eq 'mod-B') 'removing the initial owner leaves the later mod active'
    $history = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $hidden = $history.Json | Where-Object TransactionPath -eq $installA.Json.TransactionPath
    Assert-That ($hidden.Health -eq 'healthy' -and $hidden.CanEnable -eq $false -and $hidden.SupportedActions -notcontains 'enable' -and
        $hidden.EnableIssues -contains 'Restoring this mod would leave all its files overridden by other installed mods.') 'history explains why a fully covered removed mod cannot be restored'
    $forgetA = Invoke-Backend @('forget', '--game', $gamePath, '--transaction', $installA.Json.TransactionPath, '--json')
    Assert-That ($forgetA.ExitCode -ne 0 -and (Test-Path -LiteralPath $installA.Json.TransactionPath)) 'forget preserves stock backups still needed by a later owner'
    $removeBLast = Invoke-Backend @('remove', '--game', $gamePath, '--transaction', $installB.Json.TransactionPath, '--json')
    $afterRemovingBoth = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $removedOwner = $afterRemovingBoth.Json | Where-Object TransactionPath -eq $installB.Json.TransactionPath
    Assert-That ($removeBLast.ExitCode -eq 0 -and $removedOwner.Health -eq 'healthy' -and
        @($removedOwner.SupportedActions) -contains 'forget') 'mods recognizes the stock baseline when both layered owners are removed'
    Assert-That ((Get-Content -LiteralPath $gameSharedAsset -Raw) -eq 'stock-shared') 'removing the remaining owner restores the original file'
    try {
        foreach ($inventory in $afterRemovingBoth, $afterRemovingB) {
            $row = $inventory.Json | Where-Object TransactionPath -eq $cancelledPath
            Assert-That ($row.HasFileDrift -eq $false -and $row.SupportedActions.Count -eq 1 -and
                $row.SupportedActions -contains 'forget') 'cancelled copy follows the verified rollback of the lower owner'
            Assert-That ($row.State -eq 'rolledback' -and $row.Status -eq 'откачен') 'cancelled copy is not shown as installed'
        }
        Write-FixtureFile $gameSharedAsset 'mod-A'
        $edited = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        foreach ($path in $cancelledPath, $installA.Json.TransactionPath, $installB.Json.TransactionPath) {
            $row = $edited.Json | Where-Object TransactionPath -eq $path
            Assert-That ($row.HasFileDrift -and $row.Health -eq 'drifted' -and $row.SupportedActions.Count -eq 0) 'manually reinstating the old lower bytes is still drift'
        }
        $refused = Invoke-Backend @('enable', '--game', $gamePath, '--transaction', $installB.Json.TransactionPath, '--json')
        Assert-That ($refused.ExitCode -ne 0 -and (Get-Content -LiteralPath $gameSharedAsset -Raw) -eq 'mod-A') 'enable preserves externally changed bytes'
    }
    finally {
        Write-FixtureFile $gameSharedAsset 'stock-shared'
        Remove-TestTransaction $cancelledPath
        Remove-TestTransaction $installB.Json.TransactionPath
    }
    Remove-TestTransaction $installA.Json.TransactionPath

    $loaderOwners = @()
    foreach ($owner in 'first', 'second') {
        $package = Join-Path $testRoot "shared-loader-$owner"
        Write-FixtureFile (Join-Path $package 'dinput8.dll') "loader-$owner"
        Write-FixtureFile (Join-Path $package "scripts\$owner.asi") "plugin-$owner"
        $install = Invoke-Backend @('install', '--game', $gamePath, '--mod', $package, '--apply', '--json')
        if ($install.Json.TransactionPath) { $createdTransactions.Add($install.Json.TransactionPath) }
        Assert-That ($install.ExitCode -eq 0) "can install the $owner ASI plugin with its bundled loader"
        $loaderOwners += $install.Json.TransactionPath
    }
    $gameLoader = Join-Path $gamePath 'dinput8.dll'
    Assert-That ((Get-Content -LiteralPath $gameLoader -Raw) -eq 'loader-first') 'second plugin keeps the loader already in use'
    $removeLoaderOwner = Invoke-Backend @('remove', '--game', $gamePath, '--transaction', $loaderOwners[0], '--json')
    Assert-That ($removeLoaderOwner.ExitCode -eq 0 -and (Get-Content -LiteralPath $gameLoader -Raw) -eq 'loader-first') 'removing the first plugin keeps the shared loader for the second'
    $history = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $partial = $history.Json | Where-Object TransactionPath -eq $loaderOwners[0]
    Assert-That ($partial.CanEnable -and $partial.SupportedActions -contains 'enable') 'a shared loader does not prevent restoring an uncovered plugin'
    $removeLastPlugin = Invoke-Backend @('remove', '--game', $gamePath, '--transaction', $loaderOwners[1], '--json')
    Assert-That ($removeLastPlugin.ExitCode -eq 0 -and -not (Test-Path -LiteralPath $gameLoader)) 'removing the last plugin restores the original absence of the loader'
    Remove-TestTransaction $loaderOwners[1]
    Remove-TestTransaction $loaderOwners[0]

    Write-FixtureFile (Join-Path $questionModPath 'CARS\QA\GEOMETRY.BIN') 'question fixture'
    Write-FixtureFile (Join-Path $questionModPath 'scripts\duplicate-questions.end') @'
combobox "Red" "Blue" "Select Option"
combobox "Classic" "Modern" "Select Option"
'@
    Write-FixtureFile (Join-Path $questionModPath 'scripts\requires-speedreflect.end') 'speedreflect'
    Write-FixtureFile (Join-Path $questionModPath 'scripts\vlt-one.nfsms') 'ui_control radiobutton PAINT RED "Red"'
    Write-FixtureFile (Join-Path $questionModPath 'scripts\vlt-two.nfsms') 'ui_control radiobutton PAINT BLUE "Blue"'
    $questionInspection = Invoke-Backend @('inspect', '--mod', $questionModPath, '--json')
    $duplicateQuestions = @($questionInspection.Json.Questions | Where-Object { $_.Prompt -eq 'Select Option' })
    $vltQuestions = @($questionInspection.Json.Questions | Where-Object { $_.Prompt -eq 'VLT option: PAINT' })
    Assert-That ($questionInspection.ExitCode -eq 0 -and $duplicateQuestions.Count -eq 2) 'inspect reports both questions with identical prompt text'
    Assert-That (-not [string]::IsNullOrWhiteSpace($duplicateQuestions[0].Id) -and
        $duplicateQuestions[0].Id -ne $duplicateQuestions[1].Id) 'identical prompts receive distinct stable IDs'
    Assert-That ($vltQuestions.Count -eq 1 -and $vltQuestions[0].Options.Count -eq 2) 'VLT choices from multiple files become one question with merged options'
    $questionInspectionAgain = Invoke-Backend @('inspect', '--mod', $questionModPath, '--json')
    $idsAgain = @($questionInspectionAgain.Json.Questions | Where-Object { $_.Prompt -eq 'Select Option' } | ForEach-Object { $_.Id })
    Assert-That (($idsAgain -join ',') -eq (($duplicateQuestions | ForEach-Object { $_.Id }) -join ',')) 'question IDs remain stable across repeat inspection'
    $vltAgain = @($questionInspectionAgain.Json.Questions | Where-Object { $_.Prompt -eq 'VLT option: PAINT' })
    Assert-That ($vltAgain.Count -eq 1 -and $vltAgain[0].Id -eq $vltQuestions[0].Id) 'VLT group IDs remain stable across repeat inspection'

    $missingVltIssue = 'VltEd is required by this package but was not found. The game was not changed.'
    $components = Invoke-Backend @('components', '--game', $gamePath, '--json')
    Assert-That ($components.ExitCode -eq 0 -and $components.Json.Binary -is [bool] -and
        $components.Json.VltEd -eq $false) 'component inventory identifies the available Binary runtime and missing VltEd'
    # A clean checkout lacks the optional development copy of Binary.
    $binaryIssue = if ($components.Json.Binary) {
        'This Binary script requires SpeedReflect.asi, but the helper was not found. The game was not changed.'
    } else {
        'Binary is required by this package but was not found. The game was not changed.'
    }
    $stagePlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $questionModPath, '--json')
    Assert-That ($stagePlan.ExitCode -eq 2 -and $stagePlan.Json.Blocked -and
        @($stagePlan.Json.Conflicts) -contains $missingVltIssue -and
        @($stagePlan.Json.Conflicts) -contains $binaryIssue) 'plan blocks before mutation and reports the missing tool for each stage'
    $stageTarget = Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN'
    Assert-That (-not (Test-Path -LiteralPath $stageTarget)) 'blocked preflight leaves the game fixture unchanged'

    $guidedStageInstall = Invoke-Backend @('install', '--game', $gamePath, '--mod', $questionModPath, '--apply', '--guided', '--json')
    Assert-That ($guidedStageInstall.ExitCode -eq 2 -and -not $guidedStageInstall.Json.Success -and
        @($guidedStageInstall.Json.Errors) -contains $missingVltIssue -and
        @($guidedStageInstall.Json.Errors) -contains $binaryIssue) 'guided install returns the same missing-tool preflight reasons as plan'
    Assert-That ([string]::IsNullOrWhiteSpace([string]$guidedStageInstall.Json.TransactionPath) -and
        -not (Test-Path -LiteralPath $stageTarget)) 'guided preflight blocks before creating a transaction or writing assets'
    $stageModsAfter = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    Assert-That ($stageModsAfter.ExitCode -eq 0 -and @($stageModsAfter.Json).Count -eq 0) 'blocked guided install creates no managed-mod record'

    $fixtureSpeedPath = Join-Path $gamePath 'speed.exe'
    $originalSpeedMarker = [IO.File]::ReadAllBytes($fixtureSpeedPath)
    $fakeSpeedProcess = $null
    Get-ChildItem -LiteralPath $fakeSpeedDirectory -File | Copy-Item -Destination $gamePath -Force
    try {
        $fakeSpeedProcess = Start-Process -FilePath $fixtureSpeedPath -WindowStyle Hidden -PassThru
        Start-Sleep -Milliseconds 350
        $fakeSpeedProcess.Refresh()
        Assert-That (-not $fakeSpeedProcess.HasExited) 'disposable speed.exe process fixture is running for the shared plan/install gate'
        $recognizedSpeedProcess = Get-Process -Name speed -ErrorAction SilentlyContinue |
            Where-Object { $_.Id -eq $fakeSpeedProcess.Id } | Select-Object -First 1
        Assert-That ($null -ne $recognizedSpeedProcess) "Windows exposes the synthetic game as process speed.exe (actual: $($fakeSpeedProcess.ProcessName), $($fakeSpeedProcess.Path))"

        $runningGamePlan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $modPath, '--replace', '--json')
        $runningGameIssue = @($runningGamePlan.Json.Conflicts | Where-Object { $_ -match 'Игра уже запущена \(speed\.exe, PID \d+\)' }) | Select-Object -First 1
        Assert-That ($runningGamePlan.ExitCode -eq 2 -and $null -ne $runningGameIssue) 'plan blocks while this game process is open'

        $runningGameInstall = Invoke-Backend @('install', '--game', $gamePath, '--mod', $modPath, '--apply', '--replace', '--json')
        Assert-That ($runningGameInstall.ExitCode -eq 2 -and -not $runningGameInstall.Json.Success -and
            @($runningGameInstall.Json.Errors) -contains [string]$runningGameIssue) 'install rechecks and returns the same game-running preflight reason as plan'
        Assert-That ([string]::IsNullOrWhiteSpace([string]$runningGameInstall.Json.TransactionPath)) 'running-game install creates no transaction'
        Assert-That (-not (Test-Path -LiteralPath (Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN'))) 'running-game install preflight writes no game asset'
        Assert-That ((Get-Content -LiteralPath (Join-Path $gamePath 'LANGUAGES\English.bin') -Raw) -eq 'game-language-v0') 'running-game install leaves an existing game file unchanged'
        $runningGameMods = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        Assert-That ($runningGameMods.ExitCode -eq 0 -and @($runningGameMods.Json).Count -eq 0) 'running-game install creates no managed-mod record'
        $secondGame = Join-Path $testRoot 'other-game'
        Write-FixtureFile (Join-Path $secondGame 'speed.exe') 'second game marker'
        $sharedSaves = Invoke-Backend @('backup-saves', '--game', $secondGame, '--json')
        Assert-That ($sharedSaves.ExitCode -eq 2 -and $sharedSaves.Json.Error -eq 'game-running') 'shared saves are blocked while a different copy of the game is running'
    }
    finally {
        if ($null -ne $fakeSpeedProcess) {
            try { if (-not $fakeSpeedProcess.HasExited) { $fakeSpeedProcess.Kill($true); $fakeSpeedProcess.WaitForExit() } } catch { }
        }
        [IO.File]::WriteAllBytes($fixtureSpeedPath, $originalSpeedMarker)
        foreach ($sidecar in @('speed.dll', 'speed.deps.json', 'speed.runtimeconfig.json', 'speed.pdb')) {
            $sidecarPath = Join-Path $gamePath $sidecar
            if (Test-Path -LiteralPath $sidecarPath) { Remove-Item -LiteralPath $sidecarPath -Force }
        }
    }

    $savePath = Join-Path $env:MWMM_QA_SAVES_ROOT 'Documents\NFS Most Wanted\PLAYER\PLAYER'
    Write-FixtureFile $savePath 'first progress'
    $locked = [IO.File]::Open($savePath, 'Open', 'ReadWrite', 'None')
    try {
        $refusal = Invoke-Backend @('install', '--game', $gamePath, '--mod', $modPath, '--apply', '--replace', '--json')
        Assert-That ($refusal.ExitCode -ne 0 -and @($refusal.Json.Errors) -match 'back up game saves' -and
            !(Test-Path -LiteralPath (Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN'))) 'unreadable progress blocks installation before the first game write'
    } finally { $locked.Dispose() }
    $install = Invoke-Backend @('install', '--game', $gamePath, '--mod', $modPath, '--apply', '--replace', '--json')
    Assert-That ($install.ExitCode -eq 0 -and $install.Json.Success) 'fixture mod installs into a disposable game folder'
    Assert-That ($install.Json.TransactionState -eq 'installed') 'non-guided install JSON reports the confirmed transaction state'
    $beforeInstall = Invoke-Backend @('saves', '--game', $gamePath, '--json')
    Assert-That ($beforeInstall.Json.Backups.Count -eq 1 -and $beforeInstall.Json.Backups[0].Reason -eq 'install' -and
        $beforeInstall.Json.Backups[0].Valid) 'install preserves current profiles independently of the mod journal'
    $firstTransaction = [string]$install.Json.TransactionPath
    $createdTransactions.Add($firstTransaction)
    Assert-That ((Get-Content -LiteralPath (Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN') -Raw) -eq 'mod-v1') 'initial asset is written'

    $upgradeUnknownMod = Invoke-Backend @('upgrade', '--game', $gamePath, '--mod', $questionModPath, '--apply', '--guided', '--json')
    Assert-That ($upgradeUnknownMod.ExitCode -eq 2 -and -not $upgradeUnknownMod.Json.Success -and
        @($upgradeUnknownMod.Json.Errors) -match 'upgrade found no active installation') 'upgrade --json keeps a structured error when no matching installation exists'

    $readyUpgradePreview = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $modPath, '--replace', '--json')
    Assert-That ($readyUpgradePreview.ExitCode -eq 0 -and $readyUpgradePreview.Json.RequiresExplicitUpgrade -and
        -not $readyUpgradePreview.Json.Blocked) 'plan previews a safe explicit upgrade without treating the current install as a conflict'

    $upgradeSpeedPath = Join-Path $gamePath 'speed.exe'
    $upgradeSpeedMarker = [IO.File]::ReadAllBytes($upgradeSpeedPath)
    $upgradeSpeedProcess = $null
    $installedAsset = Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN'
    Get-ChildItem -LiteralPath $fakeSpeedDirectory -File | Copy-Item -Destination $gamePath -Force
    try {
        $upgradeSpeedProcess = Start-Process -FilePath $upgradeSpeedPath -WindowStyle Hidden -PassThru
        Start-Sleep -Milliseconds 350
        $upgradeSpeedProcess.Refresh()
        Assert-That (-not $upgradeSpeedProcess.HasExited) 'disposable speed.exe process fixture is running for upgrade'
        $modsBeforeRunningGameUpgrade = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        $inventoryBeforeRunningGameUpgrade = @($modsBeforeRunningGameUpgrade.Json | ForEach-Object { $_.TransactionPath } | Sort-Object) -join ','
        $blockedRunningUpgrade = Invoke-Backend @('upgrade', '--game', $gamePath, '--mod', $modPath, '--apply', '--replace', '--json')
        Assert-That ($blockedRunningUpgrade.ExitCode -eq 2 -and -not $blockedRunningUpgrade.Json.Success -and
            @($blockedRunningUpgrade.Json.Errors | Where-Object { $_ -match 'Игра уже запущена \(speed\.exe, PID \d+\)' }).Count -gt 0) 'upgrade refuses a running game before removing the current version'
        Assert-That ($blockedRunningUpgrade.Json.TransactionPath -eq $firstTransaction -and
            (Read-Transaction $firstTransaction).State -eq 'installed' -and
            (Get-Content -LiteralPath (Join-Path $firstTransaction 'mod.json') -Raw | ConvertFrom-Json).State -eq 'installed') 'running-game upgrade creates no replacement and leaves both installed states unchanged'
        Assert-That ((Get-Content -LiteralPath $installedAsset -Raw) -eq 'mod-v1' -and
            (Get-Content -LiteralPath (Join-Path $gamePath 'LANGUAGES\English.bin') -Raw) -eq 'mod-language-v1') 'running-game upgrade leaves all tracked files unchanged'
        $modsAfterRunningGameUpgrade = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        $inventoryAfterRunningGameUpgrade = @($modsAfterRunningGameUpgrade.Json | ForEach-Object { $_.TransactionPath } | Sort-Object) -join ','
        Assert-That ($modsAfterRunningGameUpgrade.ExitCode -eq 0 -and
            $inventoryAfterRunningGameUpgrade -eq $inventoryBeforeRunningGameUpgrade) 'running-game upgrade leaves the managed-mod inventory unchanged'
    }
    finally {
        if ($null -ne $upgradeSpeedProcess) {
            try { if (-not $upgradeSpeedProcess.HasExited) { $upgradeSpeedProcess.Kill($true); $upgradeSpeedProcess.WaitForExit() } } catch { }
        }
        [IO.File]::WriteAllBytes($upgradeSpeedPath, $upgradeSpeedMarker)
        foreach ($sidecar in @('speed.dll', 'speed.deps.json', 'speed.runtimeconfig.json', 'speed.pdb')) {
            $sidecarPath = Join-Path $gamePath $sidecar
            if (Test-Path -LiteralPath $sidecarPath) { Remove-Item -LiteralPath $sidecarPath -Force }
        }
    }

    $upgradeVltScript = Join-Path $modPath 'scripts\qa-upgrade.nfsms'
    Write-FixtureFile $upgradeVltScript 'ui_control radiobutton QA VALUE "Preflight check"'
    try {
        $blockedUpgradePreview = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $modPath, '--replace', '--json')
        Assert-That ($blockedUpgradePreview.ExitCode -eq 2 -and $blockedUpgradePreview.Json.RequiresExplicitUpgrade -and
            $blockedUpgradePreview.Json.Blocked -and @($blockedUpgradePreview.Json.Conflicts) -contains $missingVltIssue -and
            -not (@($blockedUpgradePreview.Json.Conflicts) -match 'An active installation of this mod already exists')) 'upgrade preview exposes the actual stage-tool blocker instead of masking it as an existing install'
        $modsBeforeBlockedUpgrade = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        $transactionStateBeforeBlockedUpgrade = Read-Transaction $firstTransaction
        $modStateBeforeBlockedUpgrade = Get-Content -LiteralPath (Join-Path $firstTransaction 'mod.json') -Raw | ConvertFrom-Json
        $blockedUpgrade = Invoke-Backend @('upgrade', '--game', $gamePath, '--mod', $modPath, '--apply', '--replace', '--guided', '--json')
        $stillInstalled = Read-Transaction $firstTransaction
        Assert-That ($blockedUpgrade.ExitCode -eq 2 -and -not $blockedUpgrade.Json.Success -and
            @($blockedUpgrade.Json.Errors) -contains $missingVltIssue) 'upgrade uses the same missing-tool preflight before removing the current version'
        Assert-That ($blockedUpgrade.Json.TransactionPath -eq $firstTransaction -and
            $stillInstalled.State -eq $transactionStateBeforeBlockedUpgrade.State -and
            (Get-Content -LiteralPath (Join-Path $firstTransaction 'mod.json') -Raw | ConvertFrom-Json).State -eq $modStateBeforeBlockedUpgrade.State) 'blocked upgrade creates no replacement transaction or lifecycle change'
        $modsAfterBlockedUpgrade = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        Assert-That ($modsAfterBlockedUpgrade.ExitCode -eq 0 -and
            @($modsAfterBlockedUpgrade.Json | ForEach-Object { $_.TransactionPath } | Sort-Object) -join ',' -eq
            (@($modsBeforeBlockedUpgrade.Json | ForEach-Object { $_.TransactionPath } | Sort-Object) -join ',')) 'blocked upgrade leaves the transaction inventory unchanged'
        Assert-That ($stillInstalled.State -eq 'installed' -and
            (Get-Content -LiteralPath (Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN') -Raw) -eq 'mod-v1') 'blocked upgrade preserves the active transaction and game asset'
    }
    finally {
        if (Test-Path -LiteralPath $upgradeVltScript) { Remove-Item -LiteralPath $upgradeVltScript -Force }
    }

    $installedAsset = Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN'
    $interruptedBackupRoot = Join-Path $firstTransaction "state-change-backup-qa-$runId"
    $interruptedBackup = Join-Path $interruptedBackupRoot 'CARS\QA\GEOMETRY.BIN'
    Write-FixtureFile $interruptedBackup (Get-Content -LiteralPath $installedAsset -Raw)
    $originalHash = (Get-FileHash -LiteralPath $interruptedBackup -Algorithm SHA256).Hash
    $interruptedJournal = [ordered]@{
        GamePath = [IO.Path]::GetFullPath($gamePath)
        TransactionPath = [IO.Path]::GetFullPath($firstTransaction)
        OriginalState = 'installed'
        TargetState = 'rolledback'
        BackupRoot = [IO.Path]::GetFullPath($interruptedBackupRoot)
        Phase = 'applying'
        Snapshots = @(@{
            Target = 'CARS\QA\GEOMETRY.BIN'
            Existed = $true
            BackupFile = [IO.Path]::GetFullPath($interruptedBackup)
            BeforeSha256 = $originalHash
            DesiredSha256 = ''
        })
    }
    Write-TestJournal (Join-Path $firstTransaction 'state-change.json') $interruptedJournal
    [IO.File]::Delete($installedAsset)
    $interruptedTransaction = Read-Transaction $firstTransaction
    $interruptedTransaction.State = 'rolledback'
    Write-TestJournal (Join-Path $firstTransaction 'transaction.json') $interruptedTransaction
    $interruptedMod = Get-Content -LiteralPath (Join-Path $firstTransaction 'mod.json') -Raw | ConvertFrom-Json
    $interruptedMod.State = 'rolledback'
    Write-TestJournal (Join-Path $firstTransaction 'mod.json') $interruptedMod

    $recoveredStateChange = Invoke-Backend @('recover', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($recoveredStateChange.ExitCode -eq 0 -and $recoveredStateChange.Json.results[0].Success) 'recovery completes an interrupted state transition'
    Assert-That ((Read-Transaction $firstTransaction).State -eq 'installed') 'crash recovery restores the original transaction lifecycle state'
    Assert-That ((Get-Content -LiteralPath (Join-Path $firstTransaction 'mod.json') -Raw | ConvertFrom-Json).State -eq 'installed') 'crash recovery restores the original managed-mod state'
    Assert-That ((Get-Content -LiteralPath $installedAsset -Raw) -eq 'mod-v1') 'crash recovery restores the original game file bytes'
    $pausedLanguageState = Get-Content -LiteralPath (Join-Path $gamePath 'LANGUAGES\English.bin') -Raw
    Assert-That ($pausedLanguageState -eq 'mod-language-v1') 'crash recovery leaves the installed language asset intact'

    $stateJournalPath = Join-Path $firstTransaction 'state-change.json'
    $interruptedJournal.Phase = 'committed'
    Write-TestJournal $stateJournalPath $interruptedJournal
    $cleanupCommitted = Invoke-Backend @('recover', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($cleanupCommitted.ExitCode -eq 0 -and !(Test-Path -LiteralPath $stateJournalPath) -and
        (Read-Transaction $firstTransaction).State -eq 'installed' -and
        (Get-Content -LiteralPath $installedAsset -Raw) -eq 'mod-v1') 'committed journal cleanup preserves installed files after its backup directory was removed'

    $interruptedJournal.Phase = 'applying'
    Write-TestJournal $stateJournalPath $interruptedJournal
    try {
        $missingStateBackup = Invoke-Backend @('recover', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
        Assert-That ($missingStateBackup.ExitCode -ne 0 -and (Test-Path -LiteralPath $stateJournalPath) -and
            (Read-Transaction $firstTransaction).State -eq 'installed' -and
            (Get-Content -LiteralPath $installedAsset -Raw) -eq 'mod-v1') 'incomplete state change without its backup reports an error and preserves the mod'
    }
    finally {
        [IO.File]::Delete($stateJournalPath)
    }

    $pausedTransaction = Read-Transaction $firstTransaction
    $pausedTransaction.State = 'awaiting-profile-save'
    Write-TestJournal (Join-Path $firstTransaction 'transaction.json') $pausedTransaction
    $pausedMod = Get-Content -LiteralPath (Join-Path $firstTransaction 'mod.json') -Raw | ConvertFrom-Json
    $pausedMod.State = 'awaiting-profile-save'
    $pausedMod.InstallMode = 'guided'
    Write-TestJournal (Join-Path $firstTransaction 'mod.json') $pausedMod

    $guidedBackup = Join-Path $firstTransaction 'database-backup'
    $languageTarget = 'LANGUAGES\English.bin'
    $languageBaseline = Join-Path $guidedBackup $languageTarget
    Write-FixtureFile $languageBaseline 'game-language-v0'
    $languageInstalled = Join-Path $gamePath $languageTarget
    Write-FixtureFile $languageInstalled 'guided-language-v2'
    $snapshot = [ordered]@{
        GamePath = $gamePath
        BackupPath = $guidedBackup
        Files = @(@{
            Target = $languageTarget
            BeforeSha256 = (Get-FileHash -LiteralPath $languageBaseline).Hash
            AfterSha256 = (Get-FileHash -LiteralPath $languageInstalled).Hash
            ExistedBefore = $true
        })
    }
    Write-TestJournal (Join-Path $firstTransaction 'guided-database.json') $snapshot
    $intermediateBackup = Join-Path $pausedTransaction.BackupPath $languageTarget
    Write-FixtureFile $intermediateBackup 'binary-language-v1'
    $pausedTransaction.Files | Where-Object Target -eq $languageTarget | ForEach-Object {
        $_.BeforeSha256 = (Get-FileHash -LiteralPath $intermediateBackup).Hash
        $_.AfterSha256 = $snapshot.Files[0].AfterSha256
    }
    Write-TestJournal (Join-Path $firstTransaction 'transaction.json') $pausedTransaction

    $pausedAssetBytes = [IO.File]::ReadAllBytes($installedAsset)
    try {
        Write-FixtureFile $installedAsset 'qa-external-change-during-profile-save'
        $pausedDriftMods = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        $pausedDriftRow = @($pausedDriftMods.Json | Where-Object { $_.TransactionPath -eq $firstTransaction }) | Select-Object -First 1
        Assert-That ($pausedDriftMods.ExitCode -eq 0 -and $null -ne $pausedDriftRow -and
            $pausedDriftRow.Health -eq 'drifted' -and $pausedDriftRow.SupportedActions.Count -eq 0) 'profile-save pause detects drift and blocks Continue/rollback'
    }
    finally {
        [IO.File]::WriteAllBytes($installedAsset, $pausedAssetBytes)
    }

    $pausedMods = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $pausedRow = @($pausedMods.Json | Where-Object { $_.TransactionPath -eq $firstTransaction }) | Select-Object -First 1
    Assert-That ($pausedMods.ExitCode -eq 0 -and $null -ne $pausedRow -and
        $pausedRow.Health -eq 'healthy' -and @($pausedRow.SupportedActions) -contains 'continue' -and
        @($pausedRow.SupportedActions) -contains 'recover' -and
        -not (@($pausedRow.SupportedActions) -contains 'remove')) 'awaiting-profile-save advertises the actual recover command for rollback'

    $cancelledBeforeResume = Join-Path $testRoot 'cancel-before-resume.signal'
    Write-FixtureFile $cancelledBeforeResume 'cancel'
    $cancelledResume = Invoke-Backend @('resume', '--game', $gamePath, '--transaction', $firstTransaction,
        '--cancel-file', $cancelledBeforeResume, '--json')
    Assert-That ($cancelledResume.ExitCode -eq 10 -and $cancelledResume.Json.AwaitingProfileSave -and
        (Read-Transaction $firstTransaction).State -eq 'awaiting-profile-save' -and
        (Get-Content -LiteralPath $languageInstalled -Raw) -eq 'guided-language-v2') 'cancellation before the continuation starts preserves the first stage'

    $fixtureSpeedPath = Join-Path $gamePath 'speed.exe'
    $originalSpeedMarker = [IO.File]::ReadAllBytes($fixtureSpeedPath)
    $fakeSpeedProcess = $null
    Get-ChildItem -LiteralPath $fakeSpeedDirectory -File | Copy-Item -Destination $gamePath -Force
    try {
        $fakeSpeedProcess = Start-Process -FilePath $fixtureSpeedPath -WindowStyle Hidden -PassThru
        Start-Sleep -Milliseconds 350
        $fakeSpeedProcess.Refresh()
        Assert-That (-not $fakeSpeedProcess.HasExited) 'disposable speed.exe process fixture is running'

        $assetBeforeBlockedResume = [IO.File]::ReadAllBytes($installedAsset)
        $blockedResumeWithGameOpen = Invoke-Backend @('resume', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
        $gameOpenReason = @($blockedResumeWithGameOpen.Json.Errors | Where-Object { $_ -match 'Игра уже запущена \(speed\.exe, PID \d+\)' }).Count -gt 0
        Assert-That ($blockedResumeWithGameOpen.ExitCode -eq 10 -and $gameOpenReason -and
            $blockedResumeWithGameOpen.Json.AwaitingProfileSave) 'resume refuses a running game with a clear preflight reason and keeps the continuation available'
        Assert-That ((Read-Transaction $firstTransaction).State -eq 'awaiting-profile-save' -and
            (Get-Content -LiteralPath (Join-Path $firstTransaction 'mod.json') -Raw | ConvertFrom-Json).State -eq 'awaiting-profile-save') 'blocked resume does not roll back either transaction state'
        $assetBeforeBlockedResumeHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($assetBeforeBlockedResume))
        $assetAfterBlockedResumeHash = (Get-FileHash -LiteralPath $installedAsset -Algorithm SHA256).Hash
        Assert-That ($assetAfterBlockedResumeHash -eq $assetBeforeBlockedResumeHash) 'blocked resume leaves installed game-file bytes unchanged'
    }
    finally {
        if ($null -ne $fakeSpeedProcess) {
            try { if (-not $fakeSpeedProcess.HasExited) { $fakeSpeedProcess.Kill($true); $fakeSpeedProcess.WaitForExit() } } catch { }
        }
        [IO.File]::WriteAllBytes($fixtureSpeedPath, $originalSpeedMarker)
        foreach ($sidecar in @('speed.dll', 'speed.deps.json', 'speed.runtimeconfig.json', 'speed.pdb')) {
            $sidecarPath = Join-Path $gamePath $sidecar
            if (Test-Path -LiteralPath $sidecarPath) { Remove-Item -LiteralPath $sidecarPath -Force }
        }
    }

    [void](New-Item -ItemType Directory -Path (Join-Path $pendingFixturePath 'backup') -Force)
    $now = [DateTimeOffset]::UtcNow.ToString('O')
    $pendingRecord = [ordered]@{
        FormatVersion = '2'
        Id = "qa-preparing-$runId"
        GamePath = [IO.Path]::GetFullPath($gamePath)
        BackupPath = [IO.Path]::GetFullPath((Join-Path $pendingFixturePath 'backup'))
        CreatedUtc = $now
        UpdatedUtc = $now
        State = 'preparing'
        Files = @()
        CreatedDirectories = @()
    }
    [IO.File]::WriteAllText((Join-Path $pendingFixturePath 'game.path'), ([IO.Path]::GetFullPath($gamePath) + [Environment]::NewLine))
    Write-TestJournal (Join-Path $pendingFixturePath 'transaction.json') $pendingRecord

    $blockedResume = Invoke-Backend @('resume', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($blockedResume.ExitCode -ne 0 -and $blockedResume.Json.TransactionPath -eq $firstTransaction) 'blocked continuation preserves the original transaction path'
    Assert-That ($blockedResume.Json.TransactionState -eq 'awaiting-profile-save') 'blocked continuation reports the still-pending profile-save state'

    $txFile = Join-Path $firstTransaction 'transaction.json'
    $pausedTransaction.State = 'installed'
    Write-TestJournal $txFile $pausedTransaction
    $interruptedFinalization = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $interruptedRow = $interruptedFinalization.Json | Where-Object TransactionPath -eq $firstTransaction
    Assert-That ($interruptedRow.Health -eq 'damaged' -and @($interruptedRow.SupportedActions) -contains 'recover') 'mods offers recovery for mismatched finalization left by an older build'

    $pausedTransaction.State = 'writing-vlt-staging'
    Write-TestJournal $txFile $pausedTransaction
    $snapshot.Files[0].AfterSha256 = (Get-FileHash -LiteralPath $intermediateBackup).Hash
    Write-TestJournal (Join-Path $firstTransaction 'guided-database.json') $snapshot

    $pausedRecovery = Invoke-Backend @('recover', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($pausedRecovery.ExitCode -eq 0 -and $pausedRecovery.Json.results[0].Success) 'recover accepts the journaled VLT write after an interrupted continuation'
    Assert-That ((Read-Transaction $firstTransaction).State -eq 'rolledback') 'paused recovery marks the transaction rolled back'
    Assert-That ((Get-Content -LiteralPath (Join-Path $firstTransaction 'mod.json') -Raw | ConvertFrom-Json).State -eq 'rolledback') 'paused recovery synchronizes mod.json for Forget'
    Assert-That (-not (Test-Path -LiteralPath $installedAsset)) 'paused recovery restores the pre-install game state'
    Assert-That ((Get-Content -LiteralPath (Join-Path $gamePath 'LANGUAGES\English.bin') -Raw) -eq 'game-language-v0') 'paused recovery restores the original language file'
    $pausedForget = Invoke-Backend @('forget', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($pausedForget.ExitCode -eq 0 -and -not (Test-Path -LiteralPath $firstTransaction)) 'a successfully recovered paused mod can be forgotten'

    $fullPendingPath = [IO.Path]::GetFullPath($pendingFixturePath)
    $transactionsPrefix = [IO.Path]::GetFullPath($transactionsRoot).TrimEnd([char][IO.Path]::DirectorySeparatorChar, [char][IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if ($fullPendingPath.StartsWith($transactionsPrefix, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $fullPendingPath) -eq "qa-preparing-$runId") {
        Remove-Item -LiteralPath $fullPendingPath -Recurse -Force
    }

    $crashed = Invoke-Backend @('install', '--game', $gamePath, '--mod', $modPath, '--apply', '--replace', '--json')
    Assert-That ($crashed.ExitCode -eq 0) 'fixture installs before simulating the interrupted Binary writer'
    $crashedPath = [string]$crashed.Json.TransactionPath
    $createdTransactions.Add($crashedPath)
    $crashedRecord = Read-Transaction $crashedPath
    $crashedRecord.State = 'resuming-binary'
    Write-TestJournal (Join-Path $crashedPath 'transaction.json') $crashedRecord
    $crashedMod = Get-Content -LiteralPath (Join-Path $crashedPath 'mod.json') -Raw | ConvertFrom-Json
    $crashedMod.State = 'awaiting-profile-save'
    Write-TestJournal (Join-Path $crashedPath 'mod.json') $crashedMod
    $crashedBackupRoot = Join-Path $crashedPath 'database-backup'
    $crashedBackup = Join-Path $crashedBackupRoot $languageTarget
    Write-FixtureFile $crashedBackup 'game-language-v0'
    $crashedSnapshot = [ordered]@{
        GamePath = $gamePath
        BackupPath = $crashedBackupRoot
        BinaryWriteInProgress = $true
        Files = @(@{
            Target = $languageTarget
            BeforeSha256 = (Get-FileHash -LiteralPath $crashedBackup).Hash
            AfterSha256 = (Get-FileHash -LiteralPath $languageInstalled).Hash
            ExistedBefore = $true
        })
    }
    Write-TestJournal (Join-Path $crashedPath 'guided-database.json') $crashedSnapshot
    Write-FixtureFile $languageInstalled 'binary-continuation-v2'
    $binaryRecovery = Invoke-Backend @('recover', '--game', $gamePath, '--transaction', $crashedPath, '--json')
    Assert-That ($binaryRecovery.ExitCode -eq 0 -and (Read-Transaction $crashedPath).State -eq 'rolledback' -and
        (Get-Content -LiteralPath $languageInstalled -Raw) -eq 'game-language-v0') 'recover restores the original after Binary stopped during continuation'
    Remove-TestTransaction $crashedPath

    $reinstall = Invoke-Backend @('install', '--game', $gamePath, '--mod', $modPath, '--apply', '--replace', '--json')
    Assert-That ($reinstall.ExitCode -eq 0 -and $reinstall.Json.Success) 'fixture mod can be installed again after forgetting recovered history'
    $firstTransaction = [string]$reinstall.Json.TransactionPath
    $createdTransactions.Add($firstTransaction)

    $installedAsset = Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN'
    $healthyMods = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $healthyRow = @($healthyMods.Json | Where-Object { $_.TransactionPath -eq $firstTransaction }) | Select-Object -First 1
    Assert-That ($healthyMods.ExitCode -eq 0 -and $null -ne $healthyRow -and
        $healthyRow.Health -eq 'healthy' -and @($healthyRow.SupportedActions) -contains 'disable' -and
        @($healthyRow.SupportedActions) -contains 'remove') 'mods returns typed healthy status and supported actions for a clean install'

    $originalAssetBytes = [IO.File]::ReadAllBytes($installedAsset)
    try {
        Write-FixtureFile $installedAsset 'qa-external-change'
        $driftedMods = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        $driftedRow = @($driftedMods.Json | Where-Object { $_.TransactionPath -eq $firstTransaction }) | Select-Object -First 1
        Assert-That ($driftedMods.ExitCode -eq 0 -and $null -ne $driftedRow -and
            $driftedRow.Health -eq 'drifted' -and $driftedRow.HealthReasons -contains 'file-changed' -and
            $driftedRow.SupportedActions.Count -eq 0) 'mods reports drift separately and offers no file-changing actions'

        [IO.File]::Delete($installedAsset)
        $missingMods = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        $missingRow = @($missingMods.Json | Where-Object { $_.TransactionPath -eq $firstTransaction }) | Select-Object -First 1
        Assert-That ($missingMods.ExitCode -eq 0 -and $null -ne $missingRow -and
            $missingRow.Health -eq 'drifted' -and $missingRow.HealthReasons -contains 'file-missing' -and
            $missingRow.SupportedActions.Count -eq 0) 'mods reports a missing installed file and keeps all writers disabled'
    }
    finally {
        [IO.File]::WriteAllBytes($installedAsset, $originalAssetBytes)
    }

    $disableForDrift = Invoke-Backend @('disable', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($disableForDrift.ExitCode -eq 0 -and $disableForDrift.Json.Success) 'fixture mod disables before disabled-state drift check'
    Write-FixtureFile $installedAsset 'qa-unexpected-file-while-disabled'
    $disabledDriftMods = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $disabledDriftRow = @($disabledDriftMods.Json | Where-Object { $_.TransactionPath -eq $firstTransaction }) | Select-Object -First 1
    Assert-That ($disabledDriftMods.ExitCode -eq 0 -and $null -ne $disabledDriftRow -and
        $disabledDriftRow.Health -eq 'drifted' -and -not $disabledDriftRow.CanEnable -and
        $disabledDriftRow.SupportedActions.Count -eq 0) 'disabled-state drift is detected and does not offer Enable'
    [IO.File]::Delete($installedAsset)
    $enableAfterDriftRepair = Invoke-Backend @('enable', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($enableAfterDriftRepair.ExitCode -eq 0 -and $enableAfterDriftRepair.Json.Success) 'fixture re-enables after restoring the expected disabled state'

    $transactionFilePath = Join-Path $firstTransaction 'transaction.json'
    $originalTransactionBytes = [IO.File]::ReadAllBytes($transactionFilePath)
    try {
        Write-TestJournal $transactionFilePath ([Text.Encoding]::UTF8.GetBytes('{ deliberately unreadable transaction'))
        $unreadableMods = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        $unreadableRow = @($unreadableMods.Json | Where-Object { $_.TransactionPath -eq $firstTransaction }) | Select-Object -First 1
        Assert-That ($unreadableMods.ExitCode -eq 0 -and $null -ne $unreadableRow -and
            $unreadableRow.Health -eq 'unreadable' -and $unreadableRow.SupportedActions.Count -eq 0) 'unreadable transaction is reported without exposing unsafe actions'
    }
    finally {
        Write-TestJournal $transactionFilePath $originalTransactionBytes
    }

    $remove = Invoke-Backend @('remove', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($remove.ExitCode -eq 0 -and $remove.Json.Success) 'fixture mod rolls back successfully'
    Assert-That (-not (Test-Path -LiteralPath (Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN'))) 'rollback removes an asset that did not exist before install'

    $staleTransaction = Read-Transaction $firstTransaction
    $staleTransaction.State = 'installed'
    Write-TestJournal (Join-Path $firstTransaction 'transaction.json') $staleTransaction
    $stateRepair = Invoke-Backend @('recover', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($stateRepair.ExitCode -eq 0 -and $stateRepair.Json.results[0].Success) 'recover repairs a legacy rolled-back mod.json versus installed transaction.json mismatch'
    Assert-That ((Read-Transaction $firstTransaction).State -eq 'rolledback') 'state repair synchronizes transaction.json without touching the rolled-back files'

    $afterFile = Join-Path $firstTransaction 'after\CARS\QA\GEOMETRY.BIN'
    Remove-Item -LiteralPath $afterFile -Force
    $modsWithMissingAfter = Invoke-Backend @('mods', '--game', $gamePath, '--json')
    $rolledBackRow = @($modsWithMissingAfter.Json | Where-Object { $_.TransactionPath -eq $firstTransaction }) | Select-Object -First 1
    Assert-That ($modsWithMissingAfter.ExitCode -eq 0 -and $null -ne $rolledBackRow -and -not $rolledBackRow.CanEnable) 'mods report hides Enable when the saved after-state is missing'
    Assert-That ($rolledBackRow.Status -eq 'включение недоступно' -and $rolledBackRow.EnableIssues.Count -gt 0) 'mods report explains why the saved after-state cannot be enabled'
    Write-FixtureFile $afterFile 'mod-v1'

    $enable = Invoke-Backend @('enable', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
    Assert-That ($enable.ExitCode -eq 0 -and $enable.Json.Success) 'rolled-back managed mod can be re-enabled'
    $firstRecord = Read-Transaction $firstTransaction
    $firstMod = Get-Content -LiteralPath (Join-Path $firstTransaction 'mod.json') -Raw | ConvertFrom-Json
    Assert-That ($firstRecord.State -eq 'installed' -and $firstMod.State -eq 'installed') 're-enable keeps transaction.json and mod.json states aligned'
    Assert-That ((Get-Content -LiteralPath (Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN') -Raw) -eq 'mod-v1') 're-enable restores the saved mod asset, not the pre-install baseline'

    Write-FixtureFile $assetPath 'mod-v2'
    $languageAsset = 'LANGUAGES\English.bin'
    $languageGamePath = Join-Path $gamePath $languageAsset
    $languageSourcePath = Join-Path $modPath $languageAsset
    Write-FixtureFile $languageSourcePath 'mod-language-v2'
    $databaseBackupRoot = Join-Path $firstTransaction 'database-backup'
    $databaseBackupFile = Join-Path $databaseBackupRoot $languageAsset
    Write-FixtureFile $databaseBackupFile 'game-language-v0'
    $languageBaselineHash = (Get-FileHash -LiteralPath $databaseBackupFile -Algorithm SHA256).Hash
    $languageInstalledHash = (Get-FileHash -LiteralPath $languageGamePath -Algorithm SHA256).Hash
    $databaseSnapshot = [ordered]@{
        GamePath = [IO.Path]::GetFullPath($gamePath)
        BackupPath = [IO.Path]::GetFullPath($databaseBackupRoot)
        Files = @(@{
            Target = $languageAsset
            BeforeSha256 = $languageBaselineHash
            AfterSha256 = $languageInstalledHash
            ExistedBefore = $true
        })
    }
    Write-TestJournal (Join-Path $firstTransaction 'guided-database.json') $databaseSnapshot
    $transactionWithSnapshot = Read-Transaction $firstTransaction
    $transactionWithSnapshot.Files = @($transactionWithSnapshot.Files | Where-Object { $_.Target -ne $languageAsset })
    Write-TestJournal (Join-Path $firstTransaction 'transaction.json') $transactionWithSnapshot
    $unusedDirectBackup = Join-Path $firstTransaction "backup\$languageAsset"
    if (Test-Path -LiteralPath $unusedDirectBackup -PathType Leaf) { Remove-Item -LiteralPath $unusedDirectBackup -Force }

    $earlierSaves = Invoke-Backend @('saves', '--game', $gamePath, '--json')
    Assert-That ($earlierSaves.ExitCode -eq 0 -and $earlierSaves.Json.Backups.Reason -contains 'disable') 'disabling a car protects the profile with the active mod set'
    Write-FixtureFile $savePath 'progress before upgrade'
    $upgrade = Invoke-Backend @('upgrade', '--game', $gamePath, '--mod', $modPath, '--apply', '--replace', '--json')
    $beforeUpgrade = Invoke-Backend @('saves', '--game', $gamePath, '--json')
    Assert-That ($beforeUpgrade.Json.Backups.Count -eq ($earlierSaves.Json.Backups.Count + 1) -and $beforeUpgrade.Json.Backups[0].Reason -eq 'upgrade') 'upgrade protects new progress and skips unchanged copies'
    Assert-That ($upgrade.ExitCode -eq 0 -and $upgrade.Json.Success) 'upgrade preview accepts a clean replacement owned by the old version'
    Assert-That ($upgrade.Json.TransactionState -eq 'installed') 'successful non-guided upgrade reports the committed transaction state'
    $upgradedTransaction = [string]$upgrade.Json.TransactionPath
    $createdTransactions.Add($upgradedTransaction)
    Assert-That ((Get-Content -LiteralPath (Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN') -Raw) -eq 'mod-v2') 'successful upgrade writes the new asset'
    Assert-That ((Get-Content -LiteralPath $languageGamePath -Raw) -eq 'mod-language-v2') 'upgrade handles a tracked language asset backed by database-backup'

    Write-FixtureFile $languageSourcePath 'game-language-v0'
    Write-FixtureFile (Join-Path $gamePath 'scripts\QA\EXTERNAL.BIN') 'external file'
    Write-FixtureFile (Join-Path $modPath 'scripts\QA\EXTERNAL.BIN') 'conflicting package file'
    $blockedUpgrade = Invoke-Backend @('upgrade', '--game', $gamePath, '--mod', $modPath, '--apply', '--json')
    Assert-That ($blockedUpgrade.ExitCode -ne 0 -and $blockedUpgrade.Json.Success -eq $false) 'upgrade preflight rejects an unrelated file conflict'
    Assert-That ((Get-Content -LiteralPath (Join-Path $gamePath 'CARS\QA\GEOMETRY.BIN') -Raw) -eq 'mod-v2') 'blocked upgrade leaves the currently installed version untouched'
    Assert-That ((Get-Content -LiteralPath $languageGamePath -Raw) -eq 'mod-language-v2') 'blocked upgrade leaves the installed language file untouched'
    Assert-That ((Read-Transaction $upgradedTransaction).State -eq 'installed') 'blocked upgrade leaves the active transaction installed'

    $probeAsset = Join-Path $probeModPath 'CARS\QA\PROBE.BIN'
    Write-FixtureFile $probeAsset 'probe'
    [void](New-Item -ItemType Directory -Path (Join-Path $pendingFixturePath 'backup') -Force)
    $now = [DateTimeOffset]::UtcNow.ToString('O')
    $pendingRecord = [ordered]@{
        FormatVersion = '2'
        Id = "qa-preparing-$runId"
        GamePath = [IO.Path]::GetFullPath($gamePath)
        BackupPath = [IO.Path]::GetFullPath((Join-Path $pendingFixturePath 'backup'))
        CreatedUtc = $now
        UpdatedUtc = $now
        State = 'preparing'
        Files = @()
        CreatedDirectories = @()
    }
    [IO.File]::WriteAllText((Join-Path $pendingFixturePath 'game.path'), ([IO.Path]::GetFullPath($gamePath) + [Environment]::NewLine))
    Write-TestJournal (Join-Path $pendingFixturePath 'transaction.json') $pendingRecord

    $plan = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $probeModPath, '--json')
    Assert-That ($plan.ExitCode -ne 0 -and $plan.Json.Blocked) 'plan blocks an unfinished preparing transaction'
    $installBlocked = Invoke-Backend @('install', '--game', $gamePath, '--mod', $probeModPath, '--apply', '--json')
    $pendingBlocker = @($plan.Json.Conflicts)[0]
    Assert-That ($installBlocked.ExitCode -eq 2 -and -not $installBlocked.Json.Success -and
        @($installBlocked.Json.Errors) -contains $pendingBlocker) 'install returns the same transaction blocker as plan'
    $upgradeBlockedByPending = Invoke-Backend @('upgrade', '--game', $gamePath, '--mod', $modPath, '--apply', '--json')
    Assert-That ($upgradeBlockedByPending.ExitCode -eq 2 -and -not $upgradeBlockedByPending.Json.Success -and
        @($upgradeBlockedByPending.Json.Errors) -contains $pendingBlocker -and
        @($upgradeBlockedByPending.Json.PSObject.Properties.Name) -contains 'Messages' -and
        @($upgradeBlockedByPending.Json.PSObject.Properties.Name) -contains 'Stages') 'upgrade --json keeps its typed failure shape for a pending transaction blocker'

    $mutex = [Threading.Mutex]::new($false, (Get-GameMutexName $gamePath))
    try {
        Assert-That ($mutex.WaitOne(0)) 'test acquires the per-game mutex'
        $planWhileLocked = Invoke-Backend @('plan', '--game', $gamePath, '--mod', $probeModPath, '--json')
        Assert-That ($planWhileLocked.ExitCode -ne 0) 'Plan refuses to read an unstable game state while a mutation owns the mutex'
        $modsWhileLocked = Invoke-Backend @('mods', '--game', $gamePath, '--json')
        Assert-That ($modsWhileLocked.ExitCode -eq 11 -and @($modsWhileLocked.Json.Errors) -match 'operation is already running') 'Mods reports a retryable busy result while the game mutex is held'
        $forgetWhileLocked = Invoke-Backend @('forget', '--game', $gamePath, '--transaction', $firstTransaction, '--json')
        Assert-That ($forgetWhileLocked.ExitCode -ne 0 -and (Test-Path -LiteralPath $firstTransaction -PathType Container)) 'Forget refuses a concurrent per-game operation without deleting history'
        Assert-That ($forgetWhileLocked.Json.Success -eq $false -and @($forgetWhileLocked.Json.Errors) -match 'operation is already running') 'busy mutation reports a typed JSON error'
    }
    finally {
        if ($mutex.SafeWaitHandle -and -not $mutex.SafeWaitHandle.IsClosed) {
            try { $mutex.ReleaseMutex() } catch { }
        }
        $mutex.Dispose()
    }

    Write-Host 'ALL TRANSACTION REGRESSIONS PASSED'
}
finally {
    # The unfinished fixture intentionally blocks rollback of other transactions.
    if (Test-Path -LiteralPath $pendingFixturePath -PathType Container) {
        $fullPendingPath = [IO.Path]::GetFullPath($pendingFixturePath)
        $transactionsPrefix = [IO.Path]::GetFullPath($transactionsRoot).TrimEnd([char][IO.Path]::DirectorySeparatorChar, [char][IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
        if ($fullPendingPath.StartsWith($transactionsPrefix, [StringComparison]::OrdinalIgnoreCase) -and
            (Split-Path -Leaf $fullPendingPath) -eq "qa-preparing-$runId") {
            Remove-Item -LiteralPath $fullPendingPath -Recurse -Force
        }
    }

    $env:MWMM_COMPONENTS_DIR = $previousComponentsDirectory
    foreach ($transactionPath in $createdTransactions) {
        if ([string]::IsNullOrWhiteSpace($transactionPath)) { continue }
        try { Remove-TestTransaction $transactionPath }
        catch { Write-Warning $_ }
    }
    $env:MWMM_QA_SAVES_ROOT = $previousSavesRoot

    $fullTestRoot = [IO.Path]::GetFullPath($testRoot)
    $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([char][IO.Path]::DirectorySeparatorChar, [char][IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if ($fullTestRoot.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $fullTestRoot) -eq "mwmm-transaction-regression-$runId" -and
        (Test-Path -LiteralPath $fullTestRoot -PathType Container)) {
        Remove-Item -LiteralPath $fullTestRoot -Recurse -Force
    }
}
