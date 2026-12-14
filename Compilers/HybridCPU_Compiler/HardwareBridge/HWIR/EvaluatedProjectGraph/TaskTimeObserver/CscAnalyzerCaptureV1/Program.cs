using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HardwareBridge.CscAnalyzerCaptureV1;

internal static class Program
{
    private const int RefusalExitCode = 2;
    private const int FailureExitCode = 3;
    private const long MaximumManifestBytes = 2 * 1024 * 1024;
    private const long MaximumResponseBytes = 2 * 1024 * 1024;
    private const long MaximumAnalyzerBytes = 64 * 1024 * 1024;
    private const long MaximumTotalAnalyzerBytes = 256 * 1024 * 1024;
    private const int MaximumAnalyzerCount = 256;
    private const int MaximumArgumentCount = 8194;

    public static int Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "capture-retained-v1")
            return RetainedCapture.Run(args[1], args[2], args[3]);
        if (args.Length != 4 || args[0] != "capture")
        {
            Console.Error.WriteLine("Usage: CscAnalyzerCaptureV1 capture|capture-retained-v1 <input-manifest.json> <manifest-sha256> <new-output-directory>");
            return 64;
        }

        string? stagingDirectory = null;
        try
        {
            string manifestPath = Path.GetFullPath(args[1]);
            string expectedManifestSha256 = NormalizeSha256(args[2], "manifest SHA-256");
            string outputDirectory = Path.GetFullPath(args[3]);
            if (Directory.Exists(outputDirectory) || File.Exists(outputDirectory))
                throw new CaptureRefusalException("Output directory must be new.");

            string outputParent = Path.GetDirectoryName(outputDirectory)
                ?? throw new CaptureRefusalException("Output directory must have an existing parent.");
            if (!Directory.Exists(outputParent))
                throw new CaptureRefusalException("Output directory parent must already exist.");
            EnsureNoReparseAncestors(outputParent);

            byte[] manifestBytes = ReadOrdinaryFile(manifestPath, MaximumManifestBytes);
            string manifestSha256 = Hash(manifestBytes);
            if (!manifestSha256.Equals(expectedManifestSha256, StringComparison.Ordinal))
                throw new CaptureRefusalException("Input manifest SHA-256 does not match the caller pin.");

            using JsonDocument manifestDocument = JsonDocument.Parse(manifestBytes,
                new JsonDocumentOptions { MaxDepth = 32, CommentHandling = JsonCommentHandling.Disallow });
            RejectDuplicateProperties(manifestDocument.RootElement);
            CaptureInput input = ParseInputManifest(manifestDocument.RootElement);

            byte[] responseBytes = ReadPinnedFile(input.Response.Path, input.Response.ByteLength,
                input.Response.Sha256, MaximumResponseBytes, "Csc response file");
            byte[] probeLogBytes = ReadPinnedFile(input.ProbeLog.Path, input.ProbeLog.ByteLength,
                input.ProbeLog.Sha256, MaximumManifestBytes, "Csc launch receipt");
            ValidateProbeReceipt(probeLogBytes, input);
            string[] responseAnalyzers = ReadAnalyzerPaths(responseBytes, input.WorkingDirectory);
            if (!responseAnalyzers.SequenceEqual(input.Analyzers.Select(row => row.Path), StringComparer.OrdinalIgnoreCase))
                throw new CaptureRefusalException("Pinned analyzer path list does not exactly match the response-file analyzer switches. " +
                    $"Observed count {responseAnalyzers.Length}, pinned count {input.Analyzers.Count}.");

            stagingDirectory = outputDirectory + ".staging-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(stagingDirectory);
            EnsureNoReparseAncestors(stagingDirectory);

            WriteNewFile(Path.Combine(stagingDirectory, "input-manifest.json"), manifestBytes);
            WriteNewFile(Path.Combine(stagingDirectory, "csc-launch.jsonl"), probeLogBytes);
            WriteNewFile(Path.Combine(stagingDirectory, "csc-response.rsp"), responseBytes);

            var capturedAnalyzers = new List<object>(input.Analyzers.Count);
            long totalAnalyzerBytes = 0;
            for (int index = 0; index < input.Analyzers.Count; index++)
            {
                AnalyzerPin analyzer = input.Analyzers[index];
                totalAnalyzerBytes = checked(totalAnalyzerBytes + analyzer.ByteLength);
                if (totalAnalyzerBytes > MaximumTotalAnalyzerBytes)
                    throw new CaptureRefusalException("Total pinned analyzer bytes exceed the diagnostic capture limit.");

                string extension = Path.GetExtension(analyzer.Path);
                string artifactName = $"analyzer-{index:D4}{extension}";
                string artifactPath = Path.Combine(stagingDirectory, artifactName);
                byte[] analyzerBytes = ReadPinnedFile(analyzer.Path, analyzer.ByteLength,
                    analyzer.Sha256, MaximumAnalyzerBytes, "Analyzer input");
                WriteNewFile(artifactPath, analyzerBytes);
                capturedAnalyzers.Add(new
                {
                    inputPath = analyzer.Path,
                    inputByteLength = analyzer.ByteLength,
                    inputSha256 = analyzer.Sha256,
                    artifact = artifactName,
                    artifactByteLength = analyzerBytes.LongLength,
                    artifactSha256 = Hash(analyzerBytes)
                });
            }

            var receipt = new
            {
                schema = "hybridcpu.hardwarebridge.csc-analyzer-capture/v1",
                status = "DiagnosticCaptureComplete",
                qualification = "DiagnosticOnly",
                inputManifest = new { path = manifestPath, byteLength = manifestBytes.LongLength, sha256 = manifestSha256 },
                cscLaunchReceipt = new { path = input.ProbeLog.Path, byteLength = probeLogBytes.LongLength, sha256 = input.ProbeLog.Sha256 },
                response = new { path = input.Response.Path, byteLength = responseBytes.LongLength, sha256 = input.Response.Sha256 },
                workingDirectory = input.WorkingDirectory,
                analyzerCount = capturedAnalyzers.Count,
                analyzers = capturedAnalyzers,
                claims = new
                {
                    analyzerExecution = "NotEstablished",
                    generatedSourceBytes = "EvidenceUnavailable",
                    cscConsumedExactResponseBytes = "NotEstablished",
                    cscReadAnalyzerBuffers = "NotEstablished",
                    productionAdmission = "NotEstablished"
                }
            };
            byte[] receiptBytes = JsonSerializer.SerializeToUtf8Bytes(receipt,
                new JsonSerializerOptions { WriteIndented = true });
            WriteNewFile(Path.Combine(stagingDirectory, "capture-receipt.json"), receiptBytes);

            Directory.Move(stagingDirectory, outputDirectory);
            stagingDirectory = null;
            Console.WriteLine(JsonSerializer.Serialize(receipt));
            return 0;
        }
        catch (CaptureRefusalException ex)
        {
            Console.Error.WriteLine("REFUSED: " + ex.Message);
            return RefusalExitCode;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   JsonException or ArgumentException or OverflowException or
                                   DllNotFoundException or EntryPointNotFoundException or
                                   InvalidOperationException or FormatException or KeyNotFoundException)
        {
            Console.Error.WriteLine("CAPTURE FAILED: " + ex.GetType().Name + ": " + ex.Message);
            return FailureExitCode;
        }
        finally
        {
            if (stagingDirectory is not null)
            {
                try { Directory.Delete(stagingDirectory, recursive: true); }
                catch { /* A failed cleanup does not turn a partial staging directory into evidence. */ }
            }
        }
    }

    private static CaptureInput ParseInputManifest(JsonElement root)
    {
        ExactProperties(root, "schema", "workingDirectory", "probeLog", "response", "analyzers");
        if (String(root, "schema") != "hybridcpu.csc-analyzer-capture-input/v1")
            throw new CaptureRefusalException("Unsupported analyzer capture input schema.");

        string workingDirectory = CanonicalPath(String(root, "workingDirectory"));
        PinnedFile probeLog = ParsePinnedFile(root.GetProperty("probeLog"));
        PinnedFile response = ParsePinnedFile(root.GetProperty("response"));
        JsonElement analyzerArray = root.GetProperty("analyzers");
        if (analyzerArray.ValueKind != JsonValueKind.Array || analyzerArray.GetArrayLength() is 0 or > MaximumAnalyzerCount)
            throw new CaptureRefusalException("Analyzer pin list is empty, is not an array, or exceeds the file-count limit.");

        var analyzers = new List<AnalyzerPin>(analyzerArray.GetArrayLength());
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        foreach (JsonElement analyzer in analyzerArray.EnumerateArray())
        {
            PinnedFile pin = ParsePinnedFile(analyzer);
            if (!seenPaths.Add(pin.Path))
                throw new CaptureRefusalException("Analyzer pin list contains a duplicate path.");
            totalBytes = checked(totalBytes + pin.ByteLength);
            if (totalBytes > MaximumTotalAnalyzerBytes)
                throw new CaptureRefusalException("Total pinned analyzer bytes exceed the diagnostic capture limit.");
            analyzers.Add(new AnalyzerPin(pin.Path, pin.ByteLength, pin.Sha256));
        }

        return new CaptureInput(workingDirectory, probeLog, response, analyzers);
    }

    private static PinnedFile ParsePinnedFile(JsonElement element)
    {
        ExactProperties(element, "path", "byteLength", "sha256");
        string path = CanonicalPath(String(element, "path"));
        long byteLength = element.GetProperty("byteLength").GetInt64();
        if (byteLength < 0)
            throw new CaptureRefusalException("Pinned file byte length must be nonnegative.");
        string sha256 = NormalizeSha256(String(element, "sha256"), "file SHA-256");
        return new PinnedFile(path, byteLength, sha256);
    }

    private static void ValidateProbeReceipt(byte[] bytes, CaptureInput input)
    {
        string[] lines = Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 3)
            throw new CaptureRefusalException("Csc launch receipt must contain exactly three launch/snapshot/result records.");
        using JsonDocument document = JsonDocument.Parse("[" + string.Join(',', lines) + "]",
            new JsonDocumentOptions { MaxDepth = 32 });
        JsonElement[] rows = document.RootElement.EnumerateArray().ToArray();
        if (rows.Any(row => String(row, "schema") != "hybridcpu.csc-launch-probe/v1") ||
            String(rows[0], "record") != "launch" || String(rows[1], "record") != "response-snapshot" ||
            String(rows[2], "record") != "result")
            throw new CaptureRefusalException("Csc launch receipt schema or row order is unsupported.");
        string captureRunId = String(rows[0], "runId");
        if (captureRunId.Length != 32 || captureRunId.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            rows.Skip(1).Any(row => !StringComparer.Ordinal.Equals(String(row, "runId"), captureRunId)))
            throw new CaptureRefusalException("Csc launch receipt run identity is malformed or inconsistent.");

        JsonElement launch = rows[0], snapshot = rows[1], result = rows[2];
        if (!Boolean(launch, "targetPathPinMatched") || !Boolean(launch, "targetHashPinMatched") ||
            !Boolean(snapshot, "sourceHeldReadOnlyUntilChildExit") || !Boolean(result, "childStarted") ||
            !PathEquals(String(launch, "workingDirectory"), input.WorkingDirectory) ||
            !PathEquals(String(snapshot, "responseCopyPath"), input.Response.Path) ||
            !PathEquals(String(result, "responseCopyPath"), input.Response.Path) ||
            Long(snapshot, "responseBytes") != input.Response.ByteLength ||
            Long(result, "responseBytes") != input.Response.ByteLength ||
            NormalizeSha256(String(snapshot, "responseSha256"), "launch receipt response SHA-256") != input.Response.Sha256 ||
            NormalizeSha256(String(result, "responseSha256"), "launch result response SHA-256") != input.Response.Sha256)
            throw new CaptureRefusalException("Csc launch receipt does not bind the pinned response bytes and working directory.");

        string[] responseArguments = Array(launch, "arguments").Select(value => value.GetString()
            ?? throw new CaptureRefusalException("Launch argv contains a non-string value.")).ToArray();
        string[] responseSwitches = responseArguments.Where(value => value.StartsWith('@')).ToArray();
        if (responseSwitches.Length != 1 || responseSwitches[0].Length < 2 ||
            !PathEquals(Path.GetFullPath(responseSwitches[0][1..], input.WorkingDirectory),
                String(snapshot, "responseFilePath")))
            throw new CaptureRefusalException("Csc launch argv does not name exactly the pinned response file.");
    }

    private static string[] ReadAnalyzerPaths(byte[] responseBytes, string workingDirectory)
    {
        string responseText;
        try { responseText = new UTF8Encoding(false, true).GetString(responseBytes); }
        catch (DecoderFallbackException ex)
        { throw new CaptureRefusalException("Csc response file is not valid UTF-8: " + ex.Message); }
        if (responseText.Length > 0 && responseText[0] == '\uFEFF') responseText = responseText[1..];

        string normalizedResponseText = responseText.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ').Replace('\n', ' ');
        string[] arguments = CommandLineToArgv("csc.exe " + normalizedResponseText);
        if (arguments.Length > MaximumArgumentCount)
            throw new CaptureRefusalException("Csc response argument count exceeds the diagnostic capture limit.");

        var analyzers = new List<string>();
        foreach (string argument in arguments.Skip(1))
        {
            string option = argument.Trim();
            if (option.StartsWith('@'))
                throw new CaptureRefusalException("Nested response files are outside this diagnostic capture profile.");
            string? value = null;
            if (option.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase) ||
                option.StartsWith("-analyzer:", StringComparison.OrdinalIgnoreCase))
                value = option[10..];
            if (value is null) continue;

            string[] paths = value.Split(';', StringSplitOptions.None);
            if (paths.Any(path => string.IsNullOrWhiteSpace(path)))
                throw new CaptureRefusalException("Csc analyzer switch contains an empty or ambiguous path.");
            foreach (string path in paths)
                analyzers.Add(CanonicalPath(Path.GetFullPath(path, workingDirectory)));
        }
        if (analyzers.Count == 0)
            throw new CaptureRefusalException("Csc response contains no supported analyzer switch.");
        return analyzers.ToArray();
    }

    private static string[] CommandLineToArgv(string commandLine)
    {
        nint pointer = NativeCommandLineToArgv(commandLine, out int count);
        if (pointer == 0 || count < 1 || count > MaximumArgumentCount)
            throw new CaptureRefusalException("Windows command-line parsing failed or the argument count exceeds its bound.");
        try
        {
            var arguments = new string[count];
            for (int index = 0; index < count; index++)
                arguments[index] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * IntPtr.Size))
                    ?? throw new CaptureRefusalException("Windows command-line parser returned a null argument.");
            return arguments;
        }
        finally { _ = LocalFree(pointer); }
    }

    private static byte[] ReadPinnedFile(string path, long expectedLength, string expectedSha256,
        long maximumBytes, string label)
    {
        EnsureNoReparseAncestors(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != expectedLength || stream.Length > maximumBytes)
            throw new CaptureRefusalException(label + " length differs from its pin or exceeds the capture limit.");
        using var memory = new MemoryStream(checked((int)stream.Length));
        stream.CopyTo(memory);
        byte[] bytes = memory.ToArray();
        if (!Hash(bytes).Equals(expectedSha256, StringComparison.Ordinal))
            throw new CaptureRefusalException(label + " SHA-256 differs from its pin.");
        return bytes;
    }

    private static byte[] ReadOrdinaryFile(string path, long maximumBytes)
    {
        EnsureNoReparseAncestors(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maximumBytes)
            throw new CaptureRefusalException("Input file exceeds the diagnostic capture size limit: " + path);
        using var memory = new MemoryStream(checked((int)stream.Length));
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void WriteNewFile(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 65536, FileOptions.WriteThrough);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static void EnsureNoReparseAncestors(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new CaptureRefusalException("Reparse-point input or directory is not supported: " + path);
        for (DirectoryInfo? directory = Directory.Exists(path)
                 ? new DirectoryInfo(path)
                 : new FileInfo(path).Directory;
             directory is not null;
             directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new CaptureRefusalException("Path contains a reparse-point ancestor: " + directory.FullName);
        }
    }

    private static string CanonicalPath(string value)
    {
        if (!Path.IsPathFullyQualified(value))
            throw new CaptureRefusalException("Pinned input paths must be fully qualified.");
        return Path.GetFullPath(value);
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeSha256(string value, string label)
    {
        if (value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character)) ||
            value.Any(char.IsUpper))
            throw new CaptureRefusalException(label + " must be 64 lowercase hexadecimal characters.");
        return value;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string String(JsonElement element, string name) =>
        element.GetProperty(name).GetString() ?? throw new CaptureRefusalException("Expected string property: " + name);
    private static long Long(JsonElement element, string name) => element.GetProperty(name).GetInt64();
    private static bool Boolean(JsonElement element, string name) => element.GetProperty(name).GetBoolean();
    private static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.GetProperty(name).EnumerateArray();

    private static void ExactProperties(JsonElement element, params string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new CaptureRefusalException("Expected a JSON object.");
        string[] names = element.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Length != expected.Length || names.Except(expected, StringComparer.Ordinal).Any() ||
            expected.Except(names, StringComparer.Ordinal).Any())
            throw new CaptureRefusalException("Input manifest has unknown or missing fields.");
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            string[] names = element.EnumerateObject().Select(property => property.Name).ToArray();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                throw new CaptureRefusalException("Duplicate JSON object members are refused.");
            foreach (JsonProperty property in element.EnumerateObject()) RejectDuplicateProperties(property.Value);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray()) RejectDuplicateProperties(item);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CommandLineToArgvW")]
    private static extern nint NativeCommandLineToArgv(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint memory);

    private sealed record PinnedFile(string Path, long ByteLength, string Sha256);
    private sealed record AnalyzerPin(string Path, long ByteLength, string Sha256);
    private sealed record CaptureInput(string WorkingDirectory, PinnedFile ProbeLog, PinnedFile Response,
        IReadOnlyList<AnalyzerPin> Analyzers);
    private sealed class CaptureRefusalException(string message) : Exception(message);
}
