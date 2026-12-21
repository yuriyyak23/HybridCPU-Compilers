#if HARDWAREBRIDGE_TESTS
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal static class CoreCSharpHlsRequestV2Tests
{
    private static void CheckPackedContracts(CoreHlsRequestInputV2 input)
    {
        CoreHlsRootV1 root = new CoreHlsRootV1("Example.State", "Step", ["Example.State"], "System.UInt32");
        CoreHlsIntentV1 intent = new CoreHlsIntentV1("step", "step-id", 8, "unsigned", "wrap", 1, 1);
        JsonObject Fixture(int version)
        {
            bool objectState = version == 3;
            JsonObject value = new JsonObject
            {
                ["schema"] = "circuitweave.packed-transition/v" + version,
                ["moduleName"] = "step", ["semanticId"] = "step-id",
                ["clockPort"] = "clk", ["resetPort"] = "rst", ["enablePort"] = "en",
                ["selection"] = new JsonObject
                {
                    ["stateRefKind"] = objectState ? "None" : "Ref",
                    ["methodDocumentationId"] = "M:Example.State.Step(Example.State" + (objectState ? "" : "@") + ")",
                    ["assemblyName"] = input.AssemblyName, ["sourcePath"] = input.PrimarySourcePath,
                    ["sourceSha256"] = Convert.ToHexStringLower(SHA256.HashData(input.Sources[0].Bytes.Span)), ["packedWidth"] = 8, ["stateOrdinal"] = 0,
                    ["fields"] = new JsonArray(new JsonObject { ["fieldName"] = "word", ["leastSignificantBit"] = 0, ["width"] = 8 })
                },
                ["outputPorts"] = new JsonObject { ["word"] = "word_out" }
            };
            if (objectState) value["selection"]!["receiverDomain"] = "NonNullSelectedPaths";
            if (version == 1) value["resetBits"] = "00000000";
            else
            {
                value["resetBits"] = null;
                value["registerControls"] = new JsonObject { ["word"] = new JsonObject { ["resetBits"] = "00000000" } };
            }
            if (objectState) value["returnPort"] = "result";
            return value;
        }
        void Validate(JsonNode node, CoreHlsRootV1 signature) =>
            _ = CoreCSharpHlsRequestV2.Write(input with { Root = signature, Intent = intent, CanonicalCompanionJson = JsonSerializer.SerializeToUtf8Bytes(node) });
        void Refuse(JsonNode node, CoreHlsRootV1 signature, string name)
        {
            try { Validate(node, signature); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Packed contract accepted " + name);
        }
        Validate(Fixture(3), root);
        for (int version = 1; version <= 3; version++)
        {
            CoreHlsRootV1 signature = version == 3 ? root : root with { ReturnType = "System.Void" };
            Validate(Fixture(version), signature);
            Refuse(Fixture(version), signature with { GenericArity = 1 }, "generic arity");
            if (version < 3) Refuse(Fixture(version), root, "non-void legacy return");
            JsonObject missingReset = Fixture(version);
            missingReset.Remove("resetBits");
            Refuse(missingReset, signature, "missing resetBits");
            JsonObject nullReset = Fixture(version);
            nullReset["resetBits"] = null;
            if (version == 1) Refuse(nullReset, signature, "null shared reset");
            if (version > 1)
            {
                JsonObject nullControls = Fixture(version);
                nullControls["registerControls"] = null;
                Refuse(nullControls, signature, "null register controls");
                JsonObject nullField = Fixture(version);
                nullField["selection"]!["fields"]![0] = null;
                Refuse(nullField, signature, "null field");
            }
            JsonObject badReset = Fixture(version);
            badReset["resetBits"] = version == 1 ? "000" : "00000000";
            Refuse(badReset, signature, "contradictory shared reset");
            if (version > 1)
            {
                JsonObject badWidth = Fixture(version);
                badWidth["registerControls"]!["word"]!["resetBits"] = "000";
                Refuse(badWidth, signature, "reset width");
            }
        }
        JsonObject missingReturn = Fixture(3);
        missingReturn.Remove("returnPort");
        Refuse(missingReturn, root, "missing return port");
        JsonObject nullReturn = Fixture(3);
        nullReturn["returnPort"] = null;
        Refuse(nullReturn, root, "null return port");
        JsonObject duplicateReturn = Fixture(3);
        duplicateReturn["returnPort"] = "word_out";
        Refuse(duplicateReturn, root, "duplicate return port");
        Refuse(Fixture(3), root with { ReturnType = "System.Void" }, "void return with port");
        foreach ((string? module, string? semantic) in new[] { ("bad.name", "step-id"), ("step", "invalid id"), ("step", new string('a', 129)) })
        {
            JsonObject invalid = Fixture(3);
            invalid["moduleName"] = module;
            invalid["semanticId"] = semantic;
            bool refused = false;
            try { _ = CoreCSharpHlsRequestV2.Write(input with { Root = root,
                Intent = intent with { ModuleName = module, SemanticId = semantic },
                CanonicalCompanionJson = JsonSerializer.SerializeToUtf8Bytes(invalid) }); }
            catch (InvalidDataException) { refused = true; }
            if (!refused) throw new InvalidOperationException("Packed contract accepted invalid module or semantic identity.");
        }
        Console.WriteLine("Packed v1/v2/v3 contract validation PASS; reset/return/arity mutations refused.");
    }
    private static void CheckGeneratorRows(CoreHlsRequestInputV2 input, CoreHlsGeneratorAttestationInputV1 fixture)
    {
        // Codec only. Reuse the shape fixture above, with no signing or admission claim.
        static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
        byte[] analyzer = "test analyzer"u8.ToArray(), generated = "class Generated {}"u8.ToArray();
        string path = $"generated/{Sha(analyzer)[..16]}/{Sha("Example.Generator"u8.ToArray())[..16]}/Output.cs";
        CoreHlsGeneratedSourceInputV1 output = new CoreHlsGeneratedSourceInputV1(path, "Output.cs", "Example.Generator",
            "analyzers/test.dll", Sha(analyzer), Sha(generated), fixture.InputSnapshotSha256,
            fixture.RequestDigest, "StructuralOnly", "NotEstablished");
        CoreHlsGeneratorInputsInputV1 inputs = new CoreHlsGeneratorInputsInputV1([new(output.AnalyzerPath, analyzer)], [], [], []);
        CoreHlsGeneratorAttestationInputV1 result = fixture with { GeneratedSourceCount = 1 };
        CoreHlsRequestInputV2 request = input with { Sources = [.. input.Sources, new(path, generated)], GeneratorInputs = inputs,
            GeneratedSources = [output], GeneratorAttestation = result };
        _ = CoreCSharpHlsRequestV2.Write(request);
        static void Reject(CoreHlsRequestInputV2 candidate)
        {
            try { CoreCSharpHlsRequestV2.Write(candidate); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Invalid per-node generator provenance was accepted.");
        }
        Reject(request with { GeneratedSources = [output with { Sha256 = Sha(analyzer) }] });
        Reject(request with { GeneratorAttestation = fixture });
        Reject(request with { GeneratorAttestation = result with { Schema = "unknown" } });
        Reject(request with { GeneratorInputs = inputs with { Analyzers = [new(output.AnalyzerPath, generated)] } });
        Reject(request with { GeneratorObservation = new(fixture.InputSnapshotSha256, fixture.RequestDigest,
            1, "StructuralOnly", "NotEstablished") });
        CoreHlsFileV1[] refs = new[] { new CoreHlsFileV1("refs/net11.0/reference.dll", analyzer) };
        CoreHlsProjectNodeInputV1 child = new CoreHlsProjectNodeInputV1("child", "C:/fixture/child", "Example.Child",
            Sha(analyzer), "net11.0", "Release", "SdkDefaults", [new(path, generated)], refs,
            ["RELEASE"], [], inputs, [output], null, result);
        CoreHlsRequestInputV2 project = input with { Coverage = "ProjectEvaluated", Configuration = "Release",
            TargetFramework = "net11.0", CompileItemMode = "SdkDefaults", ProjectSha256 = Sha(generated),
            MetadataReferences = refs, Defines = ["RELEASE"], ProjectReferences = [child] };
        _ = CoreCSharpHlsRequestV2.Write(project);
        CoreHlsGeneratorInputsInputV1 extraFiles = new CoreHlsGeneratorInputsInputV1([], [new("additional/empty.txt", Array.Empty<byte>())], [], []);
        _ = CoreCSharpHlsRequestV2.Write(project with { GeneratorInputs = extraFiles });
        Reject(project with { GeneratorInputs = extraFiles with
            { AdditionalFiles = [new("additional/z", analyzer), new("additional/a", analyzer)] } });
        CoreHlsRequestInputV2 profile = project with { ProjectReferences = [], CaptureSha256 = Sha(analyzer),
            NullableMode = "enable", ImplicitUsingsMode = "enable" };
        Reject(profile);
        _ = CoreCSharpHlsRequestV2.Write(profile with
            { Sources = [.. profile.Sources, new("sdk-generated/App.GlobalUsings.g.cs", "global using System;"u8.ToArray())] });
        Reject(project with { ProjectReferences = [child with { GeneratorAttestation =
            result with { RequestDigest = Sha(generated) } }] });
        List<CoreHlsProjectNodeInputV1> cycle = new List<CoreHlsProjectNodeInputV1>();
        cycle.Add(child with { ProjectReferences = cycle });
        Reject(project with { ProjectReferences = cycle });
        Console.WriteLine("Root and ProjectReference generator wire checks PASS");
    }

    public static void Run(bool snapshotOnly = false, bool workspaceOnly = false)
    {
        byte[] source = "namespace GoldenShape { public static class Words { public static uint AddWord(uint a, uint b) => unchecked(a + b); } }"u8.ToArray();
        byte[] companionSource = "namespace GoldenShape { internal static class Supplement { internal const int Marker = 0; } }"u8.ToArray();
        byte[] reference = File.ReadAllBytes(typeof(object).Assembly.Location);
        const string assembly = "CW_INT06_TestOnly_GoldenShapes";
        const string sourcePath = "owned/Words.cs";
        CoreHlsFileV1[] sources = new[] { new CoreHlsFileV1(sourcePath, source), new CoreHlsFileV1("owned/Supplement.cs", companionSource) };
        CoreHlsFileV1[] references = new[] { new CoreHlsFileV1("refs/core.dll", reference) };
        var defines = Array.Empty<string>();
        CoreHlsToolchainV1 toolchain = new CoreHlsToolchainV1("11.0.100", "15.0", "5.12.0.0");
        string snapshotDigest = ComputeCoreSnapshotDigest(sourcePath, assembly, sources, references, defines, toolchain,
            "ExplicitFilesOnly", "unspecified", null, "ExplicitFilesOnly", null);
        const string declaration = "public static uint AddWord(uint a, uint b) => unchecked(a + b);";
        int declarationStart = Encoding.UTF8.GetString(source).IndexOf(declaration, StringComparison.Ordinal);
        if (declarationStart < 0) throw new InvalidOperationException("Fixture root declaration is missing.");
        byte[] companion = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = "circuitweave.csharp-hls-companions/v1", profileId = "hwp-scalar-v1", snapshotSha256 = snapshotDigest,
            roots = new[] { new
            {
                rootId = "fixture-addword", assemblyName = assembly, sourcePath,
                sourceSha256 = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant(),
                declarationStart, declarationLength = declaration.Length,
                metadataType = "GoldenShape.Words", member = "AddWord", memberKind = "method", genericArity = 0,
                parameterTypes = new[] { "System.UInt32", "System.UInt32" }, returnType = "System.UInt32",
                moduleName = "test_AddWord", semanticId = "test-only-AddWord", resultWidth = 32,
                signedness = "unsigned", overflow = "wrap", latencyCycles = 0, initiationInterval = 1
            } }
        });
        CoreHlsRequestInputV2 input = new CoreHlsRequestInputV2(assembly, "C:/fixture/project", sourcePath, sources, references, defines,
            new("GoldenShape.Words", "AddWord", ["System.UInt32", "System.UInt32"], "System.UInt32"),
            new("test_AddWord", "test-only-AddWord", 32, "unsigned"),
            new("test-target", "generic"), toolchain,
            new("fixture/repo", "0123456789abcdef0123456789abcdef01234567"), companion);
        if (snapshotOnly || workspaceOnly)
        {
            RunSnapshotStoreChecks(input, source, reference, companion, snapshotOnly: true, workspaceOnly: workspaceOnly);
            return;
        }
        CheckPackedContracts(input);
        (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) written = CoreCSharpHlsRequestV2.Write(input);
        (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) linuxPinned = CoreCSharpHlsRequestV2.Write(input with
        {
            Toolchain = toolchain with
            {
                CirctExecutablePath = "/opt/cw/firtool",
                CirctExecutableSha256 = new string('a', 64)
            }
        });
        using (JsonDocument linuxPinnedJson = JsonDocument.Parse(linuxPinned.RequestBytes))
            if (linuxPinnedJson.RootElement.GetProperty("toolchain").GetProperty("circtExecutablePath").GetString() != "/opt/cw/firtool")
                throw new InvalidOperationException("Portable Linux CIRCT executable path was not preserved.");
        bool relativeCirctPathRefused = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input with
            { Toolchain = toolchain with { CirctExecutablePath = "tools/firtool", CirctExecutableSha256 = new string('a', 64) } }); }
        catch (InvalidDataException) { relativeCirctPathRefused = true; }
        if (!relativeCirctPathRefused) throw new InvalidOperationException("Relative CIRCT executable path was accepted.");
        if (written.RequestBytes.Length > CoreCSharpHlsRequestV2.MaxRequestBytes ||
            written.Sha256 != Convert.ToHexString(SHA256.HashData(written.RequestBytes)).ToLowerInvariant() ||
            written.Artifact.Status != "CandidateOnly" || written.Artifact.Admission != "NotAdmitted")
            throw new InvalidOperationException("Core HLS request positive serialization invariant failed.");
        string digestFixture = new string('a', 64);
        CoreHlsGeneratorAttestationInputV1 signedAttestation = new CoreHlsGeneratorAttestationInputV1(
            "circuitweave.roslyn-generator-execution-attestation/v1", "fixture-key",
            digestFixture, digestFixture, digestFixture, digestFixture, digestFixture, digestFixture,
            0, "fixture-host", "fixture-kernel", "2026-11-28T00:00:00Z", Convert.ToBase64String(new byte[64]));
        (byte[] RequestBytes, string Sha256, CoreHlsRequestArtifactV2 Artifact) signedRequest = CoreCSharpHlsRequestV2.Write(input with
        {
            GeneratorObservation = new(digestFixture, digestFixture, 0, "StructuralOnly", "NotEstablished"),
            GeneratorAttestation = signedAttestation
        });
        using (JsonDocument signedJson = JsonDocument.Parse(signedRequest.RequestBytes))
            if (signedRequest.Artifact.Schema != CoreCSharpHlsRequestV2.SchemaWithGeneratorAttestations ||
                signedJson.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithGeneratorAttestations ||
                signedJson.RootElement.GetProperty("snapshot").GetProperty("generatorAttestation").GetProperty("keyId").GetString() != "fixture-key")
                throw new InvalidOperationException("Signed generator attestation was not preserved in request schema v9.");
        CheckGeneratorRows(input, signedAttestation);
        using (JsonDocument json = JsonDocument.Parse(written.RequestBytes))
        {
            JsonElement root = json.RootElement;
            if (root.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.Schema ||
                root.GetProperty("snapshot").GetProperty("sources").GetArrayLength() != 2 ||
                root.GetProperty("snapshot").GetProperty("sources")[0].GetProperty("path").GetString() != sourcePath ||
                root.GetProperty("snapshot").GetProperty("sourceRoot").GetString() != "C:/fixture/project" ||
                root.GetProperty("snapshot").GetProperty("targetFramework").GetString() != "unspecified" ||
                root.GetProperty("snapshot").GetProperty("projectSha256").ValueKind != JsonValueKind.Null ||
                root.GetProperty("snapshot").GetProperty("compileItemMode").ValueKind != JsonValueKind.Null ||
                root.GetProperty("toolchain").GetProperty("sdkVersion").GetString() != toolchain.SdkVersion ||
                root.GetProperty("sourceIdentity").GetProperty("commit").GetString() != "0123456789abcdef0123456789abcdef01234567" ||
                root.GetProperty("companion").GetProperty("sha256").GetString() != Convert.ToHexString(SHA256.HashData(companion)).ToLowerInvariant() ||
                !root.EnumerateObject().Select(p => p.Name).SequenceEqual(
                    new[] { "schemaVersion", "profileId", "configuration", "snapshot", "root", "intent", "target", "toolchain", "sourceIdentity", "companion" }) ||
                !root.GetProperty("snapshot").EnumerateObject().Select(p => p.Name).SequenceEqual(
                    new[] { "coverage", "assemblyName", "primarySourcePath", "sources", "metadataReferences", "defines", "sourceRoot", "targetFramework", "projectSha256", "compileItemMode" }))
                throw new InvalidOperationException("Core HLS request wire fields differ from the observed Core v2 contract.");
        }
        string emitted = Environment.GetEnvironmentVariable("HB_CORE_HLS_REQUEST_OUT") ?? Path.Combine(Path.GetTempPath(), "hb-core-hls-request-v2.json");
        File.WriteAllBytes(emitted, written.RequestBytes);
        File.WriteAllText(emitted + ".sha256", written.Sha256);
        CoreHlsRequestInputV2 badPath = input with { Sources = [new("../escape.cs", source)], PrimarySourcePath = "../escape.cs" };
        bool traversalRefused = false;
        try { _ = CoreCSharpHlsRequestV2.Write(badPath); } catch (InvalidDataException) { traversalRefused = true; }
        if (!traversalRefused) throw new InvalidOperationException("Traversal path was accepted.");
        bool normalizationRefused = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input with
            { PrimarySourcePath = "owned/cafe\u0301.cs", Sources = [new("owned/cafe\u0301.cs", source)] }); }
        catch (InvalidDataException) { normalizationRefused = true; }
        if (!normalizationRefused) throw new InvalidOperationException("Non-NFC virtual path was accepted.");
        bool primaryCaseMismatchRefused = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input with { PrimarySourcePath = "OWNED/Words.cs" }); }
        catch (InvalidDataException) { primaryCaseMismatchRefused = true; }
        if (!primaryCaseMismatchRefused) throw new InvalidOperationException("Case-mismatched primary source path was accepted.");
        bool bomRefused = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input with
            { Sources = [new(sourcePath, new byte[] { 0xef, 0xbb, 0xbf }.Concat(source).ToArray())] }); }
        catch (InvalidDataException) { bomRefused = true; }
        if (!bomRefused) throw new InvalidOperationException("UTF-8 BOM source was accepted.");
        bool unorderedDefinesRefused = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input with { Defines = ["ZED", "ALPHA"] }); }
        catch (InvalidDataException) { unorderedDefinesRefused = true; }
        if (!unorderedDefinesRefused) throw new InvalidOperationException("Unsorted Core define list was accepted.");
        bool collisionRefused = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input with { MetadataReferences = [new("owned/Words.cs", reference)] }); }
        catch (InvalidDataException) { collisionRefused = true; }
        if (!collisionRefused) throw new InvalidOperationException("Core HLS request serializer accepted cross-role path collision.");
        bool oversizedRefused = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input with { Sources = [new(sourcePath, new byte[4 * 1024 * 1024 + 1])] }); }
        catch (InvalidDataException) { oversizedRefused = true; }
        if (!oversizedRefused) throw new InvalidOperationException("Oversized source was accepted.");
        bool fileCountRefused = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input with
            { Sources = Enumerable.Range(0, 2049).Select(i => new CoreHlsFileV1($"owned/S{i}.cs", source)).ToArray() }); }
        catch (InvalidDataException) { fileCountRefused = true; }
        if (!fileCountRefused) throw new InvalidOperationException("Source count above Core's 2048 bound was accepted.");
        using CancellationTokenSource cancelled = new CancellationTokenSource(); cancelled.Cancel();
        bool cancellationObserved = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input, cancelled.Token); } catch (OperationCanceledException) { cancellationObserved = true; }
        if (!cancellationObserved) throw new InvalidOperationException("Pre-cancelled request was processed.");
        RunSnapshotStoreChecks(input, source, reference, companion);
        Console.WriteLine("CORE C# HLS REQUEST V2 PASS positive + traversal/collision/size/cancel refusals");
    }

    private static void RunSnapshotStoreChecks(CoreHlsRequestInputV2 semanticContext,
        byte[] source, byte[] reference, byte[] originalCompanion, bool snapshotOnly = false, bool workspaceOnly = false)
    {
        CoreHlsFileV1[] capturedSources = semanticContext.Sources.ToArray();
        CoreHlsFileV1[] capturedReferences =
            [new("refs/net11.0/core.dll", reference)];
        string projectSha = new string('b', 64);
        string[] defines = ["RELEASE"];
        string snapshotDigest = ComputeCoreSnapshotDigest(semanticContext.PrimarySourcePath,
            semanticContext.AssemblyName, capturedSources, capturedReferences, defines,
            semanticContext.Toolchain, "Release", "net11.0", projectSha,
            "ProjectEvaluated", "ExplicitIncludes");
        JsonNode companionNode = JsonNode.Parse(originalCompanion) ??
            throw new InvalidOperationException("Snapshot store companion fixture is invalid.");
        companionNode["snapshotSha256"] = snapshotDigest;
        byte[] companion = JsonSerializer.SerializeToUtf8Bytes(companionNode);
        var capture = new
        {
            schemaVersion = CoreHlsSdkProjectCaptureAdapterV1.Schema,
            status = CoreHlsSdkProjectCaptureAdapterV1.CapturedStatus,
            coverage = "ProjectEvaluated",
            targetFramework = "net11.0",
            configuration = "Release",
            sdkVersion = semanticContext.Toolchain.SdkVersion,
            projectSha256 = projectSha,
            snapshot = new
            {
                coverage = "ProjectEvaluated",
                assemblyName = semanticContext.AssemblyName,
                primarySourcePath = semanticContext.PrimarySourcePath,
                sources = capturedSources.Select(file => new
                {
                    path = file.Path,
                    sha256 = Convert.ToHexString(SHA256.HashData(file.Bytes.Span)).ToLowerInvariant(),
                    base64 = Convert.ToBase64String(file.Bytes.Span)
                }).ToArray(),
                metadataReferences = capturedReferences.Select(file => new
                {
                    path = file.Path,
                    sha256 = Convert.ToHexString(SHA256.HashData(file.Bytes.Span)).ToLowerInvariant(),
                    base64 = Convert.ToBase64String(file.Bytes.Span)
                }).ToArray(),
                defines,
                sourceRoot = "C:/fixture/project",
                targetFramework = "net11.0",
                projectSha256 = projectSha,
                compileItemMode = "ExplicitIncludes"
            }
        };
        byte[] captureBytes = JsonSerializer.SerializeToUtf8Bytes(capture);
        string captureSha = Convert.ToHexString(SHA256.HashData(captureBytes)).ToLowerInvariant();
        CoreHlsRequestInputV2 context = semanticContext with { CanonicalCompanionJson = companion };

        if (workspaceOnly)
        {
            CheckWorkspace(context, captureBytes, captureSha);
            return;
        }
        using CoreHlsSnapshotStoreV1 store = new CoreHlsSnapshotStoreV1(capacity: 1);
        CoreHlsCompilationRequestV1 imported = store.Import("capture-run-a", captureBytes, captureSha, context);
        if (imported.Run.RunId != "capture-run-a" || imported.Run.CaptureSha256 != captureSha ||
            imported.RequestSha256 != Convert.ToHexString(SHA256.HashData(imported.RequestBytes)).ToLowerInvariant() ||
            imported.Artifact.UpstreamCaptureSha256 != captureSha)
            throw new InvalidOperationException("Snapshot store import lost run, capture or request identity pins.");

        ExpectStoreRefusal(() => store.Import("capture-run-a", captureBytes, captureSha, context),
            "duplicate run identifier");
        ExpectStoreRefusal(() => store.Import("capture-run-b", captureBytes, captureSha, context),
            "capacity limit");
        ExpectStoreRefusal(() => store.CreateRequest(imported.Run with { LeaseId = Guid.NewGuid() },
            context.Root, context.Intent, context.Target, companion), "substituted lease");

        CoreHlsCompilationRequestV1 rebound = store.CreateRequest(imported.Run, context.Root, context.Intent,
            context.Target with { Name = "test-target-rebound" }, companion);
        if (rebound.RequestSha256 == imported.RequestSha256 || rebound.Run != imported.Run ||
            rebound.Artifact.UpstreamCaptureSha256 != imported.Run.CaptureSha256 ||
            !rebound.RequestBytes.AsSpan().SequenceEqual(
                store.CreateRequest(imported.Run, context.Root, context.Intent,
                    context.Target with { Name = "test-target-rebound" }, companion).RequestBytes))
            throw new InvalidOperationException("Snapshot reuse did not preserve run pins or deterministic rebound bytes.");

        using (CoreHlsSnapshotStoreV1 graphReuseStore = new CoreHlsSnapshotStoreV1(capacity: 2))
        {
            JsonNode secondCompanionNode = JsonNode.Parse(companion) ?? throw new InvalidOperationException();
            secondCompanionNode["roots"]![0]!["rootId"] = "fixture-addword-second";
            secondCompanionNode["roots"]![0]!["moduleName"] = "test_AddWord_second";
            secondCompanionNode["roots"]![0]!["semanticId"] = "test-only-AddWord-second";
            byte[] secondCompanion = JsonSerializer.SerializeToUtf8Bytes(secondCompanionNode);
            CoreHlsRequestInputV2 secondContext = context with
            {
                Intent = context.Intent with { ModuleName = "test_AddWord_second", SemanticId = "test-only-AddWord-second" },
                Target = context.Target with { Name = "test-target-second" },
                CanonicalCompanionJson = secondCompanion
            };
            CoreHlsCompilationRequestV1 firstRun = graphReuseStore.Import("graph-run-first", captureBytes, captureSha, context);
            CoreHlsCompilationRequestV1 secondRun = graphReuseStore.Import("graph-run-second", captureBytes, captureSha, secondContext);
            if (secondRun.Run.SnapshotSha256 != firstRun.Run.SnapshotSha256 ||
                secondRun.Run.LeaseId == firstRun.Run.LeaseId || secondRun.Run.RunId == firstRun.Run.RunId ||
                secondRun.RequestSha256 == firstRun.RequestSha256)
                throw new InvalidOperationException("Same-content snapshot import did not produce an independent run envelope and lease.");
            graphReuseStore.Release(firstRun.Run);
            CoreHlsCompilationRequestV1 secondRebound = graphReuseStore.CreateRequest(secondRun.Run, secondContext.Root,
                secondContext.Intent, secondContext.Target with { Name = "test-target-rebound-second" }, secondCompanion);
            using (JsonDocument secondJson = JsonDocument.Parse(secondRebound.RequestBytes))
                if (secondRebound.Run != secondRun.Run || secondRebound.Artifact.Target.Name != "test-target-rebound-second" ||
                    secondJson.RootElement.GetProperty("companion").GetProperty("base64").GetString() is not { } encoded ||
                    !Convert.FromBase64String(encoded).AsSpan().SequenceEqual(secondCompanion))
                    throw new InvalidOperationException("Releasing one run damaged another run's target, companion or lease.");
            graphReuseStore.Release(secondRun.Run);
        }

        using (CoreHlsSnapshotStoreV1 quotaStore = new CoreHlsSnapshotStoreV1(2,
                   Math.Max(captureBytes.LongLength, imported.RequestBytes.LongLength)))
        {
            CoreHlsCompilationRequestV1 quotaOwner = quotaStore.Import("quota-owner-run", captureBytes, captureSha, context);
            bool quotaRefused = false;
            try { _ = quotaStore.Import("quota-refused-run", captureBytes, captureSha, context); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("byte budget", StringComparison.Ordinal))
            { quotaRefused = true; }
            if (!quotaRefused)
                throw new InvalidOperationException("Snapshot import exceeding retained byte budget was accepted.");
            quotaStore.Release(quotaOwner.Run);
            CoreHlsCompilationRequestV1 retry = quotaStore.Import("quota-refused-run", captureBytes, captureSha, context);
            quotaStore.Release(retry.Run);
        }

        JsonNode alteredCompanion = JsonNode.Parse(companion) ?? throw new InvalidOperationException();
        alteredCompanion["snapshotSha256"] = new string('0', 64);
        ExpectStoreRefusal(() => store.CreateRequest(imported.Run, context.Root, context.Intent,
            context.Target, JsonSerializer.SerializeToUtf8Bytes(alteredCompanion)),
            "changed companion snapshot identity");

        using (CancellationTokenSource cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            using CoreHlsSnapshotStoreV1 emptyStore = new CoreHlsSnapshotStoreV1(capacity: 1);
            bool importCancelled = false;
            try { _ = emptyStore.Import("capture-run-cancelled", captureBytes, captureSha, context, cancelled.Token); }
            catch (OperationCanceledException) { importCancelled = true; }
            if (!importCancelled) throw new InvalidOperationException("Pre-cancelled snapshot import was accepted.");
            bool requestCancelled = false;
            try { _ = store.CreateRequest(imported.Run, context.Root, context.Intent,
                context.Target, companion, cancelled.Token); }
            catch (OperationCanceledException) { requestCancelled = true; }
            if (!requestCancelled) throw new InvalidOperationException("Pre-cancelled snapshot request was accepted.");
        }

        store.Release(imported.Run);
        ExpectStoreRefusal(() => store.CreateRequest(imported.Run, context.Root, context.Intent,
            context.Target, companion), "released run");
        store.Dispose();
        ExpectStoreRefusal(() => store.Import("capture-run-after-dispose", captureBytes, captureSha, context),
            "disposed store");
        CheckLeaseRevocation(context, captureBytes, captureSha, companion, imported.RequestBytes.LongLength);
        if (snapshotOnly) return;
        RunCaptureEngineBindingChecks(context, captureBytes, captureSha);
        CoreHlsRealCscCaptureChecks.Run(context);
        Console.WriteLine("DiagnosticOnly CSharp capture snapshot store PASS; import/rebind=passed; " +
            "refusals=duplicate/capacity/lease/companion/cancel/release/dispose; requestSha=distinct; captureSha=stable");
    }

    private static void CheckLeaseRevocation(CoreHlsRequestInputV2 context, byte[] capture,
        string captureSha, byte[] companion, long requestSize)
    {
        using CoreHlsSnapshotStoreV1 store = new CoreHlsSnapshotStoreV1(1, Math.Max(capture.LongLength, requestSize));
        CoreHlsCaptureRunV1 lease = store.Import("lease-run", capture, captureSha, context).Run;
        using BlockingCompanion first = new BlockingCompanion(companion);
        using BlockingCompanion second = new BlockingCompanion(companion);
        Task Read(BlockingCompanion memory) => Task.Run(() =>
        {
            try
            {
                store.CreateRequest(lease, context.Root, context.Intent, context.Target, memory.Buffer);
                throw new InvalidOperationException("Request escaped a revoked lease.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("lease", StringComparison.Ordinal)) { }
        });
        void RequireCharged()
        {
            try
            {
                store.Import(lease.RunId, capture, captureSha, context);
                throw new InvalidOperationException("The graph was uncharged before all readers exited.");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("byte budget", StringComparison.Ordinal)) { }
        }

        Task one = Read(first), two = Read(second);
        try
        {
            first.WaitUntilReading();
            second.WaitUntilReading();
            store.Release(lease);
            RequireCharged();
            first.Resume.Set();
            one.GetAwaiter().GetResult();
            RequireCharged();
        }
        finally
        {
            first.Resume.Set();
            second.Resume.Set();
            Task.WhenAll(one, two).GetAwaiter().GetResult();
        }
        CoreHlsCaptureRunV1 replacement = store.Import(lease.RunId, capture, captureSha, context).Run;
        if (replacement.LeaseId == lease.LeaseId)
            throw new InvalidOperationException("Re-import reused the revoked lease.");
        ExpectStoreRefusal(() => store.CreateRequest(lease, context.Root, context.Intent,
            context.Target, companion), "old lease after run re-import");
    }

    // CreateMemory defers the first span access until serialization holds a reader.
    private sealed class BlockingCompanion(byte[] bytes) : System.Buffers.MemoryManager<byte>
    {
        private readonly ManualResetEventSlim _entered = new(false);
        public ManualResetEventSlim Resume { get; } = new(false);
        public ReadOnlyMemory<byte> Buffer => CreateMemory(bytes.Length);
        public void WaitUntilReading()
        {
            if (!_entered.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Serializer did not enter the companion reader.");
        }
        public override Span<byte> GetSpan()
        {
            _entered.Set();
            if (!Resume.Wait(TimeSpan.FromSeconds(60)))
                throw new TimeoutException("Companion reader did not resume.");
            return bytes;
        }
        public override System.Buffers.MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing)
        {
            if (!disposing) return;
            _entered.Dispose();
            Resume.Dispose();
        }
    }

    private static void CheckWorkspace(CoreHlsRequestInputV2 context, byte[] capture, string captureSha)
    {
        static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string temp = Directory.CreateTempSubdirectory("hb-retention-").FullName;
        string workspace = Directory.CreateDirectory(Path.Combine(temp, "store")).FullName;
        byte[] response = "fixture Csc response bytes\n"u8.ToArray();
        (byte[]? log, byte[]? receipt) = CreateCscBindingEvidence(response);
        CoreHlsCompilationRequestV1 Bind(CoreHlsCaptureEngineV1 engine) =>
            engine.CaptureAndBindWithResponse(log, Sha(log), receipt, response, capture, captureSha, context);
        CoreHlsCompilerStageArtifactV1 shared = new CoreHlsCompilerStageArtifactV1("shared"u8.ToArray(), []);
        CoreHlsCompilerStageArtifactV1 a = new CoreHlsCompilerStageArtifactV1("variant-a"u8.ToArray(), [shared.ComputeSha256()]);
        CoreHlsCompilerStageArtifactV1 b = new CoreHlsCompilerStageArtifactV1("variant-b"u8.ToArray(), [shared.ComputeSha256()]);
        CoreHlsCompilerStageRootV1 root = new CoreHlsCompilerStageRootV1("checkpoint", Sha(a.Payload), a.ComputeSha256());
        try
        {
            CoreHlsProjectRetentionV1 pins;
            // A signed local legacy ledger at the rotation boundary avoids 65,535 full SDK imports.
            byte[] legacy = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Version = 6, Capacity = 8, Budget = 512L * 1024 * 1024, Clock = DateTime.UtcNow.Ticks,
                Blobs = new { }, Active = new { }, ProjectCaptures = new { },
                Consumed = Enumerable.Range(0, 65535).Select(i => Sha(Encoding.UTF8.GetBytes("prior-" + i)))
            });
            File.WriteAllBytes(Path.Combine(workspace, "authority.v1"), [.. HMACSHA256.HashData(key, legacy), .. legacy]);
            using (CoreHlsCaptureEngineV1 engine = new CoreHlsCaptureEngineV1(workspace, key, false))
            {
                CoreHlsCompilationRequestV1 bound = Bind(engine);
                byte[] wire = JsonSerializer.SerializeToUtf8Bytes(bound.CreateCaptureBindingReceipt(),
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                CoreHlsProjectRetentionV1 Publish(byte[] bytes) => engine.PublishProjectBinding("project", bound.Run,
                    Path.Combine(temp, "request"), bytes, Path.Combine(temp, "receipt"), wire);
                ExpectStoreRefusal(() => Publish([1]), "substituted publication bytes");
                pins = Publish(bound.RequestBytes);
                engine.PublishCompilerStageGraph(pins, root, [shared, a]);
                engine.PublishCompilerStageGraph(pins, root, [a]);
                ExpectStoreRefusal(() => engine.PublishCompilerStageGraph(pins, root, [b]), "unreachable retry");
                ExpectStoreRefusal(() => engine.PublishCompilerStageGraph(pins, root with
                    { StageKeySha256 = Sha(b.Payload) }, [a]), "incorrect checkpoint key");
                CoreHlsCompilerStageRootV1 other = root with { StageKeySha256 = Sha(b.Payload), ArtifactSha256 = b.ComputeSha256() };
                try
                {
                    engine.PublishCompilerStageGraph(pins, other, [b], new CancellationToken(true));
                    throw new InvalidOperationException("Cancelled stage publication succeeded.");
                }
                catch (OperationCanceledException) { }
                if (engine.GetCompilerStageRoots(pins).Count != 1) throw new InvalidOperationException("Partial publication.");
                engine.PublishCompilerStageGraph(pins, other, [b]);
                engine.Release(bound.Run);
                engine.CollectUnleasedCaptures();
            }
            using CoreHlsCaptureEngineV1 reopened = new CoreHlsCaptureEngineV1(workspace, key, false);
            ExpectStoreRefusal(() => Bind(reopened), "consumed run after restart");
            ExpectStoreRefusal(() => reopened.GetCompilerStageRoots(pins with
                { CompilerGraphSha256 = Sha(a.Payload) }), "stale graph");
            CoreHlsCompilationRequestV1 lease = reopened.ReopenProject(pins, context);
            if (lease.Run.Evidence is not null || lease.Run.FileObservation is not null ||
                lease.Run.ReferencedNodeObservations.Count != 0 || reopened.GetCompilerStageRoots(pins).Count != 2 ||
                !reopened.WithRetainedCompilerCheckpoint(pins, root.StageKeySha256, bytes =>
                {
                    if (!bytes.SequenceEqual(a.Payload)) throw new InvalidOperationException("Checkpoint changed.");
                }) || !reopened.ReadCompilerStageArtifact(shared.ComputeSha256()).Payload.SequenceEqual(shared.Payload))
                throw new InvalidOperationException("Reopen did not preserve the shared DAG or isolate evidence.");
            string archive = Directory.GetFiles(workspace, "*.run-keys").Single();
            if (new FileInfo(archive).Length != 65536 * 32) throw new InvalidOperationException("Segment not rotated.");
            ExpectStoreRefusal(() => Bind(reopened), "archived run replay");
            (byte[]? nextLog, byte[]? nextReceipt) = CreateCscBindingEvidence(response, captureRunId: new string('d', 32));
            byte[] nextCapture = [.. capture, (byte)'\n'];
            CoreHlsCompilationRequestV1 next = reopened.CaptureAndBindWithResponse(nextLog, Sha(nextLog), nextReceipt, response,
                nextCapture, Sha(nextCapture), context);
            reopened.CheckProjectUpdate("project", next.Run.CaptureSha256, (pins.SnapshotSha256, pins.CaptureSha256));
            CoreHlsProjectRetentionV1 replacement = reopened.RetainProject("project", next.Run, (pins.SnapshotSha256, pins.CaptureSha256));
            ExpectStoreRefusal(() => reopened.RetainProject("project", lease.Run,
                (pins.SnapshotSha256, pins.CaptureSha256)), "stale replacement");
            ExpectStoreRefusal(() => reopened.ReopenProject(pins, context), "superseded project");
            reopened.Release(next.Run);
            reopened.CollectUnleasedCaptures();
            ExpectStoreRefusal(() => reopened.ReadCompilerStageArtifact(shared.ComputeSha256()), "unreachable stage");
            reopened.RetainProject("project", lease.Run, (replacement.SnapshotSha256, replacement.CaptureSha256));
            reopened.Release(lease.Run);
            byte changed = (byte)(File.ReadAllBytes(archive)[0] ^ 1);
            using (FileStream stream = File.OpenWrite(archive)) stream.WriteByte(changed);
            ExpectStoreRefusal(reopened.CollectUnleasedCaptures, "archive corruption");
            Console.WriteLine("Synthetic retained project, shared DAG, replay, lease and GC PASS");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(temp, true);
        }
    }

    private static void RunCaptureEngineBindingChecks(CoreHlsRequestInputV2 context,
        byte[] captureBytes, string captureSha)
    {
        byte[] response = "fixture Csc response bytes\n"u8.ToArray();
        (byte[] log, byte[] receipt) = CreateCscBindingEvidence(response);
        string firstBindingSha;
        string firstSnapshotSha;
        using (CoreHlsCaptureEngineV1 engine = new CoreHlsCaptureEngineV1())
        {
            CoreHlsCompilationRequestV1 bound = engine.CaptureAndBindWithResponse(log,
                Convert.ToHexString(SHA256.HashData(log)).ToLowerInvariant(), receipt, response,
                captureBytes, captureSha, context);
            if (bound.Run.RunId != "0123456789abcdef0123456789abcdef" ||
                bound.Run.Evidence is not { ResponseBytesRechecked: true, BuildRunId: "build-run-fixture", NodeKey: "node-fixture" } ||
                bound.RequestSha256 != Convert.ToHexString(SHA256.HashData(bound.RequestBytes)).ToLowerInvariant() ||
                bound.Artifact.Status != "CandidateOnly" || bound.Artifact.Admission != "NotAdmitted" ||
                !bound.CreateCaptureBindingReceipt().Verify(bound))
                throw new InvalidOperationException("Capture engine did not preserve the synthetic fresh-run binding pins.");
            firstBindingSha = bound.CaptureBindingSha256 ?? throw new InvalidOperationException("Capture binding digest is absent.");
            firstSnapshotSha = bound.Run.SnapshotSha256;
            (byte[] Log, byte[] Receipt) badEvidence = CreateCscBindingEvidence(response, receiptNodeKey: "mutated-node");
            bool refused = false;
            try
            {
                _ = engine.CaptureAndBindWithResponse(badEvidence.Log,
                    Convert.ToHexString(SHA256.HashData(badEvidence.Log)).ToLowerInvariant(), badEvidence.Receipt,
                    response, captureBytes, captureSha, context);
            }
            catch (InvalidDataException) { refused = true; }
            using CancellationTokenSource cancelledBind = new CancellationTokenSource();
            cancelledBind.Cancel();
            bool cancelled = false;
            try
            {
                _ = engine.CaptureAndBindWithResponse(log,
                    Convert.ToHexString(SHA256.HashData(log)).ToLowerInvariant(), receipt, response,
                    captureBytes, captureSha, context, cancelledBind.Token);
            }
            catch (OperationCanceledException) { cancelled = true; }
            CoreHlsCompilationRequestV1 reboundAfterRefusal = engine.CreateRequest(bound.Run, context.Root,
                context.Intent, context.Target, context.CanonicalCompanionJson);
            if (!refused || !cancelled || reboundAfterRefusal.Run.SnapshotSha256 != firstSnapshotSha ||
                reboundAfterRefusal.CaptureBindingSha256 != firstBindingSha ||
                !reboundAfterRefusal.RequestBytes.SequenceEqual(bound.RequestBytes) ||
                reboundAfterRefusal.RequestSha256 != bound.RequestSha256)
                throw new InvalidOperationException("Failed or cancelled same-engine replay damaged the last accepted capture binding.");
            engine.Release(bound.Run);
            ExpectStoreRefusal(() => engine.CaptureAndBindWithResponse(log,
                Convert.ToHexString(SHA256.HashData(log)).ToLowerInvariant(), receipt, response,
                captureBytes, captureSha, context), "released run replay");
            byte[] changedResponse = "different response payload"u8.ToArray();
            (byte[] changedLog, byte[] changedReceipt) = CreateCscBindingEvidence(changedResponse);
            ExpectStoreRefusal(() => engine.CaptureAndBindWithResponse(changedLog,
                Convert.ToHexString(SHA256.HashData(changedLog)).ToLowerInvariant(), changedReceipt,
                changedResponse, captureBytes, captureSha, context), "released run with changed payload");
            (byte[] freshLog, byte[] freshReceipt) = CreateCscBindingEvidence(response,
                captureRunId: "fedcba9876543210fedcba9876543210");
            using (CancellationTokenSource cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                bool cancelledFresh = false;
                try { _ = engine.CaptureAndBindWithResponse(freshLog,
                    Convert.ToHexString(SHA256.HashData(freshLog)).ToLowerInvariant(), freshReceipt,
                    response, captureBytes, captureSha, context, cancellation.Token); }
                catch (OperationCanceledException) { cancelledFresh = true; }
                if (!cancelledFresh) throw new InvalidOperationException("Cancelled fresh run was accepted.");
            }
            CoreHlsCompilationRequestV1 fresh = engine.CaptureAndBindWithResponse(freshLog,
                Convert.ToHexString(SHA256.HashData(freshLog)).ToLowerInvariant(), freshReceipt,
                response, captureBytes, captureSha, context);
            if (fresh.Run.SnapshotSha256 != firstSnapshotSha || fresh.CaptureBindingSha256 == firstBindingSha)
                throw new InvalidOperationException("Fresh run failed after release.");
            engine.Release(fresh.Run);
        }
        (byte[] nextLog, byte[] nextReceipt) = CreateCscBindingEvidence(response,
            captureRunId: "fedcba9876543210fedcba9876543210");
        using (CoreHlsCaptureEngineV1 nextEngine = new CoreHlsCaptureEngineV1())
        {
            CoreHlsCompilationRequestV1 next = nextEngine.CaptureAndBindWithResponse(nextLog,
                Convert.ToHexString(SHA256.HashData(nextLog)).ToLowerInvariant(), nextReceipt, response,
                captureBytes, captureSha, context);
            if (next.Run.RunId == "0123456789abcdef0123456789abcdef" || next.Run.SnapshotSha256 != firstSnapshotSha ||
                next.CaptureBindingSha256 == firstBindingSha || !next.CreateCaptureBindingReceipt().Verify(next))
                throw new InvalidOperationException("Fresh-run binding did not change independently from the immutable snapshot identity.");
            nextEngine.Release(next.Run);
        }

        ExpectCaptureEngineRefusal(context, captureBytes, captureSha,
            CreateCscBindingEvidence(response, responseRunId: "ffffffffffffffffffffffffffffffff"), response,
            "cross-record run ID mismatch");
        ExpectCaptureEngineRefusal(context, captureBytes, captureSha,
            CreateCscBindingEvidence(response, receiptRunId: "different-build-run"), response,
            "receipt build-run mismatch");
        ExpectCaptureEngineRefusal(context, captureBytes, captureSha,
            CreateCscBindingEvidence(response, receiptNodeKey: "different-node"), response,
            "receipt node mismatch");
        ExpectCaptureEngineRefusal(context, captureBytes, captureSha,
            CreateCscBindingEvidence(response, receiptPid: 54322), response,
            "Csc child PID mismatch");
        ExpectCaptureEngineRefusal(context, captureBytes, captureSha,
            CreateCscBindingEvidence(response), "mutated Csc response bytes\n"u8.ToArray(),
            "retained response byte mutation");
        ExpectCaptureEngineRefusal(context, captureBytes, captureSha,
            CreateCscBindingEvidence(response, invocationResponseSha: new string('f', 64)), response,
            "target-receipt response SHA mutation");
        ExpectCaptureEngineRefusal(context, captureBytes, captureSha,
            CreateCscBindingEvidence(response, analyzerPathOverride: "invalid\0path"), response,
            "invalid analyzer path");
        ExpectCaptureEngineRefusal(context, captureBytes, captureSha,
            CreateCscBindingEvidence(response, analyzerPathOverride: "relative/analyzer.dll"), response,
            "relative analyzer path");
        bool legacyMetadataOnlyRefused = false;
        try
        {
            using CoreHlsCaptureEngineV1 legacyEngine = new CoreHlsCaptureEngineV1();
            _ = legacyEngine.CaptureAndBind(log, Convert.ToHexString(SHA256.HashData(log)).ToLowerInvariant(),
                receipt, captureBytes, captureSha, context);
        }
        catch (InvalidDataException) { legacyMetadataOnlyRefused = true; }
        if (!legacyMetadataOnlyRefused)
            throw new InvalidOperationException("Legacy metadata-only capture binding unexpectedly accepted missing response bytes.");
        RunFailedTransitionLeaseRollbackChecks(context, captureBytes, captureSha, response);
        RunCancelledTransitionLeaseRollbackChecks(context, captureBytes, captureSha, response);
        Console.WriteLine("DiagnosticOnly CoreHlsCaptureEngineV1 binding PASS; responseBytesRechecked=true; refusals=run/build/node/PID/response-bytes/receipt-SHA/cancellation/transition-validation; failedReplayAndCancellationRetainAcceptedBinding=true; failedTransitionLeaseReleased=true; postImportTransitionCancellationReleasesLease=true.");
    }

    private static void RunFailedTransitionLeaseRollbackChecks(CoreHlsRequestInputV2 context,
        byte[] captureBytes, string captureSha, byte[] response)
    {
        using CoreHlsCaptureEngineV1 engine = new CoreHlsCaptureEngineV1(maxPinnedSnapshots: 2);
        (byte[] acceptedLog, byte[] acceptedReceipt) = CreateCscBindingEvidence(response,
            captureRunId: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        CoreHlsCompilationRequestV1 accepted = engine.CaptureAndBindWithResponse(acceptedLog,
            Convert.ToHexString(SHA256.HashData(acceptedLog)).ToLowerInvariant(), acceptedReceipt,
            response, captureBytes, captureSha, context);
        byte[] acceptedRequest = accepted.RequestBytes.ToArray();
        string acceptedRequestSha = accepted.RequestSha256;
        string acceptedSnapshotSha = accepted.Run.SnapshotSha256;
        string acceptedBindingSha = accepted.CaptureBindingSha256 ??
            throw new InvalidOperationException("Accepted binding digest is absent before transition rollback check.");

        (byte[] rejectedLog, byte[] rejectedReceipt) = CreateCscBindingEvidence(response,
            captureRunId: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        bool transitionRefused = false;
        try
        {
            _ = engine.CaptureAndBindTransition(rejectedLog,
                Convert.ToHexString(SHA256.HashData(rejectedLog)).ToLowerInvariant(), rejectedReceipt,
                response, captureBytes, captureSha, context,
                new CoreHlsTransitionV1("invalid module", "semantic", "clk", "rst", "0", "en",
                    [new("fixture-addword", "state", "out")]));
        }
        catch (InvalidDataException) { transitionRefused = true; }
        CoreHlsCompilationRequestV1 retained = engine.CreateRequest(accepted.Run, context.Root,
            context.Intent, context.Target, context.CanonicalCompanionJson);
        if (!transitionRefused || retained.RequestSha256 != acceptedRequestSha ||
            retained.Run.SnapshotSha256 != acceptedSnapshotSha ||
            retained.CaptureBindingSha256 != acceptedBindingSha ||
            !retained.RequestBytes.SequenceEqual(acceptedRequest))
            throw new InvalidOperationException("Failed transition binding changed the retained accepted run.");

        (byte[] freshLog, byte[] freshReceipt) = CreateCscBindingEvidence(response,
            captureRunId: "cccccccccccccccccccccccccccccccc");
        CoreHlsCompilationRequestV1 fresh = engine.CaptureAndBindWithResponse(freshLog,
            Convert.ToHexString(SHA256.HashData(freshLog)).ToLowerInvariant(), freshReceipt,
            response, captureBytes, captureSha, context);
        if (fresh.Run.RunId == accepted.Run.RunId || fresh.CaptureBindingSha256 == acceptedBindingSha)
            throw new InvalidOperationException("Fresh run did not receive an independent binding after failed transition rollback.");
        engine.Release(fresh.Run);
        engine.Release(accepted.Run);
    }

    private static void RunCancelledTransitionLeaseRollbackChecks(CoreHlsRequestInputV2 context,
        byte[] captureBytes, string captureSha, byte[] response)
    {
        using CoreHlsCaptureEngineV1 engine = new CoreHlsCaptureEngineV1(maxPinnedSnapshots: 2);
        (byte[] acceptedLog, byte[] acceptedReceipt) = CreateCscBindingEvidence(response,
            captureRunId: "dddddddddddddddddddddddddddddddd");
        CoreHlsCompilationRequestV1 accepted = engine.CaptureAndBindWithResponse(acceptedLog,
            Convert.ToHexString(SHA256.HashData(acceptedLog)).ToLowerInvariant(), acceptedReceipt,
            response, captureBytes, captureSha, context);
        byte[] acceptedRequest = accepted.RequestBytes.ToArray();
        string acceptedRequestSha = accepted.RequestSha256;
        string acceptedSnapshotSha = accepted.Run.SnapshotSha256;
        string acceptedBindingSha = accepted.CaptureBindingSha256 ??
            throw new InvalidOperationException("Accepted binding digest is absent before cancellation rollback check.");

        (byte[] cancelledLog, byte[] cancelledReceipt) = CreateCscBindingEvidence(response,
            captureRunId: "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee");
        using CancellationTokenSource cancellation = new CancellationTokenSource();
        CoreHlsTransitionV1 transition = new CoreHlsTransitionV1("test_AddWord", "test-only-AddWord", "clock", "reset",
            new string('0', 32), "enable",
            new CancelOnEnumerationList<CoreHlsStateResultV1>(
                new("fixture-addword", "state", "output"), cancellation.Cancel));
        bool cancelled = false;
        try
        {
            _ = engine.CaptureAndBindTransition(cancelledLog,
                Convert.ToHexString(SHA256.HashData(cancelledLog)).ToLowerInvariant(), cancelledReceipt,
                response, captureBytes, captureSha, context, transition, cancellation.Token);
        }
        catch (OperationCanceledException) { cancelled = true; }
        CoreHlsCompilationRequestV1 retained = engine.CreateRequest(accepted.Run, context.Root,
            context.Intent, context.Target, context.CanonicalCompanionJson);
        if (!cancelled || retained.RequestSha256 != acceptedRequestSha ||
            retained.Run.SnapshotSha256 != acceptedSnapshotSha ||
            retained.CaptureBindingSha256 != acceptedBindingSha ||
            !retained.RequestBytes.SequenceEqual(acceptedRequest))
            throw new InvalidOperationException("Post-import transition cancellation changed the retained accepted run.");

        (byte[] freshLog, byte[] freshReceipt) = CreateCscBindingEvidence(response,
            captureRunId: "ffffffffffffffffffffffffffffffff");
        CoreHlsCompilationRequestV1 fresh = engine.CaptureAndBindWithResponse(freshLog,
            Convert.ToHexString(SHA256.HashData(freshLog)).ToLowerInvariant(), freshReceipt,
            response, captureBytes, captureSha, context);
        if (fresh.Run.RunId == accepted.Run.RunId || fresh.CaptureBindingSha256 == acceptedBindingSha)
            throw new InvalidOperationException("Fresh run did not bind after post-import transition cancellation.");
        engine.Release(fresh.Run);
        engine.Release(accepted.Run);
    }

    private sealed class CancelOnEnumerationList<T>(T value, Action cancel) : IReadOnlyList<T>
    {
        public int Count => 1;
        public T this[int index] => index == 0 ? value : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<T> GetEnumerator()
        {
            cancel();
            return ((IEnumerable<T>)[value]).GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void ExpectCaptureEngineRefusal(CoreHlsRequestInputV2 context, byte[] captureBytes,
        string captureSha, (byte[] Log, byte[] Receipt) evidence, byte[] response, string label)
    {
        using CoreHlsCaptureEngineV1 engine = new CoreHlsCaptureEngineV1();
        try
        {
            _ = engine.CaptureAndBindWithResponse(evidence.Log,
                Convert.ToHexString(SHA256.HashData(evidence.Log)).ToLowerInvariant(), evidence.Receipt,
                response, captureBytes, captureSha, context);
        }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Capture engine accepted invalid Csc binding: " + label);
    }

    private static (byte[] Log, byte[] Receipt) CreateCscBindingEvidence(byte[] response,
        string? responseRunId = null, string? receiptRunId = null, string? receiptNodeKey = null,
        int receiptPid = 54321, string? invocationResponseSha = null, string? captureRunId = null, string? analyzerPathOverride = null)
    {
        string runId = captureRunId ?? "0123456789abcdef0123456789abcdef";
        const string buildRunId = "build-run-fixture";
        const string nodeKey = "node-fixture";
        const string executableSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string probeSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string responsePath = "C:/fixture/obj/CoreCompile.rsp";
        const string responseCopyPath = "C:/fixture/capture/response.rsp";
        string responseSha = Convert.ToHexString(SHA256.HashData(response)).ToLowerInvariant();
        string projectPath = "C:/fixture/project/Test.csproj";
        string assetsPath = "C:/fixture/project/obj/project.assets.json";
        string producerPath = "C:/fixture/HardwareBridge.CscLaunchProbe.exe";
        string analyzerPath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cw-hb-fixture-analyzer.dll"));
        if (analyzerPathOverride is not null) analyzerPath = analyzerPathOverride;
        byte[] projectBytes = "fixture project"u8.ToArray();
        byte[] assetsBytes = "fixture project assets"u8.ToArray();
        byte[] producerBytes = "fixture producer"u8.ToArray();
        byte[] analyzerBytes = "fixture analyzer"u8.ToArray();
        string projectSha = new('b', 64);
        string assetsSha = Convert.ToHexString(SHA256.HashData(assetsBytes)).ToLowerInvariant();
        string analyzerSha = Convert.ToHexString(SHA256.HashData(analyzerBytes)).ToLowerInvariant();
        string capturedRoot = "inputs/capture-engine-fixture";
        object projectArtifact = new { path = projectPath, capturedPath = capturedRoot + "/project.csproj",
            byteLength = projectBytes.Length, sha256 = projectSha };
        object assetsArtifact = new { path = assetsPath, capturedPath = capturedRoot + "/project.assets.json",
            byteLength = assetsBytes.Length, sha256 = assetsSha };
        object producerIdentity = new { id = "hardwarebridge.csc-launch-probe/v1", path = producerPath,
            capturedPath = capturedRoot + "/producer.exe", byteLength = producerBytes.Length,
            sha256 = probeSha };
        object analyzerRoot = new { fullPath = analyzerPath, capturedPath = capturedRoot + "/analyzer.dll",
            byteLength = analyzerBytes.Length, sha256 = analyzerSha };
        object analyzerItem = new { itemKind = "Analyzer", itemIdentity = analyzerPath, fullPath = analyzerPath,
            capturedPath = capturedRoot + "/analyzer.dll", byteLength = analyzerBytes.Length, sha256 = analyzerSha,
            nuGetPackageId = "", nuGetPackageVersion = "" };
        object[] targets =
        [
            new { name = "ResolveTargetingPackAssets", result = "Success", exitCode = 0,
                outputsComplete = true, items = Array.Empty<object>() },
            new { name = "ResolveLockFileAnalyzers", result = "Success", exitCode = 0,
                outputsComplete = true, items = Array.Empty<object>() },
            new { name = "BeforeCoreCompile", result = "Success", exitCode = 0,
                outputsComplete = true, items = new[] { analyzerItem } }
        ];
        object receipt = new
        {
            schema = "circuitweave.csharp-hls-csc-target-input-capture/v2",
            qualification = "DiagnosticOnly", admission = "NotAdmitted", captureBoundary = "same-build-invocation",
            runId = receiptRunId ?? buildRunId, nodeKey = receiptNodeKey ?? nodeKey,
            project = projectArtifact, projectAssets = assetsArtifact,
            targetFramework = "net11.0", configuration = "Release", sdkVersion = "11.0.100",
            producerIdentity, targets,
            cscInvocation = new { nodeKey = receiptNodeKey ?? nodeKey, pid = receiptPid,
                childExitCode = 0, responseSha256 = invocationResponseSha ?? responseSha,
                analyzerRootCount = 1, analyzerRoots = new[] { analyzerRoot } }
        };
        byte[] receiptBytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
        string receiptSha = Convert.ToHexString(SHA256.HashData(receiptBytes)).ToLowerInvariant();
        object launch = new
        {
            schema = "hybridcpu.csc-launch-probe/v1", record = "launch", runId,
            buildRunId, nodeKey, targetExecutableSha256 = executableSha, expectedExecutableSha256 = executableSha,
            targetPathPinMatched = true, targetHashPinMatched = true, probeSha256 = probeSha,
            responseFilePath = responsePath, responseCopyPath
        };
        object responseRow = new
        {
            schema = "hybridcpu.csc-launch-probe/v1", record = "response-snapshot",
            runId = responseRunId ?? runId, sourceHeldReadOnlyUntilChildExit = true,
            responseSha256 = responseSha, responseBytes = response.Length,
            responseFilePath = responsePath, responseCopyPath
        };
        object result = new
        {
            schema = "hybridcpu.csc-launch-probe/v1", record = "result", runId,
            status = "Exited", childStarted = true, childExitCode = 0, childPid = 54321,
            responseCopyPath, responseSha256 = responseSha, responseBytes = response.Length,
            targetInputCaptureStatus = "Captured", targetInputCaptureSha256 = receiptSha
        };
        byte[] logBytes = Encoding.UTF8.GetBytes(string.Join("\n",
            JsonSerializer.Serialize(launch), JsonSerializer.Serialize(responseRow), JsonSerializer.Serialize(result)) + "\n");
        return (logBytes, receiptBytes);
    }

    private static void ExpectStoreRefusal(Action action, string label)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ObjectDisposedException)
        {
            return;
        }
        throw new InvalidOperationException("Snapshot store accepted invalid operation: " + label);
    }

    private static string ComputeCoreSnapshotDigest(string sourcePath, string assemblyName,
        IReadOnlyList<CoreHlsFileV1> sources, IReadOnlyList<CoreHlsFileV1> metadata,
        IReadOnlyList<string> defines, CoreHlsToolchainV1 toolchain, string configuration,
        string targetFramework, string? projectSha256, string coverage, string? compileItemMode)
    {
        string preimage = JsonSerializer.Serialize(new
        {
            Schema = "CircuitWeave/roslyn-compiler-inputs/v3", SourcePath = sourcePath, AssemblyName = assemblyName,
            Sources = sources.Select(f => new { RelativePath = f.Path, Sha256 = Convert.ToHexString(SHA256.HashData(f.Bytes.Span)).ToLowerInvariant() }),
            Metadata = metadata.Select(f => new { RelativePath = f.Path, Sha256 = Convert.ToHexString(SHA256.HashData(f.Bytes.Span)).ToLowerInvariant() }),
            Defines = defines, Configuration = configuration, TargetFramework = targetFramework,
            ProjectSha256 = projectSha256, CaptureCoverage = coverage, CompileItemMode = compileItemMode,
            CompilerOptions = "Release;deterministic;safe;unchecked;DLL;CSharp15-preview",
            Toolchain = new { toolchain.SdkVersion, toolchain.LanguageVersion, HardwareLanguageProfile = "hwp-scalar-v1",
                toolchain.BackendId, toolchain.RoslynVersion, CirctVersion = (string?)null }
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(preimage))).ToLowerInvariant();
    }
}
#endif
