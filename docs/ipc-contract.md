# IPC Message Contract

Version 1.0. Transport, framing, envelope, and every method. This document is the
source of truth; the C# (`engine/Rpc/Protocol.cs`) and Dart
(`app/lib/ipc/protocol.dart`) types mirror it.

## Why this shape

The contract is built so that adding an operation never rewrites anything. Three
decisions carry that:

1. **A uniform envelope with opaque `params`/`result`.** The envelope layer
   (`JsonRpcServer`) never names a single method or DTO. A new operation is a
   handler registration plus a DTO; the framing, dispatch, cancellation, and
   error machinery are untouched.
2. **Long-running work returns only a handle.** Every operation that takes real
   time returns `{ opId }` immediately and reports progress and outcome as
   notifications keyed by that id. Adding a seventh or eighth long operation does
   not add a new progress mechanism — it reuses this one.
3. **Additive versioning.** The handshake carries `protocol.major/minor` and a
   `capabilities` list. New capabilities append to the list; new fields append to
   payloads. A client tolerates unknown capabilities and missing fields (see the
   Dart models — every `fromJson` defaults absent fields). The major number only
   changes if an existing shape changes incompatibly, which is the one thing this
   design is meant to avoid.

## Transport

- **Channel:** the UI (parent) spawns the engine and talks to it over the engine's
  **stdin/stdout**. No socket is opened — this satisfies the "no listening socket"
  rule literally. The elevated worker uses a **named pipe** to the broker for the
  same reason (a pipe is a kernel object, not a network endpoint).
- **Framing:** LSP-style. Each message is `Content-Length: <n>\r\n\r\n` followed
  by exactly `n` bytes of UTF-8 JSON. Chosen over newline-delimited JSON because a
  length prefix cannot be corrupted by a payload that happens to contain a
  newline, and it lets the reader allocate once per frame.
- **Encoding:** UTF-8 throughout.

## Envelope (JSON-RPC 2.0)

Request:
```json
{ "jsonrpc": "2.0", "id": 12, "method": "disk.scan.start", "params": { ... } }
```
Response (success):
```json
{ "jsonrpc": "2.0", "id": 12, "result": { ... } }
```
Response (error):
```json
{ "jsonrpc": "2.0", "id": 12,
  "error": { "code": -32001, "message": "…",
             "data": { "kind": "RestorePointBlocked", "remedy": "…", "retryable": false, "win32": 1058 } } }
```
Notification (no `id`, no reply):
```json
{ "jsonrpc": "2.0", "method": "disk.scan.progress", "params": { ... } }
```

### Error `kind` (the UI switches on this, never on `message`)

`Cancelled`, `AccessDenied`, `NotFound`, `Busy`, `Unsupported`, `BadRequest`,
`ElevationDeclined`, `ElevationFailed`, `RestorePointBlocked`, `PartialFailure`,
`Internal`. The UI also synthesises `EngineLost` when the process dies.

Every error carries `remedy` (what the user can do) separately from `message`
(what happened). Error states in the UI render the two distinctly.

## Cancellation

`$/cancel` is a **notification** carrying `{ opId }`. The server handles it inline,
ahead of the normal dispatch queue, so a cancel can never wait behind the
operation it is cancelling. Cancellation stops the work in the engine; the UI does
not merely stop listening.

## Methods

### session.handshake → HandshakeResult
First call after spawn. Returns `protocol{major,minor}`, `engine{version,arch,pid,elevated}`,
and `capabilities[]`. `elevated` is always false for the broker; if it is ever
true, `warning.brokerElevated` is added and the UI shows it, because that would
mean Section 2.3 was violated at launch.

### system.volumes.list → VolumeListResult
Fixed and removable volumes with size, cluster size, media type (ssd/hdd/unknown),
and `supportsFastScan` (NTFS + fixed).

### system.protection.status ({ volume }) → ProtectionStatus
Whether a System Restore point can be created on the volume, with `reason` and
`remedy` when it cannot. Read-only; no side effects. Used by removal preflight.

### disk.scan.start ({ volume, mode }) → { opId }
`mode` is `"standard"` (unelevated) or `"fast"` (elevated MFT). Emits:
- **disk.scan.progress** — `{ opId, scanId, phase, dirsScanned, filesScanned, bytesFound, deniedCount, currentPath, elapsedMs, dirtyNodes[] }`. The `scanId` appears on the first tick; `dirtyNodes` lists node ids whose aggregate changed, so the UI refetches only what it is showing.
- **disk.scan.completed** — totals + `cancelled`.
- **disk.scan.failed** — `{ message, detail }` (fast-scan elevation problems land here).

### disk.node.children ({ scanId, nodeId, offset, limit, sort, tailFraction }) → ChildrenResult
The paging primitive. Returns one level's children, sorted and windowed. The full
tree is never serialised. `tailFraction` folds sub-threshold children into one
synthetic aggregate node so the treemap stays legible.

### disk.node.path ({ scanId, nodeId }) → BreadcrumbResult
Ancestor chain, root first, for the breadcrumb.

### disk.scan.release ({ scanId }) → true
Frees the engine-side node store. Called when the UI abandons a scan.

### packages.list → PackageListResult
Every package with `scope{perUser, provisioned, installedFor[], deprovisioned}`,
catalogue-sourced `summary`/`category`/`removalClass`, and `warnings[]` for any
registry areas that could not be read.

### packages.remove.preflight ({ familyName }) → PreflightResult
The plan (`steps[]`), protection status, `blockers[]`, and a single-use
`confirmToken`. A non-empty `blockers[]` means the UI shows a hard stop with no
proceed control (restore point unavailable, or protected package).

### packages.remove.start ({ familyName, confirmToken }) → { opId }
Rejected if the token expired or blockers exist. Emits:
- **packages.remove.progress** — per-step `StepProgress { stepId, status, message, detail, elapsedMs, expectedMs }`.
- **packages.remove.completed** / **packages.remove.failed** — `RemovalResult` with per-step outcomes, `partial`, `restorePointSequence`, `rollbackHint`.

### shred.preflight ({ paths[] }) → ShredPreflightResult
Per-target size, attributes (encrypted/compressed/sparse), alternate streams,
`locked` with named `holders[]`, `requiresElevation`, media type, plus
`advisories[]` (SSD limitation, EFS, locks) and a `confirmToken`.

### shred.start ({ paths[], passes, confirmToken, elevate }) → { opId }
`elevate` is only set after the user explicitly acknowledged an elevated retry.
Emits:
- **shred.progress** — `{ path, fileIndex, fileTotal, pass, passTotal, bytesWritten, bytesTotal, elapsedMs }`.
- **shred.completed** / **shred.failed** — `ShredResult` with per-file `outcomes[]` (erased/locked/denied/failed/skipped) and holders for locked files.

## Adding an operation (worked example)

To add `disk.duplicate.find`:
1. Add request/result DTOs to `Protocol.cs`, register them in `EngineJson`.
2. Mirror them in `protocol.dart` with defaulted `fromJson`.
3. Register one handler in `EngineHandlers.Register`.
4. If long-running, return `{ opId }` and emit `disk.duplicate.progress` — reusing
   the existing operation/cancel/notify machinery.

No change to framing, envelope, dispatch, cancellation, error handling, or the
version number. That is the test T1 sets, and it is the reason for every choice
above.
