using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using System.Globalization;
using System.Text;
using System.Globalization;
using System.Text;

namespace HardwareBridge.CscLaunchProbe;

internal sealed partial class ScopedExecutionHost
{
    // One consumer thread owns all event state until Stop drains the stream.
    private sealed class KernelEvents : IDisposable
    {
        private sealed record Lifetime(int Pid, int Parent, ulong Key, DateTimeOffset Start)
        {
            public DateTimeOffset? End { get; set; }
            public string? CommandLineSha256 { get; init; }
        }
        private sealed record Image(ulong Key, DateTimeOffset Time, string Path);
        private sealed record Io(ulong Key, DateTimeOffset Time, string Operation, string Path,
            long Offset, long Requested, [property: System.Text.Json.Serialization.JsonIgnore] ulong FileObject);
        private sealed record Completion(Io Request, DateTimeOffset Time, uint Status, ulong Information)
        {
            public string Result => Status == 0 ? "Present" :
                Request.Operation == "Open" && Status is 0xc0000034 or 0xc000003a ? "Missing" : "Other";
        }
        private readonly Dictionary<int, Lifetime> tree = new();
        // Only immutable starts cross from the ETW pump to the live sampler.
        // The drained tree remains authoritative for full interval validation.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (int Parent, ulong Key)> liveStarts = new();
        public bool TryLiveKey(int pid, int parent, out ulong key)
        {
            key = 0;
            if (!liveStarts.TryGetValue(pid, out var start)) return false;
            if (start.Parent != parent) throw Denied("ETW parent differs from the live compiler.");
            key = start.Key;
            return true;
        }
        private readonly HashSet<ulong> keys = new();
        private readonly List<Image> images = new();
        private readonly List<Completion> files = new();
        private readonly Dictionary<ulong, Io> pending = new();
        private readonly Dictionary<(ulong, ulong), string> names = new();
        private readonly TraceEventSession session;        private sealed record GeneratorEvent(int Pid, DateTimeOffset Time, int Sequence, string Text);
        private readonly List<GeneratorEvent> generatorEvents = new();
        private readonly HashSet<int> witnessPids = new();
        private readonly object witnessSync = new();
        private TraceEventSession? witnessSession;
        private Task<bool>? witnessPump;
        private bool witnessRequired;
        private bool witnessStopped;
        private const int MaximumGeneratorEvents = 131072;
        private readonly Task<bool> pump;
        private readonly int launcher;
        private long bytes;
        private bool stopped;
        private static DateTimeOffset Utc(TraceEvent e) => new(e.TimeStamp.ToUniversalTime());

        public KernelEvents(int launcher, string sourceRoot, bool witnessRequired = false)
        {
            this.launcher = launcher;
            session = new TraceEventSession("HB-" + Guid.NewGuid().ToString("N"),
                TraceEventSessionOptions.NoRestartOnCreate | TraceEventSessionOptions.Create);
            try
            {
                const KernelTraceEventParser.Keywords flags = KernelTraceEventParser.Keywords.Process |
                    KernelTraceEventParser.Keywords.Thread | KernelTraceEventParser.Keywords.ImageLoad |
                    KernelTraceEventParser.Keywords.FileIO | KernelTraceEventParser.Keywords.FileIOInit |
                    KernelTraceEventParser.Keywords.DiskFileIO;
                if (session.EnableKernelProvider(flags)) throw Denied("Unexpected existing ETW session.");
                var source = session.Source;
                var k = source.Kernel;
                k.LostEvent += _ => throw Denied("Lost kernel events.");
                k.ProcessStart += e =>
                {
                    if (e.ProcessID == launcher || tree.ContainsKey(e.ProcessID))
                        throw Denied("PID reuse during capture.");
                    if (e.ParentID != launcher && !tree.ContainsKey(e.ParentID)) return;
                    if (tree.Count >= 512 || e.UniqueProcessKey == 0 || !keys.Add(e.UniqueProcessKey) ||
                        tree.TryGetValue(e.ParentID, out var parent) && (parent.End != null || Utc(e) < parent.Start))
                        throw Denied("Ambiguous ETW process tree.");
                    // Keep the actual kernel command pin, without publishing command
                    // text for unrelated descendants in the executor's process tree.
                    string? command = e.CommandLine;
                    tree.Add(e.ProcessID, new(e.ProcessID, e.ParentID, e.UniqueProcessKey, Utc(e))
                    {
                        CommandLineSha256 = command is { Length: > 0 and <= 32766 }
                            ? Hash(MemoryMarshal.AsBytes(command.AsSpan())) : null
                    });
                    if (!liveStarts.TryAdd(e.ProcessID, (e.ParentID, e.UniqueProcessKey)))
                        throw Denied("Ambiguous live process key.");
                };
                k.ProcessStop += e =>
                {
                    if (!tree.TryGetValue(e.ProcessID, out var p)) return;
                    if (p.End != null || p.Key != e.UniqueProcessKey || Utc(e) < p.Start)
                        throw Denied("Inconsistent ETW process stop.");
                    p.End = Utc(e);
                    liveStarts.TryRemove(e.ProcessID, out _);
                };
                k.ImageLoad += e =>
                {
                    if (!tree.TryGetValue(e.ProcessID, out var p)) return;
                    RequireLifetime(p, Utc(e));
                    Charge(e.FileName);
                    images.Add(new(p.Key, Utc(e), e.FileName));
                };
                k.FileIOCreate += e => Begin(e, e.IrpPtr, e.FileObject, "Open", e.FileName);
                k.FileIORead += e => Begin(e, e.IrpPtr, e.FileObject, "Read", e.FileName, e.Offset, e.IoSize);
                // Boundary hashes miss a transient write followed by restoration.
                // Refuse even a write attempt from the executor or a descendant.
                // This guard does not establish absence of other mutations.
                k.FileIOWrite += e =>
                {
                    if (e.ProcessID != launcher && !tree.ContainsKey(e.ProcessID)) return;
                    string path = e.FileName;
                    if (string.IsNullOrEmpty(path) && tree.TryGetValue(e.ProcessID, out var process))
                        path = names.GetValueOrDefault((process.Key, e.FileObject), "");
                    Charge(path);
                    if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
                        path.AsSpan(2).Contains(':'))
                        throw Denied("Unresolved executor write scope.");
                    string relative = Path.GetRelativePath(sourceRoot, path);
                    if (!Path.IsPathRooted(relative) && relative != ".." &&
                        !relative.StartsWith(@"..\", StringComparison.Ordinal))
                        throw Denied("Observed executor write under the protected source root: " + relative);
                };
                k.FileIODirEnum += e => Begin(e, e.IrpPtr, e.FileObject, "Enumerate", e.DirectoryName);
                k.FileIOClose += e =>
                {
                    if (tree.TryGetValue(e.ProcessID, out var p)) names.Remove((p.Key, e.FileObject));
                };
                k.FileIOOperationEnd += e =>
                {
                    if (!pending.Remove(e.IrpPtr, out var op)) return;
                    uint status = unchecked((uint)e.NtStatus);
                    if (Utc(e) < op.Time || status == 0 && op.Operation == "Read" && e.ExtraInfo > (ulong)op.Requested)
                        throw Denied("Invalid ETW completion.");
                    if (status == 0 && op.Operation == "Open") names[(op.Key, op.FileObject)] = op.Path;
                    files.Add(new(op, Utc(e), status, e.ExtraInfo));
                };
                Counters(0);
                pump = Task.Factory.StartNew(() => source.Process(), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch { witnessSession?.Dispose(); session.Dispose(); throw; }
        }

        private void OnGeneratorEvent(TraceEvent e)
        {
            lock (witnessSync)
            {
                if (witnessStopped) throw Denied("Generator event arrived after ETW stop.");
                if (e.ID != 1 || e.PayloadNames.Length != 1 || e.PayloadValue(0) is not string value ||
                    value.Length is < 4 or > 102 || value[^1] != '\0') throw Denied("Invalid compiler witness ETW payload.");
                string content = value[..^1];
                int separator = content.IndexOf('|');
                if (separator <= 0 || !int.TryParse(content.AsSpan(0, separator), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int sequence) || sequence < 0)
                    throw Denied("Invalid compiler witness event sequence.");
                string text = content[(separator + 1)..];
                if (text.Length is < 1 or > 96 || text.Any(ch => ch > 0x7f || char.IsControl(ch)))
                    throw Denied("Invalid compiler witness event text.");
                if (!witnessPids.Contains(e.ProcessID)) return;
                if (generatorEvents.Count >= MaximumGeneratorEvents || generatorEvents.Count(g => g.Pid == e.ProcessID) >= 65538)
                    throw Denied("Compiler witness event budget exceeded.");
                generatorEvents.Add(new(e.ProcessID, Utc(e), sequence, text));
            }
        }

        public void RequireWitnessPids(IEnumerable<int> pids)
        {
            if (!witnessRequired) return;
            lock (witnessSync)
            {
                if (witnessStopped || witnessPids.Count != 0) throw Denied("Invalid compiler witness process binding.");
                foreach (int pid in pids)
                    if (pid <= 0 || !tree.ContainsKey(pid) || !witnessPids.Add(pid)) throw Denied("Compiler witness PID is outside sampled process tree.");
                if (witnessPids.Count == 0) throw Denied("No compiler witness processes were sampled.");
            }
        }
        private void Charge(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > 32767 || path.Any(char.IsControl) ||
                (bytes += 384L + path.Length * 6L) > 160L * MiB)
                throw Denied("Missing ETW path or trace budget exceeded.");
        }

        private static void RequireLifetime(Lifetime process, DateTimeOffset time)
        {
            if (time < process.Start || process.End is { } end && time > end)
                throw Denied("ETW event falls outside its process lifetime.");
        }

        private void Begin(TraceEvent e, ulong irp, ulong obj, string op, string path, long offset = 0, long size = 0)
        {
            if (!tree.TryGetValue(e.ProcessID, out var p)) return;
            RequireLifetime(p, Utc(e));
            if (op != "Open")
            {
                if (!names.TryGetValue((p.Key, obj), out string? opened) ||
                    !string.IsNullOrEmpty(path) && !string.Equals(path, opened, StringComparison.OrdinalIgnoreCase))
                    throw Denied("ETW operation has no matching live file object.");
                path = opened;
            }
            Charge(path);
            if (irp == 0 || obj == 0 || size < 0 || pending.Count >= 65536 ||
                !pending.TryAdd(irp, new(p.Key, Utc(e), op, path, offset, size, obj)))
                throw Denied("Ambiguous ETW IRP.");
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint ControlTraceW(ulong handle, string name, [In, Out] byte[] properties, uint command);

        private void Counters(uint command)
        {
            // EVENT_TRACE_PROPERTIES through RealTimeBuffersLost has the same
            // offsets on x86/x64. STOP returns the final session counters.
            byte[] data = new byte[8192];
            BinaryPrimitives.WriteInt32LittleEndian(data, data.Length);
            if (ControlTraceW(0, session.SessionName, data, command) != 0)
                throw Denied("ETW session control failed.");
            if (command == 1) session.StopOnDispose = false;
            foreach (int offset in new[] { 88, 96, 100 })
                if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)) != 0)
                    throw Denied("ETW reported lost events or buffers.");
        }

        public void Check()
        {
            if (!pump.IsCompleted) return;
            pump.GetAwaiter().GetResult();
            throw Denied("ETW consumer exited early.");
        }

        public (byte[] Runtime, byte[] Files) Finish(object header, Sample[] samples,
            DateTimeOffset start, DateTimeOffset end)
        {
            Check();
            Counters(1);
            if (!pump.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult() ||
                session.Source.EventsLost != 0 || pending.Count != 0 || tree.Count == 0 ||
                tree.Values.Any(p => p.End == null) || images.Count == 0 ||
                !files.Any(f => f.Request.Operation == "Read" && f.Status == 0 && f.Information > 0))
                throw Denied("Incomplete ETW evidence.");
            // Correlate again after stop. An event delivered before its stop
            // record may still carry a timestamp beyond that process's lifetime.
            var byKey = tree.Values.ToDictionary(p => p.Key);
            if (start >= end || tree.Values.Any(p => p.Start < start || p.End > end) ||
                images.Any(i => i.Time < start || i.Time > end) ||
                files.Any(f => f.Request.Time < start || f.Time > end))
                throw Denied("Executor activity falls outside the declared observation window.");
            foreach (var image in images) RequireLifetime(byKey[image.Key], image.Time);
            // A read or enumeration must be attributable to a completed open
            // of the same kernel file object in this process. A filename on
            // the I/O event alone does not establish that association.
            var opens = files.Where(f => f.Request.Operation == "Open" && f.Status == 0)
                .GroupBy(f => (f.Request.Key, f.Request.FileObject))
                .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Time).ToArray());
            foreach (var file in files)
            {
                var process = byKey[file.Request.Key];
                RequireLifetime(process, file.Request.Time);
                RequireLifetime(process, file.Time);
                if (file.Request.Operation != "Open" &&
                    (!opens.TryGetValue((file.Request.Key, file.Request.FileObject), out var candidates) ||
                     !candidates.Any(open => open.Time <= file.Request.Time &&
                         string.Equals(open.Request.Path, file.Request.Path, StringComparison.OrdinalIgnoreCase))))
                    throw Denied("File I/O lacks a preceding completed open for its process and file object.");
            }
            stopped = true;
            var runtime = JsonSerializer.SerializeToUtf8Bytes(new { schema = "hardwarebridge/windows-etw-runtime/v2",
                header, droppedEvents = 0, processes = tree.Values, images, samples }, Wire);
            var io = JsonSerializer.SerializeToUtf8Bytes(new { schema = "hardwarebridge/windows-etw-files/v1",
                header, droppedEvents = 0, files }, Wire);
            if (runtime.Length > 64 * MiB || io.Length > 256 * MiB) throw Denied("ETW role budget exceeded.");
            return (runtime, io);
        }

        private static void ValidateGeneratorEvents(GeneratorEvent[] events, Sample[] samples)
        {
            var children = samples.ToDictionary(s => s.ChildPid);
            if (events.Length is < 2 or > MaximumGeneratorEvents || events.Any(e => !children.ContainsKey(e.Pid)))
                throw Denied("Missing or out-of-scope compiler witness events.");
            foreach (var group in events.GroupBy(e => e.Pid))
            {
                var rows = group.OrderBy(e => e.Sequence).ToArray();
                if (rows.Length > 65538 || rows[0].Sequence != 0 || rows[0].Text != "start" ||
                    rows[^1].Text is not { Length: 68 } final || !final.StartsWith("end:", StringComparison.Ordinal) ||
                    !final.AsSpan(4).ToString().All(char.IsAsciiHexDigitLower) ||
                    rows.Where((row, i) => i > 0 && row.Sequence <= rows[i - 1].Sequence).Any())
                    throw Denied("Invalid per-process compiler witness sequence.");
            }
            if (children.Keys.Except(events.Select(e => e.Pid)).Any()) throw Denied("Compiler witness event coverage incomplete.");
        }
        public void Match(int pid, ulong key, int parent, ulong parentKey, string image, string probePath, string commandPin,
            DateTimeOffset seen, DateTimeOffset observationStart, DateTimeOffset observationEnd)
        {
            if (!stopped || !tree.TryGetValue(pid, out var child) || child.Key != key || child.Parent != parent ||
                child.CommandLineSha256 != commandPin ||
                !tree.TryGetValue(parent, out var probe) || probe.Key != parentKey ||
                child.End is not { } exit || probe.End is not { } probeExit ||
                child.Start > seen || exit < seen || probe.Start > child.Start || probeExit < exit ||
                probe.Start < observationStart || probeExit > observationEnd ||
                !images.Any(i => i.Key == parentKey && i.Time <= child.Start &&
                    string.Equals(i.Path, probePath, StringComparison.OrdinalIgnoreCase)) ||
                !images.Any(i => i.Key == key && i.Time <= seen &&
                    string.Equals(i.Path, image, StringComparison.OrdinalIgnoreCase)) ||
                !files.Any(f => f.Request.Key == key && f.Request.Operation == "Read" &&
                    f.Status == 0 && f.Information > 0))
                throw Denied("Compiler process keys, command, image or reads absent from ETW.");
        }

        public void RequireWitnessAccess(int pid, ulong parentKey, string compiler, JsonElement launch,
            CancellationToken token)
        {
            string? run = launch.GetProperty("runId").GetString();
            string temp = launch.GetProperty("childTempDirectory").GetString() ?? throw Denied("Missing HC TEMP.");
            RequireLocal(temp);
            if (run is not { Length: 32 } || !run.All(char.IsAsciiHexDigitLower) ||
                !tree.TryGetValue(pid, out var child) || child.End is not { } exit)
                throw Denied("Invalid HC scope.");
            string request = Path.Combine(temp, "hc-" + run + ".json");
            string output = request + ".unsigned.json";
            var remaining = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in new[] { "csc.dll", "csc.runtimeconfig.json", "HardwareBridge.CSharpCapture.dll",
                         "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" })
                remaining.Add(Path.Combine(Path.GetDirectoryName(compiler)!, name));
            foreach (var image in images)
                if (image.Key == child.Key) remaining.Remove(image.Path);
            bool requestRead = false, outputRead = false;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (file.Status != 0) continue;
                var io = file.Request;
                if (io.Key == child.Key && io.Operation == "Open") remaining.Remove(io.Path);
                if (io.Operation != "Read" || file.Information == 0) continue;
                if (io.Key == child.Key && string.Equals(io.Path, request, StringComparison.OrdinalIgnoreCase))
                    requestRead = true;
                if (io.Key == parentKey && io.Time >= exit && string.Equals(io.Path, output, StringComparison.OrdinalIgnoreCase))
                    outputRead = true;
            }
            if (!requestRead || !outputRead || remaining.Count != 0)
                throw Denied("Missing HC companion, request or unsigned result access.");
        }

        // Only completed reads on this child count. Do not equate opening an
        // image or reading a different input with coverage of the response.
        public void RequireInputReads(ulong key, string cwd, string originalResponse,
            IReadOnlyList<HybridCPU.Compiler.HardwareBridge.SourceSnapshot.HardwareBridgeCscFileIoExpectedInputV2> inputs,
            CancellationToken token)
        {
            var remaining = inputs.ToDictionary(i => i.Kind == "responseFile" ? originalResponse : Path.GetFullPath(i.RelativePath, cwd),
                i => i.ByteLength, StringComparer.OrdinalIgnoreCase);
            var covered = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var read in files.Where(f => f.Request.Key == key && f.Request.Operation == "Read" &&
                         f.Status == 0 && f.Information > 0 && remaining.ContainsKey(f.Request.Path))
                     .OrderBy(f => f.Request.Offset))
            {
                token.ThrowIfCancellationRequested();
                string path = read.Request.Path;
                long offset = read.Request.Offset, length = remaining[path];
                long prefix = covered.GetValueOrDefault(path);
                if (offset < 0 || offset > prefix || offset > length || read.Information > (ulong)(length - offset))
                    throw Denied("Compiler read has a gap or exceeds the leased file.");
                covered[path] = Math.Max(prefix, offset + (long)read.Information);
            }
            if (remaining.Any(p => p.Value <= 0 || covered.GetValueOrDefault(p.Key) != p.Value))
                throw Denied("Incomplete ETW read coverage for the leased compiler inputs.");
        }

        public void RequireCompilerCoverage(string compiler, HashSet<ulong> matched)
        {
            var observed = images.Where(i => string.Equals(i.Path, compiler, StringComparison.OrdinalIgnoreCase))
                .Select(i => i.Key);
            if (!matched.SetEquals(observed))
                throw Denied("Unassigned compiler image in the executor process tree.");
        }

        private string[] Loaded(ulong key, DateTimeOffset start, DateTimeOffset end)
        {
            var evaluator = tree.Values.SingleOrDefault(p => p.Key == key);
            if (!stopped || evaluator is null || evaluator.Start >= end || evaluator.End is not { } stop ||
                stop <= start || start >= end)
                throw Denied("Evaluator or evaluation interval absent from ETW.");
            return images.Where(i => i.Key == key && i.Time <= end).Select(i => i.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        }

        private IEnumerable<Completion> EvaluationEvents(ulong key, DateTimeOffset start, DateTimeOffset end)
        {
            foreach (var f in files)
            {
                if (f.Request.Key != key || f.Time < start || f.Request.Time > end) continue;
                if (f.Request.Time < start || f.Time > end || f.Result == "Other")
                    throw Denied("Unsupported evaluator result or interval crossing: " + f.Request.Operation + " " + f.Request.Path);
                yield return f;
            }
        }

        private sealed record Probe(long Sequence, DateTimeOffset TimestampUtc, ulong ProcessKey,
            string Path, string Operation, string Result, string? Sha256);

        // Timestamps and probe outcomes come only from the drained kernel session.
        // The pinned evaluation supplies content addresses, never substitute events.
        public byte[] Project(IndexInput input, JsonElement closure, object nodes, string runManifestSha256,
            Issued issued, Telemetry trace, CancellationToken token)
        {
            var key = input.EvaluatorProcessKey;
            var start = input.EvaluationStartedUtc;
            var end = input.EvaluationFinishedUtc;
            var loadedImages = Loaded(key, start, end);
            if (loadedImages.Length is < 1 or > 20000) throw Denied("Invalid evaluator image inventory.");
            static Dictionary<string, string> Inventory(JsonElement rows) =>
                rows.EnumerateArray().ToDictionary(row => row.GetProperty("path").GetString()!,
                    row => row.GetProperty("sha256").GetString()!, StringComparer.OrdinalIgnoreCase);
            var filesByPath = Inventory(closure.GetProperty("files"));
            var directories = Inventory(closure.GetProperty("directoryMembership"));
            var probes = new List<Probe>();
            foreach (var f in EvaluationEvents(key, start, end).Where(f => f.Request.Operation != "Read")
                         .Take(65537).OrderBy(f => f.Request.Time))
            {
                token.ThrowIfCancellationRequested();
                if (probes.Count == 65536) throw Denied("Evaluator probe count exceeds observer-interval/v1.");
                string path = f.Request.Path;
                string? pin = (f.Request.Operation, f.Result) switch
                {
                    ("Open", "Present") when filesByPath.TryGetValue(path, out var file) => file,
                    ("Open", "Present") when closure.TryGetProperty("evaluationEvidence", out _) &&
                        directories.TryGetValue(path, out var membership) => membership,
                    ("Enumerate", "Present") when directories.TryGetValue(path, out var directory) => directory,
                    ("Open", "Missing") when !filesByPath.ContainsKey(path) && !directories.ContainsKey(path) => null,
                    _ => throw Denied("Evaluator event cannot be bound to the approved inventory: " + path)
                };
                probes.Add(new(probes.Count, f.Request.Time, key, path, f.Request.Operation, f.Result, pin));
            }
            if (probes.Count == 0) throw Denied("No evaluator probes were observed.");
            using var output = new BoundedIndex(token);
            JsonSerializer.Serialize(output, new
            {
                schema = "hardwarebridge/observer-interval/v1", issued.Challenge.BuildRunId, issued.Challenge.NonceSha256,
                issued.Challenge.ExecutorSha256, runManifestSha256, input.EvaluationSha256,
                startedUtc = input.ObservationStartedUtc, finishedUtc = input.ObservationFinishedUtc,
                evaluatorProcessKey = key, input.EnvironmentBeforeSha256, input.EnvironmentAfterSha256,
                fileSystemTraceSha256 = trace.Files, runtimeTraceSha256 = trace.Digest, input.IsolationReceiptSha256,
                droppedEvents = 0, loadedImages, nodes, probes
            }, Wire);
            byte[] result = output.ToArray();
            Review(result, start, end);
            return result;
        }

        private sealed class BoundedIndex(CancellationToken token) : MemoryStream
        {
            private void Check(int count)
            {
                token.ThrowIfCancellationRequested();
                if (count > 16 * MiB - Position) throw Denied("Observer index exceeds 16 MiB.");
            }
            public override void Write(byte[] buffer, int offset, int count)
            {
                Check(count);
                base.Write(buffer, offset, count);
            }
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                Check(buffer.Length);
                base.Write(buffer);
            }
        }

        public void Review(byte[] index, DateTimeOffset start, DateTimeOffset end)
        {
            using var doc = JsonDocument.Parse(index, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            ulong key = root.GetProperty("evaluatorProcessKey").GetUInt64();
            var loaded = Loaded(key, start, end).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var image in root.GetProperty("loadedImages").EnumerateArray())
                if (image.GetString() is not { } path || !declared.Add(path) || !loaded.Contains(path))
                    throw Denied("Duplicate or unobserved evaluator image.");
            if (!declared.SetEquals(loaded))
                throw Denied("Evaluator index omits an observed image.");
            var observed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var readPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in EvaluationEvents(key, start, end))
            {
                if (f.Request.Operation == "Read")
                {
                    if (f.Information > 0) readPaths.Add(f.Request.Path);
                    continue;
                }
                string identity = f.Request.Time.UtcTicks + "|" + f.Request.Operation + "|" + f.Result + "|" + f.Request.Path;
                observed[identity] = observed.GetValueOrDefault(identity) + 1;
            }
            foreach (var probe in root.GetProperty("probes").EnumerateArray())
            {
                string identity = probe.GetProperty("timestampUtc").GetDateTimeOffset().UtcTicks + "|" +
                    probe.GetProperty("operation").GetString() + "|" + probe.GetProperty("result").GetString() +
                    "|" + probe.GetProperty("path").GetString();
                if (probe.GetProperty("processKey").GetUInt64() != key || observed.GetValueOrDefault(identity) == 0)
                    throw Denied("Evaluator probe lacks a matching ETW completion.");
                observed[identity]--;
                if (probe.GetProperty("operation").GetString() == "Open" &&
                    probe.GetProperty("result").GetString() == "Present" &&
                    probe.GetProperty("path").GetString() is { } path)
                    declared.Add(path);
            }
            if (observed.Values.Any(count => count != 0))
                throw Denied("Evaluator index omits an observed filesystem operation.");
            if (!readPaths.IsSubsetOf(declared))
                throw Denied("Evaluator read a file absent from the pinned probe or image inventory.");
        }

        public void Dispose()
        {
            try { if (!stopped && !pump.IsCompleted) session.Source.StopProcessing(); }
            finally { session.Dispose(); }
        }
    }
}
