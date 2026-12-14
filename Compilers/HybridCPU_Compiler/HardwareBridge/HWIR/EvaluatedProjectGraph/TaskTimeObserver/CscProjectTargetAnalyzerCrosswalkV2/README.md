# Csc Project/Target Analyzer Crosswalk v2 (reader-only)

This additive reader compares exact externally pinned run-manifest v7, SDK Project capture v7, Csc target-input capture v2, actual Csc input capture v1 and the existing analyzer-crosswalk observation. It validates retained target/Csc-root bytes against exact `capturedPath` length/SHA pins, then reconciles the multiset of only `BeforeCoreCompile` Analyzer entries with actual Csc roots. Earlier target phases are validated for phase order and retained byte integrity but are never flattened into that comparison. Csc analyzer rows are also checked in their recorded order.

The result is always `DiagnosticOnly` / `NotAdmitted`; dependency closure, callback observation, and accepted zero output remain `NotEstablished`. The existing crosswalk must still be `Refused` / `accepted=false`. Supplemental final-root completeness does not promote or repair that manifest status. Generator classifications are deliberately not inferred from filenames, paths, or method names. Each root is described only by its unique ProjectEvaluated content multiplicity and exact final-target/Csc content multiplicity.

## Fixture and focused test

`Tests/Fixtures/SyntheticRun.cs` constructs independent synthetic documents and retained byte images. The positive fixture has two ProjectEvaluated analyzers, ten final target Analyzer rows and ten Csc roots: two content matches and eight absent from ProjectEvaluated but matched at final target. The r9 run has 22 focused checks: the positive result, fixed diagnostic statuses/cardinalities and relation matrix; wrong manifest pins and wrong run/node; missing or mutated root images and changed target bytes; unsafe unreferenced paths; missing/duplicate final rows; duplicate JSON after repinning; reordered or missing phases after repinning; mismatched embedded per-root claims and a final-item path redirected to an earlier phase after repinning; duplicate-content ambiguity; and null external pins, document byte arrays or retained image byte arrays.

The focused command is run with SDK 11.0.101 and isolated outputs:

```powershell
$env:DOTNET_ROOT = (Resolve-Path 'C:\Program Files\dotnet').Path
dotnet run --project .\HWIR\EvaluatedProjectGraph\TaskTimeObserver\CscProjectTargetAnalyzerCrosswalkV2\Tests\CscProjectTargetAnalyzerCrosswalkV2.Tests.csproj --configuration Release -p:BaseIntermediateOutputPath=<isolated-obj> -p:BaseOutputPath=<isolated-bin>
```

Run record r6 (before final-claim path validation): `dotnet --version` returned `11.0.101`; focused run exited `0`, 19 checks, [historical log](../TempEnv/crosswalk-v2-focused-20261211-r6/test.log), 896 bytes, SHA-256 `1f63fa2a07f920753b94c74a83b894a4f58903782fb78a4639e8a34f5aff6462`.

## Actual GetHigh r3 artifact read · 2026-12-11 · DiagnosticOnly/NotAdmitted

The opt-in test command `--actual-run <absolute-run-root>` reads the pinned Core GetHigh r3 run `20261211T025937615Z-8becdbf641654bb79180ffa9bec26827`. It externally pins the run manifest at 6,379 B / SHA-256 `7a3113ac8af60de7d45f11e083c2ea4e3145f35d13e9cfe7c66e4923eb9c6163`, verifies the linked Project capture, target-input v2, actual Csc-input v1 and existing crosswalk bytes, and loads the target-phase/Csc-root images under bounded byte limits. The test rejects traversal and checks path components for existing reparse points before opening files; this is test-only path validation, not a race-free production no-follow guarantee.

On SDK `11.0.101`, the actual-run reader mode exited `0`; [log](../../../../TempEnv/crosswalk-v2-actual-gethigh-20261211-r1/actual-run.log), 262 B / SHA-256 `916E5606186D48C0EE00959D5A53F22BFEC2ED5365076B40002DF35383BF5EA0`. It observed 2 ProjectEvaluated analyzer rows, 10 final `BeforeCoreCompile` analyzer rows and 10 Csc roots. All 10 final roots joined to Csc by exact byte identity; 2 matched ProjectEvaluated contents and 8 were absent at that early phase. The [synthetic r9 run](../../../../TempEnv/crosswalk-v2-actual-gethigh-20261211-r1/synthetic.log) remains separate: 22 checks, 1,087 B / SHA-256 `06535305AE0BB74095252856922CB7F0732D8997952C90F8D1192F9D38128272`.

This mode reads immutable Core run artifacts and invokes only this diagnostic reader; it does not restore/build the project, launch Csc, write a capture, create a semantic request, run a producer/host, or admit evidence. Result remains `DiagnosticOnly/NotAdmitted`; dependency closure, callbacks and accepted zero-output remain `NotEstablished`. It does not repair or promote the outer crosswalk.

## Actual GetValue r3 artifact read · 2026-12-11 · DiagnosticOnly/NotAdmitted

The test harness also has an opt-in `--actual-getvalue-r3 <absolute-run-root>` mode pinned in source to Core run `20261211T123149282Z-98eb9a1c3b044d849bd0dabd57046b0f`. The external run-manifest pin is 6,379 B / SHA-256 `1d1ca9b9c9bb03e40e9012c9c4bcbbdf1b6969b755a6a43a661137f0c3fb16ac`; the linked same-build-invocation target-input capture is 39,019 B / `89aba03a59e69fe3eb5af3dc18de67e07ae563140984fc0275f663a51502170f`. The reader also verifies the manifest-linked SDK Project v7, actual Csc input v1 and existing crosswalk bytes, then reads bounded target-phase and Csc-root images.

On SDK `11.0.101`, isolated restore exited 0 and the actual-run command exited 0:

```powershell
dotnet restore HWIR\EvaluatedProjectGraph\TaskTimeObserver\CscProjectTargetAnalyzerCrosswalkV2\Tests\CscProjectTargetAnalyzerCrosswalkV2.Tests.csproj --artifacts-path TempEnv\crosswalk-v2-getvalue-r3-r1
dotnet run --project HWIR\EvaluatedProjectGraph\TaskTimeObserver\CscProjectTargetAnalyzerCrosswalkV2\Tests\CscProjectTargetAnalyzerCrosswalkV2.Tests.csproj --configuration Release --artifacts-path TempEnv\crosswalk-v2-getvalue-r3-r1 --no-restore -- --actual-getvalue-r3 C:\Users\Yuriy\Desktop\CircuitWeave-main\artifacts\csharp-hls\runs\20261211T123149282Z-98eb9a1c3b044d849bd0dabd57046b0f
```

The reader observed 2 ProjectEvaluated Analyzer rows, 10 final `BeforeCoreCompile` Analyzer rows and 10 Csc roots; 2 contents matched at ProjectEvaluated and 8 were absent there but matched at the final target. The [actual-run log](../../../../TempEnv/crosswalk-v2-getvalue-r3-r1/actual-getvalue-r3.log) is 263 B / SHA-256 `2529327b27db6fd1c3a5cc6a15df64db279f40503d945c259f8eae669d879f1d`. The 22-check focused synthetic matrix was rerun on the same harness (exit 0); [log](../../../../TempEnv/crosswalk-v2-getvalue-r3-r1/synthetic-22.log) is 1,087 B / `06535305ae0bb74095252856922cb7f0732d8997952c90f8d1192f9d38128272`. The [durable receipt](../../../../artifacts/csc-crosswalk/20261211-getvalue-r3-reader-only/receipt.json) is 3,691 B / SHA-256 `d84278061c2755949bec0c4f95f3801498f8ce66745913c2efec3f86ace78a55` and pins the run manifest, target capture, reader source and logs.

This remains a reader-only `DiagnosticOnly/NotAdmitted` result. It establishes a byte relation between observed final target Analyzer items and actual Csc roots for this run, not SDK/analyzer dependency closure, generator callback execution or accepted zero-output. It creates no semantic request and establishes no producer admission, canonical HWIR, RTL, publication, Studio load or Source→RTL lineage.

## Local ignored Core fixture interoperability · 2026-12-11 · DiagnosticOnly/NotAdmitted

The same opt-in `--actual-run <absolute-run-root>` mode was rerun against the locally materialized fixture `C:\Users\Yuriy\Desktop\CircuitWeave-main\schemas\fixtures\csc-target-inputs-gethigh-r3-shared-v1`, a byte-for-byte subset of GetHigh r3. The external `run-manifest.json` pin is 6,379 B / SHA-256 `7a3113ac8af60de7d45f11e083c2ea4e3145f35d13e9cfe7c66e4923eb9c6163`. The fixture pin index is 21,663 B / SHA-256 `F9C9CE4FB054FCD5E5AA51B1B2882FD4CCEFA34917234AA8FAD897E506CFB746`; it covers 96 copied files / 125,201,778 B, including 27 target-phase images, ten actual Csc roots and 49 runtime images. The source run and each copied byte were externally pinned and rehashed.

The Core reader recheck used HEAD `5488da308a2003704c88f071014eda898db3c7e2`; the current Core checkout has documentation edits relative to that HEAD. Its `.gitignore:432` excludes `/schemas/fixtures/`, and `git check-ignore -v` confirms this fixture is ignored. Thus the fixture is local evidence only, not a Core-versioned or CI-accessible shared fixture.

The focused HardwareBridge command was run from the HardwareBridge root on SDK `11.0.101` with isolated output assets under `TempEnv/shared-csc-target-fixture-hb-r1`:

```powershell
$artifacts = '<absolute-TempEnv-output-root>'
dotnet restore HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscProjectTargetAnalyzerCrosswalkV2/Tests/CscProjectTargetAnalyzerCrosswalkV2.Tests.csproj -p:ArtifactsPath=$artifacts
dotnet run --project HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscProjectTargetAnalyzerCrosswalkV2/Tests/CscProjectTargetAnalyzerCrosswalkV2.Tests.csproj --configuration Release --no-restore -p:ArtifactsPath=$artifacts -- --actual-run C:\Users\Yuriy\Desktop\CircuitWeave-main\schemas\fixtures\csc-target-inputs-gethigh-r3-shared-v1
```

The isolated restore exited 0; its [log](../../../../TempEnv/shared-csc-target-fixture-hb-r1/restore.log) is 605 B / SHA-256 `E930470373EF69E0D1F1F8FBD427793255DB34E06142C1000032716CB9EEDC72`. The HB reader command exited 0; [shared-fixture log](../../../../TempEnv/shared-csc-target-fixture-hb-r1/actual-fixture.log) is 262 B / SHA-256 `916E5606186D48C0EE00959D5A53F22BFEC2ED5365076B40002DF35383BF5EA0`. It observed 2 ProjectEvaluated rows, 10 final `BeforeCoreCompile` Analyzer rows and 10 Csc roots (2 early content matches and 8 rows absent early but matched at final target). HB reads only the 27 target-phase images and ten Csc roots (37 images); it does not read the 49 runtime images or `fixture-pins.json`. Core separately reran `resolve-target-analyzers-v3` after its commit; the `DiagnosticOnly/NotAdmitted` inventory is 4,123 B / SHA-256 `42a7e6452c455d045bca7461884a4c636fe4ed4cde8c3e87b29974bfd019015a` at `C:\Users\Yuriy\Desktop\CircuitWeave-main\artifacts\csharp-hls\capture-verifications\20261211T025937615Z-8becdbf641654bb79180ffa9bec26827\shared-fixture-core-reader-r2\target-analyzer-inventory.json`. Its current-tree [log](C:\Users\Yuriy\Desktop\CircuitWeave-main\TempEnv\shared-csc-target-fixture-core-current-5488da3-r2.log) is 1,831,894 B / SHA-256 `27FC18FF9D7647AB1C5DBAB8B8B3F5FB8A2962553D15FDA5D92740DA8D73110A`. The Core reader checked the runtime bundle separately; the existing outer crosswalk remains `Refused`.

The standalone HB synthetic matrix also passed 22 checks (exit 0; [log](../../../../TempEnv/shared-csc-target-fixture-hb-r1/synthetic.log), 1,087 B / SHA-256 `06535305AE0BB74095252856922CB7F0732D8997952C90F8D1192F9D38128272`). Both the actual and synthetic checks remain `DiagnosticOnly/NotAdmitted`; this is local reader interoperability only. **CI portability is `EvidenceUnavailable`** because no CI-accessible immutable distribution for the shared bytes is currently evidenced. The Core schema/fixture owner is not identified in current evidence; retry when that owner supplies a versioned or otherwise CI-addressable artifact with the exact pins and both CI jobs can read it, then rerun the readers. Preserve `CandidateOnly`, canonical HWIR/RTL `NotRun`, and closure/callback/accepted zero-output `NotEstablished`. Core's separate `GetValue` BIR synthetic semantic test is not part of this fixture and is not a HardwareBridge or fresh U2 capture run. These checks establish no request/mode binding, writer/host, U2 admission, or U3 publication. GetLow evidence remains separate.

## Reader boundary and r9

The reader accepts caller-supplied byte maps and validates their lexical relative paths and pinned content. Filesystem acquisition and no-follow/reparse-point checks belong to the caller; this in-memory reader cannot establish those properties. Embedded `finalAnalyzerItem.capturedPath` must resolve to a retained `BeforeCoreCompile` Analyzer row with the same exact content key. Relation output uses three classes: `MatchedAtProjectEvaluated`, `AbsentFromProjectEvaluatedButMatchedAtFinalTarget`, and `Ambiguous`. Run r8 added a repinned mutation that points an embedded final item at an earlier phase; it refused as expected (20 checks). Run r9 also rejects null byte-array values in both caller maps. SDK 11.0.101; isolated log `../../../../TempEnv/crosswalk-v2-focused-20261211-r9/run.log`, 1,087 bytes, SHA-256 `06535305AE0BB74095252856922CB7F0732D8997952C90F8D1192F9D38128272`; all 22 checks passed. No result or evidence is admitted by this test harness.

## Bounds

This reader does not establish transitive SDK dependency closure, generator callback execution, accepted zero generated output, runtime loading, source-to-RTL lineage, CWHLS1017 behavior, or any Core/Studio publication. It does not patch the outer manifest crosswalk. A missing, ambiguous, stale, inconsistent, unsafe, or unpinned input refuses the whole diagnostic read.

## Paired Core-emitted synthetic fixture · 2026-12-11

The opt-in `--shared-synthetic-v1 <fixture-root>` route consumes the exact documents and pinned bytes emitted by Core's `--emit-shared-synthetic-v1 <new-fixture-root>` mode. It verifies all index pins, then supplies only the exact byte subset referenced by this reader. The shared case passed on SDK `11.0.101`: Core v3 and HardwareBridge v2 both reported `DiagnosticOnly/NotAdmitted`, with 2 ProjectEvaluated rows, 10 final Analyzer rows, 10 Csc roots, a 2/8 relation, and refusal after a root-byte mutation. Dependency closure, callback observation, and accepted zero output remain `NotEstablished`.

The runtime anchor is a test-harness PE, not an actual SDK runtime image or SDK closure evidence. The bounded receipt is [here](../../../../../../../CircuitWeave-main/artifacts/csharp-hls/contract-verifications/20261211-shared-synthetic-u1-r2/receipt.json); mutable fixture bytes and logs remain under each repository's `TempEnv`. This does not establish producer/runtime evidence, CI portability, U2 admission, or U3 publication.
