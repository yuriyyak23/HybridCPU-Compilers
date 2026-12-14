using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareBridge.WindowsCscGeneratorObservationAttestationV1;

const string FixtureHash = "1dc8fbaec64d03e83b87f0e8db7929402fe86e0cdef2bee27aabcd66a9c651a5";
const string PinsHash = "200a6c53dcd1d35b514c31cfed99c1b0c328619bb6c7625ec56885585c691850";
const string KeyHash = "697d873ded50ff03e312507c4db4043636be5f18dbb0ebd56ce877e56daeaa4a";

string fixtureRoot = Path.Combine(AppContext.BaseDirectory, "fixtures", "windows-csc-zero-output-v1");
byte[] fixture = File.ReadAllBytes(Path.Combine(fixtureRoot, "positive-attestation.json"));
byte[] pinsBytes = File.ReadAllBytes(Path.Combine(fixtureRoot, "external-pins.json"));
byte[] publicKeyPem = File.ReadAllBytes(Path.Combine(fixtureRoot, "trusted-public-key.pem"));
Require(Sha(fixture) == FixtureHash && Sha(pinsBytes) == PinsHash && Sha(publicKeyPem) == KeyHash,
    "Shared Core/HB fixture bytes differ from their external SHA-256 pins.");

(CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 fixturePins, string keyId, string keySha, DateTimeOffset now) = ReadPins(pinsBytes);
Require(CSharpHlsWindowsCscGeneratorObservationAttestationReaderV1.TryReadAndVerify(fixture, fixturePins,
        publicKeyPem, keyId, keySha, now, out CSharpHlsWindowsCscGeneratorObservationResultV1? verified, out string fixtureError),
    "Exact shared signed fixture refused: " + fixtureError);
Require(verified is { VerificationStatus: "VerifiedObservationNotAdmitted", ZeroOutputScope: "AcceptedZeroOutputForCapturedRootOnly" },
    "Successful reader result promoted beyond the captured-root diagnostic scope.");
Refuse(fixture, fixturePins with { RunId = "other-run" }, publicKeyPem, keyId, keySha, now, "external scope mismatch");
Refuse(fixture, fixturePins, publicKeyPem, keyId, R('0'), now, "invalid trusted-key pin");
byte[] privatePem = Encoding.UTF8.GetBytes("not a public key");
Refuse(fixture, fixturePins, privatePem, keyId, Sha(privatePem), now, "invalid trusted key");

using (JsonDocument fixtureDocument = JsonDocument.Parse(fixture))
{
    CSharpHlsWindowsCscGeneratorObservationAttestationV1 value =
        JsonSerializer.Deserialize<CSharpHlsWindowsCscGeneratorObservationAttestationV1>(fixtureDocument.RootElement.GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    byte[] unknownVersion = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixture).Replace(
        "windows-csc-generator-observation-attestation/v1", "windows-csc-generator-observation-attestation/v2", StringComparison.Ordinal));
    Refuse(unknownVersion, fixturePins, publicKeyPem, keyId, keySha, now, "unknown version");
    Refuse(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixture).Insert(1, "\"schema\":\"duplicate\",")),
        fixturePins, publicKeyPem, keyId, keySha, now, "duplicate JSON field");
    Refuse(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixture).Replace(
            "{\"schema\":", "{\"unreviewed\":true,\"schema\":", StringComparison.Ordinal)),
        fixturePins, publicKeyPem, keyId, keySha, now, "unknown JSON field");
    Refuse(Serialize(value with { SignatureBase64 = TamperSignature(value.SignatureBase64) }),
        fixturePins, publicKeyPem, keyId, keySha, now, "bad signature");
}

using ECDsa signer = ECDsa.Create(ECCurve.CreateFromFriendlyName("nistP256"));
byte[] generatedPublicKey = Encoding.UTF8.GetBytes(signer.ExportSubjectPublicKeyInfoPem());
string generatedKeySha = Sha(generatedPublicKey);
CSharpHlsWindowsCscGeneratorObservationAttestationV1 signedBase = CreateValidTestAttestation();
CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 signedPins = CreatePins(signedBase);
Refuse(Signed(signedBase with { TimedOut = true }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "timeout");
Refuse(Signed(signedBase with { Cancelled = true }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "cancellation");
Refuse(Signed(signedBase with { ExitCode = 1 }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "nonzero exit");
Refuse(Signed(signedBase with { GeneratedOutputFileCount = 1 }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "nonempty output");
Refuse(Signed(signedBase with { DependencyClosureStatus = "NotEstablished" }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "incomplete dependency closure");
Refuse(Signed(signedBase with { CscAnalyzerRowsCoverage = "Incomplete" }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "incomplete Csc analyzer coverage");
Refuse(Signed(signedBase with { EvaluatedProjectAnalyzerCoverage = "Incomplete" }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "incomplete project analyzer coverage");
Refuse(Signed(signedBase with { ProfileCleanupSucceeded = false }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "profile cleanup");
Refuse(Signed(signedBase with { JobCleanupSucceeded = false }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "job cleanup");
Refuse(Signed(signedBase with { AclCleanupSucceeded = false }), signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "ACL cleanup");
Refuse(Signed(signedBase with { IssuedUtc = "2026-12-08T08:00:00.0000000+00:00" }),
    signedPins, generatedPublicKey, signedBase.KeyId, generatedKeySha, now, "stale time");

Console.WriteLine("PASS HB zero-output attestation reader: shared signature and scope verified; signature, schema, freshness, outcome, closure and cleanup refusals passed; result remains VerifiedObservationNotAdmitted.");
return 0;

CSharpHlsWindowsCscGeneratorObservationAttestationV1 CreateValidTestAttestation() => new(
    CSharpHlsWindowsCscGeneratorObservationAttestationReaderV1.Schema, "hb-test-key-v1", "hb-fixture-run", "node:root",
    R('1'), R('2'), R('3'), "Complete", "Complete", "Complete", R('4'),
    R('5'), R('6'), R('7'), R('8'), R('9'), R('a'),
    CSharpHlsWindowsCscGeneratorObservationAttestationReaderV1.EmptyOutputSetSha256, 0, 100, 101,
    134096846000000000, true, 0, false, false, R('b'), R('c'), R('d'),
    4, 1_610_612_736, true, true, true, "2026-12-08T08:30:00.0000000+00:00", "test-signature");

CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 CreatePins(CSharpHlsWindowsCscGeneratorObservationAttestationV1 value) => new(
    value.RunId, value.ProjectNodeId, value.ProjectCaptureSha256, value.CscInputCaptureSha256,
    value.AnalyzerCrosswalkSha256, value.DependencyClosureSha256, value.CscImageSha256,
    value.LaunchProbeImageSha256, value.CscArgvSha256, value.CscResponseSha256,
    value.LaunchObservationSha256, value.GeneratedOutputReceiptSha256, value.GeneratedOutputSetSha256,
    value.IsolationReceiptSha256, value.DeclaredReadGrantSetSha256, value.DeclaredWriteGrantSetSha256,
    value.AppliedActiveProcessLimit, value.AppliedJobMemoryLimitBytes);

byte[] Signed(CSharpHlsWindowsCscGeneratorObservationAttestationV1 value)
{
    byte[] payload = CSharpHlsWindowsCscGeneratorObservationAttestationReaderV1.SerializeSigningPayloadCanonical(value);
    string signature = Convert.ToBase64String(signer.SignData(payload, HashAlgorithmName.SHA256,
        DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    return Serialize(value with { SignatureBase64 = signature });
}

byte[] Serialize(CSharpHlsWindowsCscGeneratorObservationAttestationV1 value) =>
    CSharpHlsWindowsCscGeneratorObservationAttestationReaderV1.SerializeCanonical(value);

static (CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 Pins, string KeyId, string KeySha, DateTimeOffset Now) ReadPins(byte[] bytes)
{
    using JsonDocument document = JsonDocument.Parse(bytes);
    JsonElement root = document.RootElement, row = root.GetProperty("pins");
    var pins = new CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1(
        row.GetProperty("runId").GetString()!, row.GetProperty("projectNodeId").GetString()!,
        row.GetProperty("projectCaptureSha256").GetString()!, row.GetProperty("cscInputCaptureSha256").GetString()!,
        row.GetProperty("analyzerCrosswalkSha256").GetString()!, row.GetProperty("dependencyClosureSha256").GetString()!,
        row.GetProperty("cscImageSha256").GetString()!, row.GetProperty("launchProbeImageSha256").GetString()!,
        row.GetProperty("cscArgvSha256").GetString()!, row.GetProperty("cscResponseSha256").GetString()!,
        row.GetProperty("launchObservationSha256").GetString()!, row.GetProperty("generatedOutputReceiptSha256").GetString()!,
        row.GetProperty("emptyGeneratedOutputSetSha256").GetString()!, row.GetProperty("isolationReceiptSha256").GetString()!,
        row.GetProperty("declaredReadGrantSetSha256").GetString()!, row.GetProperty("declaredWriteGrantSetSha256").GetString()!,
        row.GetProperty("appliedActiveProcessLimit").GetInt32(), row.GetProperty("appliedJobMemoryLimitBytes").GetInt64());
    return (pins, root.GetProperty("keyId").GetString()!, root.GetProperty("trustedPublicKeySha256").GetString()!,
        DateTimeOffset.Parse("2026-12-08T08:35:00.0000000+00:00", System.Globalization.CultureInfo.InvariantCulture));
}

void Refuse(byte[] bytes, CSharpHlsWindowsCscGeneratorObservationExpectedPinsV1 pins,
    byte[] key, string keyId, string keySha, DateTimeOffset at, string label)
{
    if (CSharpHlsWindowsCscGeneratorObservationAttestationReaderV1.TryReadAndVerify(bytes, pins, key, keyId, keySha, at,
            out CSharpHlsWindowsCscGeneratorObservationResultV1? result, out _) || result is not null)
        throw new InvalidDataException("Reader accepted " + label + " or returned a result on refusal.");
}

static string TamperSignature(string signature)
{
    byte[] bytes = Convert.FromBase64String(signature);
    bytes[0] ^= 0x80;
    return Convert.ToBase64String(bytes);
}

static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
static string R(char value) => new(value, 64);
static void Require(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
