using System.Security.Cryptography;
using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal sealed record AuthorityHead(long Generation, string Digest);
internal sealed record AuthorityRequest(string Slot, string Nonce, AuthorityHead? Expected, string? Next);
internal sealed record AuthorityReply(AuthorityRequest Request, AuthorityHead? Head);

internal static class WorkspaceAuthorityProtocol
{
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
        var info = new FileInfo(path);
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Redirected authority secret.");
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) &
            (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0)
            throw new InvalidDataException("Insecure authority secret permissions.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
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
