# R24 · real Csc host capture and fresh-run binding · 2026-12-15

## Repository and toolchain

The parent `HybridCPU Compilers` raw branch ref and final HEAD reflog agree on `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. `git status --short` failed with `-1073741801`, therefore the complete dirty inventory is `EvidenceUnavailable`. HardwareBridge `global.json` pins SDK `11.0.101` with `rollForward=disable`; `dotnet --version` returned `11.0.101`.

## Verification

The request contract project references production `HardwareBridge.CSharpCapture`. On SDK `11.0.101`, the following commands exited `0/0/0`:

- `dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode -v:q`
- `dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore -v:q` — zero warnings and errors.
- `dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build`

The full runner passed the synthetic engine binding, snapshot store and request V2 contract checks. The Windows real-host fixture ran two actual Csc invocations via its probe and the real MSBuild v2 target-input capture target. It used `C:\Program Files\dotnet\sdk\11.0.101\Roslyn\bincore\csc.exe`, SHA-256 `66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433`. The target-input crosswalk was `Complete` with 10 analyzer roots. Captured project, assets, producer apphost and analyzer root bytes were independently compared with their source bytes and hashes. Both runs retained and rechecked response bytes. They shared a stable immutable `SnapshotSha` and had distinct run/node identities and binding digests.

## Scope and disposition

Result: `DiagnosticOnly`. This fixture demonstrates actual pinned Csc host launch/capture and fresh-run binding over the tested project inputs. It does not independently establish that Csc consumed the captured compiler inputs; `CscInputConsumption=NotEstablished`. Production admission is `NotAdmitted`; qualification is unchanged. No RTL, Core Design Set publisher, UIv2 loader, native GUI or hosted CI acceptance is claimed. Strict `CWHLS1017`/`CWHLS2010` behavior is unchanged. See [R23](STATUS-recheck-2026-12-15-r23-fresh-run-binding.md) for the prior synthetic production-engine binding fixture.
