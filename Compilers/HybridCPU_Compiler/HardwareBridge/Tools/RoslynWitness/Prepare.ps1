[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Destination,
    [string]$Archive
)
$ErrorActionPreference = 'Stop'
$revision = 'a8dd230136b9707f97901fe1ace580a8f8e5eaa5'
$expected = '0BEB326F8AB474AA9F37F6B90D182DF6C089C012DE7FD4471386FEDAB80D2111'
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (Test-Path -LiteralPath $destinationPath) { throw 'Choose a new directory outside any repository.' }
New-Item -ItemType Directory -Path $destinationPath | Out-Null
if (!$Archive) {
    $Archive = Join-Path $destinationPath 'source.zip'
    Invoke-WebRequest "https://codeload.github.com/dotnet/roslyn/zip/$revision" -OutFile $Archive
}
if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $expected) { throw 'Unexpected Roslyn archive.' }
$paths = @('License.txt','src/Compilers/Core/Portable','src/Compilers/Core/AnalyzerDriver',
    'src/Compilers/CSharp/Portable','src/Compilers/CSharp/CSharpAnalyzerDriver',
    'src/Compilers/CSharp/csc','src/Compilers/Shared','src/Dependencies/CodeAnalysis.Debugging',
    'src/Dependencies/Collections','src/Dependencies/Contracts','src/Dependencies/PooledObjects')
$members = $paths | ForEach-Object { "roslyn-$revision/$_" }
tar.exe -xf $Archive -C $destinationPath --strip-components 1 @members
if ($LASTEXITCODE) { throw 'Source extraction failed.' }
git -C $destinationPath apply --whitespace=nowarn "$PSScriptRoot/Roslyn.patch"
if ($LASTEXITCODE) { throw 'Roslyn patches did not apply.' }
git -C $destinationPath apply --whitespace=nowarn "$PSScriptRoot/CallbackActions.patch"
if ($LASTEXITCODE) { throw 'Roslyn callback patch did not apply.' }
foreach ($name in 'Build.ps1','Witness.proj','CwWitness.cs') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $destinationPath
}
