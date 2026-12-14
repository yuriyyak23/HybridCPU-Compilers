using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

static void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException("FAIL: " + message);
}

static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

static byte[] Mutate(byte[] receipt, string property, JsonNode? value)
{
    JsonObject root = JsonNode.Parse(receipt)!.AsObject();
    root[property] = value?.DeepClone();
    return JsonSerializer.SerializeToUtf8Bytes(root);
}

static void Refuse(byte[] bytes, PrototypeLinuxRtlCandidateReceiptExpectedPinsV2 pins, string label)
{
    PrototypeLinuxRtlCandidateReceiptReadResultV2 result = PrototypeLinuxRtlCandidateReceiptReaderV2.Read(bytes, pins);
    Check(!result.StructuralBindingMatched && result.Disposition is null &&
          result.Admission == "NotAdmitted" && !result.AuthenticationEstablished &&
          result.Receipt is null && result.Code == "HWI0430" && !string.IsNullOrWhiteSpace(result.Reason),
        "refusal status: " + label);
}

string fixtureRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures");
byte[] receiptBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "positive.json"));
byte[] mlirBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "input.mlir"));
byte[] rtlBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "candidate.sv"));
byte[] manifestBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "fixture-manifest.json"));
byte[] schemaBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "linux-rtl-candidate-receipt.v2.schema.json"));
var expectedFiles = new Dictionary<string, (int Bytes, string Sha256)>(StringComparer.Ordinal)
{
    ["candidate.sv"] = (97, "13b79ec329100beea71cf163f1f46c2f7f64be9af0b7c4de5af63e840a783b59"),
    ["expected-pins.json"] = (1627, "a039508b93e23e9829c696cd7cbbc6947cacfacca12a2058d8831c58735eef76"),
    ["input.mlir"] = (108, "517067ef2c8e3b13589fabca504520ec86036a9480229f03e0ef94a321a44154"),
    ["mutations.json"] = (1751, "a045eac067996731538eff4164964c8ed77810a13d69c59de04cb244e517ba79"),
    ["positive.json"] = (1935, "ca681660af00306327a6261cd06d773a9a700183357ad978cde63f0c3a5f2b1e"),
    ["fixture-manifest.json"] = (1833, "5634853744d79f6ebada3b6e35bdf6d4e49bec0c3dfb8361514da18549b469a8")
};
var expected = new PrototypeLinuxRtlCandidateReceiptExpectedPinsV2(
    "fixture-linux-emitter-receipt-v2",
    new string('1', 64), new string('2', 64), new string('3', 64), new string('4', 64),
    "517067ef2c8e3b13589fabca504520ec86036a9480229f03e0ef94a321a44154", 108,
    new string('5', 64), new string('6', 64), new string('7', 64), new string('8', 64),
    "13b79ec329100beea71cf163f1f46c2f7f64be9af0b7c4de5af63e840a783b59", 97,
    "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
    "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
    "/sys/fs/cgroup/cw.slice/fixture-linux-emitter-receipt-v2/job-0123456789abcdef0123456789abcdef",
    "100000 100000", "67108864", "16", "0", new string('9', 64),
    ["SyntheticOnly_Not8080Evidence", "ToolchainAndHostProvenanceNotEstablished", "NoRTLExecutionOrPublicationEvidence"]);

using (JsonDocument fixturePins = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixtureRoot, "expected-pins.json"))))
{
    JsonElement root = fixturePins.RootElement;
    Check(root.GetProperty("fixtureScope").GetString() == "SyntheticOnly_Not8080Evidence" &&
          root.GetProperty("admission").GetString() == "DiagnosticOnly" &&
          root.GetProperty("receiptSchema").GetString() == PrototypeLinuxRtlCandidateReceiptReaderV2.Schema,
        "fixture scope/schema labels");
    Check(Sha(manifestBytes) == "5634853744d79f6ebada3b6e35bdf6d4e49bec0c3dfb8361514da18549b469a8" &&
          Sha(schemaBytes) == "984e4c8b2b7ef36d1728fbf10957782fb3bd3943e17913ef562b0fa8aa6d87fe" &&
          Sha(receiptBytes) == "ca681660af00306327a6261cd06d773a9a700183357ad978cde63f0c3a5f2b1e" &&
          Sha(mlirBytes) == "517067ef2c8e3b13589fabca504520ec86036a9480229f03e0ef94a321a44154" &&
          Sha(rtlBytes) == "13b79ec329100beea71cf163f1f46c2f7f64be9af0b7c4de5af63e840a783b59" &&
          Sha(schemaBytes) == root.GetProperty("readerSchemaSha256").GetString(),
        "shared receipt, MLIR, RTL and schema fixture digests");
    using JsonDocument manifestDoc = JsonDocument.Parse(manifestBytes);
    string[] copiedFixtureNames = Directory.GetFiles(fixtureRoot).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();
    string[] expectedFixtureNames = [.. expectedFiles.Keys, "linux-rtl-candidate-receipt.v2.schema.json"];
    Array.Sort(expectedFixtureNames, StringComparer.Ordinal);
    Check(copiedFixtureNames.SequenceEqual(expectedFixtureNames, StringComparer.Ordinal),
        "exact copied shared fixture directory entry set");
    foreach ((string name, (int bytes, string sha256)) in expectedFiles)
    {
        byte[] content = File.ReadAllBytes(Path.Combine(fixtureRoot, name));
        Check(content.Length == bytes && Sha(content) == sha256, "shared fixture pin: " + name);
    }
    foreach (JsonElement file in manifestDoc.RootElement.GetProperty("exactInventory").GetProperty("files").EnumerateArray())
    {
        string path = file.GetProperty("path").GetString()!;
        byte[] content = File.ReadAllBytes(Path.Combine(fixtureRoot, path));
        Check(content.LongLength == file.GetProperty("bytes").GetInt64() && Sha(content) == file.GetProperty("sha256").GetString(),
            "shared fixture manifest inventory: " + path);
    }
    var listedFiles = manifestDoc.RootElement.GetProperty("exactInventory").GetProperty("files").EnumerateArray()
        .Select(file => (Path: file.GetProperty("path").GetString()!, Bytes: file.GetProperty("bytes").GetInt32(),
            Sha256: file.GetProperty("sha256").GetString()!))
        .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
    var expectedListedFiles = expectedFiles.Where(pair => pair.Key != "fixture-manifest.json")
        .Select(pair => (Path: pair.Key, Bytes: pair.Value.Bytes, Sha256: pair.Value.Sha256))
        .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
    Check(listedFiles.SequenceEqual(expectedListedFiles), "fixture manifest inventory differs from pinned entries");
    Check(manifestDoc.RootElement.GetProperty("fixtureScope").GetString() == "SyntheticOnly_Not8080Evidence" &&
          manifestDoc.RootElement.GetProperty("admission").GetString() == "DiagnosticOnly" &&
          manifestDoc.RootElement.GetProperty("disposition").GetString()!.Contains("No emitter run", StringComparison.Ordinal),
        "fixture manifest retains synthetic-only scope");
    Check(fixturePins.RootElement.GetProperty("readerSchemaSha256").GetString() ==
          "984e4c8b2b7ef36d1728fbf10957782fb3bd3943e17913ef562b0fa8aa6d87fe",
        "expected-pins fixture reader schema digest");
    Check(root.GetProperty("readerSchemaSha256").GetString() == "984e4c8b2b7ef36d1728fbf10957782fb3bd3943e17913ef562b0fa8aa6d87fe",
        "expected-pins fixture schema digest");
    Check(mlirBytes.LongLength == expected.MlirBytes && rtlBytes.LongLength == expected.OutputBytes &&
          Sha(mlirBytes) == expected.MlirSha256 && Sha(rtlBytes) == expected.OutputSha256,
        "fixture input and output match the receipt's exact digest/length pins");
}

var pass = PrototypeLinuxRtlCandidateReceiptReaderV2.Read(receiptBytes, expected);
Check(pass.StructuralBindingMatched && pass.Disposition == "CandidateOnly" && pass.Admission == "NotAdmitted" &&
      !pass.AuthenticationEstablished && pass.Code is null && pass.Reason is null && pass.Receipt is not null,
    "positive structural binding remains not admitted/authenticated");
Check(pass.Receipt!.OutputFile == "candidate.sv" && pass.Receipt.ExitCode == 0 &&
      pass.Receipt.ProfileSha256 == expected.ProfileSha256 && pass.Receipt.ProvenanceGaps.SequenceEqual(expected.ProvenanceGaps),
    "parsed receipt fields");

using (JsonDocument mutationsDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixtureRoot, "mutations.json"))))
{
    Check(mutationsDoc.RootElement.GetProperty("expectedResult").GetString() == "refuse", "mutation corpus refusal label");
    JsonElement cases = mutationsDoc.RootElement.GetProperty("cases");
    Check(cases.GetArrayLength() == 18, "canonical mutation corpus count");
    foreach (JsonElement mutation in cases.EnumerateArray())
    {
        string id = mutation.GetProperty("id").GetString()!;
        string pointer = mutation.GetProperty("path").GetString()!;
        JsonObject mutated = JsonNode.Parse(receiptBytes)!.AsObject();
        string field = pointer.TrimStart('/');
        if (mutation.TryGetProperty("operation", out JsonElement operation) && operation.GetString() == "remove")
            mutated.Remove(field);
        else
            mutated[field] = JsonNode.Parse(mutation.GetProperty("value").GetRawText());
        Refuse(JsonSerializer.SerializeToUtf8Bytes(mutated), expected, id);
    }
}

string[] gaps = ["SyntheticOnly_Not8080Evidence", "ToolchainAndHostProvenanceNotEstablished", "NoRTLExecutionOrPublicationEvidence"];
var dynamicMutations = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
{
    ["runId"] = JsonValue.Create("different-run"),
    ["requestSha256"] = JsonValue.Create(new string('a', 64)),
    ["invocationSha256"] = JsonValue.Create(new string('a', 64)),
    ["sourceSha256"] = JsonValue.Create(new string('a', 64)),
    ["selectedSymbolSha256"] = JsonValue.Create(new string('a', 64)),
    ["mlirSha256"] = JsonValue.Create(new string('a', 64)),
    ["mlirBytes"] = JsonValue.Create(109),
    ["toolchainPackageArchiveSha256"] = JsonValue.Create(new string('a', 64)),
    ["emitterSha256"] = JsonValue.Create(new string('a', 64)),
    ["bubblewrapSha256"] = JsonValue.Create(new string('a', 64)),
    ["launcherSha256"] = JsonValue.Create(new string('a', 64)),
    ["outputSha256"] = JsonValue.Create(new string('a', 64)),
    ["outputBytes"] = JsonValue.Create(98),
    ["stdoutSha256"] = JsonValue.Create(new string('a', 64)),
    ["stderrSha256"] = JsonValue.Create(new string('a', 64)),
    ["cgroupPath"] = JsonValue.Create(expected.CgroupPath + "-changed"),
    ["cpuMax"] = JsonValue.Create("99000 100000"),
    ["memoryMax"] = JsonValue.Create("67108865"),
    ["pidsMax"] = JsonValue.Create("17"),
    ["memorySwapMax"] = JsonValue.Create("1"),
    ["profileSha256"] = JsonValue.Create(new string('a', 64)),
    ["provenanceGaps"] = new JsonArray(gaps.Select(gap => JsonValue.Create(gap + "-changed")).ToArray())
};
foreach ((string field, JsonNode? replacement) in dynamicMutations)
    Refuse(Mutate(receiptBytes, field, replacement), expected, "independent dynamic pin " + field);
Check(dynamicMutations.Count == 22, "all dynamic expected-pin fields must be covered");

const string cgroupPrefix = "/sys/fs/cgroup/cw.slice/";
foreach (int pathLength in new[] { 1025, 4096 })
{
    string longSafePath = cgroupPrefix + new string('a', pathLength - cgroupPrefix.Length);
    var longPathResult = PrototypeLinuxRtlCandidateReceiptReaderV2.Read(
        Mutate(receiptBytes, "cgroupPath", JsonValue.Create(longSafePath)), expected with { CgroupPath = longSafePath });
    Check(longSafePath.Length == pathLength && longPathResult.StructuralBindingMatched &&
          longPathResult.Disposition == "CandidateOnly" && longPathResult.Admission == "NotAdmitted" &&
          !longPathResult.AuthenticationEstablished && longPathResult.Code is null,
        "schema-bounded cgroup path length accepted: " + pathLength);
}
string overlongCgroupPath = cgroupPrefix + new string('a', 4097 - cgroupPrefix.Length);
Refuse(Mutate(receiptBytes, "cgroupPath", JsonValue.Create(overlongCgroupPath)), expected,
    "cgroup path exceeds 4096-character schema bound");

var duplicate = Encoding.UTF8.GetString(receiptBytes).Replace(
    "\"qualification\": \"CandidateOnly\",",
    "\"qualification\": \"CandidateOnly\",\n  \"qualification\": \"CandidateOnly\",", StringComparison.Ordinal);
Refuse(Encoding.UTF8.GetBytes(duplicate), expected, "duplicate property");
Refuse(Encoding.UTF8.GetBytes(new string(' ', PrototypeLinuxRtlCandidateReceiptReaderV2.MaximumDocumentBytes + 1)), expected, "document bound");
JsonObject deep = JsonNode.Parse(receiptBytes)!.AsObject();
deep["provenanceGaps"] = JsonNode.Parse("[[[[[[[[[\"x\"]]]]]]]]]");
Refuse(JsonSerializer.SerializeToUtf8Bytes(deep), expected, "JSON depth bound");
Refuse(Mutate(receiptBytes, "mlirBytes", JsonValue.Create(4 * 1024 * 1024 + 1)), expected, "profile maximum input bound");
Refuse(Mutate(receiptBytes, "outputBytes", JsonValue.Create(16 * 1024 * 1024 + 1)), expected, "profile maximum output bound");
Refuse(Mutate(receiptBytes, "provenanceGaps", new JsonArray(Enumerable.Range(0, 17).Select(index => JsonValue.Create("gap-" + index)).ToArray())), expected, "provenance count bound");
Refuse(Mutate(receiptBytes, "provenanceGaps", new JsonArray("repeat", "repeat")), expected, "duplicate provenance gap");
Refuse(Mutate(receiptBytes, "provenanceGaps", new JsonArray(new string('x', 257))), expected, "provenance character bound");
foreach ((string field, string replacement) in new[]
         {
             ("cpuMax", "100001 100000"), ("memoryMax", "2147483649"), ("pidsMax", "129"),
             ("memorySwapMax", "1"), ("cgroupPath", "/sys/fs/cgroup/other/job-1"),
             ("cpuMax", new string('1', 65)), ("memoryMax", "67108864\n")
         })
    Refuse(Mutate(receiptBytes, field, JsonValue.Create(replacement)), expected, "resource/cgroup bound " + field);
var noPins = PrototypeLinuxRtlCandidateReceiptReaderV2.Read(receiptBytes, null);
Check(!noPins.StructuralBindingMatched && noPins.Disposition is null && noPins.Admission == "NotAdmitted" &&
      !noPins.AuthenticationEstablished && noPins.Receipt is null && noPins.Code == "HWI0430",
    "missing expected pins refused");

Console.WriteLine("Linux emitter receipt v2 structural and refusal checks passed; authentication remains NotEstablished and admission remains NotAdmitted.");
