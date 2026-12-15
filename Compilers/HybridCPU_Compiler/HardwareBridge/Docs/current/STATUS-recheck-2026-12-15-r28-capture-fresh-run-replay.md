# R28 · CSharpCapture real-host fresh-run binding replay · 2026-12-15

## Revision and toolchain

HardwareBridge parent `.git/HEAD` resolves through `refs/heads/master` to raw commit `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. `git rev-parse HEAD` and `git status --short` fail with `-1073741801`, so dirty inventory is `EvidenceUnavailable`; this receipt does not claim a clean tree. `global.json` SHA-256 is `69d9658aa917dc1cdd909d0f192fdc3eb410c501c8ed1d28052db05e7ccd06e4`, and `dotnet --version` is `11.0.101`.

## Fresh-run and capture replay

The locked Core HLS request contract runner was replayed on the pinned SDK:

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode
# exit 0
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore
# exit 0; 0 warnings, 0 errors
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build --no-restore
# exit 0
```

The run exercised `CoreHlsCaptureEngineV1` request/run binding mutations (run/build/node/PID, response bytes and receipt SHA) and response-byte rechecks; the real host fixture performed two actual pinned Csc runs, checked ten analyzer roots, stable immutable snapshot identity, a distinct fresh-run binding digest and response hash. The snapshot store also passed import/rebind and duplicate/capacity/lease/companion/cancel/release/dispose refusals; request SHA remained separate from stable capture SHA. Strict `CWHLS1017`/`CWHLS2010` behavior was retained.

This remains diagnostic fixture evidence. `CscInputConsumption=NotEstablished`; production admission remains `NotAdmitted`, M0-Q remains `Blocked`, and qualification remains `NotEstablished`. It does not resolve ADR-0028 owner review or independently observe actual Csc file reads.

## Source pins at verification

| File | Bytes | SHA-256 |
|---|---:|---|
| `Tests/CoreHlsRequestV2.ContractTests.csproj` | 665 | `73def095545165d28fdda25b6c90ebc1767dfe9c80fb6d9f0acacdf32ecd25b4` |
| `Tests/CoreHlsRealCscCaptureChecks.cs` | 27987 | `23f4a67f866514d39f104cdfc9cb7d0dbda5c95b8152183d7bcc4fd73c4eb914` |
| `CSharpCapture/HardwareBridge.CSharpCapture.csproj` | 1048 | `5da881655eebb890dd7b521035c65b743432e2e1fcef84355bc1bb0376ebdb6e` |
| `CSharpCapture/CoreHlsCaptureEngineV1.cs` | 18691 | `1e91c919de43be89fc9f189bd4b9e3c83766f7436debc5e081c851dd4d1c5e16` |

