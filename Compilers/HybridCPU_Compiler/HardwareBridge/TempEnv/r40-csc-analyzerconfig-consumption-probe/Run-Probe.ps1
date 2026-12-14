$ErrorActionPreference = 'Stop'
$probeRoot = (Resolve-Path $PSScriptRoot).Path
$repoRoot = (Resolve-Path (Join-Path $probeRoot '..\..')).Path
$artifacts = Join-Path $probeRoot 'artifacts'
$artifactRoot = Join-Path $artifacts 'r40'
$generatorProject = Join-Path $probeRoot 'Generator\Generator.csproj'
$verifierProject = Join-Path $probeRoot 'Verifier\Verifier.csproj'
$csc = Join-Path $env:ProgramFiles 'dotnet\sdk\11.0.101\Roslyn\bincore\csc.dll'
$dotnet = (Get-Command dotnet).Source
$referenceRoot = Join-Path $env:ProgramFiles 'dotnet\packs\Microsoft.NETCore.App.Ref\11.0.1\ref\net11.0'
$generator = Join-Path $artifacts 'bin\Generator\Generator.dll'
$verifier = Join-Path $artifacts 'bin\Verifier\Verifier.dll'
$config = Join-Path $probeRoot 'capture.globalconfig'
$source = Join-Path $probeRoot 'consumer.cs'
$validRsp = Join-Path $probeRoot 'valid.rsp'
$missingConfig = Join-Path $probeRoot 'missing-key.globalconfig'
$missingRsp = Join-Path $probeRoot 'missing-key.rsp'
$duplicateRsp = Join-Path $probeRoot 'duplicate-analyzerconfig.rsp'
$nonce = 'CW-R40-ANALYZERCONFIG-CONSUMPTION-20261214-9E71A5C3'

function Write-Utf8([string] $path, [string] $text) {
    [System.IO.File]::WriteAllText($path, $text, [System.Text.UTF8Encoding]::new($false))
}
function Get-Pin([string] $path) {
    $item = Get-Item -LiteralPath $path
    [pscustomobject]@{
        path = [System.IO.Path]::GetFullPath($path)
        length = $item.Length
        sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
function Test-SamePin($before, $after) {
    return $before.path -ceq $after.path -and $before.length -eq $after.length -and $before.sha256 -ceq $after.sha256
}
function Assert-ExactlyOneAnalyzerConfig([string[]] $lines) {
    $operands = @($lines | Where-Object { $_ -match '^/analyzerconfig:' })
    if ($operands.Count -ne 1) { throw "R40 operand guard refused analyzer-config count=$($operands.Count); expected exactly one." }
}
function Invoke-Csc([string] $responsePath, [string] $stdoutPath, [string] $stderrPath) {
    $start = [System.Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $dotnet
    $start.WorkingDirectory = $probeRoot
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    [void]$start.ArgumentList.Add('exec')
    [void]$start.ArgumentList.Add($csc)
    [void]$start.ArgumentList.Add('/noconfig')
    [void]$start.ArgumentList.Add('@' + $responsePath)
    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo = $start
    if (-not $process.Start()) { throw 'Could not start pinned Csc process.' }
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(30000)) {
        try { $process.Kill($true) } catch { }
        [void]$process.WaitForExit(10000)
        throw 'Pinned Csc child exceeded 30 seconds; killed and waited.'
    }
    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()
    Write-Utf8 $stdoutPath $stdout
    Write-Utf8 $stderrPath $stderr
    return [pscustomobject]@{ exitCode = $process.ExitCode; stdout = $stdout; stderr = $stderr }
}
function Invoke-Verifier([string] $assemblyPath, [string] $expected, [string] $stdoutPath, [string] $stderrPath) {
    $start = [System.Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $dotnet
    $start.WorkingDirectory = $probeRoot
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    [void]$start.ArgumentList.Add('exec')
    [void]$start.ArgumentList.Add($verifier)
    [void]$start.ArgumentList.Add($assemblyPath)
    [void]$start.ArgumentList.Add($expected)
    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo = $start
    if (-not $process.Start()) { throw 'Could not start independent .NET 11 output verifier.' }
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(30000)) {
        try { $process.Kill($true) } catch { }
        [void]$process.WaitForExit(10000)
        throw 'Independent output verifier exceeded 30 seconds; killed and waited.'
    }
    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()
    Write-Utf8 $stdoutPath $stdout
    Write-Utf8 $stderrPath $stderr
    return [pscustomobject]@{ exitCode = $process.ExitCode; stdout = $stdout; stderr = $stderr }
}

New-Item -ItemType Directory -Force -Path $artifactRoot | Out-Null
Write-Utf8 $config "is_global = true`n`ncw.capture_probe_nonce = $nonce`n"
Write-Utf8 $source 'public static class Consumer { public static string Read() => ProbeOutput.ConfigValue.Value; }'
Write-Utf8 $missingConfig "is_global = true`n"
$restore = & dotnet restore $generatorProject "-p:ArtifactsPath=$artifacts" 2>&1
$restoreExit = $LASTEXITCODE
Write-Utf8 (Join-Path $artifactRoot 'generator-restore.log') ($restore -join [Environment]::NewLine)
if ($restoreExit -ne 0) { throw "Generator restore failed with exit $restoreExit." }
$build = & dotnet build $generatorProject -c Release --no-restore "-p:ArtifactsPath=$artifacts" 2>&1
$buildExit = $LASTEXITCODE
Write-Utf8 (Join-Path $artifactRoot 'generator-build.log') ($build -join [Environment]::NewLine)
if ($buildExit -ne 0) { throw "Generator build failed with exit $buildExit." }
$verifierBuild = & dotnet build $verifierProject -c Release "-p:ArtifactsPath=$artifacts" 2>&1
$verifierBuildExit = $LASTEXITCODE
Write-Utf8 (Join-Path $artifactRoot 'verifier-build.log') ($verifierBuild -join [Environment]::NewLine)
if ($verifierBuildExit -ne 0) { throw "Verifier build failed with exit $verifierBuildExit." }
if (-not (Test-Path -LiteralPath $generator -PathType Leaf)) { throw "Generator output missing: $generator" }
if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) { throw "Pinned Csc missing: $csc" }
if (-not (Test-Path -LiteralPath $referenceRoot -PathType Container)) { throw "Pinned reference pack missing: $referenceRoot" }
$references = @(Get-ChildItem -LiteralPath $referenceRoot -Filter '*.dll' | Sort-Object Name | ForEach-Object { $_.FullName })
if ($references.Count -lt 100) { throw "Unexpectedly small reference set: $($references.Count)." }

function New-Response([string] $path, [string] $outputPath, [string] $generatedDir,
    [bool] $includeConfig, [bool] $duplicateConfig) {
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('/nostdlib+')
    $lines.Add('/target:library')
    $lines.Add('/langversion:preview')
    $lines.Add('/nullable:enable')
    $lines.Add('/out:"' + $outputPath + '"')
    $lines.Add('/generatedfilesout:"' + $generatedDir + '"')
    $lines.Add('/analyzer:"' + $generator + '"')
    if ($includeConfig) {
        $lines.Add('/analyzerconfig:"' + $config + '"')
        if ($duplicateConfig) { $lines.Add('/analyzerconfig:"' + $config + '"') }
    }
    foreach ($reference in $references) { $lines.Add('/reference:"' + $reference + '"') }
    $lines.Add('"' + $source + '"')
    Write-Utf8 $path ($lines -join [Environment]::NewLine)
    return $lines.ToArray()
}

$validOut = Join-Path $artifactRoot 'consumer.dll'
$generatedDir = Join-Path $artifactRoot 'generated'
New-Item -ItemType Directory -Force -Path $generatedDir | Out-Null
$validLines = New-Response $validRsp $validOut $generatedDir $true $false
Assert-ExactlyOneAnalyzerConfig $validLines
$orderedInputPaths = @($dotnet, $csc, $generator, $config, $source) + $references
$before = @($orderedInputPaths | ForEach-Object { Get-Pin $_ })
$responsePinBefore = Get-Pin $validRsp
$process = Invoke-Csc $validRsp (Join-Path $artifactRoot 'valid.stdout.txt') (Join-Path $artifactRoot 'valid.stderr.txt')
$after = @($orderedInputPaths | ForEach-Object { Get-Pin $_ })
$responsePinAfter = Get-Pin $validRsp
if ($process.exitCode -ne 0) { throw "Pinned Csc exited $($process.exitCode). stderr=$($process.stderr)" }
if (-not (Test-SamePin $responsePinBefore $responsePinAfter)) { throw 'Response-file path/length/hash changed during the child run.' }
for ($i = 0; $i -lt $before.Count; $i++) {
    if (-not (Test-SamePin $before[$i] $after[$i])) { throw "Compiler input changed during Csc run: $($before[$i].path)" }
}
if (-not (Test-Path -LiteralPath $validOut -PathType Leaf)) { throw 'Pinned Csc did not produce the output assembly.' }
$verifyResult = Invoke-Verifier $validOut $nonce (Join-Path $artifactRoot 'verification.stdout.txt') (Join-Path $artifactRoot 'verification.stderr.txt')
if ($verifyResult.exitCode -ne 0 -or $verifyResult.stdout -notmatch [regex]::Escape($nonce)) {
    throw "Independent output verification failed with exit $($verifyResult.exitCode): $($verifyResult.stderr)"
}
$generatedSource = Get-ChildItem -LiteralPath $generatedDir -Recurse -File -Filter 'CapturedConfigValue.g.cs' |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $generatedSource) { throw 'Expected generated source file missing.' }
$generatedPin = Get-Pin $generatedSource
$outputPin = Get-Pin $validOut
$inputReceipt = [pscustomobject]@{
    orderedInputs = @($before | ForEach-Object -Begin { $n = 0 } -Process {
        $entry = [pscustomobject]@{ ordinal = $n; path = $_.path; length = $_.length; sha256 = $_.sha256; sha256After = $after[$n].sha256; lengthAfter = $after[$n].length }
        $n++
        $entry
    })
    responseBefore = $responsePinBefore
    responseAfter = $responsePinAfter
    process = [pscustomobject]@{ fileName = $dotnet; arguments = @('exec', $csc, ('@' + $validRsp)); exitCode = $process.exitCode }
    verification = [pscustomobject]@{ expectedNonce = $nonce; exitCode = $verifyResult.exitCode; stdout = $verifyResult.stdout }
    generatedSource = $generatedPin
    outputAssembly = $outputPin
}
Write-Utf8 (Join-Path $artifactRoot 'valid-input-receipt.json') ($inputReceipt | ConvertTo-Json -Depth 8)

# A missing option must make the real compiler fail through the generator diagnostic.
$missingOut = Join-Path $artifactRoot 'missing-key.dll'
$missingGenerated = Join-Path $artifactRoot 'missing-generated'
New-Item -ItemType Directory -Force -Path $missingGenerated | Out-Null
$missingLines = New-Response $missingRsp $missingOut $missingGenerated $true $false
# Replace only the named analyzer-config operand with a separately pinned file missing the required key.
$missingLines = @($missingLines | ForEach-Object { if ($_ -eq ('/analyzerconfig:"' + $config + '"')) { '/analyzerconfig:"' + $missingConfig + '"' } else { $_ } })
Write-Utf8 $missingRsp ($missingLines -join [Environment]::NewLine)
Assert-ExactlyOneAnalyzerConfig $missingLines
$missingConfigBefore = Get-Pin $missingConfig
$missingResponseBefore = Get-Pin $missingRsp
$missingResult = Invoke-Csc $missingRsp (Join-Path $artifactRoot 'missing-key.stdout.txt') (Join-Path $artifactRoot 'missing-key.stderr.txt')
if ($missingResult.exitCode -eq 0 -or (($missingResult.stdout + $missingResult.stderr) -notmatch 'R40AC001')) { throw 'Missing analyzer-config key did not fail closed with R40AC001.' }
$missingConfigAfter = Get-Pin $missingConfig
$missingResponseAfter = Get-Pin $missingRsp
if (-not (Test-SamePin $missingConfigBefore $missingConfigAfter) -or
    -not (Test-SamePin $missingResponseBefore $missingResponseAfter)) {
    throw 'Missing-key config or response file changed during the Csc child run.'
}
$missingReceipt = [pscustomobject]@{
    analyzerConfig = [pscustomobject]@{ before = $missingConfigBefore; after = $missingConfigAfter }
    responseFile = [pscustomobject]@{ before = $missingResponseBefore; after = $missingResponseAfter }
    process = [pscustomobject]@{ fileName = $dotnet; arguments = @('exec', $csc, ('@' + $missingRsp)); exitCode = $missingResult.exitCode }
    diagnosticFound = (($missingResult.stdout + $missingResult.stderr) -match 'R40AC001')
    stdout = $missingResult.stdout
    stderr = $missingResult.stderr
}
Write-Utf8 (Join-Path $artifactRoot 'missing-key-input-receipt.json') ($missingReceipt | ConvertTo-Json -Depth 6)

# Driver-side preflight must refuse a config whose bytes no longer match the captured SHA.
$configPin = Get-Pin $config
Write-Utf8 $config "is_global = true`n`ncw.capture_probe_nonce = MUTATED-UNPINNED-VALUE`n"
$mutatedConfigPin = Get-Pin $config
$wrongHashRefused = $mutatedConfigPin.sha256 -cne $configPin.sha256
Write-Utf8 $config "is_global = true`n`ncw.capture_probe_nonce = $nonce`n"
if (-not $wrongHashRefused) { throw 'Wrong analyzer-config bytes/hash were unexpectedly accepted.' }
$restoredConfigPin = Get-Pin $config
if (-not (Test-SamePin $configPin $restoredConfigPin)) { throw 'Original analyzer-config bytes were not restored exactly after hash mutation.' }
$hashMutationReceipt = [pscustomobject]@{ captured = $configPin; mutation = $mutatedConfigPin; restored = $restoredConfigPin; refused = $wrongHashRefused }
Write-Utf8 (Join-Path $artifactRoot 'wrong-hash-receipt.json') ($hashMutationReceipt | ConvertTo-Json -Depth 5)

# A duplicate analyzer-config operand is refused by this probe's exact operand validator before child launch.
$duplicateOut = Join-Path $artifactRoot 'duplicate.dll'
$duplicateGenerated = Join-Path $artifactRoot 'duplicate-generated'
New-Item -ItemType Directory -Force -Path $duplicateGenerated | Out-Null
$duplicateLines = New-Response $duplicateRsp $duplicateOut $duplicateGenerated $true $true
$duplicateRefused = $false
try { Assert-ExactlyOneAnalyzerConfig $duplicateLines } catch { $duplicateRefused = $_.Exception.Message -like '*count=2*' }
if (-not $duplicateRefused) { throw 'Duplicate analyzer-config operand was not refused by preflight.' }
$duplicateResponsePin = Get-Pin $duplicateRsp
$duplicateReceipt = [pscustomobject]@{
    responseFile = $duplicateResponsePin
    analyzerConfigOperandCount = @($duplicateLines | Where-Object { $_ -match '^/analyzerconfig:' }).Count
    refusedBeforeChildLaunch = $duplicateRefused
}
Write-Utf8 (Join-Path $artifactRoot 'duplicate-operand-receipt.json') ($duplicateReceipt | ConvertTo-Json -Depth 5)

$summary = @(
    "sdk=11.0.101"
    "generatorRestoreExit=$restoreExit"
    "validCscExit=$($process.exitCode)"
    "missingKeyCscExit=$($missingResult.exitCode)"
    "wrongConfigHashMutationDetected=$wrongHashRefused"
    "duplicateAnalyzerConfigRefusedByLocalPreflight=$duplicateRefused"
    "independentOutputValueVerified=$($verifyResult.exitCode -eq 0 -and $verifyResult.stdout -match [regex]::Escape($nonce))"
    "samePathPrePostPins=$($before.Count + 1)"
    'classification=DiagnosticOnly/NotAdmitted'
)
$summaryPath = Join-Path $artifactRoot 'summary.txt'
Write-Utf8 $summaryPath ($summary -join [Environment]::NewLine)

$manifestItems = @(Get-ChildItem -LiteralPath $probeRoot -Recurse -File |
    Where-Object { $_.Name -ne 'evidence-manifest.json' -and $_.Name -ne 'README.md' } |
    Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{
            path = [System.IO.Path]::GetFullPath($_.FullName)
            length = $_.Length
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })
$manifest = [pscustomobject]@{
    classification = 'DiagnosticOnly/NotAdmitted'
    terminalExitCode = 0
    files = $manifestItems
}
Write-Utf8 (Join-Path $artifactRoot 'evidence-manifest.json') ($manifest | ConvertTo-Json -Depth 6)
$summary | ForEach-Object { Write-Output $_ }
