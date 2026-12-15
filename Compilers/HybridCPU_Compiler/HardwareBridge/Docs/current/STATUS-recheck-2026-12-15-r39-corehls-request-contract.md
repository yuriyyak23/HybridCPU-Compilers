# R39 · CoreHlsRequestV2 scoped contract recheck · 2026-12-15

## Revision and toolchain

The checkout is `C:\Users\Yuriy\Desktop\HybridCPU Compilers\Compilers\HybridCPU_Compiler\HardwareBridge`. `global.json` pins SDK `11.0.101` with `rollForward=disable`; `dotnet --version` returned `11.0.101`. `git rev-parse HEAD` and `git status --short` produced no output and the combined shell command returned `0`; revision and dirty inventory are therefore `EvidenceUnavailable` in this environment, not evidence of a clean tree.

## Commands and results

Ran the exact scoped sequence:

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode -v:q
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore -v:q
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build
```

Exit codes were `0/0/0`. Release build reported zero warnings and zero errors. Exact logs and exit-code files are retained in `TempEnv/r39-corehls-request-recheck-20261215/`.

The complete runner reported the evaluated capture graph and its import/analyzer mutation refusals passed; capture binding response-byte, replay, cancellation and transition-validation checks passed; snapshot-store lifecycle checks passed; and Core HLS request positive/refusal checks passed. The Windows real-host fixture reports two actual pinned Csc invocations, Csc SHA-256 `66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433`, 10 analyzer roots, stable snapshot reuse across fresh run identities/binding digest, and response-byte rechecks.

## Scope and disposition

This is diagnostic fixture evidence only. `CscInputConsumption=NotEstablished`; complete SDK/import/compiler/runtime closure `NotEstablished`; universal production capture `NotAdmitted`; M0-Q `Blocked`; M6-Q/M8-Q `NotRun`; qualification `NotEstablished`. Applicable ADR-0028 owner decisions remain pending. No admission, qualification, RTL, publisher, or UIv2 acceptance is claimed. Strict `CWHLS1017`/`CWHLS2010` behavior is unchanged.
