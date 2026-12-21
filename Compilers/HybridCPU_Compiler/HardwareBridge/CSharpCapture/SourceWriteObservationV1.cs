using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text.Json;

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
        SortedDictionary<string, (long Length, string Hash)> entries = Scan(root, token);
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
        SortedDictionary<string, (long Length, string Hash)> after = Scan(before.Root, token);
        var changes = before.Entries.Keys.Union(after.Keys, StringComparer.Ordinal)
            .Where(key => !before.Entries.TryGetValue(key, out (long Length, string Hash) a) ||
                !after.TryGetValue(key, out (long Length, string Hash) b) || a != b)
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
        Before before = Begin(owner, runId, root, approvedBaselineSha256, token);
        T result;
        void CloseObservation()
        {
            using CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            SourceWriteReceiptV1 receipt = Complete(before, owner, runId, deadline.Token);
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

    private static string Digest(SortedDictionary<string, (long Length, string Hash)> entries)
    {
        // Preserve the v1 JSON array and ordinal order without retaining a
        // second inventory and the full escaped UTF-8 document in memory.
        using SHA256 sha = SHA256.Create();
        using CryptoStream sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        JsonSerializer.Serialize(sink, entries.Select(pair =>
            new Entry(pair.Key, pair.Value.Length, pair.Value.Hash)));
        sink.FlushFinalBlock();
        return Convert.ToHexStringLower(sha.Hash!);
    }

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
        using SafeFileHandle rootLease = GeneratedOutputCapture.PinDirectoryIdentity(root);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        SortedDictionary<string, (long, string)> entries = new SortedDictionary<string, (long, string)>(StringComparer.Ordinal);
        Stack<string> pending = new Stack<string>();
        pending.Push(root);
        int count = 0;
        long pathChars = 0;
        byte[] buffer = new byte[65536];
        long total = 0;
        while (pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            // A directory can be replaced after it was discovered. Refuse redirected
            // ancestors again before enumeration; opened files are independently pinned.
            for (DirectoryInfo? ancestor = new(directory); ancestor != null; ancestor = ancestor.Parent)
                if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse source directory refused: " + ancestor.FullName);
            using SafeFileHandle? directoryLease = directory == root ? null : GeneratedOutputCapture.PinDirectoryIdentity(directory);
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (++count > MaxEntries) throw new IOException("Source observation entry bound exceeded.");
                if ((pathChars += path.Length) > 8 * 1024 * 1024) throw new IOException("Source path budget exceeded.");
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse source entry refused: " + path);
                if ((attributes & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                using FileStream stream = GeneratedOutputCapture.OpenPinnedRead(path);
                long length = stream.Length;
                if (length > MaxBytes - total) throw new IOException("Source observation byte bound exceeded.");
                total += length;
                for (long remaining = length; remaining > 0;)
                {
                    token.ThrowIfCancellationRequested();
                    int countToRead = (int)Math.Min(remaining, buffer.Length);
                    stream.ReadExactly(buffer, 0, countToRead);
                    hash.AppendData(buffer, 0, countToRead);
                    remaining -= countToRead;
                }
                if (stream.ReadByte() != -1) throw new IOException("Source length changed: " + path);
                entries.Add(Path.GetRelativePath(root, path).Replace('\\', '/'),
                    (length, Convert.ToHexStringLower(hash.GetHashAndReset())));
            }
            GeneratedOutputCapture.VerifyRoot(directory, directoryLease ?? rootLease);
        }
        GeneratedOutputCapture.VerifyRoot(root, rootLease);
        return entries;
    }

}
