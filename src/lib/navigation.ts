import { reactive } from "vue";

export type ViewId = "bridge" | "scanner" | "watchlist" | "decompiler";

export interface DecompilerOpenRequest {
  id: number;
  path: string;
  methodToken: string;
}

export const nav = reactive<{
  activeView: ViewId;
  decompilerRequest: DecompilerOpenRequest | null;
}>({
  activeView: "bridge",
  decompilerRequest: null,
});

let requestCounter = 0;

/** Navigate to the Decompiler tab and open a linked assembly method. */
export function openDecompilerMethod(path: string, methodToken: string): void {
  if (!path.trim() || !methodToken.trim()) return;
  requestCounter += 1;
  nav.decompilerRequest = {
    id: requestCounter,
    path: path.trim(),
    methodToken: methodToken.trim(),
  };
  nav.activeView = "decompiler";
}
