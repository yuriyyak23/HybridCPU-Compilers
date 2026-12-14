using System.Security.Cryptography;
using System.Text.Json;
using CscProjectTargetAnalyzerCrosswalkV2;

namespace Fixtures;

/// <summary>Reads one externally pinned Core run through the HardwareBridge diagnostic reader.</summary>
internal static class CurrentGetHighRun
{
    private const string ExpectedRunId = "20261211T025937615Z-8becdbf641654bb79180ffa9bec26827";
    private const string ExpectedManifestSha256 = "7a3113ac8af60de7d45f11e083c2ea4e3145f35d13e9cfe7c66e4923eb9c6163";
    private const int ExpectedManifestLength = 6379;
    private const string GetValueR3RunId = "20261211T123149282Z-98eb9a1c3b044d849bd0dabd57046b0f";
    private const string GetValueR3ManifestSha256 = "1d1ca9b9c9bb03e40e9012c9c4bcbbdf1b6969b755a6a43a661137f0c3fb16ac";
    private const int GetValueR3ManifestLength = 6379;
    private const int MaximumDocumentBytes = 32 * 1024 * 1024;
    private const int MaximumImageBytes = 64 * 1024 * 1024;
    private const long MaximumImageTotalBytes = 256L * 1024 * 1024;

    public static void Execute(string runRootArgument, bool getValueR3 = false)
    {
        string expectedRunId = getValueR3 ? GetValueR3RunId : ExpectedRunId;
        string expectedManifestSha256 = getValueR3 ? GetValueR3ManifestSha256 : ExpectedManifestSha256;
        int expectedManifestLength = getValueR3 ? GetValueR3ManifestLength : ExpectedManifestLength;
        if (!Path.IsPathFullyQualified(runRootArgument))
            throw new ArgumentException("Run root must be an absolute path.");
        string runRoot = Path.GetFullPath(runRootArgument);
        VerifyNoReparseAncestors(runRoot);

        byte[] manifestBytes = ReadBounded(runRoot, "run-manifest.json", MaximumDocumentBytes);
        Require(manifestBytes.Length == expectedManifestLength && Hash(manifestBytes) == expectedManifestSha256,
            "Run manifest differs from the external length/SHA pin.");
        using JsonDocument manifestDocument = Parse(manifestBytes, "run manifest");
        JsonElement manifest = manifestDocument.RootElement;
        Require(Text(manifest, "schema") == "circuitweave.8080-captured-run/v7" &&
            Text(manifest, "runId") == expectedRunId, "Run manifest schema or run ID differs from the selected external run pin.");

        PinnedBytes projectPin = Pin(manifest, "sdkProjectCapture");
        PinnedBytes targetPin = Pin(manifest, "cscTargetInputCapture");
        PinnedBytes cscPin = Pin(manifest, "cscInputs");
        PinnedBytes crosswalkPin = Pin(manifest, "cscAnalyzerCrosswalk");
        var documents = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["run-manifest.json"] = manifestBytes,
            [projectPin.Path] = ReadPinned(runRoot, projectPin),
            [targetPin.Path] = ReadPinned(runRoot, targetPin),
            [cscPin.Path] = ReadPinned(runRoot, cscPin),
            [crosswalkPin.Path] = ReadPinned(runRoot, crosswalkPin)
        };
        using JsonDocument targetDocument = Parse(documents[targetPin.Path], "target capture");
        JsonElement target = targetDocument.RootElement;
        var blobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long totalImageBytes = 0;

        void AddTargetImage(JsonElement row)
        {
            string capturedPath = Text(row, "capturedPath");
            long expectedLength = Long(row, "byteLength");
            Require(expectedLength is > 0 and <= MaximumImageBytes, "Target image length is outside the bound.");
            string targetImagePath = "csc-target-input-images/" + capturedPath;
            byte[] image = ReadBounded(runRoot, targetImagePath, MaximumImageBytes);
            Require(image.LongLength == expectedLength, "Target image length changed while loading.");
            totalImageBytes = checked(totalImageBytes + image.LongLength);
            Require(totalImageBytes <= MaximumImageTotalBytes, "Target image set exceeds the aggregate byte bound.");
            if (!blobs.TryAdd(capturedPath, image))
                throw new InvalidDataException("Duplicate captured image path in the target/Csc inventory.");
        }

        AddTargetImage(target.GetProperty("project"));
        foreach (JsonElement phase in target.GetProperty("targets").EnumerateArray())
            foreach (JsonElement item in phase.GetProperty("items").EnumerateArray())
                AddTargetImage(item);
        foreach (JsonElement root in target.GetProperty("cscInvocation").GetProperty("analyzerRoots").EnumerateArray())
            AddTargetImage(root);

        var pins = new Pins(expectedRunId, Text(target, "nodeKey"),
            new("run-manifest.json", manifestBytes.Length, expectedManifestSha256),
            projectPin, targetPin, cscPin, crosswalkPin);
        Require(Reader.TryRead(pins, documents, blobs, out Result? result, out string error),
            "Pinned run refused by the diagnostic reader: " + error);
        Require(result is
        {
            Qualification: "DiagnosticOnly",
            Admission: "NotAdmitted",
            DependencyClosure: "NotEstablished",
            Callbacks: "NotEstablished",
            AcceptedZeroOutput: "NotEstablished",
            ExistingCrosswalkStatus: "Refused",
            ExistingCrosswalkAccepted: false,
            ProjectEvaluatedRows: 2,
            FinalTargetAnalyzerRows: 10,
            CscRoots: 10
        }, "Fresh GetHigh result or diagnostic-only status differs from expectations.");
        Require(result!.Relations.Count == 10 &&
            result.Relations.Count(row => row.Relation == "MatchedAtProjectEvaluated") == 2 &&
            result.Relations.Count(row => row.Relation == "AbsentFromProjectEvaluatedButMatchedAtFinalTarget") == 8 &&
            result.Relations.All(row => row.FinalMultiplicity == 1),
            "Fresh GetHigh relation counts or final root multiplicity differ from expectations.");

        Console.WriteLine($"PASS actual {(getValueR3 ? "GetValue" : "GetHigh")} r3 reader-only join: run={expectedRunId}; project={result.ProjectEvaluatedRows}; final={result.FinalTargetAnalyzerRows}; csc={result.CscRoots}; relations={result.Relations.Count(row => row.Relation == "MatchedAtProjectEvaluated")} matched, {result.Relations.Count(row => row.Relation == "AbsentFromProjectEvaluatedButMatchedAtFinalTarget")} absent-at-project-evaluation; status=DiagnosticOnly/NotAdmitted; closure/callback/zero-output=NotEstablished.");
    }

    private static PinnedBytes Pin(JsonElement manifest, string property)
    {
        JsonElement artifact = manifest.GetProperty(property);
        return new(Text(artifact, "path"), Long(artifact, "bytes"), Text(artifact, "sha256"));
    }

    private static byte[] ReadPinned(string root, PinnedBytes pin)
    {
        byte[] bytes = ReadBounded(root, pin.Path, MaximumDocumentBytes);
        Require(bytes.LongLength == pin.Length && Hash(bytes) == pin.Sha256,
            "Manifest-linked artifact length/SHA differs from its pin: " + pin.Path);
        return bytes;
    }

    private static byte[] ReadBounded(string root, string relative, int maximumBytes)
    {
        string fullPath = ResolveWithin(root, relative);
        VerifyNoReparseAncestors(fullPath);
        using FileStream stream = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 || stream.Length > maximumBytes)
            throw new InvalidDataException("Input file is outside the byte bound: " + relative);
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || stream.Length != bytes.LongLength)
            throw new InvalidDataException("Input file changed while being read: " + relative);
        return bytes;
    }

    private static string ResolveWithin(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':') ||
            relative.Split(['/', '\\']).Any(part => part.Length == 0 || part is "." or ".."))
            throw new InvalidDataException("Unsafe relative input path: " + relative);
        string full = Path.GetFullPath(Path.Combine(root,
            relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Input path escapes the pinned run root: " + relative);
        return full;
    }

    private static void VerifyNoReparseAncestors(string path)
    {
        string? current = Path.GetFullPath(path);
        while (current is not null)
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Reparse point encountered in run path: " + current);
            }
            current = Directory.GetParent(current)?.FullName;
        }
    }

    private static JsonDocument Parse(byte[] bytes, string label)
    {
        JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        if (HasDuplicateProperties(document.RootElement))
        {
            document.Dispose();
            throw new InvalidDataException(label + " contains duplicate JSON properties.");
        }
        return document;
    }

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in element.EnumerateArray())
                if (HasDuplicateProperties(child)) return true;
        }
        return false;
    }

    private static string Text(JsonElement element, string property) =>
        element.GetProperty(property).GetString() ?? throw new InvalidDataException("Invalid string " + property);
    private static long Long(JsonElement element, string property) => element.GetProperty(property).GetInt64();
    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
