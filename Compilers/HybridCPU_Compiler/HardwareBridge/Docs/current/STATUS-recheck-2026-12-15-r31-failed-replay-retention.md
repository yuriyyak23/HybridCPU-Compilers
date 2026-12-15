# R31 · retain accepted binding after failed replay · 2026-12-15

## Revision and toolchain

Last recorded HardwareBridge parent HEAD ref is `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. At this recheck `git rev-parse --verify HEAD` and `git status --short` both exited `1` without output; exact current revision/dirty inventory is `EvidenceUnavailable`, and no clean-tree claim is made. SDK `11.0.101` is pinned with roll-forward disabled.

## Same-engine failure retention

`RunCaptureEngineBindingChecks` now keeps a successful `CoreHlsCaptureEngineV1` request leased, submits a receipt with a mutated node key through that same engine and requires refusal, then recreates the original request. The test compares the immutable snapshot SHA, capture-binding digest, request bytes, and request SHA against the accepted request before releasing it. A separate fresh run still reuses the same immutable snapshot while receiving distinct run/request binding identity.

This verifies a test fixture lifecycle property of the capture engine. It does not establish a production host lifecycle, full SDK/import/compiler/runtime closure, or actual Csc input consumption. ADR-0028 remains Proposed/Pending; admission stays `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, and qualification `NotEstablished`.

## Commands and results

SDK `11.0.101`:

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode
# exit 0
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore
# exit 0; five MSB3026 apphost-copy retry warnings, 0 errors
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build --no-restore
# exit 0; retention assertion, existing capture checks, and two pinned real Csc fixture runs passed
```

`CscInputConsumption=NotEstablished`; complete SDK/import/compiler/runtime closure remains `NotEstablished`. The lifecycle runner does not promote admission or qualification.

## Source pin

| File | Bytes | SHA-256 |
|---|---:|---|
| `Tests/CoreCSharpHlsRequestV2Tests.cs` | 32161 | `664e1a3d61a8473e729fa688c4437a58c978e0ef136d2e2f3f8f62b3ed9d56d7` |
