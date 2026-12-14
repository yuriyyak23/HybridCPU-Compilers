# HardwareBridge Csc FileIO ETW observation v2 reader fixture

These two JSON files are byte-identical copies of the Core shared synthetic fixture. Their SHA-256 values are pinned in `Program.cs`:

- `positive.json`: `0507f2b8393447cf772b106c192cafd2318e6cfe6bd2b840e60f85d75d25c410`
- `expected-pins.json`: `9ec4b596144df5be420153f70def10591fe81b4ea9d0f1611fb3ed16b9bb32b8`

This test consumes `circuitweave.csharp-hls-csc-fileio-etw-observation/v2`. The positive fixture is synthetic and does not establish a Windows trace, fresh 8080 Csc reads, semantic compiler consumption, or an authenticated collector. Both reader and fixture runner keep results `DiagnosticOnly/NotAdmitted`; no host writer or request route is integrated.

Run from the universal HardwareBridge repository:

```powershell
dotnet run --project Tests/CscFileIoObservationV2/HardwareBridge.CscFileIoObservationV2.ContractTests.csproj -c Release
```
