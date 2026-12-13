<#
.SYNOPSIS
Builds the NX MCP host add-in (NxMcpHost.dll) against the installed NX.

NX locks a loaded DLL until it exits, so close NX before rebuilding the host.
Operations (ops\*.cs) are compiled by the host itself and need no rebuild: call nx_reload.
#>
param(
    [string]$NxRoot = $(if ($env:UGII_BASE_DIR) { $env:UGII_BASE_DIR } else { 'C:\Program Files\Siemens\NX2506' }),
    [string]$OutputDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'nx_user\startup')
)
$ErrorActionPreference = 'Stop'
$managed = Join-Path $NxRoot 'NXBIN\managed'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$out = Join-Path $OutputDirectory 'NxMcpHost.dll'
$args = @('/nologo', '/target:library', '/optimize+', '/debug:pdbonly', '/warn:4', "/out:$out")
foreach ($a in 'NXOpen.dll', 'NXOpen.UF.dll', 'NXOpenUI.dll', 'NXOpen.Utilities.dll') {
    $args += "/reference:$(Join-Path $managed $a)"
}
$args += '/reference:System.Windows.Forms.dll', '/reference:System.Web.Extensions.dll', '/reference:Microsoft.CSharp.dll'
$args += (Join-Path $PSScriptRoot 'NxMcpHost.cs')
& $csc @args
if ($LASTEXITCODE -ne 0) { throw "csc.exe failed with exit code $LASTEXITCODE" }
Write-Output $out
