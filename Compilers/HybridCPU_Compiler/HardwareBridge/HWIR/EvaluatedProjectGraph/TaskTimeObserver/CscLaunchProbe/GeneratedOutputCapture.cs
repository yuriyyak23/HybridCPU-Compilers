using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;

internal static class GeneratedOutputCapture
{
    internal const int MaxFiles = 4096;
    private const int MaxEntries = 8192;
    internal const long MaxFileBytes = 16 * 1024 * 1024;
    internal const long MaxTotalBytes = 64 * 1024 * 1024;
    private const int MaxDepth = 64;

    internal sealed record FilePin(string Path, long Bytes, string Sha256, string CapturedPath);
    internal sealed record Published(string ReceiptPath, string CaptureDirectory, FilePin[] Files, string RootPath, string ReceiptSha256);
    private sealed record SourcePin(string RelativePath, long Bytes, long LastWriteTicks, string Sha256);

    internal static Published Capture(string rootPath, string publicationDirectory, int probePid,
        int childPid, int childExitCode, string executablePath, string executableSha256,
        string[] arguments, string? responseSha256) => Capture(rootPath, publicationDirectory, probePid,
        childPid, childExitCode, executablePath, executableSha256, arguments, responseSha256, null);

    // The production host supplies its live directory lease for identity checks.
    internal static Published Capture(string rootPath, string publicationDirectory, int probePid,
        int childPid, int childExitCode, string executablePath, string executableSha256,
        string[] arguments, string? responseSha256, Action? afterInitialInventory,
        Microsoft.Win32.SafeHandles.SafeFileHandle? rootLease = null, CancellationToken cancellationToken = default,
        List<FileStream>? publishedLeases = null)
    {
        if (childExitCode != 0) throw new InvalidDataException("Cannot capture outputs of a failed Csc invocation.");
        string root = Path.GetFullPath(rootPath);
        string publish = Path.GetFullPath(publicationDirectory);
        ValidatePathText(rootPath);
        ValidateNoReparseComponents(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Generated output root is missing.");
        ValidateNoReparseComponents(publish);
        if (IsWithin(root, publish) || IsWithin(publish, root))
            throw new InvalidDataException("Generated output root and capture directory must be disjoint.");
        Directory.CreateDirectory(publish);
        ValidateNoReparseComponents(publish);

        if (rootLease is not null) VerifyRoot(root, rootLease);
        List<SourcePin> sourcePins = Inventory(root, cancellationToken);
        afterInitialInventory?.Invoke();
        string token = $"generated-output-{probePid}-{childPid}-{Guid.NewGuid():N}";
        string tempCapture = Path.Combine(publish, "." + token + ".tmp");
        string finalCapture = Path.Combine(publish, token);
        string tempReceipt = Path.Combine(publish, "." + token + ".receipt.tmp");
        string receipt = Path.Combine(publish, token + ".receipt.json");
        bool createdReceipt = false, movedCapture = false;
        if (OperatingSystem.IsWindows())
        {
            if (!CreateLeaf(tempCapture, IntPtr.Zero))
                throw new IOException("Cannot reserve a private generated output staging directory.");
        }
        else Directory.CreateDirectory(tempCapture);
        try
        {
            List<FilePin> files = new List<FilePin>(sourcePins.Count);
            long total = 0;
            foreach (SourcePin pin in sourcePins)
            {
                cancellationToken.ThrowIfCancellationRequested();
                total = checked(total + pin.Bytes);
                if (total > MaxTotalBytes) throw new InvalidDataException("Generated output exceeds total byte budget.");
                string source = Path.Combine(root, pin.RelativePath);
                string destination = Path.Combine(tempCapture, pin.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                ValidateNoReparseComponents(destination);
                using SafeFileHandle? destinationDirectory = OperatingSystem.IsWindows()
                    ? PinDirectoryIdentity(Path.GetDirectoryName(destination)!) : null;
                ValidateNoReparseComponents(source);
                using FileStream input = OpenPinnedRead(source);
                if (input.Length != pin.Bytes) throw new IOException("Generated output changed after initial inventory.");
                using FileStream output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.WriteThrough);
                using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[65536];
                int read;
                long copied = 0;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    copied = checked(copied + read);
                    if (copied > pin.Bytes)
                        throw new InvalidDataException("Generated output exceeds byte budget while copying.");
                    output.Write(buffer, 0, read);
                    sha.AppendData(buffer, 0, read);
                }
                output.Flush(flushToDisk: true);
                if (destinationDirectory is not null)
                    VerifyRoot(Path.GetDirectoryName(destination)!, destinationDirectory);
                string actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                if (copied != pin.Bytes || actualSha != pin.Sha256 || input.Length != pin.Bytes ||
                    File.GetLastWriteTimeUtc(source).Ticks != pin.LastWriteTicks)
                    throw new IOException("Generated output changed between inventory and copy.");
                files.Add(new FilePin(pin.RelativePath, copied, actualSha,
                    Path.Combine(finalCapture, pin.RelativePath)));
            }

            if (rootLease is not null) VerifyRoot(root, rootLease);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(tempCapture, finalCapture);
            movedCapture = true;
            // Check original timestamps only against the original tree. Newly
            // copied files have their own timestamps and must match by content.
            if (!SameInventory(sourcePins, Inventory(root, cancellationToken)))
                throw new IOException("Generated output tree changed during capture.");
            if (rootLease is not null) VerifyRoot(root, rootLease);
            byte[] receiptBytes = SerializeReceipt(probePid, childPid, executablePath, executableSha256,
                arguments, responseSha256, childExitCode, root, finalCapture, files);
            using (FileStream stream = new FileStream(tempReceipt, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       65536, FileOptions.WriteThrough))
            {
                createdReceipt = true;
                stream.Write(receiptBytes);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempReceipt, receipt);
            createdReceipt = false;
            // Reopen the published names and retain their identities through final log emission.
            List<FileStream> readback = new List<FileStream>();
            try
            {
                foreach ((string, long, string) pin in files.Select(file => (file.CapturedPath, file.Bytes, file.Sha256))
                             .Append((receipt, (long)receiptBytes.Length, Hash(receiptBytes))))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidateNoReparseComponents(pin.Item1);
                    FileStream stream = OpenPinnedRead(pin.Item1);
                    readback.Add(stream);
                    string digest = Convert.ToHexStringLower(SHA256.HashDataAsync(stream, cancellationToken)
                        .GetAwaiter().GetResult());
                    if (stream.Length != pin.Item2 || digest != pin.Item3)
                        throw new IOException("Published generated output differs from its capture.");
                }
                if (publishedLeases is not null)
                {
                    publishedLeases.AddRange(readback);
                    readback.Clear();
                }
            }
            finally { foreach (FileStream stream in readback) stream.Dispose(); }
            List<SourcePin> publishedPinsAfterReadback = Inventory(finalCapture, cancellationToken);
            if (!SameInventory(sourcePins, publishedPinsAfterReadback, compareTimes: false))
                throw new IOException("Published generated output membership changed during readback.");
            return new Published(receipt, finalCapture, files.ToArray(), root, Hash(receiptBytes));
        }
        catch
        {
            // A collision on either rename does not confer ownership of the destination.
            try
            {
                // A published name may have acquired readers or changed ownership.
                // Leave failed publication for explicit recovery.
                if (!movedCapture && Directory.Exists(tempCapture))
                {
                    ValidateNoReparseComponents(tempCapture);
                    Directory.Delete(tempCapture, true);
                }
            }
            catch { }
            try { if (createdReceipt) File.Delete(tempReceipt); } catch { }
            throw;
        }
    }

    internal static byte[] SerializeReceipt(int probePid, int childPid, string executablePath,
        string executableSha256, string[] arguments, string? responseSha256, int childExitCode, string root,
        string finalCapture, IReadOnlyList<FilePin> files)
    {
        if (files.Count > MaxFiles || finalCapture.Length > 4096 ||
            files.Sum(file => (long)file.Path.Length + file.CapturedPath.Length) > 4 * 1024 * 1024)
            throw new InvalidDataException("Generated receipt exceeds its path budget.");
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "hybridcpu.csc-generated-output-capture/v1",
            qualification = "DiagnosticOnly",
            admission = "NotAdmitted",
            probePid, childPid, childExitCode, executablePath, executableSha256, arguments,
            argvSha256 = Hash(JsonSerializer.SerializeToUtf8Bytes(arguments)),
            responseSha256,
            generatedFilesOutRoot = root,
            captureDirectory = finalCapture,
            files = files.Select(file => new
            {
                path = file.Path, bytes = file.Bytes, sha256 = file.Sha256, capturedPath = file.CapturedPath
            }).ToArray()
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenDirectory(
        string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    internal static extern bool CreateLeaf(string path, IntPtr security);

    internal static void ValidateLaunchDirectories(string sourceRoot, string workingDirectory, string childTemp, params string[] directories)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(sourceRoot) ||
            !IsWithin(sourceRoot, workingDirectory))
            throw new InvalidDataException("Expected a Windows project under the declared source root.");
        ValidateNoReparseComponents(sourceRoot);
        ValidateNoReparseComponents(workingDirectory);
        foreach (string directory in directories.Append(childTemp))
        {
            ValidatePathText(directory);
            if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal) ||
                !Directory.Exists(directory) || IsWithin(sourceRoot, directory) || IsWithin(directory, sourceRoot))
                throw new InvalidDataException("A private launch directory outside the source tree is required.");
            ValidateNoReparseComponents(directory);
            HardwareBridge.CscLaunchProbe.TargetInputCapture.RejectReparsePath(directory);
        }
        if (directories.Any(directory => IsWithin(directory, childTemp) || IsWithin(childTemp, directory)))
            throw new InvalidDataException("Compiler TEMP must be disjoint from output and observation directories.");
    }

    internal static void ReserveLaunchRoot(string parent, string root, string publication, string workingDirectory,
        params string?[] otherDirectories)
    {
        ValidatePathText(parent);
        if (!Path.IsPathFullyQualified(parent) || parent.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Expected a local absolute generated output parent.");
        parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        string leaf = Path.GetFileName(root);
        if (!string.Equals(Path.GetDirectoryName(root), parent, StringComparison.OrdinalIgnoreCase) ||
            leaf.Length != 35 || !leaf.StartsWith("cw-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(leaf[3..], "N", out _))
            throw new InvalidDataException("Generated output is not a launch leaf in the reserved parent.");
        HardwareBridge.CscLaunchProbe.TargetInputCapture.RejectReparsePath(parent);
        ValidateNoReparseComponents(parent);
        foreach (var path in otherDirectories.Append(publication).Append(workingDirectory))
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (IsWithin(root, path) || IsWithin(path, root))
                throw new InvalidDataException("Generated output overlaps a source or capture directory.");
        }
        if (!CreateLeaf(root, IntPtr.Zero))
            throw new IOException("Cannot exclusively reserve a new generated output directory.",
                new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error()));
    }

    internal static Microsoft.Win32.SafeHandles.SafeFileHandle PinFreshRoot(string root, string publicationDirectory)
    {
        ValidateNoReparseComponents(root);
        string publish = Path.GetFullPath(publicationDirectory);
        ValidateNoReparseComponents(publish);
        if (IsWithin(root, publish) || IsWithin(publish, root))
            throw new InvalidDataException("Generated output root and capture directory must be disjoint.");
        SafeFileHandle handle = PinDirectoryIdentity(root);
        try
        {
            ValidateFreshRoot(root);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static Microsoft.Win32.SafeHandles.SafeFileHandle PinDirectoryIdentity(string root)
    {
        // FILE_FLAG_BACKUP_SEMANTICS and FILE_FLAG_OPEN_REPARSE_POINT. Omit delete
        // sharing so the compiler's output directory cannot be renamed while leased.
        SafeFileHandle handle = OpenDirectory(WindowsFilePath(root), 0x80, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0x02200000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new IOException("Cannot lease the pre-created generated output directory.",
                new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error()));
            VerifyRoot(root, handle);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        out HandleInfo info);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        System.Text.StringBuilder path, uint capacity, uint flags);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(SafeFileHandle fd, string path, int flags, uint mask, [Out] byte[] stat);

    private static void CheckRegular(SafeFileHandle handle)
    {
        var stat = new byte[256];
        if (Statx(handle, "", 0x1000, 5, stat) != 0 || (BitConverter.ToUInt32(stat) & 5) != 5 ||
            BitConverter.ToUInt32(stat, 16) != 1 || (BitConverter.ToUInt16(stat, 28) & 0xf000) != 0x8000)
            throw new IOException("Expected a regular single-link file.");
    }

    private static FileStream OpenRegular(string path)
    {
        // O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK. Reject a FIFO or device produced by the guest.
        int fd = Open(path, 0xA0800);
        if (fd < 0) throw new IOException("Cannot open isolated artifact.");
        SafeFileHandle handle = new SafeFileHandle(fd, true);
        try
        {
            CheckRegular(handle);
            if (new FileInfo("/proc/self/fd/" + fd).LinkTarget != Path.GetFullPath(path))
                throw new IOException("Opened file resolves to a different path.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void CheckSingleLink(FileStream input)
    {
        if (OperatingSystem.IsLinux())
            CheckRegular(input.SafeFileHandle);
        if (OperatingSystem.IsWindows() &&
            (!GetFileInformationByHandle(input.SafeFileHandle, out HandleInfo info) || info.Links != 1 ||
             (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0))
            throw new IOException("Expected a single-link generated file.");
    }

    internal static FileStream OpenPinnedRead(string path)
    {
        ValidateNoReparseComponents(path);
        if (OperatingSystem.IsLinux())
            return OpenRegular(path);
        FileStream stream;
        if (OperatingSystem.IsWindows())
        {
            const uint genericRead = 0x80000000;
            const uint openReparsePoint = 0x00200000;
            SafeFileHandle handle = OpenDirectory(WindowsFilePath(path), genericRead, FileShare.Read, IntPtr.Zero,
                FileMode.Open, openReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException("Cannot open pinned file.", new System.ComponentModel.Win32Exception(error));
            }
            try { stream = new FileStream(handle, FileAccess.Read); }
            catch { handle.Dispose(); throw; }
        }
        else
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        try
        {
            CheckSingleLink(stream);
            if (OperatingSystem.IsWindows())
            {
                string expected = WindowsFilePath(path);
                StringBuilder finalPath = new System.Text.StringBuilder(expected.Length + 1);
                uint size = GetFinalPathNameByHandleW(stream.SafeFileHandle, finalPath, (uint)finalPath.Capacity, 0);
                if (size == 0 || size >= finalPath.Capacity ||
                    !string.Equals(finalPath.ToString(), expected, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Pinned file resolves to a different path.");
            }
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static string WindowsFilePath(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    internal static void VerifyRoot(string root, Microsoft.Win32.SafeHandles.SafeFileHandle lease)
    {
        ValidateNoReparseComponents(root);
        using SafeFileHandle current = OpenDirectory(WindowsFilePath(root), 0x80, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0x02200000, IntPtr.Zero);
        if (current.IsInvalid || !GetFileInformationByHandle(current, out HandleInfo actual) ||
            !GetFileInformationByHandle(lease, out HandleInfo pinned) ||
            (actual.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != (uint)FileAttributes.Directory ||
            (actual.Volume, actual.IndexHigh, actual.IndexLow) != (pinned.Volume, pinned.IndexHigh, pinned.IndexLow))
            throw new IOException("Generated output directory identity changed.");
    }

    internal static void ValidateFreshRoot(string root)
    {
        ValidateNoReparseComponents(root);
        if (Directory.EnumerateFileSystemEntries(root).Any())
            throw new InvalidDataException("Generated output capture requires an empty per-launch directory.");
    }

    internal static string? FindGeneratedRoot(string[] arguments, string? responseBytesText, string? workingDirectory = null)
    {
        List<string> found = new List<string>();
        foreach (string arg in arguments)
            AddIfMatch(arg, found);
        if (responseBytesText is not null)
        {
            foreach (System.Text.RegularExpressions.Match match in
                     System.Text.RegularExpressions.Regex.Matches(responseBytesText,
                         "(?i)(?:^|\\s)/generatedfilesout:(?:\\\"([^\\\"]+)\\\"|([^\\s]+))"))
                found.Add(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
        }
        if (found.Count > 1) throw new InvalidDataException("Multiple /generatedfilesout options are refused.");
        if (found.Count == 0) return null;
        ValidatePathText(found[0]);
        return Path.GetFullPath(found[0], workingDirectory ?? Environment.CurrentDirectory);
    }

    private static void AddIfMatch(string arg, List<string> found)
    {
        const string prefix = "/generatedfilesout:";
        if (!arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            !arg.StartsWith("-generatedfilesout:", StringComparison.OrdinalIgnoreCase)) return;
        string value = arg[prefix.Length..];
        if (value.Length == 0 || value != value.Trim() || value.Contains('"') || value.Any(char.IsControl))
            throw new InvalidDataException("Ambiguous /generatedfilesout path.");
        found.Add(value);
    }

    private static List<SourcePin> Inventory(string root, CancellationToken cancellationToken)
    {
        List<SourcePin> result = new List<SourcePin>();
        HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        Visit(root, "", 0, result, paths, ref total, cancellationToken);
        result.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));
        return result;
    }

    private static void Visit(string directory, string relative, int depth, List<SourcePin> result,
        HashSet<string> paths, ref long total, CancellationToken cancellationToken)
    {
        if (depth > MaxDepth) throw new InvalidDataException("Generated output exceeds directory depth budget.");
        ValidateNoReparseComponents(directory);
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (paths.Count >= MaxEntries) throw new InvalidDataException("Generated output exceeds directory-entry budget.");
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Generated output contains a reparse point.");
            string name = Path.GetFileName(entry);
            string childRelative = relative.Length == 0 ? name : Path.Combine(relative, name);
            if (!paths.Add(childRelative)) throw new InvalidDataException("Generated output has duplicate paths.");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                Visit(entry, childRelative, depth + 1, result, paths, ref total, cancellationToken);
                continue;
            }
            if (result.Count >= MaxFiles) throw new InvalidDataException("Generated output exceeds file count budget.");
            FileInfo info = new FileInfo(entry);
            if (info.Length > MaxFileBytes) throw new InvalidDataException("Generated output file exceeds byte budget.");
            total = checked(total + info.Length);
            if (total > MaxTotalBytes) throw new InvalidDataException("Generated output exceeds total byte budget.");
            using FileStream input = OpenPinnedRead(entry);
            if (input.Length != info.Length) throw new IOException("Generated output changed during inventory.");
            using IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            long remaining = info.Length;
            while (remaining != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0) throw new EndOfStreamException("Generated output shrank during inventory.");
                digest.AppendData(buffer, 0, read);
                remaining -= read;
            }
            string hash = Convert.ToHexStringLower(digest.GetHashAndReset());
            if (input.Length != info.Length || File.GetLastWriteTimeUtc(entry).Ticks != info.LastWriteTimeUtc.Ticks)
                throw new IOException("Generated output changed during inventory.");
            result.Add(new SourcePin(childRelative, info.Length, info.LastWriteTimeUtc.Ticks, hash));
        }
    }

    private static bool SameInventory(List<SourcePin> a, List<SourcePin> b, bool compareTimes = true) => a.Count == b.Count &&
        a.Zip(b).All(pair => pair.First.RelativePath == pair.Second.RelativePath &&
            pair.First.Bytes == pair.Second.Bytes && pair.First.Sha256 == pair.Second.Sha256 &&
            (!compareTimes || pair.First.LastWriteTicks == pair.Second.LastWriteTicks));

    private static void ValidateNoReparseComponents(string path)
    {
        string full = Path.GetFullPath(path);
        string? current = Path.GetPathRoot(full);
        if (current is null) throw new InvalidDataException("Path is not rooted.");
        foreach (string part in full[current.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (new DirectoryInfo(current).LinkTarget is not null)
                throw new InvalidDataException("Generated output path contains a link.");
            if (!File.Exists(current) && !Directory.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Path contains a reparse point.");
        }
    }

    private static void ValidatePathText(string path)
    {
        if (path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part is ".." or "."))
            throw new InvalidDataException("Path traversal segments are refused.");
    }

    private static bool IsWithin(string root, string candidate)
    {
        string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                       Path.DirectorySeparatorChar;
        return Path.GetFullPath(candidate).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
