export interface SerialPortDescriptor {
  path: string;
  friendlyName: string;
  manufacturer: string;
  hardwareId: string;
  vendorId: string;
  productId: string;
  chipset: string;
  ftdiLatencyMs: number;
  isVirtual: boolean;
  latencyWarning: boolean;
}

export interface PinState {
  cts: boolean;
  dsr: boolean;
  ri: boolean;
  dcd: boolean;
  mask: number;
  changed?: PinState;
  timestampUs?: number;
}

export interface FramingConfig {
  mode?: 'raw' | 'delimiter' | 'idleGap';
  delimiterHex?: string;
  idleGapUs?: number;
  coalesceUs?: number;
  maxFrameBytes?: number;
}

export interface TxPolicyConfig {
  minGapUs?: number;
  maxChunkBytes?: number;
}

export interface PortOpenOptions {
  baudRate?: number;
  dataBits?: 5 | 6 | 7 | 8;
  stopBits?: 1 | 2 | 15;
  parity?: 'none' | 'odd' | 'even' | 'mark' | 'space';
  flowControl?: 'none' | 'hardware';
  dtr?: boolean;
  rts?: boolean;
  rxBufferSize?: number;
  txBufferSize?: number;
  openRetries?: number;
  openRetryDelayMs?: number;
  framing?: FramingConfig;
  tx?: TxPolicyConfig;
}

export interface WriteOptions {
  flush?: boolean;
  waitPin?: 'cts' | 'dsr' | null;
  invertPin?: boolean;
  settleUs?: number;
  timeoutMs?: number;
}

export interface TxAckResult {
  ok: boolean;
  status: number;
  seq: number;
  waitUs: number;
  writeUs: number;
  rttMs: number;
}

export interface RxMetadata {
  timestampUs: number;
  portId: number;
}

export declare class BridgePort {
  readonly portId: number;
  readonly path: string;
  readonly isVirtual: boolean;
  readonly baudRate: number;
  readonly isOpen: boolean;
  pins: PinState;

  onData(fn: (bytes: Uint8Array, meta: RxMetadata) => void): () => void;
  onSignals(fn: (pins: PinState) => void): () => void;
  onClose(fn: (reason: string) => void): () => void;

  write(data: Uint8Array | ArrayBuffer | string, opts?: WriteOptions): void;
  writeAndAck(data: Uint8Array | ArrayBuffer | string, opts?: WriteOptions): Promise<TxAckResult>;
  writeGated(
    data: Uint8Array | ArrayBuffer | string,
    opts?: { waitPin?: 'cts' | 'dsr'; invertPin?: boolean; settleUs?: number; timeoutMs?: number; flush?: boolean; waitAck?: boolean }
  ): Promise<TxAckResult | void>;

  configure(opts: { framing?: FramingConfig; tx?: TxPolicyConfig }): Promise<{ updated: boolean }>;
  configureFraming(framing: FramingConfig): Promise<{ updated: boolean }>;
  configureTx(tx: TxPolicyConfig): Promise<{ updated: boolean }>;
  setSignals(signals: { dtr?: boolean; rts?: boolean; break?: boolean }): Promise<PinState>;
  getSignals(): Promise<PinState>;
  purge(opts?: { rx?: boolean; tx?: boolean }): Promise<{ purged: boolean }>;
  close(opts?: { force?: boolean }): Promise<void>;
}

export declare class WebSerialNative {
  readonly isConnected: boolean;
  readonly serverInfo: { version: string; clientId: string; serverTimeUs: number } | null;

  constructor(url?: string, options?: { token?: string; autoReconnect?: boolean; reconnectDelayMs?: number });

  onConnectionChange(fn: (connected: boolean) => void): () => void;
  onPortsChanged(fn: (ports: SerialPortDescriptor[]) => void): () => void;

  static probe(httpBaseUrl?: string, timeoutMs?: number): Promise<Record<string, unknown> | null>;
  connect(timeoutMs?: number): Promise<unknown>;
  disconnect(): void;
  listPorts(): Promise<SerialPortDescriptor[]>;
  open(path: string, options?: PortOpenOptions): Promise<BridgePort>;
  getStats(): Promise<Record<string, unknown>>;
  ping(timeoutMs?: number): Promise<{ rttMs: number; bridgeTimeUs: number }>;
}

export declare class BridgeSerialPortShim {
  readable: ReadableStream<Uint8Array> | null;
  writable: WritableStream<Uint8Array> | null;
  getInfo(): { usbVendorId?: number; usbProductId?: number; path: string; chipset: string };
  open(options?: PortOpenOptions): Promise<void>;
  getSignals(): Promise<{ clearToSend: boolean; dataSetReady: boolean; dataCarrierDetect: boolean; ringIndicator: boolean }>;
  setSignals(signals?: { dataTerminalReady?: boolean; requestToSend?: boolean; break?: boolean }): Promise<void>;
  close(): Promise<void>;
}

export declare class BridgeSerialAdapter {
  readonly bridge: WebSerialNative;
  constructor(url?: string, options?: { token?: string; autoReconnect?: boolean; reconnectDelayMs?: number });
  getPorts(): Promise<BridgeSerialPortShim[]>;
  requestPort(path?: string): Promise<BridgeSerialPortShim>;
}

export { WebSerialNative as UsbBridge };
