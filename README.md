# WebSerial Native — Ultra-Low-Latency Web-to-Serial Engine

> 🌐 **English** | [Türkçe](README.tr.md)

A **zero-dependency, protocol-agnostic native Windows x64 serial engine and JavaScript/TypeScript SDK** that bypasses browser Web Serial API bottlenecks, letting **any web application** (Chrome, Edge, Firefox, Safari, React, Vue, Electron, Web Workers) talk to USB-TTL / USB-CDC serial hardware at **sub-millisecond latency (`~0.3 ms`)** and **multi-Mbps throughput**.

> **What this is (and isn't):** This is **not** a hardware USB-to-UART converter. It is a lightweight local **Web ↔ COM Port accelerator** that replaces the slow, Chrome-only Web Serial I/O path with direct Win32 Overlapped I/O and raw `TCP_NODELAY` binary WebSockets.

- **Single ~64 KB native x64 `.exe`** — requires **no Python, Node.js, or external runtime** (compiles with Windows' built-in 64-bit `csc.exe`).
- **Software loopback RTT (`VIRTUAL_LOOPBACK`):** `p50 = 0.11 ms` · `p99 = 0.25 ms` · **88–135 MB/s** sustained streaming capacity.
- **Measured real USB-TTL hardware (`WCH CH343` @ 3 Mbps):** `1 B` round-trip **`p50 = 0.32 ms`**, `64 B` **`p50 = 0.63 ms`**, **0 bit errors** across 128 KB PRBS integrity tests.

---

## Why This Exists: Real-World Problems Encountered & Solved

While building browser-based ground control stations, CAN-USB debuggers, half-duplex LoRa telemetry links, and real-time robot controllers, Chrome's built-in **Web Serial API** repeatedly hit hard platform limits. This engine was built from scratch to eliminate every one of them:

### 1. Browser IPC + Main-Thread Latency & Jitter (`+6–20 ms`)
- **The problem:** Every byte in Web Serial traverses `USB Driver → Chromium Browser Process → Mojo IPC → JS ReadableStream → Renderer Main Thread`. Whenever the web page renders live charts, maps, tables, or logs (DOM reflow), real-time serial replies easily slip by **10–30 ms**. On half-duplex RF/LoRa channels, that jitter causes air collisions and dropped links.
- **The fix:** Serial I/O runs in a `High`-priority native process using direct Win32 `kernel32.dll` **Overlapped I/O** (`ReadFile`/`WriteFile`). Using the Win32 `ReadIntervalTimeout = MAXDWORD` + `ReadTotalTimeoutMultiplier = MAXDWORD` idiom, the RX thread sleeps at 0% CPU when idle and wakes in **0 ms** on the very first byte, pushing raw binary WebSocket frames over a **`TCP_NODELAY`** socket (no JSON, no Base64).

### 2. Background Tab Throttling (`~1000 ms`) & Windows `15.6 ms` Timer Tick
- **The problem:** When a Chrome tab is minimized or covered by another window, main-thread timers are throttled to ~1 second; additionally, Windows' default scheduler tick is `15.6 ms`. Timing-sensitive loops burst and stall.
- **The fix:** The native engine runs completely outside the browser lifecycle with `timeBeginPeriod(1)` (1 ms OS timer resolution) and microsecond `Stopwatch` timestamps. `sdk/webserial-native.js` has **zero DOM dependencies** (`window`/`document`-free) and runs natively inside a **Web Worker**.

### 3. Permanent Web Serial `WritableStream` Lockups (`errored`)
- **The problem:** In Web Serial, a single rejected `writer.write()` puts `port.writable` into a permanent `errored` state. Telemetry keeps arriving (making the link look "connected"), while every outgoing command silently fails until the port is torn down or the page is reloaded.
- **The fix:** Overlapped RX and TX run on completely independent threads. A single write error never poisons the RX loop and reports exact failure status via binary `TX_ACK`. Port open includes a `5 × 200 ms` transient retry loop to survive slow Windows CH340/FTDI driver handle releases.

### 4. Hardware Flow / Ready Pin Polling Blind Spot (`CTS` / `DSR` / `AUX`)
- **The problem:** Devices like E220 LoRa modules (`AUX` pin) silently drop bytes written while busy. Web Serial only exposes modem lines via async `getSignals()` polling (typically 5 ms intervals + IPC overhead per poll).
- **The fix:** The engine monitors `CTS`, `DSR`, `DCD`, and `RI` via hardware interrupt-driven Win32 **`WaitCommEvent`**. Calling `port.writeGated()` executes both the pin wait and microsecond settle (`settleUs`) natively inside the engine with zero browser round-trips.

### 5. Adapter FIFO Overflows on High-Speed Writes & Bootloader Flashing
- **The problem:** Blasting back-to-back frames from Chrome to 2 Mbps USB-CAN adapters, IAP firmware flashers, or small-FIFO MCUs causes the browser to coalesce writes and overflow the adapter's UART buffer, corrupting transfer blocks.
- **The fix:** Protocol-agnostic **`minGapUs`** (microsecond-accurate inter-write spacing) and **`maxChunkBytes`** (optional fixed write chunking) policies run directly in the native TX thread.

### 6. Hidden Windows Bottlenecks: FTDI `16 ms` `LatencyTimer` & USB Selective Suspend
- **The problem:** FTDI adapters ship on Windows with a default **16 ms** `LatencyTimer`, adding up to 16 ms of hidden delay to every small packet. Windows *USB Selective Suspend* can also silently freeze long-running COM connections without raising a disconnect event.
- **The fix:** SetupAPI discovery automatically inspects every COM port's VID/PID, chipset, and FTDI `LatencyTimer`, flagging `latencyWarning: true` when `> 1 ms`. The included [optimize-usb-latency.ps1](optimize-usb-latency.ps1) script sets `LatencyTimer = 1 ms` and disables USB Selective Suspend in one command.

### 7. Browser Lock-In, Manual Permission Prompts & Single-Tab Limit
- **The problem:** Web Serial only works in desktop Chrome/Edge, demands a manual permission dialog on every session, and prevents two tabs or tools from observing the same COM port.
- **The fix:** Works across **Chrome, Edge, Firefox, Safari**, and hosted **HTTPS** sites (W3C `127.0.0.1` secure context + CORS + Chrome Private Network Access headers), supporting hot-plug `ports_changed` events, multiple open COM ports, and multi-tab sharing.

### 8. Low-Level System Bugs Caught & Eliminated During Stress Testing
- **Win32 Overlapped IRP Memory Race:** Rapid open/close cycles (baud sweeping) exposed the classic Win32 overlapped race where cancelling an I/O request before kernel IRP completion can touch unpinned managed buffers or stack `OVERLAPPED` structs. Fixed permanently with `GCHandleType.Pinned` buffers, unmanaged `Marshal.AllocHGlobal` `OVERLAPPED` structs, and strict `CancelIoEx` → `GetOverlappedResult(..., wait: true)` teardown (verified across 27 consecutive rapid open/close cycles up to 3 Mbps with 0 crashes).
- **`.NET SpinWait.SpinOnce()` 15.6 ms Overshoot:** `SpinOnce()` internally yields to `Thread.Sleep(1)` after ~20 iterations, causing 1 ms pacing gaps to overshoot to 15+ ms. Replaced the final spin phase with pure CPU `Thread.SpinWait` for sub-millisecond accuracy.
- **Duplicate Port Binding on Windows:** Replaced `ReuseAddress` with `ExclusiveAddressUse = true` so a second instance cleanly reports the port is already active instead of silently hijacking sockets.

---

## Architecture

```mermaid
flowchart LR
    HW["USB-TTL / USB-CDC<br/>(CH343, CP2102, FTDI, STM32)"]
    WIN["Windows Kernel Serial<br/>(Overlapped ReadFile/WriteFile<br/>+ WaitCommEvent)"]
    BRG["WebSerialNative.exe (x64)<br/>High Priority · timeBeginPeriod(1)<br/>RX Framing · TX Pacing · Pin Gating"]
    WS["Raw TCP Socket<br/>TCP_NODELAY · Binary WS<br/>(/ws · /raw · /sdk · --static)"]
    WEB["Any Web App / Web Worker<br/>Chrome · Edge · Firefox · Safari<br/>React · Vue · Vanilla JS"]

    HW <--> WIN
    WIN <--> BRG
    BRG <--> WS
    WS <--> WEB
```

---

## Where Is It Useful?

| Domain | Why It Matters |
|---|---|
| **Unmanned Vehicles (UGV / UAV / ROV) & Ground Control Stations** | Sub-millisecond half-duplex LoRa / RF replies, interrupt-driven `AUX → CTS` flow control, immune to tab throttling and heavy map/video UIs. |
| **CAN-USB Diagnostics & Firmware Flashing (IAP / Bootloaders)** | Zero bit errors at 2–3 Mbps; microsecond `minGapUs` pacing prevents adapter FIFO overflows during block transfers. |
| **Robotics, Motor Drives & CNC / 3D Printer Dashboards** | Deterministic E-STOP and joystick/keyboard control with minimal jitter; Web Worker support decouples serial I/O from 3D rendering. |
| **Industrial Automation (Modbus RTU / RS-485 / Sensors)** | Protocol-agnostic `idleGap` packet framing, `delimiter` (`\n`) line assembly, and 24/7 stability. |
| **High-Speed Data Acquisition (LiDAR, IMU, RTK-GPS, USB-CDC)** | 64 KB kernel buffers + optional RX `coalesceUs` micro-batching for high bandwidth with minimal GC pressure. |
| **Embedded Dev Tools (STM32, ESP32, Arduino, RP2040)** | Full DTR/RTS reset/boot control, multi-port monitoring, and multi-tab port sharing across any browser. |

---

## Measured Performance Benchmarks

### 1. Engine + Binary WebSocket Baseline (`VIRTUAL_LOOPBACK`)
| Benchmark | Result |
|---|---|
| **WS Binary Ping (200 rounds)** | `min = 0.094 ms` · **`p50 = 0.111 ms`** · **`p99 = 0.246 ms`** |
| **RT 64 B Loopback + `TX_ACK` (200 rounds)** | `min = 0.113 ms` · **`p50 = 0.153 ms`** · **`p99 = 0.364 ms`** |
| **Sustained Streaming (8 MB)** | **88.6 – 134.8 MB/s** (`709 – 1,079 Mbps`) |

### 2. Real Physical USB-TTL Hardware (`WCH CH343`, `TX ↔ RX` Jumper)

**Automated Baud Sweep (`40 × 64 B` RT + `16 KB` PRBS `0x00..0xFF` byte-for-byte verification — 3× consecutive full sweeps):**

| Baud Rate | 64 B `min` | 64 B `p50` | 64 B `p99` | Measured Rate | Bit Errors |
|---|---|---|---|---|---|
| `115,200` | `6.04 ms` | `6.15 ms` | `6.63 ms` | `11.3 KB/s` (100% line rate) | `0` |
| `230,400` | `3.19 ms` | `3.29 ms` | `3.44 ms` | `22.5 KB/s` (100% line rate) | `0` |
| `460,800` | `1.78 ms` | `1.91 ms` | `2.13 ms` | `45.0 KB/s` (100% line rate) | `0` |
| `921,600` | `1.08 ms` | `1.16 ms` | `1.43 ms` | `89.9 KB/s` (100% line rate) | `0` |
| `1,000,000` | `1.00 ms` | `1.10 ms` | `1.22 ms` | `97.3 KB/s` | `0` |
| `1,500,000` | `0.76 ms` | `0.89 ms` | `1.17 ms` | `145.7 KB/s` | `0` |
| `2,000,000` | `0.63 ms` | `0.77 ms` | `1.12 ms` | `193.2 KB/s` | `0` |
| **`3,000,000`** | **`0.53 ms`** | **`0.63 ms`** | **`0.87 ms`** | **`284.7 KB/s` (128 KB)** | **`0`** |

**Packet Size Latency Profile (`3,000,000 baud`, 50 rounds per size):**

| Size | Theoretical Wire Time | `min` | `p50` | `p99` | Corrupted Packets |
|---|---|---|---|---|---|
| **1 B** | `0.00 ms` | `0.23 ms` | **`0.32 ms`** | `0.52 ms` | `0` |
| **8 B** | `0.03 ms` | `0.28 ms` | **`0.35 ms`** | `0.49 ms` | `0` |
| **32 B** | `0.11 ms` | `0.37 ms` | **`0.48 ms`** | `0.66 ms` | `0` |
| **64 B** | `0.21 ms` | `0.53 ms` | **`0.63 ms`** | `0.87 ms` | `0` |
| **256 B** | `0.85 ms` | `1.17 ms` | **`1.26 ms`** | `1.95 ms` | `0` |

---

## Quick Start

### 1. Build & Run (Windows 10/11 — Zero External Dependencies)
```bat
build.bat
start.bat
```
*(Optional: serve your own static web app directly from the same single `.exe` with zero Python/Node server needed: `bin\WebSerialNative.exe --port 8765 --static C:\path\to\app`)*

### 2. FTDI Adapter Latency Optimizer (Optional, Recommended for FTDI)
Run PowerShell as **Administrator** to drop FTDI `LatencyTimer` from `16 ms` to `1 ms` and disable USB Selective Suspend:
```powershell
.\optimize-usb-latency.ps1 -Apply
```

---

## Integrating Into Any Web Project

### 1. Modular JS / TS SDK (`/ws` — Recommended)
Copy `sdk/webserial-native.js` (and `sdk/webserial-native.d.ts` for TypeScript) into your project, or import directly from the running local engine (`http://127.0.0.1:8765/sdk/webserial-native.js`):

```js
import { WebSerialNative } from './sdk/webserial-native.js';

// Fast <50ms check to see if the local engine is running
const health = await WebSerialNative.probe();

const engine = new WebSerialNative('ws://127.0.0.1:8765/ws');
await engine.connect();

// Discover connected COM ports (with VID/PID, chipset & FTDI LatencyTimer diagnostics)
const ports = await engine.listPorts();

const port = await engine.open('COM9', {
  baudRate: 115200,
  framing: { mode: 'raw', coalesceUs: 0 }, // 0 = lowest RT latency
  tx: { minGapUs: 0, maxChunkBytes: 0 },   // optional pacing / chunking
});

port.onData((bytes, meta) => {
  // Zero-copy Uint8Array view + kernel microsecond read timestamp
  console.log(bytes, meta.timestampUs);
});

port.onSignals((pins) => {
  // Interrupt-driven modem line events: { cts, dsr, dcd, ri, changed, timestampUs }
});

port.write(new Uint8Array([0xAA, 0x55, 0x01]));
```

### 2. Hardware-Pin-Gated Real-Time TX (`CTS` / `DSR`)
```js
const ack = await port.writeGated(packetBytes, {
  waitPin: 'cts',     // 'cts' or 'dsr'
  invertPin: false,   // default: ready when pin is logic HIGH
  settleUs: 2000,     // microsecond settle spin-wait inside native engine
  timeoutMs: 300,
});
console.log(`Pin wait: ${ack.waitUs} µs, write: ${ack.writeUs} µs`);
```

### 3. Live RX Framing & TX Pacing Reconfiguration
```js
// High-throughput RX micro-batching (500 µs)
await port.configure({ framing: { mode: 'raw', coalesceUs: 500, maxFrameBytes: 32768 } });

// Line-delimited framing (e.g. '\n' delivered as 1 WS frame per line)
await port.configure({ framing: { mode: 'delimiter', delimiterHex: '0A' } });

// Inter-byte idle gap framing (flushes packet after 2 ms line silence)
await port.configure({ framing: { mode: 'idleGap', idleGapUs: 2000 } });

// Enforce 1 ms spacing between consecutive serial writes (small-FIFO adapters)
await port.configure({ tx: { minGapUs: 1000, maxChunkBytes: 0 } });
```

### 4. Zero-SDK Headerless Raw Mode (`/raw`)
```js
const ws = new WebSocket('ws://127.0.0.1:8765/raw?com=COM6&baud=2000000&minGapMs=1');
ws.binaryType = 'arraybuffer';
// First text frame is "OK" (or "ERR:..."); all subsequent binary frames are raw serial bytes.
```

### 5. Drop-In `navigator.serial` Migration (`BridgeSerialAdapter`)
```js
import { BridgeSerialAdapter } from './sdk/webserial-native.js';

const serial = new BridgeSerialAdapter('ws://127.0.0.1:8765/ws');
const port = await serial.requestPort('COM9');
await port.open({ baudRate: 115200 });
// port.readable, port.writable, port.getSignals(), port.setSignals(), port.close() match Web Serial API.
```

---

## Binary Wire Protocol (`/ws`)

Zero JSON or Base64 on the data path; all multi-byte integers are little-endian:

| Opcode | Direction | Layout |
|---|---|---|
| `0x01` `RX_DATA` | Engine → Browser | `[0x01][portId:u8][flags:u8][rsv:u8][tsUs:u64][payload...]` |
| `0x02` `TX_DATA` | Browser → Engine | `[0x02][portId:u8][txFlags:u8][seq:u8][settleUs:u16][timeoutMs:u16][payload...]` |
| `0x03` `PIN_EVENT` | Engine → Browser | `[0x03][portId:u8][pinMask:u8][changedMask:u8][tsUs:u64]` |
| `0x04` `TX_ACK` | Engine → Browser | `[0x04][portId:u8][status:u8][seq:u8][waitUs:u32][writeUs:u32]` |
| `0x05` `PING/PONG` | Bidirectional | `[0x05][clientMs:f64][bridgeUs:u64]` |

---

## CLI & Security Options

Binds strictly to `127.0.0.1` by default. Lock down access to specific websites with `--allow-origin` and/or `--token`:

```text
WebSerialNative.exe [options]
  --host <ip>              Bind address (default: 127.0.0.1)
  --port <num>             TCP port (default: 8765)
  --token <secret>         Require ?token=<secret> on WebSocket connections
  --allow-origin <list>    Comma-separated allowed Origin headers (e.g. "null,http://localhost:5173,https://app.example.com")
  --static <dir>           Optional: serve a static web app folder directly from /
  --idle-exit <minutes>    Auto-exit after N minutes with 0 connected clients (0 = stay running)
  --no-virtual             Hide the built-in VIRTUAL_LOOPBACK test port
```

## Running Verification Tests

```powershell
# Virtual loopback latency, framing, TX pacing, /raw, and throughput test (no hardware needed)
python tests/benchmark_test.py 8765

# Physical USB-TTL (TX↔RX jumper) auto baud sweep, packet-size profile & PRBS bit-error test
python tests/hw_test.py 8765 COM3
```

## License

[MIT](LICENSE)
