using System.Security.Cryptography;
using System.Text.Json;

namespace CscProjectTargetAnalyzerCrosswalkV2;

public sealed record PinnedBytes(string Path, long Length, string Sha256);
public sealed record Pins(string RunId, string NodeKey, PinnedBytes Manifest, PinnedBytes ProjectCapture,
    PinnedBytes TargetCapture, PinnedBytes CscCapture, PinnedBytes ExistingCrosswalk);
public sealed record AnalyzerRelation(string Sha256, long ByteLength, string Relation, int FinalMultiplicity, int ProjectMultiplicity);
public sealed record Result(string Qualification, string Admission, string DependencyClosure,
    string Callbacks, string AcceptedZeroOutput, string ExistingCrosswalkStatus, bool ExistingCrosswalkAccepted,
    int ProjectEvaluatedRows, int FinalTargetAnalyzerRows, int CscRoots, IReadOnlyList<AnalyzerRelation> Relations);

/// <summary>Read-only diagnostic reconciliation. It never admits evidence or establishes closure.</summary>
public static class Reader
{
    public static bool TryRead(Pins pins, IReadOnlyDictionary<string, byte[]> documents,
        IReadOnlyDictionary<string, byte[]> blobs, out Result? result, out string error)
    {
        result = null; error = "";
        try
        {
            if (pins is null || documents is null || blobs is null || string.IsNullOrWhiteSpace(pins.RunId) || string.IsNullOrWhiteSpace(pins.NodeKey) ||
                pins.Manifest is null || pins.ProjectCapture is null || pins.TargetCapture is null || pins.CscCapture is null || pins.ExistingCrosswalk is null ||
                string.IsNullOrWhiteSpace(pins.Manifest.Path) || string.IsNullOrWhiteSpace(pins.ProjectCapture.Path) || string.IsNullOrWhiteSpace(pins.TargetCapture.Path) || string.IsNullOrWhiteSpace(pins.CscCapture.Path) || string.IsNullOrWhiteSpace(pins.ExistingCrosswalk.Path) ||
                pins.Manifest.Sha256 is null || pins.ProjectCapture.Sha256 is null || pins.TargetCapture.Sha256 is null || pins.CscCapture.Sha256 is null || pins.ExistingCrosswalk.Sha256 is null)
                return Refuse("Missing external pins or input maps.", out result, out error);
            if(documents.Any(pair=>pair.Value is null)||blobs.Any(pair=>pair.Value is null)) return Refuse("Input maps contain a null byte array.",out result,out error);
            documents=documents.ToDictionary(pair=>pair.Key,pair=>pair.Value.ToArray(),StringComparer.Ordinal);
            blobs=blobs.ToDictionary(pair=>pair.Key,pair=>pair.Value.ToArray(),StringComparer.Ordinal);
            byte[] manifestBytes = GetPinned(pins.Manifest, documents);
            byte[] projectBytes = GetPinned(pins.ProjectCapture, documents);
            byte[] targetBytes = GetPinned(pins.TargetCapture, documents);
            byte[] cscBytes = GetPinned(pins.CscCapture, documents);
            byte[] crosswalkBytes = GetPinned(pins.ExistingCrosswalk, documents);
            using JsonDocument manifestDoc = Parse(manifestBytes); using JsonDocument projectDoc = Parse(projectBytes);
            using JsonDocument targetDoc = Parse(targetBytes); using JsonDocument cscDoc = Parse(cscBytes);
            using JsonDocument crossDoc = Parse(crosswalkBytes);
            JsonElement manifest = manifestDoc.RootElement, project = projectDoc.RootElement, target = targetDoc.RootElement,
                csc = cscDoc.RootElement, cross = crossDoc.RootElement;
            Require(Text(manifest,"schema")=="circuitweave.8080-captured-run/v7" && Text(manifest,"runId")==pins.RunId,"Manifest schema/run mismatch.");
            Require(ManifestRef(manifest,"sdkProjectCapture",pins.ProjectCapture) && ManifestRef(manifest,"cscTargetInputCapture",pins.TargetCapture) && ManifestRef(manifest,"cscInputs",pins.CscCapture) && ManifestRef(manifest,"cscAnalyzerCrosswalk",pins.ExistingCrosswalk),"Manifest artifact reference differs from externally pinned path, length, digest.");
            Require(Text(project,"schemaVersion")=="circuitweave.csharp-hls-sdk-project-capture/v7" && Text(project,"status")=="CapturedSdkEvaluatedCompileItems" && Text(project,"coverage")=="ProjectEvaluated","Unsupported/non-project-evaluated SDK capture.");
            Require(Text(target,"schema")=="circuitweave.csharp-hls-csc-target-input-capture/v2" && Text(target,"qualification")=="DiagnosticOnly" && Text(target,"admission")=="NotAdmitted" && Text(target,"captureBoundary")=="same-build-invocation","Unsupported target capture boundary/status.");
            Require(Text(csc,"schema")=="circuitweave.8080-csc-input-capture/v1","Unsupported actual Csc schema.");
            string projectSha=Text(project,"projectSha256"), tfm=Text(project,"targetFramework"), config=Text(project,"configuration"), sdk=Text(project,"sdkVersion");
            Require(Text(target,"runId")==pins.RunId && Text(target,"nodeKey")==pins.NodeKey && Text(target,"targetFramework")==tfm && Text(target,"configuration")==config && Text(target,"sdkVersion")==sdk,"Target capture run/node/config/TFM/SDK mismatch.");
            Require(Text(csc,"projectSha256")==projectSha && Text(csc,"targetFramework")==tfm && Text(csc,"configuration")==config && Text(project,"projectSha256")==Text(project.GetProperty("snapshot"),"projectSha256"),"Project/Csc content identity mismatch.");
            JsonElement targetProject=target.GetProperty("project"); string targetProjectImage=Text(targetProject,"capturedPath"); byte[] projectImage=GetBlob(targetProjectImage,Int(targetProject,"byteLength"),Text(targetProject,"sha256"),blobs);
            Require(Hash(projectImage)==projectSha,"Target captured project bytes do not match the project capture SHA.");
            JsonElement projRows=project.GetProperty("snapshot").GetProperty("generatorInputs").GetProperty("analyzers");
            var projectKeys=new List<string>();
            foreach(JsonElement row in projRows.EnumerateArray()) { byte[] b=Convert.FromBase64String(Text(row,"base64")); string sha=Hash(b); Require(sha==Text(row,"sha256"),"Nested ProjectEvaluated analyzer bytes/hash mismatch."); projectKeys.Add(Key(b.Length,sha)); }
            JsonElement targets=target.GetProperty("targets"); JsonElement? final=null; int before=0; var phaseNames=new List<string>();
            int priorCompletion=0;
            foreach(JsonElement phase in targets.EnumerateArray()) {
                string n=Text(phase,"name"); phaseNames.Add(n); int start=Int(phase,"startSequence"), done=Int(phase,"completionSequence");
                Require(start>priorCompletion && done>start && Text(phase,"result")=="Success" && phase.GetProperty("outputsComplete").GetBoolean(),"Target phase order/completion invalid."); priorCompletion=done;
                if(n=="BeforeCoreCompile") { before++; final=phase; }
            }
            Require(phaseNames.SequenceEqual(new[]{"ResolveLockFileAnalyzers","ResolveTargetingPackAssets","BeforeCoreCompile"},StringComparer.Ordinal)&&before==1&&final.HasValue,"Required target boundary is missing, duplicated, reordered, or unexpected.");
            var finalRows=new List<string>(); var finalAnalyzerPaths=new Dictionary<string,string>(StringComparer.Ordinal); var referencedImages=new HashSet<string>(StringComparer.Ordinal){targetProjectImage};
            foreach(JsonElement phase in targets.EnumerateArray()) foreach(JsonElement row in phase.GetProperty("items").EnumerateArray()) {
                string path=Text(row,"capturedPath"); byte[] b=GetBlob(path,Int(row,"byteLength"),Text(row,"sha256"),blobs); Require(referencedImages.Add(path),"Duplicate captured image path.");
                if(Text(phase,"name")=="BeforeCoreCompile"&&Text(row,"itemKind")=="Analyzer") { string key=Key(b.Length,Hash(b)); finalRows.Add(key); finalAnalyzerPaths[path]=key; }
            }
            JsonElement inv=target.GetProperty("cscInvocation"); JsonElement responseRef=manifest.GetProperty("cscLaunchResponse"), argvRef=manifest.GetProperty("cscArgv");
            JsonElement loadObs=manifest.GetProperty("cscManagedAssemblyLoadObservation");
            Require(Text(inv,"nodeKey")==pins.NodeKey && Int(inv,"pid")==Int(loadObs,"processId") && Int(inv,"childExitCode")==0 && Int(inv,"startSequence")>priorCompletion && Text(inv,"responseSha256")==Text(responseRef,"sha256") && Text(csc,"cscArgvSha256")==Text(argvRef,"sha256"),"Actual Csc process/invocation/response and argv manifest joins mismatch.");
            JsonElement roots=inv.GetProperty("analyzerRoots"), cscRows=csc.GetProperty("analyzers"); Require(roots.GetArrayLength()==cscRows.GetArrayLength() && Int(inv,"analyzerRootCount")==roots.GetArrayLength(),"Csc root inventory count mismatch.");
            var rootKeys=new List<string>();
            foreach(JsonElement row in roots.EnumerateArray()) { string path=Text(row,"capturedPath"); byte[] b=GetBlob(path,Int(row,"byteLength"),Text(row,"sha256"),blobs); Require(referencedImages.Add(path),"Duplicate captured image path."); rootKeys.Add(Key(b.Length,Hash(b))); }
            Require(rootKeys.Count==finalRows.Count && MultisetEqual(rootKeys,finalRows),"BeforeCoreCompile Analyzer multiset differs from actual Csc roots.");
            Require(blobs.Keys.All(SafePath) && blobs.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(referencedImages),"Unexpected, unsafe, or unreferenced retained byte images.");
            JsonElement claim=target.GetProperty("analyzerRootCrosswalk"); Require(Text(claim,"schema")=="circuitweave.hardwarebridge.csc-final-analyzer-root-crosswalk/v1" && Text(claim,"coverage")=="Complete" && Text(claim,"dependencyClosure")=="NotEstablished" && !claim.GetProperty("sdkClosureComplete").GetBoolean() && Int(claim,"cscAnalyzerRootCount")==rootKeys.Count && Int(claim,"finalAnalyzerItemCount")==finalRows.Count && Int(claim,"matchedRootCount")==rootKeys.Count && Int(claim,"missingRootCount")==0 && Int(claim,"extraFinalAnalyzerItemCount")==0,"Embedded crosswalk claim inconsistent with independently reconciled final roots.");
            JsonElement claimRows=claim.GetProperty("rows"); Require(claimRows.GetArrayLength()==rootKeys.Count,"Embedded root crosswalk row count is inconsistent."); int claimIndex=0;
            foreach(JsonElement cr in claimRows.EnumerateArray()) { string key=rootKeys[claimIndex]; string[] pieces=key.Split(':'); int finalMultiplicity=finalRows.Count(x=>x==key); JsonElement finalItem=cr.GetProperty("finalAnalyzerItem"); string claimedPath=Text(finalItem,"capturedPath"); Require(Text(cr,"status")=="Complete"&&Text(cr,"cscRootSha256")==pieces[1]&&Int(cr,"cscRootByteLength")==int.Parse(pieces[0])&&Int(cr,"finalAnalyzerItemMatchCount")==finalMultiplicity&&Text(finalItem,"itemKind")=="Analyzer"&&Text(finalItem,"sha256")==pieces[1]&&Int(finalItem,"byteLength")==int.Parse(pieces[0])&&finalAnalyzerPaths.TryGetValue(claimedPath,out string? claimedKey)&&claimedKey==key,"Embedded per-root crosswalk row is inconsistent with observed final-phase item bytes/path."); claimIndex++; }
            Require(Text(cross,"schema")=="circuitweave.8080-csc-analyzer-crosswalk-observation/v1" && Text(cross,"status")=="Refused" && !cross.GetProperty("accepted").GetBoolean() && Text(cross,"runId")==pins.RunId && Text(cross,"sdkProjectCaptureSha256")==pins.ProjectCapture.Sha256 && Text(cross,"cscInputsManifestSha256")==pins.CscCapture.Sha256 && Text(cross,"projectSha256")==projectSha,"Existing manifest crosswalk status or joins changed.");
            JsonElement nested=cross.GetProperty("generatorInputs"); Require(Text(nested,"Status")=="Refused"&&!nested.GetProperty("Accepted").GetBoolean()&&Text(nested,"AnalyzerCoverage")=="Incomplete"&&Text(nested,"DependencyClosure")=="NotEvaluated","Nested external project crosswalk refusal changed.");
            JsonElement generated=csc.GetProperty("generatedSources"); Require(Text(generated,"qualification")=="DiagnosticOnly"&&Text(generated,"admission")=="NotAdmitted"&&Text(generated,"generatorCallbackObservation")=="NotEstablished"&&Text(generated,"acceptedZeroOutput")=="NotEstablished","Generator execution/zero-output status was promoted or changed.");
            JsonElement actualAnalyzers=csc.GetProperty("analyzers"); int ai=0;
            foreach(JsonElement a in actualAnalyzers.EnumerateArray()) { Require(Int(a,"bytes")==int.Parse(rootKeys[ai].Split(':')[0])&&Text(a,"Sha256")==rootKeys[ai].Split(':')[1],"Actual Csc analyzer rows differ from observed Csc roots/order."); ai++; }
            var relations=new List<AnalyzerRelation>();
            foreach(string k in rootKeys.Distinct(StringComparer.Ordinal)) { var ss=k.Split(':'); int pc=projectKeys.Count(x=>x==k), fc=finalRows.Count(x=>x==k); string relation=fc!=1||pc>1?"Ambiguous":pc==1?"MatchedAtProjectEvaluated":"AbsentFromProjectEvaluatedButMatchedAtFinalTarget"; relations.Add(new(ss[1],long.Parse(ss[0]),relation,fc,pc)); }
            result=new("DiagnosticOnly","NotAdmitted","NotEstablished","NotEstablished","NotEstablished",Text(cross,"status"),false,projectKeys.Count,finalRows.Count,rootKeys.Count,relations);
            return true;
        }
        catch(Exception ex) when(ex is JsonException or InvalidDataException or FormatException or InvalidOperationException or KeyNotFoundException or OverflowException or ArgumentException) { return Refuse(ex.Message,out result,out error); }
    }
    private static byte[] GetPinned(PinnedBytes p,IReadOnlyDictionary<string,byte[]> docs) { Require(SafePath(p.Path)&&p.Length>0&&IsSha(p.Sha256),"Pinned document metadata is malformed."); if(!docs.TryGetValue(p.Path,out byte[]? b)) throw new InvalidDataException("Pinned document is missing."); Require(b.LongLength==p.Length&&Hash(b)==p.Sha256,"Pinned document byte length/SHA mismatch."); return b; }
    private static byte[] GetBlob(string path,long n,string sha,IReadOnlyDictionary<string,byte[]> blobs) { Require(SafePath(path)&&n>0&&IsSha(sha),"Nested image metadata is malformed."); if(!blobs.TryGetValue(path,out byte[]? b)) throw new InvalidDataException("Nested image is missing or unsafe."); Require(b.LongLength==n&&Hash(b)==sha,"Nested image length/SHA mismatch."); return b; }
    private static bool ManifestRef(JsonElement m,string name,PinnedBytes p) { JsonElement x=m.GetProperty(name); return Text(x,"path")==p.Path&&Int(x,"bytes")==p.Length&&Text(x,"sha256")==p.Sha256; }
    private static JsonDocument Parse(byte[] b) { JsonDocument d=JsonDocument.Parse(b,new JsonDocumentOptions{MaxDepth=32}); if(HasDuplicateProperties(d.RootElement)){d.Dispose();throw new InvalidDataException("Duplicate JSON property name.");} return d; }
    private static bool HasDuplicateProperties(JsonElement element) { if(element.ValueKind==JsonValueKind.Object){var names=new HashSet<string>(StringComparer.Ordinal);foreach(JsonProperty p in element.EnumerateObject())if(!names.Add(p.Name)||HasDuplicateProperties(p.Value))return true;}else if(element.ValueKind==JsonValueKind.Array){foreach(JsonElement e in element.EnumerateArray())if(HasDuplicateProperties(e))return true;}return false; }
    private static string Text(JsonElement e,string p)=>e.GetProperty(p).GetString()??throw new InvalidDataException("Invalid string "+p);
    private static int Int(JsonElement e,string p)=>e.GetProperty(p).GetInt32();
    private static string Key(long n,string h)=>n+":"+h;
    private static string Hash(ReadOnlySpan<byte>b)=>Convert.ToHexStringLower(SHA256.HashData(b));
    private static bool IsSha(string? s)=>s is {Length:64}&&s==s.ToLowerInvariant()&&s.All(char.IsAsciiHexDigit);
    private static bool SafePath(string? p)=>!string.IsNullOrWhiteSpace(p)&&p.Length<=2048&&!Path.IsPathRooted(p)&&p.Split(['/','\\']).All(x=>x.Length>0&&x is not("." or ".."))&&!p.Contains(':');
    private static bool MultisetEqual(List<string>a,List<string>b)=>a.Count==b.Count&&a.GroupBy(x=>x).All(g=>b.Count(x=>x==g.Key)==g.Count());
    private static void Require(bool ok,string message){if(!ok)throw new InvalidDataException(message);}
    private static bool Refuse(string message,out Result? result,out string error){result=null;error=message;return false;}
}
