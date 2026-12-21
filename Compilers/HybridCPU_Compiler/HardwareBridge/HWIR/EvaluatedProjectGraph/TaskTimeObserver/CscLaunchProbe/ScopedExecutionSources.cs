using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Security.Principal;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HardwareBridge.CscLaunchProbe;

internal sealed partial class ScopedExecutionHost
{
    // Operator confirmation is local execution authorization only. No proposal
    // or digest from a redirected stream may impersonate a source principal.
    private static string LocalLine(int limit, CancellationToken token)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw Denied("A dedicated interactive source console is required.");
        var line = new StringBuilder();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!Console.KeyAvailable) { token.WaitHandle.WaitOne(25); continue; }
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) return line.ToString();
            if (key.Key == ConsoleKey.Backspace && line.Length > 0) { line.Length--; continue; }
            if (char.IsControl(key.KeyChar) || line.Length >= limit) throw Denied("Invalid local input.");
            line.Append(key.KeyChar);
        }
    }

    private static byte[] Proposal(CancellationToken token)
    {
        Console.WriteLine("Enter the single-line UTF-8 JSON proposal as base64.");
        byte[] bytes = Convert.FromBase64String(LocalLine(87384, token));
        if (bytes.Length is < 1 or > 65536) throw Denied("Invalid proposal length.");
        return bytes;
    }

    private static void Confirm<T>(T document, byte[] bytes, CancellationToken token)
    {
        Report(new { review = document, sha256 = Hash(bytes), admission = "NotAdmitted" });
        Console.WriteLine("Enter APPROVE followed by a space and the independently checked SHA-256.");
        if (LocalLine(72, token) != "APPROVE " + Hash(bytes)) throw Denied("Execution approval declined.");
    }

    private static void ApprovePlan(RegistryKey machine, Principals roles, Signers s, Guid id, CancellationToken token)
    {
        var bytes = Proposal(token);
        var plan = Parse<Plan>(bytes);
        var data = Parse<Issued>(ProjectIssuance(roles, id, plan, new string('0', 64)));
        SeparateData(s, data);
        Confirm(plan, bytes, token);
        WriteDocument(Path.Combine(s.ControlRoot, id.ToString("D") + ".plan.json"), bytes, () =>
        {
            token.ThrowIfCancellationRequested();
            RecheckSigners(machine, roles, s);
            using var existing = machine.OpenSubKey(Attempts + @"\" + id.ToString("D"));
            if (existing is not null) throw Denied("Already issued.");
            CoreHlsCaptureEngineV1.ValidateScopedChallenge(data.Challenge, data.AppContainerSid);
        }, s.ControlSourceSid, [s.ControllerSid], token);
        Report(new { status = "PlanApproved", attemptId = id, sha256 = Hash(bytes) });
    }

    private sealed record Sample(int ParentPid, long ParentCreated, int ChildPid, long ChildCreated,
        DateTimeOffset SeenUtc, string Image, string ImageSha256, string WorkerSid);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int kind,
        [Out] nint[] info, int length, out int returned);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags,
        StringBuilder path, ref int length);

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created,
        out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, nint job, out bool member);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenThread(uint access, bool inherit, int tid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int GetProcessIdOfThread(SafeFileHandle thread);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenThreadToken(SafeFileHandle thread, uint access, bool asSelf,
        out SafeAccessTokenHandle token);

    private static int RequirePrimaryThread(Process child)
    {
        child.Refresh();
        var threads = child.Threads;
        try
        {
            if (threads.Count != 1) throw Denied("Expected one pre-resume compiler thread.");
            int tid = threads[0].Id;
            using var handle = OpenThread(0x0800, false, tid); // THREAD_QUERY_LIMITED_INFORMATION
            if (handle.IsInvalid || GetProcessIdOfThread(handle) != child.Id)
                throw Denied("Cannot bind the primary thread to the compiler.");
            // A thread token would override the previously verified process identity.
            bool impersonating = OpenThreadToken(handle, 8, true, out var token);
            int error = Marshal.GetLastWin32Error();
            using (token)
                if (impersonating || error != 1008 /* ERROR_NO_TOKEN */)
                    throw Denied("Cannot establish absence of compiler thread impersonation.");
            return tid;
        }
        finally { foreach (ProcessThread thread in threads) thread.Dispose(); }
    }

    private Sample? Inspect(Process child)
    {
        const uint queryLimitedInformation = 0x1000 | 0x100000; // QUERY_LIMITED_INFORMATION | SYNCHRONIZE
        using var handle = OpenProcess(queryLimitedInformation, false, child.Id);
        if (handle.IsInvalid) return null;
        int length = 32768;
        var path = new StringBuilder(length);
        if (!QueryFullProcessImageName(handle, 0, path, ref length) ||
            !string.Equals(path.ToString(), issued.CompilerPath, StringComparison.OrdinalIgnoreCase)) return null;
        CoreHlsCaptureEngineV1.VerifyLiveCompilerToken(handle, issued.AppContainerSid);
        if (compilerWitnessKey is not null)
        {
            // The probe verifies its exact job limits. Independently require
            // membership and the issued worker on the sampled compiler handle.
            if (!IsProcessInJob(handle, 0, out bool member) || !member ||
                !OpenProcessToken(handle, 8, out var childToken)) return null;
            using (childToken)
            using (var principal = new WindowsIdentity(childToken.DangerousGetHandle()))
                if (principal.User?.Value != issued.WorkerSid) return null;
        }
        var info = new nint[6];
        int size = info.Length * IntPtr.Size;
        if (NtQueryInformationProcess(handle, 0, info, size, out int used) != 0 ||
            used != size || info[4] != child.Id) return null;
        int parentId = checked((int)info[5]);
        using var parent = OpenProcess(queryLimitedInformation, false, parentId);
        var now = DateTimeOffset.UtcNow;
        const uint waitTimeout = 258;
        if (parent.IsInvalid || !GetProcessTimes(parent, out long parentTime, out _, out _, out _) ||
            !GetProcessTimes(handle, out long created, out _, out _, out _) ||
            parentTime > created || created > now.ToFileTime() ||
            WaitForSingleObject(parent, 0) != waitTimeout || WaitForSingleObject(handle, 0) != waitTimeout) return null;
        // Verify the live probe token independently of the worker's own checks.
        length = 32768;
        var probe = new StringBuilder(length);
        if (!QueryFullProcessImageName(parent, 0, probe, ref length) ||
            !string.Equals(probe.ToString(), issued.ProbePath, StringComparison.OrdinalIgnoreCase) ||
            !OpenProcessToken(parent, 8, out var parentToken)) return null;
        string? workerSid;
        using (parentToken)
        using (var principal = new WindowsIdentity(parentToken.DangerousGetHandle()))
            workerSid = principal.User?.Value;
        if (workerSid != issued.WorkerSid) return null;
        if (WaitForSingleObject(parent, 0) != waitTimeout || WaitForSingleObject(handle, 0) != waitTimeout) return null;
        // The image at this path is held and hashed by the independent input lease.
        return new(parentId, parentTime, child.Id, created, now, path.ToString(), issued.Challenge.CompilerSha256,
            workerSid);
    }

    private sealed record Telemetry(string Digest, string Files, KernelEvents Events, Sample[] Samples,
        DateTimeOffset Start, DateTimeOffset End, string Ticket);

    private Telemetry Collect(
        RegistryKey machine, Signers s, CancellationToken token)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected) throw Denied("Dedicated telemetry console required.");
        Console.WriteLine("Enter the dedicated live executor PID before it starts any evaluation or compiler children.");
        if (!int.TryParse(LocalLine(10, token), out int pid) || pid <= 0) throw Denied("Invalid executor PID.");
        using var launcher = OpenProcess(0x101000, false, pid);
        int length = 32768;
        var image = new StringBuilder(length);
        if (launcher.IsInvalid || !QueryFullProcessImageName(launcher, 0, image, ref length) ||
            !string.Equals(image.ToString(), issued.ExecutorPath, StringComparison.OrdinalIgnoreCase) ||
            !GetProcessTimes(launcher, out long executorCreated, out _, out _, out _) ||
            WaitForSingleObject(launcher, 0) != 258)
            throw Denied("Executor process does not match the pinned path.");
        using var events = new KernelEvents(pid, issued.Challenge.SourceRoot, compilerWitnessKey is not null);
        // Keep the process handle open throughout collection so this PID cannot
        // identify a replacement process while its descendants are observed.
        if (WaitForSingleObject(launcher, 0) != 258)
            throw Denied("Executor exited before ETW collection was ready.");
        var start = DateTimeOffset.UtcNow;
        var samples = new Dictionary<(int, long), Sample>();
        string name = Path.GetFileNameWithoutExtension(issued.CompilerPath);
        Report(new { status = "TelemetryReady", issued.AttemptId, issuedSha256 = issuedPin, executorCreated, start });
        Console.WriteLine("Press Enter after observation ends, then enter the broker lease ticket.");
        while (true)
        {
            Live(token);
            events.Check();
            if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Enter) break;
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var child in processes)
                {
                    token.ThrowIfCancellationRequested();
                    Sample? sample;
                    try { sample = Inspect(child); }
                    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or
                        System.ComponentModel.Win32Exception or InvalidDataException) { continue; }
                    if (sample is null || sample.ChildCreated < start.ToFileTime()) continue;
                    var identity = (sample.ChildPid, sample.ChildCreated);
                    if (samples.ContainsKey(identity)) continue;
                    if (compilerWitnessKey is not null)
                    {
                        if (!events.TryLiveKey(sample.ChildPid, sample.ParentPid, out ulong key)) continue;
                        if (samples.Count >= 65) throw Denied("Too many HC launches.");
                        OfferCompilerKey(machine, s, events, child, sample, key, token);
                    }
                    samples.Add(identity, sample);
                    if (samples.Count > 65) throw Denied("Too many observed compiler processes.");
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
            token.WaitHandle.WaitOne(10);
        }
        var end = DateTimeOffset.UtcNow;
        var rows = samples.Values.OrderBy(x => x.ChildCreated).ThenBy(x => x.ChildPid).ToArray();
        string ticket = LocalLine(64, token);
        if (!Pin(ticket) || samples.Count == 0) throw Denied("Missing live compiler samples or ticket.");
        CheckReservation(ticket);
        var (trace, fileTrace) = events.Finish(new { issued.AttemptId, issuedSha256 = issuedPin,
            reservationSha256 = Hash(Reservation(ticket)), issued.AppContainerSid, executorPid = pid,
            start, end }, rows, start, end, token);
        string digest = Hash(trace);
        string files = Hash(fileTrace);
        foreach (var (pin, data) in new[] { (digest, trace), (files, fileTrace) })
            WriteDocument(Path.Combine(issued.RawRoot, pin), data, () =>
        {
            RecheckSigners(machine, roles, s);
            Live(token);
            CheckReservation(ticket);
        }, s.WitnessSourceSid, [roles.IssuerSid, roles.HostSid, s.ControllerSid, s.ObserverSid, s.ControlSourceSid], token, pin);
        Report(new { status = "RuntimeTraceReady", issued.AttemptId, runtimeTraceSha256 = digest,
            fileSystemTraceSha256 = files, start, end });
        return new(digest, files, events, rows, start, end, ticket);
    }

    private sealed record IndexInput(string Schema, Guid AttemptId, string IssuedSha256, CaptureInputs Capture,
        string EvaluationSha256, string CompilerGraphSha256, string CoreSnapshotSha256, string CaptureReceiptSha256,
        string ExactEvaluationSha256, DateTimeOffset ObservationStartedUtc, DateTimeOffset EvaluationStartedUtc,
        DateTimeOffset EvaluationFinishedUtc, DateTimeOffset ObservationFinishedUtc, ulong EvaluatorProcessKey,
        string EnvironmentBeforeSha256, string EnvironmentAfterSha256, string IsolationReceiptSha256,
        string SourceObservationSha256, string? GeneratorRequestPinsSha256)
    {
        public string? RawImportSha256 { get; init; }
        public string? CompilerWitnessSha256 { get; init; }
        public string? CompilerWitnessKeySha256 { get; init; }
    }

    private sealed record Projection(IndexInput Input, CoreHlsIntervalPinsV1 Interval, string Statement)
    {
        internal bool Matches(Observed row) =>
            CapturePins(row) == Input.Capture && row.Interval == Interval &&
            row.Scope.SnapshotSha256 == Input.CoreSnapshotSha256 &&
            row.EvaluationSha256 == Input.EvaluationSha256 && row.ExactEvaluationSha256 == Input.ExactEvaluationSha256 &&
            row.CaptureReceiptSha256 == Input.CaptureReceiptSha256 && row.CompilerGraphSha256 == Input.CompilerGraphSha256;
    }

    private Projection ProjectIndex(Telemetry trace,
        CoreHlsCaptureEngineV1.InputLease lease, Signers s, Action validate, CancellationToken token)
    {
        var input = Parse<IndexInput>(Proposal(token));
        validate();
        bool collect = input.Schema == "hardwarebridge/telemetry-index-input/v2";
        if (input.CompilerWitnessKeySha256 != compilerWitnessKey)
            throw Denied("Telemetry proposal differs from the independent compiler witness pin.");
        if ((!collect && input.Schema != "hardwarebridge/telemetry-index-input/v1") ||
            collect != (input.RawImportSha256 is not null) || collect != (input.CompilerWitnessSha256 is not null) ||
            collect != (input.CompilerWitnessKeySha256 is not null) || input.AttemptId != issued.AttemptId ||
            input.IssuedSha256 != issuedPin || input.Capture is null || input.EvaluatorProcessKey == 0 ||
            input.EnvironmentBeforeSha256 != issued.Challenge.EnvironmentSha256 ||
            input.EnvironmentAfterSha256 != issued.Challenge.EnvironmentSha256 ||
            input.ObservationStartedUtc < trace.Start || input.ObservationFinishedUtc > trace.End ||
            input.ObservationStartedUtc > input.EvaluationStartedUtc ||
            input.EvaluationStartedUtc >= input.EvaluationFinishedUtc ||
            input.EvaluationFinishedUtc > input.ObservationFinishedUtc)
            throw Denied("Telemetry proposal differs from issuance, environment or observed interval.");
        void CheckImport()
        {
            token.ThrowIfCancellationRequested();
            validate();
            lease.CheckLive();
        }
        HashSet<string>? imported = null;
        if (collect)
        {
            if (!Pin(input.RawImportSha256!) || !Pin(input.CompilerWitnessSha256!) ||
                !Pin(input.CompilerWitnessKeySha256!) || input.CompilerWitnessKeySha256 == issued.Challenge.ObserverKeySha256)
                throw Denied("Invalid import or compiler witness pins.");
            imported = CollectRawRoot(input.RawImportSha256!, s, CheckImport, token);
        }
        using var engine = new CoreHlsCaptureEngineV1();
        var request = Bind(engine, input.Capture, token);
        try
        {
            var evaluation = Read(input.EvaluationSha256, 64 * MiB, token);
            var report = engine.BindEvaluation(request, evaluation, input.EvaluationSha256,
                issued.ManifestSha256, input.Capture.RequestSha256, issued.Challenge.BuildRunId, token);
            if (report.CompilerGraphSha256 != input.CompilerGraphSha256 ||
                request.ExportCaptureBindingReceipt().Sha256 != input.CaptureReceiptSha256)
                throw Denied("Telemetry graph or capture receipt differs from proposal.");
            if (collect)
            {
                CollectBoundInputs(request, s, CheckImport, token);
                if (input.Capture.ReferencedNodesSha256 is { } refs)
                    CollectReferencedInputs(refs, s, CheckImport, token);
            }
            CoreHlsCaptureEngineV1.ReviewScopedEvaluation(issued.EvidenceRoot, input.ExactEvaluationSha256, lease, token);
            using var doc = JsonDocument.Parse(evaluation, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
            var observations = request.Run.ReferencedNodeObservations.ToDictionary(n => n.Evidence.NodeKey,
                n => n.Observation, StringComparer.Ordinal);
            observations.Add(request.Run.Evidence!.NodeKey, request.Run.FileObservation!);
            var nodes = report.Nodes.Select(n =>
            {
                var io = observations[n.NodeKey];
                return new { n.NodeKey, n.LaunchRunId, io.ParentProcessKey, io.ChildProcessKey,
                    n.ResponseSha256, n.TargetInputReceiptSha256 };
            }).ToArray();
            var bytes = trace.Events.Project(input, doc.RootElement.GetProperty("sdkImportClosure"), nodes,
                report.RunManifestSha256, issued, trace, token);
            var digest = Hash(bytes);
            var interval = new CoreHlsIntervalPinsV1(input.ObservationStartedUtc, input.EvaluationStartedUtc,
                input.EvaluationFinishedUtc, input.ObservationFinishedUtc, trace.Files, trace.Digest, digest,
                input.IsolationReceiptSha256, input.SourceObservationSha256, input.GeneratorRequestPinsSha256)
            {
                CompilerWitnessSha256 = input.CompilerWitnessSha256,
                CompilerWitnessKeySha256 = input.CompilerWitnessKeySha256
            };
            MatchSamples(trace, input.Capture, interval, token);
            var scope = new CoreHlsExecutionScopeV2(issued.AttemptId, issued.SessionSha256, issued.SelectionSha256,
                input.Capture.RequestSha256, input.CoreSnapshotSha256, issued.AppContainerSid);
            Stream OpenRaw(string pin, CancellationToken ct)
            {
                if (pin == digest) return new MemoryStream(bytes, writable: false);
                if (collect && !File.Exists(Path.Combine(issued.RawRoot, pin)))
                {
                    CheckImport();
                    var data = lease.CopyLeasedRawInput(pin, ct);
                    WriteDocument(Path.Combine(issued.RawRoot, pin), data, CheckImport, s.WitnessSourceSid,
                        [roles.IssuerSid, roles.HostSid, s.ControllerSid, s.ObserverSid, s.ControlSourceSid], ct, pin);
                }
                return CoreHlsCaptureEngineV1.OpenExecutionInput(issued.RawRoot, pin, ct);
            }
            var evidence = engine.PrepareScopedExecutionEvidence(request, evaluation, input.EvaluationSha256,
                issued.ManifestSha256, input.Capture.RequestSha256, issued.Challenge, interval, scope, lease,
                OpenRaw, token);
            if (collect && evidence.StatementSchema != CoreHlsExecutionEvidenceV1.WitnessSchema)
                throw Denied("Missing independently witnessed compiler evidence.");
            var assembled = collect ? VerifyRawRoot(input, evidence, imported!, digest, bytes, CheckImport, token) : default;
            WriteDocument(Path.Combine(issued.RawRoot, digest), bytes, CheckImport, s.WitnessSourceSid,
                [roles.IssuerSid, roles.HostSid, s.ControllerSid, s.ObserverSid, s.ControlSourceSid], token, digest);
            if (collect)
            {
                CheckImport();
                Report(new { status = "RawRootReady", issued.AttemptId, input.RawImportSha256,
                    input.CompilerWitnessSha256, files = assembled.Count, bytes = assembled.Bytes,
                    statementSha256 = evidence.Sha256, admission = "NotAdmitted" });
            }
            Report(new { status = "ObserverIndexReady", issued.AttemptId, interval,
                statementSha256 = evidence.Sha256, admission = "NotAdmitted" });
            return new(input, interval, evidence.Sha256);
        }
        finally { engine.Release(request.Run); }
    }

    private void Produce(RegistryKey machine, Signers s, bool telemetry, CancellationToken token, bool projectIndex)
    {
        SeparateData(s, issued);
        var plan = Parse<Plan>(ApprovedPayload(roles, AwaitInbox(".plan.json", 96 * 1024, token)));
        if (Hash(ProjectIssuance(roles, issued.AttemptId, plan, issued.Challenge.NonceSha256)) != issuedPin)
            throw Denied("Unapproved challenge.");
        using var lease = LeaseInputs(token);
        Live(token);
        if (MarkerExists() || Value("Observed") is not null || Value("Decision") is not null)
            throw Denied("Source must start before reservation.");
        string prefix = issued.AttemptId.ToString("D");
        void Validate(string ticket)
        {
            RecheckSigners(machine, roles, s);
            CheckKeys();
            Live(token);
            CheckReservation(ticket);
            if (Value("Decision") is not null) throw Denied("Attempt already decided.");
        }
        if (!telemetry)
        {
            Report(new { status = "ApprovalSourceReady", issued.AttemptId, issuedSha256 = issuedPin });
            var bytes = Proposal(token);
            var approval = Parse<ObservationApproval>(bytes);
            var candidate = ReadObserved(ProjectObservation(approval));
            var (checkedEvidence, _) = Reconstruct(candidate, lease, token);
            Confirm(new { approval, statementSha256 = checkedEvidence.Sha256 }, bytes, token);
            WriteDocument(Path.Combine(s.ControlRoot, prefix + ".observed.json"), bytes, () =>
            {
                Validate(candidate.LeaseTicket);
                if (Value("Observed") is not null) throw Denied("Observation already issued.");
            }, s.ControlSourceSid, [s.ControllerSid], token);
            Report(new { status = "ObservationSourceApproved", issued.AttemptId, sha256 = Hash(bytes) });
            return;
        }

        var trace = Collect(machine, s, token);
        Projection? projected = projectIndex ?
            ProjectIndex(trace, lease, s, () => Validate(trace.Ticket), token) : null;
        var row = ReadObserved(CreateObservation(token));
        if (projected is not null && !projected.Matches(row))
            throw Denied("Controller approval differs from the telemetry inputs or interval.");
        if (row.LeaseTicket != trace.Ticket ||
            row.Interval.RuntimeTraceSha256 != trace.Digest || row.Interval.FileSystemTraceSha256 != trace.Files ||
            row.Interval.ObservationStartedUtc < trace.Start ||
            row.Interval.ObservationFinishedUtc > trace.End)
            throw Denied("Observation outside ETW telemetry.");
        trace.Events.Review(Read(row.Interval.ObserverIntervalSha256, 16 * MiB, token),
            row.Interval.EvaluationStartedUtc, row.Interval.EvaluationFinishedUtc);
        // ProjectIndex already checked this exact immutable capture and interval.
        if (projected is null) MatchSamples(trace, CapturePins(row), row.Interval, token);
        var (evidence, _) = Reconstruct(row, lease, token);
        if (projected is { } expected && expected.Statement != evidence.Sha256)
            throw Denied("Approved statement differs from telemetry projection.");
        var witness = new Witness("hardwarebridge/execution-witness/v1", issuedPin, row.LeaseTicket,
            row.Scope, row.Interval, row.ObservationSha256, row.ObservationPinsSha256,
            row.HbSnapshotSha256, row.CompilerGraphSha256);
        WriteDocument(Path.Combine(s.WitnessRoot, prefix + ".witness.json"),
            JsonSerializer.SerializeToUtf8Bytes(witness, Wire), () => Validate(row.LeaseTicket),
            s.WitnessSourceSid, [s.ObserverSid], token);
        Report(new { status = "WitnessReady", issued.AttemptId, statementSha256 = evidence.Sha256,
            admission = "NotAdmitted" });
    }

    private void MatchSamples(Telemetry trace, CaptureInputs capture,
        CoreHlsIntervalPinsV1 interval, CancellationToken token)
    {
        var pins = new List<(HardwareBridgeCscFileIoExpectedPinsV2 Pins, byte[] Log)>
        {
            (Parse<HardwareBridgeCscFileIoExpectedPinsV2>(Read(capture.ObservationPinsSha256, MiB, token)),
                Read(capture.LogSha256, 4 * MiB, token))
        };
        if (capture.ReferencedNodesSha256 is { } nodes)
            foreach (var node in Parse<CoreHlsNodeObservationInputV1[]>(Read(nodes, 64 * MiB, token)))
            {
                if (pins.Count >= 65 || node?.Pins is null || node.HostLog is not { Length: > 0 and <= 4 * MiB } ||
                    Hash(node.HostLog) != node.HostLogSha256) throw Denied("Invalid node launch inventory.");
                pins.Add((node.Pins, node.HostLog));
            }
        var remaining = trace.Samples.ToDictionary(x => (x.ChildPid, x.ChildCreated));
        var compilerKeys = new HashSet<ulong>();
        foreach (var (pin, log) in pins)
        {
            token.ThrowIfCancellationRequested();
            int newline = Array.IndexOf(log, (byte)'\n');
            if (newline <= 0) throw Denied("Missing compiler launch record.");
            int second = Array.IndexOf(log, (byte)'\n', newline + 1);
            if (second <= newline + 1 || second == log.Length - 1) throw Denied("Incomplete compiler launch log.");
            var strict = new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 };
            using var launch = JsonDocument.Parse(log.AsMemory(0, newline), strict);
            using var response = JsonDocument.Parse(log.AsMemory(newline + 1, second - newline - 1), strict);
            using var result = JsonDocument.Parse(log.AsMemory(second + 1), strict);
            if (compilerWitnessKey is not null &&
                (!result.RootElement.TryGetProperty("compilerWitnessNodeSha256", out var localNode) ||
                 !Pin(localNode.GetString()) || !trace.Events.CompletedWitness(pin.ChildProcessId, localNode.GetString())))
                throw Denied("Missing or conflicting HC output digest for live v4.");
            string cwd = launch.RootElement.GetProperty("workingDirectory").GetString()!;
            if (!Path.IsPathFullyQualified(cwd) || pin.RunId != issued.Challenge.BuildRunId ||
                pin.Inputs.Count is < 1 or > HardwareBridgeCscFileIoObservationV2Reader.MaximumInputCount)
                throw Denied("Compiler input scope differs from the issued run.");
            if (!compilerKeys.Add(pin.ChildProcessKey) ||
                !remaining.Remove((pin.ChildProcessId, pin.ChildCreationFileTimeUtc), out var sample) ||
                sample.ParentPid != pin.ParentProcessId || sample.ParentCreated != pin.ParentCreationFileTimeUtc ||
                sample.ParentPid != launch.RootElement.GetProperty("probePid").GetInt32() ||
                sample.ParentCreated != launch.RootElement.GetProperty("probeCreationFileTimeUtc").GetInt64() ||
                sample.ChildPid != result.RootElement.GetProperty("childPid").GetInt32() ||
                sample.ChildCreated != result.RootElement.GetProperty("childCreationFileTimeUtc").GetInt64() ||
                sample.ChildCreated < response.RootElement.GetProperty("timestampUtc").GetDateTimeOffset().ToFileTime() ||
                sample.SeenUtc > result.RootElement.GetProperty("timestampUtc").GetDateTimeOffset() ||
                sample.ChildCreated < interval.ObservationStartedUtc.ToFileTime() ||
                sample.SeenUtc > interval.ObservationFinishedUtc ||
                !string.Equals(sample.Image, pin.ChildImagePath, StringComparison.OrdinalIgnoreCase) ||
                sample.ImageSha256 != pin.ChildImageSha256)
                throw Denied("Missing or conflicting live process evidence.");
            var argv = launch.RootElement.GetProperty("arguments");
            if (argv.GetArrayLength() is < 1 or > 8192)
                throw Denied("Invalid compiler command argument count.");
            string commandPin = CoreHlsCaptureEngineV1.ScopedCommandSha256(issued.CompilerPath,
                argv.EnumerateArray().Select(a => a.GetString() ?? throw Denied("Missing compiler argument.")).ToArray());
            trace.Events.Match(pin.ChildProcessId, pin.ChildProcessKey, pin.ParentProcessId,
                pin.ParentProcessKey, pin.ChildImagePath, issued.ProbePath, commandPin, sample.SeenUtc,
                interval.ObservationStartedUtc, interval.ObservationFinishedUtc);
            if (compilerWitnessKey is not null)
                trace.Events.RequireWitnessAccess(pin.ChildProcessId, pin.ParentProcessKey, issued.CompilerPath,
                    launch.RootElement, token);
            string original = launch.RootElement.GetProperty("responseFilePath").GetString()!;
            string logical = CscCaptureHost.ResponseObservationPath(cwd, original,
                launch.RootElement.GetProperty("responseCopyPath").GetString()!, true);
            if (pin.Inputs.Single(i => i.Kind == "responseFile").RelativePath.Replace('\\', '/') != logical)
                throw Denied("Compiler response observation differs from the original argument.");
            trace.Events.RequireInputReads(pin.ChildProcessKey, cwd, original, pin.Inputs, token);
        }
        if (remaining.Count != 0) throw Denied("Unassigned compiler process.");
        trace.Events.RequireCompilerCoverage(issued.CompilerPath, compilerKeys);
    }
}
