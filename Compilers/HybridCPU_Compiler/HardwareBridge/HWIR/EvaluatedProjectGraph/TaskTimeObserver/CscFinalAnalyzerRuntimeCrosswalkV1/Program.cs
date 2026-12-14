using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

static JsonNode Read(string p) => JsonNode.Parse(File.ReadAllBytes(p))!;
static string HashFile(string p) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))).ToLowerInvariant();
static void Pin(string p, string sha, long bytes) { if (!File.Exists(p) || new FileInfo(p).Length != bytes || HashFile(p) != sha) throw new InvalidDataException($"pin mismatch {p}"); }
static string S(JsonNode? n) => n?.GetValue<string>() ?? throw new InvalidDataException("missing string");
static long L(JsonNode? n) => n?.GetValue<long>() ?? throw new InvalidDataException("missing integer");
static void Eq(string a,string b,string msg) { if (!StringComparer.OrdinalIgnoreCase.Equals(a,b)) throw new InvalidDataException(msg); }
var run = args.Length > 0 ? Path.GetFullPath(args[0]) : @"C:\Users\Yuriy\Desktop\CircuitWeave-main\artifacts\csharp-hls\runs\20261210T071223773Z-c2adf2abb75046dca826972e137688d4";
var output = args.Length > 1 ? Path.GetFullPath(args[1]) : throw new ArgumentException("output directory required as second argument");
var manifestPath=Path.Combine(run,"run-manifest.json"); Pin(manifestPath,"d5b9fc14f9b377d329468825075c64a12f97cef5019cfee7ab04f5cea9b0bf98",6378);
var manifest=Read(manifestPath); Eq(S(manifest["runId"]),"20261210T071223773Z-c2adf2abb75046dca826972e137688d4","runId mismatch");
void ManifestPin(string key,string expectedSha,long expectedBytes) { var x=manifest[key]!; Eq(S(x["sha256"]),expectedSha,key+" manifest sha"); if(L(x["bytes"])!=expectedBytes) throw new InvalidDataException(key+" manifest bytes"); Pin(Path.Combine(run,S(x["path"]).Replace('/',Path.DirectorySeparatorChar)),expectedSha,expectedBytes); }
ManifestPin("cscInputs","6a6411c5d682981b161975b56e7b28b5333ba70f0eed8e453e6a392a4a683644",38883);
ManifestPin("cscTargetInputCapture","b49857eda7e5118af25ab02a396fb848f4c575cfcd0bc36386945594ab92b142",39018);
ManifestPin("cscManagedAssemblyLoadObservation","a3054207bd191ee27fbb015feac88ce43f72547d5f77ceb39f4f50428ef4db3f",465357);
ManifestPin("cscRuntimeLoadJoin","9aec0480a873bcbf82c72ff9a7daa63dcceb618f8a1d7e7d66774bb41cb88290",3045);
ManifestPin("cscRuntimeImageBundle","0de6ab1faf5625632cba117ea4afffae1a6e2200f0fa3671a6a50931db290c4f",22306);
var inputs=Read(Path.Combine(run,"csc-inputs","csc-input-capture.json"));
var target=Read(Path.Combine(run,"csc-target-input-capture.json"));
var obs=Read(Path.Combine(run,"csc-managed-assembly-load-observation.json"));
var join=Read(Path.Combine(run,"csc-runtime-load-join.json"));
var bundle=Read(Path.Combine(run,"csc-runtime-image-bundle","manifest.json"));
Eq(S(target["runId"]),S(manifest["runId"]),"target run mismatch"); Eq(S(target["nodeKey"]),"emu8080.Core/net11.0/Release","node mismatch");
Eq(S(target["qualification"]),"DiagnosticOnly","target qualification changed"); Eq(S(target["admission"]),"NotAdmitted","target admission changed");
Eq(S(target["analyzerRootCrosswalk"]!["coverage"]),"Complete","root crosswalk incomplete"); Eq(S(target["analyzerRootCrosswalk"]!["dependencyClosure"]),"NotEstablished","closure status changed");
if(target["analyzerRootCrosswalk"]!["sdkClosureComplete"]!.GetValue<bool>()) throw new InvalidDataException("sdk closure unexpectedly promoted");
var invocation=target["cscInvocation"]!; if(L(invocation["pid"])!=7916 || L(invocation["childExitCode"])!=0 || L(invocation["analyzerRootCount"])!=10) throw new InvalidDataException("invocation mismatch");
Eq(S(invocation["responseSha256"]),"00e73378afaccec9d1f050ef45c4031e256504a994452a9451d9d74d68ee6c8c","response sha mismatch");
if(L(obs["processId"])!=7916 || obs["truncated"]!.GetValue<bool>() || L(obs["assemblyCount"])!=49) throw new InvalidDataException("observation incomplete");
Eq(S(bundle["runId"]),S(manifest["runId"]),"bundle run mismatch"); if(L(bundle["processId"])!=7916 || bundle["images"]!.AsArray().Count!=49) throw new InvalidDataException("bundle incomplete");
var finalItems=target["targets"]!.AsArray().Single(t=>S(t!["name"])=="BeforeCoreCompile")!["items"]!.AsArray().Where(i=>S(i!["itemKind"])=="Analyzer").ToArray();
var roots=invocation["analyzerRoots"]!.AsArray(); var cscRows=inputs["analyzerInputs"]?.AsArray() ?? inputs["analyzers"]?.AsArray() ?? throw new InvalidDataException("Csc analyzer rows not found");
if(roots.Count!=10 || finalItems.Length!=10 || cscRows.Count!=10) throw new InvalidDataException("root counts differ");
var outputs=new List<object>(); var imageDir=Path.Combine(run,"csc-runtime-image-bundle","images"); var targetDir=Path.Combine(run,"csc-target-input-images","inputs");
for(int i=0;i<10;i++) {
 var root=roots[i]!; var sha=S(root["sha256"]); long len=L(root["byteLength"]); var full=S(root["fullPath"]); var cap=S(root["capturedPath"]);
 Eq(S(cscRows[i]!["Sha256"]),sha,"Csc row sha order mismatch"); if(!full.EndsWith(S(cscRows[i]!["Path"]).Replace("analyzer/", "").Replace("/", "\\"),StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Csc root relative path mismatch");
 Eq(S(finalItems[i]!["sha256"]),sha,"final target item sha mismatch"); Eq(S(finalItems[i]!["fullPath"]),full,"final target path mismatch"); Eq(S(finalItems[i]!["capturedPath"]),$"inputs/target-02-item-{i:D4}.bin","final target capture index mismatch");
 Eq(S(cap),$"inputs/csc-analyzer-root-{i:D4}.bin","Csc root capture index mismatch");
 foreach(var rel in new[]{cap,$"inputs/target-02-item-{i:D4}.bin"}) Pin(Path.Combine(run,"csc-target-input-images",rel.Replace('/',Path.DirectorySeparatorChar)),sha,len);
 var loaded=obs["assemblies"]!.AsArray().SingleOrDefault(a=>StringComparer.OrdinalIgnoreCase.Equals(S(a!["location"]),full)) ?? throw new InvalidDataException("no exact observed location");
 Eq(S(loaded["fileSha256"]),sha,"observed-load sha mismatch"); if(L(loaded["fileByteLength"])!=len || S(loaded["fileCaptureStatus"])!="FileBytesHashed") throw new InvalidDataException("observed-load bytes mismatch");
 var bundled=bundle["images"]!.AsArray().SingleOrDefault(a=>StringComparer.OrdinalIgnoreCase.Equals(S(a!["observedPath"]),full)) ?? throw new InvalidDataException("no exact bundled image");
 Eq(S(bundled["sha256"]),sha,"bundle sha mismatch"); if(L(bundled["byteLength"])!=len) throw new InvalidDataException("bundle length mismatch");
 Pin(Path.Combine(run,"csc-runtime-image-bundle",S(bundled["relativePath"]).Replace('/',Path.DirectorySeparatorChar)),sha,len);
 outputs.Add(new {index=i,path=full,byteLength=len,sha256=sha,cscInputMatched=true,finalTargetItemMatched=true,retainedCscBytesMatched=true,retainedFinalTargetBytesMatched=true,observedAssemblyLocationMatched=true,bundledRuntimeFileMatched=true});
}
Eq(S(join["qualification"]),"DiagnosticOnly","runtime join qualification mismatch"); Eq(S(join["status"]),"CapturedAnalyzerImagesObservedInPinnedCscChild","runtime join status mismatch");
if(L(join["cscChildPid"])!=7916 || L(join["cscAnalyzerInputCount"])!=10 || L(join["observedAnalyzerInputCount"])!=10) throw new InvalidDataException("runtime join count/pid mismatch");
var sorted=outputs.Select(x=>(string)x.GetType().GetProperty("sha256")!.GetValue(x)!).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
var a=join["cscAnalyzerInputSha256s"]!.AsArray().Select(S).OrderBy(x=>x,StringComparer.Ordinal).ToArray(); var b=join["observedAnalyzerInputSha256s"]!.AsArray().Select(S).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
if(!sorted.SequenceEqual(a)||!sorted.SequenceEqual(b)) throw new InvalidDataException("runtime join sha sets differ");
var receipt=new {schema="hardwarebridge.csc-final-analyzer-runtime-crosswalk/v1",qualification="DiagnosticOnly",admission="NotAdmitted",status="CompleteForExactCscRootsOnly",runId=S(manifest["runId"]),nodeKey="emu8080.Core/net11.0/Release",pins=new {runManifestSha256=HashFile(manifestPath),cscInputsSha256=HashFile(Path.Combine(run,"csc-inputs","csc-input-capture.json")),targetCaptureSha256=HashFile(Path.Combine(run,"csc-target-input-capture.json")),runtimeObservationSha256=HashFile(Path.Combine(run,"csc-managed-assembly-load-observation.json")),runtimeJoinSha256=HashFile(Path.Combine(run,"csc-runtime-load-join.json")),runtimeBundleManifestSha256=HashFile(Path.Combine(run,"csc-runtime-image-bundle","manifest.json"))},counts=new {cscFinalAnalyzerRoots=10,finalTargetAnalyzerItems=10,retainedPePairs=20,observedLoadLocations=10,bundledRuntimeFiles=10},projectAnalyzerCoverage="Incomplete",dependencyClosure="NotEstablished",sdkClosureComplete=false,generatorCallbacks="NotEstablished",acceptedZeroOutput="NotEstablished",limitation="AssemblyLoad and on-disk Assembly.Location hashes do not attest mapped bytes, prove generator callbacks, or authenticate observer output.",roots=outputs};
var json=JsonSerializer.Serialize(receipt,new JsonSerializerOptions{WriteIndented=true})+"\n"; var dest=Path.Combine(output,"crosswalk-receipt.json"); if(File.Exists(dest)) throw new IOException("refusing to overwrite existing receipt"); Directory.CreateDirectory(output); using(var fs=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None)){var bytes=new System.Text.UTF8Encoding(false).GetBytes(json);fs.Write(bytes);} Console.WriteLine($"PASS roots=10 bytes={new FileInfo(dest).Length} sha256={HashFile(dest)} receipt={dest}");






