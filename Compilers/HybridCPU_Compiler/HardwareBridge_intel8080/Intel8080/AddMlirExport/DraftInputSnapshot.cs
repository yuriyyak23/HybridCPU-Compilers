using System.Security.Cryptography;
using System.Text.Json;

internal sealed record DraftInputPin(string Project, string Source, string Target, string Sha256, int Bytes);

/// <summary>Byte identity only; this does not authenticate the producer or its process boundary.</summary>
internal sealed class DraftInputSnapshot
{
    private static readonly string[] Required = ["Bus.cs", "Cpu.cs", "Flags.cs", "Memory.cs", "Ops.cs", "Registers.cs", "Utils.cs"];
    private readonly string _manifestPath;
    public string ManifestSha256 { get; }
    public IReadOnlyList<DraftInputPin> Inputs { get; }

    private DraftInputSnapshot(string path, string sha, IReadOnlyList<DraftInputPin> inputs)
        => (_manifestPath, ManifestSha256, Inputs) = (path, sha, inputs);

    public static DraftInputSnapshot Read(string manifestPath, IReadOnlyDictionary<string, string> bridgeSources)
    {
        string full = Path.GetFullPath(manifestPath);
        if (!Path.IsPathFullyQualified(manifestPath) || !Path.GetFileName(full).Equals("export-manifest.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected an absolute draft export-manifest.json path.");
        byte[] bytes = ReadBounded(full, 1024 * 1024);
        using JsonDocument doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        JsonElement root = doc.RootElement;
        UniqueProperties(root);
        if (root.GetProperty("schema").GetString() != "studio.local-source-export-draft/v1" ||
            root.GetProperty("status").GetString() != "ExportedDraft" || root.GetProperty("compiler").GetString() != "CompilerNotRun")
            throw new InvalidDataException("Unsupported draft manifest.");
        JsonElement files = root.GetProperty("Files");
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != Required.Length)
            throw new InvalidDataException("Expected seven exact source files.");
        var pins = new List<DraftInputPin>();
        string directory = Path.GetDirectoryName(full)!;
        foreach (JsonElement file in files.EnumerateArray())
        {
            UniqueProperties(file);
            string project = file.GetProperty("Project").GetString() ?? "";
            string source = file.GetProperty("Source").GetString() ?? "";
            string target = file.GetProperty("Target").GetString() ?? "";
            string sha = file.GetProperty("ExportSha256").GetString() ?? "";
            string originalSha = file.GetProperty("SourceSha256").GetString() ?? "";
            int length = file.GetProperty("Bytes").GetInt32();
            if (!project.Equals("emu8080.Core.csproj", StringComparison.OrdinalIgnoreCase) ||
                !Required.Contains(source, StringComparer.OrdinalIgnoreCase) ||
                pins.Any(x => x.Source.Equals(source, StringComparison.OrdinalIgnoreCase) || x.Target.Equals(target, StringComparison.OrdinalIgnoreCase)) ||
                target.Length != 74 || !target.StartsWith("source-", StringComparison.Ordinal) || !target.EndsWith(".cs", StringComparison.Ordinal) ||
                !target.AsSpan(7, 64).ToString().All(char.IsAsciiHexDigit) || length is < 1 or > 1024 * 1024 ||
                file.GetProperty("Extracted").GetBoolean() || sha.Length != 64 || !sha.All(char.IsAsciiHexDigit) ||
                !sha.Equals(originalSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid, extracted or ambiguous draft source.");
            byte[] sourceBytes = ReadBounded(Path.Combine(directory, target), 1024 * 1024);
            if (sourceBytes.Length != length || !Digest(sourceBytes).Equals(sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Draft source bytes differ from their declared identity.");
            if (bridgeSources.TryGetValue(source, out string? bridgePath) &&
                !Digest(ReadBounded(bridgePath, 1024 * 1024)).Equals(sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Draft and selected Bridge source bytes differ.");
            pins.Add(new(project, source, target, sha.ToLowerInvariant(), length));
        }
        if (bridgeSources.Count != 3 || !new[] { "Ops.cs", "Flags.cs", "Utils.cs" }.All(bridgeSources.ContainsKey))
            throw new InvalidDataException("Bridge ADD inputs are incomplete.");
        return new(full, Digest(bytes), pins.OrderBy(x => x.Source, StringComparer.Ordinal).ToArray());
    }

    public void RequireUnchanged(IReadOnlyDictionary<string, string> bridgeSources)
    {
        DraftInputSnapshot again = Read(_manifestPath, bridgeSources);
        if (again.ManifestSha256 != ManifestSha256 || !again.Inputs.SequenceEqual(Inputs))
            throw new InvalidDataException("Draft changed during candidate publication.");
    }

    private static byte[] ReadBounded(string path, int limit)
    {
        for (string? p = path; p is not null; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked path refused.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 || stream.Length > limit) throw new InvalidDataException("Input size is outside bounds.");
        byte[] data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new IOException("Input changed while reading.");
        return data;
    }

    private static void UniqueProperties(JsonElement obj)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (obj.ValueKind != JsonValueKind.Object || obj.EnumerateObject().Any(p => !names.Add(p.Name)))
            throw new InvalidDataException("Invalid object or duplicate property.");
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
