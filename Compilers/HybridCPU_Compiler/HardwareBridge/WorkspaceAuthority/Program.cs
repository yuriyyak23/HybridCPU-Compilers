using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

if (args is ["init", var slot, var directory, var secret])
{
    using var initialized = new AuthorityStore(slot, directory, secret, true);
    return;
}

if (args is ["backup", var backupSlot, var backupDir, var stateKey, var destination])
{
    using var offline = new AuthorityStore(backupSlot, backupDir, stateKey, false);
    offline.Export(destination);
    return;
}
if (args is ["restore", var restoreSlot, var restoreDir, var restoreKey, var source, var generation, var digest])
{
    if (!long.TryParse(generation, System.Globalization.NumberStyles.None,
        System.Globalization.CultureInfo.InvariantCulture, out long value) || value <= 0 ||
        !Path.IsPathFullyQualified(source))
        throw new InvalidDataException("Expected an absolute backup path and trusted positive generation.");
    using var offline = new AuthorityStore(restoreSlot, restoreDir, restoreKey, false,
        recoveryFile: source, expected: new AuthorityHead(value, digest));
    return;
}
if (args is ["rekey-state", var rekeySlot, var rekeyDir, var oldKey, var newKey])
{
    if (!Path.IsPathFullyQualified(newKey)) throw new InvalidDataException("Expected an absolute key path.");
    using var offline = new AuthorityStore(rekeySlot, rekeyDir, oldKey, false);
    offline.RekeyState(newKey);
    return;
}

if (args is ["seed-journal", var journalSlot, var journalDir, var journalStateKey, var baselineGeneration, var baselineDigest])
{
    long value = long.Parse(baselineGeneration, System.Globalization.CultureInfo.InvariantCulture);
    using var seeded = new AuthorityStore(journalSlot, journalDir, journalStateKey, false,
        journalMode: true, journalBaseline: new AuthorityHead(value, baselineDigest));
    return;
}

bool proxy = args.Length == 4 && WorkspaceAuthorityProtocol.Digest(args[0]);
string? command = args.FirstOrDefault();
bool backupPrimary = command == "backup-primary";
bool primaryRole = command is "serve-primary" or "check-primary" || backupPrimary;
bool journalRole = command is "serve-journal" or "check-journal";
bool check = command is "check-primary" or "check-journal";
bool recover = args.Length == 2 && args[0] == "recover-journal";
Settings settings;
if (proxy)
{
    settings = new(args[0], args[1], args[2], "127.0.0.1", ushort.Parse(args[3]), "", "");
}
else
{
    if (args.Length != (backupPrimary ? 3 : 2) || (command != "serve" && !recover && !primaryRole && !journalRole) ||
        !Path.IsPathFullyQualified(args[1]) || backupPrimary && !Path.IsPathFullyQualified(args[2]))
        throw new ArgumentException("Expected an absolute settings file and, for backup-primary, an absolute backup destination.");
    using var file = File.OpenRead(args[1]);
    long length = file.Length;
    if (length is < 1 or > 16384) throw new InvalidDataException("Invalid service configuration size.");
    byte[] configuration = new byte[(int)length];
    file.ReadExactly(configuration);
    if (file.ReadByte() != -1) throw new InvalidDataException("Authority configuration changed during read.");
    settings = JsonSerializer.Deserialize<Settings>(configuration, new JsonSerializerOptions
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    }) ?? throw new InvalidDataException("Missing authority configuration.");
    if (!recover && (!Path.IsPathFullyQualified(settings.CertificateFile) || !Path.IsPathFullyQualified(settings.PrivateKeyFile)))
        throw new InvalidDataException("Expected absolute certificate and private key paths.");
}

if (!recover && (settings.Port == 0 || !IPAddress.TryParse(settings.ListenAddress, out _)))
    throw new InvalidDataException("Invalid authority listen address.");
if (settings.JournalMode && settings.Journal is not null ||
    settings.RequireJournal && settings.Journal is null || recover && settings.Journal is null)
    throw new InvalidDataException("Invalid independent journal configuration.");
if (settings.JournalMode && settings.StateKeyFile is null)
    throw new InvalidDataException("The journal requires a dedicated state key.");

if (primaryRole && (!settings.RequireJournal || settings.JournalMode || settings.Journal is null) ||
    journalRole && (!settings.JournalMode || settings.RequireJournal || settings.Journal is not null))
    throw new InvalidDataException("The settings do not match the requested deployment role.");

using var journal = settings.Journal is { } link
    ? RemoteWorkspaceAuthority.FromDeployment(link.Endpoint, settings.Slot, link.SecretFile,
        link.CertificateSha256, link.NextCertificateSha256)
    : null;
using var certificate = proxy || recover || backupPrimary ? null :
    X509Certificate2.CreateFromPemFile(settings.CertificateFile, settings.PrivateKeyFile);
if (primaryRole || journalRole)
{
    if (!WorkspaceAuthorityProtocol.Digest(settings.Slot) || !Path.IsPathFullyQualified(settings.StateDirectory) ||
        !Directory.Exists(settings.StateDirectory) || settings.StateKeyFile is null ||
        IPAddress.IsLoopback(IPAddress.Parse(settings.ListenAddress)))
        throw new InvalidDataException("A two-node deployment requires an existing state directory, dedicated key and routable bind address.");

    var keyPaths = new[] { settings.SecretFile, settings.StateKeyFile, settings.PreviousSecretFile, settings.Journal?.SecretFile };
    var keys = new List<byte[]>();
    try
    {
        foreach (string? path in keyPaths)
        {
            if (path is null) continue;
            if (!Path.IsPathFullyQualified(path))
                throw new InvalidDataException("Deployment key paths must be absolute.");
            byte[] key = WorkspaceAuthorityProtocol.Secret(path);
            bool distinct = keys.All(prior => !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(prior, key));
            keys.Add(key);
            if (!distinct) throw new InvalidDataException("Deployment keys must be distinct.");
        }
    }
    finally
    {
        foreach (byte[] key in keys) System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
    }
}
if (check)
{
    Console.WriteLine(primaryRole ? "Primary deployment configuration accepted." : "Journal deployment configuration accepted.");
    return;
}

using var store = new AuthorityStore(settings.Slot, settings.StateDirectory, settings.SecretFile, false,
    settings.PreviousSecretFile, settings.StateKeyFile, journal: journal,
    journalMode: settings.JournalMode, recoverFromJournal: recover, serving: !recover && !backupPrimary,
    backupPrimary: backupPrimary);
if (recover) return;
if (backupPrimary)
{
    store.Export(args[2]);
    return;
}

var address = IPAddress.Parse(settings.ListenAddress);

var builder = WebApplication.CreateSlimBuilder();
builder.Configuration.Sources.Clear();
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = 4096;
    server.Limits.MaxConcurrentConnections = 64;
    server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
    server.Listen(address, settings.Port, listen =>
    {
        if (certificate is not null) listen.UseHttps(certificate);
    });
});
await using var app = builder.Build();
app.MapPost("/authority/", async (HttpContext context) =>
{
    var input = context.Request;
    if (input.ContentLength is not (> 32 and <= 4096)) return Results.BadRequest();
    var body = new byte[(int)input.ContentLength.Value];
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    timeout.CancelAfter(TimeSpan.FromSeconds(5));
    try
    {
        await input.Body.ReadExactlyAsync(body, timeout.Token);
        timeout.Token.ThrowIfCancellationRequested();
        byte[]? result = store.Exchange(body, timeout.Token);
        return result is null ? Results.Conflict() : Results.Bytes(result, "application/octet-stream");
    }
    catch (Exception error) when (error is InvalidDataException or JsonException or OperationCanceledException)
    {
        return Results.BadRequest();
    }
    catch (IOException)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});
await app.RunAsync();

internal sealed record Settings(string Slot, string StateDirectory, string SecretFile, string ListenAddress,
    ushort Port, string CertificateFile, string PrivateKeyFile, string? PreviousSecretFile = null, string? StateKeyFile = null,
    bool JournalMode = false, bool RequireJournal = false, JournalSettings? Journal = null);

internal sealed record JournalSettings(string Endpoint, string SecretFile, string CertificateSha256,
    string? NextCertificateSha256 = null);
