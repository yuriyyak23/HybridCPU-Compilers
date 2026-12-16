$CwHardwareBridgeSourceRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$CwHardwareBridgeHwEnvRoot = [IO.Path]::GetFullPath((Join-Path $CwHardwareBridgeSourceRoot '..\..\..\HWEnv'))
$CwHardwareBridgeArtifactsRoot = Join-Path $CwHardwareBridgeHwEnvRoot 'Artifacts\HardwareBridge\BuildCache'
$CwHardwareBridgeTempRoot = Join-Path $CwHardwareBridgeHwEnvRoot 'TempEnv\HardwareBridge'

function Get-CwHardwareBridgeTempPath {
    param([Parameter(Mandatory = $true)][string]$RelativePath)
    if ([IO.Path]::IsPathRooted($RelativePath)) { throw 'HardwareBridge temp path must be relative to HWEnv.' }
    $path = [IO.Path]::GetFullPath((Join-Path $CwHardwareBridgeTempRoot $RelativePath))
    $prefix = $CwHardwareBridgeTempRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'HardwareBridge temp path escapes the configured HWEnv root.'
    }
    return $path
}