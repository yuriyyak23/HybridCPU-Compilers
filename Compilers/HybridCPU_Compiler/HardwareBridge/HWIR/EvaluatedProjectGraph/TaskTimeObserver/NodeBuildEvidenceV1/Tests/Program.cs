using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HybridCPU.HardwareBridge.NodeBuildEvidenceV1;

string fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "positive.synthetic-not-8080.json");
byte[] fixtureBytes = File.ReadAllBytes(fixturePath);
if (Sha(fixtureBytes) != "f5abbe881dc7281618abf24b3c238b2f7ca30c47e66ce765f0e9a76a63d5781c") throw new InvalidDataException("Core positive fixture bytes changed; refresh reviewed hash before consuming.");
string refusalPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "refusal-matrix.synthetic-not-8080.json");
byte[] refusalBytes = File.ReadAllBytes(refusalPath);
if (Sha(refusalBytes) != "722979e4250b0a774ce3f4c9f0ee8dbc2d0a2b727b64d6289817b9eb2b22628d") throw new InvalidDataException("Core refusal fixture bytes changed; refresh reviewed hash before consuming.");
JsonObject fixture = JsonNode.Parse(fixtureBytes)!.AsObject();
Case positive = Make(fixture);
Require(Read(positive, out DiagnosticResult? accepted, out string error), "Core positive fixture refused: " + error);
Require(accepted is { Qualification: "DiagnosticOnly", Admission: "NotAdmitted", PhaseCount: 5, CompileCount: 1, ReferenceCount: 1 } && accepted.Limitation.Contains("FinalCompilerInputsNotCorrelatedToCscCapture", StringComparison.Ordinal) && accepted.Limitation.Contains("FinalCompilerInputRowBytesNotVerified", StringComparison.Ordinal), "positive result was promoted/incomplete or omitted explicit limitations");
JsonDocument refusalDoc = JsonDocument.Parse(refusalBytes);
if (refusalDoc.RootElement.GetProperty("fixtureScope").GetString() != "SyntheticOnly_Not8080Evidence" || refusalDoc.RootElement.GetProperty("refusalCases").GetArrayLength() < 15) throw new InvalidDataException("Core refusal matrix fixture shape changed.");

Reject("unknown schema", root => root["schema"] = "circuitweave.csharp-hls-node-build-evidence/v2");
Reject("unknown phase", root => root["phases"]![1]!["name"] = "ResolveMystery");
Reject("duplicate phase", root => root["phases"]![2]!["name"] = "ProjectEvaluated");
Reject("missing phase", root => root["phases"]!.AsArray().RemoveAt(2));
Reject("out-of-order resolver", root => { JsonArray p = root["phases"]!.AsArray(); JsonNode? x = p[1]!.DeepClone(); p[1] = p[2]!.DeepClone(); p[2] = x; });
Reject("incomplete compile", root => root["finalCompilerInputs"]!["compile"] = new JsonArray());
Reject("incomplete reference", root => root["finalCompilerInputs"]!["references"] = new JsonArray());
Reject("run ID", root => root["runId"] = "other-run"); Reject("node key", root => root["nodeKey"] = "other-node");
Reject("project pin", root => root["project"]!["sha256"] = new string('0', 64)); Reject("assets pin", root => root["projectAssets"]!["byteLength"] = 999);
Reject("target pin", root => root["targetInputCapture"]!["sha256"] = new string('0', 64)); Reject("Csc input pin", root => root["cscInputCapture"]!["sha256"] = new string('0', 64));
Reject("response pin", root => root["cscInvocation"]!["response"]!["sha256"] = new string('0', 64)); Reject("qualification promotion", root => root["qualification"] = "Engineering");
Reject("admission promotion", root => root["admission"] = "Admitted"); Reject("unknown property", root => root["unexpected"] = true);
string duplicateMap = Encoding.UTF8.GetString(positive.Observation).Replace("\"TargetFramework\":\"net11.0\"", "\"TargetFramework\":\"net11.0\",\"TargetFramework\":\"net11.0\"", StringComparison.Ordinal);
Require(!Read(positive with { Observation = Encoding.UTF8.GetBytes(duplicateMap) }, out _, out _), "duplicate global property accepted");
string duplicateCompilerOption = Encoding.UTF8.GetString(positive.Observation).Replace("\"Nullable\":\"enable\"", "\"Nullable\":\"enable\",\"Nullable\":\"disable\"", StringComparison.Ordinal);
Require(!string.Equals(duplicateCompilerOption, Encoding.UTF8.GetString(positive.Observation), StringComparison.Ordinal), "duplicate compiler option fixture mutation did not apply");
Require(!Read(positive with { Observation = Encoding.UTF8.GetBytes(duplicateCompilerOption) }, out _, out _), "duplicate compiler option accepted");
Case badManifestPin = Make(fixture, root => root["runManifest"]!["sha256"] = new string('0', 64)); Require(!Read(badManifestPin, out _, out _), "run manifest envelope pin mismatch accepted");
Case badExternalManifestPin = positive with { Pins = positive.Pins with { RunManifestSha256 = new string('0', 64) } }; Require(!Read(badExternalManifestPin, out _, out _), "external manifest pin mismatch accepted");
Case mutatedManifest = positive with { Run = "mutated-run-manifest"u8.ToArray() }; Require(!Read(mutatedManifest, out _, out _), "manifest byte mutation accepted");
Case mutatedResponse = positive with { Response = "mutated-response-bytes"u8.ToArray() }; Require(!Read(mutatedResponse, out _, out _), "response byte mutation accepted");
string duplicate = Encoding.UTF8.GetString(positive.Observation).Replace("\"nodeKey\":\"fixture-node/net11.0\"", "\"nodeKey\":\"fixture-node/net11.0\",\"nodeKey\":\"fixture-node/net11.0\"", StringComparison.Ordinal);
Require(!Read(positive with { Observation = Encoding.UTF8.GetBytes(duplicate) }, out _, out _), "duplicate property accepted");
Console.WriteLine("PASS shared Core/HB node-build-evidence v1 fixture and refusal checks; result DiagnosticOnly/NotAdmitted; FinalCompilerInputsNotCorrelatedToCscCapture; FinalCompilerInputRowBytesNotVerified.");

void Reject(string label, Action<JsonObject> mutation) { Case changed = Make(fixture, mutation); Require(!Read(changed, out _, out _), label + " accepted"); }
static Case Make(JsonObject source, Action<JsonObject>? mutation = null)
{
    JsonObject root = source.DeepClone().AsObject();
    byte[] run = "synthetic-run-manifest"u8.ToArray(), project = "synthetic-project-bytes"u8.ToArray(), assets = "synthetic-assets-bytes"u8.ToArray(), target = "synthetic-target-input"u8.ToArray(), csc = "synthetic-csc-input"u8.ToArray(), response = "synthetic-csc-response"u8.ToArray();
    Set(root, "runManifest", run); Set(root, "project", project); Set(root, "projectAssets", assets); Set(root, "targetInputCapture", target); Set(root, "cscInputCapture", csc); Set(root["cscInvocation"]!.AsObject(), "response", response);
    mutation?.Invoke(root); byte[] observation = JsonSerializer.SerializeToUtf8Bytes(root);
    return new(observation, run, project, assets, target, csc, response, new("synthetic-not-8080-fixture-run-v1", "fixture-node/net11.0", Sha(run), run.Length, Sha(project), project.Length, Sha(assets), assets.Length, Sha(target), target.Length, Sha(csc), csc.Length, Sha(response), response.Length));
}
static void Set(JsonObject p, string name, byte[] bytes) { p[name]!["sha256"] = Sha(bytes); p[name]!["byteLength"] = bytes.Length; }
static bool Read(Case c, out DiagnosticResult? result, out string error) => NodeBuildEvidenceV1Reader.TryRead(c.Observation, c.Run, c.Project, c.Assets, c.Target, c.Csc, c.Response, c.Pins, out result, out error);
static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
sealed record Case(byte[] Observation, byte[] Run, byte[] Project, byte[] Assets, byte[] Target, byte[] Csc, byte[] Response, ExpectedPins Pins);
