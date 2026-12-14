using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CscGeneratedOutputCaptureV2;

string fixtureRoot = Path.Combine(AppContext.BaseDirectory, "fixtures", "csc-generated-output-capture-v2");
using JsonDocument pinDocument = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixtureRoot, "external-pins.json")));
JsonElement pinRoot = pinDocument.RootElement;

var positivePins = ReadPins(pinRoot.GetProperty("positive"), fixtureRoot);
byte[] positive = File.ReadAllBytes(Path.Combine(fixtureRoot, "positive-diagnostic.json"));
if (!GeneratedOutputCaptureV2Reader.TryRead(positive, positivePins, out CaptureResult? positiveResult, out string error) ||
    positiveResult is not { Qualification: "DiagnosticOnly", Admission: "NotAdmitted", AcceptedZeroOutput: "NotEstablished",
        OutputInventoryStatus: "CapturedGeneratedBytesDiagnosticOnly", CapturedFileSetCompleteness: "NotEstablished", Files.Count: 1, TotalBytes: 87 } ||
    positiveResult.Files[0].Path != "System.Text.Json.SourceGeneration/Generated.g.cs")
    throw new InvalidDataException("Shared Core/HB positive generated-output fixture failed: " + error);

var emptyPins = ReadPins(pinRoot.GetProperty("empty"), fixtureRoot);
byte[] empty = File.ReadAllBytes(Path.Combine(fixtureRoot, "empty-diagnostic.json"));
if (!GeneratedOutputCaptureV2Reader.TryRead(empty, emptyPins, out CaptureResult? emptyResult, out error) ||
    emptyResult is not { Qualification: "DiagnosticOnly", Admission: "NotAdmitted", AcceptedZeroOutput: "NotEstablished",
        OutputInventoryStatus: "EmptyDiagnosticInventory", CapturedFileSetCompleteness: "NotEstablished", Files.Count: 0, TotalBytes: 0 })
    throw new InvalidDataException("Shared Core/HB empty diagnostic fixture failed: " + error);

Reject(positive, positivePins with { RunId = "other-run" }, "run id pin");
Reject(positive, positivePins with { ChildCreationUtcFileTimeTicks = positivePins.ChildCreationUtcFileTimeTicks + 1 }, "child creation FILETIME");
Reject(positive, positivePins with { AnalyzerCrosswalkSha256 = new string('a', 64) }, "analyzer crosswalk pin");
Reject(positive, positivePins with { ReceiptSha256 = new string('a', 64) }, "external receipt digest");
byte[] unknownSchema = Mutate(positive, text => text.Replace("circuitweave.csharp-hls-csc-generated-output-capture/v2", "unknown/v9", StringComparison.Ordinal));
Reject(unknownSchema, RePin(positivePins, unknownSchema), "unknown schema");
byte[] legacyV1 = Encoding.UTF8.GetBytes("{\"schema\":\"hybridcpu.csc-generated-output-capture/v1\"}");
Reject(legacyV1, RePin(positivePins, legacyV1), "minimal legacy V1 schema (no auto-upgrade)");

byte[] unknownField = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(positive).Replace(
    "\"admission\": \"NotAdmitted\",", "\"admission\": \"NotAdmitted\",\n  \"unreviewed\": true,", StringComparison.Ordinal));
Reject(unknownField, RePin(positivePins, unknownField), "unknown property");
byte[] traversal = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(positive).Replace(
    "captured/csc-output-001/System.Text.Json.SourceGeneration/Generated.g.cs",
    "captured/csc-output-001/../escape.g.cs", StringComparison.Ordinal));
Reject(traversal, RePin(positivePins, traversal), "captured path traversal");

string tempRoot = Path.Combine(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "TempEnv")),
    "csc-generated-output-v2-mutation-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);
try
{
    string captured = Path.Combine(tempRoot, "captured", "csc-output-001", "System.Text.Json.SourceGeneration", "Generated.g.cs");
    Directory.CreateDirectory(Path.GetDirectoryName(captured)!);
    byte[] source = File.ReadAllBytes(Path.Combine(fixtureRoot, "captured", "csc-output-001", "System.Text.Json.SourceGeneration", "Generated.g.cs"));
    source[^1] ^= 0x01;
    File.WriteAllBytes(captured, source);
    Reject(positive, RePin(positivePins with { RunBundleDirectory = tempRoot }, positive), "captured file byte mutation");
}
finally
{
    Directory.Delete(tempRoot, recursive: true);
}

Console.WriteLine("PASS shared Core/HB generated-output capture v2 reader: nonempty bytes rehashed; empty output remains NotEstablished; run/node/invocation pins, raw digest, unknown and legacy V1 schemas (no auto-upgrade), path traversal and changed file bytes refused; DiagnosticOnly/NotAdmitted.");

ExpectedPins ReadPins(JsonElement element, string bundleRoot) => new(
    element.GetProperty("runId").GetString()!, element.GetProperty("nodeKey").GetString()!,
    element.GetProperty("projectCaptureSha256").GetString()!, element.GetProperty("cscInputsSha256").GetString()!,
    element.GetProperty("targetInputReceiptSha256").GetString()!, element.GetProperty("analyzerCrosswalkSha256").GetString()!,
    element.GetProperty("probeProcessId").GetInt32(), element.GetProperty("cscProcessId").GetInt32(),
    element.GetProperty("childCreationUtcFileTimeTicks").GetInt64(), element.GetProperty("cscExitCode").GetInt32(),
    element.GetProperty("executablePath").GetString()!, element.GetProperty("executableSha256").GetString()!,
    element.GetProperty("argvSha256").GetString()!, element.GetProperty("responseSha256").GetString()!,
    element.GetProperty("generatedFilesOutRoot").GetString()!, element.GetProperty("captureDirectory").GetString()!,
    element.GetProperty("receiptSha256").GetString()!, element.GetProperty("receiptByteLength").GetInt32(), bundleRoot);

void Reject(byte[] bytes, ExpectedPins pins, string label)
{
    if (GeneratedOutputCaptureV2Reader.TryRead(bytes, pins, out _, out _))
        throw new InvalidDataException("Reader accepted " + label + ".");
}

ExpectedPins RePin(ExpectedPins pins, byte[] bytes) => pins with
{
    ReceiptSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
    ReceiptByteLength = bytes.Length
};

byte[] Mutate(byte[] bytes, Func<string, string> change) => Encoding.UTF8.GetBytes(change(Encoding.UTF8.GetString(bytes)));
