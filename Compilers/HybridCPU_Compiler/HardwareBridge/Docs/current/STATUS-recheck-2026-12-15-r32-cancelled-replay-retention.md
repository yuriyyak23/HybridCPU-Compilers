# R32 · retain accepted binding after cancelled replay · 2026-12-15

## Revision and toolchain

Last recorded HardwareBridge parent HEAD ref is `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. At this recheck `git rev-parse --verify HEAD` and `git status --short` both exited `1` without output; exact current revision/dirty inventory is `EvidenceUnavailable`, and no clean-tree claim is made. SDK `11.0.101` is pinned with roll-forward disabled.

## Same-engine cancellation retention

The capture-engine binding fixture now keeps a successful run leased, first submits a receipt with a mutated node key and requires `InvalidDataException`, then attempts a valid bind on the same engine with a pre-cancelled `CancellationToken` and requires `OperationCanceledException`. It recreates the original request afterward and compares immutable snapshot SHA, capture-binding digest, request bytes and request SHA with the last accepted binding before releasing it. The fixture still checks a separate fresh run with stable snapshot identity and distinct request binding.

This verifies the diagnostic engine's same-process failure/cancellation retention. It does not prove a production-host lifecycle or actual Csc input consumption. ADR-0028 remains Proposed/Pending; full SDK/import/compiler/runtime closure and `CscInputConsumption` remain `NotEstablished`; admission is `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`.

## Commands and results

SDK `11.0.101`:

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode
# exit 0
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore
# exit 0; 0 warnings, 0 errors
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build --no-restore
# exit 0; cancellation and failed replay retention, graph checks, and two pinned real Csc fixture runs pass
```

The pinned Csc fixture launches are not evidence of captured Csc input reads. `CscInputConsumption=NotEstablished`; no admission or qualification state is promoted.

## Source pin

| File | Bytes | SHA-256 |
|---|---:|---|
| `Tests/CoreCSharpHlsRequestV2Tests.cs` | 32706 | `c1fa5ddeeef9bcca32104e7dbf3f94570d82502fced9d5ea85e49df1449797652` |
