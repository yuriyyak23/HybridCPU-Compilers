# HardwareBridge status

As of 2026-12-14, the current verified HardwareBridge integration state is tracked in the CircuitWeave Core unified plan and its dated status report. HardwareBridge local checks below are historical evidence and do not independently authorize production capture, ToolBridge execution, admission, or Studio import.

Historical HB revision `52cf4e563c72b256184045b7ea3b0e0d96ba8cd5` adds retained Stage A and project-check evidence over tested revision `97c0d7ed1225e30dc548d81c92d10b8d5d11c33b`. The evidence binds the original test inputs. Local documentation edits are pending. See the [dated Core recheck](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r8.md).

## R10 · independent adapter graph and run identity

At dbf77b90ede7f6d749946865d7abf314cc2bc9aa with local fixture edits, the [r10 scoped check](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r10.md) passed with legacy fixtures disabled. No project or package references were evaluated. Five session-issued bindings cover four distinct request hashes on one frozen synthetic capture. A repeated request needs a new run ID. Stale, relabeled, duplicate and cross-request cases refuse. This is diagnostic, in-memory identity only. Production capture host isolation, authenticated run binding, actual Csc consumption and ADR-0028 review remain open.

## Current integration disposition

- **Actual 8080 capture and import:** `NotRun` for a newly controlled immutable capture. Existing GetValue evidence remains `CandidateOnly`; provenance and SDK closure are not established. The prior ADC probe was diagnostic and did not lower ordered effects.
- **HardwareBridge reader and contract checks:** targeted synthetic reader and refusal suites passed as recorded in the historical archive. These checks do not prove same-run Csc consumption, full dependency closure, or qualification admission.
- **Runtime tools:** latest retained runtime audit is `BlockedOrEvidenceUnavailable`. Exact pinned missing archives and WSL runtime evidence remain unavailable.
- **Strict transport:** strict `CWHLS1017` and legacy reader behavior remain in force. No automatic mode downgrade or CandidateOnly promotion is allowed.
- **Qualification:** `M0-Q` remains blocked. `M6-Q` and `M8-Q` remain `NotRun`.

## Next verified milestones

1. Record applicable owner decisions for ADR-0028 and ADR-0030.
2. Produce an immutable controlled capture with complete Csc inputs, generator inputs and outputs, and exact helper closure.
3. Implement common ordered typed effects and state transitions only after semantic contracts and independent oracle are established.
4. Verify canonical HWIR, pinned ToolBridge RTL, ordinary Core publication, and Studio loader through their existing routes.

## Evidence

Detailed historical receipts, commands, pins, and audit results are retained in [HISTORICAL_STATUS_2026-12-14.md](HISTORICAL_STATUS_2026-12-14.md). The cross-repository current plan is [CircuitWeave unified refactoring](../../../../../../CircuitWeave-main/docs/roadmap/unified-refactoring/README.md).

## Independent capture graph and fixture recheck · 2026-12-14

HB dbf77b90ede7f6d749946865d7abf314cc2bc9aa was clean before the local fixture and documentation edits. SDK 11.0.101. The opt-in HardwareBridge.Companion.csproj compiles SourceSnapshot, CompilerFacts and GoldenOracle with sibling Roslyn, Cil and Core references. Tests/CoreHlsRequestV2.ContractTests.csproj independently links the adapter and request writer. The [r9 run](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r9.md) records exact commands and pins. Locked restore, Release build and full fixture run exited 0/0/0. A single synthetic capture passed two-root, module intent, target and deterministic replay checks with four distinct request hashes. Equivalent JSON with one extra byte refused under the original capture pin. CandidateOnly/NotAdmitted. U0-D/U2-HB1 still require a standalone host, immutable storage and fresh run binding with proven Csc consumption.

The focused generated-output v2 reader fixture was restored and executed with outputs isolated under `TempEnv/agent-capture-audit-20261214`:

```powershell
dotnet restore <CscGeneratedOutputCaptureV2.Tests.csproj> --locked-mode -p:ArtifactsPath=<HB TempEnv\agent-capture-audit-20261214\artifacts> -v minimal
# exit 0
subst X: <HB TempEnv\agent-capture-audit-20261214>
dotnet run --project <CscGeneratedOutputCaptureV2.Tests.csproj> -c Release --no-restore -p:ArtifactsPath=X:\artifacts -v minimal
# exit 0; PASS shared Core/HB generated-output capture v2 reader
subst X: /d
```

The project has no package references and neither it nor its reader has a `packages.lock.json`; the successful `--locked-mode` restore therefore does not establish transitive lockfile closure. The executable fixture checked retained nonempty bytes and empty diagnostic inventory, run/node/invocation pins, raw digest, unknown and legacy schema refusal, path traversal, and changed-file rejection. The captured 87-byte fixture has SHA-256 `e31d25ce1f80982c45700acdbd869dc10930be16b82af811c352f688782f689c`; reader DLL `fc1708f27198a9530f53d7ae218f6c6680c4e29d0539d21a8cb1ffab0eb231ff`; fixture DLL `ffc6541ad8d2467dff117395b1a3bc13837cf459c208a87ec6ad8240219ff5f5`. This is synthetic reader parity only. It remains `DiagnosticOnly/NotAdmitted` and proves neither production capture nor snapshot reuse, Csc consumption, dependency closure, or qualification. The first run with the full TempEnv path failed `MSB3021` due to Windows MAX_PATH; rerunning through the short `X:` alias succeeded without source changes.

## R11 · adapter graph and fresh RunId binding recheck · 2026-12-14

HardwareBridge HEAD is `ba528927d97096fc4146be41cdca0dab5d6954dd`; tracked worktree paths are clean. The only untracked path is diagnostic output under `TempEnv/capture-audit-r11/`. SDK is `11.0.101`. Evaluated the Core HLS request contract project with `EnableBridgeHwirLegacyFixtures=false`. Its graph has six Compile inputs, zero ProjectReferences and zero PackageReferences. It directly includes the existing request writer, SDK capture adapter, test host/fixtures, and the diagnostic run-binding helper. This isolated graph exercises the request writer and SDK capture adapter without Companion dependencies. Production capture hosting is still a separate implementation task.

~~~powershell
dotnet msbuild Tests/CoreHlsRequestV2.ContractTests.csproj -nologo -getItem:ProjectReference,PackageReference,Compile -getProperty:TargetFramework,EnableBridgeHwirLegacyFixtures -p:EnableBridgeHwirLegacyFixtures=false
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode --artifacts-path C:/Users/Yuriy/Desktop/CircuitWeave-main/TempEnv/capture-audit-r11/a -p:EnableBridgeHwirLegacyFixtures=false
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore --artifacts-path C:/Users/Yuriy/Desktop/CircuitWeave-main/TempEnv/capture-audit-r11/a -p:EnableBridgeHwirLegacyFixtures=false
dotnet C:/Users/Yuriy/Desktop/CircuitWeave-main/TempEnv/capture-audit-r11/a/bin/CoreHlsRequestV2.ContractTests/CoreHlsRequestV2.ContractTests.dll
~~~

MSBuild graph inspection, restore, Release build and executable each exited `0`. The build had zero warnings and zero errors. Logs under `TempEnv/capture-audit-r11/` have SHA-256 `graph.json=6d38eeed080d5685715013e8e72ffd60b5106406768d3e7a3c8ecd5825f5d4bb`, `restore.log=ce44707c7beb42ee3e06ea148ab236ad125c94cf343f4de0861a945c090628bc`, `build.log=f6c86e2808c1e98d20f43475a2dc2ad15b14def05a7cc6be7d40ffd81bb642bd`, `run.log=11308e778d6fbfed99c8a91ecaa567cd7cf1e2ac492a56495a53376e9bf694e5`.

On one synthetic capture, the fixture bound four distinct request hashes for two roots, alternate intent and target. Replaying the same request under a new RunId yielded the same request SHA. It refused a stale RunId, relabeling an issued binding to another valid ID, cross-request bytes, request/capture mutation, and duplicate RunId. Bindings are exact session-issued objects held in process memory. The fixture pin is generated by its own synthetic input. The fixture establishes session-local request binding only. Independent pin custody, host authentication, durable replay protection, graph-wide compiler input collection, actual Csc consumption and production run identity still need evidence. The result remains `CandidateOnly/NotAdmitted`.

See the [Core r11 combined recheck](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r11.md). ADR-0028 and U2 remain open pending owner decisions and exact consumed Csc input/run evidence.

## R12 · concurrent fresh-run binding diagnostic · 2026-12-14

HardwareBridge HEAD `ba528927d97096fc4146be41cdca0dab5d6954dd`; pre-existing dirty paths remain `Docs/current/STATUS.md` and untracked `TempEnv/capture-audit-r11/`. This slice changes only `Tests/CoreHlsSdkProjectCaptureAdapterV1Tests.cs`; request wire, production adapter, and capture contract are unchanged. SDK `11.0.101`.

The diagnostic fixture now issues eight unique RunIds concurrently against one frozen, externally pinned synthetic capture, verifies every exact issued binding and each request/capture digest, then races eight requests for one RunId. Exactly one binding is issued and seven are refused. The request SHA was stable across the eight same-context runs. Output remains `CandidateOnly/NotAdmitted`; this proves only process-local fixture behavior, not a production host, authenticated or durable binding, or Csc consumption.

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode --artifacts-path TempEnv/fresh-binding-r12/artifacts -p:EnableBridgeHwirLegacyFixtures=false -v minimal
# exit 0
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore --artifacts-path TempEnv/fresh-binding-r12/artifacts -p:EnableBridgeHwirLegacyFixtures=false -v minimal
# exit 0; 0 warnings, 0 errors
dotnet TempEnv/fresh-binding-r12/artifacts/bin/CoreHlsRequestV2.ContractTests/CoreHlsRequestV2.ContractTests.dll
# exit 0; request, capture, refusal, replay, and full contract fixtures passed
```

A first added assertion incorrectly coupled concurrent binding bytes to a sequential request comparison and failed; it was narrowed to the actual fixture guarantees (unique IDs and per-binding exact hash/verification), then the complete executable passed. Production host and same-run Csc observation remain `NotRun`; ADR-0028 and owner review remain pending. See the [Core R14 receipt](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r11.md) for the adjacent diagnostic state-slice boundary.

R12 fixture pins: `Tests/CoreHlsSdkProjectCaptureAdapterV1Tests.cs` SHA-256 `88b33b91ae07b3978f62c8d3d5793ba1506ffdf89eb86ea1f0988c62a15dbf5c`; executable SHA-256 `25dce761f7a97e7b35abd01e8c60de8fa1b6c69ae4f13f4524363d3fda68364c`. `git diff --check` passed with a working-copy line-ending notice for this status file.

Follow-up worktree audit found concurrent project-file edits in `Tests/CoreHlsRequestV2.ContractTests.csproj` and `Tests/HardwareBridge.V2.ContractTests.csproj` (both remove capture-adapter fixture compile items). These were not made by this slice and are preserved. The R12 DLL run above emitted the concurrent fixture PASS markers, proving those checks executed in that run; the current dirty project graph needs a fresh review before reusing this test route.

Late worktree snapshot after R12 execution: HB still has HEAD `ba528927d97096fc4146be41cdca0dab5d6954dd`, but the live dirty tree now also deletes `Tests/CoreHlsSdkProjectCaptureAdapterV1Tests.cs` and `Tests/UniversalCaptureDiagnostic/CaptureRunBindingV1.cs`, edits both test hosts and both contract project files, and edits `HybridCPU Compilers.slnx`. These concurrent edits were not made by this slice and have been preserved. The R12 diagnostic runner passed before these deletions; current sources/projects are not covered by that receipt and were not rebuilt. Recheck the target project after the in-progress HB changes settle.
