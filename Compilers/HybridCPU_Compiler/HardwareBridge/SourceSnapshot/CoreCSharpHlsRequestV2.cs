using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

/// <summary>One caller-supplied byte file for Core's ExplicitFilesOnly request.</summary>
public sealed record CoreHlsFileV1(string Path, ReadOnlyMemory<byte> Bytes)
{
    // Only the adapter owns these decoded arrays. Never cache caller-owned memory.
    internal (ReadOnlyMemory<byte> Owned, string Sha256, string Base64)? Verified { get; init; }
}
public sealed record CoreHlsRootV1(string MetadataType, string Member,
    IReadOnlyList<string> ParameterTypes, string ReturnType, int GenericArity = 0);
public sealed record CoreHlsIntentV1(string ModuleName, string SemanticId, int ResultWidth,
    string Signedness, string Overflow = "wrap", int LatencyCycles = 0, int InitiationInterval = 1);
public sealed record CoreHlsTargetV1(string Name, string Family, string Backend = "circt");
public sealed record CoreHlsToolchainV1(string SdkVersion, string LanguageVersion,
    string RoslynVersion, string BackendId = "circt", string? CirctExecutablePath = null,
    string? CirctExecutableSha256 = null);
public sealed record CoreHlsSourceIdentityV1(string Repository, string Commit);
public sealed record CoreHlsCompanionPayloadV1(string Sha256, string Base64);
public sealed record CoreHlsProjectNodeInputV1(string ProjectId, string SourceRoot, string AssemblyName,
    string ProjectSha256, string TargetFramework, string Configuration, string CompileItemMode,
    IReadOnlyList<CoreHlsFileV1> Sources, IReadOnlyList<CoreHlsFileV1> MetadataReferences,
    IReadOnlyList<string> Defines, IReadOnlyList<CoreHlsProjectNodeInputV1> ProjectReferences,
    CoreHlsGeneratorInputsInputV1? GeneratorInputs = null,
    IReadOnlyList<CoreHlsGeneratedSourceInputV1>? GeneratedSources = null,
    CoreHlsGeneratorObservationInputV1? GeneratorObservation = null,
    CoreHlsGeneratorAttestationInputV1? GeneratorAttestation = null,
    string? NullableMode = null, string? ImplicitUsingsMode = null,
    string? LanguageVersion = null, string? OutputType = null,
    IReadOnlyList<string>? GlobalPropertiesToRemove = null,
    CoreHlsFrameworkReferenceProfileInputV1? FrameworkReferenceProfile = null,
    IReadOnlyList<CoreHlsProjectGlobalPropertyInputV1>? GlobalPropertiesToAdd = null);
public sealed record CoreHlsProjectGlobalPropertyInputV1(string Name, string Value);
public sealed record CoreHlsFrameworkReferenceProfileInputV1(string Schema, string FrameworkIdentifier,
    string PackageId, string PackageVersion, string PackageArchiveSha256, string PackageArchiveSha512,
    string PackageContentHash, string AssetsSha256, string TargetsSha256,
    string ReferenceClosureSha256, int ReferenceCount, long ReferenceBytes);
public sealed record CoreHlsGeneratorInputsInputV1(IReadOnlyList<CoreHlsFileV1> Analyzers,
    IReadOnlyList<CoreHlsFileV1> AdditionalFiles, IReadOnlyList<CoreHlsFileV1> AnalyzerConfigs,
    IReadOnlyList<CoreHlsFileV1> EmbeddedFiles, IReadOnlyList<CoreHlsFileV1>? AnalyzerDependencies = null,
    CoreHlsNuGetBuildEffectProfileInputV1? NuGetBuildEffects = null);
public sealed record CoreHlsNuGetBuildAssetPinInputV1(string PackageId, string PackageVersion,
    string ArchiveSha256, string ArchiveSha512, string PropsSha256, string TargetsSha256);
public sealed record CoreHlsNuGetBuildPropertyInputV1(string Name, string Value);
public sealed record CoreHlsNuGetBuildEffectProfileInputV1(string Schema, string ProfileId,
    IReadOnlyList<CoreHlsNuGetBuildAssetPinInputV1> Packages,
    IReadOnlyList<CoreHlsNuGetBuildPropertyInputV1> RuleVersionProperties,
    string TreatWarningsAsErrors, string SkipGlobalAnalyzerConfigForPackage,
    string SkipAddAllResxFilesAsAdditionalFiles, int EmbeddedResourceCount,
    string Status, IReadOnlyList<string> AddedAnalyzerConfigPaths,
    IReadOnlyList<string> AddedAdditionalFilePaths);
public sealed record CoreHlsGeneratedSourceInputV1(string Path, string HintName,
    string GeneratorTypeIdentity, string AnalyzerPath, string AnalyzerSha256, string Sha256,
    string InputSnapshotSha256, string SandboxRequestSha256, string Evidence, string Execution);
public sealed record CoreHlsGeneratorObservationInputV1(string InputSnapshotSha256,
    string SandboxRequestSha256, int GeneratedSourceCount, string Evidence, string Execution);
public sealed record CoreHlsGeneratorAttestationInputV1(string Schema, string KeyId,
    string RequestDocumentSha256, string RequestDigest, string InputSnapshotSha256,
    string ManifestSha256, string HostBudgetAttestationSha256, string IsolationReceiptSha256,
    int GeneratedSourceCount, string HostId, string KernelRelease, string IssuedUtc,
    string SignatureBase64);
public sealed record CoreHlsRequestInputV2(string AssemblyName, string SourceRoot, string PrimarySourcePath,
    IReadOnlyList<CoreHlsFileV1> Sources, IReadOnlyList<CoreHlsFileV1> MetadataReferences,
    IReadOnlyList<string> Defines, CoreHlsRootV1 Root, CoreHlsIntentV1 Intent, CoreHlsTargetV1 Target,
    CoreHlsToolchainV1 Toolchain, CoreHlsSourceIdentityV1 SourceIdentity,
    ReadOnlyMemory<byte> CanonicalCompanionJson,
    string Configuration = "ExplicitFilesOnly", string TargetFramework = "unspecified",
    string Coverage = "ExplicitFilesOnly", string? ProjectSha256 = null, string? CompileItemMode = null,
    IReadOnlyList<CoreHlsProjectNodeInputV1>? ProjectReferences = null,
    CoreHlsGeneratorInputsInputV1? GeneratorInputs = null,
    IReadOnlyList<CoreHlsGeneratedSourceInputV1>? GeneratedSources = null,
    CoreHlsGeneratorObservationInputV1? GeneratorObservation = null,
    CoreHlsGeneratorAttestationInputV1? GeneratorAttestation = null,
    string? CaptureSha256 = null, string? NullableMode = null, string? ImplicitUsingsMode = null,
    string? LanguageVersion = null, string? OutputType = null);
public sealed record CoreHlsRequestArtifactV2(string Schema, string ProfileId,
    string Configuration, object Snapshot, CoreHlsRootV1 Root, CoreHlsIntentV1 Intent,
    CoreHlsTargetV1 Target, CoreHlsToolchainV1 Toolchain, CoreHlsSourceIdentityV1 SourceIdentity,
    CoreHlsCompanionPayloadV1 Companion, string RequestSha256, string Status, string Admission,
    string? UpstreamCaptureSha256 = null, string? CapturedProjectSha256 = null);

/// <summary>
/// Serializes only explicit byte inputs. It never interprets an evaluated capture or
/// promotes its roles; callers must select and supply all semantic request fields.
/// </summary>
public static class CoreCSharpHlsRequestV2
{
    public const string Schema = "circuitweave.csharp-hls-request/v2";
    public const string SchemaWithProjectGraph = "circuitweave.csharp-hls-request/v3";
    public const string SchemaWithGeneratedSources = "circuitweave.csharp-hls-request/v4";
    public const string SchemaWithGeneratorInputs = "circuitweave.csharp-hls-request/v5";
    public const string SchemaWithAnalyzerDependencies = "circuitweave.csharp-hls-request/v6";
    public const string SchemaWithProjectNodeGeneratorInputs = "circuitweave.csharp-hls-request/v7";
    public const string SchemaWithGeneratorObservations = "circuitweave.csharp-hls-request/v8";
    public const string SchemaWithGeneratorAttestations = "circuitweave.csharp-hls-request/v9";
    public const string SchemaWithCaptureIdentity = "circuitweave.csharp-hls-request/v10";
    public const string SchemaWithCompilerProfile = "circuitweave.csharp-hls-request/v11";
    public const string SchemaWithProjectLanguageVersion = "circuitweave.csharp-hls-request/v12";
    public const string SchemaWithProjectOutputType = "circuitweave.csharp-hls-request/v13";
    public const string SchemaWithNuGetBuildEffects = "circuitweave.csharp-hls-request/v14";
    public const string SchemaWithProjectEdgeMetadata = "circuitweave.csharp-hls-request/v15";
    public const string SchemaWithFrameworkReferenceProfile = "circuitweave.csharp-hls-request/v16";
    public const string SchemaWithIncomingGlobalProperties = "circuitweave.csharp-hls-request/v17";
    public const string Profile = "hwp-scalar-v1";
    public const int MaxRequestBytes = 384 * 1024 * 1024;
    private const int MaxSources = 2048, MaxSourceBytes = 4 * 1024 * 1024;
    private const int MaxReferences = 2048, MaxReferenceBytes = 32 * 1024 * 1024;
    private const long MaxSourceTotal = 16 * 1024 * 1024, MaxReferenceTotal = 128 * 1024 * 1024;
    private const int MaxCompanionBytes = 1024 * 1024;
    internal static byte[] FreezeCompanion(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > MaxCompanionBytes)
            throw new InvalidDataException("Canonical companion bytes are required and limited to 1 MiB.");
        return bytes.ToArray();
    }
    private static readonly JsonSerializerOptions CoreWireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) Write(
        CoreHlsRequestInputV2 input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        Identity(input.AssemblyName, nameof(input.AssemblyName));
        if (string.IsNullOrWhiteSpace(input.SourceRoot) || !PortableAbsolutePath(input.SourceRoot) ||
            input.SourceRoot.Length > 4096 || input.SourceRoot.Any(char.IsControl))
            throw new InvalidDataException("Core HLS source root must be an explicit absolute path.");
        ArgumentNullException.ThrowIfNull(input.Sources);
        ArgumentNullException.ThrowIfNull(input.MetadataReferences);
        ArgumentNullException.ThrowIfNull(input.Defines);
        if (input.Sources.Count is < 1 or > MaxSources || input.MetadataReferences.Count is < 1 or > MaxReferences)
            throw new InvalidDataException("Core HLS source/reference count is outside bounds.");
        List<WireFile> sources = Files(input.Sources, MaxSources, MaxSourceBytes, MaxSourceTotal, cancellationToken, requireUtf8Source: true, requireGlobalUsings: input.ImplicitUsingsMode == "enable");
        List<WireFile> references = Files(input.MetadataReferences, MaxReferences, MaxReferenceBytes, MaxReferenceTotal, cancellationToken);
        HashSet<string> sourcePaths = input.Sources.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (input.MetadataReferences.Any(f => sourcePaths.Contains(f.Path)))
            throw new InvalidDataException("Source and metadata virtual paths must not collide across roles.");
        if (!sourcePaths.Contains(input.PrimarySourcePath) || input.Sources.Count(f =>
                string.Equals(f.Path, input.PrimarySourcePath, StringComparison.Ordinal)) != 1)
            throw new InvalidDataException("Primary source path must identify exactly one explicit source.");
        if (input.Defines.Count > 32 || input.Defines.Any(d => string.IsNullOrWhiteSpace(d) || d.Length > 256 || d.Any(char.IsControl)) ||
            !input.Defines.SequenceEqual(input.Defines.OrderBy(d => d, StringComparer.Ordinal), StringComparer.Ordinal) ||
            input.Defines.Distinct(StringComparer.Ordinal).Count() != input.Defines.Count)
            throw new InvalidDataException("Define list must be unique, ordinal-sorted and within Core's 32-symbol bound.");
        ValidateRoot(input.Root);
        if (input.Intent is null || input.Target is null)
            throw new InvalidDataException("A bounded request intent, target and Companion payload are required.");
        byte[] companion = FreezeCompanion(input.CanonicalCompanionJson);
        string profile = CoreHlsSdkProjectCaptureAdapterV1.IsPackedTransition(companion)
                ? CoreHlsSdkProjectCaptureAdapterV1.PackedTransitionProfile :
            CoreHlsSdkProjectCaptureAdapterV1.IsBoundedRamTransition(companion)
                ? CoreHlsSdkProjectCaptureAdapterV1.BoundedRamProfile : Profile;
        ValidateReboundSemanticFields(input.Root, input.Intent, input.Target, input.Toolchain,
            companion, profile);
        if (input.Toolchain is null || string.IsNullOrWhiteSpace(input.Toolchain.SdkVersion) || input.Toolchain.SdkVersion.Length > 64 ||
            input.Toolchain.LanguageVersion != "15.0" || string.IsNullOrWhiteSpace(input.Toolchain.RoslynVersion) ||
            input.Toolchain.RoslynVersion.Length > 64 || input.Toolchain.BackendId != "circt")
            throw new InvalidDataException("Toolchain is outside the current Core request contract.");
        if (input.SourceIdentity is null || string.IsNullOrWhiteSpace(input.SourceIdentity.Repository) || input.SourceIdentity.Repository.Length > 512 ||
            input.SourceIdentity.Commit is null || input.SourceIdentity.Commit.Length != 40 || input.SourceIdentity.Commit.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Full source repository and commit identity are required.");
        if (input.Configuration is not ("ExplicitFilesOnly" or "Debug" or "Release") ||
            input.TargetFramework is not ("unspecified" or "net10.0" or "net11.0") ||
            input.Configuration is "Debug" or "Release" && input.TargetFramework is not ("net10.0" or "net11.0"))
            throw new InvalidDataException("Configuration and target framework are outside Core's bounded request contract.");
        if (input.Coverage is not ("ExplicitFilesOnly" or "ProjectEvaluated") ||
            (input.TargetFramework != "unspecified" && input.ProjectSha256 is null) ||
            (input.Coverage == "ExplicitFilesOnly" && (input.ProjectSha256 is not null || input.CompileItemMode is not null)) ||
            (input.Coverage == "ProjectEvaluated" && (input.TargetFramework == "unspecified" ||
                input.ProjectSha256 is null || input.CompileItemMode is not ("ExplicitIncludes" or "SdkDefaults"))) ||
            (input.ProjectSha256 is not null && !Digest(input.ProjectSha256)))
            throw new InvalidDataException("Capture coverage, project SHA or Compile item mode is inconsistent.");
        if (input.TargetFramework != "unspecified" && input.MetadataReferences.Any(f =>
                !f.Path.StartsWith("refs/" + input.TargetFramework + "/", StringComparison.Ordinal) &&
                !f.Path.StartsWith("refs/project/", StringComparison.Ordinal) &&
                !f.Path.StartsWith("refs/packages/", StringComparison.Ordinal)))
            throw new InvalidDataException("Metadata reference paths must agree with the request target framework or project-reference role.");
        if ((input.Configuration == "Debug" && !input.Defines.Contains("DEBUG", StringComparer.Ordinal)) ||
            (input.Configuration == "Release" && !input.Defines.Contains("RELEASE", StringComparer.Ordinal)))
            throw new InvalidDataException("Snapshot defines must include the selected MSBuild configuration symbol.");
        if ((input.Toolchain.CirctExecutablePath is null) != (input.Toolchain.CirctExecutableSha256 is null) ||
            input.Toolchain.CirctExecutablePath is { } circtPath &&
                (!PortableAbsolutePath(circtPath) || circtPath.Length > 4096 || circtPath.Any(char.IsControl)) ||
            input.Toolchain.CirctExecutableSha256 is { } circtSha && !Digest(circtSha))
            throw new InvalidDataException("Optional CIRCT executable path/SHA pin is incomplete or malformed.");
        CoreHlsToolchainV1 toolchain = input.Toolchain with
        { CirctExecutableSha256 = input.Toolchain.CirctExecutableSha256?.ToLowerInvariant() };
        CoreHlsCompanionPayloadV1 companionPayload = new CoreHlsCompanionPayloadV1(
            Convert.ToHexString(SHA256.HashData(companion)).ToLowerInvariant(), Convert.ToBase64String(companion));
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<CoreHlsProjectNodeInputV1> projectReferences = input.ProjectReferences ?? [];
        if (projectReferences.Count > 0 && input.Coverage != "ProjectEvaluated")
            throw new InvalidDataException("Project-reference nodes require a project-evaluated request.");
        List<object> projectRows = [];
        int graphCount = 0;
        int graphFileCount = sources.Count + references.Count;
        long graphSourceBytes = input.Sources.Sum(file => (long)file.Bytes.Length);
        long graphMetadataBytes = input.MetadataReferences.Sum(file => (long)file.Bytes.Length);
        HashSet<string> graphIds = new(StringComparer.Ordinal);
        // An execution receipt belongs to one node even when two compilations
        // emit the same sources (including the empty manifest).
        HashSet<string> executionReceipts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> executionDocuments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (input.CaptureSha256 is not null && input.GeneratorAttestation is { } rootAttestation)
        {
            executionReceipts.Add(rootAttestation.IsolationReceiptSha256);
            executionDocuments.Add(rootAttestation.RequestDocumentSha256);
        }
        // Bound the graph before recursive schema selection, including cyclic caller-owned lists.
        int remainingNodes = 64;
        void CheckShape(IReadOnlyList<CoreHlsProjectNodeInputV1> children, int depth)
        {
            foreach (CoreHlsProjectNodeInputV1 child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (depth > 6 || --remainingNodes < 0 || child?.ProjectReferences is null)
                    throw new InvalidDataException("Invalid or excessive project-reference graph.");
                if (input.CaptureSha256 is not null && child.GeneratorAttestation is { } signed &&
                    !executionDocuments.Add(signed.RequestDocumentSha256))
                    throw new InvalidDataException("CWHLS1017: generator request document reused across project nodes.");
                CheckShape(child.ProjectReferences, depth + 1);
            }
        }
        CheckShape(projectReferences, 1);
        bool graphGeneratorInputs = HasNodeGeneratorInputs(projectReferences);
        bool hasNuGetBuildEffects = input.GeneratorInputs?.NuGetBuildEffects is not null ||
            HasNodeNuGetBuildEffects(projectReferences);
        bool graphGenerated = HasNodeGeneratedSources(projectReferences);
        bool graphObservations = HasNodeObservations(projectReferences);
        bool hasAttestations = input.GeneratorAttestation is not null || HasNodeAttestations(projectReferences);
        bool rootGenerated = input.GeneratedSources is { Count: > 0 };
        bool hasGenerated = rootGenerated || graphGenerated;
        bool hasObservations = input.GeneratorObservation is not null || graphObservations;
        bool hasProjectGraph = projectReferences.Count > 0;
        bool hasProjectEdgeMetadata = HasNodeProjectEdgeMetadata(projectReferences);
        bool hasIncomingGlobalProperties = HasNodeGlobalPropertiesToAdd(projectReferences);
        bool hasCaptureIdentity = input.CaptureSha256 is not null;
        if (hasCaptureIdentity && (!Digest(input.CaptureSha256!) || input.Coverage != "ProjectEvaluated"))
            throw new InvalidDataException("Capture identity requires a valid SHA-256 and project-evaluated request.");
        bool hasCompilerProfile = input.NullableMode is not null || input.ImplicitUsingsMode is not null || HasNodeCompilerProfile(projectReferences);
        if (hasCompilerProfile && !hasCaptureIdentity)
            throw new InvalidDataException("Compiler profile fields require a pinned project capture.");
        if (hasCompilerProfile)
        {
            ValidateCompilerProfile(input.NullableMode, input.ImplicitUsingsMode);
            ValidateNodeCompilerProfiles(projectReferences);
        }
        bool hasProjectLanguageVersion = input.LanguageVersion is not null || HasNodeLanguageVersion(projectReferences);
        if (hasProjectLanguageVersion && (!hasCaptureIdentity || !hasCompilerProfile))
            throw new InvalidDataException("Project languageVersion fields require a pinned capture identity and compiler profile.");
        if (hasProjectLanguageVersion)
        {
            ValidateProjectLanguageVersion(input.LanguageVersion);
            ValidateNodeLanguageVersions(projectReferences);
        }
        else if (HasAnyNodeLanguageVersion(projectReferences))
            throw new InvalidDataException("Project languageVersion fields require request v12.");
        bool hasProjectOutputType = input.OutputType is not null || HasNodeOutputType(projectReferences);
        if (hasProjectOutputType && (!hasCaptureIdentity || !hasCompilerProfile || !hasProjectLanguageVersion))
            throw new InvalidDataException("Project outputType fields require a pinned capture identity, compiler profile and languageVersion.");
        if (hasProjectOutputType)
        {
            ValidateOutputType(input.OutputType);
            ValidateNodeOutputTypes(projectReferences);
        }
        else if (HasAnyNodeOutputType(projectReferences))
            throw new InvalidDataException("Project outputType fields require request v13.");
        if (hasNuGetBuildEffects && (!hasCaptureIdentity || !hasCompilerProfile || !hasProjectLanguageVersion || !hasProjectOutputType))
            throw new InvalidDataException("NuGet build-effect profiles require the pinned capture, compiler, language and output-type profiles.");
        if (hasProjectEdgeMetadata && (!hasProjectGraph || !hasCaptureIdentity || !hasCompilerProfile || !hasProjectLanguageVersion || !hasProjectOutputType))
            throw new InvalidDataException("Project edge metadata requires a pinned graph with compiler, language and output profiles.");
        if (hasProjectEdgeMetadata)
            ValidateNodeProjectEdgeMetadata(projectReferences);
        if (hasIncomingGlobalProperties)
        {
            if (!hasProjectGraph || !hasCaptureIdentity || !hasCompilerProfile || !hasProjectLanguageVersion ||
                !hasProjectOutputType || !hasProjectEdgeMetadata)
                throw new InvalidDataException("Incoming ProjectReference properties require the pinned v11 capture graph and complete v15 edge/compiler profiles.");
            ValidateNodeGlobalPropertiesToAdd(projectReferences);
        }
        bool hasFrameworkReferenceProfile = HasNodeFrameworkReferenceProfile(projectReferences);
        if (hasFrameworkReferenceProfile && !hasProjectEdgeMetadata)
            throw new InvalidDataException("Framework reference profiles require explicit ProjectReference edge metadata.");
        string schema = hasIncomingGlobalProperties ? SchemaWithIncomingGlobalProperties : hasFrameworkReferenceProfile ? SchemaWithFrameworkReferenceProfile : hasProjectEdgeMetadata ? SchemaWithProjectEdgeMetadata : hasNuGetBuildEffects ? SchemaWithNuGetBuildEffects : hasProjectOutputType ? SchemaWithProjectOutputType : hasProjectLanguageVersion ? SchemaWithProjectLanguageVersion : hasCompilerProfile ? SchemaWithCompilerProfile : hasCaptureIdentity ? SchemaWithCaptureIdentity : hasAttestations ? SchemaWithGeneratorAttestations :
            hasObservations ? SchemaWithGeneratorObservations :
            hasProjectGraph && (graphGeneratorInputs || graphGenerated) ? SchemaWithProjectNodeGeneratorInputs :
            input.GeneratorInputs?.AnalyzerDependencies is { Count: > 0 } ? SchemaWithAnalyzerDependencies :
            input.GeneratorInputs is not null ? SchemaWithGeneratorInputs :
            hasGenerated ? SchemaWithGeneratedSources : hasProjectGraph ? SchemaWithProjectGraph : Schema;
        // Core treats the presence of generatedSources (even []) as generator lineage.
        // A capture pin or compiler profile alone must not invent a generator execution.
        bool generatedSchema = hasProjectLanguageVersion || hasGenerated || hasObservations || hasAttestations ||
            input.GeneratorInputs is not null || graphGeneratorInputs;
        foreach (CoreHlsProjectNodeInputV1 node in projectReferences)
            projectRows.Add(SerializeProjectNode(node, input.Configuration, input.TargetFramework, 1,
                ref graphCount, ref graphFileCount, ref graphSourceBytes, ref graphMetadataBytes, graphIds, executionReceipts, generatedSchema,
                schema is SchemaWithAnalyzerDependencies or SchemaWithProjectNodeGeneratorInputs or SchemaWithGeneratorObservations or SchemaWithGeneratorAttestations or SchemaWithCaptureIdentity or SchemaWithCompilerProfile or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties,
                schema is SchemaWithCompilerProfile or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties,
                schema is SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties,
                schema is SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties,
                schema is SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties,
                schema is SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties,
                schema is SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties,
                schema == SchemaWithIncomingGlobalProperties, hasCaptureIdentity,
                cancellationToken));
        if (profile == CoreHlsSdkProjectCaptureAdapterV1.PackedTransitionProfile)
            CoreHlsSdkProjectCaptureAdapterV1.ValidatePackedSourcePin(companion, input);
        if (profile == CoreHlsSdkProjectCaptureAdapterV1.BoundedRamProfile)
            CoreHlsSdkProjectCaptureAdapterV1.ValidateBoundedRamSourcePin(companion, input);
        if (graphCount > 64 || graphFileCount > 2048 || graphSourceBytes > MaxSourceTotal || graphMetadataBytes > MaxReferenceTotal)
            throw new InvalidDataException("Project-reference graph exceeds Core count or byte limits.");
        object snapshot = BuildSnapshot(input, sources, references, projectRows, schema, generatedSchema, cancellationToken);
        CoreHlsRequestArtifactV2 artifact = new CoreHlsRequestArtifactV2(schema, profile, input.Configuration,
            snapshot, input.Root, input.Intent, input.Target, toolchain, input.SourceIdentity, companionPayload,
            "", "CandidateOnly", "NotAdmitted");
        return WriteEnvelope(artifact, hasCaptureIdentity ? input.CaptureSha256!.ToLowerInvariant() : null,
            cancellationToken);
    }

    internal static (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact)
        WriteEnvelope(CoreHlsRequestArtifactV2 artifact, string? captureSha256, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Dictionary<string, object?> request = new()
        {
            ["schemaVersion"] = artifact.Schema, ["profileId"] = artifact.ProfileId,
            ["configuration"] = artifact.Configuration, ["snapshot"] = artifact.Snapshot,
            ["root"] = artifact.Root, ["intent"] = artifact.Intent, ["target"] = artifact.Target,
            ["toolchain"] = artifact.Toolchain, ["sourceIdentity"] = artifact.SourceIdentity,
            ["companion"] = artifact.Companion
        };
        if (captureSha256 is not null) request["captureSha256"] = captureSha256;
        if (artifact.Snapshot is JsonElement { ValueKind: JsonValueKind.Object } frozen)
        {
            // This element was cloned from the original WriteEnvelope output. Keep
            // its exact UTF-8 (including escapes) and serialize only the scalar fields.
            request["snapshot"] = null;
            byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(request, CoreWireJson);
            Utf8JsonReader reader = new Utf8JsonReader(envelope);
            while (reader.Read())
            {
                if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName ||
                    !reader.ValueTextEquals("snapshot"u8)) continue;
                if (!reader.Read() || reader.TokenType != JsonTokenType.Null) break;
                ReadOnlySpan<byte> graph = System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(frozen);
                Span<byte> prefix = envelope.AsSpan(0, checked((int)reader.TokenStartIndex));
                Span<byte> suffix = envelope.AsSpan(checked((int)reader.BytesConsumed));
                if (graph.Length > MaxRequestBytes - prefix.Length - suffix.Length)
                    throw new InvalidDataException("Rebound request exceeds the Core byte limit.");
                byte[] result = GC.AllocateUninitializedArray<byte>(prefix.Length + graph.Length + suffix.Length);
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int offset = 0;
                void Append(ReadOnlySpan<byte> value)
                {
                    while (!value.IsEmpty)
                    {
                        token.ThrowIfCancellationRequested();
                        int count = Math.Min(65536, value.Length);
                        Span<byte> block = result.AsSpan(offset, count);
                        value[..count].CopyTo(block);
                        hash.AppendData(block);
                        offset += count;
                        value = value[count..];
                    }
                }
                Append(prefix);
                Append(graph);
                Append(suffix);
                token.ThrowIfCancellationRequested();
                string digest = Convert.ToHexStringLower(hash.GetHashAndReset());
                return (result, digest, artifact with { RequestSha256 = digest });
            }
            throw new InvalidDataException("Missing compiler snapshot slot in scalar envelope.");
        }
        using RequestBuffer buffer = new RequestBuffer(token);
        JsonSerializer.Serialize(buffer, request, CoreWireJson);
        (byte[]? bytes, string? sha) = buffer.Finish();
        return (bytes, sha, artifact with { RequestSha256 = sha });
    }

    // Keep only used chunks while writing. A large snapshot need not grow a contiguous
    // MemoryStream beyond the wire budget or make a second pass for its SHA-256.
    internal static string HashJson<T>(T value, CancellationToken token, int limit = MaxRequestBytes,
        JsonSerializerOptions? options = null)
    {
        using RequestBuffer buffer = new RequestBuffer(token, limit, digestOnly: true);
        JsonSerializer.Serialize(buffer, value, options);
        return buffer.FinishDigest();
    }

    internal static (byte[] Bytes, string Digest) EncodeStage(CoreHlsCompilerStageArtifactV1 artifact,
        int limit, CancellationToken token, bool digestOnly = false)
    {
        token.ThrowIfCancellationRequested();
        using RequestBuffer buffer = new RequestBuffer(token, limit, digestOnly);
        // Same property names, order and standard base64 as the persisted v1
        // envelope. Flush between segments so the writer never buffers a whole payload.
        using (Utf8JsonWriter writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName(nameof(artifact.Payload));
            ReadOnlySpan<byte> payload = artifact.Payload;
            do
            {
                token.ThrowIfCancellationRequested();
                int length = Math.Min(48 * 1024, payload.Length);
                writer.WriteBase64StringSegment(payload[..length], length == payload.Length);
                writer.Flush();
                payload = payload[length..];
            } while (!payload.IsEmpty);
            writer.WritePropertyName(nameof(artifact.Dependencies));
            JsonSerializer.Serialize(writer, artifact.Dependencies);
            writer.WriteEndObject();
        }
        return digestOnly ? ([], buffer.FinishDigest()) : buffer.Finish();
    }

    private sealed class RequestBuffer(CancellationToken token, int limit = MaxRequestBytes, bool digestOnly = false) : Stream
    {
        private const int ChunkSize = 64 * 1024;
        private readonly List<byte[]> chunks = [];
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private int size;

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > limit - size)
                throw new InvalidDataException($"Serialized compiler input exceeds its {limit} byte limit.");
            while (!buffer.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                int offset = size % ChunkSize;
                int count = Math.Min(ChunkSize - offset, buffer.Length);
                if (!digestOnly)
                {
                    if (offset == 0) chunks.Add(GC.AllocateUninitializedArray<byte>(ChunkSize));
                    buffer[..count].CopyTo(chunks[^1].AsSpan(offset));
                }
                hash.AppendData(buffer[..count]);
                size += count;
                buffer = buffer[count..];
            }
        }

        internal string FinishDigest()
        {
            token.ThrowIfCancellationRequested();
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        internal (byte[], string) Finish()
        {
            token.ThrowIfCancellationRequested();
            if (size == 0) throw new InvalidDataException("Empty Core HLS request.");
            byte[] result = GC.AllocateUninitializedArray<byte>(size);
            int offset = 0;
            foreach (byte[] chunk in chunks)
            {
                token.ThrowIfCancellationRequested();
                int length = Math.Min(ChunkSize, size - offset);
                chunk.AsSpan(0, length).CopyTo(result.AsSpan(offset));
                offset += length;
            }
            token.ThrowIfCancellationRequested();
            return (result, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) hash.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => size;
        public override long Position { get => size; set => throw new NotSupportedException(); }
        public override void Flush() => token.ThrowIfCancellationRequested();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed record WireFile(string Path, string Sha256, string Base64);

    private static List<WireFile> Files(IReadOnlyList<CoreHlsFileV1> files, int maxCount,
        int maxFile, long maxTotal, CancellationToken token, bool requireUtf8Source = false,
        bool requireGlobalUsings = false, bool allowEmpty = false, bool sorted = false)
    {
        if (files.Count is < 1 || files.Count > maxCount) throw new InvalidDataException("File count outside bounds.");
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasGlobalUsings = false;
        List<WireFile> result = new List<WireFile>(files.Count); long total = 0;
        foreach (CoreHlsFileV1 file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file is null || !SafePath(file.Path) || !seen.Add(file.Path))
                throw new InvalidDataException("Empty, noncanonical, traversing, or colliding virtual path.");
            if (sorted && result.Count > 0 && string.CompareOrdinal(result[^1].Path, file.Path) >= 0)
                throw new InvalidDataException("Generator inputs must be ordinal-sorted within each category.");
            if ((!allowEmpty && file.Bytes.IsEmpty) || file.Bytes.Length > maxFile || (total += file.Bytes.Length) > maxTotal)
                throw new InvalidDataException("File bytes exceed per-file or aggregate request budget.");
            if (file.Verified is { } verified && verified.Owned.Equals(file.Bytes))
            {
                // DecodeFiles checked canonical Base64, SHA-256 and source encoding
                // before constructing this private row. Retain the immutable wire strings.
                if (requireGlobalUsings && file.Path.StartsWith("sdk-generated/", StringComparison.Ordinal) &&
                    file.Path.EndsWith("GlobalUsings.g.cs", StringComparison.Ordinal) &&
                    file.Bytes.Span.IndexOf("global using "u8) >= 0) hasGlobalUsings = true;
                result.Add(new WireFile(file.Path, verified.Sha256, verified.Base64));
                continue;
            }
            byte[] owned = file.Bytes.ToArray();
            if (requireUtf8Source)
            {
                if (owned.Length >= 3 && owned[0] == 0xef && owned[1] == 0xbb && owned[2] == 0xbf)
                    throw new InvalidDataException("Core HLS source inputs must be BOM-free UTF-8.");
                if (requireGlobalUsings && file.Path.StartsWith("sdk-generated/", StringComparison.Ordinal) &&
                    file.Path.EndsWith("GlobalUsings.g.cs", StringComparison.Ordinal) &&
                    owned.AsSpan().IndexOf("global using "u8) >= 0) hasGlobalUsings = true;
                try { _ = new UTF8Encoding(false, true).GetCharCount(owned); }
                catch (DecoderFallbackException error) { throw new InvalidDataException("Core HLS source input is not strict UTF-8.", error); }
            }
            result.Add(new WireFile(file.Path, Convert.ToHexStringLower(SHA256.HashData(owned)),
                Convert.ToBase64String(owned)));
        }
        if (requireGlobalUsings && !hasGlobalUsings)
            throw new InvalidDataException("ImplicitUsings=enable requires the captured SDK GlobalUsings.g.cs for this project.");
        return result;
    }

    private static object BuildSnapshot(CoreHlsRequestInputV2 input, List<WireFile> sources,
        List<WireFile> references, List<object> projectRows, string schema, bool generatedSchema, CancellationToken token)
    {
        Dictionary<string, object?> fields = new Dictionary<string, object?>
        {
            ["coverage"] = input.Coverage, ["assemblyName"] = input.AssemblyName,
            ["primarySourcePath"] = input.PrimarySourcePath, ["sources"] = sources,
            ["metadataReferences"] = references, ["defines"] = input.Defines,
            ["sourceRoot"] = input.SourceRoot, ["targetFramework"] = input.TargetFramework,
            ["projectSha256"] = input.ProjectSha256?.ToLowerInvariant(), ["compileItemMode"] = input.CompileItemMode
        };
        if (input.ProjectReferences is { Count: > 0 }) fields["projectReferences"] = projectRows;
        if (generatedSchema)
            fields["generatedSources"] = FreezeOutputs(input.GeneratedSources);
        if (input.GeneratorInputs is not null) fields["generatorInputs"] = SerializeGeneratorInputs(input.GeneratorInputs,
            schema is SchemaWithAnalyzerDependencies or SchemaWithProjectNodeGeneratorInputs or SchemaWithGeneratorObservations or SchemaWithGeneratorAttestations or SchemaWithCaptureIdentity or SchemaWithCompilerProfile or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties,
            schema is SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties, token);
        ValidateGeneratorEvidence(fields, sources, input.GeneratorObservation, input.GeneratorAttestation, input.CaptureSha256 is not null, token);
        if (input.GeneratorObservation is not null) fields["generatorObservation"] = SerializeObservation(input.GeneratorObservation);
        if (input.GeneratorAttestation is not null) fields["generatorAttestation"] = SerializeAttestation(input.GeneratorAttestation);
        if (schema is SchemaWithCompilerProfile or SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties)
        {
            fields["nullableMode"] = input.NullableMode;
            fields["implicitUsingsMode"] = input.ImplicitUsingsMode;
        }
        if (schema is SchemaWithProjectLanguageVersion or SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties)
        {
            ValidateProjectLanguageVersion(input.LanguageVersion);
            fields["languageVersion"] = input.LanguageVersion;
        }
        else if (input.LanguageVersion is not null)
            throw new InvalidDataException("Project languageVersion fields require request v12.");
        if (schema is SchemaWithProjectOutputType or SchemaWithNuGetBuildEffects or SchemaWithProjectEdgeMetadata or SchemaWithFrameworkReferenceProfile or SchemaWithIncomingGlobalProperties)
        {
            ValidateOutputType(input.OutputType);
            fields["outputType"] = input.OutputType;
        }
        else if (input.OutputType is not null)
            throw new InvalidDataException("Project outputType fields require request v13.");
        return fields;
    }

    private static Dictionary<string, object?> SerializeGeneratorInputs(CoreHlsGeneratorInputsInputV1 inputs, bool includeDependencies,
        bool includeNuGetBuildEffects, CancellationToken token)
    {
        List<WireFile> Rows(IReadOnlyList<CoreHlsFileV1> rows, string prefix, int maxCount,
            int maxFile, long maxTotal)
        {
            if (rows is null || rows.Count > maxCount || rows.Any(row =>
                    row?.Path is null || !row.Path.StartsWith(prefix + "/", StringComparison.Ordinal)))
                throw new InvalidDataException("Generator input category path or count is invalid: " + prefix);
            return rows.Count == 0 ? [] :
                Files(rows, maxCount, maxFile, maxTotal, token, allowEmpty: prefix != "analyzers", sorted: true);
        }
        Dictionary<string, object?> result = new Dictionary<string, object?>
        {
            ["analyzers"] = Rows(inputs.Analyzers, "analyzers", 256, 32 * 1024 * 1024, 64 * 1024 * 1024),
            ["additionalFiles"] = Rows(inputs.AdditionalFiles, "additional", 2048, 16 * 1024 * 1024, 16 * 1024 * 1024),
            ["analyzerConfigs"] = Rows(inputs.AnalyzerConfigs, "analyzer-configs", 256, 4 * 1024 * 1024, 4 * 1024 * 1024),
            ["embeddedFiles"] = Rows(inputs.EmbeddedFiles, "embedded", 256, 16 * 1024 * 1024, 16 * 1024 * 1024)
        };
        if (includeDependencies) result["analyzerDependencies"] = Rows(inputs.AnalyzerDependencies ?? [],
            "analyzer-dependencies", 2048, 32 * 1024 * 1024, 64 * 1024 * 1024);
        else if (inputs.AnalyzerDependencies is { Count: > 0 })
            throw new InvalidDataException("Analyzer dependencies require Core request schema v6 or later.");
        if (includeNuGetBuildEffects && inputs.NuGetBuildEffects is not null)
        {
            ValidateNuGetBuildEffectProfile(inputs.NuGetBuildEffects);
            result["nuGetBuildEffects"] = inputs.NuGetBuildEffects;
        }
        else if (inputs.NuGetBuildEffects is not null)
            throw new InvalidDataException("NuGet build-effect profile requires Core request schema v14.");
        return result;
    }

    private static CoreHlsGeneratedSourceInputV1[] FreezeOutputs(IReadOnlyList<CoreHlsGeneratedSourceInputV1>? rows)
    {
        if (rows is { Count: > MaxSources }) throw new InvalidDataException("Too many generated sources.");
        return rows?.ToArray() ?? [];
    }

    private static object SerializeObservation(CoreHlsGeneratorObservationInputV1 row) => new
    {
        row.InputSnapshotSha256, row.SandboxRequestSha256, row.GeneratedSourceCount, row.Evidence, row.Execution
    };

    // Check the exact frozen wire rows. Core verifies the signature and the reconstructed
    // compiler input snapshot against its independently configured trust pins.
    private static void ValidateGeneratorEvidence(Dictionary<string, object?> fields, List<WireFile> sources,
        CoreHlsGeneratorObservationInputV1? observation, CoreHlsGeneratorAttestationInputV1? attestation,
        bool pinnedCapture, CancellationToken token)
    {
        CoreHlsGeneratedSourceInputV1[] outputs = fields.GetValueOrDefault("generatedSources") as CoreHlsGeneratedSourceInputV1[] ?? [];
        if (observation is not null && (outputs.Length != 0 || observation.GeneratedSourceCount != 0 ||
            !Digest(observation.InputSnapshotSha256) || !Digest(observation.SandboxRequestSha256) ||
            observation.Evidence != "StructuralOnly" || observation.Execution != "NotEstablished"))
            throw new InvalidDataException("CWHLS1017: generator observation is reserved for a zero-output execution.");
        Dictionary<string, object?>? inputs = fields.GetValueOrDefault("generatorInputs") as Dictionary<string, object?>;
        List<WireFile>? analyzerRows = inputs?.GetValueOrDefault("analyzers") as List<WireFile>;
        if (pinnedCapture && (outputs.Length != 0 || observation is not null) && analyzerRows is not { Count: > 0 })
            throw new InvalidDataException("CWHLS1017: generator execution has no captured inputs on this project node.");
        if (analyzerRows is { Count: > 0 } && outputs.Length == 0 && observation is null)
            throw new InvalidDataException($"CWHLS1017: project '{fields["assemblyName"]}' requires its own generator output or zero-output observation. Run Core generator-request, execute the selected host, then attach-generated before produce.");
        if (pinnedCapture && analyzerRows is { Count: > 0 } && attestation is null)
            throw new InvalidDataException($"CWHLS1017: {fields["assemblyName"]} requires its own signed generator manifest, including for zero outputs.");
        string? snapshot = observation?.InputSnapshotSha256, request = observation?.SandboxRequestSha256;
        Dictionary<string, WireFile>? byPath = outputs.Length == 0 ? null : sources.ToDictionary(file => file.Path, StringComparer.Ordinal);
        if (outputs.Length != 0)
        {
            Dictionary<string, string>? analyzers = analyzerRows?.ToDictionary(
                file => file.Path, file => file.Sha256, StringComparer.Ordinal);
            string? previous = null;
            foreach (CoreHlsGeneratedSourceInputV1? row in outputs)
            {
                token.ThrowIfCancellationRequested();
                if (row is null || !SafePath(row.Path) || !row.Path.EndsWith(".cs", StringComparison.Ordinal) ||
                    row.HintName is not { Length: > 0 and <= 1024 } || row.HintName.Any(char.IsControl) ||
                    row.GeneratorTypeIdentity is not { Length: > 0 and <= 1024 } || row.GeneratorTypeIdentity.Any(char.IsControl) ||
                    !SafePath(row.AnalyzerPath) || !row.AnalyzerPath.StartsWith("analyzers/", StringComparison.Ordinal) ||
                    !Digest(row.AnalyzerSha256) || !Digest(row.Sha256) ||
                    !byPath!.TryGetValue(row.Path, out WireFile? source) || source.Sha256 != row.Sha256 ||
                    analyzers is not null && analyzers.GetValueOrDefault(row.AnalyzerPath) != row.AnalyzerSha256 ||
                    !Digest(row.InputSnapshotSha256) || !Digest(row.SandboxRequestSha256) ||
                    row.Evidence != "StructuralOnly" || row.Execution != "NotEstablished" ||
                    snapshot is not null && (snapshot != row.InputSnapshotSha256 || request != row.SandboxRequestSha256) ||
                    string.CompareOrdinal(previous, row.Path) >= 0 ||
                    row.Path != "generated/" + row.AnalyzerSha256[..16] + "/" +
                        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(row.GeneratorTypeIdentity)))[..16] +
                        "/" + row.HintName)
                    throw new InvalidDataException("CWHLS1017: generated source does not bind the node's bytes, generator or execution.");
                previous = row.Path;
                snapshot = row.InputSnapshotSha256;
                request = row.SandboxRequestSha256;
            }
        }
        if (attestation is null) return;
        Span<byte> signature = stackalloc byte[80];
        if (attestation.Schema != "circuitweave.roslyn-generator-execution-attestation/v1" ||
            string.IsNullOrWhiteSpace(attestation.KeyId) || attestation.KeyId.Length > 128 ||
            attestation.KeyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or ':')) ||
            string.IsNullOrWhiteSpace(attestation.HostId) || attestation.HostId.Length > 256 ||
            string.IsNullOrWhiteSpace(attestation.KernelRelease) || attestation.KernelRelease.Length > 256 ||
            !DateTimeOffset.TryParse(attestation.IssuedUtc, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out _) ||
            !Digest(attestation.RequestDocumentSha256) || !Digest(attestation.RequestDigest) ||
            !Digest(attestation.InputSnapshotSha256) || !Digest(attestation.ManifestSha256) ||
            !Digest(attestation.HostBudgetAttestationSha256) || !Digest(attestation.IsolationReceiptSha256) ||
            attestation.SignatureBase64 is not { Length: >= 80 and <= 256 } ||
            !Convert.TryFromBase64String(attestation.SignatureBase64, signature, out int length) || length < 64 ||
            Convert.ToBase64String(signature[..length]) != attestation.SignatureBase64 ||
            outputs.Length != attestation.GeneratedSourceCount || snapshot != attestation.InputSnapshotSha256 ||
            request != attestation.RequestDigest)
            throw new InvalidDataException("CWHLS1017: signed generator attestation does not match this project node.");
        if (!pinnedCapture) return;

        // Same preimage as Core's CSharpHlsGeneratedSourceManifestV1. This is a
        // content check only. Key custody, freshness and signature verification stay in Core.
        var manifest = new
        {
            Schema = "circuitweave.csharp-hls-generated-source-manifest/v1",
            InputSnapshotSha256 = snapshot, SandboxRequestSha256 = request,
            Evidence = "StructuralOnly", Execution = "NotEstablished",
            Sources = outputs.Select(row =>
            {
                token.ThrowIfCancellationRequested();
                string encoded = byPath![row.Path].Base64;
                int padding = encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0;
                if (encoded.Length / 4 * 3 - padding > 2 * 1024 * 1024)
                    throw new InvalidDataException("Generated source exceeds the Core manifest limit.");
                return new { row.Path, row.HintName, row.GeneratorTypeIdentity, row.AnalyzerPath,
                    row.AnalyzerSha256, row.Sha256, Base64 = encoded };
            })
        };
        if (HashJson(manifest, token, 24 * 1024 * 1024, CoreWireJson) != attestation.ManifestSha256)
            throw new InvalidDataException("CWHLS1017: signed manifest digest differs from the captured generator outputs.");
    }

    private static object SerializeAttestation(CoreHlsGeneratorAttestationInputV1 row) => new
    {
        row.Schema, row.KeyId, row.RequestDocumentSha256, row.RequestDigest, row.InputSnapshotSha256,
        row.ManifestSha256, row.HostBudgetAttestationSha256, row.IsolationReceiptSha256,
        row.GeneratedSourceCount, row.HostId, row.KernelRelease, row.IssuedUtc,
        row.SignatureBase64
    };

    private static bool HasNodeAttestations(IReadOnlyList<CoreHlsProjectNodeInputV1> rows) =>
        rows.Any(row => row.GeneratorAttestation is not null || HasNodeAttestations(row.ProjectReferences));

    private static bool HasNodeProjectEdgeMetadata(IReadOnlyList<CoreHlsProjectNodeInputV1> rows) =>
        rows.Any(row => row.GlobalPropertiesToRemove is not null || HasNodeProjectEdgeMetadata(row.ProjectReferences));

    private static bool HasNodeGlobalPropertiesToAdd(IReadOnlyList<CoreHlsProjectNodeInputV1> rows) =>
        rows.Any(row => row.GlobalPropertiesToAdd is not null || HasNodeGlobalPropertiesToAdd(row.ProjectReferences));

    private static void ValidateNodeGlobalPropertiesToAdd(IReadOnlyList<CoreHlsProjectNodeInputV1> rows)
    {
        foreach (CoreHlsProjectNodeInputV1 node in rows)
        {
            ValidateProjectGlobalPropertiesToAdd(node.GlobalPropertiesToAdd, required: true);
            ValidateNodeGlobalPropertiesToAdd(node.ProjectReferences);
        }
    }

    internal static void ValidateProjectGlobalPropertiesToAdd(
        IReadOnlyList<CoreHlsProjectGlobalPropertyInputV1>? properties, bool required)
    {
        if (properties is null)
        {
            if (required)
                throw new InvalidDataException("Request v17 requires globalPropertiesToAdd on every ProjectReference node.");
            return;
        }
        if (!required)
            throw new InvalidDataException("globalPropertiesToAdd requires request v17.");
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
            "DefineConstants" => CanonicalDefineConstants(value),
            _ => false
        };
    }

    // CircuitWeave.Contracts.CSharpHlsProjectGlobalPropertyContractV1. Preserve
    // the exact incoming edge value, distinct from the resulting evaluated defines.
    private static bool CanonicalDefineConstants(string value)
    {
        string[] symbols = value.Split(';');
        if (symbols.Length is < 1 or > 32) return false;
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? previous = null;
        foreach (var symbol in symbols)
        {
            if (symbol.Length is < 1 or > 128 || !(char.IsAsciiLetter(symbol[0]) || symbol[0] == '_') ||
                symbol.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
                !seen.Add(symbol) || string.CompareOrdinal(previous, symbol) >= 0) return false;
            previous = symbol;
        }
        return true;
    }

    private static void ValidateNodeProjectEdgeMetadata(IReadOnlyList<CoreHlsProjectNodeInputV1> rows)
    {
        foreach (CoreHlsProjectNodeInputV1 node in rows)
        {
            ValidateProjectEdgeProperties(node.GlobalPropertiesToRemove);
            ValidateNodeProjectEdgeMetadata(node.ProjectReferences);
        }
    }

    private static void ValidateProjectEdgeProperties(IReadOnlyList<string>? names)
    {
        if (names is null || names.Count > 32 ||
            !names.SequenceEqual(names.OrderBy(name => name, StringComparer.Ordinal), StringComparer.Ordinal) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Count ||
            names.Any(name => string.IsNullOrEmpty(name) || name.Length > 128 ||
                !(name[0] == '_' || char.IsAsciiLetter(name[0])) ||
                name.Skip(1).Any(character => character != '_' && !char.IsAsciiLetterOrDigit(character))))
            throw new InvalidDataException("GlobalPropertiesToRemove must contain at most 32 ordinal-sorted unique ASCII property identifiers.");
    }

    private static object SerializeProjectNode(CoreHlsProjectNodeInputV1 node, string configuration,
        string targetFramework, int depth, ref int graphCount, ref int graphFileCount,
        ref long sourceTotal, ref long metadataTotal, HashSet<string> graphIds, HashSet<string> executionReceipts,
        bool generatedSchema, bool includeGeneratorV2, bool includeCompilerProfile, bool includeLanguageVersion,
        bool includeOutputType, bool includeNuGetBuildEffects, bool includeProjectEdgeMetadata,
        bool includeFrameworkReferenceProfile, bool includeIncomingGlobalProperties, bool pinnedCapture,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (node is null || depth > 6 || ++graphCount > 64 || node.ProjectId is not { Length: > 0 and <= 128 } ||
            node.ProjectId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) || !graphIds.Add(node.ProjectId) ||
            !PortableAbsolutePath(node.SourceRoot) || node.SourceRoot.Length > 4096 ||
            string.IsNullOrWhiteSpace(node.AssemblyName) || node.AssemblyName.Length > 128 ||
            !Digest(node.ProjectSha256) ||
            (includeProjectEdgeMetadata
                ? node.TargetFramework is not ("net10.0" or "net11.0" or "netstandard2.0")
                : node.TargetFramework != targetFramework) || node.Configuration != configuration ||
            node.CompileItemMode is not ("ExplicitIncludes" or "SdkDefaults") || node.ProjectReferences is null ||
            node.Defines is null || node.Defines.Count > 32 ||
            !node.Defines.SequenceEqual(node.Defines.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal) ||
            node.Defines.Distinct(StringComparer.Ordinal).Count() != node.Defines.Count ||
            (configuration == "Debug" && !node.Defines.Contains("DEBUG")) ||
            (configuration == "Release" && !node.Defines.Contains("RELEASE")))
            throw new InvalidDataException("Project-reference node identity or evaluated compiler properties are invalid.");
        List<WireFile> sources = Files(node.Sources, MaxSources, MaxSourceBytes, MaxSourceTotal,
            token, requireUtf8Source: true, requireGlobalUsings: node.ImplicitUsingsMode == "enable");
        List<WireFile> metadata = Files(node.MetadataReferences, MaxReferences, MaxReferenceBytes,
            MaxReferenceTotal, token);
        graphFileCount += node.Sources.Count + node.MetadataReferences.Count;
        sourceTotal += node.Sources.Sum(file => (long)file.Bytes.Length);
        metadataTotal += node.MetadataReferences.Sum(file => (long)file.Bytes.Length);
        if (graphFileCount > 2048 || sourceTotal > MaxSourceTotal || metadataTotal > MaxReferenceTotal)
            throw new InvalidDataException("Project-reference graph exceeds Core count or byte limits.");
        if (node.MetadataReferences.Any(file => !file.Path.StartsWith("refs/" + node.TargetFramework + "/", StringComparison.Ordinal) &&
                !file.Path.StartsWith("refs/project/", StringComparison.Ordinal) &&
                !file.Path.StartsWith("refs/packages/", StringComparison.Ordinal)))
            throw new InvalidDataException("Project-reference metadata path does not match framework, project or package role.");
        if (includeProjectEdgeMetadata) ValidateProjectEdgeProperties(node.GlobalPropertiesToRemove);
        else if (node.GlobalPropertiesToRemove is not null)
            throw new InvalidDataException("Project edge metadata fields require request v15.");
        ValidateProjectGlobalPropertiesToAdd(node.GlobalPropertiesToAdd, includeIncomingGlobalProperties);
        List<object> children = [];
        foreach (CoreHlsProjectNodeInputV1 child in node.ProjectReferences)
            children.Add(SerializeProjectNode(child, configuration,
                includeProjectEdgeMetadata ? node.TargetFramework : targetFramework, depth + 1,
                ref graphCount, ref graphFileCount, ref sourceTotal, ref metadataTotal, graphIds, executionReceipts,
                generatedSchema, includeGeneratorV2, includeCompilerProfile, includeLanguageVersion, includeOutputType,
                includeNuGetBuildEffects, includeProjectEdgeMetadata, includeFrameworkReferenceProfile,
                includeIncomingGlobalProperties, pinnedCapture, token));
        Dictionary<string, object?> row = new Dictionary<string, object?>
        {
            ["projectId"] = node.ProjectId, ["sourceRoot"] = node.SourceRoot,
            ["assemblyName"] = node.AssemblyName, ["projectSha256"] = node.ProjectSha256.ToLowerInvariant(),
            ["targetFramework"] = node.TargetFramework, ["configuration"] = node.Configuration,
            ["compileItemMode"] = node.CompileItemMode, ["sources"] = sources,
            ["metadataReferences"] = metadata, ["defines"] = node.Defines, ["projectReferences"] = children
        };
        if (includeCompilerProfile)
        {
            ValidateCompilerProfile(node.NullableMode, node.ImplicitUsingsMode);
            row["nullableMode"] = node.NullableMode;
            row["implicitUsingsMode"] = node.ImplicitUsingsMode;
        }
        else if (node.NullableMode is not null || node.ImplicitUsingsMode is not null)
            throw new InvalidDataException("Project compiler-profile fields require request v11 or later.");
        if (includeLanguageVersion)
        {
            ValidateProjectLanguageVersion(node.LanguageVersion);
            row["languageVersion"] = node.LanguageVersion;
        }
        else if (node.LanguageVersion is not null)
            throw new InvalidDataException("Project languageVersion fields require request v12.");
        if (includeOutputType)
        {
            ValidateOutputType(node.OutputType);
            row["outputType"] = node.OutputType;
        }
        else if (node.OutputType is not null)
            throw new InvalidDataException("Project outputType fields require request v13.");
        if (includeProjectEdgeMetadata)
            row["globalPropertiesToRemove"] = node.GlobalPropertiesToRemove!.ToArray();
        if (includeIncomingGlobalProperties)
            row["globalPropertiesToAdd"] = node.GlobalPropertiesToAdd!.Select(property =>
                new { name = property.Name, value = property.Value }).ToArray();
        if (includeFrameworkReferenceProfile)
        {
            if (node.TargetFramework == "netstandard2.0")
            {
                ValidateFrameworkReferenceProfile(node.FrameworkReferenceProfile, node.MetadataReferences);
                row["frameworkReferenceProfile"] = node.FrameworkReferenceProfile;
            }
            else if (node.FrameworkReferenceProfile is not null)
                throw new InvalidDataException("frameworkReferenceProfile is only valid for netstandard2.0 project nodes.");
        }
        else if (node.FrameworkReferenceProfile is not null)
            throw new InvalidDataException("Framework reference profiles require request v16.");
        if (generatedSchema) row["generatedSources"] = FreezeOutputs(node.GeneratedSources);
        if (node.GeneratorInputs is not null) row["generatorInputs"] = SerializeGeneratorInputs(node.GeneratorInputs,
            includeGeneratorV2, includeNuGetBuildEffects, token);
        ValidateGeneratorEvidence(row, sources, node.GeneratorObservation, node.GeneratorAttestation, pinnedCapture, token);
        if (node.GeneratorObservation is not null) row["generatorObservation"] = SerializeObservation(node.GeneratorObservation);
        if (node.GeneratorAttestation is { } attestation)
        {
            if (pinnedCapture && !executionReceipts.Add(attestation.IsolationReceiptSha256))
                throw new InvalidDataException("CWHLS1017: generator execution receipt reused across project nodes.");
            row["generatorAttestation"] = SerializeAttestation(attestation);
        }
        return row;
    }

    private static bool HasNodeFrameworkReferenceProfile(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) =>
        nodes.Any(node => node.FrameworkReferenceProfile is not null || HasNodeFrameworkReferenceProfile(node.ProjectReferences));

    private static void ValidateFrameworkReferenceProfile(CoreHlsFrameworkReferenceProfileInputV1? profile,
        IReadOnlyList<CoreHlsFileV1> references)
    {
        if (profile is null || profile.Schema != "circuitweave.csharp-hls-framework-reference-profile/v1" ||
            profile.FrameworkIdentifier != ".NETStandard" || profile.PackageId != "NETStandard.Library" ||
            profile.PackageVersion != "2.0.3" || profile.PackageArchiveSha256 != "3eb87644f79bcffb3c0331dbdac3c7837265f2cdf58a7bfd93e431776f77c9ba" ||
            profile.PackageArchiveSha512 != "e78f0cea69c14895b1b089644077dbce8631a626055d96522f4d29e061d8bfc3e48aa1419e74faf265b998612c03f721f5f0cef4690f824150a5689764dee601" ||
            profile.PackageContentHash != "st47PosZSHrjECdjeIzZQbzivYBJFv6P2nv4cj2ypdI204DO+vZ7l5raGMiX4eXMJ53RfOIg+/s4DHVZ54Nu2A==" ||
            !Digest(profile.AssetsSha256) || profile.TargetsSha256 != "7a23f0ce3bed999c432e9f786855795dfba6533b4fb33bdaf387f32215f2060d" ||
            !Digest(profile.ReferenceClosureSha256) || profile.ReferenceCount != 113 || profile.ReferenceBytes != 3803656 ||
            references.Count != profile.ReferenceCount || references.Sum(file => (long)file.Bytes.Length) != profile.ReferenceBytes ||
            !StringComparer.Ordinal.Equals(profile.ReferenceClosureSha256, FrameworkReferenceClosureSha256(references)))
            throw new InvalidDataException("netstandard2.0 frameworkReferenceProfile is malformed or does not match the pinned NETStandard.Library/2.0.3 closure.");
    }

    private static string FrameworkReferenceClosureSha256(IReadOnlyList<CoreHlsFileV1> references)
    {
        StringBuilder canonical = new StringBuilder("CircuitWeave/csharp-hls-framework-reference-closure/v1\n");
        foreach (CoreHlsFileV1 file in references.OrderBy(file => file.Path, StringComparer.Ordinal))
        {
            if (!file.Path.StartsWith("refs/netstandard2.0/", StringComparison.Ordinal))
                throw new InvalidDataException("Framework reference closure contains a path outside refs/netstandard2.0/.");
            canonical.Append(file.Path).Append('\n')
                .Append(file.Verified is { } pin && pin.Owned.Equals(file.Bytes)
                    ? pin.Sha256 : Convert.ToHexStringLower(SHA256.HashData(file.Bytes.Span))).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))).ToLowerInvariant();
    }

    private static bool HasNodeGeneratorInputs(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) =>
        nodes.Any(node => node.GeneratorInputs is not null || HasNodeGeneratorInputs(node.ProjectReferences));
    private static bool HasNodeNuGetBuildEffects(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) =>
        nodes.Any(node => node.GeneratorInputs?.NuGetBuildEffects is not null ||
            HasNodeNuGetBuildEffects(node.ProjectReferences));
    private static bool HasNodeGeneratedSources(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) =>
        nodes.Any(node => node.GeneratedSources is { Count: > 0 } || HasNodeGeneratedSources(node.ProjectReferences));
    private static bool HasNodeObservations(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) =>
        nodes.Any(node => node.GeneratorObservation is not null || HasNodeObservations(node.ProjectReferences));
    private static bool HasNodeCompilerProfile(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) =>
        nodes.Any(node => node.NullableMode is not null || node.ImplicitUsingsMode is not null || HasNodeCompilerProfile(node.ProjectReferences));
    private static bool HasNodeLanguageVersion(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) =>
        nodes.Any(node => node.LanguageVersion is not null || HasNodeLanguageVersion(node.ProjectReferences));
    private static bool HasAnyNodeLanguageVersion(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) =>
        nodes.Any(node => node.LanguageVersion is not null || HasAnyNodeLanguageVersion(node.ProjectReferences));
    private static bool HasNodeOutputType(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) =>
        nodes.Any(node => node.OutputType is not null || HasNodeOutputType(node.ProjectReferences));
    private static bool HasAnyNodeOutputType(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes) => HasNodeOutputType(nodes);

    internal static void ValidateNuGetBuildEffectProfile(CoreHlsNuGetBuildEffectProfileInputV1 profile)
    {
        const string profileSchema = "circuitweave.csharp-hls-nuget-build-effects/v1";
        const string profileId = "microsoft-codeanalysis-analyzers-no-added-inputs-v1";
        const string propsSha = "d25190a84a35458f89cf84cec195300b240062949de184bcee55fb17991b4f23";
        const string targetsSha = "235e78ad1fc681ae0d8fe9da3e748a66339914c7be31a6aa39e86e51d22747ba";
        string[] ruleVersions =
        [
            "MicrosoftCodeAnalysisAnalyzersRulesVersion",
            "MicrosoftCodeAnalysisAnalyzersCorrectnessRulesVersion",
            "MicrosoftCodeAnalysisAnalyzersLibraryRulesVersion",
            "MicrosoftCodeAnalysisAnalyzersMicrosoftCodeAnalysisCompatibilityRulesVersion",
            "MicrosoftCodeAnalysisAnalyzersMicrosoftCodeAnalysisCorrectnessRulesVersion",
            "MicrosoftCodeAnalysisAnalyzersMicrosoftCodeAnalysisDesignRulesVersion",
            "MicrosoftCodeAnalysisAnalyzersMicrosoftCodeAnalysisDocumentationRulesVersion",
            "MicrosoftCodeAnalysisAnalyzersMicrosoftCodeAnalysisLocalizationRulesVersion",
            "MicrosoftCodeAnalysisAnalyzersMicrosoftCodeAnalysisPerformanceRulesVersion",
            "MicrosoftCodeAnalysisAnalyzersMicrosoftCodeAnalysisReleaseTrackingRulesVersion"
        ];
        static bool ValidPackage(CoreHlsNuGetBuildAssetPinInputV1? package, string props, string targets) =>
            package is not null && package.PackageId == "Microsoft.CodeAnalysis.Analyzers" &&
            package.PackageVersion switch
            {
                "5.9.0" => package.ArchiveSha256 == "3a1ff7ec1de65781d47c9c60742f7163a4e9ce9c09c701cd8202ded9a20d4995" &&
                    package.ArchiveSha512 == "ktyaB3RA4bupvge2hEB02C8aezUvLXT/JXC5Mn4O7iFGRsp4d2+em4Vt/l+rl1GGB018oZZ3uv9xJjNXqzRFwQ==",
                "5.9.0-1.26328.17" => package.ArchiveSha256 == "a7ef4c9b2cf403bf54e4b52eb8fb89e946a286894f148ecbe7515d81c7b0f612" &&
                    package.ArchiveSha512 == "i6S7Z6J2u5NSiyrjyeCyFB6QiJykwMMbtf8wupHIsVkybOW48Rc7XZO7jDXl8FhyKcW0PkD9k4CCXW6Q2WUW8w==",
                _ => false
            } && package.PropsSha256 == props && package.TargetsSha256 == targets;

        if (profile is null || profile.Schema != profileSchema || profile.ProfileId != profileId ||
            profile.Packages is null || profile.Packages.Count is < 1 or > 16 ||
            profile.Packages.Any(package => !ValidPackage(package, propsSha, targetsSha)) ||
            profile.Packages.Select(package => package.PackageVersion).Distinct(StringComparer.Ordinal).Count() != profile.Packages.Count ||
            profile.RuleVersionProperties is null || profile.RuleVersionProperties.Count != ruleVersions.Length ||
            !profile.RuleVersionProperties.Select(row => row?.Name).SequenceEqual(ruleVersions, StringComparer.Ordinal) ||
            profile.RuleVersionProperties.Any(row => row is null || row.Value.Length != 0) ||
            profile.TreatWarningsAsErrors != "false" || profile.SkipGlobalAnalyzerConfigForPackage.Length != 0 ||
            profile.SkipAddAllResxFilesAsAdditionalFiles.Length != 0 || profile.EmbeddedResourceCount != 0 ||
            profile.Status != "NoAdditionalInputs" || profile.AddedAnalyzerConfigPaths is null ||
            profile.AddedAnalyzerConfigPaths.Count != 0 || profile.AddedAdditionalFilePaths is null ||
            profile.AddedAdditionalFilePaths.Count != 0)
            throw new InvalidDataException("NuGet build-effect profile is outside the exact pinned no-added-input v1 contract.");
    }

    private static void ValidateNodeOutputTypes(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes)
    {
        foreach (CoreHlsProjectNodeInputV1 node in nodes)
        {
            ValidateOutputType(node.OutputType);
            ValidateNodeOutputTypes(node.ProjectReferences);
        }
    }
    private static void ValidateOutputType(string? outputType)
    {
        if (outputType is not ("Library" or "Exe"))
            throw new InvalidDataException("Project outputType must be the captured Library or Exe profile.");
    }
    private static void ValidateNodeCompilerProfiles(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes)
    {
        foreach (CoreHlsProjectNodeInputV1 node in nodes)
        {
            ValidateCompilerProfile(node.NullableMode, node.ImplicitUsingsMode);
            ValidateNodeCompilerProfiles(node.ProjectReferences);
        }
    }
    private static void ValidateCompilerProfile(string? nullableMode, string? implicitUsingsMode)
    {
        if (nullableMode is not ("disable" or "enable") || implicitUsingsMode is not ("disable" or "enable"))
            throw new InvalidDataException("Core compiler profile requires nullableMode and implicitUsingsMode to be disable or enable.");
    }

    private static void ValidateNodeLanguageVersions(IReadOnlyList<CoreHlsProjectNodeInputV1> nodes)
    {
        foreach (CoreHlsProjectNodeInputV1 node in nodes)
        {
            ValidateProjectLanguageVersion(node.LanguageVersion);
            ValidateNodeLanguageVersions(node.ProjectReferences);
        }
    }

    private static void ValidateProjectLanguageVersion(string? languageVersion)
    {
        if (languageVersion is not ("13.0" or "15.0"))
            throw new InvalidDataException("Project languageVersion must be the captured 13.0 or 15.0 profile.");
    }

    private static bool PortableAbsolutePath(string value)
    {
        bool drive = value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/';
        bool unc = value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal);
        bool posix = value.StartsWith('/');
        return (drive || unc || posix) && !value.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part is "." or "..");
    }

    private static bool SafePath(string? path) => path is { Length: > 0 and <= 4096 } &&
        path.IsNormalized(NormalizationForm.FormC) && path[0] != '/' &&
        !path.Contains('\\') && !path.Contains(':') && !path.Any(char.IsControl) &&
        path.Split('/').All(p => p.Length > 0 && p is not ("." or "..") && !p.StartsWith(' ') && !p.EndsWith(' '));
    private static void Identity(string? value, string name)
    { if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl)) throw new InvalidDataException("Invalid " + name + "."); }
    private static void ValidateRoot(CoreHlsRootV1? root)
    {
        if (root is null || !Identifier(root.MetadataType) || !Identifier(root.Member) || root.GenericArity != 0 ||
            root.ParameterTypes is null || root.ParameterTypes.Count > 16 || root.ParameterTypes.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 256) ||
            string.IsNullOrWhiteSpace(root.ReturnType) || root.ReturnType.Length > 256)
            throw new InvalidDataException("Root selector is outside the bounded non-generic Core contract.");
    }

    internal static void ValidateReboundSemanticFields(CoreHlsRootV1? root, CoreHlsIntentV1? intent,
        CoreHlsTargetV1? target, CoreHlsToolchainV1? toolchain, ReadOnlyMemory<byte> companion,
        string profile = Profile)
    {
        ValidateRoot(root);
        bool packed = profile == CoreHlsSdkProjectCaptureAdapterV1.PackedTransitionProfile;
        bool ram = profile == CoreHlsSdkProjectCaptureAdapterV1.BoundedRamProfile;
        if (packed) CoreHlsSdkProjectCaptureAdapterV1.ValidatePackedTransition(companion.Span, root!, intent!);
        else if (ram)
        {
            CoreHlsSdkProjectCaptureAdapterV1.ValidateBoundedRamTransition(companion.Span, root!, intent!);
            ValidateRamIntentTarget(intent, target);
        }
        else if (profile != Profile) throw new InvalidDataException("Unsupported Core hardware profile.");
        else ValidateIntentTarget(intent, target);
        if (target is null || string.IsNullOrWhiteSpace(target.Name) || target.Name.Length > 128 ||
            string.IsNullOrWhiteSpace(target.Family) || target.Family.Length > 128 || target.Backend != "circt")
            throw new InvalidDataException("Target is outside the bounded Core contract.");
        if (toolchain is null || toolchain.BackendId != target!.Backend ||
            string.IsNullOrWhiteSpace(toolchain.SdkVersion) || toolchain.LanguageVersion != "15.0" ||
            string.IsNullOrWhiteSpace(toolchain.RoslynVersion) || toolchain.BackendId != "circt" ||
            companion.IsEmpty || companion.Length > MaxCompanionBytes)
            throw new InvalidDataException("Rebound semantic fields do not match the pinned compiler profile or request bounds.");
    }
    private static bool Identifier(string? value) => value is { Length: > 0 and <= 512 } &&
        value.Split('.').All(p => p.Length > 0 && (char.IsLetter(p[0]) || p[0] == '_') && p.All(c => char.IsLetterOrDigit(c) || c == '_'));
    private static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static void ValidateIntentTarget(CoreHlsIntentV1? intent, CoreHlsTargetV1? target)
    {
        if (intent is null || !Identifier(intent.ModuleName) || string.IsNullOrWhiteSpace(intent.SemanticId) || intent.SemanticId.Length > 256 ||
            intent.ResultWidth is not (1 or 8 or 16 or 32 or 64) || intent.Signedness is not ("signed" or "unsigned") ||
            intent.Overflow != "wrap" || intent.LatencyCycles != 0 || intent.InitiationInterval != 1 ||
            target is null || string.IsNullOrWhiteSpace(target.Name) || target.Name.Length > 128 ||
            string.IsNullOrWhiteSpace(target.Family) || target.Family.Length > 128 || target.Backend != "circt")
            throw new InvalidDataException("Intent/target is outside current Core scalar profile bounds.");
    }

    private static void ValidateRamIntentTarget(CoreHlsIntentV1? intent, CoreHlsTargetV1? target)
    {
        if (intent is null || !Identifier(intent.ModuleName) || string.IsNullOrWhiteSpace(intent.SemanticId) ||
            intent.SemanticId.Length > 256 || intent.ResultWidth != 8 || intent.Signedness != "unsigned" ||
            intent.Overflow != "wrap" || intent.LatencyCycles != 1 || intent.InitiationInterval != 1 ||
            target is null || string.IsNullOrWhiteSpace(target.Name) || target.Name.Length > 128 ||
            string.IsNullOrWhiteSpace(target.Family) || target.Family.Length > 128 || target.Backend != "circt")
            throw new InvalidDataException("Intent/target is outside current bounded-RAM profile bounds.");
    }
}
