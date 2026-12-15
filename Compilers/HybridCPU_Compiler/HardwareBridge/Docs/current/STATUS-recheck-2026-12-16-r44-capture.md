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

Logs in TempEnv/r44-packed-contract-20261216/.
- $(C:\Users\Yuriy\Desktop\HybridCPU Compilers\Compilers\HybridCPU_Compiler\HardwareBridge\TempEnv\r44-contract-recheck-20261216\build.log.Name) — 572 bytes, SHA-256 542399e75866e59b5d3f8dd6e42c98f38b178f6bf2bf4578a4044d0363175a25
- $(C:\Users\Yuriy\Desktop\HybridCPU Compilers\Compilers\HybridCPU_Compiler\HardwareBridge\TempEnv\r44-contract-recheck-20261216\exit.txt.Name) — 28 bytes, SHA-256 8177d1dce29f94f0e9ab440d202be106370598223ff7a1a80dffbcdd058a16e5
- $(C:\Users\Yuriy\Desktop\HybridCPU Compilers\Compilers\HybridCPU_Compiler\HardwareBridge\TempEnv\r44-contract-recheck-20261216\head.txt.Name) — 42 bytes, SHA-256 fce2f1e632125dda7ad0a06ff133939d6bc5e5e5c18c505d805068e9c5955efc
- $(C:\Users\Yuriy\Desktop\HybridCPU Compilers\Compilers\HybridCPU_Compiler\HardwareBridge\TempEnv\r44-contract-recheck-20261216\restore.log.Name) — 351 bytes, SHA-256 b1f4dcac8b7b1b269bf07a6044fcf8b4931d5e803b64de25d7abbf2c9be838ed
- $(C:\Users\Yuriy\Desktop\HybridCPU Compilers\Compilers\HybridCPU_Compiler\HardwareBridge\TempEnv\r44-contract-recheck-20261216\runner.log.Name) — 1530 bytes, SHA-256 716efcfd39f2fea426c474127c80b20ab7f711c821cc786d13227e419e467824
- $(C:\Users\Yuriy\Desktop\HybridCPU Compilers\Compilers\HybridCPU_Compiler\HardwareBridge\TempEnv\r44-contract-recheck-20261216\sdk.txt.Name) — 10 bytes, SHA-256 477f4428cb6d0c4a478d2634443b4c1adfe1bc189d7f0e8c1165545e6282d23a

## Remaining consumption evidence

HardwareBridge capture tooling owns the next proof. Target journals and retained response bytes establish captured inputs and launch identity. The FileIO observation v2 reader currently reports BytesReturnedIdentity=NotEstablishedByETW and CollectorAuthentication=NotEstablished. Its synthetic fixtures cannot establish semantic consumption. Supply an authenticated same-run collector and evidence binding actual Csc reads to exact immutable input bytes, with substitution and replay refusals, before re-evaluating production admission. See Tests/CscFileIoObservationV2/README.md. No production qualification is claimed.
