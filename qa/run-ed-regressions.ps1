#requires -Version 7.3
param([Parameter(Mandatory)][string]$Cli)
$ErrorActionPreference = 'Stop'
$root = [IO.Directory]::CreateTempSubdirectory('mwmm-ed-plan-').FullName
$game = "$root\game"
$source = "$root\car"
$ini = "$source\ROCKET.ini"
$previous = $env:MWMM_QA_SAVES_ROOT
function Write-Fixture([string]$path, [string]$value = 'test') {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path, $value)
}
function Get-Plan {
    $lines = & $Cli plan --include-inspection --game $game --mod $source --replace --json
    if ($LASTEXITCODE -notin 0,2) { throw "Plan failed $lines" }
    $lines | ConvertFrom-Json -Depth 60
}
function Assert-Ed([bool]$ok,[string]$message) {
    if (!$ok) { throw "FAIL $message" }
    "PASS $message"
}
try {
    $env:MWMM_QA_SAVES_ROOT = "$root\qa-saves"
    Write-Fixture "$game\speed.exe"
    Write-Fixture "$game\dinput8.dll"
    Write-Fixture "$source\ROCKET\GEOMETRY.BIN"
    Write-Fixture "$source\ROCKET\TEXTURES.BIN"
    Write-Fixture "$source\SECONDARY_LOGO_ROCKET.dds"
    Write-Fixture "$source\CARSELECT_MANUFACTURER_NISSAN.dds"
    Write-Fixture "$source\setup.nfsms" @'
copy_node pvehicle 911turbo racers rocket
copy_node frontend a4_32 nissan rocket
update_field pvehicle rocket MODEL Visual ROCKET
update_field pvehicle rocket MODEL Collision ROCKET
'@
    $config = @'
[INFO]
Manufacturer=NISSAN
Class=Racers
Skinnable=1 // supported
DefaultBasePaint=METAL_L1_COLOR21
[SPOILER]
SpoilerSet=SPOILER
[COLLISION]
CopyFrom=A4
[RESOURCES]
Name=Rocket GT
Label=CARNAME_NISSAN_ROCKET
'@
    Write-Fixture $ini $config
    $plan = Get-Plan
    Assert-Ed ($plan.Dependencies -contains 'NFSMW Unlimiter' -and $plan.Blocked -and
        $plan.Inspection.BinaryScripts.Count -eq 1 -and $plan.Conflicts -match 'Unlimiter') 'Ed registration is planned and requires Unlimiter'
    Write-Fixture $ini ($config.Replace('Class=Racers', "Class=Racing"+[Environment]::NewLine+'UsageType=0').Replace('SpoilerSet=SPOILER','SpoilerSet=SPOILER_NULL'))
    Assert-Ed ((Get-Plan).RegisteredCarName -eq 'Rocket GT') 'racer alias and no spoiler override are supported'
    Write-Fixture $ini ($config.Replace('Class=Racers', "Class=Racing"+[Environment]::NewLine+'UsageType=2'))
    Assert-Ed (!(Get-Plan).RegisteredCarName) 'non-racer usage stays blocked'
    Write-Fixture $ini $config
    $originalScript = [IO.File]::ReadAllText("$source\setup.nfsms")
    [IO.File]::Delete("$source\setup.nfsms")
    $incomplete = Get-Plan
    Assert-Ed ($incomplete.Blocked -and $incomplete.Conflicts -match 'Ed The Car Dealer') 'Ed package without its VLT stage cannot copy only the car files'
    Write-Fixture "$source\setup.nfsms" ($originalScript + [Environment]::NewLine + 'update_field pvehicle rocket MODEL Visual WRONG')
    $conflicting = Get-Plan
    Assert-Ed ($conflicting.Blocked -and $conflicting.Conflicts -match 'Ed The Car Dealer') 'conflicting visual model assignments are rejected'
    Write-Fixture "$source\setup.nfsms" $originalScript
    [IO.File]::Delete("$source\CARSELECT_MANUFACTURER_NISSAN.dds")
    Assert-Ed (!(Get-Plan).RegisteredCarName) 'unknown manufacturer without a logo stays blocked'
    Write-Fixture $ini ($config.Replace('NISSAN','TOYOTA'))
    Write-Fixture "$source\setup.nfsms" (([IO.File]::ReadAllText("$source\setup.nfsms")).Replace('nissan','toyota'))
    Assert-Ed ((Get-Plan).RegisteredCarName -eq 'Rocket GT') 'stock manufacturer can use its in-game logo'
    Write-Fixture "$source\setup.nfsms" (([IO.File]::ReadAllText("$source\setup.nfsms")).Replace('toyota','nissan'))
    Write-Fixture "$source\CARSELECT_MANUFACTURER_NISSAN.dds"
    Write-Fixture "$game\scripts\NFSMWUnlimiter.asi"
    foreach ($bad in @($config.Replace('Racers','Traffic'),$config.Replace('A4','..\A4'),
        $config.Replace('NISSAN_ROCKET','NISSAN_OTHER'),$config.Replace('Rocket GT','bad"input'))) {
        Write-Fixture $ini $bad
        $plan = Get-Plan
        Assert-Ed ($plan.Blocked -and $plan.Conflicts -match 'Ed The Car Dealer') 'unsupported Ed input is blocked'
    }
    Write-Fixture $ini $config
    Write-Fixture "$source\setup.nfsms" "copy_node pvehicle a4 racers OTHER"
    $plan = Get-Plan
    Assert-Ed ($plan.Blocked -and $plan.Conflicts -match 'Ed The Car Dealer') 'unrelated VLT data is rejected'
    Assert-Ed (@(Get-ChildItem -LiteralPath $source -Recurse -File -Filter '*.end').Count -eq 0 -and
        !(Test-Path -LiteralPath "$game\CARS")) 'review leaves the original package and game alone'
} finally {
    $env:MWMM_QA_SAVES_ROOT = $previous
    $d=Get-Item -LiteralPath $root
    if ($d.FullName -eq $root -and !$d.LinkType -and $d.Name -like 'mwmm-ed-plan-*' -and
        $d.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        Remove-Item -LiteralPath $d.FullName -Recurse -Force
    }
}
