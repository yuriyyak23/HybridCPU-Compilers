using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HardwareBridge.CscLaunchProbe;

// The issuer publishes controller-approved REG_BINARY UTF-8 documents in
// HKLM (64-bit view). Neither worker may set the attempt values. Only the
// broker may create durable nonce keys. No paths, signing keys, observations
// or approvals are accepted from the command line, project or environment.
[SupportedOSPlatform("windows")]
internal sealed partial class ScopedExecutionHost : ICoreHlsExecutionAuthorityV2
{
    private const string Policy = @"SOFTWARE\CircuitWeave\HardwareBridge\ExecutionV2";
    private const int MiB = 1024 * 1024;
    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 32
    };

    // Issued precedes evaluation. Observed follows the independently observed
    // interval. Decision comes only after the observer reviews the exact statement.
    private sealed record Issued(string Schema, Guid AttemptId, string HostSid, string BrokerSid,
        string HostAssemblySha256, CoreHlsExecutionChallengeV1 Challenge, string SessionSha256,
        string SelectionSha256, string AppContainerSid, byte[] ObserverPublicKey, string ManifestSha256,
        string ExecutorPath, string ProbePath, string CompilerPath, string RawRoot, string EvidenceRoot, string WorkerSid);
    private sealed record Observed(string Schema, string IssuedSha256, string LeaseTicket,
        CoreHlsExecutionScopeV2 Scope, CoreHlsIntervalPinsV1 Interval, string SemanticContextSha256,
        string CaptureSha256, string LogSha256, string TargetReceiptSha256, string ResponseSha256,
        string ObservationSha256, string ObservationPinsSha256, string? ReferencedNodesSha256,
        string EvaluationSha256, string ExactEvaluationSha256, string CaptureReceiptSha256,
        string HbSnapshotSha256, string CompilerGraphSha256);
    private sealed record Decision(string Schema, string ObservedSha256, string StatementSha256,
        byte[] Signature, bool Authorized);

    private readonly RegistryKey attempt;
    private readonly RegistryKey ledger;
    private readonly Issued issued;
    private readonly string issuedPin;
    private readonly string pipeName;
    private readonly long started = System.Diagnostics.Stopwatch.GetTimestamp();
    private readonly DateTimeOffset opened = DateTimeOffset.UtcNow;
    private string? observedPin, decisionPin, statementPin;
    private CoreHlsExecutionScopeV2? verifiedScope;
    private byte[]? statementBytes;
    private NamedPipeClientStream? channel;
    private SafeProcessHandle? brokerPeer;
    private int attempted;

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool Pin(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    private static InvalidDataException Denied(string reason) => new("CWHLS2010: " + reason);
    private static T Parse<T>(byte[] bytes) where T : class =>
        JsonSerializer.Deserialize<T>(bytes, Wire) ?? throw Denied("Missing authority document.");

    private ScopedExecutionHost(Guid id, RegistryKey attempt, RegistryKey ledger, Principals roles,
        byte[]? issuance, CancellationToken token, bool compilerChild = false)
    {
        this.roles = roles;
        this.attempt = attempt;
        this.ledger = ledger;
        pipeName = "CircuitWeave.HB.ExecutionV2." + id.ToString("N");
        byte[] bytes = issuance ?? Value("Issued") ?? throw Denied("No independent machine challenge.");
        issuedPin = Hash(bytes);
        issued = Parse<Issued>(bytes);
        if (issued.Schema != "hardwarebridge/execution-issuance/v2" || issued.AttemptId != id ||
            issued.WorkerSid != roles.WorkerSid ||
            issued.HostSid != roles.HostSid || issued.BrokerSid != roles.BrokerSid ||
            issued.HostAssemblySha256 != roles.HostAssemblySha256 || issued.Challenge.Deployment != roles.Deployment ||
            !issued.ObserverPublicKey.AsSpan().SequenceEqual(roles.ObserverPublicKey) ||
            !Pin(issued.SessionSha256) || !Pin(issued.SelectionSha256) || !Pin(issued.ManifestSha256) ||
            !Pin(issued.Challenge.NonceSha256) || issued.ObserverPublicKey.Length is < 1 or > 1024 ||
            Hash(issued.ObserverPublicKey) != issued.Challenge.ObserverKeySha256 ||
            issued.Challenge.StartUtc.Offset != TimeSpan.Zero || issued.Challenge.EndUtc.Offset != TimeSpan.Zero ||
            opened < issued.Challenge.StartUtc || opened >= issued.Challenge.EndUtc)
            throw Denied("Invalid issuance, observer or Windows principal.");
        CoreHlsCaptureEngineV1.ValidateScopedChallenge(issued.Challenge, issued.AppContainerSid);
        using var policyMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var approvalBytes = ReadGovernance(policyMachine, id);
        governance = VerifyGovernance(approvalBytes, roles, issued, token);
        governancePin = Hash(approvalBytes);
        compilerWitnessKey = ReadCompilerWitnessKey(policyMachine, id);
        if (compilerWitnessKey == governance.KeySha256 || compilerWitnessKey == Hash(roles.ControllerPublicKey) ||
            compilerWitnessKey == Hash(roles.ObserverPublicKey))
            throw Denied("Compiler witness must have an independent signing key.");
        using var observer = ECDsa.Create();
        observer.ImportSubjectPublicKeyInfo(issued.ObserverPublicKey, out int consumed);
        if (consumed != issued.ObserverPublicKey.Length || observer.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
            throw Denied("Invalid observer public key.");
        token.ThrowIfCancellationRequested();
        CheckKeys();
        if (compilerChild) return; // Compiler children require an existing reservation below.
        using var spent = ledger.OpenSubKey(issued.Challenge.NonceSha256);
        if (spent is not null || MarkerExists()) throw Denied("Nonce already reserved or consumed.");
    }

    // MSBuild CscToolExe supplies ordinary compiler arguments. The environment
    // selects an attempt only. The SID and image pins come from HKLM.
    internal static int RunCompiler(Guid id, string[] arguments, CancellationToken token)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var roles = ReadPolicy(machine);
        using var identity = WindowsIdentity.GetCurrent();
        using var policy = machine.OpenSubKey(Policy) ?? throw Denied("Missing execution policy.");
        var excluded = new HashSet<string>(StringComparer.Ordinal) { roles.HostSid, roles.IssuerSid, roles.BrokerSid };
        Signers? sourceRoles = null;
        if (policy.GetValueNames().Contains("Signers", StringComparer.OrdinalIgnoreCase))
        {
            var signers = sourceRoles = ReadSigners(machine, roles);
            excluded.UnionWith([signers.ControllerSid, signers.ObserverSid, signers.ControlSourceSid, signers.WitnessSourceSid]);
        }
        if (identity.User is not { } user || user.Value != roles.WorkerSid || Admin(user.Value) || excluded.Contains(user.Value) ||
            identity.Groups is not { } groups || groups.Any(g => Admin(g.Value) || excluded.Contains(g.Value)))
            throw Denied("MSBuild compiler worker must be separate from execution authority roles.");
        using var deployment = CoreHlsCaptureEngineV1.AcquireDeploymentLease(roles.Deployment, token);
        if (Hash(CoreHlsCaptureEngineV1.ReadCaptureInput(typeof(ScopedExecutionHost).Assembly.Location,
                16 * MiB, token)) != roles.HostAssemblySha256)
            throw Denied("Compiler probe assembly differs from machine approval.");
        string path = Attempts + "\\" + id.ToString("D");
        using var attempt = machine.OpenSubKey(path) ?? throw Denied("Missing compiler attempt.");
        using var ledger = machine.OpenSubKey(Spent) ?? throw Denied("Missing nonce ledger.");
        var host = new ScopedExecutionHost(id, attempt, ledger, roles, null, token, compilerChild: true);
        var issued = host.issued;
        var challenge = issued.Challenge;
        string reservation = Spent + "\\" + challenge.NonceSha256;
        using var entry = machine.OpenSubKey(reservation) ?? throw Denied("Broker has not reserved this attempt.");
        foreach (var key in new[] { Policy, Attempts, path, Spent, reservation })
            foreach (var right in new[] { RegistryRights.SetValue, RegistryRights.CreateSubKey,
                         RegistryRights.Delete, RegistryRights.ChangePermissions, RegistryRights.TakeOwnership })
                RequireDenied(machine, key, right);
        static string? Input(string name) => Environment.GetEnvironmentVariable("CW_CSC_PROBE_" + name);
        if (Environment.ProcessPath != issued.ProbePath || roles.Deployment.ProcessImageSha256 != challenge.ProbeSha256 ||
            Input("RUN_ID") != challenge.BuildRunId || Input("SOURCE_ROOT") != challenge.SourceRoot ||
            Input("TARGET_PATH") != issued.CompilerPath || Input("EXPECTED_PATH") != issued.CompilerPath ||
            Input("EXPECTED_SHA256") != challenge.CompilerSha256)
            throw Denied("MSBuild invocation differs from the issued source, build, probe or compiler.");
        byte[] ReservationPin()
        {
            host.Live(token);
            host.CheckKeys();
            CheckRegistry(entry, roles.BrokerSid, true);
            if (host.Value("Observed") is not null || host.Value("Decision") is not null ||
                entry.GetValueNames().Contains("Commitment", StringComparer.OrdinalIgnoreCase) ||
                entry.GetValue("Reservation") is not byte[] { Length: 32 } pin ||
                entry.GetValueKind("Reservation") != RegistryValueKind.Binary)
                throw Denied("Missing, closed or consumed compiler reservation.");
            host.CheckWorkerBinding(entry, pin);
            return pin;
        }
        // This worker cannot consume the ticket. Host and broker independently
        // authenticate both stores and the ticket before committing evidence.
        var before = ReservationPin();
        var remaining = challenge.EndUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) throw Denied("Expired compiler challenge.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(remaining < TimeSpan.FromMinutes(10) ? remaining : TimeSpan.FromMinutes(10));
        ulong ObserveChild(int pid, long created, CancellationToken ct)
        {
            if (sourceRoles is null) throw Denied("Missing HC observation principal.");
            RecheckSigners(machine, roles, sourceRoles);
            ulong key = host.ReceiveCompilerKey(sourceRoles, before, pid, created, ct);
            RecheckSigners(machine, roles, sourceRoles);
            if (!before.AsSpan().SequenceEqual(ReservationPin())) throw Denied("Revoked HC reservation.");
            return key;
        }
        CscCaptureHost.WitnessLaunch BoundLaunch()
        {
            using var parent = System.Diagnostics.Process.GetCurrentProcess();
            if (sourceRoles is null || !GetProcessTimes(parent.SafeHandle, out long started, out _, out _, out _))
                throw Denied("Unbound compiler job owner.");
            return new(id, challenge.NonceSha256, challenge.BuildRunId, ObserveChild)
            {
                JobBindingSha256 = host.JobBinding(before, parent.Id, started),
                JobObserverSid = sourceRoles.WitnessSourceSid
            };
        }
        int result = host.compilerWitnessKey is null
            ? CoreHlsCaptureEngineV1.RunAppContainerCscCapture(arguments, issued.AppContainerSid,
                TimeSpan.FromMinutes(10), deadline.Token)
            : CscCaptureHost.RunWitnessed(arguments, TimeSpan.FromMinutes(10), deadline.Token,
                issued.AppContainerSid, BoundLaunch());
        if (!before.AsSpan().SequenceEqual(ReservationPin())) throw Denied("Compiler reservation changed.");
        return result;
    }

    private static void RequireDenied(RegistryKey machine, string path, RegistryRights rights)
    {
        try
        {
            using var writable = machine.OpenSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree, rights);
            if (writable is not null) throw Denied("Worker has conflicting authority permissions.");
        }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
    }

    internal static int Run(Guid id, string mode, CancellationToken token)
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            bool broker = mode == "--serve-scoped-hls", issuer = mode == "--issue-scoped-hls";
            var roles = ReadPolicy(machine);
            var signers = mode is "--plan-scoped-hls" or "--control-scoped-hls" or "--observe-scoped-hls"
                or "--approve-plan-hls" or "--approve-observation-hls" or "--telemetry-scoped-hls" or "--telemetry-index-v1"
                ? ReadSigners(machine, roles) : null;
            using var identity = WindowsIdentity.GetCurrent();
            string expected = mode switch
            {
                "--plan-scoped-hls" or "--control-scoped-hls" => signers!.ControllerSid,
                "--observe-scoped-hls" => signers!.ObserverSid,
                "--approve-plan-hls" or "--approve-observation-hls" => signers!.ControlSourceSid,
                "--telemetry-scoped-hls" or "--telemetry-index-v1" => signers!.WitnessSourceSid,
                "--issue-scoped-hls" => roles.IssuerSid,
                "--serve-scoped-hls" => roles.BrokerSid,
                "--capture-scoped-hls" => roles.HostSid,
                _ => throw Denied("Unknown execution role.")
            };
            if (identity.User?.Value != expected)
                throw Denied("Wrong Windows principal for this execution role.");
            using var deployment = CoreHlsCaptureEngineV1.AcquireDeploymentLease(roles.Deployment, token);
            if (Hash(CoreHlsCaptureEngineV1.ReadCaptureInput(typeof(ScopedExecutionHost).Assembly.Location,
                    16 * MiB, token)) != roles.HostAssemblySha256)
                throw Denied("Host differs from machine deployment approval.");
            string path = Policy + @"\Attempts\" + id.ToString("D");
            const string spent = Policy + @"\Spent";
            foreach (var right in new[] { RegistryRights.SetValue, RegistryRights.CreateSubKey,
                         RegistryRights.Delete, RegistryRights.ChangePermissions, RegistryRights.TakeOwnership })
            {
                RequireDenied(machine, Policy, right);
                if (!issuer) RequireDenied(machine, path, right);
            }
            if (!issuer) RequireDenied(machine, Attempts, RegistryRights.CreateSubKey);
            if (!broker) RequireDenied(machine, spent, RegistryRights.CreateSubKey);
            using var ledger = machine.OpenSubKey(spent, broker ? RegistryKeyPermissionCheck.ReadWriteSubTree :
                RegistryKeyPermissionCheck.ReadSubTree, RegistryRights.ReadKey |
                (broker ? RegistryRights.CreateSubKey : 0)) ?? throw Denied("Missing nonce ledger.");
            if (mode is "--plan-scoped-hls" or "--approve-plan-hls")
            {
                using var existing = machine.OpenSubKey(path);
                if (existing is not null) throw Denied("Attempt already exists.");
                if (mode == "--approve-plan-hls") ApprovePlan(machine, roles, signers!, id, token);
                else SignPlan(machine, roles, signers!, id, token);
                return 0;
            }
            var issuance = issuer ? CreateIssuance(roles, id, token) : null;
            if (issuance is not null)
                VerifyGovernance(ReadGovernance(machine, id), roles, Parse<Issued>(issuance), token);
            using var attempt = issuer ? CreateAttempt(machine, id) :
                machine.OpenSubKey(path) ?? throw Denied("Attempt is not provisioned.");
            var host = new ScopedExecutionHost(id, attempt, ledger, roles, issuance, token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            var remaining = host.issued.Challenge.EndUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero || remaining.TotalMilliseconds > uint.MaxValue - 1)
                throw Denied("Expired or unsupported execution deadline.");
            deadline.CancelAfter(remaining);
            if (mode is "--approve-observation-hls" or "--telemetry-scoped-hls" or "--telemetry-index-v1")
                host.Produce(machine, signers!, mode != "--approve-observation-hls", deadline.Token,
                    projectIndex: mode == "--telemetry-index-v1");
            else if (signers is not null) host.SignExecution(machine, signers, mode == "--observe-scoped-hls", deadline.Token);
            else if (issuer) host.Issue(issuance!, deadline.Token);
            else if (broker) host.Serve(deadline.Token);
            else host.Capture(deadline.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine(token.IsCancellationRequested ? "Cancelled" : "CWHLS2010: execution deadline expired.");
            return token.IsCancellationRequested ? 130 : 2;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            System.Security.SecurityException or JsonException or CryptographicException or ArgumentException or
            InvalidOperationException or NotSupportedException or KeyNotFoundException or FormatException or OverflowException or
            System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "Refused", message = ex.Message }));
            return 2;
        }
    }

    private byte[]? Value(string name)
    {
        if (!attempt.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
        if (attempt.GetValueKind(name) != RegistryValueKind.Binary ||
            attempt.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is not byte[] { Length: > 0 and <= 65536 } data)
            throw Denied("Invalid machine approval value: " + name);
        return data;
    }

    private void Live(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        if (now < opened || now >= issued.Challenge.EndUtc ||
            System.Diagnostics.Stopwatch.GetElapsedTime(started) >= issued.Challenge.EndUtc - opened ||
            Value("Issued") is not { } current || Hash(current) != issuedPin)
            throw Denied("Challenge expired, changed or revoked.");
    }

    private byte[] Await(string name, CancellationToken token)
    {
        while (true)
        {
            Live(token);
            if (Value(name) is { } bytes) return bytes;
            token.WaitHandle.WaitOne(100);
        }
    }

    private Observed ReadObserved(byte[] bytes)
    {
        var row = Parse<Observed>(bytes);
        if (row.Schema != "hardwarebridge/execution-observations/v1" || row.IssuedSha256 != issuedPin ||
            row.Interval.CompilerWitnessKeySha256 != compilerWitnessKey ||
            (row.Interval.CompilerWitnessSha256 is null) != (compilerWitnessKey is null) ||
            !Pin(row.LeaseTicket) || row.Scope.AttemptId != issued.AttemptId ||
            row.Scope.SessionSha256 != issued.SessionSha256 || row.Scope.SelectionSha256 != issued.SelectionSha256 ||
            row.Scope.AppContainerSid != issued.AppContainerSid || !Pin(row.Scope.RequestSha256) ||
            !Pin(row.Scope.SnapshotSha256) || !Pin(row.HbSnapshotSha256) || !Pin(row.CompilerGraphSha256))
            throw Denied("Invocation is outside the independently issued scope.");
        observedPin = Hash(bytes);
        return row;
    }

    private Decision ReadDecision(byte[] bytes)
    {
        var row = Parse<Decision>(bytes);
        if (row.Schema != "hardwarebridge/execution-decision/v1" || !row.Authorized ||
            row.ObservedSha256 != observedPin || !Pin(row.StatementSha256) || row.Signature.Length != 64)
            throw Denied("Missing or mismatched observer authorization.");
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(issued.ObserverPublicKey, out int consumed);
        if (consumed != issued.ObserverPublicKey.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            !key.VerifyHash(Convert.FromHexString(row.StatementSha256), row.Signature,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw Denied("Observer signature does not match the authorized statement.");
        decisionPin = Hash(bytes);
        return row;
    }

    private void Recheck(CancellationToken token)
    {
        Live(token);
        CheckKeys();
        if (Value("Observed") is not { } observations || Hash(observations) != observedPin ||
            Value("Decision") is not { } decision || Hash(decision) != decisionPin)
            throw Denied("Approval was changed or withdrawn.");
    }

    private byte[] Read(string pin, int max, CancellationToken token)
    {
        using var input = CoreHlsCaptureEngineV1.OpenExecutionInput(issued.RawRoot, pin, token);
        long length = input.Length;
        if (length <= 0 || length > max) throw new InvalidDataException("CWHLS3011: input exceeds its role limit.");
        var data = GC.AllocateUninitializedArray<byte>((int)length);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            var chunk = data.AsSpan(offset, (int)Math.Min(65536, length - offset));
            input.ReadExactly(chunk);
            hash.AppendData(chunk);
        }
        if (input.ReadByte() != -1 || input.Length != length || Convert.ToHexStringLower(hash.GetHashAndReset()) != pin)
            throw new InvalidDataException("CWHLS3011: raw bytes differ from independent pin.");
        return data;
    }

    private static void Report(object payload)
    {
        Console.WriteLine(JsonSerializer.Serialize(payload, Wire));
        Console.Out.Flush();
    }

    private void Capture(CancellationToken token)
    {
        using var lease = LeaseInputs(token);
        Live(token);
        if (Value("Observed") is not null || Value("Decision") is not null)
            throw Denied("Observation must begin after the input lease.");
        using var pipe = new NamedPipeClientStream(".", pipeName,
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        pipe.ConnectAsync(token).GetAwaiter().GetResult();
        CheckPipe(pipe);
        using var broker = PinPeer(pipe, issued.BrokerSid);
        brokerPeer = broker;
        pipe.WriteAsync(Convert.FromHexString(issuedPin), token).AsTask().GetAwaiter().GetResult();
        byte[] ticketBytes = new byte[32];
        pipe.ReadExactlyAsync(ticketBytes, token).AsTask().GetAwaiter().GetResult();
        channel = pipe;
        Live(token);
        string ticket = Convert.ToHexStringLower(ticketBytes);
        CheckReservation(ticket);
        Report(new { status = "InputsLeased", issued.AttemptId, issuedSha256 = issuedPin, leaseTicket = ticket });
        var row = ReadObserved(Await("Observed", token));
        if (row.LeaseTicket != ticket) throw Denied("Observation belongs to another lease.");
        CheckReservation(ticket);
        using var engine = new CoreHlsCaptureEngineV1();
        var request = Bind(engine, row, token);
        try
        {
            var result = engine.ExportScopedExecutionEvidence(request, Read(row.EvaluationSha256, 64 * MiB, token),
                row.EvaluationSha256, issued.ManifestSha256, row.Scope.RequestSha256, issued.Challenge, row.Interval,
                row.Scope, lease, (digest, ct) => CoreHlsCaptureEngineV1.OpenExecutionInput(issued.RawRoot, digest, ct),
                issued.EvidenceRoot, row.ExactEvaluationSha256, row.CaptureReceiptSha256, this,
                issued.ObserverPublicKey, (statement, ct) => ObtainSignature(statement, row, ct), token);
            Report(new { status = "Exported", issued.AttemptId, result.StatementSha256, result.BindingSha256,
                request.RequestSha256, row.CaptureReceiptSha256, admission = "NotAdmitted" });
        }
        finally { engine.Release(request.Run); }
    }

    private sealed record CaptureInputs(string SemanticContextSha256, string CaptureSha256, string LogSha256,
        string TargetReceiptSha256, string ResponseSha256, string ObservationSha256, string ObservationPinsSha256,
        string? ReferencedNodesSha256, string RequestSha256, string HbSnapshotSha256);

    private static CaptureInputs CapturePins(Observed row) =>
        new(row.SemanticContextSha256, row.CaptureSha256, row.LogSha256,
            row.TargetReceiptSha256, row.ResponseSha256, row.ObservationSha256, row.ObservationPinsSha256,
            row.ReferencedNodesSha256, row.Scope.RequestSha256, row.HbSnapshotSha256);

    private CoreHlsCompilationRequestV1 Bind(CoreHlsCaptureEngineV1 engine, Observed row, CancellationToken token) =>
        Bind(engine, CapturePins(row), token);

    private CoreHlsCompilationRequestV1 Bind(CoreHlsCaptureEngineV1 engine, CaptureInputs row, CancellationToken token)
    {
        // Keep the existing capture DTO deserialization contract. Optional
        // fields in a semantic context are not authority document fields.
        var inputs = new JsonSerializerOptions(Wire)
        {
            RespectRequiredConstructorParameters = false, RespectNullableAnnotations = false
        };
        T Input<T>(string digest, int limit) where T : class =>
            JsonSerializer.Deserialize<T>(Read(digest, limit, token), inputs) ??
                throw new InvalidDataException("CWHLS3011: missing capture input.");
        var semantic = Input<CoreHlsRequestInputV2>(row.SemanticContextSha256, 32 * MiB);
        var pins = Input<HardwareBridgeCscFileIoExpectedPinsV2>(row.ObservationPinsSha256, MiB);
        var nodes = row.ReferencedNodesSha256 is null ? [] :
            Input<CoreHlsNodeObservationInputV1[]>(row.ReferencedNodesSha256, 64 * MiB);
        var request = engine.CaptureAndBindWithObservation(Read(row.LogSha256, 4 * MiB, token), row.LogSha256,
            Read(row.TargetReceiptSha256, 2 * MiB, token), Read(row.ResponseSha256, 2 * MiB, token),
            Read(row.CaptureSha256, CoreCSharpHlsRequestV2.MaxRequestBytes, token), row.CaptureSha256,
            semantic, Read(row.ObservationSha256, HardwareBridgeCscFileIoObservationV2Reader.MaximumReceiptBytes, token),
            pins, token, nodes).Request;
        try
        {
            if (request.RequestSha256 != row.RequestSha256 || request.Run.SnapshotSha256 != row.HbSnapshotSha256)
                throw new InvalidDataException("CWHLS3001: issued request or HB snapshot differs from approval.");
            return request;
        }
        catch { engine.Release(request.Run); throw; }
    }

    private byte[] ObtainSignature(Stream statement, Observed row, CancellationToken token)
    {
        Live(token);
        if (statement.Length is < 1 or > MiB) throw Denied("Invalid statement length.");
        byte[] bytes = new byte[(int)statement.Length];
        statement.ReadExactly(bytes);
        CheckStatement(bytes, row);
        statementPin = Hash(bytes);
        Report(new { status = "SignatureRequired", issued.AttemptId, observedSha256 = observedPin,
            statementSha256 = statementPin, statementBase64 = bytes });
        var decision = ReadDecision(Await("Decision", token));
        if (decision.StatementSha256 != statementPin) throw Denied("Observer approved another statement.");
        verifiedScope = row.Scope;
        verifiedTicket = row.LeaseTicket;
        statementBytes = bytes;
        return decision.Signature;
    }

    private void CheckStatement(byte[] bytes, Observed row)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        var binding = root.GetProperty("binding");
        string? schema = root.GetProperty("schema").GetString();
        bool witnessed = schema == CoreHlsExecutionEvidenceV1.WitnessSchema;
        bool inventory = witnessed || schema == CoreHlsExecutionEvidenceV1.InventorySchema;
        if (witnessed != (row.Interval.CompilerWitnessSha256 is not null) ||
            witnessed != (row.Interval.CompilerWitnessKeySha256 is not null))
            throw Denied("Compiler witness downgrade or incomplete interval.");
        if (root.EnumerateObject().Count() != 10 ||
            !inventory && schema != CoreHlsExecutionEvidenceV1.IsolatedSchema ||
            root.GetProperty("isolationReceiptSchema").GetString() != CoreHlsCaptureEngineV1.IsolationReceiptSchema ||
            root.GetProperty("admission").GetString() != "NotAdmitted" ||
            root.GetProperty("sdkClosureComplete").ValueKind != JsonValueKind.False ||
            root.GetProperty("raw").GetArrayLength() is < 1 or > 4096 ||
            !JsonElement.DeepEquals(root.GetProperty("scope"), JsonSerializer.SerializeToElement(row.Scope, Wire)) ||
            !JsonElement.DeepEquals(root.GetProperty("challenge"), JsonSerializer.SerializeToElement(issued.Challenge, Wire)) ||
            !JsonElement.DeepEquals(root.GetProperty("interval"), JsonSerializer.SerializeToElement(row.Interval, Wire)) ||
            root.GetProperty("bindingSha256").GetString() != Hash(System.Text.Encoding.UTF8.GetBytes(binding.GetRawText())) ||
            binding.GetProperty("schema").GetString() != "hardwarebridge/evaluation-csc-binding/v1" ||
            binding.GetProperty("buildRunId").GetString() != issued.Challenge.BuildRunId ||
            binding.GetProperty("manifestSha256").GetString() != issued.ManifestSha256 ||
            binding.GetProperty("evaluationSha256").GetString() != row.EvaluationSha256 ||
            binding.GetProperty("requestSha256").GetString() != row.Scope.RequestSha256 ||
            binding.GetProperty("compilerGraphSha256").GetString() != row.CompilerGraphSha256 ||
            binding.GetProperty("snapshotSha256").GetString() != row.HbSnapshotSha256 ||
            binding.GetProperty("captureSha256").GetString() != row.CaptureSha256)
            throw new InvalidDataException("CWHLS3011: statement differs from independently approved scope or graph.");

        if (!inventory) return;
        var nodes = binding.GetProperty("nodes").EnumerateArray().ToArray();
        var raw = root.GetProperty("raw").EnumerateArray().ToArray();
        var witnesses = raw.Where(r => r.GetProperty("role").GetString() == "compilerWitness").ToArray();
        if (witnesses.Length != (witnessed ? 1 : 0) || witnessed &&
            (witnesses[0].GetProperty("sha256").GetString() != row.Interval.CompilerWitnessSha256 ||
             witnesses[0].GetProperty("nodeKey").ValueKind != JsonValueKind.Null ||
             witnesses[0].GetProperty("byteLength").GetInt64() > 16L * MiB))
            throw Denied("Invalid compiler witness raw role.");
        if (nodes.Length is < 1 or > 65 || bytes.Length > MiB)
            throw new InvalidDataException("CWHLS3011: invalid scoped inventory size.");
        int cursor = 0;
        long remaining = 1024L * MiB;
        Dictionary<string, long> seen = new(StringComparer.Ordinal);
        foreach (var artifact in raw)
        {
            string? pin = artifact.GetProperty("sha256").GetString();
            long length = artifact.GetProperty("byteLength").GetInt64();
            if (artifact.EnumerateObject().Count() != 4 || pin is not { Length: 64 } ||
                !pin.All(char.IsAsciiHexDigitLower) || length < 1 ||
                (seen.TryGetValue(pin, out long previous) ? previous != length :
                    (remaining -= length) < 0 || !seen.TryAdd(pin, length)))
                throw new InvalidDataException("CWHLS3011: invalid scoped raw inventory.");
        }
        foreach (var node in nodes)
        {
            string key = node.GetProperty("nodeKey").GetString() ?? throw Denied("Missing node key.");
            while (cursor < raw.Length && raw[cursor].GetProperty("role").GetString() != "launchLog")
            {
                if (raw[cursor].GetProperty("role").GetString() is "cscInputs" or "compilerInput")
                    throw Denied("Unexpected compiler input role.");
                cursor++;
            }
            if (cursor >= raw.Length || raw[cursor++].GetProperty("nodeKey").GetString() != key || cursor >= raw.Length)
                throw Denied("Missing node launch log.");
            var inputs = raw[cursor++];
            if (inputs.GetProperty("role").GetString() != "cscInputs" || inputs.GetProperty("nodeKey").GetString() != key ||
                inputs.GetProperty("sha256").GetString() != node.GetProperty("cscInputsSha256").GetString() ||
                inputs.GetProperty("byteLength").GetInt64() > 16L * MiB)
                throw Denied("Invalid Csc input capture.");
            int count = 0;
            long inputBytes = 0;
            while (cursor < raw.Length && raw[cursor].GetProperty("role").GetString() == "compilerInput")
            {
                var input = raw[cursor++];
                long length = input.GetProperty("byteLength").GetInt64();
                if (input.GetProperty("nodeKey").GetString() != key || ++count > 255 || length > 64L * MiB ||
                    (inputBytes += length) > 128L * MiB)
                    throw Denied("Invalid compiler input inventory.");
            }
            if (count == 0) throw Denied("Missing compiler inputs.");
            int outputs = 0;
            while (cursor < raw.Length && raw[cursor].GetProperty("role").GetString() is "compilerOutput0" or "compilerOutput1")
            {
                var output = raw[cursor++];
                if (outputs >= 2 || output.GetProperty("role").GetString() != $"compilerOutput{outputs++}" ||
                    output.GetProperty("nodeKey").GetString() != key || output.GetProperty("byteLength").GetInt64() > 128L * MiB)
                    throw Denied("Invalid compiler output inventory.");
            }
            if (outputs == 0) throw Denied("Missing compiler output.");
        }
        if (cursor != raw.Length) throw Denied("Unexpected trailing raw inventory.");
    }

    // Both principals check the same exact statement against machine state.
    // The independently provisioned machine records are the source of every
    // approval. A pipe reply alone is never sufficient for success.
    private byte[] Commitment(string statement) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        domain = "hardwarebridge/execution-consumption/v1", issued.AttemptId,
        issued.Challenge.NonceSha256, issuedSha256 = issuedPin, observedSha256 = observedPin,
        decisionSha256 = decisionPin, statementSha256 = statement
    }, Wire));

    private string? verifiedTicket;
    public bool TryConsume(CoreHlsExecutionChallengeV1 challenge, CoreHlsExecutionScopeV2 scope,
        string statementSha256, CancellationToken token)
    {
        if (Interlocked.Exchange(ref attempted, 1) != 0 || challenge != issued.Challenge ||
            scope != verifiedScope || statementSha256 != statementPin || statementBytes is null || verifiedTicket is null) return false;
        Recheck(token);
        CheckReservation(verifiedTicket);
        byte[] request = [.. Commitment(statementSha256), .. RandomNumberGenerator.GetBytes(32)];
        var pipe = channel ?? throw Denied("No live authority session.");
        CheckPipe(pipe);
        RequireLivePeer(brokerPeer);
        byte[] size = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, statementBytes.Length);
        token.ThrowIfCancellationRequested();
        try
        {
            pipe.WriteAsync(request, token).AsTask().GetAwaiter().GetResult();
            pipe.WriteAsync(size, token).AsTask().GetAwaiter().GetResult();
            pipe.WriteAsync(statementBytes, token).AsTask().GetAwaiter().GetResult();
            byte[] ack = new byte[32];
            pipe.ReadExactlyAsync(ack, token).AsTask().GetAwaiter().GetResult();
            RequireLivePeer(brokerPeer);
            Recheck(token);
            CheckReservation(verifiedTicket, request);
            if (!CryptographicOperations.FixedTimeEquals(ack, SHA256.HashData(request)))
                throw Denied("Broker acknowledgement differs from the submitted commitment.");
            pipe.WriteAsync(new byte[] { 1 }, token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (Exception error)
        {
            throw new IOException("CWHLS2010: nonce outcome uncertain. Retire this attempt without retry.", error);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    private static void RequireLivePeer(SafeProcessHandle? handle)
    {
        if (handle is null || handle.IsClosed || handle.IsInvalid || WaitForSingleObject(handle, 0) != 258)
            throw Denied("Execution pipe peer is no longer live.");
    }

    private static SafeProcessHandle PinPeer(PipeStream pipe, string expectedSid)
    {
        int pid;
        bool found = pipe is NamedPipeClientStream
            ? GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid)
            : GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid);
        if (!found || pid <= 0 || pid == Environment.ProcessId) throw Denied("Invalid execution pipe peer PID.");
        var peer = OpenProcess(0x101000, false, pid);
        try
        {
            RequireLivePeer(peer);
            int length = 32768;
            var path = new System.Text.StringBuilder(length);
            if (!QueryFullProcessImageName(peer, 0, path, ref length) ||
                !string.Equals(path.ToString(), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
                !OpenProcessToken(peer, 8, out var token))
                throw Denied("Cannot verify execution pipe peer image or query its token.");
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                if (identity.User?.Value != expectedSid) throw Denied("Wrong execution pipe peer principal.");
            RequireLivePeer(peer);
            return peer;
        }
        catch { peer.Dispose(); throw; }
    }

    private void CheckPipe(NamedPipeClientStream pipe)
    {
        var actual = pipe.GetAccessControl();
        if (actual.GetOwner(typeof(SecurityIdentifier))?.Value != issued.BrokerSid ||
            actual.GetSecurityDescriptorSddlForm(AccessControlSections.Access) !=
            AuthorityPipeAcl().GetSecurityDescriptorSddlForm(AccessControlSections.Access))
            throw Denied("Unexpected authority pipe owner or DACL.");
    }

    private PipeSecurity AuthorityPipeAcl()
    {
        var acl = new PipeSecurity();
        acl.SetOwner(new SecurityIdentifier(issued.BrokerSid));
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(issued.HostSid),
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(issued.BrokerSid),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return acl;
    }

    private void Serve(CancellationToken token)
    {
        using var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, AuthorityPipeAcl());
        Report(new { status = "AuthorityReady", issued.AttemptId });
        pipe.WaitForConnectionAsync(token).GetAwaiter().GetResult();
        using var hostPeer = PinPeer(pipe, issued.HostSid);
        byte[] hello = new byte[32];
        pipe.ReadExactlyAsync(hello, token).AsTask().GetAwaiter().GetResult();
        Live(token);
        if (!hello.AsSpan().SequenceEqual(Convert.FromHexString(issuedPin)) ||
            Value("Observed") is not null || Value("Decision") is not null)
            throw Denied("Stale lease or conflicting challenge.");
        byte[] ticket = RandomNumberGenerator.GetBytes(32);
        RequireLivePeer(hostPeer);
        using var reservation = Reserve(Convert.ToHexStringLower(ticket));
        Live(token);
        RequireLivePeer(hostPeer);
        pipe.WriteAsync(ticket, token).AsTask().GetAwaiter().GetResult();
        byte[] request = new byte[64];
        pipe.ReadExactlyAsync(request, token).AsTask().GetAwaiter().GetResult();
        var row = ReadObserved(Value("Observed") ?? throw Denied("Missing observed scope."));
        if (row.LeaseTicket != Convert.ToHexStringLower(ticket))
            throw Denied("Observation is outside this authority session.");
        var decision = ReadDecision(Value("Decision") ?? throw Denied("Missing observer decision."));
        if (!CryptographicOperations.FixedTimeEquals(request.AsSpan(0, 32), Commitment(decision.StatementSha256)))
            throw Denied("Consumption does not identify this challenge, scope and statement.");
        byte[] size = new byte[4];
        pipe.ReadExactlyAsync(size, token).AsTask().GetAwaiter().GetResult();
        int length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length is < 1 or > MiB) throw Denied("Invalid signed statement length.");
        byte[] bytes = new byte[length];
        pipe.ReadExactlyAsync(bytes, token).AsTask().GetAwaiter().GetResult();
        if (Hash(bytes) != decision.StatementSha256) throw Denied("Signed statement differs from approval.");
        CheckStatement(bytes, row);
        Recheck(token);
        CheckReservation(row.LeaseTicket);
        RequireLivePeer(hostPeer);
        reservation.SetValue("Commitment", request, RegistryValueKind.Binary);
        if (RegFlushKey(reservation.Handle) != 0) throw Denied("Nonce consumption outcome uncertain.");
        CheckReservation(row.LeaseTicket, request);
        Recheck(token);
        RequireLivePeer(hostPeer);
        pipe.WriteAsync(SHA256.HashData(request), token).AsTask().GetAwaiter().GetResult();
        // Keep the server handle alive until the client has read the reply.
        byte[] confirmation = new byte[1];
        pipe.ReadExactlyAsync(confirmation, token).AsTask().GetAwaiter().GetResult();
        if (confirmation[0] != 1) throw Denied("Nonce committed without a valid Host acknowledgement.");
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegCreateKeyExW(SafeRegistryHandle parent, string name, int reserved, string? keyClass,
        int options, int access, nint security, out SafeRegistryHandle key, out int disposition);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegFlushKey(SafeRegistryHandle key);
}
