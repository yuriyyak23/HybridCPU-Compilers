param(
    [string]$SdkDirectory = 'C:\Program Files\dotnet\sdk\11.0.100',
    [string]$EvaluatorDll,
    [string]$ContractPath,
    [string]$EvidenceDirectory
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path.Replace('/','\')
. (Join-Path $repoRoot 'HardwareBridge.HWEnvPaths.ps1')
if ([string]::IsNullOrWhiteSpace($EvaluatorDll)) {
    $EvaluatorDll = Join-Path $CwHardwareBridgeArtifactsRoot 'bin\EvaluatedProjectGraph\net11.0\EvaluatedProjectGraph.dll'
}
if ([string]::IsNullOrWhiteSpace($ContractPath)) {
    $ContractPath = Join-Path $repoRoot 'Docs\roadmap\capture\HB_Exact_CSharp_HLS_Capture_V1.md'
}
if ([string]::IsNullOrWhiteSpace($EvidenceDirectory)) {
    $EvidenceRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot '..\..\..\HWEnv\TempEnv\HardwareBridge'))
    $EvidenceDirectory = Join-Path $EvidenceRoot ('ExactEvaluationGeneratorInputs-' + [Guid]::NewGuid().ToString('N'))
}
$SdkDirectory = [IO.Path]::GetFullPath($SdkDirectory)
$EvaluatorDll = [IO.Path]::GetFullPath($EvaluatorDll)
$ContractPath = [IO.Path]::GetFullPath($ContractPath)
$EvidenceDirectory = [IO.Path]::GetFullPath($EvidenceDirectory)
if (!(Test-Path -LiteralPath $EvaluatorDll -PathType Leaf)) { throw "Evaluator DLL missing: $EvaluatorDll" }
if (!(Test-Path -LiteralPath $ContractPath -PathType Leaf)) { throw "Contract missing: $ContractPath" }
if (!(Test-Path -LiteralPath $SdkDirectory -PathType Container)) { throw "SDK directory missing: $SdkDirectory" }
if (Test-Path -LiteralPath $EvidenceDirectory) { throw "Evidence directory must be new: $EvidenceDirectory" }
$null = New-Item -ItemType Directory -Path $EvidenceDirectory

function Get-Sha256([byte[]]$bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
function Get-FilePin([string]$path) {
    $fullPath = [IO.Path]::GetFullPath($path)
    $bytes = [IO.File]::ReadAllBytes($fullPath)
    [ordered]@{ path = $fullPath; byteLength = $bytes.LongLength; sha256 = Get-Sha256 $bytes }
}

$projectRoot = Join-Path $env:TEMP ('ExactEvaluationGeneratorInputs-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $projectRoot
$inputsRoot = Join-Path $projectRoot 'inputs'
$sourceRoot = Join-Path $projectRoot 'src'
$childRoot = Join-Path $projectRoot 'Child'
$null = New-Item -ItemType Directory -Path $inputsRoot,$sourceRoot,$childRoot
$projectPath = Join-Path $projectRoot 'GeneratorInputs.csproj'
$projectXml = @'
<Project>
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <AssemblyName>GeneratorInputs</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="src/Program.cs" />
    <ProjectReference Include="Child/Child.csproj" />
    <Analyzer Include="inputs/FixtureAnalyzer.dll" />
    <AdditionalFiles Include="inputs/empty.rules" />
    <AdditionalFiles Include="inputs/rules.txt" />
    <AnalyzerConfigFiles Include="inputs/.editorconfig" />
    <EditorConfigFiles Include="inputs/global.editorconfig" />
    <EmbeddedFiles Include="inputs/embedded.xml" />
  </ItemGroup>
</Project>
'@
$childProjectPath = Join-Path $childRoot 'Child.csproj'
$childProjectXml = @'
<Project>
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <AssemblyName>Child</AssemblyName>
  </PropertyGroup>
  <ItemGroup><Compile Include="Child.cs" /></ItemGroup>
</Project>
'@
$utf8 = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText($projectPath, $projectXml, $utf8)
[IO.File]::WriteAllText($childProjectPath, $childProjectXml, $utf8)
[IO.File]::WriteAllText((Join-Path $sourceRoot 'Program.cs'), 'internal static class Program { public static int Main() => 0; }', $utf8)
[IO.File]::WriteAllText((Join-Path $childRoot 'Child.cs'), 'internal static class Child { public static int Value => 1; }', $utf8)
[IO.File]::WriteAllBytes((Join-Path $inputsRoot 'FixtureAnalyzer.dll'), [Text.Encoding]::UTF8.GetBytes('fixture analyzer bytes; execution must remain NotRun'))
[IO.File]::WriteAllBytes((Join-Path $inputsRoot 'empty.rules'), [byte[]]::new(0))
[IO.File]::WriteAllText((Join-Path $inputsRoot 'rules.txt'), 'rule-input-v1', $utf8)
[IO.File]::WriteAllText((Join-Path $inputsRoot '.editorconfig'), 'root = true', $utf8)
[IO.File]::WriteAllText((Join-Path $inputsRoot 'global.editorconfig'), 'is_global = true', $utf8)
[IO.File]::WriteAllText((Join-Path $inputsRoot 'embedded.xml'), '<embedded/>', $utf8)

$sdkFiles = @('Microsoft.Build.dll', 'Microsoft.Build.Framework.dll', 'Microsoft.Build.Utilities.Core.dll',
    'Microsoft.NET.StringTools.dll', 'NuGet.Frameworks.dll') | ForEach-Object { Join-Path $SdkDirectory $_ }
$loadedBuild = Join-Path (Split-Path $EvaluatorDll -Parent) 'Microsoft.Build.dll'
$pins = [Collections.Generic.List[object]]::new()
$pins.Add((Get-FilePin $ContractPath))
$pins.Add((Get-FilePin $projectPath))
$pins.Add((Get-FilePin $childProjectPath))
$pins.Add((Get-FilePin (Join-Path $sourceRoot 'Program.cs')))
$pins.Add((Get-FilePin (Join-Path $childRoot 'Child.cs')))
foreach ($path in @('FixtureAnalyzer.dll','empty.rules','rules.txt','.editorconfig','global.editorconfig','embedded.xml')) {
    $pins.Add((Get-FilePin (Join-Path $inputsRoot $path)))
}
foreach ($path in $sdkFiles) { $pins.Add((Get-FilePin $path)) }
if (Test-Path -LiteralPath $loadedBuild -PathType Leaf) { $pins.Add((Get-FilePin $loadedBuild)) }
$manifest = [ordered]@{
    schema = 'hybridcpu.hardwarebridge.csharp-hls-exact-evaluation-contract/v1'
    contractVersion = '1.0.0-rc.1'
    owner = 'HardwareBridge'
    approvalStatus = 'pending-owner-review'
    contractPath = $ContractPath
    contractSha256 = Get-Sha256 ([IO.File]::ReadAllBytes($ContractPath))
    rootProject = $projectPath
    sdkDirectory = $SdkDirectory
    globalProperties = [ordered]@{ Configuration = 'Release'; TargetFramework = 'net11.0' }
    pins = $pins.ToArray()
}
$manifestPath = Join-Path $EvidenceDirectory 'candidate-manifest.json'
$manifestBytes = $utf8.GetBytes((ConvertTo-Json -InputObject $manifest -Depth 20))
[IO.File]::WriteAllBytes($manifestPath, $manifestBytes)
$manifestSha = Get-Sha256 $manifestBytes
$dotnet = Join-Path (Split-Path (Split-Path $SdkDirectory -Parent) -Parent) 'dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw "Pinned dotnet host missing: $dotnet" }
$positiveOutput = Join-Path $EvidenceDirectory 'positive-pack'
$negativeOutput = Join-Path $EvidenceDirectory 'tampered-pack'
$priorErrorActionPreference = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try { $positiveText = & $dotnet $EvaluatorDll 'capture-exact-evaluation-v1' $manifestPath $manifestSha $positiveOutput 2>&1 }
finally { $ErrorActionPreference = $priorErrorActionPreference }
$positiveExit = $LASTEXITCODE
$positiveOutputText = ($positiveText | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
$positiveAbsent = !(Test-Path -LiteralPath $positiveOutput)
$positiveSummary = [ordered]@{ exitCode = $positiveExit; outputAbsent = $positiveAbsent; output = $positiveOutputText }
$crosswalkChecks = @()
if ($positiveExit -eq 0 -and !$positiveAbsent) {
    $evaluationPath = Join-Path $positiveOutput 'evaluation.json'
    $evaluationBytes = [IO.File]::ReadAllBytes($evaluationPath)
    $evaluation = [Text.Encoding]::UTF8.GetString($evaluationBytes) | ConvertFrom-Json
    if ($evaluation.schemaVersion -ne 'hybridcpu.hardwarebridge.csharp-hls-exact-evaluation/v2') {
        throw 'Generator-bearing fixture did not produce the versioned evaluation v2 sidecar.'
    }
    $node = @($evaluation.graph.nodes | Where-Object { $_.projectInputId -eq $projectPath })
    $childNode = @($evaluation.graph.nodes | Where-Object { $_.projectInputId -eq $childProjectPath })
    if ($evaluation.graph.nodes.Count -ne 2 -or $node.Count -ne 1 -or $childNode.Count -ne 1) {
        throw 'Expected one root and one child project node in the evaluation sidecar.'
    }
    $lineage = $node[0].generatorLineage
    if ($lineage.schema -ne 'hardwarebridge.csharp-hls-generator-lineage/v1' -or
        $lineage.inputStatus -ne 'Pinned' -or $lineage.inputs.Count -ne 6) {
        throw 'Per-node generator inputs are incomplete or not typed.'
    }
    if ($lineage.generatedOutputs.status -ne 'EvidenceUnavailable' -or
        $lineage.zeroOutputObservation.status -ne 'EvidenceUnavailable') {
        throw 'Evaluation must not imply generated output or a zero-output observation.'
    }
    $childLineage = $childNode[0].generatorLineage
    if ($childLineage.inputStatus -ne 'NoInputsObserved' -or @($childLineage.inputs).Count -ne 0 -or
        $childLineage.generatedOutputs.status -ne 'NotApplicable' -or
        $childLineage.zeroOutputObservation.status -ne 'NotApplicable') {
        throw 'A project-graph node with no generator items must be explicit, not omitted or represented as a zero-output observation.'
    }
    foreach ($row in $lineage.inputs) {
        $pin = @($evaluation.inputs | Where-Object { $_.path -eq $row.inputId })
        if ($pin.Count -ne 1 -or $pin[0].kind -ne 'generator-input' -or
            $pin[0].sha256 -ne $row.sha256 -or $pin[0].byteLength -ne $row.byteLength) {
            throw "Generator input row does not bind exactly one pinned evidence input: $($row.include)"
        }
        $copyPath = Join-Path $positiveOutput $pin[0].artifactPath
        $copyBytes = [IO.File]::ReadAllBytes($copyPath)
        if ($copyBytes.LongLength -ne $row.byteLength -or (Get-Sha256 $copyBytes) -ne $row.sha256) {
            throw "Copied generator input bytes failed SHA/length verification: $($row.include)"
        }
        $crosswalkChecks += [ordered]@{ kind = $row.kind; itemType = $row.itemType; include = $row.include;
            path = $row.path; inputId = $row.inputId; byteLength = $row.byteLength; sha256 = $row.sha256 }
    }
    $emptyAuxiliary = @($lineage.inputs | Where-Object { $_.itemType -eq 'AdditionalFiles' -and $_.include -eq 'inputs/empty.rules' })
    if ($emptyAuxiliary.Count -ne 1 -or $emptyAuxiliary[0].byteLength -ne 0 -or
        $emptyAuxiliary[0].sha256 -ne 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855') {
        throw 'Zero-byte AdditionalFiles input must remain explicitly pinned with the empty-byte SHA-256.'
    }
    $emptyPin = @($evaluation.inputs | Where-Object { $_.path -eq $emptyAuxiliary[0].inputId })
    if ($emptyPin.Count -ne 1 -or $emptyPin[0].byteLength -ne 0) {
        throw 'Zero-byte AdditionalFiles row must resolve to one empty evidence-pack input.'
    }
    $emptyCopyPath = Join-Path $positiveOutput $emptyPin[0].artifactPath
    if (([IO.File]::ReadAllBytes($emptyCopyPath)).LongLength -ne 0) {
        throw 'Evidence pack must preserve the zero-byte AdditionalFiles file exactly.'
    }
}

[IO.File]::WriteAllText((Join-Path $inputsRoot 'rules.txt'), 'tampered-rule-input', $utf8)
$priorErrorActionPreference = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try { $negativeText = & $dotnet $EvaluatorDll 'capture-exact-evaluation-v1' $manifestPath $manifestSha $negativeOutput 2>&1 }
finally { $ErrorActionPreference = $priorErrorActionPreference }
$negativeExit = $LASTEXITCODE
$negativeOutputText = ($negativeText | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
$negativeAbsent = !(Test-Path -LiteralPath $negativeOutput)
$negativeExpected = $negativeExit -eq 2 -and $negativeOutputText.Contains('CWHB_EXACT_EVALUATION_PREFLIGHT_PIN_MISMATCH') -and $negativeAbsent

$legacyProjectPath = Join-Path $projectRoot 'LegacyV1.csproj'
$legacyProjectXml = @'
<Project>
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <AssemblyName>LegacyV1</AssemblyName>
  </PropertyGroup>
  <ItemGroup><Compile Include="src/Program.cs" /></ItemGroup>
</Project>
'@
[IO.File]::WriteAllText($legacyProjectPath, $legacyProjectXml, $utf8)
$legacyPins = [Collections.Generic.List[object]]::new()
$legacyPins.Add((Get-FilePin $ContractPath))
$legacyPins.Add((Get-FilePin $legacyProjectPath))
$legacyPins.Add((Get-FilePin (Join-Path $sourceRoot 'Program.cs')))
foreach ($path in $sdkFiles) { $legacyPins.Add((Get-FilePin $path)) }
if (Test-Path -LiteralPath $loadedBuild -PathType Leaf) { $legacyPins.Add((Get-FilePin $loadedBuild)) }
$legacyManifest = [ordered]@{
    schema = 'hybridcpu.hardwarebridge.csharp-hls-exact-evaluation-contract/v1'
    contractVersion = '1.0.0-rc.1'
    owner = 'HardwareBridge'
    approvalStatus = 'pending-owner-review'
    contractPath = $ContractPath
    contractSha256 = Get-Sha256 ([IO.File]::ReadAllBytes($ContractPath))
    rootProject = $legacyProjectPath
    sdkDirectory = $SdkDirectory
    globalProperties = [ordered]@{ Configuration = 'Release'; TargetFramework = 'net11.0' }
    pins = $legacyPins.ToArray()
}
$legacyManifestPath = Join-Path $EvidenceDirectory 'legacy-v1-manifest.json'
$legacyManifestBytes = $utf8.GetBytes((ConvertTo-Json -InputObject $legacyManifest -Depth 20))
[IO.File]::WriteAllBytes($legacyManifestPath, $legacyManifestBytes)
$legacyManifestSha = Get-Sha256 $legacyManifestBytes
$legacyOutput = Join-Path $EvidenceDirectory 'legacy-v1-pack'
$priorErrorActionPreference = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try { $legacyText = & $dotnet $EvaluatorDll 'capture-exact-evaluation-v1' $legacyManifestPath $legacyManifestSha $legacyOutput 2>&1 }
finally { $ErrorActionPreference = $priorErrorActionPreference }
$legacyExit = $LASTEXITCODE
$legacyOutputText = ($legacyText | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
$legacyOutputAbsent = !(Test-Path -LiteralPath $legacyOutput)
$legacyV1Expected = $false
$legacyEvaluationSha = $null
if ($legacyExit -eq 0 -and !$legacyOutputAbsent) {
    $legacyEvaluationPath = Join-Path $legacyOutput 'evaluation.json'
    $legacyEvaluationSha = (Get-FileHash $legacyEvaluationPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $legacyEvaluation = Get-Content $legacyEvaluationPath -Raw | ConvertFrom-Json
    $legacyNode = @($legacyEvaluation.graph.nodes | Where-Object { $_.projectInputId -eq $legacyProjectPath })
    $legacyV1Expected = $legacyEvaluation.schemaVersion -eq 'hybridcpu.hardwarebridge.csharp-hls-exact-evaluation/v1' -and
        $legacyNode.Count -eq 1 -and @($legacyNode[0].generatorLineage).Count -eq 0
}

$receipt = [ordered]@{
    schema = 'hardwarebridge.exact-evaluation-generator-input-fixture/v1'
    status = if ($positiveExit -eq 0 -and !$positiveAbsent -and $negativeExpected -and $legacyV1Expected) { 'CandidateOnly / EvidenceVerified' } else { 'UnexpectedResult' }
    contractApproval = 'EvidenceUnavailable'
    evaluator = [ordered]@{ path = $EvaluatorDll; byteLength = (Get-Item $EvaluatorDll).Length;
        sha256 = (Get-FileHash $EvaluatorDll -Algorithm SHA256).Hash.ToLowerInvariant() }
    source = [ordered]@{ path = (Join-Path $repoRoot 'HWIR\EvaluatedProjectGraph\ExactEvaluationV1.cs');
        byteLength = (Get-Item (Join-Path $repoRoot 'HWIR\EvaluatedProjectGraph\ExactEvaluationV1.cs')).Length;
        sha256 = (Get-FileHash (Join-Path $repoRoot 'HWIR\EvaluatedProjectGraph\ExactEvaluationV1.cs') -Algorithm SHA256).Hash.ToLowerInvariant() }
    schemaV2 = [ordered]@{ path = (Join-Path $repoRoot 'HWIR\EvaluatedProjectGraph\exact-evaluation-v2.schema.json');
        byteLength = (Get-Item (Join-Path $repoRoot 'HWIR\EvaluatedProjectGraph\exact-evaluation-v2.schema.json')).Length;
        sha256 = (Get-FileHash (Join-Path $repoRoot 'HWIR\EvaluatedProjectGraph\exact-evaluation-v2.schema.json') -Algorithm SHA256).Hash.ToLowerInvariant() }
    hardwareBridgeHead = (& git -C $repoRoot rev-parse HEAD).Trim()
    command = "dotnet `"$EvaluatorDll`" capture-exact-evaluation-v1 `"$manifestPath`" $manifestSha <new-output-directory>"
    environment = [ordered]@{ os = [Environment]::OSVersion.VersionString; dotnetSdk = Split-Path $SdkDirectory -Leaf; evaluatorTargetFramework = 'net11.0' }
    sdkFreeFixture = [ordered]@{ project = Get-FilePin $projectPath; childProject = Get-FilePin $childProjectPath;
        graphNodeCount = 2; inputPins = $pins.Count; sourceGeneratorExecution = 'NotRun'; targetExecution = 'NotRun' }
    positive = [ordered]@{ status = if ($positiveExit -eq 0 -and !$positiveAbsent) { 'Pass' } else { 'Fail' };
        exitCode = $positiveExit; outputAbsent = $positiveAbsent; outputSha256 = if (!$positiveAbsent) {
            (Get-FileHash (Join-Path $positiveOutput 'evaluation.json') -Algorithm SHA256).Hash.ToLowerInvariant() } else { $null };
        outputBytes = if (!$positiveAbsent) { (Get-Item (Join-Path $positiveOutput 'evaluation.json')).Length } else { $null };
        typedInputCrosswalk = $crosswalkChecks; result = $positiveOutputText }
    tamperedInputRefusal = [ordered]@{ status = if ($negativeExpected) { 'ExpectedRefusalObserved' } else { 'UnexpectedResult' };
        exitCode = $negativeExit; refusalCode = if ($negativeOutputText -match '(CWHB_EXACT_EVALUATION_[A-Z_]+)') { $Matches[1] } else { $null };
        outputAbsent = $negativeAbsent; result = $negativeOutputText }
    legacyV1Compatibility = [ordered]@{ status = if ($legacyV1Expected) { 'Pass' } else { 'Fail' };
        exitCode = $legacyExit; outputAbsent = $legacyOutputAbsent; evaluationSha256 = $legacyEvaluationSha }
    limitations = @('Candidate evaluator records input file identities only; it does not execute generators or establish generated source bytes.',
        'Zero-output observation remains EvidenceUnavailable; Core must preserve CWHLS1017 until accepted generated bytes or signed zero-output evidence exist.',
        'Does not establish the full SDK/import closure, package assets, Update effects, production admission or fresh 8080 capture.')
}
$receiptPath = Join-Path $EvidenceDirectory 'verification.json'
[IO.File]::WriteAllText($receiptPath, (ConvertTo-Json -InputObject $receipt -Depth 30), $utf8)
Write-Output (Get-Content $receiptPath -Raw)
if ($receipt.status -ne 'CandidateOnly / EvidenceVerified') { exit 1 }


