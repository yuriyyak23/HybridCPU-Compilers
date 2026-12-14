using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HardwareBridge.CscAnalyzerCaptureV2;

/// <summary>Copies analyzer bytes from an immutable retained run. This mode does not require or fabricate a CscLaunchProbe receipt.</summary>
internal static class RetainedCapture
{
    private const int Refusal = 2;
    private const long MaximumManifestBytes = 2 * 1024 * 1024;
    private const long MaximumEvidenceBytes = 2 * 1024 * 1024;
    private const long MaximumResponseBytes = 2 * 1024 * 1024;
    private const long MaximumAnalyzerBytes = 64 * 1024 * 1024;
    private const long MaximumTotalAnalyzerBytes = 256 * 1024 * 1024;
    private const int MaximumAnalyzerCount = 256;
    private const int MaximumJsonDepth = 32;
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static int Run(string manifestPath, string expectedHash, string outputPath)
    {
        string? staging = null;
        try
        {
            manifestPath = Path.GetFullPath(manifestPath);
            outputPath = Path.GetFullPath(outputPath);
            if (Directory.Exists(outputPath) || File.Exists(outputPath)) throw new InvalidDataException("Output must be new.");
            EnsureNoReparsePath(manifestPath);
            string outputParent = Path.GetDirectoryName(outputPath) ?? throw new InvalidDataException("Output requires a parent directory.");
            if (!Directory.Exists(outputParent)) throw new InvalidDataException("Output parent must already exist.");
            EnsureNoReparsePath(outputParent);
            byte[] manifestBytes = ReadBounded(manifestPath, MaximumManifestBytes, "Input manifest");
            if (Hash(manifestBytes) != expectedHash) throw new InvalidDataException("Input manifest SHA-256 mismatch.");
            using var md = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions { MaxDepth = MaximumJsonDepth });
            RejectDuplicateProperties(md.RootElement);
            var m = md.RootElement;
            if (m.GetProperty("schema").GetString() != "hybridcpu.csc-analyzer-retained-capture-input/v2") throw new InvalidDataException("Unsupported retained mapping schema.");
            string runDir = Path.GetFullPath(m.GetProperty("runDirectory").GetString()!);
            string runId = m.GetProperty("runId").GetString()!;
            byte[] runBytes = ReadPin(m.GetProperty("runManifest"), "Run manifest");
            using var rd = JsonDocument.Parse(runBytes, new JsonDocumentOptions { MaxDepth = MaximumJsonDepth }); RejectDuplicateProperties(rd.RootElement);
            var run = rd.RootElement;
            if (run.GetProperty("schema").GetString() != "circuitweave.8080-captured-run/v7" || run.GetProperty("runId").GetString() != runId) throw new InvalidDataException("Run manifest identity mismatch.");
            byte[] inputsBytes = ReadPin(m.GetProperty("cscInputs"), "Csc inputs manifest");
            VerifyRunPin(run, "cscInputs", inputsBytes);
            using var id = JsonDocument.Parse(inputsBytes, new JsonDocumentOptions { MaxDepth = MaximumJsonDepth }); RejectDuplicateProperties(id.RootElement);
            if (id.RootElement.GetProperty("schema").GetString() != "circuitweave.8080-csc-input-capture/v1")
                throw new InvalidDataException("Unsupported Csc input capture schema.");
            var inputAnalyzers = id.RootElement.GetProperty("analyzers").EnumerateArray().ToArray();
            if (inputAnalyzers.Length is 0 or > MaximumAnalyzerCount) throw new InvalidDataException("Analyzer count is empty or exceeds the diagnostic capture limit.");
            byte[] crossBytes = ReadPin(m.GetProperty("crosswalk"), "Analyzer crosswalk");
            VerifyRunPin(run, "cscAnalyzerCrosswalk", crossBytes);
            using var xd = JsonDocument.Parse(crossBytes, new JsonDocumentOptions { MaxDepth = MaximumJsonDepth }); RejectDuplicateProperties(xd.RootElement);
            var cross = xd.RootElement;
            if (cross.GetProperty("runId").GetString() != runId || cross.GetProperty("cscInputsManifestSha256").GetString() != Hash(inputsBytes) ||
                cross.GetProperty("schema").GetString() != "circuitweave.8080-csc-analyzer-crosswalk-observation/v1") throw new InvalidDataException("Crosswalk identity does not bind this retained run and inputs.");
            byte[] response = ReadPin(m.GetProperty("response"), "Retained Csc response");
            VerifyRunPin(run, "cscLaunchResponse", response);
            byte[] observationMetadata = ReadPin(m.GetProperty("launchObservation"), "Launch observation metadata");
            VerifyRunPin(run, "cscLaunchObservation", observationMetadata);
            using (var om = JsonDocument.Parse(observationMetadata, new JsonDocumentOptions { MaxDepth = MaximumJsonDepth }))
            {
                RejectDuplicateProperties(om.RootElement);
                var o = om.RootElement;
                if (o.GetProperty("schema").GetString() != "circuitweave.8080-csc-launch-observation/v1" ||
                    o.GetProperty("status").GetString() != "PinnedLaunchObserved" ||
                    o.GetProperty("response").GetProperty("bytes").GetInt64() != response.LongLength ||
                    o.GetProperty("response").GetProperty("sha256").GetString() != Hash(response))
                    throw new InvalidDataException("Launch observation metadata does not bind this retained run and response.");
            }
            byte[] observation = ReadPin(m.GetProperty("launchObservationLog"), "Launch observation log");
            VerifyRunPin(run, "cscLaunchObservationLog", observation);
            ValidateObservation(observation, response);
            string[] declared = ExtractAnalyzers(response);
            string[] retainedPaths = inputAnalyzers.Select(a => a.GetProperty("Path").GetString()!).ToArray();
            string[] crossPaths = cross.GetProperty("generatorInputs").GetProperty("Analyzers").EnumerateArray().Select(a => a.GetProperty("CscPath").GetString()!).ToArray();
            if (declared.Length != retainedPaths.Length || !retainedPaths.SequenceEqual(crossPaths, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("Retained input manifest and crosswalk analyzer order/path differ.");
            var mappings = m.GetProperty("analyzers").EnumerateArray().ToArray();
            if (mappings.Length != declared.Length || mappings.Length > MaximumAnalyzerCount) throw new InvalidDataException("Mapping count mismatch or limit exceeded.");
            staging = outputPath + ".staging-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(staging);
            File.WriteAllBytes(Path.Combine(staging, "input-manifest.json"), manifestBytes);
            File.WriteAllBytes(Path.Combine(staging, "run-manifest.json"), runBytes);
            File.WriteAllBytes(Path.Combine(staging, "csc-input-capture.json"), inputsBytes);
            File.WriteAllBytes(Path.Combine(staging, "analyzer-crosswalk.json"), crossBytes);
            File.WriteAllBytes(Path.Combine(staging, "csc-response.rsp"), response);
            File.WriteAllBytes(Path.Combine(staging, "csc-launch-observation.jsonl"), observation);
            File.WriteAllBytes(Path.Combine(staging, "csc-launch-observation.json"), observationMetadata);
            var rows = new List<object>();
            long totalCopiedAnalyzerBytes = 0;
            var stagedAnalyzerPins = new List<(string Artifact, long ByteLength, string Sha256)>();
            for (int i = 0; i < mappings.Length; i++)
            {
                var map = mappings[i]; var source = inputAnalyzers[i]; var cw = cross.GetProperty("generatorInputs").GetProperty("Analyzers")[i];
                string declaredPath = map.GetProperty("declaredPath").GetString()!;
                if (!string.Equals(declaredPath, declared[i], StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(map.GetProperty("cscInputPath").GetString(), retainedPaths[i], StringComparison.OrdinalIgnoreCase) ||
                    source.GetProperty("bytes").GetInt64() != cw.GetProperty("ByteLength").GetInt64() || source.GetProperty("Sha256").GetString() != cw.GetProperty("Sha256").GetString())
                    throw new InvalidDataException("Analyzer mapping differs from csc input/crosswalk pins.");
                string relative = map.GetProperty("retainedRelativePath").GetString()!;
                if (Path.IsPathRooted(relative)) throw new InvalidDataException("Retained source path must be relative to run directory.");
                string sourcePath = Path.GetFullPath(Path.Combine(runDir, relative));
                if (!sourcePath.StartsWith(runDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Retained source escapes run directory.");
                long length = source.GetProperty("bytes").GetInt64(); string sha = source.GetProperty("Sha256").GetString()!;
                if (length < 0 || length > MaximumAnalyzerBytes) throw new InvalidDataException("Analyzer byte length exceeds diagnostic capture limits.");
                byte[] bytes = ReadBounded(sourcePath, MaximumAnalyzerBytes, "Retained analyzer");
                if (bytes.LongLength != length || Hash(bytes) != sha || map.GetProperty("byteLength").GetInt64() != length || map.GetProperty("sha256").GetString() != sha) throw new InvalidDataException("Retained analyzer bytes differ from pinned inputs.");
                totalCopiedAnalyzerBytes = checked(totalCopiedAnalyzerBytes + bytes.LongLength);
                if (totalCopiedAnalyzerBytes > MaximumTotalAnalyzerBytes) throw new InvalidDataException("Total copied analyzer bytes exceed the diagnostic capture limit.");
                string artifact = $"analyzer-{i:D4}.dll"; File.WriteAllBytes(Path.Combine(staging, artifact), bytes);
                string artifactSha = Hash(bytes);
                stagedAnalyzerPins.Add((artifact, bytes.LongLength, artifactSha));
                rows.Add(new { declaredPath, retainedRelativePath = relative, byteLength = length, sha256 = sha, artifact, artifactSha256 = artifactSha });
            }
            var receipt = new { schema = "hybridcpu.hardwarebridge.csc-analyzer-retained-capture/v2", status = "RetainedDiagnosticCaptureComplete", qualification = "DiagnosticOnly", admission = "NotAdmitted", runId,
                runManifestSha256 = Hash(runBytes), cscInputsSha256 = Hash(inputsBytes), crosswalkSha256 = Hash(crossBytes), responseSha256 = Hash(response), launchObservationSha256 = Hash(observationMetadata), launchObservationLogSha256 = Hash(observation),
                crosswalkAcceptance = cross.GetProperty("status").GetString(), dependencyClosure = cross.GetProperty("generatorInputs").GetProperty("DependencyClosure").GetString(), analyzers = rows,
                claims = new { cscLaunch = "ObservedInRetainedRun", cscResponseConsumption = "NotEstablished", analyzerExecution = "NotEstablished", generatedSourceBytes = "EvidenceUnavailable", productionAdmission = "NotEstablished" } };
            string receiptPath = Path.Combine(staging, "capture-receipt.json");
            File.WriteAllText(receiptPath, JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }));
            using (var stagedReceipt = JsonDocument.Parse(ReadBounded(receiptPath, MaximumEvidenceBytes, "Staged capture receipt")))
            {
                JsonElement[] receiptRows = stagedReceipt.RootElement.GetProperty("analyzers").EnumerateArray().ToArray();
                if (receiptRows.Length != stagedAnalyzerPins.Count) throw new InvalidDataException("Staged analyzer inventory count differs from the receipt.");
                for (int i = 0; i < stagedAnalyzerPins.Count; i++)
                {
                    var pin = stagedAnalyzerPins[i]; JsonElement row = receiptRows[i];
                    if (row.GetProperty("artifact").GetString() != pin.Artifact || row.GetProperty("byteLength").GetInt64() != pin.ByteLength ||
                        row.GetProperty("artifactSha256").GetString() != pin.Sha256 || row.GetProperty("sha256").GetString() != pin.Sha256)
                        throw new InvalidDataException("Staged analyzer inventory differs from the receipt pins.");
                    string stagedPath = Path.Combine(staging, pin.Artifact);
                    byte[] stagedBytes = ReadBounded(stagedPath, MaximumAnalyzerBytes, "Staged analyzer");
                    if (stagedBytes.LongLength != pin.ByteLength || Hash(stagedBytes) != pin.Sha256)
                        throw new InvalidDataException("Staged analyzer bytes differ from the capture inventory/receipt pins.");
                }
            }
            Directory.Move(staging, outputPath); staging = null; Console.WriteLine(JsonSerializer.Serialize(receipt)); return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException or KeyNotFoundException or InvalidOperationException or OverflowException or FormatException)
        { Console.Error.WriteLine("REFUSED: " + ex.Message); return Refusal; }
        finally { if (staging is not null) try { Directory.Delete(staging, true); } catch { } }
    }

    private static byte[] ReadPin(JsonElement pin, string label)
    {
        string path = pin.GetProperty("path").GetString()!; long length = pin.GetProperty("byteLength").GetInt64(); string sha = pin.GetProperty("sha256").GetString()!;
        long limit = label.Contains("response", StringComparison.OrdinalIgnoreCase) ? MaximumResponseBytes : MaximumEvidenceBytes;
        byte[] bytes = ReadBounded(path, limit, label); if (bytes.LongLength != length || Hash(bytes) != sha) throw new InvalidDataException(label + " byte length/SHA-256 mismatch."); return bytes;
    }
    private static byte[] ReadBounded(string path, long maximumBytes, string label)
    {
        EnsureNoReparsePath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var memory = new MemoryStream(checked((int)Math.Min(stream.Length, maximumBytes)));
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            long remainingWithSentinel = maximumBytes - memory.Length + 1;
            int requested = (int)Math.Min(buffer.Length, remainingWithSentinel);
            int read = stream.Read(buffer, 0, requested);
            if (read == 0) return memory.ToArray();
            if (read > maximumBytes - memory.Length)
                throw new InvalidDataException(label + " exceeds the diagnostic capture size limit.");
            memory.Write(buffer, 0, read);
        }
    }
    private static void EnsureNoReparsePath(string path)
    {
        string full = Path.GetFullPath(path);
        FileAttributes attr = File.GetAttributes(full);
        if ((attr & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse-point input or directory is refused: " + full);
        DirectoryInfo? directory = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full).Directory;
        for (; directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Path contains a reparse-point ancestor: " + directory.FullName);
    }
    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            string[] names = element.EnumerateObject().Select(property => property.Name).ToArray();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) throw new InvalidDataException("Duplicate JSON object members are refused.");
            foreach (JsonProperty property in element.EnumerateObject()) RejectDuplicateProperties(property.Value);
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (JsonElement value in element.EnumerateArray()) RejectDuplicateProperties(value);
    }
    private static void VerifyRunPin(JsonElement run, string property, byte[] bytes)
    {
        var pin = run.GetProperty(property); if (pin.GetProperty("sha256").GetString() != Hash(bytes) || (pin.TryGetProperty("bytes", out var n) && n.GetInt64() != bytes.LongLength)) throw new InvalidDataException("Run manifest pin mismatch: " + property);
    }
    private static string[] ExtractAnalyzers(byte[] response)
    {
        string text = System.Text.Encoding.UTF8.GetString(response);
        var result = new List<string>();
        foreach (Match match in Regex.Matches(text, "(?:^|\\s)[/-]analyzer:(?:\\\"([^\\\"]+)\\\"|([^\\s]+))", RegexOptions.IgnoreCase | RegexOptions.Multiline))
            result.Add((match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).TrimEnd('\r'));
        if (result.Count == 0) throw new InvalidDataException("No analyzer switches found in retained response.");
        return result.ToArray();
    }

    private static void ValidateObservation(byte[] bytes, byte[] response)
    {
        string[] lines = System.Text.Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 3) throw new InvalidDataException("Retained launch observation must contain launch/snapshot/result records.");
        using var doc = JsonDocument.Parse("[" + string.Join(',', lines) + "]", new JsonDocumentOptions { MaxDepth = MaximumJsonDepth }); RejectDuplicateProperties(doc.RootElement); var rows = doc.RootElement.EnumerateArray().ToArray();
        string[] kinds = ["launch", "response-snapshot", "result"];
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].GetProperty("schema").GetString() != "hybridcpu.csc-launch-probe/v1" || rows[i].GetProperty("record").GetString() != kinds[i])
                throw new InvalidDataException("Unsupported retained launch observation record schema/order.");
        string runId = rows[0].GetProperty("runId").GetString() ?? string.Empty;
        if (runId.Length != 32 || runId.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            rows.Skip(1).Any(row => !StringComparer.Ordinal.Equals(row.GetProperty("runId").GetString(), runId)))
            throw new InvalidDataException("Retained launch observation run identity is malformed or inconsistent.");
        var snapshot = rows[1]; var result = rows[2]; string responseHash = Hash(response);
        if (snapshot.GetProperty("responseBytes").GetInt64() != response.LongLength || result.GetProperty("responseBytes").GetInt64() != response.LongLength ||
            snapshot.GetProperty("responseSha256").GetString() != responseHash || result.GetProperty("responseSha256").GetString() != responseHash ||
            snapshot.GetProperty("responseCopyPath").GetString() != result.GetProperty("responseCopyPath").GetString() ||
            result.GetProperty("status").GetString() != "Exited" || result.GetProperty("childExitCode").GetInt32() != 0)
            throw new InvalidDataException("Retained launch observation does not bind the exact response bytes or successful child exit.");
    }
}
