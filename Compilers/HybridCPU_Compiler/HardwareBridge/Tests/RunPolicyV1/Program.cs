using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

const string Schema = "circuitweave.csharp-hls-run-policy/v1";
const int MaxBytes = 64 * 1024;
const int MaxRows = 128;

static void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

static JsonDocument Parse(ReadOnlyMemory<byte> bytes)
{
    if (bytes.Length is < 2 or > MaxBytes) throw new PolicyRefusal(Refusal.Size);
    try { return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow }); }
    catch (JsonException) { throw new PolicyRefusal(Refusal.Json); }
}

static string String(JsonElement value, string name)
{
    if (!value.TryGetProperty(name, out JsonElement property) || property.ValueKind != JsonValueKind.String)
        throw new PolicyRefusal(Refusal.Shape);
    string text = property.GetString()!;
    if (text.Length is < 1 or > 256 || string.IsNullOrWhiteSpace(text) || !string.Equals(text, text.Trim(), StringComparison.Ordinal))
        throw new PolicyRefusal(Refusal.Shape);
    return text;
}

static void ExactFields(JsonElement root, params string[] expected)
{
    if (root.ValueKind != JsonValueKind.Object) throw new PolicyRefusal(Refusal.Shape);
    HashSet<string> allowed = new(expected, StringComparer.Ordinal);
    HashSet<string> seen = new(StringComparer.Ordinal);
    foreach (JsonProperty property in root.EnumerateObject())
        if (!allowed.Contains(property.Name) || !seen.Add(property.Name)) throw new PolicyRefusal(Refusal.Shape);
    if (!seen.SetEquals(allowed)) throw new PolicyRefusal(Refusal.Shape);
}

static PolicySession ReadSession(ReadOnlyMemory<byte> bytes, string? expectedMode = null)
{
    try { return ReadSessionCore(bytes, expectedMode); }
    catch (PolicyRefusal refusal) when (refusal.Code is Refusal.Size or Refusal.Json or Refusal.Shape or Refusal.Version)
    { throw new PolicyRefusal(Refusal.InvalidSessionEnvelope); }
}

static PolicySession ReadSessionCore(ReadOnlyMemory<byte> bytes, string? expectedMode)
{
    using JsonDocument document = Parse(bytes);
    JsonElement root = document.RootElement;
    ExactFields(root, "schemaVersion", "runId", "requestedMode", "snapshotSha256", "producerId", "semanticProfile");
    if (String(root, "schemaVersion") != Schema) throw new PolicyRefusal(Refusal.Version);
    string runId = String(root, "runId");
    string requestedMode = String(root, "requestedMode");
    string snapshotSha = String(root, "snapshotSha256");
    string producerId = String(root, "producerId");
    string profile = String(root, "semanticProfile");
    if (requestedMode is not ("Prototype" or "Engineering" or "Qualification"))
        throw new PolicyRefusal(Refusal.InvalidSessionEnvelope);
    if (expectedMode is not null && requestedMode != expectedMode) throw new PolicyRefusal(Refusal.SessionModeMismatch);
    if (snapshotSha.Length != 64 || snapshotSha.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
        throw new PolicyRefusal(Refusal.Shape);
    return new PolicySession(runId, requestedMode, snapshotSha, producerId, profile);
}

static PolicyCheck[] ReadRows(JsonElement root, string propertyName, string[] fields, string[] allowedValues,
    string valueName, string effectiveMode)
{
    if (!root.TryGetProperty(propertyName, out JsonElement rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaxRows)
        throw new PolicyRefusal(Refusal.Shape);
    HashSet<string> ids = new(StringComparer.Ordinal);
    List<PolicyCheck> checks = [];
    foreach (JsonElement row in rows.EnumerateArray())
    {
        ExactFields(row, fields);
        string id = String(row, "id");
        string value = String(row, valueName);
        if (!ids.Add(id) || !allowedValues.Contains(value, StringComparer.Ordinal))
            throw new PolicyRefusal(Refusal.Shape);
        if (propertyName == "checks")
        {
            string reason = String(row, "reason");
            if (!new[] { "RequiredInput", "Semantic", "Integrity", "Schema", "Isolation", "Provenance", "Qualification" }
                    .Contains(reason, StringComparer.Ordinal) ||
                value == "Warning" &&
                (reason is not ("Provenance" or "Qualification") || effectiveMode == "Qualification"))
                throw new PolicyRefusal(Refusal.Shape);
            checks.Add(new PolicyCheck(id, reason, value));
        }
    }
    return checks.ToArray();
}

static PolicyResult ReadResult(ReadOnlyMemory<byte> bytes, PolicySession expected)
{
    try { return ReadResultCore(bytes, expected); }
    catch (PolicyRefusal refusal) when (refusal.Code is Refusal.Size or Refusal.Json or Refusal.Shape or Refusal.Version)
    { throw new PolicyRefusal(Refusal.InvalidResultEnvelope); }
}

static PolicyResult ReadResultCore(ReadOnlyMemory<byte> bytes, PolicySession expected)
{
    using JsonDocument document = Parse(bytes);
    JsonElement root = document.RootElement;
    ExactFields(root, "schemaVersion", "runId", "requestedMode", "effectiveMode", "snapshotSha256", "producerId", "semanticProfile", "disposition", "checks", "stageResults");
    if (String(root, "schemaVersion") != Schema) throw new PolicyRefusal(Refusal.Version);
    if (String(root, "runId") != expected.RunId || String(root, "requestedMode") != expected.RequestedMode ||
        String(root, "snapshotSha256") != expected.SnapshotSha256 || String(root, "producerId") != expected.ProducerId ||
        String(root, "semanticProfile") != expected.SemanticProfile)
        throw new PolicyRefusal(Refusal.ResultSessionMismatch);
    string requestedMode = String(root, "requestedMode");
    string effectiveMode = String(root, "effectiveMode");
    if (effectiveMode != expected.RequestedMode) throw new PolicyRefusal(Refusal.EffectiveModeMismatch);
    string disposition = String(root, "disposition");
    if (disposition != "CandidateOnly") throw new PolicyRefusal(Refusal.AdmissionPromotion);
    PolicyCheck[] checks = ReadRows(root, "checks", ["id", "reason", "outcome"], ["Passed", "Warning", "Refused", "NotRun"], "outcome", effectiveMode);
    ReadRows(root, "stageResults", ["id", "outcome"], ["NotRun", "Passed", "Refused", "Failed", "Cancelled", "Timeout"], "outcome", expected.RequestedMode);
    return new PolicyResult(expected, requestedMode, effectiveMode, disposition, checks);
}

string fixtureRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures");
byte[] sessionBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "csharp-hls-run-policy-v1-session-prototype.json"));
byte[] resultBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "csharp-hls-run-policy-v1-result-prototype.json"));
byte[] engineeringSessionBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "csharp-hls-run-policy-v1-session-engineering.json"));
byte[] engineeringResultBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "csharp-hls-run-policy-v1-result-engineering.json"));
byte[] qualificationSessionBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "csharp-hls-run-policy-v1-session-qualification.json"));
byte[] qualificationResultBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "csharp-hls-run-policy-v1-result-qualification.json"));
Check(Sha256(sessionBytes) == "d18a92dffef149c9d9ded9d57abf98c4f1ad7719d387cb6f6a2e05556e30e840", "Session fixture bytes changed; update the shared fixture only by reviewed contract change.");
Check(Sha256(resultBytes) == "8a5ae75e6b6561d8190b96cce980078e4154e76b2e6b98f45533816ac62f3932", "Result fixture bytes changed; update the shared fixture only by reviewed contract change.");
Check(Sha256(engineeringSessionBytes) == "ff10abccc6d3d21cacd507382fb77fc22d99a4331808a0bac49d92dc62942998", "Engineering session fixture bytes changed; update only by reviewed shared contract change.");
Check(Sha256(engineeringResultBytes) == "babbb5775403d4f1cd9b37ae3e0b4c0f9305d6cb243fc9b0e644e30f27c4015c", "Engineering result fixture bytes changed; update only by reviewed shared contract change.");
Check(Sha256(qualificationSessionBytes) == "9ee59db3305d6640c89e4e4ec75f48337bd3a5fb95fbe719e13bc0e32f7cc9ec", "Qualification session fixture bytes changed; update only by reviewed shared contract change.");
Check(Sha256(qualificationResultBytes) == "c7805a69ad3a3b2dd3511ed420628467ecb3e03198c83d3225e37e8dff063a0e", "Qualification result fixture bytes changed; update only by reviewed shared contract change.");
PolicySession session = ReadSession(sessionBytes, "Prototype");
PolicyResult result = ReadResult(resultBytes, session);
Check(result.RequestedMode == "Prototype" && result.EffectiveMode == "Prototype" &&
      result.Session.RequestedMode == result.RequestedMode && result.Disposition == "CandidateOnly",
    "Prototype requested/effective mode or candidate disposition changed.");

var sharedRefusalVectors = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["result-snapshot-mismatch.json"] = "814df7033c354a75bab062d1bfaa2cdb324795762cd513686588ef872232463c",
    ["result-producer-mismatch.json"] = "31133095b08f81796912b8273743c3b847839670defe477b6ef9dbc65207e1e7",
    ["result-effective-mode-mismatch.json"] = "106f7eb637357a5e7d4ed82983b0de11c0b9fb84d56925f165095d51c1f720dd",
    ["result-unknown-version.json"] = "f80b50c95b46d22f921040c3cc81b3abcf17483810acbbba1353ff16c270c90c",
    ["result-duplicate-member.json"] = "6a15c358bdbb68c179e40818a4a79454161384f0abc4a65774827a258785c422",
    ["result-status-promotion.json"] = "71cbcc853aca9927cc15a3890d832d9ba5c57068e7c7cd3956c6b75b1c3aad17",
    ["result-unknown-field.json"] = "47696a2be1173664d83383de8b3f6a13be403f9545c1d029dac1ee9df6c5727a"
};
var sharedResultRefusalCategories = new Dictionary<string, Refusal>(StringComparer.Ordinal)
{
    ["result-snapshot-mismatch.json"] = Refusal.ResultSessionMismatch,
    ["result-producer-mismatch.json"] = Refusal.ResultSessionMismatch,
    ["result-effective-mode-mismatch.json"] = Refusal.EffectiveModeMismatch,
    ["result-unknown-version.json"] = Refusal.InvalidResultEnvelope,
    ["result-duplicate-member.json"] = Refusal.InvalidResultEnvelope,
    ["result-status-promotion.json"] = Refusal.AdmissionPromotion,
    ["result-unknown-field.json"] = Refusal.InvalidResultEnvelope
};
string refusalVectorRoot = Path.Combine(fixtureRoot, "compat-negative");
foreach ((string fileName, string expectedSha) in sharedRefusalVectors)
{
    byte[] vector = File.ReadAllBytes(Path.Combine(refusalVectorRoot, fileName));
    Check(Sha256(vector) == expectedSha, $"Shared refusal vector bytes changed: {fileName}");
    Expect(sharedResultRefusalCategories[fileName], () => ReadResult(vector, session));
}

var sharedSessionRefusalVectors = new Dictionary<string, (int Length, string Sha256)>(StringComparer.Ordinal)
{
    ["session-unknown-version.json"] = (277, "858264875946a6894dfa308d847ae6ab81973dfb57e6bebd6f7410017343b477"),
    ["session-duplicate-run-id.json"] = (302, "2be3f3d600f69f7b1f1ff8458ab8c4e531d915a345a8ebb634f8e932c6d26e07"),
    ["session-unknown-field.json"] = (292, "9288c51f020bd4968581eb7cae87107c675a5ffe6cfd0e236cfc7530a243ab3b"),
    ["session-mode-mismatch.json"] = (277, "6bd468be3cdb9c7436a26057cd6e73f0214657459b68b74f6e88ab8c4ee87509"),
    ["session-malformed-snapshot-digest.json"] = (275, "0293e517f95c2ac78c2079839145c4e8528a72e66e544868024794e0ac1f1394")
};
var sharedSessionRefusalCategories = new Dictionary<string, Refusal>(StringComparer.Ordinal)
{
    ["session-unknown-version.json"] = Refusal.InvalidSessionEnvelope,
    ["session-duplicate-run-id.json"] = Refusal.InvalidSessionEnvelope,
    ["session-unknown-field.json"] = Refusal.InvalidSessionEnvelope,
    ["session-mode-mismatch.json"] = Refusal.SessionModeMismatch,
    ["session-malformed-snapshot-digest.json"] = Refusal.InvalidSessionEnvelope
};
foreach ((string fileName, (int expectedLength, string expectedSha)) in sharedSessionRefusalVectors)
{
    byte[] vector = File.ReadAllBytes(Path.Combine(refusalVectorRoot, fileName));
    Check(vector.Length == expectedLength && Sha256(vector) == expectedSha,
        $"Shared session refusal vector bytes changed: {fileName}");
    Expect(sharedSessionRefusalCategories[fileName], () => ReadSession(vector, "Prototype"));
}

Expect(Refusal.InvalidSessionEnvelope, () => ReadSession(Replace(sessionBytes, "circuitweave.csharp-hls-run-policy/v1", "circuitweave.csharp-hls-run-policy/v2")));
Expect(Refusal.SessionModeMismatch, () => ReadSession(sessionBytes, "Engineering"));
Expect(Refusal.EffectiveModeMismatch, () => ReadResult(Replace(resultBytes, "\"effectiveMode\":\"Prototype\"", "\"effectiveMode\":\"Engineering\""), session));
Expect(Refusal.ResultSessionMismatch, () => ReadResult(Replace(resultBytes, "policy-smoke-run", "another-run"), session));
Expect(Refusal.AdmissionPromotion, () => ReadResult(Replace(resultBytes, "CandidateOnly", "Verified"), session));
Expect(Refusal.InvalidSessionEnvelope, () => ReadSession(Replace(sessionBytes, "\"producerId\":\"policy-smoke-producer\"", "\"producerId\":\" \"")));
Expect(Refusal.InvalidSessionEnvelope, () => ReadSession(Replace(sessionBytes, "policy-smoke-producer", " policy-smoke-producer")));
Expect(Refusal.InvalidSessionEnvelope, () => ReadSession(Replace(sessionBytes, "policy-smoke-producer", new string('p', 257))));
_ = ReadSession(Replace(sessionBytes, "policy-smoke-producer", new string('p', 256)));
Expect(Refusal.InvalidResultEnvelope, () => ReadResult(Replace(resultBytes, "\"reason\":\"Provenance\"", "\"reason\":\"Semantic\""), session));
Expect(Refusal.InvalidResultEnvelope, () => ReadResult(ExpandRows(resultBytes, "checks", MaxRows + 1), session));
Expect(Refusal.InvalidResultEnvelope, () => ReadResult(ExpandRows(resultBytes, "stageResults", MaxRows + 1), session));
PolicySession qualificationSession = ReadSession(qualificationSessionBytes, "Qualification");
PolicyResult qualificationResult = ReadResult(qualificationResultBytes, qualificationSession);
Check(qualificationResult.RequestedMode == "Qualification" && qualificationResult.EffectiveMode == "Qualification" &&
      qualificationResult.Disposition == "CandidateOnly" && qualificationResult.Checks.Length == 1 &&
      qualificationResult.Checks[0] == new PolicyCheck("qualification-basis", "Qualification", "Refused"),
    "Qualification Refused check must preserve explicit modes and CandidateOnly disposition.");
Expect(Refusal.InvalidResultEnvelope, () => ReadResult(Replace(qualificationResultBytes, "\"outcome\":\"Refused\"", "\"outcome\":\"Warning\""), qualificationSession));

PolicySession engineeringSession = ReadSession(engineeringSessionBytes, "Engineering");
PolicyResult engineeringResult = ReadResult(engineeringResultBytes, engineeringSession);
Check(engineeringResult.RequestedMode == "Engineering" && engineeringResult.EffectiveMode == "Engineering" &&
      engineeringResult.Disposition == "CandidateOnly" && engineeringResult.Checks.Length == 1 &&
      engineeringResult.Checks[0] == new PolicyCheck("independent-provenance", "Provenance", "Warning"),
    "Engineering Provenance Warning must be accepted without promoting CandidateOnly disposition.");

// The policy-v1 reader must not reinterpret a legacy strict request as a policy
// session. Production CWHLS2010/CWHLS1017 routing remains owned by Core and is not
// executed or changed by this standalone HardwareBridge reader probe.
byte[] legacyStrictRequest = Encoding.UTF8.GetBytes("{\"schemaVersion\":\"circuitweave.csharp-hls-request/v17\"}");
Expect(Refusal.InvalidSessionEnvelope, () => ReadSession(legacyStrictRequest));
_ = ReadResult(ExpandRows(resultBytes, "checks", MaxRows), session);
_ = ReadResult(ExpandRows(resultBytes, "stageResults", MaxRows), session);
byte[] exactLimit = new byte[MaxBytes];
sessionBytes.CopyTo(exactLimit, 0);
exactLimit.AsSpan(sessionBytes.Length).Fill((byte)' ');
_ = ReadSession(exactLimit, "Prototype");
Expect(Refusal.InvalidSessionEnvelope, () => ReadSession(new byte[MaxBytes + 1]));
byte[] exactResultLimit = new byte[MaxBytes];
resultBytes.CopyTo(exactResultLimit, 0);
exactResultLimit.AsSpan(resultBytes.Length).Fill((byte)' ');
_ = ReadResult(exactResultLimit, session);
byte[] oversizedResult = new byte[MaxBytes + 1];
resultBytes.CopyTo(oversizedResult, 0);
oversizedResult.AsSpan(resultBytes.Length).Fill((byte)' ');
Expect(Refusal.InvalidResultEnvelope, () => ReadResult(oversizedResult, session));
Expect(Refusal.InvalidSessionEnvelope, () => ReadSession(Encoding.UTF8.GetBytes("{\"a\":{\"b\":{\"c\":{\"d\":{\"e\":{\"f\":{\"g\":{\"h\":{}}}}}}}}}")));

string boundaryVectorRoot = Path.Combine(fixtureRoot, "compat-boundary");
(string FileName, int ExpectedLength, string Sha256, bool ShouldAccept)[] sessionBoundaryVectors =
[
    ("session-minus-one.json", 65_535, "5b80ab3afb21c658bf2e887ad4e8a47982fcd414caa2c06c54899dec277943c5", true),
    ("session-limit.json", 65_536, "98b3e95f55c5b0386bdf4e36c8b1679f829168f042ce9398cef363a239599836", true),
    ("session-plus-one.json", 65_537, "e561a13ba174dc57edd2605b697f48ca5bc74b3852307a10d4fe8862e673eaa8", false)
];
foreach ((string fileName, int expectedLength, string expectedSha, bool shouldAccept) in sessionBoundaryVectors)
{
    byte[] vector = File.ReadAllBytes(Path.Combine(boundaryVectorRoot, fileName));
    Check(vector.Length == expectedLength && Sha256(vector) == expectedSha,
        $"Shared session boundary vector bytes changed: {fileName}");
    if (shouldAccept)
        Check(ReadSession(vector, "Prototype") == session,
            $"Shared session boundary vector must be accepted: {fileName}");
    else
        Expect(Refusal.InvalidSessionEnvelope, () => ReadSession(vector, "Prototype"));
}
(string FileName, int ExpectedLength, string Sha256, bool ShouldAccept)[] resultBoundaryVectors =
[
    ("result-minus-one.json", 65_535, "1a95329fa47e1c942fb5c567db5cba6809e20f808c2a6a2ae0b79f0f3abaffe5", true),
    ("result-limit.json", 65_536, "84a9b9b4f337abd28612e7f10016bfbda5c4ba169b13100e89762053b189af9f", true),
    ("result-plus-one.json", 65_537, "3f9a68d71c35b890c1eedc53be7f14a1dce9b941c20069f6ae7177800a32d2c6", false)
];
foreach ((string fileName, int expectedLength, string expectedSha, bool shouldAccept) in resultBoundaryVectors)
{
    byte[] vector = File.ReadAllBytes(Path.Combine(boundaryVectorRoot, fileName));
    Check(vector.Length == expectedLength && Sha256(vector) == expectedSha,
        $"Shared result boundary vector bytes changed: {fileName}");
    if (shouldAccept)
        Check(ReadResult(vector, session).Disposition == "CandidateOnly",
            $"Shared result boundary vector must be accepted: {fileName}");
    else
        Expect(Refusal.InvalidResultEnvelope, () => ReadResult(vector, session));
}

Console.WriteLine("HardwareBridge run-policy v1 shared fixtures PASS: Prototype/Engineering/Qualification requested/effective mode binding; seven result and five session byte-pinned refusal vectors match Core refusal categories; six shared size-boundary vectors; Engineering Provenance Warning and Qualification Refused preserve CandidateOnly; Qualification Warning and legacy strict-request reinterpretation refused. Reader-only; no mode resolution, admission, production legacy execution, or tool execution.");

static byte[] Replace(byte[] bytes, string oldValue, string newValue) =>
    Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace(oldValue, newValue, StringComparison.Ordinal));

static byte[] ExpandRows(byte[] bytes, string propertyName, int count)
{
    JsonObject result = JsonNode.Parse(bytes)!.AsObject();
    JsonArray rows = result[propertyName]!.AsArray();
    JsonObject first = rows[0]!.AsObject();
    while (rows.Count < count)
    {
        JsonObject row = first.DeepClone().AsObject();
        row["id"] = "row-" + rows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        rows.Add(row);
    }
    return JsonSerializer.SerializeToUtf8Bytes(result);
}

static void Expect(Refusal expected, Action action)
{
    try { action(); }
    catch (PolicyRefusal refusal) when (refusal.Code == expected) { return; }
    throw new InvalidOperationException("Expected typed refusal " + expected + ".");
}

enum Refusal { Size, Json, Shape, Version,
    InvalidSessionEnvelope, SessionModeMismatch, InvalidResultEnvelope, ResultSessionMismatch,
    EffectiveModeMismatch, AdmissionPromotion }
sealed class PolicyRefusal(Refusal code) : Exception { public Refusal Code { get; } = code; }
sealed record PolicySession(string RunId, string RequestedMode, string SnapshotSha256, string ProducerId, string SemanticProfile);
sealed record PolicyCheck(string Id, string Reason, string Outcome);
sealed record PolicyResult(PolicySession Session, string RequestedMode, string EffectiveMode,
    string Disposition, PolicyCheck[] Checks);
