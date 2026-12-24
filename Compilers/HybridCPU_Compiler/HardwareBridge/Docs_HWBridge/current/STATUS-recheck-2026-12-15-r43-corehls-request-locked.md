# R43 · locked test graph and fresh-run binding recheck · 2026-12-15

**Scope:** `Tests/CoreHlsRequestV2.ContractTests.csproj`, universal capture contract fixture only. **Disposition:** `DiagnosticOnly`; production capture `NotAdmitted`, `CscInputConsumption=NotEstablished`.

## Change and evidence

Added the leaf `Tests/packages.lock.json` for the previously unlocked contract-test project. SDK pin is `11.0.101` with `rollForward=disable`. Commands: `dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --use-lock-file`; `dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode`; `dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj --no-restore -c Release`; `dotnet exec .artifacts/bin/CoreHlsRequestV2.ContractTests/net11.0/CoreHlsRequestV2.ContractTests.dll`. All exited `0`; build reported 0 warnings and 0 errors. The runner rechecked positive/refusal cases, immutable snapshot reuse under distinct fresh-run bindings and two pinned real Csc fixture runs. This does not establish that Csc consumed the captured input bytes or admit production capture.

Lockfile SHA-256: `74f29e8c22d006ec033be122d03dbcf14828c0626df8c96bf9b7568b18e060f3` (149 bytes). Test project SHA-256: `b626db45d1ae122cdf13844eb11eb1cdf78f3e3bdc642e5ae7a0543474d2b368` (727 bytes).

Logs under `TempEnv/r43-corehls-request-locked-20261215/`:

- `restore-generate.log`: 442 bytes, SHA-256 `353ad77e66483fe76fa7a8d5c148e053d25c3ef540e6d6eec6eb3d50a74beaba`.
- `restore-locked.log`: 440 bytes, SHA-256 `820a42f8020717dc6fdf6cea714408859f40e1aae3684532edcb04bb262c7ceb`.
- `build.log`: 572 bytes, SHA-256 `b52354a5104da56252742fb4e512636bd6bdb7c7f974fccdb5cfd54e4d0d8845`.
- `runner.log`: 1,530 bytes, SHA-256 `716efcfd39f2fea426c474127c80b20ab7f711c821cc786d13227e419e467824`.

Readiness remains M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, overall `NotEstablished`. ADR-0028 approval and a pinned same-run Csc consumption observer remain prerequisites for production capture admission.