import { invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";

/** Call a C# backend handler. Resolves with the handler's `data` JSON value. */
export async function call<T>(method: string, params?: unknown): Promise<T> {
  return await invoke<T>("dotnet_invoke", { method, params: params ?? null });
}

/** Subscribe to an event emitted by C# through BridgeRuntime.Emit(). */
export async function onEvent<T>(
  event: string,
  handler: (payload: T) => void,
): Promise<UnlistenFn> {
  return await listen<T>(event, (message) => handler(message.payload));
}

export interface AppInfo {
  name: string;
  bridge: string;
  dotnetVersion: string;
  runtime: string;
  os: string;
  architecture: string;
  processId: number;
}

export interface PingResult {
  pong: boolean;
  timeUtc: string;
}

export interface TickEvent {
  count: number;
  timeUtc: string;
}

export interface ScannerProcess {
  pid: number;
  name: string;
  cmdline: string;
}

export interface ScannerProcessSummary {
  pid: number;
  name: string;
  totalRegions: number;
  readableRegions: number;
  writableRegions: number;
  executableRegions: number;
  readableBytes: number;
  canReadMemory?: boolean;
}

export type ScannerValueType =
  | "U8"
  | "I8"
  | "U16"
  | "I16"
  | "U32"
  | "I32"
  | "U64"
  | "I64"
  | "F32"
  | "F64"
  | "Utf8String"
  | "Utf16String"
  | "BytePattern";

export type ScannerCompare =
  | "Exact"
  | "Changed"
  | "Unchanged"
  | "Increased"
  | "Decreased";

export interface ScannerHit {
  address: string;
  value: string;
}

export interface ScannerScanResponse {
  sessionId: string;
  operationId: string;
  pid: number;
  valueType: ScannerValueType;
  value: string;
  hitCount: number;
  truncated: boolean;
  elapsedMs: number;
  previewLimit: number;
  hits: ScannerHit[];
}

export interface ScannerPageResponse {
  sessionId: string;
  valueType: ScannerValueType;
  total: number;
  offset: number;
  limit: number;
  truncated: boolean;
  hits: ScannerHit[];
}

export interface ScannerProgressEvent {
  kind: "scan" | "refine";
  operationId: string;
  sessionId: string;
  workDone: number;
  workTotal: number;
  hitCount: number;
}
