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

/// <summary>Independent Host pins for one invocation. SnapshotSha256 is Core's
/// CSharpHlsRequestReaderV2 SnapshotDigest for RequestSha256. The separate HB
/// workspace snapshot address remains in the signed evaluation binding.</summary>
public sealed record CoreHlsExecutionScopeV2(Guid AttemptId, string SessionSha256, string SelectionSha256,
    string RequestSha256, string SnapshotSha256, string AppContainerSid);

/// <summary>Implemented by the independent Host. Match the issued challenge, authorized
/// observer and invocation against Host state and atomically spend the nonce once,
/// across processes and restarts. A lost response must not be retried as a fresh grant.</summary>
public interface ICoreHlsExecutionAuthorityV2
{
    bool TryConsume(CoreHlsExecutionChallengeV1 challenge, CoreHlsExecutionScopeV2 scope,
        string statementSha256, CancellationToken token);
}

public sealed class CoreHlsExecutionEvidenceV1
{
    public const string Schema = "hardwarebridge/execution-evidence/v1";
    public const string IsolatedSchema = "hardwarebridge/execution-evidence/v2";
    public string StatementSchema { get; }
    private readonly byte[] statement;
    private readonly CoreHlsExecutionChallengeV1 challenge;
    private readonly CoreHlsExecutionScopeV2? scope;
    private int consumptionStarted;
    private readonly DateTimeOffset expires;
    private readonly DateTimeOffset issued;
    private readonly long issuedTimestamp;
    internal CoreHlsExecutionEvidenceV1(byte[] bytes, CoreHlsExecutionChallengeV1 challenge,
        DateTimeOffset observedUntil, CoreHlsExecutionScopeV2? scope, DateTimeOffset clockStart, long clockTimestamp)
    {
        StatementSchema = scope is null ? Schema : IsolatedSchema;
        statement = bytes;
        this.challenge = challenge;
        this.scope = scope;
        issuedTimestamp = clockTimestamp;
        issued = DateTimeOffset.UtcNow;
        expires = challenge.EndUtc;
        if (issued < observedUntil || issued < clockStart || issued >= expires)
            throw new InvalidDataException("Execution clock changed or challenge expired during final lease verification.");
        remaining = expires - clockStart;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        CheckFreshness();
    }

    private readonly TimeSpan remaining;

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
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(key), Convert.FromHexString(challenge.ObserverKeySha256)))
            throw new CryptographicException("Observer key differs from the external challenge.");
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(key, out int count);
        if (count != key.Length || verifier.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            !verifier.VerifyData(statement, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Invalid observer signature.");
        token.ThrowIfCancellationRequested();
        CheckFreshness();
    }

    /// <summary>One Host decision per statement. Signature-only review never enters this
    /// path and cannot confer authority. Success does not establish Core admission.</summary>
    public void VerifyAndConsumeScopedEvidence(ICoreHlsExecutionAuthorityV2 authority,
        CoreHlsExecutionChallengeV1 expectedChallenge, CoreHlsExecutionScopeV2 expectedScope,
        ReadOnlySpan<byte> subjectPublicKeyInfo, ReadOnlySpan<byte> signature, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (authority is null || scope is null || expectedScope != scope || expectedChallenge != challenge ||
            expectedChallenge.StartUtc.Offset != TimeSpan.Zero || expectedChallenge.EndUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("CWHLS2010: independent authority and matching scoped challenge required.");
        VerifyObserverSignature(subjectPublicKeyInfo, signature, token);
        if (Interlocked.Exchange(ref consumptionStarted, 1) != 0)
            throw new InvalidOperationException("CWHLS2010: nonce consumption was already attempted.");
        if (!authority.TryConsume(challenge, scope, Sha256, token))
            throw new InvalidDataException("CWHLS2010: observer authority or single-use challenge was not confirmed.");
        token.ThrowIfCancellationRequested();
        CheckFreshness();
    }

    private void CheckFreshness()
    {
        var now = DateTimeOffset.UtcNow;
        if (now < issued || now >= expires ||
            System.Diagnostics.Stopwatch.GetElapsedTime(issuedTimestamp) >= remaining)
            throw new InvalidDataException("Execution clock changed or challenge expired.");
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
            receipt.StartedUtc >= receipt.FinishedUtc || receipt.FinishedUtc > DateTimeOffset.UtcNow ||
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
    public static string ScopedExecutionEvidenceSchema => CoreHlsExecutionEvidenceV1.IsolatedSchema;
    /// <summary>Reader must consume these raw roles in launch result order.
    /// The second role is present exactly when Csc emitted the second pinned file.</summary>
    public static IReadOnlyList<string> ScopedCompilerOutputRoles { get; } =
        Array.AsReadOnly(new[] { "compilerOutput0", "compilerOutput1" });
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
        RespectNullableAnnotations = true,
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
        var paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var files = closure.GetProperty("files").EnumerateArray().ToDictionary(
            row => Text(row, "path"), row => Text(row, "sha256"), paths);
        if (files.Count is < 1 or > 20000 || files.Count != Integer(closure, "verifiedFileCount") ||
            files.Values.Any(sha => !IsSha(sha) || !sha.All(char.IsAsciiHexDigitLower)))
            throw new InvalidDataException("CWHLS3011: invalid inventory count or digest.");
        var images = new HashSet<string>(paths);
        foreach (string path in index.LoadedImages)
            if (string.IsNullOrWhiteSpace(path) || !files.ContainsKey(path) || !images.Add(path))
                throw new InvalidDataException("CWHLS3011: duplicate or unpinned evaluator image.");
        var runtime = closure.GetProperty("runtime");
        if (!images.Contains(Text(runtime, "processPath")) ||
            runtime.GetProperty("assemblies").EnumerateArray().Any(a =>
                !images.Contains(Text(a, "path")) || files[Text(a, "path")] != Text(a, "sha256")))
            throw new InvalidDataException("CWHLS3011: missing evaluator runtime image.");
        var required = closure.GetProperty("ancestorProbes").EnumerateArray().ToDictionary(
            row => Text(row, "path"), row => Boolean(row, "exists"), paths);
        foreach (var node in closure.GetProperty("nodes").EnumerateArray())
        {
            var directory = new FileInfo(Text(node, "path")).Directory
                ?? throw new InvalidDataException("CWHLS3011: missing project directory.");
            if (!required.ContainsKey(Path.Combine(directory.FullName, "packages.lock.json")))
                throw new InvalidDataException("CWHLS3011: missing project package lock probe.");
            if (node.GetProperty("packageLock") is { ValueKind: JsonValueKind.Object } packageLock &&
                (!required.GetValueOrDefault(Text(packageLock, "path")) ||
                 !files.TryGetValue(Text(packageLock, "path"), out string? pinSha) ||
                 pinSha != Text(packageLock, "sha256")))
                throw new InvalidDataException("CWHLS3011: package lock differs from the observed inventory.");
            for (var parent = directory; parent is not null; parent = parent.Parent)
                foreach (string name in new[] { "global.json", "Directory.Build.props", "Directory.Build.targets",
                             "Directory.Packages.props", "NuGet.Config" })
                    if (!required.ContainsKey(Path.Combine(parent.FullName, name)))
                        throw new InvalidDataException("CWHLS3011: missing ancestor probe for " + name);
        }
        var directories = closure.GetProperty("directoryMembership").EnumerateArray().ToDictionary(
            row => Text(row, "path"), row => Text(row, "sha256"), paths);
        var results = new Dictionary<string, (string Result, string? Sha)>(paths);
        var enumerated = new HashSet<string>(paths);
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
        // Manifest membership alone does not establish a successful evaluator open.
        void RequireOpen(string path, string? digest = null)
        {
            if (!results.TryGetValue("Open:" + path, out var observed) || observed.Result != "Present" ||
                digest is not null && observed.Sha != digest)
                throw new InvalidDataException("CWHLS3011: missing or mismatched evaluator open for " + path);
        }
        foreach (var node in closure.GetProperty("nodes").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            RequireOpen(Text(node, "path"), Text(node, "projectSha256"));
            var assets = node.GetProperty("projectAssets");
            RequireOpen(Text(assets, "path"), Text(assets, "sha256"));
            int order = 0;
            foreach (var import in node.GetProperty("imports").EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (Integer(import, "order") != order++)
                    throw new InvalidDataException("CWHLS3011: non-contiguous import order.");
                RequireOpen(Text(import, "owner"));
                RequireOpen(Text(import, "path"));
            }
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
            challenge, interval, openByDigest, token);

    /// <summary>Require a structured isolation receipt before issuing the observer signing input.</summary>
    public CoreHlsExecutionEvidenceV1 PrepareIsolatedExecutionEvidence(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string requestSha256, CoreHlsExecutionChallengeV1 challenge, CoreHlsIntervalPinsV1 interval,
        Func<string, CancellationToken, Stream> openByDigest, CancellationToken token = default)
        => PrepareExecutionEvidence(request, evaluation, evaluationSha256, manifestSha256, requestSha256,
            challenge, interval, openByDigest, token);

    private static void ValidateManifest(JsonElement root)
    {
        string project = Text(root, "rootProject");
        string sdk = Text(root, "sdkDirectory");
        if (Text(root, "schema") != "hybridcpu.hardwarebridge.csharp-hls-exact-evaluation-contract/v1" ||
            Text(root, "contractVersion") != "1.0.0-rc.1" || Text(root, "owner") != "HardwareBridge" ||
            Text(root, "approvalStatus") != "pending-owner-review" ||
            !Path.IsPathFullyQualified(project) || Path.GetFullPath(project) != project ||
            !Path.IsPathFullyQualified(sdk) || Path.GetFullPath(sdk) != sdk ||
            root.GetProperty("pins").GetArrayLength() is < 1 or > 20000 ||
            root.GetProperty("globalProperties").ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("CWHLS3011: unsupported SDK manifest.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.GetProperty("globalProperties").EnumerateObject())
            if (string.IsNullOrWhiteSpace(property.Name) || !names.Add(property.Name) ||
                property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("CWHLS3011: ambiguous or malformed MSBuild global property.");
    }

    /// <summary>Keep alive from before evaluation through evidence persistence. The host
    /// must separately prevent new directory entries and writable mappings.</summary>
    public sealed class InputLease : IDisposable
    {
        private readonly Stack<IDisposable> handles = new();
        private int closed;
        internal readonly Dictionary<string, (long Length, string Sha)> Files = new(StringComparer.Ordinal);
        internal readonly CoreHlsExecutionChallengeV1 Challenge;
        internal readonly string Manifest, Compiler, Probe;
        internal readonly string RootProjectSha256;
        internal readonly string? RuntimeIdentifier;
        internal readonly DateTimeOffset Acquired;
        internal readonly long StartedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        internal readonly DateTimeOffset StartedUtc = DateTimeOffset.UtcNow;

        internal InputLease(CoreHlsExecutionChallengeV1 challenge, ReadOnlyMemory<byte> manifest,
            string manifestSha256, string executor, string probe, string compiler, CancellationToken token)
        {
            Challenge = challenge;
            if (challenge.StartUtc.Offset != TimeSpan.Zero || challenge.EndUtc.Offset != TimeSpan.Zero ||
                StartedUtc < challenge.StartUtc || StartedUtc >= challenge.EndUtc)
                throw new InvalidDataException("Input lease requires a live UTC challenge.");
            Manifest = manifestSha256;
            Compiler = compiler;
            Probe = probe;
            var parents = new HashSet<string>(StringComparer.Ordinal);
            var held = new Dictionary<string, (string Path, string Sha)>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            long remaining = 4L << 30;
            try
            {
                handles.Push(AcquireDeploymentLease(challenge.Deployment, token));
                var bytes = CoreHlsCompilationRequestV1.CopyPinned(manifest, manifestSha256,
                    2 * 1024 * 1024, "SDK manifest", token);
                using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
                    { AllowDuplicateProperties = false, MaxDepth = 32 });
                var root = doc.RootElement;
                ValidateManifest(root);
                foreach (var row in root.GetProperty("pins").EnumerateArray())
                {
                    string path = Text(row, "path"), sha = Text(row, "sha256");
                    long length = Integer(row, "byteLength");
                    if (length is < 0 or > 128L * 1024 * 1024 || (remaining -= length) < 0 ||
                        !Files.TryAdd(path, (length, sha)))
                        throw new InvalidDataException("Ambiguous or oversized SDK inventory.");
                    Hold(path, sha, length);
                }
                if (!Files.TryGetValue(Text(root, "rootProject"), out var project) ||
                    !Files.TryGetValue(Text(root, "contractPath"), out var contract) ||
                    contract.Sha != Text(root, "contractSha256"))
                    throw new InvalidDataException("CWHLS3011: missing approved project or contract pin.");
                RootProjectSha256 = project.Sha;
                foreach (var property in root.GetProperty("globalProperties").EnumerateObject())
                    if (property.Name.Equals("RuntimeIdentifier", StringComparison.OrdinalIgnoreCase))
                        RuntimeIdentifier = property.Value.GetString();
                Hold(executor, challenge.ExecutorSha256, null);
                Hold(probe, challenge.ProbeSha256, null);
                Hold(compiler, challenge.CompilerSha256, null);
                Acquired = DateTimeOffset.UtcNow;
                if (Acquired < StartedUtc) throw new InvalidDataException("Clock moved backwards during lease acquisition.");
                CheckLive();
            }
            catch { Dispose(); throw; }

            void Hold(string path, string digest, long? length)
            {
                token.ThrowIfCancellationRequested();
                if (!IsSha(digest) || !digest.All(char.IsAsciiHexDigitLower) ||
                    !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                    Path.GetFullPath(path) != path || path.AsSpan(2).Contains(':') ||
                    new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
                    throw new InvalidDataException("Noncanonical input path or digest.");
                if (!held.TryAdd(path, (path, digest)))
                {
                    if (held[path] != (path, digest)) throw new InvalidDataException("Conflicting input identity.");
                    return;
                }
                var stack = new Stack<string>();
                for (var dir = new FileInfo(path).Directory; dir?.Parent is not null; dir = dir.Parent)
                {
                    if (stack.Count >= 128) throw new InvalidDataException("Input path too deep.");
                    stack.Push(dir.FullName);
                }
                foreach (string parent in stack)
                    if (parents.Add(parent))
                    {
                        if (parents.Count > 20000) throw new InvalidDataException("Too many input directories.");
                        handles.Push(GeneratedOutputCapture.PinDirectoryIdentity(parent));
                    }
                var stream = GeneratedOutputCapture.OpenPinnedRead(path);
                handles.Push(stream);
                if (stream.Length > 256L * 1024 * 1024 || length.HasValue && stream.Length != length ||
                    Convert.ToHexStringLower(SHA256.HashDataAsync(stream, token).GetAwaiter().GetResult()) != digest)
                    throw new InvalidDataException("Input differs from approved content.");
            }
        }

        internal void CheckLive()
        {
            if (Volatile.Read(ref closed) != 0) throw new ObjectDisposedException(nameof(InputLease));
            if (DateTimeOffset.UtcNow < Acquired || DateTimeOffset.UtcNow >= Challenge.EndUtc ||
                System.Diagnostics.Stopwatch.GetElapsedTime(StartedTimestamp) >= Challenge.EndUtc - StartedUtc)
                throw new InvalidDataException("Input lease expired or clock moved backwards.");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            while (handles.TryPop(out var handle)) handle.Dispose();
        }
    }

    public static InputLease AcquireInputLease(CoreHlsExecutionChallengeV1 challenge,
        ReadOnlyMemory<byte> manifest, string manifestSha256, string executorPath, string probePath,
        string compilerPath, CancellationToken token = default) =>
        new(challenge, manifest, manifestSha256, executorPath, probePath, compilerPath, token);

    /// <summary>Opt-in signing envelope. Never infer isolated provenance from a v1 signature.</summary>
    public CoreHlsExecutionEvidenceV1 PrepareScopedExecutionEvidence(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string requestSha256, CoreHlsExecutionChallengeV1 challenge, CoreHlsIntervalPinsV1 interval,
        CoreHlsExecutionScopeV2 scope, InputLease lease, Func<string, CancellationToken, Stream> openByDigest,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(interval);
        token.ThrowIfCancellationRequested();
        if (!WindowsAppContainerV1.IsProfileSid(scope.AppContainerSid) || scope.AttemptId == Guid.Empty || scope.RequestSha256 != requestSha256 ||
            !IsSha(scope.RequestSha256) || !scope.RequestSha256.All(char.IsAsciiHexDigitLower) ||
            !IsSha(scope.SnapshotSha256) || !scope.SnapshotSha256.All(char.IsAsciiHexDigitLower) ||
            !IsSha(scope.SelectionSha256) || !scope.SelectionSha256.All(char.IsAsciiHexDigitLower) ||
            !IsSha(scope.SessionSha256) || !scope.SessionSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("CWHLS3011: invalid invocation or request scope.");
        lease.CheckLive();
        if (lease.Challenge != challenge || lease.Manifest != manifestSha256 || lease.Acquired > interval.ObservationStartedUtc)
            throw new InvalidDataException("CWHLS3011: missing interval input protection.");
        return PrepareEvidenceCore(request, evaluation, evaluationSha256, manifestSha256,
            requestSha256, challenge, interval, openByDigest, token, scope, lease);
    }

    private CoreHlsExecutionEvidenceV1 PrepareEvidenceCore(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string requestSha256, CoreHlsExecutionChallengeV1 challenge, CoreHlsIntervalPinsV1 interval,
        Func<string, CancellationToken, Stream> openByDigest, CancellationToken token,
        CoreHlsExecutionScopeV2? scope = null, InputLease? lease = null)
    {
        long clockTimestamp = lease?.StartedTimestamp ?? System.Diagnostics.Stopwatch.GetTimestamp();
        DateTimeOffset clockStart = lease?.StartedUtc ?? DateTimeOffset.UtcNow;
        ArgumentNullException.ThrowIfNull(challenge);
        ArgumentNullException.ThrowIfNull(interval);
        ArgumentNullException.ThrowIfNull(openByDigest);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("No qualified Linux execution observer is configured.");
        if (!string.Equals(Path.GetFullPath(challenge.SourceRoot), challenge.SourceRoot, StringComparison.Ordinal) ||
            challenge.SourceRoot.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Expected a canonical local source root.");
        if (string.IsNullOrWhiteSpace(challenge.BuildRunId) || challenge.BuildRunId.Length > 128 || challenge.BuildRunId.Any(char.IsControl))
            throw new InvalidDataException("Invalid execution challenge build identity.");
        if (challenge.StartUtc.Offset != TimeSpan.Zero || challenge.EndUtc.Offset != TimeSpan.Zero ||
            challenge.StartUtc >= challenge.EndUtc || challenge.StartUtc > DateTimeOffset.UtcNow ||
            DateTimeOffset.UtcNow >= challenge.EndUtc || string.IsNullOrWhiteSpace(challenge.Owner) ||
            challenge.Owner.Length > 256 || challenge.Owner.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(challenge.SourceRoot) || challenge.Deployment is null)
            throw new InvalidDataException("Invalid owner, source root or execution challenge window.");
        foreach (string digest in new[] { challenge.NonceSha256, challenge.ExecutorSha256, challenge.ProbeSha256,
                     challenge.CompilerSha256, challenge.ObserverKeySha256, challenge.EnvironmentSha256, challenge.BaselineSha256,
                     challenge.Deployment.AssemblySha256, challenge.Deployment.CoreLibSha256, challenge.Deployment.ProcessImageSha256 })
            if (!IsSha(digest) || !digest.All(char.IsAsciiHexDigitLower))
                throw new InvalidDataException("Independent challenge requires lowercase SHA-256 pins.");
        if (interval.ObservationStartedUtc.Offset != TimeSpan.Zero || interval.ObservationFinishedUtc.Offset != TimeSpan.Zero ||
            interval.EvaluationStartedUtc.Offset != TimeSpan.Zero || interval.EvaluationFinishedUtc.Offset != TimeSpan.Zero ||
            interval.ObservationStartedUtc < challenge.StartUtc || interval.EvaluationStartedUtc < interval.ObservationStartedUtc ||
            interval.EvaluationFinishedUtc <= interval.EvaluationStartedUtc ||
            interval.ObservationFinishedUtc <= interval.EvaluationFinishedUtc ||
            interval.ObservationFinishedUtc > DateTimeOffset.UtcNow || interval.ObservationFinishedUtc > challenge.EndUtc)
            throw new InvalidDataException("Invalid evaluation or observer interval.");
        if (scope is null) VerifyDeployment(challenge.Deployment, token);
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
            bool repeated = seen.TryGetValue(digest, out long previousLength);
            if (length < 1 || length > limit || (repeated ? length != previousLength : length > budget))
                throw new InvalidDataException("Raw evidence exceeds budget for " + role);
            if (!repeated) budget -= length;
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
            (closure, report) =>
            {
                CheckIntervalIndex(
                    Read("observerInterval", interval.ObserverIntervalSha256, 16 * MiB, keep: true),
                    challenge, interval, report, request.Run, closure, token);
                Read("executor", challenge.ExecutorSha256, 256 * MiB);
                Read("runManifest", report.RunManifestSha256, 16 * MiB);
                using var manifest = JsonDocument.Parse(
                    Read("sdkInputManifest", report.ManifestSha256, 2 * MiB, keep: true),
                    new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
                var approved = manifest.RootElement;
                ValidateManifest(approved);
                var files = closure.GetProperty("files");
                if (Text(closure, "rootProject") != Text(approved, "rootProject") ||
                    Text(closure, "sdkDirectory") != Text(approved, "sdkDirectory") ||
                    !JsonElement.DeepEquals(closure.GetProperty("globalProperties"), approved.GetProperty("globalProperties")) ||
                    files.GetArrayLength() != approved.GetProperty("pins").GetArrayLength())
                    throw new InvalidDataException("CWHLS3011: evaluation differs from the approved invocation.");
                var inventory = new Dictionary<string, (long Length, string Sha)>(StringComparer.Ordinal);
                foreach (var file in files.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (!inventory.TryAdd(Text(file, "path"), (Integer(file, "byteLength"), Text(file, "sha256"))))
                        throw new InvalidDataException("CWHLS3011: duplicate evaluation input.");
                }
                if (!inventory.TryGetValue(Text(approved, "contractPath"), out var contract) ||
                    contract.Sha != Text(approved, "contractSha256"))
                    throw new InvalidDataException("CWHLS3011: normative contract differs from approval.");
                long remaining = 4L << 30;
                foreach (var pin in approved.GetProperty("pins").EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    string path = Text(pin, "path");
                    if (!inventory.Remove(path, out var actual) ||
                        actual != (Integer(pin, "byteLength"), Text(pin, "sha256")) ||
                        actual.Length is < 0 or > 128L * MiB || (remaining -= actual.Length) < 0 ||
                        lease is not null && (!lease.Files.TryGetValue(path, out var held) || held != actual))
                        throw new InvalidDataException("CWHLS3011: evaluation input differs from approval or lease.");
                }
            }, scope?.SnapshotSha256);
        // Core ReviewExecution bounds each raw row independently of the request transport.
        Read("capture", binding.CaptureSha256, Math.Min(CoreCSharpHlsRequestV2.MaxRequestBytes, 256 * MiB));
        Read("fileSystemTrace", interval.FileSystemTraceSha256, 256 * MiB);
        Read("runtimeTrace", interval.RuntimeTraceSha256, 64 * MiB);
        var isolation = Read("isolationReceipt", interval.IsolationReceiptSha256, 4 * MiB, keep: true);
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
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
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
            var rows = ReadJsonLines(log, 3, "launch evidence");
            if (scope is not null && (Text(rows[0], "stdio") != "no-inherited-handles" ||
                Text(rows[0], "environment") != "allowlist-private-temp" ||
                Text(rows[0], "targetExecutablePath") != lease!.Compiler ||
                Text(rows[2], "verifiedProbePath") != lease.Probe || Text(rows[2], "verifiedAppContainerSid") != scope.AppContainerSid ||
                !Boolean(rows[2], "childProcessTreeExitConfirmed")))
                throw new InvalidDataException("CWHLS3011: LPAC identity or process drain mismatch.");
            // The v1 Core reader has a closed role set. Scoped evidence also
            // requires the actual output bytes, in pinned launch log order.
            if (scope is not null)
            {
                var outputs = rows[2].GetProperty("compilerOutputPins");
                if (outputs.GetArrayLength() is < 1 or > 2)
                    throw new InvalidDataException("CWHLS3011: missing or excessive Csc outputs.");
                int ordinal = 0;
                foreach (var output in outputs.EnumerateArray())
                {
                    string digest = Text(output, "sha256");
                    Read(ScopedCompilerOutputRoles[ordinal++], digest, 128 * MiB, node.NodeKey);
                    if (seen[digest] != Integer(output, "bytes"))
                        throw new InvalidDataException("CWHLS3011: Csc output length mismatch: " + node.NodeKey);
                }
            }
            foreach (var row in rows)
            {
                DateTimeOffset time = row.GetProperty("timestampUtc").GetDateTimeOffset();
                if (time.Offset != TimeSpan.Zero || time < previous || time > interval.ObservationFinishedUtc ||
                    time > DateTimeOffset.UtcNow)
                    throw new InvalidDataException("Launch outside observer interval: " + node.NodeKey);
                previous = time;
            }
        }
        string schema = scope is null ? CoreHlsExecutionEvidenceV1.Schema : CoreHlsExecutionEvidenceV1.IsolatedSchema;
        string bindingSha256 = Convert.ToHexStringLower(SHA256.HashData(binding.ToCoreJson()));
        object payload = scope is null
            ? new { schema, challenge, interval, bindingSha256, binding, raw,
                sdkClosureComplete = false, admission = "NotAdmitted" }
            : new { schema, scope, isolationReceiptSchema = IsolationReceiptSchema,
                challenge, interval, bindingSha256, binding, raw,
                sdkClosureComplete = false, admission = "NotAdmitted" };
        byte[] statement = JsonSerializer.SerializeToUtf8Bytes(payload,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        if (statement.Length > MiB || DateTimeOffset.UtcNow > challenge.EndUtc)
            throw new InvalidDataException("Execution statement exceeded size or time budget.");
        _snapshots.CheckObservedRequest(request, token, scope?.SnapshotSha256);
        lease?.CheckLive();
        token.ThrowIfCancellationRequested();
        return new(statement, challenge, interval.ObservationFinishedUtc, scope, clockStart, clockTimestamp);
    }
}
