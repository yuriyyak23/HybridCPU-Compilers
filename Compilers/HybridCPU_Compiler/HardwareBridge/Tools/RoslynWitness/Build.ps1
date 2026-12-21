$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$root='C:/Program Files/dotnet'
$sdk="$root/sdk/11.0.101"
$compiler="$sdk/Roslyn/bincore"
$hbRoot = if ($env:CW_HB_REPOSITORY) { $env:CW_HB_REPOSITORY } else { Join-Path ([Environment]::GetFolderPath("Desktop")) "HybridCPU Compilers" }
$hb=Join-Path $hbRoot 'artifacts/HardwareBridge/BuildCache/bin/HardwareBridge.CSharpCapture/HardwareBridge.CSharpCapture.dll'
foreach ($part in 'csc','Microsoft.CodeAnalysis','Microsoft.CodeAnalysis.CSharp') {
  if ((Get-Item "$compiler/$part.dll").VersionInfo.ProductVersion -ne '5.12.0-1.26569.104+d203efbcc95e6e682202de9bfe890a1bfd20a3f9') { throw "SDK mismatch: $part" }
}
if ((Get-FileHash $hb).Hash -ne '391700ca70752cb7dbd874b5bde7c41cf9ac66c74e1c0f6ebcb5f6eec41bc367') { throw 'Review changed HB binary before updating the diagnostic pin.' }
New-Item bin,obj -ItemType Directory -Force | Out-Null
Copy-Item $hb bin -Force
$fx=Get-ChildItem "$root/packs/Microsoft.NETCore.App.Ref/11.0.1/ref/net11.0/*.dll"
$base=@('/nostdlib+','/optimize+','/unsafe+','/nullable:enable','/langversion:preview','/warn:4','/nowarn:RSEXPERIMENTAL006','/deterministic','/define:NET,NETCOREAPP,NETCOREAPP3_1_OR_GREATER,NET5_0_OR_GREATER,NET6_0_OR_GREATER,NET7_0_OR_GREATER,NET8_0_OR_GREATER,NET9_0_OR_GREATER,NET10_0_OR_GREATER,NET11_0_OR_GREATER,COMPILERCORE')+@($fx|ForEach-Object {'/r:"'+$_.FullName+'"'})
$base+='/analyzer:"C:/Program Files/dotnet/packs/Microsoft.NETCore.App.Ref/11.0.1/analyzers/dotnet/cs/System.Text.RegularExpressions.Generator.dll"'
$base += '/pathmap:"' + $PSScriptRoot + '=/_/roslyn"'
function Build-CompilerPart($name,$dirs,$refs,$res,$ns) {
  $list=$base+@("/out:bin/$name.dll")
  $list+=if($name -eq 'csc'){'/target:exe'}else{'/target:library'}
  foreach($ref in $refs){$list+="/r:bin/$ref.dll"}
  $code=@('[assembly:System.Reflection.AssemblyVersion("5.12.0.0")]','[assembly:System.Reflection.AssemblyInformationalVersion("5.12.0-cw+a8dd230136b9707f97901fe1ace580a8f8e5eaa5")]')
  $code+='[assembly:Microsoft.CodeAnalysis.CommitHashAttribute("a8dd230136b9707f97901fe1ace580a8f8e5eaa5")]'
  if($res){
    $code+='[assembly:System.Runtime.CompilerServices.InternalsVisibleTo("csc")]'
    if($res -eq 'CodeAnalysisResources'){
      $code+='[assembly:System.Runtime.CompilerServices.InternalsVisibleTo("Microsoft.CodeAnalysis.CSharp")]'
      $list+='/resource:src/Compilers/Core/Portable/Resources/default.win32manifest,Microsoft.CodeAnalysis.Resources.default.win32manifest'
      $list+='CwWitness.cs'
    }
    $code+="namespace $ns { internal static class $res { internal static System.Globalization.CultureInfo? Culture {get;set;} internal static System.Resources.ResourceManager ResourceManager {get;} = new System.Resources.ResourceManager(`"$ns.$res`",typeof($res).Assembly);"
    $xml=[xml](Get-Content "$($dirs[0])/$res.resx" -Raw)
    $writer=[Resources.ResourceWriter]::new("$PSScriptRoot/obj/$res.resources")
    foreach($row in $xml.root.data){
      $key=$row.GetAttribute('name')
      $writer.AddResource($key,$row.SelectSingleNode('value').InnerText)
      $code+="internal static string @$key => ResourceManager.GetString(`"$key`",Culture)!;"
    }
    $writer.Dispose()
    $code+='}}'
    $list+="/resource:obj/$res.resources,$ns.$res.resources"
  }
  $code|Set-Content "obj/$name.cs"
  $list+="obj/$name.cs"
  foreach($dir in $dirs){$list+=@(Get-ChildItem $dir -Recurse -Filter *.cs -File|ForEach-Object {'"'+$_.FullName+'"'})}
  $list|Set-Content "obj/$name.rsp"
  & "$root/dotnet.exe" "$compiler/csc.dll" /noconfig "@obj/$name.rsp"
  if($LASTEXITCODE){exit $LASTEXITCODE}
}
Build-CompilerPart Microsoft.CodeAnalysis @('src/Compilers/Core/Portable','src/Compilers/Core/AnalyzerDriver','src/Dependencies/CodeAnalysis.Debugging','src/Dependencies/PooledObjects','src/Dependencies/Collections','src/Dependencies/Contracts') @('HardwareBridge.CSharpCapture') CodeAnalysisResources Microsoft.CodeAnalysis
Build-CompilerPart Microsoft.CodeAnalysis.CSharp @('src/Compilers/CSharp/Portable','src/Compilers/CSharp/CSharpAnalyzerDriver') @('Microsoft.CodeAnalysis') CSharpResources Microsoft.CodeAnalysis.CSharp
$files=([xml](Get-Content src/Compilers/CSharp/csc/CscCommandLine.projitems -Raw)).Project.ItemGroup.Compile.Include | ForEach-Object { $_.Replace('$(MSBuildThisFileDirectory)','src/Compilers/CSharp/csc/') }
Build-CompilerPart csc $files @('Microsoft.CodeAnalysis','Microsoft.CodeAnalysis.CSharp')
$runtime=Get-Content "$compiler/csc.runtimeconfig.json" -Raw | ConvertFrom-Json
$runtime.runtimeOptions.tfm='net11.0'
$runtime.runtimeOptions.rollForward='Disable'
$runtime|ConvertTo-Json -Depth 6 | Set-Content bin/csc.runtimeconfig.json
Add-Type -Path "$sdk/Microsoft.NET.HostModel.dll"
$hostTemplate="$root/packs/Microsoft.NETCore.App.Host.win-x64/11.0.1/runtimes/win-x64/native/apphost.exe"
[Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost($hostTemplate,"$PSScriptRoot/obj/csc.exe",'csc.dll',$false,"$PSScriptRoot/bin/csc.dll",$false,$false,$null)
Copy-Item obj/csc.exe bin -Force
Get-ChildItem bin -File | Sort-Object Name | ForEach-Object { (Get-FileHash $_.FullName).Hash.ToLowerInvariant()+'  '+$_.Name } | Set-Content SHA256SUMS
