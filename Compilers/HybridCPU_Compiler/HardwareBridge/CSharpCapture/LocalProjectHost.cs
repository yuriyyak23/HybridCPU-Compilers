using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pin = HybridCPU.Compiler.HardwareBridge.CSharpCapture.LocalCompilerHost.ImagePin;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Local diagnostic for a trusted standalone net11.0 project with previously restored assets.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class LocalProjectHost
{
    public const string HostGeneratedStagedWorkspace = "@host-attempt-design-workspace-v1";
    public static Task<int> RunAsync(string project, string sdk, string graph, string core,
        string outputParent, CancellationToken token, string? contextPath = null, string? contextSha = null) =>
        RunCoreAsync(project, sdk, graph, core, outputParent, token, contextPath, contextSha);

    /// <summary>Run the Host prelaunch capture and strict projection reader, then stop before Csc.
    /// Caller supplies an independent expected-context provider and the reader adapter.</summary>
    public static Task<int> RunCscInputProjectionReaderOnlyAsync(string project, string sdk, string graph,
        string core, string outputParent, CancellationToken token,
        LocalCompilerHost.CscInputProjectionBridgeV1 bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(bridge.ExpectedContextProvider);
        ArgumentNullException.ThrowIfNull(bridge.Reader);
        return RunCoreAsync(project, sdk, graph, core, outputParent, token, null, null,
            cscInputProjectionBridge: bridge);
    }

    /// <summary>Prepare a capture-bound packed-transition request from an explicitly pinned
    /// Host context and companion. This entry stops before compilation and publication.</summary>
    public static Task<int> PreparePackedTransitionAsync(
        string project, string sdk, string graph, string core, string outputParent,
        CancellationToken token, string contextPath, string contextSha, Pin companionPin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contextPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextSha);
        ArgumentNullException.ThrowIfNull(companionPin);
        if (!Path.IsPathFullyQualified(companionPin.Path) || !IsSha256(companionPin.Sha256))
            throw new ArgumentException("Expected an absolute Host companion path and independent SHA-256 pin.", nameof(companionPin));
        return RunCoreAsync(project, sdk, graph, core, outputParent, token, contextPath, contextSha,
            packedCompanionPin: companionPin);
    }

    /// <summary>Prepare and compile one Host-bound packed transition under the same Local attempt.
    /// The result is CandidateOnly and stops before admission, CAS, and publication.</summary>
    public static Task<int> CompilePackedTransitionAsync(
        string project, string sdk, string graph, string core, string outputParent,
        CancellationToken token, string contextPath, string contextSha, Pin companionPin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contextPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextSha);
        ArgumentNullException.ThrowIfNull(companionPin);
        if (!Path.IsPathFullyQualified(companionPin.Path) || !IsSha256(companionPin.Sha256))
            throw new ArgumentException("Expected an absolute Host companion path and independent SHA-256 pin.", nameof(companionPin));
        return RunCoreAsync(project, sdk, graph, core, outputParent, token, contextPath, contextSha,
            packedCompanionPin: companionPin, compilePackedTransition: true);
    }

    /// <summary>Compile one packed CandidateOnly stage and deliver its raw, Host-pinned inputs
    /// to a reader callback under the same attempt deadline. This route has no Local workspace,
    /// admission lease, CAS, or applied-run publication authority.</summary>
    public static Task<int> CompilePackedTransitionForReaderAsync(
        string project, string sdk, string graph, string core, string outputParent,
        CancellationToken token, string contextPath, string contextSha, Pin companionPin,
        LocalMsBuildCompiler.PackedCandidateReader reader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contextPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextSha);
        ArgumentNullException.ThrowIfNull(companionPin);
        ArgumentNullException.ThrowIfNull(reader);
        if (!Path.IsPathFullyQualified(companionPin.Path) || !IsSha256(companionPin.Sha256))
            throw new ArgumentException("Expected an absolute Host companion path and independent SHA-256 pin.", nameof(companionPin));
        return RunCoreAsync(project, sdk, graph, core, outputParent, token, contextPath, contextSha,
            packedCompanionPin: companionPin, compilePackedTransition: true, packedCandidateReader: reader);
    }

    /// <summary>Host opt-in retention callback under the same sandbox and Local deadline.
    /// This entry does not publish or issue an applied-run ExpectedContext.</summary>
    public static Task<int> RunForPublicationAsync(string project, string sdk, string graph, string core,
        string outputParent, CancellationToken token, string contextPath, string contextSha,
        CoreHlsCaptureEngineV1 workspace, string projectId, Guid claimId,
        Func<LocalPublicationScope, CancellationToken, Task> retain, Pin? policyPin = null) =>
        RunForPublicationAsync(project, sdk, graph, core, outputParent, token, contextPath, contextSha,
            workspace, projectId, claimId, retain, policyPin, producerProvenancePin: null);

    /// <summary>The caller supplies the producer provenance pin from its trusted deployment inventory.</summary>
    public static Task<int> RunForPublicationAsync(string project, string sdk, string graph, string core,
        string outputParent, CancellationToken token, string contextPath, string contextSha,
        CoreHlsCaptureEngineV1 workspace, string projectId, Guid claimId,
        Func<LocalPublicationScope, CancellationToken, Task> retain, Pin? policyPin, Pin? producerProvenancePin,
        Func<LocalPublicationScope.PublicationAuthorizationRequest, CancellationToken, Task<bool>>? authorize = null, string? stagedWorkspace = null,
        LocalPublicationScope.PublicationConsumer? consumer = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(retain);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextSha);
        if (claimId == Guid.Empty) throw new ArgumentException("Expected the original publication claim.", nameof(claimId));
        return RunCoreAsync(project, sdk, graph, core, outputParent, token, contextPath, contextSha,
            workspace, projectId, claimId, retain, policyPin, producerProvenancePin, authorize, stagedWorkspace, consumer);
    }

    /// <summary>Run Local publication with independent approval of the selected scalar checkpoint.</summary>
    public static Task<int> RunApprovedScalarResumeForPublicationAsync(string project, string sdk, string graph, string core,
        string outputParent, CancellationToken token, string contextPath, string contextSha,
        CoreHlsCaptureEngineV1 workspace, string projectId, Guid claimId,
        Func<LocalPublicationScope, CancellationToken, Task> retain, Pin policyPin, Pin producerProvenancePin,
        Func<LocalPublicationScope.PublicationAuthorizationRequest, CancellationToken, Task<bool>> authorize,
        string stagedWorkspace, LocalPublicationScope.PublicationConsumer consumer,
        LocalMsBuildCompiler.ScalarResumeSelectionApprover approveSelection)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(retain);
        ArgumentNullException.ThrowIfNull(policyPin);
        ArgumentNullException.ThrowIfNull(producerProvenancePin);
        ArgumentNullException.ThrowIfNull(authorize);
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(approveSelection);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextSha);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        if (claimId == Guid.Empty ||
            (stagedWorkspace != HostGeneratedStagedWorkspace && !Path.IsPathFullyQualified(stagedWorkspace)))
            throw new ArgumentException("Expected the original publication claim and staged workspace.");
        return RunCoreAsync(project, sdk, graph, core, outputParent, token, contextPath, contextSha,
            workspace, projectId, claimId, retain, policyPin, producerProvenancePin, authorize, stagedWorkspace,
            consumer, approveScalarSelection: approveSelection);
    }

    private static async Task<int> RunCoreAsync(string project, string sdk, string graph, string core,
        string outputParent, CancellationToken token, string? contextPath, string? contextSha,
        CoreHlsCaptureEngineV1? workspace = null, string? projectId = null, Guid claimId = default,
        Func<LocalPublicationScope, CancellationToken, Task>? retain = null, Pin? policyPin = null,
        Pin? producerProvenancePin = null,
        Func<LocalPublicationScope.PublicationAuthorizationRequest, CancellationToken, Task<bool>>? authorize = null, string? stagedWorkspace = null,
        LocalPublicationScope.PublicationConsumer? consumer = null, Pin? packedCompanionPin = null,
        bool compilePackedTransition = false, LocalMsBuildCompiler.PackedCandidateReader? packedCandidateReader = null,
        LocalMsBuildCompiler.ScalarResumeSelectionApprover? approveScalarSelection = null,
        LocalCompilerHost.CscInputProjectionBridgeV1? cscInputProjectionBridge = null)
    {
        if (packedCompanionPin is not null)
        {
            if (workspace is not null || !Path.IsPathFullyQualified(packedCompanionPin.Path) || !IsSha256(packedCompanionPin.Sha256))
                throw new InvalidOperationException("Packed request preparation is a separate, non-publication Host entry.");
            packedCompanionPin = packedCompanionPin with { Path = Path.GetFullPath(packedCompanionPin.Path) };
        }
        else if (compilePackedTransition)
            throw new InvalidOperationException("Packed compilation requires an independently pinned Host companion.");
        if (packedCandidateReader is not null && (!compilePackedTransition || workspace is not null))
            throw new InvalidOperationException("Packed reader delivery requires a CandidateOnly non-publication Host attempt.");
        if (cscInputProjectionBridge is not null &&
            (workspace is not null || packedCompanionPin is not null || compilePackedTransition || packedCandidateReader is not null || stagedWorkspace is not null))
            throw new InvalidOperationException("Csc input projection reader-only is a separate fresh Host attempt.");
        if (stagedWorkspace is not null)
        {
            if (authorize is null || consumer is null ||
                (stagedWorkspace != HostGeneratedStagedWorkspace && !Path.IsPathFullyQualified(stagedWorkspace)))
                throw new ArgumentException("Expected a Host-owned absolute staging workspace.", nameof(stagedWorkspace));
            if (policyPin is null || producerProvenancePin is null)
                throw new InvalidOperationException("Local publication requires frozen policy and producer provenance pins.");
            if (stagedWorkspace != HostGeneratedStagedWorkspace)
                stagedWorkspace = Path.GetFullPath(stagedWorkspace);
        }
        if (producerProvenancePin is not null)
            producerProvenancePin = producerProvenancePin with { Path = Path.GetFullPath(producerProvenancePin.Path) };
        if (policyPin is not null) policyPin = policyPin with { Path = Path.GetFullPath(policyPin.Path) };
        token.ThrowIfCancellationRequested();
        var timeout = TimeSpan.FromMinutes(3);
        long deadlineStartTimestamp = Stopwatch.GetTimestamp();
        DateTimeOffset deadlineUtc = DateTimeOffset.UtcNow.Add(timeout);
        using var policyFile = policyPin is null ? null : GeneratedOutputCapture.OpenPinnedRead(Path.GetFullPath(policyPin.Path));
        if (policyFile is not null)
        {
            token.ThrowIfCancellationRequested();
            if (policyFile.Length is < 2 or > 65_536 ||
                Convert.ToHexStringLower(SHA256.HashData(policyFile)) != policyPin!.Sha256)
                throw new InvalidDataException("Local policy pin differs from the Host request.");
        }
        project = Path.GetFullPath(project);
        sdk = Path.GetFullPath(sdk);
        var source = Path.GetDirectoryName(project)!;
        var id = Guid.NewGuid();
        var root = Path.Combine(Path.GetFullPath(outputParent), id.ToString("N"));
        if (!Directory.Exists(outputParent) || !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
            File.Exists(Path.Combine(source, "packages.lock.json")))
            throw new InvalidDataException("Expected a standalone project with unlocked restore.");
        string At(string leaf) => Path.Combine(root, leaf);
        string staged = At("src"), obj = At(@"src\obj"), packages = At("packages");
        string? cscInputProjectionStageParent = cscInputProjectionBridge is null ? null : At("csc-input-stage-parent");
        string? cscInputProjectionStageRoot = cscInputProjectionStageParent is null ? null :
            Path.Combine(cscInputProjectionStageParent, "stage");
        if (stagedWorkspace == HostGeneratedStagedWorkspace)
            stagedWorkspace = Path.Combine(root, "capture", "scalar-stage.json.design-workspace");
        using var sandbox = LocalAttemptIsolation.Create(root,
            cscInputProjectionStageParent is null ? [staged, packages, At("observer")] :
                [staged, packages, At("observer"), cscInputProjectionStageParent],
            [At("temp"), At("generated"), Path.Combine(obj, "Release")]);
        Console.WriteLine($"Local attempt {root} SID {sandbox.AppContainerSid}");
        Directory.CreateDirectory(At("response"));
        Directory.CreateDirectory(At("capture"));
        Pin? hostPackedCompanionPin = null;
        if (packedCompanionPin is not null)
        {
            token.ThrowIfCancellationRequested();
            using var input = GeneratedOutputCapture.OpenPinnedRead(packedCompanionPin.Path);
            if (input.Length is < 1 or > 8 * 1024 * 1024)
                throw new InvalidDataException("Packed companion exceeds its Host byte bound.");
            byte[] companion = new byte[checked((int)input.Length)];
            input.ReadExactly(companion);
            string observedSha = Convert.ToHexStringLower(SHA256.HashData(companion));
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(observedSha),
                    Convert.FromHexString(packedCompanionPin.Sha256)))
                throw new InvalidDataException("Packed companion SHA differs from the independent Host pin.");
            string copiedPath = At(Path.Combine("capture", "packed-transition-companion.json"));
            await using (var copied = new FileStream(copiedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await copied.WriteAsync(companion, token).ConfigureAwait(false);
                await copied.FlushAsync(token).ConfigureAwait(false);
                copied.Flush(true);
            }
            hostPackedCompanionPin = new(copiedPath, observedSha);
        }
        if (stagedWorkspace is not null)
            Directory.CreateDirectory(stagedWorkspace);
        string stagedProject = Path.Combine(staged, Path.GetFileName(project));
        File.Copy(project, stagedProject);
        string[] sources = Directory.EnumerateFiles(source, "*.cs").Take(513).ToArray();
        if (sources.Length is 0 or > 512 || Directory.EnumerateDirectories(source)
            .Any(dir => Path.GetFileName(dir) is not ("bin" or "obj")))
            throw new InvalidDataException("Expected a flat standalone source inventory.");
        foreach (var file in sources)
            File.Copy(file, Path.Combine(staged, Path.GetFileName(file)));
        string restore = Path.Combine(source, "obj");
        foreach (string suffix in new[] { ".nuget.g.props", ".nuget.g.targets" })
        {
            string leaf = Path.GetFileName(project) + suffix;
            File.Copy(Path.Combine(restore, leaf), Path.Combine(obj, leaf));
        }
        // Preserve the original restore input and explicitly record the private package-root relocation.
        string original = Path.Combine(restore, "project.assets.json");
        var restorePin = PinFile(original);
        string raw = File.ReadAllText(original);
        using var doc = JsonDocument.Parse(raw);
        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages") + "\\";
        var libraries = doc.RootElement.GetProperty("libraries").EnumerateObject().ToArray();
        if (libraries.Length != 1 || libraries[0].Value.GetProperty("path").GetString() !=
            "microsoft.extensions.logging.abstractions/11.0.0" ||
            !doc.RootElement.GetProperty("packageFolders").TryGetProperty(cache, out _))
            throw new InvalidDataException("Unsupported standalone package inventory.");
        string package = libraries[0].Value.GetProperty("path").GetString()!;
        foreach (var entry in libraries[0].Value.GetProperty("files").EnumerateArray())
        {
            string leaf = entry.GetString()!;
            if (Path.IsPathRooted(leaf) || leaf.Contains(':') || leaf.Split('/', '\\').Contains(".."))
                throw new InvalidDataException("Invalid package file.");
            string dst = Path.Combine(packages, package, leaf);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(Path.Combine(cache, package, leaf), dst);
        }
        string assets = Path.Combine(obj, "project.assets.json");
        File.WriteAllText(assets, raw.Replace(JsonSerializer.Serialize(cache), JsonSerializer.Serialize(packages + "\\"),
            StringComparison.Ordinal));
        var projectPin = PinFile(stagedProject);
        var assetsPin = PinFile(assets);
        string roslyn = Path.Combine(sdk, "Roslyn", "bincore");
        string observer = Path.Combine(At("observer"), "HardwareBridge.CSharpCapture.dll");
        File.Copy(typeof(LocalProjectHost).Assembly.Location, observer);
        var runtime = new[] { "csc.deps.json", "csc.runtimeconfig.json", "Microsoft.CodeAnalysis.dll",
            "Microsoft.CodeAnalysis.CSharp.dll" }.Select(name => Path.Combine(roslyn, name))
            .Concat(Directory.EnumerateFiles(sdk, "*.dll"))
            .Concat(Directory.EnumerateFiles(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"))
            .Concat(Directory.EnumerateDirectories(Path.Combine(sdk, "Sdks"), "Microsoft.SourceLink.*")
                .SelectMany(folder => Directory.EnumerateFiles(folder, "*.dll", SearchOption.AllDirectories)))
            .Concat(Directory.EnumerateDirectories(sdk)
                .Where(dir => Path.GetFileName(dir).Length is 2 or 5)
                .SelectMany(dir => Directory.EnumerateFiles(dir, "Microsoft.Build*.resources.dll")))
            .Concat(Directory.EnumerateFiles(Path.Combine(sdk, "SdkResolvers"), "*.dll", SearchOption.AllDirectories))
            .Append(observer).Distinct(StringComparer.OrdinalIgnoreCase).Select(PinFile).ToImmutableArray();
        var selection = new LocalCompilerHost.Selection(PinFile(Path.GetFullPath(Path.Combine(sdk, @"..\..\dotnet.exe"))),
            PinFile(Path.Combine(roslyn, "csc.dll")), staged, At("temp"), runtime, []);
        var probe = Path.Combine(AppContext.BaseDirectory, "CscLaunchProbe.exe");
        IEnumerable<string> Support(string tool) => Directory.EnumerateFiles(Path.GetDirectoryName(tool)!)
            .Where(p => p.EndsWith(".dll") || p.EndsWith(".json")).Where(p => !p.Equals(tool, StringComparison.OrdinalIgnoreCase));
        var build = new LocalMsBuildCompiler.BuildSelection(projectPin, PinFile(Path.Combine(sdk, "MSBuild.dll")),
            Support(probe).Prepend(probe).Select(PinFile).ToImmutableArray(), At("response"), At("generated"),
            At("capture"), "net11.0", "Release") { AssetsFile = assetsPin };
        var tools = new LocalMsBuildCompiler.DiagnosticTools(PinFile(graph), PinFile(core),
            Support(graph).Concat(Support(core)).Select(PinFile).ToImmutableArray());
        Pin? semanticContext = null;
        if (contextPath is not null)
        {
            semanticContext = PinFile(contextPath);
            if (semanticContext.Sha256 != contextSha)
                throw new InvalidDataException("Local semantic context SHA differs from the caller pin.");
        }
        var predecessor = workspace?.ReadLocalPredecessor(projectId!, token);
        Guid invocationId = Guid.NewGuid();
        const long generation = 1;
        string intent = At("intent.json");
        File.WriteAllBytes(intent, JsonSerializer.SerializeToUtf8Bytes(new { id, invocationId, projectPin, restorePin, assetsPin,
            selection, build, tools, semanticContext, policyPin, producerProvenancePin, sandbox.AppContainerSid,
            packedTransitionCompanionPin = hostPackedCompanionPin,
            root, generation, timeoutTicks = timeout.Ticks,
            stagedWorkspace, retention = workspace is null ? null : new { projectId, claimId, predecessor }
        }, JsonSerializerOptions.Web));
        var scope = new LocalCompilerHost.Scope(invocationId, id, PinFile(intent).Sha256, root, generation, timeout)
        {
            DeadlineUtc = deadlineUtc,
            DeadlineStartTimestamp = deadlineStartTimestamp
        };
        var host = new LocalCompilerHost(sandbox.AppContainerSid);
        if (hostPackedCompanionPin is not null)
        {
            var prepared = await LocalMsBuildCompiler.RunFreshPackedTransitionPreparationAsync(host, scope, selection,
                build, tools, intent, semanticContext!, hostPackedCompanionPin, token,
                compilePackedTransition, packedCandidateReader).ConfigureAwait(false);
            var evidence = prepared.PackedTransitionPreparation ??
                throw new InvalidDataException("Missing Host-bound packed preparation receipt.");
            if (packedCandidateReader is null)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    schema = "hardwarebridge/local-packed-transition-preparation-observation/v1",
                    status = evidence.Compilation?.Status ?? "Prepared", preparation = "Prepared",
                    evidence.InvocationId, evidence.AttemptId,
                    evidence.CaptureSha256, evidence.ContextSha256, evidence.CompanionSha256,
                    evidence.SnapshotRequestSha256, evidence.LocalSnapshotSha256,
                    bindingSha256 = evidence.BindingSha256,
                    evidence.SemanticSnapshotSha256, evidence.SelectedMethodDocumentationId,
                    receiptSha256 = evidence.ReceiptSha256,
                    stageReceiptSha256 = evidence.Compilation?.ReceiptSha256,
                    hwirSha256 = evidence.Compilation?.HwirSha256,
                    hwirBytes = evidence.Compilation?.HwirBytes,
                    rtlSha256 = evidence.Compilation?.RtlSha256,
                    rtlBytes = evidence.Compilation?.RtlBytes,
                    compilation = evidence.Compilation?.Status ?? "NotRun", admission = "NotRun", publication = "NotRun"
                }, JsonSerializerOptions.Web));
            }
            else
            {
                var readerObservation = new
                {
                    schema = "hardwarebridge/local-packed-transition-candidate-observation/v1",
                    status = prepared.PackedCandidateReaderAccepted ? "CandidateOnlyVerified" : "Refused",
                    candidate = prepared.PackedCandidate,
                    compilation = evidence.Compilation?.Status ?? "NotRun",
                    admission = "NotRun", publication = "NotRun"
                };
                byte[] rawObservation = JsonSerializer.SerializeToUtf8Bytes(readerObservation, JsonSerializerOptions.Web);
                if (rawObservation.Length > 65_536)
                    throw new InvalidDataException("Packed candidate observation exceeds its Host byte bound.");
                Console.WriteLine(Encoding.UTF8.GetString(rawObservation));
            }
            if (evidence.Compilation?.Status == "Refused") return 2;
        }
        else if (workspace is null)
            await LocalMsBuildCompiler.RunFreshAsync(host, scope, selection,
                build, tools, intent, semanticContext, token, cscInputProjectionBridge,
                cscInputProjectionStageRoot).ConfigureAwait(false);
        else if (approveScalarSelection is not null)
            await LocalMsBuildCompiler.PrepareScalarResumeApproval(host, scope, selection, build, tools, intent,
                semanticContext!, workspace, projectId!, claimId, approveScalarSelection, retain!, authorize!,
                stagedWorkspace!, consumer!, token).RunAsync().ConfigureAwait(false);
        else
            await LocalMsBuildCompiler.RunFreshForPublicationAsync(host, scope, selection,
                build, tools, intent, semanticContext!, workspace, projectId!, claimId, retain!, token, authorize, stagedWorkspace, consumer).ConfigureAwait(false);
        return 0;

        Pin PinFile(string file)
        {
            token.ThrowIfCancellationRequested();
            using var stream = GeneratedOutputCapture.OpenPinnedRead(Path.GetFullPath(file));
            if (stream.Length is < 1 or > 134217728) throw new InvalidDataException("Invalid Local file length.");
            return new(Path.GetFullPath(file), Convert.ToHexStringLower(SHA256.HashData(stream)));
        }
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}
