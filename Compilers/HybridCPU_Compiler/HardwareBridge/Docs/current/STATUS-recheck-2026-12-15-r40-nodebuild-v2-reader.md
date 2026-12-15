# R40 · NodeBuildEvidenceV2 reader/refusal recheck · 2026-12-15

## Revision and toolchain

HardwareBridge checkout: `C:\Users\Yuriy\Desktop\HybridCPU Compilers\Compilers\HybridCPU_Compiler\HardwareBridge`. `global.json` pins SDK `11.0.101` with `rollForward=disable`; `dotnet --version` returned `11.0.101`. Git revision and dirty inventory were not re-established for this scoped run.

## Commands and results

Test project: `HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj`.

```powershell
dotnet restore HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj --locked-mode -v:q
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-restore -v:q
dotnet run --project HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-build
```

Exit codes: `0/0/0`; Release build: 0 warnings, 0 errors. Logs and exit files: `TempEnv/r40-nodebuild-v2-reader-20261215.{restore,build,run}.{log,exit}`. Runner reports single/two/relative analyzer-config positive fixtures and 41 refusal mutations; duplicate analyzerconfig operand row and duplicate operand with one row refuse; path/order/retained-byte pins and missing/extra/misordered/unresolved row/artifact refusals pass. The adjacent synthetic snapshot/request identity fixture reports 12 refusal cases and two distinct capture runs/request IDs.

## Scope and disposition

Reader/fixture stabilization only. Results remain `DiagnosticOnly/NotAdmitted`; Csc consumption and analyzer dependency closure `NotEstablished`. This does not stage bytes from a real same-run producer or prove actual Csc consumption. ADR-0028 owner review and approved path/byte stability through Csc exit remain prerequisites; production writer/host remains `NotRun`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. R39 remains unchanged.
