# Retained Csc analyzer capture v2

This standalone Windows diagnostic reader consumes a retained CircuitWeave run using the exact `circuitweave.8080-captured-run/v7` manifest contract. Input mapping schema is `hybridcpu.csc-analyzer-retained-capture-input/v2`; receipt schema is `hybridcpu.hardwarebridge.csc-analyzer-retained-capture/v2`.

The input pins the run manifest, `circuitweave.8080-csc-input-capture/v1`, `circuitweave.8080-csc-analyzer-crosswalk-observation/v1`, exact Csc response bytes, launch-observation metadata JSON, and the three-record launch-observation JSONL. It also supplies ordered mappings between response-declared analyzer paths, Csc input paths, and relative retained byte paths. The reader verifies each artifact pin against the v7 run manifest, the Csc input v1 schema, the crosswalk-to-input digest, the response analyzer order, input and crosswalk analyzer rows, and actual analyzer bytes. It streams reads with a strict size cap, totals actual copied bytes, then rereads staged analyzer files and checks them against both the receipt rows and inventory pins before publishing. Reparse-point and path containment checks are path-based diagnostic guards; they are not race-resistant isolation. The crosswalk's observed acceptance/dependency-closure status is copied as-is, including `Refused` and `NotEvaluated`.

Run `capture-retained-v2 <input-manifest.json> <manifest-sha256> <new-output-directory>`. The output directory must be new and its parent must exist. The reader always reports `qualification=DiagnosticOnly` and `admission=NotAdmitted`; Csc response consumption and analyzer execution remain `NotEstablished`, generated source bytes remain `EvidenceUnavailable`, and production admission remains `NotEstablished`. Retained bytes establish identity only; they do not prove Csc loaded or executed them. This reader does not infer SDK closure or turn a refused crosswalk into an accepted one.

Fixture tests use synthetic v7-shaped run data only. They are contract tests, not evidence about the real 8080 build.

## Verification

With .NET SDK 11.0.101 from the HardwareBridge root:

```powershell
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscAnalyzerCaptureV2/CscAnalyzerCaptureV2.csproj -c Release
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscAnalyzerCaptureV2/Tests.csproj -c Release
$env:CW_CSC_ANALYZER_CAPTURE_V2_DLL = "$PWD/.artifacts/bin/CscAnalyzerCaptureV2/net11.0/CscAnalyzerCaptureV2.dll"
dotnet .artifacts/bin/Tests/net11.0/CscAnalyzerCaptureV2.Tests.dll
Remove-Item Env:CW_CSC_ANALYZER_CAPTURE_V2_DLL
```

The synthetic fixture exercises a v7 run with a refused v1 crosswalk and checks wrong manifest hash, run identity, Csc schema and inputs pin, crosswalk pin, response pin, analyzer pin, path escape, max-size, and two-analyzer ordering. These fixtures claim no real build provenance.
