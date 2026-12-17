using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;
using System.Net;
using System.Text.Json;
using static HybridCPU.Compiler.HardwareBridge.SourceSnapshot.WorkspaceAuthorityProtocol;

// One independently provisioned slot and credential per service instance.
// Bind only to loopback behind the deployment's HTTPS reverse proxy.
if (args.Length != 4 || !Digest(args[0]) || !Path.IsPathFullyQualified(args[1]) ||
    !Directory.Exists(args[1]) || !ushort.TryParse(args[3], out var port) || port == 0)
    throw new ArgumentException("Expected slot-sha256, private state directory, secret file and loopback port.");
string slot = args[0];
string path = Path.Combine(args[1], slot + ".head");
byte[] secret = Secret(args[2]);
using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
using var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/authority/");
listener.Start();
while (true)
{
    var context = await listener.GetContextAsync();
    using var response = context.Response;
    response.StatusCode = 400;
    try
    {
        var input = context.Request;
        if (input.HttpMethod != "POST" || input.ContentLength64 is <= 32 or > 4096) continue;
        var body = new byte[(int)input.ContentLength64];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await input.InputStream.ReadExactlyAsync(body, timeout.Token);
        var request = Verify<AuthorityRequest>(body, secret);
        if (request.Slot != slot || !Digest(request.Nonce)) continue;
        AuthorityHead? current;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is <= 32 or > 4096) throw new InvalidDataException();
            byte[] stored = new byte[(int)file.Length];
            file.ReadExactly(stored);
            current = Verify<AuthorityHead>(stored, secret);
            if (current.Generation <= 0 || !Digest(current.Digest)) throw new InvalidDataException();
        }
        catch (FileNotFoundException) { current = null; }
        if (request.Next is { } digest)
        {
            if (!Digest(digest) || current != request.Expected)
            {
                response.StatusCode = 409;
                continue;
            }
            var next = new AuthorityHead(checked((current?.Generation ?? 0) + 1), digest);
            string pending = path + ".pending";
            using (var output = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                output.Write(Sign(next, secret));
                output.Flush(true);
            }
            File.Move(pending, path, overwrite: current is not null);
            current = next;
        }
        byte[] result = Sign(new AuthorityReply(request, current), secret);
        response.StatusCode = 200;
        response.ContentLength64 = result.Length;
        await response.OutputStream.WriteAsync(result, timeout.Token);
    }
    catch (Exception error) when (error is IOException or InvalidDataException or JsonException or
        UnauthorizedAccessException or HttpListenerException or OperationCanceledException or OverflowException)
    {
        response.Abort();
    }
}
