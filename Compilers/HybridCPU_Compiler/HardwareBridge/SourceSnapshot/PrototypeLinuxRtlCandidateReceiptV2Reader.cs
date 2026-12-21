using System.Text.Json;
using System.Globalization;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

/// <summary>Independent transaction pins for the Core Linux emitter's raw CandidateOnly receipt.</summary>
public sealed record PrototypeLinuxRtlCandidateReceiptExpectedPinsV2(
    string RunId,
    string RequestSha256,
    string InvocationSha256,
    string SourceSha256,
    string SelectedSymbolSha256,
    string MlirSha256,
    long MlirBytes,
    string ToolchainPackageArchiveSha256,
    string EmitterSha256,
    string BubblewrapSha256,
    string LauncherSha256,
    string OutputSha256,
    long OutputBytes,
    string StdoutSha256,
    string StderrSha256,
    string CgroupPath,
    string CpuMax,
    string MemoryMax,
    string PidsMax,
    string MemorySwapMax,
    string ProfileSha256,
    IReadOnlyList<string> ProvenanceGaps);

public sealed record PrototypeLinuxRtlCandidateReceiptParsedV2(
    string RunId, string RequestSha256, string InvocationSha256, string SourceSha256,
    string SelectedSymbolSha256, string MlirSha256, long MlirBytes,
    string ToolchainPackageArchiveSha256, string EmitterSha256, string BubblewrapSha256,
    string LauncherSha256, string OutputFile, string OutputSha256, long OutputBytes,
    string StdoutSha256, string StderrSha256, int ExitCode, string CgroupPath,
    string CpuMax, string MemoryMax, string PidsMax, string MemorySwapMax,
    string ProfileSha256, IReadOnlyList<string> ProvenanceGaps);

/// <summary>A bounded structural match never authenticates the Linux host or emitter.</summary>
public sealed record PrototypeLinuxRtlCandidateReceiptReadResultV2(bool StructuralBindingMatched,
    string? Disposition, string Admission, bool AuthenticationEstablished,
    PrototypeLinuxRtlCandidateReceiptParsedV2? Receipt, string? Code, string? Reason);

/// <summary>
/// Read-only structural reader for the raw Core Linux emitter receipt. A positive result is
/// CandidateOnly and NotAdmitted; the reader does not establish host trust or inspect output bytes.
/// </summary>
public static class PrototypeLinuxRtlCandidateReceiptReaderV2
{
    public const string Schema = "circuitweave.linux-rtl-candidate-receipt/v2";
    public const int MaximumDocumentBytes = 64 * 1024;
    public const long MaximumMlirBytes = 4L * 1024 * 1024;
    public const long MaximumOutputBytes = 16L * 1024 * 1024;
    public const int MaximumProvenanceGaps = 16;

    private static readonly string[] ReceiptKeys =
    [
        "schema", "qualification", "requestedMode", "effectiveMode", "runId", "requestSha256",
        "invocationSha256", "sourceSha256", "selectedSymbolSha256", "mlirSha256", "mlirBytes",
        "toolchainPackageArchiveSha256", "emitterSha256", "bubblewrapSha256", "launcherSha256",
        "outputFile", "outputSha256", "outputBytes", "stdoutSha256", "stderrSha256", "exitCode",
        "cgroupPath", "cpuMax", "memoryMax", "pidsMax", "memorySwapMax", "cgroupCleanup", "isolation",
        "profileStatus", "profileSha256", "provenanceGaps"
    ];

    public const string RefusalCode = "HWI0430";
    public const string AuthenticationNotEstablished = "AuthenticationNotEstablished";

    public static PrototypeLinuxRtlCandidateReceiptReadResultV2 Read(ReadOnlySpan<byte> receiptBytes,
        PrototypeLinuxRtlCandidateReceiptExpectedPinsV2? expected)
    {
        if (expected is null) return Refuse("Expected pins are required.");
        if (receiptBytes.Length is < 1 or > MaximumDocumentBytes)
            return Refuse("Receipt length is outside the 64 KiB bound.");
        if (!ValidExpected(expected, out string expectedError))
            return Refuse("Expected pins are invalid: " + expectedError);

        try
        {
            using JsonDocument document = JsonDocument.Parse(receiptBytes.ToArray(),
                new JsonDocumentOptions { MaxDepth = 8, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            JsonElement root = document.RootElement;
            CheckObject(root, ReceiptKeys, "receipt");

            Match(Text(root, "schema"), Schema, "schema");
            Match(Text(root, "qualification"), "CandidateOnly", "qualification");
            Match(Text(root, "requestedMode"), "Prototype", "requested mode");
            Match(Text(root, "effectiveMode"), "Prototype", "effective mode");
            string outputFile = Text(root, "outputFile"); Match(outputFile, "candidate.sv", "output file");
            string cleanup = Text(root, "cgroupCleanup"); Match(cleanup, "PopulatedZeroAndRemoved", "cgroup cleanup");
            string isolation = Text(root, "isolation"); Match(isolation, "cgroup-v2+bubblewrap", "isolation");
            string profileStatus = Text(root, "profileStatus"); Match(profileStatus, "Proposed", "profile status");
            int exitCode = Int(root, "exitCode", 0, 0);

            Match(Text(root, "runId"), expected.RunId, "run ID");
            Match(Hash(root, "requestSha256"), expected.RequestSha256, "request digest");
            Match(Hash(root, "invocationSha256"), expected.InvocationSha256, "invocation digest");
            Match(Hash(root, "sourceSha256"), expected.SourceSha256, "source digest");
            Match(Hash(root, "selectedSymbolSha256"), expected.SelectedSymbolSha256, "selected symbol digest");
            Match(Hash(root, "mlirSha256"), expected.MlirSha256, "MLIR digest");
            Match(Long(root, "mlirBytes", 1, MaximumMlirBytes), expected.MlirBytes, "MLIR length");
            Match(Hash(root, "toolchainPackageArchiveSha256"), expected.ToolchainPackageArchiveSha256, "toolchain archive digest");
            Match(Hash(root, "emitterSha256"), expected.EmitterSha256, "emitter digest");
            Match(Hash(root, "bubblewrapSha256"), expected.BubblewrapSha256, "bubblewrap digest");
            Match(Hash(root, "launcherSha256"), expected.LauncherSha256, "launcher digest");
            Match(Hash(root, "outputSha256"), expected.OutputSha256, "output digest");
            Match(Long(root, "outputBytes", 1, MaximumOutputBytes), expected.OutputBytes, "output length");
            Match(Hash(root, "stdoutSha256"), expected.StdoutSha256, "stdout digest");
            Match(Hash(root, "stderrSha256"), expected.StderrSha256, "stderr digest");
            Match(CgroupPath(root, "cgroupPath"), expected.CgroupPath, "cgroup path");
            string cpuMax = Budget(root, "cpuMax");
            string memoryMax = Budget(root, "memoryMax");
            string pidsMax = Budget(root, "pidsMax");
            string memorySwapMax = Budget(root, "memorySwapMax");
            ValidateCgroupBudgets(cpuMax, memoryMax, pidsMax, memorySwapMax);
            Match(cpuMax, expected.CpuMax, "CPU limit");
            Match(memoryMax, expected.MemoryMax, "memory limit");
            Match(pidsMax, expected.PidsMax, "PID limit");
            Match(memorySwapMax, expected.MemorySwapMax, "memory swap limit");
            Match(Hash(root, "profileSha256"), expected.ProfileSha256, "profile digest");
            string[] provenanceGaps = ReadGaps(root);
            MatchGaps(provenanceGaps, expected.ProvenanceGaps);

            PrototypeLinuxRtlCandidateReceiptParsedV2 result = new PrototypeLinuxRtlCandidateReceiptParsedV2(expected.RunId,
                expected.RequestSha256, expected.InvocationSha256, expected.SourceSha256,
                expected.SelectedSymbolSha256, expected.MlirSha256, expected.MlirBytes,
                expected.ToolchainPackageArchiveSha256, expected.EmitterSha256, expected.BubblewrapSha256,
                expected.LauncherSha256, outputFile, expected.OutputSha256, expected.OutputBytes,
                expected.StdoutSha256, expected.StderrSha256, exitCode, expected.CgroupPath, expected.CpuMax,
                expected.MemoryMax, expected.PidsMax, expected.MemorySwapMax, expected.ProfileSha256, provenanceGaps);
            return new(true, "CandidateOnly", "NotAdmitted", false, result, null, null);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or FormatException or OverflowException or KeyNotFoundException or InvalidOperationException or ArgumentException or NullReferenceException)
        {
            return Refuse(error is InvalidDataException ? error.Message : "Malformed receipt.");
        }
    }

    private static bool ValidExpected(PrototypeLinuxRtlCandidateReceiptExpectedPinsV2 value, out string error)
    {
        if (!Token(value.RunId, 128)) return Fail("run-id", out error);
        foreach (string digest in new[]
        {
            value.RequestSha256, value.InvocationSha256, value.SourceSha256, value.SelectedSymbolSha256,
            value.MlirSha256, value.ToolchainPackageArchiveSha256, value.EmitterSha256, value.BubblewrapSha256,
            value.LauncherSha256, value.OutputSha256, value.StdoutSha256, value.StderrSha256, value.ProfileSha256
        })
            if (!Digest(digest)) return Fail("digest", out error);
        if (value.MlirBytes is < 1 or > MaximumMlirBytes || value.OutputBytes is < 1 or > MaximumOutputBytes)
            return Fail("byte-bound", out error);
        if (!SafeCgroupPath(value.CgroupPath) || !SafeBudget(value.CpuMax) || !SafeBudget(value.MemoryMax) ||
            !SafeBudget(value.PidsMax) || !SafeBudget(value.MemorySwapMax))
            return Fail("isolation-value", out error);
        try { ValidateCgroupBudgets(value.CpuMax, value.MemoryMax, value.PidsMax, value.MemorySwapMax); }
        catch (InvalidDataException) { return Fail("cgroup-budget", out error); }
        if (value.ProvenanceGaps is null || value.ProvenanceGaps.Count is < 1 or > MaximumProvenanceGaps ||
            value.ProvenanceGaps.Any(gap => string.IsNullOrWhiteSpace(gap) || gap.Length > 256 || gap.Any(char.IsControl)) ||
            value.ProvenanceGaps.Distinct(StringComparer.Ordinal).Count() != value.ProvenanceGaps.Count)
            return Fail("provenance-gaps", out error);
        error = string.Empty;
        return true;
    }

    private static string[] ReadGaps(JsonElement root)
    {
        JsonElement value = Get(root, "provenanceGaps");
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > MaximumProvenanceGaps)
            throw new InvalidDataException("Invalid provenance gap count.");
        string[] gaps = value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
            ? item.GetString()! : throw new InvalidDataException("Invalid provenance gap." )).ToArray();
        if (gaps.Any(gap => string.IsNullOrWhiteSpace(gap) || gap.Length > 256 || gap.Any(char.IsControl)) ||
            gaps.Distinct(StringComparer.Ordinal).Count() != gaps.Length)
            throw new InvalidDataException("Invalid, duplicate or unbounded provenance gap.");
        return gaps;
    }

    private static string CgroupPath(JsonElement root, string name)
    {
        string value = Text(root, name, 4096);
        if (!SafeCgroupPath(value)) throw new InvalidDataException("Invalid cgroup path.");
        return value;
    }

    private static string Budget(JsonElement root, string name)
    {
        string value = Text(root, name);
        if (!SafeBudget(value)) throw new InvalidDataException("Invalid resource limit.");
        return value;
    }

    private static bool SafeCgroupPath(string? value)
    {
        const string prefix = "/sys/fs/cgroup/cw.slice/";
        if (value is null || value.Length is < 1 or > 4096 || !value.StartsWith(prefix, StringComparison.Ordinal) ||
            value.Contains('\\') || value.Contains(':') || value.Any(char.IsControl) ||
            value.Split('/').Any(part => part is "." or "..") || value.Contains("//", StringComparison.Ordinal) ||
            value.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '/' or '.' or '_' or '-')) ||
            value.EndsWith("/", StringComparison.Ordinal)) return false;
        return true;
    }

    private static bool SafeBudget(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(c => c is >= (char)0x20 and <= (char)0x7e);

    private static void ValidateCgroupBudgets(string cpuMax, string memoryMax, string pidsMax, string memorySwapMax)
    {
        string[] cpu = cpuMax.Split(' ', StringSplitOptions.None);
        if (cpuMax.Length > 64 || cpu.Length != 2 || !CanonicalPositiveLong(cpu[0], out long quota) || !CanonicalPositiveLong(cpu[1], out long period) ||
            quota is < 1_000 or > 100_000 || period is < 10_000 or > 1_000_000)
            throw new InvalidDataException("cpu.max does not match the bounded profile range.");
        if (memoryMax.Length > 32 || !CanonicalPositiveLong(memoryMax, out long memory) || memory is < 16_777_216 or > 2_147_483_648)
            throw new InvalidDataException("memory.max does not match the bounded profile range.");
        if (pidsMax.Length > 32 || !CanonicalPositiveLong(pidsMax, out long pids) || pids is < 1 or > 128)
            throw new InvalidDataException("pids.max does not match the bounded profile range.");
        if (memorySwapMax.Length > 32 || memorySwapMax != "0")
            throw new InvalidDataException("memory.swap.max must be zero.");
    }

    private static bool CanonicalPositiveLong(string value, out long parsed)
    {
        parsed = 0;
        return value.Length > 0 && value[0] is >= '1' and <= '9' &&
            value.All(character => character is >= '0' and <= '9') &&
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) && parsed > 0;
    }

    private static void CheckObject(JsonElement value, IReadOnlyList<string> required, string name)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException(name + ":object-required");
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
            if (!seen.Add(property.Name)) throw new InvalidDataException(name + ":duplicate:" + property.Name);
            else if (!required.Contains(property.Name, StringComparer.Ordinal)) throw new InvalidDataException(name + ":unknown:" + property.Name);
        if (seen.Count != required.Count) throw new InvalidDataException(name + ":missing-property");
    }

    private static JsonElement Get(JsonElement value, string name) => value.TryGetProperty(name, out JsonElement item)
        ? item : throw new InvalidDataException("Missing property: " + name);

    private static string Text(JsonElement value, string name, int maximumLength = 1024) => Get(value, name).ValueKind == JsonValueKind.String &&
        Get(value, name).GetString() is { Length: > 0 } text && text.Length <= maximumLength
            ? text : throw new InvalidDataException("Invalid text: " + name);

    private static string Hash(JsonElement value, string name)
    {
        string digest = Text(value, name);
        if (!Digest(digest)) throw new InvalidDataException("Invalid SHA-256: " + name);
        return digest;
    }

    private static int Int(JsonElement value, string name, int min, int max) =>
        Get(value, name).TryGetInt32(out int number) && number >= min && number <= max
            ? number : throw new InvalidDataException("Invalid integer: " + name);

    private static long Long(JsonElement value, string name, long min, long max) =>
        Get(value, name).TryGetInt64(out long number) && number >= min && number <= max
            ? number : throw new InvalidDataException("Invalid integer: " + name);

    private static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Token(string? value, int max) => value is { Length: > 0 } && value.Length <= max &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static void Match<T>(T actual, T expected, string field) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new InvalidDataException("Receipt mismatch: " + field);
    }

    private static void MatchGaps(IReadOnlyList<string> actual, IReadOnlyList<string> expected)
    {
        if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
            throw new InvalidDataException("Receipt mismatch: provenance gaps");
    }

    private static bool Fail(string value, out string error) { error = value; return false; }
    private static PrototypeLinuxRtlCandidateReceiptReadResultV2 Refuse(string error) =>
        new(false, null, "NotAdmitted", false, null, RefusalCode, error.Length <= 256 ? error : error[..256]);
}
