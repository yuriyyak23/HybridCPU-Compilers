using System.Security.Cryptography;
using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Collects observations from a qualified compiler hook. The caller owns hook
/// authentication and process identity. This object cannot establish either.</summary>
public sealed class CompilerWitnessCaptureV1
{
    private readonly object gate = new();
    private readonly Guid attemptId;
    private readonly string nonceSha256;
    private readonly string buildRunId;
    private readonly string compilerSha256;
    private readonly Dictionary<string, Node> nodes = new(StringComparer.Ordinal);
    private long estimatedPayloadBytes = 1024;
    private bool finished;

    private sealed record Input(string Kind, string RelativePath, string Sha256, int ByteLength);
    private sealed record Output(string HintName, string Sha256, int ByteLength);
    private sealed class Callback(string analyzerSha256, string generatorTypeIdentity)
    {
        internal string AnalyzerSha256 { get; } = analyzerSha256;
        internal string GeneratorTypeIdentity { get; } = generatorTypeIdentity;
        internal List<Output> Outputs { get; } = [];
        internal bool Complete { get; set; }
    }
    private sealed class Node(string nodeKey, ulong childProcessKey, int childPid, long childCreated, string responseSha256)
    {
        internal string NodeKey { get; } = nodeKey;
        internal ulong ChildProcessKey { get; } = childProcessKey;
        internal int ChildPid { get; } = childPid;
        internal long ChildCreated { get; } = childCreated;
        internal string ResponseSha256 { get; } = responseSha256;
        internal List<Input> Inputs { get; } = [];
        internal List<Callback> Callbacks { get; } = [];
        internal long InputBytes { get; set; }
        internal int OutputCount { get; set; }
        internal bool Complete { get; set; }
    }

    public CompilerWitnessCaptureV1(Guid attemptId, string nonceSha256, string buildRunId, string compilerSha256)
    {
        if (attemptId == Guid.Empty) throw new ArgumentException("Missing attempt identity.", nameof(attemptId));
        this.attemptId = attemptId;
        this.nonceSha256 = Pin(nonceSha256);
        this.buildRunId = Text(buildRunId, 128);
        this.compilerSha256 = Pin(compilerSha256);
    }

    public void BeginNode(string nodeKey, ulong childProcessKey, int childPid, long childCreated,
        string responseSha256, CancellationToken token = default)
    {
        lock (gate)
        {
            CheckActive(token);
            nodeKey = Text(nodeKey, 256);
            if (nodes.Count >= 65 || childProcessKey == 0 || childPid <= 0 || childCreated <= 0 ||
                nodes.Values.Any(node => node.ChildProcessKey == childProcessKey) ||
                nodes.ContainsKey(nodeKey))
                throw new InvalidDataException("Invalid or duplicate compiler node.");
            Node node = new(nodeKey, childProcessKey, childPid, childCreated, Pin(responseSha256));
            Reserve(new { nodeKey, childProcessKey, childPid, childCreated, responseSha256, inputs = Array.Empty<int>(), callbacks = Array.Empty<int>() });
            nodes.Add(nodeKey, node);
        }
    }

    /// <summary>Call with the actual bytes delivered to the compiler, including response bytes.
    /// A single complete byte buffer per input is required.</summary>
    public void ObserveInput(string nodeKey, string kind, string relativePath, ReadOnlySpan<byte> bytes,
        CancellationToken token = default)
    {
        lock (gate)
        {
            Node node = ActiveNode(nodeKey, token);
            kind = Text(kind, 64);
            relativePath = Text(relativePath, 4096);
            if (relativePath.Contains('\\') || relativePath.Contains(':') ||
                relativePath.Split('/').Any(part => part is "" or "." or "..") ||
                kind is not ("source" or "responseFile" or "metadataReference" or "analyzer" or "analyzerDependency" or
                    "additionalFile" or "embeddedFile" or "analyzerConfig") ||
                bytes.Length is < 1 or > 64 * 1024 * 1024 || node.InputBytes + bytes.Length > 128 * 1024 * 1024 ||
                node.Inputs.Count >= 256 || node.Inputs.Any(input => string.Equals(input.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid or duplicate compiler input.");
            Input input = new(kind, relativePath, Hash(bytes), bytes.Length);
            Reserve(new { kind, relativePath, sha256 = input.Sha256, byteLength = bytes.Length });
            node.Inputs.Add(input);
            node.InputBytes += bytes.Length;
        }
    }

    public void BeginGenerator(string nodeKey, string analyzerSha256, string generatorTypeIdentity,
        CancellationToken token = default)
    {
        lock (gate)
        {
            Node node = ActiveNode(nodeKey, token);
            analyzerSha256 = Pin(analyzerSha256);
            generatorTypeIdentity = Text(generatorTypeIdentity, 1024);
            string[] identity = generatorTypeIdentity.Split("::", StringSplitOptions.None);
            if (identity.Length != 2 || identity.Any(string.IsNullOrWhiteSpace) ||
                generatorTypeIdentity.IndexOfAny(['/', '\\']) >= 0 || node.Callbacks.Count >= 4096 ||
                identity.Any(part => part is "." or ".." || part.Contains(':')) ||
                node.Callbacks.Any(callback => callback.GeneratorTypeIdentity == generatorTypeIdentity))
                throw new InvalidDataException("Invalid or duplicate generator callback.");
            Reserve(new { analyzerSha256, generatorTypeIdentity, outputs = Array.Empty<int>() });
            node.Callbacks.Add(new Callback(analyzerSha256, generatorTypeIdentity));
        }
    }

    public void ObserveGeneratedOutput(string nodeKey, string analyzerSha256, string generatorTypeIdentity,
        string hintName, ReadOnlySpan<byte> bytes, CancellationToken token = default)
    {
        lock (gate)
        {
            Node node = ActiveNode(nodeKey, token);
            Callback callback = ActiveCallback(node, analyzerSha256, generatorTypeIdentity);
            hintName = Text(hintName, 1024);
            if (hintName.Contains('\\') || hintName.Contains(':') || hintName.Split('/').Any(s => s is "" or "." or "..") ||
                bytes.Length > 2 * 1024 * 1024 || node.OutputCount >= 4096 ||
                callback.Outputs.Any(output => output.HintName == hintName))
                throw new InvalidDataException("Invalid or duplicate generated output.");
            Output output = new(hintName, Hash(bytes), bytes.Length);
            Reserve(new { hintName, sha256 = output.Sha256, byteLength = bytes.Length });
            callback.Outputs.Add(output);
            node.OutputCount++;
        }
    }

    /// <summary>Call only after the actual generator callback returns successfully,
    /// including when it returns zero outputs.</summary>
    public void CompleteGenerator(string nodeKey, string analyzerSha256, string generatorTypeIdentity,
        CancellationToken token = default)
    {
        lock (gate) ActiveCallback(ActiveNode(nodeKey, token), analyzerSha256, generatorTypeIdentity).Complete = true;
    }

    public void CompleteNode(string nodeKey, CancellationToken token = default)
    {
        lock (gate)
        {
            Node node = ActiveNode(nodeKey, token);
            var analyzers = node.Inputs.Where(input => input.Kind == "analyzer").Select(input => input.Sha256).ToHashSet();
            if (analyzers.Count != 0 && node.Callbacks.Count == 0 ||
                node.Callbacks.Any(callback => !analyzers.Contains(callback.AnalyzerSha256)))
                throw new InvalidDataException("Missing or unbound generator callback.");
            if (node.Inputs.Count < 2 || node.Inputs.Count(input => input.Kind == "responseFile" &&
                    input.Sha256 == node.ResponseSha256) != 1 ||
                node.Inputs.Count(input => input.Kind == "responseFile") != 1 || node.Callbacks.Any(callback => !callback.Complete))
                throw new InvalidDataException("Compiler node has incomplete observations.");
            node.Complete = true;
        }
    }

    /// <summary>Returns unsigned UTF-8 bytes for an independent authority to sign.</summary>
    public byte[] Finish(CancellationToken token = default)
    {
        lock (gate)
        {
            CheckActive(token);
            if (nodes.Count == 0 || nodes.Values.Any(node => !node.Complete))
                throw new InvalidDataException("Compiler witness has incomplete nodes.");
            var payload = new
            {
                schema = "hardwarebridge/compiler-witness/v1", attemptId, nonceSha256, buildRunId, compilerSha256,
                nodes = nodes.Values.Select(node => new
                {
                    nodeKey = node.NodeKey, childProcessKey = node.ChildProcessKey, childPid = node.ChildPid,
                    childCreated = node.ChildCreated, responseSha256 = node.ResponseSha256,
                    inputs = node.Inputs.Select(input => new { kind = input.Kind, relativePath = input.RelativePath,
                        sha256 = input.Sha256, byteLength = input.ByteLength }),
                    callbacks = node.Callbacks.Select(callback => new { analyzerSha256 = callback.AnalyzerSha256,
                        generatorTypeIdentity = callback.GeneratorTypeIdentity,
                        outputs = callback.Outputs.Select(output => new { hintName = output.HintName,
                            sha256 = output.Sha256, byteLength = output.ByteLength }) })
                })
            };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            if (bytes.Length > 12 * 1024 * 1024 - 2048) throw new InvalidDataException("Compiler witness exceeds its byte budget.");
            token.ThrowIfCancellationRequested();
            finished = true;
            return bytes;
        }
    }

    /// <summary>Seal the finished measurements through the independently provisioned
    /// collector. The signer returns a 64-byte P1363 P-256 signature over the SHA-256
    /// digest passed to it. The signing key never enters the compiler payload.</summary>
    public byte[] FinishSigned(ReadOnlySpan<byte> publicKey, string expectedKeySha256,
        Func<ReadOnlyMemory<byte>, CancellationToken, byte[]> signDigest, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(signDigest);
        token.ThrowIfCancellationRequested();
        if (publicKey.Length is < 1 or > 1024) throw new InvalidDataException("Invalid collector key length.");
        byte[] key = publicKey.ToArray();
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(key, out int used);
        if (Hash(key) != Pin(expectedKeySha256) || used != key.Length ||
            verifier.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            !verifier.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key))
            throw new InvalidDataException("Unexpected compiler collector public key.");
        byte[] payload = Finish(token);
        byte[] signature = signDigest(SHA256.HashData(payload), token);
        token.ThrowIfCancellationRequested();
        if (signature is not { Length: 64 }) throw new InvalidDataException("Missing compiler witness signature.");
        signature = signature.ToArray();
        if (!verifier.VerifyData(payload, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("Invalid compiler witness signature.");
        byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(new { publicKey = key, payload, signature });
        if (envelope.Length > 16 * 1024 * 1024) throw new InvalidDataException("Compiler witness envelope exceeds budget.");
        token.ThrowIfCancellationRequested();
        return envelope;
    }

    private Node ActiveNode(string key, CancellationToken token)
    {
        CheckActive(token);
        if (!nodes.TryGetValue(key, out Node? node) || node.Complete)
            throw new InvalidDataException("Compiler node is absent or complete.");
        return node;
    }

    private static Callback ActiveCallback(Node node, string analyzer, string identity) =>
        node.Callbacks.SingleOrDefault(callback => callback.AnalyzerSha256 == analyzer &&
            callback.GeneratorTypeIdentity == identity && !callback.Complete)
        ?? throw new InvalidDataException("Generator callback is absent or complete.");

    private void CheckActive(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (finished) throw new InvalidOperationException("Compiler witness is already finished.");
    }

    private void Reserve<T>(T row)
    {
        int size = JsonSerializer.SerializeToUtf8Bytes(row).Length + 1;
        if (estimatedPayloadBytes + size > 12 * 1024 * 1024)
            throw new InvalidDataException("Compiler witness exceeds its byte budget.");
        estimatedPayloadBytes += size;
    }

    private static string Text(string value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl)
            ? value : throw new InvalidDataException("Invalid compiler witness text.");

    private static string Pin(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower)
        ? value : throw new InvalidDataException("Invalid compiler witness digest.");

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
