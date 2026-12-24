using System.Security.Cryptography;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

namespace HardwareBridge.CscLaunchProbe;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows() && args is ["--local-provision-workspace-v1", var storePath, var keyReference])
        {
            byte[] key = RandomNumberGenerator.GetBytes(32);
            try
            {
                string directory = Path.GetFullPath(storePath);
                string reference = Path.GetFullPath(keyReference);
                if (!Path.IsPathFullyQualified(storePath) || !Path.IsPathFullyQualified(keyReference) ||
                    !Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any())
                    throw new InvalidDataException("Expected a new empty absolute workspace and key reference.");
                // CreateNew preserves an existing Host key. Engine provisioning enforces
                // the existing authority policy and machine-anchor checks.
                using (var file = new FileStream(reference, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(key);
                    file.Flush(true);
                }
                using var workspace = new CoreHlsCaptureEngineV1(directory, key, true);
                Console.WriteLine("Local workspace provisioned; publication NotRun.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Local provisioning refused: {ex.GetType().Name}");
                return 2;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        if (args is ["--project-local-csc-trace-v1", var trace, var traceSha, var tracePid, var traceResult] &&
            int.TryParse(tracePid, out int pid) && pid > 0)
            return LocalCompilerTraceReader.Project(trace, traceSha, pid, traceResult);
        if (OperatingSystem.IsWindows() && args is ["--local-prepare-packed-transition-v1",
                var packedProject, var packedSdk, var packedGraph, var packedCore, var packedOutput,
                var packedContext, var packedContextSha, var packedCompanion, var packedCompanionSha] &&
            Path.IsPathFullyQualified(packedProject) && Path.IsPathFullyQualified(packedSdk) &&
            Path.IsPathFullyQualified(packedGraph) && Path.IsPathFullyQualified(packedCore) &&
            Path.IsPathFullyQualified(packedOutput) && Path.IsPathFullyQualified(packedContext) &&
            Path.IsPathFullyQualified(packedCompanion) && packedContextSha.Length == 64 &&
            packedContextSha.All(char.IsAsciiHexDigitLower) && packedCompanionSha.Length == 64 &&
            packedCompanionSha.All(char.IsAsciiHexDigitLower))
        {
            try
            {
                return LocalProjectHost.PreparePackedTransitionAsync(packedProject, packedSdk, packedGraph,
                    packedCore, packedOutput, CancellationToken.None, packedContext, packedContextSha,
                    new LocalCompilerHost.ImagePin(packedCompanion, packedCompanionSha)).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
                ArgumentException or UnauthorizedAccessException or NotSupportedException or
                System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                Console.Error.WriteLine($"Local packed request preparation refused: {error.GetType().Name}");
                return 2;
            }
        }
        if (OperatingSystem.IsWindows() && args is ["--local-compile-packed-transition-v1",
                var compileProject, var compileSdk, var compileGraph, var compileCore, var compileOutput,
                var compileContext, var compileContextSha, var compileCompanion, var compileCompanionSha] &&
            Path.IsPathFullyQualified(compileProject) && Path.IsPathFullyQualified(compileSdk) &&
            Path.IsPathFullyQualified(compileGraph) && Path.IsPathFullyQualified(compileCore) &&
            Path.IsPathFullyQualified(compileOutput) && Path.IsPathFullyQualified(compileContext) &&
            Path.IsPathFullyQualified(compileCompanion) && compileContextSha.Length == 64 &&
            compileContextSha.All(char.IsAsciiHexDigitLower) && compileCompanionSha.Length == 64 &&
            compileCompanionSha.All(char.IsAsciiHexDigitLower))
        {
            try
            {
                return LocalProjectHost.CompilePackedTransitionAsync(compileProject, compileSdk, compileGraph,
                    compileCore, compileOutput, CancellationToken.None, compileContext, compileContextSha,
                    new LocalCompilerHost.ImagePin(compileCompanion, compileCompanionSha)).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
                ArgumentException or UnauthorizedAccessException or NotSupportedException or
                System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                Console.Error.WriteLine($"Local packed CompilePipeline invocation refused: {error.GetType().Name}");
                return 2;
            }
        }
        if (args is ["--telemetry-capabilities-v1", ..])
        {
            if (args.Length != 1) return 2;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "hardwarebridge/telemetry-capabilities/v1",
                command = "--telemetry-index-v1", input = "hardwarebridge/telemetry-index-input/v1",
                output = "hardwarebridge/observer-interval/v1", requiresWindows = true,
                requiresIndependentApproval = true, admission = "NotAdmitted"
            }));
            return 0;
        }
        if (args is ["--hls-capabilities", ..])
        {
            if (args.Length != 1) return 2;
            Console.WriteLine(JsonSerializer.Serialize(CoreHlsCaptureEngineV1.Capabilities, JsonSerializerOptions.Web));
            return 0;
        }
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            if (Environment.GetEnvironmentVariable(LocalMsBuildCompiler.PipeEnvironment) is string localPipe)
            {
                if (Environment.GetEnvironmentVariable("CW_CSC_PROBE_EXECUTION_V2") is not null)
                    return 2;
                try { return LocalMsBuildCompiler.RunChild(localPipe, args, cancellation.Token); }
                catch (OperationCanceledException) { return 130; }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException or
                    UnauthorizedAccessException or NotSupportedException or System.ComponentModel.Win32Exception)
                {
                    Console.Error.WriteLine("CWHLS2010: local compiler IPC refused.");
                    return 2;
                }
            }
            if (OperatingSystem.IsWindows() && args is ["--local-retain-project-v1", var localProject,
                var localSdk, var localGraph, var localCore, var localOutput,
                var localContext, var localContextSha, var workspacePath, var authorityKeyPath,
                var localProjectId, var claimText, .. var retentionOptions] && Guid.TryParse(claimText, out var localClaim) &&
                localClaim != Guid.Empty)
            {
                LocalCompilerHost.ImagePin? policyPin = null;
                if (retentionOptions is ["--policy", var policyPath, "--policy-sha256", var policySha, ..])
                {
                    policyPin = new(policyPath, policySha);
                    retentionOptions = retentionOptions[4..];
                }
                LocalCompilerHost.ImagePin? producerProvenancePin = null;
                if (retentionOptions is ["--producer-provenance", var provenancePath, "--producer-provenance-sha256", var provenanceSha] &&
                    Path.IsPathFullyQualified(provenancePath) && provenanceSha.Length == 64 &&
                    provenanceSha.All(char.IsAsciiHexDigitLower))
                {
                    producerProvenancePin = new(provenancePath, provenanceSha);
                }
                else if (retentionOptions.Length != 0)
                {
                    Console.Error.WriteLine("CWHLS2010: invalid Local retention options.");
                    return 2;
                }

                bool observeAuthority = Environment.GetEnvironmentVariable("CW_LIVE_OBSERVE_AUTHORITY") == "1";
                string? openedAuthoritySha = null;
                byte[] authorityKey = [];
                try
                {
                    using var keyFile = new FileStream(Path.GetFullPath(authorityKeyPath), FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (keyFile.Length != 32) throw new InvalidDataException("Expected the Host workspace key reference.");
                    authorityKey = new byte[32];
                    keyFile.ReadExactly(authorityKey);
                    using var workspace = new CoreHlsCaptureEngineV1(Path.GetFullPath(workspacePath), authorityKey, false);
                    if (observeAuthority) openedAuthoritySha = ReadAuthoritySha(workspacePath);
                    string? retainedDiagnostic = null;
                    int exitCode = LocalProjectHost.RunForPublicationAsync(localProject, localSdk, localGraph, localCore,
                        localOutput, cancellation.Token, localContext, localContextSha, workspace, localProjectId,
                        localClaim, (scope, token) =>
                        {
                            var admission = scope.ReadAdmissionContext(token);
                            var execution = admission.HostExecution ??
                                throw new InvalidDataException("Missing Host execution pins.");
                            retainedDiagnostic = JsonSerializer.Serialize(new { status = "LocalRetained",
                                scope.Origin.InvocationId, scope.Origin.AttemptId, scope.ClaimId,
                                execution.ExecutionSha256, execution.CompilerImagesSha256,
                                designIndexSha256 = admission.Compilation.DesignIndexSha256,
                                captureSha256 = admission.CaptureSha256, policySha256 = admission.PolicySha256,
                                publication = "NotRun" });
                            return Task.CompletedTask;
                        }, policyPin, producerProvenancePin).GetAwaiter().GetResult();
                    if (exitCode == 0)
                        Console.WriteLine(retainedDiagnostic ?? throw new InvalidDataException("Missing Local retention outcome."));
                    return exitCode;
                }
                catch (OperationCanceledException) { return 130; }
                catch (CoreHlsAdvanceUncertainException pending)
                    when (pending.LocalAdmission is { } admission && admission.ClaimId == localClaim)
                {
                    Console.Error.WriteLine(JsonSerializer.Serialize(new
                    {
                        status = "LocalAdmissionUnknown",
                        attemptId = admission.AttemptId,
                        invocationId = admission.InvocationId,
                        claimId = admission.ClaimId,
                        leaseId = admission.LeaseId,
                        deadlineUtc = admission.DeadlineUtc,
                        captureSha256 = admission.CaptureSha256,
                        predecessor = new
                        {
                            projectId = admission.Predecessor.ProjectId,
                            ledgerSha256 = admission.Predecessor.LedgerSha256,
                            generation = admission.Predecessor.Generation
                        },
                        proposedLedgerSha256 = pending.ProposedLedgerSha256,
                        proposedGeneration = pending.ProposedGeneration > 0 ? (long?)pending.ProposedGeneration : null,
                        publication = "NotRun"
                    }));
                    return 2;
                }
                catch (LocalScalarResumeRefusedException refusal)
                {
                    Console.Error.WriteLine(JsonSerializer.Serialize(new
                    {
                        schema = "circuitweave.project-reuse-refusal/v1",
                        status = "Refused", code = "CWHLS3001", reasonCode = "Incompatible",
                        detailCode = refusal.Reason.ToString(), attemptId = refusal.AttemptId,
                        hasFreshCscEvidence = false,
                        compilation = refusal.Reason == LocalScalarResumeRefusalReason.ResultPinMismatch ? "Refused" : "NotRun",
                        verification = "NotRun", publication = "NotRun",                         openedAuthoritySha,                         refusedAuthoritySha = observeAuthority ? ReadAuthoritySha(workspacePath) : null
                    }));
                    return 2;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Local retention refused: {ex.GetType().Name} {ex.Message}");
                    return 2;
                }
                finally { CryptographicOperations.ZeroMemory(authorityKey); }
            }
            if (OperatingSystem.IsWindows() && args is ["--local-project-v1", var projectFile, var sdkDirectory,
                var graphTool, var coreTool, var outputParent, .. var context] &&
                context is ([] or ["--semantic-context", _, "--semantic-context-sha256", _]))
            {
                try
                {
                    return LocalProjectHost.RunAsync(projectFile, sdkDirectory, graphTool, coreTool, outputParent,
                        cancellation.Token, context.Length == 0 ? null : context[1],
                        context.Length == 0 ? null : context[3]).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) { return 130; }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Local project refused: {ex.GetType().Name} {ex.Message}");
                    return 2;
                }
            }
            if (args is ["--capture-scoped-hls" or "--serve-scoped-hls" or "--issue-scoped-hls" or
                "--plan-scoped-hls" or "--control-scoped-hls" or "--observe-scoped-hls" or
                "--approve-plan-hls" or "--approve-observation-hls" or "--telemetry-scoped-hls" or "--telemetry-index-v1", ..])
            {
                if (!OperatingSystem.IsWindows() || args.Length != 2 ||
                    !Guid.TryParseExact(args[1], "D", out var attempt) || attempt == Guid.Empty)
                {
                    Console.Error.WriteLine("CWHLS2010: Windows and a machine-issued attempt ID are required.");
                    return 2;
                }
                return ScopedExecutionHost.Run(attempt, args[0], cancellation.Token);
            }
            if (Environment.GetEnvironmentVariable("CW_CSC_PROBE_EXECUTION_V2") is string selector)
            {
                if (!OperatingSystem.IsWindows() || !Guid.TryParseExact(selector, "D", out var id) ||
                    id == Guid.Empty || selector != id.ToString("D") || args is ["--appcontainer-csc", ..])
                {
                    Console.Error.WriteLine("CWHLS2010: expected one canonical Windows execution attempt.");
                    return 2;
                }
                try { return ScopedExecutionHost.RunCompiler(id, args, cancellation.Token); }
                catch (OperationCanceledException) { return 130; }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                    System.Security.SecurityException or JsonException or CryptographicException or ArgumentException or
                    InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
                {
                    Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "Refused", message = error.Message }));
                    return 2;
                }
            }
            // The trusted launcher supplies this prefix, never the project response file.
            if (args is ["--appcontainer-csc", ..])
            {
                if (args.Length < 4 || args[2] != "--" || string.IsNullOrWhiteSpace(args[1])) return 2;
                return CoreHlsCaptureEngineV1.RunAppContainerCscCapture(args[3..], args[1],
                    TimeSpan.FromMinutes(10), cancellation.Token);
            }
            return args.Length > 0 && args[0] is "--bind-hls-request" or "--retain-hls-project" or "--reopen-hls-project"
                ? BindHlsRequest(args[0], args[1..], cancellation.Token)
                : CoreHlsCaptureEngineV1.RunCscCapture(args, cancellation.Token);
        }
        finally { Console.CancelKeyPress -= cancelHandler; }
    }

    private static int BindHlsRequest(string mode, string[] args, CancellationToken cancellationToken)
    {
        bool published = false;
        bool pinCommitted = false;
        try
        {
            bool reopen = mode == "--reopen-hls-project";
            bool retain = mode == "--retain-hls-project";
            var options = ParseOptions(args, retain, ref reopen);
            bool persistent = options.ContainsKey("--workspace");
            // The launcher owns the approved checkout. Check all CLI destinations
            // before opening (and potentially initializing) a persistent workspace.
            if (Environment.GetEnvironmentVariable("CW_CSC_PROBE_SOURCE_ROOT") is string source)
            {
                if (!Path.IsPathFullyQualified(source) || !Directory.Exists(source))
                    throw new InvalidDataException("Invalid protected source root.");
                foreach (string name in new[] { "--workspace", "--request-output", "--capture-receipt", "--retention-manifest" })
                {
                    if (!options.TryGetValue(name, out string? destination)) continue;
                    string full = Path.GetFullPath(destination);
                    if (Within(source, full) || name == "--workspace" && Within(full, source))
                        throw new InvalidDataException("Binding destination overlaps the protected checkout.");
                    RejectRedirects(full);
                }
            }

            byte[] semanticBytes = ReadBounded(options["--semantic-context"], 32 * 1024 * 1024, cancellationToken);
            var json = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                AllowDuplicateProperties = false,
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                MaxDepth = 32
            };
            CoreHlsRequestInputV2 semantic = JsonSerializer.Deserialize<CoreHlsRequestInputV2>(semanticBytes, json)
                ?? throw new InvalidDataException("Semantic context is empty.");
            using var engine = persistent ? OpenWorkspace(options, cancellationToken) : new CoreHlsCaptureEngineV1();
            cancellationToken.ThrowIfCancellationRequested();
            (string Snapshot, string Capture)? expectedPin =
                options.TryGetValue("--previous-snapshot-sha256", out var previous)
                    ? (previous, options["--previous-capture-sha256"]) : null;
            if (persistent && !reopen)
            {
                engine.CheckProjectUpdate(options["--project-id"], options["--capture-sha256"], expectedPin);
                if (options.ContainsKey("--collect-unleased")) engine.CollectUnleasedCaptures(cancellationToken);
            }
            if (reopen)
            {
                var expected = new CoreHlsProjectRetentionV1(options["--project-id"],
                    options["--snapshot-sha256"], options["--capture-sha256"], options["--compiler-graph-sha256"]);
                var restored = engine.ReopenProject(expected, semantic, cancellationToken);
                try
                {
                    var restoredTransition = ReadTransition(options, json, cancellationToken);
                    string scalarPin = options[restoredTransition is null
                        ? "--expected-request-sha256" : "--expected-scalar-request-sha256"];
                    if (restored.RequestSha256 != scalarPin)
                        throw new InvalidDataException("CWHLS3001: reopened scalar differs from approval.");
                    byte[] manifest = restoredTransition is null
                        ? engine.PublishReopenedProject(expected, restored, options["--request-output"],
                            options["--retention-manifest"], token: cancellationToken)
                        : engine.PublishReopenedTransition(expected, restored.WithTransition(restoredTransition),
                            options["--expected-request-sha256"], options["--request-output"],
                            options["--retention-manifest"], cancellationToken);
                    published = true;
                    Console.WriteLine(System.Text.Encoding.UTF8.GetString(manifest));
                    return 0;
                }
                finally { engine.Release(restored.Run); }
            }
            byte[] cscLog = ReadBounded(options["--csc-log"], 4 * 1024 * 1024, cancellationToken);
            byte[] targetReceipt = ReadBounded(options["--target-input-receipt"], 2 * 1024 * 1024, cancellationToken);
            byte[] response = ReadBounded(options["--response-snapshot"], 2 * 1024 * 1024, cancellationToken);
            byte[] capture = ReadBounded(options["--evaluated-project-capture"], CoreCSharpHlsRequestV2.MaxRequestBytes, cancellationToken);
            CoreHlsCaptureRunV1 run;
            CoreHlsCompilationRequestV1 scalar;
            if (options.TryGetValue("--observation", out string? observationPath))
            {
                var pins = JsonSerializer.Deserialize<HardwareBridgeCscFileIoExpectedPinsV2>(
                    ReadBounded(options["--observation-pins"], 1024 * 1024, cancellationToken), json)
                    ?? throw new InvalidDataException("Observation pins are empty.");
                CoreHlsNodeObservationInputV1[] nodes = options.TryGetValue("--node-observations", out var graph)
                    ? JsonSerializer.Deserialize<CoreHlsNodeObservationInputV1[]>(ReadBounded(graph, 64 * 1024 * 1024, cancellationToken), json)
                        ?? throw new InvalidDataException("Missing referenced compiler observations.")
                    : [];
                scalar = engine.CaptureAndBindWithObservation(cscLog, options["--csc-log-sha256"],
                    targetReceipt, response, capture, options["--capture-sha256"], semantic,
                    ReadBounded(observationPath, HardwareBridgeCscFileIoObservationV2Reader.MaximumReceiptBytes, cancellationToken),
                    pins, cancellationToken, nodes).Request;
            }
            else
                scalar = engine.CaptureAndBindWithResponse(cscLog, options["--csc-log-sha256"],
                    targetReceipt, response, capture, options["--capture-sha256"], semantic, cancellationToken);

            run = scalar.Run;
            CoreHlsProjectRetentionV1 CommitPin()
            {
                var result = engine.RetainProject(options["--project-id"], run, expectedPin, cancellationToken);
                pinCommitted = true;
                return result;
            }

            if (retain)
            {
                var retention = CommitPin();
                Console.WriteLine(JsonSerializer.Serialize(new { status = "Retained", retention }, json));
                return 0;
            }
            var observation = run.FileObservation;
            var bound = ReadTransition(options, json, cancellationToken) is { } transition
                ? scalar.WithTransition(transition) : null;
            var (receiptBytes, receiptSha256) = bound is null
                ? scalar.ExportCaptureBindingReceipt() : bound.ExportCaptureBindingReceipt();
            byte[] requestBytes = bound?.RequestBytes ?? scalar.RequestBytes;
            string requestSha256 = bound?.RequestSha256 ?? scalar.RequestSha256;
            // A first issuance reports pins. On independently pinned transfers
            // compare both identities before either output becomes visible.
            bool pinned = options.TryGetValue("--expected-request-sha256", out string? approvedRequest);
            if (!persistent && pinned)
            {
                string approvedReceipt = options["--expected-capture-receipt-sha256"];
                if (bound is null)
                    CoreHlsCaptureBindingReceiptV1.VerifyTransfer(scalar, requestBytes, approvedRequest!,
                        receiptBytes, approvedReceipt);
                else
                    CoreHlsCaptureBindingReceiptV1.VerifyTransfer(bound, requestBytes, approvedRequest!,
                        receiptBytes, approvedReceipt, options["--expected-scalar-request-sha256"]);
            }
            using var receiptDocument = JsonDocument.Parse(receiptBytes);
            var receipt = receiptDocument.RootElement;
            cancellationToken.ThrowIfCancellationRequested();
            CoreHlsProjectRetentionV1? committed = null;
            if (persistent)
            {
                string project = options["--project-id"], outputPath = options["--request-output"],
                    receiptPath = options["--capture-receipt"];
                if (!pinned)
                    committed = engine.PublishProjectBinding(project, run, outputPath, requestBytes, receiptPath,
                        receiptBytes, expectedPin, cancellationToken);
                else if (bound is null)
                    committed = engine.PublishProjectBinding(project, scalar, outputPath, requestBytes, approvedRequest!,
                        receiptPath, receiptBytes, options["--expected-capture-receipt-sha256"], expectedPin, cancellationToken);
                else
                    committed = engine.PublishProjectBinding(project, bound, outputPath, requestBytes, approvedRequest!,
                        receiptPath, receiptBytes, options["--expected-capture-receipt-sha256"],
                        options["--expected-scalar-request-sha256"], expectedPin, cancellationToken);
                pinCommitted = true;
            }
            else
                PublishPair(options["--request-output"], requestBytes, options["--capture-receipt"], receiptBytes, cancellationToken);
            published = true;
            var report = new
            {
                status = "Bound", runId = run.RunId, requestSha256,
                diagnosticObservation = observation is null ? null : new
                {
                    requestSha256,
                    scope = run.ReferencedNodeObservations.Count == 0 ? "SingleCscNodeStagedInputs" : "ProjectGraphStagedInputs",
                    referencedNodes = run.ReferencedNodeObservations.Select(node => new
                    {
                        node.ProjectId, node.Evidence.NodeKey, node.Evidence.RunId, node.Evidence.CscLogSha256,
                        node.Evidence.ProjectSha256, node.Evidence.ResponseSha256, node.Observation.ReceiptSha256,
                        node.Observation.ChildProcessKey, node.Observation.CscConsumption
                    }),
                    run.CaptureSha256, run.SnapshotSha256, CscLogSha256 = run.Evidence!.CscLogSha256,
                    ReceiptSha256 = receipt.GetProperty("receiptSha256").GetString(),
                    metadataReferenceCount = observation.Inputs.Count(input => input.Kind == "metadataReference"),
                    analyzerDependencyCount = observation.Inputs.Count(input => input.Kind == "analyzerDependency"),
                    semanticConsumption = observation.CscConsumption,
                    observation
                },
                captureReceiptSha256 = receiptSha256,
                captureReceipt = Path.GetFullPath(options["--capture-receipt"]),
                request = Path.GetFullPath(options["--request-output"])
            };
            if (committed is null)
                Console.WriteLine(JsonSerializer.Serialize(report, json));
            else
            {
                var output = JsonSerializer.SerializeToNode(report, json)!.AsObject();
                output["retention"] = JsonSerializer.SerializeToNode(committed, json);
                Console.WriteLine(output.ToJsonString(json));
            }
            return 0;
        }
        catch (CoreHlsPublicationInterruptedException interrupted)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new
            {
                status = "PublicationInterrupted", projectId = interrupted.ProjectId,
                captureSha256 = interrupted.CaptureSha256, requestSha256 = interrupted.RequestSha256,
                receiptSha256 = interrupted.ReceiptSha256,
                proposedGeneration = interrupted.PendingAdvance?.ProposedGeneration,
                proposedLedgerSha256 = interrupted.PendingAdvance?.ProposedLedgerSha256,
                automaticRetry = false, message = interrupted.Message
            }));
            return 2;
        }
        catch (CoreHlsAdvanceUncertainException error)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new
            {
                status = "AdvanceUncertain", proposedGeneration = error.ProposedGeneration,
                proposedLedgerSha256 = error.ProposedLedgerSha256, published, pinCommitted,
                automaticRetry = false, message = error.Message
            }));
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or KeyNotFoundException or OperationCanceledException or
            NotSupportedException or OverflowException or InvalidOperationException or FormatException)
        {
            string status = (published, pinCommitted) switch
            {
                (true, true) => "PublishedAndRetainedWithError",
                (true, false) => "PublishedWithError",
                (false, true) => "RetainedWithError",
                _ when ex is OperationCanceledException => "Cancelled",
                _ => "Refused"
            };
            Console.Error.WriteLine(JsonSerializer.Serialize(new { status, message = ex.Message }));
            return ex is OperationCanceledException ? 130 : 2;
        }
    }

    private static CoreHlsTransitionV1? ReadTransition(Dictionary<string, string> options, JsonSerializerOptions json, CancellationToken token) =>
        options.TryGetValue("--transition", out string? path)
            ? JsonSerializer.Deserialize<CoreHlsTransitionV1>(ReadBounded(path, 256 * 1024, token), json)
                ?? throw new InvalidDataException("Transition contract is empty.")
            : null;

    private static string? ReadAuthoritySha(string workspacePath)
    {
        try
        {
            using var ledger = File.Open(Path.Combine(workspacePath, "authority.v1"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexStringLower(SHA256.HashData(ledger));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static CoreHlsCaptureEngineV1 OpenWorkspace(Dictionary<string, string> options, CancellationToken token)
    {
        byte[] key = ReadBounded(options["--authority-key-file"], 32, token);
        try { return new(options["--workspace"], key, options.ContainsKey("--initialize")); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static Dictionary<string, string> ParseOptions(string[] args, bool retain, ref bool reopen)
    {
        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || !args[i].StartsWith("--", StringComparison.Ordinal) ||
                !parsed.TryAdd(args[i], args[i + 1]))
                throw new InvalidDataException("Malformed or repeated bind option.");
        }
        // The ordinary bind entry accepts an explicitly unqualified retained request.
        // Its output contract excludes Csc receipts and all fresh observation inputs.
        reopen |= !retain && parsed.ContainsKey("--retention-manifest");
        bool persistent = retain || reopen || parsed.ContainsKey("--workspace");
        var required = new HashSet<string>(StringComparer.Ordinal) { "--semantic-context", "--capture-sha256" };
        if (persistent) required.UnionWith(["--workspace", "--authority-key-file", "--project-id"]);
        if (reopen)
        {
            required.UnionWith(["--snapshot-sha256", "--compiler-graph-sha256", "--retention-manifest",
                "--expected-request-sha256"]);
            if (parsed.ContainsKey("--transition")) required.Add("--expected-scalar-request-sha256");
            if (required.Where(key => key.EndsWith("-sha256", StringComparison.Ordinal))
                .Any(key => !parsed.TryGetValue(key, out var sha) || sha.Length != 64 || !sha.All(char.IsAsciiHexDigitLower)) ||
                parsed.TryGetValue("--expected-scalar-request-sha256", out var scalar) &&
                scalar == parsed.GetValueOrDefault("--expected-request-sha256"))
                throw new InvalidDataException("CWHLS3001: expected independent lowercase reopen pins.");
        }
        else
            required.UnionWith(["--csc-log", "--csc-log-sha256", "--target-input-receipt",
                "--response-snapshot", "--evaluated-project-capture"]);
        if (!retain) required.Add("--request-output");
        if (!retain && !reopen) required.Add("--capture-receipt");
        var allowed = new HashSet<string>(required, StringComparer.Ordinal);
        if (!retain) allowed.Add("--transition");
        if (!retain && !reopen && parsed.ContainsKey("--expected-request-sha256"))
        {
            string[] pins = parsed.ContainsKey("--transition")
                ? ["--expected-request-sha256", "--expected-capture-receipt-sha256", "--expected-scalar-request-sha256"]
                : ["--expected-request-sha256", "--expected-capture-receipt-sha256"];
            if (pins.Any(name => !parsed.TryGetValue(name, out var pin) || pin.Length != 64 ||
                !pin.All(char.IsAsciiHexDigitLower)))
                throw new InvalidDataException("CWHLS3001: expected complete lowercase request and receipt pins.");
            allowed.UnionWith(pins);
        }
        if (!reopen) allowed.UnionWith(["--observation", "--observation-pins", "--node-observations"]);
        if (persistent && !reopen) allowed.UnionWith(["--collect-unleased", "--initialize", "--previous-snapshot-sha256", "--previous-capture-sha256"]);
        if (required.Any(key => !parsed.ContainsKey(key)) ||
            parsed.ContainsKey("--observation") != parsed.ContainsKey("--observation-pins") ||
            parsed.ContainsKey("--node-observations") && !parsed.ContainsKey("--observation") ||
            parsed.ContainsKey("--previous-snapshot-sha256") != parsed.ContainsKey("--previous-capture-sha256") ||
            persistent && parsed.TryGetValue("--project-id", out var project) &&
                (string.IsNullOrWhiteSpace(project) || project.Length > 128 || project.Any(char.IsControl)) ||
            parsed.TryGetValue("--collect-unleased", out var collect) && collect != "true" ||
            parsed.TryGetValue("--initialize", out var init) && (init != "true" || parsed.ContainsKey("--previous-snapshot-sha256")) ||
            parsed.Keys.Any(key => !allowed.Contains(key)))
            throw new InvalidDataException("Required bind options are missing or an unknown option was supplied.");
        return parsed;
    }

    private static byte[] ReadBounded(string path, int maximum, CancellationToken token) =>
        CoreHlsCaptureEngineV1.ReadCaptureInput(path, maximum, token);

    private static bool Within(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void RejectRedirects(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new InvalidDataException("Linked binding file.");
        for (var directory = new FileInfo(path).Directory; directory is not null; directory = directory.Parent)
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Binding directories must exist without redirects.");
    }

    private static void PublishPair(string requestPath, byte[] request, string receiptPath, byte[] receipt, CancellationToken token)
    {
        requestPath = Path.GetFullPath(requestPath);
        receiptPath = Path.GetFullPath(receiptPath);
        RejectRedirects(requestPath);
        RejectRedirects(receiptPath);
        if (string.Equals(requestPath, receiptPath, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            File.Exists(requestPath) || File.Exists(receiptPath))
            throw new InvalidDataException("Expected two distinct new output files.");
        // Publish the request last. A reader must never see a partially written request.
        string? stagedRequest = null, stagedReceipt = null;
        try
        {
            Stage(requestPath, request, ref stagedRequest);
            Stage(receiptPath, receipt, ref stagedReceipt);
            token.ThrowIfCancellationRequested();
            File.Move(stagedReceipt!, receiptPath, overwrite: false);
            stagedReceipt = null;
            File.Move(stagedRequest!, requestPath, overwrite: false);
            stagedRequest = null;
        }
        finally
        {
            if (stagedRequest is not null) File.Delete(stagedRequest);
            if (stagedReceipt is not null) File.Delete(stagedReceipt);
        }

        void Stage(string path, byte[] bytes, ref string? owned)
        {
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            owned = temp;
            for (int offset = 0; offset < bytes.Length; offset += 65536)
            {
                token.ThrowIfCancellationRequested();
                stream.Write(bytes.AsSpan(offset, Math.Min(65536, bytes.Length - offset)));
            }
            stream.Flush(true);
        }
    }
}
