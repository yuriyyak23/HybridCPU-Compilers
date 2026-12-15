# R44 · universal capture and fresh-run contract recheck · 2026-12-16

HEAD 5759c9d403a616928d1af35d9fd9c66915316e10. SDK 11.0.101, rollForward disabled. Working tree dirty, including staged SDK cache removals and an ignore change.

Commands executed with exit codes 0/0/0:

```text
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj --no-restore -c Release
dotnet exec .artifacts/bin/CoreHlsRequestV2.ContractTests/net11.0/CoreHlsRequestV2.ContractTests.dll
```

The evaluated project graph refused injected imports and changed analyzer bytes. The runner checked snapshot reuse across distinct runs, response-byte binding, replay, cancellation and lease rollback. Two pinned real Csc fixture runs passed. CscInputConsumption remains NotEstablished, production capture NotAdmitted, M0-Q Blocked, M6-Q/M8-Q NotRun and qualification NotEstablished.

CW-AUD-45 removes 17 tracked .dotnet cache entries from the index. Git ignore covers .dotnet and .nuget under HardwareBridge TempEnv. Probe source and historical receipts remain tracked.

Additional packed v1/v2/v3 validator tests passed for valid signatures and refused missing/duplicate return ports, legacy non-void returns, generic arity, missing shared reset, contradictory shared reset and wrong per-register reset width. Tests exercise the public CoreCSharpHlsRequestV2.Write boundary with pinned source bytes. Full locked restore/build/runner was repeated after the adapter change with exit codes 0/0/0.

## Current HEAD recheck

HEAD ead7cb5fd3e186a28435a6de8de1777ab1a6a78b, clean checkout before this receipt update. SDK 11.0.101. Locked restore, Release build and complete runner exited 0/0/0. Build had 0 warnings and 0 errors. Packed tests use public Write. The Git index contains no .dotnet or .nuget paths under TempEnv; git check-ignore confirmed both cache rules. Historical probe sources and receipts remain tracked.

Logs are local at C:\Users\Yuriy\AppData\Local\Temp\cw-hb-r44-04710f2fcc7d4948b0370ecd9270b662. SHA-256 values

- build.log 3d37a7cb6b55103b5055adc773468bff227c8411f10309442ccee316bfa104f7
- restore.log bbfb8fd30ce0a502ff32b7b591540f8178652f9a9f7accd5e682d32a53976424
- runner.log ad49b9c91cd0672846920201b064928dcd3616b80da35332437bf9b209e4ae2b
## Remaining consumption evidence

HardwareBridge capture tooling owns the next proof. Target journals and retained response bytes establish captured inputs and launch identity. The FileIO observation v2 reader currently reports BytesReturnedIdentity=NotEstablishedByETW and CollectorAuthentication=NotEstablished. Its synthetic fixtures cannot establish semantic consumption. Supply an authenticated same-run collector and evidence binding actual Csc reads to exact immutable input bytes, with substitution and replay refusals, before re-evaluating production admission. See Tests/CscFileIoObservationV2/README.md. No production qualification is claimed.

## V2 contract test project references

HardwareBridge.V2.ContractTests now references HardwareBridge.CSharpCapture and includes CoreHlsRealCscCaptureChecks and CoreHlsCaptureProjectGraphChecks. Release build passed with SDK 11.0.101, 0 warnings and 0 errors. The runner passed request, packed and Csc capture checks, then exited 1 when File.CreateSymbolicLink was denied by Windows. The owned-workspace symlink test remains required. Repeat the full runner on a Windows host with symlink privilege or a supported Linux runner.
