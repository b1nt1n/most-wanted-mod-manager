# Requires PowerShell 7 and the .NET 10 SDK. All CLI state, including ownership, stays in Temp.
$ErrorActionPreference = 'Stop'
$source = Join-Path (Split-Path -Parent $PSScriptRoot) 'NfsMwModTool'
$root = [IO.Directory]::CreateTempSubdirectory('mwmm-cancel-write-').FullName

function Invoke-Fixture([string[]]$arguments, [int]$exitCode, [scriptblock]$duringCopy) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.WorkingDirectory = $root
    $start.CreateNoWindow = $true
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    foreach ($key in 'TEMP','TMP','DOTNET_CLI_HOME','NUGET_PACKAGES','MWMM_COMPONENTS_DIR') {
        $start.Environment[$key] = $root
    }
    $start.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $start.Environment['MWMM_QA_SAVES_ROOT'] = Join-Path $root 'qa-saves'
    $start.Environment['DOTNET_NOLOGO'] = '1'
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $output = $process.StandardOutput.ReadToEndAsync()
    try {
        if ($duringCopy) { & $duringCopy }
    }
    finally {
        $process.WaitForExit()
        $actual = $process.ExitCode
        $process.Dispose()
    }
    $text = $output.GetAwaiter().GetResult()
    if ($actual -ne $exitCode) { throw "Expected exit $exitCode, got $actual. $text" }
    $text
}

try {
    # On Windows setting LOCALAPPDATA alone does not redirect Environment.GetFolderPath.
    Copy-Item -LiteralPath (Join-Path $source 'NfsMwModTool.csproj') -Destination $root
    foreach ($file in Get-ChildItem -LiteralPath $source -Filter '*.cs') {
        $code = [IO.File]::ReadAllText($file.FullName).Replace(
            'Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)', 'AppContext.BaseDirectory').Replace(
            'System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData)', 'AppContext.BaseDirectory')
        if ($code.Contains('SpecialFolder.LocalApplicationData')) { throw "Unisolated path in $file" }
        if ($file.Name -eq 'InstallEngine.cs') {
            # Edit the first published file just before finalization in the private test build.
            $hook = 'if (finalize) CaptureAfterState(transactionPath);'
            if (!$code.Contains($hook)) { throw 'Missing finalization hook' }
            $code = $code.Replace($hook, @'
            if (finalize && manifest.Name == "checkpoint-fixture")
            {
                var edited = Path.Combine(fullGamePath, "scripts", "x.ini");
                if (Path.GetFileName(fullGamePath) == "deleted") File.Delete(edited);
                else File.WriteAllText(edited, "player-edit");
            }
            if (finalize) CaptureAfterState(transactionPath);
'@)
        }
        [IO.File]::WriteAllText((Join-Path $root $file.Name), $code)
    }
    [IO.File]::WriteAllText("$root\NuGet.Config", '<configuration><packageSources><clear /></packageSources></configuration>')
    Invoke-Fixture @('build','-c','Release','--disable-build-servers','-p:NuGetAudit=false') 0
    $cli = "$root\bin\Release\net10.0\NfsMwModTool.dll"
    $fixture = "$root\checkpoint-fixture"
    [void][IO.Directory]::CreateDirectory("$fixture\scripts")
    [IO.File]::WriteAllText("$fixture\scripts\x.ini", 'mod')
    [IO.File]::WriteAllText("$fixture\scripts\other.ini", 'mod')
    foreach ($mode in 'changed','deleted','identical') {
        $game = "$root\$mode"
        [void][IO.Directory]::CreateDirectory("$game\scripts")
        [IO.File]::WriteAllText("$game\speed.exe", 'fixture')
        $target = "$game\scripts\x.ini"
        [IO.File]::WriteAllText($target, $(if ($mode -eq 'identical') { 'mod' } else { 'original' }))
        $result = Invoke-Fixture @($cli,'install','--game',$game,'--mod',$fixture,'--apply','--replace','--json') 2 | ConvertFrom-Json
        $fileOk = if ($mode -eq 'deleted') { !(Test-Path $target) } else { [IO.File]::ReadAllText($target) -ceq 'player-edit' }
        if (!$fileOk -or $result.Success -or (Test-Path "$game\scripts\other.ini") -or
            $result.TransactionState -eq 'installed' -or ($result.Errors -join ' ') -notmatch 'x\.ini') {
            throw "Unexpected finalization after $mode"
        }
        Write-Host "PASS - finalization protects $mode target and undoes other writes"
    }
    $mod = "$root\mod"
    [void][IO.Directory]::CreateDirectory("$mod\LANGUAGES")
    [void][IO.Directory]::CreateDirectory("$mod\scripts")
    [IO.File]::WriteAllText("$mod\LANGUAGES\English.bin", 'mod-language')
    [IO.File]::WriteAllText("$mod\scripts\a.ini", 'new')
    [IO.File]::WriteAllText("$mod\scripts\b.ini", 'replacement')
    [IO.File]::WriteAllText("$mod\scripts\ready.ini", 'ready')
    # Keep the real asset loop running across the CLI's 200 ms cancellation poll.
    $padding = 512
    foreach ($i in 1..$padding) { [IO.File]::WriteAllText("$mod\scripts\z$i.ini", 'payload') }

    $failures = @()
    foreach ($case in 'locked','clean','edited','guided') {
        $game = "$root\$case"
        [void][IO.Directory]::CreateDirectory("$game\LANGUAGES")
        [void][IO.Directory]::CreateDirectory("$game\scripts")
        [IO.File]::WriteAllText("$game\speed.exe", 'fixture')
        $language = "$game\LANGUAGES\English.bin"
        $added = "$game\scripts\a.ini"
        [IO.File]::WriteAllText($language, 'stock-language')
        [IO.File]::WriteAllText("$game\scripts\b.ini", 'stock-b')
        $arguments = @($cli,'install','--game',$game,'--mod',$mod,'--apply','--replace','--json','--cancel-file',"$game\cancel")
        if ($case -eq 'locked') {
            # On Windows the backup succeeds but publishing b.ini fails after the journal write.
            $lock = [IO.File]::OpenRead("$game\scripts\b.ini")
            try { $result = Invoke-Fixture $arguments 2 | ConvertFrom-Json }
            finally { $lock.Dispose() }
            $journal = Get-Content -Raw -LiteralPath "$($result.TransactionPath)\transaction.json" | ConvertFrom-Json
            if ($journal.State -ne 'rolledback' -or $journal.Files[-1].Target -ne 'scripts\b.ini' -or
                [IO.File]::ReadAllText($language) -ne 'stock-language' -or [IO.File]::ReadAllText("$game\scripts\b.ini") -ne 'stock-b' -or
                @(Get-ChildItem -LiteralPath "$game\scripts" -File).Count -ne 1) { throw 'Failed publish left partial changes' }
            Write-Host 'PASS - failed publish restores earlier files and cleans the temporary file'
            continue
        }
        if ($case -eq 'guided') {
            [IO.File]::WriteAllText("$mod\Install.nfsms", 'file_copy payload.bin scripts\vlt.ini')
            [IO.File]::WriteAllText("$mod\payload.bin", 'vlt')
            $arguments += '--guided'
        }
        $result = Invoke-Fixture $arguments 2 {
            while (![IO.File]::Exists("$game\scripts\ready.ini") -and !$process.HasExited) { Start-Sleep -Milliseconds 2 }
            if ([IO.File]::ReadAllText($language) -ne 'mod-language' -or [IO.File]::ReadAllText($added) -ne 'new') {
                throw "Fixture missed the write in $case"
            }
            if ($case -ne 'clean') {
                [IO.File]::WriteAllText($language, 'user-language')
                [IO.File]::WriteAllText($added, 'user-ini')
            }
            [IO.File]::WriteAllText("$game\cancel", 'cancel')
        } | ConvertFrom-Json
        $tx = $result.TransactionPath
        $journal = Get-Content -Raw -LiteralPath "$tx\transaction.json" | ConvertFrom-Json
        $files = @(Get-ChildItem -LiteralPath "$game\scripts" -File)
        $contents = if (Test-Path -LiteralPath $added) { [IO.File]::ReadAllText($added) } else { 'absent' }
        $lang = [IO.File]::ReadAllText($language)
        Write-Host "$case - state=$($journal.State), copied before cancel=$($journal.Files.Count), language=$lang, ini=$contents, errors=$($result.Errors -join ' | ')"
        if ($result.Success -or $result.Errors -notcontains [OperationCanceledException]::new().Message -or
            $journal.Files.Count -lt 4 -or $journal.Files.Count -ge ($padding + 4) -or
            $result.TransactionState -ne $journal.State -or [IO.File]::ReadAllText("$game\scripts\b.ini") -ne 'stock-b') {
            throw "Incomplete cancellation or rollback in $case"
        }
        if ($case -eq 'clean') {
            if ($journal.State -ne 'rolledback' -or $result.CopiedFiles.Count -ne 0 -or $lang -ne 'stock-language' -or $files.Count -ne 1) {
                throw 'Clean cancellation did not restore the original tree'
            }
            continue
        }
        if ($journal.State -ne 'recovery-required' -or $lang -ne 'user-language' -or $contents -ne 'user-ini' -or $files.Count -ne 2) {
            $failures += $case
            continue
        }
        if ($case -eq 'edited' -and ($result.CopiedFiles -join ',') -ne 'LANGUAGES\English.bin,scripts\a.ini') {
            throw 'The CLI must report only the two unresolved writes'
        }
        $recover = @($cli,'recover','--game',$game,'--transaction',$tx,'--json')
        $null = Invoke-Fixture $recover 2
        if ([IO.File]::ReadAllText($language) -ne 'user-language' -or [IO.File]::ReadAllText($added) -ne 'user-ini') {
            throw "Recovery overwrote an edit in $case"
        }
        [IO.File]::WriteAllText($language, 'mod-language')
        [IO.File]::WriteAllText($added, 'new')
        $null = Invoke-Fixture $recover 0
        $recovered = Get-Content -Raw -LiteralPath "$tx\transaction.json" | ConvertFrom-Json
        if ($recovered.State -ne 'rolledback' -or [IO.File]::ReadAllText($language) -ne 'stock-language' -or [IO.File]::Exists($added)) {
            throw "Could not complete recovery in $case"
        }
    }
    if ($failures) { throw "Cancellation lost edits or reported the wrong state in $($failures -join ', ')" }
    Write-Host 'PASS - cancellation, preservation of user edits and recovery'

    # Real VLT file_copy, then simulate a later interrupted Binary write on the same target.
    $vlt = "$root\vlt"
    [void][IO.Directory]::CreateDirectory($vlt)
    [IO.File]::WriteAllText("$vlt\Install.nfsms", 'file_copy payload.bin LANGUAGES\English.bin')
    [IO.File]::WriteAllText("$vlt\payload.bin", 'vlt-language')
    $installed = Invoke-Fixture @($cli,'install','--game',$game,'--mod',$vlt,'--apply','--guided','--replace','--json') 0 | ConvertFrom-Json
    if ([IO.File]::ReadAllText($language) -ne 'vlt-language') { throw 'VLT copy was not applied' }
    $tx = $installed.TransactionPath
    $journal = Get-Content -Raw -LiteralPath "$tx\transaction.json" | ConvertFrom-Json
    $journal.State = 'resuming-binary'
    [IO.File]::WriteAllText("$tx\transaction.json", ($journal | ConvertTo-Json -Depth 8))
    $snapshot = Get-Content -Raw -LiteralPath "$tx\guided-database.json" | ConvertFrom-Json
    $snapshot.BinaryWriteInProgress = $true
    [IO.File]::WriteAllText("$tx\guided-database.json", ($snapshot | ConvertTo-Json -Depth 8))
    [IO.File]::WriteAllText($language, 'partial-binary-write')
    $null = Invoke-Fixture @($cli,'recover','--game',$game,'--transaction',$tx,'--json') 0
    if ([IO.File]::ReadAllText($language) -ne 'stock-language') { throw 'Binary snapshot was not restored' }
    Write-Host 'PASS - VLT file copy and interrupted Binary snapshot recovery'
}
finally {
    $resolved = (Resolve-Path -LiteralPath $root).ProviderPath
    if ($resolved -ne $root -or (Split-Path -Parent $resolved) -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        (Split-Path -Leaf $resolved) -notlike 'mwmm-cancel-write-*') { throw "Unexpected fixture location $resolved" }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
