using System.Security.Cryptography;
using static HybridCPU.Compiler.HardwareBridge.SourceSnapshot.WorkspaceAuthorityProtocol;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal sealed class RemoteWorkspaceAuthority(Uri endpoint, string slot, string secretFile)
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 4096 };

    internal static RemoteWorkspaceAuthority? FromHost()
    {
        string? url = Environment.GetEnvironmentVariable("CW_AUTHORITY_URL");
        string? id = Environment.GetEnvironmentVariable("CW_AUTHORITY_SLOT");
        string? file = Environment.GetEnvironmentVariable("CW_AUTHORITY_SECRET_FILE");
        if (url is null && id is null && file is null) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.IsLoopback || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !Digest(id) || string.IsNullOrEmpty(file) || !Path.IsPathFullyQualified(file))
            throw new InvalidDataException("Expected an external HTTPS authority URL, slot digest and absolute secret file.");
        return new(uri, id!, file);
    }

    internal AuthorityHead? Read() => Exchange(null, null);

    internal AuthorityHead Advance(AuthorityHead? previous, byte[] digest)
    {
        var expected = new AuthorityHead(checked((previous?.Generation ?? 0) + 1), Convert.ToHexStringLower(digest));
        if (Exchange(previous, expected.Digest) != expected)
            throw new InvalidDataException("External authority did not confirm the requested generation.");
        return expected;
    }

    private AuthorityHead? Exchange(AuthorityHead? previous, string? next)
    {
        byte[] secret = Secret(secretFile);
        try
        {
            var challenge = new AuthorityRequest(slot, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), previous, next);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new ByteArrayContent(Sign(challenge, secret))
            };
            using var response = Client.Send(request);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new IOException("External authority rejected the workspace operation.");
            var reply = Verify<AuthorityReply>(response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult(), secret);
            if (reply.Request != challenge || reply.Head is { } head && (head.Generation <= 0 || !Digest(head.Digest)))
                throw new InvalidDataException("External authority response differs from the requested operation.");
            return reply.Head;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            throw new IOException("External authority unavailable or malformed.", error);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
