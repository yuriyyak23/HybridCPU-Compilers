# R25 · universal capture and fresh-run binding replay · 2026-12-15

## Revision and toolchain

HardwareBridge parent branch ref and final HEAD reflog identify `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. `git status --short` remains unavailable (`-1073741801`), so dirty inventory is `EvidenceUnavailable`. HardwareBridge `global.json` pins SDK `11.0.101` with roll-forward disabled; `dotnet --version` returned `11.0.101`.

## Replay

Commands on SDK `11.0.101`:

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode -v:q
# exit 0
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore -v:q
# exit 0; 0 warnings, 0 errors
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build
# exit 0
```

The contract runner passed production `CoreHlsCaptureEngineV1` same-run response recheck and run/build/node/PID/response/receipt-SHA refusal checks; the real Windows host fixture launched two pinned Csc runs, confirmed the 10-root analyzer crosswalk, stable snapshot and new binding digest, and rechecked retained response bytes. Csc path: `C:\Program Files\dotnet\sdk\11.0.101\Roslyn\bincore\csc.exe`; SHA-256 `66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433`.

Disposition remains `DiagnosticOnly/NotAdmitted`. `CscInputConsumption=NotEstablished`; production universal capture/admission and qualification are not established. ADR-0028 owner review plus an applicable consumption/output observer remain prerequisites. Strict `CWHLS1017`/`CWHLS2010` behavior is unchanged. This replay creates no new implementation claim; see original [R24 real-host fixture](STATUS-recheck-2026-12-15-r24-real-csc-fresh-run-binding.md) and [R23 synthetic binding receipt](STATUS-recheck-2026-12-15-r23-fresh-run-binding.md).
