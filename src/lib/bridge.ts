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
  executable?: string;
  displayName?: string;
  kind?: "game" | "launcher" | "process";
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

export type ScannerScanScope = "AllReadable" | "WritableOnly";

export interface ScannerHit {
  address: string;
  region?: string;
  value: string;
}

export interface ScannerScanResponse {
  sessionId: string;
  operationId: string;
  pid: number;
  valueType: ScannerValueType;
  value: string;
  scope?: ScannerScanScope;
  maxResults?: number;
  historyDepth?: number;
  hitCount: number;
  truncated: boolean;
  initialTruncated?: boolean;
  elapsedMs: number;
  previewLimit: number;
  changedCount?: number;
  unreadableCount?: number;
  undone?: boolean;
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
  kind: "scan" | "refine" | "refresh" | "smart" | "pointer";
  operationId: string;
  sessionId: string;
  workDone: number;
  workTotal: number;
  hitCount: number;
  label?: string;
}

export interface LinkedMethod {
  assemblyName: string;
  assemblyPath: string;
  typeName: string;
  typeToken: string;
  methodToken: string;
  signature: string;
}

export interface WatchItem {
  id: string;
  pid: number;
  address: string;
  valueType: ScannerValueType;
  value: string;
  frozen: boolean;
  frozenValue: string | null;
  notes: string;
  error: string | null;
  linkedMethod?: LinkedMethod | null;
}

export interface WatchResponse {
  watches: WatchItem[];
  undoCount: number;
  watch?: WatchItem;
  undone?: boolean;
  removed?: boolean;
  restoredValue?: string;
  address?: string;
  loaded?: boolean;
  saved?: boolean;
  name?: string;
  tables?: string[];
  deleted?: boolean;
}

export interface TablesListResponse {
  tables: string[];
}

export interface SnapshotInfo {
  id: string;
  label: string;
  pid: number;
  valueType: ScannerValueType;
  savedAtUtc: string;
  entryCount: number;
  unreadableCount?: number;
}

export interface SnapshotSaveResponse {
  saved: boolean;
  snapshot: SnapshotInfo;
}

export interface SnapshotListResponse {
  snapshots: SnapshotInfo[];
}

export interface SnapshotChange {
  address: string;
  oldValue: string;
  newValue: string;
}

export interface SnapshotEntryValue {
  address: string;
  value: string;
}

export interface SnapshotDiffResponse {
  a: SnapshotInfo;
  b: SnapshotInfo;
  valueType: string;
  changedCount: number;
  addedCount: number;
  removedCount: number;
  previewLimit: number;
  changed: SnapshotChange[];
  added: SnapshotEntryValue[];
  removed: SnapshotEntryValue[];
}

export interface PointerChainJson {
  depth: number;
  addresses: string[];
  target: string;
  baseRegion: string;
}

export interface PointerScanResponse {
  operationId: string;
  pid: number;
  targetAddress: string;
  maxDepth: number;
  chainCount: number;
  scannedBytes: number;
  elapsedMs: number;
  chains: PointerChainJson[];
}

export interface DecompilerAssemblyInfo {
  path: string;
  name: string;
  version: string;
  moduleName: string;
  typeCount: number;
  methodCount: number;
  fieldCount: number;
  entryPointToken: string;
}

export interface DecompilerLoadResponse {
  assemblyId: string;
  info: DecompilerAssemblyInfo;
}

export interface ManagedTypeSummary {
  token: string;
  namespace: string;
  name: string;
  fullName: string;
  kind: string;
  baseType: string;
  methodCount: number;
  fieldCount: number;
  isNested: boolean;
}

export interface ManagedFieldInfo {
  token: string;
  name: string;
  typeName: string;
  accessibility: string;
  isStatic: boolean;
  isLiteral: boolean;
}

export interface ManagedMethodInfo {
  token: string;
  name: string;
  signature: string;
  returnType: string;
  accessibility: string;
  isStatic: boolean;
  isAbstract: boolean;
  isVirtual: boolean;
  isConstructor: boolean;
  isGeneric: boolean;
  ilSize: number;
  parameterTypes: string[];
  parameterNames: string[];
}

export interface DecompilerTypeDetail {
  token: string;
  namespace: string;
  name: string;
  fullName: string;
  kind: string;
  baseType: string;
  fields: ManagedFieldInfo[];
  methods: ManagedMethodInfo[];
}

export interface DecompilerTypesResponse {
  total: number;
  offset: number;
  limit: number;
  types: ManagedTypeSummary[];
}

export interface DecompilerMethodSearchHit {
  typeToken: string;
  typeFullName: string;
  methodToken: string;
  name: string;
  signature: string;
}

export interface DecompilerSearchResponse {
  types: ManagedTypeSummary[];
  methods: DecompilerMethodSearchHit[];
}

export interface DecompilerInstruction {
  offset: number;
  offsetHex: string;
  opCode: string;
  operand: string;
}

export interface DecompilerDecompileResponse {
  methodToken: string;
  typeToken: string;
  declaringType: string;
  signature: string;
  returnType: string;
  isStatic: boolean;
  isConstructor: boolean;
  isGeneric: boolean;
  isAbstract: boolean;
  source: string;
  editTemplate: string;
  fullySupported: boolean;
  unsupportedCount: number;
  localCount: number;
  localTypes: string[];
  instructions: DecompilerInstruction[];
}

export interface DecompilerXref {
  callerTypeToken: string;
  callerType: string;
  callerMethodToken: string;
  callerMethod: string;
  signature: string;
  offset: number;
  opCode: string;
}

export interface DecompilerXrefsResponse {
  token: string;
  count: number;
  xrefs: DecompilerXref[];
}

export interface CompileDiagnostic {
  severity: string;
  id: string;
  message: string;
  line: number;
  column: number;
}

export interface CompilePreviewResponse {
  success: boolean;
  diagnostics: CompileDiagnostic[];
}

export interface PatchRecord {
  id: string;
  active: boolean;
  appliedAtUtc: string;
  revertedAtUtc: string | null;
  assemblyPath: string;
  typeName: string;
  methodToken: string;
  methodSignature: string;
  backupPath: string;
  originalSha256: string;
  patchedSha256: string;
  note: string;
}

export interface ApplyPatchResponse {
  success: boolean;
  diagnostics: CompileDiagnostic[];
  patch?: PatchRecord;
  reloaded?: boolean;
  restartRequired?: boolean;
}

export interface PatchesResponse {
  patches: PatchRecord[];
}

export interface RevertPatchResponse {
  reverted: boolean;
  patchId: string;
  assemblyPath: string;
  backupPath: string;
  restoredSha256: string;
  reloadedAssemblyIds: string[];
}

export interface ScannerMultiScanCandidate {
  label: string;
  valueType: ScannerValueType;
  value: string;
}

export interface ScannerScanGroup extends ScannerScanResponse {
  label: string;
}

export interface ScannerMultiScanResponse {
  operationId: string;
  pid: number;
  elapsedMs: number;
  groups: ScannerScanGroup[];
}

export interface DecompilerBinaryCandidate {
  path: string;
  name: string;
  relativePath: string;
  source: string;
  kind: "managed" | "native" | string;
  isManaged: boolean;
  isElf?: boolean;
  isPe?: boolean;
  sizeBytes: number;
}

export interface DecompilerDiscoveryResponse {
  pid: number;
  name: string;
  displayName: string;
  kind: string;
  executable: string;
  workingDirectory: string;
  gameDirectory: string;
  managedDirectory: string;
  il2cppLikely: boolean;
  managedCount: number;
  nativeCount: number;
  candidates: DecompilerBinaryCandidate[];
}

export interface NativeImportJson {
  name: string;
  gotAddress: string;
  stubAddress: string;
}

export interface NativeSectionJson {
  name: string;
  type: number;
  flags: string;
  address: string;
  size: number;
}

export interface NativeBinaryInfoJson {
  path: string;
  fileName: string;
  elfType: string;
  machine: string;
  entryPoint: string;
  sectionCount: number;
  segmentCount: number;
  symbolCount: number;
  functionCount: number;
  analyzedFunctionCount: number;
  functionListTruncated: boolean;
  importCount: number;
  relocationCount: number;
  stringCount: number;
  imports: NativeImportJson[];
  sections: NativeSectionJson[];
}

export interface NativeLoadResponse {
  binaryId: string;
  info: NativeBinaryInfoJson;
}

export interface NativeFunctionSummaryJson {
  address: string;
  name: string;
  size: number;
  source: string;
  isExported: boolean;
}

export interface NativeFunctionsResponse {
  total: number;
  offset: number;
  limit: number;
  functions: NativeFunctionSummaryJson[];
}

export interface NativeInstructionJson {
  address: string;
  length: number;
  bytes: string;
  mnemonic: string;
  operands: string;
  text: string;
  unsupported: boolean;
  annotation: string | null;
}

export interface NativeBasicBlockJson {
  start: string;
  end: string;
  successors: string[];
  isReturn: boolean;
  hasUnsupported: boolean;
  instructionCount: number;
}

export interface NativeXrefJson {
  fromAddress: string;
  fromFunction: string;
  toAddress: string;
  kind: string;
  targetLabel: string;
}

export interface NativeFunctionDetailResponse {
  address: string;
  name: string;
  size: number;
  source: string;
  isExported: boolean;
  fullySupported: boolean;
  unsupportedCount: number;
  pseudoC: string;
  assembly: string;
  calls: string[];
  stringsReferenced: string[];
  blocks: NativeBasicBlockJson[];
  references: NativeXrefJson[];
  callers: NativeXrefJson[];
  instructions: NativeInstructionJson[];
}

export interface NativeStringEntry {
  address: string;
  value: string;
}

export interface NativeStringsResponse {
  total: number;
  offset: number;
  limit: number;
  strings: NativeStringEntry[];
}

export interface NativeAssembleResponse {
  success: boolean;
  bytesHex: string;
  length: number;
  error: string;
}

export interface NativePatchRecord {
  id: string;
  target: "elf" | "pe" | "process" | string;
  active: boolean;
  appliedAtUtc: string;
  revertedAtUtc: string | null;
  filePath?: string;
  pid?: number;
  address: string;
  section?: string;
  originalBytesHex: string;
  patchedBytesHex: string;
  backupPath?: string;
  note: string;
}

export interface NativePatchListResponse {
  patches: NativePatchRecord[];
}

export interface NativePatchRevertResponse {
  reverted: boolean;
  patchId: string;
  target: string;
  filePath?: string;
  pid?: number;
  address?: string;
  revertedAtUtc: string;
}

export interface NativeDebugRegisters {
  rip: string;
  rsp: string;
  rbp: string;
  rax: string;
  rbx: string;
  rcx: string;
  rdx: string;
  rsi: string;
  rdi: string;
  r8: string;
  r9: string;
  r10: string;
  r11: string;
  r12: string;
  r13: string;
  r14: string;
  r15: string;
  eflags: string;
}

export interface NativeDebugAttachResponse {
  sessionId: string;
  pid: number;
  registers: NativeDebugRegisters;
}

export interface NativeDebugStopResponse {
  sessionId: string;
  running: boolean;
  exited: boolean;
  signal: number;
  reason: string;
  breakpointAddress: string | null;
  watchpointAddress: string | null;
  registers: NativeDebugRegisters | null;
}

export interface ModCompileResponse {
  success: boolean;
  modId: string;
  name: string;
  sourcePath: string;
  path: string;
  sizeBytes: number;
  compiler: string;
  exitCode: number;
  diagnostics: string;
  createdAtUtc: string;
}

export interface ModInjectResponse {
  injected: boolean;
  pid: number;
  libraryPath: string;
  handle: string;
}

export interface PeSectionJson {
  name: string;
  virtualAddress: string;
  virtualSize: number;
  rawPointer: number;
  rawSize: number;
  executable: boolean;
  writable: boolean;
  characteristics: string;
}

export interface PeImportJson {
  dll: string;
  name: string;
  iatRva: string;
  iatVa: string;
}

export interface PeExportJson {
  name: string;
  ordinal: number;
  rva: string;
  va: string;
  forwarder: string;
}

export interface PeStringJson {
  va: string;
  value: string;
}

export interface PeInstructionJson {
  address: string;
  length: number;
  bytes: string;
  text: string;
  unsupported: boolean;
}

export interface PeBinaryInfoJson {
  path: string;
  fileName: string;
  format: string;
  machine: string;
  imageBase: string;
  entryPointRva: string;
  entryPointVa: string;
  sizeOfImage: number;
  sectionCount: number;
  importCount: number;
  exportCount: number;
  stringCount: number;
  fileSize: number;
  sections: PeSectionJson[];
  imports: PeImportJson[];
  exports: PeExportJson[];
  strings: PeStringJson[];
  entryInstructions: PeInstructionJson[];
}

export interface PeLoadResponse {
  peId: string;
  info: PeBinaryInfoJson;
}
