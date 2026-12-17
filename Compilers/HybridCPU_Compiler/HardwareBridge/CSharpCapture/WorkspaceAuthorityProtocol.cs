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
        using var input = File.OpenRead(path);
        if (input.Length != 32) throw new InvalidDataException("Expected a dedicated 32-byte authority secret.");
        byte[] bytes = new byte[32];
        input.ReadExactly(bytes);
        return bytes;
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
