using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

/// <summary>Externally supplied pins for structural checking of an isolation receipt.</summary>
public sealed record CSharpHlsIsolationReceiptV1Expected(
    string RunId, string RequestSha256, string SnapshotSha256, string SessionSha256,
    string ProducerId, string ProducerImageSha256, string ProducerSourceSnapshotSha256,
    string HostImageSha256, string HostSourceSnapshotSha256, int ProcessId,
    long CreationTimeFileTimeUtc, string ReadGrantSetSha256, string WriteGrantSetSha256,
    int ActiveProcessLimit, long JobMemoryLimitBytes, int TimeoutMilliseconds,
    int ExitCode, string ManifestSha256, string BoundedReceiptSha256,
    string ArtifactSetSha256, IReadOnlyList<CSharpHlsIsolationArtifactV1Expected> Artifacts);

public sealed record CSharpHlsIsolationArtifactV1Expected(string Id, string Kind, long ByteLength, string Sha256);
public sealed record CSharpHlsIsolationReceiptV1Result(bool StructuralBindingMatched,
    string Admission, bool AuthenticationEstablished, IReadOnlyList<string> Errors);

/// <summary>
/// Bounded, read-only structural reader. A matching JSON document is not proof that a live
/// process ran under the claimed isolation controls; this reader always returns NotAdmitted.
/// </summary>
public static class CSharpHlsProcessIsolationReceiptV1Reader
{
    public const string Schema = "circuitweave.csharp-hls-process-isolation-receipt/v1";
    public const int MaximumDocumentBytes = 256 * 1024;
    public const int MaximumArtifacts = 128;
    public const long MaximumArtifactBytes = 64L * 1024 * 1024;
    private const string ArtifactSetDomain = "CircuitWeave/CSharpHls/ProcessIsolationArtifactSet/v1\n";
    private static readonly string[] TopKeys = ["schemaVersion", "disposition", "runId", "requestedMode", "effectiveMode", "requestSha256", "snapshotSha256", "sessionSha256", "producerId", "producerImageSha256", "producerSourceSnapshotSha256", "hostImageSha256", "hostSourceSnapshotSha256", "process", "isolation", "execution", "publication"];

    public static CSharpHlsIsolationReceiptV1Result Read(ReadOnlyMemory<byte> bytes, CSharpHlsIsolationReceiptV1Expected expected)
    {
        List<string> errors = new List<string>();
        try
        {
            if (bytes.Length == 0 || bytes.Length > MaximumDocumentBytes) return Refuse("document-size");
            using JsonDocument doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            JsonElement root = doc.RootElement;
            CheckKeys(root, TopKeys, "root", errors);
            Eq(root, "schemaVersion", Schema, errors); Eq(root, "disposition", "CandidateOnly", errors);
            Eq(root, "requestedMode", "Prototype", errors); Eq(root, "effectiveMode", "Prototype", errors);
            foreach ((string? name, string? value) in new (string, string)[] { ("runId", expected.RunId), ("requestSha256", expected.RequestSha256), ("snapshotSha256", expected.SnapshotSha256), ("sessionSha256", expected.SessionSha256), ("producerId", expected.ProducerId), ("producerImageSha256", expected.ProducerImageSha256), ("producerSourceSnapshotSha256", expected.ProducerSourceSnapshotSha256), ("hostImageSha256", expected.HostImageSha256), ("hostSourceSnapshotSha256", expected.HostSourceSnapshotSha256) }) Eq(root, name, value, errors);
            JsonElement process = Prop(root, "process", errors); CheckKeys(process, ["processId", "creationTimeFileTimeUtc"], "process", errors);
            Eq(process, "processId", expected.ProcessId, errors); Eq(process, "creationTimeFileTimeUtc", expected.CreationTimeFileTimeUtc, errors);
            JsonElement iso = Prop(root, "isolation", errors); CheckKeys(iso, ["model", "capabilityCount", "readGrantSetSha256", "writeGrantSetSha256", "activeProcessLimit", "jobMemoryLimitBytes", "timeoutMilliseconds", "appContainerProfileDeleted", "jobClosed", "aclsRestored", "externalWorkingDirectoryAliasRemoved"], "isolation", errors);
            Eq(iso, "model", "WindowsAppContainerCapabilityFree", errors); Eq(iso, "capabilityCount", 0, errors);
            Eq(iso, "readGrantSetSha256", expected.ReadGrantSetSha256, errors); Eq(iso, "writeGrantSetSha256", expected.WriteGrantSetSha256, errors);
            Eq(iso, "activeProcessLimit", expected.ActiveProcessLimit, errors); Eq(iso, "jobMemoryLimitBytes", expected.JobMemoryLimitBytes, errors); Eq(iso, "timeoutMilliseconds", expected.TimeoutMilliseconds, errors);
            foreach (var name in new[] { "appContainerProfileDeleted", "jobClosed", "aclsRestored", "externalWorkingDirectoryAliasRemoved" }) Eq(iso, name, true, errors);
            JsonElement exec = Prop(root, "execution", errors); CheckKeys(exec, ["exitCode", "timedOut", "cancelled"], "execution", errors);
            Eq(exec, "exitCode", expected.ExitCode, errors); Eq(exec, "timedOut", false, errors); Eq(exec, "cancelled", false, errors);
            JsonElement pub = Prop(root, "publication", errors); CheckKeys(pub, ["manifestSha256", "boundedReceiptSha256", "artifactSetSha256", "artifacts"], "publication", errors);
            Eq(pub, "manifestSha256", expected.ManifestSha256, errors); Eq(pub, "boundedReceiptSha256", expected.BoundedReceiptSha256, errors); Eq(pub, "artifactSetSha256", expected.ArtifactSetSha256, errors);
            JsonElement arr = Prop(pub, "artifacts", errors);
            if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() is < 1 or > MaximumArtifacts || arr.GetArrayLength() != expected.Artifacts.Count) errors.Add("publication.artifacts-count");
            else
            {
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal); List<CSharpHlsIsolationArtifactV1Expected> rows = new List<CSharpHlsIsolationArtifactV1Expected>(); var i = 0; string? previous = null;
                foreach (JsonElement item in arr.EnumerateArray())
                {
                    CheckKeys(item, ["id", "kind", "byteLength", "sha256"], $"artifacts[{i}]", errors);
                    CSharpHlsIsolationArtifactV1Expected pin = expected.Artifacts[i]; Eq(item, "id", pin.Id, errors); Eq(item, "kind", pin.Kind, errors); Eq(item, "byteLength", pin.ByteLength, errors); Eq(item, "sha256", pin.Sha256, errors);
                    var id = Str(item, "id"); if (id is null || !seen.Add(id)) errors.Add($"artifacts[{i}].duplicate-id");
                    var kind = Str(item, "kind"); var length = Num(item, "byteLength"); var sha = Str(item, "sha256");
                    if (id is null || !SafeToken(id, 128) || kind is null || !SafeToken(kind, 64) || length is < 1 or > MaximumArtifactBytes || !LowerDigest(sha)) errors.Add($"artifacts[{i}].invalid-bounds-or-digest");
                    if (id is not null && previous is not null && StringComparer.Ordinal.Compare(previous, id) >= 0) errors.Add($"artifacts[{i}].not-ordinal-sorted");
                    if (id is not null) previous = id;
                    if (id is not null && kind is not null && sha is not null) rows.Add(new(id, kind, length, sha));
                    i++;
                }
                if (rows.Count == arr.GetArrayLength() && ComputeArtifactSetSha256(rows) != Str(pub, "artifactSetSha256")) errors.Add("publication.artifact-set-digest-mismatch");
            }
            foreach (var d in new[] { expected.RequestSha256, expected.SnapshotSha256, expected.SessionSha256, expected.ProducerImageSha256, expected.ProducerSourceSnapshotSha256, expected.HostImageSha256, expected.HostSourceSnapshotSha256, expected.ReadGrantSetSha256, expected.WriteGrantSetSha256, expected.ManifestSha256, expected.BoundedReceiptSha256, expected.ArtifactSetSha256 }) if (!Digest(d)) errors.Add("expected-context.invalid-digest");
            if (expected.ProcessId <= 0 || expected.CreationTimeFileTimeUtc <= 0 || expected.ActiveProcessLimit <= 0 || expected.JobMemoryLimitBytes <= 0 || expected.TimeoutMilliseconds <= 0) errors.Add("expected-context.invalid-limit-or-process");
            foreach (CSharpHlsIsolationArtifactV1Expected pin in expected.Artifacts) if (!SafeToken(pin.Id, 128) || !SafeToken(pin.Kind, 64) || pin.ByteLength is < 1 or > MaximumArtifactBytes || !LowerDigest(pin.Sha256)) errors.Add("expected-context.invalid-artifact-pin");
        }
        catch (JsonException) { errors.Add("invalid-json"); }
        return new(errors.Count == 0, "NotAdmitted", false, errors);

        CSharpHlsIsolationReceiptV1Result Refuse(string reason) => new(false, "NotAdmitted", false, [reason]);
    }

    private static JsonElement Prop(JsonElement e, string n, List<string> errors) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out JsonElement v) ? v : Missing(n, errors);
    private static JsonElement Missing(string n, List<string> errors) { errors.Add("missing:" + n); return default; }
    private static void CheckKeys(JsonElement e, IReadOnlyList<string> keys, string path, List<string> errors)
    {
        if (e.ValueKind != JsonValueKind.Object) { errors.Add(path + ":object-required"); return; }
        List<string> got = new List<string>(); HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in e.EnumerateObject()) { got.Add(p.Name); if (!seen.Add(p.Name)) errors.Add(path + ":duplicate:" + p.Name); }
        if (!got.SequenceEqual(keys, StringComparer.Ordinal)) errors.Add(path + ":keys-or-order");
    }
    private static void Eq(JsonElement e, string n, string expected, List<string> errors) { JsonElement v = Prop(e, n, errors); if (v.ValueKind != JsonValueKind.String || v.GetString() != expected) errors.Add("mismatch:" + n); }
    private static void Eq(JsonElement e, string n, int expected, List<string> errors) { JsonElement v = Prop(e, n, errors); if (!v.TryGetInt32(out var x) || x != expected) errors.Add("mismatch:" + n); }
    private static void Eq(JsonElement e, string n, long expected, List<string> errors) { JsonElement v = Prop(e, n, errors); if (!v.TryGetInt64(out var x) || x != expected) errors.Add("mismatch:" + n); }
    private static void Eq(JsonElement e, string n, bool expected, List<string> errors) { JsonElement v = Prop(e, n, errors); if (v.ValueKind != (expected ? JsonValueKind.True : JsonValueKind.False)) errors.Add("mismatch:" + n); }
    private static string? Str(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static long Num(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out JsonElement v) && v.TryGetInt64(out var x) ? x : -1;
    private static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool LowerDigest(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool SafeToken(string value, int max) => value.Length is > 0 && value.Length <= max && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');
    public static string ComputeArtifactSetSha256(IEnumerable<CSharpHlsIsolationArtifactV1Expected> artifacts)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        CSharpHlsIsolationArtifactV1Expected[] ordered = artifacts.OrderBy(a => a.Id, StringComparer.Ordinal).ToArray();
        StringBuilder text = new StringBuilder(ArtifactSetDomain); string? previous = null;
        foreach (CSharpHlsIsolationArtifactV1Expected? a in ordered)
        {
            if (!SafeToken(a.Id, 128) || !SafeToken(a.Kind, 64) || a.ByteLength is < 1 or > MaximumArtifactBytes || !LowerDigest(a.Sha256) || previous == a.Id)
                throw new ArgumentException("Artifact set contains an invalid or duplicate row.", nameof(artifacts));
            previous = a.Id;
            text.Append(a.Id).Append('\t').Append(a.Kind).Append('\t').Append(a.ByteLength.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(a.Sha256).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }
}
