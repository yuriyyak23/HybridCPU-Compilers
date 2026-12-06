param([Parameter(Mandatory=$true)][string]$SdkDirectory)
$ErrorActionPreference = 'Stop'
$case = Join-Path $env:TEMP ('cw-graph-fixture-' + [Guid]::NewGuid().ToString('N'))
$model = Join-Path $case 'model'
$root = Join-Path $model 'root'
$child = Join-Path $model 'child'
New-Item -ItemType Directory -Path $root,$child | Out-Null
$rootProject = Join-Path $root 'Root.csproj'
$childProject = Join-Path $child 'Child.csproj'
$rootSource = Join-Path $root 'Root.cs'
$childSource = Join-Path $child 'Plain.cs'
$out = Join-Path $case 'graph.json'
[IO.File]::WriteAllText($rootProject, '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include="..\child\Child.csproj" GlobalPropertiesToRemove="EnableInternalTestHooks" /></ItemGroup></Project>')
[IO.File]::WriteAllText($childProject, '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="Plain.cs" /></ItemGroup><ItemGroup Condition="''$(EnableInternalTestHooks)'' == ''true''"><Compile Include="Hook.cs" /></ItemGroup></Project>')
[IO.File]::WriteAllText($rootSource, 'public class RootSource {}')
[IO.File]::WriteAllText($childSource, 'public class PlainSource {}')
[IO.File]::WriteAllText((Join-Path $child 'Hook.cs'), 'public class Hook {}')
$rootAssets = Join-Path $root 'obj/project.assets.json'
$childAssets = Join-Path $child 'obj/project.assets.json'
New-Item -ItemType Directory -Force (Split-Path $rootAssets),(Split-Path $childAssets) | Out-Null
[IO.File]::WriteAllText($rootAssets, '{"fixture":"root-assets"}')
[IO.File]::WriteAllText($childAssets, '{"fixture":"child-assets"}')
$before = (Get-FileHash -LiteralPath $rootProject,$childProject,$rootSource,$childSource,$rootAssets,$childAssets -Algorithm SHA256).Hash -join ','
& dotnet run --project $PSScriptRoot -- $rootProject $SdkDirectory $out
if ($LASTEXITCODE -ne 0) { throw 'Graph fixture failed.' }
$graph = Get-Content -LiteralPath $out -Raw | ConvertFrom-Json
$node = @($graph.nodes | Where-Object project -eq $childProject)
if ($graph.schema -ne 'hardwarebridge.evaluated-project-graph/v2' -or $node.Count -ne 1 -or
    $node[0].evaluatedItems.PSObject.Properties.Name -notcontains 'Analyzer' -or
    $node[0].globalProperties.PSObject.Properties.Name -contains 'EnableInternalTestHooks' -or
    $node[0].compileFiles -contains (Join-Path $child 'Hook.cs') -or
    $node[0].PSObject.Properties.Name -contains 'compileFileObservations' -or
    ((Get-FileHash -LiteralPath $rootProject,$childProject,$rootSource,$childSource,$rootAssets,$childAssets -Algorithm SHA256).Hash -join ',') -ne $before -or
    $node[0].projectAssets.length -ne (Get-Item -LiteralPath $childAssets).Length -or
    $node[0].projectAssets.sha256 -ne (Get-FileHash -LiteralPath $childAssets -Algorithm SHA256).Hash.ToLowerInvariant() -or
    (Test-Path -LiteralPath (Join-Path $child 'obj/Debug'))) { throw 'Evaluation, propagation, assets identity or read-only check failed.' }
Write-Output 'ProjectGraph propagation and read-only fixture PASS.'

$sidecar = Join-Path $case 'compile-source-observations-v1.json'
$observedGraphPath = Join-Path $case 'graph-observed.json'
& dotnet run --project $PSScriptRoot --no-build -- $rootProject $SdkDirectory $observedGraphPath "--compile-source-observations-v1=$sidecar"
if ($LASTEXITCODE -ne 0) { throw 'Opt-in Compile source observation failed.' }
$observedGraph = Get-Content -LiteralPath $observedGraphPath -Raw | ConvertFrom-Json
$observedSidecar = Get-Content -LiteralPath $sidecar -Raw | ConvertFrom-Json
$observedNode = @($observedSidecar.nodes | Where-Object project -eq $childProject)
$observedSource = @($observedNode[0].compileFiles | Where-Object path -eq $childSource)
if ($observedGraph.schema -ne 'hardwarebridge.evaluated-project-graph/v2' -or
    $observedGraph.nodes[0].PSObject.Properties.Name -contains 'compileFileObservations' -or
    $observedSidecar.schema -ne 'hardwarebridge.compile-source-observations/v1' -or
    $observedSidecar.graphByteLength -ne (Get-Item -LiteralPath $observedGraphPath).Length -or
    $observedSidecar.graphSha256 -ne (Get-FileHash -LiteralPath $observedGraphPath -Algorithm SHA256).Hash.ToLowerInvariant() -or
    $observedNode.Count -ne 1 -or $observedSource.Count -ne 1 -or $observedSource[0].status -ne 'Observed' -or
    $observedSource[0].byteLength -ne (Get-Item -LiteralPath $childSource).Length -or
    $observedSource[0].sha256 -ne (Get-FileHash -LiteralPath $childSource -Algorithm SHA256).Hash.ToLowerInvariant()) {
    throw 'Versioned sidecar must bind exact graph and source bytes while preserving the closed v2 graph shape.'
}
Write-Output 'Versioned opt-in source observation sidecar and v2 compatibility PASS.'

& dotnet run --project $PSScriptRoot -- validate-compile-source-observations-v1 $sidecar $observedGraphPath
if ($LASTEXITCODE -ne 0) { throw 'Strict compile-source observation reader rejected valid exact-byte sidecar.' }
$sidecarObject = Get-Content -LiteralPath $sidecar -Raw | ConvertFrom-Json
$childSidecarNode = @($sidecarObject.nodes | Where-Object project -eq $childProject)[0]
$originalCompileObservations = @($childSidecarNode.compileFiles)
$childSidecarNode.compileFiles = @()
$omittedCompileSidecar = Join-Path $case 'omitted-compile-source-observations.json'
$sidecarObject | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath $omittedCompileSidecar
& dotnet run --project $PSScriptRoot --no-build -- validate-compile-source-observations-v1 $omittedCompileSidecar $observedGraphPath
if ($LASTEXITCODE -ne 2) { throw 'Strict reader accepted a sidecar that omitted graph Compile inputs.' }
$childSidecarNode.compileFiles = $originalCompileObservations
$sidecarObject | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath $sidecar
$originalSourceBytes = [IO.File]::ReadAllBytes($childSource)
[IO.File]::WriteAllBytes($childSource, $originalSourceBytes + [byte[]](0x20))
& dotnet run --project $PSScriptRoot --no-build -- validate-compile-source-observations-v1 $sidecar $observedGraphPath
if ($LASTEXITCODE -ne 2) { throw 'Strict reader accepted source bytes that changed after observation.' }
[IO.File]::WriteAllBytes($childSource, $originalSourceBytes)
& dotnet run --project $PSScriptRoot --no-build -- validate-compile-source-observations-v1 $sidecar $observedGraphPath
if ($LASTEXITCODE -ne 0) { throw 'Strict reader rejected restored exact source bytes.' }
$unknownVersionSidecar = Join-Path $case 'unknown-observations-version.json'
$unknownSidecarText = [IO.File]::ReadAllText($sidecar).Replace('hardwarebridge.compile-source-observations/v1', 'hardwarebridge.compile-source-observations/v99')
[IO.File]::WriteAllText($unknownVersionSidecar, $unknownSidecarText)
& dotnet run --project $PSScriptRoot --no-build -- validate-compile-source-observations-v1 $unknownVersionSidecar $observedGraphPath
if ($LASTEXITCODE -ne 2) { throw 'Strict compile-source observation reader did not reject unknown schema version.' }
$mutatedGraphForReader = Join-Path $case 'graph-reader-mutant.json'
[IO.File]::WriteAllBytes($mutatedGraphForReader, [IO.File]::ReadAllBytes($observedGraphPath) + [byte[]](0x20))
& dotnet run --project $PSScriptRoot --no-build -- validate-compile-source-observations-v1 $sidecar $mutatedGraphForReader
if ($LASTEXITCODE -ne 2) { throw 'Strict compile-source observation reader did not reject graph byte mutation.' }
$duplicateIdGraph = Join-Path $case 'graph-reader-duplicate-id.json'
$duplicateGraphObject = Get-Content -LiteralPath $observedGraphPath -Raw | ConvertFrom-Json
$duplicateGraphObject.nodes += $duplicateGraphObject.nodes[0]
$duplicateGraphObject | ConvertTo-Json -Depth 64 | Set-Content -LiteralPath $duplicateIdGraph
$duplicateGraphHash = (Get-FileHash -LiteralPath $duplicateIdGraph -Algorithm SHA256).Hash.ToLowerInvariant()
$duplicateSidecarObject = Get-Content -LiteralPath $sidecar -Raw | ConvertFrom-Json
$duplicateSidecarObject.graphPath = $duplicateIdGraph
$duplicateSidecarObject.graphByteLength = (Get-Item -LiteralPath $duplicateIdGraph).Length
$duplicateSidecarObject.graphSha256 = $duplicateGraphHash
$duplicateGraphSidecar = Join-Path $case 'duplicate-id-graph-sidecar.json'
$duplicateSidecarObject | ConvertTo-Json -Depth 64 | Set-Content -LiteralPath $duplicateGraphSidecar
& dotnet run --project $PSScriptRoot --no-build -- validate-compile-source-observations-v1 $duplicateGraphSidecar $duplicateIdGraph
if ($LASTEXITCODE -ne 2) { throw 'Strict reader accepted graph nodes with a duplicate identity.' }
Write-Output 'Strict sidecar reader exact-byte binding, graph Compile coverage, source mutation and unknown-version refusal PASS.'

$oldHash = $node[0].projectAssets.sha256
[IO.File]::WriteAllText($childAssets, '{"fixture":"child-mutant"}')
$mutatedOut = Join-Path $case 'graph-mutated.json'
& dotnet run --project $PSScriptRoot --no-build -- $rootProject $SdkDirectory $mutatedOut
if ($LASTEXITCODE -ne 0) { throw 'Mutated assets evaluation failed.' }
$mutatedGraph = Get-Content -LiteralPath $mutatedOut -Raw | ConvertFrom-Json
$mutatedNode = @($mutatedGraph.nodes | Where-Object project -eq $childProject)
$actualHash = (Get-FileHash -LiteralPath $childAssets -Algorithm SHA256).Hash.ToLowerInvariant()
if ($mutatedNode.Count -ne 1 -or $mutatedNode[0].projectAssets.sha256 -ne $actualHash -or
    $mutatedNode[0].projectAssets.sha256 -eq $oldHash) {
    throw 'Changed assets did not produce the current file identity.'
}
Write-Output 'ProjectGraph changed-assets identity fixture PASS.'

Remove-Item -LiteralPath $childAssets
$missingAssetsOut = Join-Path $case 'graph-missing-assets.json'
& dotnet run --project $PSScriptRoot --no-build -- $rootProject $SdkDirectory $missingAssetsOut
if ($LASTEXITCODE -ne 0) { throw 'Missing assets evaluation failed.' }
$missingAssetsGraph = Get-Content -LiteralPath $missingAssetsOut -Raw | ConvertFrom-Json
$missingAssetsNode = @($missingAssetsGraph.nodes | Where-Object project -eq $childProject)
if ($missingAssetsNode.Count -ne 1 -or $null -ne $missingAssetsNode[0].projectAssets) {
    throw 'Missing assets must not be reported as observed bytes.'
}
Write-Output 'ProjectGraph missing-assets fixture PASS.'

Remove-Item -LiteralPath $childSource
$missingSourceOut = Join-Path $case 'graph-missing-source.json'
$missingSourceSidecar = Join-Path $case 'missing-source-observations-v1.json'
& dotnet run --project $PSScriptRoot --no-build -- $rootProject $SdkDirectory $missingSourceOut "--compile-source-observations-v1=$missingSourceSidecar"
if ($LASTEXITCODE -ne 0) { throw 'Missing Compile source evaluation failed.' }
$missingSourceGraph = Get-Content -LiteralPath $missingSourceSidecar -Raw | ConvertFrom-Json
$missingSourceNode = @($missingSourceGraph.nodes | Where-Object project -eq $childProject)
$missingObservation = @($missingSourceNode[0].compileFiles | Where-Object path -eq $childSource)
if ($missingSourceNode.Count -ne 1 -or $missingObservation.Count -ne 1 -or
    $missingObservation[0].status -ne 'EvidenceUnavailable' -or $missingObservation[0].reason -ne 'file-missing' -or
    $null -ne $missingObservation[0].byteLength -or $null -ne $missingObservation[0].sha256) {
    throw 'Missing Compile bytes must remain explicitly unavailable, not zero-byte evidence.'
}
Write-Output 'ProjectGraph missing-source evidence refusal fixture PASS.'
