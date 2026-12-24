# HardwareBridge R20 — current NodeBuildEvidenceV2 reader gate

Date: 2026-12-14 (Europe/Moscow)

## Revision and immutable inputs

HardwareBridge HEAD `b1de8d263fe04317cff838e123f5f05a30863595`; SDK `11.0.101`; `global.json` sets `rollForward=disable`. The tracked source tree was unchanged through this read-only test run. The two tracked package locks were byte-identical before and after:

- `HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/packages.lock.json`: 1,169 B, SHA-256 `6EDEEF6C7516ADD2E1C25BCEA4C1809B4EDDD1721B0A8118349209297C7CD227`.
- `HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/packages.lock.json`: 1,036 B, SHA-256 `C0AB31DD6C6FE7FD63BD58506CF8A2B6C73D494C3407774B6F9DE3948ACBB26C`.

## Commands and results

The first attempt used `TempEnv/r52-nbev-reader-r1/artifacts` as the artifacts root. Locked restore exited `0`; Release build exited `1` with two `MSB3021` errors because copying long retained-fixture paths into the output exceeded Windows MAX_PATH. No source or lockfile changed. Logs: restore 553 B / SHA-256 `E64D5C82132E8B542A170F5EFE0C881E209D823D03106C1AC4FE8C4F703AC0E9`; build 5,364 B / `FA39FFF6C0B710E3046250D2C114289E794D6CE2EDE519E68A9CE13709F70940`.

The retry mapped a unique short output directory with `subst X: <HardwareBridge-root>\TempEnv\r52-nbev-reader-r2`, then ran:

```powershell
dotnet restore HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj --locked-mode --artifacts-path X:\a -v minimal
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-restore --artifacts-path X:\a -v minimal
dotnet run --project HWIR/EvaluatedProjectGraph/TaskTimeObserver/NodeBuildEvidenceV2/Tests/NodeBuildEvidenceV2.Tests.csproj -c Release --no-build --no-restore --artifacts-path X:\a
subst X: /d
```

Retry exits were `0/0/0`; Release build had 0 warnings and 0 errors. Captured logs under `TempEnv/r52-nbev-reader-r2/`: restore 553 B / SHA-256 `8C20433D4152BADB9720B1CA04901FA9A045B2012BAF49A7C7C403AAF4A9ECA4`; build 341 B / `3358D840C58E393C5BC465116D08241302BB97A1C577C826C627B205F0EEA557`; runner 841 B / `934A59DF25B7714AB35721787640FB73ED18C1935FFDBC06CEC3E788C6BF3776`.

The runner passed one-, two-, and relative-AnalyzerConfig synthetic positives plus 41 reader refusal mutations; it refused duplicate response operands, including a duplicate operand with one matching input row. The synthetic snapshot/request identity fixture passed 12 refusals, distinct run/request identities, immutable snapshot bytes, and serialization round-trip. Result remains `DiagnosticOnly/NotAdmitted`; actual production Csc child-exit consumption and dependency closure remain `NotEstablished`. This is a reader/identity gate, not evidence of a production capture writer/host, fresh build capture, path/byte stability through Csc exit, or qualification. ADR-0028 remains Proposed/Pending; `CWHLS1017` and `sdkClosureComplete=false` remain unchanged.
