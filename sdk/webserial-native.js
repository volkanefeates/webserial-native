/**
 * WebSerial Native Modular JS SDK (v1.1.0)
 *
 * Zero-dependency ES module for ultra-low-latency & high-throughput serial
 * communication from ANY browser (Chrome, Edge, Firefox, Safari) or Web Worker.
 *
 * Binary wire opcodes (little-endian, zero JSON/Base64 on data path):
 *   0x01 RX_DATA   : [op:u8][portId:u8][flags:u8][rsv:u8][tsUs:u64][payload...]
 *   0x02 TX_DATA   : [op:u8][portId:u8][txFlags:u8][seq:u8][settleUs:u16][timeoutMs:u16][payload...]
 *   0x03 PIN_EVENT : [op:u8][portId:u8][pinMask:u8][changedMask:u8][tsUs:u64]
 *   0x04 TX_ACK    : [op:u8][portId:u8][status:u8][seq:u8][waitUs:u32][writeUs:u32]
 *   0x05 PING/PONG : [op:u8][clientMs:f64][bridgeUs:u64]
 */

export const OP_RX_DATA = 0x01;
export const OP_TX_DATA = 0x02;
export const OP_PIN_EVENT = 0x03;
export const OP_TX_ACK = 0x04;
export const OP_PING = 0x05;

export const TX_FLAG_FLUSH = 0x01;
export const TX_FLAG_WAIT_CTS = 0x02;
export const TX_FLAG_WAIT_DSR = 0x04;
export const TX_FLAG_INVERT_PIN = 0x08;
export const TX_FLAG_ACK = 0x10;

export const PIN_CTS = 0x01;
export const PIN_DSR = 0x02;
export const PIN_RI = 0x04;
export const PIN_DCD = 0x08;

function readU64AsNumber(dv, offset) {
  const lo = dv.getUint32(offset, true);
  const hi = dv.getUint32(offset + 4, true);
  return hi * 4294967296 + lo;
}

function decodePinMask(mask) {
  return {
    cts: (mask & PIN_CTS) !== 0,
    dsr: (mask & PIN_DSR) !== 0,
    ri: (mask & PIN_RI) !== 0,
    dcd: (mask & PIN_DCD) !== 0,
    mask,
  };
}

function toUint8Array(input) {
  if (input instanceof Uint8Array) return input;
  if (input instanceof ArrayBuffer) return new Uint8Array(input);
  if (ArrayBuffer.isView(input)) return new Uint8Array(input.buffer, input.byteOffset, input.byteLength);
  if (typeof input === 'string') return new TextEncoder().encode(input);
  return new Uint8Array(input);
}

/**
 * High-performance handle to an open USB-Serial port on the native bridge.
 */
export class BridgePort {
  constructor(bridge, info) {
    this._bridge = bridge;
    this.portId = info.portId;
    this.path = info.path;
    this.isVirtual = !!info.isVirtual;
    this.baudRate = info.baudRate;
    this.isOpen = true;
    this.pins = info.pins || decodePinMask(0);

    this._dataListeners = new Set();
    this._signalListeners = new Set();
    this._closeListeners = new Set();
    this._txSeq = 0;
    this._pendingAcks = new Map();
    // Reusable scratch buffer for small RT packets to minimize GC pressure
    this._txScratch = new Uint8Array(4096);
  }

  /** Subscribe to incoming binary data: fn(bytes: Uint8Array, meta: { timestampUs, portId }) */
  onData(fn) {
    this._dataListeners.add(fn);
    return () => this._dataListeners.delete(fn);
  }

  /** Subscribe to hardware interrupt-driven modem pin changes (CTS/DSR/RI/DCD). */
  onSignals(fn) {
    this._signalListeners.add(fn);
    return () => this._signalListeners.delete(fn);
  }

  /** Subscribe to port close / USB cable unplug events: fn(reason: string) */
  onClose(fn) {
    this._closeListeners.add(fn);
    return () => this._closeListeners.delete(fn);
  }

  /**
   * Ultra-low-latency fire-and-forget binary write (zero Promise / zero JSON overhead).
   * @param {Uint8Array|ArrayBuffer|string} data
   * @param {{ flush?: boolean, waitPin?: 'cts'|'dsr'|null, invertPin?: boolean, settleUs?: number, timeoutMs?: number }} [opts]
   */
  write(data, opts) {
    if (!this.isOpen) throw new Error(`Port ${this.path} is closed`);
    const bytes = toUint8Array(data);
    if (bytes.length === 0) return;

    const o = opts || {};
    let flags = 0;
    if (o.flush) flags |= TX_FLAG_FLUSH;
    if (o.waitPin === 'cts') flags |= TX_FLAG_WAIT_CTS;
    else if (o.waitPin === 'dsr') flags |= TX_FLAG_WAIT_DSR;
    if (o.invertPin) flags |= TX_FLAG_INVERT_PIN;

    const seq = (this._txSeq = (this._txSeq + 1) & 0xFF);
    this._sendTxFrame(bytes, flags, seq, o.settleUs || 0, o.timeoutMs || 0);
  }

  /**
   * Write bytes and await native bridge TX completion ACK with microsecond timing metrics.
   * Ideal for hardware-pin-gated writes or pacing high-throughput streams.
   */
  writeAndAck(data, opts) {
    if (!this.isOpen) return Promise.reject(new Error(`Port ${this.path} is closed`));
    const bytes = toUint8Array(data);
    const o = opts || {};

    let flags = TX_FLAG_ACK;
    if (o.flush) flags |= TX_FLAG_FLUSH;
    if (o.waitPin === 'cts') flags |= TX_FLAG_WAIT_CTS;
    else if (o.waitPin === 'dsr') flags |= TX_FLAG_WAIT_DSR;
    if (o.invertPin) flags |= TX_FLAG_INVERT_PIN;

    const seq = (this._txSeq = (this._txSeq + 1) & 0xFF);
    const sentAt = performance.now();
    const ackTimeout = Math.max(500, (o.timeoutMs || 300) + 1500);

    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this._pendingAcks.delete(seq);
        reject(new Error('TX ACK timeout'));
      }, ackTimeout);

      this._pendingAcks.set(seq, { resolve, reject, timer, sentAt });
      this._sendTxFrame(bytes, flags, seq, o.settleUs || 0, o.timeoutMs || 0);
    });
  }

  /**
   * Convenience alias for hardware-pin-gated TX (CTS or DSR input pin).
   * Pin wait + microsecond settle run natively in the bridge with zero browser polling.
   */
  writeGated(data, { waitPin = 'cts', invertPin = false, settleUs = 2000, timeoutMs = 300, flush = false, waitAck = true } = {}) {
    const opts = { waitPin, invertPin, settleUs, timeoutMs, flush };
    return waitAck ? this.writeAndAck(data, opts) : Promise.resolve(this.write(data, opts));
  }

  /** Dynamically update native RX framing and/or TX pacing/splitting without closing the COM port. */
  configure({ framing, tx } = {}) {
    const payload = { portId: this.portId };
    if (framing) payload.framing = framing;
    if (tx) payload.tx = tx;
    return this._bridge._rpc('configure', payload);
  }

  /** Dynamically update native RX framing/coalescing without closing the COM port. */
  configureFraming(framing) {
    return this.configure({ framing });
  }

  /** Dynamically update native TX pacing/chunking (minGapUs, maxChunkBytes). */
  configureTx(tx) {
    return this.configure({ tx });
  }

  /** Set DTR / RTS / Break output lines. */
  setSignals({ dtr, rts, break: brk } = {}) {
    const payload = { portId: this.portId };
    if (typeof dtr === 'boolean') payload.dtr = dtr;
    if (typeof rts === 'boolean') payload.rts = rts;
    if (typeof brk === 'boolean') payload.break = brk;
    return this._bridge._rpc('set_signals', payload);
  }

  /** Query current modem input lines (CTS/DSR/RI/DCD). */
  async getSignals() {
    const pins = await this._bridge._rpc('get_signals', { portId: this.portId });
    this.pins = pins;
    return pins;
  }

  /** Clear native kernel RX/TX buffers. */
  purge({ rx = true, tx = true } = {}) {
    return this._bridge._rpc('purge', { portId: this.portId, rx, tx });
  }

  async close({ force = false } = {}) {
    if (!this.isOpen) return;
    this.isOpen = false;
    this._bridge._ports.delete(this.portId);
    try {
      await this._bridge._rpc('close', { portId: this.portId, force });
    } catch { /* ignore if socket already gone */ }
    this._emitClose('closed');
  }

  _sendTxFrame(bytes, flags, seq, settleUs, timeoutMs) {
    const sUs = Math.min(65535, Math.max(0, Math.round(settleUs || 0)));
    const tMs = Math.min(65535, Math.max(0, Math.round(timeoutMs || 0)));
    const total = 8 + bytes.length;
    const frame = total <= this._txScratch.length ? this._txScratch.subarray(0, total) : new Uint8Array(total);
    frame[0] = OP_TX_DATA;
    frame[1] = this.portId;
    frame[2] = flags & 0xFF;
    frame[3] = seq & 0xFF;
    frame[4] = sUs & 0xFF;
    frame[5] = (sUs >> 8) & 0xFF;
    frame[6] = tMs & 0xFF;
    frame[7] = (tMs >> 8) & 0xFF;
    frame.set(bytes, 8);
    this._bridge._sendRawBinary(frame);
  }

  _handleRx(bytes, timestampUs) {
    const meta = { timestampUs, portId: this.portId };
    for (const fn of this._dataListeners) {
      try { fn(bytes, meta); } catch (err) { console.error('[WebSerialNative] onData error:', err); }
    }
  }

  _handlePins(pinMask, changedMask, timestampUs) {
    const info = decodePinMask(pinMask);
    info.changed = decodePinMask(changedMask);
    info.timestampUs = timestampUs;
    this.pins = info;
    for (const fn of this._signalListeners) {
      try { fn(info); } catch (err) { console.error('[WebSerialNative] onSignals error:', err); }
    }
  }

  _handleTxAck(status, seq, waitUs, writeUs) {
    const p = this._pendingAcks.get(seq);
    if (!p) return;
    clearTimeout(p.timer);
    this._pendingAcks.delete(seq);
    const rttMs = performance.now() - p.sentAt;
    if (status === 0) {
      p.resolve({ ok: true, status, seq, waitUs, writeUs, rttMs });
    } else {
      const msg = status === 1 ? 'Hardware pin wait timeout' : 'Native serial write error';
      const err = new Error(msg);
      err.status = status;
      err.waitUs = waitUs;
      err.writeUs = writeUs;
      p.reject(err);
    }
  }

  _emitClose(reason) {
    this.isOpen = false;
    for (const [, p] of this._pendingAcks) {
      clearTimeout(p.timer);
      p.reject(new Error(`Port closed (${reason})`));
    }
    this._pendingAcks.clear();
    for (const fn of this._closeListeners) {
      try { fn(reason); } catch (err) { console.error('[WebSerialNative] onClose error:', err); }
    }
  }
}

/**
 * Main client connecting any web application to the local native WebSerialNative engine.
 */
export class WebSerialNative {
  /**
   * @param {string} [url='ws://127.0.0.1:8765/ws']
   * @param {{ token?: string, autoReconnect?: boolean, reconnectDelayMs?: number }} [options]
   */
  constructor(url = 'ws://127.0.0.1:8765/ws', options = {}) {
    this.baseUrl = url;
    this.token = options.token || '';
    this.autoReconnect = options.autoReconnect !== false;
    this.reconnectDelayMs = options.reconnectDelayMs || 1500;

    this._ws = null;
    this._connectPromise = null;
    this._connected = false;
    this._intentionalClose = false;
    this._reconnectTimer = null;

    this._rpcSeq = 1;
    this._pendingRpc = new Map();
    this._pendingPings = [];
    this._ports = new Map(); // portId -> BridgePort

    this._stateListeners = new Set();
    this._portsChangedListeners = new Set();
    this.serverInfo = null;
  }

  get isConnected() {
    return this._connected && this._ws !== null && this._ws.readyState === WebSocket.OPEN;
  }

  /**
   * Fast probe to check if the local WebSerialNative engine is already running.
   * Returns health JSON object if running, or null if unreachable.
   */
  static async probe(httpBaseUrl = 'http://127.0.0.1:8765', timeoutMs = 400) {
    const ctrl = typeof AbortController !== 'undefined' ? new AbortController() : null;
    const timer = ctrl ? setTimeout(() => ctrl.abort(), timeoutMs) : null;
    try {
      const res = await fetch(`${httpBaseUrl.replace(/\/$/, '')}/health`, ctrl ? { signal: ctrl.signal } : undefined);
      if (!res.ok) return null;
      return await res.json();
    } catch {
      return null;
    } finally {
      if (timer) clearTimeout(timer);
    }
  }

  onConnectionChange(fn) {
    this._stateListeners.add(fn);
    return () => this._stateListeners.delete(fn);
  }

  onPortsChanged(fn) {
    this._portsChangedListeners.add(fn);
    return () => this._portsChangedListeners.delete(fn);
  }

  connect(timeoutMs = 4000) {
    if (this.isConnected) return Promise.resolve(this.serverInfo);
    if (this._connectPromise) return this._connectPromise;
    this._intentionalClose = false;
    if (this._reconnectTimer) {
      clearTimeout(this._reconnectTimer);
      this._reconnectTimer = null;
    }

    const wsUrl = this.token
      ? `${this.baseUrl}${this.baseUrl.includes('?') ? '&' : '?'}token=${encodeURIComponent(this.token)}`
      : this.baseUrl;

    const promise = new Promise((resolve, reject) => {
      let settled = false;
      const ws = new WebSocket(wsUrl);
      ws.binaryType = 'arraybuffer';
      this._ws = ws;

      const timer = setTimeout(() => {
        if (!settled) {
          settled = true;
          this._connectPromise = null;
          try { ws.close(); } catch { }
          reject(new Error(`Engine connection timeout (${wsUrl}). Is WebSerialNative.exe running?`));
        }
      }, timeoutMs);

      ws.onopen = () => {
        if (this._ws !== ws) return;
        clearTimeout(timer);
        this._connected = true;
        this._connectPromise = null;
        this._emitState(true);
        if (!settled) {
          settled = true;
          resolve(this.serverInfo);
        }
      };

      ws.onmessage = (ev) => {
        if (this._ws !== ws) return;
        if (typeof ev.data === 'string') {
          this._handleText(ev.data);
        } else if (ev.data instanceof ArrayBuffer) {
          this._handleBinary(ev.data);
        }
      };

      ws.onerror = () => {
        if (this._ws !== ws) return;
        if (!settled) {
          clearTimeout(timer);
          settled = true;
          this._connectPromise = null;
          reject(new Error(`Cannot connect to WebSerialNative at ${wsUrl}`));
        }
      };

      ws.onclose = () => {
        if (this._ws !== ws) return;
        clearTimeout(timer);
        const wasConnected = this._connected;
        this._connected = false;
        this._ws = null;
        this._connectPromise = null;

        for (const [, p] of this._pendingRpc) {
          clearTimeout(p.timer);
          p.reject(new Error('Bridge disconnected'));
        }
        this._pendingRpc.clear();

        while (this._pendingPings.length) {
          const pp = this._pendingPings.shift();
          clearTimeout(pp.timer);
          pp.reject(new Error('Bridge disconnected'));
        }

        for (const [, port] of this._ports) {
          port._emitClose('bridge_disconnected');
        }
        this._ports.clear();

        if (!settled) {
          settled = true;
          reject(new Error(`Bridge closed before open (${wsUrl})`));
        }
        if (wasConnected) this._emitState(false);
        if (!this._intentionalClose && this.autoReconnect) {
          this._reconnectTimer = setTimeout(() => {
            this.connect().catch(() => { /* retry silently */ });
          }, this.reconnectDelayMs);
        }
      };
    });
    this._connectPromise = promise;
    return promise;
  }

  disconnect() {
    this._intentionalClose = true;
    this._connectPromise = null;
    if (this._reconnectTimer) {
      clearTimeout(this._reconnectTimer);
      this._reconnectTimer = null;
    }
    if (this._ws) {
      const ws = this._ws;
      this._ws = null;
      try { ws.close(); } catch { }
    }
    this._connected = false;
  }

  /** List all physical USB-Serial COM ports (+ built-in VIRTUAL_LOOPBACK) with chipset & FTDI latency diagnostics. */
  listPorts() {
    return this._rpc('list_ports', {});
  }

  /**
   * Open a COM port with ultra-low-latency Win32 overlapped I/O.
   * @param {string} path e.g. 'COM9' or 'VIRTUAL_LOOPBACK'
   * @param {{
   *   baudRate?: number,
   *   dataBits?: number,
   *   stopBits?: number,
   *   parity?: 'none'|'odd'|'even'|'mark'|'space',
   *   flowControl?: 'none'|'hardware',
   *   dtr?: boolean,
   *   rts?: boolean,
   *   rxBufferSize?: number,
   *   txBufferSize?: number,
   *   framing?: { mode?: 'raw'|'delimiter'|'idleGap', delimiterHex?: string, idleGapUs?: number, coalesceUs?: number, maxFrameBytes?: number }
   * }} [options]
   * @returns {Promise<BridgePort>}
   */
  async open(path, options = {}) {
    const data = await this._rpc('open', { path, ...options });
    const port = new BridgePort(this, data);
    this._ports.set(port.portId, port);
    return port;
  }

  /** Get bridge & open port statistics. */
  getStats() {
    return this._rpc('stats', {});
  }

  /**
   * Measure exact Browser <-> Bridge binary WebSocket round-trip latency in milliseconds.
   * @returns {Promise<{ rttMs: number, bridgeTimeUs: number }>}
   */
  ping(timeoutMs = 2000) {
    if (!this.isConnected) return Promise.reject(new Error('Bridge not connected'));
    const buf = new ArrayBuffer(17);
    const dv = new DataView(buf);
    const t0 = performance.now();
    dv.setUint8(0, OP_PING);
    dv.setFloat64(1, t0, true);

    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        const idx = this._pendingPings.indexOf(entry);
        if (idx >= 0) this._pendingPings.splice(idx, 1);
        reject(new Error('Ping timeout'));
      }, timeoutMs);
      const entry = { t0, resolve, reject, timer };
      this._pendingPings.push(entry);
      this._ws.send(buf);
    });
  }

  _rpc(cmd, params, timeoutMs = 5000) {
    if (!this.isConnected) return Promise.reject(new Error('Bridge not connected'));
    const id = this._rpcSeq++;
    const msg = JSON.stringify({ id, cmd, ...params });

    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this._pendingRpc.delete(id);
        reject(new Error(`RPC timeout: ${cmd}`));
      }, timeoutMs);
      this._pendingRpc.set(id, { resolve, reject, timer });
      this._ws.send(msg);
    });
  }

  _sendRawBinary(uint8Array) {
    if (!this.isConnected) throw new Error('Bridge not connected');
    this._ws.send(uint8Array);
  }

  _handleText(text) {
    let msg;
    try { msg = JSON.parse(text); } catch { return; }

    if (msg.id !== undefined && this._pendingRpc.has(msg.id)) {
      const p = this._pendingRpc.get(msg.id);
      clearTimeout(p.timer);
      this._pendingRpc.delete(msg.id);
      if (msg.ok) p.resolve(msg.data);
      else p.reject(new Error(msg.error || 'Bridge error'));
      return;
    }

    if (msg.event === 'hello') {
      this.serverInfo = msg;
    } else if (msg.event === 'ports_changed') {
      for (const fn of this._portsChangedListeners) {
        try { fn(msg.ports || []); } catch (err) { console.error(err); }
      }
    } else if (msg.event === 'port_closed') {
      const port = this._ports.get(msg.portId);
      if (port) {
        this._ports.delete(msg.portId);
        port._emitClose(msg.reason || 'closed');
      }
    }
  }

  _handleBinary(arrayBuffer) {
    if (arrayBuffer.byteLength < 1) return;
    const dv = new DataView(arrayBuffer);
    const op = dv.getUint8(0);

    if (op === OP_RX_DATA) {
      if (arrayBuffer.byteLength < 12) return;
      const portId = dv.getUint8(1);
      const tsUs = readU64AsNumber(dv, 4);
      const port = this._ports.get(portId);
      if (!port) return;
      // Zero-copy view directly over the WebSocket ArrayBuffer!
      const payload = new Uint8Array(arrayBuffer, 12);
      port._handleRx(payload, tsUs);
    } else if (op === OP_PIN_EVENT) {
      if (arrayBuffer.byteLength < 12) return;
      const portId = dv.getUint8(1);
      const pinMask = dv.getUint8(2);
      const changedMask = dv.getUint8(3);
      const tsUs = readU64AsNumber(dv, 4);
      const port = this._ports.get(portId);
      if (port) port._handlePins(pinMask, changedMask, tsUs);
    } else if (op === OP_TX_ACK) {
      if (arrayBuffer.byteLength < 12) return;
      const portId = dv.getUint8(1);
      const status = dv.getUint8(2);
      const seq = dv.getUint8(3);
      const waitUs = dv.getUint32(4, true);
      const writeUs = dv.getUint32(8, true);
      const port = this._ports.get(portId);
      if (port) port._handleTxAck(status, seq, waitUs, writeUs);
    } else if (op === OP_PING) {
      if (arrayBuffer.byteLength < 17) return;
      const now = performance.now();
      const entry = this._pendingPings.shift();
      if (entry) {
        clearTimeout(entry.timer);
        const bridgeTimeUs = readU64AsNumber(dv, 9);
        entry.resolve({ rttMs: now - entry.t0, bridgeTimeUs });
      }
    }
  }

  _emitState(connected) {
    for (const fn of this._stateListeners) {
      try { fn(connected); } catch (err) { console.error(err); }
    }
  }
}

/**
 * Web Serial API drop-in adapter!
 * Lets existing apps written for `navigator.serial` switch to WebSerialNative
 * with minimal code changes (works in Firefox/Safari too, and avoids Chrome Web Serial lag).
 */
export class BridgeSerialPortShim {
  constructor(bridge, portInfo) {
    this._bridge = bridge;
    this._info = portInfo;
    this._port = null;
    this.readable = null;
    this.writable = null;
  }

  getInfo() {
    return {
      usbVendorId: this._info.vendorId ? parseInt(this._info.vendorId, 16) : undefined,
      usbProductId: this._info.productId ? parseInt(this._info.productId, 16) : undefined,
      path: this._info.path,
      chipset: this._info.chipset,
    };
  }

  async open(options = {}) {
    if (!this._bridge.isConnected) await this._bridge.connect();
    this._port = await this._bridge.open(this._info.path, {
      baudRate: options.baudRate || 115200,
      dataBits: options.dataBits || 8,
      stopBits: options.stopBits || 1,
      parity: options.parity || 'none',
      flowControl: options.flowControl || 'none',
    });

    const port = this._port;
    let unsubData = null;
    let unsubClose = null;

    this.readable = new ReadableStream({
      start(controller) {
        unsubData = port.onData((bytes) => {
          try { controller.enqueue(bytes); } catch { /* stream closed */ }
        });
        unsubClose = port.onClose(() => {
          try { controller.close(); } catch { }
        });
      },
      cancel() {
        if (unsubData) unsubData();
        if (unsubClose) unsubClose();
      },
    });

    this.writable = new WritableStream({
      write(chunk) {
        port.write(chunk);
      },
    });
  }

  async getSignals() {
    if (!this._port) return { clearToSend: false, dataSetReady: false, dataCarrierDetect: false, ringIndicator: false };
    const p = this._port.pins;
    return {
      clearToSend: !!p.cts,
      dataSetReady: !!p.dsr,
      dataCarrierDetect: !!p.dcd,
      ringIndicator: !!p.ri,
    };
  }

  async setSignals(signals = {}) {
    if (!this._port) return;
    await this._port.setSignals({
      dtr: signals.dataTerminalReady,
      rts: signals.requestToSend,
      break: signals.break,
    });
  }

  async close() {
    if (this._port) {
      await this._port.close();
      this._port = null;
    }
    this.readable = null;
    this.writable = null;
  }
}

export class BridgeSerialAdapter {
  constructor(url = 'ws://127.0.0.1:8765/ws', options = {}) {
    this.bridge = new WebSerialNative(url, options);
  }

  async getPorts() {
    if (!this.bridge.isConnected) await this.bridge.connect();
    const list = await this.bridge.listPorts();
    return list.map((p) => new BridgeSerialPortShim(this.bridge, p));
  }

  async requestPort(path) {
    if (!this.bridge.isConnected) await this.bridge.connect();
    const list = await this.bridge.listPorts();
    if (path) {
      const hit = list.find((p) => p.path.toLowerCase() === path.toLowerCase());
      if (!hit) throw new Error(`Port not found: ${path}`);
      return new BridgeSerialPortShim(this.bridge, hit);
    }
    const firstPhysical = list.find((p) => !p.isVirtual) || list[0];
    if (!firstPhysical) throw new Error('No serial ports found');
    return new BridgeSerialPortShim(this.bridge, firstPhysical);
  }
}

// Backward-compatible alias
export { WebSerialNative as UsbBridge };
