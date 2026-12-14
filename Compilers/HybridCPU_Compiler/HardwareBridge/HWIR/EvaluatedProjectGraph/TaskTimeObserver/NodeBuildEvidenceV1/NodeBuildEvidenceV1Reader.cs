using System.Security.Cryptography;
using System.Text.Json;

namespace HybridCPU.HardwareBridge.NodeBuildEvidenceV1;

public sealed record ExpectedPins(string RunId, string NodeKey,
    string RunManifestSha256, int RunManifestByteLength,
    string ProjectSha256, int ProjectByteLength,
    string ProjectAssetsSha256, int ProjectAssetsByteLength,
    string TargetInputCaptureSha256, int TargetInputCaptureByteLength,
    string CscInputCaptureSha256, int CscInputCaptureByteLength,
    string ResponseSha256, int ResponseByteLength);

public sealed record DiagnosticResult(string Schema, string Qualification, string Admission,
    string RunId, string NodeKey, int PhaseCount, int CompileCount, int DefineCount,
    int ReferenceCount, int PackageAssetCount, int GlobalCount, int CompilerOptionCount,
    string Limitation);

/// <summary>Strict, bounded, read-only consumer. It cannot admit or upgrade evidence.</summary>
public static class NodeBuildEvidenceV1Reader
{
    public const string Contract = "circuitweave.csharp-hls-node-build-evidence/v1";
    private const int MaxDocumentBytes = 16 * 1024 * 1024;
    private const int MaxArtifactBytes = 64 * 1024 * 1024;
    private const int MaxRows = 100_000;
    private static readonly string[] RequiredPhases = ["ProjectEvaluated", "ResolveLockFileAnalyzers", "ResolveTargetingPackAssets", "BeforeCoreCompile", "CscInvocation"];

    public static bool TryRead(ReadOnlyMemory<byte> observationBytes, ReadOnlyMemory<byte> runManifestBytes,
        ReadOnlyMemory<byte> projectBytes, ReadOnlyMemory<byte> projectAssetsBytes,
        ReadOnlyMemory<byte> targetInputCaptureBytes, ReadOnlyMemory<byte> cscInputCaptureBytes,
        ReadOnlyMemory<byte> responseBytes, ExpectedPins pins,
        out DiagnosticResult? result, out string error)
    {
        result = null;
        try
        {
            if (observationBytes.Length is < 2 or > MaxDocumentBytes) throw new InvalidDataException("Invalid bounded observation size.");
            CheckPin(runManifestBytes.Span, pins.RunManifestSha256, pins.RunManifestByteLength, "run manifest");
            CheckPin(projectBytes.Span, pins.ProjectSha256, pins.ProjectByteLength, "project");
            CheckPin(projectAssetsBytes.Span, pins.ProjectAssetsSha256, pins.ProjectAssetsByteLength, "project assets");
            CheckPin(targetInputCaptureBytes.Span, pins.TargetInputCaptureSha256, pins.TargetInputCaptureByteLength, "target input capture");
            CheckPin(cscInputCaptureBytes.Span, pins.CscInputCaptureSha256, pins.CscInputCaptureByteLength, "Csc input capture");
            CheckPin(responseBytes.Span, pins.ResponseSha256, pins.ResponseByteLength, "Csc response");

            using JsonDocument document = JsonDocument.Parse(observationBytes, new JsonDocumentOptions { MaxDepth = 32, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            JsonElement root = document.RootElement;
            ExactObject(root, "schema", "qualification", "admission", "runId", "nodeKey", "captureBoundary", "runManifest", "project", "projectAssets", "targetInputCapture", "cscInputCapture", "phases", "finalCompilerInputs", "cscInvocation");
            Equal(Text(root, "schema", 128), Contract, "schema");
            Equal(Text(root, "qualification", 32), "DiagnosticOnly", "qualification");
            Equal(Text(root, "admission", 32), "NotAdmitted", "admission");
            Equal(Text(root, "runId", 128), pins.RunId, "runId");
            Equal(Text(root, "nodeKey", 256), pins.NodeKey, "nodeKey");
            Equal(Text(root, "captureBoundary", 64), "same-build-invocation", "captureBoundary");
            Artifact(root.GetProperty("runManifest"), pins.RunManifestSha256, pins.RunManifestByteLength, "run manifest");
            Artifact(root.GetProperty("project"), pins.ProjectSha256, pins.ProjectByteLength, "project");
            Artifact(root.GetProperty("projectAssets"), pins.ProjectAssetsSha256, pins.ProjectAssetsByteLength, "project assets");
            Artifact(root.GetProperty("targetInputCapture"), pins.TargetInputCaptureSha256, pins.TargetInputCaptureByteLength, "target input capture");
            Artifact(root.GetProperty("cscInputCapture"), pins.CscInputCaptureSha256, pins.CscInputCaptureByteLength, "Csc input capture");

            JsonElement phases = root.GetProperty("phases");
            if (phases.ValueKind != JsonValueKind.Array || phases.GetArrayLength() != RequiredPhases.Length) throw new InvalidDataException("Missing or extra build phases.");
            int priorSequence = 0, index = 0;
            string? firstResolver = null;
            foreach (JsonElement phase in phases.EnumerateArray())
            {
                ExactObject(phase, "name", "sequence", "status", "outputsComplete");
                string name = Text(phase, "name", 64);
                if (!RequiredPhases.Contains(name, StringComparer.Ordinal)) throw new InvalidDataException("Unknown build phase.");
                if (index == 0 && name != RequiredPhases[0] || index == 3 && name != RequiredPhases[3] || index == 4 && name != RequiredPhases[4]) throw new InvalidDataException("Build phases are missing or out of order.");
                if (index == 1) { if (name != RequiredPhases[1] && name != RequiredPhases[2]) throw new InvalidDataException("Resolver phase missing."); firstResolver = name; }
                if (index == 2 && (name == firstResolver || (name != RequiredPhases[1] && name != RequiredPhases[2]))) throw new InvalidDataException("Resolver phases are duplicated or out of order.");
                int sequence = Integer(phase, "sequence", 1, int.MaxValue);
                if (sequence <= priorSequence) throw new InvalidDataException("Build phase sequence is not strictly increasing.");
                priorSequence = sequence;
                Equal(Text(phase, "status", 16), "Success", "phase status");
                if (!Bool(phase, "outputsComplete")) throw new InvalidDataException("Build phase outputs are incomplete.");
                index++;
            }

            JsonElement inputs = root.GetProperty("finalCompilerInputs");
            ExactObject(inputs, "compile", "defines", "references", "packageAssets", "globals", "compilerOptions");
            int compile = Rows(inputs, "compile", true), defines = StringRows(inputs, "defines"), references = Rows(inputs, "references", true), assets = Rows(inputs, "packageAssets", false), globals = Map(inputs, "globals"), options = Map(inputs, "compilerOptions");
            if (compile == 0 || references == 0 || globals == 0 || options == 0) throw new InvalidDataException("Final compiler inputs are incomplete.");

            JsonElement csc = root.GetProperty("cscInvocation");
            ExactObject(csc, "nodeKey", "startSequence", "exitCode", "response");
            Equal(Text(csc, "nodeKey", 256), pins.NodeKey, "Csc nodeKey");
            if (Integer(csc, "startSequence", 1, int.MaxValue) <= priorSequence) throw new InvalidDataException("Csc invocation did not follow all build phases.");
            if (Integer(csc, "exitCode", 0, 0) != 0) throw new InvalidDataException("Csc did not succeed.");
            Artifact(csc.GetProperty("response"), pins.ResponseSha256, pins.ResponseByteLength, "Csc response");
            result = new(Contract, "DiagnosticOnly", "NotAdmitted", pins.RunId, pins.NodeKey, index, compile, defines, references, assets, globals, options,
                "DiagnosticOnly/NotAdmitted; FinalCompilerInputsNotCorrelatedToCscCapture; FinalCompilerInputRowBytesNotVerified. Structural fixture only: final input rows are not byte-verified or correlated with Csc captured inputs/response-derived argv, and Csc consumption is not proven. No provenance-completeness or release-readiness claim.");
            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or OverflowException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void CheckPin(ReadOnlySpan<byte> bytes, string sha, int length, string name)
    {
        if (length < 1 || length > MaxArtifactBytes || bytes.Length != length || !IsSha(sha) || !string.Equals(Sha(bytes), sha, StringComparison.Ordinal)) throw new InvalidDataException("Byte pin mismatch: " + name + ".");
    }
    private static void Artifact(JsonElement e, string sha, int length, string name) { ExactObject(e, "sha256", "byteLength"); Equal(Text(e, "sha256", 64), sha, name + " SHA-256"); Equal(Integer(e, "byteLength", 1, MaxArtifactBytes), length, name + " byte length"); }
    private static int Rows(JsonElement parent, string name, bool nonempty) { JsonElement rows = Get(parent, name); if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaxRows || (nonempty && rows.GetArrayLength() == 0)) throw new InvalidDataException("Invalid bounded rows: " + name + "."); foreach (JsonElement row in rows.EnumerateArray()) { ExactObject(row, "path", "sha256", "byteLength"); _ = Text(row, "path", 4096); if (!IsSha(Text(row, "sha256", 64))) throw new InvalidDataException("Invalid row digest."); _ = Integer(row, "byteLength", 1, MaxArtifactBytes); } return rows.GetArrayLength(); }
    private static int StringRows(JsonElement parent, string name) { JsonElement rows = Get(parent, name); if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaxRows) throw new InvalidDataException("Invalid bounded rows: " + name + "."); foreach (JsonElement row in rows.EnumerateArray()) if (row.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(row.GetString()) || row.GetString()!.Length > 4096) throw new InvalidDataException("Invalid string row: " + name + "."); return rows.GetArrayLength(); }
    private static int Map(JsonElement parent, string name) { JsonElement map = Get(parent, name); if (map.ValueKind != JsonValueKind.Object || map.EnumerateObject().Count() is 0 or > MaxRows) throw new InvalidDataException("Invalid bounded map: " + name + "."); var seen = new HashSet<string>(StringComparer.Ordinal); foreach (JsonProperty property in map.EnumerateObject()) { if (!seen.Add(property.Name)) throw new InvalidDataException("Duplicate map entry: " + name + "."); if (property.Name.Length is 0 or > 4096 || property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number)) throw new InvalidDataException("Invalid map entry: " + name + "."); } return map.EnumerateObject().Count(); }
    private static JsonElement Get(JsonElement parent, string name) => parent.TryGetProperty(name, out JsonElement value) ? value : throw new InvalidDataException("Missing property: " + name + ".");
    private static string Text(JsonElement parent, string name, int max) { JsonElement value = Get(parent, name); if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()) || value.GetString()!.Length > max) throw new InvalidDataException("Invalid text: " + name + "."); return value.GetString()!; }
    private static int Integer(JsonElement parent, string name, int min, int max) { JsonElement value = Get(parent, name); if (!value.TryGetInt32(out int parsed) || parsed < min || parsed > max) throw new InvalidDataException("Invalid integer: " + name + "."); return parsed; }
    private static bool Bool(JsonElement parent, string name) => Get(parent, name).ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new InvalidDataException("Invalid Boolean: " + name + ".") };
    private static void ExactObject(JsonElement element, params string[] names) { if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected object."); var allowed = new HashSet<string>(names, StringComparer.Ordinal); var seen = new HashSet<string>(StringComparer.Ordinal); foreach (JsonProperty p in element.EnumerateObject()) if (!allowed.Contains(p.Name) || !seen.Add(p.Name)) throw new InvalidDataException("Unknown or duplicate property: " + p.Name + "."); if (seen.Count != allowed.Count) throw new InvalidDataException("Missing required object property."); }
    private static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit) && value == value.ToLowerInvariant();
    private static void Equal<T>(T actual, T expected, string label) where T : notnull { if (!EqualityComparer<T>.Default.Equals(actual, expected)) throw new InvalidDataException("Mismatch: " + label + "."); }
}
