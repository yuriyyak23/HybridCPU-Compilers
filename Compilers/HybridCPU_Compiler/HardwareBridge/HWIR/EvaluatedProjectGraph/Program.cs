using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

if (args is ["project-local-imports-v1", var binlog, var binlogSha256, var projection])
{
    try { LocalImportLogReader.Project(binlog, binlogSha256, projection); }
    catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or
        UnauthorizedAccessException or NotSupportedException or InvalidOperationException or FormatException)
    {
        Console.Error.WriteLine($"REFUSED: {error.GetBaseException().GetType().Name} {(error.GetBaseException() is InvalidDataException e ? e.Message : "binlog")}");
        Environment.ExitCode = 2;
    }
    return;
}

// Native .NET projection of externally pinned MSBuild Csc task-event evidence.
// The projection remains task-event-only: it is not OS argv, file-read, or trust evidence.
if (args.Length > 0 && args[0] == "project-task-events-v1")
{
    try
    {
        if (args.Length != 4)
            throw new ArgumentException("Usage: project-task-events-v1 <task-events.json> <expected-sha256> <new-temp-output.json>");
        Console.WriteLine(CscWindowsTaskEventProjector.ProjectFile(args[1], args[2], args[3]));
        Environment.ExitCode = 0;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
        ArgumentException or System.Text.Json.JsonException or FormatException or OverflowException or
        DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
    {
        Console.Error.WriteLine("REFUSED: " + ex.Message);
        Environment.ExitCode = 2;
    }
    return;
}

// Strict pinned reconstruction of saved Csc task-time evidence. This remains
// unqualified observation assembly; the command does not confer trust/admission.
if (args.Length > 0 && args[0] == "produce-csc-execution-crosswalk-v1")
{
    Environment.ExitCode = CscExecutionCrosswalkProducer.Main(new[] { "produce" }.Concat(args.Skip(1)).ToArray());
    return;
}

if (args.Length > 0 && args[0] == "assemble-csc-observation-v2")
{
    Environment.ExitCode = CscObservationV2Assembler.Main(new[] { "assemble" }.Concat(args.Skip(1)).ToArray());
    return;
}

if (args.Length > 0 && args[0] == "prepare-csc-observation-v2-manifest")
{
    Environment.ExitCode = CscObservationV2Assembler.Main(new[] { "prepare-manifest" }.Concat(args.Skip(1)).ToArray());
    return;
}

// The raw V2 writer consumes already captured facts and has no Core dependency.
if (args.Length > 0 && args[0] == "capture-v2")
{
    Environment.ExitCode = SegmentedCscCaptureV2.Run(args.Skip(1).ToArray());
    return;
}

// Candidate-only target-free evaluation contract. This is deliberately separate
// from the existing graph v2 and Csc capture formats.
if (args.Length > 0 && args[0] == "capture-exact-evaluation-v1")
{
    Environment.ExitCode = ExactEvaluationV1.Run(args.Skip(1).ToArray());
    return;
}

if (args.Length > 0 && args[0] == "validate-compile-source-observations-v1")
{
    Environment.ExitCode = CompileSourceObservationReaderV1.Run(args.Skip(1).ToArray());
    return;
}

// Evaluate only. No MSBuild target, restore or build is executed in the input tree.
if (args.Length < 3 || !Path.IsPathFullyQualified(args[0]) || !Path.IsPathFullyQualified(args[1]) || !Path.IsPathFullyQualified(args[2]))
    throw new ArgumentException("Expected absolute project, SDK directory, new output path, optional prior source inventory, --global-property=NAME=VALUE and --compile-source-observations-v1=<new absolute sidecar path> options.");
string project = Path.GetFullPath(args[0]), sdk = Path.GetFullPath(args[1]), output = Path.GetFullPath(args[2]);
string? priorInventoryPath = null, buildRunId = null;
string? inputPinManifest = null, inputPinManifestSha = null;
bool linuxIsolated = false;
string? compileObservationSidecarPath = null;
Dictionary<string, string> globalOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
for (int i = 3; i < args.Length; i++)
{
    if (args[i] == "--linux-isolated-evaluation")
    {
        if (linuxIsolated || !OperatingSystem.IsLinux()) throw new ArgumentException("Invalid Linux evaluation mode.");
        linuxIsolated = true;
        continue;
    }
    if (args[i].StartsWith("--build-run-id=", StringComparison.Ordinal))
    {
        string id = args[i]["--build-run-id=".Length..];
        if (buildRunId is not null || string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl))
            throw new ArgumentException("Expected one bounded build run identity.");
        buildRunId = id;
        continue;
    }
    if (args[i].StartsWith("--input-pin-manifest=", StringComparison.Ordinal))
    {
        if (inputPinManifest is not null) throw new ArgumentException("Duplicate input pin manifest.");
        inputPinManifest = args[i]["--input-pin-manifest=".Length..];
        continue;
    }
    if (args[i].StartsWith("--input-pin-manifest-sha256=", StringComparison.Ordinal))
    {
        if (inputPinManifestSha is not null) throw new ArgumentException("Duplicate manifest pin.");
        inputPinManifestSha = args[i]["--input-pin-manifest-sha256=".Length..];
        continue;
    }
    const string propertyPrefix = "--global-property=";
    if (args[i].StartsWith(propertyPrefix, StringComparison.Ordinal))
    {
        string assignment = args[i][propertyPrefix.Length..];
        int equals = assignment.IndexOf('=');
        if (equals < 1 || equals == assignment.Length - 1 || assignment.Contains('\0'))
            throw new ArgumentException("Global property must be --global-property=NAME=VALUE.");
        if (!globalOverrides.TryAdd(assignment[..equals], assignment[(equals + 1)..]))
            throw new ArgumentException("Duplicate global property override: " + assignment[..equals]);
    }
    else if (args[i].StartsWith("--compile-source-observations-v1=", StringComparison.Ordinal))
    {
        string value = args[i]["--compile-source-observations-v1=".Length..];
        if (!Path.IsPathFullyQualified(value) || compileObservationSidecarPath is not null)
            throw new ArgumentException("Compile-source observation sidecar must be one new absolute path.");
        compileObservationSidecarPath = Path.GetFullPath(value);
    }
    else if (priorInventoryPath is null && Path.IsPathFullyQualified(args[i])) priorInventoryPath = Path.GetFullPath(args[i]);
    else throw new ArgumentException("Unrecognized evaluator argument: " + args[i]);
}
DirectoryInfo projectDirectory = new DirectoryInfo(Path.GetDirectoryName(project)!);
// For /src/project.csproj the parent is the volume root, not a model tree.
string modelRoot = projectDirectory.Parent is { Parent: not null } parentDirectory
    ? parentDirectory.FullName : projectDirectory.FullName;
string compilerRoot = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "HybridCPU Compilers"));
static bool Under(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
    path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
const long maximumObservedCompileSourceBytes = 128L * 1024 * 1024;
static object ObserveCompileSource(string path, int order)
{
    // Keep compileFiles as the stable v2 path projection used by existing consumers.
    // This additive observation records exact bytes when available without treating a
    // missing/generated/unreadable source as an empty file or as a zero-output result.
    if (!File.Exists(path)) return new { path, order, status = "EvidenceUnavailable", reason = "file-missing", byteLength = (long?)null, sha256 = (string?)null };
    try
    {
        using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maximumObservedCompileSourceBytes)
            return new { path, order, status = "EvidenceUnavailable", reason = "source-exceeds-128MiB", byteLength = (long?)null, sha256 = (string?)null };
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long length = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            length += read;
            if (length > maximumObservedCompileSourceBytes)
                return new { path, order, status = "EvidenceUnavailable", reason = "source-exceeds-128MiB", byteLength = (long?)null, sha256 = (string?)null };
            hash.AppendData(buffer, 0, read);
        }
        return new { path, order, status = "Observed", reason = (string?)null, byteLength = (long?)length, sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() };
    }
    catch (IOException)
    {
        return new { path, order, status = "EvidenceUnavailable", reason = "source-read-failed", byteLength = (long?)null, sha256 = (string?)null };
    }
    catch (UnauthorizedAccessException)
    {
        return new { path, order, status = "EvidenceUnavailable", reason = "source-read-failed", byteLength = (long?)null, sha256 = (string?)null };
    }
}
if (Under(output, sdk) || Under(output, modelRoot) || Under(output, compilerRoot)) throw new InvalidOperationException("Output inside an input tree is forbidden.");
for (DirectoryInfo? parent = new DirectoryInfo(Path.GetDirectoryName(output)!); parent is not null; parent = parent.Parent)
    if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Linked output ancestor is forbidden.");
if (File.Exists(output) || !File.Exists(Path.Combine(sdk, "MSBuild.dll")) || !Directory.Exists(Path.Combine(sdk, "Sdks")))
    throw new InvalidOperationException("Output exists or SDK directory is invalid.");
if (compileObservationSidecarPath is not null)
{
    if (File.Exists(compileObservationSidecarPath) || Directory.Exists(compileObservationSidecarPath) ||
        Under(compileObservationSidecarPath, modelRoot) || Under(compileObservationSidecarPath, compilerRoot) ||
        Under(compileObservationSidecarPath, sdk) || compileObservationSidecarPath.Equals(output, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Compile-source observation sidecar must be a new output outside all input trees.");
    for (DirectoryInfo? parent = new DirectoryInfo(Path.GetDirectoryName(compileObservationSidecarPath)!); parent is not null; parent = parent.Parent)
        if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Linked sidecar output ancestor is forbidden.");
}
Environment.SetEnvironmentVariable("MSBuildSDKsPath", Path.Combine(sdk, "Sdks"));
Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(sdk, "MSBuild.dll"));
Dictionary<string, string> globals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{ ["Configuration"] = "Debug", ["EnableInternalTestHooks"] = "true" };
foreach (KeyValuePair<string, string> property in globalOverrides) globals[property.Key] = property.Value;
if ((inputPinManifest is null) != (inputPinManifestSha is null))
    throw new ArgumentException("Input pin manifest and independent SHA-256 must be supplied together.");
if (buildRunId is not null && (inputPinManifest is null ||
    !globalOverrides.ContainsKey("Configuration") ||
    !globalOverrides.TryGetValue("EnableInternalTestHooks", out var hooks) ||
    !string.Equals(hooks, "false", StringComparison.OrdinalIgnoreCase)))
    throw new ArgumentException("Build correlation requires manifest pins, explicit Configuration and EnableInternalTestHooks=false.");
if (linuxIsolated && (buildRunId is null || inputPinManifest is null))
    throw new ArgumentException("Linux isolated evaluation requires build identity and independent input pins.");
if (SdkImportClosureV1.IsSolution(project) || inputPinManifest is not null &&
    !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
    throw new ArgumentException("Select a .csproj root and supply the pinned SolutionPath global for solution capture.");
using SdkImportClosureV1? closure = inputPinManifest is null ? null :
    SdkImportClosureV1.Open(inputPinManifest, inputPinManifestSha!, project, sdk, globals, linuxIsolated);
if (globals.TryGetValue("SolutionPath", out var solutionPath))
{
    if (closure is null || !Path.IsPathFullyQualified(solutionPath) ||
        !string.Equals(Path.GetFullPath(solutionPath), solutionPath, StringComparison.OrdinalIgnoreCase) ||
        !globals.TryGetValue("Platform", out var solutionPlatform) || string.IsNullOrWhiteSpace(solutionPlatform) ||
        !globals.TryGetValue("Configuration", out var solutionConfiguration) || string.IsNullOrWhiteSpace(solutionConfiguration) ||
        !SdkImportClosureV1.IsSolution(solutionPath) ||
        closure.PinnedFile(solutionPath).Length is < 1 or > 16 * 1024 * 1024)
        throw new InvalidDataException("SolutionPath requires a bounded pinned solution before evaluation.");
    string solutionDirectory = Path.GetDirectoryName(solutionPath)!;
    if (Under(output, solutionDirectory) ||
        compileObservationSidecarPath is not null && Under(compileObservationSidecarPath, solutionDirectory))
        throw new InvalidOperationException("Output inside the solution tree is forbidden.");
}
using ProjectCollection collection = new ProjectCollection();
ProjectGraph graph = new ProjectGraph(new ProjectGraphEntryPoint(project, globals), collection);
if (graph.ProjectNodes.Count > 100) throw new InvalidDataException("Project graph exceeds limit.");
foreach (ProjectGraphNode? node in graph.ProjectNodes)
{
    string directory = Path.GetDirectoryName(node.ProjectInstance.FullPath)!;
    if (Under(output, directory) || compileObservationSidecarPath is not null && Under(compileObservationSidecarPath, directory))
        throw new InvalidOperationException("Evaluation output inside referenced project: " + directory);
}
if (closure is not null)
{
    // The v2 wire identity uses "|" between path and globals and ";"
    // between key=value pairs. Refuse values that cannot be encoded uniquely.
    if (graph.ProjectNodes.Any(n => n.ProjectInstance.FullPath.Contains('|') ||
        n.ProjectInstance.GlobalProperties.Any(p => p.Key.IndexOfAny(['|', ';', '=']) >= 0 ||
            p.Value.IndexOfAny(['|', ';']) >= 0)))
        throw new InvalidDataException("Evaluated global properties cannot be represented unambiguously by the v2 graph identity.");
    if (graph.ProjectNodes.Select(Identity).Distinct(StringComparer.OrdinalIgnoreCase).Count() != graph.ProjectNodes.Count)
        throw new InvalidDataException("Ambiguous project/global property identity in pinned graph.");
    closure.CheckSolutionSelection(graph);
    if (buildRunId is not null)
    {
        if (graph.EntryPointNodes.Count != 1)
            throw new InvalidDataException("CWHLS3011: build correlation requires exactly one project entry point.");
        ProjectInstance root = graph.EntryPointNodes.Single().ProjectInstance;
        if (globals.Any(pair => !root.GlobalProperties.TryGetValue(pair.Key, out var actual) ||
            actual != pair.Value) || globals.TryGetValue("Platform", out var platform) &&
            (string.IsNullOrWhiteSpace(platform) || platform != root.GetPropertyValue("Platform")))
            throw new InvalidDataException("CWHLS3011: evaluated entry point differs from the selected platform or globals.");
        string tfm = root.GetPropertyValue("TargetFramework");
        if (string.IsNullOrWhiteSpace(tfm) || tfm.Contains(';') ||
            globals.TryGetValue("TargetFramework", out var selected) && selected != tfm ||
            globals.TryGetValue("RuntimeIdentifier", out var rid) &&
                (string.IsNullOrWhiteSpace(rid) || rid.Contains(';') || rid != root.GetPropertyValue("RuntimeIdentifier")) ||
            string.IsNullOrWhiteSpace(globals["Configuration"]) ||
            root.GetPropertyValue("Configuration") != globals["Configuration"] ||
            graph.ProjectNodes.Any(n => !n.ProjectInstance.GetPropertyValue("EnableInternalTestHooks")
                .Equals("false", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Build correlation requires a single selected framework, configuration and disabled hooks on every node.");
    }
}
(long Length, string Sha) ObserveFile(string path)
{
    if (closure is not null) return closure.PinnedFile(path);
    using FileStream stream = File.OpenRead(path);
    return (stream.Length, Convert.ToHexStringLower(SHA256.HashData(stream)));
}
static string Identity(ProjectGraphNode node) => node.ProjectInstance.FullPath + "|" + string.Join(";", node.ProjectInstance.GlobalProperties.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => p.Key + "=" + p.Value));
var nodes = graph.ProjectNodes.OrderBy(Identity, StringComparer.OrdinalIgnoreCase).Select(node =>
{
    ProjectInstance instance = node.ProjectInstance;
    string[] files = instance.GetItems("Compile").Select(item => item.GetMetadataValue("FullPath")).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    string assetsPath = instance.GetPropertyValue("ProjectAssetsFile");
    object? assets = null;
    if (Path.IsPathFullyQualified(assetsPath) && File.Exists(assetsPath))
    {
        (long Length, string Sha) observed = ObserveFile(assetsPath);
        assets = new { path = assetsPath, length = observed.Length, sha256 = observed.Sha };
    }
    var evaluatedItems = new[] { "Reference", "PackageReference", "FrameworkReference", "Analyzer" }.ToDictionary(kind => kind,
        kind => instance.GetItems(kind).Select(item => new { identity = item.EvaluatedInclude,
            fullPath = item.GetMetadataValue("FullPath"), version = item.GetMetadataValue("Version"),
            hintPath = item.GetMetadataValue("HintPath"), aliases = item.GetMetadataValue("Aliases"),
            privateAssets = item.GetMetadataValue("PrivateAssets"), includeAssets = item.GetMetadataValue("IncludeAssets"),
            excludeAssets = item.GetMetadataValue("ExcludeAssets"),
            fileSha256 = kind == "Analyzer" && File.Exists(item.GetMetadataValue("FullPath"))
                ? ObserveFile(item.GetMetadataValue("FullPath")).Sha : null }).OrderBy(item => item.identity, StringComparer.OrdinalIgnoreCase).ToArray());
    return new { id = Identity(node), project = instance.FullPath, globalProperties = instance.GlobalProperties,
        properties = new { configuration = instance.GetPropertyValue("Configuration"), targetFramework = instance.GetPropertyValue("TargetFramework"),
            targetFrameworks = instance.GetPropertyValue("TargetFrameworks"), defineConstants = instance.GetPropertyValue("DefineConstants"),
            enableInternalTestHooks = instance.GetPropertyValue("EnableInternalTestHooks"), assemblyName = instance.GetPropertyValue("AssemblyName") },
        compileFiles = files, projectAssets = assets, evaluatedItems,
        references = node.ProjectReferences.Select(Identity).Order(StringComparer.OrdinalIgnoreCase).ToArray() };
}).ToArray();
object? inventoryAudit = null;
if (priorInventoryPath is not null)
{
    FileInfo inventoryFile = new FileInfo(priorInventoryPath);
    if (!inventoryFile.Exists || inventoryFile.Length is < 1 or > 32 * 1024 * 1024 || (inventoryFile.Attributes & FileAttributes.ReparsePoint) != 0)
        throw new InvalidDataException("Prior source inventory is missing, linked or oversized.");
    byte[] inventoryBytes = File.ReadAllBytes(inventoryFile.FullName);
    using JsonDocument inventoryDoc = JsonDocument.Parse(inventoryBytes, new JsonDocumentOptions { MaxDepth = 64 });
    JsonElement inventory = inventoryDoc.RootElement;
    if (inventory.GetProperty("schema").GetString() != "circuitweave.source-coverage-index/v1" ||
        inventory.GetProperty("disposition").GetString() != "incomplete-unqualified")
        throw new InvalidDataException("Unsupported prior source inventory.");
    JsonElement imports = inventory.GetProperty("msbuildImports");
    if (imports.GetProperty("schema").GetString() != "hardwarebridge.msbuild-import-graph/v1")
        throw new InvalidDataException("Prior evaluated imports are unavailable.");
    JsonElement[] previousProjects = new[] { imports.GetProperty("root") }.Concat(imports.GetProperty("projects").EnumerateArray()).ToArray();
    if (previousProjects.Length > 100 || previousProjects.Select(p => Path.GetFullPath(p.GetProperty("project").GetString()!)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != previousProjects.Length)
        throw new InvalidDataException("Prior project identities are duplicated or exceed limits.");
    Dictionary<string, JsonElement> projectsByPath = previousProjects.ToDictionary(p => Path.GetFullPath(p.GetProperty("project").GetString()!), StringComparer.OrdinalIgnoreCase);
    var projectResults = nodes.Select(node =>
    {
        if (!projectsByPath.TryGetValue(node.project, out JsonElement previous))
            return new { project = node.project, previousFound = false, added = Array.Empty<string>(), removed = Array.Empty<string>(), propertyDifferences = new[] { "project missing from prior independent evaluations" } };
        HashSet<string> oldFiles = previous.GetProperty("compileFiles").EnumerateArray().Select(x => Path.GetFullPath(x.GetString()!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> newFiles = node.compileFiles.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> differences = new List<string>();
        foreach ((string? name, string? current) in new[] { ("configuration", node.properties.configuration), ("targetFramework", node.properties.targetFramework), ("defineConstants", node.properties.defineConstants), ("enableInternalTestHooks", node.properties.enableInternalTestHooks) })
            if (previous.GetProperty(name).GetString() != current) differences.Add(name + ": prior=" + previous.GetProperty(name).GetString() + "; current=" + current);
        return new { project = node.project, previousFound = true, added = newFiles.Except(oldFiles, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(), removed = oldFiles.Except(newFiles, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(), propertyDifferences = differences.ToArray() };
    }).ToArray();
    string[] absentProjects = projectsByPath.Keys.Except(nodes.Select(n => n.project), StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    Dictionary<string, (long Length, string Hash)> identities = new Dictionary<string, (long Length, string Hash)>(StringComparer.OrdinalIgnoreCase);
    void AddIdentities(JsonElement items)
    {
        foreach (JsonElement item in items.EnumerateArray())
        {
            string path = Path.GetFullPath(item.GetProperty("path").GetString()!); long length = item.GetProperty("length").GetInt64(); string hash = item.GetProperty("sha256").GetString()!;
            if (length < 0 || length > 128L * 1024 * 1024 || hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigit(c))) throw new InvalidDataException("Invalid prior file identity.");
            if (identities.TryGetValue(path, out (long Length, string Hash) existing) && (existing.Length != length || !existing.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("Conflicting prior file identities.");
            identities[path] = (length, hash);
            if (identities.Count > 20_000) throw new InvalidDataException("Prior file identities exceed limit.");
        }
    }
    AddIdentities(inventory.GetProperty("capturedSourceFiles"));
    foreach (JsonElement prior in previousProjects) AddIdentities(prior.GetProperty("files"));
    List<object> changed = new List<object>();
    foreach ((string? path, (long Length, string Hash) expected) in identities.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
    {
        FileInfo file = new FileInfo(path);
        string? failure = !file.Exists ? "missing" : (file.Attributes & FileAttributes.ReparsePoint) != 0 ? "linked" : file.Length != expected.Length ? "length-changed" : null;
        if (failure is null)
        {
            for (DirectoryInfo? directory = file.Directory; directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) { failure = "linked-parent"; break; }
        }
        if (failure is null)
        {
            using FileStream input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!Convert.ToHexString(SHA256.HashData(input)).Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)) failure = "hash-changed";
        }
        if (failure is not null) changed.Add(new { path, reason = failure });
    }
    inventoryAudit = new { inventorySha256 = Convert.ToHexString(SHA256.HashData(inventoryBytes)).ToLowerInvariant(), checkedFileIdentities = identities.Count,
        changedFiles = changed, projects = projectResults, absentProjects,
        scope = "Current evaluation versus prior independent project evaluations, captured source and import bytes. Property differences are explicit; targets, generator output, resolved references and semantic completeness are not revalidated." };
}
object? sdkImportClosure = closure?.Verify(graph);
Dictionary<string, object?> result = new Dictionary<string, object?>
{
    ["schema"] = "hardwarebridge.evaluated-project-graph/v2", ["disposition"] = "evaluation-only-unqualified",
    ["root"] = project,
    ["rootProjectSha256"] = ObserveFile(project).Sha,
    ["sdkDirectory"] = sdk, ["globalProperties"] = globals, ["nodes"] = nodes, ["inventoryAudit"] = inventoryAudit,
    ["scope"] = "MSBuild ProjectGraph evaluated nodes, items and edges; project.assets.json bytes when present. Targets, restore freshness, resolved references, complete source generators and concurrent freshness are not established."
};
if (buildRunId is not null) result.Add("buildRunId", buildRunId);
if (sdkImportClosure is not null) result.Add("sdkImportClosure", sdkImportClosure);
// Never publish an otherwise well-formed graph after a late stability refusal.
string staging = output + "." + Guid.NewGuid().ToString("N") + ".pending";
bool ownsStaging = false;
string? sidecarStage = null;
bool sidecarInstalled = false;
string? graphDigest = null;
try
{
    long graphLength;
    using (EvaluationOutput stream = new EvaluationOutput(staging, closure is not null ? 64L << 20 :
        compileObservationSidecarPath is not null ? 128L << 20 : long.MaxValue))
    {
        ownsStaging = true;
        JsonSerializerOptions options = new JsonSerializerOptions { WriteIndented = true };
        if (compileObservationSidecarPath is null)
            JsonSerializer.Serialize(stream, result, options);
        else
        {
            using SHA256 sha = SHA256.Create();
            using (CryptoStream hashing = new CryptoStream(stream, sha, CryptoStreamMode.Write, leaveOpen: true))
                JsonSerializer.Serialize(hashing, result, options);
            graphDigest = Convert.ToHexStringLower(sha.Hash!);
            if (stream.Length > 128L * 1024 * 1024)
                throw new InvalidDataException("Graph exceeds the compile observation reader budget.");
        }
        graphLength = stream.Length;
        if (closure is not null && stream.Length > 64 * 1024 * 1024)
            throw new InvalidDataException("SDK import closure exceeds the Core reader budget.");
        stream.Flush(true);
    }
    if (compileObservationSidecarPath is not null)
    {
        object Observe(string path, int order)
        {
            if (closure is null) return ObserveCompileSource(path, order);
            (long Length, string Sha) pin = closure.PinnedFile(path);
            return new { path, order, status = "Observed", reason = (string?)null, byteLength = pin.Length, sha256 = pin.Sha };
        }
        var sidecar = new
        {
            schema = "hardwarebridge.compile-source-observations/v1",
            disposition = "unqualified-source-byte-observation",
            graphPath = output, graphByteLength = graphLength, graphSha256 = graphDigest,
            nodes = nodes.Select(node => new
            {
                id = node.id, project = node.project,
                compileFiles = node.compileFiles.Select((path, order) => Observe(path, order))
            }),
            scope = "Opt-in per-node hashes of currently readable evaluated Compile files. This is not a Csc invocation record or generated-source zero-output observation."
        };
        string path = compileObservationSidecarPath + "." + Guid.NewGuid().ToString("N") + ".pending";
        using EvaluationOutput stream = new EvaluationOutput(path, 32L << 20);
        sidecarStage = path;
        JsonSerializer.Serialize(stream, sidecar, new JsonSerializerOptions { WriteIndented = true });
        if (stream.Length > 32L * 1024 * 1024)
            throw new InvalidDataException("Compile observation sidecar exceeds the reader budget.");
        stream.Flush(true);
    }
    closure?.VerifySerializationBoundary();
    if (sidecarStage is not null)
    {
        File.Move(sidecarStage, compileObservationSidecarPath!, overwrite: false);
        sidecarStage = null;
        sidecarInstalled = true;
    }
    File.Move(staging, output, overwrite: false);
    ownsStaging = false;
}
catch (Exception error) when (sidecarInstalled && ownsStaging)
{
    // Keep both pieces for independent comparison. Never overwrite the conflicting path.
    ownsStaging = false;
    throw new IOException($"Partial publication. Sidecar {compileObservationSidecarPath} installed. " +
        $"Graph {staging} ({graphDigest}) pending for {output}. Revalidate both before recovery.", error);
}
finally
{
    if (ownsStaging) File.Delete(staging);
    if (sidecarStage is not null) File.Delete(sidecarStage);
}
Console.WriteLine($"Evaluated {nodes.Length} project graph nodes; no targets executed.");

// Synchronous JSON writers must stop at the reader's limit, even on an
// oversized evaluation that will never be published.
internal sealed class EvaluationOutput(string path, long limit)
    : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
{
    private void Check(int count)
    {
        if (count > limit - Position)
            throw new InvalidDataException($"Evaluation output exceeds {limit} bytes: {Name}");
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Check(count);
        base.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Check(buffer.Length);
        base.Write(buffer);
    }
}
