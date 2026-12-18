using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Explicit host-approved bubblewrap execution. The host owns approval of the
/// executable, runtime, mounts and their immutable contents. No host network is shared.</summary>
public static class LinuxIsolatedExecutorV1
{
    public sealed record Mount(string HostPath, string SandboxPath, bool Writable);
    public sealed record Request(string BubblewrapPath, string BubblewrapSha256,
        string Executable, string WorkingDirectory, IReadOnlyList<string> Arguments,
        IReadOnlyList<Mount> Mounts, TimeSpan Timeout);

    public sealed record EvaluationResult(byte[] GraphBytes, string Sha256);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(SafeFileHandle fd, string path, int flags, uint mask, [Out] byte[] stat);

    private static FileStream OpenRegular(string path)
    {
        // O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK. Reject a FIFO or device produced by the guest.
        int fd = Open(path, 0xA0800);
        if (fd < 0) throw new IOException("Cannot open isolated artifact.");
        var handle = new SafeFileHandle(fd, true);
        try
        {
            var stat = new byte[256];
            if (Statx(handle, "", 0x1000, 5, stat) != 0 || (BitConverter.ToUInt32(stat) & 5) != 5 ||
                BitConverter.ToUInt32(stat, 16) != 1 || (BitConverter.ToUInt16(stat, 28) & 0xf000) != 0x8000)
                throw new IOException("Expected a regular single-link isolated artifact.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    private static async Task<string> HashRegularAsync(FileStream file, long length, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[(int)Math.Min(65536, length)];
        for (long remaining = length; remaining > 0;)
        {
            int count = (int)Math.Min(remaining, buffer.Length);
            await file.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            remaining -= count;
        }
        token.ThrowIfCancellationRequested();
        if (file.ReadByte() != -1) throw new IOException("Isolated artifact grew during verification.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Run the host-approved graph command with an explicit output mount.
    /// Runtime mounts and executable digest must originate from host approval.</summary>
    public static async Task<EvaluationResult> EvaluateAsync(Request request, string hostOutput,
        string sandboxOutput, string executableSha256, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException();
        var args = request.Arguments.Take(8193).ToArray();
        request = request with { Arguments = args, Mounts = request.Mounts.Take(257).ToArray() };
        if (args.Length is < 7 or > 8192 || request.Mounts.Count > 256 || args[2] != sandboxOutput ||
            args.Count(a => a.StartsWith("--input-pin-manifest-sha256=", StringComparison.Ordinal)) != 1 ||
            args.Count(a => a == "--linux-isolated-evaluation") != 1 ||
            args.Count(a => a.StartsWith("--input-pin-manifest=", StringComparison.Ordinal)) != 1 ||
            args.Count(a => a.StartsWith("--build-run-id=", StringComparison.Ordinal)) != 1 ||
            executableSha256.Length != 64 || !executableSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Expected isolated graph arguments and approved executable digest.");
        return await RunEvaluator(request, hostOutput, sandboxOutput, executableSha256, false, token).ConfigureAwait(false);
    }

    /// <summary>Use the existing target-free exact evaluator. The resulting pack is CandidateOnly.</summary>
    public static async Task<EvaluationResult> CaptureExactEvaluationAsync(Request request, string hostPack,
        string sandboxPack, string executableSha256, string manifestSha256, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException();
        var args = request.Arguments.Take(5).ToArray();
        request = request with { Arguments = args, Mounts = request.Mounts.Take(257).ToArray() };
        if (args.Length != 4 || args[0] != "capture-exact-evaluation-v1" || args[2] != manifestSha256 ||
            args[3] != sandboxPack || request.Mounts.Count > 256 ||
            manifestSha256.Length != 64 || !manifestSha256.All(char.IsAsciiHexDigitLower) ||
            executableSha256.Length != 64 || !executableSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Expected exact evaluator command with independent pins.");
        CheckSandboxPath(args[1]);
        var result = await RunEvaluator(request, hostPack, sandboxPack, executableSha256, true, token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(result.GraphBytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = doc.RootElement;
        var contract = root.GetProperty("contract");
        var inputs = root.GetProperty("inputs");
        if (root.GetProperty("schemaVersion").GetString() is not
                ("hybridcpu.hardwarebridge.csharp-hls-exact-evaluation/v1" or "hybridcpu.hardwarebridge.csharp-hls-exact-evaluation/v2") ||
            contract.GetProperty("manifestSha256").GetString() != manifestSha256 ||
            contract.GetProperty("manifestPath").GetString() != args[1] ||
            root.GetProperty("disposition").GetString() != "CandidateOnly" ||
            !root.GetProperty("limits").GetProperty("evaluationOnly").GetBoolean() ||
            root.GetProperty("limits").GetProperty("sdkClosureComplete").GetBoolean() ||
            inputs.GetArrayLength() is < 1 or > 20000)
            throw new InvalidDataException("Exact evaluator returned an incompatible pack.");
        var directory = Path.Combine(hostPack, "inputs");
        CheckHostPath(directory);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        long remaining = 4L * 1024 * 1024 * 1024;
        foreach (var input in inputs.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string relative = input.GetProperty("artifactPath").GetString()!;
            long length = input.GetProperty("byteLength").GetInt64();
            if (relative != "inputs/" + Path.GetFileName(relative) || !paths.Add(relative) ||
                length is < 0 or > 128 * 1024 * 1024 || (remaining -= length) < 0)
                throw new InvalidDataException("Invalid exact evaluation artifact.");
            string path = Path.Combine(hostPack, relative);
            CheckHostPath(path);
            using var stream = OpenRegular(path);
            if (stream.Length != length || await HashRegularAsync(stream, length, token)
                .ConfigureAwait(false) != input.GetProperty("sha256").GetString())
                throw new InvalidDataException("Exact evaluation artifact differs from sidecar.");
        }
        if (Directory.EnumerateFileSystemEntries(directory).Take(paths.Count + 1).Count() != paths.Count ||
            Directory.EnumerateFileSystemEntries(hostPack).Take(3).Count() != 2)
            throw new InvalidDataException("Unexpected exact pack membership.");
        return result;
    }

    private static async Task<EvaluationResult> RunEvaluator(Request request, string hostOutput,
        string sandboxOutput, string executableSha256, bool exact, CancellationToken token)
    {
        CheckSandboxPath(request.Executable);
        var executableMount = request.Mounts.SingleOrDefault(m => !m.Writable &&
            (request.Executable == m.SandboxPath || request.Executable.StartsWith(m.SandboxPath + "/", StringComparison.Ordinal)));
        if (executableMount is null) throw new InvalidDataException("Missing read-only executable mount.");
        var executablePath = Path.GetFullPath(Path.Combine(executableMount.HostPath,
            request.Executable.Length == executableMount.SandboxPath.Length ? "" :
            request.Executable[(executableMount.SandboxPath.Length + 1)..]));
        CheckHostPath(executablePath);
        using var executable = OpenRegular(executablePath);
        long executableLength = executable.Length;
        if (executableLength is < 1 or > 512 * 1024 * 1024 ||
            await HashRegularAsync(executable, executableLength, token).ConfigureAwait(false) != executableSha256)
            throw new InvalidDataException("Graph executable differs from approval.");
        CheckHostPath(Path.GetDirectoryName(hostOutput)!);
        CheckSandboxPath(sandboxOutput);
        if (File.Exists(hostOutput) || Directory.Exists(hostOutput) ||
            !request.Arguments.Contains(sandboxOutput, StringComparer.Ordinal))
            throw new InvalidDataException("Expected a new graph output specified in argv.");
        var mount = request.Mounts.SingleOrDefault(m => m.Writable &&
            sandboxOutput.StartsWith(m.SandboxPath + "/", StringComparison.Ordinal));
        if (mount is null || Path.GetFullPath(Path.Combine(mount.HostPath,
            sandboxOutput[(mount.SandboxPath.Length + 1)..])) != hostOutput)
            throw new InvalidDataException("Graph output must be inside the approved private mount.");
        int exit = await RunAsync(request, executable, token).ConfigureAwait(false);
        if (exit != 0) throw new IOException("Isolated graph evaluation failed: " + exit);
        if (exact) hostOutput = Path.Combine(hostOutput, "evaluation.json");
        CheckHostPath(hostOutput);
        using var file = OpenRegular(hostOutput);
        long length = file.Length;
        if (length is < 1 or > 64 * 1024 * 1024)
            throw new InvalidDataException("Graph exceeds readback budget.");
        byte[] bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (file.ReadByte() != -1) throw new IOException("Graph changed during readback.");
        using var json = JsonDocument.Parse(bytes);
        if (!exact && (!json.RootElement.TryGetProperty("schema", out var schema) ||
            schema.GetString() != "hardwarebridge.evaluated-project-graph/v2"))
            throw new InvalidDataException("Unexpected evaluation graph schema.");
        return new(bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    public static Task<int> RunAsync(Request request, CancellationToken token = default) =>
        RunAsync(request, null, token);

    private static async Task<int> RunAsync(Request request, FileStream? approvedEvaluator, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Linux isolation requires x64 bubblewrap.");
        if (request.Timeout <= TimeSpan.Zero || request.Timeout > TimeSpan.FromHours(1) ||
            request.Mounts.Count is < 1 or > 256 || request.Arguments.Count > 8192 ||
            request.BubblewrapSha256.Length != 64 || !request.BubblewrapSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Invalid isolation request.");
        var mounts = request.Mounts.Take(257).ToArray();
        var arguments = request.Arguments.Take(8193).ToArray();
        if (mounts.Length is < 1 or > 256 || arguments.Length > 8192 ||
            arguments.Sum(arg => (long)(arg?.Length ?? 0)) > 512 * 1024)
            throw new InvalidDataException("Isolation request exceeds bounds.");
        CheckHostPath(request.BubblewrapPath);
        using var executableLease = OpenRegular(request.BubblewrapPath);
        long launcherLength = executableLease.Length;
        if (launcherLength is < 1 or > 64 * 1024 * 1024 ||
            await HashRegularAsync(executableLease, launcherLength, token).ConfigureAwait(false) != request.BubblewrapSha256)
            throw new InvalidDataException("Bubblewrap identity mismatch.");

        // Execute the verified open inode. A restricted procfs must fail closed.
        var info = new ProcessStartInfo($"/proc/{Environment.ProcessId}/fd/{executableLease.SafeFileHandle.DangerousGetHandle()}")
        {
            UseShellExecute = false,
            WorkingDirectory = "/",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.Environment.Clear();
        void Add(params string[] args) { foreach (string arg in args) info.ArgumentList.Add(arg); }
        Add("--unshare-all", "--unshare-user", "--unshare-net", "--unshare-pid",
            "--disable-userns", "--die-with-parent", "--new-session", "--clearenv",
            "--cap-drop", "ALL", "--tmpfs", "/", "--proc", "/proc", "--dev", "/dev",
            "--tmpfs", "/tmp", "--setenv", "TMPDIR", "/tmp", "--setenv", "HOME", "/tmp");
        var destinations = new List<string>();
        static bool Within(string path, string root) => path == root || path.StartsWith(root + "/", StringComparison.Ordinal);
        foreach (var mount in mounts.OrderBy(m => m.SandboxPath.Length))
        {
            token.ThrowIfCancellationRequested();
            CheckHostPath(mount.HostPath);
            if (new[] { "/proc", "/sys", "/dev", "/run" }.Any(root => Within(mount.HostPath, root)))
                throw new InvalidDataException("Host kernel and service mounts are forbidden.");
            if (mount.Writable && (!Directory.Exists(mount.HostPath) ||
                Directory.EnumerateFileSystemEntries(mount.HostPath).Any() ||
                Within(request.BubblewrapPath, mount.HostPath) ||
                mounts.Any(other => !ReferenceEquals(other, mount) &&
                    (Within(other.HostPath, mount.HostPath) || Within(mount.HostPath, other.HostPath)))))
                throw new InvalidDataException("Writable mounts require disjoint empty private output directories.");
            string dest = CheckSandboxPath(mount.SandboxPath);
            if (dest is "/" or "/tmp" or "/proc" or "/dev" ||
                new[] { "/tmp/", "/proc/", "/dev/" }.Any(p => dest.StartsWith(p, StringComparison.Ordinal)) ||
                destinations.Any(p => dest == p || dest.StartsWith(p + "/", StringComparison.Ordinal)))
                throw new InvalidDataException("Overlapping or reserved sandbox mount.");
            destinations.Add(dest);
            Add(mount.Writable ? "--bind" : "--ro-bind", mount.HostPath, dest);
        }
        string exe = CheckSandboxPath(request.Executable);
        string cwd = CheckSandboxPath(request.WorkingDirectory);
        if (!mounts.Any(m => !m.Writable && Within(exe, m.SandboxPath)) ||
            !destinations.Any(p => cwd == p || cwd.StartsWith(p + "/", StringComparison.Ordinal)))
            throw new InvalidDataException("Executable and working directory require explicit mounts.");
        // A path below a directory bind can be replaced on the host after approval.
        // Overlay the exact open evaluator inode after the ordinary mounts are installed.
        if (approvedEvaluator is not null)
            Add("--ro-bind", $"/proc/{Environment.ProcessId}/fd/{approvedEvaluator.SafeFileHandle.DangerousGetHandle()}", exe);
        Add("--remount-ro", "/", "--chdir", cwd, "--", exe);
        foreach (string arg in arguments)
        {
            if (arg is null || arg.Length > 32767 || arg.Contains('\0'))
                throw new InvalidDataException("Invalid compiler argument.");
            Add(arg);
        }
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("Bubblewrap failed to start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(request.Timeout);
        var pending = new List<Task>(3);
        try
        {
            process.StandardInput.Close();
            long remaining = 16L * 1024 * 1024;
            async Task Drain(Stream pipe)
            {
                byte[] buffer = new byte[16384];
                while (true)
                {
                    int count = await pipe.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                    if (count == 0) return;
                    if (Interlocked.Add(ref remaining, -count) < 0)
                        throw new InvalidDataException("Linux executor exceeded combined stdout/stderr limit.");
                }
            }
            // Observe pipe faults immediately, even when the child is blocked on a full pipe.
            pending.Add(process.WaitForExitAsync(timeout.Token));
            pending.Add(Drain(process.StandardOutput.BaseStream));
            pending.Add(Drain(process.StandardError.BaseStream));
            while (pending.Count != 0)
            {
                var done = await Task.WhenAny(pending).WaitAsync(timeout.Token).ConfigureAwait(false);
                pending.Remove(done);
                await done.ConfigureAwait(false);
            }
            timeout.Token.ThrowIfCancellationRequested();
            return process.ExitCode;
        }
        catch
        {
            timeout.Cancel();
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(drain.Token).ConfigureAwait(false);
            var cleanup = Task.WhenAll(pending);
            try { await cleanup.WaitAsync(drain.Token).ConfigureAwait(false); }
            catch (Exception) when (cleanup.IsCompleted) { /* Preserve original failure. */ }
            catch (OperationCanceledException ex)
            {
                throw new IOException("Linux executor pipe drain not confirmed.", ex);
            }
            throw;
        }
    }

    private static string CheckSandboxPath(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.Contains('\0') ||
            path.Split('/').Skip(1).Any(s => s is "" or "." or ".."))
            throw new InvalidDataException("Expected a canonical absolute sandbox path.");
        return path;
    }

    private static void CheckHostPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path || path.EndsWith('/'))
            throw new InvalidDataException("Expected a canonical absolute host path.");
        for (string? p = path; p is not null; p = Path.GetDirectoryName(p))
            if (new FileInfo(p).LinkTarget is not null ||
                (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Redirected host path.");
    }
}
