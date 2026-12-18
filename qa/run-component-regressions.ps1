#requires -Version 7.3
# Supply a previously verified components directory (binary/active, vlt/active) and 7-Zip 26.06.
# Only the isolated CLI is launched. Component binaries are data, never executed.
param(
    [Parameter(Mandatory)][string]$ComponentsDirectory,
    [Parameter(Mandatory)][string]$SevenZipDirectory,
    [string]$ScratchRoot = ([IO.Path]::GetTempPath())
)
$ErrorActionPreference = 'Stop'
$repo = (Get-Item -LiteralPath "$PSScriptRoot\..").FullName
$root = [IO.Directory]::CreateDirectory((Join-Path $ScratchRoot "mwmm-components-$([guid]::NewGuid().ToString('N'))")).FullName
$build = "$root\cli"
$cli = "$build\bin\Release\net10.0\NfsMwModTool.dll"
$failures = [Collections.Generic.List[string]]::new()
Write-Host "Fixture: $root"

function Write-Sample([string]$path, [string]$text = 'sample') {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path, $text)
}

function Confirm-Result([bool]$ok, [string]$name) {
    if ($ok) { Write-Host "PASS $name" }
    else { $failures.Add($name); Write-Host "FAIL $name" }
}

function Invoke-Fixture([string[]]$arguments, [int[]]$codes = @(0)) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.WorkingDirectory = $build
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    foreach ($key in 'TEMP','TMP','DOTNET_CLI_HOME','NUGET_PACKAGES','APPDATA','LOCALAPPDATA','USERPROFILE') {
        $start.Environment[$key] = $root
    }
    $start.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $start.Environment['DOTNET_NOLOGO'] = '1'
    $start.Environment['MWMM_COMPONENTS_DIR'] = "$root\components"
    $start.Environment['MWMM_QA_SAVES_ROOT'] = "$root\saves"
    foreach ($arg in $arguments) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -notin $codes) { throw "$arguments returned $($process.ExitCode) $output" }
        $output
    }
    finally { $process.Dispose() }
}

# Redirect known folders in the private copy. Use a text fixture for the pinned TexWizard plugin.
$wizard = 'synthetic TexWizard'
$wizardHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($wizard)))
foreach ($file in Get-ChildItem -LiteralPath "$repo\NfsMwModTool" -Filter '*.cs' -File) {
    $code = [IO.File]::ReadAllText($file.FullName) -replace '(?:System\.)?Environment\.GetFolderPath\(', 'QaEnvironment.GetFolderPath('
    $code = $code.Replace('Process.GetProcessesByName("speed")', 'Array.Empty<Process>()')
    if ($file.Name -eq 'MostWantedPackages.cs') {
        $code = $code -replace '(?<=WizardHash = ")[A-F0-9]{64}', $wizardHash
    }
    Write-Sample "$build\$($file.Name)" $code
}
Write-Sample "$build\QaEnvironment.cs" @'
static class QaEnvironment
{
    public static string GetFolderPath(Environment.SpecialFolder folder) =>
        folder == Environment.SpecialFolder.LocalApplicationData
            ? Path.Combine(AppContext.BaseDirectory, "qa-state")
            : throw new InvalidOperationException("Unexpected profile access.");
}
'@
Copy-Item -LiteralPath "$repo\NfsMwModTool\NfsMwModTool.csproj" -Destination $build
Write-Sample "$build\NuGet.Config" '<configuration><packageSources><clear /></packageSources></configuration>'
Invoke-Fixture @('build','-c','Release','--disable-build-servers','-p:NuGetAudit=false')
Write-Sample "$build\bin\Release\net10.0\tools\binary-host\NfsMwBinaryHost.exe" 'presence marker'
Write-Sample "$build\bin\Release\net10.0\tools\vlt\NfsMwVltHost.Net48.exe" 'presence marker'

foreach ($kind in 'binary','vlt') {
    $id = [IO.File]::ReadAllText("$ComponentsDirectory\$kind\active")
    if ($id -notmatch '^[0-9a-f]{32}$') { throw "Invalid $kind reference" }
    $payload = "$root\$kind-source"
    Copy-Item -LiteralPath "$ComponentsDirectory\$kind\$id" -Destination $payload -Recurse
    $pointer = "$root\components\$kind\active"
    $archive = "$root\$kind.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $archive)
    $status = Invoke-Fixture @($cli,'import-component','--kind',$kind,'--archive',$archive,'--json') | ConvertFrom-Json
    $active = [IO.File]::ReadAllText($pointer)
    $ready = if ($kind -eq 'binary') { $status.Binary } else { $status.VltEd }
    Confirm-Result $ready "$kind verified payload accepted"
    $adapter = if ($kind -eq 'binary') { 'binary-host\NfsMwBinaryHost.exe' } else { 'vlt\NfsMwVltHost.Net48.exe' }
    $hostFile = Join-Path (Split-Path $cli) "tools\$adapter"
    [IO.File]::Move($hostFile, "$hostFile.held")
    try {
        $missing = Invoke-Fixture @($cli,'components','--json') | ConvertFrom-Json
        $result = Invoke-Fixture @($cli,'import-component','--kind',$kind,'--archive',$archive,'--json') @(0,1) | ConvertFrom-Json
        $available = if ($kind -eq 'binary') { $missing.Binary } else { $missing.VltEd }
        Confirm-Result (!$available -and $result.Success -eq $false -and
            ($result.Errors -join ' ').Contains([IO.Path]::GetFileName($adapter)) -and
            [IO.File]::ReadAllText($pointer) -ceq $active -and
            [IO.Directory]::GetDirectories("$root\components\$kind").Length -eq 1) "$kind missing MWMM adapter preserves active version"
    } finally { [IO.File]::Move("$hostFile.held", $hostFile) }
    $damaged = if ($kind -eq 'binary') { 'Endscript.dll','mainkeys\mostwanted.txt' } else { 'NFS-VltEd.exe' }
    foreach ($file in $damaged) {
        $bad = "$root\$([IO.Path]::GetFileName($file)).zip"
        $original = [IO.File]::ReadAllBytes("$payload\$file")
        if ($file -eq 'Endscript.dll') { Write-Sample "$payload\$file" '' }
        else { [IO.File]::AppendAllText("$payload\$file", 'changed') }
        [IO.Compression.ZipFile]::CreateFromDirectory($payload, $bad)
        [IO.File]::WriteAllBytes("$payload\$file", $original)
        $result = Invoke-Fixture @($cli,'import-component','--kind',$kind,'--archive',$bad,'--json') @(0,1) | ConvertFrom-Json
        Confirm-Result ($result.Success -eq $false -and $result.Errors.Count -gt 0 -and
            [IO.File]::ReadAllText($pointer) -ceq $active -and
            [IO.Directory]::GetDirectories("$root\components\$kind").Length -eq 1) "damaged $file rejected before activation"
    }
}
$vltPointer = "$root\components\vlt\active"
$previousVlt = [IO.File]::ReadAllText($vltPointer)
Write-Sample "$root\legacy\tools\UserHashes.txt" ''
Copy-Item -LiteralPath "$root\vlt-source\NFS-VltEd.exe" -Destination "$root\legacy\tools\1NFS-VltEd.exe"
[IO.Compression.ZipFile]::CreateFromDirectory("$root\legacy", "$root\legacy.zip")
$status = Invoke-Fixture @($cli,'import-component','--kind','vlt','--archive',"$root\legacy.zip",'--json') | ConvertFrom-Json
Confirm-Result ($status.VltEd -and [IO.File]::ReadAllText($vltPointer) -cne $previousVlt) 'verified renamed VltEd inside wrapper folder accepted'

function Invoke-Mod([string]$command, [string]$mod) {
    $options = @($cli,$command,'--game',$game,'--mod',$mod,'--json','--replace')
    if ($command -ne 'plan') { $options += '--apply' }
    Invoke-Fixture $options @(0,2) | ConvertFrom-Json
}

function New-Pack([string]$name) {
    $base = "$root\$name"
    Write-Sample "$base\game\speed.exe" 'text marker'
    Write-Sample "$base\old\Pack\dinput8.dll" 'old loader'
    Write-Sample "$base\old\Pack\scripts\NFSMWUnlimiter.asi" 'old unlimiter'
    Write-Sample "$base\new\Pack\scripts\UnlimiterData\car.ini" 'new'
    $base
}

$base = New-Pack 'missing'
$game = "$base\game"
$old = Invoke-Mod install "$base\old\Pack"
if (!$old.Success -or !$old.TransactionPath.StartsWith("$build\")) { throw 'Expected isolated installation' }
$plan = Invoke-Mod plan "$base\new\Pack"
Confirm-Result ($plan.Blocked -and $plan.Conflicts -match 'dinput8.dll' -and $plan.Conflicts -match 'NFSMWUnlimiter.asi') 'plan detects loss of both dependencies'
$update = Invoke-Mod upgrade "$base\new\Pack"
Confirm-Result (!$update.Success -and $update.TransactionState -eq 'installed' -and
    [IO.File]::ReadAllText("$game\dinput8.dll") -ceq 'old loader' -and
    [IO.File]::ReadAllText("$game\scripts\NFSMWUnlimiter.asi") -ceq 'old unlimiter' -and
    !(Test-Path -LiteralPath "$game\scripts\UnlimiterData\car.ini")) 'upgrade rejected before old files are removed'

$base = "$root\plugin"
$game = "$base\game"
Write-Sample "$game\speed.exe"
Write-Sample "$base\new\Other\scripts\demo.asi"
Write-Sample "$base\old\Other\dinput8.dll"
if (!(Invoke-Mod install "$base\old\Other").Success) { throw 'Cannot seed loader' }
$plan = Invoke-Mod plan "$base\new\Other"
Confirm-Result ($plan.Blocked -and $plan.Conflicts -match 'dinput8.dll') 'standalone ASI cannot lose its loader'

foreach ($provided in 'dinput8.dll','scripts\NFSMWUnlimiter.asi') {
    $base = New-Pack ([IO.Path]::GetFileName($provided))
    $game = "$base\game"
    Write-Sample "$base\new\Pack\$provided"
    if (!(Invoke-Mod install "$base\old\Pack").Success) { throw "Cannot seed $provided" }
    $plan = Invoke-Mod plan "$base\new\Pack"
    $missing = if ($provided -eq 'dinput8.dll') { 'NFSMWUnlimiter.asi' } else { 'dinput8.dll' }
    Confirm-Result ($plan.Blocked -and $plan.Conflicts.Count -eq 1 -and
        $plan.Conflicts[0].Contains($missing)) "supplying $provided still requires $missing"
}

foreach ($case in 'original','other-owner','bundled') {
    $base = New-Pack $case
    $game = "$base\game"
    if ($case -eq 'original') {
        Write-Sample "$game\NFSMWUnlimiter.asi"
        Write-Sample "$game\dinput8.dll" 'original'
    } elseif ($case -eq 'other-owner') {
        Write-Sample "$base\Shared\scripts\NFSMWUnlimiter.asi"
        Write-Sample "$base\Shared\dinput8.dll"
        if (!(Invoke-Mod install "$base\Shared").Success) { throw 'Cannot seed shared dependencies' }
    } else {
        Write-Sample "$base\new\Pack\scripts\NFSMWUnlimiter.asi"
        Write-Sample "$base\new\Pack\dinput8.dll"
    }
    if (!(Invoke-Mod install "$base\old\Pack").Success) { throw "Cannot install $case" }
    $plan = Invoke-Mod plan "$base\new\Pack"
    $update = Invoke-Mod upgrade "$base\new\Pack"
    Confirm-Result (!$plan.Blocked -and $update.Success -and (Test-Path -LiteralPath "$game\dinput8.dll") -and
        ((Test-Path -LiteralPath "$game\NFSMWUnlimiter.asi") -or (Test-Path -LiteralPath "$game\scripts\NFSMWUnlimiter.asi"))) "$case dependency survives upgrade"
}

foreach ($case in 'no-wizard','wrong-wizard','bad-config','restored-config') {
    $game = "$root\$case\game"
    $pack = "$root\$case\old\Textures"
    $next = "$root\$case\new\Textures"
    Write-Sample "$game\speed.exe"
    Write-Sample "$game\dinput8.dll"
    if ($case -ne 'no-wizard') {
        Write-Sample "$game\scripts\TexWizard.asi" $(if ($case -eq 'wrong-wizard') { 'wrong' } else { $wizard })
        Write-Sample "$game\scripts\TexWizard.json" $(if ($case -eq 'bad-config') { 'invalid' } else { '{"packs":["Keep"]}' })
    }
    Write-Sample "$pack\scripts\TexWizard.asi" $wizard
    Write-Sample "$pack\scripts\TexWizard.json" '{"packs":[]}'
    if (!(Invoke-Mod install $pack).Success) { throw "Cannot seed $case" }
    foreach ($shader in 'CAR','GLOSSYWINDOW','PARTICLES','SCREENFILTER','SKYBOX','TREE','WORLDNOFOG','WORLDNORMALMAPNOFOG','WORLDNORMALMAP','WORLDPRELIT','WORLDREFLECT','WORLD') {
        Write-Sample "$next\shaders\IDI_$($shader)_FX"
    }
    foreach ($asset in 'scripts\SunSet.asi','scripts\SunSetData\Config.yml','scripts\yaml-cpp.dll','TexturePacks\SunSet\meta.json','TexturePacks\SunSet\TEXTURES.BIN') {
        Write-Sample "$next\$asset"
    }
    $plan = Invoke-Mod plan $next
    $update = Invoke-Mod upgrade $next
    if ($case -eq 'restored-config') {
        Confirm-Result (!$plan.Blocked -and $update.Success -and
            ([IO.File]::ReadAllText("$game\scripts\TexWizard.json") | ConvertFrom-Json).packs -contains 'Keep') 'SunSet keeps packs from the restored configuration'
    } else {
        Confirm-Result ($plan.Blocked -and $plan.Conflicts -match 'TexWizard' -and !$update.Success -and
            $update.TransactionState -eq 'installed' -and $update.TransactionPath -ne '') "$case blocked before removing TexWizard"
    }
}

# Exercise the packaging script with synthetic build products. Only the SDK calls are stubbed.
function Test-PublicPackage {
    $package = "$root\package"
    $tools = "$package\7zip"
    $runtime = "$package\runtime"
    [void][IO.Directory]::CreateDirectory($package)
    Copy-Item -LiteralPath "$repo\package-portable.ps1" -Destination $package
    Copy-Item -LiteralPath "$repo\LICENSE" -Destination $package
    [void][IO.Directory]::CreateDirectory($tools)
    foreach ($file in '7z.exe','7z.dll','License.txt') {
        Copy-Item -LiteralPath "$SevenZipDirectory\$file" -Destination $tools
    }
    function dotnet {
        if ($args[0] -eq 'msbuild') { $runtime }
        Set-Variable -Scope 1 -Name LASTEXITCODE -Value 0
    }
    Write-Sample "$package\NfsMwModTool\bin\Release\net10.0\win-x64\publish\NfsMwModTool.exe"
    Write-Sample "$package\NfsMwModTool.NewGui\bin\Release\net10.0-windows\win-x64\publish\MWMM.exe"
    Write-Sample "$package\NfsMwModTool.NewGui\Assets\LUCIDE-LICENSE.txt"
    foreach ($name in 'NfsMwVltHost.Net48.exe','NfsMwVltHost.Net48.exe.config') { Write-Sample "$package\NfsMwVltHost.Net48\bin\Release\net48\$name" }
    Write-Sample "$package\NfsMwBinaryHost\bin\Release\net10.0\win-x86\publish\NfsMwBinaryHost.exe"
    foreach ($name in 'SVG-3.4.8.txt','ExCSS-4.2.3.txt','Onest-OFL.txt') { Write-Sample "$package\third-party\$name" }
    foreach ($name in 'LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') { Write-Sample "$runtime\microsoft.netcore.app.runtime.win-x86\10.0.16\$name" }
    $previousTemp, $previousTmp = $env:TEMP, $env:TMP
    try {
        $env:TEMP = $env:TMP = $root
        if ([IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -ne $root) { throw 'Temp is not isolated' }
        $null = & "$package\package-portable.ps1" -OutputArchive "$package\valid.zip" -SevenZipDirectory $tools -PublicBeta
        Confirm-Result (Test-Path -LiteralPath "$package\valid.zip") 'verified 7-Zip pair packages successfully'
        foreach ($file in '7z.dll','7z.exe') {
            [IO.File]::AppendAllText("$tools\$file", 'changed')
            $blocked = $false
            try { $null = & "$package\package-portable.ps1" -OutputArchive "$package\$file.zip" -SevenZipDirectory $tools -PublicBeta }
            catch { if ($_.Exception.Message -notmatch '7-Zip') { throw }; $blocked = $true }
            Confirm-Result ($blocked -and !(Test-Path -LiteralPath "$package\$file.zip")) "public release rejects modified $file with unchanged version"
            Copy-Item -LiteralPath "$SevenZipDirectory\$file" -Destination $tools -Force
        }
    }
    finally { $env:TEMP, $env:TMP = $previousTemp, $previousTmp }
}
Test-PublicPackage
if ($failures.Count) { throw "$($failures.Count) failed checks: $($failures -join ', ')" }
