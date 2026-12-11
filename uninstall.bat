@echo off
setlocal
set "DST=%SystemRoot%\System32\DVDScreensaver.scr"

reg query "HKCU\Control Panel\Desktop" /v SCRNSAVE.EXE 2>nul | find /i "DVDScreensaver" >nul && (
  reg delete "HKCU\Control Panel\Desktop" /v SCRNSAVE.EXE /f >nul
)

if exist "%DST%" (
  echo Removing DVDScreensaver.scr from System32 - confirm the admin prompt...
  powershell -NoProfile -Command "Start-Process -FilePath cmd.exe -ArgumentList ('/c del /f /q \"' + $env:DST + '\"') -Verb RunAs -Wait -WindowStyle Hidden"
)

reg delete "HKCU\Software\DVDScreensaver" /f >nul 2>&1
if exist "%APPDATA%\DVDScreensaver" rd /s /q "%APPDATA%\DVDScreensaver"

if exist "%DST%" (echo Could not delete the file.) else (echo DVD Screensaver removed.)
timeout /t 4 >nul
