# R27 · CSharpCapture legacy-fixture isolation · 2026-12-15

## Revision and toolchain

HardwareBridge `.git/HEAD` resolves to `refs/heads/master` at `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. `git status --short` crashes on this host (exit `-1073741801`), so the dirty inventory is `EvidenceUnavailable`; do not infer a clean tree. SDK pin is `11.0.101`; the exact SDK was used for every command below.

## Change and evaluated graph

`CSharpCapture/HardwareBridge.CSharpCapture.csproj` now explicitly sets `EnableBridgeHwirLegacyFixtures=false`. Before this change the project inherited `true` from parent `Directory.Build.props` together with machine-specific Core fixture paths. Although the current `Directory.Build.targets` item updates found no matching references in this project, that inherited opt-in was an unnecessary hidden coupling.

Command:

```powershell
dotnet msbuild CSharpCapture/HardwareBridge.CSharpCapture.csproj -nologo -getProperty:TargetFramework,EnableDefaultCompileItems,EnableBridgeHwirLegacyFixtures,CircuitWeaveLegacyFixturesRepoRoot -getItem:PackageReference,ProjectReference,Compile,EmbeddedResource,Content,AdditionalFiles,Analyzer
```

Exit `0`. Evaluated properties: `TargetFramework=net11.0`, `EnableDefaultCompileItems=false`, `EnableBridgeHwirLegacyFixtures=false`; the parent Core path is still visible as a property but inactive. Items: 9 explicit Compile, zero PackageReference, ProjectReference, EmbeddedResource, Content or AdditionalFiles. SDK `11.0.101` contributes two implicit analyzer inputs: `Microsoft.CodeAnalysis.CSharp.NetAnalyzers.dll` and `Microsoft.CodeAnalysis.NetAnalyzers.dll`. This is a bounded project graph observation, not full SDK/import closure.

## Verification

```powershell
dotnet restore CSharpCapture/HardwareBridge.CSharpCapture.csproj --locked-mode --artifacts-path TempEnv/capture-r27-isolation/artifacts -p:EnableBridgeHwirLegacyFixtures=false
# exit 0
dotnet build CSharpCapture/HardwareBridge.CSharpCapture.csproj -c Release --no-restore --artifacts-path TempEnv/capture-r27-isolation/artifacts -p:EnableBridgeHwirLegacyFixtures=false
# exit 0; 0 warnings, 0 errors
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --artifacts-path TempEnv/capture-r27-isolation/requests -p:EnableBridgeHwirLegacyFixtures=false
# exit 0; 0 warnings, 0 errors
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build --artifacts-path TempEnv/capture-r27-isolation/requests -p:EnableBridgeHwirLegacyFixtures=false
# exit 0; request, standalone capture/fresh-run host and snapshot store contracts passed
```

The contract runner logged two real pinned Csc runs (`66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433`), ten analyzer roots, stable snapshot reuse, fresh-run binding digest and response-byte recheck. `CscInputConsumption=NotEstablished`; no syscall/read-buffer observer ran. Production admission `NotAdmitted`; M0-Q `Blocked`; M6-Q/M8-Q `NotRun`; overall qualification `NotEstablished`. Retrying consumption evidence requires an independent exact-pinned observer that binds Csc process reads to every captured input, plus ADR-0028 owner review. Full SDK/import closure and clean-host acceptance remain separate open gates.
