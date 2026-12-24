using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareBridge.CscLaunchProbe;
using Microsoft.Win32.SafeHandles;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>One compiler invocation from a trusted, host-launched Windows MSBuild project.</summary>
public static class LocalMsBuildCompiler
{
    public const string PipeEnvironment = "CW_LOCAL_CSC_PIPE_V1";
    private const string HostEnvironment = "CW_LOCAL_CSC_HOST_PID_V1";
    private const int FrameLimit = 128 * 1024;
    private const int LocalPackedBindingLimit = 256 * 1024;
    private static readonly UTF8Encoding Wire = new(false, true);

    public sealed record BuildSelection(LocalCompilerHost.ImagePin Project, LocalCompilerHost.ImagePin MSBuild,
        ImmutableArray<LocalCompilerHost.ImagePin> ProbeFiles, string ResponseRoot, string GeneratedRoot, string CaptureDirectory,
        string TargetFramework, string Configuration, string? RuntimeIdentifier = null)
    {
        /// <summary>Retain the MSBuild binary log with imports in the private capture directory.</summary>
        public bool CapturePrivateImportLog { get; init; }
        public LocalCompilerHost.ImagePin? AssetsFile { get; init; }
        public LocalCompilerHost.ImagePin? LockFile { get; init; }
    }

    public sealed record ImportLog(string Path, long Bytes, string Sha256);
    public sealed record ProcessImageObservation(string Path, string Sha256, long Bytes);

    public sealed record DiagnosticTools(LocalCompilerHost.ImagePin GraphTool,
        LocalCompilerHost.ImagePin CoreCli, ImmutableArray<LocalCompilerHost.ImagePin> Dependencies);

    public sealed record VerifiedObservation(Completion Attempt, string ProjectionPath,
        string ProjectionSha256, string EnvelopePath, string EnvelopeSha256)
    {
        public LocalPackedTransitionPreparation? PackedTransitionPreparation { get; internal init; }
    }

    public sealed record LocalPackedTransitionPreparation(Guid InvocationId, Guid AttemptId,
        string ReceiptPath, string ReceiptSha256,
        string BindingPath, string BindingSha256, string CaptureSha256, string SnapshotRequestSha256,
        string LocalSnapshotSha256, string ContextSha256, string CompanionSha256,
        string SemanticSnapshotSha256, string SelectedMethodDocumentationId);

    public sealed record Completion(LocalCompilerHost.Completion Compiler, BuildSelection Build,
        int MSBuildProcessId, long MSBuildCreatedUtc, int ProbeProcessId, long ProbeCreatedUtc)
    {
        public ImportLog? PrivateImportLog { get; internal init; }
        public ProcessImageObservation? MSBuildHostImage { get; internal init; }
    }

    /// <summary>Run Windows capture and the pinned diagnostic readers under one Host deadline.
    /// The Host owns the private capture directory and all tool and runtime pins.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static async Task<VerifiedObservation> RunAndVerifyAsync(LocalCompilerHost host,
        LocalCompilerHost.Scope scope, LocalCompilerHost.Selection compiler, BuildSelection build,
        DiagnosticTools tools, string requestPath, string snapshotSha256, string symbolSha256,
        IReadOnlyDictionary<string, string> logicalPaths, CancellationToken token = default) =>
        await RunVerifiedAsync(host, scope, compiler, build, tools, requestPath, snapshotSha256, symbolSha256,
            logicalPaths, false, null, token).ConfigureAwait(false);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static Task<VerifiedObservation> RunFreshAsync(LocalCompilerHost host, LocalCompilerHost.Scope scope,
        LocalCompilerHost.Selection compiler, BuildSelection build, DiagnosticTools tools, string intent, LocalCompilerHost.ImagePin? context, CancellationToken token) =>
        RunVerifiedAsync(host, scope, compiler, build, tools, intent, "", "", new Dictionary<string, string>(), true, context, token);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static Task<VerifiedObservation> RunFreshPackedTransitionPreparationAsync(LocalCompilerHost host,
        LocalCompilerHost.Scope scope, LocalCompilerHost.Selection compiler, BuildSelection build,
        DiagnosticTools tools, string intent, LocalCompilerHost.ImagePin context,
        LocalCompilerHost.ImagePin companion, CancellationToken token) =>
        RunVerifiedAsync(host, scope, compiler, build, tools, intent, "", "",
            new Dictionary<string, string>(), true, context, token, packedCompanionPin: companion);

    /// <summary>Retain one fresh Local result inside the live Host attempt. The callback
    /// receives no CAS authority. Handles expire when it returns.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static Task<VerifiedObservation> RunFreshForPublicationAsync(LocalCompilerHost host,
        LocalCompilerHost.Scope scope, LocalCompilerHost.Selection compiler, BuildSelection build,
        DiagnosticTools tools, string intent, LocalCompilerHost.ImagePin context,
        CoreHlsCaptureEngineV1 workspace, string projectId, Guid claimId,
        Func<LocalPublicationScope, CancellationToken, Task> retain, CancellationToken token = default,
        Func<LocalPublicationScope.PublicationAuthorizationRequest, CancellationToken, Task<bool>>? authorize = null, string? stagedWorkspace = null,
        LocalPublicationScope.PublicationConsumer? consumer = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(retain);
        if (claimId == Guid.Empty) throw new ArgumentException("Expected the original publication claim.", nameof(claimId));
        return RunVerifiedAsync(host, scope, compiler, build, tools, intent, "", "",
            new Dictionary<string, string>(), true, context, token, workspace, projectId, claimId, retain, authorize, stagedWorkspace, consumer);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<VerifiedObservation> RunVerifiedAsync(LocalCompilerHost host, LocalCompilerHost.Scope scope,
        LocalCompilerHost.Selection compiler, BuildSelection build, DiagnosticTools tools, string requestPath,
        string snapshotSha256, string symbolSha256, IReadOnlyDictionary<string, string> logicalPaths, bool fresh,
        LocalCompilerHost.ImagePin? context, CancellationToken token,
        CoreHlsCaptureEngineV1? workspace = null, string? projectId = null, Guid claimId = default,
        Func<LocalPublicationScope, CancellationToken, Task>? retain = null,
        Func<LocalPublicationScope.PublicationAuthorizationRequest, CancellationToken, Task<bool>>? authorize = null, string? stagedWorkspace = null,
        LocalPublicationScope.PublicationConsumer? consumer = null,
        LocalCompilerHost.ImagePin? packedCompanionPin = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (scope.Timeout < TimeSpan.FromMilliseconds(1) || scope.Timeout > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(scope));
        if (packedCompanionPin is not null && (!fresh || context is null || workspace is not null ||
            !Path.IsPathFullyQualified(packedCompanionPin.Path) || !IsSha256(packedCompanionPin.Sha256)))
            throw new InvalidDataException("Packed preparation requires a fresh non-publication Host capture and independent companion pin.");
        long startTime = Stopwatch.GetTimestamp();
        DateTimeOffset deadlineUtc = DateTimeOffset.UtcNow.Add(scope.Timeout);
        lifetime.CancelAfter(scope.Timeout);
        var live = lifetime.Token;
        using var publication = workspace is null ? null : new LocalPublicationScope(workspace,
            projectId!, claimId, scope, deadlineUtc, CheckLive, live, authorize, stagedWorkspace, consumer);
        var paths = logicalPaths.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
        requestPath = CanonicalPath(requestPath);
        string root = UnderRoot(build.CaptureDirectory, scope.Root);
        using var rootLease = GeneratedOutputCapture.PinDirectoryIdentity(root);
        using var contextFile = context is null ? null : Open(context, live, 12 * 1024 * 1024);
        using var packedCompanionFile = packedCompanionPin is null ? null : Open(packedCompanionPin, live, 8 * 1024 * 1024);
        using var request = Open(new LocalCompilerHost.ImagePin(requestPath, scope.RequestSha256),
            live, fresh ? 4 * 1024 * 1024 : 128L * 1024 * 1024);
        using var dotnet = Open(compiler.Dotnet, live);
        using var graph = Open(tools.GraphTool, live);
        using var core = Open(tools.CoreCli, live);
        using var assets = build.AssetsFile is { } assetsPin ? Open(assetsPin, live) : null;
        using var lockFile = build.LockFile is { } lockPin ? Open(lockPin, live) : null;
        if (tools.Dependencies.IsDefaultOrEmpty || tools.Dependencies.Length > 256)
            throw new InvalidDataException("Expected pinned diagnostic tool dependencies.");
        var held = new Stack<IDisposable>();
        Exception? executionFailure = null;
        var retainedDocuments = new List<LocalCompilerHost.ImagePin>();
        LocalCompilerHost.ImagePin? hostPolicy = null;
        string? producerSourceSnapshotSha256 = null;
        string? producerProvenanceSha256 = null;
        try
        {
            if (fresh)
            {
                request.Position = 0;
                byte[] intentBytes = new byte[checked((int)request.Length)];
                await request.ReadExactlyAsync(intentBytes, live).ConfigureAwait(false);
                using var intentDocument = JsonDocument.Parse(intentBytes,
                    new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
                if (publication is not null)
                {
                    var intent = intentDocument.RootElement;
                    // The public caller supplies the launch arguments separately from intent.json.
                    // Compare exact Host encodings, including ordered tool and runtime pins.
                    void Match<T>(string name, T expected)
                    {
                        if (intent.GetProperty(name).GetRawText() != JsonSerializer.Serialize(expected, JsonSerializerOptions.Web))
                            throw new InvalidDataException($"Local Host intent differs from {name}.");
                    }
                    Match("id", scope.AttemptId);
                    Match("invocationId", scope.InvocationId);
                    Match("root", CanonicalPath(scope.Root));
                    Match("generation", scope.Generation);
                    Match("timeoutTicks", scope.Timeout.Ticks);
                    Match("selection", compiler);
                    Match("build", build);
                    Match("tools", tools);
                    Match("semanticContext", context);
                    Match("appContainerSid", host.AppContainerSid);
                    Match("packedTransitionCompanionPin", packedCompanionPin);
                    Match("retention", new { projectId, claimId, predecessor = publication.Predecessor });
                    if (stagedWorkspace is not null || intent.TryGetProperty("stagedWorkspace", out _))
                        Match("stagedWorkspace", stagedWorkspace);
                    if (stagedWorkspace is not null)
                    {
                        if (authorize is null || consumer is null || !StringComparer.OrdinalIgnoreCase.Equals(CanonicalPath(stagedWorkspace), stagedWorkspace))
                            throw new InvalidDataException("Expected a canonical Host staging directory.");
                        var parents = new Stack<string>();
                        for (DirectoryInfo? directory = new(stagedWorkspace); directory?.Parent is not null; directory = directory.Parent)
                        {
                            CheckLive();
                            parents.Push(directory.FullName);
                        }
                        foreach (string parent in parents)
                        {
                            CheckLive();
                            held.Push(GeneratedOutputCapture.PinDirectoryIdentity(parent));
                        }
                    }
                    if (intent.TryGetProperty("producerProvenancePin", out var provenance) &&
                        provenance.ValueKind != JsonValueKind.Null)
                    {
                        var pin = new LocalCompilerHost.ImagePin(provenance.GetProperty("path").GetString()!,
                            Digest(provenance, "sha256"));
                        var provenanceFile = Open(pin, live, 65_536);
                        held.Push(provenanceFile);
                        provenanceFile.Position = 0;
                        byte[] provenanceBytes = new byte[checked((int)provenanceFile.Length)];
                        await provenanceFile.ReadExactlyAsync(provenanceBytes, live).ConfigureAwait(false);
                        using var document = JsonDocument.Parse(provenanceBytes,
                            new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
                        var producer = document.RootElement;
                        if (producer.ValueKind != JsonValueKind.Object || producer.EnumerateObject().Count() != 3 ||
                            producer.GetProperty("schema").GetString() != "hardwarebridge/local-producer-provenance/v1" ||
                            Digest(producer, "producerImageSha256") != tools.CoreCli.Sha256)
                            throw new InvalidDataException("Local producer provenance differs from the selected Core image.");
                        producerSourceSnapshotSha256 = Digest(producer, "producerSourceSnapshotSha256");
                        producerProvenanceSha256 = pin.Sha256;
                        retainedDocuments.Add(pin);
                    }
                }
                if (intentDocument.RootElement.TryGetProperty("policyPin", out var policy) && policy.ValueKind != JsonValueKind.Null)
                {
                    var pin = new LocalCompilerHost.ImagePin(policy.GetProperty("path").GetString()!,
                        policy.GetProperty("sha256").GetString()!);
                    held.Push(Open(pin, live, 65_536));
                    retainedDocuments.Add(pin);
                    hostPolicy = pin;
                }
            }
            // MSBuild may load SDK images before the compiler lease is consumed.
            // Retain the same files through both diagnostic readers.
            if (compiler.RuntimeFiles.IsDefault || compiler.RuntimeFiles.Length > 4096)
                throw new InvalidDataException("A bounded runtime inventory is required.");
            long runtimeBytes = 0;
            foreach (var image in compiler.RuntimeFiles.Prepend(compiler.Compiler))
            {
                var stream = Open(image, live, 512L * 1024 * 1024);
                held.Push(stream);
                if ((runtimeBytes += stream.Length) > 8L * 1024 * 1024 * 1024)
                    throw new InvalidDataException("Local runtime inventory exceeds its byte budget.");
            }
            foreach (var dependency in tools.Dependencies) held.Push(Open(dependency, live));
            if (publication is not null)
            {
                if (build.ProbeFiles.IsDefaultOrEmpty || build.ProbeFiles.Length > 256)
                    throw new InvalidDataException("Invalid Host probe inventory.");
                held.Push(Open(build.MSBuild, live));
                foreach (var probe in build.ProbeFiles) held.Push(Open(probe, live));
            }
            CheckLive();
            if (stagedWorkspace is not null && (hostPolicy is null || producerProvenanceSha256 is null))
                throw new InvalidDataException("Local publication requires verified policy and producer provenance.");
            if (hostPolicy is { } policyPin)
                await RunReaderAsync(tools.CoreCli.Path, "csharp-hls", "verify-local-policy",
                    policyPin.Path, policyPin.Sha256).ConfigureAwait(false);
            // The one-shot launch lease inherits the remaining Host attempt budget.
            var remaining = scope.Timeout - Stopwatch.GetElapsedTime(startTime);
            if (remaining < TimeSpan.FromMilliseconds(1))
                throw new OperationCanceledException("Local attempt expired before MSBuild.", live);
            Completion attempt = await RunAsync(host, scope with { Timeout = remaining }, compiler,
                build with { CapturePrivateImportLog = true }, live).ConfigureAwait(false);
            if (attempt.Compiler.ExitCode != 0 || attempt.PrivateImportLog is not { } log)
                throw new InvalidDataException("MSBuild did not supply a successful Local capture.");
            if (publication is not null && !attempt.Compiler.Images
                .Select(image => new LocalCompilerHost.ImagePin(image.Path, image.Sha256))
                .SequenceEqual(compiler.RuntimeFiles.Prepend(compiler.Compiler).Prepend(compiler.Dotnet)))
                throw new InvalidDataException("Local compiler images differ from the ordered Host selection.");
            using var binlog = Open(new LocalCompilerHost.ImagePin(log.Path, log.Sha256), live);
            retainedDocuments.Add(new(log.Path, log.Sha256));
            if (build.AssetsFile is { } retainedAssets) retainedDocuments.Add(retainedAssets);
            if (build.LockFile is { } retainedLock) retainedDocuments.Add(retainedLock);
            LocalCompilerHost.ImagePin? generatedReceipt = null;
            if (fresh)
            {
                if (attempt.Compiler.Capture is not { GeneratedCaptureDirectory: { } generated,
                    GeneratedOutputReceiptSha256: { } receiptSha })
                    throw new InvalidDataException("Generated-output receipt is unavailable.");
                generatedReceipt = new(UnderRoot(generated + ".receipt.json", root), receiptSha);
                retainedDocuments.Add(generatedReceipt);
                held.Push(Open(generatedReceipt, live, 8 * 1024 * 1024));
            }
            string projection = Path.Combine(root, scope.AttemptId.ToString("N") + ".imports.json");
            string envelope = Path.Combine(root, scope.AttemptId.ToString("N") + ".local-attempt.json");
            await RunReaderAsync(tools.GraphTool.Path, "project-local-imports-v1", log.Path, log.Sha256, projection)
                .ConfigureAwait(false);
            using var projectionFile = GeneratedOutputCapture.OpenPinnedRead(projection);
            if (projectionFile.Length is < 1 or > 8 * 1024 * 1024)
                throw new InvalidDataException("Local import projection exceeds its byte budget.");
            byte[] projectionBytes = new byte[(int)projectionFile.Length];
            await projectionFile.ReadExactlyAsync(projectionBytes, live).ConfigureAwait(false);
            if (projectionFile.ReadByte() != -1) throw new IOException("Projection changed while reading.");
            string projectionSha = Convert.ToHexStringLower(SHA256.HashData(projectionBytes));
            var loads = VerifyTaskInputs(attempt, projectionBytes, live);
            string executionSha = "";
            string? imagesSha = null;
            string? isolationSha = null;
            string? isolationReceiptSha = null;
            string? runtimeInventorySha = null;
            string? resolverRuntimeSha = null;
            if (fresh)
            {
                var run = attempt.Compiler;
                LocalCompilerHost.ImagePin? generatorReport = null;
                string report = Path.Combine(compiler.TempDirectory, "roslyn-events.json");
                if (File.Exists(report))
                {
                    using var original = GeneratedOutputCapture.OpenPinnedRead(report);
                    if (original.Length is > 0 and <= 4 * 1024 * 1024)
                    {
                        byte[] reportBytes = new byte[(int)original.Length];
                        await original.ReadExactlyAsync(reportBytes, live).ConfigureAwait(false);
                        string destination = Path.Combine(root, scope.AttemptId.ToString("N") + ".csc-report.json");
                        await using (var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            await file.WriteAsync(reportBytes, live).ConfigureAwait(false);
                        generatorReport = new(destination, Convert.ToHexStringLower(SHA256.HashData(reportBytes)));
                        retainedDocuments.Add(generatorReport);
                        held.Push(Open(generatorReport, live, 4 * 1024 * 1024));
                    }
                }
                LocalCompilerHost.ImagePin? traceProjection = null;
                if (run.Capture?.Trace is { } trace)
                {
                    retainedDocuments.Add(trace);
                    held.Push(Open(trace, live, 16 * 1024 * 1024));
                    string traceOutput = Path.Combine(root, scope.AttemptId.ToString("N") + ".csc-trace.json");
                    string probeDll = Path.Combine(Path.GetDirectoryName(build.ProbeFiles[0].Path)!, "CscLaunchProbe.dll");
                    var probePin = build.ProbeFiles.Single(pin => StringComparer.OrdinalIgnoreCase.Equals(pin.Path, probeDll));
                    held.Push(Open(probePin, live));
                    await RunReaderAsync(probeDll, "--project-local-csc-trace-v1", trace.Path, trace.Sha256,
                        run.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), traceOutput).ConfigureAwait(false);
                    var stream = GeneratedOutputCapture.OpenPinnedRead(traceOutput);
                    held.Push(stream);
                    if (stream.Length is < 1 or > 8 * 1024 * 1024)
                        throw new InvalidDataException("Local compiler trace projection exceeds its byte budget.");
                    traceProjection = new(traceOutput, Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, live)));
                    retainedDocuments.Add(traceProjection);
                }
                // RunAsync returns only after both jobs drain. Only the compiler
                // has the AppContainer token that the Host verifies before resume.
                var isolation = new
                {
                    compilerAppContainerSid = host.AppContainerSid,
                    compilerTokenVerified = true,
                    compilerJobDrained = true,
                    msBuildJobDrained = true
                };
                var msBuildHostImage = attempt.MSBuildHostImage ??
                    throw new InvalidDataException("Missing MSBuild process image.");
                byte[] isolationBytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "hardwarebridge/local-isolation-observation/v1",
                    scope.AttemptId, scope.InvocationId, intentSha256 = scope.RequestSha256, deadlineUtc,
                    hostProcessId = Environment.ProcessId,
                    compilerProcessId = run.ProcessId, compilerCreatedUtc = run.CreationFileTimeUtc,
                    attempt.MSBuildProcessId, attempt.MSBuildCreatedUtc, attempt.ProbeProcessId, attempt.ProbeCreatedUtc,
                    msBuildHostImageSha256 = msBuildHostImage.Sha256, isolation
                }, JsonSerializerOptions.Web);
                isolationReceiptSha = await RetainObservationAsync(".isolation.json", isolationBytes, 8192).ConfigureAwait(false);
                byte[] runtimeInventory = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "hardwarebridge/local-runtime-inventory/v1",
                    scope.AttemptId, scope.InvocationId, intentSha256 = scope.RequestSha256,
                    msBuildHostImage, build.MSBuild, compiler = compiler.Compiler, run.Images,
                    resolverRuntimeLoads = loads.Loads, closure = loads.Status
                }, JsonSerializerOptions.Web);
                runtimeInventorySha = await RetainObservationAsync(".runtime-inventory.json", runtimeInventory,
                    4 * 1024 * 1024).ConfigureAwait(false);

                byte[] evidence = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    scope.AttemptId, scope.InvocationId, hostProcessId = Environment.ProcessId, intentSha256 = scope.RequestSha256,
                    run.ProcessId, run.CreationFileTimeUtc, run.ExitCode, run.Images,
                    isolation, isolationReceiptSha256 = isolationReceiptSha, deadlineUtc,
                    trace = run.Capture?.Trace, traceProjection, generatorReport,
                    attempt.MSBuildProcessId, attempt.MSBuildCreatedUtc, attempt.ProbeProcessId, attempt.ProbeCreatedUtc,
                    msBuildHostImage, runtimeInventorySha256 = runtimeInventorySha,
                    run.Capture!.ResponseSha256, run.Capture.GeneratedOutputReceiptSha256,
                    projectionSha256 = projectionSha, build.AssetsFile, build.LockFile,
                    resolverRuntimeLoads = loads.Loads,
                    loads.ReportedLoads, loads.PinnedLoads, unmatchedLoads = loads.UnpinnedLoads, closure = loads.Status
                }, JsonSerializerOptions.Web);
                if (evidence.Length > 4 * 1024 * 1024) throw new InvalidDataException("Execution record exceeds bound.");
                string execution = Path.Combine(root, scope.AttemptId.ToString("N") + ".execution.json");
                await using (var stream = new FileStream(execution, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await stream.WriteAsync(evidence, live).ConfigureAwait(false);
                executionSha = Convert.ToHexStringLower(SHA256.HashData(evidence));
                if (publication is not null)
                {
                    using var document = JsonDocument.Parse(evidence);
                    string rawImages = document.RootElement.GetProperty("images").GetRawText();
                    imagesSha = Convert.ToHexStringLower(SHA256.HashData(Wire.GetBytes(rawImages)));
                    string rawIsolation = document.RootElement.GetProperty("isolation").GetRawText();
                    isolationSha = Convert.ToHexStringLower(SHA256.HashData(Wire.GetBytes(rawIsolation)));
                    string rawRuntime = document.RootElement.GetProperty("resolverRuntimeLoads").GetRawText();
                    resolverRuntimeSha = Convert.ToHexStringLower(SHA256.HashData(Wire.GetBytes(rawRuntime)));
                }
                held.Push(Open(new LocalCompilerHost.ImagePin(execution, executionSha), live));
            }
            byte[] bytes = fresh ? FreshInputs(attempt, projectionSha, executionSha, generatedReceipt!) : EncodeObservation(attempt, snapshotSha256, symbolSha256, projectionSha, paths);
            string envelopeSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            await using (var file = new FileStream(envelope, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await file.WriteAsync(bytes, live).ConfigureAwait(false);
            using var envelopeFile = Open(new LocalCompilerHost.ImagePin(envelope, envelopeSha), live);
            JsonElement? preparedScalar = null;
            LocalPackedTransitionPreparation? packedPreparation = null;
            LocalPublicationScope.PublicationDocument? resumedBir = null;
            CoreHlsLocalPublishedProject? resumedOrigin = null;
            string? expectedResumedHwirSha256 = null;
            bool resumeScalar = publication is not null && Environment.GetEnvironmentVariable("CW_LOCAL_RESUME_SCALAR") == "1";
            bool usePredecessorReadLease = resumeScalar &&
                Environment.GetEnvironmentVariable("CW_LOCAL_PREDECESSOR_READ_LEASE_V1") == "1";
            if (fresh)
            {
                string snapshotPath = Path.Combine(root, "snapshot-request.json");
                string[] snapshotArguments = ["csharp-hls", "snapshot-local-capture", envelope, envelopeSha, snapshotPath];
                if (context is not null)
                    snapshotArguments = [.. snapshotArguments, "--semantic-context", context.Path,
                        "--semantic-context-sha256", context.Sha256];
                await RunReaderAsync(tools.CoreCli.Path, snapshotArguments).ConfigureAwait(false);
                if (packedCompanionPin is not null)
                {
                    string packedResultPath = Path.Combine(root, "packed-transition-prepared.json");
                    await RunReaderAsync(tools.CoreCli.Path, "csharp-hls", "prepare-local-packed-transition-v1",
                        envelope, envelopeSha, snapshotPath, context!.Path, context.Sha256,
                        packedCompanionPin.Path, packedCompanionPin.Sha256, packedResultPath).ConfigureAwait(false);
                    CheckLive();
                    var receiptPin = ReadPackedPreparationReceipt(packedResultPath, out var receiptJson);
                    using (receiptJson)
                    {
                        JsonElement receipt = receiptJson.RootElement;
                        string requestSha = Digest(receipt, "requestSha256");
                        string packedRequestPath = packedResultPath + ".request.json";
                        string expectedRequestFile = Path.GetFileName(packedRequestPath);
                        if (receipt.GetProperty("schema").GetString() != "circuitweave.local-packed-transition-prepared/v1" ||
                            receipt.GetProperty("status").GetString() != "Prepared" ||
                            receipt.GetProperty("invocationId").GetGuid() != scope.InvocationId ||
                            receipt.GetProperty("attemptId").GetGuid() != scope.AttemptId ||
                            Digest(receipt, "captureSha256") != envelopeSha ||
                            Digest(receipt, "contextSha256") != context!.Sha256 ||
                            Digest(receipt, "companionSha256") != packedCompanionPin.Sha256 ||
                            receipt.GetProperty("profileId").GetString() != "hwp-packed-transition-v1" ||
                            receipt.GetProperty("compilation").GetString() != "NotRun" ||
                            receipt.GetProperty("publication").GetString() != "NotRun" ||
                            receipt.GetProperty("requestFile").GetString() != expectedRequestFile)
                            throw new InvalidDataException("Packed preparation receipt differs from the live Host pins.");
                        string method = receipt.GetProperty("selectedMethodDocumentationId").GetString() ?? "";
                        long requestBytes = receipt.GetProperty("requestBytes").GetInt64();
                        if (method.Length is < 1 or > 4096 || requestBytes is < 1 or > LocalPackedBindingLimit)
                            throw new InvalidDataException("Packed preparation receipt exceeds its field bounds.");
                        var requestPin = new LocalCompilerHost.ImagePin(packedRequestPath, requestSha);
                        var requestFile = Open(requestPin, live, LocalPackedBindingLimit);
                        held.Push(requestFile);
                        if (requestFile.Length != requestBytes)
                            throw new InvalidDataException("Packed prepared request length differs from its receipt.");
                        requestFile.Position = 0;
                        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(requestFile, live).ConfigureAwait(false)) != requestSha)
                            throw new InvalidDataException("Packed prepared request bytes differ from their receipt SHA.");
                        requestFile.Position = 0;
                        using (var binding = JsonDocument.Parse(requestFile,
                                   new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false }))
                        {
                            JsonElement value = binding.RootElement;
                            if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 13 ||
                                value.GetProperty("schema").GetString() != "circuitweave.local-packed-transition-binding/v1" ||
                                value.GetProperty("status").GetString() != "Bound" ||
                                value.GetProperty("invocationId").GetGuid() != scope.InvocationId ||
                                value.GetProperty("attemptId").GetGuid() != scope.AttemptId ||
                                Digest(value, "manifestSha256") != envelopeSha ||
                                Digest(value, "contextSha256") != context.Sha256 ||
                                Digest(value, "companionSha256") != packedCompanionPin.Sha256 ||
                                Digest(value, "semanticSnapshotSha256") != Digest(receipt, "semanticSnapshotSha256") ||
                                value.GetProperty("profileId").GetString() != "hwp-packed-transition-v1" ||
                                value.GetProperty("selectedMethodDocumentationId").GetString() != method ||
                                value.GetProperty("transition").ValueKind != JsonValueKind.Object)
                                throw new InvalidDataException("Packed Local binding sidecar differs from the active Host receipt.");
                            string snapshotRequestSha = Digest(value, "snapshotRequestSha256");
                            string localSnapshotSha = Digest(value, "localSnapshotSha256");
                            using var snapshotRequest = Open(new LocalCompilerHost.ImagePin(snapshotPath, snapshotRequestSha), live,
                                CoreCSharpHlsRequestV2.MaxRequestBytes);
                            snapshotRequest.Position = 0;
                            using var snapshotJson = JsonDocument.Parse(snapshotRequest,
                                new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
                            if (snapshotJson.RootElement.GetProperty("invocationId").GetGuid() != scope.InvocationId ||
                                snapshotJson.RootElement.GetProperty("attemptId").GetGuid() != scope.AttemptId ||
                                Digest(snapshotJson.RootElement, "snapshotSha256") != localSnapshotSha)
                                throw new InvalidDataException("Packed binding differs from the exact Host snapshot request.");
                            packedPreparation = new(scope.InvocationId, scope.AttemptId, receiptPin.Path, receiptPin.Sha256,
                                packedRequestPath, requestSha, envelopeSha, snapshotRequestSha, localSnapshotSha,
                                context.Sha256, packedCompanionPin.Sha256,
                                Digest(receipt, "semanticSnapshotSha256"), method);
                        }
                        held.Push(Open(receiptPin, live, 65_536));
                    }
                    CheckLive();
                }
                if (publication is not null && context is not null &&
                    (resumeScalar || Environment.GetEnvironmentVariable("CW_LOCAL_PREPARE_SCALAR") == "1"))
                {
                    string preparedPath = Path.Combine(root, "scalar-input-pins.json");
                    await RunReaderAsync(tools.CoreCli.Path, "csharp-hls", "prepare-local-scalar", envelope,
                        envelopeSha, snapshotPath, context.Path, context.Sha256, preparedPath).ConfigureAwait(false);
                    _ = RetainCoreFile(preparedPath, "circuitweave.local-scalar-input-pins/v1", out var preparedJson);
                    using (preparedJson)
                    {
                        var input = preparedJson.RootElement;
                        if (input.GetProperty("invocationId").GetGuid() != scope.InvocationId ||
                            input.GetProperty("attemptId").GetGuid() != scope.AttemptId ||
                            Digest(input, "manifestSha256") != envelopeSha ||
                            Digest(input, "contextSha256") != context.Sha256 ||
                            input.GetProperty("verifiedPolicySha256").GetString() != hostPolicy?.Sha256 ||
                            input.GetProperty("status").GetString() != "InputsResolved" ||
                            input.GetProperty("compilation").GetString() != "NotRun" ||
                            input.GetProperty("publication").GetString() != "NotRun")
                            throw new InvalidDataException("Prepared scalar inputs differ from the live Host attempt.");
                        preparedScalar = input.Clone();
                    }
                    CheckLive();
                }
                if (resumeScalar && preparedScalar is { } prepared)
                {
                    FileStream? selectedCapture = null;
                    var checkpointInputs = new LocalScalarCheckpointInputs(Digest(prepared, "semanticSnapshotSha256"),
                        Digest(prepared, "symbolDigest"), prepared.GetProperty("semanticProfile").GetString(),
                        context!.Sha256, tools.CoreCli.Sha256, compiler.Compiler.Sha256, build.MSBuild.Sha256,
                        producerSourceSnapshotSha256, hostPolicy?.Sha256, Digest(prepared, "companionSha256"));
                    try
                    {
                        if (usePredecessorReadLease)
                        {
                            var selected = publication!.ReadPreflightPredecessorBirAndLease(checkpointInputs, live);
                            selectedCapture = selected.CaptureHandle;
                            held.Push(selectedCapture);
                            (resumedBir, resumedOrigin, expectedResumedHwirSha256) =
                                (selected.Checkpoint, selected.Origin, selected.HwirSha256);
                        }
                        else
                        {
                            var selected = publication!.ReadPreflightPredecessorBir(checkpointInputs, live);
                            selectedCapture = selected.CaptureHandle;
                            held.Push(selectedCapture);
                            (resumedBir, resumedOrigin, expectedResumedHwirSha256) =
                                (selected.Checkpoint, selected.Origin, selected.HwirSha256);
                        }
                    }
                    catch (LocalScalarResumePolicyMismatchException) when (
                        Environment.GetEnvironmentVariable("CW_LOCAL_RECOMPILE_ON_POLICY_MISMATCH") == "1")
                    {
                        CheckLive();
                        resumeScalar = false;
                    }
                    if (resumedBir is not null)
                    {
                        string birPath = Path.Combine(root, "predecessor-scalar-bir.json");
                        await using (var file = new FileStream(birPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            await file.WriteAsync(resumedBir.Bytes.AsMemory(), live).ConfigureAwait(false);
                        held.Push(Open(new LocalCompilerHost.ImagePin(birPath, resumedBir.Sha256), live, 16 * 1024 * 1024));
                        if (usePredecessorReadLease)
                            _ = publication!.RenewPredecessorReadLease(live);
                        await RunReaderAsync(tools.CoreCli.Path, "csharp-hls", "resume-local-scalar", envelope,
                            envelopeSha, snapshotPath, context.Path, context.Sha256, Path.Combine(root, "scalar-stage.json"),
                            birPath, resumedBir.Sha256, checkpointInputs.SemanticSnapshotSha256!).ConfigureAwait(false);
                        selectedCapture!.Position = 0;
                        string heldCaptureSha256 = Convert.ToHexStringLower(
                            await SHA256.HashDataAsync(selectedCapture, live).ConfigureAwait(false));
                        if (heldCaptureSha256 != resumedOrigin!.CaptureSha256)
                            throw new LocalScalarResumeRefusedException(scope.AttemptId,
                                LocalScalarResumeRefusalReason.ResultPinMismatch,
                                "The held predecessor capture changed during scalar resume.");
                        var (confirmedBir, confirmedOrigin, confirmedHwirSha256, confirmedCapture) =
                            publication!.ReadPreflightPredecessorBir(checkpointInputs, live);
                        using var confirmedCaptureHandle = confirmedCapture;
                        if (confirmedOrigin != resumedOrigin || confirmedBir.Sha256 != resumedBir.Sha256 ||
                            confirmedHwirSha256 != expectedResumedHwirSha256)
                            throw new InvalidDataException("Local predecessor changed during scalar resume.");
                        if (usePredecessorReadLease)
                            _ = publication!.ReleasePredecessorReadLease(live);
                    }
                }
                if (context is not null && resumedBir is null && packedCompanionPin is null)
                    await RunReaderAsync(tools.CoreCli.Path, "csharp-hls", "compile-local-scalar", envelope,
                        envelopeSha, snapshotPath, context.Path, context.Sha256,
                        Path.Combine(root, "scalar-stage.json")).ConfigureAwait(false);
            }
            else await RunReaderAsync(tools.CoreCli.Path, "csharp-hls", "verify-local-capture", "--request", requestPath,
                "--request-sha256", scope.RequestSha256, "--observation", envelope,
                "--observation-sha256", envelopeSha, "--import-projection", projection).ConfigureAwait(false);
            CheckLive();
            if (publication is not null)
            {
                // Both files remain pinned, together with the capture and tool inventory,
                // through the callback. Historical files cannot mint this handle.
                var requestPin = RetainCoreFile(Path.Combine(root, "snapshot-request.json"),
                    "circuitweave.local-snapshot-request/v2", out var requestJson);
                using (requestJson)
                {
                    var resultPin = RetainCoreFile(Path.Combine(root, "scalar-stage.json"),
                        "circuitweave.local-scalar-stage/v2", out var resultJson);
                    LocalCompilationPins compilationPins;
                    using (resultJson)
                    {
                        var input = requestJson.RootElement;
                        var result = resultJson.RootElement;
                        string? verifiedPolicySha256 = result.TryGetProperty("verifiedPolicySha256", out var verifiedPolicy)
                            ? verifiedPolicy.GetString() : null;
                        string? verifiedSnapshotRequest = result.TryGetProperty("snapshotRequestSha256", out _)
                            ? Digest(result, "snapshotRequestSha256") : null;
                        if (result.GetProperty("invocationId").GetGuid() != scope.InvocationId ||
                            result.GetProperty("attemptId").GetGuid() != scope.AttemptId ||
                            input.GetProperty("invocationId").GetGuid() != scope.InvocationId ||
                            input.GetProperty("attemptId").GetGuid() != scope.AttemptId ||
                            result.GetProperty("manifestSha256").GetString() != envelopeSha ||
                            input.GetProperty("intentSha256").GetString() != scope.RequestSha256 ||
                            input.GetProperty("projectionSha256").GetString() != projectionSha ||
                            input.GetProperty("executionSha256").GetString() != executionSha ||
                            result.GetProperty("localSnapshotSha256").GetString() != input.GetProperty("snapshotSha256").GetString() ||
                            (verifiedSnapshotRequest is not null && verifiedSnapshotRequest != requestPin.Sha256) ||
                            result.GetProperty("contextSha256").GetString() != context!.Sha256 ||
                            verifiedPolicySha256 != hostPolicy?.Sha256 ||
                            result.GetProperty("status").GetString() != "CandidateOnly" ||
                            result.GetProperty("publication").GetString() != "NotRun")
                            throw new InvalidDataException("Local retention differs from this Host execution.");
                        if (preparedScalar is { } prepared &&
                            new[] { "localSnapshotSha256", "snapshotRequestSha256", "semanticSnapshotSha256",
                                "symbolDigest", "semanticProfile", "companionSha256" }.Any(name =>
                                prepared.GetProperty(name).GetString() != result.GetProperty(name).GetString()))
                            throw new InvalidDataException("Scalar compilation differs from the prepared input pins.");
                        string? hwirArtifactSha256 = null;
                        if (result.TryGetProperty("hwirArtifactSha256", out _))
                        {
                            var hwir = new LocalCompilerHost.ImagePin(resultPin.Path + ".hwir.json",
                                Digest(result, "hwirArtifactSha256"));
                            if (Digest(result, "hwirSha256") != hwir.Sha256)
                                throw new InvalidDataException("Local compilation result differs from the retained HWIR bytes.");
                            held.Push(Open(hwir, live, CoreCSharpHlsRequestV2.MaxRequestBytes));
                            retainedDocuments.Add(hwir);
                            hwirArtifactSha256 = hwir.Sha256;
                        }
                        string? companionArtifactSha256 = null;
                        if (result.TryGetProperty("retainedCompanion", out var retainedCompanion))
                        {
                            if (retainedCompanion.ValueKind != JsonValueKind.True)
                                throw new InvalidDataException("Invalid retained companion marker.");
                            var companion = new LocalCompilerHost.ImagePin(resultPin.Path + ".companion.json",
                                Digest(result, "companionSha256"));
                            held.Push(Open(companion, live, 12 * 1024 * 1024));
                            retainedDocuments.Add(companion);
                            companionArtifactSha256 = companion.Sha256;
                        }
                        string? designIndexSha256 = null;
                        string? designArtifactId = null;
                        if (result.TryGetProperty("designIndexSha256", out _))
                        {
                            var index = new LocalCompilerHost.ImagePin(resultPin.Path + ".design-index.json",
                                Digest(result, "designIndexSha256"));
                            var indexFile = Open(index, live, 2 * 1024 * 1024);
                            held.Push(indexFile);
                            indexFile.Position = 0;
                            byte[] indexBytes = new byte[checked((int)indexFile.Length)];
                            await indexFile.ReadExactlyAsync(indexBytes, live).ConfigureAwait(false);
                            using var indexJson = JsonDocument.Parse(indexBytes,
                                new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
                            var design = indexJson.RootElement;
                            var roots = design.GetProperty("roots");
                            if (design.GetProperty("schema").GetString() != "circuitweave.csharp-hls-design-index/v3" ||
                                roots.GetArrayLength() != 1 ||
                                Digest(design, "snapshotSha256") != Digest(result, "semanticSnapshotSha256") ||
                                Digest(design, "companionSha256") != companionArtifactSha256)
                                throw new InvalidDataException("Staged Local design index differs from the candidate.");
                            var designRoot = roots[0];

                            if (designRoot.GetProperty("rootId").GetString() != design.GetProperty("defaultRootId").GetString() ||
                                designRoot.GetProperty("status").GetString() != "CandidateHwirPublished" ||
                                Digest(designRoot, "designArtifactSha256") != hwirArtifactSha256 ||
                                Digest(designRoot, "canonicalHwirSha256") != hwirArtifactSha256 ||
                                Digest(designRoot, "symbolIdentitySha256") != Digest(result, "symbolDigest") ||
                                Digest(designRoot, "validatorDigest") != Digest(result, "validatorDigest"))
                                throw new InvalidDataException("Staged Local root differs from the verified HWIR candidate.");
                            retainedDocuments.Add(index);
                            designIndexSha256 = index.Sha256;
                            designArtifactId = designRoot.GetProperty("designArtifactId").GetString();
                            if (designArtifactId is not { Length: > 0 and <= 120 })
                                throw new InvalidDataException("Staged Local design artifact identity is missing.");
                        }
                        string? designProposalSha256 = null;
                        if (result.TryGetProperty("designProposalSha256", out var proposalDigest) &&
                            proposalDigest.ValueKind != JsonValueKind.Null)
                        {
                            if (designIndexSha256 is null)
                                throw new InvalidDataException("A Local design proposal requires a verified index.");
                            var proposal = new LocalCompilerHost.ImagePin(resultPin.Path + ".design-proposal.json",
                                Digest(result, "designProposalSha256"));
                            held.Push(Open(proposal, live, 4 * 1024 * 1024));
                            retainedDocuments.Add(proposal);
                            designProposalSha256 = proposal.Sha256;
                        }
                        string? semanticProfile = null;
                        if (result.TryGetProperty("semanticProfile", out var profile))
                        {
                            semanticProfile = profile.GetString();
                            contextFile!.Position = 0;
                            byte[] contextBytes = new byte[checked((int)contextFile.Length)];
                            await contextFile.ReadExactlyAsync(contextBytes, live).ConfigureAwait(false);
                            using var pinnedContext = JsonDocument.Parse(contextBytes,
                                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
                            if (semanticProfile is not { Length: > 0 and <= 256 } ||
                                semanticProfile != pinnedContext.RootElement.GetProperty("profileId").GetString())
                                throw new InvalidDataException("Local semantic profile differs from Host context.");
                        }
                        string? validatorDigest = result.TryGetProperty("validatorDigest", out _)
                            ? Digest(result, "validatorDigest") : null;
                        bool verifiedHwirTypesAndWidths = false;
                        bool verifiedHwirInterface = false;
                        if (result.TryGetProperty("hwirAssessment", out var assessment))
                        {
                            if (assessment.ValueKind != JsonValueKind.Object ||
                                assessment.EnumerateObject().Count() != (assessment.TryGetProperty("interfaces", out var interfaces) ? 5 : 4) ||
                                assessment.GetProperty("schema").GetString() != "circuitweave.local-hwir-assessment/v1" ||
                                Digest(assessment, "hwirArtifactSha256") != hwirArtifactSha256 ||
                                Digest(assessment, "validatorDigest") != validatorDigest ||
                                assessment.GetProperty("typesAndWidths").GetString() != "Passed")
                                throw new InvalidDataException("Local HWIR assessment differs from the pinned candidate validation.");
                            verifiedHwirTypesAndWidths = true;
                            if (interfaces.ValueKind != JsonValueKind.Undefined)
                            {
                                string? outcome = interfaces.GetString();
                                if (outcome is not ("Passed" or "NotRun"))
                                    throw new InvalidDataException("Invalid Local HWIR interface assessment.");
                                verifiedHwirInterface = outcome == "Passed";
                            }
                        }
                        bool verifiedSemanticAdmission = false;
                        bool verifiedPureScalarEffects = false;
                        if (result.TryGetProperty("semanticAdmission", out var semanticAdmission))
                        {
                            if (semanticAdmission.ValueKind != JsonValueKind.Object || semanticAdmission.EnumerateObject().Count() !=
                                (semanticAdmission.TryGetProperty("effectOrder", out var effectOrder) ? 6 : 5) ||
                                semanticAdmission.GetProperty("schema").GetString() != "circuitweave.local-semantic-admission/v1" ||
                                semanticAdmission.GetProperty("verdict").GetString() != "Admitted" ||
                                Digest(semanticAdmission, "sourceSha256") != Digest(input.GetProperty("symbol"), "sourceSha256") ||
                                Digest(semanticAdmission, "symbolDigest") != Digest(result, "symbolDigest") ||
                                semanticAdmission.GetProperty("semanticProfile").GetString() != semanticProfile)
                                throw new InvalidDataException("Local semantic admission differs from the pinned source or symbol.");
                            verifiedSemanticAdmission = true;
                            if (effectOrder.ValueKind != JsonValueKind.Undefined)
                            {
                                string? outcome = effectOrder.GetString();
                                if (outcome is not ("ProvenPure" or "NotRun"))
                                    throw new InvalidDataException("Invalid Local scalar effect assessment.");
                                verifiedPureScalarEffects = outcome == "ProvenPure";
                            }
                        }
                        string? behavioralBoundarySha256 = null;
                        string? behavioralReplayHwirSha256 = null;
                        bool verifiedAliasFreeScalarBoundary = false;
                        if (result.TryGetProperty("behavioralBoundarySha256", out var boundary) && boundary.ValueKind != JsonValueKind.Null)
                        {
                            if (!verifiedPureScalarEffects)
                                throw new InvalidDataException("Local scalar BIR requires admitted pure effects.");
                            behavioralBoundarySha256 = Digest(result, "behavioralBoundarySha256");
                            var bir = new LocalCompilerHost.ImagePin(resultPin.Path + ".scalar-bir.json", behavioralBoundarySha256);
                            var birFile = Open(bir, live, 16 * 1024 * 1024);
                            held.Push(birFile);
                            birFile.Position = 0;
                            verifiedAliasFreeScalarBoundary = await ReadAliasFreeScalarBoundaryAsync(birFile, live).ConfigureAwait(false);
                            retainedDocuments.Add(bir);
                        }
                        if (result.TryGetProperty("behavioralReplayHwirSha256", out var replay) && replay.ValueKind != JsonValueKind.Null)
                        {
                            behavioralReplayHwirSha256 = Digest(result, "behavioralReplayHwirSha256");
                            if (behavioralBoundarySha256 is null || behavioralReplayHwirSha256 != hwirArtifactSha256)
                                throw new InvalidDataException("Local scalar BIR replay differs from the retained canonical HWIR.");
                        }
                        bool verifiedStaticSchedule = false;
                        if (result.TryGetProperty("staticSchedule", out var schedule) && schedule.ValueKind != JsonValueKind.Null)
                        {
                            if (behavioralBoundarySha256 is null || schedule.ValueKind != JsonValueKind.Object ||
                                schedule.EnumerateObject().Count() != 6 ||
                                schedule.GetProperty("schema").GetString() != "circuitweave.local-static-schedule/v1" ||
                                schedule.GetProperty("model").GetString() != "SingleCombinationalStep" ||
                                Digest(schedule, "hwirArtifactSha256") != hwirArtifactSha256 ||
                                Digest(schedule, "validatorDigest") != validatorDigest)
                                throw new InvalidDataException("Local static schedule differs from the retained scalar candidate.");
                            var order = ReadScheduleIds(schedule.GetProperty("dependencyOrder"));
                            var operators = ReadScheduleIds(schedule.GetProperty("dedicatedOperators"));
                            if (order.Length == 0 || !operators.SequenceEqual(order.Where(operators.Contains)))
                                throw new InvalidDataException("Local dedicated operators differ from the static schedule.");
                            verifiedStaticSchedule = true;
                        }
                        var compilationTrace = ReadCompilationTrace(result);
                        bool verifiedFreshCompile = fresh && verifiedSnapshotRequest == requestPin.Sha256 &&
                            compilationTrace is not null && result.TryGetProperty("checkpointUse", out var checkpointUse) &&
                            checkpointUse.GetString() == "FreshWithoutCheckpoint";
                        bool verifiedResumedCompile = resumedBir is not null &&
                            verifiedSnapshotRequest == requestPin.Sha256 && compilationTrace is not null &&
                            result.GetProperty("checkpointUse").GetString() == "ResumedScalarBir" &&
                            behavioralBoundarySha256 == resumedBir.Sha256 &&
                            hwirArtifactSha256 == expectedResumedHwirSha256;
                        if (resumeScalar && !verifiedResumedCompile)
                            throw new LocalScalarResumeRefusedException(scope.AttemptId,
                                LocalScalarResumeRefusalReason.ResultPinMismatch,
                                "Local compilation result differs from the pinned predecessor BIR or HWIR.");
                        compilationPins = new(Digest(input, "snapshotSha256"), Digest(result, "semanticSnapshotSha256"),
                            Digest(input, "symbolSha256"), Digest(result, "symbolDigest"), Digest(result, "hwirSha256"))
                        {
                            DesignIndexSha256 = designIndexSha256,
                            DesignArtifactId = designArtifactId,
                            DesignProposalSha256 = designProposalSha256,
                            HwirArtifactSha256 = hwirArtifactSha256,
                            CompanionArtifactSha256 = companionArtifactSha256,
                            SemanticProfile = semanticProfile,
                            CompilationTrace = compilationTrace,
                            VerifiedSnapshotRequestSha256 = verifiedSnapshotRequest,
                            ValidatorDigest = validatorDigest,
                            VerifiedHwirTypesAndWidths = verifiedHwirTypesAndWidths,
                            VerifiedHwirInterface = verifiedHwirInterface,
                            VerifiedSemanticAdmission = verifiedSemanticAdmission,
                            BehavioralBoundarySha256 = behavioralBoundarySha256,
                            BehavioralReplayHwirSha256 = behavioralReplayHwirSha256,
                            VerifiedAliasFreeScalarBoundary = verifiedAliasFreeScalarBoundary,
                            VerifiedStaticSchedule = verifiedStaticSchedule,
                            VerifiedFreshCompile = verifiedFreshCompile,
                            VerifiedResumedCompile = verifiedResumedCompile,
                            ScalarCheckpointOrigin = verifiedResumedCompile ? resumedOrigin : null,
                            VerifiedPureScalarEffects = verifiedPureScalarEffects
                        };
                        retainedDocuments.Add(new(Path.Combine(root, "snapshot-request.json.analyzers.json"),
                            Digest(result, "analyzerProvenanceSha256")));
                    }
                    retainedDocuments.AddRange([requestPin, resultPin, new(envelope, envelopeSha),
                        new(projection, projectionSha),
                        new(Path.Combine(root, scope.AttemptId.ToString("N") + ".execution.json"), executionSha),
                        new(requestPath, scope.RequestSha256), context!]);
                    publication.Retain(new LocalRetainedRun(publication, requestPin, resultPin, envelopeSha, compilationPins,
                        retainedDocuments.ToImmutableArray(), new LocalHostExecutionPins(tools.CoreCli.Sha256,
                            build.MSBuild.Sha256, compiler.Compiler.Sha256, requestPin.Sha256, resultPin.Sha256,
                            executionSha, imagesSha ?? throw new InvalidDataException("Missing compiler inventory."))
                            {
                                IsolationObservationSha256 = isolationSha,
                                IsolationReceiptSha256 = isolationReceiptSha,
                                CompilerAppContainerSid = host.AppContainerSid,
                                RuntimeInventorySha256 = runtimeInventorySha,
                                SemanticContextSha256 = context!.Sha256,
                                CaptureEnvelopeSha256 = envelopeSha,
                                RuntimeObservation = new(loads.ReportedLoads, loads.PinnedLoads, loads.UnpinnedLoads),
                                ResolverRuntimeObservationSha256 = resolverRuntimeSha,
                                ProducerSourceSnapshotSha256 = producerSourceSnapshotSha256,
                                ProducerProvenanceSha256 = producerProvenanceSha256
                            })
                        { PolicySha256 = hostPolicy?.Sha256 });
                    publication.VerifyPredecessor(live);
                    publication.AdmitToStore(live);
                    // Verify the store-owned bytes, not just the ledger reference,
                    // before exposing admission to the original Host callback.
                    _ = publication.ReadAdmissionContext(live);
                    await retain!(publication, live).ConfigureAwait(false);
                    if (publication.ConfirmedPublication is null)
                        publication.VerifyPredecessor(live);
                    else
                        _ = publication.ReadConfirmedCommit(live);
                }
            }
            CheckLive();
            return new(attempt, projection, projectionSha, envelope, envelopeSha)
            { PackedTransitionPreparation = packedPreparation };
        }
        catch (Exception failure)
        {
            executionFailure = failure;
            publication?.PreserveConfirmedPublication(failure);
            throw;
        }
        finally
        {
            try
            {
                publication?.Dispose();
            }
            catch (Exception cleanup) when (executionFailure is not null && cleanup is not OutOfMemoryException)
            {
                executionFailure.Data["CircuitWeave.HardwareBridge.LocalLeaseCleanupFailure"] = cleanup;
            }
            finally
            {
                foreach (var file in held) file.Dispose();
            }
        }

        void CheckLive()
        {
            live.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(startTime) >= scope.Timeout)
                throw new OperationCanceledException("Local diagnostic attempt expired.", live);
        }

        async Task<string> RetainObservationAsync(string suffix, byte[] bytes, int limit)
        {
            CheckLive();
            if (bytes.Length is < 2 || bytes.Length > limit)
                throw new InvalidDataException("Local Host observation exceeds its byte budget.");
            string path = Path.Combine(root, scope.AttemptId.ToString("N") + suffix);
            await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await stream.WriteAsync(bytes, live).ConfigureAwait(false);
            string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var pin = new LocalCompilerHost.ImagePin(path, digest);
            held.Push(Open(pin, live, limit));
            retainedDocuments.Add(pin);
            return digest;
        }

        LocalCompilerHost.ImagePin RetainCoreFile(string path, string schema, out JsonDocument document)
        {
            CheckLive();
            var file = GeneratedOutputCapture.OpenPinnedRead(path);
            held.Push(file);
            long maximum = schema is "circuitweave.local-scalar-stage/v2" or "circuitweave.local-scalar-input-pins/v1" ? 65_536 : CoreCSharpHlsRequestV2.MaxRequestBytes;
            if (file.Length < 2 || file.Length > maximum)
                throw new InvalidDataException("Local retained document exceeds bounds.");
            byte[] raw = new byte[(int)file.Length];
            file.ReadExactly(raw);
            CheckLive();
            var parsed = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            try
            {
                var value = parsed.RootElement;
                if (value.GetProperty("schema").GetString() != schema ||
                    value.GetProperty("invocationId").GetGuid() != scope.InvocationId ||
                    value.GetProperty("attemptId").GetGuid() != scope.AttemptId)
                    throw new InvalidDataException("Local retained document belongs to another Host attempt.");
                document = parsed;
                return new(path, Convert.ToHexStringLower(SHA256.HashData(raw)));
            }
            catch { parsed.Dispose(); throw; }
        }

        static string Digest(JsonElement document, string name)
        {
            string value = document.GetProperty(name).GetString() ?? "";
            if (value.Length != 64 || value.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new InvalidDataException("Invalid Local compilation pin.");
            return value;
        }

        async Task<byte[]> ReadReaderErrorAsync(Stream stream)
        {
            const int maximumBytes = 8192;
            using var retained = new MemoryStream(maximumBytes);
            byte[] buffer = new byte[4096];
            int count;
            while ((count = await stream.ReadAsync(buffer, live).ConfigureAwait(false)) != 0)
                retained.Write(buffer, 0, Math.Min(count, maximumBytes - (int)retained.Length));
            return retained.ToArray();
        }

        async Task RunReaderAsync(string assembly, params string[] arguments)
        {
            CheckLive();
            var start = new ProcessStartInfo(compiler.Dotnet.Path)
            {
                UseShellExecute = false, StartSuspended = true, CreateNoWindow = true, WorkingDirectory = root,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string key in start.Environment.Keys.ToArray())
                if (key.ToUpperInvariant() is not ("SYSTEMROOT" or "WINDIR" or "SYSTEMDRIVE"))
                    start.Environment.Remove(key);
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(compiler.Dotnet.Path)!;
            start.Environment["TEMP"] = start.Environment["TMP"] = root;
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add(assembly);
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            using var job = CscCaptureHost.CompilerJob.Create(null);
            using var process = new Process { StartInfo = start };
            if (!process.Start()) throw new IOException("Local diagnostic reader did not start.");
            CscCaptureHost.CompilerJob.AttachAndResume(job, process, live, null);
            Task stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, live);
            Task<byte[]> stderr = ReadReaderErrorAsync(process.StandardError.BaseStream);
            try
            {
                await process.WaitForExitAsync(live).ConfigureAwait(false);
                CheckLive();
                if (process.ExitCode != 0)
                {
                    if (CscCaptureHost.CompilerJob.Empty(job))
                    {
                        byte[] diagnostic = await stderr.ConfigureAwait(false);
                        if (diagnostic.Length != 0)
                            await using (var file = new FileStream(Path.Combine(root, "diagnostic-reader-error.log"),
                                FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                await file.WriteAsync(diagnostic, live).ConfigureAwait(false);
                    }
                    throw new InvalidDataException($"Local diagnostic reader {Path.GetFileName(assembly)} refused the capture (exit {process.ExitCode}).");
                }

                // Process-exit notification can precede the job's final accounting update.
                long drainStarted = Stopwatch.GetTimestamp();
                while (!CscCaptureHost.CompilerJob.Empty(job))
                {
                    if (Stopwatch.GetElapsedTime(drainStarted) >= TimeSpan.FromMilliseconds(500))
                        throw new InvalidDataException($"Local diagnostic reader {Path.GetFileName(assembly)} left processes running.");
                    await Task.Delay(20, live).ConfigureAwait(false);
                }
                CheckLive();
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            }
            catch
            {
                if (!CscCaptureHost.CompilerJob.Empty(job)) CscCaptureHost.CompilerJob.Terminate(job);
                if (!CscCaptureHost.CompilerJob.WaitForEmpty(job))
                    throw new IOException("Local diagnostic reader tree drain could not be confirmed.");
                throw;
            }
        }
    }

    private enum GeneratorOutputStatus { NoAnalyzerInputs, ObservedEmpty, ObservedOutputs }

    private static LocalCompilerHost.ImagePin ReadPackedPreparationReceipt(string path, out JsonDocument document)
    {
        using FileStream file = GeneratedOutputCapture.OpenPinnedRead(path);
        if (file.Length is < 2 or > 65_536) throw new InvalidDataException("Packed preparation receipt exceeds its byte bound.");
        byte[] raw = new byte[checked((int)file.Length)];
        file.ReadExactly(raw);
        string sha = Convert.ToHexStringLower(SHA256.HashData(raw));
        JsonDocument parsed = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        try
        {
            JsonElement value = parsed.RootElement;
            if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 15 ||
                value.GetProperty("schema").GetString() != "circuitweave.local-packed-transition-prepared/v1" ||
                value.GetProperty("status").GetString() != "Prepared")
                throw new InvalidDataException("Invalid packed preparation receipt schema or status.");
            foreach (string field in new[] { "captureSha256", "contextSha256", "companionSha256", "requestSha256", "semanticSnapshotSha256" })
                if (!IsSha256(value.GetProperty(field).GetString())) throw new InvalidDataException("Invalid packed preparation SHA field.");
            document = parsed;
            return new(path, sha);
        }
        catch
        {
            parsed.Dispose();
            throw;
        }
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(character => char.IsAsciiHexDigitLower(character));

    private static byte[] FreshInputs(Completion attempt, string projectionSha256, string executionSha256, LocalCompilerHost.ImagePin receipt)
    {
        var scope = attempt.Compiler.RequestScope;
        var build = attempt.Build;
        var capture = attempt.Compiler.Capture ?? throw new InvalidDataException("Missing compiler capture.");
        if (capture.GeneratedFiles.IsDefault || capture.GeneratedOutputReceiptSha256 is null ||
            capture.DeclaredInputs.IsDefaultOrEmpty || capture.DeclaredInputs.Length > 512)
            throw new InvalidDataException("Incomplete Local compiler inventory.");
        int analyzerCount = capture.DeclaredInputs.Count(row => row.Kind == "analyzer");
        if (analyzerCount == 0 && !capture.GeneratedFiles.IsEmpty)
            throw new InvalidDataException("Generated outputs lack analyzer inputs.");
        var status = analyzerCount == 0 ? GeneratorOutputStatus.NoAnalyzerInputs :
            capture.GeneratedFiles.IsEmpty ? GeneratorOutputStatus.ObservedEmpty : GeneratorOutputStatus.ObservedOutputs;
        string cwd = Path.GetDirectoryName(build.Project.Path)!;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "hardwarebridge/local-snapshot-input/v2",
            generatorEvidence = new { status = status.ToString(), analyzerCount,
                receiptPath = receipt.Path, receiptSha256 = receipt.Sha256 },
            intentSha256 = scope.RequestSha256,
            projectPath = build.Project.Path, projectSha256 = build.Project.Sha256,
            sdkVersion = Path.GetFileName(Path.GetDirectoryName(build.MSBuild.Path)),
            build.TargetFramework, build.Configuration, scope.InvocationId, scope.AttemptId,
            capture.ResponseSha256, responseBase64 = Convert.ToBase64String(capture.ResponseBytes.AsSpan()),
            projectionSha256, executionSha256, binlogSha256 = attempt.PrivateImportLog!.Sha256,
            inputs = capture.DeclaredInputs.Select(x => new { x.Kind,
                path = x.Kind == "source" ? Path.GetRelativePath(cwd, x.Path).Replace('\\', '/') :
                    x.Kind + "/" + Path.GetFileName(x.Path),
                physicalPath = x.Path, x.Sha256, bytes = x.Bytes.Length }),
            outputs = capture.GeneratedFiles.Select(x => new { x.Path,
                physicalPath = Path.Combine(capture.GeneratedCaptureDirectory!, x.Path), x.Sha256, x.Bytes })
        }, JsonSerializerOptions.Web);
        if (bytes.Length > 256 * 1024) throw new InvalidDataException("Local snapshot input exceeds budget.");
        return bytes;
    }

    private static string[] ReadScheduleIds(JsonElement rows)
    {
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 128)
            throw new InvalidDataException("Local static schedule exceeds its row bound.");
        string[] ids = rows.EnumerateArray().Select(row => row.GetString() ?? "").ToArray();
        if (ids.Any(id => id.Length is < 1 or > 120) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidDataException("Invalid or duplicate Local static schedule ID.");
        return ids;
    }

    private static async Task<bool> ReadAliasFreeScalarBoundaryAsync(Stream stream, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(stream,
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false }, token).ConfigureAwait(false);
        JsonElement boundary = document.RootElement;
        return boundary.GetProperty("schemaVersion").GetInt32() == 1 &&
            boundary.GetProperty("stateCommits").GetArrayLength() == 0 &&
            boundary.GetProperty("stateTargets").GetArrayLength() == 0 &&
            boundary.GetProperty("memoryTargets").GetArrayLength() == 0 &&
            boundary.GetProperty("memoryAliasProofs").GetArrayLength() == 0 &&
            boundary.GetProperty("memoryPhis").GetArrayLength() == 0 &&
            boundary.GetProperty("memoryOperations").GetArrayLength() == 0 &&
            boundary.GetProperty("memoryBlockVersions").GetArrayLength() == 0 &&
            boundary.GetProperty("memoryVersionIdentities").GetArrayLength() == 0;
    }

    private static LocalCompilationTrace? ReadCompilationTrace(JsonElement result)
    {
        bool hasInvocation = result.TryGetProperty("compilationInvocationId", out var invocation);
        bool hasStages = result.TryGetProperty("compilationStages", out var stages);
        if (!hasInvocation && !hasStages) return null;
        (string Stage, string Status)[] expected =
        [
            ("BindingAuthorization", "NotRun"), ("SymbolResolution", "NotRun"),
            ("SourceAdmission", "Completed"), ("HardwareIrValidation", "Completed"),
            ("RtlEmission", "NotRun"), ("IndependentVerification", "NotRun"), ("EvidencePromotion", "NotRun")
        ];
        if (!hasInvocation || invocation.ValueKind != JsonValueKind.String ||
            !invocation.TryGetGuid(out var id) || id == Guid.Empty || !hasStages ||
            stages.ValueKind != JsonValueKind.Array || stages.GetArrayLength() != expected.Length)
            throw new InvalidDataException("Invalid Local compiler stage trace.");
        var observed = ImmutableArray.CreateBuilder<LocalCompilationStageObservation>(expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            var row = stages[i];
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 2)
                throw new InvalidDataException("Invalid Local compiler stage row.");
            string? stage = row.GetProperty("stage").GetString();
            string? status = row.GetProperty("status").GetString();
            if (stage != expected[i].Stage || status != expected[i].Status)
                throw new InvalidDataException("Local scalar stage trace differs from the accepted candidate path.");
            observed.Add(new(stage, status));
        }
        return new(id, Convert.ToHexStringLower(SHA256.HashData(Wire.GetBytes(stages.GetRawText()))))
        {
            Stages = observed.MoveToImmutable()
        };
    }

    private static LocalRuntimeObservationVerification.Assessment VerifyTaskInputs(Completion attempt, byte[] projection, CancellationToken token)
    {
        using var document = JsonDocument.Parse(projection, new JsonDocumentOptions { MaxDepth = 12 });
        var root = document.RootElement;
        var build = attempt.Build;
        var csc = attempt.Compiler.Capture ?? throw new InvalidDataException("Csc inputs are unavailable.");
        string cwd = Path.GetDirectoryName(build.Project.Path)!;
        bool SameProject(JsonElement item) => string.Equals(item.GetProperty("project").GetString(),
            build.Project.Path, StringComparison.OrdinalIgnoreCase);
        var events = root.GetProperty("cscInputs").EnumerateArray().Where(SameProject).Take(2).ToArray();
        var declared = csc.DeclaredInputs.Where(row => row.Kind == "analyzer").Select(row => row.Path);
        if (events.Length > 1 || (events.Length == 0 ? declared.Any() :
            !events[0].GetProperty("analyzers").EnumerateArray()
                .Select(row => Path.GetFullPath(row.GetString()!, cwd))
                .SequenceEqual(declared, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidDataException("Final Csc Analyzer items differ from the pinned response inputs.");

        CheckProperty(build.AssetsFile?.Path, "ProjectAssetsFile");
        CheckProperty(build.LockFile?.Path, "NuGetLockFilePath");
        CheckRestoreArchive(build.AssetsFile, requireEntry: true);
        CheckRestoreArchive(build.LockFile, requireEntry: false);
        string sdkPath = Path.Combine(Path.GetDirectoryName(build.MSBuild.Path)!, "Sdks");
        CheckProperty(sdkPath, "MSBuildSDKsPath");
        return LocalRuntimeObservationVerification.Verify(projection, attempt.Compiler.Images, token);

        void CheckRestoreArchive(LocalCompilerHost.ImagePin? expected, bool requireEntry)
        {
            if (expected is null) return;
            string archivePath = expected.Path.Replace(":", "", StringComparison.Ordinal).Replace('\\', '/');
            var rows = root.GetProperty("embeddedImports").EnumerateArray()
                .Where(row => string.Equals(row.GetProperty("archivePath").GetString()?.Replace('\\', '/'),
                    archivePath, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            token.ThrowIfCancellationRequested();
            if (rows.Length == 0 && !requireEntry) return;
            if (rows is not [var file] || file.GetProperty("sha256").GetString() != expected.Sha256)
                throw new InvalidDataException("Archived restore input differs from its Host pin.");
        }

        void CheckProperty(string? expected, string name)
        {
            if (expected is null) return;
            string[] values = root.GetProperty("evaluationProperties").EnumerateArray()
                .Where(row => SameProject(row) && row.GetProperty("name").GetString() == name)
                .Select(row => Path.GetFullPath(row.GetProperty("value").GetString()!, cwd))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (values is not [var path] || !StringComparer.OrdinalIgnoreCase.Equals(path, expected))
                throw new InvalidDataException("An evaluated restore input differs from its Host pin.");
        }
    }

    /// <summary>Build a diagnostic handoff from the retained Host completion and an independently pinned import projection.</summary>
    public static byte[] EncodeObservation(Completion completion, string snapshotSha256, string symbolSha256,
        string projectionSha256, IReadOnlyDictionary<string, string> logicalPaths)
    {
        ArgumentNullException.ThrowIfNull(logicalPaths);
        if (completion.Compiler is not { ExitCode: 0, Capture: { } capture } ||
            completion.PrivateImportLog is not { } log || capture.DeclaredInputs.IsDefaultOrEmpty ||
            !Digest(snapshotSha256) || !Digest(symbolSha256) || !Digest(projectionSha256))
            throw new InvalidDataException("A completed Local attempt and independent pins are required.");
        if (capture.GeneratedFiles.IsDefault || capture.GeneratedFiles.Length > 4096 ||
            capture.GeneratedOutputReceiptSha256 is not { } receipt || !Digest(receipt))
            throw new InvalidDataException("A completed generated-output observation is required.");
        var inputs = new List<object>();
        var sources = new List<object>();
        var references = new List<object>();
        foreach (var row in capture.DeclaredInputs)
        {
            if (!logicalPaths.TryGetValue(row.Path, out string? path) || path is not { Length: > 0 and <= 4096 })
                throw new InvalidDataException("Missing logical mapping for a declared compiler input.");
            var observed = new { path, bytes = row.Bytes.Length, sha256 = row.Sha256 };
            if (row.Kind == "source") sources.Add(observed);
            else if (row.Kind == "metadataReference") references.Add(observed);
            else if (row.Kind is "analyzer" or "additionalFile" or "analyzerConfig" or "embeddedFile")
                inputs.Add(new { row.Kind, physicalPath = row.Path, path, bytes = row.Bytes.Length, row.Sha256 });
            else throw new InvalidDataException("Unsupported Local compiler input.");
        }
        var scope = completion.Compiler.RequestScope;
        var sdkDirectory = Path.GetDirectoryName(completion.Build.MSBuild.Path)!;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "circuitweave.local-compiler-attempt/v2",
            extras = new
            {
                projectSha256 = completion.Build.Project.Sha256,
                receiptSha256 = receipt,
                inputs,
                outputs = capture.GeneratedFiles.Select(file => new { file.Path, file.Bytes, file.Sha256 })
            },
            invocationId = scope.InvocationId,
            attemptId = scope.AttemptId,
            requestSha256 = scope.RequestSha256,
            projectPath = completion.Build.Project.Path,
            sdkVersion = Path.GetFileName(sdkDirectory),
            completion.Build.TargetFramework,
            completion.Build.Configuration,
            completion.Build.RuntimeIdentifier,
            assetsFile = completion.Build.AssetsFile,
            lockFile = completion.Build.LockFile,
            responseSha256 = capture.ResponseSha256,
            binlogSha256 = log.Sha256,
            binlogBytes = log.Bytes,
            projectionSha256,
            observation = new { schema = "circuitweave.local-csc-observation/v1", snapshotSha256, symbolSha256, sources, references }
        }, JsonSerializerOptions.Web);
        if (bytes.Length > 256 * 1024) throw new InvalidDataException("Local attempt envelope exceeds its byte budget.");
        return bytes;

        static bool Digest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    }

    /// <summary>The project and its MSBuild imports/tasks must be trusted by the host.
    /// The compiler itself runs in the LocalCompilerHost sandbox.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static async Task<Completion> RunAsync(LocalCompilerHost host,
        LocalCompilerHost.Scope scope, LocalCompilerHost.Selection compiler, BuildSelection build,
        CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var lease = host.Issue(scope, compiler, lifetime.Token);
        lifetime.CancelAfter(scope.Timeout);
        CancellationToken live = lifetime.Token;
        if (!compiler.Arguments.IsEmpty || build.ProbeFiles.IsDefaultOrEmpty || build.ProbeFiles.Length > 256 ||
            !PropertyValue(build.TargetFramework) || !PropertyValue(build.Configuration) ||
            build.RuntimeIdentifier is { } rid && !PropertyValue(rid))
            throw new InvalidDataException("Expected one MSBuild-selected compiler invocation and bounded probe pins.");
        string project = UnderRoot(build.Project.Path, scope.Root);
        string responseRoot = UnderRoot(build.ResponseRoot, scope.Root);
        string generatedRoot = UnderRoot(build.GeneratedRoot, scope.Root);
        string captureDirectory = UnderRoot(build.CaptureDirectory, scope.Root);
        if (Overlaps(responseRoot, generatedRoot) || Overlaps(responseRoot, compiler.TempDirectory) ||
            Overlaps(generatedRoot, compiler.TempDirectory) || Overlaps(captureDirectory, responseRoot) ||
            Overlaps(captureDirectory, generatedRoot) || Overlaps(captureDirectory, compiler.TempDirectory))
            throw new InvalidDataException("MSBuild response, generated output and compiler TEMP roots must be separate.");
        string probe = CanonicalPath(build.ProbeFiles[0].Path);
        string probeDirectory = Path.GetDirectoryName(probe)!;
        if (!string.Equals(Path.GetDirectoryName(project), compiler.WorkingDirectory, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(probe), "CscLaunchProbe.exe", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(build.MSBuild.Path,
                Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(compiler.Compiler.Path)))!, "MSBuild.dll"),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MSBuild, standard Roslyn and probe selection disagree.");
        using var responseDirectory = GeneratedOutputCapture.PinDirectoryIdentity(responseRoot);
        using var projectRoot = GeneratedOutputCapture.PinDirectoryIdentity(Path.GetDirectoryName(project)!);
        GeneratedOutputCapture.ValidateFreshRoot(responseRoot);
        using var generatedDirectory = GeneratedOutputCapture.PinDirectoryIdentity(generatedRoot);
        GeneratedOutputCapture.ValidateFreshRoot(generatedRoot);
        using var captureRoot = GeneratedOutputCapture.PinDirectoryIdentity(captureDirectory);
        string? importLog = build.CapturePrivateImportLog
            ? Path.Combine(captureDirectory, "msbuild-" + Guid.NewGuid().ToString("N") + ".binlog")
            : null;
        using var probeRoot = GeneratedOutputCapture.PinDirectoryIdentity(probeDirectory);
        using var projectFile = Open(build.Project, live);
        using var dotnet = Open(compiler.Dotnet, live);
        using var msbuild = Open(build.MSBuild, live);
        List<FileStream> probeFiles = [];
        try
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pin in build.ProbeFiles)
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(CanonicalPath(pin.Path)), probeDirectory) ||
                    !names.Add(Path.GetFileName(pin.Path)))
                    throw new InvalidDataException("Expected distinct pinned probe files in one directory.");
                probeFiles.Add(Open(pin, live));
            }
            if (!new[] { "CscLaunchProbe.dll", "CscLaunchProbe.runtimeconfig.json",
                    "CscLaunchProbe.deps.json", "HardwareBridge.CSharpCapture.dll" }.All(names.Contains))
                throw new InvalidDataException("Incomplete probe installation pins.");

            string pipeName = "CircuitWeave.LocalCsc." + Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
            var start = new ProcessStartInfo(compiler.Dotnet.Path)
            {
                UseShellExecute = false, StartSuspended = true, WorkingDirectory = compiler.WorkingDirectory
            };
            foreach (string key in start.Environment.Keys.ToArray())
                if (key.ToUpperInvariant() is not ("SYSTEMROOT" or "WINDIR" or "SYSTEMDRIVE" or
                    "PROCESSOR_ARCHITECTURE" or "NUMBER_OF_PROCESSORS" or "USERPROFILE" or "LOCALAPPDATA" or "APPDATA"))
                    start.Environment.Remove(key);
            start.Environment[PipeEnvironment] = pipeName;
            start.Environment[HostEnvironment] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["TEMP"] = start.Environment["TMP"] = responseRoot;
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(compiler.Dotnet.Path)!;
            start.Environment["DOTNET_HOST_PATH"] = compiler.Dotnet.Path;
            start.Environment["MSBuildSDKsPath"] = Path.Combine(Path.GetDirectoryName(build.MSBuild.Path)!, "Sdks");
            foreach (string arg in new[] { "exec", build.MSBuild.Path, project, "-t:Compile", "-m:1", "-nr:false",
                         "-noAutoResponse", "-p:UseSharedCompilation=false", "-p:BuildProjectReferences=false",
                         "-p:CscToolExe=CscLaunchProbe.exe", "-p:CscToolPath=" + probeDirectory,
                         "-p:TargetFramework=" + build.TargetFramework, "-p:Configuration=" + build.Configuration,
                         "-p:EmitCompilerGeneratedFiles=true", "-p:CompilerGeneratedFilesOutputPath=" + generatedRoot })
                start.ArgumentList.Add(arg);
            if (compiler.RuntimeFiles.Any(pin => pin.Path == Path.Combine(scope.Root, "observer", "HardwareBridge.CSharpCapture.dll")))
                start.ArgumentList.Add("-p:ReportAnalyzer=true");
            if (build.RuntimeIdentifier is { } runtime) start.ArgumentList.Add("-p:RuntimeIdentifier=" + runtime);
            if (importLog is not null) start.ArgumentList.Add("-bl:LogFile=" + importLog + ";ProjectImports=Embed");
            using var job = CscCaptureHost.CompilerJob.Create(null);
            using var process = new Process { StartInfo = start };
            lease.CheckLive(live);
            if (!process.Start()) throw new IOException("MSBuild did not start.");
            ProcessImageObservation? msBuildHostImage = null;
            CscCaptureHost.CompilerJob.AttachAndResume(job, process, live, () =>
            {
                lease.CheckLive(live);
                var image = new StringBuilder(32_768);
                int capacity = image.Capacity;
                if (!QueryFullProcessImageName(process.SafeHandle, 0, image, ref capacity))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                string observedPath = CanonicalPath(image.ToString());
                if (!StringComparer.OrdinalIgnoreCase.Equals(observedPath, compiler.Dotnet.Path))
                    throw new InvalidDataException("MSBuild process image differs from the pinned dotnet Host.");
                msBuildHostImage = new(observedPath, compiler.Dotnet.Sha256, dotnet.Length);
                lease.CheckLive(live);
                process.SafeHandle.Resume();
            });
            try
            {
                Task exited = process.WaitForExitAsync(live);
                Task connection = pipe.WaitForConnectionAsync(live);
                if (await Task.WhenAny(exited, connection).ConfigureAwait(false) != connection)
                    throw new InvalidDataException("MSBuild exited before requesting its compiler.");
                await connection.ConfigureAwait(false);
                using Process peer = VerifyPeer(pipe, job, process, probe);
                int probeProcessId = peer.Id;
                long probeCreatedUtc = peer.StartTime.ToUniversalTime().ToFileTimeUtc();
                long msbuildCreatedUtc = process.StartTime.ToUniversalTime().ToFileTimeUtc();
                byte[] size = new byte[4];
                await pipe.ReadExactlyAsync(size, live).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(size);
                if (length is < 1 or > FrameLimit) throw new InvalidDataException("Invalid MSBuild compiler frame size.");
                byte[] frame = new byte[length];
                await pipe.ReadExactlyAsync(frame, live).ConfigureAwait(false);
                string[] argv = Wire.GetString(frame).Split('\0');
                if (argv.Length is < 2 or > 8193 ||
                    !StringComparer.OrdinalIgnoreCase.Equals(argv[0], compiler.WorkingDirectory) ||
                    argv.Skip(1).Any(string.IsNullOrEmpty))
                    throw new InvalidDataException("MSBuild compiler working directory or arguments differ from the host scope.");

                using var monitor = CancellationTokenSource.CreateLinkedTokenSource(live);
                Task disconnect = RevokeWhenDisconnected(pipe, monitor.Token, lifetime);
                LocalCompilerHost.Completion compilation;
                try
                {
                    compilation = host.RunStandardRoslyn(lease, argv.Skip(1).ToImmutableArray(),
                        responseRoot, generatedRoot, captureDirectory);
                }
                finally
                {
                    await monitor.CancelAsync().ConfigureAwait(false);
                    await disconnect.ConfigureAwait(false);
                }
                lease.CheckLive(live);
                BinaryPrimitives.WriteInt32LittleEndian(size, compilation.ExitCode);
                await pipe.WriteAsync(size, live).ConfigureAwait(false);
                byte[] acknowledgment = new byte[1];
                await pipe.ReadExactlyAsync(acknowledgment, live).ConfigureAwait(false);
                if (acknowledgment[0] != 1)
                    throw new InvalidDataException("Local compiler completion was not acknowledged.");
                pipe.Disconnect();
                await exited.ConfigureAwait(false);
                lease.CheckLive(live);
                if (!CscCaptureHost.CompilerJob.Empty(job))
                    throw new IOException("MSBuild left descendants running.");
                if (process.ExitCode != 0 && compilation.ExitCode == 0)
                    throw new InvalidDataException("MSBuild failed after the compiler completed.");
                ImportLog? capturedLog = null;
                if (importLog is not null)
                {
                    using var log = GeneratedOutputCapture.OpenPinnedRead(importLog);
                    long bytes = log.Length;
                    if (bytes is < 1 or > 64L * 1024 * 1024)
                        throw new InvalidDataException("Private MSBuild import log exceeds its read budget.");
                    string sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(log, live).ConfigureAwait(false));
                    if (log.Position != bytes || log.Length != bytes)
                        throw new InvalidDataException("Private MSBuild import log changed during capture.");
                    capturedLog = new ImportLog(importLog, bytes, sha);
                }
                lease.CheckLive(live);
                return new Completion(compilation, build, process.Id, msbuildCreatedUtc, probeProcessId, probeCreatedUtc)
                {
                    PrivateImportLog = capturedLog,
                    MSBuildHostImage = msBuildHostImage
                };
            }
            catch
            {
                if (!CscCaptureHost.CompilerJob.Empty(job)) CscCaptureHost.CompilerJob.Terminate(job);
                if (!CscCaptureHost.CompilerJob.WaitForEmpty(job))
                    throw new IOException("MSBuild process tree drain could not be confirmed.");
                throw;
            }
        }
        finally
        {
            foreach (FileStream held in probeFiles) held.Dispose();
        }
    }

    public static int RunChild(string pipeName, string[] arguments, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() ||
            !pipeName.StartsWith("CircuitWeave.LocalCsc.", StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipeName["CircuitWeave.LocalCsc.".Length..], "N", out _) ||
            !int.TryParse(Environment.GetEnvironmentVariable(HostEnvironment), out int expectedHost) || expectedHost <= 0 ||
            arguments.Length is < 1 or > 8192 || arguments.Any(arg => arg.Length > 32767 || arg.Contains('\0')) ||
            arguments.Sum(arg => (long)arg.Length + 1) > FrameLimit)
            throw new InvalidDataException("Invalid local compiler client selection.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        client.ConnectAsync(deadline.Token).GetAwaiter().GetResult();
        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out int actualHost) || actualHost != expectedHost)
            throw new InvalidDataException("Local compiler pipe has a different host process.");
        string body = string.Join('\0', arguments.Prepend(Environment.CurrentDirectory));
        int length = Wire.GetByteCount(body);
        if (length > FrameLimit) throw new InvalidDataException("Compiler arguments exceed the wire budget.");
        byte[] frame = new byte[4 + length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, length);
        Wire.GetBytes(body, frame.AsSpan(4));
        client.WriteAsync(frame, deadline.Token).AsTask().GetAwaiter().GetResult();
        byte[] reply = new byte[4];
        client.ReadExactlyAsync(reply, deadline.Token).AsTask().GetAwaiter().GetResult();
        client.WriteAsync(new byte[] { 1 }, deadline.Token).AsTask().GetAwaiter().GetResult();
        return BinaryPrimitives.ReadInt32LittleEndian(reply);
    }

    private static async Task RevokeWhenDisconnected(Stream pipe, CancellationToken token, CancellationTokenSource scope)
    {
        try { await pipe.ReadAsync(new byte[1], token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (IOException) { }
        await scope.CancelAsync().ConfigureAwait(false);
    }

    private static Process VerifyPeer(NamedPipeServerStream pipe, SafeFileHandle job, Process msbuild, string expectedPath)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid) || pid <= 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var peer = Process.GetProcessById(pid);
        try
        {
            var info = new nint[6];
            int size = info.Length * IntPtr.Size;
            if (!IsProcessInJob(peer.SafeHandle, job, out bool member) || !member ||
                NtQueryInformationProcess(peer.SafeHandle, 0, info, size, out int used) != 0 ||
                used != size || info[4] != pid || info[5] != msbuild.Id ||
                !StringComparer.OrdinalIgnoreCase.Equals(peer.MainModule?.FileName, expectedPath) ||
                peer.StartTime < msbuild.StartTime || msbuild.HasExited || peer.HasExited ||
                !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int confirmed) || confirmed != pid)
                throw new InvalidDataException("Compiler pipe peer is outside the launched MSBuild scope or has the wrong image.");
            return peer;
        }
        catch { peer.Dispose(); throw; }
    }

    private static FileStream Open(LocalCompilerHost.ImagePin pin, CancellationToken token, long limit = 128L * 1024 * 1024)
    {
        token.ThrowIfCancellationRequested();
        var stream = GeneratedOutputCapture.OpenPinnedRead(CanonicalPath(pin.Path));
        try
        {
            if (stream.Length < 1 || stream.Length > limit ||
                Convert.ToHexStringLower(SHA256.HashDataAsync(stream, token).AsTask().GetAwaiter().GetResult()) != pin.Sha256)
                throw new InvalidDataException("MSBuild, project or probe input differs from the host pin.");
            token.ThrowIfCancellationRequested();
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static string CanonicalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path != Path.GetFullPath(path) ||
            path.Length < 4 || path[1] != ':' || path.AsSpan(2).Contains(':') ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed ||
            path.Contains(';') || path.Contains(','))
            throw new InvalidDataException("Expected an unambiguous canonical local MSBuild path.");
        return path;
    }

    private static string UnderRoot(string path, string root)
    {
        path = CanonicalPath(path);
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MSBuild path is outside the invocation root.");
        return path;
    }

    private static bool Overlaps(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
        left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool PropertyValue(string value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder image, ref int length);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int kind,
        [Out] nint[] information, int size, out int written);
}
