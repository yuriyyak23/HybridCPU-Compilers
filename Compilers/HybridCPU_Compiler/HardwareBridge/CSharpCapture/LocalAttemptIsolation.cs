using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Creates a disposable LPAC profile and fresh, explicitly scoped attempt directories.</summary>
public sealed class LocalAttemptIsolation : IDisposable
{
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description,
        nint capabilities, uint capabilityCount, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string name);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    private readonly string _profileName;
    private readonly List<(string Path, DirectorySecurity Original)> _directories;
    private bool _disposed;

    public string AppContainerSid { get; }
    public string Root { get; }

    /// <summary>
    /// Creates a unique no-capability LPAC profile. All paths must be fresh directories.
    /// Read-only paths receive read/list/execute access. Writable paths receive Modify.
    /// Every path is retained for ACL restoration and removal when this object is disposed.
    /// </summary>
    public static LocalAttemptIsolation Create(string root, IEnumerable<string> readOnlyDirectories,
        IEnumerable<string> writableDirectories)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Local isolation requires Windows.");
        ArgumentNullException.ThrowIfNull(readOnlyDirectories);
        ArgumentNullException.ThrowIfNull(writableDirectories);
        string fullRoot = Canonical(root);
        string[] read = readOnlyDirectories.Select(Canonical).ToArray();
        string[] write = writableDirectories.Select(Canonical).ToArray();
        string[] all = [fullRoot, .. read, .. write];
        if (all.Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Length ||
            all.Any(path => !Below(path, fullRoot) || path.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)) ||
            read.Length + write.Length is < 1 or > 32 ||
            all.Any(path => all.Any(other => !path.Equals(other, StringComparison.OrdinalIgnoreCase) && Below(path, other))))
            throw new InvalidDataException("Isolation directories must be distinct direct descendants of one fresh root.");
        if (Directory.Exists(fullRoot) || File.Exists(fullRoot))
            throw new IOException("Local attempt root already exists.");

        string name = "CircuitWeave.Local." + Guid.NewGuid().ToString("N");
        int hr = CreateAppContainerProfile(name, name, "Disposable CircuitWeave Local compiler attempt", 0, 0, out nint sid);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        try
        {
            var principal = new SecurityIdentifier(sid);
            if (!WindowsAppContainerV1.IsProfileSid(principal.Value))
                throw new InvalidDataException("Windows returned an invalid AppContainer SID.");
            return new LocalAttemptIsolation(name, principal.Value, fullRoot, read, write);
        }
        catch
        {
            DeleteAppContainerProfile(name);
            throw;
        }
        finally { LocalFree(sid); }
    }

    private LocalAttemptIsolation(string name, string sid, string root, string[] read, string[] write)
    {
        _profileName = name;
        AppContainerSid = sid;
        Root = root;
        _directories = [];
        try
        {
            Directory.CreateDirectory(root);
            Configure(root, FileSystemRights.FullControl);
            foreach (string path in read) { Directory.CreateDirectory(path); Configure(path, FileSystemRights.ReadAndExecute); }
            foreach (string path in write) { Directory.CreateDirectory(path); Configure(path, FileSystemRights.Modify); }
        }
        catch
        {
            RestoreAndRemove();
            throw;
        }
    }

    private void Configure(string path, FileSystemRights appRights)
    {
        DirectoryInfo directory = new(path);
        DirectorySecurity original = directory.GetAccessControl(AccessControlSections.Access);
        if (original.GetAccessRules(true, false, typeof(SecurityIdentifier)).Count != 0)
            throw new InvalidDataException("Fresh isolation directory unexpectedly has explicit access rules.");
        _directories.Add((path, original));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(AppContainerSid), appRights,
            inherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
        var verified = directory.GetAccessControl(AccessControlSections.Access);
        var rules = verified.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (!verified.AreAccessRulesProtected || rules.Length != 2 || rules.Any(rule =>
                rule.AccessControlType != AccessControlType.Allow || rule.InheritanceFlags != inherit ||
                rule.IdentityReference.Value != AppContainerSid &&
                rule.IdentityReference.Value != WindowsIdentity.GetCurrent().User!.Value))
            throw new InvalidDataException("Isolation directory ACL verification failed.");
    }

    private static string Canonical(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length > 300 || path.IndexOfAny(['\0', ';', ',']) >= 0)
            throw new InvalidDataException("Expected a bounded absolute local isolation path.");
        string full = Path.GetFullPath(path);
        if (!string.Equals(path, full, StringComparison.OrdinalIgnoreCase) ||
            full.Length < 4 || full[1] != ':' || new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed)
            throw new InvalidDataException("Expected a canonical fixed-volume isolation path.");
        return full;
    }

    private static bool Below(string path, string root) => path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) +
        Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RestoreAndRemove();
    }

    private void RestoreAndRemove()
    {
        List<Exception> errors = [];
        foreach (var (path, original) in _directories.AsEnumerable().Reverse())
        {
            try
            {
                if (!Directory.Exists(path)) continue;
                new DirectoryInfo(path).SetAccessControl(original);
                Directory.Delete(path, recursive: false);
            }
            catch (Exception error) { errors.Add(error); }
        }
        _directories.Clear();
        int result = DeleteAppContainerProfile(_profileName);
        if (result < 0) errors.Add(new Win32Exception(result, "Could not remove the Local attempt AppContainer profile."));
        if (errors.Count != 0) throw new AggregateException("Local attempt isolation cleanup did not complete.", errors);
    }
}
