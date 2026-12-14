using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

var baseDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
var positive = File.ReadAllBytes(Path.Combine(baseDir, "positive-candidate.json"));
Check(Convert.ToHexString(SHA256.HashData(positive)).ToLowerInvariant() == "f85065f031f71c25200965429a85c43e898f6490c26c9c7da38cbe636820904b", "shared fixture SHA256");
var expected = new CSharpHlsIsolationReceiptV1Expected(
    "csharp-hls-produce-v1-" + new string('1', 64), new string('1', 64), new string('2', 64), new string('7', 64),
    "csharp-hls-produce-v1:" + new string('3', 64) + ":" + new string('4', 64), new string('3', 64), new string('4', 64),
    new string('5', 64), new string('6', 64), 4242, 134095968000000000, new string('8', 64), new string('9', 64),
    8, 536870912, 180000, 0, new string('b', 64), new string('c', 64),
    "3a84151845d357dcbab13aa779e4d963f6f65931190551aec6c7ff85a553f181",
    [new("hwir", "hardwareIr", 3, new string('e', 64))]);
var pass = CSharpHlsProcessIsolationReceiptV1Reader.Read(positive, expected);
Check(pass.StructuralBindingMatched && pass.Admission == "NotAdmitted" && !pass.AuthenticationEstablished, "positive candidate structural binding / refusal status");

foreach (var name in new[] { "unknown-version", "capability-enabled", "cleanup-failed", "mode-mismatch", "process-id-mismatch", "timeout", "artifact-hash-mismatch" })
    CheckRefused(File.ReadAllBytes(Path.Combine(baseDir, "compat-negative", name + ".json")), expected, name);

var rebound = JsonNode.Parse(positive)!.AsObject();
var reboundRow = rebound["publication"]!["artifacts"]![0]!;
reboundRow["sha256"] = new string('f', 64);
var reboundPin = new CSharpHlsIsolationArtifactV1Expected("hwir", "hardwareIr", 3, new string('f', 64));
rebound["publication"]!["artifactSetSha256"] = CSharpHlsProcessIsolationReceiptV1Reader.ComputeArtifactSetSha256([reboundPin]);
CheckRefused(Encoding.UTF8.GetBytes(rebound.ToJsonString()), expected, "recomputed artifact-set digest with changed pinned artifact");

var duplicate = Encoding.UTF8.GetString(positive).Replace("\"disposition\": \"CandidateOnly\",", "\"disposition\": \"CandidateOnly\",\n  \"disposition\": \"CandidateOnly\",", StringComparison.Ordinal);
CheckRefused(Encoding.UTF8.GetBytes(duplicate), expected, "duplicate member");
var reordered = Encoding.UTF8.GetString(positive).Replace("\"disposition\": \"CandidateOnly\",\n  \"runId\"", "\"runId\"", StringComparison.Ordinal).Replace("\"schemaVersion\": \"circuitweave.csharp-hls-process-isolation-receipt/v1\",", "\"disposition\": \"CandidateOnly\",\n  \"schemaVersion\": \"circuitweave.csharp-hls-process-isolation-receipt/v1\",", StringComparison.Ordinal);
CheckRefused(Encoding.UTF8.GetBytes(reordered), expected, "member order");
CheckRefused(Encoding.UTF8.GetBytes(new string(' ', CSharpHlsProcessIsolationReceiptV1Reader.MaximumDocumentBytes + 1)), expected, "document bound");
Console.WriteLine("ProcessIsolationReceiptV1 structural/refusal checks passed; authentication remains NotEstablished and admission remains NotAdmitted.");

static void CheckRefused(byte[] bytes, CSharpHlsIsolationReceiptV1Expected expected, string name)
{
    var result = CSharpHlsProcessIsolationReceiptV1Reader.Read(bytes, expected);
    Check(!result.StructuralBindingMatched && result.Admission == "NotAdmitted" && !result.AuthenticationEstablished && result.Errors.Count != 0, "refusal: " + name);
}
static void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException("FAIL: " + name); Console.WriteLine("PASS " + name); }
