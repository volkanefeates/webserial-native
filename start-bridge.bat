@echo off
setlocal
cd /d "%~dp0"

if not exist bin\UsbSerialBridge.exe (
    call build.bat
    if errorlevel 1 exit /b 1
)

echo USB-Serial Ultra-Low-Latency Bridge baslatiliyor...
bin\UsbSerialBridge.exe %*
endlocal
