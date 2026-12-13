<#
.SYNOPSIS
Undo install.ps1: remove the Claude Code registration and the NX autostart.
The folder itself is left alone: close NX, then delete it.
.PARAMETER Purge
Also delete %USERPROFILE%\.nxmcp (logs, screenshots, compiled operations).
#>
param([switch]$Purge)
$ErrorActionPreference = 'Stop'
$userDir = Join-Path $PSScriptRoot 'nx_user'

if (Get-Command claude -ErrorAction SilentlyContinue) {
    $existing = (& claude mcp get nx 2>&1 | Out-String)
    if ($existing -match 'nxmcp') {
        & claude mcp remove nx -s user 2>&1 | Out-Null
        Write-Host 'Removed the "nx" server from Claude Code.'
    }
}
if ([Environment]::GetEnvironmentVariable('UGII_USER_DIR', 'User') -eq $userDir) {
    [Environment]::SetEnvironmentVariable('UGII_USER_DIR', $null, 'User')
    Write-Host 'Removed UGII_USER_DIR (NX will no longer load the add-in).'
}
if ($Purge) {
    $state = Join-Path $env:USERPROFILE '.nxmcp'
    if (Test-Path $state) { Remove-Item -Recurse -Force $state; Write-Host "Deleted $state" }
}
Write-Host 'Done. Restart NX, then you can delete this folder.'
