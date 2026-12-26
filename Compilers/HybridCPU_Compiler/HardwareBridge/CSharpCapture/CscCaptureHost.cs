using System.Diagnostics;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text.Json;
using HybridCPU.Compiler.HardwareBridge.CSharpCapture;

namespace HardwareBridge.CscLaunchProbe;

public static class CscCaptureHost
{
    private const int ProbeFailureExitCode = 125;
    private const int PinMismatchExitCode = 126;
    private static readonly TimeSpan ChildExecutionTimeout = TimeSpan.FromMinutes(10);

    public static int Run(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default) =>
        Run(arguments, ChildExecutionTimeout, cancellationToken);

    // Correlation only. The scoped host owns the authenticated ETW exchange.
    public sealed record WitnessLaunch(Guid AttemptId, string NonceSha256, string BuildRunId,
        Func<int, long, CancellationToken, ulong> ObserveChild)
    {
        public string? JobBindingSha256 { get; init; }
        public string? JobObserverSid { get; init; }
    }

    public static int RunWitnessed(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken token,
        string appContainerSid, WitnessLaunch witness)
    {
        ArgumentNullException.ThrowIfNull(witness);
        ArgumentException.ThrowIfNullOrWhiteSpace(appContainerSid);
        return Run(arguments, timeout, token, appContainerSid, witness);
    }

    internal sealed record StandardRoslynCapture(string ResponseSha256, ImmutableArray<byte> ResponseBytes,
        string? GeneratedOutputReceiptSha256, string? CaptureDirectory,
        ImmutableArray<(string Path, long Bytes, string Sha256)> Files,
        ImmutableArray<LocalCompilerHost.DeclaredInput> DeclaredInputs, LocalCompilerHost.ImagePin? Trace = null,
        ImmutableArray<byte> ExternalEditorConfigCaptureBytes = default,
        string? ExternalEditorConfigCaptureSha256 = null,
        CompilerJob.Usage? CompilerJobUsage = null);

    internal static (int ExitCode, int ProcessId, long CreationFileTimeUtc, StandardRoslynCapture Capture)
        RunStandardRoslyn(string dotnetPath, string compilerPath, string workingDirectory,
            string tempDirectory, string appContainerSid, IReadOnlyList<string> arguments,
            string responseRoot, string generatedRoot, string captureDirectory,
            Action checkLive, CancellationToken token, string? observer = null,
            bool allowPackedSourceLink = false, Action<StandardRoslynCapture>? beforeLaunch = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(responseRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(generatedRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(captureDirectory);
        string selectedResponseRoot = Path.GetFullPath(responseRoot);
        string selectedGeneratedRoot = Path.GetFullPath(generatedRoot);
        string selectedCaptureDirectory = Path.GetFullPath(captureDirectory);
        if (!Path.IsPathFullyQualified(responseRoot) || !Directory.Exists(selectedResponseRoot) ||
            !Path.IsPathFullyQualified(generatedRoot) || !Path.IsPathFullyQualified(captureDirectory) ||
            selectedGeneratedRoot == selectedCaptureDirectory ||
            IsWithin(selectedGeneratedRoot, selectedCaptureDirectory) || IsWithin(selectedCaptureDirectory, selectedGeneratedRoot))
            throw new InvalidDataException("Response and generated-output roots must be explicit, existing and disjoint.");
        GeneratedOutputCapture.ValidateLaunchDirectories(workingDirectory, workingDirectory, tempDirectory,
            selectedResponseRoot, selectedGeneratedRoot, selectedCaptureDirectory);

        string[] commandArguments = arguments.Take(8193).ToArray();
        if (commandArguments.Length != arguments.Count || commandArguments.Length is < 1 or > 2 ||
            commandArguments.Any(argument => argument is null || argument.Length > 32767 ||
                argument != argument.Trim() || argument.Any(char.IsControl)) ||
            commandArguments.Length == 2 &&
            !commandArguments[0].Equals("/noconfig", StringComparison.OrdinalIgnoreCase) &&
            !commandArguments[0].Equals("-noconfig", StringComparison.OrdinalIgnoreCase) ||
            !commandArguments[^1].StartsWith('@') || commandArguments[^1].Length < 2)
            throw new InvalidDataException("Expected exactly one bounded MSBuild response argument.");
        string responsePath = Path.GetFullPath(commandArguments[^1][1..], workingDirectory);
        if (!IsWithin(selectedResponseRoot, responsePath) ||
            responsePath.Equals(selectedResponseRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Response file must be below its declared root.");

        TargetInputCapture.RejectReparsePath(responsePath);
        using FileStream response = GeneratedOutputCapture.OpenPinnedRead(responsePath);
        long responseLength = response.Length;
        if (responseLength is < 1 or > 2 * 1024 * 1024)
            throw new InvalidDataException("Response file exceeds the 2 MiB bound.");
        byte[] responseBytes = new byte[(int)responseLength];
        response.ReadExactly(responseBytes);
        if (response.ReadByte() != -1 || response.Length != responseLength)
            throw new IOException("Response file changed while being pinned.");
        string responseSha = Convert.ToHexStringLower(SHA256.HashData(responseBytes));
        if (responseBytes.AsSpan().Contains((byte)'@'))
            throw new InvalidDataException("Response text containing nested-response syntax is outside the local profile.");
        string[] expanded = TargetInputCapture.ResponseArguments(responseBytes);
        if (expanded.Any(IsSharedCompilerSwitch))
            throw new InvalidDataException("Nested response files and shared compiler switches are refused.");
        if (expanded.Any(argument => argument.Equals("/noconfig", StringComparison.OrdinalIgnoreCase) ||
            argument.Equals("-noconfig", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("/noconfig must be injected outside the pinned response file.");
        string? actualGeneratedRoot = GeneratedOutputCapture.FindGeneratedRoot(expanded, null, workingDirectory);
        if (actualGeneratedRoot is null || !actualGeneratedRoot.Equals(selectedGeneratedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Pinned response must select exactly the declared generated-output root.");
        if (expanded.Length + commandArguments.Length > 8192)
            throw new InvalidDataException("Expanded compiler argument count exceeds the bound.");

        string captureLeaf = "cw-" + Guid.NewGuid().ToString("N");
        string privateResponsePath = Path.Combine(Path.GetFullPath(tempDirectory), captureLeaf + ".rsp");
        using (FileStream copy = new FileStream(privateResponsePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                   65536, FileOptions.WriteThrough))
        {
            copy.Write(responseBytes);
            copy.Flush(flushToDisk: true);
        }
        using FileStream pinnedCopy = GeneratedOutputCapture.OpenPinnedRead(privateResponsePath);
        if (pinnedCopy.Length != responseLength || Convert.ToHexStringLower(SHA256.HashData(pinnedCopy)) != responseSha)
            throw new IOException("Private response copy differs from the pinned input.");
        using SafeFileHandle? generatedLease = GeneratedOutputCapture.PinFreshRoot(selectedGeneratedRoot, selectedCaptureDirectory);

        List<FileStream> inputLeases = [];
        try
        {
            var inputs = ImmutableArray.CreateBuilder<LocalCompilerHost.DeclaredInput>();
            long inputBytes = 0;
            const int externalConfigBudget = 4 * 1024 * 1024;
            int externalConfigCount = 0;
            long externalConfigBytes = 0;
            var externalConfigs = new List<object>();
            ImmutableArray<byte> externalEditorConfigCaptureBytes = [];
            string? externalEditorConfigCaptureSha256 = null;
            // Only the packed Host entry with a v3 reader can opt into this closure.
            bool sourceLink = allowPackedSourceLink && expanded.Any(a => a.Length > 1 &&
                a[0] is '/' or '-' && a.AsSpan(1).StartsWith("sourcelink:", StringComparison.OrdinalIgnoreCase));
            var paths = CompilerInputPathsWithIndices(workingDirectory, expanded, token, allowAbsolute: true,
                sourceLinkResponse: sourceLink ? System.Text.Encoding.UTF8.GetString(responseBytes) : null).ToArray();
            foreach (var (kind, relative, argumentIndex) in paths)
            {
                checkLive();
                string path = Path.GetFullPath(relative, workingDirectory);
                if (!char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':') ||
                    new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
                    throw new InvalidDataException("Csc observations require fixed-volume inputs.");
                var input = GeneratedOutputCapture.OpenPinnedRead(path);
                inputLeases.Add(input);
                long length = input.Length;
                if (length < 0 || length > 64L * 1024 * 1024 || (inputBytes += length) > 256L * 1024 * 1024)
                    throw new InvalidDataException("Local Csc input observations exceed the byte budget.");
                bool externalConfig = kind == "analyzerConfig" &&
                    Path.GetFileName(path).Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) &&
                    !IsWithin(workingDirectory, path);
                string? configRoot = externalConfig ? Path.GetDirectoryName(path) : null;
                if (externalConfig && (configRoot is null || !IsWithin(configRoot, workingDirectory) ||
                    ++externalConfigCount > 256 || length > externalConfigBudget - externalConfigBytes))
                    throw new InvalidDataException("External editorconfig is outside the ancestor or byte bounds.");
                if (externalConfig) externalConfigBytes += length;
                byte[] bytes = new byte[(int)length];
                input.ReadExactlyAsync(bytes, token).AsTask().GetAwaiter().GetResult();
                if (input.ReadByte() != -1 || input.Length != length)
                    throw new IOException("Csc input changed length.");
                string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (externalConfig)
                    externalConfigs.Add(new
                    {
                        inputOrdinal = inputs.Count,
                        path,
                        scopeDirectory = configRoot,
                        workingDirectoryRelativeToScope = Path.GetRelativePath(configRoot!, workingDirectory).Replace('\\', '/'),
                        bytes = length,
                        sha256 = digest,
                        base64 = Convert.ToBase64String(bytes)
                    });
                inputs.Add(new(kind, path, digest, ImmutableCollectionsMarshal.AsImmutableArray(bytes))
                {
                    ArgumentIndex = argumentIndex
                });
            }
            if (externalConfigs.Count > 0)
            {
                checkLive();
                byte[] receipt = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "hardwarebridge/external-editorconfig-capture/v1",
                    workingDirectory,
                    responseSha256 = responseSha,
                    configs = externalConfigs
                });
                string capturedConfigPath = Path.Combine(selectedCaptureDirectory, captureLeaf + ".external-editorconfig.json");
                using (var capturedConfigs = new FileStream(capturedConfigPath,
                    FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    capturedConfigs.Write(receipt);
                    capturedConfigs.Flush(flushToDisk: true);
                }
                using (FileStream captured = GeneratedOutputCapture.OpenPinnedRead(capturedConfigPath))
                {
                    string captureSha = Convert.ToHexStringLower(
                        SHA256.HashDataAsync(captured, token).GetAwaiter().GetResult());
                    if (captured.Length != receipt.LongLength || captureSha != Convert.ToHexStringLower(SHA256.HashData(receipt)))
                        throw new InvalidDataException("External EditorConfig sidecar differs from its serialized capture bytes.");
                    externalEditorConfigCaptureBytes = ImmutableCollectionsMarshal.AsImmutableArray(receipt);
                    externalEditorConfigCaptureSha256 = captureSha;
                }
            }
            var declared = inputs.ToImmutable();
            ImmutableArray<byte> capturedResponse = ImmutableArray.CreateRange(responseBytes);
            beforeLaunch?.Invoke(new StandardRoslynCapture(responseSha, capturedResponse,
                null, null, default, declared,
                ExternalEditorConfigCaptureBytes: externalEditorConfigCaptureBytes,
                ExternalEditorConfigCaptureSha256: externalEditorConfigCaptureSha256));
            string tracePath = Path.Combine(tempDirectory, captureLeaf + ".nettrace");
            (int exitCode, int processId, long creation, CompilerJob.Usage? jobUsage) = RunStandardRoslyn(dotnetPath, compilerPath,
                workingDirectory, tempDirectory, appContainerSid, ["@" + privateResponsePath], checkLive, token,
                privateResponsePath, tracePath, observer);
            if (sourceLink || externalConfigs.Count != 0)
            {
                // All leases are still live. Recheck the same handles after Csc, before
                // returning any observation, including the private response actually run.
                pinnedCopy.Position = 0;
                if (HashPinnedLength(pinnedCopy, responseLength, token) != responseSha)
                    throw new InvalidDataException("Packed compiler response changed during execution.");
                for (int i = 0; i < declared.Length; i++)
                {
                    checkLive();
                    inputLeases[i].Position = 0;
                    if (HashPinnedLength(inputLeases[i], declared[i].Bytes.Length, token) != declared[i].Sha256)
                        throw new InvalidDataException("Packed compiler input changed during execution.");
                }
            }
            if (exitCode != 0)
                return (exitCode, processId, creation, new StandardRoslynCapture(responseSha, capturedResponse,
                    null, null, default, declared, ExternalEditorConfigCaptureBytes: externalEditorConfigCaptureBytes,
                    ExternalEditorConfigCaptureSha256: externalEditorConfigCaptureSha256, CompilerJobUsage: jobUsage));

            GeneratedOutputCapture.Published published = GeneratedOutputCapture.Capture(selectedGeneratedRoot,
                selectedCaptureDirectory, Environment.ProcessId, processId, exitCode, compilerPath,
                HashFileSha256(compilerPath, token), expanded, responseSha, null, generatedLease, token);
            LocalCompilerHost.ImagePin? trace = null;
            if (File.Exists(tracePath))
            {
                using var observed = GeneratedOutputCapture.OpenPinnedRead(tracePath);
                if (observed.Length is > 0 and <= 16 * 1024 * 1024)
                {
                    byte[] raw = new byte[(int)observed.Length];
                    observed.ReadExactlyAsync(raw, token).AsTask().GetAwaiter().GetResult();
                    if (observed.ReadByte() != -1) throw new IOException("Compiler trace changed length.");
                    string pinnedTrace = Path.Combine(selectedCaptureDirectory, captureLeaf + ".nettrace");
                    using var target = new FileStream(pinnedTrace, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    target.Write(raw);
                    trace = new(pinnedTrace, Convert.ToHexStringLower(SHA256.HashData(raw)));
                }
            }
            checkLive();
            return (exitCode, processId, creation, new StandardRoslynCapture(responseSha, capturedResponse,
                published.ReceiptSha256, published.CaptureDirectory,
                published.Files.Select(file => (file.Path, file.Bytes, file.Sha256)).ToImmutableArray(), declared, trace,
                externalEditorConfigCaptureBytes, externalEditorConfigCaptureSha256, jobUsage));
        }
        finally
        {
            foreach (var input in inputLeases) input.Dispose();
        }

        static bool IsSharedCompilerSwitch(string argument)
        {
            string option = argument.TrimStart('-', '/');
            int separator = option.IndexOfAny([':', '=']);
            string name = (separator < 0 ? option : option[..separator]).TrimEnd('-');
            return name.Equals("shared", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsWithin(string root, string path)
        {
            string canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string canonicalPath = Path.GetFullPath(path);
            return canonicalPath.Equals(canonicalRoot, StringComparison.OrdinalIgnoreCase) ||
                canonicalPath.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }
    internal static (int ExitCode, int ProcessId, long CreationFileTimeUtc, CompilerJob.Usage? JobUsage) RunStandardRoslyn(
        string dotnetPath, string compilerPath, string workingDirectory,
        string tempDirectory, string appContainerSid, IReadOnlyList<string> arguments,
        Action checkLive, CancellationToken token, string? pinnedResponsePath = null, string? tracePath = null, string? observer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dotnetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(compilerPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(appContainerSid);
        ArgumentNullException.ThrowIfNull(arguments);
        checkLive();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Standard Roslyn requires Windows Job and AppContainer containment.");
        if (!Path.IsPathFullyQualified(dotnetPath) || !Path.IsPathFullyQualified(compilerPath) ||
            !Path.IsPathFullyQualified(workingDirectory) || !Path.IsPathFullyQualified(tempDirectory) ||
            !File.Exists(dotnetPath) || !File.Exists(compilerPath) || !Directory.Exists(workingDirectory) ||
            !Directory.Exists(tempDirectory) || !WindowsAppContainerV1.IsProfileSid(appContainerSid))
            throw new InvalidDataException("Standard Roslyn requires explicit local paths and a host-provisioned AppContainer.");

        string[] commandArguments = arguments.Take(8193).ToArray();
        if (commandArguments.Length != arguments.Count || commandArguments.Length is < 1 or > 8192 ||
            commandArguments.Any(argument => argument is null || argument.Length > 32767 ||
                argument != argument.Trim() || argument.StartsWith('@') &&
                (pinnedResponsePath is null || argument != "@" + pinnedResponsePath) || argument.Any(char.IsControl)) ||
            commandArguments.Sum(argument => (long)argument.Length) > 32767)
            throw new InvalidDataException("Standard Roslyn arguments exceed bounds or contain a response file.");
        if (commandArguments.Any(argument =>
        {
            string option = argument.TrimStart('-', '/');
            int separator = option.IndexOfAny([':', '=']);
            string name = (separator < 0 ? option : option[..separator]).TrimEnd('-');
            return name.Equals("shared", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("shared+", StringComparison.OrdinalIgnoreCase);
        }))
            throw new InvalidDataException("Compiler server switches are not allowed in the scoped Standard Roslyn route.");

        string selectedDotnet = Path.GetFullPath(dotnetPath);
        string selectedCompiler = Path.GetFullPath(compilerPath);
        string selectedWorkingDirectory = Path.GetFullPath(workingDirectory);
        string selectedTempDirectory = Path.GetFullPath(tempDirectory);
        ProcessStartInfo startInfo = new ProcessStartInfo
        {
            FileName = selectedDotnet,
            WorkingDirectory = selectedWorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(selectedCompiler);
        startInfo.ArgumentList.Add("/noconfig");
        foreach (string argument in commandArguments) startInfo.ArgumentList.Add(argument);
        foreach (string key in startInfo.Environment.Keys.ToArray())
            if (key.ToUpperInvariant() is not ("SYSTEMROOT" or "WINDIR" or "SYSTEMDRIVE" or
                "PROCESSOR_ARCHITECTURE" or "NUMBER_OF_PROCESSORS"))
                startInfo.Environment.Remove(key);
        startInfo.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(selectedDotnet)!;
        startInfo.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        startInfo.Environment["TEMP"] = selectedTempDirectory;
        startInfo.Environment["TMP"] = selectedTempDirectory;
        startInfo.Environment["USERPROFILE"] = selectedTempDirectory;
        startInfo.Environment["LOCALAPPDATA"] = selectedTempDirectory;
        startInfo.Environment["APPDATA"] = selectedTempDirectory;

        if (tracePath is not null)
        {
            if (observer is not null)
            {
                startInfo.Environment["DOTNET_STARTUP_HOOKS"] = observer;
                startInfo.Environment["CW_LOCAL_ROSLYN_EVENTS"] = Path.Combine(selectedTempDirectory, "roslyn-events.json");
            }
            startInfo.Environment["DOTNET_EnableEventPipe"] = "1";
            startInfo.Environment["DOTNET_EventPipeOutputPath"] = tracePath;
            startInfo.Environment["DOTNET_EventPipeOutputStreaming"] = "1";
            startInfo.Environment["DOTNET_EventPipeCircularMB"] = "32";
            startInfo.Environment["DOTNET_EventPipeConfig"] =
                "Microsoft-CodeAnalysis-General:5:5,Microsoft-Windows-DotNETRuntime:4:5";
        }

        using SafeFileHandle job = CompilerJob.Create(null);
        startInfo.StartSuspended = true;
        checkLive();
        using WindowsAppContainerV1.SuspendedChild sandbox = WindowsAppContainerV1.Start(startInfo, appContainerSid, local: true);
        using Process child = sandbox.Process;
        long creationTime = 0;
        CompilerJob.AttachAndResume(job, child, token, () =>
        {
            creationTime = TryGetCreationFileTimeUtc(child) ??
                throw new IOException("Standard Roslyn process creation time is unavailable.");
            checkLive();
            sandbox.Resume();
        });
        try
        {
            while (!child.WaitForExit(100)) checkLive();
            if (!CompilerJob.Empty(job))
            {
                CompilerJob.Terminate(job);
                throw new IOException(CompilerJob.WaitForEmpty(job)
                    ? "Standard Roslyn left compiler descendants running. Job terminated and execution refused."
                    : "Standard Roslyn process tree drain could not be confirmed.");
            }
            checkLive();
            CompilerJob.Usage? usage = CompilerJob.ReadUsage(job);
            return (child.ExitCode, child.Id, creationTime, usage);
        }
        catch
        {
            try
            {
                if (!CompilerJob.Empty(job)) CompilerJob.Terminate(job);
                if (!CompilerJob.WaitForEmpty(job) || !child.WaitForExit(30_000))
                    throw new IOException("Standard Roslyn containment cleanup could not be confirmed.");
            }
            catch (Exception cleanup)
            {
                throw new IOException("Standard Roslyn containment cleanup failed.", cleanup);
            }
            throw;
        }
    }

    internal static int Run(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken,
        string? appContainerSid = null, WitnessLaunch? witness = null)
    {
        if (timeout < TimeSpan.FromMilliseconds(1) || timeout > ChildExecutionTimeout)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Csc deadline must be between 1 ms and 10 minutes.");
        ArgumentNullException.ThrowIfNull(arguments);
        if (cancellationToken.IsCancellationRequested) return 130;
        string? configuredRun = Environment.GetEnvironmentVariable("CW_CSC_PROBE_RUN_ID");
        // One MSBuild run can launch several compiler processes. Keep their identities separate.
        string runId = HybridCPU.Compiler.HardwareBridge.CSharpCapture.CoreHlsCaptureEngineV1.CreateRunId();
        FileStream? pinnedExecutable = null;
        FileStream? pinnedResponse = null;
        FileStream? pinnedCopy = null;
        Mutex? generatedRootGate = null;
        bool ownsGeneratedRootGate = false;
        Microsoft.Win32.SafeHandles.SafeFileHandle? pinnedGeneratedRoot = null;
        List<FileStream> compilerLeases = new List<FileStream>();
        List<CompilerInput> compilerInputs = new List<CompilerInput>();
        string[]? capturedArguments = null;
        FileStream? log = null;
        var childStarted = false;
        var logFinalized = false;
        int? childExitCode = null;
        string? failure = null;
        string? logPath = null;
        string? responsePath = null;
        string? responseCopyPath = null;
        string? responseSha256 = null;
        byte[]? responseBytes = null;
        string? responseCaptureFailure = null;
        long? responseLength = null;
        string? generatedOutputReceipt = null;
        string? generatedOutputReceiptSha256 = null;
        GeneratedOutputCapture.FilePin[]? generatedOutputPins = null;
        CompilerOutputPin[]? compilerOutputPins = null;
        string? compilerOutputCaptureStatus = null;
        string? compilerOutputCaptureReason = null;
        string? generatedOutputCaptureStatus = null;
        string? generatedOutputCaptureReason = null;
        string? targetInputCaptureReceipt = null;
        string? targetInputCaptureSha256 = null;
        string? targetInputCaptureStatus = null;
        string? targetInputCaptureReason = null;
        TargetInputCapture? targetInputCapture = null;
        Dictionary<string, object?>? startRecord = null;

        try
        {
            string[] commandArguments = arguments.Take(8193).ToArray();
            if (commandArguments.Length > 8192 || commandArguments.Length != arguments.Count ||
                commandArguments.Any(arg => arg is null || arg.Length > 32767) ||
                commandArguments.Sum(arg => (long)arg.Length) > 32767)
                throw new InvalidDataException("Csc launch exceeds the Windows command line budget.");
            if (configuredRun is { Length: > 128 } || configuredRun?.Any(char.IsControl) == true)
                throw new InvalidDataException("Invalid capture run identity.");
            var cwd = Environment.CurrentDirectory;
            string? targetInputManifest = Environment.GetEnvironmentVariable("CW_CSC_PROBE_TARGET_INPUTS_MANIFEST");
            string? probeSha = string.IsNullOrWhiteSpace(targetInputManifest) ? null :
                HashFileSha256(Environment.ProcessPath ?? throw new InvalidDataException("Probe process path is unavailable."), cancellationToken);
            var targetPathRaw = RequiredEnvironment("CW_CSC_PROBE_TARGET_PATH");
            var expectedPathRaw = RequiredEnvironment("CW_CSC_PROBE_EXPECTED_PATH");
            var expectedSha = NormalizeSha256(RequiredEnvironment("CW_CSC_PROBE_EXPECTED_SHA256"));
            string? launchParent = Environment.GetEnvironmentVariable("CW_CSC_PROBE_GENERATED_OUTPUT_PARENT");
            if (appContainerSid is not null && launchParent is null)
                throw new InvalidDataException("AppContainer requires the full isolated launch configuration.");
            if (launchParent is not null &&
                !HybridCPU.Compiler.HardwareBridge.CSharpCapture.WindowsAppContainerV1.IsProfileSid(appContainerSid))
                throw new InvalidDataException("CWHLS3011: isolated compiler requires an independently provisioned AppContainer SID.");
            string? childTemp = Environment.GetEnvironmentVariable("CW_CSC_PROBE_CHILD_TEMP");
            if (launchParent is not null)
            {
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("Isolated compiler requires Windows containment.");
                foreach (string path in new[] { cwd, launchParent, targetPathRaw, expectedPathRaw,
                    RequiredEnvironment("CW_CSC_PROBE_SOURCE_ROOT"),
                    RequiredEnvironment("CW_CSC_PROBE_RSP_DIRECTORY"),
                    RequiredEnvironment("CW_CSC_PROBE_TARGET_INPUTS_MANIFEST"),
                    RequiredEnvironment("CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY"),
                    childTemp ?? throw new InvalidDataException("Private compiler TEMP is required."),
                    RequiredEnvironment("CW_CSC_PROBE_BUILD_OUTPUT_ROOT"),
                    RequiredEnvironment("CW_CSC_PROBE_GENERATED_OUTPUT_CAPTURE_DIRECTORY"),
                    RequiredEnvironment("CW_CSC_PROBE_LOG_DIRECTORY") })
                {
                    if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
                        path.AsSpan(2).Contains(':') ||
                        Path.GetPathRoot(path) is not string root || new DriveInfo(root).DriveType != DriveType.Fixed)
                        throw new InvalidDataException("Isolated compiler requires local fixed-volume paths.");
                }
            }
            // The launcher owns TEMP. Hold its directory identity until the final
            // record is durable and never recursively remove launcher-owned paths.
            if (launchParent is null && (Environment.GetEnvironmentVariable("CW_CSC_PROBE_SOURCE_ROOT") is not null ||
                Environment.GetEnvironmentVariable("CW_CSC_PROBE_BUILD_OUTPUT_ROOT") is not null))
                throw new InvalidDataException("Partial isolated launch configuration cannot use the legacy output location.");
            string outputRoot = launchParent is null ? cwd : RequiredEnvironment("CW_CSC_PROBE_BUILD_OUTPUT_ROOT");
            if (launchParent is not null)
            {
                GeneratedOutputCapture.ValidateLaunchDirectories(RequiredEnvironment("CW_CSC_PROBE_SOURCE_ROOT"),
                    cwd, childTemp ?? throw new InvalidDataException("Private compiler TEMP is required."),
                    launchParent, outputRoot, RequiredEnvironment("CW_CSC_PROBE_GENERATED_OUTPUT_CAPTURE_DIRECTORY"),
                    RequiredEnvironment("CW_CSC_PROBE_LOG_DIRECTORY"), RequiredEnvironment("CW_CSC_PROBE_RSP_DIRECTORY"),
                    RequiredEnvironment("CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY"),
                    Path.GetDirectoryName(RequiredEnvironment("CW_CSC_PROBE_TARGET_INPUTS_MANIFEST")) ??
                        throw new InvalidDataException("Missing manifest parent."));
            }
            var logDirectory = Path.GetFullPath(RequiredEnvironment("CW_CSC_PROBE_LOG_DIRECTORY"));
            using Semaphore? tempReservation = launchParent is null ? null : ReserveTemp(childTemp!);
            using SafeFileHandle? tempLease = launchParent is null ? null :
                GeneratedOutputCapture.PinFreshRoot(Path.GetFullPath(childTemp!), logDirectory);
            var targetPath = Path.GetFullPath(targetPathRaw);
            var expectedPath = Path.GetFullPath(expectedPathRaw);
            var ownPid = Environment.ProcessId;
            using Process ownProcess = Process.GetCurrentProcess();
            DateTimeOffset timestamp = DateTimeOffset.UtcNow;
            var responseDirectoryRaw = Environment.GetEnvironmentVariable("CW_CSC_PROBE_RSP_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(responseDirectoryRaw))
            {
                var responseTokens = commandArguments.Where(argument => argument.StartsWith('@')).ToArray();
                if (responseTokens.Length != 1 || responseTokens[0].Length < 2)
                {
                    responseCaptureFailure = "Response capture requires exactly one nonempty @response argument.";
                }
                else
                {
                    try
                    {
                        responsePath = Path.GetFullPath(responseTokens[0][1..], cwd);
                        responseCopyPath = Path.Combine(Path.GetFullPath(responseDirectoryRaw), $"csc-launch-{ownPid}.rsp");
                    }
                    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or
                                               NotSupportedException)
                    {
                        responseCaptureFailure = ex.GetType().Name + ": " + ex.Message;
                    }
                }
            }
            var pathMatches = string.Equals(targetPath, expectedPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            string? observedSha = null;
            string? hashFailure = null;

            if (pathMatches)
            {
                try
                {
                    // Keep this read-only handle open through child execution so Windows will
                    // refuse another writer/delete opener after the pin has been checked.
                    if (launchParent is not null) TargetInputCapture.RejectReparsePath(targetPath);
                    pinnedExecutable = GeneratedOutputCapture.OpenPinnedRead(targetPath);
                    observedSha = Convert.ToHexStringLower(SHA256.HashDataAsync(pinnedExecutable, cancellationToken).GetAwaiter().GetResult());
                    pinnedExecutable.Position = 0;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                           ArgumentException or NotSupportedException)
                {
                    hashFailure = ex.GetType().Name + ": " + ex.Message;
                }
            }

            Directory.CreateDirectory(logDirectory);
            logPath = Path.Combine(logDirectory, $"csc-launch-{ownPid}.jsonl");
            log = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                bufferSize: 4096, FileOptions.WriteThrough);

            startRecord = new Dictionary<string, object?>
            {
                ["schema"] = "hybridcpu.csc-launch-probe/v1",
                ["record"] = "launch",
                ["runId"] = runId,
                ["timestampUtc"] = timestamp,
                ["probePid"] = ownPid,
                ["probeCreationFileTimeUtc"] = TryGetCreationFileTimeUtc(ownProcess),
                ["probeSha256"] = probeSha,
                ["buildRunId"] = configuredRun,
                ["nodeKey"] = Environment.GetEnvironmentVariable("CW_CSC_PROBE_NODE_KEY"),
                ["workingDirectory"] = cwd,
                ["compilerOutputRoot"] = outputRoot,
                ["targetExecutablePath"] = targetPath,
                ["expectedExecutablePath"] = expectedPath,
                ["targetPathPinMatched"] = pathMatches,
                ["targetExecutableSha256"] = observedSha,
                ["expectedExecutableSha256"] = expectedSha,
                ["targetHashPinMatched"] = observedSha is not null &&
                    string.Equals(observedSha, expectedSha, StringComparison.Ordinal),
                ["targetHashFailure"] = hashFailure,
                ["childTimeoutTicks"] = timeout.Ticks,
                ["argumentCount"] = commandArguments.Length,
                ["arguments"] = commandArguments,
                ["responseFilePath"] = responsePath,
                ["responseCopyPath"] = responseCopyPath,
                ["targetInputManifestPath"] = Environment.GetEnvironmentVariable("CW_CSC_PROBE_TARGET_INPUTS_MANIFEST"),
                ["targetInputCaptureEnabled"] = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CW_CSC_PROBE_TARGET_INPUTS_MANIFEST")),
                ["childTempDirectory"] = childTemp,
                ["inheritedTemp"] = Environment.GetEnvironmentVariable("TEMP"),
                ["inheritedTmp"] = Environment.GetEnvironmentVariable("TMP"),
                ["stdio"] = appContainerSid is null ? "inherited" : "no-inherited-handles",
                ["environment"] = launchParent is null ? "inherited" : "allowlist-private-temp",
                ["childWorkingDirectory"] = cwd,
                ["readBuffersClaimed"] = false
            };
            AppendRecord(log, startRecord);

            if (responseCaptureFailure is not null)
                throw new InvalidOperationException(responseCaptureFailure);

            using SafeFileHandle? responseDirectoryLease = launchParent is not null && responsePath is not null
                ? GeneratedOutputCapture.PinDirectoryIdentity(Path.GetDirectoryName(responsePath)!) : null;
            if (responsePath is not null)
            {
                if (launchParent is not null)
                    _ = ResponseObservationPath(cwd, responsePath, responseCopyPath!, true);
                TargetInputCapture.RejectReparsePath(responsePath);
                FileAttributes attributes = File.GetAttributes(responsePath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Response input is a reparse point.");
                pinnedResponse = GeneratedOutputCapture.OpenPinnedRead(responsePath);
                long length = pinnedResponse.Length;
                if (length is < 1 or > 2 * 1024 * 1024)
                    throw new IOException("Response file exceeds the 2 MiB capture limit.");
                cancellationToken.ThrowIfCancellationRequested();
                responseBytes = new byte[(int)length];
                pinnedResponse.ReadExactly(responseBytes);
                if (pinnedResponse.ReadByte() != -1 || pinnedResponse.Length != length)
                    throw new IOException("Csc response length changed during capture.");
                cancellationToken.ThrowIfCancellationRequested();
                responseLength = length;
                responseSha256 = Convert.ToHexStringLower(SHA256.HashData(responseBytes));
                using (FileStream responseCopy = new FileStream(responseCopyPath!, FileMode.CreateNew,
                           FileAccess.Write, FileShare.Read, bufferSize: 65536, FileOptions.WriteThrough))
                {
                    responseCopy.Write(responseBytes);
                    responseCopy.Flush(flushToDisk: true);
                }
                TargetInputCapture.RejectReparsePath(responseCopyPath!);
                pinnedCopy = GeneratedOutputCapture.OpenPinnedRead(responseCopyPath!);
                if (pinnedCopy.Length != length ||
                    HashPinnedLength(pinnedCopy, length, cancellationToken) != responseSha256)
                    throw new IOException("Response snapshot differs from the pinned compiler response bytes.");
                AppendRecord(log, new Dictionary<string, object?>
                {
                    ["schema"] = "hybridcpu.csc-launch-probe/v1",
                    ["record"] = "response-snapshot",
                    ["runId"] = runId,
                    ["timestampUtc"] = DateTimeOffset.UtcNow,
                    ["responseFilePath"] = responsePath,
                    ["responseCopyPath"] = responseCopyPath,
                    ["responseBytes"] = responseLength,
                    ["responseSha256"] = responseSha256,
                    ["sourceHeldReadOnlyUntilChildExit"] = true
                });
                log.Flush(flushToDisk: true);
            }
            log.Flush(flushToDisk: true);

            if (!pathMatches || observedSha is null ||
                !string.Equals(observedSha, expectedSha, StringComparison.Ordinal))
            {
                AppendRecord(log, new Dictionary<string, object?>
                {
                    ["schema"] = "hybridcpu.csc-launch-probe/v1",
                    ["record"] = "result",
                    ["runId"] = runId,
                    ["timestampUtc"] = DateTimeOffset.UtcNow,
                    ["status"] = "PinnedExecutableMismatch",
                    ["childStarted"] = false,
                    ["childExitCode"] = null
                });
                log.Flush(flushToDisk: true);
                logFinalized = true;
                return PinMismatchExitCode;
            }

            if (!string.IsNullOrWhiteSpace(targetInputManifest))
            {
                string captureDirectory = RequiredEnvironment("CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY");
                if (string.IsNullOrWhiteSpace(configuredRun))
                    throw new InvalidDataException("Target-input capture requires the build run ID.");
                string nodeKey = RequiredEnvironment("CW_CSC_PROBE_NODE_KEY");
                if (responsePath is null || responseSha256 is null || responseBytes is null || pinnedResponse is null)
                    throw new InvalidDataException("Same-run target-input capture requires the pinned Csc response snapshot.");
                targetInputCapture = TargetInputCapture.Prepare(targetInputManifest, captureDirectory,
                    configuredRun, nodeKey, Environment.ProcessPath ?? throw new InvalidDataException("Probe process path is unavailable."),
                    probeSha!,
                    responseCopyPath!, responseSha256,
                    cwd, ownPid, cancellationToken);
                targetInputCapture.HoldProjectInputs(compilerLeases, cancellationToken);
                targetInputCaptureStatus = "Prepared";
                capturedArguments = ExpandResponse(cwd, commandArguments, responsePath, responseBytes);
                HoldCompilerInputs(cwd, capturedArguments, compilerLeases, compilerInputs, cancellationToken);
                targetInputCapture.ValidateAnalyzerLeases(compilerInputs.Where(input => input.Kind == "analyzer")
                    .Select(input => (Path.GetFullPath(input.RelativePath, cwd), input.Bytes, input.Sha256)));
            }
            else if (new[] { "CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY", "CW_CSC_PROBE_RUN_ID",
                             "CW_CSC_PROBE_NODE_KEY" }
                     .Any(name => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
                throw new InvalidDataException("Target-input capture environment must be supplied as a complete set.");

            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = targetPath,
                WorkingDirectory = cwd,
                UseShellExecute = false,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };
            if (launchParent is not null)
            {
                // Do not inherit MSBuild, NuGet, profiler, startup hook or probe
                // configuration into an isolated compiler process. The launcher
                // remains responsible for pinning the runtime installation.
                IDictionary<string, string?> environment = startInfo.Environment;
                foreach (string key in environment.Keys.ToArray())
                    if (key.ToUpperInvariant() is not ("SYSTEMROOT" or "WINDIR" or "SYSTEMDRIVE" or
                        "PROCESSOR_ARCHITECTURE" or "NUMBER_OF_PROCESSORS"))
                        environment.Remove(key);
            }
            foreach (var argument in commandArguments)
                startInfo.ArgumentList.Add(argument);
            if (!string.IsNullOrWhiteSpace(childTemp))
            {
                childTemp = Path.GetFullPath(childTemp);
                if (!Directory.Exists(childTemp))
                    throw new DirectoryNotFoundException("Pinned Csc child TEMP directory is missing: " + childTemp);
                if (launchParent is not null)
                {
                    TargetInputCapture.RejectReparsePath(childTemp);
                    GeneratedOutputCapture.ValidateFreshRoot(childTemp);
                    startInfo.Environment["TMPDIR"] = childTemp;
                    startInfo.Environment["DOTNET_CLI_HOME"] = childTemp;
                }
                startInfo.Environment["TEMP"] = childTemp;
                startInfo.Environment["TMP"] = childTemp;
            }

            // Resolve the output root before launch from the leased response, never
            // from a mutable copy after Csc exits. A previous build's output tree
            // cannot demonstrate either fresh output or a zero-output execution.
            string? generatedCaptureDirectory = Environment.GetEnvironmentVariable("CW_CSC_PROBE_GENERATED_OUTPUT_CAPTURE_DIRECTORY");
            string? generatedRoot = null;

            if (capturedArguments is not null && string.IsNullOrWhiteSpace(generatedCaptureDirectory) &&
                GeneratedOutputCapture.FindGeneratedRoot(capturedArguments, null) is not null)
                throw new InvalidDataException("Generated output switch requires a capture directory.");
            if (launchParent is not null && (string.IsNullOrWhiteSpace(generatedCaptureDirectory) || capturedArguments is null))
                throw new InvalidDataException("Generated output parent requires a publication directory and same-run task inputs.");
            if (!string.IsNullOrWhiteSpace(generatedCaptureDirectory))
            {
                try
                {
                    string[] generatedArguments = capturedArguments ?? commandArguments;
                    if (capturedArguments is null && pinnedResponse is not null && responseBytes is not null)
                        generatedArguments = ExpandResponse(cwd, commandArguments, responsePath!, responseBytes);
                    else if (capturedArguments is null && commandArguments.Any(argument => argument.StartsWith('@')))
                        throw new InvalidDataException("Generated output capture requires a leased response.");
                    var root = GeneratedOutputCapture.FindGeneratedRoot(generatedArguments, null)
                        ?? throw new InvalidDataException("Exact argv/response has no /generatedfilesout option.");
                    if (!OperatingSystem.IsWindows())
                        throw new InvalidDataException("Generated output directory pinning requires the Windows Csc probe.");
                    string directoryId = Convert.ToHexStringLower(SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(root).ToUpperInvariant())));
                    generatedRootGate = new Mutex(false, @"Global\CircuitWeave.CscGenerated." + directoryId);
                    try { ownsGeneratedRootGate = generatedRootGate.WaitOne(0); }
                    catch (AbandonedMutexException) { ownsGeneratedRootGate = true; throw; }
                    if (!ownsGeneratedRootGate)
                        throw new IOException("Generated output directory belongs to another Csc invocation.");
                    if (launchParent is not null)
                        GeneratedOutputCapture.ReserveLaunchRoot(launchParent, root, generatedCaptureDirectory, cwd,
                            outputRoot, logDirectory, responseDirectoryRaw,
                            Environment.GetEnvironmentVariable("CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY"),
                            childTemp);
                    TargetInputCapture.RejectReparsePath(root);
                    pinnedGeneratedRoot = GeneratedOutputCapture.PinFreshRoot(root, generatedCaptureDirectory);
                    generatedRoot = root;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                {
                    generatedOutputCaptureStatus = "Refused";
                    generatedOutputCaptureReason = BoundedCaptureReason(error);
                    throw;
                }
            }

            if (capturedArguments is not null)
                _ = CompilerOutputPaths(cwd, capturedArguments, outputRoot, reserve: true);
            string? requestPath = null;
            CompilerInput[] witnessInputs = [];
            if (witness is not null)
            {
                if (witness.AttemptId == Guid.Empty || configuredRun != witness.BuildRunId ||
                    targetInputCapture is null || tempLease is null || responseBytes is null)
                    throw new InvalidDataException("Missing HC scope.");
                // Dependencies are leased at the final target, not argv switches.
                // They must not be added to the direct response inventory.
                witnessInputs = compilerInputs.Concat(targetInputCapture.AnalyzerDependencies.Select(d =>
                    new CompilerInput("analyzerDependency", Path.GetRelativePath(cwd, d.Path).Replace('\\', '/'),
                        d.Bytes, d.Sha256))).ToArray();
                if (witnessInputs.Length is < 1 or > 255 || witnessInputs.Any(input => input.Bytes <= 0 ||
                        Path.IsPathRooted(input.RelativePath) || input.RelativePath is "." or ".." ||
                        input.RelativePath.StartsWith("../", StringComparison.Ordinal)) ||
                    witnessInputs.Select(input => input.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != witnessInputs.Length ||
                    witnessInputs.Sum(input => input.Bytes) + responseBytes.Length > 128L * 1024 * 1024)
                    throw new InvalidDataException("Incomplete or oversized HC launch.");
                requestPath = Path.Combine(childTemp!, "hc-" + runId + ".json");
                startInfo.Environment["CW_CSC_WITNESS_V1"] = requestPath;
            }
            // Suspend before assignment so the compiler cannot race containment.
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Compiler capture requires Windows Job containment and independently established filesystem/network isolation. No qualified Linux executor is configured.");
            using SafeFileHandle job = CompilerJob.Create(witness);
            startInfo.StartSuspended = true;
            cancellationToken.ThrowIfCancellationRequested();
            using WindowsAppContainerV1.SuspendedChild? sandbox = appContainerSid is null ? null :
                HybridCPU.Compiler.HardwareBridge.CSharpCapture.WindowsAppContainerV1.Start(startInfo, appContainerSid);
            using Process child = sandbox?.Process ?? new Process { StartInfo = startInfo };
            if (sandbox is null && !child.Start())
                throw new InvalidOperationException("Process.Start returned false.");

            childStarted = true;
            void ResumeContained()
            {
                if (witness is not null)
                {
                    long created = TryGetCreationFileTimeUtc(child) ?? throw new IOException("Missing HC creation time.");
                    ulong key = witness.ObserveChild(child.Id, created, cancellationToken);
                    if (key == 0) throw new InvalidDataException("Missing ETW child key.");
                    var entries = witnessInputs.Select(input => new
                    {
                        FullPath = Path.GetFullPath(input.RelativePath, cwd), input.Kind, input.RelativePath
                    }).Prepend(new
                    {
                        FullPath = responsePath!, Kind = "responseFile",
                        RelativePath = ResponseObservationPath(cwd, responsePath!, responseCopyPath!, true)
                    }).ToArray();
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        witness.AttemptId, witness.NonceSha256, witness.BuildRunId,
                        NodeKey = RequiredEnvironment("CW_CSC_PROBE_NODE_KEY"),
                        ChildProcessKey = key, ResponseSha256 = responseSha256, Inputs = entries
                    });
                    if (bytes.Length > 2 * 1024 * 1024) throw new InvalidDataException("HC request exceeds limit.");
                    using (var file = new FileStream(requestPath!, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        file.Write(bytes);
                    var held = GeneratedOutputCapture.OpenPinnedRead(requestPath!);
                    compilerLeases.Add(held);
                    if (held.Length != bytes.Length || !SHA256.HashData(held).AsSpan().SequenceEqual(SHA256.HashData(bytes)))
                        throw new IOException("HC request changed before resume.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                sandbox!.Resume();
            }
            CompilerJob.AttachAndResume(job, child, cancellationToken, sandbox is null ? null : ResumeContained);
            int childPid;
            long? childCreationFileTimeUtc;
            DateTimeOffset childStartedUtc;
            try
            {
                childPid = child.Id;
                childCreationFileTimeUtc = TryGetCreationFileTimeUtc(child);
                childStartedUtc = DateTimeOffset.UtcNow;
                using CancellationTokenSource childDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                childDeadline.CancelAfter(timeout);
                try
                {
                    child.WaitForExitAsync(childDeadline.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (childDeadline.IsCancellationRequested)
                {
                    bool cancelledByCaller = cancellationToken.IsCancellationRequested;
                    const bool terminationRequested = true;
                    string? terminationError = null;
                    try
                    {
                        CompilerJob.Terminate(job);
                    }
                    catch (InvalidOperationException) when (child.HasExited)
                    {
                        // Child exited between the state check and the termination request.
                    }
                    catch (Exception error) when (error is System.ComponentModel.Win32Exception or
                        NotSupportedException or AggregateException or InvalidOperationException)
                    {
                        terminationError = error.GetType().Name;
                    }
                    // Waiting for the direct child does not establish descendant exit.
                    bool drained = CompilerJob.WaitForEmpty(job);
                    bool exited = child.WaitForExit(0);
                    childExitCode = exited ? child.ExitCode : null;
                    AppendRecord(log, new Dictionary<string, object?>
                    {
                        ["schema"] = "hybridcpu.csc-launch-probe/v1",
                        ["record"] = "result",
                        ["runId"] = runId,
                        ["timestampUtc"] = DateTimeOffset.UtcNow,
                        ["status"] = cancelledByCaller ? "Cancelled" : "TimedOut",
                        ["childExitConfirmed"] = exited,
                        ["childProcessTreeExitConfirmed"] = drained && exited,
                        ["terminationError"] = terminationError,
                        ["childStarted"] = true,
                        ["childPid"] = child.Id,
                        ["childExitCode"] = childExitCode,
                        ["childProcessTreeTerminationRequested"] = terminationRequested
                    });
                    log.Flush(flushToDisk: true);
                    logFinalized = true;
                    if (!drained || !exited)
                        return ProbeFailureExitCode;
                    return cancelledByCaller ? 130 : ProbeFailureExitCode;
                }
                childExitCode = child.ExitCode;
                if (!CompilerJob.Empty(job))
                {
                    CompilerJob.Terminate(job);
                    throw new IOException(CompilerJob.WaitForEmpty(job)
                        ? "Csc left running descendants. Job terminated, capture refused."
                        : "Csc job termination unconfirmed. Capture refused.");
                }
            }
            catch (Exception failureDuringExecution)
            {
                try
                {
                    if (!CompilerJob.Empty(job)) CompilerJob.Terminate(job);
                    if (!CompilerJob.WaitForEmpty(job) || !child.WaitForExit(30_000))
                        throw new IOException("Csc process tree exit unconfirmed.");
                }
                catch (Exception cleanup)
                {
                    throw new IOException("Csc containment cleanup failed.",
                        new AggregateException(failureDuringExecution, cleanup));
                }
                throw;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (childExitCode == 0 && targetInputCapture is not null)
            {
                try
                {
                    compilerOutputPins = CaptureCompilerOutputs(cwd, outputRoot, capturedArguments ??
                        throw new InvalidDataException("Leased compiler arguments are unavailable."), compilerLeases, cancellationToken);
                    compilerOutputCaptureStatus = "Captured";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    compilerOutputCaptureStatus = "Refused";
                    compilerOutputCaptureReason = BoundedCompilerOutputCaptureReason(ex);
                    compilerOutputPins = null;
                }
            }
            if (targetInputCapture is not null)
            {
                try
                {
                    targetInputCaptureReceipt = targetInputCapture.Complete(child.Id, childExitCode.Value,
                        responseSha256 ?? throw new InvalidDataException("Pinned Csc response SHA is unavailable."), cancellationToken);
                    targetInputCaptureSha256 = targetInputCapture.ReceiptSha256 ??
                        throw new InvalidDataException("Target receipt readback is missing.");
                    targetInputCaptureStatus = "Captured";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    targetInputCaptureStatus = "Refused";
                    targetInputCaptureReason = BoundedTargetInputCaptureReason(ex);
                    targetInputCaptureReceipt = null;
                }
            }
            if (generatedRoot is not null && !string.IsNullOrWhiteSpace(generatedCaptureDirectory))
            {
                try
                {
                    if (childExitCode != 0)
                        throw new InvalidDataException("Failed Csc execution cannot publish generated output evidence.");
                    GeneratedOutputCapture.Published published = GeneratedOutputCapture.Capture(generatedRoot, generatedCaptureDirectory,
                        ownPid, child.Id, childExitCode.Value, targetPath, observedSha!, commandArguments, responseSha256,
                        null, pinnedGeneratedRoot ?? throw new IOException("Generated directory lease is missing."), cancellationToken,
                        compilerLeases);
                    generatedOutputReceipt = published.ReceiptPath;
                    generatedOutputReceiptSha256 = published.ReceiptSha256;
                    generatedOutputPins = published.Files;
                    generatedOutputCaptureStatus = "Captured";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    generatedOutputCaptureStatus = ex is DirectoryNotFoundException
                        ? "OutputDirectoryMissing"
                        : "Refused";
                    generatedOutputCaptureReason = BoundedCaptureReason(ex);
                    generatedOutputReceipt = null;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            Dictionary<string, object?> completed = new Dictionary<string, object?>
            {
                ["schema"] = "hybridcpu.csc-launch-probe/v1",
                ["record"] = "result",
                ["runId"] = runId,
                ["timestampUtc"] = DateTimeOffset.UtcNow,
                ["status"] = "Exited",
                ["childStarted"] = true,
                ["childProcessTreeExitConfirmed"] = true,
                ["childPid"] = childPid,
                ["childCreationFileTimeUtc"] = childCreationFileTimeUtc,
                ["childStartedUtc"] = childStartedUtc,
                ["responseCopyPath"] = responseCopyPath,
                ["responseBytes"] = responseLength,
                ["responseSha256"] = responseSha256,
                ["generatedOutputReceipt"] = generatedOutputReceipt,
                ["generatedOutputReceiptSha256"] = generatedOutputReceiptSha256,
                ["leasedResponseInputs"] = targetInputCapture is null ? null : compilerInputs,
                ["generatedOutputPins"] = generatedOutputPins?.Select(file => new
                {
                    path = file.Path.Replace('\\', '/'), bytes = file.Bytes, sha256 = file.Sha256
                }).ToArray(),
                ["compilerOutputPins"] = compilerOutputPins?.Select(file => new
                {
                    role = file.Role, path = file.Path.Replace('\\', '/'), bytes = file.Bytes, sha256 = file.Sha256
                }).ToArray(),
                ["compilerOutputCaptureStatus"] = compilerOutputCaptureStatus,
                ["compilerOutputCaptureReason"] = compilerOutputCaptureReason,
                ["generatedOutputCaptureStatus"] = generatedOutputCaptureStatus,
                ["generatedOutputCaptureReason"] = generatedOutputCaptureReason,
                ["targetInputCaptureReceipt"] = targetInputCaptureReceipt,
                ["targetInputCaptureSha256"] = targetInputCaptureSha256,
                ["targetInputCaptureStatus"] = targetInputCaptureStatus,
                ["targetInputCaptureReason"] = targetInputCaptureReason,
                ["childExitCode"] = childExitCode
            };
            if (sandbox is not null)
            {
                completed.Add("verifiedAppContainerSid", appContainerSid);
                completed.Add("verifiedProbePath", Environment.ProcessPath);
            }
            if (requestPath is not null && childExitCode == 0)
            {
                string path = requestPath + ".unsigned.json";
                TargetInputCapture.RejectReparsePath(path);
                var unsigned = GeneratedOutputCapture.OpenPinnedRead(path);
                compilerLeases.Add(unsigned);
                long length = unsigned.Length;
                if (length is < 2 or > 12 * 1024 * 1024 - 2048)
                    throw new InvalidDataException("Invalid HC unsigned node size.");
                completed.Add("compilerWitnessNodeSha256", HashPinnedLength(unsigned, length, cancellationToken));
            }
            AppendRecord(log, completed);
            log.Flush(flushToDisk: true);
            logFinalized = true;
            if (childExitCode == 0 && (launchParent is not null && generatedOutputCaptureStatus != "Captured" ||
                targetInputCapture is not null && (targetInputCaptureStatus != "Captured" || compilerOutputCaptureStatus != "Captured")))
                return ProbeFailureExitCode;
            return childExitCode.Value;
        }
        catch (Exception ex)
        {
            bool cancelled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
            failure = ex.GetType().Name + ": " + ex.Message;
            if (log is not null && !logFinalized)
            {
                try
                {
                    AppendRecord(log, new Dictionary<string, object?>
                    {
                        ["schema"] = "hybridcpu.csc-launch-probe/v1",
                        ["record"] = "result",
                        ["runId"] = runId,
                        ["timestampUtc"] = DateTimeOffset.UtcNow,
                        ["status"] = cancelled ? "Cancelled" : "ProbeFailure",
                        ["childStarted"] = childStarted,
                        ["childExitCode"] = childExitCode,
                        ["failure"] = failure
                    });
                    log.Flush(flushToDisk: true);
                    logFinalized = true;
                }
                catch
                {
                    // Preserve the launch record if it exists; never replace a logging failure
                    // with a claimed child result.
                }
            }

            Console.Error.WriteLine($"CscLaunchProbe failure (childStarted={childStarted}, log={logPath ?? "unavailable"}): {failure}");
            return cancelled ? 130 : ProbeFailureExitCode;
        }
        finally
        {
            try { targetInputCapture?.Dispose(); }
            finally
            {
                try { log?.Dispose(); }
                finally { ReleaseLeases(); }
            }
        }

        void ReleaseLeases()
        {
            pinnedGeneratedRoot?.Dispose();
            if (generatedRootGate is not null)
            {
                if (ownsGeneratedRootGate) generatedRootGate.ReleaseMutex();
                generatedRootGate.Dispose();
            }
            foreach (FileStream lease in compilerLeases) lease.Dispose();
            pinnedCopy?.Dispose();
            pinnedResponse?.Dispose();
            pinnedExecutable?.Dispose();
        }
    }

    // Process creation times are host observations. ETW process keys and read events
    // still require an independently collected observation.
    private static long? TryGetCreationFileTimeUtc(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime().ToFileTimeUtc();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                   or NotSupportedException)
        {
            return null;
        }
    }

    private static Semaphore ReserveTemp(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows private TEMP required.");
        string canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.Unicode.GetBytes(canonical)));
        // Existence, not the semaphore count, reserves the launcher-owned directory.
        // Last handle close also releases the reservation after abnormal process exit.
        Semaphore reservation = new Semaphore(0, 1, @"Global\CircuitWeave.CscTemp." + id, out bool created);
        if (created) return reservation;
        reservation.Dispose();
        throw new IOException("Compiler TEMP is already reserved by another launch.");
    }

    internal static class CompilerJob
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Limits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public nuint MinWorkingSet, MaxWorkingSet;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint Priority, Scheduling;
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Accounting
        {
            public long User, Kernel, PeriodUser, PeriodKernel;
            public uint Faults, Total, Active, Terminated;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoAccounting
        {
            public long User, Kernel, PeriodUser, PeriodKernel;
            public uint Faults, Total, Active, Terminated;
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        }

        internal sealed record Usage(long UserCpu100ns, long KernelCpu100ns, ulong PeakJobMemoryBytes,
            ulong ReadOperations, ulong WriteOperations, ulong OtherOperations,
            ulong ReadBytes, ulong WriteBytes, ulong OtherBytes, uint TotalProcesses, uint TerminatedProcesses)
        {
            public string Schema => "hardwarebridge/csc-job-usage/v1";
            public string Scope => "cscJobObjectTree";
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits limits, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting info, int size, nint returned);
        [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
        private static extern bool QueryJobLimits(SafeFileHandle job, int kind, out Limits info, int size, nint returned);
        [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
        private static extern bool QueryJobIoAccounting(SafeFileHandle job, int kind, out IoAccounting info, int size, nint returned);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateJobObject(SafeFileHandle job, uint code);

        [StructLayout(LayoutKind.Sequential)]
        private struct JobSecurity
        {
            public int Length;
            public nint Descriptor;
            public int Inherit;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode,
            ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateNamedJob(ref JobSecurity attributes, string name);

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static SafeFileHandle CreateObserved(WitnessLaunch witness)
        {
            if (witness.JobBindingSha256 is not { Length: 64 } binding ||
                !binding.All(char.IsAsciiHexDigitLower) || witness.JobObserverSid is null)
                throw new InvalidDataException("Missing compiler job binding.");
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var observer = new System.Security.Principal.SecurityIdentifier(witness.JobObserverSid);
            if (identity.User is not { } worker || worker == observer || observer.Value != witness.JobObserverSid)
                throw new InvalidDataException("Invalid compiler job principals.");
            var acl = new System.Security.AccessControl.RawSecurityDescriptor(
                $"O:{worker.Value}D:P(A;;GA;;;{worker.Value})(A;;0x0004;;;{observer.Value})");
            byte[] data = new byte[acl.BinaryLength];
            acl.GetBinaryForm(data, 0);
            var held = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var security = new JobSecurity { Length = Marshal.SizeOf<JobSecurity>(), Descriptor = held.AddrOfPinnedObject() };
                var job = CreateNamedJob(ref security, @"Global\CircuitWeave.HC." + binding);
                int error = Marshal.GetLastWin32Error();
                if (!job.IsInvalid && error != 183 /* ERROR_ALREADY_EXISTS */) return job;
                job.Dispose();
                throw new Win32Exception(error, "A fresh compiler job is required.");
            }
            finally { held.Free(); }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        internal static SafeFileHandle Create(WitnessLaunch? witness)
        {
            SafeFileHandle job = witness is null ? CreateJobObjectW(0, 0) : CreateObserved(witness);
            // Bound aggregate committed memory, including analyzer descendants.
            // KILL_ON_JOB_CLOSE | JOB_MEMORY | ACTIVE_PROCESS, no breakaway.
            Limits limits = new Limits
            {
                Flags = 0x2208,
                ActiveProcessLimit = 32,
                JobMemory = (nuint)(Environment.Is64BitProcess ? 4L << 30 : 2L << 30)
            };
            if (!job.IsInvalid && SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Limits>()) &&
                QueryJobLimits(job, 9, out Limits applied, Marshal.SizeOf<Limits>(), 0))
            {
                const uint breakaway = 0x0800 | 0x1000;
                if ((applied.Flags & (limits.Flags | breakaway)) == limits.Flags &&
                    applied.ActiveProcessLimit == limits.ActiveProcessLimit && applied.JobMemory == limits.JobMemory)
                    return job;
                job.Dispose();
                throw new InvalidDataException("CWHLS3011: applied compiler job limits differ from the requested isolation.");
            }
            Win32Exception error = new Win32Exception(Marshal.GetLastWin32Error());
            job.Dispose();
            throw error;
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        internal static void AttachAndResume(SafeFileHandle job, Process child, CancellationToken token, Action? resume)
        {
            if (!AssignProcessToJobObject(job, child.SafeHandle))
            {
                Win32Exception error = new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    if (!child.HasExited) child.Kill();
                    if (!child.WaitForExit(30_000))
                        throw new IOException("Suspended Csc termination unconfirmed.", error);
                }
                catch (Exception cleanupError) when (cleanupError is Win32Exception or InvalidOperationException)
                {
                    throw new IOException("Suspended Csc termination unconfirmed.", new AggregateException(error, cleanupError));
                }
                throw error;
            }
            try
            {
                token.ThrowIfCancellationRequested();
                if (resume is null) child.SafeHandle.Resume();
                else resume();
            }
            catch
            {
                // The child is already assigned. Closing the job remains a final
                // termination backstop if termination or accounting fails.
                Terminate(job);
                if (!WaitForEmpty(job) || !child.WaitForExit(30_000))
                    throw new IOException("Assigned Csc termination unconfirmed after resume failure.");
                throw;
            }
        }

        internal static void Terminate(SafeFileHandle job)
        {
            if (!TerminateJobObject(job, ProbeFailureExitCode))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        internal static bool Empty(SafeFileHandle job)
        {
            if (!QueryInformationJobObject(job, 1, out Accounting info, Marshal.SizeOf<Accounting>(), 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return info.Active == 0;
        }

        // Diagnostic only. The mandatory Empty check precedes this optional sample.
        internal static Usage? ReadUsage(SafeFileHandle job)
        {
            // Read only after the caller confirmed the job is empty. Class 8 is
            // JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION; class 9 contains
            // the peak job memory watermark. These values cover this Job Object
            // (Csc and contained descendants), not the enclosing Host attempt.
            if (!QueryJobIoAccounting(job, 8, out IoAccounting io, Marshal.SizeOf<IoAccounting>(), 0))
                return null;
            if (io.Active != 0)
                throw new InvalidDataException("Compiler job accounting requires a drained process tree.");
            if (!QueryJobLimits(job, 9, out Limits limits, Marshal.SizeOf<Limits>(), 0))
                return null;
            return new Usage(io.User, io.Kernel, checked((ulong)limits.PeakJobMemory),
                io.ReadOps, io.WriteOps, io.OtherOps, io.ReadBytes, io.WriteBytes, io.OtherBytes,
                io.Total, io.Terminated);
        }

        internal static bool WaitForEmpty(SafeFileHandle job)
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (!Empty(job))
            {
                if (clock.ElapsedMilliseconds >= 30_000) return false;
                Thread.Sleep(20);
            }
            return true;
        }
    }

    private sealed record CompilerInput(string Kind, string RelativePath, long Bytes, string Sha256);
    private sealed record CompilerOutputPin(string Role, string Path, long Bytes, string Sha256);

    // Pin the actual output artifacts named by the exact response file after the
    // compiler exits. Parent project-reference bindings consume these identities.
    internal static List<(string Role, string Path)> CompilerOutputPaths(string cwd, string[] arguments, string outputRoot, bool reserve)
    {
        List<(string Role, string Path)> outputs = new List<(string Role, string Path)>();
        HashSet<string> switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? assembly = null;
        void CheckDestination(string path)
        {
            string local = Path.GetRelativePath(outputRoot, path);
            if (Path.IsPathRooted(local) || local is "." or ".." || local.StartsWith("../", StringComparison.Ordinal) ||
                local.StartsWith(@"..\", StringComparison.Ordinal) || local.Contains(':') ||
                local.Split(['/', '\\']).Any(part => part.EndsWith(' ') || part.EndsWith('.')) || !seen.Add(path))
                throw new InvalidDataException("Csc output must have a unique path inside its private output directory.");
            if (!reserve) return;
            TargetInputCapture.RejectReparsePath(Path.GetDirectoryName(path)!);
            if (File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null)
                throw new IOException("Csc output destination is not fresh.");
        }
        foreach (string argument in arguments)
        {
            if (argument.Length < 2 || argument[0] is not ('/' or '-')) continue;
            int colon = argument.IndexOf(':');
            string name = argument[1..(colon < 0 ? argument.Length : colon)].ToLowerInvariant();
            if (name is not ("out" or "refout" or "pdb" or "doc" or "errorlog" or "touchedfiles")) continue;
            if (colon < 2 || !switches.Add(name) || name is "touchedfiles" or "errorlog")
                throw new InvalidDataException("Ambiguous or unsupported Csc output switch.");
            string value = argument[(colon + 1)..];
            if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Contains('"') || value.Any(char.IsControl))
                throw new InvalidDataException("Ambiguous Csc output path.");
            string path = Path.GetFullPath(value, cwd);
            CheckDestination(path);
            if (name == "out") assembly = path;
            if (name is "out" or "refout") outputs.Add((name, path));
        }
        if (assembly is null || outputs.Select(output => output.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != outputs.Count)
            throw new InvalidDataException("Csc must identify one output and at most one distinct reference output.");
        if (!switches.Contains("pdb")) CheckDestination(Path.ChangeExtension(assembly, ".pdb"));
        // Core assigns compilerOutput0/1 by result ordinal. Preserve the v1
        // relative-path order through both lease acquisition and serialization.
        return outputs.OrderBy(output => Path.GetRelativePath(outputRoot, output.Path).Replace('\\', '/'),
            StringComparer.Ordinal).ToList();
    }

    private static string HashPinnedLength(FileStream stream, long length, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[16 * 1024];
        for (long remaining = length; remaining > 0;)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> block = buffer[..(int)Math.Min(remaining, buffer.Length)];
            stream.ReadExactly(block);
            hash.AppendData(block);
            remaining -= block.Length;
        }
        token.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1 || stream.Length != length)
            throw new InvalidDataException("Pinned Csc file length changed while reading.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static CompilerOutputPin[] CaptureCompilerOutputs(string cwd, string outputRoot, string[] arguments,
        List<FileStream> leases, CancellationToken token)
    {
        List<(string Role, string Path)> outputs = CompilerOutputPaths(cwd, arguments, outputRoot, reserve: false);
        List<CompilerOutputPin> pins = new List<CompilerOutputPin>(outputs.Count);
        long total = 0;
        foreach ((string? role, string? path) in outputs)
        {
            string local = Path.GetRelativePath(outputRoot, path);
            if (Path.IsPathRooted(local) || local == ".." || local.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Csc output is outside the captured working directory.");
            TargetInputCapture.RejectReparsePath(path);
            FileStream stream = GeneratedOutputCapture.OpenPinnedRead(path);
            leases.Add(stream);
            long length = stream.Length;
            if (length is < 1 or > 128L * 1024 * 1024)
                throw new InvalidDataException("Csc output length is outside its capture bound.");
            total = checked(total + length);
            if (total > 256L * 1024 * 1024)
                throw new InvalidDataException("Csc outputs exceed their aggregate capture bound.");
            string relative = local.Replace('\\', '/');
            pins.Add(new(role, relative, length, HashPinnedLength(stream, length, token)));
        }
        return pins.ToArray();
    }

    // Keep the response's local compiler inputs open without write/delete sharing
    // for the lifetime of the child. These leases alone do not prove any reads.
    private static void HoldCompilerInputs(string cwd, string[] arguments, List<FileStream> leases,
        List<CompilerInput> inputs, CancellationToken token)
    {
        long total = 0;
        foreach (var (kind, relative) in CompilerInputPaths(cwd, arguments, token))
        {
            string path = Path.GetFullPath(relative, cwd);

            TargetInputCapture.RejectReparsePath(path);
            FileStream stream = GeneratedOutputCapture.OpenPinnedRead(path);
            leases.Add(stream);
            long length = stream.Length;
            total = checked(total + length);
            if (length > 64L * 1024 * 1024 || total > 256L * 1024 * 1024)
                throw new InvalidDataException("Local Csc input leases exceed the capture budget.");
            string hash = HashPinnedLength(stream, length, token);
            inputs.Add(new(kind, relative, length, hash));
        }
    }

    /// <summary>Logical receipt path only. The actual argv path stays in the launch log.
    /// An external MSBuild response must be a sibling of the private retained copy.</summary>
    public static string ResponseObservationPath(string cwd, string original, string copy, bool scoped)
    {
        if (!Path.IsPathFullyQualified(cwd) || !Path.IsPathFullyQualified(original) ||
            Path.GetFullPath(original) != original || original.Any(char.IsControl))
            throw new InvalidDataException("Noncanonical compiler response location.");
        string local = Path.GetRelativePath(cwd, original).Replace('\\', '/');
        if (!Path.IsPathRooted(local) && local is not ("." or "..") && !local.StartsWith("../", StringComparison.Ordinal))
            return local;
        if (!scoped || !Path.IsPathFullyQualified(copy) || Path.GetFullPath(copy) != copy ||
            !string.Equals(Path.GetDirectoryName(original), Path.GetDirectoryName(copy), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(original, copy, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(original).IndexOfAny([':', '/', '\\']) >= 0 ||
            original.EndsWith('.') || original.EndsWith(' '))
            throw new InvalidDataException("External response requires the isolated response directory.");
        return "external-response/" + Convert.ToHexStringLower(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(original))) + ".rsp";
    }

    internal static string[] ExpandResponse(string cwd, string[] arguments, string responsePath, byte[] response)
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidDataException("Windows Csc response evidence requires Windows argument parsing.");
        if (arguments.Length is < 1 or > 8192 || arguments.Any(arg => string.IsNullOrEmpty(arg) || arg.Contains('\0')) ||
            arguments.Sum(arg => (long)arg.Length) > 32767)
            throw new InvalidDataException("Invalid compiler argv.");
        // Roslyn consumes /noconfig from the outer argv before loading its default response.
        if (!arguments.Any(arg => arg.Equals("/noconfig", StringComparison.OrdinalIgnoreCase) ||
                                  arg.Equals("-noconfig", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("An explicit outer /noconfig is required to exclude implicit compiler response inputs.");
        int index = Array.FindIndex(arguments, arg => arg.StartsWith('@'));
        if (index < 0 || arguments[index].Length < 2 ||
            Array.FindLastIndex(arguments, arg => arg.StartsWith('@')) != index ||
            !string.Equals(Path.GetFullPath(arguments[index][1..], cwd), responsePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected exactly one response argument matching the pinned path.");
        var expanded = TargetInputCapture.ResponseArguments(response);
        if (expanded.Length + arguments.Length - 1 > 8192 || expanded.Any(arg => arg.StartsWith('@')))
            throw new InvalidDataException("Nested or excessive compiler response arguments.");
        return [.. arguments[..index], .. expanded, .. arguments[(index + 1)..]];
    }

    internal static IEnumerable<(string Kind, string RelativePath)> CompilerInputPaths(
        string cwd, string[] arguments, CancellationToken token, bool allowAbsolute = false,
        string? sourceLinkResponse = null) =>
        CompilerInputPathsWithIndices(cwd, arguments, token, allowAbsolute, sourceLinkResponse)
            .Select(input => (input.Kind, input.RelativePath));

    internal static IEnumerable<(string Kind, string RelativePath, int ArgumentIndex)> CompilerInputPathsWithIndices(
        string cwd, string[] arguments, CancellationToken token, bool allowAbsolute = false,
        string? sourceLinkResponse = null)
    {
        // CommandLineToArgvW removes quotes. For comma-bearing /embed paths
        // require the whole original operand to be quoted at that exact argv index.
        int responsePosition = sourceLinkResponse is not null && sourceLinkResponse.StartsWith('\uFEFF') ? 1 : 0;
        int responseIndex = 0;
        bool responseInvalid = false;
        bool QuotedOperand(string response, int index, string argument, string value, CancellationToken token)
        {
            if (responseInvalid) return false;
            while (responseIndex <= index)
            {
                token.ThrowIfCancellationRequested();
                while (responsePosition < response.Length && response[responsePosition] is ' ' or '\t' or '\r' or '\n')
                {
                    if ((responsePosition & 0x3fff) == 0) token.ThrowIfCancellationRequested();
                    responsePosition++;
                }
                int start = responsePosition;
                bool quoted = false;
                while (responsePosition < response.Length)
                {
                    if ((responsePosition & 0x3fff) == 0) token.ThrowIfCancellationRequested();
                    char ch = response[responsePosition];
                    if (!quoted && ch is ' ' or '\t' or '\r' or '\n') break;
                    if (ch == '"')
                    {
                        if (responsePosition > start && response[responsePosition - 1] == '\\') return false;
                        quoted = !quoted;
                    }
                    responsePosition++;
                }
                if (quoted || responsePosition == start) { responseInvalid = true; return false; }
                if (responseIndex++ == index)
                    return response.AsSpan(start, responsePosition - start).SequenceEqual(
                        argument[..(argument.IndexOf(':') + 1)] + "\"" + value + "\"");
            }
            return false;
        }

        bool packed = allowAbsolute && sourceLinkResponse is not null;
        HashSet<string> embedded = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> logicalNames = new(StringComparer.OrdinalIgnoreCase);
        int links = 0;
        Dictionary<string, string> paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int inputCount = 0;
        for (int index = 0; index < arguments.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            string argument = arguments[index];
            string value = argument;
            string kind = "source";
            if (argument.StartsWith('/') || argument.StartsWith('-'))
            {
                int colon = argument.IndexOf(':');
                string option = argument[1..(colon < 0 ? argument.Length : colon)].ToLowerInvariant();
                kind = option switch
                {
                    "r" or "reference" => "metadataReference",
                    "a" or "analyzer" => "analyzer",
                    "additionalfile" => "additionalFile",
                    "analyzerconfig" => "analyzerConfig",
                    "embed" => "embeddedFile",
                    "sourcelink" when packed => "sourceLink",
                    "link" or "addmodule" or "recurse" or "lib" or "resource" or "res" or "linkresource" or
                    "linkres" or "keyfile" or "keycontainer" or "ruleset" or "win32icon" or "win32manifest" or
                    "win32res" or "sourcelink" or "appconfig" or "vbruntime" =>
                        throw new InvalidDataException($"Unsupported file-bearing compiler option /{option}."),
                    // The response is retained verbatim. Only diagnostics, emission controls
                    // and switches explicitly joined to the project profile may pass here.
                    "noconfig" or "nologo" or "nostdlib" or "nostdlib+" or
                    "unsafe-" or "checked-" or "d" or "define" or "t" or "target" or
                    "langversion" or "nullable" or "nullable+" or "nullable-" or
                    "out" or "refout" or "doc" or "pdb" or "generatedfilesout" or
                    "warn" or "w" or "nowarn" or "warnaserror" or "warnaserror+" or "warnaserror-" or
                    "debug" or "debug+" or "debug-" or "optimize" or "optimize+" or "optimize-" or
                    "deterministic" or "deterministic+" or "utf8output" or "fullpaths" or
                    "errorreport" or "filealign" or "highentropyva" or "highentropyva+" or
                    "highentropyva-" or "reportanalyzer" or "preferreduilang" => "",
                    "features" when allowAbsolute && colon > 0 &&
                        argument[(colon + 1)..] == "InterceptorsNamespaces=;Microsoft.Extensions.Validation.Generated" => "",
                    "platform" when colon > 0 && argument[(colon + 1)..].Equals("anycpu", StringComparison.OrdinalIgnoreCase) => "",
                    _ => throw new InvalidDataException($"Unsupported Csc option /{option}.")
                };
                if (kind.Length == 0) continue;
                if (colon < 0) throw new InvalidDataException("Implicit compiler file inputs cannot be captured.");
                value = argument[(colon + 1)..];
                if (kind == "metadataReference" && value.Contains('='))
                    throw new InvalidDataException("Aliased references require an explicit alias contract.");
            }
            else if (!argument.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsupported positional Csc input.");
            if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny([';', '*', '?', '"', '\0']) >= 0 ||
                value.Contains(',') && !(allowAbsolute && kind == "source") &&
                !(packed && kind == "sourceLink") &&
                !(packed && kind == "embeddedFile" &&
                    QuotedOperand(sourceLinkResponse!, index, argument, value, token)))
                throw new InvalidDataException("Expected one unambiguous compiler input per argument.");
            string path = Path.GetFullPath(value, cwd);
            string relative = Path.GetRelativePath(cwd, path).Replace('\\', '/');
            bool localRole = packed && kind is "source" or "sourceLink" or "embeddedFile";
            if (relative.Any(char.IsControl) || (!allowAbsolute || localRole) &&
                (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal) ||
                 relative.Contains(':')))
                throw new InvalidDataException("Csc input is outside the staged inventory.");
            if (kind == "sourceLink" && ++links != 1)
                throw new InvalidDataException("Packed capture requires a single SourceLink input.");
            // /embed is a second role for an existing source, not a second source.
            // MSBuild normally places these switches before the positional sources.
            if (packed && kind == "embeddedFile")
            {
                if (!embedded.Add(path) || !logicalNames.Add(Path.GetFileName(path)) || ++inputCount > 512)
                    throw new InvalidDataException("Duplicate, ambiguous or excessive embedded input.");
                yield return (kind, path, index);
                continue;
            }
            bool first = paths.TryAdd(path, kind);
            if ((!first && (kind != "analyzer" || paths[path] != kind)) || ++inputCount > 512)
                throw new InvalidDataException("Duplicate, conflicting or excessive Csc input paths.");
            yield return (kind, allowAbsolute ? path : relative, index);
        }
        if (packed && (links != 1 || embedded.Any(path =>
                !paths.TryGetValue(path, out string? role) || role != "source")))
            throw new InvalidDataException("Packed embedded inputs must be explicit captured sources.");
    }

    private static string RequiredEnvironment(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Required environment variable {name} is missing.");
        return value;
    }

    private static string NormalizeSha256(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        if (normalized.Length != 64 || normalized.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidOperationException("CW_CSC_PROBE_EXPECTED_SHA256 must be 64 hexadecimal characters.");
        return normalized;
    }

    private static string HashFileSha256(string path, CancellationToken token)
    {
        using FileStream stream = GeneratedOutputCapture.OpenPinnedRead(path);
        return Convert.ToHexStringLower(SHA256.HashDataAsync(stream, token).GetAwaiter().GetResult());
    }

    private static string BoundedCaptureReason(Exception ex)
    {
        string reason = ex switch
        {
            DirectoryNotFoundException => "Generated output directory is missing.",
            InvalidDataException => "Generated output capture was refused by path or budget policy.",
            UnauthorizedAccessException => "Generated output capture access was refused.",
            IOException => "Generated output changed or could not be captured.",
            ArgumentException or NotSupportedException => "Generated output path is invalid or unsupported.",
            _ => "Generated output capture failed."
        };
        return reason.Length <= 160 ? reason : reason[..160];
    }

    private static string BoundedCompilerOutputCaptureReason(Exception ex)
    {
        string reason = ex switch
        {
            InvalidDataException => "Compiler output capture was refused by path or byte-budget policy.",
            UnauthorizedAccessException => "Compiler output capture access was refused.",
            IOException => "Compiler output changed or could not be captured.",
            ArgumentException or NotSupportedException => "Compiler output path is invalid or unsupported.",
            _ => "Compiler output capture failed."
        };
        return reason.Length <= 160 ? reason : reason[..160];
    }

    private static string BoundedTargetInputCaptureReason(Exception ex)
    {
        string reason = ex switch
        {
            DirectoryNotFoundException => "Target-input capture directory or input is missing.",
            InvalidDataException => "Target-input journal, pin, schema, or budget was refused.",
            UnauthorizedAccessException => "Target-input capture access was refused.",
            IOException => "Target-input source changed or could not be captured.",
            ArgumentException or NotSupportedException => "Target-input path is invalid or unsupported.",
            _ => "Target-input capture failed."
        };
        return reason.Length <= 160 ? reason : reason[..160];
    }

    private static void AppendRecord(Stream stream, object value)
    {
        byte[] record = JsonSerializer.SerializeToUtf8Bytes(value);
        if (record.Length + 1L > 4 * 1024 * 1024 - stream.Position)
            throw new InvalidDataException("Csc launch log exceeds its reader budget.");
        stream.Write(record);
        stream.WriteByte((byte)'\n');
        stream.Flush();
    }
}
