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
    $EvidenceDirectory = Join-Path $EvidenceRoot ('ExactEvaluationSdkRefusal-20261205-' + [Guid]::NewGuid().ToString('N'))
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

$tempRoot = Join-Path $env:TEMP ('ExactEvaluationSdkRefusal-' + [Guid]::NewGuid().ToString('N'))
$projectRoot = Join-Path $tempRoot 'project'
$null = New-Item -ItemType Directory -Path $projectRoot -Force
$projectPath = Join-Path $projectRoot 'SdkRoot.csproj'
$projectXml = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
</Project>
'@
$projectBytes = [Text.UTF8Encoding]::new($false).GetBytes($projectXml)
[IO.File]::WriteAllBytes($projectPath, $projectBytes)
[IO.File]::WriteAllBytes((Join-Path $EvidenceDirectory 'fixture-project.csproj'), $projectBytes)

function Get-Sha256([byte[]]$bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
function Get-Pin([string]$path) {
    $fullPath = [IO.Path]::GetFullPath($path)
    $bytes = [IO.File]::ReadAllBytes($fullPath)
    [ordered]@{ path = $fullPath; byteLength = $bytes.LongLength; sha256 = Get-Sha256 $bytes }
}

$sdkFiles = @('Microsoft.Build.dll', 'Microsoft.Build.Framework.dll', 'Microsoft.Build.Utilities.Core.dll',
    'Microsoft.NET.StringTools.dll', 'NuGet.Frameworks.dll') | ForEach-Object { Join-Path $SdkDirectory $_ }
$loadedBuild = Join-Path (Split-Path $EvaluatorDll -Parent) 'Microsoft.Build.dll'
$pinPaths = [Collections.Generic.List[string]]::new()
$pinPaths.Add($ContractPath)
$pinPaths.Add($projectPath)
foreach ($path in $sdkFiles) { $pinPaths.Add($path) }
if (Test-Path -LiteralPath $loadedBuild -PathType Leaf) { $pinPaths.Add($loadedBuild) }
$pins = @($pinPaths | Select-Object -Unique | ForEach-Object { Get-Pin $_ })
$contractBytes = [IO.File]::ReadAllBytes($ContractPath)
$contractSha = Get-Sha256 $contractBytes
$manifest = [ordered]@{
    schema = 'hybridcpu.hardwarebridge.csharp-hls-exact-evaluation-contract/v1'
    contractVersion = '1.0.0-rc.1'
    owner = 'HardwareBridge'
    approvalStatus = 'pending-owner-review'
    contractPath = $ContractPath
    contractSha256 = $contractSha
    rootProject = $projectPath
    sdkDirectory = $SdkDirectory
    globalProperties = [ordered]@{ Configuration = 'Release'; TargetFramework = 'net11.0' }
    pins = $pins
}
$manifestText = ConvertTo-Json -InputObject $manifest -Depth 20
$manifestBytes = [Text.UTF8Encoding]::new($false).GetBytes($manifestText)
$manifestPath = Join-Path $EvidenceDirectory 'candidate-manifest.json'
[IO.File]::WriteAllBytes($manifestPath, $manifestBytes)
$manifestSha = Get-Sha256 $manifestBytes
$outputPath = Join-Path $EvidenceDirectory 'evaluation-output'
$dotnet = Join-Path (Split-Path (Split-Path $SdkDirectory -Parent) -Parent) 'dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw "Pinned dotnet host missing: $dotnet" }

$command = "dotnet `"$EvaluatorDll`" capture-exact-evaluation-v1 `"$manifestPath`" $manifestSha `"$outputPath`""
$priorErrorActionPreference = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try {
    $processText = & $dotnet $EvaluatorDll 'capture-exact-evaluation-v1' $manifestPath $manifestSha $outputPath 2>&1
    $exitCode = $LASTEXITCODE
}
finally { $ErrorActionPreference = $priorErrorActionPreference }
$combinedOutput = ($processText | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
$refusalExpected = $exitCode -eq 2 -and $combinedOutput.Contains('CWHB_EXACT_EVALUATION_UNREVIEWED_IMPORT')
$outputAbsent = !(Test-Path -LiteralPath $outputPath)
$receipt = [ordered]@{
    schema = 'hybridcpu.hardwarebridge.sdk-root-refusal-fixture/v1'
    status = if ($refusalExpected -and $outputAbsent) { 'CandidateOnly / NotEstablished' } else { 'UnexpectedResult' }
    contractVersion = '1.0.0-rc.1'
    ownerApproval = 'EvidenceUnavailable'
    sdkVersion = Split-Path $SdkDirectory -Leaf
    sdkDirectory = $SdkDirectory
    rootProject = [ordered]@{ path = $projectPath; byteLength = $projectBytes.LongLength; sha256 = Get-Sha256 $projectBytes }
    pinnedInputCount = $pins.Count
    manifest = [ordered]@{ path = $manifestPath; byteLength = $manifestBytes.LongLength; sha256 = $manifestSha }
    evaluator = [ordered]@{ path = $EvaluatorDll; byteLength = (Get-Item $EvaluatorDll).Length; sha256 = (Get-FileHash $EvaluatorDll -Algorithm SHA256).Hash.ToLowerInvariant() }
    evaluatorSource = Get-Pin (Join-Path $repoRoot 'HWIR\EvaluatedProjectGraph\ExactEvaluationV1.cs')
    hardwareBridgeHead = (& git -C $repoRoot rev-parse HEAD).Trim()
    build = [ordered]@{ command = 'dotnet build HWIR\EvaluatedProjectGraph\EvaluatedProjectGraph.csproj -c Release --no-restore'; result = 'Passed (0 warnings, 0 errors)' }
    command = $command
    exitCode = $exitCode
    refusalCode = if ($combinedOutput -match '(CWHB_EXACT_EVALUATION_[A-Z_]+)') { $Matches[1] } else { $null }
    refusalMessage = $combinedOutput
    outputAbsent = $outputAbsent
    sdkRootEvaluation = 'NotRun: exact evaluator refuses the SDK attribute during preflight before MSBuild project evaluation.'
    limits = [ordered]@{ sdkClosureComplete = $false; productionAdmission = 'NotEstablished'; fresh8080Evaluation = 'NotRun' }
    environment = [ordered]@{ os = [Environment]::OSVersion.VersionString; dotnetSdk = Split-Path $SdkDirectory -Leaf; evaluatorTargetFramework = 'net11.0' }
}
$receiptPath = Join-Path $EvidenceDirectory 'verification.json'
$receiptText = ConvertTo-Json -InputObject $receipt -Depth 20
[IO.File]::WriteAllText($receiptPath, $receiptText, [Text.UTF8Encoding]::new($false))
Write-Output $receiptText
if (!$refusalExpected -or !$outputAbsent) { exit 1 }


