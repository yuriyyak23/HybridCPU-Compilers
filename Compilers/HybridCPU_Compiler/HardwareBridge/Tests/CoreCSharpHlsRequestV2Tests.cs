#if HARDWAREBRIDGE_TESTS
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal static class CoreCSharpHlsRequestV2Tests
{
    public static void Run()
    {
        byte[] source = "namespace GoldenShape { public static class Words { public static uint AddWord(uint a, uint b) => unchecked(a + b); } }"u8.ToArray();
        byte[] companionSource = "namespace GoldenShape { internal static class Supplement { internal const int Marker = 0; } }"u8.ToArray();
        byte[] reference = File.ReadAllBytes(typeof(object).Assembly.Location);
        const string assembly = "CW_INT06_TestOnly_GoldenShapes";
        const string sourcePath = "owned/Words.cs";
        var sources = new[] { new CoreHlsFileV1(sourcePath, source), new CoreHlsFileV1("owned/Supplement.cs", companionSource) };
        var references = new[] { new CoreHlsFileV1("refs/core.dll", reference) };
        var defines = Array.Empty<string>();
        var toolchain = new CoreHlsToolchainV1("11.0.100", "15.0", "5.12.0.0");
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
        var input = new CoreHlsRequestInputV2(assembly, "C:/fixture/project", sourcePath, sources, references, defines,
            new("GoldenShape.Words", "AddWord", ["System.UInt32", "System.UInt32"], "System.UInt32"),
            new("test_AddWord", "test-only-AddWord", 32, "unsigned"),
            new("test-target", "generic"), toolchain,
            new("fixture/repo", "0123456789abcdef0123456789abcdef01234567"), companion);
        var written = CoreCSharpHlsRequestV2.Write(input);
        var linuxPinned = CoreCSharpHlsRequestV2.Write(input with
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
        var signedAttestation = new CoreHlsGeneratorAttestationInputV1(
            "circuitweave.roslyn-generator-execution-attestation/v1", "fixture-key",
            digestFixture, digestFixture, digestFixture, digestFixture, digestFixture, digestFixture,
            0, "fixture-host", "fixture-kernel", "2026-11-28T00:00:00Z", Convert.ToBase64String(new byte[64]));
        var signedRequest = CoreCSharpHlsRequestV2.Write(input with
        {
            GeneratorObservation = new(digestFixture, digestFixture, 0, "StructuralOnly", "NotEstablished"),
            GeneratorAttestation = signedAttestation
        });
        using (JsonDocument signedJson = JsonDocument.Parse(signedRequest.RequestBytes))
            if (signedRequest.Artifact.Schema != CoreCSharpHlsRequestV2.SchemaWithGeneratorAttestations ||
                signedJson.RootElement.GetProperty("schemaVersion").GetString() != CoreCSharpHlsRequestV2.SchemaWithGeneratorAttestations ||
                signedJson.RootElement.GetProperty("snapshot").GetProperty("generatorAttestation").GetProperty("keyId").GetString() != "fixture-key")
                throw new InvalidOperationException("Signed generator attestation was not preserved in request schema v9.");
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
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        bool cancellationObserved = false;
        try { _ = CoreCSharpHlsRequestV2.Write(input, cancelled.Token); } catch (OperationCanceledException) { cancellationObserved = true; }
        if (!cancellationObserved) throw new InvalidOperationException("Pre-cancelled request was processed.");
        RunSnapshotStoreChecks(input, source, reference, companion);
        Console.WriteLine("CORE C# HLS REQUEST V2 PASS positive + traversal/collision/size/cancel refusals");
    }

    private static void RunSnapshotStoreChecks(CoreHlsRequestInputV2 semanticContext,
        byte[] source, byte[] reference, byte[] originalCompanion)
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

        using var store = new CoreHlsSnapshotStoreV1(capacity: 1);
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

        JsonNode alteredCompanion = JsonNode.Parse(companion) ?? throw new InvalidOperationException();
        alteredCompanion["snapshotSha256"] = new string('0', 64);
        ExpectStoreRefusal(() => store.CreateRequest(imported.Run, context.Root, context.Intent,
            context.Target, JsonSerializer.SerializeToUtf8Bytes(alteredCompanion)),
            "changed companion snapshot identity");

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            using var emptyStore = new CoreHlsSnapshotStoreV1(capacity: 1);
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
        Console.WriteLine("DiagnosticOnly CSharp capture snapshot store PASS; import/rebind=passed; " +
            "refusals=duplicate/capacity/lease/companion/cancel/release/dispose; requestSha=distinct; captureSha=stable");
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
