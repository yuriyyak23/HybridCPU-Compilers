namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

/// <summary>Entry for runs with a host log and a target-input receipt validated by the capture engine.</summary>
public sealed partial class CoreHlsSnapshotStoreV1
{
    internal CoreHlsCompilationRequestV1 ImportBound(CoreHlsCaptureRunEvidenceV1 evidence,
        ReadOnlyMemory<byte> captureBytes, string expectedCaptureSha256, CoreHlsRequestInputV2 context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (string.IsNullOrWhiteSpace(evidence.RunId) || !IsSha(evidence.CscLogSha256) ||
            !IsSha(evidence.CompilerSha256) || !IsSha(evidence.ResponseSha256) ||
            !IsSha(evidence.TargetInputReceiptSha256) || !evidence.ResponseBytesRechecked ||
            string.IsNullOrWhiteSpace(evidence.BuildRunId) || string.IsNullOrWhiteSpace(evidence.NodeKey))
            throw new InvalidDataException("Pinned Csc run evidence is incomplete.");
        return ImportCore(evidence.RunId, captureBytes, expectedCaptureSha256, context, evidence, cancellationToken);
    }
}
