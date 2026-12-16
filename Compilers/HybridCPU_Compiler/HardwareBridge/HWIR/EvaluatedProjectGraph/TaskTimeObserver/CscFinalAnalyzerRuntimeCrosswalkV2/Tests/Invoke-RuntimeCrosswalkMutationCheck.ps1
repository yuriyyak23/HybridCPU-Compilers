param(
    [Parameter(Mandatory = $true)][string]$RunRoot,
    [Parameter(Mandatory = $true)][string]$PinsPath,
    [Parameter(Mandatory = $true)][string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
$module = Split-Path -Parent $PSScriptRoot
$repoRoot = [IO.Path]::GetFullPath((Join-Path $module '..\..\..\..'))
. (Join-Path $repoRoot 'HardwareBridge.HWEnvPaths.ps1')
$dllPath = Join-Path $CwHardwareBridgeArtifactsRoot 'bin\CscFinalAnalyzerRuntimeCrosswalkV2\net11.0\CscFinalAnalyzerRuntimeCrosswalkV2.dll'
if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) { throw "Build the focused project first; DLL not found: $dllPath" }
if (Test-Path -LiteralPath $OutputRoot) { throw 'OutputRoot already exists; choose a fresh directory.' }
[void](New-Item -ItemType Directory -Path $OutputRoot)
$RunRoot = [IO.Path]::GetFullPath($RunRoot)
$pins = Get-Content -LiteralPath $PinsPath -Raw | ConvertFrom-Json

function Copy-ContainedFile([string]$SourceRoot, [string]$DestinationRoot, [string]$RelativePath) {
    if ([IO.Path]::IsPathRooted($RelativePath)) { throw "Rooted relative path refused: $RelativePath" }
    $source = [IO.Path]::GetFullPath((Join-Path $SourceRoot $RelativePath.Replace('/', [IO.Path]::DirectorySeparatorChar)))
    $prefix = $SourceRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $source.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Path escapes source run: $RelativePath" }
    $destination = Join-Path $DestinationRoot $RelativePath.Replace('/', [IO.Path]::DirectorySeparatorChar)
    [void](New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination))
    Copy-Item -LiteralPath $source -Destination $destination
}

function Copy-SelectedInputs([string]$DestinationRoot) {
    [void](New-Item -ItemType Directory -Path $DestinationRoot)
    Copy-ContainedFile $RunRoot $DestinationRoot ([string]$pins.inputs.runManifest.path)
    foreach ($key in @('cscInputs','cscTargetInputCapture','cscArgv','cscCommand','cscLaunchResponse','cscLaunchObservation','runtimeObservation','runtimeJoin','runtimeBundleManifest')) {
        Copy-ContainedFile $RunRoot $DestinationRoot ([string]$pins.inputs.$key.path)
    }
    $target = Get-Content -LiteralPath (Join-Path $RunRoot ([string]$pins.inputs.cscTargetInputCapture.path)) -Raw | ConvertFrom-Json
    $roots = @($target.cscInvocation.analyzerRoots)
    foreach ($index in 0..($roots.Count - 1)) {
        Copy-ContainedFile $RunRoot $DestinationRoot ("csc-target-input-images/" + [string]$roots[$index].capturedPath)
        Copy-ContainedFile $RunRoot $DestinationRoot ("csc-target-input-images/inputs/target-02-item-{0:D4}.bin" -f $index)
    }
    $bundlePath = Join-Path $RunRoot ([string]$pins.inputs.runtimeBundleManifest.path)
    $bundle = Get-Content -LiteralPath $bundlePath -Raw | ConvertFrom-Json
    $bundleRoot = Split-Path -Parent ([IO.Path]::GetFullPath($bundlePath))
    foreach ($root in $roots) {
        $image = @($bundle.images | Where-Object { [StringComparer]::OrdinalIgnoreCase.Equals(
            [IO.Path]::GetFullPath(([string]$_.observedPath).Replace('/', [IO.Path]::DirectorySeparatorChar)),
            [IO.Path]::GetFullPath(([string]$root.fullPath).Replace('/', [IO.Path]::DirectorySeparatorChar))) })
        if ($image.Count -ne 1) { throw 'Runtime bundle root mapping is missing or ambiguous.' }
        Copy-ContainedFile $bundleRoot (Join-Path $DestinationRoot 'csc-runtime-image-bundle') ([string]$image[0].relativePath)
    }
}

function Invoke-Case([string]$Name, [string]$InputRoot, [string]$ReceiptDirectory) {
    $log = Join-Path $OutputRoot ($Name + '.log')
    $lines = & dotnet $dllPath $InputRoot $PinsPath $ReceiptDirectory 2>&1
    $code = $LASTEXITCODE
    $lines | Set-Content -LiteralPath $log
    [pscustomobject]@{ Name = $Name; ExitCode = $code; Log = $log; Output = (($lines | Out-String).Trim()) }
}

$positiveRoot = Join-Path $OutputRoot 'positive-run-inputs'
Copy-SelectedInputs $positiveRoot
$positiveOutput = Join-Path $OutputRoot 'positive-output'
$positive = Invoke-Case 'positive-copy' $positiveRoot $positiveOutput
if ($positive.ExitCode -ne 0) { throw "Positive exact-copy run failed: $($positive.Output)" }
$receiptPath = Join-Path $positiveOutput 'crosswalk-receipt.json'
$positiveSha = (Get-FileHash -LiteralPath $receiptPath -Algorithm SHA256).Hash.ToLowerInvariant()

$rootMutationRoot = Join-Path $OutputRoot 'root-byte-mutated-inputs'
Copy-SelectedInputs $rootMutationRoot
$rootTarget = Join-Path $rootMutationRoot 'csc-target-input-images\inputs\target-02-item-0000.bin'
$bytes = [IO.File]::ReadAllBytes($rootTarget)
$bytes[64] = $bytes[64] -bxor 1
[IO.File]::WriteAllBytes($rootTarget, $bytes)
$rootRefusalOutput = Join-Path $OutputRoot 'root-mutation-refusal-output'
$rootRefusal = Invoke-Case 'retained-root-byte-mutation-refusal' $rootMutationRoot $rootRefusalOutput
if ($rootRefusal.ExitCode -eq 0 -or (Test-Path -LiteralPath $rootRefusalOutput)) { throw 'Mutated retained Csc root was not refused before output creation.' }

$observationMutationRoot = Join-Path $OutputRoot 'observation-mutated-inputs'
Copy-SelectedInputs $observationMutationRoot
$observationPath = Join-Path $observationMutationRoot ([string]$pins.inputs.runtimeObservation.path)
$bytes = [IO.File]::ReadAllBytes($observationPath)
$bytes[64] = $bytes[64] -bxor 1
[IO.File]::WriteAllBytes($observationPath, $bytes)
$observationRefusalOutput = Join-Path $OutputRoot 'observation-mutation-refusal-output'
$observationRefusal = Invoke-Case 'runtime-observation-mutation-refusal' $observationMutationRoot $observationRefusalOutput
if ($observationRefusal.ExitCode -eq 0 -or (Test-Path -LiteralPath $observationRefusalOutput)) { throw 'Mutated runtime observation was not refused before output creation.' }

$overwrite = Invoke-Case 'existing-output-refusal' $positiveRoot $positiveOutput
$afterOverwriteSha = (Get-FileHash -LiteralPath $receiptPath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($overwrite.ExitCode -eq 0 -or $afterOverwriteSha -ne $positiveSha) { throw 'Existing crosswalk receipt was overwritten or changed.' }

$summary = @(
    "SDK: $(& dotnet --version)",
    "Run: $($pins.runId)",
    "Positive copied exact inputs: exit=$($positive.ExitCode), receiptSha256=$positiveSha",
    "Retained Csc root one-byte mutation: exit=$($rootRefusal.ExitCode), outputCreated=$(Test-Path -LiteralPath $rootRefusalOutput)",
    "Runtime observation one-byte mutation: exit=$($observationRefusal.ExitCode), outputCreated=$(Test-Path -LiteralPath $observationRefusalOutput)",
    "Existing output refusal: exit=$($overwrite.ExitCode), priorReceiptSha256Preserved=$($afterOverwriteSha -eq $positiveSha)",
    "Logs: $OutputRoot"
)
$summary | Set-Content -LiteralPath (Join-Path $OutputRoot 'summary.txt')
$summary
