using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Collections;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

internal static class LocalImportLogReader
{
    private sealed record Import(int Order, int NodeId, int ProjectContextId,
        string ImportingProject, string ImportedProject, bool Ignored);
    private sealed record EmbeddedImport(string ArchivePath, long Bytes, string Sha256);
    private sealed record CscInputs(string Project, string[] Analyzers);
    private sealed record Evaluation(string Project, string Name, string Value);
    private sealed record LoadedAssembly(string Path, Guid Mvid, string Context);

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
        using var events = BinaryLogReplayEventSource.OpenBuildEventsReader(reader, closeInput: false);
        var replay = new BinaryLogReplayEventSource();
        List<Import> imports = [];
        Dictionary<string, EmbeddedImport> embedded = new(StringComparer.OrdinalIgnoreCase);
        long totalEmbeddedBytes = 0;
        events.ArchiveFileEncountered += archive =>
        {
            if (archive.ArchiveData is not ArchiveStream file ||
                file.FullPath is not { Length: > 0 and <= 4096 } || file.FullPath.Any(char.IsControl) ||
                embedded.Count >= 8192)
                throw new InvalidDataException("Invalid or excessive embedded import archive.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long bytes = 0;
            int read;
            while ((read = file.ContentReader.BaseStream.Read(buffer)) != 0)
            {
                if ((bytes += read) > 16L * 1024 * 1024 || (totalEmbeddedBytes += read) > 128L * 1024 * 1024)
                    throw new InvalidDataException("Embedded import bytes exceed the read budget.");
                hash.AppendData(buffer.AsSpan(0, read));
            }
            if (!embedded.TryAdd(file.FullPath.Replace('\\', '/'),
                    new EmbeddedImport(file.FullPath, bytes, Convert.ToHexStringLower(hash.GetHashAndReset()))))
                throw new InvalidDataException("Duplicate embedded import archive path.");
        };
        int seen = 0;
        bool finished = false;
        var cscTasks = new Dictionary<(int Node, int Project, int Target, int Task), string>();
        List<CscInputs> cscInputs = [];
        List<Evaluation> evaluationProperties = [];
        List<LoadedAssembly> loadedAssemblies = [];
        HashSet<string> allowedProperties = ["ProjectAssetsFile", "NuGetLockFilePath", "RestorePackagesWithLockFile",
            "MSBuildSDKsPath", "NETCoreSdkVersion", "MSBuildToolsPath", "TargetFramework", "Configuration", "RuntimeIdentifier"];
        replay.RecoverableReadError += _ => throw new InvalidDataException("Binlog replay encountered an unreadable event.");
        replay.AnyEventRaised += (_, entry) =>
        {
            if (++seen > 200_000) throw new InvalidDataException("Binlog event budget exceeded.");
            if (entry is BuildFinishedEventArgs) finished = true;
            if (entry is AssemblyLoadBuildEventArgs loaded && loaded.AssemblyPath is { Length: > 0 and <= 4096 } image)
            {
                if (loadedAssemblies.Count >= 4096 || image.Any(char.IsControl))
                    throw new InvalidDataException("Excessive assembly-load observation.");
                loadedAssemblies.Add(new(image, loaded.MVID, loaded.LoadingContext.ToString()));
            }
            if (entry is ProjectEvaluationFinishedEventArgs { Properties: { } properties, ProjectFile: { } evaluationProject })
            {
                foreach (var item in properties)
                {
                    if (item is not DictionaryEntry { Key: string name, Value: string value } ||
                        !allowedProperties.Contains(name)) continue;
                    if (evaluationProperties.Count >= 4096 || value.Length > 4096 || value.Any(char.IsControl) ||
                        evaluationProject.Length > 4096 || evaluationProject.Any(char.IsControl))
                        throw new InvalidDataException("Excessive evaluation observation.");
                    evaluationProperties.Add(new(evaluationProject, name, value));
                }
            }
            if (entry.BuildEventContext is { } context)
            {
                var key = (context.NodeId, context.ProjectContextId, context.TargetId, context.TaskId);
                if (entry is TaskStartedEventArgs { TaskName: "Csc", ProjectFile: { Length: > 0 and <= 4096 } project })
                {
                    if (cscTasks.Count >= 128 || !cscTasks.TryAdd(key, project))
                        throw new InvalidDataException("Duplicate or excessive Csc tasks.");
                }
                if (entry is TaskParameterEventArgs { Kind: TaskParameterMessageKind.TaskInput } parameter &&
                    (parameter.ParameterName ?? parameter.ItemType) == "Analyzers" &&
                    cscTasks.TryGetValue(key, out string? owner))
                {
                    if (cscInputs.Count >= 128 || parameter.Items is null || parameter.Items.Count > 512)
                        throw new InvalidDataException("Excessive final Csc analyzer items.");
                    var analyzers = new List<string>(parameter.Items.Count);
                    foreach (var item in parameter.Items)
                    {
                        if (item is not ITaskItem { ItemSpec: { Length: > 0 and <= 4096 } spec } ||
                            spec.Any(char.IsControl))
                            throw new InvalidDataException("Invalid final Csc analyzer item.");
                        analyzers.Add(spec);
                    }
                    cscInputs.Add(new(owner, analyzers.ToArray()));
                }
            }
            if (entry is not ProjectImportedEventArgs row) return;
            if (imports.Count >= 8192 || row.ProjectFile is not { Length: > 0 and <= 4096 } importing ||
                row.ImportedProjectFile is { Length: > 4096 })
                throw new InvalidDataException($"Unsupported import event owner={row.ProjectFile?.Length} target={row.ImportedProjectFile?.Length} ignored={row.ImportIgnored}.");
            imports.Add(new(imports.Count, row.BuildEventContext?.NodeId ?? -1,
                row.BuildEventContext?.ProjectContextId ?? -1, importing, row.ImportedProjectFile ?? string.Empty, row.ImportIgnored));
        };
        replay.Replay(events, CancellationToken.None);
        if (!finished || imports.Count == 0 || expanded.Position != expanded.Length)
            throw new InvalidDataException("Incomplete binlog replay.");

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "hardwarebridge/local-import-observation/v1",
            rawBinlogSha256 = expectedSha256,
            rawBytes = raw.Length,
            closure = "Incomplete",
            imports,
            embeddedImports = embedded.Values,
            cscInputs,
            evaluationProperties,
            loadedAssemblies
        }, JsonSerializerOptions.Web);
        if (bytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("Import projection exceeds its byte budget.");
        using var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        destination.Write(bytes);
    }
}
