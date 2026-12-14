using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

const string PinsSchema = "hardwarebridge.csc-final-analyzer-project-reconciliation-pins/v1";
const string OutputSchema = "hardwarebridge.csc-final-analyzer-project-reconciliation/v1";
const long MaxJsonBytes = 32 * 1024 * 1024;

static JsonDocument ReadPinned(string path, long expectedBytes, string expectedSha, string label)
{
    byte[] bytes = ReadBytes(path, expectedBytes, expectedSha, label);
    return JsonDocument.Parse(bytes);
}

static byte[] ReadBytes(string path, long expectedBytes, string expectedSha, string label)
{
    using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (expectedBytes < 1 || expectedBytes > MaxJsonBytes || stream.Length != expectedBytes)
        throw new InvalidDataException(label + " length does not match the external pin.");
    byte[] bytes = new byte[checked((int)expectedBytes)];
    stream.ReadExactly(bytes);
    if (stream.ReadByte() != -1 || !StringComparer.OrdinalIgnoreCase.Equals(Hash(bytes), expectedSha))
        throw new InvalidDataException(label + " SHA-256 does not match the external pin or changed while being read.");
    return bytes;
}

static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
static string Text(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw new InvalidDataException("Missing string " + property + ".");
static string? OptionalText(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
        ? value.GetString() : null;
static long Integer(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.TryGetInt64(out long number)
        ? number : throw new InvalidDataException("Missing integer " + property + ".");
static JsonElement Object(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Object
        ? value : throw new InvalidDataException("Missing object " + property + ".");
static JsonElement Array(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Array
        ? value : throw new InvalidDataException("Missing array " + property + ".");
static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}
static string NormalizePath(string path) => Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar))
    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
static bool SamePath(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(NormalizePath(left), NormalizePath(right));
static string ResolveContained(string root, string relative)
{
    if (Path.IsPathRooted(relative)) throw new InvalidDataException("Manifest input path must be relative.");
    string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    string full = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
    if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Manifest input path escapes the run root.");
    return full;
}
static JsonElement ManifestFile(JsonElement manifest, JsonElement pins, string manifestKey, string pinsKey, string runRoot)
{
    JsonElement manifestEntry = Object(manifest, manifestKey);
    JsonElement pin = Object(pins, pinsKey);
    string path = Text(manifestEntry, "path");
    Require(SamePath(path, Text(pin, "path")), manifestKey + " path disagrees with external pin.");
    Require(Integer(manifestEntry, "bytes") == Integer(pin, "bytes"), manifestKey + " length disagrees with external pin.");
    Require(StringComparer.OrdinalIgnoreCase.Equals(Text(manifestEntry, "sha256"), Text(pin, "sha256")),
        manifestKey + " digest disagrees with external pin.");
    using JsonDocument verifiedArtifact = ReadPinned(ResolveContained(runRoot, path), Integer(pin, "bytes"), Text(pin, "sha256"), manifestKey);
    return manifestEntry;
}

try
{
    if (args.Length != 4)
        throw new ArgumentException("Usage: CscFinalAnalyzerProjectReconciliationV1 <exact-run-root> <expected-pins.json> <runtime-crosswalk-receipt.json> <new-output-directory>.");
    string runRoot = Path.GetFullPath(args[0]);
    string pinPath = Path.GetFullPath(args[1]);
    string runtimeCrosswalkPath = Path.GetFullPath(args[2]);
    string outputDirectory = Path.GetFullPath(args[3]);
    if (Directory.Exists(outputDirectory) || File.Exists(outputDirectory))
        throw new IOException("Output path already exists; refusing to overwrite.");

    FileInfo pinInfo = new(pinPath);
    if (pinInfo.Length is < 1 or > 64 * 1024) throw new InvalidDataException("External pin document exceeds its bound.");
    byte[] pinBytes = File.ReadAllBytes(pinPath);
    if (pinBytes.LongLength != pinInfo.Length) throw new InvalidDataException("External pin document changed while being read.");
    string pinsSha256 = Hash(pinBytes);
    using JsonDocument pinsDoc = JsonDocument.Parse(pinBytes);
    JsonElement pins = pinsDoc.RootElement;
    Require(Text(pins, "schema") == PinsSchema, "Unsupported external pins schema.");
    string expectedRunId = Text(pins, "runId");
    string expectedNodeKey = Text(pins, "nodeKey");
    JsonElement inputPins = Object(pins, "inputs");
    JsonElement manifestPin = Object(inputPins, "runManifest");
    using JsonDocument manifestDoc = ReadPinned(ResolveContained(runRoot, Text(manifestPin, "path")),
        Integer(manifestPin, "bytes"), Text(manifestPin, "sha256"), "run manifest");
    JsonElement manifest = manifestDoc.RootElement;
    Require(Text(manifest, "schema") == "circuitweave.8080-captured-run/v7", "Unexpected run-manifest schema.");
    Require(Text(manifest, "runId") == expectedRunId, "Run ID does not match external pins.");

    JsonElement projectManifestPin = ManifestFile(manifest, inputPins, "sdkProjectCapture", "sdkProjectCapture", runRoot);
    JsonElement targetManifestPin = ManifestFile(manifest, inputPins, "cscTargetInputCapture", "cscTargetInputCapture", runRoot);
    JsonElement cscManifestPin = ManifestFile(manifest, inputPins, "cscInputs", "cscInputCapture", runRoot);
    string projectPath = ResolveContained(runRoot, Text(projectManifestPin, "path"));
    string targetPath = ResolveContained(runRoot, Text(targetManifestPin, "path"));
    string cscPath = ResolveContained(runRoot, Text(cscManifestPin, "path"));
    using JsonDocument projectDoc = ReadPinned(projectPath, Integer(projectManifestPin, "bytes"), Text(projectManifestPin, "sha256"), "SDK project capture");
    using JsonDocument targetDoc = ReadPinned(targetPath, Integer(targetManifestPin, "bytes"), Text(targetManifestPin, "sha256"), "Csc target-input capture");
    using JsonDocument cscDoc = ReadPinned(cscPath, Integer(cscManifestPin, "bytes"), Text(cscManifestPin, "sha256"), "Csc input capture");
    JsonElement project = projectDoc.RootElement;
    JsonElement target = targetDoc.RootElement;
    JsonElement csc = cscDoc.RootElement;
    Require(Text(project, "schemaVersion") == "circuitweave.csharp-hls-sdk-project-capture/v7", "Unexpected SDK project-capture schema.");
    Require(Text(project, "status") == "CapturedSdkEvaluatedCompileItems", "Unexpected SDK project-capture status.");
    JsonElement snapshot = Object(project, "snapshot");
    Require(Text(snapshot, "coverage") == "ProjectEvaluated", "SDK project-capture coverage changed.");
    Require(Text(target, "runId") == expectedRunId && Text(target, "nodeKey") == expectedNodeKey,
        "Csc target-input capture run/node mismatch.");
    Require(Text(csc, "schema") == "circuitweave.8080-csc-input-capture/v1", "Unexpected Csc input-capture schema.");
    Require(StringComparer.OrdinalIgnoreCase.Equals(Text(csc, "projectSha256"), Text(snapshot, "projectSha256")),
        "SDK project and Csc input captures pin different project bytes.");
    Require(Text(csc, "targetFramework") == Text(snapshot, "targetFramework"), "Target framework mismatch.");
    Require(Text(csc, "configuration") == "Release" && Text(snapshot, "targetFramework") == "net11.0", "Unexpected exact-node configuration.");

    JsonElement generatorInput = Object(snapshot, "generatorInputs");
    JsonElement projectAnalyzers = Array(generatorInput, "analyzers");
    var projectAnalyzerRows = new List<(string Path, string Sha256, int ByteLength)>();
    foreach (JsonElement analyzer in projectAnalyzers.EnumerateArray())
    {
        string path = Text(analyzer, "path");
        string sha = Text(analyzer, "sha256");
        string base64 = Text(analyzer, "base64");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException ex) { throw new InvalidDataException("Project GeneratorInputs analyzer bytes are malformed.", ex); }
        Require(StringComparer.OrdinalIgnoreCase.Equals(Hash(bytes), sha), "Project GeneratorInputs embedded analyzer bytes do not match their SHA-256.");
        projectAnalyzerRows.Add((path, sha, bytes.Length));
    }

    JsonElement invocation = Object(target, "cscInvocation");
    JsonElement roots = Array(invocation, "analyzerRoots");
    JsonElement cscAnalyzers = Array(csc, "analyzers");
    Require(roots.GetArrayLength() == cscAnalyzers.GetArrayLength(), "Csc input capture and final root counts differ.");
    JsonElement targets = Array(target, "targets");
    JsonElement FinalTarget(string name) => targets.EnumerateArray().SingleOrDefault(t => Text(t, "name") == name);
    int PhaseAnalyzerCount(string name)
    {
        JsonElement phase = FinalTarget(name);
        Require(phase.ValueKind == JsonValueKind.Object, "Missing target phase " + name + ".");
        return Array(phase, "items").EnumerateArray().Count(i => Text(i, "itemKind") == "Analyzer");
    }
    JsonElement beforeCoreCompile = FinalTarget("BeforeCoreCompile");
    Require(beforeCoreCompile.ValueKind == JsonValueKind.Object, "Missing BeforeCoreCompile target observation.");
    JsonElement finalItems = Array(beforeCoreCompile, "items");
    var finalAnalyzers = finalItems.EnumerateArray().Where(i => Text(i, "itemKind") == "Analyzer").ToArray();
    JsonElement runtimePin = Object(inputPins, "runtimeCrosswalk");
    using JsonDocument runtimeDoc = ReadPinned(runtimeCrosswalkPath, Integer(runtimePin, "bytes"), Text(runtimePin, "sha256"), "runtime crosswalk receipt");
    JsonElement runtime = runtimeDoc.RootElement;
    Require(Text(runtime, "schema") == "hardwarebridge.csc-final-analyzer-runtime-crosswalk/v1", "Unexpected runtime crosswalk schema.");
    Require(Text(runtime, "runId") == expectedRunId && Text(runtime, "nodeKey") == expectedNodeKey, "Runtime crosswalk run/node mismatch.");
    Require(Text(runtime, "status") == "CompleteForExactCscRootsOnly" && Text(runtime, "projectAnalyzerCoverage") == "Incomplete",
        "Runtime crosswalk disposition changed.");
    Require(!runtime.GetProperty("sdkClosureComplete").GetBoolean(), "SDK closure was unexpectedly promoted.");
    JsonElement runtimeRoots = Array(runtime, "roots");
    Require(roots.GetArrayLength() == 10 && finalAnalyzers.Length == 10 && runtimeRoots.GetArrayLength() == 10,
        "The pinned exact run no longer has ten final Csc roots, target analyzer items and runtime roots.");

    var phaseAnalyzerRows = new Dictionary<string, JsonElement[]>(StringComparer.Ordinal);
    var phaseReports = new List<object>();
    foreach (JsonElement phase in targets.EnumerateArray())
    {
        string phaseName = Text(phase, "name");
        JsonElement[] analyzers = Array(phase, "items").EnumerateArray()
            .Where(item => Text(item, "itemKind") == "Analyzer").ToArray();
        phaseAnalyzerRows.Add(phaseName, analyzers);
        int finalRootMatches = roots.EnumerateArray().Count(root => analyzers.Any(item =>
            SamePath(Text(root, "fullPath"), Text(item, "fullPath")) &&
            StringComparer.OrdinalIgnoreCase.Equals(Text(root, "sha256"), Text(item, "sha256"))));
        phaseReports.Add(new
        {
            targetName = phaseName,
            result = Text(phase, "result"),
            analyzerItemCount = analyzers.Length,
            matchingFinalCscRootCount = finalRootMatches,
            analyzerItems = analyzers.Select(item => new
            {
                fullPath = Text(item, "fullPath"),
                byteLength = Integer(item, "byteLength"),
                sha256 = Text(item, "sha256"),
                nuGetPackageId = OptionalText(item, "nuGetPackageId"),
                nuGetPackageVersion = OptionalText(item, "nuGetPackageVersion")
            }).ToArray()
        });
    }

    var rows = new List<object>(10);
    int projectMatchedRoots = 0;
    for (int index = 0; index < 10; index++)
    {
        JsonElement root = roots[index];
        JsonElement cscRow = cscAnalyzers[index];
        JsonElement finalItem = finalAnalyzers[index];
        JsonElement runtimeRow = runtimeRoots[index];
        string path = Text(root, "fullPath");
        string sha = Text(root, "sha256");
        long length = Integer(root, "byteLength");
        Require(SamePath(path, Text(finalItem, "fullPath")) && SamePath(path, Text(finalItem, "itemIdentity")),
            "Final target Analyzer path/order mismatch at index " + index + ".");
        Require(StringComparer.OrdinalIgnoreCase.Equals(sha, Text(finalItem, "sha256")), "Final target Analyzer digest mismatch at index " + index + ".");
        string cscRelativePath = Text(cscRow, "Path").Replace("analyzer/", "", StringComparison.OrdinalIgnoreCase).Replace('/', '\\');
        Require(NormalizePath(path).EndsWith(cscRelativePath, StringComparison.OrdinalIgnoreCase),
            "Csc input analyzer relative path mismatch at index " + index + ".");
        Require(StringComparer.OrdinalIgnoreCase.Equals(sha, Text(cscRow, "Sha256")) && length == Integer(cscRow, "bytes"),
            "Csc input analyzer digest/length mismatch at index " + index + ".");
        Require(SamePath(path, Text(runtimeRow, "path")) && StringComparer.OrdinalIgnoreCase.Equals(sha, Text(runtimeRow, "sha256")),
            "Runtime crosswalk root identity/order mismatch at index " + index + ".");
        var matches = projectAnalyzerRows.Where(row => StringComparer.OrdinalIgnoreCase.Equals(row.Sha256, sha) && row.ByteLength == length).ToArray();
        Require(matches.Length <= 1, "Project GeneratorInputs contain a duplicate digest/length match.");
        if (matches.Length == 1) projectMatchedRoots++;
        string[] observedPhases = phaseAnalyzerRows
            .Where(phase => phase.Value.Any(item => SamePath(path, Text(item, "fullPath")) &&
                StringComparer.OrdinalIgnoreCase.Equals(sha, Text(item, "sha256"))))
            .Select(phase => phase.Key).ToArray();
        rows.Add(new
        {
            index,
            cscRootPath = path,
            byteLength = length,
            sha256 = sha,
            projectGeneratorInputMatch = matches.Length == 1,
            projectGeneratorInputPath = matches.Length == 1 ? matches[0].Path : null,
            observedTargetPhases = observedPhases,
            finalBeforeCoreCompileItemMatch = true,
            exactRuntimeCrosswalkRootMatch = true
        });
    }
    Require(projectAnalyzerRows.Count == 2 && projectMatchedRoots == 2, "Pinned project-vs-Csc root relationship changed.");
    int lockFileCount = PhaseAnalyzerCount("ResolveLockFileAnalyzers");
    int targetingPackCount = PhaseAnalyzerCount("ResolveTargetingPackAssets");
    int finalCount = PhaseAnalyzerCount("BeforeCoreCompile");
    Require(lockFileCount == 3 && targetingPackCount == 11 && finalCount == 10,
        "Observed analyzer phase counts changed; refusing to reuse this reconciliation.");

    var receipt = new
    {
        schema = OutputSchema,
        qualification = "DiagnosticOnly",
        admission = "NotAdmitted",
        status = "ProjectGeneratorInputsDoNotCoverFinalCscAnalyzerRoots",
        runId = expectedRunId,
        nodeKey = expectedNodeKey,
        pins = new
        {
            expectedPinSetSha256 = pinsSha256,
            runManifestSha256 = Text(manifestPin, "sha256"),
            sdkProjectCaptureSha256 = Text(projectManifestPin, "sha256"),
            cscTargetInputCaptureSha256 = Text(targetManifestPin, "sha256"),
            cscInputCaptureSha256 = Text(cscManifestPin, "sha256"),
            runtimeCrosswalkSha256 = Text(runtimePin, "sha256")
        },
        projectEvaluation = new
        {
            coverage = Text(snapshot, "coverage"),
            compileItemMode = Text(snapshot, "compileItemMode"),
            sourceCount = Array(snapshot, "sources").GetArrayLength(),
            metadataReferenceCount = Array(snapshot, "metadataReferences").GetArrayLength(),
            generatorInputRecordCount = 1,
            generatorInputAnalyzerCount = projectAnalyzerRows.Count,
            generatorInputAnalyzerHashesVerified = true
        },
        sameInvocationTargetPhaseAnalyzerCounts = new
        {
            resolveLockFileAnalyzers = lockFileCount,
            resolveTargetingPackAssets = targetingPackCount,
            beforeCoreCompile = finalCount
        },
        sameInvocationTargetPhases = phaseReports,
        counts = new
        {
            projectGeneratorInputAnalyzerRoots = projectAnalyzerRows.Count,
            exactCscFinalAnalyzerRoots = roots.GetArrayLength(),
            matchingProjectGeneratorInputRoots = projectMatchedRoots,
            finalCscRootsMissingFromProjectGeneratorInputs = roots.GetArrayLength() - projectMatchedRoots
        },
        explanation = "The ProjectEvaluated SDK capture's GeneratorInputs field contains only the two SDK Microsoft.CodeAnalysis NetAnalyzers. The same-run target observation resolves three Analyzer items at ResolveLockFileAnalyzers, eleven at ResolveTargetingPackAssets, and ten at BeforeCoreCompile. All ten final roots match BeforeCoreCompile; eight are absent from GeneratorInputs. The earlier LockFile phase includes a NuGet Logging Generator row that is not the final row; the targeting-pack phase contains both Logging rows, and BeforeCoreCompile retains the reference-pack row. Thus GeneratorInputs is a narrower project-capture view than the final Csc Analyzer inventory, and target evaluation is needed to reconcile it. This evidence does not establish analyzer execution, generated outputs, callback completeness, dependency closure, or accepted zero-output.",
        dependencyClosure = "NotEstablished",
        sdkClosureComplete = false,
        generatorCallbacks = "NotEstablished",
        acceptedZeroOutput = "NotEstablished",
        projectAnalyzerCoverage = "Incomplete",
        rootRows = rows
    };

    byte[] outputBytes = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    string receiptPath = Path.Combine(outputDirectory, "project-analyzer-reconciliation.json");
    if (Directory.Exists(outputDirectory) || File.Exists(outputDirectory))
        throw new IOException("Output path appeared during verification; refusing to overwrite.");
    Directory.CreateDirectory(outputDirectory);
    using (FileStream stream = new(receiptPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
        stream.Write(outputBytes);
        stream.Flush(flushToDisk: true);
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        status = "DiagnosticOnly",
        projectGeneratorInputRoots = projectAnalyzerRows.Count,
        finalCscAnalyzerRoots = roots.GetArrayLength(),
        matched = projectMatchedRoots,
        missingFromProjectGeneratorInputs = roots.GetArrayLength() - projectMatchedRoots,
        output = receiptPath,
        bytes = outputBytes.Length,
        sha256 = Hash(outputBytes)
    }));
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException or CryptographicException or FormatException or InvalidOperationException)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "Refused", qualification = "DiagnosticOnly", admission = "NotAdmitted", code = "HBANR1001", message = ex.Message }));
    return 2;
}
