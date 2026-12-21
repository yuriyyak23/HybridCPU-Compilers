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
        string ResponseSha256, Input[] Inputs, Callback[] Callbacks)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? Actions { get; init; }
    }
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
    private readonly Payload scope;
    private Node? matched;

    // Each registered output slot is visited once, even when disabled or
    // empty. Only a balanced Enter/Return pair denotes an invocation.
    private static void CheckActions(Node node, CancellationToken token)
    {
        if (node.Actions is not { Length: <= 65536 } rows || node.Callbacks.Length > 4096)
            throw Invalid("action budget");
        int next = 0, outstanding = 0, active = -1, activeSlot = -1, firstEntry = -1;
        string? activeKind = null;
        var counts = new int[node.Callbacks.Length];
        var visited = new HashSet<(int, int)>();
        var sourceResults = new HashSet<int>();
        int index = 0;
        (int Generator, int Slot, string Kind, string State) Read()
        {
            token.ThrowIfCancellationRequested();
            if (index >= rows.Length || rows[index++] is not { Length: > 0 and <= 96 } row)
                throw Invalid("incomplete action");
            string[] parts = row.Split(':');
            static int Number(string text) => text.Length is > 0 and <= 5 && text.All(char.IsAsciiDigit) &&
                (text.Length == 1 || text[0] != '0') ? int.Parse(text, System.Globalization.CultureInfo.InvariantCulture)
                : throw Invalid("action ordinal");
            if (parts.Length != 4) throw Invalid("action fields");
            return (Number(parts[0]), Number(parts[1]), parts[2], parts[3]);
        }
        while (index < rows.Length)
        {
            var (g, slot, kind, state) = Read();
            if (g >= counts.Length) throw Invalid("action generator");
            if (kind == "Initialize")
            {
                if (active >= 0 || g != next++ || slot != 0 || state != "Enter" ||
                    Read() != (g, 0, kind, "Return")) throw Invalid("initialization");
                var registered = Read();
                if (registered.Generator != g || registered.Kind != kind || registered.State != "Registered" ||
                    registered.Slot > 4096 || (outstanding += registered.Slot) > 65536)
                    throw Invalid("output registration");
                counts[g] = registered.Slot;
                continue;
            }
            if (slot < 1 || slot > counts[g] || kind is not ("PostInit" or "PreCompilation" or "Source" or "Implementation" or "Host"))
                throw Invalid("output slot");
            if (active < 0)
            {
                if (!visited.Add((g, slot))) throw Invalid("duplicate output slot");
                outstanding--;
                if (state == "Disabled") continue;
                if (state != "Open") throw Invalid("output boundary");
                (active, activeSlot, activeKind) = (g, slot, kind);
                firstEntry = index;
                if (kind == "PostInit" && (Read() != (g, slot, kind, "Enter") ||
                    Read() != (g, slot, kind, "Return"))) throw Invalid("post-init");
                if (kind == "PostInit") sourceResults.Add(g);
                continue;
            }
            if ((g, slot, kind) != (active, activeSlot, activeKind)) throw Invalid("interleaved output");
            if (state == "Close") { active = -1; continue; }
            if (kind == "PostInit") throw Invalid("duplicate post-init");
            if (state is "CachedTable" or "CachedNode")
            {
                // A whole-table hit bypasses enumeration, so it cannot also
                // have executed a fresh action for an entry in this slot.
                if (index != firstEntry + 1 || Read() != (g, slot, kind, "Close"))
                    throw Invalid("mixed table reuse and execution");
                active = -1;
                if (kind != "Host") sourceResults.Add(g);
                continue;
            }
            if (state == "Enter")
            {
                if (Read() != (g, slot, kind, "Return")) throw Invalid("incomplete call");
            }
            else if (state == "Removed") continue;
            else if (state != "CachedEntry") throw Invalid("action state");
            if (kind != "Host") sourceResults.Add(g);
        }
        if (active >= 0 || next != counts.Length || outstanding != 0) throw Invalid("missing generator actions");
        for (int i = 0; i < counts.Length; i++)
            if (node.Callbacks[i] is not { } callback || callback.Outputs.Length != 0 && !sourceResults.Contains(i))
                throw Invalid("outputs without production or reuse");
    }

    private readonly Dictionary<int, string> eventDigests = new();
    internal void ReviewEvents(byte[] runtime, CancellationToken token = default)
    {
        using var doc = JsonDocument.Parse(runtime, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
        var root = doc.RootElement;
        bool measured = scope.Schema == "hardwarebridge/compiler-witness/v2";
        if (root.GetProperty("schema").GetString() != (measured ? "hardwarebridge/windows-etw-runtime/v3" : "hardwarebridge/windows-etw-runtime/v2") ||
            root.TryGetProperty("generatorEvents", out var events) != measured) throw Invalid("runtime profile");
        if (!measured) return;
        if (events.GetArrayLength() is < 2 or > 131072 || root.GetProperty("droppedEvents").GetInt32() != 0 ||
            root.GetProperty("header").GetProperty("attemptId").GetGuid() != scope.AttemptId ||
            root.GetProperty("processes").GetArrayLength() is < 1 or > 512) throw Invalid("event scope");
        var processes = root.GetProperty("processes").EnumerateArray().ToDictionary(p => p.GetProperty("pid").GetInt32());
        var byPid = nodes.Values.ToDictionary(n => n.ChildPid);
        var positions = new Dictionary<int, int>();
        var previous = new Dictionary<int, DateTimeOffset>();
        foreach (var node in byPid.Values)
        {
            CheckActions(node, token);
            if (!processes.TryGetValue(node.ChildPid, out var process) ||
                process.GetProperty("key").GetUInt64() != node.ChildProcessKey) throw Invalid("event process");
            previous[node.ChildPid] = process.GetProperty("start").GetDateTimeOffset();
        }
        foreach (var row in events.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            int pid = row.GetProperty("pid").GetInt32();
            int seq = positions.GetValueOrDefault(pid);
            var time = row.GetProperty("time").GetDateTimeOffset();
            if (!byPid.TryGetValue(pid, out var node) || row.EnumerateObject().Count() != 4 ||
                row.GetProperty("sequence").GetInt32() != seq || time.Offset != TimeSpan.Zero ||
                time < previous[pid] || time > processes[pid].GetProperty("end").GetDateTimeOffset() ||
                row.GetProperty("text").GetString() is not { Length: > 0 and <= 96 } text)
                throw Invalid("event sequence or lifetime");
            previous[pid] = time;
            positions[pid] = seq + 1;
            if (seq == node.Actions!.Length + 1)
            {
                if (text.Length != 68 || !text.StartsWith("end:", StringComparison.Ordinal)) throw Invalid("end event");
                eventDigests.Add(pid, text[4..]);
            }
            else if (seq > node.Actions.Length || text != (seq == 0 ? "start" : node.Actions[seq - 1]))
                throw Invalid("action diverges from ETW");
        }
        if (eventDigests.Count != nodes.Count) throw Invalid("incomplete event streams");
    }

    // HC emits one payload per process. Project the authenticated aggregate
    // back to that exact shape, retaining input, callback and hint ordering.
    internal void CheckLaunchDigest(string? digest)
    {
        if (matched is null || digest is not { Length: 64 }) throw Invalid("missing HC node");
        if (matched.Actions is not null && (!eventDigests.Remove(matched.ChildPid, out var end) || end != digest))
            throw Invalid("ETW completion digest");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(scope with { Nodes = [matched] }, Wire);
        if (bytes.Length > 12 * 1024 * 1024 - 2048 ||
            Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest) throw Invalid("HC node bytes");
    }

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
        scope = payload with { Nodes = [] };
        if (payload.Schema is not ("hardwarebridge/compiler-witness/v1" or "hardwarebridge/compiler-witness/v2") || payload.AttemptId != attempt ||
            payload.NonceSha256 != nonce || payload.BuildRunId != run || payload.CompilerSha256 != compiler ||
            payload.Nodes.Length is < 1 or > 65) throw Invalid("scope");
        foreach (var node in payload.Nodes)
            if (node is null || (node.Actions is not null) != (payload.Schema == "hardwarebridge/compiler-witness/v2") ||
                node.NodeKey.Length is < 1 or > 4096 || !nodes.TryAdd(node.NodeKey, node))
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
        matched = node;
    }

    internal void Finish()
    {
        if (nodes.Count != 0 || eventDigests.Count != 0) throw Invalid("unassigned nodes or events");
    }
}
