#requires -Version 7.6
param([string]$GuiDll = (Join-Path $PSScriptRoot '..\NfsMwModTool.NewGui\bin\Release\net10.0-windows\NfsMwModTool.NewGui.dll'))
$ErrorActionPreference = 'Stop'

# Exercise the GUI result parser without starting WinForms or a game process.
$service = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $GuiDll).Path).GetType('NfsMwModTool.NewGui.InstallOperationService', $true)
$raw = $service.GetNestedType('MutatingCommandResult', 'NonPublic')
$parse = $service.GetMethod('ParseOutcome', [Reflection.BindingFlags]'NonPublic,Static')

function Test-UpgradeResult([string[]]$errors, [bool]$needsRecovery, [bool]$typed = $false) {
    $body = @{ Success = $false; TransactionState = 'rolledback'; Errors = $errors }
    if ($typed) { $body.RecoveryRequired = $needsRecovery }
    $json = $body | ConvertTo-Json
    $inputResult = [Activator]::CreateInstance($raw, @(2, $json.PSObject.BaseObject, '', $false, $false, $false, $true))
    $result = $parse.Invoke($null, @('upgrade', $inputResult))
    if ($result.Success -or $result.RecoveryRequired -ne $needsRecovery) {
        throw "Expected RecoveryRequired=$needsRecovery for $errors"
    }
    Write-Host "PASS RecoveryRequired=$needsRecovery for $errors"
}

Test-UpgradeResult @('Replacement failed') $false
Test-UpgradeResult @('Replacement failed', 'Previous installation could not be restored: file locked') $true
Test-UpgradeResult @('upgrade failed and recovery also failed: write failed; file locked') $true
Test-UpgradeResult @('Previous version unavailable') $true $true
Test-UpgradeResult @('Replacement was rolled back') $false $true
