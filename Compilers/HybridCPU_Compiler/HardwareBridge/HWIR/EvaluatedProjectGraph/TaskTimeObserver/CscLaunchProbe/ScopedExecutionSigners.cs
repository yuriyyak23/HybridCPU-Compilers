using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HardwareBridge.CscLaunchProbe;

internal sealed partial class ScopedExecutionHost
{
    // Separate machine policy for installations running the local signers.
    // The signer processes never provision keys, grant access or issue challenges.
    private sealed record Signers(string Schema, string ControllerSid, string ObserverSid,
        string ControllerKey, string ObserverKey, string ControlRoot, string ControlSourceSid,
        string WitnessRoot, string WitnessSourceSid);

    private sealed record Witness(string Schema, string IssuedSha256, string LeaseTicket,
        CoreHlsExecutionScopeV2 Scope, CoreHlsIntervalPinsV1 Interval, string ObservationSha256,
        string ObservationPinsSha256, string HbSnapshotSha256, string CompilerGraphSha256);

    private static Signers ReadSigners(RegistryKey machine, Principals roles)
    {
        using var root = machine.OpenSubKey(Policy) ?? throw Denied("Missing execution policy.");
        CheckRegistry(root);
        if (root.GetValue("Signers", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is not byte[] { Length: > 0 and <= 65536 } data ||
            root.GetValueKind("Signers") != RegistryValueKind.Binary)
            throw Denied("Missing local signer policy.");
        var s = Parse<Signers>(data);
        string[] ids = [roles.HostSid, roles.BrokerSid, roles.IssuerSid, s.ControllerSid, s.ObserverSid,
            s.ControlSourceSid, s.WitnessSourceSid, roles.WorkerSid!];
        if (s.Schema != "hardwarebridge/execution-signers/v1" || ids.Distinct().Count() != ids.Length ||
            ids.Any(id => Admin(id) || new SecurityIdentifier(id).Value != id) ||
            string.Equals(s.ControllerKey, s.ObserverKey, StringComparison.OrdinalIgnoreCase) ||
            new[] { s.ControllerKey, s.ObserverKey }.Any(k => k.Length is < 1 or > 128 ||
                k.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
            throw Denied("Invalid or conflicting signer identities.");
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.Groups is not { } groups || groups.Any(group => Admin(group.Value) || ids.Contains(group.Value)))
            throw Denied("Signing token has administrative or conflicting role membership.");
        foreach (var path in new[] { s.ControlRoot, s.WitnessRoot })
        {
            RequireLocal(path);
            if (Overlap(path, roles.Inbox) || Overlap(path, roles.NonceRoot))
                throw Denied("Signing input overlaps execution storage.");
        }
        if (Overlap(s.ControlRoot, s.WitnessRoot)) throw Denied("Signing sources overlap.");
        CheckDirectory(s.ControlRoot, s.ControlSourceSid);
        CheckDirectory(s.WitnessRoot, s.WitnessSourceSid);
        CheckDirectory(roles.Inbox, s.ControllerSid, s.ObserverSid);
        return s;
    }

    private static void RecheckSigners(RegistryKey machine, Principals roles, Signers signers)
    {
        if (ReadSigners(machine, roles) != signers ||
            !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(ReadPolicy(machine), Wire),
                JsonSerializer.SerializeToElement(roles, Wire)))
            throw Denied("Signer policy changed during approval.");
    }

    // Only the independently provisioned feed owner may deposit a document.
    // Hold the file against writes and rename throughout ACL and byte checks.
    private static byte[] Source(string path, string sourceSid, CancellationToken token)
    {
        return CoreHlsCaptureEngineV1.ReadAuthorityInput(path, 65536, acl =>
        {
            if (acl.GetOwner(typeof(SecurityIdentifier))?.Value != sourceSid)
                throw Denied("Signing input has the wrong owner.");
            CheckAcl(acl, sourceSid, (int)(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize),
                (int)(FileSystemRights.Write | FileSystemRights.Delete), true);
        }, token);
    }

    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NCryptGetProperty(SafeNCryptKeyHandle key, string property,
        [Out] byte[]? data, int length, out int used, int flags);

    private static void CheckSigningKey(CngKey key, string sid)
    {
        if (!key.IsMachineKey || key.IsEphemeral || key.Algorithm != CngAlgorithm.ECDsaP256 ||
            key.ExportPolicy != CngExportPolicies.None || key.KeyUsage != CngKeyUsages.Signing)
            throw Denied("Expected a non-exportable machine P-256 signing key.");
        using var handle = key.Handle;
        const int flags = 1 | 4; // OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION
        if (NCryptGetProperty(handle, "Security Descr", null, 0, out int length, flags) != 0 ||
            length is < 1 or > 65536) throw Denied("Unavailable signing key security descriptor.");
        byte[] raw = new byte[length];
        if (NCryptGetProperty(handle, "Security Descr", raw, length, out int used, flags) != 0 || used != length)
            throw Denied("Unstable signing key security descriptor.");
        var descriptor = new RawSecurityDescriptor(raw, 0);
        if (descriptor.Owner is not { } owner || !Admin(owner.Value) ||
            descriptor.DiscretionaryAcl is not { Count: > 0 } acl)
            throw Denied("Untrusted signing key owner or empty DACL.");
        bool granted = false;
        foreach (GenericAce ace in acl)
        {
            if (ace is not CommonAce rule || rule.IsCallback ||
                rule.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                throw Denied("Unsupported key ACE.");
            if (rule.AceQualifier == AceQualifier.AccessDenied || Admin(rule.SecurityIdentifier.Value)) continue;
            // Accept generic read or its mapped FILE_GENERIC_READ form only.
            if (rule.SecurityIdentifier.Value != sid || (rule.AccessMask & ~unchecked((int)0x80120089)) != 0 ||
                (rule.AceFlags & AceFlags.InheritOnly) != 0)
                throw Denied("Signing key grants access outside the designated role.");
            granted = true;
        }
        if (!granted) throw Denied("No role-specific signing grant.");
    }

    private static byte[] Sign(Signers s, Principals roles, bool observer, byte[] payload)
    {
        string sid = observer ? s.ObserverSid : s.ControllerSid;
        using var key = CngKey.Open(observer ? s.ObserverKey : s.ControllerKey,
            CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.MachineKey | CngKeyOpenOptions.Silent);
        CheckSigningKey(key, sid);
        using var signer = new ECDsaCng(key);
        if (!signer.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(
                observer ? roles.ObserverPublicKey : roles.ControllerPublicKey))
            throw Denied("Signing key differs from the deployment pin.");
        byte[] signature = signer.SignData(payload, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        CheckSigningKey(key, sid);
        if (observer) return signature;
        byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(new SignedInput(payload, signature), Wire);
        if (!ApprovedPayload(roles, envelope).AsSpan().SequenceEqual(payload))
            throw Denied("Controller envelope failed readback.");
        return envelope;
    }

    private static void Deliver(Principals roles, Signers s, bool observer, string path, byte[] content,
        Action validate, CancellationToken token)
    {
        WriteDocument(path, content, validate, observer ? s.ObserverSid : s.ControllerSid,
            observer ? [roles.IssuerSid] : [roles.IssuerSid, s.ControllerSid, s.ObserverSid, s.WitnessSourceSid, s.ControlSourceSid], token);
    }

    private static void WriteDocument(string path, byte[] content, Action validate, string owner, string[] readers,
        CancellationToken token, string? rawDigest = null)
    {
        token.ThrowIfCancellationRequested();
        if (rawDigest is not null && Path.GetFileName(path) != rawDigest)
            throw Denied("Telemetry destination differs from the content address.");
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(new SecurityIdentifier(owner));
        void Grant(string sid, FileSystemRights rights) =>
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), rights, AccessControlType.Allow));
        Grant("S-1-5-18", FileSystemRights.FullControl);
        Grant("S-1-5-32-544", FileSystemRights.FullControl);
        Grant("S-1-3-4", FileSystemRights.ReadPermissions);
        foreach (string reader in readers) Grant(reader, FileSystemRights.Read);
        Grant(owner, FileSystemRights.Read | FileSystemRights.WriteData | FileSystemRights.Delete);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var output = new FileInfo(temp).Create(FileMode.CreateNew,
                       FileSystemRights.WriteData | FileSystemRights.Synchronize, FileShare.None,
                       4096, FileOptions.WriteThrough, acl))
            {
                created = true;
                for (int offset = 0; offset < content.Length; offset += 65536)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(content.AsSpan(offset, Math.Min(65536, content.Length - offset)));
                }
                output.Flush(true);
            }
            validate();
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: false);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
        if (rawDigest is not null)
        {
            using var raw = CoreHlsCaptureEngineV1.OpenExecutionInput(Path.GetDirectoryName(path)!, rawDigest, token);
            if (raw.Length != content.Length || Convert.ToHexStringLower(SHA256.HashDataAsync(raw, token)
                    .GetAwaiter().GetResult()) != rawDigest)
                throw Denied("Published telemetry differs from its content address.");
        }
        else if (!CoreHlsCaptureEngineV1.ReadCaptureInput(path, content.Length, token).AsSpan().SequenceEqual(content))
            throw Denied("Published signing output differs from approved bytes.");
    }

    private static void SeparateData(Signers s, Issued data)
    {
        foreach (var root in new[] { data.Challenge.SourceRoot, data.RawRoot, data.EvidenceRoot })
            if (Overlap(root, s.ControlRoot) || Overlap(root, s.WitnessRoot))
                throw Denied("Execution data overlaps signing inputs.");
    }

    private static void SignPlan(RegistryKey machine, Principals roles, Signers s, Guid id, CancellationToken token)
    {
        string path = Path.Combine(s.ControlRoot, id.ToString("D") + ".plan.json");
        var payload = Source(path, s.ControlSourceSid, token);
        var plan = Parse<Plan>(payload);
        // A preflight lease validates inventory and images. Only the issuer
        // selects the actual challenge nonce after the signed plan is delivered.
        var data = Parse<Issued>(ProjectIssuance(roles, id, plan, new string('0', 64)));
        SeparateData(s, data);
        using var manifest = CoreHlsCaptureEngineV1.OpenExecutionInput(data.RawRoot, data.ManifestSha256, token);
        if (manifest.Length is < 1 or > 2 * MiB) throw Denied("Invalid manifest size.");
        byte[] bytes = new byte[(int)manifest.Length];
        manifest.ReadExactly(bytes);
        using var lease = CoreHlsCaptureEngineV1.AcquireInputLease(data.Challenge, bytes, data.ManifestSha256,
            data.ExecutorPath, data.ProbePath, data.CompilerPath, token);
        void Validate()
        {
            RecheckSigners(machine, roles, s);
            using var existing = machine.OpenSubKey(Attempts + @"\" + id.ToString("D"));
            if (existing is not null || !Source(path, s.ControlSourceSid, token).AsSpan().SequenceEqual(payload))
                throw Denied("Plan changed or attempt was already issued.");
            CoreHlsCaptureEngineV1.ValidateScopedChallenge(data.Challenge, data.AppContainerSid);
        }
        Validate();
        Deliver(roles, s, false, Inbox(roles, id, ".plan.json"), Sign(s, roles, false, payload), Validate, token);
        Report(new { status = "PlanSigned", attemptId = id, planSha256 = Hash(payload) });
    }

    private void SignExecution(RegistryKey machine, Signers s, bool observer, CancellationToken token)
    {
        SeparateData(s, issued);
        Guid id = issued.AttemptId;
        byte[] plan = ApprovedPayload(roles, AwaitInbox(".plan.json", 96 * 1024, token));
        if (Hash(ProjectIssuance(roles, id, Parse<Plan>(plan), issued.Challenge.NonceSha256)) != issuedPin)
            throw Denied("Challenge differs from the signed execution plan.");
        using var lease = CoreHlsCaptureEngineV1.AcquireInputLease(issued.Challenge,
            Read(issued.ManifestSha256, 2 * MiB, token), issued.ManifestSha256,
            issued.ExecutorPath, issued.ProbePath, issued.CompilerPath, token);
        Live(token);
        if (Value("Observed") is not null || Value("Decision") is not null || MarkerExists())
            throw Denied("Signing lease must precede the broker reservation.");
        Report(new { status = observer ? "ObserverReady" : "ControllerReady", attemptId = id, issuedSha256 = issuedPin });

        string path = Path.Combine(observer ? s.WitnessRoot : s.ControlRoot,
            id.ToString("D") + (observer ? ".witness.json" : ".observed.json"));
        string source = observer ? s.WitnessSourceSid : s.ControlSourceSid;
        while (true)
        {
            Live(token);
            try { _ = File.GetAttributes(path); break; }
            catch (FileNotFoundException) { token.WaitHandle.WaitOne(100); }
        }
        byte[] input = Source(path, source, token);
        Observed row;
        if (observer)
        {
            var witness = Parse<Witness>(input);
            var published = Await("Observed", token);
            if (!published.AsSpan().SequenceEqual(CreateObservation(token)))
                throw Denied("Issuer observation differs from the signed controller approval.");
            row = ReadObserved(published);
            var expected = new Witness("hardwarebridge/execution-witness/v1", issuedPin, row.LeaseTicket,
                    row.Scope, row.Interval, row.ObservationSha256, row.ObservationPinsSha256,
                    row.HbSnapshotSha256, row.CompilerGraphSha256);
            if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(witness, Wire),
                    JsonSerializer.SerializeToElement(expected, Wire)))
                throw Denied("Independent witness disagrees with the approved execution.");
        }
        else
        {
            row = ReadObserved(ProjectObservation(Parse<ObservationApproval>(input)));
        }
        var (evidence, statement) = Reconstruct(row, lease, token);
        void Validate()
        {
            Live(token);
            CheckKeys();
            RecheckSigners(machine, roles, s);
            CheckReservation(row.LeaseTicket);
            var current = Value("Observed");
            if (Value("Decision") is not null || (observer ? current is null || Hash(current) != observedPin : current is not null) ||
                !Source(path, source, token).AsSpan().SequenceEqual(input))
                throw Denied("Signing authorization changed or phase already completed.");
            Live(token);
        }
        Validate();
        var output = Sign(s, roles, observer, observer ? statement : input);
        if (observer) evidence.VerifyObserverSignature(roles.ObserverPublicKey, output, token);
        Deliver(roles, s, observer, Inbox(roles, id, observer ? ".sig" : ".observed.json"), output, Validate, token);
        Report(new { status = observer ? "StatementSigned" : "ObservationApproved",
            attemptId = id, statementSha256 = evidence.Sha256, admission = "NotAdmitted" });
    }
}
