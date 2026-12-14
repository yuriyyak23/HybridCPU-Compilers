using System.Security.Cryptography;
using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

/// <summary>
/// Immutable, reusable view of the compiler inputs in a canonical Core HLS request.
/// A request made from this snapshot changes only its root, hardware intent, target,
/// and Companion payload. The pinned project graph and compiler-input bytes remain exact.
/// This object is a data-reuse boundary and does not establish semantic admission.
/// </summary>
public sealed class CoreHlsCompilationSnapshotV1
{
    private const string IdentityDomain = "hardwarebridge/core-hls-compilation-snapshot/v1";
    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private readonly string _companionSnapshot;
    private readonly string _configuration;
    private readonly string _captureSha256;
    private readonly string _projectSha256;
    private readonly CoreHlsRequestArtifactV2 _originalArtifact;
    private readonly CoreHlsToolchainV1 _toolchain;
    private readonly CoreHlsCaptureRunEvidenceV1? _captureRunEvidence;

    private CoreHlsCompilationSnapshotV1(string companionSnapshot,
        string configuration, string captureSha256, string projectSha256,
        CoreHlsRequestArtifactV2 artifact, CoreHlsToolchainV1 toolchain, string sha256,
        CoreHlsCaptureRunEvidenceV1? captureRunEvidence = null)
    {
        _companionSnapshot = companionSnapshot;
        _configuration = configuration;
        _captureSha256 = captureSha256;
        _projectSha256 = projectSha256;
        _originalArtifact = artifact;
        _toolchain = toolchain;
        _captureRunEvidence = captureRunEvidence;
        SnapshotSha256 = sha256;
    }

    /// <summary>A domain-separated identity for the pinned compiler inputs and build configuration.</summary>
    public string SnapshotSha256 { get; }
    public string CaptureSha256 => _captureSha256;
    public string ProjectSha256 => _projectSha256;
    public string Configuration => _configuration;
    public CoreHlsCaptureRunEvidenceV1? CaptureRunEvidence => _captureRunEvidence;

    internal CoreHlsCompilationSnapshotV1 BindCaptureRunEvidence(CoreHlsCaptureRunEvidenceV1 evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (!IsSha(evidence.CscLogSha256) || !IsSha(evidence.CompilerSha256) ||
            !IsSha(evidence.ResponseSha256) || !IsSha(evidence.TargetInputReceiptSha256))
            throw new InvalidDataException("Csc capture run evidence is incomplete or malformed.");
        byte[] identityBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = IdentityDomain,
            schema = _originalArtifact.Schema,
            profile = _originalArtifact.ProfileId,
            configuration = _configuration,
            captureSha256 = _captureSha256,
            projectSha256 = _projectSha256,
            snapshot = _originalArtifact.Snapshot,
            toolchain = _toolchain,
            sourceIdentity = _originalArtifact.SourceIdentity,
            captureRun = evidence
        });
        string identity = Convert.ToHexString(SHA256.HashData(identityBytes)).ToLowerInvariant();
        return new(_companionSnapshot, _configuration, _captureSha256, _projectSha256,
            _originalArtifact, _toolchain, identity, evidence);
    }

    /// <summary>
    /// Pins an already serialized, hash-checked project-capture request for reuse.
    /// This does not read the filesystem or repeat MSBuild evaluation.
    /// </summary>
    internal static CoreHlsCompilationSnapshotV1 Pin(
        ReadOnlyMemory<byte> requestBytes, string expectedRequestSha256,
        CoreHlsRequestArtifactV2 artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (requestBytes.IsEmpty || requestBytes.Length > CoreCSharpHlsRequestV2.MaxRequestBytes ||
            !IsSha(expectedRequestSha256))
            throw new InvalidDataException("Core request bytes do not match the supplied request SHA-256 pin.");
        byte[] frozenRequest = requestBytes.ToArray();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(frozenRequest),
                Convert.FromHexString(expectedRequestSha256)) ||
            !StringComparer.OrdinalIgnoreCase.Equals(expectedRequestSha256, artifact.RequestSha256))
            throw new InvalidDataException("Core request bytes do not match the supplied request SHA-256 pin.");

        using JsonDocument document = JsonDocument.Parse(frozenRequest, new JsonDocumentOptions { MaxDepth = 32 });
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || HasDuplicateProperties(root) ||
            !root.TryGetProperty("snapshot", out JsonElement snapshot) || snapshot.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("configuration", out JsonElement configuration) ||
            configuration.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("captureSha256", out JsonElement capture) || capture.ValueKind != JsonValueKind.String ||
            !snapshot.TryGetProperty("projectSha256", out JsonElement capturedProject) ||
            capturedProject.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("schemaVersion", out JsonElement schema) || schema.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("profileId", out JsonElement profile) || profile.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("root", out JsonElement rootSelector) ||
            !root.TryGetProperty("intent", out JsonElement intentElement) ||
            !root.TryGetProperty("target", out JsonElement targetElement) ||
            !root.TryGetProperty("toolchain", out JsonElement toolchainElement) ||
            !root.TryGetProperty("sourceIdentity", out JsonElement sourceIdentityElement) ||
            !root.TryGetProperty("companion", out JsonElement companionElement))
            throw new InvalidDataException("Reusable snapshots require a capture-pinned project-evaluated Core request.");

        string captureSha256 = capture.GetString()!;
        string configurationValue = configuration.GetString()!;
        string schemaValue = schema.GetString()!;
        string profileValue = profile.GetString()!;
        if (!IsSha(captureSha256) || artifact.UpstreamCaptureSha256 is null ||
            !StringComparer.OrdinalIgnoreCase.Equals(captureSha256, artifact.UpstreamCaptureSha256) ||
            !StringComparer.Ordinal.Equals(schemaValue, artifact.Schema) ||
            !StringComparer.Ordinal.Equals(profileValue, artifact.ProfileId) ||
            !StringComparer.Ordinal.Equals(configurationValue, artifact.Configuration) ||
            profileValue != CoreCSharpHlsRequestV2.Profile ||
            artifact.Status != "CandidateOnly" || artifact.Admission != "NotAdmitted")
            throw new InvalidDataException("Core request capture identity or artifact metadata is inconsistent.");

        string? projectSha256Value = artifact.CapturedProjectSha256;
        if (!IsSha(projectSha256Value) ||
            !StringComparer.OrdinalIgnoreCase.Equals(capturedProject.GetString(), projectSha256Value))
            throw new InvalidDataException("Reusable snapshots require a pinned evaluated project identity.");
        string projectSha256 = projectSha256Value!;
        CoreHlsRootV1 initialRoot = Deserialize<CoreHlsRootV1>(rootSelector);
        CoreHlsIntentV1 initialIntent = Deserialize<CoreHlsIntentV1>(intentElement);
        CoreHlsTargetV1 initialTarget = Deserialize<CoreHlsTargetV1>(targetElement);
        CoreHlsToolchainV1 toolchain = Deserialize<CoreHlsToolchainV1>(toolchainElement);
        CoreHlsSourceIdentityV1 sourceIdentity = Deserialize<CoreHlsSourceIdentityV1>(sourceIdentityElement);
        CoreHlsCompanionPayloadV1 companion = Deserialize<CoreHlsCompanionPayloadV1>(companionElement);
        byte[] companionBytes;
        try { companionBytes = Convert.FromBase64String(companion.Base64); }
        catch (FormatException error) { throw new InvalidDataException("Pinned Companion payload is invalid.", error); }
        if (companionBytes.Length is < 1 or > 1024 * 1024 || !IsSha(companion.Sha256) ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(companionBytes), Convert.FromHexString(companion.Sha256)))
            throw new InvalidDataException("Pinned Companion payload does not match its SHA-256.");
        CoreCSharpHlsRequestV2.ValidateReboundSemanticFields(initialRoot, initialIntent, initialTarget,
            toolchain, companionBytes);
        JsonElement frozenSnapshot = snapshot.Clone();
        CoreHlsRequestArtifactV2 frozenArtifact = new(schemaValue, profileValue, configurationValue,
            frozenSnapshot, initialRoot, initialIntent, initialTarget, toolchain, sourceIdentity, companion,
            expectedRequestSha256.ToLowerInvariant(), "CandidateOnly", "NotAdmitted",
            captureSha256.ToLowerInvariant(), projectSha256.ToLowerInvariant());
        byte[] identityBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = IdentityDomain,
            schema = schemaValue,
            profile = profileValue,
            configuration = configurationValue,
            captureSha256 = captureSha256.ToLowerInvariant(),
            projectSha256 = projectSha256.ToLowerInvariant(),
            snapshot = frozenSnapshot,
            toolchain,
            sourceIdentity
        });
        string snapshotSha256 = Convert.ToHexString(SHA256.HashData(identityBytes)).ToLowerInvariant();
        string companionSnapshot = CheckCompanion(companionBytes, initialRoot, initialIntent);
        return new(companionSnapshot, configurationValue, captureSha256.ToLowerInvariant(),
            projectSha256.ToLowerInvariant(), frozenArtifact, toolchain, snapshotSha256);
    }

    /// <summary>Creates a new versioned request while reusing the captured project graph byte-for-byte.</summary>
    public (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) CreateRequest(
        CoreHlsRootV1 root, CoreHlsIntentV1 intent, CoreHlsTargetV1 target,
        ReadOnlyMemory<byte> canonicalCompanionJson)
    {
        root = Freeze(root);
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(target);
        CoreCSharpHlsRequestV2.ValidateReboundSemanticFields(root, intent, target, _toolchain, canonicalCompanionJson);

        byte[] companion = canonicalCompanionJson.ToArray();
        if (CheckCompanion(companion, root, intent) != _companionSnapshot)
            throw new InvalidDataException("Companion must bind the original Core input snapshot.");
        return CoreCSharpHlsRequestV2.WriteEnvelope(_originalArtifact with
        {
            Root = root, Intent = intent, Target = target,
            Companion = new(Convert.ToHexStringLower(SHA256.HashData(companion)), Convert.ToBase64String(companion))
        }, CaptureSha256);
    }

    // Check continuity with the initial selection. Core remains responsible for recomputing
    // the compiler-input digest, canonical Companion validation and symbol resolution.
    private static string CheckCompanion(byte[] bytes, CoreHlsRootV1 root, CoreHlsIntentV1 intent)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var set = document.RootElement;
            if (HasDuplicateProperties(set) ||
                set.GetProperty("schemaVersion").GetString() != "circuitweave.csharp-hls-companions/v1" ||
                set.GetProperty("profileId").GetString() != CoreCSharpHlsRequestV2.Profile ||
                set.GetProperty("snapshotSha256").GetString() is not { } digest || !IsSha(digest) ||
                set.GetProperty("roots").EnumerateArray().Count(r =>
                    r.GetProperty("metadataType").GetString() == root.MetadataType &&
                    r.GetProperty("member").GetString() == root.Member &&
                    r.GetProperty("genericArity").GetInt32() == root.GenericArity &&
                    r.GetProperty("returnType").GetString() == root.ReturnType &&
                    r.GetProperty("parameterTypes").EnumerateArray().Select(p => p.GetString()).SequenceEqual(root.ParameterTypes) &&
                    r.GetProperty("moduleName").GetString() == intent.ModuleName &&
                    r.GetProperty("semanticId").GetString() == intent.SemanticId &&
                    r.GetProperty("resultWidth").GetInt32() == intent.ResultWidth &&
                    r.GetProperty("signedness").GetString() == intent.Signedness &&
                    r.GetProperty("overflow").GetString() == intent.Overflow &&
                    r.GetProperty("latencyCycles").GetInt32() == intent.LatencyCycles &&
                    r.GetProperty("initiationInterval").GetInt32() == intent.InitiationInterval) != 1)
                throw new InvalidDataException("Expected one matching scalar Companion root.");
            return digest;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("Malformed Core Companion selection.", ex);
        }
    }

    private static T Deserialize<T>(JsonElement element) =>
        JsonSerializer.Deserialize<T>(element, WireJson) ?? throw new InvalidDataException("Core request semantic identity is missing.");

    private static CoreHlsRootV1 Freeze(CoreHlsRootV1 root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (root.ParameterTypes is null || root.ParameterTypes.Count > 16)
            throw new InvalidDataException("Missing or excessive root parameter types.");
        return root with { ParameterTypes = Array.AsReadOnly(root.ParameterTypes.ToArray()) };
    }

    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in element.EnumerateArray())
                if (HasDuplicateProperties(item)) return true;
        return false;
    }
}

/// <summary>Initial request and reusable immutable compiler snapshot from one capture adaptation.</summary>
public sealed record CoreHlsSnapshotBindingV1(
    byte[] RequestBytes, string RequestSha256, CoreHlsRequestArtifactV2 Artifact,
    CoreHlsCompilationSnapshotV1 Snapshot);

/// <summary>Host-supplied run identity and the two independently computed pins. No capture attestation.</summary>
public sealed record CoreHlsCaptureRunEvidenceV1
{
    internal CoreHlsCaptureRunEvidenceV1(string runId, string cscLogSha256,
        string compilerSha256, string responseSha256, string targetInputReceiptSha256)
    {
        RunId = runId;
        CscLogSha256 = cscLogSha256;
        CompilerSha256 = compilerSha256;
        ResponseSha256 = responseSha256;
        TargetInputReceiptSha256 = targetInputReceiptSha256;
    }

    public string RunId { get; }
    public string CscLogSha256 { get; }
    public string CompilerSha256 { get; }
    public string ResponseSha256 { get; }
    public string TargetInputReceiptSha256 { get; }
}

public sealed record CoreHlsCaptureRunV1(string RunId, string CaptureSha256, string SnapshotSha256, Guid LeaseId)
{
    public CoreHlsCaptureRunEvidenceV1? Evidence { get; init; }
}

/// <summary>Request bytes belong to the caller. Their digest is independent of the run identifier.</summary>
public sealed record CoreHlsCompilationRequestV1(CoreHlsCaptureRunV1 Run, byte[] RequestBytes,
    string RequestSha256, CoreHlsRequestArtifactV2 Artifact);

/// <summary>
/// Bounded process-local storage. Releasing a run drops the store's reference.
/// A request already holding a snapshot can finish independently of release.
/// </summary>
public sealed class CoreHlsSnapshotStoreV1 : IDisposable
{
    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Dictionary<string, (CoreHlsCaptureRunV1 Run, CoreHlsCompilationSnapshotV1 Snapshot, long Bytes)> _runs =
        new(StringComparer.Ordinal);
    private readonly long _maxRetainedBytes;
    private long _retainedBytes;
    private long _reservedBytes;
    private bool _disposed;

    public CoreHlsSnapshotStoreV1(int capacity, long maxRetainedBytes = 512L * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRetainedBytes);
        _capacity = capacity;
        _maxRetainedBytes = maxRetainedBytes;
    }

    public CoreHlsCompilationRequestV1 Import(string runId, ReadOnlyMemory<byte> captureBytes,
        string expectedCaptureSha256, CoreHlsRequestInputV2 context, CancellationToken cancellationToken = default)
        => ImportCore(runId, captureBytes, expectedCaptureSha256, context, null, cancellationToken);

    internal CoreHlsCompilationRequestV1 ImportBound(CoreHlsCaptureRunEvidenceV1 evidence,
        ReadOnlyMemory<byte> captureBytes, string expectedCaptureSha256, CoreHlsRequestInputV2 context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (string.IsNullOrWhiteSpace(evidence.RunId) || !IsSha(evidence.CscLogSha256) ||
            !IsSha(evidence.CompilerSha256) || !IsSha(evidence.ResponseSha256) ||
            !IsSha(evidence.TargetInputReceiptSha256))
            throw new InvalidDataException("Pinned Csc run evidence is incomplete.");
        return ImportCore(evidence.RunId, captureBytes, expectedCaptureSha256, context, evidence, cancellationToken);
    }

    private CoreHlsCompilationRequestV1 ImportCore(string runId, ReadOnlyMemory<byte> captureBytes,
        string expectedCaptureSha256, CoreHlsRequestInputV2 context,
        CoreHlsCaptureRunEvidenceV1? evidence, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(runId) || runId.Length > 128 || runId.Any(char.IsControl) ||
            evidence is not null && !StringComparer.Ordinal.Equals(runId, evidence.RunId))
            throw new ArgumentException("Expected a bounded capture run identifier.", nameof(runId));
        long reservation = captureBytes.Length;
        lock (_gate)
        {
            EnsureAvailable(runId);
            ReserveBytes(reservation);
        }
        bool reserved = true;
        try
        {
            var binding = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndPin(captureBytes, expectedCaptureSha256,
                context, cancellationToken);
            var snapshot = evidence is null ? binding.Snapshot : binding.Snapshot.BindCaptureRunEvidence(evidence);
            // The request envelope is a conservative retained-size bound for its cloned JSON graph.
            long retained = Math.Max(reservation, binding.RequestBytes.LongLength);
            var run = new CoreHlsCaptureRunV1(runId, snapshot.CaptureSha256, snapshot.SnapshotSha256, Guid.NewGuid())
            { Evidence = evidence };
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _reservedBytes -= reservation;
                reserved = false;
                EnsureAvailable(runId);
                ReserveBytes(retained);
                _reservedBytes -= retained;
                _retainedBytes += retained;
                _runs.Add(runId, (run, snapshot, retained));
            }
            return new(run, binding.RequestBytes, binding.RequestSha256, binding.Artifact);
        }
        finally
        {
            if (reserved)
                lock (_gate) _reservedBytes -= reservation;
        }
    }

    public CoreHlsCompilationRequestV1 CreateRequest(CoreHlsCaptureRunV1 run, CoreHlsRootV1 root,
        CoreHlsIntentV1 intent, CoreHlsTargetV1 target, ReadOnlyMemory<byte> canonicalCompanionJson,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CoreHlsCompilationSnapshotV1 snapshot;
        lock (_gate) snapshot = Resolve(run);
        var request = snapshot.CreateRequest(root, intent, target, canonicalCompanionJson);
        cancellationToken.ThrowIfCancellationRequested();
        return new(run, request.RequestBytes, request.Sha256, request.Artifact);
    }

    public void Release(CoreHlsCaptureRunV1 run)
    {
        lock (_gate)
        {
            Resolve(run);
            _retainedBytes -= _runs[run.RunId].Bytes;
            _runs.Remove(run.RunId);
        }
    }

    private CoreHlsCompilationSnapshotV1 Resolve(CoreHlsCaptureRunV1 run)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(run);
        if (run.RunId is null || !_runs.TryGetValue(run.RunId, out var entry) || entry.Run != run)
            throw new InvalidDataException("Capture run is missing or its lease or snapshot pins differ.");
        return entry.Snapshot;
    }

    private void EnsureAvailable(string runId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_runs.Count >= _capacity || _runs.ContainsKey(runId))
            throw new InvalidOperationException("Snapshot store full or capture run already bound.");
    }

    private void ReserveBytes(long bytes)
    {
        if (bytes < 0 || bytes > _maxRetainedBytes - _retainedBytes - _reservedBytes)
            throw new InvalidOperationException("Snapshot byte budget is exhausted.");
        _reservedBytes += bytes;
    }

    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _runs.Clear();
            _retainedBytes = 0;
        }
    }
}
