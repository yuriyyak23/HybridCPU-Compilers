using System.Security.Cryptography;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;

namespace HardwareBridge.CscLaunchProbe;

internal sealed partial class ScopedExecutionHost
{
    // Only public keys are deployed. The controller signs the exact UTF-8 plan
    // and observation payloads. The observer separately signs the HB statement.
    // Inbox files are installed by rename under the lowercase D-format attempt ID.
    private sealed record SignedInput(byte[] Payload, byte[] Signature);
    private sealed record Plan(string Schema, Guid AttemptId, string BuildRunId, DateTimeOffset StartUtc,
        DateTimeOffset EndUtc, string ExecutorSha256, string ProbeSha256, string CompilerSha256,
        string EnvironmentSha256, string BaselineSha256, string Owner, string SourceRoot,
        string SessionSha256, string SelectionSha256, string AppContainerSid, string ManifestSha256,
        string ExecutorPath, string ProbePath, string CompilerPath, string RawRoot, string EvidenceRoot);

    private sealed record ObservationApproval(string Schema, Guid AttemptId, string IssuedSha256,
        string LeaseTicket, CoreHlsIntervalPinsV1 Interval, string SemanticContextSha256,
        string CaptureSha256, string LogSha256, string TargetReceiptSha256, string ResponseSha256,
        string ObservationSha256, string ObservationPinsSha256, string? ReferencedNodesSha256,
        string EvaluationSha256, string ExactEvaluationSha256, string RequestSha256,
        string CoreSnapshotSha256, string CaptureReceiptSha256, string HbSnapshotSha256, string CompilerGraphSha256);

    private byte[] CreateObservation(CancellationToken token)
    {
        return ProjectObservation(Parse<ObservationApproval>(ApprovedPayload(roles, AwaitInbox(".observed.json", 96 * 1024, token))));
    }

    private byte[] ProjectObservation(ObservationApproval pins)
    {
        if (pins.Schema != "hardwarebridge/execution-observation-approval/v1" ||
            pins.AttemptId != issued.AttemptId || pins.IssuedSha256 != issuedPin)
            throw Denied("Controller approved a different issuance.");
        var scope = new CoreHlsExecutionScopeV2(issued.AttemptId, issued.SessionSha256,
            issued.SelectionSha256, pins.RequestSha256, pins.CoreSnapshotSha256, issued.AppContainerSid);
        return JsonSerializer.SerializeToUtf8Bytes(new Observed("hardwarebridge/execution-observations/v1",
            issuedPin, pins.LeaseTicket, scope, pins.Interval, pins.SemanticContextSha256,
            pins.CaptureSha256, pins.LogSha256, pins.TargetReceiptSha256, pins.ResponseSha256,
            pins.ObservationSha256, pins.ObservationPinsSha256, pins.ReferencedNodesSha256,
            pins.EvaluationSha256, pins.ExactEvaluationSha256, pins.CaptureReceiptSha256,
            pins.HbSnapshotSha256, pins.CompilerGraphSha256), Wire);
    }

    private static byte[] ApprovedPayload(Principals policy, byte[] envelope)
    {
        var input = Parse<SignedInput>(envelope);
        if (input.Payload.Length is < 1 or > 65536 || input.Signature.Length != 64)
            throw Denied("Invalid signed controller document.");
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(policy.ControllerPublicKey, out int used);
        if (used != policy.ControllerPublicKey.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            !key.VerifyData(input.Payload, input.Signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw Denied("Execution controller signature differs from machine approval.");
        return input.Payload;
    }

    private static string Inbox(Principals policy, Guid id, string suffix) =>
        Path.Combine(policy.Inbox, id.ToString("D") + suffix);

    private static byte[] CreateIssuance(Principals policy, Guid id, CancellationToken token)
    {
        var plan = Parse<Plan>(ApprovedPayload(policy, CoreHlsCaptureEngineV1.ReadCaptureInput(
            Inbox(policy, id, ".plan.json"), 96 * 1024, token)));
        return ProjectIssuance(policy, id, plan, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
    }

    private static byte[] ProjectIssuance(Principals policy, Guid id, Plan plan, string nonce)
    {
        if (plan.Schema != "hardwarebridge/execution-plan/v1" || plan.AttemptId != id ||
            !Pin(plan.SessionSha256) || !Pin(plan.SelectionSha256) || !Pin(plan.ManifestSha256))
            throw Denied("Invalid signed execution plan.");
        var challenge = new CoreHlsExecutionChallengeV1(plan.BuildRunId,
            nonce, plan.StartUtc, plan.EndUtc,
            plan.ExecutorSha256, plan.ProbeSha256, plan.CompilerSha256, Hash(policy.ObserverPublicKey),
            plan.EnvironmentSha256, plan.BaselineSha256, plan.Owner, plan.SourceRoot, policy.Deployment);
        CoreHlsCaptureEngineV1.ValidateScopedChallenge(challenge, plan.AppContainerSid);
        foreach (var path in new[] { plan.RawRoot, plan.SourceRoot, plan.EvidenceRoot,
                     plan.ExecutorPath, plan.ProbePath, plan.CompilerPath })
            RequireLocal(path);
        foreach (var root in new[] { plan.RawRoot, plan.EvidenceRoot, plan.SourceRoot })
            if (Overlap(root, policy.NonceRoot) || Overlap(root, policy.Inbox))
                throw Denied("Execution data overlaps issuer or nonce storage.");
        if (Overlap(plan.EvidenceRoot, plan.SourceRoot) || Overlap(plan.EvidenceRoot, plan.RawRoot) ||
            Overlap(plan.RawRoot, plan.SourceRoot))
            throw Denied("Raw and evidence outputs must be disjoint from each other and the source tree.");
        return JsonSerializer.SerializeToUtf8Bytes(new Issued("hardwarebridge/execution-issuance/v2", id,
            policy.HostSid, policy.BrokerSid, policy.HostAssemblySha256, challenge, plan.SessionSha256,
            plan.SelectionSha256, plan.AppContainerSid, policy.ObserverPublicKey, plan.ManifestSha256,
            plan.ExecutorPath, plan.ProbePath, plan.CompilerPath, plan.RawRoot, plan.EvidenceRoot, policy.WorkerSid!), Wire);
    }

    private byte[] AwaitInbox(string suffix, int limit, CancellationToken token)
    {
        string path = Inbox(roles, issued.AttemptId, suffix);
        while (true)
        {
            Live(token);
            try { _ = File.GetAttributes(path); }
            catch (FileNotFoundException) { token.WaitHandle.WaitOne(100); continue; }
            return CoreHlsCaptureEngineV1.ReadCaptureInput(path, limit, token);
        }
    }

    private void Publish(string name, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckKeys();
        if (bytes.Length is < 1 or > 65536 || Value(name) is not null)
            throw Denied("Invalid or already published issuer phase.");
        // Only the creator of the new attempt key may publish. No resumption
        // after lost writes: an abandoned attempt requires fresh approval.
        attempt.SetValue(name, bytes, Microsoft.Win32.RegistryValueKind.Binary);
        if (RegFlushKey(attempt.Handle) != 0 || Value(name) is not { } actual || !actual.AsSpan().SequenceEqual(bytes))
            throw Denied("Issuer phase outcome is uncertain. Retire this attempt.");
    }

    private void Issue(byte[] issuance, CancellationToken token)
    {
        // The issuer holds its own lease before either worker can start, and
        // reconstructs the statement independently of the capture process.
        using var lease = CoreHlsCaptureEngineV1.AcquireInputLease(issued.Challenge,
            Read(issued.ManifestSha256, 2 * MiB, token), issued.ManifestSha256,
            issued.ExecutorPath, issued.ProbePath, issued.CompilerPath, token);
        Publish("Issued", issuance, token);
        Report(new { status = "Issued", issued.AttemptId, issuedSha256 = issuedPin, issued.Challenge.NonceSha256 });

        byte[] approved = CreateObservation(token);
        var row = ReadObserved(approved);
        var (evidence, bytes) = Reconstruct(row, lease, token);
        Publish("Observed", approved, token);
        Report(new { status = "Observed", issued.AttemptId, observedSha256 = observedPin,
            statementSha256 = evidence.Sha256, statementBase64 = bytes });

        byte[] signature = AwaitInbox(".sig", 64, token);
        evidence.VerifyObserverSignature(issued.ObserverPublicKey, signature, token);
        var decision = new Decision("hardwarebridge/execution-decision/v1", observedPin!,
            evidence.Sha256, signature, true);
        Live(token);
        if (Value("Observed") is not { } current || Hash(current) != observedPin)
            throw Denied("Observed inputs were revoked before signing.");
        CheckReservation(row.LeaseTicket);
        Publish("Decision", JsonSerializer.SerializeToUtf8Bytes(decision, Wire), token);
        Report(new { status = "Decision", issued.AttemptId, statementSha256 = evidence.Sha256,
            admission = "NotAdmitted" });
    }

    private (CoreHlsExecutionEvidenceV1 Evidence, byte[] Bytes) Reconstruct(Observed row,
        CoreHlsCaptureEngineV1.InputLease lease, CancellationToken token)
    {
        CheckReservation(row.LeaseTicket);
        using var engine = new CoreHlsCaptureEngineV1();
        var request = Bind(engine, row, token);
        try
        {
            if (request.ExportCaptureBindingReceipt().Sha256 != row.CaptureReceiptSha256)
                throw new InvalidDataException("CWHLS3001: reconstructed receipt differs from approval.");
            CoreHlsCaptureEngineV1.ReviewScopedEvaluation(issued.EvidenceRoot, row.ExactEvaluationSha256, lease, token);
            var evidence = engine.PrepareScopedExecutionEvidence(request, Read(row.EvaluationSha256, 64 * MiB, token),
                row.EvaluationSha256, issued.ManifestSha256, row.Scope.RequestSha256, issued.Challenge,
                row.Interval, row.Scope, lease, (digest, ct) =>
                    CoreHlsCaptureEngineV1.OpenExecutionInput(issued.RawRoot, digest, ct), token);
            using var statement = evidence.OpenStatement();
            if (statement.Length is < 1 or > MiB) throw Denied("Invalid statement length.");
            byte[] bytes = new byte[checked((int)statement.Length)];
            statement.ReadExactly(bytes);
            CheckStatement(bytes, row);
            Live(token);
            CheckReservation(row.LeaseTicket);
            return (evidence, bytes);
        }
        finally { engine.Release(request.Run); }
    }
}
