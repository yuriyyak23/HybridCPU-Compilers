namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Host-owned Local retention. This capability never authorizes a workspace write.</summary>
public sealed class LocalPublicationScope : IDisposable
{
    private readonly CoreHlsCaptureEngineV1 _engine;
    private readonly Action _checkLive;
    private int _disposed;
    private LocalRetainedRun? _run;
    internal sealed record StoreAdmission(Guid LeaseId, CoreHlsProjectPinV1 Revision);
    private StoreAdmission? _admission;
    private readonly object _leaseGate = new();
    private Guid? _cleanupLease;
    private int _admissionStarted;
    internal StoreAdmission? Admission => Volatile.Read(ref _admission);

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
        LocalCompilerHost.Scope origin, DateTimeOffset deadlineUtc, Action checkLive, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (claimId == Guid.Empty || origin.InvocationId == Guid.Empty || origin.AttemptId == Guid.Empty)
            throw new ArgumentException("Publication requires the original claim and Host attempt.");
        _engine = engine;
        _checkLive = checkLive;
        Origin = origin;
        DeadlineUtc = deadlineUtc;
        ClaimId = claimId;
        checkLive();
        Predecessor = engine.ReadProjectPin(projectId, token);
        checkLive();
    }

    public LocalCompilerHost.Scope Origin { get; }
    public DateTimeOffset DeadlineUtc { get; }
    public Guid ClaimId { get; }
    public CoreHlsProjectPinV1 Predecessor { get; }

    /// <summary>Host-owned admission facts. This is not an applied-run or project commit confirmation.</summary>
    public LocalAdmissionContext ReadAdmissionContext(CancellationToken token = default)
    {
        CheckLive();
        if (Admission is not { } admission)
            throw new InvalidOperationException("Admission has not been confirmed.");
        _engine.VerifyLocalCapture(this, token);
        string capture = RetainedRun.StoreCaptureSha256 ??
            throw new InvalidDataException("Local admission capture missing.");
        CheckLive();
        return new(Origin.InvocationId, Origin.AttemptId, ClaimId, admission.LeaseId, Origin.RequestSha256, DeadlineUtc,
            Predecessor, admission.Revision, capture, RetainedRun.Compilation) { PolicySha256 = RetainedRun.PolicySha256,
                HostExecution = RetainedRun.HostExecution };
    }

    /// <summary>Read the issued Local bundle while its store lease and Host scope are live.</summary>
    public byte[] ReadAdmittedCapture(CancellationToken token = default)
    {
        CheckLive();
        if (Admission is null) throw new InvalidOperationException("Local capture has not been admitted.");
        return _engine.ReadLocal(this, token);
    }

    /// <summary>Register Local snapshot bytes with the persistent store. This does not publish a project pin.</summary>
    public Guid AdmitToStore(CancellationToken token = default)
    {
        CheckLive();
        if (Interlocked.CompareExchange(ref _admissionStarted, 1, 0) != 0)
            throw new InvalidOperationException("Local admission is single-use, including an unconfirmed outcome.");
        var admission = _engine.AdmitLocal(this, token);
        Volatile.Write(ref _admission, new StoreAdmission(admission.LeaseId, admission.Revision));
        CheckLive();
        return admission.LeaseId;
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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    /// <summary>Detect a stale ledger. A successful read does not grant commit authority.</summary>
    public void VerifyPredecessor(CancellationToken token = default)
    {
        _engine.ValidateLocalPublicationScope(this, ClaimId, Origin, token);
    }

    internal void CheckBinding(Guid claimId, LocalCompilerHost.Scope origin, CancellationToken token)
    {
        CheckLive();
        token.ThrowIfCancellationRequested();
        if (claimId == Guid.Empty || claimId != ClaimId || origin != Origin)
            throw new InvalidDataException("Local publication claim or Host origin differs.");
        if (Predecessor.Schema != CoreHlsCaptureEngineV1.ProjectPinSchema)
            throw new NotSupportedException("Unsupported Local predecessor schema.");
        CheckLive();
    }

    public void Dispose()
    {
        Guid? cleanup;
        lock (_leaseGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            cleanup = _cleanupLease;
        }
        // Revoke the in-process capability before attempting durable cleanup.
        // Cleanup is permitted after expiry and does not inherit the canceled execution token.
        if (cleanup is { } lease) _engine.ReleaseLocal(Origin.AttemptId, lease);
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
    internal string? StoreCaptureSha256 { get; set; }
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
    string SourceSymbolSha256, string SemanticSymbolDigest, string HwirSha256);

/// <summary>Host observations only. CompilerImages hashes the ordered execution.json images array,
/// not a full runtime closure or an isolation receipt.</summary>
public sealed record LocalHostExecutionPins(string CoreCliSha256, string MSBuildSha256, string CompilerSha256,
    string SnapshotRequestSha256, string CandidateResultSha256, string ExecutionSha256, string CompilerImagesSha256)
{
    public string? IsolationObservationSha256 { get; init; }
}

/// <summary>Immutable Local store admission observation. Publication remains NotRun.</summary>
public sealed record LocalAdmissionContext(Guid InvocationId, Guid AttemptId, Guid ClaimId, Guid LeaseId,
    string IntentSha256, DateTimeOffset DeadlineUtc, CoreHlsProjectPinV1 Predecessor, CoreHlsProjectPinV1 AdmittedRevision,
    string CaptureSha256, LocalCompilationPins Compilation)
{
    public LocalHostExecutionPins? HostExecution { get; init; }
    public string? PolicySha256 { get; init; }
    public string Publication => "NotRun";
}
