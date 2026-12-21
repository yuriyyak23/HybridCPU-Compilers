using Microsoft.Build.FileSystem;

// Scope: existence queries routed through the project's evaluation context.
// The independent observer still covers resolver processes and native I/O.
internal sealed class EvaluationFileSystem : MSBuildFileSystemBase
{
    private readonly HashSet<string> missing = new(StringComparer.Ordinal);

    public override bool FileExists(string path) => Observe(path, base.FileExists(path), FileAttributes.Normal);
    public override bool DirectoryExists(string path) => Observe(path, base.DirectoryExists(path), FileAttributes.Directory);
    public override bool FileOrDirectoryExists(string path) => Observe(path, base.FileOrDirectoryExists(path), null);

    private bool Observe(string path, bool found, FileAttributes? query)
    {
        if (found || string.IsNullOrEmpty(path)) return found;
        // A file-only query against a directory (and vice versa) is not evidence
        // that the path is absent. Access errors must not become negative pins.
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.Length > 4096 || full.Any(char.IsControl))
            throw new InvalidDataException("Invalid evaluation probe path.");
        FileAttributes? attributes = Attributes(full);
        if (attributes.HasValue)
        {
            bool directory = (attributes.Value & FileAttributes.Directory) != 0;
            if (query is null || directory == (query == FileAttributes.Directory))
                throw new InvalidDataException("Unstable evaluation existence result: " + full);
            return false;
        }
        lock (missing)
        {
            if (missing.Add(full) && missing.Count > 65_536)
                throw new InvalidDataException("Evaluation negative probe budget exceeded.");
        }
        return false;
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal string[] Snapshot(IEnumerable<string> otherMissing, int resolutionCount)
    {
        lock (missing)
        {
            missing.UnionWith(otherMissing);
            if (missing.Count + resolutionCount > 65_536)
                throw new InvalidDataException("Evaluation evidence exceeds the combined row budget.");
            Verify();
            return missing.Order(StringComparer.Ordinal).ToArray();
        }
    }

    internal void Verify()
    {
        lock (missing)
            foreach (string path in missing)
                if (path.Length > 4096 || Attributes(path).HasValue)
                    throw new InvalidDataException("Evaluation negative probe changed: " + path);
    }
}
