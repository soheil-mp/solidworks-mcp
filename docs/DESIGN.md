# solidworks-mcp: design and implementation plan

Status: v0.1 in development · Tested: SOLIDWORKS 2025 SP1.2 Premium (English UI, Windows 11). Other versions: untested.
License: MIT.

This document is the plan of record. Every tool, convention and quality bar in this repository is defined here.
When the plan and the code disagree, update one of them in the same change.

Revision 2 adds the outcome of a review by six critics: agent UX, COM robustness, safety, testing, OSS distribution and
completeness. It also adds the verified SDK behaviour in [`mcp-sdk-notes.md`](mcp-sdk-notes.md). The main changes:
- a target-document ownership model;
- dialog provenance;
- a per-process preference journal with compare-and-swap restore;
- a path policy;
- honest verification with rollback;
- query-style entity references;
- object_verb tool names;
- VBA off by default;
- server instructions;
- an offline test tier.

---

## 1. Goals and non-goals

### Goals
1. **LLM agents drive SOLIDWORKS reliably** from any MCP client (Claude Code, Claude Desktop, VS Code, Cursor, …). They can
   model parts, build assemblies, make drawings, inspect geometry, export and import, and run basic FEA.
2. **Correct by construction.** The code is typed against SolidWorks' official interop and `dynamic` is forbidden. A wrong
   member or argument count is a build error.
3. **Truthful results.** Every state-changing tool checks its own effect and reports a failure as a failure. If a call
   fails, it rolls back what it created. No tool reports success for something it didn't do.
4. **It never hangs silently and never corrupts user settings.** It never modifies, closes or overwrites the user's
   documents or files unless the user allowed it explicitly.
5. **Built for agents.** Tools are focused and composable. Selection is geometric (by point, query or id). Units are mm
   and degrees. Results carry the ids and names needed for the next step, and error messages say what to do next.
6. **Easy to adopt.** One build command. No proprietary binaries in the repo. Clear documentation. A Claude Code skill
   ships with it.

### Non-goals (v1)
- PDM, Electrical, Routing, Composer, CAM, Visualize, Plastics and Flow Simulation (separate products; M8 lists them
  as its Tier 3, §7.2).
- Design tables, mold tools and motion; `vba_run` remains the escape hatch. Weldment structural members, hem, miter
  and jog, component patterns and mirror, GD&T and exploded views were out of scope for v0.1 too; milestone M7
  (§7) adds them. Milestone M8 (§7.2) plans the gaps an engineering project hits next; motion, mold tools and design
  tables are in its Tier 2.
- Platforms other than Windows. The transport is stdio only in v1.
- An in-process add-in mode (future).

---

## 2. Lessons that drive this design

These come from live testing all 187 tools of an existing SolidWorks MCP server (about 115 were broken or silently
wrong), from building verified workarounds for every feature, and from the design review.

| # | Observed failure | Design response |
|---|---|---|
| L1 | Calls to members that don't exist, wrong argument counts and wrong enums, hidden by late binding. | C# typed against `SolidWorks.Interop.*`; named enum constants; a live test for every tool. |
| L2 | "Fake success": an empty chamfer feature, a cut that made a boss, an ignored material, a hard-coded geometry check, a close-all that did nothing. | Mandatory verification (§3.12): feature-identity diff, error codes, face count, intent checks and rollback on failure. |
| L3 | Faces, edges and vertices could not be selected. | EntityRef (§3.8) by id, by point, by query or by name; listings return pick points that resolve back. |
| L4 | Selection marks were impossible to set. | Feature tools take explicit entity parameters and set marks internally. No selection state carries over between calls. |
| L5 | One modal dialog froze every later call. | An STA dispatcher with per-call timeouts and BUSY; a watchdog with provenance; an early DIALOG_BLOCKING; the dialog tools bypass the queue. |
| L6 | Exports overwrote unrelated system preferences. | PreferenceScope (§3.10): an allow-list, a per-process journal and compare-and-swap restore. |
| L7 | The default template was CGS, so bare numbers in equations meant cm. | New documents use MMGS; inputs and outputs are mm, degrees and kg. |
| L8 | Sketch inference snapped points (r = 1 became 0.9289). | `AddToDB` is on while the server draws, and restored afterwards. |
| L9 | The VBA tool reported success when the macro crashed or never compiled. | `vba_run` wraps the code, traps errors, captures output and detects macros that didn't compile. It is off by default. |
| L10 | Screenshots were BMP files under a `.png` name. | `view_screenshot` returns an inline PNG, downscaled. |
| L11 | The bounding box covered one body; documents had null titles. | Typed interop; boxes computed over all bodies. |
| L12 | A decimal-comma locale broke number formatting. | Invariant culture everywhere; values come from the API as doubles, never from display strings. |
| L13 | 187 tools, many redundant or fake, used up client context. | About 120 focused tools with one naming rule; toolsets (`SWMCP_TOOLSETS`); a size budget for `tools/list`. |
| L14 | Tools acted on whatever document was active, and could close the user's work. | A target document, ownership classes, close by identity and no discards (§3.7). |
| L15 | Arrays and Nothing/Empty were marshalled wrongly. | `ComArgs` holds the VARIANT constants and array builders; recipes record which VARTYPE they need. |
| L16 | With embedded interop types the compiler imports every VARIANT as `dynamic`, so typed calls silently become late-bound. An extension method named like an interop member is shadowed by that member. | The `ForbidDynamic` build target removes `Microsoft.CSharp`, so any dynamic use is a build error. VARIANT results go through `SwExt` and `ComArgs`, and extension names must not clash with interop members. |
| L17 | The SDK hides every exception except `McpException`, silently ignores misspelled arguments, emits only the annotations that are explicitly set, and logs to stdout by default. | A call-tool filter maps errors and validates argument names (§3.5); all four annotations are set on every tool; the host is empty and logs to stderr. |
| L18 | Component bodies report part-space geometry. | Assembly queries map points through the component transform (§3.8). |

---

## 3. Architecture

```
MCP client (Claude Code / Desktop / …)
        │  JSON-RPC over stdio (protocol 2025-06-18 and 2026-07-28)
┌───────▼─────────────────────────────────────────────────────────────┐
│ SolidWorksMcp.Server  (net10.0-windows exe "solidworks-mcp")
│  • empty Host, stderr + file logging, invariant culture, Console.Out→stderr
│  • ServerInstructions, McpJson (snake_case enums), ToolErrorFilter, catalog check
│  • Tool classes [McpServerToolType] per area → Core services → JSON text
└───────┬─────────────────────────────────────────────────────────────┘
        │  plain DTOs (no COM types cross this boundary)
┌───────▼─────────────────────────────────────────────────────────────┐
│ SolidWorksMcp.Core  (class library; embeds the SolidWorks interop types)
│  • SwSession: attach, StaDispatcher, OleMessageFilter, DialogWatchdog, cross-process lock
│  • DocumentRegistry (target, ownership), EntityRegistry/Resolver/TopoQuery
│  • PreferenceScope + journal, PathPolicy, Verify (snapshots, predicates, rollback)
│  • Services per area: Documents, Inspect, Sketch, Features, Reference, Bodies, SheetMetal,
│    Assembly, Drawing, Export, Properties, Simulation, Automation
└───────┬─────────────────────────────────────────────────────────────┘
        │  COM (out of process) on one STA thread
┌───────▼──────────┐
│ SLDWORKS.exe     │
└──────────────────┘
```

### 3.1 Projects
| Project | Kind | Notes |
|---|---|---|
| `src/SolidWorksMcp.Core` | class library | The only assembly that references `SolidWorks.Interop.{sldworks,swconst,cosworks}`, embedded. Its public API exposes DTOs and services only. Its `ForbidDynamic` target makes any `dynamic` use a build error. |
| `src/SolidWorksMcp.Server` | console exe `solidworks-mcp` | The MCP host and tools. It depends on Core, `ModelContextProtocol` 2.3.0 and `Microsoft.Extensions.Hosting` 10.0.x. The SDK analyzer is removed by a build target. |
| `tests/SolidWorksMcp.UnitTests` | xUnit v3 | **Offline; CI.** It compiles the interop-free Core files (units, transforms, dispatcher, journal, path policy, dialog rules, JSON, filters) as linked sources. It needs no SOLIDWORKS to build or run. |
| `tests/SolidWorksMcp.LiveTests` | xUnit v3 | It needs a SOLIDWORKS installation to build. The catalog contract tests always run. Live tests run only with `SWMCP_LIVE_TESTS=1`, and then FAIL (never skip) if SOLIDWORKS can't be attached. |
| `tools/` | scripts | `mcp_smoke.py` (protocol and scenario runner), `install.ps1` (publish into a versioned folder and register), `check_repo.py` (forbidden-file guard), `dump_typelib.py` (writes local API dumps to `%LOCALAPPDATA%`, never into the repo). |

### 3.2 Threading and the COM dispatcher
- **One dedicated background STA thread** owns every SolidWorks COM object (`IsBackground = true`, so a hung COM call
  can't keep the process alive). Tool methods run on MTA thread-pool threads, several at once, and never touch COM.
- **OLE message filter** on the STA. It retries `SERVERCALL_RETRYLATER` every 150 ms, for up to 30 s, and stops as soon
  as the caller of the running operation has given up. Incoming calls are accepted.
- **Queue and timeouts.**
  - `InvokeAsync` waits at most `SWMCP_QUEUE_WAIT_S` (default 20 s) for its turn. Otherwise it is dropped (it can never
    run later) and fails with `BUSY`, naming the running operation.
  - The execution time limit counts from start: `SWMCP_TIMEOUT_S`, default **50 s**. That is below the 60 s request
    timeout of many clients. Long tools set their own limits and report progress.
  - A started call that overruns gets `TIMEOUT` and is *abandoned*: it keeps running, because COM can't be aborted, and
    its outcome goes to `lateCompletions` and `recentOps` (the last 10 operations, shown in `sw_status`). The next tool
    result carries a one-line notice about it.
- **Early `DIALOG_BLOCKING`.** The SolidWorks main window is disabled (a modal dialog is up) for more than 2.5 s
  during a call, the dialog was not there before the call started, and no rule of the call covers it. The caller then
  gets `DIALOG_BLOCKING`, with the dialog's text and buttons, instead of waiting for the timeout.
- **Cross-process lock.** Every operation holds the mutex `Local\solidworks-mcp-com`. Two Claude sessions, Claude
  Desktop and the test suite therefore never interleave calls into one SolidWorks. If the lock can't be acquired within
  the queue wait, the call fails with `BUSY`.
- **Cancellation.** The MCP CancellationToken drops a queued call. A running call is abandoned, as on timeout.
- **Bypass.** `dialog_list`, `dialog_respond` and the Win32 part of `sw_status` never enter the queue, so they work
  while the STA is blocked.
- **Fixed cost per call.** `RunAsync` sets `ISldWorks.CommandInProgress`, and the dispatcher gives it back once the
  operation, failed or abandoned ones too, and the release of its COM objects are over: without it SolidWorks answers
  every COM call in 1.5 to 34 ms instead of 0.1 ms. SolidWorks counts it, so the end of an operation also takes down what
  a server process that ended inside one left.
  Binding the document reads each open document's path once and matches in memory, so it grows with the number of loaded
  documents, not its square.
- **RCW hygiene.** After each operation that ran longer than 100 ms, the dispatcher runs `GC.Collect()` plus
  `WaitForPendingFinalizers()` on the STA, which releases transient faces, edges and features. Long-lived RCWs (the
  application, registry documents) are never force-released.
- **Progress.** Tools that can run for more than about 5 s report progress every 5 s (operation, elapsed time, visible
  dialogs). This resets idle timers in clients that honour progress.

### 3.3 Connection lifecycle
- **Attach** with `GetActiveObject("SldWorks.Application")` (P/Invoke). If SLDWORKS.exe is running but can't be
  attached (still starting, or a different elevation), the call returns `NOT_CONNECTED` with that diagnosis. **A
  second instance is never launched.**
- **Launch** happens only through `sw_connect {launch:true}`, or with `SWMCP_AUTO_LAUNCH=1` on the process's first
  attach. It uses COM activation (never `Process.Start`), so SolidWorks isn't a child of the server and survives it. It
  sets `Visible` and `UserControl` to true, then waits for `StartupProcessCompleted`.
- **On every attach:** cache the pid, the revision and the main-window HWND (`IFrame.GetHWndx64`); replay orphaned
  preference journals; reload the persisted document registry.
- **Disconnects** are `RPC_E_DISCONNECTED`, `RPC_S_SERVER_UNAVAILABLE`, `RPC_S_CALL_FAILED(_DNE)`,
  `RPC_E_SERVER_DIED(_DNE)`, `CO_E_OBJNOTCONNECTED` and `RPC_E_INVALID_OBJECT`. One of them triggers a probe of the
  application object; only a failed probe means SolidWorks is gone. A dead application drops every RCW, clears the
  registries and reports `NOT_CONNECTED`; the next call re-attaches. A stale document proxy raises `ENTITY_STALE`.
  `RPC_E_SERVERFAULT` becomes `INTERNAL`. Mutating calls are never retried across a reconnect.

### 3.4 Version support
The build compiles against the local installation's interop. A prebuilt binary that calls a member newer than the user's
SolidWorks is undefined behaviour, so v0.1 ships source builds only. Releases wait for a computed API floor (from the
embedded member list joined with the API help's availability data) and signed binaries. `sw_status` reports the
revision; untested majors get a warning.

### 3.5 Error model
- Core throws `SwException(code, message, hint)`. The Server's **ToolErrorFilter** turns any exception (from a tool, from
  argument binding or from serialization) into `CallToolResult{isError:true}` with the text `CODE: message Hint: hint`.
  The SDK's generic "An error occurred invoking" message is never used. Unknown argument names are rejected with
  suggestions, `null` for an optional argument means "use the default", and binding errors name the argument.
- Error text stays short (under 4,000 characters). Candidate lists are capped at 6.

| Code | Meaning |
|---|---|
| `NOT_CONNECTED` | SolidWorks isn't attached (not running, still starting, or at another elevation). |
| `NO_ACTIVE_DOC` | No document is open. |
| `WRONG_DOC_TYPE` | The target is the wrong document type. |
| `NOT_OWNED` | A write to a document the user didn't allow (§3.7). |
| `DOC_CLOSED` | The session's target document was closed. |
| `DIRTY` | Closing a document with unsaved changes needs `save` or `discard`. |
| `USER_BUSY` | The user is in a SolidWorks command (a PropertyManager is open). |
| `INVALID_ARGUMENT` | A parameter is invalid, missing or unknown. |
| `ENTITY_NOT_FOUND` | No entity matched; the nearest candidates are listed. |
| `ENTITY_AMBIGUOUS` | Several entities matched; candidates are listed with unique pick points. |
| `ENTITY_STALE` | An id no longer resolves, or its geometry changed. |
| `SKETCH_STATE` | A sketch is open when it must be closed, or the reverse. |
| `FEATURE_FAILED` | The API created nothing. |
| `REBUILD_ERROR` | The feature was created with an error (it was rolled back). |
| `VERIFY_FAILED` | The expected change didn't happen (it was rolled back). |
| `TIMEOUT` | The call exceeded its limit; it may still complete (see `recentOps`). |
| `BUSY` | Another operation or server holds SolidWorks; this call was dropped. |
| `DIALOG_BLOCKING` | A modal dialog blocks SolidWorks. |
| `IO_ERROR` | A file problem (including a refused overwrite). |
| `NOT_SUPPORTED` | The operation isn't supported (version, add-in, lightweight component). |
| `DISABLED` | The tool is turned off by configuration (VBA). |
| `VBA_ERROR` | The VBA code failed. |
| `INTERNAL` | An unexpected error (type and message included). |

Warnings (rebuild warnings, a re-activated target, a nearest-entity pick, a preference changed externally) don't fail a
call. They come back in `warnings[]`.

### 3.6 Dialog watchdog
- **Discovery** uses Win32 only, never COM. It finds visible top-level windows of the *attached* SLDWORKS pid with class
  `#32770`. Titles come from `GetWindowText`. Control texts come from `SendMessageTimeout(WM_GETTEXT)` with
  abort-if-hung, so a hung SolidWorks can't block `dialog_list`. The modal state is `!IsWindowEnabled(mainHwnd)`.
- **Provenance.** Each operation snapshots the visible dialogs when it starts, and **pre-existing dialogs are never
  auto-answered**. If the main window is already disabled when a COM tool is called, the call fails at once with
  `DIALOG_BLOCKING` and issues no COM call.
- **Auto-answers** come only from the running operation's rules: a title regex, a text regex and an exact button
  caption, pressed with `PostMessage(WM_COMMAND, ctrlId)`. A failed post is reported; GetLastError 5 means an
  elevation mismatch.

| Dialog | Operation | Answer |
|---|---|---|
| `Microsoft Visual Basic` run-time error | `vba_run`, `macro_run` | Capture the text, press **End**, return `VBA_ERROR`. |
| `Modify` (dimension) | dimension tools (fallback; toggle 10 is off during them) | **OK** |
| `Simulation` + "save" | `doc_close` of an owned document | **No**, or **Yes** with `save:true` |

- **Prevention beats answering.** Each operation's PreferenceScope pins the options that would open a dialog: 10
  (input dimension value), 230 (rebuild on activation), 291 and 690 (import diagnostics), 691 (3D Interconnect), 353
  (sheet-format dialog), 77 (errors at every rebuild), 70 (the STL info box). Open uses `swOpenDocOptions_Silent`.
- **`dialog_respond`** targets a handle from `dialog_list`. On dialogs the server didn't cause, it refuses buttons that
  discard, overwrite or delete (Don't Save, No on save prompts, Discard, Delete, Replace) unless `confirm:true` is given.
  Its description tells the agent to ask the user first.

### 3.7 Documents: target and ownership
- The registry tracks every document seen, with a handle (`D1`, `D2`, …) and a **class**:
  - **owned**: created, imported, or opened (and not already open) by this server. Full access.
  - **adopted**: a user document the agent was allowed to edit, through `doc_activate {doc, allowEdit:true}`. A backup
    copy is saved first under `%LOCALAPPDATA%\solidworks-mcp\backups`. Adopted documents can be edited, but they are
    never discarded and never renamed by Save As.
  - **foreign**: everything else. The server only reads these.
- **The target document.** `doc_new`, `doc_open` and `doc_activate` set it.
  - Every document tool acts on the target, or on an explicit `doc` parameter (a handle, title or path). Tools never act
    on `ActiveDoc` implicitly.
  - Before each **write**, the target is checked:
    - a foreign target gives `NOT_OWNED`;
    - a closed target gives `DOC_CLOSED`;
    - an open user command gives `USER_BUSY`;
    - a target that isn't active is re-activated, with a warning;
    - an update stamp that changed since the server's last write gives a warning ("modified outside the server").
- **Close.** It closes by identity: it refuses when two open documents share the title, and it reports any other
  document that disappeared. A dirty document needs `save:true` or `discard:true`. Foreign documents are never
  closed, and the user's documents are never discarded. Nothing is closed at shutdown.
- **Persistence.** The registry is persisted per SolidWorks session (`registry-<swPid>-<swStartTicks>.json`), so a
  restarted server re-claims what it created.
- **Undo.** `doc_undo` is allowed only when the document's update stamp still equals the one recorded after the server's
  last write, and only up to the number of server operations since then. Each mutating tool is wrapped in a named undo
  object (to verify live).

### 3.8 Entity references (selection model)
```jsonc
{ "id": "E12" }                                          // from a listing or a feature result (session-unique)
{ "at": [x, y, z] }                                      // nearest face/edge/vertex; type inferred from the parameter
{ "type": "face", "at": [x, y, z], "tolMm": 0.05 }
{ "where": { "type": "edge", "curve": "line", "parallelTo": "y" }, "expect": 4 }   // query (list parameters)
{ "name": "top" }                                        // standard plane, language-independent: front/top/right (xy/xz/yz)
{ "name": "Sketch2" }  { "name": "Fillet1" }  { "type": "body", "id": "B1" }
{ "type": "face", "component": "shaft-1", "at": [x, y, z] }   // assemblies: 'at' in that part's own coordinates
{ "type": "sketch_segment", "name": "Line3" }  { "type": "sketch_point", "at": [x, y] }  { "type": "origin" }
```
- **Ids** are session-unique and bound to their document. Each holds the persistent reference plus a signature: the
  kind, the surface or curve type, and a pick point in the entity's own coordinates. On resolution the
  persistent-reference status is mapped (Invalid or Deleted → `ENTITY_STALE`; Suppressed → a hint about the
  suppressed feature) and the signature is re-checked. A split or merged face therefore can't silently stand in for the
  original.
- **Point resolution** is a geometric search, independent of the view. It runs over all bodies, prefiltered by body box.
  - In assemblies, each component's bodies report part-space geometry, so the query point is mapped into component
    space through `Transform2`.
  - A hit within `tolMm` (default 0.01 mm) wins. Otherwise the nearest entity is accepted with a warning, if it lies
    within max(1 mm, 1% of the model diagonal) and the runner-up is at least twice as far (`strict:true` disables this).
  - Ties within max(1e-9 m, 1e-3·tol) give `ENTITY_AMBIGUOUS`, which lists the candidates with **interior pick
    points** that resolve uniquely.
- **Queries** (`where` plus `expect`) reuse the `face_list` / `edge_list` filter: type, surface or curve, normal,
  parallelTo, radius, length, near and within, extreme, feature, body, ofFace with loop, and component. A count other
  than `expect` gives an error that lists the matches.
- **Pick points.** For faces, the centroid of a large tessellation triangle, projected onto the face and kept away from
  its edges. For edges, the mid-parameter point. A pick point always resolves back to the same id (live test).
- **Selection** goes through `Select4`/`Select2` with `SelectData.Mark`, and is read back. Owned documents are cleared
  before and after each tool. In other documents the user's selection is preserved
  (`SuspendSelectionList`/`ResumeSelectionList`).

### 3.9 Sketch coordinates and directions
- SolidWorks is **Y-up**:
  - Top Plane = XZ, normal +Y;
  - Front Plane = XY, normal +Z;
  - Right Plane = YZ, normal +X.
- "Top" means +Y, and flat parts get their footprint on Top Plane.
- In sketch tools, `[x, y]` is sketch-local mm, and `[x, y, z]` is model mm projected along the sketch normal.
  `sketch_start` returns the sketch frame (origin, x axis, y axis and normal, in model space).
  - On Top Plane, the sketch point (x, y) is the model point (x, 0, −y).
  - On Right Plane, the sketch point (x, y) is the model point (0, y, −x).
- **Directions are intents, not API flags.**
  - Extrude takes `direction`: `"normal"` (the default for a boss), `"reverse"`, a model axis such as `"+y"`, or `"auto"`
    for cuts (into the material, chosen from the body box against the sketch plane).
  - Patterns take a model direction plus a spacing.
  - Results report `directionModel`.

### 3.10 Preferences
- `PreferenceScope` writes only allow-listed system ids (`Prefs/SystemPrefIds.cs`). Before each change it journals the
  original value to its process's journal (`prefs-journal-<pid>-<startTicks>.json`), then sets the value and reads it
  back.
- **On dispose** it restores in reverse order, verifies each value, and retries once, for pairs that depend on each
  other (STL quality after deviation and angle). Restore is **compare-and-swap**: a value that someone else changed in
  the meantime is left alone and reported.
- **Crash recovery.** On every attach, the server replays the journals of dead processes with the same compare-and-swap
  rule, into the same SolidWorks major version only.
- **Document-level transient state** is restored in a `finally` without a journal: display toggles 5/196/4/6,
  `AddToDB`, the view orientation and the display mode.

### 3.11 Files (PathPolicy)
- Relative paths resolve under `SWMCP_OUTPUT_DIR` (default `%USERPROFILE%\Documents\solidworks-mcp`), never under the
  working directory.
- Writes are allowed only under the user profile, `%TEMP%`, the output folder and `SWMCP_WRITE_ROOTS`.
- UNC, device, `\\?\` and ADS paths are rejected; `SWMCP_ALLOW_NETWORK_PATHS=1` allows shares.
- **Overwrites.**
  - Writing over an existing file needs `overwrite:true`.
  - A file this server didn't write in this session is first copied to `backups\<timestamp>\`, and the result reports
    `backupPath`.
  - Verification proves that the call wrote the file: the timestamp is fresh, the size is greater than 0, and the
    header magic and format details match. The result reports the path actually written.

### 3.12 Verification (the quality bar)
- **Tier A** applies to every feature-creating tool, inside the same STA operation.
  - **Before and after snapshots** of:
    - all feature IDs (`IFeature.GetID`, sub-features included);
    - per-body volume, area, box and count (`IBody2.GetMassProperties`, which also works while a sketch is open; else the
      sketch is closed first);
    - face and edge counts.
  - **Checks on the new features:**
    - the set of new feature IDs must be non-empty and match the tool's type signature (extrude → {ICE, Extrusion,
      Cut}; hole → HoleWzd + profile sketches; base flange → {SheetMetal, SMBaseFlange, FlatPattern});
    - `GetErrorCode2 == 0`;
    - solid features need `GetFaceCount() > 0`, which is what exposes the empty-chamfer fake.
  - **Volume sign**, asserted only where it is unambiguous:
    - cut and hole: ΔV < 0;
    - merged boss, revolve, sweep and loft: ΔV > 0, or one more body;
    - fillet, chamfer, draft and shell: |ΔV| > ε, or a face-count change, reported as `material: added | removed`.
- **Tier B** checks each tool's intent: the extrude cap at the requested depth, the hole diameter and depth, the pattern
  instance positions, the sketch geometry read back to 1e-6 m, the dimension value after the rebuild, the material name
  and density, and export headers and schemas.
- **Rollback.** When `FEATURE_FAILED`, `REBUILD_ERROR` or `VERIFY_FAILED` is raised after side effects, the server
  deletes the features it created (keeping the absorbed sketch) and checks that the baseline is back. The error says
  what was rolled back (`keepOnFailure:true` keeps it, for diagnosis).
- **Evidence.** Results report `verified {…}`, the created features' names and types, the `newFaces` ids with their
  geometry (up to 12), the model's new extents, and `resolved[]` (what each reference turned into).

### 3.13 Results
- Results are compact JSON text, built from camelCase DTOs with nulls omitted. Numbers are rounded: mm to 1e-6,
  derived quantities to sensible precision; NaN and Infinity never appear. Structured content is off.
- **Common envelope:**
  - `doc`: the document acted on;
  - `warnings[]`;
  - `dialogsHandled[]`;
  - `notice`: a late completion, if any.
- Lists take `limit` (default 50) and `offset`, and return `total` and `truncated`.
- `face_list`, `edge_list` and `feature_list` set `_meta["anthropic/maxResultSizeChars"]`.

### 3.14 Configuration
| Variable | Default | Effect |
|---|---|---|
| `SWMCP_TIMEOUT_S` | 50 | Execution time limit per call (long tools use more). |
| `SWMCP_QUEUE_WAIT_S` | 20 | Wait for a turn before `BUSY`. |
| `SWMCP_AUTO_LAUNCH` | off | Launch SolidWorks on the first attach if it isn't running. |
| `SWMCP_VBA` | off | `on` enables `vba_run` / `macro_run`. |
| `SWMCP_MACRO_DIRS` | any local folder | `;`-separated folders that `macro_run` may load from. |
| `SWMCP_OUTPUT_DIR` | `Documents\solidworks-mcp` | Base for relative paths. |
| `SWMCP_WRITE_ROOTS` | profile; temp; output folder | Extra allowed write roots (`;`-separated). |
| `SWMCP_ALLOW_NETWORK_PATHS` | off | Allow UNC paths. |
| `SWMCP_DATA_DIR` | `%LOCALAPPDATA%\solidworks-mcp` | Journals, registry, backups, logs. |
| `SWMCP_TOOLSETS` | all | Comma list of toolsets to expose (e.g. `session,documents,inspect,sketch,features`). |
| `SWMCP_READ_ONLY` | off | Expose only read-only tools. |
| `SWMCP_LOG_LEVEL` | Information | The file log is `logs\solidworks-mcp-<date>.log`; stderr gets Warning and above. |

---

## 4. Tool catalog

Conventions:
- **Names** are `object_verb` in snake_case. The verbs are `list` (a list), `info` (one object), `set` (update), `add`
  (create something attached) and `delete`. Creation tools of an area use the area noun (`feature_extrude`, `ref_plane`).
- **Parameters** are camelCase. Scalars carry a unit suffix (`depthMm`, `angleDeg`, `radiusMm`). Coordinate arrays
  are in mm. Enums are snake_case strings.
- **Annotations:** all four hints (`ReadOnly`, `Destructive`, `Idempotent`, `OpenWorld = false`) and a `Title` on
  every tool. Only `vba_run` and `macro_run` are `OpenWorld = true`, and they also carry
  `anthropic/requiresUserInteraction`.
- **Descriptions** start with the search keywords and say what is verified. Every parameter has a `[Description]`.
- **Common parameter:** document tools take an optional `doc` (handle, title or path).

**Status:** ✅ verified live, 🧪 implemented and untested, ⏳ planned, ⚠ API path unresolved (behind
`SWMCP_EXPERIMENTAL=1` until green). The tools planned for M8 are in §7.2, those for M9 in §7.3.

### 4.1 Session (toolset `session`) — M0
| Tool | Purpose | Status |
|---|---|---|
| `sw_status` | Connection, revision, pid, attachability, target and active document, owned documents, UI blocked, visible dialogs, the running operation, `recentOps`, late completions, pending journals, configuration warnings and the server version. The Win32 parts work even while the STA is blocked. | ⏳ |
| `sw_connect` | Attach, or launch with `launch:true`. Reports the revision and recovered preferences. | ⏳ |
| `dialog_list` | Visible SolidWorks dialogs: handle, title, text, buttons, origin. **Bypasses the queue.** | ⏳ |
| `dialog_respond` | Press a button on a dialog by handle (destructive buttons on foreign dialogs need `confirm`). **Bypasses the queue.** | ⏳ |
| `sw_help` | Agent guide topics: conventions, entity references, workflows (plate, enclosure, assembly, drawing, edit), recovery. | ⏳ |

### 4.2 Documents (toolset `documents`) — M0/M1
| Tool | Purpose | Status |
|---|---|---|
| `doc_new` | A part, assembly or drawing (drawings in M4); units default to MMGS; optional template and name. It becomes the target. | ⏳ |
| `doc_open` | Open a native file (silent; it reports missing references), or import STEP/IGES/Parasolid/STL via `LoadFile4`. An already open file is returned as foreign with `alreadyOpen`. | ⏳ M1 |
| `doc_list` | Open documents: handle, title, path, type, dirty, access (owned / adopted / foreign), active, target, units. | ⏳ |
| `doc_activate` | Make a document active and the target; `allowEdit:true` adopts a user document (with a backup). | ⏳ |
| `doc_save` | `mode`: `inPlace`, `as` (renames; owned only) or `copy`. Overwrite policy; it warns when an older file is upgraded. | ⏳ |
| `doc_close` | Close by identity; a dirty document needs `save` or `discard`; foreign documents are never closed. | ⏳ |
| `doc_rebuild` | Rebuild (`force` for a full rebuild); returns the features with errors (`GetWhatsWrong`). | ⏳ M1 |
| `doc_undo` | Undo the last N server operations (stamp-guarded). | ⏳ M1 |
| `doc_units_set` | Set the unit system (owned documents; it refuses when equations contain unitless numbers). | ⏳ M1 |

### 4.3 Inspection (toolset `inspect`) — M0/M1
| Tool | Purpose | Status |
|---|---|---|
| `model_info` | Type, units, configurations, material, bodies (count, volume), total mass and volume, bounding box, feature count, open sketch. It returns `SKETCH_STATE` hints instead of zeros. | ⏳ |
| `feature_list` | The feature tree: name, type, error/warning, suppressed, parents and children, rollback state. Mates and components for assemblies. | ⏳ |
| `face_list` | Faces matching a filter, each with id, surface, area, pick point, normal or axis and radius, feature, body and component. | ⏳ |
| `edge_list` | Edges matching a filter, each with id, curve, length, start, end and mid points, radius, center, axis, direction and adjacent face ids. | ⏳ |
| `vertex_list` | Vertices with id and point. | ⏳ M1 |
| `body_list` | Bodies with id, name, type, volume, area, box and face count. | ⏳ M1 |
| `model_measure` | Distance, normal distance, angle and deltas between two references. | ⏳ M1 |
| `model_mass` | Mass properties of the document or one body, with labelled units. | ⏳ M1 |
| `model_check` | Body checks (`IBody2.Check3`): the faults found. | ⏳ M1 |
| `view_screenshot` | An inline PNG (downscaled) of the target document. Options: views, display mode, zoom to fit, hide planes and sketches (restored afterwards), and a file path. | ⏳ |

### 4.4 Sketch (toolset `sketch`) — M0 basic, M1 complete
| Tool | Purpose | Status |
|---|---|---|
| `sketch_start` | Open a sketch on a plane or a planar face (or a 3D sketch). Returns the sketch name, the frame and the face bounds in sketch coordinates. | ⏳ |
| `sketch_add` | Add entities in one all-or-nothing call (fields per kind below). Returns, per entity, the segment names (rectangle sides named), geometry in sketch and model coordinates, and the contour status (closed loops, open ends, regions). | ⏳ |
| `sketch_finish` | Close the sketch. Returns the entity and relation counts, the contour status, whether it is fully defined, and its dimensions. | ⏳ |
| `sketch_edit` | Re-open a sketch by name. | ⏳ M1 |
| `sketch_info` | Entities, relations, constrained status, frame. | ⏳ M1 |
| `sketch_dimension_add` | A driving dimension (linear, horizontal, vertical, radial, diameter, angular) with a value; the Modify box is prevented. Returns `D1@Sketch1`. | ⏳ M1 |
| `sketch_relation_add` | horizontal, vertical, coincident, collinear, parallel, perpendicular, tangent, concentric, equal, symmetric, midpoint, intersection, fix, pierce, merge. Verified by the relation count. | ⏳ M1 |
| `sketch_trim`, `sketch_extend`, `sketch_offset`, `sketch_fillet`, `sketch_chamfer`, `sketch_pattern`, `sketch_mirror`, `sketch_convert`, `sketch_construction_set`, `sketch_delete` | Sketch editing; `sketch_offset` takes `side: outward\|inward\|both`. | ⏳ M1 |
| `sketch_import_dxf` | Import a DXF/DWG outline into a sketch. | ⏳ M2 |

`sketch_add` entity kinds (`kind` plus fields; points are `[x,y]` sketch or `[x,y,z]` model, mm):
- `line` / `centerline` {from, to}
- `polyline` {points, closed}
- `rectangle` {corners:[p1,p2]} or {center, widthMm, heightMm}
- `circle` {center, radiusMm \| diameterMm}
- `arc` {start, mid, end} or {center, radiusMm, startDeg, endDeg} (counter-clockwise about the sketch normal)
- `slot` {from, to, widthMm}
- `polygon` {center, sides, circumradiusMm \| inradiusMm, rotationDeg}
- `ellipse` {center, majorRadiusMm, minorRadiusMm, rotationDeg}
- `spline` {points}
- `point` {at}
- `text` {at, text, heightMm}

Every kind also takes `construction` and `label`.

### 4.5 Part features (toolset `features`) — M0 basic, M1/M2 complete
| Tool | Purpose | Status |
|---|---|---|
| `feature_extrude` | Boss or cut from a sketch, with a `direction` intent. End conditions: blind, through_all, through_all_both, mid_plane, up_to_next, up_to_vertex, up_to_surface, offset_from_surface, up_to_body. Also second direction, draft, thin, merge, `normalCut`. The cap is verified. | ⏳ M0 (blind, through_all, mid_plane) |
| `feature_revolve` | Boss or cut around an axis reference (or the sketch centerline, or a cylindrical face); angle or both directions; thin. | ⏳ M1 |
| `feature_fillet` | Constant radius on edges (ids, points or a query) and/or faces; tangent propagation. Concave and convex edges both supported. | ⏳ M0 |
| `feature_chamfer` | Distance-angle, distance-distance or equal distance. | ⏳ M1 |
| `feature_shell` | Faces to remove, thickness, outward. | ⏳ M1 |
| `feature_hole` | Hole Wizard: clearance (with fit), drill, tapped (⚠, falls back to a cosmetic thread), counterbore, countersink. Standard plus size ("M5"). Points in model coordinates; the end blind or through. Verified diameter, depth and instance count. | ⏳ M1 |
| `feature_pattern_linear` / `feature_pattern_circular` | Model direction plus spacing and count, or an axis (a cylindrical face works) plus count and angle. Instance positions verified. | ⏳ M1 |
| `feature_mirror` | Features or bodies about a plane or planar face. | ⏳ M1 |
| `feature_sweep`, `feature_loft`, `feature_helix`, `feature_draft`, `feature_rib` | Advanced features. | ⏳ M2 |
| `feature_info` | Type-specific definition (end condition, depth, hole size, pattern counts) plus dimension names. | ⏳ M1 |
| `feature_edit` | The top definition edits through `ModifyDefinition`: extrude depth and end, hole size, fillet radius, pattern count. | ⏳ M2 |
| `feature_delete` | Feature only by default; it refuses when there are children unless `deleteChildren`; `dryRun`. | ⏳ M1 |
| `feature_suppress_set`, `feature_rename`, `feature_rollback` | Feature management. | ⏳ M1 |
| `dimension_list` / `dimension_set` | Lengths, angles and integer counts; `configs: this\|all\|[names]`; a batch with one rebuild; returns `previous`. | ⏳ M1 |

### 4.6 Reference geometry (toolset `reference`) — M1
`ref_plane` (offset, angle, 3 points, normal to a curve, parallel through a point, mid-plane), `ref_axis` (two planes, two
points, a cylindrical face, an edge), `ref_point` (XYZ, arc center, face center, intersection), `ref_coordsys`. Each
returns its frame.

### 4.7 Bodies and surfaces (toolset `bodies`) — M2
`body_move` (translate or rotate, copies), `body_delete` (`mode: delete|keep_only` plus an explicit list), `body_combine`
(add ⚠, subtract, common), `body_split`, `surface_extrude`, `surface_revolve`, `surface_planar`, `surface_offset`,
`surface_knit`, `surface_thicken`.

### 4.8 Sheet metal (toolset `sheetmetal`) — M2
`sheetmetal_base_flange`, `sheetmetal_edge_flange` (⚠), `sheetmetal_flatten`, `sheetmetal_export_flat`.

### 4.9 Assembly (toolset `assembly`) — M3
`asm_insert` (by path or open document; the origin at a point; rotation `{axis, angleDeg}`; fixed or floating; the
transform verified), `asm_mate_add` (coincident, concentric, parallel, perpendicular, tangent, distance, angle, lock,
hinge, slot, gear, width, symmetric; it reports constrained status and transforms), `asm_mate_list`,
`asm_component_list` (full suppression state, transform), `asm_component_set` (fixed, suppression, visibility,
configuration), `asm_component_move`, `asm_interference` ([a, b, volumeMm3, centerMm]; an explicit 0 when clear),
`asm_replace` (one instance by default; reattach mates).

### 4.10 Drawing (toolset `drawing`) — M4
`doc_new` (drawing: sheet size, orientation, scale, projection, sheet format, units), `drw_sheet_set`,
`drw_views_standard` (returns {front, top, right, iso} with names and bounds), `drw_view_add`, `drw_view_projected`,
`drw_view_section`, `drw_view_detail`, `drw_dimensions_auto` (count per view), `drw_dimension_add` (a batch, model-space
refs, auto placement, visibility checked), `drw_note_add`, `drw_bom_add` (part or assembly view; anchors or [x, y]),
`drw_balloons`, `drw_center_marks`, `drw_info` (sheet, border and title-block rectangles, views, annotation counts).

### 4.11 Export (toolset `export`) — M1
`model_export`: step (AP203/214/242), iges, parasolid, stl (binary or ascii, quality), 3mf, pdf/dwg/dxf (drawings, M4),
png/jpg, eprt. It obeys the overwrite policy and pins its preferences in a scope. It verifies freshness, the header and
the schema, and returns the path actually written.

### 4.12 Properties, materials, equations, configurations, appearance (toolset `properties`) — M1
`material_list`, `material_set` (validated against the installed databases, density read back), `prop_list`, `prop_set`,
`prop_delete`, `equation_list`, `equation_set` (keyed by the left-hand side; units required), `equation_delete`,
`config_list`, `config_add`, `config_activate`, `config_delete`, `appearance_set`. Every set tool returns `previous`.

### 4.13 Simulation (toolset `simulation`) — M5
`sim_static` (an explicit material; fixtures, loads and mesh; it reports progress; max URES, a stress band and FOS; an
optional plot image), `sim_delete` (only studies the server created, unless named on an owned document).

### 4.14 Automation (toolset `automation`) — M0, off by default
| Tool | Purpose | Status |
|---|---|---|
| `vba_run` | Runs only with `SWMCP_VBA=on`. Wraps the code in `Sub main` with error trapping and an `Out` helper. Prelude: `swApp`, `swDoc` (the target), `MM(x)`, `DEG(a)`. Non-cp1252 characters are escaped as `ChrW`. Returns output, error text, the compiled/ran flags, the features added and whether the document is dirty. | ⏳ |
| `macro_run` | `.swp`/`.swb` from `SWMCP_MACRO_DIRS`; the same dialog handling. | ⏳ M1 |

---

## 5. Implementation notes (the knowledge base)

The verified API recipes are in [`solidworks-api-notes.md`](solidworks-api-notes.md), with exact calls, argument
meanings, marks, directions and pitfalls, all checked live on SOLIDWORKS 2025. The verified SDK behaviour is in
[`mcp-sdk-notes.md`](mcp-sdk-notes.md). Always qualify members with their interface (`IFeatureManager.FeatureCut4`), and
never use the obsolete `IModelDoc2` overloads that share a name. Recipes proven in late-bound VBA must be ported with
the same VARTYPE (`ComArgs.Empty`, `Nothing`, `VariantArray`, `DispatchArray`). Never call the `I`-prefixed in-process
members (for example `IGetFaces`) from out of process.

Banned in Core (enforced by a test): `CloseAllDocuments`, `ExitApp`, `QuitDoc`, `ClearUndoList`, `ResetUntitledCount`.

---

## 6. Testing strategy

### 6.1 Offline unit tests (`tests/SolidWorksMcp.UnitTests`, CI)
These run without SOLIDWORKS. They cover:
- units, under a forced de-DE culture;
- Xform layout and inverse;
- the plane mapping table;
- the dispatcher: queueing, BUSY, TIMEOUT, late completion, cancellation, the lock;
- journal compare-and-swap and recovery;
- PathPolicy;
- dialog-rule matching and provenance;
- JSON: invariant output, no NaN;
- EntityRef and filter validation;
- axis parsing;
- the VBA wrapper text.

### 6.2 Contract tests (`tests/SolidWorksMcp.LiveTests`, always run where SOLIDWORKS is installed)
These build the host without the transport and check:
- unique snake_case names, with the full client name at most 128 characters;
- descriptions on every tool and parameter;
- all four annotations set, and OpenWorld false except for VBA;
- camelCase parameter names with unit suffixes;
- snake_case string enums;
- a `tools/list` size budget: at most 6 KB per tool and 1.5 KB per tool on average. The EntityRef schema is inlined
  wherever a tool takes geometry, so `SchemaCompactor` drops its field descriptions there (the instructions explain the
  fields once) along with `"default": null`. Clients that load every tool up front can trim the list with toolsets;
- instructions present, and under 4,096 characters;
- banned members absent (by reflection over the embedded interop members);
- no `I`-prefixed in-process members.

### 6.3 Live tests (`SWMCP_LIVE_TESTS=1`)
- **Gating.** The tests run serialized, under the cross-process lock. If the variable is set and SOLIDWORKS can't be
  attached, every test FAILS.
- **Hygiene fingerprint**, taken at the start and around every test:
  - the allow-listed system preferences, plus a sample of others;
  - the open documents, with identity, dirty state and update stamp;
  - the visible dialogs;
  - the open sketch;
  - the temporary files.

  Any difference fails the test. The tests create their own documents, including "foreign" ones through the raw API,
  and never touch pre-existing documents. The run refuses to start while a foreign document is dirty, unless
  `SWMCP_TEST_ALLOW_USER_DOCS=1`.
- **Oracles with tolerances** (planar 1e-6 relative; quadric 1e-5; swept and spline 5e-3):

| Scenario | Expected |
|---|---|
| Box 100 × 60 × 20 | V = 120 000 mm³; box 100 × 60 × 20 |
| Fillet r5 on a convex 100 mm edge | ΔV = −536.5 mm³ |
| Fillet r5 on a concave 100 mm edge (L-block) | ΔV = +536.5 mm³ |
| Chamfer 3 × 3 on a 100 mm edge | ΔV = −450 mm³ |
| Cut Ø10 through 20 from an open sketch | ΔV = −1 570.8 mm³ |
| Revolved tube r10–20, h40 | V = 37 699.1 mm³ |
| Swept r5 × 50 | V = 3 926.99 mm³ |
| Spring r1 on an r8 helix, pitch 5, 4 turns | 64π² = 631.65 ± 0.5 mm³ |
| Hole Wizard Ø6 × 10, 118° tip | a cylinder of r 3.000 and length 10.000; ΔV = −299.73 mm³ |
| Pattern of a Ø6 × 20 hole | ΔV = −565.49 mm³ per instance, at the expected positions |
| Base flange 50 × 30 × 2 | V = 3 000 mm³; flat 50 × 30 |
| Interference of two 20 mm cubes offset 10 | 4 000 mm³ |
| Cantilever 100 × 10 × 10 AISI 1020, 0.1 MPa | URES 0.0753 mm ± 3%; σvM in 28–40 MPa |
| Exports | fresh file; magic header; STEP AP214 → `AUTOMOTIVE_DESIGN` |

- **Regression ledger.** One test per old fake-success mode proves that Verify rejects it: chamfer type 0, Hole Wizard
  zeros, a partial sweep, a cut built as a boss, a wrong extrude direction, a wrong pattern direction, a snapped circle,
  an ignored material, `sgEQUAL`, both-sides offset.
- **Fault injection.**
  - A VBA runtime error: VBA_ERROR with the text.
  - A MsgBox: DIALOG_BLOCKING, with `dialog_list` answering in under 1 s.
  - A timeout: a late completion is recorded.
  - A second server process: BUSY.
  - Journal recovery after a simulated crash: restored, or left alone when changed externally.
  - A pre-existing dialog is never auto-answered.

### 6.4 MCP protocol and scenario tests (`tools/mcp_smoke.py`)
- **Protocol.** Both revisions (2025-06-18 `initialize`, and 2026-07-28 `server/discover`), `tools/list` assertions,
  error paths (`isError` with a code prefix), unknown arguments, cancellation and progress. The script exits non-zero on
  any unexpected `isError`.
- **Golden scenarios with call budgets**, as exit criteria:

| Scenario | Budget | Milestone |
|---|---|---|
| plate | ≤ 8 calls | M1 |
| enclosure | ≤ 16 calls | M1 |
| edit an existing part | ≤ 7 calls | M1 |
| assembly | ≤ 10 calls | M3 |
| drawing | ≤ 10 calls | M4 |
| sheet-metal bracket (bend, flat blank, flat DXF) | ≤ 10 calls | M7 |

### 6.5 Review
Each milestone gets an adversarial review across four lenses: COM correctness, verification honesty, safety, and agent
ergonomics. Each finding is verified before it is fixed.

### 6.6 Definition of done for a tool
- A catalog entry and status.
- Descriptions on the tool and every parameter.
- All four annotations.
- Validation before any COM call.
- Error codes mapped.
- Tier-A and Tier-B verification.
- A positive and a negative live test, with an oracle.
- Contract tests green.
- The docs updated.

---

## 7. Milestones

| Milestone | Scope | Exit criteria |
|---|---|---|
| **M0 Foundation** | Host, dispatcher, lock, watchdog, session, registries (target and ownership), EntityRef (id/where/at/name), PathPolicy, PreferenceScope, Verify and rollback, logging, instructions. Tools: `sw_status`, `sw_connect`, `dialog_list`, `dialog_respond`, `doc_new`, `doc_list`, `doc_activate`, `doc_save`, `doc_close`, `model_info`, `feature_list`, `face_list`, `edge_list`, `view_screenshot`, `sketch_start`, `sketch_add`, `sketch_finish`, `feature_extrude`, `feature_fillet`, `vba_run`. | Unit, contract and live tests green; smoke test passes. |
| **M1 Part core** | All sketch tools, extrude in full, revolve, chamfer, shell, hole, patterns, mirror, reference geometry, dimensions, feature management and info, the rest of inspection, export, materials, properties, equations, configurations, appearance, `doc_open`, rebuild, undo, units, `sw_help`. | Green; plate, enclosure and edit scenarios within budget. |
| **M2 Advanced part** | Sweep, loft, helix, 3D sketch, bodies, surfaces, sheet metal, draft, rib, feature_edit, DXF import. | Green, or ⚠ behind the experimental flag. |
| **M3 Assembly** | All `asm_*`. | Green; assembly scenario within budget. |
| **M4 Drawing** | All `drw_*` and drawing export. | Green; drawing scenario within budget. |
| **M5 Simulation** | `sim_static`, `sim_delete`. | Green against the oracle. |
| **M6 Release** | README (safety, quickstart, clients, configuration, compatibility, troubleshooting, migration), CONTRIBUTING, SECURITY, THIRD-PARTY-NOTICES, the skill (written fresh), `install.ps1`, CI, the GitHub repository, tag v0.1.0. | A clean clone builds; CI is green; smoke tests pass. |
| **M7 Breadth** | Done: `asm_pattern` (linear, circular, mirror, opposite-hand parts), `asm_mate_add` limit/symmetric/width/hinge/gear/rack mates, `asm_explode`, `face_edit` (delete and heal, offset, move; imported bodies too), `drw_annotation_add` (datums, surface finish, tolerance frames, balloons), `drw_table_add` (hole and revision tables), `weldment_member`, `sheetmetal_hem`, `sheetmetal_bend`, `sheetmetal_miter_flange`. Open: screw mates and jogs (unresolved in the API), more simulation types. New tools stay few (several kinds per tool) to keep the catalog small. | Each tool meets §6.6; all live tests green. |
| **M8 Engineering projects** | Done 2026-10-31 (§7.2, from the audit of 2026-10-24): tolerances and fits; production drawings (more sheets, flat-pattern, broken, auxiliary and broken-out views, cut-list tables, weld symbols); BOM as data and a one-call release package; fabrication data (cut lists, weldment trims, end caps, gussets, beads); simulation breadth (assemblies, contacts and connectors, more fixtures and loads, frequency, buckling, thermal, plots); section properties, costing, custom materials, Pack and Go, revision compare, a health report; standard hardware; top-down design; everyday modelling gaps. | Each work package meets §6.6 with live tests; all live tests and golden scenarios green, plus new scenarios for a toleranced drawing and a release package. |
| **M9 Tier 2** | Mostly done 2026-10-31 (§7.3): configuration tables and display states; fill, trim, extend and untrim surfaces; projected, composite and XYZ curves; wrap, dome, indent; draft, undercut and wall-thickness checks; cavity and core split; section views in screenshots; subassemblies formed and dissolved, SpeedPak; local contacts, mesh convergence, nonlinear statics and study reports; feature recognition; templates per call. Unresolved: motion study results, flex, renders (no PhotoView 360 in 2025), jogs, hole series, bolt and pin connectors, the factor of safety plot, fatigue. | Each work package meets §6.6 with live tests; all live tests and golden scenarios green. |

### 7.1 Parallel work breakdown
M0 fixes the conventions. After that, each area owns its own files and needs no shared registration:
- `src/SolidWorksMcp.Core/Services/<Area>Service.cs` (and DTOs)
- `src/SolidWorksMcp.Server/Tools/<Area>Tools.cs`
- `tests/SolidWorksMcp.LiveTests/<Area>Tests.cs`

Shared helpers needed by more than one area go into `Core/Com`, `Core/Geometry` or `Core/Verify` and are coordinated
at merge. The catalog test catches duplicate names. Live testing is serialized: one agent drives SolidWorks at a time.

### 7.2 M8 plan: engineering projects (audit of 2026-10-24)
**How the audit was done.** The 127 tools of M7 were set against the stages of an engineering project (design,
validation, documentation, manufacturing, data management) and against the old Python server's 187-tool catalog. Each
gap was then checked against the SOLIDWORKS 2025 API: the core help, and the help of the add-in APIs installed on the
test machine (Simulation, Costing, Motion, Utilities, DimXpert, FeatureWorks, Design Checker, Inspection, Toolbox,
Routing, Visualize, 3D printing). Every API name below exists in the 2025 interop; what it does in practice is still to
be seen live. **Probe** marks a question to settle before building. What the add-in APIs offer is summarized in
[`solidworks-api-notes.md`](solidworks-api-notes.md) §17.

**Finding.** Modelling is broadly covered. A real project stops at the hand-off: drawings carry no tolerances, there
is no bill of materials as data and no batch export, no standard hardware, and simulation covers single parts under
forces and pressures only. All of it is reachable through the API except inserting Toolbox fasteners.

**Work packages, in order.** Sizes: S ≈ an afternoon including live tests, M ≈ a day, L ≈ several days. Status uses
the §4 legend. Prefer new kinds on existing tools; add a tool only where the job is new. Tool names are proposals: settle
them with §4's conventions when a package starts.

**WP1 · Tolerances and fits** (S, ✅ 2026-10-31: `dimension_tolerance_set`, `drw_dimension_add {kind:"hole_callout"}`)
- Scope: tolerances on model dimensions (they carry into drawings) and on drawing dimensions: bilateral, symmetric,
  limit, MIN/MAX, basic, and fits by ISO hole and shaft classes (H7/g6); hole callouts for Hole Wizard holes.
- Tools: `dimension_set` and `drw_dimension_add` gain `tolerance {type, plusMm, minusMm, hole, shaft}`;
  `drw_dimension_add {kind:"hole_callout"}`.
- API: `IDimension.Tolerance` → `IDimensionTolerance` (`Type`, `SetValues2`, `SetFitValues`, `GetMinValue2`,
  `GetMaxValue2`, `GetHoleFitValue`, `GetShaftFitValue`); `IDrawingDoc.AddHoleCallout2`,
  `IDisplayDimension.IsHoleCallout`.
- Oracle: the type and values read back, and the dimension's displayed text carries them.

**WP2 · Production drawings** (M, ✅ 2026-10-31: `drw_sheet_add`, `drw_sheet_setup {sheet}`, `drw_view_add`, `drw_view_edit`, `drw_table_add {kind:"cut_list"}`, `drw_annotation_add {kind:"weld"}`)
- Scope: more sheets; flat-pattern views with bend lines and notes; broken views for long parts; auxiliary views and
  broken-out sections; weldment cut-list tables; weld symbols.
- Tools: `drw_sheet_add` (or a mode of `drw_sheet_setup`); new kinds for the view tools (`flat_pattern`, `broken`,
  `auxiliary`, `broken_out`); `drw_table_add {kind:"cut_list"}`; `drw_annotation_add {kind:"weld"}`.
- API: `IDrawingDoc.NewSheet4`, `IDrawingDoc.CreateFlatPatternViewFromModelView3`, `IDrawingDoc.InsertBreakHorizontal`,
  `IDrawingDoc.CreateAuxiliaryViewAt2`, `IDrawingDoc.CreateBreakOutSection`, `IView.InsertWeldmentTable`,
  `IModelDoc2.InsertWeldSymbol3`.
- Oracle: sheet count and size; view type, scale and bounds (a broken view is shorter than the part at its scale); table
  rows against the model's cut list.

**WP3 · BOM as data and a release package** (M, ✅ 2026-10-31: `asm_bom {levels, path}`, `model_export_all`; CSV with a
UTF-8 mark instead of XLSX, since Excel opens it; every column is always written, so there is no `columns` choice)
- Scope: the assembly's bill of materials without a drawing (quantity per file and configuration, part number,
  description, material, mass; top level or indented), also as CSV or XLSX. One call writes a release package: a STEP of
  each part, a PDF of each drawing, a flat DXF of each sheet-metal part, and the BOM.
- Tools: `asm_bom {levels, columns, path}`; a batch tool (`model_export_all`, or a batch mode of `model_export`).
- API: component traversal and custom properties (existing code); `IBomTableAnnotation.SaveAsExcel` and
  `ITableAnnotation.SaveAsText2` for BOMs in drawings; the existing export recipes.
- Oracle: quantities against `asm_component_list`; every file written by this call, its header checked as
  `model_export` does; nothing overwritten.

**WP4 · Fabrication data** (M, ✅ 2026-10-31: `model_cut_list` for weldment and sheet-metal items; `weldment_finish`
{trim, end_cap, gusset, bead}. Beads are cosmetic weld beads: the solid fillet bead (`InsertFilletBeadFeature3`) makes only an
empty Detail Folder in 2025. The gusset chamfer is left out: SOLIDWORKS ignored it both ways)
- Scope: the weldment cut list (profile, length, end angles, quantity per member); trim/extend, end caps, gussets and
  fillet beads; the sheet-metal cut list (thickness, blank size, bend count).
- Tools: a `weldment_finish {kind: trim | end_cap | gusset | bead}`; a read-only `model_cut_list`.
- API: `IConfiguration.GetCutListItems`, `IBodyFolder` (cut-list folders and their properties),
  `IFeatureManager.InsertWeldmentTrimFeature2`, `InsertEndCapFeature3`, `InsertGussetFeature3`,
  `InsertFilletBeadFeature3`.
- Oracle: member lengths against the sketch segments plus the miters; the volumes caps, gussets and beads add.

**WP5 · Simulation breadth** (M–L, ✅ 2026-10-31: `sim_run {frequency, buckling, thermal}`, gravity loads, roller/symmetry/hinge
fixtures, `sim_plot`, assemblies (each part keeps its own material; touching bodies bonded). Frequency, buckling and thermal studies
run with this installation's licence (Premium 2025 SP1.2). Left out: the factor of safety plot (`CreatePlot` gave a range of ±1.5
million) and other global contacts (`SetGlobalContact` read back free and no-penetration, but the results stayed bonded); local
contacts and bolt/pin connectors join the Tier 2 backlog)
- Scope: assemblies and multibody parts (global and local contacts: bonded, no penetration; bolt and pin connectors);
  fixtures roller, hinge and symmetry; loads gravity, torque, bearing, remote and centrifugal; frequency (natural
  frequencies, mode shapes), buckling (load factors) and thermal studies; result plots as images (stress, displacement,
  factor of safety) and probes at points.
- Tools: `sim_static` grows into `sim_run {type: static | frequency | buckling | thermal}` (keep `sim_static` working);
  `sim_plot` returns the image of a result plot.
- API: `swsAnalysisStudyType_e` (static 0, frequency 1, buckling 2, thermal 3); `ICWLoadsAndRestraintsManager`:
  `AddRestraint` with `swsRestraintType_e` (symmetric 2, roller 3, hinge 4), `AddGravity`, `AddBearingLoad`,
  `AddRemoteLoad`, `AddCentrifugalForce`, `AddBoltConnector`, `AddPinConnector`; `ICWContactManager`
  (`SetGlobalContact`, `CreateContactSet2`); `ICWMesh.ApplyMeshControl`; `ICWResults` (`GetResonantFrequencies`,
  `GetBucklingLoadFactors`, `GetMinMaxFactorOfSafety2`, `GetMinMaxThermal`, `CreatePlot`); `ICWPlot` (`SetFOSPlot`,
  `GetResultsProbeManager`).
- Oracle: analytical cases: a cantilever's first natural frequency, Euler buckling of a column, a bar under its own
  weight, and a bonded two-part stack that behaves as one part.
- **Probe: licensing.** Frequency, buckling and thermal studies may need a Simulation Professional licence. Check the
  error code of `CreateNewStudy3` for each type first, and refuse with NOT_SUPPORTED where a type isn't licensed. (The
  probe of 2026-10-24 was cut short by a SolidWorks crash, see Infrastructure below.)

**WP6 · Engineering numbers and design reuse** (S–M each, ✅ 2026-10-31)
- Scope:
  - section properties of a face or a planar section (area, centroid, second moments, section moduli);
  - cost estimates (machining, sheet metal, plastic, casting, 3D printing: material, manufacturing, setup and total, per
    part and per lot);
  - custom materials with given properties;
  - Pack and Go (copy a part, assembly or drawing with all its references into a folder, with a prefix or suffix);
  - comparing two revisions (geometry and features);
  - a one-call health report (rebuild errors, under-defined sketches, mate errors, interference, suppressed features).
- Tools: `model_section`, `model_cost {method, lotSize}`, `material_add` (a custom library), `doc_pack {folder, prefix,
  suffix, includeDrawings}`, `model_compare {other}`, `model_review`.
- API: `IModelDocExtension.GetSectionProperties2`; Costing (`IModelDocExtension.GetCostingManager` →
  `ICostManager.CostingModel` → `ICostPart.CreateCostAnalysis`; `ICostAnalysis.GetTotalCostToManufacture`,
  `GetMaterialCost`, `GetManufacturingCost`, `GetSetupCost`, `LotSize`); a `.sldmat` file in the Custom Materials folder;
  `IModelDocExtension.GetPackAndGo` / `SavePackAndGo` (`IPackAndGo`: `GetDocumentNames`, `SetDocumentSaveToNames`,
  `AddPrefix`, `AddSuffix`, `FlattenToSingleFolder`, `IncludeDrawings`); SOLIDWORKS Utilities (`ICompareGeometry`,
  `ICompareFeature`, `ICompareDocument`).
- Oracle: a rectangle's and a tube's section against b·h³/12 and π(D⁴ − d⁴)/64; costs positive, material ≈ mass ×
  the template's price; Pack and Go copies open with references to the copies only; a compare finds a known change.
- Done: `model_section`, `doc_pack`, `material_add`, `model_cost` (machining, sheet metal or structural, as Costing sees the
  body; the costs add up and a smaller lot costs more per part), `model_review` (a broken shell, a suppressed cut, an
  under-defined sketch, a missing material, a floating and a suppressed component), `model_compare` (a saved copy: same;
  then the changed depth, the new fillet and the exact volume change). The SOLIDWORKS Utilities compare API wasn't needed:
  the measures, the feature tree and the dimensions are read from both documents directly.

**WP7 · Standard hardware** (S probe, then L; ✅ 2026-10-31)
- Scope: ISO screws, nuts, washers, pins and bearings in assemblies, fastened into holes (concentric and coincident
  mates, many holes in one call).
- **Probe first.** There is no Toolbox insertion API: the Toolbox Browser interop has only PDM events, `toolboxapi` is
  the Toolbox configurator, and `IAssemblyDoc.UpdateToolboxComponent` only refreshes existing components. The 1,844
  Toolbox master parts are on disk (`C:\SOLIDWORKS Data\browser\<standard>\…\*.sldprt`): try inserting a master with a
  size configuration it already has, or adding one.
- Fallback: generate the parts with this server's own tools from the standards' dimension tables (ISO 4762, 4014/4017,
  4032, 7089, 8734, …) into a library folder, with custom properties for the BOM and cosmetic threads, and reuse them.
- Tools: `asm_fastener {standard, size, lengthMm, holes:[…]}` inserts and mates them.
- Oracle: dimensions against the table; each fastener concentric with its hole and seated on its face; BOM quantities.
- Done, with the fallback: the Toolbox masters are sized by the Toolbox add-in from its database when it inserts them, and
  Toolbox only comes with SOLIDWORKS Professional and Premium, so `hardware_part` builds the parts with this server's own
  verified features from tables in `HardwareCatalog` (ISO 4762 M2–M24, ISO 4017 M3–M24, ISO 4032, ISO 7089, ISO 8734
  d1–d20, ISO 15 60xx/62xx/63xx bearings as envelopes; preferred lengths only), with a cosmetic thread, Alloy Steel and
  PartNo/Description, into a library folder, and reuses them (a marker property; a changed file is refused).
  `asm_fastener` takes hole centres on the face the head sits on, finds the hole (a concave cylinder on that axis opening
  onto a flat face), follows coaxial holes through stacked parts for the grip and the exit face, and places screw, washers
  and nut with concentric and coincident mates, checking each origin and axis after mating. Live: six parts against their
  tables (and reused), two M5 screws with washers and nuts through a 10 mm plate (auto length 20, 3.3 mm protrusion, no
  interference, BOM 2 / 4 / 2), a screw in a blind tapped hole (3 mm tip clearance) and refused requests that change
  nothing.

**WP8 · Top-down assembly design** (M–L, ✅ 2026-10-31)
- Scope: a new part designed in the assembly's context (a sketch on a component's face, references to other
  components); editing a part in place; a multibody part saved as parts or as an assembly; derived (inserted) and
  mirrored parts.
- Tools: `asm_part_new {inContext}`, `asm_part_edit {component}` and its end, `body_save {bodies, asAssembly}`,
  `part_derive {kind: insert | mirror}`.
- API: `IAssemblyDoc.InsertNewVirtualPart`, `IAssemblyDoc.EditPart2`, `IFeatureManager.CreateSaveBodyFeature`
  (`ISaveBodyFeatureData`), `IPartDoc.InsertPart3`, `IPartDoc.MirrorPart2`.
- Oracle: the new geometry, in assembly space, meets the referenced faces; its external references are listed; the
  saved bodies keep their volumes.
- Done: `asm_part_new` (without a face: a new part file fixed at the assembly origin and open, so the part tools model it
  in assembly coordinates; with a face: `InsertNewPart2`, the face's loops converted and extruded while the part is
  edited in place, then `EditAssembly`), `body_save` (`CreateSaveBodyFeature`, optional assembly, file names from the
  bodies or `names`), `part_derive` (`InsertPart3`; `MirrorPart2` into a saved, open new part). A separate
  `asm_part_edit` wasn't needed: a component's part opens with `doc_open` and the assembly follows on rebuild. Live: an
  in-context cover with the box's hole follows the box's top face from 10 to 15 mm; an empty part lands in assembly
  coordinates; two bodies saved as parts and an assembly (volumes, MMGS units); a mirror reflects the box and the
  centre of mass; an inserted part adds its volume.

**WP9 · Everyday modelling gaps** (S–M each, ✅ 2026-10-31)
- Scope: DXF/DWG into a sketch (legacy 2D data); sketch text (engraving, part marks); split lines (load regions,
  partial faces); modelled threads; variable-radius, face and full-round fillets; fill and curve-driven patterns.
- Tools: `sketch_import {path}`, `sketch_add {kind:"text"}`, `feature_split_line`, `feature_thread`, kinds for
  `feature_fillet`, and fill and curve kinds for the pattern tools.
- API: `IFeatureManager.InsertDwgOrDxfFile2`, `IModelDoc2.InsertSketchText`, `InsertSplitLineProject` /
  `InsertSplitLineSil`, `IThreadFeatureData`, the fillet feature data (`swFmFillet`), `swFmFillPattern` (105),
  `swFmCurvePattern` (103).
- Oracle: imported segments and extents against the DXF (with the existing DXF reader); the text's bounds; the face
  count after a split line; the thread's volume against its profile; pattern instance counts.
- Done: `sketch_add {kind:"text"}` (InsertSketchText, height read back; text outlines count as closed profiles, so
  feature_extrude engraves them), `sketch_import` (a DXF the test writes: 4 lines and 1 arc at its coordinates, extruded
  to (800 − 25π)·10 mm³), `feature_split_line` (a Ø20 disc split off a face: π·100 mm², faces 6 → 7), `feature_fillet`
  kinds face (r²(1 − π/4)·L), full_round (the end of a 10 mm plate a half round) and variable (2 → 6 mm: within 0.08 % of
  the linear-radius integral; the bigger radius checked at its end), `feature_pattern_curve` (five holes along a sketch
  line at the expected axes) and `feature_pattern_fill` (holeDiameterMm cuts a real seed hole and fills the face with
  copies, because the pattern's own seed cut stays at 8 mm; the counted holes account for the removed volume exactly), `feature_thread` (the Thread feature with the installed Metric Die / Metric Tap profiles:
  an external M6 on a Ø6 shaft and an internal one in a Ø5 tap drill move material within the thread's annulus).

**Tier 2 backlog** (after M8, as projects need it):
- motion studies: range of motion, collisions while moving, motor torque, animation
  (`IModelDocExtension.GetMotionStudyManager`);
- manufacturability: wall thickness (Utilities `IThicknessAnalysis`), draft and undercut (DFMXpress is installed, but
  no API was found);
- mold tools: `InsertMoldPartingLine`, `InsertMoldShutOffSurface` (no tooling-split API found yet);
- surfaces and curves: boundary and fill surfaces (`InsertFillSurface2`), trim and extend; projected, composite and
  XYZ curves; wrap, dome, indent, flex;
- FeatureWorks: features recognised on imported bodies (`IFeatureWorksApp`);
- visuals: ray-traced renders (`ISldWorks.GetRayTraceRenderer`), 3D section views for screenshots
  (`IModelViewManager.CreateSectionViewData`);
- configurations: design tables (`InsertFamilyTableNew`, which needs Excel installed), display states, sensors;
- assembly structure: `IAssemblyDoc.DissolveSubAssembly`, forming subassemblies, hole series
  (`IHoleSeriesFeatureData`; no Smart Fasteners API found);
- simulation extras: fatigue, nonlinear, reports, mesh convergence; local contacts (no penetration, contact sets) and bolt
  and pin connectors in assemblies; a factor of safety plot;
- company templates and sheet formats chosen per call.

**Tier 3** (separate products on the test machine; non-goals until a user asks): CAM toolpaths, Flow Simulation,
Plastics, Routing (pipes, tubes, cables), Electrical 3D, Inspection (first-article reports), DimXpert/MBD and 3D PDF,
TolAnalyst stack-ups, PDM vault operations, Visualize, Composer, Sustainability, Design Checker, glTF/XR export and
DriveWorksXpress.

**Infrastructure.**
- Batch operations in one call (export, properties and checks over a whole assembly) are the biggest efficiency gain
  for agents; WP3 starts them.
- Versions other than 2025 SP1.2 are untested: collect results from users before a binary release (§10).
- `vba_run` robustness: on 2026-10-24 the macro engine reported a suspended macro in a fresh session, and SolidWorks
  then crashed on exit (fault module `vbe7`). Find the cause; at least detect the state and recommend a restart.
- Signed builds (Smart App Control) and large-assembly defaults (lightweight, SpeedPak via
  `IConfigurationManager.AddSpeedPak2`).

**New golden scenarios.** A toleranced drawing (WP1, WP2) and a release package (WP3) join §6.4, each with a call budget
and an exact oracle.

**Resuming.** Start with WP1 and mark each package ✅ here as it lands. The verified recipes go into the API notes as
usual. The add-in help can be extracted again with `hh.exe -decompile <folder> <file>.chm` after copying the `.chm` out
of `Program Files` to a folder without spaces; the output never goes into the repository (§8).

### 7.3 M9 plan: the Tier 2 backlog (2026-10-31)
**Survey.** Each Tier 2 item was checked against the 2025 help (core, Simulation, Motion, Utilities, FeatureWorks).
What changes the plan:
- Sensors can be read and edited (`ISensor`) but not created: no API inserts one.
- The tooling split has an API after all: `IFeatureManager.InsertMoldCoreCavitySolids`, next to
  `InsertMoldPartingLine`, `InsertMoldShutOffSurface`, `InsertMoldPartingSurface`, `MoldUndercutDetect2`,
  `IModelDoc2.MoldDraftAnalysis` and `InsertScale`.
- No boundary-surface feature exists in the API (only `IBoundaryBossFeatureData`, for solids).
- Motion: `IMotionStudyManager.CreateMotionStudy`; motors, springs, gravity and contacts are motion features
  (`IMotionStudy.CreateDefinition` with `swFmAEM…`, ids 74–85: `ISimulationMotorFeatureData`, `…SpringFeatureData`,
  `…GravityFeatureData`); `Calculate`; results through `IMotionStudyResults` (basic motion) and
  `ICosmosMotionStudyResults.GetValues` with `swMotionPlotAxisType_e` (Motion Analysis); `SaveToAVI`. The add-in is
  `cmotionsw.dll`.
- Excel is installed on the test machine, so `InsertFamilyTableNew` can be probed; a table of configurations doesn't
  need it.
- `ISldWorks.GetRayTraceRenderer` → `IRayTraceRenderer.RenderToFile` exists and `sldraytracerenderu.dll` is installed;
  whether it still renders in 2025 is a probe.
- FeatureWorks: `GetAddInObject("FeatureWorks.FeatureWorksApp")` → `IFeatureWorksApp` (`RecognizeFeatureAutomatic`,
  `CreateFeatures`).
- Simulation has study types for fatigue (`ICWFatigueStudyOptions`, `ICWFatigueEvent`) and nonlinear, with C#
  examples; contact sets (`CreateContactSet2`) and connectors (`AddBoltConnector`, `AddPinConnector`).

**Work packages, in order** (sizes and status as in §7.2):

**M9 WP1 · Configuration families** (S–M, ✅ 2026-10-31)
- Scope: many configurations in one call, as a design table does: per configuration, dimension values, feature
  suppression, custom properties and material; the same table read back. Display states (list, add, activate,
  delete). Existing sensors, with values and alerts, in `model_review`.
- Tools: `config_table {rows}` with design-table column names (`D1@Boss-Extrude1`, `$STATE@Fillet1`,
  `$PRP@PartNo`); display states as a kind on `config_add`, `config_activate` and `config_delete`, listed by
  `config_list`.
- API: `AddConfiguration3`, `IDimension.SetSystemValue3` (`swSetValue_InSpecificConfigurations`),
  `IFeature.SetSuppression2` (`swSpecifyConfiguration`), `ICustomPropertyManager` per configuration,
  `IPartDoc.SetMaterialPropertyName2`, `IConfiguration.CreateDisplayState` / `ApplyDisplayState` /
  `DeleteDisplayState` / `GetDisplayStates`, `ISensor`.
- Oracle: each configuration activated, its dimensions, suppression, properties and mass read back.
- Probe: a real design table (`InsertFamilyTableNew`), only if it runs without UI.
- Done: `config_table` (rows set in each configuration while it is active, rebuilt, read back with volume and mass, then
  every value read again per configuration without activating it; new configurations start from the one active at the
  start; a failure deletes the new configurations and restores the changed values), read mode (the columns that differ),
  components in assemblies (`$STATE@bolt-1` or `bolt<1>`, `$CONFIGURATION@`), display states as `kind` on the config
  tools. Left out: a real design table (`InsertFamilyTableNew` edits Excel in place, in the SOLIDWORKS window, which an
  unattended server shouldn't drive; the table does the same job), and sensors (no API creates one, so they can't be
  made or tested). Live: three sizes with their volumes and a material per configuration, an update that leaves the
  others alone, a broken shell undone completely, display states, and an assembly picking part configurations and
  suppressing a component.

**M9 WP2 · Surfaces, curves and shape features** (M, ✅ 2026-10-31)
- Scope: filled surfaces (a boundary of edges; merged, or a solid); trim (by a surface, plane or sketch, keeping chosen
  regions), extend and untrim; curves: projected, composite and XYZ through points; wrap (emboss, deboss, scribe),
  dome, indent and flex (bend, twist, taper, stretch).
- Tools: `surface_fill`, `surface_trim {kind: trim | extend | untrim}`, `ref_curve {kind: projected | composite |
  xyz}`, `feature_deform {kind: wrap | dome | indent | flex}`.
- API: `InsertFillSurface2` (`IFillSurfaceFeatureData`), `IFeatureManager.PreTrimSurface` / `PostTrimSurface`,
  `InsertExtendSurface`, `InsertUntrimSurface2`, `InsertProjectedSketch2`, `InsertCompositeCurve`,
  `InsertCurveFileBegin` / `Point` / `End`, `InsertWrapFeature2`, `InsertDome` (`IDomeFeatureData2`), `InsertIndent`
  (`IIndentFeatureData`), `InsertFlexFeature`.
- Oracle: a fill over a square opening has the opening's area; a trim removes the expected area; curve lengths against
  the geometry; a wrap's volume against depth × outline area; a dome against its spherical cap.
- Done: `surface_fill` (boundary edges on mark 1, or 513 for tangent; merge, solid), `surface_trim` (trim: the tool
  selected before `PreTrimSurface`, the pieces picked as surface bodies at their points; extend; untrim of a face's
  holes), `ref_curve` (projected onto faces or sketch on sketch via `swFmRefCurve`, composite, XYZ), `feature_deform`
  (wrap: faces mark 1, sketch mark 4; dome; indent: target mark 1, tool face mark 4). Live: an open tube's end patched
  with exactly its 800 mm², two merged fills closing it into the 8000 mm³ solid, a 100 × 60 sheet trimmed to 3000 mm²
  and extended by 1200 mm², a Ø20 hole untrimmed (+100π mm²), a 260 mm composite of three edges, an XYZ curve through
  four points, a line projected onto a cylinder (both arcs, 2 × 2·30·asin(2/3)) and a sketch-on-sketch curve
  (√(100² + 50²)), a dome within 0.01 % of its spherical cap, a deboss wrapped on a cylinder ((θ/2)(R² − (R − t)²)·h)
  and an indent cut removing exactly the overlap. Left out: flex (`InsertFlexFeature` makes a feature only with the body
  on mark 1, but its "twist" grew a bar's volume by 20 % and bulged its section, so its parameters can't be verified)
  and boundary surfaces (no API). Found on the way: `body_list` reported sheet bodies' areas from `MassOfBody`, which is
  wrong for them (320 000 mm² for a 100 × 60 sheet); they now sum their faces.

**M9 WP3 · Manufacturability and mold tools** (M–L, ✅ 2026-10-31)
- Scope: draft analysis for a pull direction (positive, negative, straddling and vertical faces, the smallest angle),
  undercut faces, thin walls under a limit; the mold sequence: shrinkage scale, parting line, shut-off surfaces, parting
  surface and the core/cavity split.
- Tools: `model_check {kind: draft | undercut | thickness}` (new kinds on the existing tool); `mold_split` (the whole
  sequence in one call, or chosen steps).
- API: draft angles from the face geometry; `MoldUndercutDetect2`; Utilities `IThicknessAnalysis`
  (`RunThinAnalysis2`); `InsertScale`, `InsertMoldPartingLine`, `InsertMoldShutOffSurface`,
  `InsertMoldPartingSurface`, `InsertMoldCoreCavitySolids`.
- Oracle: a drafted box reads its draft angles exactly; a side hole is an undercut; a shelled part's walls against the
  shell thickness; core + cavity = block − scaled part, without overlap.
- Done: `model_check` kinds draft (each face's draft range from its tessellation normals), undercut and thickness (one
  `IModelDocExtension.RayIntersections` call for all sample rays, results through `IModelDoc2.GetRayIntersectionsPoints`),
  and `mold_split` for flat parting lines: the parting level from the edges between faces drafted towards and against
  the pull, a block (the part's outline plus the margin, extruded both ways as a new body), the block split at the
  parting plane, then a copy of the part (`InsertMoveCopyBody2` in place) subtracted from each half it reaches; an
  optional shrinkage `InsertScale` first. SOLIDWORKS' own sequence was tried: the parting line and parting surface
  work, but `InsertMoldCoreCavitySolids` made nothing (the sketch plane on or off the parting surface); an indent cut
  makes nothing when the tool lies wholly inside the target; a split of a block with the part's void inside counts the
  void as a piece. Live: drafted walls read exactly 3° and need draft at 5°, a side hole is the only undercut (a
  vertical one isn't), a shelled box's walls read 2.000 mm, and a drafted block with 0.5 % shrinkage splits into a cavity
  and a core that fill the block exactly.

**M9 WP4 · Motion studies** (L, ⚠ unresolved)
- Scope: rotary and linear motors (speed, distance, oscillation), springs, gravity; animation, basic motion and
  Motion Analysis; results over time (positions, velocities, angles, reaction forces, motor torque and power), range of
  motion and collisions; AVI output.
- Tools: `motion_run {type, durationS, motors, springs, gravity, outputs, aviPath}`; studies listed and deleted with
  the simulation tools or a `motion_delete`.
- API: as in the survey above.
- Oracle: a crank driven at constant speed reaches the expected angle; a slider-crank's stroke is twice the crank
  radius; the torque holding a lever with a known mass is m·g·r.
- Probe: loading the Motion add-in, and which study types this licence runs.
- Unresolved, not shipped: the study, the motor (`DirectionReference` and `Location` both set to the face from the
  selection manager; with the direction only, nothing moved), gravity and `Calculate` all work, but no reading of the
  results could be verified. Positions read by moving the timeline (`SetTime`, the component transforms) jumped between
  samples (52.5° per 0.125 s at 60 rpm, then out of order at finer steps); `IMotionStudyResults.GetCMPosition` returned
  the final position (Motion Analysis) or a zero vector (Basic Motion) whatever the time; `GetValues` needs the
  entities selected before `Calculate` and typed `IEntity[]` arrays, and then gave a constant centre of mass, angular
  displacements of 0 then ±180°, and a motor torque of 0 with gravity across the axis. Next try: a study saved and
  reopened, or results exported with `ExportCSVFile`.

**M9 WP5 · Section views and renders** (S–M, ✅ 2026-10-31 for sections)
- Scope: 3D section views in screenshots (a plane or face, an offset; removed afterwards); ray-traced renders to a file.
- Tools: `view_screenshot {section}`, `view_render`.
- API: `IModelViewManager.CreateSectionViewData` / `CreateSectionView` / `RemoveSectionView` (`ISectionViewData`);
  `IRayTraceRenderer` (`RayTraceRendererOptions`, `RenderToFile`, `CloseRayTraceRender`).
- Oracle: the section image differs from the plain one and the view is restored; the render file is written at its
  size.
- Done: `view_screenshot {section, sectionOffsetMm, sectionReverse}` with a full section (a graphics-only one stays on
  screen: `RemoveSectionView` fails on it); live, the plain image after the section is byte-identical to the one before.
  Renders: `GetRayTraceRenderer(swPhotoView)` returns nothing in SOLIDWORKS 2025 (PhotoView 360 is gone; SOLIDWORKS
  Visualize, a Tier 3 product, replaces it), so there is no render tool.

**M9 WP6 · Assembly structure** (M, ✅ 2026-10-31)
- Scope: forming a subassembly from components and dissolving one; hole series through stacked parts; lightweight
  components and SpeedPak; screw mates (again, with `CreateMate` and `IScrewMateFeatureData`).
- Tools: `asm_structure {kind: form | dissolve}`, `asm_hole_series`, `asm_component_set {lightweight}`, `config_add
  {kind:"speedpak"}`, `asm_mate_add {kind:"screw"}`.
- API: `IAssemblyDoc.InsertNewAssembly`, `DissolveSubAssembly`, `IHoleSeriesFeatureData2`, `MakeLightWeight`,
  `ResolveAllLightWeightComponents`, `IConfigurationManager.AddSpeedPak2`, `CreateMateData` / `CreateMate`.
- Oracle: the tree per level before and after (BOM quantities unchanged); a hole through each part; the lightweight
  state read back; a screw mate's travel per turn measured by rotating the component.
- Done: `asm_structure` (form: `InsertNewVirtualAssembly`, then `ReorganizeComponents` with a typed `Component2[]`,
  which object arrays don't do; optionally saved with `SaveVirtualComponent`; dissolve: `DissolveSubAssembly`), `config_add
  {kind:"speedpak"}` (`AddSpeedPak2`, checked with `IsSpeedPak`); lightweight components were already in
  `asm_component_set`. Live: two of three components formed into a subassembly and dissolved again with the part
  quantities unchanged, and a SpeedPak of a saved assembly. Left: hole series (no API creates one) and screw mates
  (unchanged: `RevolutionVal` keeps its default).

**M9 WP7 · Simulation extras** (L, ✅ 2026-10-31 for contacts, convergence, nonlinear statics and reports)
- Scope: local contacts (no penetration, bonded) and bolt and pin connectors in assemblies, the factor of safety plot
  (again), mesh convergence, fatigue and nonlinear studies, a report.
- Tools: new parameters on `sim_static` and `sim_run` (`contacts`, `connectors`, `convergence`), `sim_plot {kind:"fos"}`,
  study types on `sim_run`.
- API: `ICWContactManager.CreateContactSet2`, `ICWLoadsAndRestraintsManager.AddBoltConnector` / `AddPinConnector`,
  `ICWResults.GetMinMaxFactorOfSafety2`, `ICWPlot.SetFOSPlot`, the fatigue and nonlinear study options.
- Oracle: two plates with a no-penetration contact deflect more than bonded ones; a bolted joint's axial force against
  its preload; a cantilever's tip deflection converging to beam theory; factor of safety = yield / max stress.
- Done: `sim_static {contacts}` (`CreateContactSet2` per face pair group, trying the array flavours the loads use) and
  `sim_static {convergence:true}` (three meshes, each element 1/1.5 the size; the change of the max displacement and
  stress, converged under 2 %). Live: a 200 mm cantilever under 100 N converges to beam theory's 0.1 mm (plus shear),
  and two stacked bars with a no-penetration contact bend 3–5 times as much as bonded ones (one 20 mm beam against two
  10 mm ones); `sim_static {nonlinear:true}` (study type 5, the same fixtures, loads and results) agrees with the linear
  study within 2 % for a small deflection (read at its last solution step: the ranges give step 1, 1 % of the load);
  `sim_static {reportPath}` writes SOLIDWORKS' Word report (`GenerateReport(folder, name, false)`: 0 means success, the
  file is `<document>-<name>.docx`). Open: bolt and pin connectors, the factor of safety plot, fatigue studies.

**M9 WP8 · Feature recognition** (S–M, ✅ 2026-10-31)
- Scope: imported STEP/IGES bodies turned into editable features (extrudes, revolves, holes, fillets, chamfers).
- Tools: `feature_recognize`.
- API: `IFeatureWorksApp.RecognizeFeatureAutomatic`, `CreateFeatures`, `SetAdvancedOptions`.
- Oracle: a known part exported to STEP, imported and recognized: the feature types come back and the volume is
  unchanged.
- Done: `feature_recognize` (FeatureWorks loaded from `fworks\fworks.dll`; the document must be the active one, else it
  recognizes nothing). Live: a block with a hole through a STEP round trip comes back as features with dimensions, the
  volume unchanged.

**M9 WP9 · Templates, sheet formats and leftovers** (S, ✅ 2026-10-31 for templates)
- Scope: a template per call for new documents, a sheet format per drawing sheet; sheet-metal jogs (again, with
  `InsertSheetMetalJog` and `IJogFeatureData`); `vba_run` detecting the suspended-macro state.
- Tools: `doc_new {template}`, `drw_sheet_setup {format}`, `sheetmetal_jog`.
- Oracle: the template's units and properties in the new document; the sheet format's notes on the sheet; the jog's
  offset measured.
- Done: templates and sheet formats per call already existed (`doc_new {template}`, `drw_sheet_setup {format}` with a
  `.slddrt` path); now tested with the installed templates, and a template of the wrong kind is refused without leaving
  its new document open. Open: sheet-metal jogs (no feature data creates one; `InsertSheetMetalJog` made nothing) and
  the `vba_run` suspended-macro check (no API found to read the macro engine's state).

**Resuming.** Mark each package ✅ here as it lands, as for M8.

---

## 8. Distribution and installation
- **Prerequisites:** Windows 10/11 x64, SOLIDWORKS (2025 tested), the .NET 10 SDK (pinned by `global.json`), and git.
- **Build:** `dotnet build -c Release`.
  - The interop location is read from `SOLIDWORKS_DIR`, then the registry
    (`HKLM\SOFTWARE\SolidWorks\SOLIDWORKS <year>\Setup\SolidWorks Folder`), then the default path.
  - A clear error is raised when the interop isn't found.
- **Install:** `powershell -ExecutionPolicy Bypass -File tools\install.ps1`.
  - It publishes into `%LOCALAPPDATA%\solidworks-mcp\bin\<version>`, so a running exe is never locked.
  - It registers at user scope: `claude mcp add --scope user solidworks -- "<exe>"`.
  - It prints the Claude Desktop snippet.
  - With Smart App Control or Application Control, the fallback is `dotnet <dll>`, run through the Microsoft-signed host.
- **Migration from the Python server:**
  - `claude mcp remove solidworks -s user`;
  - remove or rename the old skill;
  - check the preferences the old server corrupted (75 STEP AP, 228, 74, toggle 10).
  - Never register both servers.
- **Safety and data** (README): the agent drives the user's live SolidWorks; data (screenshots, names, properties) goes
  to the LLM provider; VBA is off by default; one agent at a time; there is no network use and no telemetry.
- **Licensing:** MIT. No Dassault binaries, typelib dumps or API-help text in the repository (enforced by `.gitignore`
  and `check_repo.py`). It includes a trademark notice and THIRD-PARTY-NOTICES.

---

## 9. Risks and mitigations
| Risk | Mitigation |
|---|---|
| COM marshalling quirks | `ComArgs` constants; record the recipe VARTYPE; a live test for every call. |
| Older SolidWorks versions | v0.1: source builds only, compiled against the user's own interop; a computed floor before binary releases. |
| Long operations | Per-tool timeouts, progress every 5 s, start-and-poll for unbounded work (launch, simulation). |
| SolidWorks crash or restart | Disconnect detection; re-attach; journal replay; registry reload. |
| VBA / macros (prompt injection) | Off by default; `requiresUserInteraction`; a macro folder allow-list. |
| Several servers on one SolidWorks | Cross-process lock; per-process journals; `sw_status` shows other servers. |
| Application Control / Smart App Control | The SDK analyzer is removed; the `dotnet <dll>` fallback; signed releases later. |
| The user working in SolidWorks at the same time | `USER_BUSY`; the target is re-activated with a warning; update-stamp warnings; the README asks for one driver. |
| Large models | Box prefilters, limits and pagination, time budgets in the resolver. |
| Non-English installs | Plane aliases resolved by geometry; view ids instead of names; file locations from preferences. |

## 10. Future work
The backlog after M9 is [`ROADMAP.md`](../ROADMAP.md) (audit of 2026-11-05): 331 work items in 25 tracks, each with its
approach, its oracle, an estimate and a priority, and the release plan from 0.2 to 1.0. Among them: the M9 carry-over
(fatigue, bolt and pin connectors, the factor of safety plot, motion results), HTTP transport, add-in mode, PDM, and
signed binary releases with a computed API floor. When a track's work starts, it gets a milestone section here, as M8
and M9 did.
