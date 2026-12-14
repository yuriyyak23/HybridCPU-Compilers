param(
  [Parameter(Mandatory=$true)][string]$RunRoot,
  [Parameter(Mandatory=$true)][string]$RepoRoot,
  [Parameter(Mandatory=$true)][string]$TestRoot
)
$ErrorActionPreference='Stop'
$runRoot=(Resolve-Path $RunRoot).Path
$repoRoot=(Resolve-Path $RepoRoot).Path
$testRoot=[System.IO.Path]::GetFullPath($TestRoot)
if(Test-Path -LiteralPath $testRoot){ throw "refusing to overwrite test root $testRoot" }
New-Item -ItemType Directory -Force $testRoot | Out-Null
$copy=Join-Path $testRoot 'run-copy'
Copy-Item -LiteralPath $runRoot -Destination $copy -Recurse
$project=Join-Path $repoRoot 'HWIR\EvaluatedProjectGraph\TaskTimeObserver\CscFinalAnalyzerRuntimeCrosswalkV1\CscFinalAnalyzerRuntimeCrosswalkV1.csproj'
$positive=Join-Path $testRoot 'positive'
& dotnet run --project $project --no-build -- $copy $positive *> (Join-Path $testRoot 'positive.log')
$positiveExit=$LASTEXITCODE
if($positiveExit -ne 0 -or !(Test-Path -LiteralPath (Join-Path $positive 'crosswalk-receipt.json'))){ throw "positive copy failed exit=$positiveExit" }
$mutation=Join-Path $copy 'csc-target-input-images\inputs\target-02-item-0000.bin'
$bytes=[System.IO.File]::ReadAllBytes($mutation); $bytes[0]=$bytes[0] -bxor 1; [System.IO.File]::WriteAllBytes($mutation,$bytes)
$refusal=Join-Path $testRoot 'refusal'
& dotnet run --project $project --no-build -- $copy $refusal *> (Join-Path $testRoot 'mutation-refusal.log')
$refusalExit=$LASTEXITCODE
if($refusalExit -eq 0){ throw 'mutated retained target PE unexpectedly passed' }
if(Test-Path -LiteralPath (Join-Path $refusal 'crosswalk-receipt.json')){ throw 'mutation refusal created a receipt' }
if(Test-Path -LiteralPath $refusal){ throw 'mutation refusal created output directory before passing validation' }
"PASS positiveExit=$positiveExit mutationRefusalExit=$refusalExit mutatedArtifact=target-02-item-0000 receiptCreatedAfterMutation=false"
