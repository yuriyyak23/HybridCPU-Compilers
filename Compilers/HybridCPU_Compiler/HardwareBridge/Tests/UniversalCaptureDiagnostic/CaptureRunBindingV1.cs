using System.Collections.Concurrent;
using System.Security.Cryptography;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

namespace HardwareBridge.UniversalCaptureDiagnostic;

internal sealed record CaptureRunBindingV1(string CaptureSha256, string RequestSha256,
    string RunId, byte[] RequestBytes);

/// <summary>Test-only binding over the existing capture adapter. It adds no wire or host contract.</summary>
internal sealed class CaptureRunBindingSessionV1
{
    private readonly byte[] _capture;
    private readonly string _captureSha256;
    private readonly ConcurrentDictionary<string, CaptureRunBindingV1> _issuedRuns = new(StringComparer.Ordinal);

    public CaptureRunBindingSessionV1(ReadOnlySpan<byte> capture, string pinnedCaptureSha256)
    {
        if (capture.Length > CoreCSharpHlsRequestV2.MaxRequestBytes || !Digest(pinnedCaptureSha256))
            throw new InvalidDataException("Frozen capture exceeds the byte limit or has an invalid independent SHA-256 pin.");
        _captureSha256 = Hash(capture);
        if (!FixedEquals(_captureSha256, pinnedCaptureSha256))
            throw new InvalidDataException("Frozen capture bytes do not match the caller's independent SHA-256 pin.");
        _capture = capture.ToArray();
    }

    public CaptureRunBindingV1 CreateFreshRun(string runId, CoreHlsRequestInputV2 context)
    {
        if (string.IsNullOrWhiteSpace(runId) || runId.Length > 128 || runId.Any(char.IsControl))
            throw new InvalidDataException("A bounded fresh run identity is required.");
        VerifyFrozenCapture();
        var adapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(_capture, _captureSha256, context);
        if (adapted.Artifact.UpstreamCaptureSha256 != _captureSha256 ||
            adapted.Artifact.RequestSha256 != adapted.Sha256 || Hash(adapted.RequestBytes) != adapted.Sha256 ||
            adapted.Artifact.Status != "CandidateOnly" || adapted.Artifact.Admission != "NotAdmitted")
            throw new InvalidDataException("Existing adapter output did not preserve capture/request pins or diagnostic status.");
        var binding = new CaptureRunBindingV1(_captureSha256, adapted.Sha256, runId, adapted.RequestBytes);
        if (!_issuedRuns.TryAdd(runId, binding))
            throw new InvalidDataException("Run identity was already used in this capture session.");
        return binding;
    }

    public void Verify(CaptureRunBindingV1 binding, string runId, ReadOnlySpan<byte> requestBytes)
    {
        ArgumentNullException.ThrowIfNull(binding);
        VerifyFrozenCapture();
        string requestSha256 = Hash(requestBytes);
        if (binding.CaptureSha256 != _captureSha256 || binding.RunId != runId ||
            binding.RequestSha256 != requestSha256 || Hash(binding.RequestBytes) != requestSha256 ||
            !_issuedRuns.TryGetValue(runId, out CaptureRunBindingV1? issued) || !ReferenceEquals(binding, issued) ||
            issued.RequestSha256 != requestSha256)
            throw new InvalidDataException("Run identity or request bytes do not match the issued capture binding.");
    }

    public void VerifyCaptureBytes(ReadOnlySpan<byte> candidate)
    {
        if (!FixedEquals(Hash(candidate), _captureSha256))
            throw new InvalidDataException("Capture bytes changed after the independent pin was established.");
    }

    private void VerifyFrozenCapture() => VerifyCaptureBytes(_capture);

    private static bool Digest(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(a), Convert.FromHexString(b));
    private static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
