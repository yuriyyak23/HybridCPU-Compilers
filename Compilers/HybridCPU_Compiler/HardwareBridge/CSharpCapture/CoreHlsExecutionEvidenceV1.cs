using System.Security.Cryptography;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;
using System.Reflection;
using Microsoft.Win32.SafeHandles;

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
    string IsolationReceiptSha256, string SourceObservationSha256, string? GeneratorRequestPinsSha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompilerWitnessSha256 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompilerWitnessKeySha256 { get; init; }
}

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
    public const string InventorySchema = "hardwarebridge/execution-evidence/v3";
    public const string WitnessSchema = "hardwarebridge/execution-evidence/v4";
    public string StatementSchema { get; }
    private readonly byte[] statement;
    private readonly CoreHlsExecutionChallengeV1 challenge;
    private readonly CoreHlsExecutionScopeV2? scope;
    private int consumptionStarted;
    private readonly DateTimeOffset expires;
    private readonly DateTimeOffset issued;
    private readonly long issuedTimestamp;
    internal CoreHlsExecutionEvidenceV1(byte[] bytes, CoreHlsExecutionChallengeV1 challenge,
        DateTimeOffset observedUntil, CoreHlsExecutionScopeV2? scope, DateTimeOffset clockStart, long clockTimestamp,
        string statementSchema)
    {
        StatementSchema = statementSchema;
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
        VerifyDetached(statement, challenge.ObserverKeySha256, subjectPublicKeyInfo, signature);
        token.ThrowIfCancellationRequested();
        CheckFreshness();
    }

    internal static void VerifyDetached(ReadOnlySpan<byte> statement, string approvedKeySha256,
        ReadOnlySpan<byte> subjectPublicKeyInfo, ReadOnlySpan<byte> signature)
    {
        if (subjectPublicKeyInfo.Length is < 1 or > 1024 || signature.Length != 64)
            throw new InvalidDataException("Expected a bounded P-256 key and P1363 signature.");
        byte[] key = subjectPublicKeyInfo.ToArray();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(key), Convert.FromHexString(approvedKeySha256)))
            throw new CryptographicException("Signing key differs from the external approval.");
        using ECDsa verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(key, out int count);
        if (count != key.Length || verifier.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            !verifier.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key) ||
            !verifier.VerifyData(statement, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Invalid detached signature.");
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
        DateTimeOffset now = DateTimeOffset.UtcNow;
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
        IsolationReceipt? receipt = JsonSerializer.Deserialize<IsolationReceipt>(frozen, ObserverWire);
        if (receipt is null || receipt.Schema != IsolationReceiptSchema ||
            binding.BuildRunId != challenge.BuildRunId ||
            interval.ObservationStartedUtc.Offset != TimeSpan.Zero || interval.ObservationFinishedUtc.Offset != TimeSpan.Zero ||
            interval.ObservationStartedUtc < challenge.StartUtc || interval.ObservationFinishedUtc > challenge.EndUtc ||
            interval.ObservationStartedUtc >= interval.ObservationFinishedUtc ||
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
    public static string ScopedInventoryEvidenceSchema => CoreHlsExecutionEvidenceV1.InventorySchema;
    public static string ScopedWitnessEvidenceSchema => CoreHlsExecutionEvidenceV1.WitnessSchema;

    public static FileStream OpenRawImportFile(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.GetFullPath(path) != path || new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw new InvalidDataException("CWHLS3011: raw import requires a local canonical path.");
        return GeneratedOutputCapture.OpenPinnedRead(path);
    }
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
        JsonElement closure, IReadOnlyDictionary<string, EvaluationFile> files, CancellationToken token)
    {
        ObserverInterval? index = JsonSerializer.Deserialize<ObserverInterval>(bytes, ObserverWire);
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

        Dictionary<string, (CoreHlsCaptureRunEvidenceV1 Evidence, HardwareBridgeCscFileIoObservationResultV2 Observation)> launches = run.ReferencedNodeObservations.ToDictionary(n => n.Evidence.NodeKey,
            n => (n.Evidence, n.Observation), StringComparer.Ordinal);
        launches.Add(run.Evidence!.NodeKey, (run.Evidence, run.FileObservation!));
        HashSet<ulong> children = new HashSet<ulong>();
        foreach (ObserverNode? node in index.Nodes)
        {
            token.ThrowIfCancellationRequested();
            if (node is null || !launches.Remove(node.NodeKey, out (CoreHlsCaptureRunEvidenceV1 Evidence, HardwareBridgeCscFileIoObservationResultV2 Observation) pair) ||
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
        StringComparer paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        HashSet<string> images = new HashSet<string>(paths);
        foreach (string path in index.LoadedImages)
            if (string.IsNullOrWhiteSpace(path) || !files.ContainsKey(path) || !images.Add(path))
                throw new InvalidDataException("CWHLS3011: duplicate or unpinned evaluator image.");
        JsonElement runtime = closure.GetProperty("runtime");
        if (!images.Contains(Text(runtime, "processPath")) ||
            runtime.GetProperty("assemblies").EnumerateArray().Any(a =>
                !images.Contains(Text(a, "path"))))
            throw new InvalidDataException("CWHLS3011: missing evaluator runtime image.");
        Dictionary<string, bool> required = closure.GetProperty("ancestorProbes").EnumerateArray().ToDictionary(
            row => Text(row, "path"), row => Boolean(row, "exists"), paths);
        if (closure.TryGetProperty("evaluationEvidence", out JsonElement evaluator))
            foreach (JsonElement missing in evaluator.GetProperty("negativeProbes").EnumerateArray())
                required.TryAdd(missing.GetString()!, false);
        foreach (JsonElement node in closure.GetProperty("nodes").EnumerateArray())
        {
            DirectoryInfo directory = new FileInfo(Text(node, "path")).Directory
                ?? throw new InvalidDataException("CWHLS3011: missing project directory.");
            if (!required.ContainsKey(Path.Combine(directory.FullName, "packages.lock.json")))
                throw new InvalidDataException("CWHLS3011: missing project package lock probe.");
            if (node.GetProperty("packageLock") is { ValueKind: JsonValueKind.Object } packageLock &&
                !required.GetValueOrDefault(Text(packageLock, "path")))
                throw new InvalidDataException("CWHLS3011: package lock differs from the observed inventory.");
            for (DirectoryInfo? parent = directory; parent is not null; parent = parent.Parent)
                foreach (string name in new[] { "global.json", "Directory.Build.props", "Directory.Build.targets",
                             "Directory.Packages.props", "NuGet.Config" })
                    if (!required.ContainsKey(Path.Combine(parent.FullName, name)))
                        throw new InvalidDataException("CWHLS3011: missing ancestor probe for " + name);
        }
        Dictionary<string, string> directories = closure.GetProperty("directoryMembership").EnumerateArray().ToDictionary(
            row => Text(row, "path"), row => Text(row, "sha256"), paths);
        Dictionary<string, (string Result, string? Sha)> results = new Dictionary<string, (string Result, string? Sha)>(paths);
        HashSet<string> enumerated = new HashSet<string>(paths);
        long sequence = -1;
        DateTimeOffset previous = pins.EvaluationStartedUtc;
        foreach (ObserverProbe? probe in index.Probes)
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
                ("Open", "Present") => files.TryGetValue(probe.Path, out EvaluationFile? pin)
                    ? probe.Sha256 == pin.Sha
                    : evaluator.ValueKind == JsonValueKind.Object &&
                        directories.TryGetValue(probe.Path, out var membership) && probe.Sha256 == membership,
                ("Enumerate", "Present") => directories.TryGetValue(probe.Path, out var digest) && probe.Sha256 == digest,
                _ => false
            };
            if (!valid || results.TryGetValue(probe.Operation + ":" + probe.Path, out (string Result, string? Sha) old) && old != (probe.Result, probe.Sha256))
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
            if (!results.TryGetValue("Open:" + path, out (string Result, string? Sha) observed) || observed.Result != "Present" ||
                digest is not null && observed.Sha != digest)
                throw new InvalidDataException("CWHLS3011: missing or mismatched evaluator open for " + path);
        }
        foreach (JsonElement node in closure.GetProperty("nodes").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            RequireOpen(Text(node, "path"), Text(node, "projectSha256"));
            if (evaluator.ValueKind == JsonValueKind.Object)
                foreach (JsonElement package in node.GetProperty("observations").GetProperty("packages").EnumerateArray())
                    RequireOpen(Text(package, "archivePath"), Text(package, "contentSha256"));
            JsonElement assets = node.GetProperty("projectAssets");
            RequireOpen(Text(assets, "path"), Text(assets, "sha256"));
            foreach (JsonElement import in node.GetProperty("imports").EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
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
        if (root.EnumerateObject().Count() != 10 ||
            Text(root, "schema") != "hybridcpu.hardwarebridge.csharp-hls-exact-evaluation-contract/v1" ||
            Text(root, "contractVersion") != "1.0.0-rc.1" || Text(root, "owner") != "HardwareBridge" ||
            Text(root, "approvalStatus") != "pending-owner-review" ||
            !Path.IsPathFullyQualified(project) || Path.GetFullPath(project) != project ||
            !Path.IsPathFullyQualified(sdk) || Path.GetFullPath(sdk) != sdk ||
            root.GetProperty("pins").GetArrayLength() is < 1 or > 20000 ||
            root.GetProperty("globalProperties").ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("CWHLS3011: unsupported SDK manifest.");
        foreach (JsonElement row in root.GetProperty("pins").EnumerateArray())
            if (row.EnumerateObject().Count() != 3)
                throw new InvalidDataException("CWHLS3011: unsupported SDK file pin shape.");
        HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in root.GetProperty("globalProperties").EnumerateObject())
            if (string.IsNullOrWhiteSpace(property.Name) || !names.Add(property.Name) ||
                property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("CWHLS3011: ambiguous or malformed MSBuild global property.");
    }

    /// <summary>Keep alive from before evaluation through evidence persistence. The host
    /// must separately prevent new directory entries and writable mappings.</summary>
    public sealed class InputLease : IDisposable
    {
        private readonly Stack<IDisposable> handles = new();
        private readonly Dictionary<string, FileStream> inputs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FileStream> leasedByDigest = new(StringComparer.Ordinal);
        private int closed;
        internal readonly Dictionary<string, (long Length, string Sha)> Files = new(StringComparer.Ordinal);
        internal readonly CoreHlsExecutionChallengeV1 Challenge;
        internal CoreHlsDeploymentApprovalV1? Approval { get; }
        private HashSet<string>? approvedDirectories;
        // Built once from handles authenticated by this lease. No compiler
        // results or authority decisions are shared across invocations.
        private readonly Dictionary<string, List<string>> assets = new(StringComparer.Ordinal);
        private readonly List<(string Path, string Sha)> projectFiles = [];
        internal readonly string Manifest, Compiler, Probe;
        internal readonly string RootProjectSha256, RootProject, SdkDirectory;
        internal readonly IReadOnlyDictionary<string, string> GlobalProperties;
        internal string? RuntimeIdentifier => GlobalProperties.GetValueOrDefault("RuntimeIdentifier");
        internal readonly DateTimeOffset Acquired;
        internal readonly long StartedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        internal readonly DateTimeOffset StartedUtc = DateTimeOffset.UtcNow;

        internal InputLease(CoreHlsExecutionChallengeV1 challenge, ReadOnlyMemory<byte> manifest,
            string manifestSha256, string executor, string probe, string compiler, CancellationToken token,
            CoreHlsDeploymentApprovalV1? approval = null)
        {
            ArgumentNullException.ThrowIfNull(challenge);
            ValidateChallenge(challenge);
            Approval = approval;
            Challenge = challenge;
            if (challenge.StartUtc.Offset != TimeSpan.Zero || challenge.EndUtc.Offset != TimeSpan.Zero ||
                StartedUtc < challenge.StartUtc || StartedUtc >= challenge.EndUtc)
                throw new InvalidDataException("Input lease requires a live UTC challenge.");
            Manifest = manifestSha256;
            Compiler = compiler;
            Probe = probe;
            HashSet<string> parents = new HashSet<string>(StringComparer.Ordinal);
            Dictionary<string, (string Path, string Sha)> held = new Dictionary<string, (string Path, string Sha)>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            long remaining = 4L << 30;
            try
            {
                handles.Push(AcquireDeploymentLease(challenge.Deployment, token));
                var bytes = CoreHlsCompilationRequestV1.CopyPinned(manifest, manifestSha256,
                    2 * 1024 * 1024, "SDK manifest", token);
                using JsonDocument doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
                    { AllowDuplicateProperties = false, MaxDepth = 32 });
                JsonElement root = doc.RootElement;
                ValidateManifest(root);
                foreach (JsonElement row in root.GetProperty("pins").EnumerateArray())
                {
                    string path = Text(row, "path"), sha = Text(row, "sha256");
                    long length = Integer(row, "byteLength");
                    if (length is < 0 or > 128L * 1024 * 1024 || (remaining -= length) < 0 ||
                        !Files.TryAdd(path, (length, sha)))
                        throw new InvalidDataException("Ambiguous or oversized SDK inventory.");
                    Hold(path, sha, length);
                    if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                        projectFiles.Add((path, sha));
                    if (approval is not null)
                    {
                        if (!assets.TryGetValue(sha, out List<string>? paths)) assets.Add(sha, paths = []);
                        paths.Add(path.Replace('\\', '/'));
                    }
                }
                if (!Files.TryGetValue(Text(root, "rootProject"), out (long Length, string Sha) project) ||
                    !Files.TryGetValue(Text(root, "contractPath"), out (long Length, string Sha) contract) ||
                    contract.Sha != Text(root, "contractSha256"))
                    throw new InvalidDataException("CWHLS3011: missing approved project or contract pin.");
                RootProjectSha256 = project.Sha;
                RootProject = Text(root, "rootProject");
                SdkDirectory = Text(root, "sdkDirectory");
                GlobalProperties = root.GetProperty("globalProperties").EnumerateObject().ToDictionary(
                    property => property.Name, property => property.Value.GetString()!, StringComparer.OrdinalIgnoreCase);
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
                RequireLiveWindow(StartedUtc);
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
                Stack<string> stack = new Stack<string>();
                for (DirectoryInfo? dir = new FileInfo(path).Directory; dir?.Parent is not null; dir = dir.Parent)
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
                FileStream stream = GeneratedOutputCapture.OpenPinnedRead(path);
                handles.Push(stream);
                if (length.HasValue) inputs.Add(path, stream);
                long openedLength = stream.Length;
                if (openedLength > 256L * 1024 * 1024 || length.HasValue && openedLength != length ||
                    !MatchesPinnedContent(stream, openedLength, digest, token))
                    throw new InvalidDataException("Input differs from approved content.");
                leasedByDigest.TryAdd(digest, stream);
                RequireLiveWindow(StartedUtc);
            }
        }

        // The apphost pin alone does not identify the compiler that runs the
        // hook. All HC companions must be held by the approved input lease.
        public void RequireWitnessCompilerBundle(CancellationToken token)
        {
            CheckLive();
            if (Approval is null || !string.Equals(Path.GetFileName(Compiler), "csc.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("CWHLS3011: missing approved HC compiler.");
            string root = Path.GetDirectoryName(Compiler)!;
            foreach (string name in new[] { "csc.dll", "csc.runtimeconfig.json", "HardwareBridge.CSharpCapture.dll",
                         "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" })
            {
                token.ThrowIfCancellationRequested();
                string path = Path.Combine(root, name);
                if (!Files.TryGetValue(path, out var pin) || pin.Length <= 0 ||
                    !inputs.TryGetValue(path, out var held) || held.Length != pin.Length)
                    throw new InvalidDataException("CWHLS3011: missing leased HC companion: " + name);
            }
            CheckLive();
        }

        // Only a digest already verified during acquisition may be materialized.
        // Positional reads leave all live lease cursors untouched.
        public byte[] CopyLeasedRawInput(string digest, CancellationToken token)
        {
            CheckLive();
            token.ThrowIfCancellationRequested();
            if (!leasedByDigest.TryGetValue(digest, out var stream) ||
                stream.Length is < 1 or > 256L * 1024 * 1024)
                throw new InvalidDataException("CWHLS3011: raw role missing from import and input lease: " + digest);
            byte[] data = GC.AllocateUninitializedArray<byte>((int)stream.Length);
            for (int position = 0; position < data.Length;)
            {
                token.ThrowIfCancellationRequested();
                int count = RandomAccess.Read(stream.SafeFileHandle,
                    data.AsSpan(position, Math.Min(65536, data.Length - position)), position);
                if (count == 0) throw new EndOfStreamException("Short leased raw input.");
                position += count;
            }
            if (stream.Length != data.Length || Convert.ToHexStringLower(SHA256.HashData(data)) != digest)
                throw new InvalidDataException("CWHLS3011: leased raw bytes changed.");
            CheckLive();
            token.ThrowIfCancellationRequested();
            return data;
        }

        // A project hash alone does not distinguish identical project files in
        // different directories. Match only leased files, without probing disk.
        internal void CheckProjectInstances(JsonElement snapshot, CancellationToken token)
        {
            CheckLive();
            Dictionary<string, string?> candidates = new Dictionary<string, string?>(StringComparer.Ordinal);
            int comparisons = 200000;
            var installationRoot = Directory.GetParent(Path.TrimEndingDirectorySeparator(SdkDirectory))?.Parent?.FullName;
            foreach ((string? path, string? sha) in projectFiles)
            {
                token.ThrowIfCancellationRequested();
                if (PathComparer.Equals(path, RootProject)) continue;
                string key = Path.Combine(Path.GetDirectoryName(path)!, sha);
                if (!candidates.TryAdd(key, path)) candidates[key] = null;
            }
            // NuGet identity is case-insensitive. Asset spelling is part of
            // the request. Multiple package roots cannot establish ownership.
            bool Package(string relative, string digest)
            {
                int first = relative.IndexOf('/');
                int second = relative.IndexOf('/', first + 1);
                if (first <= 0 || second <= first + 1 || !assets.TryGetValue(digest, out List<string>? paths)) return false;
                string identity = "/" + relative[..second], suffix = relative[second..];
                bool found = false;
                foreach (string path in paths)
                {
                    if (--comparisons < 0) throw new InvalidDataException("Package input comparison budget exceeded.");
                    if (!path.EndsWith(suffix, StringComparison.Ordinal) ||
                        !path.AsSpan(0, path.Length - suffix.Length).EndsWith(identity, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (found) return false;
                    found = true;
                }
                return found;
            }
            void Match(JsonElement node, bool root)
            {
                token.ThrowIfCancellationRequested();
                string source = Text(node, "sourceRoot");
                string sha = Text(node, "projectSha256");
                if (!Path.IsPathFullyQualified(source) || Path.GetFullPath(source) != source ||
                    (root ? Path.TrimEndingDirectorySeparator(source) != Path.GetDirectoryName(RootProject) ||
                            sha != RootProjectSha256
                          : !candidates.Remove(Path.Combine(source, sha), out var path) || path is null))
                    throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale,
                        "CWHLS3001: missing or ambiguous leased project for " + source);
                // A manifest and a request can each be valid while describing
                // different source bytes. Join each ordinary source by full path.
                Dictionary<string, string> generated = new Dictionary<string, string>(StringComparer.Ordinal);
                if (node.TryGetProperty("generatedSources", out JsonElement outputs))
                    foreach (JsonElement output in outputs.EnumerateArray())
                        if (!generated.TryAdd(Text(output, "path"), Text(output, "sha256")))
                            throw new InvalidDataException("CWHLS1017: duplicate generated source.");
                HashSet<string> seen = new HashSet<string>(PathComparer);
                foreach (JsonElement row in node.GetProperty("sources").EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    string relative = Text(row, "path"), digest = Text(row, "sha256");
                    string full = Path.GetFullPath(relative, source);
                    if (!seen.Add(full) || (generated.Remove(relative, out var outputSha)
                        ? outputSha != digest
                        : !Files.TryGetValue(full, out (long Length, string Sha) input) || input.Sha != digest))
                        throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale,
                            "CWHLS3001: captured source differs from the leased inventory: " + full);
                }
                if (generated.Count != 0)
                    throw new InvalidDataException("CWHLS1017: generated source missing from captured inputs.");
                bool Pinned(string directory, string relative, string digest)
                {
                    string path = Path.GetFullPath(relative, directory);
                    return Path.GetRelativePath(directory, path).Replace('\\', '/') == relative &&
                        !relative.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(relative) &&
                        Files.TryGetValue(path, out (long Length, string Sha) pin) && pin.Sha == digest;
                }
                bool MatchesAsset(JsonElement row)
                {
                    string path = Text(row, "path"), digest = Text(row, "sha256");
                    int split = path.IndexOf('/');
                    if (split <= 0) return false;
                    string category = path[..split], relative = path[(split + 1)..];
                    if (category is "additional" or "embedded" or "analyzer-configs")
                        return Pinned(source, relative, digest);
                    if (category is not ("refs" or "analyzers" or "analyzer-dependencies")) return false;
                    int separator = relative.IndexOf('/');
                    if (separator <= 0) return false;
                    string origin = relative[..separator], asset = relative[(separator + 1)..];
                    if (origin == "project") return Pinned(source, asset, digest);
                    if (origin == "packages") return Package(asset, digest);
                    if (origin == "sdk" && category != "refs")
                        return installationRoot is not null && Pinned(installationRoot, asset, digest);
                    if (category != "refs" || origin != Text(node, "targetFramework") || asset.Contains('/')) return false;
                    if (origin == "netstandard2.0")
                        return Package("NETStandard.Library/2.0.3/build/netstandard2.0/ref/" + asset, digest);
                    if (installationRoot is null || !assets.TryGetValue(digest, out List<string>? matches)) return false;
                    string prefix = Path.Combine(installationRoot, "packs", "Microsoft.NETCore.App.Ref").Replace('\\', '/') + "/";
                    string suffix = "/ref/" + origin + "/" + asset;
                    bool found = false;
                    foreach (string candidate in matches)
                    {
                        if (--comparisons < 0) throw new InvalidDataException("Reference input comparison budget exceeded.");
                        if (!candidate.StartsWith(prefix, StringComparison.Ordinal) ||
                            !candidate.EndsWith(suffix, StringComparison.Ordinal) || candidate.Length <= prefix.Length + suffix.Length ||
                            candidate.AsSpan(prefix.Length, candidate.Length - prefix.Length - suffix.Length).Contains('/')) continue;
                        if (found) return false;
                        found = true;
                    }
                    return found;
                }
                if (Approval is not null)
                    foreach (JsonElement reference in node.GetProperty("metadataReferences").EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        if (!MatchesAsset(reference))
                            throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.FreshRunRequired,
                                "CWHLS3001: metadata reference missing or ambiguous in the current lease.");
                    }
                if (Approval is not null && node.TryGetProperty("generatorInputs", out JsonElement generator))
                    foreach (string kind in new[] { "analyzers", "additionalFiles", "analyzerConfigs",
                                 "embeddedFiles", "analyzerDependencies" })
                    {
                        if (!generator.TryGetProperty(kind, out JsonElement rows)) continue;
                        foreach (JsonElement row in rows.EnumerateArray())
                        {
                            token.ThrowIfCancellationRequested();
                            if (!MatchesAsset(row))
                                throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.FreshRunRequired,
                                    "CWHLS1017: generator input outside the current lease: " + kind);
                        }
                    }
                if (node.TryGetProperty("projectReferences", out JsonElement children))
                    foreach (JsonElement child in children.EnumerateArray()) Match(child, false);
            }
            Match(snapshot, true);
            CheckLive();
        }

        // A read lease pins existing files, but cannot by itself rule out new
        // SDK entries. Enumerate only the approved SDK, never a path from a
        // supplied report. The host still owns continuous write exclusion.
        internal HashSet<string> CheckSdkMembership(CancellationToken token)
        {
            CheckLive();
            string root = Path.TrimEndingDirectorySeparator(SdkDirectory);
            if (Path.GetDirectoryName(root) is null)
                throw new InvalidDataException("CWHLS3011: SDK membership cannot cover a volume root.");
            string prefix = root + Path.DirectorySeparatorChar;
            HashSet<string> pendingFiles = Files.Keys.Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.Ordinal);
            if (pendingFiles.Count == 0 || !pendingFiles.Contains(Path.Combine(root, "Microsoft.Build.dll")))
                throw new InvalidDataException("CWHLS3011: no leased evaluator in the approved SDK directory.");
            HashSet<string> directories = new HashSet<string>(StringComparer.Ordinal);
            Stack<string> pending = new Stack<string>();
            pending.Push(root);
            int remaining = 40000;
            long pathBudget = 64L << 20; // Same upper bound as the serialized evaluation graph.
            while (pending.TryPop(out string? directory))
            {
                token.ThrowIfCancellationRequested();
                using SafeFileHandle held = GeneratedOutputCapture.PinDirectoryIdentity(directory);
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    if (--remaining < 0 || (pathBudget -= System.Text.Encoding.UTF8.GetByteCount(path)) < 0)
                        throw new InvalidDataException("CWHLS3011: SDK membership exceeds the closure budget.");
                    FileAttributes attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("CWHLS3011: redirected SDK entry: " + path);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (pending.Count + directories.Count + 1 >= 20000)
                            throw new InvalidDataException("CWHLS3011: SDK directory budget exceeded.");
                        pending.Push(path);
                    }
                    else if (!pendingFiles.Remove(path))
                        throw new InvalidDataException("CWHLS3011: unapproved SDK entry: " + path);
                }
                GeneratedOutputCapture.VerifyRoot(directory, held);
                if (!directories.Add(directory))
                    throw new InvalidDataException("CWHLS3011: SDK membership changed: " + directory);
            }
            if (pendingFiles.Count != 0)
                throw new InvalidDataException("CWHLS3011: missing leased SDK files or directories.");
            if (Approval is { } approval)
            {
                HashSet<string>? previous = Volatile.Read(ref approvedDirectories);
                if (previous is null)
                {
                    if (DirectoryDigest(directories.Order(StringComparer.Ordinal)) != approval.SdkDirectoriesSha256)
                        throw new InvalidDataException("CWHLS3011: SDK directories differ from deployment approval.");
                    previous = Interlocked.CompareExchange(ref approvedDirectories, directories, null);
                }
                if (previous is not null && !previous.SetEquals(directories))
                    throw new CoreHlsReuseException(CoreHlsReuseRefusalV1.Stale, "SDK membership changed after approval.");
            }
            CheckLive();
            return directories;
        }

        // Inspect only the original manifest handles. An evaluation document
        // cannot authorize opening an additional path or loading an assembly.
        internal void CheckEvaluatorImages(JsonElement runtime, CancellationToken token)
        {
            CheckLive();
            foreach (JsonElement image in runtime.GetProperty("assemblies").EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string path = Text(image, "path");
                if (!inputs.TryGetValue(path, out FileStream? stream) || Files[path].Sha != Text(image, "sha256"))
                    throw new InvalidDataException("CWHLS3011: evaluator image outside the input lease: " + path);
                lock (stream)
                {
                    stream.Position = 0;
                    using PEReader pe = new PEReader(stream, PEStreamOptions.LeaveOpen | PEStreamOptions.PrefetchMetadata);
                    MetadataReader metadata = pe.GetMetadataReader();
                    if (!metadata.IsAssembly || metadata.GetGuid(metadata.GetModuleDefinition().Mvid) !=
                        image.GetProperty("mvid").GetGuid())
                        throw new InvalidDataException("CWHLS3011: evaluator assembly identity or MVID mismatch: " + path);
                    AssemblyName actual = metadata.GetAssemblyDefinition().GetAssemblyName();
                    AssemblyName declared = new System.Reflection.AssemblyName(Text(image, "identity"));
                    if (actual.Name != declared.Name || actual.Version != declared.Version ||
                        (actual.CultureName ?? "") != (declared.CultureName ?? "") ||
                        !(actual.GetPublicKeyToken() ?? []).AsSpan().SequenceEqual(declared.GetPublicKeyToken() ?? []))
                        throw new InvalidDataException("CWHLS3011: evaluator assembly name differs from leased image: " + path);
                }
            }
            CheckLive();
        }

        public DateTimeOffset DeadlineUtc => Challenge.EndUtc;

        public void CheckLive()
        {
            if (Volatile.Read(ref closed) != 0) throw new ObjectDisposedException(nameof(InputLease));
            RequireLiveWindow(Acquired);
        }

        private void RequireLiveWindow(DateTimeOffset earliest)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (now < earliest || now >= Challenge.EndUtc ||
                System.Diagnostics.Stopwatch.GetElapsedTime(StartedTimestamp) >= Challenge.EndUtc - StartedUtc)
                throw new InvalidDataException("Input lease expired or clock moved backwards.");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            while (handles.TryPop(out IDisposable? handle)) handle.Dispose();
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
        => PrepareScoped(request, evaluation, evaluationSha256, manifestSha256, requestSha256,
            challenge, interval, scope, lease, openByDigest, null, token);

    /// <summary>Extend a private, exclusively host-owned exact evaluation pack once.
    /// The host signs the exact statement and supplies an independent nonce ledger.
    /// Only the execution directory marks a completed export. Discard the pack on
    /// failure, including a lost reply after consumption. Core still decides admission.</summary>
    public (string StatementSha256, string BindingSha256) ExportScopedExecutionEvidence(
        CoreHlsCompilationRequestV1 request, ReadOnlyMemory<byte> evaluation, string evaluationSha256,
        string manifestSha256, string requestSha256, CoreHlsExecutionChallengeV1 challenge,
        CoreHlsIntervalPinsV1 interval, CoreHlsExecutionScopeV2 scope, InputLease lease,
        Func<string, CancellationToken, Stream> openByDigest, string evidenceRoot,
        string exactEvaluationSha256, string captureReceiptSha256,
        ICoreHlsExecutionAuthorityV2 authority, ReadOnlySpan<byte> observerPublicKey,
        Func<Stream, CancellationToken, byte[]> signStatement, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(challenge);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(signStatement);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(scope);
        lease.CheckLive();
        if (lease.Challenge != challenge || lease.Manifest != manifestSha256 || scope.RequestSha256 != requestSha256)
            throw new InvalidDataException("CWHLS3011: export does not match the live lease or request.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!Path.IsPathFullyQualified(evidenceRoot) || evidenceRoot.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(evidenceRoot)!).DriveType != DriveType.Fixed ||
            Path.GetFullPath(evidenceRoot) != evidenceRoot || observerPublicKey.Length is < 1 or > 1024)
            throw new InvalidDataException("CWHLS3011: expected local evidence pack and bounded observer key.");
        string relative = Path.GetRelativePath(challenge.SourceRoot, evidenceRoot);
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("CWHLS3011: evidence destination overlaps the observed source tree.");
        byte[] key = observerPublicKey.ToArray();
        if (Convert.ToHexStringLower(SHA256.HashData(key)) != challenge.ObserverKeySha256)
            throw new InvalidDataException("CWHLS2010: observer key differs from authority pin.");
        using SafeFileHandle rootLease = GeneratedOutputCapture.PinDirectoryIdentity(evidenceRoot);
        using SafeFileHandle inputLease = GeneratedOutputCapture.PinDirectoryIdentity(Path.Combine(evidenceRoot, "inputs"));
        using FileStream sidecar = GeneratedOutputCapture.OpenPinnedRead(Path.Combine(evidenceRoot, "evaluation.json"));
        if (Directory.EnumerateFileSystemEntries(evidenceRoot).Take(3).Count() != 2)
            throw new InvalidDataException("CWHLS3011: expected an unextended exact evaluation pack.");
        using ExportFiles exactFiles = new ExportFiles();
        using ExportFiles rawFiles = new ExportFiles();
        JsonElement? exactNodes = ValidateExactInputs(sidecar, evidenceRoot, exactEvaluationSha256, lease, token, exactFiles);

        string staging = Path.Combine(evidenceRoot, ".execution-" + Guid.NewGuid().ToString("N"));
        if (!GeneratedOutputCapture.CreateLeaf(staging, 0))
            throw new IOException("Cannot reserve a private execution staging directory.");
        using SafeFileHandle directory = GeneratedOutputCapture.PinDirectoryIdentity(staging);
        using ExportFiles transports = new ExportFiles();
        static FileStream Create(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        void Write(string name, byte[] bytes, string pin)
        {
            string path = Path.Combine(staging, name);
            using (FileStream file = Create(path))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            transports.Hold(path, bytes.LongLength, pin, token);
        }
        void CheckMembership()
        {
            token.ThrowIfCancellationRequested();
            GeneratedOutputCapture.VerifyRoot(evidenceRoot, rootLease);
            GeneratedOutputCapture.VerifyRoot(Path.Combine(evidenceRoot, "inputs"), inputLease);
            GeneratedOutputCapture.VerifyRoot(staging, directory);
            // Every expected leaf is still open without write or delete sharing.
            if (Directory.EnumerateFileSystemEntries(staging).Take(transports.Count + 1).Count() != transports.Count ||
                Directory.EnumerateFileSystemEntries(evidenceRoot).Take(rawFiles.Count + 4).Count() != rawFiles.Count + 3 ||
                Directory.EnumerateFileSystemEntries(Path.Combine(evidenceRoot, "inputs"))
                    .Take(exactFiles.Count + 1).Count() != exactFiles.Count)
                throw new InvalidDataException("CWHLS3011: evidence membership changed during export.");
        }
        // Core receives these transports separately from the raw inventory.
        // Copy each block before hashing so the persisted bytes, not a mutable
        // caller buffer, are the ones checked against the independent pin.
        void WritePinned(string name, ReadOnlyMemory<byte> bytes, string pin)
        {
            using FileStream file = Create(Path.Combine(staging, name));
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            for (int offset = 0; offset < bytes.Length; offset += buffer.Length)
            {
                token.ThrowIfCancellationRequested();
                Span<byte> block = buffer.AsSpan(0, Math.Min(buffer.Length, bytes.Length - offset));
                bytes.Span.Slice(offset, block.Length).CopyTo(block);
                hash.AppendData(block);
                file.Write(block);
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != pin)
                throw new InvalidDataException("CWHLS3011: execution transport changed during export: " + name);
            file.Flush(true);
        }
        bool consuming = false;
        try
        {
            (byte[] Bytes, string Sha256) receipt = request.ExportCaptureBindingReceipt();
            if (receipt.Sha256 != captureReceiptSha256 || request.RequestSha256 != requestSha256)
                throw new InvalidDataException("CWHLS3001: request or receipt differs from independent pins.");
            Write("capture-binding.json", receipt.Bytes, captureReceiptSha256);
            CoreHlsExecutionEvidenceV1 evidence = PrepareScoped(request, evaluation, evaluationSha256, manifestSha256, requestSha256,
                challenge, interval, scope, lease, openByDigest,
                digest => Create(Path.Combine(evidenceRoot, digest)), token, exactNodes);
            WritePinned("request.json", request.RequestBytes, requestSha256);
            WritePinned("sdk-import-closure.json", evaluation, evaluationSha256);
            transports.Hold(Path.Combine(staging, "request.json"), request.RequestBytes.Length, requestSha256, token);
            transports.Hold(Path.Combine(staging, "sdk-import-closure.json"), evaluation.Length, evaluationSha256, token);
            using Stream statement = evidence.OpenStatement();
            using JsonDocument document = JsonDocument.Parse(statement);
            JsonElement root = document.RootElement;
            HashSet<string> held = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement row in root.GetProperty("raw").EnumerateArray())
            {
                string digest = Text(row, "sha256");
                if (held.Add(digest))
                    rawFiles.Hold(Path.Combine(evidenceRoot, digest), Integer(row, "byteLength"), digest, token);
            }
            byte[] binding = System.Text.Encoding.UTF8.GetBytes(root.GetProperty("binding").GetRawText());
            string bindingPin = Convert.ToHexStringLower(SHA256.HashData(binding));
            if (bindingPin != Text(root, "bindingSha256"))
                throw new InvalidDataException("CWHLS3011: execution binding serialization differs.");
            statement.Position = 0;
            using (FileStream output = Create(Path.Combine(staging, "statement.json")))
            {
                statement.CopyTo(output);
                output.Flush(true);
            }
            transports.Hold(Path.Combine(staging, "statement.json"), statement.Length, evidence.Sha256, token);
            Write("binding.json", binding, bindingPin);
            Write("observer.spki", key, challenge.ObserverKeySha256);
            CheckMembership();
            using Stream toSign = evidence.OpenStatement();
            var signed = signStatement(toSign, token);
            if (signed is not { Length: 64 }) throw new CryptographicException("Expected a P1363 signature.");
            byte[] signature = signed.ToArray();
            Write("observer.sig", signature, Convert.ToHexStringLower(SHA256.HashData(signature)));
            lease.CheckLive();
            _snapshots.CheckObservedRequest(request, token, scope.SnapshotSha256);
            CheckMembership();
            consuming = true;
            evidence.VerifyAndConsumeScopedEvidence(authority, challenge, scope, key, signature, token);
            lease.CheckLive();
            CheckMembership();
            // Windows requires closing staging handles before the directory rename.
            // Only the Host has write access to this private pack.
            transports.Dispose();
            directory.Dispose();
            Directory.Move(staging, Path.Combine(evidenceRoot, "execution"));
            return (evidence.Sha256, bindingPin);
        }
        catch (Exception error) when (consuming)
        {
            // Never delete by pathname after calling external code. A partial pack
            // has no execution marker and cannot be extended or reused.
            throw new IOException("CWHLS2010: export failed during or after nonce verification. " +
                "Discard the private pack and retire this attempt without retry.", error);
        }
    }

    private static bool MatchesPinnedContent(FileStream stream, long length, string digest, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        long remaining = length;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> block = buffer[..(int)Math.Min(buffer.Length, remaining)];
            stream.ReadExactly(block);
            hash.AppendData(block);
            remaining -= block.Length;
        }
        token.ThrowIfCancellationRequested();
        return stream.ReadByte() == -1 && stream.Length == length &&
            Convert.ToHexStringLower(hash.GetHashAndReset()) == digest;
    }

    private sealed class ExportFiles : IDisposable
    {
        private readonly List<FileStream> streams = [];
        public int Count => streams.Count;
        public void Hold(string path, long length, string digest, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            FileStream stream = GeneratedOutputCapture.OpenPinnedRead(path);
            streams.Add(stream);
            if (stream.Length != length || !MatchesPinnedContent(stream, length, digest, token))
                throw new InvalidDataException("CWHLS3011: persisted evidence differs from pin: " + Path.GetFileName(path));
        }
        public void Dispose()
        {
            foreach (FileStream stream in streams) stream.Dispose();
            streams.Clear();
        }
    }

    /// <summary>Review the pinned evaluation and its artifacts during signing.
    /// The exporter may already be staging separate raw records alongside inputs.</summary>
    public static void ReviewScopedEvaluation(string root, string exactEvaluationSha256,
        InputLease lease, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(root) || Path.GetFullPath(root) != root ||
            root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed)
            throw new InvalidDataException("CWHLS3011: expected a local exact evaluation pack.");
        using SafeFileHandle rootLease = GeneratedOutputCapture.PinDirectoryIdentity(root);
        using SafeFileHandle inputs = GeneratedOutputCapture.PinDirectoryIdentity(Path.Combine(root, "inputs"));
        using FileStream sidecar = GeneratedOutputCapture.OpenPinnedRead(Path.Combine(root, "evaluation.json"));
        ValidateExactInputs(sidecar, root, exactEvaluationSha256, lease, token);
    }

    private static JsonElement? ValidateExactInputs(Stream sidecar, string root, string exactEvaluationSha256,
        InputLease lease, CancellationToken token, ExportFiles? retained = null)
    {
        lease.CheckLive();
        token.ThrowIfCancellationRequested();
        long sidecarLength = sidecar.Length;
        if (sidecarLength is < 1 or > 64 * 1024 * 1024)
            throw new InvalidDataException("CWHLS3011: exact evaluation pin mismatch.");
        sidecar.Position = 0;
        byte[] bytes = new byte[(int)sidecarLength];
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < bytes.Length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> block = bytes.AsSpan(offset, Math.Min(65536, bytes.Length - offset));
            sidecar.ReadExactly(block);
            hash.AppendData(block);
        }
        token.ThrowIfCancellationRequested();
        if (sidecar.ReadByte() != -1 || sidecar.Length != sidecarLength ||
            Convert.ToHexStringLower(hash.GetHashAndReset()) != exactEvaluationSha256)
            throw new InvalidDataException("CWHLS3011: exact evaluation pin mismatch.");
        using JsonDocument doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        JsonElement exact = doc.RootElement;
        JsonElement inputs = exact.GetProperty("inputs");
        if (Text(exact, "schemaVersion") is not ("hybridcpu.hardwarebridge.csharp-hls-exact-evaluation/v1" or
                "hybridcpu.hardwarebridge.csharp-hls-exact-evaluation/v2") ||
            Text(exact, "disposition") != "CandidateOnly" || !Boolean(exact.GetProperty("limits"), "evaluationOnly") ||
            Boolean(exact.GetProperty("limits"), "sdkClosureComplete") || inputs.GetArrayLength() is < 1 or > 20000)
            throw new InvalidDataException("CWHLS3011: unsupported exact evaluation pack.");
        // The narrow exact manifest and the larger SDK manifest have distinct
        // transport hashes. Join by leased inputs, never by equating their digests.
        JsonElement contract = exact.GetProperty("contract");
        JsonElement evaluator = exact.GetProperty("evaluator");
        JsonElement graph = exact.GetProperty("graph");
        JsonElement limits = exact.GetProperty("limits");
        if (Text(contract, "version") != "1.0.0-rc.1" || Text(contract, "owner") != "HardwareBridge" ||
            Text(contract, "approvalStatus") != "pending-owner-review" || !IsSha(Text(contract, "manifestSha256")) ||
            Text(evaluator, "sdkDirectory") != lease.SdkDirectory ||
            Boolean(limits, "arbitraryTargetsExecuted") || Boolean(limits, "arbitraryTasksExecuted") ||
            exact.GetProperty("unknownDependencies").GetArrayLength() != 0 ||
            graph.GetProperty("nodes").GetArrayLength() is < 1 or > 100 ||
            graph.GetProperty("edges").GetArrayLength() > 4096)
            throw new InvalidDataException("CWHLS3011: invalid exact evaluation contract, graph or limits.");
        HashSet<string> sdk = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement file in evaluator.GetProperty("sdkFiles").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string path = Text(file, "path");
            if (!sdk.Add(path) || !lease.Files.TryGetValue(path, out (long Length, string Sha) held) ||
                held != (Integer(file, "byteLength"), Text(file, "sha256")))
                throw new InvalidDataException("CWHLS3011: missing or repeated leased evaluator SDK input: " + path);
        }
        if (sdk.Count == 0) throw new InvalidDataException("CWHLS3011: empty evaluator SDK inventory.");
        HashSet<string> projects = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = 4L << 30;
        Dictionary<string, (long Length, string Sha)> compileInputs = new Dictionary<string, (long Length, string Sha)>(StringComparer.Ordinal);
        Dictionary<string, (long Length, string Sha)> generatorInputs = new Dictionary<string, (long Length, string Sha)>(StringComparer.Ordinal);
        HashSet<string> usedGeneratorInputs = new HashSet<string>(StringComparer.Ordinal);
        int order = 0, contracts = 0;
        foreach (JsonElement row in inputs.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string relative = Text(row, "artifactPath"), path = Text(row, "path"), digest = Text(row, "sha256");
            string name = Path.GetFileName(relative);
            long length = Integer(row, "byteLength");
            string kind = Text(row, "kind");
            if (Integer(row, "order") != order++ || string.IsNullOrWhiteSpace(Text(row, "logicalPath")) ||
                kind is not ("normative-contract" or "evaluator-sdk" or "evaluator-loaded-msbuild" or
                    "project" or "msbuild-import" or "compile-source" or "metadata-reference" or
                    "analyzer" or "project-assets" or "generator-input") ||
                kind == "evaluator-sdk" && !sdk.Remove(path) ||
                kind == "normative-contract" && (++contracts != 1 || path != Text(contract, "path") ||
                    digest != Text(contract, "sha256")))
                throw new InvalidDataException("CWHLS3011: invalid exact input role, ordering or identity: " + path);
            if (kind == "project") projects.Add(path);
            if (kind == "generator-input" && !generatorInputs.TryAdd(path, (length, digest)))
                throw new InvalidDataException("CWHLS1017: duplicate exact generator input.");
            if (kind == "compile-source" && !compileInputs.TryAdd(path, (length, digest)))
                throw new InvalidDataException("CWHLS3011: repeated exact compile input.");
            if (relative != "inputs/" + name || name.Length == 0 || name.Contains(':') || name.Contains('\\') || name.EndsWith('.') ||
                name.EndsWith(' ') || !names.Add(name) || !paths.Add(path) || length is < 0 or > 128L * 1024 * 1024 ||
                length == 0 && Text(row, "kind") != "generator-input" || (remaining -= length) < 0 ||
                !lease.Files.TryGetValue(path, out (long Length, string Sha) pin) || pin != (length, digest))
                throw new InvalidDataException("CWHLS3011: exact artifact differs from leased inventory.");
            using ExportFiles? temporary = retained is null ? new ExportFiles() : null;
            (retained ?? temporary!).Hold(Path.Combine(root, "inputs", name), length, digest, token);
        }
        JsonElement[] nodes = graph.GetProperty("nodes").EnumerateArray().ToArray();
        HashSet<string> instanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> usedSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement node in nodes)
        {
            if (!instanceIds.Add(Text(node, "id")))
                throw new InvalidDataException("CWHLS3011: duplicate exact project instance.");
            JsonElement lineage = node.GetProperty("generatorLineage");
            if (Text(exact, "schemaVersion").EndsWith("/v2", StringComparison.Ordinal))
            {
                JsonElement rows = lineage.GetProperty("inputs");
                if (Text(lineage, "schema") != "hardwarebridge.csharp-hls-generator-lineage/v1" ||
                    Text(lineage, "inputStatus") != (rows.GetArrayLength() == 0 ? "NoInputsObserved" : "Pinned"))
                    throw new InvalidDataException("CWHLS1017: incompatible generator lineage.");
                Dictionary<string, int> orders = new Dictionary<string, int>(StringComparer.Ordinal);
                HashSet<(string, string)> owned = new HashSet<(string, string)>();
                foreach (JsonElement row in rows.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    string path = Text(row, "path"), type = Text(row, "itemType");
                    string role = type switch
                    {
                        "Analyzer" => "analyzer", "AdditionalFiles" => "additional-file",
                        "AnalyzerConfigFiles" or "EditorConfigFiles" => "analyzer-config",
                        "EmbeddedFiles" => "embedded-file",
                        _ => throw new InvalidDataException("CWHLS1017: unsupported generator input role.")
                    };
                    int next = orders.GetValueOrDefault(type);
                    if (Text(row, "kind") != role || Text(row, "inputId") != path || Integer(row, "order") != next ||
                        !owned.Add((type, path)) || !generatorInputs.TryGetValue(path, out (long Length, string Sha) file) ||
                        file != (Integer(row, "byteLength"), Text(row, "sha256")) || type == "Analyzer" && file.Length == 0)
                        throw new InvalidDataException("CWHLS1017: inconsistent generator input or order: " + path);
                    orders[type] = next + 1;
                    usedGeneratorInputs.Add(path);
                }
                string status = orders.ContainsKey("Analyzer") ? "EvidenceUnavailable" : "NotApplicable";
                if (Text(lineage.GetProperty("generatedOutputs"), "status") != status ||
                    Text(lineage.GetProperty("zeroOutputObservation"), "status") != status)
                    throw new InvalidDataException("CWHLS1017: evaluation cannot assert generator execution.");
            }
            else if (lineage.ValueKind != JsonValueKind.Array || lineage.GetArrayLength() != 0)
                throw new InvalidDataException("CWHLS1017: unexpected generator lineage in v1.");
            int ordinal = 0;
            HashSet<string> seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in node.GetProperty("compileItems").EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string path = Text(item, "path");
                if (!seenSources.Add(path) || Integer(item, "order") != ordinal++ ||
                    !compileInputs.TryGetValue(path, out (long Length, string Sha) input) ||
                    input != (Integer(item, "byteLength"), Text(item, "sha256")))
                    throw new InvalidDataException("CWHLS3001: exact Compile order, role or leased bytes differ: " + path);
                usedSources.Add(path);
            }
        }
        if (usedGeneratorInputs.Count != generatorInputs.Count)
            throw new InvalidDataException("CWHLS1017: unowned exact generator input.");
        if (usedSources.Count != compileInputs.Count)
            throw new InvalidDataException("CWHLS3011: unowned exact compile input.");
        JsonElement[] roots = nodes.Where(n => Text(n, "id") == Text(graph, "rootNodeId")).ToArray();
        if (sdk.Count != 0 || contracts != 1 || roots.Length != 1 || Text(roots[0], "projectInputId") != lease.RootProject ||
            !projects.SetEquals(nodes.Select(n => Text(n, "projectInputId"))))
            throw new InvalidDataException("CWHLS3011: exact SDK, contract or root project coverage differs.");
        // The narrow evaluator and the SDK evaluation have separate manifests.
        // Compare their shared selection, never substitute one manifest for the other.
        Dictionary<string, string> exactGlobals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in evaluator.GetProperty("globalProperties").EnumerateObject())
            if (property.Value.ValueKind != JsonValueKind.String ||
                !exactGlobals.TryAdd(property.Name, property.Value.GetString()!) ||
                lease.GlobalProperties.TryGetValue(property.Name, out var selected) && selected != property.Value.GetString())
                throw new InvalidDataException("CWHLS3011: ambiguous or conflicting exact global: " + property.Name);
        if (Text(roots[0], "configuration") != lease.GlobalProperties.GetValueOrDefault("Configuration") ||
            lease.GlobalProperties.TryGetValue("TargetFramework", out var tfm) && Text(roots[0], "targetFramework") != tfm ||
            exactGlobals.GetValueOrDefault("RuntimeIdentifier") != lease.RuntimeIdentifier ||
            exactGlobals.GetValueOrDefault("Platform") != lease.GlobalProperties.GetValueOrDefault("Platform"))
            throw new InvalidDataException("CWHLS3011: exact project selection differs from the leased SDK instance.");
        if (exactGlobals.TryGetValue("IsGraphBuild", out var graphBuild) && graphBuild != "true")
            throw new InvalidDataException("CWHLS3011: invalid graph global.");
        exactGlobals["IsGraphBuild"] = "true";
        foreach (JsonProperty property in roots[0].GetProperty("globalProperties").EnumerateObject())
            if (!exactGlobals.Remove(property.Name, out var value) || property.Value.GetString() != value)
                throw new InvalidDataException("CWHLS3011: unexpected exact root global: " + property.Name);
        if (exactGlobals.Count != 0)
            throw new InvalidDataException("CWHLS3011: missing incoming exact root globals.");
        lease.CheckLive();
        if (Directory.EnumerateFileSystemEntries(Path.Combine(root, "inputs")).Take(names.Count + 1).Count() != names.Count)
            throw new InvalidDataException("CWHLS3011: unexpected exact artifact membership.");
        return retained is null ? null : graph.GetProperty("nodes").Clone();
    }

    // Both inventories are pinned separately. Agreement on individual file
    // hashes cannot establish which instance consumed a file or imported it.
    private static void MatchExactNodes(JsonElement exact, JsonElement evaluation, CancellationToken token)
    {
        JsonElement closure = evaluation.GetProperty("sdkImportClosure").GetProperty("nodes");
        if (exact.GetArrayLength() != closure.GetArrayLength())
            throw new InvalidDataException("CWHLS3011: exact and SDK project counts differ.");
        Dictionary<string, JsonElement> pending = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonElement node in exact.EnumerateArray())
            if (!pending.TryAdd(Text(node, "projectInputId"), node))
                throw new InvalidDataException("CWHLS3011: ambiguous exact project instance.");
        Dictionary<string, JsonElement> graph = evaluation.GetProperty("nodes").EnumerateArray()
            .ToDictionary(n => Text(n, "project"), StringComparer.Ordinal);
        foreach (JsonElement sdk in closure.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string path = Text(sdk, "path");
            if (!pending.Remove(path, out JsonElement node) ||
                Text(node, "configuration") != Text(sdk, "configuration") ||
                Text(node, "targetFramework") != Text(sdk, "targetFramework") ||
                !JsonElement.DeepEquals(node.GetProperty("globalProperties"), sdk.GetProperty("globalProperties")))
                throw new InvalidDataException("CWHLS3011: exact project instance differs from SDK: " + path);
            IOrderedEnumerable<string> sourcePaths = node.GetProperty("compileItems").EnumerateArray()
                .Select(item => Text(item, "path")).Order(StringComparer.OrdinalIgnoreCase);
            if (!sourcePaths.SequenceEqual(graph[path].GetProperty("compileFiles").EnumerateArray().Select(p => p.GetString())))
                throw new InvalidDataException("CWHLS3011: exact Compile inventory differs from SDK: " + path);
            HashSet<string> edges = sdk.GetProperty("references").EnumerateArray().Select(e => Text(e, "path"))
                .ToHashSet(StringComparer.Ordinal);
            foreach (JsonElement edge in node.GetProperty("projectReferences").EnumerateArray())
                if (!edges.Remove(Text(edge, "path")))
                    throw new InvalidDataException("CWHLS3011: duplicated or foreign exact reference: " + path);
            if (edges.Count != 0) throw new InvalidDataException("CWHLS3011: omitted exact reference: " + path);
            JsonElement imports = sdk.GetProperty("imports");
            int index = 0;
            foreach (JsonElement item in node.GetProperty("orderedImports").EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (index >= imports.GetArrayLength() || Integer(item, "order") != index ||
                    Text(item, "path") != Text(imports[index], "path") ||
                    Text(item, "owner") != Text(imports[index], "owner") ||
                    Text(item, "condition") != Text(imports[index], "condition"))
                    throw new InvalidDataException("CWHLS3011: exact import order or provenance differs: " + path);
                index++;
            }
            if (index != imports.GetArrayLength())
                throw new InvalidDataException("CWHLS3011: omitted SDK imports: " + path);
            JsonElement assets = sdk.GetProperty("projectAssets");
            if (node.GetProperty("assetsInputId").GetString() !=
                (assets.ValueKind == JsonValueKind.Null ? null : Text(assets, "path")))
                throw new InvalidDataException("CWHLS3011: exact project assets differ: " + path);
            static (string, string, string) Key(JsonElement p) => (Text(p, "id"), Text(p, "version"), Text(p, "target"));
            if (sdk.TryGetProperty("observations", out JsonElement observations) &&
                (!JsonElement.DeepEquals(node.GetProperty("packageIdentities"), sdk.GetProperty("packages")) ||
                 !JsonElement.DeepEquals(node.GetProperty("updateProvenance"), observations.GetProperty("updateEffects"))))
                throw new InvalidDataException("CWHLS3011: exact item observations differ from SDK: " + path);
            HashSet<(string, string, string)> packages = sdk.GetProperty("packages").EnumerateArray().Select(Key).ToHashSet();
            if (node.GetProperty("packageIdentities").EnumerateArray().Any(p => !packages.Remove(Key(p))) || packages.Count != 0)
                throw new InvalidDataException("CWHLS3011: exact package identities differ: " + path);
        }
    }

    private CoreHlsExecutionEvidenceV1 PrepareScoped(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string requestSha256, CoreHlsExecutionChallengeV1 challenge, CoreHlsIntervalPinsV1 interval,
        CoreHlsExecutionScopeV2 scope, InputLease lease, Func<string, CancellationToken, Stream> openByDigest,
        Func<string, FileStream>? retain, CancellationToken token, JsonElement? exactNodes = null)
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
        if (lease.Challenge != challenge || lease.Manifest != manifestSha256 || lease.Acquired > interval.ObservationStartedUtc ||
            lease.Approval is not { } approval || approval.SelectionSha256 != scope.SelectionSha256 ||
                approval.ScalarRequestSha256 is { } scalar && scalar != requestSha256 ||
                approval.AppContainerSid != scope.AppContainerSid)
            throw new InvalidDataException("CWHLS3011: missing interval input protection.");
        return PrepareEvidenceCore(request, evaluation, evaluationSha256, manifestSha256,
            requestSha256, challenge, interval, openByDigest, token, scope, lease, retain, exactNodes);
    }

    /// <summary>Reject malformed host approvals before signaling the observer to start.</summary>
    public static void ValidateScopedChallenge(CoreHlsExecutionChallengeV1 challenge, string appContainerSid)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        if (!WindowsAppContainerV1.IsProfileSid(appContainerSid))
            throw new InvalidDataException("CWHLS3011: invalid approved AppContainer SID.");
        ValidateChallenge(challenge);
    }

    private static void ValidateChallenge(CoreHlsExecutionChallengeV1 challenge)
    {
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
    }

    private CoreHlsExecutionEvidenceV1 PrepareEvidenceCore(CoreHlsCompilationRequestV1 request,
        ReadOnlyMemory<byte> evaluation, string evaluationSha256, string manifestSha256,
        string requestSha256, CoreHlsExecutionChallengeV1 challenge, CoreHlsIntervalPinsV1 interval,
        Func<string, CancellationToken, Stream> openByDigest, CancellationToken token,
        CoreHlsExecutionScopeV2? scope = null, InputLease? lease = null, Func<string, FileStream>? retain = null,
        JsonElement? exactNodes = null)
    {
        long clockTimestamp = lease?.StartedTimestamp ?? System.Diagnostics.Stopwatch.GetTimestamp();
        DateTimeOffset clockStart = lease?.StartedUtc ?? DateTimeOffset.UtcNow;
        ArgumentNullException.ThrowIfNull(challenge);
        ArgumentNullException.ThrowIfNull(interval);
        ArgumentNullException.ThrowIfNull(openByDigest);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("No qualified Linux execution observer is configured.");
        ValidateChallenge(challenge);
        if (interval.ObservationStartedUtc.Offset != TimeSpan.Zero || interval.ObservationFinishedUtc.Offset != TimeSpan.Zero ||
            interval.EvaluationStartedUtc.Offset != TimeSpan.Zero || interval.EvaluationFinishedUtc.Offset != TimeSpan.Zero ||
            interval.ObservationStartedUtc < challenge.StartUtc || interval.EvaluationStartedUtc < interval.ObservationStartedUtc ||
            interval.EvaluationFinishedUtc <= interval.EvaluationStartedUtc ||
            interval.ObservationFinishedUtc <= interval.EvaluationFinishedUtc ||
            interval.ObservationFinishedUtc > DateTimeOffset.UtcNow || interval.ObservationFinishedUtc > challenge.EndUtc)
            throw new InvalidDataException("Invalid evaluation or observer interval.");
        if (scope is null) VerifyDeployment(challenge.Deployment, token);
        List<object> raw = new List<object>();
        var scratch = new byte[65536];
        long budget = 1024L * 1024 * 1024;
        Dictionary<string, long> seen = new Dictionary<string, long>(StringComparer.Ordinal);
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
            using Stream input = openByDigest(digest, token);
            if (input is not { CanRead: true, CanWrite: false, CanSeek: true } || input.Position != 0)
                throw new InvalidDataException("Missing immutable bounded input for " + role);
            long length = input.Length;
            bool repeated = seen.TryGetValue(digest, out long previousLength);
            if (length < 1 || length > limit || (repeated ? length != previousLength : length > budget))
                throw new InvalidDataException("Raw evidence exceeds budget for " + role);
            if (!repeated) budget -= length;
            using FileStream? output = repeated ? null : retain?.Invoke(digest);
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] data = keep ? new byte[checked((int)length)] : scratch;
            for (int offset = 0; offset < length; offset += 65536)
            {
                token.ThrowIfCancellationRequested();
                Span<byte> block = data.AsSpan(keep ? offset : 0, (int)Math.Min(65536, length - offset));
                input.ReadExactly(block);
                hash.AppendData(block);
                output?.Write(block);
            }
            if (input.ReadByte() != -1 || input.Length != length ||
                !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(digest)))
                throw new InvalidDataException("Raw artifact differs from pin: " + role);
            output?.Flush(true);
            seen[digest] = length;
            raw.Add(new { nodeKey = node, role, sha256 = digest, byteLength = length });
            return keep ? data : [];
        }

        const int MiB = 1024 * 1024;
        Dictionary<string, EvaluationFile>? targetPins = null;
        CoreHlsEvaluationBindingV1 binding = BindEvaluationCore(request, evaluation, evaluationSha256, manifestSha256,
            requestSha256, challenge.BuildRunId, challenge.EnvironmentSha256, token,
            (envelope, report, inventory) =>
            {
                JsonElement closure = envelope.GetProperty("sdkImportClosure");
                if (closure.TryGetProperty("evaluationEvidence", out _))
                    targetPins = new Dictionary<string, EvaluationFile>(inventory, StringComparer.Ordinal);
                if (exactNodes is { } exact) MatchExactNodes(exact, envelope, token);
                CheckIntervalIndex(
                    Read("observerInterval", interval.ObserverIntervalSha256, 16 * MiB, keep: true),
                    challenge, interval, report, request.Run, closure, inventory, token);
                Read("executor", challenge.ExecutorSha256, 256 * MiB);
                Read("runManifest", report.RunManifestSha256, 16 * MiB);
                using JsonDocument manifest = JsonDocument.Parse(
                    Read("sdkInputManifest", report.ManifestSha256, 2 * MiB, keep: true),
                    new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
                JsonElement approved = manifest.RootElement;
                ValidateManifest(approved);
                lease?.CheckEvaluatorImages(closure.GetProperty("runtime"), token);
                if (Text(closure, "rootProject") != Text(approved, "rootProject") ||
                    Text(closure, "sdkDirectory") != Text(approved, "sdkDirectory") ||
                    !JsonElement.DeepEquals(closure.GetProperty("globalProperties"), approved.GetProperty("globalProperties")) ||
                    inventory.Count != approved.GetProperty("pins").GetArrayLength())
                    throw new InvalidDataException("CWHLS3011: evaluation differs from the approved invocation.");
                if (!inventory.TryGetValue(Text(approved, "contractPath"), out EvaluationFile? contract) ||
                    contract.Path != Text(approved, "contractPath") ||
                    contract.Sha != Text(approved, "contractSha256"))
                    throw new InvalidDataException("CWHLS3011: normative contract differs from approval.");
                foreach (JsonElement pin in approved.GetProperty("pins").EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    string path = Text(pin, "path");
                    if (!inventory.Remove(path, out EvaluationFile? actual) || actual.Path != path ||
                        (actual.Length, actual.Sha) != (Integer(pin, "byteLength"), Text(pin, "sha256")) ||
                        lease is not null && (!lease.Files.TryGetValue(path, out (long Length, string Sha) held) ||
                            held != (actual.Length, actual.Sha)))
                        throw new InvalidDataException("CWHLS3011: evaluation input differs from approval or lease.");
                }
                // ValidateGraphClosure already authenticated each directory digest
                // against this exact file inventory. Compare all names, including
                // empty directories, without serializing every directory again.
                if (lease is not null && (lease.Files.Count != approved.GetProperty("pins").GetArrayLength() ||
                    !lease.CheckSdkMembership(token).SetEquals(closure.GetProperty("directoryMembership")
                        .EnumerateArray().Select(row => Text(row, "path")))))
                    throw new InvalidDataException("CWHLS3011: SDK membership differs from the leased evaluation.");
            }, scope?.SnapshotSha256);
        // Core ReviewExecution bounds each raw row independently of the request transport.
        Read("capture", binding.CaptureSha256, Math.Min(CoreCSharpHlsRequestV2.MaxRequestBytes, 256 * MiB));
        Read("fileSystemTrace", interval.FileSystemTraceSha256, 256 * MiB);
        byte[] witnessRuntime = Read("runtimeTrace", interval.RuntimeTraceSha256, 64 * MiB,
            keep: interval.CompilerWitnessSha256 is not null);
        var isolation = Read("isolationReceipt", interval.IsolationReceiptSha256, 4 * MiB, keep: true);
        ValidateIsolationReceipt(isolation, interval.IsolationReceiptSha256, challenge, interval, binding, token);
        SourceWriteReceiptV1? source = JsonSerializer.Deserialize<SourceWriteReceiptV1>(
            Read("sourceObservation", interval.SourceObservationSha256, 4 * MiB, keep: true),
            ObserverWire);
        if (source is not { Schema: "hardwarebridge/source-write-observation/v1", Observation: "NoDifferenceObserved",
                ChangedPaths.Count: 0, BeforeFiles: > 0 and <= 100000 } || source.BeforeFiles != source.AfterFiles ||
            source.Owner != challenge.Owner || source.RunId != challenge.BuildRunId || source.Root != challenge.SourceRoot ||
            source.BaselineSha256 != challenge.BaselineSha256 || source.BeforeSha256 != source.BaselineSha256 ||
            source.AfterSha256 != source.BeforeSha256)
            throw new InvalidDataException("Missing or inconsistent source boundary observations.");

        bool needsDocuments = false;
        var generatorProjects = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        void Inspect(JsonElement project)
        {
            token.ThrowIfCancellationRequested();
            if (interval.CompilerWitnessSha256 is not null)
            {
                var id = project.TryGetProperty("projectId", out var projectId) ? projectId.GetString() : null;
                if (!generatorProjects.TryAdd(id ?? string.Empty, project))
                    throw new InvalidDataException("CWHLS3011: ambiguous compiler witness project.");
            }
            if (project.TryGetProperty("generatorInputs", out JsonElement inputs) &&
                inputs.GetProperty("analyzers").GetArrayLength() != 0)
                needsDocuments = true;
            if (project.TryGetProperty("projectReferences", out JsonElement refs))
                foreach (JsonElement child in refs.EnumerateArray()) Inspect(child);
        }
        Inspect(_snapshots.GetCompilerInputs(request.Run));
        if (needsDocuments != (interval.GeneratorRequestPinsSha256 is not null))
            throw new InvalidDataException("CWHLS1017: generator request inventory coverage differs.");
        if (interval.GeneratorRequestPinsSha256 is { } generatorPin)
        {
            var documents = Read("generatorRequestPins", generatorPin, 32 * MiB, keep: true);
            using Stream validated = request.OpenGeneratorRequestPins(documents, generatorPin, requestSha256, token);
        }

        CompilerWitnessReader? witness = null;
        if (interval.CompilerWitnessSha256 is not null || interval.CompilerWitnessKeySha256 is not null)
        {
            if (scope is null || targetPins is null || interval.CompilerWitnessSha256 is not { } digest ||
                interval.CompilerWitnessKeySha256 is not { } keyPin)
                throw new InvalidDataException("CWHLS3011: incomplete compiler witness scope.");
            witness = new CompilerWitnessReader(Read("compilerWitness", digest, 16 * MiB, keep: true),
                keyPin, challenge.ObserverKeySha256, scope.AttemptId, challenge.NonceSha256,
                challenge.BuildRunId, challenge.CompilerSha256);
            witness.ReviewEvents(witnessRuntime, token);
        }

        Dictionary<string, (CoreHlsCaptureRunEvidenceV1 Evidence, HardwareBridgeCscFileIoObservationResultV2 Observation)> launches = request.Run.ReferencedNodeObservations.ToDictionary(row => row.Evidence.NodeKey,
            row => (row.Evidence, row.Observation), StringComparer.Ordinal);
        launches.Add(request.Run.Evidence!.NodeKey, (request.Run.Evidence, request.Run.FileObservation!));
        bool? hasLocalCapture = null;
        foreach (CoreHlsEvaluatedNodeV1 node in binding.Nodes)
        {
            (CoreHlsCaptureRunEvidenceV1? evidence, HardwareBridgeCscFileIoObservationResultV2? observation) = launches[node.NodeKey];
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
            using JsonDocument receipt = JsonDocument.Parse(target, new JsonDocumentOptions { AllowDuplicateProperties = false });
            void CheckArtifact(JsonElement artifact, string? expected = null, bool compilerInput = false)
            {
                string pin = Text(artifact, "sha256");
                if (expected is not null && expected != pin)
                    throw new InvalidDataException("CWHLS3011: target receipt differs from node: " + node.NodeKey);
                if (!seen.ContainsKey(pin))
                    Read("targetArtifact", pin, 128 * MiB, node.NodeKey);
                if (seen[pin] != Integer(artifact, "byteLength"))
                    throw new InvalidDataException("Target artifact length mismatch: " + node.NodeKey);
                if (compilerInput && targetPins is not null &&
                    (!targetPins.TryGetValue(Text(artifact, "fullPath"), out EvaluationFile? input) ||
                     input.Sha != pin || input.Length != seen[pin]))
                    throw new InvalidDataException("CWHLS3011: target input outside SDK inventory: " + node.NodeKey);
            }
            JsonElement boundary = receipt.RootElement;
            JsonElement invocation = boundary.GetProperty("cscInvocation");
            if (Text(boundary, "schema") != "circuitweave.csharp-hls-csc-target-input-capture/v2" ||
                Text(boundary, "runId") != challenge.BuildRunId || Text(boundary, "nodeKey") != node.NodeKey ||
                Text(invocation, "nodeKey") != node.NodeKey || Text(invocation, "responseSha256") != node.ResponseSha256)
                throw new InvalidDataException("CWHLS3011: raw target receipt differs from the evaluated invocation: " + node.NodeKey);
            CheckArtifact(boundary.GetProperty("producerIdentity"));
            CheckArtifact(boundary.GetProperty("project"), node.ProjectSha256);
            CheckArtifact(boundary.GetProperty("projectAssets"), node.AssetsSha256);
            foreach (JsonElement phase in boundary.GetProperty("targets").EnumerateArray())
                foreach (JsonElement artifact in phase.GetProperty("items").EnumerateArray())
                    CheckArtifact(artifact, compilerInput: true);
            foreach (JsonElement analyzer in invocation.GetProperty("analyzerRoots").EnumerateArray())
                CheckArtifact(analyzer, compilerInput: true);
            var observedBytes = Read("observation", node.ObservationSha256, 2 * MiB, node.NodeKey, keep: scope is not null);
            var generatedBytes = Read("generatedReceipt", generatedPin, 32 * MiB, node.NodeKey, keep: scope is not null);
            var log = Read("launchLog", node.CscLogSha256, 4 * MiB, node.NodeKey, keep: true);
            DateTimeOffset previous = interval.EvaluationFinishedUtc;
            JsonElement[] rows = ReadJsonLines(log, 3, "launch evidence");
            if (Text(rows[2], "generatedOutputCaptureStatus") != "Captured" ||
                Text(rows[2], "generatedOutputReceiptSha256") != generatedPin ||
                Integer(rows[2], "childExitCode") != 0)
                throw new InvalidDataException("CWHLS1017: generated output receipt is not bound to a successful Csc invocation: " + node.NodeKey);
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
                JsonDocumentOptions strict = new JsonDocumentOptions { AllowDuplicateProperties = false };
                using JsonDocument observed = JsonDocument.Parse(observedBytes, strict);
                JsonElement run = observed.RootElement.GetProperty("run");
                JsonElement child = observed.RootElement.GetProperty("child");
                if (targetPins is not null)
                {
                    // Sign and retain the same inventory that TryBindNode reconciled
                    // with the frozen request. The response already has a raw role.
                    using JsonDocument capture = JsonDocument.Parse(
                        Read("cscInputs", node.CscInputsSha256, 16 * MiB, node.NodeKey, keep: true), strict);
                    if (Text(capture.RootElement, "schema") != "circuitweave.8080-csc-input-capture/v1")
                        throw new InvalidDataException("CWHLS3011: unsupported Csc input capture.");
                    foreach (var (kind, property) in new[] { ("source", "sourceInputs"),
                        ("metadataReference", "metadataReferences"), ("analyzer", "analyzers") })
                    {
                        JsonElement captured = capture.RootElement.GetProperty(property);
                        int inputOrdinal = 0;
                        foreach (JsonElement operand in rows[2].GetProperty("leasedResponseInputs").EnumerateArray())
                        {
                            token.ThrowIfCancellationRequested();
                            if (Text(operand, "Kind") != kind) continue;
                            string full = Path.GetFullPath(Text(operand, "RelativePath"), Text(rows[0], "workingDirectory"));
                            if (inputOrdinal >= captured.GetArrayLength() ||
                                !PathComparer.Equals(Text(captured[inputOrdinal], "Path"), full) ||
                                Text(captured[inputOrdinal], "Sha256") != Text(operand, "Sha256") ||
                                Integer(captured[inputOrdinal], "bytes") != Integer(operand, "Bytes"))
                                throw new InvalidDataException("CWHLS3011: Csc capture differs from the leased " + property);
                            inputOrdinal++;
                        }
                        if (inputOrdinal != captured.GetArrayLength())
                            throw new InvalidDataException("CWHLS3011: unassigned Csc inputs: " + property);
                    }
                    JsonElement inputs = observed.RootElement.GetProperty("inputs");
                    if (inputs.GetArrayLength() != observation.Inputs.Count || observation.Inputs.Count is < 2 or > 256)
                        throw new InvalidDataException("CWHLS3011: invalid observed compiler inventory.");
                    int inputIndex = 0;
                    foreach (var input in observation.Inputs)
                    {
                        token.ThrowIfCancellationRequested();
                        JsonElement row = inputs[inputIndex++];
                        if (Text(row, "kind") != input.Kind || Text(row, "sha256") != input.Sha256 ||
                            Integer(row, "byteLength") != input.ByteLength ||
                            Text(row, "relativePath").Replace('\\', '/') != input.RelativePath.Replace('\\', '/'))
                            throw new InvalidDataException("CWHLS3011: compiler inventory changed since binding.");
                        if (input.Kind == "responseFile") continue;
                        Read("compilerInput", input.Sha256, 64 * MiB, node.NodeKey);
                        if (seen[input.Sha256] != input.ByteLength)
                            throw new InvalidDataException("CWHLS3011: retained compiler input length mismatch.");
                    }
                }
                if (Text(run, "runId") != challenge.BuildRunId ||
                    Text(run, "manifestSha256") != binding.RunManifestSha256 ||
                    Text(run, "projectNodeId") != node.NodeKey ||
                    Text(run, "projectCaptureSha256") != binding.CaptureSha256 ||
                    Text(run, "cscInputsSha256") != node.CscInputsSha256 ||
                    Text(run, "responseSha256") != node.ResponseSha256 ||
                    observed.RootElement.GetProperty("parent").GetProperty("processKey").GetUInt64() != observation.ParentProcessKey ||
                    child.GetProperty("parentProcessKey").GetUInt64() != observation.ParentProcessKey ||
                    child.GetProperty("processKey").GetUInt64() != observation.ChildProcessKey ||
                    Text(child, "imagePath") != Text(rows[0], "targetExecutablePath") ||
                    Text(child, "imageSha256") != node.CompilerSha256 || Integer(child, "exitCode") != 0)
                    throw new InvalidDataException("CWHLS3011: raw observation differs from the leased launch: " + node.NodeKey);
                using JsonDocument generated = JsonDocument.Parse(generatedBytes, strict);
                JsonElement document = generated.RootElement;
                if (witness is not null)
                {
                    if (!generatorProjects.Remove(node.ProjectId ?? string.Empty, out var project) ||
                        Text(project, "projectSha256") != node.ProjectSha256)
                        throw new InvalidDataException("CWHLS3011: witness project differs from the frozen request.");
                    witness.Match(node.NodeKey, node.ResponseSha256, observed.RootElement, document, project, token);
                }
                bool hasNodeDigest = rows[2].TryGetProperty("compilerWitnessNodeSha256", out var localNode);
                hasLocalCapture ??= hasNodeDigest;
                if (hasNodeDigest != hasLocalCapture) throw new InvalidDataException("CWHLS3011: mixed HC launch evidence.");
                if (hasNodeDigest)
                {
                    if (witness is null) throw new InvalidDataException("CWHLS3011: HC node requires signed v4 evidence.");
                    lease!.RequireWitnessCompilerBundle(token);
                    witness.CheckLaunchDigest(localNode.GetString());
                }
                if (Text(document, "schema") != "hybridcpu.csc-generated-output-capture/v1" ||
                    Text(document, "qualification") != "DiagnosticOnly" || Text(document, "admission") != "NotAdmitted" ||
                    Integer(document, "probePid") != Integer(rows[0], "probePid") ||
                    Integer(document, "childPid") != Integer(rows[2], "childPid") || Integer(document, "childExitCode") != 0 ||
                    Text(document, "executablePath") != Text(child, "imagePath") ||
                    Text(document, "executableSha256") != node.CompilerSha256 ||
                    Text(document, "responseSha256") != node.ResponseSha256 ||
                    document.GetProperty("files").GetArrayLength() != rows[2].GetProperty("generatedOutputPins").GetArrayLength())
                    throw new InvalidDataException("CWHLS1017: generated receipt differs from the compiler launch: " + node.NodeKey);
                JsonElement generatedPins = rows[2].GetProperty("generatedOutputPins");
                static bool PortablePath(string path) =>
                    !string.IsNullOrWhiteSpace(path) && !path.Contains('\\') && !path.Contains(':') &&
                    !path.Any(char.IsControl) && path.Split('/').All(part =>
                        part.Length != 0 && !part.EndsWith('.') && !part.EndsWith(' '));
                HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int fileIndex = 0;
                foreach (JsonElement file in document.GetProperty("files").EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    JsonElement pin = generatedPins[fileIndex++];
                    string path = Text(pin, "path");
                    if (!PortablePath(path) || !paths.Add(path) || Integer(pin, "bytes") < 0 ||
                        !IsSha(Text(pin, "sha256")) || !Text(pin, "sha256").All(char.IsAsciiHexDigitLower) ||
                        Text(file, "path").Replace('\\', '/') != path ||
                        Integer(file, "bytes") != Integer(pin, "bytes") || Text(file, "sha256") != Text(pin, "sha256"))
                        throw new InvalidDataException("CWHLS1017: generated file inventory differs from Csc.");
                }
                JsonElement outputs = rows[2].GetProperty("compilerOutputPins");
                if (outputs.GetArrayLength() is < 1 or > 2)
                    throw new InvalidDataException("CWHLS3011: missing or excessive Csc outputs.");
                int ordinal = 0;
                string? previousOutput = null;
                HashSet<string> outputRoles = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonElement output in outputs.EnumerateArray())
                {
                    string role = Text(output, "role"), outputPath = Text(output, "path");
                    if (output.EnumerateObject().Count() != 4 || !PortablePath(outputPath) ||
                        !paths.Add(outputPath) || Integer(output, "bytes") <= 0 ||
                        role is not ("out" or "refout") || !outputRoles.Add(role) ||
                        string.CompareOrdinal(previousOutput, outputPath) >= 0)
                        throw new InvalidDataException("CWHLS3011: Csc output identity or order mismatch: " + node.NodeKey);
                    previousOutput = outputPath;
                    string digest = Text(output, "sha256");
                    Read(ScopedCompilerOutputRoles[ordinal++], digest, 128 * MiB, node.NodeKey);
                    if (seen[digest] != Integer(output, "bytes"))
                        throw new InvalidDataException("CWHLS3011: Csc output length mismatch: " + node.NodeKey);
                }
                if (!outputRoles.Contains("out"))
                    throw new InvalidDataException("CWHLS3011: missing primary compiler output.");
            }
            foreach (JsonElement row in rows)
            {
                DateTimeOffset time = row.GetProperty("timestampUtc").GetDateTimeOffset();
                if (time.Offset != TimeSpan.Zero || time < previous || time > interval.ObservationFinishedUtc ||
                    time > DateTimeOffset.UtcNow)
                    throw new InvalidDataException("Launch outside observer interval: " + node.NodeKey);
                previous = time;
            }
        }
        witness?.Finish();
        if (generatorProjects.Count != 0)
            throw new InvalidDataException("CWHLS3011: missing compiler witness for a frozen project.");
        string schema = witness is not null ? CoreHlsExecutionEvidenceV1.WitnessSchema :
            scope is null ? CoreHlsExecutionEvidenceV1.Schema :
            targetPins is null ? CoreHlsExecutionEvidenceV1.IsolatedSchema : CoreHlsExecutionEvidenceV1.InventorySchema;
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
        return new(statement, challenge, interval.ObservationFinishedUtc, scope, clockStart, clockTimestamp, schema);
    }
}
