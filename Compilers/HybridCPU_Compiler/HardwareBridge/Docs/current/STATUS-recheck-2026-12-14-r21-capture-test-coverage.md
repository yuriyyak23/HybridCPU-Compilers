# HardwareBridge R21 — capture and fresh-run test audit

Date: 2026-12-14 (Europe/Moscow)

## Revision and verification

HardwareBridge HEAD during verification: `098da8db8b17c5f593bfac3822ffea609e2f3a9a`; SDK `11.0.101`, `rollForward=disable`. No production or test source was changed as part of this QA pass; the parent test-only change adding `CoreHlsCompilationSnapshotV1.cs` to the explicit Core request contract compilation was included in this HEAD.

- `dotnet restore CSharpCapture/HardwareBridge.CSharpCapture.csproj --locked-mode -v:minimal` — exit 0.
- `dotnet build CSharpCapture/HardwareBridge.CSharpCapture.csproj -c Release --no-restore -v:minimal` — exit 0, zero warnings/errors.
- `dotnet build HardwareBridge.Companion.csproj -c Release` — exit 0, three dependency warnings, zero errors.
- Locked restore, Release build and run of `Tests/CoreHlsRequestV2.ContractTests.csproj` — exits `0/0/0`.
- Release builds for CscLaunchProbe, FixtureCsc and its tests — exit 0, zero warnings/errors; fixture runner with its required `CW_CSC_PROBE_EXE` and `CW_CSC_FIXTURE_EXE` paths — exit 0.

The contract runner's passing marker does **not** cover the new project-capture adapter or reusable snapshot. No test source invokes `CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite`, `AdaptAndPin`, or `CoreHlsCompilationSnapshotV1.CreateRequest`. This is a material test coverage gap.

A follow-up on the same HEAD after the snapshot store appeared in the working tree reran the CSharpCapture locked restore/build, Companion Release build, and Core request contract locked restore/build/runner; all exited `0`. CSharpCapture and the contract runner had zero warnings/errors; Companion had one existing deprecation warning. The test tree also has no references to `CoreHlsSnapshotStoreV1`, `CoreHlsCaptureRunV1` or `CoreHlsCompilationRequestV1`. Thus capacity, duplicate-run refusal, lease/stale-release behavior, cancellation, and immutable snapshot reuse across requests are not tested.

## Current binding limits

The new target-input receipt binds `runId`, `nodeKey`, actual child PID, child exit code, response SHA and analyzer-root facts. Existing tests do not assert the target-input receipt's PID crosswalk to the launch record. The receipt carries no request SHA/request ID; its `cscInputCaptureSha256` remains absent. These checks do not prove that the exact request-bound bytes were consumed by Csc. CSharpCapture has no package references or `packages.lock.json`, so its successful locked-mode restore is not independent package-graph pin evidence.

This verifies test/build health only. Production request binding, complete compiler-input consumption and qualification remain `NotEstablished`; strict refusals and ADR-0028 gates remain unchanged.

## Compiler production-gate coverage

At the same repository HEAD, Release builds of `Core/HybridCPU.Compiler.Core.csproj` and `HybridCPU_Compiler.csproj` both passed with zero warnings/errors after the concurrent production-gate changes. However, the available tests have no call sites for `CompilerProductionLoweringGateEvaluator`, `PreflightBeforeProduce`, `RuntimePending`, or `HasRequiredArtifacts`; those changed gate/provider paths are build-only and behavioral coverage remains `NotEstablished`. Source review found the removed direct separation/lifecycle checks are delegated to `CompilerRuntimeBridge.AcceptEmissionPackage`, but positive/refusal tests are still required.
