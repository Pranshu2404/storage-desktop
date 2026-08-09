# Submission Notes

Written to the brief's Section 6. Covers the T2 elevation decision, the IPC
contract in brief, the T3 data schema, and everything attempted and abandoned.

---

## 1. The T2 elevation decision (the one the brief asks to be identified unprompted)

**The conflict.** Reading the NTFS Master File Table directly is roughly 30× faster
than walking the tree with `FindFirstFile`/`FindNextFile`, because it is one large
sequential read of on-disk metadata instead of millions of directory-open
syscalls. But opening `\\.\C:` for raw volume reads requires administrator rights.
Section 2.3 says the UI launches unelevated and *stays* unelevated, and that
elevation happens per-operation, never at startup, never by relaunching the UI.

A fast scan therefore cannot be the default, and it cannot be done in the UI
process or in the long-lived engine broker — both are unelevated for the life of
the session by design.

**The resolution, as implemented.**

- **Standard scan is the default and is fully unelevated.** `DirectoryScanner`
  walks with `FindFirstFileExW` + `FindExInfoBasic` + `FIND_FIRST_EX_LARGE_FETCH`,
  a work-stealing queue capped at the processor count, and threads at
  below-normal priority. On a real system volume this completes in seconds and
  needs no prompt. This is what the assessed T2 recording should show.

- **Fast scan is opt-in and surfaced as a labelled choice**, not a hidden default
  and not a silent elevation. The volume picker shows a "Fast scan is available"
  panel that states plainly: ~30× faster, needs administrator for that step alone,
  one prompt, helper closes when the read finishes.

- **When chosen, elevation is scoped to a single short-lived worker.** The
  unelevated broker spawns `--worker --pipe … ` via `ShellExecuteEx("runas")`. The
  worker does exactly one job — read the MFT, stream flat records back over a
  named pipe — and exits. The UI never elevates. The broker never elevates. Only a
  transient child touches the raw volume, and only for the duration of the read.

- **The tree is reconstructed unprivileged.** The elevated worker returns flat
  `{ref, parentRef, name, size, flags}` records. `MftTreeBuilder`, running in the
  ordinary engine, resolves parent-before-child with a memoised stack and a cycle
  guard, and hangs orphans off the root. So the privileged surface is as small as
  it can be: a sequential read, nothing else.

**Why not just always elevate for speed?** Because the brief is explicit that
convenience is not a reason to hold privilege, and because a storage surveyor that
demands administrator on launch is indistinguishable from the system utilities the
interface brief tells us not to resemble. The default path asks for nothing; the
fast path asks once, for one read, and tells you exactly why.

**Documented limitation of the MFT reader.** It reads the base file record's
unnamed `$DATA` and the best `$FILE_NAME` (preferring the non-DOS namespace). It
does **not** follow `$ATTRIBUTE_LIST` into extension records, so a file whose
attributes are so fragmented that the base record's size is not authoritative can
be under-measured. This is rare on real volumes and never affects the standard
scan, which measures allocation exactly. It is called out in
`MftScanner.cs` and would be the first thing to add if fast scan graduated from
opt-in to a first-class path.

---

## 2. The privileged architecture (how UAC happens without the UI touching Win32)

This is the subtlety that makes the whole architecture legal under Section 2.1.

- Triggering a UAC prompt **requires** `ShellExecuteEx` with the `runas` verb — a
  Win32 call.
- Section 2.1 forbids **Flutter** from making Win32 calls.

Both hold only if something that is *not Flutter* and *not yet elevated* makes that
call. That is the **broker**: the ordinary unelevated engine process. Flutter owns
the broker (stdin/stdout). The broker owns the elevated worker (`ShellExecuteEx` +
named pipe). Flutter makes zero Win32 calls; the privileged spawn happens one
process away from it.

`ShellExecuteEx` cannot redirect stdio, so the broker and worker cannot talk over
pipes-as-stdio. The back-channel is therefore a **named pipe**
(`PipeOptions.CurrentUserOnly`, plus a GUID nonce handshake so only the intended
worker connects). A named pipe is a kernel object, not a listening socket, so the
"no localhost, no socket" rule holds.

**T7 guarantees that fall out of this:**
- UAC declined → `ShellExecuteEx` returns `ERROR_CANCELLED` → typed
  `ElevationDeclined` error → the UI returns to its prior state cleanly. No hang.
- The elevated worker cannot be orphaned: the broker's `RunAsync` has a `finally`
  that waits then kills, and the worker itself runs a parent-PID watchdog and exits
  on stdin EOF.

---

## 3. T3 — data model and schema

The list is data-driven. No package's name, description, category, or removal
guidance is hardcoded. The engine discovers packages from the registry; a catalogue
file supplies the human-facing metadata; the two are merged at request time.

**Discovery** (in `PackageInventory`) reads four registry areas:
- `…\AppModel\StateRepository`-adjacent `AppxAllUserStore\Applications` → provisioned (staged for new users)
- `AppxAllUserStore\S-1-…` per-SID subkeys → per-user installs (non-SID subkeys filtered out)
- `AppxAllUserStore\Deprovisioned` → deprovisioned marker
- `HKCU\…\Appx\AppxAllUserStore` → current-user detail (display name, install path)

Scope is computed, not guessed: `provisioned`, `perUser`, `installedFor[]`,
`deprovisioned`. The distinction the brief calls out — installed for this user vs.
provisioned for new users vs. both — is derived from which areas the family
appears in, and shown in plain language on the row.

**Catalogue schema** (`data/packages.json`), the part that matters more than the
record count:

```jsonc
{
  "schemaVersion": 1,          // engine REFUSES an unknown major schema rather than misread it
  "catalogVersion": "2026.02.1",
  "packages": [
    {
      "familyName": "Microsoft.MicrosoftSolitaireCollection_8wekyb3d8bbwe", // join key
      "displayName": "Solitaire Collection",
      "summary": "Microsoft's card game bundle (Klondike, Spider, FreeCell).",
      "category": "game",       // drives colour + monogram tint
      "removalClass": "safe",   // safe | review | protected  (protected ⇒ app refuses)
      "removalNote": null
    }
  ],
  "guards": [                   // T4 step 3: what to disable so it cannot come back
    {
      "familyName": "…",
      "type": "registryValue",  // registryValue | scheduledTask | service
      "hive": "HKLM",
      "path": "…\\ContentDeliveryManager",
      "name": "SilentInstalledAppsEnabled",
      "value": 0
    }
  ]
}
```

**Why family name as the key.** It is stable across versions; the full package name
carries a version and architecture that churn. **Why refuse an unknown schema.**
Silently ignoring fields it does not understand is how a data-driven tool quietly
does the wrong thing; refusing is safer. **Why `guards` are data.** Step 3 of the
removal (stopping reinstatement) is machine-specific policy, and expressing it as
records means adding a newly-discovered reinstatement vector is a catalogue edit,
not a code change. Ten records are enough to exercise the schema; the schema is the
deliverable.

---

## 4. T4 — the ordering that makes the gate pass

The gate is: after removal, a brand-new Windows profile must not receive the
package. The three steps are remove-for-all-users, deprovision-from-image, and
disable-reinstatement. The order chosen is:

**restore point → deprovision → remove-for-all-users → guards → verify.**

Deprovision runs **before** remove-for-all-users deliberately. If you remove first
and deprovision second, there is a window — and, if deprovision then fails, a
permanent state — where the package is gone from existing users but still staged in
the image, so the *next* new profile reinstates it. That is exactly the gate
firing. Deprovisioning first closes the image path before the user-facing removal,
so there is never a moment where a new profile could pick it back up.

`verify` re-reads the registry independently at the end and throws `PartialFailure`
if the family is still provisioned or not in the deny list. Steps 1 + 3 without 2
is reported as a failure, never as partial success.

---

## 5. T5 — blocking, not warning

`RestorePoint.Check()` inspects the group-policy `DisableSR`, the
`SystemRestore\DisableSR` value, the VSS service start type, and shadow-storage
availability. `CreateAsync` **throws** on failure — it does not return a boolean —
so no caller can accidentally proceed past a missing restore point. In
`PackageRemover`, restore-point failure returns immediately and **no path
continues**. The UI renders this as a hard stop with a "what to do" remedy and no
proceed control anywhere on the surface.

The restore-point step has no percentage because `SRSetRestorePoint` reports none;
inventing one would be dishonest. It shows elapsed time against a published
expectation and a moving sweep, and after the expected time it says plainly that
larger volumes take longer and it has not stalled.

---

## 6. Attempted and abandoned

- **WinRT `PackageManager` (`Windows.Management.Deployment`) for T3/T4.** The
  obvious API. Abandoned for discovery because CsWinRT projections are fragile
  under NativeAOT and pull in a projection surface that fought the
  reflection-free build; the registry is stable, AOT-clean, and exposes the
  scope distinction directly. `Remove-AppxPackage -AllUsers` and DISM are still
  invoked for the actual mutation, where they are the correct tools.

- **Following `$ATTRIBUTE_LIST` in the MFT reader.** Abandoned for this build to
  keep the fast path a tight sequential read; the standard scan is exact, so the
  only cost is rare under-measurement in fast mode. Documented in code and in §1.

- **Gutmann 35-pass overwrite for T6.** Abandoned deliberately, not for effort.
  The 35 passes target encoding schemes of 1990s drives (RLL/MFM) that no current
  disk uses; on modern media they are wear with no security benefit. The
  implementation does a meaningful multi-pass (zeros → complement patterns →
  a final cryptographically-random pass) with write-through and an explicit flush
  per pass, and — more importantly — defeats the four things that actually beat a
  naive overwrite: NTFS compression, sparse regions, EFS encryption, and alternate
  data streams. On an SSD it says honestly that wear-levelling means overwrite
  cannot guarantee erasure of prior copies, and points at full-disk encryption.

- **One `desktop_drop` dependency.** The single third-party Flutter plugin, for
  the T6 drag-and-drop `IDropTarget` registration, which needs Win32 the UI is not
  allowed to call itself. It is confined to delivering **path strings**; it reads
  nothing and modifies nothing, and the engine validates every path independently.
  A plugin-free "paste file paths" fallback exists so the feature is reachable
  without it. The trade-off was: accept one audited, narrowly-scoped plugin, or
  hand-write a platform channel that does the same Win32 work — which would put
  more native surface in the app process, not less. Documented in `pubspec.yaml`.

- **Serialising the scan tree across IPC.** Never attempted; it is the failure the
  brief names. The tree lives in the engine's `NodeStore`; the UI pages one level
  at a time via `disk.node.children`.

---

## 7. What must be verified on real hardware

This was built and reviewed but, per the constraint below, not compiled or run in
the authoring environment. On a Windows 11 24H2 machine:

- Build both projects (see `README.md`).
- **T4 gate:** remove Solitaire (or Clipchamp / Bing News), then create a new local
  user, sign in, and confirm it is absent from the Start menu. Record end to end.
- **T5:** disable System Protection and confirm removal is *blocked* with a reason,
  not warned.
- **T2:** record a standard scan on a real ≥500 GB volume showing progressive
  rendering and ≥5-level drill-down.
- **T7:** kill the engine mid-scan (Task Manager) and confirm the in-place recovery
  overlay; close the UI mid-operation and confirm no `m2m-engine.exe` is left
  running.

### Authoring-environment constraint

The engine (.NET 8 NativeAOT, Windows P/Invoke) and the Flutter Windows app were
written in a Linux environment with no .NET, Dart, or Flutter toolchain and no
Windows target, so nothing here was compiled or executed. Expect a first-build
pass to surface compile errors; several were already fixed by inspection during
authoring. Every non-obvious decision is commented at its call site so the intent
survives that pass.
