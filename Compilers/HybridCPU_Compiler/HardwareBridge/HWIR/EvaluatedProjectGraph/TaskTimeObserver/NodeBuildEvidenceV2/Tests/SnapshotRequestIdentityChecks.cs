using System.Collections.Immutable;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class SnapshotRequestIdentityChecks
{
    private const int MaxRequestIdLength = 128;

    public static void Run()
    {
        byte[] mutableSource = [0x43, 0x57, 0x48, 0x42, 0x02, 0x01];
        byte[] originalBytes = mutableSource.ToArray();
        FrozenSnapshot snapshot = FrozenSnapshot.Capture(mutableSource);
        string snapshotSha = Sha(originalBytes);
        mutableSource[0] ^= 0xff;
        Require(snapshot.Sha256 == snapshotSha && snapshot.Bytes.AsSpan().SequenceEqual(originalBytes),
            "freezing aliased or mutated the caller's snapshot bytes");

        var requestIds = new Dictionary<string, RequestSnapshotBinding>(StringComparer.Ordinal);
        var captureRunIds = new HashSet<string>(StringComparer.Ordinal);
        RequestSnapshotBinding first = Bind("diagnostic-run-001", "diagnostic-request-001", snapshot, snapshotSha, requestIds, captureRunIds);
        RequestSnapshotBinding second = Bind("diagnostic-run-002", "diagnostic-request-002", snapshot, snapshotSha, requestIds, captureRunIds);
        Require(ReferenceEquals(first.Snapshot, second.Snapshot) && first.RequestId != second.RequestId &&
            first.CaptureRunId != second.CaptureRunId &&
            first.SnapshotSha256 == second.SnapshotSha256 && first.SnapshotByteLength == second.SnapshotByteLength &&
            first.SnapshotSha256 == snapshotSha && first.SnapshotByteLength == originalBytes.Length &&
            first.RequestSha256 != second.RequestSha256 && first.RequestSha256 == RequestSha(first.CaptureRunId, first.RequestId, snapshotSha, originalBytes.Length) &&
            second.RequestSha256 == RequestSha(second.CaptureRunId, second.RequestId, snapshotSha, originalBytes.Length),
            "one frozen snapshot did not retain distinct fresh-run/request identities and exact request/snapshot pins");
        ValidateBinding(first, requestIds);
        ValidateBinding(second, requestIds);

        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(first);
        RequestSnapshotBinding? roundTrip = JsonSerializer.Deserialize<RequestSnapshotBinding>(serialized);
        Require(roundTrip is not null && roundTrip.CaptureRunId == first.CaptureRunId &&
            roundTrip.RequestId == first.RequestId && roundTrip.SnapshotSha256 == first.SnapshotSha256 &&
            roundTrip.SnapshotByteLength == first.SnapshotByteLength && roundTrip.RequestSha256 == first.RequestSha256 &&
            roundTrip.Snapshot.Bytes.AsSpan().SequenceEqual(first.Snapshot.Bytes.AsSpan()),
            "request/snapshot binding JSON round-trip changed identity or exact snapshot bytes");
        ValidateBinding(roundTrip!, requestIds);

        FrozenSnapshot otherSnapshot = FrozenSnapshot.Capture([0x99, 0x98]);
        ExpectRefusal("request identity rebound to different snapshot digest",
            () => Bind(first.CaptureRunId, first.RequestId, otherSnapshot, otherSnapshot.Sha256, requestIds, captureRunIds),
            "already bound to another snapshot digest");
        ExpectRefusal("mismatched expected snapshot SHA",
            () => Bind("diagnostic-run-003", "diagnostic-request-003", snapshot, new string('0', 64), requestIds, captureRunIds),
            "expected digest");
        ExpectRefusal("duplicate request identity for same snapshot",
            () => Bind(first.CaptureRunId, first.RequestId, snapshot, snapshotSha, requestIds, captureRunIds),
            "already bound to this snapshot");
        ExpectRefusal("duplicate capture RunId",
            () => Bind(first.CaptureRunId, "diagnostic-request-003", snapshot, snapshotSha, requestIds, captureRunIds),
            "Capture RunId was already used");
        ExpectRefusal("stale fresh-run request digest",
            () => ValidateBinding(first with { RequestSha256 = new string('0', 64) }, requestIds),
            "request digest");
        ExpectRefusal("cross-run request relabel",
            () => ValidateBinding(first with
                { CaptureRunId = "diagnostic-run-foreign", RequestSha256 = RequestSha("diagnostic-run-foreign", first.RequestId, first.SnapshotSha256, first.SnapshotByteLength) },
                requestIds),
            "not bound to this identity");
        ExpectRefusal("stale capture-run identity digest",
            () => ValidateBinding(second with { CaptureRunId = "diagnostic-run-stale" }, requestIds),
            "request digest");
        ExpectRefusal("request identity rebound by record mutation",
            () => ValidateBinding(first with
                { RequestId = "diagnostic-request-foreign", RequestSha256 = RequestSha(first.CaptureRunId, "diagnostic-request-foreign", first.SnapshotSha256, first.SnapshotByteLength) },
                requestIds),
            "not bound to this identity");
        ExpectRefusal("snapshot length mutation",
            () => ValidateBinding(second with { SnapshotByteLength = second.SnapshotByteLength + 1 }, requestIds),
            "snapshot byte length");
        ExpectRefusal("malformed UTF-16 request identity",
            () => Bind("diagnostic-run-004", "diagnostic-request-\ud800", snapshot, snapshotSha, requestIds, captureRunIds),
            "canonical ASCII token");
        ExpectRefusal("oversized request identity",
            () => Bind("diagnostic-run-005", new string('r', MaxRequestIdLength + 1), snapshot, snapshotSha, requestIds, captureRunIds),
            "canonical ASCII token");
        ExpectRefusal("malformed capture-run identity",
            () => Bind("diagnostic-run-\ud800", "diagnostic-request-006", snapshot, snapshotSha, requestIds, captureRunIds),
            "canonical ASCII token");
        Require(first.Snapshot.Bytes.AsSpan().SequenceEqual(originalBytes),
            "refusal paths changed the frozen snapshot");

        Console.WriteLine("DiagnosticOnly snapshot/request identity fixture PASS; sameImmutableSnapshot=true; " +
            "distinctCaptureRuns=2; distinctRequestIds=2; requestShaBindsRunAndRequest=true; snapshotShaAndLengthPinned=true; serializationRoundTrip=true; duplicateRunIdRefused=true; maxTokenLength=128; refusalCases=12; " +
            "admission=NotAdmitted; realCscChildExitConsumption=NotEstablished.");

        void ExpectRefusal(string label, Action attempt, string expectedMessage)
        {
            bool refused = false;
            try
            {
                attempt();
            }
            catch (InvalidDataException error) when (error.Message.Contains(expectedMessage, StringComparison.Ordinal))
            {
                refused = true;
            }
            Require(refused, "unsafe request/snapshot binding accepted: " + label);
        }
    }

    private static RequestSnapshotBinding Bind(string captureRunId, string requestId, FrozenSnapshot snapshot,
        string expectedSnapshotSha256, Dictionary<string, RequestSnapshotBinding> requestBindings,
        HashSet<string> captureRunIds)
    {
        if (!IsCanonicalRequestId(captureRunId) || !IsCanonicalRequestId(requestId))
            throw new InvalidDataException("Request identity is not a canonical ASCII token.");
        if (snapshot.Bytes.IsDefaultOrEmpty || Sha(snapshot.Bytes.AsSpan()) != snapshot.Sha256 ||
            expectedSnapshotSha256 != snapshot.Sha256)
            throw new InvalidDataException("Snapshot bytes or expected digest do not match the frozen snapshot.");
        if (requestBindings.TryGetValue(requestId, out RequestSnapshotBinding? existing))
            throw new InvalidDataException(existing.SnapshotSha256 == snapshot.Sha256
                ? "Request identity was already bound to this snapshot."
                : "Request identity was already bound to another snapshot digest.");
        if (captureRunIds.Contains(captureRunId))
            throw new InvalidDataException("Capture RunId was already used.");
        var binding = new RequestSnapshotBinding(captureRunId, requestId, snapshot, snapshot.Sha256,
            snapshot.Bytes.Length, RequestSha(captureRunId, requestId, snapshot.Sha256, snapshot.Bytes.Length));
        requestBindings.Add(requestId, binding);
        captureRunIds.Add(captureRunId);
        return binding;
    }

    private static void ValidateBinding(RequestSnapshotBinding binding,
        Dictionary<string, RequestSnapshotBinding> requestBindings)
    {
        if (!IsCanonicalRequestId(binding.CaptureRunId) || !IsCanonicalRequestId(binding.RequestId))
            throw new InvalidDataException("Request identity is not a canonical ASCII token.");
        if (binding.Snapshot.Bytes.IsDefaultOrEmpty || binding.Snapshot.Bytes.Length != binding.SnapshotByteLength)
            throw new InvalidDataException("Frozen snapshot byte length does not match the request binding.");
        if (Sha(binding.Snapshot.Bytes.AsSpan()) != binding.SnapshotSha256 ||
            binding.Snapshot.Sha256 != binding.SnapshotSha256)
            throw new InvalidDataException("Frozen snapshot digest does not match the request binding.");
        if (RequestSha(binding.CaptureRunId, binding.RequestId, binding.SnapshotSha256, binding.SnapshotByteLength) != binding.RequestSha256)
            throw new InvalidDataException("Fresh-run request digest does not match the bound identity and snapshot.");
        if (!requestBindings.TryGetValue(binding.RequestId, out RequestSnapshotBinding? registered) ||
            registered.RequestSha256 != binding.RequestSha256)
            throw new InvalidDataException("Request identity is not bound to this identity record.");
    }

    private static string RequestSha(string captureRunId, string requestId, string snapshotSha256, int snapshotByteLength)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("CWHB-DIAGNOSTIC-RUN-REQUEST-SNAPSHOT-V2\0"u8);
        byte[] captureRunIdBytes = Encoding.ASCII.GetBytes(captureRunId);
        byte[] requestIdBytes = Encoding.ASCII.GetBytes(requestId);
        byte[] snapshotShaBytes = Encoding.ASCII.GetBytes(snapshotSha256);
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lengthBytes, captureRunIdBytes.Length);
        hash.AppendData(lengthBytes);
        hash.AppendData(captureRunIdBytes);
        BinaryPrimitives.WriteInt32BigEndian(lengthBytes, requestIdBytes.Length);
        hash.AppendData(lengthBytes);
        hash.AppendData(requestIdBytes);
        BinaryPrimitives.WriteInt32BigEndian(lengthBytes, snapshotShaBytes.Length);
        hash.AppendData(lengthBytes);
        hash.AppendData(snapshotShaBytes);
        BinaryPrimitives.WriteInt32BigEndian(lengthBytes, snapshotByteLength);
        hash.AppendData(lengthBytes);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool IsCanonicalRequestId(string requestId) =>
        !string.IsNullOrWhiteSpace(requestId) && requestId.Length <= MaxRequestIdLength && requestId.All(character =>
            character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.');

    private static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed record FrozenSnapshot(ImmutableArray<byte> Bytes, string Sha256)
    {
        public static FrozenSnapshot Capture(ReadOnlySpan<byte> bytes)
        {
            ImmutableArray<byte> immutable = ImmutableArray.CreateRange(bytes.ToArray());
            return new(immutable, Sha(immutable.AsSpan()));
        }
    }

    private sealed record RequestSnapshotBinding(string CaptureRunId, string RequestId, FrozenSnapshot Snapshot,
        string SnapshotSha256, int SnapshotByteLength, string RequestSha256);
}
