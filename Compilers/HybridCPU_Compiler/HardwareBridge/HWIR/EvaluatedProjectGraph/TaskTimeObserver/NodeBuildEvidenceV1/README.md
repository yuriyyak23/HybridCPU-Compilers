# Node build evidence v1 diagnostic reader

This isolated HardwareBridge consumer reads the shared Core `circuitweave.csharp-hls-node-build-evidence/v1` structural fixture. It accepts only the pinned diagnostic shape and returns `DiagnosticOnly/NotAdmitted`. `FinalCompilerInputsNotCorrelatedToCscCapture` and `FinalCompilerInputRowBytesNotVerified` remain explicit limitations: final compiler input rows are not correlated with the captured Csc response and inputs, and their referenced file bytes are not supplied or re-hashed.

The console checks link the Core positive and refusal fixtures directly from `schemas/fixtures/csharp-hls-node-build-evidence-v1`. A hard-coded SHA-256 prevents silently consuming changed fixture bytes. The sample is synthetic and is not 8080 evidence. This reader is not wired to a host, writer, or admission path.

Run with SDK 11.0.101:

```powershell
dotnet run --project Tests/NodeBuildEvidenceV1.Tests.csproj
```
