$ErrorActionPreference = 'Stop'
$selfTestRoot = (Resolve-Path $PSScriptRoot).Path
$hbRoot = (Resolve-Path (Join-Path $selfTestRoot '..\..')).Path
$probeRoot = Join-Path $hbRoot 'TempEnv\r40-csc-analyzerconfig-consumption-probe'
$verifier = Join-Path $probeRoot 'Verify-Probe.ps1'
$sourceManifest = Join-Path $probeRoot 'artifacts\r40\evidence-manifest.json'
$sourceRoot = [System.IO.Path]::GetFullPath($probeRoot)
$scratchParent = [System.IO.Path]::GetFullPath($env:TEMP)
$scratchRoot = Join-Path $scratchParent ('r40-manifest-verifier-selftest-' + [guid]::NewGuid().ToString('N'))

if (-not (Test-Path -LiteralPath $verifier -PathType Leaf) -or
    -not (Test-Path -LiteralPath $sourceManifest -PathType Leaf)) {
    throw 'R40 verifier or retained manifest is missing.'
}
New-Item -ItemType Directory -Path $scratchRoot | Out-Null
$scratchFull = [System.IO.Path]::GetFullPath($scratchRoot)
$scratchPrefix = $scratchParent.TrimEnd([char]92, [char]47) + [System.IO.Path]::DirectorySeparatorChar
if (-not $scratchFull.StartsWith($scratchPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Self-test scratch directory escaped the system temp root.'
}

function New-DisposableCopy([string] $caseName) {
    $caseRoot = Join-Path $scratchRoot $caseName
    New-Item -ItemType Directory -Path $caseRoot | Out-Null
    Get-ChildItem -LiteralPath $sourceRoot -Force | Copy-Item -Destination $caseRoot -Recurse -Force
    $manifestPath = Join-Path $caseRoot 'artifacts\r40\evidence-manifest.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    foreach ($record in $manifest.files) {
        $sourceUri = [Uri]::new(($sourceRoot.TrimEnd([char]92, [char]47) + [System.IO.Path]::DirectorySeparatorChar))
        $fileUri = [Uri]::new([System.IO.Path]::GetFullPath($record.path))
        $relative = [Uri]::UnescapeDataString($sourceUri.MakeRelativeUri($fileUri).ToString()).Replace('/', [System.IO.Path]::DirectorySeparatorChar)
        if ($relative -eq '..' -or $relative.StartsWith('..' + [System.IO.Path]::DirectorySeparatorChar,
                [StringComparison]::OrdinalIgnoreCase) -or [System.IO.Path]::IsPathRooted($relative)) {
            throw "Source manifest path escaped before copy: $($record.path)"
        }
        $record.path = [System.IO.Path]::GetFullPath((Join-Path $caseRoot $relative))
    }
    [System.IO.File]::WriteAllText($manifestPath,
        ($manifest | ConvertTo-Json -Depth 6), [System.Text.UTF8Encoding]::new($false))
    return [pscustomobject]@{ Root = $caseRoot; Manifest = $manifest; ManifestPath = $manifestPath }
}

function Invoke-Check($case, [bool] $ExpectPass, [string] $Name) {
    $caseVerifier = Join-Path $case.Root 'Verify-Probe.ps1'
    $savedErrorActionPreference = $ErrorActionPreference
    try {
        # Windows PowerShell can promote native stderr records under Stop; expected
        # refusal diagnostics must remain observable without aborting this harness.
        $ErrorActionPreference = 'Continue'
        $output = & powershell -NoProfile -ExecutionPolicy Bypass -File $caseVerifier -PackageRoot $case.Root 2>&1
        $exitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $savedErrorActionPreference
    }
    if ($ExpectPass -and $exitCode -ne 0) {
        throw "$Name should pass, got exit ${exitCode}: $($output -join ' ')"
    }
    if (-not $ExpectPass -and ($exitCode -eq 0 -or ($output -join ' ') -notmatch 'R40_EVIDENCE_MANIFEST=REFUSED')) {
        throw "$Name should refuse, got exit ${exitCode}: $($output -join ' ')"
    }
    Write-Output "$Name=$exitCode"
}

try {
    $baseline = New-DisposableCopy 'baseline'
    Invoke-Check $baseline $true 'baseline'

    $mutation = New-DisposableCopy 'mutation'
    $mutationPath = $mutation.Manifest.files[0].path
    [System.IO.File]::AppendAllText($mutationPath, 'x', [System.Text.UTF8Encoding]::new($false))
    Invoke-Check $mutation $false 'shaMutation'

    $duplicate = New-DisposableCopy 'duplicate'
    $duplicate.Manifest.files[1].path = $duplicate.Manifest.files[0].path
    [System.IO.File]::WriteAllText($duplicate.ManifestPath,
        ($duplicate.Manifest | ConvertTo-Json -Depth 6), [System.Text.UTF8Encoding]::new($false))
    Invoke-Check $duplicate $false 'duplicatePath'

    $traversal = New-DisposableCopy 'traversal'
    $outsidePath = Join-Path (Split-Path -Parent $traversal.Root) 'outside-probe-file.bin'
    $traversal.Manifest.files[0].path = [System.IO.Path]::GetFullPath($outsidePath)
    [System.IO.File]::WriteAllText($traversal.ManifestPath,
        ($traversal.Manifest | ConvertTo-Json -Depth 6), [System.Text.UTF8Encoding]::new($false))
    Invoke-Check $traversal $false 'pathTraversal'

    $missing = New-DisposableCopy 'missing'
    Remove-Item -LiteralPath $missing.Manifest.files[0].path -Force
    Invoke-Check $missing $false 'missingFile'

    $extra = New-DisposableCopy 'extra'
    [System.IO.File]::WriteAllText((Join-Path $extra.Root 'unmanifested.bin'), 'extra',
        [System.Text.UTF8Encoding]::new($false))
    Invoke-Check $extra $false 'unmanifestedFile'

    $junctionTarget = $baseline.Root
    $junctionRoot = Join-Path $scratchRoot 'root-junction'
    $junctionCreated = $false
    try {
        New-Item -ItemType Junction -Path $junctionRoot -Target $junctionTarget -ErrorAction Stop | Out-Null
        $junctionCreated = $true
    }
    catch {
        Write-Output 'rootReparsePoint=SKIP (junction creation unavailable)'
    }
    if ($junctionCreated) {
        try {
            $junctionCase = [pscustomobject]@{ Root = $junctionRoot }
            Invoke-Check $junctionCase $false 'rootReparsePoint'
        }
        finally {
            if (Test-Path -LiteralPath $junctionRoot) {
                [System.IO.Directory]::Delete($junctionRoot)
            }
        }
    }

    Write-Output 'R40_MANIFEST_SELFTEST=PASS; negativeCases=6; rootReparse=checked-or-skipped; retainedPackageMutated=false'
}
finally {
    if (Test-Path -LiteralPath $scratchFull) {
        $resolvedScratch = [System.IO.Path]::GetFullPath((Resolve-Path -LiteralPath $scratchFull).Path)
        if ($resolvedScratch.StartsWith($scratchPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $resolvedScratch -Recurse -Force
        }
    }
}
