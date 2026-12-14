param(
    [string] $PackageRoot = $PSScriptRoot,
    [string] $ManifestPath
)

$ErrorActionPreference = 'Stop'

try {
    $rootItem = Get-Item -LiteralPath $PackageRoot -Force
    if (-not $rootItem.PSIsContainer) { throw 'Package root is not a directory.' }
    if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Package root must not be a reparse point.'
    }
    $root = [System.IO.Path]::GetFullPath($rootItem.FullName)
    if (-not $ManifestPath) {
        $ManifestPath = Join-Path $root 'artifacts\r40\evidence-manifest.json'
    }
    $manifestFull = [System.IO.Path]::GetFullPath($ManifestPath)
    $rootPrefix = $root.TrimEnd([char[]]@('\', '/')) + [System.IO.Path]::DirectorySeparatorChar
    if (-not $manifestFull.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Manifest path escapes the package root.'
    }
    if (-not (Test-Path -LiteralPath $manifestFull -PathType Leaf)) { throw 'Evidence manifest is missing.' }

    $treeEntries = @(Get-ChildItem -LiteralPath $root -Force -Recurse)
    foreach ($entry in $treeEntries) {
        if (($entry.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Reparse points are not allowed in the probe package: $($entry.FullName)"
        }
    }

    $manifest = Get-Content -LiteralPath $manifestFull -Raw | ConvertFrom-Json
    $propertyNames = @($manifest.PSObject.Properties.Name)
    foreach ($required in @('classification', 'terminalExitCode', 'files')) {
        if ($propertyNames -notcontains $required) { throw "Manifest is missing required property '$required'." }
    }
    if ($manifest.classification -cne 'DiagnosticOnly/NotAdmitted') {
        throw "Unexpected manifest classification '$($manifest.classification)'."
    }
    if ($manifest.terminalExitCode -isnot [int] -or $manifest.terminalExitCode -ne 0) {
        throw 'Manifest terminalExitCode must be the integer 0.'
    }
    if ($manifest.files -isnot [System.Array] -or $manifest.files.Count -ne 70) {
        throw 'R40 evidence manifest must contain exactly 70 file records.'
    }

    $manifestPaths = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $normalizedRecords = [System.Collections.Generic.List[object]]::new()
    foreach ($record in $manifest.files) {
        $names = @($record.PSObject.Properties.Name)
        foreach ($required in @('path', 'length', 'sha256')) {
            if ($names -notcontains $required) { throw "File record is missing '$required'." }
        }
        if ($record.path -isnot [string] -or -not [System.IO.Path]::IsPathRooted($record.path)) {
            throw 'Manifest file paths must be absolute strings.'
        }
        if ($record.length -isnot [long] -and $record.length -isnot [int]) {
            throw "Invalid file length for '$($record.path)'."
        }
        if ($record.length -lt 0) { throw "Negative file length for '$($record.path)'." }
        if ($record.sha256 -isnot [string] -or $record.sha256 -cnotmatch '^[0-9a-f]{64}$') {
            throw "Invalid lowercase SHA-256 for '$($record.path)'."
        }

        $fullPath = [System.IO.Path]::GetFullPath($record.path)
        if (-not $fullPath.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Manifest path escapes the package root: $($record.path)"
        }
        if (-not $manifestPaths.Add($fullPath)) { throw "Duplicate normalized manifest path: $fullPath" }
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) { throw "Manifest file is missing: $fullPath" }
        $file = Get-Item -LiteralPath $fullPath -Force
        if (($file.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Manifest file is a reparse point: $fullPath"
        }
        if ($file.Length -ne [long]$record.length) {
            throw "Length mismatch for '$fullPath': expected $($record.length), actual $($file.Length)."
        }
        $actualSha = (Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualSha -cne $record.sha256) { throw "SHA-256 mismatch for '$fullPath'." }
        $normalizedRecords.Add([pscustomobject]@{ Path = $fullPath; Length = $file.Length; Sha256 = $actualSha })
    }

    $verifierPath = [System.IO.Path]::GetFullPath($PSCommandPath)
    $listedVerifier = $manifestPaths.Contains($verifierPath)
    $actualFiles = @($treeEntries | Where-Object { -not $_.PSIsContainer } | ForEach-Object {
        [System.IO.Path]::GetFullPath($_.FullName)
    } | Where-Object {
        $_ -ine $manifestFull -and
        [System.IO.Path]::GetFileName($_) -ine 'README.md' -and
        ($listedVerifier -or $_ -ine $verifierPath)
    })
    if ($actualFiles.Count -ne $manifestPaths.Count) {
        throw "Manifest/package file count differs: manifest=$($manifestPaths.Count), package=$($actualFiles.Count)."
    }
    foreach ($path in $actualFiles) {
        if (-not $manifestPaths.Contains($path)) { throw "Unmanifested package file: $path" }
    }

    Write-Output "R40_EVIDENCE_MANIFEST=PASS; files=$($manifestPaths.Count); mismatches=0; classification=$($manifest.classification); terminalExitCode=0"
    exit 0
}
catch {
    [Console]::Error.WriteLine("R40_EVIDENCE_MANIFEST=REFUSED; reason=$($_.Exception.Message)")
    exit 1
}
