# R42 · CoreHlsRequestV2 capture and fresh-run contract recheck · 2026-12-15

## Revision and toolchain

The HardwareBridge checkout's Git HEAD and dirty inventory remain `EvidenceUnavailable` in this environment. `global.json` pins SDK `11.0.101` with `rollForward=disable`; `dotnet --version` returned `11.0.101`.

## Commands and results

Ran the locked scoped sequence:

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode -v:q
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore -v:q
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build
```

Exit codes were `0/0/0`. Release build reported zero warnings and zero errors. Logs and exit files are retained in `TempEnv/r42-corehls-request-recheck-20261215/`; the SDK version check also exited `0`.

The runner passed evaluated CSharpCapture graph positive/refusal checks; CoreHlsCaptureEngine response-byte, replay, cancellation, receipt-SHA and transition-validation checks; snapshot store lifecycle checks; and CoreHlsRequestV2 positive/refusal checks. The real Csc host fixture reports two actual pinned Csc invocations (SHA-256 `66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433`), ten analyzer roots, stable snapshot reuse across distinct fresh-run bindings, a new run binding digest, and response-byte rechecks.

- `runner.log` SHA-256: `716efcfd39f2fea426c474127c80b20ab7f711c821cc786d13227e419e467824`.
- `build.log` SHA-256: `58c9dcb3d372f40700ad206581ef23a547d519d807f1541a7129005424e25e05`.

## Scope and disposition

This is diagnostic fixture evidence only. `CscInputConsumption=NotEstablished`; complete SDK/import/compiler/runtime closure `NotEstablished`; universal production capture `NotAdmitted`; M0-Q `Blocked`; M6-Q/M8-Q `NotRun`; qualification `NotEstablished`. ADR-0028 owner decisions and independent verification remain pending. No admission, qualification, RTL, publisher, or UIv2 acceptance is claimed. Strict `CWHLS1017`/`CWHLS2010` behavior is unchanged.
