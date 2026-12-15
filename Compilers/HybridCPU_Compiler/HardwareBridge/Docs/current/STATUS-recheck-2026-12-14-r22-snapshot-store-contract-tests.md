# HardwareBridge R22 — capture snapshot store contract tests

Date: 2026-12-14 (Europe/Moscow)

## Revision and verification

HardwareBridge HEAD: `7bf7d05f22c0487818b4b3ecd40fc50838994ff5`; SDK `11.0.101`, `rollForward=disable`. The worktree was clean immediately after the test-only commit; current follow-up edits are documentation-only (`Docs/current/STATUS.md` and this receipt).

- `dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore -v:q` — exit 0, zero warnings/errors; log `C:\TempEnv\hb-snapshot-tests-build.log`, 152 B, SHA-256 `07C1C3B68ECEB5A5FF2033E4ED2DE1553BEF95789F9533499C5A6F0F27BDF935`.
- `dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build --no-restore` — exit 0; log `C:\TempEnv\hb-snapshot-tests-run.log`, 262 B, SHA-256 `9B995095E0CE8674D31B1622CE1943C91ADA1F07337B2A08853B808B96C70034`.

The contract runner now exercises `AdaptAndPin` and `CoreHlsSnapshotStoreV1` with a synthetic project-evaluated capture. It passes import and request rebind with distinct request SHA values and stable capture SHA/run lease. Refusals cover duplicate run ID, capacity exhaustion, substituted lease, mutated companion snapshot pin, cancelled import/request, released run and disposed store. The main marker is `DiagnosticOnly CSharp capture snapshot store PASS`.

Test-harness correction: the first cancellation probe attempted `Import` while the one-entry store was intentionally full, so capacity refusal occurred before the token was observed. The pre-cancelled import case now uses an empty separate store; the cancelled request case still targets the imported run. The final build/runner above pass. This was fixture setup, not a production failure.

These are in-process contract tests only. They do not prove an independent production capture host, actual same-run Csc consumption, request-bound target-input receipt, immutable path behavior through child exit, or qualification. `CSharpCapture` itself still has no package lockfile.

## Parent Compiler gate audit

At parent Compiler HEAD `7bf7d05f22c0487818b4b3ecd40fc50838994ff5` (same shared revision), SDK `11.0.101`, `dotnet build Core/HybridCPU.Compiler.Core.csproj -c Release -v:minimal` passed with 0 warnings/errors. `dotnet build HybridCPU_Compiler.csproj -c Release --no-restore -v:minimal` passed with 103 dependency warnings and 0 errors. Source/test search found no test callers for `CompilerProductionLoweringGateEvaluator`, `PreflightBeforeProduce`, `RuntimePending`, or `HasRequiredArtifacts`; contour/artifact refusals and pending/preflight lifecycle behavior remain `NotEstablished` by tests. Compiler owner must add focused behavioral fixtures before claiming this gate path tested.
