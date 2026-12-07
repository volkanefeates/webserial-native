@echo off
setlocal
cd /d "%~dp0"

if not exist bin\WebSerialNative.exe (
    call build.bat
    if errorlevel 1 exit /b 1
)

echo WebSerial Native Engine baslatiliyor...
bin\WebSerialNative.exe %*
endlocal
