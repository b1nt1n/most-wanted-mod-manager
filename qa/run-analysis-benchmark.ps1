#requires -Version 7.3
# Windows / NTFS. Build a private CLI and count actual backup and game-file hashes.
param([ValidateRange(1, 20)][int]$Runs = 5)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$temp = [IO.Path]::GetTempPath()
$root = [IO.Directory]::CreateTempSubdirectory('mwmm-analysis-').FullName
$src = Join-Path $root 'cli'
$qa = Join-Path $root 'qa'
$game = Join-Path $qa 'game'
$transactions = Join-Path $qa 'NfsMwModTool\transactions'
$cli = Join-Path $src 'bin\Release\net10.0\NfsMwModTool.dll'
$plan = @('plan','--game',$game,'--mod',"$qa\probe.zip",'--include-inspection','--json')
$mods = @('mods','--game',$game,'--json')
$install = @('install','--game',$game,'--mod',"$qa\probe.zip",'--json')
$failures = [Collections.Generic.List[string]]::new()

function Invoke-AnalysisQuery([string[]]$Command, [int]$ExpectedExit = 0) {
    $lines = & dotnet $cli @Command 2> "$root\hashes.log"
    if ($LASTEXITCODE -ne $ExpectedExit) { throw "Unexpected exit $LASTEXITCODE $lines" }
    $lines | ConvertFrom-Json
}

function Measure-AnalysisQuery([string[]]$Command, [int]$Count, [string]$Replacing = '') {
    $label = if ($Replacing) { 'upgrade-preview' } else { $Command[0] }
    $times = foreach ($i in 0..$Runs) {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $result = Invoke-AnalysisQuery $Command
        $watch.Stop()
        $log = Get-Content -LiteralPath "$root\hashes.log"
        $paths = @($log | Where-Object { $_.StartsWith('backup ') })
        $targets = @($log | Where-Object { $_ -eq "target $game\$target" }).Count
        $plans = @($log | Where-Object { $_ -eq 'plan' }).Count
        $hashes = $paths.Count
        # Upgrade projection also checks the current owner before reading the next owner's after-state.
        $maxTargets = if ($Replacing) { 2 } else { 1 }
        if ($hashes -ne 2 * $Count -or @($paths | Sort-Object -Unique).Count -ne $hashes -or
            $targets -notin (1..$maxTargets) -or $plans -ne [int]($Command[0] -ne 'mods')) {
            $failures.Add("$label unexpected reads for $Count transactions: backups=$hashes targets=$targets plans=$plans")
        }
        if ($Command[0] -ne 'mods') {
            if ($Command[0] -eq 'plan' -and !$result.Inspection) { throw 'Missing inspection' }
            if ($result.Blocked -or $result.Files[0].Status -ne 'same' -or
                $result.RequiresExplicitUpgrade -ne [bool]$Replacing -or [string]$result.ReplacingTransaction -ne $Replacing) {
                throw "Unexpected $label result"
            }
        } elseif ($result.Count -ne $Count -or ($result | Where-Object Health -ne 'healthy')) { throw 'Unexpected inventory' }
        if ($i) { [int]$watch.Elapsed.TotalMilliseconds }
    }
    "$label history=$Count backups=$hashes targets=$targets plans=$plans ms=$($times -join ',')"
}

$saved = @{}
foreach ($key in 'TEMP','TMP','MWMM_QA_SAVES_ROOT','MWMM_COMPONENTS_DIR') {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
}
try {
    $env:TEMP = $env:TMP = $root
    $env:MWMM_QA_SAVES_ROOT = $qa
    $env:MWMM_COMPONENTS_DIR = Join-Path $qa 'components'
    New-Item -ItemType Directory -Path $src,$transactions,"$qa\mod\CARS\QA","$game\CARS\QA","$game\GLOBAL" | Out-Null
    $source = "$PSScriptRoot\..\NfsMwModTool"
    Copy-Item -LiteralPath "$source\NfsMwModTool.csproj" -Destination $src
    foreach ($file in Get-ChildItem -LiteralPath $source -Filter '*.cs' -File) {
        $code = [IO.File]::ReadAllText($file.FullName) -replace '(?:System\.)?Environment\.GetFolderPath\(', 'QaEnvironment.GetFolderPath('
        $code = $code.Replace('var plan = new SafeInstallPlan', 'Console.Error.WriteLine("plan"); var plan = new SafeInstallPlan')
        [IO.File]::WriteAllText("$src\$($file.Name)", $code)
    }
    # No real AppData or process enumeration. The hash probe delegates to the same SHA256 implementation.
    @'
static class QaEnvironment
{
    public static string GetFolderPath(Environment.SpecialFolder folder) =>
        folder == Environment.SpecialFolder.LocalApplicationData
            ? Environment.GetEnvironmentVariable("MWMM_QA_SAVES_ROOT") ?? throw new InvalidOperationException()
            : throw new InvalidOperationException("Unexpected profile access");
}
static class GameProcessGuard
{
    public static void EnsureClosed(string gamePath, bool anyInstallation = false) => InstallEngine.ValidateRootPath(gamePath, "QA game");
}
sealed class GameProcessGuardException(string message) : InvalidOperationException(message);
static class SHA256
{
    public static byte[] HashData(ReadOnlySpan<byte> data) => System.Security.Cryptography.SHA256.HashData(data);
    public static byte[] HashData(Stream stream)
    {
        if (stream is FileStream file && (file.Name.Contains(@"\database-backup\") || file.Name.Contains(@"\backup\")))
            Console.Error.WriteLine("backup " + file.Name);
        else if (stream is FileStream target && target.Name.Contains(@"\qa\game\"))
            Console.Error.WriteLine("target " + target.Name);
        return System.Security.Cryptography.SHA256.HashData(stream);
    }
}
'@ | Set-Content -LiteralPath "$src\GameProcessGuard.cs"
    dotnet build $src -c Release --nologo -p:RestoreSources="$src" -p:NuGetAudit=false -p:UseSharedCompilation=false
    if ($LASTEXITCODE) { throw 'Private CLI build failed' }

    [IO.File]::WriteAllText("$game\speed.exe", 'QA marker')
    $target = 'CARS\QA\GEOMETRY.BIN'
    [IO.File]::WriteAllBytes("$game\$target", [byte[]]::new(128KB))
    Copy-Item -LiteralPath "$game\$target" -Destination "$qa\mod\$target"
    [IO.Compression.ZipFile]::CreateFromDirectory("$qa\mod", "$qa\probe.zip")
    $hash = (Get-FileHash "$game\$target").Hash
    $payload = [byte[]]::new(16MB)
    [Random]::new(31).NextBytes($payload)
    [IO.File]::WriteAllBytes("$game\GLOBAL\QA.BIN", $payload)
    Measure-AnalysisQuery $plan 0
    foreach ($i in 1..14) {
        $id = 'history-{0:D3}' -f $i
        $tx = Join-Path $transactions $id
        $time = [DateTimeOffset]::UnixEpoch.AddSeconds($i)
        New-Item -ItemType Directory -Path "$tx\backup\CARS\QA","$tx\database-backup\GLOBAL","$tx\after\CARS\QA" | Out-Null
        Copy-Item -LiteralPath "$game\$target" -Destination "$tx\backup\$target"
        Copy-Item -LiteralPath "$game\$target" -Destination "$tx\after\$target"
        $backup = "$tx\database-backup\GLOBAL\QA.BIN"
        [IO.File]::WriteAllBytes($backup, $payload)
        $dbHash = (Get-FileHash $backup).Hash
        $file = @{Target=$target; Source='asset'; ExistedBefore=$true; BeforeSha256=$hash; AfterSha256=$hash}
        $db = @{Target='GLOBAL\QA.BIN'; ExistedBefore=$true; BeforeSha256=$dbHash; AfterSha256=$dbHash}
        @{Id=$id; GamePath=$game; BackupPath="$tx\backup"; State='installed'; UpdatedUtc=$time; Files=@($file)} |
            ConvertTo-Json -Depth 4 | Set-Content "$tx\transaction.json"
        @{Id=$id; Name=$id; GamePath=$game; TransactionPath=$tx; SourcePath="$qa\$id.zip"; InstallMode='guided'; State='installed'; InstalledUtc=$time} |
            ConvertTo-Json | Set-Content "$tx\mod.json"
        @{GamePath=$game; BackupPath="$tx\database-backup"; Files=@($db)} |
            ConvertTo-Json -Depth 4 | Set-Content "$tx\guided-database.json"
        if ($i -in 1,14) { Measure-AnalysisQuery $plan $i }
    }
    Measure-AnalysisQuery $mods 14
    Measure-AnalysisQuery $install 14
    Copy-Item -LiteralPath "$qa\probe.zip" -Destination "$qa\$id.zip"
    $upgrade = $plan -replace 'probe\.zip$', "$id.zip"
    Measure-AnalysisQuery $upgrade 14 $tx
    $other = "$transactions\history-001\mod.json"
    $metadata = [IO.File]::ReadAllText($other)
    [IO.File]::WriteAllText($other, $metadata.Replace('"history-001"', '"' + $id + '"'))
    $ambiguous = Invoke-AnalysisQuery $upgrade 2
    if (!$ambiguous.Blocked -or $ambiguous.RequiresExplicitUpgrade -or $ambiguous.ReplacingTransaction) {
        throw 'Ambiguous upgrade selected a transaction'
    }
    [IO.File]::WriteAllText($other, $metadata)

    $stamp = [IO.File]::GetLastWriteTimeUtc($backup)
    $payload[0] = $payload[0] -bxor 1
    [IO.File]::WriteAllBytes($backup, $payload)
    [IO.File]::SetLastWriteTimeUtc($backup, $stamp)
    if (!((Invoke-AnalysisQuery $plan 2).Conflicts -match 'backup hash mismatch')) { throw 'Missed backup corruption' }
    if (!((Invoke-AnalysisQuery $install 2).Errors -match 'backup hash mismatch')) { throw 'Missed install backup corruption' }
    if ((Invoke-AnalysisQuery $mods | Where-Object Id -eq $id).Health -ne 'damaged') { throw 'Missed damaged mod' }
    $payload[0] = $payload[0] -bxor 1
    [IO.File]::WriteAllBytes($backup, $payload)
    $stamp = [IO.File]::GetLastWriteTimeUtc("$game\$target")
    $changed = [IO.File]::ReadAllBytes("$game\$target")
    $changed[0] = $changed[0] -bxor 1
    [IO.File]::WriteAllBytes("$game\$target", $changed)
    [IO.File]::SetLastWriteTimeUtc("$game\$target", $stamp)
    if (!((Invoke-AnalysisQuery $plan 2).Conflicts -match 'changed outside the manager')) { throw 'Missed game drift' }
    if (!((Invoke-AnalysisQuery $upgrade 2).Conflicts -match 'changed outside the manager')) { throw 'Missed upgrade drift' }
    if (@(Invoke-AnalysisQuery $mods | Where-Object Health -eq 'drifted').Count -ne 14) { throw 'Missed inventory drift' }
    $legacy = "$transactions\legacy"
    New-Item -ItemType Directory -Path "$legacy\backup\CARS\QA" | Out-Null
    Copy-Item -LiteralPath "$qa\mod\$target" -Destination "$legacy\backup\$target"
    @{Id='legacy'; GamePath=$game; BackupPath="$legacy\backup"; State='rolledback'; Files=@($file)} |
        ConvertTo-Json -Depth 4 | Set-Content "$legacy\transaction.json"
    if (@(Invoke-AnalysisQuery $mods | Where-Object Health -eq 'drifted').Count -ne 15) { throw 'Missed legacy drift' }
    $reads = @(Get-Content "$root\hashes.log" | Where-Object { $_ -eq "target $game\$target" }).Count
    if ($reads -notin 1,2) { $failures.Add("Legacy drift re-read target, got $reads total hashes") }
    [IO.File]::WriteAllText("$legacy\state-change.json", '{}')
    if (!((Invoke-AnalysisQuery $plan 2).Conflicts -match 'state-change-interrupted')) { throw 'Missed interrupted rollback' }
    [IO.File]::WriteAllText("$legacy\game.path", $game)
    [IO.File]::WriteAllText("$legacy\transaction.json", '{')
    if (!((Invoke-AnalysisQuery $plan 2).Conflicts -match 'unreadable')) { throw 'Missed corrupt journal' }
    'PASS backup validation and drift'
    if ($failures.Count) { throw ($failures | Sort-Object -Unique | Join-String -Separator ', ') }
}
finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    if ([IO.Path]::GetDirectoryName($root) -eq [IO.Path]::TrimEndingDirectorySeparator($temp) -and
        [IO.Path]::GetFileName($root).StartsWith('mwmm-analysis-')) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
