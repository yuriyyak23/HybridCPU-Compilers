using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Security;
using static HybridCPU.Compiler.HardwareBridge.SourceSnapshot.WorkspaceAuthorityProtocol;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal sealed class RemoteWorkspaceAuthority : IDisposable
{
    private sealed record Binding(string Workspace, string Endpoint, string Slot, string SecretFile,
        string CertificateSha256, string? EnrollmentSha256 = null, string? NextCertificateSha256 = null);

    private readonly HttpClient client;
    private readonly Uri endpoint;
    private readonly string slot;
    private readonly string secretFile;
    internal string? EnrollmentSha256 { get; }
    internal bool UsesCertificatePin { get; }

    private RemoteWorkspaceAuthority(Uri endpoint, string slot, string secretFile, string? certificate, string? enrollment, string? nextCertificate = null)
    {
        this.endpoint = endpoint;
        this.slot = slot;
        this.secretFile = secretFile;
        EnrollmentSha256 = enrollment;
        UsesCertificatePin = certificate is not null;
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        if (certificate is not null)
            handler.ServerCertificateCustomValidationCallback = (_, leaf, _, errors) =>
                errors == SslPolicyErrors.None && leaf is not null &&
                IsPinned(leaf.GetCertHash(HashAlgorithmName.SHA256), certificate, nextCertificate);
        client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 4096 };
    }

    private static bool IsPinned(byte[] hash, string primary, string? next)
    {
        string digest = Convert.ToHexStringLower(hash);
        return digest == primary || digest == next;
    }

    public void Dispose() => client.Dispose();

    internal static RemoteWorkspaceAuthority? FromHost(string workspace)
    {
        string policy = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "CircuitWeave", "HardwareBridge", "authority.json")
            : "/etc/circuitweave/authority.json";
        if (!Path.IsPathFullyQualified(policy)) throw new InvalidDataException("Missing machine policy directory.");
        Binding[]? bindings = ReadPolicy(policy);
        if (bindings is not null)
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var paths = new HashSet<string>(comparer);
            var slots = new HashSet<string>(StringComparer.Ordinal);
            Binding? selected = null;
            foreach (var item in bindings)
            {
                if (item is null || string.IsNullOrEmpty(item.Workspace) || !Path.IsPathFullyQualified(item.Workspace) ||
                    !Digest(item.CertificateSha256) || !Digest(item.Slot) || !slots.Add(item.Slot) ||
                    item.EnrollmentSha256 is not null && !Digest(item.EnrollmentSha256) ||
                    item.NextCertificateSha256 is not null && (!Digest(item.NextCertificateSha256) ||
                        item.NextCertificateSha256 == item.CertificateSha256))
                    throw new InvalidDataException("Invalid authority policy binding.");
                string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Workspace));
                if (!paths.Add(path)) throw new InvalidDataException("Duplicate authority workspace.");
                if (comparer.Equals(workspace, path)) selected = item;
            }
            if (selected is null) throw new InvalidDataException("Workspace is absent from the machine authority policy.");
            if (string.IsNullOrWhiteSpace(selected.SecretFile) || !Path.IsPathFullyQualified(selected.SecretFile) ||
                !comparer.Equals(Path.GetDirectoryName(Path.GetFullPath(selected.SecretFile)), Path.GetDirectoryName(policy)) ||
                new FileInfo(selected.SecretFile).LinkTarget is not null)
                throw new InvalidDataException("Expected a machine-managed secret alongside the authority policy.");
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(selected.SecretFile) &
                (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite | UnixFileMode.OtherRead)) != 0)
                throw new InvalidDataException("Insecure authority credential permissions.");
            return Connect(selected.Endpoint, selected.Slot, selected.SecretFile,
                selected.CertificateSha256, selected.EnrollmentSha256, selected.NextCertificateSha256);
        }

        if (Environment.GetEnvironmentVariable("CW_AUTHORITY_REQUIRE_POLICY") is not null)
            throw new InvalidDataException("The trusted Host requires the machine authority policy.");

        string? url = Environment.GetEnvironmentVariable("CW_AUTHORITY_URL");
        string? id = Environment.GetEnvironmentVariable("CW_AUTHORITY_SLOT");
        string? file = Environment.GetEnvironmentVariable("CW_AUTHORITY_SECRET_FILE");
        string? enrollment = Environment.GetEnvironmentVariable("CW_AUTHORITY_ENROLL_SHA256");
        if (url is null && id is null && file is null && enrollment is null) return null;
        return Connect(url, id, file, null, enrollment);
    }

    internal static RemoteWorkspaceAuthority FromDeployment(string endpoint, string slot, string secretFile,
        string certificate, string? nextCertificate)
    {
        if (!Digest(certificate) || nextCertificate is not null &&
            (!Digest(nextCertificate) || nextCertificate == certificate))
            throw new InvalidDataException("Invalid trusted journal certificate pins.");
        return Connect(endpoint, slot, secretFile, certificate, null, nextCertificate);
    }

    private static RemoteWorkspaceAuthority Connect(string? url, string? id, string? file,
        string? certificate, string? enrollment, string? nextCertificate = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.IsLoopback || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !Digest(id) || enrollment is not null && !Digest(enrollment) ||
            string.IsNullOrEmpty(file) || !Path.IsPathFullyQualified(file))
            throw new InvalidDataException("Expected an external HTTPS authority URL, slot digest and absolute secret file.");
        return new(uri, id!, file, certificate, enrollment, nextCertificate);
    }

    private static Binding[]? ReadPolicy(string path)
    {
        try
        {
            for (DirectoryInfo? parent = new(Path.GetDirectoryName(path)!); parent is not null; parent = parent.Parent)
                if (parent.LinkTarget is not null || parent.Exists && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Redirected authority policy directory.");
            if (new FileInfo(path).LinkTarget is not null || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Redirected authority policy.");
            using var input = File.OpenRead(path);
            if (input.Length is < 1 or > 65536) throw new InvalidDataException("Invalid authority policy size.");
            if (!OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new InvalidDataException("Authority policy is writable by other users.");
            return JsonSerializer.Deserialize<Binding[]>(input, new JsonSerializerOptions
            {
                AllowDuplicateProperties = false,
                RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            }) ?? throw new InvalidDataException("Missing authority policy bindings.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal AuthorityHead? Read() => Exchange(null, null);

    internal AuthorityHead Advance(AuthorityHead? previous, byte[] digest)
    {
        if (digest.Length != 32 || previous is { } prior &&
            (prior.Generation <= 0 || !Digest(prior.Digest)))
            throw new InvalidDataException("Invalid authority advance identity.");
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
            using var response = client.Send(request);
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
