using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

var probe = Required("CW_CSC_PROBE_EXE");
var fixture = Required("CW_CSC_FIXTURE_EXE");
var root = Path.Combine(Path.GetTempPath(), "cw-csc-launch-probe-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var cwd = Path.Combine(root, "cwd with spaces Ω Ж");
    Directory.CreateDirectory(cwd);
    var logDirectory = Path.Combine(root, "logs");
    Directory.CreateDirectory(logDirectory);
    var capture = Path.Combine(root, "fixture.json");
    var argvCases = new[] { "", "with spaces", "embedded\"quote", "trailing\\", "Юникод Ω", "@opaque.rsp", "-define:ONE;TWO" };

    var success = RunProbe(probe, fixture, cwd, logDirectory, capture, argvCases, 0, stdinText: "stdin sentinel");
    Equal(0, success.ExitCode, "success exit");
    True(success.Stdout.Contains("fixture stdout", StringComparison.Ordinal), "stdout inheritance");
    True(success.Stderr.Contains("fixture stderr", StringComparison.Ordinal), "stderr inheritance");
    var fixtureRecord = JsonDocument.Parse(File.ReadAllText(capture)).RootElement;
    SequenceEqual(argvCases, fixtureRecord.GetProperty("arguments").EnumerateArray().Select(x => x.GetString()!).ToArray(), "argv preservation");
    Equal(cwd, fixtureRecord.GetProperty("currentDirectory").GetString(), "Unicode/spaces cwd");
    Equal("stdin sentinel", fixtureRecord.GetProperty("standardInput").GetString(), "stdin inheritance");
    var log = ReadLog(success.LogPath!);
    Equal("launch", log[0].GetProperty("record").GetString(), "launch log record");
    True(log[0].GetProperty("probePid").GetInt32() > 0, "probe PID present");
    Equal(cwd, log[0].GetProperty("workingDirectory").GetString(), "logged cwd");
    Equal(fixtureRecord.GetProperty("pid").GetInt32(), log[1].GetProperty("childPid").GetInt32(), "child PID crosswalk");
    Equal(0, log[1].GetProperty("childExitCode").GetInt32(), "logged child exit");
    SequenceEqual(argvCases, log[0].GetProperty("arguments").EnumerateArray().Select(x => x.GetString()!).ToArray(), "logged argv");
    Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture))).ToLowerInvariant(),
        log[0].GetProperty("targetExecutableSha256").GetString(), "target hash");
    Equal(false, log[0].GetProperty("readBuffersClaimed").GetBoolean(), "read buffers not claimed");
    Equal(fixtureRecord.GetProperty("pid").GetInt32(), log[^1].GetProperty("childPid").GetInt32(), "child PID crosswalk");
    Equal(0, log[^1].GetProperty("childExitCode").GetInt32(), "logged child exit");

    var generatedCaptureRoot = Path.Combine(root, "generated-captures");
    Directory.CreateDirectory(generatedCaptureRoot);
    var emptyGeneratedRoot = Path.Combine(root, "generated-empty");
    Directory.CreateDirectory(emptyGeneratedRoot);
    var emptyChildCapture = Path.Combine(root, "generated-empty-child.json");
    var emptyRun = RunProbe(probe, fixture, cwd, logDirectory, emptyChildCapture,
        new[] { "/generatedfilesout:" + emptyGeneratedRoot }, 0, generatedOutputCaptureDirectory: generatedCaptureRoot);
    Equal(0, emptyRun.ExitCode, "empty generated-output capture child exit");
    var emptyLog = ReadLog(emptyRun.LogPath!)[^1];
    string emptyReceiptPath = emptyLog.GetProperty("generatedOutputReceipt").GetString()!;
    var emptyReceipt = JsonDocument.Parse(File.ReadAllText(emptyReceiptPath)).RootElement;
    Equal("hybridcpu.csc-generated-output-capture/v1", emptyReceipt.GetProperty("schema").GetString(), "generated receipt schema");
    Equal("DiagnosticOnly", emptyReceipt.GetProperty("qualification").GetString(), "generated receipt diagnostic status");
    Equal("NotAdmitted", emptyReceipt.GetProperty("admission").GetString(), "generated receipt admission status");
    Equal(0, emptyReceipt.GetProperty("files").GetArrayLength(), "empty generated inventory");
    Equal(emptyGeneratedRoot, emptyReceipt.GetProperty("generatedFilesOutRoot").GetString(), "empty root exact pin");
    Equal(JsonDocument.Parse(File.ReadAllText(emptyChildCapture)).RootElement.GetProperty("pid").GetInt32(),
        emptyReceipt.GetProperty("childPid").GetInt32(), "empty receipt child PID");
    Equal(0, emptyReceipt.GetProperty("childExitCode").GetInt32(), "empty receipt child exit");

    var missingGeneratedRoot = Path.Combine(root, "generated-missing");
    var missingGeneratedRun = RunProbe(probe, fixture, cwd, logDirectory,
        Path.Combine(root, "generated-missing-child.json"),
        new[] { "/generatedfilesout:" + missingGeneratedRoot }, 0,
        generatedOutputCaptureDirectory: generatedCaptureRoot);
    Equal(0, missingGeneratedRun.ExitCode, "missing output preserves child exit");
    var missingGeneratedResult = ReadLog(missingGeneratedRun.LogPath!)[^1];
    Equal("OutputDirectoryMissing", missingGeneratedResult.GetProperty("generatedOutputCaptureStatus").GetString(),
        "missing output status explicit");
    Equal(JsonValueKind.Null, missingGeneratedResult.GetProperty("generatedOutputReceipt").ValueKind,
        "missing output has no receipt");
    True(missingGeneratedResult.GetProperty("generatedOutputCaptureReason").GetString()!.Length <= 160,
        "missing output reason bounded");

    var generatedRoot = Path.Combine(root, "generated-nonempty");
    byte[] generatedBytes = "generated bytes Ω\n"u8.ToArray();
    var generatedFile = Path.Combine(generatedRoot, "nested", "Generated.g.cs");
    var nonemptyRun = RunProbe(probe, fixture, cwd, logDirectory, Path.Combine(root, "generated-child.json"),
        new[] { "/generatedfilesout:" + generatedRoot }, 0, generatedOutputCaptureDirectory: generatedCaptureRoot,
        generatedOutputFile: generatedFile, generatedOutputText: System.Text.Encoding.UTF8.GetString(generatedBytes));
    Equal(0, nonemptyRun.ExitCode, "nonempty generated-output capture child exit");
    var nonemptyReceipt = JsonDocument.Parse(File.ReadAllText(ReadLog(nonemptyRun.LogPath!)[^1]
        .GetProperty("generatedOutputReceipt").GetString()!)).RootElement;
    var captured = nonemptyReceipt.GetProperty("files").EnumerateArray().Single();
    Equal("nested\\Generated.g.cs", captured.GetProperty("path").GetString(), "generated relative path");
    Equal(generatedBytes.Length, captured.GetProperty("bytes").GetInt64(), "generated byte length");
    Equal(Convert.ToHexString(SHA256.HashData(generatedBytes)).ToLowerInvariant(), captured.GetProperty("sha256").GetString(), "generated SHA-256");
    True(generatedBytes.SequenceEqual(File.ReadAllBytes(captured.GetProperty("capturedPath").GetString()!)), "captured generated bytes exact");
    Equal(generatedRoot, GeneratedOutputCapture.FindGeneratedRoot(new[] { "@pinned.rsp" },
        "/noconfig /generatedfilesout:\"" + generatedRoot + "\""), "response option path binding");
    Throws<InvalidDataException>(() => GeneratedOutputCapture.FindGeneratedRoot(Array.Empty<string>(),
        "/generatedfilesout:" + generatedRoot + " /generatedfilesout:" + generatedRoot),
        "duplicate generated-output options refused");

    var traversalRoot = Path.Combine(root, "generated-traversal");
    Directory.CreateDirectory(traversalRoot);
    var traversalArg = Path.Combine(traversalRoot, "..", "generated-traversal");
    var traversal = RunProbe(probe, fixture, cwd, logDirectory, Path.Combine(root, "generated-traversal-child.json"),
        new[] { "/generatedfilesout:" + traversalArg }, 0, generatedOutputCaptureDirectory: generatedCaptureRoot);
    Equal(0, traversal.ExitCode, "capture refusal preserves child exit");
    var traversalResult = ReadLog(traversal.LogPath!)[^1];
    Equal("Refused", traversalResult.GetProperty("generatedOutputCaptureStatus").GetString(),
        "capture refusal status explicit");
    Equal(JsonValueKind.Null, traversalResult.GetProperty("generatedOutputReceipt").ValueKind,
        "capture refusal has no receipt");
    True(traversalResult.GetProperty("generatedOutputCaptureReason").GetString()!.Length <= 160,
        "capture refusal reason bounded");
    Equal(2, Directory.GetFiles(generatedCaptureRoot, "*.receipt.json").Length, "traversal refusal publishes no receipt");

    var overlapRoot = Path.Combine(root, "generated-overlap");
    Directory.CreateDirectory(overlapRoot);
    var nestedCapture = Path.Combine(overlapRoot, "capture");
    Throws<InvalidDataException>(() => GeneratedOutputCapture.Capture(overlapRoot, nestedCapture, 1, 2, 0,
        fixture, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture))).ToLowerInvariant(),
        Array.Empty<string>(), null), "overlapping output capture root refused");
    True(!Directory.Exists(nestedCapture), "overlap refusal did not mutate generated source tree");

    var mutationRoot = Path.Combine(root, "generated-mutation");
    Directory.CreateDirectory(mutationRoot);
    var mutationFile = Path.Combine(mutationRoot, "Generator.g.cs");
    File.WriteAllText(mutationFile, "before");
    var mutationPublish = Path.Combine(root, "mutation-capture");
    Directory.CreateDirectory(mutationPublish);
    Throws<IOException>(() => GeneratedOutputCapture.Capture(mutationRoot, mutationPublish, 1, 2, 0,
        fixture, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture))).ToLowerInvariant(),
        Array.Empty<string>(), null, () => File.WriteAllText(mutationFile, "changed-after-inventory")),
        "mutation between inventory and copy refused");
    Equal(0, Directory.GetFiles(mutationPublish, "*.receipt.json").Length, "mutation publishes no receipt");

    var budgetRoot = Path.Combine(root, "generated-budget");
    Directory.CreateDirectory(budgetRoot);
    using (var oversized = new FileStream(Path.Combine(budgetRoot, "too-large.cs"), FileMode.CreateNew))
        oversized.SetLength(GeneratedOutputCapture.MaxFileBytes + 1);
    var budgetPublish = Path.Combine(root, "budget-capture");
    Directory.CreateDirectory(budgetPublish);
    Throws<InvalidDataException>(() => GeneratedOutputCapture.Capture(budgetRoot, budgetPublish, 1, 2, 0,
        fixture, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture))).ToLowerInvariant(),
        Array.Empty<string>(), null), "oversized generated file refused");
    Equal(0, Directory.GetFiles(budgetPublish, "*.receipt.json").Length, "budget refusal publishes no receipt");

    var rspSource = Path.Combine(root, "captured response Ω.rsp");
    var rspBytes = System.Text.Encoding.UTF8.GetBytes("/noconfig\r\n@input with spaces.cs\r\n");
    File.WriteAllBytes(rspSource, rspBytes);
    var rspCopyDirectory = Path.Combine(root, "rsp copies");
    Directory.CreateDirectory(rspCopyDirectory);
    var rspRun = RunProbe(probe, fixture, cwd, logDirectory, Path.Combine(root, "rsp-fixture.json"),
        new[] { "@" + rspSource }, 0, responseDirectory: rspCopyDirectory);
    Equal(0, rspRun.ExitCode, "response snapshot child exit");
    var rspLog = ReadLog(rspRun.LogPath!);
    var rspSnapshot = rspLog.Single(row => row.GetProperty("record").GetString() == "response-snapshot");
    var rspCopy = rspSnapshot.GetProperty("responseCopyPath").GetString()!;
    True(rspBytes.SequenceEqual(File.ReadAllBytes(rspCopy)), "raw response snapshot bytes");
    Equal(Convert.ToHexString(SHA256.HashData(rspBytes)).ToLowerInvariant(),
        rspSnapshot.GetProperty("responseSha256").GetString(), "response snapshot hash");
    Equal(true, rspSnapshot.GetProperty("sourceHeldReadOnlyUntilChildExit").GetBoolean(), "response held read-only");

    var responseGeneratedRoot = Path.Combine(root, "response-generated-root");
    Directory.CreateDirectory(responseGeneratedRoot);
    var generatedRsp = Path.Combine(root, "generated-output.rsp");
    var generatedRspBytes = System.Text.Encoding.UTF8.GetBytes("/noconfig /generatedfilesout:\"" + responseGeneratedRoot + "\"\r\n");
    File.WriteAllBytes(generatedRsp, generatedRspBytes);
    var responseGeneratedRun = RunProbe(probe, fixture, cwd, logDirectory,
        Path.Combine(root, "response-generated-child.json"), new[] { "@" + generatedRsp }, 0,
        responseDirectory: rspCopyDirectory, generatedOutputCaptureDirectory: generatedCaptureRoot);
    Equal(0, responseGeneratedRun.ExitCode, "response-file generated capture child exit");
    var responseGeneratedLog = ReadLog(responseGeneratedRun.LogPath!);
    var responseGeneratedSnapshot = responseGeneratedLog.Single(row => row.GetProperty("record").GetString() == "response-snapshot");
    var responseGeneratedReceipt = JsonDocument.Parse(File.ReadAllText(responseGeneratedLog[^1]
        .GetProperty("generatedOutputReceipt").GetString()!)).RootElement;
    Equal(responseGeneratedSnapshot.GetProperty("responseSha256").GetString(),
        responseGeneratedReceipt.GetProperty("responseSha256").GetString(), "receipt uses exact pinned response SHA");
    Equal(responseGeneratedRoot, responseGeneratedReceipt.GetProperty("generatedFilesOutRoot").GetString(),
        "response-file output root");

    var targetProject = Path.Combine(root, "TargetFixture.csproj");
    var targetAssets = Path.Combine(root, "project.assets.json");
    File.WriteAllText(targetProject, "<Project />");
    File.WriteAllText(targetAssets, "{\"version\":3}");
    var targetManifest = Path.Combine(root, "target-inputs.tsv");
    var targetResponse = Path.Combine(root, "target-inputs.rsp");
    File.WriteAllText(targetResponse, "/analyzer:\"" + fixture + "\"", new System.Text.UTF8Encoding(false));
    var targetCaptureDirectory = Path.Combine(root, "target-input-capture");
    Directory.CreateDirectory(targetCaptureDirectory);
    WriteTargetManifest(targetManifest, "run-target-1", "node-target-A", targetProject, targetAssets, fixture);
    var targetRun = RunProbe(probe, fixture, cwd, logDirectory, Path.Combine(root, "target-child.json"),
        new[] { "@" + targetResponse }, 0, responseDirectory: rspCopyDirectory,
        targetInputManifest: targetManifest, targetInputCaptureDirectory: targetCaptureDirectory,
        targetRunId: "run-target-1", targetNodeKey: "node-target-A");
    Equal(0, targetRun.ExitCode, "target-input captured child exit");
    var targetResult = ReadLog(targetRun.LogPath!)[^1];
    Equal("Captured", targetResult.GetProperty("targetInputCaptureStatus").GetString(), "target-input receipt status");
    string targetReceiptPath = targetResult.GetProperty("targetInputCaptureReceipt").GetString()!;
    var targetReceipt = JsonDocument.Parse(File.ReadAllText(targetReceiptPath)).RootElement;
    Equal("circuitweave.csharp-hls-csc-target-input-capture/v1", targetReceipt.GetProperty("schema").GetString(), "target-input schema");
    Equal("DiagnosticOnly", targetReceipt.GetProperty("qualification").GetString(), "target-input qualification fixed");
    Equal("NotAdmitted", targetReceipt.GetProperty("admission").GetString(), "target-input admission fixed");
    Equal("run-target-1", targetReceipt.GetProperty("runId").GetString(), "target-input run ID");
    Equal("node-target-A", targetReceipt.GetProperty("nodeKey").GetString(), "target-input node key");
    Equal(2, targetReceipt.GetProperty("targets").GetArrayLength(), "both target observations present");
    Equal("ResolveLockFileAnalyzers", targetReceipt.GetProperty("targets")[0].GetProperty("name").GetString(), "first observed target order");
    Equal("ResolveTargetingPackAssets", targetReceipt.GetProperty("targets")[1].GetProperty("name").GetString(), "second observed target order");
    Equal(2, targetReceipt.GetProperty("targets")[0].GetProperty("items").GetArrayLength(), "target analyzer and dependency rows");
    Equal(1, targetReceipt.GetProperty("targets")[1].GetProperty("items").GetArrayLength(), "target-pack analyzer rows");
    var targetInvocation = targetReceipt.GetProperty("cscInvocation");
    Equal(1, targetInvocation.GetProperty("analyzerRootCount").GetInt32(), "actual response analyzer root count");
    Equal(targetResult.GetProperty("responseSha256").GetString(), targetInvocation.GetProperty("responseSha256").GetString(), "response pin joined");
    True(!targetInvocation.TryGetProperty("cscInputCaptureSha256", out _), "sidecar avoids unavailable pre-final Csc capture digest");
    var capturedRoot = targetInvocation.GetProperty("analyzerRoots")[0];
    Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture))).ToLowerInvariant(),
        capturedRoot.GetProperty("sha256").GetString(), "exact Csc analyzer root bytes rehashed");
    string capturedRootPath = Path.Combine(Path.GetDirectoryName(targetReceiptPath)!,
        capturedRoot.GetProperty("capturedPath").GetString()!.Replace('/', Path.DirectorySeparatorChar));
    True(File.ReadAllBytes(fixture).SequenceEqual(File.ReadAllBytes(capturedRootPath)),
        "captured Csc analyzer bytes exact");

    var targetManifestV2 = Path.Combine(root, "target-inputs-v2.tsv");
    var targetCaptureDirectoryV2 = Path.Combine(root, "target-input-capture-v2");
    Directory.CreateDirectory(targetCaptureDirectoryV2);
    WriteTargetManifestV2(targetManifestV2, "run-target-v2", "node-target-A", targetProject, targetAssets,
        fixture, fixture);
    var targetRunV2 = RunProbe(probe, fixture, cwd, logDirectory, Path.Combine(root, "target-v2-child.json"),
        new[] { "@" + targetResponse }, 0, responseDirectory: rspCopyDirectory,
        targetInputManifest: targetManifestV2, targetInputCaptureDirectory: targetCaptureDirectoryV2,
        targetRunId: "run-target-v2", targetNodeKey: "node-target-A");
    Equal(0, targetRunV2.ExitCode, "v2 target-input captured child exit");
    var targetResultV2 = ReadLog(targetRunV2.LogPath!)[^1];
    Equal("Captured", targetResultV2.GetProperty("targetInputCaptureStatus").GetString(), "v2 target-input receipt status");
    string targetReceiptPathV2 = targetResultV2.GetProperty("targetInputCaptureReceipt").GetString()!;
    var targetReceiptV2 = JsonDocument.Parse(File.ReadAllText(targetReceiptPathV2)).RootElement;
    Equal("circuitweave.csharp-hls-csc-target-input-capture/v2", targetReceiptV2.GetProperty("schema").GetString(), "v2 target-input schema");
    Equal("DiagnosticOnly", targetReceiptV2.GetProperty("qualification").GetString(), "v2 target-input qualification fixed");
    Equal("NotAdmitted", targetReceiptV2.GetProperty("admission").GetString(), "v2 target-input admission fixed");
    Equal(3, targetReceiptV2.GetProperty("targets").GetArrayLength(), "v2 has pre-compile target boundary");
    var earlyTargetItems = targetReceiptV2.GetProperty("targets");
    Equal(false, earlyTargetItems[0].GetProperty("items")[0].TryGetProperty("nuGetPackageId", out _),
        "v2 early target rows retain legacy fields without package metadata");
    Equal(false, earlyTargetItems[1].GetProperty("items")[0].TryGetProperty("nuGetPackageVersion", out _),
        "v2 targeting-pack rows retain legacy fields without package metadata");
    Equal("BeforeCoreCompile", targetReceiptV2.GetProperty("targets")[2].GetProperty("name").GetString(), "v2 final target order");
    var finalItems = targetReceiptV2.GetProperty("targets")[2].GetProperty("items");
    Equal(2, finalItems.GetArrayLength(), "v2 final Analyzer and AnalyzerDependency items");
    Equal("fixture.package", finalItems[0].GetProperty("nuGetPackageId").GetString(), "v2 package metadata retained");
    Equal("1.2.3", finalItems[0].GetProperty("nuGetPackageVersion").GetString(), "v2 package version retained");
    var analyzerCrosswalk = targetReceiptV2.GetProperty("analyzerRootCrosswalk");
    Equal("Complete", analyzerCrosswalk.GetProperty("coverage").GetString(), "v2 exact root/item byte crosswalk complete");
    Equal(1, analyzerCrosswalk.GetProperty("matchedRootCount").GetInt32(), "v2 root match count");
    Equal(0, analyzerCrosswalk.GetProperty("missingRootCount").GetInt32(), "v2 missing root count");
    Equal("Complete", analyzerCrosswalk.GetProperty("rows")[0].GetProperty("status").GetString(), "v2 root row status");
    string finalCapturedItemPath = Path.Combine(Path.GetDirectoryName(targetReceiptPathV2)!,
        finalItems[0].GetProperty("capturedPath").GetString()!.Replace('/', Path.DirectorySeparatorChar));
    True(File.ReadAllBytes(fixture).SequenceEqual(File.ReadAllBytes(finalCapturedItemPath)),
        "v2 final Analyzer item exact bytes retained");

    var targetManifestV2Mismatch = Path.Combine(root, "target-inputs-v2-mismatch.tsv");
    var targetCaptureDirectoryV2Mismatch = Path.Combine(root, "target-input-capture-v2-mismatch");
    Directory.CreateDirectory(targetCaptureDirectoryV2Mismatch);
    WriteTargetManifestV2(targetManifestV2Mismatch, "run-target-v2-mismatch", "node-target-A", targetProject,
        targetAssets, targetProject, targetProject);
    var targetRunV2Mismatch = RunProbe(probe, fixture, cwd, logDirectory,
        Path.Combine(root, "target-v2-mismatch-child.json"), new[] { "@" + targetResponse }, 0,
        responseDirectory: rspCopyDirectory, targetInputManifest: targetManifestV2Mismatch,
        targetInputCaptureDirectory: targetCaptureDirectoryV2Mismatch, targetRunId: "run-target-v2-mismatch",
        targetNodeKey: "node-target-A");
    Equal(0, targetRunV2Mismatch.ExitCode, "v2 mismatch preserves child exit");
    var mismatchResult = ReadLog(targetRunV2Mismatch.LogPath!)[^1];
    var mismatchReceipt = JsonDocument.Parse(File.ReadAllText(mismatchResult
        .GetProperty("targetInputCaptureReceipt").GetString()!)).RootElement;
    Equal("Incomplete", mismatchReceipt.GetProperty("analyzerRootCrosswalk").GetProperty("coverage").GetString(),
        "v2 mismatched final Analyzer roots stay incomplete");
    Equal(1, mismatchReceipt.GetProperty("analyzerRootCrosswalk").GetProperty("missingRootCount").GetInt32(),
        "v2 missing root recorded");

    WriteTargetManifest(targetManifest, "wrong-run", "node-target-A", targetProject, targetAssets, fixture);
    var targetMismatch = RunProbe(probe, fixture, cwd, logDirectory, Path.Combine(root, "target-mismatch-child.json"),
        new[] { "@" + targetResponse }, 0, responseDirectory: rspCopyDirectory,
        targetInputManifest: targetManifest, targetInputCaptureDirectory: targetCaptureDirectory,
        targetRunId: "run-target-1", targetNodeKey: "node-target-A");
    Equal(125, targetMismatch.ExitCode, "wrong run binding fails before child launch");
    True(!File.Exists(Path.Combine(root, "target-mismatch-child.json")), "wrong run manifest did not launch child");
    Equal(false, ReadLog(targetMismatch.LogPath!)[^1].GetProperty("childStarted").GetBoolean(),
        "wrong run failure is journaled as no child");

    WriteTargetManifest(targetManifest, "run-target-1", "wrong-node", targetProject, targetAssets, fixture);
    var nodeMismatch = RunProbe(probe, fixture, cwd, logDirectory, Path.Combine(root, "node-mismatch-child.json"),
        new[] { "@" + targetResponse }, 0, responseDirectory: rspCopyDirectory,
        targetInputManifest: targetManifest, targetInputCaptureDirectory: targetCaptureDirectory,
        targetRunId: "run-target-1", targetNodeKey: "node-target-A");
    Equal(125, nodeMismatch.ExitCode, "wrong node binding fails before child launch");
    True(!File.Exists(Path.Combine(root, "node-mismatch-child.json")), "wrong node manifest did not launch child");

    var missingRspDirectory = Path.Combine(root, "missing-rsp-copy");
    Directory.CreateDirectory(missingRspDirectory);
    var missingRsp = RunProbe(probe, fixture, cwd, logDirectory, Path.Combine(root, "missing-rsp.json"),
        new[] { "@" + Path.Combine(root, "does-not-exist.rsp") }, 0, responseDirectory: missingRspDirectory);
    Equal(125, missingRsp.ExitCode, "missing response fails closed");
    True(!File.Exists(Path.Combine(root, "missing-rsp.json")), "missing response never launches child");
    Equal(false, ReadLog(missingRsp.LogPath!)[^1].GetProperty("childStarted").GetBoolean(),
        "missing response log says no child");

    var invalidResponseCases = new (string Name, string[] Arguments)[]
    {
        ("zero", Array.Empty<string>()),
        ("multiple", ["@first.rsp", "@second.rsp"]),
        ("bare", ["@"])
    };
    foreach ((string name, string[] arguments) in invalidResponseCases)
    {
        string invalidCapture = Path.Combine(root, $"invalid-{name}.json");
        var invalid = RunProbe(probe, fixture, cwd, logDirectory, invalidCapture, arguments, 0,
            responseDirectory: rspCopyDirectory);
        Equal(125, invalid.ExitCode, $"{name} response argument count fails closed");
        True(!File.Exists(invalidCapture), $"{name} response arguments never launch child");
        True(invalid.LogPath is not null, $"{name} response arguments create a JSONL log");
        var invalidLog = ReadLog(invalid.LogPath!);
        Equal("ProbeFailure", invalidLog[^1].GetProperty("status").GetString(),
            $"{name} response arguments have ProbeFailure result");
        Equal(false, invalidLog[^1].GetProperty("childStarted").GetBoolean(),
            $"{name} response argument failure says no child");
    }

    var nonzeroCapture = Path.Combine(root, "nonzero.json");
    var nonzero = RunProbe(probe, fixture, cwd, logDirectory, nonzeroCapture, new[] { "nonzero" }, 37);
    Equal(37, nonzero.ExitCode, "exact child nonzero exit");

    var mismatchCapture = Path.Combine(root, "path-mismatch.json");
    var pathMismatch = RunProbe(probe, fixture, cwd, logDirectory, mismatchCapture, Array.Empty<string>(),
        0, expectedPath: fixture + ".different");
    Equal(126, pathMismatch.ExitCode, "path mismatch code");
    True(!File.Exists(mismatchCapture), "path mismatch did not launch target");
    Equal("PinnedExecutableMismatch", ReadLog(pathMismatch.LogPath!)[1].GetProperty("status").GetString(), "path mismatch status");

    var hashMismatchCapture = Path.Combine(root, "hash-mismatch.json");
    var hashMismatch = RunProbe(probe, fixture, cwd, logDirectory, hashMismatchCapture, Array.Empty<string>(),
        0, expectedSha: new string('0', 64));
    Equal(126, hashMismatch.ExitCode, "hash mismatch code");
    True(!File.Exists(hashMismatchCapture), "hash mismatch did not launch target");

    var logFailureCapture = Path.Combine(root, "log-failure.json");
    var blocker = Path.Combine(root, "not-a-directory");
    File.WriteAllText(blocker, "block");
    var logFailure = RunProbe(probe, fixture, cwd, blocker, logFailureCapture, Array.Empty<string>(), 0);
    Equal(125, logFailure.ExitCode, "log failure code");
    True(!File.Exists(logFailureCapture), "log failure did not launch target");

    Console.WriteLine("PASS: cwd/argv/stdout/stderr, generated-output capture, same-run target-input inventory and exact byte snapshot, run-binding refusal, traversal/mutation/budget refusal, nonzero exit, path/hash pin rejection, log failure no-launch, invalid response-count journaling");
    return 0;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { /* temp fixture cleanup is best effort */ }
}

static (int ExitCode, string Stdout, string Stderr, string? LogPath) RunProbe(
    string probe, string fixture, string cwd, string logDirectory, string capture, string[] args,
    int fixtureExit, string? expectedPath = null, string? expectedSha = null, string? stdinText = null,
    string? responseDirectory = null, string? generatedOutputCaptureDirectory = null,
    string? generatedOutputFile = null, string? generatedOutputText = null,
    string? targetInputManifest = null, string? targetInputCaptureDirectory = null,
    string? targetRunId = null, string? targetNodeKey = null)
{
    var psi = new ProcessStartInfo { FileName = probe, WorkingDirectory = cwd, UseShellExecute = false,
        RedirectStandardInput = stdinText is not null, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in args) psi.ArgumentList.Add(arg);
    psi.Environment["CW_CSC_PROBE_TARGET_PATH"] = fixture;
    psi.Environment["CW_CSC_PROBE_EXPECTED_PATH"] = expectedPath ?? fixture;
    psi.Environment["CW_CSC_PROBE_EXPECTED_SHA256"] = expectedSha ??
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture))).ToLowerInvariant();
    psi.Environment["CW_CSC_PROBE_LOG_DIRECTORY"] = logDirectory;
    if (responseDirectory is not null)
        psi.Environment["CW_CSC_PROBE_RSP_DIRECTORY"] = responseDirectory;
    if (generatedOutputCaptureDirectory is not null)
        psi.Environment["CW_CSC_PROBE_GENERATED_OUTPUT_CAPTURE_DIRECTORY"] = generatedOutputCaptureDirectory;
    if (targetInputManifest is not null)
    {
        psi.Environment["CW_CSC_PROBE_TARGET_INPUTS_MANIFEST"] = targetInputManifest;
        psi.Environment["CW_CSC_PROBE_TARGET_INPUTS_CAPTURE_DIRECTORY"] = targetInputCaptureDirectory!;
        psi.Environment["CW_CSC_PROBE_RUN_ID"] = targetRunId!;
        psi.Environment["CW_CSC_PROBE_NODE_KEY"] = targetNodeKey!;
    }
    if (generatedOutputFile is not null)
        psi.Environment["CW_CSC_FIXTURE_GENERATED_OUTPUT_FILE"] = generatedOutputFile;
    if (generatedOutputText is not null)
        psi.Environment["CW_CSC_FIXTURE_GENERATED_OUTPUT_TEXT"] = generatedOutputText;
    psi.Environment["CW_CSC_FIXTURE_CAPTURE"] = capture;
    psi.Environment["CW_CSC_FIXTURE_EXIT_CODE"] = fixtureExit.ToString();
    psi.Environment["CW_CSC_FIXTURE_READ_STDIN"] = stdinText is null ? "0" : "1";
    using var process = Process.Start(psi) ?? throw new InvalidOperationException("Probe start failed");
    if (stdinText is not null) { process.StandardInput.WriteLine(stdinText); process.StandardInput.Close(); }
    var stdout = process.StandardOutput.ReadToEnd();
    var stderr = process.StandardError.ReadToEnd();
    process.WaitForExit();
    var log = Directory.Exists(logDirectory)
        ? Directory.GetFiles(logDirectory, $"csc-launch-{process.Id}.jsonl").SingleOrDefault()
        : null;
    return (process.ExitCode, stdout, stderr, log);
}

static void WriteTargetManifest(string path, string runId, string nodeKey, string project, string assets, string analyzer)
{
    static string Clean(string value) => Path.GetFullPath(value).Replace('|', '_');
    string body = string.Join('\n', new[]
    {
        $"META|circuitweave.csharp-hls-csc-target-input-capture-input/v1|{runId}|{nodeKey}|{Clean(project)}|{Clean(assets)}|net11.0|Release|11.0.101|hardwarebridge.csc-launch-probe/v1",
        "TARGET|ResolveLockFileAnalyzers|Start",
        $"ITEM|ResolveLockFileAnalyzers|Analyzer|{analyzer}|{Clean(analyzer)}",
        $"ITEM|ResolveLockFileAnalyzers|AnalyzerDependency|support|{Clean(analyzer)}",
        "TARGET|ResolveLockFileAnalyzers|End|Success|0|true",
        "TARGET|ResolveTargetingPackAssets|Start",
        $"ITEM|ResolveTargetingPackAssets|Analyzer|{analyzer}|{Clean(analyzer)}",
        "TARGET|ResolveTargetingPackAssets|End|Success|0|true",
        ""
    });
    File.WriteAllText(path, body, new System.Text.UTF8Encoding(false));
}

static void WriteTargetManifestV2(string path, string runId, string nodeKey, string project, string assets,
    string finalAnalyzer, string analyzerDependency)
{
    static string Clean(string value) => Path.GetFullPath(value).Replace('|', '_');
    string body = string.Join('\n', new[]
    {
        $"META|circuitweave.csharp-hls-csc-target-input-capture-input/v2|{runId}|{nodeKey}|{Clean(project)}|{Clean(assets)}|net11.0|Release|11.0.101|hardwarebridge.csc-launch-probe/v1",
        "TARGET|ResolveLockFileAnalyzers|Start",
        $"ITEM|ResolveLockFileAnalyzers|Analyzer|{finalAnalyzer}|{Clean(finalAnalyzer)}",
        "TARGET|ResolveLockFileAnalyzers|End|Success|0|true",
        "TARGET|ResolveTargetingPackAssets|Start",
        $"ITEM|ResolveTargetingPackAssets|AnalyzerDependency|support|{Clean(analyzerDependency)}",
        "TARGET|ResolveTargetingPackAssets|End|Success|0|true",
        "TARGET|BeforeCoreCompile|Start",
        $"ITEM|BeforeCoreCompile|Analyzer|{finalAnalyzer}|{Clean(finalAnalyzer)}|fixture.package|1.2.3",
        $"ITEM|BeforeCoreCompile|AnalyzerDependency|support|{Clean(analyzerDependency)}|support.package|4.5.6",
        "TARGET|BeforeCoreCompile|End|Success|0|true",
        ""
    });
    File.WriteAllText(path, body, new System.Text.UTF8Encoding(false));
}

static JsonElement[] ReadLog(string path) => File.ReadAllLines(path)
    .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
static string Required(string key) => Environment.GetEnvironmentVariable(key)
    ?? throw new InvalidOperationException($"{key} is required");
static void True(bool value, string label) { if (!value) throw new Exception("FAIL: " + label); }
static void Equal<T>(T expected, T actual, string label)
{ if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"FAIL: {label}: expected <{expected}>, got <{actual}>"); }
static void SequenceEqual(string[] expected, string[] actual, string label)
{ if (!expected.SequenceEqual(actual, StringComparer.Ordinal)) throw new Exception($"FAIL: {label}: vectors differ"); }
static void Throws<T>(Action action, string label) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception("FAIL: " + label + ": expected " + typeof(T).Name);
}
