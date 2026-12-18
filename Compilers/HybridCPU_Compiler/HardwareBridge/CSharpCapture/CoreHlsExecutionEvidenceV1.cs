using System.Security.Cryptography;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Independent host configuration. Never deserialize this from the producer bundle.
/// The host owns nonce issuance, its single-use ledger, and approval of the observer key.</summary>
public sealed record CoreHlsExecutionChallengeV1(string BuildRunId, string NonceSha256,
    DateTimeOffset StartUtc, DateTimeOffset EndUtc, string ExecutorSha256, string ProbeSha256,
    string CompilerSha256, string ObserverKeySha256, string EnvironmentSha256, string BaselineSha256,
    string Owner, string SourceRoot, CoreHlsDeploymentPinsV1 Deployment);

/// <summary>The host supplies the raw traces and a separately pinned projection of its observations.</summary>
public sealed record CoreHlsIntervalPinsV1(DateTimeOffset ObservationStartedUtc, DateTimeOffset EvaluationStartedUtc,
    DateTimeOffset EvaluationFinishedUtc, DateTimeOffset ObservationFinishedUtc,
    string FileSystemTraceSha256, string RuntimeTraceSha256, string ObserverIntervalSha256,
    string IsolationReceiptSha256, string SourceObservationSha256, string? GeneratorRequestPinsSha256);

public sealed class CoreHlsExecutionEvidenceV1
{
    public const string Schema = "hardwarebridge/execution-evidence/v1";
    private readonly byte[] statement;
    private readonly string expectedKey;
    private readonly DateTimeOffset expires;
    internal CoreHlsExecutionEvidenceV1(byte[] bytes, string key, DateTimeOffset deadline)
    {
        statement = bytes;
        expectedKey = key;
        expires = deadline;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public string Sha256 { get; }
    public Stream OpenStatement() => new MemoryStream(statement, writable: false);

    /// <summary>Detached observer authentication only. Core still owns evidence admission.</summary>
    public void VerifyObserverSignature(ReadOnlySpan<byte> subjectPublicKeyInfo, ReadOnlySpan<byte> signature,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (subjectPublicKeyInfo.Length is < 1 or > 1024 || signature.Length != 64)
            throw new InvalidDataException("Expected a bounded P-256 key and P1363 signature.");
        byte[] key = subjectPublicKeyInfo.ToArray();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(key), Convert.FromHexString(expectedKey)))
            throw new CryptographicException("Observer key differs from the external challenge.");
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(key, out int count);
        if (count != key.Length || verifier.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            !verifier.VerifyData(statement, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Invalid observer signature.");
        token.ThrowIfCancellationRequested();
        if (DateTimeOffset.UtcNow > expires) throw new InvalidDataException("Execution challenge expired.");
    }
}

public sealed partial class CoreHlsCaptureEngineV1
{
    private sealed record IsolationReceipt(string Schema, string BuildRunId, string NonceSha256,
        string ExecutorSha256, string SourceRoot, string BaselineSha256, string EnvironmentSha256,
        string RunManifestSha256, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc,
        string FileSystemPolicy, string NetworkPolicy, string SourcePolicy, string[] NodeKeys);

    /// <summary>Validate an independently pinned executor receipt. The host must authenticate
    /// the executor and enforce the described policies throughout the interval.</summary>
    public static void ValidateIsolationReceipt(ReadOnlyMemory<byte> bytes, string expectedSha256,
        CoreHlsExecutionChallengeV1 challenge, CoreHlsIntervalPinsV1 interval,
        CoreHlsEvaluationBindingV1 binding, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 1 or > 4 * 1024 * 1024)
            throw new InvalidDataException("Isolation receipt exceeds bounds.");
        var frozen = bytes.ToArray();
        if (Convert.ToHexStringLower(SHA256.HashData(frozen)) != expectedSha256 ||
            expectedSha256 != interval.IsolationReceiptSha256)
            throw new InvalidDataException("Isolation receipt pin mismatch.");
        var receipt = JsonSerializer.Deserialize<IsolationReceipt>(frozen, ObserverWire);
        if (receipt is null || receipt.Schema != IsolationReceiptSchema ||
            binding.BuildRunId != challenge.BuildRunId || interval.ObservationStartedUtc >= interval.ObservationFinishedUtc ||
            receipt.StartedUtc >= receipt.FinishedUtc ||
            receipt.BuildRunId != challenge.BuildRunId || receipt.NonceSha256 != challenge.NonceSha256 ||
            receipt.ExecutorSha256 != challenge.ExecutorSha256 || receipt.SourceRoot != challenge.SourceRoot ||
            receipt.BaselineSha256 != challenge.BaselineSha256 || receipt.EnvironmentSha256 != challenge.EnvironmentSha256 ||
            receipt.RunManifestSha256 != binding.RunManifestSha256 ||
            receipt.StartedUtc.Offset != TimeSpan.Zero || receipt.FinishedUtc.Offset != TimeSpan.Zero ||
            receipt.StartedUtc > interval.ObservationStartedUtc || receipt.FinishedUtc < interval.ObservationFinishedUtc ||
            receipt.StartedUtc < challenge.StartUtc || receipt.FinishedUtc > challenge.EndUtc ||
            receipt.FileSystemPolicy != "PinnedReadOnlyInputsPrivateWrites" ||
            receipt.NetworkPolicy != "Deny" || receipt.SourcePolicy != "DenyWrite" ||
            receipt.NodeKeys is null || receipt.NodeKeys.Length != binding.Nodes.Count ||
            receipt.NodeKeys.Length is < 1 or > 256 ||
            !receipt.NodeKeys.SequenceEqual(binding.Nodes.Select(node => node.NodeKey), StringComparer.Ordinal))
            throw new InvalidDataException("Isolation receipt does not cover the approved execution.");
        token.ThrowIfCancellationRequested();
    }
    public static string ExecutionEvidenceSchema => CoreHlsExecutionEvidenceV1.Schema;
    public static string IsolationReceiptSchema => "hardwarebridge/isolation-receipt/v1";

    private sealed record ObserverInterval(string Schema, string BuildRunId, string NonceSha256,
        string ExecutorSha256, string RunManifestSha256, string EvaluationSha256,
        DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc, ulong EvaluatorProcessKey,
        string EnvironmentBeforeSha256, string EnvironmentAfterSha256,
        string FileSystemTraceSha256, string RuntimeTraceSha256, string IsolationReceiptSha256,
        long DroppedEvents, string[] LoadedImages, ObserverNode[] Nodes, ObserverProbe[] Probes);

    private sealed record ObserverNode(string NodeKey, string LaunchRunId, ulong ParentProcessKey,
        ulong ChildProcessKey, string ResponseSha256, string TargetInputReceiptSha256);
    private sealed record ObserverProbe(long Sequence, DateTimeOffset TimestampUtc, ulong ProcessKey,
        string Path, string Operation, string Result, string? Sha256);

    private static readonly JsonSerializerOptions ObserverWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    // An index over the observer's own records. Its authenticity is established
    // separately by the detached signature. Absence of lost-event reports alone
    // never establishes that the observer covered all processes or syscalls.
    private static void CheckIntervalIndex(byte[] bytes, CoreHlsExecutionChallengeV1 challenge,
        CoreHlsIntervalPinsV1 pins, CoreHlsEvaluationBindingV1 binding, CoreHlsCaptureRunV1 run,
        JsonElement closure, CancellationToken token)
    {
        var index = JsonSerializer.Deserialize<ObserverInterval>(bytes, ObserverWire);
        if (index is not { Schema: "hardwarebridge/observer-interval/v1", DroppedEvents: 0,
                EvaluatorProcessKey: > 0, Nodes.Length: > 0 and <= 65, Probes.Length: > 0 and <= 65536, LoadedImages.Length: > 0 and <= 20000 } ||
            index.BuildRunId != challenge.BuildRunId || index.NonceSha256 != challenge.NonceSha256 ||
            index.ExecutorSha256 != challenge.ExecutorSha256 || index.RunManifestSha256 != binding.RunManifestSha256 ||
            index.EvaluationSha256 != binding.EvaluationSha256 ||
            !index.StartedUtc.EqualsExact(pins.ObservationStartedUtc) ||
            !index.FinishedUtc.EqualsExact(pins.ObservationFinishedUtc) ||
            index.EnvironmentBeforeSha256 != challenge.EnvironmentSha256 ||
            index.EnvironmentAfterSha256 != challenge.EnvironmentSha256 ||
            index.FileSystemTraceSha256 != pins.FileSystemTraceSha256 ||
            index.RuntimeTraceSha256 != pins.RuntimeTraceSha256 ||
            index.IsolationReceiptSha256 != pins.IsolationReceiptSha256)
            throw new InvalidDataException("CWHLS3011: observer interval differs from the host challenge or raw traces.");

        var launches = run.ReferencedNodeObservations.ToDictionary(n => n.Evidence.NodeKey,
            n => (n.Evidence, n.Observation), StringComparer.Ordinal);
        launches.Add(run.Evidence!.NodeKey, (run.Evidence, run.FileObservation!));
        var children = new HashSet<ulong>();
        foreach (var node in index.Nodes)
        {
            token.ThrowIfCancellationRequested();
            if (node is null || !launches.Remove(node.NodeKey, out var pair) ||
                node.LaunchRunId != pair.Evidence.RunId || node.ResponseSha256 != pair.Evidence.ResponseSha256 ||
                node.TargetInputReceiptSha256 != pair.Evidence.TargetInputReceiptSha256 ||
                node.ParentProcessKey != pair.Observation.ParentProcessKey ||
                node.ChildProcessKey == 0 || node.ParentProcessKey == 0 ||
                node.ChildProcessKey == node.ParentProcessKey || !children.Add(node.ChildProcessKey) ||
                node.ChildProcessKey != pair.Observation.ChildProcessKey)
                throw new InvalidDataException("CWHLS3011: observer process or compiler receipt mismatch.");
        }
        if (launches.Count != 0) throw new InvalidDataException("CWHLS3011: incomplete process coverage.");

        if (index.Nodes.Any(n => n.ChildProcessKey == index.EvaluatorProcessKey ||
            n.ParentProcessKey == index.EvaluatorProcessKey || children.Contains(n.ParentProcessKey)))
            throw new InvalidDataException("CWHLS3011: evaluation process reused as a compiler process.");
        var files = closure.GetProperty("files").EnumerateArray().ToDictionary(
            row => Text(row, "path"), row => Text(row, "sha256"), StringComparer.OrdinalIgnoreCase);
        if (files.Count is < 1 or > 20000 || files.Count != Integer(closure, "verifiedFileCount") ||
            files.Values.Any(sha => !IsSha(sha) || !sha.All(char.IsAsciiHexDigitLower)))
            throw new InvalidDataException("CWHLS3011: invalid inventory count or digest.");
        var images = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in index.LoadedImages)
            if (string.IsNullOrWhiteSpace(path) || !files.ContainsKey(path) || !images.Add(path))
                throw new InvalidDataException("CWHLS3011: duplicate or unpinned evaluator image.");
        var runtime = closure.GetProperty("runtime");
        if (!images.Contains(Text(runtime, "processPath")) ||
            runtime.GetProperty("assemblies").EnumerateArray().Any(a =>
                !images.Contains(Text(a, "path")) || files[Text(a, "path")] != Text(a, "sha256")))
            throw new InvalidDataException("CWHLS3011: missing evaluator runtime image.");
        var required = closure.GetProperty("ancestorProbes").EnumerateArray().ToDictionary(
            row => Text(row, "path"), row => Boolean(row, "exists"), StringComparer.OrdinalIgnoreCase);
        foreach (var node in closure.GetProperty("nodes").EnumerateArray())
            for (var parent = new FileInfo(Text(node, "path")).Directory; parent is not null; parent = parent.Parent)
                foreach (string name in new[] { "global.json", "Directory.Build.props", "Directory.Build.targets",
                             "Directory.Packages.props", "NuGet.Config" })
                    if (!required.ContainsKey(Path.Combine(parent.FullName, name)))
                        throw new InvalidDataException("CWHLS3011: missing ancestor probe for " + name);
        var directories = closure.GetProperty("directoryMembership").EnumerateArray().ToDictionary(
            row => Text(row, "path"), row => Text(row, "sha256"), StringComparer.OrdinalIgnoreCase);
        var results = new Dictionary<string, (string Result, string? Sha)>(StringComparer.OrdinalIgnoreCase);
        var enumerated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long sequence = -1;
        DateTimeOffset previous = pins.EvaluationStartedUtc;
        foreach (var probe in index.Probes)
        {
            token.ThrowIfCancellationRequested();
            if (probe is null || probe.ProcessKey != index.EvaluatorProcessKey || probe.Sequence <= sequence ||
                probe.TimestampUtc.Offset != TimeSpan.Zero || probe.TimestampUtc < previous ||
                probe.TimestampUtc > pins.EvaluationFinishedUtc || probe.Path is not { Length: > 0 and <= 32767 } ||
                !Path.IsPathFullyQualified(probe.Path) || Path.GetFullPath(probe.Path) != probe.Path ||
                probe.Path.Any(char.IsControl))
                throw new InvalidDataException("CWHLS3011: invalid evaluation probe identity or order.");
            previous = probe.TimestampUtc;
            sequence = probe.Sequence;
            bool valid = (probe.Operation, probe.Result) switch
            {
                ("Open", "Missing") => probe.Sha256 is null && !files.ContainsKey(probe.Path) &&
                    !directories.ContainsKey(probe.Path),
                ("Open", "Present") => files.TryGetValue(probe.Path, out var pin) && probe.Sha256 == pin,
                ("Enumerate", "Present") => directories.TryGetValue(probe.Path, out var digest) && probe.Sha256 == digest,
                _ => false
            };
            if (!valid || results.TryGetValue(probe.Operation + ":" + probe.Path, out var old) && old != (probe.Result, probe.Sha256))
                throw new InvalidDataException("CWHLS3011: inconsistent, unsupported or unpinned filesystem event.");
            results[probe.Operation + ":" + probe.Path] = (probe.Result, probe.Sha256);
            if (probe.Operation == "Enumerate") enumerated.Add(probe.Path);
            if (probe.Operation == "Open" && required.Remove(probe.Path, out bool exists) &&
                exists != (probe.Result == "Present"))
                throw new InvalidDataException("CWHLS3011: filesystem trace contradicts evaluator probe.");
        }
        if (directories.Count == 0 || required.Count != 0 || directories.Keys.Any(path => !enumerated.Contains(path)))
            throw new InvalidDataException("CWHLS3011: missing evaluator probe or SDK enumeration.");
    }

    /// <summary>The resolver supplies immutable read leases by digest, never paths from a log.
    /// Every referenced raw blob is checked before returning the exact observer signing input.
    /// The external observer must independently check the statement against its own execution.</summary>
    public CoreHlsExecutionEvidenceV1 PrepareExecutionEvidence(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string requestSha256, CoreHlsExecutionChallengeV1 challenge, CoreHlsIntervalPinsV1 interval,
        Func<string, CancellationToken, Stream> openByDigest, CancellationToken token = default)
        => PrepareEvidenceCore(request, evaluation, evaluationSha256, manifestSha256, requestSha256,
            challenge, interval, openByDigest, false, token);

    /// <summary>Require a structured isolation receipt before issuing the observer signing input.</summary>
    public CoreHlsExecutionEvidenceV1 PrepareIsolatedExecutionEvidence(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string requestSha256, CoreHlsExecutionChallengeV1 challenge, CoreHlsIntervalPinsV1 interval,
        Func<string, CancellationToken, Stream> openByDigest, CancellationToken token = default)
        => PrepareEvidenceCore(request, evaluation, evaluationSha256, manifestSha256, requestSha256,
            challenge, interval, openByDigest, true, token);

    private CoreHlsExecutionEvidenceV1 PrepareEvidenceCore(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string requestSha256, CoreHlsExecutionChallengeV1 challenge, CoreHlsIntervalPinsV1 interval,
        Func<string, CancellationToken, Stream> openByDigest, bool requireIsolation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        ArgumentNullException.ThrowIfNull(interval);
        ArgumentNullException.ThrowIfNull(openByDigest);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("No qualified Linux execution observer is configured.");
        if (!string.Equals(Path.GetFullPath(challenge.SourceRoot), challenge.SourceRoot, StringComparison.Ordinal) ||
            challenge.SourceRoot.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Expected a canonical local source root.");
        if (challenge.StartUtc.Offset != TimeSpan.Zero || challenge.EndUtc.Offset != TimeSpan.Zero ||
            challenge.StartUtc >= challenge.EndUtc || challenge.StartUtc > DateTimeOffset.UtcNow ||
            DateTimeOffset.UtcNow > challenge.EndUtc || string.IsNullOrWhiteSpace(challenge.Owner) ||
            challenge.Owner.Length > 256 || !Path.IsPathFullyQualified(challenge.SourceRoot))
            throw new InvalidDataException("Invalid owner, source root or execution challenge window.");
        foreach (string digest in new[] { challenge.NonceSha256, challenge.ExecutorSha256, challenge.ProbeSha256,
                     challenge.CompilerSha256, challenge.ObserverKeySha256, challenge.EnvironmentSha256, challenge.BaselineSha256 })
            if (!IsSha(digest) || !digest.All(char.IsAsciiHexDigitLower))
                throw new InvalidDataException("Independent challenge requires lowercase SHA-256 pins.");
        if (interval.ObservationStartedUtc.Offset != TimeSpan.Zero || interval.ObservationFinishedUtc.Offset != TimeSpan.Zero ||
            interval.EvaluationStartedUtc.Offset != TimeSpan.Zero || interval.EvaluationFinishedUtc.Offset != TimeSpan.Zero ||
            interval.ObservationStartedUtc < challenge.StartUtc || interval.EvaluationStartedUtc < interval.ObservationStartedUtc ||
            interval.EvaluationFinishedUtc <= interval.EvaluationStartedUtc ||
            interval.ObservationFinishedUtc <= interval.EvaluationFinishedUtc ||
            interval.ObservationFinishedUtc > DateTimeOffset.UtcNow || interval.ObservationFinishedUtc > challenge.EndUtc)
            throw new InvalidDataException("Invalid evaluation or observer interval.");
        VerifyDeployment(challenge.Deployment, token);
        var raw = new List<object>();
        long budget = 1024L * 1024 * 1024;
        var seen = new Dictionary<string, long>(StringComparer.Ordinal);
        byte[] Read(string role, string digest, int limit, string? node = null, bool keep = false)
        {
            token.ThrowIfCancellationRequested();
            if (!IsSha(digest) || !digest.All(char.IsAsciiHexDigitLower))
                throw new InvalidDataException("Invalid raw pin for " + role);
            if (raw.Count >= 4096) throw new InvalidDataException("Raw artifact inventory exceeds bounds.");
            if (!keep && seen.TryGetValue(digest, out long known))
            {
                if (known > limit) throw new InvalidDataException("Artifact exceeds role budget: " + role);
                raw.Add(new { nodeKey = node, role, sha256 = digest, byteLength = known });
                return [];
            }
            using var input = openByDigest(digest, token);
            if (input is not { CanRead: true, CanWrite: false, CanSeek: true } || input.Position != 0)
                throw new InvalidDataException("Missing immutable bounded input for " + role);
            long length = input.Length;
            if (length < 1 || length > limit || length > budget)
                throw new InvalidDataException("Raw evidence exceeds budget for " + role);
            budget -= length;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] data = new byte[keep ? checked((int)length) : 65536];
            for (int offset = 0; offset < length; offset += 65536)
            {
                token.ThrowIfCancellationRequested();
                var block = data.AsSpan(keep ? offset : 0, (int)Math.Min(65536, length - offset));
                input.ReadExactly(block);
                hash.AppendData(block);
            }
            if (input.ReadByte() != -1 || input.Length != length ||
                !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(digest)))
                throw new InvalidDataException("Raw artifact differs from pin: " + role);
            seen[digest] = length;
            raw.Add(new { nodeKey = node, role, sha256 = digest, byteLength = length });
            return keep ? data : [];
        }

        const int MiB = 1024 * 1024;
        var binding = BindEvaluationCore(request, evaluation, evaluationSha256, manifestSha256,
            requestSha256, challenge.BuildRunId, challenge.EnvironmentSha256, token,
            (closure, report) => CheckIntervalIndex(
                Read("observerInterval", interval.ObserverIntervalSha256, 16 * MiB, keep: true),
                challenge, interval, report, request.Run, closure, token));
        Read("executor", challenge.ExecutorSha256, 256 * MiB);
        Read("runManifest", binding.RunManifestSha256, 16 * MiB);
        Read("sdkInputManifest", binding.ManifestSha256, 2 * MiB);
        Read("capture", binding.CaptureSha256, CoreCSharpHlsRequestV2.MaxRequestBytes);
        Read("fileSystemTrace", interval.FileSystemTraceSha256, 256 * MiB);
        Read("runtimeTrace", interval.RuntimeTraceSha256, 64 * MiB);
        var isolation = Read("isolationReceipt", interval.IsolationReceiptSha256, 4 * MiB, keep: requireIsolation);
        if (requireIsolation)
            ValidateIsolationReceipt(isolation, interval.IsolationReceiptSha256, challenge, interval, binding, token);
        var source = JsonSerializer.Deserialize<SourceWriteReceiptV1>(
            Read("sourceObservation", interval.SourceObservationSha256, 4 * MiB, keep: true),
            ObserverWire);
        if (source is not { Schema: "hardwarebridge/source-write-observation/v1", Observation: "NoDifferenceObserved",
                ChangedPaths.Count: 0, BeforeFiles: > 0 and <= 100000 } || source.BeforeFiles != source.AfterFiles ||
            source.Owner != challenge.Owner || source.RunId != challenge.BuildRunId || source.Root != challenge.SourceRoot ||
            source.BaselineSha256 != challenge.BaselineSha256 || source.BeforeSha256 != source.BaselineSha256 ||
            source.AfterSha256 != source.BeforeSha256)
            throw new InvalidDataException("Missing or inconsistent source boundary observations.");

        bool needsDocuments = false;
        void Inspect(JsonElement project)
        {
            token.ThrowIfCancellationRequested();
            if (project.TryGetProperty("generatorInputs", out var inputs) &&
                inputs.GetProperty("analyzers").GetArrayLength() != 0)
                needsDocuments = true;
            if (project.TryGetProperty("projectReferences", out var refs))
                foreach (var child in refs.EnumerateArray()) Inspect(child);
        }
        Inspect(_snapshots.GetCompilerInputs(request.Run));
        if (needsDocuments != (interval.GeneratorRequestPinsSha256 is not null))
            throw new InvalidDataException("CWHLS1017: generator request inventory coverage differs.");
        if (interval.GeneratorRequestPinsSha256 is { } generatorPin)
        {
            var documents = Read("generatorRequestPins", generatorPin, 32 * MiB, keep: true);
            using var validated = request.OpenGeneratorRequestPins(documents, generatorPin, requestSha256, token);
        }

        var launches = request.Run.ReferencedNodeObservations.ToDictionary(row => row.Evidence.NodeKey,
            row => row.Evidence, StringComparer.Ordinal);
        launches.Add(request.Run.Evidence!.NodeKey, request.Run.Evidence);
        foreach (var node in binding.Nodes)
        {
            var evidence = launches[node.NodeKey];
            string relative = Path.GetRelativePath(challenge.SourceRoot, evidence.ProjectPath!);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(@"..\", StringComparison.Ordinal))
                throw new InvalidDataException("Csc project outside observed source root: " + node.NodeKey);
            if (evidence.ProbeSha256 != challenge.ProbeSha256 || node.CompilerSha256 != challenge.CompilerSha256 ||
                evidence.GeneratedReceiptSha256 is not { } generatedPin)
                throw new InvalidDataException("Compiler, probe or generated receipt mismatch: " + node.NodeKey);
            Read("probe", challenge.ProbeSha256, 128 * MiB, node.NodeKey);
            Read("compiler", node.CompilerSha256, 256 * MiB, node.NodeKey);
            Read("project", node.ProjectSha256, 32 * MiB, node.NodeKey);
            Read("assets", node.AssetsSha256, 128 * MiB, node.NodeKey);
            Read("response", node.ResponseSha256, 2 * MiB, node.NodeKey);
            var target = Read("targetReceipt", node.TargetInputReceiptSha256, 2 * MiB, node.NodeKey, keep: true);
            using var receipt = JsonDocument.Parse(target, new JsonDocumentOptions { AllowDuplicateProperties = false });
            void CheckArtifact(JsonElement artifact)
            {
                string pin = Text(artifact, "sha256");
                if (!seen.ContainsKey(pin))
                    Read("targetArtifact", pin, 128 * MiB, node.NodeKey);
                if (seen[pin] != Integer(artifact, "byteLength"))
                    throw new InvalidDataException("Target artifact length mismatch: " + node.NodeKey);
            }
            var boundary = receipt.RootElement;
            CheckArtifact(boundary.GetProperty("producerIdentity"));
            CheckArtifact(boundary.GetProperty("project"));
            CheckArtifact(boundary.GetProperty("projectAssets"));
            foreach (var phase in boundary.GetProperty("targets").EnumerateArray())
                foreach (var artifact in phase.GetProperty("items").EnumerateArray()) CheckArtifact(artifact);
            foreach (var analyzer in boundary.GetProperty("cscInvocation").GetProperty("analyzerRoots").EnumerateArray())
                CheckArtifact(analyzer);
            Read("observation", node.ObservationSha256, 2 * MiB, node.NodeKey);
            Read("generatedReceipt", generatedPin, 32 * MiB, node.NodeKey);
            var log = Read("launchLog", node.CscLogSha256, 4 * MiB, node.NodeKey, keep: true);
            DateTimeOffset previous = interval.EvaluationFinishedUtc;
            foreach (var row in ReadJsonLines(log, 3, "launch evidence"))
            {
                DateTimeOffset time = row.GetProperty("timestampUtc").GetDateTimeOffset();
                if (time.Offset != TimeSpan.Zero || time < previous || time > interval.ObservationFinishedUtc ||
                    time > DateTimeOffset.UtcNow)
                    throw new InvalidDataException("Launch outside observer interval: " + node.NodeKey);
                previous = time;
            }
        }
        byte[] statement = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = CoreHlsExecutionEvidenceV1.Schema,
            challenge, interval, bindingSha256 = Convert.ToHexStringLower(SHA256.HashData(binding.ToCoreJson())),
            binding, raw, sdkClosureComplete = false, admission = "NotAdmitted"
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        if (statement.Length > MiB || DateTimeOffset.UtcNow > challenge.EndUtc)
            throw new InvalidDataException("Execution statement exceeded size or time budget.");
        _snapshots.CheckObservedRequest(request, token);
        return new(statement, challenge.ObserverKeySha256, challenge.EndUtc);
    }
}
