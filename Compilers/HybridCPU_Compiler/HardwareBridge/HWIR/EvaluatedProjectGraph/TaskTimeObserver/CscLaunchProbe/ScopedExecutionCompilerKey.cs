using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace HardwareBridge.CscLaunchProbe;

internal sealed partial class ScopedExecutionHost
{
    // One observer-owned outbound instance per suspended child. Nothing from
    // the project selects the peer, supplies a key, or authorizes admission.
    private string KeyChannel(int pid, long created) =>
        FormattableString.Invariant($"{pipeName}.HC.v2.{pid}.{created}");

    private PipeSecurity KeyAcl(Signers signers)
    {
        var source = new SecurityIdentifier(signers.WitnessSourceSid);
        var acl = new PipeSecurity();
        acl.SetOwner(source);
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(source, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(new SecurityIdentifier(issued.WorkerSid),
            PipeAccessRights.Read | PipeAccessRights.ReadPermissions, AccessControlType.Allow));
        return acl;
    }

    private byte[] KeyFrame(byte[] reservation, int parent, long parentCreated, int child,
        long childCreated, ulong key)
    {
        if (key == 0 || compilerWitnessKey is null) throw Denied("Unbound HC process key.");
        byte[] frame = new byte[40];
        BinaryPrimitives.WriteUInt64LittleEndian(frame, key);
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = "hardwarebridge/hc-process-key/v2", issuedPin, governancePin, compilerWitnessKey,
            job = JobBinding(reservation, parent, parentCreated),
            workerBinding = WorkerBinding(reservation), parent, parentCreated, child, childCreated, key
        }, Wire), frame.AsSpan(8));
        return frame;
    }

    private ulong ReceiveCompilerKey(Signers signers, byte[] reservation, int pid, long created,
        CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var pipe = new NamedPipeClientStream(".", KeyChannel(pid, created),
            PipeAccessRights.Read | PipeAccessRights.ReadPermissions, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        pipe.ConnectAsync(limit.Token).GetAwaiter().GetResult();
        var actual = pipe.GetAccessControl();
        if (actual.GetOwner(typeof(SecurityIdentifier))?.Value != signers.WitnessSourceSid ||
            actual.GetSecurityDescriptorSddlForm(AccessControlSections.Access) !=
            KeyAcl(signers).GetSecurityDescriptorSddlForm(AccessControlSections.Access))
            throw Denied("Wrong HC channel owner or access rules.");
        using var observer = PinPeer(pipe, signers.WitnessSourceSid);
        byte[] frame = new byte[40];
        pipe.ReadExactlyAsync(frame, limit.Token).AsTask().GetAwaiter().GetResult();
        ulong key = BinaryPrimitives.ReadUInt64LittleEndian(frame);
        using var parent = Process.GetCurrentProcess();
        if (!GetProcessTimes(parent.SafeHandle, out long started, out _, out _, out _) ||
            !CryptographicOperations.FixedTimeEquals(frame, KeyFrame(reservation, parent.Id, started, pid, created, key)))
            throw Denied("HC process key differs from the original reservation or launch.");
        RequireLivePeer(observer);
        Live(limit.Token);
        return key;
    }

    private void OfferCompilerKey(RegistryKey machine, Signers signers, KernelEvents events,
        Process child, Sample sample, ulong key, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var pipe = NamedPipeServerStreamAcl.Create(KeyChannel(sample.ChildPid, sample.ChildCreated),
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            4096, 4096, KeyAcl(signers));
        pipe.WaitForConnectionAsync(limit.Token).GetAwaiter().GetResult();
        using var probe = PinPeer(pipe, issued.WorkerSid);
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int parent) || parent != sample.ParentPid ||
            !GetProcessTimes(probe, out long created, out _, out _, out _) || created != sample.ParentCreated)
            throw Denied("HC channel client differs from the live parent.");
        RecheckSigners(machine, roles, signers);
        CheckKeys();
        Live(limit.Token);
        using var entry = ledger.OpenSubKey(issued.Challenge.NonceSha256) ?? throw Denied("Missing HC reservation.");
        CheckRegistry(entry, roles.BrokerSid, true);
        if (entry.GetValue("Reservation") is not byte[] { Length: 32 } reservation ||
            entry.GetValueKind("Reservation") != RegistryValueKind.Binary ||
            entry.GetValueNames().Contains("Commitment", StringComparer.OrdinalIgnoreCase) ||
            Value("Observed") is not null || Value("Decision") is not null)
            throw Denied("Closed or missing HC reservation.");
        CheckWorkerBinding(entry, reservation);
        events.Check();
        if (Inspect(child) is not { } current || (current with { SeenUtc = sample.SeenUtc }) != sample ||
            !events.TryLiveKey(sample.ChildPid, parent, out ulong liveKey) || liveKey != key)
            throw Denied("HC process changed before key delivery.");
        RequireLivePeer(probe);
        RequireCompilerJob(JobBinding(reservation, parent, created), sample);
        int tid = RequirePrimaryThread(child);
        events.RegisterWitness(sample.ChildPid, tid, DateTimeOffset.UtcNow);
        byte[] frame = KeyFrame(reservation, parent, created, sample.ChildPid, sample.ChildCreated, key);
        pipe.WriteAsync(frame, limit.Token).AsTask().GetAwaiter().GetResult();
        // Keep the server endpoint queryable until the read-only client closes.
        // Unlike WaitForPipeDrain this wait is bounded by the challenge deadline.
        if (pipe.ReadAsync(new byte[1], limit.Token).AsTask().GetAwaiter().GetResult() != 0)
            throw Denied("Unexpected HC client payload.");
    }
}
