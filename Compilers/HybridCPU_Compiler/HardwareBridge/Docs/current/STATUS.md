# HardwareBridge status

As of 2026-12-14, the current verified HardwareBridge integration state is tracked in the CircuitWeave Core unified plan and its dated status report. HardwareBridge local checks below are historical evidence and do not independently authorize production capture, ToolBridge execution, admission, or Studio import.

Local HEAD `52cf4e563c72b256184045b7ea3b0e0d96ba8cd5` adds retained Stage A and project-check evidence over tested revision `97c0d7ed1225e30dc548d81c92d10b8d5d11c33b`. The evidence binds the original test inputs. Local documentation edits are pending. See the [dated Core recheck](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r8.md).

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
