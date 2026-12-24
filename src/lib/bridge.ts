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
