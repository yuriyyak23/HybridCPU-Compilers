using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

if (args is ["child-read", var childPath])
{
    using var childStream = new FileStream(childPath, FileMode.Open,
        FileAccess.Read, FileShare.ReadWrite);
    byte[] childBytes = ReadAll(childStream);
    Console.WriteLine(SerializeSnapshot(Snapshot(childPath, childBytes)));
    return 0;
}

if (args is ["child-watch", var watchPath])
{
    Console.WriteLine(SerializeSnapshot(Snapshot(watchPath, ReadPath(watchPath))));
    Console.Out.Flush();
    if (Console.ReadLine() != "read-again")
        return 2;
    Console.WriteLine(SerializeSnapshot(Snapshot(watchPath, ReadPath(watchPath))));
    Console.Out.Flush();
    return 0;
}

if (!OperatingSystem.IsWindows())
{
    Console.WriteLine("R37=SKIP; reason=Windows-only FileShare and junction probe; disposition=DiagnosticOnly/NotAdmitted");
    return 0;
}

string root = Path.Combine(Path.GetTempPath(), "cw-r37-adr28-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var checks = new List<object>();
string? junctionSkip = null;
bool simulateRetargetRefusal = args.Contains("--simulate-junction-retarget-failure",
    StringComparer.Ordinal);
try
{
    string mutationPath = Path.Combine(root, "analyzerconfig-probe.editorconfig");
    byte[] original = "root = original\n"u8.ToArray();
    byte[] mutated = "root = mutated!\n"u8.ToArray();
    File.WriteAllBytes(mutationPath, original);
    string originalSha = Sha256(original);
    string mutatedSha = Sha256(mutated);

    // A write handle opened first must prevent the later strict read/share lock.
    bool strictLockRefused = false;
    using (var preexistingWriter = new FileStream(mutationPath, FileMode.Open,
               FileAccess.ReadWrite, FileShare.ReadWrite))
    {
        try
        {
            using var refusedLock = new FileStream(mutationPath, FileMode.Open,
                FileAccess.Read, FileShare.Read);
        }
        catch (IOException) { strictLockRefused = true; }
    }
    Require(strictLockRefused,
        "Pre-existing writer sharing ReadWrite did not block a later strict FileShare.Read lock.");
    checks.Add(new
    {
        id = "preexisting-writer-blocks-strict-lock",
        result = "PASS",
        expected = "IOException",
        observed = "IOException"
    });

    // A permissive reader can coexist with the earlier writer. The writer changes and
    // restores bytes while a child repeatedly opens the same exact path.
    string beforeSha = Sha256(File.ReadAllBytes(mutationPath));
    string afterSha;
    ChildSnapshot childDuring;
    ChildSnapshot childAfter;
    using (var writer = new FileStream(mutationPath, FileMode.Open,
               FileAccess.ReadWrite, FileShare.ReadWrite))
    using (var reader = new FileStream(mutationPath, FileMode.Open,
               FileAccess.Read, FileShare.ReadWrite))
    {
        writer.Position = 0;
        writer.Write(mutated);
        writer.SetLength(mutated.Length);
        writer.Flush(flushToDisk: true);
        childDuring = ChildRead(mutationPath, mutated.Length);
        writer.Position = 0;
        writer.Write(original);
        writer.SetLength(original.Length);
        writer.Flush(flushToDisk: true);
        childAfter = ChildRead(mutationPath, original.Length);
        afterSha = childAfter.Sha256;
    }
    Require(beforeSha == originalSha && afterSha == originalSha &&
            childDuring.Sha256 == mutatedSha && childAfter.Sha256 == originalSha,
        "Permissive pre-existing writer mismatch: before=" + beforeSha +
        "; after=" + afterSha + "; childDuring=" + childDuring.Sha256 + "; childAfter=" + childAfter.Sha256 +
        "; expectedOriginal=" + originalSha + "; expectedMutated=" + mutatedSha + ".");
    Require(childDuring.Path == Path.GetFullPath(mutationPath) &&
            childAfter.Path == Path.GetFullPath(mutationPath),
        "Child mutation probe did not open the exact normalized operand path.");
    checks.Add(new
    {
        id = "permissive-writer-mutation-and-revert",
        result = "PASS",
        beforeSha256 = beforeSha,
        afterSha256 = afterSha,
        childDuringPath = childDuring.Path,
        childDuringLength = childDuring.Length,
        childDuringSha256 = childDuring.Sha256,
        childAfterPath = childAfter.Path,
        childAfterLength = childAfter.Length,
        childAfterSha256 = childAfter.Sha256,
        beforeEqualsAfter = beforeSha == afterSha,
        intermediateMutationDetected = childDuring.Sha256 != beforeSha && childAfter.Sha256 == beforeSha
    });

    // The strict lock blocks new writer opens. This does not resolve other process,
    // mapping, ACL, reparse, or Csc path-resolution behavior.
    bool laterWriterRefused = false;
    using (var strictReader = new FileStream(mutationPath, FileMode.Open,
               FileAccess.Read, FileShare.Read))
    {
        try
        {
            using var laterWriter = new FileStream(mutationPath, FileMode.Open,
                FileAccess.Write, FileShare.ReadWrite);
        }
        catch (IOException) { laterWriterRefused = true; }
        Require(Sha256(ReadAll(strictReader)) == originalSha,
            "Strict read handle bytes changed during the blocked writer attempt.");
    }
    Require(laterWriterRefused, "A writer opened after the strict FileShare.Read lock was not refused.");
    checks.Add(new
    {
        id = "strict-lock-blocks-later-writer",
        result = "PASS",
        expected = "IOException",
        observed = "IOException"
    });

    string targetA = Path.Combine(root, "target-A");
    string targetB = Path.Combine(root, "target-B");
    string visible = Path.Combine(root, "visible");
    Directory.CreateDirectory(targetA);
    Directory.CreateDirectory(targetB);
    byte[] bytesA = "source = A\n"u8.ToArray();
    byte[] bytesB = "source = B\n"u8.ToArray();
    File.WriteAllBytes(Path.Combine(targetA, "input.editorconfig"), bytesA);
    File.WriteAllBytes(Path.Combine(targetB, "input.editorconfig"), bytesB);
    string exactOperandPath = Path.Combine(visible, "input.editorconfig");
    if (TryCreateJunction(visible, targetA, out string junctionReason))
    {
        using var heldA = new FileStream(exactOperandPath, FileMode.Open,
            FileAccess.Read, FileShare.Read);
        string heldInitial = Sha256(ReadAll(heldA));
        Process? watcher = null;
        bool watcherFinished = false;
        Task<string> watcherErrorTask = Task.FromResult(string.Empty);
        try
        {
            watcher = StartChildWatcher(exactOperandPath);
            watcherErrorTask = watcher.StandardError.ReadToEndAsync();
            Task<string?> firstJsonTask = watcher.StandardOutput.ReadLineAsync();
            ChildSnapshot childInitial = ParseChildSnapshot(
                firstJsonTask.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult(),
                exactOperandPath, bytesA.Length);
            Directory.Delete(visible);
            bool retargetCreated;
            if (simulateRetargetRefusal)
            {
                retargetCreated = false;
                junctionReason = "simulated retarget refusal for cancellation-path verification";
            }
            else retargetCreated = TryCreateJunction(visible, targetB, out junctionReason);
            if (!retargetCreated)
            {
                int cancelExitCode = StopWatcher(watcher, watcherErrorTask, "cancel");
                watcherFinished = true;
                Require(cancelExitCode == 2,
                    "Watcher cancellation after junction retarget refusal exited " + cancelExitCode + ", expected 2.");
                junctionSkip = "retarget-create-failed; childCancelExitCode=2: " + junctionReason;
                checks.Add(new
                {
                    id = "child-path-reresolution-after-junction-retarget",
                    result = "SKIP",
                    reason = junctionSkip,
                    childCancelExitCode = cancelExitCode
                });
            }
            else
            {
                string heldAfterRetarget = Sha256(ReadAll(heldA));
                watcher.StandardInput.WriteLine("read-again");
                watcher.StandardInput.Flush();
                Task<string?> secondJsonTask = watcher.StandardOutput.ReadLineAsync();
                ChildSnapshot childAfterRetarget = ParseChildSnapshot(
                    secondJsonTask.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult(),
                    exactOperandPath, bytesB.Length);
                int childExitCode = StopWatcher(watcher, watcherErrorTask, cancelSignal: null);
                watcherFinished = true;
                Require(childExitCode == 0,
                    "Path watcher child exited " + childExitCode + ", expected 0. stderr=" + watcherErrorTask.Result);
                Require(heldInitial == Sha256(bytesA) && childInitial.Sha256 == Sha256(bytesA) &&
                        heldAfterRetarget == Sha256(bytesA) && childAfterRetarget.Sha256 == Sha256(bytesB) &&
                        childInitial.Path == childAfterRetarget.Path,
                    "Exact child pathname did not resolve target B while retained handle remained on target A.");
                checks.Add(new
                {
                    id = "child-path-reresolution-after-junction-retarget",
                    result = "PASS",
                    exactPath = exactOperandPath,
                    heldHandleBeforeAndAfterSha256 = heldAfterRetarget,
                    childProcessStayedAliveDuringRetarget = true,
                    childBeforeRetargetPath = childInitial.Path,
                    childBeforeRetargetLength = childInitial.Length,
                    childBeforeRetargetSha256 = childInitial.Sha256,
                    childAfterRetargetPath = childAfterRetarget.Path,
                    childAfterRetargetLength = childAfterRetarget.Length,
                    childAfterRetargetSha256 = childAfterRetarget.Sha256,
                    samePathResolvedToDifferentBytes = childInitial.Sha256 != childAfterRetarget.Sha256,
                    childExitCode
                });
            }
        }
        finally
        {
            if (watcher is not null)
            {
                if (!watcherFinished)
                    _ = StopWatcher(watcher, watcherErrorTask, "cancel");
                watcher.Dispose();
            }
        }
    }
    else junctionSkip = junctionReason;

    if (junctionSkip is not null && !checks.OfType<object>().Any(item =>
            JsonSerializer.Serialize(item).Contains("\"id\":\"child-path-reresolution-after-junction-retarget\"", StringComparison.Ordinal)))
        checks.Add(new
        {
            id = "child-path-reresolution-after-junction-retarget",
            result = "SKIP",
            reason = junctionSkip
        });

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        schema = "circuitweave.adr28-disposable-path-stability-probe/r1",
        disposition = "DiagnosticOnly/NotAdmitted",
        scenario = simulateRetargetRefusal ? "simulated-retarget-refusal" : "normal",
        host = Environment.OSVersion.VersionString,
        sdk = "11.0.101",
        checks,
        claims = new
        {
            productionWriterHost = "NotRun",
            actualCscLaunch = "NotRun",
            actualCscConsumption = "NotEstablished",
            ownerApproval = "Pending"
        }
    }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
catch (Exception exception)
{
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        schema = "circuitweave.adr28-disposable-path-stability-probe/r1",
        disposition = "DiagnosticOnly/NotAdmitted",
        result = "FAIL",
        exception = exception.GetType().FullName,
        message = exception.Message,
        stackTrace = exception.StackTrace
    }, new JsonSerializerOptions { WriteIndented = true }));
    return 1;
}
finally
{
    try { Directory.Delete(root, recursive: true); }
    catch { /* Unique temporary probe root only. */ }
}

static string Sha256(ReadOnlySpan<byte> bytes) =>
    Convert.ToHexStringLower(SHA256.HashData(bytes));

static byte[] ReadAll(FileStream stream)
{
    stream.Position = 0;
    byte[] bytes = new byte[stream.Length];
    stream.ReadExactly(bytes);
    return bytes;
}

static byte[] ReadPath(string path)
{
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    return ReadAll(stream);
}

static ChildSnapshot Snapshot(string path, byte[] bytes) =>
    new(Path.GetFullPath(path), bytes.Length, Sha256(bytes), "ReadWrite");

static string SerializeSnapshot(ChildSnapshot snapshot) => JsonSerializer.Serialize(new
{
    path = snapshot.Path,
    length = snapshot.Length,
    sha256 = snapshot.Sha256,
    openShare = snapshot.OpenShare
});

static ChildSnapshot ParseChildSnapshot(string? line, string exactPath, int expectedLength)
{
    if (string.IsNullOrWhiteSpace(line))
        throw new InvalidDataException("Child probe returned an empty snapshot line.");
    using JsonDocument document = JsonDocument.Parse(line);
    JsonElement json = document.RootElement;
    var snapshot = new ChildSnapshot(json.GetProperty("path").GetString()!,
        json.GetProperty("length").GetInt32(), json.GetProperty("sha256").GetString()!,
        json.GetProperty("openShare").GetString()!);
    if (snapshot.Path != Path.GetFullPath(exactPath) || snapshot.Length != expectedLength ||
        snapshot.OpenShare != "ReadWrite")
        throw new InvalidDataException("Child probe path, length, or share mode differs from the exact expected values.");
    return snapshot;
}

static ChildSnapshot ChildRead(string path, int expectedLength)
{
    string assembly = Assembly.GetExecutingAssembly().Location;
    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
    start.ArgumentList.Add(assembly);
    start.ArgumentList.Add("child-read");
    start.ArgumentList.Add(path);
    using Process process = Process.Start(start) ??
        throw new InvalidOperationException("Could not start child probe process.");
    Task<string> stdout = process.StandardOutput.ReadToEndAsync();
    Task<string> stderr = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(20_000))
    {
        process.Kill(entireProcessTree: true);
        throw new TimeoutException("Child path-read probe exceeded 20 seconds.");
    }
    Task.WaitAll(stdout, stderr);
    if (process.ExitCode != 0)
        throw new InvalidOperationException("Child path-read exited " + process.ExitCode +
            ": " + stderr.Result);
    return ParseChildSnapshot(stdout.Result, path, expectedLength);
}

static Process StartChildWatcher(string path)
{
    string assembly = Assembly.GetExecutingAssembly().Location;
    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
    start.ArgumentList.Add(assembly);
    start.ArgumentList.Add("child-watch");
    start.ArgumentList.Add(path);
    return Process.Start(start) ??
        throw new InvalidOperationException("Could not start child path watcher.");
}

static int StopWatcher(Process watcher, Task<string> standardError, string? cancelSignal)
{
    if (!watcher.HasExited && cancelSignal is not null)
    {
        try
        {
            watcher.StandardInput.WriteLine(cancelSignal);
            watcher.StandardInput.Flush();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException) { }
    }

    try { watcher.StandardInput.Close(); }
    catch (Exception exception) when (exception is IOException or InvalidOperationException) { }

    if (!watcher.HasExited && !watcher.WaitForExit(20_000))
    {
        try { watcher.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        if (!watcher.WaitForExit(20_000))
            throw new TimeoutException("Child path watcher did not exit after cancellation and kill.");
    }

    _ = standardError.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    return watcher.ExitCode;
}

static bool TryCreateJunction(string junction, string target, out string reason)
{
    string commandProcessor = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
    var start = new ProcessStartInfo(commandProcessor)
    {
        Arguments = "/c mklink /J \"" + junction + "\" \"" + target + "\"",
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
    using Process process = Process.Start(start) ??
        throw new InvalidOperationException("Could not start junction probe command.");
    string stdout = process.StandardOutput.ReadToEnd();
    string stderr = process.StandardError.ReadToEnd();
    if (!process.WaitForExit(20_000))
    {
        process.Kill(entireProcessTree: true);
        reason = "junction-command-timeout";
        return false;
    }
    bool valid = process.ExitCode == 0 && Directory.Exists(junction) &&
        (File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0;
    reason = valid ? "created" : "mklink-exit=" + process.ExitCode +
        "; stdout=" + stdout.Trim() + "; stderr=" + stderr.Trim();
    return valid;
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}

internal sealed record ChildSnapshot(string Path, int Length, string Sha256, string OpenShare);
