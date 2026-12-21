// HB-INT-03: an opt-in, unqualified software-provenance companion to Core's v2 chunks.
// v1 codec and v1 digest preimage are intentionally untouched.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.CompilerFacts;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

public sealed record BridgeV2SourceRole(string Path, string Role);
public sealed record BridgeV2Evidence(
    string SdkVersion, ReadOnlyMemory<byte> CscImage, ReadOnlyMemory<byte> CscOptionsUtf8,
    ReadOnlyMemory<byte> PeImage, ReadOnlyMemory<byte> PdbImage,
    IReadOnlyList<BridgeV2SourceRole> SourceRoles);
public sealed record BridgeV2ProvenancePayload(
    string Schema, string SourceSnapshotDigest, string? CompanionSourceInputDigest,
    string SdkVersion, string CscSha256, string CscOptionsSha256,
    string? PeSha256, string? PdbSha256, string SoftwareStatus,
    string CoreIndexSha256, string ClosureSha256,
    IReadOnlyList<BridgeV2SourceRole> SourceRoles, IReadOnlyList<BridgeV2FileRow> Inputs);
public sealed record BridgeV2ProvenanceEnvelope(
    string Schema, string PayloadSha256, BridgeV2ProvenancePayload Payload);

public enum BridgeV2Refusal
{
    MalformedJson, DuplicateProperty, UnsupportedSchema, NonCanonical,
    Oversized, StaleSource, InvalidRole, InvalidPin, MissingInput, Cancelled
}
public sealed class BridgeV2RefusalException(BridgeV2Refusal code, string message) : Exception(message)
{
    public BridgeV2Refusal Code { get; } = code;
}

/// <summary>
/// Separate bounded provenance handshake. Digests are checksums, NOT signatures.
/// Consumer must independently inspect actual source/PE/PDB/Csc bytes and Roslyn body
/// ownership; Bridge cannot confer Verified, AcceptedRtl or Physical signoff.
/// </summary>
public static class BridgeProvenanceCodecV2
{
    public const string SchemaId = "hybridcpu.hardwarebridge.provenance-index/v2";
    public const int MaxEnvelopeBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] Write(BridgeSourceSnapshotV1 source, BridgeCompilerFactsV1 facts,
        IReadOnlyList<BridgeV2Input> inputs, BridgeV2Evidence evidence,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(evidence);
        if (!source.HasConsistentDigest() || facts.Schema != BridgeCompilerFactsV1.SchemaId ||
            facts.SnapshotDigest != source.SnapshotDigest ||
            facts.Status is not ("Candidate" or "Rejected"))
            throw new ArgumentException("HBINT03_V2_SOURCE: stale/unsupported source or software status.");
        if (string.IsNullOrWhiteSpace(evidence.SdkVersion) || evidence.SdkVersion.Length > 128 ||
            evidence.SdkVersion.Any(char.IsControl) ||
            evidence.CscImage.IsEmpty || evidence.CscImage.Length > 33_554_432 ||
            evidence.CscOptionsUtf8.IsEmpty || evidence.CscOptionsUtf8.Length > 1_048_576)
            throw new ArgumentException("HBINT03_V2_CSC: explicit SDK/compiler/arguments bytes required.");
        byte[] options = evidence.CscOptionsUtf8.ToArray();
        try { _ = StrictUtf8.GetCharCount(options); }
        catch (DecoderFallbackException ex) { throw new ArgumentException("HBINT03_V2_CSC_UTF8", ex); }

        bool candidate = facts.Status == "Candidate";
        if (candidate)
        {
            if (!BridgeSegmentIndexV2.IsSha(facts.SourceInputDigest) ||
                !BridgeSegmentIndexV2.IsSha(facts.PeSha256) ||
                !BridgeSegmentIndexV2.IsSha(facts.PdbSha256) ||
                facts.ImportStatus != "Success" || facts.RootIdentities is not { Count: > 0 } ||
                facts.Methods is not { Count: > 0 } ||
                string.IsNullOrWhiteSpace(facts.GraphDigest) ||
                string.IsNullOrWhiteSpace(facts.GraphContractDigest) ||
                evidence.PeImage.IsEmpty || evidence.PdbImage.IsEmpty ||
                facts.PeSha256 != BridgeSegmentIndexV2.Hash(evidence.PeImage.Span) ||
                facts.PdbSha256 != BridgeSegmentIndexV2.Hash(evidence.PdbImage.Span))
                throw new ArgumentException("HBINT03_V2_PE_PDB: candidate facts/pins mismatch.");
        }
        else if (!evidence.PeImage.IsEmpty || !evidence.PdbImage.IsEmpty ||
                 facts.SourceInputDigest is not null || facts.PeSha256 is not null ||
                 facts.PdbSha256 is not null)
            throw new ArgumentException("HBINT03_V2_REJECTED: rejected facts cannot claim compiler pins.");

        if (candidate)
            CheckCandidateGraphCoherence(source, facts, cancellationToken);

        BridgeV2Transport transport = BridgeSegmentIndexV2.Write(source.Roots, inputs, cancellationToken);
        BridgeV2FileRow[] sourceRows = transport.Inputs.Where(x => x.Role is "source" or "generated-source").ToArray();
        if (sourceRows.Length != source.Documents.Count)
            throw new ArgumentException("HBINT03_V2_SOURCE: source inventory differs from v1 snapshot.");
        Dictionary<string, BridgeV2FileRow> documents = sourceRows.ToDictionary(row => row.Path, StringComparer.Ordinal);
        foreach (BridgeDocumentDigestV1 document in source.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!documents.Remove(document.VirtualPath, out BridgeV2FileRow? actual) ||
                actual.Sha256 != document.Sha256 || actual.Bytes != document.Utf8Bytes)
                throw new ArgumentException("HBINT03_V2_SOURCE: source bytes/path inconsistent.");
        }
        BridgeV2FileRow[] references = transport.Inputs.Where(x =>
            x.Role is "owned-body" or "metadata-only" or "unselected").ToArray();
        if (references.Length != source.References.Count)
            throw new ArgumentException("HBINT03_V2_REFERENCE: reference count mismatch.");
        // The v1 reference has no path. Consume each role/hash/length occurrence
        // exactly once so a duplicate cannot hide an unrelated transport input.
        Dictionary<(string Role, string Sha256, long Bytes), int> remaining = references.GroupBy(row => (row.Role, row.Sha256, row.Bytes))
            .ToDictionary(group => group.Key, group => group.Count());
        foreach (BridgeReferenceDigestV1 reference in source.References)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string Role, string Sha256, long) key = (reference.Role, reference.Sha256, (long)reference.Bytes);
            if (!remaining.TryGetValue(key, out int count) || count == 0)
                throw new ArgumentException("HBINT03_V2_REFERENCE: role/bytes mismatch.");
            remaining[key] = count - 1;
        }
        if (candidate)
        {
            // CIL provenance emits lower-case SHA-256, while the source snapshot,
            // artifact identity and v2 wire use upper-case. Compare exact digest
            // values here only. Never normalize a supplied wire field.
            HashSet<string> owners = source.References.Where(r => r.Role == "owned-body")
                .Select(r => r.Sha256).ToHashSet(StringComparer.Ordinal);
            owners.Add(facts.PeSha256!);
            foreach (BridgeMethodFactV1 method in facts.Methods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (method.PeSha256 is not { Length: 64 } hash ||
                    !(hash.All(char.IsAsciiHexDigitLower) || hash.All(char.IsAsciiHexDigitUpper)) ||
                    !owners.Contains(hash.ToUpperInvariant()))
                    throw new ArgumentException("HBINT03_V2_OWNER: method body has no exact PE owner.");
            }
        }
        BridgeV2FileRow[] pe = transport.Inputs.Where(x => x.Role == "compiler-pe").ToArray();
        BridgeV2FileRow[] pdb = transport.Inputs.Where(x => x.Role == "compiler-pdb").ToArray();
        if (pe.Length != (candidate ? 1 : 0) || pdb.Length != (candidate ? 1 : 0) ||
            candidate && (pe[0].Sha256 != facts.PeSha256 || pe[0].Bytes != evidence.PeImage.Length ||
                          pdb[0].Sha256 != facts.PdbSha256 || pdb[0].Bytes != evidence.PdbImage.Length))
            throw new ArgumentException("HBINT03_V2_PE_PDB: transport compiler artifacts differ.");

        if (evidence.SourceRoles is null || evidence.SourceRoles.Count != sourceRows.Length)
            throw new ArgumentException("HBINT03_V2_SOURCE_ROLE: explicit roles missing.");
        if (evidence.SourceRoles.Any(x => x is null))
            throw new ArgumentException("HBINT03_V2_SOURCE_ROLE: null source role.");
        BridgeV2SourceRole[] roles = evidence.SourceRoles.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
        for (int i = 0; i < roles.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (roles[i] is null || roles[i].Path != sourceRows[i].Path ||
                roles[i].Role is not ("original" or "working" or "generated") ||
                (roles[i].Role == "generated") != (sourceRows[i].Role == "generated-source"))
                throw new ArgumentException("HBINT03_V2_SOURCE_ROLE: unknown or missing source role.");
        }
        BridgeV2ProvenancePayload payload = new BridgeV2ProvenancePayload(
            SchemaId, source.SnapshotDigest, facts.SourceInputDigest, evidence.SdkVersion,
            BridgeSegmentIndexV2.Hash(evidence.CscImage.Span),
            BridgeSegmentIndexV2.Hash(options),
            candidate ? facts.PeSha256 : null, candidate ? facts.PdbSha256 : null,
            facts.Status, BridgeSegmentIndexV2.Hash(transport.IndexUtf8),
            transport.ClosureSha256, Array.AsReadOnly(roles),
            Array.AsReadOnly(transport.Inputs.ToArray()));
        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] result = JsonSerializer.SerializeToUtf8Bytes(new BridgeV2ProvenanceEnvelope(
            SchemaId, BridgeSegmentIndexV2.Hash(payloadBytes), payload));
        if (result.Length > MaxEnvelopeBytes)
            throw new ArgumentException("HBINT03_V2_SIZE: envelope too large.");
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    // Candidate-only *software fact* closure sanity. The existing Companion
    // source compiler is the producer of these facts; this does not verify
    // PE/CIL, prove method semantics or replace Core exact-symbol admission.
    // The current v1 facts DTO cannot uniquely carry generic root instantiations,
    // so no generic root is admissible as a v2 Candidate until a paired contract.
    private static void CheckCandidateGraphCoherence(
        BridgeSourceSnapshotV1 source, BridgeCompilerFactsV1 facts,
        CancellationToken cancellationToken)
    {
        if (facts.Methods is not { Count: > 0 and <= 256 } ||
            facts.RootIdentities is null || facts.RootIdentities.Count != source.Roots.Count ||
            facts.Edges is null || facts.Edges.Count > 16384 || facts.SourceMaps is null or { Count: > 20000 } ||
            facts.RootIdentities.Any(string.IsNullOrWhiteSpace) ||
            facts.RootIdentities.Distinct(StringComparer.Ordinal).Count() != facts.RootIdentities.Count)
            throw new ArgumentException("HBINT03_V2_GRAPH: absent, duplicate or oversized graph identities.");

        Dictionary<string, BridgeMethodFactV1> methods = new Dictionary<string, BridgeMethodFactV1>(StringComparer.Ordinal);
        foreach (BridgeMethodFactV1 method in facts.Methods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (method is null ||
                string.IsNullOrWhiteSpace(method.StableIdentity) ||
                string.IsNullOrWhiteSpace(method.AssemblyIdentity) ||
                string.IsNullOrWhiteSpace(method.ModuleName) ||
                string.IsNullOrWhiteSpace(method.DeclaringType) ||
                string.IsNullOrWhiteSpace(method.MethodName) ||
                string.IsNullOrWhiteSpace(method.CanonicalSignature) ||
                (method.MetadataToken & unchecked((int)0xff000000)) != 0x06000000 ||
                (method.MetadataToken & 0x00ffffff) == 0 ||
                method.IdentityDigest is not { Length: 64 } ||
                !method.IdentityDigest.All(Uri.IsHexDigit) ||
                method.ImportStatus != "Success" ||
                method.DirectCallees is null ||
                !methods.TryAdd(method.StableIdentity, method))
                throw new ArgumentException("HBINT03_V2_METHOD: incomplete, duplicate or unadmitted method fact.");
        }
        HashSet<string> rootIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (BridgeRootSelectorV1 root in source.Roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Generic instantiation is absent from BridgeMethodFactV1. Do not
            // equate an otherwise matching type/name with an exact body owner.
            if (root is null || root.TypeArguments is null || root.MethodArguments is null ||
                root.TypeArguments.Count != 0 || root.MethodArguments.Count != 0)
                throw new ArgumentException("HBINT03_V2_ROOT: generic root ownership is unqualified.");

            string[] matches = facts.RootIdentities.Where(id =>
                methods.TryGetValue(id, out BridgeMethodFactV1? m) &&
                m.DeclaringType == root.TypeName &&
                m.MethodName == root.MethodName &&
                (root.MetadataToken is null || m.MetadataToken == root.MetadataToken)).ToArray();
            if (matches.Length != 1 || !rootIds.Add(matches[0]))
                throw new ArgumentException("HBINT03_V2_ROOT: root does not identify exactly one imported body.");
        }

        long directCalleeCount = 0;
        foreach (BridgeMethodFactV1 method in facts.Methods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            directCalleeCount = checked(directCalleeCount + method.DirectCallees.Count);
            if (directCalleeCount > facts.Edges.Count ||
                method.DirectCallees.Any(id => string.IsNullOrWhiteSpace(id) ||
                    !methods.ContainsKey(id)) ||
                method.DirectCallees.Distinct(StringComparer.Ordinal).Count() != method.DirectCallees.Count)
                throw new ArgumentException("HBINT03_V2_CLOSURE: direct callee is missing, duplicated or exceeds edges.");
        }
        HashSet<string> edges = new HashSet<string>(StringComparer.Ordinal);
        HashSet<(string Caller, string Callee)> connected = new HashSet<(string Caller, string Callee)>();
        foreach (BridgeEdgeFactV1 edge in facts.Edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (edge is null || edge.IlOffset < 0 || edge.MetadataToken <= 0 || string.IsNullOrWhiteSpace(edge.StableId) ||
                !edges.Add(edge.StableId) ||
                !methods.TryGetValue(edge.Caller, out BridgeMethodFactV1? caller) ||
                !methods.ContainsKey(edge.Callee) ||
                !caller.DirectCallees.Contains(edge.Callee, StringComparer.Ordinal))
                throw new ArgumentException("HBINT03_V2_CLOSURE: graph edge is unowned or not in the direct callee set.");
            connected.Add((edge.Caller, edge.Callee));
        }
        foreach (BridgeMethodFactV1 method in facts.Methods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string callee in method.DirectCallees)
                if (!connected.Contains((method.StableIdentity, callee)))
                    throw new ArgumentException("HBINT03_V2_CLOSURE: direct callee has no graph edge.");
        }
        HashSet<string> reachable = new HashSet<string>(StringComparer.Ordinal);
        Stack<string> pending = new Stack<string>(rootIds);
        while (pending.TryPop(out string? identity))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reachable.Add(identity)) continue;
            foreach (string callee in methods[identity].DirectCallees) pending.Push(callee);
        }
        if (reachable.Count != methods.Count)
            throw new ArgumentException("HBINT03_V2_CLOSURE: imported body is unreachable from all roots.");

        HashSet<BridgeMapRowV1> seenMaps = new HashSet<BridgeMapRowV1>();
        foreach (BridgeMapRowV1 map in facts.SourceMaps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (map is null || !seenMaps.Add(map) ||
                !methods.TryGetValue(map.MethodIdentity, out BridgeMethodFactV1? owner) ||
                !string.Equals(owner.PeSha256, facts.PeSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(map.PeSha256, facts.PeSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(map.PdbSha256, facts.PdbSha256, StringComparison.OrdinalIgnoreCase) ||
                map.MethodToken != owner.MetadataToken || map.IlOffset < 0 || map.IrIndex < 0)
                throw new ArgumentException("HBINT03_V2_MAP: source map has an unowned PE/PDB/method token.");
        }
    }

    /// <summary>
    /// Strict typed refusal for unknown schema/fields, duplicate properties, stale live
    /// source and changed actual byte pins. Requires raw inputs from the caller; still NOT
    /// independent Core ownership verification.
    /// </summary>
    public static BridgeV2ProvenancePayload ReadAndValidate(ReadOnlyMemory<byte> bytes,
        BridgeSourceSnapshotV1 expectedCurrentSource, BridgeCompilerFactsV1 facts,
        IReadOnlyList<BridgeV2Input> actualInputs, BridgeV2Evidence actualEvidence,
        string expectedSdkVersion, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            throw new BridgeV2RefusalException(BridgeV2Refusal.Cancelled, "Cancelled.");
        if (bytes.IsEmpty || bytes.Length > MaxEnvelopeBytes)
            throw new BridgeV2RefusalException(BridgeV2Refusal.Oversized, "Envelope byte budget.");
        if (expectedCurrentSource is null || !expectedCurrentSource.HasConsistentDigest())
            throw new BridgeV2RefusalException(BridgeV2Refusal.StaleSource, "Expected live source missing.");
        try
        {
            // Keep duplicate detection, canonical comparison and reconstruction
            // on the same owned bytes even when the caller reuses its buffer.
            bytes = bytes.ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            using JsonDocument document = JsonDocument.Parse(bytes,
                new JsonDocumentOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Disallow,
                    AllowTrailingCommas = false });
            RejectDuplicates(document.RootElement, cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("Schema", out JsonElement schema) ||
                schema.ValueKind != JsonValueKind.String || schema.GetString() != SchemaId)
                throw new BridgeV2RefusalException(BridgeV2Refusal.UnsupportedSchema,
                    "Unknown v2 envelope schema.");
            BridgeV2ProvenanceEnvelope? parsed =
                document.RootElement.Deserialize<BridgeV2ProvenanceEnvelope>();
            if (parsed is null || parsed.Payload is null || parsed.Payload.Schema != SchemaId)
                throw new BridgeV2RefusalException(BridgeV2Refusal.UnsupportedSchema,
                    "Unknown v2 payload schema.");
            if (!bytes.Span.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(parsed)))
                throw new BridgeV2RefusalException(BridgeV2Refusal.NonCanonical,
                    "Unknown/reordered fields or non-canonical compact UTF-8 JSON.");
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(parsed.Payload);
            if (parsed.PayloadSha256 != BridgeSegmentIndexV2.Hash(payload))
                throw new BridgeV2RefusalException(BridgeV2Refusal.InvalidPin,
                    "Payload checksum is inconsistent.");
            if (parsed.Payload.SourceSnapshotDigest != expectedCurrentSource.SnapshotDigest)
                throw new BridgeV2RefusalException(BridgeV2Refusal.StaleSource,
                    "Current source root differs.");
            if (parsed.Payload.SdkVersion != expectedSdkVersion)
                throw new BridgeV2RefusalException(BridgeV2Refusal.InvalidPin, "SDK pin differs.");
            byte[] reconstructed = Write(expectedCurrentSource, facts, actualInputs,
                actualEvidence, cancellationToken);
            if (!bytes.Span.SequenceEqual(reconstructed))
                throw new BridgeV2RefusalException(BridgeV2Refusal.InvalidPin,
                    "Current source/Csc/PE/PDB/reference/chunk bytes or roles differ.");
            return parsed.Payload;
        }
        catch (BridgeV2RefusalException) { throw; }
        catch (OperationCanceledException ex)
        {
            throw new BridgeV2RefusalException(BridgeV2Refusal.Cancelled, ex.Message);
        }
        catch (JsonException ex)
        {
            throw new BridgeV2RefusalException(BridgeV2Refusal.MalformedJson, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
            OverflowException or NullReferenceException)
        {
            throw new BridgeV2RefusalException(BridgeV2Refusal.InvalidPin, ex.Message);
        }
    }

    private static void RejectDuplicates(JsonElement node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in node.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new BridgeV2RefusalException(BridgeV2Refusal.DuplicateProperty,
                        "Duplicate JSON property: " + property.Name);
                RejectDuplicates(property.Value, cancellationToken);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in node.EnumerateArray())
                RejectDuplicates(item, cancellationToken);
    }
}
