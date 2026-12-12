@echo off
rem Builds, installs and starts Bassment. Runs install.ps1 whatever the PowerShell script policy is.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
