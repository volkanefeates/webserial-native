# WebSerial Native — Ultra Düşük Gecikmeli Web ↔ Seri Port Motoru

> 🌐 [English](README.md) | **Türkçe**

Herhangi bir web sitesinden veya web uygulamasından (Chrome, Edge, Firefox, Safari, React, Vue, Electron, Web Worker) **USB-TTL / USB-CDC seri portlara milisaniye altı gecikmeyle (`~0.3 ms`) ve yüksek veri hızında** erişim sağlayan, **sıfır bağımlılıklı, protokolden bağımsız** yerel Windows x64 seri port motoru ve JavaScript/TypeScript SDK'sı.

> **Bu proje nedir (ve ne değildir)?** Bu bir donanımsal USB-UART dönüştürücü **değildir**. Web uygulamalarının bilgisayara bağlı seri cihazlarla konuşurken yaşadığı Chrome Web Serial API darboğazını ortadan kaldırıp doğrudan Win32 Overlapped I/O + `TCP_NODELAY` ikili WebSocket hattı sunan yerel bir **Web ↔ COM Port hızlandırma motorudur**.

- **Tek dosya ~64 KB native x64 `.exe`** — Python, Node.js veya harici runtime kurulumu gerektirmez (Windows'un yerleşik 64-bit `csc.exe` derleyicisiyle derlenir).
- **Sanal loopback RTT (`VIRTUAL_LOOPBACK`):** `p50 = 0.11 ms` · `p99 = 0.25 ms` · **~88–135 MB/s** sürekli aktarım kapasitesi.
- **Gerçek USB-TTL donanım ölçümü (`WCH CH343` @ 3 Mbps):** `1 B` gidiş–dönüş **`p50 = 0.32 ms`**, `64 B` **`p50 = 0.63 ms`**, 128 KB PRBS testinde **`0` bit hatası**.

---

## Bu Proje Neden Doğdu? (Yaşanan Gerçek Sorunlar ve Önüne Geçtikleri)

Tarayıcı tabanlı yer kontrol istasyonları, CAN-USB hata ayıklayıcıları, LoRa telemetri ve gerçek zamanlı (RT) kumanda arayüzleri geliştirirken standart **Web Serial API** ve tarayıcı mimarisi sahada kritik sorunlar üretiyor. Bu motor tam olarak şu gerçek problemleri çözmek için sıfırdan tasarlandı:

### 1. Tarayıcı IPC + Ana İş Parçacığı Gecikmesi ve Jitter (`+6–20 ms`)
- **Yaşanan sorun:** Web Serial API'de her bayt `USB sürücüsü → Chromium Browser Process → Mojo IPC → JS ReadableStream → Ana İş Parçacığı` yolunu izler. Sayfada canlı grafik, harita, tablo veya log güncellenirken (DOM reflow) seri porta verilecek yanıtlar kolayca **10–30 ms** gecikir. Yarı-çift-yönlü (half-duplex) RF/LoRa sistemlerinde bu sapma paket çakışmasına ve bağlantı kopmasına yol açar.
- **Çözüm:** Seri port doğrudan Win32 `kernel32.dll` **Overlapped I/O** ile `High` öncelikli ayrı bir native süreçte yönetilir. `ReadIntervalTimeout = MAXDWORD` + `ReadTotalTimeoutMultiplier = MAXDWORD` deseni sayesinde ilk bayt çekirdek tamponuna düştüğü an **0 ms bekleme** ile uyanılır ve veri ham TCP soketi (`TCP_NODELAY`) üzerinden saf ikili (binary) WebSocket çerçevesiyle aktarılır (JSON/Base64 yok).

### 2. Arka Plan Sekme Kısması (`~1000 ms`) ve Windows `15.6 ms` Timer Adımı
- **Yaşanan sorun:** Chrome, sekme arka plana alındığında veya başka bir pencereyle örtüldüğünde ana iş parçacığı zamanlayıcılarını ~1 saniyeye kadar kısar; ayrıca Windows'un varsayılan zamanlayıcı çözünürlüğü `15.6 ms`'dir. Zamanlamaya duyarlı protokollerde paketler birikip tek seferde fırlar.
- **Çözüm:** Motor tarayıcıdan bağımsız native süreçte `timeBeginPeriod(1)` (1 ms OS çözünürlüğü) ve `Stopwatch` mikro-saniye sayacıyla çalışır. `sdk/webserial-native.js` hiçbir DOM (`window`/`document`) nesnesine bağlı olmadığından doğrudan bir **Web Worker** içinde de çalıştırılabilir.

### 3. Web Serial `WritableStream` Kalıcı Kilitlenmesi (`errored`)
- **Yaşanan sorun:** Web Serial API'de tek bir `writer.write()` hatası tüm `port.writable` akışını kalıcı olarak `errored` durumuna sokar. Okuma döngüsü sağlam kalıp telemetri gelmeye devam ederken (bağlantı varmış gibi görünürken) gönderilen hiçbir komut donanıma ulaşmaz; kullanıcı sayfayı yenilemek zorunda kalır.
- **Çözüm:** Overlapped RX ve TX birbirinden tamamen izole thread'lerde çalışır. Tek bir yazma hatası okuma akışını bozmaz; istemciye anlık `TX_ACK` hata kodu döner. Port kapanıp yeniden açılırken Windows sürücülerinin (CH340/FTDI) handle'ı geç bırakmasına karşı `5 × 200 ms` geçici hata retry mekanizması dahildir.

### 4. Donanım Akış / Hazır Pinlerinde (CTS / DSR / AUX) Polling Kör Penceresi
- **Yaşanan sorun:** LoRa (ör. E220 `AUX` pini) veya donanım el sıkışmalı cihazlarda hazır olmayan modüle yazılan veri **sessizce kaybolur**. Web Serial'da pinler yalnızca `getSignals()` ile birkaç ms'lik async polling yaparak okunabilir; her sorgu ayrı bir IPC gidiş-dönüşü ekler.
- **Çözüm:** Motor `CTS`, `DSR`, `DCD` ve `RI` pinlerini Win32 **`WaitCommEvent` donanım kesmesiyle** izler. `port.writeGated()` çağrıldığında pin bekleme ve mikro-saniyelik oturma süresi (`settleUs`) tarayıcıya hiç dönmeden doğrudan yerel çekirdekte tamamlanır.

### 5. Yüksek Hızlı Yazmalarda Adaptör FIFO Taşması ve Veri Bozulması
- **Yaşanan sorun:** Özellikle 2 Mbps USB-CAN adaptörleri, bootloader/IAP yazılım yükleyicileri veya küçük UART tamponlu MCU'lara tarayıcıdan ardışık paketler basıldığında Chrome çerçeveleri birleştirip tek seferde yazar; adaptör FIFO'su taşar ve bloklar bozulur.
- **Çözüm:** Motor içinde protokolden bağımsız **`minGapUs`** (ardışık yazmalar arası mikro-saniye hassasiyetli boşluk) ve **`maxChunkBytes`** (isteğe bağlı sabit parça boyutu) politikaları tanımlanabilir.

### 6. Gizli Windows Darboğazları: FTDI `16 ms` `LatencyTimer` ve USB Selective Suspend
- **Yaşanan sorun:** FTDI USB-TTL adaptörleri Windows'ta varsayılan **16 ms** `LatencyTimer` ile gelir — küçük paketlerde sürücü tek başına 16 ms'ye kadar bekletir. Ayrıca Windows'un *USB Selective Suspend* güç tasarrufu özelliği uzun süreli çalışmalarda COM portunu hata vermeden sessizce dondurabilir.
- **Çözüm:** SetupAPI üzerinden bağlı tüm COM portlarının çipseti, VID/PID bilgisi ve FTDI `LatencyTimer` değeri otomatik okunup `> 1 ms` ise tarayıcıya uyarı bayrağı (`latencyWarning: true`) dönülür. Yanındaki [optimize-usb-latency.ps1](optimize-usb-latency.ps1) aracı tek komutla `LatencyTimer = 1 ms` yapar ve USB Selective Suspend'i kapatır.

### 7. Tarayıcı, İzin Penceresi ve Tek-Sekme Kısıtları
- **Yaşanan sorun:** Web Serial yalnızca masaüstü Chrome/Edge'de çalışır, her sayfa açılışında kullanıcı tıklamasıyla manuel port izni ister ve aynı COM portunu aynı anda iki sekme/araç paylaşamaz.
- **Çözüm:** Yerel WebSocket (`127.0.0.1`) üzerinden **Chrome, Edge, Firefox, Safari** ve canlı **HTTPS** sitelerde (W3C secure context + CORS + Chrome PNA başlıklarıyla) çalışır; çoklu COM portu, çoklu sekme paylaşımı ve USB tak-çıkar (`ports_changed`) bildirimleri destekler.

### 8. Geliştirme ve Stres Testlerinde Kapatılan Derin Sistem Hataları
- **Win32 Overlapped IRP Bellek Yarışı:** Hızlı ardışık aç/kapa (baud taraması) sırasında çekirdek IRP'si tamamlanmadan stack/unpinned tamponun serbest kalması riski; `GCHandleType.Pinned` tamponlar, unmanaged `OVERLAPPED` yapıları ve kapanışta `CancelIoEx` + `GetOverlappedResult(..., wait: true)` sırasıyla kökten kapatıldı (3 Mbps'te 27 ardışık aç/kapa stres testinden sıfır hatayla geçti).
- **`SpinWait.SpinOnce()` 15.6 ms Taşması:** .NET `SpinOnce()` belirli tekrardan sonra `Thread.Sleep(1)` çağırarak 1 ms hedefini 15+ ms'ye taşırabiliyordu; son bekleme aşaması saf CPU `Thread.SpinWait` ile değiştirilerek alt-milisaniye zamanlama doğrulandı.
- **Çift Süreç Port Çakışması:** Windows'ta `ReuseAddress` yerine `ExclusiveAddressUse = true` kullanılarak ikinci bir örneğin aynı portu sessizce devralması engellendi.

---

## Mimari

```mermaid
flowchart LR
    HW["USB-TTL / USB-CDC<br/>(CH343, CP2102, FTDI, STM32)"]
    WIN["Windows Kernel Serial<br/>(Overlapped ReadFile/WriteFile<br/>+ WaitCommEvent)"]
    BRG["WebSerialNative.exe (x64)<br/>High Priority · timeBeginPeriod(1)<br/>RX Framing · TX Pacing · Pin Gating"]
    WS["Raw TCP Socket<br/>TCP_NODELAY · Binary WS<br/>(/ws · /raw · /sdk · --static)"]
    WEB["Herhangi Bir Web Sitesi / Worker<br/>Chrome · Edge · Firefox · Safari<br/>React · Vue · Vanilla JS"]

    HW <--> WIN
    WIN <--> BRG
    BRG <--> WS
    WS <--> WEB
```

---

## Hangi Alanlarda Yararlıdır?

| Alan | Sağladığı Avantaj |
|---|---|
| **İnsansız Araçlar (İKA / İHA / ROV) & Yer Kontrol İstasyonları** | LoRa / RF half-duplex bağlantılarda milisaniye altı yanıt, donanım kesmeli `AUX → CTS` kontrolü, arka plan sekme kısmasından etkilenmeme. |
| **CAN-USB İzleme & Firmware Güncelleme (IAP / Bootloader)** | 2–3 Mbps baud hızında `0` bit hatası; `minGapUs` ile adaptör FIFO taşması olmadan kararlı flash yükleme. |
| **Robotik, Motor Sürücü & CNC / 3D Yazıcı Panelleri** | Gerçek zamanlı acil durdurma (E-STOP), joystick/klavye komutlarında minimum jitter, Web Worker ile 3D görselleştirmeden bağımsız I/O. |
| **Endüstriyel Otomasyon (Modbus RTU / RS-485 / Sensör)** | Protokolden bağımsız `idleGap` paketleme, `delimiter` (`\n`) satır birleştirme, 7/24 uzun süreli çalışma kararlılığı. |
| **Yüksek Hızlı Veri Toplama (LiDAR, IMU, GPS/RTK, USB-CDC)** | 64 KB çekirdek tamponu + isteğe bağlı RX `coalesceUs` mikro-gruplama ile yüksek bant genişliği ve düşük CPU/GC yükü. |
| **Gömülü Sistem Geliştirme Araçları (STM32, ESP32, Arduino, RP2040)** | DTR/RTS kontrolü, çoklu port aynı anda izleme, aynı portu birden fazla tarayıcı sekmesinde paylaşabilme. |

---

## Ölçülen Gerçek Donanım ve Benchmark Sonuçları

### 1. Motor + WebSocket Alt Sınır Ölçümü (`VIRTUAL_LOOPBACK`)
| Test | Sonuç |
|---|---|
| **WS Binary Ping (200 tur)** | `min = 0.094 ms` · **`p50 = 0.111 ms`** · **`p99 = 0.246 ms`** |
| **RT 64 B Loopback + `TX_ACK` (200 tur)** | `min = 0.113 ms` · **`p50 = 0.153 ms`** · **`p99 = 0.364 ms`** |
| **Yüksek Hızlı Sürekli Aktarım (8 MB)** | **88.6 – 134.8 MB/s** (`709 – 1,079 Mbps`) |

### 2. Gerçek Fiziksel USB-TTL Donanım Ölçümü (`WCH CH343`, `TX ↔ RX` Jumper)

**Otomatik Baud Taraması (`40 × 64 B` RT + `16 KB` PRBS `0x00..0xFF` bütünlük doğrulaması — 3× arka arkaya tam tur):**

| Baud Hızı | 64 B `min` | 64 B `p50` | 64 B `p99` | Gerçek Hız | Bit Hatası |
|---|---|---|---|---|---|
| `115,200` | `6.04 ms` | `6.15 ms` | `6.63 ms` | `11.3 KB/s` (%100 hat) | `0` |
| `230,400` | `3.19 ms` | `3.29 ms` | `3.44 ms` | `22.5 KB/s` (%100 hat) | `0` |
| `460,800` | `1.78 ms` | `1.91 ms` | `2.13 ms` | `45.0 KB/s` (%100 hat) | `0` |
| `921,600` | `1.08 ms` | `1.16 ms` | `1.43 ms` | `89.9 KB/s` (%100 hat) | `0` |
| `1,000,000` | `1.00 ms` | `1.10 ms` | `1.22 ms` | `97.3 KB/s` | `0` |
| `1,500,000` | `0.76 ms` | `0.89 ms` | `1.17 ms` | `145.7 KB/s` | `0` |
| `2,000,000` | `0.63 ms` | `0.77 ms` | `1.12 ms` | `193.2 KB/s` | `0` |
| **`3,000,000`** | **`0.53 ms`** | **`0.63 ms`** | **`0.87 ms`** | **`284.7 KB/s` (128 KB)** | **`0`** |

**Paket Boyutuna Göre Gerçek Donanım Gecikmesi (`3,000,000 baud`, 50 tur/boyut):**

| Boyut | Fiziksel Tel | Ölçülen `min` | Ölçülen `p50` | Ölçülen `p99` | Bozuk Paket |
|---|---|---|---|---|---|
| **1 B** | `0.00 ms` | `0.23 ms` | **`0.32 ms`** | `0.52 ms` | `0` |
| **8 B** | `0.03 ms` | `0.28 ms` | **`0.35 ms`** | `0.49 ms` | `0` |
| **32 B** | `0.11 ms` | `0.37 ms` | **`0.48 ms`** | `0.66 ms` | `0` |
| **64 B** | `0.21 ms` | `0.53 ms` | **`0.63 ms`** | `0.87 ms` | `0` |
| **256 B** | `0.85 ms` | `1.17 ms` | **`1.26 ms`** | `1.95 ms` | `0` |

---

## Hızlı Başlangıç

### 1. Derleme ve Çalıştırma (Windows 10/11, Ek Kurulum Gerektirmez)
```bat
build.bat
start.bat
```
*(İsterseniz kendi web projenizin klasörünü Python/Node sunucusu olmadan doğrudan aynı `.exe` üzerinden sunabilirsiniz: `bin\WebSerialNative.exe --port 8765 --static C:\proje\dist`)*

### 2. FTDI Adaptör Kullanıyorsanız (Opsiyonel ama Kritik)
FTDI çiplerinin varsayılan `16 ms` gecikmesini `1 ms`'ye çekmek ve USB Selective Suspend'i kapatmak için PowerShell'i **Yönetici** olarak açıp çalıştırın:
```powershell
.\optimize-usb-latency.ps1 -Apply
```

---

## Herhangi Bir Web Projesine Entegrasyon

### 1. Modüler JS / TS SDK (`/ws` — Önerilen)
`sdk/webserial-native.js` (ve TypeScript için `sdk/webserial-native.d.ts`) sıfır bağımlılıklıdır. Projenize kopyalayabilir veya doğrudan çalışan motordan import edebilirsiniz (`http://127.0.0.1:8765/sdk/webserial-native.js`):

```js
import { WebSerialNative } from './sdk/webserial-native.js';

// Motorun açık olup olmadığını <50 ms içinde kontrol et
const health = await WebSerialNative.probe();

const engine = new WebSerialNative('ws://127.0.0.1:8765/ws');
await engine.connect();

// Takılı USB-Seri portları listele (VID/PID, çipset ve FTDI gecikme uyarısı dahil)
const ports = await engine.listPorts();

const port = await engine.open('COM9', {
  baudRate: 115200,
  framing: { mode: 'raw', coalesceUs: 0 }, // 0 = en düşük RT gecikme
  tx: { minGapUs: 0, maxChunkBytes: 0 },   // isteğe bağlı yazma aralığı / parçalama
});

port.onData((bytes, meta) => {
  // bytes: sıfır-kopya Uint8Array görünümü, meta.timestampUs: kernel µs zaman damgası
  console.log(bytes, meta.timestampUs);
});

port.onSignals((pins) => {
  // Win32 WaitCommEvent donanım kesmesi: { cts, dsr, dcd, ri, changed, timestampUs }
});

port.write(new Uint8Array([0xAA, 0x55, 0x01]));
```

### 2. Donanım Pin Kontrollü (CTS / DSR) Gerçek Zamanlı Yazma
```js
const ack = await port.writeGated(packetBytes, {
  waitPin: 'cts',     // 'cts' veya 'dsr'
  invertPin: false,   // varsayılan: pin HIGH iken hazır
  settleUs: 2000,     // donanım oturma süresi (µs, hassas spin-wait)
  timeoutMs: 300,
});
console.log(`Pin bekleme: ${ack.waitUs} µs, yazma: ${ack.writeUs} µs`);
```

### 3. RX Paketleme ve TX Zamanlama Seçenekleri
```js
// Yüksek veri hızı (RX 500 µs mikro-gruplama)
await port.configure({ framing: { mode: 'raw', coalesceUs: 500, maxFrameBytes: 32768 } });

// Ayırıcı tabanlı (örn. '\n' ile biten satırlar tek WS çerçevesinde teslim edilir)
await port.configure({ framing: { mode: 'delimiter', delimiterHex: '0A' } });

// Sessizlik boşluğu (hat 2 ms boş kalınca biriken paketi tek parça teslim eder)
await port.configure({ framing: { mode: 'idleGap', idleGapUs: 2000 } });

// Küçük FIFO'lu cihazlar için ardışık yazmalar arası 1 ms boşluk
await port.configure({ tx: { minGapUs: 1000, maxChunkBytes: 0 } });
```

### 4. Sıfır SDK — Tek Satır Başlıksız Ham Mod (`/raw`)
```js
const ws = new WebSocket('ws://127.0.0.1:8765/raw?com=COM6&baud=2000000&minGapMs=1');
ws.binaryType = 'arraybuffer';
// İlk metin mesajı "OK" (veya "ERR:...") gelir; ardından tüm binary mesajlar ham seri port baytlarıdır.
```

### 5. Mevcut Web Serial (`navigator.serial`) Koduna 1 Satırda Geçiş
```js
import { BridgeSerialAdapter } from './sdk/webserial-native.js';

const serial = new BridgeSerialAdapter('ws://127.0.0.1:8765/ws');
const port = await serial.requestPort('COM9');
await port.open({ baudRate: 115200 });
// port.readable, port.writable, port.getSignals(), port.setSignals(), port.close() Web Serial uyumludur.
```

---

## İkili (Binary) Tel Protokolü (`/ws`)

Veri yolunda JSON veya Base64 kullanılmaz; tüm çok baytlı sayılar little-endian'dır:

| Opcode | Yön | Biçim |
|---|---|---|
| `0x01` `RX_DATA` | Motor → Tarayıcı | `[0x01][portId:u8][flags:u8][rsv:u8][tsUs:u64][payload...]` |
| `0x02` `TX_DATA` | Tarayıcı → Motor | `[0x02][portId:u8][txFlags:u8][seq:u8][settleUs:u16][timeoutMs:u16][payload...]` |
| `0x03` `PIN_EVENT` | Motor → Tarayıcı | `[0x03][portId:u8][pinMask:u8][changedMask:u8][tsUs:u64]` |
| `0x04` `TX_ACK` | Motor → Tarayıcı | `[0x04][portId:u8][status:u8][seq:u8][waitUs:u32][writeUs:u32]` |
| `0x05` `PING/PONG` | Çift Yönlü | `[0x05][clientMs:f64][bridgeUs:u64]` |

---

## Komut Satırı ve Güvenlik Seçenekleri

Varsayılan olarak yalnızca `127.0.0.1` arayüzünü dinler. Sadece belirli web sitelerinin erişmesine izin vermek için `--allow-origin` ve/veya `--token` kullanabilirsiniz:

```text
WebSerialNative.exe [seçenekler]
  --host <ip>              Dinlenecek IP (varsayılan: 127.0.0.1)
  --port <num>             TCP portu (varsayılan: 8765)
  --token <secret>         WebSocket bağlantısında ?token=<secret> zorunluluğu
  --allow-origin <liste>   Virgülle ayrılmış izinli Origin listesi (örn. "null,http://localhost:5173,https://sitem.com")
  --static <klasör>        İsteğe bağlı: web uygulamasını doğrudan / altından sunar
  --idle-exit <dakika>     Hiç istemci yokken N dakika sonra otomatik kapanır (0 = açık kalır)
  --no-virtual             Dahili VIRTUAL_LOOPBACK test portunu gizler
```

## Doğrulama Testleri

```powershell
# Sanal loopback gecikme, framing, TX pacing, /raw ve hız testi (donanım gerekmez)
python tests/benchmark_test.py 8765

# Gerçek USB-TTL (TX↔RX jumper) oto-baud taraması, paket boyutu ve PRBS bit-hata testi
python tests/hw_test.py 8765 COM3
```

## Lisans

[MIT](LICENSE)
