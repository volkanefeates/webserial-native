<#
.SYNOPSIS
  Windows USB-TTL (FTDI LatencyTimer & USB Selective Suspend) gecikme teshis ve optimizasyon araci.
.DESCRIPTION
  FTDI USB-UART adaptorleri Windows'ta varsayilan olarak 16 ms LatencyTimer ile gelir.
  Kucuk RT paketlerinde (LoRa, telemetri, kumanda) bu ayar tek basina 16 ms ek gecikme yaratir.
  Bu script mevcut durumu raporlar; -Apply parametresiyle (Yonetici olarak) LatencyTimer=1 ms yapar.
.EXAMPLE
  .\optimize-usb-latency.ps1
  .\optimize-usb-latency.ps1 -Apply
#>
param(
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'

Write-Host "=== USB-Serial Windows Gecikme Teshisi ===" -ForegroundColor Cyan

$ftdiRoot = 'HKLM:\SYSTEM\CurrentControlSet\Enum\FTDIBUS'
$found = 0

if (Test-Path $ftdiRoot) {
    $devParams = Get-ChildItem -Path $ftdiRoot -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.PSChildName -eq 'Device Parameters' }

    foreach ($dp in $devParams) {
        $props = Get-ItemProperty -Path $dp.PSPath -ErrorAction SilentlyContinue
        if ($null -ne $props.PortName) {
            $found++
            $lat = $props.LatencyTimer
            $status = if ($lat -le 1) { "OK (1 ms)" } else { "YUKSEK ($lat ms -> 1 ms onerilir)" }
            $color = if ($lat -le 1) { "Green" } else { "Yellow" }
            Write-Host ("  {0,-8} LatencyTimer = {1}  ({2})" -f $props.PortName, $status, $dp.PSParentPath) -ForegroundColor $color

            if ($Apply -and $lat -gt 1) {
                try {
                    Set-ItemProperty -Path $dp.PSPath -Name 'LatencyTimer' -Value 1 -Type DWord
                    Write-Host ("    -> {0} LatencyTimer = 1 ms olarak guncellendi! (USB'yi cikarip takin)" -f $props.PortName) -ForegroundColor Green
                } catch {
                    Write-Host ("    -> HATA: Yonetici (Administrator) olarak calistirin! ({0})" -f $_.Exception.Message) -ForegroundColor Red
                }
            }
        }
    }
}

if ($found -eq 0) {
    Write-Host "  Kayitli FTDI COM portu bulunamadi (CP2102/CH340/USB-CDC kullaniyorsaniz bu ayar gerekmez)." -ForegroundColor Gray
}

Write-Host ""
Write-Host "=== USB Selective Suspend (Guc Tasarrufu) ===" -ForegroundColor Cyan
Write-Host "  Not: Windows USB guc tasarrufu, uzun sureli kumanda/telemetri baglantilarinda"
Write-Host "  USB-TTL portunun sessizce donmasina yol acabilir."
if ($Apply) {
    try {
        # Subgroup USB (2a737441-1930-4402-8d77-b2bebba308a3), Setting USB Selective Suspend (48e6b7a6-50f5-4782-a5d4-53bb8f07e226)
        powercfg /SETACVALUEINDEX SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0 | Out-Null
        powercfg /SETDCVALUEINDEX SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0 | Out-Null
        powercfg /SETACTIVE SCHEME_CURRENT | Out-Null
        Write-Host "  -> USB Selective Suspend (AC + Pil) DEVRE DISI birakildi." -ForegroundColor Green
    } catch {
        Write-Host ("  -> powercfg uyarisi: {0}" -f $_.Exception.Message) -ForegroundColor Yellow
    }
} else {
    Write-Host "  Uygulamak icin PowerShell'i Yonetici olarak acip su komutu calistirin:" -ForegroundColor Yellow
    Write-Host "    .\optimize-usb-latency.ps1 -Apply" -ForegroundColor White
}
