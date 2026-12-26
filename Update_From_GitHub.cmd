@echo off
setlocal
cd /d "%~dp0"
echo Checking GitHub for updates...
git pull --ff-only
if errorlevel 1 (
  echo.
  echo Could not pull updates from GitHub.
  pause
  exit /b 1
)
call "%~dp0Start_SmartDiskHub.cmd"
