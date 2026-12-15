# R33 · pin resolved SDK analyzer bytes in capture graph · 2026-12-15

## Revision and toolchain

The parent `HybridCPU Compilers` repository `git rev-parse --verify HEAD` and scoped `git status --short` produced no usable revision/status output (exit `1`); exact revision and full dirty inventory are `EvidenceUnavailable`. HardwareBridge `global.json` pins .NET SDK `11.0.101`, roll-forward disabled. Studio WinUI was excluded.

## Change

The diagnostic CSharpCapture evaluated-graph check now reads the two resolved SDK analyzer DLL byte streams, records exact lengths and SHA-256 values, and includes canonical path/length/hash tuples in the evaluated graph digest. Disposable copies verify changed-byte and missing-byte refusal; the SDK installation is not mutated. This remains a test-side partial graph pin: SDK resolver/import/compiler/runtime closure is not established, and the fixture does not establish that Csc consumed the observed inputs.

Analyzer pins:

| Bytes | SHA-256 |
|---:|---|
| 337704 | `c40977200b14acaededeceaea2cd6915ebd1bb9a16471d3637729ecd2b2d0ac8` |
| 5998416 | `26b848298ff40318e6f9490e9ba547e557acbf846c28c9ff169e0bccc0cc05b2` |

Evaluated graph SHA-256: `3a25888d9a18471456896cdd048c9b6f929d0451fb3567491947b78c4bd247c8`.

## Verification

Under SDK `11.0.101`:

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build --no-restore
```

All commands exited `0`; Release build had 0 warnings and 0 errors. Runner passed the actual evaluated graph check and changed/missing analyzer byte refusals; two pinned real Csc fixture runs passed. `CscInputConsumption=NotEstablished`; production admission `NotAdmitted`; M0-Q `Blocked`; M6-Q/M8-Q `NotRun`; Qualification `NotEstablished`.

## Source pin

| File | Bytes | SHA-256 |
|---|---:|---|
| `Tests/CoreHlsCaptureProjectGraphChecks.cs` | 14740 | `3739aff7339fbcfde8c5494a8073462e35c3b957ae55232757072268dd628d6` |

