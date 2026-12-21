using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Diagnostic evidence for one validated project instance.</summary>
internal sealed record CoreHlsExactEvaluationV2(string Schema, string BuildRunId,
    string ProjectInstanceId, string SdkImportManifestSha256, string ClosureStatus,
    IReadOnlyList<ExactEvaluationImportV2> Imports, IReadOnlyList<JsonElement> Packages,
    IReadOnlyList<ExactEvaluationItemV2> Items, IReadOnlyList<JsonElement> UpdateEffects,
    IReadOnlyList<string> EvidenceGaps)
{
    private const int MaxIndexBytes = 1024 * 1024;
    private const int MaxRows = 65_536;
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static byte[] Encode(JsonElement graph, JsonElement closure, CancellationToken token)
    {
        // The caller has validated the full graph and its file inventory.
        string project = Text(graph, "root");
        JsonElement instance = FindRoot(graph.GetProperty("nodes"), "project");
        JsonElement proof = FindRoot(closure.GetProperty("nodes"), "path");
        Dictionary<string, string> inventory = new(StringComparer.Ordinal);
        foreach (JsonElement file in closure.GetProperty("files").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (!inventory.TryAdd(Text(file, "path"), Text(file, "sha256")))
                throw new InvalidDataException("Duplicate exact evaluation input path.");
        }

        JsonElement FindRoot(JsonElement nodes, string field)
        {
            JsonElement? root = null;
            foreach (JsonElement node in nodes.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (Text(node, field) != project) continue;
                if (root is not null) throw new InvalidDataException("Ambiguous exact evaluation root.");
                root = node;
            }
            return root ?? throw new InvalidDataException("Missing exact evaluation root.");
        }
        List<ExactEvaluationImportV2> imports = new List<ExactEvaluationImportV2>();
        List<ExactEvaluationItemV2> items = new List<ExactEvaluationItemV2>();
        List<JsonElement> packages = [];
        List<JsonElement> effects = [];
        int remaining = MaxIndexBytes;
        int rows = 0;

        string Bounded(string value)
        {
            if (value.Length > 4096)
                throw new InvalidDataException("Exact evaluation text exceeds the index budget.");
            return value;
        }

        void AddRow<T>(List<T> rowsOfKind, T row)
        {
            token.ThrowIfCancellationRequested();
            if (++rows > MaxRows || (remaining -= JsonSerializer.SerializeToUtf8Bytes(row, Wire).Length + 1) < 0)
                throw new InvalidDataException("Exact evaluation index exceeds the row or byte budget.");
            rowsOfKind.Add(row);
        }

        foreach (JsonElement import in proof.GetProperty("imports").EnumerateArray())
        {
            string path = Bounded(Text(import, "path"));
            string role = string.IsNullOrEmpty(import.GetProperty("sdk").GetString()) ? "EvaluatedImport" : "SdkImport";
            if (!inventory.TryGetValue(path, out string? digest))
                throw new InvalidDataException("Exact evaluation import is missing from the pinned inventory.");
            AddRow(imports, new(import.GetProperty("order").GetInt32(), path, digest, role));
        }
        foreach (JsonElement item in proof.GetProperty("items").EnumerateArray())
        {
            AddRow(items, new(Bounded(Text(item, "kind")), Bounded(Text(item, "include")),
                Bounded(Text(item, "definingProject")), item.GetProperty("order").GetInt32()));
        }

        List<string> gaps = [];
        foreach (JsonElement gap in closure.GetProperty("remainingEvidence").EnumerateArray())
            AddRow(gaps, Bounded(gap.GetString() ?? throw new InvalidDataException("Missing evidence gap.")));
        bool observed = proof.TryGetProperty("observations", out JsonElement observations);
        if (observed)
        {
            void CopyRows(string name, List<JsonElement> destination)
            {
                foreach (JsonElement row in observations.GetProperty(name).EnumerateArray())
                {
                    foreach (JsonProperty property in row.EnumerateObject())
                        if (property.Value.ValueKind == JsonValueKind.String)
                            Bounded(property.Value.GetString()!);
                    AddRow(destination, row);
                }
            }
            CopyRows("packages", packages);
            CopyRows("updateEffects", effects);
            AddRow(gaps, "instrumented-evaluation-requires-independent-verification");
        }
        else
        {
            AddRow(gaps, "ordered-update-effects-not-fully-observed");
            AddRow(gaps, "removed-items-not-observed");
            if (proof.GetProperty("packages").GetArrayLength() > 0) AddRow(gaps, "package-content-sha256-unavailable");
        }

        CoreHlsExactEvaluationV2 index = new CoreHlsExactEvaluationV2(
            observed ? "hardwarebridge.exact-evaluation/v3" : "hardwarebridge.exact-evaluation/v2", Text(graph, "buildRunId"),
            Bounded(Text(instance, "id")), Text(closure, "manifestSha256"), "Incomplete", imports, packages, items, effects, gaps);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(index, Wire);
        if (bytes.Length > MaxIndexBytes)
            throw new InvalidDataException("Exact evaluation index exceeds limit.");
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    private static string Text(JsonElement element, string property) =>
        element.GetProperty(property).GetString() ?? throw new InvalidDataException("Missing evaluation text.");
}

internal sealed record ExactEvaluationImportV2(int Order, string Path, string Sha256, string Role);
internal sealed record ExactEvaluationItemV2(string Kind, string Include, string Origin, int Order);
