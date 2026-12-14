using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

public sealed record CoreHlsStateResultV1(string RootId, string StateParameter, string OutputPort);
public sealed record CoreHlsTransitionV1(string ModuleName, string SemanticId, string ClockPort,
    string ResetPort, string ResetBits, string EnablePort, IReadOnlyList<CoreHlsStateResultV1> Results);
public sealed record CoreHlsTransitionRequestV1(CoreHlsCaptureRunV1 Run, byte[] RequestBytes,
    string RequestSha256, string ScalarRequestSha256);

/// <summary>
/// Maps only Core's bounded SDK project-capture v1-v11 envelope into the existing Core HLS
/// request. It does not evaluate MSBuild or reinterpret raw HardwareBridge Csc captures.
/// </summary>
public static class CoreHlsSdkProjectCaptureAdapterV1
{
    public const string TransitionSchema = "circuitweave.csharp-hls-transition-request/v1";
    public const string Schema = "circuitweave.csharp-hls-sdk-project-capture/v1";
    public const string SchemaWithGeneratorAttestations = "circuitweave.csharp-hls-sdk-project-capture/v2";
    public const string SchemaWithCompilerProfile = "circuitweave.csharp-hls-sdk-project-capture/v3";
    public const string SchemaWithExplicitGraphRoot = "circuitweave.csharp-hls-sdk-project-capture/v4";
    public const string SchemaWithPinnedRoslynBuildProperty = "circuitweave.csharp-hls-sdk-project-capture/v5";
    public const string SchemaWithProjectLanguageVersion = "circuitweave.csharp-hls-sdk-project-capture/v6";
    public const string SchemaWithProjectOutputType = "circuitweave.csharp-hls-sdk-project-capture/v7";
    public const string SchemaWithNuGetBuildEffects = "circuitweave.csharp-hls-sdk-project-capture/v8";
    public const string SchemaWithProjectEdgeMetadata = "circuitweave.csharp-hls-sdk-project-capture/v9";
    public const string SchemaWithFrameworkReferenceProfile = "circuitweave.csharp-hls-sdk-project-capture/v10";
    public const string SchemaWithIncomingGlobalProperties = "circuitweave.csharp-hls-sdk-project-capture/v11";
    public const string CapturedStatus = "CapturedSdkEvaluatedCompileItems";
    private const int MaxBuildImportRows = 128;
    private const int MaxBuildImportBytes = 4 * 1024;
    private const string ApprovedBuildPropsSha256 = "71571d1d9e049febfd0d7b025984b566bc6b19ab13b4a86fbf4850279f221fa9";
    private const string ApprovedBuildTargetsSha256 = "f04194038e80d29464b02ae9eacae1ef1cfc80ca5a0f713de1f62b4debca0309";
    private const string ApprovedSdkRoslynHostTargetsSha256 = "dfcb7a2a9d2411eb5c8091133c1e2fd555a1e6c880ea0650332afef500b2e8b2";
    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16
    };

    /// <summary>
    /// Adapts one pinned project capture into Core's versioned semantic request and exposes
    /// the immutable compiler-input snapshot for additional component requests.
    /// </summary>
    public static CoreHlsSnapshotBindingV1 AdaptAndPin(
        ReadOnlyMemory<byte> captureBytes, string expectedCaptureSha256,
        CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken = default)
    {
        var adapted = AdaptAndWrite(captureBytes, expectedCaptureSha256, semanticContext, cancellationToken);
        CoreHlsCompilationSnapshotV1 snapshot = CoreHlsCompilationSnapshotV1.Pin(
            adapted.RequestBytes, adapted.Sha256, adapted.Artifact);
        return new(adapted.RequestBytes, adapted.Sha256, adapted.Artifact, snapshot);
    }

    /// <summary>Wraps a pinned request without reserializing the captured project or altering its scalar contract.</summary>
    public static CoreHlsTransitionRequestV1 WithTransition(this CoreHlsCompilationRequestV1 request,
        CoreHlsTransitionV1 transition)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(transition);
        if (request.RequestBytes is not { Length: > 0 and <= CoreCSharpHlsRequestV2.MaxRequestBytes } ||
            request.Run is null || request.Artifact is null || request.Artifact.RequestSha256 != request.RequestSha256 ||
            request.Artifact.UpstreamCaptureSha256 != request.Run.CaptureSha256 ||
            transition.Results is not { Count: >= 1 and <= 16 })
            throw new InvalidDataException("A bound capture request and 1–16 result equations are required.");
        byte[] scalar = request.RequestBytes.ToArray();
        if (Convert.ToHexStringLower(SHA256.HashData(scalar)) != request.RequestSha256)
            throw new InvalidDataException("The original scalar request changed.");
        transition = transition with { Results = Array.AsReadOnly(transition.Results.ToArray()) };
        using var doc = JsonDocument.Parse(scalar, new JsonDocumentOptions { MaxDepth = 16 });
        var root = doc.RootElement;
        if (root.GetProperty("captureSha256").GetString() != request.Run.CaptureSha256 ||
            root.GetProperty("profileId").GetString() != CoreCSharpHlsRequestV2.Profile)
            throw new InvalidDataException("Missing capture pin or scalar profile.");
        using var companion = JsonDocument.Parse(root.GetProperty("companion").GetProperty("base64").GetBytesFromBase64(),
            new JsonDocumentOptions { MaxDepth = 16 });
        var roots = companion.RootElement.GetProperty("roots").EnumerateArray()
            .ToDictionary(r => r.GetProperty("rootId").GetString()!, StringComparer.Ordinal);
        var selected = root.GetProperty("root");
        var intent = root.GetProperty("intent");
        static bool Name(string? value) => value is { Length: > 0 and <= 128 } &&
            (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        var names = new HashSet<string>(StringComparer.Ordinal);
        bool Reserve(string name) => Name(name) && names.Add(name);
        if (!Name(transition.ModuleName) || transition.SemanticId is not { Length: > 0 and <= 128 } ||
            transition.SemanticId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) ||
            !Reserve(transition.ClockPort) || !Reserve(transition.ResetPort) || !Reserve(transition.EnablePort) ||
            transition.ResetBits is not { Length: > 0 and <= 64 } || transition.ResetBits.Any(c => c is not ('0' or '1')))
            throw new InvalidDataException("Invalid transition identity, controls or reset vector.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string? assembly = null;
        foreach (var row in transition.Results)
        {
            if (row is null || !Reserve(row.StateParameter) || !Reserve(row.OutputPort) ||
                string.IsNullOrWhiteSpace(row.RootId) || !ids.Add(row.RootId) || !roots.TryGetValue(row.RootId, out var r) ||
                r.GetProperty("resultWidth").GetInt32() != transition.ResetBits.Length ||
                r.GetProperty("latencyCycles").GetInt32() != 0 || r.GetProperty("initiationInterval").GetInt32() != 1 ||
                r.GetProperty("overflow").GetString() != "wrap" ||
                !JsonElement.DeepEquals(r.GetProperty("parameterTypes"), selected.GetProperty("parameterTypes")))
                throw new InvalidDataException("Missing, repeated or incompatible transition equation.");
            assembly ??= r.GetProperty("assemblyName").GetString();
            if (assembly != r.GetProperty("assemblyName").GetString() || ids.Count == 1 &&
                (new[] { "metadataType", "member", "genericArity", "returnType" }.Any(k =>
                    !JsonElement.DeepEquals(r.GetProperty(k), selected.GetProperty(k))) ||
                 new[] { "moduleName", "semanticId", "resultWidth", "signedness" }.Any(k =>
                    !JsonElement.DeepEquals(r.GetProperty(k), intent.GetProperty(k)))))
                throw new InvalidDataException("Transition must start at the selected root and stay in one assembly.");
        }
        byte[] contract = JsonSerializer.SerializeToUtf8Bytes(transition, StrictJson);
        if (contract.Length > 16384 || scalar.Length + contract.Length + 256 > CoreCSharpHlsRequestV2.MaxRequestBytes)
            throw new InvalidDataException("Transition request exceeds its byte budget.");
        using var stream = new MemoryStream(scalar.Length + contract.Length + 256);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("schemaVersion", TransitionSchema);
            writer.WritePropertyName("transition");
            writer.WriteRawValue(contract, skipInputValidation: true);
            writer.WriteString("requestSha256", request.RequestSha256);
            writer.WritePropertyName("request");
            writer.WriteRawValue(scalar, skipInputValidation: true);
            writer.WriteEndObject();
        }
        byte[] bytes = stream.ToArray();
        return new(request.Run, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)), request.RequestSha256);
    }

    private sealed record CaptureFile(string Path, string Sha256, string Base64);
    private sealed record CaptureProjectNode(string ProjectId, string SourceRoot, string AssemblyName,
        string ProjectSha256, string TargetFramework, string Configuration, string CompileItemMode,
        IReadOnlyList<CaptureFile> Sources, IReadOnlyList<CaptureFile> MetadataReferences,
        IReadOnlyList<string> Defines, IReadOnlyList<CaptureProjectNode> ProjectReferences,
        CaptureGeneratorInputs? GeneratorInputs = null,
        IReadOnlyList<CaptureGeneratedSource>? GeneratedSources = null,
        CaptureGeneratorObservation? GeneratorObservation = null,
        CaptureGeneratorAttestation? GeneratorAttestation = null,
        string? NullableMode = null, string? ImplicitUsingsMode = null,
        string? LanguageVersion = null, string? OutputType = null,
        IReadOnlyList<string>? GlobalPropertiesToRemove = null,
        CoreHlsFrameworkReferenceProfileInputV1? FrameworkReferenceProfile = null,
        IReadOnlyList<CoreHlsProjectGlobalPropertyInputV1>? GlobalPropertiesToAdd = null);
    private sealed record CaptureGeneratorInputs(IReadOnlyList<CaptureFile> Analyzers,
        IReadOnlyList<CaptureFile> AdditionalFiles, IReadOnlyList<CaptureFile> AnalyzerConfigs,
        IReadOnlyList<CaptureFile> EmbeddedFiles, IReadOnlyList<CaptureFile>? AnalyzerDependencies = null,
        CoreHlsNuGetBuildEffectProfileInputV1? NuGetBuildEffects = null);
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
    private sealed record CaptureBuildImport(string ProjectSha256, string Path, string Sha256, string Base64);
    private sealed record CaptureSnapshot(string Coverage, string AssemblyName, string PrimarySourcePath,
        IReadOnlyList<CaptureFile> Sources, IReadOnlyList<CaptureFile> MetadataReferences,
        IReadOnlyList<string> Defines, string SourceRoot, string TargetFramework,
        string? ProjectSha256, string? CompileItemMode,
        IReadOnlyList<CaptureProjectNode>? ProjectReferences = null,
        CaptureGeneratorInputs? GeneratorInputs = null,
        IReadOnlyList<CaptureGeneratedSource>? GeneratedSources = null,
        CaptureGeneratorObservation? GeneratorObservation = null,
        CaptureGeneratorAttestation? GeneratorAttestation = null,
        string? NullableMode = null, string? ImplicitUsingsMode = null,
        string? LanguageVersion = null, string? OutputType = null);
    private sealed record Capture(string SchemaVersion, string Status, string Coverage,
        string TargetFramework, string Configuration, string SdkVersion, string ProjectSha256,
        CaptureSnapshot Snapshot, IReadOnlyList<CaptureBuildImport>? BuildImports = null,
        string? GraphRoot = null, bool? UseSdkRoslynForCompanion = null);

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
            !IsSha(expectedCaptureSha256))
            throw new InvalidDataException("Invalid capture size or SHA-256 pin.");
        captureBytes = captureBytes.ToArray();
        if (!CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(captureBytes.Span), Convert.FromHexString(expectedCaptureSha256)))
            throw new InvalidDataException("Core SDK project capture is empty, oversized or differs from its external SHA-256 pin.");

        Capture capture;
        bool containsFrameworkReferenceProfile;
        bool containsIncomingGlobalProperties;
        try
        {
            using JsonDocument document = JsonDocument.Parse(captureBytes, new JsonDocumentOptions
            { MaxDepth = 16, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            RejectDuplicateProperties(document.RootElement);
            containsFrameworkReferenceProfile = ContainsProperty(document.RootElement, "frameworkReferenceProfile");
            containsIncomingGlobalProperties = ContainsProperty(document.RootElement, "globalPropertiesToAdd");
            capture = JsonSerializer.Deserialize<Capture>(captureBytes.Span, StrictJson) ??
                throw new InvalidDataException("Core SDK project capture is missing.");
            if (capture.SchemaVersion is SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties)
                ValidateFrameworkReferencePropertyPlacement(document.RootElement.GetProperty("snapshot"), required: true);
            if (capture.SchemaVersion == SchemaWithIncomingGlobalProperties)
                ValidateIncomingGlobalPropertiesPlacement(document.RootElement.GetProperty("snapshot"), required: true);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Core SDK project capture JSON does not match its strict versioned schema.", error);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (capture.SchemaVersion is not (Schema or SchemaWithGeneratorAttestations or SchemaWithCompilerProfile or SchemaWithExplicitGraphRoot or SchemaWithPinnedRoslynBuildProperty or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties) || capture.Status != CapturedStatus ||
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
        bool frameworkReferenceSchema = capture.SchemaVersion is SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties;
        if (containsFrameworkReferenceProfile && !frameworkReferenceSchema)
            throw new InvalidDataException("frameworkReferenceProfile is accepted only in Core SDK project capture v10/v11.");
        bool incomingGlobalPropertiesSchema = capture.SchemaVersion == SchemaWithIncomingGlobalProperties;
        if (containsIncomingGlobalProperties && !incomingGlobalPropertiesSchema)
            throw new InvalidDataException("globalPropertiesToAdd is accepted only in Core SDK project capture v11.");
        bool requireCompilerProfile = capture.SchemaVersion is SchemaWithCompilerProfile or SchemaWithExplicitGraphRoot or SchemaWithPinnedRoslynBuildProperty or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties;
        if (requireCompilerProfile)
            ValidateCompilerProfile(capture.Snapshot.NullableMode, capture.Snapshot.ImplicitUsingsMode);
        else if (capture.Snapshot.NullableMode is not null || capture.Snapshot.ImplicitUsingsMode is not null)
            throw new InvalidDataException("Core SDK project capture v1/v2 cannot carry v3 compiler profile fields.");
        ValidateBuildImportClosure(capture);
        ValidateGraphRoot(capture);
        ValidatePinnedRoslynBuildProperty(capture);
        bool requireNuGetBuildEffects = capture.SchemaVersion is SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties;
        bool hasNuGetBuildEffects = HasNuGetBuildEffects(capture.Snapshot.GeneratorInputs) ||
            HasNodeNuGetBuildEffects(capture.Snapshot.ProjectReferences);
        if (capture.SchemaVersion is SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties && !hasNuGetBuildEffects)
            throw new InvalidDataException("Core SDK project capture v9 requires the v8 NuGet build-effect profile.");
        if (hasNuGetBuildEffects && !requireNuGetBuildEffects)
            throw new InvalidDataException("Core SDK project capture v1-v7 cannot carry nuGetBuildEffects.");
        ValidateNuGetBuildEffects(capture.Snapshot.GeneratorInputs, requireNuGetBuildEffects);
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
        bool requireProjectLanguageVersion = capture.SchemaVersion is SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties;
        ValidateProjectLanguageVersion(capture.Snapshot.LanguageVersion, requireProjectLanguageVersion, "root");
        bool requireProjectOutputType = capture.SchemaVersion is SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties;
        ValidateProjectOutputType(capture.Snapshot.OutputType, requireProjectOutputType, "root");
        CoreHlsProjectNodeInputV1[] projectReferences = (capture.Snapshot.ProjectReferences ?? [])
            .Select(node => DecodeProjectNode(node, capture.Configuration, capture.TargetFramework, 1, requireCompilerProfile, requireProjectLanguageVersion, requireProjectOutputType, requireNuGetBuildEffects, capture.SchemaVersion is SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties, frameworkReferenceSchema, incomingGlobalPropertiesSchema,
                new HashSet<string>(StringComparer.Ordinal), cancellationToken)).ToArray();
        if (capture.SchemaVersion is SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties)
            ValidateProjectEdgeMetadata(capture.Snapshot.ProjectReferences ?? [], required: true);
        if (frameworkReferenceSchema) ValidateFrameworkReferenceProfiles(capture.Snapshot.ProjectReferences ?? [], required: true);
        CoreHlsGeneratorInputsInputV1? generatorInputs = capture.Snapshot.GeneratorInputs is null
            ? null : DecodeGeneratorInputs(capture.Snapshot.GeneratorInputs, requireNuGetBuildEffects, cancellationToken);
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
            GeneratorAttestation = capture.Snapshot.GeneratorAttestation is null ? null : ConvertAttestation(capture.Snapshot.GeneratorAttestation),
            NullableMode = capture.Snapshot.NullableMode,
            ImplicitUsingsMode = capture.Snapshot.ImplicitUsingsMode,
            LanguageVersion = capture.Snapshot.LanguageVersion,
            OutputType = capture.Snapshot.OutputType,
            CaptureSha256 = expectedCaptureSha256.ToLowerInvariant()
        };
        var request = CoreCSharpHlsRequestV2.Write(requestInput, cancellationToken);
        return (request.RequestBytes, request.Sha256, request.Artifact with
        {
            UpstreamCaptureSha256 = expectedCaptureSha256.ToLowerInvariant(),
            CapturedProjectSha256 = capture.ProjectSha256.ToLowerInvariant()
        });
    }

    private static CoreHlsProjectNodeInputV1 DecodeProjectNode(CaptureProjectNode node,
        string configuration, string targetFramework, int depth, bool requireCompilerProfile,
        bool requireProjectLanguageVersion, bool requireProjectOutputType, bool requireNuGetBuildEffects,
        bool allowProjectEdgeMetadata, bool allowFrameworkReferenceProfile, bool allowIncomingGlobalProperties,
        HashSet<string> projectIds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null || depth > 6 || string.IsNullOrWhiteSpace(node.ProjectId) ||
            !projectIds.Add(node.ProjectId) || !PortableAbsolutePath(node.SourceRoot) ||
            node.ProjectSha256 is not { Length: 64 } || !node.ProjectSha256.All(Uri.IsHexDigit) ||
            node.Configuration != configuration ||
            (allowProjectEdgeMetadata
                ? node.TargetFramework is not ("net10.0" or "net11.0" or "netstandard2.0")
                : node.TargetFramework != targetFramework) ||
            node.CompileItemMode is not ("ExplicitIncludes" or "SdkDefaults") ||
            node.ProjectReferences is null || node.Sources is null || node.MetadataReferences is null ||
            node.Defines is null || node.Defines.Count > 32 ||
            !node.Defines.SequenceEqual(node.Defines.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal) ||
            node.Defines.Distinct(StringComparer.Ordinal).Count() != node.Defines.Count)
            throw new InvalidDataException("Core project-reference node identity or capture metadata is inconsistent.");
        if (requireCompilerProfile)
            ValidateCompilerProfile(node.NullableMode, node.ImplicitUsingsMode);
        else if (node.NullableMode is not null || node.ImplicitUsingsMode is not null)
            throw new InvalidDataException("Core SDK project capture v1/v2 cannot carry v3 project-node compiler profile fields.");
        ValidateProjectLanguageVersion(node.LanguageVersion, requireProjectLanguageVersion, "project-reference node");
        ValidateProjectOutputType(node.OutputType, requireProjectOutputType, "project-reference node");
        ValidateNuGetBuildEffects(node.GeneratorInputs, requireNuGetBuildEffects);
        CoreHlsFileV1[] sources = DecodeFiles(node.Sources, 2048, 4 * 1024 * 1024,
            16 * 1024 * 1024, true, cancellationToken);
        CoreHlsFileV1[] references = DecodeFiles(node.MetadataReferences, 2048, 32 * 1024 * 1024,
            128 * 1024 * 1024, false, cancellationToken);
        if (references.Any(file => !file.Path.StartsWith("refs/" + node.TargetFramework + "/", StringComparison.Ordinal) &&
                !file.Path.StartsWith("refs/project/", StringComparison.Ordinal) &&
                !file.Path.StartsWith("refs/packages/", StringComparison.Ordinal)))
            throw new InvalidDataException("Core project-reference metadata path does not match its own target framework or project/package role.");
        if (allowProjectEdgeMetadata) ValidateProjectEdgeProperties(node.GlobalPropertiesToRemove, required: true);
        else if (node.GlobalPropertiesToRemove is not null)
            throw new InvalidDataException("Project edge metadata fields require capture v9.");
        ValidateProjectGlobalPropertiesToAdd(node.GlobalPropertiesToAdd, required: allowIncomingGlobalProperties);
        CoreHlsFrameworkReferenceProfileInputV1? frameworkProfile = null;
        if (allowFrameworkReferenceProfile)
        {
            if (node.TargetFramework == "netstandard2.0")
            {
                ValidateFrameworkReferenceProfile(node.FrameworkReferenceProfile, references);
                frameworkProfile = node.FrameworkReferenceProfile;
            }
            else if (node.FrameworkReferenceProfile is not null)
                throw new InvalidDataException("frameworkReferenceProfile is only valid on netstandard2.0 nodes.");
        }
        else if (node.FrameworkReferenceProfile is not null)
            throw new InvalidDataException("frameworkReferenceProfile requires capture v10.");
        CoreHlsProjectNodeInputV1[] children = node.ProjectReferences.Select(child =>
            DecodeProjectNode(child, configuration, allowProjectEdgeMetadata ? node.TargetFramework : targetFramework,
                depth + 1, requireCompilerProfile, requireProjectLanguageVersion, requireProjectOutputType, requireNuGetBuildEffects,
                allowProjectEdgeMetadata, allowFrameworkReferenceProfile, allowIncomingGlobalProperties,
                projectIds, cancellationToken)).ToArray();
        return new(node.ProjectId, node.SourceRoot, node.AssemblyName, node.ProjectSha256,
            node.TargetFramework, node.Configuration, node.CompileItemMode, sources, references,
            node.Defines, children,
            node.GeneratorInputs is null ? null : DecodeGeneratorInputs(node.GeneratorInputs, requireNuGetBuildEffects, cancellationToken),
            node.GeneratedSources?.Select(ConvertGeneratedSource).ToArray(),
            node.GeneratorObservation is null ? null : ConvertObservation(node.GeneratorObservation),
            node.GeneratorAttestation is null ? null : ConvertAttestation(node.GeneratorAttestation),
            node.NullableMode, node.ImplicitUsingsMode, node.LanguageVersion, node.OutputType,
            allowProjectEdgeMetadata ? node.GlobalPropertiesToRemove!.ToArray() : null, frameworkProfile,
            allowIncomingGlobalProperties ? node.GlobalPropertiesToAdd!.Select(property =>
                new CoreHlsProjectGlobalPropertyInputV1(property.Name, property.Value)).ToArray() : null);
    }

    private static void ValidateProjectLanguageVersion(string? languageVersion, bool required, string owner)
    {
        if (required ? languageVersion is not ("13.0" or "15.0") : languageVersion is not null)
            throw new InvalidDataException(required
                ? $"Core SDK capture v6 {owner} requires languageVersion 13.0 or 15.0."
                : "Core SDK project capture v1-v5 cannot carry languageVersion fields.");
    }

    private static void ValidateProjectOutputType(string? outputType, bool required, string owner)
    {
        if (required ? outputType is not ("Library" or "Exe") : outputType is not null)
            throw new InvalidDataException(required
                ? $"Core SDK capture v7 {owner} requires outputType Library or Exe."
                : "Core SDK project capture v1-v6 cannot carry outputType fields.");
    }

    private static void ValidateProjectEdgeMetadata(IReadOnlyList<CaptureProjectNode> nodes, bool required)
    {
        foreach (CaptureProjectNode node in nodes)
        {
            ValidateProjectEdgeProperties(node.GlobalPropertiesToRemove, required);
            ValidateProjectEdgeMetadata(node.ProjectReferences, required);
        }
    }

    private static void ValidateProjectEdgeProperties(IReadOnlyList<string>? names, bool required)
    {
        if (names is null)
        {
            if (required) throw new InvalidDataException("Core SDK project capture v9 requires globalPropertiesToRemove on every project node.");
            return;
        }
        if (names.Count > 32 || !names.SequenceEqual(names.OrderBy(name => name, StringComparer.Ordinal), StringComparer.Ordinal) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Count ||
            names.Any(name => string.IsNullOrEmpty(name) || name.Length > 128 ||
                !(name[0] == '_' || char.IsAsciiLetter(name[0])) ||
                name.Skip(1).Any(character => character != '_' && !char.IsAsciiLetterOrDigit(character))))
            throw new InvalidDataException("globalPropertiesToRemove must contain at most 32 ordinal-sorted unique ASCII property identifiers.");
    }

    private static void ValidateFrameworkReferenceProfiles(IReadOnlyList<CaptureProjectNode> nodes, bool required)
    {
        foreach (CaptureProjectNode node in nodes)
        {
            if (node.TargetFramework == "netstandard2.0")
            {
                if (required && node.FrameworkReferenceProfile is null)
                    throw new InvalidDataException("Core SDK project capture v10 requires frameworkReferenceProfile on every netstandard2.0 node.");
            }
            else if (node.FrameworkReferenceProfile is not null)
                throw new InvalidDataException("frameworkReferenceProfile is forbidden unless node targetFramework is netstandard2.0.");
            ValidateFrameworkReferenceProfiles(node.ProjectReferences, required);
        }
    }

    private static void ValidateFrameworkReferenceProfile(CoreHlsFrameworkReferenceProfileInputV1? profile,
        IReadOnlyList<CoreHlsFileV1> references)
    {
        if (profile is null || profile.Schema != "circuitweave.csharp-hls-framework-reference-profile/v1" ||
            profile.FrameworkIdentifier != ".NETStandard" || profile.PackageId != "NETStandard.Library" ||
            profile.PackageVersion != "2.0.3" || profile.PackageArchiveSha256 != "3eb87644f79bcffb3c0331dbdac3c7837265f2cdf58a7bfd93e431776f77c9ba" ||
            profile.PackageArchiveSha512 != "e78f0cea69c14895b1b089644077dbce8631a626055d96522f4d29e061d8bfc3e48aa1419e74faf265b998612c03f721f5f0cef4690f824150a5689764dee601" ||
            profile.PackageContentHash != "st47PosZSHrjECdjeIzZQbzivYBJFv6P2nv4cj2ypdI204DO+vZ7l5raGMiX4eXMJ53RfOIg+/s4DHVZ54Nu2A==" ||
            !IsSha(profile.AssetsSha256) || profile.TargetsSha256 != "7a23f0ce3bed999c432e9f786855795dfba6533b4fb33bdaf387f32215f2060d" ||
            !IsSha(profile.ReferenceClosureSha256) || profile.ReferenceCount != 113 || profile.ReferenceBytes != 3803656 ||
            references.Count != profile.ReferenceCount || references.Sum(file => (long)file.Bytes.Length) != profile.ReferenceBytes ||
            !StringComparer.Ordinal.Equals(profile.ReferenceClosureSha256, FrameworkReferenceClosureSha256(references)))
            throw new InvalidDataException("netstandard2.0 frameworkReferenceProfile is malformed or does not match its pinned reference closure.");
    }

    private static string FrameworkReferenceClosureSha256(IReadOnlyList<CoreHlsFileV1> references)
    {
        var builder = new System.Text.StringBuilder("CircuitWeave/csharp-hls-framework-reference-closure/v1\n");
        foreach (CoreHlsFileV1 file in references.OrderBy(file => file.Path, StringComparer.Ordinal))
        {
            if (!file.Path.StartsWith("refs/netstandard2.0/", StringComparison.Ordinal))
                throw new InvalidDataException("Framework reference closure contains a path outside refs/netstandard2.0/.");
            builder.Append(file.Path).Append('\n')
                .Append(Convert.ToHexString(SHA256.HashData(file.Bytes.Span)).ToLowerInvariant()).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static bool ContainsProperty(JsonElement element, string name) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(property => property.NameEquals(name) || ContainsProperty(property.Value, name)),
        JsonValueKind.Array => element.EnumerateArray().Any(item => ContainsProperty(item, name)),
        _ => false
    };

    private static void ValidateFrameworkReferencePropertyPlacement(JsonElement snapshot, bool required)
    {
        if (snapshot.TryGetProperty("frameworkReferenceProfile", out _))
            throw new InvalidDataException("frameworkReferenceProfile belongs only on a netstandard2.0 project node.");
        if (!snapshot.TryGetProperty("projectReferences", out JsonElement nodes)) return;
        ValidateNode(nodes);

        void ValidateNode(JsonElement rows)
        {
            if (rows.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Project graph nodes must be an array.");
            foreach (JsonElement node in rows.EnumerateArray())
            {
                bool isStandard = node.TryGetProperty("targetFramework", out JsonElement tfm) && tfm.GetString() == "netstandard2.0";
                bool hasProfile = node.TryGetProperty("frameworkReferenceProfile", out _);
                if (isStandard ? required && !hasProfile : hasProfile)
                    throw new InvalidDataException(isStandard
                        ? "Core SDK project capture v10 requires frameworkReferenceProfile on every netstandard2.0 node."
                        : "frameworkReferenceProfile is forbidden unless node targetFramework is netstandard2.0.");
                if (hasProfile && node.GetProperty("frameworkReferenceProfile").ValueKind == JsonValueKind.Null)
                    throw new InvalidDataException("frameworkReferenceProfile must be an object, not null.");
                if (node.TryGetProperty("projectReferences", out JsonElement children)) ValidateNode(children);
            }
        }
    }

    private static void ValidateIncomingGlobalPropertiesPlacement(JsonElement snapshot, bool required)
    {
        if (snapshot.TryGetProperty("globalPropertiesToAdd", out _))
            throw new InvalidDataException("globalPropertiesToAdd belongs only on a ProjectReference node.");
        if (!snapshot.TryGetProperty("projectReferences", out JsonElement nodes) ||
            nodes.ValueKind != JsonValueKind.Array || required && nodes.GetArrayLength() == 0)
        {
            if (required)
                throw new InvalidDataException("Core SDK project capture v11 requires ProjectReference nodes with globalPropertiesToAdd.");
            return;
        }
        ValidateNode(nodes);

        void ValidateNode(JsonElement rows)
        {
            if (rows.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Project graph nodes must be an array.");
            foreach (JsonElement node in rows.EnumerateArray())
            {
                if (!node.TryGetProperty("globalPropertiesToAdd", out JsonElement properties) ||
                    properties.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Core SDK project capture v11 requires an array-valued globalPropertiesToAdd on every project node.");
                if (node.TryGetProperty("projectReferences", out JsonElement children)) ValidateNode(children);
            }
        }
    }

    private static void ValidateProjectGlobalPropertiesToAdd(
        IReadOnlyList<CoreHlsProjectGlobalPropertyInputV1>? properties, bool required)
    {
        if (properties is null)
        {
            if (required)
                throw new InvalidDataException("Core SDK project capture v11 requires globalPropertiesToAdd on every project node.");
            return;
        }
        if (!required)
            throw new InvalidDataException("globalPropertiesToAdd is accepted only in Core SDK project capture v11.");
        if (properties.Count > 8 ||
            !properties.SequenceEqual(properties.OrderBy(property => property?.Name, StringComparer.Ordinal),
                EqualityComparer<CoreHlsProjectGlobalPropertyInputV1>.Default) ||
            properties.Select(property => property?.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != properties.Count ||
            properties.Any(property => property is null || !SupportedProjectGlobalProperty(property.Name, property.Value)))
            throw new InvalidDataException("globalPropertiesToAdd must be ordinal-sorted, unique and inside the typed v1 allowlist.");
    }

    private static bool SupportedProjectGlobalProperty(string? name, string? value)
    {
        if (name is null || value is null || value.Length > 512 || value.Any(char.IsControl)) return false;
        return name switch
        {
            "LangVersion" => value is "13.0" or "15.0",
            "Nullable" or "ImplicitUsings" => value is "disable" or "enable",
            "OutputType" => value is "Library" or "Exe",
            _ => false
        };
    }

    private static bool HasNuGetBuildEffects(CaptureGeneratorInputs? inputs) => inputs?.NuGetBuildEffects is not null;

    private static bool HasNodeNuGetBuildEffects(IReadOnlyList<CaptureProjectNode>? nodes) =>
        nodes?.Any(node => HasNuGetBuildEffects(node.GeneratorInputs) ||
            HasNodeNuGetBuildEffects(node.ProjectReferences)) == true;

    private static void ValidateNuGetBuildEffects(CaptureGeneratorInputs? inputs, bool allowNuGetBuildEffects)
    {
        if (inputs?.NuGetBuildEffects is null) return;
        if (!allowNuGetBuildEffects)
            throw new InvalidDataException("Core SDK project capture v1-v7 cannot carry nuGetBuildEffects.");
        CoreCSharpHlsRequestV2.ValidateNuGetBuildEffectProfile(inputs.NuGetBuildEffects);
    }

    private static void ValidateCompilerProfile(string? nullableMode, string? implicitUsingsMode)
    {
        if (nullableMode is not ("disable" or "enable") || implicitUsingsMode is not ("disable" or "enable"))
            throw new InvalidDataException("Core SDK project capture v3 requires nullableMode and implicitUsingsMode to be disable or enable.");
    }

    private static void ValidateBuildImportClosure(Capture capture)
    {
        if (capture.SchemaVersion is not (SchemaWithCompilerProfile or SchemaWithExplicitGraphRoot or SchemaWithPinnedRoslynBuildProperty or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties))
        {
            if (capture.BuildImports is not null)
            throw new InvalidDataException("Core SDK project capture v1/v2 cannot carry a v3 buildImports closure.");
            return;
        }
        if (capture.SchemaVersion is SchemaWithPinnedRoslynBuildProperty or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithIncomingGlobalProperties && capture.BuildImports is null)
            throw new InvalidDataException("Core SDK project capture v5/v6 requires an explicit buildImports array.");
        if (capture.BuildImports is null) return;
        if (capture.BuildImports.Count > MaxBuildImportRows)
            throw new InvalidDataException("Core SDK project capture v3 buildImports must be a bounded array.");

        HashSet<string> projectShas = new(StringComparer.OrdinalIgnoreCase) { capture.ProjectSha256.ToLowerInvariant() };
        int nodeCount = 0;
        void AddProjectNodes(IReadOnlyList<CaptureProjectNode>? nodes, int depth)
        {
            foreach (CaptureProjectNode node in nodes ?? [])
            {
                if (node is null || ++nodeCount > 64 || depth > 6 || !IsSha(node.ProjectSha256))
                    throw new InvalidDataException("Core SDK build-import owner project identity is invalid or outside graph bounds.");
                projectShas.Add(node.ProjectSha256.ToLowerInvariant());
                AddProjectNodes(node.ProjectReferences, depth + 1);
            }
        }
        AddProjectNodes(capture.Snapshot.ProjectReferences, 1);

        string? previousProject = null;
        string? previousPath = null;
        long totalBytes = 0;
        HashSet<string> unique = new(StringComparer.OrdinalIgnoreCase);
        foreach (CaptureBuildImport row in capture.BuildImports)
        {
            bool approvedPath = row?.Path is "Directory.Build.props" or "Directory.Build.targets" ||
                capture.SchemaVersion is SchemaWithPinnedRoslynBuildProperty or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithIncomingGlobalProperties && row?.Path == "SdkRoslynHost.targets";
            if (row is null || !IsSha(row.ProjectSha256) || !projectShas.Contains(row.ProjectSha256) ||
                !approvedPath ||
                !IsSha(row.Sha256) || string.IsNullOrWhiteSpace(row.Base64) ||
                !unique.Add(row.ProjectSha256.ToLowerInvariant() + "/" + row.Path))
                throw new InvalidDataException("Core SDK build-import row has an unknown owner, path, duplicate or malformed SHA.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(row.Base64); }
            catch (FormatException error) { throw new InvalidDataException("Core SDK build-import bytes are not valid base64.", error); }
            string approvedSha = row.Path switch
            {
                "Directory.Build.props" => ApprovedBuildPropsSha256,
                "Directory.Build.targets" => ApprovedBuildTargetsSha256,
                "SdkRoslynHost.targets" when capture.SchemaVersion is SchemaWithPinnedRoslynBuildProperty or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithIncomingGlobalProperties => ApprovedSdkRoslynHostTargetsSha256,
                _ => string.Empty
            };
            if (bytes.Length is < 1 or > MaxBuildImportBytes || Convert.ToBase64String(bytes) != row.Base64 ||
                !string.Equals(row.Sha256, approvedSha, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), approvedSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Core SDK build-import bytes differ from the exact approved path/content SHA-256 pin or size limit.");
            totalBytes += bytes.Length;
            if (totalBytes > (long)MaxBuildImportRows * MaxBuildImportBytes)
                throw new InvalidDataException("Core SDK build-import closure exceeds its aggregate byte cap.");
            string owner = row.ProjectSha256.ToLowerInvariant();
            if (previousProject is not null && (StringComparer.Ordinal.Compare(previousProject, owner) > 0 ||
                (previousProject == owner && StringComparer.Ordinal.Compare(previousPath, row.Path) >= 0)))
                throw new InvalidDataException("Core SDK build-import rows must be sorted by project SHA and virtual path.");
            previousProject = owner;
            previousPath = row.Path;
        }
    }

    private static void ValidateGraphRoot(Capture capture)
    {
        if (capture.SchemaVersion is not (SchemaWithExplicitGraphRoot or SchemaWithPinnedRoslynBuildProperty or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties))
        {
            if (capture.GraphRoot is not null)
                throw new InvalidDataException("Core SDK project capture v1-v3 cannot carry a v4 graphRoot.");
            return;
        }

        if (capture.GraphRoot is null || !IsCanonicalAbsoluteDirectoryPath(capture.GraphRoot) ||
            !IsPathWithin(capture.GraphRoot, capture.Snapshot.SourceRoot))
            throw new InvalidDataException("Core SDK project capture v4/v5 requires a canonical absolute graphRoot containing the root project sourceRoot.");

        void ValidateNodes(IReadOnlyList<CaptureProjectNode>? nodes)
        {
            foreach (CaptureProjectNode node in nodes ?? [])
            {
                if (node is null || !IsCanonicalAbsoluteDirectoryPath(node.SourceRoot) ||
                    !IsPathWithin(capture.GraphRoot, node.SourceRoot))
                    throw new InvalidDataException("Core SDK project capture v4/v5 graphRoot must contain every canonical project-reference sourceRoot.");
                ValidateNodes(node.ProjectReferences);
            }
        }
        ValidateNodes(capture.Snapshot.ProjectReferences);
    }

    private static void ValidatePinnedRoslynBuildProperty(Capture capture)
    {
        if (capture.SchemaVersion is SchemaWithPinnedRoslynBuildProperty or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties)
        {
            if (capture.UseSdkRoslynForCompanion is not false)
                throw new InvalidDataException("Core SDK project capture v5 requires the pinned UseSdkRoslynForCompanion=false profile.");
            return;
        }
        if (capture.UseSdkRoslynForCompanion is not null)
            throw new InvalidDataException("Only Core SDK project capture v5/v6 can carry useSdkRoslynForCompanion.");
    }

    private static bool IsCanonicalAbsoluteDirectoryPath(string value)
    {
        if (!PortableAbsolutePath(value) || value.Length == 0) return false;
        bool windows = value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\' ||
            value.StartsWith("\\\\", StringComparison.Ordinal);
        char separator = windows ? '\\' : '/';
        if (windows ? value.Contains('/') : value.Contains('\\')) return false;
        bool isRoot = windows && value.Length == 3 && value[1] == ':' && value[2] == '\\' ||
            !windows && value == "/";
        if (!isRoot && value.EndsWith(separator)) return false;
        if (value.Contains(new string(separator, 2), StringComparison.Ordinal))
        {
            bool uncPrefix = windows && value.StartsWith("\\\\", StringComparison.Ordinal);
            if (!uncPrefix || value.AsSpan(2).Contains(new string(separator, 2), StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool IsPathWithin(string root, string candidate)
    {
        if (!IsCanonicalAbsoluteDirectoryPath(root) || !IsCanonicalAbsoluteDirectoryPath(candidate)) return false;
        bool windows = root.Length >= 3 && char.IsAsciiLetter(root[0]) && root[1] == ':' && root[2] == '\\' ||
            root.StartsWith("\\\\", StringComparison.Ordinal);
        bool candidateWindows = candidate.Length >= 3 && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':' && candidate[2] == '\\' ||
            candidate.StartsWith("\\\\", StringComparison.Ordinal);
        if (windows != candidateWindows) return false;
        StringComparison comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(root, candidate, comparison)) return true;
        string prefix = root.EndsWith(windows ? '\\' : '/') ? root : root + (windows ? '\\' : '/');
        return candidate.StartsWith(prefix, comparison);
    }

    private static CoreHlsGeneratorInputsInputV1 DecodeGeneratorInputs(CaptureGeneratorInputs inputs,
        bool requireNuGetBuildEffects, CancellationToken cancellationToken) => new(
        DecodeOptionalFiles(inputs.Analyzers, 256, 32 * 1024 * 1024, 64 * 1024 * 1024, cancellationToken),
        DecodeOptionalFiles(inputs.AdditionalFiles, 2048, 16 * 1024 * 1024, 16 * 1024 * 1024, cancellationToken),
        DecodeOptionalFiles(inputs.AnalyzerConfigs, 256, 4 * 1024 * 1024, 4 * 1024 * 1024, cancellationToken),
        DecodeOptionalFiles(inputs.EmbeddedFiles, 256, 16 * 1024 * 1024, 16 * 1024 * 1024, cancellationToken),
        inputs.AnalyzerDependencies is null ? null : DecodeOptionalFiles(inputs.AnalyzerDependencies,
            2048, 32 * 1024 * 1024, 64 * 1024 * 1024, cancellationToken),
        requireNuGetBuildEffects ? inputs.NuGetBuildEffects : null);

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
