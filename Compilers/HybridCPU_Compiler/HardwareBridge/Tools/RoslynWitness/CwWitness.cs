using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;

namespace Microsoft.CodeAnalysis;

[EventSource(Name = "CircuitWeave-HC-Callbacks", Guid = "3b82631e-6633-4881-a32a-f9db6bc594e1")]
internal sealed class CompilerCallbackEvents : EventSource
{
    internal static readonly CompilerCallbackEvents Log = new();
    private CompilerCallbackEvents() : base(EventSourceSettings.ThrowOnEventWriteErrors) { }
    [Event(1, Level = EventLevel.Informational)]
    public void Observation(string value) => WriteEvent(1, value);
}

// Local single-node transport. The host supplies correlation, never authority.
internal static class CwWitness
{
    private sealed record Entry(string FullPath, string Kind, string RelativePath);
    private sealed record Request(Guid AttemptId, string NonceSha256, string BuildRunId,
        string NodeKey, ulong ChildProcessKey, string ResponseSha256, Entry[] Inputs);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Inputs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> Observed = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<Assembly, string> Assemblies = new();
    private static readonly Dictionary<string, string> Generators = new(StringComparer.Ordinal);
    private static CompilerWitnessCaptureV1? capture;
    private static string node = "", destination = "";
    private static bool failed;
    private static readonly List<string> Actions = new();
    [ThreadStatic] private static string? slotPrefix;

    private static void Emit(int sequence, string text)
    {
        var log = CompilerCallbackEvents.Log;
        if (!log.IsEnabled(EventLevel.Informational, EventKeywords.None))
            throw new InvalidDataException("HC callback observer unavailable.");
        log.Observation(FormattableString.Invariant($"{sequence}|{text}"));
    }

    internal static void Record(int generator, int slot, string kind, string state)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            if (generator < 0 || generator >= Generators.Count || slot < 0 || slot > 4096 ||
                Actions.Count >= 65536 || failed) throw new InvalidDataException("Invalid HC action scope.");
            string text = FormattableString.Invariant($"{generator}:{slot}:{kind}:{state}");
            Actions.Add(text);
            Emit(Actions.Count, text);
        }
    }

    internal static void OpenSlot(int generator, int slot, IncrementalGeneratorOutputKind kind)
    {
        if (!Enabled) return;
        if (slotPrefix != null) throw new InvalidDataException("Nested generator execution.");
        slotPrefix = FormattableString.Invariant($"{generator}:{slot}:{kind}:");
        Record(generator, slot, kind.ToString(), "Open");
    }

    internal static void Step(string state)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            if (slotPrefix == null || Actions.Count >= 65536 || failed)
                throw new InvalidDataException("Unscoped generator execution.");
            string text = slotPrefix + state;
            Actions.Add(text);
            Emit(Actions.Count, text);
            if (state == "Close") slotPrefix = null;
        }
    }

    internal static bool Enabled => capture != null;

    internal static void Start()
    {
        var path = Environment.GetEnvironmentVariable("CW_CSC_WITNESS_V1");
        if (path == null) return;
        if (!Path.IsPathFullyQualified(path) || Enabled) throw new InvalidDataException("Invalid witness request.");
        using var file = File.OpenRead(path);
        if (file.Length is < 1 or > 2097152) throw new InvalidDataException("Invalid request length.");
        var request = JsonSerializer.Deserialize<Request>(file, new JsonSerializerOptions {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
            RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 5
        }) ?? throw new InvalidDataException();
        if (request.Inputs.Length is < 2 or > 256) throw new InvalidDataException("Invalid input count.");
        foreach (var e in request.Inputs)
        {
            if (!Path.IsPathFullyQualified(e.FullPath)) throw new InvalidDataException("Absolute path required.");
            Inputs.Add(Path.GetFullPath(e.FullPath), e);
        }
        destination = path + ".unsigned.json";
        node = request.NodeKey;
        using var process = Process.GetCurrentProcess();
        if (!string.Equals(Path.GetFileName(Environment.ProcessPath), "csc.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Witness requires local csc.exe.");
        using var image = File.OpenRead(Environment.ProcessPath!);
        capture = new(request.AttemptId, request.NonceSha256, request.BuildRunId, Convert.ToHexStringLower(SHA256.HashData(image)));
        capture.BeginNode(node, request.ChildProcessKey, process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc(), request.ResponseSha256);
        Emit(0, "start");
    }

    // Takes ownership of stream. Caller owns the returned stream.
    internal static Stream Consume(string path, Stream stream, string kind)
    {
        if (!Enabled) return stream;
        try
        {
            using (stream)
            {
                if (!stream.CanSeek || stream.Position != 0 || stream.Length is < 1 or > 67108864)
                    throw new InvalidDataException("Unsupported compiler input.");
                var key = Path.GetFullPath(path);
                lock (Gate)
                {
                    if (!Inputs.TryGetValue(key, out var entry)) throw new InvalidDataException("Unmapped compiler input: " + key);
                    if (entry.Kind != kind && !(kind == "analyzer" && entry.Kind == "analyzerDependency"))
                        throw new InvalidDataException("Compiler input role mismatch: " + key);
                    var bytes = new byte[checked((int)stream.Length)];
                    stream.ReadExactly(bytes);
                    if (stream.ReadByte() != -1) throw new InvalidDataException("Input grew during read.");
                    var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (Observed.TryGetValue(key, out var prior))
                    {
                        if (hash != prior) throw new InvalidDataException("Input changed during compilation.");
                    }
                    else
                    {
                        capture!.ObserveInput(node, entry.Kind, entry.RelativePath, bytes);
                        Observed.Add(key, hash);
                    }
                    return new MemoryStream(bytes, writable: false);
                }
            }
        }
        catch { lock (Gate) failed = true; throw; }
    }

    internal static Assembly LoadAnalyzer(AssemblyLoadContext context, string path, Stream stream)
    {
        using var consumed = Consume(path, stream, "analyzer");
        var assembly = context.LoadFromStream(consumed);
        lock (Gate) Assemblies.Add(assembly, Observed[Path.GetFullPath(path)]);
        return assembly;
    }

    internal static string? BeginGenerator(ISourceGenerator generator)
    {
        if (!Enabled) return null;
        var type = generator.GetGeneratorType();
        var id = type.Assembly.GetName().Name + "::" + type.FullName;
        lock (Gate)
        {
            var hash = Assemblies[type.Assembly];
            capture!.BeginGenerator(node, hash, id);
            Generators.Add(id, hash);
            return id;
        }
    }

    internal static void EndGenerator(string? token, ImmutableArray<GeneratedSourceResult> sources)
    {
        if (token == null) return;
        lock (Gate)
        {
            var hash = Generators[token];
            foreach (var source in sources)
            {
                var text = source.SourceText;
                if (text.Length > 2097152 || text.Encoding == null) throw new InvalidDataException("Invalid generated source.");
                using var buffer = new MemoryStream();
                using (var writer = new StreamWriter(buffer, text.Encoding, leaveOpen: true)) text.Write(writer);
                capture!.ObserveGeneratedOutput(node, hash, token, source.HintName, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            }
            capture!.CompleteGenerator(node, hash, token);
        }
    }

    internal static void Finish()
    {
        if (!Enabled) return;
        lock (Gate)
        {
            if (failed || Inputs.Count != Observed.Count) throw new InvalidDataException("Incomplete witness.");
            capture!.CompleteNode(node);
            var payload = System.Text.Json.Nodes.JsonNode.Parse(capture.Finish())!.AsObject();
            payload["schema"] = "hardwarebridge/compiler-witness/v2";
            payload["nodes"]![0]!["actions"] = JsonSerializer.SerializeToNode(Actions);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            if (bytes.Length > 12 * 1024 * 1024 - 2048) throw new InvalidDataException("HC actions exceed node budget.");
            Emit(Actions.Count + 1, "end:" + Convert.ToHexStringLower(SHA256.HashData(bytes)));
            string temp = destination + "." + Guid.NewGuid().ToString("N");
            using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                output.Write(bytes);
                output.Dispose();
                File.Move(temp, destination);
            }
            catch
            {
                output.Dispose();
                File.Delete(temp);
                throw;
            }
        }
    }
}
