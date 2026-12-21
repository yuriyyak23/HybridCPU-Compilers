using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Diagnostic evidence for one validated project instance.</summary>
internal sealed record CoreHlsExactEvaluationV2(string Schema, string BuildRunId,
    string ProjectInstanceId, string SdkImportManifestSha256, string ClosureStatus,
    IReadOnlyList<ExactEvaluationImportV2> Imports, IReadOnlyList<ExactEvaluationPackageV2> Packages,
    IReadOnlyList<ExactEvaluationItemV2> Items, IReadOnlyList<ExactEvaluationUpdateEffectV2> UpdateEffects,
    IReadOnlyList<string> EvidenceGaps)
{
    private const int MaxIndexBytes = 1024 * 1024;
    private const int MaxRows = 65_536;
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static byte[] Encode(JsonElement graph, JsonElement closure, CancellationToken token)
    {
        // The caller has validated the full graph and its file inventory.
        string project = Text(graph, "root");
        JsonElement instance = graph.GetProperty("nodes").EnumerateArray().Single(node => Text(node, "project") == project);
        JsonElement proof = closure.GetProperty("nodes").EnumerateArray().Single(node => Text(node, "path") == project);
        Dictionary<string, string> inventory = closure.GetProperty("files").EnumerateArray()
            .ToDictionary(file => Text(file, "path"), file => Text(file, "sha256"), StringComparer.Ordinal);
        List<ExactEvaluationImportV2> imports = new List<ExactEvaluationImportV2>();
        List<ExactEvaluationItemV2> items = new List<ExactEvaluationItemV2>();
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
            AddRow(imports, new(import.GetProperty("order").GetInt32(), path, inventory[path], role));
        }
        foreach (JsonElement item in proof.GetProperty("items").EnumerateArray())
        {
            AddRow(items, new(Bounded(Text(item, "kind")), Bounded(Text(item, "include")),
                Bounded(Text(item, "definingProject")), item.GetProperty("order").GetInt32()));
        }

        List<string> gaps = closure.GetProperty("remainingEvidence").EnumerateArray()
            .Select(gap => Bounded(gap.GetString()!)).ToList();
        gaps.Add("ordered-update-effects-not-fully-observed");
        gaps.Add("removed-items-not-observed");
        // The restored graph records package SHA-512. The v2 content field needs SHA-256 of exact package bytes.
        if (proof.GetProperty("packages").GetArrayLength() > 0) gaps.Add("package-content-sha256-unavailable");

        CoreHlsExactEvaluationV2 index = new CoreHlsExactEvaluationV2("hardwarebridge.exact-evaluation/v2", Text(graph, "buildRunId"),
            Bounded(Text(instance, "id")), Text(closure, "manifestSha256"), "Incomplete", imports, [], items, [], gaps);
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
internal sealed record ExactEvaluationPackageV2(string PackageId, string Version,
    string ContentSha256, string AssetsSha256, IReadOnlyList<string> Assets);
internal sealed record ExactEvaluationItemV2(string Kind, string Include, string Origin, int Order);
internal sealed record ExactEvaluationUpdateEffectV2(long Sequence, string Operation, string? BeforeIdentity, string? AfterIdentity);
