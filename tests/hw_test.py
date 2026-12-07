import json
import socket
import struct
import sys
import time
import urllib.request
from wsproto import WSConnection, ConnectionType
from wsproto.events import AcceptConnection, BytesMessage, Request, TextMessage

HOST = "127.0.0.1"
PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 8765
TARGET_COM = sys.argv[2] if len(sys.argv) > 2 else ""


class FastWsClient:
    def __init__(self, host, port, target="/ws"):
        self.sock = socket.create_connection((host, port), timeout=5.0)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.ws = WSConnection(ConnectionType.CLIENT)
        self.sock.sendall(self.ws.send(Request(host=f"{host}:{port}", target=target)))
        self._buf = []
        ev = self._next_event()
        assert isinstance(ev, AcceptConnection)

    def _next_event(self):
        while not self._buf:
            data = self.sock.recv(65536)
            if not data:
                raise EOFError("WebSocket closed")
            self.ws.receive_data(data)
            self._buf.extend(self.ws.events())
        return self._buf.pop(0)

    def send_text(self, text):
        self.sock.sendall(self.ws.send(TextMessage(data=text)))

    def send_bytes(self, payload):
        self.sock.sendall(self.ws.send(BytesMessage(data=payload)))

    def recv_message(self, timeout=2.0):
        self.sock.settimeout(timeout)
        chunks = []
        is_bytes = None
        while True:
            ev = self._next_event()
            if isinstance(ev, (TextMessage, BytesMessage)):
                if is_bytes is None:
                    is_bytes = isinstance(ev, BytesMessage)
                chunks.append(ev.data)
                if ev.message_finished:
                    return (b"".join(chunks) if is_bytes else "".join(chunks))

    def close(self):
        try:
            self.sock.close()
        except Exception:
            pass


_rpc_id = 1


def rpc(client, cmd, **kwargs):
    global _rpc_id
    rid = _rpc_id
    _rpc_id += 1
    payload = {"id": rid, "cmd": cmd}
    payload.update(kwargs)
    client.send_text(json.dumps(payload))
    while True:
        msg = client.recv_message(timeout=5.0)
        if isinstance(msg, str):
            obj = json.loads(msg)
            if obj.get("id") == rid:
                return obj


def make_prbs(length, seed=0x9E3779B9):
    out = bytearray(length)
    x = seed & 0xFFFFFFFF
    for i in range(length):
        x ^= (x << 13) & 0xFFFFFFFF
        x ^= (x >> 17)
        x ^= (x << 5) & 0xFFFFFFFF
        out[i] = x & 0xFF
    return bytes(out)


def pct(vals, p):
    return vals[min(len(vals) - 1, int(len(vals) * p))]


def run_rt_size(ws, port_id, size, rounds=50):
    pkt = make_prbs(size, 0xA55A0000 + size)
    tx = struct.pack("<BBBBHH", 0x02, port_id, 0, 0, 0, 0) + pkt
    rtts = []
    bad = 0
    for _ in range(rounds):
        rx = bytearray()
        t0 = time.perf_counter()
        ws.send_bytes(tx)
        try:
            while len(rx) < size:
                m = ws.recv_message(timeout=0.8)
                if isinstance(m, bytes) and m[0] == 0x01 and m[1] == port_id:
                    rx.extend(m[12:])
        except socket.timeout:
            return None
        rtts.append((time.perf_counter() - t0) * 1000.0)
        if bytes(rx[:size]) != pkt:
            bad += 1
    rtts.sort()
    return (rtts[0], pct(rtts, 0.5), pct(rtts, 0.99), bad)


def run_prbs(ws, port_id, total_bytes, baud):
    expected = make_prbs(total_bytes, 0x13579BDF)
    rx = bytearray()
    chunk = 1024
    timeout_s = max(2.0, (total_bytes * 14.0 / baud) + 1.5)
    t0 = time.perf_counter()
    for off in range(0, total_bytes, chunk):
        part = expected[off : off + chunk]
        ws.send_bytes(struct.pack("<BBBBHH", 0x02, port_id, 0, 0, 0, 0) + part)
        # Drain any ready bytes periodically to keep buffers flowing
    deadline = t0 + timeout_s
    while len(rx) < total_bytes:
        rem = deadline - time.perf_counter()
        if rem <= 0:
            break
        try:
            m = ws.recv_message(timeout=min(0.5, rem))
            if isinstance(m, bytes) and m[0] == 0x01 and m[1] == port_id:
                rx.extend(m[12:])
        except socket.timeout:
            break
    dt_ms = (time.perf_counter() - t0) * 1000.0
    cmp_len = min(len(rx), total_bytes)
    bad = sum(1 for i in range(cmp_len) if rx[i] != expected[i])
    missing = max(0, total_bytes - len(rx))
    extra = max(0, len(rx) - total_bytes)
    kbps = (len(rx) / 1024.0) / (dt_ms / 1000.0) if dt_ms > 0 else 0.0
    return (len(rx), bad, missing, extra, dt_ms, kbps)


def main():
    ws = FastWsClient(HOST, PORT)
    hello = json.loads(ws.recv_message())
    ports_res = rpc(ws, "list_ports")
    assert ports_res["ok"]
    ports = ports_res["data"]
    phys = [p for p in ports if not p["isVirtual"]]
    print("=== Tespit Edilen Fiziksel USB-Seri Portlar ===")
    for p in phys:
        print(f"  {p['path']} | {p['chipset']} | VID={p['vendorId']} PID={p['productId']} | FTDI_Latency={p['ftdiLatencyMs']}ms | {p['friendlyName']}")
    if not phys:
        print("Fiziksel COM portu bulunamadi!")
        return

    com = TARGET_COM if TARGET_COM else phys[0]["path"]
    print(f"\nHedef port: {com}")

    # Check if already open in another client (like user's browser)
    stats = rpc(ws, "stats")["data"]
    already_open = any(op["path"].upper() == com.upper() for op in stats.get("openPorts", []))
    if already_open:
        print(f"[BILGI] {com} baska bir istemcide (tarayici sekmesi) zaten acik; port ayarini degistirmeden sadece mevcut baud ile boyut & bit-hata testi yapiliyor.")
        opened = rpc(ws, "open", path=com)
        pid = opened["data"]["portId"]
        baud = opened["data"]["baudRate"]
        print(f"\n=== 1) Paket Boyutu Profili ({com} @ {baud} baud, 50 tur) ===")
        for sz in [1, 8, 32, 64, 256]:
            r = run_rt_size(ws, pid, sz, 50)
            if r is None:
                print(f"  {sz:3d} B -> TIMEOUT")
            else:
                wire = sz * 10.0 / baud * 1000.0
                print(f"  {sz:3d} B | tel={wire:5.2f}ms | min={r[0]:5.2f}ms | p50={r[1]:5.2f}ms | p99={r[2]:5.2f}ms | bozuk={r[3]}")
        print(f"\n=== 2) PRBS Bit-Hata Testi (64 KB @ {baud} baud) ===")
        rx_n, bad, miss, ext, dt_ms, kbps = run_prbs(ws, pid, 65536, baud)
        print(f"  {rx_n}/65536 B | bozuk={bad} | eksik={miss} | fazla={ext} | {dt_ms:.1f}ms | {kbps:.1f} KB/s")
        rpc(ws, "close", portId=pid)
        ws.close()
        return

    # Full automated hardware sweep!
    print(f"\n=== 1) Oto Baud Taramasi ({com}: 40x64B RT + 16 KB PRBS Bit-Hata) ===")
    bauds = [115200, 230400, 460800, 921600, 1000000, 1500000, 2000000, 3000000]
    best_baud = 0
    for b in bauds:
        res = rpc(ws, "open", path=com, baudRate=b, framing={"mode": "raw", "coalesceUs": 0})
        if not res["ok"]:
            print(f"  {b:7d} baud | ACILAMADI: {res.get('error')}")
            continue
        pid = res["data"]["portId"]
        rpc(ws, "purge", portId=pid, rx=True, tx=True)
        rt = run_rt_size(ws, pid, 64, 40)
        if rt is None:
            print(f"  {b:7d} baud | RT TIMEOUT (TX<->RX jumper?)")
            rpc(ws, "close", portId=pid)
            continue
        rx_n, bad, miss, ext, dt_ms, kbps = run_prbs(ws, pid, 16384, b)
        ok = (rt[3] == 0 and bad == 0 and miss == 0 and ext == 0)
        if ok:
            best_baud = b
        status = "OK (0 hata)" if ok else f"HATA (rt_bad={rt[3]} bad={bad} miss={miss} ext={ext})"
        print(f"  {b:7d} baud | min={rt[0]:5.2f}ms | p50={rt[1]:5.2f}ms | p99={rt[2]:5.2f}ms | {kbps:6.1f} KB/s | {status}")
        rpc(ws, "close", portId=pid)
        time.sleep(0.08)

    if best_baud > 0:
        print(f"\n==> Sifir hatali en yuksek baud: {best_baud}")
        res = rpc(ws, "open", path=com, baudRate=best_baud, framing={"mode": "raw", "coalesceUs": 0})
        pid = res["data"]["portId"]
        rpc(ws, "purge", portId=pid, rx=True, tx=True)

        print(f"\n=== 2) Paket Boyutu Profili ({com} @ {best_baud} baud, 50 tur) ===")
        for sz in [1, 8, 32, 64, 256]:
            r = run_rt_size(ws, pid, sz, 50)
            wire = sz * 10.0 / best_baud * 1000.0
            if r is None:
                print(f"  {sz:3d} B -> TIMEOUT")
            else:
                print(f"  {sz:3d} B | tel={wire:5.2f}ms | min={r[0]:5.2f}ms | p50={r[1]:5.2f}ms | p99={r[2]:5.2f}ms | bozuk={r[3]}")

        print(f"\n=== 3) Buyuk PRBS Bit-Hata & Hiz Testi (128 KB @ {best_baud} baud) ===")
        rx_n, bad, miss, ext, dt_ms, kbps = run_prbs(ws, pid, 131072, best_baud)
        print(f"  {rx_n}/131072 B | bozuk={bad} | eksik={miss} | fazla={ext} | {dt_ms:.1f}ms | {kbps:.1f} KB/s ({kbps*8:.0f} kbit/s)")
        rpc(ws, "close", portId=pid)

    ws.close()


if __name__ == "__main__":
    main()
