using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>Creates a disposable LPAC profile and fresh, explicitly scoped attempt directories.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class LocalAttemptIsolation : IDisposable
{
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description,
        nint capabilities, uint capabilityCount, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32.dll")]
    private static extern nint FreeSid(nint sid);

    private readonly string _profileName;
    private bool _disposed;

    public string AppContainerSid { get; }
    public string Root { get; }

    /// <summary>
    /// Creates a unique no-capability LPAC profile. All paths must be fresh directories.
    /// Read-only paths receive read/list/execute access. Writable paths receive Modify.
    /// Disposal removes the profile. The private attempt tree remains available for review.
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
        string[] all = [.. read, .. write];
        if (all.Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Length ||
            all.Any(path => !Below(path, fullRoot)) || read.Length + write.Length is < 1 or > 32)
            throw new InvalidDataException("Isolation directories must be distinct descendants of one fresh root.");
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
        finally { FreeSid(sid); }
    }

    private LocalAttemptIsolation(string name, string sid, string root, string[] read, string[] write)
    {
        _profileName = name;
        AppContainerSid = sid;
        Root = root;
        try
        {
            Directory.CreateDirectory(root);
            var rights = new Dictionary<string, FileSystemRights>(StringComparer.OrdinalIgnoreCase)
                { [root] = FileSystemRights.Traverse };
            foreach (string path in read) AddPath(path, FileSystemRights.ReadAndExecute);
            foreach (string path in write) AddPath(path, FileSystemRights.Modify);
            foreach (string path in rights.Keys.OrderBy(item => item.Length)) Directory.CreateDirectory(path);
            foreach (var item in rights.OrderBy(item => item.Key.Length)) Configure(item.Key, item.Value);

            void AddPath(string path, FileSystemRights finalRights)
            {
                string current = path;
                while (!current.Equals(root, StringComparison.OrdinalIgnoreCase))
                {
                    bool final = current.Equals(path, StringComparison.OrdinalIgnoreCase);
                    FileSystemRights candidate = final ? finalRights : FileSystemRights.Traverse;
                    if (rights.TryGetValue(current, out FileSystemRights existing))
                    {
                        if (final) rights[current] = existing | candidate;
                    }
                    else rights.Add(current, candidate);
                    current = Path.GetDirectoryName(current)!;
                }
            }
        }
        catch
        {
            throw;
        }
    }

    private void Configure(string path, FileSystemRights appRights)
    {
        DirectoryInfo directory = new(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        SecurityIdentifier currentUser = WindowsIdentity.GetCurrent().User ?? throw new InvalidDataException("Current user SID is unavailable.");
        security.AddAccessRule(new FileSystemAccessRule(currentUser,
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(AppContainerSid), appRights,
            appRights == FileSystemRights.Traverse ? InheritanceFlags.None : inherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
        var verified = directory.GetAccessControl(AccessControlSections.Access);
        var rules = verified.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (!verified.AreAccessRulesProtected || rules.Length != 2 || rules.Any(rule =>
                rule.AccessControlType != AccessControlType.Allow || rule.InheritanceFlags !=
                (rule.IdentityReference.Value == AppContainerSid && appRights == FileSystemRights.Traverse ? InheritanceFlags.None : inherit) ||
                rule.FileSystemRights != ((rule.IdentityReference.Value == AppContainerSid ? appRights : FileSystemRights.FullControl) | FileSystemRights.Synchronize) ||
                rule.IdentityReference.Value != AppContainerSid && rule.IdentityReference.Value != currentUser.Value))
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
        RemoveProfile();
    }

    private void RemoveProfile()
    {
        int result = DeleteAppContainerProfile(_profileName);
        if (result < 0) throw new Win32Exception(result, "Could not remove the Local attempt AppContainer profile.");
    }
}
