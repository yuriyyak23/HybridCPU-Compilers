using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Graph;

// A verifier for independently approved file pins. It does not resolve packages,
// execute targets, or confer compiler admission on evaluation observations.
internal sealed class SdkImportClosureV1 : IDisposable
{
    private const int MaximumFiles = 20000;
    private const long MaximumBytes = 4L * 1024 * 1024 * 1024;
    private static StringComparer Paths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, (long Length, string Sha, FileStream Lease)> pins = new(Paths);
    private readonly string project;
    private readonly string sdk;
    private readonly Dictionary<string, string> globals;
    private readonly string manifestSha;
    private readonly Dictionary<string, string> directoryMembership = new(Paths);
    private readonly Dictionary<string, bool> ancestorProbes = new(Paths);
    private readonly string environmentIdentity = EnvironmentDigest();

    private static string EnvironmentDigest()
    {
        // Hash the complete inherited environment without publishing its values.
        var values = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Select(p => new KeyValuePair<string, string>((string)p.Key, (string)p.Value!))
            .OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
    }

    private void ObserveAncestors(string path)
    {
        for (var parent = new FileInfo(path).Directory; parent is not null; parent = parent.Parent)
            foreach (string name in new[] { "global.json", "Directory.Build.props", "Directory.Build.targets",
                         "Directory.Packages.props", "NuGet.Config" })
            {
                string probe = Path.Combine(parent.FullName, name);
                bool exists = File.Exists(probe);
                if (Directory.Exists(probe)) throw new InvalidDataException("Ambiguous ancestor probe.");
                if (ancestorProbes.TryGetValue(probe, out bool previous) && previous != exists)
                    throw new InvalidDataException("Ancestor probe changed during evaluation: " + probe);
                ancestorProbes[probe] = exists;
                if (exists) Require(probe);
            }
    }

    private SdkImportClosureV1(string project, string sdk, Dictionary<string, string> globals, string sha)
    {
        this.project = project;
        this.sdk = sdk;
        this.globals = globals;
        manifestSha = sha;
    }

    internal static SdkImportClosureV1 Open(string manifestPath, string sha, string project, string sdk,
        Dictionary<string, string> globals)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This route requires Windows read/write/delete sharing enforcement.");
        if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Expected independent lowercase manifest SHA-256.");
        using var manifest = OpenFile(manifestPath);
        if (manifest.Length is < 1 or > 2 * 1024 * 1024)
            throw new InvalidDataException("Pin manifest exceeds bounds.");
        byte[] bytes = new byte[(int)manifest.Length];
        manifest.ReadExactly(bytes);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha)
            throw new InvalidDataException("Pin manifest differs from independent SHA-256.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicates(document.RootElement);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != "hybridcpu.hardwarebridge.csharp-hls-exact-evaluation-contract/v1" ||
            root.GetProperty("contractVersion").GetString() != "1.0.0-rc.1" ||
            root.GetProperty("owner").GetString() != "HardwareBridge" ||
            root.GetProperty("approvalStatus").GetString() != "pending-owner-review" ||
            !Paths.Equals(Path.GetFullPath(root.GetProperty("rootProject").GetString()!), project) ||
            !Paths.Equals(Path.GetFullPath(root.GetProperty("sdkDirectory").GetString()!), sdk))
            throw new InvalidDataException("Incompatible independently pinned evaluation manifest.");
        var properties = root.GetProperty("globalProperties").EnumerateObject().ToDictionary(p => p.Name,
            p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase);
        if (properties.Count != globals.Count || properties.Any(p => !globals.TryGetValue(p.Key, out var v) || p.Value != v))
            throw new InvalidDataException("Incoming global properties differ from approved manifest.");
        var result = new SdkImportClosureV1(project, sdk, globals, sha);
        try
        {
            long total = 0;
            foreach (var pin in root.GetProperty("pins").EnumerateArray())
            {
                if (result.pins.Count >= MaximumFiles) throw new InvalidDataException("Input pin count exceeded.");
                string path = pin.GetProperty("path").GetString()!;
                if (!Path.IsPathFullyQualified(path) || !Paths.Equals(Path.GetFullPath(path), path))
                    throw new InvalidDataException("Pin path must be canonical and absolute.");
                long length = pin.GetProperty("byteLength").GetInt64();
                string digest = pin.GetProperty("sha256").GetString()!;
                if (length is < 0 or > 128L * 1024 * 1024 || digest.Length != 64 ||
                    !digest.All(char.IsAsciiHexDigitLower) || (total = checked(total + length)) > MaximumBytes)
                    throw new InvalidDataException("Input pin bounds exceeded.");
                var file = OpenFile(path);
                try
                {
                    if (!result.pins.TryAdd(path, (length, digest, file)))
                        throw new InvalidDataException("Duplicate input pin.");
                }
                catch { file.Dispose(); throw; }
                result.Check(path);
            }
            result.Check(project);
            result.ObserveAncestors(project);
            result.Check(root.GetProperty("contractPath").GetString()!);
            if (result.pins[root.GetProperty("contractPath").GetString()!].Sha != root.GetProperty("contractSha256").GetString())
                throw new InvalidDataException("Normative contract differs from manifest.");
            // Validate every installed SDK file before MSBuild can read imports,
            // resolvers or task declarations. Extra/unapproved files refuse.
            foreach (string file in result.Files(sdk)) result.Require(file);
            result.Require(typeof(Project).Assembly.Location);
            if (Environment.ProcessPath is { } process) result.Require(process);
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (!assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
                    result.Require(assembly.Location);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal object Verify(ProjectGraph graph)
    {
        if (graph.ProjectNodes.Count is < 1 or > 100) throw new InvalidDataException("Project graph exceeds bounds.");
        var nodes = new List<object>();
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (!assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
                Require(assembly.Location);
        foreach (var node in graph.ProjectNodes.OrderBy(n => n.ProjectInstance.FullPath, Paths))
        {
            var instance = node.ProjectInstance;
            Require(instance.FullPath);
            ObserveAncestors(instance.FullPath);
            using var collection = new ProjectCollection(new Dictionary<string, string>(instance.GlobalProperties,
                StringComparer.OrdinalIgnoreCase));
            // Recording duplicates preserves actual import order and provenance.
            var evaluated = new Project(instance.FullPath, instance.GlobalProperties, null, collection,
                ProjectLoadSettings.RecordDuplicateButNotCircularImports);
            if (evaluated.GetPropertyValue("TargetFramework") != instance.GetPropertyValue("TargetFramework") ||
                evaluated.GetPropertyValue("Configuration") != instance.GetPropertyValue("Configuration") ||
                !evaluated.GetItems("Compile").Select(i => i.EvaluatedInclude)
                    .SequenceEqual(instance.GetItems("Compile").Select(i => i.EvaluatedInclude), Paths))
                throw new InvalidDataException("Graph and import evaluation differ.");
            var imports = evaluated.ImportsIncludingDuplicates.Select((import, order) =>
            {
                Require(import.ImportedProject.FullPath);
                Require(import.ImportingElement.ContainingProject.FullPath);
                return new { order, path = import.ImportedProject.FullPath,
                    owner = import.ImportingElement.ContainingProject.FullPath,
                    condition = import.ImportingElement.Condition, sdk = import.ImportingElement.Sdk };
            }).ToArray();
            foreach (var item in instance.GetItems("Compile"))
                Require(item.GetMetadataValue("FullPath"));
            string assets = instance.GetPropertyValue("ProjectAssetsFile");
            if (instance.GetItems("PackageReference").Any() && (string.IsNullOrEmpty(assets) || !Path.IsPathFullyQualified(assets)))
                throw new InvalidDataException("Restored package assets are required.");
            object? assetIdentity = null;
            var packages = new List<object>();
            var projectLibraries = new Dictionary<string, string>(StringComparer.Ordinal);
            var projectTargets = new List<object>();
            object? lockIdentity = null;
            if (!string.IsNullOrEmpty(assets))
            {
                Require(assets);
                var pin = pins[Path.GetFullPath(assets)];
                // Authenticate every declared package file, including build
                // imports, analyzer dependencies and transitive runtime assets.
                using var document = JsonDocument.Parse(pin.Lease);
                var root = document.RootElement;
                RejectDuplicates(root);
                var folders = root.GetProperty("packageFolders").EnumerateObject().Select(p => p.Name).ToArray();
                var libraries = root.GetProperty("libraries");
                foreach (var library in libraries.EnumerateObject())
                {
                    if (library.Value.GetProperty("type").GetString() == "project")
                    {
                        string directory = Path.GetDirectoryName(instance.FullPath)!;
                        string projectPath = Path.GetFullPath(library.Value.GetProperty("msbuildProject").GetString()!, directory);
                        if (!Paths.Equals(projectPath, Path.GetFullPath(library.Value.GetProperty("path").GetString()!, directory)) ||
                            !graph.ProjectNodes.Any(n => Paths.Equals(n.ProjectInstance.FullPath, projectPath)) ||
                            Paths.Equals(instance.FullPath, projectPath))
                            throw new InvalidDataException("Assets project is outside the evaluated graph: " + library.Name);
                        Require(projectPath);
                        projectLibraries.Add(library.Name, projectPath);
                        continue;
                    }
                    if (library.Value.GetProperty("type").GetString() != "package")
                        throw new InvalidDataException("Unsupported assets library kind.");
                    string relative = library.Value.GetProperty("path").GetString()!;
                    var directories = folders.Select(f => SafeChild(f, relative)).Where(Directory.Exists).ToArray();
                    if (directories.Length != 1) throw new InvalidDataException("Missing or ambiguous package directory.");
                    foreach (var file in library.Value.GetProperty("files").EnumerateArray())
                        Require(SafeChild(directories[0], file.GetString()!));
                }
                foreach (var target in root.GetProperty("targets").EnumerateObject())
                foreach (var entry in target.Value.EnumerateObject())
                {
                    if (projectLibraries.TryGetValue(entry.Name, out string? referenced))
                    {
                        if (entry.Value.GetProperty("type").GetString() != "project")
                            throw new InvalidDataException("Assets project role differs: " + entry.Name);
                        projectTargets.Add(new { identity = entry.Name, target = target.Name,
                            path = referenced, sha256 = pins[referenced].Sha });
                        continue;
                    }
                    if (entry.Value.GetProperty("type").GetString() != "package" ||
                        !libraries.TryGetProperty(entry.Name, out var library) ||
                        library.GetProperty("type").GetString() != "package")
                        throw new InvalidDataException("Unsupported target library: " + entry.Name);
                    int separator = entry.Name.LastIndexOf('/');
                    if (separator <= 0 || separator == entry.Name.Length - 1)
                        throw new InvalidDataException("Invalid package identity: " + entry.Name);
                    string? contentHash = library.TryGetProperty("sha512", out var hash) ? hash.GetString() : null;
                    if (contentHash is not { Length: 88 } || Convert.FromBase64String(contentHash).Length != 64)
                        throw new InvalidDataException("Missing package content hash: " + entry.Name);
                    var roles = entry.Value.EnumerateObject()
                        .Where(p => p.Value.ValueKind == JsonValueKind.Object && p.Name != "dependencies")
                        .Select(p => new { role = p.Name, assets = p.Value.EnumerateObject()
                            .Select(a => a.Name).Order(StringComparer.Ordinal).ToArray() }).ToArray();
                    packages.Add(new { id = entry.Name[..separator], version = entry.Name[(separator + 1)..],
                        contentHash, target = target.Name, roles });
                }
                assetIdentity = new { path = assets, byteLength = pin.Length, sha256 = pin.Sha };
            }
            string lockPath = instance.GetPropertyValue("NuGetLockFilePath");
            if (string.IsNullOrEmpty(lockPath))
                lockPath = Path.Combine(Path.GetDirectoryName(instance.FullPath)!, "packages.lock.json");
            else if (!Path.IsPathFullyQualified(lockPath))
                lockPath = Path.GetFullPath(lockPath, Path.GetDirectoryName(instance.FullPath)!);
            lockPath = Path.GetFullPath(lockPath);
            bool lockExists = File.Exists(lockPath);
            if (ancestorProbes.TryGetValue(lockPath, out bool previousLock) && previousLock != lockExists)
                throw new InvalidDataException("Package lock changed during evaluation.");
            ancestorProbes[lockPath] = lockExists;
            if (lockExists)
            {
                Require(lockPath);
                var lockPin = pins[lockPath];
                lockIdentity = new { path = lockPath, byteLength = lockPin.Length, sha256 = lockPin.Sha };
            }
            else if (instance.GetPropertyValue("RestoreLockedMode").Equals("true", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Locked restore requires a pinned package lock.");
            nodes.Add(new { path = instance.FullPath, projectSha256 = pins[instance.FullPath].Sha, globalProperties = instance.GlobalProperties,
                targetFramework = instance.GetPropertyValue("TargetFramework"),
                configuration = instance.GetPropertyValue("Configuration"),
                sdkVersion = instance.GetPropertyValue("NETCoreSdkVersion"),
                msbuildVersion = instance.GetPropertyValue("MSBuildVersion"),
                references = node.ProjectReferences.OrderBy(n => n.ProjectInstance.FullPath, Paths)
                    .Select(n => new { path = n.ProjectInstance.FullPath, globalProperties = n.ProjectInstance.GlobalProperties }).ToArray(),
                items = ObserveItems(evaluated, instance),
                imports, projectAssets = assetIdentity, packageLock = lockIdentity, packages, projectTargets });
        }
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .OrderBy(a => a.Location, Paths).Select(a =>
            {
                Require(a.Location);
                return new { identity = a.FullName, mvid = a.ManifestModule.ModuleVersionId,
                    path = a.Location, sha256 = pins[a.Location].Sha };
            }).ToArray();
        // Rescan SDK membership and rehash retained handles after evaluation.
        foreach (string file in Files(sdk)) Require(file);
        foreach (string file in pins.Keys) Check(file);
        if (EnvironmentDigest() != environmentIdentity)
            throw new InvalidDataException("Evaluation environment changed.");
        foreach (var probe in ancestorProbes)
            if (File.Exists(probe.Key) != probe.Value || Directory.Exists(probe.Key))
                throw new InvalidDataException("Ancestor probe changed during evaluation: " + probe.Key);
        return new { manifestSha256 = manifestSha, rootProject = project, sdkDirectory = sdk,
            globalProperties = globals, nodes, verifiedFileCount = pins.Count,
            environmentSha256 = environmentIdentity,
            runtime = new { framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                processPath = Environment.ProcessPath, assemblies },
            ancestorProbes = ancestorProbes.OrderBy(p => p.Key, Paths)
                .Select(p => new { path = p.Key, exists = p.Value }).ToArray(),
            directoryMembership = directoryMembership.OrderBy(p => p.Key, Paths)
                .Select(p => new { path = p.Key, sha256 = p.Value }).ToArray(),
            files = pins.OrderBy(p => p.Key, Paths).Select(p =>
                new { path = p.Key, byteLength = p.Value.Length, sha256 = p.Value.Sha }).ToArray(),
            sdkImportsVerified = true, sdkClosureComplete = false,
            remainingEvidence = new[] { "evaluation-filesystem-negative-probes", "resolver-runtime-and-environment",
                "target-time-input-closure", "Core-package-and-Update-verifier" } };
    }

    private object[] ObserveItems(Project evaluated, Microsoft.Build.Execution.ProjectInstance instance)
    {
        var result = new List<object>();
        foreach (string kind in new[] { "ProjectReference", "PackageReference", "Analyzer", "AdditionalFiles", "AnalyzerConfigFiles" })
        {
            var left = evaluated.GetItems(kind).ToArray();
            var right = instance.GetItems(kind).ToArray();
            if (left.Length != right.Length) throw new InvalidDataException("Evaluated item count differs: " + kind);
            for (int index = 0; index < left.Length; index++)
            {
                var item = left[index];
                var other = right[index];
                var metadata = item.Metadata.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m => new { name = m.Name, value = m.EvaluatedValue }).ToArray();
                var otherMetadata = other.Metadata.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m => new { name = m.Name, value = m.EvaluatedValue }).ToArray();
                if (item.EvaluatedInclude != other.EvaluatedInclude ||
                    !JsonSerializer.SerializeToUtf8Bytes(metadata).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(otherMetadata)))
                    throw new InvalidDataException("Evaluated item differs: " + kind);
                string? path = null;
                if (kind is "ProjectReference" or "Analyzer" or "AdditionalFiles" or "AnalyzerConfigFiles")
                {
                    path = item.GetMetadataValue("FullPath");
                    Require(path);
                }
                result.Add(new { kind, order = index, include = item.EvaluatedInclude, path, metadata,
                    definingProject = item.Xml.ContainingProject.FullPath, includeExpression = item.Xml.Include,
                    updateExpression = item.Xml.Update, removeExpression = item.Xml.Remove,
                    condition = item.Xml.Condition, metadataHistory = item.Metadata.Select(ObserveMetadataHistory).ToArray() });
            }
        }
        return result.ToArray();
    }
    private object[] ObserveMetadataHistory(ProjectMetadata metadata)
    {
        var history = new List<object>();
        for (ProjectMetadata? current = metadata; current is not null; current = current.Predecessor)
        {
            if (history.Count >= 128) throw new InvalidDataException("Metadata history exceeds bounds.");
            var xml = current.Xml;
            if (xml is null) throw new InvalidDataException("Metadata provenance unavailable.");
            Require(xml.ContainingProject.FullPath);
            history.Add(new { name = current.Name, value = current.EvaluatedValue,
                owner = xml.ContainingProject.FullPath, condition = xml.Condition,
                unevaluated = current.UnevaluatedValue, line = xml.Location.Line,
                itemCondition = xml.Parent?.Condition });
        }
        history.Reverse();
        return history.ToArray();
    }
    private void Require(string path)
    {
        path = Path.GetFullPath(path);
        RejectLinks(path);
        if (!pins.TryGetValue(path, out var pin))
            throw new InvalidDataException("Unapproved SDK/import/package input: " + path);
        pin.Lease.Position = 0;
    }

    private void Check(string path)
    {
        Require(path);
        var pin = pins[path];
        if (pin.Lease.Length != pin.Length || Convert.ToHexStringLower(SHA256.HashData(pin.Lease)) != pin.Sha)
            throw new InvalidDataException("Approved input changed: " + path);
        pin.Lease.Position = 0;
        using var current = OpenFile(path);
        if (current.Length != pin.Length || Convert.ToHexStringLower(SHA256.HashData(current)) != pin.Sha)
            throw new InvalidDataException("Approved input path binding changed: " + path);
    }

    private IEnumerable<string> Files(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        int count = 0;
        while (pending.TryPop(out var directory))
        {
            RejectLinks(directory);
            var entries = Directory.EnumerateFileSystemEntries(directory).Take(MaximumFiles + 1).Order(Paths).ToArray();
            if (entries.Length > MaximumFiles) throw new InvalidDataException("Directory membership exceeds bounds.");
            string digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries)));
            if (directoryMembership.TryGetValue(directory, out var previous) && previous != digest)
                throw new InvalidDataException("SDK directory membership changed: " + directory);
            directoryMembership[directory] = digest;
            foreach (string path in entries)
            {
                if (++count > MaximumFiles) throw new InvalidDataException("SDK directory inventory exceeds bounds.");
                RejectLinks(path);
                if (Directory.Exists(path)) pending.Push(path);
                else yield return path;
            }
        }
    }

    private static string SafeChild(string root, string relative)
    {
        if (!Path.IsPathFullyQualified(root) || Path.IsPathRooted(relative) ||
            relative.Replace('\\', '/').Split('/').Any(p => p is "" or "." or "..") || relative.Contains(':'))
            throw new InvalidDataException("Invalid package asset path.");
        return Path.GetFullPath(Path.Combine(root, relative));
    }

    private static FileStream OpenFile(string path)
    {
        RejectLinks(path);
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!GetFileInformationByHandleEx(file.SafeFileHandle, 1, out var info, 24) ||
                info.Links != 1 || info.DeletePending != 0 || info.Directory != 0)
                throw new IOException("Expected a single regular pinned input: " + path);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 24)]
    private struct FileStandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint Links;
        public byte DeletePending, Directory;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle file,
        int informationClass, out FileStandardInfo data, uint size);

    private static void RejectLinks(string path)
    {
        for (FileSystemInfo? entry = File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(path);
             entry is not null; entry = entry is FileInfo f ? f.Directory : ((DirectoryInfo)entry).Parent)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked input path: " + path);
    }

    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate manifest property.");
                RejectDuplicates(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicates(item);
    }

    public void Dispose()
    {
        foreach (var pin in pins.Values) pin.Lease.Dispose();
        pins.Clear();
    }
}
