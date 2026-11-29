using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

/// <summary>
/// Maps only Core's bounded SDK project-capture v1/v2 envelope into the existing Core HLS
/// request. It does not evaluate MSBuild or reinterpret raw HardwareBridge Csc captures.
/// </summary>
public static class CoreHlsSdkProjectCaptureAdapterV1
{
    public const string Schema = "circuitweave.csharp-hls-sdk-project-capture/v1";
    public const string SchemaWithGeneratorAttestations = "circuitweave.csharp-hls-sdk-project-capture/v2";
    public const string CapturedStatus = "CapturedSdkEvaluatedCompileItems";
    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16
    };

    private sealed record CaptureFile(string Path, string Sha256, string Base64);
    private sealed record CaptureProjectNode(string ProjectId, string SourceRoot, string AssemblyName,
        string ProjectSha256, string TargetFramework, string Configuration, string CompileItemMode,
        IReadOnlyList<CaptureFile> Sources, IReadOnlyList<CaptureFile> MetadataReferences,
        IReadOnlyList<string> Defines, IReadOnlyList<CaptureProjectNode> ProjectReferences,
        CaptureGeneratorInputs? GeneratorInputs = null,
        IReadOnlyList<CaptureGeneratedSource>? GeneratedSources = null,
        CaptureGeneratorObservation? GeneratorObservation = null,
        CaptureGeneratorAttestation? GeneratorAttestation = null);
    private sealed record CaptureGeneratorInputs(IReadOnlyList<CaptureFile> Analyzers,
        IReadOnlyList<CaptureFile> AdditionalFiles, IReadOnlyList<CaptureFile> AnalyzerConfigs,
        IReadOnlyList<CaptureFile> EmbeddedFiles, IReadOnlyList<CaptureFile>? AnalyzerDependencies = null);
    private sealed record CaptureGeneratedSource(string Path, string HintName, string GeneratorTypeIdentity,
        string AnalyzerPath, string AnalyzerSha256, string Sha256, string InputSnapshotSha256,
        string SandboxRequestSha256, string Evidence, string Execution);
    private sealed record CaptureGeneratorObservation(string InputSnapshotSha256,
        string SandboxRequestSha256, int GeneratedSourceCount, string Evidence, string Execution);
    private sealed record CaptureGeneratorAttestation(string Schema, string KeyId,
        string RequestDocumentSha256, string RequestDigest, string InputSnapshotSha256,
        string ManifestSha256, string HostBudgetAttestationSha256, string IsolationReceiptSha256,
        int GeneratedSourceCount, string HostId, string KernelRelease, string IssuedUtc,
        string SignatureBase64);
    private sealed record CaptureSnapshot(string Coverage, string AssemblyName, string PrimarySourcePath,
        IReadOnlyList<CaptureFile> Sources, IReadOnlyList<CaptureFile> MetadataReferences,
        IReadOnlyList<string> Defines, string SourceRoot, string TargetFramework,
        string? ProjectSha256, string? CompileItemMode,
        IReadOnlyList<CaptureProjectNode>? ProjectReferences = null,
        CaptureGeneratorInputs? GeneratorInputs = null,
        IReadOnlyList<CaptureGeneratedSource>? GeneratedSources = null,
        CaptureGeneratorObservation? GeneratorObservation = null,
        CaptureGeneratorAttestation? GeneratorAttestation = null);
    private sealed record Capture(string SchemaVersion, string Status, string Coverage,
        string TargetFramework, string Configuration, string SdkVersion, string ProjectSha256,
        CaptureSnapshot Snapshot);

    /// <summary>
    /// Requires the external capture SHA supplied by the host. Semantic/root/target/Companion
    /// fields remain explicit caller inputs; project capture supplies only compiler inputs.
    /// </summary>
    public static (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) AdaptAndWrite(
        ReadOnlyMemory<byte> captureBytes, string expectedCaptureSha256,
        CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(semanticContext);
        cancellationToken.ThrowIfCancellationRequested();
        if (captureBytes.IsEmpty || captureBytes.Length > CoreCSharpHlsRequestV2.MaxRequestBytes ||
            !IsSha(expectedCaptureSha256) || !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(captureBytes.Span), Convert.FromHexString(expectedCaptureSha256)))
            throw new InvalidDataException("Core SDK project capture is empty, oversized or differs from its external SHA-256 pin.");

        Capture capture;
        try
        {
            using JsonDocument document = JsonDocument.Parse(captureBytes, new JsonDocumentOptions
            { MaxDepth = 16, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            RejectDuplicateProperties(document.RootElement);
            capture = JsonSerializer.Deserialize<Capture>(captureBytes.Span, StrictJson) ??
                throw new InvalidDataException("Core SDK project capture is missing.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Core SDK project capture JSON does not match its strict versioned schema.", error);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (capture.SchemaVersion is not (Schema or SchemaWithGeneratorAttestations) || capture.Status != CapturedStatus ||
            capture.Coverage != "ProjectEvaluated" || capture.Snapshot is null ||
            capture.Snapshot.Coverage != "ProjectEvaluated" ||
            capture.TargetFramework is not ("net10.0" or "net11.0") ||
            capture.Snapshot.TargetFramework != capture.TargetFramework ||
            capture.Configuration is not ("Debug" or "Release") ||
            string.IsNullOrWhiteSpace(capture.SdkVersion) ||
            semanticContext.Toolchain is null || semanticContext.Toolchain.SdkVersion != capture.SdkVersion ||
            semanticContext.Toolchain.LanguageVersion != "15.0" ||
            !IsSha(capture.ProjectSha256) ||
            capture.Snapshot.ProjectSha256 != capture.ProjectSha256 ||
            capture.Snapshot.CompileItemMode is not ("ExplicitIncludes" or "SdkDefaults") ||
            !PortableAbsolutePath(capture.Snapshot.SourceRoot))
            throw new InvalidDataException("Core SDK project capture status, TFM, configuration, project identity, SDK or snapshot metadata is inconsistent.");
        if (capture.SchemaVersion == Schema &&
            (capture.Snapshot.GeneratorAttestation is not null || CaptureNodesHaveAttestation(capture.Snapshot.ProjectReferences)))
            throw new InvalidDataException("Core SDK project capture v1 cannot carry a generator execution attestation; use capture v2.");

        if (capture.Snapshot.Sources is null || capture.Snapshot.MetadataReferences is null ||
            capture.Snapshot.Defines is null || capture.Snapshot.Defines.Count > 32 ||
            !capture.Snapshot.Defines.SequenceEqual(capture.Snapshot.Defines.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal) ||
            capture.Snapshot.Defines.Distinct(StringComparer.Ordinal).Count() != capture.Snapshot.Defines.Count ||
            (capture.Configuration == "Debug" && !capture.Snapshot.Defines.Contains("DEBUG", StringComparer.Ordinal)) ||
            (capture.Configuration == "Release" && !capture.Snapshot.Defines.Contains("RELEASE", StringComparer.Ordinal)))
            throw new InvalidDataException("Core SDK capture defines are absent, duplicated, unordered or inconsistent with configuration.");
        CoreHlsFileV1[] sources = DecodeFiles(capture.Snapshot.Sources, 2048, 4 * 1024 * 1024,
            16 * 1024 * 1024, requireUtf8: true, cancellationToken);
        CoreHlsFileV1[] references = DecodeFiles(capture.Snapshot.MetadataReferences, 2048, 32 * 1024 * 1024,
            128 * 1024 * 1024, requireUtf8: false, cancellationToken);
        if (references.Any(file => !file.Path.StartsWith("refs/" + capture.TargetFramework + "/", StringComparison.Ordinal) &&
                                   !file.Path.StartsWith("refs/project/", StringComparison.Ordinal) &&
                                   !file.Path.StartsWith("refs/packages/", StringComparison.Ordinal)))
            throw new InvalidDataException("Core SDK capture metadata reference path does not match its target framework or project reference role.");
        CoreHlsProjectNodeInputV1[] projectReferences = (capture.Snapshot.ProjectReferences ?? [])
            .Select(node => DecodeProjectNode(node, capture.Configuration, capture.TargetFramework, 1,
                new HashSet<string>(StringComparer.Ordinal), cancellationToken)).ToArray();
        CoreHlsGeneratorInputsInputV1? generatorInputs = capture.Snapshot.GeneratorInputs is null
            ? null : DecodeGeneratorInputs(capture.Snapshot.GeneratorInputs, cancellationToken);
        CoreHlsGeneratedSourceInputV1[]? generatedSources = capture.Snapshot.GeneratedSources?.Select(ConvertGeneratedSource).ToArray();
        CoreHlsGeneratorObservationInputV1? observation = capture.Snapshot.GeneratorObservation is null
            ? null : ConvertObservation(capture.Snapshot.GeneratorObservation);

        CoreHlsRequestInputV2 requestInput = semanticContext with
        {
            AssemblyName = capture.Snapshot.AssemblyName,
            SourceRoot = capture.Snapshot.SourceRoot,
            PrimarySourcePath = capture.Snapshot.PrimarySourcePath,
            Sources = sources,
            MetadataReferences = references,
            Defines = capture.Snapshot.Defines.ToArray(),
            Configuration = capture.Configuration,
            TargetFramework = capture.TargetFramework,
            Coverage = capture.Coverage,
            ProjectSha256 = capture.ProjectSha256,
            CompileItemMode = capture.Snapshot.CompileItemMode,
            ProjectReferences = capture.Snapshot.ProjectReferences is null ? null : projectReferences,
            GeneratorInputs = generatorInputs,
            GeneratedSources = generatedSources,
            GeneratorObservation = observation,
            GeneratorAttestation = capture.Snapshot.GeneratorAttestation is null ? null : ConvertAttestation(capture.Snapshot.GeneratorAttestation)
        };
        var request = CoreCSharpHlsRequestV2.Write(requestInput, cancellationToken);
        return (request.RequestBytes, request.Sha256, request.Artifact with
        {
            UpstreamCaptureSha256 = expectedCaptureSha256.ToLowerInvariant(),
            CapturedProjectSha256 = capture.ProjectSha256.ToLowerInvariant()
        });
    }

    private static CoreHlsProjectNodeInputV1 DecodeProjectNode(CaptureProjectNode node,
        string configuration, string targetFramework, int depth, HashSet<string> projectIds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null || depth > 6 || string.IsNullOrWhiteSpace(node.ProjectId) ||
            !projectIds.Add(node.ProjectId) || !PortableAbsolutePath(node.SourceRoot) ||
            node.ProjectSha256 is not { Length: 64 } || !node.ProjectSha256.All(Uri.IsHexDigit) ||
            node.Configuration != configuration || node.TargetFramework != targetFramework ||
            node.CompileItemMode is not ("ExplicitIncludes" or "SdkDefaults") ||
            node.ProjectReferences is null || node.Sources is null || node.MetadataReferences is null ||
            node.Defines is null || node.Defines.Count > 32 ||
            !node.Defines.SequenceEqual(node.Defines.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal) ||
            node.Defines.Distinct(StringComparer.Ordinal).Count() != node.Defines.Count)
            throw new InvalidDataException("Core project-reference node identity or capture metadata is inconsistent.");
        CoreHlsFileV1[] sources = DecodeFiles(node.Sources, 2048, 4 * 1024 * 1024,
            16 * 1024 * 1024, true, cancellationToken);
        CoreHlsFileV1[] references = DecodeFiles(node.MetadataReferences, 2048, 32 * 1024 * 1024,
            128 * 1024 * 1024, false, cancellationToken);
        CoreHlsProjectNodeInputV1[] children = node.ProjectReferences.Select(child =>
            DecodeProjectNode(child, configuration, targetFramework, depth + 1, projectIds, cancellationToken)).ToArray();
        return new(node.ProjectId, node.SourceRoot, node.AssemblyName, node.ProjectSha256,
            node.TargetFramework, node.Configuration, node.CompileItemMode, sources, references,
            node.Defines, children,
            node.GeneratorInputs is null ? null : DecodeGeneratorInputs(node.GeneratorInputs, cancellationToken),
            node.GeneratedSources?.Select(ConvertGeneratedSource).ToArray(),
            node.GeneratorObservation is null ? null : ConvertObservation(node.GeneratorObservation),
            node.GeneratorAttestation is null ? null : ConvertAttestation(node.GeneratorAttestation));
    }

    private static CoreHlsGeneratorInputsInputV1 DecodeGeneratorInputs(CaptureGeneratorInputs inputs,
        CancellationToken cancellationToken) => new(
        DecodeOptionalFiles(inputs.Analyzers, 256, 32 * 1024 * 1024, 64 * 1024 * 1024, cancellationToken),
        DecodeOptionalFiles(inputs.AdditionalFiles, 2048, 16 * 1024 * 1024, 16 * 1024 * 1024, cancellationToken),
        DecodeOptionalFiles(inputs.AnalyzerConfigs, 256, 4 * 1024 * 1024, 4 * 1024 * 1024, cancellationToken),
        DecodeOptionalFiles(inputs.EmbeddedFiles, 256, 16 * 1024 * 1024, 16 * 1024 * 1024, cancellationToken),
        inputs.AnalyzerDependencies is null ? null : DecodeOptionalFiles(inputs.AnalyzerDependencies,
            2048, 32 * 1024 * 1024, 64 * 1024 * 1024, cancellationToken));

    private static CoreHlsFileV1[] DecodeOptionalFiles(IReadOnlyList<CaptureFile> rows, int count,
        int perFile, long total, CancellationToken token) => rows.Count == 0 ? [] :
        DecodeFiles(rows, count, perFile, total, false, token);

    private static CoreHlsGeneratedSourceInputV1 ConvertGeneratedSource(CaptureGeneratedSource row) =>
        new(row.Path, row.HintName, row.GeneratorTypeIdentity, row.AnalyzerPath, row.AnalyzerSha256,
            row.Sha256, row.InputSnapshotSha256, row.SandboxRequestSha256, row.Evidence, row.Execution);

    private static CoreHlsGeneratorObservationInputV1 ConvertObservation(CaptureGeneratorObservation row) =>
        new(row.InputSnapshotSha256, row.SandboxRequestSha256, row.GeneratedSourceCount, row.Evidence, row.Execution);

    private static CoreHlsGeneratorAttestationInputV1 ConvertAttestation(CaptureGeneratorAttestation row) =>
        new(row.Schema, row.KeyId, row.RequestDocumentSha256, row.RequestDigest, row.InputSnapshotSha256,
            row.ManifestSha256, row.HostBudgetAttestationSha256, row.IsolationReceiptSha256,
            row.GeneratedSourceCount, row.HostId, row.KernelRelease, row.IssuedUtc, row.SignatureBase64);

    private static bool CaptureNodesHaveAttestation(IReadOnlyList<CaptureProjectNode>? nodes) =>
        nodes?.Any(node => node.GeneratorAttestation is not null || CaptureNodesHaveAttestation(node.ProjectReferences)) == true;

    private static CoreHlsFileV1[] DecodeFiles(IReadOnlyList<CaptureFile> rows, int maxCount,
        int maxFileBytes, long maxTotalBytes, bool requireUtf8, CancellationToken cancellationToken)
    {
        if (rows.Count is < 1 || rows.Count > maxCount)
            throw new InvalidDataException("Core SDK capture file count is outside bounds.");
        var result = new CoreHlsFileV1[rows.Count];
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CaptureFile row = rows[i] ?? throw new InvalidDataException("Core SDK capture contains a null file row.");
            if (string.IsNullOrEmpty(row.Base64) || row.Base64.Length > ((long)maxFileBytes + 2) / 3 * 4 ||
                !IsSha(row.Sha256) || !paths.Add(row.Path))
                throw new InvalidDataException("Core SDK capture file row path, SHA or encoded size is invalid.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(row.Base64); }
            catch (FormatException error) { throw new InvalidDataException("Core SDK capture file row is not valid Base64.", error); }
            if (bytes.Length is < 1 || bytes.Length > maxFileBytes ||
                !StringComparer.Ordinal.Equals(Convert.ToBase64String(bytes), row.Base64) ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(row.Sha256)) ||
                (total += bytes.LongLength) > maxTotalBytes)
                throw new InvalidDataException("Core SDK capture file bytes differ from row SHA or exceed limits.");
            if (requireUtf8)
            {
                if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf)
                    throw new InvalidDataException("Core SDK capture source must be BOM-free UTF-8.");
                try { _ = new System.Text.UTF8Encoding(false, true).GetString(bytes); }
                catch (System.Text.DecoderFallbackException error)
                { throw new InvalidDataException("Core SDK capture source is not strict UTF-8.", error); }
            }
            result[i] = new(row.Path, bytes);
        }
        return result;
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Duplicate property in Core SDK project capture.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in element.EnumerateArray()) RejectDuplicateProperties(item);
    }

    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool PortableAbsolutePath(string value)
    {
        bool drive = value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/';
        bool unc = value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal);
        bool posix = value.StartsWith('/');
        return (drive || unc || posix) && !value.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part is "." or "..");
    }
}
