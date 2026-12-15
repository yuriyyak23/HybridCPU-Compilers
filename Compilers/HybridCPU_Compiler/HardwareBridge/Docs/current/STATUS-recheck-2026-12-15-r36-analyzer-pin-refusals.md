# R36 · analyzer graph pin refusal coverage · 2026-12-15

## Scope

Extended the test-only evaluated CSharpCapture graph fixture. In addition to changed/missing SDK analyzer bytes and an unexpected imported Compile item, it now explicitly refuses an extra analyzer path, an expected byte-length mismatch, and a stale SHA-256 pin. The two resolved SDK analyzer files remain the only analyzer byte inputs in this fixture; full SDK/import/compiler/runtime byte closure is not established.

The same full request test host also reran existing diagnostic capture-binding checks: two actual pinned Csc fixture runs, fresh-run binding digest differentiation, response-byte recheck, and retention of the accepted binding through refusal/cancellation. These remain fixture evidence. Actual Csc consumption is `NotEstablished`; production capture admission is `NotAdmitted`.

## Verification

SDK `11.0.101`:

```powershell
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release -v:q
dotnet run --no-build --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release
```

Both commands exited `0`; Release build had 0 warnings and 0 errors. The graph runner reported extra input, stale length, and stale SHA refusals. The full request host passed transition-failure rollback, post-import cancellation rollback, and fresh-run binding fixtures. The evaluated graph digest remained `3a25888d9a18471456896cdd048c9b6f929d0451fb3567491947b78c4bd247c8`; analyzer pins are 337,704 bytes / `c40977200b14acaededeceaea2cd6915ebd1bb9a16471d3637729ecd2b2d0ac8` and 5,998,416 bytes / `26b848298ff40318e6f9490e9ba547e557acbf846c28c9ff169e0bccc0cc05b2`.

## Source pin

| File | Bytes | SHA-256 |
|---|---:|---|
| `Tests/CoreHlsCaptureProjectGraphChecks.cs` | 15,526 | `1e7cd745ea9c25e99dfba609f791c9b8911b230172de0d6fdbe36bee787dde1` |

Readiness remains M0-Q `Blocked`, M6-Q/M8-Q `NotRun`, overall `NotEstablished`.
