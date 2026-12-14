using Fixtures;
using System.Security.Cryptography;
using System.Text.Json;
using CscProjectTargetAnalyzerCrosswalkV2;

if(args.Length>0)
{
    if(args[0]=="--shared-synthetic-v1")
    {
        if(args.Length!=2) throw new ArgumentException("Expected --shared-synthetic-v1 <Core-emitted-fixture-directory>.");
        ReadSharedSyntheticFixture(args[1]);
        return;
    }
    if(args.Length!=2||args[0] is not ("--actual-run" or "--actual-getvalue-r3"))
        throw new ArgumentException("Expected --actual-run|--actual-getvalue-r3 <absolute-run-root> or --shared-synthetic-v1 <Core-emitted-fixture-directory>.");
    CurrentGetHighRun.Execute(args[1], args[0] == "--actual-getvalue-r3");
    return;
}

int checks=0;
void Check(bool value,string label){if(!value)throw new Exception("FAIL: "+label);checks++;Console.WriteLine("PASS: "+label);}
var positive=SyntheticRun.Create();
Check(positive.Read(out var result,out var error),"synthetic positive");
Check(result is {Qualification:"DiagnosticOnly",Admission:"NotAdmitted",DependencyClosure:"NotEstablished",ProjectEvaluatedRows:2,FinalTargetAnalyzerRows:10,CscRoots:10,ExistingCrosswalkStatus:"Refused",ExistingCrosswalkAccepted:false},"fixed statuses and 2/10/10 cardinalities");
Check(result!.Relations.Count==10&&result.Relations.Count(r=>r.Relation=="MatchedAtProjectEvaluated")==2&&result.Relations.Count(r=>r.Relation=="AbsentFromProjectEvaluatedButMatchedAtFinalTarget")==8,"2/10/8 relation matrix");
var wrong= SyntheticRun.Create(); wrong.Documents["manifest.json"][0]^=1; Check(!wrong.Read(out _,out _),"wrong manifest bytes refused");
var missing= SyntheticRun.Create(); missing.Blobs.Remove("inputs/root-0.bin"); Check(!missing.Read(out _,out _),"missing root image refused");
var mutated= SyntheticRun.Create(); mutated.Blobs["inputs/root-0.bin"][0]^=1; Check(!mutated.Read(out _,out _),"mutated root bytes refused");
var badTarget=SyntheticRun.Create(); var t=badTarget.Documents["target.json"]; t[0]^=1; Check(!badTarget.Read(out _,out _),"changed target capture refused");
var wrongRun=SyntheticRun.Create(); wrongRun.Pins=wrongRun.Pins with {RunId="other"}; Check(!wrongRun.Read(out _,out _),"wrong run pin refused");
var wrongNode=SyntheticRun.Create(); wrongNode.Pins=wrongNode.Pins with {NodeKey="other"}; Check(!wrongNode.Read(out _,out _),"wrong node pin refused");
var unsafePath=SyntheticRun.Create(); unsafePath.Blobs["../evil"]=new byte[]{1}; Check(!unsafePath.Read(out _,out _),"unreferenced unsafe path refused");
var staleFinal=SyntheticRun.Create(finalCount:9); Check(!staleFinal.Read(out _,out _),"missing final analyzer row refused");
var duplicate=SyntheticRun.Create(finalCount:11); Check(!duplicate.Read(out _,out _),"duplicate final analyzer row refused");
var duplicateJson=SyntheticRun.Create(); string duplicatedText=System.Text.Encoding.UTF8.GetString(duplicateJson.Documents["target.json"]); duplicateJson.ReplaceTargetAndRepin(System.Text.Encoding.UTF8.GetBytes(duplicatedText.Insert(1,"\"schema\":\"forged\","))); Check(!duplicateJson.Read(out _,out _),"nested duplicate JSON property refused after repinning");
var reordered=SyntheticRun.Create(); var reorderedTarget=System.Text.Json.Nodes.JsonNode.Parse(reordered.Documents["target.json"])!.AsObject(); (reorderedTarget["targets"]![0]!["name"],reorderedTarget["targets"]![1]!["name"])=(reorderedTarget["targets"]![1]!["name"]!.DeepClone(),reorderedTarget["targets"]![0]!["name"]!.DeepClone()); reordered.ReplaceTargetAndRepin(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(reorderedTarget)); Check(!reordered.Read(out _,out _),"out-of-order target phases refused after repinning");
var missingBoundary=SyntheticRun.Create(); var missingTarget=System.Text.Json.Nodes.JsonNode.Parse(missingBoundary.Documents["target.json"])!.AsObject(); missingTarget["targets"]!.AsArray().RemoveAt(2); missingBoundary.ReplaceTargetAndRepin(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(missingTarget)); Check(!missingBoundary.Read(out _,out _),"missing final phase refused after repinning");
var badClaim=SyntheticRun.Create(); var claimTarget=System.Text.Json.Nodes.JsonNode.Parse(badClaim.Documents["target.json"])!.AsObject(); claimTarget["analyzerRootCrosswalk"]!["rows"]![0]!["cscRootSha256"]="0000000000000000000000000000000000000000000000000000000000000000"; badClaim.ReplaceTargetAndRepin(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(claimTarget)); Check(!badClaim.Read(out _,out _),"embedded per-root claim mismatch refused after repinning");
var earlyPhaseClaim=SyntheticRun.Create(); var earlyClaimTarget=System.Text.Json.Nodes.JsonNode.Parse(earlyPhaseClaim.Documents["target.json"])!.AsObject(); earlyClaimTarget["analyzerRootCrosswalk"]!["rows"]![0]!["finalAnalyzerItem"]!["capturedPath"]="inputs/phase0-0.bin"; earlyPhaseClaim.ReplaceTargetAndRepin(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(earlyClaimTarget)); Check(!earlyPhaseClaim.Read(out _,out _),"embedded final item pointing to early phase refused after repinning");
var repeated=SyntheticRun.Create(duplicateFirstContent:true); Check(repeated.Read(out var repeatedResult,out _),"duplicate content multiplicity reconciles diagnostically"); Check(repeatedResult!.Relations.Any(r=>r.Relation=="Ambiguous"&&r.FinalMultiplicity==2&&r.ProjectMultiplicity==2),"duplicate content is reported as ambiguous, never uniquely matched");
var nullPin=SyntheticRun.Create(); nullPin.Pins=nullPin.Pins with {ProjectCapture=null!}; Check(!nullPin.Read(out _,out _),"null external pin refused without exception");
var nullDocument=SyntheticRun.Create(); nullDocument.Documents["unused.json"]=null!; Check(!nullDocument.Read(out _,out _),"null document byte array refused without exception");
var nullBlob=SyntheticRun.Create(); nullBlob.Blobs["unused.bin"]=null!; Check(!nullBlob.Read(out _,out _),"null retained byte array refused without exception");
Console.WriteLine($"All {checks} focused synthetic checks passed.");

static void ReadSharedSyntheticFixture(string directory)
{
    string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    if(!Directory.Exists(root)) throw new DirectoryNotFoundException("Core-emitted shared fixture directory does not exist.");
    string indexPath=Path.Combine(root,"fixture-index.json");
    using JsonDocument index=JsonDocument.Parse(File.ReadAllBytes(indexPath),new JsonDocumentOptions{MaxDepth=16});
    JsonElement document=index.RootElement;
    if(Text(document,"schema")!="circuitweave.same-run-target-inputs-shared-synthetic-fixture/v1"||
       Text(document,"kind")!="SyntheticFixtureOnly") throw new InvalidDataException("Unsupported shared synthetic fixture index.");
    JsonElement core=document.GetProperty("coreReader");
    if(Text(core,"qualification")!="DiagnosticOnly"||Text(core,"admission")!="NotAdmitted"||
       Text(core,"dependencyClosure")!="NotEstablished"||Text(core,"callbacks")!="NotEstablished"||
       Text(core,"acceptedZeroOutput")!="NotEstablished"||core.GetProperty("coverage").GetString()!="Complete")
        throw new InvalidDataException("Core fixture receipt promoted a diagnostic status or has an incomplete crosswalk.");

    var allImages=new Dictionary<string,byte[]>(StringComparer.Ordinal);
    foreach(JsonElement row in document.GetProperty("images").EnumerateArray())
    {
        string path=Text(row,"path"), storage=Text(row,"storagePath");
        byte[] bytes=ReadPinned(storage,Long(row,"bytes"),Text(row,"sha256"));
        if(!IsSafePath(path)||!allImages.TryAdd(path,bytes)) throw new InvalidDataException("Shared image map contains an unsafe or duplicate key.");
    }
    foreach(JsonElement row in document.GetProperty("runtimeImages").EnumerateArray())
    {
        string path=Text(row,"path"), storage=Text(row,"storagePath");
        _=ReadPinned(storage,Long(row,"bytes"),Text(row,"sha256"));
        if(!IsSafePath(path)) throw new InvalidDataException("Synthetic runtime anchor path is unsafe.");
    }

    var allDocuments=new Dictionary<string,byte[]>(StringComparer.Ordinal);
    foreach(JsonProperty property in document.GetProperty("documents").EnumerateObject())
    {
        JsonElement row=property.Value;
        string path=Text(row,"path");
        if(!IsSafePath(path)||!allDocuments.TryAdd(property.Name,ReadPinned(path,Long(row,"bytes"),Text(row,"sha256"))))
            throw new InvalidDataException("Shared document index contains an unsafe path or duplicate key.");
    }
    byte[] ReadDocument(string key)
    {
        if(!allDocuments.TryGetValue(key,out byte[]? bytes)) throw new InvalidDataException("Shared fixture omits document: "+key);
        return bytes;
    }
    byte[] manifest=ReadDocument("runManifest"), project=ReadDocument("projectCapture"),
        target=ReadDocument("targetInputCapture"), csc=ReadDocument("cscInputCapture"),
        crosswalk=ReadDocument("existingCrosswalk");
    _=ReadDocument("projectAssets");
    using JsonDocument targetDocument=JsonDocument.Parse(target,new JsonDocumentOptions{MaxDepth=32});
    JsonElement targetRoot=targetDocument.RootElement;
    var referencedImages=new HashSet<string>(StringComparer.Ordinal)
        { Text(targetRoot.GetProperty("project"),"capturedPath") };
    foreach(JsonElement phase in targetRoot.GetProperty("targets").EnumerateArray())
        foreach(JsonElement item in phase.GetProperty("items").EnumerateArray())
            referencedImages.Add(Text(item,"capturedPath"));
    foreach(JsonElement rootRow in targetRoot.GetProperty("cscInvocation").GetProperty("analyzerRoots").EnumerateArray())
        referencedImages.Add(Text(rootRow,"capturedPath"));
    if(referencedImages.Any(path=>!allImages.ContainsKey(path)))
        throw new InvalidDataException("Core-emitted image index omits an image referenced by the target capture.");
    var blobs=referencedImages.ToDictionary(path=>path,path=>allImages[path],StringComparer.Ordinal);
    string runId=Text(document,"runId"), nodeKey=Text(document,"nodeKey");
    PinnedBytes Pin(string key)
    {
        JsonElement row=document.GetProperty("documents").GetProperty(key);
        return new(Text(row,"path"),Long(row,"bytes"),Text(row,"sha256"));
    }
    var pins=new Pins(runId,nodeKey,Pin("runManifest"),Pin("projectCapture"),Pin("targetInputCapture"),
        Pin("cscInputCapture"),Pin("existingCrosswalk"));
    if(!Reader.TryRead(pins,new Dictionary<string,byte[]>(StringComparer.Ordinal)
       {
           [pins.Manifest.Path]=manifest,[pins.ProjectCapture.Path]=project,[pins.TargetCapture.Path]=target,
           [pins.CscCapture.Path]=csc,[pins.ExistingCrosswalk.Path]=crosswalk
       },blobs,out Result? result,out string error))
        throw new InvalidDataException("HardwareBridge refused the exact Core-emitted shared fixture: "+error);
    if(result is not { Qualification:"DiagnosticOnly", Admission:"NotAdmitted", DependencyClosure:"NotEstablished",
       Callbacks:"NotEstablished", AcceptedZeroOutput:"NotEstablished", ExistingCrosswalkStatus:"Refused",
       ExistingCrosswalkAccepted:false, ProjectEvaluatedRows:2, FinalTargetAnalyzerRows:10, CscRoots:10 }||
       result.Relations.Count!=10||result.Relations.Count(row=>row.Relation=="MatchedAtProjectEvaluated")!=2||
       result.Relations.Count(row=>row.Relation=="AbsentFromProjectEvaluatedButMatchedAtFinalTarget")!=8)
        throw new InvalidDataException("HardwareBridge result changed the shared 2/10/8 relation or status scope.");

    var changed=new Dictionary<string,byte[]>(blobs,StringComparer.Ordinal);
    string firstRoot=changed.Keys.Where(key=>key.Contains("root-",StringComparison.Ordinal)).OrderBy(key=>key,StringComparer.Ordinal).First();
    changed[firstRoot][0]^=0xff;
    if(Reader.TryRead(pins,new Dictionary<string,byte[]>(StringComparer.Ordinal)
       {
           [pins.Manifest.Path]=manifest,[pins.ProjectCapture.Path]=project,[pins.TargetCapture.Path]=target,
           [pins.CscCapture.Path]=csc,[pins.ExistingCrosswalk.Path]=crosswalk
       },changed,out _,out _))
        throw new InvalidDataException("HardwareBridge accepted a mutated byte from the shared Csc-root image set.");

    Console.WriteLine($"PASS shared synthetic U1 fixture: {result.ProjectEvaluatedRows}/{result.FinalTargetAnalyzerRows}/{result.CscRoots} rows, 2/8 relation counts; exact Core-emitted bytes; refusal on root mutation; {result.Qualification}/{result.Admission}, dependency/callback/zero-output NotEstablished.");

    byte[] ReadPinned(string relativePath,long expectedLength,string expectedHash)
    {
        if(!IsSafePath(relativePath)||expectedLength<1||expectedHash.Length!=64||expectedHash.Any(c=>!Uri.IsHexDigit(c)))
            throw new InvalidDataException("Shared fixture pin is malformed.");
        string destination=Path.GetFullPath(Path.Combine(root,relativePath.Replace('/',Path.DirectorySeparatorChar)));
        string relation=Path.GetRelativePath(root,destination);
        if(Path.IsPathRooted(relation)||relation==".."||relation.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
            throw new InvalidDataException("Shared fixture path escapes its root.");
        FileAttributes attr=File.GetAttributes(destination);
        if((attr&FileAttributes.ReparsePoint)!=0) throw new InvalidDataException("Shared fixture input cannot be a reparse point.");
        byte[] bytes=File.ReadAllBytes(destination);
        if(bytes.LongLength!=expectedLength||Convert.ToHexStringLower(SHA256.HashData(bytes))!=expectedHash)
            throw new InvalidDataException("Shared fixture byte length/SHA mismatch: "+relativePath);
        return bytes;
    }

    static string Text(JsonElement parent,string name)=>parent.GetProperty(name).GetString()??throw new InvalidDataException("Missing text: "+name);
    static long Long(JsonElement parent,string name)=>parent.GetProperty(name).GetInt64();
    static bool IsSafePath(string value)=>!string.IsNullOrWhiteSpace(value)&&!Path.IsPathRooted(value)&&
        !value.Contains(':')&&value.Split(['/','\\']).All(part=>part.Length>0&&part is not("." or ".."));
}
