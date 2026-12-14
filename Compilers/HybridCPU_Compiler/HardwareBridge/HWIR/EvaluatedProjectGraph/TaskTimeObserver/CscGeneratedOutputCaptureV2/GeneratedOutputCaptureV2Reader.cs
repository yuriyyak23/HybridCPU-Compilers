using System.Security.Cryptography;
using System.Text.Json;

namespace CscGeneratedOutputCaptureV2;

public sealed record ExpectedPins(
    string RunId,
    string NodeKey,
    string ProjectCaptureSha256,
    string CscInputsSha256,
    string TargetInputReceiptSha256,
    string AnalyzerCrosswalkSha256,
    int ProbePid,
    int ChildPid,
    long ChildCreationUtcFileTimeTicks,
    int ChildExitCode,
    string ExecutablePath,
    string ExecutableSha256,
    string ArgvSha256,
    string ResponseSha256,
    string GeneratedFilesOutRoot,
    string CaptureDirectory,
    string ReceiptSha256,
    int ReceiptByteLength,
    string RunBundleDirectory);

public sealed record FileResult(string Path, long ByteLength, string Sha256, string CapturedPath);

public sealed record CaptureResult(
    string Qualification,
    string Admission,
    string AcceptedZeroOutput,
    string OutputInventoryStatus,
    string CapturedFileSetCompleteness,
    string RunId,
    string NodeKey,
    string ProjectCaptureSha256,
    string CscInputsSha256,
    string TargetInputReceiptSha256,
    string AnalyzerCrosswalkSha256,
    int ProbePid,
    int ChildPid,
    long ChildCreationUtcFileTimeTicks,
    int ChildExitCode,
    string ExecutablePath,
    string ExecutableSha256,
    string ArgvSha256,
    string ResponseSha256,
    string ReceiptSha256,
    int ReceiptByteLength,
    string GeneratedFilesOutRoot,
    string CaptureDirectory,
    IReadOnlyList<FileResult> Files,
    long TotalBytes,
    string ScopeDisposition);

/// <summary>
/// Read-only diagnostic verifier for a versioned generated-source receipt. This does not
/// authenticate the producer, prove generator callbacks/completeness, or admit zero output.
/// </summary>
public static class GeneratedOutputCaptureV2Reader
{
    public const string Schema = "circuitweave.csharp-hls-csc-generated-output-capture/v2";
    public const string Qualification = "DiagnosticOnly";
    public const string Admission = "NotAdmitted";
    public const string AcceptedZeroOutput = "NotEstablished";
    public const int MaximumReceiptBytes = 1024 * 1024;
    public const int MaximumFiles = 4096;
    public const long MaximumFileBytes = 16L * 1024 * 1024;
    public const long MaximumTotalBytes = 64L * 1024 * 1024;

    private static readonly string[] RootProperties = [
        "schema", "qualification", "admission", "runId", "nodeKey", "projectCaptureSha256",
        "cscInputsSha256", "targetInputReceiptSha256", "analyzerCrosswalkSha256", "probePid", "childPid",
        "childCreationUtcFileTimeTicks", "childExitCode", "executablePath", "executableSha256", "argvSha256",
        "responseSha256", "generatedFilesOutRoot", "captureDirectory", "files"];
    private static readonly string[] FileProperties = ["path", "byteLength", "sha256", "capturedPath"];

    public static bool TryRead(ReadOnlySpan<byte> receiptBytes, ExpectedPins expected,
        out CaptureResult? result, out string error)
    {
        result = null;
        error = string.Empty;
        if (receiptBytes.Length is < 2 or > MaximumReceiptBytes)
            return Refuse("Receipt length is outside 2..1 MiB.", out error);
        if (!ValidExpected(expected)) return Refuse("External pins are malformed.", out error);
        if (!FixedSha(Sha(receiptBytes), expected.ReceiptSha256) || receiptBytes.Length != expected.ReceiptByteLength)
            return Refuse("Raw receipt bytes differ from the external length or SHA-256 pin.", out error);

        try
        {
            string bundleRoot = Path.GetFullPath(expected.RunBundleDirectory);
            if (!Directory.Exists(bundleRoot)) throw new InvalidDataException("Run bundle directory is missing.");
            CheckNoReparsePath(bundleRoot);
            using JsonDocument document = JsonDocument.Parse(receiptBytes.ToArray(), new JsonDocumentOptions
            {
                MaxDepth = 16,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !ExactProperties(root, RootProperties))
                throw new InvalidDataException("Receipt properties are missing, duplicated, unknown, or not an object.");
            Match(Text(root, "schema", 128), Schema, "schema");
            Match(Text(root, "qualification", 64), Qualification, "qualification");
            Match(Text(root, "admission", 64), Admission, "admission");
            Match(Text(root, "runId", 128), expected.RunId, "run id");
            Match(Text(root, "nodeKey", 1024), expected.NodeKey, "node key");
            Match(Hash(root, "projectCaptureSha256"), expected.ProjectCaptureSha256, "project capture");
            Match(Hash(root, "cscInputsSha256"), expected.CscInputsSha256, "Csc inputs");
            Match(Hash(root, "targetInputReceiptSha256"), expected.TargetInputReceiptSha256, "target-input receipt");
            Match(Hash(root, "analyzerCrosswalkSha256"), expected.AnalyzerCrosswalkSha256, "analyzer crosswalk");
            Match(Int(root, "probePid", 1, int.MaxValue), expected.ProbePid, "probe PID");
            Match(Int(root, "childPid", 1, int.MaxValue), expected.ChildPid, "child PID");
            Match(Long(root, "childCreationUtcFileTimeTicks", 1, long.MaxValue), expected.ChildCreationUtcFileTimeTicks, "child creation FILETIME");
            Match(Int(root, "childExitCode", int.MinValue, int.MaxValue), expected.ChildExitCode, "child exit code");
            if (expected.ChildExitCode != 0 || expected.ProbePid == expected.ChildPid)
                throw new InvalidDataException("Only a successful, distinct Csc child is valid for this diagnostic receipt.");

            string executablePath = SafeRelativePath(Text(root, "executablePath", 4096), "executable path");
            Match(executablePath, SafeRelativePath(expected.ExecutablePath, "expected executable path"), "executable path");
            Match(Hash(root, "executableSha256"), expected.ExecutableSha256, "executable SHA-256");
            Match(Hash(root, "argvSha256"), expected.ArgvSha256, "argv SHA-256");
            Match(Hash(root, "responseSha256"), expected.ResponseSha256, "response SHA-256");
            string generatedRoot = SafeRelativePath(Text(root, "generatedFilesOutRoot", 4096), "generated output root");
            string captureDirectory = SafeRelativePath(Text(root, "captureDirectory", 4096), "capture directory");
            Match(generatedRoot, SafeRelativePath(expected.GeneratedFilesOutRoot, "expected generated output root"), "generated output root");
            Match(captureDirectory, SafeRelativePath(expected.CaptureDirectory, "expected capture directory"), "capture directory");
            if (IsWithin(generatedRoot, captureDirectory) || IsWithin(captureDirectory, generatedRoot))
                throw new InvalidDataException("Generated output root and retained capture directory must be disjoint.");

            JsonElement filesElement = Get(root, "files");
            if (filesElement.ValueKind != JsonValueKind.Array || filesElement.GetArrayLength() > MaximumFiles)
                throw new InvalidDataException("Generated-file inventory is missing or over the file-count bound.");
            var files = new List<FileResult>(filesElement.GetArrayLength());
            var sourcePaths = new HashSet<string>(StringComparer.Ordinal);
            var capturedPaths = new HashSet<string>(StringComparer.Ordinal);
            long totalBytes = 0;
            foreach (JsonElement row in filesElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || !ExactProperties(row, FileProperties))
                    throw new InvalidDataException("Generated-file row has missing, duplicated, or unknown properties.");
                string path = SafeRelativePath(Text(row, "path", 4096), "generated source path");
                long byteLength = Long(row, "byteLength", 0, MaximumFileBytes);
                string sha = Hash(row, "sha256");
                string capturedPath = SafeRelativePath(Text(row, "capturedPath", 4096), "captured source path");
                string expectedCapturedPath = captureDirectory + "/" + path;
                if (!string.Equals(expectedCapturedPath, capturedPath, StringComparison.Ordinal))
                    throw new InvalidDataException("Captured source path does not preserve the generated relative path under the declared capture directory.");
                if (!sourcePaths.Add(path) || !capturedPaths.Add(capturedPath))
                    throw new InvalidDataException("Generated-file paths are duplicated.");
                totalBytes = checked(totalBytes + byteLength);
                if (totalBytes > MaximumTotalBytes) throw new InvalidDataException("Generated output exceeds the total-byte bound.");
                string full = ResolveBundlePath(bundleRoot, capturedPath);
                CheckNoReparsePath(full);
                var info = new FileInfo(full);
                if (!info.Exists || info.Length != byteLength)
                    throw new InvalidDataException("Captured generated source is missing or has a different byte length.");
                byte[] bytes = File.ReadAllBytes(full);
                if (bytes.LongLength != byteLength || !FixedSha(Sha(bytes), sha))
                    throw new InvalidDataException("Captured generated source bytes differ from the receipt pin.");
                files.Add(new(path, byteLength, sha, capturedPath));
            }

            result = new(Qualification, Admission,
                AcceptedZeroOutput,
                files.Count == 0 ? "EmptyDiagnosticInventory" : "CapturedGeneratedBytesDiagnosticOnly",
                "NotEstablished",
                expected.RunId, expected.NodeKey, expected.ProjectCaptureSha256, expected.CscInputsSha256,
                expected.TargetInputReceiptSha256, expected.AnalyzerCrosswalkSha256, expected.ProbePid,
                expected.ChildPid, expected.ChildCreationUtcFileTimeTicks, expected.ChildExitCode,
                executablePath, expected.ExecutableSha256, expected.ArgvSha256, expected.ResponseSha256,
                expected.ReceiptSha256, expected.ReceiptByteLength, generatedRoot, captureDirectory,
                files, totalBytes, "RunAndInvocationPinsMatched;CapturedBytesRehashed;AdmissionNotEstablished;ZeroOutputNotAccepted");
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException or OverflowException or
            ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Refuse(ex.Message, out error);
        }
    }

    private static bool ValidExpected(ExpectedPins? value) => value is not null &&
        !string.IsNullOrWhiteSpace(value.RunId) && value.RunId.Length <= 128 && !value.RunId.Any(char.IsControl) &&
        !string.IsNullOrWhiteSpace(value.NodeKey) && value.NodeKey.Length <= 1024 && !value.NodeKey.Any(char.IsControl) &&
        IsSha(value.ProjectCaptureSha256) && IsSha(value.CscInputsSha256) && IsSha(value.TargetInputReceiptSha256) &&
        IsSha(value.AnalyzerCrosswalkSha256) && value.ProbePid > 0 && value.ChildPid > 0 && value.ProbePid != value.ChildPid &&
        value.ChildCreationUtcFileTimeTicks > 0 && value.ChildExitCode == 0 &&
        IsSha(value.ExecutableSha256) && IsSha(value.ArgvSha256) && IsSha(value.ResponseSha256) &&
        IsSha(value.ReceiptSha256) && value.ReceiptByteLength is >= 2 and <= MaximumReceiptBytes &&
        IsRelativePath(value.ExecutablePath) && IsRelativePath(value.GeneratedFilesOutRoot) &&
        IsRelativePath(value.CaptureDirectory) && !string.IsNullOrWhiteSpace(value.RunBundleDirectory);

    private static string ResolveBundlePath(string root, string relative)
    {
        string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        string rel = Path.GetRelativePath(root, full);
        if (rel is "." or ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(rel))
            throw new InvalidDataException("Captured source path escapes the receipt bundle.");
        return full;
    }

    private static void CheckNoReparsePath(string path)
    {
        string full = Path.GetFullPath(path);
        string? current = Path.GetPathRoot(full);
        if (current is null) throw new InvalidDataException("Path is not rooted.");
        foreach (string part in full[current.Length..].Split(Path.DirectorySeparatorChar,
                     Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Path contains a reparse point.");
        }
    }

    private static bool ExactProperties(JsonElement element, IReadOnlyCollection<string> expected)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        HashSet<string> allowed = new(expected, StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name)) return false;
        return seen.Count == allowed.Count;
    }

    private static string SafeRelativePath(string value, string label)
    {
        if (!IsRelativePath(value)) throw new InvalidDataException("Invalid or unsafe relative " + label + ".");
        return value.Replace('\\', '/');
    }

    private static bool IsRelativePath(string? value) => value is { Length: > 0 and <= 4096 } &&
        !Path.IsPathRooted(value) && !value.Contains('\\') && !value.StartsWith('/', StringComparison.Ordinal) &&
        !value.Any(char.IsControl) && !value.Contains(':') &&
        value.Split('/').All(part => part.Length > 0 && part is not ("." or ".."));

    private static bool IsWithin(string root, string candidate)
    {
        string normalizedRoot = root.Replace('\\', '/').TrimEnd('/');
        string normalizedCandidate = candidate.Replace('\\', '/');
        return string.Equals(normalizedRoot, normalizedCandidate, StringComparison.Ordinal) ||
            normalizedCandidate.StartsWith(normalizedRoot + "/", StringComparison.Ordinal);
    }

    private static JsonElement Get(JsonElement parent, string name) => parent.TryGetProperty(name, out JsonElement value)
        ? value : throw new InvalidDataException("Missing property: " + name);
    private static string Text(JsonElement parent, string name, int maximum) =>
        Get(parent, name).ValueKind == JsonValueKind.String && Get(parent, name).GetString() is { Length: > 0 } value && value.Length <= maximum
            ? value : throw new InvalidDataException("Invalid text: " + name);
    private static int Int(JsonElement parent, string name, int min, int max) =>
        Get(parent, name).TryGetInt32(out int value) && value >= min && value <= max
            ? value : throw new InvalidDataException("Invalid integer: " + name);
    private static long Long(JsonElement parent, string name, long min, long max) =>
        Get(parent, name).TryGetInt64(out long value) && value >= min && value <= max
            ? value : throw new InvalidDataException("Invalid integer: " + name);
    private static string Hash(JsonElement element, string property)
    {
        string value = Text(element, property, 64);
        if (!IsSha(value)) throw new InvalidDataException("Invalid SHA-256: " + property);
        return value;
    }
    private static void Match<T>(T actual, T expected, string label) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new InvalidDataException("Receipt mismatch: " + label + ".");
    }
    private static bool IsSha(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit) && value == value.ToLowerInvariant();
    private static string Sha(ReadOnlySpan<byte> value) => Convert.ToHexStringLower(SHA256.HashData(value));
    private static bool FixedSha(string a, string b) => CryptographicOperations.FixedTimeEquals(Convert.FromHexString(a), Convert.FromHexString(b));
    private static bool Refuse(string message, out string error) { error = message; return false; }
}
