using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;
public enum LocalScalarResumeRefusalReason
{
    PolicyPinMismatch,
    ResultPinMismatch,
    InputPinMismatch,
    HostDeadlineUnavailable
}

/// <summary>The Local scalar checkpoint or resumed output failed a pinned comparison.</summary>
public class LocalScalarResumeRefusedException : IOException
{
    internal LocalScalarResumeRefusedException(Guid attemptId, LocalScalarResumeRefusalReason reason, string message)
        : base(message)
    {
        AttemptId = attemptId;
        Reason = reason;
    }

    public Guid AttemptId { get; }
    public LocalScalarResumeRefusalReason Reason { get; }
}

/// <summary>The selected Local scalar checkpoint was produced under a different resolved policy.</summary>
public sealed class LocalScalarResumePolicyMismatchException : LocalScalarResumeRefusedException
{
    internal LocalScalarResumePolicyMismatchException(Guid attemptId)
        : base(attemptId, LocalScalarResumeRefusalReason.PolicyPinMismatch,
            "The Local scalar checkpoint policy differs from the current Host policy.") { }
}

internal sealed record LocalScalarCheckpointInputs(string? SemanticSnapshotSha256, string? SymbolDigest,
    string? Profile, string ContextSha256, string CoreCliSha256, string CompilerSha256,
    string MSBuildSha256, string? ProducerSourceSnapshotSha256, string? PolicySha256, string? CompanionSha256);


/// <summary>Host-owned Local retention. This capability never authorizes a workspace write.</summary>
public sealed class LocalPublicationScope : IDisposable
{
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);
    private readonly CoreHlsCaptureEngineV1 _engine;
    private readonly Action _checkLive;
    public string? StagedWorkspace { get; }
    public delegate Task PublicationConsumer(ConfirmedPublicationContext context, Action revalidate, CancellationToken token);
    private readonly PublicationConsumer? _consumer;
    private int _disposed;
    private LocalRetainedRun? _run;
    internal sealed record StoreAdmission(Guid LeaseId, CoreHlsProjectPinV1 Revision, string CaptureSha256, string? PredecessorManifestSha256);
    internal sealed record PredecessorReadLease(Guid LeaseId, string ProjectId, CoreHlsLocalPublishedProject Publication,
        string BirSha256, string HwirSha256, DateTimeOffset InitialUntilUtc, DateTimeOffset UntilUtc,
        CoreHlsProjectPinV1 Revision);
    private StoreAdmission? _admission;
    private readonly object _leaseGate = new();
    private Guid? _cleanupLease;
    private PredecessorReadLease? _predecessorReadLease;
    private bool _predecessorReadLeaseStarted;
    private CoreHlsProjectPinV1? _effectivePredecessor;
    private int _admissionStarted;
    private int _authorizationStarted;
    private int _deliveryInProgress;
    // Access only under the interlocked delivery gate. An admission consumer may
    // have applied the view even when its acknowledgement failed.
    private Task? _deliveryOutcome;
    private CoreHlsProjectPinV1? _explicitlyRevokedAtRevision;
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _uncertainLeaseRevocation;
    private readonly CancellationToken _hostLifetime;
    private readonly Func<PublicationAuthorizationRequest, CancellationToken, Task<bool>>? _authorize;
    private PublicationAuthorizationRequest? _authorizedPublication;
    internal PublicationAuthorizationRequest? AuthorizedPublication => Volatile.Read(ref _authorizedPublication);
    internal StoreAdmission? Admission => Volatile.Read(ref _admission);
    internal void RefreshAdmissionRevision(CoreHlsProjectPinV1 revision)
    {
        lock (_leaseGate)
        {
            CheckLive();
            StoreAdmission admission = _admission ?? throw new InvalidOperationException("Local capture has not been admitted.");
            if (admission.Revision.Retention != revision.Retention)
                throw new CoreHlsPinConflictException(revision);
            Volatile.Write(ref _admission, admission with { Revision = revision });
        }
    }
    internal void CheckLeaseRenewalAllowed()
    {
        CheckLive();
        if (Volatile.Read(ref _authorizationStarted) != 0)
            throw new InvalidOperationException("Renew the Local lease before publication authorization.");
    }
    internal enum AuthorizationValidation { Registered, BeforeDecision, Confirm }

    private CoreHlsLocalPublicationRecoveryPin? _confirmedPublication;
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _uncertainPublication;

    internal void RequireKnownPublicationOutcome() => Volatile.Read(ref _uncertainPublication)?.Throw();
    internal CoreHlsLocalPublicationReceipt? ConfirmedPublication => Volatile.Read(ref _confirmedPublication)?.Proposal;

    internal CoreHlsLocalPublicationReceipt CommitPublication(PublicationAuthorizationRequest authorization,
        Func<CoreHlsLocalPublicationRecoveryPin> commit) =>
        CommitWhileLive(() =>
        {
            if (!ReferenceEquals(AuthorizedPublication, authorization) || ConfirmedPublication is not null)
                throw new InvalidDataException("A Local commit requires the original uncommitted authorization.");
            RequireKnownPublicationOutcome();
            try
            {
                var receipt = commit();
                // Teardown must not advance the exact head needed for receipt recovery.
                // Revocation is in-process; the durable lease expires at its original deadline.
                _cleanupLease = null;
                Volatile.Write(ref _confirmedPublication, receipt);
                return receipt.Proposal;
            }
            catch (CoreHlsAdvanceUncertainException pending)
            {
                Volatile.Write(ref _uncertainPublication,
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pending));
                throw;
            }
        });

    // The workspace lock is already held. Dispose releases this gate before
    // acquiring the workspace lock for durable cleanup.
    internal T CommitWhileLive<T>(Func<T> commit)
    {
        lock (_leaseGate)
        {
            CheckLive();
            try { return commit(); }
            catch (CoreHlsAdvanceUncertainException)
            {
                // Preserve the proposed revision for exact readback. The store
                // can expire the lease at its original deadline.
                _cleanupLease = null;
                throw;
            }
        }
    }

    internal void RegisterLeaseCleanup(Guid lease)
    {
        lock (_leaseGate)
        {
            CheckLive();
            if (lease == Guid.Empty || _cleanupLease.HasValue)
                throw new InvalidOperationException("Local cleanup identity is single-use.");
            _cleanupLease = lease;
        }
    }

    internal LocalPublicationScope(CoreHlsCaptureEngineV1 engine, string projectId, Guid claimId,
        LocalCompilerHost.Scope origin, DateTimeOffset deadlineUtc, Action checkLive, CancellationToken token,
        Func<PublicationAuthorizationRequest, CancellationToken, Task<bool>>? authorize, string? stagedWorkspace, PublicationConsumer? consumer)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (claimId == Guid.Empty || origin.InvocationId == Guid.Empty || origin.AttemptId == Guid.Empty)
            throw new ArgumentException("Publication requires the original claim and Host attempt.");
        _engine = engine;
        _checkLive = checkLive;
        _authorize = authorize;
        StagedWorkspace = stagedWorkspace;
        _consumer = consumer;
        _hostLifetime = token;
        Origin = origin;
        DeadlineUtc = deadlineUtc;
        ClaimId = claimId;
        checkLive();
        Predecessor = engine.ReadLocalPredecessor(projectId, token);
        _effectivePredecessor = Predecessor;
        checkLive();
    }

    public LocalCompilerHost.Scope Origin { get; }
    public DateTimeOffset DeadlineUtc { get; }
    public Guid ClaimId { get; }
    public CoreHlsProjectPinV1 Predecessor { get; }
    /// <summary>The authenticated ledger revision after this scope's read-lease operations.</summary>
    internal CoreHlsProjectPinV1 EffectivePredecessor
    {
        get { lock (_leaseGate) return _effectivePredecessor ?? Predecessor; }
    }
    internal PredecessorReadLease? ActivePredecessorReadLease
    {
        get { lock (_leaseGate) return _predecessorReadLease; }
    }

    internal void RecordPredecessorReadLease(PredecessorReadLease lease, CoreHlsProjectPinV1 expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_leaseGate)
        {
            CheckLive();
            if (_predecessorReadLease is not null || EffectiveRevisionUnsafe() != expectedRevision ||
                lease.LeaseId == Guid.Empty || lease.ProjectId != Predecessor.ProjectId ||
                lease.Publication.Generation <= 0 || !IsSha256Pin(lease.Publication.CaptureSha256) ||
                !IsSha256Pin(lease.BirSha256) || !IsSha256Pin(lease.HwirSha256) ||
                lease.InitialUntilUtc.Offset != TimeSpan.Zero || lease.UntilUtc.Offset != TimeSpan.Zero ||
                lease.InitialUntilUtc > lease.UntilUtc || lease.UntilUtc > DeadlineUtc ||
                !SamePredecessorIdentity(expectedRevision, lease.Revision))
                throw new InvalidDataException("Invalid or changed Host predecessor read lease.");
            _predecessorReadLease = lease;
            Volatile.Write(ref _effectivePredecessor, lease.Revision);
        }
    }

    internal void RefreshPredecessorReadLease(PredecessorReadLease expected, DateTimeOffset renewedUntilUtc,
        CoreHlsProjectPinV1 revision)
    {
        lock (_leaseGate)
        {
            CheckLive();
            if (!ReferenceEquals(_predecessorReadLease, expected) || renewedUntilUtc.Offset != TimeSpan.Zero ||
                renewedUntilUtc <= expected.UntilUtc || renewedUntilUtc > DeadlineUtc ||
                !SamePredecessorIdentity(expected.Revision, revision))
                throw new CoreHlsPinConflictException(revision);
            _predecessorReadLease = expected with { UntilUtc = renewedUntilUtc, Revision = revision };
            Volatile.Write(ref _effectivePredecessor, revision);
        }
    }

    internal void CompletePredecessorReadLease(PredecessorReadLease expected, CoreHlsProjectPinV1 revision)
    {
        lock (_leaseGate)
        {
            CheckLive();
            if (!ReferenceEquals(_predecessorReadLease, expected) ||
                !SamePredecessorIdentity(expected.Revision, revision))
                throw new CoreHlsPinConflictException(revision);
            _predecessorReadLease = null;
            Volatile.Write(ref _effectivePredecessor, revision);
        }
    }

    private CoreHlsProjectPinV1 EffectiveRevisionUnsafe() => _effectivePredecessor ?? Predecessor;
    private static bool IsSha256Pin(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
    private static bool SamePredecessorIdentity(CoreHlsProjectPinV1 left, CoreHlsProjectPinV1 right) =>
        left.Schema == right.Schema && left.ProjectId == right.ProjectId && left.Generation == right.Generation &&
        left.Retention == right.Retention;

    /// <summary>Host-owned admission facts. This is not an applied-run or project commit confirmation.</summary>
    public LocalAdmissionContext ReadAdmissionContext(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        if (Admission is not { } admission)
            throw new InvalidOperationException("Admission has not been confirmed.");
        _engine.VerifyLocalCapture(this, lifetime.Token);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        if (Admission is { } current && !ReferenceEquals(current, admission))
            throw new CoreHlsPinConflictException(current.Revision);
        return new(Origin.InvocationId, Origin.AttemptId, ClaimId, admission.LeaseId, Origin.RequestSha256, DeadlineUtc,
            Predecessor, admission.Revision, admission.CaptureSha256, RetainedRun.Compilation) { PolicySha256 = RetainedRun.PolicySha256,
                HostExecution = RetainedRun.HostExecution,
                VerifiedAdmissionChecks = _hostLifetime.CanBeCanceled
                    ? ["identity", "integrity", "freshness", "cancellation"]
                    : ["identity", "integrity", "freshness"],
                PredecessorManifestSha256 = admission.PredecessorManifestSha256 };
    }

    public sealed record StagedPublicationDocuments(ReadOnlyMemory<byte> Policy, ReadOnlyMemory<byte> Session,
        ReadOnlyMemory<byte> Execution, ReadOnlyMemory<byte> Result, ReadOnlyMemory<byte> AppliedRunManifest,
        ReadOnlyMemory<byte> WorkspaceManifest);

    public sealed record PublicationDocument(ImmutableArray<byte> Bytes, string Sha256);

    public sealed record PublicationAuthorizationRequest(LocalAdmissionContext Admission, PublicationDocument Policy,
        PublicationDocument Session, PublicationDocument Execution, PublicationDocument Result,
        PublicationDocument AppliedRunManifest, PublicationDocument WorkspaceManifest,
        PublicationDocument RuntimeInventory, PublicationDocument IsolationReceipt, PublicationDocument Compilation,
        PublicationDocument ProducerProvenance)
    {
        internal ExpectedLocalSelection? HostRequested { get; init; }
    }

    /// <summary>The original Host explicitly revoked this admitted Local lease before CAS.</summary>
    public sealed class LocalPublicationLeaseRevokedException(Guid attemptId, Guid claimId, Guid leaseId,
        CoreHlsProjectPinV1 authorityRevision)
        : IOException("The original Host revoked the Local admission lease before publication commit.")
    {
        public Guid AttemptId { get; } = attemptId;
        public Guid ClaimId { get; } = claimId;
        public Guid LeaseId { get; } = leaseId;
        public CoreHlsProjectPinV1 AuthorityRevision { get; } = authorityRevision;
    }

    /// <summary>Atomically revokes this exact authorized Local lease under the Host authority lock.
    /// It refuses if the original attempt already committed or its outcome is uncertain.</summary>
    public CoreHlsProjectPinV1 RevokeAuthorizedLocalLease(PublicationAuthorizationRequest authorization,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        if (!ReferenceEquals(AuthorizedPublication, authorization))
            throw new InvalidDataException("Lease revocation requires the original confirmed Host authorization.");
        return _engine.RevokeAuthorizedLocalLease(this, authorization, lifetime.Token);
    }

    internal CoreHlsProjectPinV1 CommitAuthorizedLeaseRevocation(PublicationAuthorizationRequest authorization,
        Func<CoreHlsProjectPinV1> commit)
    {
        lock (_leaseGate)
        {
            CheckLive();
            _uncertainLeaseRevocation?.Throw();
            if (!ReferenceEquals(AuthorizedPublication, authorization) || ConfirmedPublication is not null)
                throw new InvalidOperationException("Lease revocation requires the original uncommitted Host authorization.");
            try
            {
                CoreHlsProjectPinV1 revision = commit();
                Volatile.Write(ref _explicitlyRevokedAtRevision, revision);
                return revision;
            }
            catch (CoreHlsAdvanceUncertainException pending)
            {
                // Do not let Dispose turn an ambiguous explicit revoke into a
                // second mutation attempt. Leave recovery or bounded expiry in charge.
                _cleanupLease = null;
                _uncertainLeaseRevocation = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pending);
                throw;
            }
        }
    }

    internal void RequireNotExplicitlyRevoked()
    {
        Volatile.Read(ref _uncertainLeaseRevocation)?.Throw();
        if (Volatile.Read(ref _explicitlyRevokedAtRevision) is { } revision)
            throw new LocalPublicationLeaseRevokedException(Origin.AttemptId, ClaimId,
                Admission?.LeaseId ?? Guid.Empty, revision);
    }

    /// <summary>Records a one-shot decision for exact staged documents under the live Host scope.</summary>
    public async Task<PublicationAuthorizationRequest> AuthorizePublicationClaimAsync(
        StagedPublicationDocuments documents, CancellationToken token)
    {
        var authorize = _authorize ?? throw new InvalidOperationException("Local Host publication authority is unavailable.");
        if (_consumer is null) throw new InvalidOperationException("The Host has no bound publication consumer.");
        if (StagedWorkspace is null || !Path.IsPathFullyQualified(StagedWorkspace) ||
            Path.GetFullPath(StagedWorkspace) != StagedWorkspace)
            throw new InvalidOperationException("Local Host has no canonical staging workspace.");
        token.ThrowIfCancellationRequested();
        CheckLive();
        ArgumentNullException.ThrowIfNull(documents);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        var live = lifetime.Token;
        PublicationDocument Own(ReadOnlyMemory<byte> source, int maximum = 65_536)
        {
            live.ThrowIfCancellationRequested();
            if (source.Length < 2 || source.Length > maximum)
                throw new InvalidDataException("Local publication document exceeds bounds.");
            var bytes = ImmutableArray.Create(source.Span);
            if (bytes[0] != (byte)'{' || bytes[^1] != (byte)'}')
                throw new InvalidDataException("Local publication document has bytes outside its JSON object.");
            try { _ = StrictUtf8.GetCharCount(bytes.AsSpan()); }
            catch (System.Text.DecoderFallbackException error)
            {
                throw new InvalidDataException("Local publication document is not valid UTF-8.", error);
            }
            return new(bytes, Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan())));
        }

        var policy = Own(documents.Policy);
        var session = Own(documents.Session);
        var execution = Own(documents.Execution);
        var result = Own(documents.Result);
        var applied = Own(documents.AppliedRunManifest);
        var workspace = Own(documents.WorkspaceManifest, 4 * 1024 * 1024);
        var admission = ReadAdmissionContext(live);
        if (admission.HostExecution is not { } host ||
            admission.Compilation.VerifiedSnapshotRequestSha256 != host.SnapshotRequestSha256 ||
            admission.Compilation.CompilationTrace is null)
            throw new InvalidDataException("Local publication requires exact Core compilation input and stage bindings.");

        await VerifyApprovedScalarSelectionAsync(admission, live).ConfigureAwait(false);
        string attemptName = Origin.AttemptId.ToString("N");
        var inventory = await ReadEvidenceAsync(attemptName + ".runtime-inventory.json", host.RuntimeInventorySha256, 4 * 1024 * 1024, live).ConfigureAwait(false);
        var isolation = await ReadEvidenceAsync(attemptName + ".isolation.json", host.IsolationReceiptSha256, 8192, live).ConfigureAwait(false);
        JsonDocument ParseHostObservation(PublicationDocument document, string schema, int maximumDepth)
        {
            live.ThrowIfCancellationRequested();
            var parsed = JsonDocument.Parse(document.Bytes.AsMemory(),
                new JsonDocumentOptions { MaxDepth = maximumDepth, AllowDuplicateProperties = false });
            try
            {
                var observation = parsed.RootElement;
                if (observation.GetProperty("schema").GetString() != schema ||
                    observation.GetProperty("attemptId").GetGuid() != admission.AttemptId ||
                    observation.GetProperty("invocationId").GetGuid() != admission.InvocationId ||
                    observation.GetProperty("intentSha256").GetString() != admission.IntentSha256)
                    throw new InvalidDataException("Local observation differs from the admitted Host attempt.");
                return parsed;
            }
            catch
            {
                parsed.Dispose();
                throw;
            }
        }

        using (var runtimeJson = ParseHostObservation(inventory, "hardwarebridge/local-runtime-inventory/v1", 16))
        {
            if (runtimeJson.RootElement.GetProperty("closure").GetString() != "Incomplete")
                throw new InvalidDataException("Unsupported Local runtime inventory closure.");
        }
        using (var isolationJson = ParseHostObservation(isolation, "hardwarebridge/local-isolation-observation/v1", 8))
        {
            if (!isolationJson.RootElement.GetProperty("deadlineUtc").TryGetDateTimeOffset(out var observedDeadline) ||
                observedDeadline.Offset != TimeSpan.Zero || observedDeadline != admission.DeadlineUtc)
                throw new InvalidDataException("Local isolation deadline differs from the admitted Host attempt.");
        }
        var compilation = await ReadEvidenceAsync("scalar-stage.json", host.CandidateResultSha256, 65_536, live).ConfigureAwait(false);
        var provenance = await ReadEvidenceAsync(null, host.ProducerProvenanceSha256, 65_536, live).ConfigureAwait(false);
        using (var provenanceJson = JsonDocument.Parse(provenance.Bytes.AsMemory(),
            new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false }))
        {
            var producer = provenanceJson.RootElement;
            if (producer.ValueKind != JsonValueKind.Object || producer.EnumerateObject().Count() != 3 ||
                producer.GetProperty("schema").GetString() != "hardwarebridge/local-producer-provenance/v1" ||
                producer.GetProperty("producerImageSha256").GetString() != host.CoreCliSha256 ||
                host.ProducerSourceSnapshotSha256 is null ||
                producer.GetProperty("producerSourceSnapshotSha256").GetString() != host.ProducerSourceSnapshotSha256)
                throw new InvalidDataException("Local producer provenance differs from the admitted Host execution.");
        }
        // Read selection from the Host-pinned policy retained before compilation.
        // The staged policy bytes are verified separately against that pin.
        var hostPolicy = await ReadEvidenceAsync(null, admission.PolicySha256, 65_536, live).ConfigureAwait(false);
        using var frozenPolicy = JsonDocument.Parse(hostPolicy.Bytes.AsMemory(),
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        var selection = frozenPolicy.RootElement;
        string ReadSelection(string field) => selection.GetProperty(field).GetString() ??
            throw new InvalidDataException("Missing frozen Host policy selection.");
        var request = new PublicationAuthorizationRequest(admission, policy, session, execution,
            result, applied, workspace, inventory, isolation, compilation, provenance)
        {
            HostRequested = new(ReadSelection("mode"), ReadSelection("profile"),
                ReadSelection("requirementsVersion"), [])
        };
        ValidateManifestBinding(request, live);
        CheckBinding(ClaimId, Origin, live);
        lock (_leaseGate)
        {
            CheckBinding(ClaimId, Origin, live);
            if (Admission is { } current && current.Revision != admission.AdmittedRevision)
                throw new CoreHlsPinConflictException(current.Revision);
            if (_authorizationStarted != 0)
                throw new InvalidOperationException("Local publication claim authorization is single-use.");
            Volatile.Write(ref _authorizationStarted, 1);
        }
        _engine.ValidateLocalPublicationScope(this, ClaimId, Origin, live, request, AuthorizationValidation.BeforeDecision);
        if (!await authorize(request, live).WaitAsync(live).ConfigureAwait(false))
            throw new InvalidOperationException("Host refused the Local publication claim.");
        _engine.ValidateLocalPublicationScope(this, ClaimId, Origin, live, request, AuthorizationValidation.Confirm);
        return request;
    }

    private static void ValidateManifestBinding(PublicationAuthorizationRequest request, CancellationToken token)
    {
        const string prefix = "csharp-hls-applied-run-";
        const string manifestId = prefix + "manifest-v2";
        const string designId = "csharp-hls-design-index";
        var options = new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false };

        try
        {
            using var inner = JsonDocument.Parse(request.AppliedRunManifest.Bytes.AsMemory(), options);
            using var outer = JsonDocument.Parse(request.WorkspaceManifest.Bytes.AsMemory(), options);
            var manifest = inner.RootElement;
            var workspace = outer.RootElement;
            if (manifest.GetProperty("schema").GetString() != "circuitweave.csharp-hls-applied-run-manifest/v2" ||
                manifest.EnumerateObject().Count() != 7 ||
                workspace.GetProperty("schemaVersion").GetString() != "cwstudio.project/v1" ||
                workspace.GetProperty("projectId").GetString() != request.Admission.Predecessor.ProjectId)
                throw new InvalidDataException("Local publication manifest or project differs from the issued scope.");

            string Pin(string name)
            {
                string? pin = manifest.GetProperty(name).GetString();
                if (pin is not { Length: 64 } || !pin.All(char.IsAsciiHexDigitLower))
                    throw new InvalidDataException("Local applied-run manifest has an invalid pin.");
                return pin;
            }

            string design = Pin("designSetSha256");
            if (Pin("sessionSha256") != request.Session.Sha256 || Pin("policySha256") != request.Policy.Sha256 ||
                Pin("executionSha256") != request.Execution.Sha256 || Pin("resultSha256") != request.Result.Sha256)
                throw new InvalidDataException("Local applied-run document differs from its manifest pin.");
            string inventory = Pin("runtimeInventorySha256");
            if (inventory != request.Admission.HostExecution?.RuntimeInventorySha256)
                throw new InvalidDataException("Local runtime inventory differs from the issued Host observation.");
            using var policy = JsonDocument.Parse(request.Policy.Bytes.AsMemory(), options);
            using var session = JsonDocument.Parse(request.Session.Bytes.AsMemory(), options);
            using var execution = JsonDocument.Parse(request.Execution.Bytes.AsMemory(), options);
            using var result = JsonDocument.Parse(request.Result.Bytes.AsMemory(), options);
            var admission = request.Admission;
            string deadline = admission.DeadlineUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
                System.Globalization.CultureInfo.InvariantCulture);
            static bool Matches(JsonElement document, string name, string? expected) =>
                expected is not null && document.GetProperty(name).GetString() == expected;

            if (!Matches(session.RootElement, "schema", "circuitweave.csharp-hls-applied-run-session/v2") ||
                !Matches(session.RootElement, "invocationId", admission.InvocationId.ToString("N")) ||
                !Matches(session.RootElement, "attemptId", admission.AttemptId.ToString("N")) ||
                !Matches(session.RootElement, "requestSha256", admission.IntentSha256) ||
                !Matches(session.RootElement, "snapshotSha256", admission.Compilation.SemanticSnapshotSha256) ||
                !Matches(session.RootElement, "semanticProfile", admission.Compilation.SemanticProfile) ||
                !Matches(session.RootElement, "producerImageSha256", admission.HostExecution?.CoreCliSha256) ||
                !Matches(session.RootElement, "producerSourceSnapshotSha256", admission.HostExecution?.ProducerSourceSnapshotSha256) ||
                !Matches(session.RootElement, "runtimeInventorySha256", inventory) ||
                session.RootElement.GetProperty("predecessorManifestSha256").GetString() != admission.PredecessorManifestSha256 ||
                !Matches(session.RootElement, "deadlineUtc", deadline) ||
                !Matches(session.RootElement, "policySha256", request.Policy.Sha256) ||
                !Matches(execution.RootElement, "schema", "circuitweave.csharp-hls-applied-run-execution/v2") ||
                !Matches(execution.RootElement, "sessionSha256", request.Session.Sha256) ||
                !Matches(execution.RootElement, "runtimeInventorySha256", inventory) ||
                !Matches(execution.RootElement, "compilationSha256", admission.HostExecution?.CandidateResultSha256) ||
                !Matches(execution.RootElement, "isolationReceiptSha256", admission.HostExecution?.IsolationReceiptSha256) ||
                !Matches(result.RootElement, "schema", "circuitweave.csharp-hls-applied-run-result/v2") ||
                !Matches(result.RootElement, "executionSha256", request.Execution.Sha256) ||
                !Matches(result.RootElement, "authority", "Local") ||
                !Matches(result.RootElement, "publication", "PendingCommit"))
                throw new InvalidDataException("Local applied-run documents differ from the live admission.");

            if (request.Policy.Sha256 != request.Admission.PolicySha256 ||
                design != request.Admission.Compilation.DesignIndexSha256)
                throw new InvalidDataException("Local publication policy or design set differs from admission.");

            ValidateAssessment(policy.RootElement, session.RootElement, execution.RootElement, result.RootElement, token);

            var pins = new Dictionary<string, (string Sha256, int? Length)>(StringComparer.Ordinal)
            {
                [prefix + "session-v2"] = (request.Session.Sha256, request.Session.Bytes.Length),
                [prefix + "policy-v2"] = (request.Policy.Sha256, request.Policy.Bytes.Length),
                [prefix + "execution-v2"] = (request.Execution.Sha256, request.Execution.Bytes.Length),
                [prefix + "result-v2"] = (request.Result.Sha256, request.Result.Bytes.Length),
                [manifestId] = (request.AppliedRunManifest.Sha256, request.AppliedRunManifest.Bytes.Length),
                [designId] = (design, null)
            };
            var compilation = request.Admission.Compilation;
            if (compilation.DesignArtifactId is not { } hardwareId || compilation.HwirArtifactSha256 is not { } hardwareSha ||
                !pins.TryAdd(hardwareId, (hardwareSha, null)))
                throw new InvalidDataException("Missing or ambiguous Local HWIR artifact pin.");
            var artifacts = workspace.GetProperty("artifacts");
            if (artifacts.GetArrayLength() > 152)
                throw new InvalidDataException("Local workspace manifest exceeds its artifact bound.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var artifact in artifacts.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string? id = artifact.GetProperty("id").GetString();
                if (id is null || !ids.Add(id))
                    throw new InvalidDataException("Ambiguous Local workspace artifact identity.");
                if (!pins.Remove(id, out var expected))
                {
                    if (id.StartsWith(prefix, StringComparison.Ordinal))
                        throw new InvalidDataException("Unexpected Local applied-run artifact in the staged manifest.");
                    continue;
                }
                long length = artifact.GetProperty("byteLength").GetInt64();
                string kind = id == hardwareId ? "hardwareIr" : "candidateRunProvenance";
                int maximum = id == hardwareId ? 32 * 1024 * 1024 : id == designId ? 2 * 1024 * 1024 : 65_536;
                if (artifact.GetProperty("sha256").GetString() != expected.Sha256 ||
                    artifact.GetProperty("kind").GetString() != kind ||
                    length < 2 || length > maximum ||
                    expected.Length is { } exact && length != exact)
                    throw new InvalidDataException("Local workspace artifact differs from its manifest pin.");
            }
            if (pins.Count != 0)
                throw new InvalidDataException("Local workspace manifest is missing draft 1 artifacts.");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Invalid Local publication manifest.", error);
        }
    }

    private static void ValidateAssessment(JsonElement policy, JsonElement session, JsonElement execution,
        JsonElement result, CancellationToken token)
    {
        if (policy.EnumerateObject().Count() != 7 || session.EnumerateObject().Count() != 13 ||
            execution.EnumerateObject().Count() != 6 || result.EnumerateObject().Count() != 9 ||
            policy.GetProperty("schema").GetString() != "circuitweave.csharp-hls-applied-run-policy/v2")
            throw new InvalidDataException("Invalid Local draft 1 policy or result shape.");
        string? mode = policy.GetProperty("mode").GetString();
        string? profile = policy.GetProperty("profile").GetString();
        var predecessor = session.GetProperty("predecessorManifestSha256");
        if (mode is not ("Prototype" or "Engineering" or "Qualification") ||
            profile is not ("Standard" or "ExtendedLocal") ||
            policy.GetProperty("requirementsVersion").GetString() != "1" ||
            policy.GetProperty("providerIds").GetArrayLength() != 0 ||
            predecessor.ValueKind != JsonValueKind.Null &&
                (predecessor.GetString() is not { Length: 64 } pin || !pin.All(char.IsAsciiHexDigitLower)))
            throw new InvalidDataException("Unsupported Local draft 1 selection or predecessor.");

        void MatchSelection(JsonElement selection)
        {
            if (selection.EnumerateObject().Count() != 4 ||
                selection.GetProperty("mode").GetString() != mode ||
                selection.GetProperty("profile").GetString() != profile ||
                selection.GetProperty("requirementsVersion").GetString() != "1" ||
                selection.GetProperty("providerIds").GetArrayLength() != 0)
                throw new InvalidDataException("Local applied-run selection differs from the frozen policy.");
        }

        MatchSelection(session.GetProperty("requested"));
        MatchSelection(result.GetProperty("applied"));
        var required = ReadPolicyIds(policy.GetProperty("requiredChecks"));
        var observations = ReadPolicyIds(policy.GetProperty("declaredObservations"));
        var declared = new HashSet<string>(required, StringComparer.Ordinal);
        declared.UnionWith(observations);
        var checks = execution.GetProperty("checks");
        if (required.Count == 0 || (profile == "Standard" && observations.Count != 0) ||
            checks.GetArrayLength() > 128 || checks.GetArrayLength() != declared.Count)
            throw new InvalidDataException("Local checks differ from the frozen policy bounds.");

        bool complete = true;
        foreach (var check in checks.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string? id = check.GetProperty("id").GetString();
            string? outcome = check.GetProperty("outcome").GetString();
            var reason = check.GetProperty("reasonCode");
            bool passed = outcome == "Passed";
            if (check.EnumerateObject().Count() != 3 || id is null || !declared.Remove(id) ||
                outcome is not ("Passed" or "Failed" or "NotRun") ||
                (passed ? reason.ValueKind != JsonValueKind.Null : reason.GetString() is not { Length: > 0 and <= 256 }) ||
                (!passed && required.Contains(id)))
                throw new InvalidDataException("An applied-run check is invalid or mandatory evidence is missing.");
            complete &= passed;
        }

        string qualification = mode == "Qualification" ? "NotRun" : "NotRequested";
        if (result.GetProperty("compilation").GetString() != "CandidateOnly" ||
            result.GetProperty("verification").GetString() != "Passed" ||
            result.GetProperty("evidence").GetString() != (complete ? "Complete" : "Incomplete") ||
            result.GetProperty("qualification").GetString() != qualification)
            throw new InvalidDataException("Local result status differs from the declared checks.");
    }

    private static HashSet<string> ReadPolicyIds(JsonElement rows)
    {
        if (rows.GetArrayLength() > 128)
            throw new InvalidDataException("Local policy exceeds the check limit.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
            if (row.GetString() is not { Length: > 0 and <= 256 } id || !ids.Add(id))
                throw new InvalidDataException("Invalid or duplicate Local policy check identity.");
        return ids;
    }

    // Called under AuthorityLock after validating the exact admitted capture and revision.
    internal void ConfirmAuthorization(PublicationAuthorizationRequest authorization, CancellationToken token)
    {
        lock (_leaseGate)
        {
            CheckBinding(authorization.Admission.ClaimId, Origin, token);
            Volatile.Write(ref _authorizedPublication, authorization);
        }
    }

    // The trusted Host provides its admission consumer before enabling the mutation path.
    public async Task<CoreHlsLocalPublicationReceipt> CommitAndDeliverAuthorizedPublicationAsync(
        PublicationAuthorizationRequest authorization, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (_consumer is null) throw new InvalidOperationException("The Host has no bound publication consumer.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        var live = lifetime.Token;
        CoreHlsLocalPublicationReceipt receipt;
        try
        {
            receipt = _engine.LocalPublicationOutcome(this, authorization, advance: true, live);
        }
        catch (CoreHlsAdvanceUncertainException pending) when (
            pending.LocalPublicationRecovery is not null &&
            ReferenceEquals(Volatile.Read(ref _uncertainPublication)?.SourceException, pending) &&
            ReferenceEquals(AuthorizedPublication, authorization) && !live.IsCancellationRequested)
        {
            try
            {
                return await ReconcileAndDeliverAuthorizedPublicationAsync(authorization, live)
                    .ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException && ConfirmedPublication is null)
            {
                if (!ReferenceEquals(failure, pending))
                    pending.Data["CircuitWeave.HardwareBridge.LocalPublicationRecoveryFailure"] = failure;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pending).Throw();
                throw;
            }
        }
        try
        {
            await DeliverConfirmedCommitAsync(live).ConfigureAwait(false);
            return receipt;
        }
        catch (Exception failure)
        {
            // Cancellation can arrive after CAS but before delivery enters its callback.
            PreserveConfirmedPublication(failure);
            throw;
        }
    }

    /// <summary>Reconcile this scope's original uncertain commit and deliver the confirmed result.</summary>
    public async Task<CoreHlsLocalPublicationReceipt> ReconcileAndDeliverAuthorizedPublicationAsync(
        PublicationAuthorizationRequest authorization, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (_consumer is null) throw new InvalidOperationException("The Host has no bound publication consumer.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        var live = lifetime.Token;
        CheckBinding(ClaimId, Origin, live);
        if (!ReferenceEquals(AuthorizedPublication, authorization) || StagedWorkspace is not { } workspace ||
            Volatile.Read(ref _uncertainPublication)?.SourceException is not CoreHlsAdvanceUncertainException
                { LocalPublicationRecovery: { } recovery })
            throw new InvalidOperationException("The scope has no matching uncertain publication to reconcile.");

        // A recovery pin can drive prepared-ledger promotion. Bind it to
        // this live admission before handing it to the store.
        var admitted = Admission ?? throw new InvalidOperationException("Local admission has not been confirmed.");
        var proposal = recovery.Proposal;
        var publication = proposal.Publication;
        if (proposal.ProjectId != Predecessor.ProjectId ||
            publication.InvocationId != Origin.InvocationId || publication.AttemptId != Origin.AttemptId ||
            publication.ClaimId != ClaimId || publication.IntentSha256 != Origin.RequestSha256 ||
            publication.LeaseId != admitted.LeaseId || publication.LeaseDeadlineUtcTicks != DeadlineUtc.UtcTicks ||
            publication.CaptureSha256 != admitted.CaptureSha256 ||
            publication.ScalarCheckpointCaptureSha256 != RetainedRun.Compilation.ScalarCheckpointOrigin?.CaptureSha256 ||
            publication.PredecessorManifestSha256 != admitted.PredecessorManifestSha256 ||
            publication.AppliedRunManifestSha256 != authorization.AppliedRunManifest.Sha256 ||
            publication.WorkspaceManifestSha256 != authorization.WorkspaceManifest.Sha256)
            throw new InvalidDataException("Local recovery pin differs from the original Host admission or authorization.");

        void VerifyLiveRecovery()
        {
            CheckBinding(ClaimId, Origin, live);
            if (!ReferenceEquals(Admission, admitted) || !ReferenceEquals(AuthorizedPublication, authorization))
                throw new InvalidDataException("Local admission or authorization changed during recovery.");
        }

        var receipt = _engine.ReconcileLiveLocalPublication(recovery, workspace,
            authorization.WorkspaceManifest.Bytes.AsMemory(), authorization.Admission, VerifyLiveRecovery, live);
        lock (_leaseGate)
        {
            if (receipt != recovery.Proposal || !ReferenceEquals(AuthorizedPublication, authorization))
                throw new InvalidDataException("Reconciled receipt differs from the original publication.");
            Volatile.Write(ref _confirmedPublication, recovery);
            Volatile.Write(ref _uncertainPublication, null);
        }
        try
        {
            await DeliverConfirmedCommitAsync(live).ConfigureAwait(false);
            return receipt;
        }
        catch (Exception failure)
        {
            PreserveConfirmedPublication(failure);
            throw;
        }
    }

    public sealed record ExpectedDocumentPins(string Policy, string Session, string Execution, string Result,
        string Manifest, string Commit);

    public sealed record ExpectedLocalSelection(string Mode, string Profile, string RequirementsVersion,
        ImmutableArray<string> ProviderIds);

    public sealed record ExpectedPublicationContext(ExpectedDocumentPins Documents,
        Guid InvocationId, Guid AttemptId, Guid ClaimId, ExpectedLocalSelection Requested,
        string RequestSha256, string SnapshotSha256, string SemanticProfile, string ProducerImageSha256,
        string ProducerSourceSnapshotSha256, string RuntimeInventorySha256, string CompilationSha256,
        string IsolationReceiptSha256, string DesignSetSha256, string WorkspaceManifestSha256,
        string? PredecessorManifestSha256, DateTimeOffset DeadlineUtc, string LedgerSha256, long Generation)
    {
        public string AuthorityScope => "Local";
        public bool CommitConfirmed => true;
    }

    public sealed record ConfirmedPublicationContext(PublicationAuthorizationRequest Authorization,
        CoreHlsLocalPublicationReceipt Receipt, PublicationDocument Commit, ExpectedPublicationContext Expected);

    /// <summary>Read the draft 1 commit document without advancing the workspace or minting a lease.</summary>
    public ConfirmedPublicationContext ReadConfirmedCommit(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        CheckLive();
        var authorization = AuthorizedPublication ??
            throw new InvalidOperationException("The live Host has no confirmed Local publication decision.");
        var receipt = _engine.LocalPublicationOutcome(this, authorization, advance: false, lifetime.Token);
        var publication = receipt.Publication;
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "circuitweave.csharp-hls-applied-run-commit/v2",
            attemptId = publication.AttemptId.ToString("N"),
            claimId = publication.ClaimId.ToString("N"),
            predecessorManifestSha256 = publication.PredecessorManifestSha256,
            manifestSha256 = publication.AppliedRunManifestSha256,
            generation = receipt.AuthorityGeneration ?? publication.Generation,
            ledgerSha256 = receipt.LedgerSha256
        });
        var commit = new PublicationDocument(ImmutableArray.Create(raw.AsSpan()),
            Convert.ToHexStringLower(SHA256.HashData(raw)));
        var admission = authorization.Admission;
        var execution = admission.HostExecution ?? throw new InvalidDataException("Missing Local Host execution facts.");
        var requested = authorization.HostRequested ??
            throw new InvalidDataException("Missing frozen Host policy selection.");
        static string Required(string? pin) => pin ?? throw new InvalidDataException("Missing confirmed Local context value.");
        var expected = new ExpectedPublicationContext(
            new(Required(admission.PolicySha256), authorization.Session.Sha256, authorization.Execution.Sha256,
                authorization.Result.Sha256, publication.AppliedRunManifestSha256, commit.Sha256),
            admission.InvocationId, admission.AttemptId, admission.ClaimId, requested,
            admission.IntentSha256, admission.Compilation.SemanticSnapshotSha256, Required(admission.Compilation.SemanticProfile),
            execution.CoreCliSha256, Required(execution.ProducerSourceSnapshotSha256), Required(execution.RuntimeInventorySha256),
            execution.CandidateResultSha256, Required(execution.IsolationReceiptSha256), Required(admission.Compilation.DesignIndexSha256),
            publication.WorkspaceManifestSha256, admission.PredecessorManifestSha256, admission.DeadlineUtc,
            receipt.LedgerSha256, receipt.AuthorityGeneration ?? publication.Generation);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        return new(authorization, receipt, commit, expected);
    }

    /// <summary>Deliver the confirmed document set under the original Host lifetime.
    /// The consumer revalidates the original ticket immediately before admission.
    /// Sequential callers revalidate the confirmed authority and observe the first
    /// delivery outcome, including failure. Concurrent or recursive calls are refused.</summary>
    public async Task DeliverConfirmedCommitAsync(CancellationToken token = default)
    {
        var admit = _consumer ?? throw new InvalidOperationException("The Host has no bound publication consumer.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        var live = lifetime.Token;
        CheckBinding(ClaimId, Origin, live);
        if (Interlocked.CompareExchange(ref _deliveryInProgress, 1, 0) != 0)
            throw new InvalidOperationException("Local publication delivery is already in progress.");
        try
        {
            // Always check the current ledger, lease and staged bytes. A cached
            // outcome grants no right to reopen a stale or revoked publication.
            var context = ReadConfirmedCommit(live);
            CheckBinding(ClaimId, Origin, live);
            _deliveryOutcome ??= DeliverOnceAsync(context, admit, lifetime);
            await _deliveryOutcome.ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            PreserveConfirmedPublication(failure);
            throw;
        }
        finally { Volatile.Write(ref _deliveryInProgress, 0); }
    }

    private async Task DeliverOnceAsync(ConfirmedPublicationContext context,
        PublicationConsumer admit, CancellationTokenSource lifetime)
    {
        var live = lifetime.Token;
        Exception? deliveryFailure = null;
        try
        {
            void Revalidate()
            {
                var current = _engine.LocalPublicationOutcome(this, context.Authorization,
                    advance: false, live);
                if (current != context.Receipt)
                    throw new InvalidDataException("Local publication changed during delivery.");
            }
            await admit(context, Revalidate, live).ConfigureAwait(false);
            Revalidate();
        }
        catch (Exception failure)
        {
            deliveryFailure = failure;
            throw;
        }
        finally
        {
            try
            {
                // A retained admission callback expires with this delivery as well as with the Host.
                await lifetime.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception revocationFailure) when (revocationFailure is not OutOfMemoryException)
            {
                if (deliveryFailure is null) throw;
                deliveryFailure.Data["CircuitWeave.HardwareBridge.LocalDeliveryRevocationFailure"] = revocationFailure;
            }
        }
    }

    internal void PreserveConfirmedPublication(Exception failure)
    {
        lock (_leaseGate)
        {
            if (_confirmedPublication is not { } committed) return;
            failure.Data["CircuitWeave.HardwareBridge.ConfirmedLocalPublication"] = committed;
        }
    }

    /// <summary>Read the pinned Core scalar stage under the original admitted Host lease.</summary>
    public async Task<PublicationDocument> ReadAdmittedCompilationStageAsync(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        var live = lifetime.Token;
        var admission = ReadAdmissionContext(live);
        var result = await ReadEvidenceAsync("scalar-stage.json", admission.HostExecution?.CandidateResultSha256,
            65_536, live).ConfigureAwait(false);
        await VerifyApprovedScalarSelectionAsync(admission, live).ConfigureAwait(false);
        VerifyEvidenceAdmission(admission, live);
        return result;
    }

    /// <summary>Read the original approved selection while the resumed stage admission remains live.</summary>
    public async Task<PublicationDocument> ReadAdmittedScalarResumeSelectionAsync(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        var live = lifetime.Token;
        var admission = ReadAdmissionContext(live);
        var selection = await VerifyApprovedScalarSelectionAsync(admission, live).ConfigureAwait(false) ??
            throw new InvalidOperationException("The admission has no approved scalar resume selection.");
        VerifyEvidenceAdmission(admission, live);
        return selection;
    }

    /// <summary>Read the resumed stage and approved selection from one live admission revision.</summary>
    public async Task<(LocalAdmissionContext Admission, PublicationDocument Stage, PublicationDocument Selection)>
        ReadAdmittedScalarResumeAsync(string approvedSelectionSha256, CancellationToken token = default)
    {
        if (!IsSha256Pin(approvedSelectionSha256))
            throw new ArgumentException("Expected the independent approval pin.", nameof(approvedSelectionSha256));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        var live = lifetime.Token;
        var admission = ReadAdmissionContext(live);
        if (admission.Compilation.ApprovedScalarSelectionSha256 != approvedSelectionSha256)
            throw new InvalidDataException("Independent approval pin differs from the admitted scalar resume selection.");
        var selection = await VerifyApprovedScalarSelectionAsync(admission, live).ConfigureAwait(false) ??
            throw new InvalidDataException("The admission has no approved scalar resume selection.");
        var stage = await ReadEvidenceAsync("scalar-stage.json", admission.HostExecution?.CandidateResultSha256,
            65_536, live).ConfigureAwait(false);
        VerifyEvidenceAdmission(admission, live);
        return (admission, stage, selection);
    }

    private async Task<PublicationDocument?> VerifyApprovedScalarSelectionAsync(
        LocalAdmissionContext admission, CancellationToken live)
    {
        if (admission.Compilation.ApprovedScalarSelectionSha256 is not { } expected) return null;
        if (!admission.Compilation.VerifiedResumedCompile)
            throw new InvalidDataException("Approved scalar selection is not bound to a verified resumed stage.");
        return await ReadEvidenceAsync(LocalCompilationPins.ApprovedScalarSelectionFileName, expected, 4096, live)
            .ConfigureAwait(false);
    }

    private void VerifyEvidenceAdmission(LocalAdmissionContext admission, CancellationToken live)
    {
        _engine.VerifyLocalCapture(this, live);
        CheckBinding(ClaimId, Origin, live);
        if (Admission is not { } current || current.Revision != admission.AdmittedRevision ||
            current.LeaseId != admission.LeaseId || current.CaptureSha256 != admission.CaptureSha256)
            throw new InvalidDataException("Local evidence admission changed during delivery.");
    }

    /// <summary>Verifies the ordinary Windows compiler token and job-drain observations of this live admission.</summary>
    public async Task<PublicationDocument?> ReadVerifiedCompilerIsolationAsync(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        var live = lifetime.Token;
        CheckBinding(ClaimId, Origin, live);
        var admission = Admission ?? throw new InvalidOperationException("Admission has not been confirmed.");
        if (RetainedRun.HostExecution is not { CompilerAppContainerSid: { } sid, IsolationReceiptSha256: { } pin })
        {
            _ = ReadAdmissionContext(live);
            return null;
        }

        var receipt = await ReadEvidenceAsync(Origin.AttemptId.ToString("N") + ".isolation.json",
            pin, 8192, live).ConfigureAwait(false);
        using var json = JsonDocument.Parse(receipt.Bytes.AsMemory(),
            new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
        var root = json.RootElement;
        var isolation = root.GetProperty("isolation");
        if (root.GetProperty("schema").GetString() != "hardwarebridge/local-isolation-observation/v1" ||
            root.GetProperty("invocationId").GetGuid() != Origin.InvocationId ||
            root.GetProperty("attemptId").GetGuid() != Origin.AttemptId ||
            root.GetProperty("intentSha256").GetString() != Origin.RequestSha256 ||
            !root.GetProperty("deadlineUtc").TryGetDateTimeOffset(out var deadline) || deadline.Offset != TimeSpan.Zero ||
            deadline != DeadlineUtc || isolation.GetProperty("compilerAppContainerSid").GetString() != sid ||
            !isolation.GetProperty("compilerTokenVerified").GetBoolean() ||
            !isolation.GetProperty("compilerJobDrained").GetBoolean() || !isolation.GetProperty("msBuildJobDrained").GetBoolean())
            throw new InvalidDataException("Local compiler isolation observation differs from the original Host admission.");

        _engine.VerifyLocalCapture(this, live);
        CheckBinding(ClaimId, Origin, live);
        if (Admission is { } current && !ReferenceEquals(current, admission))
            throw new CoreHlsPinConflictException(current.Revision);
        return receipt;
    }

    private async Task<PublicationDocument> ReadEvidenceAsync(string? fileName, string? expectedSha, int maximum, CancellationToken live)
    {
        CheckBinding(ClaimId, Origin, live);

        var pins = RetainedRun.Documents.Where(pin => pin.Sha256 == expectedSha &&
            (fileName is null || Path.GetFileName(pin.Path) == fileName)).Take(2).ToArray();
        if (pins is not [var pin] || expectedSha is null)
            throw new InvalidDataException("Local publication evidence does not belong to the admitted Host attempt.");
        using var file = global::GeneratedOutputCapture.OpenPinnedRead(pin.Path);
        long length = file.Length;
        if (length < 2 || length > maximum)
            throw new InvalidDataException("Local publication evidence exceeds bounds.");
        byte[] raw = new byte[checked((int)length)];
        await file.ReadExactlyAsync(raw, live).ConfigureAwait(false);
        if (file.Length != length || file.ReadByte() != -1)
            throw new InvalidDataException("Local publication evidence length changed during readback.");
        var document = new PublicationDocument(System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(raw),
            Convert.ToHexStringLower(SHA256.HashData(raw)));
        if (document.Sha256 != expectedSha)
            throw new InvalidDataException("Local publication evidence changed during readback.");
        CheckBinding(ClaimId, Origin, live);
        return document;
    }

    internal (PublicationDocument Checkpoint, CoreHlsLocalPublishedProject Origin, string HwirSha256, FileStream CaptureHandle) ReadPreflightPredecessorBir(LocalScalarCheckpointInputs inputs, CancellationToken token) =>
        _engine.ReadPreflightPredecessorBir(this, inputs, token);

    /// <summary>Atomically verifies and opens the predecessor BIR while adding a bounded GC root for its capture.</summary>
    internal (PublicationDocument Checkpoint, CoreHlsLocalPublishedProject Origin, string HwirSha256,
        FileStream CaptureHandle, PredecessorReadLease Lease) ReadPreflightPredecessorBirAndLease(
        LocalScalarCheckpointInputs inputs, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        lock (_leaseGate)
        {
            if (_predecessorReadLeaseStarted || _predecessorReadLease is not null || Admission is not null)
                throw new InvalidOperationException("Predecessor read lease is single-use and pre-admission only.");
            // Consume the in-process one-shot before any authority operation. A
            // failed or ambiguous issue must not permit this scope to retry with
            // a second durable row after an outcome that could not be observed.
            _predecessorReadLeaseStarted = true;
        }
        // Authority operations acquire the workspace lock before this scope's
        // gate. Do not retain the gate while waiting for the workspace lock.
        return _engine.ReadPreflightPredecessorBirAndLease(this, inputs, lifetime.Token);
    }

    /// <summary>Renews the exact predecessor capture root immediately before resumed Core execution.</summary>
    internal DateTimeOffset RenewPredecessorReadLease(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        var lease = ActivePredecessorReadLease ?? throw new InvalidOperationException("No predecessor read lease is active.");
        return _engine.RenewPredecessorReadLease(this, lease, lifetime.Token);
    }

    /// <summary>Releases only this claim's predecessor root after postcompile pin revalidation and before admission.</summary>
    internal CoreHlsProjectPinV1 ReleasePredecessorReadLease(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        var lease = ActivePredecessorReadLease ?? throw new InvalidOperationException("No predecessor read lease is active.");
        return _engine.ReleasePredecessorReadLease(this, lease, lifetime.Token);
    }

    /// <summary>Read an exact matching predecessor BIR under this live Local admission.</summary>
    public PublicationDocument ReadPredecessorBir(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        return _engine.ReadPredecessorBir(this, lifetime.Token);
    }

    /// <summary>Read the issued Local bundle while its store lease and Host scope are live.</summary>
    public byte[] ReadAdmittedCapture(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        if (Admission is null) throw new InvalidOperationException("Local capture has not been admitted.");
        var bytes = _engine.ReadLocal(this, lifetime.Token);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        return bytes;
    }

    /// <summary>Register Local snapshot bytes with the persistent store. This does not publish a project pin.</summary>
    public Guid AdmitToStore(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        CheckBinding(ClaimId, Origin, lifetime.Token);
        if (Interlocked.CompareExchange(ref _admissionStarted, 1, 0) != 0)
            throw new InvalidOperationException("Local admission is single-use, including an unconfirmed outcome.");
        try
        {
            var admission = _engine.AdmitLocal(this, lifetime.Token);
            Volatile.Write(ref _admission, admission);
            CheckBinding(ClaimId, Origin, lifetime.Token);
            return admission.LeaseId;
        }
        catch (CoreHlsAdvanceUncertainException pending) when (pending.LocalAdmission is not null)
        {
            bool restored = false;
            try
            {
                StoreAdmission admission = _engine.ReconcileLocalAdmission(this, pending, lifetime.Token);
                lock (_leaseGate)
                {
                    CheckBinding(ClaimId, Origin, lifetime.Token);
                    if (Admission is not null || _admissionStarted != 1 || _cleanupLease is not null ||
                        admission.LeaseId == Guid.Empty || admission.LeaseId != pending.LocalAdmission!.LeaseId ||
                        admission.CaptureSha256 != pending.LocalAdmission.CaptureSha256 ||
                        admission.Revision.ProjectId != Predecessor.ProjectId ||
                        admission.PredecessorManifestSha256 is { } manifest && !IsSha256Pin(manifest))
                        throw new InvalidDataException("Reconciled Local admission differs from its original one-shot scope.");
                    _cleanupLease = admission.LeaseId;
                    Volatile.Write(ref _admission, admission);
                    restored = true;
                }
                CheckBinding(ClaimId, Origin, lifetime.Token);
                return admission.LeaseId;
            }
            catch (Exception recoveryFailure) when (!restored && recoveryFailure is not OutOfMemoryException)
            {
                pending.Data["CircuitWeave.HardwareBridge.LocalAdmissionRecoveryFailure"] = recoveryFailure;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pending).Throw();
                throw;
            }
        }
    }

    /// <summary>Extends the Host-owned Local store admission after rechecking its exact capture and snapshot.</summary>
    public DateTimeOffset RenewStoreLease(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        CheckLive();
        if (Admission is null)
            throw new InvalidOperationException("Local capture has not been admitted.");
        DateTimeOffset renewed = _engine.RenewLocalLease(this, lifetime.Token);
        CheckLive();
        return renewed;
    }

    /// <summary>Retained pins are usable only while the issuing Host callback is live.</summary>
    public LocalRetainedRun RetainedRun
    {
        get { CheckLive(); return _run ?? throw new InvalidOperationException("No retained Local run."); }
    }

    internal void Retain(LocalRetainedRun run)
    {
        CheckLive();
        if (_run is not null) throw new InvalidOperationException("Local retention is single-use.");
        _run = run;
        CheckLive();
    }

    internal void CheckLive()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _checkLive();
        if (DateTimeOffset.UtcNow >= DeadlineUtc)
            throw new OperationCanceledException("Local Host publication scope expired.");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    /// <summary>Detect a stale ledger. A successful read does not grant commit authority.</summary>
    public void VerifyPredecessor(CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        _engine.ValidateLocalPublicationScope(this, ClaimId, Origin, lifetime.Token);
    }

    /// <summary>Revalidates the original Host decision against the live admission.</summary>
    public void ValidateAuthorizedPublication(PublicationAuthorizationRequest authorization,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_hostLifetime, token);
        _engine.ValidateLocalPublicationScope(this, ClaimId, Origin, lifetime.Token, authorization);
    }

    internal void CheckBinding(Guid claimId, LocalCompilerHost.Scope origin, CancellationToken token)
    {
        CheckLive();
        RequireNotExplicitlyRevoked();
        token.ThrowIfCancellationRequested();
        if (claimId == Guid.Empty || claimId != ClaimId || origin != Origin)
            throw new InvalidDataException("Local publication claim or Host origin differs.");
        if (Predecessor.Schema != CoreHlsCaptureEngineV1.ProjectPinSchema)
            throw new NotSupportedException("Unsupported Local predecessor schema.");
        CheckLive();
        token.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        Guid? cleanup;
        PredecessorReadLease? predecessorCleanup;
        lock (_leaseGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            cleanup = _cleanupLease;
            predecessorCleanup = _predecessorReadLease;
        }
        // Revoke the in-process capability before attempting durable cleanup.
        // Cleanup is permitted after expiry and does not inherit the canceled execution token.
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? predecessorFailure = null;
        try
        {
            if (predecessorCleanup is { } predecessor)
                _engine.ReleasePredecessorReadLeaseForCleanup(Origin.AttemptId, ClaimId, predecessor.LeaseId);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            predecessorFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure);
        }
        finally
        {
            try
            {
                if (cleanup is { } lease) _engine.ReleaseLocal(Origin.AttemptId, lease);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException && predecessorFailure is not null)
            {
                predecessorFailure.SourceException.Data["CircuitWeave.HardwareBridge.LocalLeaseCleanupFailure"] = failure;
            }
        }
        predecessorFailure?.Throw();
    }

    /// <summary>Persist immutable Local evidence under an exclusive retention lock.
    /// This does not advance the workspace ledger or issue a commit receipt.</summary>
    public string PersistRetained(string hostRetentionDirectory, CancellationToken token = default)
    {
        CheckLive();
        string root = Path.GetFullPath(hostRetentionDirectory);
        // The trusted Host provisions this directory. Do not silently create an authority root.
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Expected a provisioned Local retention directory.");
        using var rootIdentity = global::GeneratedOutputCapture.PinDirectoryIdentity(root);
        using var gate = new FileStream(Path.Combine(root, "local-retention.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        VerifyPredecessor(token);
        var run = RetainedRun;
        byte[] Read(LocalCompilerHost.ImagePin pin, int maximum)
        {
            CheckLive();
            token.ThrowIfCancellationRequested();
            using var file = global::GeneratedOutputCapture.OpenPinnedRead(pin.Path);
            if (file.Length < 2 || file.Length > maximum) throw new InvalidDataException("Retention bounds exceeded.");
            byte[] bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != pin.Sha256)
                throw new InvalidDataException("Retention input pin changed.");
            CheckLive();
            return bytes;
        }
        byte[] request = Read(run.Request, 12 * 1024 * 1024);
        byte[] result = Read(run.Result, 65_536);
        byte[] record = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "hardwarebridge/local-retention/v1", Origin.InvocationId, Origin.AttemptId,
            ClaimId, Origin.RequestSha256, Predecessor,
            requestSha256 = run.Request.Sha256, resultSha256 = run.Result.Sha256,
            run.EnvelopeSha256, run.Compilation, publication = "NotRun"
        });
        string destination = Path.Combine(root, Origin.AttemptId.ToString("N"));
        if (Directory.Exists(destination))
            throw new InvalidOperationException("Local attempt is already retained. No replacement is permitted.");
        string pending = Path.Combine(root, ".pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pending);
        // Interrupted pending directories have no admission status and can be inspected later.
        void Write(string name, byte[] bytes)
        {
            CheckLive();
            token.ThrowIfCancellationRequested();
            using var file = new FileStream(Path.Combine(pending, name), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            file.Write(bytes);
            file.Flush(true);
        }
        Write("request.json", request);
        Write("result.json", result);
        Write("retention.json", record);
        VerifyPredecessor(token);
        Directory.Move(pending, destination);
        return destination;
    }
}

/// <summary>In-process handle issued after the same Local Host capture and Core compilation.
/// It has no conversion to the protected snapshot-store run and cannot be rehydrated from JSON.</summary>
public sealed class LocalRetainedRun
{
    private readonly LocalPublicationScope _owner;
    private readonly LocalCompilerHost.ImagePin _request;
    private readonly LocalCompilerHost.ImagePin _result;
    private readonly string _envelopeSha256;
    private readonly LocalCompilationPins _compilation;
    internal System.Collections.Immutable.ImmutableArray<LocalCompilerHost.ImagePin> Documents { get; }
    internal LocalHostExecutionPins HostExecution { get; }
    internal string? PolicySha256 { get; init; }
    internal LocalRetainedRun(LocalPublicationScope owner, LocalCompilerHost.ImagePin request,
        LocalCompilerHost.ImagePin result, string envelopeSha256, LocalCompilationPins compilation,
        System.Collections.Immutable.ImmutableArray<LocalCompilerHost.ImagePin> documents, LocalHostExecutionPins hostExecution)
    {
        (_owner, _request, _result, _envelopeSha256, _compilation) = (owner, request, result, envelopeSha256, compilation);
        Documents = documents;
        HostExecution = hostExecution;
    }

    public LocalCompilerHost.ImagePin Request { get { _owner.CheckLive(); return _request; } }
    public LocalCompilerHost.ImagePin Result { get { _owner.CheckLive(); return _result; } }
    public string EnvelopeSha256 { get { _owner.CheckLive(); return _envelopeSha256; } }
    public LocalCompilationPins Compilation { get { _owner.CheckLive(); return _compilation; } }
}

/// <summary>Source-symbol and repository-bound semantic-symbol digests have separate domains.</summary>
public sealed record LocalCompilationPins(string LocalSnapshotSha256, string SemanticSnapshotSha256,
    string SourceSymbolSha256, string SemanticSymbolDigest, string HwirSha256)
{
    public string? ValidatorDigest { get; init; }
    public string? DesignIndexSha256 { get; init; }
    public string? DesignArtifactId { get; init; }
    public string? DesignProposalSha256 { get; init; }
    public string? HwirArtifactSha256 { get; init; }
    public string? CompanionArtifactSha256 { get; init; }
    public string? SemanticProfile { get; init; }
    public LocalCompilationTrace? CompilationTrace { get; init; }
    public string? VerifiedSnapshotRequestSha256 { get; init; }
    /// <summary>Structural type and width validation of the pinned canonical HWIR.</summary>
    public bool VerifiedHwirTypesAndWidths { get; internal init; }
    /// <summary>Scalar interface conformance to the pinned source signature and intent.</summary>
    public bool VerifiedHwirInterface { get; internal init; }
    /// <summary>Bounded Roslyn source admission for the pinned symbol and semantic profile.</summary>
    public bool VerifiedSemanticAdmission { get; internal init; }
    /// <summary>The pinned Core result was materialized from a verified pure scalar boundary.</summary>
    public bool VerifiedPureScalarEffects { get; internal init; }
    public string? BehavioralBoundarySha256 { get; internal init; }
    public string? BehavioralReplayHwirSha256 { get; internal init; }
    /// <summary>The pinned pure scalar BIR has no state or memory alias domain.</summary>
    public bool VerifiedAliasFreeScalarBoundary { get; internal init; }
    /// <summary>Pinned single-step combinational schedule with a dedicated logical operator per operation.</summary>
    public bool VerifiedStaticSchedule { get; internal init; }
    /// <summary>The pinned compile invocation was fresh and did not open a checkpoint.</summary>
    public bool VerifiedFreshCompile { get; internal init; }
    public bool VerifiedResumedCompile { get; internal init; }
    [System.Text.Json.Serialization.JsonIgnore]
    /// <summary>The independent approval pin verified by the Host before scalar resume.</summary>
    public string? ApprovedScalarSelectionSha256 { get; internal init; }
    internal const string ApprovedScalarSelectionFileName = "approved-scalar-resume.json";
    public CoreHlsLocalPublishedProject? ScalarCheckpointOrigin { get; internal init; }
}

/// <summary>Observed domain invocation and exact ordered stage bytes, without policy assessment.</summary>
public sealed record LocalCompilationTrace(Guid DomainInvocationId, string StagesSha256)
{
    public ImmutableArray<LocalCompilationStageObservation> Stages { get; internal init; } = [];
}

public sealed record LocalCompilationStageObservation(string Stage, string Status);

/// <summary>Host observations only. CompilerImages hashes the ordered execution.json images array,
/// not a full runtime closure or an isolation receipt.</summary>
public sealed record LocalHostExecutionPins(string CoreCliSha256, string MSBuildSha256, string CompilerSha256,
    string SnapshotRequestSha256, string CandidateResultSha256, string ExecutionSha256, string CompilerImagesSha256)
{
    public string? IsolationObservationSha256 { get; init; }
    public string? IsolationReceiptSha256 { get; init; }
    public string? CompilerAppContainerSid { get; internal init; }
    public string? RuntimeInventorySha256 { get; init; }
    public string? SemanticContextSha256 { get; init; }
    public string? CaptureEnvelopeSha256 { get; init; }
    public LocalRuntimeObservation? RuntimeObservation { get; init; }
    public string? ResolverRuntimeObservationSha256 { get; init; }
    public string? ProducerSourceSnapshotSha256 { get; init; }
    public string? ProducerProvenanceSha256 { get; init; }
}

/// <summary>Observed MSBuild load rows and unique verified managed images.</summary>
public sealed record LocalRuntimeObservation(int ReportedLoads, int PinnedLoads, int UnmatchedLoads)
{
    public string Closure => "Incomplete";
}

/// <summary>Immutable Local store admission observation. Publication remains NotRun.</summary>
public sealed record LocalAdmissionContext(Guid InvocationId, Guid AttemptId, Guid ClaimId, Guid LeaseId,
    string IntentSha256, DateTimeOffset DeadlineUtc, CoreHlsProjectPinV1 Predecessor, CoreHlsProjectPinV1 AdmittedRevision,
    string CaptureSha256, LocalCompilationPins Compilation)
{
    public LocalHostExecutionPins? HostExecution { get; init; }
    public string? PolicySha256 { get; init; }
    public string? PredecessorManifestSha256 { get; init; }
    /// <summary>Checks performed by the live scope and store while issuing this observation.</summary>
    public ImmutableArray<string> VerifiedAdmissionChecks { get; internal init; } = [];
    public string Publication => "NotRun";
}
