#requires -Version 7.3
param([string]$Source = (Join-Path $PSScriptRoot '..\NfsMwModTool'))
$ErrorActionPreference = 'Stop'
$root = [IO.Directory]::CreateTempSubdirectory('mwmm-cleanup-').FullName
$cli = "$root\bin\Release\net10.0\NfsMwModTool.exe"
$failures = [Collections.Generic.List[string]]::new()
function Write-Fixture($path, $text) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path, $text)
}
function Test-Result([bool]$ok, $name) {
    if ($ok) { Write-Host "PASS $name" } else { Write-Host "FAIL $name"; $failures.Add($name) }
}
function Invoke-Case([string[]]$arguments, [switch]$ExpectFailure) {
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
        $result = $json | ConvertFrom-Json -Depth 50
        if ($result.Success -ne (!$ExpectFailure) -or ($p.ExitCode -eq 0) -eq $ExpectFailure.IsPresent) {
            throw "$arguments failed expectation: $json"
        }
        $result
    } finally { $p.Dispose() }
}
function Add-Mod($name, $target) {
    Write-Fixture "$game\speed.exe" 'not executable'
    Write-Fixture "$root\mods\$name\$target" $name
    $r = Invoke-Case @('install','--mod',"$root\mods\$name",'--apply','--replace')
    if (!$r.TransactionPath.StartsWith("$root\")) { throw 'Transaction outside fixture' }
    $r.TransactionPath
}

Copy-Item -LiteralPath "$Source\NfsMwModTool.csproj" -Destination $root
foreach ($file in Get-ChildItem -LiteralPath $Source -Filter '*.cs') {
    $code = [IO.File]::ReadAllText($file.FullName) -replace '(?:System\.)?Environment\.GetFolderPath\((?:System\.)?Environment\.SpecialFolder\.LocalApplicationData\)', 'AppContext.BaseDirectory'
    if ($code.Contains('SpecialFolder.LocalApplicationData')) { throw "Unisolated path in $file" }
    Write-Fixture "$root\$($file.Name)" $code
}
Write-Fixture "$root\NuGet.Config" '<configuration><packageSources><clear /></packageSources></configuration>'
dotnet build "$root\NfsMwModTool.csproj" -c Release -v:q -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'Isolated build failed' }

$game = "$root\shared"
$a = Add-Mod A 'scripts\shared\first\a.ini'
$b = Add-Mod B 'scripts\shared\b.ini'
$journal = Get-Content "$b\transaction.json" -Raw | ConvertFrom-Json -AsHashtable
$journal.ExtraMetadata = 'keep'
Write-Fixture "$b\transaction.json" ($journal | ConvertTo-Json -Depth 10)
$r = Invoke-Case @('remove','--transaction',$a)
Test-Result ((Get-Content "$b\transaction.json" -Raw | ConvertFrom-Json).ExtraMetadata -eq 'keep') 'shared directory handoff preserves unrelated journal data'
Test-Result (!(Test-Path "$game\scripts\shared\first") -and [IO.File]::ReadAllText("$game\scripts\shared\b.ini") -eq 'B') 'remove prunes private child and keeps second owner'
$null = Invoke-Case @('forget','--transaction',$a)
$r = Invoke-Case @('rollback','--transaction',$b)
Test-Result ($r.RemovedDirectories -contains 'scripts' -and !(Test-Path "$game\scripts")) 'last owner prunes shared parents after creator forgotten'

$game = "$root\disabled"
[void][IO.Directory]::CreateDirectory("$game\scripts")
$a = Add-Mod A 'scripts\shared\first\a.ini'
$null = Invoke-Case @('disable','--transaction',$a)
Test-Result (!(Test-Path "$game\scripts\shared") -and (Test-Path "$game\scripts")) 'disable preserves empty original root'
$null = Invoke-Case @('enable','--transaction',$a)
Test-Result ([IO.File]::ReadAllText("$game\scripts\shared\first\a.ini") -eq 'A') 'enable restores directories and bytes'
$null = Invoke-Case @('remove','--transaction',$a)
Test-Result (!(Test-Path "$game\scripts\shared") -and (Test-Path "$game\scripts")) 'remove after re-enable'

$game = "$root\player"
$a = Add-Mod A 'scripts\shared\first\a.ini'
Write-Fixture "$game\scripts\shared\first\player.ini" 'player'
Write-Fixture "$game\MWMM-Saves\NFS Most Wanted\fake\fake" 'save'
[void][IO.Directory]::CreateDirectory("$game\scripts\unknown")
[void][IO.Directory]::CreateDirectory("$game\mods")
$null = Invoke-Case @('remove','--transaction',$a)
Test-Result ((Test-Path "$game\scripts\unknown") -and (Test-Path "$game\mods") -and
    [IO.File]::ReadAllText("$game\scripts\shared\first\player.ini") -eq 'player' -and
    [IO.File]::ReadAllText("$game\MWMM-Saves\NFS Most Wanted\fake\fake") -eq 'save') 'player files, unknown folders, mods and saves retained'

$game = "$root\rain"
Write-Fixture "$game\dinput8.dll" 'fixture'
$a = Add-Mod Rain 'scripts\NFSMostWanted.XboxRainDroplets.asi'
$cfg = 'scripts\NFSMostWanted.XboxRainDroplets.cfg'
Write-Fixture "$game\$cfg" 'custom'
$r = Invoke-Case @('remove','--transaction',$a)
Test-Result ($r.RetainedFiles -contains $cfg -and [IO.File]::ReadAllText("$game\$cfg") -eq 'custom') 'generated Xbox Rain settings reported and preserved'

$game = "$root\recreated"
$a = Add-Mod A 'scripts\shared\first\a.ini'
$null = Invoke-Case @('disable','--transaction',$a)
[void][IO.Directory]::CreateDirectory("$game\scripts\shared")
$null = Invoke-Case @('enable','--transaction',$a)
$null = Invoke-Case @('remove','--transaction',$a)
Test-Result ((Test-Path "$game\scripts\shared") -and !(Test-Path "$game\scripts\shared\first")) 'player-created parent after disable is not reclaimed'

$game = "$root\reverse"
$a = Add-Mod A 'scripts\shared\first\a.ini'
$b = Add-Mod B 'scripts\shared\b.ini'
$null = Invoke-Case @('remove','--transaction',$b)
Test-Result ((Test-Path "$game\scripts\shared\first\a.ini")) 'reverse order preserves creator'
$null = Invoke-Case @('remove','--transaction',$a)
Test-Result (!(Test-Path "$game\scripts")) 'creator removed last'

$game = "$root\same-target"
$a = Add-Mod A 'scripts\shared\first\a.ini'
$b = Add-Mod C 'scripts\shared\first\a.ini'
$null = Invoke-Case @('disable','--transaction',$a)
Test-Result ([IO.File]::ReadAllText("$game\scripts\shared\first\a.ini") -eq 'C') 'disable leaves shared target owned by second mod'
$null = Invoke-Case @('disable','--transaction',$b)
Test-Result (!(Test-Path "$game\scripts")) 'last disable prunes parents of shared file'
$null = Invoke-Case @('enable','--transaction',$b)
$null = Invoke-Case @('remove','--transaction',$a)
$null = Invoke-Case @('remove','--transaction',$b)
Test-Result (!(Test-Path "$game\scripts")) 'surviving owner re-enabled independently'

$game = "$root\conflict"
$a = Add-Mod A 'scripts\shared\first\a.ini'
Write-Fixture "$game\scripts\shared\first\a.ini" 'edited'
$r = Invoke-Case @('remove','--transaction',$a) -ExpectFailure
Test-Result (!$r.RemovedDirectories -and [IO.File]::ReadAllText("$game\scripts\shared\first\a.ini") -eq 'edited') 'failed removal keeps edits'

$game = "$root\raw"
$a = Add-Mod A 'scripts\shared\first\a.ini'
$record = Get-Content "$a\transaction.json" -Raw | ConvertFrom-Json
$record.State = 'writing-assets'
$record.CreatedDirectories += 'unknown'
[void][IO.Directory]::CreateDirectory("$game\unknown")
Write-Fixture "$a\transaction.json" ($record | ConvertTo-Json -Depth 10)
$r = Invoke-Case @('rollback','--transaction',$a)
Test-Result (!(Test-Path "$game\scripts") -and (Test-Path "$game\unknown")) 'raw rollback only prunes recorded target ancestors'

$game = "$root\junction"
$a = Add-Mod A 'scripts\shared\first\a.ini'
Move-Item -LiteralPath "$game\scripts\shared" -Destination "$root\other"
$junction = New-Item -ItemType Junction -Path "$game\scripts\shared" -Target "$root\other"
try {
    $null = Invoke-Case @('remove','--transaction',$a) -ExpectFailure
    Test-Result ((Get-Item -LiteralPath $junction.FullName).LinkType -eq 'Junction' -and
        [IO.File]::ReadAllText("$root\other\first\a.ini") -eq 'A') 'junction and destination untouched'
} finally { [IO.Directory]::Delete($junction.FullName, $false) }

if ($failures.Count) { throw "$($failures.Count) cleanup regressions failed" }
