using System.Text.Json;
using System.Text.Json.Serialization;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Detached governance statement. The protected ref is an external
/// attestation, never inferred from a local checkout or a producer manifest.</summary>
public sealed record CoreHlsDeploymentApprovalV1(string Schema, string BridgeRef, bool RefProtected,
    string BridgeCommit, string CoreCommit, string ManifestSha256, string SelectionSha256, string SdkDirectoriesSha256,
    string? ScalarRequestSha256, string? TransitionRequestSha256, string AppContainerSid,
    CoreHlsCaptureCapabilitiesV1 Capabilities, string InvocationSha256);

public sealed partial class CoreHlsCaptureEngineV1
{
    public const string DeploymentApprovalSchema = "hardwarebridge/protected-deployment/v1";
    // The independent issuer chooses the one-time nonce after plan approval.
    // Execution evidence still authenticates and consumes the complete challenge.
    public static string DeploymentInvocationSha256(CoreHlsExecutionChallengeV1 challenge)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = DeploymentApprovalSchema, challenge.BuildRunId, challenge.StartUtc, challenge.EndUtc,
            challenge.ExecutorSha256, challenge.ProbeSha256, challenge.CompilerSha256, challenge.ObserverKeySha256,
            challenge.EnvironmentSha256, challenge.BaselineSha256, challenge.Owner, challenge.SourceRoot,
            challenge.Deployment
        }, ApprovalWire);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
    }
    private static readonly JsonSerializerOptions ApprovalWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false, MaxDepth = 8,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>Check governance independently of the observer and producer.</summary>
    public static CoreHlsDeploymentApprovalV1 VerifyProtectedDeployment(CoreHlsExecutionChallengeV1 challenge,
        ReadOnlyMemory<byte> statement, string statementSha256, string governanceKeySha256,
        ReadOnlySpan<byte> governanceSpki, ReadOnlySpan<byte> signature,
        string bridgeCommit, string coreCommit, string manifestSha256, CancellationToken token = default)
    {
        static bool Pin(string? value, int length = 64) => value?.Length == length &&
            value.All(char.IsAsciiHexDigitLower) && value.Any(c => c != '0');
        ArgumentNullException.ThrowIfNull(challenge);
        token.ThrowIfCancellationRequested();
        ValidateChallenge(challenge);
        if (!Pin(governanceKeySha256) || governanceKeySha256 == challenge.ObserverKeySha256 ||
            !Pin(statementSha256) || !Pin(manifestSha256) || !Pin(bridgeCommit, 40) || !Pin(coreCommit, 40))
            throw new InvalidDataException("CWHLS3011: missing independent deployment pins.");
        byte[] bytes = CoreHlsCompilationRequestV1.CopyPinned(statement, statementSha256, 32768,
            "protected deployment", token);
        CoreHlsExecutionEvidenceV1.VerifyDetached(bytes, governanceKeySha256, governanceSpki, signature);
        CoreHlsDeploymentApprovalV1? approval = JsonSerializer.Deserialize<CoreHlsDeploymentApprovalV1>(bytes, ApprovalWire);
        if (approval is not { Schema: DeploymentApprovalSchema, BridgeRef: "refs/heads/master", RefProtected: true } ||
            approval.BridgeCommit != bridgeCommit || approval.CoreCommit != coreCommit ||
            approval.InvocationSha256 != DeploymentInvocationSha256(challenge) || approval.Capabilities != Capabilities ||
            approval.ManifestSha256 != manifestSha256 || !Pin(approval.SelectionSha256) || !Pin(approval.SdkDirectoriesSha256) ||
            approval.ScalarRequestSha256 is { } scalar && !Pin(scalar) ||
            approval.TransitionRequestSha256 is { } transition &&
                (!Pin(transition) || approval.ScalarRequestSha256 is null || transition == approval.ScalarRequestSha256))
            throw new InvalidDataException("UnprotectedMasterRef or inconsistent deployment approval.");
        ValidateScopedChallenge(challenge, approval.AppContainerSid);
        token.ThrowIfCancellationRequested();
        return approval;
    }

    /// <summary>The isolated Host provisions both hashes and both reviewed commits
    /// independently of the capture. Hold the returned lease through process drain.
    /// A fresh capture can omit request pins. Such a lease cannot reopen a project.</summary>
    public static InputLease AcquireApprovedInputLease(CoreHlsExecutionChallengeV1 challenge,
        ReadOnlyMemory<byte> statement, string statementSha256, string governanceKeySha256,
        ReadOnlySpan<byte> governanceSpki, ReadOnlySpan<byte> signature,
        string bridgeCommit, string coreCommit, ReadOnlyMemory<byte> manifest, string manifestSha256,
        string executorPath, string probePath, string compilerPath, CancellationToken token = default)
    {
        CoreHlsDeploymentApprovalV1 approval = VerifyProtectedDeployment(challenge, statement, statementSha256, governanceKeySha256,
            governanceSpki, signature, bridgeCommit, coreCommit, manifestSha256, token);
        InputLease lease = new InputLease(challenge, manifest, manifestSha256, executorPath, probePath,
            compilerPath, token, approval);
        try
        {
            string relative = Path.GetRelativePath(challenge.SourceRoot, lease.RootProject);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("CWHLS3011: approved project outside the source root.");
            // Validate the signed membership before the Host can begin evaluation.
            // The same lease checks live names again at each trust boundary.
            lease.CheckSdkMembership(token);
            token.ThrowIfCancellationRequested();
            lease.CheckLive();
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
}
