@echo off
rem Double-click to install or update nx-mcp.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
echo.
pause
