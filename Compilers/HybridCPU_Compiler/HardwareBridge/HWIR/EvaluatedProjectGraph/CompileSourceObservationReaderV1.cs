using System.Security.Cryptography;
using System.Text.Json;

// Fail-closed reader for the opt-in v1 compile byte observation sidecar.
// It binds the sidecar to the exact graph file bytes and does not infer Csc or generator facts.
internal static class CompileSourceObservationReaderV1
{
    private const int MaxSidecarBytes = 32 * 1024 * 1024;
    private const long MaxGraphBytes = 128L * 1024 * 1024;

    public static int Run(string[] args)
    {
        try
        {
            if (args.Length != 2 || !Path.IsPathFullyQualified(args[0]) || !Path.IsPathFullyQualified(args[1]))
                throw new ArgumentException("Usage: validate-compile-source-observations-v1 <sidecar.json> <graph.json>");
            Validate(Path.GetFullPath(args[0]), Path.GetFullPath(args[1]));
            Console.WriteLine("Validated compile-source observation v1 against exact graph bytes.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or JsonException or FormatException or OverflowException)
        {
            Console.Error.WriteLine("REFUSED: " + ex.Message);
            return 2;
        }
    }

    private static void Validate(string sidecarPath, string graphPath)
    {
        FileInfo sidecarInfo = new FileInfo(sidecarPath);
        FileInfo graphInfo = new FileInfo(graphPath);
        if (!sidecarInfo.Exists || sidecarInfo.Length is < 1 or > MaxSidecarBytes ||
            !graphInfo.Exists || graphInfo.Length is < 1 or > MaxGraphBytes)
            throw new InvalidDataException("Sidecar or graph is missing or outside size limits.");
        byte[] graph = File.ReadAllBytes(graphPath);
        byte[] bytes = File.ReadAllBytes(sidecarPath);
        using JsonDocument graphDoc = JsonDocument.Parse(graph, new JsonDocumentOptions { MaxDepth = 64, CommentHandling = JsonCommentHandling.Disallow });
        JsonElement graphRoot = graphDoc.RootElement;
        if (graphRoot.ValueKind != JsonValueKind.Object || !graphRoot.TryGetProperty("schema", out JsonElement graphSchema) ||
            graphSchema.ValueKind != JsonValueKind.String || graphSchema.GetString() != "hardwarebridge.evaluated-project-graph/v2" ||
            !graphRoot.TryGetProperty("nodes", out JsonElement graphNodes) || graphNodes.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Supplied graph is not a valid evaluated-project-graph/v2 document.");
        using JsonDocument doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, CommentHandling = JsonCommentHandling.Disallow });
        JsonElement root = doc.RootElement;
        Exact(root, "schema", "disposition", "graphPath", "graphByteLength", "graphSha256", "nodes", "scope");
        if (String(root, "schema") != "hardwarebridge.compile-source-observations/v1")
            throw new InvalidDataException("Unsupported compile-source observation schema version.");
        if (String(root, "disposition") != "unqualified-source-byte-observation")
            throw new InvalidDataException("Unsupported compile-source observation disposition.");
        if (!Path.GetFullPath(String(root, "graphPath")).Equals(graphPath, StringComparison.OrdinalIgnoreCase) ||
            Int64(root, "graphByteLength") != graph.LongLength ||
            !String(root, "graphSha256").Equals(Convert.ToHexString(SHA256.HashData(graph)).ToLowerInvariant(), StringComparison.Ordinal))
            throw new InvalidDataException("Sidecar does not bind the exact supplied graph path and bytes.");
        if (root.GetProperty("nodes").ValueKind != JsonValueKind.Array || root.GetProperty("nodes").GetArrayLength() > 100 ||
            graphNodes.GetArrayLength() != root.GetProperty("nodes").GetArrayLength())
            throw new InvalidDataException("Invalid sidecar nodes array.");
        Dictionary<string, JsonElement> graphById = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonElement graphNode in graphNodes.EnumerateArray())
        {
            string id = String(graphNode, "id");
            string project = String(graphNode, "project");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(project) ||
                !graphNode.TryGetProperty("compileFiles", out JsonElement files) || files.ValueKind != JsonValueKind.Array ||
                !graphById.TryAdd(id, graphNode))
                throw new InvalidDataException("Invalid or duplicate graph node identity.");
        }
        HashSet<string> seenNodeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement node in root.GetProperty("nodes").EnumerateArray())
        {
            Exact(node, "id", "project", "compileFiles");
            string id = String(node, "id"), project = String(node, "project");
            if (!seenNodeIds.Add(id) || !graphById.TryGetValue(id, out JsonElement graphNode) || String(graphNode, "project") != project)
                throw new InvalidDataException("Sidecar node identity does not match the supplied graph.");
            JsonElement files = node.GetProperty("compileFiles");
            if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > 20_000 ||
                !graphNode.TryGetProperty("compileFiles", out JsonElement graphFiles) || graphFiles.ValueKind != JsonValueKind.Array ||
                graphFiles.GetArrayLength() != files.GetArrayLength())
                throw new InvalidDataException("Invalid compileFiles array.");
            int index = 0;
            foreach (JsonElement file in files.EnumerateArray())
            {
                Exact(file, "path", "order", "status", "reason", "byteLength", "sha256");
                string path = String(file, "path");
                if (!Path.IsPathFullyQualified(path) || Int64(file, "order") != index ||
                    graphFiles[index].ValueKind != JsonValueKind.String ||
                    !Path.GetFullPath(path).Equals(Path.GetFullPath(graphFiles[index].GetString()!), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Sidecar Compile path or order does not match the supplied graph.");
                string status = String(file, "status");
                JsonElement length = file.GetProperty("byteLength"), hash = file.GetProperty("sha256"), reason = file.GetProperty("reason");
                if (status == "Observed")
                {
                    if (length.ValueKind != JsonValueKind.Number || !length.TryGetInt64(out long n) || n < 0 || n > MaxGraphBytes ||
                        hash.ValueKind != JsonValueKind.String || !IsSha256(hash.GetString()!) || reason.ValueKind != JsonValueKind.Null)
                        throw new InvalidDataException("Invalid observed source byte identity.");
                    byte[] sourceBytes;
                    try { sourceBytes = File.ReadAllBytes(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { throw new InvalidDataException("Observed source bytes are no longer readable.", ex); }
                    if (sourceBytes.LongLength != n || !Convert.ToHexString(SHA256.HashData(sourceBytes)).Equals(hash.GetString(), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Observed source bytes do not match the sidecar identity.");
                }
                else if (status == "EvidenceUnavailable")
                {
                    if (length.ValueKind != JsonValueKind.Null || hash.ValueKind != JsonValueKind.Null || reason.ValueKind != JsonValueKind.String ||
                        reason.GetString() is not ("file-missing" or "source-read-failed" or "source-exceeds-128MiB"))
                        throw new InvalidDataException("Invalid unavailable-source record.");
                }
                else throw new InvalidDataException("Unsupported source observation status.");
                index++;
            }
        }
    }

    private static void Exact(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Count() != names.Length ||
            names.Any(name => !element.TryGetProperty(name, out _)))
            throw new InvalidDataException("Unexpected or missing sidecar fields.");
    }
    private static string String(JsonElement element, string name) => element.GetProperty(name).ValueKind == JsonValueKind.String
        ? element.GetProperty(name).GetString()! : throw new InvalidDataException("Invalid " + name + ".");
    private static long Int64(JsonElement element, string name) => element.GetProperty(name).TryGetInt64(out long value)
        ? value : throw new InvalidDataException("Invalid " + name + ".");
    private static bool IsSha256(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
