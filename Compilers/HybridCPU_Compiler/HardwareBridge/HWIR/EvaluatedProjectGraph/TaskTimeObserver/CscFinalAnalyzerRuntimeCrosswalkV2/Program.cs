using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

const string PinsSchema = "hardwarebridge.csc-final-analyzer-runtime-crosswalk-pins/v2";
const string ReceiptSchema = "hardwarebridge.csc-final-analyzer-runtime-crosswalk/v1";
const long MaxJsonBytes = 32 * 1024 * 1024;

static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
static string Text(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw new InvalidDataException("Missing string " + property + ".");
static long Int64(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.TryGetInt64(out long number)
        ? number : throw new InvalidDataException("Missing integer " + property + ".");
static JsonElement Obj(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Object
        ? value : throw new InvalidDataException("Missing object " + property + ".");
static JsonElement Arr(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Array
        ? value : throw new InvalidDataException("Missing array " + property + ".");
static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}
static byte[] ReadPinnedBytes(string path, long expectedBytes, string expectedSha, string label, long maxBytes = MaxJsonBytes)
{
    using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (expectedBytes < 1 || expectedBytes > maxBytes || stream.Length != expectedBytes)
        throw new InvalidDataException(label + " length does not match the caller-supplied pin.");
    byte[] bytes = new byte[checked((int)expectedBytes)];
    stream.ReadExactly(bytes);
    if (stream.ReadByte() != -1 || !StringComparer.OrdinalIgnoreCase.Equals(Hash(bytes), expectedSha))
        throw new InvalidDataException(label + " SHA-256 does not match the caller-supplied pin or changed while being read.");
    return bytes;
}
static JsonDocument ReadPinnedJson(string path, long expectedBytes, string expectedSha, string label) =>
    JsonDocument.Parse(ReadPinnedBytes(path, expectedBytes, expectedSha, label));
static string NormalizePath(string path) => Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar))
    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
static bool SamePath(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(NormalizePath(left), NormalizePath(right));
static string ResolveContained(string root, string relative)
{
    if (Path.IsPathRooted(relative)) throw new InvalidDataException("Manifest relative path is rooted.");
    string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    string full = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
    if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Manifest path escapes the run root.");
    return full;
}
static JsonElement VerifyManifestPin(JsonElement manifest, JsonElement pinSet, string manifestKey, string pinKey, string runRoot)
{
    JsonElement manifestEntry = Obj(manifest, manifestKey);
    JsonElement expected = Obj(pinSet, pinKey);
    string relative = Text(manifestEntry, "path");
    Require(StringComparer.OrdinalIgnoreCase.Equals(relative.Replace('/', '\\'), Text(expected, "path").Replace('/', '\\')),
        manifestKey + " path differs from external pin.");
    long bytes = Int64(expected, "bytes");
    string sha = Text(expected, "sha256");
    Require(Int64(manifestEntry, "bytes") == bytes && StringComparer.OrdinalIgnoreCase.Equals(Text(manifestEntry, "sha256"), sha),
        manifestKey + " manifest digest/length differs from external pin.");
    using JsonDocument verified = ReadPinnedJson(ResolveContained(runRoot, relative), bytes, sha, manifestKey);
    return manifestEntry;
}
static JsonElement VerifyManifestRawPin(JsonElement manifest, JsonElement pinSet, string manifestKey, string pinKey, string runRoot)
{
    JsonElement manifestEntry = Obj(manifest, manifestKey);
    JsonElement expected = Obj(pinSet, pinKey);
    string relative = Text(manifestEntry, "path");
    Require(StringComparer.OrdinalIgnoreCase.Equals(relative.Replace('/', '\\'), Text(expected, "path").Replace('/', '\\')),
        manifestKey + " path differs from external pin.");
    long bytes = Int64(expected, "bytes");
    string sha = Text(expected, "sha256");
    Require(Int64(manifestEntry, "bytes") == bytes && StringComparer.OrdinalIgnoreCase.Equals(Text(manifestEntry, "sha256"), sha),
        manifestKey + " manifest digest/length differs from external pin.");
    _ = ReadPinnedBytes(ResolveContained(runRoot, relative), bytes, sha, manifestKey);
    return manifestEntry;
}
static string CscInputSuffix(JsonElement row)
{
    string relative = Text(row, "Path");
    const string prefix = "analyzer/";
    if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Unexpected Csc input analyzer relative path.");
    return relative[prefix.Length..].Replace('/', Path.DirectorySeparatorChar);
}

try
{
    if (args.Length != 3)
        throw new ArgumentException("Usage: CscFinalAnalyzerRuntimeCrosswalkV2 <exact-run-root> <caller-pins.json> <new-output-directory>.");
    string runRoot = Path.GetFullPath(args[0]);
    string pinsPath = Path.GetFullPath(args[1]);
    string outputDirectory = Path.GetFullPath(args[2]);
    if (Directory.Exists(outputDirectory) || File.Exists(outputDirectory))
        throw new IOException("Output path already exists; refusing to overwrite.");

    FileInfo pinsFile = new(pinsPath);
    if (pinsFile.Length is < 1 or > 64 * 1024) throw new InvalidDataException("Caller pin document exceeds its bound.");
    byte[] pinsBytes = File.ReadAllBytes(pinsPath);
    if (pinsBytes.LongLength != pinsFile.Length) throw new InvalidDataException("Caller pin document changed while being read.");
    string pinsSha256 = Hash(pinsBytes);
    using JsonDocument pinsDoc = JsonDocument.Parse(pinsBytes);
    JsonElement pins = pinsDoc.RootElement;
    Require(Text(pins, "schema") == PinsSchema, "Unsupported caller-pin schema.");
    string expectedRunId = Text(pins, "runId");
    string expectedNodeKey = Text(pins, "nodeKey");
    long expectedPid = Int64(pins, "expectedCscChildPid");
    int expectedRootCount = checked((int)Int64(pins, "expectedCscAnalyzerRootCount"));
    int expectedImageCount = checked((int)Int64(pins, "expectedRuntimeImageCount"));
    string expectedToolSha = Text(pins, "expectedCscToolSha256");
    JsonElement inputPins = Obj(pins, "inputs");

    JsonElement runManifestPin = Obj(inputPins, "runManifest");
    using JsonDocument manifestDoc = ReadPinnedJson(ResolveContained(runRoot, Text(runManifestPin, "path")),
        Int64(runManifestPin, "bytes"), Text(runManifestPin, "sha256"), "run manifest");
    JsonElement manifest = manifestDoc.RootElement;
    Require(Text(manifest, "schema") == "circuitweave.8080-captured-run/v7", "Unexpected run-manifest schema.");
    Require(Text(manifest, "runId") == expectedRunId, "Run ID does not match caller expectation.");
    Require(Text(manifest, "sourcePinDisposition") == "UnapprovedCallerSnapshotPinCandidateOnly",
        "Run source-pin disposition changed.");

    JsonElement cscInputsManifestPin = VerifyManifestPin(manifest, inputPins, "cscInputs", "cscInputs", runRoot);
    JsonElement targetManifestPin = VerifyManifestPin(manifest, inputPins, "cscTargetInputCapture", "cscTargetInputCapture", runRoot);
    JsonElement argvManifestPin = VerifyManifestPin(manifest, inputPins, "cscArgv", "cscArgv", runRoot);
    JsonElement commandManifestPin = VerifyManifestRawPin(manifest, inputPins, "cscCommand", "cscCommand", runRoot);
    JsonElement responseManifestPin = VerifyManifestRawPin(manifest, inputPins, "cscLaunchResponse", "cscLaunchResponse", runRoot);
    JsonElement launchManifestPin = VerifyManifestPin(manifest, inputPins, "cscLaunchObservation", "cscLaunchObservation", runRoot);
    JsonElement observationManifestPin = VerifyManifestPin(manifest, inputPins, "cscManagedAssemblyLoadObservation", "runtimeObservation", runRoot);
    JsonElement joinManifestPin = VerifyManifestPin(manifest, inputPins, "cscRuntimeLoadJoin", "runtimeJoin", runRoot);
    JsonElement bundleManifestPin = VerifyManifestPin(manifest, inputPins, "cscRuntimeImageBundle", "runtimeBundleManifest", runRoot);

    using JsonDocument targetDoc = ReadPinnedJson(ResolveContained(runRoot, Text(targetManifestPin, "path")),
        Int64(targetManifestPin, "bytes"), Text(targetManifestPin, "sha256"), "Csc target-input capture");
    using JsonDocument cscDoc = ReadPinnedJson(ResolveContained(runRoot, Text(cscInputsManifestPin, "path")),
        Int64(cscInputsManifestPin, "bytes"), Text(cscInputsManifestPin, "sha256"), "Csc input capture");
    using JsonDocument argvDoc = ReadPinnedJson(ResolveContained(runRoot, Text(argvManifestPin, "path")),
        Int64(argvManifestPin, "bytes"), Text(argvManifestPin, "sha256"), "Csc argv");
    using JsonDocument launchDoc = ReadPinnedJson(ResolveContained(runRoot, Text(launchManifestPin, "path")),
        Int64(launchManifestPin, "bytes"), Text(launchManifestPin, "sha256"), "Csc launch observation");
    using JsonDocument observationDoc = ReadPinnedJson(ResolveContained(runRoot, Text(observationManifestPin, "path")),
        Int64(observationManifestPin, "bytes"), Text(observationManifestPin, "sha256"), "managed assembly-load observation");
    using JsonDocument joinDoc = ReadPinnedJson(ResolveContained(runRoot, Text(joinManifestPin, "path")),
        Int64(joinManifestPin, "bytes"), Text(joinManifestPin, "sha256"), "runtime-load join");
    using JsonDocument bundleDoc = ReadPinnedJson(ResolveContained(runRoot, Text(bundleManifestPin, "path")),
        Int64(bundleManifestPin, "bytes"), Text(bundleManifestPin, "sha256"), "runtime image-bundle manifest");

    JsonElement target = targetDoc.RootElement;
    JsonElement csc = cscDoc.RootElement;
    JsonElement argv = argvDoc.RootElement;
    JsonElement launch = launchDoc.RootElement;
    JsonElement observation = observationDoc.RootElement;
    JsonElement runtimeJoin = joinDoc.RootElement;
    JsonElement bundle = bundleDoc.RootElement;
    Require(Text(target, "runId") == expectedRunId && Text(target, "nodeKey") == expectedNodeKey,
        "Target-input run/node mismatch.");
    Require(Text(target, "qualification") == "DiagnosticOnly" && Text(target, "admission") == "NotAdmitted",
        "Target-input disposition changed.");
    JsonElement rootCrosswalk = Obj(target, "analyzerRootCrosswalk");
    Require(Text(rootCrosswalk, "coverage") == "Complete" && Text(rootCrosswalk, "dependencyClosure") == "NotEstablished" &&
        !rootCrosswalk.GetProperty("sdkClosureComplete").GetBoolean(), "Target-input closure disposition changed.");
    Require(Text(csc, "schema") == "circuitweave.8080-csc-input-capture/v1", "Unexpected Csc-input schema.");
    Require(Text(target, "configuration") == "Release" || !target.TryGetProperty("configuration", out _),
        "Unexpected Csc target configuration.");

    JsonElement invocation = Obj(target, "cscInvocation");
    int analyzerRootCount = checked((int)Int64(invocation, "analyzerRootCount"));
    Require(analyzerRootCount == expectedRootCount && analyzerRootCount == 10, "Csc analyzer-root count differs from caller expectation.");
    Require(Int64(invocation, "pid") == expectedPid && Int64(invocation, "childExitCode") == 0, "Csc PID/exit disposition mismatch.");
    string responseSha = Text(invocation, "responseSha256");
    JsonElement responsePin = Obj(inputPins, "cscLaunchResponse");
    Require(StringComparer.OrdinalIgnoreCase.Equals(responseSha, Text(responsePin, "sha256")),
        "Csc invocation response digest differs from the external response pin.");
    Require(Int64(argvManifestPin, "argumentCount") == Int64(Obj(inputPins, "cscArgv"), "argumentCount"),
        "Csc argv count differs from caller expectation.");
    Require(argv.ValueKind == JsonValueKind.Array && argv.GetArrayLength() == Int64(Obj(inputPins, "cscArgv"), "argumentCount"),
        "Csc argv array/count mismatch.");

    string commandSha = Text(commandManifestPin, "sha256");
    JsonElement launchResponse = Obj(launch, "response");
    Require(StringComparer.OrdinalIgnoreCase.Equals(Text(launchResponse, "sha256"), responseSha) &&
        Int64(launchResponse, "bytes") == Int64(responsePin, "bytes"), "Launch-observation response pin mismatch.");
    Require(Text(launch, "schema") == "circuitweave.8080-csc-launch-observation/v1" &&
        Text(launch, "status") == "PinnedLaunchObserved" && Int64(launch, "childExitCode") == 0,
        "Csc launch observation status changed.");
    Require(StringComparer.OrdinalIgnoreCase.Equals(Text(launch, "targetSha256"), expectedToolSha),
        "Csc tool image digest differs from caller expectation.");
    Require(Text(runtimeJoin, "schema") == "circuitweave.8080-csc-runtime-load-join/v1" &&
        Text(runtimeJoin, "qualification") == "DiagnosticOnly" &&
        Text(runtimeJoin, "status") == "CapturedAnalyzerImagesObservedInPinnedCscChild",
        "Runtime-load join disposition changed.");
    Require(Int64(runtimeJoin, "cscChildPid") == expectedPid &&
        Int64(runtimeJoin, "cscAnalyzerInputCount") == expectedRootCount &&
        Int64(runtimeJoin, "observedAnalyzerInputCount") == expectedRootCount,
        "Runtime-load join PID/count mismatch.");
    Require(StringComparer.OrdinalIgnoreCase.Equals(Text(runtimeJoin, "cscCommandSha256"), commandSha) &&
        StringComparer.OrdinalIgnoreCase.Equals(Text(runtimeJoin, "responseSha256"), responseSha) &&
        StringComparer.OrdinalIgnoreCase.Equals(Text(runtimeJoin, "cscToolSha256"), expectedToolSha),
        "Runtime-load join command/response/tool pins mismatch.");
    Require(Text(runtimeJoin, "observationSha256") == Text(observationManifestPin, "sha256"),
        "Runtime-load join observation digest mismatch.");
    Require(Text(observation, "schema") == "circuitweave.csc-managed-assembly-load-observation/v3" &&
        Text(observation, "qualification") == "DiagnosticOnly" &&
        Int64(observation, "processId") == expectedPid && !observation.GetProperty("truncated").GetBoolean(),
        "Managed assembly-load observation is incomplete or bound to another PID.");
    Require(Text(bundle, "schema") == "circuitweave.8080-csc-runtime-image-bundle/v1" &&
        Text(bundle, "runId") == expectedRunId && Int64(bundle, "processId") == expectedPid,
        "Runtime image-bundle run/PID mismatch.");

    string[] commandArguments = argv.EnumerateArray().Select(value => value.GetString() ??
        throw new InvalidDataException("Csc argv contains a non-string value.")).ToArray();
    Require(commandArguments.Length > 1 && Path.GetFileName(commandArguments[0]).Equals("csc.exe", StringComparison.OrdinalIgnoreCase),
        "Csc argv does not begin with the captured compiler executable.");
    JsonElement roots = Arr(invocation, "analyzerRoots");
    JsonElement cscAnalyzerRows = Arr(csc, "analyzers");
    JsonElement finalTarget = Arr(target, "targets").EnumerateArray().SingleOrDefault(item => Text(item, "name") == "BeforeCoreCompile");
    Require(finalTarget.ValueKind == JsonValueKind.Object, "BeforeCoreCompile target observation is missing.");
    JsonElement finalAnalyzerItems = Arr(finalTarget, "items");
    JsonElement[] targetAnalyzerRows = finalAnalyzerItems.EnumerateArray().Where(item => Text(item, "itemKind") == "Analyzer").ToArray();
    string[] analyzerArguments = commandArguments.Where(argument => argument.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase)).ToArray();
    Require(roots.GetArrayLength() == expectedRootCount && cscAnalyzerRows.GetArrayLength() == expectedRootCount &&
        targetAnalyzerRows.Length == expectedRootCount && analyzerArguments.Length == expectedRootCount,
        "Csc argv/Csc input/final target root counts differ.");
    JsonElement observationAssemblies = Arr(observation, "assemblies");
    JsonElement bundleImages = Arr(bundle, "images");
    Require(observationAssemblies.GetArrayLength() == expectedImageCount && bundleImages.GetArrayLength() == expectedImageCount,
        "Runtime observation/bundle image count differs from caller expectation.");

    string targetImageRoot = Path.Combine(runRoot, "csc-target-input-images");
    string bundleRoot = Path.GetDirectoryName(ResolveContained(runRoot, Text(bundleManifestPin, "path")))!;
    var outputs = new List<object>(expectedRootCount);
    var matchedHashes = new List<string>(expectedRootCount);
    for (int index = 0; index < expectedRootCount; index++)
    {
        JsonElement root = roots[index];
        JsonElement cscRow = cscAnalyzerRows[index];
        JsonElement finalItem = targetAnalyzerRows[index];
        string fullPath = Text(root, "fullPath");
        string sha = Text(root, "sha256");
        long length = Int64(root, "byteLength");
        string cscCaptureRelative = Text(root, "capturedPath");
        string expectedCscCapture = $"inputs/csc-analyzer-root-{index:D4}.bin";
        string expectedTargetCapture = $"inputs/target-02-item-{index:D4}.bin";
        Require(StringComparer.Ordinal.Equals(cscCaptureRelative, expectedCscCapture), "Csc retained-root capture index mismatch.");
        Require(SamePath(fullPath, Text(finalItem, "fullPath")) && SamePath(fullPath, Text(finalItem, "itemIdentity")),
            "Final target Analyzer path/order mismatch at index " + index + ".");
        Require(StringComparer.OrdinalIgnoreCase.Equals(sha, Text(finalItem, "sha256")) &&
            Int64(finalItem, "byteLength") == length && StringComparer.Ordinal.Equals(Text(finalItem, "capturedPath"), expectedTargetCapture),
            "Final target Analyzer digest/length/capture mismatch at index " + index + ".");
        Require(StringComparer.OrdinalIgnoreCase.Equals(sha, Text(cscRow, "Sha256")) && Int64(cscRow, "bytes") == length &&
            NormalizePath(fullPath).EndsWith(CscInputSuffix(cscRow), StringComparison.OrdinalIgnoreCase),
            "Csc input analyzer path/digest/length mismatch at index " + index + ".");
        string argvPath = analyzerArguments[index]["/analyzer:".Length..];
        Require(SamePath(fullPath, argvPath), "Csc argv analyzer root/order mismatch at index " + index + ".");

        string cscRootPath = ResolveContained(targetImageRoot, cscCaptureRelative);
        string targetRootPath = ResolveContained(targetImageRoot, expectedTargetCapture);
        _ = ReadPinnedBytes(cscRootPath, length, sha, "retained Csc analyzer root");
        _ = ReadPinnedBytes(targetRootPath, length, sha, "retained final target Analyzer item");

        JsonElement[] observedMatches = observationAssemblies.EnumerateArray().Where(item => SamePath(Text(item, "location"), fullPath)).ToArray();
        Require(observedMatches.Length == 1, "Expected one exact Assembly.Location observation for root " + index + ".");
        JsonElement loaded = observedMatches[0];
        Require(StringComparer.OrdinalIgnoreCase.Equals(Text(loaded, "fileSha256"), sha) &&
            Int64(loaded, "fileByteLength") == length && Text(loaded, "fileCaptureStatus") == "FileBytesHashed",
            "Assembly.Location root digest/length/status mismatch at index " + index + ".");

        JsonElement[] bundleMatches = bundleImages.EnumerateArray().Where(item => SamePath(Text(item, "observedPath"), fullPath)).ToArray();
        Require(bundleMatches.Length == 1, "Expected one exact runtime bundle image for root " + index + ".");
        JsonElement bundled = bundleMatches[0];
        Require(StringComparer.OrdinalIgnoreCase.Equals(Text(bundled, "sha256"), sha) && Int64(bundled, "byteLength") == length,
            "Runtime bundle root digest/length mismatch at index " + index + ".");
        string bundleRelative = Text(bundled, "relativePath");
        string bundleImagePath = ResolveContained(bundleRoot, bundleRelative);
        _ = ReadPinnedBytes(bundleImagePath, length, sha, "retained runtime bundle analyzer root");
        outputs.Add(new
        {
            index,
            path = fullPath,
            byteLength = length,
            sha256 = sha,
            cscInputMatched = true,
            finalTargetItemMatched = true,
            retainedCscBytesMatched = true,
            retainedFinalTargetBytesMatched = true,
            observedAssemblyLocationMatched = true,
            bundledRuntimeFileMatched = true
        });
        matchedHashes.Add(sha);
    }

    string[] expectedSet = matchedHashes.OrderBy(value => value, StringComparer.Ordinal).ToArray();
    string[] cscSet = Arr(runtimeJoin, "cscAnalyzerInputSha256s").EnumerateArray().Select(value => value.GetString() ?? "")
        .OrderBy(value => value, StringComparer.Ordinal).ToArray();
    string[] observedSet = Arr(runtimeJoin, "observedAnalyzerInputSha256s").EnumerateArray().Select(value => value.GetString() ?? "")
        .OrderBy(value => value, StringComparer.Ordinal).ToArray();
    Require(expectedSet.SequenceEqual(cscSet, StringComparer.OrdinalIgnoreCase) &&
        expectedSet.SequenceEqual(observedSet, StringComparer.OrdinalIgnoreCase), "Runtime join analyzer-root SHA sets differ.");

    // Keep the existing V1 receipt wire contract so the unchanged project-reconciliation reader can consume it.
    // The V2 tool adds caller-pinned argv/response and retained-byte checks but does not expand the receipt's claims.
    var receipt = new
    {
        schema = ReceiptSchema,
        qualification = "DiagnosticOnly",
        admission = "NotAdmitted",
        status = "CompleteForExactCscRootsOnly",
        runId = expectedRunId,
        nodeKey = expectedNodeKey,
        pins = new
        {
            runManifestSha256 = Text(runManifestPin, "sha256"),
            cscInputsSha256 = Text(cscInputsManifestPin, "sha256"),
            targetCaptureSha256 = Text(targetManifestPin, "sha256"),
            runtimeObservationSha256 = Text(observationManifestPin, "sha256"),
            runtimeJoinSha256 = Text(joinManifestPin, "sha256"),
            runtimeBundleManifestSha256 = Text(bundleManifestPin, "sha256")
        },
        counts = new
        {
            cscFinalAnalyzerRoots = expectedRootCount,
            finalTargetAnalyzerItems = targetAnalyzerRows.Length,
            retainedPePairs = expectedRootCount * 2,
            observedLoadLocations = expectedRootCount,
            bundledRuntimeFiles = expectedRootCount
        },
        projectAnalyzerCoverage = "Incomplete",
        dependencyClosure = "NotEstablished",
        sdkClosureComplete = false,
        generatorCallbacks = "NotEstablished",
        acceptedZeroOutput = "NotEstablished",
        limitation = "This is a caller-pinned DiagnosticOnly V2 verification of exact Csc/target/runtime file joins. AssemblyLoad and on-disk Assembly.Location hashes do not attest mapped bytes, prove generator callbacks or accepted zero-output, establish dependency closure, or authenticate observer output.",
        roots = outputs
    };
    byte[] receiptBytes = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    if (Directory.Exists(outputDirectory) || File.Exists(outputDirectory))
        throw new IOException("Output path appeared during verification; refusing to overwrite.");
    Directory.CreateDirectory(outputDirectory);
    string receiptPath = Path.Combine(outputDirectory, "crosswalk-receipt.json");
    using (FileStream stream = new(receiptPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
        stream.Write(receiptBytes);
        stream.Flush(flushToDisk: true);
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        status = "CompleteForExactCscRootsOnly",
        qualification = "DiagnosticOnly",
        admission = "NotAdmitted",
        runId = expectedRunId,
        nodeKey = expectedNodeKey,
        roots = expectedRootCount,
        targetItems = targetAnalyzerRows.Length,
        cscArgvAnalyzerArguments = analyzerArguments.Length,
        expectedPinSetSha256 = pinsSha256,
        receipt = receiptPath,
        bytes = receiptBytes.Length,
        sha256 = Hash(receiptBytes)
    }));
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException or CryptographicException or FormatException or InvalidOperationException)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "Refused", qualification = "DiagnosticOnly", admission = "NotAdmitted", code = "HBANR2001", message = ex.Message }));
    return 2;
}
