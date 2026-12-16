param(
    [string]$Dotnet = (Get-Command dotnet).Source,
    [string]$CoreRoot = 'C:\Users\Yuriy\Desktop\CircuitWeave-main',
    [switch]$SkipCoreJoin
)

$ErrorActionPreference = 'Stop'

function Sha256([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function WriteJson([string]$Path, $Value) {
    [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 16) + [Environment]::NewLine,
        [Text.UTF8Encoding]::new($false))
}

function InvokeChecked([string]$Executable, [string[]]$Arguments, [string]$LogPath, [string]$Label) {
    & $Executable @Arguments *> $LogPath
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        $text = Get-Content -LiteralPath $LogPath -Raw -ErrorAction SilentlyContinue
        throw "$Label failed with exit $code. $text"
    }
}

$dotnetFull = [IO.Path]::GetFullPath($Dotnet)
$dotnetVersion = (& $dotnetFull --version).Trim()
if ($LASTEXITCODE -ne 0 -or $dotnetVersion -ne '11.0.101') {
    throw "This fixture is pinned to installed .NET SDK 11.0.101; found '$dotnetVersion'."
}

$fixtureRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$probeRoot = [IO.Path]::GetFullPath((Join-Path $fixtureRoot '..'))
$repoRoot = [IO.Path]::GetFullPath((Join-Path $probeRoot '..\..\..\..'))
$probeProject = Join-Path $probeRoot 'CscLaunchProbe.csproj'
$fixtureProject = Join-Path $fixtureRoot 'RealGeneratorFixture.csproj'
$dotnetRoot = Split-Path -Parent $dotnetFull
$sdkRoot = Join-Path $dotnetRoot 'sdk\11.0.101'
$cscPath = Join-Path $sdkRoot 'Roslyn\bincore\csc.exe'
$expectedCscSha256 = '66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433'
$generatorPath = Join-Path $dotnetRoot 'packs\Microsoft.NETCore.App.Ref\11.0.1\analyzers\dotnet\cs\System.Text.Json.SourceGeneration.dll'
$expectedGeneratorSha256 = '93a3ffee00f84327e2a3ff2b0cd35be43b687f6a25ce2a69658bd0175069d2f9'
if (!(Test-Path -LiteralPath $cscPath -PathType Leaf) -or (Sha256 $cscPath) -ne $expectedCscSha256) {
    throw 'The installed Csc executable is not the pinned .NET 11.0.101 compiler.'
}
if (!(Test-Path -LiteralPath $generatorPath -PathType Leaf) -or (Sha256 $generatorPath) -ne $expectedGeneratorSha256) {
    throw 'The installed System.Text.Json source generator does not match the pinned reference-pack image.'
}

$hwEnvTempRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot '..\..\..\HWEnv\TempEnv\HardwareBridge'))
$tempRoot = Join-Path $hwEnvTempRoot ('csc-real-generator-capture-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
$artifactsRoot = Join-Path $tempRoot 'artifacts'
$probeLogRoot = Join-Path $tempRoot 'probe-jsonl'
$responseRoot = Join-Path $tempRoot 'response-snapshots'
$generatedRoot = Join-Path $tempRoot 'generatedfilesout'
$captureBase = Join-Path $tempRoot 'captured'
foreach ($directory in @($probeLogRoot, $responseRoot, $generatedRoot, $captureBase)) {
    New-Item -ItemType Directory -Path $directory | Out-Null
}

$probeBuildLog = Join-Path $tempRoot 'probe-build.log'
$restoreLog = Join-Path $tempRoot 'fixture-restore.log'
$buildLog = Join-Path $tempRoot 'fixture-build.log'
$probeBuildArgs = @('build', $probeProject, '-c', 'Release', '--nologo', '-p:UseSharedCompilation=false', "-p:ArtifactsPath=$artifactsRoot")
InvokeChecked $dotnetFull $probeBuildArgs $probeBuildLog 'CscLaunchProbe build'
$probeExecutables = @(Get-ChildItem -LiteralPath $artifactsRoot -Filter 'CscLaunchProbe.exe' -File -Recurse)
if ($probeExecutables.Count -ne 1) { throw "Expected one built probe apphost, found $($probeExecutables.Count)." }
$probeExe = $probeExecutables[0].FullName
$probeDirectory = Split-Path -Parent $probeExe

$restoreArgs = @('restore', $fixtureProject, '--nologo', '-p:NuGetAudit=false', "-p:ArtifactsPath=$artifactsRoot")
InvokeChecked $dotnetFull $restoreArgs $restoreLog 'Generator fixture offline/local restore'

$env:CW_CSC_PROBE_TARGET_PATH = $cscPath
$env:CW_CSC_PROBE_EXPECTED_PATH = $cscPath
$env:CW_CSC_PROBE_EXPECTED_SHA256 = $expectedCscSha256
$env:CW_CSC_PROBE_LOG_DIRECTORY = $probeLogRoot
$env:CW_CSC_PROBE_RSP_DIRECTORY = $responseRoot
$env:CW_CSC_PROBE_GENERATED_OUTPUT_CAPTURE_DIRECTORY = $captureBase
try {
    $buildArgs = @(
        'build', $fixtureProject, '-c', 'Release', '--no-restore', '--nologo',
        '-p:NuGetAudit=false', '-p:UseSharedCompilation=false', '-p:EmitCompilerGeneratedFiles=true',
        "-p:ArtifactsPath=$artifactsRoot", "-p:CompilerGeneratedFilesOutputPath=$generatedRoot",
        "-p:CscToolPath=$probeDirectory", '-p:CscToolExe=CscLaunchProbe.exe'
    )
    InvokeChecked $dotnetFull $buildArgs $buildLog 'Real Roslyn source-generator fixture build'
}
finally {
    foreach ($name in @('CW_CSC_PROBE_TARGET_PATH', 'CW_CSC_PROBE_EXPECTED_PATH',
                        'CW_CSC_PROBE_EXPECTED_SHA256', 'CW_CSC_PROBE_LOG_DIRECTORY',
                        'CW_CSC_PROBE_RSP_DIRECTORY', 'CW_CSC_PROBE_GENERATED_OUTPUT_CAPTURE_DIRECTORY')) {
        Remove-Item "Env:$name" -ErrorAction SilentlyContinue
    }
}

$jsonlFiles = @(Get-ChildItem -LiteralPath $probeLogRoot -Filter '*.jsonl' -File)
if ($jsonlFiles.Count -ne 1) { throw "Expected exactly one observed Csc launch, found $($jsonlFiles.Count)." }
$jsonlPath = $jsonlFiles[0].FullName
$records = @(Get-Content -LiteralPath $jsonlPath | ForEach-Object { $_ | ConvertFrom-Json })
if ($records.Count -ne 3 -or $records[0].record -ne 'launch' -or
    $records[1].record -ne 'response-snapshot' -or $records[2].record -ne 'result') {
    throw 'Probe log must contain the ordered launch, response-snapshot and result records.'
}
$launch = $records[0]
$response = $records[1]
$result = $records[2]
if ($launch.targetPathPinMatched -ne $true -or $launch.targetHashPinMatched -ne $true -or
    [IO.Path]::GetFullPath($launch.targetExecutablePath) -ine [IO.Path]::GetFullPath($cscPath) -or
    $launch.targetExecutableSha256 -ne $expectedCscSha256 -or
    $response.sourceHeldReadOnlyUntilChildExit -ne $true -or
    $result.status -ne 'Exited' -or $result.childExitCode -ne 0 -or
    $result.generatedOutputCaptureStatus -ne 'Captured' -or
    [string]::IsNullOrWhiteSpace($result.generatedOutputReceipt)) {
    throw 'Probe result does not bind the pinned compiler, response and successful generated-output capture.'
}

$responseCopy = [IO.Path]::GetFullPath($response.responseCopyPath)
if (!(Test-Path -LiteralPath $responseCopy -PathType Leaf) -or
    (Sha256 $responseCopy) -ne $response.responseSha256 -or
    $response.responseSha256 -ne $result.responseSha256) {
    throw 'Pinned Csc response snapshot bytes do not match the launch/result records.'
}
$responseText = [IO.File]::ReadAllText($responseCopy)
if (!$responseText.Contains('System.Text.Json.SourceGeneration.dll', [StringComparison]::OrdinalIgnoreCase) -or
    !$responseText.Contains('/generatedfilesout:', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Exact Csc response does not name the pinned System.Text.Json generator and generated-output root.'
}

$receiptPath = [IO.Path]::GetFullPath($result.generatedOutputReceipt)
if (!(Test-Path -LiteralPath $receiptPath -PathType Leaf)) { throw 'Probe-reported generated-output receipt is missing.' }
$receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json
if ($receipt.schema -ne 'hybridcpu.csc-generated-output-capture/v1' -or
    $receipt.qualification -ne 'DiagnosticOnly' -or $receipt.admission -ne 'NotAdmitted' -or
    $receipt.probePid -ne $launch.probePid -or $receipt.childPid -ne $result.childPid -or
    $receipt.childExitCode -ne 0 -or $receipt.executableSha256 -ne $expectedCscSha256 -or
    $receipt.responseSha256 -ne $response.responseSha256 -or
    [IO.Path]::GetFullPath($receipt.generatedFilesOutRoot) -ine [IO.Path]::GetFullPath($generatedRoot) -or
    -not ([IO.Path]::GetFullPath($receipt.captureDirectory).StartsWith([IO.Path]::GetFullPath($captureBase) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase))) {
    throw 'Generated-output receipt is not joined to the exact launch, Csc response and output roots.'
}
$generatedFiles = @($receipt.files | Where-Object { $_.path.EndsWith('.g.cs', [StringComparison]::OrdinalIgnoreCase) })
if ($generatedFiles.Count -lt 1) { throw 'Probe receipt contains no generated C# source file.' }
$generatedCorpus = [Text.StringBuilder]::new()
foreach ($file in $generatedFiles) {
    $capturedPath = [IO.Path]::GetFullPath($file.capturedPath)
    $rawPath = [IO.Path]::GetFullPath((Join-Path $generatedRoot $file.path))
    foreach ($path in @($capturedPath, $rawPath)) {
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Generated source is missing: $path" }
        $item = Get-Item -LiteralPath $path
        $sha = Sha256 $path
        if ($item.Length -ne [long]$file.bytes -or $sha -ne $file.sha256) {
            throw "Generated source bytes differ from receipt: $($file.path)"
        }
    }
    $generatedText = [IO.File]::ReadAllText($capturedPath)
    [void]$generatedCorpus.Append($generatedText)
}
if (!$generatedCorpus.ToString().Contains('FixturePayload', [StringComparison]::Ordinal) -or
    !$generatedCorpus.ToString().Contains('FixtureJsonContext', [StringComparison]::Ordinal)) {
    throw 'Captured .g.cs corpus does not contain the expected JSON metadata symbols.'
}

$coreJoin = 'NotRun'
$coreJoinOutput = $null
if (!$SkipCoreJoin -and (Test-Path -LiteralPath $CoreRoot -PathType Container)) {
    $coreDll = Join-Path $CoreRoot 'tests\CircuitWeave.WindowsAppContainerHost.Tests\bin\Release\net11.0\CircuitWeave.WindowsAppContainerHost.Tests.dll'
    if (Test-Path -LiteralPath $coreDll -PathType Leaf) {
        $coreJoinLog = Join-Path $tempRoot 'core-receipt-jsonl-join.log'
        $coreJoinArgs = @(
            $coreDll, 'generated-output-capture-join-fixture', $receiptPath, $jsonlPath,
            $cscPath, $expectedCscSha256, $generatedRoot, $captureBase
        )
        InvokeChecked $dotnetFull $coreJoinArgs $coreJoinLog 'Core test-only HB receipt/JSONL join'
        $coreJoin = 'PassedDiagnosticOnly'
        $coreJoinOutput = [IO.File]::ReadAllText($coreJoinLog).Trim()
    }
}

$resultRecord = [ordered]@{
    schema = 'hardwarebridge.csc-real-generator-capture-smoke/v1'
    qualification = 'DiagnosticOnly'
    admission = 'NotAdmitted'
    sdkVersion = $dotnetVersion
    compiler = [ordered]@{ path = $cscPath; sha256 = $expectedCscSha256 }
    sourceGenerator = [ordered]@{ name = 'System.Text.Json.SourceGeneration'; path = $generatorPath; sha256 = $expectedGeneratorSha256 }
    cscResponse = [ordered]@{ bytes = $response.responseBytes; sha256 = $response.responseSha256; snapshot = $responseCopy }
    probeJsonl = [ordered]@{ path = $jsonlPath; sha256 = (Sha256 $jsonlPath) }
    generatedOutputReceipt = [ordered]@{ path = $receiptPath; bytes = (Get-Item $receiptPath).Length; sha256 = (Sha256 $receiptPath) }
    generatedFiles = @($generatedFiles | ForEach-Object { [ordered]@{ path = $_.path; bytes = $_.bytes; sha256 = $_.sha256 } })
    coreJoin = $coreJoin
    coreJoinOutput = $coreJoinOutput
    limitations = @(
        'This synthetic project proves the pinned SDK Csc emitted the listed generator source and the probe staged its bytes.',
        'The CscLaunchProbe receipt is unsigned and DiagnosticOnly/NotAdmitted.',
        'This does not prove a generator inventory is complete, runtime dependency closure, callback completeness, 8080 source provenance, Core request admission, or signed zero-output.'
    )
}
$resultPath = Join-Path $tempRoot 'verification.json'
WriteJson $resultPath $resultRecord
$resultSha = Sha256 $resultPath
Write-Output "REAL_GENERATOR_CAPTURE_PASSED qualification=DiagnosticOnly admission=NotAdmitted coreJoin=$coreJoin"
Write-Output "EVIDENCE_ROOT $tempRoot"
Write-Output "VERIFICATION_BYTES $((Get-Item $resultPath).Length)"
Write-Output "VERIFICATION_SHA256 $resultSha"
Write-Output "GENERATED_FILES $($generatedFiles.Count)"
foreach ($file in $generatedFiles) { Write-Output "GENERATED $($file.path) bytes=$($file.bytes) sha256=$($file.sha256)" }


