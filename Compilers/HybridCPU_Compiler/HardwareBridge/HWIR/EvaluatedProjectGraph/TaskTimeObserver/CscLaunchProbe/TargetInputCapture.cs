using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareBridge.CscLaunchProbe;

/// <summary>Captures same-invocation target-resolved compiler inputs as diagnostic evidence.</summary>
internal sealed class TargetInputCapture : IDisposable
{
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private const int MaximumManifestBytes = 2 * 1024 * 1024;
    private const int MaximumRows = 512;
    private const int MaximumArguments = 8194;
    private const long MaximumFileBytes = 64L * 1024 * 1024;
    private const long MaximumBundleBytes = 256L * 1024 * 1024;
    private readonly string _stagingDirectory;
    private readonly string _finalDirectory;
    private readonly string _receiptPath;
    private readonly string _runId;
    private readonly string _nodeKey;
    private readonly string _projectPath;
    private readonly string _assetsPath;
    private readonly string _targetFramework;
    private readonly string _configuration;
    private readonly string _sdkVersion;
    private readonly string _producerPath;
    private readonly string _producerSha256;
    private readonly long _producerByteLength;
    private readonly TargetRow[] _targets;
    private readonly Artifact _project;
    private readonly Artifact _assets;
    private readonly Artifact _producer;
    private readonly Artifact[] _analyzerRoots;
    private readonly int _targetCompletionSequence;
    private readonly string _inputSchema;
    private bool _completed;
    private readonly List<FileStream> _publishedLeases = [];

    private TargetInputCapture(string stagingDirectory, string finalDirectory, string receiptPath,
        string runId, string nodeKey, string projectPath, string assetsPath, string targetFramework,
        string configuration, string sdkVersion, string producerPath, string producerSha256,
        long producerByteLength, TargetRow[] targets, Artifact project, Artifact assets,
        Artifact producer, Artifact[] analyzerRoots, int targetCompletionSequence, string inputSchema)
    {
        _stagingDirectory = stagingDirectory;
        _finalDirectory = finalDirectory;
        _receiptPath = receiptPath;
        _runId = runId;
        _nodeKey = nodeKey;
        _projectPath = projectPath;
        _assetsPath = assetsPath;
        _targetFramework = targetFramework;
        _configuration = configuration;
        _sdkVersion = sdkVersion;
        _producerPath = producerPath;
        _producerSha256 = producerSha256;
        _producerByteLength = producerByteLength;
        _targets = targets;
        _project = project;
        _assets = assets;
        _producer = producer;
        _analyzerRoots = analyzerRoots;
        _targetCompletionSequence = targetCompletionSequence;
        _inputSchema = inputSchema;
    }

    public string ReceiptPath => _receiptPath;

    /// <summary>Reads the target journal, hashes/copies all target rows and Csc analyzer roots before launch.</summary>
    public static TargetInputCapture Prepare(string manifestPath, string captureDirectory,
        string expectedRunId, string expectedNodeKey,
        string producerPath, string producerSha256, string responsePath, string responseSha256,
        string cwd, int probePid, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(expectedRunId) || expectedRunId.Length > 128 ||
            string.IsNullOrWhiteSpace(expectedNodeKey) || expectedNodeKey.Length > 256)
            throw new InvalidDataException("Expected run ID or node key is missing or outside its bound.");
        string expectedProducerSha = NormalizeSha(producerSha256, "probe executable SHA-256");
        string expectedResponseSha = NormalizeSha(responseSha256, "response SHA-256");
        manifestPath = Path.GetFullPath(manifestPath);
        captureDirectory = Path.GetFullPath(captureDirectory);
        if (!Directory.Exists(captureDirectory))
            throw new DirectoryNotFoundException("Target-input capture output directory must already exist.");
        byte[] manifest = ReadBounded(manifestPath, MaximumManifestBytes, "target-input manifest");
        if (manifest.Length < 1)
            throw new InvalidDataException("Target-input manifest is empty.");
        string text;
        try { text = new UTF8Encoding(false, true).GetString(manifest); }
        catch (DecoderFallbackException) { throw new InvalidDataException("Target-input manifest is not valid UTF-8."); }
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r')).ToArray();
        if (lines.Length is < 7 or > MaximumRows + 16)
            throw new InvalidDataException("Target-input manifest row count is outside its bound.");
        string[] header = Fields(lines[0], 10, "header");
        if (header[0] != "META" || header[1] is not (
                "circuitweave.csharp-hls-csc-target-input-capture-input/v1" or
                "circuitweave.csharp-hls-csc-target-input-capture-input/v2"))
            throw new InvalidDataException("Target-input manifest schema is unsupported.");
        bool finalItemsObserved = header[1].EndsWith("/v2", StringComparison.Ordinal);
        string runId = Bounded(header[2], 128, "run ID");
        string nodeKey = Bounded(header[3], 1024, "node key");
        if (!StringComparer.Ordinal.Equals(runId, expectedRunId) || !StringComparer.Ordinal.Equals(nodeKey, expectedNodeKey))
            throw new InvalidDataException("Target-input manifest run ID or node key differs from the caller-owned values.");
        string projectPath = CanonicalInputPath(header[4], "project path");
        string assetsPath = CanonicalInputPath(header[5], "project.assets.json path");
        string targetFramework = Bounded(header[6], 64, "target framework");
        string configuration = Bounded(header[7], 32, "configuration");
        string sdkVersion = Bounded(header[8], 32, "SDK version");
        if (header[9] != "hardwarebridge.csc-launch-probe/v1")
            throw new InvalidDataException("Target-input producer identity does not match this HardwareBridge probe profile.");

        Dictionary<string, (int? Start, int? End, bool Success, List<ItemRow> Items)> targetEvents = new Dictionary<string, (int? Start, int? End, bool Success, List<ItemRow> Items)>(StringComparer.Ordinal)
        {
            ["ResolveTargetingPackAssets"] = (null, null, false, []),
            ["ResolveLockFileAnalyzers"] = (null, null, false, [])
        };
        if (finalItemsObserved)
            targetEvents["BeforeCoreCompile"] = (null, null, false, []);
        int rows = 0;
        int eventSequence = 0;
        foreach (string line in lines.Skip(1))
        {
            string[] fields = line.Split('|');
            if (fields.Length < 3 || fields.Any(value => value.Contains('\t') || value.Contains('\r') || value.Contains('\n')))
                throw new InvalidDataException("Target-input journal row is malformed or contains an unescaped delimiter.");
            if (fields[0] == "TARGET" && fields.Length is 3 or 6)
            {
                if (!targetEvents.TryGetValue(fields[1], out (int? Start, int? End, bool Success, List<ItemRow> Items) state))
                    throw new InvalidDataException("Target-input journal names an unsupported target.");
                int sequence = checked(++eventSequence);
                if (fields[2] == "Start" && fields.Length == 3 && state.Start is null)
                    targetEvents[fields[1]] = (sequence, state.End, state.Success, state.Items);
                else if (fields[2] == "End" && fields.Length == 6 && state.Start is not null && state.End is null &&
                         fields[3] == "Success" && fields[4] == "0" && fields[5] == "true")
                    targetEvents[fields[1]] = (state.Start, sequence, true, state.Items);
                else
                    throw new InvalidDataException("Target-input journal has duplicate, unordered, or unsuccessful target boundaries.");
            }
            else if (fields[0] == "ITEM")
            {
                bool finalCompileItem = finalItemsObserved && fields.Length >= 2 && fields[1] == "BeforeCoreCompile";
                int expectedItemFieldCount = finalCompileItem ? 7 : 5;
                if (fields.Length != expectedItemFieldCount)
                    throw new InvalidDataException("Target-input item row has the wrong field count for its target boundary.");
                if (!targetEvents.TryGetValue(fields[1], out (int? Start, int? End, bool Success, List<ItemRow> Items) state) || state.Start is null || state.End is not null ||
                    fields[2] is not ("Analyzer" or "AnalyzerDependency"))
                    throw new InvalidDataException("Target item row is outside a successful target observation.");
                string identity = Bounded(fields[3], 4096, "item identity");
                string path = CanonicalInputPath(fields[4], "target item path");
                string? packageId = finalCompileItem ? OptionalBounded(fields[5], 256, "NuGet package ID") : null;
                string? packageVersion = finalCompileItem ? OptionalBounded(fields[6], 128, "NuGet package version") : null;
                state.Items.Add(new ItemRow(fields[2], identity, path, packageId, packageVersion));
                targetEvents[fields[1]] = state;
                if (++rows > MaximumRows)
                    throw new InvalidDataException("Target item row count exceeds the diagnostic bound.");
            }
            else
                throw new InvalidDataException("Target-input journal contains an unknown row type.");
        }
        KeyValuePair<string, (int? Start, int? End, bool Success, List<ItemRow> Items)>[] observed = targetEvents.OrderBy(pair => pair.Value.Start).ToArray();
        if (finalItemsObserved && observed[^1].Key != "BeforeCoreCompile")
            throw new InvalidDataException("BeforeCoreCompile must be the final task input boundary.");
        if (observed.Any(pair => pair.Value.Start is null || pair.Value.End is null || !pair.Value.Success ||
                                 pair.Value.Start >= pair.Value.End) ||
            observed.Zip(observed.Skip(1), (left, right) => left.Value.End!.Value < right.Value.Start!.Value)
                .Any(ordered => !ordered))
            throw new InvalidDataException("Both target observations must be complete, successful, ordered, and non-overlapping.");

        string fullResponsePath = Path.GetFullPath(responsePath);
        byte[] responseBytes = ReadBounded(fullResponsePath, 2 * 1024 * 1024, "Csc response snapshot");
        if (!Hash(responseBytes).Equals(expectedResponseSha, StringComparison.Ordinal))
            throw new InvalidDataException("Csc response bytes changed after the pinned response snapshot.");
        string[] analyzerPaths = ParseAnalyzerPaths(responseBytes, cwd);
        if ((!finalItemsObserved && analyzerPaths.Length == 0) || analyzerPaths.Length > MaximumRows)
            throw new InvalidDataException("Csc response analyzer root count is outside the diagnostic bound.");

        string id = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(captureDirectory, ".stage-target-inputs-" + probePid + "-" + id);
        string final = Path.Combine(captureDirectory, "csc-target-inputs-" + probePid + "-" + id);
        RejectReparsePath(captureDirectory);
        if (!GeneratedOutputCapture.CreateLeaf(stage, IntPtr.Zero))
            throw new IOException("Cannot exclusively reserve the target-input staging directory.");
        try
        {
            string inputDirectory = Path.Combine(stage, "inputs");
            Directory.CreateDirectory(inputDirectory);
            long totalBytes = 0;
            Artifact project = CaptureArtifact(projectPath, "inputs/project", inputDirectory, ref totalBytes, 32L * 1024 * 1024, token: cancellationToken);
            Artifact assets = CaptureArtifact(assetsPath, "inputs/project.assets.json", inputDirectory, ref totalBytes, 32L * 1024 * 1024, token: cancellationToken);
            Artifact producer = CaptureArtifact(Path.GetFullPath(producerPath), "inputs/csc-launch-probe.exe", inputDirectory, ref totalBytes, token: cancellationToken);
            if (producer.ByteLength != new FileInfo(producerPath).Length || producer.Sha256 != expectedProducerSha)
                throw new InvalidDataException("Probe executable differs from its pinned launch image.");

            List<TargetRow> targets = new List<TargetRow>();
            for (int targetIndex = 0; targetIndex < observed.Length; targetIndex++)
            {
                string name = observed[targetIndex].Key;
                (int? Start, int? End, bool Success, List<ItemRow> Items) state = observed[targetIndex].Value;
                List<ItemArtifact> itemArtifacts = new List<ItemArtifact>();
                for (int itemIndex = 0; itemIndex < state.Items.Count; itemIndex++)
                {
                    ItemRow item = state.Items[itemIndex];
                    string relative = $"inputs/target-{targetIndex:D2}-item-{itemIndex:D4}.bin";
                    Artifact captured = CaptureArtifact(item.FullPath, relative, inputDirectory, ref totalBytes, token: cancellationToken);
                    itemArtifacts.Add(new(item.ItemKind, item.ItemIdentity, item.FullPath, captured.CapturedPath,
                        captured.ByteLength, captured.Sha256, item.NuGetPackageId, item.NuGetPackageVersion));
                }
                targets.Add(new(name, state.Start!.Value, state.End!.Value, "Success", 0, true, itemArtifacts.ToArray()));
            }

            Artifact[] roots = new Artifact[analyzerPaths.Length];
            for (int rootIndex = 0; rootIndex < analyzerPaths.Length; rootIndex++)
            {
                string relative = $"inputs/csc-analyzer-root-{rootIndex:D4}.bin";
                Artifact captured = CaptureArtifact(analyzerPaths[rootIndex], relative, inputDirectory, ref totalBytes, token: cancellationToken);
                roots[rootIndex] = captured with { FullPath = analyzerPaths[rootIndex] };
            }
            return new TargetInputCapture(stage, final, Path.Combine(stage, "csc-target-input-capture.receipt.json"),
                runId, nodeKey, projectPath, assetsPath, targetFramework, configuration, sdkVersion,
                Path.GetFullPath(producerPath), expectedProducerSha, producer.ByteLength, targets.ToArray(), project,
                assets, producer, roots, observed.Max(pair => pair.Value.End!.Value), header[1]);
        }
        catch
        {
            DiscardStage(stage);
            throw;
        }
    }

    /// <summary>Writes and atomically publishes the receipt after the actual Csc child has exited.</summary>
    public string Complete(int childPid, int childExitCode, string responseSha256,
        CancellationToken token = default)
    {
        if (_completed) throw new InvalidOperationException("Target-input capture is already finalized.");
        string responseSha = NormalizeSha(responseSha256, "response SHA-256");
        object? analyzerRootCrosswalk = _inputSchema.EndsWith("/v2", StringComparison.Ordinal)
            ? BuildAnalyzerRootCrosswalk() : null;
        var receipt = new
        {
            schema = _inputSchema.EndsWith("/v2", StringComparison.Ordinal)
                ? "circuitweave.csharp-hls-csc-target-input-capture/v2"
                : "circuitweave.csharp-hls-csc-target-input-capture/v1",
            qualification = "DiagnosticOnly",
            admission = "NotAdmitted",
            captureBoundary = "same-build-invocation",
            runId = _runId,
            nodeKey = _nodeKey,
            project = new { path = _projectPath, capturedPath = _project.CapturedPath, byteLength = _project.ByteLength, sha256 = _project.Sha256 },
            projectAssets = new { path = _assetsPath, capturedPath = _assets.CapturedPath, byteLength = _assets.ByteLength, sha256 = _assets.Sha256 },
            targetFramework = _targetFramework,
            configuration = _configuration,
            sdkVersion = _sdkVersion,
            producerIdentity = new { id = "hardwarebridge.csc-launch-probe/v1", path = _producerPath,
                capturedPath = _producer.CapturedPath, byteLength = _producerByteLength, sha256 = _producerSha256 },
            targets = _targets,
            analyzerRootCrosswalk,
            cscInvocation = new { nodeKey = _nodeKey, startSequence = _targetCompletionSequence + 1, pid = childPid,
                childExitCode, responseSha256 = responseSha,
                analyzerRootCount = _analyzerRoots.Length, analyzerRoots = _analyzerRoots }
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
        if (bytes.Length > MaximumManifestBytes)
            throw new InvalidDataException("Target-input receipt exceeds the 2 MiB limit.");
        using (FileStream stream = new FileStream(_receiptPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                   bufferSize: 65536, FileOptions.WriteThrough))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        token.ThrowIfCancellationRequested();
        RejectReparsePath(_stagingDirectory);
        Directory.Move(_stagingDirectory, _finalDirectory);
        _completed = true;
        // The compiler ran between staging and this rename. Authenticate the
        // published copies against the original pins before reporting Captured.
        // Never delete a published directory on failed readback.
        IEnumerable<Artifact> items = _targets.SelectMany(target => target.Items)
            .Select(item => new Artifact(item.FullPath, item.CapturedPath, item.ByteLength, item.Sha256));
        string leaf = Path.GetFileName(_receiptPath);
        string receiptDigest = Hash(bytes);
        foreach (Artifact? pin in new[] { _project, _assets, _producer }.Concat(items).Concat(_analyzerRoots)
                     .Append(new Artifact(_receiptPath, leaf, bytes.Length, receiptDigest)))
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(_finalDirectory, pin.CapturedPath);
            RejectReparsePath(path);
            FileStream file = GeneratedOutputCapture.OpenPinnedRead(path);
            _publishedLeases.Add(file);
            if (file.Length != pin.ByteLength ||
                Convert.ToHexStringLower(SHA256.HashDataAsync(file, token).GetAwaiter().GetResult()) != pin.Sha256)
                throw new InvalidDataException($"Published target input changed: {pin.CapturedPath}.");
        }
        ReceiptSha256 = receiptDigest;
        return Path.Combine(_finalDirectory, leaf);
    }

    internal string? ReceiptSha256 { get; private set; }

    internal void ValidateAnalyzerLeases(IEnumerable<(string Path, long Length, string Sha)> leases)
    {
        if (!_inputSchema.EndsWith("/v2", StringComparison.Ordinal)) return;
        ILookup<string, ItemArtifact> final = FinalAnalyzers;
        int index = 0;
        foreach ((string? path, long length, string? sha) in leases)
        {
            if (index >= _analyzerRoots.Length)
                throw new InvalidDataException("Unexpected analyzer outside the captured response.");
            Artifact root = _analyzerRoots[index++];
            IEnumerable<ItemArtifact> items = final[path];
            if (!PathComparer.Equals(Path.GetFullPath(root.FullPath), path) ||
                root.ByteLength != length || root.Sha256 != sha ||
                !items.Any() || items.Any(item => item.ByteLength != length || item.Sha256 != sha))
                throw new InvalidDataException($"Analyzer changed between final target, response and lease at index {index - 1}.");
        }
        if (index != _analyzerRoots.Length || index != final.Sum(group => group.Count()) ||
            _analyzerRoots.GroupBy(root => Path.GetFullPath(root.FullPath), PathComparer)
                .Any(group => group.Count() != final[group.Key].Count()))
            throw new InvalidDataException("Incomplete final analyzer lease set.");
    }

    private static void DiscardStage(string stage)
    {
        try
        {
            RejectReparsePath(stage);
            Directory.Delete(stage, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        // The host disposes us only after flushing the final log record.
        foreach (FileStream lease in _publishedLeases) lease.Dispose();
        _publishedLeases.Clear();
        if (_completed) return;
        _completed = true;
        DiscardStage(_stagingDirectory);
    }

    internal IEnumerable<(string Path, long Bytes, string Sha256)> AnalyzerDependencies =>
        _targets.Where(target => target.Name == "BeforeCoreCompile")
            .SelectMany(target => target.Items).Where(item => item.ItemKind == "AnalyzerDependency")
            .Select(item => (item.FullPath, item.ByteLength, item.Sha256));

    internal void HoldProjectInputs(List<FileStream> leases, CancellationToken token)
    {
        var direct = new[] { _project, _assets, _producer }.Select(a => (Path: a.FullPath, Bytes: a.ByteLength, a.Sha256));
        foreach (var pin in direct.Concat(AnalyzerDependencies))
        {
            token.ThrowIfCancellationRequested();
            RejectReparsePath(pin.Path);
            FileStream input = GeneratedOutputCapture.OpenPinnedRead(pin.Path);
            leases.Add(input);
            if (input.Length != pin.Bytes ||
                Convert.ToHexStringLower(SHA256.HashDataAsync(input, token).GetAwaiter().GetResult()) != pin.Sha256)
                throw new InvalidDataException("Project, assets, producer or analyzer dependency changed before compiler launch.");
        }
    }

    private static Artifact CaptureArtifact(string path, string relative, string inputDirectory, ref long totalBytes,
        long maximumFileBytes = MaximumFileBytes, CancellationToken token = default)
    {
        RejectReparsePath(path);
        string canonical = Path.GetFullPath(path);
        using FileStream source = GeneratedOutputCapture.OpenPinnedRead(canonical);
        long expectedLength = source.Length;
        if (expectedLength < 1 || expectedLength > maximumFileBytes)
            throw new InvalidDataException("Target input length is outside its per-file bound.");
        totalBytes = checked(totalBytes + expectedLength);
        if (totalBytes > MaximumBundleBytes)
            throw new InvalidDataException("Target-input capture exceeds the 256 MiB total byte limit.");
        string destination = Path.Combine(Directory.GetParent(inputDirectory)!.FullName,
            relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using SafeFileHandle? destinationDirectory = OperatingSystem.IsWindows()
            ? GeneratedOutputCapture.PinDirectoryIdentity(Path.GetDirectoryName(destination)!) : null;
        using FileStream output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 65536, FileOptions.WriteThrough);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long copied = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = source.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            copied = checked(copied + read);
            if (copied > expectedLength) throw new InvalidDataException("Target input grew beyond its pinned length.");
            output.Write(buffer, 0, read);
            hash.AppendData(buffer, 0, read);
        }
        output.Flush(flushToDisk: true);
        if (destinationDirectory is not null)
            GeneratedOutputCapture.VerifyRoot(Path.GetDirectoryName(destination)!, destinationDirectory);
        if (copied != expectedLength || source.Length != expectedLength)
            throw new IOException("Target input changed while it was captured.");
        string digest = Convert.ToHexStringLower(hash.GetHashAndReset());
        return new(canonical, relative.Replace('\\', '/'), copied, digest);
    }

    private ILookup<string, ItemArtifact>? _finalAnalyzers;
    private ILookup<string, ItemArtifact> FinalAnalyzers => _finalAnalyzers ??=
        _targets.Single(target => target.Name == "BeforeCoreCompile").Items
            .Where(item => item.ItemKind == "Analyzer").ToLookup(item => Path.GetFullPath(item.FullPath), PathComparer);

    private object BuildAnalyzerRootCrosswalk()
    {
        ILookup<string, ItemArtifact> final = FinalAnalyzers;
        int itemCount = final.Sum(group => group.Count());
        int extraItems = itemCount;
        HashSet<string> countedPaths = new HashSet<string>(PathComparer);
        List<object> rows = new List<object>(_analyzerRoots.Length);
        int matched = 0;
        foreach (Artifact root in _analyzerRoots)
        {
            // ParseAnalyzerPaths requires distinct roots under PathComparer.
            IEnumerable<ItemArtifact> matches = final[Path.GetFullPath(root.FullPath)];
            int count = matches.Count();
            if (countedPaths.Add(Path.GetFullPath(root.FullPath))) extraItems -= count;
            ItemArtifact? item = count == 1 ? matches.First() : null;
            bool exact = item is not null && item.ByteLength == root.ByteLength &&
                         StringComparer.Ordinal.Equals(item.Sha256, root.Sha256);
            if (exact) matched++;
            rows.Add(new
            {
                cscRootPath = root.FullPath,
                cscRootByteLength = root.ByteLength,
                cscRootSha256 = root.Sha256,
                finalAnalyzerItemMatchCount = count,
                status = exact ? "Complete" : "Incomplete",
                finalAnalyzerItem = exact ? item : null
            });
        }
        bool complete = matched == _analyzerRoots.Length && itemCount == _analyzerRoots.Length &&
                        extraItems == 0;
        return new
        {
            schema = "circuitweave.hardwarebridge.csc-final-analyzer-root-crosswalk/v1",
            qualification = "DiagnosticOnly",
            admission = "NotAdmitted",
            coverage = complete ? "Complete" : "Incomplete",
            cscAnalyzerRootCount = _analyzerRoots.Length,
            finalAnalyzerItemCount = itemCount,
            matchedRootCount = matched,
            missingRootCount = _analyzerRoots.Length - matched,
            extraFinalAnalyzerItemCount = extraItems,
            dependencyClosure = "NotEstablished",
            sdkClosureComplete = false,
            rows
        };
    }

    internal static string[] ResponseArguments(byte[] response)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(response); }
        catch (DecoderFallbackException) { throw new InvalidDataException("Csc response file is not valid UTF-8."); }
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        // CommandLineToArgvW truncates at NUL and does not apply Roslyn's
        // response-file comment rules. Refuse ambiguous input before flattening.
        if (text.Contains('\0') || text.Split(['\r', '\n']).Any(line => line.TrimStart().StartsWith('#')))
            throw new InvalidDataException("Ambiguous Csc response content.");
        string[] arguments = CommandLineToArgv("csc.exe " + text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ').Replace('\n', ' '));
        if (arguments.Length > MaximumArguments) throw new InvalidDataException("Csc response argument count exceeds 8194.");
        return arguments[1..];
    }

    internal static string[] ParseAnalyzerPaths(byte[] response, string cwd)
    {
        List<string> roots = new List<string>();
        foreach (string argument in ResponseArguments(response))
        {
            if (argument.StartsWith('@')) throw new InvalidDataException("Nested response files are outside this capture profile.");
            string? value = argument.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase) ||
                            argument.StartsWith("-analyzer:", StringComparison.OrdinalIgnoreCase)
                ? argument[10..] :
                argument.StartsWith("/a:", StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith("-a:", StringComparison.OrdinalIgnoreCase) ? argument[3..] : null;
            if (value is null) continue;
            string[] paths = value.Split(';', StringSplitOptions.None);
            if (paths.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("Csc analyzer switch has an empty path.");
            foreach (string path in paths) roots.Add(Path.GetFullPath(path, cwd));
        }
        if (roots.Count > MaximumRows)
            throw new InvalidDataException("Csc analyzer roots exceed the diagnostic bound.");
        return roots.ToArray();
    }

    private static string[] CommandLineToArgv(string commandLine)
    {
        nint pointer = NativeCommandLineToArgv(commandLine, out int count);
        if (pointer == 0) throw new InvalidDataException("Windows command-line parsing failed.");
        try
        {
            if (count < 1 || count > MaximumArguments)
                throw new InvalidDataException("Windows command-line argument budget exceeded.");
            var arguments = new string[count];
            for (int index = 0; index < count; index++)
                arguments[index] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * IntPtr.Size))
                    ?? throw new InvalidDataException("Windows command-line parser returned a null argument.");
            return arguments;
        }
        finally { _ = LocalFree(pointer); }
    }

    private static byte[] ReadBounded(string path, int maximum, string label)
    {
        RejectReparsePath(path);
        using FileStream stream = GeneratedOutputCapture.OpenPinnedRead(path);
        if (stream.Length is < 1 || stream.Length > maximum)
            throw new InvalidDataException($"{label} length is outside its bound.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException($"{label} grew during capture.");
        return bytes;
    }

    internal static void RejectReparsePath(string path)
    {
        string full = Path.GetFullPath(path);
        string? configuredSandboxRoot = Environment.GetEnvironmentVariable("CW_APP_CONTAINER_SANDBOX_ROOT");
        string? sandboxRoot = string.IsNullOrWhiteSpace(configuredSandboxRoot)
            ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredSandboxRoot));
        if (sandboxRoot is not null)
        {
            string relative = Path.GetRelativePath(sandboxRoot, full);
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
                throw new IOException("Target-input path is outside the configured AppContainer sandbox root.");
        }
        FileAttributes attributes = File.GetAttributes(full);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Reparse-point target inputs are refused.");
        DirectoryInfo? directory = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full).Directory;
        while (directory is not null)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Reparse-point target input ancestors are refused.");
            if (sandboxRoot is not null && string.Equals(Path.TrimEndingDirectorySeparator(directory.FullName), sandboxRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                break;
            directory = directory.Parent;
        }
    }

    private static string[] Fields(string line, int count, string label)
    {
        string[] values = line.Split('|');
        if (values.Length != count || values.Any(value => value.Length == 0 || value.Contains('\t') || value.Contains('\r')))
            throw new InvalidDataException($"Target-input {label} fields are malformed.");
        return values;
    }

    private static string Bounded(string value, int maximum, string label) =>
        value.Length is > 0 && value.Length <= maximum && !value.Contains('|') && !value.Contains('\t') && !value.Contains('\n')
            ? value : throw new InvalidDataException($"Target-input {label} is empty, oversized, or contains an unsupported delimiter.");
    private static string OptionalBounded(string value, int maximum, string label) =>
        value.Length <= maximum && !value.Contains('|') && !value.Contains('\t') && !value.Contains('\n')
            ? value : throw new InvalidDataException($"Target-input {label} is oversized or contains an unsupported delimiter.");
    private static string CanonicalInputPath(string value, string label)
    {
        string bounded = Bounded(value, 4096, label);
        if (!Path.IsPathFullyQualified(bounded)) throw new InvalidDataException($"Target-input {label} must be absolute.");
        return Path.GetFullPath(bounded);
    }
    private static string NormalizeSha(string value, string label) => value.Length == 64 && value.All(char.IsAsciiHexDigit)
        ? value.ToLowerInvariant() : throw new InvalidDataException(label + " is invalid.");
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [DllImport("shell32.dll", EntryPoint = "CommandLineToArgvW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint NativeCommandLineToArgv(string commandLine, out int argumentCount);
    [DllImport("kernel32.dll", EntryPoint = "LocalFree", SetLastError = true)]
    private static extern nint LocalFree(nint memory);

    private sealed record ItemRow(string ItemKind, string ItemIdentity, string FullPath,
        string? NuGetPackageId, string? NuGetPackageVersion);
    private sealed record ItemArtifact(string ItemKind, string ItemIdentity, string FullPath,
        string CapturedPath, long ByteLength, string Sha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NuGetPackageId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NuGetPackageVersion = null);
    private sealed record TargetRow(string Name, int StartSequence, int CompletionSequence, string Result,
        int ExitCode, bool OutputsComplete, ItemArtifact[] Items);
    private sealed record Artifact(string FullPath, string CapturedPath, long ByteLength, string Sha256);
}
