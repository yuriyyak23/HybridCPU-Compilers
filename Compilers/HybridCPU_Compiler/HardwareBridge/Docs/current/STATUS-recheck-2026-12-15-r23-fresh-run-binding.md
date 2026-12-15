# R23 · HardwareBridge production engine fresh-run binding · 2026-12-15

Repository evidence: `HybridCPU Compilers` raw `refs/heads/master` and final HEAD reflog entry agree on `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. `git status --short` exits `-1073741801`; full dirty inventory is `EvidenceUnavailable`. `global.json` pins SDK `11.0.101` with `rollForward=disable`; `dotnet --version` returned `11.0.101`. No WinUI or Golden files were accessed.

The test contract project references `CSharpCapture/HardwareBridge.CSharpCapture.csproj`, with no package references in that project. The binding fixture exercises the production `CoreHlsCaptureEngineV1` implementation using synthetic JSONL launch/response/result rows and a synthetic target-input receipt. A positive same-run binding verifies response bytes are rechecked and the resulting request is diagnostic-only/not admitted. A second request over the same immutable capture retains the same `SnapshotSha` while producing a distinct request SHA and binding digest. Refusals cover cross-record run ID, build-run ID, node key, child PID, retained response-byte and receipt response-SHA mutations; the legacy metadata-only overload refuses missing response bytes.

Commands on SDK `11.0.101`:

- `dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode -v:q` — exit `0`.
- `dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore -v:q` — exit `0`, zero warnings/errors.
- `dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build` — exit `0`; capture engine, snapshot store and request V2 contract checks passed.

Disposition: `DiagnosticOnly`; production admission `NotAdmitted`. The fixture does not launch a real child Csc through `CscCaptureHost`, so production universal capture and actual Csc input consumption remain `NotEstablished`. CWHLS1017/CWHLS2010 strict reader refusals and qualification statuses are unchanged. This receipt is historical for the revision above; no HWIR, RTL, publisher, loader, or qualification acceptance is claimed.
