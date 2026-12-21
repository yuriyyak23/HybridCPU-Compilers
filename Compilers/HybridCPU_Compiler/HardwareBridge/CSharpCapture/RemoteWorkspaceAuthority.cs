using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Security;
using static HybridCPU.Compiler.HardwareBridge.SourceSnapshot.WorkspaceAuthorityProtocol;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal sealed class RemoteWorkspaceAuthority : IDisposable
{
    private sealed record Binding(string Workspace, string Endpoint, string Slot, string SecretFile,
        string CertificateSha256, string? EnrollmentSha256 = null, string? NextCertificateSha256 = null,
        AuthorityHead? RecoveryFloor = null);

    private readonly HttpClient client;
    private readonly Uri endpoint;
    private readonly string slot;
    private readonly string secretFile;
    private readonly object headGate = new();
    private AuthorityHead? observed;
    internal string Slot => slot;
    internal string? EnrollmentSha256 { get; }
    internal bool UsesCertificatePin { get; }

    private RemoteWorkspaceAuthority(Uri endpoint, string slot, string secretFile, string? certificate, string? enrollment, string? nextCertificate = null)
    {
        this.endpoint = endpoint;
        this.slot = slot;
        this.secretFile = secretFile;
        EnrollmentSha256 = enrollment;
        UsesCertificatePin = certificate is not null;
        HttpClientHandler handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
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
            StringComparer comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            HashSet<string> paths = new HashSet<string>(comparer);
            HashSet<string> slots = new HashSet<string>(StringComparer.Ordinal);
            Binding? selected = null;
            foreach (Binding? item in bindings)
            {
                if (item is null || string.IsNullOrEmpty(item.Workspace) || !Path.IsPathFullyQualified(item.Workspace) ||
                    !Digest(item.CertificateSha256) || !Digest(item.Slot) || !slots.Add(item.Slot) ||
                    item.RecoveryFloor is { } floor && (floor.Generation <= 0 || !Digest(floor.Digest) ||
                        item.EnrollmentSha256 is not null) ||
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
            RemoteWorkspaceAuthority authority = Connect(selected.Endpoint, selected.Slot, selected.SecretFile,
                selected.CertificateSha256, selected.EnrollmentSha256, selected.NextCertificateSha256);
            authority.observed = selected.RecoveryFloor;
            return authority;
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
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps ||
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
            using FileStream input = File.OpenRead(path);
            long length = input.Length;
            if (length is < 1 or > 65536) throw new InvalidDataException("Invalid authority policy size.");
            if (!OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new InvalidDataException("Authority policy is writable by other users.");
            byte[] bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException("Authority policy grew during read.");
            return JsonSerializer.Deserialize<Binding[]>(bytes, new JsonSerializerOptions
            {
                AllowDuplicateProperties = false,
                RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            }) ?? throw new InvalidDataException("Missing authority policy bindings.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    // Reentrant for the independent read after a lost advance acknowledgement.
    private void EnterHeadGate(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        while (!Monitor.TryEnter(headGate, 50)) token.ThrowIfCancellationRequested();
    }

    internal AuthorityHead? Read(CancellationToken cancellationToken = default)
    {
        EnterHeadGate(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            AuthorityHead? head = Exchange(null, null, cancellationToken);
            if (observed is { } prior && (head is null || head.Generation < prior.Generation ||
                head.Generation == prior.Generation && head.Digest != prior.Digest))
                throw new InvalidDataException("Authority returned a missing, stale or conflicting generation.");
            return observed = head;
        }
        finally { Monitor.Exit(headGate); }
    }

    internal AuthorityHead Advance(AuthorityHead? previous, byte[] digest, CancellationToken cancellationToken = default)
    {
        if (digest.Length != 32 || previous is { } prior &&
            (prior.Generation <= 0 || !Digest(prior.Digest)))
            throw new InvalidDataException("Invalid authority advance identity.");
        AuthorityHead expected = new AuthorityHead(checked((previous?.Generation ?? 0) + 1), Convert.ToHexStringLower(digest));
        EnterHeadGate(cancellationToken);
        try
        {
            if (observed is not null && observed != previous)
                throw new InvalidDataException("Authority advance differs from the observed predecessor.");
            cancellationToken.ThrowIfCancellationRequested();
            AuthorityHead? confirmed;
            try
            {
                confirmed = Exchange(previous, expected.Digest, cancellationToken);
            }
            catch (Exception failure) when (failure is IOException or InvalidDataException)
            {
                // A truncated or unauthenticated reply is also an unknown outcome.
                // Never use its contents or repeat the compare-and-swap.
                // A fresh authenticated read can establish this exact generation.
                // Any other result leaves the prepared ledger for reopen recovery.
                // Read also remembers a newer head, preventing rollback after an ambiguous response.
                try { confirmed = Read(); }
                catch (Exception recovery) when (recovery is IOException or InvalidDataException)
                {
                    throw new IOException("Authority advance and independent read are unconfirmed; reopen the workspace.",
                        new AggregateException(failure, recovery));
                }
                if (confirmed != expected)
                    throw new IOException("Authority advance outcome is unconfirmed; reopen the workspace.", failure);
            }
            if (confirmed != expected)
            {
                // Do not lose an authenticated newer head even when it belongs
                // to another writer. The caller must reload the ledger.
                if (confirmed is not null && (previous is null || confirmed.Generation > previous.Generation))
                    observed = confirmed;
                throw new InvalidDataException("Authority confirmed a different head. Reopen before retrying.");
            }
            observed = expected;
            return expected;
        }
        finally { Monitor.Exit(headGate); }
    }

    private AuthorityHead? Exchange(AuthorityHead? previous, string? next, CancellationToken cancellationToken)
    {
        byte[] secret = Secret(secretFile);
        try
        {
            AuthorityRequest challenge = new AuthorityRequest(slot, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), previous, next);
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new ByteArrayContent(Sign(challenge, secret))
            };
            using HttpResponseMessage response = client.Send(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new IOException("External authority rejected the workspace operation.");
            AuthorityReply reply = Verify<AuthorityReply>(response.Content.ReadAsByteArrayAsync(cancellationToken).GetAwaiter().GetResult(), secret);
            if (reply.Request != challenge || reply.Head is { } head && (head.Generation <= 0 || !Digest(head.Digest)))
                throw new InvalidDataException("External authority response differs from the requested operation.");
            return reply.Head;
        }
        catch (OperationCanceledException) when (next is null && cancellationToken.IsCancellationRequested)
        {
            // Reads have no ambiguous commit to reconcile.
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            throw new IOException("External authority unavailable or malformed.", error);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
