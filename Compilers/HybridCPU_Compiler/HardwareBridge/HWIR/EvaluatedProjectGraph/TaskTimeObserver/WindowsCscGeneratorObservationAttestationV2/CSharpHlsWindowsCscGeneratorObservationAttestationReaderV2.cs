using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareBridge.WindowsCscGeneratorObservationAttestationV1;

namespace HardwareBridge.WindowsCscGeneratorObservationAttestationV2;

/// <summary>Verifies a V2 signed observation without admitting or producing a hardware request.</summary>
public static class CSharpHlsWindowsCscGeneratorObservationAttestationReaderV2
{
    public const string Schema = "circuitweave.windows-csc-generator-observation-attestation/v2";
    public const string EmptyOutputSetSchema = CSharpHlsWindowsCscGeneratorObservationAttestationReaderV1.EmptyOutputSetSchema;
    public static readonly string EmptyOutputSetSha256 = CSharpHlsWindowsCscGeneratorObservationAttestationReaderV1.EmptyOutputSetSha256;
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
        string PreObservationRequestSha256, string ResolvedOwnedSymbolBindingSha256,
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

    /// <summary>Checks canonical bytes, externally supplied scope/key pins, freshness, host outcome and signature.</summary>
    public static bool TryReadAndVerify(ReadOnlySpan<byte> documentBytes,
        CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 expected,
        ReadOnlySpan<byte> trustedPublicKeyPem, string trustedKeyId, string trustedPublicKeySha256,
        DateTimeOffset now, out CSharpHlsWindowsCscGeneratorObservationResultV2? result,
        out string error)
    {
        result = null;
        error = string.Empty;
        if (documentBytes.Length is < 2 or > MaximumDocumentBytes)
            return Refuse("Attestation document is empty or exceeds its byte bound.", out error);
        if (expected is null || expected.InvocationPins is null || !ValidExpected(expected) ||
            trustedPublicKeyPem.Length is < 1 or > MaximumPublicKeyBytes || !IsSha(trustedPublicKeySha256) ||
            !FixedEquals(Sha(trustedPublicKeyPem), trustedPublicKeySha256) || !ValidKeyId(trustedKeyId) ||
            !IsCanonicalP256PublicKey(trustedPublicKeyPem))
            return Refuse("External pins or trusted signer identity are invalid.", out error);

        CSharpHlsWindowsCscGeneratorObservationAttestationV2 value;
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(documentBytes.ToArray(),
                new JsonDocumentOptions { MaxDepth = 8, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            if (HasDuplicateProperties(parsed.RootElement))
                return Refuse("Attestation contains duplicate JSON properties.", out error);
            value = JsonSerializer.Deserialize<CSharpHlsWindowsCscGeneratorObservationAttestationV2>(documentBytes, Json)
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
            value.ProbeProcessId <= 0 || value.CscProcessId <= 0 || value.CscCreationFileTimeUtc <= 0 ||
            value.AppliedActiveProcessLimit is < 1 or > 64 || value.AppliedJobMemoryLimitBytes <= 0 ||
            !value.ProfileCleanupSucceeded || !value.JobCleanupSucceeded || !value.AclCleanupSucceeded)
            return Refuse("Csc did not complete successfully with an empty captured output set and complete cleanup.", out error);
        if (!DateTimeOffset.TryParse(value.IssuedUtc, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset issued) ||
            issued > now || now - issued > TimeSpan.FromMinutes(15))
            return Refuse("Attestation issue time is invalid or stale.", out error);
        if (!VerifySignature(value, trustedPublicKeyPem))
            return Refuse("Attestation signature is invalid.", out error);

        result = new(Schema, "VerifiedObservationNotAdmitted", "AcceptedZeroOutputForPreObservationRequestAndOwnedSymbol",
            value.RunId, value.ProjectNodeId, value.PreObservationRequestSha256,
            value.ResolvedOwnedSymbolBindingSha256, value.GeneratedOutputSetSha256);
        return true;
    }

    /// <summary>Serializes one V2 envelope in canonical property order.</summary>
    public static byte[] SerializeCanonical(CSharpHlsWindowsCscGeneratorObservationAttestationV2 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaximumDocumentBytes) throw new InvalidDataException("Attestation exceeds its byte bound.");
        return bytes;
    }

    /// <summary>Returns the canonical external signature payload. This reader does not sign.</summary>
    public static byte[] SerializeSigningPayloadCanonical(CSharpHlsWindowsCscGeneratorObservationAttestationV2 value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return JsonSerializer.SerializeToUtf8Bytes(ToSignedPayload(value), Json);
    }

    private static bool VerifySignature(CSharpHlsWindowsCscGeneratorObservationAttestationV2 value, ReadOnlySpan<byte> publicKeyPem)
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
            verifier.ImportFromPem(Encoding.UTF8.GetString(publicKeyPem));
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
            key.ImportFromPem(Encoding.UTF8.GetString(publicKeyPem));
            return key.KeySize == 256 && Encoding.UTF8.GetBytes(key.ExportSubjectPublicKeyInfoPem()).AsSpan().SequenceEqual(publicKeyPem);
        }
        catch (CryptographicException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static SignedPayload ToSignedPayload(CSharpHlsWindowsCscGeneratorObservationAttestationV2 value) =>
        new(value.Schema, value.KeyId, value.RunId, value.ProjectNodeId,
            value.PreObservationRequestSha256, value.ResolvedOwnedSymbolBindingSha256,
            value.ProjectCaptureSha256, value.CscInputCaptureSha256, value.AnalyzerCrosswalkSha256,
            value.CscAnalyzerRowsCoverage, value.EvaluatedProjectAnalyzerCoverage, value.DependencyClosureStatus,
            value.DependencyClosureSha256, value.CscImageSha256, value.LaunchProbeImageSha256,
            value.CscArgvSha256, value.CscResponseSha256, value.LaunchObservationSha256,
            value.GeneratedOutputReceiptSha256, value.GeneratedOutputSetSha256,
            value.GeneratedOutputFileCount, value.ProbeProcessId, value.CscProcessId, value.CscCreationFileTimeUtc,
            value.LaunchSucceeded, value.ExitCode, value.TimedOut, value.Cancelled,
            value.IsolationReceiptSha256, value.DeclaredReadGrantSetSha256, value.DeclaredWriteGrantSetSha256,
            value.AppliedActiveProcessLimit, value.AppliedJobMemoryLimitBytes,
            value.ProfileCleanupSucceeded, value.JobCleanupSucceeded, value.AclCleanupSucceeded, value.IssuedUtc);

    private static bool SameScope(CSharpHlsWindowsCscGeneratorObservationAttestationV2 a,
        CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 e)
    {
        CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 p = e.InvocationPins;
        return a.RunId == p.RunId && a.ProjectNodeId == p.ProjectNodeId &&
            Eq(a.PreObservationRequestSha256, e.PreObservationRequestSha256) &&
            Eq(a.ResolvedOwnedSymbolBindingSha256, e.ResolvedOwnedSymbolBindingSha256) &&
            Eq(a.ProjectCaptureSha256, p.ProjectCaptureSha256) && Eq(a.CscInputCaptureSha256, p.CscInputCaptureSha256) &&
            Eq(a.AnalyzerCrosswalkSha256, p.AnalyzerCrosswalkSha256) && Eq(a.DependencyClosureSha256, p.DependencyClosureSha256) &&
            Eq(a.CscImageSha256, p.CscImageSha256) && Eq(a.LaunchProbeImageSha256, p.LaunchProbeImageSha256) &&
            Eq(a.CscArgvSha256, p.CscArgvSha256) && Eq(a.CscResponseSha256, p.CscResponseSha256) &&
            Eq(a.LaunchObservationSha256, p.LaunchObservationSha256) &&
            Eq(a.GeneratedOutputReceiptSha256, p.GeneratedOutputReceiptSha256) &&
            Eq(a.GeneratedOutputSetSha256, p.EmptyGeneratedOutputSetSha256) &&
            Eq(a.IsolationReceiptSha256, p.IsolationReceiptSha256) &&
            Eq(a.DeclaredReadGrantSetSha256, p.DeclaredReadGrantSetSha256) &&
            Eq(a.DeclaredWriteGrantSetSha256, p.DeclaredWriteGrantSetSha256) &&
            a.AppliedActiveProcessLimit == p.AppliedActiveProcessLimit &&
            a.AppliedJobMemoryLimitBytes == p.AppliedJobMemoryLimitBytes;
    }

    private static bool ValidExpected(CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 e)
    {
        CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1? p = e.InvocationPins;
        return IsSha(e.PreObservationRequestSha256) && IsSha(e.ResolvedOwnedSymbolBindingSha256) && p is not null &&
            !string.IsNullOrWhiteSpace(p.RunId) && p.RunId.Length <= 128 &&
            !string.IsNullOrWhiteSpace(p.ProjectNodeId) && p.ProjectNodeId.Length <= 1024 &&
            new[] { p.ProjectCaptureSha256, p.CscInputCaptureSha256, p.AnalyzerCrosswalkSha256,
                p.DependencyClosureSha256, p.CscImageSha256, p.LaunchProbeImageSha256, p.CscArgvSha256,
                p.CscResponseSha256, p.LaunchObservationSha256, p.GeneratedOutputReceiptSha256,
                p.EmptyGeneratedOutputSetSha256, p.IsolationReceiptSha256, p.DeclaredReadGrantSetSha256,
                p.DeclaredWriteGrantSetSha256 }.All(IsSha) && Eq(p.EmptyGeneratedOutputSetSha256, EmptyOutputSetSha256) &&
            p.AppliedActiveProcessLimit is >= 1 and <= 64 && p.AppliedJobMemoryLimitBytes > 0;
    }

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

/// <summary>Closed V2 signed payload preserving all V1 fields and adding request and symbol pins.</summary>
public sealed record CSharpHlsWindowsCscGeneratorObservationAttestationV2(
    string Schema, string KeyId, string RunId, string ProjectNodeId,
    string PreObservationRequestSha256, string ResolvedOwnedSymbolBindingSha256,
    string ProjectCaptureSha256, string CscInputCaptureSha256, string AnalyzerCrosswalkSha256,
    string CscAnalyzerRowsCoverage, string EvaluatedProjectAnalyzerCoverage, string DependencyClosureStatus,
    string DependencyClosureSha256, string CscImageSha256, string LaunchProbeImageSha256,
    string CscArgvSha256, string CscResponseSha256, string LaunchObservationSha256,
    string GeneratedOutputReceiptSha256, string GeneratedOutputSetSha256, int GeneratedOutputFileCount,
    int ProbeProcessId, int CscProcessId, long CscCreationFileTimeUtc,
    bool LaunchSucceeded, int ExitCode, bool TimedOut, bool Cancelled,
    string IsolationReceiptSha256, string DeclaredReadGrantSetSha256, string DeclaredWriteGrantSetSha256,
    int AppliedActiveProcessLimit, long AppliedJobMemoryLimitBytes,
    bool ProfileCleanupSucceeded, bool JobCleanupSucceeded, bool AclCleanupSucceeded,
    string IssuedUtc, string SignatureBase64);

/// <summary>V1 invocation pins plus externally frozen pre-observation and owned-symbol SHA-256 values.</summary>
public sealed record CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2(
    CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 InvocationPins,
    string PreObservationRequestSha256, string ResolvedOwnedSymbolBindingSha256);

/// <summary>Successful verification is still diagnostic and never admits production.</summary>
public sealed record CSharpHlsWindowsCscGeneratorObservationResultV2(
    string Schema, string VerificationStatus, string ZeroOutputScope,
    string RunId, string ProjectNodeId, string PreObservationRequestSha256,
    string ResolvedOwnedSymbolBindingSha256, string GeneratedOutputSetSha256);
