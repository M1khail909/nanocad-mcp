param([Parameter(Mandatory=$true)][string]$IniPath,[Parameter(Mandatory=$true)][string]$BridgePath,[ValidateSet('Add','Remove')][string]$Mode='Add',[string]$ReplacePath)
try {
    . (Join-Path $PSScriptRoot 'Install.Common.ps1')
    Set-BridgeRegistration $IniPath $BridgePath ($Mode -eq 'Remove') $ReplacePath
    exit 0
} catch {Write-Error $_;exit 1}
