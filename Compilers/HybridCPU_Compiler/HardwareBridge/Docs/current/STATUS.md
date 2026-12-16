## CW-AUD-55 pinned runner and current ref · 2026-12-16

The retained R45 contract runner exited 0 on SDK 11.0.101 and reported: “Packed v1/v2/v3 contract validation PASS; reset/return/arity mutations refused.” It used HardwareBridge commit `539766ff5d37e1dfe6291208fc929c2013f5d01a`. The test-source SHA-256 still matches the R45 source pin (`1d32d4ebe05a2075417081839f4683adae732478fe8f231f5c28520a524d0e40`). The latest observed branch ref read from `.git/refs/heads/master` is `ba4a27acfd85e2ea6bd45532746185562bd0ce22`; the runner is historical relative to this ref. Git could not be launched to report dirty state, and a fresh `dotnet.exe` launch failed for insufficient memory. Keep current-revision result `NotRun` until the runner is repeated after resources recover.
## CW-AUD-55 current source review · 2026-12-16

The current HardwareBridge adapter checks schema-specific reset form, generic arity, and return-port cardinality: v1/v2 legacy struct-state requires `System.Void`; v3 object-state permits a non-void request only with a valid `returnPort` (`SourceSnapshot/CoreHlsSdkProjectCaptureAdapterV1.cs`, lines 1204–1251). Core's packed contract separately binds non-void to v3 object-state and a return port (`src/CircuitWeave.Cli/CSharpHlsPackedTransitionV1.cs`, lines 45–67), then checks exact Roslyn CLR return type in `src/CircuitWeave.Frontend.Roslyn/Behavioral/PackedClockedTransition.cs`, lines 41–46. Existing HB fixture source covers v3 `System.UInt32`, void-with-port refusal, absent/null/duplicate return port and generic arity (`Tests/CoreCSharpHlsRequestV2Tests.cs`, lines 13–92). Thus the alleged unconditional v3-void restriction is not present in the inspected source. Current runner execution remains `NotRun`: `dotnet.exe` fails to start with insufficient system memory; exact behavior must be rechecked after resources recover.
## HWEnv temporary output routing · 2026-12-16

Changed the default evidence roots in un-real-generator-capture-smoke.ps1, Test-ExactEvaluationGeneratorInputs.ps1, Test-ExactEvaluationSdkRefusal.ps1, and VerifyUniversalCaptureGraph.ps1 to C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/TempEnv/HardwareBridge. PowerShell parser reported no syntax errors in all four. Runtime recheck is blocked because dotnet.exe cannot start (0x80070008, insufficient system resources); generated outputs from these scripts are therefore not revalidated on this run.


## HardwareBridge TempEnv migration · 2026-12-16
The attached Git dialog reports `0xC0000017` (`STATUS_NO_MEMORY`), which Windows defines as insufficient virtual-memory or paging-file quota. At recheck, the machine had 251 processes and no Git or dotnet processes; the C: volume had about 328 GB free. This makes a full disk unlikely, but page-file/commit state could not be queried because Windows management instrumentation failed to initialize. Treat the Git/.NET startup block as a machine resource condition; exact recovery cause remains unestablished. Raw-index validation is recorded below; do not mark Git status/check-ignore or fresh runtime gates verified.

Moved the remaining project-local `TempEnv` tree (1,597 files; 154,653,135 bytes) to `C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/TempEnv/HardwareBridge/legacy/20261216/project-TempEnv`, preserving its directory layout and historical receipts/probe sources. SHA-256 and length matched for all 1,597 destination files; the source directory is absent. Per-file manifest: `C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/TempEnv/HardwareBridge/legacy/20261216/project-TempEnv-migration-20261216.json`. Root `.gitignore` text excludes the old HardwareBridge `TempEnv` path and `HWEnv`. A checksum-validated raw-index parse below finds no project-local TempEnv entries; Git status/check-ignore and runtime remain `NotRun` while Git/.NET cannot start.

## Fresh-run replay boundary recheck · 2026-12-16

Two independent processes accepted the same synthetic bound run. Per-store replay refusal passes after release. Cross-process replay protection remains NotEstablished pending a shared durable authority. See [R44 receipt](STATUS-recheck-2026-12-16-r44-capture.md).

## R44 · universal capture and fresh-run recheck · 2026-12-16

Locked restore, Release build and complete request runner passed (0/0/0), SDK 11.0.101, zero build warnings/errors. Graph mutation, replay, cancellation, lease rollback and two pinned real Csc fixture runs passed. CscInputConsumption=NotEstablished; production capture NotAdmitted, M0-Q Blocked, M6-Q/M8-Q NotRun, qualification NotEstablished. CW-AUD-45 removes 17 indexed cache entries and ignores .dotnet/.nuget caches. See [R44 receipt](STATUS-recheck-2026-12-16-r44-capture.md).

## CW-AUD-45 index and ignore recheck · 2026-12-16

Historical R44 verification at commit `539766ff5d37e1dfe6291208fc929c2013f5d01a` recorded zero indexed TempEnv paths containing SDK/cache data. Current follow-up at HardwareBridge ref `ba4a27acfd85e2ea6bd45532746185562bd0ce22`: the raw Git index is v2, has 1,555 entries, and its SHA-1 checksum validates; all entries were parsed. There are zero tracked paths under `Compilers/HybridCPU_Compiler/HardwareBridge/TempEnv`, and no `.nuget` paths. Four empty SDK sentinel files remain under the separate `Diagnostics/TestAssemblerConsoleApps/.dotnet-cli/.dotnet` test-data path, while root `TempEnv` retains historical receipts/probes; neither lies under the migrated project TempEnv tree, so both are preserved. Current `.gitignore` text excludes the old project TempEnv path and root `HWEnv`. Because `git.exe` cannot start, Git status and `check-ignore` remain `NotRun`; the worktree/staging state of the ignore edit is unknown.

# HardwareBridge status

## R43 · locked request contract and fresh-run binding · 2026-12-15

The leaf-locked `CoreHlsRequestV2.ContractTests` graph was rechecked with locked restore, Release build and the complete runner on SDK `11.0.101`; all commands exited `0`, build had 0 warnings/errors. The runner verified evaluated capture graph refusals, response-byte/replay/cancellation/transition handling, snapshot-store lifecycle, and two pinned real Csc fixture runs. Snapshot reuse remained stable across distinct fresh-run bindings with response bytes rechecked. This is diagnostic fixture evidence: `CscInputConsumption=NotEstablished`, production capture `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. Exact current logs and Git/SDK probes are in `TempEnv/r107-hb-r43-recheck-20261215/`; see [R43 receipt](STATUS-recheck-2026-12-15-r43-corehls-request-locked.md).

## R42 · CoreHlsRequestV2 capture and fresh-run contract recheck · 2026-12-15

Locked restore/build/runner for `CoreHlsRequestV2.ContractTests` passed (`0/0/0`) on SDK `11.0.101`; build had 0 warnings/errors. The complete fixture suite rechecked evaluated capture graph refusals, response-byte/replay/cancellation/transition handling, snapshot-store lifecycle, and two pinned real Csc runs. Snapshot reuse remains stable across distinct fresh-run bindings, with request/response bytes rechecked. This remains diagnostic fixture evidence: `CscInputConsumption=NotEstablished`, production capture `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. See [R42 receipt](STATUS-recheck-2026-12-15-r42-corehls-request-contract.md).

## R41 · Core/HB NodeBuildEvidenceV2 shared-fixture parity · 2026-12-15


## R45 · current packed contract and capture recheck · 2026-12-16

On SDK 11.0.101, `dotnet build Tests/HardwareBridge.V2.ContractTests.csproj -c Release -m:1 -nr:false --no-restore -p:RunAnalyzers=false` passed with zero warnings and errors. The `--capture-contracts` runner exited 0: packed v1/v2/v3 positive fixtures and reset/return/generic-arity refusal mutations passed; capture binding checks covered duplicate run, capacity, lease and companion substitution, cancellation, release/disposal, replay and response-byte changes. The real Csc fixture ran twice and pinned the compiler/response bytes; `CscInputConsumption=NotEstablished` and production admission remains `NotAdmitted`. See [R45 receipt](STATUS-recheck-2026-12-16-r45-packed-contract.md).

The paired Core `NodeBuildEvidenceV2.Tests` runner passed the same linked shared fixture corpus used by HB R40: three positive analyzer-config shapes, 38 shared refusal cases, and duplicate response-operand refusal. Restore/build/runner exited `0/0/0`; Core build reported 3,429 warnings and 0 errors. Core logs are retained in `CircuitWeave-main/TempEnv/r41-nodebuild-v2-reader-parity-20261215`; HB R40 logs remain in their separate checkout. Logs are not hash-pinned. This establishes parity only for shared positive fixtures/refusal cases, not byte-identical result serialization or production capture. Csc consumption `NotEstablished`, admission `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`; ADR-0028 gates remain open. See [R41 receipt](STATUS-recheck-2026-12-15-r41-nodebuild-v2-reader-parity.md).

## R39 · scoped CoreHlsRequestV2 recheck · 2026-12-15

On SDK `11.0.101` (`rollForward=disable`), the exact locked restore, Release build and complete request-contract runner passed (`0/0/0`). Build reported 0 warnings and 0 errors. The runner reports two actual pinned Csc fixture runs with SHA-256 `66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433`, 10 analyzer roots, stable immutable snapshot, fresh run binding digest and response-byte recheck; lifecycle, graph mutation and refusal checks passed. Logs and exit files are in `TempEnv/r39-corehls-request-recheck-20261215/`. This remains diagnostic fixture evidence: `CscInputConsumption=NotEstablished`, complete closure `NotEstablished`, production admission `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`; ADR-0028 owner approval remains pending. See [R39 receipt](STATUS-recheck-2026-12-15-r39-corehls-request-contract.md).

## R38 · ADR-0028 fresh-run and capture boundary · 2026-12-15

Read-only review confirms R24/R37 already cover stable snapshot reuse, distinct fixture capture identities/bindings, response-byte checks and last-accepted-binding retention. They do not prove Csc consumed captured inputs. Capture `runId` and receipt `buildRunId` are distinct; a new capture ID reusing a receipt within one build invocation cannot be rejected without an owner-approved join contract. Production universal capture remains `NotAdmitted`, `CscInputConsumption=NotEstablished`, complete closure `NotEstablished`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, readiness `NotEstablished`. No implementation/admission change. Owners and retry conditions are in the [R38 receipt](STATUS-recheck-2026-12-15-r38-adr0028-fresh-run-boundary.md); applicable [Core ADR-0028](../../../../../../CircuitWeave-main/docs/adr/ADR-0028-same-run-analyzerconfig-capture.md) remains Proposed/Pending with no owner approvals.

## R37 · locked fresh-run binding regression recheck · 2026-12-15

Reran the exact R24 request-contract fixture on SDK `11.0.101`: locked restore, Release build and complete runner exited `0/0/0`; build had 0 warnings and 0 errors. The test launched pinned Csc twice, retained one immutable `SnapshotSha`, produced distinct run identities/binding digests, and rechecked response bytes. The capture binding lifecycle, cancellation/replay retention and evaluated project/analyzer graph refusals also passed. This is diagnostic fixture evidence only: actual Csc input consumption `NotEstablished`, production admission `NotAdmitted`, complete toolchain closure `NotEstablished`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. Exact logs are under `TempEnv/r25-fresh-run-recheck-20261215/`; the paired Core metadata-boundary continuation is [R85](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-15-r85-origin-span-overflow.md). The R24 real-Csc fixture remains the historical detailed record.

## R36 · explicit analyzer graph pin refusals · 2026-12-15

The test-only evaluated CSharpCapture graph fixture now rejects extra analyzer paths and stale expected length/SHA pins, alongside changed/missing bytes and unexpected imports. `CoreHlsRequestV2.ContractTests` Release build and full runner passed (`0/0`, 0 warnings/errors); the runner also passed the existing fresh-run binding, response-byte recheck, and lease rollback checks. Csc consumption remains `NotEstablished`; production capture `NotAdmitted`; complete SDK/import/compiler/runtime closure `NotEstablished`. See [R36 receipt](STATUS-recheck-2026-12-15-r36-analyzer-pin-refusals.md).

## R32 · retain accepted binding after cancelled replay · 2026-12-15

The same-engine capture fixture now tests both malformed-receipt refusal and a pre-cancelled bind while a prior successful run remains leased. After each failure, the accepted snapshot, capture-binding digest, request bytes, and request SHA remain unchanged and usable. Locked restore/build/runner passed (`0/0/0`), with 0 warnings/errors; two pinned real Csc fixture runs also passed. This is diagnostic engine lifecycle evidence only: full SDK/import/compiler/runtime closure and actual Csc input consumption remain `NotEstablished`; admission `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. See [R32 receipt](STATUS-recheck-2026-12-15-r32-cancelled-replay-retention.md).

## R31 · retain accepted binding after failed replay · 2026-12-15

The same-engine capture fixture now holds a successful request leased, refuses a mutated receipt, and confirms the previously accepted snapshot, capture-binding digest, request bytes, and request SHA remain usable and unchanged. Locked restore/build/runner passed (`0/0/0`); the build emitted five MSB3026 apphost-copy retry warnings and no errors. Two pinned real Csc fixture runs also passed. This is diagnostic engine lifecycle evidence only: full SDK/import/compiler/runtime closure and actual Csc input consumption remain `NotEstablished`, admission `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. See [R31 receipt](STATUS-recheck-2026-12-15-r31-failed-replay-retention.md).

## R30 · evaluated CSharpCapture project graph contract · 2026-12-15

Added an evaluated MSBuild graph contract to the locked request runner: exact nine Compile sources, SDK `11.0.101`, `net11.0`, two SDK analyzers, one framework reference and empty package/project/extra-file groups are checked. An injected `.targets` mutation that changes import identity and adds a Compile item is observed and refused. Full restore/build/runner replay passed `0/0/0`, 0 warnings/errors; the runner also completed two pinned real Csc fixture runs and fresh-run/snapshot mutations. This improves direct graph evidence only: complete SDK/import and resolved compiler/runtime closure remain `NotEstablished`, `CscInputConsumption=NotEstablished`, admission `NotAdmitted`, M0-Q `Blocked`, qualification `NotEstablished`. See [R30 receipt](STATUS-recheck-2026-12-15-r30-evaluated-capture-graph.md).

## R29 · CSharpCapture real-host fresh-run binding replay · 2026-12-15

Replayed the locked Core HLS request contract runner on SDK `11.0.101`; restore/build/runner exited `0/0/0`, Release build 0 warnings/errors. The real-host fixture passed two pinned Csc runs, ten analyzer roots, stable immutable snapshot identity, separate request/run binding digest, response-byte recheck and snapshot-store lifecycle refusals. `CscInputConsumption=NotEstablished`, admission `NotAdmitted`, M0-Q `Blocked`, qualification `NotEstablished`; full SDK/import closure and ADR-0028 owner review remain open. See [R29 replay receipt](STATUS-recheck-2026-12-15-r29-capture-fresh-run-replay.md).

## R28 · CSharpCapture real-host fresh-run binding replay · 2026-12-15

Locked Core HLS request restore/build/runner replayed on SDK `11.0.101`; exits `0/0/0`, Release build 0 warnings/errors. The real-host fixture again completed two pinned Csc runs, checked ten analyzer roots, stable immutable snapshot, separate request/run binding digest and response-byte recheck; refusal mutations and snapshot-store lifecycle checks passed. This remains diagnostic fixture evidence: `CscInputConsumption=NotEstablished`, admission `NotAdmitted`, M0-Q `Blocked`, qualification `NotEstablished`; ADR-0028 owner review and independent observed Csc reads remain open. See [R28 replay receipt](STATUS-recheck-2026-12-15-r28-capture-fresh-run-replay.md).

## R26 · universal CSharpCapture project graph · 2026-12-15

The standalone `CSharpCapture` project graph reports no package or project references and compiles only its bounded explicit source list, including linked target-input/output observer sources. Locked restore, standalone Release build and contract runner passed; the build had zero warnings/errors. The real-host fixture still records two pinned Csc runs and separate fresh-run bindings. R60 cross-route replay again passed both locked project builds and the full contract runner. These results do not prove complete SDK/import closure or compiler input consumption: `CscInputConsumption=NotEstablished`, admission `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. ADR-0028 owner review and an applicable consumption/output observer remain open. See [R26 build-graph receipt](STATUS-recheck-2026-12-15-r26-capture-build-graph.md), [R25 replay](STATUS-recheck-2026-12-15-r25-capture-replay.md), and original [R24 real-host fixture](STATUS-recheck-2026-12-15-r24-real-csc-fresh-run-binding.md).

## R27 · CSharpCapture legacy-fixture isolation · 2026-12-15

`HardwareBridge.CSharpCapture.csproj` now explicitly sets `EnableBridgeHwirLegacyFixtures=false`, so it no longer inherits the parent `Directory.Build.props` opt-in. Current SDK evaluation reports that property as false even though the parent still provides legacy fixture paths. The evaluated graph has 9 explicit Compile items, no PackageReference/ProjectReference/resource/content/additional-file items, and the two implicit SDK analyzers under pinned SDK `11.0.101`. Standalone restore/build and the Core request contract build/run passed. This removes a hidden project-property coupling only; full SDK/import closure, Csc byte consumption and admission remain unestablished. `CscInputConsumption=NotEstablished`, admission `NotAdmitted`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. See [R27 receipt](STATUS-recheck-2026-12-15-r27-capture-isolation.md).

## R25 · universal capture and fresh-run binding replay · 2026-12-15

The locked request contract restore, Release build and complete runner replayed on SDK `11.0.101`; exits `0/0/0`, build 0 warnings/errors. The real-host fixture again passed two pinned Csc runs, stable immutable snapshot, separate request/run binding and response-byte recheck; refusal mutations also passed. `CscInputConsumption=NotEstablished`, production admission `NotAdmitted`, and M0-Q remains `Blocked`; qualification is `NotEstablished`. Strict `CWHLS1017`/`CWHLS2010` behavior is unchanged. See [R25 replay receipt](STATUS-recheck-2026-12-15-r25-capture-replay.md) and original [R24 fixture receipt](STATUS-recheck-2026-12-15-r24-real-csc-fresh-run-binding.md).

## R24 · real Csc host capture and fresh-run binding · 2026-12-15

At parent revision `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`, `git status --short` failed with `-1073741801`; dirty inventory is `EvidenceUnavailable`. SDK `11.0.101` (`rollForward=disable`). Locked restore/build/contract runner exited `0/0/0` (Release build: 0 warnings, 0 errors). The runner exercised the production capture engine and a Windows-only real Csc host fixture: two actual pinned SDK Csc runs (`C:\Program Files\dotnet\sdk\11.0.101\Roslyn\bincore\csc.exe`, SHA-256 `66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433`), actual MSBuild v2 target-input journal, complete analyzer crosswalk (10 roots), stable immutable snapshot, distinct fresh-run binding digest and response-byte recheck.

This establishes a diagnostic real-host capture and fresh-run binding fixture only. Actual Csc input consumption is `NotEstablished`; production admission remains `NotAdmitted`; qualification, RTL, publisher and loader acceptance are not promoted. Strict reader refusals remain unchanged. See [R24 receipt](STATUS-recheck-2026-12-15-r24-real-csc-fresh-run-binding.md) and preceding [R23 synthetic engine binding receipt](STATUS-recheck-2026-12-15-r23-fresh-run-binding.md).

## R23 · engine fresh-run binding regression check · 2026-12-15

The parent `HybridCPU Compilers` repository raw branch ref and final HEAD reflog agree on `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. Git status fails with exit `-1073741801`, so the full dirty inventory is `EvidenceUnavailable`. SDK pin is `11.0.101` (`rollForward=disable`). Locked restore, Release build and the focused request-contract runner all exited `0`; the build had zero warnings/errors. The test project references the production `HardwareBridge.CSharpCapture` assembly.

The direct binding fixture rechecks retained response bytes and refuses run/build/node/PID mismatches, mutated response bytes and a mutated receipt response SHA. Fresh-run rebinding keeps the immutable capture SHA stable while changing request identity and binding digest. Evidence rows are synthetic: this verifies the production engine and fresh-run contract, but does not execute the Csc capture host or establish universal capture or actual Csc input consumption. Those remain `NotEstablished`; no admission or qualification status is promoted. See [R23 receipt](STATUS-recheck-2026-12-15-r23-fresh-run-binding.md).

## R21 · current capture/fresh-run QA

HEAD `098da8db8b17c5f593bfac3822ffea609e2f3a9a` capture, Companion, request-contract and Csc fixture builds/runs passed; exact scope and test commands are recorded in [R21](STATUS-recheck-2026-12-14-r21-capture-test-coverage.md). The passing request-contract runner does not invoke `AdaptAndWrite`, `AdaptAndPin` or reusable snapshot `CreateRequest`; coverage of those new APIs is absent. The target-input receipt binds run/node, child PID/exit and response/analyzer facts but does not carry a request SHA/ID or prove exact-input Csc consumption. No admission or qualification status is promoted.

## R22 · snapshot-store contract test follow-up

At HardwareBridge HEAD `7bf7d05f22c0487818b4b3ecd40fc50838994ff5`, the contract runner now exercises `AdaptAndPin` and `CoreHlsSnapshotStoreV1` against a synthetic capture. Import/rebind passed; duplicate ID, capacity, altered lease/companion, cancellation, release and disposal refusals passed. Request SHA changes across semantic rebind while capture SHA and run lease remain stable. See [R22](STATUS-recheck-2026-12-14-r22-snapshot-store-contract-tests.md). This closes the in-process snapshot API fixture gap only; production host/Csc-consumption binding remains `NotEstablished`.

As of 2026-12-14, the current verified HardwareBridge integration state is tracked in the CircuitWeave Core unified plan and its dated status report. HardwareBridge local checks below are historical evidence and do not independently authorize production capture, ToolBridge execution, admission, or Studio import.

Historical HB revision `52cf4e563c72b256184045b7ea3b0e0d96ba8cd5` adds retained Stage A and project-check evidence over tested revision `97c0d7ed1225e30dc548d81c92d10b8d5d11c33b`. The evidence binds the original test inputs. Local documentation edits are pending. See the [dated Core recheck](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r8.md).

## R10 · independent adapter graph and run identity

At dbf77b90ede7f6d749946865d7abf314cc2bc9aa with local fixture edits, the [r10 scoped check](../../../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-14-r10.md) passed with legacy fixtures disabled. No project or package references were evaluated. Five session-issued bindings cover four distinct request hashes on one frozen synthetic capture. A repeated request needs a new run ID. Stale, relabeled, duplicate and cross-request cases refuse. This is diagnostic, in-memory identity only. Production capture host isolation, authenticated run binding, actual Csc consumption and ADR-0028 review remain open.

## Current integration disposition

- **Actual 8080 capture and import:** `NotRun` for a newly controlled immutable capture. Existing GetValue evidence remains `CandidateOnly`; provenance and SDK closure are not established. The prior ADC probe was diagnostic and did not lower ordered effects.
- **HardwareBridge reader and contract checks:** targeted synthetic reader and refusal suites passed as recorded in the historical archive. A new disposable R15 Csc witness confirms one direct SDK-pinned compiler process consumed a unique analyzer-config nonce; it does not prove a production captured request, path stability, full dependency closure, or qualification admission.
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

## Universal capture graph assertion · 2026-12-14

The diagnostic-only [graph assertion](../../Tools/VerifyUniversalCaptureGraph.ps1) evaluated the Companions, CscLaunchProbe, CscAnalyzerCaptureV2 and CoreHlsRequestV2.ContractTests MSBuild entrypoint graphs under SDK `11.0.101`; all four evaluations and assertions passed. Command: `powershell -NoProfile -ExecutionPolicy Bypass -File Tools\VerifyUniversalCaptureGraph.ps1 -OutputDirectory TempEnv\universal-capture-graph-r1-20261214-final` (exit 0). Script: 8,339 B / SHA-256 `1e97f3cdb0e6b0a7c7a38ec03d50d3af71cd84cb618a859dc25e71b0664b7341`; report: 10,887 B / `eafec5be49e390b9c22a8e1f23261a5629404ad37a7292c69d40dde984e58b7f`.

These four graphs show no independent universal capture host among the evaluated entrypoints (`Absent` scoped to those graphs). This graph inventory does not prove file capture or Csc consumption. Production writer/host remains `NotRun`; real Csc consumption remains `NotEstablished`; result is `DiagnosticOnly/NotAdmitted`. It does not advance fresh-run binding or pending ADR-0028 owner approval, so M0-Q remains `Blocked` and qualification remains `NotEstablished`.

**Fresh graph recheck:** on SDK `11.0.101`, `powershell -NoProfile -ExecutionPolicy Bypass -File Tools\VerifyUniversalCaptureGraph.ps1 -OutputDirectory TempEnv\r36-universal-capture-graph-recheck` exited `0`; assertion passed for the same four entrypoint graphs. The report is 10,887 B / SHA-256 `e89aae24d4deb4e842dcacc9c0b93a2822675f0e2dc48caf13afeae47593a601`. This remains scoped graph inventory only: no independent production capture host was found among those four graphs, and no file capture, fresh-run binding, or Csc consumption is established. ADR-0028 remains pending; production writer/host `NotRun`, real Csc consumption `NotEstablished`, M0-Q `Blocked`, qualification `NotEstablished`.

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

## Current snapshot after diagnostic fixture removal · 2026-12-14

HardwareBridge HEAD is `ceae5e6b586197fd67961b5463e8a6cdbf75ef45` (`5646`); at the time of this reader-recheck checkpoint, `Docs/current/STATUS.md` and `HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/Program.cs` were modified. Commit `6845240` removed `CaptureRunBindingV1`, `CoreHlsSdkProjectCaptureAdapterV1Tests.cs` and their project/host/solution wiring; commit `ceae5e6` adds only the prior status correction. The R12 concurrent fresh-run fixture and its passing executable are historical evidence from before that removal. The former binding fixture remains absent; the current duplicate-operand case below is a separate reader-only check, not a production capture host. ADR-0028 remains Proposed/Pending owner review. Four owner roles (Core Project/Evidence, Core Contracts/Trust, Universal HB Capture, Windows Host) and independent verifier approval are still required for V2 reuse, fixtures and path/byte stability through exact Csc child exit. Production writer, same-run Csc consumption and admission remain `NotRun`/`NotEstablished`; strict `CWHLS1017` remains in force.

## Duplicate AnalyzerConfig response operand reader fixture · 2026-12-14

Added one reader-only refusal case to `HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/Program.cs`. It duplicates an `/analyzerconfig:` operand consistently across the response file, expanded argv, captured argv hash and final input rows, while giving the duplicate row a separately pinned retained artifact. The reader refuses the repeated compiler path even with consistent counts and byte pins. Shared positive and refusal-matrix fixtures/pins were not changed. This does not bind a production run or prove Csc consumption.

On SDK `11.0.101`, the scoped locked restore, Release build and runner exited `0/0/0`; the clean build reported zero warnings and zero errors. The runner reports 40 refusal mutations and confirms the duplicate operand row refusal.

~~~powershell
dotnet restore HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj --locked-mode --artifacts-path C:\t\hba -v:q
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-restore --artifacts-path C:\t\hba -v:q -clp:ErrorsOnly
dotnet run --project HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-build --no-restore --artifacts-path C:\t\hba
~~~

Test source SHA-256 `51C2B34B39DAF79D88B3E89429FD7ADD2D607E0283C05582EC5918089A2C68D3`; runner DLL SHA-256 `D9C8E8D58C1F14E5F4B5D92A8EB24E2528B561846F4AA1E09EFEC7AF0FA1FF76`. Shared positive fixture SHA-256 remains `AB6F7BD6607D97864D1D9E0AD6C48F49686528AE915A83724647A98E2734CAE5`; shared refusal-matrix SHA-256 remains `1760718A4F8D5CB1D69A0F611DD2BB93B680DE2582A38F9F749CFB75422E7167`. Production capture, same-run Csc consumption and admission remain `NotRun`/`NotEstablished` pending ADR-0028 decisions.

**Independent isolated recheck · SDK `11.0.101`:** locked restore, Release build and runner again exited `0/0/0`; build reported zero warnings and zero errors. The runner again confirmed 40 refusal mutations and refusal of the duplicate AnalyzerConfig operand. Source SHA-256 remains `51C2B34B39DAF79D88B3E89429FD7ADD2D607E0283C05582EC5918089A2C68D3`; isolated runner DLL SHA-256 is `97AB481D9949283FB3CB20602B34DDD2A3978FD251BB153E88B9AFECA9A94C29`.

~~~powershell
dotnet restore HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj --locked-mode --artifacts-path C:\Users\Yuriy\Desktop\CircuitWeave-main\TempEnv\hb-reader-r20\artifacts -v:q
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-restore --artifacts-path C:\Users\Yuriy\Desktop\CircuitWeave-main\TempEnv\hb-reader-r20\artifacts -v:q -clp:ErrorsOnly
dotnet run --project HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-build --no-restore --artifacts-path C:\Users\Yuriy\Desktop\CircuitWeave-main\TempEnv\hb-reader-r20\artifacts
~~~

This remains a reader-only fixture result. It does not establish a production capture host, fresh-run binding or Csc consumption; those remain `NotRun`/`NotEstablished` pending ADR-0028 decisions.

## Duplicate AnalyzerConfig operand without duplicate row · 2026-12-14

An additional reader-only mutation duplicates the `/analyzerconfig:` operand in both the retained response file and expanded argv, refreshes the artifact/argv/Csc-capture pins, and retains only one consistent analyzer-config input row. The reader refuses because operand count and compiler-input rows differ. This is separate from the preceding duplicate-row/path case and does not change request wire, writer, or admission.

On SDK `11.0.101`, the scoped locked restore, Release build and runner exited `0/0/0`; build reported zero warnings/errors and the runner now reports 41 refusal mutations. The changed reader test source SHA-256 is `086B9C9F76B697E30428D28E122B42C0172318679AFA87A79A27767D3F4E265C`. Production capture, fresh-run binding and same-run Csc consumption remain `NotRun`/`NotEstablished` pending ADR-0028 owner decisions.

## Evaluated request-contract graph · 2026-12-14

On HB HEAD `ceae5e6b586197fd67961b5463e8a6cdbf75ef45`, a read-only MSBuild evaluation of `Tests/CoreHlsRequestV2.ContractTests.csproj` with `EnableBridgeHwirLegacyFixtures=false` reports `TargetFramework=net11.0`, `EnableDefaultCompileItems=false`, four explicit Compile inputs (`CoreCSharpHlsRequestV2.cs`, `CoreHlsSdkProjectCaptureAdapterV1.cs`, the contract tests, and `CoreHlsRequestTestHost.cs`), and zero `ProjectReference` or `PackageReference` items:

```powershell
dotnet msbuild Tests/CoreHlsRequestV2.ContractTests.csproj -nologo -getItem:ProjectReference,PackageReference,Compile -getProperty:TargetFramework,EnableDefaultCompileItems,EnableBridgeHwirLegacyFixtures -p:EnableBridgeHwirLegacyFixtures=false
```

This establishes an isolated request/adapter contract harness graph only; it is not an independent production capture host and does not establish Csc input consumption, production immutable-snapshot reuse, or production fresh-run binding. No build or source change was made for this inventory. At the time of this inventory, the HB worktree was dirty only in this status document and the NodeBuildEvidence v2 reader test `Program.cs`. ADR-0028 owner decisions remain pending, so a fresh-run binding writer/schema or production-host change is not authorized by this graph evaluation. Retry the production route after the Core Project/Evidence, Core Contracts/Trust, Universal HB Capture, Windows Host and independent-verifier decisions, then bind and verify exact inputs through the Csc child exit.

## Current universal capture entrypoint graph inventory · 2026-12-14

A read-only MSBuild evaluation on HB HEAD `ceae5e6b586197fd67961b5468e3a6cdbf75ef45` inspected the current Companion, evaluator/writer, Csc observer, retained-capture reader, and request-contract graphs. Results: `HardwareBridge.Companion.csproj` is `net11.0`/Library with default Compile items disabled, 18 Compile items, 3 ProjectReferences (Roslyn, Cil and Core outside HB), and 1 `Microsoft.CodeAnalysis.CSharp` 5.12.0 PackageReference. `HWIR/EvaluatedProjectGraph/EvaluatedProjectGraph.csproj` is `net11.0`/Exe with default Compile items enabled, 4 Compile items, 3 observer ProjectReferences and 1 `Microsoft.CodeAnalysis.Common` 5.12.0 PackageReference. `CscLaunchProbe.csproj` is an Exe with 3 explicit Compile items and no ProjectReferences or PackageReferences; `CscAnalyzerCaptureV2.csproj` is an Exe with 2 explicit Compile items and no references/packages. `Tests/CoreHlsRequestV2.ContractTests.csproj` is an Exe with 4 explicit Compile items and no references/packages.

The SDK capture adapter is included in Companion, but its source states that it does not evaluate MSBuild. `SegmentedCscCaptureV2` consumes previously captured graph and observation facts; it does not launch MSBuild or Csc. CscLaunchProbe forwards instrumented Csc launches and snapshots response/outputs diagnostically; this graph does not prove that Csc consumed the captured bytes or establish admission. CscAnalyzerCaptureV2 reads retained capture data, and CoreHlsRequestV2.ContractTests is a contract test harness. The evaluated components therefore do not form an independent production universal capture host that assembles fresh-run evidence and binds it through Csc exit. ADR-0028 remains Proposed/Pending the four owner roles and independent verifier; production writer/fresh-run binding and same-run Csc consumption remain `NotRun`/`NotEstablished`, `sdkClosureComplete=false`, and strict `CWHLS1017` remains in force.

Commands below were read-only `dotnet msbuild` evaluations from the HardwareBridge root; no restore, build or test was run for this inventory:

~~~powershell
dotnet msbuild HardwareBridge.Companion.csproj -nologo -getProperty:TargetFramework,OutputType,EnableDefaultCompileItems -getItem:Compile,ProjectReference,PackageReference
dotnet msbuild HWIR/EvaluatedProjectGraph/EvaluatedProjectGraph.csproj -nologo -getProperty:TargetFramework,OutputType,EnableDefaultCompileItems -getItem:Compile,ProjectReference,PackageReference
dotnet msbuild HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscLaunchProbe/CscLaunchProbe.csproj -nologo -getProperty:TargetFramework,OutputType,EnableDefaultCompileItems -getItem:Compile,ProjectReference,PackageReference
dotnet msbuild HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscAnalyzerCaptureV2/CscAnalyzerCaptureV2.csproj -nologo -getProperty:TargetFramework,OutputType,EnableDefaultCompileItems -getItem:Compile,ProjectReference,PackageReference
dotnet msbuild Tests/CoreHlsRequestV2.ContractTests.csproj -nologo -getProperty:TargetFramework,OutputType,EnableDefaultCompileItems -getItem:Compile,ProjectReference,PackageReference
~~~

## R13 · diagnostic immutable-snapshot/request identity binding · 2026-12-14

Added `Tests/SnapshotRequestIdentityChecks.cs` to the NodeBuildEvidenceV2 reader fixture and invoked it from the test runner. It copies snapshot bytes into immutable storage and binds the same exact synthetic snapshot to two distinct hardcoded diagnostic request IDs. Request IDs must be canonical ASCII tokens (`A-Z`, `a-z`, `0-9`, `-`, `_`, `.`), at most 128 characters; a domain-separated SHA-256 binds each token to the snapshot SHA and byte length. Mutation of the caller's original array does not alter the frozen bytes. Eight refusals cover duplicate IDs for same/different snapshots, stale expected snapshot SHA, stale request digest, substituted request identity, changed byte length, malformed UTF-16/noncanonical request identity, and a 129-character token. Marker: `sameImmutableSnapshot=true; distinctRequestIds=2; requestShaPinned=true; snapshotShaAndLengthPinned=true; maxRequestIdLength=128; refusalCases=8; admission=NotAdmitted; realCscChildExitConsumption=NotEstablished`.

This remains a fixture-only identity digest over synthetic bytes and hardcoded request IDs. It does not establish a production request format, capture writer/host, binding of a real build request to a fresh capture, exact path stability through Csc exit, actual Csc byte consumption, analyzer dependency closure, or qualification/admission. ADR-0028 remains Proposed/Pending the Core Project/Evidence, Core Contracts/Trust, Universal HB Capture, Windows Host and independent-verifier decisions; `CWHLS1017` and `sdkClosureComplete=false` remain unchanged. Production capture and same-run Csc consumption remain `NotRun`/`NotEstablished`.

The latest isolated locked restore, Release build and complete runner passed exit `0/0/0` on SDK `11.0.101`; build reported zero warnings/errors. Logs are retained under `TempEnv/request-id-bound-20261214-main/`: locked restore 163 B / SHA-256 `661ADE438B6FA49617BBFC7234920E24E01CC439051C292BC4C4F27E1E32D4D2` (exit 0); Release build 530 B / SHA-256 `3AEFB6A8C72CC900F9162187F1078E1F0A0820D7E7946EACFF566BCBE0FA44D3` (exit 0); runner 739 B / SHA-256 `76D89A00B4E416CB703AA31514217D9E1EDB68495791B901A65D1FA677609839` (exit 0). Source pins are `Tests/SnapshotRequestIdentityChecks.cs` 9,068 B / SHA-256 `0F6293CA0EF7E87C6ADC80085437B2B61868EDBE1F0C29FF57B76E3556295F58` and test `Program.cs` 31,182 B / SHA-256 `7E4767DE50BFB76EBFB328E46B1A8C022677A70164DB94DF13DE55B1734526C5`.

## R14 · synthetic capture-run/request identity binding · 2026-12-14

The test-only `SnapshotRequestIdentityChecks` binds the same immutable synthetic snapshot under two distinct synthetic `captureRunId` and `requestId` pairs. Its domain-separated digest covers both IDs, snapshot SHA-256, and byte length. The current fixture additionally serializes/deserializes a binding and verifies the round-trip preserves both IDs, digest, snapshot SHA/length and exact bytes; duplicate capture RunId refuses independently of request identity. It checks stale run/request digests, cross-run relabeling, snapshot mutation and malformed IDs. Current runner marker: `distinctCaptureRuns=2; distinctRequestIds=2; serializationRoundTrip=true; duplicateRunIdRefused=true; refusalCases=12`.

On SDK `11.0.101` (locked by `global.json`, `rollForward=disable`), the NodeBuildEvidenceV2 test project locked restore, Release build and complete runner passed exit `0/0/0`; the build had zero warnings/errors. The runner also passed the shared positive fixtures and all 41 reader refusal mutations. The current helper source is 12,002 B / SHA-256 `255C97AB39820699EC7C931FD970AA87E7E3403A8CA38B185BA4F599C4A01EF0`; runner DLL is 57,344 B / `529EA44D5C63175D769DAF41BA86B6F84B3DCF0457B487055ABE59BAB1735E25`. Commands:

~~~powershell
dotnet restore HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj --locked-mode
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-restore
dotnet run --project HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-build --no-restore
~~~

This remains a synthetic `DiagnosticOnly/NotAdmitted` check. It changes no production wire, schema, writer or host; it does not bind a real build request or prove Csc consumption. ADR-0028 remains Proposed/Pending the four owner roles and independent verifier. Production capture host and same-run Csc consumption remain `NotRun`/`NotEstablished`; `CWHLS1017` and `sdkClosureComplete=false` remain unchanged.

## R15 · disposable direct-Csc analyzer-config consumption witness · 2026-12-14

The isolated [`TempEnv/r40-csc-analyzerconfig-consumption-probe`](../../../../../HWEnv/TempEnv/HardwareBridge/legacy/20261216/project-TempEnv/r40-csc-analyzerconfig-consumption-probe/README.md) builds a small Roslyn source generator and invokes the SDK-pinned `csc.dll` directly with one exact `/analyzerconfig` response operand. The generator reads global option `cw.capture_probe_nonce`, emits it as a source constant, and a separate verifier process loads the compiled assembly and checks both the constant and `Consumer.Read()` against the unique expected nonce. This is diagnostic evidence that this disposable compiler process consumed that config value; it changes no production host, writer, API, or schema.

From the probe directory, `dotnet --version` reported `11.0.101` (the HB `global.json` pin, `rollForward=disable`) and `Run-Probe.ps1` exited `0`. Inside the script, generator restore/build and verifier build exited `0/0/0` with zero warnings/errors; direct Csc exited `0`; independent output verification exited `0`; a missing-key Csc run exited `1` with `R40AC001` on stdout; the script restored the config file after its direct wrong-SHA mutation and detected a duplicate `/analyzerconfig` with its local preflight before child launch. It compared path, length and SHA-256 before/after for 181 ordered compiler inputs plus the response file (`samePathPrePostPins=182`) and observed no differences. The valid compiler command arguments preserve `@<response-file>` as one argument.

The valid receipt pins the Csc, generator, config, source and all reference-pack inputs and records Csc exit, generated source, output assembly and independent verifier result. The evidence manifest covers 70 probe files, including response files, negative outputs, and build artifacts. Current key pins: `Run-Probe.ps1` 15,486 B / `1BD268B58B66D6247E9837A19F680D0270B8B6660DE96F50B1B60892C92D4BD2`; generator source 1,214 B / `E0E3008454B371DD9640801BDBE88602EF261D5EF5137BE7A6E44915FD282D41`; README 4,742 B / `BEF09B529580CCD0BD4CB20033BF6389EFE562C1163DF6C2371AB1459512EA62`; valid-input receipt 73,759 B / `52FAC1F6062CB0FB88C5FE9801B18564CEE2AD76006F565B6453E0D572F62877`; evidence manifest 23,436 B / `433963AE98C361B91C2FAEE62D6F76BB39711ACAA4626096C366223EB5EB298B`; output assembly 3,584 B / `50B597B071D191B08F9A52984943D1369460FD4C38CEA63A33C8B1457E68E736`.

The missing-key case is an actual compiler/generator diagnostic; wrong-SHA detection is only a direct probe-local comparison/restoration check, and duplicate-operand refusal is only probe-local preflight. Pre/post byte pins do not prove path resolution remained stable during execution or exclude mutate-and-revert; the R37 probe demonstrates that limitation. This is not a production captured project/request or production Csc launch and does not establish analyzer/runtime/SDK closure or qualification. ADR-0028 remains Proposed/Pending the Core Project/Evidence, Core Contracts/Trust, Universal HB Capture, Windows Host and independent-verifier decisions. Production capture writer/host and Csc launch remain `NotRun`; production same-run Csc consumption remains `NotEstablished`, strict `CWHLS1017` and `sdkClosureComplete=false` unchanged.

## R37 · ADR-0028 disposable child-lifetime path-stability probe · 2026-12-14

The isolated Windows probe in [`TempEnv/r37-adr28-stability-probe/README.md`](../../../../../HWEnv/TempEnv/HardwareBridge/legacy/20261216/project-TempEnv/r37-adr28-stability-probe/README.md) demonstrates why a held file handle and matching pre/post path hashes do not by themselves prove that repeated opens resolve to stable bytes. This changes no HardwareBridge production code and is strictly `DiagnosticOnly/NotAdmitted`.

On Windows `10.0.26300.0` with SDK `11.0.101`, isolated restore, Release build and the normal run exited `0/0/0`; the build had zero warnings/errors and the normal runner reported four PASS checks. The simulated junction-retarget-failure scenario exited `0`; its path-retarget assertion was SKIP by design and it verified cancellation with `childCancelExitCode=2`. The child cleanup path sends cancellation, closes stdin, waits up to 20 seconds, and kills/waits on timeout; the normal junction scenario observes the child exit code `0`.

The child stayed alive while its parent retargeted a directory junction. It held a handle to target A with SHA-256 `83ecc8800e2c50bc9bacd3a5651f635eaa6ce78c503763dafd1306e04d509fd8`; after retarget, the child reopened the same normalized path and read target B with SHA-256 `cac3f780b114fecd6b439f493b7cd21f3589a239d55100ba860beab0b31c9e43`. Thus the probe observed path resolution A→B while the child remained alive and its original handle stayed on A. In the separate permissive-writer case, the path's before/after SHA was the same (`8776badb98b30f63a2db4e10050e67068bc4886d649b54676adb2b4f64f79246`) although the child observed intermediate bytes (`a759dc7e94d8baee6337b7264f997404b0b33ab5047aa1852bcb12e5e7e1b10b`). A strict `FileShare.Read` open refused both a pre-existing writer and a later writer with `IOException`.

Exact reproduction commands (run from the probe directory):

```powershell
$probe = (Get-Location).Path
$artifacts = Join-Path $probe 'artifacts'
dotnet restore "$probe\r37-adr28-stability-probe.csproj" "-p:ArtifactsPath=$artifacts"
dotnet build "$probe\r37-adr28-stability-probe.csproj" -c Release --no-restore "-p:ArtifactsPath=$artifacts"
dotnet run --project "$probe\r37-adr28-stability-probe.csproj" -c Release --no-build --no-restore "-p:ArtifactsPath=$artifacts"
dotnet run --project "$probe\r37-adr28-stability-probe.csproj" -c Release --no-build --no-restore "-p:ArtifactsPath=$artifacts" -- --simulate-junction-retarget-failure
```

Final post-hardening pins, matching the linked README: README 4,724 B / SHA-256 `BC902966CDE9D6AF5E90AEDD6021024B91A58EDDB83A6662F5BE63AABD7992E1`; `Program.cs` 17,890 B / `D497CAE1E7303D4569BF80825C09BD6ED8317F023B989642C5C591097366BE98`; restore 163 B / `661ADE438B6FA49617BBFC7234920E24E01CC439051C292BC4F27E1E32D4D2`; build 375 B / `330AD9ECACBCE486DF63A1FC3F1B02AA175E7E705AD8D64F7D44979006105985`; normal run 2,702 B / `5036C6241551075AEDCF793A22BF2289899C5D0FBCABC79635ADB88F5DF671FE`; simulated-skip run 1,918 B / `2B26496E03D0318264AC810E219B927F7BC5F7F562E1BA23B99A12FB1DECF69D`; Release DLL 38,912 B / `DB6CC427BD11859F5D16D23220FD2F5DEA53E1063D41AAACD9E8E1229155D4FF`.

This diagnostic does not establish a sufficient path/byte stability mechanism for an actual compiler. The child uses permissive `FileShare.ReadWrite`; no Csc was launched, no analyzer-config operands were captured, and actual Csc byte consumption remains `NotEstablished`. Production capture writer/host and actual Csc launch remain `NotRun`. ADR-0028 owner approval is pending from Core Project/Evidence, Core Contracts/Trust, Universal HardwareBridge Capture, Windows Host and the independent verifier. The required proof that exact operand resolution and bytes remain stable through a real Csc child exit, plus independent reader and consumption evidence, remains outstanding. `CWHLS1017` and `sdkClosureComplete=false` remain unchanged.

Final locked-mode receipts under `TempEnv/fresh-run-binding-r2-locked-20261214/`: restore 540 B / SHA-256 `5FD3357FF9DB1DC6F3D74F32B6497F656AC2E11C1003F8E8706B39FB75016EB8`; build 530 B / `1F2AE76DDAF0E8AE623F65F713A0114D454DB66D8DDAE15B69EC4FEE09CF2E60`; runner 771 B / `9827BC93355BF2DC823AB47B88D9D0441EAB0CDE25C4B77A6C19179A170FB851`. Test source `SnapshotRequestIdentityChecks.cs` is 10,566 B / SHA-256 `AA4B61714CAD62203806B2DFF562EE545402A9EB277AC13C39F521FBF07E0747`; `Program.cs` is 31,182 B / `7E4767DE50BFB76EBFB328E46B1A8C022677A70164DB94DF13DE55B1734526C5`.

This remains a synthetic, in-process fixture (`DiagnosticOnly/NotAdmitted`). The run IDs and request IDs are test strings; the fixture does not capture an actual build, bind real project/node/Csc invocation inputs, prove path or byte stability through child exit, or observe Csc consumption. ADR-0028 owner review remains pending; production host/writer and same-run Csc consumption remain `NotRun`/`NotEstablished`, and strict `CWHLS1017` is unchanged.

~~~powershell
dotnet restore HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj --locked-mode
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-restore
dotnet run --project HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-build --no-restore
~~~

## R16 · current universal-capture graph recheck · 2026-12-14

At HardwareBridge HEAD `46c816984de3161f35cf8a5cfd95f104c7706d25`, SDK `11.0.101`, `powershell -NoProfile -ExecutionPolicy Bypass -File Tools\VerifyUniversalCaptureGraph.ps1 -OutputDirectory TempEnv\r41-current-universal-capture-graph` exited `0`; assertion passed for four evaluated MSBuild entrypoint graphs. The report is 10,887 B / SHA-256 `11e65d8e4fbcd58e6507fe8a599f61cbfcb53b50b405434d06fdcb0327f2503b`.

`independentUniversalCaptureHost=Absent` is scoped to those four graphs only. This recheck does not establish production file capture, fresh-run binding, or Csc consumption. ADR-0028 owner review remains pending; production writer/host is `NotRun`, real Csc consumption is `NotEstablished`, M0-Q remains `Blocked`, and qualification remains `NotEstablished`.

## R17 · independent disposable evidence-manifest verifier · 2026-12-14

Added `TempEnv/r40-csc-analyzerconfig-consumption-probe/Verify-Probe.ps1` to independently verify the retained R40 disposable package. It rejects a package root that is itself a reparse point, enforces package-root containment, rejects descendant reparse points and duplicate normalized paths, verifies each of the 70 listed files by length and SHA-256, rejects missing/unmanifested files, and checks the manifest's declared `DiagnosticOnly/NotAdmitted` classification and `terminalExitCode=0`. From the probe folder, `powershell -NoProfile -ExecutionPolicy Bypass -File .\Verify-Probe.ps1` exited `0`: `files=70; mismatches=0`.

The disposable-copy self-test command `powershell -NoProfile -ExecutionPolicy Bypass -File TempEnv/r40-evidence-manifest-verifier-selftest/Test-VerifyProbe.ps1` exited `0`. The baseline copy exited `0`; SHA mutation, duplicate path, path traversal, missing-file, unmanifested-file and root-junction cases each exited `1`. Junction creation was available and the root reparse refusal was exercised. The self-test reports `negativeCases=6; retainedPackageMutated=false`; mutations occurred only in disposable copies.

Pins: verifier 5,390 B / SHA-256 `99ffc4695f57fadbc205a12d0b57013d2c3057456ec113350e0d9988416ce88b`; self-test 6,306 B / SHA-256 `95490ba3ab22ea87a295e763f0583a7ec4d7c3ed00c0fef05ad7e7c8cf52989e`; verified evidence manifest 23,436 B / SHA-256 `433963ae98c361b91c2faee62d6f76bb39711acaa4626096c366223eb5eb298b`.

This verifies retained-package integrity only. Duplicate JSON property names and concurrent replacement during verification are not checked; no Csc input capture, production request binding, path/byte stability through child exit, toolchain closure, or qualification evidence is added. ADR-0028 and all production states above remain unchanged.

## R18 · fresh current-head reader and capture-graph replay · 2026-12-14

At HardwareBridge HEAD `46c816984de3161f35cf8a5cfd95f104c7706d25`, SDK `11.0.101` (`global.json` disables roll-forward), the locked NodeBuildEvidenceV2 reader gate passed in an isolated short artifact root. Restore/build/full runner exited `0/0/0`, build had zero warnings/errors; the fixture reported 41 reader refusal mutations and 12 synthetic snapshot/request identity refusal cases. It includes a duplicate `/analyzerconfig` response/argv operand while retaining one corresponding input row and refuses on count mismatch. Captured receipts are under `TempEnv/agent-nodebuild-r45-gate-20261214/`: restore 540 B / SHA-256 `5B745B5A883BC86F93EDF27449D78877279CC7D3CBE49889E32E2C5D07F1EBBE`, build 438 B / `818E6D37A48810D5EFC42FDD8E34DDCD24CCB33083F7FFC7BD7DB00B2C434070`, runner 828 B / `31956B1D142D2599B051F718FC064BC2B45C272B9293971961B513DAA086917C`. Reader result remains `DiagnosticOnly/NotAdmitted`.

A fresh scoped replay of `Tools\VerifyUniversalCaptureGraph.ps1 -OutputDirectory TempEnv\r46-universal-capture-graph` exited `0` for four evaluated MSBuild entrypoint graphs. The report is 10,887 B / SHA-256 `55d58f225a2d5afd0c27f0536c0c7d60f1e6008d227cbb4b5c5c4edb74acf8fd` and records `independentUniversalCaptureHost=Absent`.

These are reader and graph-contract checks only. They do not establish a production writer/host, snapshot reuse in a real build, fresh-run binding, path/byte stability through Csc exit or actual Csc consumption. ADR-0028 owner decisions and the independent verifier's acceptance remain prerequisites. Production writer/host is `NotRun`, real Csc consumption `NotEstablished`, M0-Q `Blocked`, qualification `NotEstablished`; strict `CWHLS1017` and `sdkClosureComplete=false` remain unchanged.

## R19 · current universal-capture graph evaluation inventory · 2026-12-14

At current HardwareBridge HEAD `b1de8d263fe04317cff838e123f5f05a30863595` (commit `324234`), clean worktree before this append-only status entry, SDK `11.0.101` with `rollForward=disable`, six independent read-only MSBuild graph evaluations passed. Exact command form for each project was `dotnet msbuild <project> -nologo -getProperty:TargetFramework,OutputType,EnableDefaultCompileItems -getItem:Compile,ProjectReference,PackageReference`; all six exit codes were `0`. Captured raw command outputs are retained under `TempEnv/r52-universal-capture-graph/`:

| # | Project | TFM / output | Compile / project refs / package refs | Log bytes / SHA-256 |
|---|---|---|---|---|
| 1 | `HardwareBridge.Companion.csproj` | `net11.0` / Library | 18 / 3 / 1 | 25,411 / `C5029AA5F0D583349D1B1793D3B28653E1A15E988847549112B2984999F66D21` |
| 2 | `HWIR/EvaluatedProjectGraph/EvaluatedProjectGraph.csproj` | `net11.0` / Exe | 4 / 3 / 1 | 9,333 / `B8E81EDB604BD9A3556438E8C3A56AFAE01D435073128F58EE406F9FC77B92A5` |
| 3 | `HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscLaunchProbe/CscLaunchProbe.csproj` | `net11.0` / Exe | 3 / 0 / 0 | 3,835 / `1B7FE0237EA30EBB9715481E097C5A91F51629E6F42EA1305093E7A615CE40BB` |
| 4 | `HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscAnalyzerCaptureV2/CscAnalyzerCaptureV2.csproj` | `net11.0` / Exe | 2 / 0 / 0 | 2,679 / `F4E0934DE58858D67E36375A8F4D3AB844A4944A17A298768FCECD935256B621` |
| 5 | `HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj` | `net11.0` / Exe | 2 / 1 / 0 | 3,827 / `5D9CEF61A226492DED9335C57097A10EDAB3CF236BABB2A3732A0038DC1FD28E` |
| 6 | `Tests/CoreHlsRequestV2.ContractTests.csproj` | `net11.0` / Exe | 4 / 0 / 0 | 4,610 / `282D4167A10BFBCCFCF9E099C77FBAF7912318581CFAC079A251F888606015E2` |

The evaluations confirm a graph split candidate, not an available production host. `EvaluatedProjectGraph` has orchestration-related references but still references three observer projects and Roslyn; `CscLaunchProbe` observes launch/response and generated outputs but does not itself capture analyzer-config bytes; `CscAnalyzerCaptureV2` handles retained capture rather than fresh launch; the two standalone test graphs remain harnesses. The most plausible separate host boundary remains a new standalone executable under `HWIR/EvaluatedProjectGraph`, outside Companion and strict default routes, after explicit review. These reads do not establish a file writer, exact path/byte stability through Csc exit, production request binding, actual Csc consumption, or admission. No production code was changed. ADR-0028 remains Proposed/Pending; production writer/host `NotRun`, real production Csc consumption `NotEstablished`, strict `CWHLS1017` and `sdkClosureComplete=false` remain unchanged; M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. See [R19 receipt](STATUS-recheck-2026-12-14-r19-universal-capture-graph-evaluation.md).

## R20 · current NodeBuildEvidenceV2 reader/identity gate · 2026-12-14

At the same HardwareBridge HEAD `b1de8d263fe04317cff838e123f5f05a30863595`, the locked NodeBuildEvidenceV2 reader project restore, Release build and complete runner passed `0/0/0`; the runner exercised 41 reader refusals and 12 synthetic snapshot/request identity refusals. The first artifact root hit Windows `MAX_PATH` on build; retry under short `subst X:` succeeded without source or lockfile changes. This is reader/fixture evidence, not a production writer or fresh capture; actual production Csc child-exit consumption and full compiler closure remain `NotEstablished`. ADR-0028 remains Proposed/Pending, production writer/host `NotRun`, strict `CWHLS1017` and `sdkClosureComplete=false`, M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, qualification `NotEstablished`. See [R20 receipt](STATUS-recheck-2026-12-14-r20-nodebuild-evidence-reader.md).

## R20 · current NodeBuildEvidenceV2 reader/identity gate · 2026-12-14

At HEAD `b1de8d263fe04317cff838e123f5f05a30863595`, SDK `11.0.101`, a current locked restore, Release build and complete reader/identity runner passed `0/0/0` using a short `subst X:` artifacts path. The first long output-path attempt failed `MSB3021` at MAX_PATH; the retry changed only the artifact root. Both tracked lockfiles retained their exact length and SHA-256. The runner passed one/two/relative analyzer-config fixture positives, 41 reader refusals and 12 synthetic snapshot/request identity refusals. It remains `DiagnosticOnly/NotAdmitted`; actual production Csc child-exit consumption and dependency closure remain `NotEstablished`. No production host, writer, or admission code changed. See [R20 receipt](STATUS-recheck-2026-12-14-r20-nodebuild-evidence-reader.md).

## Fresh Csc launch and target-input recheck · 2026-12-15

Under SDK `11.0.101`, the independent `CSharpCapture` Release build and `CscLaunchProbe`, `FixtureCsc`, and probe-test Release builds passed. The synthetic Csc harness passed exact same-run target-input inventory/byte snapshot and a pre-launch run-binding mismatch refusal. It does not mutate an already formed Csc log/receipt and does not invoke `CoreHlsCaptureEngineV1` request binding. Production universal capture and actual captured-input Csc consumption remain `NotEstablished`; no qualification promotion follows. Detailed commands and outcome are linked from the [R32 Core/HB receipt](../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-15-r32-typed-state-capture.md).

## Fresh-run binding recheck · 2026-12-15

With SDK 11.0.101, dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode -v:q, Release build with --no-restore, and the complete runner all exited 0 (build: zero warnings/errors). The test project references the production HardwareBridge.CSharpCapture assembly. Synthetic evidence exercised positive CoreHlsCaptureEngineV1 response binding, response-byte recheck, and refusal mutations for run/build/node/PID, changed response bytes, and receipt SHA. A repeat run reused the immutable snapshot SHA while binding a distinct request/run identity and binding digest. This establishes synthetic engine/binding behavior only: production universal capture and actual Csc consumption remain NotEstablished; production host/writer NotRun. See Core [R53 receipt](../../../../CircuitWeave-main/docs/current/STATUS-recheck-2026-12-15-r53-select-def-use.md).




## R40 · NodeBuildEvidenceV2 reader/refusal recheck · 2026-12-15

Locked restore, Release build and complete runner for NodeBuildEvidenceV2.Tests passed (exit 0, 0 warnings/errors). The shared fixtures passed single/two/relative analyzerconfig positive cases and 41 refusals; duplicate operand cases refuse, and response path/order/retained-byte pins remain checked. Adjacent identity fixture passed 12 refusals and two distinct run/request bindings. Reader/fixture evidence only: CscInputConsumption=NotEstablished, production writer/host NotRun, admission NotAdmitted, M0-Q Blocked, M6-Q/M8-Q NotRun. ADR-0028 owner review and approved through-exit path/byte stability remain prerequisites. See [R40 receipt](STATUS-recheck-2026-12-15-r40-nodebuild-v2-reader.md).


## R41 · Core/HB NodeBuildEvidenceV2 shared-fixture parity · 2026-12-15

Core's paired reader test passed against the common fixture corpus on SDK 11.0.101 (/0/0); the shared three positive analyzerconfig fixture shapes and 38 shared refusal matrix cases passed, plus its duplicate response-operand refusal. This corresponds to the shared corpus also exercised by HB R40 (HB reports 41 total local+shared refusal mutations). Core build had 3,429 warnings and 0 errors. This verifies reader acceptance/refusal parity for shared fixture cases, not byte-identical result serialization or production capture. Csc consumption NotEstablished, admission NotAdmitted, writer/host NotRun, M0-Q Blocked, M6-Q/M8-Q NotRun; ADR-0028 owner review and through-exit stability remain prerequisites. See [R41 receipt](STATUS-recheck-2026-12-15-r41-nodebuild-v2-reader-parity.md).


## Current default runner limitation

On HardwareBridge HEAD `539766ff5d37e1dfe6291208fc929c2013f5d01a`, SDK `11.0.101`, focused `--capture-contracts` passed, but the default runner exited 1 when `BridgeV2OwnedWorkspaceTests.Run` attempted `File.CreateSymbolicLink` (Windows denied privilege). The output before that failure includes packed contracts, request validations, capture binding, two diagnostic Csc runs and replay/cancel mutations. Full-gate acceptance awaits a Windows host with symlink privilege or a supported Linux runner. Csc consumption remains `NotEstablished`, admission `NotAdmitted`.

### R45 follow-up · locked test restore and full runner

The reported missing `CoreHlsCaptureEngineV1` / `CSharpCapture` test symbols were traced to the test dependency lock, not a missing project reference: the test csproj already references the production capture project and includes the helper sources. Added the missing `Microsoft.CodeAnalysis` 5.12.0 dependency graph to `Tests/packages.lock.json`; current Windows locked restore, Release build (0 warnings/errors), and `--capture-contracts` all pass. The full default runner passes on an isolated WSL copy of the exact current capture/test sources with verified SDK 11.0.101 (`0/0/0` restore/build/runner); receipts and hashes: [R45 cross-host receipt](STATUS-recheck-2026-12-16-r45-packed-contract.md). The Linux run cannot invoke the Windows Csc fixture; the Windows focused capture gate did invoke it twice. Production Csc consumption stays `NotEstablished` and production admission `NotAdmitted`.

At current HardwareBridge HEAD 539766ff5d37e1dfe6291208fc929c2013f5d01a, rechecked the reported CS0246/CS0234 symbols: Tests/HardwareBridge.V2.ContractTests.csproj contains the production HardwareBridge.CSharpCapture.csproj ProjectReference and explicitly compiles both CoreHlsRealCscCaptureChecks.cs and CoreHlsCaptureProjectGraphChecks.cs. dotnet build Tests/HardwareBridge.V2.ContractTests.csproj -c Release --no-restore -p:EnableSourceLink=false exited 0 with 0 warnings/errors. The IDE errors were not reproducible; no link change was warranted. This confirms compilation only, not the capture runtime gate or production Csc consumption.

### Temporary evidence migration · 2026-12-16

Moved only this goal's R44/R45 temporary evidence folders from the repository-local TempEnv into C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/TempEnv/HardwareBridge/20261216/: r44-contract-recheck-20261216 (6 files, 2,533 B), r44-packed-contract-20261216 (6 files, 2,614 B), and r45-linux-full-run-20261216 (10 files, 3,867 B). Per-file relative paths, lengths, and SHA-256 values matched before/after; machine-readable inventory is migration-manifest.json (22 files, 9,014 B total before the manifest). Historical probe sources and older receipt folders remain in repository TempEnv so existing historical links continue to resolve. New evidence from this goal should use the external HWEnv path. The reported Git launch dialog was Windows error code 0xc0000017; process inspection observed 24 idle MSBuild processes, 44 conhost processes, and 29.71 GiB aggregate working set. dotnet build-server shutdown exited 0 but left those Visual Studio MSBuild nodes alive; their ownership is unclear, so they were not terminated.

### CW-AUD-51 · packed v3 cross-project route · 2026-12-16

The production HardwareBridge request writer CoreCSharpHlsRequestV2 generated the canonical packed v3 request consumed by the Core producer. The corrected Core candidate publication includes the canonical, snapshot/companion-pinned RTL location map with status Unmapped; the production Studio request reader and UIv2 workspace loader accepted the candidate. A disposable manifest omission was refused by the UIv2 reader with the required design-index v3 map diagnostic. This verifies the request writer/reader compatibility and candidate loader only; Csc input consumption remains NotEstablished, producer admission NotAdmitted, RTL NotRun, Source→RTL Unmapped. See the [Core route receipt](../../../../../../CircuitWeave-main/docs/current/PACKED-V3-PUBLICATION-RECHECK-2026-12-16.md) and external run evidence at C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/TempEnv/HardwareBridge/20261216/cross-project-v3/.





## Current local source-only revalidation · 2026-12-16

The actual local refs read from each repository's `.git/HEAD` are Core `47318e63d10159f68a7377d743fc4738d4d1f330`, HardwareBridge `94d09e7189dc17814e17c8512171325a4aee7f19`, and Studio `c942e290ffbb4cf3874916c5e5f86a2cc5cdd490`; each `global.json` pins SDK `11.0.101` with roll-forward disabled. Git/.NET status commands and the current runner cannot start: `Process.Start` returns “insufficient system resources” before command execution. Runtime status for current refs is therefore `NotRun`.

CW-AUD-55 recheck: `CoreHlsSdkProjectCaptureAdapterV1.ValidatePackedTransition` keeps `(!objectState && root.ReturnType != "System.Void")` scoped to v1/v2. v3 non-void results pass that gate only with a valid `returnPort`; void with a port is refused, and `root.GenericArity != 0` is still refused. Current worktree adapter SHA-256 is `56259514C0AEB4858FD4E8CBEFCBA1F3FF036E43803D0B853210DE569F376FF5`; focused test worktree SHA-256 is `D74BB34EA4AC0741F90391DA13BDE5B1FA71FD9ABAB3E46CBA2AB23CA70F6E79`. These hashes replace stale local STATUS pins; they are source identity only, not a run receipt. This contradicts the external audit hypothesis that the return check is unconditional. The prior R45 PASS receipt is pinned to older ref `539766ff5d37e1dfe6291208fc929c2013f5d01a`; it does not prove a runner pass at this local ref.

TempEnv state: `HardwareBridge/TempEnv` is absent; the external `C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/TempEnv/HardwareBridge` contains 10,259 files / 971,278,679 bytes. Root `.gitignore` excludes `/HWEnv/` and `/TempEnv/`, and specifically excludes the former project TempEnv plus nested `.dotnet`/`.nuget` caches. The current raw HB index is v2, 1,555 entries, SHA-1 checksum `C058115B7D4EA7B19C23E30394611CA4F5A5059D` valid; no indexed path matched `HardwareBridge/TempEnv`, `.dotnet`, or `.nuget`. `git status`/`check-ignore` remain unverified because Git cannot start.

The host currently reports about 32.42 GiB aggregate process private memory; this supports resource pressure but does not establish a precise system commit limit or prove TempEnv caused the Git dialog. No unrelated console or MSBuild process was terminated.

## Current T04 source revalidation · 2026-12-16

At local HardwareBridge ref `94d09e7189dc17814e17c8512171325a4aee7f19`, the source and fixture checks cover fresh run identity, immutable snapshot/request binding, response SHA/length, lease creation/release, cancellation, replay/refusal, PID/creation-time binding, and held compiler-input handles through child exit. Current full restore/build/runner is `NotRun`; historical R45 receipts refer to `539766ff5d37e1dfe6291208fc929c2013f5d01a`. Held handles are not proof that Csc consumed the bytes: `CscInputConsumption=NotEstablished`. See the current T04 entry in Core [TEST_TODO](../../../../../../CircuitWeave-main/docs/TEST_TODO.md).

### Additional HardwareBridge root-TempEnv relocation · 2026-12-16

A scoped review found additional unambiguous HardwareBridge run evidence in the repository-root `HybridCPU Compilers/TempEnv`, distinct from the already absent project `HardwareBridge/TempEnv`. Moved 913 `hb-*`, `csc-*`, `HostIsolation`, and runtime-artifact admission evidence files (128,527,084 bytes), plus the 132,459,489-byte `csr-build.log` whose first command invokes this repository's `Tests/CsrStorageEvent/CsrStorageEvent.Runner.csproj`. Total: 914 files / 260,986,573 bytes. Every copied/moved source file length and SHA-256 was checked; manifest is `C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/TempEnv/HardwareBridge/legacy/root-TempEnv-20261216/migration-manifest.json`. The historical `HISTORICAL_STATUS_2026-12-14.md` link to the moved `hb-nodebuild-v2-analyzerconfig-r2/run.log` was updated to the external location. The active `Tests/PrototypeLinuxRtlCandidateReceiptV2/README.md` build/output and `obj` paths now target external `HWEnv` instead of project TempEnv.

Unrelated root-TempEnv material remains in place: 458 files / 69,008,910 bytes across old `doom-*`, `event*`, `modernize*`, ISE `secure-stageb-build.log`, mixed ISE/compiler regression logs and docs review. No classification or ownership change was inferred for those items. External HardwareBridge HWEnv inventory after relocation is 11,174 files / 1,232,497,982 bytes. Git status/check-ignore and test execution are still unavailable because Git/.NET process startup fails under host resource pressure.

### Relocation verification and Git launch retest · 2026-12-16

Rehashed all 914 files listed in `legacy/root-TempEnv-20261216/migration-manifest.json`: 260,986,573 verified bytes, zero missing files, length mismatches, or SHA-256 mismatches. Manifest itself: 232,730 bytes / SHA-256 `B369653C928DEAFEC37C22A03CBEE6F0717554DE5683E64613301AFD353F4729`. After relocating the HB root `TempEnv` evidence, both packaged `git.exe --version` and `dotnet.exe --version` still fail before process execution with Windows “insufficient system resources”; current snapshot was 289 processes, 33.82 GiB aggregate private memory, 20 `conhost`, 0 `MSBuild`. The move did not resolve process creation. This does not attribute the failure to files or prove exact commit/pagefile exhaustion. No unrelated console or Visual Studio process was terminated. `.gitignore` contents and raw index are consistent with external storage, but `git status` and `git check-ignore` remain unverified.

Windows memory snapshot after relocation, read via `GlobalMemoryStatusEx`: memory load 95%; physical RAM 31.92 GiB total / 1.49 GiB available; pagefile/commit 65.92 GiB total / 27.29 GiB available. This supports low physical-memory headroom, but not exhausted pagefile/commit. Exact cause of `0xC0000017` / `0x80070008` remains `NotEstablished`.

### Default HardwareBridge build outputs moved outside checkout · 2026-12-16

Updated `Directory.Build.props` so the default `ArtifactsPath` resolves to `C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/Artifacts/HardwareBridge/BuildCache`; explicit caller `ArtifactsPath` still takes precedence. Removed local-checkout `.artifacts` defaults: `BaseIntermediateOutputPath` and `OutputPath` now derive directly from `ArtifactsPath` under `obj/<Project>` and `bin/<Project>`. XML parse and resolved path containment were checked without launching MSBuild. The open Visual Studio instance immediately started 12 design-time MSBuild nodes and created 178 files / 7,278,979 bytes at the new external path, demonstrating that new outputs are being directed to HWEnv. The pre-existing in-checkout `.artifacts` cache is 4,751 files / 1,089,367,646 bytes; it remains in place until these IDE-owned design-time nodes finish, to avoid moving files beneath the open solution. No test/build gate was invoked by this recheck. This old duplicate cache is a pending cleanup; all new default outputs route externally.

At the last read-only memory snapshot while those 12 nodes were live, free physical RAM was 0.91 GiB and available pagefile/commit 25.99 GiB. Git/.NET launch remains `Blocked` before process execution; no IDE or MSBuild process was terminated.

### Process-start failure follow-up · 2026-12-16

A read-only Windows event-log check found repeated Application Popup event 26 failures for `rg.exe` with `0xC0000017`, in addition to the prior Git/.NET launch failures. `Get-Counter` also failed loading `pdh.dll` with `0x80070008`, and CIM could not initialize its native methods. This shows the failure is broader than Git and consistent with host process/image allocation pressure; the exact exhausted resource remains `NotEstablished`. No process was terminated. `.gitignore` now also excludes the former in-checkout `HardwareBridge/.artifacts` cache; the existing TempEnv `.dotnet` and `.nuget` exclusions remain. Git `check-ignore` is still `NotRun` because Git cannot launch.
### Hung Codex search process cleanup · 2026-12-16

A read-only process-tree check found 19 stale `rg.exe` processes from the Codex WindowsApps package (start times 17:48–18:07, zero CPU, each below 1 MB private memory, all parent PIDs absent) and their matching visible `rg.exe - Ошибка приложения` dialogs. Stopped only those 19 orphaned search processes and closed the 19 queued matching error dialogs; no Visual Studio, MSBuild, `cmd.exe`, or other console process was stopped. `rg.exe` count is now zero, `conhost.exe` fell from 52 to 33, and no application-error dialog is visible. This clears the observed stale search-command popups but does not restore process creation: a subsequent read-only Core `git status --short` still failed at `Process.Start` with “Недостаточно ресурсов памяти”; current MSBuild count remains 12. Memory snapshot after cleanup was 96% load, 1.19 GiB available physical RAM, 26.24 GiB available commit; exact exhausted resource remains `NotEstablished`. The old `.artifacts` cache remains pending until IDE-owned MSBuild nodes exit.
### Legacy build-cache relocation completed · 2026-12-16

After all 12 Visual Studio-owned MSBuild nodes exited, moved the former in-checkout `.artifacts`, `bin`, and `obj` directories into `C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/Artifacts/HardwareBridge/LegacyBuildCache-20261216/project/`, keeping them separate from the active `BuildCache`. Migration manifest: `../LegacyBuildCache-20261216/migration-manifest.json`, SHA-256 `581FEDB8D99C8253979004AD9475E0C4A1F19C2E2B6B631F436904F16733C351`. It lists 4,804 files / 1,124,279,943 bytes with original lengths and SHA-256; post-move verification found zero missing files, length differences or hash differences. The old project `.artifacts`, `bin`, and `obj` paths are absent. No MSBuild process was active at move time. This supersedes the earlier pending-cleanup note; check active project references before treating the cleanup as fully qualified.
### Core integration dependency path after cache relocation · 2026-12-16

Updated Core `tests/CircuitWeave.PackedInterop/CircuitWeave.PackedInterop.csproj` to resolve the capture assembly from overridable `HardwareBridgeArtifactsPath`, defaulting from `HardwareBridgeRoot` to the shared external `HWEnv/Artifacts/HardwareBridge/BuildCache`. The resolved local default is the active BuildCache; its `HardwareBridge.CSharpCapture.dll` is currently absent until a fresh target build. Core project XML parses. The Core test/build gate is still `NotRun`; Git/.NET process startup continues to fail.
## HWEnv output routing follow-up · 2026-12-16

The shared PowerShell helper `HardwareBridge.HWEnvPaths.ps1` resolves the solution `HWEnv` root and provides a containment-checked `Get-CwHardwareBridgeTempPath`. The root `Directory.Build.props` defaults `ArtifactsPath` to `HWEnv/Artifacts/HardwareBridge/BuildCache`; explicit caller overrides remain supported, and `BaseIntermediateOutputPath` / `OutputPath` derive from that root. The Core `CircuitWeave.PackedInterop.csproj` capture reference now uses the same external BuildCache through overridable `HardwareBridgeArtifactsPath`.

Updated active evaluated-project-graph DLL defaults and Assist/CsrStorageEvent/LaneMaterialization/SmtLegalityGuardPlane/SmtRankTail runner/finalizer defaults to `HWEnv/Artifacts/HardwareBridge/BuildCache` or `HWEnv/TempEnv/HardwareBridge`, preserving explicit overrides. `Finalize-SmtRankTailV15.ps1` now uses the common helper for its default intermediate path. Parsed all 62 HardwareBridge PowerShell files in-process: zero syntax errors. That sweep caught missing commas in `Finalize-SmtRankTailV10–V14.ps1` after removing their inline defaults; restored the separators and reran the full parse successfully. The shared helper positive path and traversal refusal passed; root props and Core project XML parsed and default path calculations were checked. No build or test ran; the capture DLL is not present in the new cache yet.

The remaining local cache/evidence paths were relocated after build and PowerShell output routes had been redirected externally. A corrected raw parent Git index v2 parse (1,555 entries, record-relative padding; SHA-1 checksum valid `c058115b7d4ea7b19c23e30394611ca4f5a5059d`) found 17 tracked files under `Tests/AssistAttemptChain/.artifacts`; it found no tracked cache files under `TempEnv`, `.dotnet`, `.nuget`, `bin`, or `obj`. Moved 47 topmost directories, totaling 340 unique files / 9,265,471 bytes, preserving external copies with original lengths and SHA-256. The 17 tracked AssistAttemptChain artifacts were copied back to preserve the original worktree; they remain tracked because Git cannot start. At least one such file already differed from its index blob before this move; each restored worktree copy was checked against its pre-move SHA-256 manifest entry. Manifest: `C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/TempEnv/HardwareBridge/legacy/20261216/migration-manifest.json`, SHA-256 `F56359E43D0D6E076C1EDB37D23B15DC961EDEEBD5E0140FCE8488F2A816146B`; it records the corrected destination mapping and the 17 restored files. Only `Tests/AssistAttemptChain/.artifacts` remains locally among these directory names, preserving tracked historical artifacts; all other generated caches and TempEnv evidence moved to HWEnv. Parent `.gitignore` now also excludes nested HardwareBridge `.artifacts` directories; `git check-ignore` remains unverified. Three IDE-owned MSBuild processes were live at the last snapshot; default outputs are routed to external HWEnv. The earlier root `.artifacts`/`bin`/`obj` migration remains recorded above. Current full Git status and target execution are `NotRun` because Git/.NET process startup fails.