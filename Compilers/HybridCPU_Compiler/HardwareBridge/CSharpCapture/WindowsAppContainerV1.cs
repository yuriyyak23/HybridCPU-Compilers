using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Launch with a provisioned AppContainer SID and no capabilities.</summary>
internal static class WindowsAppContainerV1
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Startup
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedPtr, Input, Output, Error;
        public nint Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities
    {
        public nint Sid, Capabilities;
        public uint Count, Reserved;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSidToSid(string sid, out nint result);
    [DllImport("advapi32.dll")]
    private static extern bool IsValidSid(nint sid);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returned);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inherit, uint flags, nint environment, string directory, ref Startup startup, out ProcessInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    private static void StopSuspended(SafeProcessHandle process)
    {
        TerminateProcess(process, 125);
        if (WaitForSingleObject(process, 30000) != 0)
            throw new IOException("AppContainer process termination unconfirmed.");
    }
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, nint buffer, int size, out int needed);
    [DllImport("advapi32.dll")]
    private static extern bool EqualSid(nint first, nint second);

    internal static void VerifyLiveToken(SafeProcessHandle process, string profile)
    {
        if (!IsProfileSid(profile) || !ConvertStringSidToSid(profile, out nint sid))
            throw new InvalidDataException("Invalid telemetry profile.");
        bool held = false;
        try
        {
            process.DangerousAddRef(ref held);
            VerifyToken(process.DangerousGetHandle(), sid);
        }
        finally
        {
            if (held) process.DangerousRelease();
            LocalFree(sid);
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateToken(SafeAccessTokenHandle source, int level, out SafeAccessTokenHandle token);

    [StructLayout(LayoutKind.Sequential)]
    private struct AccessMapping { public uint Read, Write, Execute, All; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AccessCheck(byte[] descriptor, SafeAccessTokenHandle token, uint desired,
        ref AccessMapping mapping, [Out] byte[] privileges, ref uint length, out uint granted, out bool allowed);

    // Check the effective restriction on this suspended Local process, including positive controls.
    private static bool RestrictedPackageAccess(SafeAccessTokenHandle source, nint sid)
    {
        if (!DuplicateToken(source, 2, out var token)) throw new Win32Exception();
        using (token)
        {
            bool Grants(string group)
            {
                var security = new System.Security.AccessControl.RawSecurityDescriptor(
                    $"O:SYG:SYD:(A;;0x1;;;WD)(A;;0x1;;;{group})");
                byte[] bytes = new byte[security.BinaryLength];
                security.GetBinaryForm(bytes, 0);
                var mapping = new AccessMapping { Read = 1, Write = 2, Execute = 4, All = 7 };
                uint length = 1024;
                if (!AccessCheck(bytes, token, 1, ref mapping, new byte[length], ref length, out uint granted, out bool allowed))
                    throw new Win32Exception();
                return allowed && granted == 1;
            }
            return Grants(new System.Security.Principal.SecurityIdentifier(sid).Value) &&
                Grants("S-1-15-2-2") && !Grants("S-1-15-2-1");
        }
    }

    private static void VerifyToken(nint process, nint expectedSid, bool local = false)
    {
        using SafeProcessHandle borrowed = new SafeProcessHandle(process, false);
        if (!OpenProcessToken(borrowed, local ? 0x000Au : 0x0008u, out SafeAccessTokenHandle? token)) throw new Win32Exception();
        using (token)
        {
            byte[] Query(int kind)
            {
                GetTokenInformation(token, kind, 0, 0, out int size);
                if (size is < 4 or > 65536) throw new InvalidDataException($"Invalid token information size {size} for {kind}, error {Marshal.GetLastWin32Error()}.");
                nint buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, kind, buffer, size, out _)) throw new Win32Exception();
                    byte[] bytes = new byte[size];
                    Marshal.Copy(buffer, bytes, 0, size);
                    return bytes;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            const int tokenIsLessPrivilegedAppContainer = 46;
            if (BitConverter.ToInt32(Query(29), 0) != 1 || BitConverter.ToInt32(Query(30), 0) != 0 ||
                (local ? !RestrictedPackageAccess(token, expectedSid) :
                    BitConverter.ToInt32(Query(tokenIsLessPrivilegedAppContainer), 0) != 1))
                throw new InvalidDataException("Expected a less privileged AppContainer without capabilities.");
            GetTokenInformation(token, 31, 0, 0, out int size);
            if (size < IntPtr.Size || size > 65536) throw new InvalidDataException("Invalid AppContainer SID information.");
            nint buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, 31, buffer, size, out _) ||
                    !EqualSid(Marshal.ReadIntPtr(buffer), expectedSid))
                    throw new InvalidDataException("AppContainer SID mismatch.");
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    public sealed class SuspendedChild : IDisposable
    {
        private readonly SafeProcessHandle native;
        private readonly SafeWaitHandle thread;
        private bool resumed;
        public Process Process { get; }
        internal SuspendedChild(nint p, nint t, uint id)
        {
            native = new SafeProcessHandle(p, true);
            thread = new SafeWaitHandle(t, true);
            try { Process = ProcessFromId(id); _ = Process.SafeHandle; }
            catch
            {
                try { StopSuspended(native); }
                finally { Process?.Dispose(); thread.Dispose(); native.Dispose(); }
                throw;
            }
        }
        private static Process ProcessFromId(uint id) => System.Diagnostics.Process.GetProcessById(checked((int)id));
        public void Resume()
        {
            if (resumed || ResumeThread(thread) != 1) throw new IOException("Unexpected compiler suspension count.");
            resumed = true;
        }
        public void Dispose()
        {
            try { if (!resumed) StopSuspended(native); }
            finally { Process.Dispose(); thread.Dispose(); native.Dispose(); }
        }
    }

    internal static bool IsProfileSid(string? value) =>
        value is { Length: <= 128 } && value.StartsWith("S-1-15-2-", StringComparison.Ordinal) &&
        value.Split('-') is { Length: 11 } parts && parts.Skip(4).All(part =>
            uint.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out var number) && number.ToString(System.Globalization.CultureInfo.InvariantCulture) == part);

    internal static string CommandLine(string image, IEnumerable<string> arguments)
    {
        static string Quote(string value)
        {
            StringBuilder result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') result.Append('\\', slashes * 2 + 1);
                else result.Append('\\', slashes);
                result.Append(c);
                slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }

        StringBuilder command = new StringBuilder();
        foreach (var value in new[] { image }.Concat(arguments))
        {
            if (value is null || value.Length > 32766 || value.Contains('\0'))
                throw new InvalidDataException("Invalid Windows command argument.");
            if (command.Length != 0) command.Append(' ');
            command.Append(Quote(value));
            if (command.Length > 32766) throw new InvalidDataException("Command line exceeds Windows limit.");
        }
        return command.ToString();
    }

    public static SuspendedChild Start(ProcessStartInfo start, string appContainerSid, bool local = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (start.UseShellExecute || start.RedirectStandardInput || start.RedirectStandardOutput ||
            start.RedirectStandardError || !Path.IsPathFullyQualified(start.FileName) ||
            !Path.IsPathFullyQualified(start.WorkingDirectory) ||
            !IsProfileSid(appContainerSid) ||
            start.ArgumentList.Any(a => a.Contains('\0')))
            throw new InvalidDataException("Expected explicit executable, directory and provisioned AppContainer SID.");
        if (!ConvertStringSidToSid(appContainerSid, out nint sid)) throw new Win32Exception();
        nint list = 0, caps = 0, env = 0, policy = 0;
        bool initialized = false;
        try
        {
            if (!IsValidSid(sid)) throw new InvalidDataException("Invalid AppContainer SID.");
            nuint size = 0;
            InitializeProcThreadAttributeList(0, 2, 0, ref size);
            if (size == 0) throw new Win32Exception();
            list = Marshal.AllocHGlobal(checked((int)size));
            if (!InitializeProcThreadAttributeList(list, 2, 0, ref size)) throw new Win32Exception();
            initialized = true;
            // LPAC: opt out of implicit ALL APPLICATION PACKAGES access.
            policy = Marshal.AllocHGlobal(sizeof(int));
            Marshal.WriteInt32(policy, 1);
            if (!UpdateProcThreadAttribute(list, 0, 0x0002000F, policy, sizeof(int), 0, 0))
                throw new Win32Exception();
            caps = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
            Marshal.StructureToPtr(new SecurityCapabilities { Sid = sid }, caps, false);
            if (!UpdateProcThreadAttribute(list, 0, 0x00020009, caps,
                (nuint)Marshal.SizeOf<SecurityCapabilities>(), 0, 0)) throw new Win32Exception();
            if (start.Arguments.Length != 0) throw new InvalidDataException("ArgumentList required.");
            StringBuilder command = new StringBuilder(CommandLine(start.FileName, start.ArgumentList));
            string environment = string.Join("\0", start.Environment.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => p.Key + "=" + p.Value)) + "\0\0";
            env = Marshal.StringToHGlobalUni(environment);
            Startup startup = new Startup { Size = Marshal.SizeOf<Startup>(), Attributes = list };
            const uint flags = 0x00080000 | 0x00000004 | 0x00000400;
            if (!CreateProcess(start.FileName, command, 0, 0, false, flags, env, start.WorkingDirectory, ref startup, out ProcessInfo child))
                throw new Win32Exception();
            try { VerifyToken(child.Process, sid, local); }
            catch
            {
                using SafeProcessHandle process = new SafeProcessHandle(child.Process, true);
                using SafeWaitHandle thread = new SafeWaitHandle(child.Thread, true);
                StopSuspended(process);
                throw;
            }
            return new SuspendedChild(child.Process, child.Thread, child.ProcessId);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            if (list != 0) Marshal.FreeHGlobal(list);
            if (caps != 0) Marshal.FreeHGlobal(caps);
            if (policy != 0) Marshal.FreeHGlobal(policy);
            if (env != 0) Marshal.FreeHGlobal(env);
            LocalFree(sid);
        }
    }
}
