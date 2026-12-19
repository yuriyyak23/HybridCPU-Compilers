using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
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
        }, s.ControlSourceSid, [s.ControllerSid]);
        Report(new { status = "PlanApproved", attemptId = id, sha256 = Hash(bytes) });
    }

    private sealed record Sample(int ParentPid, long ParentCreated, int ChildPid, long ChildCreated,
        DateTimeOffset SeenUtc, string Image, string ImageSha256);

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
        // The image at this path is held and hashed by the independent input lease.
        return new(parentId, parentTime, child.Id, created, now, path.ToString(), issued.Challenge.CompilerSha256);
    }

    private (string Digest, string Files, KernelEvents Events, Sample[] Samples, DateTimeOffset Start, DateTimeOffset End) Collect(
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
            WaitForSingleObject(launcher, 0) != 258)
            throw Denied("Executor process does not match the pinned path.");
        using var events = new KernelEvents(pid);
        var start = DateTimeOffset.UtcNow;
        var samples = new Dictionary<(int, long), Sample>();
        string name = Path.GetFileNameWithoutExtension(issued.CompilerPath);
        Report(new { status = "TelemetryReady", issued.AttemptId, issuedSha256 = issuedPin, start });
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
                    samples.TryAdd((sample.ChildPid, sample.ChildCreated), sample);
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
            reservationSha256 = Hash(Reservation(ticket)), issued.AppContainerSid, executorPid = pid, start, end }, rows);
        string digest = Hash(trace);
        string files = Hash(fileTrace);
        foreach (var (pin, data) in new[] { (digest, trace), (files, fileTrace) })
            WriteDocument(Path.Combine(issued.RawRoot, pin), data, () =>
        {
            RecheckSigners(machine, roles, s);
            Live(token);
            CheckReservation(ticket);
        }, s.WitnessSourceSid, [roles.IssuerSid, roles.HostSid, s.ControllerSid, s.ObserverSid, s.ControlSourceSid]);
        Report(new { status = "RuntimeTraceReady", issued.AttemptId, runtimeTraceSha256 = digest,
            fileSystemTraceSha256 = files, start, end });
        return (digest, files, events, rows, start, end);
    }

    private void Produce(RegistryKey machine, Signers s, bool telemetry, CancellationToken token)
    {
        SeparateData(s, issued);
        var plan = Parse<Plan>(ApprovedPayload(roles, AwaitInbox(".plan.json", 96 * 1024, token)));
        if (Hash(ProjectIssuance(roles, issued.AttemptId, plan, issued.Challenge.NonceSha256)) != issuedPin)
            throw Denied("Unapproved challenge.");
        using var lease = CoreHlsCaptureEngineV1.AcquireInputLease(issued.Challenge,
            Read(issued.ManifestSha256, 2 * MiB, token), issued.ManifestSha256,
            issued.ExecutorPath, issued.ProbePath, issued.CompilerPath, token);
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
            }, s.ControlSourceSid, [s.ControllerSid]);
            Report(new { status = "ObservationSourceApproved", issued.AttemptId, sha256 = Hash(bytes) });
            return;
        }

        var trace = Collect(machine, s, token);
        var row = ReadObserved(CreateObservation(token));
        if (row.Interval.RuntimeTraceSha256 != trace.Digest || row.Interval.FileSystemTraceSha256 != trace.Files ||
            row.Interval.ObservationStartedUtc < trace.Start ||
            row.Interval.ObservationFinishedUtc > trace.End)
            throw Denied("Observation outside ETW telemetry.");
        trace.Events.Review(Read(row.Interval.ObserverIntervalSha256, 16 * MiB, token),
            row.Interval.EvaluationStartedUtc, row.Interval.EvaluationFinishedUtc);
        var pins = new List<HardwareBridgeCscFileIoExpectedPinsV2>
        {
            Parse<HardwareBridgeCscFileIoExpectedPinsV2>(Read(row.ObservationPinsSha256, MiB, token))
        };
        if (row.ReferencedNodesSha256 is { } nodes)
            pins.AddRange(Parse<CoreHlsNodeObservationInputV1[]>(Read(nodes, 64 * MiB, token))
                .Select(n => n?.Pins ?? throw Denied("Missing node pins.")));
        var remaining = trace.Samples.ToDictionary(x => (x.ChildPid, x.ChildCreated));
        foreach (var pin in pins)
        {
            if (!remaining.Remove((pin.ChildProcessId, pin.ChildCreationFileTimeUtc), out var sample) ||
                sample.ParentPid != pin.ParentProcessId || sample.ParentCreated != pin.ParentCreationFileTimeUtc ||
                sample.ChildCreated < row.Interval.ObservationStartedUtc.ToFileTime() ||
                sample.SeenUtc > row.Interval.ObservationFinishedUtc ||
                !string.Equals(sample.Image, pin.ChildImagePath, StringComparison.OrdinalIgnoreCase) ||
                sample.ImageSha256 != pin.ChildImageSha256)
                throw Denied("Missing or conflicting live process evidence.");
            trace.Events.Match(pin.ChildProcessId, pin.ChildProcessKey, pin.ParentProcessId,
                pin.ParentProcessKey, pin.ChildImagePath, sample.SeenUtc);
        }
        if (remaining.Count != 0) throw Denied("Unassigned compiler process.");
        var (evidence, _) = Reconstruct(row, lease, token);
        var witness = new Witness("hardwarebridge/execution-witness/v1", issuedPin, row.LeaseTicket,
            row.Scope, row.Interval, row.ObservationSha256, row.ObservationPinsSha256,
            row.HbSnapshotSha256, row.CompilerGraphSha256);
        WriteDocument(Path.Combine(s.WitnessRoot, prefix + ".witness.json"),
            JsonSerializer.SerializeToUtf8Bytes(witness, Wire), () => Validate(row.LeaseTicket),
            s.WitnessSourceSid, [s.ObserverSid]);
        Report(new { status = "WitnessReady", issued.AttemptId, statementSha256 = evidence.Sha256,
            admission = "NotAdmitted" });
    }
}
