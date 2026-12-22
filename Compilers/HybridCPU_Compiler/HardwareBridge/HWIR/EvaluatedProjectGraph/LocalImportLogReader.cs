using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

internal static class LocalImportLogReader
{
    private sealed record Import(int Order, int NodeId, int ProjectContextId,
        string ImportingProject, string ImportedProject, bool Ignored);

    internal static void Project(string path, string expectedSha256, string output)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(output) ||
            expectedSha256.Length != 64 || !expectedSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Expected absolute paths and an independent binlog digest.");
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is < 1 or > 64L * 1024 * 1024)
            throw new InvalidDataException("Binlog exceeds its byte budget.");
        byte[] raw = new byte[(int)source.Length];
        source.ReadExactly(raw);
        if (source.ReadByte() != -1 || Convert.ToHexStringLower(SHA256.HashData(raw)) != expectedSha256)
            throw new InvalidDataException("Binlog digest mismatch.");
        using var compressed = new MemoryStream(raw, writable: false);
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var expanded = new MemoryStream();
        byte[] buffer = new byte[65536];
        int count;
        while ((count = gzip.Read(buffer)) != 0)
        {
            if (expanded.Length + count > 128L * 1024 * 1024)
                throw new InvalidDataException("Expanded binlog exceeds its byte budget.");
            expanded.Write(buffer, 0, count);
        }
        expanded.Position = 0;
        using var reader = new BinaryReader(expanded);
        var replay = new BinaryLogReplayEventSource();
        List<Import> imports = [];
        int seen = 0;
        bool finished = false;
        replay.RecoverableReadError += _ => throw new InvalidDataException("Binlog replay encountered an unreadable event.");
        replay.AnyEventRaised += (_, entry) =>
        {
            if (++seen > 200_000) throw new InvalidDataException("Binlog event budget exceeded.");
            if (entry is BuildFinishedEventArgs) finished = true;
            if (entry is not ProjectImportedEventArgs row) return;
            if (imports.Count >= 8192 || row.ProjectFile is not { Length: > 0 and <= 4096 } importing ||
                row.ImportedProjectFile is not { Length: <= 4096 } imported)
                throw new InvalidDataException("Unsupported or excessive import event.");
            imports.Add(new(imports.Count, row.BuildEventContext?.NodeId ?? -1,
                row.BuildEventContext?.ProjectContextId ?? -1, importing, imported, row.ImportIgnored));
        };
        replay.Replay(reader, CancellationToken.None);
        if (!finished || imports.Count == 0 || expanded.Position != expanded.Length)
            throw new InvalidDataException("Incomplete binlog replay.");

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "hardwarebridge/local-import-observation/v1",
            rawBinlogSha256 = expectedSha256,
            rawBytes = raw.Length,
            closure = "Incomplete",
            imports
        }, JsonSerializerOptions.Web);
        if (bytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("Import projection exceeds its byte budget.");
        using var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        destination.Write(bytes);
    }
}
