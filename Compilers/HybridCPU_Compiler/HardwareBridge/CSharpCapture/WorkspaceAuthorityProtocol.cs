using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal sealed record AuthorityHead(long Generation, string Digest);
internal sealed record AuthorityRequest(string Slot, string Nonce, AuthorityHead? Expected, string? Next);
internal sealed record AuthorityReply(AuthorityRequest Request, AuthorityHead? Head);

internal static class WorkspaceAuthorityProtocol
{
    // Flush the directory entry as well as the file before acknowledging a Linux commit.
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existing, string destination, uint flags);

    internal static void SyncDirectory(string destination)
    {
        // Windows InstallRecord uses MOVEFILE_WRITE_THROUGH.
        if (OperatingSystem.IsWindows()) return;
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Durable authority directory synchronization is unavailable.");
        const int readOnly = 0;
        using SafeFileHandle directory = new SafeFileHandle((IntPtr)OpenDirectory(Path.GetDirectoryName(destination)!, readOnly), true);
        if (directory.IsInvalid) throw new IOException("Cannot open authority state directory for synchronization.");
        RandomAccess.FlushToDisk(directory);
    }

    // Both stores install a flushed temporary file in the same directory.
    internal static void InstallRecord(string source, string destination, bool replace)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint replaceExisting = 0x1, writeThrough = 0x8;
            if (!MoveFileEx(source, destination, writeThrough | (replace ? replaceExisting : 0)))
                throw new IOException("Cannot durably install authority record.",
                    new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        }
        else if (OperatingSystem.IsLinux()) File.Move(source, destination, replace);
        else throw new PlatformNotSupportedException("Durable authority installation is unavailable.");
    }

    private static readonly JsonSerializerOptions Wire = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    internal static bool Digest(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static byte[] Secret(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Expected an absolute authority secret path.");
        for (DirectoryInfo? parent = new(Path.GetDirectoryName(path)!); parent is not null; parent = parent.Parent)
            if (parent.LinkTarget is not null || parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Redirected authority secret directory.");
        FileInfo info = new FileInfo(path);
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Redirected authority secret.");
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) &
            (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0)
            throw new InvalidDataException("Insecure authority secret permissions.");
        using FileStream input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != 32) throw new InvalidDataException("Expected a dedicated 32-byte authority secret.");
        byte[] bytes = new byte[32];
        try
        {
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException("Authority secret changed during read.");
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    internal static byte[] Sign<T>(T message, byte[] secret)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(message);
        return [.. HMACSHA256.HashData(secret, data), .. data];
    }

    internal static T Verify<T>(byte[] bytes, byte[] secret) where T : class
    {
        if (bytes.Length is <= 32 or > 4096 || !CryptographicOperations.FixedTimeEquals(
            bytes.AsSpan(0, 32), HMACSHA256.HashData(secret, bytes.AsSpan(32))))
            throw new InvalidDataException("Invalid authority authentication.");
        try
        {
            return JsonSerializer.Deserialize<T>(bytes.AsSpan(32), Wire)
                ?? throw new InvalidDataException("Missing authority message.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Malformed authority message.", error);
        }
    }
}
