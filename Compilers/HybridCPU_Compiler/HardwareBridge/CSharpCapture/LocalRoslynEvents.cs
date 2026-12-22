using System.Diagnostics.Tracing;
using System.Text.Json;

// .NET startup hook for the explicitly selected Local SDK compiler only.
internal static class StartupHook
{
    private static Listener? listener;

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable("CW_LOCAL_ROSLYN_EVENTS") is not { Length: > 0 } path ||
            !Path.IsPathFullyQualified(path) || Path.GetFileName(System.Reflection.Assembly.GetEntryAssembly()?.Location) != "csc.dll")
            return;
        listener = new Listener();
        var report = new StreamWriter(new FileStream(path + ".report", FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            { AutoFlush = true };
        Console.SetOut(report);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => listener.Finish(path);
    }

    private sealed class Listener : EventListener
    {
        private readonly List<object> events = [];
        private int dropped;
        private int sourceCount;
        private string? sourceName;
        private string? constructionError;
        private bool previouslyEnabled;
        private bool subscribed;
        private bool providerError;

        protected override void OnEventSourceCreated(EventSource source)
        {
            sourceCount++;
            if (source.GetType().FullName == "Microsoft.CodeAnalysis.CodeAnalysisEventSource")
            {
                sourceName = source.Name;
                constructionError = source.ConstructionException?.GetType().Name;
            }
            if (source.Name != "Microsoft-CodeAnalysis-General" ||
                source.GetType().FullName != "Microsoft.CodeAnalysis.CodeAnalysisEventSource" ||
                source.GetType().Assembly.GetName().Name != "Microsoft.CodeAnalysis") return;
            previouslyEnabled = source.IsEnabled(EventLevel.Informational, (EventKeywords)1);
            EnableEvents(source, EventLevel.Informational, (EventKeywords)1);
            subscribed = source.IsEnabled(EventLevel.Informational, (EventKeywords)1);
        }

        protected override void OnEventWritten(EventWrittenEventArgs row)
        {
            if (row.EventSource.Name != "Microsoft-CodeAnalysis-General") return;
            if (row.EventId == 0) { providerError = true; return; }
            if (row.EventId is < 1 or > 5) return;
            lock (events)
            {
                if (events.Count >= 4096) { dropped++; return; }
                string? Text(int index) => row.Payload is { } values && values.Count > index &&
                    values[index] is string { Length: <= 4096 } value && !value.Any(char.IsControl) ? value : null;
                events.Add(new
                {
                    kind = row.EventId switch
                    {
                        1 => "DriverStart", 2 => "DriverStop", 3 => "GeneratorStart",
                        4 => "GeneratorStop", _ => "GeneratorException"
                    },
                    generatorName = row.EventId >= 3 ? Text(0) : null,
                    assemblyPath = row.EventId is 3 or 4 ? Text(1) : null,
                    runId = row.EventId < 5 ? Text(row.EventId - 1) : null
                });
            }
        }

        internal void Finish(string path)
        {
            try
            {
                lock (events)
                {
                    var log = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Microsoft.CodeAnalysis")
                        ?.GetType("Microsoft.CodeAnalysis.CodeAnalysisEventSource")
                        ?.GetField("Log", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                        ?.GetValue(null) as EventSource;
                    byte[] data = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        schema = "hardwarebridge/roslyn-events/v1", processId = Environment.ProcessId,
                        sourceCount, sourceName, constructionError, logError = log?.ConstructionException?.ToString(),
                        enabled = log?.IsEnabled(), supported = AppContext.TryGetSwitch("System.Diagnostics.Tracing.EventSource.IsSupported", out var on) ? on.ToString() : "default",
                        registered = EventSource.GetSources().Where(x => x.GetType().Assembly.GetName().Name == "Microsoft.CodeAnalysis")
                            .Select(x => new { x.Name, error = x.ConstructionException?.GetType().Name }).ToArray(),
                        previouslyEnabled, subscribed, providerError, dropped, events
                    });
                    if (data.Length > 4 * 1024 * 1024) return;
                    using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(data);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
