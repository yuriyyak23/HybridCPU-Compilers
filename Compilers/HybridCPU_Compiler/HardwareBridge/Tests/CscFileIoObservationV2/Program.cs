using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

string fixtureRoot = Path.Combine(AppContext.BaseDirectory, "fixtures");
byte[] positive = File.ReadAllBytes(Path.Combine(fixtureRoot, "positive.json"));
RequireHash(positive, "0507f2b8393447cf772b106c192cafd2318e6cfe6bd2b840e60f85d75d25c410", "positive");
string pinPath = Path.Combine(fixtureRoot, "expected-pins.json");
byte[] pinBytes = File.ReadAllBytes(pinPath);
RequireHash(pinBytes, "9ec4b596144df5be420153f70def10591fe81b4ea9d0f1611fb3ed16b9bb32b8", "expected-pins");
string pinText = Encoding.UTF8.GetString(pinBytes);
using JsonDocument pinDocument = JsonDocument.Parse(pinText);
JsonElement p = pinDocument.RootElement;
var expected = new HardwareBridgeCscFileIoExpectedPinsV2(
    p.GetProperty("runId").GetString()!, p.GetProperty("runManifestSha256").GetString()!,
    p.GetProperty("projectNodeId").GetString()!, p.GetProperty("projectCaptureSha256").GetString()!,
    p.GetProperty("cscInputsSha256").GetString()!, p.GetProperty("responseSha256").GetString()!,
    p.GetProperty("childImagePath").GetString()!, p.GetProperty("childImageSha256").GetString()!,
    p.GetProperty("parentProcessId").GetInt32(), p.GetProperty("parentCreationFileTimeUtc").GetInt64(),
    p.GetProperty("parentProcessKey").GetUInt64(), p.GetProperty("childProcessId").GetInt32(),
    p.GetProperty("childCreationFileTimeUtc").GetInt64(), p.GetProperty("childProcessKey").GetUInt64(),
    Sha(positive), positive.Length,
    p.GetProperty("inputs").EnumerateArray().Select(i => new HardwareBridgeCscFileIoExpectedInputV2(
        i.GetProperty("kind").GetString()!, i.GetProperty("relativePath").GetString()!,
        i.GetProperty("sha256").GetString()!, i.GetProperty("byteLength").GetInt64())).ToArray());

int checks = 0;
void Require(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException("HB Csc FileIO v2 reader fixture: " + message);
}
void Refuse(byte[] bytes, HardwareBridgeCscFileIoExpectedPinsV2? pins = null, string label = "mutation") =>
    Require(!HardwareBridgeCscFileIoObservationV2Reader.TryRead(bytes,
        (pins ?? expected) with { ReceiptSha256 = Sha(bytes), ReceiptByteLength = bytes.Length }, out _, out _), label + " accepted");
byte[] Mutate(string label, Action<JsonObject> change)
{
    JsonObject node = JsonNode.Parse(positive)!.AsObject();
    change(node);
    return JsonSerializer.SerializeToUtf8Bytes(node);
}

Require(HardwareBridgeCscFileIoObservationV2Reader.TryRead(positive, expected,
    out HardwareBridgeCscFileIoObservationResultV2? result, out string error), "positive fixture refused: " + error);
Require(result is { Qualification: "DiagnosticOnly", Admission: "NotAdmitted", Status: "CandidateOnly",
    CscConsumption: "NotEstablished", BytesReturnedIdentity: "NotEstablishedByETW",
    CollectorAuthentication: "NotEstablished", Inputs.Count: 2 }, "positive result claims changed");
Require(result!.Inputs.Sum(input => input.ByteLength) == 384 && result.ChildProcessId == 4101 &&
        result.ParentProcessId == 4100 && result.Inputs.All(input => input.ReadRangeCount == 1), "positive pins/ranges not projected");

Refuse(Mutate("wrong child PID", root => root["child"]!["pid"] = 9999), label: "wrong child PID");
Refuse(Mutate("missing response", root => root["inputs"]!.AsArray().RemoveAt(0)), label: "missing response input");
Refuse(Mutate("missing source", root => root["inputs"]!.AsArray().RemoveAt(1)), label: "missing source input");
Refuse(Mutate("event loss", root => root["trace"]!["eventsLost"] = 1), label: "event loss");
Refuse(Mutate("truncated event", root => root["trace"]!["truncatedEvents"] = 1), label: "truncated ETW event");
Refuse(Mutate("changed source SHA", root => root["inputs"]![1]!["sha256"] = new string('c', 64)), label: "changed source SHA");
Refuse(Mutate("changed post-capture source SHA", root => root["inputs"]![1]!["afterSha256"] = new string('c', 64)), label: "changed post-capture source SHA");
Refuse(Mutate("changed input last write", root => root["inputs"]![0]!["afterLastWriteFileTimeUtc"] = 134000000000000011L), label: "changed source timestamp");
Refuse(Mutate("read gap", root => root["inputs"]![1]!["readRanges"]![0]!["offset"] = 1), label: "read range gap");
Refuse(Mutate("read overlap", root => root["inputs"]![1]!["readRanges"]![0]!["byteLength"] = 255), label: "incomplete read range");
Refuse(Mutate("host cleanup", root => root["host"]!["aclsRestored"] = false), label: "host ACL cleanup failure");
Refuse(Mutate("promotion", root => root["admission"] = "Admitted"), label: "admission promotion");
Refuse(Mutate("semantic promotion", root => root["cscConsumption"] = "Passed"), label: "semantic consumption promotion");
Refuse(Mutate("bytes identity promotion", root => root["bytesReturnedIdentity"] = "Established"), label: "returned-byte identity promotion");
Refuse(Mutate("wrong schema outer v1", root => root["schema"] = "circuitweave.csharp-hls-csc-fileio-etw-observation/v1"), label: "old outer v1 fallback");
Refuse(Encoding.UTF8.GetBytes("{\"schema\":\"circuitweave.csharp-hls-csc-fileio-observation/v2\"}"), label: "inner reducer schema used as outer receipt");
Refuse(Mutate("unknown field", root => root["unexpected"] = true), label: "unknown property");
byte[] duplicate = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(positive).Replace(
    "\"status\": \"CandidateOnly\"", "\"status\": \"CandidateOnly\", \"status\": \"CandidateOnly\"", StringComparison.Ordinal));
Refuse(duplicate, label: "duplicate property");
Refuse(Mutate("wrong run", root => root["run"]!["runId"] = "other-run"), label: "wrong run ID");
Refuse(Mutate("wrong capture", root => root["run"]!["projectCaptureSha256"] = new string('a', 64)), label: "wrong project capture SHA");
Refuse(positive, expected with { RunManifestSha256 = new string('a', 64) }, "external run-manifest pin mismatch");
Refuse(positive, expected with { ChildCreationFileTimeUtc = expected.ChildCreationFileTimeUtc + 1 }, "external child creation pin mismatch");
Require(!HardwareBridgeCscFileIoObservationV2Reader.TryRead(positive,
    expected with { ReceiptSha256 = new string('0', 64) }, out _, out _), "external receipt SHA mismatch accepted");
Require(!HardwareBridgeCscFileIoObservationV2Reader.TryRead(positive,
    expected with { Inputs = [null!] }, out _, out _), "null external allowlist row accepted");
Refuse([0x7B, 0x22, 0xFF, 0x7D], label: "invalid UTF-8");

Console.WriteLine($"PASS Csc FileIO ETW observation v2 diagnostic reader: {checks} checks; outputs remain DiagnosticOnly/NotAdmitted; no request integration.");
return 0;

static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
static void RequireHash(ReadOnlySpan<byte> bytes, string expected, string label)
{
    string actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
    if (!StringComparer.Ordinal.Equals(actual, expected)) throw new InvalidOperationException($"Shared {label} fixture SHA mismatch: {actual}");
}


