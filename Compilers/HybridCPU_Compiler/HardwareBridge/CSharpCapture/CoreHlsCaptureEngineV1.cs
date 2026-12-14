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
        CscCaptureHost.Run(arguments, cancellationToken);

    /// <summary>Validates actual Csc host records and input receipt before binding an evaluated graph.</summary>
    public CoreHlsCompilationRequestV1 CaptureAndBind(ReadOnlyMemory<byte> cscHostLog,
        string expectedCscHostLogSha256, ReadOnlyMemory<byte> targetInputReceipt,
        ReadOnlyMemory<byte> evaluatedProjectCapture, string captureSha256,
        CoreHlsRequestInputV2 semanticContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(semanticContext);
        CoreHlsCaptureRunEvidenceV1 evidence = ReadCscEvidence(cscHostLog,
            expectedCscHostLogSha256, targetInputReceipt, semanticContext.Toolchain.SdkVersion);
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
        string expectedLogSha256, ReadOnlyMemory<byte> receiptBytes, string expectedSdk)
    {
        const int maxLogBytes = 4 * 1024 * 1024;
        const int maxReceiptBytes = 2 * 1024 * 1024;
        if (logBytes.IsEmpty || logBytes.Length > maxLogBytes || receiptBytes.IsEmpty ||
            receiptBytes.Length > maxReceiptBytes || !IsSha(expectedLogSha256) ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(logBytes.Span), Convert.FromHexString(expectedLogSha256)))
            throw new InvalidDataException("Csc host log or target-input receipt exceeds its bound or differs from its external SHA-256 pin.");

        JsonElement[] rows = ReadJsonLines(logBytes, 3, "Csc host log");
        if (rows.Any(row => Text(row, "schema") != "hybridcpu.csc-launch-probe/v1") ||
            Text(rows[0], "record") != "launch" || Text(rows[1], "record") != "response-snapshot" ||
            Text(rows[2], "record") != "result")
            throw new InvalidDataException("Csc host log schema or record order is unsupported.");
        string runId = Text(rows[0], "runId");
        if (!CoreHlsCaptureRunIdentityV1.IsValid(runId) || rows.Skip(1).Any(row => Text(row, "runId") != runId))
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
        if (Text(result, "responseSha256") != responseSha || Integer(response, "responseBytes") is < 1 or > 2 * 1024 * 1024 ||
            Integer(result, "responseBytes") != Integer(response, "responseBytes"))
            throw new InvalidDataException("Csc response snapshot and child result pins disagree.");
        string receiptSha = Sha(Text(result, "targetInputCaptureSha256"), "target-input receipt pin");
        if (Text(result, "targetInputCaptureStatus") != "Captured" ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(receiptBytes.Span), Convert.FromHexString(receiptSha)))
            throw new InvalidDataException("Csc run has no byte-matching target-input receipt.");

        JsonElement receipt = ReadJson(receiptBytes, "target-input receipt");
        string receiptSchema = Text(receipt, "schema");
        if (receiptSchema is not ("circuitweave.csharp-hls-csc-target-input-capture/v1" or
            "circuitweave.csharp-hls-csc-target-input-capture/v2") ||
            Text(receipt, "qualification") != "DiagnosticOnly" || Text(receipt, "admission") != "NotAdmitted" ||
            Text(receipt, "captureBoundary") != "same-build-invocation" ||
            Text(receipt, "sdkVersion") != expectedSdk)
            throw new InvalidDataException("Target-input receipt schema, status or SDK differs from the semantic request.");
        JsonElement producer = receipt.GetProperty("producerIdentity");
        if (Text(producer, "id") != "hardwarebridge.csc-launch-probe/v1" ||
            Sha(Text(producer, "sha256"), "target-input probe executable pin") != compilerSha)
            throw new InvalidDataException("Target-input receipt compiler host pin differs from Csc launch evidence.");
        JsonElement invocation = receipt.GetProperty("cscInvocation");
        if (Integer(invocation, "pid") != Integer(result, "childPid") ||
            Integer(invocation, "childExitCode") != 0 || Text(invocation, "responseSha256") != responseSha)
            throw new InvalidDataException("Target-input receipt does not bind the exact Csc child and response bytes.");

        ValidateArtifact(receipt.GetProperty("project"));
        ValidateArtifact(receipt.GetProperty("projectAssets"));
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
        foreach (JsonElement analyzer in invocation.GetProperty("analyzerRoots").EnumerateArray())
            ValidateArtifact(analyzer);
        if (Integer(invocation, "analyzerRootCount") != invocation.GetProperty("analyzerRoots").GetArrayLength() ||
            invocation.GetProperty("analyzerRoots").GetArrayLength() == 0)
            throw new InvalidDataException("Target-input receipt analyzer root inventory is incomplete.");

        string logSha = Convert.ToHexStringLower(SHA256.HashData(logBytes.Span));
        return new(runId, logSha, compilerSha, responseSha, receiptSha);
    }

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

    private static void ValidateArtifact(JsonElement artifact)
    {
        if (string.IsNullOrWhiteSpace(Text(artifact, "fullPath")) ||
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
