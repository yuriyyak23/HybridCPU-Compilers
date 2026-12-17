using System.Security.Cryptography;
using System.Text.Json;

internal static class GeneratedOutputCapture
{
    internal const int MaxFiles = 4096;
    private const int MaxEntries = 8192;
    internal const long MaxFileBytes = 16 * 1024 * 1024;
    internal const long MaxTotalBytes = 64 * 1024 * 1024;
    private const int MaxDepth = 64;

    internal sealed record FilePin(string Path, long Bytes, string Sha256, string CapturedPath);
    internal sealed record Published(string ReceiptPath, string CaptureDirectory, FilePin[] Files, string RootPath);
    private sealed record SourcePin(string RelativePath, long Bytes, long LastWriteTicks, string Sha256);

    internal static Published Capture(string rootPath, string publicationDirectory, int probePid,
        int childPid, int childExitCode, string executablePath, string executableSha256,
        string[] arguments, string? responseSha256) => Capture(rootPath, publicationDirectory, probePid,
        childPid, childExitCode, executablePath, executableSha256, arguments, responseSha256, null);

    // The hook exists only for deterministic mutation testing; production calls the overload above.
    internal static Published Capture(string rootPath, string publicationDirectory, int probePid,
        int childPid, int childExitCode, string executablePath, string executableSha256,
        string[] arguments, string? responseSha256, Action? afterInitialInventory)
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

        var sourcePins = Inventory(root);
        afterInitialInventory?.Invoke();
        string token = $"generated-output-{probePid}-{childPid}-{Guid.NewGuid():N}";
        string tempCapture = Path.Combine(publish, "." + token + ".tmp");
        string finalCapture = Path.Combine(publish, token);
        string tempReceipt = Path.Combine(publish, "." + token + ".receipt.tmp");
        string receipt = Path.Combine(publish, token + ".receipt.json");
        Directory.CreateDirectory(tempCapture);
        try
        {
            var files = new List<FilePin>(sourcePins.Count);
            long total = 0;
            foreach (var pin in sourcePins)
            {
                total = checked(total + pin.Bytes);
                if (total > MaxTotalBytes) throw new InvalidDataException("Generated output exceeds total byte budget.");
                string source = Path.Combine(root, pin.RelativePath);
                string destination = Path.Combine(tempCapture, pin.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                ValidateNoReparseComponents(destination);
                ValidateNoReparseComponents(source);
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length != pin.Bytes) throw new IOException("Generated output changed after initial inventory.");
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.WriteThrough);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[65536];
                int read;
                long copied = 0;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    copied = checked(copied + read);
                    if (copied > pin.Bytes)
                        throw new InvalidDataException("Generated output exceeds byte budget while copying.");
                    output.Write(buffer, 0, read);
                    sha.AppendData(buffer, 0, read);
                }
                output.Flush(flushToDisk: true);
                string actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                if (copied != pin.Bytes || actualSha != pin.Sha256 || input.Length != pin.Bytes ||
                    File.GetLastWriteTimeUtc(source).Ticks != pin.LastWriteTicks)
                    throw new IOException("Generated output changed between inventory and copy.");
                files.Add(new FilePin(pin.RelativePath, copied, actualSha,
                    Path.Combine(finalCapture, pin.RelativePath)));
            }

            var finalPins = Inventory(root);
            if (!SameInventory(sourcePins, finalPins))
                throw new IOException("Generated output tree changed during capture.");

            Directory.Move(tempCapture, finalCapture);
            var receiptModel = new
            {
                schema = "hybridcpu.csc-generated-output-capture/v1",
                qualification = "DiagnosticOnly",
                admission = "NotAdmitted",
                probePid,
                childPid,
                childExitCode,
                executablePath,
                executableSha256,
                arguments,
                argvSha256 = Hash(JsonSerializer.SerializeToUtf8Bytes(arguments)),
                responseSha256,
                generatedFilesOutRoot = root,
                captureDirectory = finalCapture,
                files = files.Select(file => new
                {
                    path = file.Path,
                    bytes = file.Bytes,
                    sha256 = file.Sha256,
                    capturedPath = file.CapturedPath
                }).ToArray()
            };
            using (var stream = new FileStream(tempReceipt, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       65536, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, receiptModel, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempReceipt, receipt);
            return new Published(receipt, finalCapture, files.ToArray(), root);
        }
        catch
        {
            try { if (Directory.Exists(tempCapture)) Directory.Delete(tempCapture, true); } catch { }
            try { if (Directory.Exists(finalCapture)) Directory.Delete(finalCapture, true); } catch { }
            try { if (File.Exists(tempReceipt)) File.Delete(tempReceipt); } catch { }
            try { if (File.Exists(receipt)) File.Delete(receipt); } catch { }
            throw;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenDirectory(
        string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    internal static Microsoft.Win32.SafeHandles.SafeFileHandle PinFreshRoot(string root, string publicationDirectory)
    {
        ValidateNoReparseComponents(root);
        string publish = Path.GetFullPath(publicationDirectory);
        ValidateNoReparseComponents(publish);
        if (IsWithin(root, publish) || IsWithin(publish, root))
            throw new InvalidDataException("Generated output root and capture directory must be disjoint.");
        TargetInputCapture.RejectReparsePath(root);
        // FILE_FLAG_BACKUP_SEMANTICS and FILE_FLAG_OPEN_REPARSE_POINT. Omit delete
        // sharing so the compiler's output directory cannot be renamed while leased.
        var handle = OpenDirectory(root, 0x80, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0x02200000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new IOException("Cannot lease the pre-created generated output directory.",
                new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error()));
            ValidateFreshRoot(root);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void ValidateFreshRoot(string root)
    {
        ValidateNoReparseComponents(root);
        try
        {
            if (Directory.EnumerateFileSystemEntries(root).Any())
                throw new InvalidDataException("Generated output capture requires an empty per-launch directory.");
        }
        catch (DirectoryNotFoundException) { /* Csc may create the output directory. */ }
    }

    internal static string? FindGeneratedRoot(string[] arguments, string? responseBytesText)
    {
        var found = new List<string>();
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
        return Path.GetFullPath(found[0]);
    }

    private static void AddIfMatch(string arg, List<string> found)
    {
        const string prefix = "/generatedfilesout:";
        if (!arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            !arg.StartsWith("-generatedfilesout:", StringComparison.OrdinalIgnoreCase)) return;
        string value = arg[prefix.Length..].Trim().Trim('"');
        if (value.Length == 0) throw new InvalidDataException("Empty /generatedfilesout path.");
        found.Add(value);
    }

    private static List<SourcePin> Inventory(string root)
    {
        var result = new List<SourcePin>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        Visit(root, "", 0, result, paths, ref total);
        result.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));
        return result;
    }

    private static void Visit(string directory, string relative, int depth, List<SourcePin> result,
        HashSet<string> paths, ref long total)
    {
        if (depth > MaxDepth) throw new InvalidDataException("Generated output exceeds directory depth budget.");
        ValidateNoReparseComponents(directory);
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (paths.Count >= MaxEntries) throw new InvalidDataException("Generated output exceeds directory-entry budget.");
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Generated output contains a reparse point.");
            string name = Path.GetFileName(entry);
            string childRelative = relative.Length == 0 ? name : Path.Combine(relative, name);
            if (!paths.Add(childRelative)) throw new InvalidDataException("Generated output has duplicate paths.");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                Visit(entry, childRelative, depth + 1, result, paths, ref total);
                continue;
            }
            if (result.Count >= MaxFiles) throw new InvalidDataException("Generated output exceeds file count budget.");
            var info = new FileInfo(entry);
            if (info.Length > MaxFileBytes) throw new InvalidDataException("Generated output file exceeds byte budget.");
            total = checked(total + info.Length);
            if (total > MaxTotalBytes) throw new InvalidDataException("Generated output exceeds total byte budget.");
            using var input = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length != info.Length) throw new IOException("Generated output changed during inventory.");
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            long remaining = info.Length;
            while (remaining != 0)
            {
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

    private static bool SameInventory(List<SourcePin> a, List<SourcePin> b) => a.Count == b.Count &&
        a.Zip(b).All(pair => pair.First.RelativePath == pair.Second.RelativePath &&
            pair.First.Bytes == pair.Second.Bytes && pair.First.Sha256 == pair.Second.Sha256 &&
            pair.First.LastWriteTicks == pair.Second.LastWriteTicks);

    private static void ValidateNoReparseComponents(string path)
    {
        string full = Path.GetFullPath(path);
        string? current = Path.GetPathRoot(full);
        if (current is null) throw new InvalidDataException("Path is not rooted.");
        foreach (string part in full[current.Length..].Split(Path.DirectorySeparatorChar,
                     Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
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
