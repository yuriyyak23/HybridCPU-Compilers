using System.Security.Cryptography;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

namespace HardwareBridge.CscLaunchProbe;

internal sealed partial class ScopedExecutionHost
{
    private sealed record RawRootImport(string Schema, Guid AttemptId, string IssuedSha256,
        string BuildRunId, RawRootFile[] Files);
    private sealed record RawRootFile(string Path, string Sha256, long ByteLength);

    // The independently approved manifest names files only inside the dedicated
    // incoming directory. The caller must keep its live reservation throughout.
    private HashSet<string> CollectRawRoot(string manifestSha256, Signers s, Action validate, CancellationToken token)
    {
        if (!Pin(manifestSha256)) throw Denied("Invalid raw-root import pin.");
        string incoming = Path.Combine(issued.RawRoot, "incoming");
        validate();
        token.ThrowIfCancellationRequested();
        CheckDirectory(incoming, s.ControlSourceSid);
        using Stream manifest = CoreHlsCaptureEngineV1.OpenExecutionInput(incoming, manifestSha256, token);
        if (manifest.Length is < 1 or > 2 * MiB) throw Denied("Invalid raw-root manifest size.");
        byte[] manifestBytes = new byte[checked((int)manifest.Length)];
        manifest.ReadExactly(manifestBytes);
        if (manifest.ReadByte() != -1 || Hash(manifestBytes) != manifestSha256)
            throw Denied("Raw-root manifest differs from its pin.");
        RawRootImport import = Parse<RawRootImport>(manifestBytes);
        if (import.Schema != "hardwarebridge/raw-root-import/v1" || import.AttemptId != issued.AttemptId ||
            import.IssuedSha256 != issuedPin || import.BuildRunId != issued.Challenge.BuildRunId ||
            import.Files is not { Length: > 0 and <= 4096 })
            throw Denied("Raw-root manifest differs from issuance or exceeds bounds.");

        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, long> digests = new(StringComparer.Ordinal);
        List<(RawRootFile File, FileStream Stream)> held = [];
        long remaining = 1024L * MiB;
        try
        {
            foreach (RawRootFile file in import.Files)
            {
                token.ThrowIfCancellationRequested();
                if (file is null || !Pin(file.Sha256) || file.ByteLength is < 1 or > 256L * MiB ||
                    (remaining -= file.ByteLength) < 0 || !digests.TryAdd(file.Sha256, file.ByteLength))
                    throw Denied("Invalid or duplicate raw-root file.");
                string relative = file.Path;
                if (string.IsNullOrWhiteSpace(relative) || relative.Length > 4096 || Path.IsPathRooted(relative) ||
                    relative.Any(char.IsControl) || relative.Contains(':') || relative.Contains('\\') ||
                    relative.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                        part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                    throw Denied("Invalid raw-root relative path.");
                string path = Path.GetFullPath(Path.Combine(incoming, relative.Replace('/', Path.DirectorySeparatorChar)));
                string expected = Path.Combine(incoming, relative.Replace('/', Path.DirectorySeparatorChar));
                if (path != expected || !paths.Add(path)) throw Denied("Ambiguous raw-root path.");
                FileStream stream = CoreHlsCaptureEngineV1.OpenRawImportFile(path, token);
                held.Add((file, stream));
                if (stream.Length != file.ByteLength || Convert.ToHexStringLower(SHA256.HashDataAsync(stream, token)
                        .GetAwaiter().GetResult()) != file.Sha256)
                    throw Denied("Incoming raw-root bytes differ from the approved pin.");
                stream.Position = 0;
            }

            // Validate every incoming file before publishing any destination.
            validate();
            foreach ((RawRootFile file, FileStream stream) in held)
            {
                token.ThrowIfCancellationRequested();
                validate();
                string destination = Path.Combine(issued.RawRoot, file.Sha256);
                if (File.Exists(destination))
                {
                    using Stream existing = CoreHlsCaptureEngineV1.OpenExecutionInput(issued.RawRoot, file.Sha256, token);
                    if (existing.Length != file.ByteLength || Convert.ToHexStringLower(SHA256.HashDataAsync(existing, token)
                            .GetAwaiter().GetResult()) != file.Sha256)
                        throw Denied("Existing raw-root content differs from its pin.");
                    continue;
                }
                byte[] content = new byte[checked((int)file.ByteLength)];
                stream.ReadExactly(content);
                if (stream.ReadByte() != -1 || Hash(content) != file.Sha256)
                    throw Denied("Incoming raw-root file changed before publication.");
                WriteDocument(destination, content, validate, s.WitnessSourceSid,
                    [roles.IssuerSid, roles.HostSid, s.ControllerSid, s.ObserverSid, s.ControlSourceSid], token, file.Sha256);
            }
            validate();
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            foreach (var (_, stream) in held) stream.Dispose();
        }
        return digests.Keys.ToHashSet(StringComparer.Ordinal);
    }

    // Include the separate binding transports as well as the ordered raw roles.
    // Re-open by digest after staging so an incomplete import cannot signal readiness.
    private (int Count, long Bytes) VerifyRawRoot(IndexInput input, CoreHlsExecutionEvidenceV1 evidence,
        HashSet<string> imported, string indexPin, byte[] index, Action validate, CancellationToken token)
    {
        validate();
        using Stream statement = evidence.OpenStatement();
        using JsonDocument document = JsonDocument.Parse(statement, new JsonDocumentOptions { AllowDuplicateProperties = false });
        Dictionary<string, long> seen = new(StringComparer.Ordinal);
        long total = 0;
        void Check(string pin, long? expected = null)
        {
            token.ThrowIfCancellationRequested();
            if (seen.TryGetValue(pin, out long previous))
            {
                if (expected.HasValue && expected != previous) throw Denied("Inconsistent raw length.");
                return;
            }
            using Stream source = pin == indexPin ? new MemoryStream(index, writable: false) :
                CoreHlsCaptureEngineV1.OpenExecutionInput(issued.RawRoot, pin, token);
            long length = source.Length;
            if (seen.Count == 4096 || length is < 1 or > 256L * MiB ||
                expected.HasValue && length != expected || (total += length) > 1024L * MiB ||
                Convert.ToHexStringLower(SHA256.HashDataAsync(source, token).GetAwaiter().GetResult()) != pin ||
                source.Length != length)
                throw Denied("Invalid or oversized assembled RawRoot.");
            seen.Add(pin, length);
        }
        foreach (var item in document.RootElement.GetProperty("raw").EnumerateArray())
            Check(item.GetProperty("sha256").GetString()!, item.GetProperty("byteLength").GetInt64());
        Check(input.Capture.SemanticContextSha256);
        Check(input.Capture.ObservationPinsSha256);
        Check(input.EvaluationSha256);
        if (input.Capture.ReferencedNodesSha256 is { } refs) Check(refs);
        if (imported.Contains(indexPin) || !imported.IsSubsetOf(seen.Keys) ||
            !seen.ContainsKey(input.CompilerWitnessSha256!) || !seen.ContainsKey(indexPin))
            throw Denied("Unassigned raw import or missing compiler witness/index.");
        validate();
        return (seen.Count, total);
    }

    private void CollectReferencedInputs(string referencesPin, Signers s, Action validate, CancellationToken token)
    {
        var nodes = Parse<CoreHlsNodeObservationInputV1[]>(Read(referencesPin, 64 * MiB, token));
        if (nodes.Length > 64) throw Denied("Too many referenced compiler nodes.");
        void Publish(byte[] data, string digest)
        {
            token.ThrowIfCancellationRequested();
            validate();
            if (data.Length == 0 || Hash(data) != digest) throw Denied("Referenced artifact differs from binding.");
            string path = Path.Combine(issued.RawRoot, digest);
            if (File.Exists(path))
            {
                if (!Read(digest, data.Length, token).AsSpan().SequenceEqual(data))
                    throw Denied("Conflicting referenced artifact.");
                return;
            }
            WriteDocument(path, data, validate, s.WitnessSourceSid,
                [roles.IssuerSid, roles.HostSid, s.ControllerSid, s.ObserverSid, s.ControlSourceSid], token, digest);
        }
        foreach (var node in nodes)
        {
            Publish(node.HostLog, node.HostLogSha256);
            Publish(node.ResponseSnapshot, node.Pins.ResponseSha256);
            Publish(node.Observation, node.Pins.ReceiptSha256);
            Publish(node.TargetInputReceipt, Hash(node.TargetInputReceipt));
        }
    }

    private void CollectBoundInputs(CoreHlsCompilationRequestV1 request, Signers s, Action validate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        validate();
        if (Hash(request.RequestBytes) != request.RequestSha256 || request.Run.Evidence is null || request.Run.FileObservation is null)
            throw Denied("Missing bound compiler request or observation.");
        using JsonDocument document = JsonDocument.Parse(request.RequestBytes,
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 128 });
        var children = request.Run.ReferencedNodeObservations.ToDictionary(node => node.ProjectId, StringComparer.Ordinal);
        Dictionary<string, (long Length, string Base64)> files = new(StringComparer.Ordinal);
        long remaining = 1024L * MiB;

        void Visit(JsonElement snapshot, HardwareBridgeCscFileIoObservationResultV2 observation, string response)
        {
            token.ThrowIfCancellationRequested();
            Dictionary<(string Kind, string Path), (string Sha, long Length, string Base64)> expected = new();
            HashSet<string> generated = new(StringComparer.Ordinal);
            if (snapshot.TryGetProperty("generatedSources", out JsonElement outputs))
                foreach (JsonElement output in outputs.EnumerateArray())
                    if (!generated.Add(output.GetProperty("path").GetString()!.Replace('\\', '/')))
                        throw Denied("Duplicate generated source identity.");

            void Add(string kind, JsonElement rows)
            {
                foreach (JsonElement row in rows.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    string path = row.GetProperty("path").GetString()!.Replace('\\', '/');
                    string sha = row.GetProperty("sha256").GetString()!;
                    string encoded = row.GetProperty("base64").GetString()!;
                    int padding = encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0;
                    long length = encoded.Length / 4L * 3 - padding;
                    if (!Pin(sha) || encoded.Length % 4 != 0 || length < 0)
                        throw Denied("Invalid frozen compiler input.");
                    if (kind == "source" && generated.Remove(path)) continue;
                    if (!expected.TryAdd((kind, path), (sha, length, encoded)))
                        throw Denied("Duplicate frozen compiler input.");
                }
            }
            Add("source", snapshot.GetProperty("sources"));
            if (generated.Count != 0) throw Denied("Generated source is absent from the frozen snapshot.");
            Add("metadataReference", snapshot.GetProperty("metadataReferences"));
            if (snapshot.TryGetProperty("generatorInputs", out JsonElement generator))
            {
                Add("analyzer", generator.GetProperty("analyzers"));
                Add("additionalFile", generator.GetProperty("additionalFiles"));
                Add("analyzerConfig", generator.GetProperty("analyzerConfigs"));
                Add("embeddedFile", generator.GetProperty("embeddedFiles"));
                if (generator.TryGetProperty("analyzerDependencies", out JsonElement dependencies)) Add("analyzerDependency", dependencies);
            }
            if (observation.Inputs.Count is < 2 or > 256 || observation.ResponseSha256 != response)
                throw Denied("Invalid compiler observation coverage.");
            bool responseSeen = false;
            foreach (var input in observation.Inputs)
            {
                token.ThrowIfCancellationRequested();
                if (input.Kind == "responseFile")
                {
                    if (responseSeen || input.Sha256 != response) throw Denied("Invalid response observation.");
                    responseSeen = true;
                    continue;
                }
                if (!expected.Remove((input.Kind, input.RelativePath.Replace('\\', '/')), out var file) ||
                    file.Sha != input.Sha256 || file.Length != input.ByteLength || file.Length is < 1 or > 64L * MiB)
                    throw Denied("Compiler observation differs from frozen input.");
                if (files.TryGetValue(file.Sha, out var previous))
                {
                    if (previous.Length != file.Length || previous.Base64 != file.Base64)
                        throw Denied("Conflicting compiler input bytes.");
                    continue;
                }
                if (files.Count >= 4096 || (remaining -= file.Length) < 0)
                    throw Denied("Compiler input inventory exceeds raw budget.");
                files.Add(file.Sha, (file.Length, file.Base64));
            }
            if (!responseSeen || expected.Count != 0) throw Denied("Incomplete compiler observation.");
            if (snapshot.TryGetProperty("projectReferences", out JsonElement references))
                foreach (JsonElement reference in references.EnumerateArray())
                {
                    string id = reference.GetProperty("projectId").GetString()!;
                    if (!children.Remove(id, out var child)) throw Denied("Missing referenced compiler observation.");
                    Visit(reference, child.Observation, child.Evidence.ResponseSha256);
                }
        }

        Visit(document.RootElement.GetProperty("snapshot"), request.Run.FileObservation, request.Run.Evidence.ResponseSha256);
        if (children.Count != 0) throw Denied("Unexpected referenced compiler observation.");
        // Verify all frozen bytes before publishing any of them.
        foreach (var (sha, file) in files)
        {
            token.ThrowIfCancellationRequested();
            byte[] content = Convert.FromBase64String(file.Base64);
            if (content.LongLength != file.Length || Convert.ToBase64String(content) != file.Base64 || Hash(content) != sha)
                throw Denied("Frozen compiler input differs from its pin.");
        }
        foreach (var (sha, file) in files)
        {
            token.ThrowIfCancellationRequested();
            validate();
            string path = Path.Combine(issued.RawRoot, sha);
            if (File.Exists(path))
            {
                using Stream existing = CoreHlsCaptureEngineV1.OpenExecutionInput(issued.RawRoot, sha, token);
                if (existing.Length != file.Length || Convert.ToHexStringLower(SHA256.HashDataAsync(existing, token)
                        .GetAwaiter().GetResult()) != sha)
                    throw Denied("Existing compiler input differs from its pin.");
                continue;
            }
            byte[] content = Convert.FromBase64String(file.Base64);
            if (Hash(content) != sha) throw Denied("Compiler input changed before publication.");
            WriteDocument(path, content, validate, s.WitnessSourceSid,
                [roles.IssuerSid, roles.HostSid, s.ControllerSid, s.ObserverSid, s.ControlSourceSid], token, sha);
        }
        validate();
        token.ThrowIfCancellationRequested();
    }
}
