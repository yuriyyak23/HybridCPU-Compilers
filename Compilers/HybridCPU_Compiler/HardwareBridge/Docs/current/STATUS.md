# HardwareBridge status

As of 2026-12-14, the current verified HardwareBridge integration state is tracked in the CircuitWeave Core unified plan and its dated status report. HardwareBridge local checks below are historical evidence and do not independently authorize production capture, ToolBridge execution, admission, or Studio import.

Historical HB revision `52cf4e563c72b256184045b7ea3b0e0d96ba8cd5` adds retained Stage A and project-check evidence over tested revision `97c0d7ed1225e30dc548d81c92d10b8d5d11c33b`. The evidence binds the original test inputs. Local documentation edits are pending. See the [dated Core recheck](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r8.md).

## R10 · independent adapter graph and run identity

At dbf77b90ede7f6d749946865d7abf314cc2bc9aa with local fixture edits, the [r10 scoped check](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r10.md) passed with legacy fixtures disabled. No project or package references were evaluated. Five session-issued bindings cover four distinct request hashes on one frozen synthetic capture. A repeated request needs a new run ID. Stale, relabeled, duplicate and cross-request cases refuse. This is diagnostic, in-memory identity only. Production capture host isolation, authenticated run binding, actual Csc consumption and ADR-0028 review remain open.

## Current integration disposition

- **Actual 8080 capture and import:** `NotRun` for a newly controlled immutable capture. Existing GetValue evidence remains `CandidateOnly`; provenance and SDK closure are not established. The prior ADC probe was diagnostic and did not lower ordered effects.
- **HardwareBridge reader and contract checks:** targeted synthetic reader and refusal suites passed as recorded in the historical archive. These checks do not prove same-run Csc consumption, full dependency closure, or qualification admission.
- **Runtime tools:** latest retained runtime audit is `BlockedOrEvidenceUnavailable`. Exact pinned missing archives and WSL runtime evidence remain unavailable.
- **Strict transport:** strict `CWHLS1017` and legacy reader behavior remain in force. No automatic mode downgrade or CandidateOnly promotion is allowed.
- **Qualification:** `M0-Q` remains blocked. `M6-Q` and `M8-Q` remain `NotRun`.

## Next verified milestones

1. Record applicable owner decisions for ADR-0028 and ADR-0030.
2. Produce an immutable controlled capture with complete Csc inputs, generator inputs and outputs, and exact helper closure.
3. Implement common ordered typed effects and state transitions only after semantic contracts and independent oracle are established.
4. Verify canonical HWIR, pinned ToolBridge RTL, ordinary Core publication, and Studio loader through their existing routes.

## Evidence

Detailed historical receipts, commands, pins, and audit results are retained in [HISTORICAL_STATUS_2026-12-14.md](HISTORICAL_STATUS_2026-12-14.md). The cross-repository current plan is [CircuitWeave unified refactoring](../../../../../../CircuitWeave-main/docs/roadmap/unified-refactoring/README.md).

## Independent capture graph and fixture recheck · 2026-12-14

HB dbf77b90ede7f6d749946865d7abf314cc2bc9aa was clean before the local fixture and documentation edits. SDK 11.0.101. The opt-in HardwareBridge.Companion.csproj compiles SourceSnapshot, CompilerFacts and GoldenOracle with sibling Roslyn, Cil and Core references. Tests/CoreHlsRequestV2.ContractTests.csproj independently links the adapter and request writer. The [r9 run](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r9.md) records exact commands and pins. Locked restore, Release build and full fixture run exited 0/0/0. A single synthetic capture passed two-root, module intent, target and deterministic replay checks with four distinct request hashes. Equivalent JSON with one extra byte refused under the original capture pin. CandidateOnly/NotAdmitted. U0-D/U2-HB1 still require a standalone host, immutable storage and fresh run binding with proven Csc consumption.

The focused generated-output v2 reader fixture was restored and executed with outputs isolated under `TempEnv/agent-capture-audit-20261214`:

```powershell
dotnet restore <CscGeneratedOutputCaptureV2.Tests.csproj> --locked-mode -p:ArtifactsPath=<HB TempEnv\agent-capture-audit-20261214\artifacts> -v minimal
# exit 0
subst X: <HB TempEnv\agent-capture-audit-20261214>
dotnet run --project <CscGeneratedOutputCaptureV2.Tests.csproj> -c Release --no-restore -p:ArtifactsPath=X:\artifacts -v minimal
# exit 0; PASS shared Core/HB generated-output capture v2 reader
subst X: /d
```

The project has no package references and neither it nor its reader has a `packages.lock.json`; the successful `--locked-mode` restore therefore does not establish transitive lockfile closure. The executable fixture checked retained nonempty bytes and empty diagnostic inventory, run/node/invocation pins, raw digest, unknown and legacy schema refusal, path traversal, and changed-file rejection. The captured 87-byte fixture has SHA-256 `e31d25ce1f80982c45700acdbd869dc10930be16b82af811c352f688782f689c`; reader DLL `fc1708f27198a9530f53d7ae218f6c6680c4e29d0539d21a8cb1ffab0eb231ff`; fixture DLL `ffc6541ad8d2467dff117395b1a3bc13837cf459c208a87ec6ad8240219ff5f5`. This is synthetic reader parity only. It remains `DiagnosticOnly/NotAdmitted` and proves neither production capture nor snapshot reuse, Csc consumption, dependency closure, or qualification. The first run with the full TempEnv path failed `MSB3021` due to Windows MAX_PATH; rerunning through the short `X:` alias succeeded without source changes.
