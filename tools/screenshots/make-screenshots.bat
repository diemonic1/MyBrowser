@echo off
rem Updates SK1.png - SK4.png in the "screenshots" folder (details are in shoot.ps1).
rem Usage: make-screenshots.bat [-Out folder]
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0shoot.ps1" %*
set "CODE=%ERRORLEVEL%"
if not "%CODE%"=="0" echo Failed. Old screenshots are kept.
if "%~1"=="" pause
exit /b %CODE%
