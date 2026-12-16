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

## V2 test host references and focused mode

HardwareBridge.V2.ContractTests now references the CSharpCapture project and includes the shared capture test helpers. Release build passed with zero warnings and errors. The optional --capture-contracts mode invokes only CoreCSharpHlsRequestV2Tests.Run and passed on SDK 11.0.101.

`	ext
dotnet build Tests/HardwareBridge.V2.ContractTests.csproj -c Release
dotnet exec .artifacts/bin/HardwareBridge.V2.ContractTests/net11.0/HardwareBridge.V2.ContractTests.dll --capture-contracts
``r

The default full gate still requires a real Windows symlink. Its local run failed with access denied when creating the symlink. The focused mode excludes bridge index and workspace tests and does not qualify the full gate.

## Replay after lease release

The same bound Csc run could previously be imported again after release. The store now retains accepted bound run IDs for its lifetime, up to 65,536 identities. It refuses further bound imports when full and never evicts accepted IDs. This is a per-store guarantee and does not provide durable replay protection across processes or store instances. Failed and cancelled imports do not consume an ID.

The regression reproduced with runner exit 1 before the fix. Release builds and the CoreHlsRequestV2 runner and V2 --capture-contracts mode passed after the fix. Tests cover identical replay after release, changed response under the same ID, cancelled fresh import and successful distinct run with the same snapshot.

## Packed identity validation

Core limits module names to ASCII identifiers and semantic IDs to 1–128 ASCII letters, digits, underscore, hyphen or dot. HB previously accepted matching but invalid intent/companion identities. Public Write tests reproduced the discrepancy and now refuse these inputs. Arity, timing, reset widths, return ports and null mutations are covered by the focused suite. Release build and --capture-contracts passed after correction.

## Cross-process replay boundary

No durable fresh-run authority was found in the HB capture, snapshot, evaluated-project graph or task-observer production sources. CoreHlsCaptureRunIdentityV1 generates random IDs and CoreHlsSnapshotStoreV1 retains accepted IDs in memory. CscCaptureHost and TargetInputCapture create new files at caller-selected paths and flush receipts. These files prevent overwriting those paths while present. A second process can use a different output directory and a fresh store, so the files do not establish global single-use acceptance. SegmentedCscCaptureV2 similarly writes a new output directory and exclusive files.

HardwareBridge capture integration owns the remaining design decision. A deployment owner must identify an authoritative shared durable identity store and its ownership, access control, atomic claim and retention semantics. Once supplied, test independent-process races, restart/replay, altered payload under an existing ID and cancellation at claim/commit. Cross-process replay protection remains NotEstablished.

## Analyzer path validation

A malformed analyzer fullPath containing a NUL escaped the evidence reader as ArgumentException. The reader now requires absolute paths without control characters and reports malformed paths as InvalidDataException. Tests reproduce NUL and relative path refusals. Release build and --capture-contracts passed after the fix.

A diagnostic using the same serialized synthetic binding in two independent processes confirmed the boundary. Both accepted run 0123456789abcdef0123456789abcdef with snapshot e0c48b72b256790ba90074a35bf7e9ee82e3a6fb83f50ff18dbdaad436d101ed (PIDs 13828 and 32636, exit 0 each). Temporary diagnostic hooks were removed after the check. The per-store replay refusal remains active. A durable shared authority is still required for cross-process refusal.
