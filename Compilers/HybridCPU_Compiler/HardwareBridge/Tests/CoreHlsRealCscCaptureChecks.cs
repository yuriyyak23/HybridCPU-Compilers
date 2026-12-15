using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal static class CoreHlsRealCscCaptureChecks
{
    private const string SdkVersion = "11.0.101";
    private const string CompilerSha256 = "66a4b08bb735117af8009749b55c9f00ece75529249d8ce1e63247c276c72433";

    public static void Run(CoreHlsRequestInputV2 originalContext)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("Real Csc host capture=NotRun; reason=the pinned SDK Csc executable is Windows-only.");
            return;
        }

        string bridgeRoot = FindHardwareBridgeRoot();
        string probeProject = Path.Combine(bridgeRoot, "HWIR", "EvaluatedProjectGraph", "TaskTimeObserver",
            "CscLaunchProbe", "CscLaunchProbe.csproj");
        string captureTargets = Path.Combine(bridgeRoot, "HWIR", "EvaluatedProjectGraph", "TaskTimeObserver",
            "CscLaunchProbe", "CscTargetInputCapture.targets");
        if (!File.Exists(probeProject) || !File.Exists(captureTargets))
            throw new FileNotFoundException("Pinned CscLaunchProbe project or target-input capture targets are missing.");

        string sdkRoot = FindPinnedSdkRoot();
        string cscPath = Path.Combine(sdkRoot, "Roslyn", "bincore", "csc.exe");
        Require(File.Exists(cscPath), "The pinned SDK Csc executable is unavailable: " + cscPath);
        string cscSha = HashFile(cscPath);
        Require(cscSha == CompilerSha256,
            $"The SDK Csc pin changed; expected={CompilerSha256}; observed={cscSha}; path={cscPath}");

        ProcessResult probeBuild = RunProcess("dotnet", ["build", probeProject, "-c", "Release", "-v:q"], bridgeRoot);
        Require(probeBuild.ExitCode == 0,
            $"Pinned CscLaunchProbe build failed with exit {probeBuild.ExitCode}.\n{probeBuild.StandardOutput}\n{probeBuild.StandardError}");
        string probeOutput = Path.Combine(bridgeRoot, ".artifacts", "bin", "CscLaunchProbe", "net11.0");
        string probeExe = Path.Combine(probeOutput, Path.GetFileNameWithoutExtension(probeProject) + ".exe");
        Require(File.Exists(probeExe), "The built CscLaunchProbe apphost is unavailable: " + probeExe);

        string temporaryRoot = Path.Combine(Path.GetTempPath(), "cw-hb-real-csc-" + Guid.NewGuid().ToString("N"));
        string projectRoot = Path.Combine(temporaryRoot, "fixture project");
        string logDirectory = Path.Combine(temporaryRoot, "logs");
        string responseDirectory = Path.Combine(temporaryRoot, "responses");
        string captureDirectory = Path.Combine(temporaryRoot, "captured inputs");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(logDirectory);
        Directory.CreateDirectory(responseDirectory);
        Directory.CreateDirectory(captureDirectory);
        try
        {
            string projectPath = Path.Combine(projectRoot, "Fixture.csproj");
            string assetsPath = Path.Combine(projectRoot, "obj", "project.assets.json");
            WriteProject(projectPath, captureTargets, probeOutput, probeExe);
            foreach (CoreHlsFileV1 source in originalContext.Sources)
            {
                string path = Path.GetFullPath(Path.Combine(projectRoot,
                    source.Path.Replace('/', Path.DirectorySeparatorChar)));
                if (!path.StartsWith(Path.GetFullPath(projectRoot) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Fixture source escaped its temporary project root.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, source.Bytes.ToArray());
            }

            File.WriteAllText(Path.Combine(projectRoot, "global.json"),
                "{\"sdk\":{\"version\":\"11.0.101\",\"rollForward\":\"disable\",\"allowPrerelease\":false}}",
                new UTF8Encoding(false));
            ProcessResult restore = RunProcess("dotnet", ["restore", projectPath, "-v:q"], projectRoot);
            Require(restore.ExitCode == 0,
                $"Real Csc fixture restore failed with exit {restore.ExitCode}.\n{restore.StandardOutput}\n{restore.StandardError}");
            Require(File.Exists(assetsPath), "The real fixture restore did not produce project.assets.json.");

            string runId = CoreHlsCaptureEngineV1.CreateRunId();
            string nodeKey = "hb-real-csc-fixture-" + Guid.NewGuid().ToString("N");
            string manifestPath = Path.Combine(temporaryRoot, "target-inputs.tsv");
            var environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CW_CSC_PROBE_TARGET_PATH"] = cscPath,
                ["CW_CSC_PROBE_EXPECTED_PATH"] = cscPath,
                ["CW_CSC_PROBE_EXPECTED_SHA256"] = CompilerSha256,
                ["CW_CSC_PROBE_LOG_DIRECTORY"] = logDirectory,
                ["CW_CSC_PROBE_RSP_DIRECTORY"] = responseDirectory,
                ["CW_CSC_PROBE_TARGET_INPUTS_MANIFEST"] = manifestPath,
                ["CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY"] = captureDirectory,
                ["CW_CSC_PROBE_RUN_ID"] = runId,
                ["CW_CSC_PROBE_NODE_KEY"] = nodeKey,
                ["CW_CSC_PROBE_CHILD_TEMP"] = Path.Combine(temporaryRoot, "child temp")
            };
            Directory.CreateDirectory(environment["CW_CSC_PROBE_CHILD_TEMP"]);
            ProcessResult build = RunProcess("dotnet", BuildArguments(projectPath, manifestPath, runId, nodeKey),
                projectRoot, environment);
            Require(build.ExitCode == 0,
                $"Real pinned Csc host build failed with exit {build.ExitCode}.\n{build.StandardOutput}\n{build.StandardError}");
            Require(File.Exists(manifestPath), "The actual MSBuild target journal was not produced.");

            string[] logs = Directory.GetFiles(logDirectory, "csc-launch-*.jsonl", SearchOption.TopDirectoryOnly);
            Require(logs.Length == 1, "Expected one captured child Csc invocation; observed " + logs.Length + ".");
            byte[] logBytes = File.ReadAllBytes(logs[0]);
            JsonElement[] rows = ReadJsonLines(logBytes, 3);
            JsonElement launch = rows[0], responseRow = rows[1], result = rows[2];
            Require(Text(launch, "runId") == Text(responseRow, "runId") &&
                Text(launch, "runId") == Text(result, "runId") &&
                Text(launch, "buildRunId") == runId && Text(launch, "nodeKey") == nodeKey &&
                Text(launch, "targetExecutableSha256") == CompilerSha256 &&
                Boolean(launch, "targetPathPinMatched") && Boolean(launch, "targetHashPinMatched") &&
                Integer(result, "childExitCode") == 0 && Boolean(result, "childStarted"),
                "The actual child Csc launch evidence differs from its pinned run/compiler identity.");
            string retainedResponsePath = Text(responseRow, "responseCopyPath");
            byte[] retainedResponse = File.ReadAllBytes(retainedResponsePath);
            string responseSha = Convert.ToHexStringLower(SHA256.HashData(retainedResponse));
            Require(responseSha == Text(responseRow, "responseSha256") &&
                Text(result, "responseSha256") == responseSha && Boolean(responseRow, "sourceHeldReadOnlyUntilChildExit"),
                "The retained response snapshot differs from the actual child Csc invocation.");
            Require(Text(result, "targetInputCaptureStatus") == "Captured",
                "The actual child Csc invocation did not produce a target-input receipt.");
            string targetReceiptPath = Text(result, "targetInputCaptureReceipt");
            byte[] targetReceipt = File.ReadAllBytes(targetReceiptPath);
            string receiptSha = Convert.ToHexStringLower(SHA256.HashData(targetReceipt));
            Require(receiptSha == Text(result, "targetInputCaptureSha256"),
                "The retained target-input receipt differs from the host's receipt digest.");
            string probeSha = HashFile(probeExe);
            int analyzerRootCount;
            using (JsonDocument receiptDocument = JsonDocument.Parse(targetReceipt))
            {
                JsonElement receipt = receiptDocument.RootElement;
                Require(Text(receipt, "schema") == "circuitweave.csharp-hls-csc-target-input-capture/v2" &&
                    Text(receipt, "runId") == runId && Text(receipt, "nodeKey") == nodeKey &&
                    Text(receipt, "sdkVersion") == SdkVersion &&
                    Text(receipt.GetProperty("analyzerRootCrosswalk"), "coverage") == "Complete",
                    "The actual target-input receipt is not a complete same-run analyzer-root capture.");
                ValidateCapturedArtifact(targetReceiptPath, receipt.GetProperty("project"), projectPath);
                ValidateCapturedArtifact(targetReceiptPath, receipt.GetProperty("projectAssets"), assetsPath);
                ValidateCapturedArtifact(targetReceiptPath, receipt.GetProperty("producerIdentity"), probeExe);
                JsonElement launchProducerSha = receipt.GetProperty("producerIdentity").GetProperty("sha256");
                Require(launchProducerSha.GetString() == probeSha && Text(launch, "probeSha256") == probeSha,
                    "The receipt/probe process pin differs from the built CscLaunchProbe apphost bytes.");
                JsonElement analyzerRoots = receipt.GetProperty("cscInvocation").GetProperty("analyzerRoots");
                analyzerRootCount = analyzerRoots.GetArrayLength();
                Require(analyzerRootCount == 10,
                    "The SDK 11.0.101 fixture analyzer inventory changed; observed " + analyzerRootCount + ".");
                foreach (JsonElement analyzer in analyzerRoots.EnumerateArray())
                    ValidateCapturedArtifact(targetReceiptPath, analyzer, Text(analyzer, "fullPath"));
            }
            string[] targetManifestLines = File.ReadAllLines(manifestPath, new UTF8Encoding(false, true));
            Require(targetManifestLines[0].StartsWith(
                    "META|circuitweave.csharp-hls-csc-target-input-capture-input/v2|" + runId + "|" + nodeKey + "|",
                    StringComparison.Ordinal) &&
                new[] { "ResolveTargetingPackAssets", "ResolveLockFileAnalyzers", "BeforeCoreCompile" }
                    .All(name => targetManifestLines.Any(line => line == "TARGET|" + name + "|Start") &&
                                 targetManifestLines.Any(line => line == "TARGET|" + name + "|End|Success|0|true")),
                "The actual v2 MSBuild journal lacks exact run identity or successful target event boundaries.");

            byte[] projectBytes = File.ReadAllBytes(projectPath);
            string projectSha = Convert.ToHexStringLower(SHA256.HashData(projectBytes));
            CoreHlsRequestInputV2 boundContext = CreateBoundSemanticContext(originalContext, projectRoot, projectSha);
            byte[] evaluatedCapture = CreateEvaluatedCapture(boundContext, projectSha);
            string evaluatedCaptureSha = Convert.ToHexStringLower(SHA256.HashData(evaluatedCapture));
            using var engine = new CoreHlsCaptureEngineV1();
            CoreHlsCompilationRequestV1 bound = engine.CaptureAndBindWithResponse(logBytes,
                Convert.ToHexStringLower(SHA256.HashData(logBytes)), targetReceipt, retainedResponse,
                evaluatedCapture, evaluatedCaptureSha, boundContext);
            Require(bound.Run.RunId == Text(launch, "runId") && bound.Run.Evidence is
                    { ResponseBytesRechecked: true, BuildRunId: var boundBuild, NodeKey: var boundNode } &&
                boundBuild == runId && boundNode == nodeKey && bound.Artifact.Status == "CandidateOnly" &&
                bound.Artifact.Admission == "NotAdmitted" && bound.CreateCaptureBindingReceipt().Verify(bound),
                "Production Core binding did not preserve the real Csc host run and artifact pins.");
            string firstSnapshotSha = bound.Run.SnapshotSha256;
            string firstBindingSha = bound.CaptureBindingSha256 ??
                throw new InvalidDataException("Real Csc capture binding SHA is missing.");
            engine.Release(bound.Run);

            string nextRunId = CoreHlsCaptureEngineV1.CreateRunId();
            string nextNodeKey = "hb-real-csc-fixture-" + Guid.NewGuid().ToString("N");
            string nextManifestPath = Path.Combine(temporaryRoot, "target-inputs-next.tsv");
            string nextLogDirectory = Path.Combine(temporaryRoot, "logs-next");
            string nextResponseDirectory = Path.Combine(temporaryRoot, "responses-next");
            string nextCaptureDirectory = Path.Combine(temporaryRoot, "captured-inputs-next");
            string nextChildTemp = Path.Combine(temporaryRoot, "child-temp-next");
            Directory.CreateDirectory(nextLogDirectory);
            Directory.CreateDirectory(nextResponseDirectory);
            Directory.CreateDirectory(nextCaptureDirectory);
            Directory.CreateDirectory(nextChildTemp);
            var nextEnvironment = new Dictionary<string, string>(environment, StringComparer.Ordinal)
            {
                ["CW_CSC_PROBE_LOG_DIRECTORY"] = nextLogDirectory,
                ["CW_CSC_PROBE_RSP_DIRECTORY"] = nextResponseDirectory,
                ["CW_CSC_PROBE_TARGET_INPUTS_MANIFEST"] = nextManifestPath,
                ["CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY"] = nextCaptureDirectory,
                ["CW_CSC_PROBE_RUN_ID"] = nextRunId,
                ["CW_CSC_PROBE_NODE_KEY"] = nextNodeKey,
                ["CW_CSC_PROBE_CHILD_TEMP"] = nextChildTemp
            };
            ProcessResult nextBuild = RunProcess("dotnet",
                BuildArguments(projectPath, nextManifestPath, nextRunId, nextNodeKey, rebuild: true),
                projectRoot, nextEnvironment);
            Require(nextBuild.ExitCode == 0,
                $"Fresh real Csc host build failed with exit {nextBuild.ExitCode}.\n{nextBuild.StandardOutput}\n{nextBuild.StandardError}");
            string[] nextLogs = Directory.GetFiles(nextLogDirectory, "csc-launch-*.jsonl", SearchOption.TopDirectoryOnly);
            Require(nextLogs.Length == 1, "Expected one fresh captured child Csc invocation; observed " + nextLogs.Length + ".");
            byte[] nextLogBytes = File.ReadAllBytes(nextLogs[0]);
            JsonElement[] nextRows = ReadJsonLines(nextLogBytes, 3);
            JsonElement nextLaunch = nextRows[0], nextResponseRow = nextRows[1], nextResult = nextRows[2];
            byte[] nextResponse = File.ReadAllBytes(Text(nextResponseRow, "responseCopyPath"));
            byte[] nextReceipt = File.ReadAllBytes(Text(nextResult, "targetInputCaptureReceipt"));
            CoreHlsCompilationRequestV1 rebound = engine.CaptureAndBindWithResponse(nextLogBytes,
                Convert.ToHexStringLower(SHA256.HashData(nextLogBytes)), nextReceipt, nextResponse,
                evaluatedCapture, evaluatedCaptureSha, boundContext);
            Require(nextRunId != runId && Text(nextLaunch, "buildRunId") == nextRunId &&
                rebound.Run.RunId == Text(nextLaunch, "runId") && rebound.Run.SnapshotSha256 == firstSnapshotSha &&
                rebound.Run.CaptureSha256 == evaluatedCaptureSha,
                "Fresh actual Csc binding did not preserve the immutable snapshot under a new run identity.");
            Require(rebound.CaptureBindingSha256 is { } nextBindingSha && nextBindingSha != firstBindingSha &&
                rebound.Run.Evidence is { ResponseBytesRechecked: true, NodeKey: var nextBoundNode } &&
                nextBoundNode == nextNodeKey && rebound.CreateCaptureBindingReceipt().Verify(rebound),
                "Fresh actual Csc binding did not create an independently verifiable new request identity.");
            engine.Release(rebound.Run);
            Console.WriteLine("DiagnosticOnly real Csc host capture and fresh-run binding PASS; " +
                $"sdk={SdkVersion}; cscSha256={CompilerSha256}; analyzerRoots={analyzerRootCount}; " +
                "actualRuns=2; stableSnapshot=true; newRunBindingDigest=true; responseBytesRechecked=true; " +
                "CscInputConsumption=NotEstablished; productionAdmission=NotAdmitted");
        }
        finally
        {
            try { Directory.Delete(temporaryRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void WriteProject(string projectPath, string captureTargets,
        string probeOutput, string probeExe)
    {
        string Escape(string value) => System.Security.SecurityElement.Escape(value) ?? value;
        string project = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>Library</OutputType>
                <AssemblyName>CoreHlsRealCscFixture</AssemblyName>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                <UseSharedCompilation>false</UseSharedCompilation>
                <DefineConstants>RELEASE</DefineConstants>
                <CscToolPath>{Escape(probeOutput)}</CscToolPath>
                <CscToolExe>{Escape(Path.GetFileName(probeExe))}</CscToolExe>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="owned\*.cs" />
              </ItemGroup>
              <Import Project="{Escape(captureTargets)}" />
            </Project>
            """;
        File.WriteAllText(projectPath, project, new UTF8Encoding(false));
    }

    private static string[] BuildArguments(string projectPath, string manifestPath, string runId,
        string nodeKey, bool rebuild = false)
    {
        List<string> arguments = ["build", projectPath, "-c", "Release", "--no-restore", "-v:q",
            "-p:CwCscTargetInputManifestPath=" + manifestPath,
            "-p:CwCscTargetInputCaptureVersion=2",
            "-p:CwCscRunId=" + runId,
            "-p:CwCscNodeKey=" + nodeKey];
        if (rebuild) arguments.Add("-t:Rebuild");
        return arguments.ToArray();
    }

    private static CoreHlsRequestInputV2 CreateBoundSemanticContext(CoreHlsRequestInputV2 context,
        string projectRoot, string projectSha)
    {
        CoreHlsToolchainV1 toolchain = context.Toolchain with { SdkVersion = SdkVersion };
        CoreHlsFileV1[] references = context.MetadataReferences.Select((file, index) =>
            new CoreHlsFileV1($"refs/net11.0/reference-{index:D4}.dll", file.Bytes)).ToArray();
        context = context with { MetadataReferences = references };
        string[] defines = ["RELEASE"];
        string digest = ComputeSnapshotDigest(context, toolchain, projectSha, defines);
        JsonNode companion = JsonNode.Parse(context.CanonicalCompanionJson.ToArray())
            ?? throw new InvalidDataException("Core companion JSON is empty.");
        companion["snapshotSha256"] = digest;
        return context with
        {
            SourceRoot = projectRoot,
            Toolchain = toolchain,
            Defines = defines,
            CanonicalCompanionJson = JsonSerializer.SerializeToUtf8Bytes(companion),
            Configuration = "Release",
            TargetFramework = "net11.0",
            Coverage = "ProjectEvaluated",
            ProjectSha256 = projectSha,
            CompileItemMode = "ExplicitIncludes"
        };
    }

    private static byte[] CreateEvaluatedCapture(CoreHlsRequestInputV2 context, string projectSha)
    {
        object FileRow(CoreHlsFileV1 file) => new
        {
            path = file.Path,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(file.Bytes.Span)),
            base64 = Convert.ToBase64String(file.Bytes.Span)
        };
        object capture = new
        {
            schemaVersion = CoreHlsSdkProjectCaptureAdapterV1.Schema,
            status = CoreHlsSdkProjectCaptureAdapterV1.CapturedStatus,
            coverage = "ProjectEvaluated",
            targetFramework = "net11.0",
            configuration = "Release",
            sdkVersion = SdkVersion,
            projectSha256 = projectSha,
            snapshot = new
            {
                coverage = "ProjectEvaluated",
                assemblyName = context.AssemblyName,
                primarySourcePath = context.PrimarySourcePath,
                sources = context.Sources.Select(FileRow).ToArray(),
                metadataReferences = context.MetadataReferences.Select(FileRow).ToArray(),
                defines = context.Defines,
                sourceRoot = context.SourceRoot,
                targetFramework = "net11.0",
                projectSha256 = projectSha,
                compileItemMode = "ExplicitIncludes"
            }
        };
        return JsonSerializer.SerializeToUtf8Bytes(capture);
    }

    private static string ComputeSnapshotDigest(CoreHlsRequestInputV2 context,
        CoreHlsToolchainV1 toolchain, string projectSha, IReadOnlyList<string> defines)
    {
        string preimage = JsonSerializer.Serialize(new
        {
            Schema = "CircuitWeave/roslyn-compiler-inputs/v3",
            SourcePath = context.PrimarySourcePath,
            AssemblyName = context.AssemblyName,
            Sources = context.Sources.Select(file => new
            {
                RelativePath = file.Path,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(file.Bytes.Span))
            }),
            Metadata = context.MetadataReferences.Select(file => new
            {
                RelativePath = file.Path,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(file.Bytes.Span))
            }),
            Defines = defines,
            Configuration = "Release",
            TargetFramework = "net11.0",
            ProjectSha256 = projectSha,
            CaptureCoverage = "ProjectEvaluated",
            CompileItemMode = "ExplicitIncludes",
            CompilerOptions = "Release;deterministic;safe;unchecked;DLL;CSharp15-preview",
            Toolchain = new
            {
                toolchain.SdkVersion,
                toolchain.LanguageVersion,
                HardwareLanguageProfile = "hwp-scalar-v1",
                toolchain.BackendId,
                toolchain.RoslynVersion,
                CirctVersion = (string?)null
            }
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(preimage)));
    }

    private static string FindPinnedSdkRoot()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] roots =
        [
            Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? string.Empty,
            Path.Combine(programFiles, "dotnet"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet")
        ];
        foreach (string root in roots.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string sdkRoot = Path.Combine(root, "sdk", SdkVersion);
            string csc = Path.Combine(sdkRoot, "Roslyn", "bincore", "csc.exe");
            if (File.Exists(csc) && HashFile(csc) == CompilerSha256) return sdkRoot;
        }
        throw new FileNotFoundException("The exact SDK Csc executable pin is not installed on this host.");
    }

    private static string FindHardwareBridgeRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "CSharpCapture", "HardwareBridge.CSharpCapture.csproj")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the HardwareBridge root from the contract test output.");
    }

    private static ProcessResult RunProcess(string executable, IReadOnlyList<string> arguments,
        string workingDirectory, IReadOnlyDictionary<string, string>? environment = null)
    {
        ProcessStartInfo start = new(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null)
            foreach ((string key, string value) in environment) start.Environment[key] = value;
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start " + executable);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit((int)TimeSpan.FromMinutes(3).TotalMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException("Timed out waiting for " + executable + " " + string.Join(' ', arguments));
        }
        Task.WaitAll(stdout, stderr);
        return new(process.ExitCode, stdout.Result, stderr.Result);
    }

    private static JsonElement[] ReadJsonLines(byte[] bytes, int expectedCount)
    {
        string text = new UTF8Encoding(false, true).GetString(bytes);
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Require(lines.Length == expectedCount, "Csc host log record count differs from the expected schema.");
        return lines.Select(line =>
        {
            using JsonDocument document = JsonDocument.Parse(line.TrimEnd('\r'));
            return document.RootElement.Clone();
        }).ToArray();
    }

    private static string Text(JsonElement element, string property) =>
        element.GetProperty(property).GetString() ?? throw new InvalidDataException("Missing " + property);
    private static bool Boolean(JsonElement element, string property) => element.GetProperty(property).GetBoolean();
    private static long Integer(JsonElement element, string property) => element.GetProperty(property).GetInt64();
    private static string HashFile(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static void ValidateCapturedArtifact(string receiptPath, JsonElement artifact, string originalPath)
    {
        string captureRoot = Path.GetDirectoryName(Path.GetFullPath(receiptPath))!;
        string relative = Text(artifact, "capturedPath").Replace('/', Path.DirectorySeparatorChar);
        string capturedPath = Path.GetFullPath(Path.Combine(captureRoot, relative));
        if (!capturedPath.StartsWith(captureRoot + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Captured Csc artifact escaped its receipt bundle.");
        byte[] expected = File.ReadAllBytes(originalPath);
        byte[] captured = File.ReadAllBytes(capturedPath);
        string sha = Convert.ToHexStringLower(SHA256.HashData(expected));
        Require(expected.AsSpan().SequenceEqual(captured) && Text(artifact, "sha256") == sha &&
            Integer(artifact, "byteLength") == expected.LongLength,
            "Retained Csc artifact bytes differ from the actual fixture input: " + originalPath);
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
