# Legacy HWIR fixtures

The following standalone fixture projects require a separately reviewed Core checkout. They are excluded from the default solution to keep its restore graph independent of legacy source pins. Their project files remain available.

Use the reviewed checkout and its full independently approved SHA. The default SDK pin is 11.0.101. Build a selected project explicitly, for example from the solution directory.

```powershell
dotnet build "Compilers/HybridCPU_Compiler/HardwareBridge/Tests/AssistQuota/AssistQuota.csproj" -c Debug -p:EnableBridgeHwirLegacyFixtures=true -p:CircuitWeaveHwirRepoRoot="<reviewed Core checkout>" -p:CircuitWeaveExpectedHeadSha="<reviewed 40-hex SHA>" -p:BridgeExpectedSdkVersion=11.0.101
```

The project also consumes its explicit Core references. Set `CircuitWeaveRepoRoot` to the same reviewed checkout if the selected project needs it. Pin and SDK validation remain enabled. Dirty Core handling follows `AllowDirtyCircuitWeaveCore`; set it to `false` for clean-checkout validation.

Standalone projects

- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/AssistAttemptChain/AssistAttemptChain.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/AssistCandidateAttempt/AssistCandidateAttempt.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/AssistQuota/AssistQuota.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/CsrStorageEvent/CsrStorageEvent.Runner.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/IssuePacketLaneResolution/IssuePacketLaneResolution.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/IssuePacketMaterializationComposition/IssuePacketMaterializationComposition.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/IssuePacketMaterializationEligibility/IssuePacketMaterializationEligibility.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/IssuePacketNonScalarResolver/IssuePacketNonScalarResolver.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/LaneMaterialization/LaneMaterialization.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/SmtAssistReachability/SmtAssistReachability.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/SmtDuplicateRetry/SmtDuplicateRetry.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/SmtLegalityGuardPlane/SmtLegalityGuardPlane.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/SmtRankTailHwir/SmtRankTailHwir.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/TrapCarrier/PageFaultDeliveryProjection.Runner.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/TrapCarrier/StageAwareFaultWinner.Runner.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/TrapCarrier/TrapCarrier.Runner.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/VectorPodCsr/VectorPodCsr.Runner.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/VectorSegmentRead/VectorSegmentRead.csproj`
- `Compilers/HybridCPU_Compiler/HardwareBridge/Tests/VmxValidationCurrent/VmxValidationCurrent.csproj`
