# Read-only plan checks for game variants, dependencies and shader selection.
param([string]$Cli = (Join-Path $PSScriptRoot '..\NfsMwModTool\bin\Release\net10.0\NfsMwModTool.exe'))
$ErrorActionPreference = 'Stop'
$Cli = (Get-Item -LiteralPath $Cli).FullName
$root = [IO.Directory]::CreateTempSubdirectory('mwmm-packages-').FullName
$game = "$root\Game"
$previous = $env:MWMM_QA_SAVES_ROOT
function Write-Sample([string]$file, [string]$value = 'test') {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
    [IO.File]::WriteAllText($file, $value)
}
function Check-Plan([string]$source) {
    $json = & $Cli plan --include-inspection --game $game --mod $source --replace --json
    if ($LASTEXITCODE -notin 0,2) { throw "Plan failed: $json" }
    $json | ConvertFrom-Json -Depth 64
}
function Confirm-Result([bool]$ok,[string]$what) {
    if (!$ok) { throw "FAIL $what" }
    "PASS $what"
}
try {
    $env:MWMM_QA_SAVES_ROOT = "$root\saves"
    Write-Sample "$game\speed.exe"
    Write-Sample "$game\dinput8.dll"
    $hud = 'NFSMWHUDAdapter.asi'
    $wide = 'NFSMostWanted.WidescreenFix.asi'
    function Test-HudPair($name,[string[]]$existing,[string[]]$incoming,[bool]$warning) {
        $game = "$root\$name\game"
        $mod = "$root\$name\mod"
        Write-Sample "$game\speed.exe"
        Write-Sample "$game\dinput8.dll"
        foreach ($file in $existing) { Write-Sample "$game\$file" }
        foreach ($file in $incoming) { Write-Sample "$mod\$file" }
        $plan = Check-Plan $mod
        Confirm-Result (!$plan.Blocked -and $plan.Files.Count -and [bool]$plan.HudConflictWarning -eq $warning) "HUD warning $name"
    }
    Test-HudPair 'hud-first' "scripts\$hud" "scripts\$wide" $true
    Test-HudPair 'wide-first' "scripts\$wide" "scripts\$hud" $true
    Test-HudPair 'both' @() @("scripts\$hud","scripts\$wide") $true
    Test-HudPair 'root' $wide.ToUpperInvariant() $hud.ToLowerInvariant() $true
    Test-HudPair 'solo' @() "scripts\$hud" $false
    Test-HudPair 'ini' "scripts\$hud" "scripts\NFSMostWanted.WidescreenFix.ini" $false
    Test-HudPair 'off' "scripts\$wide.disabled" "scripts\$hud" $false
    Test-HudPair 'nested' "scripts\$wide" "scripts\backup\$hud" $false
    Test-HudPair 'unrelated' @("scripts\$hud","scripts\$wide") 'scripts\other.asi' $false
    foreach ($v in 'NFSC','NFSU','NFSU2','NFSPS','NFSMW') {
        foreach ($ext in 'asi','ini') {
            Write-Sample "$root\pack\HD\${v}HDReflections\scripts\${v}HDReflections.$ext"
        }
    }
    $p = Check-Plan "$root\pack"
    Confirm-Result (!$p.Blocked -and $p.Files.Count -eq 2 -and $p.Inspection.Entries.Count -eq 2 -and
        $p.Files.Target -contains 'scripts\NFSMWHDReflections.asi') 'only Most Wanted assets are planned and displayed'
    $p = Check-Plan "$root\pack\HD\NFSCHDReflections"
    Confirm-Result ($p.Blocked -and !$p.Files.Count) 'Carbon alone is not a Most Wanted plugin'
    Write-Sample "$root\other\NFS Carbon\scripts\extra.asi"
    Write-Sample "$root\other\NFS Carbon\setup.nfsms"
    Write-Sample "$root\other\Need for Speed Most Wanted\scripts\extra.asi" 'mw'
    $p = Check-Plan "$root\other"
    Confirm-Result (!$p.Blocked -and $p.Files.Count -eq 1 -and !$p.Inspection.VltScripts.Count) 'other games do not contribute extra scripts'
    Write-Sample "$root\mod\SunSet\scripts\SunSet.asi"
    Write-Sample "$root\mod\SunSet\shaders\IDI_CAR_FX"
    Write-Sample "$root\mod\SunSet\shaders\not-a-shader.exe"
    $p = Check-Plan "$root\mod"
    Confirm-Result ($p.Blocked -and $p.Files.Target -contains 'shaders\IDI_CAR_FX' -and
        $p.Files.Target -notcontains 'shaders\not-a-shader.exe' -and $p.Conflicts -match 'SunSet') 'incomplete shader package is blocked'
    foreach ($shader in 'GLOSSYWINDOW','PARTICLES','SCREENFILTER','SKYBOX','TREE','WORLDNOFOG','WORLDNORMALMAPNOFOG','WORLDNORMALMAP','WORLDPRELIT','WORLDREFLECT','WORLD') {
        Write-Sample "$root\mod\SunSet\shaders\IDI_${shader}_FX"
    }
    Write-Sample "$root\mod\SunSet\TexturePacks\SunSet\meta.json" '{}'
    Write-Sample "$root\mod\SunSet\TexturePacks\SunSet\TEXTURES.BIN"
    Write-Sample "$root\mod\SunSet\scripts\yaml-cpp.dll"
    Write-Sample "$root\mod\SunSet\scripts\SunSetData\Config.yml"
    $p = Check-Plan "$root\mod"
    Confirm-Result ($p.Blocked -and $p.Conflicts -match 'TexWizard' -and
        @($p.Files | Where-Object Target -like 'shaders\*').Count -eq 12) 'all shaders mapped, missing TexWizard blocks the plan'
    Write-Sample "$game\scripts\TexWizard.asi" 'wrong edition'
    Write-Sample "$game\scripts\TexWizard.json" '{"packs":[]}'
    $p = Check-Plan "$root\mod"
    Confirm-Result ($p.Blocked -and $p.Conflicts -match 'TexWizard') 'wrong TexWizard binary is rejected'
    Confirm-Result (!(Test-Path "$game\shaders") -and [IO.File]::ReadAllText("$game\scripts\TexWizard.json") -ceq '{"packs":[]}') 'preview never writes to game files'
} finally {
    $env:MWMM_QA_SAVES_ROOT = $previous
    $dir = Get-Item -LiteralPath $root
    if (!$dir.LinkType -and $dir.FullName -eq $root -and $dir.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $dir.Name -like 'mwmm-packages-*') {
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
