# R40 · disposable Csc analyzer-config consumption witness

## Scope

This isolated `TempEnv` probe demonstrates that one SDK-pinned `csc.dll` process consumed a unique global analyzer-config value. It makes no production HardwareBridge changes and is `DiagnosticOnly/NotAdmitted`.

The probe builds a small Roslyn source generator and an independent output verifier. It invokes SDK `11.0.101` Csc directly through `dotnet exec` with an ordered response file containing one `/analyzerconfig`, the generator, one consumer source file, and the complete `net11.0` reference-pack DLL list. The generator reads `AnalyzerConfigOptions.GlobalOptions["cw.capture_probe_nonce"]` and emits that value as a C# constant. After Csc exits, a separate verifier process loads the compiled assembly and checks both the generated constant and `Consumer.Read()` against `CW-R40-ANALYZERCONFIG-CONSUMPTION-20261214-9E71A5C3`.

## Reproduction

Run from this directory; the parent HardwareBridge `global.json` pins SDK `11.0.101` with `rollForward=disable`:

```powershell
dotnet --version
./Run-Probe.ps1
```

Recorded result: SDK `11.0.101`; generator restore/build passed `0/0`; verifier build passed with zero warnings/errors; valid Csc child exit `0`; independent verifier exit `0`; missing-key Csc child exit `1` with `R40AC001`; wrong-config-hash mutation detected and original file restored byte-for-byte; duplicate `/analyzerconfig` count refused by the probe's local preflight; outer script exit `0`. The valid run compared path, length and SHA-256 before/after for 181 ordered compiler inputs and the response file (182 pins total); no differences were observed.

The machine-readable summary and input receipts are under `artifacts/r40/`. `valid-input-receipt.json` records actual Csc argument boundaries, including one `@<response-file>` argument, Csc/generator/config/source/reference input pins, pre/post response pins, child exit, generated-source pin, output assembly pin, and independent verifier output. `evidence-manifest.json` pins the probe inputs and generated/build artifacts. `missing-key-input-receipt.json` records the negative child and its stdout/stderr/config/response pins. The missing key diagnostic is on stdout. `wrong-hash-receipt.json` and `duplicate-operand-receipt.json` describe local harness checks; neither is evidence of a production reader refusal.

## Pins

- `Run-Probe.ps1`: 15,486 B, SHA-256 `1BD268B58B66D6247E9837A19F680D0270B8B6660DE96F50B1B60892C92D4BD2`.
- `Generator/AnalyzerConfigWitnessGenerator.cs`: 1,214 B, `E0E3008454B371DD9640801BDBE88602EF261D5EF5137BE7A6E44915FD282D41`.
- `Verifier/Program.cs`: 678 B, `4F117C49BA013BED767B2424A0951E5B29E6B7FEFD75B2CBAF1C838FDEA56A97`.
- `artifacts/r40/summary.txt`: 269 B, `8917CD2BFAD4353C6262FAF1695C13BF25F924C3F3DF3042A70EBFFB820E51BE`.
- `artifacts/r40/valid-input-receipt.json`: 73,759 B, `52FAC1F6062CB0FB88C5FE9801B18564CEE2AD76006F565B6453E0D572F62877`.
- `artifacts/r40/missing-key-input-receipt.json`: 2,209 B, `52248D79F790CE250BBAF151A83A35AA0B57B9905B4B70139F55E465DA027492`.
- `artifacts/r40/wrong-hash-receipt.json`: 944 B, `0921D02975D03266AD18DCF99AF8E0CD34257CB5614EB24B797A3A10A44F2243`.
- `artifacts/r40/duplicate-operand-receipt.json`: 398 B, `F6671CEB3D112A264B110ED570687A6E90C62CDB98D36BD7A7A97519233EF90A`.
- `artifacts/r40/evidence-manifest.json`: 23,436 B, `433963AE98C361B91C2FAEE62D6F76BB39711ACAA4626096C366223EB5EB298B`.

The valid output assembly is 3,584 B / SHA-256 `50B597B071D191B08F9A52984943D1369460FD4C38CEA63A33C8B1457E68E736`; the generated source is 147 B / `3F128CBAEFDA914B2C0DE9CDACA2DC99B91816C7FBF0E87F2229372CB9F7B866`. Pinned SDK Csc is `C:\Program Files\dotnet\sdk\11.0.101\Roslyn\bincore\csc.dll`, 153,384 B / SHA-256 `92FB38C7FB870452872733C4A52E99BC8541A31645DB47966B3F7D3533C78CB5`.

## Limits

This proves only that the disposable compiler invocation emitted a value read by this probe generator and that an independent process observed it in the output assembly. Pre/post byte pins do not prove stable path resolution during child execution or rule out mutate-and-revert; R37 demonstrates those limits. The missing-key case is a real Csc/generator diagnostic; wrong-hash detection is a direct local SHA comparison, and duplicate operand refusal is local preflight before child launch. No production project/node/request was captured, no production host/writer was involved, and no full analyzer/runtime/SDK closure or qualification is established. ADR-0028 remains Proposed/Pending its four owner decisions and independent verifier evidence; production writer/host and Csc launch remain `NotRun`, production consumption remains `NotEstablished`, `CWHLS1017` and `sdkClosureComplete=false` remain unchanged.
