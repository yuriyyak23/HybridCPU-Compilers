# R41 · Core/HB NodeBuildEvidenceV2 shared-fixture parity · 2026-12-15

## Revision and toolchain

Core checkout: `C:\Users\Yuriy\Desktop\CircuitWeave-main`. HardwareBridge checkout: `C:\Users\Yuriy\Desktop\HybridCPU Compilers\Compilers\HybridCPU_Compiler\HardwareBridge`. Core global SDK pin `11.0.101` / rollForward disabled; `dotnet --version` returned `11.0.101`. Git revision and dirty inventories were not established for this scoped run.

## Core reader command and result

Project: `tests/CircuitWeave.NodeBuildEvidenceV2.Tests/CircuitWeave.NodeBuildEvidenceV2.Tests.csproj`; this test links the shared `schemas/fixtures/csharp-hls-node-build-evidence-v2` directory.

```powershell
dotnet restore tests/CircuitWeave.NodeBuildEvidenceV2.Tests/CircuitWeave.NodeBuildEvidenceV2.Tests.csproj --locked-mode -v:q
dotnet build tests/CircuitWeave.NodeBuildEvidenceV2.Tests/CircuitWeave.NodeBuildEvidenceV2.Tests.csproj -c Release --no-restore -v:q
dotnet run --project tests/CircuitWeave.NodeBuildEvidenceV2.Tests/CircuitWeave.NodeBuildEvidenceV2.Tests.csproj -c Release --no-build
```

Exit codes `0/0/0`; runner output: shared synthetic NodeBuildEvidence v2 fixtures passed, including single/two/relative analyzer-config positive cases and all 38 shared refusal-matrix cases, plus the test's duplicate response operand refusal. Core build emitted 3,429 existing warnings, 0 errors. Logs/exits are in Core `TempEnv/r41-nodebuild-v2-reader-parity-20261215.{restore,build,run}.{log,exit}`. Logs are retained but not hash-pinned in this receipt.

## Comparison and disposition

HardwareBridge R40 ran the linked same shared fixture corpus and reported the same three positive analyzer-config shapes plus 41 total refusal mutations, including duplicate operand cases. The Core run confirms all 38 shared matrix cases and its duplicate operand refusal. This establishes that both readers accept the shared positive shapes and pass the shared refusal corpus; it does not claim byte-identical reader result serialization or equality of all implementation-local refusal IDs beyond that shared corpus. R40 logs remain at `TempEnv/r40-nodebuild-v2-reader-20261215.*`.

Reader-parity evidence only: `DiagnosticOnly/NotAdmitted`; Csc consumption and analyzer dependency closure `NotEstablished`. No same-run producer staging, through-exit path stability, actual Csc consumption, writer/host, or admission is established. ADR-0028 owner review remains pending; production writer/host `NotRun`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. R39/R40 unchanged.
