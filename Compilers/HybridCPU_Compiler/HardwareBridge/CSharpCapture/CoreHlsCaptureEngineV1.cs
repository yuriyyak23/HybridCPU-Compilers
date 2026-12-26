using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

public sealed record CoreHlsNodeObservationInputV1(string ProjectId, byte[] HostLog, string HostLogSha256,
    byte[] TargetInputReceipt, byte[] ResponseSnapshot, byte[] Observation,
    HardwareBridgeCscFileIoExpectedPinsV2 Pins);

/// <summary>Configured workspace protection only. No assertion of independent deployment or hardware admission.</summary>
public enum CoreHlsWorkspaceTrustV1 { InMemory, MachineHead, HttpsAuthority, PinnedHttpsAuthority }

/// <summary>Wire support only. Executor availability, signer trust and admission are external.</summary>
public sealed record CoreHlsCaptureCapabilitiesV1(string SchemaVersion, string MinimumCaptureSchema,
    string MaximumCaptureSchema, string MinimumRequestSchema, string MaximumRequestSchema,
    int MaxRequestBytes, string CompilerGraphDomain, string BindingReceiptSchema,
    string FileObservationSchema, string FileObservationAdmission, bool ReopenTransfersCscEvidence);

public sealed record CoreHlsDeploymentPinsV1(string AssemblyFullName, Guid AssemblyMvid,
    string AssemblySha256, string RuntimeVersion, string ProcessArchitecture,
    string CoreLibSha256, string ProcessImageSha256);

/// <summary>Original lineage retained by the approving Host, outside capture data.
/// Selection includes the solution, project node, RID and semantic selection.</summary>
public sealed record CoreHlsProjectReusePinsV1(CoreHlsProjectRetentionV1 Project, string SelectionSha256,
    string RequestSha256, string ManifestSha256, string EnvironmentSha256, string TargetFramework,
    string Configuration, string? RuntimeIdentifier);

public enum CoreHlsReuseRefusalV1 { Stale, Missing, Untrusted, Incompatible, FreshRunRequired }

/// <summary>Authenticated ledger revision observed under the workspace lock.
/// Generation is absent for machine-only authority. The digest covers the entire ledger.</summary>
public sealed record CoreHlsProjectPinV1(string Schema, string ProjectId, string LedgerSha256,
    long? Generation, CoreHlsProjectRetentionV1? Retention);

public sealed record CoreHlsLocalAdmissionAttempt(Guid InvocationId, Guid AttemptId, Guid ClaimId, Guid LeaseId,
    string CaptureSha256, string SnapshotSha256, CoreHlsProjectPinV1 Predecessor, DateTimeOffset DeadlineUtc,
    string IntentSha256, long HostGeneration);

/// <summary>Original workspace and proposal pins retained by the trusted Host before restart.</summary>
public sealed record CoreHlsLocalAdmissionRecoveryPin(CoreHlsLocalAdmissionAttempt Attempt,
    string WorkspaceAnchor, string AuthoritySlot, string LedgerSha256, long? LedgerGeneration);

/// <summary>Original authenticated Local project pointer and its durable publication generation.</summary>
public sealed record CoreHlsLocalPublishedProject(Guid InvocationId, Guid AttemptId, Guid ClaimId,
    Guid LeaseId, string IntentSha256, long LeaseDeadlineUtcTicks, string CaptureSha256,
    string AppliedRunManifestSha256, string WorkspaceManifestSha256, string? PredecessorManifestSha256, long Generation, string SnapshotAddress)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [System.Text.Json.Serialization.JsonInclude]
    public string? ScalarCheckpointCaptureSha256 { get; internal init; }
}

public sealed record CoreHlsLocalPublicationReceipt(string ProjectId, CoreHlsLocalPublishedProject Publication,
    string LedgerSha256, long? AuthorityGeneration);

/// <summary>Exact proposed revision retained independently by the original Host.</summary>
public sealed record CoreHlsLocalPublicationRecoveryPin(string WorkspaceAnchor, string AuthoritySlot,
    CoreHlsLocalPublicationReceipt Proposal);

public sealed class CoreHlsPinConflictException : IOException
{
    public CoreHlsProjectPinV1 Current { get; }
    internal CoreHlsPinConflictException(CoreHlsProjectPinV1 current, string? detail = null)
        : base(detail is null
            ? "Workspace revision changed. Review the current project pin before replacing or releasing it."
            : $"Workspace revision changed. {detail}")
        => Current = current;
}

internal sealed record CoreHlsPhysicalVariantProposalV1(object Scope, CoreHlsProjectRetentionV1 Source,
    string VariantProjectId, ImmutableArray<CoreHlsCompilerStageRootV1> Roots, Guid RetentionId);

/// <summary>Do not replay the write. Reconcile prepared bytes under the workspace
/// lock. A later revision cannot prove this write's fate.</summary>
public sealed class CoreHlsAdvanceUncertainException : IOException
{
    public long ProposedGeneration { get; }
    public string ProposedLedgerSha256 { get; }
    public long? PreviousGeneration { get; }
    public string? PreviousLedgerSha256 { get; }
    public CoreHlsLocalAdmissionAttempt? LocalAdmission { get; internal set; }
    public CoreHlsLocalPublicationRecoveryPin? LocalPublicationRecovery { get; internal set; }
    public CoreHlsLocalAdmissionRecoveryPin? LocalAdmissionRecovery => LocalAdmission is { } admission
        ? new(admission, Workspace, Slot, ProposedLedgerSha256, ProposedGeneration == 0 ? null : ProposedGeneration)
        : null;
    internal string Workspace { get; }
    internal string Slot { get; }
    private CoreHlsPhysicalVariantProposalV1? _physicalVariant;

    internal void RetainPhysicalVariant(CoreHlsPhysicalVariantProposalV1 proposal) =>
        Volatile.Write(ref _physicalVariant, proposal);

    internal CoreHlsPhysicalVariantProposalV1? ClaimPhysicalVariant(object scope)
    {
        CoreHlsPhysicalVariantProposalV1? proposal = Volatile.Read(ref _physicalVariant);
        if (proposal is null || !ReferenceEquals(proposal.Scope, scope))
            return null;
        return ReferenceEquals(Interlocked.CompareExchange(ref _physicalVariant, null, proposal), proposal)
            ? proposal : null;
    }
    private sealed record ProjectReplacement(object Scope, CoreHlsProjectPinV1 Before, CoreHlsCaptureRunV1 Run);
    private ProjectReplacement? _projectReplacement;

    internal void RetainProjectReplacement(object scope, CoreHlsProjectPinV1 before, CoreHlsCaptureRunV1 run) =>
        Volatile.Write(ref _projectReplacement, new(scope, before, run));

    internal bool ClaimProjectReplacement(object scope, CoreHlsProjectPinV1 before, CoreHlsCaptureRunV1 run)
    {
        ProjectReplacement? proposal = Volatile.Read(ref _projectReplacement);
        return proposal is not null && ReferenceEquals(proposal.Scope, scope) &&
            proposal.Before == before && ReferenceEquals(proposal.Run, run) &&
            ReferenceEquals(Interlocked.CompareExchange(ref _projectReplacement, null, proposal), proposal);
    }
    internal CoreHlsAdvanceUncertainException(long generation, string ledger, string workspace, string slot,
        AuthorityHead? previous, Exception cause)
        : base("Workspace commit unconfirmed. Reconcile the authoritative revision before continuing.", cause)
    {
        (ProposedGeneration, ProposedLedgerSha256, Workspace, Slot) = (generation, ledger, workspace, slot);
        PreviousGeneration = previous?.Generation;
        PreviousLedgerSha256 = previous?.Digest;
        if (previous is not null)
        {
            Data["CircuitWeave.HardwareBridge.PreviousAuthorityGeneration"] = previous.Generation;
            Data["CircuitWeave.HardwareBridge.PreviousAuthorityLedgerSha256"] = previous.Digest;
        }
    }
}

/// <summary>Cancellation uses OperationCanceledException. Authority outages and
/// interrupted publications retain their original I/O errors for recovery.</summary>
public sealed class CoreHlsReuseException : IOException
{
    public CoreHlsReuseRefusalV1 Reason { get; }
    internal CoreHlsReuseException(CoreHlsReuseRefusalV1 reason, string message, Exception? cause = null)
        : base(message, cause) => Reason = reason;
}

public sealed record CoreHlsEvaluatedNodeV1(string? ProjectId, string NodeKey, string ProjectSha256,
    string AssetsSha256, string LaunchRunId, string CompilerSha256, string ResponseSha256,
    string CscLogSha256, string TargetInputReceiptSha256, string ObservationSha256, string CscInputsSha256);

public sealed record CoreHlsEvaluationBindingV1(string Schema, string BuildRunId, string EvaluationSha256,
    string ManifestSha256, string CaptureSha256, string SnapshotSha256, string RequestSha256,
    string CompilerGraphSha256, string RunManifestSha256, IReadOnlyList<CoreHlsEvaluatedNodeV1> Nodes)
{
    public bool SdkClosureComplete => false;
    public string Admission => "NotAdmitted";

    /// <summary>Closed camelCase projection accepted by Core CorrelateCsc.</summary>
    public byte[] ToCoreJson()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, new JsonSerializerOptions
            { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        if (bytes.Length > 1024 * 1024) throw new InvalidDataException("Evaluation binding exceeds Core budget.");
        return bytes;
    }
}

/// <summary>Standalone bounded adapter from a pinned SDK capture to reusable Core HLS requests.</summary>
public sealed partial class CoreHlsCaptureEngineV1 : IDisposable
{
    private readonly CoreHlsSnapshotStoreV1 _snapshots;
    private readonly object _variantScope = new();
    public CoreHlsWorkspaceTrustV1 WorkspaceTrust => _snapshots.WorkspaceTrust;
    public static CoreHlsCaptureCapabilitiesV1 Capabilities { get; } = new(
        "hardwarebridge/csharp-hls-capture-capabilities/v1",
        CoreHlsSdkProjectCaptureAdapterV1.Schema, CoreHlsSdkProjectCaptureAdapterV1.SchemaWithIncomingGlobalProperties,
        CoreCSharpHlsRequestV2.Schema, CoreCSharpHlsRequestV2.SchemaWithIncomingGlobalProperties,
        CoreCSharpHlsRequestV2.MaxRequestBytes, CoreHlsSdkProjectCaptureAdapterV1.CompilerGraphDomain,
        CoreHlsCaptureBindingReceiptV1.CurrentSchema, HardwareBridgeCscFileIoObservationV2Reader.Schema,
        HardwareBridgeCscFileIoObservationV2Reader.Admission, ReopenTransfersCscEvidence: false);

    /// <summary>Post-load consistency check against host approval. The host must verify
    /// before loading and protect the runtime tree for the lifetime of the process.</summary>
    public static CoreHlsCaptureCapabilitiesV1 VerifyDeployment(CoreHlsDeploymentPinsV1 expected,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        Assembly sdk = typeof(CoreHlsCaptureEngineV1).Assembly;
        if (sdk.GetName().Name != "HardwareBridge.CSharpCapture" || sdk.FullName != expected.AssemblyFullName ||
            sdk.ManifestModule.ModuleVersionId != expected.AssemblyMvid ||
            Environment.Version.ToString() != expected.RuntimeVersion ||
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString() != expected.ProcessArchitecture)
            throw new InvalidDataException("Capture assembly, runtime or architecture differs from deployment approval.");
        Assembly coreLib = typeof(object).Assembly;
        Check(sdk.Location, expected.AssemblySha256, sdk);
        Check(coreLib.Location, expected.CoreLibSha256, coreLib);
        Check(Environment.ProcessPath, expected.ProcessImageSha256, null);
        return Capabilities;

        void Check(string? path, string pin, Assembly? managedImage)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !IsSha(pin))
                throw new InvalidDataException("Deployment requires file-backed images and independent pins.");
            for (DirectoryInfo? directory = new FileInfo(path).Directory; directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Redirected deployment directory.");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Redirected deployment image.");
            using FileStream stream = GeneratedOutputCapture.OpenPinnedRead(path);
            byte[] sha256 = ReadDeploymentImageSha256(stream, token);
            if (!CryptographicOperations.FixedTimeEquals(sha256, Convert.FromHexString(pin)))
                throw new InvalidDataException("Deployment SHA-256 mismatch for " + Path.GetFileName(path));
            if (managedImage is null) return;

            var (mvid, version) = ReadManagedDeploymentImageIdentity(stream);
            if (mvid != managedImage.ManifestModule.ModuleVersionId || version != managedImage.GetName().Version)
                throw new InvalidDataException("Loaded and pinned module identities differ.");
        }
    }

    private static byte[] ReadDeploymentImageSha256(FileStream stream, CancellationToken token)
    {
        long length = stream.Length;
        if (length is < 1 or > 512 * 1024 * 1024)
            throw new InvalidDataException("Deployment image exceeds bounds.");

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] block = new byte[65536];
        long remaining = length;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(remaining, block.Length);
            stream.ReadExactly(block.AsSpan(0, count));
            hash.AppendData(block, 0, count);
            remaining -= count;
        }
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Deployment image length changed while reading.");

        return hash.GetHashAndReset();
    }

    private static (Guid Mvid, Version Version) ReadManagedDeploymentImageIdentity(FileStream stream)
    {
        stream.Position = 0;
        using PEReader pe = new PEReader(stream);
        MetadataReader metadata = pe.GetMetadataReader();
        return (metadata.GetGuid(metadata.GetModuleDefinition().Mvid), metadata.GetAssemblyDefinition().Version);
    }

    /// <summary>Windows host holds this through observation and process drain. Pre-load
    /// trust and protection of the remaining runtime tree still belong to the host.</summary>
    public static IDisposable AcquireDeploymentLease(CoreHlsDeploymentPinsV1 expected,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Deployment image leases require Windows sharing semantics.");
        DeploymentLease lease = new DeploymentLease();
        try
        {
            HashSet<string> pinned = new HashSet<string>(StringComparer.Ordinal);
            foreach (string? path in new[] { typeof(CoreHlsCaptureEngineV1).Assembly.Location,
                         typeof(object).Assembly.Location, Environment.ProcessPath })
            {
                if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) ||
                    Path.GetFullPath(path) != path || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                    new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
                    throw new InvalidDataException("Deployment leases require local fixed-volume images.");
                Stack<string> parents = new Stack<string>();
                for (DirectoryInfo? dir = new FileInfo(path).Directory; dir?.Parent is not null; dir = dir.Parent)
                {
                    if (parents.Count >= 128) throw new InvalidDataException("Deployment path too deep.");
                    parents.Push(dir.FullName);
                }
                foreach (string parent in parents)
                {
                    token.ThrowIfCancellationRequested();
                    if (pinned.Add(parent)) lease.Handles.Push(GeneratedOutputCapture.PinDirectoryIdentity(parent));
                }
                FileStream image = GeneratedOutputCapture.OpenPinnedRead(path);
                lease.Handles.Push(image);
            }
            VerifyDeployment(expected, token);
            token.ThrowIfCancellationRequested();
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private sealed class DeploymentLease : IDisposable
    {
        internal readonly Stack<IDisposable> Handles = new();
        public void Dispose()
        {
            lock (Handles)
                while (Handles.TryPop(out IDisposable? handle)) handle.Dispose();
        }
    }

    public CoreHlsCaptureEngineV1(int maxPinnedSnapshots = 8,
        long maxRetainedBytes = 512L * 1024 * 1024)
    {
        _snapshots = new(maxPinnedSnapshots, maxRetainedBytes);
    }

    public CoreHlsCaptureEngineV1(string directory, ReadOnlySpan<byte> authorityKey, bool create,
        int maxPinnedSnapshots = 8, long maxRetainedBytes = 512L * 1024 * 1024)
    {
        _snapshots = new(directory, authorityKey, create, maxPinnedSnapshots, maxRetainedBytes);
    }

    /// <summary>Revalidate retained inputs for a new unqualified run. No Csc evidence transfers.</summary>
    public CoreHlsCompilationRequestV1 Reopen(string snapshotSha256, string captureSha256,
        CoreHlsRequestInputV2 context, CancellationToken token = default) =>
        _snapshots.Reopen(CreateRunId(), snapshotSha256, captureSha256, context, token);

    public CoreHlsProjectRetentionV1 GetProjectRetention(string projectId) =>
        _snapshots.GetProjectRetention(projectId);

    public const string ProjectPinSchema = "hardwarebridge/project-pin/v1";

    public CoreHlsProjectPinV1 ReadProjectPin(string projectId, CancellationToken token = default) =>
        _snapshots.ProjectPin(projectId, null, null, token);

    internal CoreHlsProjectPinV1 ReadLocalPredecessor(string projectId, CancellationToken token) =>
        _snapshots.ProjectPin(projectId, null, null, token, localRead: true);

    internal void ValidateLocalPublicationScope(LocalPublicationScope scope, Guid claimId,
        LocalCompilerHost.Scope origin, CancellationToken token,
        LocalPublicationScope.PublicationAuthorizationRequest? authorization = null, LocalPublicationScope.AuthorizationValidation validation = LocalPublicationScope.AuthorizationValidation.Registered) =>
        _snapshots.ValidateLocalPublicationScope(scope, claimId, origin, token, authorization, validation);

    internal LocalPublicationScope.StoreAdmission AdmitLocal(LocalPublicationScope scope, CancellationToken token) =>
        _snapshots.AdmitLocal(scope, token);

    internal DateTimeOffset RenewLocalLease(LocalPublicationScope scope, CancellationToken token) =>
        _snapshots.RenewLocalLease(scope, token);

    internal CoreHlsLocalPublicationReceipt LocalPublicationOutcome(LocalPublicationScope scope,
        LocalPublicationScope.PublicationAuthorizationRequest authorization, bool advance, CancellationToken token) =>
        _snapshots.LocalPublicationOutcome(scope, authorization, advance, token);

    internal CoreHlsProjectPinV1 RevokeAuthorizedLocalLease(LocalPublicationScope scope,
        LocalPublicationScope.PublicationAuthorizationRequest authorization, CancellationToken token) =>
        _snapshots.RevokeAuthorizedLocalLease(scope, authorization, token);

    internal void ReleaseLocal(Guid attempt, Guid lease) => _snapshots.ReleaseLocal(attempt, lease);

    /// <summary>Confirms the original Local retention revision. Returns a historical observation without an active lease.</summary>
    public CoreHlsProjectPinV1 ReconcileLocalAdmission(CoreHlsAdvanceUncertainException pending,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(pending);
        return _snapshots.ReconcileLocalAdmission(pending, token);
    }

    internal LocalPublicationScope.StoreAdmission ReconcileLocalAdmission(LocalPublicationScope scope,
        CoreHlsAdvanceUncertainException pending, CancellationToken token) =>
        _snapshots.ReconcileLocalAdmission(scope, pending, token);

    internal byte[] ReadLocal(LocalPublicationScope scope, CancellationToken token) =>
        _snapshots.ReadLocal(scope, token, copyBytes: true);

    internal (LocalPublicationScope.PublicationDocument Checkpoint, CoreHlsLocalPublishedProject Origin, string HwirSha256, FileStream CaptureHandle) ReadPreflightPredecessorBir(LocalPublicationScope scope,
        LocalScalarCheckpointInputs inputs, CancellationToken token) =>
        _snapshots.ReadPreflightPredecessorBir(scope, inputs, token);

    internal (LocalPublicationScope.PublicationDocument Checkpoint, CoreHlsLocalPublishedProject Origin,
        string HwirSha256, FileStream CaptureHandle, LocalPublicationScope.PredecessorReadLease Lease)
        ReadPreflightPredecessorBirAndLease(LocalPublicationScope scope, LocalScalarCheckpointInputs inputs,
            CancellationToken token) => _snapshots.ReadPreflightPredecessorBirAndLease(scope, inputs, token);

    internal DateTimeOffset RenewPredecessorReadLease(LocalPublicationScope scope,
        LocalPublicationScope.PredecessorReadLease lease, CancellationToken token) =>
        _snapshots.RenewPredecessorReadLease(scope, lease, token);

    internal CoreHlsProjectPinV1 ReleasePredecessorReadLease(LocalPublicationScope scope,
        LocalPublicationScope.PredecessorReadLease lease, CancellationToken token) =>
        _snapshots.ReleasePredecessorReadLease(scope, lease, token);

    internal void ReleasePredecessorReadLeaseForCleanup(Guid attempt, Guid claim, Guid lease) =>
        _snapshots.ReleasePredecessorReadLeaseForCleanup(attempt, claim, lease);

    internal LocalPublicationScope.PublicationDocument ReadPredecessorBir(LocalPublicationScope scope, CancellationToken token) =>
        _snapshots.ReadPredecessorBir(scope, token);

    internal void VerifyLocalCapture(LocalPublicationScope scope, CancellationToken token) =>
        _snapshots.ReadLocal(scope, token, copyBytes: false);

    /// <summary>Open an existing store solely to confirm a retained uncertain outcome.
    /// Checking the exact proposed revision precedes ordinary workspace maintenance.</summary>
    public static CoreHlsProjectPinV1 ReconcileLocalAdmission(string directory, ReadOnlySpan<byte> authorityKey,
        CoreHlsAdvanceUncertainException pending, int maxPinnedSnapshots = 8,
        long maxRetainedBytes = 512L * 1024 * 1024, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(pending);
        token.ThrowIfCancellationRequested();
        return ReconcileLocalAdmission(directory, authorityKey,
            pending.LocalAdmissionRecovery ?? throw new InvalidDataException("Expected an unconfirmed Local admission."),
            maxPinnedSnapshots, maxRetainedBytes, token);
    }

    /// <summary>Reconcile from the original trusted Host pins after restart. Never renews the lease.</summary>
    public static CoreHlsProjectPinV1 ReconcileLocalAdmission(string directory, ReadOnlySpan<byte> authorityKey,
        CoreHlsLocalAdmissionRecoveryPin recovery, int maxPinnedSnapshots = 8,
        long maxRetainedBytes = 512L * 1024 * 1024, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        token.ThrowIfCancellationRequested();
        using var workspace = new CaptureWorkspace(directory, authorityKey, maxPinnedSnapshots, maxRetainedBytes,
            create: false, recoveryOnly: true);
        return workspace.ReconcileLocalAdmission(recovery, token);
    }

    internal CoreHlsLocalPublicationReceipt ReconcileLiveLocalPublication(
        CoreHlsLocalPublicationRecoveryPin recovery, string stagedWorkspace, ReadOnlyMemory<byte> workspaceManifest,
        LocalAdmissionContext admission, Action verifyLiveRecovery, CancellationToken token) =>
        _snapshots.ReconcileLiveLocalPublication(recovery, stagedWorkspace, workspaceManifest, admission, verifyLiveRecovery, token);

    /// <summary>Read the exact original publication after a lost acknowledgment. No lease or publish capability is issued.</summary>
    public static CoreHlsLocalPublicationReceipt ReconcileLocalPublication(string directory, ReadOnlySpan<byte> authorityKey,
        CoreHlsLocalPublicationRecoveryPin recovery, int maxPinnedSnapshots = 8,
        long maxRetainedBytes = 512L * 1024 * 1024, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        token.ThrowIfCancellationRequested();
        using var workspace = new CaptureWorkspace(directory, authorityKey, maxPinnedSnapshots, maxRetainedBytes,
            create: false, recoveryOnly: true);
        return workspace.ReconcileLocalPublication(recovery, token);
    }

    /// <summary>Confirm the original Local receipt and verify the corresponding staged snapshot after restart.</summary>
    public static CoreHlsLocalPublicationReceipt ReconcileLocalPublication(string directory, ReadOnlySpan<byte> authorityKey,
        CoreHlsLocalPublicationRecoveryPin recovery, string stagedWorkspace, ReadOnlyMemory<byte> workspaceManifest,
        int maxPinnedSnapshots = 8, long maxRetainedBytes = 512L * 1024 * 1024, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagedWorkspace);
        token.ThrowIfCancellationRequested();
        using var workspace = new CaptureWorkspace(directory, authorityKey, maxPinnedSnapshots, maxRetainedBytes,
            create: false, recoveryOnly: true);
        return workspace.ReconcileLocalPublication(recovery, token, stagedWorkspace, workspaceManifest);
    }

    /// <summary>Reconcile a lost acknowledgement against authenticated workspace
    /// state. Never retry Advance or infer success from matching project contents
    /// at a later generation. The caller must also review the returned retention.</summary>
    public CoreHlsProjectPinV1 ReconcileProjectPin(string projectId, CoreHlsAdvanceUncertainException pending,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (!_snapshots.OwnsAdvance(pending))
            throw new InvalidDataException("Workspace or authority slot differs from the pending advance.");
        CoreHlsProjectPinV1 current = _snapshots.ProjectPin(projectId, null, null, token, reconcile: true);
        if (current.Generation != pending.ProposedGeneration ||
            current.LedgerSha256 != pending.ProposedLedgerSha256)
            throw new CoreHlsPinConflictException(current);
        return current;
    }

    /// <summary>Verify the original replacement and its scalar request in this session.
    /// No new authority generation may be issued during either selection check.</summary>
    public CoreHlsProjectPinV1 ReconcileProjectRequest(CoreHlsProjectPinV1 before,
        CoreHlsAdvanceUncertainException pending, CoreHlsCompilationRequestV1 request,
        CoreHlsRequestInputV2 input, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(input);
        token.ThrowIfCancellationRequested();
        if (pending.PreviousGeneration != before.Generation || pending.PreviousLedgerSha256 != before.LedgerSha256)
            throw new InvalidDataException("Pending advance is not this project replacement.");
        request.RequireIssued(token);
        _snapshots.ClaimProjectReplacement(before, pending, request.Run, token);
        var current = ReconcileProjectPin(before.ProjectId, pending, token);
        var pin = current.Retention ?? throw new InvalidDataException("Missing replacement retention.");
        var verified = _snapshots.CreateRequestCore(request.Run, input.Root, input.Intent, input.Target,
            input.CanonicalCompanionJson, token, pin, request.RequestSha256, current);
        if (!verified.RequestBytes.AsSpan().SequenceEqual(request.RequestBytes))
            throw new InvalidDataException("Scalar request changed during reconciliation.");
        token.ThrowIfCancellationRequested();
        return current;
    }

    /// <summary>After ReadProjectPin recovery and independent revision review, verify
    /// both destinations and retained content under the ledger lock. This does
    /// not attribute a historical commit or issue a live compiler lease.</summary>
    public void VerifyRecoveredPublication(CoreHlsProjectPinV1 reviewedRevision,
        CoreHlsPublicationInterruptedException interrupted, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(reviewedRevision);
        ArgumentNullException.ThrowIfNull(interrupted);
        _snapshots.VerifyRecoveredPublication(reviewedRevision, interrupted, token);
    }

    /// <summary>Call after acquiring the replacement lease and reviewing the current pin.
    /// Any intervening ledger commit requires a new decision.</summary>
    public CoreHlsProjectPinV1 ReplaceProjectPin(CoreHlsProjectPinV1 expected, CoreHlsCaptureRunV1 replacement,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacement);
        return _snapshots.ProjectPin(expected.ProjectId, expected, replacement, token);
    }

    /// <summary>Replace a project pin and return diagnostics scoped to that call.
    /// The caller's correlation ID carries no workspace authority.</summary>
    public CoreHlsProjectPinV1 ReplaceProjectPin(CoreHlsProjectPinV1 expected, CoreHlsCaptureRunV1 replacement,
        Guid correlationId, out CoreHlsProjectPinMeasurementV1? measurement, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacement);
        if (correlationId == Guid.Empty)
            throw new ArgumentException("Expected a non-empty measurement correlation ID.", nameof(correlationId));
        return _snapshots.MeasureProjectReplacement(expected, replacement, correlationId, out measurement, token);
    }

    public CoreHlsProjectPinV1 ReleaseProjectPin(CoreHlsProjectPinV1 expected, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Retention is null) throw new InvalidDataException("Release requires an existing project pin.");
        return _snapshots.ProjectPin(expected.ProjectId, expected, null, token);
    }

    /// <summary>Open the retained project with a new lease and no inherited Csc evidence.</summary>
    public CoreHlsCompilationRequestV1 ReopenProject(CoreHlsProjectRetentionV1 expected,
        CoreHlsRequestInputV2 context, CancellationToken token = default) =>
        _snapshots.ReopenProject(CreateRunId(), expected, context, token);

    public const string ProjectRequestReuseSchema = "hardwarebridge/project-request-reuse/v1";

    /// <summary>Reopen a source project for the same independently approved selection.
    /// The Host holds the current input lease throughout the call and revalidates the
    /// selection and directory membership. A fresh observation still requires a new run.</summary>
    public CoreHlsCompilationRequestV1 ReopenProjectRequest(CoreHlsProjectReusePinsV1 approved,
        string currentSelectionSha256, InputLease currentInputs, CoreHlsRequestInputV2 context,
        bool requireFreshCscEvidence, CancellationToken token = default)
        => ReopenChecked(null, approved, currentSelectionSha256, currentInputs, context, requireFreshCscEvidence, token);

    /// <summary>Compare the approved ledger again under the new lease's commit lock.</summary>
    public CoreHlsCompilationRequestV1 ReopenProjectRequest(CoreHlsProjectPinV1 approvedRevision,
        CoreHlsProjectReusePinsV1 approved, string currentSelectionSha256, InputLease currentInputs,
        CoreHlsRequestInputV2 context, bool requireFreshCscEvidence, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(approvedRevision);
        ArgumentNullException.ThrowIfNull(approved);
        if (approvedRevision.Schema != ProjectPinSchema)
            throw new NotSupportedException("Unsupported project pin schema.");
        if (approvedRevision.Retention is null || approvedRevision.Retention != approved.Project ||
            approvedRevision.ProjectId != approved.Project.ProjectId)
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale, "Revision differs from approved project.");
        return ReopenChecked(approvedRevision, approved, currentSelectionSha256, currentInputs, context,
            requireFreshCscEvidence, token);
    }

    /// <summary>Reopen one approved scalar and its independently pinned transition.
    /// The caller owns the returned Run and releases it once. Neither request
    /// carries fresh compiler evidence.</summary>
    public CoreHlsTransitionRequestV1 ReopenProjectTransition(CoreHlsProjectPinV1 approvedRevision,
        CoreHlsProjectReusePinsV1 approved, string currentSelectionSha256, InputLease currentInputs,
        CoreHlsRequestInputV2 context, CoreHlsTransitionV1 transition, string expectedTransitionSha256,
        bool requireFreshCscEvidence, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(transition);
        if (!IsSha(expectedTransitionSha256) || !expectedTransitionSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("CWHLS3001: expected an independently approved transition SHA-256.");
        ArgumentNullException.ThrowIfNull(currentInputs);
        if (currentInputs.Approval is { } deployment && deployment.TransitionRequestSha256 != expectedTransitionSha256)
            throw new InvalidDataException("CWHLS3001: transition outside the approved deployment.");
        CoreHlsCompilationRequestV1 scalar = ReopenProjectRequest(approvedRevision, approved, currentSelectionSha256, currentInputs,
            context, requireFreshCscEvidence, token);
        try
        {
            CoreHlsTransitionRequestV1 result = scalar.WithTransition(transition);
            if (result.ScalarRequestSha256 != approved.RequestSha256 || result.RequestSha256 != expectedTransitionSha256)
                throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale,
                    "CWHLS3001: retained scalar or transition differs from the approved selection.");
            currentInputs.CheckLive();
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch { Release(scalar.Run); throw; }
    }

    private CoreHlsCompilationRequestV1 ReopenChecked(CoreHlsProjectPinV1? revision,
        CoreHlsProjectReusePinsV1 approved, string currentSelectionSha256, InputLease currentInputs,
        CoreHlsRequestInputV2 context, bool requireFreshCscEvidence, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (requireFreshCscEvidence)
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.FreshRunRequired,
                "A reopened lease cannot establish fresh compiler execution.");
        try { return ReopenApprovedProject(approved, currentSelectionSha256, currentInputs, context, token, revision); }
        catch (CoreHlsPinConflictException error) when (revision is null)
        {
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale,
                "Workspace changed during project reopen. Review the current pin.", error);
        }
        catch (FileNotFoundException error)
        {
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Missing, "Required workspace file is missing.", error);
        }
        catch (InvalidDataException error)
        {
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Untrusted,
                "Cannot verify the retained capture, context or authority.", error);
        }
    }

    private CoreHlsCompilationRequestV1 ReopenApprovedProject(CoreHlsProjectReusePinsV1 approved,
        string currentSelectionSha256, InputLease currentInputs, CoreHlsRequestInputV2 context, CancellationToken token,
        CoreHlsProjectPinV1? revision)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(approved.Project);
        ArgumentNullException.ThrowIfNull(currentInputs);
        ArgumentNullException.ThrowIfNull(context);
        currentInputs.CheckLive();
        if (WorkspaceTrust == CoreHlsWorkspaceTrustV1.InMemory ||
            new[] { approved.SelectionSha256, approved.RequestSha256, approved.ManifestSha256,
                approved.EnvironmentSha256, approved.Project.SnapshotSha256, approved.Project.CaptureSha256,
                approved.Project.CompilerGraphSha256 }.Any(pin => !IsSha(pin) || !pin.All(char.IsAsciiHexDigitLower)))
            throw new InvalidDataException("Untrusted project reuse pins or missing persistent authority.");
        if (approved.TargetFramework is not ("net10.0" or "net11.0") ||
            approved.Configuration is not ("Debug" or "Release") ||
            approved.RuntimeIdentifier is { } rid && (string.IsNullOrWhiteSpace(rid) || rid.Length > 256 || rid.Any(char.IsControl)))
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Incompatible, "Incompatible project selection.");
        if (currentInputs.Approval is { } deployment && (deployment.SelectionSha256 != currentSelectionSha256 ||
                deployment.ScalarRequestSha256 != approved.RequestSha256) ||
            approved.SelectionSha256 != currentSelectionSha256 || approved.ManifestSha256 != currentInputs.Manifest ||
            currentInputs.GlobalProperties.TryGetValue("TargetFramework", out var framework) && framework != approved.TargetFramework ||
            currentInputs.GlobalProperties.GetValueOrDefault("Configuration") != approved.Configuration ||
            approved.EnvironmentSha256 != currentInputs.Challenge.EnvironmentSha256 ||
            approved.RuntimeIdentifier != currentInputs.RuntimeIdentifier ||
            context.Configuration != "ExplicitFilesOnly" && context.Configuration != approved.Configuration ||
            context.TargetFramework != "unspecified" && context.TargetFramework != approved.TargetFramework)
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale,
                "Stale selection, SDK manifest or environment. Fresh capture required.");
        HashSet<string> sdk = currentInputs.CheckSdkMembership(token);
        if (currentInputs.Approval is not null &&
            SourceWriteObservationV1.MeasureBaseline(currentInputs.Challenge.SourceRoot, token) !=
                currentInputs.Challenge.BaselineSha256)
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale,
                "Approved source tree or SDK directory inventory changed.");
        currentInputs.CheckLive();
        CoreHlsCompilationRequestV1 request = _snapshots.ReopenSelection(CreateRunId(), approved.Project, context, token, null,
            approved, currentInputs, revision);
        try
        {
            HashSet<string> finalDirectories = currentInputs.CheckSdkMembership(token);
            if (currentInputs.Approval is null && !sdk.SetEquals(finalDirectories))
                throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale, "SDK directory membership changed during reopen.");
            if (currentInputs.Approval is not null &&
                SourceWriteObservationV1.MeasureBaseline(currentInputs.Challenge.SourceRoot, token) !=
                    currentInputs.Challenge.BaselineSha256)
                throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale, "Approved source tree changed during reopen.");
            currentInputs.CheckLive();
            token.ThrowIfCancellationRequested();
            return request;
        }
        catch { Release(request.Run); throw; }
    }

    /// <summary>Commit the exact reopened request and its Core retention manifest under the project lock.</summary>
    public byte[] PublishReopenedProject(CoreHlsProjectRetentionV1 expected, CoreHlsCompilationRequestV1 restored,
        string requestPath, string manifestPath, CoreHlsTransitionV1? transition = null, CancellationToken token = default) =>
        _snapshots.PublishReopenedProject(expected, restored, requestPath, manifestPath, transition, token);

    /// <summary>Publish the already bound transition without rebuilding it from caller-owned equations.</summary>
    public byte[] PublishReopenedTransition(CoreHlsProjectRetentionV1 expected, CoreHlsTransitionRequestV1 restored,
        string expectedTransitionSha256, string requestPath, string manifestPath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(restored);
        if (restored.RequestSha256 != expectedTransitionSha256 || expectedTransitionSha256 == restored.ScalarRequestSha256)
            throw new InvalidDataException("CWHLS3001: transition publication differs from approval.");
        return _snapshots.PublishReopenedTransition(expected, restored, requestPath, manifestPath, token);
    }

    /// <summary>Extend a live persistent lease by one hour from the authority clock.</summary>
    public DateTimeOffset RenewLease(CoreHlsCaptureRunV1 run, CancellationToken token = default) =>
        _snapshots.RenewLease(run, token);

    /// <summary>Verify the existing run lease and retained project without renewing the run.</summary>
    public void VerifyRetainedRunLease(CoreHlsCaptureRunV1 run, CoreHlsProjectRetentionV1 project,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        _snapshots.VerifyRetainedRunLease(run, project, token);
    }

    /// <summary>Preserve an accepted variant and all its stage roots under a separate caller-owned pin.
    /// Use the returned identity for reopen and UnpinProject when the variant is retired.</summary>
    public CoreHlsProjectRetentionV1 RetainProjectVariant(CoreHlsProjectRetentionV1 expected,
        string variantProjectId, CancellationToken token = default) =>
        _snapshots.RetainProjectVariant(expected, variantProjectId, token);

    /// <summary>Retain exactly the selected project roots and their reachable dependencies under a separate pin.</summary>
    public CoreHlsProjectRetentionV1 RetainProjectVariantWithRoots(CoreHlsProjectRetentionV1 expected,
        string variantProjectId, IReadOnlyList<CoreHlsCompilerStageRootV1> selectedRoots, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(selectedRoots);
        return _snapshots.RetainProjectVariant(expected, variantProjectId, token, selectedRoots);
    }

    /// <summary>Snapshot the exact workspace-owned selection for compare-and-release.
    /// The returned receipt is local to this SDK operation and is not publication evidence.</summary>
    public CoreHlsVariantRetentionV1 RetainPhysicalVariant(CoreHlsProjectRetentionV1 expected,
        string variantProjectId, IReadOnlyList<CoreHlsCompilerStageRootV1> selectedRoots, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(selectedRoots);
        token.ThrowIfCancellationRequested();
        CoreHlsCompilerStageRootV1[] selection = selectedRoots.Take(257).ToArray();
        if (selection.Length is < 1 or > 256 || selection.Length != selectedRoots.Count ||
            selection.Any(root => root is not { WorkspaceOwned: true }))
            throw new InvalidDataException("Expected 1 to 256 workspace-owned variant roots.");
        return _snapshots.BindPhysicalVariant(_variantScope, expected, variantProjectId, selection, null, token);
    }

    /// <summary>Claim the original physical retention once on the engine that
    /// attempted it. A later ledger revision cannot prove the original operation.</summary>
    public CoreHlsVariantRetentionV1 ReconcilePhysicalVariant(CoreHlsAdvanceUncertainException pending,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(pending);
        return _snapshots.ReconcilePhysicalVariant(_variantScope, pending, token);
    }

    /// <summary>Reacquire an existing physical retention after restart. Does not create a project or a lease.</summary>
    public CoreHlsVariantRetentionV1 ReacquirePhysicalVariant(CoreHlsProjectRetentionV1 originalSource,
        string variantProjectId, Guid retentionId, IReadOnlyList<CoreHlsCompilerStageRootV1> expectedRoots,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expectedRoots);
        token.ThrowIfCancellationRequested();
        CoreHlsCompilerStageRootV1[] roots = expectedRoots.Take(257).ToArray();
        if (retentionId == Guid.Empty || roots.Length > 256 || roots.Length != expectedRoots.Count ||
            roots.Any(root => root is not { WorkspaceOwned: true }) || roots.Distinct().Count() != roots.Length)
            throw new InvalidDataException("Expected a retention identity and an exact physical root set.");
        return _snapshots.BindPhysicalVariant(_variantScope, originalSource, variantProjectId, roots, retentionId, token);
    }

    /// <summary>Reopen only the exact retention generation, including when a project ID and
    /// its content pins have been reused. No execution evidence is transferred.</summary>
    public CoreHlsCompilationRequestV1 ReopenPhysicalVariant(CoreHlsVariantRetentionV1 receipt,
        CoreHlsRequestInputV2 context, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!ReferenceEquals(receipt.Scope, _variantScope))
            throw new InvalidDataException("Reacquire the retained selection on this workspace handle.");
        return _snapshots.ReopenSelection(CreateRunId(), receipt.Variant, context, token, receipt);
    }

    /// <summary>Refuse retirement if any stage was added, replaced or removed since retention.</summary>
    public void ReleasePhysicalVariant(CoreHlsVariantRetentionV1 receipt, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!ReferenceEquals(receipt.Scope, _variantScope))
            throw new InvalidDataException("Reacquire the exact variant selection on this workspace handle.");
        _snapshots.ReleasePhysicalVariant(receipt, token);
    }

    /// <summary>Retire one exact root. Content remains until a separate collection of unreachable objects.</summary>
    public void ReleaseCompilerStageRoot(CoreHlsProjectRetentionV1 expected,
        CoreHlsCompilerStageRootV1 root, CancellationToken token = default) =>
        _snapshots.ReleaseStageRoot(expected, root, token);

    public void PinProject(string projectId, CoreHlsCaptureRunV1 run) => _snapshots.PinProject(projectId, run);

    public void PinProject(string projectId, CoreHlsCaptureRunV1 run, CancellationToken token) =>
        _snapshots.PinProject(projectId, run, token);

    public void ReplaceProjectPin(string projectId, string expectedSnapshotSha256,
        string expectedCaptureSha256, CoreHlsCaptureRunV1 replacement) =>
        _snapshots.ReplaceProjectPin(projectId, expectedSnapshotSha256, expectedCaptureSha256, replacement);

    public void ReplaceProjectPin(string projectId, string expectedSnapshotSha256,
        string expectedCaptureSha256, CoreHlsCaptureRunV1 replacement, CancellationToken token) =>
        _snapshots.ReplaceProjectPin(projectId, expectedSnapshotSha256, expectedCaptureSha256, replacement, token);

    /// <summary>Reject an already stale update before consuming a Csc run. RetainProject repeats the check at commit.</summary>
    public void CheckProjectUpdate(string projectId, string captureSha256,
        (string Snapshot, string Capture)? expected = null) =>
        _snapshots.CheckProjectUpdate(projectId, captureSha256, expected);

    /// <summary>Return the committed identities without rereading a concurrently replaceable project pin.</summary>
    public CoreHlsProjectRetentionV1 RetainProject(string projectId, CoreHlsCaptureRunV1 run,
        (string Snapshot, string Capture)? expected = null, CancellationToken token = default) =>
        _snapshots.RetainProject(projectId, run, expected, token);

    /// <summary>Publish a fresh binding and retain its project through the workspace journal.</summary>
    public CoreHlsProjectRetentionV1 PublishProjectBinding(string projectId, CoreHlsCaptureRunV1 run,
        string requestPath, byte[] request, string receiptPath, byte[] receipt,
        (string Snapshot, string Capture)? expected = null, CancellationToken token = default) =>
        _snapshots.RetainProject(projectId, run, expected, token,
            new CapturePublication(requestPath, request, receiptPath, receipt));

    /// <summary>Publish only the transport bytes checked against independent host pins.
    /// Keep the owned copies through the conditional retention commit.</summary>
    public CoreHlsProjectRetentionV1 PublishProjectBinding(string projectId, CoreHlsCompilationRequestV1 issued,
        string requestPath, byte[] request, string requestPin, string receiptPath, byte[] receipt, string receiptPin,
        (string Snapshot, string Capture)? expected = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        issued.RequireIssuedOwner();
        CapturePublication publication = new CapturePublication(requestPath, request, receiptPath, receipt);
        CoreHlsCaptureBindingReceiptV1.VerifyTransfer(issued, publication.Request, requestPin, publication.Receipt, receiptPin);
        return _snapshots.RetainProject(projectId, issued.Run, expected, token, publication);
    }

    public CoreHlsProjectRetentionV1 PublishProjectBinding(string projectId, CoreHlsTransitionRequestV1 issued,
        string requestPath, byte[] request, string requestPin, string receiptPath, byte[] receipt, string receiptPin,
        string scalarRequestPin, (string Snapshot, string Capture)? expected = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        issued.RequireIssuedOwner();
        CapturePublication publication = new CapturePublication(requestPath, request, receiptPath, receipt);
        CoreHlsCaptureBindingReceiptV1.VerifyTransfer(issued, publication.Request, requestPin, publication.Receipt, receiptPin,
            scalarRequestPin);
        return _snapshots.RetainProject(projectId, issued.Run, expected, token, publication);
    }

    /// <summary>Read Host stage roots for the exact retained capture and compiler graph.</summary>
    public IReadOnlyList<CoreHlsCompilerStageRootV1> GetCompilerStageRoots(CoreHlsProjectRetentionV1 expected,
        CancellationToken token = default) => _snapshots.CompilerStageRoots(expected, null, token);

    /// <summary>Intersect exact stage artifact addresses supplied by Core. An empty set
    /// discovers all checkpoints. Open the chosen manifest with WithRetainedCompilerCheckpoint.</summary>
    public CoreHlsCheckpointSelectionV1 FindCompilerCheckpoints(CoreHlsProjectRetentionV1 expected,
        IReadOnlyList<string> requiredStageArtifacts, CancellationToken token = default) =>
        _snapshots.FindCompilerCheckpoints(expected, requiredStageArtifacts, token);

    /// <summary>Attach an already committed Host artifact to the exact retained compiler graph.</summary>
    public void RetainCompilerStageRoot(CoreHlsProjectRetentionV1 expected, CoreHlsCompilerStageRootV1 root,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        _snapshots.CompilerStageRoots(expected, root, token);
    }

    /// <summary>Commit a Host stage root and its dependency closure in the capture workspace.</summary>
    public void PublishCompilerStageGraph(CoreHlsProjectRetentionV1 expected, CoreHlsCompilerStageRootV1 root,
        IReadOnlyList<CoreHlsCompilerStageArtifactV1> artifacts, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(artifacts);
        _snapshots.PublishStageGraph(expected, root, artifacts, token);
    }

    /// <summary>Use a checkpoint while its project pin and dependency closure are protected from collection.
    /// The callback must not call back into the workspace.</summary>
    public bool WithRetainedCompilerCheckpoint(CoreHlsProjectRetentionV1 expected, string manifest,
        Action<byte[]> use, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(use);
        return _snapshots.WithRetainedCheckpoint(expected, manifest, use, token);
    }

    public CoreHlsCompilerStageArtifactV1 ReadCompilerStageArtifact(string digest) =>
        _snapshots.ReadStageArtifact(digest);

    /// <summary>Read only artifacts reachable from this exact project version while holding its authority lock.</summary>
    public CoreHlsCompilerStageArtifactV1 ReadCompilerStageArtifact(CoreHlsProjectRetentionV1 expected,
        string digest, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return _snapshots.ReadStageArtifact(digest, expected, token);
    }

    public void UnpinProject(string projectId, string snapshotSha256, string captureSha256) =>
        _snapshots.UnpinProject(projectId, snapshotSha256, captureSha256);

    public void UnpinProject(string projectId, string snapshotSha256, string captureSha256, CancellationToken token) =>
        _snapshots.UnpinProject(projectId, snapshotSha256, captureSha256, token);

    public void CollectUnleasedCaptures() => _snapshots.CollectUnleasedCaptures();
    public void CollectUnleasedCaptures(CancellationToken token) => _snapshots.CollectUnleasedCaptures(token);

    public static string CreateRunId() => CoreHlsCaptureRunIdentityV1.Create();

    /// <summary>Expected UTF-16LE command pin for the scoped Windows CreateProcess call.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static string ScopedCommandSha256(string image, IReadOnlyList<string> arguments)
    {
        if (!Path.IsPathFullyQualified(image) || arguments.Count is < 1 or > 8192)
            throw new InvalidDataException("Invalid scoped compiler invocation.");
        string command = WindowsAppContainerV1.CommandLine(image, arguments);
        return Convert.ToHexStringLower(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(command.AsSpan())));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static void VerifyLiveCompilerToken(Microsoft.Win32.SafeHandles.SafeProcessHandle process, string profile)
        => WindowsAppContainerV1.VerifyLiveToken(process, profile);

    /// <summary>Read a bounded local capture input. Content approval is checked by the consuming operation.</summary>
    public static byte[] ReadCaptureInput(string path, int maximumBytes, CancellationToken token = default)
        => ReadCaptureInput(path, maximumBytes, null, token);

    /// <summary>Inspect the security descriptor of the same pinned file whose bytes are read.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static byte[] ReadAuthorityInput(string path, int maximumBytes,
        Action<System.Security.AccessControl.FileSecurity> checkAccess, CancellationToken token = default)
        => ReadCaptureInput(path, maximumBytes, checkAccess ?? throw new ArgumentNullException(nameof(checkAccess)), token);

    private static byte[] ReadCaptureInput(string path, int maximumBytes,
        Action<System.Security.AccessControl.FileSecurity>? checkAccess, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maximumBytes is < 1 or > CoreCSharpHlsRequestV2.MaxRequestBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        using FileStream stream = GeneratedOutputCapture.OpenPinnedRead(Path.GetFullPath(path));
        if (checkAccess is not null)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            checkAccess(stream.GetAccessControl());
        }
        long length = stream.Length;
        if (length < 1 || length > maximumBytes)
            throw new InvalidDataException("A bound input file is empty or exceeds its size limit.");
        byte[] bytes = GC.AllocateUninitializedArray<byte>((int)length);
        for (int offset = 0; offset < bytes.Length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(bytes.AsSpan(offset, Math.Min(65536, bytes.Length - offset)));
        }
        if (stream.ReadByte() != -1) throw new InvalidDataException("Input file changed while being read.");
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    /// <summary>Open a local content-addressed input without allocating the whole file.
    /// The evidence reader verifies its exact length and digest while streaming.</summary>
    public static Stream OpenExecutionInput(string directory, string digest, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(directory) ||
            directory.StartsWith(@"\\", StringComparison.Ordinal) || directory != Path.GetFullPath(directory) ||
            new DriveInfo(Path.GetPathRoot(directory)!).DriveType != DriveType.Fixed ||
            digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("CWHLS3011: expected local immutable inventory and lowercase digest.");
        return GeneratedOutputCapture.OpenPinnedRead(Path.Combine(directory, digest));
    }

    /// <summary>Host supplies the approved, provisioned AppContainer SID independently of project inputs.</summary>
    public static int RunAppContainerCscCapture(IReadOnlyList<string> arguments, string appContainerSid,
        TimeSpan timeout, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appContainerSid);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return global::HardwareBridge.CscLaunchProbe.CscCaptureHost.Run(arguments, timeout, token, appContainerSid);
    }

    /// <summary>Produce the pinned evaluation portion of exact capture. No target observation is inferred.</summary>
    public static async Task<LinuxIsolatedExecutorV1.EvaluationResult> EvaluateLinuxCaptureAsync(
        LinuxIsolatedExecutorV1.Request command, string hostOutput, string sandboxOutput,
        string executableSha256, string manifestSha256, string buildRunId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var args = command.Arguments.Take(8193).ToArray();
        if (args.Length is < 7 or > 8192 || !CoreHlsCaptureRunIdentityV1.IsValid(buildRunId) ||
            !IsSha(manifestSha256) || !manifestSha256.All(char.IsAsciiHexDigitLower) ||
            !args.Contains("--build-run-id=" + buildRunId, StringComparer.Ordinal) ||
            !args.Contains("--input-pin-manifest-sha256=" + manifestSha256, StringComparer.Ordinal))
            throw new InvalidDataException("CWHLS3011: Linux evaluation requires independent build and manifest pins.");
        LinuxIsolatedExecutorV1.EvaluationResult result = await LinuxIsolatedExecutorV1.EvaluateAsync(command with { Arguments = args }, hostOutput,
            sandboxOutput, executableSha256, token).ConfigureAwait(false);
        using JsonDocument doc = ParseStrictDocument(result.GraphBytes, "CWHLS3011: isolated evaluation");
        JsonElement graph = doc.RootElement;
        JsonElement closure = graph.GetProperty("sdkImportClosure");
        if (Text(graph, "disposition") != "evaluation-only-unqualified" ||
            Text(graph, "buildRunId") != buildRunId || Text(graph, "root") != args[0] ||
            Text(graph, "sdkDirectory") != args[1] || Text(closure, "rootProject") != args[0] ||
            Text(closure, "sdkDirectory") != args[1] || Text(closure, "manifestSha256") != manifestSha256 ||
            !Boolean(closure, "sdkImportsVerified") || Boolean(closure, "sdkClosureComplete"))
            throw new InvalidDataException("CWHLS3011: inconsistent isolated evaluation graph.");
        ValidateGraphClosure(graph, closure, token);
        token.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>Opt-in diagnostic index alongside the validated legacy graph.</summary>
    public static async Task<(LinuxIsolatedExecutorV1.EvaluationResult Evaluation, byte[] Index, string IndexSha256)>
        EvaluateLinuxCaptureWithIndexAsync(LinuxIsolatedExecutorV1.Request command, string hostOutput, string sandboxOutput,
            string executableSha256, string manifestSha256, string buildRunId, CancellationToken token = default)
    {
        LinuxIsolatedExecutorV1.EvaluationResult evaluation = await EvaluateLinuxCaptureAsync(command, hostOutput, sandboxOutput,
            executableSha256, manifestSha256, buildRunId, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using JsonDocument document = ParseStrictDocument(evaluation.GraphBytes, "CWHLS3011: exact evaluation index");
        JsonElement graph = document.RootElement;
        var index = CoreHlsExactEvaluationV2.Encode(graph, graph.GetProperty("sdkImportClosure"), token);
        return (evaluation, index, Convert.ToHexStringLower(SHA256.HashData(index)));
    }

    private sealed record EvaluationFile(string Path, long Length, string Sha);

    private static Dictionary<string, EvaluationFile> ValidateGraphClosure(JsonElement graph, JsonElement closure, CancellationToken token)
    {
        ClosureFields(graph, "schema", "disposition", "root", "rootProjectSha256", "sdkDirectory",
            "globalProperties", "nodes", "inventoryAudit", "scope", "buildRunId", "sdkImportClosure");
        string[] closureFields = ["manifestSha256", "rootProject", "sdkDirectory", "globalProperties", "nodes",
            "verifiedFileCount", "environmentSha256", "runtime", "ancestorProbes", "directoryMembership",
            "files", "sdkImportsVerified", "sdkClosureComplete", "remainingEvidence"];
        bool hasEvaluationEvidence = closure.TryGetProperty("evaluationEvidence", out JsonElement evaluationEvidence);
        if (hasEvaluationEvidence) closureFields = [.. closureFields, "evaluationEvidence"];
        ClosureFields(closure, closureFields);
        if (Text(graph, "schema") != "hardwarebridge.evaluated-project-graph/v2" ||
            !IsSha(Text(closure, "environmentSha256")))
            throw new InvalidDataException("CWHLS3011: unsupported evaluation schema or missing environment pin.");
        Dictionary<string, EvaluationFile> files = new Dictionary<string, EvaluationFile>(PathComparer);
        JsonElement rows = closure.GetProperty("files");
        if (rows.GetArrayLength() is < 1 or > 20000 || rows.GetArrayLength() != Integer(closure, "verifiedFileCount"))
            throw new InvalidDataException("CWHLS3011: invalid evaluation inventory count.");
        long remaining = 4L << 30;
        foreach (JsonElement row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            ClosureFields(row, "path", "byteLength", "sha256");
            EvaluationFile file = new EvaluationFile(Text(row, "path"), Integer(row, "byteLength"), Text(row, "sha256"));
            if (file.Length is < 0 or > 128L * 1024 * 1024 || (remaining -= file.Length) < 0 ||
                !IsSha(file.Sha) || !file.Sha.All(char.IsAsciiHexDigitLower) ||
                !Path.IsPathFullyQualified(file.Path) || file.Path.Any(char.IsControl) ||
                Path.GetFullPath(file.Path) != file.Path || !files.TryAdd(file.Path, file))
                throw new InvalidDataException("CWHLS3011: invalid or duplicate evaluation input.");
        }
        void Require(string path, string? digest = null, long? length = null)
        {
            token.ThrowIfCancellationRequested();
            if (!files.TryGetValue(path, out EvaluationFile? file) || file.Path != path || digest is not null && file.Sha != digest ||
                length is not null && file.Length != length)
                throw new InvalidDataException("CWHLS3011: evaluation inventory mismatch for " + path);
        }
        JsonElement runtime = closure.GetProperty("runtime");
        ClosureFields(runtime, "framework", "architecture", "processPath", "assemblies");
        Require(Text(runtime, "processPath"));
        HashSet<string> identities = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> assemblyPaths = new HashSet<string>(PathComparer);
        HashSet<Guid> moduleIds = new HashSet<Guid>();
        foreach (JsonElement image in runtime.GetProperty("assemblies").EnumerateArray())
        {
            ClosureFields(image, "identity", "mvid", "path", "sha256");
            Require(Text(image, "path"), Text(image, "sha256"));
            if (!identities.Add(Text(image, "identity")) || !assemblyPaths.Add(Text(image, "path")) ||
                !Guid.TryParseExact(Text(image, "mvid"), "D", out Guid mvid) || mvid == Guid.Empty ||
                !moduleIds.Add(mvid))
                throw new InvalidDataException("CWHLS3011: ambiguous evaluator assembly identity.");
        }
        if (identities.Count == 0) throw new InvalidDataException("CWHLS3011: missing evaluator assemblies.");
        HashSet<string> probes = new HashSet<string>(PathComparer);
        foreach (JsonElement probe in closure.GetProperty("ancestorProbes").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            ClosureFields(probe, "path", "exists");
            string path = Text(probe, "path");
            if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) || Path.GetFullPath(path) != path ||
                !probes.Add(path) || Boolean(probe, "exists") != files.TryGetValue(path, out EvaluationFile? existing) ||
                existing is not null && existing.Path != path)
                throw new InvalidDataException("CWHLS3011: ambiguous or inconsistent ancestor probe: " + path);
        }
        ValidateSdkDirectories(closure, files, token);
        if (hasEvaluationEvidence)
            ValidateEvaluationEvidence(evaluationEvidence, closure, files, token);
        JsonElement nodes = graph.GetProperty("nodes");
        JsonElement proofNodes = closure.GetProperty("nodes");
        string root = Text(closure, "rootProject");
        string[] requiredGaps = ["evaluation-filesystem-negative-probes", "resolver-runtime-and-environment",
            "target-time-input-closure", "Core-package-and-Update-verifier"];
        if (!closure.GetProperty("remainingEvidence").EnumerateArray().Select(item => item.GetString())
                .SequenceEqual(requiredGaps, StringComparer.Ordinal))
            throw new InvalidDataException("CWHLS3011: unsupported SDK observation boundary.");
        if (Text(graph, "root") != root || Text(graph, "sdkDirectory") != Text(closure, "sdkDirectory") ||
            !JsonElement.DeepEquals(graph.GetProperty("globalProperties"), closure.GetProperty("globalProperties")) ||
            nodes.GetArrayLength() is < 1 or > 100 || nodes.GetArrayLength() != proofNodes.GetArrayLength())
            throw new InvalidDataException("CWHLS3011: graph and closure invocation differ.");

        Dictionary<string, JsonElement> projects = new Dictionary<string, JsonElement>(PathComparer);
        Dictionary<string, JsonElement> byId = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement node in nodes.EnumerateArray())
            if (!projects.TryAdd(Text(node, "project"), node) || !byId.TryAdd(Text(node, "id"), node))
                throw new InvalidDataException("CWHLS3011: ambiguous project path in evaluated graph.");

        HashSet<string> seen = new HashSet<string>(PathComparer);
        bool? hasItemObservations = null;
        int observationRows = 0;
        foreach (JsonElement proof in proofNodes.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            bool hasEvidence = proof.TryGetProperty("observations", out JsonElement observations);
            if (hasEvaluationEvidence && !hasEvidence)
                throw new InvalidDataException("CWHLS3011: evaluation evidence requires observations for every node.");
            if (hasItemObservations is not null && hasItemObservations != hasEvidence)
                throw new InvalidDataException("CWHLS3011: mixed item observation schemas.");
            hasItemObservations = hasEvidence;
            string[] proofFields = ["path", "projectSha256", "globalProperties", "targetFramework", "configuration",
                "sdkVersion", "msbuildVersion", "references", "items", "imports", "projectAssets", "packageLock",
                "packages", "projectTargets"];
            if (hasEvidence) proofFields = [.. proofFields, "observations"];
            ClosureFields(proof, proofFields);
            string path = Text(proof, "path");
            Require(path, Text(proof, "projectSha256"));
            foreach (string role in new[] { "projectAssets", "packageLock" })
            {
                JsonElement input = proof.GetProperty(role);
                if (input.ValueKind != JsonValueKind.Null)
                {
                    ClosureFields(input, "path", "byteLength", "sha256");
                    Require(Text(input, "path"), Text(input, "sha256"), Integer(input, "byteLength"));
                }
            }
            int order = 0;
            HashSet<string> owners = new HashSet<string>(PathComparer) { path };
            foreach (JsonElement import in proof.GetProperty("imports").EnumerateArray())
            {
                ClosureFields(import, "order", "path", "owner", "condition", "sdk");
                if (Integer(import, "order") != order++ || !owners.Contains(Text(import, "owner")))
                    throw new InvalidDataException("CWHLS3011: import order or owner differs from the project import chain.");
                Require(Text(import, "owner"));
                Require(Text(import, "path"));
                owners.Add(Text(import, "path"));
            }
            Dictionary<string, int> orders = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (JsonElement item in proof.GetProperty("items").EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string kind = Text(item, "kind");
                ClosureFields(item, "kind", "order", "include", "path", "metadata", "definingProject",
                    "includeExpression", "updateExpression", "removeExpression", "condition", "metadataHistory");
                int next = orders.GetValueOrDefault(kind);
                if (kind is not ("ProjectReference" or "PackageReference" or "Analyzer" or "AdditionalFiles" or "AnalyzerConfigFiles") ||
                    Integer(item, "order") != next ||
                    (item.GetProperty("path").ValueKind == JsonValueKind.Null) != (kind == "PackageReference"))
                    throw new InvalidDataException("CWHLS3011: unexpected evaluated item kind, path or order: " + kind);
                orders[kind] = next + 1;
                if (!owners.Contains(Text(item, "definingProject")))
                    throw new InvalidDataException("CWHLS3011: item definition is outside the node import chain.");
                if (item.GetProperty("path").ValueKind != JsonValueKind.Null) Require(Text(item, "path"));
                Dictionary<string, string> metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonElement row in item.GetProperty("metadata").EnumerateArray())
                {
                    ClosureFields(row, "name", "value");
                    if (!metadata.TryAdd(Text(row, "name"), Text(row, "value")))
                        throw new InvalidDataException("CWHLS3011: duplicate evaluated metadata for " + kind);
                }
                foreach (JsonElement history in item.GetProperty("metadataHistory").EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    int count = history.GetArrayLength();
                    if (count is < 1 or > 128)
                        throw new InvalidDataException("CWHLS3011: invalid item metadata history length.");
                    string name = Text(history[0], "name");
                    foreach (JsonElement change in history.EnumerateArray())
                    {
                        ClosureFields(change, "name", "value", "owner", "condition", "unevaluated", "line", "itemCondition");
                        if (!owners.Contains(Text(change, "owner")) || Integer(change, "line") < 0 ||
                            !StringComparer.OrdinalIgnoreCase.Equals(name, Text(change, "name")))
                            throw new InvalidDataException("CWHLS3011: invalid metadata origin for " + name);
                    }
                    if (!metadata.Remove(name, out var value) || value != Text(history[count - 1], "value"))
                        throw new InvalidDataException("CWHLS3011: metadata history disagrees with " + name);
                }
                if (metadata.Count != 0) throw new InvalidDataException("CWHLS3011: missing metadata history for " + kind);
            }
            ValidateRestoredPackages(proof, token);
            if (hasEvidence)
                ValidateItemObservations(proof, observations, files, owners, ref observationRows, token);
            foreach (JsonElement target in proof.GetProperty("projectTargets").EnumerateArray())
            {
                ClosureFields(target, "identity", "target", "path", "sha256");
                string library = Text(target, "path");
                Require(library, Text(target, "sha256"));
                if (PathComparer.Equals(path, library) || !projects.ContainsKey(library))
                    throw new InvalidDataException("CWHLS3011: restored project target is outside the graph.");
            }
            if (!seen.Add(path) || !projects.TryGetValue(path, out JsonElement node) || Text(node, "project") != path ||
                !IsSha(Text(proof, "projectSha256")) ||
                !JsonElement.DeepEquals(proof.GetProperty("globalProperties"), node.GetProperty("globalProperties")) ||
                Text(proof, "configuration") != Text(node.GetProperty("properties"), "configuration") ||
                Text(proof, "targetFramework") != Text(node.GetProperty("properties"), "targetFramework") ||
                path == root && Text(proof, "projectSha256") != Text(graph, "rootProjectSha256"))
                throw new InvalidDataException("CWHLS3011: inconsistent evaluated node identity.");
            ClosureFields(node, "id", "project", "globalProperties", "properties", "compileFiles",
                "projectAssets", "evaluatedItems", "references");
            ClosureFields(node.GetProperty("properties"), "configuration", "targetFramework", "targetFrameworks",
                "defineConstants", "enableInternalTestHooks", "assemblyName");
            JsonElement groups = node.GetProperty("evaluatedItems");
            ClosureFields(groups, "Reference", "PackageReference", "FrameworkReference", "Analyzer");
            foreach (JsonProperty group in groups.EnumerateObject())
            {
                string kind = group.Name;
                foreach (JsonElement entry in group.Value.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    ClosureFields(entry, "identity", "fullPath", "version", "hintPath", "aliases",
                        "privateAssets", "includeAssets", "excludeAssets", "fileSha256");
                    if (kind != "Analyzer" && entry.GetProperty("fileSha256").ValueKind != JsonValueKind.Null)
                        throw new InvalidDataException("CWHLS3011: unexpected evaluated file hash for " + kind);
                }
                if (kind is not ("Analyzer" or "PackageReference")) continue;
                JsonElement[] projected = proof.GetProperty("items").EnumerateArray().Where(i => Text(i, "kind") == kind)
                    .OrderBy(i => Text(i, "include"), StringComparer.OrdinalIgnoreCase).ToArray();
                JsonElement observed = group.Value;
                if (observed.GetArrayLength() != projected.Length)
                    throw new InvalidDataException("CWHLS3011: inconsistent evaluation count for " + kind);
                int ordinal = 0;
                foreach (JsonElement row in observed.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    JsonElement item = projected[ordinal++];
                    if (Text(row, "identity") != Text(item, "include") ||
                        kind == "Analyzer" && Text(row, "fullPath") != Text(item, "path"))
                        throw new InvalidDataException("CWHLS3011: inconsistent evaluation identity for " + kind);
                    // The graph projects these fields separately from the ordered
                    // item history. A matching Include alone does not bind them.
                    Dictionary<string, string> fields = item.GetProperty("metadata").EnumerateArray().ToDictionary(
                        m => Text(m, "name"), m => Text(m, "value"), StringComparer.OrdinalIgnoreCase);
                    foreach (string field in new[] { "version", "hintPath", "aliases", "privateAssets", "includeAssets", "excludeAssets" })
                        if (Text(row, field) != fields.GetValueOrDefault(field, string.Empty))
                            throw new InvalidDataException($"CWHLS3011: {kind} {field} differs from its evaluated metadata.");
                    if (kind == "Analyzer") Require(Text(row, "fullPath"), Text(row, "fileSha256"));
                }
            }
            HashSet<string> compilePaths = new HashSet<string>(PathComparer);
            string? previousSource = null;
            foreach (JsonElement source in node.GetProperty("compileFiles").EnumerateArray())
            {
                string input = source.GetString() ?? throw new InvalidDataException("CWHLS3011: missing Compile item path.");
                if (!compilePaths.Add(input) || StringComparer.OrdinalIgnoreCase.Compare(previousSource, input) > 0)
                    throw new InvalidDataException("CWHLS3011: duplicate or unordered Compile item in " + path);
                Require(input);
                previousSource = input;
            }
            HashSet<string> globalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (path.Contains('|') || proof.GetProperty("globalProperties").EnumerateObject().Any(p =>
                    string.IsNullOrEmpty(p.Name) || !globalNames.Add(p.Name) ||
                    p.Name.IndexOfAny(['|', ';', '=']) >= 0 || p.Value.ValueKind != JsonValueKind.String ||
                    p.Value.GetString()!.IndexOfAny(['|', ';']) >= 0))
                throw new InvalidDataException("CWHLS3011: ambiguous v2 project/global identity for " + path);
            IEnumerable<string> globals = proof.GetProperty("globalProperties").EnumerateObject()
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => p.Name + "=" + p.Value.GetString());
            if (Text(node, "id") != path + "|" + string.Join(";", globals))
                throw new InvalidDataException("CWHLS3011: invalid evaluated node id.");
            JsonElement observedAssets = node.GetProperty("projectAssets");
            if (observedAssets.ValueKind != JsonValueKind.Null)
                ClosureFields(observedAssets, "path", "length", "sha256");
            JsonElement pinnedAssets = proof.GetProperty("projectAssets");
            if (observedAssets.ValueKind != pinnedAssets.ValueKind || observedAssets.ValueKind != JsonValueKind.Null &&
                (Text(observedAssets, "path") != Text(pinnedAssets, "path") ||
                 Text(observedAssets, "sha256") != Text(pinnedAssets, "sha256") ||
                 Integer(observedAssets, "length") != Integer(pinnedAssets, "byteLength")))
                throw new InvalidDataException("CWHLS3011: inconsistent project assets.");
            HashSet<string> edges = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement edge in proof.GetProperty("references").EnumerateArray())
            {
                ClosureFields(edge, "path", "globalProperties");
                if (!projects.TryGetValue(Text(edge, "path"), out JsonElement child) ||
                    !JsonElement.DeepEquals(edge.GetProperty("globalProperties"), child.GetProperty("globalProperties")) ||
                    !edges.Add(Text(child, "id")))
                    throw new InvalidDataException("CWHLS3011: invalid closure reference.");
            }
            foreach (JsonElement edge in node.GetProperty("references").EnumerateArray())
                if (!edges.Remove(edge.GetString()!))
                    throw new InvalidDataException("CWHLS3011: unexpected evaluated project reference.");
            if (edges.Count != 0) throw new InvalidDataException("CWHLS3011: missing evaluated project reference.");
        }
        if (!projects.TryGetValue(root, out JsonElement rootNode) || Text(rootNode, "project") != root)
            throw new InvalidDataException("CWHLS3011: evaluated graph omits its root.");
        JsonElement selectedGlobals = graph.GetProperty("globalProperties");
        JsonElement rootGlobals = rootNode.GetProperty("globalProperties");
        Dictionary<string, string> expectedGlobals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in selectedGlobals.EnumerateObject())
            if (property.Value.ValueKind != JsonValueKind.String ||
                !expectedGlobals.TryAdd(property.Name, property.Value.GetString()!))
                throw new InvalidDataException("CWHLS3011: ambiguous selected globals.");
        HashSet<string> seenGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in rootGlobals.EnumerateObject())
        {
            if (!seenGlobals.Add(property.Name))
                throw new InvalidDataException("CWHLS3011: duplicate incoming root global.");
            // ProjectGraph may add this MSBuild-owned global to the entry point.
            if (property.Name.Equals("IsGraphBuild", StringComparison.OrdinalIgnoreCase) &&
                !expectedGlobals.ContainsKey(property.Name) && property.Value.ValueKind == JsonValueKind.String &&
                string.Equals(property.Value.GetString(), "true", StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind != JsonValueKind.String ||
                !expectedGlobals.Remove(property.Name, out var value) || value != property.Value.GetString())
                throw new InvalidDataException("CWHLS3011: root incoming globals differ from the selected evaluation.");
        }
        if (expectedGlobals.Count != 0)
            throw new InvalidDataException("CWHLS3011: root omits selected globals.");

        // Both views may agree on an orphan or a cycle. Only the selected root's DAG is admissible.
        HashSet<string> active = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);
        void Visit(JsonElement node)
        {
            token.ThrowIfCancellationRequested();
            string id = Text(node, "id");
            if (visited.Contains(id)) return;
            if (!active.Add(id)) throw new InvalidDataException("CWHLS3011: cyclic evaluated project reference.");
            foreach (JsonElement edge in node.GetProperty("references").EnumerateArray())
                Visit(byId[edge.GetString()!]);
            active.Remove(id);
            visited.Add(id);
        }
        Visit(rootNode);
        if (visited.Count != projects.Count)
            throw new InvalidDataException("CWHLS3011: evaluated project is unreachable from the selected root.");
        return files;
    }

    // Both entry points reject duplicate JSON names before validating this closed v2 inventory.
    private static void ClosureFields(JsonElement record, params ReadOnlySpan<string> names)
    {
        if (record.ValueKind != JsonValueKind.Object || record.GetPropertyCount() != names.Length)
            throw new InvalidDataException("CWHLS3011: unknown or missing evaluation fields.");
        foreach (string name in names)
            if (!record.TryGetProperty(name, out _))
                throw new InvalidDataException("CWHLS3011: missing evaluation field " + name);
    }

    private static void ValidateEvaluationEvidence(JsonElement evidence, JsonElement closure,
        Dictionary<string, EvaluationFile> files, CancellationToken token)
    {
        static InvalidDataException Invalid() => new("CWHLS3011: invalid evaluation evidence.");
        static bool Bounded(string value) => value.Length <= 4096 && !value.Any(char.IsControl);
        static bool Canonical(string path) => Bounded(path) && Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path;

        ClosureFields(evidence, "schema", "msbuildPath", "sdksPath", "processSha256", "environmentSha256",
            "negativeProbes", "sdkResolutions");
        string sdk = Text(closure, "sdkDirectory");
        string msbuild = Text(evidence, "msbuildPath");
        string sdks = Text(evidence, "sdksPath");
        string process = Text(closure.GetProperty("runtime"), "processPath");
        string processSha = Text(evidence, "processSha256");
        string environmentSha = Text(evidence, "environmentSha256");
        if (Text(evidence, "schema") != "hardwarebridge.evaluation-evidence/v1" ||
            !Canonical(msbuild) || msbuild != Path.Combine(sdk, "MSBuild.dll") ||
            !files.TryGetValue(msbuild, out EvaluationFile? build) || build.Path != msbuild ||
            !Canonical(sdks) || sdks != Path.Combine(sdk, "Sdks") ||
            !files.TryGetValue(Path.Combine(sdk, "Microsoft.Build.dll"), out EvaluationFile? buildImage) ||
            !closure.GetProperty("runtime").GetProperty("assemblies").EnumerateArray().Any(image =>
                Text(image, "identity").StartsWith("Microsoft.Build,", StringComparison.Ordinal) &&
                Text(image, "sha256") == buildImage.Sha) ||
            !files.TryGetValue(process, out EvaluationFile? executable) || executable.Path != process || executable.Sha != processSha ||
            !IsSha(processSha) || !processSha.All(char.IsAsciiHexDigitLower) ||
            !IsSha(environmentSha) || !environmentSha.All(char.IsAsciiHexDigitLower) ||
            environmentSha != Text(closure, "environmentSha256")) throw Invalid();

        HashSet<string> existing = new(PathComparer);
        foreach (string file in files.Keys)
        {
            token.ThrowIfCancellationRequested();
            existing.Add(file);
            for (string? parent = Path.GetDirectoryName(file); parent is not null && existing.Add(parent);
                 parent = Path.GetDirectoryName(parent)) { }
        }
        foreach (JsonElement directory in closure.GetProperty("directoryMembership").EnumerateArray())
            existing.Add(Text(directory, "path"));
        JsonElement probes = evidence.GetProperty("negativeProbes");
        JsonElement resolutions = evidence.GetProperty("sdkResolutions");
        if (probes.ValueKind != JsonValueKind.Array || resolutions.ValueKind != JsonValueKind.Array ||
            (long)probes.GetArrayLength() + resolutions.GetArrayLength() > 65_536) throw Invalid();
        var requiredMissing = closure.GetProperty("ancestorProbes").EnumerateArray()
            .Where(row => !Boolean(row, "exists")).Select(row => Text(row, "path")).ToHashSet(StringComparer.Ordinal);
        string? previous = null;
        foreach (JsonElement probe in probes.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string path = probe.GetString() ?? throw Invalid();
            if (!Canonical(path) || existing.Contains(path) || previous is not null && StringComparer.Ordinal.Compare(previous, path) >= 0)
                throw Invalid();
            requiredMissing.Remove(path);
            previous = path;
        }
        if (requiredMissing.Count != 0) throw Invalid();

        var rows = resolutions.EnumerateArray();
        foreach (JsonElement node in closure.GetProperty("nodes").EnumerateArray())
        foreach (JsonElement import in node.GetProperty("imports").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string name = Text(import, "sdk");
            if (name.Length == 0) continue;
            if (!rows.MoveNext()) throw Invalid();
            JsonElement resolution = rows.Current;
            ClosureFields(resolution, "project", "order", "name", "version", "path");
            string path = Text(resolution, "path");
            string importPath = Text(import, "path");
            string version = Text(resolution, "version");
            string? parent = Path.GetDirectoryName(importPath);
            bool ancestor = false;
            while (parent is not null)
            {
                if (PathComparer.Equals(parent, path)) { ancestor = true; break; }
                parent = Path.GetDirectoryName(parent);
            }
            if (!Bounded(Text(resolution, "project")) || Text(resolution, "project") != Text(node, "path") ||
                Integer(resolution, "order") != Integer(import, "order") ||
                Text(resolution, "name") != name || !Bounded(name) || !Bounded(version) || !Canonical(path) || !ancestor)
                throw Invalid();
        }
        if (rows.MoveNext()) throw Invalid();
    }

    private static void ValidateItemObservations(JsonElement proof, JsonElement observations,
        Dictionary<string, EvaluationFile> files, HashSet<string> owners, ref int totalRows, CancellationToken token)
    {
        static InvalidDataException Invalid() => new("CWHLS3011: invalid item observations.");
        static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
        static bool Bounded(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096;
        void CheckPin(string path, string sha)
        {
            if (!Digest(sha) || !files.TryGetValue(path, out EvaluationFile? file) || file.Path != path || file.Sha != sha)
                throw Invalid();
        }

        ClosureFields(observations, "schema", "packages", "updateEffects");
        if (Text(observations, "schema") != "hardwarebridge.item-observations/v1") throw Invalid();
        JsonElement packages = observations.GetProperty("packages");
        JsonElement restored = proof.GetProperty("packages");
        JsonElement effects = observations.GetProperty("updateEffects");
        if (packages.GetArrayLength() != restored.GetArrayLength() ||
            (long)totalRows + packages.GetArrayLength() + effects.GetArrayLength() > 65536) throw Invalid();
        totalRows += packages.GetArrayLength() + effects.GetArrayLength();
        int ordinal = 0;
        foreach (JsonElement package in packages.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            ClosureFields(package, "id", "version", "target", "archivePath", "contentSha256", "assetsSha256");
            JsonElement expected = restored[ordinal++];
            string id = Text(package, "id"), version = Text(package, "version");
            string path = Text(package, "archivePath"), sha = Text(package, "contentSha256");
            JsonElement assets = proof.GetProperty("projectAssets");
            if (!Bounded(id) || !Bounded(version) || !Bounded(Text(package, "target")) || id != Text(expected, "id") ||
                version != Text(expected, "version") || Text(package, "target") != Text(expected, "target") ||
                !Bounded(path) || !string.Equals(Path.GetFileName(path), id + "." + version + ".nupkg", StringComparison.OrdinalIgnoreCase) ||
                assets.ValueKind != JsonValueKind.Object || Text(package, "assetsSha256") != Text(assets, "sha256"))
                throw Invalid();
            CheckPin(path, sha);
            CheckPin(Text(assets, "path"), Text(package, "assetsSha256"));
        }

        long sequence = 0;
        foreach (JsonElement effect in effects.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            ClosureFields(effect, "sequence", "operation", "kind", "source", "line", "column", "expression",
                "beforeCount", "afterCount", "beforeSha256", "afterSha256");
            string operation = Text(effect, "operation"), kind = Text(effect, "kind"), source = Text(effect, "source");
            string expression = Text(effect, "expression"), before = Text(effect, "beforeSha256"), after = Text(effect, "afterSha256");
            long beforeCount = Integer(effect, "beforeCount"), afterCount = Integer(effect, "afterCount");
            if (Integer(effect, "sequence") != sequence++ || operation is not ("Update" or "Remove") ||
                !Bounded(kind) || !Bounded(expression) || !Bounded(source) || !owners.Contains(source) ||
                Integer(effect, "line") <= 0 || Integer(effect, "column") <= 0 ||
                beforeCount < 0 || afterCount < 0 || !Digest(before) || !Digest(after) ||
                operation == "Update" && beforeCount != afterCount ||
                operation == "Remove" && (afterCount > beforeCount || afterCount == beforeCount && before != after))
                throw Invalid();
        }
    }

    private static void ValidateRestoredPackages(JsonElement proof, CancellationToken token)
    {
        JsonElement packages = proof.GetProperty("packages");
        if (proof.GetProperty("projectAssets").ValueKind == JsonValueKind.Null &&
            (packages.GetArrayLength() != 0 || proof.GetProperty("projectTargets").GetArrayLength() != 0 ||
             proof.GetProperty("items").EnumerateArray().Any(i => Text(i, "kind") is "PackageReference" or "ProjectReference")))
            throw new InvalidDataException("CWHLS3011: restored graph requires project.assets.json.");
        HashSet<(string Target, string Id, string Version)> seen = new HashSet<(string Target, string Id, string Version)>();
        Span<byte> hash = stackalloc byte[64];
        foreach (JsonElement package in packages.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            ClosureFields(package, "id", "version", "contentHash", "target", "roles");
            string id = Text(package, "id"), version = Text(package, "version"), target = Text(package, "target");
            string content = Text(package, "contentHash");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(target) ||
                !seen.Add((target, id.ToUpperInvariant(), version)) || content.Length != 88 ||
                !Convert.TryFromBase64String(content, hash, out int written) || written != hash.Length ||
                Convert.ToBase64String(hash) != content)
                throw new InvalidDataException("CWHLS3011: invalid package identity or content hash for " + id);
            HashSet<string> roles = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement role in package.GetProperty("roles").EnumerateArray())
            {
                ClosureFields(role, "role", "assets");
                if (!roles.Add(Text(role, "role"))) throw new InvalidDataException("CWHLS3011: duplicate package role.");
                string? previous = null;
                foreach (JsonElement entry in role.GetProperty("assets").EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    string? asset = entry.GetString();
                    if (string.IsNullOrWhiteSpace(asset) || asset.Contains('\\') || asset.Contains(':') ||
                        asset.Any(char.IsControl) || asset.Split('/').Any(part => part is "" or "." or "..") ||
                        string.CompareOrdinal(previous, asset) >= 0)
                        throw new InvalidDataException("CWHLS3011: invalid or unordered package asset for " + id);
                    previous = asset;
                }
            }
        }
    }

    /// <summary>Runs the pinned Csc launch capture host and returns the child or host exit code.</summary>
    public static int RunCscCapture(IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default) =>
        global::HardwareBridge.CscLaunchProbe.CscCaptureHost.Run(arguments, cancellationToken);

    /// <summary>Use a shorter caller deadline without extending the ten-minute host limit.</summary>
    public static int RunCscCapture(IReadOnlyList<string> arguments, TimeSpan timeout,
        CancellationToken cancellationToken) =>
        global::HardwareBridge.CscLaunchProbe.CscCaptureHost.Run(arguments, timeout, cancellationToken);

    /// <summary>Recheck retained response bytes as well as the externally pinned launch and target receipt.</summary>
    public CoreHlsCompilationRequestV1 CaptureAndBindWithResponse(ReadOnlyMemory<byte> cscHostLog,
        string expectedCscHostLogSha256, ReadOnlyMemory<byte> targetInputReceipt,
        ReadOnlyMemory<byte> responseSnapshot, ReadOnlyMemory<byte> evaluatedProjectCapture,
        string captureSha256, CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken = default)
    {
        if (responseSnapshot.Length is < 1 or > 2 * 1024 * 1024)
            throw new InvalidDataException("A bounded response snapshot is required.");
        if (cscHostLog.Length is < 1 or > 4 * 1024 * 1024)
            throw new InvalidDataException("A bounded Csc launch log is required.");
        var log = cscHostLog.ToArray();
        var response = responseSnapshot.ToArray();
        CoreHlsCompilationRequestV1 request = Bind(log, expectedCscHostLogSha256, targetInputReceipt, evaluatedProjectCapture,
            captureSha256, semanticContext, response, cancellationToken, out JsonElement[]? records);
        try
        {
            JsonElement snapshot = _snapshots.GetCompilerInputs(request.Run);
            if (snapshot.TryGetProperty("projectReferences", out JsonElement references) && references.GetArrayLength() != 0)
                throw new InvalidDataException("Referenced projects require separate same-run compiler observations.");
            ValidateCompilerInventory(snapshot, records[0], records[2], response,
                request.Run.Evidence!, [], cancellationToken);
            return request;
        }
        catch
        {
            _snapshots.Release(request.Run);
            throw;
        }
    }

    /// <summary>Join pinned evaluation to live per-node target receipts. This is a diagnostic
    /// correlation. It cannot authenticate the observer or prove completeness of filesystem probes.</summary>
    public CoreHlsEvaluationBindingV1 BindEvaluation(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string expectedRequestSha256, string expectedBuildRunId, CancellationToken token = default) =>
        BindEvaluationCore(request, evaluation, evaluationSha256, manifestSha256, expectedRequestSha256,
            expectedBuildRunId, null, token);

    private CoreHlsEvaluationBindingV1 BindEvaluationCore(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string expectedRequestSha256, string expectedBuildRunId, string? environmentPin, CancellationToken token,
        Action<JsonElement, CoreHlsEvaluationBindingV1, Dictionary<string, EvaluationFile>>? correlate = null,
        string? coreInputDigest = null)
    {
        var graph = _snapshots.CheckObservedRequest(request, token, coreInputDigest);
        CoreHlsCaptureRunEvidenceV1 root = request.Run.Evidence!;
        if (root.BuildRunId != expectedBuildRunId || request.RequestSha256 != Sha(expectedRequestSha256, "request"))
            throw new InvalidDataException("CWHLS3011: stale request or build run.");
        // CheckObservedRequest authenticates the mutable request bytes at both
        // boundaries. The independent approval above must match that same digest.
        var bytes = CoreHlsCompilationRequestV1.CopyPinned(evaluation, evaluationSha256,
            64 * 1024 * 1024, "evaluation", token);
        using JsonDocument doc = ParseStrictDocument(bytes, "CWHLS3011: evaluation");
        JsonElement envelope = doc.RootElement;
        if (Text(envelope, "schema") != "hardwarebridge.evaluated-project-graph/v2" ||
            Text(envelope, "disposition") != "evaluation-only-unqualified" ||
            Text(envelope, "buildRunId") != expectedBuildRunId ||
            Text(envelope, "rootProjectSha256") != root.ProjectSha256 || Text(envelope, "root") != root.ProjectPath)
            throw new InvalidDataException("CWHLS3011: incompatible evaluation identity.");
        JsonElement closure = envelope.GetProperty("sdkImportClosure");
        Dictionary<string, EvaluationFile> inventory = ValidateGraphClosure(envelope, closure, token);
        if (environmentPin is not null && Text(closure, "environmentSha256") != environmentPin)
            throw new InvalidDataException("CWHLS3011: evaluation environment differs from the external challenge.");
        if (Text(closure, "manifestSha256") != Sha(manifestSha256, "manifest") ||
            Text(closure, "rootProject") != root.ProjectPath || !Boolean(closure, "sdkImportsVerified") ||
            Boolean(closure, "sdkClosureComplete"))
            throw new InvalidDataException("CWHLS3011: unexpected manifest or unsupported completeness assertion.");
        JsonElement nodes = closure.GetProperty("nodes");
        if (nodes.GetArrayLength() != request.Run.ReferencedNodeObservations.Count + 1)
            throw new InvalidDataException("CWHLS3011: evaluation and compiler node counts differ.");
        // v2 refuses multiple instances at a path in ValidateGraphClosure.
        // Consume each validated instance exactly once, in observation order.
        Dictionary<string, JsonElement> pending = nodes.EnumerateArray().ToDictionary(n => Text(n, "path"), StringComparer.Ordinal);
        Dictionary<string, JsonElement> evaluated = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        Dictionary<string, JsonElement> evaluatedProjects = envelope.GetProperty("nodes").EnumerateArray()
            .ToDictionary(n => Text(n, "project"), PathComparer);
        List<CoreHlsEvaluatedNodeV1> result = new List<CoreHlsEvaluatedNodeV1>();
        void Join(string? id, CoreHlsCaptureRunEvidenceV1 evidence, HardwareBridgeCscFileIoObservationResultV2 io)
        {
            token.ThrowIfCancellationRequested();
            if (evidence.ProjectPath is null || !pending.Remove(evidence.ProjectPath, out JsonElement match) ||
                Text(match, "projectSha256") != evidence.ProjectSha256 ||
                Text(match, "configuration") != evidence.Configuration ||
                Text(match, "targetFramework") != evidence.TargetFramework ||
                Text(match, "sdkVersion") != evidence.SdkVersion ||
                !evidence.ResponseBytesRechecked || !evidence.TreeExitConfirmed ||
                evidence.BuildRunId != expectedBuildRunId || io.ProjectNodeId != evidence.NodeKey ||
                io.RunId != expectedBuildRunId || io.ResponseSha256 != evidence.ResponseSha256 ||
                io.ProjectCaptureSha256 != request.Run.CaptureSha256)
                throw new InvalidDataException("CWHLS3011: ambiguous or mismatched Csc node " + evidence.NodeKey);
            JsonElement assets = match.GetProperty("projectAssets");
            if (assets.ValueKind != JsonValueKind.Object || Text(assets, "path") != evidence.AssetsPath ||
                Text(assets, "sha256") != evidence.AssetsSha256)
                throw new InvalidDataException("CWHLS3011: target assets differ for " + evidence.NodeKey);
            evaluated.Add(id ?? string.Empty, match);
            result.Add(new(id, evidence.NodeKey, evidence.ProjectSha256, evidence.AssetsSha256!,
                evidence.RunId, evidence.CompilerSha256, evidence.ResponseSha256, evidence.CscLogSha256,
                evidence.TargetInputReceiptSha256, io.ReceiptSha256, io.CscInputsSha256));
        }
        Join(null, root, request.Run.FileObservation!);
        foreach (CoreHlsNodeObservationV1 child in request.Run.ReferencedNodeObservations) Join(child.ProjectId, child.Evidence, child.Observation);
        void CheckEdges(JsonElement snapshot, JsonElement parent)
        {
            token.ThrowIfCancellationRequested();
            string projectPath = Text(parent, "path");
            JsonElement evaluatedNode = evaluatedProjects[projectPath];
            JsonElement properties = evaluatedNode.GetProperty("properties");
            if (Text(properties, "assemblyName") != Text(snapshot, "assemblyName") ||
                !string.Equals(Text(properties, "enableInternalTestHooks"), "false", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("CWHLS3011: assembly identity or test-hook selection differs from the supported evaluation.");
            // v2 compileFiles is sorted for inventory, while the actual response
            // order is checked by ValidateCompilerInventory. Only explicitly
            // identified generator outputs may fall outside this inventory.
            string sourceRoot = Text(snapshot, "sourceRoot");
            if (!Path.IsPathFullyQualified(sourceRoot) ||
                Path.GetFullPath(sourceRoot) != sourceRoot ||
                Path.TrimEndingDirectorySeparator(sourceRoot) != Path.GetDirectoryName(projectPath))
                throw new InvalidDataException("CWHLS3001: source root differs from the evaluated project directory.");
            Dictionary<string, string> captured = new Dictionary<string, string>(StringComparer.Ordinal);
            HashSet<string> physical = new HashSet<string>(PathComparer);
            foreach (JsonElement source in snapshot.GetProperty("sources").EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string absolute = Path.GetFullPath(Text(source, "path"), sourceRoot);
                if (!physical.Add(absolute) || !captured.TryAdd(absolute, Text(source, "sha256")))
                    throw new InvalidDataException("CWHLS3001: ambiguous captured source path.");
            }
            if (snapshot.TryGetProperty("generatedSources", out JsonElement generated))
                foreach (JsonElement output in generated.EnumerateArray())
                    if (!captured.Remove(Path.GetFullPath(Text(output, "path"), sourceRoot), out var retained) ||
                        retained != Text(output, "sha256"))
                        throw new InvalidDataException("CWHLS1017: generated output missing, repeated or stale.");
            foreach (JsonElement item in evaluatedNode.GetProperty("compileFiles").EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string path = item.GetString()!;
                if (!captured.Remove(path, out string? digest) || inventory[path].Sha != digest)
                    throw new InvalidDataException("CWHLS3001: evaluated Compile input absent, repeated or stale: " + path);
            }
            if (captured.Count != 0)
                throw new InvalidDataException("CWHLS3001: captured source outside the evaluated Compile inventory.");
            List<JsonElement> edges = parent.GetProperty("references").EnumerateArray().ToList();
            if (snapshot.TryGetProperty("projectReferences", out JsonElement children))
                foreach (JsonElement child in children.EnumerateArray())
                {
                    JsonElement node = evaluated[Text(child, "projectId")];
                    // Matching two projections of the same evaluation is insufficient.
                    // Compare the captured incoming edge against MSBuild's child globals.
                    Dictionary<string, string> incoming = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (JsonProperty property in node.GetProperty("globalProperties").EnumerateObject())
                        if (property.Value.ValueKind != JsonValueKind.String ||
                            !incoming.TryAdd(property.Name, property.Value.GetString()!))
                            throw new InvalidDataException("CWHLS3011: ambiguous incoming project globals.");
                    if (child.TryGetProperty("globalPropertiesToAdd", out JsonElement additions))
                        foreach (JsonElement addition in additions.EnumerateArray())
                            if (!incoming.TryGetValue(Text(addition, "name"), out var value) ||
                                value != Text(addition, "value"))
                                throw new InvalidDataException("CWHLS3011: captured child global differs from evaluation.");
                    if (child.TryGetProperty("globalPropertiesToRemove", out JsonElement removals))
                        foreach (JsonElement removed in removals.EnumerateArray())
                            if (incoming.ContainsKey(removed.GetString()!))
                                throw new InvalidDataException("CWHLS3011: removed project global remains in evaluation.");
                    int index = edges.FindIndex(edge => Text(edge, "path") == Text(node, "path") &&
                        JsonElement.DeepEquals(edge.GetProperty("globalProperties"), node.GetProperty("globalProperties")));
                    if (index < 0) throw new InvalidDataException("CWHLS3011: reference or incoming globals differ.");
                    edges.RemoveAt(index);
                    CheckEdges(child, node);
                }
            if (edges.Count != 0) throw new InvalidDataException("CWHLS3011: unbound project reference.");
        }
        CheckEdges(_snapshots.GetCompilerInputs(request.Run), evaluated[string.Empty]);
        _snapshots.CheckObservedRequest(request, token);
        CoreHlsEvaluationBindingV1 binding = new CoreHlsEvaluationBindingV1("hardwarebridge/evaluation-csc-binding/v1", expectedBuildRunId, evaluationSha256.ToLowerInvariant(),
            manifestSha256.ToLowerInvariant(), request.Run.CaptureSha256, request.Run.SnapshotSha256,
            request.RequestSha256, graph, request.Run.FileObservation!.RunManifestSha256, result.AsReadOnly());
        correlate?.Invoke(envelope, binding, inventory);
        return binding;
    }

    /// <summary>Bind diagnostic file observations to the exact successful Csc launch.</summary>
    public (CoreHlsCompilationRequestV1 Request, HardwareBridgeCscFileIoObservationResultV2 Observation)
        CaptureAndBindWithObservation(ReadOnlyMemory<byte> cscHostLog, string expectedCscHostLogSha256,
            ReadOnlyMemory<byte> targetInputReceipt, ReadOnlyMemory<byte> responseSnapshot,
            ReadOnlyMemory<byte> evaluatedProjectCapture, string captureSha256,
            CoreHlsRequestInputV2 semanticContext, ReadOnlyMemory<byte> observationBytes,
            HardwareBridgeCscFileIoExpectedPinsV2 expected, CancellationToken cancellationToken = default,
            IReadOnlyList<CoreHlsNodeObservationInputV1>? referencedNodes = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        if (cscHostLog.Length is < 1 or > 4 * 1024 * 1024 || responseSnapshot.Length is < 1 or > 2 * 1024 * 1024)
            throw new InvalidDataException("A bounded launch log and retained response are required.");
        var frozenLog = cscHostLog.ToArray();
        var frozenResponse = responseSnapshot.ToArray();
        CoreHlsCompilationRequestV1 request = Bind(frozenLog, expectedCscHostLogSha256, targetInputReceipt,
            evaluatedProjectCapture, captureSha256, semanticContext, frozenResponse, cancellationToken, out JsonElement[]? records);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement snapshot = _snapshots.GetCompilerInputs(request.Run);
            CoreHlsCaptureRunEvidenceV1 root = request.Run.Evidence!;
            (HardwareBridgeCscFileIoObservationResultV2? observation, CompilerOutputIdentity[] _) = ObserveNode(snapshot, root, request.Run.CaptureSha256, records,
                frozenResponse, observationBytes, expected, cancellationToken);
            if (referencedNodes is { Count: > 64 })
                throw new InvalidDataException("Too many referenced compiler nodes.");
            Dictionary<string, CoreHlsNodeObservationInputV1> pending = new Dictionary<string, CoreHlsNodeObservationInputV1>(StringComparer.Ordinal);
            long total = 0;
            foreach (CoreHlsNodeObservationInputV1 node in referencedNodes ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pending.Count >= 64) throw new InvalidDataException("Too many referenced compiler nodes.");
                if (node is not { ProjectId.Length: > 0 and <= 256, HostLog.Length: > 0 and <= 4194304,
                    TargetInputReceipt.Length: > 0 and <= 2097152, ResponseSnapshot.Length: > 0 and <= 2097152,
                    Observation.Length: > 0 and <= 2097152, Pins: not null } || !pending.TryAdd(node.ProjectId, node))
                    throw new InvalidDataException("Malformed or duplicate compiler node observation.");
                total += node.HostLog.Length + node.ResponseSnapshot.Length + node.TargetInputReceipt.Length + node.Observation.Length;
                if (total > 64L * 1024 * 1024) throw new InvalidDataException("Node observation budget exceeded.");
            }
            if (pending.Count != (referencedNodes?.Count ?? 0))
                throw new InvalidDataException("Referenced observation count changed during binding.");
            HashSet<ulong> processes = new HashSet<ulong> { observation.ChildProcessKey };
            HashSet<string> launches = new HashSet<string>(StringComparer.Ordinal) { root.RunId };
            HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal) { root.NodeKey };
            List<CoreHlsNodeObservationV1> joined = new List<CoreHlsNodeObservationV1>();
            void Visit(JsonElement owner)
            {
                if (!owner.TryGetProperty("projectReferences", out JsonElement projects)) return;
                HashSet<string> boundReferences = new HashSet<string>(OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (JsonElement project in projects.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string id = Text(project, "projectId");
                    if (!pending.Remove(id, out CoreHlsNodeObservationInputV1? input))
                        throw new InvalidDataException("Missing separate compiler observation for project " + id);
                    byte[] log = input.HostLog.ToArray();
                    var childResponse = input.ResponseSnapshot.ToArray();
                    CoreHlsCaptureRunEvidenceV1 evidence = ReadCscEvidence(log, input.HostLogSha256, input.TargetInputReceipt,
                        root.SdkVersion, childResponse, out JsonElement[]? childRecords);
                    if (evidence.BuildRunId != root.BuildRunId || evidence.ProjectSha256 != Text(project, "projectSha256") ||
                        evidence.Configuration != Text(project, "configuration") ||
                        evidence.TargetFramework != Text(project, "targetFramework") ||
                        input.Pins.RunManifestSha256 != observation.RunManifestSha256 ||
                        !keys.Add(evidence.NodeKey) || !launches.Add(evidence.RunId) ||
                        !processes.Add(input.Pins.ChildProcessKey))
                        throw new InvalidDataException("Referenced Csc identity is stale, reused or outside the evaluated build.");
                    (HardwareBridgeCscFileIoObservationResultV2? child, CompilerOutputIdentity[]? outputs) = ObserveNode(project, evidence, request.Run.CaptureSha256, childRecords,
                        childResponse, input.Observation, input.Pins, cancellationToken);
                    if (!boundReferences.Add(BindProjectReferenceOutput(owner, project, outputs, cancellationToken)))
                        throw new InvalidDataException("A single leased reference cannot represent multiple child projects.");
                    joined.Add(new(id, evidence, child));
                    Visit(project);
                }
            }
            Visit(snapshot);
            if (pending.Count != 0) throw new InvalidDataException("Unexpected compiler observations outside the evaluated graph.");
            return (_snapshots.AttachObservation(request, observation, joined, cancellationToken), observation);
        }
        catch
        {
            _snapshots.Release(request.Run);
            throw;
        }
    }

    private sealed record CompilerOutputIdentity(string Path, long Bytes, string Sha256);

    private static (HardwareBridgeCscFileIoObservationResultV2 Observation, CompilerOutputIdentity[] Outputs)
        ObserveNode(JsonElement snapshot,
        CoreHlsCaptureRunEvidenceV1 evidence, string capturePin, JsonElement[] records, byte[] responseBytes,
        ReadOnlyMemory<byte> observationBytes, HardwareBridgeCscFileIoExpectedPinsV2 expected,
        CancellationToken cancellationToken)
    {
        JsonElement launch = records[0];
        JsonElement result = records[2];
        if (Integer(launch, "probePid") != expected.ParentProcessId ||
            Integer(result, "childPid") != expected.ChildProcessId ||
            GetOptionalFileTime(launch, "probeCreationFileTimeUtc") is not long parentTime ||
            GetOptionalFileTime(result, "childCreationFileTimeUtc") is not long childTime ||
            parentTime != expected.ParentCreationFileTimeUtc || childTime != expected.ChildCreationFileTimeUtc)
            throw new InvalidDataException("Observation process identities differ from the captured launch.");
        List<HardwareBridgeCscFileIoExpectedInputV2> staged = new List<HardwareBridgeCscFileIoExpectedInputV2>();
        string responsePath = global::HardwareBridge.CscLaunchProbe.CscCaptureHost.ResponseObservationPath(
            Text(launch, "workingDirectory"), Text(records[1], "responseFilePath"), Text(records[1], "responseCopyPath"),
            result.TryGetProperty("verifiedAppContainerSid", out JsonElement sid) && WindowsAppContainerV1.IsProfileSid(sid.GetString()));
        staged.Add(new("responseFile", responsePath, evidence.ResponseSha256, responseBytes.Length));
        if (!string.Equals(Text(launch, "targetExecutablePath"), expected.ChildImagePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            evidence.CompilerSha256 != expected.ChildImageSha256 ||
            capturePin != expected.ProjectCaptureSha256)
            throw new InvalidDataException("Observation compiler or project capture differs from the pinned launch.");

        CompilerOutputIdentity[] compilerOutputs = ValidateCompilerInventory(snapshot, launch, result, responseBytes, evidence, staged, cancellationToken);
        if (!CoreHlsCscObservationBindingV1.TryBindNode(evidence, observationBytes.Span, expected, staged,
                out HardwareBridgeCscFileIoObservationResultV2? observation, out string error) || observation is null)
            throw new InvalidDataException(error);
        cancellationToken.ThrowIfCancellationRequested();
        return (observation, compilerOutputs);
    }

    private static CompilerOutputIdentity[] ValidateCompilerOutputs(JsonElement launch, JsonElement result,
        string cwd, string[] args)
    {
        string root = Text(launch, "compilerOutputRoot");
        if (!Path.IsPathFullyQualified(root) || root.Any(char.IsControl))
            throw new InvalidDataException("Invalid Csc output root.");
        List<(string Role, string Path)> expected = global::HardwareBridge.CscLaunchProbe.CscCaptureHost.CompilerOutputPaths(
            cwd, args, root, reserve: false);
        JsonElement pins = result.GetProperty("compilerOutputPins");
        if (pins.GetArrayLength() != expected.Count)
            throw new InvalidDataException("Compiler output count differs from the leased argv.");
        List<CompilerOutputIdentity> outputs = new List<CompilerOutputIdentity>(expected.Count);
        foreach (JsonElement pin in pins.EnumerateArray())
        {
            string path = Text(pin, "path");
            long bytes = Integer(pin, "bytes");
            if (pin.EnumerateObject().Count() != 4 || path.Contains('\\') ||
                outputs.Count != 0 && string.CompareOrdinal(outputs[^1].Path, path) >= 0 ||
                path.Length is 0 or > 4096 || Path.IsPathRooted(path) || path.Contains(':') ||
                path.Any(char.IsControl) || path.Split('/').Any(part => part is "" or "." or ".." ||
                    part.EndsWith('.') || part.EndsWith(' ')) || bytes is < 1 or > 128L * 1024 * 1024)
                throw new InvalidDataException("CWHLS3011: noncanonical Csc output shape, path order or size.");
            int index = expected.FindIndex(output =>
                Path.GetRelativePath(root, output.Path).Replace('\\', '/') == path);
            if (index < 0 || Text(pin, "role") != expected[index].Role)
                throw new InvalidDataException("Duplicate or incorrect Csc output path or role.");
            expected.RemoveAt(index);
            outputs.Add(new(path, bytes, Sha(Text(pin, "sha256"), "Csc output SHA-256")));
        }
        return outputs.ToArray();
    }

    private static CompilerOutputIdentity[] ValidateCompilerInventory(JsonElement snapshot, JsonElement launch, JsonElement result, byte[] response,
        CoreHlsCaptureRunEvidenceV1 evidence, List<HardwareBridgeCscFileIoExpectedInputV2> staged,
        CancellationToken cancellationToken)
    {
        var cwd = Text(launch, "workingDirectory");
        JsonElement argv = launch.GetProperty("arguments");
        if (argv.ValueKind != JsonValueKind.Array || argv.GetArrayLength() is < 1 or > 8192 ||
            argv.GetArrayLength() != Integer(launch, "argumentCount") ||
            !Path.IsPathFullyQualified(cwd) || !PathComparer.Equals(cwd, Text(launch, "childWorkingDirectory")) ||
            !PathComparer.Equals(Text(launch, "expectedExecutablePath"), Text(launch, "targetExecutablePath")))
            throw new InvalidDataException("Invalid Csc argument count, working directory or compiler path.");
        var original = argv.EnumerateArray()
            .Select(arg => arg.GetString() ?? throw new InvalidDataException("Null Csc argument.")).ToArray();
        var args = global::HardwareBridge.CscLaunchProbe.CscCaptureHost.ExpandResponse(cwd,
            original, Text(launch, "responseFilePath"), response);
        ValidateTaskOptions(snapshot, args, evidence.Configuration);
        CompilerOutputIdentity[] compilerOutputs = ValidateCompilerOutputs(launch, result, cwd, args);
        Dictionary<string, string> generated = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, string> physicalOutputs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (snapshot.TryGetProperty("generatedSources", out JsonElement outputs))
            foreach (JsonElement output in outputs.EnumerateArray())
            {
                string path = Text(output, "path");
                if (!generated.TryAdd(path, Text(output, "sha256")))
                    throw new InvalidDataException("Duplicate generated source identity.");
                // The Core manifest uses a virtual digest path. Roslyn writes
                // AssemblyName/GeneratorFullName/HintName under /generatedfilesout.
                string identity = Text(output, "generatorTypeIdentity");
                int split = identity.IndexOf("::", StringComparison.Ordinal);
                if (split > 0 && split + 2 < identity.Length && identity.IndexOfAny(['/', '\\']) < 0)
                {
                    string relative = identity[..split] + "/" + identity[(split + 2)..] + "/" + Text(output, "hintName");
                    if (!physicalOutputs.TryAdd(relative, path))
                        throw new InvalidDataException("Ambiguous generated output identity.");
                }
            }

        Dictionary<string, (string Sha, long Length)> retainedOutputs = new Dictionary<string, (string Sha, long Length)>(StringComparer.Ordinal);
        void AddFiles(string kind, JsonElement files)
        {
            foreach (JsonElement file in files.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = Text(file, "path").Replace('\\', '/');
                string sha = Text(file, "sha256");
                string encoded = Text(file, "base64");
                int padding = encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0;
                long length = encoded.Length / 4L * 3 - padding;
                if (encoded.Length % 4 != 0 || length < 0 || !IsSha(sha))
                    throw new InvalidDataException("Malformed frozen compiler input.");
                if (kind == "source" && generated.TryGetValue(path, out string? outputSha))
                {
                    if (outputSha != sha || !retainedOutputs.TryAdd(path, (sha, length)))
                        throw new InvalidDataException("Generated source does not match the retained source bytes.");
                    VerifyProjectReferenceBytes(encoded, length, sha, cancellationToken);
                    continue;
                }
                staged.Add(new(kind, path, sha, length));
                if (staged.Count > HardwareBridgeCscFileIoObservationV2Reader.MaximumInputCount)
                    throw new InvalidDataException("Compiler input observation budget exceeded.");
            }
        }
        AddFiles("source", snapshot.GetProperty("sources"));
        AddFiles("metadataReference", snapshot.GetProperty("metadataReferences"));
        if (snapshot.TryGetProperty("generatorInputs", out JsonElement generator))
        {
            AddFiles("analyzer", generator.GetProperty("analyzers"));
            AddFiles("additionalFile", generator.GetProperty("additionalFiles"));
            AddFiles("analyzerConfig", generator.GetProperty("analyzerConfigs"));
            AddFiles("embeddedFile", generator.GetProperty("embeddedFiles"));
            if (generator.TryGetProperty("analyzerDependencies", out JsonElement dependencies))
                AddFiles("analyzerDependency", dependencies);
        }
        if (generated.Count != retainedOutputs.Count)
            throw new InvalidDataException("Generated sources are missing from the frozen source inventory.");
        {
            string? generatedRoot = GeneratedOutputCapture.FindGeneratedRoot(args, null, cwd);
            JsonElement pins = result.GetProperty("generatedOutputPins");
            if (pins.GetArrayLength() != generated.Count)
                throw new InvalidDataException("Generated outputs lack a complete same-run compiler inventory.");
            if (generatedRoot is null)
                throw new InvalidDataException("Generated evidence requires the leased /generatedfilesout switch.");
            string receipt = Text(result, "generatedOutputReceipt");
            const string suffix = ".receipt.json";
            string prefix = $"generated-output-{Integer(launch, "probePid")}-{Integer(result, "childPid")}-";
            string leaf = Path.GetFileName(receipt);
            if (!Path.IsPathFullyQualified(receipt) || receipt.Length > 4096 || receipt.Any(char.IsControl) ||
                Path.GetFullPath(receipt) != receipt || !leaf.StartsWith(prefix, StringComparison.Ordinal) ||
                !leaf.EndsWith(suffix, StringComparison.Ordinal) || leaf.Length != prefix.Length + 32 + suffix.Length ||
                !Guid.TryParseExact(leaf.AsSpan(prefix.Length, 32), "N", out _))
                throw new InvalidDataException("Generated receipt is not bound to this process pair.");
            string directory = receipt[..^suffix.Length];
            List<GeneratedOutputCapture.FilePin> files = new List<GeneratedOutputCapture.FilePin>(generated.Count);
            long total = 0;
            foreach (JsonElement pin in pins.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = Text(pin, "path").Replace('\\', '/');
                long bytes = Integer(pin, "bytes");
                if (path.Length is 0 or > 4096 || path.Contains(':') || path.Any(char.IsControl) ||
                    path.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ')) ||
                    bytes is < 0 or > GeneratedOutputCapture.MaxFileBytes ||
                    (total += bytes) > GeneratedOutputCapture.MaxTotalBytes)
                    throw new InvalidDataException("Generated receipt file exceeds its path or byte budget.");
                string relative = path.Replace('/', Path.DirectorySeparatorChar);
                files.Add(new(relative, bytes, Text(pin, "sha256"), Path.Combine(directory, relative)));
                if (!physicalOutputs.TryGetValue(path, out string? logical) ||
                    generated.ContainsKey(path) && logical != path)
                    throw new InvalidDataException("Generated output lacks an unambiguous generator identity and hint name.");
                path = logical;
                if (!retainedOutputs.Remove(path, out (string Sha, long Length) retained) ||
                    retained.Sha != Text(pin, "sha256") || retained.Length != Integer(pin, "bytes"))
                    throw new InvalidDataException("Generated output differs from the same-run compiler output.");
            }
            byte[] document = GeneratedOutputCapture.SerializeReceipt(checked((int)Integer(launch, "probePid")),
                checked((int)Integer(result, "childPid")), Text(launch, "targetExecutablePath"),
                evidence.CompilerSha256, original, evidence.ResponseSha256, checked((int)Integer(result, "childExitCode")),
                generatedRoot, directory, files);
            if (Convert.ToHexStringLower(SHA256.HashData(document)) != Text(result, "generatedOutputReceiptSha256"))
                throw new InvalidDataException("Generated receipt differs from the pinned launch and output inventory.");
        }
        Dictionary<string, HardwareBridgeCscFileIoExpectedInputV2> dependenciesByPath = staged.Where(file => file.Kind == "analyzerDependency")
            .ToDictionary(file => file.RelativePath, PathComparer);
        if (dependenciesByPath.Count != 0 && !staged.Any(file => file.Kind == "responseFile"))
            throw new InvalidDataException("Analyzer dependencies require independent compiler read observations.");
        foreach ((string Path, string Sha256, long Bytes) dependency in evidence.FinalAnalyzerDependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.GetRelativePath(cwd, dependency.Path).Replace('\\', '/');
            if (!dependenciesByPath.Remove(path, out HardwareBridgeCscFileIoExpectedInputV2? input) ||
                input.Sha256 != dependency.Sha256 || input.ByteLength != dependency.Bytes)
                throw new InvalidDataException("Final analyzer dependency differs from the pinned node.");
        }
        // Only the independently observed inventory can account for dynamically
        // loaded analyzer dependencies. They are not direct response switches.
        Dictionary<string, HardwareBridgeCscFileIoExpectedInputV2> direct = staged.Where(input => input.Kind is not ("responseFile" or "analyzerDependency"))
            .ToDictionary(input => input.RelativePath, StringComparer.OrdinalIgnoreCase);
        (string Kind, string RelativePath)[] actual = global::HardwareBridge.CscLaunchProbe.CscCaptureHost.CompilerInputPaths(cwd, args, cancellationToken)
            .ToArray();
        if (actual.Length != direct.Count || actual.Any(row =>
            !direct.TryGetValue(row.RelativePath, out HardwareBridgeCscFileIoExpectedInputV2? file) || file.RelativePath != row.RelativePath ||
            row.Kind != file.Kind))
            throw new InvalidDataException("Csc argv and frozen project inventory differ in path, role or multiplicity.");
        // Core constructs Roslyn's input collections in snapshot order. In particular,
        // swapping two partial type source files can affect initialization order.
        foreach (IGrouping<string, (string Kind, string RelativePath)> group in actual.GroupBy(row => row.Kind))
            if (!group.Select(row => row.RelativePath).SequenceEqual(
                staged.Where(file => file.Kind == group.Key).Select(file => file.RelativePath), StringComparer.Ordinal))
                throw new InvalidDataException("Csc input order differs from the frozen node for " + group.Key);
        if (!result.TryGetProperty("leasedResponseInputs", out JsonElement leases) ||
            leases.ValueKind != JsonValueKind.Array || leases.GetArrayLength() != direct.Count)
            throw new InvalidDataException("A complete same-run local Csc input lease inventory is required.");
        int ordinal = 0;
        foreach (JsonElement lease in leases.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string Kind, string RelativePath) argument = actual[ordinal++];
            if (Text(lease, "RelativePath") != argument.RelativePath || Text(lease, "Kind") != argument.Kind ||
                !direct.Remove(argument.RelativePath, out HardwareBridgeCscFileIoExpectedInputV2? input) ||
                Text(lease, "Kind") != input.Kind || Text(lease, "Sha256") != input.Sha256 ||
                Integer(lease, "Bytes") != input.ByteLength)
                throw new InvalidDataException("The Csc response lease differs from the frozen compiler input.");
        }
        IOrderedEnumerable<(string Sha256, long ByteLength)> analyzers = staged.Where(input => input.Kind == "analyzer")
            .Select(input => (input.Sha256, input.ByteLength))
            .OrderBy(pin => pin.Sha256, StringComparer.Ordinal).ThenBy(pin => pin.ByteLength);
        if (!analyzers.SequenceEqual(evidence.AnalyzerPins))
            throw new InvalidDataException("Final task analyzer bytes differ from the pinned project node.");
        if (snapshot.TryGetProperty("frameworkReferenceProfile", out JsonElement profile) &&
            Text(profile, "assetsSha256") != evidence.AssetsSha256)
            throw new InvalidDataException("Framework reference assets differ from the same-run project.assets.json.");
        return compilerOutputs;
    }

    private static void ValidateSdkDirectories(JsonElement closure, Dictionary<string, EvaluationFile> files,
        CancellationToken token)
    {
        string sdk = Text(closure, "sdkDirectory");
        if (!Path.IsPathFullyQualified(sdk) || Path.GetFullPath(sdk) != sdk)
            throw new InvalidDataException("CWHLS3011: invalid SDK directory.");
        string prefix = Path.TrimEndingDirectorySeparator(sdk) + Path.DirectorySeparatorChar;
        bool Under(string path) => path.Length > prefix.Length && PathComparer.Equals(path[..prefix.Length], prefix);
        Dictionary<string, string> directories = new Dictionary<string, string>(PathComparer);
        foreach (JsonElement row in closure.GetProperty("directoryMembership").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            ClosureFields(row, "path", "sha256");
            string path = Text(row, "path");
            if (directories.Count >= 20000 || Path.GetFullPath(path) != path ||
                !PathComparer.Equals(path, sdk) && !Under(path) || files.ContainsKey(path) ||
                !directories.TryAdd(path, Text(row, "sha256")))
                throw new InvalidDataException("CWHLS3011: invalid SDK directory membership.");
        }
        ILookup<string, string> children = files.Keys.Where(Under).Concat(directories.Keys.Where(path => !PathComparer.Equals(path, sdk)))
            .ToLookup(path => Path.GetDirectoryName(path)!, PathComparer);
        if (!directories.ContainsKey(sdk) || children.Any(group => !directories.ContainsKey(group.Key)))
            throw new InvalidDataException("CWHLS3011: missing SDK directory or parent.");
        foreach ((string? path, string? digest) in directories)
        {
            token.ThrowIfCancellationRequested();
            if (DirectoryDigest(children[path].Order(PathComparer)) != digest)
                throw new InvalidDataException("CWHLS3011: SDK inventory differs from directory membership: " + path);
        }
    }

    private static string DirectoryDigest(IEnumerable<string> sortedPaths)
    {
        using SHA256 sha = SHA256.Create();
        using CryptoStream sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        JsonSerializer.Serialize(sink, sortedPaths);
        sink.FlushFinalBlock();
        return Convert.ToHexStringLower(sha.Hash!);
    }

    private static void ValidateTaskOptions(JsonElement snapshot, string[] arguments, string configuration)
    {
        HashSet<string> symbols = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, string> settings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string argument in arguments)
        {
            if (argument.Length == 0 || argument[0] is not ('/' or '-')) continue;
            int colon = argument.IndexOf(':');
            string name = argument[1..(colon < 0 ? argument.Length : colon)].ToLowerInvariant();
            string value = colon < 0 ? "" : argument[(colon + 1)..];
            switch (name)
            {
                case "checked": case "checked+":
                case "unsafe": case "unsafe+":
                case "features":
                    throw new InvalidDataException("Compiler switch is outside the pinned project profile: " + name);
                case "define": case "d":
                    foreach (string symbol in value.Split([';', ',']))
                        if (symbol.Length is 0 or > 256 || !symbols.Add(symbol) || symbols.Count > 32)
                            throw new InvalidDataException("Duplicate or invalid compiler define.");
                    continue;
                case "target": case "t": name = "outputType"; break;
                case "doc":
                    if (colon < 0 || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
                        throw new InvalidDataException("CWHLS3011: missing documentation output path.");
                    break;
                case "nostdlib": case "nostdlib+":
                case "checked-": case "unsafe-":
                case "optimize": case "optimize+": case "optimize-":
                case "deterministic": case "deterministic+":
                    if (colon >= 0) throw new InvalidDataException("Malformed compiler flag: " + name);
                    value = name.EndsWith('-') ? "false" : "true";
                    name = name.TrimEnd('+', '-');
                    break;
                case "langversion": name = "languageVersion"; break;
                case "nullable": name = "nullableMode"; if (colon < 0) value = "enable"; break;
                case "nullable+": case "nullable-":
                    if (colon >= 0) throw new InvalidDataException("Malformed nullable compiler flag.");
                    value = name.EndsWith('+') ? "enable" : "disable";
                    name = "nullableMode"; break;
                case "out": name = "assemblyName"; value = Path.GetFileNameWithoutExtension(value); break;
                default: continue;
            }
            if (string.IsNullOrWhiteSpace(value) || !settings.TryAdd(name, value))
                throw new InvalidDataException("Ambiguous compiler setting for " + name);
        }
        if (settings.GetValueOrDefault("nostdlib") != "true")
            throw new InvalidDataException("CWHLS3011: explicit /nostdlib is required to exclude implicit standard library references.");
        string expectedNullable = snapshot.TryGetProperty("nullableMode", out JsonElement nullableSetting)
            ? nullableSetting.GetString() ?? "disable" : "disable";
        if (!string.Equals(settings.GetValueOrDefault("nullableMode", "disable"), expectedNullable,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CWHLS1017: nullable compiler context differs from the frozen node.");
        if (!symbols.SetEquals(snapshot.GetProperty("defines").EnumerateArray().Select(item => item.GetString()!)))
            throw new InvalidDataException("Csc defines differ from the frozen node.");
        if (settings.GetValueOrDefault("languageVersion") !=
                (snapshot.TryGetProperty("languageVersion", out JsonElement language) ? language.GetString() : "15.0") ||
            !string.Equals(settings.GetValueOrDefault("outputType"),
                snapshot.TryGetProperty("outputType", out JsonElement outputType) ? outputType.GetString() : "library",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CWHLS3011: compiler language or output type differs from the frozen node.");
        if (snapshot.TryGetProperty("generatorAttestation", out _) &&
            (settings.ContainsKey("doc") ||
             settings.GetValueOrDefault("deterministic") != "true" ||
             settings.GetValueOrDefault("optimize", "false") != (configuration == "Debug" ? "false" : "true")))
            throw new InvalidDataException("CWHLS1017: Csc flags differ from the signed generator profile v3.");
        if (Text(snapshot, "assemblyName") != settings.GetValueOrDefault("assemblyName"))
            throw new InvalidDataException("CWHLS3011: Csc assembly name differs from the frozen node.");
    }

    private static string BindProjectReferenceOutput(JsonElement parent, JsonElement child,
        CompilerOutputIdentity[] outputs, CancellationToken token)
    {
        if (outputs.Length == 0)
            throw new InvalidDataException("A successful referenced Csc run has no captured output identity.");
        string assemblyName = Text(child, "assemblyName");
        if (assemblyName.Length is 0 or > 256 || assemblyName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Referenced project assembly identity is malformed.");
        if (!parent.TryGetProperty("metadataReferences", out JsonElement references) ||
            references.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Parent metadata-reference inventory is missing.");

        string? match = null;
        foreach (JsonElement reference in references.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string referencePath = Text(reference, "path").Replace('\\', '/');
            if (!TryReadDigest(reference, "sha256", out string referenceSha)) continue;
            const string projectPrefix = "refs/project/";
            if (!referencePath.StartsWith(projectPrefix, StringComparison.Ordinal)) continue;
            string referenceName = Path.GetFileName(referencePath);
            string encoded = Text(reference, "base64");
            if (encoded.Length == 0 || encoded.Length % 4 != 0)
                continue;
            int padding = encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0;
            long referenceBytes = encoded.Length / 4L * 3 - padding;
            foreach (CompilerOutputIdentity output in outputs)
            {
                string outputName = Path.GetFileName(output.Path);
                if (!string.Equals(referenceName, outputName,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                    !string.Equals(Path.GetFileNameWithoutExtension(outputName), assemblyName,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                    Path.GetExtension(outputName) is not (".dll" or ".exe"))
                    continue;
                // /out and /refout commonly have identical leaf names but different contents.
                if (string.Equals(referenceSha, output.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    referenceBytes == output.Bytes)
                {
                    if (match is not null)
                        throw new InvalidDataException("Ambiguous child compiler output binding.");
                    VerifyProjectReferenceBytes(encoded, output.Bytes, output.Sha256, token);
                    match = referencePath;
                }
            }
        }
        return match ?? throw new InvalidDataException("Child Csc output is not bound to a parent project-reference input.");
    }

    private static void VerifyProjectReferenceBytes(ReadOnlySpan<char> encoded, long expectedBytes, string expectedSha, CancellationToken token)
    {
        // Hash exactly the retained parent input without allocating another assembly-sized array.
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[3072];
        long length = 0;
        while (!encoded.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(4096, encoded.Length);
            int data = count;
            if (encoded.Length == count)
                while (data > count - 2 && encoded[data - 1] == '=') data--;
            for (int i = 0; i < data; i++)
                if (!char.IsAsciiLetterOrDigit(encoded[i]) && encoded[i] is not ('+' or '/'))
                    throw new InvalidDataException("Invalid project-reference base64 alphabet or padding.");
            if (!Convert.TryFromBase64Chars(encoded[..count], buffer, out int decoded))
                throw new InvalidDataException("Invalid captured project-reference bytes.");
            hash.AppendData(buffer[..decoded]);
            length += decoded;
            encoded = encoded[count..];
        }
        if (length != expectedBytes ||
            !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(expectedSha)))
            throw new InvalidDataException("Captured compiler input bytes differ from their pinned identity.");
    }

    private static bool TryReadDigest(JsonElement element, string property, out string digest)
    {
        digest = string.Empty;
        if (!element.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            return false;
        string? candidate = value.GetString();
        if (candidate is not { Length: 64 } || !candidate.All(Uri.IsHexDigit)) return false;
        digest = candidate;
        return true;
    }

    private static long? GetOptionalFileTime(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long time) && time > 0 ? time : null;

    /// <summary>Bind the scalar and transition requests to one observed run and one snapshot lease.</summary>
    public CoreHlsTransitionRequestV1 CaptureAndBindTransition(ReadOnlyMemory<byte> cscHostLog,
        string expectedCscHostLogSha256, ReadOnlyMemory<byte> targetInputReceipt,
        ReadOnlyMemory<byte> responseSnapshot, ReadOnlyMemory<byte> evaluatedProjectCapture,
        string captureSha256, CoreHlsRequestInputV2 semanticContext, CoreHlsTransitionV1 transition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transition);
        CoreHlsCompilationRequestV1 scalar = CaptureAndBindWithResponse(cscHostLog, expectedCscHostLogSha256, targetInputReceipt,
            responseSnapshot, evaluatedProjectCapture, captureSha256, semanticContext, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CoreHlsTransitionRequestV1 result = scalar.WithTransition(transition);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            _snapshots.Release(scalar.Run);
            throw;
        }
    }

    /// <summary>Legacy metadata-only overload. A same-run response byte snapshot is required for binding.</summary>
    public CoreHlsCompilationRequestV1 CaptureAndBind(ReadOnlyMemory<byte> cscHostLog,
        string expectedCscHostLogSha256, ReadOnlyMemory<byte> targetInputReceipt,
        ReadOnlyMemory<byte> evaluatedProjectCapture, string captureSha256,
        CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken = default) =>
        throw new InvalidDataException("Same-run binding requires the retained Csc response bytes; use CaptureAndBindWithResponse.");

    private CoreHlsCompilationRequestV1 Bind(ReadOnlyMemory<byte> cscHostLog,
        string expectedCscHostLogSha256, ReadOnlyMemory<byte> targetInputReceipt,
        ReadOnlyMemory<byte> evaluatedProjectCapture, string captureSha256, CoreHlsRequestInputV2 semanticContext,
        byte[] responseSnapshot, CancellationToken cancellationToken, out JsonElement[] records)
    {
        ArgumentNullException.ThrowIfNull(semanticContext);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(semanticContext.Toolchain);
        CoreHlsCaptureRunEvidenceV1 evidence;
        try
        {
            evidence = ReadCscEvidence(cscHostLog, expectedCscHostLogSha256, targetInputReceipt,
                semanticContext.Toolchain.SdkVersion, responseSnapshot, out records);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException("Malformed Csc capture evidence.", ex);
        }
        return _snapshots.ImportBound(evidence, evaluatedProjectCapture, captureSha256,
            semanticContext, cancellationToken);
    }

    public CoreHlsCompilationRequestV1 CreateRequest(CoreHlsCaptureRunV1 run,
        CoreHlsRootV1 root, CoreHlsIntentV1 intent, CoreHlsTargetV1 target,
        ReadOnlyMemory<byte> canonicalCompanionJson, CancellationToken cancellationToken = default) =>
        _snapshots.CreateRequest(run, root, intent, target, canonicalCompanionJson, cancellationToken);

    /// <summary>Reissue the same scalar input for a different downstream architecture.
    /// The caller retains the lease. No new capture, observation or admission is created.</summary>
    public CoreHlsCompilationRequestV1 ReuseProjectRequest(CoreHlsProjectRetentionV1 expected,
        CoreHlsCaptureRunV1 run, string expectedScalarRequestSha256, CoreHlsRootV1 root,
        CoreHlsIntentV1 intent, CoreHlsTargetV1 target, ReadOnlyMemory<byte> canonicalCompanionJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (!IsSha(expectedScalarRequestSha256) || !expectedScalarRequestSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Missing or invalid scalar request address.");
        return _snapshots.CreateRequestCore(run, root, intent, target, canonicalCompanionJson,
            cancellationToken, expected, expectedScalarRequestSha256);
    }

    public void Release(CoreHlsCaptureRunV1 run) => _snapshots.Release(run);

    public void Dispose() => _snapshots.Dispose();

    private static CoreHlsCaptureRunEvidenceV1 ReadCscEvidence(ReadOnlyMemory<byte> logBytes,
        string expectedLogSha256, ReadOnlyMemory<byte> receiptBytes, string expectedSdk, byte[] responseSnapshot, out JsonElement[] rows)
    {
        const int maxLogBytes = 4 * 1024 * 1024;
        const int maxReceiptBytes = 2 * 1024 * 1024;
        if (logBytes.IsEmpty || logBytes.Length > maxLogBytes || receiptBytes.IsEmpty ||
            receiptBytes.Length > maxReceiptBytes || !IsSha(expectedLogSha256))
            throw new InvalidDataException("Invalid capture evidence size or log pin.");
        // Both callers already own frozen launch bytes. Freeze the externally supplied receipt here.
        receiptBytes = receiptBytes.ToArray();
        byte[] logDigest = SHA256.HashData(logBytes.Span);
        if (!CryptographicOperations.FixedTimeEquals(logDigest, Convert.FromHexString(expectedLogSha256)))
            throw new InvalidDataException("Csc host log or target-input receipt exceeds its bound or differs from its external SHA-256 pin.");

        rows = ReadJsonLines(logBytes, 3, "Csc host log");
        if (rows.Any(row => Text(row, "schema") != "hybridcpu.csc-launch-probe/v1") ||
            Text(rows[0], "record") != "launch" || Text(rows[1], "record") != "response-snapshot" ||
            Text(rows[2], "record") != "result")
            throw new InvalidDataException("Csc host log schema or record order is unsupported.");
        string runId = Text(rows[0], "runId");
        string buildId = Text(rows[0], "buildRunId");
        string nodeKey = Text(rows[0], "nodeKey");
        if (!CoreHlsCaptureRunIdentityV1.IsValid(runId) ||
            string.IsNullOrWhiteSpace(buildId) || buildId.Length > 128 || buildId.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(nodeKey) || nodeKey.Length > 256 || nodeKey.Any(char.IsControl) ||
            rows.Skip(1).Any(row => Text(row, "runId") != runId))
            throw new InvalidDataException("Csc host run identity is malformed or inconsistent.");
        JsonElement launch = rows[0], response = rows[1], result = rows[2];
        string compilerSha = Sha(Text(launch, "targetExecutableSha256"), "Csc executable pin");
        if (!launch.TryGetProperty("compilerOutputRoot", out _) ||
            !result.TryGetProperty("generatedOutputReceiptSha256", out _))
            throw new InvalidDataException("CWHLS1017: fresh binding requires an explicit compiler output root and generated receipt pin.");
        long timeoutTicks = Integer(launch, "childTimeoutTicks");
        if (timeoutTicks < TimeSpan.TicksPerMillisecond || timeoutTicks > 10 * TimeSpan.TicksPerMinute)
            throw new InvalidDataException("Csc deadline is outside the host contract.");
        if (!Boolean(result, "childProcessTreeExitConfirmed") ||
            !Boolean(launch, "targetInputCaptureEnabled") || !Boolean(launch, "targetPathPinMatched") || !Boolean(launch, "targetHashPinMatched") ||
            Text(launch, "expectedExecutableSha256") != compilerSha ||
            !Boolean(response, "sourceHeldReadOnlyUntilChildExit") ||
            Text(result, "status") != "Exited" || !Boolean(result, "childStarted") ||
            Integer(result, "childExitCode") != 0)
            throw new InvalidDataException("Csc run lacks matching executable, response-handle or successful child evidence.");
        // The accepted target v2 profile requires analyzer roots, including signed zero-output runs.
        if (Text(result, "generatedOutputCaptureStatus") != "Captured" ||
            !result.TryGetProperty("generatedOutputPins", out JsonElement inventory) ||
            inventory.ValueKind != JsonValueKind.Array || inventory.GetArrayLength() > GeneratedOutputCapture.MaxFiles ||
            string.IsNullOrWhiteSpace(Text(result, "generatedOutputReceipt")))
            throw new InvalidDataException("Csc output capture was refused or its receipt is incomplete.");
        if (Text(result, "compilerOutputCaptureStatus") != "Captured" ||
            !result.TryGetProperty("compilerOutputPins", out JsonElement outputPins) ||
            outputPins.ValueKind != JsonValueKind.Array || outputPins.GetArrayLength() is < 1 or > 2)
            throw new InvalidDataException("Csc compiler output capture failed or is incomplete.");
        string responseSha = Sha(Text(response, "responseSha256"), "Csc response pin");
        if (responseSnapshot.LongLength != Integer(response, "responseBytes") ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(responseSnapshot), Convert.FromHexString(responseSha)))
            throw new InvalidDataException("Retained response bytes differ from the observed Csc run.");
        if (Text(launch, "responseFilePath") != Text(response, "responseFilePath") ||
            Text(launch, "responseCopyPath") != Text(response, "responseCopyPath") ||
            Text(result, "responseCopyPath") != Text(response, "responseCopyPath") ||
            Text(result, "responseSha256") != responseSha || Integer(response, "responseBytes") is < 1 or > 2 * 1024 * 1024 ||
            Integer(result, "responseBytes") != Integer(response, "responseBytes"))
            throw new InvalidDataException("Csc response snapshot and child result pins disagree.");
        string receiptSha = Sha(Text(result, "targetInputCaptureSha256"), "target-input receipt pin");
        if (Text(result, "targetInputCaptureStatus") != "Captured" ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(receiptBytes.Span), Convert.FromHexString(receiptSha)))
            throw new InvalidDataException("Csc run has no byte-matching target-input receipt.");

        JsonElement receipt = ReadJson(receiptBytes, "target-input receipt");
        string receiptSchema = Text(receipt, "schema");
        if (receiptSchema != "circuitweave.csharp-hls-csc-target-input-capture/v2" ||
            Text(receipt, "qualification") != "DiagnosticOnly" || Text(receipt, "admission") != "NotAdmitted" ||
            Text(receipt, "captureBoundary") != "same-build-invocation" ||
            Text(receipt, "runId") != buildId || Text(receipt, "nodeKey") != nodeKey ||
            Text(receipt, "sdkVersion") != expectedSdk)
            throw new InvalidDataException("Target-input receipt schema, status or SDK differs from the semantic request.");
        JsonElement producer = receipt.GetProperty("producerIdentity");
        if (Text(producer, "id") != "hardwarebridge.csc-launch-probe/v1" ||
            Sha(Text(producer, "sha256"), "probe executable pin") != Sha(Text(launch, "probeSha256"), "launch probe pin"))
            throw new InvalidDataException("Target-input receipt compiler host pin differs from Csc launch evidence.");
        JsonElement invocation = receipt.GetProperty("cscInvocation");
        if (Text(invocation, "nodeKey") != Text(receipt, "nodeKey") ||
            Integer(invocation, "pid") <= 0 || Integer(invocation, "pid") != Integer(result, "childPid") ||
            Integer(invocation, "childExitCode") != 0 || Text(invocation, "responseSha256") != responseSha)
            throw new InvalidDataException("Target-input receipt does not bind the exact Csc child and response bytes.");

        ValidateArtifact(receipt.GetProperty("project"), "path");
        ValidateArtifact(receipt.GetProperty("projectAssets"), "path");
        ValidateArtifact(producer, "path");
        HashSet<string> targetNames = new HashSet<string>(StringComparer.Ordinal);
        int itemCount = 0, sequence = 0;
        foreach (JsonElement target in receipt.GetProperty("targets").EnumerateArray())
        {
            string name = Text(target, "name");
            if (name is not ("ResolveTargetingPackAssets" or "ResolveLockFileAnalyzers" or "BeforeCoreCompile") ||
                Integer(target, "startSequence") != ++sequence || Integer(target, "completionSequence") != ++sequence ||
                (name == "BeforeCoreCompile") != (sequence == 6) ||
                !targetNames.Add(name) || Text(target, "result") != "Success" ||
                Integer(target, "exitCode") != 0 || !Boolean(target, "outputsComplete"))
                throw new InvalidDataException("Target-input receipt has duplicate or unsuccessful target rows.");
            foreach (JsonElement item in target.GetProperty("items").EnumerateArray())
            {
                ValidateArtifact(item);
                if (++itemCount > 512 || Text(item, "itemKind") is not ("Analyzer" or "AnalyzerDependency"))
                    throw new InvalidDataException("Unsupported or excessive target input rows.");
            }
        }
        if (!targetNames.Contains("ResolveTargetingPackAssets") || !targetNames.Contains("ResolveLockFileAnalyzers") ||
            targetNames.Count != 3 || Integer(invocation, "startSequence") != sequence + 1 || itemCount == 0)
            throw new InvalidDataException("Target-input receipt omits successful SDK or analyzer input inventories.");
        JsonElement analyzerRoots = invocation.GetProperty("analyzerRoots");
        foreach (JsonElement analyzer in analyzerRoots.EnumerateArray()) ValidateArtifact(analyzer);
        if (Integer(invocation, "analyzerRootCount") != analyzerRoots.GetArrayLength() ||
            analyzerRoots.GetArrayLength() is < 1 or > 512)
            throw new InvalidDataException("Target-input receipt analyzer root inventory is incomplete.");
        ValidateSameRunAnalyzerInventory(receipt, analyzerRoots);
        if (!OperatingSystem.IsWindows())
            throw new InvalidDataException("The Windows task observer requires retained response bytes.");
        var paths = global::HardwareBridge.CscLaunchProbe.TargetInputCapture.ParseAnalyzerPaths(
            responseSnapshot, Text(launch, "workingDirectory"));
        if (!paths.SequenceEqual(analyzerRoots.EnumerateArray().Select(row => Text(row, "fullPath")), PathComparer))
            throw new InvalidDataException("Task analyzer paths or order differ from the retained response.");

        string logSha = Convert.ToHexStringLower(logDigest);
        return new(runId, logSha, compilerSha, responseSha, receiptSha,
            Sha(Text(receipt.GetProperty("project"), "sha256"), "project pin"),
            Text(receipt, "configuration"), Text(receipt, "targetFramework"), expectedSdk, buildId, nodeKey,
            responseBytesRechecked: true)
        {
            GeneratedReceiptSha256 = Sha(Text(result, "generatedOutputReceiptSha256"), "generated receipt"),
            ProbeSha256 = Sha(Text(launch, "probeSha256"), "launch probe"),
            TreeExitConfirmed = true,
            ProjectPath = Text(receipt.GetProperty("project"), "path"),
            AssetsPath = Text(receipt.GetProperty("projectAssets"), "path"),
            AssetsSha256 = Sha(Text(receipt.GetProperty("projectAssets"), "sha256"), "assets pin"),
            FinalAnalyzerDependencies = Array.AsReadOnly(receipt.GetProperty("targets").EnumerateArray()
                .Single(target => Text(target, "name") == "BeforeCoreCompile").GetProperty("items").EnumerateArray()
                .Where(item => Text(item, "itemKind") == "AnalyzerDependency")
                .Select(item => (CanonicalAnalyzerPath(Text(item, "fullPath")), Text(item, "sha256"),
                    Integer(item, "byteLength"))).ToArray()),
            AnalyzerPins = Array.AsReadOnly(analyzerRoots.EnumerateArray()
                .Select(row => (Sha256: Sha(Text(row, "sha256"), "analyzer pin"), ByteLength: (long)Integer(row, "byteLength")))
                .OrderBy(pin => pin.Sha256, StringComparer.Ordinal).ThenBy(pin => pin.ByteLength).ToArray())
        };
    }

    private static void ValidateSameRunAnalyzerInventory(JsonElement receipt, JsonElement analyzerRoots)
    {
        JsonElement targets = receipt.GetProperty("targets");
        JsonElement finalTarget = targets.EnumerateArray().SingleOrDefault(target =>
            Text(target, "name") == "BeforeCoreCompile");
        if (finalTarget.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Target-input receipt omits the same-run BeforeCoreCompile inventory.");
        JsonElement crosswalk = receipt.GetProperty("analyzerRootCrosswalk");
        int count = analyzerRoots.GetArrayLength();
        if (Text(crosswalk, "schema") != "circuitweave.hardwarebridge.csc-final-analyzer-root-crosswalk/v1" ||
            Text(crosswalk, "qualification") != "DiagnosticOnly" || Text(crosswalk, "admission") != "NotAdmitted" ||
            Text(crosswalk, "dependencyClosure") != "NotEstablished" || Boolean(crosswalk, "sdkClosureComplete") ||
            Text(crosswalk, "coverage") != "Complete" || Integer(crosswalk, "cscAnalyzerRootCount") != count ||
            Integer(crosswalk, "finalAnalyzerItemCount") != count || Integer(crosswalk, "matchedRootCount") != count ||
            Integer(crosswalk, "missingRootCount") != 0 || Integer(crosswalk, "extraFinalAnalyzerItemCount") != 0 ||
            crosswalk.GetProperty("rows").GetArrayLength() != count)
            throw new InvalidDataException("Incomplete or incompatible final analyzer crosswalk.");
        Dictionary<string, JsonElement> targetAnalyzers = new Dictionary<string, JsonElement>(PathComparer);
        foreach (JsonElement item in finalTarget.GetProperty("items").EnumerateArray())
        {
            if (Text(item, "itemKind") != "Analyzer") continue;
            ValidateArtifact(item);
            string path = CanonicalAnalyzerPath(Text(item, "fullPath"));
            if (!targetAnalyzers.TryAdd(path, item))
                throw new InvalidDataException("Same-run final analyzer inventory contains duplicate paths.");
        }
        JsonElement.ArrayEnumerator rows = crosswalk.GetProperty("rows").EnumerateArray();
        foreach (JsonElement root in analyzerRoots.EnumerateArray())
        {
            string path = CanonicalAnalyzerPath(Text(root, "fullPath"));
            if (!rows.MoveNext() || !targetAnalyzers.Remove(path, out JsonElement item) ||
                Integer(item, "byteLength") != Integer(root, "byteLength") ||
                Text(item, "sha256") != Text(root, "sha256") ||
                Text(rows.Current, "status") != "Complete" || Integer(rows.Current, "finalAnalyzerItemMatchCount") != 1 ||
                Text(rows.Current, "cscRootPath") != Text(root, "fullPath") ||
                Text(rows.Current, "cscRootSha256") != Text(root, "sha256") ||
                Integer(rows.Current, "cscRootByteLength") != Integer(root, "byteLength") ||
                !JsonElement.DeepEquals(rows.Current.GetProperty("finalAnalyzerItem"), item))
                throw new InvalidDataException("Csc response analyzer roots differ from the same-run final compiler inputs.");
        }
        if (targetAnalyzers.Count != 0)
            throw new InvalidDataException("Same-run final analyzer inventory contains roots absent from the pinned Csc response.");
    }

    private static string CanonicalAnalyzerPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Analyzer inventory requires an absolute path without control characters.");
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException("Analyzer inventory path is malformed.", error);
        }
    }
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static JsonElement[] ReadJsonLines(ReadOnlyMemory<byte> bytes, int expectedCount, string label)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes.Span); }
        catch (DecoderFallbackException error) { throw new InvalidDataException(label + " is not strict UTF-8.", error); }
        using StringReader lines = new StringReader(text);
        JsonElement[] result = new JsonElement[expectedCount];
        for (int i = 0; i < expectedCount; i++)
        {
            if (lines.ReadLine() is not { Length: > 0 } line)
                throw new InvalidDataException(label + " contains a missing or empty record.");
            using JsonDocument document = JsonDocument.Parse(line,
                new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            result[i] = document.RootElement.Clone();
        }
        if (lines.ReadLine() is not null)
            throw new InvalidDataException(label + " contains unconsumed records.");
        return result;
    }

    private static JsonElement ReadJson(ReadOnlyMemory<byte> bytes, string label)
    {
        using JsonDocument document = ParseStrictDocument(bytes, label);
        return document.RootElement.Clone();
    }

    private static void ValidateArtifact(JsonElement artifact, string pathProperty = "fullPath")
    {
        string captured = Text(artifact, "capturedPath");
        if (string.IsNullOrWhiteSpace(Text(artifact, pathProperty)) || !Path.IsPathFullyQualified(Text(artifact, pathProperty)) ||
            !captured.StartsWith("inputs/", StringComparison.Ordinal) || captured.Length > 4096 ||
            captured.Contains('\\') || captured.Contains(':') || captured.Any(char.IsControl) ||
            captured.Split('/').Any(part => part is "" or "." or "..") ||
            Integer(artifact, "byteLength") is < 1 or > 64L * 1024 * 1024)
            throw new InvalidDataException("Target-input artifact identity or byte length is outside its bound.");
        _ = Sha(Text(artifact, "sha256"), "target-input artifact SHA-256");
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new InvalidDataException("Missing or invalid " + property + " field.");

    private static bool Boolean(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : throw new InvalidDataException("Missing or invalid " + property + " field.");

    private static long Integer(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.TryGetInt64(out long number)
            ? number : throw new InvalidDataException("Missing or invalid " + property + " field.");

    private static string Sha(string value, string label) => IsSha(value)
        ? value.ToLowerInvariant() : throw new InvalidDataException(label + " is malformed.");

    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static JsonDocument ParseStrictDocument(ReadOnlyMemory<byte> bytes, string label)
    {
        try
        {
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(label + " contains malformed JSON or duplicate properties.", error);
        }
    }
}
