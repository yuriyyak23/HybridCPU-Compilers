using System.Text;
using System.Text.Json;

// Only installed by the Local Host in the SDK compiler process.
// Keep diagnostic output private and bounded even when an analyzer writes to stdout.
internal static class StartupHook
{
    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable("CW_LOCAL_ROSLYN_EVENTS") is not { Length: > 0 } path ||
            !Path.IsPathFullyQualified(path) || Path.GetFileName(System.Reflection.Assembly.GetEntryAssembly()?.Location) != "csc.dll")
            return;
        var report = new ReportWriter(Console.Out);
        Console.SetOut(report);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => report.Finish(path);
    }

    private sealed class ReportWriter(TextWriter original) : TextWriter
    {
        private readonly StringBuilder text = new();
        private bool truncated;
        public override Encoding Encoding => original.Encoding;

        public override void Write(char value)
        {
            original.Write(value);
            lock (text)
            {
                if (text.Length < 1024 * 1024) text.Append(value);
                else truncated = true;
            }
        }

        internal void Finish(string path)
        {
            try
            {
                lock (text)
                {
                    if (truncated) return;
                    byte[] data = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        schema = "hardwarebridge/local-csc-report/v1",
                        processId = Environment.ProcessId, report = text.ToString()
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
