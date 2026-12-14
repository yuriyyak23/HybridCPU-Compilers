using System.Security.Cryptography;
using System.Text.Json;
using CircuitWeave.Cli;

static byte[] ReadPinned(string root, JsonElement pin)
{
    string relative = pin.GetProperty("path").GetString()!;
    if (Path.IsPathRooted(relative) || relative.Replace('\\','/').Split('/').Any(s => s is ".." or "." or "")) throw new InvalidDataException("unsafe relative path");
    string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    string path = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
    if (!path.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("path escaped run");
    byte[] data = File.ReadAllBytes(path);
    if (data.LongLength != pin.GetProperty("bytes").GetInt64() || Convert.ToHexStringLower(SHA256.HashData(data)) != pin.GetProperty("sha256").GetString()) throw new InvalidDataException("caller pin mismatch: " + relative);
    return data;
}
static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
if (args.Length != 3) throw new ArgumentException("Run <run-root> <caller-pins.json> <receipt.json>");
string runRoot = Path.GetFullPath(args[0]);
byte[] callerBytes = File.ReadAllBytes(args[1]); using JsonDocument pinsDoc = JsonDocument.Parse(callerBytes); JsonElement pins = pinsDoc.RootElement; JsonElement inputPins = pins.GetProperty("inputs");
byte[] runBytes=ReadPinned(runRoot,inputPins.GetProperty("runManifest")); using JsonDocument runDoc=JsonDocument.Parse(runBytes); JsonElement run=runDoc.RootElement;
if(run.GetProperty("schema").GetString()!=CSharpHlsCapturedRunV7RuntimeImageBundleReader.RunManifestSchema || run.GetProperty("runId").GetString()!=pins.GetProperty("runId").GetString()) throw new InvalidDataException("v7 run identity mismatch");
byte[] bundleBytes=ReadPinned(runRoot,inputPins.GetProperty("runtimeBundleManifest")); byte[] observationBytes=ReadPinned(runRoot,inputPins.GetProperty("runtimeObservation")); byte[] joinBytes=ReadPinned(runRoot,inputPins.GetProperty("runtimeJoin"));
using JsonDocument bundleDoc=JsonDocument.Parse(bundleBytes); JsonElement bundle=bundleDoc.RootElement; string bundleRelative=inputPins.GetProperty("runtimeBundleManifest").GetProperty("path").GetString()!; string bundleDirectory=Path.GetDirectoryName(Path.GetFullPath(Path.Combine(runRoot,bundleRelative.Replace('/',Path.DirectorySeparatorChar))))!;
var images=new Dictionary<string,ReadOnlyMemory<byte>>(StringComparer.Ordinal);
foreach(JsonElement row in bundle.GetProperty("images").EnumerateArray())
{
    string relative=row.GetProperty("relativePath").GetString()!;
    if(Path.IsPathRooted(relative)||relative.Replace('\\','/').Split('/').Any(s=>s is ".." or "." or "")) throw new InvalidDataException("unsafe bundle image path");
    string basePath=Path.GetFullPath(bundleDirectory).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar; string full=Path.GetFullPath(Path.Combine(basePath,relative.Replace('/',Path.DirectorySeparatorChar)));
    if(!full.StartsWith(basePath,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("bundle image escaped bundle directory");
    byte[] image=File.ReadAllBytes(full); if(image.LongLength!=row.GetProperty("byteLength").GetInt64()||Hash(image)!=row.GetProperty("sha256").GetString()) throw new InvalidDataException("bundle image pin mismatch: "+relative);
    if(!images.TryAdd(relative,image)) throw new InvalidDataException("duplicate bundle image path");
}
string runSha=inputPins.GetProperty("runManifest").GetProperty("sha256").GetString()!;
if(!CSharpHlsCapturedRunV7RuntimeImageBundleReader.TryRead(runBytes,runSha,bundleBytes,observationBytes,joinBytes,images,out var result,out string error)||result is null) throw new InvalidDataException("Core v7 runtime bundle reader refused: "+error);
var receipt=new {schema="hardwarebridge.csc-runtime-image-bundle-replay/v1",qualification="DiagnosticOnly",admission="NotAdmitted",runId=result.RunId,cscProcessId=result.CscProcessId,imageCount=result.ImageCount,totalBytes=result.TotalBytes,status=result.Status,dependencyClosure=result.DependencyClosure,lineageToTargetInput="NotValidatedByThisReader",cscConsumption="NotEstablished",generatorCallbacks="NotEstablished",acceptedZeroOutput="NotEstablished",runManifestSha256=runSha,runtimeBundleManifestSha256=Hash(bundleBytes),runtimeObservationSha256=Hash(observationBytes),runtimeJoinSha256=Hash(joinBytes),callerPinsSha256=Hash(callerBytes)};
byte[] receiptBytes=JsonSerializer.SerializeToUtf8Bytes(receipt,new JsonSerializerOptions{WriteIndented=true}); string output=Path.GetFullPath(args[2]); if(File.Exists(output)||Directory.Exists(output)) throw new IOException("receipt exists"); string temporary=output+"."+Guid.NewGuid().ToString("N")+".tmp"; File.WriteAllBytes(temporary,receiptBytes); File.Move(temporary,output); Console.WriteLine(JsonSerializer.Serialize(receipt,new JsonSerializerOptions{WriteIndented=true}));
