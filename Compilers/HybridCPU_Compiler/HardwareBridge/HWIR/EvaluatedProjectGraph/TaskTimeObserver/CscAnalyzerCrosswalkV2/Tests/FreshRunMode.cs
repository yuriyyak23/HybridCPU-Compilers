using System.Security.Cryptography;
using System.Text.Json;

internal static class FreshRunMode
{
    private const string CrosswalkSchema = "circuitweave.csharp-hls-csc-analyzer-crosswalk/v2";
    private const string ReceiptSchema = "circuitweave.csharp-hls-csc-analyzer-crosswalk-v2-diagnostic-receipt/v1";
    private const string V1Schema = "circuitweave.8080-csc-analyzer-crosswalk-observation/v1";

    public static void Validate(string crosswalkPath, string receiptPath, string runDirectory)
    {
        string runRoot = Path.GetFullPath(runDirectory);
        string sidecar = Path.GetFullPath(crosswalkPath);
        string receiptFile = Path.GetFullPath(receiptPath);
        Require(Directory.Exists(runRoot) && File.Exists(sidecar) && File.Exists(receiptFile), "Fresh-run input is absent.");

        byte[] manifestBytes = ReadRunFile(runRoot, "run-manifest.json");
        byte[] projectCaptureBytes = ReadRunFile(runRoot, "sdk-project-capture.json");
        byte[] cscInputsBytes = ReadRunFile(runRoot, "csc-inputs/csc-input-capture.json");
        byte[] argvBytes = ReadRunFile(runRoot, "csc-argv.json");
        byte[] launchBytes = ReadRunFile(runRoot, "csc-launch-observation.json");
        byte[] v1Bytes = ReadRunFile(runRoot, "csc-analyzer-crosswalk-observation.json");
        byte[] crosswalkBytes = File.ReadAllBytes(sidecar);
        byte[] receiptBytes = File.ReadAllBytes(receiptFile);

        using JsonDocument manifestDoc = JsonDocument.Parse(manifestBytes);
        using JsonDocument inputsDoc = JsonDocument.Parse(cscInputsBytes);
        using JsonDocument v1Doc = JsonDocument.Parse(v1Bytes);
        using JsonDocument crosswalkDoc = JsonDocument.Parse(crosswalkBytes);
        using JsonDocument receiptDoc = JsonDocument.Parse(receiptBytes);
        JsonElement manifest = manifestDoc.RootElement;
        JsonElement inputs = inputsDoc.RootElement;
        JsonElement v1 = v1Doc.RootElement;
        JsonElement crosswalk = crosswalkDoc.RootElement;
        JsonElement receipt = receiptDoc.RootElement;

        Require(Text(manifest, "runId").Length > 0, "Run manifest runId is empty.");
        string manifestSha = Sha(manifestBytes);
        string projectSha = Sha(projectCaptureBytes);
        string inputsSha = Sha(cscInputsBytes);
        string argvSha = Sha(argvBytes);
        string launchSha = Sha(launchBytes);
        string v1Sha = Sha(v1Bytes);
        string crosswalkSha = Sha(crosswalkBytes);

        CheckManifestArtifact(manifest, "sdkProjectCapture", "sdk-project-capture.json", projectCaptureBytes);
        CheckManifestArtifact(manifest, "cscInputs", "csc-inputs/csc-input-capture.json", cscInputsBytes);
        CheckManifestArtifact(manifest, "cscArgv", "csc-argv.json", argvBytes);
        CheckManifestArtifact(manifest, "cscLaunchObservation", "csc-launch-observation.json", launchBytes);
        CheckManifestArtifact(manifest, "cscAnalyzerCrosswalk", "csc-analyzer-crosswalk-observation.json", v1Bytes);

        Require(Text(crosswalk, "schema") == CrosswalkSchema && Text(crosswalk, "qualification") == "DiagnosticOnly" &&
            Text(crosswalk, "admission") == "NotAdmitted", "Fresh sidecar schema/qualification/admission changed.");
        Require(Text(receipt, "schema") == ReceiptSchema && Text(receipt, "qualification") == "DiagnosticOnly" &&
            Text(receipt, "admission") == "NotAdmitted", "Diagnostic receipt fixed status changed.");
        Require(Text(receipt, "sourceCrosswalkStatus") == "Refused" &&
            Text(receipt, "cscAnalyzerRowsCoverage") == "Complete" &&
            Text(receipt, "evaluatedProjectAnalyzerCoverage") == "Incomplete" &&
            Text(receipt, "dependencyClosure") == "NotEstablished", "Diagnostic receipt scope/status changed.");

        JsonElement pins = crosswalk.GetProperty("pins");
        Require(Text(pins, "runId") == Text(manifest, "runId") && Text(pins, "runManifestSha256") == manifestSha &&
            Text(pins, "projectCaptureSha256") == projectSha && Text(pins, "cscInputCaptureSha256") == inputsSha &&
            Text(pins, "cscArgvSha256") == argvSha && Text(pins, "launchObservationSha256") == launchSha,
            "Sidecar pins do not match current run bytes.");
        Require(Text(crosswalk, "dependencyClosure") == "NotEstablished" &&
            Text(crosswalk, "cscAnalyzerRowsCoverage") == "Complete" &&
            Text(crosswalk, "evaluatedProjectAnalyzerCoverage") == "Incomplete", "Sidecar completeness/status changed.");

        JsonElement generatedFrom = receipt.GetProperty("generatedFrom");
        CheckReceiptFilePin(generatedFrom.GetProperty("runManifest"), Path.Combine(runRoot, "run-manifest.json"), manifestBytes);
        CheckReceiptFilePin(generatedFrom.GetProperty("projectCapture"), Path.Combine(runRoot, "sdk-project-capture.json"), projectCaptureBytes);
        CheckReceiptFilePin(generatedFrom.GetProperty("cscInputCapture"), Path.Combine(runRoot, "csc-inputs/csc-input-capture.json"), cscInputsBytes);
        CheckReceiptFilePin(generatedFrom.GetProperty("cscArgv"), Path.Combine(runRoot, "csc-argv.json"), argvBytes);
        CheckReceiptFilePin(generatedFrom.GetProperty("launchObservation"), Path.Combine(runRoot, "csc-launch-observation.json"), launchBytes);
        CheckReceiptFilePin(generatedFrom.GetProperty("refusedV1Crosswalk"), Path.Combine(runRoot, "csc-analyzer-crosswalk-observation.json"), v1Bytes);

        JsonElement receiptCrosswalk = receipt.GetProperty("crosswalk");
        string receiptRoot = Path.GetDirectoryName(receiptFile)!;
        string receiptCrosswalkRelative = Text(receiptCrosswalk, "path");
        Require(SafeRelativePath(receiptCrosswalkRelative), "Receipt sidecar path is unsafe.");
        string receiptCrosswalkPath = Path.GetFullPath(Path.Combine(receiptRoot, receiptCrosswalkRelative));
        Require(PathsEqual(receiptCrosswalkPath, sidecar), "Diagnostic receipt points at a different crosswalk sidecar.");
        Require(Number(receiptCrosswalk, "byteLength") == crosswalkBytes.LongLength &&
            Text(receiptCrosswalk, "sha256") == crosswalkSha, "Diagnostic receipt sidecar digest mismatch.");

        Require(Text(v1, "schema") == V1Schema && Text(v1, "runId") == Text(manifest, "runId") &&
            Text(v1, "status") == "Refused" && !Bool(v1, "accepted"), "Original v1 crosswalk fixed status changed.");
        JsonElement v1Inputs = v1.GetProperty("generatorInputs");
        Require(Text(v1Inputs, "AnalyzerCoverage") == "Incomplete" &&
            Text(v1Inputs, "DependencyClosure") == "NotEvaluated" &&
            !Bool(v1Inputs, "Accepted"), "Original v1 role assertion scope changed.");

        JsonElement cscRows = inputs.GetProperty("analyzers");
        JsonElement v1Rows = v1Inputs.GetProperty("Analyzers");
        JsonElement v2Rows = crosswalk.GetProperty("analyzers");
        Require(cscRows.GetArrayLength() == 10 && v1Rows.GetArrayLength() == 10 && v2Rows.GetArrayLength() == 10,
            "Expected exactly ten rows across Csc inputs, v1 roles and v2 sidecar.");
        JsonElement v2RootPins = crosswalk.GetProperty("pins");
        Require(Text(v2RootPins, "projectNodeId") == Text(receipt, "projectNodeId"), "Sidecar project node differs from diagnostic receipt.");
        JsonElement v1Counts = receipt.GetProperty("analyzerRoleCounts");
        Require(Number(v1Counts, "diagnosticAnalyzers") == 2 && Number(v1Counts, "sourceGenerators") == 7 &&
            Number(v1Counts, "generatorSupport") == 1, "Diagnostic receipt role counts changed.");

        int diagnostics = 0, generators = 0, support = 0;
        for (int ordinal = 0; ordinal < cscRows.GetArrayLength(); ordinal++)
        {
            JsonElement csc = cscRows[ordinal];
            JsonElement oldRole = v1Rows[ordinal];
            JsonElement newRole = v2Rows[ordinal];
            string path = Text(csc, "Path");
            long length = Number(csc, "bytes");
            string sha = Text(csc, "Sha256");
            Require(Text(newRole, "path") == path && Number(newRole, "ordinal") == ordinal &&
                Number(newRole, "byteLength") == length && Text(newRole, "sha256") == sha,
                "V2 sidecar Csc row does not match the ordered Csc input capture.");
            Require(Text(oldRole, "CscPath") == path && Number(oldRole, "ByteLength") == length &&
                Text(oldRole, "Sha256") == sha && Text(newRole, "role") == Text(oldRole, "Classification"),
                "V2 role assertion differs from the original refused v1 role assertion.");

            Require(SafeRelativePath(path), "Csc analyzer path is unsafe.");
            string analyzerPath = Path.GetFullPath(Path.Combine(runRoot, "csc-inputs", path.Replace('/', Path.DirectorySeparatorChar)));
            Require(IsWithin(Path.GetFullPath(Path.Combine(runRoot, "csc-inputs")), analyzerPath), "Csc analyzer path escapes the input bundle.");
            FileInfo file = new(analyzerPath);
            Require(file.Exists && file.Length == length && length <= 32L * 1024 * 1024, "Csc analyzer bytes are missing or have a wrong length.");
            byte[] analyzerBytes = File.ReadAllBytes(analyzerPath);
            Require(Sha(analyzerBytes) == sha, "Csc analyzer file SHA-256 differs from the Csc capture row.");

            string role = Text(newRole, "role");
            if (role == "DiagnosticAnalyzer") diagnostics++;
            else if (role == "SourceGenerator") generators++;
            else if (role == "GeneratorSupportDependency") support++;
            else throw new InvalidDataException("Unknown analyzer role.");
        }
        Require(diagnostics == 2 && generators == 7 && support == 1, "Csc/v1/v2 analyzer role counts disagree.");

        string[] requiredUnresolved = [
            "This diagnostic projection carries role assertions from the refused v1 crosswalk; it does not independently classify PE bytes.",
            "Csc row inventory does not prove process consumption or generator callbacks.",
            "Dependency closure and runtime resolution are NotEstablished; no generated output or signed zero-output attestation is present.",
            "No request, host, production writer, or admission path consumes this sidecar."
        ];
        HashSet<string> unresolved = receipt.GetProperty("unresolved").EnumerateArray()
            .Select(element => element.GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal);
        Require(requiredUnresolved.All(unresolved.Contains), "Diagnostic receipt no longer records the required limitations.");
    }

    private static void CheckManifestArtifact(JsonElement manifest, string property, string expectedPath, byte[] bytes)
    {
        JsonElement pin = manifest.GetProperty(property);
        Require(Text(pin, "path") == expectedPath, "Manifest artifact path is invalid: " + property);
        Require(Text(pin, "sha256") == Sha(bytes), "Run manifest artifact digest mismatch: " + property);
        if (property != "cscInputs")
            Require(Number(pin, "bytes") == bytes.LongLength, "Run manifest artifact length mismatch: " + property);
    }

    private static void CheckReceiptFilePin(JsonElement pin, string actualPath, byte[] bytes)
    {
        Require(PathsEqual(Text(pin, "path"), actualPath) && Number(pin, "byteLength") == bytes.LongLength &&
            Text(pin, "sha256") == Sha(bytes), "Diagnostic receipt file pin mismatch.");
    }

    private static byte[] ReadRunFile(string runRoot, string relative)
    {
        Require(SafeRelativePath(relative), "Run artifact path is unsafe.");
        string path = Path.GetFullPath(Path.Combine(runRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        Require(IsWithin(runRoot, path) && File.Exists(path), "Run artifact is missing or escapes run directory: " + relative);
        return File.ReadAllBytes(path);
    }

    private static bool SafeRelativePath(string path) => !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) &&
        !path.Split(['/', '\\']).Any(part => part is "" or "." or "..");

    private static bool IsWithin(string root, string path) => path.StartsWith(
        Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool PathsEqual(string left, string right) => string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Text(JsonElement element, string property) =>
        element.GetProperty(property).GetString() ?? throw new InvalidDataException("Required string property is null: " + property);

    private static long Number(JsonElement element, string property) =>
        element.GetProperty(property).TryGetInt64(out long value) ? value : throw new InvalidDataException("Required integer property is invalid: " + property);

    private static bool Bool(JsonElement element, string property) =>
        element.GetProperty(property).ValueKind is JsonValueKind.True or JsonValueKind.False
            ? element.GetProperty(property).GetBoolean()
            : throw new InvalidDataException("Required Boolean property is invalid: " + property);

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
