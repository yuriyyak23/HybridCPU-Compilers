# Caller-pinned Csc final analyzer runtime crosswalk v2

This separate V2 verifier accepts a caller-supplied run ID, node key, external SHA-256/length pins, expected Csc child PID, expected root/image counts, and Csc tool SHA. It verifies the r2 run manifest; exact Csc argv, command text and response bytes; target and Csc analyzer inventories; ten retained Csc-root and final-target PE byte files; the same-run managed Assembly.Location observation; the runtime-load join; and only the ten matching files inside the retained runtime bundle. It does not copy or enumerate the SDK/runtime trees.

The output deliberately retains the existing `hardwarebridge.csc-final-analyzer-runtime-crosswalk/v1` receipt shape so the unchanged project-analyzer reconciliation reader can consume the same verified r2 roots. This V2 module does not change or relax V1. Qualification is always `DiagnosticOnly/NotAdmitted`; project analyzer coverage is `Incomplete`, dependency closure is `NotEstablished`, `sdkClosureComplete=false`, and generator callbacks/accepted zero-output are `NotEstablished`. Assembly.Location file hashes do not attest mapped bytes or observer authenticity.

## Verify the exact r2 run

From the HardwareBridge root with .NET SDK 11.0.101:

```powershell
dotnet build HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscFinalAnalyzerRuntimeCrosswalkV2/CscFinalAnalyzerRuntimeCrosswalkV2.csproj -c Release
dotnet .artifacts/bin/CscFinalAnalyzerRuntimeCrosswalkV2/net11.0/CscFinalAnalyzerRuntimeCrosswalkV2.dll <r2-run-root> HWIR/EvaluatedProjectGraph/TaskTimeObserver/TempEnv/csc-final-analyzer-runtime-crosswalk-v2-r2/expected-pins.json <new-output-directory>
```

The expected pins are for run `20261210T104320612Z-11974b5b76ed4eefb81b54796458deaa`, node `emu8080.Core/net11.0/Release`. The verifier refuses an existing output path and performs all input checks before creating the output directory.

## Verification

`Tests/Invoke-RuntimeCrosswalkMutationCheck.ps1` copies only the pinned JSON/argv/response inputs, the 20 analyzer-root/final-target byte files, and the ten corresponding runtime-bundle images. It verifies the positive copied run, a one-byte retained-Csc-root mutation, a one-byte runtime-observation mutation, and an overwrite attempt that must preserve the positive receipt. Test data and logs stay under the selected run-specific `TaskTimeObserver/TempEnv` directory.
