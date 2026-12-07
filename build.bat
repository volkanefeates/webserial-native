@echo off
setlocal
cd /d "%~dp0"

set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo [HATA] Windows .NET Framework 64-bit csc.exe bulunamadi: %CSC%
    exit /b 1
)

if not exist bin mkdir bin

echo Derleniyor: bin\UsbSerialBridge.exe (x64, optimize+)...
"%CSC%" /nologo /optimize+ /platform:x64 /target:exe ^
  /reference:System.Web.Extensions.dll ^
  /out:bin\UsbSerialBridge.exe ^
  src\Program.cs src\NativeSerial.cs src\PortManager.cs src\WebSocketServer.cs src\BridgeProtocol.cs

if errorlevel 1 (
    echo [HATA] Derleme basarisiz!
    exit /b 1
)

echo [TAMAM] bin\UsbSerialBridge.exe hazir.
endlocal
