#if HARDWAREBRIDGE_TESTS
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
                    CoreCSharpHlsRequestV2.SchemaWithGeneratorAttestations ||
                signedSnapshot.GetProperty("generatorAttestation").GetProperty("keyId").GetString() !=
                    captureDocument.RootElement.GetProperty("snapshot").GetProperty("generatorAttestation").GetProperty("keyId").GetString() ||
                signedSnapshot.GetProperty("generatorObservation").GetProperty("generatedSourceCount").GetInt32() != 0 ||
                signedAdapted.Artifact.UpstreamCaptureSha256 != pin.ToLowerInvariant())
                throw new InvalidOperationException("Live signed capture was not preserved in Core request v9.");
            if (Environment.GetEnvironmentVariable("HB_CORE_HLS_PROJECT_REQUEST_OUT") is { Length: > 0 } signedOutput)
            {
                string fullOutput = Path.GetFullPath(signedOutput);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
                File.WriteAllBytes(fullOutput, signedAdapted.RequestBytes);
                File.WriteAllText(fullOutput + ".sha256", signedAdapted.Sha256);
            }
            Console.WriteLine("CORE LIVE SIGNED PROJECT CAPTURE PASS v9 root observation/attestation + capture/request SHA binding");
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
            if (graphRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithProjectGraph ||
                child.GetProperty("projectId").GetString() != "p-fixture-lib" ||
                child.GetProperty("sources")[0].GetProperty("path").GetString() != "Lib.cs" ||
                child.GetProperty("metadataReferences").GetArrayLength() != 1)
                throw new InvalidOperationException("Core project graph capture was not preserved in request v3.");
        }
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
            if (generatorRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithGeneratorObservations ||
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
            inputSnapshotSha256 = new string('c', 64), manifestSha256 = fixtureDigest,
            hostBudgetAttestationSha256 = fixtureDigest, isolationReceiptSha256 = fixtureDigest,
            generatedSourceCount = 0, hostId = "fixture-host", kernelRelease = "fixture-kernel",
            issuedUtc = "2026-11-28T00:00:00Z", signatureBase64 = Convert.ToBase64String(new byte[64])
        });
        byte[] attestedCapture = JsonSerializer.SerializeToUtf8Bytes(attestedCaptureObject);
        var attestedAdapted = CoreHlsSdkProjectCaptureAdapterV1.AdaptAndWrite(attestedCapture,
            Sha(attestedCapture), ContextForCapture(attestedCapture));
        using (JsonDocument attestedRequest = JsonDocument.Parse(attestedAdapted.RequestBytes))
            if (attestedRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithGeneratorAttestations ||
                attestedRequest.RootElement.GetProperty("snapshot").GetProperty("generatorAttestation").GetProperty("keyId").GetString() != "fixture-key")
                throw new InvalidOperationException("Signed v2 capture attestation was not preserved in Core request v9.");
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
            if (graphGeneratorRequest.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithGeneratorObservations ||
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
            if (graphRoot.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithGeneratorAttestations ||
                attestedChild.GetProperty("generatorAttestation").GetProperty("keyId").GetString() != "node-fixture-key" ||
                attestedChild.GetProperty("generatorObservation").GetProperty("generatedSourceCount").GetInt32() != 0)
                throw new InvalidOperationException("Signed ProjectReference capture attestation was not preserved in Core request v9.");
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
        Console.WriteLine("CORE HLS PROJECT CAPTURE ADAPTER PASS direct/v3 graph/v8 observations/v9 root+node attestations + SHA/schema/cancel refusals");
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

    private static CoreHlsRequestInputV2 ContextForCapture(byte[] captureBytes, bool assertObservationInput = false)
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
        string declaration = "public static uint Add(uint a, uint b) => unchecked(a + b);";
        CoreHlsFileV1 selectedSource = sources.SingleOrDefault(file =>
            Encoding.UTF8.GetString(file.Bytes.Span).Contains(declaration, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Project capture adapter fixture root is missing.");
        string selectedSourceText = Encoding.UTF8.GetString(selectedSource.Bytes.Span);
        Match declaringType = Regex.Match(selectedSourceText,
            @"namespace\s+(?<namespace>[A-Za-z_][A-Za-z0-9_.]*)\s*\{\s*public\s+static\s+class\s+(?<type>[A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.CultureInvariant);
        if (!declaringType.Success)
            throw new InvalidOperationException("Project capture adapter fixture root namespace/type could not be identified.");
        string metadataType = declaringType.Groups["namespace"].Value + "." + declaringType.Groups["type"].Value;
        string rootSourcePath = selectedSource.Path;
        int declarationStart = Encoding.UTF8.GetString(selectedSource.Bytes.Span).IndexOf(declaration, StringComparison.Ordinal);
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
                rootId = "adapter-add", assemblyName = assembly, sourcePath = rootSourcePath,
                sourceSha256 = Sha(selectedSource.Bytes.ToArray()), declarationStart, declarationLength = declaration.Length,
                metadataType, member = "Add", memberKind = "method", genericArity = 0,
                parameterTypes = new[] { "System.UInt32", "System.UInt32" }, returnType = "System.UInt32",
                moduleName = "captured_add", semanticId = "captured-add", resultWidth = 32,
                signedness = "unsigned", overflow = "wrap", latencyCycles = 0, initiationInterval = 1
            } }
        });
        return new(assembly, snapshot.GetProperty("sourceRoot").GetString()!, primarySourcePath, sources, references, defines,
            new(metadataType, "Add", ["System.UInt32", "System.UInt32"], "System.UInt32"),
            new("captured_add", "captured-add", 32, "unsigned"), new("test", "generic"), toolchain,
            new("fixture/repo", "0123456789abcdef0123456789abcdef01234567"), companion,
            configuration, targetFramework, coverage, projectSha, compileItemMode,
            snapshot.TryGetProperty("projectReferences", out _) ? projectReferences : null);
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
        capture["snapshot"]!["generatorObservation"] = MakeGeneratorObservation();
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

    private static JsonObject MakeGeneratorObservation() => new()
    {
        ["inputSnapshotSha256"] = new string('c', 64),
        ["sandboxRequestSha256"] = new string('d', 64),
        ["generatedSourceCount"] = 0, ["evidence"] = "StructuralOnly", ["execution"] = "NotEstablished"
    };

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

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
#endif
