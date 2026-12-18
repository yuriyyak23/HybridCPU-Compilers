$CwHardwareBridgeSourceRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$CwHardwareBridgeRepositoryRoot = [IO.Path]::GetFullPath((Join-Path $CwHardwareBridgeSourceRoot '..\..\..'))
$CwHardwareBridgeArtifactsRoot = Join-Path $CwHardwareBridgeRepositoryRoot 'artifacts\HardwareBridge\BuildCache'
$CwHardwareBridgeTempRoot = Join-Path $CwHardwareBridgeRepositoryRoot 'TempEnv\HardwareBridge'

function Get-CwHardwareBridgeTempPath {
    param([Parameter(Mandatory = $true)][string]$RelativePath)
    if ([IO.Path]::IsPathRooted($RelativePath)) { throw 'HardwareBridge temp path must be relative to the repository TempEnv directory.' }
    $path = [IO.Path]::GetFullPath((Join-Path $CwHardwareBridgeTempRoot $RelativePath))
    $prefix = $CwHardwareBridgeTempRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'HardwareBridge temp path escapes the configured repository TempEnv directory.'
    }
    return $path
}