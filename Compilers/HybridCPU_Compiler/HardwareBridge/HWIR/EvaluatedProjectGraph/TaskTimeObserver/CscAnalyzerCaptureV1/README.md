# Csc analyzer input capture v1

This standalone Windows diagnostic stage copies the analyzer assemblies named by one pinned Csc response file. It requires the raw response snapshot and the three-record `CscLaunchProbe` JSONL receipt, and verifies that the launch argv names the original response path while the snapshot record binds its copied bytes. The caller supplies exact byte-length and SHA-256 pins for the receipt, response snapshot, and each analyzer, plus a separate SHA-256 argument for the input manifest.

The input manifest schema is `hybridcpu.csc-analyzer-capture-input/v1`:

```json
{
  "schema": "hybridcpu.csc-analyzer-capture-input/v1",
  "workingDirectory": "C:\\work\\project",
  "probeLog": {
    "path": "C:\\work\\evidence\\csc-launch.jsonl",
    "byteLength": 0,
    "sha256": "64 lowercase hexadecimal characters"
  },
  "response": {
    "path": "C:\\work\\evidence\\csc-launch-1234.rsp",
    "byteLength": 0,
    "sha256": "64 lowercase hexadecimal characters"
  },
  "analyzers": [
    {
      "path": "C:\\work\\packages\\Analyzer.dll",
      "byteLength": 0,
      "sha256": "64 lowercase hexadecimal characters"
    }
  ]
}
```

Run the CLI with `capture <input-manifest.json> <manifest-sha256> <new-output-directory>`. The output directory must have an existing parent and must not already exist. The tool writes to a new sibling staging directory and renames it into place only after all inputs pass. The resulting bundle contains copies of the input manifest, launch receipt, response bytes, analyzer bytes, and `capture-receipt.json`.

## Retained run mapping mode v1

Use `capture-retained-v1 <input-manifest.json> <manifest-sha256> <new-output-directory>` only when the original compiler sandbox paths are no longer available but a retained run contains exact response, Csc inputs, analyzer bytes, launch observation, and crosswalk. This is a separate schema and does not synthesize a `CscLaunchProbe` receipt.

The schema is `hybridcpu.csc-analyzer-retained-capture-input/v1`. It contains `runId`, absolute `runDirectory`, pins (`path`, `byteLength`, `sha256`) for `runManifest`, `cscInputs`, `crosswalk`, `response`, and `launchObservation`, plus ordered `analyzers`. Each analyzer row has `declaredPath` (the historical absolute path from the response), `cscInputPath` (the path in the retained Csc inputs manifest), `retainedRelativePath` (copied bytes below `runDirectory`), `byteLength`, and `sha256`.

The stage verifies every supplied pin, the run-manifest artifact SHA pins, run ID and schema, crosswalk-to-Csc-input SHA binding, launch-observation response size/SHA and child exit, ordered analyzer declarations across response/Csc inputs/crosswalk, and analyzer byte lengths/SHA against both retained manifests. JSON is depth bounded and duplicate object properties are refused. Reparse-point inputs/ancestors and paths escaping the run directory are refused. Limits are 2 MiB for manifests/evidence, 2 MiB for the response, 64 MiB per analyzer, 256 MiB total analyzers, and 256 analyzer files. Output receipt schema is `hybridcpu.hardwarebridge.csc-analyzer-retained-capture/v1`. A refused crosswalk remains `Refused`; dependency closure is reported as recorded. This mode reports launch observation, but always leaves response consumption and analyzer execution `NotEstablished`, generated output `EvidenceUnavailable`, and qualification `DiagnosticOnly`.

The stage rejects changed pins, duplicate/unknown fields, duplicate analyzer paths, mismatched response/log bindings, analyzer-list differences, nested response files, unsupported response encoding, reparse-point paths, and inputs exceeding the configured size limits. Response arguments use Windows command-line quoting with CR/LF treated as argument separators. Analyzer lists support repeated `/analyzer:` or `-analyzer:` switches and semicolon-separated paths. Paths containing semicolons are ambiguous in this profile and are refused by exact path matching.

The receipt sets `qualification` to `DiagnosticOnly`. It records analyzer execution and Csc consumption as `NotEstablished`, generated source bytes as `EvidenceUnavailable`, and production admission as `NotEstablished`. This stage copies bytes listed by a response file. It does not show that Csc loaded, read, or executed the analyzer, and it does not capture analyzer dependencies or generated output.

## Fixture verification

From the HardwareBridge root with .NET SDK 11.0.100, run:

```powershell
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscAnalyzerCaptureV1/CscAnalyzerCaptureV1.csproj -c Release
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscAnalyzerCaptureV1/Tests/CscAnalyzerCaptureV1.Tests.csproj -c Release
$env:CW_CSC_ANALYZER_CAPTURE_DLL = "$PWD/.artifacts/bin/CscAnalyzerCaptureV1/net11.0/CscAnalyzerCaptureV1.dll"
dotnet exec .artifacts/bin/CscAnalyzerCaptureV1.Tests/net11.0/CscAnalyzerCaptureV1.Tests.dll
Remove-Item Env:CW_CSC_ANALYZER_CAPTURE_DLL
```

The fixture checks response/launch/snapshot binding, raw analyzer-byte pins, a positive bundle, and refusal without a final bundle for analyzer SHA mismatch, response SHA mismatch, and analyzer-path mismatch. It uses synthetic inputs and makes no production-evidence claim.
