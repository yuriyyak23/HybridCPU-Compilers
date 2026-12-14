using System.Security.Cryptography;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Creates an opaque identity shared by Csc capture records and the Core snapshot binding.</summary>
public static class CoreHlsCaptureRunIdentityV1
{
    public static string Create() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static bool IsValid(string? runId) => runId is { Length: 32 } &&
        runId.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
