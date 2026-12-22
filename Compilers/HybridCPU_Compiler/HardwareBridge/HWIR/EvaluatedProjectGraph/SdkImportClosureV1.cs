using System.Security.Cryptography;
using System.Text.Json;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Construction;
using Microsoft.Build.Graph;
using NuGet.Packaging;
using NuGet.Versioning;
using System.Text;
using System.Reflection;
using Microsoft.Build.Execution;
using NuGet.Packaging.Core;

// A verifier for independently approved file pins. It does not resolve packages,
// execute targets, or confer compiler admission on evaluation observations.
internal sealed class SdkImportClosureV1 : IDisposable
{
    private const int MaximumFiles = 20000;
    private const long MaximumBytes = 4L * 1024 * 1024 * 1024;
    private static StringComparer Paths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, (long Length, string Sha, FileStream Lease)> pins = new(Paths);
    // The consumer binds ordinal path spelling as well as physical identity.
    // Keep an ordinal index alongside the platform collision detector.
    private readonly HashSet<string> exactPinPaths = new(StringComparer.Ordinal);
    private readonly string project;
    private readonly string sdk;
    private readonly Dictionary<string, string> globals;
    private readonly string manifestSha;
    private readonly Dictionary<string, string> directoryMembership = new(Paths);
    // Scoped to the same pinned evaluation. Keep exact names, never infer
    // membership from timestamps or from the continued existence of file handles.
    private readonly Dictionary<string, string[]> sdkEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> ancestorProbes = new(Paths);
    // Preflight probes are local stability guards. They are not observed MSBuild lookups.
    private readonly HashSet<string> preflightProjects = new(Paths);
    private readonly HashSet<string> preflightImports = new(Paths);
    private readonly string environmentIdentity = EnvironmentDigest();
    private readonly EvaluationFileSystem evaluationFiles = new();
    private string[]? verifiedAssemblySet;

    private static string EnvironmentDigest()
    {
        // Hash the complete inherited environment without publishing its values.
        KeyValuePair<string, string>[] values = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Select(p => new KeyValuePair<string, string>((string)p.Key, (string)p.Value!))
            .OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
    }

    private readonly Dictionary<string, bool> packageSearch = new(Paths);
    private readonly Dictionary<string, (string Identity, string ContentHash)> verifiedArchives = new(Paths);

    private bool ObservePackageDirectory(string path)
    {
        bool exists = ProbeDirectory(path);
        if (packageSearch.TryGetValue(path, out bool previous) && previous != exists)
            throw new InvalidDataException("Package search result changed: " + path);
        if (packageSearch.Count >= MaximumFiles && !packageSearch.ContainsKey(path))
            throw new InvalidDataException("Package search budget exceeded.");
        packageSearch[path] = exists;
        return exists;
    }

    private static bool ProbeDirectory(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException("Ambiguous package search location: " + path);
            RejectLinks(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool ProbeFile(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) != 0)
                throw new InvalidDataException("Filesystem probe resolved to a link or directory: " + path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string[] LoadedAssemblyIdentity()
    {
        return AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => a.FullName + "|" + a.ManifestModule.ModuleVersionId + "|" + Path.GetFullPath(a.Location))
            .Order(StringComparer.Ordinal).ToArray();
    }
    private void ObserveAncestors(string path)
    {
        for (DirectoryInfo? parent = new FileInfo(path).Directory; parent is not null; parent = parent.Parent)
            foreach (string name in new[] { "global.json", "Directory.Build.props", "Directory.Build.targets",
                         "Directory.Packages.props", "NuGet.Config" })
            {
                string probe = Path.Combine(parent.FullName, name);
                bool exists = ProbeFile(probe);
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
        Dictionary<string, string> globals, bool linuxIsolated = false)
    {
        if (!OperatingSystem.IsWindows() && !(linuxIsolated && OperatingSystem.IsLinux() &&
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64))
            throw new PlatformNotSupportedException("Requires Windows sharing or isolated Linux x64 read-only mounts.");
        if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Expected independent lowercase manifest SHA-256.");
        using FileStream manifest = OpenFile(manifestPath);
        long manifestLength = manifest.Length;
        if (manifestLength is < 1 or > 2 * 1024 * 1024)
            throw new InvalidDataException("Pin manifest exceeds bounds.");
        byte[] bytes = ReadPinnedDocument(manifest, (int)manifestLength, sha,
            "Pin manifest differs from independent SHA-256 or sampled length.");
        using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicates(document.RootElement);
        JsonElement root = document.RootElement;
        static string ManifestPath(JsonElement root, string field)
        {
            string? path = root.GetProperty(field).GetString();
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path)
                throw new InvalidDataException("Expected a canonical absolute manifest path: " + field);
            return path;
        }
        string contractPath = ManifestPath(root, "contractPath");
        if (root.EnumerateObject().Count() != 10 ||
            root.GetProperty("schema").GetString() != "hybridcpu.hardwarebridge.csharp-hls-exact-evaluation-contract/v1" ||
            root.GetProperty("contractVersion").GetString() != "1.0.0-rc.1" ||
            root.GetProperty("owner").GetString() != "HardwareBridge" ||
            root.GetProperty("approvalStatus").GetString() != "pending-owner-review" ||
            ManifestPath(root, "rootProject") != project || ManifestPath(root, "sdkDirectory") != sdk)
            throw new InvalidDataException("Incompatible independently pinned evaluation manifest.");
        Dictionary<string, string> properties = root.GetProperty("globalProperties").EnumerateObject().ToDictionary(p => p.Name,
            p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase);
        if (properties.Count != globals.Count || properties.Any(p => string.IsNullOrWhiteSpace(p.Key) ||
            p.Value is null || !globals.TryGetValue(p.Key, out var v) || p.Value != v))
            throw new InvalidDataException("Incoming global properties differ from approved manifest.");
        SdkImportClosureV1 result = new SdkImportClosureV1(project, sdk, globals, sha);
        try
        {
            long total = 0;
            foreach (JsonElement pin in root.GetProperty("pins").EnumerateArray())
            {
                if (result.pins.Count >= MaximumFiles || pin.EnumerateObject().Count() != 3)
                    throw new InvalidDataException("Invalid SDK pin shape or inventory count.");
                string path = pin.GetProperty("path").GetString()!;
                if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) || Path.GetFullPath(path) != path)
                    throw new InvalidDataException("Pin path must be canonical and absolute.");
                long length = pin.GetProperty("byteLength").GetInt64();
                string digest = pin.GetProperty("sha256").GetString()!;
                if (length is < 0 or > 128L * 1024 * 1024 || digest.Length != 64 ||
                    !digest.All(char.IsAsciiHexDigitLower) || (total = checked(total + length)) > MaximumBytes)
                    throw new InvalidDataException("Input pin bounds exceeded.");
                FileStream file = OpenFile(path);
                try
                {
                    if (!result.pins.TryAdd(path, (length, digest, file)))
                        throw new InvalidDataException("Duplicate input pin.");
                    result.exactPinPaths.Add(path);
                }
                catch { file.Dispose(); throw; }
                result.Check(path);
            }
            result.Check(contractPath);
            if (result.pins[contractPath].Sha != root.GetProperty("contractSha256").GetString())
                throw new InvalidDataException("Normative contract differs from manifest.");
            // Validate every installed SDK file before MSBuild can read imports,
            // resolvers or task declarations. Extra/unapproved files refuse.
            foreach (string file in result.Files(sdk)) result.Require(file);
            foreach (Assembly? assembly in new[] { typeof(Project).Assembly, typeof(NuGet.Versioning.VersionRange).Assembly,
                typeof(NuGet.Packaging.PackageArchiveReader).Assembly, typeof(NuGet.Common.ILogger).Assembly,
                typeof(NuGet.Configuration.ISettings).Assembly, typeof(NuGet.Frameworks.NuGetFramework).Assembly })
            {
                string selected = Path.Combine(sdk, assembly.GetName().Name + ".dll");
                result.Require(assembly.Location);
                result.Require(selected);
                if (result.pins[assembly.Location].Sha != result.pins[selected].Sha)
                    throw new InvalidDataException("Loaded evaluation dependency differs from the selected SDK: " + selected);
            }
            result.Require(Environment.ProcessPath ?? throw new InvalidDataException("Missing evaluator image path."));
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (!assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
                    result.Require(assembly.Location);
            result.PreflightProjects(project);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal (long Length, string Sha) PinnedFile(string path)
    {
        path = Path.GetFullPath(path);
        Require(path);
        return (pins[path].Length, pins[path].Sha);
    }

    // Inspect project XML before ProjectGraph evaluates it. Evaluation can
    // otherwise read an unpinned reference before Verify sees the graph.
    private void PreflightProjects(string root)
    {
        using ProjectCollection collection = new ProjectCollection();
        HashSet<string> active = new HashSet<string>(Paths);
        HashSet<string> visited = preflightProjects;
        HashSet<string> importsActive = new HashSet<string>(Paths);
        HashSet<string> importsVisited = preflightImports;
        HashSet<string> redirects = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath",
            "CustomBeforeMicrosoftCommonProps", "CustomAfterMicrosoftCommonProps",
            "CustomBeforeMicrosoftCommonTargets", "CustomAfterMicrosoftCommonTargets",
            "CustomBeforeMicrosoftCSharpTargets", "CustomAfterMicrosoftCSharpTargets"
        };
        if (globals.Keys.Any(redirects.Contains) ||
            globals.Keys.Any(key => key.Equals("ImportDirectoryBuildProps", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("ImportDirectoryBuildTargets", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("ImportDirectoryPackagesProps", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("CWHLS3011: redirected implicit imports require observed evaluation.");
        void VisitImports(ProjectRootElement xml, string path, int depth)
        {
            if (importsActive.Contains(path)) throw new InvalidDataException("Cyclic explicit import: " + path);
            if (depth > 0 && xml.Items.Any(i => i.ItemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Imported ProjectReference requires an explicit project preflight: " + path);
            if (importsVisited.Contains(path)) return;
            if (depth > 32 || importsVisited.Count + importsActive.Count >= MaximumFiles)
                throw new InvalidDataException("Explicit import preflight exceeds bounds.");
            importsActive.Add(path);
            if (xml.RawXml.Contains("$([", StringComparison.Ordinal))
                throw new InvalidDataException("Project property functions require separately observed evaluation inputs: " + path);
            foreach (ProjectPropertyElement? property in xml.Properties)
                if (redirects.Contains(property.Name) ||
                    property.Name.Equals("ImportDirectoryBuildProps", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("ImportDirectoryBuildTargets", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("ImportDirectoryPackagesProps", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("MSBuildProjectExtensionsPath", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("BaseIntermediateOutputPath", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("CWHLS3011: implicit import location cannot be established before evaluation: " + path);
            if (xml.Children.OfType<ProjectSdkElement>().Any() ||
                !string.IsNullOrEmpty(xml.Sdk) && xml.Sdk is not ("Microsoft.NET.Sdk" or
                "Microsoft.NET.Sdk.Web" or "Microsoft.NET.Sdk.Worker" or "Microsoft.NET.Sdk.Razor"))
                throw new InvalidDataException("Unapproved project SDK: " + xml.Sdk);
            string directory = Path.GetDirectoryName(path)!;
            foreach (ProjectImportElement? import in xml.Imports)
            {
                string expression = import.Project;
                const string here = "$(MSBuildThisFileDirectory)";
                if (expression.StartsWith(here, StringComparison.OrdinalIgnoreCase))
                    expression = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar + expression[here.Length..];
                if (!string.IsNullOrEmpty(import.Sdk) || string.IsNullOrWhiteSpace(expression) ||
                    expression.IndexOfAny(['$', '@', '%', '*', '?', ';']) >= 0)
                    throw new InvalidDataException("Project import requires an explicit pinned literal path: " + path);
                string imported = Path.GetFullPath(expression, directory);
                Require(imported);
                VisitImports(ProjectRootElement.Open(imported, collection), imported, depth + 1);
            }
            importsActive.Remove(path);
            importsVisited.Add(path);
        }
        void Visit(string path, int depth)
        {
            path = Path.GetFullPath(path);
            if (active.Contains(path)) throw new InvalidDataException("Cyclic project reference: " + path);
            if (visited.Contains(path)) return;
            if (depth > 99 || visited.Count + active.Count >= 100)
                throw new InvalidDataException("Project preflight exceeds graph bounds.");
            Require(path);
            ObserveAncestors(path);
            active.Add(path);
            ProjectRootElement xml = ProjectRootElement.Open(path, collection);
            string directory = Path.GetDirectoryName(path)!;
            // These implicit imports can themselves introduce property functions,
            // imports and project edges before ProjectGraph returns. A file hash
            // alone does not establish a literal import closure.
            foreach (string name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
                for (DirectoryInfo? parent = new DirectoryInfo(directory); parent is not null; parent = parent.Parent)
                {
                    string candidate = Path.Combine(parent.FullName, name);
                    if (!ancestorProbes[candidate]) continue;
                    VisitImports(ProjectRootElement.Open(candidate, collection), candidate, 1);
                    break;
                }
            string extensions = globals.GetValueOrDefault("MSBuildProjectExtensionsPath") ??
                globals.GetValueOrDefault("BaseIntermediateOutputPath") ?? "obj";
            if (string.IsNullOrWhiteSpace(extensions) || extensions.IndexOfAny(['$', '@', '%', '*', '?', ';']) >= 0)
                throw new InvalidDataException("Generated imports require a literal extensions path: " + path);
            foreach (string suffix in new[] { ".nuget.g.props", ".nuget.g.targets" })
            {
                string generated = Path.Combine(Path.GetFullPath(extensions, directory), Path.GetFileName(path) + suffix);
                bool exists = ProbeFile(generated);
                // Include absent generated imports in the same ordered probe
                // inventory that the independent observer and Core consume.
                if (ancestorProbes.TryGetValue(generated, out bool prior) && prior != exists)
                    throw new InvalidDataException("Generated NuGet import changed: " + generated);
                ancestorProbes[generated] = exists;
                if (exists)
                {
                    Require(generated);
                    VisitImports(ProjectRootElement.Open(generated, collection), generated, 1);
                }
            }
            VisitImports(xml, path, 0);
            foreach (ProjectItemElement? item in xml.Items.Where(i => i.ItemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase)))
            {
                if (!string.IsNullOrEmpty(item.Update) || !string.IsNullOrEmpty(item.Remove) ||
                    string.IsNullOrWhiteSpace(item.Include) ||
                    item.Include.IndexOfAny(['$', '@', '%', '*', '?', ';']) >= 0)
                    throw new InvalidDataException("ProjectReference requires a literal preflight path: " + path);
                Visit(Path.GetFullPath(item.Include, directory), depth + 1);
            }
            active.Remove(path);
            visited.Add(path);
        }
        Visit(root, 0);
    }

    // A solution selects a project configuration. It is never substituted for
    // the project root expected by the Core graph reader.
    internal static bool IsSolution(string path) =>
        path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);

    internal void CheckSolutionSelection(ProjectGraph graph)
    {
        if (!globals.TryGetValue("SolutionPath", out var path)) return;
        if (!Path.IsPathFullyQualified(path) || !Paths.Equals(Path.GetFullPath(path), path) ||
            !IsSolution(path) ||
            PinnedFile(path).Length is < 1 or > 16 * 1024 * 1024 ||
            !globals.TryGetValue("Platform", out var platform) ||
            !globals.TryGetValue("Configuration", out var configuration))
            throw new InvalidDataException("Solution selection requires pinned .sln or .slnx, Configuration and Platform.");
        // Use the deployed MSBuild parser for both formats. No fallback to a
        // directory scan or guessed default configuration on older runtimes.
        Microsoft.Build.Construction.SolutionFile solution;
        try { solution = Microsoft.Build.Construction.SolutionFile.Parse(path); }
        catch (Exception ex) when (ex is Microsoft.Build.Exceptions.InvalidProjectFileException or
            NotSupportedException or FileNotFoundException or FileLoadException)
        {
            throw new InvalidDataException("Pinned solution cannot be resolved by this MSBuild deployment.", ex);
        }
        SolutionConfigurationInSolution[] selected = solution.SolutionConfigurations.Where(c =>
            c.ConfigurationName == configuration && c.PlatformName.Replace(" ", "") == platform.Replace(" ", "")).Take(2).ToArray();
        if (selected.Length != 1) throw new InvalidDataException("Missing or ambiguous solution configuration.");
        Dictionary<string, ProjectInSolution> projects = solution.ProjectsInOrder
            .Where(p => p.ProjectType == Microsoft.Build.Construction.SolutionProjectType.KnownToBeMSBuildFormat)
            .ToDictionary(p => Path.GetFullPath(p.AbsolutePath), Paths);
        ProjectGraphNode[] roots = graph.EntryPointNodes.Where(n => Paths.Equals(n.ProjectInstance.FullPath, project)).ToArray();
        if (roots.Length != 1 || !projects.ContainsKey(project))
            throw new InvalidDataException("Solution must select exactly one evaluated hardware project entry point: " + project);
        foreach (ProjectGraphNode? node in graph.ProjectNodes)
        {
            ProjectInstance instance = node.ProjectInstance;
            if (!projects.TryGetValue(instance.FullPath, out ProjectInSolution? member) ||
                !member.ProjectConfigurations.TryGetValue(selected[0].FullName, out ProjectConfigurationInSolution? mapping) ||
                !mapping.IncludeInBuild || mapping.ConfigurationName != instance.GetPropertyValue("Configuration") ||
                mapping.PlatformName.Replace(" ", "") != instance.GetPropertyValue("Platform").Replace(" ", "") ||
                !Paths.Equals(instance.GetPropertyValue("SolutionPath"), path))
                throw new InvalidDataException("Solution mapping differs from graph: " + instance.FullPath);
            foreach (var dependency in member.Dependencies)
                if (!node.ProjectReferences.Any(edge => projects.TryGetValue(edge.ProjectInstance.FullPath, out ProjectInSolution? target) &&
                    string.Equals(target.ProjectGuid, dependency, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Solution-only dependency outside project graph: " + dependency);
        }
    }

    internal object Verify(ProjectGraph graph,
        Action<ProjectGraphNode, Project, IReadOnlyList<object>, IReadOnlyList<object>>? captureExact = null)
    {
        int remainingObservationRows = 65_536;
        List<object> sdkResolutions = [];
        string msbuildPath = Path.Combine(sdk, "MSBuild.dll");
        string sdksPath = Path.Combine(sdk, "Sdks");
        Require(msbuildPath);
        if (Environment.GetEnvironmentVariable("MSBUILD_EXE_PATH") != msbuildPath ||
            Environment.GetEnvironmentVariable("MSBuildSDKsPath") != sdksPath)
            throw new InvalidDataException("MSBuild resolver environment differs from the selected SDK.");
        if (graph.ProjectNodes.Count is < 1 or > 100) throw new InvalidDataException("Project graph exceeds bounds.");
        foreach (ProjectGraphNode? node in graph.ProjectNodes)
            if (!preflightProjects.Contains(node.ProjectInstance.FullPath))
                throw new InvalidDataException("Project instance was not covered by literal preflight: " +
                    node.ProjectInstance.FullPath);
        // The v2 consumer addresses proof nodes by project path. Multiple
        // evaluated instances of one path cannot be represented in that wire
        // format, even when their current source lists happen to be equal.
        if (graph.ProjectNodes.Select(n => n.ProjectInstance.FullPath).Distinct(Paths).Count() != graph.ProjectNodes.Count)
            throw new InvalidDataException("Multiple evaluated instances of one project require a versioned instance-addressed closure contract.");
        List<object> nodes = new List<object>();
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (!assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
                Require(assembly.Location);
        foreach (ProjectGraphNode? node in graph.ProjectNodes.OrderBy(n => n.ProjectInstance.FullPath, Paths))
        {
            ProjectInstance instance = node.ProjectInstance;
            Require(instance.FullPath);
            ObserveAncestors(instance.FullPath);
            using ProjectCollection collection = new ProjectCollection(new Dictionary<string, string>(instance.GlobalProperties,
                StringComparer.OrdinalIgnoreCase));
            // Recording duplicates preserves actual import order and provenance.
            Project evaluated = Project.FromFile(instance.FullPath, new ProjectOptions
            {
                GlobalProperties = instance.GlobalProperties,
                ProjectCollection = collection,
                LoadSettings = ProjectLoadSettings.RecordDuplicateButNotCircularImports,
                EvaluationContext = EvaluationContext.Create(EvaluationContext.SharingPolicy.Isolated, evaluationFiles)
            });
            if (evaluated.GetPropertyValue("TargetFramework") != instance.GetPropertyValue("TargetFramework") ||
                evaluated.GetPropertyValue("Configuration") != instance.GetPropertyValue("Configuration") ||
                !evaluated.GetItems("Compile").Select(i => i.EvaluatedInclude)
                    .SequenceEqual(instance.GetItems("Compile").Select(i => i.EvaluatedInclude), Paths))
                throw new InvalidDataException("Graph and import evaluation differ.");
            VerifyCompilerEvaluation(evaluated, instance);
            var imports = evaluated.ImportsIncludingDuplicates.Select((import, order) =>
            {
                Require(import.ImportedProject.FullPath);
                Require(import.ImportingElement.ContainingProject.FullPath);
                string imported = import.ImportedProject.FullPath;
                string relative = Path.GetRelativePath(sdk, imported);
                if (!preflightImports.Contains(imported) && (Path.IsPathRooted(relative) || relative == ".." ||
                    relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                    throw new InvalidDataException("CWHLS3011: import outside the preflighted project and SDK closure: " + imported);
                string sdkName = import.ImportingElement.Sdk ?? "";
                if (sdkName.Length != 0)
                {
                    var resolution = import.SdkResult;
                    if (resolution is not { Success: true } || sdkResolutions.Count >= 65_536)
                        throw new InvalidDataException("Missing or excessive SDK resolution evidence.");
                    string[] roots = new[] { resolution.Path }.Concat(resolution.AdditionalPaths ?? [])
                        .Where(root => !string.IsNullOrEmpty(root) && Path.IsPathFullyQualified(root))
                        .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
                        .Where(root => imported.StartsWith(root + Path.DirectorySeparatorChar,
                            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        .Distinct(Paths).Take(2).ToArray();
                    string version = resolution.Version ?? "";
                    if (roots.Length != 1 || roots[0].Length > 4096 || instance.FullPath.Length > 4096 ||
                        sdkName.Length > 4096 || version.Length > 4096 || sdkName.Any(char.IsControl) || version.Any(char.IsControl))
                        throw new InvalidDataException("Ambiguous SDK import resolution: " + imported);
                    sdkResolutions.Add(new { project = instance.FullPath, order, name = sdkName, version, path = roots[0] });
                }
                return new { order, path = import.ImportedProject.FullPath,
                    owner = import.ImportingElement.ContainingProject.FullPath,
                    condition = import.ImportingElement.Condition, sdk = sdkName };
            }).ToArray();
            foreach (string kind in new[] { "Compile", "EditorConfigFiles", "GlobalAnalyzerConfigFiles",
                "EmbeddedResource", "EmbeddedFiles", "AdditionalFiles", "AnalyzerConfigFiles", "Analyzer" })
                foreach (ProjectItemInstance? item in instance.GetItems(kind))
                    Require(item.GetMetadataValue("FullPath"));
            string projectDirectory = Path.GetDirectoryName(instance.FullPath)!;
            foreach (ProjectItemInstance? item in instance.GetItems("Reference"))
            {
                string hint = item.GetMetadataValue("HintPath");
                if (!string.IsNullOrWhiteSpace(hint))
                    Require(Path.GetFullPath(hint, projectDirectory));
                else if (Path.IsPathFullyQualified(item.EvaluatedInclude) ||
                         item.EvaluatedInclude.IndexOfAny(['/', '\\']) >= 0)
                    Require(Path.GetFullPath(item.EvaluatedInclude, projectDirectory));
            }
            string assets = instance.GetPropertyValue("ProjectAssetsFile");
            if (string.IsNullOrEmpty(assets) ? instance.GetItems("PackageReference").Any() ||
                instance.GetItems("ProjectReference").Any() : !Path.IsPathFullyQualified(assets))
                throw new InvalidDataException("Restored package assets are required.");
            object? assetIdentity = null;
            List<object> packages = new List<object>();
            List<object> packageObservations = [];
            Dictionary<string, string> projectLibraries = new Dictionary<string, string>(StringComparer.Ordinal);
            List<object> projectTargets = new List<object>();
            object? lockIdentity = null;
            // Keep the base TFM resolution while the assets document is open.
            // NuGet RID lock groups may contain only additions to this group.
            Dictionary<string, (string Version, string Hash)> basePackages = new Dictionary<string, (string Version, string Hash)>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(assets))
            {
                Require(assets);
                (long Length, string Sha, FileStream Lease) pin = pins[Path.GetFullPath(assets)];
                // Authenticate every declared package file, including build
                // imports, analyzer dependencies and transitive runtime assets.
                using JsonDocument document = ReadPinnedNuGetDocument(pin, assets);
                JsonElement root = document.RootElement;
                RejectDuplicates(root);
                var folders = root.GetProperty("packageFolders").EnumerateObject().Select(p => p.Name).ToArray();
                JsonElement libraries = root.GetProperty("libraries");
                Dictionary<string, HashSet<string>> packageFiles = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                Dictionary<string, string> archives = new(StringComparer.Ordinal);
                JsonElement restoredProject = root.GetProperty("project");
                JsonElement restore = restoredProject.GetProperty("restore");
                string? restoredPath = restore.GetProperty("projectPath").GetString();
                // NuGet can use machine and user configuration outside the ancestor
                // chain. Bind the actual ordered restore inputs when recorded.
                if (restore.TryGetProperty("configFilePaths", out JsonElement configs))
                {
                    HashSet<string> seenConfigs = new HashSet<string>(Paths);
                    foreach (JsonElement config in configs.EnumerateArray())
                    {
                        string? configPath = config.GetString();
                        if (string.IsNullOrWhiteSpace(configPath) || !Path.IsPathFullyQualified(configPath) ||
                            Path.GetFullPath(configPath) != configPath || !seenConfigs.Add(configPath))
                            throw new InvalidDataException("Ambiguous NuGet restore configuration path.");
                        Require(configPath);
                    }
                }
                if (restoredPath is null || !Path.IsPathFullyQualified(restoredPath) ||
                    !Paths.Equals(Path.GetFullPath(restoredPath), instance.FullPath))
                    throw new InvalidDataException("Assets belong to a different project. A fresh approved restore is required.");
                JsonElement targetFrameworks = restoredProject.GetProperty("frameworks");
                string framework = instance.GetPropertyValue("TargetFramework");
                if (string.IsNullOrEmpty(framework) || !targetFrameworks.TryGetProperty(framework, out JsonElement frameworkRecord))
                    throw new InvalidDataException("Assets do not contain the evaluated target framework.");
                // Restore must describe this node's direct edges, not merely
                // point at some other pinned project in the same graph.
                JsonElement restoreEdges = restoredProject.GetProperty("restore").GetProperty("frameworks")
                    .GetProperty(framework).GetProperty("projectReferences");
                HashSet<string> declaredEdges = instance.GetItems("ProjectReference")
                    .Where(item => !item.GetMetadataValue("ReferenceOutputAssembly").Equals("false", StringComparison.OrdinalIgnoreCase))
                    .Select(item => Path.GetFullPath(item.GetMetadataValue("FullPath"))).ToHashSet(Paths);
                HashSet<string> directProjects = new HashSet<string>(declaredEdges, Paths);
                HashSet<string> graphEdges = node.ProjectReferences.Select(edge => edge.ProjectInstance.FullPath).ToHashSet(Paths);
                foreach (JsonProperty edge in restoreEdges.EnumerateObject())
                {
                    string? path = edge.Value.GetProperty("projectPath").GetString();
                    if (path is null || !Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(edge.Name) ||
                        !Paths.Equals(Path.GetFullPath(edge.Name), Path.GetFullPath(path)) ||
                        !graphEdges.Contains(Path.GetFullPath(path)) || !declaredEdges.Remove(Path.GetFullPath(path)))
                        throw new InvalidDataException("Restored project edge differs from the evaluated graph: " + edge.Name);
                    Require(path);
                }
                if (declaredEdges.Count != 0)
                    throw new InvalidDataException("Restored target omits an evaluated project reference.");
                Dictionary<string, JsonElement> requestedPackages = frameworkRecord.TryGetProperty("dependencies", out JsonElement frameworkDependencies)
                    ? frameworkDependencies.EnumerateObject()
                        .ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                HashSet<string> direct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ProjectItemInstance? packageReference in instance.GetItems("PackageReference"))
                {
                    string id = packageReference.EvaluatedInclude;
                    if (!direct.Add(id) || !requestedPackages.TryGetValue(id, out JsonElement requested))
                        throw new InvalidDataException("Evaluated package reference is absent from target assets: " + id);
                    // NuGet gives VersionOverride precedence over Version when
                    // central package management permits overrides.
                    string requestedVersion = packageReference.GetMetadataValue("VersionOverride");
                    if (!string.IsNullOrWhiteSpace(requestedVersion) &&
                        (!instance.GetPropertyValue("ManagePackageVersionsCentrally").Equals("true", StringComparison.OrdinalIgnoreCase) ||
                         instance.GetPropertyValue("CentralPackageVersionOverrideEnabled").Equals("false", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Unapproved package version override: " + id);
                    if (string.IsNullOrWhiteSpace(requestedVersion))
                        requestedVersion = packageReference.GetMetadataValue("Version");
                    if (string.IsNullOrWhiteSpace(requestedVersion) &&
                        instance.GetPropertyValue("ManagePackageVersionsCentrally").Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        ProjectItemInstance[] centralVersions = instance.GetItems("PackageVersion")
                            .Where(item => StringComparer.OrdinalIgnoreCase.Equals(item.EvaluatedInclude, id))
                            .Take(2).ToArray();
                        if (centralVersions.Length != 1)
                            throw new InvalidDataException("Missing or ambiguous central package version: " + id);
                        requestedVersion = centralVersions[0].GetMetadataValue("Version");
                        if (string.IsNullOrWhiteSpace(requestedVersion))
                            throw new InvalidDataException("Empty central package version: " + id);
                    }
                    if (!string.IsNullOrWhiteSpace(requestedVersion) &&
                        (!requested.TryGetProperty("version", out JsonElement assetVersion) ||
                         !NuGet.Versioning.VersionRange.TryParse(requestedVersion, out VersionRange? evaluatedRange) ||
                         assetVersion.GetString() is not string rangeText ||
                         !NuGet.Versioning.VersionRange.TryParse(rangeText, out VersionRange? restoredRange) ||
                         !evaluatedRange.Equals(restoredRange)))
                        throw new InvalidDataException("Assets version range differs from evaluated PackageReference: " + id);
                }
                foreach ((string? id, JsonElement dependency) in requestedPackages)
                    if (!direct.Contains(id) && (!dependency.TryGetProperty("autoReferenced", out JsonElement automatic) ||
                        automatic.ValueKind != JsonValueKind.True))
                        throw new InvalidDataException("Unevaluated direct package in restored assets: " + id);
                foreach (JsonProperty library in libraries.EnumerateObject())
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
                    var normalizedRelative = relative.Replace('\\', '/');
                    if (!StringComparer.OrdinalIgnoreCase.Equals(normalizedRelative, library.Name))
                        throw new InvalidDataException("Package directory differs from its library identity: " + library.Name);
                    var directories = folders.Select(f => SafeChild(f, normalizedRelative)).Where(ObservePackageDirectory).ToArray();
                    if (directories.Length != 1) throw new InvalidDataException("Missing or ambiguous package directory.");
                    string declared = library.Value.GetProperty("sha512").GetString()!;
                    if (declared is not { Length: 88 } || Convert.FromBase64String(declared).Length != 64)
                        throw new InvalidDataException("Malformed NuGet content hash: " + library.Name);
                    HashSet<string> names = new HashSet<string>(Paths);
                    packageFiles.Add(library.Name, names);
                    string? archiveHashPath = null;
                    foreach (JsonElement file in library.Value.GetProperty("files").EnumerateArray())
                    {
                        string name = file.GetString()!;
                        string normalizedName = name.Replace('\\', '/');
                        string path = SafeChild(directories[0], normalizedName);
                        if (!names.Add(normalizedName))
                            throw new InvalidDataException("Duplicate package asset: " + name);
                        Require(path);
                        if (name.EndsWith(".nupkg.sha512", StringComparison.OrdinalIgnoreCase) &&
                            name.IndexOfAny(['/', '\\']) < 0)
                        {
                            if (archiveHashPath is not null || !StringComparer.OrdinalIgnoreCase.Equals(
                                    name, library.Name.Replace('/', '.') + ".nupkg.sha512"))
                                throw new InvalidDataException("Unexpected NuGet archive hash path: " + name);
                            archiveHashPath = path;
                        }
                    }
                    archives.Add(library.Name, VerifyPackageArchive(archiveHashPath, library.Name, declared));
                }
                JsonProperty[] selectedTargets = root.GetProperty("targets").EnumerateObject()
                    .Where(p => p.Name == framework || p.Name.StartsWith(framework + "/", StringComparison.Ordinal)).ToArray();
                string rid = instance.GetPropertyValue("RuntimeIdentifier");
                string selectedTarget = string.IsNullOrEmpty(rid) ? framework : framework + "/" + rid;
                if (!selectedTargets.Any(target => target.Name == selectedTarget) ||
                    !selectedTargets.Any(target => target.Name == framework))
                    throw new InvalidDataException("Assets target graph does not match the evaluated framework.");
                foreach (JsonProperty target in selectedTargets)
                    ValidateTargetPackages(target.Value, requestedPackages, projectLibraries, directProjects);
                foreach (JsonProperty target in root.GetProperty("targets").EnumerateObject())
                foreach (JsonProperty entry in target.Value.EnumerateObject())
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
                        !libraries.TryGetProperty(entry.Name, out JsonElement library) ||
                        library.GetProperty("type").GetString() != "package")
                        throw new InvalidDataException("Unsupported target library: " + entry.Name);
                    int separator = entry.Name.LastIndexOf('/');
                    if (separator <= 0 || separator == entry.Name.Length - 1)
                        throw new InvalidDataException("Invalid package identity: " + entry.Name);
                    string? contentHash = library.TryGetProperty("sha512", out JsonElement hash) ? hash.GetString() : null;
                    if (contentHash is not { Length: 88 } || Convert.FromBase64String(contentHash).Length != 64)
                        throw new InvalidDataException("Missing package content hash: " + entry.Name);
                    if (target.Name == framework)
                        basePackages.Add(entry.Name[..separator], (entry.Name[(separator + 1)..], contentHash));
                    var roles = entry.Value.EnumerateObject()
                        .Where(p => p.Value.ValueKind == JsonValueKind.Object && p.Name != "dependencies")
                        .Select(p => new { role = p.Name, assets = p.Value.EnumerateObject()
                            .Select(a => a.Name.Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray() }).ToArray();
                    foreach (var role in roles)
                    {
                            HashSet<string> unique = new HashSet<string>(Paths);
                        foreach (string asset in role.assets)
                        {
                            ValidatePackagePath(asset);
                            if (!unique.Add(asset))
                                throw new InvalidDataException("Ambiguous package asset: " + asset);
                        }
                    }
                    foreach (var role in roles)
                        if (role.role is "compile" or "runtime" or "native" or "resource" or "runtimeTargets" or
                            "contentFiles" or "build" or "buildMultiTargeting" or "buildTransitive" or "analyzers")
                            foreach (string asset in role.assets)
                            {
                                string relative = asset.Replace('\\', '/');
                                // NuGet can synthesize a sole _._ marker for a pruned group.
                                // Keep it in the assets evidence without inventing a package file.
                                if (role.assets.Length == 1 && (relative == "_._" || relative.EndsWith("/_._", StringComparison.Ordinal)))
                                {
                                    ValidatePackagePath(relative);
                                    continue;
                                }
                                if (!packageFiles[entry.Name].Contains(relative))
                                    throw new InvalidDataException("Resolved package asset absent from file inventory: " + asset);
                            }
                    packages.Add(new { id = entry.Name[..separator], version = entry.Name[(separator + 1)..],
                        contentHash, target = target.Name, roles });
                    string archivePath = archives[entry.Name];
                    // This pin covers the entire original .nupkg, including a possible signature.
                    // NuGet's contentHash and the assets file identify different byte streams.
                    packageObservations.Add(new { id = entry.Name[..separator], version = entry.Name[(separator + 1)..],
                        target = target.Name, archivePath, contentSha256 = pins[archivePath].Sha, assetsSha256 = pin.Sha });
                }
                assetIdentity = new { path = assets, byteLength = pin.Length, sha256 = pin.Sha };
            }
            string defaultLock = Path.Combine(Path.GetDirectoryName(instance.FullPath)!, "packages.lock.json");
            bool defaultExists = ProbeFile(defaultLock);
            if (defaultExists) Require(defaultLock);
            if (ancestorProbes.TryGetValue(defaultLock, out bool priorDefault) && priorDefault != defaultExists)
                throw new InvalidDataException("Default package lock changed during evaluation.");
            ancestorProbes[defaultLock] = defaultExists;
            string lockPath = instance.GetPropertyValue("NuGetLockFilePath");
            if (string.IsNullOrEmpty(lockPath))
                lockPath = defaultLock;
            else if (!Path.IsPathFullyQualified(lockPath))
                lockPath = Path.GetFullPath(lockPath, Path.GetDirectoryName(instance.FullPath)!);
            lockPath = Path.GetFullPath(lockPath);
            bool lockExists = ProbeFile(lockPath);
            if (ancestorProbes.TryGetValue(lockPath, out bool previousLock) && previousLock != lockExists)
                throw new InvalidDataException("Package lock changed during evaluation.");
            ancestorProbes[lockPath] = lockExists;
            if (lockExists)
            {
                Require(lockPath);
                (long Length, string Sha, FileStream Lease) lockPin = pins[lockPath];
                if (assetIdentity is not null)
                {
                    using JsonDocument packageLock = ReadPinnedNuGetDocument(lockPin, lockPath);
                    CheckPackageLock(packageLock.RootElement, instance.GetPropertyValue("TargetFramework"), basePackages);
                }
                lockIdentity = new { path = lockPath, byteLength = lockPin.Length, sha256 = lockPin.Sha };
            }
            else if (instance.GetPropertyValue("RestoreLockedMode").Equals("true", StringComparison.OrdinalIgnoreCase) ||
                instance.GetPropertyValue("RestorePackagesWithLockFile").Equals("true", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Locked restore requires a pinned package lock.");
            object[] updateEffects = ItemOperationTrace.Observe(evaluated, instance);
            if ((long)packageObservations.Count + updateEffects.Length > remainingObservationRows)
                throw new InvalidDataException("Too many graph observations.");
            remainingObservationRows -= packageObservations.Count + updateEffects.Length;
            nodes.Add(new { path = instance.FullPath, projectSha256 = pins[instance.FullPath].Sha, globalProperties = instance.GlobalProperties,
                targetFramework = instance.GetPropertyValue("TargetFramework"),
                configuration = instance.GetPropertyValue("Configuration"),
                sdkVersion = instance.GetPropertyValue("NETCoreSdkVersion"),
                msbuildVersion = instance.GetPropertyValue("MSBuildVersion"),
                references = node.ProjectReferences.OrderBy(n => n.ProjectInstance.FullPath, Paths)
                    .Select(n => new { path = n.ProjectInstance.FullPath, globalProperties = n.ProjectInstance.GlobalProperties }).ToArray(),
                items = ObserveItems(evaluated, instance),
                imports, projectAssets = assetIdentity, packageLock = lockIdentity, packages, projectTargets,
                observations = new { schema = "hardwarebridge.item-observations/v1", packages = packageObservations, updateEffects } });
            // Use the very instance whose imports and item provenance were checked.
            // The callback must finish before the node collection is disposed.
            captureExact?.Invoke(node, evaluated, packages, updateEffects);
        }
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .OrderBy(a => a.Location, Paths).Select(a =>
            {
                Require(a.Location);
                FileStream image = pins[a.Location].Lease;
                using PEReader pe = new PEReader(image, PEStreamOptions.LeaveOpen);
                MetadataReader metadata = pe.GetMetadataReader();
                Guid mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
                if (mvid == Guid.Empty || mvid != a.ManifestModule.ModuleVersionId ||
                    !metadata.IsAssembly || metadata.GetAssemblyDefinition().GetAssemblyName().FullName != a.FullName)
                    throw new InvalidDataException("Loaded module differs from pinned evaluator image: " + a.Location);
                return new { identity = a.FullName, mvid = a.ManifestModule.ModuleVersionId,
                    path = a.Location, sha256 = pins[a.Location].Sha };
            }).ToArray();
        // Rescan SDK membership after evaluation and again before publication.
        foreach (string file in Files(sdk)) Require(file);
        // Recheck every retained handle and path at the final serialization boundary.
        if (assemblies.Select(a => a.identity).Distinct(StringComparer.Ordinal).Count() != assemblies.Length)
            throw new InvalidDataException("Ambiguous managed assembly identity.");
        verifiedAssemblySet = LoadedAssemblyIdentity();
        if (EnvironmentDigest() != environmentIdentity || !verifiedAssemblySet.SequenceEqual(assemblies.Select(a => a.identity + "|" + a.mvid + "|" + Path.GetFullPath(a.path)).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("Evaluation environment or loaded assembly set changed.");
        foreach (KeyValuePair<string, bool> probe in ancestorProbes)
            if (ProbeFile(probe.Key) != probe.Value)
                throw new InvalidDataException("Filesystem probe changed during evaluation: " + probe.Key);
        string[] negativeProbes = evaluationFiles.Snapshot(ancestorProbes.Concat(packageSearch)
            .Where(probe => !probe.Value).Select(probe => probe.Key), sdkResolutions.Count);
        return new { manifestSha256 = manifestSha, rootProject = project, sdkDirectory = sdk,
            evaluationEvidence = new { schema = "hardwarebridge.evaluation-evidence/v1", msbuildPath, sdksPath,
                processSha256 = pins[Environment.ProcessPath!].Sha, environmentSha256 = environmentIdentity,
                negativeProbes, sdkResolutions },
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

    internal void VerifySerializationBoundary()
    {
        evaluationFiles.Verify();
        if (verifiedAssemblySet is null || EnvironmentDigest() != environmentIdentity ||
            !LoadedAssemblyIdentity().SequenceEqual(verifiedAssemblySet, StringComparer.Ordinal))
            throw new InvalidDataException("Evaluation environment or loaded assembly set changed before serialization completed.");
        foreach (KeyValuePair<string, bool> probe in ancestorProbes)
            if (ProbeFile(probe.Key) != probe.Value)
                throw new InvalidDataException("Filesystem probe changed before serialization completed: " + probe.Key);
        foreach (KeyValuePair<string, bool> probe in packageSearch)
            if (ProbeDirectory(probe.Key) != probe.Value)
                throw new InvalidDataException("Package search changed before publication: " + probe.Key);
        foreach (string path in pins.Keys) Check(path);
        foreach (string file in Files(sdk)) Require(file);
        if (EnvironmentDigest() != environmentIdentity ||
            !LoadedAssemblyIdentity().SequenceEqual(verifiedAssemblySet, StringComparer.Ordinal))
            throw new InvalidDataException("Runtime changed while finalizing evaluation.");
    }
    // These are consistency checks between two evaluations. The actual values
    // consumed by Csc still require the launch/response and file observations.
    internal static void VerifyCompilerEvaluation(Project project, Microsoft.Build.Execution.ProjectInstance instance)
    {
        foreach (string name in new[] { "Platform", "PlatformTarget", "RuntimeIdentifier", "ProjectAssetsFile",
            "MSBuildProjectExtensionsPath", "BaseIntermediateOutputPath", "BaseOutputPath", "OutputPath",
            "TargetPath", "TargetRefPath", "TargetFrameworkIdentifier", "TargetFrameworkVersion",
            "TargetPlatformIdentifier", "TargetPlatformVersion", "SelfContained", "RuntimeFrameworkVersion",
            "AssemblyName", "OutputType", "LangVersion", "DefineConstants", "Nullable", "Optimize",
            "CheckForOverflowUnderflow", "AllowUnsafeBlocks", "Deterministic", "PathMap", "DebugType",
            "WarningsAsErrors", "WarningsNotAsErrors", "TreatWarningsAsErrors", "NoWarn", "WarningLevel",
            "Features", "CscToolPath", "CscToolExe", "RoslynTargetsPath", "MSBuildSDKsPath",
            "ManagePackageVersionsCentrally", "CentralPackageVersionOverrideEnabled", "CentralPackageTransitivePinningEnabled",
            "NuGetLockFilePath", "RestoreLockedMode", "RestorePackagesWithLockFile", "RuntimeIdentifiers",
            "ImplicitUsings", "RunAnalyzers", "RunAnalyzersDuringBuild", "AnalysisLevel", "EnforceCodeStyleInBuild",
            "ProduceReferenceAssembly", "OutputAssembly", "IntermediateOutputPath", "CompilerGeneratedFilesOutputPath",
            "RootNamespace", "SignAssembly", "AssemblyOriginatorKeyFile", "PublicSign", "DelaySign" })
            if (project.GetPropertyValue(name) != instance.GetPropertyValue(name))
                throw new InvalidDataException("Compiler property changed during evaluation: " + name);

        foreach (string kind in new[] { "Compile", "Reference", "FrameworkReference", "PackageVersion",
            "EditorConfigFiles", "GlobalAnalyzerConfigFiles", "EmbeddedResource", "EmbeddedFiles", "CompilerVisibleProperty",
            "CompilerVisibleItemMetadata" })
        {
            ProjectItemInstance[] graphItems = instance.GetItems(kind).ToArray();
            int index = 0;
            foreach (ProjectItem? item in project.GetItems(kind))
            {
                if (index >= graphItems.Length || item.EvaluatedInclude != graphItems[index].EvaluatedInclude ||
                    !item.Metadata.Select(m => (m.Name, m.EvaluatedValue)).OrderBy(m => m.Name, StringComparer.Ordinal)
                        .SequenceEqual(graphItems[index].Metadata.Select(m => (m.Name, m.EvaluatedValue))
                            .OrderBy(m => m.Name, StringComparer.Ordinal)))
                    throw new InvalidDataException("Compiler input changed during evaluation: " + kind);
                index++;
            }
            if (index != graphItems.Length)
                throw new InvalidDataException("Compiler input count changed during evaluation: " + kind);
        }
    }

    private object[] ObserveItems(Project evaluated, Microsoft.Build.Execution.ProjectInstance instance)
    {
        List<object> result = new List<object>();
        foreach (string kind in new[] { "ProjectReference", "PackageReference", "Analyzer", "AdditionalFiles", "AnalyzerConfigFiles" })
        {
            ProjectItem[] left = evaluated.GetItems(kind).ToArray();
            ProjectItemInstance[] right = instance.GetItems(kind).ToArray();
            if (left.Length != right.Length) throw new InvalidDataException("Evaluated item count differs: " + kind);
            for (int index = 0; index < left.Length; index++)
            {
                ProjectItem item = left[index];
                ProjectItemInstance other = right[index];
                Require(item.Xml.ContainingProject.FullPath);
                var metadata = item.Metadata.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m => new { name = m.Name, value = m.EvaluatedValue }).ToArray();
                var otherMetadata = other.Metadata.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m => new { name = m.Name, value = m.EvaluatedValue }).ToArray();
                if (item.EvaluatedInclude != other.EvaluatedInclude ||
                    !metadata.SequenceEqual(otherMetadata))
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
        List<object> history = new List<object>();
        for (ProjectMetadata? current = metadata; current is not null; current = current.Predecessor)
        {
            if (history.Count >= 128) throw new InvalidDataException("Metadata history exceeds bounds.");
            ProjectMetadataElement? xml = current.Xml;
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
        if (!exactPinPaths.Contains(path) || !pins.TryGetValue(path, out (long Length, string Sha, FileStream Lease) pin))
            throw new InvalidDataException("Unapproved SDK/import/package input: " + path);
        pin.Lease.Position = 0;
    }

    private void Check(string path)
    {
        Require(path);
        (long Length, string Sha, FileStream Lease) pin = pins[path];
        if (Convert.ToHexStringLower(HashPinnedFile(pin.Lease, pin.Length, HashAlgorithmName.SHA256)) != pin.Sha)
            throw new InvalidDataException("Approved input changed: " + path);
        pin.Lease.Position = 0;
        using FileStream current = OpenFile(path);
        if (OperatingSystem.IsLinux())
        {
            if (current.Length != pin.Length || LinuxIdentity(current) != LinuxIdentity(pin.Lease))
                throw new InvalidDataException("Approved Linux input path binding changed: " + path);
            return;
        }
        // The lease just authenticated the entire file. A newly opened path must
        // resolve to that same volume and 128-bit file ID, even for equal bytes.
        if (current.Length != pin.Length ||
            !ReadFileId(pin.Lease.SafeFileHandle, 18, out FileIdInfo leasedId, 24) ||
            !ReadFileId(current.SafeFileHandle, 18, out FileIdInfo currentId, 24) ||
            (leasedId.Low == 0 && leasedId.High == 0) ||
            (leasedId.Volume, leasedId.Low, leasedId.High) != (currentId.Volume, currentId.Low, currentId.High))
            throw new InvalidDataException("Approved input path binding changed: " + path);
    }

    private static byte[] HashPinnedFile(FileStream stream, long length, HashAlgorithmName algorithm)
    {
        if (stream.Length != length)
            throw new InvalidDataException("Approved input length changed.");
        using IncrementalHash hash = IncrementalHash.CreateHash(algorithm);
        Span<byte> buffer = stackalloc byte[8192];
        long remaining = length;
        while (remaining > 0)
        {
            int count = stream.Read(buffer[..(int)Math.Min(remaining, buffer.Length)]);
            if (count == 0)
                throw new InvalidDataException("Approved input became shorter while hashing.");
            hash.AppendData(buffer[..count]);
            remaining -= count;
        }
        if (stream.ReadByte() != -1 || stream.Length != length)
            throw new InvalidDataException("Approved input length changed while hashing.");
        return hash.GetHashAndReset();
    }

    private IEnumerable<string> Files(string root)
    {
        Stack<string> pending = new Stack<string>();
        pending.Push(root);
        int count = 0;
        long remaining = 64L << 20;
        int entriesRemaining = 2 * MaximumFiles;
        bool initial = sdkEntries.Count == 0;
        while (pending.TryPop(out var directory))
        {
            count++;
            RejectLinks(directory);
            var entries = Directory.EnumerateFileSystemEntries(directory)
                .Take(entriesRemaining + 1).Order(Paths).ToArray();
            if ((entriesRemaining -= entries.Length) < 0)
                throw new InvalidDataException("SDK membership exceeds bounds.");
            foreach (string entry in entries)
                if ((remaining -= System.Text.Encoding.UTF8.GetByteCount(entry)) < 0)
                    throw new InvalidDataException("SDK membership paths exceed bounds.");
            if (initial)
            {
                sdkEntries.Add(directory, entries);
                directoryMembership.Add(directory,
                    Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries))));
            }
            else if (!sdkEntries.TryGetValue(directory, out var previous) ||
                !entries.SequenceEqual(previous, StringComparer.Ordinal))
                throw new InvalidDataException("SDK directory membership changed: " + directory);
            foreach (string path in entries)
            {
                RejectLinks(path);
                if (Directory.Exists(path))
                {
                    if (pending.Count + count >= MaximumFiles)
                        throw new InvalidDataException("SDK directory inventory exceeds bounds.");
                    pending.Push(path);
                }
                else yield return path;
            }
        }
        if (count != sdkEntries.Count)
            throw new InvalidDataException("SDK directory coverage changed.");
    }

    private static string SafeChild(string root, string relative)
    {
        if (!Path.IsPathFullyQualified(root)) throw new InvalidDataException("Invalid package root.");
        ValidatePackagePath(relative);
        string normalized = relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.Combine(root, normalized));
    }

    private static void ValidatePackagePath(string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Any(char.IsControl) ||
            relative.Replace('\\', '/').Split('/').Any(p => p is "" or "." or ".." || p.EndsWith(' ') || p.EndsWith('.')))
            throw new InvalidDataException("Invalid package asset path.");
    }

    private string VerifyPackageArchive(string? sidecarPath, string identity, string declared)
    {
        if (sidecarPath is null || pins[sidecarPath].Length is < 88 or > 128)
            throw new InvalidDataException("Missing or invalid package hash file: " + identity);
        // The archive and sidecar leases live for the entire graph, and both
        // are rechecked with every other manifest pin before publication.
        string archivePath = sidecarPath[..^".sha512".Length];
        if (verifiedArchives.TryGetValue(sidecarPath, out (string Identity, string ContentHash) previous))
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(identity, previous.Identity) || declared != previous.ContentHash)
                throw new InvalidDataException("Conflicting package identity across projects: " + identity);
            return archivePath;
        }
        Require(sidecarPath);
        var sidecar = pins[sidecarPath];
        byte[] sidecarBytes = ReadPinnedDocument(sidecar.Lease, (int)sidecar.Length, sidecar.Sha,
            "Approved package hash file changed: " + identity);
        using StreamReader reader = new(new MemoryStream(sidecarBytes), System.Text.Encoding.UTF8, true);
        Require(archivePath);
        FileStream archive = pins[archivePath].Lease;
        // The global packages folder pins the complete .nupkg. Assets and lock
        // files use NuGet's content hash, which can differ for signed archives.
        string archiveHash = Convert.ToBase64String(
            HashPinnedFile(archive, pins[archivePath].Length, HashAlgorithmName.SHA512));
        if (reader.ReadToEnd().Trim() != archiveHash)
            throw new InvalidDataException("Package archive differs from .nupkg.sha512: " + identity);
        archive.Position = 0;
        using PackageArchiveReader package = new NuGet.Packaging.PackageArchiveReader(archive, leaveStreamOpen: true);
        PackageIdentity actual = package.GetIdentity();
        if (!StringComparer.OrdinalIgnoreCase.Equals(identity, actual.Id + "/" + actual.Version.ToNormalizedString()) ||
            package.GetContentHash(CancellationToken.None, () => archiveHash) != declared)
            throw new InvalidDataException("NuGet identity or content hash differs from assets: " + identity);
        verifiedArchives.Add(sidecarPath, (identity, declared));
        return archivePath;
    }

    private static byte[] ReadPinnedDocument(FileStream stream, int length, string sha, string refusal)
    {
        byte[] bytes = new byte[length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || stream.Length != length ||
            Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha)
            throw new InvalidDataException(refusal);
        return bytes;
    }

    private static JsonDocument ReadPinnedNuGetDocument((long Length, string Sha, FileStream Lease) pin, string path)
    {
        byte[] bytes = ReadPinnedDocument(pin.Lease, checked((int)pin.Length), pin.Sha,
            "Approved NuGet document changed: " + path);
        // The stream parser accepted a UTF-8 BOM. Hash the whole file before removing it.
        ReadOnlyMemory<byte> json = bytes;
        if (bytes.AsSpan().StartsWith("\uFEFF"u8)) json = json[3..];
        return JsonDocument.Parse(json);
    }

    private static void CheckPackageLock(JsonElement root, string framework,
        Dictionary<string, (string Version, string Hash)> resolved)
    {
        RejectDuplicates(root);
        if (root.GetProperty("version").GetInt32() is not (1 or 2) ||
            !root.GetProperty("dependencies").TryGetProperty(framework, out JsonElement group))
            throw new InvalidDataException("Package lock does not cover the evaluated framework: " + framework);
        HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty row in group.EnumerateObject())
        {
            if (!names.Add(row.Name))
                throw new InvalidDataException("Ambiguous lock dependency: " + row.Name);
            string? type = row.Value.GetProperty("type").GetString();
            if (type == "Project") continue;
            if (type is not ("Direct" or "Transitive" or "CentralTransitive") ||
                !resolved.Remove(row.Name, out (string Version, string Hash) asset) ||
                !NuGet.Versioning.NuGetVersion.TryParse(row.Value.GetProperty("resolved").GetString(), out NuGetVersion? version) ||
                !NuGet.Versioning.NuGetVersion.TryParse(asset.Version, out NuGetVersion? actual) ||
                !NuGet.Versioning.VersionComparer.VersionReleaseMetadata.Equals(version, actual) ||
                row.Value.GetProperty("contentHash").GetString() != asset.Hash)
                throw new InvalidDataException("Package lock differs from resolved assets: " + row.Name);
        }
        if (resolved.Count != 0)
            throw new InvalidDataException("Package lock omits resolved packages for " + framework);
    }

    private static void ValidateTargetPackages(JsonElement target, Dictionary<string, JsonElement> requested,
        Dictionary<string, string> projectLibraries, HashSet<string> directProjects)
    {
        HashSet<string> selectedProjects = new HashSet<string>(Paths);
        Dictionary<string, (NuGetVersion Version, JsonElement Row)> entries = new Dictionary<string, (NuGet.Versioning.NuGetVersion Version, JsonElement Row)>(
            StringComparer.OrdinalIgnoreCase);
        Queue<string> pending = new Queue<string>();
        foreach (JsonProperty entry in target.EnumerateObject())
        {
            int slash = entry.Name.LastIndexOf('/');
            if (slash <= 0 || !NuGet.Versioning.NuGetVersion.TryParse(entry.Name[(slash + 1)..], out NuGetVersion? version) ||
                !entries.TryAdd(entry.Name[..slash], (version, entry.Value)))
                throw new InvalidDataException("Ambiguous target library: " + entry.Name);
            if (entry.Value.GetProperty("type").ValueEquals("project"))
            {
                if (!projectLibraries.TryGetValue(entry.Name, out var path) || !selectedProjects.Add(path))
                    throw new InvalidDataException("Missing or ambiguous target project library: " + entry.Name);
                // Only direct restore edges are roots. Transitive projects must
                // be reached through dependencies of this specific TFM/RID.
                if (directProjects.Contains(path)) pending.Enqueue(entry.Name[..slash]);
            }
        }
        if (!directProjects.IsSubsetOf(selectedProjects))
            throw new InvalidDataException("Selected assets target omits a direct project library.");
        foreach ((string? id, JsonElement request) in requested)
        {
            if (!entries.TryGetValue(id, out (NuGetVersion Version, JsonElement Row) resolved) || !resolved.Row.GetProperty("type").ValueEquals("package") ||
                !request.TryGetProperty("version", out JsonElement range) ||
                range.GetString() is not string rangeText ||
                !NuGet.Versioning.VersionRange.TryParse(rangeText, out VersionRange? constraint) ||
                !constraint.Satisfies(resolved.Version))
                throw new InvalidDataException("Unsatisfied package reference in target: " + id);
            pending.Enqueue(id);
        }
        HashSet<string> reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out var id))
        {
            if (!reachable.Add(id) || !entries[id].Row.TryGetProperty("dependencies", out JsonElement dependencies)) continue;
            foreach (JsonProperty dependency in dependencies.EnumerateObject())
            {
                if (!entries.TryGetValue(dependency.Name, out (NuGetVersion Version, JsonElement Row) child) ||
                    dependency.Value.ValueKind != JsonValueKind.String ||
                    dependency.Value.GetString() is not string dependencyRange ||
                    !NuGet.Versioning.VersionRange.TryParse(dependencyRange, out VersionRange? required) ||
                    !required.Satisfies(child.Version))
                    throw new InvalidDataException("Missing or unsatisfied target dependency: " + id + " -> " + dependency.Name);
                pending.Enqueue(dependency.Name);
            }
        }
        if (reachable.Count != entries.Count)
            throw new InvalidDataException("Unreachable project or package in target closure.");
    }

    internal static FileStream OpenFile(string path)
    {
        path = Path.GetFullPath(path);
        RejectLinks(path);
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        if (OperatingSystem.IsLinux())
        {
            // O_NOFOLLOW | O_NONBLOCK prevents following a replaced leaf or
            // blocking on a FIFO before the regular-file check.
            int fd = OpenLinux(path, 0x20000 | 0x800 | 0x80000);
            if (fd < 0) throw new IOException("Cannot open pinned input: " + path);
            handle = new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)fd, true);
        }
        else if (OperatingSystem.IsWindows())
        {
            // OPEN_EXISTING | FILE_FLAG_OPEN_REPARSE_POINT, with read sharing only.
            handle = CreateFileWindows(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                throw new IOException("Cannot open pinned input: " + path);
            }
        }
        else throw new PlatformNotSupportedException();

        FileStream? file = null;
        try
        {
            file = new FileStream(handle, FileAccess.Read);
            if (OperatingSystem.IsLinux())
            {
                _ = LinuxIdentity(file);
                string? final = new FileInfo("/proc/self/fd/" + handle.DangerousGetHandle().ToInt64()).LinkTarget;
                if (final is null || !Paths.Equals(final, path))
                    throw new IOException("Pinned Linux handle resolved outside its expected path: " + path);
                return file;
            }
            if (!ReadAttributeTag(handle, 9, out AttributeTagInfo attributes, 8) ||
                (attributes.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                !GetFileInformationByHandleEx(file.SafeFileHandle, 1, out FileStandardInfo info, 24) ||
                info.Links != 1 || info.DeletePending != 0 || info.Directory != 0)
                throw new IOException("Expected a single regular pinned input: " + path);
            StringBuilder buffer = new System.Text.StringBuilder(32768);
            uint size = GetFinalPathName(handle, buffer, (uint)buffer.Capacity, 0);
            if (size == 0 || size >= buffer.Capacity)
                throw new IOException("Cannot resolve pinned input handle: " + path);
            string finalPath = buffer.ToString();
            if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                finalPath = @"\\" + finalPath[8..];
            else if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal))
                finalPath = finalPath[4..];
            if (!Paths.Equals(finalPath, path))
                throw new IOException("Pinned Windows handle resolved outside its expected path: " + path);
            return file;
        }
        catch { file?.Dispose(); handle.Dispose(); throw; }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenLinux(string path, int flags);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileWindows(string path,
        uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public uint Attributes, ReparseTag;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool ReadAttributeTag(Microsoft.Win32.SafeHandles.SafeFileHandle file,
        int informationClass, out AttributeTagInfo data, uint size);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathName(Microsoft.Win32.SafeHandles.SafeFileHandle file,
        System.Text.StringBuilder path, uint length, uint flags);

    // Linux statx ABI. Require the mount ID as well as the inode, including on bind mounts.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [System.Runtime.InteropServices.FieldOffset(0)] public uint Mask;
        [System.Runtime.InteropServices.FieldOffset(16)] public uint Links;
        [System.Runtime.InteropServices.FieldOffset(28)] public ushort Mode;
        [System.Runtime.InteropServices.FieldOffset(32)] public ulong Inode;
        [System.Runtime.InteropServices.FieldOffset(144)] public ulong Mount;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(Microsoft.Win32.SafeHandles.SafeFileHandle fd, string path, int flags,
        uint mask, out LinuxStat stat);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "fstatvfs")]
    private static extern int StatVfs(Microsoft.Win32.SafeHandles.SafeFileHandle fd, [System.Runtime.InteropServices.Out] ulong[] fields);

    private static (ulong Mount, ulong Inode) LinuxIdentity(FileStream file)
    {
        const uint required = 0x1105; // STATX_MNT_ID | STATX_INO | STATX_NLINK | STATX_TYPE
        var fields = new ulong[32]; // Linux x64 statvfs, f_flag at 72
        if (Statx(file.SafeFileHandle, "", 0x1000, required, out LinuxStat stat) != 0 ||
            (stat.Mask & required) != required || stat.Links != 1 || (stat.Mode & 0xf000) != 0x8000 ||
            stat.Inode == 0 || StatVfs(file.SafeFileHandle, fields) != 0 || (fields[9] & 1) == 0)
            throw new IOException("Expected a single-link regular input on a read-only Linux mount.");
        return (stat.Mount, stat.Inode);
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

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume, Low, High;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool ReadFileId(Microsoft.Win32.SafeHandles.SafeFileHandle file,
        int informationClass, out FileIdInfo data, uint size);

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
            HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate manifest property.");
                RejectDuplicates(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in value.EnumerateArray()) RejectDuplicates(item);
    }

    public void Dispose()
    {
        foreach ((long Length, string Sha, FileStream Lease) pin in pins.Values) pin.Lease.Dispose();
        pins.Clear();
    }
}
