# R34 · rollback failed transition capture lease · 2026-12-15

## Revision and toolchain

The parent `HybridCPU Compilers` repository `git rev-parse --verify HEAD` and scoped `git status --short` produced no usable output (exit `1`); exact revision and complete dirty inventory are `EvidenceUnavailable`. HardwareBridge `global.json` pins .NET SDK `11.0.101`, `rollForward=disable`. Studio WinUI and Golden were not accessed.

## Change

The `CoreHlsCaptureEngineV1` contract runner now exercises the failure path after a fresh scalar snapshot is successfully imported but `CaptureAndBindTransition` rejects an invalid transition identity. With lease capacity set to two, one previously accepted run remains retained while the invalid transition temporarily imports a second run. The test verifies the original request bytes, request SHA, snapshot SHA, and capture-binding digest remain unchanged, then binds a third fresh run. The third bind proves the failed transition released its temporary lease. This adds lifecycle test coverage only; capture implementation, schemas, strict readers and admission are unchanged.

## Verification

SDK `11.0.101`:

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore -v:q
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build --no-restore
```

All commands exited `0`; Release build had 0 warnings and 0 errors. Runner output included `failedTransitionLeaseReleased=true`, then passed the evaluated graph mutation/missing analyzer checks, snapshot store checks, two pinned real Csc runs and the full contract runner. `CscInputConsumption=NotEstablished`; complete SDK/import/compiler/runtime closure `NotEstablished`; admission `NotAdmitted`; M0-Q `Blocked`; M6-Q/M8-Q `NotRun`; Qualification `NotEstablished`.

## Source pin

| File | Bytes | SHA-256 |
|---|---:|---|
| `Tests/CoreCSharpHlsRequestV2Tests.cs` | 35835 | `a3e886fe83db5dc7ca71aaf391c1caaea5ed817ac38e32062c37ba2c8f6900cb` |

