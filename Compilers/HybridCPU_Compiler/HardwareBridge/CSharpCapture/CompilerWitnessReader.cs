using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

// Verification of an independent compiler-side measurement. ETW range coverage
// and generated output files are separate observations, never a signing source.
internal sealed class CompilerWitnessReader
{
    private sealed record Envelope(byte[] PublicKey, byte[] Payload, byte[] Signature);
    private sealed record Payload(string Schema, Guid AttemptId, string NonceSha256, string BuildRunId,
        string CompilerSha256, Node[] Nodes);
    private sealed record Node(string NodeKey, ulong ChildProcessKey, int ChildPid, long ChildCreated,
        string ResponseSha256, Input[] Inputs, Callback[] Callbacks);
    private sealed record Input(string Kind, string RelativePath, string Sha256, long ByteLength);
    private sealed record Callback(string AnalyzerSha256, string GeneratorTypeIdentity, Output[] Outputs);
    private sealed record Output(string HintName, string Sha256, long ByteLength);
    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 12
    };
    private static InvalidDataException Invalid(string detail) =>
        new("CWHLS3011: compiler witness mismatch: " + detail);
    private readonly Dictionary<string, Node> nodes = new(StringComparer.Ordinal);

    internal CompilerWitnessReader(byte[] bytes, string keyPin, string observerKeyPin, Guid attempt,
        string nonce, string run, string compiler)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(bytes, Wire) ?? throw Invalid("envelope");
        if (envelope.Payload.Length is < 2 or > 12 * 1024 * 1024 || envelope.PublicKey.Length is < 1 or > 1024 ||
            envelope.Signature.Length != 64 || keyPin == observerKeyPin ||
            Convert.ToHexStringLower(SHA256.HashData(envelope.PublicKey)) != keyPin)
            throw Invalid("independent key or size");
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(envelope.PublicKey, out int used);
        if (used != envelope.PublicKey.Length || verifier.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            !verifier.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(envelope.PublicKey) ||
            !verifier.VerifyData(envelope.Payload, envelope.Signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw Invalid("signature");
        var payload = JsonSerializer.Deserialize<Payload>(envelope.Payload, Wire) ?? throw Invalid("payload");
        if (payload.Schema != "hardwarebridge/compiler-witness/v1" || payload.AttemptId != attempt ||
            payload.NonceSha256 != nonce || payload.BuildRunId != run || payload.CompilerSha256 != compiler ||
            payload.Nodes.Length is < 1 or > 65) throw Invalid("scope");
        foreach (var node in payload.Nodes)
            if (node is null || node.NodeKey.Length is < 1 or > 4096 || !nodes.TryAdd(node.NodeKey, node))
                throw Invalid("node");
    }

    internal void Match(string key, string response, JsonElement observation, JsonElement generated,
        JsonElement project, CancellationToken token)
    {
        var child = observation.GetProperty("child");
        var inputs = observation.GetProperty("inputs");
        if (!nodes.Remove(key, out var node) || node.ResponseSha256 != response ||
            node.ChildProcessKey != child.GetProperty("processKey").GetUInt64() ||
            node.ChildPid != child.GetProperty("pid").GetInt32() ||
            node.ChildCreated != child.GetProperty("creationFileTimeUtc").GetInt64() ||
            node.Inputs.Length is < 2 or > 256 || node.Inputs.Length != inputs.GetArrayLength() ||
            node.Callbacks.Length > 4096) throw Invalid("process or counts");
        Dictionary<string, Input> consumed = new(StringComparer.Ordinal);
        HashSet<string> analyzers = new(StringComparer.Ordinal);
        foreach (var item in node.Inputs)
        {
            token.ThrowIfCancellationRequested();
            if (item is null || !consumed.TryAdd(item.RelativePath, item)) throw Invalid("duplicate consumed file");
            if (item.Kind == "analyzer") analyzers.Add(item.Sha256);
        }
        foreach (var row in inputs.EnumerateArray())
        {
            string path = row.GetProperty("relativePath").GetString()!.Replace('\\', '/');
            if (!consumed.Remove(path, out var actual) || actual.Kind != row.GetProperty("kind").GetString() ||
                actual.Sha256 != row.GetProperty("sha256").GetString() ||
                actual.ByteLength != row.GetProperty("byteLength").GetInt64()) throw Invalid("consumed bytes");
        }
        Dictionary<string, Output> outputs = new(StringComparer.Ordinal);
        Dictionary<string, string> identities = new(StringComparer.Ordinal);
        if (analyzers.Count != 0 && node.Callbacks.Length == 0) throw Invalid("missing generator callbacks");
        foreach (var callback in node.Callbacks)
        {
            token.ThrowIfCancellationRequested();
            if (callback is null || !analyzers.Contains(callback.AnalyzerSha256) ||
                callback.GeneratorTypeIdentity.Length is < 1 or > 1024 ||
                !identities.TryAdd(callback.GeneratorTypeIdentity, callback.AnalyzerSha256)) throw Invalid("generator identity");
            string[] identity = callback.GeneratorTypeIdentity.Split("::", StringSplitOptions.None);
            if (identity.Length != 2 || identity.Any(s => string.IsNullOrWhiteSpace(s) ||
                s is "." or ".." || s.IndexOfAny(['/', '\\', ':']) >= 0 || s.Any(char.IsControl)))
                throw Invalid("generator type");
            foreach (var output in callback.Outputs)
            {
                if (output is null || output.HintName.Length is < 1 or > 1024 ||
                    output.HintName.Contains('\\') || output.HintName.Contains(':') || output.HintName.Any(char.IsControl) ||
                    output.HintName.Split('/').Any(s => s is "" or "." or "..") ||
                    output.ByteLength is < 0 or > 2 * 1024 * 1024 || outputs.Count >= 4096 ||
                    !outputs.TryAdd(identity[0] + "/" + identity[1] + "/" + output.HintName, output))
                    throw Invalid("callback output");
            }
        }
        // A matching hint and file digest alone do not identify the assembly
        // that executed the generator. Bind each output to its frozen origin.
        int expectedOutputs = 0;
        if (project.TryGetProperty("generatedSources", out var sources))
        {
            foreach (var source in sources.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string identity = source.GetProperty("generatorTypeIdentity").GetString() ?? throw Invalid("type");
                string path = identity.Replace("::", "/", StringComparison.Ordinal) + "/" +
                    source.GetProperty("hintName").GetString();
                if (!identities.TryGetValue(identity, out string? analyzer) ||
                    analyzer != source.GetProperty("analyzerSha256").GetString() ||
                    !outputs.TryGetValue(path, out var output) || output.Sha256 != source.GetProperty("sha256").GetString())
                    throw Invalid("frozen generator origin");
                expectedOutputs++;
            }
        }
        if (outputs.Count != expectedOutputs) throw Invalid("frozen output count");
        foreach (var file in generated.GetProperty("files").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (!outputs.Remove(file.GetProperty("path").GetString()!.Replace('\\', '/'), out var output) ||
                output.ByteLength != file.GetProperty("bytes").GetInt64() ||
                output.Sha256 != file.GetProperty("sha256").GetString()) throw Invalid("generated bytes");
        }
        if (outputs.Count != 0) throw Invalid("unassigned outputs");
    }

    internal void Finish()
    {
        if (nodes.Count != 0) throw Invalid("unassigned nodes");
    }
}
