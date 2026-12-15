# R35 · release capture lease on post-import cancellation · 2026-12-15

## Revision and toolchain

The parent `HybridCPU Compilers` repository `git rev-parse --verify HEAD` and `git status --short` both fail with `-1073741801`; exact HEAD and complete dirty inventory are `EvidenceUnavailable`. HardwareBridge `global.json` pins .NET SDK `11.0.101`, `rollForward=disable`. Studio WinUI and Golden were not accessed.

## Change

Extended the same-engine `CaptureAndBindTransition` lifecycle tests with deterministic cancellation after successful scalar snapshot import. A custom result list cancels the token when transition validation enumerates its results. The engine then observes cancellation after transition wrapping and must release only the temporary lease. With capacity two, the fixture verifies the earlier accepted request bytes, request SHA, snapshot SHA, and capture-binding digest are unchanged, then admits a third fresh run. The runner reports `postImportTransitionCancellationReleasesLease=true`. This is test-only lifecycle coverage; production capture, schemas, strict readers and admission are unchanged.

## Verification

SDK `11.0.101`:

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore -v:q
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build --no-restore
```

All commands exited `0`; Release build had 0 warnings and 0 errors. The contract runner passed the evaluated graph mutation/missing analyzer checks, same-engine failure/cancellation retention and lease rollback checks, snapshot-store checks, two pinned real Csc runs, and the full request contract. `CscInputConsumption=NotEstablished`; complete SDK/import/compiler/runtime closure `NotEstablished`; admission `NotAdmitted`; M0-Q `Blocked`; M6-Q/M8-Q `NotRun`; Qualification `NotEstablished`.

## Source pin

| File | Bytes | SHA-256 |
|---|---:|---|
| `Tests/CoreCSharpHlsRequestV2Tests.cs` | 39684 | `038aba035e42e1c7cd30c3eef669465e4029fdcb38dfb8a0b19343c3ddb97555` |

