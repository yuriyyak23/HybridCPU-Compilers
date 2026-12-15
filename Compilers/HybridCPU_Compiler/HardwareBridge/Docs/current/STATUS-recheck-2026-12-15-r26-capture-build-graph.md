# R26 · universal CSharpCapture build-graph check · 2026-12-15

## Revision and toolchain

HardwareBridge parent branch ref and final HEAD reflog identify `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. Git status remains unavailable (`-1073741801`), therefore full dirty inventory is `EvidenceUnavailable`. `global.json` pins SDK `11.0.101` with roll-forward disabled; `dotnet --version` returned `11.0.101`.

## Independent project graph

`dotnet msbuild CSharpCapture/HardwareBridge.CSharpCapture.csproj -getItem:PackageReference,ProjectReference,Compile` reported no `PackageReference` items and no `ProjectReference` items. The explicit `Compile` list includes the capture engine/run identity/host, snapshot/request/SDK-project adapter files, and linked `GeneratedOutputCapture.cs` and `TargetInputCapture.cs` observer sources. The project targets `net11.0` and disables default compile items. This confirms a standalone project-reference graph for this bounded capture assembly on this checkout; it does not establish full SDK/import closure, independent clean-host acceptance, or Csc input consumption.

`dotnet list CSharpCapture/HardwareBridge.CSharpCapture.csproj reference` reported no project-to-project references. On SDK `11.0.101`, locked restore, Release build and the contract runner exited `0/0/0`; the standalone Release build exited `0` with zero warnings and errors. The contract runner rechecked synthetic engine refusals and two actual pinned SDK Csc runs; see [R25 replay](STATUS-recheck-2026-12-15-r25-capture-replay.md) and original [R24 fixture](STATUS-recheck-2026-12-15-r24-real-csc-fresh-run-binding.md).

Disposition remains `DiagnosticOnly/NotAdmitted`; `CscInputConsumption=NotEstablished`; M0-Q remains `Blocked`, M6-Q/M8-Q `NotRun`, and qualification `NotEstablished`. ADR-0028 owner review plus an applicable consumption/output observer are still required. Strict `CWHLS1017`/`CWHLS2010` behavior is unchanged.

While updating HardwareBridge status, found one embedded NUL replacing the reported `0` exit code in an older paragraph. Replaced that byte with ASCII `0` and verified the current status file contains no NUL bytes.

## R60 cross-route replay

Replayed on the same SDK pin `11.0.101` after the Core typed snapshot/commit slice. `dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode -v:q`, its Release build, and the complete contract runner exited `0/0/0`; the build had zero warnings/errors. The real-host capture again reported two Csc runs, stable immutable snapshot, separate fresh-run binding digest and response-byte recheck; all run/build/node/PID/bytes/receipt-SHA refusals passed. `dotnet restore CSharpCapture/HardwareBridge.CSharpCapture.csproj --locked-mode -v:q` and its standalone Release build exited `0/0`, with zero warnings/errors.

These are replayed diagnostic results only. The standalone graph remains scoped to the capture project; exact captured-input consumption by Csc, full SDK/import closure and clean-host acceptance remain `NotEstablished`. Qualification and admission statuses are unchanged.
