import json
import socket
import struct
import sys
import time
import urllib.request
from wsproto import WSConnection, ConnectionType
from wsproto.events import AcceptConnection, BytesMessage, Message, Request, TextMessage

HOST = "127.0.0.1"
PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 8765


class FastWsClient:
    def __init__(self, host, port, target="/ws"):
        self.sock = socket.create_connection((host, port), timeout=5.0)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.ws = WSConnection(ConnectionType.CLIENT)
        self.sock.sendall(self.ws.send(Request(host=f"{host}:{port}", target=target)))
        self._buf = []
        ev = self._next_event()
        assert isinstance(ev, AcceptConnection), f"Expected AcceptConnection, got {ev}"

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

    def recv_message(self):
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


def rpc(client, req_id, cmd, **kwargs):
    payload = {"id": req_id, "cmd": cmd}
    payload.update(kwargs)
    client.send_text(json.dumps(payload))
    while True:
        msg = client.recv_message()
        if isinstance(msg, str):
            obj = json.loads(msg)
            if obj.get("id") == req_id:
                assert obj.get("ok"), f"RPC {cmd} failed: {obj}"
                return obj["data"]


def pct(sorted_vals, p):
    idx = min(len(sorted_vals) - 1, int(len(sorted_vals) * p))
    return sorted_vals[idx]


def main():
    # 1) HTTP + CORS + PNA check
    req = urllib.request.Request(f"http://{HOST}:{PORT}/health")
    with urllib.request.urlopen(req, timeout=3) as resp:
        assert resp.status == 200
        assert resp.headers.get("Access-Control-Allow-Origin") == "*"
        assert resp.headers.get("Access-Control-Allow-Private-Network") == "true"
        health = json.loads(resp.read().decode("utf-8"))
        assert health["ok"] is True
    print("[PASS] HTTP /health + CORS + Chrome PNA headers verified")

    with urllib.request.urlopen(f"http://{HOST}:{PORT}/sdk/webserial-native.js", timeout=3) as resp:
        assert resp.status == 200
        js = resp.read().decode("utf-8")
        assert "export class WebSerialNative" in js
    print("[PASS] HTTP /sdk/webserial-native.js served cleanly")

    # 2) WebSocket connect + hello
    ws = FastWsClient(HOST, PORT)
    hello = json.loads(ws.recv_message())
    assert hello["event"] == "hello"
    print(f"[PASS] WS connected: clientId={hello['clientId']} version={hello['version']}")

    # 3) List ports
    ports = rpc(ws, 1, "list_ports")
    assert any(p["path"] == "VIRTUAL_LOOPBACK" for p in ports), f"Missing VIRTUAL_LOOPBACK in {ports}"
    print(f"[PASS] list_ports returned {len(ports)} port(s)")

    # 4) Binary PING/PONG latency benchmark (200 rounds)
    ping_rtts = []
    for _ in range(200):
        t0 = time.perf_counter()
        pkt = struct.pack("<BdQ", 0x05, t0 * 1000.0, 0)
        ws.send_bytes(pkt)
        reply = ws.recv_message()
        dt_ms = (time.perf_counter() - t0) * 1000.0
        assert isinstance(reply, bytes) and len(reply) == 17 and reply[0] == 0x05
        ping_rtts.append(dt_ms)
    ping_rtts.sort()
    print(f"[PASS] WS Binary Ping (200x): min={ping_rtts[0]:.3f}ms  p50={pct(ping_rtts, 0.5):.3f}ms  p99={pct(ping_rtts, 0.99):.3f}ms")

    # 5) Open VIRTUAL_LOOPBACK in zero-wait RT raw mode
    opened = rpc(ws, 2, "open", path="VIRTUAL_LOOPBACK", baudRate=115200, framing={"mode": "raw", "coalesceUs": 0})
    port_id = opened["portId"]
    print(f"[PASS] Opened VIRTUAL_LOOPBACK (portId={port_id})")

    # 6) Real-time 64-byte loopback RTT benchmark (200 rounds) + TX_ACK verification
    rt_rtts = []
    payload64 = bytes(range(64))
    for i in range(200):
        seq = i & 0xFF
        tx_frame = struct.pack("<BBBBHH", 0x02, port_id, 0x10, seq, 0, 0) + payload64  # flag 0x10 = REQUEST_ACK
        t0 = time.perf_counter()
        ws.send_bytes(tx_frame)
        got_rx = False
        got_ack = False
        rx_time_ms = None
        while not (got_rx and got_ack):
            msg = ws.recv_message()
            assert isinstance(msg, bytes)
            op = msg[0]
            if op == 0x01:
                assert msg[1] == port_id and msg[12:] == payload64
                rx_time_ms = (time.perf_counter() - t0) * 1000.0
                got_rx = True
            elif op == 0x04:
                assert msg[1] == port_id and msg[2] == 0 and msg[3] == seq
                got_ack = True
        rt_rtts.append(rx_time_ms)
    rt_rtts.sort()
    print(f"[PASS] RT Loopback 64B (200x): min={rt_rtts[0]:.3f}ms  p50={pct(rt_rtts, 0.5):.3f}ms  p99={pct(rt_rtts, 0.99):.3f}ms")

    # 7) Delimiter framing test (\n)
    rpc(ws, 3, "configure", portId=port_id, framing={"mode": "delimiter", "delimiterHex": "0A"})
    ws.send_bytes(struct.pack("<BBBBHH", 0x02, port_id, 0, 1, 0, 0) + b"HELLO ")
    ws.send_bytes(struct.pack("<BBBBHH", 0x02, port_id, 0, 2, 0, 0) + b"WORLD\n")
    delim_msg = ws.recv_message()
    assert isinstance(delim_msg, bytes) and delim_msg[0] == 0x01 and delim_msg[12:] == b"HELLO WORLD\n"
    print("[PASS] Native delimiter framing verified ('HELLO ' + 'WORLD\\n' -> single frame)")

    # 8) Generic TX policy test: fixed chunking (16B) + 1.0 ms inter-write pacing
    rpc(ws, 4, "configure", portId=port_id, framing={"mode": "raw", "coalesceUs": 0}, tx={"minGapUs": 1000, "maxChunkBytes": 16})
    chunk16 = bytes(range(16))
    burst = chunk16 * 5  # 80 bytes -> 5 chunks of 16B with 4 gaps of 1.0ms (>= 3.5ms total)
    t_pace = time.perf_counter()
    ws.send_bytes(struct.pack("<BBBBHH", 0x02, port_id, 0, 1, 0, 0) + burst)
    rx_chunks = []
    while len(rx_chunks) < 5:
        m = ws.recv_message()
        if isinstance(m, bytes) and m[0] == 0x01:
            rx_chunks.append(m[12:])
    dt_pace_ms = (time.perf_counter() - t_pace) * 1000.0
    assert all(c == chunk16 for c in rx_chunks), f"Unexpected chunks: {rx_chunks}"
    assert dt_pace_ms >= 3.5, f"Expected >=3.5ms pacing for 5 chunks @ 1ms gap, got {dt_pace_ms:.2f}ms"
    print(f"[PASS] Generic TX chunking + 1ms pacing verified (5x16B chunks in {dt_pace_ms:.2f}ms)")

    # 9) High-throughput streaming test (8 MB in 16 KB chunks, raw mode, 0us gap)
    rpc(ws, 5, "configure", portId=port_id, framing={"mode": "raw", "coalesceUs": 0, "maxFrameBytes": 32768}, tx={"minGapUs": 0, "maxChunkBytes": 0})
    total_bytes = 8 * 1024 * 1024
    chunk_size = 16384
    chunk = b"\xA5" * chunk_size
    tx_hdr = struct.pack("<BBBBHH", 0x02, port_id, 0, 0, 0, 0) + chunk

    # Send in pipelined batches to avoid TCP send/recv deadlock on single thread
    received = 0
    sent = 0
    batch = 8
    t0 = time.perf_counter()
    while received < total_bytes:
        for _ in range(batch):
            if sent < total_bytes:
                ws.send_bytes(tx_hdr)
                sent += chunk_size
        while received < sent:
            msg = ws.recv_message()
            if isinstance(msg, bytes) and msg[0] == 0x01:
                received += len(msg) - 12
    dt_s = time.perf_counter() - t0
    mb_s = (total_bytes / (1024 * 1024)) / dt_s
    print(f"[PASS] High-Throughput (8 MB loopback): {dt_s*1000:.1f}ms -> {mb_s:.1f} MB/s ({mb_s*8:.0f} Mbps)")

    # 10) Close SDK port cleanly
    rpc(ws, 6, "close", portId=port_id)
    ws.close()

    # 11) Direct /raw headerless WebSocket endpoint
    raw_ws = FastWsClient(HOST, PORT, target="/raw?com=VIRTUAL_LOOPBACK&baud=2000000&minGapMs=1&maxChunk=16")
    ok_msg = raw_ws.recv_message()
    assert ok_msg == "OK", f"Expected 'OK' from /raw endpoint, got {ok_msg!r}"
    raw_ws.send_bytes(chunk16 * 2)
    r1 = raw_ws.recv_message()
    r2 = raw_ws.recv_message()
    assert r1 == chunk16 and r2 == chunk16, f"Unexpected /raw chunks: {r1!r}, {r2!r}"
    raw_ws.close()
    print("[PASS] Direct /raw WebSocket mode ('OK' handshake + headerless chunking/pacing) verified")

    print("[ALL TESTS PASSED]")


if __name__ == "__main__":
    main()
