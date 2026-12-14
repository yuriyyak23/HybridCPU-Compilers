# Csc final analyzer runtime crosswalk v1

This diagnostic-only verifier joins the exact 10 analyzer roots from the pinned 8080 Csc capture for run `20261210T071223773Z-c2adf2abb75046dca826972e137688d4` and node `emu8080.Core/net11.0/Release` to the final `BeforeCoreCompile` analyzer items, retained root and target-item PE bytes, the managed Assembly.Location observations, and retained runtime-image bundle files. It verifies run-manifest pins before reading dependent artifacts and fails closed on a mismatch. The run root can be overridden with the first argument; the output directory is required as the second argument. The runner creates output only after all checks pass and refuses to replace an existing receipt.

The crosswalk only covers these exact Csc roots. Project analyzer coverage remains `Incomplete`; dependency closure remains `NotEstablished`; `sdkClosureComplete` remains `false`; generator callbacks and accepted zero-output remain `NotEstablished`. Qualification is `DiagnosticOnly`, admission is `NotAdmitted`. AssemblyLoad and on-disk Assembly.Location hashes do not attest mapped bytes, prove generator callbacks, or authenticate observer output.

The target capture also contains earlier `ResolveLockFileAnalyzers` and `ResolveTargetingPackAssets` phases. Their 11.0.0 NuGet `Microsoft.Extensions.Logging.Generators` item (SHA-256 `ab6b9e584c6b26d8dd1f57ac641a98e311b652fcab717a31368c226aa48d4301`) is not the final Csc input: `BeforeCoreCompile` and Csc use the 11.0.1 reference-pack item (SHA-256 `966574f69772bc135ebee3f046e4b02ca889f0f2641ae968ae574f0165297bfc`). This is an observed phase difference, not a closure or role determination.

Run from the HardwareBridge repository root:

```powershell
dotnet run --project HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscFinalAnalyzerRuntimeCrosswalkV1/CscFinalAnalyzerRuntimeCrosswalkV1.csproj -- <run-root> <new-output-directory>
```

The focused copy/mutation check is `Tests/Invoke-CrosswalkMutationCheck.ps1`. It copies the exact run tree, verifies the positive copy, mutates one retained final target PE byte, then requires refusal before output-directory/receipt creation. The test output and receipts belong under `TaskTimeObserver/TempEnv`; they are not accepted closure or attestation.
