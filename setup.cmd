@echo off
rem Windows refuses to run a downloaded .ps1 by default: this runs setup.ps1 for this once, without changing the policy.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup.ps1" %*
set code=%errorlevel%
rem Opened from the Explorer, the window would close on the last message.
echo %cmdcmdline% | find /i "/c" >nul && if "%~1"=="" pause
exit /b %code%
