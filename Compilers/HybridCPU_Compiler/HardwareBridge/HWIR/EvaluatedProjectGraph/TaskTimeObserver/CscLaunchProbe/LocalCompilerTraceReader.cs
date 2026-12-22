using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;

namespace HardwareBridge.CscLaunchProbe;

internal static class LocalCompilerTraceReader
{
    internal static int Project(string path, string sha, int pid, string output)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(output))
                throw new InvalidDataException("Expected absolute compiler trace paths.");
            using var raw = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (raw.Length is < 1 or > 16 * 1024 * 1024 ||
                Convert.ToHexStringLower(SHA256.HashData(raw)) != sha)
                throw new InvalidDataException("Invalid compiler trace pin.");
            raw.Position = 0;
            using var source = new EventPipeEventSource(raw);
            List<object> loads = [];
            List<object> generatorEvents = [];
            int events = 0;

            source.Clr.AssemblyLoaderStop += row =>
            {
                CheckPid(row);
                if (loads.Count >= 8192) throw new InvalidDataException("Assembly load budget exceeded.");
                loads.Add(new
                {
                    assembly = Bounded(row.AssemblyName), resultAssembly = Bounded(row.ResultAssemblyName),
                    path = Bounded(row.ResultAssemblyPath), context = Bounded(row.AssemblyLoadContext),
                    requestingAssembly = Bounded(row.RequestingAssembly), success = row.Success, cached = row.Cached
                });
            };
            source.Dynamic.All += row =>
            {
                if (++events > 250_000) throw new InvalidDataException("Compiler trace event budget exceeded.");
                if (row.ProviderName == "Microsoft-CodeAnalysis-General" && (int)row.ID is >= 1 and <= 5)
                {
                    CheckPid(row);
                    if (generatorEvents.Count >= 8192) throw new InvalidDataException("Generator event budget exceeded.");
                    generatorEvents.Add(new { kind = (int)row.ID switch
                        {
                            1 => "DriverStart", 2 => "DriverStop", 3 => "GeneratorStart",
                            4 => "GeneratorStop", _ => "GeneratorException"
                        },
                        threadId = row.ThreadID, activityId = row.ActivityID,
                        generatorName = Value(row, "generatorName"), assemblyPath = Value(row, "assemblyPath"),
                        runId = Value(row, "id") });
                }
            };
            source.Process();
            byte[] result = JsonSerializer.SerializeToUtf8Bytes(new { schema = "hardwarebridge/local-csc-trace/v1",
                processId = pid, rawSha256 = sha, eventsLost = source.EventsLost, events, loads, generatorEvents });
            if (result.Length > 8 * 1024 * 1024) throw new InvalidDataException("Compiler trace projection exceeds its byte budget.");
            using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(result);
            return 0;

            void CheckPid(TraceEvent row)
            {
                if (row.ProcessID != pid) throw new InvalidDataException("Compiler trace contains a different process.");
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException or InvalidOperationException)
        {
            Console.Error.WriteLine("REFUSED: invalid Local compiler trace. " + ex.Message);
            return 2;
        }
    }

    private static string? Value(TraceEvent row, string name)
    {
        int index = Array.IndexOf(row.PayloadNames, name);
        if (index < 0) return null;
        return Bounded(row.PayloadValue(index)?.ToString());
    }

    private static string? Bounded(string? value)
    {
        if (value is not null && (value.Length > 4096 || value.Any(char.IsControl)))
            throw new InvalidDataException("Invalid compiler trace field.");
        return value;
    }
}
