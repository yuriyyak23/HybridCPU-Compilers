using System.Security.Cryptography;
using System.Text.Json;

namespace CscAnalyzerCrosswalkV2;

public sealed record ExpectedPins(string RunId, string RunManifestSha256, string ProjectNodeId,
    string ProjectCaptureSha256, string CscInputCaptureSha256, string CscArgvSha256,
    string LaunchObservationSha256);

public sealed record ExpectedAnalyzer(string Path, long ByteLength, string Sha256);

public sealed record CrosswalkResult(string Qualification, string Admission,
    string CscAnalyzerRowsCoverage, string EvaluatedProjectAnalyzerCoverage,
    string DependencyClosure, int AnalyzerCount);

/// <summary>Structural reader only; role assertions and runtime dependencies are not established.</summary>
public static class CrosswalkV2Reader
{
    private const string Schema = "circuitweave.csharp-hls-csc-analyzer-crosswalk/v2";
    private const int MaxDocumentBytes = 256 * 1024;
    private const int MaxRows = 256;
    private static readonly string[] RootProperties = [
        "schema", "qualification", "admission", "pins", "cscAnalyzerRowsCoverage",
        "evaluatedProjectAnalyzerCoverage", "dependencyClosure", "analyzers"];
    private static readonly string[] PinProperties = [
        "runId", "runManifestSha256", "projectNodeId", "projectCaptureSha256",
        "cscInputCaptureSha256", "cscArgvSha256", "launchObservationSha256"];
    private static readonly string[] RowProperties = ["ordinal", "path", "byteLength", "sha256", "role"];

    public static bool TryRead(ReadOnlySpan<byte> document, string expectedDocumentSha256,
        ExpectedPins expectedPins, IReadOnlyList<ExpectedAnalyzer> expectedAnalyzers,
        out CrosswalkResult? result, out string error)
    {
        result = null;
        error = string.Empty;
        if (document.Length is < 2 or > MaxDocumentBytes)
            return Refuse("Document length is outside 2..256 KiB.", out result, out error);
        if (!IsSha(expectedDocumentSha256) || !FixedSha(Sha(document), expectedDocumentSha256))
            return Refuse("Document SHA-256 does not match the external pin.", out result, out error);
        if (!PinsValid(expectedPins) || expectedAnalyzers is null || expectedAnalyzers.Count is < 1 or > MaxRows)
            return Refuse("External pins or expected analyzer rows are invalid.", out result, out error);

        try
        {
            using JsonDocument json = JsonDocument.Parse(document.ToArray(), new JsonDocumentOptions
            {
                MaxDepth = 16, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow
            });
            JsonElement root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !ExactProperties(root, RootProperties))
                return Refuse("Root properties are missing, duplicated, unknown, or not an object.", out result, out error);
            if (String(root, "schema") != Schema || String(root, "qualification") != "DiagnosticOnly" ||
                String(root, "admission") != "NotAdmitted" || String(root, "dependencyClosure") != "NotEstablished")
                return Refuse("Schema, qualification, admission, or dependency status differs from the fixed diagnostic values.", out result, out error);

            JsonElement pins = root.GetProperty("pins");
            if (pins.ValueKind != JsonValueKind.Object || !ExactProperties(pins, PinProperties) ||
                ReadPins(pins) != expectedPins)
                return Refuse("Nested pins are malformed or differ from the external pins.", out result, out error);
            string cscCoverage = String(root, "cscAnalyzerRowsCoverage");
            string projectCoverage = String(root, "evaluatedProjectAnalyzerCoverage");
            if (cscCoverage != "Complete" || projectCoverage is not ("Complete" or "Incomplete"))
                return Refuse("Coverage fields are invalid or omit the complete Csc row list.", out result, out error);

            JsonElement rows = root.GetProperty("analyzers");
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != expectedAnalyzers.Count)
                return Refuse("Analyzer row count differs from the external Csc inventory.", out result, out error);
            HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
            int ordinal = 0;
            foreach (JsonElement row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || !ExactProperties(row, RowProperties))
                    return Refuse("Analyzer row has missing, duplicated, unknown, or invalid properties.", out result, out error);
                int rowOrdinal = Int32(row, "ordinal");
                string path = String(row, "path");
                long length = Int64(row, "byteLength");
                string sha = String(row, "sha256");
                string role = String(row, "role");
                if (rowOrdinal != ordinal || length < 1 || !SafeRelativePath(path) || !IsSha(sha) ||
                    role is not ("DiagnosticAnalyzer" or "SourceGenerator" or "GeneratorSupportDependency") || !paths.Add(path))
                    return Refuse("Analyzer ordinal, path, length, digest, role, or uniqueness is invalid.", out result, out error);

                ExpectedAnalyzer expected = expectedAnalyzers[ordinal];
                if (expected is null || !SafeRelativePath(expected.Path) || expected.ByteLength < 1 || !IsSha(expected.Sha256) ||
                    path != expected.Path || length != expected.ByteLength || !FixedSha(sha, expected.Sha256))
                    return Refuse("Analyzer row differs from the externally pinned ordered Csc input rows.", out result, out error);
                ordinal++;
            }

            result = new("DiagnosticOnly", "NotAdmitted", cscCoverage, projectCoverage, "NotEstablished", ordinal);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
            FormatException or OverflowException or KeyNotFoundException)
        {
            return Refuse("Malformed crosswalk JSON or field value: " + exception.GetType().Name + ".", out result, out error);
        }
    }

    private static ExpectedPins ReadPins(JsonElement element) => new(
        String(element, "runId"), String(element, "runManifestSha256"), String(element, "projectNodeId"),
        String(element, "projectCaptureSha256"), String(element, "cscInputCaptureSha256"),
        String(element, "cscArgvSha256"), String(element, "launchObservationSha256"));

    private static bool PinsValid(ExpectedPins? pins) => pins is not null &&
        !string.IsNullOrWhiteSpace(pins.RunId) && pins.RunId.Length <= 128 &&
        !string.IsNullOrWhiteSpace(pins.ProjectNodeId) && pins.ProjectNodeId.Length <= 1024 &&
        IsSha(pins.RunManifestSha256) && IsSha(pins.ProjectCaptureSha256) && IsSha(pins.CscInputCaptureSha256) &&
        IsSha(pins.CscArgvSha256) && IsSha(pins.LaunchObservationSha256);

    private static bool ExactProperties(JsonElement element, IReadOnlyCollection<string> expected)
    {
        HashSet<string> allowed = new(expected, StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name)) return false;
        return seen.Count == allowed.Count;
    }

    private static string String(JsonElement element, string property) =>
        element.GetProperty(property).ValueKind == JsonValueKind.String
            ? element.GetProperty(property).GetString() ?? throw new JsonException()
            : throw new JsonException();
    private static int Int32(JsonElement element, string property) =>
        element.GetProperty(property).TryGetInt32(out int value) ? value : throw new JsonException();
    private static long Int64(JsonElement element, string property) =>
        element.GetProperty(property).TryGetInt64(out long value) ? value : throw new JsonException();
    private static bool SafeRelativePath(string? path) => !string.IsNullOrWhiteSpace(path) && path.Length <= 4096 &&
        !Path.IsPathRooted(path) && path.Split(['/', '\\']).All(part => part.Length > 0 && part is not ("." or ".."));
    private static bool IsSha(string? value) => value is { Length: 64 } &&
        value.All(char.IsAsciiHexDigit) && value == value.ToLowerInvariant();
    private static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool FixedSha(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));
    private static bool Refuse(string message, out CrosswalkResult? result, out string error)
    {
        result = null;
        error = message;
        return false;
    }
}
