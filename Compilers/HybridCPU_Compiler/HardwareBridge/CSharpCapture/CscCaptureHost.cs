using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace HardwareBridge.CscLaunchProbe;

public static class CscCaptureHost
{
    private const int ProbeFailureExitCode = 125;
    private const int PinMismatchExitCode = 126;

    public static int Run(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (cancellationToken.IsCancellationRequested) return 130;
        string[] commandArguments = arguments.ToArray();
        string? configuredRun = Environment.GetEnvironmentVariable("CW_CSC_PROBE_RUN_ID");
        // One MSBuild run can launch several compiler processes. Keep their identities separate.
        string runId = HybridCPU.Compiler.HardwareBridge.CSharpCapture.CoreHlsCaptureEngineV1.CreateRunId();
        FileStream? pinnedExecutable = null;
        FileStream? pinnedResponse = null;
        Mutex? generatedRootGate = null;
        bool ownsGeneratedRootGate = false;
        Microsoft.Win32.SafeHandles.SafeFileHandle? pinnedGeneratedRoot = null;
        var compilerLeases = new List<FileStream>();
        var compilerInputs = new List<CompilerInput>();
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
        string? responseCaptureFailure = null;
        long? responseLength = null;
        string? generatedOutputReceipt = null;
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
            if (configuredRun is { Length: > 128 } || configuredRun?.Any(char.IsControl) == true)
                throw new InvalidDataException("Invalid capture run identity.");
            var cwd = Environment.CurrentDirectory;
            string? targetInputManifest = Environment.GetEnvironmentVariable("CW_CSC_PROBE_TARGET_INPUTS_MANIFEST");
            string? probeSha = string.IsNullOrWhiteSpace(targetInputManifest) ? null :
                HashFileSha256(Environment.ProcessPath ?? throw new InvalidDataException("Probe process path is unavailable."));
            var targetPathRaw = RequiredEnvironment("CW_CSC_PROBE_TARGET_PATH");
            var expectedPathRaw = RequiredEnvironment("CW_CSC_PROBE_EXPECTED_PATH");
            var expectedSha = NormalizeSha256(RequiredEnvironment("CW_CSC_PROBE_EXPECTED_SHA256"));
            string? launchParent = Environment.GetEnvironmentVariable("CW_CSC_PROBE_GENERATED_OUTPUT_PARENT");
            if (launchParent is not null)
            {
                GeneratedOutputCapture.ValidateLaunchDirectories(RequiredEnvironment("CW_CSC_PROBE_SOURCE_ROOT"),
                    cwd, launchParent, RequiredEnvironment("CW_CSC_PROBE_GENERATED_OUTPUT_CAPTURE_DIRECTORY"),
                    RequiredEnvironment("CW_CSC_PROBE_LOG_DIRECTORY"), RequiredEnvironment("CW_CSC_PROBE_RSP_DIRECTORY"),
                    RequiredEnvironment("CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY"),
                    Path.GetDirectoryName(RequiredEnvironment("CW_CSC_PROBE_TARGET_INPUTS_MANIFEST")) ??
                        throw new InvalidDataException("Missing manifest parent."),
                    RequiredEnvironment("CW_CSC_PROBE_CHILD_TEMP"));
            }
            var logDirectory = Path.GetFullPath(RequiredEnvironment("CW_CSC_PROBE_LOG_DIRECTORY"));
            var targetPath = Path.GetFullPath(targetPathRaw);
            var expectedPath = Path.GetFullPath(expectedPathRaw);
            var ownPid = Environment.ProcessId;
            using var ownProcess = Process.GetCurrentProcess();
            var timestamp = DateTimeOffset.UtcNow;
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
                    pinnedExecutable = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    observedSha = Convert.ToHexString(SHA256.HashData(pinnedExecutable)).ToLowerInvariant();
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
                ["targetExecutablePath"] = targetPath,
                ["expectedExecutablePath"] = expectedPath,
                ["targetPathPinMatched"] = pathMatches,
                ["targetExecutableSha256"] = observedSha,
                ["expectedExecutableSha256"] = expectedSha,
                ["targetHashPinMatched"] = observedSha is not null &&
                    string.Equals(observedSha, expectedSha, StringComparison.Ordinal),
                ["targetHashFailure"] = hashFailure,
                ["argumentCount"] = commandArguments.Length,
                ["arguments"] = commandArguments,
                ["responseFilePath"] = responsePath,
                ["responseCopyPath"] = responseCopyPath,
                ["targetInputManifestPath"] = Environment.GetEnvironmentVariable("CW_CSC_PROBE_TARGET_INPUTS_MANIFEST"),
                ["targetInputCaptureEnabled"] = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CW_CSC_PROBE_TARGET_INPUTS_MANIFEST")),
                ["childTempDirectory"] = Environment.GetEnvironmentVariable("CW_CSC_PROBE_CHILD_TEMP"),
                ["inheritedTemp"] = Environment.GetEnvironmentVariable("TEMP"),
                ["inheritedTmp"] = Environment.GetEnvironmentVariable("TMP"),
                ["stdio"] = "inherited",
                ["environment"] = "inherited",
                ["childWorkingDirectory"] = cwd,
                ["readBuffersClaimed"] = false
            };
            AppendRecord(log, startRecord);

            if (responseCaptureFailure is not null)
                throw new InvalidOperationException(responseCaptureFailure);

            if (responsePath is not null)
            {
                var attributes = File.GetAttributes(responsePath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Response input is a reparse point.");
                pinnedResponse = new FileStream(responsePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (pinnedResponse.Length > 2 * 1024 * 1024)
                    throw new IOException("Response file exceeds the 2 MiB capture limit.");
                responseLength = pinnedResponse.Length;
                responseSha256 = Convert.ToHexString(SHA256.HashData(pinnedResponse)).ToLowerInvariant();
                pinnedResponse.Position = 0;
                using (var responseCopy = new FileStream(responseCopyPath!, FileMode.CreateNew,
                           FileAccess.Write, FileShare.Read, bufferSize: 65536, FileOptions.WriteThrough))
                {
                    pinnedResponse.CopyTo(responseCopy);
                    responseCopy.Flush(flushToDisk: true);
                }
                pinnedResponse.Position = 0;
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
                if (responsePath is null || responseSha256 is null)
                    throw new InvalidDataException("Same-run target-input capture requires the pinned Csc response snapshot.");
                targetInputCapture = TargetInputCapture.Prepare(targetInputManifest, captureDirectory,
                    configuredRun, nodeKey, Environment.ProcessPath ?? throw new InvalidDataException("Probe process path is unavailable."),
                    probeSha!,
                    responseCopyPath!, responseSha256,
                    cwd, ownPid);
                targetInputCaptureStatus = "Prepared";
                if (pinnedResponse is null) throw new InvalidDataException("Missing Csc response lease.");
                byte[] responseBytes = new byte[checked((int)pinnedResponse.Length)];
                pinnedResponse.ReadExactly(responseBytes);
                pinnedResponse.Position = 0;
                var expanded = TargetInputCapture.ResponseArguments(responseBytes);
                if (expanded.Any(argument => argument.StartsWith('@')))
                    throw new InvalidDataException("Nested compiler response files are outside the captured input closure.");
                capturedArguments = commandArguments.SelectMany(argument => argument.StartsWith('@')
                    ? expanded : new[] { argument }).ToArray();
                HoldCompilerInputs(cwd, capturedArguments, compilerLeases, compilerInputs, cancellationToken);
            }
            else if (new[] { "CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY", "CW_CSC_PROBE_RUN_ID",
                             "CW_CSC_PROBE_NODE_KEY" }
                     .Any(name => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
                throw new InvalidDataException("Target-input capture environment must be supplied as a complete set.");

            var startInfo = new ProcessStartInfo
            {
                FileName = targetPath,
                WorkingDirectory = cwd,
                UseShellExecute = false,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };
            foreach (var argument in commandArguments)
                startInfo.ArgumentList.Add(argument);
            string? childTemp = Environment.GetEnvironmentVariable("CW_CSC_PROBE_CHILD_TEMP");
            if (!string.IsNullOrWhiteSpace(childTemp))
            {
                childTemp = Path.GetFullPath(childTemp);
                if (!Directory.Exists(childTemp))
                    throw new DirectoryNotFoundException("Pinned Csc child TEMP directory is missing: " + childTemp);
                startInfo.Environment["TEMP"] = childTemp;
                startInfo.Environment["TMP"] = childTemp;
            }

            // Resolve the output root before launch from the leased response, never
            // from a mutable copy after Csc exits. A previous build's output tree
            // cannot demonstrate either fresh output or a zero-output execution.
            string? generatedCaptureDirectory = Environment.GetEnvironmentVariable("CW_CSC_PROBE_GENERATED_OUTPUT_CAPTURE_DIRECTORY");
            string? generatedRoot = null;

            if (launchParent is not null && (string.IsNullOrWhiteSpace(generatedCaptureDirectory) || capturedArguments is null))
                throw new InvalidDataException("Generated output parent requires a publication directory and same-run task inputs.");
            if (!string.IsNullOrWhiteSpace(generatedCaptureDirectory))
            {
                try
                {
                    string[] generatedArguments = capturedArguments ?? commandArguments;
                    if (capturedArguments is null && pinnedResponse is not null)
                    {
                        pinnedResponse.Position = 0;
                        byte[] response = new byte[checked((int)pinnedResponse.Length)];
                        pinnedResponse.ReadExactly(response);
                        var expanded = TargetInputCapture.ResponseArguments(response);
                        if (expanded.Any(argument => argument.StartsWith('@')))
                            throw new InvalidDataException("Nested responses cannot identify a generated output root.");
                        generatedArguments = commandArguments.SelectMany(argument => argument.StartsWith('@')
                            ? expanded : new[] { argument }).ToArray();
                        pinnedResponse.Position = 0;
                    }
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
                            logDirectory, responseDirectoryRaw,
                            Environment.GetEnvironmentVariable("CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY"),
                            Environment.GetEnvironmentVariable("CW_CSC_PROBE_CHILD_TEMP"));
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

            using var child = new Process { StartInfo = startInfo };
            cancellationToken.ThrowIfCancellationRequested();
            if (!child.Start())
                throw new InvalidOperationException("Process.Start returned false.");

            childStarted = true;
            var childPid = child.Id;
            long? childCreationFileTimeUtc = TryGetCreationFileTimeUtc(child);
            var childStartedUtc = DateTimeOffset.UtcNow;
            try
            {
                child.WaitForExitAsync(cancellationToken).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                bool terminationRequested = !child.HasExited;
                try
                {
                    if (terminationRequested) child.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (child.HasExited)
                {
                    // Child exited between the state check and the termination request.
                }
                child.WaitForExit();
                childExitCode = child.ExitCode;
                AppendRecord(log, new Dictionary<string, object?>
                {
                    ["schema"] = "hybridcpu.csc-launch-probe/v1",
                    ["record"] = "result",
                    ["runId"] = runId,
                    ["timestampUtc"] = DateTimeOffset.UtcNow,
                    ["status"] = "Cancelled",
                    ["childStarted"] = true,
                    ["childPid"] = child.Id,
                    ["childExitCode"] = childExitCode,
                    ["childProcessTreeTerminationRequested"] = terminationRequested
                });
                log.Flush(flushToDisk: true);
                logFinalized = true;
                return 130;
            }
            childExitCode = child.ExitCode;
            if (childExitCode == 0 && targetInputCapture is not null)
            {
                try
                {
                    compilerOutputPins = CaptureCompilerOutputs(cwd, capturedArguments ??
                        throw new InvalidDataException("Leased compiler arguments are unavailable."));
                    compilerOutputCaptureStatus = "Captured";
                }
                catch (Exception ex)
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
                        responseSha256 ?? throw new InvalidDataException("Pinned Csc response SHA is unavailable."));
                    targetInputCaptureSha256 = HashFileSha256(targetInputCaptureReceipt);
                    targetInputCaptureStatus = "Captured";
                }
                catch (Exception ex)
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
                    var published = GeneratedOutputCapture.Capture(generatedRoot, generatedCaptureDirectory,
                        ownPid, child.Id, childExitCode.Value, targetPath, observedSha!, commandArguments, responseSha256,
                        null, pinnedGeneratedRoot ?? throw new IOException("Generated directory lease is missing."));
                    generatedOutputReceipt = published.ReceiptPath;
                    generatedOutputPins = published.Files;
                    generatedOutputCaptureStatus = "Captured";
                }
                catch (Exception ex)
                {
                    generatedOutputCaptureStatus = ex is DirectoryNotFoundException
                        ? "OutputDirectoryMissing"
                        : "Refused";
                    generatedOutputCaptureReason = BoundedCaptureReason(ex);
                    generatedOutputReceipt = null;
                }
            }
            AppendRecord(log, new Dictionary<string, object?>
            {
                ["schema"] = "hybridcpu.csc-launch-probe/v1",
                ["record"] = "result",
                ["runId"] = runId,
                ["timestampUtc"] = DateTimeOffset.UtcNow,
                ["status"] = "Exited",
                ["childStarted"] = true,
                ["childPid"] = childPid,
                ["childCreationFileTimeUtc"] = childCreationFileTimeUtc,
                ["childStartedUtc"] = childStartedUtc,
                ["responseCopyPath"] = responseCopyPath,
                ["responseBytes"] = responseLength,
                ["responseSha256"] = responseSha256,
                ["generatedOutputReceipt"] = generatedOutputReceipt,
                ["leasedResponseInputs"] = targetInputCapture is null ? null : compilerInputs,
                ["generatedOutputPins"] = generatedOutputPins?.Select(file => new
                {
                    path = file.Path.Replace('\\', '/'), bytes = file.Bytes, sha256 = file.Sha256
                }).ToArray(),
                ["compilerOutputPins"] = compilerOutputPins?.Select(file => new
                {
                    path = file.Path.Replace('\\', '/'), bytes = file.Bytes, sha256 = file.Sha256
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
            });
            log.Flush(flushToDisk: true);
            logFinalized = true;
            if (childExitCode == 0 && launchParent is not null && generatedOutputCaptureStatus != "Captured")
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
            log?.Dispose();
            pinnedGeneratedRoot?.Dispose();
            if (generatedRootGate is not null)
            {
                if (ownsGeneratedRootGate) generatedRootGate.ReleaseMutex();
                generatedRootGate.Dispose();
            }
            foreach (var lease in compilerLeases) lease.Dispose();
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

    private sealed record CompilerInput(string Kind, string RelativePath, long Bytes, string Sha256);
    private sealed record CompilerOutputPin(string Path, long Bytes, string Sha256);

    // Pin the actual output artifacts named by the exact response file after the
    // compiler exits. Parent project-reference bindings consume these identities.
    private static CompilerOutputPin[] CaptureCompilerOutputs(string cwd, string[] arguments)
    {
        var outputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string argument in arguments)
        {
            if (!(argument.StartsWith("/out:", StringComparison.OrdinalIgnoreCase) ||
                  argument.StartsWith("-out:", StringComparison.OrdinalIgnoreCase) ||
                  argument.StartsWith("/refout:", StringComparison.OrdinalIgnoreCase) ||
                  argument.StartsWith("-refout:", StringComparison.OrdinalIgnoreCase)))
                continue;
            int colon = argument.IndexOf(':');
            if (!switches.Add(argument[1..colon]))
                throw new InvalidDataException("Csc output switch is duplicated.");
            string value = argument[(colon + 1)..].Trim().Trim('"');
            if (value.Length == 0) throw new InvalidDataException("Csc output switch is empty.");
            string path = Path.GetFullPath(value, cwd);
            if (!outputs.Add(path)) throw new InvalidDataException("Csc output path is duplicated.");
        }
        if (!switches.Contains("out") || outputs.Count is < 1 or > 2)
            throw new InvalidDataException("Csc response must identify one output and at most one reference output.");
        var pins = new List<CompilerOutputPin>(outputs.Count);
        long total = 0;
        foreach (string path in outputs)
        {
            string local = Path.GetRelativePath(cwd, path);
            if (Path.IsPathRooted(local) || local == ".." || local.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Csc output is outside the captured working directory.");
            TargetInputCapture.RejectReparsePath(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 1 or > 128L * 1024 * 1024)
                throw new InvalidDataException("Csc output length is outside its capture bound.");
            total = checked(total + stream.Length);
            if (total > 256L * 1024 * 1024)
                throw new InvalidDataException("Csc outputs exceed their aggregate capture bound.");
            string relative = Path.GetRelativePath(cwd, path).Replace('\\', '/');
            pins.Add(new(relative, stream.Length,
                Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()));
        }
        return pins.OrderBy(pin => pin.Path, StringComparer.Ordinal).ToArray();
    }

    // Keep the response's local compiler inputs open without write/delete sharing
    // for the lifetime of the child. These leases alone do not prove any reads.
    private static void HoldCompilerInputs(string cwd, string[] arguments, List<FileStream> leases,
        List<CompilerInput> inputs, CancellationToken token)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (string argument in arguments)
        {
            token.ThrowIfCancellationRequested();
            string value = argument;
            string kind = "source";
            if (argument.StartsWith('/') || argument.StartsWith('-'))
            {
                int colon = argument.IndexOf(':');
                if (colon < 2) continue;
                kind = argument[1..colon].ToLowerInvariant() switch
                {
                    "r" or "reference" or "link" => "metadataReference",
                    "a" or "analyzer" => "analyzer",
                    "additionalfile" => "additionalFile",
                    "analyzerconfig" => "analyzerConfig",
                    "embed" => "embeddedFile",
                    _ => ""
                };
                if (kind.Length == 0) continue;
                value = argument[(colon + 1)..];
                if (kind == "metadataReference" && value.IndexOf('=') is > 0 and var equal &&
                    !value[..equal].Contains('\\') && !value[..equal].Contains('/'))
                    value = value[(equal + 1)..];
            }
            else if (!argument.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (string part in value.Split(';'))
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(part)) throw new InvalidDataException("Empty Csc input path.");
                string path = Path.GetFullPath(part, cwd);
                string relative = Path.GetRelativePath(cwd, path).Replace('\\', '/');
                // External framework files are not local staged inputs. An observation
                // requiring one of these paths must fail the inventory join.
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                    continue;
                if (!paths.TryAdd(path, kind))
                {
                    if (paths[path] != kind)
                        throw new InvalidDataException("One Csc input path has conflicting compiler roles.");
                    continue;
                }
                if (leases.Count >= 512) throw new InvalidDataException("Too many local Csc input leases.");
                TargetInputCapture.RejectReparsePath(path);
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                leases.Add(stream);
                long length = stream.Length;
                total = checked(total + length);
                if (length > 64L * 1024 * 1024 || total > 256L * 1024 * 1024)
                    throw new InvalidDataException("Local Csc input leases exceed the capture budget.");
                string hash = Convert.ToHexStringLower(SHA256.HashDataAsync(stream, token).GetAwaiter().GetResult());
                inputs.Add(new(kind, relative, length, hash));
            }
        }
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

    private static string HashFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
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
        JsonSerializer.Serialize(stream, value);
        stream.WriteByte((byte)'\n');
        stream.Flush();
    }
}
