#if HARDWAREBRIDGE_TESTS
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareBridge.UniversalCaptureDiagnostic;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal static class CoreHlsSdkProjectCaptureAdapterV1Tests
{
    public static void Run()
    {
        byte[] source = "namespace Captured { public static class Logic { public static uint Add(uint a, uint b) => unchecked(a + b); } }"u8.ToArray();
        byte[] helper = "namespace Captured { internal static class Helper { internal const int Id = 1; } }"u8.ToArray();
        byte[] reference = File.ReadAllBytes(typeof(object).Assembly.Location);

        RunSyntheticGetLowFixture(helper, reference);
        CheckCaptureReuse(helper, reference);

        bool isLiveCapture = Environment.GetEnvironmentVariable("HB_CORE_HLS_PROJECT_CAPTURE_IN") is { Length: > 0 };
        byte[] capture = Environment.GetEnvironmentVariable("HB_CORE_HLS_PROJECT_CAPTURE_IN") is { Length: > 0 } capturePath
            ? File.ReadAllBytes(capturePath)
            : MakeCapture(source, helper, reference, sourceShaOverride: null, targetFramework: "net11.0");
        CoreHlsRequestInputV2 context = ContextForCapture(capture, isLiveCapture);
        if (Environment.GetEnvironmentVariable("HB_CORE_HLS_SEMANTIC_REQUEST_IN") is { Length: > 0 } semanticRequestPath)
            context = ApplySemanticContext(context, File.ReadAllBytes(semanticRequestPath));
        string pin = Environment.GetEnvironmentVariable("HB_CORE_HLS_PROJECT_CAPTURE_SHA256") is { Length: > 0 } externalPin
            ? externalPin : Sha(capture);
        using JsonDocument captureDocument = JsonDocument.Parse(capture);
        if (isLiveCapture && captureDocument.RootElement.GetProperty("snapshot")
                .TryGetProperty("generatorAttestation", out _))
        {
            var signedAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, pin, context);
            using JsonDocument signedRequest = JsonDocument.Parse(signedAdapted.RequestBytes);
            JsonElement signedSnapshot = signedRequest.RootElement.GetProperty("snapshot");
            if (signedRequest.RootElement.GetProperty("schemaVersion").GetString() !=
                    CoreCSharpHlsRequestV2.SchemaWithCaptureIdentity ||
                signedSnapshot.GetProperty("generatorAttestation").GetProperty("keyId").GetString() !=
                    captureDocument.RootElement.GetProperty("snapshot").GetProperty("generatorAttestation").GetProperty("keyId").GetString() ||
                signedSnapshot.GetProperty("generatorObservation").GetProperty("generatedSourceCount").GetInt32() != 0 ||
                signedAdapted.Artifact.UpstreamCaptureSha256 != pin.ToLowerInvariant())
                throw new InvalidOperationException("Live signed capture was not preserved in Core request v10.");
            if (Environment.GetEnvironmentVariable("HB_CORE_HLS_PROJECT_REQUEST_OUT") is { Length: > 0 } signedOutput)
            {
                string fullOutput = Path.GetFullPath(signedOutput);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
                File.WriteAllBytes(fullOutput, signedAdapted.RequestBytes);
                File.WriteAllText(fullOutput + ".sha256", signedAdapted.Sha256);
            }
            Console.WriteLine("CORE LIVE SIGNED PROJECT CAPTURE PASS v10 root observation/attestation + capture/request SHA binding");
            return;
        }
        string projectPin = captureDocument.RootElement.GetProperty("projectSha256").GetString()!;
        if (Environment.GetEnvironmentVariable("HB_CORE_HLS_PROJECT_CAPTURE_IN") is { Length: > 0 } &&
            HasUnobservedGeneratorInputs(captureDocument.RootElement.GetProperty("snapshot")))
        {
            try
            {
                _ = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, pin, context);
                throw new InvalidOperationException("Live Core capture with unobserved generator inputs was accepted.");
            }
            catch (InvalidDataException error) when (error.Message.StartsWith("CWHLS1017:", StringComparison.Ordinal))
            {
                Console.WriteLine("CORE LIVE PROJECT CAPTURE PASS fail-closed CWHLS1017; generator-request/host/attach-generated required");
                return;
            }
        }
        var adapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, pin, context);
        using (JsonDocument request = JsonDocument.Parse(adapted.RequestBytes))
        {
            JsonElement root = request.RootElement;
            JsonElement snapshot = root.GetProperty("snapshot");
            if (root.GetProperty("configuration").GetString() != "Debug" ||
                snapshot.GetProperty("targetFramework").GetString() != "net11.0" ||
                snapshot.GetProperty("assemblyName").GetString() !=
                    captureDocument.RootElement.GetProperty("snapshot").GetProperty("assemblyName").GetString() ||
                snapshot.GetProperty("coverage").GetString() != "ProjectEvaluated" ||
                snapshot.GetProperty("sources").GetArrayLength() != 2 ||
                snapshot.GetProperty("metadataReferences").GetArrayLength() < 1 ||
                snapshot.GetProperty("metadataReferences").EnumerateArray().Any(x =>
                    !x.GetProperty("path").GetString()!.StartsWith("refs/net11.0/", StringComparison.Ordinal) &&
                    !x.GetProperty("path").GetString()!.StartsWith("refs/project/", StringComparison.Ordinal)) ||
                snapshot.GetProperty("projectSha256").GetString() != projectPin ||
                snapshot.GetProperty("compileItemMode").GetString() != "ExplicitIncludes" ||
                !snapshot.GetProperty("defines").EnumerateArray().Select(x => x.GetString())
                    .SequenceEqual(context.Defines) ||
                snapshot.GetProperty("sourceRoot").GetString() != context.SourceRoot ||
                adapted.Artifact.Configuration != "Debug" || adapted.Artifact.Admission != "NotAdmitted" ||
                adapted.Artifact.UpstreamCaptureSha256 != pin.ToLowerInvariant() ||
                adapted.Artifact.CapturedProjectSha256 != projectPin.ToLowerInvariant())
                throw new InvalidOperationException("Core SDK project capture adapter lost an evaluated compiler input.");
        }

        byte[] graphCapture = MakeGraphCapture(source, helper, reference);
        CoreHlsRequestInputV2 graphContext = ContextForCapture(graphCapture);
        var graphAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(graphCapture, Sha(graphCapture), graphContext);
        using (JsonDocument graphRequest = JsonDocument.Parse(graphAdapted.RequestBytes))
        {
            JsonElement graphSnapshot = graphRequest.RootElement.GetProperty("snapshot");
            JsonElement child = graphSnapshot.GetProperty("projectReferences")[0];
            if (graphRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithCaptureIdentity ||
                graphRequest.RootElement.GetProperty("captureSha256").GetString() != Sha(graphCapture) ||
                child.GetProperty("projectId").GetString() != "p-fixture-lib" ||
                child.GetProperty("sources")[0].GetProperty("path").GetString() != "Lib.cs" ||
                child.GetProperty("metadataReferences").GetArrayLength() != 1)
                throw new InvalidOperationException("Core project graph capture v10 identity or graph was not preserved.");
        }
        JsonObject profileCaptureObject = JsonNode.Parse(graphCapture)!.AsObject();
        profileCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithCompilerProfile;
        profileCaptureObject["snapshot"]!["nullableMode"] = "enable";
        profileCaptureObject["snapshot"]!["implicitUsingsMode"] = "disable";
        SetNodeCompilerProfile(profileCaptureObject["snapshot"]!["projectReferences"]!.AsArray());
        byte[] profileCapture = JsonSerializer.SerializeToUtf8Bytes(profileCaptureObject);
        var profileAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(profileCapture,
            Sha(profileCapture), ContextForCapture(profileCapture));
        using (JsonDocument profileRequest = JsonDocument.Parse(profileAdapted.RequestBytes))
        {
            JsonElement profileRoot = profileRequest.RootElement;
            JsonElement profileSnapshot = profileRoot.GetProperty("snapshot");
            JsonElement profileNode = profileSnapshot.GetProperty("projectReferences")[0];
            if (profileRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithCompilerProfile ||
                profileSnapshot.GetProperty("nullableMode").GetString() != "enable" ||
                profileSnapshot.GetProperty("implicitUsingsMode").GetString() != "disable" ||
                profileNode.GetProperty("nullableMode").GetString() != "enable" ||
                profileNode.GetProperty("implicitUsingsMode").GetString() != "disable")
                throw new InvalidOperationException("Capture v3 compiler profile was not mapped into request v11 root and graph.");
        }
        CoreHlsRequestInputV2 profileContext = ContextForCapture(profileCapture) with
        {
            CaptureSha256 = Sha(profileCapture), NullableMode = "enable",
            ImplicitUsingsMode = "disable", ProjectReferences = []
        };
        var profileDigestA = CoreCSharpHlsRequestV2.Write(profileContext);
        var profileDigestB = CoreCSharpHlsRequestV2.Write(profileContext with { NullableMode = "disable" });
        if (profileDigestA.Sha256 == profileDigestB.Sha256)
            throw new InvalidOperationException("Compiler profile fields did not participate in request SHA-256.");

        JsonObject graphRootCaptureObject = JsonNode.Parse(graphCapture)!.AsObject();
        graphRootCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithExplicitGraphRoot;
        graphRootCaptureObject["graphRoot"] = @"C:\capture";
        graphRootCaptureObject["snapshot"]!["sourceRoot"] = @"C:\capture\project";
        graphRootCaptureObject["snapshot"]!["nullableMode"] = "enable";
        graphRootCaptureObject["snapshot"]!["implicitUsingsMode"] = "disable";
        graphRootCaptureObject["snapshot"]!["projectReferences"]![0]!["sourceRoot"] = @"C:\capture\project\lib";
        SetNodeCompilerProfile(graphRootCaptureObject["snapshot"]!["projectReferences"]!.AsArray());
        byte[] explicitGraphRootCapture = JsonSerializer.SerializeToUtf8Bytes(graphRootCaptureObject);
        var explicitGraphRootAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(explicitGraphRootCapture,
            Sha(explicitGraphRootCapture), ContextForCapture(explicitGraphRootCapture));
        using (JsonDocument explicitGraphRootRequest = JsonDocument.Parse(explicitGraphRootAdapted.RequestBytes))
        {
            JsonElement explicitGraphRootRequestRoot = explicitGraphRootRequest.RootElement;
            string actualRequestSchema = explicitGraphRootRequestRoot.GetProperty("schemaVersion").GetString()!;
            string actualRequestCaptureSha = explicitGraphRootRequestRoot.TryGetProperty("captureSha256", out JsonElement boundCaptureSha)
                ? boundCaptureSha.GetString()! : "missing";
            string expectedCaptureSha = Sha(explicitGraphRootCapture);
            if (actualRequestSchema != CoreCSharpHlsRequestV2.SchemaWithCompilerProfile ||
                actualRequestCaptureSha != expectedCaptureSha ||
                explicitGraphRootAdapted.Artifact.UpstreamCaptureSha256 != expectedCaptureSha)
                throw new InvalidOperationException($"Capture v4 graphRoot handoff SHA mismatch: schema={actualRequestSchema}, requestSha={actualRequestCaptureSha}, artifactSha={explicitGraphRootAdapted.Artifact.UpstreamCaptureSha256}, expected={expectedCaptureSha}.");
        }

        JsonObject missingGraphRoot = JsonNode.Parse(explicitGraphRootCapture)!.AsObject();
        missingGraphRoot.Remove("graphRoot");
        RefuseCaptureObject(missingGraphRoot, "v4 capture with missing graphRoot");
        JsonObject relativeGraphRoot = JsonNode.Parse(explicitGraphRootCapture)!.AsObject();
        relativeGraphRoot["graphRoot"] = "..\\repo";
        RefuseCaptureObject(relativeGraphRoot, "v4 capture with relative graphRoot");
        JsonObject nonContainingGraphRoot = JsonNode.Parse(explicitGraphRootCapture)!.AsObject();
        nonContainingGraphRoot["graphRoot"] = @"C:\other";
        RefuseCaptureObject(nonContainingGraphRoot, "v4 graphRoot outside root project sourceRoot");
        JsonObject escapingGraphNode = JsonNode.Parse(explicitGraphRootCapture)!.AsObject();
        escapingGraphNode["snapshot"]!["projectReferences"]![0]!["sourceRoot"] = @"C:\outside\lib";
        RefuseCaptureObject(escapingGraphNode, "v4 graphRoot outside child project sourceRoot");
        JsonObject nonCanonicalGraphRoot = JsonNode.Parse(explicitGraphRootCapture)!.AsObject();
        nonCanonicalGraphRoot["graphRoot"] = @"C:\capture\";
        RefuseCaptureObject(nonCanonicalGraphRoot, "v4 graphRoot with noncanonical trailing separator");
        JsonObject legacyGraphRoot = JsonNode.Parse(profileCapture)!.AsObject();
        legacyGraphRoot["graphRoot"] = @"C:\capture";
        RefuseCaptureObject(legacyGraphRoot, "v3 capture carrying an unversioned graphRoot");

        JsonObject pinnedRoslynCaptureObject = JsonNode.Parse(explicitGraphRootCapture)!.AsObject();
        pinnedRoslynCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithPinnedRoslynBuildProperty;
        pinnedRoslynCaptureObject["useSdkRoslynForCompanion"] = false;
        pinnedRoslynCaptureObject["buildImports"] = new JsonArray();
        byte[] pinnedRoslynCapture = JsonSerializer.SerializeToUtf8Bytes(pinnedRoslynCaptureObject);
        var pinnedRoslynAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(pinnedRoslynCapture,
            Sha(pinnedRoslynCapture), ContextForCapture(pinnedRoslynCapture));
        using (JsonDocument pinnedRoslynRequest = JsonDocument.Parse(pinnedRoslynAdapted.RequestBytes))
        {
            JsonElement requestRoot = pinnedRoslynRequest.RootElement;
            string expectedCaptureSha = Sha(pinnedRoslynCapture);
            if (requestRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithCompilerProfile ||
                requestRoot.GetProperty("captureSha256").GetString() != expectedCaptureSha ||
                pinnedRoslynAdapted.Artifact.UpstreamCaptureSha256 != expectedCaptureSha ||
                requestRoot.TryGetProperty("useSdkRoslynForCompanion", out _))
                throw new InvalidOperationException("Capture v5 pinned property was not bound solely through the original capture SHA in request v11.");
        }
        JsonObject missingPinnedRoslynProfile = JsonNode.Parse(pinnedRoslynCapture)!.AsObject();
        missingPinnedRoslynProfile.Remove("useSdkRoslynForCompanion");
        RefuseCaptureObject(missingPinnedRoslynProfile, "v5 capture missing pinned Roslyn property");
        JsonObject enabledPinnedRoslynProfile = JsonNode.Parse(pinnedRoslynCapture)!.AsObject();
        enabledPinnedRoslynProfile["useSdkRoslynForCompanion"] = true;
        RefuseCaptureObject(enabledPinnedRoslynProfile, "v5 capture enabling the unsupported SDK Roslyn host branch");
        JsonObject unversionedPinnedRoslynProfile = JsonNode.Parse(explicitGraphRootCapture)!.AsObject();
        unversionedPinnedRoslynProfile["useSdkRoslynForCompanion"] = false;
        RefuseCaptureObject(unversionedPinnedRoslynProfile, "v4 capture carrying an unversioned Roslyn property marker");

        JsonObject languageVersionCaptureObject = JsonNode.Parse(pinnedRoslynCapture)!.AsObject();
        languageVersionCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithProjectLanguageVersion;
        languageVersionCaptureObject["snapshot"]!["languageVersion"] = "15.0";
        languageVersionCaptureObject["snapshot"]!["projectReferences"]![0]!["languageVersion"] = "13.0";
        byte[] languageVersionCapture = JsonSerializer.SerializeToUtf8Bytes(languageVersionCaptureObject);
        var languageVersionAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(languageVersionCapture,
            Sha(languageVersionCapture), ContextForCapture(languageVersionCapture));
        using (JsonDocument languageVersionRequest = JsonDocument.Parse(languageVersionAdapted.RequestBytes))
        {
            JsonElement requestRoot = languageVersionRequest.RootElement;
            JsonElement requestSnapshot = requestRoot.GetProperty("snapshot");
            JsonElement requestNode = requestSnapshot.GetProperty("projectReferences")[0];
            string expectedCaptureSha = Sha(languageVersionCapture);
            if (requestRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithProjectLanguageVersion ||
                requestRoot.GetProperty("captureSha256").GetString() != expectedCaptureSha ||
                languageVersionAdapted.Artifact.UpstreamCaptureSha256 != expectedCaptureSha ||
                requestRoot.GetProperty("toolchain").GetProperty("languageVersion").GetString() != "15.0" ||
                requestSnapshot.GetProperty("languageVersion").GetString() != "15.0" ||
                requestNode.GetProperty("languageVersion").GetString() != "13.0")
                throw new InvalidOperationException("Capture v6 per-project language versions were not mapped to request v12 independently of the host compiler pin.");
        }
        JsonObject missingRootLanguageVersion = JsonNode.Parse(languageVersionCapture)!.AsObject();
        missingRootLanguageVersion["snapshot"]!.AsObject().Remove("languageVersion");
        RefuseCaptureObject(missingRootLanguageVersion, "v6 capture missing root languageVersion");
        JsonObject missingNodeLanguageVersion = JsonNode.Parse(languageVersionCapture)!.AsObject();
        missingNodeLanguageVersion["snapshot"]!["projectReferences"]![0]!.AsObject().Remove("languageVersion");
        RefuseCaptureObject(missingNodeLanguageVersion, "v6 capture missing graph-node languageVersion");
        JsonObject invalidRootLanguageVersion = JsonNode.Parse(languageVersionCapture)!.AsObject();
        invalidRootLanguageVersion["snapshot"]!["languageVersion"] = "14.0";
        RefuseCaptureObject(invalidRootLanguageVersion, "v6 capture unsupported root languageVersion");
        JsonObject invalidNodeLanguageVersion = JsonNode.Parse(languageVersionCapture)!.AsObject();
        invalidNodeLanguageVersion["snapshot"]!["projectReferences"]![0]!["languageVersion"] = "preview";
        RefuseCaptureObject(invalidNodeLanguageVersion, "v6 capture unsupported graph-node languageVersion");
        JsonObject unversionedLanguageVersion = JsonNode.Parse(pinnedRoslynCapture)!.AsObject();
        unversionedLanguageVersion["snapshot"]!["languageVersion"] = "13.0";
        RefuseCaptureObject(unversionedLanguageVersion, "v5 capture carrying an unversioned languageVersion");
        JsonObject changedLanguageVersionCaptureObject = JsonNode.Parse(languageVersionCapture)!.AsObject();
        changedLanguageVersionCaptureObject["snapshot"]!["languageVersion"] = "13.0";
        byte[] changedLanguageVersionCapture = JsonSerializer.SerializeToUtf8Bytes(changedLanguageVersionCaptureObject);
        var changedLanguageVersionAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(changedLanguageVersionCapture,
            Sha(changedLanguageVersionCapture), ContextForCapture(changedLanguageVersionCapture));
        if (changedLanguageVersionAdapted.Sha256 == languageVersionAdapted.Sha256)
            throw new InvalidOperationException("Changing a captured per-project languageVersion did not change the canonical request SHA.");

        JsonObject outputTypeCaptureObject = JsonNode.Parse(languageVersionCapture)!.AsObject();
        outputTypeCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithProjectOutputType;
        outputTypeCaptureObject["snapshot"]!["outputType"] = "Library";
        outputTypeCaptureObject["snapshot"]!["projectReferences"]![0]!["outputType"] = "Exe";
        byte[] outputTypeCapture = JsonSerializer.SerializeToUtf8Bytes(outputTypeCaptureObject);
        string outputTypeCaptureSha = Sha(outputTypeCapture);
        var outputTypeAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(outputTypeCapture,
            outputTypeCaptureSha, ContextForCapture(outputTypeCapture));
        using (JsonDocument outputTypeRequest = JsonDocument.Parse(outputTypeAdapted.RequestBytes))
        {
            JsonElement outputRoot = outputTypeRequest.RootElement;
            JsonElement outputSnapshot = outputRoot.GetProperty("snapshot");
            if (outputRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithProjectOutputType ||
                outputRoot.GetProperty("captureSha256").GetString() != outputTypeCaptureSha ||
                outputTypeAdapted.Artifact.UpstreamCaptureSha256 != outputTypeCaptureSha ||
                outputRoot.GetProperty("toolchain").GetProperty("languageVersion").GetString() != "15.0" ||
                outputSnapshot.GetProperty("outputType").GetString() != "Library" ||
                outputSnapshot.GetProperty("projectReferences")[0].GetProperty("outputType").GetString() != "Exe")
                throw new InvalidOperationException("Capture v7 root Library and child Exe output types were not mapped to request v13 with the original capture SHA.");
        }
        JsonObject nuGetEffectsCaptureObject = JsonNode.Parse(outputTypeCapture)!.AsObject();
        nuGetEffectsCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithNuGetBuildEffects;
        nuGetEffectsCaptureObject["snapshot"]!["generatorInputs"] = new JsonObject
        {
            ["analyzers"] = new JsonArray(), ["additionalFiles"] = new JsonArray(),
            ["analyzerConfigs"] = new JsonArray(), ["embeddedFiles"] = new JsonArray(),
            ["analyzerDependencies"] = new JsonArray(), ["nuGetBuildEffects"] = MakeNuGetBuildEffectProfile()
        };
        nuGetEffectsCaptureObject["snapshot"]!["generatedSources"] = new JsonArray();
        byte[] nuGetEffectsWithoutObservation = JsonSerializer.SerializeToUtf8Bytes(nuGetEffectsCaptureObject);
        string nuGetEffectsSnapshotSha;
        using (JsonDocument captureContext = JsonDocument.Parse(ContextForCapture(nuGetEffectsWithoutObservation).CanonicalCompanionJson))
            nuGetEffectsSnapshotSha = captureContext.RootElement.GetProperty("snapshotSha256").GetString()!;
        nuGetEffectsCaptureObject["snapshot"]!["generatorObservation"] = MakeGeneratorObservation(nuGetEffectsSnapshotSha);
        byte[] nuGetEffectsCapture = JsonSerializer.SerializeToUtf8Bytes(nuGetEffectsCaptureObject);
        string nuGetEffectsCaptureSha = Sha(nuGetEffectsCapture);
        var nuGetEffectsAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(nuGetEffectsCapture,
            nuGetEffectsCaptureSha, ContextForCapture(nuGetEffectsCapture));
        using (JsonDocument nuGetEffectsRequest = JsonDocument.Parse(nuGetEffectsAdapted.RequestBytes))
        {
            JsonElement requestRoot = nuGetEffectsRequest.RootElement;
            JsonElement profile = requestRoot.GetProperty("snapshot").GetProperty("generatorInputs").GetProperty("nuGetBuildEffects");
            JsonNode? capturedProfile = nuGetEffectsCaptureObject["snapshot"]!["generatorInputs"]!["nuGetBuildEffects"];
            JsonNode? mappedProfile = JsonNode.Parse(profile.GetRawText());
            if (requestRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithNuGetBuildEffects ||
                requestRoot.GetProperty("captureSha256").GetString() != nuGetEffectsCaptureSha ||
                nuGetEffectsAdapted.Artifact.UpstreamCaptureSha256 != nuGetEffectsCaptureSha ||
                !JsonNode.DeepEquals(capturedProfile, mappedProfile) ||
                profile.GetProperty("profileId").GetString() != "microsoft-codeanalysis-analyzers-no-added-inputs-v1" ||
                profile.GetProperty("packages")[0].GetProperty("archiveSha256").GetString() != "3a1ff7ec1de65781d47c9c60742f7163a4e9ce9c09c701cd8202ded9a20d4995" ||
                profile.GetProperty("status").GetString() != "NoAdditionalInputs" ||
                profile.GetProperty("addedAdditionalFilePaths").GetArrayLength() != 0)
                throw new InvalidOperationException("Capture v8 NuGet build-effect profile was not mapped to request v14 with the original capture SHA.");
        }
        JsonObject v7WithNuGetBuildEffects = JsonNode.Parse(outputTypeCapture)!.AsObject();
        v7WithNuGetBuildEffects["snapshot"]!["generatorInputs"] = nuGetEffectsCaptureObject["snapshot"]!["generatorInputs"]!.DeepClone();
        RefuseCaptureObject(v7WithNuGetBuildEffects, "v7 capture carrying nuGetBuildEffects");
        JsonObject missingNuGetBuildEffects = JsonNode.Parse(nuGetEffectsCapture)!.AsObject();
        missingNuGetBuildEffects["snapshot"]!["generatorInputs"]!.AsObject().Remove("nuGetBuildEffects");
        byte[] optionalNuGetProfileCapture = JsonSerializer.SerializeToUtf8Bytes(missingNuGetBuildEffects);
        var optionalNuGetProfileAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(optionalNuGetProfileCapture,
            Sha(optionalNuGetProfileCapture), ContextForCapture(optionalNuGetProfileCapture));
        using (JsonDocument optionalProfileRequest = JsonDocument.Parse(optionalNuGetProfileAdapted.RequestBytes))
            if (optionalProfileRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithProjectOutputType)
                throw new InvalidOperationException("Capture v8 without the optional NuGet effect profile did not remain request v13.");

        JsonObject projectEdgeCaptureObject = JsonNode.Parse(nuGetEffectsCapture)!.AsObject();
        projectEdgeCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithProjectEdgeMetadata;
        JsonObject standardChild = projectEdgeCaptureObject["snapshot"]!["projectReferences"]![0]!.AsObject();
        standardChild["targetFramework"] = "netstandard2.0";
        standardChild["globalPropertiesToRemove"] = new JsonArray("BaseIntermediateOutputPath", "OutputPath");
        foreach (JsonObject standardReference in standardChild["metadataReferences"]!.AsArray().Select(node => node!.AsObject()))
        {
            string path = standardReference["path"]!.GetValue<string>();
            standardReference["path"] = path.Replace("refs/net11.0/", "refs/netstandard2.0/", StringComparison.Ordinal);
        }
        byte[] projectEdgeCapture = JsonSerializer.SerializeToUtf8Bytes(projectEdgeCaptureObject);
        string projectEdgeCaptureSha = Sha(projectEdgeCapture);
        var projectEdgeAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(projectEdgeCapture,
            projectEdgeCaptureSha, ContextForCapture(projectEdgeCapture));
        using (JsonDocument projectEdgeRequest = JsonDocument.Parse(projectEdgeAdapted.RequestBytes))
        {
            JsonElement requestRoot = projectEdgeRequest.RootElement;
            JsonElement edgeNode = requestRoot.GetProperty("snapshot").GetProperty("projectReferences")[0];
            if (requestRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithProjectEdgeMetadata ||
                requestRoot.GetProperty("captureSha256").GetString() != projectEdgeCaptureSha ||
                edgeNode.GetProperty("targetFramework").GetString() != "netstandard2.0" ||
                edgeNode.GetProperty("globalPropertiesToRemove")[0].GetString() != "BaseIntermediateOutputPath" ||
                edgeNode.GetProperty("globalPropertiesToRemove")[1].GetString() != "OutputPath")
                throw new InvalidOperationException("Capture v9 per-node TFM and ProjectReference edge metadata were not preserved in request v15.");
        }
        JsonObject frameworkProfileCaptureObject = JsonNode.Parse(projectEdgeCapture)!.AsObject();
        frameworkProfileCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithFrameworkReferenceProfile;
        JsonObject frameworkNode = frameworkProfileCaptureObject["snapshot"]!["projectReferences"]![0]!.AsObject();
        JsonArray frameworkRows = SyntheticFrameworkReferenceRows();
        frameworkNode["metadataReferences"] = frameworkRows;
        JsonObject frameworkProfile = new()
        {
            ["schema"] = "circuitweave.csharp-hls-framework-reference-profile/v1",
            ["frameworkIdentifier"] = ".NETStandard", ["packageId"] = "NETStandard.Library",
            ["packageVersion"] = "2.0.3",
            ["packageArchiveSha256"] = "3eb87644f79bcffb3c0331dbdac3c7837265f2cdf58a7bfd93e431776f77c9ba",
            ["packageArchiveSha512"] = "e78f0cea69c14895b1b089644077dbce8631a626055d96522f4d29e061d8bfc3e48aa1419e74faf265b998612c03f721f5f0cef4690f824150a5689764dee601",
            ["packageContentHash"] = "st47PosZSHrjECdjeIzZQbzivYBJFv6P2nv4cj2ypdI204DO+vZ7l5raGMiX4eXMJ53RfOIg+/s4DHVZ54Nu2A==",
            ["assetsSha256"] = new string('a', 64),
            ["targetsSha256"] = "7a23f0ce3bed999c432e9f786855795dfba6533b4fb33bdaf387f32215f2060d",
            ["referenceClosureSha256"] = FrameworkReferenceClosureSha256(frameworkRows),
            ["referenceCount"] = 113, ["referenceBytes"] = 3803656
        };
        frameworkNode["frameworkReferenceProfile"] = frameworkProfile.DeepClone();
        byte[] frameworkProfileCapture = JsonSerializer.SerializeToUtf8Bytes(frameworkProfileCaptureObject);
        var frameworkProfileAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(frameworkProfileCapture,
            Sha(frameworkProfileCapture), ContextForCapture(frameworkProfileCapture));
        using (JsonDocument frameworkRequest = JsonDocument.Parse(frameworkProfileAdapted.RequestBytes))
        {
            JsonElement fwRequestRoot = frameworkRequest.RootElement;
            JsonElement fwNode = fwRequestRoot.GetProperty("snapshot").GetProperty("projectReferences")[0];
            if (fwRequestRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithFrameworkReferenceProfile ||
                !JsonNode.DeepEquals(JsonNode.Parse(fwNode.GetProperty("frameworkReferenceProfile").GetRawText()), frameworkProfile))
                throw new InvalidOperationException("Capture v10 frameworkReferenceProfile was not passed through exactly to request v16.");
        }
        JsonObject incomingPropertiesCaptureObject = JsonNode.Parse(frameworkProfileCapture)!.AsObject();
        incomingPropertiesCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithIncomingGlobalProperties;
        JsonObject incomingPropertiesNode = incomingPropertiesCaptureObject["snapshot"]!["projectReferences"]![0]!.AsObject();
        incomingPropertiesNode["globalPropertiesToAdd"] = new JsonArray(
            new JsonObject { ["name"] = "LangVersion", ["value"] = "13.0" },
            new JsonObject { ["name"] = "Nullable", ["value"] = "enable" });
        JsonObject nestedIncomingNode = incomingPropertiesNode.DeepClone().AsObject();
        nestedIncomingNode["projectId"] = "p-fixture-lib-nested";
        nestedIncomingNode["assemblyName"] = "CapturedLibNested";
        nestedIncomingNode["projectSha256"] = new string('c', 64);
        nestedIncomingNode["sourceRoot"] = incomingPropertiesNode["sourceRoot"]!.DeepClone();
        nestedIncomingNode["globalPropertiesToAdd"] = new JsonArray(
            new JsonObject { ["name"] = "OutputType", ["value"] = "Library" });
        nestedIncomingNode["projectReferences"] = new JsonArray();
        incomingPropertiesNode["projectReferences"] = new JsonArray(nestedIncomingNode);
        byte[] incomingPropertiesCapture = JsonSerializer.SerializeToUtf8Bytes(incomingPropertiesCaptureObject);
        string incomingPropertiesCaptureSha = Sha(incomingPropertiesCapture);
        var incomingPropertiesAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(incomingPropertiesCapture,
            incomingPropertiesCaptureSha, ContextForCapture(incomingPropertiesCapture));
        using (JsonDocument incomingPropertiesRequest = JsonDocument.Parse(incomingPropertiesAdapted.RequestBytes))
        {
            JsonElement requestRoot = incomingPropertiesRequest.RootElement;
            JsonElement parent = requestRoot.GetProperty("snapshot").GetProperty("projectReferences")[0];
            JsonElement nested = parent.GetProperty("projectReferences")[0];
            if (requestRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithIncomingGlobalProperties ||
                requestRoot.GetProperty("captureSha256").GetString() != incomingPropertiesCaptureSha ||
                incomingPropertiesAdapted.Sha256 != Sha(incomingPropertiesAdapted.RequestBytes) ||
                parent.GetProperty("globalPropertiesToAdd").EnumerateArray().Select(property =>
                    property.GetProperty("name").GetString() + "=" + property.GetProperty("value").GetString())
                    .SequenceEqual(["LangVersion=13.0", "Nullable=enable"]) is false ||
                nested.GetProperty("globalPropertiesToAdd")[0].GetProperty("name").GetString() != "OutputType" ||
                nested.GetProperty("globalPropertiesToAdd")[0].GetProperty("value").GetString() != "Library")
                throw new InvalidOperationException("Capture v11 typed incoming properties or nested graph edge were not preserved in request v17 identity.");
        }
        JsonObject missingIncomingProperties = JsonNode.Parse(incomingPropertiesCapture)!.AsObject();
        missingIncomingProperties["snapshot"]!["projectReferences"]![0]!.AsObject().Remove("globalPropertiesToAdd");
        RefuseCaptureObject(missingIncomingProperties, "v11 capture missing a node globalPropertiesToAdd array");
        JsonObject dynamicIncomingProperties = JsonNode.Parse(incomingPropertiesCapture)!.AsObject();
        dynamicIncomingProperties["snapshot"]!["projectReferences"]![0]!["globalPropertiesToAdd"]![0]!["value"] = "$(LangVersion)";
        RefuseCaptureObject(dynamicIncomingProperties, "v11 capture with dynamic incoming global property");
        JsonObject unsupportedIncomingProperties = JsonNode.Parse(incomingPropertiesCapture)!.AsObject();
        unsupportedIncomingProperties["snapshot"]!["projectReferences"]![0]!["globalPropertiesToAdd"]![0]!["name"] = "Configuration";
        RefuseCaptureObject(unsupportedIncomingProperties, "v11 capture with unsupported incoming property");
        JsonObject duplicateIncomingProperties = JsonNode.Parse(incomingPropertiesCapture)!.AsObject();
        duplicateIncomingProperties["snapshot"]!["projectReferences"]![0]!["globalPropertiesToAdd"] = new JsonArray(
            new JsonObject { ["name"] = "LangVersion", ["value"] = "13.0" },
            new JsonObject { ["name"] = "LangVersion", ["value"] = "15.0" });
        RefuseCaptureObject(duplicateIncomingProperties, "v11 capture with duplicate incoming properties");
        JsonObject unsortedIncomingProperties = JsonNode.Parse(incomingPropertiesCapture)!.AsObject();
        unsortedIncomingProperties["snapshot"]!["projectReferences"]![0]!["globalPropertiesToAdd"] = new JsonArray(
            new JsonObject { ["name"] = "Nullable", ["value"] = "enable" },
            new JsonObject { ["name"] = "LangVersion", ["value"] = "13.0" });
        RefuseCaptureObject(unsortedIncomingProperties, "v11 capture with unsorted incoming properties");
        JsonObject legacyIncomingPropertySmuggle = JsonNode.Parse(frameworkProfileCapture)!.AsObject();
        legacyIncomingPropertySmuggle["snapshot"]!["projectReferences"]![0]!["globalPropertiesToAdd"] = new JsonArray();
        RefuseCaptureObject(legacyIncomingPropertySmuggle, "v10 capture smuggling globalPropertiesToAdd");
        JsonObject missingFrameworkProfile = JsonNode.Parse(frameworkProfileCapture)!.AsObject();
        missingFrameworkProfile["snapshot"]!["projectReferences"]![0]!.AsObject().Remove("frameworkReferenceProfile");
        RefuseCaptureObject(missingFrameworkProfile, "v10 capture missing netstandard frameworkReferenceProfile");
        JsonObject malformedFrameworkProfile = JsonNode.Parse(frameworkProfileCapture)!.AsObject();
        malformedFrameworkProfile["snapshot"]!["projectReferences"]![0]!["frameworkReferenceProfile"]!["packageArchiveSha256"] = new string('b', 64);
        RefuseCaptureObject(malformedFrameworkProfile, "v10 capture malformed frameworkReferenceProfile pin");
        JsonObject otherTfmFrameworkProfile = JsonNode.Parse(frameworkProfileCapture)!.AsObject();
        otherTfmFrameworkProfile["snapshot"]!["projectReferences"]![0]!["targetFramework"] = "net11.0";
        RefuseCaptureObject(otherTfmFrameworkProfile, "v10 capture frameworkReferenceProfile on non-netstandard node");
        JsonObject legacyFrameworkProfile = JsonNode.Parse(projectEdgeCapture)!.AsObject();
        legacyFrameworkProfile["snapshot"]!["projectReferences"]![0]!["frameworkReferenceProfile"] = frameworkProfile.DeepClone();
        RefuseCaptureObject(legacyFrameworkProfile, "v9 capture smuggling frameworkReferenceProfile");
        JsonObject missingEdgeMetadata = JsonNode.Parse(projectEdgeCapture)!.AsObject();
        missingEdgeMetadata["snapshot"]!["projectReferences"]![0]!.AsObject().Remove("globalPropertiesToRemove");
        RefuseCaptureObject(missingEdgeMetadata, "v9 capture missing edge metadata");
        JsonObject unsortedEdgeMetadata = JsonNode.Parse(projectEdgeCapture)!.AsObject();
        unsortedEdgeMetadata["snapshot"]!["projectReferences"]![0]!["globalPropertiesToRemove"] = new JsonArray("OutputPath", "BaseIntermediateOutputPath");
        RefuseCaptureObject(unsortedEdgeMetadata, "v9 capture unsorted edge metadata");
        JsonObject duplicateEdgeMetadata = JsonNode.Parse(projectEdgeCapture)!.AsObject();
        duplicateEdgeMetadata["snapshot"]!["projectReferences"]![0]!["globalPropertiesToRemove"] = new JsonArray("OutputPath", "OutputPath");
        RefuseCaptureObject(duplicateEdgeMetadata, "v9 capture duplicated edge metadata");
        JsonObject unsupportedEdgeTfm = JsonNode.Parse(projectEdgeCapture)!.AsObject();
        unsupportedEdgeTfm["snapshot"]!["projectReferences"]![0]!["targetFramework"] = "net9.0";
        RefuseCaptureObject(unsupportedEdgeTfm, "v9 capture unsupported child TFM");
        JsonObject mismatchedEdgeReference = JsonNode.Parse(projectEdgeCapture)!.AsObject();
        JsonObject mismatchedReference = mismatchedEdgeReference["snapshot"]!["projectReferences"]![0]!["metadataReferences"]![0]!.AsObject();
        mismatchedReference["path"] = mismatchedReference["path"]!.GetValue<string>().Replace(
            "refs/netstandard2.0/", "refs/net11.0/", StringComparison.Ordinal);
        RefuseCaptureObject(mismatchedEdgeReference, "v9 child metadata path pinned to root TFM");
        JsonObject legacyEdgeMetadata = JsonNode.Parse(nuGetEffectsCapture)!.AsObject();
        legacyEdgeMetadata["snapshot"]!["projectReferences"]![0]!["globalPropertiesToRemove"] = new JsonArray();
        RefuseCaptureObject(legacyEdgeMetadata, "v8 capture smuggling edge metadata");
        JsonObject missingRootOutputType = JsonNode.Parse(outputTypeCapture)!.AsObject();
        missingRootOutputType["snapshot"]!.AsObject().Remove("outputType");
        RefuseCaptureObject(missingRootOutputType, "v7 capture missing root outputType");
        JsonObject missingNodeOutputType = JsonNode.Parse(outputTypeCapture)!.AsObject();
        missingNodeOutputType["snapshot"]!["projectReferences"]![0]!.AsObject().Remove("outputType");
        RefuseCaptureObject(missingNodeOutputType, "v7 capture missing graph-node outputType");
        JsonObject invalidOutputType = JsonNode.Parse(outputTypeCapture)!.AsObject();
        invalidOutputType["snapshot"]!["projectReferences"]![0]!["outputType"] = "WinExe";
        RefuseCaptureObject(invalidOutputType, "v7 capture unsupported graph-node outputType");
        JsonObject unversionedRootOutputType = JsonNode.Parse(languageVersionCapture)!.AsObject();
        unversionedRootOutputType["snapshot"]!["outputType"] = "Library";
        RefuseCaptureObject(unversionedRootOutputType, "v6 capture carrying root outputType");
        JsonObject unversionedNodeOutputType = JsonNode.Parse(languageVersionCapture)!.AsObject();
        unversionedNodeOutputType["snapshot"]!["projectReferences"]![0]!["outputType"] = "Exe";
        RefuseCaptureObject(unversionedNodeOutputType, "v6 capture carrying graph-node outputType");
        JsonObject oldestSchemaOutputType = JsonNode.Parse(capture)!.AsObject();
        oldestSchemaOutputType["snapshot"]!["outputType"] = "Library";
        RefuseCaptureObject(oldestSchemaOutputType, "v1 capture carrying unversioned outputType");

        const string sdkRoslynHostTargetsBase64 = "PFByb2plY3Q+CiAgPCEtLSBUaGUgb3B0aW9uYWwgY29tcGFuaW9uIGFuZCBpdHMgY29uc3VtZXIgbXVzdCBiaW5kIHRoZSBzYW1lIGFjdHVhbCBTREsgY29tcGlsZXIuIC0tPgogIDxUYXJnZXQgTmFtZT0iQmluZENvbXBhbmlvblNka1Jvc2x5bkhvc3QiIEJlZm9yZVRhcmdldHM9IlJlc29sdmVBc3NlbWJseVJlZmVyZW5jZXMiCiAgICAgICAgICBDb25kaXRpb249IickKFVzZVNka1Jvc2x5bkZvckNvbXBhbmlvbiknID09ICd0cnVlJyI+CiAgICA8SXRlbUdyb3VwPgogICAgICA8X0NvbXBhbmlvblNka0NvbXBpbGVyRmlsZSBJbmNsdWRlPSIkKE1TQnVpbGRTREtzUGF0aCkvLi4vUm9zbHluL2JpbmNvcmUvTWljcm9zb2Z0LkNvZGVBbmFseXNpcy5kbGwiIC8+CiAgICAgIDxfQ29tcGFuaW9uU2RrQ29tcGlsZXJGaWxlIEluY2x1ZGU9IiQoTVNCdWlsZFNES3NQYXRoKS8uLi9Sb3NseW4vYmluY29yZS9NaWNyb3NvZnQuQ29kZUFuYWx5c2lzLkNTaGFycC5kbGwiIC8+CiAgICA8L0l0ZW1Hcm91cD4KICAgIDxFcnJvciBDb25kaXRpb249IickKE5FVENvcmVTZGtWZXJzaW9uKScgPT0gJyciIFRleHQ9IkNvbXBhbmlvbiBTREsgUm9zbHluIGhvc3QgcmVxdWlyZXMgYnVpbGQtZGVyaXZlZCBORVRDb3JlU2RrVmVyc2lvbi4iIC8+CiAgICA8R2V0QXNzZW1ibHlJZGVudGl0eSBBc3NlbWJseUZpbGVzPSJAKF9Db21wYW5pb25TZGtDb21waWxlckZpbGUpIj4KICAgICAgPE91dHB1dCBUYXNrUGFyYW1ldGVyPSJBc3NlbWJsaWVzIiBJdGVtTmFtZT0iX0NvbXBhbmlvblNka0NvbXBpbGVySWRlbnRpdHkiIC8+CiAgICA8L0dldEFzc2VtYmx5SWRlbnRpdHk+CiAgICA8SXRlbUdyb3VwPgogICAgICA8UmVmZXJlbmNlIEluY2x1ZGU9IkAoX0NvbXBhbmlvblNka0NvbXBpbGVySWRlbnRpdHkpIj4KICAgICAgICA8SGludFBhdGg+JShfQ29tcGFuaW9uU2RrQ29tcGlsZXJJZGVudGl0eS5PcmlnaW5hbEl0ZW1TcGVjKTwvSGludFBhdGg+CiAgICAgICAgPFNwZWNpZmljVmVyc2lvbj50cnVlPC9TcGVjaWZpY1ZlcnNpb24+CiAgICAgICAgPFByaXZhdGU+dHJ1ZTwvUHJpdmF0ZT4KICAgICAgPC9SZWZlcmVuY2U+CiAgICA8L0l0ZW1Hcm91cD4KICA8L1RhcmdldD4KPC9Qcm9qZWN0Pgo=";
        JsonObject v5WithSdkRoslynImport = JsonNode.Parse(pinnedRoslynCapture)!.AsObject();
        v5WithSdkRoslynImport["buildImports"] = new JsonArray(JsonSerializer.SerializeToNode(new
        {
            projectSha256 = new string('b', 64), path = "SdkRoslynHost.targets",
            sha256 = "dfcb7a2a9d2411eb5c8091133c1e2fd555a1e6c880ea0650332afef500b2e8b2",
            @base64 = sdkRoslynHostTargetsBase64
        }));
        byte[] v5WithSdkRoslynImportBytes = JsonSerializer.SerializeToUtf8Bytes(v5WithSdkRoslynImport);
        var v5WithSdkRoslynImportAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(v5WithSdkRoslynImportBytes,
            Sha(v5WithSdkRoslynImportBytes), ContextForCapture(v5WithSdkRoslynImportBytes));
        using (JsonDocument v5WithSdkRoslynImportRequest = JsonDocument.Parse(v5WithSdkRoslynImportAdapted.RequestBytes))
            if (v5WithSdkRoslynImportRequest.RootElement.GetProperty("captureSha256").GetString() != Sha(v5WithSdkRoslynImportBytes) ||
                v5WithSdkRoslynImportAdapted.Artifact.UpstreamCaptureSha256 != Sha(v5WithSdkRoslynImportBytes))
                throw new InvalidOperationException("Validated v5 SdkRoslynHost.targets bytes were not bound by the external capture SHA.");

        JsonObject v4WithSdkRoslynImport = JsonNode.Parse(explicitGraphRootCapture)!.AsObject();
        v4WithSdkRoslynImport["buildImports"] = v5WithSdkRoslynImport["buildImports"]!.DeepClone();
        RefuseCaptureObject(v4WithSdkRoslynImport, "v4 capture carrying the v5-only SdkRoslynHost.targets import");
        JsonObject v5WithForeignSdkRoslynImportOwner = JsonNode.Parse(v5WithSdkRoslynImportBytes)!.AsObject();
        v5WithForeignSdkRoslynImportOwner["buildImports"]![0]!["projectSha256"] = new string('f', 64);
        RefuseCaptureObject(v5WithForeignSdkRoslynImportOwner, "v5 SdkRoslynHost.targets with an owner outside the project graph");
        JsonObject v5WithTamperedSdkRoslynImport = JsonNode.Parse(v5WithSdkRoslynImportBytes)!.AsObject();
        v5WithTamperedSdkRoslynImport["buildImports"]![0]!["base64"] = sdkRoslynHostTargetsBase64[..^4] + "AAAA";
        RefuseCaptureObject(v5WithTamperedSdkRoslynImport, "v5 SdkRoslynHost.targets with mismatched pinned bytes");

        JsonObject importsCaptureObject = JsonNode.Parse(profileCapture)!.AsObject();
        importsCaptureObject["buildImports"] = new JsonArray(
            JsonSerializer.SerializeToNode(new
            {
                projectSha256 = new string('a', 64), path = "Directory.Build.props",
                sha256 = "71571d1d9e049febfd0d7b025984b566bc6b19ab13b4a86fbf4850279f221fa9",
                @base64 = "PCEtLSBLZWVwIGV2ZXJ5IGNvbXBhbmlvbiBidWlsZCBhcnRpZmFjdCB3aXRoaW4gSGFyZHdhcmVCcmlkZ2UuIFN0dWRpbyBpcyBhIHJlYWQtb25seSBjb25zdW1lci4gLS0+DQo8UHJvamVjdD4NCiAgPFByb3BlcnR5R3JvdXA+DQogICAgPEJhc2VJbnRlcm1lZGlhdGVPdXRwdXRQYXRoPiQoTVNCdWlsZFRoaXNGaWxlRGlyZWN0b3J5KS5hcnRpZmFjdHNcb2JqXCQoTVNCdWlsZFByb2plY3ROYW1lKVw8L0Jhc2VJbnRlcm1lZGlhdGVPdXRwdXRQYXRoPg0KICAgIDxPdXRwdXRQYXRoPiQoTVNCdWlsZFRoaXNGaWxlRGlyZWN0b3J5KS5hcnRpZmFjdHNcYmluXCQoTVNCdWlsZFByb2plY3ROYW1lKVw8L091dHB1dFBhdGg+DQogICAgPEdlbmVyYXRlQXNzZW1ibHlJbmZvPmZhbHNlPC9HZW5lcmF0ZUFzc2VtYmx5SW5mbz4NCiAgICA8R2VuZXJhdGVUYXJnZXRGcmFtZXdvcmtBdHRyaWJ1dGU+ZmFsc2U8L0dlbmVyYXRlVGFyZ2V0RnJhbWV3b3JrQXR0cmlidXRlPg0KICAgIDwhLS0gSG9ub3IgdGhlIGNhbGxlcidzIGlzb2xhdGVkIGFydGlmYWN0cyByb290IHdoZW4gYSBicmlkZ2UgY2FuZGlkYXRlIGlzIGJ1aWx0IGZyb20gUHJvZHVjZXIuIC0tPg0KICAgIDxCYXNlSW50ZXJtZWRpYXRlT3V0cHV0UGF0aCBDb25kaXRpb249IickKEFydGlmYWN0c1BhdGgpJyAhPSAnJyI+JChBcnRpZmFjdHNQYXRoKVxvYmpcJChNU0J1aWxkUHJvamVjdE5hbWUpXDwvQmFzZUludGVybWVkaWF0ZU91dHB1dFBhdGg+DQogICAgPE91dHB1dFBhdGggQ29uZGl0aW9uPSInJChBcnRpZmFjdHNQYXRoKScgIT0gJyciPiQoQXJ0aWZhY3RzUGF0aClcYmluXCQoTVNCdWlsZFByb2plY3ROYW1lKVw8L091dHB1dFBhdGg+DQogICAgPERlZmF1bHRJdGVtRXhjbHVkZXM+JChEZWZhdWx0SXRlbUV4Y2x1ZGVzKTskKE1TQnVpbGRUaGlzRmlsZURpcmVjdG9yeSkuYXJ0aWZhY3RzXCoqPC9EZWZhdWx0SXRlbUV4Y2x1ZGVzPg0KICA8L1Byb3BlcnR5R3JvdXA+DQo8L1Byb2plY3Q+DQo="
            }),
            JsonSerializer.SerializeToNode(new
            {
                projectSha256 = new string('b', 64), path = "Directory.Build.targets",
                sha256 = "f04194038e80d29464b02ae9eacae1ef1cfc80ca5a0f713de1f62b4debca0309",
                @base64 = "PFByb2plY3Q+DQogIDxJdGVtR3JvdXA+DQoJPENvbXBpbGUgUmVtb3ZlPSIkKE1TQnVpbGRUaGlzRmlsZURpcmVjdG9yeSkuYXJ0aWZhY3RzXCoqXCouY3MiIC8+DQoJPENvbXBpbGUgUmVtb3ZlPSIuLlwuLlwuYXJ0aWZhY3RzXCoqXCouY3MiIC8+DQoJPENvbXBpbGUgUmVtb3ZlPSIuLlwuLlwuLlwuYXJ0aWZhY3RzXCoqXCouY3MiIC8+DQoJPENvbXBpbGUgUmVtb3ZlPSIuLlwuLlwuLlwuLlwuYXJ0aWZhY3RzXCoqXCouY3MiIC8+DQoJPENvbXBpbGUgUmVtb3ZlPSIuLlwuLlwuLlwuLlwuLlwuYXJ0aWZhY3RzXCoqXCouY3MiIC8+DQoJPE5vbmUgUmVtb3ZlPSIkKE1TQnVpbGRUaGlzRmlsZURpcmVjdG9yeSkuYXJ0aWZhY3RzXCoqXCoiIC8+DQogIDwvSXRlbUdyb3VwPg0KPC9Qcm9qZWN0Pg0K"
            }));
        byte[] importsCapture = JsonSerializer.SerializeToUtf8Bytes(importsCaptureObject);
        var importsAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(importsCapture,
            Sha(importsCapture), ContextForCapture(importsCapture));
        using (JsonDocument importsRequest = JsonDocument.Parse(importsAdapted.RequestBytes))
            if (importsRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithCompilerProfile ||
                importsRequest.RootElement.GetProperty("captureSha256").GetString() != Sha(importsCapture) ||
                importsRequest.RootElement.GetProperty("snapshot").TryGetProperty("buildImports", out _))
                throw new InvalidOperationException("Validated capture build-import closure was not bound by capture SHA alone in request v11.");

        JsonObject tamperedImport = JsonNode.Parse(importsCapture)!.AsObject();
        JsonObject tamperedImportRow = tamperedImport["buildImports"]![0]!.AsObject();
        string validImportBase64 = tamperedImportRow["base64"]!.GetValue<string>();
        tamperedImportRow["base64"] = (validImportBase64[0] == 'P' ? "Q" : "P") + validImportBase64[1..];
        byte[] tamperedImportBytes = JsonSerializer.SerializeToUtf8Bytes(tamperedImport);
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(tamperedImportBytes,
            Sha(tamperedImportBytes), ContextForCapture(tamperedImportBytes)), "tampered v3 build-import bytes");

        JsonObject missingImportOwner = JsonNode.Parse(importsCapture)!.AsObject();
        missingImportOwner["buildImports"]![0]!["projectSha256"] = new string('f', 64);
        byte[] missingImportOwnerBytes = JsonSerializer.SerializeToUtf8Bytes(missingImportOwner);
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(missingImportOwnerBytes,
            Sha(missingImportOwnerBytes), ContextForCapture(missingImportOwnerBytes)), "v3 build-import with missing owner project");
        JsonObject missingProfile = JsonNode.Parse(profileCapture)!.AsObject();
        missingProfile["snapshot"]!.AsObject().Remove("nullableMode");
        byte[] missingProfileBytes = JsonSerializer.SerializeToUtf8Bytes(missingProfile);
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(missingProfileBytes,
            Sha(missingProfileBytes), ContextForCapture(missingProfileBytes)), "v3 capture missing root nullableMode");
        JsonObject invalidNodeProfile = JsonNode.Parse(profileCapture)!.AsObject();
        invalidNodeProfile["snapshot"]!["projectReferences"]![0]!["implicitUsingsMode"] = "default";
        byte[] invalidNodeProfileBytes = JsonSerializer.SerializeToUtf8Bytes(invalidNodeProfile);
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(invalidNodeProfileBytes,
            Sha(invalidNodeProfileBytes), ContextForCapture(invalidNodeProfileBytes)), "v3 capture with invalid project-node profile");
        JsonObject badGraphPinObject = JsonNode.Parse(graphCapture)!.AsObject();
        badGraphPinObject["snapshot"]!["projectReferences"]![0]!["sources"]![0]!["sha256"] = new string('0', 64);
        byte[] badGraphPin = JsonSerializer.SerializeToUtf8Bytes(badGraphPinObject);
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(badGraphPin,
            Sha(badGraphPin), ContextForCapture(badGraphPin)), "mismatched project-reference source SHA");
        byte[] generatorCapture = AddObservedGeneratorInputs(capture);
        CoreHlsRequestInputV2 generatorContext = ContextForCapture(generatorCapture);
        var generatorAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(generatorCapture,
            Sha(generatorCapture), generatorContext);
        using (JsonDocument generatorRequest = JsonDocument.Parse(generatorAdapted.RequestBytes))
        {
            JsonElement snapshot = generatorRequest.RootElement.GetProperty("snapshot");
            if (generatorRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithCaptureIdentity ||
                generatorRequest.RootElement.GetProperty("captureSha256").GetString() != Sha(generatorCapture) ||
                snapshot.GetProperty("generatedSources").GetArrayLength() != 0 ||
                snapshot.GetProperty("generatorInputs").GetProperty("additionalFiles").GetArrayLength() != 1 ||
                snapshot.GetProperty("generatorInputs").GetProperty("analyzerDependencies").GetArrayLength() != 0 ||
                snapshot.GetProperty("generatorObservation").GetProperty("generatedSourceCount").GetInt32() != 0)
                throw new InvalidOperationException("Core zero-output generator capture was not preserved in request v8.");
        }
        JsonObject attestedCaptureObject = JsonNode.Parse(generatorCapture)!.AsObject();
        attestedCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithGeneratorAttestations;
        string fixtureDigest = new string('e', 64);
        attestedCaptureObject["snapshot"]!["generatorAttestation"] = JsonSerializer.SerializeToNode(new
        {
            schema = "circuitweave.roslyn-generator-execution-attestation/v1", keyId = "fixture-key",
            requestDocumentSha256 = fixtureDigest, requestDigest = new string('d', 64),
            inputSnapshotSha256 = attestedCaptureObject["snapshot"]!["generatorObservation"]!["inputSnapshotSha256"]!.GetValue<string>(), manifestSha256 = fixtureDigest,
            hostBudgetAttestationSha256 = fixtureDigest, isolationReceiptSha256 = fixtureDigest,
            generatedSourceCount = 0, hostId = "fixture-host", kernelRelease = "fixture-kernel",
            issuedUtc = "2026-11-28T00:00:00Z", signatureBase64 = Convert.ToBase64String(new byte[64])
        });
        byte[] attestedCapture = JsonSerializer.SerializeToUtf8Bytes(attestedCaptureObject);
        var attestedAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(attestedCapture,
            Sha(attestedCapture), ContextForCapture(attestedCapture));
        using (JsonDocument attestedRequest = JsonDocument.Parse(attestedAdapted.RequestBytes))
            if (attestedRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithCaptureIdentity ||
                attestedRequest.RootElement.GetProperty("snapshot").GetProperty("generatorAttestation").GetProperty("keyId").GetString() != "fixture-key")
                throw new InvalidOperationException("Signed v2 capture attestation was not preserved in Core request v10.");
        if (Environment.GetEnvironmentVariable("HB_CORE_HLS_ATTESTED_V10_REQUEST_OUT") is { Length: > 0 } attestedOutput)
        {
            string fullOutput = Path.GetFullPath(attestedOutput);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
            File.WriteAllBytes(fullOutput, attestedAdapted.RequestBytes);
            File.WriteAllText(fullOutput + ".sha256", attestedAdapted.Sha256);
        }
        JsonObject v1WithAttestationObject = JsonNode.Parse(attestedCapture)!.AsObject();
        v1WithAttestationObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.Schema;
        byte[] v1WithAttestation = JsonSerializer.SerializeToUtf8Bytes(v1WithAttestationObject);
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(v1WithAttestation,
            Sha(v1WithAttestation), ContextForCapture(v1WithAttestation)),
            "v1 capture carrying a generator execution attestation");
        byte[] graphGeneratorCapture = AddObservedProjectNodeGeneratorInputs(graphCapture);
        CoreHlsRequestInputV2 graphGeneratorContext = ContextForCapture(graphGeneratorCapture);
        var graphGeneratorAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(graphGeneratorCapture,
            Sha(graphGeneratorCapture), graphGeneratorContext);
        using (JsonDocument graphGeneratorRequest = JsonDocument.Parse(graphGeneratorAdapted.RequestBytes))
        {
            JsonElement child = graphGeneratorRequest.RootElement.GetProperty("snapshot").GetProperty("projectReferences")[0];
            if (graphGeneratorRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithCaptureIdentity ||
                graphGeneratorRequest.RootElement.GetProperty("captureSha256").GetString() != Sha(graphGeneratorCapture) ||
                child.GetProperty("generatedSources").GetArrayLength() != 0 ||
                child.GetProperty("generatorInputs").GetProperty("additionalFiles").GetArrayLength() != 1 ||
                child.GetProperty("generatorObservation").GetProperty("generatedSourceCount").GetInt32() != 0)
                throw new InvalidOperationException("Core ProjectReference zero-output generator lineage was not preserved in request v8.");
        }
        JsonObject graphAttestedCaptureObject = JsonNode.Parse(graphGeneratorCapture)!.AsObject();
        graphAttestedCaptureObject["schemaVersion"] = CoreHlsSdkProjectCaptureAdapterV1.SchemaWithGeneratorAttestations;
        graphAttestedCaptureObject["snapshot"]!["projectReferences"]![0]!["generatorAttestation"] =
            JsonSerializer.SerializeToNode(new
            {
                schema = "circuitweave.roslyn-generator-execution-attestation/v1", keyId = "node-fixture-key",
                requestDocumentSha256 = fixtureDigest, requestDigest = new string('d', 64),
                inputSnapshotSha256 = new string('c', 64), manifestSha256 = fixtureDigest,
                hostBudgetAttestationSha256 = fixtureDigest, isolationReceiptSha256 = fixtureDigest,
                generatedSourceCount = 0, hostId = "fixture-host", kernelRelease = "fixture-kernel",
                issuedUtc = "2026-11-28T00:00:00Z", signatureBase64 = Convert.ToBase64String(new byte[64])
            });
        byte[] graphAttestedCapture = JsonSerializer.SerializeToUtf8Bytes(graphAttestedCaptureObject);
        var graphAttestedAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(graphAttestedCapture,
            Sha(graphAttestedCapture), ContextForCapture(graphAttestedCapture));
        using (JsonDocument graphAttestedRequest = JsonDocument.Parse(graphAttestedAdapted.RequestBytes))
        {
            JsonElement graphRoot = graphAttestedRequest.RootElement;
            JsonElement attestedChild = graphRoot.GetProperty("snapshot").GetProperty("projectReferences")[0];
            if (graphRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithCaptureIdentity ||
                graphRoot.GetProperty("captureSha256").GetString() != Sha(graphAttestedCapture) ||
                attestedChild.GetProperty("generatorAttestation").GetProperty("keyId").GetString() != "node-fixture-key" ||
                attestedChild.GetProperty("generatorObservation").GetProperty("generatedSourceCount").GetInt32() != 0)
                throw new InvalidOperationException("Signed ProjectReference capture attestation was not preserved in Core request v10.");
        }

        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, new string('0', 64), context),
            "wrong external capture pin");
        byte[] badRowPin = MakeCapture(source, helper, reference, sourceShaOverride: new string('0', 64), targetFramework: "net11.0");
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(badRowPin, Sha(badRowPin), context),
            "mismatched source row SHA");
        byte[] mismatchedTfm = MakeCapture(source, helper, reference, sourceShaOverride: null,
            targetFramework: "net10.0", snapshotTargetFramework: "net11.0");
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(mismatchedTfm, Sha(mismatchedTfm), context),
            "outer/snapshot TFM mismatch");
        CoreHlsRequestInputV2 wrongSdk = context with { Toolchain = context.Toolchain with { SdkVersion = "wrong-sdk" } };
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, pin, wrongSdk), "caller SDK mismatch");
        byte[] unknownProperty = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(capture).Replace(
            "\"schemaVersion\":", "\"unexpected\":1,\"schemaVersion\":", StringComparison.Ordinal));
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(unknownProperty, Sha(unknownProperty), context),
            "unknown critical property");
        string statusProperty = "\"status\":\"" + CoreHlsSdkProjectCaptureAdapterV1.CapturedStatus + "\"";
        byte[] duplicateProperty = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(capture).Replace(
            statusProperty, statusProperty + "," + statusProperty, StringComparison.Ordinal));
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(duplicateProperty, Sha(duplicateProperty), context),
            "duplicate property");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try
        {
            _ = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, pin, context, cancelled.Token);
            throw new InvalidOperationException("Pre-cancelled project capture adaptation was accepted.");
        }
        catch (OperationCanceledException) { }
        if (Environment.GetEnvironmentVariable("HB_CORE_HLS_PROJECT_REQUEST_OUT") is { Length: > 0 } output)
        {
            string fullOutput = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
            File.WriteAllBytes(fullOutput, adapted.RequestBytes);
            File.WriteAllText(fullOutput + ".sha256", adapted.Sha256);
        }
        Console.WriteLine("CORE HLS PROJECT CAPTURE ADAPTER PASS capture v1-v11 + request v17 incoming typed ProjectReference properties + v16 framework-reference-profile + v2-v11 identity/attestations/compiler/build-import/graphRoot/profile mappings + v15 mixed-TFM/edge metadata, capture SHA binding and legacy refusals");
    }

    private static bool HasUnobservedGeneratorInputs(JsonElement snapshot)
    {
        bool hasInputs = snapshot.TryGetProperty("generatorInputs", out JsonElement inputs) &&
            inputs.ValueKind == JsonValueKind.Object;
        bool hasOutputs = snapshot.TryGetProperty("generatedSources", out JsonElement outputs) &&
            outputs.ValueKind == JsonValueKind.Array && outputs.GetArrayLength() > 0;
        bool hasObservation = snapshot.TryGetProperty("generatorObservation", out JsonElement observation) &&
            observation.ValueKind == JsonValueKind.Object;
        if (hasInputs && !hasOutputs && !hasObservation) return true;
        if (snapshot.TryGetProperty("projectReferences", out JsonElement nodes) && nodes.ValueKind == JsonValueKind.Array)
            foreach (JsonElement node in nodes.EnumerateArray())
                if (HasUnobservedGeneratorInputs(node)) return true;
        return false;
    }

    private sealed record FixtureSemanticRoot(string Declaration, string Member,
        IReadOnlyList<string> ParameterTypes, string ReturnType, string ModuleName,
        string SemanticId, int ResultWidth, string Signedness, string Overflow);

    private static readonly FixtureSemanticRoot AddFixtureRoot = new(
        "public static uint Add(uint a, uint b) => unchecked(a + b);", "Add",
        ["System.UInt32", "System.UInt32"], "System.UInt32", "captured_add", "captured-add",
        32, "unsigned", "wrap");

    private static readonly FixtureSemanticRoot GetLowFixtureRoot = new(
        "public static byte GetLow(ushort value) => (byte)(value & 0x00ff);", "GetLow",
        ["System.UInt16"], "System.Byte", "synthetic_get_low", "synthetic-get-low-u16-u8",
        8, "unsigned", "wrap");

    private static CoreHlsRequestInputV2 ContextForCapture(byte[] captureBytes, bool assertObservationInput = false) =>
        ContextForCapture(captureBytes, AddFixtureRoot, assertObservationInput);

    private static CoreHlsRequestInputV2 ContextForCapture(byte[] captureBytes,
        FixtureSemanticRoot semanticRoot, bool assertObservationInput = false)
    {
        using JsonDocument doc = JsonDocument.Parse(captureBytes);
        JsonElement root = doc.RootElement, snapshot = root.GetProperty("snapshot");
        string primarySourcePath = snapshot.GetProperty("primarySourcePath").GetString()!;
        string assembly = snapshot.GetProperty("assemblyName").GetString()!;
        CoreHlsFileV1[] sources = ReadFiles(snapshot.GetProperty("sources"));
        CoreHlsFileV1[] references = ReadFiles(snapshot.GetProperty("metadataReferences"));
        string[] defines = snapshot.GetProperty("defines").EnumerateArray().Select(x => x.GetString()!).ToArray();
        CoreHlsToolchainV1 toolchain = new(root.GetProperty("sdkVersion").GetString()!, "15.0", "5.12.0.0",
            CirctExecutablePath: assertObservationInput
                ? "/usr/local/libexec/circuitweave-p00/firtool-1.160.0/bin/firtool" : null,
            CirctExecutableSha256: assertObservationInput
                ? "bf8e606a0bae8d059a369f4dd3047e490143f0803deb0baf55af08368e6ee8b2" : null);
        CoreHlsFileV1 selectedSource = sources.SingleOrDefault(file =>
            Encoding.UTF8.GetString(file.Bytes.Span).Contains(semanticRoot.Declaration, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Project capture adapter fixture root is missing.");
        string selectedSourceText = Encoding.UTF8.GetString(selectedSource.Bytes.Span);
        Match declaringType = Regex.Match(selectedSourceText,
            @"namespace\s+(?<namespace>[A-Za-z_][A-Za-z0-9_.]*)\s*\{\s*public\s+static\s+class\s+(?<type>[A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.CultureInvariant);
        if (!declaringType.Success)
            throw new InvalidOperationException("Project capture adapter fixture root namespace/type could not be identified.");
        string metadataType = declaringType.Groups["namespace"].Value + "." + declaringType.Groups["type"].Value;
        string rootSourcePath = selectedSource.Path;
        int declarationStart = Encoding.UTF8.GetString(selectedSource.Bytes.Span).IndexOf(semanticRoot.Declaration, StringComparison.Ordinal);
        string projectSha = snapshot.GetProperty("projectSha256").GetString()!;
        string coverage = snapshot.GetProperty("coverage").GetString()!;
        string compileItemMode = snapshot.GetProperty("compileItemMode").GetString()!;
        CoreHlsProjectNodeInputV1[] projectReferences = snapshot.TryGetProperty("projectReferences", out JsonElement graph)
            ? graph.EnumerateArray().Select(ReadProjectNode).ToArray() : [];
        string configuration = root.GetProperty("configuration").GetString()!;
        string targetFramework = root.GetProperty("targetFramework").GetString()!;
        string? generatorInputsSha256 = snapshot.TryGetProperty("generatorInputs", out JsonElement generatorInputs) &&
            generatorInputs.ValueKind == JsonValueKind.Object ? ComputeGeneratorInputsDigest(generatorInputs) : null;
        string preGeneratorDigest = ComputeSnapshotDigest(primarySourcePath, assembly, sources, references, defines, toolchain,
            configuration, targetFramework, projectSha, coverage, compileItemMode, projectReferences, generatorInputsSha256);
        if (snapshot.TryGetProperty("generatorObservation", out JsonElement pinnedObservation) &&
            pinnedObservation.ValueKind == JsonValueKind.Object &&
            assertObservationInput &&
            pinnedObservation.GetProperty("inputSnapshotSha256").GetString() != preGeneratorDigest)
            throw new InvalidOperationException("Bridge computed a different pre-generator digest than Core observation: expected " +
                pinnedObservation.GetProperty("inputSnapshotSha256").GetString() + ", got " + preGeneratorDigest + ".");
        string snapshotDigest = snapshot.TryGetProperty("generatorObservation", out JsonElement observation) &&
            observation.ValueKind == JsonValueKind.Object
                ? ComputeObservedSnapshotDigest(primarySourcePath, assembly, sources, references, defines, toolchain,
                    configuration, targetFramework, projectSha, coverage, compileItemMode, projectReferences,
                    generatorInputsSha256!, preGeneratorDigest, observation)
                : preGeneratorDigest;
        byte[] companion = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = "circuitweave.csharp-hls-companions/v1", profileId = "hwp-scalar-v1", snapshotSha256 = snapshotDigest,
            roots = new[] { new
            {
                rootId = "adapter-" + semanticRoot.SemanticId, assemblyName = assembly, sourcePath = rootSourcePath,
                sourceSha256 = Sha(selectedSource.Bytes.ToArray()), declarationStart, declarationLength = semanticRoot.Declaration.Length,
                metadataType, member = semanticRoot.Member, memberKind = "method", genericArity = 0,
                parameterTypes = semanticRoot.ParameterTypes, returnType = semanticRoot.ReturnType,
                moduleName = semanticRoot.ModuleName, semanticId = semanticRoot.SemanticId, resultWidth = semanticRoot.ResultWidth,
                signedness = semanticRoot.Signedness, overflow = semanticRoot.Overflow, latencyCycles = 0, initiationInterval = 1
            } }
        });
        return new(assembly, snapshot.GetProperty("sourceRoot").GetString()!, primarySourcePath, sources, references, defines,
            new(metadataType, semanticRoot.Member, semanticRoot.ParameterTypes, semanticRoot.ReturnType),
            new(semanticRoot.ModuleName, semanticRoot.SemanticId, semanticRoot.ResultWidth, semanticRoot.Signedness, semanticRoot.Overflow),
            new("test", "generic"), toolchain,
            new("fixture/repo", "0123456789abcdef0123456789abcdef01234567"), companion,
            configuration, targetFramework, coverage, projectSha, compileItemMode,
            snapshot.TryGetProperty("projectReferences", out _) ? projectReferences : null);
    }

    // Exercise the standalone adapter graph. No host run or Csc observation is synthesized.
    private static void CheckCaptureReuse(byte[] helper, byte[] reference)
    {
        byte[] source = Encoding.UTF8.GetBytes("namespace Captured { public static class Logic { " +
            AddFixtureRoot.Declaration + " " + GetLowFixtureRoot.Declaration + " } }");
        byte[] capture = MakeCapture(source, helper, reference, null, "net11.0");
        string pin = Sha(capture);
        string? snapshotPin = null, companionSnapshotPin = null;
        var bindingSession = new CaptureRunBindingSessionV1(capture, pin);
        var bindings = new List<CaptureRunBindingV1>();
        int nextRun = 0;

        string Replay(FixtureSemanticRoot selector, string target)
        {
            var context = ContextForCapture(capture, selector);
            context = context with { Target = context.Target with { Name = target } };
            var result = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, pin, context);
            var binding = bindingSession.CreateFreshRun($"capture-run-{++nextRun:D2}", context);
            if (binding.RequestSha256 != result.Sha256 || !binding.RequestBytes.AsSpan().SequenceEqual(result.RequestBytes))
                throw new InvalidOperationException("Fresh-run binding did not use the existing adapter request bytes.");
            bindingSession.Verify(binding, binding.RunId, binding.RequestBytes);
            bindings.Add(binding);
            using var request = JsonDocument.Parse(result.RequestBytes);
            var wire = request.RootElement;
            using var companion = JsonDocument.Parse(wire.GetProperty("companion").GetProperty("base64").GetBytesFromBase64());
            string digest = Sha(Encoding.UTF8.GetBytes(wire.GetProperty("snapshot").GetRawText()));
            string companionDigest = companion.RootElement.GetProperty("snapshotSha256").GetString()!;
            snapshotPin ??= digest;
            companionSnapshotPin ??= companionDigest;
            if (digest != snapshotPin || companionDigest != companionSnapshotPin || companionDigest.Length != 64 ||
                wire.GetProperty("captureSha256").GetString() != pin || result.Artifact.UpstreamCaptureSha256 != pin ||
                Sha(result.RequestBytes) != result.Sha256 || result.Artifact.RequestSha256 != result.Sha256 ||
                result.Artifact.Status != "CandidateOnly" || result.Artifact.Admission != "NotAdmitted" ||
                wire.GetProperty("root").GetProperty("member").GetString() != selector.Member ||
                wire.GetProperty("intent").GetProperty("moduleName").GetString() != selector.ModuleName ||
                wire.GetProperty("target").GetProperty("name").GetString() != target)
                throw new InvalidOperationException("Reused capture changed snapshot or lost request identity.");
            return result.Sha256;
        }

        string first = Replay(AddFixtureRoot, "generic");
        string second = Replay(GetLowFixtureRoot, "generic");
        string intent = Replay(AddFixtureRoot with { ModuleName = "alternate_add" }, "generic");
        string target = Replay(AddFixtureRoot, "alternate");
        string sameRequestFreshRun = Replay(AddFixtureRoot, "generic");
        if (new HashSet<string> { first, second, intent, target }.Count != 4 ||
            first != sameRequestFreshRun || bindings[0].RunId == bindings[4].RunId || Sha(capture) != pin)
            throw new InvalidOperationException("Request replay is unstable or aliases another request.");

        Refuse(() => bindingSession.Verify(bindings[0], "capture-run-stale", bindings[0].RequestBytes),
            "stale run binding");
        Refuse(() => bindingSession.Verify(bindings[0] with { RunId = bindings[4].RunId },
                bindings[4].RunId, bindings[0].RequestBytes), "relabelled same-request run binding");
        Refuse(() => bindingSession.Verify(bindings[0], bindings[0].RunId, bindings[1].RequestBytes),
            "cross-request replay");
        byte[] changedRequest = [.. bindings[0].RequestBytes, (byte)' '];
        Refuse(() => bindingSession.Verify(bindings[0], bindings[0].RunId, changedRequest),
            "mutated request bytes");
        Refuse(() => bindingSession.CreateFreshRun(bindings[0].RunId,
                ContextForCapture(capture, AddFixtureRoot)), "duplicate run identity");

        var original = ContextForCapture(capture);
        // Valid JSON with identical semantics must still fail the original byte pin.
        byte[] changed = [.. capture, (byte)' '];
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(changed, pin, original),
            "reused capture with changed raw bytes");
        bindingSession.VerifyCaptureBytes(capture);
        Refuse(() => bindingSession.VerifyCaptureBytes(changed), "mutated frozen capture bytes");
        Console.WriteLine($"Capture reuse PASS capture={pin} snapshotWire={snapshotPin} " +
            $"companionSnapshot={companionSnapshotPin} requests={first},{second},{intent},{target}; " +
            $"freshRunRequest={sameRequestFreshRun} distinctRunIds=true DiagnosticOnly/NotAdmitted");
    }

    private static void RunSyntheticGetLowFixture(byte[] helper, byte[] reference)
    {
        byte[] source = "namespace Captured { public static class Logic { public static byte GetLow(ushort value) => (byte)(value & 0x00ff); } }"u8.ToArray();
        byte[] capture = MakeCapture(source, helper, reference, sourceShaOverride: null, targetFramework: "net11.0");
        string captureSha = Sha(capture);
        CoreHlsRequestInputV2 context = ContextForCapture(capture, GetLowFixtureRoot);
        var adapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, captureSha, context);
        using (JsonDocument request = JsonDocument.Parse(adapted.RequestBytes))
        {
            JsonElement root = request.RootElement;
            JsonElement selected = root.GetProperty("root");
            JsonElement intent = root.GetProperty("intent");
            JsonElement identity = root.GetProperty("sourceIdentity");
            if (selected.GetProperty("metadataType").GetString() != "Captured.Logic" ||
                selected.GetProperty("member").GetString() != "GetLow" ||
                !selected.GetProperty("parameterTypes").EnumerateArray().Select(x => x.GetString())
                    .SequenceEqual(new[] { "System.UInt16" }) ||
                selected.GetProperty("returnType").GetString() != "System.Byte" ||
                intent.GetProperty("moduleName").GetString() != "synthetic_get_low" ||
                intent.GetProperty("semanticId").GetString() != "synthetic-get-low-u16-u8" ||
                intent.GetProperty("resultWidth").GetInt32() != 8 ||
                intent.GetProperty("signedness").GetString() != "unsigned" ||
                intent.GetProperty("overflow").GetString() != "wrap" ||
                adapted.Artifact.UpstreamCaptureSha256 != captureSha ||
                root.GetProperty("captureSha256").GetString() != captureSha ||
                identity.GetProperty("repository").GetString() != "fixture/repo" ||
                identity.GetProperty("commit").GetString() != "0123456789abcdef0123456789abcdef01234567")
                throw new InvalidOperationException("Synthetic GetLow capture did not preserve the exact selector, typed intent, capture hash, or fixture-only identity.");
        }

        AssertUnadmittedContext(CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, captureSha,
                context with { Root = new("Captured.Logic", "Add", ["System.UInt32", "System.UInt32"], "System.UInt32") }),
            "Add", 8, "unsigned", "mismatched selector");
        AssertUnadmittedContext(CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, captureSha,
                context with { Intent = context.Intent with { ResultWidth = 16 } }),
            "GetLow", 16, "unsigned", "mismatched result width");
        AssertUnadmittedContext(CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(capture, captureSha,
                context with { Intent = context.Intent with { Signedness = "signed" } }),
            "GetLow", 8, "signed", "mismatched signedness");
        Console.WriteLine("HB synthetic GetLow(ushort)->byte context PASS; caller selector/intent are preserved as CandidateOnly/NotAdmitted, with no Core-admission, provenance, or Csc-consumption claim.");
    }

    private static void AssertUnadmittedContext(
        (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) adapted,
        string expectedMember, int expectedWidth, string expectedSignedness, string label)
    {
        using JsonDocument request = JsonDocument.Parse(adapted.RequestBytes);
        if (adapted.Artifact.Status != "CandidateOnly" || adapted.Artifact.Admission != "NotAdmitted" ||
            adapted.Artifact.Root.Member != expectedMember || adapted.Artifact.Intent.ResultWidth != expectedWidth ||
            adapted.Artifact.Intent.Signedness != expectedSignedness ||
            request.RootElement.GetProperty("root").GetProperty("member").GetString() != expectedMember ||
            request.RootElement.GetProperty("intent").GetProperty("resultWidth").GetInt32() != expectedWidth ||
            request.RootElement.GetProperty("intent").GetProperty("signedness").GetString() != expectedSignedness)
            throw new InvalidOperationException($"HB adapter did not faithfully preserve the caller-owned {label} as CandidateOnly/NotAdmitted.");
    }

    private static CoreHlsRequestInputV2 ApplySemanticContext(CoreHlsRequestInputV2 context, byte[] requestBytes)
    {
        using JsonDocument doc = JsonDocument.Parse(requestBytes);
        JsonElement root = doc.RootElement, selector = root.GetProperty("root"), intent = root.GetProperty("intent");
        JsonElement target = root.GetProperty("target"), toolchain = root.GetProperty("toolchain");
        JsonElement identity = root.GetProperty("sourceIdentity");
        return context with
        {
            Root = new(selector.GetProperty("metadataType").GetString()!, selector.GetProperty("member").GetString()!,
                selector.GetProperty("parameterTypes").EnumerateArray().Select(value => value.GetString()!).ToArray(),
                selector.GetProperty("returnType").GetString()!, selector.GetProperty("genericArity").GetInt32()),
            Intent = new(intent.GetProperty("moduleName").GetString()!, intent.GetProperty("semanticId").GetString()!,
                intent.GetProperty("resultWidth").GetInt32(), intent.GetProperty("signedness").GetString()!,
                intent.GetProperty("overflow").GetString()!, intent.GetProperty("latencyCycles").GetInt32(),
                intent.GetProperty("initiationInterval").GetInt32()),
            Target = new(target.GetProperty("name").GetString()!, target.GetProperty("family").GetString()!,
                target.GetProperty("backend").GetString()!),
            Toolchain = new(toolchain.GetProperty("sdkVersion").GetString()!, toolchain.GetProperty("languageVersion").GetString()!,
                toolchain.GetProperty("roslynVersion").GetString()!, toolchain.GetProperty("backendId").GetString()!,
                toolchain.GetProperty("circtExecutablePath").GetString(), toolchain.GetProperty("circtExecutableSha256").GetString()),
            SourceIdentity = new(identity.GetProperty("repository").GetString()!, identity.GetProperty("commit").GetString()!)
        };
    }

    private static CoreHlsProjectNodeInputV1 ReadProjectNode(JsonElement node) => new(
        node.GetProperty("projectId").GetString()!, node.GetProperty("sourceRoot").GetString()!,
        node.GetProperty("assemblyName").GetString()!, node.GetProperty("projectSha256").GetString()!,
        node.GetProperty("targetFramework").GetString()!, node.GetProperty("configuration").GetString()!,
        node.GetProperty("compileItemMode").GetString()!, ReadFiles(node.GetProperty("sources")),
        ReadFiles(node.GetProperty("metadataReferences")), node.GetProperty("defines").EnumerateArray()
            .Select(x => x.GetString()!).ToArray(), node.GetProperty("projectReferences").EnumerateArray()
            .Select(ReadProjectNode).ToArray());

    private static CoreHlsFileV1[] ReadFiles(JsonElement array) => array.EnumerateArray().Select(row =>
        new CoreHlsFileV1(row.GetProperty("path").GetString()!, Convert.FromBase64String(row.GetProperty("base64").GetString()!))).ToArray();

    private static string ComputeSnapshotDigest(string sourcePath, string assemblyName,
        IReadOnlyList<CoreHlsFileV1> sources, IReadOnlyList<CoreHlsFileV1> metadata,
        IReadOnlyList<string> defines, CoreHlsToolchainV1 toolchain, string configuration,
        string targetFramework, string? projectSha256, string coverage, string? compileItemMode)
        => ComputeSnapshotDigest(sourcePath, assemblyName, sources, metadata, defines, toolchain,
            configuration, targetFramework, projectSha256, coverage, compileItemMode, []);

    private static string ComputeSnapshotDigest(string sourcePath, string assemblyName,
        IReadOnlyList<CoreHlsFileV1> sources, IReadOnlyList<CoreHlsFileV1> metadata,
        IReadOnlyList<string> defines, CoreHlsToolchainV1 toolchain, string configuration,
        string targetFramework, string? projectSha256, string coverage, string? compileItemMode,
        IReadOnlyList<CoreHlsProjectNodeInputV1> projectReferences, string? generatorInputsSha256 = null)
    {
        object shape = generatorInputsSha256 is null
            ? new
            {
                Schema = "CircuitWeave/roslyn-compiler-inputs/v3", SourcePath = sourcePath, AssemblyName = assemblyName,
                Sources = sources.Select(file => new { RelativePath = file.Path, Sha256 = Sha(file.Bytes.ToArray()) }),
                Metadata = metadata.Select(file => new { RelativePath = file.Path, Sha256 = Sha(file.Bytes.ToArray()) }),
                Defines = defines, Configuration = configuration, TargetFramework = targetFramework,
                ProjectSha256 = projectSha256, CaptureCoverage = coverage, CompileItemMode = compileItemMode,
                ProjectGraph = projectReferences.Select(ProjectNodeDigestShape),
                CompilerOptions = (configuration == "Debug" ? "Debug" : "Release") + ";deterministic;safe;unchecked;DLL;CSharp15-preview",
                Toolchain = new { toolchain.SdkVersion, toolchain.LanguageVersion,
                    HardwareLanguageProfile = "hwp-scalar-v1", toolchain.BackendId,
                    toolchain.RoslynVersion, CirctVersion = (string?)null }
            }
            : new
            {
                Schema = "CircuitWeave/roslyn-compiler-inputs/v4", SourcePath = sourcePath, AssemblyName = assemblyName,
                Sources = sources.Select(file => new { RelativePath = file.Path, Sha256 = Sha(file.Bytes.ToArray()) }),
                Metadata = metadata.Select(file => new { RelativePath = file.Path, Sha256 = Sha(file.Bytes.ToArray()) }),
                Defines = defines, Configuration = configuration, TargetFramework = targetFramework,
                ProjectSha256 = projectSha256, CaptureCoverage = coverage, CompileItemMode = compileItemMode,
                ProjectGraph = projectReferences.Select(ProjectNodeDigestShape), GeneratorInputsSha256 = generatorInputsSha256,
                CompilerOptions = (configuration == "Debug" ? "Debug" : "Release") + ";deterministic;safe;unchecked;DLL;CSharp15-preview",
                Toolchain = new { toolchain.SdkVersion, toolchain.LanguageVersion,
                    HardwareLanguageProfile = "hwp-scalar-v1", toolchain.BackendId,
                    toolchain.RoslynVersion, CirctVersion = (string?)null }
            };
        string preimage = JsonSerializer.Serialize(shape);
        return Sha(Encoding.UTF8.GetBytes(preimage));
    }

    private static string ComputeGeneratorInputsDigest(JsonElement inputs)
    {
        static object[] Rows(JsonElement parent, string name) => parent.TryGetProperty(name, out JsonElement rows)
            ? rows.EnumerateArray().Select(row => (object)new
                { path = row.GetProperty("path").GetString(), sha256 = row.GetProperty("sha256").GetString() }).ToArray()
            : [];
        var shape = new
        {
            schema = "circuitweave.csharp-hls-generator-inputs/v2",
            analyzers = Rows(inputs, "analyzers"),
            analyzerDependencies = Rows(inputs, "analyzerDependencies"),
            additionalFiles = Rows(inputs, "additionalFiles"),
            analyzerConfigs = Rows(inputs, "analyzerConfigs"),
            embeddedFiles = Rows(inputs, "embeddedFiles")
        };
        byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(shape, new JsonSerializerOptions
            { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        return Sha(canonical);
    }

    private static string ComputeObservedSnapshotDigest(string sourcePath, string assemblyName,
        IReadOnlyList<CoreHlsFileV1> sources, IReadOnlyList<CoreHlsFileV1> metadata,
        IReadOnlyList<string> defines, CoreHlsToolchainV1 toolchain, string configuration,
        string targetFramework, string? projectSha256, string coverage, string? compileItemMode,
        IReadOnlyList<CoreHlsProjectNodeInputV1> projectReferences, string generatorInputsSha256,
        string preGeneratorDigest, JsonElement observation)
    {
        var observed = new
        {
            InputSnapshotSha256 = observation.GetProperty("inputSnapshotSha256").GetString(),
            SandboxRequestSha256 = observation.GetProperty("sandboxRequestSha256").GetString(),
            GeneratedSourceCount = observation.GetProperty("generatedSourceCount").GetInt32(),
            Evidence = observation.GetProperty("evidence").GetString(),
            Execution = observation.GetProperty("execution").GetString()
        };
        string preimage = JsonSerializer.Serialize(new
        {
            Schema = "CircuitWeave/roslyn-compiler-inputs/v6", InputSnapshotSha256 = preGeneratorDigest,
            SourcePath = sourcePath, AssemblyName = assemblyName,
            Sources = sources.Select(file => new { RelativePath = file.Path, Sha256 = Sha(file.Bytes.ToArray()) }),
            Metadata = metadata.Select(file => new { RelativePath = file.Path, Sha256 = Sha(file.Bytes.ToArray()) }),
            Defines = defines, Configuration = configuration, TargetFramework = targetFramework,
            ProjectSha256 = projectSha256, CaptureCoverage = coverage, CompileItemMode = compileItemMode,
            ProjectGraph = projectReferences.Select(ProjectNodeDigestShape),
            GeneratedSources = Array.Empty<object>(), GeneratorInputsSha256 = generatorInputsSha256,
            GeneratorObservation = observed,
            CompilerOptions = (configuration == "Debug" ? "Debug" : "Release") + ";deterministic;safe;unchecked;DLL;CSharp15-preview",
            Toolchain = new { toolchain.SdkVersion, toolchain.LanguageVersion,
                HardwareLanguageProfile = "hwp-scalar-v1", toolchain.BackendId,
                toolchain.RoslynVersion, CirctVersion = (string?)null }
        });
        return Sha(Encoding.UTF8.GetBytes(preimage));
    }

    private static object ProjectNodeDigestShape(CoreHlsProjectNodeInputV1 node) => new
    {
        node.ProjectId, node.AssemblyName, node.ProjectSha256, node.TargetFramework, node.Configuration,
        node.Defines,
        Sources = node.Sources.Select(file => new { Path = file.Path, Sha256 = Sha(file.Bytes.ToArray()) }),
        MetadataReferences = node.MetadataReferences.Select(file => new { Path = file.Path, Sha256 = Sha(file.Bytes.ToArray()) }),
        ProjectReferences = node.ProjectReferences.Select(ProjectNodeDigestShape)
    };

    private static byte[] MakeGraphCapture(byte[] source, byte[] helper, byte[] reference)
    {
        JsonObject capture = JsonNode.Parse(MakeCapture(source, helper, reference, null, "net11.0"))!.AsObject();
        byte[] libSource = "namespace Captured.Lib { public static class Identity { public static uint Pass(uint x) => x; } }"u8.ToArray();
        capture["snapshot"]!["projectReferences"] = JsonSerializer.SerializeToNode(new[]
        {
            new
            {
                projectId = "p-fixture-lib", sourceRoot = "C:/capture/project/lib", assemblyName = "CapturedLib",
                projectSha256 = new string('b', 64), targetFramework = "net11.0", configuration = "Debug",
                compileItemMode = "ExplicitIncludes",
                sources = new[] { new { path = "Lib.cs", sha256 = Sha(libSource), @base64 = Convert.ToBase64String(libSource) } },
                metadataReferences = new[] { new { path = "refs/net11.0/core.dll", sha256 = Sha(reference), @base64 = Convert.ToBase64String(reference) } },
                defines = new[] { "DEBUG" }, projectReferences = Array.Empty<object>()
            }
        });
        return JsonSerializer.SerializeToUtf8Bytes(capture);
    }

    private static byte[] AddObservedGeneratorInputs(byte[] captureBytes)
    {
        JsonObject capture = JsonNode.Parse(captureBytes)!.AsObject();
        byte[] additional = "name = value"u8.ToArray();
        capture["snapshot"]!["generatorInputs"] = MakeGeneratorInputs(additional);
        capture["snapshot"]!["generatedSources"] = new JsonArray();
        string preGeneratorDigest;
        using (JsonDocument context = JsonDocument.Parse(ContextForCapture(JsonSerializer.SerializeToUtf8Bytes(capture)).CanonicalCompanionJson))
            preGeneratorDigest = context.RootElement.GetProperty("snapshotSha256").GetString()!;
        capture["snapshot"]!["generatorObservation"] = MakeGeneratorObservation(preGeneratorDigest);
        return JsonSerializer.SerializeToUtf8Bytes(capture);
    }

    private static byte[] AddObservedProjectNodeGeneratorInputs(byte[] captureBytes)
    {
        JsonObject capture = JsonNode.Parse(captureBytes)!.AsObject();
        byte[] additional = "node = value"u8.ToArray();
        JsonObject node = capture["snapshot"]!["projectReferences"]![0]!.AsObject();
        node["generatorInputs"] = MakeGeneratorInputs(additional);
        node["generatedSources"] = new JsonArray();
        node["generatorObservation"] = MakeGeneratorObservation();
        capture["snapshot"]!["generatedSources"] = new JsonArray();
        return JsonSerializer.SerializeToUtf8Bytes(capture);
    }

    private static JsonObject MakeGeneratorInputs(byte[] additional)
    {
        var row = new JsonObject
        {
            ["path"] = "additional/config.txt", ["sha256"] = Sha(additional),
            ["base64"] = Convert.ToBase64String(additional)
        };
        return new JsonObject
        {
            ["analyzers"] = new JsonArray(), ["additionalFiles"] = new JsonArray(row),
            ["analyzerConfigs"] = new JsonArray(), ["embeddedFiles"] = new JsonArray(),
            ["analyzerDependencies"] = new JsonArray()
        };
    }

    private static JsonObject MakeNuGetBuildEffectProfile() => new()
    {
        ["schema"] = "circuitweave.csharp-hls-nuget-build-effects/v1",
        ["profileId"] = "microsoft-codeanalysis-analyzers-no-added-inputs-v1",
        ["packages"] = new JsonArray(new JsonObject
        {
            ["packageId"] = "Microsoft.CodeAnalysis.Analyzers", ["packageVersion"] = "5.9.0",
            ["archiveSha256"] = "3a1ff7ec1de65781d47c9c60742f7163a4e9ce9c09c701cd8202ded9a20d4995",
            ["archiveSha512"] = "ktyaB3RA4bupvge2hEB02C8aezUvLXT/JXC5Mn4O7iFGRsp4d2+em4Vt/l+rl1GGB018oZZ3uv9xJjNXqzRFwQ==",
            ["propsSha256"] = "d25190a84a35458f89cf84cec195300b240062949de184bcee55fb17991b4f23",
            ["targetsSha256"] = "235e78ad1fc681ae0d8fe9da3e748a66339914c7be31a6aa39e86e51d22747ba"
        }),
        ["ruleVersionProperties"] = RuleVersionProperties(),
        ["treatWarningsAsErrors"] = "false", ["skipGlobalAnalyzerConfigForPackage"] = "",
        ["skipAddAllResxFilesAsAdditionalFiles"] = "", ["embeddedResourceCount"] = 0,
        ["status"] = "NoAdditionalInputs", ["addedAnalyzerConfigPaths"] = new JsonArray(),
        ["addedAdditionalFilePaths"] = new JsonArray()
    };

    private static JsonArray RuleVersionProperties() => new(new[]
    {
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
    }.Select(name => (JsonNode?)new JsonObject { ["name"] = name, ["value"] = "" }).ToArray());

    private static JsonObject MakeGeneratorObservation(string inputSnapshotSha256 = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc") => new()
    {
        ["inputSnapshotSha256"] = inputSnapshotSha256,
        ["sandboxRequestSha256"] = new string('d', 64),
        ["generatedSourceCount"] = 0, ["evidence"] = "StructuralOnly", ["execution"] = "NotEstablished"
    };

    private static void SetNodeCompilerProfile(JsonArray nodes)
    {
        foreach (JsonObject node in nodes.Cast<JsonObject>())
        {
            node["nullableMode"] = "enable";
            node["implicitUsingsMode"] = "disable";
            if (node["projectReferences"] is JsonArray children) SetNodeCompilerProfile(children);
        }
    }

    private static byte[] MakeCapture(byte[] source, byte[] helper, byte[] reference,
        string? sourceShaOverride, string targetFramework, string? snapshotTargetFramework = null)
    {
        string sourceSha = sourceShaOverride ?? Sha(source);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = CoreHlsSdkProjectCaptureAdapterV1.Schema,
            status = CoreHlsSdkProjectCaptureAdapterV1.CapturedStatus,
            coverage = "ProjectEvaluated", targetFramework, configuration = "Debug", sdkVersion = "11.0.100",
            projectSha256 = new string('a', 64),
            snapshot = new
            {
                coverage = "ProjectEvaluated", assemblyName = "CapturedProject", primarySourcePath = "src/Logic.cs",
                sources = new[]
                {
                    new { path = "src/Logic.cs", sha256 = sourceSha, @base64 = Convert.ToBase64String(source) },
                    new { path = "src/Helper.cs", sha256 = Sha(helper), @base64 = Convert.ToBase64String(helper) }
                },
                metadataReferences = new[]
                { new { path = "refs/net11.0/core.dll", sha256 = Sha(reference), @base64 = Convert.ToBase64String(reference) } },
                defines = new[] { "DEBUG", "HLS_SMOKE" }, sourceRoot = "C:/capture/project",
                targetFramework = snapshotTargetFramework ?? targetFramework,
                projectSha256 = new string('a', 64), compileItemMode = "ExplicitIncludes"
            }
        }, options);
    }

    private static void Refuse(Action action, string label)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        catch (JsonException) { return; }
        throw new InvalidOperationException("Project capture adapter accepted " + label + ".");
    }

    private static void RefuseCaptureObject(JsonObject capture, string label)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(capture);
        Refuse(() => CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(bytes, Sha(bytes), ContextForCapture(bytes)), label);
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static JsonArray SyntheticFrameworkReferenceRows()
    {
        JsonArray rows = [];
        for (int index = 0; index < 113; index++)
        {
            byte[] bytes = new byte[index == 112 ? 33736 : 33660];
            bytes[0] = (byte)(index + 1);
            rows.Add(new JsonObject
            {
                ["path"] = $"refs/netstandard2.0/reference{index:D3}.dll",
                ["sha256"] = Sha(bytes), ["base64"] = Convert.ToBase64String(bytes)
            });
        }
        return rows;
    }

    private static string FrameworkReferenceClosureSha256(JsonArray rows)
    {
        StringBuilder canonical = new("CircuitWeave/csharp-hls-framework-reference-closure/v1\n");
        foreach (JsonObject row in rows.Select(value => value!.AsObject()).OrderBy(value => value["path"]!.GetValue<string>(), StringComparer.Ordinal))
        {
            string path = row["path"]!.GetValue<string>();
            canonical.Append(path).Append('\n').Append(row["sha256"]!.GetValue<string>().ToLowerInvariant()).Append('\n');
        }
        return Sha(Encoding.UTF8.GetBytes(canonical.ToString()));
    }
}
#endif
