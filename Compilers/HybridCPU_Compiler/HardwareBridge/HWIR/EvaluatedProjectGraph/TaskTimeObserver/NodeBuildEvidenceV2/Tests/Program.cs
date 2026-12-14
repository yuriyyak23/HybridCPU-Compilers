using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HybridCPU.HardwareBridge.NodeBuildEvidenceV2;

var executedRefusalCases = new HashSet<string>(StringComparer.Ordinal);
string fixtureRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures", "csharp-hls-node-build-evidence-v2");
RequireArtifactPin(Path.Combine(AppContext.BaseDirectory, "Schemas", "csharp-hls-node-build-evidence.v2.schema.json"),
    5901, "2834703ebf1203af7be201b619efead5fd6b3418a7541501b30e5300263229df", "shared Core v2 schema");
RequireFixturePin("positive.synthetic-not-8080.json", 6330, "ab6f7bd6607d97864d1d9e0ad6c48f49686528ae915a83724647a98e2734cae5");
RequireFixturePin("external-pins.synthetic-not-8080.json", 1056, "d04eacec1a7a6185330a435b2b10d18e01efaae0c299276ed8c74cf9d0eff104");
RequireFixturePin("refusal-matrix.synthetic-not-8080.json", 3401, "1760718a4f8d5cb1d69a0f611dd2bb93b680de2582a38f9f749cfb75422e7167");
V2Case source = LoadCase(fixtureRoot);
Require(CSharpHlsNodeBuildEvidenceV2Reader.TryRead(source.ObservationBytes, source.RootBytes.RunManifest,
    source.RootBytes.Project, source.RootBytes.ProjectAssets, source.RootBytes.TargetInputCapture,
    source.RootBytes.CscInputCapture, source.RootBytes.AnalyzerCrosswalk, source.RetainedBytes, source.Pins,
    out CSharpHlsNodeBuildEvidenceV2Result? accepted, out string error), "positive synthetic v2 fixture refused: " + error);
Require(accepted is { Qualification: "DiagnosticOnly", Admission: "NotAdmitted", CompileCount: 1,
    ReferenceCount: 1, AnalyzerCount: 1, AnalyzerConfigCount: 1, AdditionalFileCount: 1, PackageAssetCount: 1,
    PhaseCount: 5, Correlation: "PinnedResponseParsed;OrderedInputPathsMatched;RetainedBytesVerified" }, "positive result incomplete or promoted");
Require(accepted!.Limitations.Contains("CscConsumptionNotEstablished", StringComparison.Ordinal), "Csc consumption limitation missing");
Require(accepted.Limitations.Contains("AnalyzerRuntimeDependencyClosureNotEvaluated", StringComparison.Ordinal), "analyzer closure limitation missing");
JsonObject analyzerConfigRow = source.Observation["finalCompilerInputs"]!["analyzerConfigs"]![0]!.AsObject();
string analyzerConfigPath = (string)analyzerConfigRow["stagedPath"]!;
byte[] analyzerConfigBytes = source.RetainedBytes[analyzerConfigPath].ToArray();
Require((string?)analyzerConfigRow["compilerPath"] == @"C:\fixture\configs\.globalconfig" &&
    (string?)analyzerConfigRow["sha256"] == Sha(analyzerConfigBytes) &&
    (int?)analyzerConfigRow["byteLength"] == analyzerConfigBytes.Length,
    "positive AnalyzerConfig row is not pinned to its response path and retained bytes");

string multiFixtureRoot = Path.Combine(fixtureRoot, "multi-analyzerconfigs.synthetic-not-8080");
string multiObservationPath = Path.Combine(multiFixtureRoot, "positive.synthetic-not-8080.json");
RequireArtifactPin(multiObservationPath, 6756,
    "852fb9d325638c899c6d0b2e83bd7743edb52fdecb4191e517a5e0edff5ecd47", "two-AnalyzerConfig positive fixture");
RequireArtifactPin(Path.Combine(multiFixtureRoot, "retained", "configs", "repo.config"), 17,
    "68dcdc23ed0335865aab479356de7eed708381d55b7ecb679dde921c7a8ff0f8", "second AnalyzerConfig bytes");
V2Case multiAnalyzerConfig = LoadCase(multiFixtureRoot);
Require(TryRead(multiAnalyzerConfig, out CSharpHlsNodeBuildEvidenceV2Result? multiAccepted, out string multiError),
    "two-AnalyzerConfig synthetic positive fixture refused: " + multiError);
Require(multiAccepted is { Qualification: "DiagnosticOnly", Admission: "NotAdmitted", AnalyzerConfigCount: 2,
    Correlation: "PinnedResponseParsed;OrderedInputPathsMatched;RetainedBytesVerified" },
    "two-AnalyzerConfig result incomplete or promoted");
JsonArray multiConfigRows = multiAnalyzerConfig.Observation["finalCompilerInputs"]!["analyzerConfigs"]!.AsArray();
Require(multiConfigRows.Count == 2 &&
        (string?)multiConfigRows[0]!["compilerPath"] == @"C:\fixture\configs\.globalconfig" &&
        (string?)multiConfigRows[1]!["compilerPath"] == @"C:\fixture\configs\repo.config",
    "two-AnalyzerConfig rows do not preserve exact response operand order");
foreach (JsonObject row in multiConfigRows.Select(node => node!.AsObject()))
{
    string stagedPath = (string)row["stagedPath"]!;
    byte[] bytes = multiAnalyzerConfig.RetainedBytes[stagedPath].ToArray();
    Require((string?)row["sha256"] == Sha(bytes) && (int?)row["byteLength"] == bytes.Length,
        "two-AnalyzerConfig row is not pinned to its retained bytes: " + stagedPath);
}
ExpectRefusal("analyzerconfig-row-order-mismatch", multiAnalyzerConfig, item =>
{
    JsonArray rows = item.Observation["finalCompilerInputs"]!["analyzerConfigs"]!.AsArray();
    JsonNode? first = rows[0]!.DeepClone();
    rows[0] = rows[1]!.DeepClone();
    rows[1] = first;
});
V2Case duplicateAnalyzerConfigOperand = Clone(source);
const string responsePath = "retained/probe.rsp";
const string expandedArgvPath = "retained/expanded-argv.json";
const string analyzerConfigArgument = "/analyzerconfig:\"C:\\fixture\\configs\\.globalconfig\"";
string responseText = System.Text.Encoding.UTF8.GetString(duplicateAnalyzerConfigOperand.RetainedBytes[responsePath].ToArray());
string duplicateResponseText = responseText.Replace(analyzerConfigArgument,
    analyzerConfigArgument + " " + analyzerConfigArgument, StringComparison.Ordinal);
Require(!string.Equals(responseText, duplicateResponseText, StringComparison.Ordinal),
    "duplicate analyzerconfig response operand mutation did not apply");
SetRetainedArtifact(duplicateAnalyzerConfigOperand, responsePath,
    System.Text.Encoding.UTF8.GetBytes(duplicateResponseText));
JsonArray duplicateExpandedArgv = JsonNode.Parse(
    duplicateAnalyzerConfigOperand.RetainedBytes[expandedArgvPath].ToArray())!.AsArray();
int analyzerConfigArgumentIndex = -1;
for (int index = 0; index < duplicateExpandedArgv.Count; index++)
{
    if (duplicateExpandedArgv[index]?.GetValue<string>() !=
        "/analyzerconfig:C:\\fixture\\configs\\.globalconfig") continue;
    analyzerConfigArgumentIndex = index;
    break;
}
Require(analyzerConfigArgumentIndex >= 0, "expanded argv has no analyzerconfig operand to duplicate");
duplicateExpandedArgv.Insert(analyzerConfigArgumentIndex + 1,
    duplicateExpandedArgv[analyzerConfigArgumentIndex]!.DeepClone());
byte[] duplicateExpandedArgvBytes = JsonSerializer.SerializeToUtf8Bytes(duplicateExpandedArgv);
SetRetainedArtifact(duplicateAnalyzerConfigOperand, expandedArgvPath, duplicateExpandedArgvBytes);
JsonArray duplicateConfigRows = duplicateAnalyzerConfigOperand.Observation["finalCompilerInputs"]!["analyzerConfigs"]!.AsArray();
JsonObject duplicateConfigRow = duplicateConfigRows[0]!.AsObject().DeepClone().AsObject();
string duplicateConfigStagedPath = "retained/configs/duplicate.globalconfig";
duplicateConfigRow["stagedPath"] = duplicateConfigStagedPath;
byte[] duplicateConfigBytes = duplicateAnalyzerConfigOperand.RetainedBytes[
    (string)duplicateConfigRows[0]!["stagedPath"]!].ToArray();
duplicateAnalyzerConfigOperand.RetainedBytes.Add(duplicateConfigStagedPath, duplicateConfigBytes);
duplicateAnalyzerConfigOperand.Observation["retainedArtifacts"]!.AsArray().Add(new JsonObject
{
    ["sha256"] = Sha(duplicateConfigBytes),
    ["stagedPath"] = duplicateConfigStagedPath,
    ["byteLength"] = duplicateConfigBytes.Length
});
duplicateConfigRows.Add(duplicateConfigRow);
ReplaceCapture(duplicateAnalyzerConfigOperand,
    "92511674500df89a1b4e4c591162a1c7dec7d1ea272ac7ea8c4f8dbb9ce16464",
    Sha(duplicateExpandedArgvBytes));
duplicateAnalyzerConfigOperand.ObservationBytesRefresh();
Require(!TryRead(duplicateAnalyzerConfigOperand, out _, out string duplicateAnalyzerConfigError) &&
    duplicateAnalyzerConfigError.Contains("Duplicate compiler or staged path", StringComparison.Ordinal),
    "duplicate /analyzerconfig operand row was not specifically refused: " + duplicateAnalyzerConfigError);
Require(executedRefusalCases.Add("duplicate-analyzerconfig-operand"),
    "duplicate analyzerconfig operand refusal was already recorded");

V2Case duplicateOperandWithoutRow = Clone(source);
string singleRowResponse = System.Text.Encoding.UTF8.GetString(
    duplicateOperandWithoutRow.RetainedBytes[responsePath].ToArray());
string duplicatedResponse = singleRowResponse.Replace(analyzerConfigArgument,
    analyzerConfigArgument + " " + analyzerConfigArgument, StringComparison.Ordinal);
Require(!string.Equals(singleRowResponse, duplicatedResponse, StringComparison.Ordinal),
    "single-row duplicate analyzerconfig response mutation did not apply");
SetRetainedArtifact(duplicateOperandWithoutRow, responsePath,
    System.Text.Encoding.UTF8.GetBytes(duplicatedResponse));
JsonArray singleRowExpandedArgv = JsonNode.Parse(
    duplicateOperandWithoutRow.RetainedBytes[expandedArgvPath].ToArray())!.AsArray();
int singleRowOperandIndex = -1;
for (int index = 0; index < singleRowExpandedArgv.Count; index++)
{
    if (singleRowExpandedArgv[index]?.GetValue<string>() !=
        "/analyzerconfig:C:\\fixture\\configs\\.globalconfig") continue;
    singleRowOperandIndex = index;
    break;
}
Require(singleRowOperandIndex >= 0, "single-row expanded argv has no analyzerconfig operand to duplicate");
singleRowExpandedArgv.Insert(singleRowOperandIndex + 1,
    singleRowExpandedArgv[singleRowOperandIndex]!.DeepClone());
byte[] singleRowExpandedBytes = JsonSerializer.SerializeToUtf8Bytes(singleRowExpandedArgv);
SetRetainedArtifact(duplicateOperandWithoutRow, expandedArgvPath, singleRowExpandedBytes);
ReplaceCapture(duplicateOperandWithoutRow,
    "92511674500df89a1b4e4c591162a1c7dec7d1ea272ac7ea8c4f8dbb9ce16464",
    Sha(singleRowExpandedBytes));
Require(duplicateOperandWithoutRow.Observation["finalCompilerInputs"]!["analyzerConfigs"]!.AsArray().Count == 1,
    "single-row duplicate operand mutation unexpectedly changed the final input rows");
duplicateOperandWithoutRow.ObservationBytesRefresh();
Require(!TryRead(duplicateOperandWithoutRow, out _, out string duplicateWithoutRowError) &&
    duplicateWithoutRowError.Contains("counts differ for analyzerConfigs", StringComparison.Ordinal),
    "duplicate analyzerconfig response/argv operands with one consistent row were not refused by operand-to-row count: " + duplicateWithoutRowError);
Require(executedRefusalCases.Add("duplicate-analyzerconfig-operand-with-single-row"),
    "single-row duplicate analyzerconfig operand refusal was already recorded");

string relativeFixtureRoot = Path.Combine(fixtureRoot, "relative-analyzerconfig.synthetic-not-8080");
RequireArtifactPin(Path.Combine(relativeFixtureRoot, "positive.synthetic-not-8080.json"), 6763,
    "b0789591fdb9d43d83ff905757e1bc0974a47c40598197918d7bc4f1abe2970a", "relative-AnalyzerConfig positive fixture");
RequireArtifactPin(Path.Combine(relativeFixtureRoot, "external-pins.synthetic-not-8080.json"), 1056,
    "3237a2ef453406556f5cbaffe0ccc97a3290427d877281267d2c800eb3c17094", "relative-AnalyzerConfig external pins");
RequireArtifactPin(Path.Combine(relativeFixtureRoot, "roots", "csc-input-capture.json"), 863,
    "dcc6840546e6719150644b9c8656ecb837a32748ac3a91ab8885db3ac1dbe509", "relative-AnalyzerConfig Csc input capture");
V2Case relativeAnalyzerConfig = LoadCase(relativeFixtureRoot);
Require(TryRead(relativeAnalyzerConfig, out CSharpHlsNodeBuildEvidenceV2Result? relativeAccepted, out string relativeError),
    "relative-AnalyzerConfig synthetic positive fixture refused: " + relativeError);
Require(relativeAccepted is { Qualification: "DiagnosticOnly", Admission: "NotAdmitted", AnalyzerConfigCount: 2,
    Correlation: "PinnedResponseParsed;OrderedInputPathsMatched;RetainedBytesVerified" },
    "relative-AnalyzerConfig result incomplete or promoted");
JsonArray relativeConfigRows = relativeAnalyzerConfig.Observation["finalCompilerInputs"]!["analyzerConfigs"]!.AsArray();
string relativeWorkingDirectory = (string)relativeAnalyzerConfig.Observation["cscInvocation"]!["workingDirectory"]!;
Require(relativeConfigRows.Count == 2 &&
        (string?)relativeConfigRows[0]!["compilerPath"] == Path.GetFullPath(Path.Combine(relativeWorkingDirectory, "..", "configs", ".globalconfig")) &&
        (string?)relativeConfigRows[1]!["compilerPath"] == @"C:\fixture\configs\repo.config",
    "relative-AnalyzerConfig rows do not resolve from the Csc working directory in response order");
foreach (JsonObject row in relativeConfigRows.Select(node => node!.AsObject()))
{
    string stagedPath = (string)row["stagedPath"]!;
    byte[] bytes = relativeAnalyzerConfig.RetainedBytes[stagedPath].ToArray();
    Require((string?)row["sha256"] == Sha(bytes) && (int?)row["byteLength"] == bytes.Length,
        "relative-AnalyzerConfig row is not pinned to its retained bytes: " + stagedPath);
}
ExpectRefusal("analyzerconfig-unresolved-relative-row", relativeAnalyzerConfig, item =>
    item.Observation["finalCompilerInputs"]!["analyzerConfigs"]![0]!["compilerPath"] = "../configs/.globalconfig");

ExpectRefusal("staged-byte-mutation", source, item => item.RetainedBytes["retained/compile/sample.cs"] = "mutated source bytes"u8.ToArray());
ExpectRefusal("compiler-path-mismatch", source, item => item.Observation["finalCompilerInputs"]!["compile"]![0]!["compilerPath"] = "C:\\fixture\\source\\Other.cs");
ExpectRefusal("response-path-mismatch", source, item => ReplaceArtifact(item, "retained/argv.json", "[\"/noconfig\",\"@C:\\\\fixture\\\\wrong.rsp\"]"u8.ToArray()));
ExpectRefusal("missing-retained-byte", source, item => item.RetainedBytes.Remove("retained/analyzers/Example.dll"));
ExpectRefusal("extra-retained-byte", source, item => item.RetainedBytes["retained/extra.bin"] = "extra"u8.ToArray());
ExpectRefusal("duplicate-input-path", source, item => item.Observation["finalCompilerInputs"]!["references"]!.AsArray().Add(item.Observation["finalCompilerInputs"]!["references"]![0]!.DeepClone()));
ExpectRefusal("unknown-parser", source, item => item.Observation["responseParser"] = "unknown/1.0");
ExpectRefusal("out-of-order-phase", source, item =>
{
    JsonArray phases = item.Observation["phases"]!.AsArray();
    JsonNode? held = phases[1]!.DeepClone(); phases[1] = phases[2]!.DeepClone(); phases[2] = held;
});
ExpectRefusal("qualification-promotion", source, item => item.Observation["qualification"] = "Engineering");
ExpectRefusal("admission-promotion", source, item => item.Observation["admission"] = "Admitted");
ExpectRefusal("nonzero-csc-exit", source, item => item.Observation["cscInvocation"]!["exitCode"] = 1);
ExpectRefusal("csc-argv-capture-mismatch", source, item => ReplaceCapture(item, "92511674500df89a1b4e4c591162a1c7dec7d1ea272ac7ea8c4f8dbb9ce16464", new string('0', 64)));
ExpectRefusal("csc-captured-path-mismatch", source, item => ReplaceCapture(item, "Sample One.cs", "Sample Two.cs"));
ExpectRefusal("csc-captured-row-sha-mismatch", source, item => ReplaceCapture(item, "3ba07263bda5311d06b8bfa4928fd1c3e1c9bb09fe7a2d9333dfebdaf0267e90", new string('0', 64)));
ExpectRefusal("csc-captured-row-length-mismatch", source, item => ReplaceCapture(item, "\"bytes\": 30", "\"bytes\": 31"));
ExpectRefusal("csc-defines-mismatch", source, item => ReplaceCapture(item, "TRACE", "TRACF"));
ExpectRefusal("missing-analyzerconfig-row", source, item => item.Observation["finalCompilerInputs"]!["analyzerConfigs"]!.AsArray().Clear());
ExpectRefusal("extra-analyzerconfig-row", source, item => item.Observation["finalCompilerInputs"]!["analyzerConfigs"]!.AsArray()
    .Add(item.Observation["finalCompilerInputs"]!["analyzerConfigs"]![0]!.DeepClone()));
ExpectRefusal("analyzerconfig-compiler-path-mismatch", source, item =>
    item.Observation["finalCompilerInputs"]!["analyzerConfigs"]![0]!["compilerPath"] =
        "C:\\fixture\\wrong.globalconfig");
ExpectRefusal("missing-analyzerconfig-artifact", source, item => item.RetainedBytes.Remove(analyzerConfigPath));
ExpectRefusal("analyzerconfig-response-path-mismatch", source, item =>
{
    const string responsePath = "retained/probe.rsp";
    const string expandedPath = "retained/expanded-argv.json";
    string responseText = System.Text.Encoding.UTF8.GetString(item.RetainedBytes[responsePath].ToArray());
    string updatedResponse = responseText.Replace(".globalconfig", ".foobarconfig", StringComparison.Ordinal);
    Require(!string.Equals(responseText, updatedResponse, StringComparison.Ordinal), "analyzerconfig response path mutation did not apply");
    SetRetainedArtifact(item, responsePath, System.Text.Encoding.UTF8.GetBytes(updatedResponse));

    string oldExpandedSha = Sha(item.RetainedBytes[expandedPath].ToArray());
    JsonArray expanded = JsonNode.Parse(item.RetainedBytes[expandedPath].ToArray())!.AsArray();
    bool changedPath = false;
    for (int index = 0; index < expanded.Count; index++)
    {
        string? argument = expanded[index]?.GetValue<string>();
        if (argument?.StartsWith("/analyzerconfig:", StringComparison.OrdinalIgnoreCase) != true) continue;
        expanded[index] = argument.Replace(".globalconfig", ".foobarconfig", StringComparison.Ordinal);
        changedPath = true;
    }
    Require(changedPath, "expanded argv analyzerconfig path mutation did not apply");
    byte[] updatedExpanded = JsonSerializer.SerializeToUtf8Bytes(expanded);
    SetRetainedArtifact(item, expandedPath, updatedExpanded);
    ReplaceCapture(item, oldExpandedSha, Sha(updatedExpanded));
});
ExpectRefusal("analyzerconfig-byte-sha-mismatch", source, item =>
{
    byte[] bytes = item.RetainedBytes[analyzerConfigPath].ToArray();
    bytes[^1] ^= 1;
    item.RetainedBytes[analyzerConfigPath] = bytes;
});
ExpectRefusal("analyzerconfig-byte-length-mismatch", source, item =>
    item.RetainedBytes[analyzerConfigPath] = item.RetainedBytes[analyzerConfigPath].ToArray().Append((byte)' ').ToArray());
ExpectRefusal("extra-analyzerconfig-artifact", source, item =>
{
    const string stagedPath = "retained/configs/extra.globalconfig";
    byte[] bytes = "is_global = false"u8.ToArray();
    item.RetainedBytes.Add(stagedPath, bytes);
    item.Observation["retainedArtifacts"]!.AsArray().Add(new JsonObject
    {
        ["sha256"] = Sha(bytes),
        ["stagedPath"] = stagedPath,
        ["byteLength"] = bytes.Length
    });
});
ExpectRefusal("run-id-mismatch", source, item => item.Observation["runId"] = "fixture-run/other");
ExpectRefusal("node-key-mismatch", source, item => item.Observation["nodeKey"] = "fixture-node/other");
ExpectRefusal("csc-invocation-node-key-mismatch", source,
    item => item.Observation["cscInvocation"]!["nodeKey"] = "fixture-node/other");
ExpectRefusal("run-manifest-pin-mismatch", source,
    item => item.Observation["runManifest"]!["sha256"] = new string('0', 64));
ExpectRefusal("project-pin-mismatch", source,
    item => item.Observation["project"]!["sha256"] = new string('0', 64));
ExpectRefusal("project-assets-pin-mismatch", source,
    item => item.Observation["projectAssets"]!["sha256"] = new string('0', 64));
ExpectRefusal("target-input-pin-mismatch", source,
    item => item.Observation["targetInputCapture"]!["sha256"] = new string('0', 64));
ExpectRefusal("csc-input-pin-mismatch", source,
    item => item.Observation["cscInputCapture"]!["sha256"] = new string('0', 64));
ExpectRefusal("analyzer-crosswalk-pin-mismatch", source,
    item => item.Observation["analyzerCrosswalk"]!["sha256"] = new string('0', 64));
ExpectRefusal("unknown-contract-version", source, item => item.Observation["schema"] = "circuitweave.csharp-hls-node-build-evidence/v3");
ExpectRefusal("unknown-json-property", source, item => item.Observation["unexpected"] = true);
V2Case pinnedUnknownVersion = Clone(source);
pinnedUnknownVersion.Observation["schema"] = "circuitweave.csharp-hls-node-build-evidence/v3";
pinnedUnknownVersion.ObservationBytesRefresh();
Require(pinnedUnknownVersion.ObservationBytes.Length == 4839 &&
    Sha(pinnedUnknownVersion.ObservationBytes) == "76d3449b14dbf383ee2a2868282a08faec9860d3d5d2f93b78b422a6b24e26d7",
    "The shared v3 unknown-contract mutation bytes drifted.");
Require(!TryRead(pinnedUnknownVersion, out _, out _), "The pinned v3 unknown-contract mutation was accepted.");
ExpectRawRefusal("exact-observation-bytes-mismatch", source, item =>
{
    byte[] changed = item.ObservationBytes.ToArray();
    byte[] marker = "\"admission\": \"NotAdmitted\""u8.ToArray();
    int offset = changed.AsSpan().IndexOf(marker);
    Require(offset >= 0, "exact-byte mutation marker not found");
    changed[offset + marker.Length - 2] = (byte)'X';
    return changed;
});

string rawJson = System.Text.Encoding.UTF8.GetString(source.ObservationBytes);
string duplicateJson = rawJson.Replace("\"nodeKey\": \"fixture-node/net11.0\"", "\"nodeKey\": \"fixture-node/net11.0\", \"nodeKey\": \"fixture-node/net11.0\"", StringComparison.Ordinal);
Require(!string.Equals(rawJson, duplicateJson, StringComparison.Ordinal), "duplicate property mutation did not apply");
V2Case duplicateProperty = Clone(source);
duplicateProperty.ObservationBytes = System.Text.Encoding.UTF8.GetBytes(duplicateJson);
Require(!TryRead(duplicateProperty, out _, out _), "duplicate JSON property accepted");
executedRefusalCases.Add("duplicate-json-property");
VerifySharedRefusalMatrix(fixtureRoot, executedRefusalCases);
SnapshotRequestIdentityChecks.Run();

Console.WriteLine($"NodeBuildEvidence v2 shared synthetic fixtures passed: single-, two-, and relative-AnalyzerConfig positive fixtures and {executedRefusalCases.Count} refusal mutations; duplicate analyzerconfig operand row and duplicate operand with one row refused; AnalyzerConfig response paths, row order and retained bytes are pinned, missing/extra/misordered/unresolved rows and artifacts refuse; result remains DiagnosticOnly/NotAdmitted; Csc consumption and analyzer dependency closure are NotEstablished.");

static void VerifySharedRefusalMatrix(string fixtureRoot, HashSet<string> executedRefusalCases)
{
    using JsonDocument matrix = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixtureRoot, "refusal-matrix.synthetic-not-8080.json")));
    JsonElement root = matrix.RootElement;
    Require(root.GetProperty("schema").GetString() == "circuitweave.csharp-hls-node-build-evidence/v2-refusal-matrix", "shared refusal matrix schema mismatch");
    Require(root.GetProperty("qualification").GetString() == "DiagnosticOnly" && root.GetProperty("admission").GetString() == "NotAdmitted", "shared refusal matrix disposition mismatch");
    string[] ids = root.GetProperty("cases").EnumerateArray().Select(row =>
    {
        Require(row.GetProperty("expected").GetString() == "refuse", "shared matrix contains a non-refusal expectation");
        return row.GetProperty("id").GetString()!;
    }).ToArray();
    string[] local = executedRefusalCases.Except(ids, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    Require(ids.Distinct(StringComparer.Ordinal).Count() == ids.Length && ids.Order(StringComparer.Ordinal).SequenceEqual(executedRefusalCases.Intersect(ids, StringComparer.Ordinal).Order(StringComparer.Ordinal), StringComparer.Ordinal), "HB did not execute every shared Core refusal category");
    Require(local.SequenceEqual(["duplicate-analyzerconfig-operand", "duplicate-analyzerconfig-operand-with-single-row", "exact-observation-bytes-mismatch"], StringComparer.Ordinal), "Unexpected local refusal coverage outside the shared Core matrix: " + string.Join(",", local));
}

static V2Case LoadCase(string fixtureRoot)
{
    string positivePath = Path.Combine(fixtureRoot, "positive.synthetic-not-8080.json");
    byte[] observation = File.ReadAllBytes(positivePath);
    JsonObject root = JsonNode.Parse(observation)!.AsObject();
    JsonObject pinDoc = JsonNode.Parse(File.ReadAllBytes(Path.Combine(fixtureRoot, "external-pins.synthetic-not-8080.json")))!.AsObject();
    Require((string?)pinDoc["schema"] == "circuitweave.csharp-hls-node-build-evidence/v2-fixture-external-pins", "external pin fixture schema mismatch");
    JsonObject artifacts = pinDoc["artifacts"]!.AsObject();
    CSharpHlsNodeBuildEvidenceV2ArtifactPin Pin(string name) => artifacts[name]!.Deserialize<CSharpHlsNodeBuildEvidenceV2ArtifactPin>(JsonOptions())!;
    var pins = new CSharpHlsNodeBuildEvidenceV2Pins((string)pinDoc["runId"]!, (string)pinDoc["nodeKey"]!,
        Pin("runManifest"), Pin("project"), Pin("projectAssets"), Pin("targetInputCapture"), Pin("cscInputCapture"), Pin("analyzerCrosswalk"));
    byte[] ReadRoot(string name) => File.ReadAllBytes(Path.Combine(fixtureRoot, "roots", name));
    var roots = new RootBytes(ReadRoot("run-manifest.json"), ReadRoot("project.csproj"), ReadRoot("project-assets.json"),
        ReadRoot("target-input-capture.json"), ReadRoot("csc-input-capture.json"), ReadRoot("analyzer-crosswalk.json"));
    var retained = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
    foreach (JsonObject row in root["retainedArtifacts"]!.AsArray().Select(node => node!.AsObject()))
    {
        string path = (string)row["stagedPath"]!;
        string diskPath = Path.Combine(fixtureRoot, path.Replace('/', Path.DirectorySeparatorChar));
        retained.Add(path, File.ReadAllBytes(diskPath));
    }
    return new(observation, root, roots, retained, pins);
}

static V2Case Clone(V2Case source) => new(source.ObservationBytes.ToArray(), JsonNode.Parse(source.ObservationBytes)!.AsObject(),
    new(source.RootBytes.RunManifest.ToArray(), source.RootBytes.Project.ToArray(), source.RootBytes.ProjectAssets.ToArray(),
        source.RootBytes.TargetInputCapture.ToArray(), source.RootBytes.CscInputCapture.ToArray(), source.RootBytes.AnalyzerCrosswalk.ToArray()),
    source.RetainedBytes.ToDictionary(pair => pair.Key, pair => (ReadOnlyMemory<byte>)pair.Value.ToArray(), StringComparer.Ordinal), source.Pins);

static void ReplaceCapture(V2Case item, string oldValue, string newValue)
{
    string capture = System.Text.Encoding.UTF8.GetString(item.RootBytes.CscInputCapture);
    string updated = capture.Replace(oldValue, newValue, StringComparison.Ordinal);
    Require(!string.Equals(capture, updated, StringComparison.Ordinal), "capture mutation did not apply");
    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(updated);
    Require(bytes.Length == item.RootBytes.CscInputCapture.Length, "capture mutation changed byte length");
    bytes.CopyTo(item.RootBytes.CscInputCapture, 0);
    CSharpHlsNodeBuildEvidenceV2ArtifactPin changedPin = new(Sha(bytes), bytes.Length);
    item.Pins = item.Pins with { CscInputCapture = changedPin };
    item.Observation["cscInputCapture"]!["sha256"] = changedPin.Sha256;
    item.Observation["cscInputCapture"]!["byteLength"] = changedPin.ByteLength;
}

static void ReplaceArtifact(V2Case item, string stagedPath, byte[] bytes)
{
    item.RetainedBytes[stagedPath] = bytes;
    string sha = Sha(bytes);
    JsonObject retainedPin = item.Observation["retainedArtifacts"]!.AsArray().Select(node => node!.AsObject()).Single(row => (string)row["stagedPath"]! == stagedPath);
    retainedPin["sha256"] = sha;
    retainedPin["byteLength"] = bytes.Length;
    JsonObject invocationPin = stagedPath == (string)item.Observation["cscInvocation"]!["argvArtifact"]!["stagedPath"]!
        ? item.Observation["cscInvocation"]!["argvArtifact"]!.AsObject()
        : item.Observation["cscInvocation"]!["responseArtifact"]!.AsObject();
    invocationPin["sha256"] = sha;
    invocationPin["byteLength"] = bytes.Length;
    item.Observation = JsonNode.Parse(JsonSerializer.SerializeToUtf8Bytes(item.Observation))!.AsObject();
    item.ObservationBytesRefresh();
}

static void SetRetainedArtifact(V2Case item, string stagedPath, byte[] bytes)
{
    item.RetainedBytes[stagedPath] = bytes;
    string sha = Sha(bytes);
    JsonObject retainedPin = item.Observation["retainedArtifacts"]!.AsArray().Select(node => node!.AsObject())
        .Single(row => (string)row["stagedPath"]! == stagedPath);
    retainedPin["sha256"] = sha;
    retainedPin["byteLength"] = bytes.Length;
    JsonObject invocation = item.Observation["cscInvocation"]!.AsObject();
    foreach (string referenceName in new[] { "argvArtifact", "expandedArgvArtifact", "responseArtifact" })
    {
        JsonObject reference = invocation[referenceName]!.AsObject();
        if ((string)reference["stagedPath"]! != stagedPath) continue;
        reference["sha256"] = sha;
        reference["byteLength"] = bytes.Length;
    }
}

void ExpectRefusal(string id, V2Case source, Action<V2Case> mutate)
{
    V2Case item = Clone(source);
    mutate(item);
    item.ObservationBytesRefresh();
    Require(!TryRead(item, out _, out _), "mutation accepted: " + id);
    Require(executedRefusalCases.Add(id), "duplicate executed refusal id: " + id);
}

void ExpectRawRefusal(string id, V2Case source, Func<V2Case, byte[]> mutate)
{
    V2Case item = Clone(source);
    item.ObservationBytes = mutate(item);
    Require(!TryRead(item, out _, out _), "raw-byte mutation accepted: " + id);
    Require(executedRefusalCases.Add(id), "duplicate executed refusal id: " + id);
}

static bool TryRead(V2Case item, out CSharpHlsNodeBuildEvidenceV2Result? result, out string error) =>
    CSharpHlsNodeBuildEvidenceV2Reader.TryRead(item.ObservationBytes, item.RootBytes.RunManifest, item.RootBytes.Project,
        item.RootBytes.ProjectAssets, item.RootBytes.TargetInputCapture, item.RootBytes.CscInputCapture,
        item.RootBytes.AnalyzerCrosswalk, item.RetainedBytes, item.Pins, out result, out error);

static JsonSerializerOptions JsonOptions() => new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static void RequireFixturePin(string name, int expectedLength, string expectedSha256)
{
    string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "csharp-hls-node-build-evidence-v2", name);
    RequireArtifactPin(path, expectedLength, expectedSha256, name);
}
static void RequireArtifactPin(string path, int expectedLength, string expectedSha256, string label)
{
    byte[] bytes = File.ReadAllBytes(path);
    if (bytes.Length != expectedLength || !string.Equals(Sha(bytes), expectedSha256, StringComparison.Ordinal))
        throw new InvalidDataException("Shared Core byte pin mismatch: " + label);
}

sealed record RootBytes(byte[] RunManifest, byte[] Project, byte[] ProjectAssets, byte[] TargetInputCapture, byte[] CscInputCapture, byte[] AnalyzerCrosswalk);
sealed class V2Case(byte[] observationBytes, JsonObject observation, RootBytes rootBytes,
    Dictionary<string, ReadOnlyMemory<byte>> retainedBytes, CSharpHlsNodeBuildEvidenceV2Pins pins)
{
    public byte[] ObservationBytes { get; set; } = observationBytes;
    public JsonObject Observation { get; set; } = observation;
    public RootBytes RootBytes { get; } = rootBytes;
    public Dictionary<string, ReadOnlyMemory<byte>> RetainedBytes { get; } = retainedBytes;
    public CSharpHlsNodeBuildEvidenceV2Pins Pins { get; set; } = pins;
    public void ObservationBytesRefresh() => ObservationBytes = JsonSerializer.SerializeToUtf8Bytes(Observation);
}
