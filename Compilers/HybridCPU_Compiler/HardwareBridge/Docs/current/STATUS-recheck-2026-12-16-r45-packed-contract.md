# R45 · packed contract and capture recheck · 2026-12-16

## Environment

- HardwareBridge reference: `539766ff5d37e1dfe6291208fc929c2013f5d01a` (as recorded at the start of this work sequence).
- .NET SDK: `11.0.101`.

## Verification

- `dotnet build Tests/HardwareBridge.V2.ContractTests.csproj -c Release -m:1 -nr:false --no-restore -p:RunAnalyzers=false` — exit 0, zero warnings and errors.
- `dotnet run --project Tests/HardwareBridge.V2.ContractTests.csproj -c Release --no-build -- --capture-contracts` — exit 0.
- Packed v1/v2/v3 positive fixtures passed. Missing, null, contradictory, and wrong-length reset data, return-port changes, and generic-arity mutations were refused.
- Snapshot store and capture binding checks passed import/rebind, stable capture SHA, distinct request identity, duplicate run/capacity refusal, lease/companion substitution refusal, cancellation, release/disposal, replay and response-byte mutation checks.
- The real Csc fixture ran twice under SDK `11.0.101`; compiler and response bytes were rechecked. This remains diagnostic evidence: `CscInputConsumption=NotEstablished`, production admission `NotAdmitted`.

The focused reader/capture tests prove only the exercised contracts. They do not prove full compiler-input consumption through Csc or production admission.

## Full default runner on current worktree

At HardwareBridge HEAD `539766ff5d37e1dfe6291208fc929c2013f5d01a`, SDK `11.0.101`, with the pre-existing dirty changes in `CSharpCapture/CoreHlsCaptureEngineV1.cs` and `Tests/CoreCSharpHlsRequestV2Tests.cs`, the already-built default runner was invoked as `dotnet .artifacts/bin/HardwareBridge.V2.ContractTests/net11.0/HardwareBridge.V2.ContractTests.dll`; exit 1. Before the final owned-workspace symlink case failed, output confirmed HB-INT-03 contract checks, packed v1/v2/v3 positive/refusal tests, C# HLS request tests, engine binding, fresh-run Csc fixture twice, snapshot binding, replay/cancellation/mutation. The failure is `UnauthorizedAccessException` from `File.CreateSymbolicLink` in `BridgeV2OwnedWorkspaceTests.Run` line 142 (Windows privilege/capability). `CscInputConsumption=NotEstablished`; production admission remains `NotAdmitted`. Thus focused capture/contracts pass, while the full default gate is not green on this host.

## Locked restore and cross-host full runner · 2026-12-16

The active test-project reference errors reported in `CoreCSharpHlsRequestV2Tests.cs` were traced to the evaluated project/lock state. `Tests/HardwareBridge.V2.ContractTests.csproj` already references `CSharpCapture/HardwareBridge.CSharpCapture.csproj` and compiles the Core capture tests/helpers. The actual Windows Release build and focused `--capture-contracts` runner pass. A locked restore initially exposed the real defect: `Microsoft.CodeAnalysis` 5.12.0 and its dependency graph were missing from `Tests/packages.lock.json`. After regenerating the lock from the current project, `dotnet restore Tests/HardwareBridge.V2.ContractTests.csproj --locked-mode`, Release build, and focused capture runner all passed. Updated lock: 6,280 bytes, SHA-256 `1CCCDC67768ECCE13C76C8722426ED60507D96F922BA1CD2CC4601DB725ECCDB`.

To exercise the full default runner's symlink tests without changing Windows host privileges, the current source was copied to an isolated WSL checkout. Its `CoreHlsCaptureEngineV1.cs` (`8fc6b43d8e61392e61716798f9779c17b8c0f2c66060499019efb76c65a99421`) and `CoreCSharpHlsRequestV2Tests.cs` (`1d32d4ebe05a2075417081839f4683adae732478fe8f231f5c28520a524d0e40`) match the working tree. Official .NET SDK 11.0.101 Linux x64 archive SHA-512 was verified before extraction. Locked restore, Release build and full default runner exited `0/0/0`; retained logs, exit files, source pins and SDK archive record are under `../../../../../HWEnv/TempEnv/HardwareBridge/20261216/r45-linux-full-run-20261216/`. Runner log: 906 bytes / SHA-256 `f6095576198cebb01c18f65658d449cd163056d466cde2ef128fa8a28bf71197`; build log: 391 bytes / `a5c1d9a15ab47265cee13f679bf156f8dbbb1dc704504378e1b98c82e56febfa`; restore log: 80 bytes / `40d104602671164ab3958225da3e1c8cabd55f0251d6df6bc911d9d5a24f44ce`. Linux cannot execute the pinned Windows Csc fixture; that fixture ran twice in the Windows focused gate. Therefore the combined evidence covers the full default suite and Windows Csc checks across hosts, while actual production Csc input consumption remains `NotEstablished`, admission `NotAdmitted`.
