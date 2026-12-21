using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class CoreHlsCaptureProjectGraphChecks
{
    private const string SdkVersion = "11.0.101";
    private static readonly string[] ExpectedCompileFiles =
    [
        "CSharpCapture/WorkspaceAuthorityProtocol.cs",
        "CSharpCapture/RemoteWorkspaceAuthority.cs",
        "CSharpCapture/CoreHlsCaptureRunIdentityV1.cs",
        "CSharpCapture/CoreHlsCaptureEngineV1.cs",
        "CSharpCapture/CscCaptureHost.cs",
        "SourceSnapshot/BridgeSourceSnapshotV1.cs",
        "SourceSnapshot/CoreCSharpHlsRequestV2.cs",
        "SourceSnapshot/CoreHlsSdkProjectCaptureAdapterV1.cs",
        "SourceSnapshot/CoreHlsCompilationSnapshotV1.cs",
        "HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscLaunchProbe/GeneratedOutputCapture.cs",
        "HWIR/EvaluatedProjectGraph/TaskTimeObserver/CscLaunchProbe/TargetInputCapture.cs"
    ];

    public static void Run()
    {
        string repositoryRoot = FindRepositoryRoot();
        string projectPath = Path.GetFullPath(Path.Combine(repositoryRoot,
            "CSharpCapture", "HardwareBridge.CSharpCapture.csproj"));
        using JsonDocument graph = Evaluate(repositoryRoot, projectPath, null);
        string refusal = ValidateGraph(graph.RootElement, repositoryRoot, projectPath);
        if (refusal.Length != 0)
            throw new InvalidOperationException("Pinned CSharpCapture evaluated graph refused: " + refusal);

        string tempImport = Path.Combine(Path.GetTempPath(), "cw-hb-capture-unexpected-import-" +
            Guid.NewGuid().ToString("N") + ".targets");
        try
        {
            File.WriteAllText(tempImport,
                "<Project><ItemGroup><Compile Include=\"InjectedGraphSentinel.cs\" /></ItemGroup></Project>",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            using JsonDocument mutated = Evaluate(repositoryRoot, projectPath, tempImport);
            string mutationRefusal = ValidateGraph(mutated.RootElement, repositoryRoot, projectPath);
            if (mutationRefusal.Length == 0)
                throw new InvalidOperationException("Unexpected imported Compile item escaped evaluated-graph refusal.");
            JsonElement mutatedItems = mutated.RootElement.GetProperty("Items");
            bool injectedItemObserved = mutatedItems.GetProperty("Compile").EnumerateArray().Any(item =>
                item.GetProperty("Identity").GetString() == "InjectedGraphSentinel.cs");
            bool injectedImportObserved = mutated.RootElement.GetProperty("Properties")
                .GetProperty("MSBuildAllProjects").GetString() == Path.GetFullPath(tempImport);
            if (!injectedItemObserved || !injectedImportObserved)
                throw new InvalidOperationException("Mutation fixture did not alter the evaluated import and Compile graph.");
        }
        finally
        {
            if (File.Exists(tempImport)) File.Delete(tempImport);
        }

        string sdkPath = graph.RootElement.GetProperty("Properties").GetProperty("MSBuildSDKsPath").GetString()!;
        string analyzerRoot = Path.GetFullPath(Path.Combine(sdkPath, "Microsoft.NET.Sdk", "analyzers"));
        string[] resolvedAnalyzers = graph.RootElement.GetProperty("Items").GetProperty("Analyzer")
            .EnumerateArray().Select(item => Path.GetFullPath(item.GetProperty("FullPath").GetString()!))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        IReadOnlyList<AnalyzerPin> analyzerPins = GetAnalyzerPins(resolvedAnalyzers);
        if (MatchesAnalyzerPins(resolvedAnalyzers, [.. analyzerPins, analyzerPins[0]]) ||
            MatchesAnalyzerPins(resolvedAnalyzers, [analyzerPins[0] with { Length = analyzerPins[0].Length + 1 }, analyzerPins[1]]) ||
            MatchesAnalyzerPins(resolvedAnalyzers, [analyzerPins[0] with { Sha256 = new string('0', 64) }, analyzerPins[1]]))
            throw new InvalidOperationException("Extra analyzer, stale length, or stale SHA pin escaped refusal.");
        string disposableAnalyzerRoot = Path.Combine(Path.GetTempPath(), "cw-hb-analyzer-bytes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(disposableAnalyzerRoot);
        try
        {
            string[] copies = resolvedAnalyzers.Select(path =>
            {
                string destination = Path.Combine(disposableAnalyzerRoot, Path.GetFileName(path));
                File.Copy(path, destination);
                return destination;
            }).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            string[] copyPins = GetAnalyzerPins(copies).Select(pin => pin.Sha256 + ":" + pin.Length).ToArray();
            string[] expectedPins = analyzerPins.Select(pin => pin.Sha256 + ":" + pin.Length).ToArray();
            if (!copyPins.SequenceEqual(expectedPins, StringComparer.Ordinal))
                throw new InvalidOperationException("Disposable analyzer byte fixture did not preserve pins.");
            if (MatchesAnalyzerPins(copies.Append(Path.Combine(disposableAnalyzerRoot, "unexpected.dll")), analyzerPins))
                throw new InvalidOperationException("Extra analyzer path escaped pin refusal.");
            File.AppendAllText(copies[0], "mutation");
            if (MatchesAnalyzerPins(copies, analyzerPins))
                throw new InvalidOperationException("Changed SDK analyzer bytes escaped pin refusal.");
            File.Delete(copies[0]);
            if (MatchesAnalyzerPins(copies, analyzerPins))
                throw new InvalidOperationException("Missing SDK analyzer bytes escaped pin refusal.");
        }
        finally
        {
            if (Directory.Exists(disposableAnalyzerRoot)) Directory.Delete(disposableAnalyzerRoot, recursive: true);
        }
        string canonicalGraph = CanonicalGraph(graph.RootElement, analyzerPins);
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalGraph)))
            .ToLowerInvariant();
        Console.WriteLine($"DiagnosticOnly evaluated CSharpCapture project graph PASS; sdk={SdkVersion}; " +
            $"compileItems={ExpectedCompileFiles.Length}; analyzers=2; directPackageProjectRefs=0; " +
            $"unexpectedImportCompileMutation=refused; analyzerByteMutation=refused; analyzerByteMissing=refused; " +
            "analyzerExtraInput=refused; analyzerStaleLength=refused; analyzerStaleSha=refused; " +
            $"analyzerPins={string.Join(",", analyzerPins.Select(pin => $"{pin.Length}:{pin.Sha256}"))}; evaluatedGraphSha256={digest}; " +
            "completeSdkImportAndResolvedCompilerClosure=NotEstablished.");
    }

    private static JsonDocument Evaluate(string repositoryRoot, string projectPath, string? customImport)
    {
        ProcessStartInfo start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath
                ? hostPath : "dotnet",
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("msbuild");
        start.ArgumentList.Add(projectPath);
        start.ArgumentList.Add("-getProperty:MSBuildAllProjects,NETCoreSdkVersion,MSBuildSDKsPath,TargetFramework,EnableDefaultCompileItems,EnableBridgeHwirLegacyFixtures");
        start.ArgumentList.Add("-getItem:Compile,Analyzer,AnalyzerConfigFiles,AdditionalFiles,Reference,PackageReference,ProjectReference,EmbeddedResource,Content,FrameworkReference");
        if (customImport is not null)
            start.ArgumentList.Add("-p:CustomAfterMicrosoftCommonTargets=" + customImport);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start pinned dotnet MSBuild evaluation.");
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"MSBuild evaluation exited {process.ExitCode}: {error}");
        try { return JsonDocument.Parse(output); }
        catch (JsonException exception)
        { throw new InvalidOperationException("MSBuild evaluated graph output was not valid JSON: " + error, exception); }
    }

    private static string ValidateGraph(JsonElement root, string repositoryRoot, string projectPath)
    {
        JsonElement properties = root.GetProperty("Properties");
        JsonElement items = root.GetProperty("Items");
        if (properties.GetProperty("NETCoreSdkVersion").GetString() != SdkVersion)
            return "Unexpected .NET SDK resolver version.";
        if (properties.GetProperty("TargetFramework").GetString() != "net11.0" ||
            properties.GetProperty("EnableDefaultCompileItems").GetString() != "false" ||
            properties.GetProperty("EnableBridgeHwirLegacyFixtures").GetString() != "false")
            return "Capture project properties changed from the pinned isolated graph.";
        if (properties.GetProperty("MSBuildAllProjects").GetString() != projectPath)
            return "Unexpected explicitly evaluated project/import identity.";

        string[] actualCompile = items.GetProperty("Compile").EnumerateArray()
            .Select(item => Path.GetFullPath(item.GetProperty("FullPath").GetString()!))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] expectedCompile = ExpectedCompileFiles.Select(path => Path.GetFullPath(
                Path.Combine(repositoryRoot, path.Replace('/', Path.DirectorySeparatorChar))))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!actualCompile.SequenceEqual(expectedCompile, StringComparer.OrdinalIgnoreCase))
            return "Evaluated Compile item set differs from the pinned source allowlist.";

        string sdkPath = properties.GetProperty("MSBuildSDKsPath").GetString()!;
        string analyzerRoot = Path.GetFullPath(Path.Combine(sdkPath, "Microsoft.NET.Sdk", "analyzers"));
        string[] expectedAnalyzers = [
            Path.Combine(analyzerRoot, "Microsoft.CodeAnalysis.CSharp.NetAnalyzers.dll"),
            Path.Combine(analyzerRoot, "Microsoft.CodeAnalysis.NetAnalyzers.dll")
        ];
        string[] actualAnalyzers = items.GetProperty("Analyzer").EnumerateArray()
            .Select(item => Path.GetFullPath(item.GetProperty("FullPath").GetString()!))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!actualAnalyzers.SequenceEqual(expectedAnalyzers.Order(StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase))
            return "Implicit SDK analyzer identities differ from the pinned SDK allowlist.";
        if (!MatchesAnalyzerPins(actualAnalyzers, GetAnalyzerPins(expectedAnalyzers)))
            return "SDK analyzer bytes could not be read for the evaluated graph.";
        foreach (string itemName in new[] { "AnalyzerConfigFiles", "AdditionalFiles", "Reference",
                     "PackageReference", "ProjectReference", "EmbeddedResource", "Content" })
            if (items.GetProperty(itemName).GetArrayLength() != 0)
                return "Unexpected evaluated " + itemName + " items.";
        string[] frameworkReferences = items.GetProperty("FrameworkReference").EnumerateArray()
            .Select(item => item.GetProperty("Identity").GetString()!)
            .Order(StringComparer.Ordinal).ToArray();
        if (!frameworkReferences.SequenceEqual(["Microsoft.NETCore.App"], StringComparer.Ordinal))
            return "Framework reference set differs from the pinned net11.0 graph.";
        return string.Empty;
    }

    private sealed record AnalyzerPin(string Path, long Length, string Sha256);

    private static IReadOnlyList<AnalyzerPin> GetAnalyzerPins(IEnumerable<string> paths) => paths
        .Order(StringComparer.OrdinalIgnoreCase).Select(path =>
        {
            byte[] bytes = File.ReadAllBytes(path);
            return new AnalyzerPin(path, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        }).ToArray();

    private static bool MatchesAnalyzerPins(IEnumerable<string> paths, IReadOnlyList<AnalyzerPin> expected)
    {
        string[] ordered = paths.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ordered.Length != expected.Count) return false;
        for (int i = 0; i < ordered.Length; i++)
        {
            if (!File.Exists(ordered[i])) return false;
            byte[] bytes = File.ReadAllBytes(ordered[i]);
            if (bytes.LongLength != expected[i].Length ||
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != expected[i].Sha256) return false;
        }
        return true;
    }

    private static string CanonicalGraph(JsonElement root, IReadOnlyList<AnalyzerPin> analyzerPins)
    {
        JsonElement properties = root.GetProperty("Properties");
        JsonElement items = root.GetProperty("Items");
        SortedDictionary<string, object?> canonical = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sdkVersion"] = properties.GetProperty("NETCoreSdkVersion").GetString(),
            ["sdkPath"] = properties.GetProperty("MSBuildSDKsPath").GetString(),
            ["targetFramework"] = properties.GetProperty("TargetFramework").GetString(),
            ["defaultCompileItems"] = properties.GetProperty("EnableDefaultCompileItems").GetString(),
            ["legacyFixtures"] = properties.GetProperty("EnableBridgeHwirLegacyFixtures").GetString(),
            ["allProjects"] = properties.GetProperty("MSBuildAllProjects").GetString()
        };
        canonical["analyzerBytePins"] = analyzerPins.Select(pin => new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["path"] = pin.Path, ["length"] = pin.Length, ["sha256"] = pin.Sha256
        }).ToArray();
        foreach (string itemName in new[] { "Compile", "Analyzer", "AnalyzerConfigFiles", "AdditionalFiles",
                     "Reference", "PackageReference", "ProjectReference", "EmbeddedResource", "Content", "FrameworkReference" })
            canonical[itemName] = items.GetProperty(itemName).EnumerateArray()
                .Select(item => new SortedDictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["identity"] = item.GetProperty("Identity").GetString(),
                    ["fullPath"] = item.TryGetProperty("FullPath", out JsonElement fullPath)
                        ? fullPath.GetString() : null,
                    ["definingProject"] = item.TryGetProperty("DefiningProjectFullPath", out JsonElement defining)
                        ? defining.GetString() : null
                }).OrderBy(item => item["fullPath"] ?? item["identity"], StringComparer.OrdinalIgnoreCase)
                .ToArray();
        return JsonSerializer.Serialize(canonical);
    }

    internal static string FindRepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        foreach (string startingPath in new[] { Path.GetDirectoryName(source), AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            if (string.IsNullOrEmpty(startingPath) || !Path.IsPathFullyQualified(startingPath)) continue;
            for (DirectoryInfo? directory = new(startingPath); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "CSharpCapture", "HardwareBridge.CSharpCapture.csproj")))
                    return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate the HardwareBridge project root for graph evaluation.");
    }
}
