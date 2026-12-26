@echo off
setlocal
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\Update-App.ps1" -Launch
if errorlevel 1 (
  echo.
  echo Smart Disk HUB could not be updated. Read the message above.
  pause
)
