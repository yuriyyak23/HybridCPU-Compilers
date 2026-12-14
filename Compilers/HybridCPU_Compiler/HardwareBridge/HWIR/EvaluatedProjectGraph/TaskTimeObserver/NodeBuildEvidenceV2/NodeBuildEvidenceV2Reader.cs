using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HybridCPU.HardwareBridge.NodeBuildEvidenceV2;

/// <summary>Externally pinned root artifacts for a diagnostic same-invocation node observation.</summary>
public sealed record CSharpHlsNodeBuildEvidenceV2Pins(
    string RunId,
    string NodeKey,
    CSharpHlsNodeBuildEvidenceV2ArtifactPin RunManifest,
    CSharpHlsNodeBuildEvidenceV2ArtifactPin Project,
    CSharpHlsNodeBuildEvidenceV2ArtifactPin ProjectAssets,
    CSharpHlsNodeBuildEvidenceV2ArtifactPin TargetInputCapture,
    CSharpHlsNodeBuildEvidenceV2ArtifactPin CscInputCapture,
    CSharpHlsNodeBuildEvidenceV2ArtifactPin AnalyzerCrosswalk);

public sealed record CSharpHlsNodeBuildEvidenceV2ArtifactPin(string Sha256, int ByteLength);

/// <summary>Diagnostic-only response/input correspondence; does not attest that Csc consumed the listed bytes.</summary>
public sealed record CSharpHlsNodeBuildEvidenceV2Result(
    string Schema,
    string Qualification,
    string Admission,
    string RunId,
    string NodeKey,
    string RunManifestSha256,
    string ProjectSha256,
    string ProjectAssetsSha256,
    string TargetInputCaptureSha256,
    string CscInputCaptureSha256,
    string AnalyzerCrosswalkSha256,
    string ResponseSha256,
    string ArgvSha256,
    string ExpandedArgvSha256,
    int CompileCount,
    int ReferenceCount,
    int AnalyzerCount,
    int AnalyzerConfigCount,
    int AdditionalFileCount,
    int PackageAssetCount,
    int PhaseCount,
    string Correlation,
    string Limitations);

/// <summary>
/// Strict reader for the additive node-build-evidence/v2 diagnostic contract.
/// This reader correlates the pinned response arguments to listed input rows and verifies staged bytes,
/// but it never admits evidence or claims that the compiler consumed the files.
/// </summary>
public static class CSharpHlsNodeBuildEvidenceV2Reader
{
    public const string Contract = "circuitweave.csharp-hls-node-build-evidence/v2";
    public const string ResponseParser = "Microsoft.CodeAnalysis.CSharp/5.12.0";
    private const int MaxDocumentBytes = 16 * 1024 * 1024;
    private const int MaxArtifactBytes = 64 * 1024 * 1024;
    private const int MaxRows = 100_000;
    private const int MaxArgs = 20_000;
    private static readonly string[] RequiredPhases = ["ProjectEvaluated", "ResolveLockFileAnalyzers", "ResolveTargetingPackAssets", "BeforeCoreCompile", "CscInvocation"];

    public static bool TryRead(
        ReadOnlyMemory<byte> observationBytes,
        ReadOnlyMemory<byte> runManifestBytes,
        ReadOnlyMemory<byte> projectBytes,
        ReadOnlyMemory<byte> projectAssetsBytes,
        ReadOnlyMemory<byte> targetInputCaptureBytes,
        ReadOnlyMemory<byte> cscInputCaptureBytes,
        ReadOnlyMemory<byte> analyzerCrosswalkBytes,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> retainedArtifactBytes,
        CSharpHlsNodeBuildEvidenceV2Pins pins,
        out CSharpHlsNodeBuildEvidenceV2Result? result,
        out string error)
    {
        result = null;
        try
        {
            if (observationBytes.Length is < 2 or > MaxDocumentBytes) throw new InvalidDataException("Invalid bounded observation size.");
            if (pins is null || retainedArtifactBytes is null) throw new InvalidDataException("Missing expected pins or retained bytes.");
            CheckPin(runManifestBytes.Span, pins.RunManifest, "run manifest");
            CheckPin(projectBytes.Span, pins.Project, "project");
            CheckPin(projectAssetsBytes.Span, pins.ProjectAssets, "project assets");
            CheckPin(targetInputCaptureBytes.Span, pins.TargetInputCapture, "target input capture");
            CheckPin(cscInputCaptureBytes.Span, pins.CscInputCapture, "Csc input capture");
            CheckPin(analyzerCrosswalkBytes.Span, pins.AnalyzerCrosswalk, "analyzer crosswalk");

            using JsonDocument document = JsonDocument.Parse(observationBytes, new JsonDocumentOptions { MaxDepth = 48, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            JsonElement root = document.RootElement;
            CheckNoDuplicateProperties(root);
            Object(root, "schema", "qualification", "admission", "runId", "nodeKey", "captureBoundary", "responseParser", "runManifest", "project", "projectAssets", "targetInputCapture", "cscInputCapture", "analyzerCrosswalk", "phases", "finalCompilerInputs", "retainedArtifacts", "cscInvocation");
            Match(Text(root, "schema", 128), Contract, "schema");
            Match(Text(root, "qualification", 32), "DiagnosticOnly", "qualification");
            Match(Text(root, "admission", 32), "NotAdmitted", "admission");
            Match(Text(root, "runId", 128), pins.RunId, "runId");
            Match(Text(root, "nodeKey", 256), pins.NodeKey, "nodeKey");
            Match(Text(root, "captureBoundary", 64), "same-build-invocation", "captureBoundary");
            Match(Text(root, "responseParser", 128), ResponseParser, "response parser");
            CheckPinObject(root.GetProperty("runManifest"), pins.RunManifest, "run manifest");
            CheckPinObject(root.GetProperty("project"), pins.Project, "project");
            CheckPinObject(root.GetProperty("projectAssets"), pins.ProjectAssets, "project assets");
            CheckPinObject(root.GetProperty("targetInputCapture"), pins.TargetInputCapture, "target input capture");
            CheckPinObject(root.GetProperty("cscInputCapture"), pins.CscInputCapture, "Csc input capture");
            CheckPinObject(root.GetProperty("analyzerCrosswalk"), pins.AnalyzerCrosswalk, "analyzer crosswalk");

            int phaseCount = CheckPhases(root.GetProperty("phases"), out int lastPhaseSequence);
            JsonElement invocation = root.GetProperty("cscInvocation");
            Object(invocation, "nodeKey", "startSequence", "processId", "childCreationFileTimeUtcTicks", "exitCode", "compilerSha256", "workingDirectory", "argvArtifact", "expandedArgvArtifact", "responseArtifact");
            Match(Text(invocation, "nodeKey", 256), pins.NodeKey, "Csc nodeKey");
            int startSequence = Integer(invocation, "startSequence", 1, int.MaxValue);
            if (startSequence <= lastPhaseSequence) throw new InvalidDataException("Csc invocation did not follow all build phases.");
            _ = Integer(invocation, "processId", 1, int.MaxValue);
            _ = LongInteger(invocation, "childCreationFileTimeUtcTicks", 1, long.MaxValue);
            Match(Integer(invocation, "exitCode", 0, 0), 0, "Csc exitCode");
            if (!IsSha(Text(invocation, "compilerSha256", 64))) throw new InvalidDataException("Invalid compiler image digest.");
            string workingDirectory = AbsoluteWindowsPath(Text(invocation, "workingDirectory", 4096), "workingDirectory");

            Dictionary<string, CSharpHlsNodeBuildEvidenceV2ArtifactPin> artifactPins = ReadRetainedArtifactPins(root.GetProperty("retainedArtifacts"));
            if (retainedArtifactBytes.Count != artifactPins.Count) throw new InvalidDataException("Retained artifact byte set has missing or extra entries.");
            foreach ((string stagedPath, CSharpHlsNodeBuildEvidenceV2ArtifactPin artifactPin) in artifactPins)
            {
                if (!retainedArtifactBytes.TryGetValue(stagedPath, out ReadOnlyMemory<byte> bytes)) throw new InvalidDataException("Missing staged artifact bytes: " + stagedPath + ".");
                CheckPin(bytes.Span, artifactPin, "staged artifact " + stagedPath);
            }
            foreach (string stagedPath in retainedArtifactBytes.Keys)
                if (!artifactPins.ContainsKey(stagedPath)) throw new InvalidDataException("Unexpected staged artifact bytes: " + stagedPath + ".");

            var usedArtifacts = new HashSet<string>(StringComparer.Ordinal);
            ArtifactReference argvRef = ReadArtifactReference(invocation.GetProperty("argvArtifact"), artifactPins, retainedArtifactBytes, usedArtifacts, "argv artifact");
            ArtifactReference expandedArgvRef = ReadArtifactReference(invocation.GetProperty("expandedArgvArtifact"), artifactPins, retainedArtifactBytes, usedArtifacts, "expanded argv artifact");
            ArtifactReference responseRef = ReadResponseArtifact(invocation.GetProperty("responseArtifact"), artifactPins, retainedArtifactBytes, usedArtifacts);
            byte[] argvBytes = retainedArtifactBytes[argvRef.StagedPath].ToArray();
            byte[] expandedArgvBytes = retainedArtifactBytes[expandedArgvRef.StagedPath].ToArray();
            byte[] responseBytes = retainedArtifactBytes[responseRef.StagedPath].ToArray();
            string[] directArgs = ParseArgvJson(argvBytes);
            if (directArgs.Length != 2 || !string.Equals(directArgs[0], "/noconfig", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(directArgs[1], "@" + responseRef.CompilerPath, StringComparison.Ordinal))
                throw new InvalidDataException("Direct Csc arguments must contain only /noconfig and the exact pinned response path.");

            string responseText;
            try { responseText = new UTF8Encoding(false, true).GetString(responseBytes); }
            catch (DecoderFallbackException) { throw new InvalidDataException("Csc response is not valid UTF-8."); }
            if (responseText.StartsWith('\ufeff')) responseText = responseText[1..];
            string[] expandedArgs = CommandLineParser.SplitCommandLineIntoArguments(responseText, removeHashComments: true).ToArray();
            if (expandedArgs.Length is < 1 or > MaxArgs || expandedArgs.Any(x => x.Length is 0 or > 32_768 || x[0] == '@'))
                throw new InvalidDataException("Invalid or nested Csc response arguments.");
            string[] expandedArgv = ParseExpandedArgvJson(expandedArgvBytes);
            if (expandedArgv.Length != expandedArgs.Length + 2 || !Path.IsPathFullyQualified(expandedArgv[0]) ||
                !string.Equals(expandedArgv[1], "/noconfig", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Expanded Csc argv shape does not match the pinned response bytes.");
            for (int argumentIndex = 0; argumentIndex < expandedArgs.Length; argumentIndex++)
                if (!string.Equals(NormalizeResponseArgument(expandedArgs[argumentIndex]), expandedArgv[argumentIndex + 2], StringComparison.Ordinal))
                    throw new InvalidDataException("Expanded Csc argv differs from the pinned response at argument index " + argumentIndex + ".");
            CheckCscCaptureArgumentPin(cscInputCaptureBytes.Span, expandedArgvRef.Sha256);
            CSharpCommandLineArguments parsed = CSharpCommandLineParser.Default.Parse(expandedArgs, workingDirectory, null, null);
            if (parsed.Errors.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                throw new InvalidDataException("Roslyn rejected the Csc response arguments.");
            if (parsed.EmbeddedFiles.Length != 0 || parsed.ManifestResources.Length != 0)
                throw new InvalidDataException("Embedded or resource compiler operands are not in node-build-evidence/v2 scope.");

            JsonElement inputs = root.GetProperty("finalCompilerInputs");
            Object(inputs, "compile", "defines", "references", "analyzers", "analyzerConfigs", "additionalFiles", "packageAssets", "globals", "compilerOptions");
            int compileCount = ReadRows(inputs, "compile", parsed.SourceFiles.Select(file => ResolveCompilerPath(file.Path, workingDirectory)), artifactPins, usedArtifacts);
            int referenceCount = ReadRows(inputs, "references", parsed.MetadataReferences.Select(reference => ResolveCompilerPath(reference.Reference, workingDirectory)), artifactPins, usedArtifacts);
            int analyzerCount = ReadRows(inputs, "analyzers", parsed.AnalyzerReferences.Select(analyzer => ResolveCompilerPath(analyzer.FilePath, workingDirectory)), artifactPins, usedArtifacts);
            int analyzerConfigCount = ReadRows(inputs, "analyzerConfigs", parsed.AnalyzerConfigPaths.Select(path => ResolveCompilerPath(path, workingDirectory)), artifactPins, usedArtifacts);
            int additionalFileCount = ReadRows(inputs, "additionalFiles", parsed.AdditionalFiles.Select(file => ResolveCompilerPath(file.Path, workingDirectory)), artifactPins, usedArtifacts);
            int packageAssetCount = ReadRows(inputs, "packageAssets", null, artifactPins, usedArtifacts);
            int defineCount = ReadStrings(inputs, "defines", parsed.ParseOptions.PreprocessorSymbolNames);
            CheckCscCaptureRows(cscInputCaptureBytes.Span, "sourceInputs", inputs.GetProperty("compile"));
            CheckCscCaptureRows(cscInputCaptureBytes.Span, "metadataReferences", inputs.GetProperty("references"));
            CheckCscCaptureRows(cscInputCaptureBytes.Span, "analyzers", inputs.GetProperty("analyzers"));
            CheckCscCaptureDefines(cscInputCaptureBytes.Span, inputs.GetProperty("defines"));
            _ = ReadMap(inputs, "globals");
            _ = ReadMap(inputs, "compilerOptions");
            if (usedArtifacts.Count != artifactPins.Count) throw new InvalidDataException("Retained artifact set contains unused or unreferenced bytes.");

            result = new(Contract, "DiagnosticOnly", "NotAdmitted", pins.RunId, pins.NodeKey,
                pins.RunManifest.Sha256, pins.Project.Sha256, pins.ProjectAssets.Sha256,
                pins.TargetInputCapture.Sha256, pins.CscInputCapture.Sha256, pins.AnalyzerCrosswalk.Sha256,
                responseRef.Sha256, argvRef.Sha256, expandedArgvRef.Sha256, compileCount, referenceCount, analyzerCount,
                analyzerConfigCount, additionalFileCount, packageAssetCount, phaseCount,
                "PinnedResponseParsed;OrderedInputPathsMatched;RetainedBytesVerified",
                "DiagnosticOnly/NotAdmitted;CscConsumptionNotEstablished;AnalyzerRuntimeDependencyClosureNotEvaluated;GeneratedOutputCallbacksAndAcceptedZeroOutputNotEstablished;TargetInputAndAnalyzerCrosswalkRowsNotReconciled;PackageAssetsGlobalsAndCompilerOptionsNotCorrelatedToCscArguments;AdditionalFilesAreResponseMatchedButNotRepresentedInCscInputCapture;NoProvenanceCompletenessOrSourceToRtlClaim.");
            error = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException or OverflowException or DecoderFallbackException)
        {
            error = exception.Message;
            return false;
        }
    }

    private static int CheckPhases(JsonElement phases, out int lastSequence)
    {
        if (phases.ValueKind != JsonValueKind.Array || phases.GetArrayLength() != RequiredPhases.Length) throw new InvalidDataException("Missing or extra build phases.");
        int previous = 0;
        string? resolverName = null;
        int index = 0;
        foreach (JsonElement phase in phases.EnumerateArray())
        {
            Object(phase, "name", "sequence", "status", "outputsComplete");
            string name = Text(phase, "name", 64);
            if (!RequiredPhases.Contains(name, StringComparer.Ordinal)) throw new InvalidDataException("Unknown build phase.");
            if (index == 1) resolverName = name;
            string expected = index switch { 0 => RequiredPhases[0], 1 or 2 => "resolver", 3 => RequiredPhases[3], _ => RequiredPhases[4] };
            if (expected != "resolver" && name != expected) throw new InvalidDataException("Build phases are missing or out of order.");
            if (index == 2 && (name == resolverName || name is not ("ResolveLockFileAnalyzers" or "ResolveTargetingPackAssets"))) throw new InvalidDataException("Resolver phases are duplicated or out of order.");
            int sequence = Integer(phase, "sequence", 1, int.MaxValue);
            if (sequence <= previous) throw new InvalidDataException("Build phase sequence is not strictly increasing.");
            previous = sequence;
            Match(Text(phase, "status", 16), "Success", "phase status");
            if (!Bool(phase, "outputsComplete")) throw new InvalidDataException("Build phase outputs are incomplete.");
            index++;
        }
        lastSequence = previous;
        return index;
    }

    private static Dictionary<string, CSharpHlsNodeBuildEvidenceV2ArtifactPin> ReadRetainedArtifactPins(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() is < 3 or > MaxRows) throw new InvalidDataException("Invalid retained artifact list.");
        var pins = new Dictionary<string, CSharpHlsNodeBuildEvidenceV2ArtifactPin>(StringComparer.Ordinal);
        foreach (JsonElement row in element.EnumerateArray())
        {
            Object(row, "stagedPath", "sha256", "byteLength");
            string stagedPath = SafeRelativePath(Text(row, "stagedPath", 4096));
            var pin = new CSharpHlsNodeBuildEvidenceV2ArtifactPin(Text(row, "sha256", 64), Integer(row, "byteLength", 1, MaxArtifactBytes));
            if (!IsSha(pin.Sha256) || !pins.TryAdd(stagedPath, pin)) throw new InvalidDataException("Invalid or duplicate retained artifact row.");
        }
        return pins;
    }

    private static int ReadRows(JsonElement parent, string name, IEnumerable<string>? expectedPaths,
        IReadOnlyDictionary<string, CSharpHlsNodeBuildEvidenceV2ArtifactPin> artifactPins, HashSet<string> usedArtifacts)
    {
        JsonElement rows = Get(parent, name);
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaxRows) throw new InvalidDataException("Invalid bounded rows: " + name + ".");
        string[] expected = expectedPaths?.ToArray() ?? [];
        if (expectedPaths is not null && rows.GetArrayLength() != expected.Length) throw new InvalidDataException("Csc response and final compiler input counts differ for " + name + ".");
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var seenStagedPaths = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (JsonElement row in rows.EnumerateArray())
        {
            Object(row, "compilerPath", "stagedPath", "sha256", "byteLength");
            string compilerPath = AbsoluteWindowsPath(Text(row, "compilerPath", 4096), name + " compilerPath");
            string stagedPath = SafeRelativePath(Text(row, "stagedPath", 4096));
            string sha = Text(row, "sha256", 64);
            int length = Integer(row, "byteLength", 1, MaxArtifactBytes);
            if (!IsSha(sha) || !artifactPins.TryGetValue(stagedPath, out CSharpHlsNodeBuildEvidenceV2ArtifactPin? pin) ||
                !string.Equals(pin.Sha256, sha, StringComparison.Ordinal) || pin.ByteLength != length)
                throw new InvalidDataException("Input row does not match retained byte pin: " + stagedPath + ".");
            if (!usedArtifacts.Add(stagedPath)) throw new InvalidDataException("Staged artifact is referenced by multiple input rows.");
            if (!seenPaths.Add(compilerPath) || !seenStagedPaths.Add(stagedPath)) throw new InvalidDataException("Duplicate compiler or staged path in " + name + ".");
            if (expectedPaths is not null && !string.Equals(compilerPath, expected[index], StringComparison.Ordinal)) throw new InvalidDataException("Csc response and final compiler input order/path differ for " + name + ".");
            index++;
        }
        return index;
    }

    private static int ReadStrings(JsonElement parent, string name, IEnumerable<string> expected)
    {
        JsonElement rows = Get(parent, name);
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaxRows) throw new InvalidDataException("Invalid bounded rows: " + name + ".");
        string[] expectedValues = expected.ToArray();
        if (rows.GetArrayLength() != expectedValues.Length) throw new InvalidDataException("Csc response and final compiler values differ for " + name + ".");
        int index = 0;
        foreach (JsonElement row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.String || !string.Equals(row.GetString(), expectedValues[index], StringComparison.Ordinal)) throw new InvalidDataException("Csc response and final compiler value order differs for " + name + ".");
            index++;
        }
        return index;
    }

    private static int ReadMap(JsonElement parent, string name)
    {
        JsonElement map = Get(parent, name);
        if (map.ValueKind != JsonValueKind.Object || map.EnumerateObject().Count() > MaxRows) throw new InvalidDataException("Invalid bounded map: " + name + ".");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        foreach (JsonProperty property in map.EnumerateObject())
        {
            if (!seen.Add(property.Name) || property.Name.Length is 0 or > 4096 || property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number)) throw new InvalidDataException("Invalid map entry: " + name + ".");
            count++;
        }
        return count;
    }

    private static string[] ParseArgvJson(byte[] bytes)
    {
        if (bytes.Length is < 2 or > MaxDocumentBytes) throw new InvalidDataException("Invalid argv artifact size.");
        using JsonDocument argv = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        if (argv.RootElement.ValueKind != JsonValueKind.Array || argv.RootElement.GetArrayLength() is < 2 or > 32) throw new InvalidDataException("Invalid direct Csc argv array.");
        string[] values = argv.RootElement.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new InvalidDataException("Invalid direct Csc argv value.")).ToArray();
        if (values.Any(value => value.Length is 0 or > 32_768)) throw new InvalidDataException("Invalid direct Csc argv length.");
        return values;
    }

    private static string[] ParseExpandedArgvJson(byte[] bytes)
    {
        if (bytes.Length is < 2 or > MaxDocumentBytes) throw new InvalidDataException("Invalid expanded argv artifact size.");
        using JsonDocument argv = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        if (argv.RootElement.ValueKind != JsonValueKind.Array || argv.RootElement.GetArrayLength() is < 3 or > MaxArgs + 2) throw new InvalidDataException("Invalid expanded Csc argv array.");
        string[] values = argv.RootElement.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new InvalidDataException("Invalid expanded Csc argv value.")).ToArray();
        if (values.Any(value => value.Length is 0 or > 32_768)) throw new InvalidDataException("Invalid expanded Csc argv length.");
        return values;
    }

    private static string NormalizeResponseArgument(string argument)
    {
        // Roslyn's response splitter preserves quotes embedded in option operands (for example /reference:"path").
        // The Csc argv passed after response expansion drops those quote delimiters. Escaped literal quotes are
        // outside this diagnostic contract and are refused rather than normalized ambiguously.
        if (argument.Contains("\\\"", StringComparison.Ordinal))
            throw new InvalidDataException("Escaped quotes in Csc response arguments are outside node-build-evidence/v2 scope.");
        return argument.Replace("\"", string.Empty, StringComparison.Ordinal);
    }

    private static void CheckCscCaptureArgumentPin(ReadOnlySpan<byte> captureBytes, string expandedArgvSha256)
    {
        using JsonDocument capture = JsonDocument.Parse(captureBytes.ToArray(), new JsonDocumentOptions { MaxDepth = 48, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        CheckNoDuplicateProperties(capture.RootElement);
        Match(Text(capture.RootElement, "cscArgvSha256", 64), expandedArgvSha256, "Csc-input capture expanded argv SHA-256");
    }

    private static void CheckCscCaptureRows(ReadOnlySpan<byte> captureBytes, string captureProperty, JsonElement finalRows)
    {
        using JsonDocument capture = JsonDocument.Parse(captureBytes.ToArray(), new JsonDocumentOptions { MaxDepth = 48, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        JsonElement capturedRows = Get(capture.RootElement, captureProperty);
        if (capturedRows.ValueKind != JsonValueKind.Array || finalRows.ValueKind != JsonValueKind.Array || capturedRows.GetArrayLength() != finalRows.GetArrayLength())
            throw new InvalidDataException("Csc-input capture and response row counts differ: " + captureProperty + ".");
        for (int index = 0; index < capturedRows.GetArrayLength(); index++)
        {
            JsonElement captured = capturedRows[index];
            JsonElement final = finalRows[index];
            if (captured.ValueKind != JsonValueKind.Object || !captured.TryGetProperty("Sha256", out JsonElement capturedSha) ||
                capturedSha.ValueKind != JsonValueKind.String || !captured.TryGetProperty("bytes", out JsonElement capturedBytes) ||
                capturedBytes.ValueKind != JsonValueKind.Number || !captured.TryGetProperty("Path", out JsonElement capturedPathElement) ||
                capturedPathElement.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Invalid Csc-input capture row: " + captureProperty + ".");
            string digest = capturedSha.GetString()!;
            if (!IsSha(digest) || !capturedBytes.TryGetInt32(out int length)) throw new InvalidDataException("Invalid Csc-input capture row: " + captureProperty + ".");
            Match(Text(final, "sha256", 64), digest, captureProperty + " row SHA-256");
            Match(Integer(final, "byteLength", 1, MaxArtifactBytes), length, captureProperty + " row length");
            string capturedPath = AbsoluteWindowsPath(capturedPathElement.GetString()!, "Csc-input capture " + captureProperty + " path");
            string finalPath = AbsoluteWindowsPath(Text(final, "compilerPath", 4096), "final compiler input " + captureProperty + " path");
            if (!string.Equals(capturedPath, finalPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Csc-input capture and response path differ: " + captureProperty + ".");
        }
    }

    private static void CheckCscCaptureDefines(ReadOnlySpan<byte> captureBytes, JsonElement finalDefines)
    {
        using JsonDocument capture = JsonDocument.Parse(captureBytes.ToArray(), new JsonDocumentOptions { MaxDepth = 48, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        JsonElement capturedDefines = Get(capture.RootElement, "defines");
        if (capturedDefines.ValueKind != JsonValueKind.Array || finalDefines.ValueKind != JsonValueKind.Array || capturedDefines.GetArrayLength() != finalDefines.GetArrayLength())
            throw new InvalidDataException("Csc-input capture and response defines differ.");
        for (int index = 0; index < capturedDefines.GetArrayLength(); index++)
            if (capturedDefines[index].ValueKind != JsonValueKind.String || finalDefines[index].ValueKind != JsonValueKind.String ||
                !string.Equals(capturedDefines[index].GetString(), finalDefines[index].GetString(), StringComparison.Ordinal))
                throw new InvalidDataException("Csc-input capture and response define order differs.");
    }

    private static ArtifactReference ReadArtifactReference(JsonElement element,
        IReadOnlyDictionary<string, CSharpHlsNodeBuildEvidenceV2ArtifactPin> pins,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> bytes, HashSet<string> usedArtifacts, string label)
    {
        Object(element, "stagedPath", "sha256", "byteLength");
        string stagedPath = SafeRelativePath(Text(element, "stagedPath", 4096));
        string sha = Text(element, "sha256", 64);
        int length = Integer(element, "byteLength", 1, MaxArtifactBytes);
        VerifyReference(stagedPath, sha, length, pins, bytes, label);
        if (!usedArtifacts.Add(stagedPath)) throw new InvalidDataException("Artifact is reused by multiple roles.");
        return new(stagedPath, sha, length, null);
    }

    private static ArtifactReference ReadResponseArtifact(JsonElement element,
        IReadOnlyDictionary<string, CSharpHlsNodeBuildEvidenceV2ArtifactPin> pins,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> bytes, HashSet<string> usedArtifacts)
    {
        Object(element, "compilerPath", "stagedPath", "sha256", "byteLength");
        string compilerPath = AbsoluteWindowsPath(Text(element, "compilerPath", 4096), "response compilerPath");
        string stagedPath = SafeRelativePath(Text(element, "stagedPath", 4096));
        string sha = Text(element, "sha256", 64);
        int length = Integer(element, "byteLength", 1, MaxArtifactBytes);
        VerifyReference(stagedPath, sha, length, pins, bytes, "response artifact");
        if (!usedArtifacts.Add(stagedPath)) throw new InvalidDataException("Artifact is reused by multiple roles.");
        return new(stagedPath, sha, length, compilerPath);
    }

    private static void VerifyReference(string stagedPath, string sha, int length,
        IReadOnlyDictionary<string, CSharpHlsNodeBuildEvidenceV2ArtifactPin> pins,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> bytes, string label)
    {
        if (!IsSha(sha) || !pins.TryGetValue(stagedPath, out CSharpHlsNodeBuildEvidenceV2ArtifactPin? pin) ||
            !bytes.TryGetValue(stagedPath, out ReadOnlyMemory<byte> value) || pin.Sha256 != sha || pin.ByteLength != length || value.Length != length || Sha(value.Span) != sha)
            throw new InvalidDataException("Invalid retained reference: " + label + ".");
    }

    private static string ResolveCompilerPath(string path, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("Csc response contains an empty path.");
        string resolved = Path.GetFullPath(Path.IsPathFullyQualified(path) ? path : Path.Combine(workingDirectory, path));
        return AbsoluteWindowsPath(resolved, "parsed compiler path");
    }

    private static string AbsoluteWindowsPath(string path, string label)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidDataException("Node-build v2 path correlation requires Windows path semantics.");
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("Expected absolute Windows path: " + label + ".");
        string full = Path.GetFullPath(path);
        if (!string.Equals(full, path, StringComparison.Ordinal)) throw new InvalidDataException("Noncanonical Windows path spelling: " + label + ".");
        return path;
    }

    private static string SafeRelativePath(string path)
    {
        if (path.Length is 0 or > 4096 || Path.IsPathRooted(path) || path.Contains(':') || path.Contains('\\') || path.Contains('\0')) throw new InvalidDataException("Invalid staged relative path.");
        string[] components = path.Split('/');
        if (components.Any(component => component.Length is 0 or > 255 || component is "." or "..")) throw new InvalidDataException("Invalid staged relative path components.");
        return path;
    }

    private static void CheckPin(ReadOnlySpan<byte> bytes, CSharpHlsNodeBuildEvidenceV2ArtifactPin pin, string label)
    {
        if (pin.ByteLength is < 1 or > MaxArtifactBytes || bytes.Length != pin.ByteLength || !IsSha(pin.Sha256) || Sha(bytes) != pin.Sha256) throw new InvalidDataException("Byte pin mismatch: " + label + ".");
    }
    private static void CheckPinObject(JsonElement element, CSharpHlsNodeBuildEvidenceV2ArtifactPin pin, string label)
    {
        Object(element, "sha256", "byteLength");
        Match(Text(element, "sha256", 64), pin.Sha256, label + " SHA-256");
        Match(Integer(element, "byteLength", 1, MaxArtifactBytes), pin.ByteLength, label + " byte length");
    }
    private static long LongInteger(JsonElement parent, string name, long minimum, long maximum)
    {
        JsonElement value = Get(parent, name);
        if (!value.TryGetInt64(out long parsed) || parsed < minimum || parsed > maximum) throw new InvalidDataException("Invalid integer: " + name + ".");
        return parsed;
    }
    private static int Integer(JsonElement parent, string name, int min, int max)
    {
        JsonElement value = Get(parent, name);
        if (!value.TryGetInt32(out int parsed) || parsed < min || parsed > max) throw new InvalidDataException("Invalid integer: " + name + ".");
        return parsed;
    }
    private static string Text(JsonElement parent, string name, int max)
    {
        JsonElement value = Get(parent, name);
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()) || value.GetString()!.Length > max) throw new InvalidDataException("Invalid text: " + name + ".");
        return value.GetString()!;
    }
    private static bool Bool(JsonElement parent, string name) => Get(parent, name).ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new InvalidDataException("Invalid Boolean: " + name + ".") };
    private static JsonElement Get(JsonElement parent, string name) => parent.TryGetProperty(name, out JsonElement value) ? value : throw new InvalidDataException("Missing property: " + name + ".");
    private static void Object(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected object.");
        var allowed = new HashSet<string>(names, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject()) if (!allowed.Contains(property.Name) || !seen.Add(property.Name)) throw new InvalidDataException("Unknown or duplicate property: " + property.Name + ".");
        if (seen.Count != allowed.Count) throw new InvalidDataException("Missing required object property.");
    }
    private static void CheckNoDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate JSON property: " + property.Name + ".");
                CheckNoDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (JsonElement item in element.EnumerateArray()) CheckNoDuplicateProperties(item);
    }
    private static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit) && value == value.ToLowerInvariant();
    private static void Match<T>(T actual, T expected, string label) where T : notnull { if (!EqualityComparer<T>.Default.Equals(actual, expected)) throw new InvalidDataException("Mismatch: " + label + "."); }
    private sealed record ArtifactReference(string StagedPath, string Sha256, int ByteLength, string? CompilerPath);
}
