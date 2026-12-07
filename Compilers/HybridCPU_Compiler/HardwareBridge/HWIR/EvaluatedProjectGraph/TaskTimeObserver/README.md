# HB R0: opt-in MSBuild Csc task-time observer (approved toy fixture)

Collect the project node, task arguments, response-file and generated-order observations in the same reviewed session. MSBuild task events and a logger are insufficient evidence of OS-level compiler reads. See [current status](../../../Docs/current/STATUS.md).

**Scope:** software compilation facts only, always **unqualified**. No changes to
Golden HybridCPU-v2, no hardware lowering, no native EDA, no independent proof
claim. The existing external \`hybridcpu.hardwarebridge.csc-observation/v2\`
importer remains unchanged and independently callable.

## What is actually observed

\`CscTaskLogger\` is a normal MSBuild \`ILogger\`, loaded explicitly via
\`-l:HardwareBridge.CscObservation.CscTaskLogger,<pinned-assembly>\`.
It subscribes to **live** \`TaskStarted\`, \`TaskCommandLineEventArgs\`,
and \`TaskFinished\` events, correlating their build node/project/task
identities. A missing or duplicate command event, unsuccessful task or
ambiguous project causes refusal. It records the original task command line,
not a command invented from design-time evaluation, /getItem or console text.

\`task_csc_observation.py\` accepts only two disjoint, nonlinked TEMP
directories: an immutable fixture baseline and a NEW isolated build copy.
It requires an observed Csc task that references the exact pinned SDK
\`csc.dll\`; exact ordered parsed argv is kept in the *existing* v2 schema,
including project, source, MSBuild-generated source, compiler, analyzer and
reference file pins. The existing v2 importer rehashes independently staged
bytes and performs strict option, origin and path validation. It refuses
unsupported aliases, unknown switches, duplicate paths and stale bytes.

**Unproven by a task event alone:** actual OS \`execve\` argv, compiler
process working directory, response files that may disappear before
post-build collection, source-generator completeness beyond the fixture,
and complete Golden closure. This subset REFUSES unobserved response files;
it does **not** silently expand them from late/missing bytes. The adapter
also refuses commands outside a conservative simple POSIX quoting subset
and any Csc arguments the existing v2 importer does not admit.

A task-event receipt and verified transport digest are **not** hardware
verification, not a proof of a Golden build, and not a basis for promoting
\`Observed\`/\`Candidate\` to \`Verified\`.

## Running the approved real software compilation

CI job:
\`.github/workflows/hb-r0-tasktime-csc-observer.yml\`

SDK: \`11.0.100\`. Linux Ubuntu 24.04 + Python 3.13.
The local equivalent, **only on a prepared host with that exact SDK**:

\`\`\`bash
python Compilers/HybridCPU_Compiler/HardwareBridge/HWIR/EvaluatedProjectGraph/TaskTimeObserver/run_fixture.py
\`\`\`

The script makes a new TEMP baseline copy and isolated build copy of two
toy projects. Before starting the isolated build it hashes every `.cs` file
in the disposable project copy. SDK-generated assembly/global-using source
files are disabled for this fixture so the Csc Compile list must match that
pre-run source inventory. The Generator project uses the SDK-installed
\`Microsoft.CodeAnalysis.dll\` rather than fetching an unpinned generator
package; the Consumer project references it as a source generator and
requests real emitted source files. It separately builds the logger to
TEMP, invokes the genuine SDK-managed \`dotnet build\` for both toy projects
with a live logger, pins the \`csc.dll\` SHA and \`/version\`, writes raw
stdout/stderr and exit receipts, then attempts a strict existing v2 capture.
The fixture independently reconstructs each Csc response-file read and each
source file's exact bytes from \`read\`/\`readv\` buffers belonging to that same
Csc PID. The source receipt binds the Csc PID to its OS execution receipt,
the ordered task argv, the pre-run source pins, and the per-process trace.
Missing, extra, mutated, or unobserved sources refuse. This remains an
unqualified toy observation; it is not a production or Golden result. It
also runs source/flags/generated/reference pin mutations and refuses anything
not replayable. It checks fixture baseline file hashes before and after.

## Latest local live fixture · 2026-12-07

The full two-project toy fixture passed with exit code 0 in a network-isolated
Bubblewrap run on WSL Ubuntu 24.04, using .NET SDK 11.0.100, Roslyn
5.12.0-1.26529.118, and strace 6.8 (binary SHA-256
28f957c227012de0b18d1bd7fff2d396cb693ea60ed8013be68de071e84b5001). The
two response receipts reconstructed 21,000 and 20,734 bytes; source receipts
reconstructed 136 and 810 bytes. The Consumer emitted one generator source
of 98 bytes, SHA-256 e1789737e4b9124d66487cb2f264dd9cd165e58c8c9cb03b0c0b52ad94ac32c8.
The verified v2 closure root in run-016 is
09ee87bc16fb96bb231d08bd90275ad49410c166dfae4f13a604a59a87e8b94e; 12 emitted
PE/PDB pins and source, response, generator, reference, analyzer, and PE/PDB
negative mutations completed.

The latest receipt bundle is in HardwareBridge/artifacts/r1-01-toy-20261207/run-016
(99 files, 54,568,629 indexed bytes; receipt-index SHA-256
`d400498cfa60c4c710a9cced65d9e02c8e43167eac484e4698fb795f25f46062`). Run-015
is retained as the preceding passing evidence bundle.
This remains an unqualified software observation for the toy fixture only.
It does not establish a Golden build, fresh 8080 admission, production
qualification, or any hardware result. CI workflow acceptance remains a
separate gate.

The source witness follows only explicit Linux CLONE_THREAD edges rooted at
the Csc leader PID; it excludes process forks. Each source read must match its
pre-run byte length and SHA. A successful close is accepted after observed EOF
or after the complete pinned byte length and SHA, because Roslyn can close a
source stream without a separate zero-byte read. The receipt binds verified
thread IDs and per-thread trace files. Generator output collection permits
only write-only .cs opens below exact /generatedfilesout roots from task argv;
those roots cannot overlap Compile sources. Csc tasks passing analyzers with
exact /skipanalyzers+ do not require generated-source output; analyzer inputs
remain pinned and unknown switches still refuse.

CI uses \`HB_CSC_RECEIPTS_DIR\` to persist raw receipts as artifacts.
\`git status --porcelain --untracked-files=all\` is checked before and
after the job. No Csc/restore/build is launched in the source checkout's
Golden project. No Golden checkout is performed at all.

\`\`\`bash
cd Compilers/HybridCPU_Compiler/HardwareBridge/HWIR/EvaluatedProjectGraph/TaskTimeObserver
python -m unittest -v test_task_csc_observation
python ../test_segmented_csc_capture_v2.py -v
\`\`\`

Negative JSON-parser tests are **synthetic**, not executed-Csc proof.
The CI build/test and its raw event receipt must genuinely succeed before
the **toy only** gate can be reported as Passed.

## Boundaries and explicit blockers

For run-016, the local toy process argv/CWD, live response bytes, source reads,
and source-generator output are witnessed as described above. These results
supersede the older argv/CWD and response-file bullets below for the toy only;
Golden and production execution remain Blocked/NotRun.

- **Golden execution: Blocked/NotRun.** Requires R0-01 compiler build
  restoration, owner approval, pinned read-only Golden source and a fresh
  isolated writable clone, plus source pre/post hashes and Git status.
  This package does not inject targets into original Golden.
- **Full effective OS process argv / current working directory: Blocked.**
  An MSBuild \`TaskCommandLineEventArgs\` event is associated with the
  Csc task execution but is not an OS-level syscall witness. A separately
  reviewed, fully pinned process-level observer would be required for
  stronger claims. No fabricated process receipt is emitted here.
- **Response file expansion: Blocked** unless the byte sequence was
  captured while live; this version refuses every \`@rsp\` rather than
  reading potentially stale/deleted response files after completion.
- **Generator completeness: Blocked** if emitted files cannot be located,
  if the analyzer is absent or output is inconsistent. The fixture has
  a real source generator, but that is not proof of HybridCPU generators.
- **Core independent qualification: NotRun**, owned by CircuitWeave
  (CW-INT-03/04 and downstream). A successful Bridge v2 transport is
  always unqualified and does not authorize hardware intent.

## Reviewer acceptance policy

Do not mark the R0 task fully complete merely because this branch has a
green unit test. Require a GitHub Actions run URL, actual build/logger
receipts, SDK tool version + SHA, source/gen/reference pins, v2 root hash,
negative mutations and source no-write confirmation. Treat any failed
invocation, skipped step, generated-source absence, unknown switch, or
missing raw evidence as **Failed/Blocked/NotRun**, never \`Passed\`.

## Windows capture tools

Use the .NET 11 tools in this directory for task event projection, task/RSP joining, source argument mapping, source byte snapshots and Observation V2 assembly. Each output binds the supplied inputs by hash. MSBuild evaluation, observed process launch, post-build byte snapshots and actual compiler reads are separate evidence.

- [Current capture and replay status](../../../Docs/current/STATUS.md)
- [Segmented Csc capture contract](../../../Docs/roadmap/capture/HB_INT_02_Segmented_Csc_Closure.md)
- [Historical commands and receipts](https://github.com/yuriyyak23/HybridCPU-Compilers/blob/8749de2c1c5cefbae82c22ab7d418f57d640bd71/Compilers/HybridCPU_Compiler/HardwareBridge/HWIR/EvaluatedProjectGraph/TaskTimeObserver/README.md)
