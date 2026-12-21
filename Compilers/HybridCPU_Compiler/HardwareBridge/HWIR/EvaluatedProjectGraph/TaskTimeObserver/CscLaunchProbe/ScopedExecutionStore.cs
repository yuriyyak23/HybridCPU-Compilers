using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;
using Microsoft.Win32;

namespace HardwareBridge.CscLaunchProbe;

internal sealed partial class ScopedExecutionHost
{
    // Admin-provisioned REG_BINARY UTF-8. Never bootstrap these trust anchors
    // from a plan, project, arbitrary CLI path or a worker's environment.
    private sealed record Principals(string Schema, string IssuerSid, string HostSid, string BrokerSid,
        byte[] ControllerPublicKey, byte[] ObserverPublicKey, string HostAssemblySha256,
        CoreHlsDeploymentPinsV1 Deployment, string Inbox, string NonceRoot, string? WorkerSid = null);
    private readonly Principals roles;
    private sealed record Governance(string Schema, string BridgeCommit, string CoreCommit,
        string KeySha256, byte[] PublicKey, string StatementSha256, byte[] Statement, byte[] Signature);
    private readonly Governance governance;
    private readonly string governancePin;
    private readonly string? compilerWitnessKey;

    // Independent per-attempt provisioning, outside proposal and worker data.
    private static string? ReadCompilerWitnessKey(RegistryKey machine, Guid id)
    {
        using var root = machine.OpenSubKey(Policy) ?? throw Denied("Missing execution policy.");
        CheckRegistry(root);
        string name = "CompilerWitnessKeySha256." + id.ToString("D");
        var value = root.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null && !root.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
        if (value is not byte[] { Length: 32 } bytes || root.GetValueKind(name) != RegistryValueKind.Binary)
            throw Denied("Invalid compiler witness key pin.");
        return Convert.ToHexStringLower(bytes);
    }

    private static byte[] ReadGovernance(RegistryKey machine, Guid id)
    {
        using var root = machine.OpenSubKey(Policy) ?? throw Denied("Missing execution policy.");
        CheckRegistry(root);
        string name = "Deployment." + id.ToString("D");
        if (root.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is not byte[] { Length: > 0 and <= 65536 } data || root.GetValueKind(name) != RegistryValueKind.Binary)
            throw Denied("UnprotectedMasterRef: missing independent deployment approval.");
        if (root.GetValue("GovernanceKeySha256", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is not byte[] { Length: 32 } pin || root.GetValueKind("GovernanceKeySha256") != RegistryValueKind.Binary ||
            Convert.ToHexStringLower(pin) != Parse<Governance>(data).KeySha256)
            throw Denied("Missing or changed machine governance key pin.");
        return data;
    }

    private static Governance VerifyGovernance(byte[] data, Principals policy, Issued plan, CancellationToken token)
    {
        var approval = Parse<Governance>(data);
        if (approval.Schema != "hardwarebridge/machine-deployment/v1" ||
            approval.KeySha256 == Hash(policy.ControllerPublicKey) ||
            approval.PublicKey.Length is < 1 or > 1024 || !CanonicalKey(approval.PublicKey))
            throw Denied("Invalid independent deployment signer.");
        var reviewed = CoreHlsCaptureEngineV1.VerifyProtectedDeployment(plan.Challenge,
            approval.Statement, approval.StatementSha256, approval.KeySha256, approval.PublicKey, approval.Signature,
            approval.BridgeCommit, approval.CoreCommit, plan.ManifestSha256, token);
        if (reviewed.SelectionSha256 != plan.SelectionSha256 || reviewed.AppContainerSid != plan.AppContainerSid)
            throw Denied("Deployment approval differs from the selected execution.");
        return approval;
    }

    private CoreHlsCaptureEngineV1.InputLease LeaseInputs(CancellationToken token)
    {
        var lease = CoreHlsCaptureEngineV1.AcquireApprovedInputLease(issued.Challenge, governance.Statement,
            governance.StatementSha256, governance.KeySha256, governance.PublicKey, governance.Signature,
            governance.BridgeCommit, governance.CoreCommit, Read(issued.ManifestSha256, 2 * MiB, token),
            issued.ManifestSha256, issued.ExecutorPath, issued.ProbePath, issued.CompilerPath, token);
        try
        {
            if (compilerWitnessKey is not null) lease.RequireWitnessCompilerBundle(token);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
    private const string Attempts = Policy + @"\Attempts";
    private const string Spent = Policy + @"\Spent";

    private static void RequireLocal(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.GetFullPath(path) != path || path.AsSpan(2).Contains(':') || path.Any(char.IsControl) ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw Denied("Expected a canonical local machine path.");
    }

    private static bool Overlap(string a, string b)
    {
        static bool Within(string root, string path)
        {
            string rel = Path.GetRelativePath(root, path);
            return !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(@"..\", StringComparison.Ordinal);
        }
        return Within(a, b) || Within(b, a);
    }

    private static bool Admin(string sid) => sid is "S-1-5-18" or "S-1-5-32-544" or
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller

    private static bool CanonicalKey(byte[] bytes)
    {
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(bytes, out int used);
        return used == bytes.Length && key.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7" &&
            key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(bytes);
    }

    // Walk the underlying ACL, not just effective rights of this particular
    // caller. Reject unrecognised ACEs, null DACLs and indirect write grants.
    private static void CheckAcl(ObjectSecurity security, string? writer, int read, int write,
        bool allowWriterOwner = false, int inheritedWrite = 0, bool skipInheritedOnly = false,
        string? secondWriter = null)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.Owner is not { } owner || !Admin(owner.Value) && !(allowWriterOwner && owner.Value == writer) ||
            descriptor.DiscretionaryAcl is not { Count: > 0 } acl || !security.AreAccessRulesCanonical)
            throw Denied("Untrusted authority owner or missing or noncanonical DACL.");
        foreach (GenericAce ace in acl)
        {
            if (ace is not CommonAce rule || rule.IsCallback ||
                rule.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                throw Denied("Unsupported authority ACL entry.");
            if (rule.AceQualifier == AceQualifier.AccessDenied || Admin(rule.SecurityIdentifier.Value)) continue;
            bool childOnly = (rule.AceFlags & AceFlags.InheritOnly) != 0;
            if (skipInheritedOnly && childOnly) continue;
            int allowed = read;
            if (rule.SecurityIdentifier.Value == writer || rule.SecurityIdentifier.Value == secondWriter)
                allowed |= childOnly ? inheritedWrite : write;
            if ((rule.AccessMask & ~allowed) != 0)
                throw Denied("Unexpected write, deletion, ownership or ACL grant on execution storage.");
        }
    }

    private static void CheckRegistry(RegistryKey key, string? writer = null, bool leaf = false)
    {
        CheckAcl(key.GetAccessControl(), writer, (int)RegistryRights.ReadKey,
            (int)(leaf ? RegistryRights.SetValue : RegistryRights.CreateSubKey), leaf, (int)RegistryRights.SetValue);
    }

    private static Principals ReadPolicy(RegistryKey machine)
    {
        foreach (string path in new[] { @"SOFTWARE\CircuitWeave", @"SOFTWARE\CircuitWeave\HardwareBridge" })
        {
            using var ancestor = machine.OpenSubKey(path) ?? throw Denied("Missing machine authority ancestor.");
            CheckRegistry(ancestor);
        }
        using var root = machine.OpenSubKey(Policy) ?? throw Denied("Missing execution policy.");
        CheckRegistry(root);
        if (root.GetValue("Principals", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is not byte[] { Length: > 0 and <= 65536 } data ||
            root.GetValueKind("Principals") != RegistryValueKind.Binary)
            throw Denied("Missing execution principals.");
        var policy = Parse<Principals>(data);
        if (policy.Schema != "hardwarebridge/execution-principals/v2" || string.IsNullOrWhiteSpace(policy.WorkerSid))
            throw Denied("Scoped execution requires machine execution-principals/v2 with a pinned workerSid.");
        string[] sids = [policy.HostSid, policy.BrokerSid, policy.IssuerSid, policy.WorkerSid];
        if (!Pin(policy.HostAssemblySha256) || sids.Distinct(StringComparer.Ordinal).Count() != sids.Length ||
            sids.Any(s => Admin(s) || new SecurityIdentifier(s).Value != s) ||
            policy.ControllerPublicKey.Length is < 1 or > 1024 || policy.ObserverPublicKey.Length is < 1 or > 1024 ||
            !CanonicalKey(policy.ControllerPublicKey) || !CanonicalKey(policy.ObserverPublicKey) ||
            policy.ControllerPublicKey.AsSpan().SequenceEqual(policy.ObserverPublicKey))
            throw Denied("Invalid execution roles or trust anchors.");
        RequireLocal(policy.Inbox);
        RequireLocal(policy.NonceRoot);
        if (Overlap(policy.Inbox, policy.NonceRoot)) throw Denied("Issuer and nonce directories overlap.");
        using var attempts = machine.OpenSubKey(Attempts) ?? throw Denied("Missing attempt store.");
        using var spent = machine.OpenSubKey(Spent) ?? throw Denied("Missing nonce store.");
        CheckRegistry(attempts, policy.IssuerSid);
        CheckRegistry(spent, policy.BrokerSid);
        CheckNonceDirectory(policy);
        return policy;
    }

    private static void CheckNonceDirectory(Principals policy) =>
        CheckDirectory(policy.NonceRoot, policy.BrokerSid);

    private static void CheckDirectory(string path, string writer, string? secondWriter = null)
    {
        var root = new DirectoryInfo(path);
        if (root.Parent is null || new DriveInfo(root.Root.FullName).DriveFormat != "NTFS")
            throw Denied("Expected a dedicated local NTFS authority directory.");
        for (DirectoryInfo? current = root; current is not null; current = current.Parent)
        {
            if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw Denied("Missing or redirected authority directory.");
            if (current == root)
                CheckAcl(current.GetAccessControl(), writer,
                    (int)(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize),
                    (int)FileSystemRights.CreateFiles, secondWriter: secondWriter);
            else
            {
                // Parent writers must not be able to remove or replace the
                // protected directory, even if its own ACL forbids deletion.
                var safe = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize |
                    FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories;
                CheckAcl(current.GetAccessControl(), null, (int)safe, 0, skipInheritedOnly: true);
            }
        }
    }

    private void CheckKeys()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var current = ReadPolicy(machine);
        if (ReadCompilerWitnessKey(machine, issued.AttemptId) != compilerWitnessKey)
            throw Denied("Compiler witness key changed or revoked.");
        if (Hash(ReadGovernance(machine, issued.AttemptId)) != governancePin)
            throw Denied("Deployment approval changed or revoked.");
        if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(current, Wire), JsonSerializer.SerializeToElement(roles, Wire)))
            throw Denied("Machine execution policy changed.");
        CheckRegistry(attempt, roles.IssuerSid, true);
        CheckRegistry(ledger, roles.BrokerSid);
    }

    private static RegistryKey CreateAttempt(RegistryKey machine, Guid id)
    {
        using var parent = machine.OpenSubKey(Attempts, RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadKey | RegistryRights.CreateSubKey) ?? throw Denied("Missing attempt store.");
        return CreateOnce(parent, id.ToString("D"));
    }

    private static RegistryKey CreateOnce(RegistryKey parent, string name)
    {
        const int createdNew = 1, view64 = 0x0100;
        int result = RegCreateKeyExW(parent.Handle, name, 0, null, 0,
            (int)(RegistryRights.SetValue | RegistryRights.ReadKey) | view64, 0, out var key, out int disposition);
        try
        {
            if (result != 0 || disposition != createdNew || RegFlushKey(key) != 0)
                throw Denied("Authority record exists or cannot be durably reserved.");
            return RegistryKey.FromHandle(key, RegistryView.Registry64);
        }
        catch { key.Dispose(); throw; }
    }

    private string Marker => Path.Combine(roles.NonceRoot, issued.Challenge.NonceSha256 + ".reserved");

    private bool MarkerExists()
    {
        try { _ = File.GetAttributes(Marker); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private byte[] Reservation(string ticket) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = "hardwarebridge/execution-reservation/v1", issued.AttemptId,
            issued.Challenge.NonceSha256, issuedSha256 = issuedPin, leaseTicket = ticket
        }, Wire));

    // Broker-authored projection for the unprivileged worker. It never needs
    // the lease ticket or read access to the independent marker.
    private byte[] WorkerBinding(byte[] reservation) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = "hardwarebridge/execution-worker-binding/v1", issued.AttemptId,
            issued.WorkerSid, issuedSha256 = issuedPin, reservation
        }, Wire));

    private void CheckWorkerBinding(RegistryKey entry, byte[] reservation)
    {
        if (entry.GetValue("WorkerBinding") is not byte[] { Length: 32 } binding ||
            entry.GetValueKind("WorkerBinding") != RegistryValueKind.Binary ||
            !CryptographicOperations.FixedTimeEquals(binding, WorkerBinding(reservation)))
            throw Denied("Broker reservation differs from the issued attempt or worker.");
    }

    private FileStream CreateMarker()
    {
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(new SecurityIdentifier(roles.BrokerSid));
        void Grant(string sid, FileSystemRights rights) =>
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), rights, AccessControlType.Allow));
        Grant("S-1-5-18", FileSystemRights.FullControl);
        Grant("S-1-5-32-544", FileSystemRights.FullControl);
        // OWNER RIGHTS suppresses the implicit WRITE_DAC of the creator.
        Grant("S-1-3-4", FileSystemRights.ReadPermissions);
        Grant(roles.IssuerSid, FileSystemRights.Read);
        Grant(roles.HostSid, FileSystemRights.Read);
        // Local signers and their independent sources all call CheckReservation.
        // The protected marker does not inherit directory read permissions.
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var policy = machine.OpenSubKey(Policy) ?? throw Denied("Missing execution policy.");
        if (policy.GetValueNames().Contains("Signers", StringComparer.OrdinalIgnoreCase))
        {
            var signers = ReadSigners(machine, roles);
            foreach (var reader in new[] { signers.ControllerSid, signers.ObserverSid,
                         signers.ControlSourceSid, signers.WitnessSourceSid })
                Grant(reader, FileSystemRights.Read);
        }
        Grant(roles.BrokerSid, FileSystemRights.Read | FileSystemRights.WriteData);
        return new FileInfo(Marker).Create(FileMode.CreateNew,
            FileSystemRights.WriteData | FileSystemRights.Synchronize, FileShare.None, 4096,
            FileOptions.WriteThrough, acl);
    }

    private RegistryKey Reserve(string ticket)
    {
        CheckKeys();
        byte[] reservation = Reservation(ticket);
        // Never unlink a marker. A crash, incomplete write or loss of one
        // store retires this nonce. No ticket is released before both flushes.
        using (var marker = CreateMarker())
        {
            marker.Write(reservation);
            marker.Flush(true);
        }
        var entry = CreateOnce(ledger, issued.Challenge.NonceSha256);
        try
        {
            CheckRegistry(entry, roles.BrokerSid, true);
            entry.SetValue("Reservation", reservation, RegistryValueKind.Binary);
            entry.SetValue("WorkerBinding", WorkerBinding(reservation), RegistryValueKind.Binary);
            if (RegFlushKey(entry.Handle) != 0) throw Denied("Nonce reservation outcome uncertain.");
            CheckReservation(ticket);
            return entry;
        }
        catch { entry.Dispose(); throw; }
    }

    private void CheckReservation(string ticket, byte[]? commitment = null)
    {
        byte[] expected = Reservation(ticket);
        var marker = CoreHlsCaptureEngineV1.ReadAuthorityInput(Marker, 32, acl =>
        {
            if (!acl.AreAccessRulesProtected || acl.GetOwner(typeof(SecurityIdentifier))?.Value != roles.BrokerSid)
                throw Denied("Unexpected nonce marker owner or inheritance.");
            CheckAcl(acl, roles.BrokerSid, (int)(FileSystemRights.Read | FileSystemRights.Synchronize),
                (int)FileSystemRights.WriteData, true);
        });
        using var entry = ledger.OpenSubKey(issued.Challenge.NonceSha256) ?? throw Denied("Missing nonce reservation.");
        CheckRegistry(entry, roles.BrokerSid, true);
        var committed = entry.GetValue("Commitment", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        CheckWorkerBinding(entry, expected);
        if (entry.GetValueKind("Reservation") != RegistryValueKind.Binary ||
            entry.GetValue("Reservation") is not byte[] found || !found.AsSpan().SequenceEqual(expected) ||
            !marker.AsSpan().SequenceEqual(expected) ||
            (commitment is null ? entry.GetValueNames().Contains("Commitment", StringComparer.OrdinalIgnoreCase) :
                entry.GetValueKind("Commitment") != RegistryValueKind.Binary ||
                committed is not byte[] bytes || !bytes.AsSpan().SequenceEqual(commitment)))
            throw Denied("Conflicting, missing or already consumed reservation.");
    }
}
