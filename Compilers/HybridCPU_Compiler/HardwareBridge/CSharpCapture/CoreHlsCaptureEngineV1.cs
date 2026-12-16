using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Standalone bounded adapter from a pinned SDK capture to reusable Core HLS requests.</summary>
public sealed class CoreHlsCaptureEngineV1 : IDisposable
{
    private readonly CoreHlsSnapshotStoreV1 _snapshots;

    public CoreHlsCaptureEngineV1(int maxPinnedSnapshots = 8,
        long maxRetainedBytes = 512L * 1024 * 1024)
    {
        _snapshots = new(maxPinnedSnapshots, maxRetainedBytes);
    }

    public static string CreateRunId() => CoreHlsCaptureRunIdentityV1.Create();

    /// <summary>Runs the pinned Csc launch capture host and returns the child or host exit code.</summary>
    public static int RunCscCapture(IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default) =>
        global::HardwareBridge.CscLaunchProbe.CscCaptureHost.Run(arguments, cancellationToken);

    /// <summary>Recheck retained response bytes as well as the externally pinned launch and target receipt.</summary>
    public CoreHlsCompilationRequestV1 CaptureAndBindWithResponse(ReadOnlyMemory<byte> cscHostLog,
        string expectedCscHostLogSha256, ReadOnlyMemory<byte> targetInputReceipt,
        ReadOnlyMemory<byte> responseSnapshot, ReadOnlyMemory<byte> evaluatedProjectCapture,
        string captureSha256, CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken = default)
    {
        if (responseSnapshot.Length is < 1 or > 2 * 1024 * 1024)
            throw new InvalidDataException("A bounded response snapshot is required.");
        return Bind(cscHostLog, expectedCscHostLogSha256, targetInputReceipt, evaluatedProjectCapture,
            captureSha256, semanticContext, responseSnapshot.ToArray(), cancellationToken);
    }

    /// <summary>Bind diagnostic file observations to the exact successful Csc launch.</summary>
    public (CoreHlsCompilationRequestV1 Request, HardwareBridgeCscFileIoObservationResultV2 Observation)
        CaptureAndBindWithObservation(ReadOnlyMemory<byte> cscHostLog, string expectedCscHostLogSha256,
            ReadOnlyMemory<byte> targetInputReceipt, ReadOnlyMemory<byte> responseSnapshot,
            ReadOnlyMemory<byte> evaluatedProjectCapture, string captureSha256,
            CoreHlsRequestInputV2 semanticContext, ReadOnlyMemory<byte> observationBytes,
            HardwareBridgeCscFileIoExpectedPinsV2 expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        if (cscHostLog.Length is < 1 or > 4 * 1024 * 1024 || responseSnapshot.Length is < 1 or > 2 * 1024 * 1024)
            throw new InvalidDataException("A bounded launch log and retained response are required.");
        var frozenLog = cscHostLog.ToArray();
        var frozenResponse = responseSnapshot.ToArray();
        var request = Bind(frozenLog, expectedCscHostLogSha256, targetInputReceipt,
            evaluatedProjectCapture, captureSha256, semanticContext, frozenResponse, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var records = ReadJsonLines(frozenLog, 3, "Csc host log");
            var launch = records.Single(r => Text(r, "record") == "launch");
            var result = records.Single(r => Text(r, "record") == "result");
            if (Integer(launch, "probePid") != expected.ParentProcessId ||
                Integer(result, "childPid") != expected.ChildProcessId ||
                GetOptionalFileTime(launch, "probeCreationFileTimeUtc") is not long parentTime ||
                GetOptionalFileTime(result, "childCreationFileTimeUtc") is not long childTime ||
                parentTime != expected.ParentCreationFileTimeUtc || childTime != expected.ChildCreationFileTimeUtc)
                throw new InvalidDataException("Observation process identities differ from the captured launch.");
            var snapshot = _snapshots.GetCompilerInputs(request.Run);
            var staged = new List<HardwareBridgeCscFileIoExpectedInputV2>();
            string responsePath = Path.GetRelativePath(Text(launch, "workingDirectory"),
                Text(records[1], "responseFilePath")).Replace('\\', '/');
            if (Path.IsPathRooted(responsePath) || responsePath == ".." ||
                responsePath.StartsWith("../", StringComparison.Ordinal))
                throw new InvalidDataException("Csc response is outside the captured working directory.");
            staged.Add(new("responseFile", responsePath, request.Run.Evidence!.ResponseSha256, frozenResponse.Length));
            if (!string.Equals(Text(launch, "targetExecutablePath"), expected.ChildImagePath,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                request.Run.Evidence.CompilerSha256 != expected.ChildImageSha256 ||
                request.Run.CaptureSha256 != expected.ProjectCaptureSha256)
                throw new InvalidDataException("Observation compiler or project capture differs from the pinned launch.");

            // This process cannot attest to the source reads of a referenced project's compiler.
            if (snapshot.TryGetProperty("projectReferences", out var projects) && projects.GetArrayLength() != 0)
                throw new InvalidDataException("Project references require separate observations for their Csc nodes.");
            var generated = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (snapshot.TryGetProperty("generatedSources", out var outputs))
                foreach (var output in outputs.EnumerateArray())
                    generated.Add(Text(output, "path").Replace('\\', '/'), Text(output, "sha256"));

            var retainedOutputs = new Dictionary<string, (string Sha, long Length)>(StringComparer.OrdinalIgnoreCase);
            void AddFiles(string kind, JsonElement files)
            {
                foreach (var file in files.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string path = Text(file, "path").Replace('\\', '/');
                    string sha = Text(file, "sha256");
                    string encoded = Text(file, "base64");
                    int padding = encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0;
                    long length = encoded.Length / 4L * 3 - padding;
                    if (kind == "source" && generated.TryGetValue(path, out string? outputSha))
                    {
                        if (outputSha != sha || !retainedOutputs.TryAdd(path, (sha, length)))
                            throw new InvalidDataException("Generated source does not match the retained source bytes.");
                        continue;
                    }
                    staged.Add(new(kind, path, sha, length));
                    if (staged.Count > HardwareBridgeCscFileIoObservationV2Reader.MaximumInputCount)
                        throw new InvalidDataException("Compiler input observation budget exceeded.");
                }
            }
            AddFiles("source", snapshot.GetProperty("sources"));
            AddFiles("metadataReference", snapshot.GetProperty("metadataReferences"));
            if (snapshot.TryGetProperty("generatorInputs", out var generator))
            {
                AddFiles("analyzer", generator.GetProperty("analyzers"));
                AddFiles("additionalFile", generator.GetProperty("additionalFiles"));
                AddFiles("analyzerConfig", generator.GetProperty("analyzerConfigs"));
                AddFiles("embeddedFile", generator.GetProperty("embeddedFiles"));
                if (generator.TryGetProperty("analyzerDependencies", out var dependencies))
                    AddFiles("analyzerDependency", dependencies);
            }
            if (generated.Count != retainedOutputs.Count)
                throw new InvalidDataException("Generated sources are missing from the frozen source inventory.");
            if (generated.Count != 0 || result.TryGetProperty("generatedOutputCaptureStatus", out var status) &&
                status.ValueKind != JsonValueKind.Null)
            {
                if (Text(result, "generatedOutputCaptureStatus") != "Captured" ||
                    !result.TryGetProperty("generatedOutputPins", out var pins) || pins.GetArrayLength() != generated.Count)
                    throw new InvalidDataException("Generated outputs lack a complete same-run compiler inventory.");
                foreach (var pin in pins.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!retainedOutputs.Remove(Text(pin, "path").Replace('\\', '/'), out var retained) ||
                        retained.Sha != Text(pin, "sha256") || retained.Length != Integer(pin, "bytes"))
                        throw new InvalidDataException("Generated output differs from the same-run compiler output.");
                }
            }
            // Only the independently observed inventory can account for dynamically
            // loaded analyzer dependencies. They are not direct response switches.
            var direct = staged.Where(input => input.Kind is not ("responseFile" or "analyzerDependency"))
                .ToDictionary(input => input.RelativePath, StringComparer.OrdinalIgnoreCase);
            if (!result.TryGetProperty("leasedResponseInputs", out var leases) ||
                leases.ValueKind != JsonValueKind.Array || leases.GetArrayLength() != direct.Count)
                throw new InvalidDataException("A complete same-run local Csc input lease inventory is required.");
            foreach (var lease in leases.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!direct.Remove(Text(lease, "RelativePath"), out var input) ||
                    Text(lease, "Kind") != input.Kind || Text(lease, "Sha256") != input.Sha256 ||
                    Integer(lease, "Bytes") != input.ByteLength)
                    throw new InvalidDataException("The Csc response lease differs from the frozen compiler input.");
            }
            if (!CoreHlsCscObservationBindingV1.TryBind(request, observationBytes.Span, expected, staged,
                    out var observation, out string error) || observation is null)
                throw new InvalidDataException(error);
            cancellationToken.ThrowIfCancellationRequested();
            return (_snapshots.AttachObservation(request, observation, cancellationToken), observation);
        }
        catch
        {
            _snapshots.Release(request.Run);
            throw;
        }
    }

    private static long? GetOptionalFileTime(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long time) && time > 0 ? time : null;

    /// <summary>Bind the scalar and transition requests to one observed run and one snapshot lease.</summary>
    public CoreHlsTransitionRequestV1 CaptureAndBindTransition(ReadOnlyMemory<byte> cscHostLog,
        string expectedCscHostLogSha256, ReadOnlyMemory<byte> targetInputReceipt,
        ReadOnlyMemory<byte> responseSnapshot, ReadOnlyMemory<byte> evaluatedProjectCapture,
        string captureSha256, CoreHlsRequestInputV2 semanticContext, CoreHlsTransitionV1 transition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transition);
        var scalar = CaptureAndBindWithResponse(cscHostLog, expectedCscHostLogSha256, targetInputReceipt,
            responseSnapshot, evaluatedProjectCapture, captureSha256, semanticContext, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = scalar.WithTransition(transition);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            _snapshots.Release(scalar.Run);
            throw;
        }
    }

    /// <summary>Legacy metadata-only overload. A same-run response byte snapshot is required for binding.</summary>
    public CoreHlsCompilationRequestV1 CaptureAndBind(ReadOnlyMemory<byte> cscHostLog,
        string expectedCscHostLogSha256, ReadOnlyMemory<byte> targetInputReceipt,
        ReadOnlyMemory<byte> evaluatedProjectCapture, string captureSha256,
        CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken = default) =>
        throw new InvalidDataException("Same-run binding requires the retained Csc response bytes; use CaptureAndBindWithResponse.");

    private CoreHlsCompilationRequestV1 Bind(ReadOnlyMemory<byte> cscHostLog,
        string expectedCscHostLogSha256, ReadOnlyMemory<byte> targetInputReceipt,
        ReadOnlyMemory<byte> evaluatedProjectCapture, string captureSha256, CoreHlsRequestInputV2 semanticContext,
        byte[]? responseSnapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(semanticContext);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(semanticContext.Toolchain);
        CoreHlsCaptureRunEvidenceV1 evidence;
        try
        {
            evidence = ReadCscEvidence(cscHostLog, expectedCscHostLogSha256, targetInputReceipt,
                semanticContext.Toolchain.SdkVersion, responseSnapshot);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException("Malformed Csc capture evidence.", ex);
        }
        return _snapshots.ImportBound(evidence, evaluatedProjectCapture, captureSha256,
            semanticContext, cancellationToken);
    }

    public CoreHlsCompilationRequestV1 CreateRequest(CoreHlsCaptureRunV1 run,
        CoreHlsRootV1 root, CoreHlsIntentV1 intent, CoreHlsTargetV1 target,
        ReadOnlyMemory<byte> canonicalCompanionJson, CancellationToken cancellationToken = default) =>
        _snapshots.CreateRequest(run, root, intent, target, canonicalCompanionJson, cancellationToken);

    public void Release(CoreHlsCaptureRunV1 run) => _snapshots.Release(run);

    public void Dispose() => _snapshots.Dispose();

    private static CoreHlsCaptureRunEvidenceV1 ReadCscEvidence(ReadOnlyMemory<byte> logBytes,
        string expectedLogSha256, ReadOnlyMemory<byte> receiptBytes, string expectedSdk, byte[]? responseSnapshot)
    {
        const int maxLogBytes = 4 * 1024 * 1024;
        const int maxReceiptBytes = 2 * 1024 * 1024;
        if (logBytes.IsEmpty || logBytes.Length > maxLogBytes || receiptBytes.IsEmpty ||
            receiptBytes.Length > maxReceiptBytes || !IsSha(expectedLogSha256))
            throw new InvalidDataException("Invalid capture evidence size or log pin.");
        logBytes = logBytes.ToArray();
        receiptBytes = receiptBytes.ToArray();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(logBytes.Span), Convert.FromHexString(expectedLogSha256)))
            throw new InvalidDataException("Csc host log or target-input receipt exceeds its bound or differs from its external SHA-256 pin.");

        JsonElement[] rows = ReadJsonLines(logBytes, 3, "Csc host log");
        if (rows.Any(row => Text(row, "schema") != "hybridcpu.csc-launch-probe/v1") ||
            Text(rows[0], "record") != "launch" || Text(rows[1], "record") != "response-snapshot" ||
            Text(rows[2], "record") != "result")
            throw new InvalidDataException("Csc host log schema or record order is unsupported.");
        string runId = Text(rows[0], "runId");
        string buildId = Text(rows[0], "buildRunId");
        string nodeKey = Text(rows[0], "nodeKey");
        if (!CoreHlsCaptureRunIdentityV1.IsValid(runId) ||
            string.IsNullOrWhiteSpace(buildId) || buildId.Length > 128 || buildId.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(nodeKey) || nodeKey.Length > 512 || nodeKey.Any(char.IsControl) ||
            rows.Skip(1).Any(row => Text(row, "runId") != runId))
            throw new InvalidDataException("Csc host run identity is malformed or inconsistent.");
        JsonElement launch = rows[0], response = rows[1], result = rows[2];
        string compilerSha = Sha(Text(launch, "targetExecutableSha256"), "Csc executable pin");
        if (!Boolean(launch, "targetPathPinMatched") || !Boolean(launch, "targetHashPinMatched") ||
            Text(launch, "expectedExecutableSha256") != compilerSha ||
            !Boolean(response, "sourceHeldReadOnlyUntilChildExit") ||
            Text(result, "status") != "Exited" || !Boolean(result, "childStarted") ||
            Integer(result, "childExitCode") != 0)
            throw new InvalidDataException("Csc run lacks matching executable, response-handle or successful child evidence.");
        string responseSha = Sha(Text(response, "responseSha256"), "Csc response pin");
        if (responseSnapshot is not null && (responseSnapshot.LongLength != Integer(response, "responseBytes") ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(responseSnapshot), Convert.FromHexString(responseSha))))
            throw new InvalidDataException("Retained response bytes differ from the observed Csc run.");
        if (Text(launch, "responseFilePath") != Text(response, "responseFilePath") ||
            Text(launch, "responseCopyPath") != Text(response, "responseCopyPath") ||
            Text(result, "responseCopyPath") != Text(response, "responseCopyPath") ||
            Text(result, "responseSha256") != responseSha || Integer(response, "responseBytes") is < 1 or > 2 * 1024 * 1024 ||
            Integer(result, "responseBytes") != Integer(response, "responseBytes"))
            throw new InvalidDataException("Csc response snapshot and child result pins disagree.");
        string receiptSha = Sha(Text(result, "targetInputCaptureSha256"), "target-input receipt pin");
        if (Text(result, "targetInputCaptureStatus") != "Captured" ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(receiptBytes.Span), Convert.FromHexString(receiptSha)))
            throw new InvalidDataException("Csc run has no byte-matching target-input receipt.");

        JsonElement receipt = ReadJson(receiptBytes, "target-input receipt");
        string receiptSchema = Text(receipt, "schema");
        if (receiptSchema != "circuitweave.csharp-hls-csc-target-input-capture/v2" ||
            Text(receipt, "qualification") != "DiagnosticOnly" || Text(receipt, "admission") != "NotAdmitted" ||
            Text(receipt, "captureBoundary") != "same-build-invocation" ||
            Text(receipt, "runId") != buildId || Text(receipt, "nodeKey") != nodeKey ||
            Text(receipt, "sdkVersion") != expectedSdk)
            throw new InvalidDataException("Target-input receipt schema, status or SDK differs from the semantic request.");
        JsonElement producer = receipt.GetProperty("producerIdentity");
        if (Text(producer, "id") != "hardwarebridge.csc-launch-probe/v1" ||
            Sha(Text(producer, "sha256"), "probe executable pin") != Sha(Text(launch, "probeSha256"), "launch probe pin"))
            throw new InvalidDataException("Target-input receipt compiler host pin differs from Csc launch evidence.");
        JsonElement invocation = receipt.GetProperty("cscInvocation");
        if (Text(invocation, "nodeKey") != Text(receipt, "nodeKey") ||
            Integer(invocation, "pid") <= 0 || Integer(invocation, "pid") != Integer(result, "childPid") ||
            Integer(invocation, "childExitCode") != 0 || Text(invocation, "responseSha256") != responseSha)
            throw new InvalidDataException("Target-input receipt does not bind the exact Csc child and response bytes.");

        ValidateArtifact(receipt.GetProperty("project"), "path");
        ValidateArtifact(receipt.GetProperty("projectAssets"), "path");
        ValidateArtifact(producer, "path");
        var targetNames = new HashSet<string>(StringComparer.Ordinal);
        bool hasTargetInput = false;
        foreach (JsonElement target in receipt.GetProperty("targets").EnumerateArray())
        {
            string name = Text(target, "name");
            if (!targetNames.Add(name) || Text(target, "result") != "Success" ||
                Integer(target, "exitCode") != 0 || !Boolean(target, "outputsComplete"))
                throw new InvalidDataException("Target-input receipt has duplicate or unsuccessful target rows.");
            foreach (JsonElement item in target.GetProperty("items").EnumerateArray())
            {
                ValidateArtifact(item);
                hasTargetInput = true;
            }
        }
        if (!targetNames.Contains("ResolveTargetingPackAssets") || !targetNames.Contains("ResolveLockFileAnalyzers") ||
            !hasTargetInput)
            throw new InvalidDataException("Target-input receipt omits successful SDK or analyzer input inventories.");
        JsonElement analyzerRoots = invocation.GetProperty("analyzerRoots");
        foreach (JsonElement analyzer in analyzerRoots.EnumerateArray()) ValidateArtifact(analyzer);
        if (Integer(invocation, "analyzerRootCount") != analyzerRoots.GetArrayLength() ||
            analyzerRoots.GetArrayLength() == 0)
            throw new InvalidDataException("Target-input receipt analyzer root inventory is incomplete.");
        ValidateSameRunAnalyzerInventory(receipt, analyzerRoots);

        string logSha = Convert.ToHexStringLower(SHA256.HashData(logBytes.Span));
        return new(runId, logSha, compilerSha, responseSha, receiptSha,
            Sha(Text(receipt.GetProperty("project"), "sha256"), "project pin"),
            Text(receipt, "configuration"), Text(receipt, "targetFramework"), expectedSdk, buildId, nodeKey,
            responseSnapshot is not null);
    }

    private static void ValidateSameRunAnalyzerInventory(JsonElement receipt, JsonElement analyzerRoots)
    {
        JsonElement targets = receipt.GetProperty("targets");
        JsonElement finalTarget = targets.EnumerateArray().SingleOrDefault(target =>
            Text(target, "name") == "BeforeCoreCompile");
        if (finalTarget.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Target-input receipt omits the same-run BeforeCoreCompile inventory.");
        var targetAnalyzers = new Dictionary<string, (long Length, string Sha)>(PathComparer);
        foreach (JsonElement item in finalTarget.GetProperty("items").EnumerateArray())
        {
            if (Text(item, "itemKind") != "Analyzer") continue;
            ValidateArtifact(item);
            string path = CanonicalAnalyzerPath(Text(item, "fullPath"));
            if (!targetAnalyzers.TryAdd(path, (Integer(item, "byteLength"), Sha(Text(item, "sha256"), "analyzer item SHA-256"))))
                throw new InvalidDataException("Same-run final analyzer inventory contains duplicate paths.");
        }
        var responseAnalyzers = new HashSet<string>(PathComparer);
        foreach (JsonElement root in analyzerRoots.EnumerateArray())
        {
            string path = CanonicalAnalyzerPath(Text(root, "fullPath"));
            if (!responseAnalyzers.Add(path) || !targetAnalyzers.TryGetValue(path, out var item) ||
                item.Length != Integer(root, "byteLength") ||
                !StringComparer.Ordinal.Equals(item.Sha, Sha(Text(root, "sha256"), "response analyzer SHA-256")))
                throw new InvalidDataException("Csc response analyzer roots differ from the same-run final compiler inputs.");
        }
        if (responseAnalyzers.Count != targetAnalyzers.Count)
            throw new InvalidDataException("Same-run final analyzer inventory contains roots absent from the pinned Csc response.");
    }

    private static string CanonicalAnalyzerPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Analyzer inventory requires an absolute path without control characters.");
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException("Analyzer inventory path is malformed.", error);
        }
    }
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static JsonElement[] ReadJsonLines(ReadOnlyMemory<byte> bytes, int expectedCount, string label)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes.Span); }
        catch (DecoderFallbackException error) { throw new InvalidDataException(label + " is not strict UTF-8.", error); }
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != expectedCount) throw new InvalidDataException(label + " record count differs from the bounded schema.");
        JsonElement[] result = new JsonElement[lines.Length];
        for (int i = 0; i < lines.Length; i++)
        {
            using JsonDocument document = JsonDocument.Parse(lines[i].TrimEnd('\r'), new JsonDocumentOptions { MaxDepth = 32 });
            if (HasDuplicateProperties(document.RootElement)) throw new InvalidDataException(label + " contains duplicate properties.");
            result[i] = document.RootElement.Clone();
        }
        return result;
    }

    private static JsonElement ReadJson(ReadOnlyMemory<byte> bytes, string label)
    {
        using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        if (HasDuplicateProperties(document.RootElement)) throw new InvalidDataException(label + " contains duplicate properties.");
        return document.RootElement.Clone();
    }

    private static void ValidateArtifact(JsonElement artifact, string pathProperty = "fullPath")
    {
        if (string.IsNullOrWhiteSpace(Text(artifact, pathProperty)) ||
            string.IsNullOrWhiteSpace(Text(artifact, "capturedPath")) ||
            Integer(artifact, "byteLength") is < 1 or > 64L * 1024 * 1024)
            throw new InvalidDataException("Target-input artifact identity or byte length is outside its bound.");
        _ = Sha(Text(artifact, "sha256"), "target-input artifact SHA-256");
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new InvalidDataException("Missing or invalid " + property + " field.");

    private static bool Boolean(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : throw new InvalidDataException("Missing or invalid " + property + " field.");

    private static long Integer(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.TryGetInt64(out long number)
            ? number : throw new InvalidDataException("Missing or invalid " + property + " field.");

    private static string Sha(string value, string label) => IsSha(value)
        ? value.ToLowerInvariant() : throw new InvalidDataException(label + " is malformed.");

    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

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
