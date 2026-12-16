param(
    [Parameter(Mandatory = $true)][string]$RunRoot,
    [Parameter(Mandatory = $true)][string]$RuntimeCrosswalk,
    [Parameter(Mandatory = $true)][string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
$module = Split-Path -Parent $PSScriptRoot
$pinsPath = Join-Path $module 'expected-pins-r5.json'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $module '..\..\..\..'))
. (Join-Path $repoRoot 'HardwareBridge.HWEnvPaths.ps1')
$dllPath = Join-Path $CwHardwareBridgeArtifactsRoot 'bin\CscFinalAnalyzerProjectReconciliationV1\net11.0\CscFinalAnalyzerProjectReconciliationV1.dll'
if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) {
    throw "Build the focused project first; DLL not found: $dllPath"
}
if (Test-Path -LiteralPath $OutputRoot) { throw 'OutputRoot already exists; choose a fresh directory.' }
[void](New-Item -ItemType Directory -Path $OutputRoot)
$runRoot = [IO.Path]::GetFullPath($RunRoot)
$manifest = Get-Content -LiteralPath (Join-Path $runRoot 'run-manifest.json') -Raw | ConvertFrom-Json
$caseRoot = Join-Path $OutputRoot 'copied-inputs'
[void](New-Item -ItemType Directory -Path $caseRoot)
Copy-Item -LiteralPath (Join-Path $runRoot 'run-manifest.json') -Destination (Join-Path $caseRoot 'run-manifest.json')
foreach ($key in @('sdkProjectCapture', 'cscTargetInputCapture', 'cscInputs')) {
    $relative = [string]$manifest.$key.path
    if ([IO.Path]::IsPathRooted($relative)) { throw "Manifest path is rooted: $key" }
    $source = [IO.Path]::GetFullPath((Join-Path $runRoot $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)))
    $rootPrefix = $runRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $source.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Manifest path escapes run root: $key" }
    $destination = Join-Path $caseRoot $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)
    [void](New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination))
    Copy-Item -LiteralPath $source -Destination $destination
}
$crosswalkCopy = Join-Path $OutputRoot 'runtime-crosswalk-receipt.json'
Copy-Item -LiteralPath $RuntimeCrosswalk -Destination $crosswalkCopy

function Invoke-Case([string]$Name, [string]$InputRoot, [string]$Crosswalk, [string]$ReceiptDirectory) {
    $log = Join-Path $OutputRoot ($Name + '.log')
    $lines = & dotnet $dllPath $InputRoot $pinsPath $Crosswalk $ReceiptDirectory 2>&1
    $code = $LASTEXITCODE
    $lines | Set-Content -LiteralPath $log
    [pscustomobject]@{ Name = $Name; ExitCode = $code; Log = $log; Output = (($lines | Out-String).Trim()) }
}

$positive = Invoke-Case 'positive-exact-copy' $caseRoot $crosswalkCopy (Join-Path $OutputRoot 'positive')
if ($positive.ExitCode -ne 0) { throw "Positive exact-copy run failed: $($positive.Output)" }
$positiveReceipt = Join-Path $OutputRoot 'positive\project-analyzer-reconciliation.json'
$positiveHash = (Get-FileHash -LiteralPath $positiveReceipt -Algorithm SHA256).Hash.ToLowerInvariant()

$projectMutationRoot = Join-Path $OutputRoot 'project-capture-mutated'
[void](New-Item -ItemType Directory -Path $projectMutationRoot)
Copy-Item -Path (Join-Path $caseRoot '*') -Destination $projectMutationRoot -Recurse
$projectCapture = Join-Path $projectMutationRoot ([string]$manifest.sdkProjectCapture.path)
$bytes = [IO.File]::ReadAllBytes($projectCapture)
$bytes[64] = $bytes[64] -bxor 1
[IO.File]::WriteAllBytes($projectCapture, $bytes)
$projectRefusalDir = Join-Path $OutputRoot 'project-capture-refusal-output'
$projectRefusal = Invoke-Case 'project-capture-mutation-refusal' $projectMutationRoot $crosswalkCopy $projectRefusalDir
if ($projectRefusal.ExitCode -eq 0 -or (Test-Path -LiteralPath $projectRefusalDir)) { throw 'Mutated project capture was not refused before output creation.' }

$crossMutation = Join-Path $OutputRoot 'runtime-crosswalk-mutated.json'
Copy-Item -LiteralPath $crosswalkCopy -Destination $crossMutation
$bytes = [IO.File]::ReadAllBytes($crossMutation)
$bytes[64] = $bytes[64] -bxor 1
[IO.File]::WriteAllBytes($crossMutation, $bytes)
$crossRefusalDir = Join-Path $OutputRoot 'runtime-crosswalk-refusal-output'
$crossRefusal = Invoke-Case 'runtime-crosswalk-mutation-refusal' $caseRoot $crossMutation $crossRefusalDir
if ($crossRefusal.ExitCode -eq 0 -or (Test-Path -LiteralPath $crossRefusalDir)) { throw 'Mutated runtime crosswalk was not refused before output creation.' }

$overwrite = Invoke-Case 'existing-output-refusal' $caseRoot $crosswalkCopy (Join-Path $OutputRoot 'positive')
$afterOverwriteHash = (Get-FileHash -LiteralPath $positiveReceipt -Algorithm SHA256).Hash.ToLowerInvariant()
if ($overwrite.ExitCode -eq 0 -or $afterOverwriteHash -ne $positiveHash) { throw 'Existing receipt was overwritten or changed.' }

$summary = @(
    "SDK: $(& dotnet --version)",
    "Positive exact copy: exit=$($positive.ExitCode), receiptSha256=$positiveHash",
    "Project capture one-byte mutation: exit=$($projectRefusal.ExitCode), outputCreated=$(Test-Path -LiteralPath $projectRefusalDir)",
    "Runtime crosswalk one-byte mutation: exit=$($crossRefusal.ExitCode), outputCreated=$(Test-Path -LiteralPath $crossRefusalDir)",
    "Existing output refusal: exit=$($overwrite.ExitCode), priorReceiptSha256Preserved=$($afterOverwriteHash -eq $positiveHash)",
    "Logs: $OutputRoot"
)
$summary | Set-Content -LiteralPath (Join-Path $OutputRoot 'summary.txt')
$summary
