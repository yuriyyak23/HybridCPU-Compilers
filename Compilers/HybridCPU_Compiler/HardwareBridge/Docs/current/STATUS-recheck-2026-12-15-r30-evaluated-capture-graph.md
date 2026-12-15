# R30 · evaluated CSharpCapture project graph contract · 2026-12-15

## Revision and toolchain

HardwareBridge parent HEAD ref resolves to `891c1ecfdea25e6bdf56b9a3b9c342bd5a56269c`. `git rev-parse HEAD` and `git status --short` fail with `-1073741801`; dirty inventory is `EvidenceUnavailable`, and this receipt does not claim a clean tree. `global.json` SHA-256 is `69d9658aa917dc1cdd909d0f192fdc3eb410c501c8ed1d28052db05e7ccd06e4`; `dotnet --version` is `11.0.101`.

## Evaluated project graph contract

The contract runner now invokes `dotnet msbuild -getProperty/-getItem` for `HardwareBridge.CSharpCapture.csproj`, checks the exact nine-source `Compile` allowlist, SDK version, target framework, disabled default Compile items, disabled legacy fixtures, two implicit SDK analyzer paths, the one `Microsoft.NETCore.App` framework reference, and empty analyzer-config/additional/reference/package/project/resource/content item groups. The canonical evaluated graph SHA-256 was `c28a4995031c89f48684b279cd0054dee8434b56bc60de10fc88cceeb533b65b`. A temporary `CustomAfterMicrosoftCommonTargets` mutation changes `MSBuildAllProjects` identity and injects `InjectedGraphSentinel.cs`; the checker observes and refuses it, then deletes the temp target.

`MSBuildAllProjects` from evaluation contains the project/import items MSBuild exposes through that property; it does not enumerate every implicit SDK resolver input or resolved compiler reference. Therefore complete SDK/import and compiler/runtime closure remains `NotEstablished`.

## Commands and results

```powershell
dotnet restore Tests/CoreHlsRequestV2.ContractTests.csproj --locked-mode
# exit 0
dotnet build Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-restore
# exit 0; 0 warnings, 0 errors
dotnet run --project Tests/CoreHlsRequestV2.ContractTests.csproj -c Release --no-build --no-restore
# exit 0
```

The graph contract passed with nine Compile items, two analyzers, zero direct PackageReference/ProjectReference items, and injected import/item refusal. The full request runner also passed request/run-binding and snapshot-store mutations plus two pinned real Csc fixture runs (`66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433`), ten analyzer roots, stable snapshot identity and response-byte recheck. `CscInputConsumption=NotEstablished`; production admission remains `NotAdmitted`, M0-Q `Blocked`, and qualification `NotEstablished`.

## Source pins at verification

| File | Bytes | SHA-256 |
|---|---:|---|
| `Tests/CoreHlsCaptureProjectGraphChecks.cs` | 10910 | `6b11dba446ccfb9c0e80c0177e9baa28121b0f2eb56a3c166e41da8bef66ec76` |
| `Tests/CoreHlsRequestV2.ContractTests.csproj` | 727 | `b626db45d1ae122cdf13844eb11eb1cdf78f3e3bdc642e5ae7a0543474d2b368` |
| `Tests/CoreHlsRequestTestHost.cs` | 321 | `ab386a002fc41f7d5cfbcb7bbe94787d212c4e506a8aa628bcf9b874d5eb298e` |
| `global.json` | 105 | `69d9658aa917dc1cdd909d0f192fdc3eb410c501c8ed1d28052db05e7ccd06e4` |
