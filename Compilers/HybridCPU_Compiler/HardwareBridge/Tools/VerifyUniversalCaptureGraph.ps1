param(
    [Parameter(Mandatory = $false)]
    [string] $OutputDirectory = 'universal-capture-graph-r1'
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Get-Location).Path
$tempRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot '..\..\..\TempEnv\HardwareBridge'))
$outputPath = [System.IO.Path]::GetFullPath((Join-Path $tempRoot $OutputDirectory))
$tempPrefix = $tempRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
if (-not $outputPath.StartsWith($tempPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDirectory must resolve beneath the repository TempEnv/HardwareBridge.'
}
if (Test-Path -LiteralPath $outputPath) {
    throw "Output directory already exists; choose a fresh path: $outputPath"
}
New-Item -ItemType Directory -Path $outputPath | Out-Null

function Get-FilePin([string] $RelativePath) {
    $resolved = Join-Path $repoRoot $RelativePath
    $item = Get-Item -LiteralPath $resolved
    $sha = (Get-FileHash -LiteralPath $resolved -Algorithm SHA256).Hash.ToLowerInvariant()
    return [ordered]@{
        path = $RelativePath
        byteLength = $item.Length
        sha256 = $sha
    }
}

function Invoke-ProjectGraph([string] $Name, [string] $ProjectPath) {
    if (-not (Test-Path -LiteralPath (Join-Path $repoRoot $ProjectPath))) {
        throw "Expected project is missing: $ProjectPath"
    }
    $arguments = @(
        'msbuild', $ProjectPath, '-nologo',
        '-getProperty:TargetFramework,OutputType,EnableDefaultCompileItems',
        '-getItem:Compile,ProjectReference,PackageReference'
    )
    $rawLines = & dotnet @arguments 2>&1
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "dotnet msbuild graph evaluation failed for $ProjectPath with exit $($exitCode): $($rawLines -join [Environment]::NewLine)"
    }
    $raw = $rawLines -join [Environment]::NewLine
    try { $graph = $raw | ConvertFrom-Json }
    catch { throw "MSBuild graph output was not JSON for $ProjectPath`: $($_.Exception.Message)" }

    $items = $graph.Items
    $compileItems = @($items.Compile | Where-Object { $_ -ne $null })
    $projectReferences = @($items.ProjectReference | Where-Object { $_ -ne $null })
    $packageReferences = @($items.PackageReference | Where-Object { $_ -ne $null })
    return [ordered]@{
        name = $Name
        project = (Get-FilePin $ProjectPath)
        properties = $graph.Properties
        compileCount = $compileItems.Count
        compileIdentities = @($compileItems | ForEach-Object { [string]$_.Identity } | Sort-Object)
        projectReferences = @($projectReferences | ForEach-Object {
            [ordered]@{ identity = [string]$_.Identity; leaf = [System.IO.Path]::GetFileName([string]$_.Identity) }
        } | Sort-Object leaf)
        packageReferences = @($packageReferences | ForEach-Object {
            [ordered]@{ identity = [string]$_.Identity; version = [string]$_.Version }
        } | Sort-Object identity)
        evaluationExitCode = $exitCode
        command = "dotnet $($arguments -join ' ')"
    }
}

function Assert-Exact([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw "Graph assertion failed: $Message" }
}

$graphs = @(
    (Invoke-ProjectGraph 'Companion' 'HardwareBridge.Companion.csproj'),
    (Invoke-ProjectGraph 'CscLaunchProbe' 'HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscLaunchProbe/CscLaunchProbe.csproj'),
    (Invoke-ProjectGraph 'CscAnalyzerCaptureV2' 'HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscAnalyzerCaptureV2/CscAnalyzerCaptureV2.csproj'),
    (Invoke-ProjectGraph 'CoreHlsRequestV2.ContractTests' 'Tests/CoreHlsRequestV2.ContractTests.csproj')
)
$byName = @{}
foreach ($graph in $graphs) { $byName[$graph.name] = $graph }

$companion = $byName['Companion']
    $companionReferences = @($companion.projectReferences | ForEach-Object { $_.leaf })
$companionPackages = @($companion.packageReferences | ForEach-Object { "$($_.identity)@$($_.version)" })
$expectedCompanionReferences = @(
    'HybridCPU.Compiler.Cil.csproj',
    'HybridCPU.Compiler.Core.csproj',
    'HybridCPU.Compiler.Roslyn.csproj'
)
Assert-Exact ($companion.properties.TargetFramework -eq 'net11.0') 'Companion target framework changed.'
Assert-Exact ($companion.properties.OutputType -eq 'Library') 'Companion output type changed.'
Assert-Exact ($companion.properties.EnableDefaultCompileItems -eq 'false') 'Companion default Compile behavior changed.'
Assert-Exact ($companion.compileCount -eq 18) 'Companion explicit Compile item count changed.'
Assert-Exact ((($companionReferences | Sort-Object) -join '|') -eq (($expectedCompanionReferences | Sort-Object) -join '|')) `
    'Companion project-reference set changed.'
Assert-Exact ($companionPackages.Count -eq 1 -and $companionPackages[0] -eq 'Microsoft.CodeAnalysis.CSharp@5.12.0') `
    'Companion package-reference set changed.'

$probe = $byName['CscLaunchProbe']
Assert-Exact ($probe.compileCount -eq 3) 'CscLaunchProbe explicit Compile item count changed.'
Assert-Exact ($probe.projectReferences.Count -eq 0) 'CscLaunchProbe unexpectedly gained a ProjectReference.'
Assert-Exact ($probe.packageReferences.Count -eq 0) 'CscLaunchProbe unexpectedly gained a PackageReference.'
Assert-Exact ($probe.properties.EnableDefaultCompileItems -eq 'false') 'CscLaunchProbe is no longer an explicit Compile graph.'

$analyzer = $byName['CscAnalyzerCaptureV2']
Assert-Exact ($analyzer.compileCount -eq 2) 'CscAnalyzerCaptureV2 explicit Compile item count changed.'
Assert-Exact ($analyzer.projectReferences.Count -eq 0) 'CscAnalyzerCaptureV2 unexpectedly gained a ProjectReference.'
Assert-Exact ($analyzer.packageReferences.Count -eq 0) 'CscAnalyzerCaptureV2 unexpectedly gained a PackageReference.'
Assert-Exact ($analyzer.properties.EnableDefaultCompileItems -eq 'false') 'CscAnalyzerCaptureV2 is no longer an explicit Compile graph.'

$requestTests = $byName['CoreHlsRequestV2.ContractTests']
Assert-Exact ($requestTests.compileCount -eq 4) 'CoreHlsRequestV2.ContractTests explicit Compile item count changed.'
Assert-Exact ($requestTests.projectReferences.Count -eq 0) 'The request-contract test graph is no longer independent of project references.'
Assert-Exact ($requestTests.packageReferences.Count -eq 0) 'The request-contract test graph is no longer package independent.'
Assert-Exact ($requestTests.properties.EnableDefaultCompileItems -eq 'false') 'The request-contract test graph is no longer explicit Compile.'

$sdkVersion = (& dotnet --version).Trim()
if ($LASTEXITCODE -ne 0) { throw "dotnet --version failed with exit $LASTEXITCODE" }
$globalJsonPin = Get-FilePin 'global.json'
$report = [ordered]@{
    schema = 'hardwarebridge.universal-capture-graph-diagnostic/v1'
    capturedUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ')
    head = (& git rev-parse HEAD).Trim()
    sdkVersion = $sdkVersion
    globalJson = $globalJsonPin
    status = 'DiagnosticOnly/NotAdmitted'
    independentUniversalCaptureHost = 'Absent'
    productionWriterHost = 'NotRun'
    realCscConsumption = 'NotEstablished'
    scopeNote = 'Absent means no independent end-to-end universal capture host is shown by the four evaluated entrypoint graphs; a graph assertion does not prove file capture or Csc consumption.'
    assertions = @(
        'Companion retains the pinned external project/package graph.',
        'CscLaunchProbe remains an explicit standalone tool graph.',
        'CscAnalyzerCaptureV2 remains an explicit standalone tool graph.',
        'CoreHlsRequestV2.ContractTests remains an explicit standalone request-contract test graph.'
    )
    projects = $graphs
}
$reportPath = Join-Path $outputPath 'graph-report.json'
$json = $report | ConvertTo-Json -Depth 100
[System.IO.File]::WriteAllText($reportPath, $json + [Environment]::NewLine,
    [System.Text.UTF8Encoding]::new($false))

$reportHash = (Get-FileHash -LiteralPath $reportPath -Algorithm SHA256).Hash.ToLowerInvariant()
$reportLength = (Get-Item -LiteralPath $reportPath).Length
Write-Output 'UNIVERSAL_CAPTURE_GRAPH_ASSERTION=PASS'
Write-Output "projectGraphs=$($graphs.Count); sdk=$sdkVersion; independentUniversalCaptureHost=Absent; productionWriterHost=NotRun; realCscConsumption=NotEstablished; disposition=DiagnosticOnly/NotAdmitted"
Write-Output "report=$reportPath; bytes=$reportLength; sha256=$reportHash"




