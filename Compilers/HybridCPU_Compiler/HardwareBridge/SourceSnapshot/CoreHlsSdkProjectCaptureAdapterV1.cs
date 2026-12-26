using System.Security.Cryptography;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

public sealed record CoreHlsStateResultV1(string RootId, string StateParameter, string OutputPort);
public sealed record CoreHlsTransitionV1(string ModuleName, string SemanticId, string ClockPort,
    string ResetPort, string ResetBits, string EnablePort, IReadOnlyList<CoreHlsStateResultV1> Results);
public sealed record CoreHlsTransitionRequestV1(CoreHlsCaptureRunV1 Run, byte[] RequestBytes,
    string RequestSha256, string ScalarRequestSha256)
{
    private sealed record Pin(CoreHlsCaptureRunV1 Run, string Digest, string Scalar, byte[] Bytes);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreHlsTransitionRequestV1, Pin> IssuedOwners = new();

    internal static CoreHlsTransitionRequestV1 Issue(CoreHlsCaptureRunV1 run, byte[] bytes, string digest, string scalar)
    {
        CoreHlsTransitionRequestV1 request = new CoreHlsTransitionRequestV1(run, bytes, digest, scalar);
        IssuedOwners.Add(request, new(run, digest, scalar, bytes));
        return request;
    }

    private bool IsIssued => IssuedOwners.TryGetValue(this, out Pin? pin) &&
        ReferenceEquals(pin.Bytes, RequestBytes) && ReferenceEquals(pin.Run, Run) &&
        pin.Digest == RequestSha256 && pin.Scalar == ScalarRequestSha256;

    internal void RequireIssued(CancellationToken token = default)
    {
        RequireIssuedOwner();
        if (!CoreHlsCaptureBindingReceiptV1.MatchesRequest(RequestBytes, RequestSha256, token))
            throw new InvalidDataException("CWHLS3001: issued transition bytes changed.");
    }

    internal void RequireIssuedOwner()
    {
        if (!IsIssued)
            throw new InvalidDataException("CWHLS3001: transition does not belong to this capture run.");
    }

    public CoreHlsCaptureBindingReceiptV1 CreateCaptureBindingReceipt() =>
        CoreHlsCaptureBindingReceiptV1.Create(this);

    public (byte[] Bytes, string Sha256) ExportCaptureBindingReceipt() =>
        CreateCaptureBindingReceipt().ExportWire();

    public string? CaptureBindingSha256 => !IsIssued || Run.Evidence is null ||
        !CoreHlsCaptureBindingReceiptV1.MatchesRequest(RequestBytes, RequestSha256) ? null :
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = "hardwarebridge/csc-transition-binding/v1", Run.RunId, Run.CaptureSha256,
            Run.SnapshotSha256, Run.Evidence, ScalarRequestSha256, RequestSha256
        })));
}

/// <summary>
/// Maps only Core's bounded SDK project-capture v1-v11 envelope into the existing Core HLS
/// request. It does not evaluate MSBuild or reinterpret raw HardwareBridge Csc captures.
/// </summary>
public static class CoreHlsSdkProjectCaptureAdapterV1
{
    public const string CompilerGraphDomain = "hardwarebridge/compiler-graph/v1";
    public const string PackedTransitionProfile = "hwp-packed-transition-v1";
    public const string PackedTransitionSchema = "circuitweave.packed-transition/v1";
    public const string BoundedRamProfile = "hwp-bounded-ram-1r1w-v1";
    public const string BoundedRamSchema = "circuitweave.ram-transition/v1";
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
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 16
    };

    /// <summary>
    /// Adapts one pinned project capture into Core's versioned semantic request and exposes
    /// the immutable compiler-input snapshot for additional component requests.
    /// </summary>
    public static CoreHlsSnapshotBindingV1 AdaptAndPin(
        ReadOnlyMemory<byte> captureBytes, string expectedCaptureSha256,
        CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken = default) =>
        AdaptVerifiedCapture(CoreHlsCompilationRequestV1.CopyPinned(captureBytes, expectedCaptureSha256,
            CoreCSharpHlsRequestV2.MaxRequestBytes, "Core SDK project capture", cancellationToken),
            expectedCaptureSha256, semanticContext, cancellationToken);

    // Only owned arrays from CopyPinned or CaptureWorkspace.ReadBlob enter here.
    internal static CoreHlsSnapshotBindingV1 AdaptVerifiedCapture(
        byte[] frozenCapture, string expectedCaptureSha256,
        CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken)
    {
        (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) adapted = WriteVerifiedCapture(frozenCapture, expectedCaptureSha256, semanticContext, cancellationToken);
        CoreHlsCompilationSnapshotV1 snapshot = CoreHlsCompilationSnapshotV1.PinWrittenRequest(
            adapted.RequestBytes, adapted.Sha256, adapted.Artifact, cancellationToken);
        return new(adapted.RequestBytes, adapted.Sha256, adapted.Artifact, snapshot);
    }

    /// <summary>Wraps a pinned request without reserializing the captured project or altering its scalar contract.</summary>
    public static CoreHlsTransitionRequestV1 WithTransition(this CoreHlsCompilationRequestV1 request,
        CoreHlsTransitionV1 transition)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(transition);
        request.RequireIssuedOwner();
        if (request.RequestBytes is not { Length: > 0 and <= CoreCSharpHlsRequestV2.MaxRequestBytes } ||
            request.Run is null || request.Artifact is null || request.Artifact.RequestSha256 != request.RequestSha256 ||
            request.Artifact.UpstreamCaptureSha256 != request.Run.CaptureSha256 ||
            transition.Results is not { Count: >= 1 and <= 16 })
            throw new InvalidDataException("A bound capture request and 1–16 result equations are required.");
        byte[] scalar = request.RequestBytes.ToArray();
        if (Convert.ToHexStringLower(SHA256.HashData(scalar)) != request.RequestSha256)
            throw new InvalidDataException("The original scalar request changed.");
        CoreHlsStateResultV1[] equations = transition.Results.Take(17).ToArray();
        if (equations.Length is < 1 or > 16 || equations.Length != transition.Results.Count ||
            equations.Any(row => row is null))
            throw new InvalidDataException("Invalid or unstable transition result selection.");
        transition = transition with { Results = Array.AsReadOnly(equations) };
        using JsonDocument doc = JsonDocument.Parse(scalar, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        JsonElement root = doc.RootElement;
        if (root.GetProperty("captureSha256").GetString() != request.Run.CaptureSha256 ||
            root.GetProperty("profileId").GetString() != CoreCSharpHlsRequestV2.Profile)
            throw new InvalidDataException("Missing capture pin or scalar profile.");
        using JsonDocument companion = JsonDocument.Parse(root.GetProperty("companion").GetProperty("base64").GetBytesFromBase64(),
            new JsonDocumentOptions { MaxDepth = 16 });
        Dictionary<string, JsonElement> roots = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonElement equation in companion.RootElement.GetProperty("roots").EnumerateArray())
            if (equation.GetProperty("rootId").GetString() is not { Length: > 0 } id || !roots.TryAdd(id, equation))
                throw new InvalidDataException("Missing or ambiguous Companion root ID.");
        JsonElement selected = root.GetProperty("root");
        JsonElement intent = root.GetProperty("intent");
        static bool Name(string? value) => value is { Length: > 0 and <= 128 } &&
            (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
        bool Reserve(string name) => Name(name) && names.Add(name);
        if (!Name(transition.ModuleName) || transition.SemanticId is not { Length: > 0 and <= 128 } ||
            transition.SemanticId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) ||
            !Reserve(transition.ClockPort) || !Reserve(transition.ResetPort) || !Reserve(transition.EnablePort) ||
            transition.ResetBits is not { Length: > 0 and <= 64 } || transition.ResetBits.Any(c => c is not ('0' or '1')))
            throw new InvalidDataException("Invalid transition identity, controls or reset vector.");
        HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
        string? assembly = null;
        foreach (CoreHlsStateResultV1? row in transition.Results)
        {
            if (row is null || !Reserve(row.StateParameter) || !Reserve(row.OutputPort) ||
                string.IsNullOrWhiteSpace(row.RootId) || !ids.Add(row.RootId) || !roots.TryGetValue(row.RootId, out JsonElement r) ||
                r.GetProperty("resultWidth").GetInt32() != transition.ResetBits.Length ||
                r.GetProperty("latencyCycles").GetInt32() != 0 || r.GetProperty("initiationInterval").GetInt32() != 1 ||
                r.GetProperty("overflow").GetString() != "wrap" ||
                !JsonElement.DeepEquals(r.GetProperty("parameterTypes"), selected.GetProperty("parameterTypes")))
                throw new InvalidDataException("Missing, repeated or incompatible transition equation.");
            assembly ??= r.GetProperty("assemblyName").GetString();
            CoreHlsCompilationSnapshotV1.CheckScalarOwner(root.GetProperty("snapshot"), r);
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
        using MemoryStream stream = new MemoryStream(scalar.Length + contract.Length + 256);
        using (Utf8JsonWriter writer = new Utf8JsonWriter(stream))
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
        string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        request.RequireLiveOwner();
        return CoreHlsTransitionRequestV1.Issue(request.Run, bytes, digest, request.RequestSha256);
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
        CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken = default) =>
        WriteVerifiedCapture(CoreHlsCompilationRequestV1.CopyPinned(captureBytes, expectedCaptureSha256,
            CoreCSharpHlsRequestV2.MaxRequestBytes, "Core SDK project capture", cancellationToken),
            expectedCaptureSha256, semanticContext, cancellationToken);

    private static (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) WriteVerifiedCapture(
        byte[] frozenCapture, string expectedCaptureSha256,
        CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(semanticContext);
        cancellationToken.ThrowIfCancellationRequested();

        Capture capture;
        bool containsFrameworkReferenceProfile;
        bool containsIncomingGlobalProperties;
        try
        {
            using JsonDocument document = JsonDocument.Parse(frozenCapture, new JsonDocumentOptions
            { MaxDepth = 16, AllowDuplicateProperties = false });
            (containsFrameworkReferenceProfile, containsIncomingGlobalProperties) =
                CheckCaptureShape(document.RootElement, cancellationToken);
            capture = document.RootElement.Deserialize<Capture>(StrictJson) ??
                throw new InvalidDataException("Core SDK project capture is missing.");
            if (!document.RootElement.TryGetProperty("snapshot", out JsonElement snapshot) || snapshot.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Core SDK capture requires a snapshot object.");
            if (capture.SchemaVersion is SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties)
                ValidateFrameworkReferencePropertyPlacement(snapshot, required: true);
            if (capture.SchemaVersion == SchemaWithIncomingGlobalProperties)
                ValidateIncomingGlobalPropertiesPlacement(snapshot, required: true);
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
        // The semantic-only defaults leave project selection to capture. An
        // explicit selection or pin may never be silently overwritten by it.
        if (semanticContext.Configuration != "ExplicitFilesOnly" && semanticContext.Configuration != capture.Configuration ||
            semanticContext.TargetFramework != "unspecified" && semanticContext.TargetFramework != capture.TargetFramework ||
            semanticContext.ProjectSha256 is { } projectPin &&
                !StringComparer.OrdinalIgnoreCase.Equals(projectPin, capture.ProjectSha256) ||
            semanticContext.CaptureSha256 is { } capturePin &&
                !StringComparer.OrdinalIgnoreCase.Equals(capturePin, expectedCaptureSha256))
            throw new InvalidDataException("Semantic context selects a different project, capture, configuration or framework.");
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
        if (capture.SchemaVersion == SchemaWithNuGetBuildEffects && !hasNuGetBuildEffects)
            throw new InvalidDataException("Core SDK project capture v8 requires an exact NuGet build-effect profile.");
        if ((capture.SchemaVersion == SchemaWithProjectEdgeMetadata || frameworkReferenceSchema) &&
            capture.Snapshot.ProjectReferences is not { Count: > 0 })
            throw new InvalidDataException("Core SDK capture v9-v11 requires a non-empty ProjectReference graph.");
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
        HashSet<string> projectIds = new HashSet<string>(StringComparer.Ordinal);
        CoreHlsProjectNodeInputV1[] projectReferences = (capture.Snapshot.ProjectReferences ?? [])
            .Select(node => DecodeProjectNode(node, capture.Configuration, capture.TargetFramework, 1, requireCompilerProfile, requireProjectLanguageVersion, requireProjectOutputType, requireNuGetBuildEffects, capture.SchemaVersion is SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties, frameworkReferenceSchema, incomingGlobalPropertiesSchema,
                projectIds, cancellationToken)).ToArray();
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
        (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) request = CoreCSharpHlsRequestV2.Write(requestInput, cancellationToken);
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
            projectIds.Count >= 64 || !projectIds.Add(node.ProjectId) || !PortableAbsolutePath(node.SourceRoot) ||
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
        CoreCSharpHlsRequestV2.ValidateProjectGlobalPropertiesToAdd(node.GlobalPropertiesToAdd, required: allowIncomingGlobalProperties);
        CoreHlsFrameworkReferenceProfileInputV1? frameworkProfile = null;
        if (allowFrameworkReferenceProfile)
        {
            if (node.TargetFramework == "netstandard2.0")
            {
                // The request writer validates the complete profile against these same rows.
                frameworkProfile = node.FrameworkReferenceProfile ??
                    throw new InvalidDataException("CWHLS3011: missing netstandard2.0 framework reference profile.");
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
                if (node.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("ProjectReference must be an object.");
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

    private static bool HasNuGetBuildEffects(CaptureGeneratorInputs? inputs) => inputs?.NuGetBuildEffects is not null;

    private static bool HasNodeNuGetBuildEffects(IReadOnlyList<CaptureProjectNode>? nodes) =>
        nodes?.Any(node => node is null ? throw new InvalidDataException("Missing ProjectReference node.") :
            HasNuGetBuildEffects(node.GeneratorInputs) ||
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
        if (capture.SchemaVersion != SchemaWithCompilerProfile && capture.BuildImports is null)
            throw new InvalidDataException("Core SDK project capture v4-v11 requires an explicit buildImports array.");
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
                capture.UseSdkRoslynForCompanion == false && row?.Path == "SdkRoslynHost.targets";
            if (row is null || !IsSha(row.ProjectSha256) || !projectShas.Contains(row.ProjectSha256) ||
                !approvedPath ||
                !IsSha(row.Sha256) || string.IsNullOrWhiteSpace(row.Base64) ||
                row.Base64.Length > (MaxBuildImportBytes + 2) / 3 * 4 ||
                !unique.Add(row.ProjectSha256.ToLowerInvariant() + "/" + row.Path))
                throw new InvalidDataException("Core SDK build-import row has an unknown owner, path, duplicate or malformed SHA.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(row.Base64); }
            catch (FormatException error) { throw new InvalidDataException("Core SDK build-import bytes are not valid base64.", error); }
            string approvedSha = row.Path switch
            {
                "Directory.Build.props" => ApprovedBuildPropsSha256,
                "Directory.Build.targets" => ApprovedBuildTargetsSha256,
                "SdkRoslynHost.targets" => ApprovedSdkRoslynHostTargetsSha256,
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

        // Core uses the root project's directory when no wider graph was pinned.
        if (capture.GraphRoot is null && capture.SchemaVersion is SchemaWithExplicitGraphRoot or SchemaWithPinnedRoslynBuildProperty)
            throw new InvalidDataException("Core SDK project capture v4/v5 requires an explicit graphRoot.");
        string graphRoot = capture.GraphRoot ?? capture.Snapshot.SourceRoot;
        if (!IsPathWithin(graphRoot, capture.Snapshot.SourceRoot))
            throw new InvalidDataException("Capture graphRoot must contain the canonical project sourceRoot.");

        void ValidateNodes(IReadOnlyList<CaptureProjectNode>? nodes)
        {
            foreach (CaptureProjectNode node in nodes ?? [])
            {
                if (node is null || !IsCanonicalAbsoluteDirectoryPath(node.SourceRoot) ||
                    !IsPathWithin(graphRoot, node.SourceRoot))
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
            if (capture.UseSdkRoslynForCompanion == true ||
                capture.SchemaVersion == SchemaWithPinnedRoslynBuildProperty && capture.UseSdkRoslynForCompanion is null)
                throw new InvalidDataException("UseSdkRoslynForCompanion must be false when specified and is required in v5.");
            return;
        }
        if (capture.UseSdkRoslynForCompanion is not null)
            throw new InvalidDataException("Only Core SDK project capture v5/v6 can carry useSdkRoslynForCompanion.");
    }

    private static bool IsCanonicalAbsoluteDirectoryPath(string? value)
    {
        if (value is null || !PortableAbsolutePath(value) || value.Length == 0) return false;
        if (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '/')
            return false;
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
        DecodeOptionalFiles(inputs.Analyzers, 256, 32 * 1024 * 1024, 64 * 1024 * 1024, cancellationToken, allowEmpty: false),
        DecodeOptionalFiles(inputs.AdditionalFiles, 2048, 16 * 1024 * 1024, 16 * 1024 * 1024, cancellationToken),
        DecodeOptionalFiles(inputs.AnalyzerConfigs, 256, 4 * 1024 * 1024, 4 * 1024 * 1024, cancellationToken),
        DecodeOptionalFiles(inputs.EmbeddedFiles, 256, 16 * 1024 * 1024, 16 * 1024 * 1024, cancellationToken),
        inputs.AnalyzerDependencies is null ? null : DecodeOptionalFiles(inputs.AnalyzerDependencies,
            2048, 32 * 1024 * 1024, 64 * 1024 * 1024, cancellationToken),
        requireNuGetBuildEffects ? inputs.NuGetBuildEffects : null);

    private static CoreHlsFileV1[] DecodeOptionalFiles(IReadOnlyList<CaptureFile> rows, int count,
        int perFile, long total, CancellationToken token, bool allowEmpty = true) => rows.Count == 0 ? [] :
        DecodeFiles(rows, count, perFile, total, false, token, allowEmpty);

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
        int maxFileBytes, long maxTotalBytes, bool requireUtf8, CancellationToken cancellationToken, bool allowEmpty = false)
    {
        if (rows.Count is < 1 || rows.Count > maxCount)
            throw new InvalidDataException("Core SDK capture file count is outside bounds.");
        CoreHlsFileV1[] result = new CoreHlsFileV1[rows.Count];
        HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CaptureFile row = rows[i] ?? throw new InvalidDataException("Core SDK capture contains a null file row.");
            if (row.Base64 is null || row.Base64.Length > ((long)maxFileBytes + 2) / 3 * 4 ||
                !IsSha(row.Sha256) || !paths.Add(row.Path))
                throw new InvalidDataException("Core SDK capture file row path, SHA or encoded size is invalid.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(row.Base64); }
            catch (FormatException error) { throw new InvalidDataException("Core SDK capture file row is not valid Base64.", error); }
            if ((!allowEmpty && bytes.Length == 0) || bytes.Length > maxFileBytes ||
                !StringComparer.Ordinal.Equals(Convert.ToBase64String(bytes), row.Base64) ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(row.Sha256)) ||
                (total += bytes.LongLength) > maxTotalBytes)
                throw new InvalidDataException("Core SDK capture file bytes differ from row SHA or exceed limits.");
            if (requireUtf8)
            {
                if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf)
                    throw new InvalidDataException("Core SDK capture source must be BOM-free UTF-8.");
                try { _ = new System.Text.UTF8Encoding(false, true).GetCharCount(bytes); }
                catch (System.Text.DecoderFallbackException error)
                { throw new InvalidDataException("Core SDK capture source is not strict UTF-8.", error); }
            }
            result[i] = new(row.Path, bytes) { Verified = (bytes, row.Sha256.ToLowerInvariant(), row.Base64) };
        }
        return result;
    }

    // Bound the entire graph before materializing typed lists or decoding files.
    private static (bool Framework, bool Incoming) CheckCaptureShape(JsonElement root, CancellationToken token)
    {
        int remainingProjects = 64, remainingFiles = 2048;
        bool framework = false, incoming = false;
        Visit(root);
        return (framework, incoming);

        void Visit(JsonElement element)
        {
            token.ThrowIfCancellationRequested();
            if (element.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Expected a Core SDK capture object.");
            foreach (JsonProperty property in element.EnumerateObject())
            {
                framework |= property.NameEquals("frameworkReferenceProfile");
                incoming |= property.NameEquals("globalPropertiesToAdd");
                JsonElement value = property.Value;
                if (value.ValueKind == JsonValueKind.Object) Visit(value);
                if (value.ValueKind != JsonValueKind.Array) continue;
                int count = value.GetArrayLength();
                string name = property.Name;
                if (name == "projectReferences" && (remainingProjects -= count) < 0 ||
                    name is "sources" or "metadataReferences" && (remainingFiles -= count) < 0 ||
                    count > (name switch
                    {
                        "defines" => 32, "buildImports" => MaxBuildImportRows,
                        "analyzers" or "analyzerConfigs" or "embeddedFiles" => 256,
                        _ => 2048
                    }))
                    throw new InvalidDataException("Core SDK capture exceeds the graph or row budget for " + name);
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Null)
                        throw new InvalidDataException("Null item in Core SDK capture array " + name);
                    if (item.ValueKind == JsonValueKind.Object) Visit(item);
                }
            }
        }
    }

    internal static bool IsPackedTransition(ReadOnlySpan<byte> bytes) =>
        CoreHlsCompilationSnapshotV1.IsPackedTransition(bytes);

    internal static void ValidatePackedTransition(ReadOnlySpan<byte> bytes, CoreHlsRootV1 root,
        CoreHlsIntentV1 intent) => CoreHlsCompilationSnapshotV1.ValidatePackedTransition(bytes, root, intent);

    internal static void ValidatePackedSourcePin(ReadOnlySpan<byte> bytes, CoreHlsRequestInputV2 input)
    {
        using JsonDocument document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 12 });
        JsonElement selection = document.RootElement.GetProperty("selection");
        string assembly = selection.GetProperty("assemblyName").GetString()!;
        string path = selection.GetProperty("sourcePath").GetString()!;
        string expected = selection.GetProperty("sourceSha256").GetString()!;
        List<CoreHlsFileV1> matches = new List<CoreHlsFileV1>();
        if (input.AssemblyName == assembly) matches.AddRange(input.Sources.Where(f => f.Path == path));
        void Visit(IReadOnlyList<CoreHlsProjectNodeInputV1>? nodes)
        {
            if (nodes is null) return;
            foreach (CoreHlsProjectNodeInputV1 node in nodes)
            {
                if (node.AssemblyName == assembly)
                    matches.AddRange(node.Sources.Where(f => "project/" + node.ProjectId + "/" + f.Path == path));
                Visit(node.ProjectReferences);
            }
        }
        Visit(input.ProjectReferences);
        if (matches.Count != 1 || !StringComparer.OrdinalIgnoreCase.Equals(expected,
                Convert.ToHexStringLower(SHA256.HashData(matches[0].Bytes.Span))))
            throw new InvalidDataException("Packed-state source path and SHA-256 must identify one captured Csc source.");
    }

    internal static bool IsBoundedRamTransition(ReadOnlySpan<byte> bytes) =>
        CoreHlsCompilationSnapshotV1.IsBoundedRamTransition(bytes);

    internal static void ValidateBoundedRamTransition(ReadOnlySpan<byte> bytes, CoreHlsRootV1 root,
        CoreHlsIntentV1 intent) => CoreHlsCompilationSnapshotV1.ValidateBoundedRamTransition(bytes, root, intent);

    internal static void ValidateBoundedRamSourcePin(ReadOnlySpan<byte> bytes, CoreHlsRequestInputV2 input)
    {
        using JsonDocument document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
        JsonElement value = document.RootElement;
        string assembly = ReadText(value, "assemblyName");
        string path = ReadText(value, "sourcePath");
        string expected = ReadText(value, "sourceSha256");
        List<CoreHlsFileV1> matches = new List<CoreHlsFileV1>();
        if (input.AssemblyName == assembly) matches.AddRange(input.Sources.Where(f => f.Path == path));
        void Visit(IReadOnlyList<CoreHlsProjectNodeInputV1>? nodes)
        {
            if (nodes is null) return;
            foreach (CoreHlsProjectNodeInputV1 node in nodes)
            {
                if (node.AssemblyName == assembly)
                    matches.AddRange(node.Sources.Where(f => "project/" + node.ProjectId + "/" + f.Path == path));
                Visit(node.ProjectReferences);
            }
        }
        Visit(input.ProjectReferences);
        if (!IsSha(expected) || expected.Any(char.IsUpper) || matches.Count != 1 || !StringComparer.Ordinal.Equals(expected,
                Convert.ToHexStringLower(SHA256.HashData(matches[0].Bytes.Span))))
            throw new InvalidDataException("Bounded-RAM source path and SHA-256 must identify one captured Csc source.");

        static string ReadText(JsonElement element, string property) =>
            element.TryGetProperty(property, out JsonElement item) && item.ValueKind == JsonValueKind.String
                ? item.GetString()! : throw new InvalidDataException("Missing bounded-RAM contract field " + property + ".");
    }

    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static bool PortableAbsolutePath(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        bool drive = value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/';
        bool unc = value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal);
        bool posix = value.StartsWith('/');
        return (drive || unc || posix) && !value.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part is "." or "..");
    }
}

// Snapshot construction and reuse are part of the standalone SDK capture adapter contract.
/// <summary>
/// Immutable, reusable view of the compiler inputs in a canonical Core HLS request.
/// A request made from this snapshot changes only its root, hardware intent, target,
/// and Companion payload. The pinned project graph and compiler-input bytes remain exact.
/// This object is a data-reuse boundary and does not establish semantic admission.
/// </summary>
public sealed class CoreHlsCompilationSnapshotV1
{
    private const string IdentityDomain = "hardwarebridge/core-hls-compilation-snapshot/v1";
    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private readonly string _companionSnapshot;
    private readonly string _configuration;
    private readonly string _captureSha256;
    private readonly string _projectSha256;
    private readonly CoreHlsRequestArtifactV2 _originalArtifact;
    private readonly CoreHlsToolchainV1 _toolchain;
    private readonly CoreHlsCaptureRunEvidenceV1? _captureRunEvidence;

    private CoreHlsCompilationSnapshotV1(string companionSnapshot,
        string configuration, string captureSha256, string projectSha256,
        CoreHlsRequestArtifactV2 artifact, CoreHlsToolchainV1 toolchain, string sha256, string graphSha256,
        CoreHlsCaptureRunEvidenceV1? captureRunEvidence = null)
    {
        _companionSnapshot = companionSnapshot;
        _configuration = configuration;
        _captureSha256 = captureSha256;
        _projectSha256 = projectSha256;
        _originalArtifact = artifact;
        _toolchain = toolchain;
        _captureRunEvidence = captureRunEvidence;
        SnapshotSha256 = sha256;
        CompilerGraphSha256 = graphSha256;
    }

    /// <summary>A domain-separated identity for the pinned compiler inputs and build configuration.</summary>
    public string SnapshotSha256 { get; }
    // The portable snapshot retains its legacy capture pin. Only the exact compiler input
    // JSON is shared between envelopes, never toolchain, source identity, or run evidence.
    public string CompilerGraphSha256 { get; }
    internal string InitialRequestSha256 => _originalArtifact.RequestSha256;
    // Packed and RAM companions pin transition documents, not Core's Roslyn input digest.
    internal string? ScalarInputDigest => _originalArtifact.ProfileId == CoreCSharpHlsRequestV2.Profile
        ? _companionSnapshot : null;
    internal JsonElement FrozenCompilerInputs => (JsonElement)_originalArtifact.Snapshot;
    public string CaptureSha256 => _captureSha256;
    public string ProjectSha256 => _projectSha256;
    public string Configuration => _configuration;
    public CoreHlsCaptureRunEvidenceV1? CaptureRunEvidence => _captureRunEvidence;

    internal CoreHlsCompilationSnapshotV1 BindCaptureRunEvidence(CoreHlsCaptureRunEvidenceV1 evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (evidence.ProjectSha256 != ProjectSha256 || evidence.Configuration != Configuration ||
            evidence.SdkVersion != _toolchain.SdkVersion || _originalArtifact.Snapshot is not JsonElement snapshot ||
            snapshot.GetProperty("targetFramework").GetString() != evidence.TargetFramework)
            throw new InvalidDataException("Csc receipt project, configuration, target framework or SDK differs from the evaluated root.");
        if (!IsSha(evidence.CscLogSha256) || !IsSha(evidence.CompilerSha256) ||
            !IsSha(evidence.ResponseSha256) || !IsSha(evidence.TargetInputReceiptSha256))
            throw new InvalidDataException("Csc capture run evidence is incomplete or malformed.");
        // The snapshot is content-addressed. A repeated capture changes the run binding only.
        return new(_companionSnapshot, _configuration, _captureSha256, _projectSha256,
            _originalArtifact, _toolchain, SnapshotSha256, CompilerGraphSha256, evidence);
    }

    // Reuse only the immutable compiler-input graph. Keep this import's envelope
    // fields and run evidence so roots and Companion remain capture-local.
    internal CoreHlsCompilationSnapshotV1 ReuseCompilerInputsFrom(JsonElement cachedGraph, string cachedSnapshotSha256)
    {
        if (!StringComparer.Ordinal.Equals(CompilerGraphSha256, cachedSnapshotSha256))
            throw new InvalidDataException("Cached compiler graph identity differs from the imported snapshot.");
        CoreHlsRequestArtifactV2 artifact = _originalArtifact with { Snapshot = cachedGraph };
        return new(_companionSnapshot, _configuration, _captureSha256, _projectSha256,
            artifact, _toolchain, SnapshotSha256, CompilerGraphSha256, _captureRunEvidence);
    }

    /// <summary>
    /// Pins an already serialized, hash-checked project-capture request for reuse.
    /// This does not read the filesystem or repeat MSBuild evaluation.
    /// </summary>
    internal static CoreHlsCompilationSnapshotV1 PinWrittenRequest(
        byte[] frozenRequest, string expectedRequestSha256,
        CoreHlsRequestArtifactV2 artifact, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(artifact);
        if (frozenRequest.Length is 0 or > CoreCSharpHlsRequestV2.MaxRequestBytes ||
            !IsSha(expectedRequestSha256))
            throw new InvalidDataException("Core request bytes do not match the supplied request SHA-256 pin.");
        // WriteEnvelope hashed these exact bytes before returning. They are still private
        // to the adapter, and the graph is cloned before the caller receives the array.
        if (!StringComparer.OrdinalIgnoreCase.Equals(expectedRequestSha256, artifact.RequestSha256))
            throw new InvalidDataException("Core request bytes do not match the supplied request SHA-256 pin.");

        cancellationToken.ThrowIfCancellationRequested();
        using JsonDocument document = JsonDocument.Parse(frozenRequest, new JsonDocumentOptions { MaxDepth = 32 });
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || HasDuplicateProperties(root) ||
            !root.TryGetProperty("snapshot", out JsonElement snapshot) || snapshot.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("configuration", out JsonElement configuration) ||
            configuration.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("captureSha256", out JsonElement capture) || capture.ValueKind != JsonValueKind.String ||
            !snapshot.TryGetProperty("projectSha256", out JsonElement capturedProject) ||
            capturedProject.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("schemaVersion", out JsonElement schema) || schema.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("profileId", out JsonElement profile) || profile.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("root", out JsonElement rootSelector) ||
            !root.TryGetProperty("intent", out JsonElement intentElement) ||
            !root.TryGetProperty("target", out JsonElement targetElement) ||
            !root.TryGetProperty("toolchain", out JsonElement toolchainElement) ||
            !root.TryGetProperty("sourceIdentity", out JsonElement sourceIdentityElement) ||
            !root.TryGetProperty("companion", out JsonElement companionElement))
            throw new InvalidDataException("Reusable snapshots require a capture-pinned project-evaluated Core request.");

        string captureSha256 = capture.GetString()!;
        string configurationValue = configuration.GetString()!;
        string schemaValue = schema.GetString()!;
        string profileValue = profile.GetString()!;
        if (!IsSha(captureSha256) || artifact.UpstreamCaptureSha256 is null ||
            !StringComparer.OrdinalIgnoreCase.Equals(captureSha256, artifact.UpstreamCaptureSha256) ||
            !StringComparer.Ordinal.Equals(schemaValue, artifact.Schema) ||
            !StringComparer.Ordinal.Equals(profileValue, artifact.ProfileId) ||
            !StringComparer.Ordinal.Equals(configurationValue, artifact.Configuration) ||
            profileValue is not (CoreCSharpHlsRequestV2.Profile or CoreHlsSdkProjectCaptureAdapterV1.PackedTransitionProfile or CoreHlsSdkProjectCaptureAdapterV1.BoundedRamProfile) ||
            artifact.Status != "CandidateOnly" || artifact.Admission != "NotAdmitted")
            throw new InvalidDataException("Core request capture identity or artifact metadata is inconsistent.");

        string? projectSha256Value = artifact.CapturedProjectSha256;
        if (!IsSha(projectSha256Value) ||
            !StringComparer.OrdinalIgnoreCase.Equals(capturedProject.GetString(), projectSha256Value))
            throw new InvalidDataException("Reusable snapshots require a pinned evaluated project identity.");
        string projectSha256 = projectSha256Value!;
        cancellationToken.ThrowIfCancellationRequested();
        CoreHlsRootV1 initialRoot = Deserialize<CoreHlsRootV1>(rootSelector);
        cancellationToken.ThrowIfCancellationRequested();
        CoreHlsIntentV1 initialIntent = Deserialize<CoreHlsIntentV1>(intentElement);
        cancellationToken.ThrowIfCancellationRequested();
        CoreHlsTargetV1 initialTarget = Deserialize<CoreHlsTargetV1>(targetElement);
        cancellationToken.ThrowIfCancellationRequested();
        CoreHlsToolchainV1 toolchain = Deserialize<CoreHlsToolchainV1>(toolchainElement);
        cancellationToken.ThrowIfCancellationRequested();
        CoreHlsSourceIdentityV1 sourceIdentity = Deserialize<CoreHlsSourceIdentityV1>(sourceIdentityElement);
        cancellationToken.ThrowIfCancellationRequested();
        CoreHlsCompanionPayloadV1 companion = Deserialize<CoreHlsCompanionPayloadV1>(companionElement);
        if (companion.Base64 is null || companion.Base64.Length > (1024 * 1024 + 2) / 3 * 4)
            throw new InvalidDataException("Pinned Companion payload exceeds its encoded size limit.");
        byte[] companionBytes;
        try { companionBytes = Convert.FromBase64String(companion.Base64); }
        catch (FormatException error) { throw new InvalidDataException("Pinned Companion payload is invalid.", error); }
        if (companionBytes.Length is < 1 or > 1024 * 1024 || !IsSha(companion.Sha256) ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(companionBytes), Convert.FromHexString(companion.Sha256)))
            throw new InvalidDataException("Pinned Companion payload does not match its SHA-256.");
        cancellationToken.ThrowIfCancellationRequested();
        CoreCSharpHlsRequestV2.ValidateReboundSemanticFields(initialRoot, initialIntent, initialTarget,
            toolchain, companionBytes, profileValue);
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement frozenSnapshot = snapshot.Clone();
        CoreHlsRequestArtifactV2 frozenArtifact = new(schemaValue, profileValue, configurationValue,
            frozenSnapshot, initialRoot, initialIntent, initialTarget, toolchain, sourceIdentity, companion,
            expectedRequestSha256.ToLowerInvariant(), "CandidateOnly", "NotAdmitted",
            captureSha256.ToLowerInvariant(), projectSha256.ToLowerInvariant());
        string snapshotSha256 = CoreCSharpHlsRequestV2.HashJson(new
        {
            domain = IdentityDomain,
            schema = schemaValue,
            profile = profileValue,
            configuration = configurationValue,
            captureSha256 = captureSha256.ToLowerInvariant(),
            projectSha256 = projectSha256.ToLowerInvariant(),
            snapshot = frozenSnapshot,
            toolchain,
            sourceIdentity
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        string companionSnapshot = CheckCompanion(companionBytes, initialRoot, initialIntent, frozenSnapshot, profileValue);
        return new(companionSnapshot, configurationValue, captureSha256.ToLowerInvariant(),
            projectSha256.ToLowerInvariant(), frozenArtifact, toolchain, snapshotSha256,
            CoreCSharpHlsRequestV2.HashJson(
                new { domain = CoreHlsSdkProjectCaptureAdapterV1.CompilerGraphDomain, snapshot = frozenSnapshot }, cancellationToken));
    }

    /// <summary>Creates a new versioned request while reusing the captured project graph byte-for-byte.</summary>
    public (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) CreateRequest(
        CoreHlsRootV1 root, CoreHlsIntentV1 intent, CoreHlsTargetV1 target,
        ReadOnlyMemory<byte> canonicalCompanionJson) =>
        CreateRequest(root, intent, target, canonicalCompanionJson, default);

    internal (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) CreateRequest(
        CoreHlsRootV1 root, CoreHlsIntentV1 intent, CoreHlsTargetV1 target,
        ReadOnlyMemory<byte> canonicalCompanionJson, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        root = Freeze(root);
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(target);
        byte[] companion = CoreCSharpHlsRequestV2.FreezeCompanion(canonicalCompanionJson);
        string requestedProfile = IsPackedTransition(companion)
            ? CoreHlsSdkProjectCaptureAdapterV1.PackedTransitionProfile
            : IsBoundedRamTransition(companion)
                ? CoreHlsSdkProjectCaptureAdapterV1.BoundedRamProfile : CoreCSharpHlsRequestV2.Profile;
        if (_originalArtifact.ProfileId != requestedProfile)
            throw new InvalidDataException("A request cannot change its pinned hardware profile.");
        CoreCSharpHlsRequestV2.ValidateReboundSemanticFields(root, intent, target, _toolchain,
            companion, _originalArtifact.ProfileId);

        if (CheckCompanion(companion, root, intent, FrozenCompilerInputs, _originalArtifact.ProfileId) != _companionSnapshot)
            throw new InvalidDataException("Companion must bind the original Core input snapshot.");
        return CoreCSharpHlsRequestV2.WriteEnvelope(_originalArtifact with
        {
            Root = root, Intent = intent, Target = target,
            Companion = new(Convert.ToHexStringLower(SHA256.HashData(companion)), Convert.ToBase64String(companion))
        }, CaptureSha256, cancellationToken);
    }

    internal void ValidatePublication(CoreHlsSnapshotStoreV1 owner, CoreHlsCaptureRunV1 run, byte[] bytes,
        CoreHlsCaptureBindingReceiptV1 receipt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // The original request hash was pinned during import. For another root,
        // reproduce the envelope from the retained graph before publishing it.
        if (receipt.ScalarRequestSha256 is null && receipt.RequestSha256 == _originalArtifact.RequestSha256) return;
        using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
        JsonElement envelope = document.RootElement;
        JsonElement scalar = receipt.ScalarRequestSha256 is null ? envelope : envelope.GetProperty("request");
        CoreHlsCompanionPayloadV1 companion = Deserialize<CoreHlsCompanionPayloadV1>(scalar.GetProperty("companion"));
        if (companion.Base64 is not { Length: > 0 and <= 1398104 })
            throw new InvalidDataException("Invalid publication companion size.");
        (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) rebound = CreateRequest(Deserialize<CoreHlsRootV1>(scalar.GetProperty("root")),
            Deserialize<CoreHlsIntentV1>(scalar.GetProperty("intent")),
            Deserialize<CoreHlsTargetV1>(scalar.GetProperty("target")),
            Convert.FromBase64String(companion.Base64), token);
        if (rebound.Sha256 != (receipt.ScalarRequestSha256 ?? receipt.RequestSha256))
            throw new InvalidDataException("Publication differs from the pinned compiler context.");
        if (receipt.ScalarRequestSha256 is not null)
        {
            CoreHlsCompilationRequestV1 request = CoreHlsCompilationRequestV1.Issue(owner, run, rebound.RequestBytes, rebound.Sha256, rebound.Artifact);
            CoreHlsTransitionRequestV1 transition = request.WithTransition(Deserialize<CoreHlsTransitionV1>(envelope.GetProperty("transition")));
            if (transition.RequestSha256 != receipt.RequestSha256)
                throw new InvalidDataException("Publication transition differs from its bound scalar request.");
        }
    }

    // Check continuity with the initial selection. Core remains responsible for recomputing
    // the compiler-input digest, canonical Companion validation and symbol resolution.
    internal static void CheckScalarOwner(JsonElement snapshot, JsonElement selection)
    {
        string? assembly = selection.GetProperty("assemblyName").GetString();
        string? path = selection.GetProperty("sourcePath").GetString();
        string? digest = selection.GetProperty("sourceSha256").GetString();
        int owners = 0;
        void Visit(JsonElement node, string prefix)
        {
            if (node.GetProperty("assemblyName").GetString() == assembly)
                foreach (JsonElement file in node.GetProperty("sources").EnumerateArray())
                {
                    if (prefix + file.GetProperty("path").GetString() != path) continue;
                    if (++owners != 1 || !StringComparer.OrdinalIgnoreCase.Equals(file.GetProperty("sha256").GetString(), digest))
                        throw new InvalidDataException("CWHLS3001: ambiguous or stale Companion source pin.");
                }
            if (node.TryGetProperty("projectReferences", out JsonElement children))
                foreach (JsonElement child in children.EnumerateArray())
                    Visit(child, "project/" + child.GetProperty("projectId").GetString() + "/");
        }
        Visit(snapshot, "");
        if (owners != 1)
            throw new InvalidDataException("CWHLS3001: Companion assembly and source path have no captured owner.");
    }

    private static string CheckCompanion(byte[] bytes, CoreHlsRootV1 root, CoreHlsIntentV1 intent,
        JsonElement snapshot, string profile)
    {
        try
        {
            if (profile == CoreHlsSdkProjectCaptureAdapterV1.PackedTransitionProfile)
            {
                ValidatePackedTransition(bytes, root, intent);
                return Convert.ToHexStringLower(SHA256.HashData(bytes));
            }
            if (profile == CoreHlsSdkProjectCaptureAdapterV1.BoundedRamProfile)
            {
                ValidateBoundedRamTransition(bytes, root, intent);
                return Convert.ToHexStringLower(SHA256.HashData(bytes));
            }
            using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            JsonElement set = document.RootElement;
            if (HasDuplicateProperties(set) ||
                set.GetProperty("schemaVersion").GetString() != "circuitweave.csharp-hls-companions/v1" ||
                set.GetProperty("profileId").GetString() != CoreCSharpHlsRequestV2.Profile ||
                set.GetProperty("snapshotSha256").GetString() is not { } digest || !IsSha(digest))
                throw new InvalidDataException("Invalid scalar Companion schema, profile or snapshot pin.");
            JsonElement[] matches = set.GetProperty("roots").EnumerateArray().Where(r =>
                    r.GetProperty("metadataType").GetString() == root.MetadataType &&
                    r.GetProperty("member").GetString() == root.Member &&
                    r.GetProperty("genericArity").GetInt32() == root.GenericArity &&
                    r.GetProperty("returnType").GetString() == root.ReturnType &&
                    r.GetProperty("parameterTypes").EnumerateArray().Select(p => p.GetString()).SequenceEqual(root.ParameterTypes) &&
                    r.GetProperty("moduleName").GetString() == intent.ModuleName &&
                    r.GetProperty("semanticId").GetString() == intent.SemanticId &&
                    r.GetProperty("resultWidth").GetInt32() == intent.ResultWidth &&
                    r.GetProperty("signedness").GetString() == intent.Signedness &&
                    r.GetProperty("overflow").GetString() == intent.Overflow &&
                    r.GetProperty("latencyCycles").GetInt32() == intent.LatencyCycles &&
                    r.GetProperty("initiationInterval").GetInt32() == intent.InitiationInterval).Take(2).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException("Expected one matching scalar Companion root.");
            CheckScalarOwner(snapshot, matches[0]);
            return digest;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("Malformed Core Companion selection.", ex);
        }
    }

    internal static bool IsPackedTransition(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > 1024 * 1024) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 12 });
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("schema", out JsonElement schema) &&
                schema.ValueKind == JsonValueKind.String && schema.GetString() is
                    CoreHlsSdkProjectCaptureAdapterV1.PackedTransitionSchema or "circuitweave.packed-transition/v2"
                    or "circuitweave.packed-transition/v3";
        }
        catch (JsonException) { return false; }
    }

    internal static bool IsBoundedRamTransition(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > 16 * 1024) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("schema", out JsonElement schema) &&
                schema.ValueKind == JsonValueKind.String &&
                schema.GetString() == CoreHlsSdkProjectCaptureAdapterV1.BoundedRamSchema;
        }
        catch (JsonException) { return false; }
    }

    internal static void ValidateBoundedRamTransition(ReadOnlySpan<byte> bytes, CoreHlsRootV1 root,
        CoreHlsIntentV1 intent)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
            JsonElement value = document.RootElement;
            string[] expectedFields = ["assemblyName", "clockPort", "initialBytes", "initialBytesSha256",
                "readDataPort", "schema", "sourcePath", "sourceSha256", "symbolSha256"];
            if (value.ValueKind != JsonValueKind.Object || HasDuplicateProperties(value) ||
                !expectedFields.ToHashSet(StringComparer.Ordinal).SetEquals(value.EnumerateObject().Select(p => p.Name)) ||
                Text(value, "schema") != CoreHlsSdkProjectCaptureAdapterV1.BoundedRamSchema ||
                Text(value, "assemblyName") is not { Length: > 0 and <= 512 } ||
                Text(value, "sourcePath") is not { Length: > 0 and <= 4096 } sourcePath ||
                sourcePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(p => p is "." or "..") ||
                !RamSha(Text(value, "sourceSha256")) || !RamSha(Text(value, "symbolSha256")) ||
                !PackedName(Text(value, "clockPort")) || !PackedName(Text(value, "readDataPort")) ||
                Text(value, "clockPort") == Text(value, "readDataPort") ||
                value.GetProperty("initialBytes").ValueKind != JsonValueKind.String ||
                value.GetProperty("initialBytesSha256").ValueKind != JsonValueKind.String ||
                root.ReturnType != "System.Byte" || root.GenericArity != 0 ||
                intent.ResultWidth != 8 || intent.Signedness != "unsigned" || intent.Overflow != "wrap" ||
                intent.LatencyCycles != 1 || intent.InitiationInterval != 1)
                throw new InvalidDataException("Bounded-RAM profile or contract is malformed.");
            byte[] initial;
            try { initial = Convert.FromBase64String(value.GetProperty("initialBytes").GetString()!); }
            catch (FormatException error) { throw new InvalidDataException("Bounded-RAM initial image is not base64.", error); }
            string initialSha = Text(value, "initialBytesSha256");
            if (initial.Length is < 2 or > 4096 || (initial.Length & (initial.Length - 1)) != 0 ||
                !StringComparer.Ordinal.Equals(Convert.ToBase64String(initial), value.GetProperty("initialBytes").GetString()) ||
                !RamSha(initialSha) || !StringComparer.Ordinal.Equals(initialSha, Convert.ToHexStringLower(SHA256.HashData(initial))))
                throw new InvalidDataException("Bounded-RAM initial image length or SHA-256 is invalid.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException or OverflowException)
        {
            throw new InvalidDataException("Malformed bounded-RAM transition contract.", ex);
        }
    }

    private static bool RamSha(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static void ValidatePackedTransition(ReadOnlySpan<byte> bytes, CoreHlsRootV1 root,
        CoreHlsIntentV1 intent)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 12 });
            JsonElement value = document.RootElement;
            if (value.ValueKind != JsonValueKind.Object || HasDuplicateProperties(value))
                throw new InvalidDataException("Malformed packed transition object.");
            string schema = Text(value, "schema");
            bool objectState = schema == "circuitweave.packed-transition/v3";
            bool individual = objectState || schema == "circuitweave.packed-transition/v2";
            HashSet<string> fieldsOnWire = new HashSet<string>(StringComparer.Ordinal)
                { "clockPort", "enablePort", "moduleName", "outputPorts", "resetPort", "schema", "selection", "semanticId" };
            fieldsOnWire.Add(individual ? "registerControls" : "resetBits");
            bool hasReturnPort = value.TryGetProperty("returnPort", out JsonElement returnPort);
            if (hasReturnPort) fieldsOnWire.Add("returnPort");
            bool nullSharedReset = individual && value.TryGetProperty("resetBits", out JsonElement resetNode) &&
                resetNode.ValueKind == JsonValueKind.Null;
            if (individual) fieldsOnWire.Add("resetBits");
            string? reset = individual ? null : Text(value, "resetBits");
            JsonElement controls = individual ? value.GetProperty("registerControls") : default;
            if ((!individual && schema != CoreHlsSdkProjectCaptureAdapterV1.PackedTransitionSchema) ||
                !fieldsOnWire.SetEquals(value.EnumerateObject().Select(p => p.Name)) ||
                (individual ? !nullSharedReset || controls.ValueKind != JsonValueKind.Object : !ResetBits(reset)) ||
                !PackedName(Text(value, "moduleName")) ||
                Text(value, "semanticId") is not { Length: > 0 and <= 128 } semanticId ||
                semanticId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) ||
                Text(value, "moduleName") != intent.ModuleName ||
                Text(value, "semanticId") != intent.SemanticId ||
                (hasReturnPort && (!objectState || root.ReturnType == "System.Void" ||
                    !PackedName(returnPort.ValueKind == JsonValueKind.String ? returnPort.GetString() : null))) ||
                (objectState && root.ReturnType != "System.Void" && !hasReturnPort) ||
                (!objectState && root.ReturnType != "System.Void") ||
                !PackedName(Text(value, "clockPort")) || !PackedName(Text(value, "resetPort")) ||
                !PackedName(Text(value, "enablePort")) ||
                (individual && controls.EnumerateObject().Count() > 16) ||
                !value.TryGetProperty("selection", out JsonElement selection) ||
                selection.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("outputPorts", out JsonElement outputPorts) ||
                outputPorts.ValueKind != JsonValueKind.Object ||
                selection.GetProperty("stateRefKind").GetString() != (objectState ? "None" : "Ref") ||
                (objectState ? Text(selection, "receiverDomain") != "NonNullSelectedPaths" :
                    selection.TryGetProperty("receiverDomain", out _)) ||
                Text(selection, "methodDocumentationId") is not { Length: > 2 and <= 2048 } documentationId ||
                Text(selection, "assemblyName") is not { Length: > 0 and <= 512 } ||
                Text(selection, "sourcePath") is not { Length: > 0 and <= 4096 } sourcePath ||
                Text(selection, "sourceSha256") is not { Length: 64 } sourceSha || !IsSha(sourceSha) ||
                selection.GetProperty("packedWidth").GetInt32() is < 1 or > 4096 ||
                selection.GetProperty("stateOrdinal").GetInt32() is < 0 ||
                selection.GetProperty("fields") is not { ValueKind: JsonValueKind.Array } fields ||
                fields.GetArrayLength() is < 1 or > 16 ||
                outputPorts.EnumerateObject().Count() != fields.GetArrayLength() ||
                root.GenericArity != 0 ||
                intent.ResultWidth != selection.GetProperty("packedWidth").GetInt32() ||
                intent.Signedness != "unsigned" || intent.Overflow != "wrap" ||
                intent.LatencyCycles != 1 || intent.InitiationInterval != 1)
                throw new InvalidDataException("Packed transition profile or contract is malformed.");
            int stateOrdinal = selection.GetProperty("stateOrdinal").GetInt32();
            if ((uint)stateOrdinal >= (uint)root.ParameterTypes.Count ||
                root.ParameterTypes.Count > 16)
                throw new InvalidDataException("Packed state formal is outside the root signature.");
            string[] parameters = root.ParameterTypes.ToArray();
            if (!objectState) parameters[stateOrdinal] += "@";
            string expectedMethod = "M:" + root.MetadataType + "." + root.Member +
                "(" + string.Join(",", parameters) + ")";
            if (!StringComparer.Ordinal.Equals(documentationId, expectedMethod))
                throw new InvalidDataException("Packed state selector differs from the request root.");
            HashSet<string> names = new HashSet<string>(StringComparer.Ordinal)
            {
                Text(value, "clockPort"), Text(value, "resetPort"), Text(value, "enablePort")
            };
            if (names.Count != 3)
                throw new InvalidDataException("Packed clock, reset and enable names must be distinct.");
            HashSet<string> enables = new HashSet<string>(StringComparer.Ordinal) { Text(value, "enablePort") };
            var occupied = new bool[selection.GetProperty("packedWidth").GetInt32()];
            foreach (JsonElement field in fields.EnumerateArray())
            {
                string name = Text(field, "fieldName");
                string physical = name.Replace(".", "__", StringComparison.Ordinal);
                int start = field.GetProperty("leastSignificantBit").GetInt32();
                int width = field.GetProperty("width").GetInt32();
                if (!PackedFieldPath(name) || !PackedName(physical) || !names.Add(physical) ||
                    width is < 1 or > 64 || start < 0 || start > occupied.Length - width ||
                    (!individual && field.GetProperty("width").GetInt32() != reset!.Length) ||
                    !outputPorts.TryGetProperty(name, out JsonElement output) ||
                    output.ValueKind != JsonValueKind.String || !PackedName(output.GetString()) ||
                    !names.Add(output.GetString()!))
                    throw new InvalidDataException("Packed field, reset width or output mapping is invalid.");
                Span<bool> slice = occupied.AsSpan(start, width);
                if (slice.Contains(true)) throw new InvalidDataException("Packed state fields overlap.");
                slice.Fill(true);
                if (individual && (!controls.TryGetProperty(name, out JsonElement control) ||
                    control.ValueKind != JsonValueKind.Object ||
                    control.EnumerateObject().Any(p => p.Name is not ("resetBits" or "enablePort")) ||
                    Text(control, "resetBits") is not { } bits || !ResetBits(bits) ||
                    bits.Length != field.GetProperty("width").GetInt32() ||
                    (control.TryGetProperty("enablePort", out JsonElement enable) && enable.ValueKind != JsonValueKind.Null &&
                     (enable.ValueKind != JsonValueKind.String || !PackedName(enable.GetString()) ||
                      enables.Add(enable.GetString()!) && !names.Add(enable.GetString()!)))))
                    throw new InvalidDataException("Packed register control is invalid.");
            }
            if (hasReturnPort && !names.Add(returnPort.GetString()!))
                throw new InvalidDataException("Packed return port must have a unique name.");
            if (individual && controls.EnumerateObject().Count() != fields.GetArrayLength())
                throw new InvalidDataException("Unexpected packed register controls.");

            static bool ResetBits(string? bits) => bits is { Length: > 0 and <= 64 } &&
                bits.All(c => c is '0' or '1');
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException or OverflowException)
        {
            throw new InvalidDataException("Malformed packed-transition contract.", ex);
        }
    }

    private static bool PackedName(string? value) => value is { Length: > 0 and <= 128 } &&
        (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static bool PackedFieldPath(string? value) => value is { Length: > 0 and <= 128 } &&
        value.Split('.').All(PackedName);

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new InvalidDataException("Missing packed transition field " + property + ".");

    private static T Deserialize<T>(JsonElement element) =>
        JsonSerializer.Deserialize<T>(element, WireJson) ?? throw new InvalidDataException("Core request semantic identity is missing.");

    private static CoreHlsRootV1 Freeze(CoreHlsRootV1 root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (root.ParameterTypes is null || root.ParameterTypes.Count > 16)
            throw new InvalidDataException("Missing or excessive root parameter types.");
        return root with { ParameterTypes = Array.AsReadOnly(root.ParameterTypes.ToArray()) };
    }

    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in element.EnumerateArray())
                if (HasDuplicateProperties(item)) return true;
        return false;
    }
}

/// <summary>Initial request and reusable immutable compiler snapshot from one capture adaptation.</summary>
public sealed record CoreHlsSnapshotBindingV1(
    byte[] RequestBytes, string RequestSha256, CoreHlsRequestArtifactV2 Artifact,
    CoreHlsCompilationSnapshotV1 Snapshot);

/// <summary>Host-supplied run identity and the two independently computed pins. No capture attestation.</summary>
public sealed record CoreHlsCaptureRunEvidenceV1
{
    internal CoreHlsCaptureRunEvidenceV1(string runId, string cscLogSha256,
        string compilerSha256, string responseSha256, string targetInputReceiptSha256,
        string projectSha256, string configuration, string targetFramework, string sdkVersion,
        string buildRunId, string nodeKey, bool responseBytesRechecked)
    {
        RunId = runId;
        CscLogSha256 = cscLogSha256;
        CompilerSha256 = compilerSha256;
        ResponseSha256 = responseSha256;
        TargetInputReceiptSha256 = targetInputReceiptSha256;
        ProjectSha256 = projectSha256;
        Configuration = configuration;
        TargetFramework = targetFramework;
        SdkVersion = sdkVersion;
        BuildRunId = buildRunId;
        NodeKey = nodeKey;
        ResponseBytesRechecked = responseBytesRechecked;
    }

    public string RunId { get; }
    public string CscLogSha256 { get; }
    public string CompilerSha256 { get; }
    public string ResponseSha256 { get; }
    public string TargetInputReceiptSha256 { get; }
    public string ProjectSha256 { get; }
    public string Configuration { get; }
    public string TargetFramework { get; }
    public string SdkVersion { get; }
    public string BuildRunId { get; }
    public string NodeKey { get; }
    public bool ResponseBytesRechecked { get; }
    // Derived only from the hashed target receipt. No additional receipt wire fields.
    internal string? GeneratedReceiptSha256 { get; init; }
    internal string? ProbeSha256 { get; init; }
    internal bool TreeExitConfirmed { get; init; }
    internal string? ProjectPath { get; init; }
    internal string? AssetsPath { get; init; }
    internal string? AssetsSha256 { get; init; }
    internal IReadOnlyList<(string Sha256, long ByteLength)> AnalyzerPins { get; init; } = [];
    internal IReadOnlyList<(string Path, string Sha256, long Bytes)> FinalAnalyzerDependencies { get; init; } = [];
}

/// <summary>Content identities only. Does not confer lease or Csc evidence.</summary>
public sealed record CoreHlsProjectRetentionV1(string ProjectId, string SnapshotSha256,
    string CaptureSha256, string CompilerGraphSha256);
/// <summary>A root in the Host stage store, keyed by its stage and normalized stage key.</summary>
public sealed record CoreHlsCompilerStageRootV1(string Stage, string StageKeySha256, string ArtifactSha256, bool WorkspaceOwned = false);

/// <summary>In-process record of one retention operation. No signer, lease or publication rights.</summary>
public sealed class CoreHlsVariantRetentionV1
{
    public CoreHlsProjectRetentionV1 Source { get; }
    public CoreHlsProjectRetentionV1 Variant { get; }
    public IReadOnlyList<CoreHlsCompilerStageRootV1> Roots { get; }

    /// <summary>Identity of this retention, never a bearer credential or a content digest.</summary>
    public Guid RetentionId { get; }
    internal object Scope { get; }
    internal CoreHlsVariantRetentionV1(object scope, CoreHlsProjectRetentionV1 source, CoreHlsProjectRetentionV1 variant,
        CoreHlsCompilerStageRootV1[] roots, Guid retentionId)
    {
        RetentionId = retentionId;
        Scope = scope;
        Source = source;
        Variant = variant;
        Roots = Array.AsReadOnly(roots);
    }
}

/// <summary>Discovery counters exclude subsequent Core manifest opens and payload decoding.</summary>
public sealed record CoreHlsCheckpointSelectionV1(IReadOnlyList<CoreHlsCompilerStageRootV1> Roots,
    int RootLookups, int CachedRootEdges, int EnvelopesRead, long EnvelopeBytes, int SharedEdges)
{
    public int PrefixMisses => RootLookups - CachedRootEdges;
    public int ReusedEdgeDecodes { get; internal init; }
}

/// <summary>Immutable on disk. The address covers both payload and dependency edges.</summary>
public sealed record CoreHlsCompilerStageArtifactV1(byte[] Payload, string[] Dependencies)
{
    public string ComputeSha256() => ComputeSha256(default);
    public string ComputeSha256(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CaptureWorkspace.ValidateStage(this);
        return CoreCSharpHlsRequestV2.EncodeStage(this, CaptureWorkspace.MaxStageBytes, token, digestOnly: true).Digest;
    }
}


public sealed record CoreHlsCaptureRunV1(string RunId, string CaptureSha256, string SnapshotSha256, Guid LeaseId)
{
    public CoreHlsCaptureRunEvidenceV1? Evidence { get; init; }
    // Per-run diagnostic evidence. Never included in the reusable semantic snapshot.
    public HardwareBridgeCscFileIoObservationResultV2? FileObservation { get; internal init; }
    public IReadOnlyList<CoreHlsNodeObservationV1> ReferencedNodeObservations { get; internal init; } = [];
}

/// <summary>Request bytes belong to the caller. Their digest is independent of the run identifier.</summary>
public sealed record CoreHlsCompilationRequestV1(CoreHlsCaptureRunV1 Run, byte[] RequestBytes,
    string RequestSha256, CoreHlsRequestArtifactV2 Artifact)
{
    // Public DTOs and record copies are not proof that the store issued this
    // request for this run. Keep the association local, outside the wire digest.
    private sealed record SnapshotSlice(int Start, int End, string Digest);
    private sealed record Pin(CoreHlsCaptureRunV1 Run, string Digest, CoreHlsRequestArtifactV2 Artifact, byte[] Bytes,
        WeakReference<CoreHlsSnapshotStoreV1> Owner)
    {
        internal SnapshotSlice? Slice;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreHlsCompilationRequestV1, Pin> IssuedOwners = new();

    internal static CoreHlsCompilationRequestV1 Issue(CoreHlsSnapshotStoreV1 owner, CoreHlsCaptureRunV1 run, byte[] bytes,
        string digest, CoreHlsRequestArtifactV2 artifact)
    {
        CoreHlsCompilationRequestV1 request = new CoreHlsCompilationRequestV1(run, bytes, digest, artifact);
        IssuedOwners.Add(request, new(run, digest, artifact, bytes, new(owner)));
        return request;
    }

    // Transport bytes may outlive the session. Deriving a new transition
    // requires an issued run that is still live in its originating store.
    internal void RequireLiveOwner()
    {
        RequireIssued();
        if (!IssuedOwners.TryGetValue(this, out Pin? pin) || !pin.Owner.TryGetTarget(out CoreHlsSnapshotStoreV1? store))
            throw new InvalidDataException("CWHLS3001: reacquire the request through the workspace authority.");
        store.CheckLiveOwner(Run);
    }

    private bool IsIssued => IssuedOwners.TryGetValue(this, out Pin? pin) &&
        ReferenceEquals(pin.Run, Run) && ReferenceEquals(pin.Artifact, Artifact) &&
        ReferenceEquals(pin.Bytes, RequestBytes) && pin.Digest == RequestSha256 &&
        Artifact.RequestSha256 == RequestSha256 && Artifact.UpstreamCaptureSha256 == Run.CaptureSha256;
    internal void RequireIssued(CancellationToken token = default)
    {
        RequireIssuedOwner();
        if (!CoreHlsCaptureBindingReceiptV1.MatchesRequest(RequestBytes, RequestSha256, token))
            throw new InvalidDataException("CWHLS3001: issued request bytes changed.");
    }

    // For paths that immediately hash their own frozen copy or verify the
    // request in the receipt codec. Object identity alone cannot pin a byte[].
    internal void RequireIssuedOwner()
    {
        if (!IsIssued)
            throw new InvalidDataException("CWHLS3001: request does not belong to this capture run.");
    }

    internal static byte[] CopyPinned(ReadOnlyMemory<byte> source, string pin, int limit, string label,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.IsEmpty || source.Length > limit || pin is not { Length: 64 } || !pin.All(char.IsAsciiHexDigit))
            throw new InvalidDataException($"Invalid {label} size or SHA-256 pin.");
        byte[] owned = GC.AllocateUninitializedArray<byte>(source.Length);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int chunk = 64 * 1024;
        for (int offset = 0; offset < owned.Length; offset += chunk)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> block = owned.AsSpan(offset, Math.Min(chunk, owned.Length - offset));
            source.Span.Slice(offset, block.Length).CopyTo(block);
            hash.AppendData(block);
        }
        token.ThrowIfCancellationRequested();
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(pin)))
            throw new InvalidDataException($"{label} bytes differ from the supplied SHA-256 pin.");
        return owned;
    }

    /// <summary>
    /// Freeze the independently pinned executor document for Core --root-sandbox-request.
    /// Core still validates canonical encoding, computed digest, signer, isolation and freshness.
    /// The stream owns its bytes and cannot expose a writable buffer.
    /// </summary>
    public Stream OpenRootSandboxRequest(ReadOnlyMemory<byte> document, string expectedDocumentSha256,
        CancellationToken token = default)
    {
        RequireIssuedOwner();
        var request = CopyPinned(RequestBytes, RequestSha256, CoreCSharpHlsRequestV2.MaxRequestBytes,
            "Core request", token);
        using JsonDocument parsed = JsonDocument.Parse(request, new JsonDocumentOptions
            { MaxDepth = 32, AllowDuplicateProperties = false });
        JsonElement root = parsed.RootElement;
        JsonElement node = root.GetProperty("snapshot");
        if (!root.GetProperty("captureSha256").ValueEquals(Run.CaptureSha256) ||
            !node.TryGetProperty("generatorInputs", out JsonElement inputs) ||
            inputs.GetProperty("analyzers").GetArrayLength() == 0 ||
            !node.TryGetProperty("generatorAttestation", out JsonElement signed) ||
            !string.Equals(signed.GetProperty("requestDocumentSha256").GetString(),
                expectedDocumentSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CWHLS1017: missing or mismatched signed root observation.");
        var bytes = CopyPinned(document, expectedDocumentSha256, 768 * 1024 * 1024,
            "CWHLS1017: root sandbox document", token);
        ValidateSandboxDocument(bytes, signed.GetProperty("requestDigest").GetString()!, token);
        MatchSandboxFiles(node, inputs, bytes, root.GetProperty("configuration").GetString()!, token);
        return new MemoryStream(bytes, writable: false);
    }

    /// <summary>Package canonical executor documents in caller-specified order.
    /// Each document and the exact transport must have separate host approval.</summary>
    public Stream AssembleGeneratorRequestPins(
        IReadOnlyList<(string Sha256, ReadOnlyMemory<byte> Document)> approvedDocuments,
        string expectedInventorySha256, string expectedRequestSha256, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(approvedDocuments);
        RequireIssuedOwner();
        if (approvedDocuments.Count is < 1 or > 256 ||
            expectedInventorySha256 is not { Length: 64 } || !expectedInventorySha256.All(char.IsAsciiHexDigit) ||
            expectedRequestSha256 is not { Length: 64 } || !expectedRequestSha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("CWHLS1017: invalid executor document count or approval pin.");
        using MemoryStream transport = new MemoryStream();
        using (Utf8JsonWriter writer = new Utf8JsonWriter(transport))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "circuitweave.csharp-hls-generator-request-pins/v1");
            writer.WriteStartArray("requests");
            int rows = 0;
            foreach ((string? pin, ReadOnlyMemory<byte> document) in approvedDocuments)
            {
                token.ThrowIfCancellationRequested();
                if (++rows > 256 || document.Length is < 2 or > 16 * 1024 * 1024 ||
                    pin is not { Length: 64 } || !pin.All(char.IsAsciiHexDigit) ||
                    writer.BytesCommitted + writer.BytesPending +
                    ((document.Length + 2L) / 3 * 4) > 32 * 1024 * 1024)
                    throw new InvalidDataException("CWHLS1017: generator inventory exceeds CLI bounds.");
                var bytes = CopyPinned(document, pin, 16 * 1024 * 1024, "CWHLS1017: executor document", token);
                writer.WriteStartObject();
                writer.WriteString("sha256", pin.ToLowerInvariant());
                writer.WriteBase64String("base64", bytes);
                writer.WriteEndObject();
                writer.Flush();
            }
            if (rows != approvedDocuments.Count)
                throw new InvalidDataException("CWHLS1017: inconsistent executor document inventory.");
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return OpenGeneratorRequestPins(transport.GetBuffer().AsMemory(0, checked((int)transport.Length)),
            expectedInventorySha256, expectedRequestSha256, token);
    }

    /// <summary>Freeze the independently approved Core CLI inventory. The host supplies both
    /// pins. This check does not authenticate signatures or replace Core's semantic comparison.</summary>
    public Stream OpenGeneratorRequestPins(ReadOnlyMemory<byte> inventory, string expectedInventorySha256,
        string expectedRequestSha256, CancellationToken token = default)
    {
        const string error = "CWHLS1017: ";
        RequireIssuedOwner();
        var bytes = CopyPinned(inventory, expectedInventorySha256, 32 * 1024 * 1024, error + "generator inventory", token);
        var request = CopyPinned(RequestBytes, expectedRequestSha256, CoreCSharpHlsRequestV2.MaxRequestBytes,
            error + "Core request", token);
        if (!string.Equals(expectedRequestSha256, RequestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(error + "request identity mismatch.");
        using JsonDocument pinned = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        JsonElement envelope = pinned.RootElement;
        if (envelope.ValueKind != JsonValueKind.Object || envelope.EnumerateObject().Count() != 2 ||
            !envelope.TryGetProperty("schema", out JsonElement schema) || schema.ValueKind != JsonValueKind.String ||
            schema.GetString() != "circuitweave.csharp-hls-generator-request-pins/v1" ||
            !envelope.TryGetProperty("requests", out JsonElement rows) || rows.ValueKind != JsonValueKind.Array ||
            rows.GetArrayLength() is < 1 or > 256)
            throw new InvalidDataException(error + "invalid generator inventory.");
        Dictionary<string, byte[]> documents = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 2 ||
                !row.TryGetProperty("sha256", out JsonElement sha) || sha.ValueKind != JsonValueKind.String ||
                sha.GetString() is not { Length: 64 } pin || !pin.All(char.IsAsciiHexDigit) ||
                !row.TryGetProperty("base64", out JsonElement content) || content.ValueKind != JsonValueKind.String)
                throw new InvalidDataException(error + "invalid document row.");
            string encoded = content.GetString()!;
            if (encoded.Length is < 4 or > ((16 * 1024 * 1024 + 2) / 3 * 4))
                throw new InvalidDataException(error + "encoded document exceeds bounds.");
            if (!content.TryGetBytesFromBase64(out var document) ||
                document.Length is < 2 or > 16 * 1024 * 1024 ||
                !string.Equals(Convert.ToBase64String(document), encoded, StringComparison.Ordinal) ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(document)), pin, StringComparison.OrdinalIgnoreCase) ||
                !documents.TryAdd(pin, document))
                throw new InvalidDataException(error + "duplicate, oversized or unpinned document.");
        }
        using JsonDocument parsed = JsonDocument.Parse(request, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        JsonElement root = parsed.RootElement;
        if (root.GetProperty("captureSha256").GetString() != Run.CaptureSha256)
            throw new InvalidDataException(error + "capture identity mismatch.");
        HashSet<string> receipts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int remaining = 257;
        Visit(root.GetProperty("snapshot"), 0);
        if (documents.Count != 0) throw new InvalidDataException(error + "unreferenced generator document.");
        token.ThrowIfCancellationRequested();
        return new MemoryStream(bytes, writable: false);

        void Visit(JsonElement node, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 6 || --remaining < 0) throw new InvalidDataException(error + "graph bound exceeded.");
            bool analyzers = node.TryGetProperty("generatorInputs", out JsonElement inputs) &&
                inputs.GetProperty("analyzers").GetArrayLength() > 0;
            bool signed = node.TryGetProperty("generatorAttestation", out JsonElement attestation);
            bool observed = node.TryGetProperty("generatorObservation", out JsonElement observation);
            int count = node.TryGetProperty("generatedSources", out JsonElement outputs) ? outputs.GetArrayLength() : 0;
            if (analyzers != signed || (!signed && (observed || count != 0)))
                throw new InvalidDataException(error + "missing or unexpected node evidence.");
            if (signed)
            {
                if (attestation.GetProperty("requestDocumentSha256").GetString() is not { } pin ||
                    !documents.Remove(pin, out var document) ||
                    attestation.GetProperty("isolationReceiptSha256").GetString() is not { Length: 64 } receipt ||
                    !receipt.All(char.IsAsciiHexDigit) || !receipts.Add(receipt) ||
                    attestation.GetProperty("generatedSourceCount").GetInt32() != count ||
                    (count == 0 ? !observed || observation.GetProperty("generatedSourceCount").GetInt32() != 0 : observed) ||
                    attestation.GetProperty("requestDigest").GetString() is not { Length: 64 } digest ||
                    !digest.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException(error + "missing, reused or inconsistent node receipt.");
                ValidateSandboxDocument(document, digest, token);
                string configuration = (depth == 0 ? root : node).GetProperty("configuration").GetString()!;
                MatchSandboxFiles(node, inputs, document, configuration, token);
            }
            if (node.TryGetProperty("projectReferences", out JsonElement children))
                foreach (JsonElement child in children.EnumerateArray()) Visit(child, depth + 1);
        }
    }

    // Compare the executor's original bytes before forwarding the inventory.
    // Core remains responsible for canonical encoding, signed
    // execution, request digest, manifest semantics and trust policy.
    private static void MatchSandboxFiles(JsonElement node, JsonElement inputs, byte[] document,
        string configuration, CancellationToken token)
    {
        const string error = "CWHLS1017: sandbox inventory mismatch for ";
        using JsonDocument parsed = JsonDocument.Parse(document, new JsonDocumentOptions
            { AllowDuplicateProperties = false, MaxDepth = 16 });
        JsonElement sandbox = parsed.RootElement;
        MatchGeneratorProfile(node, sandbox.GetProperty("profile"), configuration);
        string root = node.GetProperty("sourceRoot").GetString()!;
        char separator = !root.StartsWith('/') && root.Contains('\\') ? '\\' : '/';
        StringComparison comparison = !root.StartsWith('/') && root.Contains(':')
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string Virtual(string path) => root.TrimEnd('/', '\\') + separator + path.Replace('/', separator);
        static string PathOf(JsonElement file) => file.GetProperty("path").GetString()!;
        void MatchBytes(JsonElement expected, JsonElement blob, string role)
        {
            token.ThrowIfCancellationRequested();
            // Both inputs are independently pinned. Compare the canonical Base64
            // to the already verified file without allocating a second decoded image.
            if (blob.GetPropertyCount() != 4 ||
                !JsonElement.DeepEquals(expected.GetProperty("sha256"), blob.GetProperty("sha256")) ||
                !JsonElement.DeepEquals(expected.GetProperty("base64"), blob.GetProperty("bytes")))
                throw new InvalidDataException(error + role);
        }

        HashSet<string> generated = new HashSet<string>(StringComparer.Ordinal);
        if (node.TryGetProperty("generatedSources", out JsonElement outputs))
            foreach (JsonElement file in outputs.EnumerateArray())
                if (!generated.Add(PathOf(file))) throw new InvalidDataException(error + "generated sources");
        SortedDictionary<string, JsonElement> dependencies = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        // Core's AddProjectReferenceImages appends one emitted image for every
        // descendant of this node, ordered by ProjectId, after metadataReferences.
        // These are observer inputs, never a substitute for captured Csc outputs.
        SortedDictionary<string, string> projects = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void CollectProjects(JsonElement parent)
        {
            if (!parent.TryGetProperty("projectReferences", out JsonElement children)) return;
            foreach (JsonElement child in children.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (projects.Count >= 64 || !projects.TryAdd(child.GetProperty("projectId").GetString()!,
                        child.GetProperty("assemblyName").GetString()!))
                    throw new InvalidDataException(error + "project reference graph");
                CollectProjects(child);
            }
        }
        CollectProjects(node);
        foreach (string kind in new[] { "sources", "references" })
        {
            JsonElement files = node.GetProperty(kind == "sources" ? "sources" : "metadataReferences");
            Dictionary<string, JsonElement> aliases = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> remaining = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement file in files.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string path = PathOf(file);
                if (kind == "sources" && generated.Remove(path)) continue;
                if (!remaining.Add(path) || !aliases.TryAdd(path, file) ||
                    !aliases.TryAdd(kind == "sources" ? Virtual(path) : "references/" + path, file))
                    throw new InvalidDataException(error + kind);
                if (kind == "references" && path.StartsWith("refs/packages/", StringComparison.Ordinal))
                    dependencies.Add("analyzer-dependencies/" + path[5..], file);
            }
            JsonElement blobs = sandbox.GetProperty(kind);
            int ordinary = remaining.Count;
            long imageBudget = 128L * 1024 * 1024;
            if (blobs.GetArrayLength() != ordinary + (kind == "references" ? projects.Count : 0))
                throw new InvalidDataException(error + kind + " count");
            int ordinal = 0;
            JsonElement.ArrayEnumerator inventory = blobs.EnumerateArray();
            while (ordinal < ordinary && inventory.MoveNext())
            {
                JsonElement blob = inventory.Current;
                if (!aliases.TryGetValue(blob.GetProperty("virtualPath").GetString()!, out JsonElement file) ||
                    !remaining.Remove(PathOf(file))) throw new InvalidDataException(error + kind);
                if (!blob.GetProperty("sandboxRelativePath").ValueEquals(kind + "/" + PathOf(file)))
                    throw new InvalidDataException(error + kind + " sandbox path");
                MatchBytes(file, blob, kind);
                ordinal++;
            }
            if (remaining.Count != 0 || generated.Count != 0) throw new InvalidDataException(error + kind);
            if (kind == "references")
                foreach ((string? id, string? assembly) in projects)
                {
                    token.ThrowIfCancellationRequested();
                    string path = "references/project-references/" + id + ".dll";
                    if (aliases.ContainsKey(path) || !inventory.MoveNext())
                        throw new InvalidDataException(error + "ambiguous project image " + id);
                    imageBudget -= MatchProjectImage(inventory.Current, path, assembly, imageBudget, token);
                }
        }
        if (inputs.TryGetProperty("analyzerDependencies", out JsonElement captured))
            foreach (JsonElement file in captured.EnumerateArray())
                if (!dependencies.TryAdd(PathOf(file), file)) throw new InvalidDataException(error + "duplicate dependency");
        JsonElement observed = sandbox.GetProperty("analyzerDependencies");
        if (observed.GetArrayLength() != dependencies.Count) throw new InvalidDataException(error + "dependencies");
        int index = 0;
        foreach ((string? path, JsonElement file) in dependencies)
        {
            JsonElement blob = observed[index++];
            if (!blob.GetProperty("sandboxRelativePath").ValueEquals(path) ||
                !blob.GetProperty("virtualPath").ValueEquals(path))
                throw new InvalidDataException(error + "dependency order");
            MatchBytes(file, blob, "dependency");
        }
        foreach (string kind in new[] { "analyzers", "additionalFiles", "analyzerConfigs", "embeddedFiles" })
        {
            Dictionary<string, JsonElement> remaining = inputs.GetProperty(kind).EnumerateArray().ToDictionary(PathOf, StringComparer.Ordinal);
            foreach (JsonElement blob in sandbox.GetProperty(kind).EnumerateArray())
            {
                string path = blob.GetProperty("sandboxRelativePath").GetString()!;
                if (!remaining.Remove(path, out JsonElement file))
                    throw new InvalidDataException(error + kind);
                string expected = kind == "analyzers" ? path : Virtual(path[(path.IndexOf('/') + 1)..]);
                if (!string.Equals(expected, blob.GetProperty("virtualPath").GetString(), comparison))
                    throw new InvalidDataException(error + kind + " virtual path");
                MatchBytes(file, blob, kind);
            }
            if (remaining.Count != 0) throw new InvalidDataException(error + kind);
        }
    }

    private static int MatchProjectImage(JsonElement blob, string path, string assembly, long remaining, CancellationToken token)
    {
        // Same per-image and aggregate limits as Core BuildProjectGraph.
        int limit = (int)Math.Min(remaining, 32 * 1024 * 1024);
        const string error = "CWHLS1017: invalid pinned generator project image ";
        JsonElement encoded = blob.GetProperty("bytes");
        if (blob.GetPropertyCount() != 4 || !blob.GetProperty("sandboxRelativePath").ValueEquals(path) ||
            !blob.GetProperty("virtualPath").ValueEquals(path) ||
            !encoded.TryGetBytesFromBase64(out var image) || image.Length == 0 || image.Length > limit)
            throw new InvalidDataException(error + path);
        using MemoryStream stream = new MemoryStream(image, writable: false);
        var digest = SHA256.HashDataAsync(stream, token).GetAwaiter().GetResult();
        if (!blob.GetProperty("sha256").ValueEquals(Convert.ToHexStringLower(digest)))
            throw new InvalidDataException(error + path);
        stream.Position = 0;
        try
        {
            using PEReader pe = new PEReader(stream);
            MetadataReader metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly || metadata.GetString(metadata.GetAssemblyDefinition().Name) != assembly ||
                metadata.GetGuid(metadata.GetModuleDefinition().Mvid) == Guid.Empty)
                throw new InvalidDataException(error + path);
        }
        catch (BadImageFormatException ex) { throw new InvalidDataException(error + path, ex); }
        return image.Length;
    }

    private static void MatchGeneratorProfile(JsonElement node, JsonElement blob, string configuration)
    {
        const string error = "CWHLS1017: generator compiler profile differs from the frozen project.";
        // The current Core manifest reader only admits disable. Do not bind a
        // disable profile to a nullable-enabled compilation even if signed.
        if (node.TryGetProperty("nullableMode", out JsonElement nullable) && !nullable.ValueEquals("disable"))
            throw new InvalidDataException("CWHLS1017: the Core generator manifest reader requires nullableMode=disable.");
        if (blob.GetPropertyCount() != 4 || !blob.GetProperty("sandboxRelativePath").ValueEquals("profile/csc.json") ||
            !blob.GetProperty("virtualPath").ValueEquals("profile/csc.json") ||
            !blob.GetProperty("bytes").TryGetBytesFromBase64(out var bytes) ||
            Convert.ToHexStringLower(SHA256.HashData(bytes)) != blob.GetProperty("sha256").GetString())
            throw new InvalidDataException(error);
        using JsonDocument document = JsonDocument.Parse(bytes,
            new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
        JsonElement profile = document.RootElement;
        string output = node.TryGetProperty("outputType", out JsonElement kind) && kind.ValueEquals("Exe") ? "exe" : "dll";
        string language = node.TryGetProperty("languageVersion", out JsonElement version) ? version.GetString()! : "15.0";
        if (profile.ValueKind != JsonValueKind.Object || profile.EnumerateObject().Count() != 14 ||
            !profile.GetProperty("schema").ValueEquals("circuitweave.roslyn-generator-profile/v3") ||
            !profile.GetProperty("assemblyName").ValueEquals(node.GetProperty("assemblyName").GetString()) ||
            !profile.GetProperty("outputKind").ValueEquals(output) ||
            configuration is not ("Debug" or "Release") ||
            !profile.GetProperty("optimizationLevel").ValueEquals(configuration == "Debug" ? "debug" : "release") ||
            !profile.GetProperty("deterministic").GetBoolean() || profile.GetProperty("allowUnsafe").GetBoolean() ||
            !profile.GetProperty("languageVersion").ValueEquals(language) ||
            !profile.GetProperty("documentationMode").ValueEquals("parse") ||
            !profile.GetProperty("sourceKind").ValueEquals("regular") ||
            !profile.GetProperty("sourceEncoding").ValueEquals("utf-8") ||
            !profile.GetProperty("nullableMode").ValueEquals("disable") ||
            profile.GetProperty("checkOverflow").GetBoolean() || profile.GetProperty("features").GetArrayLength() != 0 ||
            !JsonElement.DeepEquals(profile.GetProperty("defines"), node.GetProperty("defines")))
            throw new InvalidDataException(error);
    }

    private static void ValidateSandboxDocument(byte[] bytes, string digest, CancellationToken token)
    {
        Utf8JsonReader header = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 16 });
        if (!header.Read() || header.TokenType != JsonTokenType.StartObject ||
            !header.Read() || header.TokenType != JsonTokenType.PropertyName || !header.ValueTextEquals("schema"u8) ||
            !header.Read() || header.TokenType != JsonTokenType.String ||
            !header.ValueTextEquals("circuitweave.roslyn-generator-sandbox-request-document/v2"u8) ||
            !header.Read() || header.TokenType != JsonTokenType.PropertyName || !header.ValueTextEquals("requestDigest"u8) ||
            !header.Read() || header.TokenType != JsonTokenType.String || !header.ValueTextEquals(digest))
            throw new InvalidDataException("CWHLS1017: incompatible sandbox document or digest.");
        long remaining = 512L << 20;
        foreach (string field in new[] { "profile", "sources", "references", "analyzers", "analyzerDependencies",
                     "additionalFiles", "analyzerConfigs", "embeddedFiles", "roslyn", "runtime", "driver", "limits" })
        {
            token.ThrowIfCancellationRequested();
            JsonTokenType kind = field is "profile" or "roslyn" or "runtime" or "driver" or "limits"
                ? JsonTokenType.StartObject : JsonTokenType.StartArray;
            if (!header.Read() || header.TokenType != JsonTokenType.PropertyName || !header.ValueTextEquals(field) ||
                !header.Read() || header.TokenType != kind)
                throw new InvalidDataException($"CWHLS1017: missing or incompatible sandbox field {field}.");
            if (field == "profile") CheckBlob(ref header, 1, ref remaining);
            else if (kind == JsonTokenType.StartArray)
            {
                (int maxCount, int maxMiB) = field switch
                {
                    "sources" => (2048, 16), "references" => (2048, 64),
                    "analyzers" => (256, 64), "analyzerDependencies" => (2048, 32),
                    "analyzerConfigs" => (256, 4), "additionalFiles" => (2048, 16),
                    "embeddedFiles" => (256, 16), _ => throw new InvalidDataException(field)
                };
                int count = 0;
                while (header.Read() && header.TokenType != JsonTokenType.EndArray)
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > maxCount || header.TokenType != JsonTokenType.StartObject)
                        throw new InvalidDataException("CWHLS1017: invalid sandbox collection " + field);
                    CheckBlob(ref header, maxMiB, ref remaining);
                }
                if (header.TokenType != JsonTokenType.EndArray || count == 0 && field is ("sources" or "references"))
                    throw new InvalidDataException("CWHLS1017: incomplete sandbox collection " + field);
            }
            else header.Skip();
        }
        if (!header.Read() || header.TokenType != JsonTokenType.EndObject || header.Read())
            throw new InvalidDataException("CWHLS1017: unexpected sandbox document fields.");
        token.ThrowIfCancellationRequested();

        // Bound canonical v2 blobs before allocating a DOM or decoding PE data.
        static void CheckBlob(ref Utf8JsonReader reader, int maxMiB, ref long remaining)
        {
            ReadField(ref reader, "sandboxRelativePath"u8);
            ReadField(ref reader, "virtualPath"u8);
            ReadField(ref reader, "sha256"u8);
            ReadField(ref reader, "bytes"u8);
            if (reader.ValueIsEscaped || !System.Buffers.Text.Base64.IsValid(reader.ValueSpan, out int length) ||
                length > (maxMiB << 20) || (remaining -= length) < 0 ||
                !reader.Read() || reader.TokenType != JsonTokenType.EndObject)
                throw new InvalidDataException("CWHLS1017: malformed or oversized sandbox blob.");
        }

        static void ReadField(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals(name) ||
                !reader.Read() || reader.TokenType != JsonTokenType.String)
                throw new InvalidDataException("CWHLS1017: incompatible canonical sandbox blob fields.");
        }
    }

    /// <summary>
    /// Exports an envelope for Core's --snapshot-input adapter. The sink stores the
    /// exact JSON value once by SHA-256. Neither paths nor lease authority cross the wire.
    /// </summary>
    public byte[] ExportSnapshotAddressed(Action<string, ReadOnlyMemory<byte>> retain,
        CancellationToken token = default) => ExportSnapshotCore(retain, null, token);

    /// <summary>Host transport for an independently reviewed scalar. The Host
    /// owns both leases until the consumer drains. A sink stores bytes only.</summary>
    public byte[] ExportApprovedSnapshotAddressed(CoreHlsCaptureEngineV1.InputLease inputs,
        Action<string, ReadOnlyMemory<byte>> retain, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        token.ThrowIfCancellationRequested();
        inputs.CheckLive();
        RequireIssuedOwner();
        if (inputs.Approval?.ScalarRequestSha256 != RequestSha256 ||
            !IssuedOwners.TryGetValue(this, out Pin? pin) || !pin.Owner.TryGetTarget(out CoreHlsSnapshotStoreV1? owner))
            throw new InvalidDataException("CWHLS3001: missing approved scalar or snapshot lease.");
        owner.CheckLiveOwner(Run);
        var envelope = ExportSnapshotCore(retain, pin, token);
        owner.CheckLiveOwner(Run);
        inputs.CheckLive();
        token.ThrowIfCancellationRequested();
        return envelope;
    }

    private byte[] ExportSnapshotCore(Action<string, ReadOnlyMemory<byte>> retain, Pin? pin, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(retain);
        token.ThrowIfCancellationRequested();
        RequireIssuedOwner();
        if (RequestSha256 is not { Length: 64 } || !RequestSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Expected a canonical request SHA-256 pin.");
        byte[] owned = CopyPinned(RequestBytes, RequestSha256, CoreCSharpHlsRequestV2.MaxRequestBytes,
            "Core request", token);
        // Only offsets and the raw transport digest survive. No mutable graph
        // bytes or additional authority are retained by the cache.
        SnapshotSlice? slice = pin is null ? null : Volatile.Read(ref pin.Slice);
        if (slice is null)
        {
            slice = LocateSnapshot(owned, token);
            if (pin is not null) Interlocked.CompareExchange(ref pin.Slice, slice, null);
        }
        byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "circuitweave.snapshot-addressed-request/v1",
            requestSha256 = RequestSha256, graphSha256 = slice.Digest, graphBytes = slice.End - slice.Start,
            prefix = owned.AsMemory(0, slice.Start), suffix = owned.AsMemory(slice.End)
        });
        token.ThrowIfCancellationRequested();
        retain(slice.Digest, owned.AsMemory(slice.Start, slice.End - slice.Start));
        token.ThrowIfCancellationRequested();
        return envelope;
    }

    private static SnapshotSlice LocateSnapshot(byte[] owned, CancellationToken token)
    {
        Utf8JsonReader reader = new Utf8JsonReader(owned, new JsonReaderOptions { MaxDepth = 32 });
        int start = -1, end = -1;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName ||
                !reader.ValueTextEquals("snapshot")) continue;
            if (start >= 0 || !reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException("Expected a unique compiler input graph.");
            start = checked((int)reader.TokenStartIndex);
            // Skip() would scan the entire compiler graph without observing cancellation.
            while (reader.Read() && !(reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.EndObject))
                token.ThrowIfCancellationRequested();
            if (reader.TokenType != JsonTokenType.EndObject)
                throw new InvalidDataException("Incomplete compiler input graph.");
            end = checked((int)reader.BytesConsumed);
        }
        if (start < 0 || start + owned.Length - end > 3 * 1024 * 1024)
            throw new InvalidDataException("Missing or oversized snapshot envelope.");
        ReadOnlyMemory<byte> graph = owned.AsMemory(start, end - start);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < graph.Length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(graph.Span.Slice(offset, Math.Min(65536, graph.Length - offset)));
        }
        return new(start, end, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
    public CoreHlsCaptureBindingReceiptV1 CreateCaptureBindingReceipt() =>
        CoreHlsCaptureBindingReceiptV1.Create(this);

    public (byte[] Bytes, string Sha256) ExportCaptureBindingReceipt() =>
        CreateCaptureBindingReceipt().ExportWire();

    /// <summary>Stable binding to the observed Csc run. Lease IDs never participate in content hashes.</summary>
    public string? CaptureBindingSha256 => !IsIssued || Run.Evidence is null ||
        !CoreHlsCaptureBindingReceiptV1.MatchesRequest(RequestBytes, RequestSha256) ? null :
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = "hardwarebridge/csc-request-binding/v1", Run.RunId, Run.CaptureSha256,
            Run.SnapshotSha256, Run.Evidence, RequestSha256
        })));
}

/// <summary>Portable, content-addressed proof that request bytes bind to one observed capture run.</summary>
public sealed record CoreHlsCaptureBindingReceiptV1(string Schema, string RunId, string CaptureSha256,
    string SnapshotSha256, string RequestSha256, string? ScalarRequestSha256, string CscLogSha256,
    string CompilerSha256, string ResponseSha256, string TargetInputReceiptSha256, string ProjectSha256,
    string Configuration, string TargetFramework, string SdkVersion, string BuildRunId, string NodeKey,
    string ReceiptSha256)
{
    public const string CurrentSchema = "hardwarebridge/csc-request-binding-receipt/v1";
    public const int MaximumReceiptBytes = 32 * 1024;
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // Studio pins the outer wire independently of the PascalCase ReceiptContent digest.
    internal (byte[] Bytes, string Sha256) ExportWire()
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(this, Wire);
        if (bytes.Length > MaximumReceiptBytes)
            throw new InvalidDataException("CWHLS3001: capture binding receipt exceeds the Studio wire limit.");
        return (bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    internal static CoreHlsCaptureBindingReceiptV1 Create(CoreHlsCompilationRequestV1 request)
    {
        request.RequireIssuedOwner();
        return Create(request.Run, request.RequestBytes, request.RequestSha256, null);
    }

    internal static CoreHlsCaptureBindingReceiptV1 Create(CoreHlsTransitionRequestV1 request)
    {
        request.RequireIssuedOwner();
        return Create(request.Run, request.RequestBytes, request.RequestSha256, request.ScalarRequestSha256);
    }

    public bool Verify(CoreHlsCompilationRequestV1 request) =>
        request is not null && Equals(Create(request));

    public bool Verify(CoreHlsTransitionRequestV1 request) =>
        request is not null && Equals(Create(request));

    // The consumer supplies independent transport pins. Compare the entire
    // canonical wire, including property order, nulls and the inner digest.
    public static void VerifyTransfer(CoreHlsCompilationRequestV1 issued, ReadOnlySpan<byte> request,
        string requestPin, ReadOnlySpan<byte> receipt, string receiptPin)
        => VerifyTransferCore(Create(issued), request, requestPin, receipt, receiptPin);

    public static void VerifyTransfer(CoreHlsTransitionRequestV1 issued, ReadOnlySpan<byte> request,
        string requestPin, ReadOnlySpan<byte> receipt, string receiptPin, string scalarRequestPin)
    {
        CoreHlsCaptureBindingReceiptV1 expected = Create(issued);
        if (expected.ScalarRequestSha256 != scalarRequestPin)
            throw new InvalidDataException("CWHLS3001: transition scalar request pin differs.");
        VerifyTransferCore(expected, request, requestPin, receipt, receiptPin);
    }

    private static void VerifyTransferCore(CoreHlsCaptureBindingReceiptV1 expected, ReadOnlySpan<byte> request,
        string requestPin, ReadOnlySpan<byte> receipt, string receiptPin)
    {
        (byte[] Bytes, string Sha256) wire = expected.ExportWire();
        if (receipt.Length != wire.Bytes.Length || !IsDigest(receiptPin) ||
            requestPin != expected.RequestSha256 || receiptPin != wire.Sha256 ||
            !receipt.SequenceEqual(wire.Bytes) || !MatchesRequest(request, requestPin))
            throw new InvalidDataException("CWHLS3001: request or capture binding receipt differs from the issued transfer.");
    }

    internal static bool MatchesRequest(ReadOnlySpan<byte> bytes, string pin, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is 0 or > CoreCSharpHlsRequestV2.MaxRequestBytes || !IsDigest(pin)) return false;
        if (!token.CanBeCanceled) return Convert.ToHexStringLower(SHA256.HashData(bytes)) == pin;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(65536, bytes.Length);
            hash.AppendData(bytes[..count]);
            bytes = bytes[count..];
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset()) == pin;
    }

    internal static CoreHlsCaptureBindingReceiptV1 Create(CoreHlsCaptureRunV1 run,
        byte[] requestBytes, string requestSha256, string? scalarRequestSha256)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(requestBytes);
        CoreHlsCaptureRunEvidenceV1 evidence = run.Evidence ?? throw new InvalidDataException("A verified Csc run is required.");
        if (run.RunId != evidence.RunId || !evidence.ResponseBytesRechecked ||
            evidence.SdkVersion is not { Length: > 0 and <= 64 } || evidence.SdkVersion.Any(char.IsControl) ||
            !MatchesRequest(requestBytes, requestSha256) ||
            !IsDigest(run.CaptureSha256) || !IsDigest(run.SnapshotSha256) ||
            !IsDigest(evidence.CscLogSha256) || !IsDigest(evidence.CompilerSha256) ||
            !IsDigest(evidence.ResponseSha256) || !IsDigest(evidence.TargetInputReceiptSha256) ||
            !IsDigest(evidence.ProjectSha256) ||
            (scalarRequestSha256 is not null && !IsDigest(scalarRequestSha256)))
            throw new InvalidDataException("The request bytes or capture evidence are not bound.");
        ReceiptContent content = new ReceiptContent(CurrentSchema, run.RunId, run.CaptureSha256, run.SnapshotSha256,
            requestSha256, scalarRequestSha256, evidence.CscLogSha256, evidence.CompilerSha256,
            evidence.ResponseSha256, evidence.TargetInputReceiptSha256, evidence.ProjectSha256,
            evidence.Configuration, evidence.TargetFramework, evidence.SdkVersion, evidence.BuildRunId,
            evidence.NodeKey);
        string digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(content)));
        return new(content.Schema, content.RunId, content.CaptureSha256, content.SnapshotSha256,
            content.RequestSha256, content.ScalarRequestSha256, content.CscLogSha256, content.CompilerSha256,
            content.ResponseSha256, content.TargetInputReceiptSha256, content.ProjectSha256,
            content.Configuration, content.TargetFramework, content.SdkVersion, content.BuildRunId,
            content.NodeKey, digest);
    }

    private static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private sealed record ReceiptContent(string Schema, string RunId, string CaptureSha256,
        string SnapshotSha256, string RequestSha256, string? ScalarRequestSha256, string CscLogSha256,
        string CompilerSha256, string ResponseSha256, string TargetInputReceiptSha256, string ProjectSha256,
        string Configuration, string TargetFramework, string SdkVersion, string BuildRunId, string NodeKey);
}

/// <summary>
/// Bounded process-local storage. Releasing a run drops the store's reference.
/// A request already holding a snapshot can finish independently of release.
/// </summary>
public sealed partial class CoreHlsSnapshotStoreV1 : IDisposable
{
    private readonly object _gate = new();
    // Accepted bound identities remain consumed after snapshot release.
    private const int MaxBoundRunIdentities = 65536;
    private readonly HashSet<string> _acceptedBoundRuns = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingImports = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonElement> _contentSnapshots = new(StringComparer.Ordinal);
    private readonly int _capacity;
    private sealed class SnapshotEntry(CoreHlsCaptureRunV1 run, CoreHlsCompilationSnapshotV1 snapshot, long bytes)
    {
        internal CoreHlsCaptureRunV1 Run { get; set; } = run;
        internal CoreHlsCompilationSnapshotV1 Snapshot { get; } = snapshot;
        internal long Bytes { get; set; } = bytes;
        internal int Readers { get; set; }
        internal bool Revoked { get; set; }
        internal bool RetentionReleased { get; set; }
    }

    private readonly Dictionary<string, SnapshotEntry> _runs = new(StringComparer.Ordinal);
    private readonly long _maxRetainedBytes;
    private long _retainedBytes;
    private long _reservedBytes;
    private bool _disposed;

    public CoreHlsSnapshotStoreV1(int capacity, long maxRetainedBytes = 512L * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRetainedBytes);
        _capacity = capacity;
        _maxRetainedBytes = maxRetainedBytes;
    }

    private readonly CaptureWorkspace? _workspace;
    internal bool OwnsAdvance(CoreHlsAdvanceUncertainException pending) => _workspace?.OwnsAdvance(pending) == true;
    internal CoreHlsWorkspaceTrustV1 WorkspaceTrust => _workspace?.Trust ?? CoreHlsWorkspaceTrustV1.InMemory;

    public CoreHlsSnapshotStoreV1(string directory, ReadOnlySpan<byte> authorityKey, bool create,
        int capacity = 8, long maxRetainedBytes = 512L * 1024 * 1024) : this(capacity, maxRetainedBytes)
    {
        _workspace = new(directory, authorityKey, capacity, maxRetainedBytes, create);
    }

    // A reopened capture gets a fresh lease, never another invocation's evidence.
    public CoreHlsCompilationRequestV1 Reopen(string runId, string snapshotSha256, string captureSha256,
        CoreHlsRequestInputV2 context, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(snapshotSha256);
        return ImportCore(runId, default, captureSha256, context, null, token, reopenSnapshot: snapshotSha256);
    }

    public CoreHlsProjectRetentionV1 GetProjectRetention(string projectId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .GetProjectRetention(projectId);
        }
    }

    public CoreHlsCompilationRequestV1 ReopenProject(string runId, CoreHlsProjectRetentionV1 expected,
        CoreHlsRequestInputV2 context, CancellationToken token = default) =>
        ReopenSelection(runId, expected, context, token, null);

    internal CoreHlsCompilationRequestV1 ReopenSelection(string runId, CoreHlsProjectRetentionV1 expected,
        CoreHlsRequestInputV2 context, CancellationToken token, CoreHlsVariantRetentionV1? selection,
        CoreHlsProjectReusePinsV1? approved = null, CoreHlsCaptureEngineV1.InputLease? currentInputs = null,
        CoreHlsProjectPinV1? revision = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(expected.SnapshotSha256);
        return ImportCore(runId, default, expected.CaptureSha256, context, null, token,
            reopenSnapshot: expected.SnapshotSha256, project: expected, selection: selection, approved: approved,
            currentInputs: currentInputs, revision: revision);
    }

    internal CoreHlsProjectPinV1 ProjectPin(string projectId, CoreHlsProjectPinV1? expected,
        CoreHlsCaptureRunV1? replacement, CancellationToken token, bool reconcile = false, bool localRead = false) =>
        ProjectPin(projectId, expected, replacement, token, reconcile, null, out _, localRead);

    internal CoreHlsProjectPinV1 MeasureProjectReplacement(CoreHlsProjectPinV1 expected,
        CoreHlsCaptureRunV1 replacement, Guid correlationId, out CoreHlsProjectPinMeasurementV1? measurement,
        CancellationToken token) =>
        ProjectPin(expected.ProjectId, expected, replacement, token, false, correlationId, out measurement);

    internal void ValidateLocalPublicationScope(LocalPublicationScope scope, Guid claimId,
        LocalCompilerHost.Scope origin, CancellationToken token,
        LocalPublicationScope.PublicationAuthorizationRequest? authorization = null, LocalPublicationScope.AuthorizationValidation validation = LocalPublicationScope.AuthorizationValidation.Registered)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ValidateLocalPublicationScope(scope, claimId, origin, token, authorization, validation);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal LocalPublicationScope.StoreAdmission AdmitLocal(LocalPublicationScope scope, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace.")).AdmitLocal(scope, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal DateTimeOffset RenewLocalLease(LocalPublicationScope scope, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace.")).RenewLocalLease(scope, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal CoreHlsProjectPinV1 ReconcileLocalAdmission(CoreHlsAdvanceUncertainException pending, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReconcileLocalAdmission(pending, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal LocalPublicationScope.StoreAdmission ReconcileLocalAdmission(LocalPublicationScope scope,
        CoreHlsAdvanceUncertainException pending, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReconcileLocalAdmission(scope, pending, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal CoreHlsLocalPublicationReceipt ReconcileLiveLocalPublication(
        CoreHlsLocalPublicationRecoveryPin recovery, string stagedWorkspace, ReadOnlyMemory<byte> workspaceManifest,
        LocalAdmissionContext admission, Action verifyLiveRecovery, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReconcileLocalPublication(recovery, token, stagedWorkspace, workspaceManifest, verifyLiveRecovery, admission);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal CoreHlsLocalPublicationReceipt LocalPublicationOutcome(LocalPublicationScope scope,
        LocalPublicationScope.PublicationAuthorizationRequest authorization, bool advance, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .LocalPublicationOutcome(scope, authorization, advance, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal CoreHlsProjectPinV1 RevokeAuthorizedLocalLease(LocalPublicationScope scope,
        LocalPublicationScope.PublicationAuthorizationRequest authorization, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .RevokeAuthorizedLocalLease(scope, authorization, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal void ReleaseLocal(Guid attempt, Guid lease)
    {
        EnterSnapshotGate(default);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace.")).ReleaseLocal(attempt, lease);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal byte[] ReadLocal(LocalPublicationScope scope, CancellationToken token, bool copyBytes)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace.")).ReadLocal(scope, token, copyBytes);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal (LocalPublicationScope.PublicationDocument Checkpoint, CoreHlsLocalPublishedProject Origin, string HwirSha256, FileStream CaptureHandle) ReadPreflightPredecessorBir(LocalPublicationScope scope,
        LocalScalarCheckpointInputs inputs, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReadPreflightPredecessorBir(scope, inputs, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal (LocalPublicationScope.PublicationDocument Checkpoint, CoreHlsLocalPublishedProject Origin,
        string HwirSha256, FileStream CaptureHandle, LocalPublicationScope.PredecessorReadLease Lease)
        ReadPreflightPredecessorBirAndLease(LocalPublicationScope scope, LocalScalarCheckpointInputs inputs,
            CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReadPreflightPredecessorBirAndLease(scope, inputs, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal DateTimeOffset RenewPredecessorReadLease(LocalPublicationScope scope,
        LocalPublicationScope.PredecessorReadLease lease, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .RenewPredecessorReadLease(scope, lease, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal CoreHlsProjectPinV1 ReleasePredecessorReadLease(LocalPublicationScope scope,
        LocalPublicationScope.PredecessorReadLease lease, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReleasePredecessorReadLease(scope, lease, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal void ReleasePredecessorReadLeaseForCleanup(Guid attempt, Guid claim, Guid lease)
    {
        EnterSnapshotGate(default);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReleasePredecessorReadLeaseForCleanup(attempt, claim, lease);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal LocalPublicationScope.PublicationDocument ReadPredecessorBir(LocalPublicationScope scope, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace.")).ReadPredecessorBir(scope, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    private CoreHlsProjectPinV1 ProjectPin(string projectId, CoreHlsProjectPinV1? expected,
        CoreHlsCaptureRunV1? replacement, CancellationToken token, bool reconcile,
        Guid? correlationId, out CoreHlsProjectPinMeasurementV1? measurement, bool localRead = false)
    {
        measurement = null;
        EnterSnapshotGate(token);
        try
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (expected is not null && expected.Schema != CoreHlsCaptureEngineV1.ProjectPinSchema)
                throw new NotSupportedException("Unsupported project pin schema.");
            CaptureWorkspace workspace = _workspace ?? throw new InvalidOperationException("No persistent workspace.");
            if (replacement is not null) _ = ResolveEntry(replacement, checkWorkspace: false);
            return correlationId is { } id
                ? workspace.MeasureProjectReplacement(expected!, replacement!, id, out measurement, token)
                : workspace.ProjectPin(projectId, expected, replacement, token, reconcile, localRead);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal void ClaimProjectReplacement(CoreHlsProjectPinV1 before, CoreHlsAdvanceUncertainException pending,
        CoreHlsCaptureRunV1 run, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            CaptureWorkspace workspace = _workspace ?? throw new InvalidOperationException("No persistent workspace.");
            if (!workspace.OwnsAdvance(pending) || !pending.ClaimProjectReplacement(workspace, before, run))
                throw new InvalidDataException("The original project replacement has already been claimed or belongs to another session.");
        }
        finally { Monitor.Exit(_gate); }
    }

    internal void VerifyRecoveredPublication(CoreHlsProjectPinV1 revision,
        CoreHlsPublicationInterruptedException interrupted, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .VerifyRecoveredPublication(revision, interrupted, token);
        }
    }

    public void PinProject(string projectId, CoreHlsCaptureRunV1 run) =>
        RetainProject(projectId, run, null, default);

    public void PinProject(string projectId, CoreHlsCaptureRunV1 run, CancellationToken token) =>
        RetainProject(projectId, run, null, token);

    public void ReplaceProjectPin(string projectId, string expectedSnapshotSha256,
        string expectedCaptureSha256, CoreHlsCaptureRunV1 replacement) =>
        RetainProject(projectId, replacement, (expectedSnapshotSha256, expectedCaptureSha256), default);

    public void ReplaceProjectPin(string projectId, string expectedSnapshotSha256,
        string expectedCaptureSha256, CoreHlsCaptureRunV1 replacement, CancellationToken token) =>
        RetainProject(projectId, replacement, (expectedSnapshotSha256, expectedCaptureSha256), token);

    internal DateTimeOffset RenewLease(CoreHlsCaptureRunV1 run, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            token.ThrowIfCancellationRequested();
            _ = ResolveEntry(run, checkWorkspace: false);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace.")).Renew(run, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal void VerifyRetainedRunLease(CoreHlsCaptureRunV1 run, CoreHlsProjectRetentionV1 project,
        CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            token.ThrowIfCancellationRequested();
            _ = ResolveEntry(run, checkWorkspace: false);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .Check(run, release: false, project, token, skipMaintenance: true);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal byte[] PublishReopenedProject(CoreHlsProjectRetentionV1 expected, CoreHlsCompilationRequestV1 restored,
        string requestPath, string manifestPath, CoreHlsTransitionV1? transition, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(restored);
        token.ThrowIfCancellationRequested();
        if (transition is not null)
            throw new InvalidDataException("CWHLS3001: use PublishReopenedTransition with an independent transition pin.");
        restored.RequireIssued(token);
        return PublishReopenedCore(expected, restored.Run, restored.RequestSha256, restored.RequestBytes,
            restored.RequestSha256, requestPath, manifestPath, token);
    }

    internal byte[] PublishReopenedTransition(CoreHlsProjectRetentionV1 expected, CoreHlsTransitionRequestV1 restored,
        string requestPath, string manifestPath, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        restored.RequireIssued(token);
        return PublishReopenedCore(expected, restored.Run, restored.ScalarRequestSha256, restored.RequestBytes,
            restored.RequestSha256, requestPath, manifestPath, token);
    }

    private byte[] PublishReopenedCore(CoreHlsProjectRetentionV1 expected, CoreHlsCaptureRunV1 run,
        string scalarSha256, byte[] request, string requestSha256, string requestPath, string manifestPath,
        CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            SnapshotEntry entry = ResolveEntry(run, checkWorkspace: false);
            if (run.Evidence is not null || run.FileObservation is not null || run.ReferencedNodeObservations.Count != 0 ||
                entry.Snapshot.InitialRequestSha256 != scalarSha256 ||
                entry.Snapshot.CompilerGraphSha256 != expected.CompilerGraphSha256 ||
                expected.CaptureSha256 != run.CaptureSha256 || expected.SnapshotSha256 != run.SnapshotSha256)
                throw new InvalidDataException("Reopen publication requires the original unobserved request and graph.");
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .PublishReopened(expected, run, requestPath, manifestPath, request, requestSha256, token);
        }
    }

    internal string CheckObservedRequest(CoreHlsCompilationRequestV1 request, CancellationToken token,
        string? coreInputDigest = null)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            CoreHlsCompilationSnapshotV1 snapshot = Resolve(request.Run);
            request.RequireIssued(token);
            if (request.Run.FileObservation is null || request.Run.Evidence is null ||
                snapshot.InitialRequestSha256 != request.RequestSha256)
                throw new InvalidDataException("Expected the original request on a live observed capture lease.");
            if (coreInputDigest is not null && (coreInputDigest == snapshot.SnapshotSha256 ||
                snapshot.ScalarInputDigest is { } scalar && coreInputDigest != scalar))
                throw new InvalidDataException("CWHLS3011: expected the Core input digest for the selected request.");
            return snapshot.CompilerGraphSha256;
        }
    }

    internal CoreHlsProjectRetentionV1 RetainProjectVariant(CoreHlsProjectRetentionV1 expected,
        string variantProjectId, CancellationToken token, IReadOnlyList<CoreHlsCompilerStageRootV1>? selectedRoots = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .RetainVariant(expected, variantProjectId, selectedRoots, token);
        }
    }

    internal CoreHlsVariantRetentionV1 BindPhysicalVariant(object scope, CoreHlsProjectRetentionV1 source,
        string variantId, CoreHlsCompilerStageRootV1[] roots, Guid? existing, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .BindPhysicalVariant(scope, source, variantId, roots, existing, token);
        }
    }

    internal CoreHlsVariantRetentionV1 ReconcilePhysicalVariant(object scope,
        CoreHlsAdvanceUncertainException pending, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReconcilePhysicalVariant(scope, pending, token);
        }
    }

    internal void ReleasePhysicalVariant(CoreHlsVariantRetentionV1 receipt, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReleasePhysicalVariant(receipt, token);
        }
    }

    internal void ReleaseStageRoot(CoreHlsProjectRetentionV1 expected, CoreHlsCompilerStageRootV1 root,
        CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ReleaseStageRoot(expected, root, token);
        }
    }

    internal void PublishStageGraph(CoreHlsProjectRetentionV1 expected, CoreHlsCompilerStageRootV1 root,
        IReadOnlyList<CoreHlsCompilerStageArtifactV1> artifacts, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .CompilerStageRoots(expected, root with { WorkspaceOwned = true }, token, artifacts);
        }
    }

    internal bool WithRetainedCheckpoint(CoreHlsProjectRetentionV1 expected, string manifest,
        Action<byte[]> use, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .WithRetainedCheckpoint(expected, manifest, use, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal CoreHlsCheckpointSelectionV1 FindCompilerCheckpoints(CoreHlsProjectRetentionV1 expected,
        IReadOnlyList<string> required, CancellationToken token)
    {
        EnterSnapshotGate(token);
        try
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .FindCompilerCheckpoints(expected, required, token);
        }
        finally { Monitor.Exit(_gate); }
    }

    private void EnterSnapshotGate(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int waitMilliseconds = token.CanBeCanceled ? 50 : Timeout.Infinite;
        while (!Monitor.TryEnter(_gate, waitMilliseconds))
            token.ThrowIfCancellationRequested();
    }

    internal CoreHlsCompilerStageArtifactV1 ReadStageArtifact(string sha256,
        CoreHlsProjectRetentionV1? expected = null, CancellationToken token = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace.")).ReadStageArtifact(sha256, expected, token);
        }
    }

    internal IReadOnlyList<CoreHlsCompilerStageRootV1> CompilerStageRoots(CoreHlsProjectRetentionV1 expected,
        CoreHlsCompilerStageRootV1? add, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .CompilerStageRoots(expected, add, token);
        }
    }

 
    internal void CheckProjectUpdate(string projectId, string capture,
        (string Snapshot, string Capture)? expected)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .CheckProjectUpdate(projectId, capture, expected);
        }
    }

    internal CoreHlsProjectRetentionV1 RetainProject(string projectId, CoreHlsCaptureRunV1 run,
        (string Snapshot, string Capture)? expected, CancellationToken token, CapturePublication? publication = null)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            // ChangePin checks the durable lease under the same lock as the
            // compare-and-swap. A separate authority read here would race it.
            SnapshotEntry entry = ResolveEntry(run, checkWorkspace: false);
            publication?.Validate(this, run, entry.Snapshot, token);
            CoreHlsProjectRetentionV1 retention = new CoreHlsProjectRetentionV1(projectId, run.SnapshotSha256,
                run.CaptureSha256, entry.Snapshot.CompilerGraphSha256);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ChangePin(projectId, run.SnapshotSha256, run.CaptureSha256, run, expected, token, publication);
            return retention;
        }
    }

    public void UnpinProject(string projectId, string snapshotSha256, string captureSha256)
        => UnpinProject(projectId, snapshotSha256, captureSha256, default);

    public void UnpinProject(string projectId, string snapshotSha256, string captureSha256, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .ChangePin(projectId, snapshotSha256, captureSha256, null, token: token);
        }
    }

    public void CollectUnleasedCaptures() => CollectUnleasedCaptures(default);

    public void CollectUnleasedCaptures(CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ForgetExpired((_workspace ?? throw new InvalidOperationException("No persistent workspace.")).Collect(token));
        }
    }

    public CoreHlsCompilationRequestV1 Import(string runId, ReadOnlyMemory<byte> captureBytes,
        string expectedCaptureSha256, CoreHlsRequestInputV2 context, CancellationToken cancellationToken = default)
        => ImportCore(runId, captureBytes, expectedCaptureSha256, context, null, cancellationToken);

    private CoreHlsCompilationRequestV1 ImportCore(string runId, ReadOnlyMemory<byte> captureBytes,
        string expectedCaptureSha256, CoreHlsRequestInputV2 context,
        CoreHlsCaptureRunEvidenceV1? evidence, CancellationToken cancellationToken, string? reopenSnapshot = null,
        CoreHlsProjectRetentionV1? project = null, CoreHlsVariantRetentionV1? selection = null,
        CoreHlsProjectReusePinsV1? approved = null, CoreHlsCaptureEngineV1.InputLease? currentInputs = null,
        CoreHlsProjectPinV1? revision = null)
    {
        if (string.IsNullOrWhiteSpace(runId) || runId.Length > 128 || runId.Any(char.IsControl) ||
            evidence is not null && !StringComparer.Ordinal.Equals(runId, evidence.RunId))
            throw new ArgumentException("Expected a bounded capture run identifier.", nameof(runId));
        byte[]? reopenedBytes = null;
        long reservation = captureBytes.Length;
        if (reopenSnapshot is not null && (evidence is not null || !captureBytes.IsEmpty))
            throw new InvalidDataException("A reopened capture must have one bounded source and no execution evidence.");
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureAvailable(runId, reservation, evidence is not null);
            if (reopenSnapshot is not null)
            {
                // Check the authenticated size before allocating. Keep the store
                // gate through reservation so concurrent reopens cannot overbook.
                reopenedBytes = (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                    .Reopen(reopenSnapshot, expectedCaptureSha256, project, cancellationToken, selection,
                        approved is not null, ref revision, (length, active) =>
                        {
                            if (length > _maxRetainedBytes - _retainedBytes - _reservedBytes)
                                ForgetExpired(active.ToHashSet());
                            if (length > _maxRetainedBytes - _retainedBytes - _reservedBytes)
                                throw new InvalidOperationException("Snapshot byte budget is exhausted.");
                        });
                reservation = reopenedBytes.Length;
            }
            ReserveBytes(reservation);
            _pendingImports.Add(runId);
        }
        bool reserved = true;
        try
        {
            // Adaptation and durable publication must use the same pinned bytes.
            // ReadOnlyMemory can still refer to a caller-owned mutable array.
            var frozenCapture = reopenedBytes ?? CoreHlsCompilationRequestV1.CopyPinned(captureBytes,
                expectedCaptureSha256, CoreCSharpHlsRequestV2.MaxRequestBytes, "Core SDK project capture", cancellationToken);
            CoreHlsSnapshotBindingV1 binding = CoreHlsSdkProjectCaptureAdapterV1.AdaptVerifiedCapture(frozenCapture, expectedCaptureSha256,
                context, cancellationToken);
            if (approved is not null && (reopenedBytes is null || approved.Project != project ||
                binding.RequestSha256 != approved.RequestSha256 || currentInputs is null ||
                binding.Snapshot.ProjectSha256 != currentInputs.RootProjectSha256 ||
                binding.Snapshot.Configuration != approved.Configuration ||
                binding.Snapshot.FrozenCompilerInputs.GetProperty("targetFramework").GetString() != approved.TargetFramework))
                throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale,
                    "Stale scalar request, project, configuration or target framework.");
            if (approved is not null)
                currentInputs!.CheckProjectInstances(binding.Snapshot.FrozenCompilerInputs, cancellationToken);
            CoreHlsCompilationSnapshotV1 importedSnapshot = evidence is null ? binding.Snapshot : binding.Snapshot.BindCaptureRunEvidence(evidence);
            CoreHlsCompilationSnapshotV1 snapshot;
            // The request envelope is a conservative retained-size bound for its cloned JSON graph.
            long retained = Math.Max(reservation, binding.RequestBytes.LongLength);
            CoreHlsCaptureRunV1 run = new CoreHlsCaptureRunV1(runId, importedSnapshot.CaptureSha256, importedSnapshot.SnapshotSha256, Guid.NewGuid())
            { Evidence = evidence };
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _reservedBytes -= reservation;
                _pendingImports.Remove(runId);
                reserved = false;
                EnsureAvailable(runId, retained, evidence is not null);
                bool hasCachedGraph = _contentSnapshots.TryGetValue(importedSnapshot.CompilerGraphSha256, out JsonElement cachedGraph);
                snapshot = hasCachedGraph
                    ? importedSnapshot.ReuseCompilerInputsFrom(cachedGraph, importedSnapshot.CompilerGraphSha256)
                    : importedSnapshot;
                ReserveBytes(retained);
                _reservedBytes -= retained;
                _workspace?.Acquire(run, frozenCapture, cancellationToken, reopenedBytes is not null,
                    snapshot.CompilerGraphSha256, project, selection, requireSource: approved is not null, revision);
                _retainedBytes += retained;
                _runs.Add(runId, new(run, snapshot, retained));
                if (!hasCachedGraph)
                    _contentSnapshots.Add(snapshot.CompilerGraphSha256, snapshot.FrozenCompilerInputs);
                if (_workspace is null && evidence is not null) _acceptedBoundRuns.Add(runId);
            }
            // Drop the temporary producer dictionary (including Base64 strings).
            // Rebound and imported requests share the same frozen JSON graph.
            return CoreHlsCompilationRequestV1.Issue(this, run, binding.RequestBytes, binding.RequestSha256,
                binding.Artifact with { Snapshot = snapshot.FrozenCompilerInputs });
        }
        finally
        {
            if (reserved)
            {
                lock (_gate)
                {
                    _pendingImports.Remove(runId);
                    _reservedBytes -= reservation;
                }
            }
        }
    }

    public CoreHlsCompilationRequestV1 CreateRequest(CoreHlsCaptureRunV1 run, CoreHlsRootV1 root,
        CoreHlsIntentV1 intent, CoreHlsTargetV1 target, ReadOnlyMemory<byte> canonicalCompanionJson,
        CancellationToken cancellationToken = default) =>
        CreateRequestCore(run, root, intent, target, canonicalCompanionJson, cancellationToken, null, null);

    internal CoreHlsCompilationRequestV1 CreateRequestCore(CoreHlsCaptureRunV1 run, CoreHlsRootV1 root,
        CoreHlsIntentV1 intent, CoreHlsTargetV1 target, ReadOnlyMemory<byte> canonicalCompanionJson,
        CancellationToken cancellationToken, CoreHlsProjectRetentionV1? project, string? expectedRequestSha256,
        CoreHlsProjectPinV1? reconciledRevision = null)
    {
        SnapshotEntry CheckSelection()
        {
            if (project is null) return ResolveEntry(run);
            SnapshotEntry active = ResolveEntry(run, checkWorkspace: false);
            if (!ReferenceEquals(active.Run, run) || active.Snapshot.CompilerGraphSha256 != project.CompilerGraphSha256 ||
                project.CaptureSha256 != run.CaptureSha256 || project.SnapshotSha256 != run.SnapshotSha256)
                throw new InvalidDataException("Selected project differs from the leased compiler inputs.");
            (_workspace ?? throw new InvalidOperationException("No persistent workspace."))
                .Check(run, release: false, project, cancellationToken, reconciledRevision);
            cancellationToken.ThrowIfCancellationRequested();
            return active;
        }
        cancellationToken.ThrowIfCancellationRequested();
        SnapshotEntry entry;
        lock (_gate)
        {
            entry = CheckSelection();
            entry.Readers++;
        }
        try
        {
            (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) request = entry.Snapshot.CreateRequest(root, intent, target, canonicalCompanionJson, cancellationToken);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckSelection();
                if (project is not null && request.Sha256 != expectedRequestSha256)
                    throw new InvalidDataException("Architecture reuse requires the pinned scalar request.");
            }
            return CoreHlsCompilationRequestV1.Issue(this, run, request.RequestBytes, request.Sha256, request.Artifact);
        }
        finally
        {
            lock (_gate)
            {
                entry.Readers--;
                if (entry.Revoked && entry.Readers == 0)
                    ReleaseRetention(entry);
            }
        }
    }

    public void Release(CoreHlsCaptureRunV1 run)
    {
        lock (_gate)
        {
            SnapshotEntry entry = ResolveEntry(run, release: true);
            _runs.Remove(run.RunId);
            RemoveUnreferencedContentSnapshot(entry.Snapshot.CompilerGraphSha256);
            Revoke(entry);
        }
    }

    // Revocation denies new requests immediately. An in-flight serializer still
    // owns the frozen graph, so its original byte charge stays until it exits.
    private void Revoke(SnapshotEntry entry)
    {
        entry.Revoked = true;
        if (entry.Readers == 0)
            ReleaseRetention(entry);
    }

    private void ReleaseRetention(SnapshotEntry entry)
    {
        if (entry.RetentionReleased) return;
        entry.RetentionReleased = true;
        _retainedBytes -= entry.Bytes;
    }

    private void RemoveUnreferencedContentSnapshot(string snapshotSha256)
    {
        if (_runs.Values.Any(entry => entry.Snapshot.CompilerGraphSha256 == snapshotSha256)) return;
        _contentSnapshots.Remove(snapshotSha256);
    }

    private CoreHlsCompilationSnapshotV1 Resolve(CoreHlsCaptureRunV1 run) => ResolveEntry(run).Snapshot;

    internal void CheckLiveOwner(CoreHlsCaptureRunV1 run)
    {
        lock (_gate) _ = ResolveEntry(run);
    }

    private SnapshotEntry ResolveEntry(CoreHlsCaptureRunV1 run, bool release = false, bool checkWorkspace = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(run);
        if (run.RunId is null || !_runs.TryGetValue(run.RunId, out SnapshotEntry? entry) || !ReferenceEquals(entry.Run, run))
            throw new InvalidDataException("Capture run is missing or its lease or snapshot pins differ.");
        if (checkWorkspace) _workspace?.Check(run, release);
        return entry;
    }

    // Called under _gate. Existing readers keep their reservation until their final release.
    private void ForgetExpired(HashSet<Guid> active)
    {
        foreach (SnapshotEntry? entry in _runs.Values.Where(e => !active.Contains(e.Run.LeaseId)).ToArray())
        {
            _runs.Remove(entry.Run.RunId);
            Revoke(entry);
            RemoveUnreferencedContentSnapshot(entry.Snapshot.CompilerGraphSha256);
        }
    }

    private void EnsureAvailable(string runId, long requiredBytes = 0, bool observed = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_workspace is null && (_acceptedBoundRuns.Contains(runId) ||
            observed && _acceptedBoundRuns.Count >= MaxBoundRunIdentities))
            throw new InvalidOperationException("Bound capture run was already accepted or the identity budget is exhausted.");
        if (_workspace is not null && _runs.Count != 0 &&
            (_runs.Count >= _capacity - _pendingImports.Count ||
             requiredBytes > _maxRetainedBytes - _retainedBytes - _reservedBytes))
            ForgetExpired(_workspace.ActiveLeases());
        if (_runs.Count >= _capacity - _pendingImports.Count ||
            _runs.ContainsKey(runId) || _pendingImports.Contains(runId))
            throw new InvalidOperationException("Snapshot store full or capture run already bound.");
    }

    private void ReserveBytes(long bytes)
    {
        if (bytes < 0 || bytes > _maxRetainedBytes - _retainedBytes - _reservedBytes)
            throw new InvalidOperationException("Snapshot byte budget is exhausted.");
        _reservedBytes += bytes;
    }

    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_runs.Count != 0) _workspace?.ReleaseOwned(_runs.Values.Select(entry => entry.Run));
            }
            finally
            {
                foreach (SnapshotEntry entry in _runs.Values) Revoke(entry);
                _runs.Clear();
                _contentSnapshots.Clear();
                _workspace?.Dispose();
            }
        }
    }
}



// A private local directory and an independently retained 256-bit workspace key are required.
// The machine head selects the committed ledger independently of user-profile backups.
public sealed class CoreHlsPublicationInterruptedException : IOException
{
    public CoreHlsAdvanceUncertainException? PendingAdvance => InnerException as CoreHlsAdvanceUncertainException;
    internal int RequestLength { get; }
    internal int ReceiptLength { get; }
    internal string Workspace { get; }
    internal string? Slot { get; }
    public string ProjectId { get; }
    public string CaptureSha256 { get; }
    public string RequestPath { get; }
    public string RequestSha256 { get; }
    public string ReceiptPath { get; }
    public string ReceiptSha256 { get; }

    internal CoreHlsPublicationInterruptedException(string project, string capture, string requestPath,
        string requestSha256, string receiptPath, string receiptSha256, int requestLength, int receiptLength,
        string workspace, string? slot, Exception cause)
        : base("Publication outcome is unconfirmed. Reopen the workspace and verify both destinations.", cause)
    {
        ProjectId = project;
        RequestLength = requestLength;
        ReceiptLength = receiptLength;
        Workspace = workspace;
        Slot = slot;
        CaptureSha256 = capture;
        RequestPath = requestPath;
        RequestSha256 = requestSha256;
        ReceiptPath = receiptPath;
        ReceiptSha256 = receiptSha256;
    }
}

internal sealed class CapturePublication(string requestPath, byte[] request, string receiptPath, byte[] receipt)
{
    internal string RequestPath { get; } = Path.GetFullPath(requestPath);
    internal string ReceiptPath { get; } = Path.GetFullPath(receiptPath);
    internal byte[] Request { get; } = request is { Length: > 0 and <= CoreCSharpHlsRequestV2.MaxRequestBytes }
        ? (byte[])request.Clone() : throw new InvalidDataException("Invalid publication request size.");
    internal byte[] Receipt { get; } = receipt is { Length: > 0 and <= 1048576 }
        ? (byte[])receipt.Clone() : throw new InvalidDataException("Invalid publication receipt size.");

    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal void Validate(CoreHlsSnapshotStoreV1 owner, CoreHlsCaptureRunV1 run, CoreHlsCompilationSnapshotV1 snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Receipt.Length > CoreHlsCaptureBindingReceiptV1.MaximumReceiptBytes)
            throw new InvalidDataException("CWHLS3001: oversized capture binding receipt.");
        try
        {
            CoreHlsCaptureBindingReceiptV1 parsed = JsonSerializer.Deserialize<CoreHlsCaptureBindingReceiptV1>(Receipt, Wire)
                ?? throw new InvalidDataException("Missing publication receipt.");
            CoreHlsCaptureBindingReceiptV1 expected = CoreHlsCaptureBindingReceiptV1.Create(run, Request, parsed.RequestSha256, parsed.ScalarRequestSha256);
            if (expected != parsed || !Receipt.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(expected, Wire)))
                throw new InvalidDataException("Publication receipt does not identify this run.");
            snapshot.ValidatePublication(owner, run, Request, expected, token);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid publication request or receipt.", ex);
        }
    }
}

/// <summary>Process totals for workspace operations. No paths, project IDs or policy state.</summary>
public sealed record CoreHlsWorkspaceCountersV1(long CaptureBytesVerified, long NewCaptures, long ReusedCaptures,
    long Reopens, long Renewals, long Releases, long Expirations, long PhysicalReacquisitions)
{
    public static CoreHlsWorkspaceCountersV1 Read() => CaptureWorkspace.ReadCounters();
}

/// <summary>Process totals. Elapsed ticks use Stopwatch.Frequency.</summary>
public sealed record CoreHlsLedgerCountersV1(long ReadCalls, long ReadBytes, long ReadElapsedTicks,
    long ReadFailures, long ReadCanceled, long CommitCalls, long PreparedBytes, long CommitElapsedTicks,
    long Committed, long CommitUnknown, long CommitFailures, long CommitCanceled,
    long LockAttempts, long LockFailures, long LockAcquisitionTicks, long LockHeldTicks)
{
    public static CoreHlsLedgerCountersV1 Read() => CaptureWorkspace.ReadLedgerCounters();
}

/// <summary>Latest completed ledger operation. Elapsed ticks use Stopwatch.Frequency.
/// Bytes are read or successfully prepared, and never contain ledger contents.</summary>
public enum CoreHlsLedgerOperationOutcomeV1 { Completed, Failed, Canceled, CommitUnknown }
public sealed record CoreHlsLedgerOperationMeasurementV1(long Bytes, long ElapsedStopwatchTicks,
    CoreHlsLedgerOperationOutcomeV1 Outcome, long? ProposedGeneration = null, string? ProposedLedgerSha256 = null);
public sealed record CoreHlsLedgerMeasurementsV1(CoreHlsLedgerOperationMeasurementV1? Read,
    CoreHlsLedgerOperationMeasurementV1? Commit)
{
    public static CoreHlsLedgerMeasurementsV1 Snapshot() => CaptureWorkspace.ReadLedgerMeasurements();
}

/// <summary>Diagnostics for one synchronous project replacement. Durations use Stopwatch.Frequency.
/// Commit time includes ledger preparation, authority acknowledgement and installation.</summary>
public sealed record CoreHlsProjectPinMeasurementV1(Guid CorrelationId, long LockAcquisitionTicks, long LockHeldTicks,
    int LedgerReads, long LedgerReadBytes, long LedgerReadTicks,
    int LedgerCommits, long LedgerPreparedBytes, long LedgerCommitTicks)
{
    public long StopwatchFrequency { get; internal init; }
}

internal sealed class CaptureWorkspace : IDisposable
{
    // The replacement and its storage calls are synchronous. Filter by workspace
    // as well as thread so a nested call for a different workspace cannot mix samples.
    [ThreadStatic] private static ProjectPinMeasurement? activeProjectPinMeasurement;

    private sealed class ProjectPinMeasurement(CaptureWorkspace workspace)
    {
        internal readonly CaptureWorkspace Workspace = workspace;
        internal long LockAcquisitionTicks, LockHeldTicks, ReadBytes, ReadTicks, PreparedBytes, CommitTicks;
        internal int Reads, Commits;
    }

    private ProjectPinMeasurement? CurrentProjectPinMeasurement =>
        activeProjectPinMeasurement is { } measurement && ReferenceEquals(measurement.Workspace, this)
            ? measurement : null;

    // Each slot retains only the most recently completed operation in the process.
    private static CoreHlsLedgerOperationMeasurementV1? lastLedgerRead, lastLedgerCommit;
    internal static CoreHlsLedgerMeasurementsV1 ReadLedgerMeasurements() => new(
        Volatile.Read(ref lastLedgerRead), Volatile.Read(ref lastLedgerCommit));
    private static long ledgerReads, ledgerReadBytes, ledgerReadTicks, ledgerReadFailures, ledgerReadCanceled;
    private static long ledgerCommits, ledgerPreparedBytes, ledgerCommitTicks, ledgerCommitted, ledgerUnknown, ledgerCommitFailures, ledgerCommitCanceled;
    private static long authorityLockAttempts, authorityLockFailures, authorityLockAcquisitionTicks, authorityLockHeldTicks;

    internal static CoreHlsLedgerCountersV1 ReadLedgerCounters() => new(
        Interlocked.Read(ref ledgerReads), Interlocked.Read(ref ledgerReadBytes), Interlocked.Read(ref ledgerReadTicks),
        Interlocked.Read(ref ledgerReadFailures), Interlocked.Read(ref ledgerReadCanceled), Interlocked.Read(ref ledgerCommits), Interlocked.Read(ref ledgerPreparedBytes),
        Interlocked.Read(ref ledgerCommitTicks), Interlocked.Read(ref ledgerCommitted), Interlocked.Read(ref ledgerUnknown),
        Interlocked.Read(ref ledgerCommitFailures), Interlocked.Read(ref ledgerCommitCanceled),
        Interlocked.Read(ref authorityLockAttempts), Interlocked.Read(ref authorityLockFailures),
        Interlocked.Read(ref authorityLockAcquisitionTicks), Interlocked.Read(ref authorityLockHeldTicks));
    private static long verifiedBytes, newCaptures, reusedCaptures, reopens, renewals, releases, expirations, reacquisitions;

    internal static CoreHlsWorkspaceCountersV1 ReadCounters() => new(
        Interlocked.Read(ref verifiedBytes), Interlocked.Read(ref newCaptures), Interlocked.Read(ref reusedCaptures),
        Interlocked.Read(ref reopens), Interlocked.Read(ref renewals), Interlocked.Read(ref releases),
        Interlocked.Read(ref expirations), Interlocked.Read(ref reacquisitions));

    private sealed record Blob(string Capture, string Snapshot, int Length, string? Graph = null);
    private sealed record Lease(Guid Id, string Capture, long Until);
    private sealed record VariantOwner(string SourceProjectId, Guid RetentionId);
    private sealed record State(int Version, int Capacity, long Budget, long Clock,
        Dictionary<string, Blob> Blobs, Dictionary<string, Lease> Active, HashSet<string> Consumed,
        Dictionary<string, string>? ProjectCaptures = null, PublicationIntent? Publication = null,
        Dictionary<string, CoreHlsCompilerStageRootV1[]>? StageRoots = null,
        string[]? RunSegments = null, RunPage[][]? RunPages = null, long Generation = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        Dictionary<string, VariantOwner>? PhysicalVariants = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        Dictionary<string, CoreHlsLocalPublishedProject>? LocalPublications = null);
    private sealed record RunPage(string First, string Digest);
    private sealed record OutputPin(string Path, int Length, string Sha256);
    private sealed record PublicationIntent(string Project, string Capture, OutputPin Request, OutputPin Receipt)
    {
        internal CoreHlsPublicationInterruptedException Interrupted(CaptureWorkspace workspace, Exception cause) =>
            new(Project, Capture, Request.Path, Request.Sha256, Receipt.Path, Receipt.Sha256,
                Request.Length, Receipt.Length, Path.GetFileName(workspace.anchor), workspace.remote?.Slot, cause);
    }

    private readonly string root;
    private readonly byte[] key;
    private readonly int capacity;
    private readonly long budget;
    private const string Ledger = "authority.v1";
    private const string Prepared = "authority.prepared";
    private readonly string anchor;
    private readonly string legacyAnchor;
    private byte[]? trustedHead;
    private readonly RemoteWorkspaceAuthority? remote;
    private AuthorityHead? remoteHead;
    private const int MaxLedger = 16 * 1024 * 1024;
    internal bool OwnsAdvance(CoreHlsAdvanceUncertainException pending) =>
        remote is not null && pending.Slot == remote.Slot && pending.Workspace == Path.GetFileName(anchor);
    internal CoreHlsWorkspaceTrustV1 Trust => remote is null ? CoreHlsWorkspaceTrustV1.MachineHead :
        remote.UsesCertificatePin ? CoreHlsWorkspaceTrustV1.PinnedHttpsAuthority : CoreHlsWorkspaceTrustV1.HttpsAuthority;
    private static readonly JsonSerializerOptions LedgerJson = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal CaptureWorkspace(string directory, ReadOnlySpan<byte> authorityKey, int capacity, long budget, bool create,
        bool recoveryOnly = false)
    {
        if (!Path.IsPathFullyQualified(directory) || authorityKey.Length != 32 || capacity is < 1 or > 4096)
            throw new ArgumentException("Expected a private absolute workspace, bounded capacity and a 256-bit key.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(profile))
            throw new InvalidOperationException("Workspace authority requires a private local user profile.");
        string identity = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        string name = IdentityKey(identity) + ".head";
        legacyAnchor = Path.Combine(profile, "CircuitWeave", "HardwareBridge", "Authority", name);
        string machine = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            : "/var/lib";
        if (!Path.IsPathFullyQualified(machine))
            throw new InvalidOperationException("A machine authority directory is required.");
        string anchors = Path.Combine(machine, "CircuitWeave", "HardwareBridge", "Authority");
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string path in new[] { profile, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), root })
        {
            if (string.IsNullOrEmpty(path)) continue;
            string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (anchors.Equals(parent, comparison) || anchors.StartsWith(parent + Path.DirectorySeparatorChar, comparison) ||
                root.Equals(anchors, comparison) || root.StartsWith(anchors + Path.DirectorySeparatorChar, comparison))
                throw new InvalidDataException("Machine authority must be independent of the workspace and user profile.");
        }
        anchor = Path.Combine(anchors, name);
        remote = RemoteWorkspaceAuthority.FromHost(root);
        this.capacity = capacity;
        this.budget = budget;
        if (recoveryOnly && create)
            throw new ArgumentException("Local recovery requires an existing workspace.", nameof(create));
        key = authorityKey.ToArray();
        if (recoveryOnly) return;
        using AuthorityLock gate = Lock();
        if (create)
        {
            if (HeadExists(anchor) || HeadExists(legacyAnchor) || HeadExists(RecoveryFloorPath))
                throw new InvalidOperationException("Workspace path already has a trusted head.");
            if (Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != "authority.lock"))
                throw new InvalidOperationException("Workspace initialization requires an empty private directory.");
            if (remote?.Read() is not null)
                throw new InvalidOperationException("External workspace slot already enrolled.");
            Commit(new(1, capacity, budget, DateTime.UtcNow.Ticks, new(), new(), new()));
        }
        else
        {
            State state = Load(enrollLegacy: true);
            RemoveOrphans(state, afterCommit: false);
        }
    }

    private string Local(string name)
    {
        string path = Path.Combine(root, name);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).LinkTarget is not null)
            throw new InvalidDataException("Workspace links are forbidden.");
        return path;
    }

    private sealed class AuthorityLock(FileStream machine, FileStream local, ProjectPinMeasurement? measurement) : IDisposable
    {
        private readonly long acquired = System.Diagnostics.Stopwatch.GetTimestamp();
        private int measured;

        public void Dispose()
        {
            try { local.Dispose(); }
            finally
            {
                try { machine.Dispose(); }
                finally
                {
                    if (Interlocked.Exchange(ref measured, 1) == 0)
                    {
                        long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - acquired;
                        Interlocked.Add(ref authorityLockHeldTicks, elapsed);
                        if (measurement is not null) measurement.LockHeldTicks += elapsed;
                    }
                }
            }
        }
    }

    private AuthorityLock Lock(CancellationToken token = default)
    {
        for (DirectoryInfo? d = new(root); d is not null; d = d.Parent)
            if (!d.Exists || (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Expected an existing private workspace without redirects.");
        for (DirectoryInfo? parent = new(Path.GetDirectoryName(anchor)!); parent is not null; parent = parent.Parent)
        {
            if (parent.LinkTarget is not null || parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0 ||
                string.Equals(parent.FullName, root, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("Authority must reside outside the workspace without redirects.");
        }
        token.ThrowIfCancellationRequested();
        string machineDirectory = Path.GetDirectoryName(anchor)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(machineDirectory);
        else Directory.CreateDirectory(machineDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (new FileInfo(anchor).LinkTarget is not null)
            throw new InvalidDataException("Linked authority head.");
        // Restoring the directory may replace its lock file. Keep the independent
        // machine lock through recovery, all workspace writes and the head swap.
        string lockPath = anchor + ".lock";
        if (new FileInfo(lockPath).LinkTarget is not null)
            throw new InvalidDataException("Linked machine authority lock.");
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Increment(ref authorityLockAttempts);
        ProjectPinMeasurement? measurement = CurrentProjectPinMeasurement;
        try { return OpenAuthorityLock(lockPath, measurement, token); }
        catch
        {
            Interlocked.Increment(ref authorityLockFailures);
            throw;
        }
        finally
        {
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            Interlocked.Add(ref authorityLockAcquisitionTicks, elapsed);
            if (measurement is not null) measurement.LockAcquisitionTicks += elapsed;
        }
    }

    private AuthorityLock OpenAuthorityLock(string lockPath, ProjectPinMeasurement? measurement, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileStream? machine = null;
        long retryUntil = System.Diagnostics.Stopwatch.GetTimestamp() +
            (long)(System.Diagnostics.Stopwatch.Frequency * 5.0);
        while (machine is null)
        {
            token.ThrowIfCancellationRequested();
            try { machine = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (System.Diagnostics.Stopwatch.GetTimestamp() < retryUntil)
            {
                Thread.Sleep(50);
            }
        }
        try
        {
            GeneratedOutputCapture.CheckSingleLink(machine);
            token.ThrowIfCancellationRequested();
            FileStream local = new FileStream(Local("authority.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                GeneratedOutputCapture.CheckSingleLink(local);
                token.ThrowIfCancellationRequested();
                return new(machine, local, measurement);
            }
            catch { local.Dispose(); throw; }
        }
        catch
        {
            machine.Dispose();
            throw;
        }
    }

    private byte[] Read(string name, int max, CancellationToken token = default, IncrementalHash? hash = null)
    {
        long bytesRead = 0;
        if (name != Ledger && name != Prepared) return ReadCore(name, max, token, hash, false, ref bytesRead);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        CoreHlsLedgerOperationOutcomeV1 outcome = CoreHlsLedgerOperationOutcomeV1.Failed;
        Interlocked.Increment(ref ledgerReads);
        try
        {
            byte[] result = ReadCore(name, max, token, hash, true, ref bytesRead);
            outcome = CoreHlsLedgerOperationOutcomeV1.Completed;
            return result;
        }
        catch (OperationCanceledException)
        {
            outcome = CoreHlsLedgerOperationOutcomeV1.Canceled;
            Interlocked.Increment(ref ledgerReadCanceled);
            throw;
        }
        catch
        {
            Interlocked.Increment(ref ledgerReadFailures);
            throw;
        }
        finally
        {
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            Interlocked.Add(ref ledgerReadTicks, elapsed);
            Volatile.Write(ref lastLedgerRead, new(bytesRead, elapsed, outcome));
            if (CurrentProjectPinMeasurement is { } measurement)
            {
                measurement.Reads++;
                measurement.ReadBytes += bytesRead;
                measurement.ReadTicks += elapsed;
            }
        }
    }

    private byte[] ReadCore(string name, int max, CancellationToken token, IncrementalHash? hash, bool ledger, ref long bytesRead)
    {
        token.ThrowIfCancellationRequested();
        using FileStream stream = GeneratedOutputCapture.OpenPinnedRead(Local(name));
        long length = stream.Length;
        if (length < 1 || length > max) throw new InvalidDataException("Invalid workspace file size.");
        byte[] bytes = new byte[(int)length];
        for (int offset = 0; offset < bytes.Length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> chunk = bytes.AsSpan(offset, Math.Min(bytes.Length - offset, 65536));
            int offsetInChunk = 0;
            while (offsetInChunk < chunk.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = stream.Read(chunk[offsetInChunk..]);
                if (count == 0)
                {
                    token.ThrowIfCancellationRequested();
                    throw new EndOfStreamException();
                }
                offsetInChunk += count;
                if (ledger)
                {
                    bytesRead += count;
                    Interlocked.Add(ref ledgerReadBytes, count);
                }
            }
            hash?.AppendData(chunk);
        }
        token.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1 || stream.Length != length)
            throw new InvalidDataException("Workspace changed while reading.");
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    // File.Exists also returns false for access failures. Enrollment is permitted
    // only when the authority file is positively absent.
    private static bool HeadExists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Invalid authority head.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static byte[] ReadHead(string path)
    {
        using FileStream input = GeneratedOutputCapture.OpenPinnedRead(path);
        var head = new byte[32];
        input.ReadExactly(head);
        if (input.ReadByte() != -1) throw new InvalidDataException("Invalid authority head.");
        return head;
    }

    // Machine-side lower bound, never a substitute for a live authenticated authority read.
    private string RecoveryFloorPath => anchor + ".generation.v1";

    private AuthorityHead? ReadRecoveryFloor()
    {
        if (!HeadExists(RecoveryFloorPath)) return null;
        if (remote is null) throw new InvalidDataException("A remote-bound workspace requires its authority.");
        using FileStream file = GeneratedOutputCapture.OpenPinnedRead(RecoveryFloorPath);
        long length = file.Length;
        if (length is <= 32 or > 4096) throw new InvalidDataException("Invalid recovery floor size.");
        byte[] bytes = new byte[(int)length];
        try { file.ReadExactly(bytes); }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("Recovery floor shrank during read.", error);
        }
        if (file.ReadByte() != -1 || file.Length != length)
            throw new InvalidDataException("Recovery floor changed during read.");
        RecoveryFloor floor = WorkspaceAuthorityProtocol.Verify<RecoveryFloor>(bytes, key);
        if (floor.Schema != "hardwarebridge/workspace-generation/v1" || floor.Slot != remote.Slot ||
            floor.Workspace != Path.GetFileName(anchor) || floor.Head is not { Generation: > 0 } ||
            !WorkspaceAuthorityProtocol.Digest(floor.Head.Digest))
            throw new InvalidDataException("Recovery floor belongs to another workspace or authority.");
        return floor.Head;
    }

    private sealed record RecoveryFloor(string Schema, string Workspace, string Slot, AuthorityHead Head);

    private void PersistRecoveryFloor(AuthorityHead head, AuthorityHead? prior)
    {
        if (prior == head) return;
        if (prior is not null && prior.Generation >= head.Generation)
            throw new InvalidDataException("Cannot regress the machine recovery floor.");
        RecoveryFloor record = new RecoveryFloor("hardwarebridge/workspace-generation/v1", Path.GetFileName(anchor), remote!.Slot, head);
        InstallMachineRecord(RecoveryFloorPath, WorkspaceAuthorityProtocol.Sign(record, key), prior is not null);
        if (ReadRecoveryFloor() != head) throw new InvalidDataException("Recovery floor readback failed.");
    }

    private State Load(bool enrollLegacy = false, CancellationToken token = default,
        CoreHlsAdvanceUncertainException? expectedAdvance = null, bool reconcile = false,
        bool requireResolvedPreparation = false, bool skipMaintenance = false, AuthorityHead? expectedRecovery = null,
        Action<State>? validateRecovery = null)
    {
        token.ThrowIfCancellationRequested();
        byte[] bytes;
        AuthorityHead? priorFloor = ReadRecoveryFloor();
        remoteHead = remote?.Read(token);
        if ((reconcile || (skipMaintenance && remote is not null)) && remoteHead is null)
            throw new InvalidDataException("Reconciliation requires an enrolled authority head.");
        AuthorityHead? exactHead = expectedRecovery;
        if (expectedAdvance is not null)
        {
            if (remote is null && !OwnsMachineAdvance(expectedAdvance))
                throw new InvalidDataException("Workspace does not own the proposed ledger revision.");
            exactHead = new(expectedAdvance.ProposedGeneration, expectedAdvance.ProposedLedgerSha256);
        }
        if (exactHead is not null)
        {
            bool exact = remote is null
                ? exactHead.Generation == 0 && Convert.ToHexStringLower(ReadHead(anchor)) == exactHead.Digest
                : remoteHead == exactHead;
            if (!exact) throw new InvalidDataException("Authority does not report the proposed ledger revision.");
        }
        if (priorFloor is not null && (remoteHead is null || remoteHead.Generation < priorFloor.Generation ||
            remoteHead.Generation == priorFloor.Generation && remoteHead != priorFloor))
            throw new InvalidDataException("External authority conflicts with the durable machine generation.");
        bool machineBound = HeadExists(anchor);
        bool legacyBound = false;
        bool promotePrepared = false;
        byte[]? recoveredHead = null;
        if (remoteHead is { } external)
        {
            byte[] authoritative = Convert.FromHexString(external.Digest);
            // A lost response can leave the committed bytes in the prepared file.
            byte[]? prepared = HeadExists(Local(Prepared)) ? Read(Prepared, MaxLedger, token) : null;
            // A read of the predecessor cannot rule out an Advance still in
            // flight. Keep the candidate and its blobs until the authority
            // confirms it or independent recovery resolves the transaction.
            bytes = prepared ?? Read(Ledger, MaxLedger, token);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), authoritative))
            {
                if (prepared is not null)
                    throw new IOException("Prepared workspace advance is unconfirmed. Reconcile with the authority before reuse or GC.");
                throw new InvalidDataException("External authority rejected stale or foreign workspace data.");
            }
            trustedHead = machineBound ? ReadHead(anchor) : null;
            if (trustedHead is null || !CryptographicOperations.FixedTimeEquals(trustedHead, authoritative))
                recoveredHead = authoritative;
            promotePrepared = prepared is not null;
            machineBound = true;
        }
        else
        {
            if (remote is not null && HeadExists(Local(Prepared)))
                throw new IOException("Workspace enrollment is unconfirmed. Preserve the prepared ledger for independent recovery.");
            if (!machineBound && (!enrollLegacy || trustedHead is not null))
                throw new InvalidDataException("Missing machine authority head.");
            legacyBound = !machineBound && HeadExists(legacyAnchor);
            if (machineBound || legacyBound)
            {
                byte[] head = ReadHead(machineBound ? anchor : legacyAnchor);
                if (machineBound) trustedHead = head;
                byte[]? preparedBytes = null;
                if (HeadExists(Local(Prepared)))
                {
                    byte[] candidate = Read(Prepared, MaxLedger, token);
                    if (CryptographicOperations.FixedTimeEquals(head, SHA256.HashData(candidate)))
                    {
                        preparedBytes = candidate;
                        promotePrepared = true;
                    }
                }
                bytes = preparedBytes ?? Read(Ledger, MaxLedger, token);
                if (preparedBytes is null && !CryptographicOperations.FixedTimeEquals(head, SHA256.HashData(bytes)))
                    throw new InvalidDataException("Workspace authority rollback or unexpected ledger replacement.");
            }
            else
            {
                bytes = Read(Ledger, MaxLedger, token);
            }
        }
        // Authenticate the selected bytes once, before deserialization or promotion.
        token.ThrowIfCancellationRequested();
        if (bytes.Length <= 32 || !CryptographicOperations.FixedTimeEquals(bytes.AsSpan(0, 32),
                HMACSHA256.HashData(key, bytes.AsSpan(32))))
            throw new InvalidDataException("Invalid workspace authority.");
        State state;
        try
        {
            state = JsonSerializer.Deserialize<State>(bytes.AsSpan(32), LedgerJson)
                ?? throw new InvalidDataException("Empty workspace ledger.");
        }
        catch (JsonException error) { throw new InvalidDataException("Malformed workspace ledger.", error); }
        long now = DateTime.UtcNow.Ticks;
        if (state.Version is < 1 or > 16 || machineBound != (state.Version >= 9) ||
            (state.Version is 10 or 12 or 14 or 16) != (remoteHead is not null) ||
            (state.Version is 11 or 12 or 15 or 16) != (state.PhysicalVariants is not null) ||
            (state.Version >= 13) != (state.LocalPublications is not null) ||
            state.Generation != (remoteHead?.Generation ?? 0) ||
            legacyBound != (state.Version == 8) ||
            state.Version == 7 && state.RunSegments is null || state.Version < 7 && state.RunSegments is not null ||
            state.Version >= 8 && (state.RunPages is null || state.RunPages.Length != (state.RunSegments?.Length ?? 0) ||
                state.RunPages.Any(pages => pages is not { Length: PagesPerSegment } || !ValidPageIndex(pages))) ||
            state.Consumed is not { Count: <= RunsPerSegment } ||
            state.Clock <= 0 || state.Blobs is not { Count: <= 4096 } || state.Active is null || state.Active.Count > capacity ||
            state.Active.Any(row => !IsSha256(row.Key) || row.Value is not { Id: var leaseId } ||
                row.Value.Until <= 0 || row.Value.Until > DateTime.MaxValue.Ticks ||
                row.Value.Until - state.Clock > TimeSpan.TicksPerHour ||
                leaseId == Guid.Empty || !IsSha256(row.Value.Capture) || !state.Blobs.ContainsKey(row.Value.Capture)) ||
            state.Active.Values.Select(lease => lease.Id).Distinct().Count() != state.Active.Count ||
            state.RunSegments is { } segments && (segments.Length is 0 or > MaxRunSegments ||
                segments.Any(digest => !IsSha256(digest)) || segments.Distinct().Count() != segments.Length) ||
            (state.Version >= 2) != (state.ProjectCaptures is not null) ||
            state.ProjectCaptures is { } pins && (pins.Count > 4096 || pins.Values.Any(id => !state.Blobs.ContainsKey(id))) ||
            state.Blobs.Any(row => row.Value is null || !IsSha256(row.Key) || row.Key != row.Value.Capture ||
                !IsSha256(row.Value.Snapshot) || row.Value.Length is < 1 or > CoreCSharpHlsRequestV2.MaxRequestBytes ||
                row.Value.Graph is { } graph && (state.Version < 3 || graph.Length != 64 ||
                    !graph.All(char.IsAsciiHexDigitLower))) ||
            state.Blobs.Values.Sum(blob => (long)blob.Length) > budget ||
            state.StageRoots is { } stageRoots && (state.Version < 5 ||
                stageRoots.Any(pair => state.ProjectCaptures?.ContainsKey(pair.Key) != true ||
                    pair.Value is not { Length: <= 256 } ||
                    pair.Value.Any(stage => !ValidStageRoot(stage) || stage.WorkspaceOwned && state.Version < 6) ||
                    pair.Value.Select(stage => (stage.Stage, stage.StageKeySha256)).Distinct().Count() != pair.Value.Length)) ||
            state.Capacity != capacity || state.Budget != budget || now < state.Clock)
            throw new InvalidDataException("Workspace contract or clock mismatch.");
        if (state.LocalPublications is { } local &&
            (local.Count is < 1 or > 4096 ||
             local.Values.Any(entry => entry is null || entry.InvocationId == Guid.Empty || entry.AttemptId == Guid.Empty ||
                 entry.ClaimId == Guid.Empty || entry.Generation <= 0 || entry.LeaseId == Guid.Empty ||
                 !IsSha256(entry.IntentSha256) || entry.LeaseDeadlineUtcTicks <= 0 ||
                 entry.LeaseDeadlineUtcTicks > DateTime.MaxValue.Ticks ||
                 !IsSha256(entry.AppliedRunManifestSha256) || !IsSha256(entry.WorkspaceManifestSha256) || !IsSha256(entry.SnapshotAddress) ||
                 entry.PredecessorManifestSha256 is { } predecessor && !IsSha256(predecessor) ||
                 entry.ScalarCheckpointCaptureSha256 is { } checkpoint &&
                     (!IsSha256(checkpoint) || checkpoint == entry.CaptureSha256 ||
                      entry.PredecessorManifestSha256 is null || !state.Blobs.ContainsKey(checkpoint)) ||
                 !IsSha256(entry.CaptureSha256) || !state.Blobs.ContainsKey(entry.CaptureSha256)) ||
             local.Keys.Any(id => state.ProjectCaptures?.ContainsKey(id) == true) ||
             local.Values.Select(entry => entry.Generation).Distinct().Count() != local.Count))
            throw new InvalidDataException("Invalid Local publication ledger.");
        if (state.PhysicalVariants is { } owners)
        {
            HashSet<Guid> identities = new HashSet<Guid>();
            if (owners.Count > 4096) throw new InvalidDataException("Variant ledger exceeds capacity.");
            foreach ((string? id, VariantOwner? owner) in owners)
            {
                if (owner is null || owner.RetentionId == Guid.Empty || !identities.Add(owner.RetentionId) ||
                    owner.SourceProjectId == id || state.ProjectCaptures?.ContainsKey(id) != true ||
                    state.StageRoots?.GetValueOrDefault(id)?.Any(root => !root.WorkspaceOwned) == true)
                    throw new InvalidDataException("Invalid physical variant ownership.");
                ValidateProjectId(owner.SourceProjectId);
                _ = Project(state, id);
            }
        }
        if (remote is not null && remoteHead is null &&
            remote.EnrollmentSha256 != Convert.ToHexStringLower(SHA256.HashData(bytes)))
            throw new InvalidDataException("Initial authority enrollment requires a trusted ledger SHA-256.");
        if (state.Publication is { } pending)
        {
            if (exactHead is not null || reconcile || skipMaintenance)
                throw new InvalidDataException("Retention recovery cannot finalize another publication.");
            if (state.Version < 4 || state.ProjectCaptures is null || !state.Blobs.ContainsKey(pending.Capture) ||
                !ValidOutput(pending.Request) || !ValidOutput(pending.Receipt) ||
                pending.Request.Length > CoreCSharpHlsRequestV2.MaxRequestBytes || pending.Receipt.Length > 1048576 ||
                string.Equals(pending.Request.Path, pending.Receipt.Path, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("Invalid publication intent.");
            ValidateProjectId(pending.Project);
        }
        validateRecovery?.Invoke(state);
        token.ThrowIfCancellationRequested();
        // A matching digest alone must never promote an unsupported or malformed ledger.
        if (remoteHead is not null) PersistRecoveryFloor(remoteHead, priorFloor);
        if (recoveredHead is not null) InstallMachineHead(recoveredHead);
        if (promotePrepared)
        {
            InstallFile(Local(Prepared), Local(Ledger), true);
            if (!Read(Ledger, MaxLedger).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException("Recovered ledger changed during promotion.");
        }
        // Recover authenticated prepared bytes only. Enrollment, publication and
        // lease expiry maintenance below can advance the authoritative ledger.
        // Load promotes authenticated preparations. A remaining preparation
        // can still reference blobs and stages outside the current ledger.
        if (requireResolvedPreparation && HeadExists(Local(Prepared)))
            throw new InvalidDataException("Prepared workspace advance remains unresolved. Reclamation deferred.");
        if (exactHead is not null || reconcile || skipMaintenance) return state;
        if (!machineBound || remote is not null && remoteHead is null)
        {
            state = state with { Version = 9, ProjectCaptures = state.ProjectCaptures ?? new(StringComparer.Ordinal),
                RunPages = (state.RunSegments ?? []).Select(digest => ReadSegmentIndex(digest, token)).ToArray() };
            Commit(state);
        }
        if (state.Publication is { } intent)
        {
            try { state = FinishPublication(state, intent); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                InvalidOperationException or InvalidDataException)
            {
                throw intent.Interrupted(this, error);
            }
        }
        // Recovery can involve a remote authority round trip. Expire against
        // the time at which we hand the recovered state to the caller.
        long recoveredAt = DateTime.UtcNow.Ticks;
        if (recoveredAt < now) throw new InvalidDataException("Workspace clock moved backwards during recovery.");
        now = recoveredAt;
        var expired = state.Active.Where(p => p.Value.Until <= now).Select(p => p.Key).ToList();
        foreach (var id in expired) state.Active.Remove(id);
        state = state with { Clock = now };
        // A lost expiry acknowledgement must not be attributed to the caller's
        // subsequent operation. ReadLeaseAdvance stops before this maintenance.
        if (expired.Count != 0)
        {
            CommitLeaseRemoval(state, expired, expiry: true);
            token.ThrowIfCancellationRequested();
        }
        return state;
    }

    private static void InstallFile(string source, string destination, bool overwrite)
    {
        WorkspaceAuthorityProtocol.InstallRecord(source, destination, overwrite);
        WorkspaceAuthorityProtocol.SyncDirectory(destination);
    }

    private void Write(string name, ReadOnlySpan<byte> bytes, bool replace, CancellationToken token = default, Action? beforeInstall = null)
    {
        string temp = Local("pending.v1");
        bool owned = false;
        try
        {
            using (FileStream output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                while (!bytes.IsEmpty)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(bytes.Length, 65536);
                    output.Write(bytes[..count]);
                    bytes = bytes[count..];
                }
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            beforeInstall?.Invoke();
        }
        catch (Exception refusal) when (beforeInstall is not null && owned)
        {
            // CreateNew succeeded and installation has not started.
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                refusal.Data["CircuitWeave.HardwareBridge.BundleCleanupFailure"] = cleanup;
            }
            throw;
        }
        InstallFile(temp, Local(name), replace);
    }

    private void Commit(State state, Action? validateScope = null, CancellationToken token = default)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        long preparedBytes = 0;
        long? generation = null;
        byte[]? proposedHead = null;
        CoreHlsLedgerOperationOutcomeV1 outcome = CoreHlsLedgerOperationOutcomeV1.Failed;
        Interlocked.Increment(ref ledgerCommits);
        try
        {
            CommitCore(state, ref preparedBytes, ref generation, ref proposedHead, validateScope, token);
            outcome = CoreHlsLedgerOperationOutcomeV1.Completed;
            Interlocked.Increment(ref ledgerCommitted);
        }
        catch (CoreHlsAdvanceUncertainException)
        {
            outcome = CoreHlsLedgerOperationOutcomeV1.CommitUnknown;
            Interlocked.Increment(ref ledgerUnknown);
            throw;
        }
        catch (OperationCanceledException)
        {
            outcome = CoreHlsLedgerOperationOutcomeV1.Canceled;
            Interlocked.Increment(ref ledgerCommitCanceled);
            throw;
        }
        catch
        {
            Interlocked.Increment(ref ledgerCommitFailures);
            throw;
        }
        finally
        {
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            Interlocked.Add(ref ledgerCommitTicks, elapsed);
            Volatile.Write(ref lastLedgerCommit, new(preparedBytes, elapsed, outcome, generation,
                proposedHead is null ? null : Convert.ToHexStringLower(proposedHead)));
            if (CurrentProjectPinMeasurement is { } measurement)
            {
                measurement.Commits++;
                measurement.PreparedBytes += preparedBytes;
                measurement.CommitTicks += elapsed;
            }
        }
    }

    private void CommitCore(State state, ref long preparedBytes, ref long? generation, ref byte[]? proposedHead,
        Action? validateScope, CancellationToken token)
    {
        state = state with { Version = (remote is null ? 9 : 10) + (state.PhysicalVariants is null ? 0 : 2) +
                (state.LocalPublications is null ? 0 : 4),
            Generation = remote is null ? 0 : checked((remoteHead?.Generation ?? 0) + 1),
            ProjectCaptures = state.ProjectCaptures ?? new(StringComparer.Ordinal), RunPages = state.RunPages ?? [] };
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(state);
        if (data.Length > MaxLedger - 32) throw new InvalidOperationException("Authority budget exhausted.");
        File.Delete(Local("pending.v1"));
        byte[] bytes = [.. HMACSHA256.HashData(key, data), .. data];
        byte[] nextHead = SHA256.HashData(bytes);
        // This is the proposed head until the existing authority protocol confirms it.
        generation = remote is null ? null : state.Generation;
        proposedHead = nextHead;
        AuthorityHead? prior = remote is null ? null : ReadRecoveryFloor();
        if (remote is not null && prior != remoteHead)
            throw new InvalidDataException("Machine generation changed during commit.");
        Write(Prepared, bytes, replace: remote is null, token, validateScope);
        preparedBytes = bytes.Length;
        Interlocked.Add(ref ledgerPreparedBytes, bytes.Length);
        bool advanceStarted = false;
        try
        {
            if (trustedHead is not null && !CryptographicOperations.FixedTimeEquals(trustedHead, ReadHead(anchor)))
                throw new InvalidDataException("Machine authority changed during workspace commit.");
            if (remote is not null)
            {
                if (ReadRecoveryFloor() != prior) throw new InvalidDataException("Recovery floor changed during prepare.");
                if (validateScope is not null && remote.Read(token) != remoteHead)
                    throw new InvalidDataException("External authority changed during guarded prepare.");
                validateScope?.Invoke();
                if (validateScope is not null) token.ThrowIfCancellationRequested();
                advanceStarted = true;
                remoteHead = remote.Advance(remoteHead, nextHead);
                PersistRecoveryFloor(remoteHead, prior);
            }
            else
            {
                validateScope?.Invoke();
                if (validateScope is not null) token.ThrowIfCancellationRequested();
                advanceStarted = true;
            }
            InstallMachineHead(nextHead);
            InstallFile(Local(Prepared), Local(Ledger), true);
        }
        catch (Exception refusal) when (validateScope is not null && !advanceStarted)
        {
            // The locked proposal has not reached either authority.
            try { File.Delete(Local(Prepared)); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                refusal.Data["CircuitWeave.HardwareBridge.PreparedCleanupFailure"] = cleanup;
            }
            throw;
        }
        catch (Exception error) when ((remote is not null || (validateScope is not null && advanceStarted)) &&
            error is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        {
            throw new CoreHlsAdvanceUncertainException(state.Generation, Convert.ToHexStringLower(nextHead),
                Path.GetFileName(anchor), remote?.Slot ?? "", prior, error);
        }
    }

    private void InstallMachineHead(byte[] nextHead)
    {
        InstallMachineRecord(anchor, nextHead, trustedHead is not null);
        trustedHead = nextHead;
    }

    private static void InstallMachineRecord(string destination, byte[] bytes, bool replace)
    {
        string temp = destination + "." + Guid.NewGuid().ToString("N");
        bool owned = false;
        try
        {
            using (FileStream output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                output.Write(bytes);
                output.Flush(true);
            }
            InstallFile(temp, destination, overwrite: replace);
            owned = false;
        }
        finally { if (owned) File.Delete(temp); }
    }

    private static readonly System.Text.Encoding IdentityEncoding = new System.Text.UTF8Encoding(false, true);

    private const string LocalRunPrefix = "local/v1/";

    private static string RunKey(string id)
    {
        if (id.StartsWith(LocalRunPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("A Local store lease requires its issuing Host scope.");
        return IdentityKey(id);
    }

    private static string LocalRunKey(Guid attempt) =>
        IdentityKey(LocalRunPrefix + attempt.ToString("N"));

    private static string LocalClaimKey(Guid claim) =>
        IdentityKey(LocalRunPrefix + "claim/" + claim.ToString("N"));

    private static string IdentityKey(string id)
    {
        try
        {
            // Replacement encoding would map distinct malformed identifiers to the same key.
            return Convert.ToHexStringLower(SHA256.HashData(IdentityEncoding.GetBytes(id)));
        }
        catch (System.Text.EncoderFallbackException error)
        {
            throw new InvalidDataException("Workspace identity contains invalid Unicode.", error);
        }
    }

    // Verification-only callers do not need a second full capture in memory.
    private FileStream OpenVerifiedBlob(Blob blob, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        FileStream stream = GeneratedOutputCapture.OpenPinnedRead(Local(blob.Capture + ".capture"));
        try
        {
            VerifyContent(stream, blob, token);
            Interlocked.Add(ref verifiedBytes, blob.Length);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static void VerifyContent(FileStream stream, Blob blob, CancellationToken token)
    {
        if (stream.Length != blob.Length)
            throw new InvalidDataException("Workspace capture length mismatch.");
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[16384];
        int remaining = blob.Length;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = stream.Read(buffer[..Math.Min(buffer.Length, remaining)]);
            if (count == 0) throw new InvalidDataException("Workspace capture was truncated.");
            hash.AppendData(buffer[..count]);
            remaining -= count;
        }
        if (stream.ReadByte() != -1 || stream.Length != blob.Length ||
            Convert.ToHexStringLower(hash.GetHashAndReset()) != blob.Capture)
            throw new InvalidDataException("Workspace capture digest mismatch.");
    }

    private byte[] ReadBlob(Blob blob, CancellationToken token)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = Read(blob.Capture + ".capture", blob.Length, token, hash);
        if (bytes.Length != blob.Length || Convert.ToHexStringLower(hash.GetHashAndReset()) != blob.Capture)
            throw new InvalidDataException("Workspace capture digest mismatch.");
        Interlocked.Add(ref verifiedBytes, bytes.Length);
        return bytes;
    }

    private static CoreHlsProjectRetentionV1 Project(State state, string projectId)
    {
        ValidateProjectId(projectId);
        if (state.ProjectCaptures is null || !state.ProjectCaptures.TryGetValue(projectId, out var capture) ||
            !state.Blobs.TryGetValue(capture, out Blob? blob))
            throw new InvalidDataException("Project retention changed or missing.");
        if (blob.Graph is null)
            throw new InvalidDataException("Reopen the legacy capture by its exact pins to establish compiler graph identity.");
        return new(projectId, blob.Snapshot, blob.Capture, blob.Graph);
    }

    internal CoreHlsProjectRetentionV1 GetProjectRetention(string projectId)
    {
        using AuthorityLock gate = Lock();
        return Project(Load(), projectId);
    }

    private static void CheckSourceProject(State state, CoreHlsProjectRetentionV1? project)
    {
        if (project is null || state.ProjectCaptures?.ContainsKey(project.ProjectId) != true)
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Missing, "Source project pin is missing.");
        if (state.PhysicalVariants?.ContainsKey(project.ProjectId) == true)
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Incompatible,
                "Physical variants require their exact retention ID and roots.");
        if (Project(state, project.ProjectId) != project)
            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale, "Source project pin has changed.");
    }

    internal byte[] Reopen(string snapshot, string capture, CoreHlsProjectRetentionV1? project,
        CancellationToken token, CoreHlsVariantRetentionV1? selection, bool requireSource,
        ref CoreHlsProjectPinV1? revision, Action<int, IEnumerable<Guid>> checkCapacity)
    {
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        // A caller-approved revision must fail as a conflict even when the
        // old project has disappeared. Avoid reading a stale capture first.
        CheckRevision(state, revision);
        if (requireSource)
        {
            CheckSourceProject(state, project);
            // Legacy callers approve the retention only. Fence adaptation
            // against concurrent changes without claiming prior approval.
            revision ??= CurrentProjectPin(state, project!.ProjectId);
        }
        if (!state.Blobs.TryGetValue(capture, out Blob? blob) || blob.Snapshot != snapshot)
            throw new InvalidDataException("Unknown snapshot and capture pair.");
        if (project is not null && Project(state, project.ProjectId) != project)
            throw new InvalidDataException("Project retention changed before reopen.");
        if (selection is not null) CheckSelection(state, selection, project);
        if (blob.Length is < 1 or > CoreCSharpHlsRequestV2.MaxRequestBytes)
            throw new InvalidDataException("Retained capture exceeds the request budget.");
        checkCapacity(blob.Length, state.Active.Values.Select(lease => lease.Id));
        return ReadBlob(blob, token);
    }

    // The authority ledger authenticates the segment addresses. A segment contains
    // sorted binary SHA-256 run keys, independent of lease and capture lifetimes.
    private const int RunsPerSegment = 65536;
    private const int RunKeyBytes = 32;
    private const int MaxRunSegments = 32;
    private const int RunSegmentBytes = RunsPerSegment * RunKeyBytes;

    private const int PagesPerSegment = 128;
    private const int PageBytes = RunSegmentBytes / PagesPerSegment;

    private RunPage[] ReadSegmentIndex(string digest, CancellationToken token)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = Read(digest + ".run-keys", RunSegmentBytes, token, hash);
        if (bytes.Length != RunSegmentBytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != digest)
            throw new InvalidDataException("Run identity segment failed integrity validation.");
        return IndexSegment(bytes);
    }

    private static bool ValidPageIndex(RunPage[] pages)
    {
        string? previous = null;
        foreach (RunPage? page in pages)
        {
            if (page is null || !IsSha256(page.First) || !IsSha256(page.Digest) ||
                string.CompareOrdinal(previous, page.First) >= 0) return false;
            previous = page.First;
        }
        return true;
    }

    private static RunPage[] IndexSegment(byte[] bytes)
    {
        for (int offset = RunKeyBytes; offset < bytes.Length; offset += RunKeyBytes)
            if (bytes.AsSpan(offset - RunKeyBytes, RunKeyBytes).SequenceCompareTo(bytes.AsSpan(offset, RunKeyBytes)) >= 0)
                throw new InvalidDataException("Run archive keys must be unique and strictly ordered.");
        RunPage[] pages = new RunPage[PagesPerSegment];
        for (int index = 0; index < pages.Length; index++)
        {
            Span<byte> page = bytes.AsSpan(index * PageBytes, PageBytes);
            pages[index] = new(Convert.ToHexStringLower(page[..RunKeyBytes]),
                Convert.ToHexStringLower(SHA256.HashData(page)));
        }
        return pages;
    }

    private bool IsConsumed(State state, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (state.Consumed.Contains(id)) return true;
        byte[] keyBytes = Convert.FromHexString(id);
        var segments = state.RunSegments ?? [];
        byte[] segment = segments.Length == 0 ? [] : new byte[PageBytes];
        for (int number = 0; number < segments.Length; number++)
        {
            token.ThrowIfCancellationRequested();
            RunPage[] pages = state.RunPages![number];
            int page = 0;
            int upper = pages.Length;
            while (page + 1 < upper)
            {
                int middle = (page + upper) / 2;
                if (string.CompareOrdinal(pages[middle].First, id) <= 0) page = middle;
                else upper = middle;
            }
            using FileStream input = GeneratedOutputCapture.OpenPinnedRead(Local(segments[number] + ".run-keys"));
            if (input.Length != RunSegmentBytes) throw new InvalidDataException("Invalid run segment length.");
            input.Position = page * PageBytes;
            input.ReadExactly(segment);
            if (Convert.ToHexStringLower(segment.AsSpan(0, RunKeyBytes)) != pages[page].First ||
                Convert.ToHexStringLower(SHA256.HashData(segment)) != pages[page].Digest)
                throw new InvalidDataException("Run identity page failed integrity validation.");
            int start = 0, end = PageBytes / RunKeyBytes;
            while (start < end)
            {
                int index = start + (end - start) / 2;
                int order = segment.AsSpan(index * RunKeyBytes, RunKeyBytes).SequenceCompareTo(keyBytes);
                if (order == 0) return true;
                if (order < 0) start = index + 1;
                else end = index;
            }
        }

        return false;
    }

    private void ValidateUnusedRun(State state, string id, CancellationToken token)
    {
        if (IsConsumed(state, id, token))
            throw new InvalidOperationException("Capture run was already consumed.");
        if (state.Consumed.Count == RunsPerSegment && (state.RunSegments?.Length ?? 0) >= MaxRunSegments)
            throw new InvalidOperationException($"Workspace run identity archive exhausted at {(MaxRunSegments + 1) * RunsPerSegment} consumed identities. Replay protection requires retaining the complete history.");
    }

    private State ConsumeRun(State state, string id, CancellationToken token, Action? beforeArchiveInstall = null)
    {
        token.ThrowIfCancellationRequested();
        if (state.Consumed.Count == RunsPerSegment)
        {
            var segments = state.RunSegments ?? [];
            var bytes = new byte[RunSegmentBytes];
            int offset = 0;
            foreach (var prior in state.Consumed.Order(StringComparer.Ordinal))
            {
                if (!IsSha256(prior)) throw new InvalidDataException("Invalid run identity in the workspace ledger.");
                Convert.FromHexString(prior).CopyTo(bytes, offset);
                offset += RunKeyBytes;
            }
            token.ThrowIfCancellationRequested();
            string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Write(digest + ".run-keys", bytes, false, token, beforeArchiveInstall);
            // Acquire commits the segment reference, new identity and lease together.
            state = state with { RunSegments = [.. segments, digest],
                RunPages = [.. state.RunPages!, IndexSegment(bytes)], Consumed = new(StringComparer.Ordinal) };
        }
        state.Consumed.Add(id);
        return state;
    }

    internal void Acquire(CoreHlsCaptureRunV1 run, ReadOnlySpan<byte> capture, CancellationToken token, bool reopen,
        string graph, CoreHlsProjectRetentionV1? project, CoreHlsVariantRetentionV1? selection, bool requireSource,
        CoreHlsProjectPinV1? revision)
    {
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        CheckRevision(state, revision);
        string id = RunKey(run.RunId);
        // Adaptation runs outside the workspace lock. Recheck the project edge
        // under the same lock that commits the new lease.
        if (requireSource) CheckSourceProject(state, project);
        if (graph.Length != 64 || !graph.All(char.IsAsciiHexDigitLower) ||
            project is not null && (!reopen || Project(state, project.ProjectId) != project ||
                project.CaptureSha256 != run.CaptureSha256 || project.SnapshotSha256 != run.SnapshotSha256 ||
                project.CompilerGraphSha256 != graph))
            throw new InvalidDataException("Project or compiler graph changed during capture admission.");
        if (state.Active.Count >= capacity)
            throw new InvalidOperationException("Workspace lease capacity exhausted.");
        if (run.LeaseId == Guid.Empty || state.Active.Values.Any(lease => lease.Id == run.LeaseId))
            throw new InvalidDataException("Workspace lease identity is missing or already active.");
        if (selection is not null)
        {
            CheckSelection(state, selection, project);
            VerifyRetainedStages(selection.Roots.ToArray(), token);
        }
        bool reused = state.Blobs.TryGetValue(run.CaptureSha256, out Blob? blob);
        if (blob is null && (reopen || state.Blobs.Count >= 4096 ||
            capture.Length > budget - state.Blobs.Values.Sum(b => (long)b.Length)))
            throw new InvalidOperationException("Capture no longer retained or workspace budget exhausted.");
        if (blob is not null && (blob.Snapshot != run.SnapshotSha256 || blob.Graph is not null && blob.Graph != graph))
            throw new InvalidDataException("Snapshot or compiler graph differs from retained capture.");
        ValidateUnusedRun(state, id, token);
        // ConsumeRun may write a new archive segment. Sweep only the old inventory.
        RemoveOrphans(state, afterCommit: false, token);
        state = ConsumeRun(state, id, token);
        if (blob is null)
        {
            blob = new(run.CaptureSha256, run.SnapshotSha256, capture.Length);
            state.Blobs.Add(blob.Capture, blob);
            token.ThrowIfCancellationRequested();
            string name = blob.Capture + ".capture";
            Write(name, capture, false, token);
        }
        using FileStream captureLease = OpenVerifiedBlob(blob, token);
        state.Blobs[blob.Capture] = blob with { Graph = graph };
        state = state with { Version = Math.Max(3, state.Version), ProjectCaptures = state.ProjectCaptures ?? new(StringComparer.Ordinal) };
        Lease lease = new Lease(run.LeaseId, blob.Capture, checked(state.Clock + TimeSpan.TicksPerHour));
        RequireLiveLease(state, lease);
        state.Active.Add(id, lease);
        token.ThrowIfCancellationRequested();
        CommitLiveLease(state, id, lease, run.SnapshotSha256);
        if (reused) Interlocked.Increment(ref reusedCaptures);
        else Interlocked.Increment(ref newCaptures);
        if (reopen) Interlocked.Increment(ref reopens);
    }

    internal LocalPublicationScope.StoreAdmission AdmitLocal(LocalPublicationScope scope, CancellationToken token)
    {
        scope.CheckBinding(scope.ClaimId, scope.Origin, token);
        var retained = scope.RetainedRun;
        string? birPin = retained.Compilation.BehavioralBoundarySha256;
        var birDocuments = retained.Documents.Where(document =>
            Path.GetFileName(document.Path) == "scalar-stage.json.scalar-bir.json").Take(2).ToArray();
        if (retained.Documents.IsDefaultOrEmpty || retained.Documents.Length > 22 + (birPin is null ? 0 : 1) ||
            (birPin is null ? birDocuments.Length != 0 : birDocuments is not [var bir] || bir.Sha256 != birPin))
            throw new InvalidDataException("Local capture documents unavailable.");
        string? approvalPin = retained.Compilation.ApprovedScalarSelectionSha256;
        var approvalDocuments = retained.Documents.Where(document =>
            Path.GetFileName(document.Path) == LocalCompilationPins.ApprovedScalarSelectionFileName).Take(2).ToArray();
        if (approvalPin is null ? approvalDocuments.Length != 0 :
            !retained.Compilation.VerifiedResumedCompile || !IsSha256(approvalPin) ||
            approvalDocuments is not [var approval] || approval.Sha256 != approvalPin)
            throw new InvalidDataException("Local approved scalar selection does not match the retained resume outcome.");
        var rows = new List<object>();
        long total = 0;
        foreach (var document in retained.Documents)
        {
            scope.CheckBinding(scope.ClaimId, scope.Origin, token);
            using var input = global::GeneratedOutputCapture.OpenPinnedRead(document.Path);
            int limit = Path.GetFileName(document.Path) == LocalCompilationPins.ApprovedScalarSelectionFileName
                ? 4096 : CoreCSharpHlsRequestV2.MaxRequestBytes;
            long length = input.Length;
            if (length < 2 || length > limit || (total += 4 * ((length + 2) / 3)) > CoreCSharpHlsRequestV2.MaxRequestBytes)
                throw new InvalidDataException("Local capture exceeds store bounds.");
            byte[] raw = new byte[checked((int)length)];
            ReadLocalBytes(input, raw, scope, token);
            if (input.Length != length || input.ReadByte() != -1)
                throw new InvalidDataException("Local capture document length changed while reading.");
            if (Convert.ToHexStringLower(SHA256.HashData(raw)) != document.Sha256)
                throw new InvalidDataException("Local capture document pin changed.");
            rows.Add(new { document.Path, document.Sha256, bytes = Convert.ToBase64String(raw) });
        }
        var origin = scope.Origin;
        Guid claim = scope.ClaimId;
        var predecessor = scope.Predecessor;
        CoreHlsProjectPinV1 effectivePredecessor = scope.EffectivePredecessor;
        Guid leaseId = Guid.NewGuid();
        long leaseDeadline = scope.DeadlineUtc.UtcTicks;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "hardwarebridge/local-store-capture/v2",
            origin.InvocationId, origin.AttemptId, origin.RequestSha256, origin.Generation,
            claimId = claim, predecessor, leaseId, leaseDeadlineUtcTicks = leaseDeadline,
            retained.Compilation, retained.PolicySha256, retained.HostExecution, documents = rows
        });
        if (bytes.Length > CoreCSharpHlsRequestV2.MaxRequestBytes)
            throw new InvalidDataException("Local bundle exceeds the persistent workspace blob bound.");
        var pin = new LocalCompilerHost.ImagePin("", Convert.ToHexStringLower(SHA256.HashData(bytes)));
        using AuthorityLock gate = Lock(token);
        scope.CheckBinding(claim, origin, token);
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        if (CurrentProjectPin(state, scope.Predecessor.ProjectId) != effectivePredecessor)
            throw new CoreHlsPinConflictException(CurrentProjectPin(state, scope.Predecessor.ProjectId));
        if (retained.Compilation.VerifiedResumedCompile &&
            (retained.Compilation.ScalarCheckpointOrigin is not { } checkpointOrigin ||
             state.LocalPublications?.GetValueOrDefault(predecessor.ProjectId) != checkpointOrigin))
            throw new InvalidDataException("The resumed scalar checkpoint origin differs from the committed predecessor.");
        using var checkpointCapture = OpenLocalCheckpointCapture(state,
            retained.Compilation.ScalarCheckpointOrigin?.CaptureSha256, token);
        string id = LocalRunKey(origin.AttemptId);
        ValidateUnusedRun(state, id, token);
        if (scope.StagedWorkspace is not null)
        {
            if (state.ProjectCaptures?.ContainsKey(predecessor.ProjectId) == true)
                throw new InvalidDataException("The selected project is retained by the legacy publication route.");
            ValidateUnusedRun(state, LocalClaimKey(claim), token);
        }
        // Sweep only the committed inventory, before ConsumeRun can create a
        // new segment or this admission can stage its capture.
        RemoveOrphans(state, afterCommit: false, token);
        // Approved resume transfers its original checkpoint lease into the
        // new capture admission in one ledger advance.
        LocalPublicationScope.PredecessorReadLease? predecessorRead = null;
        Lease? predecessorRow = null;
        string? predecessorKey = null;
        if (approvalPin is not null)
        {
            predecessorRead = scope.ActivePredecessorReadLease ??
                throw new InvalidDataException("Approved scalar resume has no live predecessor read lease.");
            predecessorKey = PredecessorReadLeaseKey(origin.AttemptId, claim);
            if (predecessorRead.Publication != retained.Compilation.ScalarCheckpointOrigin ||
                predecessorRead.Revision != effectivePredecessor ||
                !state.Active.TryGetValue(predecessorKey, out predecessorRow) ||
                predecessorRow != new Lease(predecessorRead.LeaseId, predecessorRead.Publication.CaptureSha256,
                    predecessorRead.UntilUtc.UtcTicks))
                throw new InvalidDataException("Approved scalar resume predecessor lease differs from the original selection.");
            RequireLiveLease(state, predecessorRow);
            state.Active.Remove(predecessorKey);
        }
        var lease = new Lease(leaseId, pin.Sha256, leaseDeadline);
        long now = RequireLiveLease(state, lease);
        // Retire expired slots in the same proposal, without an unrelated
        // advance that would invalidate the Host-pinned predecessor.
        string[] expired = state.Active.Where(row => row.Value.Until <= now).Select(row => row.Key).ToArray();
        foreach (string expiredId in expired)
            state.Active.Remove(expiredId);
        if (state.Active.Count >= capacity)
            throw new InvalidOperationException("Local store active lease capacity exhausted.");
        if (state.Blobs.Count >= 4096)
            throw new InvalidOperationException("Local store capture count limit reached.");
        long availableBytes = budget - state.Blobs.Values.Sum(b => (long)b.Length);
        if (bytes.Length > availableBytes)
            throw new InvalidOperationException($"Local store byte budget exhausted. Required {bytes.Length} bytes, available {availableBytes} bytes.");
        string snapshot = retained.Compilation.LocalSnapshotSha256;
        if (state.Blobs.TryGetValue(pin.Sha256, out var existing) && existing.Snapshot != snapshot)
            throw new InvalidDataException("Local store snapshot conflict.");
        void BeforeInstall()
        {
            RequireLocalHead(effectivePredecessor, token);
            scope.CheckBinding(claim, origin, token);
        }
        BeforeInstall();
        state = ConsumeRun(state, id, token, BeforeInstall);
        if (existing is null)
        {
            Write(pin.Sha256 + ".capture", bytes, false, token, BeforeInstall);
            state.Blobs.Add(pin.Sha256, new Blob(pin.Sha256, snapshot, bytes.Length));
        }
        using var verifiedCapture = OpenVerifiedBlob(state.Blobs[pin.Sha256], token);
        scope.RegisterLeaseCleanup(leaseId);
        // Advance the clock in the same proposal as the new lease.
        state = state with { Clock = RequireLiveLease(state, lease) };
        state.Active.Add(id, lease);
        void BeforeAdvance()
        {
            RequireLocalHead(effectivePredecessor, token);
            RequireLocalBindingLocked(state, scope, origin, claim, effectivePredecessor, lease, token);
            if (predecessorRow is not null)
            {
                if (!ReferenceEquals(scope.ActivePredecessorReadLease, predecessorRead))
                    throw new InvalidDataException("Approved scalar resume predecessor lease changed during admission.");
                RequireLiveLease(state, predecessorRow);
            }
        }
        BeforeAdvance();
        try { state = scope.CommitWhileLive(() => CommitLiveLease(state, id, lease, snapshot, BeforeAdvance, token)); }
        catch (CoreHlsAdvanceUncertainException pending)
        {
            pending.LocalAdmission = new(origin.InvocationId, origin.AttemptId, claim, leaseId,
                pin.Sha256, snapshot, predecessor, scope.DeadlineUtc, origin.RequestSha256, origin.Generation);
            throw;
        }
        // The admission itself advanced the ledger. Only the revision may have changed.
        Interlocked.Add(ref expirations, expired.Length);
        // Refresh the authenticated head before returning the revision. The
        // guarded commit updates the authority bytes, and later readback must
        // compare against that exact post-admission head.
        state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        var admitted = CurrentProjectPin(state, predecessor.ProjectId);
        RequireLocalHead(admitted, token);
        RequireLocalBindingLocked(state, scope, origin, claim, admitted, lease, token);
        if (predecessorRead is not null)
        {
            if (state.Active.ContainsKey(predecessorKey!))
                throw new InvalidDataException("Approved resume predecessor lease remains active after admission.");
            scope.CompletePredecessorReadLease(predecessorRead, admitted);
        }
        return new(leaseId, admitted, pin.Sha256,
            state.LocalPublications?.GetValueOrDefault(predecessor.ProjectId)?.WorkspaceManifestSha256);
    }

    internal DateTimeOffset RenewLocalLease(LocalPublicationScope scope, CancellationToken token)
    {
        scope.CheckBinding(scope.ClaimId, scope.Origin, token);
        LocalPublicationScope.StoreAdmission admission = scope.Admission ??
            throw new InvalidOperationException("Local capture has not been admitted.");
        using AuthorityLock gate = Lock(token);
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        var lease = new Lease(admission.LeaseId, admission.CaptureSha256, scope.DeadlineUtc.UtcTicks);
        var capture = RequireLocalBindingLocked(state, scope, scope.Origin, scope.ClaimId, admission.Revision, lease, token);
        using var verifiedCapture = OpenVerifiedBlob(capture, token);
        // Admission already covers the immutable Host deadline. There is no
        // later expiry to write, so advancing the ledger would invalidate
        // other live revisions without extending this lease.
        scope.CommitWhileLive(() =>
        {
            scope.CheckLeaseRenewalAllowed();
            RequireLocalHead(admission.Revision, token);
            RequireLocalBindingLocked(state, scope, scope.Origin, scope.ClaimId, admission.Revision, lease, token);
            return true;
        });
        token.ThrowIfCancellationRequested();
        return scope.DeadlineUtc;
    }

    // AuthorityLock must cover both this check and the consuming operation.
    private static void ReadLocalBytes(FileStream file, Span<byte> bytes,
        LocalPublicationScope scope, CancellationToken token)
    {
        while (!bytes.IsEmpty)
        {
            scope.CheckBinding(scope.ClaimId, scope.Origin, token);
            int count = Math.Min(64 * 1024, bytes.Length);
            file.ReadExactly(bytes[..count]);
            bytes = bytes[count..];
        }
    }

    private void RequireLocalHead(CoreHlsProjectPinV1 revision, CancellationToken token)
    {
        if ((remote is not null &&
             (remoteHead is null || remote.Read(token) != remoteHead || ReadRecoveryFloor() != remoteHead)) ||
            Convert.ToHexStringLower(ReadHead(anchor)) != revision.LedgerSha256)
            throw new InvalidDataException("Authority revision changed during Local verification.");
    }

    private Blob RequireLocalBindingLocked(State state, LocalPublicationScope scope,
        LocalCompilerHost.Scope origin, Guid claim, CoreHlsProjectPinV1 revision, Lease expected,
        CancellationToken token)
    {
        var current = CurrentProjectPin(state, scope.Predecessor.ProjectId);
        if (current != revision || current.Retention != scope.Predecessor.Retention)
            throw new CoreHlsPinConflictException(current,
                $"expectedLedger={revision.LedgerSha256}, actualLedger={current.LedgerSha256}, " +
                $"expectedGeneration={revision.Generation?.ToString() ?? "null"}, actualGeneration={current.Generation?.ToString() ?? "null"}, " +
                $"retentionEqual={current.Retention == revision.Retention}.");
        string id = LocalRunKey(origin.AttemptId);
        if (expected.Id == Guid.Empty || expected.Until != scope.DeadlineUtc.UtcTicks ||
            !state.Active.TryGetValue(id, out var active) || active != expected ||
            !state.Blobs.TryGetValue(expected.Capture, out var blob) || blob.Capture != expected.Capture ||
            blob.Snapshot != scope.RetainedRun.Compilation.LocalSnapshotSha256 ||
            !IsConsumed(state, id, token))
            throw new InvalidDataException("Local attempt, lease or snapshot binding changed.");
        RequireLiveLease(state, active);
        scope.CheckBinding(claim, origin, token);
        return blob;
    }

    internal (LocalPublicationScope.PublicationDocument Checkpoint, CoreHlsLocalPublishedProject Origin, string HwirSha256, FileStream CaptureHandle) ReadPreflightPredecessorBir(LocalPublicationScope scope,
        LocalScalarCheckpointInputs inputs, CancellationToken token)
    {
        var result = ReadPreflightPredecessorBirCore(scope, inputs, token, issueReadLease: false);
        return (result.Checkpoint, result.Origin, result.HwirSha256, result.CaptureHandle);
    }

    internal (LocalPublicationScope.PublicationDocument Checkpoint, CoreHlsLocalPublishedProject Origin,
        string HwirSha256, FileStream CaptureHandle, LocalPublicationScope.PredecessorReadLease Lease)
        ReadPreflightPredecessorBirAndLease(LocalPublicationScope scope, LocalScalarCheckpointInputs inputs,
            CancellationToken token)
    {
        var result = ReadPreflightPredecessorBirCore(scope, inputs, token, issueReadLease: true);
        return (result.Checkpoint, result.Origin, result.HwirSha256, result.CaptureHandle,
            result.Lease ?? throw new InvalidDataException("The predecessor read lease was not issued."));
    }

    private (LocalPublicationScope.PublicationDocument Checkpoint, CoreHlsLocalPublishedProject Origin,
        string HwirSha256, FileStream CaptureHandle, LocalPublicationScope.PredecessorReadLease? Lease)
        ReadPreflightPredecessorBirCore(LocalPublicationScope scope, LocalScalarCheckpointInputs inputs,
            CancellationToken token, bool issueReadLease)
    {
        scope.CheckBinding(scope.ClaimId, scope.Origin, token);
        using AuthorityLock gate = Lock(token);
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        CoreHlsProjectPinV1 expectedRevision = scope.EffectivePredecessor;
        if (CurrentProjectPin(state, expectedRevision.ProjectId) != expectedRevision)
            throw new CoreHlsPinConflictException(CurrentProjectPin(state, expectedRevision.ProjectId));
        RequireLocalHead(expectedRevision, token);
        LocalPublicationScope.PredecessorReadLease? activeReadLease = scope.ActivePredecessorReadLease;
        if (issueReadLease && activeReadLease is not null)
            throw new InvalidDataException("The active predecessor read lease changed.");
        if (activeReadLease is { } activeLease)
        {
            if (!state.Active.TryGetValue(PredecessorReadLeaseKey(scope.Origin.AttemptId, scope.ClaimId), out Lease? active) ||
                active.Id != activeLease.LeaseId || active.Capture != activeLease.Publication.CaptureSha256 ||
                active.Until != activeLease.UntilUtc.UtcTicks)
                throw new InvalidDataException("The active predecessor read lease changed.");
            RequireLiveLease(state, active);
        }
        if (state.LocalPublications?.GetValueOrDefault(scope.Predecessor.ProjectId) is not { } predecessor ||
            !state.Blobs.TryGetValue(predecessor.CaptureSha256, out var capture))
            throw new InvalidDataException("Missing the committed Local predecessor capture.");
        if (activeReadLease is { } heldLease && predecessor != heldLease.Publication)
            throw new CoreHlsPinConflictException(CurrentProjectPin(state, scope.Predecessor.ProjectId));
        using var pathPin = global::GeneratedOutputCapture.OpenPinnedRead(Local(capture.Capture + ".capture"));
        var checkpoint = ReadLocalPredecessorBirBytes(scope, predecessor, capture, inputs, token, out var hwirSha256);
        RequireLocalHead(expectedRevision, token);
        scope.CheckBinding(scope.ClaimId, scope.Origin, token);
        // Take a second handle while the verified path is pinned by AuthorityLock.
        // Delete sharing lets a concurrent collector unlink an obsolete capture.
        FileStream captureHandle = new(Local(capture.Capture + ".capture"), FileMode.Open,
            FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            if (captureHandle.Length != capture.Length ||
                Convert.ToHexStringLower(SHA256.HashData(captureHandle)) != capture.Capture)
                throw new InvalidDataException("Local predecessor capture changed before it could be held.");
            scope.CheckBinding(scope.ClaimId, scope.Origin, token);
            // Reading and hashing may outlive the lease even while the
            // authority lock is held. Do not return an expired predecessor.
            if (activeReadLease is { } heldReadLease)
            {
                if (!ReferenceEquals(scope.ActivePredecessorReadLease, heldReadLease) ||
                    !state.Active.TryGetValue(PredecessorReadLeaseKey(scope.Origin.AttemptId, scope.ClaimId), out Lease? active) ||
                    active.Id != heldReadLease.LeaseId || active.Capture != heldReadLease.Publication.CaptureSha256 ||
                    active.Until != heldReadLease.UntilUtc.UtcTicks)
                    throw new InvalidDataException("The active predecessor read lease changed.");
                RequireLiveLease(state, active);
            }
            LocalPublicationScope.PredecessorReadLease? readLease = issueReadLease
                ? IssuePredecessorReadLeaseLocked(scope, state, expectedRevision, predecessor, capture,
                    checkpoint.Sha256, hwirSha256, token)
                : activeReadLease;
            return (checkpoint, predecessor, hwirSha256, captureHandle, readLease);
        }
        catch
        {
            captureHandle.Dispose();
            throw;
        }
    }

    private static string PredecessorReadLeaseKey(Guid attempt, Guid claim) =>
        IdentityKey(LocalRunPrefix + "predecessor-read/v1/" + attempt.ToString("N") + "/" + claim.ToString("N"));

    private LocalPublicationScope.PredecessorReadLease IssuePredecessorReadLeaseLocked(
        LocalPublicationScope scope, State originalState, CoreHlsProjectPinV1 expectedRevision,
        CoreHlsLocalPublishedProject publication, Blob capture, string birSha256, string hwirSha256,
        CancellationToken token)
    {
        if (scope.ActivePredecessorReadLease is not null ||
            originalState.LocalPublications?.GetValueOrDefault(expectedRevision.ProjectId) != publication ||
            publication.CaptureSha256 != capture.Capture || !IsSha256(birSha256) || !IsSha256(hwirSha256))
            throw new InvalidDataException("The predecessor read lease does not match the authenticated Local publication.");

        long now = DateTime.UtcNow.Ticks;
        if (now < originalState.Clock || now >= scope.DeadlineUtc.UtcTicks)
            throw new OperationCanceledException("Local Host scope expired before predecessor read lease issuance.", token);
        long provisionalUntil = Math.Min(checked(now + TimeSpan.FromSeconds(30).Ticks), scope.DeadlineUtc.UtcTicks);
        if (provisionalUntil <= now)
            throw new OperationCanceledException("Local Host deadline leaves no predecessor read lease interval.", token);

        State state = originalState;
        string[] expired = state.Active.Where(row => row.Value.Until <= now).Select(row => row.Key).ToArray();
        foreach (string expiredId in expired) state.Active.Remove(expiredId);
        if (state.Active.Count >= capacity)
            throw new InvalidOperationException("Local predecessor read lease capacity is exhausted.");
        string id = PredecessorReadLeaseKey(scope.Origin.AttemptId, scope.ClaimId);
        if (state.Active.ContainsKey(id))
            throw new InvalidDataException("A predecessor read lease already exists for this Host scope.");

        var row = new Lease(Guid.NewGuid(), capture.Capture, provisionalUntil);
        state = state with { Clock = now };
        state.Active.Add(id, row);
        void BeforeAdvance()
        {
            scope.CheckBinding(scope.ClaimId, scope.Origin, token);
            RequireLocalHead(expectedRevision, token);
            if (CurrentProjectPin(state, expectedRevision.ProjectId) != expectedRevision ||
                state.LocalPublications?.GetValueOrDefault(expectedRevision.ProjectId) != publication)
                throw new CoreHlsPinConflictException(CurrentProjectPin(state, expectedRevision.ProjectId));
            RequireLiveLease(state, row);
        }
        BeforeAdvance();
        var lease = scope.CommitWhileLive(() =>
        {
            State confirmed = CommitLiveLease(state, id, row, capture.Snapshot,
                BeforeAdvance, token, requireConsumed: false);
            var revision = CurrentProjectPin(confirmed, expectedRevision.ProjectId);
            if (!SamePredecessorAuthority(expectedRevision, revision) ||
                confirmed.LocalPublications?.GetValueOrDefault(expectedRevision.ProjectId) != publication ||
                !confirmed.Active.TryGetValue(id, out Lease? active) || active != row)
                throw new CoreHlsPinConflictException(revision);
            var recorded = new LocalPublicationScope.PredecessorReadLease(row.Id, expectedRevision.ProjectId, publication, birSha256,
                hwirSha256, new DateTimeOffset(provisionalUntil, TimeSpan.Zero),
                new DateTimeOffset(provisionalUntil, TimeSpan.Zero), revision);
            // Register before releasing the scope gate so Dispose cannot miss a
            // successfully issued lease while preparing durable cleanup.
            scope.RecordPredecessorReadLease(recorded, expectedRevision);
            return recorded;
        });
        Interlocked.Add(ref expirations, expired.Length);
        return lease;
    }

    private static bool SamePredecessorAuthority(CoreHlsProjectPinV1 original, CoreHlsProjectPinV1 current) =>
        original.Schema == current.Schema && original.ProjectId == current.ProjectId &&
        original.Generation == current.Generation && original.Retention == current.Retention;

    internal DateTimeOffset RenewPredecessorReadLease(LocalPublicationScope scope,
        LocalPublicationScope.PredecessorReadLease expected, CancellationToken token)
    {
        scope.CheckBinding(scope.ClaimId, scope.Origin, token);
        if (!ReferenceEquals(scope.ActivePredecessorReadLease, expected))
            throw new InvalidDataException("The Host predecessor read lease changed before renewal.");
        using AuthorityLock gate = Lock(token);
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        CoreHlsProjectPinV1 expectedRevision = scope.EffectivePredecessor;
        CoreHlsProjectPinV1 current = CurrentProjectPin(state, expected.ProjectId);
        if (current != expectedRevision || !SamePredecessorAuthority(scope.Predecessor, current) ||
            state.LocalPublications?.GetValueOrDefault(expected.ProjectId) != expected.Publication)
            throw new CoreHlsPinConflictException(current);
        string id = PredecessorReadLeaseKey(scope.Origin.AttemptId, scope.ClaimId);
        if (!state.Active.TryGetValue(id, out Lease? row) || row.Id != expected.LeaseId ||
            row.Capture != expected.Publication.CaptureSha256 ||
            row.Until != expected.UntilUtc.UtcTicks || !state.Blobs.TryGetValue(row.Capture, out Blob? capture))
            throw new InvalidDataException("The exact predecessor read lease is missing or changed.");
        using var verifiedCapture = OpenVerifiedBlob(capture, token);
        long now = RequireLiveLease(state, row);
        long until = Math.Min(checked(now + TimeSpan.FromMinutes(3).Ticks), scope.DeadlineUtc.UtcTicks);
        if (until == row.Until)
        {
            // The existing lease already covers the remaining Host lifetime.
            RequireLocalHead(expectedRevision, token);
            scope.CheckBinding(scope.ClaimId, scope.Origin, token);
            if (!ReferenceEquals(scope.ActivePredecessorReadLease, expected))
                throw new InvalidDataException("The Host predecessor read lease changed during validation.");
            RequireLiveLease(state, row);
            return expected.UntilUtc;
        }
        if (until < row.Until)
            throw new InvalidOperationException("The Host deadline leaves no bounded predecessor lease renewal interval.");
        var renewed = row with { Until = until };
        state = state with { Clock = now };
        state.Active[id] = renewed;
        void BeforeAdvance()
        {
            scope.CheckBinding(scope.ClaimId, scope.Origin, token);
            RequireLocalHead(expectedRevision, token);
            if (CurrentProjectPin(state, expected.ProjectId) != expectedRevision ||
                state.LocalPublications?.GetValueOrDefault(expected.ProjectId) != expected.Publication ||
                !state.Active.TryGetValue(id, out Lease? active) || active != renewed)
                throw new CoreHlsPinConflictException(CurrentProjectPin(state, expected.ProjectId));
            RequireLiveLease(state, renewed);
        }
        BeforeAdvance();
        State confirmed = scope.CommitWhileLive(() => CommitLiveLease(state, id, renewed, capture.Snapshot,
            BeforeAdvance, token, requireConsumed: false));
        CoreHlsProjectPinV1 revision = CurrentProjectPin(confirmed, expected.ProjectId);
        if (!SamePredecessorAuthority(scope.Predecessor, revision) ||
            confirmed.LocalPublications?.GetValueOrDefault(expected.ProjectId) != expected.Publication ||
            !confirmed.Active.TryGetValue(id, out Lease? activeLease) || activeLease != renewed)
            throw new CoreHlsPinConflictException(revision);
        DateTimeOffset renewedUntil = new(until, TimeSpan.Zero);
        scope.RefreshPredecessorReadLease(expected, renewedUntil, revision);
        return renewedUntil;
    }

    internal CoreHlsProjectPinV1 ReleasePredecessorReadLease(LocalPublicationScope scope,
        LocalPublicationScope.PredecessorReadLease expected, CancellationToken token)
    {
        scope.CheckBinding(scope.ClaimId, scope.Origin, token);
        if (!ReferenceEquals(scope.ActivePredecessorReadLease, expected))
            throw new InvalidDataException("The Host predecessor read lease changed before release.");
        using AuthorityLock gate = Lock(token);
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        CoreHlsProjectPinV1 expectedRevision = scope.EffectivePredecessor;
        CoreHlsProjectPinV1 current = CurrentProjectPin(state, expected.ProjectId);
        if (current != expectedRevision || !SamePredecessorAuthority(scope.Predecessor, current))
            throw new CoreHlsPinConflictException(current);
        string id = PredecessorReadLeaseKey(scope.Origin.AttemptId, scope.ClaimId);
        if (!state.Active.TryGetValue(id, out Lease? row) || row.Id != expected.LeaseId ||
            row.Capture != expected.Publication.CaptureSha256 || row.Until != expected.UntilUtc.UtcTicks)
            throw new InvalidDataException("The exact predecessor read lease is missing or changed.");
        RequireLiveLease(state, row);
        long now = DateTime.UtcNow.Ticks;
        if (now < state.Clock) throw new InvalidDataException("Workspace authority clock moved backwards.");
        state.Active.Remove(id);
        state = state with { Clock = now };
        void BeforeAdvance()
        {
            scope.CheckBinding(scope.ClaimId, scope.Origin, token);
            RequireLocalHead(expectedRevision, token);
            RequireLiveLease(state, row);
            if (CurrentProjectPin(state, expected.ProjectId) != expectedRevision || state.Active.ContainsKey(id))
                throw new CoreHlsPinConflictException(CurrentProjectPin(state, expected.ProjectId));
        }
        BeforeAdvance();
        State confirmed;
        try { scope.CommitWhileLive(() => { Commit(state, BeforeAdvance, token); return true; }); confirmed = state; }
        catch (CoreHlsAdvanceUncertainException pending) when (OwnsAdvance(pending) || OwnsMachineAdvance(pending))
        {
            try
            {
                confirmed = ReadLeaseAdvance(pending);
                if (confirmed.Clock != state.Clock || confirmed.Active.ContainsKey(id))
                    throw new InvalidDataException("Recovered predecessor lease release differs from the original proposal.");
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                pending.Data["CircuitWeave.HardwareBridge.PredecessorLeaseReleaseRecoveryFailure"] = failure;
                throw;
            }
        }
        CoreHlsProjectPinV1 revision = CurrentProjectPin(confirmed, expected.ProjectId);
        scope.CompletePredecessorReadLease(expected, revision);
        return revision;
    }

    internal void ReleasePredecessorReadLeaseForCleanup(Guid attempt, Guid claim, Guid leaseId)
    {
        if (attempt == Guid.Empty || claim == Guid.Empty || leaseId == Guid.Empty) return;
        using AuthorityLock gate = Lock();
        State state = Load(requireResolvedPreparation: true, skipMaintenance: true);
        string id = PredecessorReadLeaseKey(attempt, claim);
        if (!state.Active.TryGetValue(id, out Lease? lease)) return;
        if (lease.Id != leaseId) throw new InvalidDataException("Predecessor read lease cleanup identity changed.");
        state.Active.Remove(id);
        state = state with { Clock = Math.Max(DateTime.UtcNow.Ticks, state.Clock) };
        try { Commit(state); }
        catch (CoreHlsAdvanceUncertainException pending) when (OwnsAdvance(pending) || OwnsMachineAdvance(pending))
        {
            try
            {
                State confirmed = ReadLeaseAdvance(pending);
                if (confirmed.Clock != state.Clock || confirmed.Active.ContainsKey(id))
                    throw new InvalidDataException("Released predecessor lease remains active after recovery.");
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                pending.Data["CircuitWeave.HardwareBridge.PredecessorLeaseCleanupRecoveryFailure"] = failure;
                throw;
            }
        }
    }

    internal LocalPublicationScope.PublicationDocument ReadPredecessorBir(LocalPublicationScope scope, CancellationToken token)
    {
        var origin = scope.Origin;
        var claim = scope.ClaimId;
        scope.CheckBinding(claim, origin, token);
        using AuthorityLock gate = Lock(token);
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        var admission = scope.Admission ?? throw new InvalidDataException("Missing Local admission.");
        var lease = new Lease(admission.LeaseId, admission.CaptureSha256, scope.DeadlineUtc.UtcTicks);
        RequireLocalBindingLocked(state, scope, origin, claim, admission.Revision, lease, token);
        if (state.LocalPublications?.GetValueOrDefault(scope.Predecessor.ProjectId) is not { } predecessor ||
            predecessor.WorkspaceManifestSha256 != admission.PredecessorManifestSha256 ||
            !state.Blobs.TryGetValue(predecessor.CaptureSha256, out var capture))
            throw new InvalidDataException("Missing the admitted Local predecessor capture.");

        var retained = scope.RetainedRun;
        var current = retained.Compilation;
        var execution = retained.HostExecution;
        if (current.BehavioralBoundarySha256 is not { } expectedBir || execution.SemanticContextSha256 is not { } context)
            throw new InvalidDataException("The admitted compilation has no compatible scalar BIR.");
        var checkpoint = ReadLocalPredecessorBirBytes(scope, predecessor, capture,
            new(current.SemanticSnapshotSha256, current.SemanticSymbolDigest, current.SemanticProfile,
                context, execution.CoreCliSha256, execution.CompilerSha256, execution.MSBuildSha256,
                execution.ProducerSourceSnapshotSha256, retained.PolicySha256, current.CompanionArtifactSha256),
            token, out _, expectedBir);
        RequireLocalHead(admission.Revision, token);
        RequireLocalBindingLocked(state, scope, origin, claim, admission.Revision, lease, token);
        return checkpoint;
    }

    private LocalPublicationScope.PublicationDocument ReadLocalPredecessorBirBytes(LocalPublicationScope scope,
        CoreHlsLocalPublishedProject predecessor, Blob capture, LocalScalarCheckpointInputs inputs,
        CancellationToken token, out string hwirSha256, string? expectedBirSha256 = null)
    {
        const int maximumBirBytes = 16 * 1024 * 1024;
        if (capture.Length is < 2 or > CoreCSharpHlsRequestV2.MaxRequestBytes)
            throw new InvalidDataException("Local predecessor capture exceeds read bounds.");
        using var file = global::GeneratedOutputCapture.OpenPinnedRead(Local(capture.Capture + ".capture"));
        if (file.Length != capture.Length)
            throw new InvalidDataException("Local predecessor capture length differs from its pin.");
        byte[] raw = new byte[capture.Length];
        ReadLocalBytes(file, raw, scope, token);
        if (file.Length != capture.Length || file.ReadByte() != -1)
            throw new InvalidDataException("Local predecessor capture length changed during readback.");
        if (Convert.ToHexStringLower(SHA256.HashData(raw)) != capture.Capture)
            throw new InvalidDataException("Local predecessor capture bytes differ from their pin.");
        Interlocked.Add(ref verifiedBytes, raw.Length);
        using var document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var root = document.RootElement;
        var old = root.GetProperty("Compilation");
        var oldExecution = root.GetProperty("HostExecution");
        string? pin = old.GetProperty("BehavioralBoundarySha256").GetString();
        hwirSha256 = old.GetProperty("HwirSha256").GetString() ?? "";
        if (root.GetProperty("schema").GetString() != "hardwarebridge/local-store-capture/v2" ||
            root.GetProperty("InvocationId").GetGuid() != predecessor.InvocationId ||
            root.GetProperty("AttemptId").GetGuid() != predecessor.AttemptId ||
            root.GetProperty("claimId").GetGuid() != predecessor.ClaimId ||
            root.GetProperty("RequestSha256").GetString() != predecessor.IntentSha256 ||
            root.GetProperty("leaseId").GetGuid() != predecessor.LeaseId ||
            root.GetProperty("leaseDeadlineUtcTicks").GetInt64() != predecessor.LeaseDeadlineUtcTicks ||
            old.GetProperty("LocalSnapshotSha256").GetString() != capture.Snapshot ||
            !IsSha256(hwirSha256) || !IsSha256(pin) || (expectedBirSha256 is not null && pin != expectedBirSha256) ||
            oldExecution.GetProperty("SemanticContextSha256").GetString() != inputs.ContextSha256 ||
            oldExecution.GetProperty("CoreCliSha256").GetString() != inputs.CoreCliSha256 ||
            oldExecution.GetProperty("CompilerSha256").GetString() != inputs.CompilerSha256 ||
            oldExecution.GetProperty("MSBuildSha256").GetString() != inputs.MSBuildSha256 ||
            oldExecution.GetProperty("ProducerSourceSnapshotSha256").GetString() != inputs.ProducerSourceSnapshotSha256 ||
            old.GetProperty("SemanticSymbolDigest").GetString() != inputs.SymbolDigest ||
            old.GetProperty("SemanticProfile").GetString() != inputs.Profile)
            throw new InvalidDataException("Local predecessor BIR differs from the admitted compilation.");
        if (old.GetProperty("SemanticSnapshotSha256").GetString() != inputs.SemanticSnapshotSha256 ||
            !IsSha256(inputs.CompanionSha256) ||
            old.GetProperty("CompanionArtifactSha256").GetString() != inputs.CompanionSha256)
            throw new LocalScalarResumeRefusedException(scope.Origin.AttemptId,
                LocalScalarResumeRefusalReason.InputPinMismatch, "Local predecessor semantic inputs differ from the current pins.");
        if (root.GetProperty("PolicySha256").GetString() != inputs.PolicySha256)
            throw new LocalScalarResumePolicyMismatchException(scope.Origin.AttemptId);

        var rows = root.GetProperty("documents").EnumerateArray().Where(row =>
            Path.GetFileName(row.GetProperty("Path").GetString()) == "scalar-stage.json.scalar-bir.json").Take(2).ToArray();
        if (rows is not [var row] || row.GetProperty("Sha256").GetString() != pin ||
            row.GetProperty("bytes").GetString() is not { Length: > 0 and <= ((maximumBirBytes + 2) / 3) * 4 } encoded)
            throw new InvalidDataException("Missing a unique bounded Local predecessor BIR document.");
        byte[] bytes = Convert.FromBase64String(encoded);
        if (bytes.Length is < 2 or > maximumBirBytes || Convert.ToHexStringLower(SHA256.HashData(bytes)) != pin)
            throw new InvalidDataException("Local predecessor BIR bytes differ from the pin.");
        return new(System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(bytes), pin!);
    }

    internal byte[] ReadLocal(LocalPublicationScope scope, CancellationToken token, bool copyBytes)
    {
        var origin = scope.Origin;
        Guid claim = scope.ClaimId;
        scope.CheckBinding(claim, origin, token);
        using AuthorityLock gate = Lock(token);
        scope.CheckBinding(claim, origin, token);
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        if (scope.Admission is not { } admission)
            throw new InvalidDataException("Missing Local admission.");
        var lease = new Lease(admission.LeaseId, admission.CaptureSha256, scope.DeadlineUtc.UtcTicks);
        var revision = admission.Revision;
        var blob = RequireLocalBindingLocked(state, scope, origin, claim, revision, lease, token);
        if (blob.Length is < 2 or > CoreCSharpHlsRequestV2.MaxRequestBytes)
            throw new InvalidDataException("Local bundle exceeds read bounds.");
        using var file = copyBytes
            ? global::GeneratedOutputCapture.OpenPinnedRead(Local(blob.Capture + ".capture"))
            : OpenVerifiedBlob(blob, token);
        byte[] bytes = [];
        if (copyBytes)
        {
            if (file.Length != blob.Length)
                throw new InvalidDataException("Local capture length differs from admission.");
            bytes = new byte[blob.Length];
            ReadLocalBytes(file, bytes, scope, token);
            if (file.Length != blob.Length || file.ReadByte() != -1)
                throw new InvalidDataException("Local capture length changed during readback.");
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != admission.CaptureSha256)
                throw new InvalidDataException("Local capture bytes changed during readback.");
            Interlocked.Add(ref verifiedBytes, blob.Length);
        }
        RequireLocalHead(revision, token);
        RequireLocalBindingLocked(state, scope, origin, claim, revision, lease, token);
        return bytes;
    }

    internal CoreHlsProjectPinV1 ReconcileLocalAdmission(CoreHlsAdvanceUncertainException pending, CancellationToken token)
    {
        return ReconcileLocalAdmission(pending.LocalAdmissionRecovery ??
            throw new InvalidDataException("Expected an unconfirmed Local admission."), token);
    }

    internal CoreHlsProjectPinV1 ReconcileLocalAdmission(CoreHlsLocalAdmissionRecoveryPin recovery, CancellationToken token)
        => ReconcileLocalAdmissionCore(recovery, token).Revision;

    internal LocalPublicationScope.StoreAdmission ReconcileLocalAdmission(LocalPublicationScope scope,
        CoreHlsAdvanceUncertainException pending, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(pending);
        CoreHlsLocalAdmissionRecoveryPin recovery = pending.LocalAdmissionRecovery ??
            throw new InvalidDataException("Expected the original uncertain Local admission.");
        CoreHlsLocalAdmissionAttempt attempt = recovery.Attempt;
        scope.CheckBinding(scope.ClaimId, scope.Origin, token);
        LocalRetainedRun retained = scope.RetainedRun;
        // The serialized capture and uncertain attempt pin the original predecessor.
        // Taking a checkpoint lease can advance the live ledger before admission.
        if (attempt.InvocationId != scope.Origin.InvocationId || attempt.AttemptId != scope.Origin.AttemptId ||
            attempt.ClaimId != scope.ClaimId || attempt.IntentSha256 != scope.Origin.RequestSha256 ||
            attempt.HostGeneration != scope.Origin.Generation || attempt.Predecessor != scope.Predecessor ||
            attempt.DeadlineUtc != scope.DeadlineUtc || attempt.SnapshotSha256 != retained.Compilation.LocalSnapshotSha256)
            throw new InvalidDataException("Uncertain Local admission differs from the original live Host scope.");
        (CoreHlsProjectPinV1 revision, string? predecessorManifestSha256) =
            ReconcileLocalAdmissionCore(recovery, token, scope);
        scope.CheckBinding(scope.ClaimId, scope.Origin, token);
        if (predecessorManifestSha256 is { } predecessorManifest && !IsSha256(predecessorManifest))
            throw new InvalidDataException("Reconciled Local predecessor manifest pin is invalid.");
        return new(attempt.LeaseId, revision, attempt.CaptureSha256, predecessorManifestSha256);
    }

    private (CoreHlsProjectPinV1 Revision, string? PredecessorManifestSha256) ReconcileLocalAdmissionCore(
        CoreHlsLocalAdmissionRecoveryPin recovery, CancellationToken token, LocalPublicationScope? liveScope = null)
    {
        if (recovery.WorkspaceAnchor != Path.GetFileName(anchor) || recovery.AuthoritySlot != (remote?.Slot ?? "") ||
            !IsSha256(recovery.LedgerSha256) || (remote is null ? recovery.LedgerGeneration is not null : recovery.LedgerGeneration is not > 0) ||
            recovery.Attempt is not { Predecessor: not null } admission || admission.InvocationId == Guid.Empty ||
            admission.AttemptId == Guid.Empty || admission.ClaimId == Guid.Empty || admission.LeaseId == Guid.Empty ||
            admission.HostGeneration < 0 || !IsSha256(admission.IntentSha256) || !IsSha256(admission.CaptureSha256) ||
            !IsSha256(admission.SnapshotSha256) || !IsSha256(admission.Predecessor.LedgerSha256))
            throw new InvalidDataException("Expected the original Local admission pins from this workspace.");
        ValidateProjectId(admission.Predecessor.ProjectId);
        using AuthorityLock gate = Lock(token);
        using var recoveryInputs = new PublicationDirectories();
        var transfer = liveScope?.ActivePredecessorReadLease;
        void RequireLiveTransfer(State recovered)
        {
            // Restart readback has no live capability to restore.
            if (liveScope is null) return;
            liveScope.CheckBinding(admission.ClaimId, liveScope.Origin, token);
            var compilation = liveScope.RetainedRun.Compilation;
            var checkpoint = recovered.LocalPublications?.GetValueOrDefault(admission.Predecessor.ProjectId);
            if (compilation.VerifiedResumedCompile &&
                (checkpoint is null || checkpoint != compilation.ScalarCheckpointOrigin))
                throw new InvalidDataException("Reconciled scalar checkpoint differs from the original publication.");
            if (compilation.ApprovedScalarSelectionSha256 is not null &&
                (transfer is null || transfer.Revision != liveScope.EffectivePredecessor ||
                 !ReferenceEquals(transfer, liveScope.ActivePredecessorReadLease) ||
                 transfer.Publication != checkpoint ||
                 recovered.Active.ContainsKey(PredecessorReadLeaseKey(admission.AttemptId, admission.ClaimId))))
                throw new InvalidDataException("Reconciled scalar admission did not transfer its original checkpoint lease.");
            RequireLiveLease(recovered, recovered.Active[LocalRunKey(admission.AttemptId)]);
        }
        State state = Load(token: token, expectedRecovery: new(recovery.LedgerGeneration ?? 0, recovery.LedgerSha256),
            validateRecovery: recovered =>
            {
                var retention = recovered.ProjectCaptures?.ContainsKey(admission.Predecessor.ProjectId) == true
                    ? Project(recovered, admission.Predecessor.ProjectId) : null;
                string attemptKey = LocalRunKey(admission.AttemptId);
                if (retention != admission.Predecessor.Retention ||
                    !recovered.Active.TryGetValue(attemptKey, out var lease) ||
                    !IsConsumed(recovered, attemptKey, token) ||
                    lease != new Lease(admission.LeaseId, admission.CaptureSha256, admission.DeadlineUtc.UtcTicks) ||
                    !recovered.Blobs.TryGetValue(admission.CaptureSha256, out var blob) || blob.Snapshot != admission.SnapshotSha256)
                    throw new InvalidDataException("Authority does not report the original Local admission.");

                // The authenticated ledger pins these bytes, which include the original
                // invocation, claim and predecessor. Hold the file until head readback.
                var capture = OpenVerifiedBlob(blob, token);
                recoveryInputs.Handles.Push(capture);
                byte[] header = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "hardwarebridge/local-store-capture/v2",
                    admission.InvocationId, admission.AttemptId, RequestSha256 = admission.IntentSha256,
                    Generation = admission.HostGeneration, claimId = admission.ClaimId, predecessor = admission.Predecessor,
                    leaseId = admission.LeaseId, leaseDeadlineUtcTicks = admission.DeadlineUtc.UtcTicks
                });
                if (header.Length > 8192 || header.Length >= blob.Length)
                    throw new InvalidDataException("Local admission recovery identity exceeds bounds.");
                capture.Position = 0;
                byte[] prefix = new byte[header.Length];
                capture.ReadExactly(prefix);
                if (!prefix.AsSpan(0, prefix.Length - 1).SequenceEqual(header.AsSpan(0, header.Length - 1)) ||
                    prefix[^1] != (byte)',')
                    throw new InvalidDataException("Local capture differs from the original recovery identity.");
                RequireLiveTransfer(recovered);
            });
        var revision = CurrentProjectPin(state, admission.Predecessor.ProjectId);
        RequireLocalHead(revision, token);
        token.ThrowIfCancellationRequested();
        if (liveScope is not null)
        {
            var lease = new Lease(admission.LeaseId, admission.CaptureSha256, admission.DeadlineUtc.UtcTicks);
            RequireLocalBindingLocked(state, liveScope, liveScope.Origin, admission.ClaimId, revision, lease, token);
            RequireLiveTransfer(state);
            if (transfer is not null && liveScope.RetainedRun.Compilation.ApprovedScalarSelectionSha256 is not null)
                liveScope.CompletePredecessorReadLease(transfer, revision);
        }
        return (revision, state.LocalPublications?.GetValueOrDefault(admission.Predecessor.ProjectId)?.WorkspaceManifestSha256);
    }

    internal void ReleaseLocal(Guid attempt, Guid leaseId)
    {
        if (attempt == Guid.Empty || leaseId == Guid.Empty)
            throw new ArgumentException("Expected the issued Local attempt and lease.");
        using AuthorityLock gate = Lock();
        State state = Load(requireResolvedPreparation: true, skipMaintenance: true);
        string id = LocalRunKey(attempt);
        if (!state.Active.TryGetValue(id, out var lease)) return;
        if (lease.Id != leaseId) throw new InvalidDataException("Local lease ownership changed.");
        state.Active.Remove(id);
        CommitLeaseRemoval(state, [id], expiry: false);
    }

    private static long RequireLiveLease(State state, Lease lease, bool releasing = false)
    {
        // Verification or staging can outlive a lease even under the ledger lock.
        long now = DateTime.UtcNow.Ticks;
        if (now < state.Clock || !releasing && now >= lease.Until)
            throw new InvalidDataException("Workspace clock changed or lease expired before commit.");
        return now;
    }

    internal DateTimeOffset Renew(CoreHlsCaptureRunV1 run, CancellationToken token)
    {
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        string id = RunKey(run.RunId);
        if (!state.Active.TryGetValue(id, out Lease? lease) || lease.Id != run.LeaseId ||
            lease.Capture != run.CaptureSha256 || !state.Blobs.TryGetValue(lease.Capture, out var capture) ||
            capture.Snapshot != run.SnapshotSha256)
            throw new InvalidDataException("Cannot renew an expired or foreign workspace lease.");
        using var verifiedCapture = OpenVerifiedBlob(capture, token);
        // Use the same validated instant for the ledger clock and deadline.
        long now = RequireLiveLease(state, lease);
        long until = checked(now + TimeSpan.TicksPerHour);
        state = state with { Clock = now };
        Lease renewed = lease with { Until = until };
        state.Active[id] = renewed;
        token.ThrowIfCancellationRequested();
        CommitLiveLease(state, id, renewed, run.SnapshotSha256, token: token);
        Interlocked.Increment(ref renewals);
        token.ThrowIfCancellationRequested();
        return new DateTimeOffset(until, TimeSpan.Zero);
    }

    internal void Check(CoreHlsCaptureRunV1 run, bool release, CoreHlsProjectRetentionV1? project = null,
        CancellationToken token = default, CoreHlsProjectPinV1? reconciledRevision = null,
        bool skipMaintenance = false)
    {
        if (reconciledRevision is not null && (release || project is null || reconciledRevision.Retention != project))
            throw new InvalidOperationException("Reconciliation requires the exact retained project.");
        using AuthorityLock gate = Lock(token);
        State state = Load(token: token, reconcile: reconciledRevision is not null, skipMaintenance: skipMaintenance,
            requireResolvedPreparation: skipMaintenance);
        CheckRevision(state, reconciledRevision);
        if (reconciledRevision is not null && remote!.Read(token) != remoteHead)
            throw new InvalidDataException("Authority changed during scalar request reconciliation.");
        token.ThrowIfCancellationRequested();
        string id = RunKey(run.RunId);
        if (!state.Active.TryGetValue(id, out Lease? lease) || lease.Id != run.LeaseId ||
            lease.Capture != run.CaptureSha256 || state.Blobs[lease.Capture].Snapshot != run.SnapshotSha256)
        {
            if (release && !state.Active.ContainsKey(id)) return;
            throw new InvalidDataException("Expired or foreign workspace lease.");
        }
        // An exact expired lease may be released without granting any new
        // authority. All other operations still require a live lease.
        RequireLiveLease(state, lease, releasing: release);
        if (project is not null && skipMaintenance)
        {
            var current = CurrentProjectPin(state, project.ProjectId);
            if (current.Retention != project)
                throw new CoreHlsPinConflictException(current);
        }
        else if (project is not null && Project(state, project.ProjectId) != project)
            throw new InvalidDataException("Project pin changed during compiler input reuse.");
        if (release)
        {
            state.Active.Remove(id);
            CommitLeaseRemoval(state, [id], expiry: false);
        }
    }

    // The lock spans the original commit and its readback. Do not catch a
    // maintenance advance from Load or issue another write to resolve ambiguity.
    private bool OwnsMachineAdvance(CoreHlsAdvanceUncertainException pending) =>
        remote is null && pending.Slot.Length == 0 && pending.ProposedGeneration == 0 &&
        pending.Workspace == Path.GetFileName(anchor);

    private State ReadLeaseAdvance(CoreHlsAdvanceUncertainException pending)
    {
        using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = recovery.Token;
        State confirmed = Load(token: token, expectedAdvance: pending);
        bool sameHead = remote is null
            ? Convert.ToHexStringLower(ReadHead(anchor)) == pending.ProposedLedgerSha256
            : remote.Read(token) == remoteHead;
        if (!sameHead) throw new InvalidDataException("Authority revision changed during lease recovery.");
        token.ThrowIfCancellationRequested();
        return confirmed;
    }

    private State CommitLiveLease(State state, string id, Lease expected, string snapshot, Action? validateScope = null,
        CancellationToken token = default, bool requireConsumed = true)
    {
        try { Commit(state, validateScope, token); }
        catch (CoreHlsAdvanceUncertainException pending)
            when (OwnsAdvance(pending) || validateScope is not null && OwnsMachineAdvance(pending))
        {
            try
            {
                State confirmed = ReadLeaseAdvance(pending);
                if (confirmed.Clock != state.Clock || !confirmed.Active.TryGetValue(id, out Lease? actual) ||
                    validateScope is not null && requireConsumed && !IsConsumed(confirmed, id, token) ||
                    actual != expected || !confirmed.Blobs.TryGetValue(expected.Capture, out Blob? blob) ||
                    blob.Snapshot != snapshot)
                    throw new InvalidDataException("Recovered lease differs from the original proposal.");
                RequireLiveLease(confirmed, actual);
                // Load verified the original proposed head. The pre-advance guard
                // compares the predecessor and must not run against that new head.
                return confirmed;
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                pending.Data["CircuitWeave.HardwareBridge.LeaseRecoveryFailure"] = failure;
            }
            throw;
        }
        // Authority may acknowledge after the lease deadline. Keep the durable
        // outcome but do not deliver an expired lease to the importer or renewer.
        RequireLiveLease(state, expected);
        return state;
    }

    private void CommitLeaseRemoval(State state, List<string> removed, bool expiry)
    {
        try { Commit(state); }
        catch (CoreHlsAdvanceUncertainException pending) when (OwnsAdvance(pending) || OwnsMachineAdvance(pending))
        {
            try
            {
                State confirmed = ReadLeaseAdvance(pending);
                if (confirmed.Clock != state.Clock || removed.Any(confirmed.Active.ContainsKey))
                    throw new InvalidDataException("Released lease remains active after recovery.");
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                pending.Data[expiry ? "CircuitWeave.HardwareBridge.ExpiryRecoveryFailure" :
                    "CircuitWeave.HardwareBridge.ReleaseRecoveryFailure"] = failure;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pending).Throw();
            }
        }
        // The original ledger operation keeps its observed acknowledgement outcome.
        if (expiry) Interlocked.Add(ref expirations, removed.Count);
        else Interlocked.Add(ref releases, removed.Count);
    }

    internal void ReleaseOwned(IEnumerable<CoreHlsCaptureRunV1> runs)
    {
        using AuthorityLock gate = Lock();
        State state = Load();
        List<string> removed = [];
        foreach (CoreHlsCaptureRunV1 run in runs)
        {
            string id = RunKey(run.RunId);
            if (state.Active.TryGetValue(id, out Lease? lease) && lease.Id == run.LeaseId &&
                lease.Capture == run.CaptureSha256 && state.Blobs[lease.Capture].Snapshot == run.SnapshotSha256 &&
                state.Active.Remove(id)) removed.Add(id);
        }
        if (removed.Count != 0) CommitLeaseRemoval(state, removed, expiry: false);
    }

    private static void ValidateProjectId(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > 128 || projectId.Any(char.IsControl))
            throw new InvalidDataException("Expected a bounded project identity.");
    }

    internal IReadOnlyList<CoreHlsCompilerStageRootV1> CompilerStageRoots(CoreHlsProjectRetentionV1 expected,
        CoreHlsCompilerStageRootV1? add, CancellationToken token,
        IReadOnlyList<CoreHlsCompilerStageArtifactV1>? artifacts = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        if (Project(state, expected.ProjectId) != expected)
            throw new InvalidDataException("Project or compiler graph changed.");
        CoreHlsCompilerStageRootV1[] roots = state.StageRoots?.GetValueOrDefault(expected.ProjectId) ?? [];
        if (add is null) return Array.AsReadOnly(roots);

        if (!ValidStageRoot(add))
            throw new InvalidDataException("Invalid compiler stage root.");
        if (!add.WorkspaceOwned && state.PhysicalVariants?.ContainsKey(expected.ProjectId) == true)
            throw new InvalidDataException("Physical variants require workspace-owned stage graphs.");
        if (add.WorkspaceOwned != (artifacts is not null))
            throw new InvalidDataException("Workspace roots require the stage graph publication operation.");
        CoreHlsCompilerStageRootV1? existing = Array.Find(roots, root => root.Stage == add.Stage && root.StageKeySha256 == add.StageKeySha256);
        if (existing is not null)
        {
            if (existing != add) throw new InvalidDataException("Compiler stage key already identifies different content.");
            if (artifacts is not null) WriteStageGraph(add, artifacts, token, verifyOnly: true);
            return Array.AsReadOnly(roots);
        }
        // Generic project handles do not carry a retention ID. They must not
        // mutate a physical selection, even if a project ID has been reused.
        if (state.PhysicalVariants?.ContainsKey(expected.ProjectId) == true)
            throw new InvalidDataException("Cannot extend a retained physical selection.");
        if (roots.Length >= 256) throw new InvalidOperationException("Project compiler stage root budget exhausted.");
        if (artifacts is not null)
            WriteStageGraph(add, artifacts, token, retained: roots);
        CoreHlsCompilerStageRootV1[] updated = roots.Append(add).ToArray();
        Dictionary<string, CoreHlsCompilerStageRootV1[]> projects = state.StageRoots ?? new(StringComparer.Ordinal);
        projects[expected.ProjectId] = updated;
        token.ThrowIfCancellationRequested();
        try
        {
            Commit(state with { Version = Math.Max(add.WorkspaceOwned ? 6 : 5, state.Version), StageRoots = projects });
        }
        catch (CoreHlsAdvanceUncertainException pending) when (artifacts is not null && OwnsAdvance(pending))
        {
            try
            {
                // Keep the original root, graph and authority lock through a single readback.
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                CancellationToken readToken = recovery.Token;
                State confirmed = Load(token: readToken, expectedAdvance: pending);
                AuthorityHead? head = remoteHead;
                CoreHlsCompilerStageRootV1[] confirmedRoots = confirmed.StageRoots?.GetValueOrDefault(expected.ProjectId) ?? [];
                if (Project(confirmed, expected.ProjectId) != expected || !confirmedRoots.SequenceEqual(updated))
                    throw new InvalidDataException("Recovered compiler roots differ from the original publication.");
                VerifyRetainedStages([add], readToken);
                if (remote!.Read(readToken) != head)
                    throw new InvalidDataException("Authority changed during compiler root reconciliation.");
                readToken.ThrowIfCancellationRequested();
            }
            catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or
                InvalidOperationException or OperationCanceledException or CryptographicException or JsonException)
            {
                pending.Data["CircuitWeave.HardwareBridge.StageGraphRecoveryFailure"] = failure;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pending).Throw();
            }
        }
        return Array.AsReadOnly(updated);

    }

    private static bool ValidStageRoot(CoreHlsCompilerStageRootV1? root) =>
        root?.Stage is { Length: > 0 and <= 64 } &&
        root.Stage.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.') &&
        IsSha256(root.StageKeySha256) && IsSha256(root.ArtifactSha256);

    internal void CheckProjectUpdate(string projectId, string capture,
        (string Snapshot, string Capture)? expected)
    {
        ValidateProjectId(projectId);
        using AuthorityLock gate = Lock();
        CheckProjectUpdate(Load(), projectId, capture, expected);
    }

    private static void CheckProjectUpdate(State state, string projectId, string capture,
        (string Snapshot, string Capture)? expected)
    {
        Dictionary<string, string>? pins = state.ProjectCaptures;
        if (state.LocalPublications?.ContainsKey(projectId) == true)
            throw new InvalidDataException("Local publication requires its issuing Host scope.");
        string? current = pins?.GetValueOrDefault(projectId);
        if (current != capture && state.PhysicalVariants?.ContainsKey(projectId) == true)
            throw new InvalidDataException("Release the exact physical retention before rebinding this identity.");
        if (expected is { } previous)
        {
            if (current is null || current != previous.Capture ||
                !state.Blobs.TryGetValue(current, out Blob? pinned) || pinned.Snapshot != previous.Snapshot)
                throw new InvalidDataException("Project retention changed or missing.");
        }
        else if (current is not null && current != capture)
            throw new InvalidOperationException("Replacement requires the previous snapshot and capture pins.");
        else if (current is null && pins?.Count >= 4096)
            throw new InvalidOperationException("Project retention budget exhausted.");
    }

    internal CoreHlsProjectRetentionV1 RetainVariant(CoreHlsProjectRetentionV1 expected,
        string variantProjectId, CancellationToken token)
        => RetainVariant(expected, variantProjectId, null, token);

    internal CoreHlsProjectRetentionV1 RetainVariant(CoreHlsProjectRetentionV1 expected,
        string variantProjectId, IReadOnlyList<CoreHlsCompilerStageRootV1>? selectedRoots,
        CancellationToken token) => RetainVariantCore(expected, variantProjectId, selectedRoots, false, token, out _);

    private CoreHlsProjectRetentionV1 RetainVariantCore(CoreHlsProjectRetentionV1 expected,
        string variantProjectId, IReadOnlyList<CoreHlsCompilerStageRootV1>? selectedRoots,
        bool physical, CancellationToken token, out Guid retentionId)
    {
        retentionId = Guid.Empty;
        ArgumentNullException.ThrowIfNull(expected);
        if (selectedRoots is { Count: > 256 }) throw new InvalidDataException("Variant stage root budget exceeded.");
        ValidateProjectId(variantProjectId);
        if (variantProjectId == expected.ProjectId)
            throw new InvalidDataException("A retained variant requires a distinct project identity.");
        token.ThrowIfCancellationRequested();
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        if (Project(state, expected.ProjectId) != expected)
            throw new InvalidDataException("Variant source project or graph changed.");
        CoreHlsProjectRetentionV1 variant = expected with { ProjectId = variantProjectId };
        CoreHlsCompilerStageRootV1[] sourceRoots = state.StageRoots?.GetValueOrDefault(expected.ProjectId) ?? [];
        HashSet<CoreHlsCompilerStageRootV1>? selection = selectedRoots?.Take(257).ToHashSet();
        CoreHlsCompilerStageRootV1[] roots = selection is null ? sourceRoots : sourceRoots.Where(selection.Contains).ToArray();
        if (selection is not null && (selection.Count != selectedRoots!.Count || roots.Length != selection.Count))
            throw new InvalidDataException("Variant roots must be unique authoritative roots of the source project.");
        Dictionary<string, string> pins = state.ProjectCaptures!;
        bool existing = pins.ContainsKey(variantProjectId);
        VariantOwner? owner = state.PhysicalVariants?.GetValueOrDefault(variantProjectId);
        // A new physical retention must never adopt an existing owner's lease.
        // Reopening requires the caller's exact retention ID through BindPhysicalVariant.
        if (physical && existing)
            throw new InvalidDataException("Physical variant already exists; reacquire its exact retention identity.");
        if (existing && (physical != (owner is not null) ||
            owner is not null && owner.SourceProjectId != expected.ProjectId))
            throw new InvalidDataException("Variant identity already belongs to another retention.");
        // Validate the pin transition before adding physical ownership. The
        // ownership marker itself makes CheckProjectUpdate reject rebinding.
        CheckProjectUpdate(state, variantProjectId, expected.CaptureSha256, null);
        if (physical)
        {
            if (roots.Any(root => !root.WorkspaceOwned))
                throw new InvalidDataException("Physical variants require workspace-owned roots.");
            retentionId = Guid.NewGuid();
            state = state with { PhysicalVariants = state.PhysicalVariants ?? new(StringComparer.Ordinal) };
            state.PhysicalVariants.Add(variantProjectId, new(expected.ProjectId, retentionId));
        }
        if (existing && (Project(state, variantProjectId) != variant ||
            !roots.ToHashSet().SetEquals(state.StageRoots?.GetValueOrDefault(variantProjectId) ?? [])))
            throw new InvalidDataException("Variant pin already identifies a different capture or stage set.");
        using FileStream captureLease = OpenVerifiedBlob(state.Blobs[expected.CaptureSha256], token);
        VerifyRetainedStages(roots, token);
        token.ThrowIfCancellationRequested();
        if (existing) return variant;
        pins.Add(variantProjectId, expected.CaptureSha256);
        if (roots.Length != 0) state.StageRoots!.Add(variantProjectId, roots);
        Commit(state);
        return variant;
    }

    internal CoreHlsVariantRetentionV1 BindPhysicalVariant(object scope, CoreHlsProjectRetentionV1 source,
        string variantId, CoreHlsCompilerStageRootV1[] roots, Guid? existing, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        ValidateProjectId(variantId);
        if (existing is null)
        {
            Guid id = Guid.Empty;
            try
            {
                CoreHlsProjectRetentionV1 retained = RetainVariantCore(source, variantId, roots, true, token, out id);
                return new(scope, source, retained, roots, id);
            }
            catch (CoreHlsAdvanceUncertainException pending) when (id != Guid.Empty)
            {
                pending.RetainPhysicalVariant(new(scope, source, variantId, [.. roots], id));
                throw;
            }
        }
        // Reacquisition never creates or adopts a pin. The source may already
        // have moved on to a different capture since this variant was retained.
        CoreHlsVariantRetentionV1 receipt = new CoreHlsVariantRetentionV1(scope, source, source with { ProjectId = variantId }, roots, existing.Value);
        token.ThrowIfCancellationRequested();
        using AuthorityLock gate = Lock();
        using FileStream captureLease = OpenVerifiedVariant(Load(token: token), receipt, token);
        Interlocked.Increment(ref reacquisitions);
        return receipt;
    }

    internal CoreHlsVariantRetentionV1 ReconcilePhysicalVariant(object scope,
        CoreHlsAdvanceUncertainException pending, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OwnsAdvance(pending))
            throw new InvalidDataException("The original interrupted physical retention for this authority slot is required.");
        using AuthorityLock gate = Lock();
        token.ThrowIfCancellationRequested();
        CoreHlsPhysicalVariantProposalV1 proposal = pending.ClaimPhysicalVariant(scope)
            ?? throw new InvalidDataException("The original physical retention has already been claimed or belongs to another session.");
        State state = Load(token: token, expectedAdvance: pending);
        AuthorityHead? head = remoteHead;
        CoreHlsVariantRetentionV1 receipt = new CoreHlsVariantRetentionV1(scope, proposal.Source,
            proposal.Source with { ProjectId = proposal.VariantProjectId }, proposal.Roots.ToArray(), proposal.RetentionId);
        using FileStream capture = OpenVerifiedVariant(state, receipt, token);
        if (remote!.Read(token) != head)
            throw new InvalidDataException("Authority changed during physical retention recovery.");
        token.ThrowIfCancellationRequested();
        return receipt;
    }

    private FileStream OpenVerifiedVariant(State state, CoreHlsVariantRetentionV1 receipt, CancellationToken token)
    {
        CoreHlsCompilerStageRootV1[] roots = CheckSelection(state, receipt, receipt.Variant);
        VerifyRetainedStages(roots, token);
        return OpenVerifiedBlob(state.Blobs[receipt.Variant.CaptureSha256], token);
    }

    private static CoreHlsCompilerStageRootV1[] CheckSelection(State state, CoreHlsVariantRetentionV1 receipt,
        CoreHlsProjectRetentionV1? expected)
    {
        CoreHlsProjectRetentionV1 variant = receipt.Variant;
        if (expected != variant) throw new InvalidDataException("Foreign variant selection.");
        string id = variant.ProjectId;
        if (state.PhysicalVariants?.GetValueOrDefault(id) is not { } owner ||
            owner.RetentionId != receipt.RetentionId || owner.SourceProjectId != receipt.Source.ProjectId ||
            id == receipt.Source.ProjectId || variant != (receipt.Source with { ProjectId = id }) ||
            Project(state, id) != variant)
            throw new InvalidDataException("Variant project binding changed before retirement.");
        CoreHlsCompilerStageRootV1[] roots = state.StageRoots?.GetValueOrDefault(id) ?? [];
        if (roots.Length != receipt.Roots.Count || !roots.ToHashSet().SetEquals(receipt.Roots))
            throw new InvalidDataException("Variant root ownership changed before retirement.");
        return roots;
    }

    internal void ReleasePhysicalVariant(CoreHlsVariantRetentionV1 receipt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        // Retirement authenticates the ownership edge in the ledger. It
        // grants no access to the payload, so damaged payloads must not
        // prevent the owner from releasing its retention.
        _ = CheckSelection(state, receipt, receipt.Variant);
        token.ThrowIfCancellationRequested();
        string id = receipt.Variant.ProjectId;
        state.PhysicalVariants!.Remove(id);
        state.ProjectCaptures!.Remove(id);
        state.StageRoots?.Remove(id);
        Commit(state);
    }

    internal void ReleaseStageRoot(CoreHlsProjectRetentionV1 expected, CoreHlsCompilerStageRootV1 root,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(root);
        token.ThrowIfCancellationRequested();
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        if (Project(state, expected.ProjectId) != expected)
            throw new InvalidDataException("Project changed before stage retirement.");
        CoreHlsCompilerStageRootV1[] roots = state.StageRoots?.GetValueOrDefault(expected.ProjectId) ?? [];
        CoreHlsCompilerStageRootV1? current = Array.Find(roots, item => item.Stage == root.Stage && item.StageKeySha256 == root.StageKeySha256);
        if (current is null) return;
        if (current != root) throw new InvalidDataException("Stage content or ownership changed before retirement.");
        if (state.PhysicalVariants?.ContainsKey(expected.ProjectId) == true)
            throw new InvalidDataException("Physical stage roots require ReleasePhysicalVariant.");
        if (roots.Length == 1) state.StageRoots!.Remove(expected.ProjectId);
        else state.StageRoots![expected.ProjectId] = roots.Where(item => item != root).ToArray();
        token.ThrowIfCancellationRequested();
        Commit(state);
    }

    internal void ChangePin(string projectId, string snapshot, string capture, CoreHlsCaptureRunV1? run,
        (string Snapshot, string Capture)? expected = null, CancellationToken token = default,
        CapturePublication? publication = null)
    {
        ValidateProjectId(projectId);
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        ChangePinLocked(state, projectId, snapshot, capture, run, expected, token, publication);
    }

    private void CheckRevision(State state, CoreHlsProjectPinV1? revision)
    {
        if (revision is null) return;
        ValidateProjectId(revision.ProjectId);
        CoreHlsProjectPinV1 current = CurrentProjectPin(state, revision.ProjectId);
        if (current != revision) throw new CoreHlsPinConflictException(current);
    }

    private CoreHlsProjectPinV1 CurrentProjectPin(State state, string projectId) =>
        new(CoreHlsCaptureEngineV1.ProjectPinSchema, projectId,
            Convert.ToHexStringLower(trustedHead ?? throw new InvalidDataException("Missing authenticated ledger.")),
            remoteHead?.Generation, state.ProjectCaptures?.ContainsKey(projectId) == true ? Project(state, projectId) : null);

    internal CoreHlsProjectPinV1 MeasureProjectReplacement(CoreHlsProjectPinV1 expected,
        CoreHlsCaptureRunV1 replacement, Guid correlationId, out CoreHlsProjectPinMeasurementV1? result,
        CancellationToken token)
    {
        ProjectPinMeasurement? previous = activeProjectPinMeasurement;
        var measurement = new ProjectPinMeasurement(this);
        activeProjectPinMeasurement = measurement;
        try { return ProjectPin(expected.ProjectId, expected, replacement, token); }
        finally
        {
            activeProjectPinMeasurement = previous;
            result = new(correlationId, measurement.LockAcquisitionTicks, measurement.LockHeldTicks,
                measurement.Reads, measurement.ReadBytes, measurement.ReadTicks,
                measurement.Commits, measurement.PreparedBytes, measurement.CommitTicks)
            {
                StopwatchFrequency = System.Diagnostics.Stopwatch.Frequency
            };
        }
    }

    internal CoreHlsProjectPinV1 ProjectPin(string projectId, CoreHlsProjectPinV1? expected,
        CoreHlsCaptureRunV1? replacement, CancellationToken token, bool reconcile = false, bool localRead = false)
    {
        ValidateProjectId(projectId);
        if ((reconcile || localRead) && (expected is not null || replacement is not null))
            throw new InvalidOperationException("Reconciliation cannot replace a project pin.");
        using AuthorityLock gate = Lock(token);
        // Expiring an unrelated lease would advance the very generation we
        // need to compare. Only promote authenticated prepared bytes here.
        State state = Load(token: token, reconcile: reconcile, requireResolvedPreparation: localRead, skipMaintenance: localRead);
        if (state.PhysicalVariants?.ContainsKey(projectId) == true)
            throw new InvalidDataException("Physical retention requires the exact variant identity and roots.");
        if (reconcile && remote!.Read(token) != remoteHead)
            throw new InvalidDataException("Authority changed during project pin reconciliation.");
        token.ThrowIfCancellationRequested();
        CoreHlsProjectPinV1 current = CurrentProjectPin(state, projectId);
        if (localRead)
        {
            RequireLocalHead(current, token);
            token.ThrowIfCancellationRequested();
        }
        if (expected is null) return current;
        if (current != expected) throw new CoreHlsPinConflictException(current);
        CoreHlsProjectRetentionV1? old = current.Retention;
        try
        {
            ChangePinLocked(state, projectId, replacement?.SnapshotSha256 ?? old!.SnapshotSha256,
                replacement?.CaptureSha256 ?? old!.CaptureSha256, replacement,
                old is null ? null : (old.SnapshotSha256, old.CaptureSha256), token, null);
        }
        catch (CoreHlsAdvanceUncertainException pending) when (replacement is not null)
        {
            // An uncertain maintenance commit in Load must never attest a replacement.
            pending.RetainProjectReplacement(this, expected, replacement);
            throw;
        }
        return CurrentProjectPin(state, projectId);
    }

    internal void ValidateLocalPublicationScope(LocalPublicationScope scope, Guid claimId,
        LocalCompilerHost.Scope origin, CancellationToken token,
        LocalPublicationScope.PublicationAuthorizationRequest? authorization = null, LocalPublicationScope.AuthorizationValidation validation = LocalPublicationScope.AuthorizationValidation.Registered)
    {
        scope.CheckBinding(claimId, origin, token);
        ValidateProjectId(scope.Predecessor.ProjectId);
        using AuthorityLock gate = Lock(token);
        scope.CheckBinding(claimId, origin, token);
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        var current = CurrentProjectPin(state, scope.Predecessor.ProjectId);
        var admission = scope.Admission;
        bool pendingDecision = validation != LocalPublicationScope.AuthorizationValidation.Registered;
        if (pendingDecision && authorization is null)
            throw new InvalidOperationException("Missing Host authorization.");
        if (pendingDecision)
        {
            if (state.ProjectCaptures?.ContainsKey(current.ProjectId) == true ||
                state.LocalPublications?.GetValueOrDefault(current.ProjectId)?.WorkspaceManifestSha256 !=
                    admission?.PredecessorManifestSha256)
                throw new InvalidDataException("Local project lineage differs from the admitted predecessor.");
        }
        if (pendingDecision)
            ValidateUnusedRun(state, LocalClaimKey(claimId), token);
        if (authorization is not null &&
            ((pendingDecision ? scope.AuthorizedPublication is not null : !ReferenceEquals(scope.AuthorizedPublication, authorization)) ||
             admission is null ||
             authorization.Admission.InvocationId != origin.InvocationId ||
             authorization.Admission.AttemptId != origin.AttemptId ||
             authorization.Admission.ClaimId != claimId ||
             authorization.Admission.IntentSha256 != origin.RequestSha256 ||
             authorization.Admission.DeadlineUtc != scope.DeadlineUtc ||
             authorization.Admission.Predecessor != scope.Predecessor ||
             authorization.Admission.PredecessorManifestSha256 != admission.PredecessorManifestSha256 ||
             authorization.Admission.LeaseId != admission.LeaseId ||
             authorization.Admission.AdmittedRevision != admission.Revision ||
             authorization.Admission.CaptureSha256 != admission.CaptureSha256))
            throw new InvalidDataException("Local authorization does not match the live admitted attempt.");
        if (current != (admission?.Revision ?? scope.EffectivePredecessor)) throw new CoreHlsPinConflictException(current);
        if (admission is not null)
        {
            var lease = new Lease(admission.LeaseId, admission.CaptureSha256, scope.DeadlineUtc.UtcTicks);
            var blob = RequireLocalBindingLocked(state, scope, origin, claimId, admission.Revision, lease, token);
            if (authorization is not null)
            {
                using var capture = OpenVerifiedBlob(blob, token);
                Action? verifyInventory = null;
                using var staged = pendingDecision
                    ? PinLocalSnapshot(authorization.WorkspaceManifest.Bytes.AsMemory(),
                        scope.StagedWorkspace, token, out _, out verifyInventory, authorization.Admission)
                    : null;
                verifyInventory?.Invoke();
                RequireLocalHead(current, token);
                RequireLocalBindingLocked(state, scope, origin, claimId, admission.Revision, lease, token);
                if (validation == LocalPublicationScope.AuthorizationValidation.Confirm)
                    scope.ConfirmAuthorization(authorization, token);
            }
        }
        scope.CheckBinding(claimId, origin, token);
    }


    // Gated primitive. The production Host must first authenticate the consumer context and stage the immutable snapshot.
    internal CoreHlsLocalPublicationReceipt LocalPublicationOutcome(LocalPublicationScope scope,
        LocalPublicationScope.PublicationAuthorizationRequest authorization, bool advance, CancellationToken token)
    {
        var origin = scope.Origin;
        Guid claim = scope.ClaimId;
        string projectId = scope.Predecessor.ProjectId;
        ValidateProjectId(projectId);
        using AuthorityLock gate = Lock(token);
        scope.CheckBinding(claim, origin, token);
        scope.RequireKnownPublicationOutcome();
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        if (scope.Admission is not { } admission || !ReferenceEquals(scope.AuthorizedPublication, authorization))
            throw new InvalidDataException("Local publication requires the confirmed admission and Host decision.");
        var lease = new Lease(admission.LeaseId, admission.CaptureSha256, scope.DeadlineUtc.UtcTicks);
        if (scope.ConfirmedPublication is { } confirmed)
        {
            var revision = CurrentProjectPin(state, projectId);
            RequireLocalBindingLocked(state, scope, origin, claim, revision, lease, token);
            using var snapshot = PinLocalSnapshot(authorization.WorkspaceManifest.Bytes.AsMemory(), scope.StagedWorkspace, token, out var confirmedAddress, out var verifyReadbackInventory, authorization.Admission);
            if (confirmedAddress != confirmed.Publication.SnapshotAddress ||
                confirmed.Publication.InvocationId != origin.InvocationId ||
                confirmed.Publication.AttemptId != origin.AttemptId || confirmed.Publication.ClaimId != claim ||
                confirmed.Publication.LeaseId != lease.Id || confirmed.Publication.LeaseDeadlineUtcTicks != lease.Until ||
                confirmed.Publication.IntentSha256 != origin.RequestSha256 ||
                confirmed.Publication.CaptureSha256 != admission.CaptureSha256 ||
                confirmed.ProjectId != projectId ||
                confirmed.Publication.AppliedRunManifestSha256 != authorization.AppliedRunManifest.Sha256 ||
                confirmed.Publication.WorkspaceManifestSha256 != authorization.WorkspaceManifest.Sha256 ||
                confirmed.Publication.PredecessorManifestSha256 != admission.PredecessorManifestSha256)
                throw new InvalidDataException("Live scope or staged snapshot differs from the original publication.");
            var receipt = VerifyLocalPublicationReceipt(state, confirmed, token, verifyReadbackInventory);
            RequireLocalBindingLocked(state, scope, origin, claim, revision, lease, token);
            return receipt;
        }
        if (!advance)
            throw new InvalidOperationException("Local project publication has not been confirmed.");
        var capture = RequireLocalBindingLocked(state, scope, origin, claim, admission.Revision, lease, token);
        if (state.ProjectCaptures?.ContainsKey(projectId) == true)
            throw new InvalidDataException("The selected project is retained by the legacy publication route.");

        string claimKey = LocalClaimKey(claim);
        ValidateUnusedRun(state, claimKey, token);
        string? predecessor = admission.PredecessorManifestSha256;
        var current = state.LocalPublications?.GetValueOrDefault(projectId);
        if (current?.WorkspaceManifestSha256 != predecessor || current?.ClaimId == claim || current?.AttemptId == origin.AttemptId)
            throw new InvalidDataException("Local publication predecessor or original claim differs from the ledger.");
        long generation = checked((state.LocalPublications?.Values.Max(entry => entry.Generation) ?? 0) + 1);
        using var staged = PinLocalSnapshot(authorization.WorkspaceManifest.Bytes.AsMemory(), scope.StagedWorkspace, token, out var snapshotAddress, out var verifyStagedInventory, authorization.Admission);
        var publication = new CoreHlsLocalPublishedProject(origin.InvocationId, origin.AttemptId, claim,
            lease.Id, origin.RequestSha256, lease.Until, admission.CaptureSha256,
            authorization.AppliedRunManifest.Sha256, authorization.WorkspaceManifest.Sha256, predecessor, generation, snapshotAddress)
        {
            ScalarCheckpointCaptureSha256 = scope.RetainedRun.Compilation.ScalarCheckpointOrigin?.CaptureSha256
        };
        Dictionary<string, CoreHlsLocalPublishedProject> updates = state.LocalPublications is { } publications
            ? new(publications, StringComparer.Ordinal) : new(StringComparer.Ordinal);
        if (current is null && updates.Count >= 4096)
            throw new InvalidOperationException("Local project publication limit reached.");
        updates[projectId] = publication;


        using var file = OpenVerifiedBlob(capture, token);
        using var checkpointCapture = OpenLocalCheckpointCapture(state, publication.ScalarCheckpointCaptureSha256, token);
        RequireLocalHead(admission.Revision, token);
        return scope.CommitPublication(authorization, () =>
        {
            void BeforeAdvance()
            {
                if (!ReferenceEquals(scope.AuthorizedPublication, authorization))
                    throw new InvalidDataException("Local publication authorization changed before the ledger advance.");
                verifyStagedInventory();
                RequireLocalHead(admission.Revision, token);
                RequireLocalBindingLocked(state, scope, origin, claim, admission.Revision, lease, token);
            }
            BeforeAdvance();
            State proposalState = ConsumeRun(state, claimKey, token, BeforeAdvance) with { LocalPublications = updates };
            try { Commit(proposalState, BeforeAdvance, token); }
            catch (CoreHlsAdvanceUncertainException pending)
            {
                var proposal = new CoreHlsLocalPublicationReceipt(projectId, publication, pending.ProposedLedgerSha256,
                    pending.ProposedGeneration == 0 ? null : pending.ProposedGeneration);
                pending.LocalPublicationRecovery = new(Path.GetFileName(anchor), remote?.Slot ?? "", proposal);
                throw;
            }
            var committed = CurrentProjectPin(state, projectId);
            return new(Path.GetFileName(anchor), remote?.Slot ?? "",
                new(projectId, publication, committed.LedgerSha256, committed.Generation));
        });
    }

    /// <summary>Revokes the exact admitted lease after Host authorization and before publication CAS.</summary>
    internal CoreHlsProjectPinV1 RevokeAuthorizedLocalLease(LocalPublicationScope scope,
        LocalPublicationScope.PublicationAuthorizationRequest authorization, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(authorization);
        var origin = scope.Origin;
        Guid claim = scope.ClaimId;
        string projectId = scope.Predecessor.ProjectId;
        using AuthorityLock gate = Lock(token);
        scope.CheckBinding(claim, origin, token);
        scope.RequireKnownPublicationOutcome();
        State state = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
        if (scope.Admission is not { } admission || !ReferenceEquals(scope.AuthorizedPublication, authorization) ||
            scope.ConfirmedPublication is not null || authorization.Admission.InvocationId != origin.InvocationId ||
            authorization.Admission.AttemptId != origin.AttemptId || authorization.Admission.ClaimId != claim ||
            authorization.Admission.LeaseId != admission.LeaseId || authorization.Admission.IntentSha256 != origin.RequestSha256 ||
            authorization.Admission.AdmittedRevision != admission.Revision ||
            authorization.Admission.CaptureSha256 != admission.CaptureSha256 ||
            authorization.Admission.DeadlineUtc != scope.DeadlineUtc)
            throw new InvalidDataException("Lease revocation does not match the original Host authorization and admission.");

        CoreHlsProjectPinV1 current = CurrentProjectPin(state, projectId);
        if (current != admission.Revision)
            throw new CoreHlsPinConflictException(current, "The admitted authority revision changed before lease revocation.");
        if (state.LocalPublications?.Values.Any(publication =>
                publication.AttemptId == origin.AttemptId || publication.ClaimId == claim) == true)
            throw new InvalidOperationException("The original Local attempt or claim already has a committed publication.");
        ValidateUnusedRun(state, LocalClaimKey(claim), token);

        return scope.CommitAuthorizedLeaseRevocation(authorization, () =>
        {
            // Lock order is AuthorityLock -> scope gate, matching CAS. Dispose marks
            // the scope first and releases its gate before attempting store cleanup.
            scope.CheckBinding(claim, origin, token);
            var exactLease = new Lease(admission.LeaseId, admission.CaptureSha256, scope.DeadlineUtc.UtcTicks);
            _ = RequireLocalBindingLocked(state, scope, origin, claim, admission.Revision, exactLease, token);
            string id = LocalRunKey(origin.AttemptId);
            if (!state.Active.Remove(id))
                throw new InvalidDataException("The original Host Local lease is no longer active.");
            // This removal is serialized with LocalPublicationOutcome/CAS by AuthorityLock.
            CommitLeaseRemoval(state, [id], expiry: false);
            State after = Load(token: token, requireResolvedPreparation: true, skipMaintenance: true);
            CoreHlsProjectPinV1 final = CurrentProjectPin(after, projectId);
            if (after.Active.ContainsKey(id) || after.LocalPublications?.Values.Any(publication =>
                    publication.AttemptId == origin.AttemptId || publication.ClaimId == claim) == true)
                throw new InvalidDataException("Local lease revocation did not leave the original attempt unpublished.");
            return final;
        });
    }

    private static PublicationDirectories PinLocalSnapshot(ReadOnlyMemory<byte> workspaceManifest,
        string? workspace, CancellationToken token, out string snapshotAddress, out Action verifyInventory,
        LocalAdmissionContext? admission = null)
    {
        if (!OperatingSystem.IsWindows() || workspace is null || !Path.IsPathFullyQualified(workspace))
            throw new InvalidDataException("Local publication requires a pinned Windows staging workspace.");
        using var manifest = JsonDocument.Parse(workspaceManifest,
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        const int maximumSnapshotFiles = 152;
        var indexedArtifacts = manifest.RootElement.GetProperty("artifacts");
        // The detached manifest occupies a slot even if there are no sidecars.
        if (indexedArtifacts.GetArrayLength() >= maximumSnapshotFiles)
            throw new InvalidDataException("Local snapshot file count exceeds bounds.");
        var files = new SortedDictionary<string, (long Length, string Sha)>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "studio.project.json" };
        string? address = null;
        long total = 0;
        foreach (var row in indexedArtifacts.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string[]? path = row.GetProperty("relativePath").GetString()?.Split('/');
            string? sha = row.GetProperty("sha256").GetString();
            long length = row.GetProperty("byteLength").GetInt64();
            if (path is not ["snapshots", var digest, var name] || !IsSha256(digest) ||
                (address is not null && address != digest) || name.Length is < 1 or > 120 ||
                name[0] == '.' || name[^1] == '.' ||
                !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ||
                !names.Add(name) || !IsSha256(sha) || length is < 1 or > 32 * 1024 * 1024 ||
                (total += length) > 128L * 1024 * 1024)
                throw new InvalidDataException("Invalid Local staged artifact inventory.");
            address = digest;
            files.Add(name, (length, sha!));
        }
        if (address is null) throw new InvalidDataException("Missing Local snapshot address.");
        snapshotAddress = address;
        string directory = Path.Combine(workspace, "snapshots", address);
        var held = new PublicationDirectories();
        try
        {
            var parents = new Stack<string>();
            for (DirectoryInfo? parent = new(directory); parent?.Parent is not null; parent = parent.Parent)
                parents.Push(parent.FullName);
            foreach (string parent in parents)
                held.Handles.Push(GeneratedOutputCapture.PinDirectoryIdentity(parent));
            var detached = GeneratedOutputCapture.OpenPinnedRead(Path.Combine(directory, "studio.project.json"));
            held.Handles.Push(detached);
            if (detached.Length is < 2 or > 4 * 1024 * 1024 || total + detached.Length > 128L * 1024 * 1024)
                throw new InvalidDataException("Local detached manifest exceeds bounds.");
            byte[] detachedBytes = new byte[checked((int)detached.Length)];
            detached.ReadExactly(detachedBytes);
            var options = new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false };
            using var selfContained = JsonDocument.Parse(detachedBytes, options);
            var reconstructed = System.Text.Json.Nodes.JsonNode.Parse(selfContained.RootElement.GetRawText())!;
            var artifacts = reconstructed["artifacts"]?.AsArray() ??
                throw new InvalidDataException("Local snapshot has no detached artifact inventory.");
            if (artifacts.Count != files.Count)
                throw new InvalidDataException("Local detached manifest differs from the authorized inventory.");
            foreach (var artifact in artifacts)
            {
                token.ThrowIfCancellationRequested();
                string? name = artifact?["relativePath"]?.GetValue<string>();
                if (name is null || !files.ContainsKey(name))
                    throw new InvalidDataException("Local detached manifest has an invalid artifact path.");
                artifact!["relativePath"] = "snapshots/" + address + "/" + name;
            }
            using var rebuilt = JsonDocument.Parse(reconstructed.ToJsonString(), options);
            if (!JsonElement.DeepEquals(rebuilt.RootElement, manifest.RootElement))
                throw new InvalidDataException("Local detached manifest differs from the authorized workspace manifest.");
            files.Add("studio.project.json", (detachedBytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(detachedBytes))));
            foreach (var (name, pin) in files)
            {
                if (name == "studio.project.json") continue;
                var file = GeneratedOutputCapture.OpenPinnedRead(Path.Combine(directory, name));
                held.Handles.Push(file);
                VerifyContent(file, new(pin.Sha, "", checked((int)pin.Length)), token);
            }
            // The publisher addresses the entire flat payload, including
            // deliberately unindexed build-state and provenance sidecars.
            total += detachedBytes.Length;
            string[] actual = Directory.EnumerateFileSystemEntries(directory).Take(maximumSnapshotFiles + 1).ToArray();
            if (actual.Length > maximumSnapshotFiles)
                throw new InvalidDataException("Local snapshot file count exceeds bounds.");
            foreach (string path in actual)
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if (files.ContainsKey(name)) continue;
                if (name.Length is < 1 or > 120 || name[0] == '.' || name[^1] == '.' ||
                    !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') || !names.Add(name))
                    throw new InvalidDataException("Invalid unindexed Local snapshot file name.");
                var sidecar = GeneratedOutputCapture.OpenPinnedRead(path);
                held.Handles.Push(sidecar);
                long length = sidecar.Length;
                if (length is < 1 or > 32L * 1024 * 1024 || (total += length) > 128L * 1024 * 1024)
                    throw new InvalidDataException("Unindexed Local snapshot payload exceeds bounds.");
                string digest = Convert.ToHexStringLower(SHA256.HashDataAsync(sidecar, token).GetAwaiter().GetResult());
                if (sidecar.Position != length || sidecar.Length != length)
                    throw new InvalidDataException("Unindexed Local snapshot file changed.");
                files.Add(name, (length, digest));
            }
            var input = new System.Text.StringBuilder("CircuitWeave/StudioSnapshot/v2\n");
            foreach (var (name, pin) in files)
                input.Append(name).Append(':').Append(pin.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(':').Append(pin.Sha).Append('\n');
            if (IdentityKey(input.ToString()) != address)
                throw new InvalidDataException("Local staged snapshot differs from its content address.");
            verifyInventory = () =>
            {
                token.ThrowIfCancellationRequested();
                string[] entries = Directory.EnumerateFileSystemEntries(directory).Take(files.Count + 1).ToArray();
                if (entries.Length != files.Count || entries.Any(entry => !files.ContainsKey(Path.GetFileName(entry))))
                    throw new InvalidDataException("Local staged snapshot file inventory changed.");
            };
            if (admission is not null)
            {
                const string buildStateName = "studio-build-state.json";
                if (!files.TryGetValue(buildStateName, out var pin) || pin.Length > 4 * 1024 * 1024 ||
                    admission.Compilation.ValidatorDigest is null)
                    throw new InvalidDataException("Local snapshot has no bounded build state or validator pin.");
                using var buildStateFile = GeneratedOutputCapture.OpenPinnedRead(Path.Combine(directory, buildStateName));
                byte[] raw = new byte[checked((int)pin.Length)];
                buildStateFile.ReadExactly(raw);
                if (buildStateFile.ReadByte() != -1 ||
                    Convert.ToHexStringLower(SHA256.HashData(raw)) != pin.Sha)
                    throw new InvalidDataException("Local build state bytes differ from the staged snapshot.");
                token.ThrowIfCancellationRequested();
                using var buildState = JsonDocument.Parse(raw, options);
                var state = buildState.RootElement;
                if (state.GetProperty("schemaVersion").GetString() != "cwstudio.build-state/v1" ||
                    state.GetProperty("projectId").GetString() != admission.Predecessor.ProjectId ||
                    state.GetProperty("status").GetString() != "candidateOnly" ||
                    state.GetProperty("sourceDigest").GetString() != admission.Compilation.SemanticSnapshotSha256 ||
                    state.GetProperty("hwirDigest").GetString() != admission.Compilation.ValidatorDigest)
                    throw new InvalidDataException("Local snapshot build state differs from the admitted candidate.");
            }
            verifyInventory();
            return held;
        }
        catch { held.Dispose(); throw; }
    }

    internal CoreHlsLocalPublicationReceipt ReconcileLocalPublication(CoreHlsLocalPublicationRecoveryPin recovery,
        CancellationToken token, string? stagedWorkspace = null, ReadOnlyMemory<byte> workspaceManifest = default,
        Action? verifyLiveRecovery = null, LocalAdmissionContext? admission = null)
    {
        if (recovery.WorkspaceAnchor != Path.GetFileName(anchor) || recovery.AuthoritySlot != (remote?.Slot ?? "") ||
            recovery.Proposal is not { Publication: not null } proposal || !IsSha256(proposal.LedgerSha256) ||
            (remote is null ? proposal.AuthorityGeneration is not null : proposal.AuthorityGeneration is not > 0))
            throw new InvalidDataException("Expected the original publication recovery pins from this workspace.");
        ValidateProjectId(proposal.ProjectId);
        if (stagedWorkspace is null && !workspaceManifest.IsEmpty)
            throw new InvalidDataException("Local recovery manifest requires its staged workspace.");
        byte[]? owned = null;
        if (stagedWorkspace is not null)
        {
            if (!Path.IsPathFullyQualified(stagedWorkspace) || workspaceManifest.Length is < 2 or > 4 * 1024 * 1024)
                throw new InvalidDataException("Invalid Local recovery workspace or manifest bounds.");
            token.ThrowIfCancellationRequested();
            owned = workspaceManifest.ToArray();
            if (Convert.ToHexStringLower(SHA256.HashData(owned)) != proposal.Publication.WorkspaceManifestSha256)
                throw new InvalidDataException("Local recovery manifest differs from the original publication.");
        }

        using AuthorityLock gate = Lock(token);
        Action? verifyInventory = null;
        string? address = null;
        using var snapshot = owned is null ? null :
            PinLocalSnapshot(owned, stagedWorkspace, token, out address, out verifyInventory, admission);
        if (snapshot is not null && address != proposal.Publication.SnapshotAddress)
            throw new InvalidDataException("Local recovery snapshot address differs from the original publication.");
        token.ThrowIfCancellationRequested();
        using var recoveryInputs = new PublicationDirectories();
        State state = Load(token: token, expectedRecovery: new(proposal.AuthorityGeneration ?? 0, proposal.LedgerSha256),
            validateRecovery: recovered =>
            {
                var capture = RequireLocalPublicationCapture(recovered, proposal, token);
                if (admission is not null && capture.Snapshot != admission.Compilation.LocalSnapshotSha256)
                    throw new InvalidDataException("Recovered capture snapshot differs from the original admission.");
                recoveryInputs.Handles.Push(OpenVerifiedBlob(capture, token));
                if (OpenLocalCheckpointCapture(recovered, proposal.Publication.ScalarCheckpointCaptureSha256, token)
                    is { } checkpoint)
                    recoveryInputs.Handles.Push(checkpoint);
                verifyInventory?.Invoke();
                if (verifyLiveRecovery is not null)
                {
                    var publication = proposal.Publication;
                    var expectedLease = new Lease(publication.LeaseId, publication.CaptureSha256,
                        publication.LeaseDeadlineUtcTicks);
                    if (!recovered.Active.TryGetValue(LocalRunKey(publication.AttemptId), out var active) ||
                        active != expectedLease)
                        throw new InvalidDataException("Recovered Local publication has no matching active attempt lease.");
                    RequireLiveLease(recovered, active);
                    verifyLiveRecovery();
                }
            });
        return VerifyLocalPublicationReceipt(state, proposal, token, () =>
        {
            verifyInventory?.Invoke();
            verifyLiveRecovery?.Invoke();
        });
    }

    private CoreHlsLocalPublicationReceipt VerifyLocalPublicationReceipt(State state,
        CoreHlsLocalPublicationReceipt receipt, CancellationToken token, Action? verifyPinnedInputs = null)
    {
        var current = CurrentProjectPin(state, receipt.ProjectId);
        if (current.LedgerSha256 != receipt.LedgerSha256 || current.Generation != receipt.AuthorityGeneration)
            throw new InvalidDataException("Authority does not report the original Local publication.");
        var capture = RequireLocalPublicationCapture(state, receipt, token);
        using var pinned = OpenVerifiedBlob(capture, token);
        using var checkpoint = OpenLocalCheckpointCapture(state, receipt.Publication.ScalarCheckpointCaptureSha256, token);
        verifyPinnedInputs?.Invoke();
        RequireLocalHead(current, token);
        token.ThrowIfCancellationRequested();
        return receipt;
    }

    private FileStream? OpenLocalCheckpointCapture(State state, string? digest, CancellationToken token)
    {
        if (digest is null) return null;
        if (!state.Blobs.TryGetValue(digest, out var checkpoint))
            throw new InvalidDataException("Local publication checkpoint capture is missing.");
        return OpenVerifiedBlob(checkpoint, token);
    }

    private Blob RequireLocalPublicationCapture(State state, CoreHlsLocalPublicationReceipt receipt, CancellationToken token)
    {
        if (state.LocalPublications?.GetValueOrDefault(receipt.ProjectId) != receipt.Publication ||
            !IsConsumed(state, LocalClaimKey(receipt.Publication.ClaimId), token) ||
            !IsConsumed(state, LocalRunKey(receipt.Publication.AttemptId), token) ||
            !state.Blobs.TryGetValue(receipt.Publication.CaptureSha256, out var capture))
            throw new InvalidDataException("Authority does not report the original Local publication.");
        return capture;
    }

    private void ChangePinLocked(State state, string projectId, string snapshot, string capture,
        CoreHlsCaptureRunV1? run, (string Snapshot, string Capture)? expected,
        CancellationToken token, CapturePublication? publication)
    {
        if (!state.Blobs.TryGetValue(capture, out Blob? blob) || blob.Snapshot != snapshot)
            throw new InvalidDataException("Unknown capture and snapshot pair.");
        Dictionary<string, string> pins = state.ProjectCaptures ?? new Dictionary<string, string>(StringComparer.Ordinal);
        using FileStream? captureLease = run is null ? null : OpenVerifiedBlob(blob, token);
        if (run is null)
        {
            if (state.PhysicalVariants?.ContainsKey(projectId) == true)
                throw new InvalidDataException("Physical retention requires ReleasePhysicalVariant.");
            if (!pins.TryGetValue(projectId, out var bound) || bound != capture)
                throw new InvalidDataException("Project retention changed or missing.");
            pins.Remove(projectId);
            state.StageRoots?.Remove(projectId);
        }
        else
        {
            if (!state.Active.TryGetValue(RunKey(run.RunId), out Lease? lease) || lease.Id != run.LeaseId ||
                lease.Capture != capture || run.SnapshotSha256 != snapshot)
                throw new InvalidDataException("Retention requires an active lease for this capture.");
            token.ThrowIfCancellationRequested();
            RequireLiveLease(state, lease);
            CheckProjectUpdate(state, projectId, capture, expected);
            if (publication is not null)
            {
                PublishAndRetain(state, projectId, capture, lease, publication, token);
                return;
            }
            if (pins.GetValueOrDefault(projectId) == capture) return;
            pins[projectId] = capture;
            state.StageRoots?.Remove(projectId);
        }
        token.ThrowIfCancellationRequested();
        // Earlier collectors must reject the ledger even when the last pin was just removed.
        Commit(state with { Version = Math.Max(2, state.Version), ProjectCaptures = pins });
    }

    internal byte[] PublishReopened(CoreHlsProjectRetentionV1 expected, CoreHlsCaptureRunV1 run,
        string requestPath, string manifestPath, byte[] request, string requestSha, CancellationToken token)
    {
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        token.ThrowIfCancellationRequested();
        if (Project(state, expected.ProjectId) != expected ||
            !state.Active.TryGetValue(RunKey(run.RunId), out Lease? lease) || lease.Id != run.LeaseId ||
            lease.Capture != expected.CaptureSha256)
            throw new InvalidDataException("Project, compiler graph or lease changed before reopen publication.");
        using FileStream captureLease = OpenVerifiedBlob(state.Blobs[expected.CaptureSha256], token);
        CoreHlsCompilerStageRootV1[] roots = state.StageRoots?.GetValueOrDefault(expected.ProjectId) ?? [];
        VerifyRetainedStages(roots, token);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            status = "Reopened", run.RunId, retention = expected, requestSha256 = requestSha,
            compilerStageRoots = roots, hasFreshCscEvidence = false
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        CapturePublication publication = new CapturePublication(requestPath, request, manifestPath, manifest);
        PublishAndRetain(state, expected.ProjectId, expected.CaptureSha256, lease, publication, token, requestSha);
        return manifest;
    }

    // The ledger lock covers both renames and the authority commit. After an
    // interruption, only a complete, digest-matching pair can advance the pin.
    private void PublishAndRetain(State state, string project, string capture, Lease lease,
        CapturePublication publication, CancellationToken token, string? expectedRequestSha = null)
    {
        OutputPin request = Pin(publication.RequestPath, publication.Request);
        if (expectedRequestSha is not null && request.Sha256 != expectedRequestSha)
            throw new InvalidDataException("Reopened request bytes changed before publication.");
        OutputPin receipt = Pin(publication.ReceiptPath, publication.Receipt);
        PublicationIntent intent = new PublicationIntent(project, capture, request, receipt);
        if (string.Equals(request.Path, receipt.Path, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Expected distinct publication destinations.");
        using PublicationDirectories directories = PinPublicationDirectories(intent);
        foreach (OutputPin? output in new[] { request, receipt })
        {
            if (File.Exists(output.Path) || Directory.Exists(output.Path) || new FileInfo(output.Path).LinkTarget is not null)
                throw new InvalidDataException("Publication requires new output files.");
        }

        string? stagedRequest = null, stagedReceipt = null;
        bool journaled = false;
        try
        {
            Stage(request, publication.Request, ref stagedRequest);
            Stage(receipt, publication.Receipt, ref stagedReceipt);
            token.ThrowIfCancellationRequested();
            // After the durable intent, existing crash recovery owns the pair.
            RequireLiveLease(state, lease);
            state = state with { Version = Math.Max(4, state.Version), Publication = intent };
            // A lost CAS response may leave this intent authoritative even if Commit throws.
            journaled = true;
            Commit(state);
            InstallFile(stagedReceipt!, receipt.Path, overwrite: false);
            stagedReceipt = null;
            using FileStream receiptLease = OpenMatchingOutput(receipt)
                ?? throw new InvalidDataException("Published receipt differs before request installation.");
            InstallFile(stagedRequest!, request.Path, overwrite: false);
            stagedRequest = null;
            using FileStream? requestLease = OpenMatchingOutput(request);
            if (requestLease is null)
                throw new InvalidDataException("Publication changed before the workspace commit.");
            CommitPublication(state, intent);
        }
        catch (Exception ex) when (journaled &&
            ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            throw intent.Interrupted(this, ex);
        }
        finally
        {
            if (!journaled)
            {
                if (stagedRequest is not null) File.Delete(stagedRequest);
                if (stagedReceipt is not null) File.Delete(stagedReceipt);
            }
        }

        OutputPin Pin(string path, byte[] bytes)
        {
            using MemoryStream input = new MemoryStream(bytes, writable: false);
            return new(path, bytes.Length,
                Convert.ToHexStringLower(SHA256.HashDataAsync(input, token).GetAwaiter().GetResult()));
        }

        void Stage(OutputPin pin, byte[] bytes, ref string? staged)
        {
            string temp = PublicationStage(intent, pin);
            // An interrupted preparation can leave the authenticated bytes at this name.
            if (File.Exists(temp))
            {
                using FileStream? prior = OpenMatchingOutput(pin with { Path = temp });
                if (prior is null) throw new InvalidDataException("Existing staged publication differs from its pin.");
                staged = temp;
                return;
            }
            string scratch = temp + "." + Guid.NewGuid().ToString("N");
            bool owned = false;
            try
            {
                using (FileStream stream = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    owned = true;
                    for (int offset = 0; offset < bytes.Length; offset += 65536)
                    {
                        token.ThrowIfCancellationRequested();
                        stream.Write(bytes.AsSpan(offset, Math.Min(65536, bytes.Length - offset)));
                    }
                    stream.Flush(true);
                }
                InstallFile(scratch, temp, overwrite: false);
                staged = temp;
                owned = false;
            }
            finally { if (owned) File.Delete(scratch); }
        }
    }

    private string PublicationStage(PublicationIntent intent, OutputPin output)
    {
        byte[] address = JsonSerializer.SerializeToUtf8Bytes(new { domain = "hardwarebridge/publication-stage/v1", intent, output.Path });
        return Path.Combine(Path.GetDirectoryName(output.Path)!, ".hb-stage-" +
            Convert.ToHexStringLower(HMACSHA256.HashData(key, address)));
    }

    private sealed class PublicationDirectories : IDisposable
    {
        internal readonly Stack<IDisposable> Handles = new();
        public void Dispose()
        {
            while (Handles.TryPop(out IDisposable? handle)) handle.Dispose();
        }
    }

    private PublicationDirectories PinPublicationDirectories(PublicationIntent intent)
    {
        PublicationDirectories directories = new PublicationDirectories();
        try
        {
            StringComparer comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            HashSet<string> seen = new HashSet<string>(comparer);
            foreach (OutputPin? output in new[] { intent.Request, intent.Receipt })
            {
                Stack<string> parents = new Stack<string>();
                for (DirectoryInfo? directory = new FileInfo(output.Path).Directory; directory is not null; directory = directory.Parent)
                {
                    if (!directory.Exists) throw new DirectoryNotFoundException(directory.FullName);
                    if (parents.Count >= 128 || (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        comparer.Equals(directory.FullName, root) || comparer.Equals(directory.FullName, Path.GetDirectoryName(anchor)) ||
                        comparer.Equals(directory.FullName, Path.GetDirectoryName(legacyAnchor)))
                        throw new InvalidDataException("Expected private publication directories outside workspace and authority storage.");
                    if (directory.Parent is not null) parents.Push(directory.FullName);
                }
                if (OperatingSystem.IsWindows())
                    foreach (string parent in parents)
                        if (seen.Add(parent)) directories.Handles.Push(GeneratedOutputCapture.PinDirectoryIdentity(parent));
            }
            return directories;
        }
        catch { directories.Dispose(); throw; }
    }

    private State FinishPublication(State state, PublicationIntent intent)
    {
        // The request is the visibility boundary for consumers. Recover a staged
        // pair receipt-first, and never replace a file installed by another owner.
        bool Available(OutputPin pin)
        {
            if (Directory.Exists(pin.Path)) return false;
            using FileStream? final = OpenMatchingOutput(pin);
            if (final is not null) return true;
            if (File.Exists(pin.Path) || Directory.Exists(pin.Path)) return false;
            using FileStream? staged = OpenMatchingOutput(pin with { Path = PublicationStage(intent, pin) });
            return staged is not null;
        }
        using PublicationDirectories? directories = Directory.Exists(Path.GetDirectoryName(intent.Request.Path)) &&
            Directory.Exists(Path.GetDirectoryName(intent.Receipt.Path)) ? PinPublicationDirectories(intent) : null;
        if (directories is not null && Available(intent.Receipt) && Available(intent.Request))
        {
            // Validate retained content before making either output visible.
            using FileStream captureLease = OpenVerifiedBlob(state.Blobs[intent.Capture]);
            if (state.ProjectCaptures?.GetValueOrDefault(intent.Project) == intent.Capture)
                VerifyRetainedStages(state.StageRoots?.GetValueOrDefault(intent.Project) ?? [], default);
            using FileStream receiptLease = Restore(intent.Receipt);
            using FileStream requestLease = Restore(intent.Request);

            FileStream Restore(OutputPin pin)
            {
                if (!File.Exists(pin.Path))
                    InstallFile(PublicationStage(intent, pin), pin.Path, overwrite: false);
                return OpenMatchingOutput(pin)
                    ?? throw new InvalidDataException("Recovered publication differs from its durable intent.");
            }
            return CommitPublication(state, intent);
        }
        // A missing directory or a conflicting destination can be temporary. Dropping
        // the intent here would let GC discard the capture behind a visible receipt.
        throw new IOException("The pinned publication pair is unavailable or conflicts with an existing destination.");
    }

    private State CommitPublication(State state, PublicationIntent intent)
    {
        Dictionary<string, string> pins = state.ProjectCaptures ?? throw new InvalidDataException("Missing project pins.");
        if (state.PhysicalVariants?.ContainsKey(intent.Project) == true &&
            pins.GetValueOrDefault(intent.Project) != intent.Capture)
            throw new InvalidDataException("Pending publication cannot replace a physical variant.");
        if (pins.GetValueOrDefault(intent.Project) != intent.Capture)
            state.StageRoots?.Remove(intent.Project);
        pins[intent.Project] = intent.Capture;
        state = state with { Publication = null };
        Commit(state);
        return state;
    }

    internal void VerifyRecoveredPublication(CoreHlsProjectPinV1 revision,
        CoreHlsPublicationInterruptedException interrupted, CancellationToken token)
    {
        if (interrupted.Workspace != Path.GetFileName(anchor) || interrupted.Slot != remote?.Slot ||
            revision.ProjectId != interrupted.ProjectId || revision.Retention?.CaptureSha256 != interrupted.CaptureSha256)
            throw new InvalidDataException("Interrupted publication belongs to a different workspace or capture.");
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        CheckRevision(state, revision);
        PublicationIntent intent = new PublicationIntent(interrupted.ProjectId, interrupted.CaptureSha256,
            new(interrupted.RequestPath, interrupted.RequestLength, interrupted.RequestSha256),
            new(interrupted.ReceiptPath, interrupted.ReceiptLength, interrupted.ReceiptSha256));
        using PublicationDirectories directories = PinPublicationDirectories(intent);
        using FileStream capture = OpenVerifiedBlob(state.Blobs[intent.Capture], token);
        using FileStream receipt = OpenMatchingOutput(intent.Receipt, token)
            ?? throw new InvalidDataException("Recovered receipt missing or changed.");
        using FileStream request = OpenMatchingOutput(intent.Request, token)
            ?? throw new InvalidDataException("Recovered request missing or changed.");
        VerifyRetainedStages(state.StageRoots?.GetValueOrDefault(intent.Project) ?? [], token);
        token.ThrowIfCancellationRequested();
    }

    private static bool ValidOutput(OutputPin pin) =>
        pin is { Length: > 0, Path: { Length: > 0 } } && IsSha256(pin.Sha256) &&
        Path.IsPathFullyQualified(pin.Path) && Path.GetFullPath(pin.Path) == pin.Path;

    private static FileStream? OpenMatchingOutput(OutputPin pin, CancellationToken token = default)
    {
        FileStream? stream = null;
        try
        {
            for (DirectoryInfo? parent = new(Path.GetDirectoryName(pin.Path)!); parent is not null; parent = parent.Parent)
                if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            if (new FileInfo(pin.Path).LinkTarget is not null ||
                File.GetAttributes(pin.Path).HasFlag(FileAttributes.ReparsePoint)) return null;
            stream = GeneratedOutputCapture.OpenPinnedRead(pin.Path);
            if (stream.Length != pin.Length ||
                Convert.ToHexStringLower(SHA256.HashDataAsync(stream, token).GetAwaiter().GetResult()) != pin.Sha256)
                return null;
            FileStream retained = stream;
            stream = null;
            return retained;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        finally { stream?.Dispose(); }
    }

    internal HashSet<Guid> ActiveLeases()
    {
        using AuthorityLock gate = Lock();
        return Load().Active.Values.Select(lease => lease.Id).ToHashSet();
    }

    internal HashSet<Guid> Collect(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using AuthorityLock gate = Lock();
        State state = Load(token: token, requireResolvedPreparation: true);
        // Admission reads only the selected page. Collection also scrubs cold pages.
        var segments = state.RunSegments ?? [];
        for (int i = 0; i < segments.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!ReadSegmentIndex(segments[i], token).SequenceEqual(state.RunPages![i]))
                throw new InvalidDataException("Run archive page index does not match its segment.");
        }
        HashSet<string> liveStages = MarkStages(OwnedRoots(state), token);
        // Validate candidates before removing any pin. A digest-shaped name
        // alone is not sufficient permission to delete a file.
        (string Digest, long Length)[] files = StageFiles(token).Take(MaxStageObjects + 1).ToArray();
        if (files.Length > MaxStageObjects || files.Sum(f => f.Length) > budget)
            throw new InvalidDataException("Stage inventory exceeds workspace limits.");
        Stack<string> retire = new Stack<string>();
        _ = WalkStages(files.Select(file => file.Digest),
            digest => liveStages.Contains(digest) ? [] : ReadStageEdges(LoadStageBytes(digest, token), null, token),
            token, out _, digest => { if (!liveStages.Contains(digest)) retire.Push(digest); });
        HashSet<string> pinned = state.Active.Values.Select(l => l.Capture).ToHashSet(StringComparer.Ordinal);
        if (state.ProjectCaptures is { } pins) pinned.UnionWith(pins.Values);
        if (state.LocalPublications is { } local)
        {
            foreach (var entry in local.Values)
            {
                pinned.Add(entry.CaptureSha256);
                if (entry.ScalarCheckpointCaptureSha256 is { } checkpoint) pinned.Add(checkpoint);
            }
        }
        string[] unpinned = state.Blobs.Keys.Where(id => !pinned.Contains(id)).ToArray();
        Stack<FileStream> protectedFiles = new Stack<FileStream>();
        try
        {
            foreach (string id in pinned) protectedFiles.Push(OpenVerifiedBlob(state.Blobs[id], token));
            foreach (string id in unpinned) state.Blobs.Remove(id);
            token.ThrowIfCancellationRequested();
            // A sweep with no ledger changes must preserve live admission revisions.
            if (unpinned.Length > 0) Commit(state, token.ThrowIfCancellationRequested, token);
        }
        finally
        {
            while (protectedFiles.TryPop(out FileStream? file)) file.Dispose();
        }
        // Verify the exact authority head under the lock before unlinking, including
        // a sweep that only removes files left by an earlier confirmed commit.
        RemoveOrphans(state, afterCommit: unpinned.Length > 0, token);
        if (retire.Count > 0) ConfirmCollectionHead(afterCommit: unpinned.Length > 0, token);
        // Delete dependents first. An interrupted sweep leaves complete closures.
        foreach (var digest in retire)
        {
            token.ThrowIfCancellationRequested();
            File.Delete(Local(digest + ".stage"));
            if (checkpointEdges.Remove(digest)) checkpointOrder.Remove(digest);
        }
        return state.Active.Values.Select(lease => lease.Id).ToHashSet();
    }

    private void ConfirmCollectionHead(bool afterCommit, CancellationToken token)
    {
        byte[] expected = trustedHead ?? throw new InvalidDataException("Missing committed collection head.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        _ = Read(Ledger, MaxLedger, token, hash);
        if (!CryptographicOperations.FixedTimeEquals(expected, hash.GetHashAndReset()) ||
            !CryptographicOperations.FixedTimeEquals(expected, ReadHead(anchor)) ||
            (afterCommit || remote is not null) && HeadExists(Local(Prepared)))
            throw new InvalidDataException("Workspace changed before collection. Reclamation deferred.");
        if (remote is not null &&
            (remoteHead is not { } committed || committed.Digest != Convert.ToHexStringLower(expected) ||
             ReadRecoveryFloor() != committed || remote.Read(token) != committed))
            throw new InvalidDataException("Authority changed before collection. Reclamation deferred.");
    }

    // Core's manifest limit is 64 MiB before the workspace base64 envelope.
    private const int MaxStagePayload = 64 * 1024 * 1024;
    internal const int MaxStageBytes = ((MaxStagePayload + 2) / 3) * 4 + 256 * 67 + 128;
    private const int MaxStageObjects = 4096;

    // Payload is standard padded base64. Each digest is 64 lowercase hex
    // characters plus quotes, with commas only between elements.
    private static int StageLength(int length, int dependencies) =>
        checked("{\"Payload\":\"\",\"Dependencies\":[]}"u8.Length + ((length + 2) / 3) * 4 +
            (dependencies == 0 ? 0 : dependencies * 67 - 1));

    private static bool IsSha256(string? digest) =>
        digest is { Length: 64 } && digest.All(char.IsAsciiHexDigitLower);

    private IEnumerable<(string Digest, long Length)> StageFiles(CancellationToken token)
    {
        foreach (string file in Directory.EnumerateFiles(root, "*.stage", SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested();
            string digest = Path.GetFileNameWithoutExtension(file);
            if (!IsSha256(digest) || Path.GetFileName(file) != digest + ".stage")
                throw new InvalidDataException("Noncanonical stage file in the private workspace.");
            yield return (digest, new FileInfo(Local(digest + ".stage")).Length);
        }
    }

    // Core CommitRetained places every stage address directly in the checkpoint
    // envelope. Cache only those immutable edges, never payloads or ownership.
    private readonly LinkedList<string> checkpointOrder = new();
    private readonly Dictionary<string, string[]> checkpointEdges = new(StringComparer.Ordinal);

    private void RememberCheckpoint(string digest, string[] edges)
    {
        if (checkpointEdges.ContainsKey(digest)) return;
        if (checkpointEdges.Count >= 256)
        {
            // Dictionary slots can be reused immediately after removal. Evict in
            // insertion order so a cold scan cannot keep evicting its newest row.
            checkpointEdges.Remove(checkpointOrder.First!.Value);
            checkpointOrder.RemoveFirst();
        }
        checkpointOrder.AddLast(digest);
        checkpointEdges.Add(digest, edges);
    }

    // Reuse edges already authenticated during reopen, retain or reacquisition.
    // The ledger still determines membership and selected closures are re-read.
    private void VerifyRetainedStages(CoreHlsCompilerStageRootV1[] roots, CancellationToken token)
    {
        Dictionary<string, CoreHlsCompilerStageRootV1> checkpoints = roots.Where(r => r.WorkspaceOwned && r.Stage == "checkpoint")
            .ToDictionary(r => r.ArtifactSha256, StringComparer.Ordinal);
        _ = MarkStages(roots.Where(r => r.WorkspaceOwned).Select(r => r.ArtifactSha256), token,
            checkpoints: checkpoints);
    }

    internal CoreHlsCheckpointSelectionV1 FindCompilerCheckpoints(CoreHlsProjectRetentionV1 expected,
        IReadOnlyList<string> required, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(required);
        token.ThrowIfCancellationRequested();
        var pins = required.Take(257).ToArray();
        if (pins.Length > 256 || pins.Length != required.Count || pins.Any(pin => !IsSha256(pin)) ||
            pins.Distinct(StringComparer.Ordinal).Count() != pins.Length)
            throw new InvalidDataException("Invalid or duplicate required stage addresses.");
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        if (Project(state, expected.ProjectId) != expected)
            throw new InvalidDataException("Project changed before checkpoint discovery.");
        CoreHlsCompilerStageRootV1[] roots = (state.StageRoots?.GetValueOrDefault(expected.ProjectId) ?? [])
            .Where(r => r.WorkspaceOwned && r.Stage == "checkpoint").ToArray();
        List<CoreHlsCompilerStageRootV1> candidates = new List<CoreHlsCompilerStageRootV1>(roots.Length);
        bool IncludesRequired(string[] edges)
        {
            if (pins.Length > edges.Length) return false;
            if (pins.Length == 0) return true;
            if (pins.Length <= 4) return pins.All(pin => Array.IndexOf(edges, pin) >= 0);
            HashSet<string> addresses = new HashSet<string>(edges, StringComparer.Ordinal);
            return pins.All(addresses.Contains);
        }
        Dictionary<string, string[]> fresh = new Dictionary<string, string[]>(StringComparer.Ordinal);
        int hits = 0, reads = 0, shared = 0, reused = 0;
        long bytes = 0;
        string[] Edges(string digest)
        {
            if (fresh.TryGetValue(digest, out var known)) return known;
            token.ThrowIfCancellationRequested();
            if (fresh.Count >= MaxStageObjects) throw new InvalidDataException("Stage discovery exceeds capacity.");
            var envelope = LoadStageBytes(digest, token);
            bytes = checked(bytes + envelope.Length);
            if (bytes > budget) throw new InvalidDataException("Stage discovery exceeds byte budget.");
            reads++;
            // LoadStageBytes just revalidated the address over the entire
            // envelope. Only the already decoded immutable edges may be reused.
            if (checkpointEdges.TryGetValue(digest, out var decoded))
            {
                reused++;
                return fresh[digest] = decoded;
            }
            return fresh[digest] = ReadStageEdges(envelope, null, token);
        }
        foreach (CoreHlsCompilerStageRootV1? root in roots)
        {
            token.ThrowIfCancellationRequested();
            if (checkpointEdges.TryGetValue(root.ArtifactSha256, out var edges)) hits++;
            else edges = Edges(root.ArtifactSha256);
            if (IncludesRequired(edges))
                candidates.Add(root);
        }
        candidates.Sort(static (left, right) => string.CompareOrdinal(left.StageKeySha256, right.StageKeySha256));
        CoreHlsCompilerStageRootV1[] matches = candidates.ToArray();
        // A cached edge is only a hint. Re-read every selected envelope and its
        // closure by address under the same ledger lock, once per shared node.
        _ = WalkStages(matches.Select(root => root.ArtifactSha256), Edges, token, out shared);
        foreach (CoreHlsCompilerStageRootV1 root in matches)
        {
            CheckAncestorOrder(fresh[root.ArtifactSha256], address => fresh[address]);
            if (checkpointEdges.ContainsKey(root.ArtifactSha256) && !IncludesRequired(fresh[root.ArtifactSha256]))
                throw new InvalidDataException("Checkpoint index disagrees with its addressed dependencies.");
        }
        foreach (CoreHlsCompilerStageRootV1? root in roots)
        {
            if (fresh.TryGetValue(root.ArtifactSha256, out var edges))
                RememberCheckpoint(root.ArtifactSha256, edges);
        }
        token.ThrowIfCancellationRequested();
        return new(Array.AsReadOnly(matches), roots.Length, hits, reads, bytes, shared)
            { ReusedEdgeDecodes = reused };
    }

    private static IEnumerable<string> OwnedRoots(State state) =>
        state.StageRoots?.Values.SelectMany(roots => roots)
            .Where(root => root.WorkspaceOwned).Select(root => root.ArtifactSha256) ?? [];

    internal static void ValidateStage(CoreHlsCompilerStageArtifactV1? artifact)
    {
        if (artifact?.Payload is not { Length: <= MaxStagePayload } ||
            artifact.Dependencies is not { Length: <= 256 } ||
            artifact.Dependencies.Any(dependency => !IsSha256(dependency)) ||
            artifact.Dependencies.Distinct(StringComparer.Ordinal).Count() != artifact.Dependencies.Length)
            throw new InvalidDataException("Invalid stage artifact or dependency edges.");
    }

    internal bool WithRetainedCheckpoint(CoreHlsProjectRetentionV1 expected, string manifest,
        Action<byte[]> use, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        if (Project(state, expected.ProjectId) != expected)
            throw new InvalidDataException("Project or compiler graph changed.");
        CoreHlsCompilerStageRootV1? root = state.StageRoots?.GetValueOrDefault(expected.ProjectId)?.SingleOrDefault(item =>
            item.WorkspaceOwned && item.Stage == "checkpoint" && item.StageKeySha256 == manifest);
        if (root is null) return false;
        List<string> order = new List<string>();
        CoreHlsCompilerStageArtifactV1? checkpoint = null;
        _ = MarkStages([root.ArtifactSha256], token, select: root.ArtifactSha256,
            found: artifact => checkpoint = artifact, completed: order.Add);
        if (checkpoint is null) throw new InvalidDataException("Missing retained checkpoint.");
        CheckCheckpointOrder(checkpoint.Dependencies, order);
        var payload = checkpoint.Payload;
        CheckCheckpointAddress(root, payload, token);
        token.ThrowIfCancellationRequested();
        use(payload);
        return true;
    }

    internal CoreHlsCompilerStageArtifactV1 ReadStageArtifact(string digest,
        CoreHlsProjectRetentionV1? expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using AuthorityLock gate = Lock();
        State state = Load(token: token);
        if (expected is null) return ReadReachableStage(OwnedRoots(state), digest, token);
        if (Project(state, expected.ProjectId) != expected)
            throw new InvalidDataException("Project or compiler graph changed before stage read.");
        CoreHlsCompilerStageRootV1[] roots = state.StageRoots?.GetValueOrDefault(expected.ProjectId) ?? [];
        return ReadReachableStage(roots.Where(r => r.WorkspaceOwned).Select(r => r.ArtifactSha256), digest, token);
    }

    private CoreHlsCompilerStageArtifactV1 ReadReachableStage(IEnumerable<string> roots, string digest,
        CancellationToken token)
    {
        if (!IsSha256(digest)) throw new InvalidDataException("Invalid stage digest.");
        CoreHlsCompilerStageArtifactV1? selected = null;
        _ = MarkStages(roots, token, select: digest, found: artifact => selected = artifact);
        return selected ?? throw new InvalidDataException("Stage artifact is outside the retained workspace graph.");
    }

    // Core CommitRetained writes every stage address exactly once, parents first.
    // A DFS over that list must complete in the same order, followed by the envelope.
    private static void CheckCheckpointOrder(string[] addresses, List<string> completed)
    {
        if (addresses.Length == 0 || completed.Count != addresses.Length + 1 ||
            !addresses.SequenceEqual(completed.Take(addresses.Length), StringComparer.Ordinal))
            throw new InvalidDataException("Checkpoint must list its complete stage graph in dependency order.");
    }

    private static void CheckAncestorOrder(string[] addresses, Func<string, string[]> edges)
    {
        HashSet<string> prior = new HashSet<string>(StringComparer.Ordinal);
        if (addresses.Length == 0) throw new InvalidDataException("Empty checkpoint graph.");
        foreach (string address in addresses)
            if (!edges(address).All(prior.Contains) || !prior.Add(address))
                throw new InvalidDataException("Missing, repeated or out-of-order checkpoint ancestor.");
    }

    private static void CheckCheckpointAddress(CoreHlsCompilerStageRootV1 root, byte[] payload, CancellationToken token)
    {
        if (root.Stage != "checkpoint") return;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int chunk = 256 * 1024;
        for (int offset = 0; offset < payload.Length; offset += chunk)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(payload, offset, Math.Min(chunk, payload.Length - offset));
        }
        token.ThrowIfCancellationRequested();
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != root.StageKeySha256)
            throw new InvalidDataException("Checkpoint payload does not match its manifest address.");
    }

    private byte[] LoadStageBytes(string digest, CancellationToken token)
    {
        if (!IsSha256(digest)) throw new InvalidDataException("Invalid stage digest.");
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] bytes = Read(digest + ".stage", (int)Math.Min(budget, MaxStageBytes), token, hash);
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != digest)
            throw new InvalidDataException("Stage artifact digest mismatch.");
        return bytes;
    }

    // Read the existing JsonSerializer envelope in writer order. GC and discovery
    // validate the entire addressed envelope but need only its dependency edges.
    private static string[] ReadStageEdges(byte[] bytes, Action<CoreHlsCompilerStageArtifactV1>? selected, CancellationToken token)
    {
        try
        {
            Utf8JsonReader reader = new Utf8JsonReader(bytes);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject ||
                !reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("Payload"u8) ||
                !reader.Read() || reader.TokenType != JsonTokenType.String || reader.ValueIsEscaped ||
                !System.Buffers.Text.Base64.IsValid(reader.ValueSpan, out int length) || length > MaxStagePayload)
                throw new InvalidDataException("Invalid stage payload.");
            token.ThrowIfCancellationRequested();
            if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("Dependencies"u8) ||
                !reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                throw new InvalidDataException("Missing stage dependencies.");
            List<string> edges = new List<string>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (edges.Count >= 256 || reader.TokenType != JsonTokenType.String ||
                    reader.ValueSpan.Length != 64 || reader.GetString() is not string edge || !IsSha256(edge))
                    throw new InvalidDataException("Invalid stage dependency.");
                if (edges.Contains(edge)) throw new InvalidDataException("Duplicate stage dependency.");
                edges.Add(edge);
            }
            if (reader.TokenType != JsonTokenType.EndArray || !reader.Read() ||
                reader.TokenType != JsonTokenType.EndObject || reader.Read())
                throw new InvalidDataException("Invalid stage envelope.");
            var dependencies = edges.ToArray();
            // Each validated lowercase digest occupies exactly 66 quoted bytes.
            // The minimum JSON length rules out whitespace and escaped characters.
            ReadOnlySpan<byte> prefix = "{\"Payload\":\""u8;
            ReadOnlySpan<byte> middle = "\",\"Dependencies\":"u8;
            int encodedLength = checked(((length + 2) / 3) * 4);
            int separator = prefix.Length + encodedLength;
            if (!bytes.AsSpan().StartsWith(prefix) || bytes.Length != StageLength(length, dependencies.Length) ||
                !bytes.AsSpan(separator).StartsWith(middle) || bytes[^1] != (byte)'}')
                throw new InvalidDataException("Noncanonical stage envelope.");
            if (length % 3 != 0)
            {
                const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
                int last = separator - (length % 3 == 1 ? 3 : 2);
                int mask = length % 3 == 1 ? 15 : 3;
                if ((alphabet.IndexOf((char)bytes[last]) & mask) != 0)
                    throw new InvalidDataException("Noncanonical stage payload padding.");
            }
            // Allocate only after validating the complete canonical envelope.
            // Decode whole base64 quartets so cancellation can release the authority lock.
            if (selected is not null)
            {
                token.ThrowIfCancellationRequested();
                byte[] payload = new byte[length];
                int written = 0;
                for (int offset = prefix.Length; offset < separator;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(256 * 1024, separator - offset);
                    var status = System.Buffers.Text.Base64.DecodeFromUtf8(bytes.AsSpan(offset, count),
                        payload.AsSpan(written), out int consumed, out int decoded);
                    if (status != System.Buffers.OperationStatus.Done || consumed != count)
                        throw new InvalidDataException("Invalid checkpoint payload encoding.");
                    written += decoded;
                    offset += consumed;
                }
                if (written != length) throw new InvalidDataException("Invalid checkpoint payload length.");
                token.ThrowIfCancellationRequested();
                selected(new(payload, dependencies));
            }
            return dependencies;
        }
        catch (JsonException ex) { throw new InvalidDataException("Malformed stage envelope.", ex); }
    }

    private HashSet<string> MarkStages(IEnumerable<string> roots, CancellationToken token,
        IReadOnlyDictionary<string, byte[]>? pending = null, string? select = null,
        Action<CoreHlsCompilerStageArtifactV1>? found = null, Action<string>? completed = null,
        Dictionary<string, CoreHlsCompilerStageRootV1>? checkpoints = null, Func<string, bool>? canReuse = null)
    {
        long remaining = budget;
        Dictionary<string, string[]>? inventory = checkpoints is { Count: > 0 } ? new Dictionary<string, string[]>(StringComparer.Ordinal) : null;
        HashSet<string> live = WalkStages(roots, digest =>
        {
            byte[] envelope;
            if (pending is not null && pending.TryGetValue(digest, out var bytes)) envelope = bytes;
            else
            {
                if (canReuse is not null && !canReuse(digest))
                    throw new InvalidDataException("Stage is neither supplied nor retained by this project: " + digest);
                envelope = LoadStageBytes(digest, token);
            }
            if (envelope.Length > remaining) throw new InvalidDataException("Stage closure exceeds workspace budget.");
            remaining -= envelope.Length;
            token.ThrowIfCancellationRequested();
            Action<CoreHlsCompilerStageArtifactV1>? inspect = digest == select ? found : null;
            if (checkpoints is not null && checkpoints.TryGetValue(digest, out CoreHlsCompilerStageRootV1? checkpoint))
                inspect += artifact => CheckCheckpointAddress(checkpoint, artifact.Payload, token);
            var edges = ReadStageEdges(envelope, inspect, token);
            inventory?.Add(digest, edges);
            return edges;
        }, token, out _, completed);
        if (inventory is not null)
        {
            foreach (string digest in checkpoints!.Keys)
            {
                token.ThrowIfCancellationRequested();
                var edges = inventory[digest];
                CheckAncestorOrder(edges, parent => inventory[parent]);
                if (checkpointEdges.TryGetValue(digest, out var cached) &&
                    !cached.SequenceEqual(edges, StringComparer.Ordinal))
                    throw new InvalidDataException("Checkpoint edge index differs from the retained envelope.");
                RememberCheckpoint(digest, edges);
            }
        }
        return live;
    }

    // One frame per active node. A back edge is corruption, while a completed
    // dependency can be shared by any number of projects and physical variants.
    private static HashSet<string> WalkStages(IEnumerable<string> roots, Func<string, string[]> read,
        CancellationToken token, out int shared, Action<string>? completed = null)
    {
        shared = 0;
        HashSet<string> live = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> active = new HashSet<string>(StringComparer.Ordinal);
        Stack<(string Digest, string[] Edges, int Next)> stack = new Stack<(string Digest, string[] Edges, int Next)>();
        void Enter(string digest)
        {
            if (live.Count >= MaxStageObjects) throw new InvalidDataException("Stage graph exceeds workspace capacity.");
            live.Add(digest);
            active.Add(digest);
            stack.Push((digest, read(digest), 0));
        }
        foreach (string root in roots)
        {
            token.ThrowIfCancellationRequested();
            if (live.Contains(root)) { shared++; continue; }
            Enter(root);
            while (stack.TryPop(out (string Digest, string[] Edges, int Next) frame))
            {
                token.ThrowIfCancellationRequested();
                if (frame.Next == frame.Edges.Length)
                {
                    active.Remove(frame.Digest);
                    completed?.Invoke(frame.Digest);
                    continue;
                }
                string dependency = frame.Edges[frame.Next];
                stack.Push((frame.Digest, frame.Edges, frame.Next + 1));
                if (active.Contains(dependency)) throw new InvalidDataException("Stage graph contains a cycle.");
                if (live.Contains(dependency)) { shared++; continue; }
                Enter(dependency);
            }
        }
        token.ThrowIfCancellationRequested();
        return live;
    }

    private void WriteStageGraph(CoreHlsCompilerStageRootV1 root,
        IReadOnlyList<CoreHlsCompilerStageArtifactV1> artifacts, CancellationToken token, bool verifyOnly = false,
        CoreHlsCompilerStageRootV1[]? retained = null)
    {
        if (artifacts.Count > MaxStageObjects) throw new InvalidDataException("Stage batch exceeds workspace capacity.");
        Dictionary<string, byte[]> pending = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long remaining = budget;
        int supplied = 0;
        foreach (CoreHlsCompilerStageArtifactV1 artifact in artifacts)
        {
            token.ThrowIfCancellationRequested();
            if (++supplied > MaxStageObjects) throw new InvalidDataException("Stage batch exceeds workspace capacity.");
            ValidateStage(artifact);
            int length = StageLength(artifact.Payload.Length, artifact.Dependencies.Length);
            if (length > MaxStageBytes || length > remaining)
                throw new InvalidDataException("Stage batch exceeds the byte budget.");
            remaining -= length;
            (byte[]? bytes, string? digest) = CoreCSharpHlsRequestV2.EncodeStage(artifact, length, token, digestOnly: verifyOnly);
            if (!pending.TryAdd(digest, bytes))
                throw new InvalidDataException("Duplicate artifact in the stage batch.");
        }

        // Idempotent publication must validate both the retained closure and the supplied batch.
        if (supplied != artifacts.Count) throw new InvalidDataException("Stage batch count changed during publication.");
        List<string> dependencyOrder = new List<string>();
        string[]? checkpointAddresses = null;
        // A digest is an address, not permission to promote an orphan or another
        // project's private stage. Complete batches need no prior ledger traversal.
        HashSet<string>? owned = null;
        bool CanReuse(string digest)
        {
            owned ??= MarkStages((retained ?? []).Where(r => r.WorkspaceOwned)
                .Select(r => r.ArtifactSha256), token);
            return owned.Contains(digest);
        }
        HashSet<string> closure = MarkStages([root.ArtifactSha256], token, verifyOnly ? null : pending,
            root.ArtifactSha256, artifact =>
            {
                CheckCheckpointAddress(root, artifact.Payload, token);
                if (root.Stage == "checkpoint") checkpointAddresses = artifact.Dependencies;

            }, dependencyOrder.Add, canReuse: verifyOnly ? null : CanReuse);
        if (checkpointAddresses is not null)
        {
            CheckCheckpointOrder(checkpointAddresses, dependencyOrder);
            RememberCheckpoint(root.ArtifactSha256, checkpointAddresses);
        }
        if (pending.Keys.Any(digest => !closure.Contains(digest)))
            throw new InvalidDataException("Stage batch contains an unreachable artifact.");

        if (verifyOnly)
        {
            token.ThrowIfCancellationRequested();
            return;
        }
        Dictionary<string, long> files = StageFiles(token).Take(MaxStageObjects + 1).ToDictionary(file => file.Digest, file => file.Length, StringComparer.Ordinal);
        // Persist dependencies before their users even for an unordered input batch.
        KeyValuePair<string, byte[]>[] missing = dependencyOrder.Where(id => pending.ContainsKey(id) && !files.ContainsKey(id))
            .Select(id => new KeyValuePair<string, byte[]>(id, pending[id])).ToArray();
        foreach (string digest in pending.Keys.Where(files.ContainsKey))
        {
            token.ThrowIfCancellationRequested();
            using FileStream stream = GeneratedOutputCapture.OpenPinnedRead(Local(digest + ".stage"));
            if (stream.Length != pending[digest].Length ||
                Convert.ToHexStringLower(SHA256.HashDataAsync(stream, token).GetAwaiter().GetResult()) != digest)
                throw new InvalidDataException("Existing stage content differs from the published batch.");
        }
        if (files.Count + missing.Length > MaxStageObjects ||
            files.Values.Sum() + missing.Sum(pair => (long)pair.Value.Length) > budget)
            throw new InvalidOperationException("Stage store quota exhausted. Collect unretained artifacts before retrying.");
        foreach (KeyValuePair<string, byte[]> pair in missing)
        {
            token.ThrowIfCancellationRequested();
            File.Delete(Local("pending.v1"));
            Write(pair.Key + ".stage", pair.Value, false, token);
        }
        token.ThrowIfCancellationRequested();
    }

    // Only committed ledger entries count as retained. Crash before a ledger swap
    // can leave an unreferenced content file or the private temporary file.
    private void RemoveOrphans(State state, bool afterCommit, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        List<string> candidates = [];
        if (HeadExists(Local("pending.v1"))) candidates.Add("pending.v1");
        HashSet<string> segments = (state.RunSegments ?? []).ToHashSet(StringComparer.Ordinal);
        // Lease capacity is independent of persistent project pins. GC can
        // commit a full 4096-blob sweep and crash before deleting its first
        // file. Allow that inventory plus a pending blob and run segment.
        int remaining = 4096 + MaxRunSegments + 2;
        foreach (string path in Directory.EnumerateFiles(root, "*.run-keys", SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested();
            if (--remaining < 0) throw new InvalidDataException("Workspace orphan inventory exceeds capacity.");
            string digest = Path.GetFileNameWithoutExtension(path);
            if (IsSha256(digest) && !segments.Contains(digest))
                candidates.Add(digest + ".run-keys");
        }
        foreach (string path in Directory.EnumerateFiles(root, "*.capture", SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested();
            if (--remaining < 0) throw new InvalidDataException("Workspace orphan inventory exceeds capacity.");
            string id = Path.GetFileNameWithoutExtension(path);
            if (IsSha256(id) && !state.Blobs.ContainsKey(id))
                candidates.Add(id + ".capture");
        }
        // Collection may also retire stages after this method. Acquire needs
        // no additional authority round trip when nothing will be removed.
        if (!afterCommit && candidates.Count == 0) return;
        foreach (string name in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!HeadExists(Local(name))) throw new InvalidDataException("Orphan inventory changed.");
        }
        ConfirmCollectionHead(afterCommit, token);
        foreach (string name in candidates)
        {
            token.ThrowIfCancellationRequested();
            File.Delete(Local(name));
        }
    }

    public void Dispose()
    {
        remote?.Dispose();
        CryptographicOperations.ZeroMemory(key);
    }
}
