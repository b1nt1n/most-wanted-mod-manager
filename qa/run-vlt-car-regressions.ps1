#requires -Version 7.3
# Standalone synthetic CLI and VLT protocol checks. All builds and state stay in this run's directory.
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$source = "$repo\NfsMwModTool"
$root = [IO.Directory]::CreateTempSubdirectory('mwmm-vlt-car-').FullName
$app = "$root\app"
$cli = "$app\NfsMwModTool.dll"
$failures = [Collections.Generic.List[string]]::new()

function Write-Sample([string]$path, [string]$text) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path, $text)
}

function Invoke-Fixture([string[]]$arguments, [int[]]$allowed = @(0)) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    foreach ($key in 'TMP','TEMP','DOTNET_CLI_HOME','NUGET_PACKAGES','MWMM_COMPONENTS_DIR') {
        $start.Environment[$key] = $root
    }
    $start.Environment['MWMM_QA_SAVES_ROOT'] = "$root\qa-saves"
    $start.Environment['DOTNET_NOLOGO'] = '1'
    $start.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    foreach ($arg in $arguments) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -notin $allowed) { throw "$arguments returned $($process.ExitCode) $output" }
        $output
    } finally { $process.Dispose() }
}

function Invoke-Case([string]$caseName, [string]$action, [string[]]$options = @()) {
    $game = "$root\$caseName\game"
    Write-Sample "$game\speed.exe" 'inert marker'
    $arguments = @($cli, $action, '--game', $game, '--json')
    $package = if (Test-Path -LiteralPath "$root\$caseName\mod.zip") { "$root\$caseName\mod.zip" } else { "$root\$caseName\mod" }
    if ($action -ne 'remove') { $arguments += @('--mod', $package, '--replace') }
    if ($action -in 'install','upgrade') { $arguments += @('--apply', '--guided') }
    Invoke-Fixture ($arguments + $options) @(0,2,10) | ConvertFrom-Json -Depth 50
}

function Assert-Case([bool]$ok, [string]$name) {
    if ($ok) { Write-Host "PASS $name" }
    else { Write-Host "FAIL $name"; $failures.Add($name) }
}

Write-Host "Fixture $root"
Write-Sample "$root\NuGet.Config" '<configuration><packageSources><clear /></packageSources></configuration>'
foreach ($file in Get-ChildItem -LiteralPath $source -File -Filter '*.cs') {
    $code = [IO.File]::ReadAllText($file.FullName) -replace '(?:System\.)?Environment\.GetFolderPath\(', 'QaEnvironment.GetFolderPath('
    Write-Sample "$root\src\$($file.Name)" ($code.Replace('Process.GetProcessesByName("speed")', 'Array.Empty<Process>()'))
}
Write-Sample "$root\src\QaEnvironment.cs" @'
static class QaEnvironment
{
    public static string GetFolderPath(Environment.SpecialFolder folder) =>
        folder == Environment.SpecialFolder.LocalApplicationData
            ? Path.Combine(Path.GetDirectoryName(typeof(QaEnvironment).Assembly.Location)!, "qa-state")
            : throw new InvalidOperationException("Unexpected profile access.");
}
'@
Copy-Item -LiteralPath "$source\NfsMwModTool.csproj" -Destination "$root\src"
Invoke-Fixture @('build','src','-c','Release','-o',$app,'--disable-build-servers','-p:NuGetAudit=false')

# Check missing components before adding the synthetic VLT host.
foreach ($index in 1,2) {
    Write-Sample "$root\ambiguous\mod\scripts\binary-$index.end" 'speedreflect'
    Write-Sample "$root\ambiguous\mod\scripts\vlt-$index.nfsms" "ui_control radiobutton CAR $index ""Car $index"""
}
$plan = Invoke-Case ambiguous plan
$result = Invoke-Case ambiguous install
foreach ($check in @{plan=$plan.Conflicts; install=$result.Errors}.GetEnumerator()) {
    $issues = $check.Value
    Assert-Case ($issues -match 'multiple top-level \.nfsms' -and $issues -match 'multiple top-level \.end' -and
        $issues -match 'Binary is required' -and $issues -match 'VltEd is required' -and !$result.TransactionPath) "$($check.Key) reports ambiguous entrypoints and both missing tools"
}

# Only the external editor is simulated. The CLI runs its normal transaction, host and rollback paths.
Write-Sample "$root\host\Program.cs" @'
if (args.Length != 5 || args[0] != "stage-save") return 64;
var mode = File.ReadAllText(args[3]).Trim();
if (mode is "drift-fail" or "drift-save")
{
    // Simulate an independent edit while VltEd is processing the old database.
    File.WriteAllText(Path.Combine(args[2], "GLOBAL", "attributes.bin"), "manual");
    if (mode == "drift-fail") return 3;
}
if (mode is "changed" or "same" or "extra" or "drift-save" or "partial-vlt")
{
    Directory.CreateDirectory(Path.Combine(args[4], "GLOBAL"));
    File.WriteAllText(Path.Combine(args[4], "GLOBAL", "attributes.bin"), mode);
    if (mode == "partial-vlt") File.WriteAllText(Path.Combine(args[4], "GLOBAL", "z.bin"), "second");
}
var staged = mode switch { "empty" or "extra" => "0", "invalid" => "bad", "partial-vlt" => "2", _ => "1" };
var count = mode == "absent" ? "" : $" staged={staged}";
Console.WriteLine($"MWMM-VLT-RESULT status=completed save=verified commands=1{count} errors=0");
return 0;
'@
Copy-Item -LiteralPath "$source\NfsMwModTool.csproj" -Destination "$root\host\NfsMwVltHost.Net48.csproj"
Invoke-Fixture @('build','host','-c','Release','-o',"$app\tools\vlt",'--disable-build-servers','-p:NuGetAudit=false')
Write-Sample "$app\tools\vlt\1NFS-VltEd.exe" 'inert marker'

Write-Sample "$root\alias\game\scripts\X.ini" 'original'
Write-Sample "$root\alias\mod\scripts\X.ini" 'direct'
Write-Sample "$root\alias\mod\alt.bin" 'selected'
Write-Sample "$root\alias\mod\install.nfsms" 'file_copy alt.bin scripts//X.ini'
[IO.Compression.ZipFile]::CreateFromDirectory("$root\alias\mod", "$root\alias\mod.zip")
$plan = Invoke-Case alias plan
Assert-Case (!$plan.Blocked -and $plan.Files.Count -eq 1 -and $plan.Files[0].Source -eq 'alt.bin') 'one canonical copy target'
$installed = Invoke-Case alias install
Assert-Case ($installed.Success -and [IO.File]::ReadAllText("$root\alias\game\scripts\X.ini") -eq 'selected') 'selected bytes win'
if ($installed.Success) {
    $removed = Invoke-Case alias remove @('--transaction', $installed.TransactionPath)
    Assert-Case ($removed.Success -and [IO.File]::ReadAllText("$root\alias\game\scripts\X.ini") -eq 'original') 'original survives remove'
}

if ([Environment]::Version.Major -ge 10) {
    $assembly = [Reflection.Assembly]::LoadFile($cli)
    $engine = $assembly.GetType('InstallEngine')
    $manifest = $engine.GetMethod('BuildManifestFromSourceRoot').Invoke($null,
        @("$root\alias\mod", 'Pack', [Threading.CancellationToken]::None))
    $manifest.Assets.Add([Activator]::CreateInstance($assembly.GetType('ManifestAsset'),
        @('alt.bin','SCRIPTS//x.ini','different',[long]8)))
    Write-Sample "$root\duplicate\game\speed.exe" 'inert marker'
    $game = $assembly.GetType('GameScanner').GetMethod('Scan').Invoke($null, @("$root\duplicate\game"))
    $replace = [Activator]::CreateInstance($assembly.GetType('ReplacementPolicy'), @($true,$false))
    $plan = $engine.GetMethod('BuildInstallPlan').Invoke($null, @($game,$manifest,$replace,$false,$null,$null))
    Assert-Case ($plan.Blocked -and $plan.Conflicts -match 'Duplicate') 'preflight rejects duplicate destinations in a final manifest'
}

foreach ($case in 'foreign','nested') {
    $mod = "$root\$case\mod"
    Write-Sample "$mod\payload.bin" 'other game'
    $script = if ($case -eq 'foreign') { "version 4.6`ngame Carbon" } else {
        Write-Sample "$mod\steps\child.nfsms" "GaMe`tCarbon"
        "game MW`nscript steps\child.nfsms"
    }
    Write-Sample "$mod\install.nfsms" "$script`nfile_copy payload.bin scripts\foreign.ini"
    $plan = Invoke-Case $case plan
    $result = Invoke-Case $case install
    Assert-Case ($plan.Blocked -and $plan.Conflicts -match 'Carbon' -and !$result.Success -and !$result.TransactionPath -and
        !(Test-Path -LiteralPath "$root\$case\game\scripts\foreign.ini")) "$case game rejected before writes"
}
foreach ($id in 'MW','NFSMW','MostWanted','Most Wanted','mw2005','NFS Most Wanted') {
    Write-Sample "$root\mw\mod\payload.bin" 'MW'
    Write-Sample "$root\mw\mod\install.nfsms" "version 4.6`ngame $id`nfile_copy payload.bin scripts\mw.ini"
    $plan = Invoke-Case mw plan
    Assert-Case (!$plan.Blocked -and $plan.Files.Count -eq 1) "accept game $id"
}

Write-Sample "$root\optional\mod\scripts\inactive.ini" 'unselected'
Write-Sample "$root\optional\mod\steps\other.nfsms" 'game Carbon'
Write-Sample "$root\optional\mod\payload.bin" 'selected'
Write-Sample "$root\optional\mod\install.nfsms" @'
ui_control checkbox EXTRA false "Other edition"
ui_option EXTRA
script steps\other.nfsms
file_copy payload.bin scripts//inactive.ini
ui_option EXTRA
file_copy payload.bin scripts\required.ini
'@
$plan = Invoke-Case optional plan
Assert-Case (!$plan.Blocked -and $plan.Files.Count -eq 1 -and $plan.Files[0].Target -eq 'scripts\required.ini') 'inactive copies and foreign includes stay excluded'

$mod = "$root\car\mod"
Write-Sample "$mod\ROCKET.ini" @'
[INFO]
Manufacturer=TOYOTA
Class=Racers
Skinnable=1
DefaultBasePaint=METAL_L1_COLOR21
[SPOILER]
SpoilerSet=SPOILER
[COLLISION]
CopyFrom=A4
[RESOURCES]
Name=Rocket GT
Label=CARNAME_TOYOTA_ROCKET
'@
Write-Sample "$mod\SECONDARY_LOGO_ROCKET.dds" 'logo'
Write-Sample "$mod\data\g.bin" 'geometry'
Write-Sample "$mod\data\t.bin" 'textures'
$copies = @'
file_copy data\g.bin CARS//ROCKET/GEOMETRY.BIN
file_copy data\t.bin CARS\ROCKET\TEXTURES.BIN
'@
Write-Sample "$mod\install.nfsms" $copies
$plan = Invoke-Case car plan
$result = Invoke-Case car install
Assert-Case ($plan.Blocked -and $plan.Conflicts -match 'Ed The Car Dealer' -and !$result.Success -and
    !$result.TransactionPath -and !(Test-Path -LiteralPath "$root\car\game\CARS")) 'Ed files-only bypass blocked'
if ($result.Success) { $null = Invoke-Case car remove @('--transaction', $result.TransactionPath) }
Write-Sample "$mod\install.nfsms" @"
$copies
copy_node pvehicle 911turbo racers rocket
copy_node frontend a4_32 toyota rocket
update_field pvehicle rocket MODEL Visual ROCKET
update_field pvehicle rocket MODEL Collision ROCKET
"@
$plan = Invoke-Case car plan @('--include-inspection')
Assert-Case ($plan.RegisteredCarName -eq 'Rocket GT' -and $plan.ModId -eq 'ed-rocket' -and
    $plan.Inspection.BinaryScripts.Count -eq 1 -and $plan.Dependencies -contains 'NFSMW Unlimiter' -and
    !($plan.Conflicts -match 'does not match')) 'Ed copy targets use automatic registration'
Write-Sample "$mod\steps\car.nfsms" @'
file_copy g.bin CARS//ROCKET/GEOMETRY.BIN
file_copy t.bin CARS\ROCKET\TEXTURES.BIN
'@
Write-Sample "$mod\steps\g.bin" 'selected geometry'
Write-Sample "$mod\steps\t.bin" 'selected textures'
Write-Sample "$mod\install.nfsms" @"
ui_control checkbox CAR false "Add car"
ui_option CAR
script steps\car.nfsms
ui_option CAR
file_copy data\t.bin scripts\required.ini
"@
Write-Sample "$root\car\answers.json" '{"VLT option: CAR":"Yes"}'
$result = Invoke-Case car install @('--answers-file', "$root\car\answers.json")
Assert-Case (!$result.Success -and !$result.TransactionPath -and $result.Errors -match 'Ed The Car Dealer') 'Ed uses explicit choice'
if ($result.Success) { $null = Invoke-Case car remove @('--transaction', $result.TransactionPath) }
Write-Sample "$mod\CARS\ROCKET\GEOMETRY.BIN" 'inactive source'
$plan = Invoke-Case car plan
Assert-Case (!$plan.Blocked -and !$plan.RegisteredCarName -and $plan.Files.Count -eq 1) 'unselected car ignored'

# Two installed Ed identities in one game. Seed normal transactions and mark them as registered
# without invoking Binary. Missing Unlimiter must stop upgrade at the selected car's preflight.
$game = "$root\multi\game"
Write-Sample "$game\speed.exe" 'inert marker'
$transactions = @{}
$scriptLines = @('ui_control radiobutton CAR ROCKET "Rocket"', 'ui_control radiobutton CAR COMET "Comet"')
foreach ($model in 'ROCKET','COMET') {
    $seed = "$root\multi\ed-$model"
    Write-Sample "$seed\CARS\$model\GEOMETRY.BIN" "old $model"
    $old = Invoke-Fixture @($cli,'install','--game',$game,'--mod',$seed,'--apply','--guided','--json') | ConvertFrom-Json
    $transactions[$model] = $old.TransactionPath
    $metadata = "$($old.TransactionPath)\mod.json"
    $record = Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json
    $record.BinaryStages = @('MWMM-CarRegistration.end')
    Write-Sample $metadata ($record | ConvertTo-Json -Depth 10)
    $config = [IO.File]::ReadAllText("$mod\ROCKET.ini").Replace('ROCKET',$model).Replace('Rocket GT',"$model GT")
    Write-Sample "$root\multi\mod\$model.ini" $config
    Write-Sample "$root\multi\mod\SECONDARY_LOGO_$model.dds" 'logo'
    Write-Sample "$root\multi\mod\$model.bin" "new $model"
    $scriptLines += @("ui_option CAR $model",
        "file_copy $model.bin CARS\$model\GEOMETRY.BIN", "file_copy $model.bin CARS\$model\TEXTURES.BIN",
        "copy_node pvehicle 911turbo racers $model", "copy_node frontend a4_32 toyota $model",
        "update_field pvehicle $model MODEL Visual $model", "update_field pvehicle $model MODEL Collision $model", 'ui_option CAR')
}
Write-Sample "$root\multi\mod\install.nfsms" ($scriptLines -join [Environment]::NewLine)
[IO.Compression.ZipFile]::CreateFromDirectory("$root\multi\mod", "$root\multi\mod.zip")
$default = Invoke-Case multi plan @('--include-inspection')
Assert-Case ($default.ModId -eq 'ed-rocket' -and $default.ReplacingTransaction -eq $transactions.ROCKET) 'default car selects its own transaction'
Write-Sample "$root\multi\answers.json" (@{($default.Inspection.Questions[0].Id)='Comet'} | ConvertTo-Json)
$choice = @('--answers-file', "$root\multi\answers.json")
$selected = Invoke-Case multi plan $choice
Assert-Case ($selected.ModId -eq 'ed-comet' -and $selected.RegisteredCarName -eq 'COMET GT' -and
    $selected.ReplacingTransaction -eq $transactions.COMET -and $selected.RequiresExplicitUpgrade -and
    $selected.Files.Count -eq 2 -and $selected.Files.Target -contains 'CARS\COMET\GEOMETRY.BIN' -and
    $selected.Files.Target -contains 'CARS\COMET\TEXTURES.BIN') 'plan uses selected Ed identity, transaction and payloads'
$dry = Invoke-Fixture (@($cli,'install','--game',$game,'--mod',"$root\multi\mod.zip",'--replace','--json') + $choice) @(0,2) | ConvertFrom-Json
Assert-Case ($dry.ModId -eq 'ed-comet' -and $dry.Files.Target -contains 'CARS\COMET\GEOMETRY.BIN') 'install dry run honors car selection'
$upgrade = Invoke-Case multi upgrade ($choice + @('--expected-transaction',$transactions.COMET))
Assert-Case (!$upgrade.Success -and $upgrade.TransactionPath -eq $transactions.COMET -and
    $upgrade.Errors -match 'Unlimiter' -and !($upgrade.Errors -match 'does not match')) 'upgrade preflights the selected car'
$stale = Invoke-Case multi upgrade ($choice + @('--expected-transaction',$transactions.ROCKET))
Assert-Case (!$stale.Success -and $stale.Errors -match 'changed after review' -and
    [IO.File]::ReadAllText("$game\CARS\ROCKET\GEOMETRY.BIN") -eq 'old ROCKET' -and
    [IO.File]::ReadAllText("$game\CARS\COMET\GEOMETRY.BIN") -eq 'old COMET') 'upgrade rejects the default transaction after a different selection'

foreach ($mode in 'missing','extra','invalid','absent','empty','same','changed') {
    $db = "$root\$mode\game\GLOBAL\attributes.bin"
    $asset = "$root\$mode\game\scripts\test.ini"
    Write-Sample $db 'same'
    Write-Sample "$root\$mode\mod\scripts\test.ini" 'asset'
    Write-Sample "$root\$mode\mod\install.nfsms" $mode
    $result = Invoke-Case $mode install
    if ($mode -in 'missing','extra','invalid','absent') {
        Assert-Case (!$result.Success -and $result.TransactionState -eq 'rolledback' -and
            $result.Stages[-1].Stage -eq 'VLT' -and $result.Stages[-1].Status -ne 'Completed' -and
            !(Test-Path -LiteralPath $asset) -and [IO.File]::ReadAllText($db) -eq 'same') "reject $mode staged result and roll back"
    } else {
        $expected = if ($mode -eq 'changed') { 'changed' } else { 'same' }
        Assert-Case ($result.Success -and (Test-Path -LiteralPath $asset) -and
            [IO.File]::ReadAllText($db) -eq $expected) "accept $mode staged result"
    }
}
$game = "$root\partial-vlt\game"
Write-Sample "$game\GLOBAL\attributes.bin" 'stock'
Write-Sample "$game\GLOBAL\z.bin" 'locked'
Write-Sample "$root\partial-vlt\mod\install.nfsms" 'partial-vlt'
$lock = [IO.File]::OpenRead("$game\GLOBAL\z.bin")
try { $r = Invoke-Case partial-vlt install } finally { $lock.Dispose() }
$journal = Get-Content "$($r.TransactionPath)\transaction.json" -Raw | ConvertFrom-Json
Assert-Case (!$r.Success -and $r.TransactionState -eq 'rolledback' -and $journal.Files.Count -eq 2 -and
    [IO.File]::ReadAllText("$game\GLOBAL\attributes.bin") -eq 'stock' -and
    [IO.File]::ReadAllText("$game\GLOBAL\z.bin") -eq 'locked') 'second VLT move fails and first journaled write rolls back'

foreach ($mode in 'drift-fail','drift-save') {
    $db = "$root\$mode\game\GLOBAL\attributes.bin"
    Write-Sample $db 'stock'
    Write-Sample "$root\$mode\mod\scripts\test.ini" 'asset'
    Write-Sample "$root\$mode\mod\install.nfsms" $mode
    $result = Invoke-Case $mode install
    Assert-Case (!$result.Success -and $result.TransactionState -eq 'recovery-required' -and
        [IO.File]::ReadAllText($db) -eq 'manual' -and !(Test-Path "$root\$mode\game\scripts\test.ini")) "$mode preserves concurrent edits and rolls back assets"
}

Write-Sample "$root\binary\Program.cs" @'
namespace Binary;
class Program
{
    static int Main(string[] args)
    {
        var game = System.Text.Json.JsonDocument.Parse(File.ReadAllText(args[1])).RootElement.GetProperty("Directory").GetString()!;
        var mode = File.ReadAllText(args[2]).Trim();
        File.AppendAllText(Path.Combine(game, "calls.txt"), "x");
        File.WriteAllText(Path.Combine(game, "GLOBAL", "attributes.bin"), "binary");
        if (mode == "loader") File.WriteAllText(Path.Combine(game, "dinput8.dll"), "unexpected");
        if (mode == "stderr") Console.Error.WriteLine("Error: database save failed");
        if (mode == "cancel")
        {
            File.WriteAllText(Path.Combine(game, "cancel"), "cancel");
            Thread.Sleep(5000);
        }
        return mode == "partial" ? 3 : 0;
    }
}
'@
Copy-Item -LiteralPath "$source\NfsMwModTool.csproj" -Destination "$root\binary\Binary.csproj"
Invoke-Fixture @('build','binary','-c','Release','-o',"$app\tools\binary",'--disable-build-servers','-p:NuGetAudit=false')
foreach ($mode in 'partial','stderr','cancel','loader','resume-db','resume-asset','resume-clean','recover-new') {
    $game = "$root\$mode\game"
    $db = "$game\GLOBAL\attributes.bin"
    $mod = "$root\$mode\mod"
    Write-Sample $db 'stock'
    Write-Sample "$game\dinput8.dll" 'original'
    Write-Sample "$mod\install.end" '{"Usage":"User","Directory":"","Endscript":"steps/run.end"}'
    Write-Sample "$mod\steps\run.end" $mode
    Write-Sample "$mod\scripts\NFSMWUnlimiter.asi" 'plugin'
    Write-Sample "$mod\install.nfsms" 'changed'
    $result = Invoke-Case $mode install @('--cancel-file', "$game\cancel")
    if ($mode -in 'partial','stderr','cancel','loader') {
        Assert-Case (!$result.Success -and $result.TransactionState -eq 'rolledback' -and
            [IO.File]::ReadAllText("$game\calls.txt") -eq 'x' -and [IO.File]::ReadAllText($db) -eq 'stock' -and
            [IO.File]::ReadAllText("$game\dinput8.dll") -eq 'original' -and
            ($mode -ne 'stderr' -or $result.Errors -contains 'Error: database save failed') -and
            ($mode -ne 'cancel' -or $result.Stages[0].Status -eq 'Cancelled')) "Binary $mode restores database and loader"
        continue
    }
    if (!$result.AwaitingProfileSave) { throw "Pause failed $mode $($result.Errors)" }
    $tx = $result.TransactionPath
    if ($mode -eq 'recover-new') {
        $sidecar = "$game\CARS\WHEELS\GEOMETRY.BIN.BACC"
        Write-Sample $sidecar 'manual'
        $r = Invoke-Fixture @($cli,'recover','--game',$game,'--transaction',$tx,'--json') @(0,2) | ConvertFrom-Json
        Assert-Case (!$r.results[0].Success -and (Test-Path $sidecar) -and [IO.File]::ReadAllText($sidecar) -eq 'manual' -and
            [IO.File]::ReadAllText($db) -eq 'stock') 'paused recovery preserves a new sidecar'
        continue
    }
    $edited = if ($mode -eq 'resume-db') { $db } else { "$game\scripts\NFSMWUnlimiter.asi" }
    if ($mode -ne 'resume-clean') { Write-Sample $edited 'manual' }
    $r = Invoke-Fixture @($cli,'resume','--game',$game,'--transaction',$tx,'--json') @(0,2,10) | ConvertFrom-Json
    if ($mode -eq 'resume-clean') {
        Assert-Case ($r.Success -and [IO.File]::ReadAllText($db) -eq 'changed') 'clean continuation completes both stages'
    } else {
        Assert-Case (!$r.Success -and $r.AwaitingProfileSave -and $r.TransactionState -eq 'awaiting-profile-save' -and
            [IO.File]::ReadAllText($edited) -eq 'manual' -and [IO.File]::ReadAllText("$game\calls.txt") -eq 'x') "$mode keeps pause before Binary"
    }
}

# A paused Binary install can temporarily cover an earlier mod's database and direct asset.
$game = "$root\overlap\game"
$db = "$game\GLOBAL\attributes.bin"
$shared = "$game\scripts\shared.ini"
Write-Sample "$game\speed.exe" 'inert marker'
Write-Sample "$game\dinput8.dll" 'original'
Write-Sample $db 'stock'
Write-Sample "$root\overlap\first\install.nfsms" 'same'
Write-Sample "$root\overlap\first\scripts\shared.ini" 'first'
$first = Invoke-Fixture @($cli,'install','--game',$game,'--mod',"$root\overlap\first",'--apply','--guided','--json') | ConvertFrom-Json
Copy-Item -Recurse "$root\resume-clean\mod" "$root\overlap\mod"
Write-Sample "$root\overlap\mod\scripts\shared.ini" 'second'
$pause = Invoke-Case overlap install
if (!$first.Success -or !$pause.AwaitingProfileSave) { throw "Overlap setup failed $($pause.Errors)" }
$resume = @($cli,'resume','--game',$game,'--transaction',$pause.TransactionPath,'--json')
foreach ($edit in @(@($db,'manual','binary'), @($db,'same','binary'), @($shared,'first','second'))) {
    $target, $value, $checkpoint = $edit
    Write-Sample $target $value
    $r = Invoke-Fixture $resume @(0,2,10) | ConvertFrom-Json
    Assert-Case ($r.AwaitingProfileSave -and !$r.Success -and $r.Errors -match [regex]::Escape([IO.Path]::GetFileName($target)) -and
        [IO.File]::ReadAllText($target) -eq $value -and [IO.File]::ReadAllText("$game\calls.txt") -eq 'x') "overlap rejects $value during pause"
    Write-Sample $target $checkpoint
}
$r = Invoke-Fixture $resume @(0,2,10) | ConvertFrom-Json
Assert-Case ($r.Success -and $r.TransactionState -eq 'installed' -and [IO.File]::ReadAllText("$game\calls.txt") -eq 'xx' -and
    [IO.File]::ReadAllText($db) -eq 'changed' -and [IO.File]::ReadAllText($shared) -eq 'second') 'resume accepts the checkpoint over an older active owner'
if ($r.Success) {
    $removed = Invoke-Case overlap remove @('--transaction',$pause.TransactionPath)
    Assert-Case ($removed.Success -and [IO.File]::ReadAllText($db) -eq 'same' -and
        [IO.File]::ReadAllText($shared) -eq 'first') 'removing the resumed mod restores the earlier owner'
}
if ($failures.Count) { throw "Failed $($failures.Count) checks - $($failures -join ', ')" }
