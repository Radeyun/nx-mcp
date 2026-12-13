<#
.SYNOPSIS
One-step setup of nx-mcp: Python sidecar, NX add-in, NX autostart and Claude Code registration.

.DESCRIPTION
Safe to run again at any time (after git pull, after moving the folder, after an NX update).
Easiest: double-click install.cmd. From a terminal:
    powershell -ExecutionPolicy Bypass -File .\install.ps1

.PARAMETER NxRoot
NX install folder. Found automatically under C:\Program Files\Siemens when omitted.
.PARAMETER NoClaude
Do not register the server in Claude Code.
.PARAMETER NoAutostart
Do not set UGII_USER_DIR (load the add-in by hand with File > Execute > NX Open instead).
#>
param(
    [string]$NxRoot,
    [switch]$NoClaude,
    [switch]$NoAutostart
)
$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot

function Step([string]$m) { Write-Host ''; Write-Host "==> $m" -ForegroundColor Cyan }
function Ok([string]$m) { Write-Host "    $m" -ForegroundColor Green }
function Note([string]$m) { Write-Host "    $m" -ForegroundColor Yellow }
function HasNx([string]$dir) { return $dir -and (Test-Path (Join-Path $dir 'NXBIN\managed\NXOpen.dll')) }

$restartNx = $false

# ---------------------------------------------------------------- 1. Siemens NX
Step 'Looking for Siemens NX'
if (-not $NxRoot) {
    if (HasNx $env:UGII_BASE_DIR) {
        $NxRoot = $env:UGII_BASE_DIR
    } else {
        $found = Get-ChildItem 'C:\Program Files\Siemens' -Directory -ErrorAction SilentlyContinue |
            Where-Object { HasNx $_.FullName } | Sort-Object Name -Descending | Select-Object -First 1
        if ($found) { $NxRoot = $found.FullName }
    }
}
if (-not (HasNx $NxRoot)) {
    throw "Siemens NX was not found. Run again with the NX folder, e.g.:  install.ps1 -NxRoot 'D:\Siemens\NX2506'"
}
Ok "NX: $NxRoot"

# ---------------------------------------------------------------- 2. Python
Step 'Checking Python (3.10 or newer)'
$py = $null
foreach ($c in @(@{ exe = 'py'; args = @('-3') }, @{ exe = 'python'; args = @() })) {
    if (-not (Get-Command $c.exe -ErrorAction SilentlyContinue)) { continue }
    $a = $c.args
    $v = & $c.exe @a -c "import sys; print('%d.%d' % sys.version_info[:2])" 2>$null
    if ($LASTEXITCODE -eq 0 -and $v -and ([version]"$v" -ge [version]'3.10')) { $py = $c; break }
}
if (-not $py) {
    throw 'Python 3.10+ was not found. Install it from https://www.python.org/downloads/ (tick "Add python.exe to PATH"), then run this again.'
}
Ok "Python $v"

# ---------------------------------------------------------------- 3. Sidecar (MCP server)
Step 'Installing the MCP server into .venv'
$venv = Join-Path $repo '.venv'
$vpy = Join-Path $venv 'Scripts\python.exe'
if ((Test-Path $vpy) -and -not (& $vpy -c "print(1)" 2>$null)) {
    Note 'Existing .venv is broken (folder moved?), recreating it'
    Remove-Item -Recurse -Force $venv
}
if (-not (Test-Path $vpy)) {
    $a = $py.args
    & $py.exe @a -m venv $venv
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the virtual environment.' }
}
& $vpy -m pip install --disable-pip-version-check --quiet -e (Join-Path $repo 'sidecar')
if ($LASTEXITCODE -ne 0) { throw 'pip install failed (see the messages above).' }
Ok "MCP server: $vpy -m nxmcp.server"

# ---------------------------------------------------------------- 4. NX add-in
Step 'Building the NX add-in (NxMcpHost.dll)'
$startup = Join-Path $repo 'nx_user\startup'
Get-ChildItem $startup -Filter '*.old' -ErrorAction SilentlyContinue | Remove-Item -ErrorAction SilentlyContinue
foreach ($f in 'NxMcpHost.dll', 'NxMcpHost.pdb') {
    $p = Join-Path $startup $f
    if (-not (Test-Path $p)) { continue }
    try { [IO.File]::Open($p, 'Open', 'ReadWrite', 'None').Close() }
    catch {
        # NX keeps a loaded add-in locked; a locked file can still be renamed.
        Rename-Item $p ("$f." + (Get-Date -Format 'yyyyMMddHHmmss') + '.old')
        $restartNx = $true
    }
}
$dll = & (Join-Path $repo 'host\build.ps1') -NxRoot $NxRoot
Ok "Add-in: $dll"

# ---------------------------------------------------------------- 5. NX autostart
$userDir = Join-Path $repo 'nx_user'
if ($NoAutostart) {
    Note 'Autostart skipped. In NX: File > Execute > NX Open (Ctrl+U) and pick the DLL above.'
} else {
    Step 'Loading the add-in automatically when NX starts (UGII_USER_DIR)'
    $cur = [Environment]::GetEnvironmentVariable('UGII_USER_DIR', 'User')
    $ours = $cur -and (Test-Path (Join-Path $cur 'startup\NxMcpHost.dll'))
    if ($cur -and ($cur -ne $userDir) -and -not $ours) {
        Note "UGII_USER_DIR is already set to '$cur' (another NX customisation), left unchanged."
        Note "Load the add-in by hand instead: NX > File > Execute > NX Open (Ctrl+U) > $dll"
    } else {
        if ($cur -ne $userDir) {
            [Environment]::SetEnvironmentVariable('UGII_USER_DIR', $userDir, 'User')
            $restartNx = $true
        }
        Ok "UGII_USER_DIR = $userDir"
    }
}

# ---------------------------------------------------------------- 6. Claude
if (-not $NoClaude) {
    Step 'Registering the server in Claude Code (name "nx")'
    if (Get-Command claude -ErrorAction SilentlyContinue) {
        $existing = (& claude mcp get nx 2>&1 | Out-String)
        if ($existing -match 'Command:' -and $existing -notmatch 'nxmcp') {
            Note 'Claude Code already has a different server called "nx"; left unchanged. Remove it with:  claude mcp remove nx -s user'
        } else {
            & claude mcp remove nx -s user 2>&1 | Out-Null
            & claude mcp add nx -s user -- $vpy -m nxmcp.server | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'claude mcp add failed.' }
            Ok 'Registered for all your Claude Code projects.'
        }
    } else {
        Note 'Claude Code CLI not found. For Claude Desktop add this to claude_desktop_config.json under "mcpServers":'
    }
    $snippet = @{ nx = @{ command = $vpy; args = @('-m', 'nxmcp.server') } } | ConvertTo-Json -Depth 4
    if (-not (Get-Command claude -ErrorAction SilentlyContinue)) { Write-Host $snippet }
}

# ---------------------------------------------------------------- done
Write-Host ''
Write-Host 'Done.' -ForegroundColor Green
if ($restartNx) { Write-Host '  * Restart NX so it loads the new add-in.' -ForegroundColor Yellow }
Write-Host '  * In NX the status bar shows "NX MCP ready" once the add-in is running.'
Write-Host '  * Start a new Claude session and ask: "check nx_status".'
