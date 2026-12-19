using System.Security.Cryptography;
using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

/// <summary>Entry for runs with a host log and a target-input receipt validated by the capture engine.</summary>
public sealed partial class CoreHlsSnapshotStoreV1
{
    internal System.Text.Json.JsonElement GetCompilerInputs(CoreHlsCaptureRunV1 run)
    {
        lock (_gate) return Resolve(run).FrozenCompilerInputs;
    }

    internal CoreHlsCompilationRequestV1 AttachObservation(CoreHlsCompilationRequestV1 request,
        HardwareBridgeCscFileIoObservationResultV2 observation,
        IReadOnlyList<CoreHlsNodeObservationV1> nodes, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var run = request.Run;
            request.RequireIssued();
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(request.RequestBytes)),
                    request.RequestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("CWHLS3001: issued request bytes changed.");
            var entry = ResolveEntry(run);
            if (run.FileObservation is not null || run.Evidence is not { } evidence ||
                evidence.BuildRunId != observation.RunId || evidence.NodeKey != observation.ProjectNodeId ||
                evidence.ResponseSha256 != observation.ResponseSha256 || run.CaptureSha256 != observation.ProjectCaptureSha256)
                throw new InvalidDataException("Observation belongs to another capture lease.");
            var retainedNodes = nodes.Take(65).ToArray();
            if (retainedNodes.Length > 64 || retainedNodes.Length != nodes.Count ||
                retainedNodes.Any(n => n.Observation.RunManifestSha256 != observation.RunManifestSha256 ||
                    n.Observation.RunId != observation.RunId || n.Observation.ProjectCaptureSha256 != run.CaptureSha256 ||
                    n.Evidence.NodeKey != n.Observation.ProjectNodeId || n.Evidence.ResponseSha256 != n.Observation.ResponseSha256))
                throw new InvalidDataException("CWHLS3011: inconsistent referenced compiler observation.");
            var observed = run with { FileObservation = observation,
                ReferencedNodeObservations = Array.AsReadOnly(retainedNodes) };
            var bound = CoreHlsCompilationRequestV1.Issue(this, observed, request.RequestBytes,
                request.RequestSha256, request.Artifact);
            long bytes = observation.ReceiptByteLength + retainedNodes.Sum(node => (long)node.Observation.ReceiptByteLength);
            long retained = checked(entry.Bytes + bytes);
            ReserveBytes(bytes);
            _reservedBytes -= bytes;
            _retainedBytes += bytes;
            entry.Run = observed;
            entry.Bytes = retained;
            return bound;
        }
    }

    internal CoreHlsCompilationRequestV1 ImportBound(CoreHlsCaptureRunEvidenceV1 evidence,
        ReadOnlyMemory<byte> captureBytes, string expectedCaptureSha256, CoreHlsRequestInputV2 context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (string.IsNullOrWhiteSpace(evidence.RunId) || !IsSha(evidence.CscLogSha256) ||
            !IsSha(evidence.CompilerSha256) || !IsSha(evidence.ResponseSha256) ||
            !IsSha(evidence.TargetInputReceiptSha256) || !evidence.ResponseBytesRechecked ||
            string.IsNullOrWhiteSpace(evidence.BuildRunId) || string.IsNullOrWhiteSpace(evidence.NodeKey))
            throw new InvalidDataException("Pinned Csc run evidence is incomplete.");
        return ImportCore(evidence.RunId, captureBytes, expectedCaptureSha256, context, evidence, cancellationToken);
    }
}


public sealed record CoreHlsNodeObservationV1(string ProjectId, CoreHlsCaptureRunEvidenceV1 Evidence,
    HardwareBridgeCscFileIoObservationResultV2 Observation);

/// <summary>Checks an independently supplied observation against a bound capture.</summary>
public static class CoreHlsCscObservationBindingV1
{
    public static bool TryBind(CoreHlsCompilationRequestV1 request, ReadOnlySpan<byte> receipt,
        HardwareBridgeCscFileIoExpectedPinsV2 expected,
        IReadOnlyList<HardwareBridgeCscFileIoExpectedInputV2> stagedInputs,
        out HardwareBridgeCscFileIoObservationResultV2? observation, out string error)
    {
        if (request?.Run is not { } run || expected is null ||
            !string.Equals(run.CaptureSha256, expected.ProjectCaptureSha256, StringComparison.Ordinal))
        {
            observation = null;
            error = "Observation belongs to a different project capture.";
            return false;
        }
        try
        {
            request.RequireIssued();
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(request.RequestBytes)),
                    request.RequestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("CWHLS3001: issued request bytes changed.");
        }
        catch (InvalidDataException ex)
        {
            observation = null;
            error = ex.Message;
            return false;
        }
        return TryBindNode(run.Evidence, receipt, expected, stagedInputs, out observation, out error);
    }

    internal static bool TryBindNode(CoreHlsCaptureRunEvidenceV1? evidence, ReadOnlySpan<byte> receipt,
        HardwareBridgeCscFileIoExpectedPinsV2 expected, IReadOnlyList<HardwareBridgeCscFileIoExpectedInputV2> stagedInputs,
        out HardwareBridgeCscFileIoObservationResultV2? observation, out string error)
    {
        observation = null;
        if (evidence is null || expected is null || stagedInputs is null || expected.Inputs is null ||
            stagedInputs.Count is < 1 or > HardwareBridgeCscFileIoObservationV2Reader.MaximumInputCount ||
            stagedInputs.Count != expected.Inputs.Count ||
            !string.Equals(evidence.CompilerSha256, expected.ChildImageSha256, StringComparison.Ordinal) ||
            !string.Equals(evidence.BuildRunId, expected.RunId, StringComparison.Ordinal) ||
            !string.Equals(evidence.NodeKey, expected.ProjectNodeId, StringComparison.Ordinal) ||
            !string.Equals(evidence.ResponseSha256, expected.ResponseSha256, StringComparison.Ordinal))
        {
            error = "Observation pins do not match the bound Csc build, node, compiler, inputs or response.";
            return false;
        }

        // The staged inventory comes from the capture boundary. Freeze it before reading
        // the external receipt so caller-owned collections cannot change during validation.
        var staged = stagedInputs.ToArray();
        var pins = expected.Inputs.ToArray();
        static string PathKey(string path) => path.Replace('\\', '/');
        if (staged.Length != pins.Length || staged.Length == 0 ||
            staged.Any(input => input is null) || pins.Any(input => input is null))
        {
            error = "Observation inventory differs from the staged compiler inputs.";
            return false;
        }
        var remaining = new Dictionary<string, HardwareBridgeCscFileIoExpectedInputV2>(StringComparer.Ordinal);
        foreach (var input in staged)
            if (string.IsNullOrEmpty(input.RelativePath) || !remaining.TryAdd(PathKey(input.RelativePath), input))
            {
                error = "Staged compiler input paths are missing or duplicated.";
                return false;
            }
        foreach (var pin in pins)
            if (string.IsNullOrEmpty(pin.RelativePath) ||
                !remaining.Remove(PathKey(pin.RelativePath), out var input) ||
                input.Kind != pin.Kind || input.Sha256 != pin.Sha256 || input.ByteLength != pin.ByteLength)
            {
                error = "Observation input pins differ from the staged compiler inputs.";
                return false;
            }

        return HardwareBridgeCscFileIoObservationV2Reader.TryRead(receipt,
            expected with { Inputs = pins }, out observation, out error);
    }
}


/// <summary>
/// Reads the proposed, run/host-bound Csc file-read observation envelope. This reader verifies
/// bounded structure and caller-supplied byte/process pins only. ETW does not expose bytes returned
/// to the process and this envelope is not authenticated, so the result is never semantic Csc
/// consumption evidence and is permanently DiagnosticOnly/NotAdmitted.
/// </summary>
public static class HardwareBridgeCscFileIoObservationV2Reader
{
    public const string Schema = "circuitweave.csharp-hls-csc-fileio-etw-observation/v2";
    public const string Qualification = "DiagnosticOnly";
    public const string Admission = "NotAdmitted";
    public const string CscConsumption = "NotEstablished";
    public const string BytesReturnedIdentity = "NotEstablishedByETW";
    public const string CollectorAuthentication = "NotEstablished";
    public const int MaximumReceiptBytes = 2 * 1024 * 1024;
    public const int MaximumInputCount = 256;
    public const int MaximumReadRangesPerInput = 65_536;
    public const int MaximumPathCharacters = 4096;
    public const long MaximumInputBytes = 64L * 1024 * 1024;
    public const long MaximumTotalInputBytes = 128L * 1024 * 1024;
    private const int MaximumJsonDepth = 8;

    public static bool TryRead(ReadOnlySpan<byte> receiptBytes,
        HardwareBridgeCscFileIoExpectedPinsV2 expected,
        out HardwareBridgeCscFileIoObservationResultV2? result,
        out string error)
    {
        result = null;
        error = string.Empty;
        if (receiptBytes.Length is < 2 or > MaximumReceiptBytes)
            return Refuse("Receipt length is outside the 2 MiB bound.", out error);
        if (expected?.Inputs is not { Count: >= 1 and <= MaximumInputCount })
            return Refuse("Caller-supplied input inventory is missing or outside bounds.", out error);
        expected = expected with { Inputs = expected.Inputs.ToArray() };
        if (!ValidExpected(expected))
            return Refuse("Caller-supplied expected pins are malformed.", out error);
        // A span can refer to a caller-owned mutable array. Hash and parse the same copy.
        byte[] frozenReceipt = receiptBytes.ToArray();
        string receiptSha = Sha(frozenReceipt);
        if (!Eq(receiptSha, expected.ReceiptSha256) || receiptBytes.Length != expected.ReceiptByteLength)
            return Refuse("Receipt byte length or SHA-256 differs from the external pin.", out error);

        try
        {
            // JsonDocument's UTF-8 parser rejects invalid/overlong UTF-8. Duplicate and unknown
            // members are rejected at every object boundary below; no legacy version fallback.
            using JsonDocument document = JsonDocument.Parse(frozenReceipt, new JsonDocumentOptions
            {
                MaxDepth = MaximumJsonDepth,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
            JsonElement root = document.RootElement;
            if (HasDuplicateProperties(root)) throw new InvalidDataException("Receipt contains duplicate properties.");
            CheckObject(root, "schema", "qualification", "admission", "status", "cscConsumption",
                "bytesReturnedIdentity", "collectorAuthentication", "scopeClaim", "run", "parent", "child",
                "host", "trace", "hostOutcomeTrust", "inputIntegrityStatus", "inputs");
            Match(Text(root, "schema", 128), Schema, "schema/version");
            Match(Text(root, "qualification", 64), Qualification, "qualification");
            Match(Text(root, "admission", 64), Admission, "admission");
            Match(Text(root, "status", 64), "CandidateOnly", "status");
            Match(Text(root, "cscConsumption", 64), CscConsumption, "Csc consumption claim");
            Match(Text(root, "bytesReturnedIdentity", 64), BytesReturnedIdentity, "ETW byte identity claim");
            Match(Text(root, "collectorAuthentication", 64), CollectorAuthentication, "collector authentication claim");
            Match(Text(root, "hostOutcomeTrust", 64), "SelfAsserted", "host outcome trust claim");
            Match(Text(root, "scopeClaim", 256),
                "OSReadObservationOnly;BytesReturnedIdentityNotEstablishedByETW;SemanticConsumptionNotEstablished;CollectorAuthenticationNotEstablished",
                "scope claim");
            Match(Text(root, "inputIntegrityStatus", 64), "InputsHashedAndSizedBeforeAndAfter", "input integrity status");

            JsonElement run = Get(root, "run");
            CheckObject(run, "runId", "manifestSha256", "projectNodeId", "projectCaptureSha256", "cscInputsSha256", "responseSha256");
            Match(Text(run, "runId", 128), expected.RunId, "run ID");
            Match(Hash(run, "manifestSha256"), expected.RunManifestSha256, "run manifest SHA-256");
            Match(Text(run, "projectNodeId", 1024), expected.ProjectNodeId, "project node ID");
            Match(Hash(run, "projectCaptureSha256"), expected.ProjectCaptureSha256, "project capture SHA-256");
            Match(Hash(run, "cscInputsSha256"), expected.CscInputsSha256, "Csc inputs SHA-256");
            Match(Hash(run, "responseSha256"), expected.ResponseSha256, "Csc response SHA-256");

            JsonElement parent = Get(root, "parent");
            CheckObject(parent, "pid", "creationFileTimeUtc", "processKey");
            Match(Int(parent, "pid", 1, int.MaxValue), expected.ParentProcessId, "parent PID");
            Match(Long(parent, "creationFileTimeUtc", 1, long.MaxValue), expected.ParentCreationFileTimeUtc, "parent creation FILETIME");
            Match(ULong(parent, "processKey", 1, ulong.MaxValue), expected.ParentProcessKey, "parent process key");

            JsonElement child = Get(root, "child");
            CheckObject(child, "pid", "creationFileTimeUtc", "processKey", "parentPid", "parentProcessKey",
                "imagePath", "imageSha256", "exitCode");
            Match(Int(child, "pid", 1, int.MaxValue), expected.ChildProcessId, "child PID");
            Match(Long(child, "creationFileTimeUtc", 1, long.MaxValue), expected.ChildCreationFileTimeUtc, "child creation FILETIME");
            Match(ULong(child, "processKey", 1, ulong.MaxValue), expected.ChildProcessKey, "child process key");
            Match(Int(child, "parentPid", 1, int.MaxValue), expected.ParentProcessId, "child parent PID");
            Match(ULong(child, "parentProcessKey", 1, ulong.MaxValue), expected.ParentProcessKey, "child parent process key");
            Match(AbsolutePath(Text(child, "imagePath", MaximumPathCharacters), "child image path"),
                AbsolutePath(expected.ChildImagePath, "expected child image path"), "child image path");
            Match(Hash(child, "imageSha256"), expected.ChildImageSha256, "child image SHA-256");
            Match(Int(child, "exitCode", 0, 0), 0, "child exit code");

            JsonElement host = Get(root, "host");
            CheckObject(host, "status", "isolation", "processCreated", "capabilityCountPassed", "processAssignedToJob", "processResumed",
                "activeProcessLimit", "appliedActiveProcessLimit", "memoryLimitBytes", "appliedMemoryLimitBytes",
                "timeoutMilliseconds", "appliedTimeoutMilliseconds", "cancelled", "timedOut", "profileDeleted",
                "jobClosed", "aclsRestored", "aliasRemoved", "readGrantSetSha256", "writeGrantSetSha256");
            Match(Text(host, "status", 64), "CandidateOnly", "host status");
            Match(Text(host, "isolation", 64), "AppContainerCapabilityFree", "host isolation");
            Match(Bool(host, "processCreated"), true, "host process creation");
            Match(Int(host, "capabilityCountPassed", 0, 0), 0, "host capability count");
            Match(Bool(host, "processAssignedToJob"), true, "host Job assignment");
            Match(Bool(host, "processResumed"), true, "host process resume");
            int activeLimit = Int(host, "activeProcessLimit", 1, 16);
            Match(Int(host, "appliedActiveProcessLimit", 1, 16), activeLimit, "applied active process limit");
            long memoryLimit = Long(host, "memoryLimitBytes", 1, 2L * 1024 * 1024 * 1024);
            Match(Long(host, "appliedMemoryLimitBytes", 1, 2L * 1024 * 1024 * 1024), memoryLimit, "applied memory limit");
            int timeout = Int(host, "timeoutMilliseconds", 1, 120_000);
            Match(Int(host, "appliedTimeoutMilliseconds", 1, 120_000), timeout, "applied timeout");
            Match(Bool(host, "cancelled"), false, "host cancellation");
            Match(Bool(host, "timedOut"), false, "host timeout");
            Match(Bool(host, "profileDeleted"), true, "AppContainer profile cleanup");
            Match(Bool(host, "jobClosed"), true, "Job cleanup");
            Match(Bool(host, "aclsRestored"), true, "ACL restoration");
            Match(Bool(host, "aliasRemoved"), true, "working-directory alias cleanup");
            _ = Hash(host, "readGrantSetSha256");
            _ = Hash(host, "writeGrantSetSha256");

            JsonElement trace = Get(root, "trace");
            CheckObject(trace, "eventsLost", "truncatedEvents", "matchedFileEvents", "ignoredOtherProcessEvents");
            Match(Int(trace, "eventsLost", 0, 0), 0, "ETW event loss");
            Match(Int(trace, "truncatedEvents", 0, 0), 0, "ETW truncated events");
            int matchedEvents = Int(trace, "matchedFileEvents", 1, int.MaxValue);
            int ignoredEvents = Int(trace, "ignoredOtherProcessEvents", 0, int.MaxValue);

            JsonElement inputsElement = Get(root, "inputs");
            if (inputsElement.ValueKind != JsonValueKind.Array || inputsElement.GetArrayLength() is < 1 or > MaximumInputCount)
                throw new InvalidDataException("Input inventory is outside its bounded range.");
            if (expected.Inputs.Count is < 1 or > MaximumInputCount)
                throw new InvalidDataException("External input allowlist is outside its bounded range.");
            var observedInputs = new List<HardwareBridgeCscFileIoObservedInputV2>(inputsElement.GetArrayLength());
            var expectedByPath = expected.Inputs.ToDictionary(input => NormalizeRelativePath(input.RelativePath), StringComparer.OrdinalIgnoreCase);
            var observedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            long totalReadRanges = 0;
            bool responseObserved = false;
            for (int i = 0; i < inputsElement.GetArrayLength(); i++)
            {
                JsonElement input = inputsElement[i];
                CheckObject(input, "kind", "relativePath", "sha256", "byteLength", "beforeSha256", "afterSha256",
                    "beforeByteLength", "afterByteLength", "beforeLastWriteFileTimeUtc", "afterLastWriteFileTimeUtc", "readRanges");
                string kind = Text(input, "kind", 32);
                if (!InputKind(kind))
                    throw new InvalidDataException("Unsupported compiler input kind.");
                string relativePath = NormalizeRelativePath(Text(input, "relativePath", MaximumPathCharacters));
                if (!observedPaths.Add(relativePath)) throw new InvalidDataException("Input path is duplicated after normalization.");
                if (!expectedByPath.TryGetValue(relativePath, out HardwareBridgeCscFileIoExpectedInputV2? expectedInput))
                    throw new InvalidDataException("Observed input is not present in the external allowlist.");
                Match(kind, expectedInput.Kind, "input kind");
                string sha = Hash(input, "sha256");
                Match(sha, expectedInput.Sha256, "input SHA-256");
                long byteLength = Long(input, "byteLength", 1, MaximumInputBytes);
                Match(byteLength, expectedInput.ByteLength, "input byte length");
                Match(Hash(input, "beforeSha256"), sha, "pre-capture input SHA-256");
                Match(Hash(input, "afterSha256"), sha, "post-capture input SHA-256");
                Match(Long(input, "beforeByteLength", 1, MaximumInputBytes), byteLength, "pre-capture input byte length");
                Match(Long(input, "afterByteLength", 1, MaximumInputBytes), byteLength, "post-capture input byte length");
                Match(Long(input, "beforeLastWriteFileTimeUtc", 1, long.MaxValue),
                    Long(input, "afterLastWriteFileTimeUtc", 1, long.MaxValue), "input last-write time stability");
                if (kind == "responseFile") Match(sha, expected.ResponseSha256, "response file input SHA-256");
                totalBytes = checked(totalBytes + byteLength);
                if (totalBytes > MaximumTotalInputBytes) throw new InvalidDataException("Total compiler input bytes exceed 128 MiB.");
                responseObserved |= kind == "responseFile" && Eq(relativePath, NormalizeRelativePath(expectedInput.RelativePath));

                JsonElement ranges = Get(input, "readRanges");
                if (ranges.ValueKind != JsonValueKind.Array || ranges.GetArrayLength() is < 1 or > MaximumReadRangesPerInput)
                    throw new InvalidDataException("Input read ranges are outside their bounded range.");
                totalReadRanges = checked(totalReadRanges + ranges.GetArrayLength());
                long nextOffset = 0;
                for (int j = 0; j < ranges.GetArrayLength(); j++)
                {
                    JsonElement range = ranges[j];
                    CheckObject(range, "offset", "byteLength");
                    long offset = Long(range, "offset", 0, byteLength);
                    long rangeBytes = Long(range, "byteLength", 1, byteLength);
                    if (offset != nextOffset || rangeBytes > byteLength - offset)
                        throw new InvalidDataException("Read ranges contain a gap, overlap, overflow or noncanonical order.");
                    nextOffset = checked(nextOffset + rangeBytes);
                }
                if (nextOffset != byteLength) throw new InvalidDataException("Read ranges do not cover the complete input.");
                observedInputs.Add(new(kind, relativePath, sha, byteLength, ranges.GetArrayLength()));
            }
            if (observedInputs.Count != expected.Inputs.Count || observedPaths.Count != expectedByPath.Count || !responseObserved)
                throw new InvalidDataException("Observed input inventory omits an externally pinned input or response file.");
            if (totalReadRanges > (long)MaximumInputCount * MaximumReadRangesPerInput)
                throw new InvalidDataException("Total read-range count exceeds its bound.");
            if (matchedEvents < observedInputs.Count)
                throw new InvalidDataException("Matched FileIO event count is below the number of inputs.");

            result = new(Schema, Qualification, Admission, "CandidateOnly", CscConsumption,
                BytesReturnedIdentity, CollectorAuthentication, expected.RunId, expected.ProjectNodeId,
                expected.RunManifestSha256, expected.ProjectCaptureSha256, expected.CscInputsSha256,
                expected.ResponseSha256, receiptSha, receiptBytes.Length, expected.ParentProcessId,
                expected.ParentCreationFileTimeUtc, expected.ParentProcessKey, expected.ChildProcessId,
                expected.ChildCreationFileTimeUtc, expected.ChildProcessKey, matchedEvents, ignoredEvents,
                observedInputs.AsReadOnly(), "StructureAndExternalPinsMatched;HostOutcomeSelfAsserted;ETWDoesNotExposeReturnedBytes;CollectorUnauthenticated");
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException or OverflowException or
            ArgumentException or IOException or NotSupportedException)
        {
            return Refuse(ex.Message, out error);
        }
    }

    private static bool ValidExpected(HardwareBridgeCscFileIoExpectedPinsV2 value)
    {
        if (string.IsNullOrWhiteSpace(value.RunId) || value.RunId.Length > 128 ||
            string.IsNullOrWhiteSpace(value.ProjectNodeId) || value.ProjectNodeId.Length > 1024 || value.ProjectNodeId.Any(char.IsControl) ||
            !IsSha(value.RunManifestSha256) || !IsSha(value.ProjectCaptureSha256) || !IsSha(value.CscInputsSha256) ||
            !IsSha(value.ResponseSha256) || !IsSha(value.ChildImageSha256) || !IsSha(value.ReceiptSha256) ||
            value.ReceiptByteLength is < 2 or > MaximumReceiptBytes ||
            value.ParentProcessId <= 0 || value.ChildProcessId <= 0 || value.ParentProcessId == value.ChildProcessId ||
            value.ParentCreationFileTimeUtc <= 0 || value.ChildCreationFileTimeUtc <= 0 ||
            value.ParentProcessKey == 0 || value.ChildProcessKey == 0 ||
            string.IsNullOrWhiteSpace(value.ChildImagePath) || value.Inputs is null ||
            value.Inputs.Count is < 1 or > MaximumInputCount)
            return false;
        if (value.Inputs.Any(input => input is null)) return false;
        if (value.Inputs.Count(input => input.Kind == "responseFile") != 1) return false;
        try
        {
            long bytes = 0;
            HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
            foreach (HardwareBridgeCscFileIoExpectedInputV2 input in value.Inputs)
            {
                if (input is null || !IsSha(input.Sha256) || input.ByteLength is < 1 or > MaximumInputBytes ||
                    !InputKind(input.Kind) ||
                    !paths.Add(NormalizeRelativePath(input.RelativePath))) return false;
                bytes = checked(bytes + input.ByteLength);
            }
            return bytes <= MaximumTotalInputBytes;
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or InvalidDataException) { return false; }
    }

    private static bool InputKind(string kind) => kind is "responseFile" or "source" or "metadataReference" or
        "analyzer" or "analyzerDependency" or "additionalFile" or "analyzerConfig" or "embeddedFile";

    private static string NormalizeRelativePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumPathCharacters || value.IndexOf('\0') >= 0 ||
            Path.IsPathRooted(value) || value.Contains(':')) throw new InvalidDataException("Input path must be safe and relative.");
        string normalizedSeparators = value.Replace('\\', '/');
        string[] segments = normalizedSeparators.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.Any(char.IsControl)))
            throw new InvalidDataException("Input path has an empty, traversal or control segment.");
        return string.Join('/', segments);
    }

    private static string AbsolutePath(string value, string label)
    {
        if (value.Length is < 1 or > MaximumPathCharacters || value.IndexOf('\0') >= 0 || !Path.IsPathFullyQualified(value))
            throw new InvalidDataException("Invalid absolute " + label + ".");
        string full = Path.GetFullPath(value);
        if (!string.Equals(full, value, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Non-normalized " + label + ".");
        return full;
    }

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (JsonElement value in element.EnumerateArray()) if (HasDuplicateProperties(value)) return true;
        return false;
    }

    private static void CheckObject(JsonElement element, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected an object.");
        HashSet<string> names = new(allowed, StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
            if (!names.Remove(property.Name)) throw new InvalidDataException("Unknown or duplicate property: " + property.Name);
        if (names.Count != 0) throw new InvalidDataException("Required receipt property is missing.");
    }

    private static JsonElement Get(JsonElement parent, string name) => parent.TryGetProperty(name, out JsonElement value)
        ? value : throw new InvalidDataException("Missing property: " + name);
    private static string Text(JsonElement parent, string name, int maximum) =>
        Get(parent, name).ValueKind == JsonValueKind.String && Get(parent, name).GetString() is { Length: > 0 } text &&
        text.Length <= maximum && !text.Any(char.IsControl)
            ? text : throw new InvalidDataException("Invalid text: " + name);
    private static string Hash(JsonElement parent, string name)
    {
        string value = Text(parent, name, 64);
        if (!IsSha(value)) throw new InvalidDataException("Invalid SHA-256: " + name);
        return value;
    }
    private static int Int(JsonElement parent, string name, int min, int max) =>
        Get(parent, name).TryGetInt32(out int value) && value >= min && value <= max
            ? value : throw new InvalidDataException("Invalid integer: " + name);
    private static long Long(JsonElement parent, string name, long min, long max) =>
        Get(parent, name).TryGetInt64(out long value) && value >= min && value <= max
            ? value : throw new InvalidDataException("Invalid integer: " + name);
    private static ulong ULong(JsonElement parent, string name, ulong min, ulong max) =>
        Get(parent, name).TryGetUInt64(out ulong value) && value >= min && value <= max
            ? value : throw new InvalidDataException("Invalid unsigned integer: " + name);
    private static bool Bool(JsonElement parent, string name) => Get(parent, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new InvalidDataException("Invalid Boolean: " + name)
    };
    private static bool Refuse(string message, out string error) { error = message; return false; }
    private static void Match<T>(T actual, T expected, string label) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected)) throw new InvalidDataException("Receipt mismatch: " + label);
    }
    private static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit) && value == value.ToLowerInvariant();
    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

public sealed record HardwareBridgeCscFileIoExpectedInputV2(string Kind, string RelativePath, string Sha256, long ByteLength);

public sealed record HardwareBridgeCscFileIoExpectedPinsV2(
    string RunId, string RunManifestSha256, string ProjectNodeId, string ProjectCaptureSha256,
    string CscInputsSha256, string ResponseSha256, string ChildImagePath, string ChildImageSha256,
    int ParentProcessId, long ParentCreationFileTimeUtc, ulong ParentProcessKey,
    int ChildProcessId, long ChildCreationFileTimeUtc, ulong ChildProcessKey,
    string ReceiptSha256, int ReceiptByteLength, IReadOnlyList<HardwareBridgeCscFileIoExpectedInputV2> Inputs);

public sealed record HardwareBridgeCscFileIoObservedInputV2(
    string Kind, string RelativePath, string Sha256, long ByteLength, int ReadRangeCount);

public sealed record HardwareBridgeCscFileIoObservationResultV2(
    string Schema, string Qualification, string Admission, string Status, string CscConsumption,
    string BytesReturnedIdentity, string CollectorAuthentication, string RunId, string ProjectNodeId,
    string RunManifestSha256, string ProjectCaptureSha256, string CscInputsSha256, string ResponseSha256,
    string ReceiptSha256, int ReceiptByteLength, int ParentProcessId, long ParentCreationFileTimeUtc,
    ulong ParentProcessKey, int ChildProcessId, long ChildCreationFileTimeUtc, ulong ChildProcessKey,
    int MatchedFileEvents, int IgnoredOtherProcessEvents, IReadOnlyList<HardwareBridgeCscFileIoObservedInputV2> Inputs,
    string ScopeDisposition);
