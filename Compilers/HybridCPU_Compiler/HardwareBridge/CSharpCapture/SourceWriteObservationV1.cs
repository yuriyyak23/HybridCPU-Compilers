using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

public sealed record SourceWriteReceiptV1(string Schema, string Owner, string RunId,
    string Root, string BaselineSha256, string BeforeSha256, string AfterSha256,
    int BeforeFiles, int AfterFiles, IReadOnlyList<string> ChangedPaths,
    string Observation, string Limitation)
{
    /// <summary>Exact transport for the interval statement's sourceObservationSha256.</summary>
    public byte[] ToEvidenceJson() => JsonSerializer.SerializeToUtf8Bytes(this, Wire);
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

/// <summary>Observes bounded source-tree content at two boundaries. The caller supplies
/// the independently approved baseline digest and owns the run identity.</summary>
public static class SourceWriteObservationV1
{
    private const int MaxEntries = 100_000;
    private const long MaxBytes = 2L * 1024 * 1024 * 1024;
    private sealed record Entry(string Path, long Length, string Sha256);
    public sealed class Before
    {
        internal readonly string Owner, Run, Root, Digest;
        internal int Completed;
        internal readonly SortedDictionary<string, (long Length, string Hash)> Entries;
        internal Before(string owner, string run, string root, string digest,
            SortedDictionary<string, (long Length, string Hash)> entries)
        { Owner = owner; Run = run; Root = root; Digest = digest; Entries = entries; }
        public string Sha256 => Digest;
    }

    /// <summary>Measure a baseline for independent approval. Approval must precede Begin.</summary>
    public static string MeasureBaseline(string root, CancellationToken token = default) =>
        Digest(Scan(root, token));

    public static Before Begin(string owner, string runId, string root, string approvedBaselineSha256,
        CancellationToken token = default)
    {
        ValidateIdentity(owner); ValidateIdentity(runId);
        if (!Path.IsPathFullyQualified(root)) throw new InvalidDataException("Absolute source root required.");
        root = Path.GetFullPath(root);
        var entries = Scan(root, token);
        string digest = Digest(entries);
        if (approvedBaselineSha256 is not { Length: 64 } ||
            !approvedBaselineSha256.All(Uri.IsHexDigit) ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(digest), Convert.FromHexString(approvedBaselineSha256)))
            throw new InvalidDataException("Source baseline differs from independently approved digest.");
        return new Before(owner, runId, root, digest, entries);
    }

    public static SourceWriteReceiptV1 Complete(Before before, string owner, string runId,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(before);
        if (before.Owner != owner || before.Run != runId)
            throw new InvalidDataException("Source observation owner or run mismatch.");
        if (Interlocked.Exchange(ref before.Completed, 1) != 0)
            throw new InvalidOperationException("Source observation already closed or interrupted.");
        var after = Scan(before.Root, token);
        var changes = before.Entries.Keys.Union(after.Keys, StringComparer.Ordinal)
            .Where(key => !before.Entries.TryGetValue(key, out var a) ||
                !after.TryGetValue(key, out var b) || a != b)
            .Order(StringComparer.Ordinal).ToArray();
        return new("hardwarebridge/source-write-observation/v1", owner, runId, before.Root,
            before.Digest, before.Digest, Digest(after), before.Entries.Count, after.Count,
            Array.AsReadOnly(changes), changes.Length == 0 ? "NoDifferenceObserved" : "DifferenceObserved",
            "Boundary content observations cannot exclude transient writes or establish write prevention.");
    }

    /// <summary>Bracket a host-owned operation, including failure and cancellation.
    /// The sink must persist the receipt outside the source tree. A missing receipt is a refusal.</summary>
    public static T Observe<T>(string owner, string runId, string root, string approvedBaselineSha256,
        Func<CancellationToken, T> operation, Action<SourceWriteReceiptV1> persist, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(persist);
        var before = Begin(owner, runId, root, approvedBaselineSha256, token);
        T result;
        void CloseObservation()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var receipt = Complete(before, owner, runId, deadline.Token);
            persist(receipt);
            if (receipt.Observation != "NoDifferenceObserved")
                throw new InvalidDataException("Source content changed during run " + runId);
        }
        try
        {
            token.ThrowIfCancellationRequested();
            result = operation(token);
        }
        catch (Exception failure)
        {
            try { CloseObservation(); }
            catch (Exception closeError)
            {
                throw new AggregateException("Operation and source verification both failed.", failure, closeError);
            }
            throw;
        }
        CloseObservation();
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static void ValidateIdentity(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Any(char.IsControl))
            throw new InvalidDataException("Source observation identity is invalid.");
    }

    private static string Digest(SortedDictionary<string, (long Length, string Hash)> entries) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            entries.Select(pair => new Entry(pair.Key, pair.Value.Length, pair.Value.Hash)).ToArray())));

    private static SortedDictionary<string, (long Length, string Hash)> Scan(string root, CancellationToken token)
    {
        // Windows handle metadata establishes link count and rejects reparse points
        // on the opened file. Other platforms require a qualified equivalent.
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Source observation requires Windows file identity checks.");
        if (!Path.IsPathFullyQualified(root)) throw new InvalidDataException("Absolute source root required.");
        root = Path.GetFullPath(root);
        for (DirectoryInfo? parent = new(root); parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Reparse source directory refused: " + parent.FullName);
        var entries = new SortedDictionary<string, (long, string)>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(root);
        int count = 0;
        long pathChars = 0;
        byte[] buffer = new byte[65536];
        long total = 0;
        while (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (++count > MaxEntries) throw new IOException("Source observation entry bound exceeded.");
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse source entry refused: " + path);
                if ((attributes & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                var finalPath = new System.Text.StringBuilder(32768);
                uint finalLength = GetFinalPathNameByHandleW(stream.SafeFileHandle, finalPath, (uint)finalPath.Capacity, 0);
                if (finalLength == 0 || finalLength >= finalPath.Capacity ||
                    !string.Equals(finalPath.ToString(), @"\\?\" + Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Redirected or unresolved source file refused: " + path);
                if (info.Links != 1 || (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked source file refused: " + path);
                long length = stream.Length;
                if (length > MaxBytes - total) throw new IOException("Source observation byte bound exceeded.");
                total += length;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                if ((pathChars += path.Length) > 8 * 1024 * 1024) throw new IOException("Source path budget exceeded.");
                int read;
                while ((read = stream.Read(buffer)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                }
                if (stream.Position != length) throw new IOException("Source length changed: " + path);
                entries.Add(Path.GetRelativePath(root, path).Replace('\\', '/'),
                    (length, Convert.ToHexStringLower(hash.GetHashAndReset())));
            }
        }
        return entries;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle,
        System.Text.StringBuilder path, uint capacity, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
}