using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Checks reported MSBuild loads against the runtime image inventory retained by the Local Host.</summary>
internal static class LocalRuntimeObservationVerification
{
    internal sealed record Assessment(int ReportedLoads, int PinnedLoads, int UnpinnedLoads,
        string Status = "Incomplete");

    internal static Assessment Verify(byte[] projection, ImmutableArray<LocalCompilerHost.RuntimeImage> inventory,
        CancellationToken token)
    {
        using var document = JsonDocument.Parse(projection, new JsonDocumentOptions { MaxDepth = 12 });
        var root = document.RootElement;
        if (!root.TryGetProperty("loadedAssemblies", out var loaded) || loaded.ValueKind != JsonValueKind.Array ||
            loaded.GetArrayLength() > 4096 || inventory.IsDefault || inventory.Length > 8192)
            throw new InvalidDataException("Invalid or excessive resolver/runtime observation.");

        var pins = inventory.Where(item => item.Mvid.HasValue)
            .ToDictionary(item => Path.GetFullPath(item.Path), StringComparer.OrdinalIgnoreCase);
        var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int reported = 0;
        int unpinned = 0;
        foreach (var row in loaded.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (++reported > 4096 || row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("path", out var pathValue) || pathValue.GetString() is not { Length: > 0 and <= 4096 } path ||
                !row.TryGetProperty("mvid", out var mvidValue) || !mvidValue.TryGetGuid(out var mvid))
                throw new InvalidDataException("Invalid resolver/runtime load row.");
            if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("Relative assembly load path.");
            path = Path.GetFullPath(path);
            if (!pins.TryGetValue(path, out var pin))
            {
                unpinned++;
                continue;
            }
            if (pin.Mvid != mvid)
                throw new InvalidDataException("A reported resolver/runtime load has an unexpected MVID.");
            if (verified.Add(path))
            {
                using var stream = GeneratedOutputCapture.OpenPinnedRead(path);
                if (stream.Length != pin.Bytes || stream.Length is < 1 or > 512L * 1024 * 1024 ||
                    !StringComparer.Ordinal.Equals(Convert.ToHexStringLower(SHA256.HashDataAsync(stream, token).AsTask().GetAwaiter().GetResult()), pin.Sha256))
                    throw new InvalidDataException("A reported resolver/runtime image differs from the Host inventory.");
            }
        }
        // Binlog assembly-load rows can establish only that the reported subset matches. They do not prove
        // that MSBuild logged every resolver or runtime load, so this assessment never grants exact closure.
        return new(reported, verified.Count, unpinned);
    }
}
