using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace HardwareBridge.CscLaunchProbe;

internal sealed partial class ScopedExecutionHost
{
    // One consumer thread owns all event state until Stop drains the stream.
    private sealed class KernelEvents : IDisposable
    {
        private sealed record Lifetime(int Pid, int Parent, ulong Key, DateTimeOffset Start)
        {
            public DateTimeOffset? End { get; set; }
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
        private readonly HashSet<ulong> keys = new();
        private readonly List<Image> images = new();
        private readonly List<Completion> files = new();
        private readonly Dictionary<ulong, Io> pending = new();
        private readonly Dictionary<(ulong, ulong), string> names = new();
        private readonly TraceEventSession session;
        private readonly Task<bool> pump;
        private readonly int launcher;
        private long bytes;
        private bool stopped;
        private static DateTimeOffset Utc(TraceEvent e) => new(e.TimeStamp.ToUniversalTime());

        public KernelEvents(int launcher)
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
                        tree.TryGetValue(e.ParentID, out var parent) && parent.End != null)
                        throw Denied("Ambiguous ETW process tree.");
                    tree.Add(e.ProcessID, new(e.ProcessID, e.ParentID, e.UniqueProcessKey, Utc(e)));
                };
                k.ProcessStop += e =>
                {
                    if (!tree.TryGetValue(e.ProcessID, out var p)) return;
                    if (p.End != null || p.Key != e.UniqueProcessKey || Utc(e) < p.Start)
                        throw Denied("Inconsistent ETW process stop.");
                    p.End = Utc(e);
                };
                k.ImageLoad += e =>
                {
                    if (!tree.TryGetValue(e.ProcessID, out var p)) return;
                    Charge(e.FileName);
                    images.Add(new(p.Key, Utc(e), e.FileName));
                };
                k.FileIOCreate += e => Begin(e, e.IrpPtr, e.FileObject, "Open", e.FileName);
                k.FileIORead += e => Begin(e, e.IrpPtr, e.FileObject, "Read", e.FileName, e.Offset, e.IoSize);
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
            catch { session.Dispose(); throw; }
        }

        private void Charge(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > 32767 || path.Any(char.IsControl) ||
                (bytes += 384L + path.Length * 6L) > 160L * MiB)
                throw Denied("Missing ETW path or trace budget exceeded.");
        }

        private void Begin(TraceEvent e, ulong irp, ulong obj, string op, string path, long offset = 0, long size = 0)
        {
            if (!tree.TryGetValue(e.ProcessID, out var p)) return;
            if (op != "Open" && string.IsNullOrEmpty(path)) path = names.GetValueOrDefault((p.Key, obj), "");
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

        public (byte[] Runtime, byte[] Files) Finish(object header, Sample[] samples)
        {
            Check();
            Counters(1);
            if (!pump.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult() ||
                session.Source.EventsLost != 0 || pending.Count != 0 || tree.Count == 0 ||
                tree.Values.Any(p => p.End == null) || images.Count == 0 ||
                !files.Any(f => f.Request.Operation == "Read" && f.Status == 0 && f.Information > 0))
                throw Denied("Incomplete ETW evidence.");
            stopped = true;
            var runtime = JsonSerializer.SerializeToUtf8Bytes(new { schema = "hardwarebridge/windows-etw-runtime/v1",
                header, droppedEvents = 0, processes = tree.Values, images, samples }, Wire);
            var io = JsonSerializer.SerializeToUtf8Bytes(new { schema = "hardwarebridge/windows-etw-files/v1",
                header, droppedEvents = 0, files }, Wire);
            if (runtime.Length > 64 * MiB || io.Length > 256 * MiB) throw Denied("ETW role budget exceeded.");
            return (runtime, io);
        }

        public void Match(int pid, ulong key, int parent, ulong parentKey, string image, DateTimeOffset seen)
        {
            if (!tree.TryGetValue(pid, out var child) || child.Key != key || child.Parent != parent ||
                !tree.TryGetValue(parent, out var probe) || probe.Key != parentKey ||
                child.Start > seen || child.End < seen || probe.Start > child.Start || probe.End < seen ||
                !images.Any(i => i.Key == key && string.Equals(i.Path, image, StringComparison.OrdinalIgnoreCase)) ||
                !files.Any(f => f.Request.Key == key && f.Request.Operation == "Read" &&
                    f.Status == 0 && f.Information > 0))
                throw Denied("Compiler process keys, image or reads absent from ETW.");
        }

        public void Review(byte[] index, DateTimeOffset start, DateTimeOffset end)
        {
            using var doc = JsonDocument.Parse(index, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            ulong key = root.GetProperty("evaluatorProcessKey").GetUInt64();
            if (!keys.Contains(key)) throw Denied("Evaluator absent from ETW.");
            var loaded = images.Where(i => i.Key == key).Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var image in root.GetProperty("loadedImages").EnumerateArray())
                if (!loaded.Contains(image.GetString()!)) throw Denied("Unobserved evaluator image.");
            var observed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                if (f.Request.Key != key || f.Request.Time < start || f.Time > end || f.Result == "Other" ||
                    f.Request.Operation == "Read") continue;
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
            }
        }

        public void Dispose()
        {
            try { if (!stopped && !pump.IsCompleted) session.Source.StopProcessing(); }
            finally { session.Dispose(); }
        }
    }
}
