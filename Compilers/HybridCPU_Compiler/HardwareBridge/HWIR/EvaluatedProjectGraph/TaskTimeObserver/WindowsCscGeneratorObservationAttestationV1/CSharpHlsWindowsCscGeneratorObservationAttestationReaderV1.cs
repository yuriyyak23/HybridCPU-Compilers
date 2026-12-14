using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareBridge.WindowsCscGeneratorObservationAttestationV1;

/// <summary>
/// Verifies a proposed, externally signed Windows Csc zero-output observation. This reader is
/// deliberately not connected to request creation or producer admission.
/// </summary>
public static class CSharpHlsWindowsCscGeneratorObservationAttestationReaderV1
{
    /// <summary>Versioned schema for the proposed Windows Csc host assertion.</summary>
    public const string Schema = "circuitweave.windows-csc-generator-observation-attestation/v1";
    /// <summary>Schema name used by the canonical empty generated-output set.</summary>
    public const string EmptyOutputSetSchema = "circuitweave.windows-csc-generated-output-set/v1";
    /// <summary>SHA-256 of the canonical empty generated-output set.</summary>
    public static readonly string EmptyOutputSetSha256 = Sha(
        "{\"schema\":\"circuitweave.windows-csc-generated-output-set/v1\",\"files\":[]}"u8);
    private const int MaximumDocumentBytes = 32 * 1024;
    private const int MaximumPublicKeyBytes = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        WriteIndented = false,
        MaxDepth = 8
    };

    private sealed record SignedPayload(
        string Schema, string KeyId, string RunId, string ProjectNodeId,
        string ProjectCaptureSha256, string CscInputCaptureSha256, string AnalyzerCrosswalkSha256,
        string CscAnalyzerRowsCoverage, string EvaluatedProjectAnalyzerCoverage, string DependencyClosureStatus,
        string DependencyClosureSha256, string CscImageSha256, string LaunchProbeImageSha256,
        string CscArgvSha256, string CscResponseSha256, string LaunchObservationSha256,
        string GeneratedOutputReceiptSha256, string GeneratedOutputSetSha256,
        int GeneratedOutputFileCount, int ProbeProcessId, int CscProcessId, long CscCreationFileTimeUtc,
        bool LaunchSucceeded, int ExitCode, bool TimedOut, bool Cancelled,
        string IsolationReceiptSha256, string DeclaredReadGrantSetSha256,
        string DeclaredWriteGrantSetSha256, int AppliedActiveProcessLimit,
        long AppliedJobMemoryLimitBytes, bool ProfileCleanupSucceeded,
        bool JobCleanupSucceeded, bool AclCleanupSucceeded, string IssuedUtc);

    /// <summary>Verifies canonical bytes, externally supplied scope/key pins, freshness, host outcome and signature.</summary>
    public static bool TryReadAndVerify(ReadOnlySpan<byte> documentBytes,
        CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 expected,
        ReadOnlySpan<byte> trustedPublicKeyPem, string trustedKeyId, string trustedPublicKeySha256,
        DateTimeOffset now, out CSharpHlsWindowsCscGeneratorObservationResultV1? result,
        out string error)
    {
        result = null;
        error = string.Empty;
        if (documentBytes.Length is < 2 or > MaximumDocumentBytes)
            return Refuse("Attestation document is empty or exceeds its byte bound.", out error);
        if (expected is null || !ValidExpected(expected) || trustedPublicKeyPem.Length is < 1 or > MaximumPublicKeyBytes ||
            !IsSha(trustedPublicKeySha256) || !FixedEquals(Sha(trustedPublicKeyPem), trustedPublicKeySha256) ||
            !ValidKeyId(trustedKeyId) || !IsCanonicalP256PublicKey(trustedPublicKeyPem))
            return Refuse("External pins or trusted signer identity are invalid.", out error);

        CSharpHlsWindowsCscGeneratorObservationAttestationV1 value;
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(documentBytes.ToArray(),
                new JsonDocumentOptions { MaxDepth = 8, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            if (HasDuplicateProperties(parsed.RootElement))
                return Refuse("Attestation contains duplicate JSON properties.", out error);
            value = JsonSerializer.Deserialize<CSharpHlsWindowsCscGeneratorObservationAttestationV1>(documentBytes, Json)
                ?? throw new JsonException("Attestation is null.");
            if (!SerializeCanonical(value).AsSpan().SequenceEqual(documentBytes))
                return Refuse("Attestation is not in canonical JSON encoding.", out error);
        }
        catch (JsonException)
        {
            return Refuse("Attestation JSON is malformed or contains an unknown field.", out error);
        }

        if (value.Schema != Schema || value.KeyId != trustedKeyId || !SameScope(value, expected))
            return Refuse("Attestation version, signer or externally pinned scope does not match.", out error);
        if (value.CscAnalyzerRowsCoverage != "Complete" || value.EvaluatedProjectAnalyzerCoverage != "Complete" ||
            value.DependencyClosureStatus != "Complete")
            return Refuse("Analyzer role crosswalk and dependency/runtime closure are not complete.", out error);
        if (!value.LaunchSucceeded || value.ExitCode != 0 || value.TimedOut || value.Cancelled ||
            value.GeneratedOutputFileCount != 0 || value.GeneratedOutputSetSha256 != EmptyOutputSetSha256 ||
            value.ProbeProcessId <= 0 || value.CscProcessId <= 0 ||
            value.CscCreationFileTimeUtc <= 0 || value.AppliedActiveProcessLimit is < 1 or > 64 ||
            value.AppliedJobMemoryLimitBytes <= 0 || !value.ProfileCleanupSucceeded ||
            !value.JobCleanupSucceeded || !value.AclCleanupSucceeded)
            return Refuse("Csc did not complete successfully with an empty captured output set and complete cleanup.", out error);
        if (!DateTimeOffset.TryParse(value.IssuedUtc, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset issued) ||
            issued > now || now - issued > TimeSpan.FromMinutes(15))
            return Refuse("Attestation issue time is invalid or stale.", out error);
        if (!VerifySignature(value, trustedPublicKeyPem))
            return Refuse("Attestation signature is invalid.", out error);

        result = new(Schema, "VerifiedObservationNotAdmitted", "AcceptedZeroOutputForCapturedRootOnly",
            value.RunId, value.ProjectNodeId, value.GeneratedOutputSetSha256);
        return true;
    }

    /// <summary>Serializes one attestation envelope using the v1 canonical JSON field order.</summary>
    public static byte[] SerializeCanonical(CSharpHlsWindowsCscGeneratorObservationAttestationV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaximumDocumentBytes)
            throw new InvalidDataException("Attestation exceeds its byte bound.");
        return bytes;
    }

    /// <summary>Returns the canonical signature payload for an external signer; this method does not sign.</summary>
    public static byte[] SerializeSigningPayloadCanonical(CSharpHlsWindowsCscGeneratorObservationAttestationV1 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        SignedPayload payload = ToSignedPayload(value);
        return JsonSerializer.SerializeToUtf8Bytes(payload, Json);
    }

    private static bool VerifySignature(CSharpHlsWindowsCscGeneratorObservationAttestationV1 value,
        ReadOnlySpan<byte> publicKeyPem)
    {
        if (value.SignatureBase64 is not { Length: >= 80 and <= 256 }) return false;
        byte[] signature;
        try { signature = Convert.FromBase64String(value.SignatureBase64); }
        catch (FormatException) { return false; }
        if (signature.Length is < 64 or > 80) return false;
        byte[] payloadBytes = SerializeSigningPayloadCanonical(value);
        try
        {
            using ECDsa verifier = ECDsa.Create();
            verifier.ImportFromPem(System.Text.Encoding.UTF8.GetString(publicKeyPem));
            return verifier.KeySize == 256 && verifier.VerifyData(payloadBytes, signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static bool IsCanonicalP256PublicKey(ReadOnlySpan<byte> publicKeyPem)
    {
        try
        {
            using ECDsa key = ECDsa.Create();
            key.ImportFromPem(System.Text.Encoding.UTF8.GetString(publicKeyPem));
            return key.KeySize == 256 && Encoding.UTF8.GetBytes(key.ExportSubjectPublicKeyInfoPem())
                .AsSpan().SequenceEqual(publicKeyPem);
        }
        catch (CryptographicException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static SignedPayload ToSignedPayload(CSharpHlsWindowsCscGeneratorObservationAttestationV1 value) =>
        new(value.Schema, value.KeyId, value.RunId, value.ProjectNodeId,
            value.ProjectCaptureSha256, value.CscInputCaptureSha256, value.AnalyzerCrosswalkSha256,
            value.CscAnalyzerRowsCoverage, value.EvaluatedProjectAnalyzerCoverage, value.DependencyClosureStatus,
            value.DependencyClosureSha256, value.CscImageSha256, value.LaunchProbeImageSha256,
            value.CscArgvSha256, value.CscResponseSha256, value.LaunchObservationSha256,
            value.GeneratedOutputReceiptSha256, value.GeneratedOutputSetSha256,
            value.GeneratedOutputFileCount,
            value.ProbeProcessId, value.CscProcessId, value.CscCreationFileTimeUtc,
            value.LaunchSucceeded, value.ExitCode, value.TimedOut, value.Cancelled,
            value.IsolationReceiptSha256, value.DeclaredReadGrantSetSha256,
            value.DeclaredWriteGrantSetSha256, value.AppliedActiveProcessLimit,
            value.AppliedJobMemoryLimitBytes, value.ProfileCleanupSucceeded,
            value.JobCleanupSucceeded, value.AclCleanupSucceeded, value.IssuedUtc);

    private static bool SameScope(CSharpHlsWindowsCscGeneratorObservationAttestationV1 a,
        CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 e) =>
        a.RunId == e.RunId && a.ProjectNodeId == e.ProjectNodeId &&
        Eq(a.ProjectCaptureSha256, e.ProjectCaptureSha256) && Eq(a.CscInputCaptureSha256, e.CscInputCaptureSha256) &&
        Eq(a.AnalyzerCrosswalkSha256, e.AnalyzerCrosswalkSha256) && Eq(a.DependencyClosureSha256, e.DependencyClosureSha256) &&
        Eq(a.CscImageSha256, e.CscImageSha256) && Eq(a.LaunchProbeImageSha256, e.LaunchProbeImageSha256) &&
        Eq(a.CscArgvSha256, e.CscArgvSha256) && Eq(a.CscResponseSha256, e.CscResponseSha256) &&
        Eq(a.LaunchObservationSha256, e.LaunchObservationSha256) &&
        Eq(a.GeneratedOutputReceiptSha256, e.GeneratedOutputReceiptSha256) &&
        Eq(a.GeneratedOutputSetSha256, e.EmptyGeneratedOutputSetSha256) &&
        Eq(a.IsolationReceiptSha256, e.IsolationReceiptSha256) &&
        Eq(a.DeclaredReadGrantSetSha256, e.DeclaredReadGrantSetSha256) &&
        Eq(a.DeclaredWriteGrantSetSha256, e.DeclaredWriteGrantSetSha256) &&
        a.AppliedActiveProcessLimit == e.AppliedActiveProcessLimit &&
        a.AppliedJobMemoryLimitBytes == e.AppliedJobMemoryLimitBytes;

    private static bool ValidExpected(CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 e) =>
        !string.IsNullOrWhiteSpace(e.RunId) && e.RunId.Length <= 128 &&
        !string.IsNullOrWhiteSpace(e.ProjectNodeId) && e.ProjectNodeId.Length <= 1024 &&
        new[] { e.ProjectCaptureSha256, e.CscInputCaptureSha256, e.AnalyzerCrosswalkSha256,
            e.DependencyClosureSha256, e.CscImageSha256, e.LaunchProbeImageSha256, e.CscArgvSha256,
            e.CscResponseSha256, e.LaunchObservationSha256, e.GeneratedOutputReceiptSha256,
            e.EmptyGeneratedOutputSetSha256, e.IsolationReceiptSha256, e.DeclaredReadGrantSetSha256,
            e.DeclaredWriteGrantSetSha256 }.All(IsSha) && e.AppliedActiveProcessLimit is >= 1 and <= 64 &&
        e.AppliedJobMemoryLimitBytes > 0;

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in element.EnumerateArray()) if (HasDuplicateProperties(item)) return true;
        return false;
    }

    private static bool Refuse(string message, out string error) { error = message; return false; }
    private static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit) && value == value.ToLowerInvariant();
    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);
    private static bool FixedEquals(string a, string b) => IsSha(a) && IsSha(b) &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(a), Convert.FromHexString(b));
    private static bool ValidKeyId(string value) => value.Length is > 0 and <= 128 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':');
}

/// <summary>Closed payload proposed for an externally signed, completed Windows Csc zero-output observation.</summary>
public sealed record CSharpHlsWindowsCscGeneratorObservationAttestationV1(
    string Schema, string KeyId, string RunId, string ProjectNodeId,
    string ProjectCaptureSha256, string CscInputCaptureSha256, string AnalyzerCrosswalkSha256,
    string CscAnalyzerRowsCoverage, string EvaluatedProjectAnalyzerCoverage, string DependencyClosureStatus,
    string DependencyClosureSha256, string CscImageSha256, string LaunchProbeImageSha256,
    string CscArgvSha256, string CscResponseSha256, string LaunchObservationSha256,
    string GeneratedOutputReceiptSha256, string GeneratedOutputSetSha256, int GeneratedOutputFileCount,
    int ProbeProcessId, int CscProcessId, long CscCreationFileTimeUtc,
    bool LaunchSucceeded, int ExitCode, bool TimedOut, bool Cancelled,
    string IsolationReceiptSha256, string DeclaredReadGrantSetSha256,
    string DeclaredWriteGrantSetSha256, int AppliedActiveProcessLimit,
    long AppliedJobMemoryLimitBytes, bool ProfileCleanupSucceeded,
    bool JobCleanupSucceeded, bool AclCleanupSucceeded, string IssuedUtc, string SignatureBase64);

/// <summary>Caller-owned exact pins; values must come from independently frozen inputs and host state.</summary>
public sealed record CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1(
    string RunId, string ProjectNodeId, string ProjectCaptureSha256, string CscInputCaptureSha256,
    string AnalyzerCrosswalkSha256, string DependencyClosureSha256, string CscImageSha256,
    string LaunchProbeImageSha256, string CscArgvSha256, string CscResponseSha256,
    string LaunchObservationSha256, string GeneratedOutputReceiptSha256,
    string EmptyGeneratedOutputSetSha256, string IsolationReceiptSha256,
    string DeclaredReadGrantSetSha256, string DeclaredWriteGrantSetSha256,
    int AppliedActiveProcessLimit, long AppliedJobMemoryLimitBytes);

/// <summary>Structural verification result. A successful result explicitly does not establish admission.</summary>
public sealed record CSharpHlsWindowsCscGeneratorObservationResultV1(
    string Schema, string VerificationStatus, string ZeroOutputScope,
    string RunId, string ProjectNodeId, string GeneratedOutputSetSha256);
