using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

internal static class ExactEvaluationV1
{
    private const string ContractSchema = "hybridcpu.hardwarebridge.csharp-hls-exact-evaluation-contract/v1";
    private const string OutputSchema = "hybridcpu.hardwarebridge.csharp-hls-exact-evaluation/v1";
    private const string OutputSchemaWithGeneratorInputs = "hybridcpu.hardwarebridge.csharp-hls-exact-evaluation/v2";
    private const string GeneratorLineageSchema = "hardwarebridge.csharp-hls-generator-lineage/v1";
    private const long MaximumManifestBytes = 2 * 1024 * 1024;
    private const long MaximumInputBytes = 128L * 1024 * 1024;
    private const int MaximumInputs = 20_000;
    private const string RefusalPrefix = "CWHB_EXACT_EVALUATION_";
    private const string ApprovedSdkRoslynHostTargets = "SdkRoslynHost.targets";
    private const string ApprovedSdkRoslynHostTargetsSha256 = "dfcb7a2a9d2411eb5c8091133c1e2fd555a1e6c880ea0650332afef500b2e8b2";
    private const string ApprovedSdkRoslynHostTargetName = "BindCompanionSdkRoslynHost";
    private const string ApprovedSdkRoslynHostTargetCondition = "'$(UseSdkRoslynForCompanion)' == 'true'";

    private sealed record Pin(string Path, long ByteLength, string Sha256);
    private sealed record Input(string Path, string LogicalPath, string Kind, int Order,
        long ByteLength, string Sha256, string ArtifactPath);
    private sealed record GeneratorInputIdentity(string Kind, string ItemType, string Include, string Path,
        int Order, IReadOnlyDictionary<string, string> EvaluatedMetadata);

    public static int Run(string[] args)
    {
        string? stagingRoot = null;
        try
        {
            const string sdkManifest = "--input-pin-manifest=";
            const string sdkDigest = "--input-pin-manifest-sha256=";
            bool sdkMode = args.Length == 5;
            if (args.Length is not (3 or 5) || !Path.IsPathFullyQualified(args[0]) || !Path.IsPathFullyQualified(args[2]) ||
                sdkMode && (!args[3].StartsWith(sdkManifest, StringComparison.Ordinal) ||
                    !args[4].StartsWith(sdkDigest, StringComparison.Ordinal)))
                throw Refuse("USAGE", "Expected exact manifest, SHA-256, new pack directory and optionally --input-pin-manifest=PATH --input-pin-manifest-sha256=SHA256.");

            string manifestPath = Path.GetFullPath(args[0]);
            string expectedManifestSha256 = args[1];
            if (expectedManifestSha256.Length != 64 || expectedManifestSha256.Any(character => !char.IsAsciiHexDigit(character)) || expectedManifestSha256.Any(char.IsUpper))
                throw Refuse("MANIFEST_SHA_FORMAT", "Expected lowercase SHA-256 for the exact manifest bytes.");
            string outputRoot = Path.GetFullPath(args[2]);
            if (Directory.Exists(outputRoot) || File.Exists(outputRoot))
                throw Refuse("OUTPUT_EXISTS", "Evidence-pack destination must be new.");
            string outputParent = Path.GetDirectoryName(outputRoot)!;
            if (!Directory.Exists(outputParent)) throw Refuse("OUTPUT_PARENT_MISSING", "Evidence-pack parent directory must already exist.");
            for (DirectoryInfo? directory = new DirectoryInfo(outputParent); directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw Refuse("OUTPUT_LINKED_ANCESTOR", "Evidence-pack output has a linked ancestor.");

            byte[] manifestBytes = ReadBounded(manifestPath, MaximumManifestBytes);
            string manifestSha256 = Hash(manifestBytes);
            if (!manifestSha256.Equals(expectedManifestSha256, StringComparison.Ordinal))
                throw Refuse("MANIFEST_SHA_MISMATCH", "Manifest bytes do not match the caller-supplied independent SHA-256.");
            using JsonDocument manifestDocument = JsonDocument.Parse(manifestBytes,
                new JsonDocumentOptions { MaxDepth = 32, CommentHandling = JsonCommentHandling.Disallow });
            JsonElement manifest = manifestDocument.RootElement;
            RejectDuplicateProperties(manifest);
            RequireExactProperties(manifest, "schema", "contractVersion", "owner", "approvalStatus", "contractPath",
                "contractSha256", "rootProject", "sdkDirectory", "globalProperties", "pins");
            RequireString(manifest, "schema", ContractSchema);
            RequireString(manifest, "contractVersion", "1.0.0-rc.1");
            RequireString(manifest, "owner", "HardwareBridge");
            RequireString(manifest, "approvalStatus", "pending-owner-review");

            string normativeContractPath = FullPath(RequiredString(manifest, "contractPath"));
            string normativeContractSha256 = RequiredSha(manifest, "contractSha256");
            byte[] normativeContractBytes = ReadBounded(normativeContractPath, MaximumManifestBytes);
            if (!Hash(normativeContractBytes).Equals(normativeContractSha256, StringComparison.Ordinal))
                throw Refuse("CONTRACT_SHA_MISMATCH", "Normative contract bytes do not match contractSha256.");

            string rootProject = FullPath(RequiredString(manifest, "rootProject"));
            string sdkDirectory = FullPath(RequiredString(manifest, "sdkDirectory"));
            if (IsUnder(outputRoot, Path.GetDirectoryName(rootProject)!) || IsUnder(outputRoot, sdkDirectory))
                throw Refuse("OUTPUT_INPUT_TREE", "Evidence-pack output cannot be inside the project or SDK input tree.");
            string msbuildPath = Path.Combine(sdkDirectory, "Microsoft.Build.dll");
            if (!File.Exists(msbuildPath)) throw Refuse("SDK_MISSING", "Pinned SDK is missing Microsoft.Build.dll.");
            string sdkVersion = Path.GetFileName(sdkDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            Dictionary<string, string> globalProperties = ReadStringMap(manifest.GetProperty("globalProperties"));
            if (globalProperties.Keys.Any(key => key is not ("Configuration" or "Platform" or "TargetFramework" or "RuntimeIdentifier" or "DefineConstants" or "LangVersion" or "Nullable" or "UseSdkRoslynForCompanion") &&
                (!sdkMode || key is not ("EnableInternalTestHooks" or "SolutionPath" or "BaseIntermediateOutputPath" or
                    "MSBuildProjectExtensionsPath" or "BaseOutputPath" or "OutputPath" or "IntermediateOutputPath" or "ProjectAssetsFile"))))
                throw Refuse("GLOBAL_PROPERTY_UNSUPPORTED", "Unknown global property for this exact evaluation route.");
            if (sdkMode && (!string.Equals(globalProperties.GetValueOrDefault("EnableInternalTestHooks"), "false", StringComparison.OrdinalIgnoreCase) ||
                !rootProject.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
                throw Refuse("SDK_SELECTION", "SDK evaluation requires a selected C# project and EnableInternalTestHooks=false.");
            foreach (string key in new[] { "Configuration", "Platform", "TargetFramework", "RuntimeIdentifier" })
                if (globalProperties.TryGetValue(key, out string? value) &&
                    (string.IsNullOrWhiteSpace(value) || value.IndexOfAny([';', '|', '\r', '\n', '\0']) >= 0))
                    throw Refuse("GLOBAL_SELECTION_AMBIGUOUS", "Expected one literal selection for " + key + ".");
            if (globalProperties.TryGetValue("UseSdkRoslynForCompanion", out string? useSdkRoslynGlobal) &&
                !useSdkRoslynGlobal.Equals("false", StringComparison.OrdinalIgnoreCase))
                throw Refuse("SDK_ROSLYN_IMPORT_ACTIVE", "The pinned SdkRoslynHost.targets import requires UseSdkRoslynForCompanion=false.");
            if (!globalProperties.ContainsKey("Configuration"))
                throw Refuse("CONFIGURATION_MISSING", "Configuration must be explicit in globalProperties.");
            if (globalProperties.Keys.Any(IsForbiddenGlobalProperty))
                throw Refuse("GLOBAL_PROPERTY_FORBIDDEN", "Manifest attempts to override an MSBuild bootstrap property.");

            List<Pin> pins = ReadPins(manifest.GetProperty("pins"));
            if (pins.Sum(pin => pin.ByteLength) > 4L << 30)
                throw Refuse("INPUT_LIMIT", "Exact manifest exceeds the 4 GiB input budget.");
            if (!pins.Any(pin => SamePath(pin.Path, normativeContractPath)))
                throw Refuse("CONTRACT_PIN_MISSING", "Normative contract must appear in the exact pin set.");

            string sdkRoot = Path.GetFullPath(sdkDirectory);
            string pinnedMsbuildPath = Path.Combine(sdkRoot, "Microsoft.Build.dll");
            string loadedMsbuildPath = FullPath(typeof(Project).Assembly.Location);
            var sdkFiles = new[]
            {
                "Microsoft.Build.dll", "Microsoft.Build.Framework.dll", "Microsoft.Build.Utilities.Core.dll",
                "Microsoft.NET.StringTools.dll", "NuGet.Frameworks.dll"
            }.Select(name => Path.Combine(sdkRoot, name)).ToArray();
            if (sdkFiles.Any(path => !File.Exists(path)))
                throw Refuse("SDK_CLOSURE_MISSING", "A required evaluator SDK assembly is missing.");
            byte[] loadedMsbuildBytes = ReadBounded(loadedMsbuildPath, MaximumInputBytes);
            byte[] pinnedMsbuildBytes = ReadBounded(pinnedMsbuildPath, MaximumInputBytes);
            string loadedMsbuildSha256 = Hash(loadedMsbuildBytes);
            if (!loadedMsbuildBytes.AsSpan().SequenceEqual(pinnedMsbuildBytes))
                throw Refuse("MSBUILD_BINARY_MISMATCH", "Loaded Microsoft.Build.dll bytes differ from the selected SDK binary.");

            Dictionary<string, Pin> expectedPins = new Dictionary<string, Pin>(StringComparer.OrdinalIgnoreCase);
            foreach (Pin pin in pins)
                if (!expectedPins.TryAdd(pin.Path, pin))
                    throw Refuse("PIN_DUPLICATE", "Input pins contain duplicate paths.");
            byte[] buffer = new byte[65536];
            Pin Observe(string path, bool allowEmpty, Stream? copy = null)
            {
                using FileStream source = OpenBounded(path, MaximumInputBytes, allowEmpty);
                long length = source.Length;
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (long left = length; left > 0;)
                {
                    Span<byte> block = buffer.AsSpan(0, (int)Math.Min(left, buffer.Length));
                    source.ReadExactly(block);
                    hash.AppendData(block);
                    copy?.Write(block);
                    left -= block.Length;
                }
                if (source.ReadByte() != -1 || source.Length != length)
                    throw Refuse("FILE_CHANGED", "File length changed during read: " + path);
                return new(path, length, Convert.ToHexStringLower(hash.GetHashAndReset()));
            }
            // SDK mode authenticates the full manifest and holds its handles
            // through publication. The smaller manifest authorizes no extra reads.
            if (!sdkMode) foreach (Pin pin in pins)
            {
                if (Observe(pin.Path, pin.ByteLength == 0) != pin)
                    throw Refuse("PREFLIGHT_PIN_MISMATCH", "A manifest pin differs before evaluation: " + pin.Path);
            }
            if (!expectedPins.ContainsKey(rootProject))
                throw Refuse("PREFLIGHT_CLOSURE_MISSING", "Root project must be pinned before project evaluation: " + rootProject);
            string? missingSdkFile = sdkFiles.FirstOrDefault(path => !expectedPins.ContainsKey(path));
            if (missingSdkFile is not null)
                throw Refuse("PREFLIGHT_CLOSURE_MISSING", "Evaluator SDK assembly must be pinned before project evaluation: " + missingSdkFile);
            if (!SamePath(loadedMsbuildPath, pinnedMsbuildPath) && !expectedPins.ContainsKey(loadedMsbuildPath))
                throw Refuse("PREFLIGHT_CLOSURE_MISSING", "Loaded Microsoft.Build.dll must be pinned before project evaluation: " + loadedMsbuildPath);

            using ProjectCollection preflightCollection = new ProjectCollection();
            Dictionary<string, ProjectRootElement> preflightedProjects = new Dictionary<string, ProjectRootElement>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string?> preflightImports = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            string? PreflightApprovedImport(ProjectRootElement projectRoot, string projectPath)
            {
                if (projectRoot.Imports.Count == 0) return null;
                if (projectRoot.Imports.Count != 1)
                    throw Refuse("UNREVIEWED_IMPORT", "Only the exact pinned SdkRoslynHost.targets import is supported.");
                ProjectImportElement import = projectRoot.Imports.Single();
                if (import.Project != ApprovedSdkRoslynHostTargets || !string.IsNullOrEmpty(import.Condition) ||
                    !string.IsNullOrEmpty(import.Sdk) || !string.IsNullOrEmpty(import.Version))
                    throw Refuse("UNREVIEWED_IMPORT", "Only an unconditional literal SdkRoslynHost.targets import is supported.");
                if (!globalProperties.TryGetValue("UseSdkRoslynForCompanion", out string? useSdkRoslyn) ||
                    !useSdkRoslyn.Equals("false", StringComparison.OrdinalIgnoreCase))
                    throw Refuse("SDK_ROSLYN_IMPORT_ACTIVE", "The pinned SdkRoslynHost.targets import requires UseSdkRoslynForCompanion=false.");

                string importPath = FullPath(Path.Combine(Path.GetDirectoryName(projectPath)!, import.Project));
                if (!SamePath(Path.GetDirectoryName(importPath)!, Path.GetDirectoryName(projectPath)!) ||
                    !string.Equals(Path.GetFileName(importPath), ApprovedSdkRoslynHostTargets, StringComparison.Ordinal))
                    throw Refuse("UNREVIEWED_IMPORT", "SdkRoslynHost.targets must be the exact project-local literal import.");
                if (!expectedPins.ContainsKey(importPath))
                    throw Refuse("IMPORT_UNPINNED", "The exact SdkRoslynHost.targets file is absent from preflight pins: " + importPath);

                byte[] importedBytes = ReadBounded(importPath, MaximumInputBytes);
                if (!Hash(importedBytes).Equals(ApprovedSdkRoslynHostTargetsSha256, StringComparison.Ordinal))
                    throw Refuse("IMPORT_CONTENT_UNAPPROVED", "SdkRoslynHost.targets differs from the existing capture-contract content pin.");
                ProjectRootElement importedRoot = ProjectRootElement.Open(importPath, preflightCollection);
                if (!SamePath(FullPath(importedRoot.FullPath), importPath) || !string.IsNullOrEmpty(importedRoot.Sdk) ||
                    importedRoot.Imports.Count != 0 || importedRoot.ChooseElements.Any() || importedRoot.Targets.Count != 1)
                    throw Refuse("IMPORT_SHAPE_UNSUPPORTED", "Pinned SdkRoslynHost.targets has an unsupported import graph or target count.");
                ProjectTargetElement target = importedRoot.Targets.Single();
                if (target.Name != ApprovedSdkRoslynHostTargetName || target.BeforeTargets != "ResolveAssemblyReferences" ||
                    target.Condition != ApprovedSdkRoslynHostTargetCondition)
                    throw Refuse("IMPORT_SHAPE_UNSUPPORTED", "Pinned SdkRoslynHost.targets target identity differs from the capture contract.");
                return importPath;
            }

            void PreflightProject(string path, int depth)
            {
                path = FullPath(path);
                if (IsUnder(outputRoot, Path.GetDirectoryName(path)!))
                    throw Refuse("OUTPUT_IN_PROJECT", "Evidence destination lies inside a referenced project: " + path);
                if (depth > 32) throw Refuse("PROJECT_REFERENCE_DEPTH", "Project reference closure exceeds the supported depth.");
                if (preflightedProjects.ContainsKey(path)) return;
                if (preflightedProjects.Count >= 100)
                    throw Refuse("GRAPH_LIMIT", "Preflight exceeds 100 reachable projects.");
                if (!expectedPins.ContainsKey(path)) throw Refuse("PROJECT_UNPINNED", "A reachable ProjectReference is absent from the preflight pin set: " + path);
                ProjectRootElement root = ProjectRootElement.Open(path, preflightCollection);
                if (!string.IsNullOrEmpty(root.Sdk) || root.ChooseElements.Any())
                    throw Refuse("UNREVIEWED_IMPORT", "Candidate fixture projects cannot declare SDK attributes or Choose blocks: " + path);
                string? importPath = PreflightApprovedImport(root, path);
                ValidateProjectShape(root, path);
                for (DirectoryInfo? ancestor = new FileInfo(path).Directory; ancestor is not null; ancestor = ancestor.Parent)
                    if (File.Exists(Path.Combine(ancestor.FullName, "Directory.Build.props")) ||
                        File.Exists(Path.Combine(ancestor.FullName, "Directory.Build.targets")))
                        throw Refuse("ANCESTOR_IMPORT_PROBE", "An ancestor Directory.Build.props/targets exists in the candidate fixture path.");
                preflightedProjects.Add(path, root);
                preflightImports.Add(path, importPath);

                foreach (ProjectItemElement item in root.Items)
                {
                    if (item.ItemType is "ProjectReference" or "PackageReference")
                    {
                        if (!string.IsNullOrEmpty(item.Update))
                            throw Refuse("UPDATE_PROVENANCE_UNAVAILABLE", "Update rows require the bounded MSBuild probe implementation.");
                        if (item.ItemType == "PackageReference")
                            throw Refuse("PACKAGE_ASSETS_UNSUPPORTED", "PackageReference asset resolution is outside this isolated fixture profile.");
                        if (!string.IsNullOrEmpty(item.Condition) || item.Include.Contains('$') || item.Include.Contains('*') ||
                            item.Include.Contains('?') || item.Include.Contains(';'))
                            throw Refuse("PROJECT_REFERENCE_EXPRESSION", "Candidate ProjectReference must be an unconditional literal path.");
                        string child = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, item.Include));
                        PreflightProject(child, depth + 1);
                    }
                    if (item.ItemType == "Compile")
                    {
                        string source = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, item.Include));
                        if (!expectedPins.ContainsKey(source)) throw Refuse("SOURCE_UNPINNED", "A Compile source is absent from preflight pins: " + source);
                    }
                    if (item.ItemType == "Reference")
                    {
                        string hintPath = item.Metadata.SingleOrDefault(metadata => metadata.Name == "HintPath")?.Value ??
                            throw Refuse("REFERENCE_UNRESOLVED", "Candidate Reference requires one literal HintPath.");
                        string referencePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, hintPath));
                        if (!expectedPins.ContainsKey(referencePath))
                            throw Refuse("REFERENCE_UNPINNED", "Reference HintPath is absent from preflight pins: " + referencePath);
                    }
                }
                ProjectPropertyElement? assetsProperty = root.Properties.SingleOrDefault(property => property.Name == "ProjectAssetsFile");
                if (assetsProperty is not null)
                {
                    if (assetsProperty.Value != "$(MSBuildThisFileDirectory)project.assets.json")
                        throw Refuse("ASSETS_PATH_EXPRESSION", "Candidate assets path must use the exact project-local fixture form.");
                    string assetsPath = Path.Combine(Path.GetDirectoryName(path)!, "project.assets.json");
                    if (!expectedPins.ContainsKey(assetsPath))
                        throw Refuse("ASSETS_UNPINNED", "Project assets file is absent from preflight pins: " + assetsPath);
                }
            }
            if (!sdkMode) PreflightProject(rootProject, 0);

            Environment.SetEnvironmentVariable("MSBuildSDKsPath", Path.Combine(sdkRoot, "Sdks"));
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(sdkRoot, "MSBuild.dll"));
            using SdkImportClosureV1? closure = sdkMode ? SdkImportClosureV1.Open(FullPath(args[3][sdkManifest.Length..]),
                args[4][sdkDigest.Length..], rootProject, sdkRoot, globalProperties) : null;
            if (closure is not null)
            {
                foreach (Pin pin in pins)
                    if (closure.PinnedFile(pin.Path) != (pin.ByteLength, pin.Sha256))
                        throw Refuse("SDK_PIN_MISMATCH", "Exact input differs from the leased SDK manifest: " + pin.Path);
                if (globalProperties.TryGetValue("SolutionPath", out var solution))
                {
                    if (!SdkImportClosureV1.IsSolution(solution) || closure.PinnedFile(FullPath(solution)).Length is < 1 or > 16 * 1024 * 1024 ||
                        !globalProperties.ContainsKey("Platform") || IsUnder(outputRoot, Path.GetDirectoryName(solution)!))
                        throw Refuse("SDK_SOLUTION", "Expected pinned solution, platform and output outside the solution tree.");
                }
            }
            using ProjectCollection collection = new ProjectCollection(globalProperties);
            ProjectGraph graph = new ProjectGraph(new ProjectGraphEntryPoint(rootProject, globalProperties), collection);
            if (graph.ProjectNodes.Count is < 1 or > 100)
                throw Refuse("GRAPH_LIMIT", "Project graph node count is outside supported limits.");
            if (graph.EntryPointNodes.Count != 1 || !SamePath(graph.EntryPointNodes.Single().ProjectInstance.FullPath, rootProject) ||
                !sdkMode && !preflightedProjects.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(graph.ProjectNodes.Select(n => n.ProjectInstance.FullPath)))
                throw Refuse("GRAPH_PARITY", "Evaluated projects differ from the preflighted root and reference closure.");

            Dictionary<string, (string Kind, int Order, string LogicalPath)> discovered = new Dictionary<string, (string Kind, int Order, string LogicalPath)>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, object[]> importRows = new Dictionary<string, object[]>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, List<GeneratorInputIdentity>> generatorInputsByNode = new Dictionary<string, List<GeneratorInputIdentity>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, List<object>> updatesByNode = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, IReadOnlyList<object>> packagesByNode = new Dictionary<string, IReadOnlyList<object>>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> unrepresentedCompilerItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool conditionalReferences = false;
            ProjectGraphNode[] graphNodes = graph.ProjectNodes.OrderBy(node => ProjectIdentity(node.ProjectInstance.FullPath,
                node.ProjectInstance.GlobalProperties), StringComparer.OrdinalIgnoreCase).ToArray();
            if (graphNodes.Any(n => n.ProjectInstance.FullPath.Contains('|') ||
                n.ProjectInstance.GlobalProperties.Any(p => p.Key.IndexOfAny(['|', ';', '=']) >= 0 ||
                    p.Value.IndexOfAny(['|', ';']) >= 0)) ||
                graphNodes.Select(n => ProjectIdentity(n.ProjectInstance.FullPath, n.ProjectInstance.GlobalProperties))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() != graphNodes.Length)
                throw Refuse("GRAPH_ID_AMBIGUOUS", "Exact graph instance identities cannot be represented unambiguously.");

            void AddInput(string path, string kind, string logicalPath, int order)
            {
                string full = FullPath(path);
                if (!discovered.TryAdd(full, (kind, order, logicalPath)))
                {
                    (string Kind, int Order, string LogicalPath) previous = discovered[full];
                    if (previous.Kind != kind && !(previous.Kind == "project" && kind == "import"))
                        throw Refuse("INPUT_KIND_CONFLICT", "One exact input path has incompatible roles: " + full);
                    return;
                }
                if (discovered.Count > MaximumInputs) throw Refuse("INPUT_LIMIT", "Exact input count exceeds the limit.");
            }

            AddInput(normativeContractPath, "normative-contract", Path.GetFileName(normativeContractPath), discovered.Count);
            foreach (string sdkFile in sdkFiles) AddInput(sdkFile, "evaluator-sdk", Path.GetFileName(sdkFile), discovered.Count);
            if (!SamePath(loadedMsbuildPath, pinnedMsbuildPath))
                AddInput(loadedMsbuildPath, "evaluator-loaded-msbuild", Path.GetFileName(loadedMsbuildPath), discovered.Count);
            void CaptureNode(ProjectGraphNode node, Project project, IReadOnlyList<object> packages)
            {
                string identity = ProjectIdentity(node.ProjectInstance.FullPath, node.ProjectInstance.GlobalProperties);
                packagesByNode.Add(identity, packages);
                List<object> updateRows = new List<object>();
                updatesByNode.Add(identity, updateRows);
                if (IsUnder(outputRoot, Path.GetDirectoryName(project.FullPath)!))
                    throw Refuse("OUTPUT_IN_PROJECT", "Evidence destination lies inside a referenced project: " + project.FullPath);
                if (!sdkMode) SdkImportClosureV1.VerifyCompilerEvaluation(project, node.ProjectInstance);
                // VerifyCompilerEvaluation already checks compiler metadata. SDK
                // ObserveItems also checks references and analyzer inputs.
                if (!SameEvaluatedItems(project.GetItems("Compile"), node.ProjectInstance.GetItems("Compile")) ||
                    !sdkMode && new[] { "ProjectReference", "PackageReference", "Analyzer",
                        "AdditionalFiles", "AnalyzerConfigFiles" }.Any(type =>
                            !SameEvaluatedItems(project.GetItems(type), node.ProjectInstance.GetItems(type))) ||
                    new[] { "TargetFramework", "Configuration", "EnableDefaultItems", "EnableDefaultCompileItems" }
                    .Any(name => project.GetPropertyValue(name) != node.ProjectInstance.GetPropertyValue(name)))
                    throw Refuse("PROJECT_EVALUATION_PARITY", "Repeated evaluation differs from the ProjectGraph node: " + identity);

                AddInput(project.FullPath, "project", Path.GetFileName(project.FullPath), discovered.Count);
                IList<ResolvedImport> observedImports = sdkMode ? project.ImportsIncludingDuplicates : project.Imports;
                var imports = observedImports.Select((item, index) => new
                {
                    order = index,
                    path = FullPath(item.ImportedProject.FullPath),
                    owner = FullPath(item.ImportingElement.ContainingProject.FullPath),
                    condition = item.ImportingElement.Condition
                }).ToArray();
                string? expectedImport = sdkMode ? null : preflightImports[project.FullPath];
                if (!sdkMode && ((expectedImport is null && imports.Length != 0) ||
                    (expectedImport is not null && (imports.Length != 1 || !SamePath(imports[0].path, expectedImport) ||
                        !SamePath(imports[0].owner, project.FullPath) || imports[0].condition.Length != 0))))
                    throw Refuse("IMPORT_EVALUATION_PARITY", "Evaluated imports differ from the preflighted literal import closure: " + project.FullPath);
                importRows[identity] = imports.Cast<object>().ToArray();
                foreach (var import in imports)
                    AddInput(import.path, "msbuild-import", Path.GetFileName(import.path), discovered.Count);

                // Include every observed import owner, including repeated imports.
                // Distinct XML roots avoid duplicating declarations in the diagnostic
                // inventory while orderedImports retains the evaluation occurrences.
                ProjectRootElement[] roots = observedImports.Select(item => item.ImportedProject)
                    .Append(project.Xml).Distinct().ToArray();
                // A reference in an imported file can be conditional through
                // its import even when the item and ItemGroup have no condition.
                // The current graph contract cannot express that distinction.
                ILookup<string, string> children = observedImports.ToLookup(i => i.ImportingElement.ContainingProject.FullPath,
                    i => i.ImportedProject.FullPath, StringComparer.Ordinal);
                HashSet<string> conditionalOwners = new HashSet<string>(StringComparer.Ordinal);
                Queue<string> pendingOwners = new Queue<string>(observedImports.Where(i =>
                    !string.IsNullOrEmpty(i.ImportingElement.Condition) ||
                    !string.IsNullOrEmpty(i.ImportingElement.Parent?.Condition))
                    .Select(i => i.ImportedProject.FullPath));
                while (pendingOwners.TryDequeue(out var owner))
                    if (conditionalOwners.Add(owner))
                        foreach (var child in children[owner]) pendingOwners.Enqueue(child);
                foreach (ProjectItemElement item in roots.SelectMany(root => root.Items))
                {
                    if (item.ItemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase) &&
                        (conditionalOwners.Contains(item.ContainingProject.FullPath) ||
                         !string.IsNullOrEmpty(item.Condition) || !string.IsNullOrEmpty(item.Parent?.Condition) ||
                         item.Parent?.Parent is not ProjectRootElement))
                        conditionalReferences = true;
                    if (string.IsNullOrEmpty(item.Update) || !UpdateKinds.Contains(item.ItemType))
                        continue;
                    if (updateRows.Count >= MaximumInputs)
                        throw Refuse("INPUT_LIMIT", "Too many Update declarations.");
                    updateRows.Add(new
                    {
                        status = "EvidenceUnavailable",
                        reason = "MSBuild evaluation API does not expose a reviewed ordered Update match/checkpoint trace in this route.",
                        project = project.FullPath,
                        itemType = item.ItemType,
                        update = item.Update,
                        condition = item.Condition,
                        source = item.ContainingProject.FullPath,
                        line = item.Location.Line,
                        column = item.Location.Column,
                        groupCondition = item.Parent?.Condition
                    });
                }
                if (updateRows.Count != 0) ObserveUpdateEffects(project, updateRows);

                HashSet<string> compilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ProjectItemInstance? item in node.ProjectInstance.GetItems("Compile"))
                {
                    string source = RequiredItemPath(item);
                    if (!compilePaths.Add(source))
                        throw Refuse("DUPLICATE_COMPILE_SOURCE", "Repeated Compile in one project instance: " + source);
                    AddInput(source, "compile-source", Path.GetFileName(source), discovered.Count);
                }
                foreach (ProjectItemInstance? item in node.ProjectInstance.GetItems("Reference"))
                {
                    string referencePath = ReferencePath(node.ProjectInstance, item);
                    if (string.IsNullOrWhiteSpace(referencePath) || !File.Exists(referencePath))
                        throw Refuse("REFERENCE_UNRESOLVED", "Evaluated Reference item has no exact file path: " + item.EvaluatedInclude);
                    AddInput(referencePath, "metadata-reference", Path.GetFileName(referencePath), discovered.Count);
                }
                List<GeneratorInputIdentity> generatorInputs = [];
                (string ItemType, string Kind)[] generatorItemTypes = new (string ItemType, string Kind)[]
                {
                    ("Analyzer", "analyzer"), ("AdditionalFiles", "additional-file"),
                    ("AnalyzerConfigFiles", "analyzer-config"), ("EditorConfigFiles", "analyzer-config"),
                    ("EmbeddedFiles", "embedded-file")
                };
                foreach ((string itemType, string kind) in generatorItemTypes)
                {
                    int itemOrder = 0;
                    foreach (ProjectItemInstance? item in node.ProjectInstance.GetItems(itemType))
                    {
                        string itemPath = item.GetMetadataValue("FullPath");
                        if (string.IsNullOrWhiteSpace(itemPath))
                            itemPath = Path.IsPathFullyQualified(item.EvaluatedInclude) ? item.EvaluatedInclude :
                                Path.Combine(Path.GetDirectoryName(node.ProjectInstance.FullPath)!, item.EvaluatedInclude);
                        itemPath = FullPath(itemPath);
                        if (!File.Exists(itemPath))
                            throw Refuse("GENERATOR_INPUT_UNRESOLVED", "Evaluated generator input has no exact file: " + item.EvaluatedInclude);
                        AddInput(itemPath, "generator-input", itemType + "/" + item.EvaluatedInclude, discovered.Count);
                        generatorInputs.Add(new GeneratorInputIdentity(kind, itemType, item.EvaluatedInclude, itemPath,
                            itemOrder++, item.Metadata.ToDictionary(metadata => metadata.Name, metadata => metadata.EvaluatedValue,
                                StringComparer.Ordinal)));
                    }
                }
                generatorInputsByNode.Add(identity, generatorInputs);

                // These evaluated items can affect Csc after target execution. The
                // current exact-evaluation schema cannot represent their final
                // compiler identities. Preserve the refusal even when the SDK
                // evaluation itself succeeds.
                foreach (string type in new[] { "GlobalAnalyzerConfigFiles", "EmbeddedResource",
                    "CompilerVisibleProperty", "CompilerVisibleItemMetadata", "FrameworkReference",
                    "Resource", "CompileBefore", "CompileAfter" })
                    if (node.ProjectInstance.GetItems(type).Any())
                        unrepresentedCompilerItems.Add(type);

                string assetsPath = node.ProjectInstance.GetPropertyValue("ProjectAssetsFile");
                if (!string.IsNullOrWhiteSpace(assetsPath))
                {
                    if (!Path.IsPathFullyQualified(assetsPath) || !File.Exists(assetsPath))
                        throw Refuse("ASSETS_UNAVAILABLE", "ProjectAssetsFile is unresolved or missing for " + project.FullPath);
                    AddInput(assetsPath, "project-assets", Path.GetFileName(assetsPath), discovered.Count);
                }

                if (!sdkMode && node.ProjectInstance.GetItems("PackageReference").Any())
                    throw Refuse("PACKAGE_ASSETS_UNSUPPORTED", "PackageReference requires independently resolved package asset identities in this candidate route.");
            }

            if (closure is not null)
            {
                closure.CheckSolutionSelection(graph);
                ProjectInstance selected = graph.EntryPointNodes.Single().ProjectInstance;
                string framework = selected.GetPropertyValue("TargetFramework");
                if (string.IsNullOrWhiteSpace(framework) || framework.Contains(';') ||
                    new[] { "Configuration", "Platform", "TargetFramework", "RuntimeIdentifier" }.Any(name =>
                        globalProperties.TryGetValue(name, out var value) && selected.GetPropertyValue(name) != value) ||
                    graphNodes.Any(n => !n.ProjectInstance.GetPropertyValue("EnableInternalTestHooks")
                        .Equals("false", StringComparison.OrdinalIgnoreCase)))
                    throw Refuse("SDK_SELECTION", "SDK selection differs from the approved configuration, framework or hook policy.");
                closure.Verify(graph, CaptureNode);
            }
            else foreach (ProjectGraphNode? node in graphNodes)
            {
                using ProjectCollection nodeCollection = new ProjectCollection(
                    new Dictionary<string, string>(node.ProjectInstance.GlobalProperties, StringComparer.OrdinalIgnoreCase));
                CaptureNode(node, nodeCollection.LoadProject(node.ProjectInstance.FullPath), []);
            }

            bool missingUpdateTrace = updatesByNode.Values.Any(rows => rows.Count != 0);
            if (!sdkMode && missingUpdateTrace)
                throw Refuse("UPDATE_PROVENANCE_UNAVAILABLE", "Compiler item Update lacks an exact probe trace.");

            HashSet<string> emptyAllowed = generatorInputsByNode.Values.SelectMany(items => items)
                .GroupBy(item => Path.GetFullPath(item.Path), StringComparer.OrdinalIgnoreCase)
                .Where(group => group.All(item => item.ItemType != "Analyzer"))
                .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            List<Pin> actualPins = new List<Pin>();
            foreach ((string path, (string Kind, int Order, string LogicalPath) identity) in discovered.OrderBy(pair => pair.Value.Order))
            {
                if (!expectedPins.TryGetValue(path, out Pin? expected) || expected.Path != path ||
                    expected.ByteLength == 0 && !emptyAllowed.Contains(path))
                    throw Refuse("INPUT_PIN_MISMATCH", "Missing or noncanonical exact input pin: " + path);
                Pin actual = closure is null ? Observe(path, emptyAllowed.Contains(path)) : expected;
                if (expected != actual)
                    throw Refuse("INPUT_PIN_MISMATCH", "A discovered dependency is absent from or differs from the independent pin set: " + path);
                actualPins.Add(actual);
            }
            if (actualPins.Count != expectedPins.Count)
                throw Refuse("UNUSED_PIN", "The exact pin set contains bytes not observed by this evaluation.");
            Dictionary<string, Pin> byPath = actualPins.ToDictionary(pin => pin.Path, StringComparer.OrdinalIgnoreCase);

            stagingRoot = Path.Combine(outputParent, "." + Path.GetFileName(outputRoot) + ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingRoot);
            string inputDirectory = Path.Combine(stagingRoot, "inputs");
            Directory.CreateDirectory(inputDirectory);
            List<Input> outputInputs = new List<Input>();
            for (int index = 0; index < actualPins.Count; index++)
            {
                Pin pin = actualPins[index];
                string relative = "inputs/" + index.ToString("D5", System.Globalization.CultureInfo.InvariantCulture) + "-" +
                    Sanitize(Path.GetFileName(pin.Path));
                string destination = Path.Combine(stagingRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                using (FileStream stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (Observe(pin.Path, emptyAllowed.Contains(pin.Path), stream) != pin)
                        throw Refuse("INPUT_CHANGED", "Input changed after evaluation: " + pin.Path);
                    stream.Flush(true);
                }
                Pin copied = Observe(destination, emptyAllowed.Contains(pin.Path));
                if (copied.ByteLength != pin.ByteLength || copied.Sha256 != pin.Sha256)
                    throw Refuse("COPY_VERIFY_FAILED", "Evidence-pack copy differs from pinned input: " + pin.Path);
                (string Kind, int Order, string LogicalPath) detail = discovered[pin.Path];
                outputInputs.Add(new Input(pin.Path, detail.LogicalPath, detail.Kind, detail.Order,
                    pin.ByteLength, pin.Sha256, relative));
            }

            // The SDK route rechecks every held handle and path at the final
            // serialization boundary, including the complete exact subset.
            if (closure is null) foreach (Pin pin in actualPins)
            {
                if (Observe(pin.Path, emptyAllowed.Contains(pin.Path)) != pin)
                    throw Refuse("INPUT_CHANGED_AFTER_COPY", "Input changed after its evidence-pack copy: " + pin.Path);
            }

            bool generatorLineageObserved = generatorInputsByNode.Values.Any(inputs => inputs.Count != 0);
            var nodeRows = graphNodes.Select(node =>
            {
                ProjectInstance instance = node.ProjectInstance;
                string identity = ProjectIdentity(instance.FullPath, instance.GlobalProperties);
                var compileItems = instance.GetItems("Compile").Select((item, order) =>
                {
                    string path = RequiredItemPath(item);
                    Pin input = byPath[Path.GetFullPath(path)];
                    if (input.Path != path || discovered[path].Kind != "compile-source")
                        throw Refuse("COMPILE_SOURCE_IDENTITY", "Compile differs from the exact inventory: " + path);
                    return new { path, sha256 = input.Sha256, byteLength = input.ByteLength, order };
                }).ToArray();
                var references = instance.GetItems("Reference").Select(item =>
                {
                    string path = FullPath(ReferencePath(instance, item));
                    Pin input = byPath[Path.GetFullPath(path)];
                    return (object)new { identity = item.EvaluatedInclude, path, inputId = input.Path,
                        sha256 = input.Sha256, byteLength = input.ByteLength };
                }).ToArray();
                var projectReferences = instance.GetItems("ProjectReference").Select((item, order) => new
                {
                    include = item.EvaluatedInclude,
                    path = FullPath(item.GetMetadataValue("FullPath")),
                    order,
                    evaluatedMetadata = item.Metadata.ToDictionary(metadata => metadata.Name, metadata => metadata.EvaluatedValue,
                        StringComparer.Ordinal)
                }).ToArray();
                GeneratorInputIdentity[] generatorInputs = generatorInputsByNode[identity].ToArray();
                var generatorInputRows = generatorInputs.Select(generatorInput =>
                {
                    Pin input = byPath[Path.GetFullPath(generatorInput.Path)];
                    return new
                    {
                        kind = generatorInput.Kind,
                        itemType = generatorInput.ItemType,
                        include = generatorInput.Include,
                        path = generatorInput.Path,
                        inputId = input.Path,
                        sha256 = input.Sha256,
                        byteLength = input.ByteLength,
                        order = generatorInput.Order,
                        evaluatedMetadata = generatorInput.EvaluatedMetadata
                    };
                }).ToArray();
                bool hasAnalyzer = generatorInputs.Any(input => input.Kind == "analyzer");
                string outputEvidenceStatus = hasAnalyzer ? "EvidenceUnavailable" : "NotApplicable";
                object generatorLineage = generatorLineageObserved
                    ? new
                    {
                        schema = GeneratorLineageSchema,
                        inputStatus = generatorInputRows.Length == 0 ? "NoInputsObserved" : "Pinned",
                        inputs = generatorInputRows,
                        generatedOutputs = new
                        {
                            status = outputEvidenceStatus,
                            reason = hasAnalyzer
                                ? "Exact evaluation records input identities only; generators are not executed and output bytes require a separate accepted observation."
                                : "No analyzer was evaluated for this node."
                        },
                        zeroOutputObservation = new
                        {
                            status = outputEvidenceStatus,
                            reason = hasAnalyzer
                                ? "Exact evaluation does not execute generators and cannot establish a zero-output result."
                                : "No analyzer was evaluated for this node."
                        }
                    }
                    : Array.Empty<object>();
                string assetsPath = instance.GetPropertyValue("ProjectAssetsFile");
                string? assetsId = string.IsNullOrWhiteSpace(assetsPath) ? null : FullPath(assetsPath);
                return new
                {
                    id = identity,
                    projectInputId = FullPath(instance.FullPath),
                    globalProperties = instance.GlobalProperties.ToDictionary(pair => pair.Key, pair => pair.Value,
                        StringComparer.OrdinalIgnoreCase),
                    targetFramework = instance.GetPropertyValue("TargetFramework"),
                    configuration = instance.GetPropertyValue("Configuration"),
                    defineConstants = instance.GetPropertyValue("DefineConstants"),
                    compileItemsMode = sdkMode && instance.GetPropertyValue("EnableDefaultCompileItems")
                        .Equals("true", StringComparison.OrdinalIgnoreCase) &&
                        !instance.GetPropertyValue("EnableDefaultItems").Equals("false", StringComparison.OrdinalIgnoreCase)
                        ? "evaluated-sdk-defaults" : "evaluated-explicit-items",
                    compileItems,
                    references,
                    generatorLineage,
                    packageIdentities = packagesByNode[identity],
                    assetsInputId = assetsId,
                    projectReferences,
                    orderedImports = importRows[identity],
                    updateProvenance = updatesByNode[identity]
                };
            }).ToArray();

            HashSet<string> nodeIds = nodeRows.Select(row => row.id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var edgeRows = graphNodes.SelectMany(node => node.ProjectReferences.Select((reference, order) =>
            {
                string path = FullPath(reference.ProjectInstance.FullPath);
                ProjectItemInstance[] candidates = node.ProjectInstance.GetItems("ProjectReference").Where(candidate =>
                    SamePath(candidate.GetMetadataValue("FullPath"), path)).ToArray();
                if (candidates.Length != 1)
                    throw Refuse("GRAPH_EDGE_AMBIGUOUS", "Cannot associate graph edge with a unique evaluated ProjectReference: " +
                        ProjectIdentity(node.ProjectInstance.FullPath, node.ProjectInstance.GlobalProperties) + " -> " + path);
                ProjectItemInstance item = candidates[0];
                Dictionary<string, string> metadata = item.Metadata.ToDictionary(value => value.Name, value => value.EvaluatedValue, StringComparer.Ordinal);
                return new
                {
                    kind = "ProjectReference",
                    fromNodeId = ProjectIdentity(node.ProjectInstance.FullPath, node.ProjectInstance.GlobalProperties),
                    toNodeId = ProjectIdentity(reference.ProjectInstance.FullPath, reference.ProjectInstance.GlobalProperties),
                    include = item.EvaluatedInclude,
                    order,
                    evaluatedMetadata = metadata
                };
            })).ToArray();
            if (edgeRows.Any(edge => !nodeIds.Contains(edge.toNodeId)))
                throw Refuse("GRAPH_EDGE_UNRESOLVED", "An evaluated ProjectReference edge has no captured graph node.");

            ProjectGraphNode rootNode = graph.EntryPointNodes.Single();
            if (!SamePath(rootNode.ProjectInstance.FullPath, rootProject) ||
                !globalProperties.All(pair => rootNode.ProjectInstance.GlobalProperties.TryGetValue(pair.Key, out string? value) && value == pair.Value))
                throw Refuse("ROOT_IDENTITY_MISMATCH", "The graph entry point does not match the requested project and global properties.");
            string rootNodeId = ProjectIdentity(rootNode.ProjectInstance.FullPath, rootNode.ProjectInstance.GlobalProperties);

            // Preserve a diagnostic pack when discovery succeeds but the current
            // reader cannot admit the evaluated semantics. Never label SDK globs
            // as explicit includes, or an Update declaration as an observed match.
            List<string> missing = new List<string>();
            if (missingUpdateTrace) missing.Add("ordered-update-match-trace");
            if (conditionalReferences) missing.Add("Core-conditional-project-reference-verifier");
            if (sdkMode && generatorInputsByNode.Values.SelectMany(rows => rows).Any(row => row.EvaluatedMetadata.Count != 0))
                missing.Add("Core-generator-item-metadata");
            if (packagesByNode.Values.Any(rows => rows.Count != 0)) missing.Add("Core-package-verifier");
            if (nodeRows.Any(n => n.compileItemsMode == "evaluated-sdk-defaults")) missing.Add("Core-SdkDefaults-reader");
            if (unrepresentedCompilerItems.Count != 0)
                missing.Add("compiler-target-inputs:" + string.Join(",", unrepresentedCompilerItems.Order(StringComparer.Ordinal)));
            var output = new
            {
                schemaVersion = generatorLineageObserved ? OutputSchemaWithGeneratorInputs : OutputSchema,
                contract = new
                {
                    version = RequiredString(manifest, "contractVersion"),
                    path = normativeContractPath,
                    sha256 = normativeContractSha256,
                    owner = RequiredString(manifest, "owner"),
                    approvalStatus = RequiredString(manifest, "approvalStatus"),
                    manifestPath,
                    manifestSha256
                },
                evaluator = new
                {
                    sdkDirectory,
                    sdkVersion,
                    sdkFiles = sdkFiles.Select(path => new
                    {
                        path,
                        sha256 = byPath[Path.GetFullPath(path)].Sha256,
                        byteLength = byPath[Path.GetFullPath(path)].ByteLength
                    }).ToArray(),
                    loadedMicrosoftBuild = new
                    {
                        path = loadedMsbuildPath,
                        sha256 = loadedMsbuildSha256,
                        matchesPinnedSdkBytes = true
                    },
                    globalProperties
                },
                inputs = outputInputs,
                graph = new { rootNodeId, nodes = nodeRows, edges = edgeRows },
                disposition = "CandidateOnly",
                unknownDependencies = missing,
                limits = new { arbitraryTargetsExecuted = false, arbitraryTasksExecuted = false,
                    evaluationOnly = true,
                    sdkClosureComplete = false,
                    packageAssetsEvidence = "EvidenceUnavailable",
                    updateEvidence = "EvidenceUnavailable",
                    projectGraphMode = conditionalReferences ? "conditional-literal-projectreferences" : "unconditional-literal-projectreferences",
                    packageAssetsSupported = false,
                    updateProbeSupported = false }
            };

            string sidecarPath = Path.Combine(stagingRoot, "evaluation.json");
            using (EvaluationOutput stream = new EvaluationOutput(sidecarPath, 64L << 20))
            {
                JsonSerializer.Serialize(stream, output, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                });
                stream.Flush(true);
            }
            foreach (Input input in outputInputs)
            {
                string copiedPath = Path.Combine(stagingRoot, input.ArtifactPath.Replace('/', Path.DirectorySeparatorChar));
                Pin copied = Observe(copiedPath,
                    allowEmpty: input.Kind == "generator-input" && input.ByteLength == 0);
                if (copied.ByteLength != input.ByteLength || copied.Sha256 != input.Sha256)
                    throw Refuse("INPUT_CHANGED_BEFORE_PUBLISH", "Evidence-pack input changed before atomic publish: " + input.ArtifactPath);
            }
            closure?.VerifySerializationBoundary();
            if (Directory.Exists(outputRoot) || File.Exists(outputRoot))
                throw Refuse("OUTPUT_RACE", "Evidence-pack destination was created during capture.");
            Directory.Move(stagingRoot, outputRoot);
            stagingRoot = null;
            if (missing.Count != 0)
                throw Refuse("CWHLS3011", "DiagnosticOnly exact pack written. Missing: " + string.Join(", ", missing));
            Console.WriteLine("Candidate exact evaluation sidecar written. No target, restore, build or task was executed.");
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
            Microsoft.Build.Exceptions.InvalidProjectFileException or NotSupportedException or KeyNotFoundException or
            ArgumentException or JsonException or FormatException or OverflowException or InvalidOperationException)
        {
            Console.Error.WriteLine("REFUSED: " + exception.Message +
                (stagingRoot is null ? string.Empty : " Partial staging retained at " + stagingRoot));
            return 2;
        }
    }

    private static InvalidDataException Refuse(string code, string message) => new(RefusalPrefix + code + ": " + message);

    private static byte[] ReadBounded(string path, long limit, bool allowEmpty = false)
    {
        using FileStream stream = OpenBounded(path, limit, allowEmpty);
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || stream.Length != bytes.Length)
            throw Refuse("FILE_CHANGED", "File length changed during read: " + path);
        return bytes;
    }

    private static FileStream OpenBounded(string path, long limit, bool allowEmpty)
    {
        FileInfo info = new FileInfo(path);
        if (!info.Exists || info.Length < (allowEmpty ? 0 : 1) || info.Length > limit || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw Refuse("FILE_BOUNDS", "File is missing, linked, empty or oversized: " + path);
        for (DirectoryInfo? directory = info.Directory; directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw Refuse("LINKED_ANCESTOR", "File has a linked ancestor: " + path);
        // Check the opened handle as well as the preflight path. A replacement
        // between stat and open must not redirect evaluation or pack readback.
        FileStream stream = SdkImportClosureV1.OpenFile(path);
        try
        {
            if (stream.Length != info.Length) throw Refuse("FILE_CHANGED", "File length changed during open: " + path);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static List<Pin> ReadPins(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() is < 1 or > MaximumInputs)
            throw Refuse("PIN_SHAPE", "pins must be a non-empty bounded array.");
        return element.EnumerateArray().Select(pin =>
        {
            RequireExactProperties(pin, "path", "byteLength", "sha256");
            long byteLength = pin.GetProperty("byteLength").GetInt64();
            if (byteLength is < 0 or > MaximumInputBytes) throw Refuse("PIN_LENGTH", "Input pin byteLength is outside limits.");
            return new Pin(FullPath(RequiredString(pin, "path")), byteLength, RequiredSha(pin, "sha256"));
        }).ToList();
    }

    private static void ValidateProjectShape(ProjectRootElement root, string projectPath)
    {
        foreach (ProjectElement child in root.Children)
        {
            if (child is ProjectPropertyGroupElement propertyGroup)
            {
                if (!string.IsNullOrEmpty(propertyGroup.Condition) ||
                    propertyGroup.Properties.Any(property => property.Condition.Length != 0))
                    throw Refuse("PROPERTY_CONDITION_UNSUPPORTED", "Candidate fixture profile refuses conditioned properties/groups.");
                foreach (ProjectPropertyElement property in propertyGroup.Properties)
                {
                    if (property.Name is not ("Configuration" or "Platform" or "TargetFramework" or "RuntimeIdentifier" or "DefineConstants" or "LangVersion" or
                        "Nullable" or "AssemblyName" or "OutputType" or "EnableDefaultCompileItems" or "ProjectAssetsFile"))
                        throw Refuse("PROPERTY_UNSUPPORTED", "Candidate fixture has an unsupported project property: " + property.Name);
                    bool assetsPath = property.Name == "ProjectAssetsFile" &&
                        property.Value == "$(MSBuildThisFileDirectory)project.assets.json";
                    if (!assetsPath && ContainsExpression(property.Value))
                        throw Refuse("PROPERTY_EXPRESSION_UNSUPPORTED", "Candidate fixture property must be a static literal: " + property.Name);
                }
                continue;
            }

            if (child is ProjectItemGroupElement itemGroup)
            {
                if (!string.IsNullOrEmpty(itemGroup.Condition))
                    throw Refuse("ITEM_GROUP_CONDITION_UNSUPPORTED", "Candidate fixture profile refuses conditioned item groups.");
                foreach (ProjectItemElement item in itemGroup.Items)
                {
                    if (item.ItemType is not ("Compile" or "ProjectReference" or "Reference" or "PackageReference" or
                        "Analyzer" or "AdditionalFiles" or "AnalyzerConfigFiles" or "EditorConfigFiles" or "EmbeddedFiles"))
                        throw Refuse("ITEM_TYPE_UNSUPPORTED", "Candidate fixture has an unsupported item type: " + item.ItemType);
                    if (!string.IsNullOrEmpty(item.Update) && item.ItemType is "ProjectReference" or "PackageReference")
                        throw Refuse("UPDATE_PROVENANCE_UNAVAILABLE", "Candidate fixture Update requires ordered match and metadata checkpoints.");
                    if (!string.IsNullOrEmpty(item.Condition) || !string.IsNullOrEmpty(item.Update) || !string.IsNullOrEmpty(item.Remove))
                        throw Refuse("ITEM_CONDITION_OR_UPDATE_UNSUPPORTED", "Candidate fixture item conditions, Update and Remove forms require a separate exact probe path.");
                    if (ContainsExpression(item.Include) || item.Include.Contains('*') || item.Include.Contains('?') || item.Include.Contains(';'))
                        throw Refuse("ITEM_INCLUDE_EXPRESSION_UNSUPPORTED", "Candidate fixture item Include must be a literal path or identity.");
                    foreach (ProjectMetadataElement metadata in item.Metadata)
                    {
                        if (metadata.Condition.Length != 0 || ContainsExpression(metadata.Value))
                            throw Refuse("ITEM_METADATA_EXPRESSION_UNSUPPORTED", "Candidate fixture metadata must be unconditional and literal.");
                        if (item.ItemType == "Reference" && metadata.Name == "HintPath") continue;
                        throw Refuse("ITEM_METADATA_UNSUPPORTED", "Candidate fixture has unsupported item metadata: " + item.ItemType + "." + metadata.Name);
                    }
                }
                continue;
            }

            if (child is ProjectImportElement import)
            {
                if (import.Project != ApprovedSdkRoslynHostTargets || !string.IsNullOrEmpty(import.Condition) ||
                    !string.IsNullOrEmpty(import.Sdk) || !string.IsNullOrEmpty(import.Version))
                    throw Refuse("UNREVIEWED_IMPORT", "Only the exact literal SdkRoslynHost.targets import is supported.");
                continue;
            }

            if (child is ProjectTargetElement target)
                throw Refuse("TARGET_DECLARATION_UNSUPPORTED", "Candidate fixture cannot declare or execute targets: " + target.Name);

            throw Refuse("PROJECT_ELEMENT_UNSUPPORTED", "Candidate fixture contains an unsupported top-level project element: " + child.ElementName);
        }
        if (root.UsingTasks.Any())
            throw Refuse("USING_TASK_UNSUPPORTED", "Candidate fixture cannot declare task implementations.");
    }

    private static bool ContainsExpression(string value) => value.Contains("$(", StringComparison.Ordinal) ||
        value.Contains("@(", StringComparison.Ordinal) || value.Contains("%(", StringComparison.Ordinal) ||
        value.Contains("%(", StringComparison.Ordinal);

    private static Dictionary<string, string> ReadStringMap(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Refuse("GLOBAL_PROPERTIES_SHAPE", "globalProperties must be an object.");
        Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in element.EnumerateObject())
            if (property.Value.ValueKind != JsonValueKind.String || !result.TryAdd(property.Name, property.Value.GetString()!))
                throw Refuse("GLOBAL_PROPERTIES_SHAPE", "Global properties must have unique string values.");
        return result;
    }

    private static void RequireExactProperties(JsonElement element, params string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Refuse("OBJECT_SHAPE", "Expected a JSON object.");
        var names = element.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Length != expected.Length || names.Except(expected, StringComparer.Ordinal).Any() ||
            expected.Except(names, StringComparer.Ordinal).Any())
            throw Refuse("UNKNOWN_OR_MISSING_FIELD", "JSON object has unknown or missing fields.");
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            string[] names = element.EnumerateObject().Select(property => property.Name).ToArray();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                throw Refuse("DUPLICATE_JSON_MEMBER", "Duplicate JSON object members are refused.");
            foreach (JsonProperty property in element.EnumerateObject()) RejectDuplicateProperties(property.Value);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement value in element.EnumerateArray()) RejectDuplicateProperties(value);
        }
    }

    private static string RequiredString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! : throw Refuse("MANIFEST_FIELD", "Required string field is absent: " + property);

    private static void RequireString(JsonElement element, string property, string expected)
    {
        if (!RequiredString(element, property).Equals(expected, StringComparison.Ordinal))
            throw Refuse("MANIFEST_VALUE", "Unexpected " + property + ".");
    }

    private static string RequiredSha(JsonElement element, string property)
    {
        string value = RequiredString(element, property);
        if (value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character)) || value.Any(char.IsUpper))
            throw Refuse("SHA_FORMAT", "Expected lowercase SHA-256 field: " + property);
        return value;
    }

    private static string FullPath(string value)
    {
        if (!Path.IsPathFullyQualified(value)) throw Refuse("PATH_NOT_ABSOLUTE", "Path must be absolute: " + value);
        string full = Path.GetFullPath(value);
        if (!string.Equals(full, value, StringComparison.OrdinalIgnoreCase))
            throw Refuse("PATH_NOT_CANONICAL", "Path must be canonical: " + value);
        return full;
    }

    private static string ReferencePath(ProjectInstance instance, ProjectItemInstance item)
    {
        string hint = item.GetMetadataValue("HintPath");
        if (!string.IsNullOrWhiteSpace(hint))
            return Path.GetFullPath(hint, Path.GetDirectoryName(instance.FullPath)!);
        if (!Path.IsPathFullyQualified(item.EvaluatedInclude) && item.EvaluatedInclude.IndexOfAny(['/', '\\']) < 0)
            throw Refuse("REFERENCE_UNRESOLVED", "Assembly-name references require observed target resolution: " + item.EvaluatedInclude);
        return item.GetMetadataValue("FullPath");
    }

    private static string RequiredItemPath(ProjectItemInstance item)
    {
        string path = item.GetMetadataValue("FullPath");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw Refuse("COMPILE_ITEM_UNRESOLVED", "Evaluated Compile item has no exact file path: " + item.EvaluatedInclude);
        return FullPath(path);
    }

    private static bool IsForbiddenGlobalProperty(string key) => key.Equals("MSBuildSDKsPath", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("MSBUILD_EXE_PATH", StringComparison.OrdinalIgnoreCase) || key.Equals("MSBuildExtensionsPath", StringComparison.OrdinalIgnoreCase);

    private static string ProjectIdentity(string project, IEnumerable<KeyValuePair<string, string>> properties) =>
        FullPath(project) + "|" + string.Join(";", properties.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key + "=" + pair.Value));

    private static readonly HashSet<string> UpdateKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProjectReference", "PackageReference", "PackageVersion", "Compile", "Reference",
        "FrameworkReference", "Analyzer", "AdditionalFiles", "AnalyzerConfigFiles", "EditorConfigFiles",
        "GlobalAnalyzerConfigFiles", "EmbeddedResource", "EmbeddedFiles", "CompilerVisibleProperty",
        "CompilerVisibleItemMetadata"
    };

    // MSBuild exposes predecessors per surviving metadata slot. Their order
    // is meaningful only within that slot. Never infer no-op matches, removed
    // items or a global evaluation order from XML declaration order.
    private static void ObserveUpdateEffects(Project project, List<object> rows)
    {
        foreach (string kind in UpdateKinds.Order(StringComparer.Ordinal))
        {
            int index = -1;
            foreach (ProjectItem? item in project.GetItems(kind))
            {
                index++;
                foreach (ProjectMetadata? metadata in item.Metadata.OrderBy(m => m.Name, StringComparer.Ordinal))
                {
                    if (metadata.Xml?.Parent is not ProjectItemElement && metadata.Predecessor is null) continue;
                    Stack<ProjectMetadata> chain = new Stack<ProjectMetadata>();
                    for (ProjectMetadata? step = metadata; step is not null; step = step.Predecessor)
                    {
                        if (chain.Count >= 128) throw Refuse("INPUT_LIMIT", "Update history exceeds bounds.");
                        chain.Push(step);
                    }
                    int sequence = 0;
                    foreach (ProjectMetadata step in chain)
                    {
                        sequence++;
                        if (step.Xml?.Parent is not ProjectItemElement owner || string.IsNullOrEmpty(owner.Update)) continue;
                        if (rows.Count >= MaximumInputs) throw Refuse("INPUT_LIMIT", "Too many Update effects.");
                        rows.Add(new { status = "ObservedMetadataPredecessor", itemType = kind,
                            itemIndex = index, include = item.EvaluatedInclude, metadata = metadata.Name,
                            sequence, before = step.Predecessor?.EvaluatedValue, after = step.EvaluatedValue,
                            source = owner.ContainingProject.FullPath, line = owner.Location.Line,
                            column = owner.Location.Column, update = owner.Update, condition = owner.Condition,
                            metadataCondition = step.Xml.Condition, metadataLine = step.Xml.Location.Line });
                    }
                }
            }
        }
    }

    private static bool SameEvaluatedItems(IEnumerable<ProjectItem> evaluated, IEnumerable<ProjectItemInstance> instance)
    {
        ProjectItem[] left = evaluated.ToArray();
        ProjectItemInstance[] right = instance.ToArray();
        if (left.Length != right.Length) return false;
        for (int index = 0; index < left.Length; index++)
            if (!left[index].EvaluatedInclude.Equals(right[index].EvaluatedInclude, StringComparison.Ordinal) ||
                !left[index].GetMetadataValue("FullPath").Equals(right[index].GetMetadataValue("FullPath"), StringComparison.Ordinal) ||
                !left[index].Metadata.Select(m => (m.Name, m.EvaluatedValue)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .SequenceEqual(right[index].Metadata.Select(m => (m.Name, m.EvaluatedValue))
                        .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)))
                return false;
        return true;
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(string path, string root)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Sanitize(string fileName)
    {
        string safe = new(fileName.Select(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '_').ToArray());
        return string.IsNullOrWhiteSpace(safe) ? "input.bin" : safe;
    }
}
