using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareBridge.WindowsCscGeneratorObservationAttestationV1;
using HardwareBridge.WindowsCscGeneratorObservationAttestationV2;

string fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "windows-csc-zero-output-v2");
byte[] fixtureBytes = File.ReadAllBytes(Path.Combine(fixture, "positive-attestation.json"));
byte[] fixturePinsBytes = File.ReadAllBytes(Path.Combine(fixture, "external-pins.json"));
byte[] fixtureKey = File.ReadAllBytes(Path.Combine(fixture, "trusted-public-key.pem"));
CheckSha(fixtureBytes, "06ab60104c842111067085374e1758c5dc00d3481e20cd854e333aa7a7f07b37");
CheckSha(fixturePinsBytes, "a6fbbeff35f1838a50644f1f9c19d1b37086db67e99dd0c45089f30a59955c58");
CheckSha(fixtureKey, "a012421905a112d7ccd060bb38bc1eb3932326e07ddbba81d4b342ab634a165e");

using (JsonDocument doc = JsonDocument.Parse(fixturePinsBytes))
{
    JsonElement root = doc.RootElement;
    CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 pins = ParsePins(root.GetProperty("pins"));
    string keyId = root.GetProperty("keyId").GetString()!;
    string keySha = root.GetProperty("trustedPublicKeySha256").GetString()!;
    DateTimeOffset now = DateTimeOffset.Parse("2026-12-08T08:35:00.0000000+00:00", System.Globalization.CultureInfo.InvariantCulture);
    if (!Read(fixtureBytes, pins, fixtureKey, keyId, keySha, now, out var result, out string error) ||
        result is not { VerificationStatus: "VerifiedObservationNotAdmitted", ZeroOutputScope: "AcceptedZeroOutputForPreObservationRequestAndOwnedSymbol" } ||
        result.PreObservationRequestSha256 != pins.PreObservationRequestSha256 ||
        result.ResolvedOwnedSymbolBindingSha256 != pins.ResolvedOwnedSymbolBindingSha256)
        throw new InvalidDataException("Shared Core/HB fixture failed: " + error);

    Reject(fixtureBytes, pins with { PreObservationRequestSha256 = Repeat('a') }, fixtureKey, keyId, keySha, now, "pre-observation request scope");
    Reject(fixtureBytes, pins with { ResolvedOwnedSymbolBindingSha256 = Repeat('b') }, fixtureKey, keyId, keySha, now, "owned-symbol scope");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { RunId = "other-run" } }, fixtureKey, keyId, keySha, now, "run scope");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { ProjectNodeId = "other-node" } }, fixtureKey, keyId, keySha, now, "project-node scope");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { ProjectCaptureSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "project-capture pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { CscInputCaptureSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "Csc invocation scope");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { AnalyzerCrosswalkSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "analyzer-crosswalk pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { DependencyClosureSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "dependency-closure pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { CscImageSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "Csc-image pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { LaunchProbeImageSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "probe-image pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { CscArgvSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "Csc-argv pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { CscResponseSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "Csc-response pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { LaunchObservationSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "launch-observation pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { GeneratedOutputReceiptSha256 = Repeat('b') } }, fixtureKey, keyId, keySha, now, "generated-output receipt pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { EmptyGeneratedOutputSetSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "empty-output-set pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { IsolationReceiptSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "isolation-receipt pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { DeclaredReadGrantSetSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "read-grant pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { DeclaredWriteGrantSetSha256 = Repeat('a') } }, fixtureKey, keyId, keySha, now, "write-grant pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { AppliedActiveProcessLimit = pins.InvocationPins.AppliedActiveProcessLimit + 1 } }, fixtureKey, keyId, keySha, now, "active-process budget pin");
    Reject(fixtureBytes, pins with { InvocationPins = pins.InvocationPins with { AppliedJobMemoryLimitBytes = pins.InvocationPins.AppliedJobMemoryLimitBytes + 1 } }, fixtureKey, keyId, keySha, now, "job-memory budget pin");

    byte[] badSignature = (byte[])fixtureBytes.Clone();
    badSignature[^4] = badSignature[^4] == (byte)'A' ? (byte)'B' : (byte)'A';
    RejectBytes(badSignature, pins, fixtureKey, keyId, keySha, now, "signature");
    RejectBytes(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixtureBytes).Replace(
        "windows-csc-generator-observation-attestation/v2", "windows-csc-generator-observation-attestation/v3", StringComparison.Ordinal)),
        pins, fixtureKey, keyId, keySha, now, "schema version");
    RejectBytes(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixtureBytes).Insert(1, "\"schema\":\"duplicate\",")),
        pins, fixtureKey, keyId, keySha, now, "duplicate property");
    RejectBytes(fixtureBytes.Concat(Encoding.UTF8.GetBytes(" ")).ToArray(), pins, fixtureKey, keyId, keySha, now, "canonical encoding");
    RejectBytes(fixtureBytes, pins, fixtureKey, keyId, "0".PadLeft(64, '0'), now, "trusted key hash");
}

using (ECDsa signer = ECDsa.Create(ECCurve.CreateFromFriendlyName("nistP256")))
{
    byte[] key = Encoding.UTF8.GetBytes(signer.ExportSubjectPublicKeyInfoPem());
    string keySha = Sha(key), keyId = "test-hb-v2";
    var valid = Base(keyId);
    CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 pins = Expected(valid);
    DateTimeOffset now = DateTimeOffset.Parse("2026-12-08T08:35:00Z", System.Globalization.CultureInfo.InvariantCulture);
    RejectSigned(valid with { IssuedUtc = "2026-12-08T08:00:00.0000000+00:00" }, "stale timestamp");
    RejectSigned(valid with { CscAnalyzerRowsCoverage = "Incomplete" }, "Csc crosswalk");
    RejectSigned(valid with { EvaluatedProjectAnalyzerCoverage = "Incomplete" }, "evaluated-project crosswalk");
    RejectSigned(valid with { DependencyClosureStatus = "NotEstablished" }, "dependency closure");
    RejectSigned(valid with { ProfileCleanupSucceeded = false }, "profile cleanup");
    RejectSigned(valid with { JobCleanupSucceeded = false }, "job cleanup");
    RejectSigned(valid with { AclCleanupSucceeded = false }, "ACL cleanup");
    RejectSigned(valid with { TimedOut = true }, "timeout");
    RejectSigned(valid with { Cancelled = true }, "cancelled execution");
    RejectSigned(valid with { ExitCode = 1 }, "nonzero exit");
    RejectSigned(valid with { GeneratedOutputFileCount = 1 }, "nonempty output");

    void RejectSigned(CSharpHlsWindowsCscGeneratorObservationAttestationV2 value, string label)
    {
        byte[] bytes = Sign(value, signer);
        RejectBytes(bytes, pins, key, keyId, keySha, now, label);
    }
}

Console.WriteLine("PASS shared Core V2 fixture and V2 signed refusal mutations; result remains VerifiedObservationNotAdmitted.");

static CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 ParsePins(JsonElement row)
{
    JsonElement p = row.GetProperty("invocationPins");
    var invocation = new CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1(
        p.GetProperty("runId").GetString()!, p.GetProperty("projectNodeId").GetString()!,
        p.GetProperty("projectCaptureSha256").GetString()!, p.GetProperty("cscInputCaptureSha256").GetString()!,
        p.GetProperty("analyzerCrosswalkSha256").GetString()!, p.GetProperty("dependencyClosureSha256").GetString()!,
        p.GetProperty("cscImageSha256").GetString()!, p.GetProperty("launchProbeImageSha256").GetString()!,
        p.GetProperty("cscArgvSha256").GetString()!, p.GetProperty("cscResponseSha256").GetString()!,
        p.GetProperty("launchObservationSha256").GetString()!, p.GetProperty("generatedOutputReceiptSha256").GetString()!,
        p.GetProperty("emptyGeneratedOutputSetSha256").GetString()!, p.GetProperty("isolationReceiptSha256").GetString()!,
        p.GetProperty("declaredReadGrantSetSha256").GetString()!, p.GetProperty("declaredWriteGrantSetSha256").GetString()!,
        p.GetProperty("appliedActiveProcessLimit").GetInt32(), p.GetProperty("appliedJobMemoryLimitBytes").GetInt64());
    return new(invocation, row.GetProperty("preObservationRequestSha256").GetString()!,
        row.GetProperty("resolvedOwnedSymbolBindingSha256").GetString()!);
}

static CSharpHlsWindowsCscGeneratorObservationAttestationV2 Base(string keyId) => new(
    CSharpHlsWindowsCscGeneratorObservationAttestationReaderV2.Schema, keyId, "fixture-run-003", "capture-root:fixture",
    Repeat('e'), Repeat('f'), Repeat('1'), Repeat('2'), Repeat('3'), "Complete", "Complete", "Complete",
    Repeat('4'), Repeat('5'), Repeat('6'), Repeat('7'), Repeat('8'), Repeat('9'), Repeat('a'),
    CSharpHlsWindowsCscGeneratorObservationAttestationReaderV2.EmptyOutputSetSha256, 0,
    1200, 1201, 134096846000000000, true, 0, false, false, Repeat('b'), Repeat('c'), Repeat('d'), 4,
    1_610_612_736, true, true, true, "2026-12-08T08:30:00.0000000+00:00", "pending");

static CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 Expected(CSharpHlsWindowsCscGeneratorObservationAttestationV2 v) => new(
    new(v.RunId, v.ProjectNodeId, v.ProjectCaptureSha256, v.CscInputCaptureSha256, v.AnalyzerCrosswalkSha256,
        v.DependencyClosureSha256, v.CscImageSha256, v.LaunchProbeImageSha256, v.CscArgvSha256, v.CscResponseSha256,
        v.LaunchObservationSha256, v.GeneratedOutputReceiptSha256,
        CSharpHlsWindowsCscGeneratorObservationAttestationReaderV2.EmptyOutputSetSha256,
        v.IsolationReceiptSha256, v.DeclaredReadGrantSetSha256, v.DeclaredWriteGrantSetSha256,
        v.AppliedActiveProcessLimit, v.AppliedJobMemoryLimitBytes), v.PreObservationRequestSha256, v.ResolvedOwnedSymbolBindingSha256);

static bool Read(byte[] bytes, CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 pins, byte[] key,
    string keyId, string keySha, DateTimeOffset now, out CSharpHlsWindowsCscGeneratorObservationResultV2? result, out string error) =>
    CSharpHlsWindowsCscGeneratorObservationAttestationReaderV2.TryReadAndVerify(bytes, pins, key, keyId, keySha, now, out result, out error);

static byte[] Sign(CSharpHlsWindowsCscGeneratorObservationAttestationV2 value, ECDsa signer)
{
    byte[] payload = CSharpHlsWindowsCscGeneratorObservationAttestationReaderV2.SerializeSigningPayloadCanonical(value);
    string signature = Convert.ToBase64String(signer.SignData(payload, HashAlgorithmName.SHA256,
        DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    return CSharpHlsWindowsCscGeneratorObservationAttestationReaderV2.SerializeCanonical(value with { SignatureBase64 = signature });
}

static void Reject(byte[] bytes, CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 pins, byte[] key,
    string keyId, string keySha, DateTimeOffset now, string label) => RejectBytes(bytes, pins, key, keyId, keySha, now, label);

static void RejectBytes(byte[] bytes, CSharpHlsWindowsCscGeneratorObservationExpectedPinsV2 pins, byte[] key,
    string keyId, string keySha, DateTimeOffset now, string label)
{
    if (Read(bytes, pins, key, keyId, keySha, now, out _, out _)) throw new InvalidDataException($"Accepted invalid {label}.");
}

static void CheckSha(byte[] bytes, string expected)
{
    if (Sha(bytes) != expected) throw new InvalidDataException("Shared Core V2 fixture byte pin mismatch.");
}

static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
static string Repeat(char c) => new(c, 64);
