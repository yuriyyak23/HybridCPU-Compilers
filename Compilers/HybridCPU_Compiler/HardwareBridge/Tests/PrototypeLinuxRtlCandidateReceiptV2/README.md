# Linux Prototype emitter receipt v2 reader

This focused HardwareBridge contract executable consumes the exact shared Core fixture directory. It does not execute the emitter, authenticate the Linux host, verify RTL semantics, admit artifacts, or publish a design. A structural match remains `CandidateOnly / NotAdmitted` with authentication `false`.

`CircuitWeaveRepoRoot` is required explicitly so an absent shared fixture cannot silently fall back to a local copy. With .NET SDK 11.0.101, run from the HardwareBridge repository root:

```powershell
dotnet build Tests\PrototypeLinuxRtlCandidateReceiptV2\HardwareBridge.PrototypeLinuxRtlCandidateReceiptV2.ContractTests.csproj --configuration Release --output "C:\Users\Yuriy\Desktop\HybridCPU Compilers\HWEnv\TempEnv\HardwareBridge\prototype-linux-receipt-v2-hb\bin" -p:CircuitWeaveRepoRoot="C:\Users\Yuriy\Desktop\CircuitWeave-main" -p:BaseIntermediateOutputPath="C:\Users\Yuriy\Desktop\HybridCPU Compilers\HWEnv\TempEnv\HardwareBridge\prototype-linux-receipt-v2-hb\obj\" -p:MSBuildProjectExtensionsPath="C:\Users\Yuriy\Desktop\HybridCPU Compilers\HWEnv\TempEnv\HardwareBridge\prototype-linux-receipt-v2-hb\obj\" -p:UseAppHost=false
dotnet "C:\Users\Yuriy\Desktop\HybridCPU Compilers\HWEnv\TempEnv\HardwareBridge\prototype-linux-receipt-v2-hb\bin\HardwareBridge.PrototypeLinuxRtlCandidateReceiptV2.ContractTests.dll"
```

The test pins the shared fixture manifest and schema SHA-256 values, verifies the listed fixture inventory after MSBuild copying, and exercises the same positive receipt and mutation corpus as Core. Its outputs are isolated under `C:/Users/Yuriy/Desktop/HybridCPU Compilers/HWEnv/TempEnv/HardwareBridge/prototype-linux-receipt-v2-hb`.
