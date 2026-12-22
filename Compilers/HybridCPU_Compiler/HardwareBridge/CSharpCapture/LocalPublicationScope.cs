namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Host-owned Local retention. This capability never authorizes a workspace write.</summary>
public sealed class LocalPublicationScope : IDisposable
{
    private readonly CoreHlsCaptureEngineV1 _engine;
    private readonly Action _checkLive;
    private int _disposed;
    private LocalRetainedRun? _run;
    private Guid? _storeLease;
    private CoreHlsProjectPinV1? _admittedRevision;
    internal CoreHlsProjectPinV1 ExpectedLedgerRevision => _admittedRevision ?? Predecessor;

    internal LocalPublicationScope(CoreHlsCaptureEngineV1 engine, string projectId, Guid claimId,
        LocalCompilerHost.Scope origin, Action checkLive, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (claimId == Guid.Empty || origin.InvocationId == Guid.Empty || origin.AttemptId == Guid.Empty)
            throw new ArgumentException("Publication requires the original claim and Host attempt.");
        _engine = engine;
        _checkLive = checkLive;
        Origin = origin;
        ClaimId = claimId;
        checkLive();
        Predecessor = engine.ReadProjectPin(projectId, token);
        checkLive();
    }

    public LocalCompilerHost.Scope Origin { get; }
    public Guid ClaimId { get; }
    public CoreHlsProjectPinV1 Predecessor { get; }

    /// <summary>Register Local snapshot bytes with the persistent store. This does not publish a project pin.</summary>
    public Guid AdmitToStore(CancellationToken token = default)
    {
        CheckLive();
        if (_storeLease.HasValue) throw new InvalidOperationException("Local admission is single-use.");
        var admission = _engine.AdmitLocal(this, token);
        _storeLease = admission.LeaseId;
        _admittedRevision = admission.Revision;
        CheckLive();
        return _storeLease.Value;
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Revoke the in-process capability before attempting durable cleanup.
        // Cleanup is permitted after expiry and does not inherit the canceled execution token.
        if (_storeLease is { } lease) _engine.ReleaseLocal(Origin.AttemptId, lease);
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
    internal LocalRetainedRun(LocalPublicationScope owner, LocalCompilerHost.ImagePin request,
        LocalCompilerHost.ImagePin result, string envelopeSha256, LocalCompilationPins compilation)
        => (_owner, _request, _result, _envelopeSha256, _compilation) = (owner, request, result, envelopeSha256, compilation);

    public LocalCompilerHost.ImagePin Request { get { _owner.CheckLive(); return _request; } }
    public LocalCompilerHost.ImagePin Result { get { _owner.CheckLive(); return _result; } }
    public string EnvelopeSha256 { get { _owner.CheckLive(); return _envelopeSha256; } }
    public LocalCompilationPins Compilation { get { _owner.CheckLive(); return _compilation; } }
}

/// <summary>Source-symbol and repository-bound semantic-symbol digests have separate domains.</summary>
public sealed record LocalCompilationPins(string LocalSnapshotSha256, string SemanticSnapshotSha256,
    string SourceSymbolSha256, string SemanticSymbolDigest, string HwirSha256);
