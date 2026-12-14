using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CscProjectTargetAnalyzerCrosswalkV2;

namespace Fixtures;

public sealed class SyntheticRun
{
    public Pins Pins { get; set; } = null!;
    public Dictionary<string,byte[]> Documents { get; }=new(StringComparer.Ordinal);
    public Dictionary<string,byte[]> Blobs { get; }=new(StringComparer.Ordinal);
    private readonly List<byte[]> analyzers=[];
    private static string Hash(byte[] b)=>Convert.ToHexStringLower(SHA256.HashData(b));
    private static byte[] Json(object x)=>JsonSerializer.SerializeToUtf8Bytes(x);
    public static SyntheticRun Create(int cscCount=10,int projectRows=2,int finalCount=10,bool duplicateFirstContent=false)
    {
        var x=new SyntheticRun();
        byte[] sourceProject=System.Text.Encoding.UTF8.GetBytes("synthetic project source"); string projectSha=Hash(sourceProject);
        for(int i=0;i<cscCount;i++)x.analyzers.Add(Enumerable.Range(0,32+i).Select(n=>(byte)(n+i)).ToArray());
        if(duplicateFirstContent&&cscCount>1)x.analyzers[1]=x.analyzers[0].ToArray();
        var projectRowsJson=Enumerable.Range(0,projectRows).Select(i=>new {path=$"project/a{i}.dll",sha256=Hash(x.analyzers[i]),base64=Convert.ToBase64String(x.analyzers[i])}).ToArray();
        byte[] project=Json(new {schemaVersion="circuitweave.csharp-hls-sdk-project-capture/v7",status="CapturedSdkEvaluatedCompileItems",coverage="ProjectEvaluated",targetFramework="net11.0",configuration="Release",sdkVersion="11.0.101",projectSha256=projectSha,snapshot=new {coverage="ProjectEvaluated",projectSha256=projectSha,targetFramework="net11.0",generatorInputs=new {analyzers=projectRowsJson}}});
        x.Documents["project.json"]=project;
        var targets=new List<object>(); var rootRows=new List<object>(); var finalRows=new List<object>();
        object ImageRow(byte[] bytes,string path,string kind="Analyzer") { x.Blobs[path]=bytes; return new {itemKind=kind,itemIdentity=path,fullPath="C:\\sdk\\"+Path.GetFileName(path),capturedPath=path,byteLength=bytes.Length,sha256=Hash(bytes)}; }
        for(int i=0;i<3;i++) {
            int count=i==0?3:i==1?11:finalCount; var items=new List<object>();
            for(int j=0;j<count;j++) { int ai=(j+(i==2?0:0))%cscCount; bool isAnalyzer=true; byte[] b=x.analyzers[ai]; string path=$"inputs/phase{i}-{j}.bin"; var row=ImageRow(b,path,isAnalyzer?"Analyzer":"Other"); items.Add(row); if(i==2)finalRows.Add(row); }
            targets.Add(new {name=new[]{"ResolveLockFileAnalyzers","ResolveTargetingPackAssets","BeforeCoreCompile"}[i],startSequence=i*2+1,completionSequence=i*2+2,result="Success",exitCode=0,outputsComplete=true,items});
        }
        for(int i=0;i<cscCount;i++) rootRows.Add(ImageRow(x.analyzers[i],$"inputs/root-{i}.bin"));
        var claimRows=Enumerable.Range(0,cscCount).Select(i=>new {cscRootPath=$"C:\\sdk\\root-{i}.dll",cscRootByteLength=x.analyzers[i].Length,cscRootSha256=Hash(x.analyzers[i]),finalAnalyzerItemMatchCount=x.analyzers.Count(b=>Hash(b)==Hash(x.analyzers[i])),status="Complete",finalAnalyzerItem=new {itemKind="Analyzer",itemIdentity=$"C:\\sdk\\final-{i}.dll",fullPath=$"C:\\sdk\\final-{i}.dll",capturedPath=$"inputs/phase2-{i}.bin",byteLength=x.analyzers[i].Length,sha256=Hash(x.analyzers[i]),nuGetPackageId="",nuGetPackageVersion=""}}).ToArray();
        string argvSha=new string('b',64),responseSha=new string('c',64),node="emu8080.Core/net11.0/Release",run="synthetic-run";
        byte[] csc=Json(new {schema="circuitweave.8080-csc-input-capture/v1",projectSha256=projectSha,targetFramework="net11.0",configuration="Release",cscArgvSha256=argvSha,analyzers=x.analyzers.Select((b,i)=>new {Path=$"analyzer/{i}.dll",bytes=b.Length,Sha256=Hash(b)}).ToArray(),generatedSources=new {qualification="DiagnosticOnly",admission="NotAdmitted",generatorCallbackObservation="NotEstablished",acceptedZeroOutput="NotEstablished"}});
        x.Blobs["inputs/project"]=sourceProject;
        byte[] target=Json(new {schema="circuitweave.csharp-hls-csc-target-input-capture/v2",qualification="DiagnosticOnly",admission="NotAdmitted",captureBoundary="same-build-invocation",runId=run,nodeKey=node,project=new {path="project.csproj",capturedPath="inputs/project",byteLength=sourceProject.Length,sha256=projectSha},targetFramework="net11.0",configuration="Release",sdkVersion="11.0.101",targets,analyzerRootCrosswalk=new {schema="circuitweave.hardwarebridge.csc-final-analyzer-root-crosswalk/v1",qualification="DiagnosticOnly",admission="NotAdmitted",coverage="Complete",cscAnalyzerRootCount=cscCount,finalAnalyzerItemCount=finalCount,matchedRootCount=cscCount,missingRootCount=0,extraFinalAnalyzerItemCount=0,dependencyClosure="NotEstablished",sdkClosureComplete=false,rows=claimRows},cscInvocation=new {nodeKey=node,startSequence=7,pid=22144,childExitCode=0,responseSha256=responseSha,analyzerRootCount=cscCount,analyzerRoots=rootRows}});
        byte[] cross=Json(new {schema="circuitweave.8080-csc-analyzer-crosswalk-observation/v1",status="Refused",accepted=false,runId=run,projectSha256=projectSha,sdkProjectCaptureSha256=Hash(project),cscInputsManifestSha256=Hash(csc),cscArgvSha256=argvSha,generatorInputs=new {Status="Refused",Accepted=false,AnalyzerCoverage="Incomplete",DependencyClosure="NotEvaluated"}});
        string projectPath="project.json",targetPath="target.json",cscPath="csc.json",crossPath="cross.json";
        byte[] manifest=Json(new {schema="circuitweave.8080-captured-run/v7",runId=run,sdkProjectCapture=new {path=projectPath,bytes=project.Length,sha256=Hash(project)},cscTargetInputCapture=new {path=targetPath,bytes=target.Length,sha256=Hash(target)},cscInputs=new {path=cscPath,bytes=csc.Length,sha256=Hash(csc)},cscAnalyzerCrosswalk=new {path=crossPath,bytes=cross.Length,sha256=Hash(cross)},cscLaunchResponse=new {path="response.rsp",bytes=1,sha256=responseSha},cscArgv=new {path="argv.json",bytes=1,sha256=argvSha},cscManagedAssemblyLoadObservation=new {processId=22144}});
        x.Documents[projectPath]=project;x.Documents[targetPath]=target;x.Documents[cscPath]=csc;x.Documents[crossPath]=cross;x.Documents["manifest.json"]=manifest;
        PinnedBytes Pin(string path,byte[] b)=>new(path,b.Length,Hash(b));
        x.Pins=new(run,node,Pin("manifest.json",manifest),Pin(projectPath,project),Pin(targetPath,target),Pin(cscPath,csc),Pin(crossPath,cross));
        return x;
    }
    public bool Read(out Result? result,out string error)=>Reader.TryRead(Pins,Documents,Blobs,out result,out error);
    public void ReplaceTargetAndRepin(byte[] targetBytes)
    {
        Documents["target.json"]=targetBytes;
        JsonObject manifest=JsonNode.Parse(Documents["manifest.json"])!.AsObject();
        manifest["cscTargetInputCapture"]!["bytes"]=targetBytes.Length;
        manifest["cscTargetInputCapture"]!["sha256"]=Hash(targetBytes);
        byte[] manifestBytes=JsonSerializer.SerializeToUtf8Bytes(manifest);
        Documents["manifest.json"]=manifestBytes;
        Pins=Pins with {TargetCapture=new("target.json",targetBytes.Length,Hash(targetBytes)),Manifest=new("manifest.json",manifestBytes.Length,Hash(manifestBytes))};
    }
}
