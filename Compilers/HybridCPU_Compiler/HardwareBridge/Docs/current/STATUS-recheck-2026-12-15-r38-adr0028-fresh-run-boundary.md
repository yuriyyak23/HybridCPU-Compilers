# R38 · ADR-0028 fresh-run and capture boundary · 2026-12-15

Read-only review of the current production capture boundary and R24/R37 receipts. No C# capture code, fixture, schema, writer, or admission behavior changed in R38.

R24/R37 already establish the exercised fixture behavior: two real pinned Csc launches, stable immutable `SnapshotSha`, distinct capture run identities and binding digests, response byte rechecks, run/node/PID mismatch refusals, replay/cancellation preservation of the last accepted binding, and distinct request identity on rebinding. They do not prove that Csc consumed the captured compiler inputs; `CscInputConsumption=NotEstablished`.

The capture log `runId` and target-input receipt `buildRunId` are distinct identity fields in the current contract. A changed capture `runId` with the same build run may be valid within one build invocation. Refusing that reuse, or adding a new expected-run join, would require a clearer owner-approved contract; R38 adds no such behavior.

Production universal capture remains `NotAdmitted`; complete compiler/runtime closure `NotEstablished`; M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, overall qualification `NotEstablished`. ADR-0028 is still Proposed/Pending review with no owner approvals. Owners: Core Project/Evidence, Core Contracts/Trust, Universal HardwareBridge Capture, and Windows Host. Resume producer changes after owners approve the reader/V2 reuse recommendation and the path/byte-stability mechanism through Csc child exit. Acceptance evidence must join same-run analyzerconfig operands/bytes, project/assets/target inputs, crosswalk, Csc invocation, generator outputs (or independently verified zero output), and request binding; keep actual Csc consumption `NotEstablished` absent an approved independent process/file-read observer.

No UIv2 loader, native GUI, canonical HWIR, RTL, or hosted CI acceptance is claimed. Preserve strict `CWHLS1017`/`CWHLS2010` and the existing diagnostic-only status. See the [R37 request-contract recheck](STATUS.md) and [Core ADR-0028](../../../../../../CircuitWeave-main/docs/adr/ADR-0028-same-run-analyzerconfig-capture.md).
