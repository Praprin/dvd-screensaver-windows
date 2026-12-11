@echo off
setlocal
set "SRC=%~dp0DVDScreensaver.scr"
set "DST=%SystemRoot%\System32\DVDScreensaver.scr"

if not exist "%SRC%" (
  echo DVDScreensaver.scr not found next to install.bat
  pause
  exit /b 1
)

powershell -NoProfile -Command "Unblock-File -LiteralPath $env:SRC" >nul 2>&1

echo Copying DVDScreensaver.scr to System32 - confirm the admin prompt...
powershell -NoProfile -Command "Start-Process -FilePath cmd.exe -ArgumentList ('/c copy /y \"' + $env:SRC + '\" \"' + $env:DST + '\"') -Verb RunAs -Wait -WindowStyle Hidden"

if not exist "%DST%" (
  echo Copy failed. Alternative: right-click DVDScreensaver.scr - Install.
  pause
  exit /b 1
)
powershell -NoProfile -Command "Unblock-File -LiteralPath $env:DST" >nul 2>&1

rundll32.exe desk.cpl,InstallScreenSaver "%DST%"
echo Done. Set the wait time in the Screen Saver Settings window and press OK.
timeout /t 4 >nul
